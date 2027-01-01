using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Claimed = Raval.Core.Jobs.FairClaim.Job;

namespace Raval.Core.Jobs;

public sealed record LaneState(string Lane, int Concurrency, int Running, bool Paused, bool Throttled, long Completed, long Failed, double AvgMs);

/// <summary>A handler given up after its time limit (or an abort) that has not returned yet.</summary>
public sealed record AbandonedRun(Guid Id, string Kind, string Lane, DateTime StartedAt, DateTime GivenUpAt, string Machine);

/// <summary>
/// Runs queued jobs: per lane a loop that claims up to its free worker slots with FOR UPDATE SKIP LOCKED
/// (<see cref="FairClaim"/>): highest priority first, and inside a priority the owners take turns (one job per owner
/// per round before a second one, the turns going round from claim to claim). Jobs with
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
    RavalOptions options,
    IHostApplicationLifetime lifetime,
    ILogger<JobWorker> log) : BackgroundService
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Heartbeat = TimeSpan.FromMinutes(1);
    // the web edition's containers may share a machine name and a process id, and several run at once: a random name there
    // (Drain); elsewhere the machine's, by which a restarted service finds the claims of its previous process
    private readonly string _worker = options.Web.Enabled ? "web:" + Guid.NewGuid().ToString("N") : $"{Environment.MachineName}:{Environment.ProcessId}";
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _wake = new();
    private readonly ConcurrentDictionary<string, int> _running = new();
    private readonly ConcurrentDictionary<Guid, Running> _inflight = new();
    /// <summary>Handlers given up that still run, per run (the job's id and its claim's mark): one job may have more than
    /// one (it hung, ran again and hung again), and each is listed until it returns.</summary>
    private readonly ConcurrentDictionary<(Guid Job, DateTime Run), AbandonedRun> _abandoned = new();
    private readonly ConcurrentDictionary<string, (long Done, long Failed, double TotalMs)> _stats = new();
    private readonly FairClaim _fair = new();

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
    /// stays cancelled: <see cref="JobQueue.Cancel"/>); true if it runs one. The run stops once the database shows the job
    /// no longer its (<see cref="Renew(Running)"/>, a round trip): a notice that arrives after the job was run again never
    /// stops the run after it.</summary>
    public bool Abort(Guid id)
    {
        if (!_inflight.TryGetValue(id, out var run)) return false;
        _ = Renew(run);
        return true;
    }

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
        Register();
        foreach (var l in Lanes.All) _wake[l] = new SemaphoreSlim(0);
        await ReleaseOwnClaims(stop);
        var tasks = Lanes.All.Select(l => LaneLoop(l, stop)).ToList();
        tasks.Add(ListenLoop(stop));
        tasks.Add(MaintenanceLoop(stop));
        await Task.WhenAll(tasks);
        // the cancelled jobs record that they are given back while the database and the services are still there
        for (var i = 0; i < 100 && _running.Values.Any(n => n > 0); i++) await Task.Delay(100, CancellationToken.None);
    }

    private readonly Lock _registering = new();
    private bool _registered;
    /// <summary>The dedupe keys of the regular rounds.</summary>
    private string[] _rounds = [];

    /// <summary>Makes the handlers of every module known to the registry, once.</summary>
    internal void Register()
    {
        lock (_registering)
        {
            if (_registered) return;
            using var all = scopes.CreateScope();
            foreach (var reg in all.ServiceProvider.GetServices<JobHandlerRegistration>())
            {
                using var scope = scopes.CreateScope();
                var h = (IJobHandler)scope.ServiceProvider.GetRequiredService(reg.Type);
                registry.Add(h.Kind, h.Lane, reg.Type, h.TimeLimit, h.ShownFields);
            }
            _rounds = [.. all.ServiceProvider.GetServices<RecurringJob>().Select(r => RecurringJob.Key + r.Kind).Distinct()];
            _registered = true;
        }
    }

    // ------------------------------------------------------------------------------ without loops (the web edition)
    private long _maintainedAt = Environment.TickCount64 - 60_000;

    /// <summary>Passes that overlap look for free workers and take jobs for them one after the other: between the two a pass waits
    /// for the database, and another that looked meanwhile would take the same workers for free.</summary>
    private readonly SemaphoreSlim _taking = new(1, 1);

    /// <summary>What a pass over the queue did: how many runs, whether work that is due is left, and when the next of the
    /// coming minute is due. The regular rounds (<see cref="RecurringJob"/>) count neither as runs nor as the next: some
    /// keep themselves going every few seconds, so a page that asked again for their sake would never stop asking — the
    /// timer's pass of every minute is theirs.</summary>
    public sealed record Drained(int Ran, bool More, TimeSpan? Next);

    /// <summary>
    /// The part of a pass (<see cref="Drain"/>) in which it takes up new jobs: whoever asks for a pass meanwhile is heard by
    /// this one, which looks at the queue again at once, also while it only waits for a long run — a job of a free lane does
    /// not wait for one of another. Past that time it hears nobody, and whoever asks makes a pass of their own beside it.
    /// </summary>
    /// <param name="length">how long new jobs are taken up</param>
    /// <param name="wanted">whoever asks may just have written what a regular round reads (the rules' outbox): a round
    /// that waits out its pause between two turns takes its turn now</param>
    public sealed class Intake(TimeSpan length, bool wanted)
    {
        private readonly Lock _sync = new();
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private TaskCompletionSource _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool _again, _wanted = wanted, _ended;

        /// <summary>Asks the pass to look at the queue once more; false: it takes up nothing any more.</summary>
        public bool Ask(bool wanted)
        {
            lock (_sync)
            {
                if (_ended || _clock.Elapsed >= length) return false;
                (_again, _wanted) = (true, _wanted || wanted);
                _asked.TrySetResult();
                return true;
            }
        }

        /// <summary>Before a look at the queue: whether the pass still takes up jobs, and whether the regular rounds are
        /// wanted since the last look.</summary>
        internal (bool Open, bool Wanted) Look()
        {
            lock (_sync)
            {
                if (_clock.Elapsed >= length) _ended = true;
                var rounds = _wanted;
                (_again, _wanted) = (false, false);
                if (_asked.Task.IsCompleted) _asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
                return (!_ended, rounds);
            }
        }

        /// <summary>Somebody asked since the last look.</summary>
        internal Task Asked { get { lock (_sync) return _asked.Task; } }

        /// <summary>The pass found nothing more to do and ends: false when somebody asked since its last look.</summary>
        internal bool Done()
        {
            lock (_sync)
            {
                if (_again && !_ended) return false;
                return _ended = true;
            }
        }

        /// <summary>The pass is over, however it ended.</summary>
        internal void End() { lock (_sync) _ended = true; }
    }

    /// <summary>
    /// One pass over the queue, for a process that has no loops of its own because it is paused between requests (the web
    /// edition: <see cref="Raval.App.Web.WebWork"/>): the queue's upkeep when it is due, then what is due in every lane, by the
    /// rules of the lanes' loops (free workers, paused and throttled lanes, people first, bulk work off-peak). New jobs are
    /// taken up for as long as <paramref name="pass"/> says; the pass then waits for the runs it started, each of which has
    /// its time limit (<see cref="JobLimits.Longest"/>: reached before the pass ends). What still runs at
    /// <paramref name="limit"/> all the same, or when the process stops, is given back, the attempt not counted. Passes may
    /// overlap (two requests): each takes what no other has claimed, within the lanes' workers of this process.
    /// </summary>
    /// <param name="fresh">called once jobs are claimed, before they run (it does not throw): they decide by what this process
    /// knows, and may have been queued with the very change they are about, through another process</param>
    public async Task<Drained> Drain(Intake pass, TimeSpan limit, Func<Task>? fresh, CancellationToken ct)
    {
        Register();
        using var end = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        end.CancelAfter(limit);
        var stop = end.Token;
        var (runs, ran) = (new List<Task>(), 0);
        try
        {
            var due = Volatile.Read(ref _maintainedAt);
            if (Environment.TickCount64 - due >= 30_000 && Interlocked.CompareExchange(ref _maintainedAt, Environment.TickCount64, due) == due)
            {
                using var scope = scopes.CreateScope();
                await Maintain(scope.ServiceProvider.GetServices<RecurringJob>().ToList(), scope.ServiceProvider.GetRequiredService<JobQueue>(), stop);
            }
            while (true)
            {
                var before = runs.Count;
                var (open, wanted) = pass.Look();
                if (open)
                    try
                    {
                        // (a round that failed waits for its retry)
                        if (wanted)
                            await db.Exec("update core.jobs set run_at = now() where dedupe_key = any(@rounds) and status = 'queued' and attempts = 0 and run_at > now()",
                                new { rounds = _rounds }, stop);
                        var q = await settings.Get<QueueSettings>(stop);
                        var bulk = await governor.BulkMayRun();
                        await _taking.WaitAsync(stop);
                        try
                        {
                            foreach (var lane in Open(q))
                            {
                                var free = Concurrency(lane, q) - _running.GetValueOrDefault(lane);
                                if (lane != Lanes.Engine && governor.ActiveRequests > Environment.ProcessorCount) free = Math.Min(free, 1 - _running.GetValueOrDefault(lane));
                                if (free <= 0) continue;
                                var jobs = await Claim(lane, free, bulk, stop);
                                if (jobs.Count > 0 && fresh is not null) await fresh();
                                foreach (var job in jobs)
                                {
                                    runs.Add(Recorded(job, stop)); // (counted as running before it first waits for anything)
                                    if (!IsRound(job)) ran++;
                                }
                            }
                        }
                        finally { _taking.Release(); }
                    }
                    catch (Exception e) when (runs.Any(r => !r.IsCompleted) && !stop.IsCancellationRequested)
                    {
                        // what runs is waited for all the same; what is queued waits for the next look
                        log.LogWarning(e, "a pass could not take up queued jobs");
                    }
                var took = runs.Count > before;
                runs.RemoveAll(r => r.IsCompleted);
                if (took) continue;
                if (runs.Count > 0) await Task.WhenAny(open ? [.. runs, pass.Asked] : runs);
                else if (pass.Done()) break;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            // the limit, or the process stops: the runs give their jobs back (one that does not stop is left to its lease)
        }
        finally
        {
            pass.End();
            if (runs.Count > 0) await Task.WhenAny(Task.WhenAll(runs), Task.Delay(TimeSpan.FromSeconds(20), CancellationToken.None));
        }
        var left = await db.One<(bool More, double? Next)>("""
            select exists(select 1 from core.jobs where status = 'queued' and priority >= 0 and lane = any(@lanes) and run_at <= now()),
                   (select extract(epoch from min(run_at) - now())::double precision from core.jobs
                     where status = 'queued' and priority >= 0 and lane = any(@lanes) and run_at > now() and run_at < now() + interval '1 minute'
                       and (dedupe_key is null or dedupe_key not like @rounds))
            """, new { lanes = Open(await settings.Get<QueueSettings>()), rounds = RecurringJob.Key + "%" }, CancellationToken.None);
        return new(ran, left.More, left.Next is { } s ? TimeSpan.FromSeconds(Math.Max(0, s)) : null);
    }

    /// <summary>The lanes that take up work now: neither paused by an administrator nor held back for memory.</summary>
    private string[] Open(QueueSettings q) => [.. Lanes.All.Where(l => !q.PausedLanes.Contains(l) && governor.LaneMayRun(l))];

    private static bool IsRound(Claimed job) => job.DedupeKey?.StartsWith(RecurringJob.Key, StringComparison.Ordinal) == true;

    /// <summary>Whether work a pass would take up now has waited for at least <paramref name="age"/>, or a regular round for
    /// at least <paramref name="rounds"/>.</summary>
    internal async Task<bool> Waiting(TimeSpan age, TimeSpan rounds, CancellationToken ct) => await db.Scalar<bool>("""
        select exists(select 1 from core.jobs where status = 'queued' and priority >= 0 and lane = any(@lanes) and run_at < now() - make_interval(secs => @age)
          and (dedupe_key is null or dedupe_key not like @key or run_at < now() - make_interval(secs => @rounds)))
        """, new { lanes = Open(await settings.Get<QueueSettings>(ct)), age = age.TotalSeconds, rounds = rounds.TotalSeconds, key = RecurringJob.Key + "%" }, ct);

    /// <summary>A run that never throws into the pass: an outcome the database did not take is logged, and the job comes
    /// back when its lease ends.</summary>
    private async Task Recorded(Claimed job, CancellationToken stop)
    {
        try { await Run(job, stop); }
        catch (Exception e) { log.LogError(e, "could not record outcome of job {Id}", job.Id); }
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

    private async Task<List<Claimed>> Claim(string lane, int n, bool bulk, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await _fair.Claim(c, lane, n, bulk, _worker, Lease, ct);
    }

    private enum StopReason { None = 0, TimeLimit = 1, Abort = 2 }

    /// <summary>
    /// A run of this process: the job as its claim found it (<see cref="Claimed.RunStartedAt"/> marks the run), the
    /// handler's token (cancelled at the time limit, by an abort and when the server stops) and <see cref="GiveUp"/>,
    /// cancelled when the worker stops waiting for a handler that does not stop: the grace after the limit or the abort
    /// (<see cref="JobLimits.Grace"/>).
    /// </summary>
    private sealed class Running(CancellationTokenSource cts, Claimed job) : IDisposable
    {
        private int _reason;
        private volatile bool _settled;
        private Timer? _clock;
        public Claimed Job { get; } = job;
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
        using var run = new Running(cts, job);
        // the job's run here from now on: a run before it (cancelled, then run again) may not have returned yet
        _inflight[job.Id] = run;
        var sw = Stopwatch.StartNew();
        using var heartbeat = new Timer(_ => _ = Renew(run), null, Heartbeat, Heartbeat);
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
            Done(run, sw, ok: null);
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
        Done(run, sw, outcome is null ? null : outcome.Kind is JobOutcomeKind.Done or JobOutcomeKind.Continue);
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
            run.Start(JobLimits.For(job.Kind, job.Lane, handler.TimeLimit, await settings.Get<QueueSettings>(stop), JobLimits.Longest(options)).Limit);
            var ctx = new JobContext
            {
                Id = job.Id, Kind = job.Kind, Lane = job.Lane, Payload = job.Payload ?? new JsonObject(), Attempt = job.Attempts,
                MaxAttempts = job.MaxAttempts, OwnerId = job.OwnerId, Services = scope.ServiceProvider,
                ProgressWriter = p => db.Exec("update core.jobs set progress = @p where id = @id" + OwnRun,
                    new { id = job.Id, p = new Jsonb(JsonSerializer.SerializeToNode(p, Json.Options)), w = _worker, run = job.RunStartedAt }),
                StateWriter = async (tx, p) =>
                {
                    if (await tx.Connection!.ExecuteAsync(tx.Cmd("update core.jobs set payload = @p where id = @id" + OwnRun,
                            new { id = job.Id, p = new Jsonb(p), w = _worker, run = job.RunStartedAt })) == 0)
                        throw new InvalidOperationException("the job is no longer this run's");
                },
                TimeUp = () => run.Reason == StopReason.TimeLimit,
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
        var key = (job.Id, job.RunStartedAt);
        _abandoned[key] = abandoned;
        _ = work.ContinueWith(async t =>
        {
            _abandoned.TryRemove(key, out _);
            log.LogWarning(t.Exception?.GetBaseException(), "job {Kind} {Id}, given up at {GivenUpAt:O}, ended at last ({Status})", job.Kind, job.Id, abandoned.GivenUpAt, t.Status);
            await scope.DisposeAsync();
        }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
        throw new GivenUpException();
    }

    /// <summary>A run ended: <paramref name="ok"/> counts it done or failed in the lane's numbers (null: neither, as a
    /// cancelled run or one given back at shutdown).</summary>
    private void Done(Running run, Stopwatch sw, bool? ok)
    {
        var job = run.Job;
        // this run only: the job may have a run after it here by now (cancelled, then run again), which must stay stoppable
        _inflight.TryRemove(KeyValuePair.Create(job.Id, run));
        _running.AddOrUpdate(job.Lane, 0, (_, v) => Math.Max(0, v - 1));
        if (ok is { } success)
            _stats.AddOrUpdate(job.Lane, success ? (1, 0, sw.ElapsedMilliseconds) : (0, 1, sw.ElapsedMilliseconds),
                (_, s) => success ? (s.Done + 1, s.Failed, s.TotalMs + sw.ElapsedMilliseconds) : (s.Done, s.Failed + 1, s.TotalMs + sw.ElapsedMilliseconds));
        Wake(job.Lane);
    }

    /// <summary>The job is still this run's: running, claimed by this worker, and by this claim (@w, @run). Every write a
    /// run makes carries it, so a run whose job was cancelled — or taken back by the reaper — and then claimed again, by
    /// this very worker too, writes nothing over the run after it.</summary>
    private const string OwnRun = " and status = 'running' and locked_by = @w and run_started_at = @run";

    /// <summary>The heartbeat of this process's run of the job, if it runs it (<see cref="Renew(Running)"/>; false if not).</summary>
    internal Task<bool> Renew(Guid id) => _inflight.TryGetValue(id, out var run) ? Renew(run) : Task.FromResult(false);

    /// <summary>
    /// The heartbeat of a run: renews its lease, and returns whether the run goes on. A run whose job is no longer its own —
    /// cancelled on any server (a notice that did not arrive), taken back by the reaper after the lease ran out while the
    /// database was out of reach, or claimed again since — is stopped: what it would record is refused anyway
    /// (<see cref="OwnRun"/>), and the job may run elsewhere by now.
    /// </summary>
    private async Task<bool> Renew(Running run)
    {
        var job = run.Job;
        int renewed;
        try
        {
            renewed = await db.Exec("update core.jobs set locked_until = now() + @lease where id = @id" + OwnRun,
                new { id = job.Id, lease = Lease, w = _worker, run = job.RunStartedAt });
        }
        catch (Exception e)
        {
            // the database is out of reach: the lease runs on, and the reaper decides once it has run out
            log.LogDebug(e, "the lease of job {Id} was not renewed", job.Id);
            return true;
        }
        if (renewed > 0) return true;
        if (!run.Settled)
        {
            log.LogWarning("job {Id} is no longer this run's (cancelled, or taken back after its lease ran out): its run is stopped", job.Id);
            run.Stop(StopReason.Abort);
        }
        return false;
    }

    /// <summary>A run stopped because its job was cancelled: cancelled, unless the job is no longer this run's (the cancel
    /// itself said so, another worker has it, or it was run again).</summary>
    private Task FinishCancelled(Claimed job) =>
        db.Exec("""
            update core.jobs set status = 'cancelled', finished_at = now(), locked_by = null, locked_until = null
            where id = @id
            """ + OwnRun, new { id = job.Id, w = _worker, run = job.RunStartedAt });

    public static TimeSpan Backoff(int attempt) =>
        TimeSpan.FromSeconds(Math.Min(3600, 10 * Math.Pow(2, Math.Max(0, attempt - 1))) * (0.8 + Random.Shared.NextDouble() * 0.4));

    /// <summary>Records a run's outcome while the job is still the run's (<see cref="OwnRun"/>).</summary>
    private async Task Finish(Claimed job, JobOutcome o, TimeSpan elapsed, bool countAttempt)
    {
        var run = job.RunStartedAt;
        switch (o.Kind)
        {
            case JobOutcomeKind.Done:
                await db.Exec("update core.jobs set status = 'done', finished_at = now(), result = @r, locked_by = null, locked_until = null, last_error = null where id = @id" + OwnRun,
                    new { id = job.Id, r = new Jsonb(o.Result), w = _worker, run });
                break;
            case JobOutcomeKind.Continue:
                // a finished step starts the attempts again; "not now" (Defer) and a shutdown give back this run's attempt only
                await db.Exec("""
                    update core.jobs set status = 'queued', run_at = now() + @delay, locked_by = null, locked_until = null,
                      attempts = case when @reset then 0 else greatest(attempts - 1, 0) end, payload = coalesce(@p, payload)
                    where id = @id
                    """ + OwnRun,
                    new { id = job.Id, delay = o.Delay ?? TimeSpan.Zero, p = new Jsonb(o.Payload), w = _worker, run, reset = countAttempt && !o.GivesBackAttempt });
                break;
            case JobOutcomeKind.Retry when job.Attempts < job.MaxAttempts:
                await db.Exec("update core.jobs set status = 'queued', run_at = now() + @delay, last_error = @e, locked_by = null, locked_until = null where id = @id" + OwnRun,
                    new { id = job.Id, delay = o.Delay ?? Backoff(job.Attempts), e = o.Error, w = _worker, run });
                break;
            default: // Fail, or Retry after the last attempt
                await db.Exec("update core.jobs set status = @s, finished_at = now(), last_error = @e, locked_by = null, locked_until = null where id = @id" + OwnRun,
                    new { id = job.Id, s = o.Kind == JobOutcomeKind.Fail ? "failed" : "dead", e = o.Error, w = _worker, run });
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
            try { await Maintain(recurring, queue, stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "queue maintenance failed"); }
            await Task.Delay(TimeSpan.FromSeconds(30), stop).ContinueWith(_ => { });
        }
    }

    /// <summary>The queue's upkeep: jobs whose worker died go back, recurring jobs that are due are queued.</summary>
    private async Task Maintain(List<RecurringJob> recurring, JobQueue queue, CancellationToken ct)
    {
        await db.Exec("""
            update core.jobs set status = case when attempts >= max_attempts then 'dead' else 'queued' end,
              finished_at = case when attempts >= max_attempts then now() end,
              last_error = coalesce(last_error, 'کارگر متوقف شد (پایان مهلت).'), locked_by = null, locked_until = null, run_at = now()
            where status = 'running' and locked_until < now()
            """, ct: ct);
        var last = (await db.Query<(string Kind, DateTime? At)>(
            "select k, (select max(created_at) from core.jobs where kind = k) from unnest(@kinds::text[]) k",
            new { kinds = recurring.Select(r => r.Kind).Distinct().ToArray() }, ct)).ToDictionary(x => x.Kind, x => x.At);
        foreach (var r in recurring) await Schedule(queue, r, last.GetValueOrDefault(r.Kind), ct);
    }

    private async Task Schedule(JobQueue queue, RecurringJob r, DateTime? last, CancellationToken ct)
    {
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
            await queue.Enqueue(r.Lane, r.Kind, new { scheduled = runAt }, new EnqueueOptions(r.Priority, DedupeKey: RecurringJob.Key + r.Kind, MaxAttempts: 3), ct: ct);
    }
}
