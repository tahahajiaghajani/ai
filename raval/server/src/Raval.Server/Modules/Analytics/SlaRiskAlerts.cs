using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Reports;

namespace Raval.Modules.Analytics;

/// <summary>
/// The SLA-breach prediction for the process module's kartable and task page (<see cref="ITaskRisks"/>): the same answer as
/// GET /api/analytics/sla-risk, under the person's process scope.
/// </summary>
public sealed class AnalyticsTaskRisks(AnalyticsService analytics, ReportEngine engine) : ITaskRisks
{
    public async Task<IReadOnlyDictionary<Guid, TaskRiskTag>> Of(UserContext who, IReadOnlyCollection<Guid> taskIds, CancellationToken ct)
    {
        if (taskIds.Count == 0) return new Dictionary<Guid, TaskRiskTag>();
        var risks = await analytics.SlaRisk(engine.Context(who), [.. taskIds], ct, max: ProcessQueries.RiskScanLimit);
        return risks.ToDictionary(r => r.TaskId, r => new TaskRiskTag(r.Level, r.LevelLabel, r.Risk, r.ExpectedFinish, r.DueAt, r.Basis, r.Samples));
    }
}

/// <summary>
/// Every quarter of an hour: the open tasks that have just turned high-risk (predicted to miss a due time still ahead) are
/// told to their holder and the holder's manager, once per task (<c>bpm.task_risk_alerts</c>). The manager hears of it only
/// when they may read the case — a notice never reveals what a person cannot read — and is never a person the step is
/// about (<c>bpm.tasks.subjects</c>): the manager above them is told instead. Tasks waiting in a queue are told to whoever
/// takes them, if they are still at high risk then.
/// </summary>
public sealed class SlaRiskAlertJob(Db db, AnalyticsService analytics, ReportEngine engine, ProcessQueries queries, Notifier notifier) : IJobHandler
{
    public const string KindName = "analytics.sla-risk.alerts";
    public const string NotificationKind = "task.sla_risk";
    /// <summary>Most open tasks one run reads (the soonest due first).</summary>
    public const int ScanLimit = 5000;
    public string Kind => KindName;
    public string Lane => Lanes.Reports;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var risks = await analytics.NewHighRisks(engine.Context(UserContext.System()), ScanLimit, ct);
        var told = 0;
        foreach (var r in risks)
        {
            var holder = r.AssigneeId!.Value;
            var (manager, about) = await db.Tx(async (c, tx) =>
            {
                var subjects = await c.ExecuteScalarAsync<Guid[]?>(tx.Cmd("select subjects from bpm.tasks where id = @TaskId", new { r.TaskId }, ct)) ?? [];
                // a step about a person reaches them by no notice: the holder's manager who is that person hands it to the manager above
                var boss = await AssignmentResolver.ManagerOf(tx, holder, ct);
                for (var i = 0; i < 20 && boss is { } s && subjects.Contains(s); i++) boss = await AssignmentResolver.ManagerOf(tx, s, ct);
                return (boss, subjects);
            }, ct);
            if (manager == holder || manager is { } m && (about.Contains(m) || !await Reads(m, r.InstanceId, ct))) manager = null;
            var body = Body(r);
            var data = new { taskId = r.TaskId, instanceId = r.InstanceId, risk = r.Risk, expectedFinish = r.ExpectedFinish, dueAt = r.DueAt };
            var first = await db.Tx(async (c, tx) =>
            {
                var added = await c.ExecuteAsync(tx.Cmd("""
                    insert into bpm.task_risk_alerts (task_id, risk, expected_finish, due_at, holder_id, manager_id)
                    values (@TaskId, @Risk, @ExpectedFinish, @DueAt, @holder, @manager) on conflict (task_id) do nothing
                    """, new { r.TaskId, r.Risk, r.ExpectedFinish, r.DueAt, holder, manager }, ct));
                if (added == 0) return false; // told already (another run got there first)
                if (!about.Contains(holder))
                    await notifier.Add(tx, new NotificationInput(holder, NotificationKind, $"احتمال گذشتن از مهلت: {r.Step}", body, $"/tasks/{r.TaskId}", data), ct);
                if (manager is { } boss)
                    await notifier.Add(tx, new NotificationInput(boss, NotificationKind, $"کار {r.HolderName} احتمالاً از مهلت می‌گذرد: {r.Step}", body, $"/tasks/{r.TaskId}", data), ct);
                return true;
            }, ct);
            if (first) told++;
        }
        await notifier.Flush();
        return JobOutcome.Done(new JsonObject { ["highRisk"] = risks.Count, ["alerted"] = told });
    }

    /// <summary>«پروندهٔ 1405-00012 · درخواست تسهیلات — احتمال گذشتن از مهلت ۷۲٪؛ پایان محتمل …، مهلت ….»</summary>
    public static string Body(TaskRisk r)
    {
        var parts = new List<string> { $"احتمال گذشتن از مهلت {PersianText.FormatNumber((decimal)Math.Round((r.Risk ?? 0) * 100))}٪" };
        if (r.ExpectedFinish is { } finish) parts.Add($"پایان محتمل {Jalali.Format(finish, withTime: true, persianDigits: true)}");
        if (r.DueAt is { } due) parts.Add($"مهلت {Jalali.Format(due, withTime: true, persianDigits: true)}");
        return $"{ProcessText.Case(r.Number)} · {r.ProcessName} — {string.Join("؛ ", parts)}.";
    }

    /// <summary>Whether the person may read the case (as its page decides).</summary>
    private async Task<bool> Reads(Guid userId, Guid instanceId, CancellationToken ct)
    {
        var u = await db.One<(Guid Id, string Username, string DisplayName, Guid? OrgUnitId, bool IsSystemAdmin)>("""
            select id, username::text, display_name, org_unit_id, is_system_admin from iam.users where id = @userId and deleted_at is null and status = 'active'
            """, new { userId }, ct);
        if (u.Id == Guid.Empty) return false;
        var who = UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, "sla-risk"));
        try
        {
            await queries.Instance(who, instanceId, ct);
            return true;
        }
        catch (ApiException e) when (e.Status is 403 or 404) { return false; }
    }
}
