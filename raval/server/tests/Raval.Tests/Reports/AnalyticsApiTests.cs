using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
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

    [DbFact]
    public async Task DailyInsightsWithVerifiedRecommendations()
    {
        fx.App.Ai.Responder = req => req.JsonSchema is null ? "" : """
            {"recommendations":[{"title":"بازتقسیم کارهای باز","body":"کارهای از موعد گذشته را بین همکاران پخش کنید."},
                                {"title":"افزایش ۹۹۹ درصدی","body":"عددی ساختگی"}]}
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
