using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Tests.Automation;
using Raval.Tests.Bpm;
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

    // ------------------------------------------------------------------------------------------ 2. who-fields people set themselves

    private static async Task<List<string?>> Offered(HttpClient c, Guid form, Guid record) =>
        (await c.GetJson($"/api/forms/{form}/records/{record}"))["workflow"]!["transitions"]!.AsArray().Select(t => Str(t!["id"])).ToList();

    private static async Task<List<string?>> OnTheBoard(HttpClient c, Guid form, Guid record)
    {
        var board = await FormsKit.List(c, form, new { group = new { field = "state" } });
        var card = board["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray()).Single(x => Str(x!["id"]) == record.ToString())!;
        return card["transitions"]!.AsArray().Select(t => Str(t!["id"])).ToList();
    }

    [DbFact]
    public async Task APersonNamedByAWhoFieldTheySetThemselvesDoesNotTakeTheTransition()
    {
        var (w, form, _) = await Setup();
        const string Self = "انجام «تأیید» برای شما مجاز نیست؛ «کارشناس» را خودتان تعیین کرده‌اید.";
        // a second clerk: may edit the records, approves nothing of their own
        var name = $"wf_c2_{Guid.NewGuid().ToString("N")[..6]}";
        var clerk2Id = await app.CreateUser(name, displayName: "کارمند دوم");
        await app.Grant(await FormsKit.SecurableOf(w.Admin, form), clerk2Id, Raval.Core.Access.BuiltinLevels.ContributeLevel.Id);
        var clerk2 = await app.Login(name);

        // the clerk names themselves the reviewer in one save and approves in the next: refused
        var own = await AutomationWorld.Record(w.Clerk, form, new { title = "مجوز", amount = 500 });
        await AutomationWorld.Update(w.Clerk, form, own, new { state = "review" });
        await AutomationWorld.Update(w.Clerk, form, own, new { reviewer = new { type = "user", id = w.ClerkId } });
        Assert.Equal(["reject", "reopen"], await Offered(w.Clerk, form, own));
        Assert.Equal(["reject", "reopen"], await OnTheBoard(w.Clerk, form, own));
        var (status, title, errors) = await Refusal(await Put(w.Clerk, form, own, new { state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal(Self, title);
        Assert.Equal(Self, Str(errors!["state"]![0]));
        (status, title, _) = await Refusal(await Patch(w.Clerk, form, own, new { state = "approved" }, 3));
        Assert.Equal((422, Self), (status, title));
        Assert.Equal("review", (await Stored(own)).State);

        // naming themselves on the submitting screen («ارسال برای بررسی» asks for the reviewer) is the same
        var submitted = await AutomationWorld.Record(w.Clerk, form, new { title = "مجوز دوم", amount = 500 });
        await AutomationWorld.Update(w.Clerk, form, submitted, new { state = "review", reviewer = new { type = "user", id = w.ClerkId } });
        (status, title, _) = await Refusal(await Put(w.Clerk, form, submitted, new { state = "approved" }));
        Assert.Equal((422, Self), (status, title));
        // and creating the record with themselves the reviewer
        var created = await AutomationWorld.Record(w.Clerk, form, new { title = "مجوز سوم", amount = 500, reviewer = new { type = "user", id = w.ClerkId } });
        await AutomationWorld.Update(w.Clerk, form, created, new { state = "review" });
        (status, title, _) = await Refusal(await Put(w.Clerk, form, created, new { state = "approved" }));
        Assert.Equal((422, Self), (status, title));

        // named by someone else, the reviewer approves: the second clerk named on the clerk's submitting screen ...
        var named = await AutomationWorld.Record(w.Clerk, form, new { title = "مجوز چهارم", amount = 500 });
        await AutomationWorld.Update(w.Clerk, form, named, new { state = "review", reviewer = new { type = "user", id = clerk2Id } });
        Assert.Equal(["approve", "reject", "reopen"], await Offered(clerk2, form, named));
        Assert.Equal(["approve", "reject", "reopen"], await OnTheBoard(clerk2, form, named));
        await AutomationWorld.Update(clerk2, form, named, new { state = "approved" });
        Assert.Equal("approved", (await Stored(named)).State);
        // ... and the clerk, once an approver names them in their own request's place
        await AutomationWorld.Update(w.Designer, form, own, new { reviewer = new { type = "user", id = clerk2Id } });
        await AutomationWorld.Update(w.Designer, form, own, new { reviewer = new { type = "user", id = w.ClerkId } });
        Assert.Equal(["approve", "reject", "reopen"], await Offered(w.Clerk, form, own));
        await AutomationWorld.Update(w.Clerk, form, own, new { state = "approved" });
        Assert.Equal("approved", (await Stored(own)).State);
    }

    // ------------------------------------------------------------------------------------------ 3. the schema people read

    [DbFact]
    public async Task OnlyTheFormsDesignersReadWhoTakesATransitionItsConditionAndItsActions()
    {
        await app.AllowHosts("hooks.bank.local");
        var (w, form, approvers) = await Setup(approveActions: """
            ,"actions":[{"type":"webhook","url":"https://hooks.bank.local/approve","headers":{"X-Api-Key":"k-123"}}]
            """);
        var ruleId = Str(Assert.Single((await w.Admin.GetJson($"/api/automation/rules?formId={form}")).AsArray())!["id"]);
        var name = $"wf_sub_{Guid.NewGuid().ToString("N")[..6]}";
        var submitterId = await app.CreateUser(name, displayName: "فقط ثبت");
        await app.Grant(await FormsKit.SecurableOf(w.Admin, form), submitterId, Raval.Core.Access.BuiltinLevels.Submit.Id);
        var submitter = await app.Login(name);
        // the rule the actions became is not theirs to read ...
        Assert.Equal(404, (int)(await submitter.GetAsync($"/api/automation/rules/{ruleId}")).StatusCode);
        var key = await app.Database.Db.Scalar<string>("select key from forms.forms where id = @form", new { form });
        var record = await AutomationWorld.Record(w.Clerk, form, new { title = "دیده‌شده", amount = 10 });

        // ... nor the schema's: the fill page, the form, its versions' schema and the record page serve the workflow's
        // statuses and transitions without who takes them, their conditions and actions
        void Trimmed(JsonNode? schema)
        {
            var text = schema!.ToJsonString();
            foreach (var secret in new[] { "hooks.bank.local", "k-123", approvers.ToString(), "1000000", "\"who\"", "whoFields", "conditionText", "actions" })
                Assert.DoesNotContain(secret, text);
            var wf = schema["workflow"]!;
            Assert.Equal("state", Str(wf["field"]));
            Assert.Equal("registered", Str(wf["initial"]));
            Assert.Equal(4, wf["statuses"]!.AsArray().Count);
            var approve = wf["transitions"]!.AsArray().Single(t => Str(t!["id"]) == "approve")!;
            Assert.Equal(["id", "label", "from", "to"], approve.AsObject().Select(p => p.Key).ToList());
            Assert.Equal(["reviewer"], wf["transitions"]![0]!["screen"]!.AsArray().Select(Str).ToList());
        }
        Trimmed((await submitter.GetJson($"/api/forms/by-key/{key}"))["schema"]);
        Trimmed((await submitter.GetJson($"/api/forms/{form}"))["schema"]);
        Trimmed((await submitter.GetJson($"/api/forms/{form}/schema"))["schema"]);
        Trimmed((await w.Clerk.GetJson($"/api/forms/{form}/records/{record}"))["schema"]);
        Trimmed((await w.Clerk.GetJson($"/api/forms/by-key/{key}"))["schema"]);
        // a process's start and task forms come from the definitions the forms module gives other modules
        var forms = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Raval.Core.Forms.IFormRecords>(app.Services);
        Trimmed((await forms.GetForm(form))!.Schema);
        Trimmed((await forms.GetFormByKey(key!))!.Schema);
        // nor the form a record of an earlier version would move to: its preview serves the current version's schema
        var draft = (JsonObject)(await w.Admin.GetJson($"/api/forms/{form}"))["draftSchema"]!.DeepClone();
        draft["components"]!.AsArray().Add(JsonNode.Parse("""{"type":"text","key":"later","label":"افزودهٔ نسخهٔ دوم"}"""));
        var rev = (await w.Admin.GetJson($"/api/forms/{form}"))["draftRev"]!.GetValue<int>();
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = draft, rev });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { });
        var preview = await w.Clerk.GetJson($"/api/forms/{form}/records/{record}/upgrade");
        Assert.Equal(2, preview["to"]!.GetValue<int>());
        Trimmed(preview["schema"]);

        // the form's designers read it whole
        foreach (var schema in new[]
                 {
                     (await w.Designer.GetJson($"/api/forms/by-key/{key}"))["schema"], (await w.Designer.GetJson($"/api/forms/{form}"))["schema"],
                     (await w.Designer.GetJson($"/api/forms/{form}/schema"))["schema"], (await w.Designer.GetJson($"/api/forms/{form}/records/{record}"))["schema"],
                     (await w.Designer.GetJson($"/api/forms/{form}/records/{record}/upgrade"))["schema"],
                 })
        {
            var approve = schema!["workflow"]!["transitions"]!.AsArray().Single(t => Str(t!["id"]) == "approve")!;
            Assert.Equal("amount < 1000000", Str(approve["conditionText"]));
            Assert.Equal(approvers.ToString(), Str(approve["who"]![0]!["id"]));
            Assert.Equal("k-123", Str(approve["actions"]![0]!["headers"]!["X-Api-Key"]));
        }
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

    // ------------------------------------------------------------------------------------------ 4. what a move can take

    private static async Task<JsonObject> OfferedOne(HttpClient c, Guid form, Guid record, string id) =>
        (await c.GetJson($"/api/forms/{form}/records/{record}"))["workflow"]!["transitions"]!.AsArray().Single(t => Str(t!["id"]) == id)!.AsObject();

    private static List<string?> Keys(JsonNode? list) => list!.AsArray().Select(Str).ToList();

    [DbFact]
    public async Task TheTransitionsOfferedAreTheOnesAMoveCanTake()
    {
        // the form's rules: the status is read-only for amounts over a million, the memo for amounts under a hundred;
        // «کنار گذاشتن» asks for the memo on its screen, «بستن» requires it
        var (w, form, _) = await Setup(stateExtra: ""","readOnlyIf":"amount > 1000000" """,
            extraFields: """,{"type":"textarea","key":"memo","label":"شرح","readOnlyIf":"amount < 100"}""",
            extraTransitions: """
                ,{"id":"drop","label":"کنار گذاشتن","from":["registered"],"to":"rejected","screen":["memo"]}
                ,{"id":"close","label":"بستن","from":["registered"],"to":"approved","require":["memo"]}
                """);
        const string Locked = "«وضعیت» در این وضعیت رکورد قابل ویرایش نیست.";

        // a large amount locks the status: nothing is offered, on the record page or the board, and a move is refused
        var big = await AutomationWorld.Record(w.Clerk, form, new { title = "بزرگ", amount = 5_000_000 });
        Assert.Empty(await Offered(w.Clerk, form, big));
        Assert.Empty(await OnTheBoard(w.Clerk, form, big));
        var (status, title, _) = await Refusal(await Patch(w.Clerk, form, big, new { state = "review" }, 1));
        Assert.Equal((422, Locked), (status, title));

        // a small amount locks the memo: «کنار گذاشتن» is offered without it on its screen, «بستن» (the memo empty) not at all
        var small = await AutomationWorld.Record(w.Clerk, form, new { title = "کوچک", amount = 50 });
        Assert.Equal(["submit", "drop"], await Offered(w.Clerk, form, small));
        Assert.Equal(["submit", "drop"], await OnTheBoard(w.Clerk, form, small));
        Assert.Empty(Keys((await OfferedOne(w.Clerk, form, small, "drop"))["screen"]));
        (status, title, _) = await Refusal(await Patch(w.Clerk, form, small, new { state = "approved", memo = "بسته شد" }, 1));
        Assert.Equal((422, "«شرح» در این وضعیت رکورد قابل ویرایش نیست."), (status, title));
        var dropped = await (await Patch(w.Clerk, form, small, new { state = "rejected" }, 1)).Json();
        Assert.Equal("rejected", Str(dropped["record"]!["data"]!["state"]));
        // the next moves come back with the patch's answer, decided the same way
        Assert.Equal(["reopen"], dropped["record"]!["transitions"]!.AsArray().Select(t => Str(t!["id"])).ToList());

        // in between, everything is offered as defined, and the memo is filled with «بستن»
        var mid = await AutomationWorld.Record(w.Clerk, form, new { title = "میانه", amount = 500 });
        Assert.Equal(["submit", "drop", "close"], await Offered(w.Clerk, form, mid));
        Assert.Equal(["memo"], Keys((await OfferedOne(w.Clerk, form, mid, "drop"))["screen"]));
        Assert.Equal(["memo"], Keys((await OfferedOne(w.Clerk, form, mid, "close"))["require"]));
        var closed = await (await Patch(w.Clerk, form, mid, new { state = "approved", memo = "بسته شد" }, 1)).Json();
        Assert.Equal("approved", Str(closed["record"]!["data"]!["state"]));

        // a record of a process case: the open step keeps the status read-only, so its designers are offered nothing either
        var key = await app.Database.Db.Scalar<string>("select key from forms.forms where id = @form", new { form });
        var processKey = "wfcase" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await w.Admin.PostJson("/api/processes", new { workspaceId = w.Workspace, key = processKey, name = "پروندهٔ وام" }))["id"]!.GetValue<Guid>();
        await w.Admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key } })}}
                {{B.User("check", new { assignment = B.ToUser(w.ClerkId), form = new { key }, fieldStates = new { state = "readonly" } }, "بررسی")}}
                {{B.End()}}{{B.Flows("start", "check", "end")}}
                """),
        });
        await w.Admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        var instance = (await w.Admin.PostJson($"/api/processes/{processId}/start", new { data = new { title = "پرونده", amount = 500 } }))["instanceId"]!.GetValue<Guid>();
        var caseRecord = await app.Database.Db.Scalar<Guid>("select id from forms.records where process_instance_id = @instance", new { instance });
        Assert.Empty(await Offered(w.Admin, form, caseRecord));
        Assert.Empty(await OnTheBoard(w.Admin, form, caseRecord));
        (status, title, _) = await Refusal(await Patch(w.Admin, form, caseRecord, new { state = "review" }, 1));
        Assert.Equal((403, "«وضعیت» در مرحلهٔ جاری پروندهٔ این رکورد قابل تغییر نیست."), (status, title));
    }

    // ------------------------------------------------------------------------------------------ 5. statuses of later versions

    private static async Task Republish(HttpClient admin, Guid form, JsonNode schema)
    {
        var detail = await admin.GetJson($"/api/forms/{form}");
        await admin.PutJson($"/api/forms/{form}", new { schema, rev = detail["draftRev"]!.GetValue<int>() });
        await admin.PostJson($"/api/forms/{form}/publish", new { note = "نسخهٔ تازه" });
    }

    [DbFact]
    public async Task ARecordOfAnEarlierVersionIsOfferedOnlyTheStatusesItsVersionHas()
    {
        var (w, form, approvers) = await Setup();
        var old = await AutomationWorld.Record(w.Clerk, form, new { title = "قدیمی", amount = 10 });
        // version 2: a status «ارجاع‌شده» and a transition to it
        var v2 = JsonNode.Parse(Schema(approvers, extraTransitions: """,{"id":"escalate","label":"ارجاع","from":["registered"],"to":"escalated"}"""))!;
        v2["components"]!.AsArray().Single(c => Str(c!["key"]) == "state")!["options"]!.AsArray()
            .Add(JsonNode.Parse("""{"value":"escalated","label":"ارجاع‌شده"}"""));
        await Republish(w.Admin, form, v2);
        var fresh = await AutomationWorld.Record(w.Clerk, form, new { title = "تازه", amount = 10 });

        // the record of version 1 keeps its version's statuses: the new one is not offered, and asked for the reason is told
        Assert.Equal(["submit"], await Offered(w.Clerk, form, old));
        Assert.Equal(["submit"], await OnTheBoard(w.Clerk, form, old));
        var (status, title, errors) = await Refusal(await Patch(w.Clerk, form, old, new { state = "escalated" }, 1));
        Assert.Equal(422, status);
        Assert.Equal("وضعیت «ارجاع‌شده» در نسخه‌ای از فرم که این رکورد با آن ثبت شده است وجود ندارد.", title);
        Assert.Equal(title, Str(errors!["state"]![0]));
        Assert.Equal("registered", (await Stored(old)).State);
        // a record of version 2 takes it
        Assert.Equal(["submit", "escalate"], await Offered(w.Clerk, form, fresh));
        Assert.Equal(["submit", "escalate"], await OnTheBoard(w.Clerk, form, fresh));
        await AutomationWorld.Update(w.Clerk, form, fresh, new { state = "escalated" });
        Assert.Equal("escalated", (await Stored(fresh)).State);
    }

    // ------------------------------------------------------------------------------------------ 6. files and tables on a screen

    [DbFact]
    public async Task AScreensFilesAndTablesGoWithTheTransition()
    {
        // «امضای قرارداد» requires the signed contract (a file) and asks for the guarantees (a table) on its screen
        var (w, form, _) = await Setup(
            extraFields: """
                ,{"type":"file","key":"contract","label":"قرارداد امضاشده"}
                ,{"type":"grid","key":"guarantees","label":"تضمین‌ها","components":[
                  {"type":"text","key":"kind","label":"نوع"},{"type":"currency","key":"worth","label":"مبلغ"}]}
                """,
            extraTransitions: """,{"id":"sign","label":"امضای قرارداد","from":["registered"],"to":"approved","require":["contract"],"screen":["contract","guarantees"]}""");
        var rid = await AutomationWorld.Record(w.Clerk, form, new { title = "قرارداد", amount = 10 });
        var sign = await OfferedOne(w.Clerk, form, rid, "sign");
        Assert.Equal(["contract", "guarantees"], Keys(sign["screen"]));
        Assert.Equal(["contract"], Keys(sign["require"]));

        // without the file the transition is refused for it, and a file someone else uploaded is not the clerk's to attach
        var (status, title, _) = await Refusal(await Patch(w.Clerk, form, rid, new { state = "approved" }, 1));
        Assert.Equal((422, "برای «امضای قرارداد»، «قرارداد امضاشده» را پر کنید."), (status, title));
        var foreign = await FormsKit.Upload(w.Designer, "other.pdf", "%PDF-1.4 other"u8.ToArray(), "application/pdf");
        var (status2, _, errors) = await Refusal(await Patch(w.Clerk, form, rid, new { state = "approved", contract = new { id = foreign } }, 1));
        Assert.Equal(422, status2);
        Assert.Equal("فایل «other.pdf» را شما بارگذاری نکرده‌اید.", Str(errors!["contract"]![0]));
        Assert.Equal("registered", (await Stored(rid)).State);

        // the record page and the board send what the screen filled with the status in one PATCH: the file and the table too
        var blob = await FormsKit.Upload(w.Clerk, "contract.pdf", "%PDF-1.4 contract"u8.ToArray(), "application/pdf");
        var answer = await (await Patch(w.Clerk, form, rid, new
        {
            state = "approved", contract = new { id = blob }, guarantees = new[] { new { kind = "سفته", worth = 5000 } },
        }, 1)).Json();
        Assert.Equal(2, answer["version"]!.GetValue<int>());
        var data = answer["record"]!["data"]!;
        Assert.Equal("approved", Str(data["state"]));
        Assert.Equal("contract.pdf", Str(data["contract"]!["name"]));
        Assert.Equal("سفته", Str(data["guarantees"]![0]!["kind"]));
    }

    // ------------------------------------------------------------------------------------------ 7. records saved before the workflow

    [DbFact]
    public async Task TheActionsAfterATransitionRunForRecordsSavedBeforeTheWorkflow()
    {
        var w = await World();
        var approvers = await app.CreateGroup("تأییدکنندگان " + Guid.NewGuid().ToString("N")[..6], w.DesignerId);
        var withWorkflow = JsonNode.Parse(Schema(approvers, extraTransitions:
            """,{"id":"fast","label":"تأیید سریع","from":["registered"],"to":"approved","actions":[{"type":"comment","body":"تأیید سریع انجام شد."}]}"""))!;
        // version 1: the form without a workflow, its status field with an option «در انتظار» version 2 no longer has
        var before = withWorkflow.DeepClone().AsObject();
        before.Remove("workflow");
        before["components"]!.AsArray().Single(c => Str(c!["key"]) == "state")!["options"]!.AsArray()
            .Add(JsonNode.Parse("""{"value":"pending","label":"در انتظار"}"""));
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wfl_{Guid.NewGuid().ToString("N")[..8]}", before.ToJsonString());
        var empty = await AutomationWorld.Record(w.Clerk, form, new { title = "بی‌وضعیت", amount = 10 });
        var pending = await AutomationWorld.Record(w.Clerk, form, new { title = "در انتظار", amount = 10, state = "pending" });
        // version 2 adds the workflow, with an action after «تأیید سریع»
        await Republish(w.Admin, form, withWorkflow);
        var ruleId = Guid.Parse(Str(Assert.Single((await w.Admin.GetJson($"/api/automation/rules?formId={form}")).AsArray())!["id"])!);
        var fresh = await AutomationWorld.Record(w.Clerk, form, new { title = "تازه", amount = 10 });

        // all three are in «ثبت‌شده» for the workflow and take «تأیید سریع»: its actions run for each
        foreach (var record in new[] { empty, pending, fresh }) await AutomationWorld.Update(w.Clerk, form, record, new { state = "approved" });
        await app.Automate();
        await app.Automate();
        var runs = (await app.Runs(ruleId)).Select(r => r.RecordId).ToList();
        Assert.Equal(3, runs.Count);
        Assert.Contains(empty, runs);
        Assert.Contains(pending, runs);
        Assert.Contains(fresh, runs);
        // the history keeps the stored value and names the status the record left beside it
        async Task<JsonNode> Change(Guid record) => JsonNode.Parse(await app.Database.Db.Scalar<string>(
            "select changes::text from forms.record_history where record_id = @record order by id desc limit 1", new { record }) ?? "{}")!["state"]!;
        var change = await Change(empty);
        Assert.Null(change["from"]);
        Assert.Equal("registered", Str(change["fromStatus"]));
        Assert.Equal(("pending", "registered"), (Str((await Change(pending))["from"]), Str((await Change(pending))["fromStatus"])));
        Assert.Null((await Change(fresh))["fromStatus"]);
    }

    // ------------------------------------------------------------------------------------------ 8. $resolvedAt at publish

    private async Task<DateTime?> ResolvedAt(Guid record) =>
        await app.Database.Db.Scalar<DateTime?>("select resolved_at from forms.records where id = @record", new { record });

    /// <summary>When the record's status field last changed (its latest history row naming it).</summary>
    private async Task<DateTime> StatusSetAt(Guid record) => await app.Database.Db.Scalar<DateTime>(
        "select max(changed_at) from forms.record_history where record_id = @record and jsonb_exists(changes, 'state')", new { record });

    [DbFact]
    public async Task PublishingBringsTheResolvedDatesInLineWithTheWorkflow()
    {
        var w = await World();
        var approvers = await app.CreateGroup("تأییدکنندگان " + Guid.NewGuid().ToString("N")[..6], w.DesignerId);
        var workflow = JsonNode.Parse(Schema(approvers))!;
        var none = workflow.DeepClone().AsObject();
        none.Remove("workflow");
        // version 1 without a workflow: a record already «تأییدشده» (its note changed afterwards) and one «در بررسی»
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wfa_{Guid.NewGuid().ToString("N")[..8]}", none.ToJsonString());
        var done = await AutomationWorld.Record(w.Clerk, form, new { title = "تأییدشده پیش از گردش کار", amount = 10, state = "approved" });
        await AutomationWorld.Update(w.Clerk, form, done, new { note = "بعدتر" });
        var open = await AutomationWorld.Record(w.Clerk, form, new { title = "در بررسی", amount = 10, state = "review" });
        var approvedAt = await StatusSetAt(done);
        Assert.True(approvedAt < await app.Database.Db.Scalar<DateTime>("select updated_at from forms.records where id = @done", new { done }));

        // version 2 adds the workflow: the approved record is resolved since its status was set, the one under review is not
        await Republish(w.Admin, form, workflow);
        Assert.Equal(approvedAt, await ResolvedAt(done));
        Assert.Null(await ResolvedAt(open));
        var unresolved = (await FormsKit.List(w.Clerk, form, new { rql = "$resolvedAt is empty" }))["items"]!.AsArray().Select(i => Str(i!["id"])).ToList();
        Assert.Equal([open.ToString()], unresolved);
        var rejected = await AutomationWorld.Record(w.Clerk, form, new { title = "ردشده", amount = 10 });
        await AutomationWorld.Update(w.Clerk, form, rejected, new { state = "review" });
        await AutomationWorld.Update(w.Clerk, form, rejected, new { state = "rejected", note = "نه" });
        Assert.NotNull(await ResolvedAt(rejected));

        // version 3: «ردشده» is no longer done, «در بررسی» is — the records follow, the publish's audit event counts them
        var v3 = workflow.DeepClone();
        foreach (var s in v3["workflow"]!["statuses"]!.AsArray())
        {
            if (Str(s!["value"]) == "rejected") s["category"] = "doing";
            if (Str(s["value"]) == "review") s["category"] = "done";
        }
        await Republish(w.Admin, form, v3);
        Assert.Null(await ResolvedAt(rejected));
        var reviewedAt = await StatusSetAt(open);
        Assert.Equal(reviewedAt, await ResolvedAt(open));
        Assert.Equal(approvedAt, await ResolvedAt(done));
        Assert.Equal(2, await app.Database.Db.Scalar<int>("""
            select (details ->> 'resolvedAtRealigned')::int from core.audit_log
            where action = 'form.published' and object_id = @form order by id desc limit 1
            """, new { form = form.ToString() }));
        // approving it moves it within the category: it keeps the date it entered it with
        await AutomationWorld.Update(w.Designer, form, open, new { state = "approved" });
        Assert.Equal(reviewedAt, await ResolvedAt(open));

        // a version without the workflow leaves no record resolved; with it again, the dates come back from the history
        await Republish(w.Admin, form, none);
        Assert.Equal(new DateTime?[] { null, null, null }, [await ResolvedAt(done), await ResolvedAt(open), await ResolvedAt(rejected)]);
        await Republish(w.Admin, form, v3);
        Assert.Equal(approvedAt, await ResolvedAt(done));
        Assert.Equal(await StatusSetAt(open), await ResolvedAt(open));
        Assert.Null(await ResolvedAt(rejected));
    }

    // ------------------------------------------------------------------------------------------ 9. reports

    [DbFact]
    public async Task TheFormsReportsReadTheStatusCategoryAndTheResolvedDate()
    {
        var w = await World();
        var approvers = await app.CreateGroup("تأییدکنندگان " + Guid.NewGuid().ToString("N")[..6], w.DesignerId);
        var workflow = JsonNode.Parse(Schema(approvers))!;
        // version 1: no workflow, and the status hidden from the branch manager
        var none = workflow.DeepClone().AsObject();
        none.Remove("workflow");
        none["components"]!.AsArray().Single(c => Str(c!["key"]) == "state")!["access"] =
            JsonNode.Parse($$"""{"hiddenFor":[{"type":"user","id":"{{w.ManagerId}}"}]}""");
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wfq_{Guid.NewGuid().ToString("N")[..8]}", none.ToJsonString());
        // a record saved then without a status is «ثبت‌شده» for the workflow, so «انجام‌نشده» for reports too
        await AutomationWorld.Record(w.Clerk, form, new { title = "بی‌وضعیت", amount = 10 });
        await AutomationWorld.Record(w.Clerk, form, new { title = "تأییدشده", amount = 10, state = "approved" });
        await Republish(w.Admin, form, workflow);
        await AutomationWorld.Record(w.Clerk, form, new { title = "تازه", amount = 10 });
        var reviewed = await AutomationWorld.Record(w.Clerk, form, new { title = "در بررسی", amount = 10 });
        await AutomationWorld.Update(w.Clerk, form, reviewed, new { state = "review" });
        foreach (var title in new[] { "رد نخست", "رد دوم" })
        {
            var rid = await AutomationWorld.Record(w.Clerk, form, new { title, amount = 10 });
            await AutomationWorld.Update(w.Clerk, form, rid, new { state = "review" });
            await AutomationWorld.Update(w.Clerk, form, rid, new { state = "rejected", note = "نه" });
        }
        var dataset = "form:" + await app.Database.Db.Scalar<string>("select key from forms.forms where id = @form", new { form });
        app.App.Services.GetRequiredService<Raval.Modules.Reports.Catalog>().Invalidate();

        // the form's dataset has the date its records were resolved and the category of their status ...
        var described = (await w.Admin.GetJson("/api/reports/catalog"))["datasets"]!.AsArray().Single(d => Str(d!["key"]) == dataset)!;
        var fields = described["fields"]!.AsArray().ToDictionary(f => Str(f!["key"])!, f => f!);
        Assert.Equal(("تاریخ انجام", "date"), (Str(fields["resolvedAt"]["label"]), Str(fields["resolvedAt"]["type"])));
        Assert.Equal(("دستهٔ وضعیت", "select"), (Str(fields["statusCategory"]["label"]), Str(fields["statusCategory"]["type"])));
        Assert.Equal(["انجام‌نشده", "در جریان", "انجام‌شده"], fields["statusCategory"]["options"]!.AsArray().Select(o => Str(o!["label"])).ToList());
        // ... which group a report, and filter it in RQL as in the records list
        async Task<Dictionary<string, decimal>> ByCategory(HttpClient c) => (await c.PostJson("/api/reports/query", new
        {
            spec = new { dataset, dimensions = new[] { new { field = "statusCategory" } }, measures = new[] { new { agg = "count" } } },
        }))["result"]!["rows"]!.AsArray().ToDictionary(r => Str(r!["d0"]) ?? "", r => r!["m0"]!.GetValue<decimal>());
        Assert.Equal(new Dictionary<string, decimal> { ["todo"] = 2, ["doing"] = 1, ["done"] = 3 }, await ByCategory(w.Admin));
        var resolved = await w.Admin.PostJson("/api/reports/query", new { spec = new { dataset, measures = new[] { new { agg = "count" } } }, rql = "$resolvedAt is not empty" });
        Assert.Equal(3m, resolved["result"]!["totals"]!["m0"]!.GetValue<decimal>());
        // the category is a value of the status: empty for the manager on the records of the version that hid it from them
        Assert.Equal(new Dictionary<string, decimal> { [""] = 2, ["todo"] = 1, ["doing"] = 1, ["done"] = 2 }, await ByCategory(w.Manager));
    }

    // ------------------------------------------------------------------------------------------ 10. a refusal for who is audited

    private async Task<List<(Guid? Actor, JsonNode Details)>> RefusalsAudited(Guid record) =>
        (await app.Database.Db.Query<(Guid? Actor, string Details)>("""
            select actor_id, details::text from core.audit_log where action = 'record.transition_refused' and object_id = @record order by id
            """, new { record = record.ToString() })).Select(r => (r.Actor, JsonNode.Parse(r.Details)!)).ToList();

    [DbFact]
    public async Task ATransitionRefusedToThePersonIsAudited()
    {
        var (w, form, _) = await Setup();
        const string NotYours = "انجام «تأیید» برای شما مجاز نیست.";
        var rid = await AutomationWorld.Record(w.Clerk, form, new { title = "مجوز", amount = 500 });
        await AutomationWorld.Update(w.Clerk, form, rid, new { state = "review" });

        // the clerk is no approver: «تأیید» is refused on the record page (PUT) and on the board (PATCH, bulk changes too),
        // each attempt audited once the transaction it rolled back ended
        var (status, title, _) = await Refusal(await Put(w.Clerk, form, rid, new { state = "approved" }));
        Assert.Equal((422, NotYours), (status, title));
        (status, title, _) = await Refusal(await Patch(w.Clerk, form, rid, new { state = "approved" }, 2));
        Assert.Equal((422, NotYours), (status, title));
        var audited = await RefusalsAudited(rid);
        Assert.Equal(2, audited.Count);
        Assert.All(audited, a => Assert.Equal(w.ClerkId, a.Actor));
        var details = audited[0].Details;
        Assert.Equal(("approve", "تأیید", "review", "approved", NotYours),
            (Str(details["transition"]), Str(details["label"]), Str(details["from"]), Str(details["to"]), Str(details["reason"])));
        Assert.Equal("review", (await Stored(rid)).State);

        // a check of the values (the page's validation), or a transition refused for its values (a required field left
        // empty), is no refusal of the person: nothing more is audited
        var check = await w.Clerk.PostJson($"/api/forms/{form}/validate", new { recordId = rid, data = new { state = "approved" } });
        Assert.False(check["valid"]!.GetValue<bool>());
        Assert.Equal(422, (await Refusal(await Put(w.Clerk, form, rid, new { state = "rejected" }))).Status);
        Assert.Equal(2, (await RefusalsAudited(rid)).Count);
        // the approver takes it
        await AutomationWorld.Update(w.Designer, form, rid, new { state = "approved" });
        Assert.Equal("approved", (await Stored(rid)).State);
    }

    // ------------------------------------------------------------------------------------------ 11. a process's saves

    private Task<Guid?> OpenTask(Guid instance) => app.Database.Db.Scalar<Guid?>(
        "select id from bpm.tasks where instance_id = @instance and status = 'open' order by created_at limit 1", new { instance });

    private static Task<HttpResponseMessage> Complete(HttpClient c, Guid task, object data) =>
        c.PostAsJsonAsync($"/api/tasks/{task}/complete", new { data });

    [DbFact]
    public async Task AProcessStartFormAndItsCaseTasksMoveTheStatusOnlyAlongTransitions()
    {
        var (w, form, _) = await Setup();
        var key = await app.Database.Db.Scalar<string>("select key from forms.forms where id = @form", new { form });
        var processKey = "wfsave" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await w.Admin.PostJson("/api/processes", new { workspaceId = w.Workspace, key = processKey, name = "وام از کارتابل" }))["id"]!.GetValue<Guid>();
        await w.Admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key } })}}
                {{B.User("check", new { assignment = B.ToUser(w.ClerkId), form = new { key } }, "بررسی")}}
                {{B.User("decide", new { assignment = B.ToUser(w.ClerkId), form = new { key } }, "تصمیم")}}
                {{B.End()}}{{B.Flows("start", "check", "decide", "end")}}
                """),
        });
        await w.Admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });

        // the start form saves the case's record through the same check: it starts in the initial status, nothing else
        var (status, title, _) = await Refusal(await w.Admin.PostAsJsonAsync($"/api/processes/{processId}/start",
            new { data = new { title = "پرونده", amount = 500, state = "approved" } }));
        Assert.Equal((422, "رکورد تازه با وضعیت «ثبت‌شده» ثبت می‌شود؛ وضعیت را پس از آن گذارهای گردش کار تغییر می‌دهند."), (status, title));
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.instances where process_id = @processId", new { processId }));
        var instance = (await w.Admin.PostJson($"/api/processes/{processId}/start", new { data = new { title = "پرونده", amount = 500 } }))["instanceId"]!.GetValue<Guid>();
        var caseRecord = await app.Database.Db.Scalar<Guid>("select id from forms.records where process_instance_id = @instance", new { instance });
        Assert.Equal("registered", (await Stored(caseRecord)).State);

        // a case task's form: a move the workflow does not define is refused and the task stays open
        var check = (await OpenTask(instance))!.Value;
        (status, title, _) = await Refusal(await Complete(w.Clerk, check, new { state = "approved" }));
        Assert.Equal((422, "گذار از «ثبت‌شده» به «تأییدشده» در گردش کار این فرم تعریف نشده است."), (status, title));
        Assert.Equal(check, await OpenTask(instance));
        Assert.Equal("registered", (await Stored(caseRecord)).State);
        // «ارسال برای بررسی» is the clerk's to take
        var decide = (await (await Complete(w.Clerk, check, new { state = "review" })).Json())["nextTaskId"]!.GetValue<Guid>();
        Assert.Equal("review", (await Stored(caseRecord)).State);

        // «تأیید» is not: the completion is refused like a save on the record page, and audited once it rolled back
        (status, title, _) = await Refusal(await Complete(w.Clerk, decide, new { state = "approved" }));
        Assert.Equal((422, "انجام «تأیید» برای شما مجاز نیست."), (status, title));
        var audited = await RefusalsAudited(caseRecord);
        Assert.Equal(w.ClerkId, Assert.Single(audited).Actor);
        Assert.Equal(("approve", "review", "approved"), (Str(audited[0].Details["transition"]), Str(audited[0].Details["from"]), Str(audited[0].Details["to"])));
        Assert.Equal(decide, await OpenTask(instance));
        // «رد» asks for its note there too (no refusal of the person, nothing audited), and then closes the case's record
        (status, title, _) = await Refusal(await Complete(w.Clerk, decide, new { state = "rejected" }));
        Assert.Equal((422, "برای «رد»، «یادداشت» را پر کنید."), (status, title));
        (await Complete(w.Clerk, decide, new { state = "rejected", note = "مدارک کامل نیست" })).EnsureSuccessStatusCode();
        Assert.Equal("rejected", (await Stored(caseRecord)).State);
        Assert.NotNull(await ResolvedAt(caseRecord));
        Assert.Null(await OpenTask(instance));
        Assert.Single(await RefusalsAudited(caseRecord));
    }
}
