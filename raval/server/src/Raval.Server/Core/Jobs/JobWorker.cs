using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Settings;

namespace Raval.Core.Jobs;

public sealed record LaneState(string Lane, int Concurrency, int Running, bool Paused, bool Throttled, long Completed, long Failed, double AvgMs);

/// <summary>A handler given up after its time limit (or an abort) that has not returned yet.</summary>
public sealed record AbandonedRun(Guid Id, string Kind, string Lane, DateTime StartedAt, DateTime GivenUpAt, string Machine);

/// <summary>
/// Runs queued jobs: per lane a loop that claims up to its free worker slots with FOR UPDATE SKIP LOCKED,
/// fair across owners (one job per owner per round before a second one), highest priority first. Jobs with
/// negative priority are bulk work and wait for off-peak hours or an idle machine. Leases are renewed every
/// minute; a job whose worker died is re-queued (or marked dead after its last attempt) by the reaper, and a run whose
/// job is no longer its worker's (cancelled, or taken back by the reaper) is stopped at its next heartbeat.
/// Wake-ups and the stop of a cancelled job's run come through LISTEN raval_jobs; a 2-second poll is the fallback.
/// Jobs stop first when the server stops (see <see cref="ExecuteAsync"/>).
/// </summary>
public sealed class JobWorker(
    Db db,
    JobRegistry registry,
    IServiceScopeFactory scopes,
    ResourceGovernor governor,
    SettingsService settings,
    HardwareProfile profile,
    IHostApplicationLifetime lifetime,
    ILogger<JobWorker> log) : BackgroundService
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(1);
    private readonly string _worker = $"{Environment.MachineName}:{Environment.ProcessId}";
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _wake = new();
    private readonly ConcurrentDictionary<string, int> _running = new();
    private readonly ConcurrentDictionary<Guid, Running> _inflight = new();
    private readonly ConcurrentDictionary<Guid, AbandonedRun> _abandoned = new();
    private readonly ConcurrentDictionary<string, (long Done, long Failed, double TotalMs)> _stats = new();

    public IReadOnlyList<LaneState> States()
    {
        var q = settings.Get<QueueSettings>().GetAwaiter().GetResult();
        return Lanes.All.Select(l =>
        {
            var s = _stats.GetValueOrDefault(l);
            return new LaneState(l, Concurrency(l, q), _running.GetValueOrDefault(l), q.PausedLanes.Contains(l), !governor.LaneMayRun(l),
                s.Done, s.Failed, s.Done + s.Failed == 0 ? 0 : Math.Round(s.TotalMs / (s.Done + s.Failed)));
        }).ToList();
    }

    private int Concurrency(string lane, QueueSettings q) =>
        q.LaneConcurrency.TryGetValue(lane, out var n) && n > 0 ? n : profile.LaneConcurrency.GetValueOrDefault(lane, 1);

    public void Wake(string lane) { if (_wake.TryGetValue(lane, out var s) && s.CurrentCount == 0) s.Release(); }

    /// <summary>Stops the run of a cancelled job if this process runs it (the handler sees its token cancelled; the job
    /// stays cancelled: <see cref="JobQueue.Cancel"/>).</summary>
    public bool Abort(Guid id) { if (_inflight.TryGetValue(id, out var run)) { run.Stop(StopReason.Abort); return true; } return false; }

    /// <summary>A notice on the queue's channel: a lane with work due, or a cancelled job whose run stops (<see cref="JobQueue.AbortNotice"/>).</summary>
    private void OnNotice(string payload)
    {
        if (!payload.StartsWith(JobQueue.AbortNotice, StringComparison.Ordinal)) Wake(payload);
        else if (Guid.TryParse(payload.AsSpan(JobQueue.AbortNotice.Length), out var id)) Abort(id);
    }

    /// <summary>Handlers of this process that did not stop after their time limit (or an abort) and were given up:
    /// they still run, holding what they hold, until they return (a restart of the service ends them).</summary>
    public IReadOnlyList<AbandonedRun> Abandoned() => _abandoned.Values.OrderBy(a => a.GivenUpAt).ToList();

    /// <summary>
    /// Runs the lanes until the server stops. Jobs stop first: as soon as the stop begins (ApplicationStopping, before any
    /// service stops), no job is claimed any more and running jobs are cancelled and given back (they run again after the
    /// restart, the attempt not counted). The services jobs use stop before this worker's own turn (hosted services stop
    /// in reverse order, and it is registered early): a job running on would see the AI scheduler or the bundled model
    /// runtime gone and complete wrongly — a process AI task «without an answer», a document summary dropped.
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping);
        var stop = stopping.Token;
        foreach (var reg in scopes.CreateScope().ServiceProvider.GetServices<JobHandlerRegistration>())
        {
            using var scope = scopes.CreateScope();
            var h = (IJobHandler)scope.ServiceProvider.GetRequiredService(reg.Type);
            registry.Add(h.Kind, h.Lane, reg.Type, h.TimeLimit);
        }
        foreach (var l in Lanes.All) _wake[l] = new SemaphoreSlim(0);
        await ReleaseOwnClaims(stop);
        var tasks = Lanes.All.Select(l => LaneLoop(l, stop)).ToList();
        tasks.Add(ListenLoop(stop));
        tasks.Add(MaintenanceLoop(stop));
        await Task.WhenAll(tasks);
        // the cancelled jobs record that they are given back while the database and the services are still there
        for (var i = 0; i < 100 && _running.Values.Any(n => n > 0); i++) await Task.Delay(100, CancellationToken.None);
    }

    /// <summary>A restarted service never leaves its previous process's jobs waiting five minutes for their lease.</summary>
    private async Task ReleaseOwnClaims(CancellationToken ct)
    {
        try
        {
            var n = await db.Exec("""
                update core.jobs set status = 'queued', locked_by = null, locked_until = null, run_at = now()
                where status = 'running' and locked_by like @prefix
                """, new { prefix = Environment.MachineName + ":%" }, ct);
            if (n > 0) log.LogInformation("released {Count} jobs claimed by a previous process", n);
        }
        catch (Exception e) { log.LogWarning(e, "could not release previous claims"); }
    }

    private async Task ListenLoop(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                // a connection of its own, outside the pool: LISTEN holds it for the life of the process, and every pooled
                // connection is needed by requests and jobs at peak hours
                await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(db.ConnectionString) { Pooling = false }.ConnectionString);
                await c.OpenAsync(stop);
                c.Notification += (_, e) => OnNotice(e.Payload);
                await c.ExecuteAsync($"listen {JobQueue.Channel}");
                while (!stop.IsCancellationRequested) await c.WaitAsync(TimeSpan.FromSeconds(30), stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogDebug(e, "job listener reconnecting");
                await Task.Delay(TimeSpan.FromSeconds(5), stop).ContinueWith(_ => { });
            }
        }
    }

    private async Task LaneLoop(string lane, CancellationToken stop)
    {
        var wake = _wake[lane];
        while (!stop.IsCancellationRequested)
        {
            var claimed = 0;
            try
            {
                var q = await settings.Get<QueueSettings>(stop);
                var free = Concurrency(lane, q) - _running.GetValueOrDefault(lane);
                if (free > 0 && !q.PausedLanes.Contains(lane) && governor.LaneMayRun(lane))
                {
                    // people first: while signed-in requests are in flight, background lanes take one job at a time
                    if (lane != Lanes.Engine && governor.ActiveRequests > Environment.ProcessorCount) free = Math.Min(free, 1);
                    var bulk = await governor.BulkMayRun();
                    var jobs = await Claim(lane, free, bulk, stop);
                    claimed = jobs.Count;
                    foreach (var j in jobs) _ = Run(j, stop);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "lane {Lane} claim failed", lane); }
            if (claimed == 0) await wake.WaitAsync(TimeSpan.FromSeconds(2), stop).ContinueWith(_ => { });
        }
    }

    private sealed class Claimed
    {
        public Guid Id { get; set; }
        public string Lane { get; set; } = "";
        public string Kind { get; set; } = "";
        public JsonObject? Payload { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public Guid? OwnerId { get; set; }
    }

    private async Task<List<Claimed>> Claim(string lane, int n, bool bulk, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Claimed>(new CommandDefinition("""
            with cand as (
              select id, priority, run_at,
                     row_number() over (partition by owner_id order by priority desc, run_at) as rn
              from core.jobs
              where lane = @lane and status = 'queued' and run_at <= now() and (@bulk or priority >= 0)
              order by priority desc, run_at
              limit 200
            ), pick as (
              -- the status is checked again here: under the row lock PostgreSQL re-evaluates only this query's own
              -- conditions on the newest row version, so a job cancelled (or claimed by another server) after the
              -- statement's snapshot is skipped instead of being set back to running
              select j.id from core.jobs j join cand on cand.id = j.id
              where j.status = 'queued' and j.run_at <= now()
              order by cand.rn, cand.priority desc, cand.run_at
              limit @n
              for update of j skip locked
            )
            update core.jobs j
               set status = 'running', locked_by = @worker, locked_until = now() + @lease, attempts = j.attempts + 1,
                   started_at = coalesce(j.started_at, now()), run_started_at = now()
              from pick where j.id = pick.id and j.status = 'queued'
            returning j.id, j.lane, j.kind, j.payload, j.attempts, j.max_attempts, j.owner_id
            """, new { lane, n, bulk, worker = _worker, lease = Lease }, cancellationToken: ct))).ToList();
    }

    private enum StopReason { None = 0, TimeLimit = 1, Abort = 2 }

    /// <summary>
    /// A run of this process: the handler's token (cancelled at the time limit, by an abort and when the server stops)
    /// and <see cref="GiveUp"/>, cancelled when the worker stops waiting for a handler that does not stop: the grace
    /// after the limit or the abort (<see cref="JobLimits.Grace"/>).
    /// </summary>
    private sealed class Running(CancellationTokenSource cts) : IDisposable
    {
        private int _reason;
        private volatile bool _settled;
        private Timer? _clock;
        public CancellationTokenSource Cts { get; } = cts;
        public CancellationTokenSource GiveUp { get; } = new();
        public TimeSpan Limit { get; private set; } = JobLimits.OtherLanes;
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public StopReason Reason => (StopReason)Volatile.Read(ref _reason);
        /// <summary>The outcome is known and being recorded: a heartbeat that finds the job no longer this worker's
        /// (the outcome's own update got there first) does not stop anything.</summary>
        public bool Settled { get => _settled; set => _settled = value; }

        public void Start(TimeSpan limit)
        {
            Limit = limit;
            _clock = new Timer(_ => Stop(StopReason.TimeLimit), null, limit, Timeout.InfiniteTimeSpan);
        }

        public void Stop(StopReason reason)
        {
            if (Interlocked.CompareExchange(ref _reason, (int)reason, 0) != 0) return;
            try
            {
                Cts.Cancel();
                GiveUp.CancelAfter(JobLimits.Grace(Limit));
            }
            catch (ObjectDisposedException) { /* the run ended meanwhile */ }
        }

        public void Dispose()
        {
            _clock?.Dispose();
            GiveUp.Dispose();
        }
    }

    /// <summary>The handler did not return after its time limit (or an abort) and its grace.</summary>
    private sealed class GivenUpException : Exception;

    private async Task Run(Claimed job, CancellationToken stop)
    {
        _running.AddOrUpdate(job.Lane, 1, (_, v) => v + 1);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stop);
        using var run = new Running(cts);
        _inflight[job.Id] = run;
        var sw = Stopwatch.StartNew();
        using var heartbeat = new Timer(_ => _ = Renew(job.Id), null, Heartbeat, Heartbeat);
        JobOutcome? outcome; // null: stopped because the job was cancelled
        try
        {
            outcome = await Execute(job, run, stop);
            // a handler that caught the cancellation of its time limit and failed: the limit is why; of an abort and did
            // not finish its work: it was cancelled
            if (run.Reason == StopReason.TimeLimit && outcome.Kind is JobOutcomeKind.Retry or JobOutcomeKind.Fail)
                outcome = JobOutcome.Retry(JobLimits.TimedOut(run.Limit));
            else if (run.Reason == StopReason.Abort && outcome.Kind != JobOutcomeKind.Done)
                outcome = null;
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            run.Settled = true;
            // shutting down: give it back without counting the attempt
            await Finish(job, JobOutcome.Continue(TimeSpan.Zero), sw.Elapsed, countAttempt: false);
            Done(job, sw, ok: null);
            return;
        }
        catch (GivenUpException)
        {
            log.LogError("job {Kind} {Id} did not stop after its time limit ({Limit}) or abort; its worker takes the next job and the handler is left running",
                job.Kind, job.Id, run.Limit);
            // the handler may still be at work: it runs again no sooner than another limit later
            outcome = run.Reason == StopReason.Abort
                ? null
                : JobOutcome.Retry(JobLimits.GivenUp(run.Limit), Backoff(job.Attempts) > run.Limit ? null : run.Limit);
        }
        catch (OperationCanceledException) when (run.Reason == StopReason.TimeLimit)
        {
            log.LogWarning("job {Kind} {Id} reached its time limit ({Limit}, attempt {Attempt}/{Max})", job.Kind, job.Id, run.Limit, job.Attempts, job.MaxAttempts);
            outcome = JobOutcome.Retry(JobLimits.TimedOut(run.Limit));
        }
        catch (OperationCanceledException) when (run.Reason == StopReason.Abort)
        {
            outcome = null;
        }
        catch (Exception e)
        {
            // a cancellation the handler met on its own (an HttpClient timeout is a TaskCanceledException) is a failed
            // attempt like any other error: nobody cancelled the job
            log.LogWarning(e, "job {Kind} {Id} failed (attempt {Attempt}/{Max})", job.Kind, job.Id, job.Attempts, job.MaxAttempts);
            outcome = JobOutcome.Retry(e.Message);
        }
        run.Settled = true;
        try { await (outcome is null ? FinishCancelled(job) : Finish(job, outcome, sw.Elapsed, countAttempt: true)); }
        catch (Exception e) { log.LogError(e, "could not record outcome of job {Id}", job.Id); }
        Done(job, sw, outcome is null ? null : outcome.Kind is JobOutcomeKind.Done or JobOutcomeKind.Continue);
    }

    /// <summary>
    /// Runs the handler (on the thread pool, so even one that blocks its thread cannot hold the worker) under its time
    /// limit, and waits for it until the limit's grace (<see cref="Running"/>). A handler given up keeps its scope until
    /// it returns, and is listed in <see cref="Abandoned"/> meanwhile; what it returns then is not recorded (the
    /// outcome was, and the lease guard of <see cref="Finish"/> refuses a late one).
    /// </summary>
    private async Task<JobOutcome> Execute(Claimed job, Running run, CancellationToken stop)
    {
        if (!registry.TryGet(job.Kind, out var h)) return JobOutcome.Fail($"no handler for job kind '{job.Kind}'");
        var scope = scopes.CreateAsyncScope();
        Task<JobOutcome> work;
        try
        {
            var handler = (IJobHandler)(scope.ServiceProvider.GetService(h.Type) ?? ActivatorUtilities.CreateInstance(scope.ServiceProvider, h.Type));
            run.Start(JobLimits.For(job.Kind, job.Lane, handler.TimeLimit, await settings.Get<QueueSettings>(stop)).Limit);
            var ctx = new JobContext
            {
                Id = job.Id, Kind = job.Kind, Lane = job.Lane, Payload = job.Payload ?? new JsonObject(), Attempt = job.Attempts,
                MaxAttempts = job.MaxAttempts, OwnerId = job.OwnerId, Services = scope.ServiceProvider,
                ProgressWriter = p => db.Exec("update core.jobs set progress = @p where id = @id",
                    new { id = job.Id, p = new Jsonb(JsonSerializer.SerializeToNode(p, Json.Options)) }),
            };
            var token = run.Cts.Token;
            // the handler's statements run under the job path's database limits (Core/Data/DbLimits.cs)
            using (DbLimits.For(DbPath.Job))
                work = Task.Run(() => handler.Handle(ctx, token), CancellationToken.None);
        }
        catch
        {
            await scope.DisposeAsync();
            throw;
        }
        var givenUp = Task.Delay(Timeout.Infinite, run.GiveUp.Token);
        if (await Task.WhenAny(work, givenUp) == work)
        {
            await scope.DisposeAsync();
            return await work;
        }
        var abandoned = new AbandonedRun(job.Id, job.Kind, job.Lane, run.StartedAt, DateTime.UtcNow, Environment.MachineName);
        _abandoned[job.Id] = abandoned;
        _ = work.ContinueWith(async t =>
        {
            _abandoned.TryRemove(job.Id, out _);
            log.LogWarning(t.Exception?.GetBaseException(), "job {Kind} {Id}, given up at {GivenUpAt:O}, ended at last ({Status})", job.Kind, job.Id, abandoned.GivenUpAt, t.Status);
            await scope.DisposeAsync();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        throw new GivenUpException();
    }

    /// <summary>A run ended: <paramref name="ok"/> counts it done or failed in the lane's numbers (null: neither, as a
    /// cancelled run or one given back at shutdown).</summary>
    private void Done(Claimed job, Stopwatch sw, bool? ok)
    {
        _inflight.TryRemove(job.Id, out _);
        _running.AddOrUpdate(job.Lane, 0, (_, v) => Math.Max(0, v - 1));
        if (ok is { } success)
            _stats.AddOrUpdate(job.Lane, success ? (1, 0, sw.ElapsedMilliseconds) : (0, 1, sw.ElapsedMilliseconds),
                (_, s) => success ? (s.Done + 1, s.Failed, s.TotalMs + sw.ElapsedMilliseconds) : (s.Done, s.Failed + 1, s.TotalMs + sw.ElapsedMilliseconds));
        Wake(job.Lane);
    }

    /// <summary>
    /// The heartbeat of a run: renews its lease, and returns whether the run goes on. A run whose job is no longer this
    /// worker's — cancelled on any server (a notice that did not arrive), or taken back by the reaper after the lease ran
    /// out while the database was out of reach — is stopped: what it would record is refused anyway (<see cref="Finish"/>'s
    /// guard), and the job may run elsewhere by now.
    /// </summary>
    internal async Task<bool> Renew(Guid id)
    {
        int renewed;
        try
        {
            renewed = await db.Exec("update core.jobs set locked_until = now() + @lease where id = @id and status = 'running' and locked_by = @w",
                new { id, lease = Lease, w = _worker });
        }
        catch (Exception e)
        {
            // the database is out of reach: the lease runs on, and the reaper decides once it has run out
            log.LogDebug(e, "the lease of job {Id} was not renewed", id);
            return true;
        }
        if (renewed > 0) return true;
        if (_inflight.TryGetValue(id, out var run) && !run.Settled)
        {
            log.LogWarning("job {Id} is no longer this worker's (cancelled, or taken back after its lease ran out): its run is stopped", id);
            run.Stop(StopReason.Abort);
        }
        return false;
    }

    /// <summary>A run stopped because its job was cancelled: cancelled, unless the job is no longer this worker's (the
    /// cancel itself said so, or another worker has it).</summary>
    private Task FinishCancelled(Claimed job) =>
        db.Exec("""
            update core.jobs set status = 'cancelled', finished_at = now(), locked_by = null, locked_until = null
            where id = @id and status = 'running' and locked_by = @w
            """, new { id = job.Id, w = _worker });

    public static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(3600, 10 * Math.Pow(2, Math.Max(0, attempt - 1))) * (0.8 + Random.Shared.NextDouble() * 0.4));

    private async Task Finish(Claimed job, JobOutcome o, TimeSpan elapsed, bool countAttempt)
    {
        const string guard = " and status = 'running' and locked_by = @w";
        switch (o.Kind)
        {
            case JobOutcomeKind.Done:
                await db.Exec("update core.jobs set status = 'done', finished_at = now(), result = @r, locked_by = null, locked_until = null, last_error = null where id = @id" + guard,
                    new { id = job.Id, r = new Jsonb(o.Result), w = _worker });
                break;
            case JobOutcomeKind.Continue:
                // a finished step starts the attempts again; "not now" (Defer) and a shutdown give back this run's attempt only
                await db.Exec("""
                    update core.jobs set status = 'queued', run_at = now() + @delay, locked_by = null, locked_until = null,
                      attempts = case when @reset then 0 else greatest(attempts - 1, 0) end, payload = coalesce(@p, payload)
                    where id = @id
                    """ + guard,
                    new { id = job.Id, delay = o.Delay ?? TimeSpan.Zero, p = new Jsonb(o.Payload), w = _worker, reset = countAttempt && !o.GivesBackAttempt });
                break;
            case JobOutcomeKind.Retry when job.Attempts < job.MaxAttempts:
                await db.Exec("update core.jobs set status = 'queued', run_at = now() + @delay, last_error = @e, locked_by = null, locked_until = null where id = @id" + guard,
                    new { id = job.Id, delay = o.Delay ?? Backoff(job.Attempts), e = o.Error, w = _worker });
                break;
            default: // Fail, or Retry after the last attempt
                await db.Exec("update core.jobs set status = @s, finished_at = now(), last_error = @e, locked_by = null, locked_until = null where id = @id" + guard,
                    new { id = job.Id, s = o.Kind == JobOutcomeKind.Fail ? "failed" : "dead", e = o.Error, w = _worker });
                break;
        }
    }

    /// <summary>Reaper (expired leases) every 30 s and recurring jobs.</summary>
    private async Task MaintenanceLoop(CancellationToken stop)
    {
        using var scope = scopes.CreateScope();
        var recurring = scope.ServiceProvider.GetServices<RecurringJob>().ToList();
        var queue = scope.ServiceProvider.GetRequiredService<JobQueue>();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await db.Exec("""
                    update core.jobs set status = case when attempts >= max_attempts then 'dead' else 'queued' end,
                      finished_at = case when attempts >= max_attempts then now() end,
                      last_error = coalesce(last_error, 'کارگر متوقف شد (پایان مهلت).'), locked_by = null, locked_until = null, run_at = now()
                    where status = 'running' and locked_until < now()
                    """, ct: stop);
                foreach (var r in recurring) await Schedule(queue, r, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "queue maintenance failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30), stop).ContinueWith(_ => { });
        }
    }

    private async Task Schedule(JobQueue queue, RecurringJob r, CancellationToken ct)
    {
        var last = await db.Scalar<DateTime?>("select max(created_at) from core.jobs where kind = @k", new { k = r.Kind }, ct);
        DateTime? runAt = null;
        if (r.Every is { } every)
        {
            if (last is null || last.Value.Add(every) <= DateTime.UtcNow) runAt = DateTime.UtcNow;
        }
        else if (r.DailyAt is not null)
        {
            using var s = scopes.CreateScope();
            var at = await r.DailyAt(s.ServiceProvider);
            if (at is null || !TimeOnly.TryParse(at, out var t)) return;
            var now = Jalali.ToTehran(DateTime.UtcNow);
            var todayRun = Jalali.FromTehran(now.Date + t.ToTimeSpan());
            if (DateTime.UtcNow >= todayRun && (last is null || last.Value < todayRun)) runAt = DateTime.UtcNow;
        }
        if (runAt is not null)
            await queue.Enqueue(r.Lane, r.Kind, new { scheduled = runAt }, new EnqueueOptions(r.Priority, DedupeKey: "recurring:" + r.Kind, MaxAttempts: 3), ct: ct);
    }
}
