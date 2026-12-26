using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Identity;

namespace Raval.Modules.Bpm.Api;

/// <summary>Incidents a bulk retry or cancel acts on, and the reason of a cancel.</summary>
public sealed record IncidentBulkRequest(Guid[]? Ids, string? Reason);

/// <summary>What happened to one incident of a bulk action: done, or the Persian reason it was not (and its error code).</summary>
public sealed record IncidentBulkItem(Guid IncidentId, bool Ok, string? Error, string? Code);

/// <summary>
/// /api/incidents — the failures of the cases a person monitors, across cases: the list with filters (process, step, kind,
/// age), and retry or cancel of the selected ones, each through the same engine call, checks and audit as on the case page.
/// </summary>
public static class IncidentEndpoints
{
    public const int BulkLimit = 100;

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/incidents", "instances");
        g.MapGet("/", async ([AsParameters] IncidentQuery q, UserContext who, ProcessQueries queries, CancellationToken ct) =>
            Results.Ok(await queries.Incidents(who, q, ct)));
        g.MapPost("/retry", (IncidentBulkRequest input, UserContext who, Db db, ProcessQueries queries, ProcessEngine engine, AuditService audit, ILoggerFactory logs, CancellationToken ct) =>
            Bulk("retry", input, who, db, queries, engine, audit, logs, ct));
        g.MapPost("/cancel", (IncidentBulkRequest input, UserContext who, Db db, ProcessQueries queries, ProcessEngine engine, AuditService audit, ILoggerFactory logs, CancellationToken ct) =>
            Bulk("cancel", input, who, db, queries, engine, audit, logs, ct));
    }

    /// <summary>
    /// Retry (each incident again, as the case page's «تلاش دوباره») or cancel (the case of each incident still unresolved,
    /// once per case, with the reason it requires) over the selected incidents: each in a transaction of its own, so one
    /// refused (no ManageInstances on its case, already resolved, the case closed) does not stop the others. The answer lists
    /// every incident with its result; the engine audits each retry or cancel, and the bulk action is audited too.
    /// </summary>
    private static async Task<IResult> Bulk(string action, IncidentBulkRequest input, UserContext who, Db db, ProcessQueries queries, ProcessEngine engine,
        AuditService audit, ILoggerFactory logs, CancellationToken ct)
    {
        who.Require();
        var ids = (input.Ids ?? []).Distinct().ToList();
        if (ids.Count == 0) throw ApiException.BadRequest("خطایی انتخاب نشده است.");
        if (ids.Count > BulkLimit) throw ApiException.BadRequest($"در هر بار حداکثر {PersianText.FormatNumber(BulkLimit)} خطا را می‌توانید انتخاب کنید.");
        var reason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
        // cancelling cases in bulk says why, in each case's history and the audit
        if (action == "cancel" && reason is null) throw ApiException.BadRequest("دلیل لغو پرونده‌ها را بنویسید.");
        var cases = (await db.Query<(Guid Id, Guid InstanceId)>("select id, instance_id from bpm.incidents where id = any(@ids)", new { ids = ids.ToArray() }, ct))
            .ToDictionary(x => x.Id, x => x.InstanceId);
        var log = logs.CreateLogger("Raval.Process.Incidents");
        var results = new Dictionary<Guid, IncidentBulkItem>();
        // a case is cancelled once: its other selected incidents share that result (a refusal is not shared — the next
        // incident of the case may still be unresolved where this one was not)
        var cancelled = new Dictionary<Guid, IncidentBulkItem>();
        foreach (var id in ids)
        {
            if (!cases.TryGetValue(id, out var instanceId))
            {
                results[id] = new IncidentBulkItem(id, false, "خطا پیدا نشد.", "not_found");
                continue;
            }
            if (action == "cancel" && cancelled.TryGetValue(instanceId, out var same))
            {
                results[id] = same with { IncidentId = id };
                continue;
            }
            IncidentBulkItem item;
            try
            {
                // an incident of a case the person does not monitor is as an unknown one: its case is not named
                ProcessQueries.Rights? rights = null;
                try { rights = (await queries.Instance(who, instanceId, ct)).Rights; }
                catch (ApiException e) when (e.Status == 404) { }
                if (rights is not { Monitor: true }) item = new IncidentBulkItem(id, false, "خطا پیدا نشد.", "not_found");
                else if (!rights.Manage)
                {
                    var refusal = ProcessQueries.ManageRefusal(rights);
                    item = new IncidentBulkItem(id, false, refusal.Message, rights.Subject ? refusal.Code : "forbidden");
                }
                else
                {
                    if (action == "retry") await engine.RetryIncidents(who, instanceId, id, ct);
                    else await engine.Cancel(who, instanceId, reason, id, ct);
                    item = new IncidentBulkItem(id, true, null, null);
                }
            }
            catch (ApiException e)
            {
                var detail = e.Errors is { Count: > 0 } errors ? string.Join(" ", errors.SelectMany(x => x.Value)) : e.Message;
                item = new IncidentBulkItem(id, false, detail, e.Code);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "bulk {Action} of incident {Incident} failed", action, id);
                item = new IncidentBulkItem(id, false, "خطای پیش‌بینی‌نشده؛ دوباره تلاش کنید.", "error");
            }
            results[id] = item;
            if (action == "cancel" && item.Ok) cancelled[instanceId] = item;
        }
        var list = ids.Select(id => results[id]).ToList();
        var done = list.Count(r => r.Ok);
        await audit.Write(who, "process.incidents_bulk", "incident", null,
            new { action, count = ids.Count, done, failed = ids.Count - done, cases = cancelled.Count, reason }, ct: ct);
        return Results.Ok(new { results = list, done, failed = ids.Count - done });
    }
}

/// <summary>
/// Tells a process's monitors of its new incidents: queued when an incident is raised (one job per process at a time,
/// <see cref="EngineRun.IncidentNoticeKind"/>; <see cref="IncidentNoticeSweepJob"/> queues what that missed), at most one
/// notice per process every half hour (<c>bpm.incident_notices</c>);
/// each incident is told once (<c>bpm.incidents.noticed_at</c>). The monitors are the people granted MonitorInstances on
/// the process (named on its permissions); each hears only of the incidents of cases they monitor (row filters, unique
/// permissions). Every monitor is weighed before the notice is limited to <see cref="MaxRecipients"/> of those who monitor
/// a case of the incidents — the ones whose grant is limited to some cases (a branch's monitor) before those who see every
/// case. The notice names no error text — it may go out by email or SMS — and links to the incidents list.
/// </summary>
public sealed class IncidentNoticeJob(Db db, ProcessEngine engine, AccessService access, PrincipalDirectory directory, Notifier notifier, ProcessClock clock,
    ILogger<IncidentNoticeJob> log) : IJobHandler
{
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(30);
    public const string NotificationKind = "process.incident";
    /// <summary>Most monitors one notice goes to (of those who monitor a case of its incidents).</summary>
    public const int MaxRecipients = 50;
    /// <summary>Most monitors of a process weighed for a notice (the directory's own bound on the people of a grant).</summary>
    public const int MaxMonitors = 1000;
    public string Kind => EngineRun.IncidentNoticeKind;
    public string Lane => Lanes.Engine;

    private sealed class Fresh
    {
        public Guid Id { get; set; }
        public Guid InstanceId { get; set; }
        public string? NodeId { get; set; }
        public string? NodeName { get; set; }
        public string? Number { get; set; }
    }

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        if (job.Payload["processId"].G() is not { } processId) return JobOutcome.Fail("the job names no process");
        var now = clock.UtcNow;
        var last = await db.Scalar<DateTime?>("select notified_at from bpm.incident_notices where process_id = @processId", new { processId }, ct);
        if (last is { } at && now < at + Every) return JobOutcome.Continue(at + Every - now);
        var p = await db.One<ProcessRow>($"select {ProcessRow.Columns} from bpm.processes where id = @processId", new { processId }, ct);
        if (p is null) return JobOutcome.Done();
        var fresh = (await db.Query<Fresh>("""
            select x.id, x.instance_id, x.node_id, i.number,
                   (select a.node_name from bpm.activity_log a where a.instance_id = x.instance_id and a.node_id = x.node_id order by a.id desc limit 1) as node_name
            from bpm.incidents x join bpm.instances i on i.id = x.instance_id
            where i.process_id = @processId and x.resolved_at is null and x.noticed_at is null
            order by x.created_at, x.id limit 500
            """, new { processId }, ct)).ToList();
        if (fresh.Count == 0) return JobOutcome.Done(new JsonObject { ["incidents"] = 0, ["told"] = 0 });

        var cases = new Dictionary<Guid, InstanceRow?>();
        foreach (var id in fresh.Select(x => x.InstanceId).Distinct())
            cases[id] = await db.One<InstanceRow>($"select {InstanceRow.Columns} from bpm.instances where id = @id", new { id }, ct);
        var byCase = fresh.GroupBy(x => x.InstanceId).ToList();
        // every monitor is weighed, not only the first MaxRecipients: most of them may monitor other cases (each branch's
        // monitor its own branch's, row filters), and the case's own monitor must not be crowded out by them
        var monitors = await directory.UsersWith(p.SecurableId, Perm.MonitorInstances, MaxMonitors, ct);
        if (monitors.Count >= MaxMonitors)
            log.LogWarning("process {Process} has more than {Max} monitors; its incident notices weigh {Max} of them", p.Id, MaxMonitors, MaxMonitors);
        var people = await ContextsOf(monitors, ct);
        var told = new List<(Guid UserId, List<Fresh> Seen, bool All)>();
        foreach (var userId in monitors)
        {
            if (!people.TryGetValue(userId, out var who)) continue;
            // the person's access on the process is read once, then held against each case (unique permissions apart)
            var rows = await access.Rows(who, p.SecurableId, Perm.MonitorInstances, ct);
            var seen = new List<Fresh>();
            foreach (var group in byCase)
                if (cases[group.Key] is { } row
                    && (row.SecurableId is null ? ProcessEngine.Reaches(who, rows, row) : await engine.RowGrant(who, row, p, Perm.MonitorInstances, ct)))
                    seen.AddRange(group);
            if (seen.Count > 0) told.Add((userId, seen, rows.All));
        }
        // at most MaxRecipients of them: those who monitor only some cases (these among them) before those who see every case
        var notices = told.OrderBy(x => x.All).ThenBy(x => x.UserId).Take(MaxRecipients)
            .Select(x => new NotificationInput(x.UserId, NotificationKind, $"خطا در فرایند {p.Name}",
                Body(x.Seen.Count, x.Seen[^1].Number, x.Seen[^1].NodeName ?? x.Seen[^1].NodeId),
                $"/cases/incidents?process={p.Id}", new { processId = p.Id, count = x.Seen.Count, instanceId = x.Seen[^1].InstanceId }))
            .ToList();
        await db.Tx(async (c, tx) =>
        {
            foreach (var n in notices) await notifier.Add(tx, n, ct);
            await c.ExecuteAsync(tx.Cmd("update bpm.incidents set noticed_at = @now where id = any(@ids)", new { now, ids = fresh.Select(x => x.Id).ToArray() }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.incident_notices (process_id, notified_at, incidents) values (@processId, @now, @n)
                on conflict (process_id) do update set notified_at = excluded.notified_at, incidents = bpm.incident_notices.incidents + excluded.incidents
                """, new { processId, now, n = fresh.Count }, ct));
        }, ct);
        await notifier.Flush();
        // an incident raised while this ran found this job queued or running and queued none: it is told after the half hour
        var left = await db.Scalar<bool>("""
            select exists (select 1 from bpm.incidents x join bpm.instances i on i.id = x.instance_id
                           where i.process_id = @processId and x.resolved_at is null and x.noticed_at is null)
            """, new { processId }, ct);
        return left ? JobOutcome.Continue(Every) : JobOutcome.Done(new JsonObject { ["incidents"] = fresh.Count, ["told"] = notices.Count });
    }

    /// <summary>«۳ خطای تازه؛ آخرین در پروندهٔ 1405-00012، مرحلهٔ «استعلام ثبت احوال».»</summary>
    public static string Body(int count, string? number, string? step) =>
        $"{PersianText.FormatNumber(count)} خطای تازه؛ آخرین در {ProcessText.Case(number)}" + (string.IsNullOrWhiteSpace(step) ? "." : $"، مرحلهٔ «{step}».");

    /// <summary>Queues the notice of a process (a queued or running one is reused).</summary>
    public static Task<Guid> Queue(JobQueue queue, Guid processId, DateTime runAt, CancellationToken ct) =>
        queue.Enqueue(Lanes.Engine, EngineRun.IncidentNoticeKind, new { processId },
            new EnqueueOptions(Priority: 10, RunAt: runAt, DedupeKey: EngineRun.IncidentNoticeKey(processId), MaxAttempts: 3), ct: ct);

    /// <summary>The people behind user ids, as the access checks see them (those gone or disabled left out).</summary>
    private async Task<Dictionary<Guid, UserContext>> ContextsOf(IReadOnlyCollection<Guid> userIds, CancellationToken ct) =>
        (await db.Query<(Guid Id, string Username, string DisplayName, Guid? OrgUnitId, bool IsSystemAdmin)>("""
            select id, username::text, display_name, org_unit_id, is_system_admin from iam.users where id = any(@ids) and deleted_at is null and status = 'active'
            """, new { ids = userIds.ToArray() }, ct))
        .ToDictionary(u => u.Id, u => UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, "incident-notice")));
}

/// <summary>
/// Every half hour, queues the notice of each process with incidents not yet told: an incident raised while its process's
/// notice job was finishing found that job running and queued none, and a notice job that failed for good left its
/// incidents untold. The notice job itself keeps the half hour between two notices of a process.
/// </summary>
public sealed class IncidentNoticeSweepJob(Db db, JobQueue queue, ProcessClock clock) : IJobHandler
{
    public const string KindName = "bpm.incident-notice-sweep";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var processes = (await db.Query<Guid>("""
            select distinct i.process_id from bpm.incidents x join bpm.instances i on i.id = x.instance_id
            where x.resolved_at is null and x.noticed_at is null
            """, ct: ct)).ToList();
        foreach (var processId in processes) await IncidentNoticeJob.Queue(queue, processId, clock.UtcNow, ct);
        return JobOutcome.Done(new JsonObject { ["processes"] = processes.Count });
    }
}
