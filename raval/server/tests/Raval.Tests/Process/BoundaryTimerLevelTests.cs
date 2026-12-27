using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// An interrupting boundary timer closes a step at its moment — here as its deadline passes, as «if nobody answers in two
/// hours the request is closed» is made. What the step's deadline planned up to that moment takes effect before the step
/// closes, whichever of the timer's and the step's own jobs a worker takes first, or all of them at once: the goal and the
/// deadline pass and the levels fire with their notices, each once and in turn; a reassignment due before the timer hands
/// the step over, one due at its very moment only notifies (a step being closed is handed to nobody), and one due after
/// it never fires.
/// </summary>
public class BoundaryTimerLevelTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];

    /// <summary>
    /// A step of «a», due in two hours with its goal in one, closed by its timer at the deadline. At the goal the step goes
    /// to a deputy; at the deadline the holder's manager is told and the step would go to an inspector; an hour past the
    /// deadline the inspector would be told again.
    /// </summary>
    private Task<ProcessRow> Process(Guid a, Guid deputy, Guid inspector) => app.Deploy(B.Doc($$"""
        {{B.Start()}}{{B.User("s1", B.UserTask(a, new
        {
            due = new { duration = "PT2H", goal = "PT1H", businessTime = false },
            escalations = new object[]
            {
                new { on = "goal", label = "هدف: جانشین", action = "reassign", to = B.ToUser(deputy) },
                new { on = "deadline", label = "مهلت: مدیر", action = "notify" },
                new { on = "deadline", label = "مهلت: بازرس", action = "reassign", to = B.ToUser(inspector) },
                new { on = "pastDeadline", after = "PT1H", businessTime = false, label = "پس از مهلت", action = "notify", to = B.ToUser(inspector) },
            },
        }))}}
        {{B.BoundaryTimer("late", "s1", "PT2H")}}
        {{B.End()}}{{B.End("closed")}}
        {{B.Flows("start", "s1", "end")}}{{B.Flows("late", "closed")}}
        """));

    [Raval.Tests.Core.DbTheory]
    [InlineData("the timer first")]
    [InlineData("the timer first, the step's jobs already taken")]
    [InlineData("the step's jobs first, still running")]
    [InlineData("all at once")]
    [InlineData("late, the level past the deadline first")]
    public async Task WhatIsDueByTheTimersMomentHappensBeforeItClosesTheStep(string order)
    {
        var boss = await app.CreateUser(Uniq("bt_boss"));
        var a = await app.CreateUser(Uniq("bt_a"), managerId: boss);
        var deputy = await app.CreateUser(Uniq("bt_dep"), managerId: boss);
        var inspector = await app.CreateUser(Uniq("bt_insp"));
        var init = await app.CreateUser(Uniq("bt_i"));
        var names = new Dictionary<Guid, string> { [a] = "a", [boss] = "boss", [deputy] = "deputy", [inspector] = "inspector", [init] = "init" };
        app.Clock.Frozen = new DateTime(2026, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await Process(a, deputy, inspector);
            // «all at once» several times over: the case lock lets the jobs in in any order
            foreach (var _ in Enumerable.Range(0, order == "all at once" ? 3 : 1))
            {
                var r = await app.Start(p, init);
                var t = await app.OneTask(r.InstanceId);
                Task<Guid> Job(string key) => app.Database.Db.Scalar<Guid>("select id from core.jobs where dedupe_key = @k and status in ('queued', 'running')",
                    new { k = $"bpm:sla:{t.Id}:{key}" });
                var timer = await app.Database.Db.Scalar<Guid>("select job_id from bpm.timers where instance_id = @i and node_id = 'late'", new { i = r.InstanceId });
                switch (order)
                {
                    case "the timer first":
                        // its job was queued before the step's own: at their moment a worker takes it first
                        await app.RunJobs(TimeSpan.FromHours(1));
                        await app.RunJobs(TimeSpan.FromHours(1));
                        break;
                    case "the timer first, the step's jobs already taken":
                    {
                        await app.RunJobs(TimeSpan.FromHours(1));
                        app.Clock.Advance(TimeSpan.FromHours(1));
                        var taken = new[] { await Job("due"), await Job("esc1"), await Job("esc2") };
                        foreach (var j in taken) await app.Claim(j);
                        await app.RunJob(timer);
                        foreach (var j in taken) await app.RunJob(j, claim: false);
                        break;
                    }
                    case "the step's jobs first, still running":
                        // their workers have not marked them done when the timer's job runs
                        await app.RunJobs(TimeSpan.FromHours(1));
                        app.Clock.Advance(TimeSpan.FromHours(1));
                        await app.Claim(timer);
                        foreach (var key in new[] { "due", "esc1", "esc2" }) await app.RunJob(await Job(key), finish: false);
                        await app.RunJob(timer, claim: false);
                        break;
                    case "all at once":
                    {
                        await app.RunJobs(TimeSpan.FromHours(1));
                        app.Clock.Advance(TimeSpan.FromHours(1));
                        var all = new[] { timer, await Job("due"), await Job("esc1"), await Job("esc2") };
                        foreach (var j in all) await app.Claim(j);
                        await Task.WhenAll(all.Select(j => app.RunJob(j, claim: false)));
                        break;
                    }
                    case "late, the level past the deadline first":
                        // nothing of the case ran for three hours: a worker takes the level an hour past the deadline before the
                        // timer — the step closed at its deadline, before that level was due
                        app.Clock.Advance(TimeSpan.FromHours(3));
                        await app.RunJob(await Job("esc3"));
                        await app.RunJob(timer);
                        break;
                }
                await app.RunJobs(TimeSpan.FromHours(3));

                // the timer closed the step and the case went on by its path; the step stayed with the deputy the goal's level
                // handed it to — the level at the deadline did not hand a step being closed to the inspector
                Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
                Assert.Contains("closed", await app.Trail(r.InstanceId));
                var step = await app.Database.Db.One<StepRow>("select status, assignee_id, sla_status, escalation_level from bpm.tasks where id = @id", new { id = t.Id });
                Assert.Equal(("cancelled", (Guid?)deputy, "breached", 3), (step!.Status, step.AssigneeId, step.SlaStatus, step.EscalationLevel));
                // the goal and the deadline passed once each, before their levels; each level due by the timer fired once
                var history = (await app.Database.Db.Query<string>("""
                    select case when action = 'escalate' then concat_ws('/', data->>'label', data->>'round', data->>'action') else action end
                    from bpm.task_actions where task_id = @id and action in ('sla_goal', 'sla_deadline', 'escalate') order by id
                    """, new { id = t.Id })).ToList();
                Assert.Equal(["sla_goal", "هدف: جانشین/1/reassign", "sla_deadline"], history.Take(3));
                Assert.Equal(["مهلت: بازرس/1/notify", "مهلت: مدیر/1/notify"], history.Skip(3).Order(StringComparer.Ordinal));
                Assert.Contains("بسته شد", await app.Database.Db.Scalar<string>(
                    "select note from bpm.task_actions where task_id = @id and action = 'escalate' and data->>'label' = 'مهلت: بازرس'", new { id = t.Id }));
                // whom it reached: the holder at the goal and at the deadline, the deputy it was handed to, the manager, the
                // inspector once — never a second notice, never the level past the deadline
                var told = (await app.Database.Db.Query<NoticeRow>("""
                    select user_id, kind from core.notifications where link = @l and kind in ('task.at_risk', 'task.overdue', 'task.reminder', 'task.escalated')
                    """, new { l = $"/tasks/{t.Id}" })).Select(n => $"{names.GetValueOrDefault(n.UserId, n.UserId.ToString())}: {n.Kind}").Order(StringComparer.Ordinal).ToList();
                Assert.Equal(["a: task.at_risk", "boss: task.escalated", "deputy: task.escalated", "deputy: task.overdue", "inspector: task.escalated"], told);
                var audited = (await app.Database.Db.Query<string>("""
                    select action from core.audit_log where object_id = @id and action in ('process.task_goal_passed', 'process.task_deadline_passed', 'process.task_escalated')
                    """, new { id = t.Id.ToString() })).Order(StringComparer.Ordinal).ToList();
                Assert.Equal(["process.task_deadline_passed", "process.task_escalated", "process.task_escalated", "process.task_escalated", "process.task_goal_passed"], audited);
                // nothing of the step is left to fire
                Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from core.jobs where dedupe_key like @p and status = 'queued'", new { p = $"bpm:sla:{t.Id}:%" }));
                await app.Database.Db.Exec("update core.jobs set status = 'done', finished_at = now() where dedupe_key like @p and status = 'running'", new { p = $"bpm:sla:{t.Id}:%" });
            }
        }
        finally { app.Clock.Reset(); }
    }

    /// <summary>A timer before the deadline closes the step before its deadline passes: neither the deadline nor its levels
    /// happen, whichever job a worker takes first; the goal before the timer does.</summary>
    [DbFact]
    public async Task NothingDueAfterTheTimerHappens()
    {
        var boss = await app.CreateUser(Uniq("bt2_boss"));
        var a = await app.CreateUser(Uniq("bt2_a"), managerId: boss);
        var init = await app.CreateUser(Uniq("bt2_i"));
        app.Clock.Frozen = new DateTime(2026, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "PT2H", goal = "PT1H", businessTime = false },
                    escalations = new object[] { new { on = "deadline", label = "مهلت: مدیر", action = "reassign" } },
                }))}}
                {{B.BoundaryTimer("late", "s1", "PT90M")}}
                {{B.End()}}{{B.End("closed")}}
                {{B.Flows("start", "s1", "end")}}{{B.Flows("late", "closed")}}
                """));
            foreach (var deadlineFirst in new[] { false, true })
            {
                var r = await app.Start(p, init);
                var t = await app.OneTask(r.InstanceId);
                var timer = await app.Database.Db.Scalar<Guid>("select job_id from bpm.timers where instance_id = @i and node_id = 'late'", new { i = r.InstanceId });
                app.Clock.Advance(TimeSpan.FromHours(3));
                if (deadlineFirst)
                    foreach (var key in new[] { "warn", "due", "esc0" })
                        await app.RunJob(await app.Database.Db.Scalar<Guid>("select id from core.jobs where dedupe_key = @k", new { k = $"bpm:sla:{t.Id}:{key}" }));
                else await app.RunJob(timer);
                await app.RunJobs();
                Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
                var step = await app.Database.Db.One<StepRow>("select status, assignee_id, sla_status, escalation_level from bpm.tasks where id = @id", new { id = t.Id });
                Assert.Equal(("cancelled", (Guid?)a, "at_risk", 0), (step!.Status, step.AssigneeId, step.SlaStatus, step.EscalationLevel));
                Assert.Equal(["sla_goal"], await app.Database.Db.Query<string>(
                    "select action from bpm.task_actions where task_id = @id and action in ('sla_goal', 'sla_deadline', 'escalate') order by id", new { id = t.Id }));
                Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from core.notifications where link = @l and kind in ('task.overdue', 'task.escalated')",
                    new { l = $"/tasks/{t.Id}" }));
            }
        }
        finally { app.Clock.Reset(); }
    }

    private sealed class StepRow
    {
        public string Status { get; set; } = "";
        public Guid? AssigneeId { get; set; }
        public string SlaStatus { get; set; } = "";
        public int EscalationLevel { get; set; }
    }

    private sealed class NoticeRow
    {
        public Guid UserId { get; set; }
        public string Kind { get; set; } = "";
    }
}
