using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;

namespace Raval.Modules.Admin;

/// <summary>What a request of the dead-letter view applies to: the failed and dead jobs of a lane, a kind, a status
/// (failed or dead) and an error signature (<see cref="DeadLetterService.Signature"/>), each optional, or the jobs named.</summary>
public sealed record DeadLetterFilter(string? Lane = null, string? Kind = null, string? Status = null, string? Error = null, Guid[]? Ids = null);

/// <summary>
/// The dead-letter view of the queue: failed jobs (a handler's clear error) and dead ones (out of attempts), grouped by
/// lane, kind, status and error signature with counts, the jobs of a group, and audited bulk retry and discard. Retry
/// queues a job again with all its attempts — one job per dedupe key, and none whose work is queued or running again.
/// Discard cancels: the retention of finished jobs removes the job later (<c>RetentionSettings.JobsDoneDays</c>) and until
/// then the jobs tab can run it again. A job's data is shown as the queue page shows it to people without business rights:
/// field names, ids and the fields its handler names, secrets hidden (<see cref="JobData"/>).
/// </summary>
public sealed class DeadLetterService(Db db, JobRegistry registry)
{
    /// <summary>
    /// The error with what changes from one job to the next taken out — ids, long hexadecimal runs and numbers (Latin,
    /// Persian or Arabic digits) — so that one failure of many jobs is one group. SQL, so that the groups and the bulk
    /// actions agree; a job without an error has the signature «—».
    /// </summary>
    internal static string Signature(string alias) => $$"""
        regexp_replace(regexp_replace(regexp_replace(left(coalesce(nullif({{alias}}.last_error, ''), '—'), 400),
          '[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}', '…', 'g'),
          '[0-9a-fA-F]{16,}', '…', 'g'), '[0-9۰-۹٠-٩]+', '#', 'g')
        """;

    private const string Where = """
        j.status in ('failed', 'dead')
          and (@lane::text is null or j.lane = @lane) and (@kind::text is null or j.kind = @kind)
          and (@status::text is null or j.status = @status) and (@ids::uuid[] is null or j.id = any(@ids))
        """;

    private static readonly string Matching = Where + $" and (@error::text is null or {Signature("j")} = @error)";

    private const string JobColumns = "id, lane, kind, status, priority, run_at, attempts, max_attempts, owner_id, dedupe_key, last_error, created_at, started_at, run_started_at, finished_at, progress";

    /// <summary>The filter as query arguments (blank = any), refused when it names a status other than failed or dead.</summary>
    internal static DynamicParameters Args(DeadLetterFilter? f)
    {
        static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var status = Clean(f?.Status);
        if (status is not (null or "failed" or "dead"))
            throw ApiException.Validation(new Dictionary<string, string[]> { ["status"] = ["وضعیت باید failed (ناموفق) یا dead (متوقف پس از تلاش‌ها) باشد."] });
        if (f?.Ids is { Length: > 1000 })
            throw ApiException.Validation(new Dictionary<string, string[]> { ["ids"] = ["در هر درخواست حداکثر ۱۰۰۰ کار."] });
        var args = new DynamicParameters();
        args.Add("lane", Clean(f?.Lane));
        args.Add("kind", Clean(f?.Kind));
        args.Add("status", status);
        // the signature is matched as it was given (it may end with a space)
        args.Add("error", string.IsNullOrEmpty(f?.Error) ? null : f.Error);
        args.Add("ids", f?.Ids is { Length: > 0 } ids ? ids : null);
        return args;
    }

    /// <summary>The groups (newest failure first) with the counts of the filter's failed and dead jobs.</summary>
    public async Task<JsonObject> Groups(DeadLetterFilter filter, CancellationToken ct)
    {
        var args = Args(filter);
        var groups = await db.Rows($"""
            select lane, kind, status, error, count(*)::int as count, min(finished_at) as first_at, max(finished_at) as last_at,
                   (array_agg(last_error order by finished_at desc nulls last, id desc))[1] as sample_error
            from (select j.id, j.lane, j.kind, j.status, j.finished_at, j.last_error, {Signature("j")} as error from core.jobs j where {Where}) d
            where (@error::text is null or error = @error)
            group by lane, kind, status, error
            order by max(finished_at) desc nulls last, kind
            limit 300
            """, args, ct);
        var totals = await db.Row($"""
            select count(*) filter (where j.status = 'failed')::int as failed, count(*) filter (where j.status = 'dead')::int as dead
            from core.jobs j where {Matching}
            """, args, ct);
        foreach (var g in groups)
            if (g["sampleError"] is JsonValue sample) g["sampleError"] = JobData.Error(sample.GetValue<string>());
        return new JsonObject
        {
            ["failed"] = totals?["failed"]?.DeepClone() ?? 0,
            ["dead"] = totals?["dead"]?.DeepClone() ?? 0,
            ["groups"] = new JsonArray(groups.Cast<JsonNode?>().ToArray()),
        };
    }

    /// <summary>The jobs of the filter, newest failure first (their progress as <see cref="JobData"/> shows it).</summary>
    public async Task<Paged<JobRow>> Jobs(DeadLetterFilter filter, PageQuery page, CancellationToken ct)
    {
        var args = Args(filter);
        args.Add("size", page.SafeSize);
        args.Add("offset", page.Offset);
        var items = (await db.Query<JobRow>($"select {JobColumns} from core.jobs j where {Matching} order by finished_at desc nulls last, id limit @size offset @offset", args, ct)).ToList();
        foreach (var j in items)
        {
            j.Progress = registry.Shown(j.Kind, j.Progress);
            j.LastError = JobData.Error(j.LastError);
        }
        var total = await db.Scalar<long>($"select count(*) from core.jobs j where {Matching}", args, ct);
        return new Paged<JobRow>(items, total, page.SafePage, page.SafeSize);
    }

    /// <summary>Queues the filter's jobs again (in the caller's transaction, which also wakes their lanes on commit).</summary>
    public async Task<(int Matched, int Retried)> Retry(DeadLetterFilter filter, NpgsqlTransaction tx, CancellationToken ct)
    {
        var r = await tx.Connection!.QuerySingleAsync<(int Matched, int Retried, string[] Lanes)>(tx.Cmd($$"""
            with matched as (
              select j.id, j.dedupe_key, j.finished_at from core.jobs j where {{Matching}}
            ), pick as (
              -- one job per dedupe key (its newest), and none whose work is queued or running again
              select distinct on (coalesce(m.dedupe_key, m.id::text)) m.id
              from matched m
              where m.dedupe_key is null
                 or not exists (select 1 from core.jobs o where o.dedupe_key = m.dedupe_key and o.status in ('queued', 'running'))
              order by coalesce(m.dedupe_key, m.id::text), m.finished_at desc nulls last, m.id desc
            ), queued as (
              update core.jobs j set status = 'queued', run_at = now(), attempts = 0, last_error = null, finished_at = null,
                     locked_by = null, locked_until = null
              from pick where j.id = pick.id and j.status in ('failed', 'dead')
              returning j.lane
            )
            select (select count(*)::int from matched), (select count(*)::int from queued),
                   coalesce((select array_agg(distinct lane) from queued), '{}')
            """, Args(filter), ct));
        foreach (var lane in r.Lanes)
            await tx.Connection!.ExecuteAsync(tx.Cmd("select pg_notify(@ch, @lane)", new { ch = JobQueue.Channel, lane }, ct));
        return (r.Matched, r.Retried);
    }

    /// <summary>Cancels the filter's jobs (in the caller's transaction).</summary>
    public Task<int> Discard(DeadLetterFilter filter, NpgsqlTransaction tx, CancellationToken ct) =>
        tx.Connection!.ExecuteScalarAsync<int>(tx.Cmd($"""
            with gone as (update core.jobs j set status = 'cancelled', finished_at = now() where {Matching} returning 1)
            select count(*)::int from gone
            """, Args(filter), ct));

    private static object Details(DeadLetterFilter f, object counts) =>
        new { filter = new { f.Lane, f.Kind, f.Status, f.Error, ids = f.Ids?.Length }, counts };

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/queue", "admin");
        g.MapGet("/dead-letters", async (string? lane, string? kind, string? status, UserContext who, AccessService access, DeadLetterService dlq, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            return Results.Ok(await dlq.Groups(new DeadLetterFilter(lane, kind, status), ct));
        });
        g.MapGet("/dead-letters/jobs", async (string? lane, string? kind, string? status, string? error, int? page, int? pageSize,
            UserContext who, AccessService access, DeadLetterService dlq, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            return Results.Ok(await dlq.Jobs(new DeadLetterFilter(lane, kind, status, error), new PageQuery(page ?? 1, pageSize ?? 20), ct));
        });
        g.MapPost("/dead-letters/retry", async (DeadLetterFilter filter, UserContext who, AccessService access, DeadLetterService dlq, AuditService audit, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            var (matched, retried) = await db.Tx(async (_, tx) =>
            {
                var r = await dlq.Retry(filter, tx, ct);
                await audit.Write(who, "queue.bulk_retry", "job", null, Details(filter, new { r.Matched, r.Retried }), tx: tx, ct: ct);
                return r;
            }, ct);
            return Results.Ok(new { matched, retried, skipped = matched - retried });
        });
        g.MapPost("/dead-letters/discard", async (DeadLetterFilter filter, UserContext who, AccessService access, DeadLetterService dlq, AuditService audit, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            var discarded = await db.Tx(async (_, tx) =>
            {
                var n = await dlq.Discard(filter, tx, ct);
                await audit.Write(who, "queue.bulk_discard", "job", null, Details(filter, new { discarded = n }), tx: tx, ct: ct);
                return n;
            }, ct);
            return Results.Ok(new { discarded });
        });
        // one job with its data as people without business rights may see it (JobData: managing the queue gives none —
        // the operator's level, a system administrator's under separation of duties); who looked is audited
        g.MapGet("/jobs/{id:guid}", async (Guid id, UserContext who, AccessService access, JobQueue queue, JobRegistry registry, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            var job = await queue.Get(id, ct) ?? throw ApiException.NotFound("کار پیدا نشد.");
            job.Payload = registry.Shown(job.Kind, job.Payload);
            job.Result = registry.Shown(job.Kind, job.Result);
            job.Progress = registry.Shown(job.Kind, job.Progress);
            job.LastError = JobData.Error(job.LastError);
            await audit.Write(who, "queue.job_viewed", "job", id.ToString(), new { job.Kind, job.Status }, ct: ct);
            return Results.Ok(job);
        });
    }
}
