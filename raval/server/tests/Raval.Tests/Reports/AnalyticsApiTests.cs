using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Modules.Analytics;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

public class AnalyticsApiTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;

    [DbFact]
    public async Task ProcessMiningOnTheEngineLog()
    {
        var monitor = await fx.App.Login("rpt_monitor");
        var processes = await monitor.GetJson("/api/analytics/processes");
        Assert.Contains(processes.AsArray(), p => p!["id"]!.ToString() == S.Process.ToString());
        var reader = await fx.App.Login("rpt_tehran");
        Assert.Empty((await reader.GetJson("/api/analytics/processes")).AsArray());
        // no access to the process at all: it does not exist for them
        Assert.Equal(HttpStatusCode.NotFound, (await reader.GetAsync($"/api/analytics/processes/{S.Process}/mining")).StatusCode);

        var m = await monitor.GetJson($"/api/analytics/processes/{S.Process}/mining?preset=last_12_months");
        Assert.Equal(48, m["summary"]!["cases"]!.GetValue<int>());
        Assert.Equal(S.Instances.Count(i => i.Status == "completed"), m["summary"]!["completed"]!.GetValue<int>());
        var nodes = m["nodes"]!.AsArray();
        Assert.DoesNotContain(nodes, n => n!["id"]!.ToString() is "gw" or "gw2" or "start" or "end");
        Assert.Equal("بررسی کارشناس", nodes.First(n => n!["id"]!.ToString() == "review")!["name"]!.ToString());
        var top = m["variants"]![0]!;
        Assert.Equal(["review", "approve"], top["activities"]!.AsArray().Select(x => x!.ToString()));
        Assert.Equal(S.Instances.Count(i => i.Variant == "approve"), top["cases"]!.GetValue<int>());
        Assert.Equal(S.Instances.Count(i => i.Variant == "rework"), m["rework"]!["cases"]!.GetValue<int>());

        var c = m["conformance"]!;
        Assert.True(c["available"]!.GetValue<bool>());
        var dev = c["deviations"]!.AsArray().Single()!;
        Assert.Equal(("review", "__end__"), (dev["source"]!.ToString(), dev["target"]!.ToString()));
        Assert.Equal(S.Instances.Count(i => i.Variant == "deviate"), dev["cases"]!.GetValue<int>());
        Assert.Equal(48 - S.Instances.Count(i => i.Variant == "deviate"), c["conformingCases"]!.GetValue<int>());

        var handover = m["peopleHandovers"]!.AsArray().First(h => h!["from"]!.ToString() == S.Clerk1.ToString() && h["to"]!.ToString() == S.Manager.ToString())!;
        Assert.Equal(("علی رضایی", "رئیس شعبه"), (handover["fromName"]!.ToString(), handover["toName"]!.ToString()));
        Assert.Equal("approve", m["bottlenecks"]![0]!["id"]!.ToString()); // 20-hour approvals dominate

        // a participant cannot mine the whole process; someone who may browse it but not monitor gets a clear 403
        var clerk = await fx.App.Login("rpt_clerk1");
        Assert.Equal(HttpStatusCode.NotFound, (await clerk.GetAsync($"/api/analytics/processes/{S.Process}/mining")).StatusCode);
        await fx.App.Database.Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
            values (gen_random_uuid(), @sec, 'user', @u, @lvl)
            """, new { sec = S.ProcessSec, u = S.Clerk1, lvl = Raval.Core.Access.BuiltinLevels.Submit.Id });
        fx.App.Services.GetRequiredService<Raval.Core.Access.AccessService>().InvalidateSecurables();
        Assert.Equal(HttpStatusCode.Forbidden, (await clerk.GetAsync($"/api/analytics/processes/{S.Process}/mining")).StatusCode);
    }

    [DbFact]
    public async Task ForecastsWorkloadAndSuggestions()
    {
        var monitor = await fx.App.Login("rpt_monitor");
        var f = await monitor.GetJson($"/api/analytics/forecast?metric=cases&grain=day&processId={S.Process}");
        Assert.Equal(14, f["forecast"]!.AsArray().Count);
        Assert.All(f["forecast"]!.AsArray(), p => Assert.True(p!["lower95"]!.GetValue<double>() <= p["value"]!.GetValue<double>()));
        Assert.Contains("پیش‌بینی", f["summary"]!.ToString());
        var monthly = await monitor.GetJson("/api/analytics/forecast?metric=tasks&grain=month&horizon=3");
        Assert.Equal(3, monthly["forecast"]!.AsArray().Count);

        var wl = await monitor.GetJson($"/api/analytics/workload?processId={S.Process}");
        var clerk2 = wl["people"]!.AsArray().First(p => p!["assigneeId"]!.ToString() == S.Clerk2.ToString())!;
        var db = fx.App.Database.Db;
        Assert.Equal(await db.Scalar<long>("select count(*) from bpm.tasks where status = 'open' and assignee_id = @u", new { u = S.Clerk2 }), clerk2["open"]!.GetValue<int>());
        Assert.Equal(await db.Scalar<long>("select count(*) from bpm.tasks where status = 'open' and assignee_id = @u and due_at < now()", new { u = S.Clerk2 }), clerk2["overdue"]!.GetValue<int>());

        var taskId = await fx.App.Database.Db.Scalar<Guid>("select id from bpm.tasks where status = 'open' and cardinality(candidate_users) > 0 order by created_at desc limit 1");
        var sug = await monitor.GetJson($"/api/analytics/assign-suggestions?taskId={taskId}");
        Assert.Equal("candidates", sug["basis"]!.ToString());
        var first = sug["suggestions"]![0]!;
        Assert.Equal(S.Clerk1.ToString(), first["userId"]!.ToString()); // no open work, did this step before
        Assert.Contains(first["reasons"]!.AsArray(), r => r!.ToString().Contains("کمترین کار باز"));
        var nobody = await fx.App.Login("rpt_nobody");
        Assert.Equal(HttpStatusCode.NotFound, (await nobody.GetAsync($"/api/analytics/assign-suggestions?taskId={taskId}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await monitor.GetAsync($"/api/analytics/anomalies?processId={S.Process}&days=30")).StatusCode);
    }

    /// <summary>The engine's clock (the SLA risk's "now") frozen at <paramref name="utc"/> until the result is disposed.</summary>
    private IDisposable ClockAt(DateTime utc)
    {
        var clock = fx.App.Services.GetRequiredService<ProcessClock>();
        var (frozen, offset) = (clock.Frozen, clock.Offset);
        clock.Frozen = utc;
        return new Restore(() => (clock.Frozen, clock.Offset) = (frozen, offset));
    }

    private sealed class Restore(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    [DbFact]
    public async Task SlaRiskForTheKartable()
    {
        // the office hours of the default calendar, the clock frozen at the working time the seed's cases hang off: the history
        // of the step (half of it in office hours, half at night and on Thursday) is the same whenever the tests run
        using var _ = ClockAt(S.ProcessNow);
        // a fresh task next to the old overdue ones
        var instance = S.Instances.First(i => i.Variant == "open").Id;
        var fresh = Guid.CreateVersion7();
        await fx.App.Database.Db.Exec("""
            insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, due_at)
            values (@fresh, @instance, @p, 'review', 'بررسی کارشناس', @clerk, 'open', @created, @due)
            """, new { fresh, instance, p = S.Process, clerk = S.Clerk2, created = S.ProcessNow.AddMinutes(-10), due = S.ProcessNow.AddDays(10) });
        var old = await fx.App.Database.Db.Scalar<Guid>("select id from bpm.tasks where status = 'open' and id <> @fresh order by created_at limit 1", new { fresh });

        var clerk2 = await fx.App.Login("rpt_clerk2");
        var risks = await clerk2.GetJson($"/api/analytics/sla-risk?taskIds={fresh},{old},{Guid.NewGuid()}");
        Assert.Equal(2, risks.AsArray().Count);
        Assert.Equal(fresh.ToString(), risks[0]!["taskId"]!.ToString()); // the caller's order
        Assert.Equal("low", risks[0]!["level"]!.ToString());
        Assert.Equal("ریسک کم", risks[0]!["levelLabel"]!.ToString());
        Assert.Equal(1 / 6.0, risks[0]!["elapsedHours"]!.GetValue<double>(), 2); // ten working minutes
        Assert.Equal("breached", risks[1]!["level"]!.ToString());
        Assert.Null(risks[0]!["samples"]); // history size only for monitors

        var monitor = await fx.App.Login("rpt_monitor");
        var open = await monitor.GetJson($"/api/analytics/sla-risk/open?processId={S.Process}");
        Assert.Equal("breached", open[0]!["level"]!.ToString());
        var mine = open.AsArray().First(r => r!["taskId"]!.ToString() == fresh.ToString())!;
        Assert.Equal(48, mine["samples"]!.GetValue<int>()); // every review of the seed's cases
        Assert.Equal("step", mine["basis"]!.ToString());

        var nobody = await fx.App.Login("rpt_nobody");
        Assert.Empty((await nobody.GetJson($"/api/analytics/sla-risk?taskIds={fresh},{old}")).AsArray());
    }

    /// <summary>
    /// The engine's clock frozen at times of one week (Saturday 1405/09/07 … Friday 1405/09/13, office hours Saturday to
    /// Wednesday 07:30–15:30), the seed's 48 review steps laid out behind each of them as the seed lays them behind its own
    /// time, and a review opened ten minutes earlier with ten days to go: at low risk in office hours — the Saturday 10:05 of
    /// the failures, when every past review fell on a Friday or a Monday evening and took no working time, so that none took
    /// the ten working minutes it has had and the elapsed/budget rule decides — before and after them, on Thursday, Friday and
    /// a holiday. A task whose working budget is spent while its due time is still ahead (due on Saturday morning on Wednesday
    /// evening, due Thursday evening on Thursday) has not breached it, but is at risk: no past review was done outside office
    /// hours at that working time. No answer reads a low risk with a probable finish after the due time.
    /// </summary>
    [DbFact]
    public async Task SlaRiskAtEveryTimeOfTheWeek()
    {
        var db = fx.App.Database.Db;
        var instance = S.Instances.First(i => i.Variant == "open").Id;
        var monitor = await fx.Client("rpt_monitor");
        var holiday = new DateOnly(2026, 11, 28); // Saturday 1405/09/07
        (string When, DateTime At, bool Holiday, double Elapsed, string Basis)[] times =
        [
            ("Saturday 10:05, every past review on a Friday or a Monday evening", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 7, 10, 5), false, 1 / 6.0, "heuristic"),
            ("Saturday 06:30, before office hours", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 7, 6, 30), false, 0, "step"),
            ("Monday 16:00, after office hours", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 9, 16, 0), false, 0, "step"),
            ("Tuesday 13:00, the seed's own time", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 10, 13, 0), false, 1 / 6.0, "step"),
            ("Wednesday 20:00, the evening before the weekend", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 11, 20, 0), false, 0, "step"),
            ("Thursday 11:00", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 12, 11, 0), false, 0, "step"),
            ("Friday 11:00", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 13, 11, 0), false, 0, "step"),
            ("Saturday 10:05 on a holiday", Raval.Core.Persian.Jalali.ToUtc(1405, 9, 7, 10, 5), true, 0, "step"),
        ];
        var nodes = new List<string>();
        var wrong = new List<string>();
        void Agrees(string when, JsonNode r)
        {
            if (r["level"]!.ToString() == "low" && r["expectedFinish"]?.GetValue<DateTime>() is { } finish && finish > r["dueAt"]!.GetValue<DateTime>())
                wrong.Add($"{when}: low risk, yet probably done after the due time: {r.ToJsonString()}");
        }
        try
        {
            for (var i = 0; i < times.Length; i++)
            {
                var (when, at, isHoliday, elapsed, basis) = times[i];
                var node = $"week-{i}";
                nodes.Add(node);
                if (isHoliday) await db.Exec("insert into core.holidays (day, title, kind) values (@holiday, 'تعطیل آزمایشی', 'official') on conflict (day) do nothing", new { holiday });
                await db.Tx(async (c, tx) =>
                {
                    foreach (var (_, created, completed) in ReportSeed.CompletedSteps(at).Where(s => s.Node == "review"))
                        await c.ExecuteAsync(tx.Cmd("""
                            insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, completed_at, completed_by, due_at, outcome)
                            values (gen_random_uuid(), @instance, @p, @node, 'بررسی کارشناس', @clerk, 'completed', @created, @completed, @clerk, @due, 'approve')
                            """, new { instance, p = S.Process, node, clerk = S.Clerk1, created, completed, due = created.AddHours(24) }));
                });
                var fresh = Guid.CreateVersion7();
                await db.Exec("""
                    insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, due_at)
                    values (@fresh, @instance, @p, @node, 'بررسی کارشناس', @clerk, 'open', @created, @due)
                    """, new { fresh, instance, p = S.Process, node, clerk = S.Clerk2, created = at.AddMinutes(-10), due = at.AddDays(10) });
                try
                {
                    using var _ = ClockAt(at);
                    var r = (await monitor.GetJson($"/api/analytics/sla-risk?taskIds={fresh}")).AsArray().Single()!;
                    if (r["level"]!.ToString() != "low" || r["basis"]!.ToString() != basis || r["samples"]!.GetValue<int>() != 48
                        || Math.Abs(r["elapsedHours"]!.GetValue<double>() - elapsed) > 0.01)
                        wrong.Add($"{when}: {r.ToJsonString()}");
                    Agrees(when, r);
                }
                finally
                {
                    if (isHoliday) await db.Exec("delete from core.holidays where day = @holiday and title = 'تعطیل آزمایشی'", new { holiday });
                }
            }

            // Wednesday 20:00: opened at 14:00 and due at 07:00 on Saturday, its working time is spent at 15:30. The four
            // rejected reviews of that history took exactly that working time too, but were done in office hours (09:00 on a
            // Saturday): one like them would be done by now, so they are no comparison, and with no past review to go by the
            // elapsed/budget rule reads a spent budget — high, with no probable finish (round 6 read them as done tonight: "low
            // risk", and a probable finish at 07:30 on Saturday, after the due time)
            var wednesday = times[4].At;
            var spent = Guid.CreateVersion7();
            await db.Exec("""
                insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, due_at)
                values (@spent, @instance, @p, 'week-4', 'بررسی کارشناس', @clerk, 'open', @created, @due)
                """, new { spent, instance, p = S.Process, clerk = S.Clerk2, created = wednesday.AddHours(-6), due = Raval.Core.Persian.Jalali.ToUtc(1405, 9, 14, 7, 0) });
            using (ClockAt(wednesday))
            {
                var r = (await monitor.GetJson($"/api/analytics/sla-risk?taskIds={spent}")).AsArray().Single()!;
                if (r["level"]!.ToString() != "high" || r["basis"]!.ToString() != "heuristic" || r["elapsedHours"]!.GetValue<double>() != 1.5
                    || r["budgetHours"]!.GetValue<double>() != 1.5 || r["expectedFinish"] is not null)
                    wrong.Add($"Wednesday 20:00, due Saturday 07:00: {r.ToJsonString()}");
                Agrees("Wednesday 20:00, due Saturday 07:00", r);
            }
            // Thursday 11:00: opened at 10:50 and due at 18:00 the same day, no working time at all before it; half of the past
            // reviews needed working time it will not get
            var thursday = times[5].At;
            var none = Guid.CreateVersion7();
            await db.Exec("""
                insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, due_at)
                values (@none, @instance, @p, 'week-5', 'بررسی کارشناس', @clerk, 'open', @created, @due)
                """, new { none, instance, p = S.Process, clerk = S.Clerk2, created = thursday.AddMinutes(-10), due = thursday.AddHours(7) });
            using (ClockAt(thursday))
            {
                var r = (await monitor.GetJson($"/api/analytics/sla-risk?taskIds={none}")).AsArray().Single()!;
                if (r["level"]!.ToString() != "medium" || r["elapsedHours"]!.GetValue<double>() != 0 || r["budgetHours"]!.GetValue<double>() != 0)
                    wrong.Add($"Thursday 11:00, due Thursday 18:00: {r.ToJsonString()}");
                Agrees("Thursday 11:00, due Thursday 18:00", r);
            }
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        }
        finally
        {
            await db.Exec("delete from bpm.tasks where process_id = @p and node_id = any(@nodes)", new { p = S.Process, nodes = nodes.ToArray() });
        }
    }

    /// <summary>
    /// A step always done on Thursday mornings, outside office hours, within an hour of being opened: on Thursday at 11:00 a
    /// review opened at 10:50 and due at 18:00 has no working time to its due time, yet is at low risk, and it is probably done
    /// at 11:50 — an hour after it was opened, as the past ones were — not when office hours resume on Saturday, after its due
    /// time (round 6 read "low risk" with a probable finish at 07:30 on Saturday). Due at 11:30, the same review is late.
    /// </summary>
    [DbFact]
    public async Task AStepDoneOutsideOfficeHoursIsExpectedWhenSuchStepsAreDone()
    {
        var db = fx.App.Database.Db;
        var instance = S.Instances.First(i => i.Variant == "open").Id;
        var thursday = Raval.Core.Persian.Jalali.ToUtc(1405, 9, 12, 11, 0);
        await db.Tx(async (c, tx) =>
        {
            for (var w = 1; w <= 10; w++)
            {
                var created = Raval.Core.Persian.Jalali.ToUtc(1405, 9, 12, 9, 0).AddDays(-7 * w);
                await c.ExecuteAsync(tx.Cmd("""
                    insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, completed_at, completed_by, due_at, outcome)
                    values (gen_random_uuid(), @instance, @p, 'thursday', 'بررسی کارشناس', @clerk, 'completed', @created, @completed, @clerk, @due, 'approve')
                    """, new { instance, p = S.Process, clerk = S.Clerk1, created, completed = created.AddHours(1), due = created.AddHours(9) }));
            }
        });
        var (evening, soon) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        foreach (var (id, due) in new[] { (evening, thursday.AddHours(7)), (soon, thursday.AddMinutes(30)) })
            await db.Exec("""
                insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, due_at)
                values (@id, @instance, @p, 'thursday', 'بررسی کارشناس', @clerk, 'open', @created, @due)
                """, new { id, instance, p = S.Process, clerk = S.Clerk2, created = thursday.AddMinutes(-10), due });
        try
        {
            var monitor = await fx.Client("rpt_monitor");
            JsonArray risks;
            using (ClockAt(thursday))
                risks = (await monitor.GetJson($"/api/analytics/sla-risk?taskIds={evening},{soon}")).AsArray();
            var (r, s) = (risks[0]!, risks[1]!);
            Assert.Equal(("low", "step", 10), (r["level"]!.ToString(), r["basis"]!.ToString(), r["samples"]!.GetValue<int>()));
            Assert.Equal((0.0, 0.0, 0.0), (r["elapsedHours"]!.GetValue<double>(), r["budgetHours"]!.GetValue<double>(), r["expectedRemainingHours"]!.GetValue<double>()));
            Assert.Equal(thursday.AddMinutes(50), r["expectedFinish"]!.GetValue<DateTime>());
            Assert.True(r["expectedFinish"]!.GetValue<DateTime>() <= r["dueAt"]!.GetValue<DateTime>());

            Assert.Equal("high", s["level"]!.ToString());
            Assert.Equal(thursday.AddMinutes(50), s["expectedFinish"]!.GetValue<DateTime>());
        }
        finally
        {
            await db.Exec("delete from bpm.tasks where process_id = @p and node_id = 'thursday'", new { p = S.Process });
        }
    }

    /// <summary>
    /// A process with no history yet (the elapsed/budget rule): on Thursday at 11:00, two reviews opened at 10:50, one due at
    /// 07:29 on Saturday (no working time before it) and one at 07:31 (one working minute), read the same level — round 6
    /// read the first "high" (a spent budget) and the second "low" (none of its one minute spent).
    /// </summary>
    [DbFact]
    public async Task DueTimesAMinuteEitherSideOfOfficeHoursReadTheSameWithoutHistory()
    {
        var db = fx.App.Database.Db;
        var (process, version, instance) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var securables = fx.App.Services.GetRequiredService<Raval.Core.Access.Securables>();
        await db.Tx(async (c, tx) =>
        {
            var sec = await securables.Create(tx, "process", S.WorkspaceSec, "بدون سابقه", S.Admin, S.Workspace);
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.processes (id, workspace_id, securable_id, key, name, status, current_version) values (@process, @ws, @sec, 'no-history', 'بدون سابقه', 'published', 1)
                """, new { process, ws = S.Workspace, sec }));
            await c.ExecuteAsync(tx.Cmd("insert into bpm.process_versions (id, process_id, version, bpmn_xml, model) values (@version, @process, 1, '<definitions/>', @model)",
                new { version, process, model = new Jsonb(ReportSeed.Model) }));
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.instances (id, process_id, version_id, number, title, status, initiator_id, started_at) values (@instance, @process, @version, 'NH-1', 'بدون سابقه', 'active', @who, now() - interval '30 days')
                """, new { instance, process, version, who = S.Submitter }));
        });
        fx.App.Services.GetRequiredService<Raval.Core.Access.AccessService>().InvalidateSecurables();
        var thursday = Raval.Core.Persian.Jalali.ToUtc(1405, 9, 12, 11, 0);
        var (none, minute) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        foreach (var (id, due) in new[] { (none, Raval.Core.Persian.Jalali.ToUtc(1405, 9, 14, 7, 29)), (minute, Raval.Core.Persian.Jalali.ToUtc(1405, 9, 14, 7, 31)) })
            await db.Exec("""
                insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, due_at)
                values (@id, @instance, @process, 'review', 'بررسی کارشناس', @clerk, 'open', @created, @due)
                """, new { id, instance, process, clerk = S.Clerk2, created = thursday.AddMinutes(-10), due });
        try
        {
            var analyst = await fx.Client("rpt_analyst");
            JsonArray risks;
            using (ClockAt(thursday))
                risks = (await analyst.GetJson($"/api/analytics/sla-risk?taskIds={none},{minute}")).AsArray();
            Assert.Equal(2, risks.Count);
            Assert.All(risks, r => Assert.Equal(("high", "heuristic", 0), (r!["level"]!.ToString(), r["basis"]!.ToString(), r["samples"]!.GetValue<int>())));
            Assert.Equal((0.0, 0.02), (risks[0]!["budgetHours"]!.GetValue<double>(), risks[1]!["budgetHours"]!.GetValue<double>()));
        }
        finally
        {
            // no open work and no process left for the daily insights of the class's other tests
            await db.Exec("delete from bpm.tasks where process_id = @process; update bpm.processes set deleted_at = now() where id = @process", new { process });
        }
    }

    /// <summary>
    /// A busy process and a busy form — twenty cases and records a day for ten weeks — with none yesterday, an official
    /// holiday: no unusual day, neither among the process's anomalies nor in the daily insights (a holiday read against its
    /// weekday's twenty was a critical «کاهش غیرعادی» of every busy process and form). The process had none the day before
    /// either, a working day: that drop is still found, in both.
    /// </summary>
    [DbFact]
    public async Task AHolidayIsNoUnusualDay()
    {
        var db = fx.App.Database.Db;
        var local = Raval.Modules.Reports.Periods.LocalToday(DateTime.UtcNow);
        var today = Raval.Modules.Reports.Periods.Utc(local);
        var (yesterday, before) = (DateOnly.FromDateTime(local.AddDays(-1)), DateOnly.FromDateTime(local.AddDays(-2)));
        var (process, version, form) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var securables = fx.App.Services.GetRequiredService<Raval.Core.Access.Securables>();
        var schema = new Jsonb(JsonNode.Parse("""{"components":[{"type":"text","key":"subject","label":"موضوع"}]}"""));
        await db.Tx(async (c, tx) =>
        {
            var psec = await securables.Create(tx, "process", S.WorkspaceSec, "ثبت روزانه", S.Admin, S.Workspace);
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.processes (id, workspace_id, securable_id, key, name, status, current_version) values (@process, @ws, @psec, 'daily-cases', 'ثبت روزانه', 'published', 1);
                insert into bpm.process_versions (id, process_id, version, bpmn_xml, model) values (@version, @process, 1, '<definitions/>', @model);
                -- twenty cases a day, none yesterday nor the day before
                insert into bpm.instances (id, process_id, version_id, number, title, status, initiator_id, started_at)
                select gen_random_uuid(), @process, @version, 'DC-' || d || '-' || n, 'ثبت روزانه', 'active', @who, @today - make_interval(days => d) + make_interval(hours => 8 + n % 6)
                from generate_series(3, 70) d, generate_series(1, 20) n;
                """, new { process, version, ws = S.Workspace, psec, model = new Jsonb(ReportSeed.Model), who = S.Submitter, today }));
            var fsec = await securables.Create(tx, "form", S.WorkspaceSec, "ثبت روزانه", S.Admin, S.Workspace);
            await c.ExecuteAsync(tx.Cmd("""
                insert into forms.forms (id, workspace_id, securable_id, key, title, kind, status, current_version, draft_schema, settings)
                values (@form, @ws, @fsec, 'daily-records', 'ثبت روزانه', 'form', 'published', 1, @schema, '{}'::jsonb);
                insert into forms.form_versions (form_id, version, schema) values (@form, 1, @schema);
                -- twenty records a day, none yesterday
                insert into forms.records (id, form_id, form_version, number, data, status, owner_id, created_by, created_at, updated_at)
                select gen_random_uuid(), @form, 1, 'DR-' || d || '-' || n, '{}'::jsonb, 'submitted', @who, @who, @today - make_interval(days => d) + make_interval(hours => 8 + n % 6), now()
                from generate_series(2, 70) d, generate_series(1, 20) n;
                """, new { form, ws = S.Workspace, fsec, schema, who = S.Submitter, today }));
        });
        // yesterday an official holiday, the day before a working day, whatever the seeded calendar says of them
        var seeded = (await db.Query<(DateTime Day, string Title, string Kind)>("select day::timestamp, title, kind from core.holidays where day = any(@days)",
            new { days = new[] { yesterday, before } })).ToList();
        await db.Exec("delete from core.holidays where day = any(@days); insert into core.holidays (day, title, kind) values (@yesterday, 'تعطیل آزمایشی', 'official')",
            new { days = new[] { yesterday, before }, yesterday });
        fx.App.Services.GetRequiredService<Raval.Core.Access.AccessService>().InvalidateSecurables();
        fx.App.Services.GetRequiredService<Raval.Modules.Reports.Catalog>().Invalidate();
        fx.App.Services.GetRequiredService<Raval.Modules.Reports.ReportCache>().Clear();
        try
        {
            var analyst = await fx.Client("rpt_analyst");
            var drop = Assert.Single((await analyst.GetJson($"/api/analytics/anomalies?processId={process}&days=2")).AsArray())!;
            var beforeUtc = Raval.Modules.Reports.Periods.Utc(local.AddDays(-2));
            Assert.Equal(("cases", "down", beforeUtc, 0.0), (drop["metric"]!.ToString(), drop["direction"]!.ToString(), drop["day"]!.GetValue<DateTime>(), drop["value"]!.GetValue<double>()));

            using (var scope = fx.App.Services.CreateScope())
                await scope.ServiceProvider.GetRequiredService<InsightsJob>().Handle(new JobContext
                {
                    Id = Guid.NewGuid(), Kind = InsightsJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject { ["force"] = true }, Attempt = 1, MaxAttempts = 3,
                    Services = scope.ServiceProvider,
                }, CancellationToken.None);
            var unusual = (await analyst.GetJson("/api/analytics/insights?kind=anomaly&limit=200")).AsArray().Select(i => i!).ToList();
            var ofProcess = Assert.Single(unusual, i => i["scope"]?["processId"]?.ToString() == process.ToString());
            Assert.Equal(("cases", beforeUtc), (ofProcess["data"]!["metric"]!.ToString(), ofProcess["data"]!["day"]!.GetValue<DateTime>()));
            Assert.DoesNotContain(unusual, i => i["scope"]?["formId"]?.ToString() == form.ToString());
        }
        finally
        {
            await db.Exec("delete from core.holidays where day = @yesterday and title = 'تعطیل آزمایشی'", new { yesterday });
            foreach (var (day, title, kind) in seeded)
                await db.Exec("insert into core.holidays (day, title, kind) values (@day, @title, @kind) on conflict (day) do nothing", new { day = DateOnly.FromDateTime(day), title, kind });
            // no process or form left for the daily insights of the class's other tests
            await db.Exec("update bpm.processes set deleted_at = now() where id = @process; update forms.forms set deleted_at = now() where id = @form", new { process, form });
            fx.App.Services.GetRequiredService<Raval.Modules.Reports.Catalog>().Invalidate();
        }
    }

    [DbFact]
    public async Task DailyInsightsWithVerifiedRecommendations()
    {
        // an invented number, in digits or in words, or a ratio the insights do not state, drops a recommendation
        fx.App.Ai.Responder = req => req.JsonSchema is null ? "" : """
            {"recommendations":[{"title":"بازتقسیم کارهای باز","body":"کارهای از موعد گذشته را بین همکاران پخش کنید."},
                                {"title":"افزایش ۹۹۹ درصدی","body":"عددی ساختگی"},
                                {"title":"نیروی بیشتر","body":"نیروی این فرایند را دو برابر کنید تا نهصد و نود و نه کار باز تمام شود."}]}
            """;
        try
        {
            using var scope = fx.App.Services.CreateScope();
            var job = scope.ServiceProvider.GetRequiredService<InsightsJob>();
            var outcome = await job.Handle(new JobContext
            {
                Id = Guid.NewGuid(), Kind = InsightsJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject(), Attempt = 1, MaxAttempts = 3,
                Services = scope.ServiceProvider,
            }, CancellationToken.None);
            Assert.True(outcome.Result!["insights"]!.GetValue<int>() > 0);
        }
        finally { fx.App.Ai.Responder = null; }

        var monitor = await fx.App.Login("rpt_monitor");
        var list = (await monitor.GetJson("/api/analytics/insights?limit=50")).AsArray();
        var sla = list.First(i => i!["kind"]!.ToString() == "sla_risk")!;
        Assert.Equal("critical", sla["severity"]!.ToString());
        Assert.Contains("«تأیید وام»", sla["title"]!.ToString());
        Assert.Contains(list, i => i!["kind"]!.ToString() == "bottleneck");
        var recs = list.Where(i => i!["kind"]!.ToString() == "recommendation").ToList();
        Assert.Single(recs); // the one with an invented number was dropped
        Assert.Equal("بازتقسیم کارهای باز", recs[0]!["title"]!.ToString());

        var reader = await fx.App.Login("rpt_tehran");
        Assert.DoesNotContain((await reader.GetJson("/api/analytics/insights")).AsArray(), i => i!["kind"]!.ToString() == "sla_risk");

        // monitors read, designers dismiss
        var id = sla["id"]!.ToString();
        Assert.Equal(HttpStatusCode.Forbidden, (await monitor.PostAsync($"/api/analytics/insights/{id}/dismiss", null)).StatusCode);
        var analyst = await fx.App.Login("rpt_analyst");
        Assert.Equal(HttpStatusCode.OK, (await analyst.PostAsync($"/api/analytics/insights/{id}/dismiss", null)).StatusCode);
        Assert.DoesNotContain((await monitor.GetJson("/api/analytics/insights?limit=50")).AsArray(), i => i!["id"]!.ToString() == id);

        // running the job again replaces, not duplicates, the open insights
        using (var scope = fx.App.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<InsightsJob>().Handle(new JobContext
            {
                Id = Guid.NewGuid(), Kind = InsightsJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject(), Attempt = 1, MaxAttempts = 3,
                Services = scope.ServiceProvider,
            }, CancellationToken.None);
        var bottlenecks = await fx.App.Database.Db.Scalar<long>("select count(*) from rpt.insights where kind = 'bottleneck' and dismissed_at is null");
        Assert.Equal(1, bottlenecks);
    }
}
