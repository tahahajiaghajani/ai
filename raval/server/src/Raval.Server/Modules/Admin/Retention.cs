using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Settings;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>
/// Data retention (RetentionSettings): finished jobs, old notifications (and their deliveries), AI usage rows,
/// stale sessions and run histories are removed in small batches; the audit log is never touched unless
/// AuditYears is set, and then only through the checkpointed archive (<see cref="AuditChainService.Prune"/>).
/// 0 days means "keep forever".
/// </summary>
public sealed class RetentionService(Db db, SettingsService settings, AuditChainService chain, AuditService audit)
{
    private async Task<long> Batched(string table, string where, object args, CancellationToken ct)
    {
        long total = 0;
        while (true)
        {
            // ctid batches keep each statement short (no long locks on busy tables)
            var n = await db.Exec($"delete from {table} where ctid = any(array(select ctid from {table} where {where} limit 5000))", args, ct);
            total += n;
            if (n < 5000) return total;
        }
    }

    public async Task<JsonObject> Run(CancellationToken ct)
    {
        var s = await settings.Get<RetentionSettings>(ct);
        var r = new JsonObject();
        if (s.JobsDoneDays > 0)
            r["jobsDone"] = await Batched("core.jobs", "status in ('done', 'cancelled') and finished_at < now() - make_interval(days => @d)", new { d = s.JobsDoneDays }, ct);
        if (s.JobsFailedDays > 0)
            r["jobsFailed"] = await Batched("core.jobs", "status in ('failed', 'dead') and finished_at < now() - make_interval(days => @d)", new { d = s.JobsFailedDays }, ct);
        if (s.NotificationsDays > 0)
            r["notifications"] = await Batched("core.notifications", "created_at < now() - make_interval(days => @d)", new { d = s.NotificationsDays }, ct);
        if (s.AiUsageDays > 0)
            r["aiUsage"] = await Batched("ai.usage", "at < now() - make_interval(days => @d)", new { d = s.AiUsageDays }, ct);
        r["sessions"] = await Batched("iam.sessions", "(revoked_at is not null and revoked_at < now() - interval '30 days') or expires_at < now() - interval '30 days'", new { }, ct);
        r["directoryRuns"] = await Batched("iam.directory_sync_runs", "started_at < now() - interval '180 days'", new { }, ct);
        r["backupRows"] = await Batched("core.backups", "status in ('deleted', 'failed') and started_at < now() - interval '365 days'", new { }, ct);
        r["accessRequests"] = await Batched("iam.access_requests", "status <> 'pending' and created_at < now() - interval '3 years'", new { }, ct);
        r["audit"] = await chain.Prune(s.AuditYears, ct);
        await audit.Log(UserContext.System(), "retention.completed", null, null, r, ct: ct);
        return r;
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/retention", "admin");
        g.MapPost("/run", async (UserContext who, AccessService access, JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageDataRetention, ct);
            var job = await queue.Enqueue(Lanes.System, RetentionJob.KindName, new { manual = true, by = who.Id },
                new EnqueueOptions(Priority: 5, OwnerId: who.Id, DedupeKey: "retention-manual", MaxAttempts: 1), ct: ct);
            await audit.Log(who, "retention.requested", null, job.ToString(), ct: ct);
            return Results.Ok(new { jobId = job });
        });
        g.MapGet("/status", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageDataRetention, Perm.ViewSystemHealth);
            return Results.Ok(new
            {
                lastRun = await db.Row("select id, status, finished_at, result, last_error from core.jobs where kind = @k order by created_at desc, id desc limit 1",
                    new { k = RetentionJob.KindName }, ct),
                sizes = await db.Rows("""
                    select 'core.jobs' as "table", count(*)::bigint as rows from core.jobs
                    union all select 'core.notifications', count(*) from core.notifications
                    union all select 'ai.usage', count(*) from ai.usage
                    union all select 'core.audit_log', count(*) from core.audit_log
                    union all select 'iam.sessions', count(*) from iam.sessions
                    """, ct: ct),
            });
        });
    }
}

/// <summary>Nightly at 03:30 Tehran time, and on demand.</summary>
public sealed class RetentionJob(RetentionService retention) : IJobHandler
{
    public const string KindName = "admin.retention";
    public string Kind => KindName;
    public string Lane => Lanes.System;
    /// <summary>Archiving years of audit log before the cleanup takes a while.</summary>
    public TimeSpan? TimeLimit => TimeSpan.FromHours(4);
    /// <summary>Who asked and how many rows went: the operator's own data.</summary>
    public IReadOnlyCollection<string> ShownFields => [JobData.All];

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct) => JobOutcome.Done(await retention.Run(ct));
}
