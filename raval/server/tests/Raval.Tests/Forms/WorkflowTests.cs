using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Jobs;
using Raval.Modules.Forms.Validation;
using Raval.Tests.Automation;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// The workflow of a form (schema.workflow, docs/spec/WORK.md §G), end to end: a new record starts in the initial status;
/// afterwards the status field moves only along a transition — on every path a record is written by (PUT, the board's
/// PATCH, Excel import, bulk changes, automation rules) an illegal one is refused with a Persian reason —, taken by whom it
/// allows (principals or the people a field names, decided on the stored record), whose condition holds, with the fields it
/// requires; the actions after a transition run once; the record page and the board get the transitions a person may take
/// now; $resolvedAt follows the «انجام‌شده» category. The engine lane is paused (<see cref="AutomationTestApp"/>): tests
/// run the outbox, rules and bulk jobs themselves.
/// </summary>
public class WorkflowTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    private static string? Str(JsonNode? n) => n?.GetValue<string>();

    private static string Schema(Guid approvers, string approveActions = "") => $$$"""
        {"components":[
          {"type":"text","key":"title","label":"عنوان","required":true},
          {"type":"currency","key":"amount","label":"مبلغ"},
          {"type":"select","key":"state","label":"وضعیت","options":[
            {"value":"registered","label":"ثبت‌شده"},{"value":"review","label":"در بررسی"},
            {"value":"approved","label":"تأییدشده"},{"value":"rejected","label":"ردشده"}]},
          {"type":"user","key":"reviewer","label":"کارشناس"},
          {"type":"textarea","key":"note","label":"یادداشت"},
          {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"}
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
            {"id":"reopen","label":"بازگشایی","from":["*"],"to":"registered"}
          ]}}
        """;

    /// <summary>A group of approvers (the designer is in it, the clerk is not) and a fresh published form with the workflow.</summary>
    private async Task<(AutomationWorld W, Guid Form, Guid Approvers)> Setup(string approveActions = "")
    {
        var w = await World();
        var approvers = await app.CreateGroup("تأییدکنندگان " + Guid.NewGuid().ToString("N")[..6], w.DesignerId);
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wf_{Guid.NewGuid().ToString("N")[..8]}", Schema(approvers, approveActions));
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

    private async Task<string?> State(Guid record) => Str((await app.Record(record))["state"]);

    private async Task<DateTime?> ResolvedAt(Guid record) =>
        await app.Database.Db.Scalar<DateTime?>("select resolved_at from forms.records where id = @record", new { record });

    private static List<string?> Ids(JsonNode? transitions) => transitions!.AsArray().Select(t => Str(t!["id"])).ToList();

    // ------------------------------------------------------------------------------------------ PUT

    [DbFact]
    public async Task ANewRecordStartsInTheInitialStatusAndPutRefusesAnIllegalTransitionInPersian()
    {
        var (w, form, _) = await Setup();
        var rid = await AutomationWorld.Record(w.Clerk, form, new { title = "درخواست ۱", amount = 500 });
        Assert.Equal("registered", await State(rid));
        // the record page offers sending it for review, with the transition's screen (the reviewer is chosen with it)
        var offered = (await w.Clerk.GetJson($"/api/forms/{form}/records/{rid}"))["workflow"]!["transitions"]!.AsArray();
        Assert.Equal("submit", Str(Assert.Single(offered)!["id"]));
        Assert.Equal(["reviewer"], offered[0]!["screen"]!.AsArray().Select(Str).ToList());

        // a new record does not start in another status
        var (status, title, errors) = await Refusal(await FormsKit.TryCreate(w.Clerk, form, new { title = "درخواست ۲", state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal("رکورد تازه با وضعیت «ثبت‌شده» ثبت می‌شود؛ وضعیت را پس از آن گذارهای گردش کار تغییر می‌دهند.", title);
        Assert.Equal(title, Str(errors!["state"]![0]));

        // registered → approved is no transition of the workflow
        (status, title, errors) = await Refusal(await Put(w.Clerk, form, rid, new { state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal("گذار از «ثبت‌شده» به «تأییدشده» در گردش کار این فرم تعریف نشده است.", title);
        Assert.Equal(title, Str(errors!["state"]![0]));
        Assert.Equal("registered", await State(rid));
        Assert.Equal(1, (await app.RecordMeta(rid)).Version);

        // registered → review is: the save takes it, and its audit names it
        await AutomationWorld.Update(w.Clerk, form, rid, new { state = "review" });
        Assert.Equal("review", await State(rid));
        Assert.Equal("submit", await app.Database.Db.Scalar<string>(
            "select details->>'transition' from core.audit_log where object_id = @id and action = 'record.updated' order by id desc limit 1", new { id = rid.ToString() }));
        // a value that is no status is refused too
        (status, title, _) = await Refusal(await Put(w.Clerk, form, rid, new { state = "lost" }));
        Assert.Equal(422, status);
        Assert.Equal("«lost» از وضعیت‌های گردش کار «وضعیت» نیست.", title);
    }

    // ------------------------------------------------------------------------------------------ PATCH (board)

    [DbFact]
    public async Task TheBoardsPatchRefusesAnIllegalMoveAndAnswersWithTheNextMoves()
    {
        var (w, form, _) = await Setup();
        var rid = await AutomationWorld.Record(w.Clerk, form, new { title = "کارت", amount = 500 });
        var (status, title, errors) = await Refusal(await Patch(w.Clerk, form, rid, new { state = "approved" }, 1));
        Assert.Equal(422, status);
        Assert.Equal("گذار از «ثبت‌شده» به «تأییدشده» در گردش کار این فرم تعریف نشده است.", title);
        Assert.NotNull(errors!["state"]);
        Assert.Equal("registered", await State(rid));

        var moved = await (await Patch(w.Clerk, form, rid, new { state = "review" }, 1)).Json();
        Assert.Equal("review", await State(rid));
        // the clerk may reject (no one is named) and reopen, not approve (neither an approver nor the reviewer)
        Assert.Equal(["reject", "reopen"], Ids(moved["record"]!["transitions"]));
        // a transition's required field is a validator on the board too
        (status, title, errors) = await Refusal(await Patch(w.Clerk, form, rid, new { state = "rejected" }, 2));
        Assert.Equal(422, status);
        Assert.Equal("برای «رد»، «یادداشت» را پر کنید.", title);
        Assert.Equal(title, Str(errors!["note"]![0]));
        var rejected = await (await Patch(w.Clerk, form, rid, new { state = "rejected", note = "مدارک ناقص است" }, 2)).Json();
        Assert.Equal("rejected", await State(rid));
        Assert.Equal(["reopen"], Ids(rejected["record"]!["transitions"]));
    }

    // ------------------------------------------------------------------------------------------ Excel import

    [DbFact]
    public async Task AnImportRefusesRowsThatDoNotStartInTheInitialStatus()
    {
        var (w, form, _) = await Setup();
        byte[] bytes;
        using (var wb = new XLWorkbook())
        {
            var s = wb.Worksheets.Add("درخواست‌ها");
            s.Cell("A1").Value = "عنوان";
            s.Cell("B1").Value = "وضعیت";
            s.Cell("A2").Value = "در آغاز";
            s.Cell("B2").Value = "ثبت‌شده";
            s.Cell("A3").Value = "از میانه";
            s.Cell("B3").Value = "تأییدشده";
            s.Cell("A4").Value = "بی‌وضعیت";
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            bytes = ms.ToArray();
        }
        var blob = await FormsKit.Upload(w.Clerk, "requests.xlsx", bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        var done = await w.Clerk.PostJson($"/api/forms/{form}/import", new { blobId = blob, commit = true, skipInvalid = true });
        Assert.Equal(2, done["imported"]!.GetValue<int>());
        var error = Assert.Single(done["errors"]!.AsArray())!;
        Assert.Equal(3, error["row"]!.GetValue<int>());
        Assert.Equal("رکورد تازه با وضعیت «ثبت‌شده» ثبت می‌شود؛ وضعیت را پس از آن گذارهای گردش کار تغییر می‌دهند.", Str(error["errors"]!["state"]));
        var states = (await FormsKit.List(w.Clerk, form))["items"]!.AsArray().Select(i => Str(i!["data"]!["state"])).ToList();
        Assert.Equal(["registered", "registered"], states);
    }

    // ------------------------------------------------------------------------------------------ bulk changes

    private sealed class Claimed
    {
        public Guid Id { get; set; }
        public string Kind { get; set; } = "";
        public JsonObject? Payload { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public Guid? OwnerId { get; set; }
    }

    /// <summary>Runs the queued forms.bulk jobs as the worker would.</summary>
    private async Task RunBulk()
    {
        var registry = app.Services.GetRequiredService<JobRegistry>();
        for (var n = 0; n < 50; n++)
        {
            var job = await app.Database.Db.One<Claimed>("""
                update core.jobs set status = 'running', attempts = attempts + 1, started_at = coalesce(started_at, now()), locked_by = 'test', locked_until = now() + interval '5 minutes'
                where id = (select id from core.jobs where kind = 'forms.bulk' and status = 'queued' and run_at <= now() order by run_at, id limit 1 for update skip locked)
                returning id, kind, payload, attempts, max_attempts, owner_id
                """);
            if (job is null) return;
            Assert.True(registry.TryGet(job.Kind, out var h));
            await using var scope = app.Services.CreateAsyncScope();
            var handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(h.Type);
            var outcome = await handler.Handle(new JobContext
            {
                Id = job.Id, Kind = job.Kind, Lane = Lanes.Engine, Payload = job.Payload ?? [], Attempt = job.Attempts, MaxAttempts = job.MaxAttempts,
                OwnerId = job.OwnerId, Services = scope.ServiceProvider,
            }, default);
            var status = outcome.Kind switch { JobOutcomeKind.Done => "done", JobOutcomeKind.Fail => "failed", _ => "queued" };
            await app.Database.Db.Exec("update core.jobs set status = @status, last_error = @error, locked_by = null, finished_at = case when @status <> 'queued' then now() end where id = @id",
                new { id = job.Id, status, error = outcome.Error });
            if (outcome.Kind is JobOutcomeKind.Fail or JobOutcomeKind.Retry) throw new InvalidOperationException($"forms.bulk {outcome.Kind}: {outcome.Error}");
        }
    }

    [DbFact]
    public async Task ABulkChangeRefusesTheIllegalTransitionOfEachRecordWithItsReason()
    {
        var (w, form, _) = await Setup();
        var registered = await AutomationWorld.Record(w.Clerk, form, new { title = "تازه", amount = 100 });
        var inReview = await AutomationWorld.Record(w.Clerk, form, new { title = "در بررسی", amount = 100 });
        await AutomationWorld.Update(w.Clerk, form, inReview, new { state = "review" });
        var start = await w.Designer.PostJson($"/api/forms/{form}/records/bulk", new
        {
            action = "set",
            records = new[] { new { id = registered }, new { id = inReview } },
            set = new Dictionary<string, object?> { ["state"] = "approved" },
        });
        var bulk = Guid.Parse(Str(start["id"])!);
        await RunBulk();
        var items = (await w.Designer.GetJson($"/api/forms/{form}/records/bulk/{bulk}/items?pageSize=200"))["items"]!.AsArray()
            .ToDictionary(i => Str(i!["recordId"])!, i => i!);
        Assert.Equal("failed", Str(items[registered.ToString()]["status"]));
        Assert.Equal("گذار از «ثبت‌شده» به «تأییدشده» در گردش کار این فرم تعریف نشده است.", Str(items[registered.ToString()]["message"]));
        Assert.Equal("done", Str(items[inReview.ToString()]["status"]));     // the designer is an approver and the amount is small
        Assert.Equal("registered", await State(registered));
        Assert.Equal("approved", await State(inReview));
    }

    // ------------------------------------------------------------------------------------------ automation rules

    [DbFact]
    public async Task ARuleCannotMoveARecordAlongAnIllegalTransition()
    {
        var (w, form, _) = await Setup();
        var jump = await Rules.Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "پرش به تأیید",
            trigger = new { type = "record.created" },
            condition = Rules.J("""{"field":"amount","op":"gt","value":1000}"""),
            actions = new object[] { new { type = "setField", field = "state", mode = "value", value = "approved" } },
        });
        var submit = await Rules.Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ارسال خودکار",
            trigger = new { type = "record.created" },
            condition = Rules.J("""{"field":"amount","op":"lte","value":1000}"""),
            actions = new object[] { new { type = "setField", field = "state", mode = "value", value = "review" } },
        });
        var big = await AutomationWorld.Record(w.Clerk, form, new { title = "بزرگ", amount = 5000 });
        var small = await AutomationWorld.Record(w.Clerk, form, new { title = "کوچک", amount = 500 });
        await app.Automate();

        var failed = (await app.Runs(jump)).Single(r => r.RecordId == big);
        Assert.Equal("failed", failed.Status);
        Assert.Contains("گذار از «ثبت‌شده» به «تأییدشده» در گردش کار این فرم تعریف نشده است.", failed.Error);
        Assert.Equal("registered", await State(big));
        Assert.Equal("ok", (await app.Runs(submit)).Single(r => r.RecordId == small).Status);
        Assert.Equal("review", await State(small));
    }

    // ------------------------------------------------------------------------------------------ who, conditions, validators

    [DbFact]
    public async Task OnlyThePeopleATransitionAllowsTakeItDecidedOnTheStoredRecord()
    {
        var (w, form, _) = await Setup();
        var rid = await AutomationWorld.Record(w.Clerk, form, new { title = "مجوز", amount = 500 });
        await AutomationWorld.Update(w.Clerk, form, rid, new { state = "review" });

        // the clerk is neither an approver nor the reviewer
        var (status, title, _) = await Refusal(await Put(w.Clerk, form, rid, new { state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal("انجام «تأیید» برای شما مجاز نیست.", title);
        // naming themselves the reviewer in the same save does not let them approve: who is decided on the stored record
        (status, title, _) = await Refusal(await Put(w.Clerk, form, rid, new { reviewer = new { type = "user", id = w.ClerkId }, state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal("انجام «تأیید» برای شما مجاز نیست.", title);
        Assert.Equal("review", await State(rid));

        // once an approver names them the reviewer, they may
        await AutomationWorld.Update(w.Designer, form, rid, new { reviewer = new { type = "user", id = w.ClerkId } });
        await AutomationWorld.Update(w.Clerk, form, rid, new { state = "approved" });
        Assert.Equal("approved", await State(rid));
        Assert.Equal("approve", await app.Database.Db.Scalar<string>(
            "select details->>'transition' from core.audit_log where object_id = @id and action = 'record.updated' order by id desc limit 1", new { id = rid.ToString() }));

        // a member of the approvers' group may without being named
        var other = await AutomationWorld.Record(w.Clerk, form, new { title = "مجوز دوم", amount = 700 });
        await AutomationWorld.Update(w.Clerk, form, other, new { state = "review" });
        await AutomationWorld.Update(w.Designer, form, other, new { state = "approved" });
        Assert.Equal("approved", await State(other));
    }

    [DbFact]
    public async Task AConditionGatesATransitionAndARequiredFieldIsItsValidator()
    {
        var (w, form, _) = await Setup();
        var big = await AutomationWorld.Record(w.Clerk, form, new { title = "وام بزرگ", amount = 5_000_000 });
        await AutomationWorld.Update(w.Clerk, form, big, new { state = "review" });
        // amount < 1000000 does not hold: not even an approver approves it
        var (status, title, _) = await Refusal(await Put(w.Designer, form, big, new { state = "approved" }));
        Assert.Equal(422, status);
        Assert.Equal("شرط «تأیید» برای این رکورد برقرار نیست.", title);
        // the record page offers the designer what they may take: no approval
        var view = await w.Designer.GetJson($"/api/forms/{form}/records/{big}");
        Assert.Equal("review", Str(view["workflow"]!["status"]));
        Assert.Equal(["reject", "reopen"], Ids(view["workflow"]!["transitions"]));
        Assert.Equal(["note"], view["workflow"]!["transitions"]![0]!["require"]!.AsArray().Select(Str).ToList());
        Assert.Equal(4, view["workflow"]!["statuses"]!.AsArray().Count);

        // rejecting needs a note (the transition's validator), keyed to the note
        (status, title, var errors) = await Refusal(await Put(w.Designer, form, big, new { state = "rejected" }));
        Assert.Equal(422, status);
        Assert.Equal("برای «رد»، «یادداشت» را پر کنید.", title);
        Assert.Equal(title, Str(errors!["note"]![0]));
        await AutomationWorld.Update(w.Designer, form, big, new { state = "rejected", note = "سقف وام رعایت نشده است." });
        Assert.Equal("rejected", await State(big));
    }

    [DbFact]
    public async Task ResolvedAtFollowsTheDoneCategory()
    {
        var (w, form, _) = await Setup();
        var rid = await AutomationWorld.Record(w.Clerk, form, new { title = "پایان‌پذیر", amount = 10 });
        Assert.Null(await ResolvedAt(rid));
        await AutomationWorld.Update(w.Clerk, form, rid, new { state = "review" });
        Assert.Null(await ResolvedAt(rid));
        await AutomationWorld.Update(w.Designer, form, rid, new { state = "approved" });
        var resolved = await ResolvedAt(rid);
        Assert.NotNull(resolved);
        // the record answers with it, and lists filter on it
        var view = await w.Clerk.GetJson($"/api/forms/{form}/records/{rid}");
        Assert.NotNull(view["record"]!["resolvedAt"]);
        var done = await FormsKit.List(w.Clerk, form, new { rql = "$resolvedAt is not empty" });
        Assert.Equal(1, done["total"]!.GetValue<int>());
        // reopening (from any status) leaves the category: it is cleared
        await AutomationWorld.Update(w.Clerk, form, rid, new { state = "registered" });
        Assert.Null(await ResolvedAt(rid));
        Assert.Equal(0, (await FormsKit.List(w.Clerk, form, new { rql = "$resolvedAt is not empty" }))["total"]!.GetValue<int>());
    }

    // ------------------------------------------------------------------------------------------ the board

    [DbFact]
    public async Task TheBoardGetsTheStatusesAndEachCardsTransitionsForThePerson()
    {
        var (w, form, _) = await Setup();
        var fresh = await AutomationWorld.Record(w.Clerk, form, new { title = "تازه", amount = 10 });
        var small = await AutomationWorld.Record(w.Clerk, form, new { title = "کوچک", amount = 10 });
        var large = await AutomationWorld.Record(w.Clerk, form, new { title = "بزرگ", amount = 9_000_000 });
        foreach (var r in new[] { small, large }) await AutomationWorld.Update(w.Clerk, form, r, new { state = "review" });

        async Task<Dictionary<Guid, List<string?>>> Moves(HttpClient c)
        {
            var board = await FormsKit.List(c, form, new { group = new { field = "state" } });
            var statuses = board["workflow"]!["statuses"]!.AsArray();
            Assert.Equal(["registered", "review", "approved", "rejected"], statuses.Select(s => Str(s!["value"])).ToList());
            Assert.Equal(["blue", "orange", "green", "red"], statuses.Select(s => Str(s!["color"])).ToList());
            Assert.Equal(["todo", "doing", "done", "done"], statuses.Select(s => Str(s!["category"])).ToList());
            return board["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray())
                .ToDictionary(card => Guid.Parse(Str(card!["id"])!), card => card!["transitions"]!.AsArray().Select(t => Str(t!["to"])).ToList());
        }

        var designer = await Moves(w.Designer);
        Assert.Equal(["review"], designer[fresh]);
        Assert.Equal(["approved", "rejected", "registered"], designer[small]);
        Assert.Equal(["rejected", "registered"], designer[large]);          // the condition does not hold
        var clerk = await Moves(w.Clerk);
        Assert.Equal(["rejected", "registered"], clerk[small]);               // not an approver
        var manager = await Moves(w.Manager);                                 // reads only: nothing moves
        Assert.All(manager.Values, Assert.Empty);

        // the moves of whole columns: the targets of the transitions out of each status (approving names a field of the
        // record too, so the clerk may approve some records); none for someone who may not edit the records
        var expected = new Dictionary<string, List<string?>>
        {
            ["registered"] = ["review"], ["review"] = ["approved", "rejected", "registered"], ["approved"] = ["registered"], ["rejected"] = ["registered"],
        };
        Assert.Equal(expected, await ColumnMoves(w.Designer, form));
        Assert.Equal(expected, await ColumnMoves(w.Clerk, form));
        Assert.All((await ColumnMoves(w.Manager, form)).Values, Assert.Empty);
        Assert.Equal("registered", Str((await FormsKit.List(w.Clerk, form, new { group = new { field = "state" } }))["workflow"]!["initial"]));
    }

    private static async Task<Dictionary<string, List<string?>>> ColumnMoves(HttpClient c, Guid form, string field = "state")
    {
        var moves = (await FormsKit.List(c, form, new { group = new { field } }))["workflow"]!["moves"]!.AsObject();
        return moves.ToDictionary(m => m.Key, m => m.Value!.AsArray().Select(Str).ToList());
    }

    [DbFact]
    public async Task AColumnMovesOnlyToStatusesTheTransitionsLetThePersonReach()
    {
        var w = await World();
        var signers = await app.CreateGroup("امضاکنندگان " + Guid.NewGuid().ToString("N")[..6], w.DesignerId);
        string StageSchema(string stageAccess) => $$$"""
            {"components":[
              {"type":"text","key":"title","label":"عنوان"},
              {"type":"select","key":"stage","label":"مرحله","options":[
                {"value":"open","label":"باز"},{"value":"signed","label":"امضاشده"},{"value":"closed","label":"بسته"}]{{{stageAccess}}}},
              {"type":"user","key":"signer","label":"امضاکننده"}
            ],
            "workflow":{"field":"stage","transitions":[
              {"id":"sign","label":"امضا","from":["open"],"to":"signed","who":[{"type":"group","id":"{{{signers}}}"}]},
              {"id":"close","label":"بستن","from":["signed"],"to":"closed","whoFields":["signer"]},
              {"id":"drop","label":"کنار گذاشتن","from":["open"],"to":"closed"}
            ]}}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wfc_{Guid.NewGuid().ToString("N")[..8]}", StageSchema(""));
        // signing names a group only: the clerk, not in it, never signs; closing names a field of the record
        Assert.Equal(new Dictionary<string, List<string?>> { ["open"] = ["signed", "closed"], ["signed"] = ["closed"], ["closed"] = [] },
            await ColumnMoves(w.Designer, form, "stage"));
        Assert.Equal(new Dictionary<string, List<string?>> { ["open"] = ["closed"], ["signed"] = ["closed"], ["closed"] = [] },
            await ColumnMoves(w.Clerk, form, "stage"));
        // the status field read-only for the clerk: none of the clerk's columns moves
        var locked = await FormsKit.Form(w.Admin, w.Workspace, $"wfl_{Guid.NewGuid().ToString("N")[..8]}",
            StageSchema($$""","access":{"readOnlyFor":[{"type":"user","id":"{{w.ClerkId}}","name":"clerk"}]}"""));
        Assert.All((await ColumnMoves(w.Clerk, locked, "stage")).Values, Assert.Empty);
        Assert.Equal(["signed", "closed"], (await ColumnMoves(w.Designer, locked, "stage"))["open"]);
    }

    // ------------------------------------------------------------------------------------------ actions after a transition

    [DbFact]
    public async Task TheActionsAfterATransitionRunOnceAndChangeOnlyFromTheDesigner()
    {
        var (w, form, approvers) = await Setup("""
            ,"actions":[{"type":"comment","body":"درخواست تأیید شد."}]
            """);
        var rules = (await w.Admin.GetJson($"/api/automation/rules?formId={form}")).AsArray();
        var rule = Assert.Single(rules)!;
        Assert.Equal("approve", Str(rule["workflowTransition"]));
        Assert.Equal("گردش کار: تأیید", Str(rule["name"]));
        var ruleId = Guid.Parse(Str(rule["id"])!);
        // the rules page does not change it
        var edit = await w.Admin.PutAsJsonAsync($"/api/automation/rules/{ruleId}", new
        {
            name = "دستی", trigger = new { type = "record.created" }, actions = new object[] { new { type = "comment", body = "x" } },
        });
        Assert.Equal(400, (int)edit.StatusCode);
        Assert.Contains("گردش کار فرم", Str((await FormsKit.ErrorBody(edit))["title"]));
        Assert.Equal(400, (int)(await w.Admin.DeleteAsync($"/api/automation/rules/{ruleId}")).StatusCode);

        var rid = await AutomationWorld.Record(w.Clerk, form, new { title = "با اقدام", amount = 10 });
        await AutomationWorld.Update(w.Clerk, form, rid, new { state = "review" });
        await app.Automate();
        Assert.Empty(await app.Runs(ruleId));                                 // submitting is another transition
        await AutomationWorld.Update(w.Designer, form, rid, new { state = "approved" });
        await app.Automate();
        await app.Automate();
        var run = Assert.Single(await app.Runs(ruleId));
        Assert.Equal("ok", run.Status);
        Assert.Equal(rid, run.RecordId);
        Assert.Equal(1, await app.Count("select count(*) from forms.record_comments where record_id = @rid and body = 'درخواست تأیید شد.'", new { rid }));

        // published again without actions, the rule goes
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(Schema(approvers)), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "بی‌اقدام" });
        Assert.Empty((await w.Admin.GetJson($"/api/automation/rules?formId={form}")).AsArray());
    }

    [DbFact]
    public async Task PublishingRefusesActionsThePublisherCouldNotMakeAsARule()
    {
        var w = await World();
        var approvers = await app.CreateGroup("تأییدکنندگان " + Guid.NewGuid().ToString("N")[..6], w.DesignerId);
        var form = await FormsKit.Form(w.Admin, w.Workspace, $"wfbad_{Guid.NewGuid().ToString("N")[..8]}",
            Schema(approvers, ""","actions":[{"type":"setField","field":"missing","mode":"value","value":"x"}]"""), publish: false);
        var r = await w.Admin.PostAsJsonAsync($"/api/forms/{form}/publish", new { note = "نخست" });
        Assert.Equal(422, (int)r.StatusCode);
        var errors = (await FormsKit.ErrorBody(r))["errors"]!["workflow"]!.AsArray().Select(Str).ToList();
        Assert.Contains(errors, e => e!.StartsWith("اقدام‌های پس از گذار «تأیید»:", StringComparison.Ordinal));
        Assert.Null(await app.Database.Db.Scalar<int?>("select current_version from forms.forms where id = @form", new { form }));
    }

    // ------------------------------------------------------------------------------------------ the linter

    private static List<string> Lint(string workflow) =>
        FormLinter.Lint(JsonNode.Parse($$$"""
            {"components":[
              {"type":"text","key":"title","label":"عنوان"},
              {"type":"currency","key":"amount","label":"مبلغ"},
              {"type":"select","key":"state","label":"وضعیت","default":"a","options":[{"value":"a","label":"الف"},{"value":"b","label":"ب"},{"value":"c","label":"ج"}]},
              {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true},
              {"type":"text","key":"secret","label":"محرمانه","access":{"hiddenFor":[{"type":"everyone"}]}},
              {"type":"user","key":"reviewer","label":"کارشناس"}
            ],
            "workflow": {{{workflow}}} }
            """)).Where(i => i.Severity == "error" && i.Key == WorkflowLinter.Key).Select(i => i.Message).ToList();

    [Fact]
    public void TheLinterKeepsTheWorkflowSoundAndItsChecksAwayFromSensitiveFields()
    {
        Assert.Empty(Lint("""
            {"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","whoFields":["reviewer","$owner"],"conditionText":"amount > 5","require":["title"]},
                                            {"id":"back","label":"برگرد","from":["*"],"to":"a"}]}
            """));
        Assert.Contains("«عنوان» فهرست کشویی یا گزینه‌ای نیست؛ وضعیت گردش کار یکی از این دو است.", Lint("""{"field":"title"}"""));
        Assert.Contains("وضعیت مقصد گذار «برو» را از گزینه‌های «وضعیت» انتخاب کنید.",
            Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"z"}]}"""));
        Assert.Contains("دو گذار از «الف» به «ب» هست؛ هر جفت وضعیت یک گذار دارد.",
            Lint("""{"field":"state","transitions":[{"id":"x","label":"یک","from":["a"],"to":"b"},{"id":"y","label":"دو","from":["a","c"],"to":"b"}]}"""));
        Assert.Contains("شرط گذار «برو» از «کد ملی» استفاده می‌کند که حساس است یا برای کسانی پنهان است.",
            Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","condition":{"field":"nationalCode","op":"startsWith","value":"0"}}]}"""));
        Assert.Contains(Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","conditionText":"secret = 'x'"}]}"""),
            m => m.StartsWith("شرط گذار «برو»:", StringComparison.Ordinal));
        Assert.Contains("گذار «برو» «کد ملی» را لازم می‌داند که حساس است یا برای کسانی پنهان است.",
            Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","require":["nationalCode"]}]}"""));
        // a transition's screen: fields people fill with it, none closed to anyone, never the status itself
        Assert.Empty(Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","screen":["reviewer","title"]}]}"""));
        Assert.Equal([
                "صفحهٔ گذار «برو» «محرمانه» را نشان می‌دهد که حساس است یا برای کسانی پنهان است.",
                "وضعیت را خود گذار «برو» تعیین می‌کند؛ «وضعیت» در صفحهٔ آن نمی‌آید.",
                "فیلد «gone» در صفحهٔ گذار «برو» در فرم نیست.",
            ],
            Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","screen":["secret","state","gone"]}]}"""));
        Assert.Contains("«مبلغ» در گذار «برو» فیلد کاربر، گروه یا واحد سازمانی نیست.",
            Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","whoFields":["amount"]}]}"""));
        Assert.Contains("مقدار پیش‌فرض «وضعیت» باید وضعیت آغازین گردش کار («ب») باشد.", Lint("""{"field":"state","initial":"b"}"""));
        Assert.Contains("وب‌هوک پس از گذار «برو» سرآیند محرمانه دارد؛ طرح فرم رمز نگه نمی‌دارد. برای وب‌هوک با کلید، قاعدهٔ اتوماسیون بسازید.",
            Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"b","actions":[{"type":"webhook","url":"https://x.example/h","secretHeader":{"name":"X-Key","value":"s3cret"}}]}]}"""));
        Assert.Contains("گذار «برو» از «الف» به خودش است.", Lint("""{"field":"state","transitions":[{"id":"go","label":"برو","from":["a"],"to":"a"}]}"""));
    }
}
