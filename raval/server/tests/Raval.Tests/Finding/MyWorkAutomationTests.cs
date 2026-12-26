using System.Net.Http.Json;
using Raval.Tests.Automation;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Automation.Rules;

namespace Raval.Tests.Finding;

/// <summary>«به من بسپار» (POST /api/me/work/assign) is a change of the record like an edit: the automation rules that react
/// to the field run on it, as they run on any change of it.</summary>
public class MyWorkAutomationTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    [DbFact]
    public async Task AssignToMeRunsTheRulesThatReactToTheField()
    {
        var w = await AutomationWorld.Of(app);
        var form = await FormsKit.Form(w.Admin, w.Workspace, "mw_auto", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"user","key":"handler","label":"کارگزار","responsible":true}
            ],"settings":{"titleTemplate":"{{customer}}"}}
            """);
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "واگذاری پرونده",
            trigger = new { type = "record.updated", fields = new[] { "handler" } },
            actions = new object[] { new { type = "comment", body = "پرونده واگذار شد." } },
        });
        var rid = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت خودکار" });
        await app.Automate();
        Assert.Empty(await app.Runs(rule));

        var list = await w.Clerk.GetJson("/api/me/work?tab=owned");
        var item = list["items"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == rid.ToString())!;
        Assert.Equal("handler", item["assign"]!["field"]!.GetValue<string>());
        (await w.Clerk.PostAsJsonAsync("/api/me/work/assign", new { formId = form, recordId = rid, expectedVersion = item["version"]!.GetValue<int>() }))
            .EnsureSuccessStatusCode();
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(rule)).Status);
        Assert.Equal("پرونده واگذار شد.", await app.Database.Db.Scalar<string>("select body from forms.record_comments where record_id = @rid", new { rid }));
    }
}
