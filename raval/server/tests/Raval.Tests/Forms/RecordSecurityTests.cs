using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>Row-level security, item-level settings and unique permissions, masking and field access of records.</summary>
public class RecordSecurityTests(TestApp app) : IClassFixture<TestApp>
{
    private const string BranchFilter = """{"field":"branch","op":"eq","ref":"user.attributes.branch"}""";

    private sealed record Setup(HttpClient Admin, HttpClient U1, HttpClient U2, HttpClient Outsider, Guid U1Id, Guid U2Id, Guid FormId, Guid FormSecurable, string R1, string R2, string R3);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        await app.CreateUser("sec_admin", admin: true);
        var u1Id = await app.CreateUser("sec_u1", displayName: "کاربر شعبهٔ الف");
        var u2Id = await app.CreateUser("sec_u2", displayName: "کاربر شعبهٔ ب");
        await app.CreateUser("sec_out");
        await FormsKit.SetAttributes(app, u1Id, """{"branch":"A"}""");
        await FormsKit.SetAttributes(app, u2Id, """{"branch":"B"}""");
        var admin = await app.Login("sec_admin");
        var ws = await FormsKit.Workspace(admin, "secure");
        var formId = await FormsKit.Form(admin, ws, "accounts", $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
              {"type":"textarea","key":"note","label":"یادداشت داخلی","access":{"hiddenFor":[{"type":"user","id":"{{{u1Id}}}","name":"u1"}]}},
              {"type":"text","key":"rating","label":"رتبه","access":{"readOnlyFor":[{"type":"user","id":"{{{u1Id}}}","name":"u1"}]}},
              {"type":"file","key":"doc","label":"مدرک"}
            ]}
            """);
        var formSecurable = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, formSecurable, u1Id, BuiltinLevels.ContributeLevel.Id, BranchFilter);
        await FormsKit.Grant(admin, formSecurable, u2Id, BuiltinLevels.ContributeLevel.Id, BranchFilter);
        var r1 = (await FormsKit.Create(admin, formId, new { customer = "شرکت الف", branch = "A", nationalCode = "0499370899", note = "محرمانه", rating = "A+" }))["id"]!.GetValue<string>();
        var r2 = (await FormsKit.Create(admin, formId, new { customer = "شرکت ب", branch = "B", nationalCode = "0012345679" }))["id"]!.GetValue<string>();
        var r3 = (await FormsKit.Create(admin, formId, new { customer = "شرکت ج", branch = "A" }))["id"]!.GetValue<string>();
        var setup = new Setup(admin, await app.Login("sec_u1"), await app.Login("sec_u2"), await app.Login("sec_out"), u1Id, u2Id, formId, formSecurable, r1, r2, r3);
        Setups[app] = setup;
        return setup;
    }

    private static long Total(JsonNode list) => list["total"]!.GetValue<long>();

    [DbFact]
    public async Task RowFiltersTrimListsCountsSearchAndRecords()
    {
        var s = await Init();
        Assert.Equal(3, Total(await FormsKit.List(s.Admin, s.FormId)));
        Assert.Equal(2, Total(await FormsKit.List(s.U1, s.FormId)));
        Assert.Equal(1, Total(await FormsKit.List(s.U2, s.FormId)));
        Assert.Equal(0, Total(await FormsKit.List(s.U1, s.FormId, new { q = "شرکت ب" })));     // search is trimmed too
        Assert.Equal(404, await s.U1.GetAsync($"/api/forms/{s.FormId}/records/{s.R2}").Status());
        Assert.Equal(404, await s.U1.PutAsJsonAsync($"/api/forms/{s.FormId}/records/{s.R2}", new { data = new { customer = "x" } }).Status());
        Assert.Equal(404, await s.U1.DeleteAsync($"/api/forms/{s.FormId}/records/{s.R2}").Status());
        Assert.Equal(404, await s.Outsider.GetAsync($"/api/forms/{s.FormId}").Status());
        Assert.Equal(404, await s.Outsider.PostAsJsonAsync($"/api/forms/{s.FormId}/records/query", new { }).Status());
        // group counts are trimmed as well
        var groups = (await FormsKit.List(s.U1, s.FormId, new { groupBy = "branch" }))["groups"]!.AsArray();
        Assert.Single(groups);
        // the row filter also decides edits
        var view = await s.U1.GetJson($"/api/forms/{s.FormId}/records/{s.R3}");
        Assert.True(view["permissions"]!["edit"]!.GetValue<bool>());
        Assert.False(view["permissions"]!["managePermissions"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task SensitiveFieldsAreMaskedEverywhere()
    {
        var s = await Init();
        var mine = await s.U1.GetJson($"/api/forms/{s.FormId}/records/{s.R1}");
        Assert.Equal("••••0899", mine["record"]!["data"]!["nationalCode"]!.GetValue<string>());
        Assert.Contains("nationalCode", mine["masked"]!.AsArray().Select(x => x!.GetValue<string>()));
        var full = await s.Admin.GetJson($"/api/forms/{s.FormId}/records/{s.R1}");
        Assert.Equal("0499370899", full["record"]!["data"]!["nationalCode"]!.GetValue<string>());
        var list = await FormsKit.List(s.U1, s.FormId);
        Assert.All(list["items"]!.AsArray().Where(i => i!["data"]!["nationalCode"] is not null), i => Assert.StartsWith("••••", i!["data"]!["nationalCode"]!.GetValue<string>()));

        // no probing by filter or sort on a sensitive field
        var probe = JsonNode.Parse("""{"field":"nationalCode","op":"eq","value":"0499370899"}""");
        Assert.Equal(0, Total(await FormsKit.List(s.U1, s.FormId, new { filter = probe })));
        Assert.Equal(1, Total(await FormsKit.List(s.Admin, s.FormId, new { filter = probe })));

        // the masked value sent back means "unchanged"; a new value is taken
        var version = mine["record"]!["version"]!.GetValue<int>();
        await s.U1.PutJson($"/api/forms/{s.FormId}/records/{s.R1}", new { data = new { customer = "شرکت الف (ویرایش)", nationalCode = "••••0899", branch = "A" }, version });
        Assert.Equal("0499370899", (await s.Admin.GetJson($"/api/forms/{s.FormId}/records/{s.R1}"))["record"]!["data"]!["nationalCode"]!.GetValue<string>());

        // history and export are masked as well
        var history = (await s.U1.GetJson($"/api/forms/{s.FormId}/records/{s.R1}/history")).AsArray();
        var created = history.Last()!["changes"]!["nationalCode"]!;
        Assert.Equal("••••0899", created["to"]!.GetValue<string>());
        Assert.True(created["masked"]!.GetValue<bool>());
        var xlsx = await s.U1.GetAsync($"/api/forms/{s.FormId}/export");
        using var wb = new XLWorkbook(new MemoryStream(await xlsx.Content.ReadAsByteArrayAsync()));
        var text = string.Join("|", wb.Worksheets.First().CellsUsed().Select(c => c.GetString()));
        Assert.DoesNotContain("0499370899", text);
        Assert.Contains("••••0899", text);
    }

    [DbFact]
    public async Task FieldAccessByPrincipal()
    {
        var s = await Init();
        var view = await s.U1.GetJson($"/api/forms/{s.FormId}/records/{s.R1}");
        Assert.Null(view["record"]!["data"]!["note"]);                                     // hidden for u1
        Assert.Equal("hidden", view["fieldAccess"]!["note"]!.GetValue<string>());
        Assert.Equal("readonly", view["fieldAccess"]!["rating"]!.GetValue<string>());
        await s.U1.PutJson($"/api/forms/{s.FormId}/records/{s.R1}", new { data = new { note = "تغییر", rating = "C" }, version = view["record"]!["version"]!.GetValue<int>() });
        var full = (await s.Admin.GetJson($"/api/forms/{s.FormId}/records/{s.R1}"))["record"]!["data"]!;
        Assert.Equal("محرمانه", full["note"]!.GetValue<string>());
        Assert.Equal("A+", full["rating"]!.GetValue<string>());
        var schema = await s.U1.GetJson($"/api/forms/{s.FormId}/schema");
        Assert.Equal("hidden", schema["fieldAccess"]!["note"]!.GetValue<string>());
    }

    [DbFact]
    public async Task HiddenFieldsAndLookupLabelsAreTrimmed()
    {
        var s = await Init();
        // a field hidden for u1 can be neither filtered, sorted, grouped nor suggested by u1
        var probe = JsonNode.Parse("""{"field":"note","op":"eq","value":"محرمانه"}""");
        Assert.Equal(0, Total(await FormsKit.List(s.U1, s.FormId, new { filter = probe })));
        Assert.Equal(1, Total(await FormsKit.List(s.Admin, s.FormId, new { filter = probe })));
        Assert.Null((await FormsKit.List(s.U1, s.FormId, new { groupBy = "note" }))["groups"]);
        Assert.Empty((await s.U1.GetJson($"/api/forms/{s.FormId}/suggest?field=note")).AsArray());
        // nor found through full-text search, which would reveal it
        Assert.Equal(0, Total(await FormsKit.List(s.U1, s.FormId, new { q = "محرمانه" })));

        // options of a lookup, and labels of given values, come only from records the person may read
        var wsId = Guid.Parse((await s.Admin.GetJson($"/api/forms/{s.FormId}"))["form"]!["workspaceId"]!.GetValue<string>());
        var refs = await FormsKit.Form(s.Admin, wsId, "account-refs", """
            {"components":[{"type":"lookup","key":"account","label":"حساب","optionsSource":{"formKey":"accounts","valueField":"customer","labelField":"customer"}}]}
            """);
        await FormsKit.Grant(s.Admin, await FormsKit.SecurableOf(s.Admin, refs), s.U2Id, BuiltinLevels.ReadLevel.Id);
        var options = (await s.U2.GetJson($"/api/forms/{refs}/options/account")).AsArray().Select(o => o!["label"]!.GetValue<string>()).ToList();
        Assert.Equal(["شرکت ب"], options);
        Assert.Empty((await s.U2.GetJson($"/api/forms/{refs}/options/account?values=" + Uri.EscapeDataString("شرکت ج"))).AsArray());
        Assert.Single((await s.U2.GetJson($"/api/forms/{refs}/options/account?values=" + Uri.EscapeDataString("شرکت ب"))).AsArray());
    }

    [DbFact]
    public async Task UniqueItemPermissions()
    {
        var s = await Init();
        Assert.Equal(404, await s.U1.GetAsync($"/api/forms/{s.FormId}/records/{s.R2}").Status());
        Assert.Equal(403, await s.U1.PostAsJsonAsync($"/api/forms/{s.FormId}/records/{s.R3}/securable", new { }).Status());
        var sid = (await s.Admin.PostJson($"/api/forms/{s.FormId}/records/{s.R2}/securable", new { }))["securableId"]!.GetValue<string>();
        // still inheriting: nothing changes
        Assert.Equal(1, Total(await FormsKit.List(s.U2, s.FormId)));
        await FormsKit.Grant(s.Admin, Guid.Parse(sid), s.U1Id, BuiltinLevels.ReadLevel.Id);   // breaks inheritance (copy) and adds u1
        Assert.Equal(3, Total(await FormsKit.List(s.U1, s.FormId)));
        Assert.Equal("شرکت ب", (await s.U1.GetJson($"/api/forms/{s.FormId}/records/{s.R2}"))["record"]!["data"]!["customer"]!.GetValue<string>());
        Assert.Equal(1, Total(await FormsKit.List(s.U2, s.FormId)));                           // the copied row filter still applies to u2
        var item = await s.U1.GetJson($"/api/forms/{s.FormId}/records/{s.R2}");
        Assert.True(item["record"]!["uniquePermissions"]!.GetValue<bool>());
        Assert.False(item["permissions"]!["edit"]!.GetValue<bool>());                          // read level only
        await s.Admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "restore" });
        Assert.Equal(2, Total(await FormsKit.List(s.U1, s.FormId)));
        Assert.Equal(404, await s.U1.GetAsync($"/api/forms/{s.FormId}/records/{s.R2}").Status());
    }

    [DbFact]
    public async Task FilesFollowTheirRecords()
    {
        var s = await Init();
        var blob = await FormsKit.Upload(s.U1, "contract.pdf", Encoding.UTF8.GetBytes("%PDF-1.4 test"), "application/pdf");
        var view = await s.U1.GetJson($"/api/forms/{s.FormId}/records/{s.R3}");
        await s.U1.PutJson($"/api/forms/{s.FormId}/records/{s.R3}", new { data = new { doc = new { id = blob } }, version = view["record"]!["version"]!.GetValue<int>() });
        var saved = (await s.Admin.GetJson($"/api/forms/{s.FormId}/records/{s.R3}"))["record"]!["data"]!["doc"]!;
        Assert.Equal("contract.pdf", saved["name"]!.GetValue<string>());                       // name and size from the store, not the client
        Assert.True((await s.Admin.GetAsync($"/api/files/{blob}")).IsSuccessStatusCode);
        Assert.True((await s.U1.GetAsync($"/api/files/{blob}")).IsSuccessStatusCode);
        Assert.Equal(403, await s.U2.GetAsync($"/api/files/{blob}").Status());                 // u2 cannot read the record
        Assert.Equal(403, await s.Outsider.GetAsync($"/api/files/{blob}").Status());

        // nobody attaches a file someone else uploaded
        var r = await s.U2.PostAsJsonAsync($"/api/forms/{s.FormId}/records", new { data = new { customer = "ب", branch = "B", doc = new { id = blob } } });
        Assert.Equal(422, (int)r.StatusCode);
        Assert.Contains("بارگذاری نکرده‌اید", await r.Content.ReadAsStringAsync());
    }

    [DbFact]
    public async Task ItemLevelOwnItems()
    {
        var s = await Init();
        var ws = await FormsKit.Workspace(s.Admin, "own");
        var formId = await FormsKit.Form(s.Admin, ws, "own-requests", """
            {"components":[{"type":"text","key":"subject","label":"موضوع","required":true}],
             "settings":{"itemLevel":{"read":"own","edit":"own"}}}
            """);
        var sec = await FormsKit.SecurableOf(s.Admin, formId);
        await FormsKit.Grant(s.Admin, sec, s.U1Id, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(s.Admin, sec, s.U2Id, BuiltinLevels.ContributeLevel.Id);
        var a = (await FormsKit.Create(s.U1, formId, new { subject = "درخواست ۱" }))["id"]!.GetValue<string>();
        var b = (await FormsKit.Create(s.U2, formId, new { subject = "درخواست ۲" }))["id"]!.GetValue<string>();
        await FormsKit.Create(s.Admin, formId, new { subject = "درخواست مدیر" });
        Assert.Equal(1, Total(await FormsKit.List(s.U1, formId)));
        Assert.Equal(1, Total(await FormsKit.List(s.U2, formId)));
        Assert.Equal(3, Total(await FormsKit.List(s.Admin, formId)));                          // designers read all items
        Assert.Equal(404, await s.U1.GetAsync($"/api/forms/{formId}/records/{b}").Status());
        Assert.True((await s.U1.GetJson($"/api/forms/{formId}/records/{a}"))["permissions"]!["edit"]!.GetValue<bool>());

        // closing the list for edits (itemLevel edit = none) stops creating for non-designers
        var detail = await s.Admin.GetJson($"/api/forms/{formId}");
        var schema = JsonNode.Parse("""{"components":[{"type":"text","key":"subject","label":"موضوع"}],"settings":{"itemLevel":{"read":"all","edit":"none"}}}""");
        await s.Admin.PutJson($"/api/forms/{formId}", new { schema, rev = detail["draftRev"]!.GetValue<int>() });
        await s.Admin.PostJson($"/api/forms/{formId}/publish", new { });
        Assert.Equal(403, await s.U1.PostAsJsonAsync($"/api/forms/{formId}/records", new { data = new { subject = "x" } }).Status());
        Assert.Equal(3, Total(await FormsKit.List(s.U1, formId)));                             // read all now
        Assert.False((await s.U1.GetJson($"/api/forms/{formId}/records/{a}"))["permissions"]!["edit"]!.GetValue<bool>());
    }

    /// <summary>
    /// A case form (itemLevel.edit «none»: its records come only through its process) is no «ثبت» for its starters, who hold
    /// AddItems alone: the forms tab offers none (canSubmit, as its fill page decides) and the header search opens their own
    /// records, not a fill page that refuses them; its designers keep both.
    /// </summary>
    [DbFact]
    public async Task ACaseFormOffersItsStartersNoPageToSubmitOn()
    {
        var s = await Init();
        // the default workspace gives everyone the «submit» level (AddItems without ViewItems)
        var formId = await FormsKit.Form(s.Admin, Seeder.DefaultWorkspaceId, "sec_case", """
            {"components":[{"type":"text","key":"subject","label":"موضوع"}],"settings":{"itemLevel":{"read":"own","edit":"none"}}}
            """, kind: "form");
        var open = await FormsKit.Form(s.Admin, Seeder.DefaultWorkspaceId, "sec_open", """
            {"components":[{"type":"text","key":"subject","label":"موضوع"}],"settings":{"itemLevel":{"read":"own","edit":"own"}}}
            """, kind: "form");
        var tab = $"/api/forms?workspaceId={Seeder.DefaultWorkspaceId}";
        bool CanSubmit(JsonNode list, Guid id) => list.AsArray().Single(f => f!["id"]!.GetValue<Guid>() == id)!["canSubmit"]!.GetValue<bool>();
        string Link(JsonNode found, string key) => found["groups"]!.AsArray().Single(g => g!["kind"]!.GetValue<string>() == "forms")!["items"]!.AsArray()
            .Single(f => f!["key"]!.GetValue<string>() == key)!["link"]!.GetValue<string>();
        Assert.False((await s.Outsider.GetJson("/api/forms/by-key/sec_case"))["canSubmit"]!.GetValue<bool>());
        Assert.False(CanSubmit(await s.Outsider.GetJson(tab), formId));
        Assert.True(CanSubmit(await s.Admin.GetJson(tab), formId));
        Assert.Equal($"/forms/{formId}/records", Link(await s.Outsider.GetJson("/api/search?q=sec_case"), "sec_case"));
        // a form whose records are added on its page stays one
        Assert.True(CanSubmit(await s.Outsider.GetJson(tab), open));
        Assert.Equal("/forms/sec_open/new", Link(await s.Outsider.GetJson("/api/search?q=sec_open"), "sec_open"));
    }

    [DbFact]
    public async Task SubmittersSeeTheirOwnItems()
    {
        var s = await Init();
        // the default workspace gives everyone the "submit" level (AddItems without ViewItems)
        var formId = await FormsKit.Form(s.Admin, Seeder.DefaultWorkspaceId, "suggestions", """
            {"components":[{"type":"text","key":"idea","label":"پیشنهاد","required":true}],"settings":{"allowDraft":true}}
            """);
        await FormsKit.Create(s.Admin, formId, new { idea = "پیشنهاد مدیر" });
        var byKey = await s.Outsider.GetJson("/api/forms/by-key/suggestions");
        Assert.True(byKey["canSubmit"]!.GetValue<bool>());
        var mine = (await FormsKit.Create(s.Outsider, formId, new { idea = "پیشنهاد من" }))["id"]!.GetValue<string>();
        var draft = (await FormsKit.Create(s.Outsider, formId, new { idea = "پیش‌نویس" }, "draft"))["id"]!.GetValue<string>();
        Assert.Equal(2, Total(await FormsKit.List(s.Outsider, formId)));                       // own records only
        var own = await s.Outsider.GetJson($"/api/forms/{formId}/records/{mine}");
        Assert.False(own["permissions"]!["edit"]!.GetValue<bool>());                           // submitted: no edit without EditItems
        Assert.True(own["permissions"]!["comment"]!.GetValue<bool>());
        Assert.True((await s.Outsider.GetJson($"/api/forms/{formId}/records/{draft}"))["permissions"]!["edit"]!.GetValue<bool>());
        await s.Outsider.PutJson($"/api/forms/{formId}/records/{draft}", new { data = new { idea = "نهایی" }, status = "submitted" });
        Assert.Equal(403, await s.Outsider.PutAsJsonAsync($"/api/forms/{formId}/records/{mine}", new { data = new { idea = "تغییر" } }).Status());
        var forms = (await s.Outsider.GetJson("/api/forms/mine"))["forms"]!.AsArray();
        Assert.Contains(forms, f => f!["key"]!.GetValue<string>() == "suggestions");
        Assert.Equal(3, Total(await FormsKit.List(s.Admin, formId)));
    }
}
