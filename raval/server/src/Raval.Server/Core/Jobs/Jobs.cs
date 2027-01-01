using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Core.Settings;

namespace Raval.Core.Jobs;

/// <summary>Queue lanes. Each lane has its own workers so slow AI work never holds up the process engine.</summary>
public static class Lanes
{
    public const string Engine = "engine";    // process engine continuations, timers, escalations
    public const string Ai = "ai";            // background AI work (summaries, classification, report narratives)
    public const string Ingest = "ingest";    // document text extraction, chunking, embeddings
    public const string Notify = "notify";    // email, SMS
    public const string Reports = "reports";  // exports, scheduled reports, analytics recomputation
    public const string System = "system";    // backups, cleanup, directory sync, audit verification
    public static readonly string[] All = [Engine, Ai, Ingest, Notify, Reports, System];

    /// <summary>A lane's name for people (the queue page uses the same names).</summary>
    public static string Persian(string lane) => lane switch
    {
        Engine => "موتور فرایند",
        Ai => "هوش مصنوعی",
        Ingest => "نمایه‌سازی اسناد",
        Notify => "اعلان‌ها",
        Reports => "گزارش‌ها",
        System => "سامانه",
        _ => lane,
    };
}

/// <param name="Admit">Work a person asks for now (an upload, a reindex, a document summary): refused with <see cref="QueueFullException"/>
/// when its owner's or its lane's backlog is full (<see cref="Backlog"/>). The system's own work and the steps that follow a
/// job leave it false: they are never refused.</param>
public sealed record EnqueueOptions(
    int Priority = 0,
    DateTime? RunAt = null,
    Guid? OwnerId = null,
    string? DedupeKey = null,
    int MaxAttempts = 5,
    bool Admit = false);

public enum JobOutcomeKind { Done, Retry, Fail, Continue }

public sealed record JobOutcome(JobOutcomeKind Kind, JsonNode? Result = null, string? Error = null, TimeSpan? Delay = null, JsonObject? Payload = null)
{
    /// <summary>Set by <see cref="Defer"/>: only this run's attempt is given back, earlier failed attempts still count.</summary>
    public bool GivesBackAttempt { get; init; }

    public static JobOutcome Done(JsonNode? result = null) => new(JobOutcomeKind.Done, result);
    /// <summary>Try again later (counts as a failed attempt).</summary>
    public static JobOutcome Retry(string error, TimeSpan? delay = null) => new(JobOutcomeKind.Retry, Error: error, Delay: delay);
    /// <summary>Fail for good (a clear error the person must fix).</summary>
    public static JobOutcome Fail(string error) => new(JobOutcomeKind.Fail, Error: error);
    /// <summary>A step finished; run again after <paramref name="delay"/> with a new payload (the attempts start again:
    /// the job made progress).</summary>
    public static JobOutcome Continue(TimeSpan delay, JsonObject? payload = null) => new(JobOutcomeKind.Continue, Delay: delay, Payload: payload);
    /// <summary>Not now (a busy service, memory pressure): run again after <paramref name="delay"/>. This run does not count
    /// as an attempt, but failed attempts before it still do — a job that alternates between failing and waiting still
    /// runs out of attempts (unlike <see cref="Continue"/>, which starts the count again).</summary>
    public static JobOutcome Defer(TimeSpan delay) => new(JobOutcomeKind.Continue, Delay: delay) { GivesBackAttempt = true };
}

public sealed class JobContext
{
    public required Guid Id { get; init; }
    public required string Kind { get; init; }
    public required string Lane { get; init; }
    public required JsonObject Payload { get; init; }
    public required int Attempt { get; init; }
    public required int MaxAttempts { get; init; }
    public Guid? OwnerId { get; init; }
    public required IServiceProvider Services { get; init; }
    internal Func<object, Task>? ProgressWriter { get; init; }
    internal Func<NpgsqlTransaction, JsonObject, Task>? StateWriter { get; init; }
    internal Func<bool>? TimeUp { get; init; }

    public Task Progress(object progress) => ProgressWriter?.Invoke(progress) ?? Task.CompletedTask;

    /// <summary>Keeps in the payload how far the job has come, in the transaction of the step it is about: a later run (after
    /// <see cref="JobOutcome.Continue"/>, a failure, a time limit, a restart) goes on from there and repeats nothing. Throws
    /// when the job is no longer this run's (cancelled, or taken back): the step is rolled back, whoever has the job does it.</summary>
    public async Task Keep(NpgsqlTransaction tx, JsonObject state)
    {
        foreach (var (k, v) in state) Payload[k] = v?.DeepClone();
        if (StateWriter is { } write) await write(tx, Payload);
    }

    /// <summary>The last attempt: a failure of this run is the job's.</summary>
    public bool LastAttempt => Attempt >= MaxAttempts;

    /// <summary>The run's time limit has come (its token is cancelled) — not the server's stop, after which the job runs again,
    /// nor its cancellation.</summary>
    public bool OutOfTime => TimeUp?.Invoke() == true;
    public T Get<T>(string key, T fallback = default!) =>
        Payload.TryGetPropertyValue(key, out var v) && v is not null ? v.Deserialize<T>(Json.Options) ?? fallback : fallback;
}

/// <summary>A job kind. Handlers are registered with services.AddJobHandler&lt;T&gt;() and resolved per run (scoped).</summary>
public interface IJobHandler
{
    string Kind { get; }
    string Lane { get; }
    /// <summary>How long one run may take when the queue settings name no limit for the kind (null = the lane's;
    /// <see cref="JobLimits"/>). At the limit the token is cancelled.</summary>
    TimeSpan? TimeLimit => null;
    /// <summary>The fields of this kind's payload, result and progress whose values describe the work and are no one's
    /// business data — a message's name, an SLA job's step, a backup's counts (<see cref="JobData.All"/>: every field):
    /// the queue page shows their values to the people who manage the queue; of every other field it shows the name and
    /// ids only (<see cref="JobData"/>). Paths from the data's root, parts joined with a dot (<c>items.id</c>).</summary>
    IReadOnlyCollection<string> ShownFields => [];
    Task<JobOutcome> Handle(JobContext job, CancellationToken ct);
}

public sealed class JobRow
{
    public Guid Id { get; set; }
    public string Lane { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "";
    public int Priority { get; set; }
    public DateTime RunAt { get; set; }
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; }
    public Guid? OwnerId { get; set; }
    public string? DedupeKey { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    /// <summary>When the current (or last) run started; <see cref="StartedAt"/> is the first.</summary>
    public DateTime? RunStartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public JsonNode? Progress { get; set; }
    public JsonNode? Payload { get; set; }
    public JsonNode? Result { get; set; }
}

public sealed class JobQueue(Db db, Backlog backlog)
{
    public const string Channel = "raval_jobs";

    /// <summary>Told of each job queued that is due now, once it is committed (the web edition, where no worker waits for the
    /// notice: <see cref="Raval.App.Web.WebWork"/>).</summary>
    internal Action? Due { get; set; }

    private void Tell(EnqueueOptions options)
    {
        if (Due is { } due && (options.RunAt is null || options.RunAt <= DateTime.UtcNow)) db.AfterCommit(due);
    }

    /// <summary>Queues a job. Inside a business transaction pass <paramref name="tx"/> so the job exists only if the change commits.
    /// With a dedupe key, a queued or running job with the same key is reused. With <see cref="EnqueueOptions.Admit"/> and an
    /// owner, a full backlog refuses it (<see cref="QueueFullException"/>, 429 with Retry-After).</summary>
    public async Task<Guid> Enqueue(string lane, string kind, object payload, EnqueueOptions? options = null, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        options ??= new();
        if (options.Admit && options.OwnerId is { } owner)
        {
            if (tx is not null) await backlog.Admit(tx.Connection!, tx, lane, owner, options.Priority, ct);
            else
            {
                await using var c = await db.OpenAsync(ct);
                await backlog.Admit(c, null, lane, owner, options.Priority, ct);
            }
        }
        var id = Uuid7.New();
        const string sql = """
            insert into core.jobs (id, lane, kind, payload, priority, run_at, owner_id, dedupe_key, max_attempts)
            values (@id, @lane, @kind, @payload, @priority, coalesce(@runAt, now()), @owner, @dedupe, @max)
            on conflict (dedupe_key) where dedupe_key is not null and status in ('queued','running') do nothing
            returning id
            """;
        var args = new
        {
            id, lane, kind,
            payload = new Jsonb(payload as JsonNode ?? JsonSerializer.SerializeToNode(payload, Json.Options)),
            priority = options.Priority, runAt = options.RunAt, owner = options.OwnerId, dedupe = options.DedupeKey, max = options.MaxAttempts,
        };
        Guid? inserted;
        if (tx is not null)
        {
            inserted = await tx.Connection!.ExecuteScalarAsync<Guid?>(tx.Cmd(sql, args, ct));
            await tx.Connection!.ExecuteAsync(tx.Cmd("select pg_notify(@ch, @lane)", new { ch = Channel, lane }, ct));
        }
        else
        {
            await using var c = await db.OpenAsync(ct);
            inserted = await c.ExecuteScalarAsync<Guid?>(new CommandDefinition(sql, args, cancellationToken: ct));
            await c.ExecuteAsync("select pg_notify(@ch, @lane)", new { ch = Channel, lane });
        }
        Tell(options);
        if (inserted is null && options.DedupeKey is not null)
            return await db.Scalar<Guid>("select id from core.jobs where dedupe_key = @k and status in ('queued','running') limit 1", new { k = options.DedupeKey }, ct);
        return inserted ?? id;
    }

    /// <summary>The notice (on <see cref="Channel"/>) that stops a cancelled job's run on whichever server runs it.</summary>
    public const string AbortNotice = "abort:";

    /// <summary>
    /// Cancels a queued or running job (1 if it was either). A running one is stopped where it runs: the caller's server
    /// at once (<see cref="JobWorker.Abort"/>), every server on the notice <see cref="AbortNotice"/>, and at the latest at
    /// its next heartbeat, which finds the job no longer the worker's. Its run's outcome is not recorded over the cancel.
    /// </summary>
    public Task<int> Cancel(Guid id, CancellationToken ct = default) =>
        db.Tx(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(tx.Cmd("""
                update core.jobs set status = 'cancelled', finished_at = now(), locked_by = null, locked_until = null
                where id = @id and status in ('queued', 'running')
                """, new { id }, ct));
            if (n > 0) await c.ExecuteAsync(tx.Cmd("select pg_notify(@ch, @notice)", new { ch = Channel, notice = AbortNotice + id }, ct));
            return n;
        }, ct);

    /// <summary>
    /// Queues a failed, dead or cancelled job again with all its attempts (1 if it was). Not while the same work (its
    /// dedupe key) is queued or running again: that job does it.
    /// </summary>
    public Task<int> Retry(Guid id, CancellationToken ct = default) =>
        db.Tx(async (c, tx) =>
        {
            var lane = await c.ExecuteScalarAsync<string?>(tx.Cmd("""
                update core.jobs j set status = 'queued', run_at = now(), attempts = 0, last_error = null, finished_at = null,
                       locked_by = null, locked_until = null
                where j.id = @id and j.status in ('failed', 'dead', 'cancelled')
                  and (j.dedupe_key is null or not exists (
                        select 1 from core.jobs o where o.dedupe_key = j.dedupe_key and o.status in ('queued', 'running')))
                returning j.lane
                """, new { id }, ct));
            if (lane is null) return 0;
            await c.ExecuteAsync(tx.Cmd("select pg_notify(@ch, @lane)", new { ch = Channel, lane }, ct));
            Tell(new());
            return 1;
        }, ct);

    public Task<JobRow?> Get(Guid id, CancellationToken ct = default) =>
        db.One<JobRow>("select id, lane, kind, status, priority, run_at, attempts, max_attempts, owner_id, dedupe_key, last_error, created_at, started_at, run_started_at, finished_at, progress, payload, result from core.jobs where id = @id", new { id }, ct);
}

/// <summary>A registered job kind: its handler's type and lane, the handler's own time limit and the fields of its data the
/// queue page shows (<see cref="IJobHandler.ShownFields"/>).</summary>
public sealed record JobKind(Type Type, string Lane, TimeSpan? TimeLimit, IReadOnlySet<string> Shown);

/// <summary>Registry of handlers by kind (with the handler's own time limit, for the queue page and the health check —
/// a run reads it from the handler itself — and the fields of its data the queue page shows).</summary>
public sealed class JobRegistry
{
    private readonly ConcurrentDictionary<string, JobKind> _kinds = new();
    public void Add(string kind, string lane, Type type, TimeSpan? timeLimit = null, IEnumerable<string>? shown = null) =>
        _kinds[kind] = new(type, lane, timeLimit, (shown ?? []).ToHashSet(StringComparer.Ordinal));
    /// <summary>Registers a handler as it describes itself.</summary>
    public void Add(IJobHandler handler) => Add(handler.Kind, handler.Lane, handler.GetType(), handler.TimeLimit, handler.ShownFields);
    public bool TryGet(string kind, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out JobKind h) => _kinds.TryGetValue(kind, out h);
    public IEnumerable<(string Kind, string Lane)> Kinds => _kinds.Select(k => (k.Key, k.Value.Lane));
    public IEnumerable<(string Kind, string Lane, TimeSpan? TimeLimit)> Limits => _kinds.Select(k => (k.Key, k.Value.Lane, k.Value.TimeLimit));
    /// <summary>What the queue page shows of a job's data (<see cref="JobData"/>): of a kind no handler here knows, names and ids only.</summary>
    public JsonNode? Shown(string kind, JsonNode? data) => JobData.Show(data, _kinds.TryGetValue(kind, out var h) ? h.Shown : null);
}

public static class JobServiceExtensions
{
    public static IServiceCollection AddJobHandler<T>(this IServiceCollection services) where T : class, IJobHandler
    {
        services.AddScoped<T>();
        services.AddSingleton(new JobHandlerRegistration(typeof(T)));
        return services;
    }

    /// <summary>A job enqueued on a fixed interval (dedupe key = kind, so at most one is waiting).</summary>
    public static IServiceCollection AddRecurringJob(this IServiceCollection services, string kind, string lane, TimeSpan every, int priority = 0)
    {
        services.AddSingleton(new RecurringJob(kind, lane, every, null, priority));
        return services;
    }

    /// <summary>A job enqueued once a day at a Tehran time ("02:00"), or a time read from settings at run time.</summary>
    public static IServiceCollection AddDailyJob(this IServiceCollection services, string kind, string lane, Func<IServiceProvider, Task<string?>> at, int priority = 0)
    {
        services.AddSingleton(new RecurringJob(kind, lane, null, at, priority));
        return services;
    }
}

public sealed record JobHandlerRegistration(Type Type);
public sealed record RecurringJob(string Kind, string Lane, TimeSpan? Every, Func<IServiceProvider, Task<string?>>? DailyAt, int Priority)
{
    /// <summary>What the dedupe key of a regular round's job starts with, and nobody else's (a run of the same kind someone
    /// asked for has a key of its own, or none).</summary>
    public const string Key = "recurring:";
}
