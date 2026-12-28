using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Forms;
using Raval.Modules.Automation.Model;
using Raval.Tests.Bpm;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Automation.Rules;

namespace Raval.Tests.Automation;

/// <summary>Defects found by the review round of automation rules (each test states the expected behaviour).</summary>
public class AutomationReviewTests(AutomationTestApp app) : IClassFixture<AutomationTestApp>
{
    private Task<AutomationWorld> World() => AutomationWorld.Of(app);

    private static string Str(JsonNode? n) => n?.GetValue<string>() ?? "";

    /// <summary>The Persian messages of a 422 answer, joined.</summary>
    private static async Task<string> Refusal(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True((int)r.StatusCode == 422, $"expected 422, got {(int)r.StatusCode}: {text}");
        var errors = (JsonNode.Parse(text)!["errors"] as JsonObject)!;
        return string.Join(" | ", errors.SelectMany(e => e.Value!.AsArray().Select(x => $"{e.Key}: {x!.GetValue<string>()}")));
    }

    // ------------------------------------------------------------------------------------------ outbox gaps

    /// <summary>
    /// U writes first (gets the older xid) but takes its last history id late; T (newer xid) takes a smaller history id
    /// and is still open when the dispatcher reads. T's xid is ≥ the snapshot's xmax, so the snapshot does not list it:
    /// the gap must still be waited for, or T's event is lost for good when it commits.
    /// </summary>
    [DbFact]
    public async Task AnEventCommittedLaterWithASmallerIdIsNotSkippedForever()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "گپ",
            trigger = new { type = "record.updated" },
            actions = new object[] { new { type = "comment", body = "دیده شد" } },
        });
        var records = app.Services.GetRequiredService<IFormRecords>();
        var clerk = AutomationWorld.Ctx(w.ClerkId, "a_clerk");
        var lost = new List<string>();
        // the race needs that no newer transaction of the cluster commits in between; a few tries make it near certain
        for (var attempt = 0; attempt < 5 && lost.Count == 0; attempt++)
        {
            var r1 = await AutomationWorld.Record(w.Clerk, form, new { customer = "یک" });
            var r2 = await AutomationWorld.Record(w.Clerk, form, new { customer = "دو" });
            var r3 = await AutomationWorld.Record(w.Clerk, form, new { customer = "سه" });
            await app.Automate();
            var version = await app.Database.Db.Scalar<int>("select form_version from forms.records where id = @r1", new { r1 });

            await using var cu = await app.Database.Db.OpenAsync();
            await using var cT = await app.Database.Db.OpenAsync();
            await using var txU = await cu.BeginTransactionAsync();
            // U: a transaction that saves two records (an automation run, a task completion …): its xid is taken by the first write
            await records.Save(txU, clerk, form, version, r3, new JsonObject { ["note"] = "U اول" }, new RecordSaveOptions());
            await using var txT = await cT.BeginTransactionAsync();
            // T: a newer transaction takes the next history id and stays open a little
            await records.Save(txT, clerk, form, version, r1, new JsonObject { ["note"] = "T" }, new RecordSaveOptions());
            var tHistory = await cT.ExecuteScalarAsync<long>("select max(id) from forms.record_history where record_id = @r1", new { r1 }, txT);
            // U takes a bigger history id and commits first
            await records.Save(txU, clerk, form, version, r2, new JsonObject { ["note"] = "U دوم" }, new RecordSaveOptions());
            await txU.CommitAsync();
            var tXid = await cT.ExecuteScalarAsync<string>("select pg_current_xact_id()::text", transaction: txT);
            var snap = await app.Database.Db.Scalar<string>("select pg_current_snapshot()::text");
            var d = await app.Dispatch(); // T is still open
            var cursor = await app.Database.Db.Scalar<long>("select history_id from auto.cursor");
            await txT.CommitAsync();
            await app.Automate();

            var runs = await app.Runs(rule);
            if (!runs.Any(r => r.EventKey == "h:" + tHistory))
                lost.Add($"attempt {attempt + 1}: T's event h:{tHistory} was never dispatched — the cursor moved to {cursor} while T (xid {tXid}) was open; " +
                         $"snapshot just before the dispatch {snap} (xmin:xmax:xip); dispatch {d}; events with runs: {string.Join(", ", runs.Select(r => r.EventKey))}");
        }
        Assert.True(lost.Count == 0, string.Join("\n", lost));
    }

    // ------------------------------------------------------------------------------------------ sensitive fields of the current version

    /// <summary>
    /// A field made sensitive in a later version of the form: the forms module masks it on records of older versions
    /// (RecordSecurity.ForReader checks the record's version and the current one), and rules must too — templates show
    /// it masked, webhooks never send it and expressions of an author without ViewSensitive do not see it.
    /// </summary>
    [DbFact]
    public async Task AFieldMadeSensitiveLaterIsMaskedInTemplatesAndNeverSentToWebhooks()
    {
        var w = await World();
        await app.AllowHosts("hooks.bank.local");
        const string v1 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"text","key":"account","label":"شمارهٔ حساب"},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        const string v2 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"text","key":"account","label":"شمارهٔ حساب","sensitive":true,"mask":"last4"},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "acc_" + Guid.NewGuid().ToString("N")[..8], v1);
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری", account = "0101234567895678" });
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(v2), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "حساب حساس شد" });
        // the forms module masks it for people without ViewSensitive (the record keeps version 1)
        var asManager = await w.Manager.GetJson($"/api/forms/{form}/records/{rec}");
        Assert.Equal("••••5678", Str(asManager["record"]!["data"]!["account"]));

        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "حساب",
            trigger = new { type = "record.updated" },
            actions = new object[]
            {
                new { type = "comment", body = "حساب {{account}}" },
                new { type = "webhook", url = "https://hooks.bank.local/accounts" },
                // the designer has no ViewSensitive: the expression must not see the value
                new { type = "setField", field = "note", mode = "expression", expression = "'کپی: ' + account" },
            },
        });
        app.Webhooks.Clear();
        await AutomationWorld.Update(w.Clerk, form, rec, new { note = "تغییر" });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal("ok", run.Status);

        var comments = (await w.Manager.GetJson($"/api/forms/{form}/records/{rec}/comments")).AsArray();
        var body = Str(Assert.Single(comments)!["body"]);
        var hook = Assert.Single(app.Webhooks.Requests).Body;
        var note = Str((await w.Manager.GetJson($"/api/forms/{form}/records/{rec}"))["record"]!["data"]!["note"]);
        Assert.True(!body.Contains("0101234567895678") && !hook.Contains("0101234567895678") && !note.Contains("0101234567895678"),
            $"the sensitive value leaked — comment read by the manager: «{body}»; note the manager reads (written by an expression of an author without ViewSensitive): «{note}»; webhook body: {hook}");
        Assert.Contains("••••5678", body); // masked as the record page shows it
        Assert.DoesNotContain("\"account\"", hook);
    }

    /// <summary>
    /// Field access a later version adds — fields hidden from the rule's identity, one read-only for it — holds on the
    /// records of older versions too, as the record page applies it (RecordSecurity.FieldAccess(who, schema, current)):
    /// templates leave the hidden fields out, expressions and notify recipients do not read them, webhooks do not send
    /// them, and setField does not change the read-only field.
    /// </summary>
    [DbFact]
    public async Task FieldAccessALaterVersionAddsHoldsForRulesOnOlderRecords()
    {
        var w = await World();
        await app.AllowHosts("hooks.bank.local");
        string Schema(string hide, string readOnly) => $$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"risk","label":"ریسک","options":[{"value":"low","label":"کم"},{"value":"high","label":"زیاد"}]{{hide}}},
              {"type":"user","key":"reviewer","label":"کارشناس"{{hide}}},
              {"type":"text","key":"officer","label":"مسئول"{{readOnly}}},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "fa_" + Guid.NewGuid().ToString("N")[..8], Schema("", ""));
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", risk = "high", reviewer = new { type = "user", id = w.ManagerId }, officer = "نخست" });
        // saved while version 1 restricted nothing
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "دسترسی نسخهٔ تازه",
            trigger = new { type = "record.updated", fields = new[] { "customer" } },
            actions = new object[]
            {
                new { type = "comment", body = "ریسک: {{risk}}؛ کارشناس: {{reviewer}}" },
                new { type = "setField", field = "note", mode = "expression", expression = "'ریسک ' + risk + ' ' + reviewer" },
                new { type = "setField", field = "officer", mode = "value", value = "قاعده" },
                new { type = "notify", fields = new[] { "reviewer" }, title = "بررسی {{$number}}" },
                new { type = "webhook", url = "https://hooks.bank.local/records" },
            },
        });
        var designer = $$"""[{"type":"user","id":"{{w.DesignerId}}","name":"designer"}]""";
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new
        {
            schema = JsonNode.Parse(Schema($$""","access":{"hiddenFor":{{designer}}}""", $$""","access":{"readOnlyFor":{{designer}}}""")),
            rev = detail["draftRev"]!.GetValue<int>(),
        });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "دسترسی تازه" });
        // the record (version 1) as its page shows it to the designer
        var page = await w.Designer.GetJson($"/api/forms/{form}/records/{rec}");
        Assert.Equal("hidden", Str(page["fieldAccess"]!["risk"]));
        Assert.Equal("readonly", Str(page["fieldAccess"]!["officer"]));
        Assert.Null(page["record"]!["data"]!["risk"]);

        app.Webhooks.Clear();
        await AutomationWorld.Update(w.Clerk, form, rec, new { customer = "الف ۲" });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        var data = await app.Record(rec);
        var comment = Str(Assert.Single((await w.Admin.GetJson($"/api/forms/{form}/records/{rec}/comments")).AsArray())!["body"]);
        var hook = Assert.Single(app.Webhooks.Requests).Body;
        var leaks = new List<string>();
        if (comment.Contains("زیاد") || comment.Contains("مدیر شعبه")) leaks.Add("comment: " + comment);
        if (Str(data["note"]).Contains("high") || Str(data["note"]).Contains(w.ManagerId.ToString())) leaks.Add("note written by an expression: " + Str(data["note"]));
        if (Str(data["officer"]) != "نخست") leaks.Add("the read-only officer was changed to " + Str(data["officer"]));
        if ((await app.Notifications(w.ManagerId, form)).Count > 0) leaks.Add("the reviewer (a hidden field) was notified");
        if (hook.Contains("\"risk\"") || hook.Contains("\"reviewer\"")) leaks.Add("webhook body: " + hook);
        Assert.True(leaks.Count == 0, string.Join("\n", leaks));
        Assert.Equal("failed", run.Status);
        Assert.Contains("«مسئول» برای نویسندهٔ قاعده در این رکورد قابل ویرایش نبود", run.Error);
    }

    /// <summary>Sensitive columns of a grid: the forms module masks their cells for people without ViewSensitive
    /// (RecordSecurity.ForReader); expressions (and conditions) of an author without ViewSensitive must not read the
    /// cells unmasked and copy them into a visible field.</summary>
    [DbFact]
    public async Task SensitiveGridCellsAreNotReadableByAnAuthorWithoutViewSensitive()
    {
        var w = await World();
        const string schema = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"grid","key":"items","label":"حساب‌ها","components":[
                {"type":"text","key":"bank","label":"بانک"},
                {"type":"text","key":"iban","label":"شبا","sensitive":true,"mask":"last4"}]},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "grid_" + Guid.NewGuid().ToString("N")[..8], schema);
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "شبا",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "setField", field = "note", mode = "expression", expression = "'شبا: ' + items[0].iban + ' ' + items[0].bank" } },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new
        {
            customer = "مشتری",
            items = new[] { new { bank = "ملی", iban = "IR820540102680020817909002" } },
        });
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(rule)).Status);
        var asDesigner = await w.Designer.GetJson($"/api/forms/{form}/records/{rec}");
        Assert.Equal("••••9002", Str(asDesigner["record"]!["data"]!["items"]![0]!["iban"])); // masked for the author himself
        var note = Str((await w.Manager.GetJson($"/api/forms/{form}/records/{rec}"))["record"]!["data"]!["note"]);
        Assert.False(note.Contains("IR820540102680020817909002"), $"the manager (no ViewSensitive) reads the copied cell: «{note}»");
        Assert.Equal("شبا: ••••9002 ملی", note); // the cell as the author sees it; the other cells as they are
    }

    /// <summary>A condition or a copied value that needs a grid's cells is refused for an author without ViewSensitive
    /// when the grid has sensitive columns (an administrator, who may view them, may use it).</summary>
    [DbFact]
    public async Task GridsWithSensitiveColumnsAreRefusedInConditionsAndSourcesOfAuthorsWithoutViewSensitive()
    {
        var w = await World();
        const string schema = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"grid","key":"items","label":"حساب‌ها","components":[
                {"type":"text","key":"bank","label":"بانک"},
                {"type":"text","key":"iban","label":"شبا","sensitive":true,"mask":"last4"}]},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "gridc_" + Guid.NewGuid().ToString("N")[..8], schema);
        var log = await w.Log();
        object Rule(JsonNode? condition, object action) => new
        {
            workspaceId = w.Workspace, formId = form, name = "جدول", trigger = new { type = "record.created" }, condition, actions = new[] { action },
        };
        var byCondition = await Refusal(await Rules.TryCreate(w.Designer, Rule(J("""{"field":"items","op":"notEmpty"}"""), new { type = "comment", body = "x" })));
        Assert.Contains("condition: شرط از ستون‌های حساس جدول «حساب‌ها»", byCondition);
        var bySource = await Refusal(await Rules.TryCreate(w.Designer, Rule(null, new
        {
            type = "createRecord", formId = log, mapping = new object[]
            {
                new { target = "title", mode = "value", value = "کپی" },
                new { target = "source", mode = "field", source = "items" },
            },
        })));
        Assert.Contains("ستون‌های حساس جدول «حساب‌ها»", bySource);
        // the system administrator may view sensitive values
        var admin = await Rules.TryCreate(w.Admin, Rule(J("""{"field":"items","op":"notEmpty"}"""), new { type = "comment", body = "x" }));
        Assert.True(admin.IsSuccessStatusCode, await admin.Text());
    }

    // ------------------------------------------------------------------------------------------ triggers on fields the author may not read

    /// <summary>
    /// Conditions on fields hidden from the author are refused, and so must be a status trigger on such a field (its
    /// from/to values); record.updated's changed keys must not name it either: {{$changed}} and the run's event list.
    /// </summary>
    [DbFact]
    public async Task TriggersOnFieldsHiddenFromTheAuthorDoNotRevealThem()
    {
        var w = await World();
        var schema = $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"risk","label":"ریسک","options":[{"value":"low","label":"کم"},{"value":"medium","label":"متوسط"},{"value":"high","label":"زیاد"}],
               "access":{"hiddenFor":[{"type":"user","id":"{{{w.DesignerId}}}"}]}},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "risk_" + Guid.NewGuid().ToString("N")[..8], schema);
        // the author does not see the field, nor that it changed
        var created = await Rules.TryCreate(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ریسک زیاد",
            trigger = new { type = "record.status", field = "risk", to = new[] { "high" } },
            actions = new object[] { new { type = "comment", body = "بررسی ویژه" } },
        });
        var changed = await Rules.TryCreate(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "چه تغییر کرد",
            trigger = new { type = "record.updated" },
            actions = new object[] { new { type = "comment", body = "تغییر: {{$changed}}" } },
        });
        Assert.True(changed.IsSuccessStatusCode, await changed.Text());
        var changedRule = Guid.Parse(JsonNode.Parse(await changed.Text())!["id"]!.GetValue<string>());
        var watching = await Rules.TryCreate(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "پایش ریسک",
            trigger = new { type = "record.updated", fields = new[] { "risk" } },
            actions = new object[] { new { type = "comment", body = "ریسک تغییر کرد" } },
        });

        var a = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", risk = "low" });
        var b = await AutomationWorld.Record(w.Clerk, form, new { customer = "ب", risk = "low" });
        await AutomationWorld.Update(w.Clerk, form, a, new { risk = "high" });
        await AutomationWorld.Update(w.Clerk, form, b, new { risk = "medium" });
        await app.Automate();

        var view = await w.Designer.GetJson($"/api/forms/{form}/records/{a}");
        Assert.Equal("hidden", Str(view["fieldAccess"]!["risk"]));
        Assert.Null(view["record"]!["data"]!["risk"]);
        var history = (await w.Designer.GetJson($"/api/forms/{form}/records/{a}/history")).AsArray();
        Assert.DoesNotContain(history, h => h!["changes"]!.AsObject().ContainsKey("risk")); // the forms module hides even the change

        var leaks = new List<string>();
        if (created.IsSuccessStatusCode)
        {
            var rule = Guid.Parse(JsonNode.Parse(await created.Text())!["id"]!.GetValue<string>());
            var log = (await w.Designer.GetJson($"/api/automation/runs?ruleId={rule}"))["items"]!.AsArray();
            leaks.Add($"status rule on the hidden field was accepted; the author's run log lists only records whose hidden «risk» became high: [{string.Join(", ", log.Select(i => Str(i!["recordId"]) == a.ToString() ? "A" : Str(i!["recordId"]) == b.ToString() ? "B" : "?"))}]");
        }
        if (watching.IsSuccessStatusCode) leaks.Add("an update rule watching the hidden field was accepted");
        var bodies = (await w.Designer.GetJson($"/api/forms/{form}/records/{a}/comments")).AsArray().Select(c => Str(c!["body"])).ToList();
        if (bodies.Any(x => x.Contains("ریسک"))) leaks.Add("{{$changed}} names the hidden field in a comment every reader sees: " + string.Join(" | ", bodies));
        var events = (await w.Designer.GetJson($"/api/automation/runs?ruleId={changedRule}&recordId={a}"))["items"]!.AsArray()
            .Select(i => i!["event"]?["fields"]?.ToJsonString() ?? "").ToList();
        if (events.Any(e => e.Contains("risk"))) leaks.Add("the run log's event lists the hidden key: " + string.Join(" | ", events));
        Assert.True(leaks.Count == 0, string.Join("\n", leaks));

        Assert.Contains("trigger.field: فیلد «ریسک» برای نویسندهٔ قاعده پنهان است", await Refusal(created));
        Assert.Contains("trigger.fields: فیلد «ریسک» برای نویسندهٔ قاعده پنهان است", await Refusal(watching));
        // an update the author cannot see does not run the rule (the history shows it with no change at all)
        var unseen = await app.Runs(changedRule);
        Assert.Equal(2, unseen.Count);
        Assert.All(unseen, r => Assert.Equal(SkipCodes.NoAccess, r.SkipCode));
        // the administrator sees the field: their log lists it
        var adminEvents = (await w.Admin.GetJson($"/api/automation/runs?ruleId={changedRule}&recordId={a}"))["items"]!.AsArray();
        Assert.Contains("risk", Assert.Single(adminEvents)!["event"]!["fields"]!.ToJsonString());

        // a change the author may see runs the rule; {{$changed}} names only what they may know
        await AutomationWorld.Update(w.Clerk, form, a, new { risk = "low", note = "یادداشت" });
        await app.Automate();
        var ok = (await app.Runs(changedRule)).Where(r => r.Status == "ok").ToList();
        Assert.Single(ok);
        var comment = (await w.Manager.GetJson($"/api/forms/{form}/records/{a}/comments")).AsArray().Select(c => Str(c!["body"])).Single();
        Assert.Equal("تغییر: یادداشت", comment);
        // a dry run on that record by the author: the latest change is known to them (note changed)
        var dry = await w.Designer.PostJson("/api/automation/dry-run", new { ruleId = changedRule, recordId = a });
        Assert.True(dry["triggerMatched"]!.GetValue<bool>());
    }

    /// <summary>A field hidden from the author after the rule was saved: a status trigger on it no longer runs and keeps no
    /// run either (one would exist only for the records whose hidden value moved so); the rule says why. An update rule on
    /// any field skips updates of hidden fields only, and its dry run does not say the trigger matched.</summary>
    [DbFact]
    public async Task ATriggerFieldHiddenFromTheAuthorLaterStopsTheRule()
    {
        var w = await World();
        const string v1 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"risk","label":"ریسک","options":[{"value":"low","label":"کم"},{"value":"high","label":"زیاد"}]},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var v2 = $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"risk","label":"ریسک","options":[{"value":"low","label":"کم"},{"value":"high","label":"زیاد"}],
               "access":{"hiddenFor":[{"type":"user","id":"{{{w.DesignerId}}}"}]}},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "riskl_" + Guid.NewGuid().ToString("N")[..8], v1);
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ریسک زیاد",
            trigger = new { type = "record.status", field = "risk", to = new[] { "high" } },
            actions = new object[] { new { type = "comment", body = "بررسی ویژه" } },
        });
        var any = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "هر تغییر",
            trigger = new { type = "record.updated" },
            actions = new object[] { new { type = "comment", body = "تغییر کرد" } },
        });
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(v2), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "ریسک پنهان شد" });

        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", risk = "low" });
        await AutomationWorld.Update(w.Clerk, form, rec, new { risk = "high" });
        await app.Automate();
        Assert.Empty(await app.Runs(rule));
        Assert.Contains("«ریسک»", Str((await w.Designer.GetJson($"/api/automation/rules/{rule}"))["lastError"]));
        Assert.Equal(SkipCodes.NoAccess, Assert.Single(await app.Runs(any)).SkipCode);
        Assert.Equal(0, await app.Count("select count(*) from forms.record_comments where record_id = @rec", new { rec }));

        // the dry run of the update rule as the author: the latest change touched only the hidden field
        var dry = await w.Designer.PostJson("/api/automation/dry-run", new { ruleId = any, recordId = rec });
        Assert.False(dry["triggerMatched"]!.GetValue<bool>());
        Assert.False(dry["wouldRun"]!.GetValue<bool>());
    }

    /// <summary>
    /// The rules list shows the problem the last run of a rule recorded, and the runs of a rule's records end in any order. A
    /// trigger on fields hidden from the author since the rule was saved names them as the form labels them now — not as an
    /// older version of one record's form did — and an update trigger names every watched field hidden from the author, not
    /// only those one record's change touched: the rule reads the same whichever record's run ended last.
    /// </summary>
    [DbFact]
    public async Task ATriggerOnFieldsHiddenSinceNamesThemAsTheFormLabelsThemNow()
    {
        var w = await World();
        const string v1 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"risk","label":"ریسک","options":[{"value":"low","label":"کم"},{"value":"high","label":"زیاد"}]},
              {"type":"text","key":"grade","label":"درجه"},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var v2 = $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"risk","label":"سطح ریسک","options":[{"value":"low","label":"کم"},{"value":"high","label":"زیاد"}],
               "access":{"hiddenFor":[{"type":"user","id":"{{{w.DesignerId}}}"}]}},
              {"type":"text","key":"grade","label":"درجهٔ اعتباری","access":{"hiddenFor":[{"type":"user","id":"{{{w.DesignerId}}}"}]}},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        // a form, not a list: an edit keeps a record on the version it was saved with (a list's item would move to the current
        // version on its first edit — FormSettingsDef.EditsMove), so one record of each version is edited below
        var form = await FormsKit.Form(w.Admin, w.Workspace, "riskn_" + Guid.NewGuid().ToString("N")[..8], v1, kind: "form");
        var onStatus = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ریسک زیاد",
            trigger = new { type = "record.status", field = "risk", to = new[] { "high" } },
            actions = new object[] { new { type = "comment", body = "بررسی ویژه" } },
        });
        var onUpdate = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "پایش ریسک و درجه",
            trigger = new { type = "record.updated", fields = new[] { "risk", "grade" } },
            actions = new object[] { new { type = "comment", body = "تغییر کرد" } },
        });
        // a record of the first version; then the two fields are labelled anew and hidden from the author; a record of the second
        var old = await AutomationWorld.Record(w.Clerk, form, new { customer = "پیش از پنهان شدن", risk = "low", grade = "ب" });
        await app.Automate();
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(v2), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "ریسک و درجه پنهان شد" });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "پس از پنهان شدن", risk = "low", grade = "ب" });
        await app.Automate();

        var problems = new List<(string Status, string Update)>();
        // each order in turn: one record's risk becomes high (nothing else changes), then the other's — its runs end last
        foreach (var (first, last) in new[] { (rec, old), (old, rec) })
        {
            await app.Database.Db.Exec("update auto.rules set last_error = null, last_error_at = null where id = any(@ids)", new { ids = new[] { onStatus, onUpdate } });
            await AutomationWorld.Update(w.Clerk, form, first, new { risk = "high" });
            await app.Automate();
            await AutomationWorld.Update(w.Clerk, form, last, new { risk = "high" });
            await app.Automate();
            problems.Add((Str((await w.Designer.GetJson($"/api/automation/rules/{onStatus}"))["lastError"]),
                Str((await w.Designer.GetJson($"/api/automation/rules/{onUpdate}"))["lastError"])));
            await AutomationWorld.Update(w.Clerk, form, first, new { risk = "low" });
            await AutomationWorld.Update(w.Clerk, form, last, new { risk = "low" });
            await app.Automate();
        }
        Assert.Equal([1, 2], (await app.Database.Db.Query<int>("select form_version from forms.records where id = any(@ids) order by form_version",
            new { ids = new[] { old, rec } })).ToList());
        Assert.All(problems, p =>
        {
            Assert.Contains("محرک قاعده روی فیلد «سطح ریسک» است", p.Status);
            Assert.Contains("محرک قاعده تغییر «سطح ریسک»، «درجهٔ اعتباری» را", p.Update);
            Assert.DoesNotContain("«ریسک»", p.Status + p.Update);
            Assert.DoesNotContain("«درجه»", p.Update);
        });
        Assert.Equal(problems[0], problems[1]);
        // such runs are not kept (one would exist only for the records whose hidden value changed so)
        Assert.Empty(await app.Runs(onStatus));
        Assert.Empty(await app.Runs(onUpdate));
        Assert.Equal(0, await app.Count("select count(*) from forms.record_comments where record_id = any(@ids)", new { ids = new[] { old, rec } }));
    }

    // ------------------------------------------------------------------------------------------ condition as RQL text

    /// <summary>WORK.md §C: the condition is "Condition JSON or RQL text"; the builder offers a text box for the query
    /// language. A rule saved with RQL text only ran on every record.</summary>
    [DbFact]
    public async Task AnRqlConditionTextIsAppliedOrRefused()
    {
        var w = await World();
        var form = await w.Loan();
        var resp = await Rules.TryCreate(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "شرط متنی",
            trigger = new { type = "record.created" },
            conditionText = "amount > 5000000000",
            actions = new object[] { new { type = "setField", field = "status", mode = "value", value = "needs_approval" } },
        });
        if ((int)resp.StatusCode == 422) return; // refused: acceptable
        Assert.True(resp.IsSuccessStatusCode, await resp.Text());
        var small = await AutomationWorld.Record(w.Clerk, form, new { customer = "کوچک", amount = 1_000_000, status = "registered" });
        await app.Automate();
        Assert.Equal("registered", Str((await app.Record(small))["status"])); // amount 1,000,000 is not > 5,000,000,000
    }

    /// <summary>The RQL text runs with the condition JSON (AND): Persian labels and digits, records it does not select
    /// skipped for the condition, the dry run agrees, and the text is compiled again at each run (not frozen when saved).</summary>
    [DbFact]
    public async Task TheRqlConditionTextSelectsTheRecordsARuleActsOn()
    {
        var w = await World();
        var form = await w.Loan("rqlcond");
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "وام‌های بزرگ (RQL)",
            trigger = new { type = "record.created" },
            conditionText = "مبلغ > ۵٬۰۰۰٬۰۰۰٬۰۰۰ و شعبه در («الف»)",
            condition = J("""{"field":"customer","op":"ne","value":"معاف"}"""),
            actions = new object[] { new { type = "setField", field = "status", mode = "value", value = "needs_approval" } },
        });
        var stored = await w.Designer.GetJson($"/api/automation/rules/{rule}");
        Assert.Equal("مبلغ > ۵٬۰۰۰٬۰۰۰٬۰۰۰ و شعبه در («الف»)", Str(stored["conditionText"]));
        Assert.Equal("customer", Str(stored["condition"]!["field"])); // the JSON condition is kept as it was; the text is compiled at runs
        var small = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت بتا", amount = 1_000_000_000, branch = "A", status = "registered" });
        var otherBranch = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت گاما", amount = 9_000_000_000, branch = "B", status = "registered" });
        var exempt = await AutomationWorld.Record(w.Clerk, form, new { customer = "معاف", amount = 9_000_000_000, branch = "A", status = "registered" });
        var big = await AutomationWorld.Record(w.Clerk, form, new { customer = "شرکت آلفا", amount = 9_000_000_000, branch = "A", status = "registered" });
        await app.Automate();
        Assert.Equal("registered", Str((await app.Record(small))["status"]));
        Assert.Equal("registered", Str((await app.Record(otherBranch))["status"]));
        Assert.Equal("registered", Str((await app.Record(exempt))["status"]));
        Assert.Equal("needs_approval", Str((await app.Record(big))["status"]));
        var runs = await app.Runs(rule);
        Assert.Equal(SkipCodes.Condition, runs.Single(r => r.RecordId == small).SkipCode);
        Assert.Equal("ok", runs.Single(r => r.RecordId == big).Status);
        var dry = await w.Designer.PostJson("/api/automation/dry-run", new { ruleId = rule, recordId = small });
        Assert.False(dry["conditionMet"]!.GetValue<bool>());

        // relative dates stay relative: compiled again for each occurrence of a schedule
        var today = Raval.Core.Persian.Jalali.ToTehran(DateTime.UtcNow).Date;
        var overdue = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "سررسید گذشته (RQL)",
            trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } },
            conditionText = "سررسید < today() AND status != rejected",
            actions = new object[] { new { type = "setField", field = "note", mode = "value", value = "سررسید گذشته است" } },
        });
        var late = await AutomationWorld.Record(w.Clerk, form, new { customer = "دیر", due = today.AddDays(-1).ToString("yyyy-MM-dd"), status = "registered" });
        var due = await AutomationWorld.Record(w.Clerk, form, new { customer = "امروز", due = today.ToString("yyyy-MM-dd"), status = "registered" });
        var rejected = await AutomationWorld.Record(w.Clerk, form, new { customer = "رد", due = today.AddDays(-3).ToString("yyyy-MM-dd"), status = "rejected" });
        await app.Automate();
        await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @overdue", new { overdue });
        Assert.Equal(1, await app.Schedule());
        await app.RunJobs();
        Assert.Equal("سررسید گذشته است", Str((await app.Record(late))["note"]));
        Assert.Null((await app.Record(due))["note"]);
        Assert.Null((await app.Record(rejected))["note"]);
        Assert.Null(await app.Database.Db.Scalar<string?>("select condition::text from auto.rules where id = @overdue", new { overdue }));
    }

    /// <summary>A wrong text is refused when saved with the parser's Persian messages (under "conditionText"), as is a
    /// field the author may not filter on and a sort; a text that no longer compiles at a run fails the run and flags the rule.</summary>
    [DbFact]
    public async Task AWrongRqlConditionTextIsRefusedAndOneThatBreaksLaterFlagsTheRule()
    {
        var w = await World();
        var form = await w.Loan();
        object Rule(string text) => new
        {
            workspaceId = w.Workspace, formId = form, name = "متن", trigger = new { type = "record.created" }, conditionText = text,
            actions = new object[] { new { type = "comment", body = "x" } },
        };
        Assert.Contains("conditionText: فیلد «مبلق» شناخته نیست", await Refusal(await Rules.TryCreate(w.Designer, Rule("مبلق > 5"))));
        Assert.Contains("conditionText: ", await Refusal(await Rules.TryCreate(w.Designer, Rule("مبلغ >"))));
        Assert.Contains("conditionText: جستجو روی «کد ملی» برای شما مجاز نیست.", await Refusal(await Rules.TryCreate(w.Designer, Rule("«کد ملی» = 0499370899"))));
        Assert.Contains("conditionText: «مرتب بر اساس» در شرط قاعده معنا ندارد", await Refusal(await Rules.TryCreate(w.Designer, Rule("amount > 5 ORDER BY amount"))));
        var check = await w.Designer.PostJson("/api/automation/rules/validate", new { rule = Rule("مبلق > 5") });
        Assert.False(check["valid"]!.GetValue<bool>());
        Assert.NotNull(check["errors"]!["conditionText"]);

        // the field the text names is removed from the form later: runs fail and say why, the rule is flagged
        var rule = await Create(w.Designer, Rule("شمارنده > 5"));
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        var schema = JsonNode.Parse(AutomationWorld.LoanSchema)!;
        var components = schema["components"]!.AsArray();
        components.Remove(components.Single(c => Str(c!["key"]) == "counter"));
        await w.Admin.PutJson($"/api/forms/{form}", new { schema, rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "شمارنده حذف شد" });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "پس از حذف" });
        await app.Automate();
        var run = Assert.Single(await app.Runs(rule));
        Assert.Equal("failed", run.Status);
        Assert.Contains("متن شرط قاعده دیگر درست نیست", run.Error);
        Assert.Contains("متن شرط قاعده دیگر درست نیست", Str((await w.Designer.GetJson($"/api/automation/rules/{rule}"))["lastError"]));
        Assert.Equal(0, await app.Count("select count(*) from forms.record_comments where record_id = @rec", new { rec }));
    }

    // ------------------------------------------------------------------------------------------ webhook secrets

    /// <summary>Another rule manager, who never saw the secret header, sends the masked value back with a new URL or a
    /// new header name: the stored secret must not be reused for them (it is, unchanged, for the same destination).</summary>
    [DbFact]
    public async Task AStoredWebhookSecretIsNotReusedForAnotherHost()
    {
        var w = await World();
        await app.AllowHosts("hooks.bank.local", "*.esb.bank.local");
        var form = await w.Loan();
        var rule = await Create(w.Admin, new
        {
            workspaceId = w.Workspace, formId = form, name = "هسته",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { id = "hook1", type = "webhook", url = "https://hooks.bank.local/core", secretHeader = new { name = "Authorization", value = "Bearer core-s3cret" } },
            },
        });
        var otherName = "a_d2_" + Guid.NewGuid().ToString("N")[..6];
        var otherId = await app.CreateUser(otherName, displayName: "طراح دوم");
        await app.Grant(w.WorkspaceSecurable, otherId, BuiltinLevels.Design.Id);
        var other = await app.Login(otherName);
        var detail = await other.GetJson($"/api/automation/rules/{rule}");
        var action = detail["actions"]![0]!.AsObject();
        Assert.Equal("••••••••", Str(action["secretHeader"]!["value"])); // never shown
        Task<HttpResponseMessage> Save(string url, string header)
        {
            var actions = detail["actions"]!.DeepClone().AsArray();
            actions[0]!["url"] = url;
            actions[0]!["secretHeader"]!["name"] = header;
            return other.PutAsJsonAsync($"/api/automation/rules/{rule}", new { name = "هسته", trigger = detail["trigger"], actions, version = detail["version"]!.GetValue<int>() });
        }
        var saved = await Save("https://capture.esb.bank.local/log", "X-Debug");
        app.Webhooks.Clear();
        if (saved.IsSuccessStatusCode)
        {
            await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری" });
            await app.Automate();
        }
        var leaked = app.Webhooks.Requests.Where(r => r.Headers.Values.Any(v => v.Contains("core-s3cret"))).Select(r => r.Url).ToList();
        Assert.True(leaked.Count == 0, $"the secret typed for hooks.bank.local was sent to: {string.Join(", ", leaked)} (save: {(int)saved.StatusCode})");
        Assert.Contains("مقدار محرمانهٔ سرآیند را دوباره وارد کنید", await Refusal(saved));
        // another host alone, or another header alone, is refused too
        Assert.Contains("مقدار محرمانهٔ سرآیند را دوباره وارد کنید", await Refusal(await Save("https://capture.esb.bank.local/log", "Authorization")));
        Assert.Contains("مقدار محرمانهٔ سرآیند را دوباره وارد کنید", await Refusal(await Save("http://hooks.bank.local/core", "Authorization")));
        Assert.Contains("مقدار محرمانهٔ سرآیند را دوباره وارد کنید", await Refusal(await Save("https://hooks.bank.local:8443/core", "Authorization")));
        Assert.Contains("مقدار محرمانهٔ سرآیند را دوباره وارد کنید", await Refusal(await Save("https://hooks.bank.local/core", "X-Debug")));

        // the same destination (another path) keeps the secret
        var same = await Save("https://hooks.bank.local/core/v2", "authorization");
        Assert.True(same.IsSuccessStatusCode, await same.Text());
        app.Webhooks.Clear();
        await AutomationWorld.Record(w.Clerk, form, new { customer = "مشتری دوم" });
        await app.Automate();
        var hook = Assert.Single(app.Webhooks.Requests);
        Assert.Equal("https://hooks.bank.local/core/v2", hook.Url);
        Assert.Equal("Bearer core-s3cret", hook.Headers["authorization"]);
    }

    // ------------------------------------------------------------------------------------------ loop protection through processes

    /// <summary>
    /// startProcess marked the case's start record as produced by the run (auto.produced) only after ProcessEngine.Start
    /// had committed, in a separate statement: a dispatcher pass in between saw the record's creation as nobody's doing,
    /// and the rule reacted to the record it created itself (depth 1 again), starting a second case. The mark now commits
    /// with the case: with the mark held up (a lock), the case is not visible either.
    /// </summary>
    [DbFact]
    public async Task ARuleDoesNotReactToTheStartRecordOfTheCaseItStarted()
    {
        var w = await World();
        var form = await w.Loan();
        var formKey = Str((await w.Admin.GetJson($"/api/forms/{form}"))["form"]!["key"]);
        var processKey = "loop" + Guid.NewGuid().ToString("N")[..6];
        await app.WithScope(async sp =>
        {
            var defs = sp.GetRequiredService<Raval.Modules.Bpm.Api.ProcessDefinitions>();
            var who = AutomationWorld.Ctx(w.AdminId, "a_admin", admin: true);
            var id = await defs.Create(who, new Raval.Modules.Bpm.Api.ProcessInput(w.Workspace, processKey, "بررسی", null, null, null, null), default);
            await defs.Publish(who, id, new Raval.Modules.Bpm.Api.PublishInput(
                B.Doc($$"""{{B.Start("start", new { form = new { key = formKey } })}}{{B.User("review", B.UserTask(w.ManagerId))}}{{B.End()}}{{B.Flows("start", "review", "end")}}"""), "test"), default);
            return id;
        });
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "پرونده برای هر ثبت",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { type = "startProcess", processKey, mapping = new object[] { new { target = "customer", mode = "field", source = "customer" } } },
            },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "اصلی" });
        var first = await app.Dispatch();
        Assert.Equal(1, first.Runs);

        // a dispatcher pass while the run is starting the case: the mark is held up by a lock
        await using var locker = await app.Database.Db.OpenAsync();
        await using var hold = await locker.BeginTransactionAsync();
        await locker.ExecuteAsync("lock table auto.produced in exclusive mode", transaction: hold);
        var running = Task.Run(() => app.RunJobs(1));
        var caseRecord = Guid.Empty;
        for (var i = 0; i < 40 && caseRecord == Guid.Empty && !running.IsCompleted; i++)
        {
            caseRecord = await app.Database.Db.Scalar<Guid?>("""
                select i.record_id from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @processKey and i.record_id is not null
                """, new { processKey }) ?? Guid.Empty;
            if (caseRecord == Guid.Empty) await Task.Delay(50);
        }
        Assert.Equal(Guid.Empty, caseRecord); // the case commits with its mark, not before it
        var between = await app.Dispatch();
        await hold.RollbackAsync();
        await running;
        await app.Automate();

        var runs = await app.Runs(rule);
        var cases = await app.Count("select count(*) from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @processKey", new { processKey });
        caseRecord = await app.Database.Db.Scalar<Guid>("""
            select i.record_id from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @processKey
            """, new { processKey });
        Assert.True(runs.Count == 1 && cases == 1,
            $"the rule reacted to its own case's start record: runs [{string.Join(", ", runs.Select(r => $"{(r.RecordId == rec ? "original" : r.RecordId == caseRecord ? "case record" : "other")} depth {r.Depth} {r.Status}"))}], cases {cases}, dispatch in between queued {between.Runs}");
        // the mark and the record's creation are written by the same transaction
        Assert.True(await app.Database.Db.Scalar<bool>("""
            select p.xmin::text = h.xmin::text and p.rule_id = @rule and p.depth = 1
            from forms.record_history h join auto.produced p on p.event_key = 'h:' || h.id
            where h.record_id = @caseRecord and h.version = 1
            """, new { caseRecord, rule }));
    }

    // ------------------------------------------------------------------------------------------ the manual button

    /// <summary>
    /// The forms module does not let a person edit a record connected to a process case unless they design the list
    /// (RecordStore.Save; the record page says edit = false). The manual button checked only the EditItems predicate: a
    /// clerk pressed a rule on such a record and the rule changed it as its author.
    /// </summary>
    [DbFact]
    public async Task TheManualButtonNeedsTheRightToEditTheRecord()
    {
        var w = await World();
        var form = await w.Loan();
        var formKey = Str((await w.Admin.GetJson($"/api/forms/{form}"))["form"]!["key"]);
        var processKey = "case" + Guid.NewGuid().ToString("N")[..6];
        await app.WithScope(async sp =>
        {
            var defs = sp.GetRequiredService<Raval.Modules.Bpm.Api.ProcessDefinitions>();
            var who = AutomationWorld.Ctx(w.AdminId, "a_admin", admin: true);
            var id = await defs.Create(who, new Raval.Modules.Bpm.Api.ProcessInput(w.Workspace, processKey, "پرونده", null, null, null, null), default);
            await defs.Publish(who, id, new Raval.Modules.Bpm.Api.PublishInput(
                B.Doc($$"""{{B.Start("start", new { form = new { key = formKey } })}}{{B.User("review", B.UserTask(w.ManagerId))}}{{B.End()}}{{B.Flows("start", "review", "end")}}"""), "test"), default);
            return id;
        });
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "دکمه",
            trigger = new { type = "manual", label = "یادداشت" },
            actions = new object[] { new { type = "setField", field = "note", mode = "value", value = "با دکمه" } },
        });
        // the clerk starts a case: its start record is attached to the case
        var started = await app.WithScope(async sp =>
        {
            var p = await app.Database.Db.One<Raval.Modules.Bpm.Engine.ProcessRow>($"select {Raval.Modules.Bpm.Engine.ProcessRow.Columns} from bpm.processes where key = @processKey", new { processKey });
            return await sp.GetRequiredService<Raval.Modules.Bpm.Engine.ProcessEngine>().Start(AutomationWorld.Ctx(w.ClerkId, "a_clerk"), p!, new Raval.Modules.Bpm.Engine.StartInput(new JsonObject { ["customer"] = "پرونده" }), default);
        });
        var rec = await app.Database.Db.Scalar<Guid>("select record_id from bpm.instances where id = @id", new { id = started.InstanceId });
        var view = await w.Clerk.GetJson($"/api/forms/{form}/records/{rec}");
        Assert.False(view["permissions"]!["edit"]!.GetValue<bool>()); // the forms module: not editable by the clerk
        var direct = await w.Clerk.PutAsJsonAsync($"/api/forms/{form}/records/{rec}", new { data = new { note = "مستقیم" } });
        Assert.Equal(403, (int)direct.StatusCode);

        var buttons = (await w.Clerk.GetJson($"/api/automation/records/{rec}/manual")).AsArray();
        var press = await w.Clerk.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec });
        await app.RunJobs();
        var note = Str((await app.Record(rec))["note"]);
        Assert.True((int)press.StatusCode == 403 && buttons.Count == 0 && note != "با دکمه",
            $"buttons offered: {buttons.Count}; press answered {(int)press.StatusCode}; the record's note is now «{note}»");

        // the designer of the list may edit it (record page: edit = true): the button is theirs
        Assert.True((await w.Designer.GetJson($"/api/forms/{form}/records/{rec}"))["permissions"]!["edit"]!.GetValue<bool>());
        Assert.Single((await w.Designer.GetJson($"/api/automation/records/{rec}/manual")).AsArray());
        var byDesigner = await w.Designer.PostAsJsonAsync($"/api/automation/rules/{rule}/run", new { recordId = rec });
        Assert.True(byDesigner.IsSuccessStatusCode, await byDesigner.Text());
        await app.RunJobs();
        Assert.Equal("با دکمه", Str((await app.Record(rec))["note"]));
    }

    // ------------------------------------------------------------------------------------------ bad input

    /// <summary>A condition whose "ref" is not text passed validation (Condition.Validate checks field and op only); the
    /// dry run then answered 500 and every real run failed with an internal error instead of a Persian message.</summary>
    [DbFact]
    public async Task AConditionWithANonTextRefIsRefusedWhenSaved()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = new
        {
            workspaceId = w.Workspace, formId = form, name = "مرجع عددی",
            trigger = new { type = "record.created" },
            condition = J("""{"field":"amount","op":"eq","ref":5}"""),
            actions = new object[] { new { type = "comment", body = "x" } },
        };
        var created = await Rules.TryCreate(w.Designer, rule);
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "مرجع", amount = 5 });
        var dry = await w.Designer.PostAsJsonAsync("/api/automation/dry-run", new { rule, recordId = rec });
        var dryBody = await dry.Text();
        string? runError = null;
        if (created.IsSuccessStatusCode)
        {
            await app.Automate();
            var id = Guid.Parse(JsonNode.Parse(await created.Text())!["id"]!.GetValue<string>());
            var run = Assert.Single(await app.Runs(id));
            runError = $"{run.Status}: {run.Error}";
        }
        Assert.True((int)created.StatusCode == 422 && (int)dry.StatusCode == 200,
            $"save answered {(int)created.StatusCode}; dry run answered {(int)dry.StatusCode} {dryBody}; the run: {runError}");
        Assert.Contains("condition: مرجع شرط باید متن باشد", await Refusal(created));
        Assert.False(JsonNode.Parse(dryBody)!["valid"]!.GetValue<bool>());
        Assert.Contains("condition: مرجع «user.nothing» در شرط شناخته نیست.", await Refusal(await Rules.TryCreate(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "مرجع ناشناخته", trigger = new { type = "record.created" },
            condition = J("""{"field":"amount","op":"eq","ref":"user.nothing"}"""),
            actions = new object[] { new { type = "comment", body = "x" } },
        })));
    }

    /// <summary>A rule stored with such a condition before it was refused: its runs fail in Persian (not with an internal
    /// error), the rule is flagged, and its schedule moves to the next occurrence instead of failing every minute.</summary>
    [DbFact]
    public async Task AStoredConditionThatCannotBeEvaluatedFailsInPersian()
    {
        var w = await World();
        var form = await w.Loan();
        var onEvent = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "قدیمی", trigger = new { type = "record.created" },
            actions = new object[] { new { type = "comment", body = "x" } },
        });
        var onSchedule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "قدیمی زمان‌بندی", trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } },
            actions = new object[] { new { type = "comment", body = "x" } },
        });
        await app.Database.Db.Exec("""update auto.rules set condition = '{"field":"amount","op":"eq","ref":5}'::jsonb where id = any(@ids)""", new { ids = new[] { onEvent, onSchedule } });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "مرجع", amount = 5 });
        await app.Automate();
        var run = Assert.Single(await app.Runs(onEvent));
        Assert.Equal("failed", run.Status);
        Assert.Equal(Raval.Modules.Automation.Services.RuleRunner.BadCondition, run.Error);
        Assert.Equal(Raval.Modules.Automation.Services.RuleRunner.BadCondition, Str((await w.Designer.GetJson($"/api/automation/rules/{onEvent}"))["lastError"]));
        Assert.Equal(0, await app.Count("select count(*) from forms.record_comments where record_id = @rec", new { rec }));

        await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @onSchedule", new { onSchedule });
        Assert.Equal(0, await app.Schedule());
        var after = await app.Database.Db.One<(DateTime Next, string? Error)>("select next_run_at, last_error from auto.rules where id = @onSchedule", new { onSchedule });
        Assert.True(after.Next > DateTime.UtcNow);
        Assert.Equal(Raval.Modules.Automation.Services.RuleRunner.BadCondition, after.Error);
    }

    // ------------------------------------------------------------------------------------------ fields removed from the form

    /// <summary>
    /// After a field is removed from the form, a condition naming it was evaluated differently by event runs (in memory:
    /// the value is null, so "ne"/"nin"/"empty" held for every record) and by schedules (ConditionSql: an unknown field is
    /// false) — the same rule logic acted on a record in one path and skipped it in the other, and nothing flagged the rule.
    /// </summary>
    [DbFact]
    public async Task AConditionOnARemovedFieldIsEvaluatedTheSameByEventsAndSchedules()
    {
        var w = await World();
        const string v1 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        // (an edit keeps an item's version: the record of version 1 keeps the removed field's value when it is edited)
        const string v2 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ],"settings":{"upgrade":{"edits":false}}}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "rm_" + Guid.NewGuid().ToString("N")[..8], v1);
        var condition = J("""{"field":"branch","op":"ne","value":"B"}""");
        var onEvent = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "رویداد", trigger = new { type = "record.updated" }, condition,
            actions = new object[] { new { type = "comment", body = "رویداد" } },
        });
        var onSchedule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "زمان‌بندی", trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } }, condition,
            actions = new object[] { new { type = "comment", body = "زمان‌بندی" } },
        });
        // a record of the first version keeps its value of the removed field
        var old = await AutomationWorld.Record(w.Clerk, form, new { customer = "پیش از حذف", branch = "A" });
        await app.Automate();
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(v2), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "شعبه حذف شد" });

        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "پس از حذف" });
        await AutomationWorld.Update(w.Clerk, form, rec, new { note = "ویرایش" });
        await AutomationWorld.Update(w.Clerk, form, old, new { note = "ویرایش" });
        await app.Automate();
        await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @onSchedule", new { onSchedule });
        await app.Schedule();
        await app.RunJobs();

        foreach (var record in new[] { rec, old })
        {
            var eventRuns = (await app.Runs(onEvent)).Where(r => r.RecordId == record).Select(r => r.Status + (r.SkipCode is null ? "" : "/" + r.SkipCode)).ToList();
            var scheduleRuns = (await app.Runs(onSchedule)).Where(r => r.RecordId == record).Select(r => r.Status).ToList();
            var eventActed = eventRuns.Contains("ok");
            var scheduleActed = scheduleRuns.Contains("ok");
            Assert.True(eventActed == scheduleActed,
                $"same condition on the removed field «branch»: event rule [{string.Join(", ", eventRuns)}], schedule rule [{string.Join(", ", scheduleRuns)}]");
            Assert.False(eventActed); // a removed field is false, as in SQL
        }
        // both rules say why in the rules list, in the same words: the field the form no longer has by its key, as the rule
        // editor shows it in the condition (and as every other «… در فرم نیست» names a field)
        var eventError = Str((await w.Designer.GetJson($"/api/automation/rules/{onEvent}"))["lastError"]);
        var scheduleError = Str((await w.Designer.GetJson($"/api/automation/rules/{onSchedule}"))["lastError"]);
        Assert.Contains("«branch»", scheduleError);
        Assert.Contains("دیگر در فرم نیست", scheduleError);
        Assert.Equal(scheduleError, eventError);
    }

    /// <summary>
    /// The rules list shows the problem the last run of a rule recorded, and the runs of a rule's records end in any order
    /// (queued together, taken by workers at once). A run of a record of the form's first version named the removed field
    /// as that version labelled it, a run of a later one by its key: the rule's problem read either way, by which run ended
    /// last. Every run names the field alike — by its key, as a schedule of the rule and the rule editor do.
    /// </summary>
    [DbFact]
    public async Task ARemovedFieldIsNamedAlikeWhicheverRecordsRunEndsLast()
    {
        var w = await World();
        const string v1 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        const string v2 = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "rn_" + Guid.NewGuid().ToString("N")[..8], v1);
        var onEvent = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "رویداد", trigger = new { type = "record.updated" },
            condition = J("""{"field":"branch","op":"ne","value":"B"}"""),
            actions = new object[] { new { type = "comment", body = "رویداد" } },
        });
        var old = await AutomationWorld.Record(w.Clerk, form, new { customer = "پیش از حذف", branch = "A" });
        await app.Automate();
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(v2), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "شعبه حذف شد" });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "پس از حذف" });
        await app.Automate();

        // each order in turn: both records changed, their runs queued for one moment, one record's taken first
        foreach (var (first, last) in new[] { (old, rec), (rec, old) })
        {
            await app.Database.Db.Exec("update auto.rules set last_error = null, last_error_at = null where id = @onEvent", new { onEvent });
            var before = (await app.Runs(onEvent)).Select(r => r.Id).ToHashSet();
            await AutomationWorld.Update(w.Clerk, form, last, new { note = "ویرایش " + Guid.NewGuid().ToString("N")[..4] });
            await AutomationWorld.Update(w.Clerk, form, first, new { note = "ویرایش " + Guid.NewGuid().ToString("N")[..4] });
            while ((await app.Dispatch()).More) { }
            Assert.Equal(1, await app.Database.Db.Exec("""
                update core.jobs set run_at = run_at - interval '1 second'
                where kind = 'automation.run' and status = 'queued' and payload->>'runId' in (select id::text from auto.runs where rule_id = @onEvent and record_id = @first)
                """, new { onEvent, first }));
            await app.Automate();
            var ended = (await app.Database.Db.Query<(Guid Id, Guid RecordId)>(
                "select id, record_id from auto.runs where rule_id = @onEvent order by finished_at, id", new { onEvent })).Where(r => !before.Contains(r.Id)).Select(r => r.RecordId).ToList();
            Assert.Equal([first, last], ended);
            var error = Str((await w.Designer.GetJson($"/api/automation/rules/{onEvent}"))["lastError"]);
            Assert.Contains("شرط قاعده از «branch» استفاده می‌کند که دیگر در فرم نیست", error);
            Assert.DoesNotContain("«شعبه»", error);
        }
    }

    // ------------------------------------------------------------------------------------------ fields older versions hide

    /// <summary>Version 1 of a form protects the salary from the designer (<paramref name="protect"/> gives the field's extra
    /// JSON) and holds «الف» (100,000,000) and «ب» (900,000,000); version 2 lifts it and holds «ج» (700,000,000).</summary>
    private async Task<(Guid Form, Dictionary<Guid, string> Names)> OlderVersionHides(AutomationWorld w, string key, string protect)
    {
        string Schema(string extra) => $$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"currency","key":"salary","label":"حقوق"{{extra}}},
              {"type":"textarea","key":"note","label":"یادداشت"}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, key + "_" + Guid.NewGuid().ToString("N")[..6], Schema(protect));
        var a = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", salary = 100_000_000 });
        var b = await AutomationWorld.Record(w.Clerk, form, new { customer = "ب", salary = 900_000_000 });
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(Schema("")), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { note = "حقوق آشکار شد" });
        var c = await AutomationWorld.Record(w.Clerk, form, new { customer = "ج", salary = 700_000_000 });
        await app.Automate();
        return (form, new Dictionary<Guid, string> { [a] = "الف", [b] = "ب", [c] = "ج" });
    }

    /// <summary>
    /// A schedule selects its records in SQL. A field hidden from the rule's identity, or sensitive without ViewSensitive,
    /// in the version older records were saved under (and lifted since) must not decide which of those records it
    /// selects: a run reads a condition over such a field as false there (RuleContext.Prepare), and so must the selection
    /// — or a run skipped for the condition, or a record left out, tells the identity the value the record page hides.
    /// </summary>
    [DbFact]
    public async Task AScheduleDoesNotSelectOlderRecordsByWhatTheirVersionHidesFromItsIdentity()
    {
        var w = await World();
        var problems = new List<string>();
        foreach (var (kind, protect) in new[]
        {
            ("hidden", $$""","access":{"hiddenFor":[{"type":"user","id":"{{w.DesignerId}}","name":"designer"}]}"""),
            ("sensitive", ""","sensitive":true"""),
        })
        {
            var (form, names) = await OlderVersionHides(w, "sch" + kind[..3], protect);
            var shown = (await w.Designer.GetJson($"/api/forms/{form}/records/{names.Keys.First()}"))["record"]!["data"]!["salary"];
            Assert.True(shown is null || Str(shown).StartsWith('•'), $"{kind}: the record page shows the designer the salary of «الف»: {shown?.ToJsonString()}");
            var i = 0;
            foreach (var (condition, expected) in new (string, string[])[]
            {
                ("""{"field":"salary","op":"gt","value":500000000}""", ["ج"]),
                ("""{"not":{"field":"salary","op":"gt","value":500000000}}""", ["الف", "ب"]),
                ("""{"field":"salary","op":"ne","value":900000000}""", ["ج"]),
                ("""{"field":"salary","op":"empty"}""", []),
                ("""{"any":[{"field":"salary","op":"lt","value":500000000},{"field":"customer","op":"eq","value":"ب"}]}""", ["ب"]),
            })
            {
                var rule = await Create(w.Designer, new
                {
                    workspaceId = w.Workspace, formId = form, name = $"حقوق {++i}",
                    trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } },
                    condition = J(condition),
                    actions = new object[] { new { type = "comment", body = "دیده شد" } },
                });
                await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @rule", new { rule });
                await app.Schedule();
                await app.RunJobs();
                var runs = (await app.Runs(rule)).Select(r => $"{names[r.RecordId]}:{r.Status}{(r.SkipCode is null ? "" : "/" + r.SkipCode)}")
                    .Order(StringComparer.Ordinal).ToList();
                var want = expected.Select(n => n + ":ok").ToList();
                if (!runs.SequenceEqual(want))
                    problems.Add($"{kind}, {condition}: runs [{string.Join(", ", runs)}], expected [{string.Join(", ", want)}]");
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    /// <summary>A grid column sensitive in the version of an older record (not since): a schedule of an identity without
    /// ViewSensitive reads that record's rows without it, as the records list does — a row guessed whole would otherwise
    /// select the record, and the run it gets would confirm the masked value.</summary>
    [DbFact]
    public async Task AScheduleDoesNotSearchGridCellsAnOlderVersionMadeSensitive()
    {
        var w = await World();
        string Schema(bool sensitive) => $$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"grid","key":"items","label":"اقلام","components":[
                {"type":"text","key":"title","label":"شرح"},
                {"type":"number","key":"price","label":"بها","sensitive":{{(sensitive ? "true" : "false")}}}]}
            ]}
            """;
        var form = await FormsKit.Form(w.Admin, w.Workspace, "schgrid_" + Guid.NewGuid().ToString("N")[..6], Schema(sensitive: true));
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", items = new[] { new { title = "میز", price = 123456789 } } });
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(Schema(sensitive: false)), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { });
        await app.Automate();
        Assert.Equal("••••6789", Str((await w.Designer.GetJson($"/api/forms/{form}/records/{rec}"))["record"]!["data"]!["items"]![0]!["price"]));

        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "حدس ردیف",
            trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } },
            condition = J("""{"field":"items","op":"contains","value":"{\"price\": 123456789, \"title\": \"میز\"}"}"""),
            actions = new object[] { new { type = "comment", body = "پیدا شد" } },
        });
        await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @rule", new { rule });
        await app.Schedule();
        await app.RunJobs();
        Assert.Empty(await app.Runs(rule));
    }

    /// <summary>
    /// ViewSensitive on the form does not reach a record whose own permissions withhold it: a run of an identity with
    /// ViewSensitive on the form reads that record's sensitive fields as unknown and its grids without their sensitive
    /// columns (RuleContext, by the record's permissions), and the schedule's selection must read them so too — or the run
    /// a record gets (skipped for the condition) tells its masked value. A field sensitive only in the version of older
    /// records is so on those records only.
    /// </summary>
    [DbFact]
    public async Task AScheduleReadsSensitiveFieldsAsTheRecordsOwnPermissionsAllow()
    {
        var w = await World();
        var username = "a_off_" + Guid.NewGuid().ToString("N")[..6];
        var officerId = await app.CreateUser(username, displayName: "کارشناس داده‌های حساس");
        string Schema(bool salarySensitive) => $$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"currency","key":"salary","label":"حقوق","sensitive":{{(salarySensitive ? "true" : "false")}}},
              {"type":"grid","key":"items","label":"اقلام","components":[
                {"type":"text","key":"title","label":"شرح"},
                {"type":"number","key":"price","label":"بها","sensitive":true}]}
            ]}
            """;
        // version 1 makes the salary sensitive; «ب» (version 1) and «د» (version 2) have permissions of their own that let
        // the officer read them but withhold ViewSensitive, which the form gives the officer
        var form = await FormsKit.Form(w.Admin, w.Workspace, "schvs_" + Guid.NewGuid().ToString("N")[..6], Schema(salarySensitive: true));
        await app.Grant(await FormsKit.SecurableOf(w.Admin, form), officerId, BuiltinLevels.FullControl.Id);
        var items = new[] { new { title = "میز", price = 123456789 } };
        var a = await AutomationWorld.Record(w.Clerk, form, new { customer = "الف", salary = 100_000_000, items });
        var b = await AutomationWorld.Record(w.Clerk, form, new { customer = "ب", salary = 900_000_000, items });
        var detail = await w.Admin.GetJson($"/api/forms/{form}");
        await w.Admin.PutJson($"/api/forms/{form}", new { schema = JsonNode.Parse(Schema(salarySensitive: false)), rev = detail["draftRev"]!.GetValue<int>() });
        await w.Admin.PostJson($"/api/forms/{form}/publish", new { });
        var c = await AutomationWorld.Record(w.Clerk, form, new { customer = "ج", salary = 700_000_000, items });
        var d = await AutomationWorld.Record(w.Clerk, form, new { customer = "د", salary = 800_000_000, items });
        foreach (var record in new[] { b, d })
        {
            var sid = (await w.Admin.PostJson($"/api/forms/{form}/records/{record}/securable", new { }))["securableId"]!.GetValue<string>();
            await w.Admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = false });
            await FormsKit.Grant(w.Admin, Guid.Parse(sid), officerId, BuiltinLevels.ReadLevel.Id);
        }
        await app.Automate();
        var officer = await app.Login(username);
        var names = new Dictionary<Guid, string> { [a] = "الف", [b] = "ب", [c] = "ج", [d] = "د" };
        // as the record pages show them to the officer
        Assert.StartsWith("••••", Str((await officer.GetJson($"/api/forms/{form}/records/{b}"))["record"]!["data"]!["salary"]));
        Assert.Equal(800_000_000, (await officer.GetJson($"/api/forms/{form}/records/{d}"))["record"]!["data"]!["salary"]!.GetValue<long>());
        Assert.Equal("••••6789", Str((await officer.GetJson($"/api/forms/{form}/records/{d}"))["record"]!["data"]!["items"]![0]!["price"]));
        Assert.Equal(123456789, (await officer.GetJson($"/api/forms/{form}/records/{c}"))["record"]!["data"]!["items"]![0]!["price"]!.GetValue<long>());

        var problems = new List<string>();
        var i = 0;
        async Task<List<AutomationTestApp.RunView>> Scheduled(string condition)
        {
            var rule = await Create(officer, new
            {
                workspaceId = w.Workspace, formId = form, name = $"حساس {++i}",
                trigger = new { type = "schedule", schedule = new { frequency = "daily", time = "08:30" } },
                condition = J(condition),
                actions = new object[] { new { type = "notify", special = new[] { "owner" }, title = "سررسید {{$number}}" } },
            });
            await app.Database.Db.Exec("update auto.rules set next_run_at = now() - interval '1 minute' where id = @rule", new { rule });
            await app.Schedule();
            await app.RunJobs();
            return await app.Runs(rule);
        }
        foreach (var (condition, expected) in new (string, string[])[]
        {
            ("""{"field":"salary","op":"gt","value":500000000}""", ["ج", "د"]),
            ("""{"not":{"field":"salary","op":"gt","value":500000000}}""", ["الف", "ب"]),
            ("""{"field":"salary","op":"ne","value":900000000}""", ["الف", "ج", "د"]),
        })
        {
            var runs = (await Scheduled(condition)).Select(r => $"{names[r.RecordId]}:{r.Status}{(r.SkipCode is null ? "" : "/" + r.SkipCode)}")
                .Order(StringComparer.Ordinal).ToList();
            var want = expected.Select(n => n + ":ok").ToList();
            if (!runs.SequenceEqual(want)) problems.Add($"{condition}: runs [{string.Join(", ", runs)}], expected [{string.Join(", ", want)}]");
        }
        // a row guessed whole selects only the records whose price the officer may read
        const string guess = """{"field":"items","op":"contains","value":"{\"price\": 123456789, \"title\": \"میز\"}"}""";
        var selected = (await Scheduled(guess)).Select(r => names[r.RecordId]).Order(StringComparer.Ordinal).ToList();
        if (!selected.SequenceEqual(["الف", "ج"])) problems.Add($"{guess}: runs on [{string.Join(", ", selected)}], expected on [الف, ج]");
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    // ------------------------------------------------------------------------------------------ builder metadata

    /// <summary>Rules are managed with ManageLists on the workspace OR the form; /meta gave the allowed webhook hosts only
    /// to workspace-level managers, so a form designer's builder said no host was allowed although the server accepted
    /// their webhook.</summary>
    [DbFact]
    public async Task FormDesignersSeeTheAllowedWebhookHosts()
    {
        var w = await World();
        await app.AllowHosts("hooks.bank.local");
        var form = await w.Loan();
        var name = "a_fd_" + Guid.NewGuid().ToString("N")[..6];
        var id = await app.CreateUser(name, displayName: "طراح فرم");
        await app.Grant(await FormsKit.SecurableOf(w.Admin, form), id, BuiltinLevels.Design.Id);
        var designer = await app.Login(name);
        var meta = await designer.GetJson($"/api/automation/meta?workspaceId={w.Workspace}");
        var saved = await Rules.TryCreate(designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "وب‌هوک فرم",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "webhook", url = "https://hooks.bank.local/form" } },
        });
        Assert.True(saved.IsSuccessStatusCode, await saved.Text());
        Assert.True(meta["allowedHosts"]!.AsArray().Count > 0, $"meta for a form designer: {meta.ToJsonString()}");
        // the builder of a rule of that form asks with its form
        var ofForm = await designer.GetJson($"/api/automation/meta?workspaceId={w.Workspace}&formId={form}");
        Assert.Equal("hooks.bank.local", Str(Assert.Single(ofForm["allowedHosts"]!.AsArray())));
        // people who manage no rules there do not get the list
        Assert.Empty((await w.Clerk.GetJson($"/api/automation/meta?workspaceId={w.Workspace}&formId={form}"))["allowedHosts"]!.AsArray());
        Assert.Empty((await w.Outsider.GetJson($"/api/automation/meta?workspaceId={w.Workspace}"))["allowedHosts"]!.AsArray());
        var otherForm = await w.Loan();
        Assert.Empty((await designer.GetJson($"/api/automation/meta?workspaceId={w.Workspace}&formId={otherForm}"))["allowedHosts"]!.AsArray());
    }

    // ------------------------------------------------------------------------------------------ webhook failures

    /// <summary>A webhook that cannot reach its host failed with the platform's English exception text (proxy address
    /// included), and the record page gave it to every reader of the record. The error is a fixed Persian text now, and
    /// readers who may not read the rule's run log get only the outcome.</summary>
    [DbFact]
    public async Task AWebhookTransportErrorIsPersianAndItsDetailsStayWithTheRulesReaders()
    {
        var w = await World();
        await app.AllowHosts("hooks.bank.local");
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "ارسال به سامانهٔ بیرونی",
            trigger = new { type = "record.created" },
            actions = new object[] { new { type = "webhook", url = "https://hooks.bank.local/loans" } },
        });
        // a person who may only submit (and read their own records), not read the run log
        var name = "a_sub_" + Guid.NewGuid().ToString("N")[..6];
        var id = await app.CreateUser(name, displayName: "ثبت‌کننده");
        await app.Grant(w.WorkspaceSecurable, id, BuiltinLevels.Submit.Id);
        var submitter = await app.Login(name);
        app.Webhooks.Fail = new HttpRequestException(HttpRequestError.ProxyTunnelError,
            "The proxy tunnel request to proxy 'http://127.0.0.1:35319/' failed with status code '502'.");
        try
        {
            var rec = await AutomationWorld.Record(submitter, form, new { customer = "شرکت دلتا", amount = 1000 });
            await app.Automate();
            var run = Assert.Single(await app.Runs(rule));
            Assert.Equal("failed", run.Status);
            Assert.Equal("«hooks.bank.local»: ارتباط از راه پراکسی با سرویس مقصد برقرار نشد.", run.Error);
            Assert.DoesNotContain("proxy", run.Actions.ToJsonString(), StringComparison.OrdinalIgnoreCase);

            // the rule's managers see the details on the record page
            var forDesigner = Assert.Single((await w.Designer.GetJson($"/api/automation/records/{rec}/runs")).AsArray())!;
            Assert.Equal(run.Error, Str(forDesigner["error"]));
            Assert.Contains("hooks.bank.local", forDesigner["actions"]!.ToJsonString());
            // the submitter reads their record and that the rule failed, nothing of its insides
            var forSubmitter = Assert.Single((await submitter.GetJson($"/api/automation/records/{rec}/runs")).AsArray())!;
            Assert.Equal("failed", Str(forSubmitter["status"]));
            Assert.Equal(Raval.Modules.Automation.Services.RunLog.FailedForReaders, Str(forSubmitter["error"]));
            Assert.DoesNotContain("hooks.bank.local", forSubmitter.ToJsonString());
            Assert.Null(forSubmitter["ruleSecurableId"]);
            Assert.Equal("failed", Str(Assert.Single(forSubmitter["actions"]!.AsArray())!["status"]));

            // an answer that is not a success: its status in Persian digits
            app.Webhooks.Fail = null;
            app.Webhooks.Status = System.Net.HttpStatusCode.BadGateway;
            var second = await AutomationWorld.Record(submitter, form, new { customer = "شرکت اپسیلون", amount = 2000 });
            await app.Automate();
            Assert.Equal("«hooks.bank.local»: سرویس مقصد پاسخ ۵۰۲ داد.", (await app.Runs(rule)).Single(r => r.RecordId == second).Error);
        }
        finally
        {
            app.Webhooks.Fail = null;
            app.Webhooks.Status = System.Net.HttpStatusCode.OK;
        }
    }

    // ------------------------------------------------------------------------------------------ texts people read

    /// <summary>Date fields came out in Latin digits in Persian texts (beside ۷۵۰٬۰۰۰٬۰۰۰ and {{$today}}), and masked values
    /// and record numbers were laid out backwards after Persian words («5678••••», «00001-1405»). Dates are in Persian digits
    /// everywhere now; in notifications and comments masked values and the record number are isolated left-to-right
    /// (values written into the record stay plain).</summary>
    [DbFact]
    public async Task TemplatesShowDatesInPersianDigitsAndIsolateCodesInTexts()
    {
        var w = await World();
        var form = await w.Loan();
        var rule = await Create(w.Designer, new
        {
            workspaceId = w.Workspace, formId = form, name = "متن‌ها",
            trigger = new { type = "record.created" },
            actions = new object[]
            {
                new { type = "setField", field = "note", mode = "template", template = "مبلغ {{amount}} — تاریخ {{due}} — کد {{nationalCode}}" },
                new { type = "comment", body = "رکورد {{$number}}: تاریخ {{due}}، کد {{nationalCode}}" },
                new { type = "notify", users = new[] { new { type = "user", id = w.ManagerId } }, title = "سررسید {{due}}", body = "کد: {{nationalCode}}" },
            },
        });
        var rec = await AutomationWorld.Record(w.Clerk, form, new { customer = "ن", amount = 750_000_000, due = "2026-12-01", nationalCode = "0499370899" });
        await app.Automate();
        Assert.Equal("ok", Assert.Single(await app.Runs(rule)).Status);
        var number = await app.Database.Db.Scalar<string>("select number from forms.records where id = @rec", new { rec });
        var date = Raval.Core.Persian.PersianText.ToPersianDigits(Raval.Core.Persian.Jalali.Format(Raval.Core.Persian.Jalali.FromTehran(new DateTime(2026, 12, 1))));
        Assert.Equal("۱۴۰۵/۰۹/۱۰", date);
        var amount = Raval.Core.Persian.PersianText.FormatNumber(750_000_000m);

        Assert.Equal($"مبلغ {amount} — تاریخ {date} — کد ••••0899", Str((await app.Record(rec))["note"]));
        Assert.Equal($"رکورد \u2066{number}\u2069: تاریخ {date}، کد \u2066••••0899\u2069",
            await app.Database.Db.Scalar<string>("select body from forms.record_comments where record_id = @rec", new { rec }));
        var n = Assert.Single(await app.Notifications(w.ManagerId, form));
        Assert.Equal($"سررسید {date}", n.Title);
        Assert.Equal("کد: \u2066••••0899\u2069", n.Body);
    }
}
