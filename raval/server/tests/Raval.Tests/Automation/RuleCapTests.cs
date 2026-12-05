using System.Net.Http.Json;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Automation.Rules;

namespace Raval.Tests.Automation;

/// <summary>
/// A rule's hourly cap (AutomationSettings.MaxRunsPerRulePerHour): runs over it wait in line, oldest first, and go when
/// the trailing hour has room — never more than the cap in any hour, and later events behind the ones already waiting.
/// Raising the cap lets them through at once.
/// </summary>
public class RuleCapTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    /// <summary>An hour (and a minute) goes by for the rule: every time its cap and its line look at moves back.</summary>
    private async Task AnHourPasses(Guid rule)
    {
        await app.Database.Db.Exec("""
            update auto.runs set created_at = created_at - interval '61 minutes', run_at = run_at - interval '61 minutes',
              started_at = started_at - interval '61 minutes', finished_at = finished_at - interval '61 minutes'
            where rule_id = @rule
            """, new { rule });
        await app.Database.Db.Exec("""
            update core.jobs set run_at = run_at - interval '61 minutes', created_at = created_at - interval '61 minutes'
            where kind = 'automation.run' and payload->>'runId' in (select id::text from auto.runs where rule_id = @rule)
            """, new { rule });
    }

    private static HashSet<Guid> Done(IEnumerable<AutomationTestApp.RunView> runs) => runs.Where(r => r.Status == "ok").Select(r => r.RecordId).ToHashSet();

    private Task<long> Jobs(IEnumerable<AutomationTestApp.RunView> runs) =>
        app.Count("select count(*) from core.jobs where kind = 'automation.run' and payload->>'runId' = any(@ids)", new { ids = runs.Select(r => r.Id.ToString()).ToArray() });

    private static object CommentRule(Guid workspace, Guid form, string name, string body) => new
    {
        workspaceId = workspace, formId = form, name,
        trigger = new { type = "record.created" },
        actions = new object[] { new { type = "comment", body } },
    };

    [DbFact]
    public async Task EachHourAfterTheCapRunsNoMoreThanTheCapAndTheOldestFirst()
    {
        var w = await World();
        await app.Automation(s => s.MaxRunsPerRulePerHour = 2);
        try
        {
            var form = await w.Loan("line");
            var rule = await Create(w.Designer, CommentRule(w.Workspace, form, "ثبت در دفتر", "در دفتر ثبت شد."));
            // hour 1: six new records, the cap is two an hour
            var first = new List<Guid>();
            for (var i = 0; i < 6; i++) first.Add(await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری " + i }));
            await app.Automate();
            var runs = await app.Runs(rule);
            Assert.Equal(first.Take(2).ToHashSet(), Done(runs));
            var waiting = runs.Where(r => r.Status == "queued").ToList();
            Assert.Equal(first.Skip(2).ToHashSet(), waiting.Select(r => r.RecordId).ToHashSet());
            Assert.All(waiting, r => Assert.False(string.IsNullOrEmpty(r.Error))); // the run log says why
            Assert.Equal(0, await Jobs(waiting)); // they wait in line, not as jobs fixed to an hour
            // hour 2: two more records arrive; the two oldest waiting run, the new ones queue behind the rest
            await AnHourPasses(rule);
            var second = new List<Guid>();
            for (var i = 0; i < 2; i++) second.Add(await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری بعدی " + i }));
            var hour2 = await app.Database.Db.Scalar<DateTime>("select now()");
            await app.Automate();
            runs = await app.Runs(rule);
            Assert.Equal(first.Take(4).ToHashSet(), Done(runs));
            Assert.Equal(2, await app.Count("select count(*) from auto.runs where rule_id = @rule and status = 'ok' and finished_at >= @hour2", new { rule, hour2 }));
            // hours 3 and 4: the rest of the first records, then the new ones
            await AnHourPasses(rule);
            await app.Automate();
            Assert.Equal(first.ToHashSet(), Done(await app.Runs(rule)));
            await AnHourPasses(rule);
            await app.Automate();
            runs = await app.Runs(rule);
            Assert.Equal(first.Concat(second).ToHashSet(), Done(runs));
            Assert.All(runs, r => Assert.Null(r.Error));
        }
        finally { await app.Automation(s => s.MaxRunsPerRulePerHour = 1000); }
    }

    [DbFact]
    public async Task RaisingTheCapAsTheNoticeAdvisesLetsTheWaitingRunsThroughAtOnce()
    {
        var w = await World();
        await app.Automation(s => s.MaxRunsPerRulePerHour = 1);
        try
        {
            var form = await w.Loan("raise");
            var rule = await Create(w.Designer, CommentRule(w.Workspace, form, "دفتر", "ثبت شد."));
            var records = new List<Guid>();
            for (var i = 0; i < 4; i++) records.Add(await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری " + i }));
            await app.Automate();
            Assert.Equal(3, (await app.Runs(rule)).Count(r => r.Status == "queued"));
            // "if there is no loop, raise the cap in the automation settings": the administrator does
            await app.Automation(s => s.MaxRunsPerRulePerHour = 1000);
            await app.Automate();
            Assert.Equal(records.ToHashSet(), Done(await app.Runs(rule)));
        }
        finally { await app.Automation(s => s.MaxRunsPerRulePerHour = 1000); }
    }
}
