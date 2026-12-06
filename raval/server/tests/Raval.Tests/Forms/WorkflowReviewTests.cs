using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Tests.Automation;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// The form workflow (docs/spec/WORK.md §G) against what a review of it proved: a transition's condition holds for the
/// record it moves, as the save leaves it, on every write path. The engine lane is paused (<see cref="AutomationTestApp"/>):
/// tests run the outbox and rules themselves.
/// </summary>
public class WorkflowReviewTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    private static string? Str(JsonNode? n) => n?.GetValue<string>();

    /// <summary>The loan requests of WorkflowTests: «تأیید» by an approver or the reviewer while the amount is under a million.</summary>
    private static string Schema(Guid approvers, string extraFields = "", string extraTransitions = "", string stateExtra = "", string approveActions = "") => $$$"""
        {"components":[
          {"type":"text","key":"title","label":"عنوان","required":true},
          {"type":"currency","key":"amount","label":"مبلغ"},
          {"type":"select","key":"state","label":"وضعیت","options":[
            {"value":"registered","label":"ثبت‌شده"},{"value":"review","label":"در بررسی"},
            {"value":"approved","label":"تأییدشده"},{"value":"rejected","label":"ردشده"}]{{{stateExtra}}}},
          {"type":"user","key":"reviewer","label":"کارشناس"},
          {"type":"textarea","key":"note","label":"یادداشت"}{{{extraFields}}}
        ],
        "workflow":{
          "field":"state","initial":"registered",
          "statuses":[
            {"value":"registered","category":"todo","color":"blue"},{"value":"review","category":"doing","color":"orange"},
            {"value":"approved","category":"done","color":"green"},{"value":"rejected","category":"done","color":"red"}],
          "transitions":[
            {"id":"submit","label":"ارسال برای بررسی","from":["registered"],"to":"review","screen":["reviewer"]},
            {"id":"approve","label":"تأیید","from":["review"],"to":"approved",
             "who":[{"type":"group","id":"{{{approvers}}}"}],"whoFields":["reviewer"],"conditionText":"amount < 1000000"{{{approveActions}}}},
            {"id":"reject","label":"رد","from":["review"],"to":"rejected","require":["note"]},
            {"id":"reopen","label":"بازگشایی","from":["*"],"to":"registered"}{{{extraTransitions}}}
          ]}}
        """;

    private async Task<(AutomationWorld W, Guid Form, Guid Approvers)> Setup(string extraFields = "", string extraTransitions = "", string stateExtra = "",
        string approveActions = "")
    {
        var w = await World();
        var approvers = await app.CreateGroup("تأییدکنندگان " + Guid.NewGuid().ToString("N")[..6], w.DesignerId);
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wfr_{Guid.NewGuid().ToString("N")[..8]}", Schema(approvers, extraFields, extraTransitions, stateExtra, approveActions));
        return (w, form, approvers);
    }

    private static Task<HttpResponseMessage> Put(HttpClient c, Guid form, Guid record, object data) =>
        c.PutAsJsonAsync($"/api/forms/{form}/records/{record}", new { data });

    private static Task<HttpResponseMessage> Patch(HttpClient c, Guid form, Guid record, object set, int expectedVersion) =>
        c.PatchAsJsonAsync($"/api/forms/{form}/records/{record}", new { set, expectedVersion });

    private static async Task<(int Status, string? Title, JsonObject? Errors)> Refusal(HttpResponseMessage r)
    {
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync())!;
        return ((int)r.StatusCode, Str(body["title"]), body["errors"] as JsonObject);
    }

    private async Task<(string? State, decimal? Amount)> Stored(Guid record)
    {
        var data = await app.Record(record);
        return (Str(data["state"]), data["amount"]?.GetValue<decimal>());
    }

    // ------------------------------------------------------------------------------------------ 1. the condition and the save

    [DbFact]
    public async Task AConditionHoldsForTheRecordAsTheTransitionsSaveLeavesIt()
    {
        var (w, form, _) = await Setup(extraTransitions:
            // «تأیید سریع»: anyone who may edit the record, for small amounts only
            """,{"id":"fast","label":"تأیید سریع","from":["registered"],"to":"approved","conditionText":"amount < 100000"}""");
        const string Raised = "شرط «تأیید» با مقدارهای تازهٔ این رکورد برقرار نیست.";

        // the designer is an approver and the stored amount is small: raising it in the approving save is refused (PUT) ...
        var loan = await AutomationWorld.Record(w.Clerk, form, new { title = "وام کوچک", amount = 500 });
        await AutomationWorld.Update(w.Clerk, form, loan, new { state = "review" });
        var (status, title, errors) = await Refusal(await Put(w.Designer, form, loan, new { amount = 9_000_000, state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal(Raised, title);
        Assert.Equal(Raised, Str(errors!["state"]![0]));
        Assert.Equal(("review", 500m), await Stored(loan));
        // ... and on the board (PATCH), which bulk changes take too
        (status, title, _) = await Refusal(await Patch(w.Designer, form, loan, new { state = "approved", amount = 9_000_000 }, 2));
        Assert.Equal(422, status);
        Assert.Equal(Raised, title);
        Assert.Equal(("review", 500m), await Stored(loan));
        // a value that keeps the condition is taken with the transition
        await AutomationWorld.Update(w.Designer, form, loan, new { amount = 900_000, state = "approved" });
        Assert.Equal(("approved", 900_000m), await Stored(loan));

        // both hold: lowering a stored amount that fails the condition in the approving save does not pass it either
        var big = await AutomationWorld.Record(w.Clerk, form, new { title = "وام بزرگ", amount = 5_000_000 });
        await AutomationWorld.Update(w.Clerk, form, big, new { state = "review" });
        (status, title, _) = await Refusal(await Put(w.Designer, form, big, new { amount = 500, state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal("شرط «تأیید» برای این رکورد برقرار نیست.", title);
        Assert.Equal(("review", 5_000_000m), await Stored(big));

        // a transition with a condition and no one named: the clerk does not fast-approve a raised amount either
        var quick = await AutomationWorld.Record(w.Clerk, form, new { title = "سریع", amount = 500 });
        (status, title, _) = await Refusal(await Put(w.Clerk, form, quick, new { amount = 9_000_000, state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal("شرط «تأیید سریع» با مقدارهای تازهٔ این رکورد برقرار نیست.", title);
        Assert.Equal(("registered", 500m), await Stored(quick));
        await AutomationWorld.Update(w.Clerk, form, quick, new { state = "approved" });
        Assert.Equal(("approved", 500m), await Stored(quick));
    }

    [DbFact]
    public async Task AConditionNamingTheStatusFieldReadsTheStatusTheRecordLeaves()
    {
        var w = await World();
        // «بستن» from any status, only while the record is still open: the status it leaves is read on both sides
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wfs_{Guid.NewGuid().ToString("N")[..8]}", """
            {"components":[
              {"type":"text","key":"title","label":"عنوان"},
              {"type":"select","key":"stage","label":"مرحله","options":[
                {"value":"open","label":"باز"},{"value":"working","label":"در کار"},{"value":"closed","label":"بسته"}]}
            ],
            "workflow":{"field":"stage","transitions":[
              {"id":"work","label":"شروع","from":["open"],"to":"working"},
              {"id":"close","label":"بستن","from":["*"],"to":"closed","conditionText":"stage = open"}
            ]}}
            """);
        var open = await AutomationWorld.Record(w.Clerk, form, new { title = "باز" });
        await AutomationWorld.Update(w.Clerk, form, open, new { stage = "closed", title = "بسته شد" });
        Assert.Equal("closed", Str((await app.Record(open))["stage"]));
        var working = await AutomationWorld.Record(w.Clerk, form, new { title = "در کار" });
        await AutomationWorld.Update(w.Clerk, form, working, new { stage = "working" });
        var (status, title, _) = await Refusal(await Put(w.Clerk, form, working, new { stage = "closed" }));
        Assert.Equal(422, status);
        Assert.Equal("شرط «بستن» برای این رکورد برقرار نیست.", title);
    }
}
