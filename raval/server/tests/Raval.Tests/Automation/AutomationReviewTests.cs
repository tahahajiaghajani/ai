using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Forms;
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
}
