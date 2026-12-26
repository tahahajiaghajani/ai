using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Automation.Rules;

namespace Raval.Tests.Automation;

/// <summary>
/// A rule's hourly cap (AutomationSettings.MaxRunsPerRulePerHour): runs over it wait in line, oldest first, and go when
/// the trailing hour has room — never more than the cap in any hour, and later events behind the ones already waiting.
/// Raising the cap lets them through at once. A waiting run is for the rule as it is when it runs: not for an event its
/// changed trigger no longer reacts to, and not when the rule was switched off and on again meanwhile.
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

    private Task<List<string>> Comments(Guid record) =>
        app.Database.Db.Query<string>("select body from forms.record_comments where record_id = @record order by created_at", new { record }).ContinueWith(t => t.Result.ToList());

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
            const string notices = "select count(*) from core.notifications where user_id = @u and kind = 'automation.rule_limit' and data->>'rule' = @rule";
            Assert.Equal(1, await app.Count(notices, new { u = w.DesignerId, rule = rule.ToString() }));
            await app.Database.Db.Exec("update core.notifications set created_at = created_at - interval '61 minutes' where kind = 'automation.rule_limit' and data->>'rule' = @rule",
                new { rule = rule.ToString() });
            // "if there is no loop, raise the cap in the automation settings": the administrator does, and another record
            // comes in before the waiting ones went: it queues behind them, and nobody is told of a cap reached again
            await app.Automation(s => s.MaxRunsPerRulePerHour = 1000);
            records.Add(await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری بعدی" }));
            await app.Automate();
            Assert.Equal(records.ToHashSet(), Done(await app.Runs(rule)));
            Assert.Equal(1, await app.Count(notices, new { u = w.DesignerId, rule = rule.ToString() }));
        }
        finally { await app.Automation(s => s.MaxRunsPerRulePerHour = 1000); }
    }

    [DbFact]
    public async Task AWaitingRunForAnEventTheChangedTriggerNoLongerReactsToIsNotActedOn()
    {
        var w = await World();
        await app.Automation(s => s.MaxRunsPerRulePerHour = 1);
        try
        {
            var form = await w.Loan("changed");
            var rule = await Create(w.Designer, CommentRule(w.Workspace, form, "خوش‌آمد", "پرونده ثبت شد."));
            var r1 = await AutomationWorld.Record(w.Clerk, form, new { customer = "اول" });
            // r2 is registered already approved (an import, a branch's paper file) and never changed afterwards
            var r2 = await AutomationWorld.Record(w.Clerk, form, new { customer = "دوم", status = "approved" });
            await app.Automate(); // r1 runs, r2 waits for the next hour
            // the designer changes the rule: from now on it reacts to a change of the status to approved (payment)
            var detail = await w.Designer.GetJson($"/api/automation/rules/{rule}");
            var put = await w.Designer.PutAsJsonAsync($"/api/automation/rules/{rule}", new
            {
                name = "تأیید", enabled = true, version = detail["version"]!.GetValue<int>(),
                trigger = new { type = "record.updated", fields = new[] { "status" } },
                condition = J("""{"field":"status","op":"eq","value":"approved"}"""),
                actions = new object[] { new { type = "comment", body = "تأیید ثبت شد؛ برای پرداخت ارسال شد." } },
            });
            Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
            await AnHourPasses(rule);
            await app.Automate();
            // r2 was created, never updated: the rule as it is now does not react to that
            Assert.DoesNotContain("تأیید ثبت شد؛ برای پرداخت ارسال شد.", await Comments(r2));
            var run = (await app.Runs(rule)).Single(r => r.RecordId == r2);
            Assert.Equal("skipped", run.Status);
            Assert.Equal("rule_changed", run.SkipCode);
            Assert.Contains("محرک", run.Error);
            Assert.Equal(["پرونده ثبت شد."], await Comments(r1));
        }
        finally { await app.Automation(s => s.MaxRunsPerRulePerHour = 1000); }
    }

    [DbFact]
    public async Task AWaitingRunWhoseRuleChangedOnlyItsActionsRunsTheRuleAsItIsNow()
    {
        var w = await World();
        await app.Automation(s => s.MaxRunsPerRulePerHour = 1);
        try
        {
            var form = await w.Loan("kept");
            var rule = await Create(w.Designer, CommentRule(w.Workspace, form, "خوش‌آمد", "پرونده ثبت شد."));
            await AutomationWorld.Record(w.Clerk, form, new { customer = "اول" });
            var r2 = await AutomationWorld.Record(w.Clerk, form, new { customer = "دوم" });
            await app.Automate(); // r2 waits
            // the wording of the comment is corrected; the trigger stays: the waiting record is still the rule's business
            var detail = await w.Designer.GetJson($"/api/automation/rules/{rule}");
            var put = await w.Designer.PutAsJsonAsync($"/api/automation/rules/{rule}", new
            {
                name = "خوش‌آمد", enabled = true, version = detail["version"]!.GetValue<int>(),
                trigger = new { type = "record.created" },
                actions = new object[] { new { type = "comment", body = "پرونده در دفتر ثبت شد." } },
            });
            Assert.True(put.IsSuccessStatusCode, await put.Content.ReadAsStringAsync());
            await AnHourPasses(rule);
            await app.Automate();
            Assert.Equal("ok", (await app.Runs(rule)).Single(r => r.RecordId == r2).Status);
            Assert.Equal(["پرونده در دفتر ثبت شد."], await Comments(r2));
        }
        finally { await app.Automation(s => s.MaxRunsPerRulePerHour = 1000); }
    }

    [DbFact]
    public async Task SwitchingARuleOffAndOnAgainDropsWhatWasQueuedForIt()
    {
        var w = await World();
        await app.Automation(s => s.MaxRunsPerRulePerHour = 1);
        try
        {
            var form = await w.Loan("offon");
            var rule = await Create(w.Designer, CommentRule(w.Workspace, form, "چرخه", "x"));
            await AutomationWorld.Record(w.Clerk, form, new { customer = "اول" });
            var r2 = await AutomationWorld.Record(w.Clerk, form, new { customer = "دوم" });
            await app.Automate(); // r1 runs, r2 waits
            // the owner is told the rule reached its cap, switches it off, fixes it and switches it on again
            await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = false });
            await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = true });
            await AnHourPasses(rule);
            await app.Automate();
            var run = (await app.Runs(rule)).Single(r => r.RecordId == r2);
            Assert.Equal("skipped", run.Status);
            Assert.Equal("disabled", run.SkipCode);
            Assert.Empty(await Comments(r2));
            // a run already on its way (its job queued) when the rule is switched off and on is not run either
            await app.Automation(s => s.MaxRunsPerRulePerHour = 1000);
            var r3 = await AutomationWorld.Record(w.Clerk, form, new { customer = "سوم" });
            while ((await app.Dispatch()).More) { }
            Assert.Equal(1, await Jobs((await app.Runs(rule)).Where(r => r.RecordId == r3)));
            await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = false });
            await w.Designer.PostJson($"/api/automation/rules/{rule}/enabled", new { enabled = true });
            await app.RunJobs();
            var third = (await app.Runs(rule)).Single(r => r.RecordId == r3);
            Assert.Equal("skipped", third.Status);
            Assert.Equal("disabled", third.SkipCode);
            Assert.Empty(await Comments(r3));
            // events after it was switched on are its business again
            var r4 = await AutomationWorld.Record(w.Clerk, form, new { customer = "چهارم" });
            await app.Automate();
            Assert.Equal(["x"], await Comments(r4));
        }
        finally { await app.Automation(s => s.MaxRunsPerRulePerHour = 1000); }
    }

    /// <summary>A rule's owner with a full backlog of queued jobs (Core/Jobs/Backlog.cs): the run is not refused or lost,
    /// it waits in line saying why, and runs once there is room.</summary>
    [DbFact]
    public async Task ARunWaitsWhileItsOwnersBacklogIsFullAndRunsWhenThereIsRoom()
    {
        var w = await World();
        var settings = app.Services.GetRequiredService<SettingsService>();
        await settings.Update<QueueSettings>(q => q.MaxQueuedPerOwner = 10, null);
        try
        {
            var form = await w.Loan("backlog");
            var rule = await Create(w.Designer, CommentRule(w.Workspace, form, "دفتر صف", "ثبت شد."));
            // ten jobs of the designer are due and wait in the engine lane (paused in these tests: no worker takes them);
            // work not due yet would not count (Backlog counts what waits for a worker now)
            await app.Database.Db.Exec("""
                insert into core.jobs (id, lane, kind, owner_id, run_at)
                select gen_random_uuid(), 'engine', 'test.backlog', @owner, now() from generate_series(1, 10)
                """, new { owner = w.DesignerId });
            var record = await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری صف" });
            await app.Automate();
            var waiting = Assert.Single(await app.Runs(rule));
            Assert.Equal("queued", waiting.Status);
            Assert.Contains("کار مالک این قاعده در صف «موتور فرایند» در انتظار است", waiting.Error);
            Assert.Equal(0, await Jobs([waiting]));

            await app.Database.Db.Exec("delete from core.jobs where kind = 'test.backlog'");
            await app.Automate();
            var done = Assert.Single(await app.Runs(rule));
            Assert.Equal(("ok", (string?)null), (done.Status, done.Error));
            Assert.Equal(["ثبت شد."], await Comments(record));
        }
        finally
        {
            await settings.Update<QueueSettings>(q => q.MaxQueuedPerOwner = 0, null);
            await app.Database.Db.Exec("delete from core.jobs where kind = 'test.backlog'");
        }
    }
}
