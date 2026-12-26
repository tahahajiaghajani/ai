using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

public partial class FormsApiTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly int Year = Jalali.Parts(DateTime.UtcNow).Year;

    private const string LoanSchema = """
        {"components":[
          {"type":"section","key":"applicant","label":"متقاضی","components":[
            {"type":"text","key":"fullName","label":"نام و نام خانوادگی","required":true},
            {"type":"nationalCode","key":"nationalCode","label":"کد ملی","required":true,"unique":true}
          ]},
          {"type":"currency","key":"amount","label":"مبلغ وام","required":true,"validation":{"min":1000000}},
          {"type":"percent","key":"rate","label":"نرخ"},
          {"type":"calc","key":"fee","label":"کارمزد","calc":"round(amount * rate / 100)"},
          {"type":"select","key":"branch","label":"شعبه","options":[{"value":"thr","label":"تهران"},{"value":"shz","label":"شیراز"}],"indexed":true},
          {"type":"autonumber","key":"trackNo","label":"شمارهٔ پیگیری"}
         ],
         "settings":{"numbering":{"prefix":"LN-","yearly":true,"digits":4},"titleTemplate":"{{fullName}} — {{branch}}"}}
        """;

    private async Task<HttpClient> Admin()
    {
        try { await app.CreateUser("forms_admin", admin: true); } catch (Npgsql.PostgresException) { /* created by an earlier test */ }
        return await app.Login("forms_admin");
    }

    [DbFact]
    public async Task DesignPublishValidateNumberAndHistory()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "loans");
        var formId = await FormsKit.Form(admin, ws, "loan", LoanSchema);
        Assert.Single((await admin.GetJson($"/api/forms/{formId}/versions")).AsArray());

        // server validation: Persian messages per field
        var bad = await FormsKit.TryCreate(admin, formId, new { fullName = "", nationalCode = "123", amount = 10 });
        Assert.Equal(422, (int)bad.StatusCode);
        var errors = (await FormsKit.ErrorBody(bad))["errors"]!;
        Assert.Equal("«نام و نام خانوادگی» لازم است.", errors["fullName"]![0]!.GetValue<string>());
        Assert.Equal("کد ملی درست نیست.", errors["nationalCode"]![0]!.GetValue<string>());
        Assert.Equal("حداقل ۱٬۰۰۰٬۰۰۰ است.", errors["amount"]![0]!.GetValue<string>());

        // created: values normalised, calc recomputed (the client's fee ignored), autonumber = Jalali-year number
        var r1 = await FormsKit.Create(admin, formId, new { fullName = "علي رضایی", nationalCode = "۰۴۹۹۳۷۰۸۹۹", amount = "۵۰٬۰۰۰٬۰۰۰", rate = 2, fee = 1, branch = "thr", trackNo = "x" });
        Assert.Equal($"LN-{Year}-0001", r1["number"]!.GetValue<string>());
        var rid = r1["id"]!.GetValue<string>();
        var view = await admin.GetJson($"/api/forms/{formId}/records/{rid}");
        var data = view["record"]!["data"]!;
        Assert.Equal(1000000, data["fee"]!.GetValue<long>());
        Assert.Equal("0499370899", data["nationalCode"]!.GetValue<string>());
        Assert.Equal("علی رضایی", data["fullName"]!.GetValue<string>());
        Assert.Equal($"LN-{Year}-0001", data["trackNo"]!.GetValue<string>());
        Assert.Equal("علی رضایی — تهران", view["record"]!["title"]!.GetValue<string>());
        Assert.True(view["permissions"]!["edit"]!.GetValue<bool>());

        // unique
        var dup = await FormsKit.TryCreate(admin, formId, new { fullName = "دیگری", nationalCode = "0499370899", amount = 2000000 });
        Assert.Equal(422, (int)dup.StatusCode);
        Assert.Contains("تکراری", (await FormsKit.ErrorBody(dup))["errors"]!["nationalCode"]![0]!.GetValue<string>());
        var r2 = await FormsKit.Create(admin, formId, new { fullName = "مریم احمدی", nationalCode = "0012345679", amount = 3000000, branch = "shz" });
        Assert.Equal($"LN-{Year}-0002", r2["number"]!.GetValue<string>());

        // optimistic concurrency
        var put = await admin.PutJson($"/api/forms/{formId}/records/{rid}", new { data = new { amount = 60000000 }, version = 1 });
        Assert.Equal(2, put["version"]!.GetValue<int>());
        var stale = await admin.PutAsJsonAsync($"/api/forms/{formId}/records/{rid}", new { data = new { amount = 70000000 }, version = 1 });
        Assert.Equal(409, (int)stale.StatusCode);

        // per-field history (latest first)
        var history = (await admin.GetJson($"/api/forms/{formId}/records/{rid}/history")).AsArray();
        Assert.Equal(2, history.Count);
        Assert.Equal("update", history[0]!["action"]!.GetValue<string>());
        var amount = history[0]!["changes"]!["amount"]!;
        Assert.Equal(50000000, amount["from"]!.GetValue<long>());
        Assert.Equal(60000000, amount["to"]!.GetValue<long>());
        Assert.Equal("مبلغ وام", amount["label"]!.GetValue<string>());
        Assert.Equal(1200000, history[0]!["changes"]!["fee"]!["to"]!.GetValue<long>());
        Assert.Equal("create", history[1]!["action"]!.GetValue<string>());

        // comments
        await admin.PostJson($"/api/forms/{formId}/records/{rid}/comments", new { body = "لطفاً مدارک را پیوست کنید." });
        var comments = (await admin.GetJson($"/api/forms/{formId}/records/{rid}/comments")).AsArray();
        Assert.Single(comments);
        Assert.True(comments[0]!["mine"]!.GetValue<bool>());

        // search, filter, sort, group
        Assert.Equal(1, (await FormsKit.List(admin, formId, new { q = "مریم" }))["total"]!.GetValue<long>());
        Assert.Equal(1, (await FormsKit.List(admin, formId, new { q = $"LN-{Year}-0002" }))["total"]!.GetValue<long>());
        Assert.Equal(1, (await FormsKit.List(admin, formId, new { filter = JsonNode.Parse("""{"field":"amount","op":"gt","value":10000000}""") }))["total"]!.GetValue<long>());
        Assert.Equal(1, (await FormsKit.List(admin, formId, new { filter = JsonNode.Parse("""{"field":"branch","op":"eq","value":"shz"}""") }))["total"]!.GetValue<long>());
        var sorted = await FormsKit.List(admin, formId, new { sort = "amount:asc" });
        Assert.Equal($"LN-{Year}-0002", sorted["items"]![0]!["number"]!.GetValue<string>());
        var grouped = await FormsKit.List(admin, formId, new { groupBy = "branch" });
        Assert.Contains(grouped["groups"]!.AsArray(), g => g!["label"]!.GetValue<string>() == "شیراز" && g["count"]!.GetValue<long>() == 1);

        // delete → recycle bin → restore
        Assert.True((await admin.DeleteAsync($"/api/forms/{formId}/records/{rid}")).IsSuccessStatusCode);
        Assert.Equal(1, (await FormsKit.List(admin, formId))["total"]!.GetValue<long>());
        Assert.Equal(1, (await FormsKit.List(admin, formId, new { deleted = true }))["total"]!.GetValue<long>());
        await admin.PostJson($"/api/forms/{formId}/records/{rid}/restore", new { });
        Assert.Equal(2, (await FormsKit.List(admin, formId))["total"]!.GetValue<long>());

        // a new draft version does not change the published one until published; records keep their version
        var detail = await admin.GetJson($"/api/forms/{formId}");
        var schema = JsonNode.Parse(LoanSchema)!.AsObject();
        schema["components"]!.AsArray().Add(new JsonObject { ["type"] = "textarea", ["key"] = "note", ["label"] = "یادداشت" });
        await admin.PutJson($"/api/forms/{formId}", new { schema, rev = detail["draftRev"]!.GetValue<int>() });
        Assert.True((await admin.GetJson($"/api/forms/{formId}"))["draftChanged"]!.GetValue<bool>());
        Assert.Equal(2, (await admin.PostJson($"/api/forms/{formId}/publish", new { note = "یادداشت" }))["version"]!.GetValue<int>());
        Assert.Equal(1, (await admin.GetJson($"/api/forms/{formId}/records/{rid}"))["record"]!["formVersion"]!.GetValue<int>());
        Assert.Equal(1, (await admin.GetJson($"/api/forms/{formId}/schema?version=1"))["version"]!.GetValue<int>());

        // stale draft revision is refused
        var conflict = await admin.PutAsJsonAsync($"/api/forms/{formId}", new { schema, rev = 1 });
        Assert.Equal(409, (int)conflict.StatusCode);

        // publishing a broken draft fails with lint errors
        var broken = new JsonObject { ["components"] = new JsonArray(new JsonObject { ["type"] = "select", ["key"] = "s", ["label"] = "بدون گزینه" }) };
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = broken, rev });
        var publish = await admin.PostAsJsonAsync($"/api/forms/{formId}/publish", new { });
        Assert.Equal(422, (int)publish.StatusCode);
        Assert.Contains("گزینه", await publish.Content.ReadAsStringAsync());

        // audit trail
        await using var c = await app.Database.Db.OpenAsync();
        var actions = (await c.QueryAsync<string>("select action from core.audit_log where object_id in (@formId, @rid)", new { formId = formId.ToString(), rid })).ToList();
        Assert.Contains("form.published", actions);
        Assert.Contains("record.created", actions);
        Assert.Contains("record.updated", actions);
        Assert.Contains("record.deleted", actions);
    }

    [DbFact]
    public async Task DraftsThenSubmit()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "requests");
        var formId = await FormsKit.Form(admin, ws, "leave", """
            {"components":[
              {"type":"date","key":"from","label":"از تاریخ","required":true},
              {"type":"number","key":"days","label":"تعداد روز","required":true,"validation":{"min":1,"max":30}}
            ],"settings":{"numbering":{"prefix":"LV","yearly":false,"digits":3},"allowDraft":true}}
            """);
        var draft = await FormsKit.Create(admin, formId, new { days = 3 }, "draft");
        Assert.Null(draft["number"]);                                  // drafts are not numbered and not validated
        var id = draft["id"]!.GetValue<string>();
        var incomplete = await admin.PutAsJsonAsync($"/api/forms/{formId}/records/{id}", new { status = "submitted", version = 1 });
        Assert.Equal(422, (int)incomplete.StatusCode);
        var done = await admin.PutJson($"/api/forms/{formId}/records/{id}", new { data = new { from = "1405/09/12" }, status = "submitted", version = 1 });
        Assert.Equal("LV001", done["number"]!.GetValue<string>());
        var rec = await admin.GetJson($"/api/forms/{formId}/records/{id}");
        Assert.Equal("2026-12-03", rec["record"]!["data"]!["from"]!.GetValue<string>());
        Assert.Equal("submitted", rec["record"]!["status"]!.GetValue<string>());
        var back = await admin.PutAsJsonAsync($"/api/forms/{formId}/records/{id}", new { status = "draft" });
        Assert.Equal(400, (int)back.StatusCode);

        // «فرم‌های من»
        var mine = await admin.GetJson("/api/forms/mine");
        Assert.Contains(mine["forms"]!.AsArray(), f => f!["key"]!.GetValue<string>() == "leave");
        Assert.Contains(mine["recent"]!.AsArray(), r => r!["id"]!.GetValue<string>() == id);

        // the server-side check endpoint (no record created)
        var check = await admin.PostJson($"/api/forms/{formId}/validate", new { data = new { from = "2026-12-01", days = 40 } });
        Assert.False(check["valid"]!.GetValue<bool>());
        Assert.Equal("حداکثر ۳۰ است.", check["errors"]!["days"]![0]!.GetValue<string>());
        Assert.Equal(1, (await FormsKit.List(admin, formId))["total"]!.GetValue<long>());
    }

    [DbFact]
    public async Task ViewsAndExport()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "branches");
        var formId = await FormsKit.Form(admin, ws, "visits", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"currency","key":"amount","label":"مبلغ"},
              {"type":"select","key":"result","label":"نتیجه","options":[{"value":"ok","label":"موفق"},{"value":"no","label":"ناموفق"}]},
              {"type":"date","key":"day","label":"روز"},
              {"type":"grid","key":"items","label":"اقلام","components":[{"type":"text","key":"title","label":"شرح"},{"type":"number","key":"qty","label":"تعداد"}]}
            ]}
            """);
        for (var i = 1; i <= 5; i++)
            await FormsKit.Create(admin, formId, new { customer = "مشتری " + i, amount = i * 1000, result = i % 2 == 0 ? "ok" : "no", day = $"2026-11-0{i}", items = new[] { new { title = "قلم", qty = i } } });

        var viewId = (await admin.PostJson($"/api/forms/{formId}/views", new
        {
            name = "موفق‌ها",
            shared = true,
            isDefault = true,
            definition = new { columns = new[] { "$number", "customer", "amount" }, filter = JsonNode.Parse("""{"field":"result","op":"eq","value":"ok"}"""), sort = new[] { new { field = "amount", dir = "desc" } }, pageSize = 10 },
        }))["id"]!.GetValue<string>();
        var list = await FormsKit.List(admin, formId, new { viewId });
        Assert.Equal(2, list["total"]!.GetValue<long>());
        Assert.Equal(4000, list["items"]![0]!["data"]!["amount"]!.GetValue<long>());
        Assert.Equal("موفق‌ها", list["view"]!["name"]!.GetValue<string>());
        var views = (await admin.GetJson($"/api/forms/{formId}/views")).AsArray();
        Assert.True(views[0]!["isDefault"]!.GetValue<bool>());
        var badView = await admin.PostAsJsonAsync($"/api/forms/{formId}/views", new { name = "x", shared = false, definition = new { columns = new[] { "nope" } } });
        Assert.Equal(422, (int)badView.StatusCode);

        // Jalali dates typed in a filter match ISO-stored dates
        Assert.Equal(1, (await FormsKit.List(admin, formId, new { filter = JsonNode.Parse("""{"field":"day","op":"eq","value":"1405/08/12"}""") }))["total"]!.GetValue<long>());

        // Excel export of the view: RTL sheet, header labels, view filter and columns, grid sheet
        var xlsx = await admin.GetAsync($"/api/forms/{formId}/export?viewId={viewId}");
        Assert.True(xlsx.IsSuccessStatusCode);
        using (var wb = new XLWorkbook(new MemoryStream(await xlsx.Content.ReadAsByteArrayAsync())))
        {
            var sheet = wb.Worksheets.First();
            Assert.True(sheet.RightToLeft);
            Assert.Equal("شماره", sheet.Cell(1, 1).GetString());
            Assert.Equal("مشتری", sheet.Cell(1, 2).GetString());
            Assert.Equal(3, sheet.RangeUsed()!.RowCount());   // header + 2 rows
            Assert.Equal(4000, sheet.Cell(2, 3).GetDouble());
        }
        var all = await admin.GetAsync($"/api/forms/{formId}/export");
        using (var wb = new XLWorkbook(new MemoryStream(await all.Content.ReadAsByteArrayAsync())))
        {
            Assert.Equal(2, wb.Worksheets.Count);                // records + grid rows
            Assert.Equal(6, wb.Worksheets.First().RangeUsed()!.RowCount());
            Assert.Equal("اقلام", wb.Worksheets.Skip(1).First().Name);
        }
        var csv = await admin.GetAsync($"/api/forms/{formId}/export?format=csv&q=" + Uri.EscapeDataString("مشتری 3"));
        var text = Encoding.UTF8.GetString(await csv.Content.ReadAsByteArrayAsync());
        Assert.Contains("مشتری 3", text);
        // RFC 4180 line ends whichever system the server runs on
        Assert.EndsWith("\r\n", text);
        Assert.DoesNotMatch("(?<!\r)\n", text);
        Assert.DoesNotContain("مشتری 4", text);
        await using var c = await app.Database.Db.OpenAsync();
        Assert.Equal(3, await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = 'forms.exported' and object_id = @id", new { id = formId.ToString() }));
    }

    [DbFact]
    public async Task ImportWithMappingAndRowErrors()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "imports");
        var formId = await FormsKit.Form(admin, ws, "customers", """
            {"components":[
              {"type":"text","key":"name","label":"نام","required":true},
              {"type":"nationalCode","key":"code","label":"کد ملی","unique":true},
              {"type":"select","key":"city","label":"شهر","options":[{"value":"thr","label":"تهران"},{"value":"isf","label":"اصفهان"}]},
              {"type":"date","key":"since","label":"مشتری از"},
              {"type":"checkbox","key":"vip","label":"ویژه"}
            ]}
            """);
        var csv = "نام,کد ملی,شهر,مشتری از,ویژه,ستون اضافه\n" +
                  "علی,0499370899,تهران,1405/01/15,بله,x\n" +
                  "رضا,123,اصفهان,1405/02/01,خیر,y\n" +
                  "مینا,0012345679,اصفهان,,خیر,z\n" +
                  "نیما,0499370899,تهران,,,w\n";
        var blob = await FormsKit.Upload(admin, "customers.csv", Encoding.UTF8.GetBytes(csv), "text/csv");
        var preview = await admin.PostJson($"/api/forms/{formId}/import/preview", new { blobId = blob });
        Assert.Equal(4, preview["rowCount"]!.GetValue<int>());
        Assert.Equal("code", preview["mapping"]!["کد ملی"]!.GetValue<string>());
        Assert.Null(preview["mapping"]!["ستون اضافه"]);

        // dry run: per-row errors (row 3 bad national code, row 5 duplicate of row 2), nothing saved
        var dry = await admin.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = false });
        Assert.Equal(2, dry["valid"]!.GetValue<int>());
        Assert.False(dry["committed"]!.GetValue<bool>());
        var rows = dry["errors"]!.AsArray();
        Assert.Equal([3, 5], rows.Select(r => r!["row"]!.GetValue<int>()));
        Assert.Equal("کد ملی درست نیست.", rows[0]!["errors"]!["code"]!.GetValue<string>());
        Assert.Contains("تکراری", rows[1]!["errors"]!["code"]!.GetValue<string>());
        Assert.Equal(0, (await FormsKit.List(admin, formId))["total"]!.GetValue<long>());

        // commit without skipping invalid rows: refused; with skipInvalid: the valid rows
        Assert.False((await admin.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = true }))["committed"]!.GetValue<bool>());
        var done = await admin.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = true, skipInvalid = true });
        Assert.Equal(2, done["imported"]!.GetValue<int>());
        var list = await FormsKit.List(admin, formId, new { sort = "name:asc" });
        Assert.Equal(2, list["total"]!.GetValue<long>());
        var ali = list["items"]!.AsArray().First(i => i!["data"]!["name"]!.GetValue<string>() == "علی")!;
        Assert.Equal("thr", ali["data"]!["city"]!.GetValue<string>());
        Assert.Equal("2026-04-04", ali["data"]!["since"]!.GetValue<string>());
        Assert.True(ali["data"]!["vip"]!.GetValue<bool>());

        // explicit mapping (ignore the city column) and an xlsx template
        var mapped = await admin.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = false, mapping = new Dictionary<string, string?> { ["نام"] = "name" } });
        Assert.Equal(4, mapped["valid"]!.GetValue<int>());
        var template = await admin.GetAsync($"/api/forms/{formId}/import/template");
        using var wb = new XLWorkbook(new MemoryStream(await template.Content.ReadAsByteArrayAsync()));
        Assert.Equal("نام", wb.Worksheets.First().Cell(1, 1).GetString());

        // someone else's upload cannot be imported
        await app.CreateUser("imp_other");
        var other = await app.Login("imp_other");
        var foreign = await FormsKit.Upload(other, "x.csv", Encoding.UTF8.GetBytes("نام\nالف\n"), "text/csv");
        Assert.Equal(403, (int)(await admin.PostAsJsonAsync($"/api/forms/{formId}/import/preview", new { blobId = foreign })).StatusCode);
    }

    [DbFact]
    public async Task LookupsAndCascadingOptions()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "geo");
        var provinces = await FormsKit.Form(admin, ws, "provinces", """{"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"code","label":"کد"}]}""");
        var cities = await FormsKit.Form(admin, ws, "cities", """{"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"province","label":"کد استان"},{"type":"checkbox","key":"active","label":"فعال"}]}""");
        await FormsKit.Create(admin, provinces, new { name = "تهران", code = "THR" });
        await FormsKit.Create(admin, provinces, new { name = "فارس", code = "FRS" });
        await FormsKit.Create(admin, cities, new { name = "تهران", province = "THR", active = true });
        await FormsKit.Create(admin, cities, new { name = "ری", province = "THR", active = true });
        await FormsKit.Create(admin, cities, new { name = "شیراز", province = "FRS", active = true });
        await FormsKit.Create(admin, cities, new { name = "قدیمی", province = "FRS", active = false });
        var request = await FormsKit.Form(admin, ws, "transfer", """
            {"components":[
              {"type":"select","key":"province","label":"استان","optionsSource":{"formKey":"provinces","valueField":"code","labelField":"name"}},
              {"type":"lookup","key":"city","label":"شهر","optionsSource":{"formKey":"cities","valueField":"name","labelField":"name",
                 "filter":{"field":"active","op":"eq","value":true},"dependsOn":{"field":"province","targetField":"province"}}}
            ]}
            """);
        var provinceOptions = (await admin.GetJson($"/api/forms/{request}/options/province")).AsArray();
        Assert.Equal(["THR", "FRS"], provinceOptions.Select(o => o!["value"]!.GetValue<string>()).Order().Reverse());
        var cityOptions = (await admin.GetJson($"/api/forms/{request}/options/city?depends=FRS")).AsArray();
        Assert.Equal(["شیراز"], cityOptions.Select(o => o!["label"]!.GetValue<string>()));   // filter (active) and cascade (province)
        Assert.Empty((await admin.GetJson($"/api/forms/{request}/options/city")).AsArray());   // nothing until the province is chosen
        var labels = (await admin.GetJson($"/api/forms/{request}/options/province?values=FRS")).AsArray();
        Assert.Equal("فارس", labels[0]!["label"]!.GetValue<string>());

        var bad = await FormsKit.TryCreate(admin, request, new { province = "FRS", city = new { value = "ری" } });
        Assert.Equal(422, (int)bad.StatusCode);                                                  // ری is in Tehran
        var badProvince = await FormsKit.TryCreate(admin, request, new { province = "XXX" });
        Assert.Equal(422, (int)badProvince.StatusCode);
        var ok = await FormsKit.Create(admin, request, new { province = "FRS", city = new { value = "شیراز", label = "تقلبی" } });
        var rec = await admin.GetJson($"/api/forms/{request}/records/{ok["id"]}");
        Assert.Equal("شیراز", rec["record"]!["data"]!["city"]!["label"]!.GetValue<string>());     // label taken from the source, not the client
        Assert.NotNull(rec["record"]!["data"]!["city"]!["recordId"]);

        // lint knows the source form's fields
        var lint = await admin.PostJson("/api/forms/lint", new { schema = JsonNode.Parse("""{"components":[{"type":"lookup","key":"x","label":"x","optionsSource":{"formKey":"cities","valueField":"nope"}}]}""") });
        Assert.Contains(lint["issues"]!.AsArray(), i => i!["message"]!.GetValue<string>().Contains("nope"));
    }

    [DbFact]
    public async Task AiGenerateAndExtractDegradeWithoutAi()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "ai");
        // somebody who designs in this workspace alone: the administrator sees the other tests' forms, whose fields would be used again
        var me = await app.CreateUser("ai_designer");
        await FormsKit.Grant(admin, await app.Database.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws }), me, BuiltinLevels.Design.Id);
        var designer = await app.Login("ai_designer");
        app.Ai.Responder = r => r.Messages[0].Content.Contains("طراح فرم") ? Outline : Extracted;
        try
        {
            var gen = await designer.PostJson("/api/forms/ai/generate", new { workspaceId = ws, description = "یک فرم تسهیلات لازم داریم" });
            Assert.Equal("ai", gen["source"]!.GetValue<string>());
            Assert.Equal("درخواست تسهیلات", gen["title"]!.GetValue<string>());
            var fields = gen["schema"]!["components"]!.AsArray();
            var nc = fields.First(f => f!["label"]!.GetValue<string>() == "کد ملی")!;
            Assert.Equal("nationalCode", nc["type"]!.GetValue<string>());          // validator suggested from the name
            Assert.True(nc["sensitive"]!.GetValue<bool>());
            Assert.Equal("currency", fields.First(f => f!["label"]!.GetValue<string>() == "مبلغ درخواستی")!["type"]!.GetValue<string>());
            Assert.Equal(2, fields.First(f => f!["type"]!.GetValue<string>() == "select")!["options"]!.AsArray().Count);

            app.Ai.Available = false;
            var rules = await designer.PostJson("/api/forms/ai/generate", new { workspaceId = ws, description = "فرم درخواست وام شامل: نام، نام خانوادگی، کد ملی، شماره همراه، مبلغ وام، تاریخ تولد، توضیحات" });
            Assert.Equal("rules", rules["source"]!.GetValue<string>());
            Assert.Equal("فرم درخواست وام", rules["title"]!.GetValue<string>());
            var types = rules["schema"]!["components"]!.AsArray().ToDictionary(f => f!["key"]!.GetValue<string>(), f => f!["type"]!.GetValue<string>());
            Assert.Equal("nationalCode", types["nationalCode"]);
            Assert.Equal("mobile", types["mobile"]);
            Assert.Equal("currency", types["loanAmount"]);
            Assert.Equal("date", types["birthDate"]);
            Assert.Equal("textarea", types["description"]);
            // every field was said: a model would have added nothing but guesses
            Assert.Empty(rules["warnings"]!.AsArray());
            var open = await designer.PostJson("/api/forms/ai/generate", new { workspaceId = ws, description = "یک فرم تسهیلات لازم داریم" });
            Assert.Equal("rules", open["source"]!.GetValue<string>());
            Assert.NotEmpty(open["warnings"]!.AsArray());
            app.Ai.Available = true;

            // fill from a document: rules find identifiers (sensitive ones too), the model gets only non-sensitive fields
            var formId = await FormsKit.Form(admin, ws, "facility", """
                {"components":[
                  {"type":"text","key":"fullName","label":"نام"},
                  {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true},
                  {"type":"mobile","key":"mobile","label":"همراه"},
                  {"type":"currency","key":"amount","label":"مبلغ"},
                  {"type":"textarea","key":"purpose","label":"هدف"}
                ]}
                """);
            var doc = "اینجانب علی رضایی به کد ملی ۰۴۹۹۳۷۰۸۹۹ و شمارهٔ همراه 09121234567 درخواست وام ۷۵ میلیون ریالی برای خرید خانه دارم.";
            app.Ai.Requests.Clear();
            var ex = await admin.PostJson($"/api/forms/{formId}/ai/extract", new { text = doc });
            Assert.Equal("ai+rules", ex["source"]!.GetValue<string>());
            var values = ex["values"]!;
            Assert.Equal("0499370899", values["nationalCode"]!.GetValue<string>());   // rules, not the model's "9999999999"
            Assert.Equal("09121234567", values["mobile"]!.GetValue<string>());
            Assert.Equal("علی رضایی", values["fullName"]!.GetValue<string>());
            Assert.Equal(75000000, values["amount"]!.GetValue<long>());
            var sent = string.Join("\n", app.Ai.Requests.SelectMany(r => r.Messages).Select(m => m.Content)) + app.Ai.Requests.Last().JsonSchema!.ToJsonString();
            Assert.DoesNotContain("nationalCode", sent);                              // sensitive field never described to the model
            Assert.DoesNotContain('\r', sent);                                       // the same lines from the Windows service
            Assert.DoesNotContain("0499370899", sent);                                // nor its value in the text
            Assert.Contains("[محرمانه]", sent);

            // a .docx document
            var blob = await FormsKit.Upload(admin, "letter.docx", Docx("نام: مریم احمدی\nهمراه: 09351112233"), "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
            app.Ai.Available = false;
            var fromDoc = await admin.PostJson($"/api/forms/{formId}/ai/extract", new { blobId = blob });
            Assert.Equal("rules", fromDoc["source"]!.GetValue<string>());
            Assert.Equal("09351112233", fromDoc["values"]!["mobile"]!.GetValue<string>());
            Assert.NotEmpty(fromDoc["warnings"]!.AsArray());
            var image = await FormsKit.Upload(admin, "scan.png", [137, 80, 78, 71, 13, 10, 26, 10], "image/png");
            var fromImage = await admin.PostJson($"/api/forms/{formId}/ai/extract", new { blobId = image });
            Assert.Equal("none", fromImage["source"]!.GetValue<string>());
        }
        finally
        {
            app.Ai.Available = true;
            app.Ai.Responder = null;
        }
    }

    private const string Outline = """
        {"title":"درخواست تسهیلات","sections":[{"title":"متقاضی","fields":[
          {"label":"نام و نام خانوادگی","key":"fullName","type":"text","required":true},
          {"label":"کد ملی","type":"text","required":true},
          {"label":"مبلغ درخواستی","type":"text"},
          {"label":"نوع وام","type":"select","options":["مسکن","خودرو"]}]}]}
        """;

    private const string Extracted = """{"fullName":"علی رضایی","amount":75000000,"purpose":"خرید خانه","nationalCode":"9999999999"}""";

    private static byte[] Docx(string text)
    {
        using var ms = new MemoryStream();
        using (var doc = DocumentFormat.OpenXml.Packaging.WordprocessingDocument.Create(ms, DocumentFormat.OpenXml.WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            main.Document = new DocumentFormat.OpenXml.Wordprocessing.Document(new DocumentFormat.OpenXml.Wordprocessing.Body(
                text.Split('\n').Select(l => new DocumentFormat.OpenXml.Wordprocessing.Paragraph(new DocumentFormat.OpenXml.Wordprocessing.Run(new DocumentFormat.OpenXml.Wordprocessing.Text(l))))));
        }
        return ms.ToArray();
    }

    [DbFact]
    public async Task IndexesAndSuggestions()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "indexed");
        var formId = await FormsKit.Form(admin, ws, "tickets", """
            {"components":[
              {"type":"text","key":"city","label":"شهر","indexed":true},
              {"type":"number","key":"amount","label":"مبلغ","indexed":true},
              {"type":"nationalCode","key":"nc","label":"کد ملی","sensitive":true}
            ]}
            """);
        await FormsKit.WaitJobs(app, "forms.index");
        await using var c = await app.Database.Db.OpenAsync();
        var indexes = (await c.QueryAsync<string>("select indexdef from pg_indexes where schemaname = 'forms' and indexname like 'rx_%'")).ToList();
        Assert.Contains(indexes, d => d.Contains("fa_normalize") && d.Contains("city") && d.Contains(formId.ToString()));
        Assert.Contains(indexes, d => d.Contains("try_numeric") && d.Contains("amount"));
        var status = (await admin.GetJson($"/api/forms/{formId}/indexes")).AsArray();
        Assert.All(status, s => Assert.Equal("ready", s!["status"]!.GetValue<string>()));

        // filters on indexed fields still return the same rows
        foreach (var city in new[] { "تهران", "تهران", "مشهد", "تهران", "شیراز" }) await FormsKit.Create(admin, formId, new { city, amount = 10, nc = "0499370899" });
        Assert.Equal(3, (await FormsKit.List(admin, formId, new { filter = JsonNode.Parse("""{"all":[{"field":"city","op":"eq","value":"تهران"},{"field":"amount","op":"eq","value":10}]}""") }))["total"]!.GetValue<long>());

        // suggestions from history (most frequent first), never for sensitive fields
        var s1 = (await admin.GetJson($"/api/forms/{formId}/suggest?field=city")).AsArray();
        Assert.Equal("تهران", s1[0]!["value"]!.GetValue<string>());
        Assert.Equal(3, s1[0]!["count"]!.GetValue<long>());
        Assert.Single((await admin.GetJson($"/api/forms/{formId}/suggest?field=city&q=" + Uri.EscapeDataString("مش"))).AsArray());
        Assert.Empty((await admin.GetJson($"/api/forms/{formId}/suggest?field=nc")).AsArray());

        // un-indexing drops the index on the next publish
        var detail = await admin.GetJson($"/api/forms/{formId}");
        var schema = detail["draftSchema"]!.AsObject();
        foreach (var f in schema["components"]!.AsArray()) f!.AsObject().Remove("indexed");
        await admin.PutJson($"/api/forms/{formId}", new { schema, rev = detail["draftRev"]!.GetValue<int>() });
        await admin.PostJson($"/api/forms/{formId}/publish", new { });
        await FormsKit.WaitJobs(app, "forms.index");
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("select count(*) from pg_indexes where schemaname = 'forms' and indexdef like '%' || @id || '%'", new { id = formId.ToString() }));
    }

    [DbFact]
    public async Task FormRecordsContractForTheProcessEngine()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "process");
        var formId = await FormsKit.Form(admin, ws, "approval", """
            {"components":[
              {"type":"currency","key":"amount","label":"مبلغ","required":true},
              {"type":"textarea","key":"opinion","label":"نظر کارشناس"},
              {"type":"hidden","key":"caseRef","label":"پرونده"},
              {"type":"select","key":"decision","label":"تصمیم","options":[{"value":"yes","label":"تأیید"},{"value":"no","label":"رد"}]}
            ]}
            """);
        var records = app.Services.GetRequiredService<IFormRecords>();
        var db = app.Services.GetRequiredService<Db>();
        var def = await records.GetFormByKey("approval");
        Assert.NotNull(def);
        Assert.Equal(1, def!.Version);
        Assert.Contains(records.Fields(def.Schema), f => f.Key == "decision" && f.Options.Count == 2);

        var userId = await db.Scalar<Guid>("select id from iam.users where username = 'forms_admin'");
        var who = UserContext.For(new SessionUser(userId, "forms_admin", "forms_admin", null, true, true, false, "t"));
        var instance = Guid.CreateVersion7();
        // step 1 (initiator): amount editable, opinion hidden; hidden fields come from the system (service tasks), not from
        // the data a person submits through the engine
        var r1 = await db.Tx((c, tx) => records.Save(tx, who, formId, def.Version, null, JsonNode.Parse("""{"amount":5000000,"opinion":"x","caseRef":"C-1"}""")!.AsObject(),
            new RecordSaveOptions(new Dictionary<string, string> { ["opinion"] = "hidden" }, ProcessInstanceId: instance, SkipPermissionCheck: true)));
        Assert.Null(r1.Data["opinion"]);
        Assert.Null(r1.Data["caseRef"]);
        var system = await db.Tx((c, tx) => records.Save(tx, UserContext.System(), formId, def.Version, r1.RecordId, JsonNode.Parse("""{"caseRef":"C-1"}""")!.AsObject(),
            new RecordSaveOptions(SkipPermissionCheck: true, ExpectedVersion: 1)));
        Assert.Equal("C-1", system.Data["caseRef"]!.GetValue<string>());
        // step 2 (expert): amount read-only, decision required
        var states = new Dictionary<string, string> { ["amount"] = "readonly", ["decision"] = "required" };
        var ex = await Assert.ThrowsAsync<ApiException>(() => db.Tx((c, tx) => records.Save(tx, who, formId, def.Version, r1.RecordId,
            JsonNode.Parse("""{"amount":1,"opinion":"مناسب"}""")!.AsObject(), new RecordSaveOptions(states, SkipPermissionCheck: true, ExpectedVersion: 2))));
        Assert.Equal("«تصمیم» لازم است.", ex.Errors!["decision"][0]);
        var r2 = await db.Tx((c, tx) => records.Save(tx, who, formId, def.Version, r1.RecordId,
            JsonNode.Parse("""{"amount":1,"opinion":"مناسب","decision":"yes"}""")!.AsObject(), new RecordSaveOptions(states, SkipPermissionCheck: true, ExpectedVersion: 2)));
        Assert.Equal(5000000, r2.Data["amount"]!.GetValue<long>());       // read-only: the step could not change it
        Assert.Equal("C-1", r2.Data["caseRef"]!.GetValue<string>());
        Assert.Equal(3, r2.Version);
        var stale = await Assert.ThrowsAsync<ApiException>(() => db.Tx((c, tx) => records.Save(tx, who, formId, def.Version, r1.RecordId,
            new JsonObject { ["decision"] = "no" }, new RecordSaveOptions(states, SkipPermissionCheck: true, ExpectedVersion: 2))));
        Assert.Equal(409, stale.Status);
        Assert.Equal("مناسب", (await records.GetRecordData(r1.RecordId))!["opinion"]!.GetValue<string>());
        var v = records.Validate(def.Schema, JsonNode.Parse("""{"amount":"abc"}""")!.AsObject(), null);
        Assert.Equal("عدد درست نیست.", v["amount"][0]);

        // process-bound records are not edited through the list API by non-designers
        await using var c2 = await app.Database.Db.OpenAsync();
        Assert.Equal(instance, await c2.ExecuteScalarAsync<Guid>("select process_instance_id from forms.records where id = @id", new { id = r1.RecordId }));
    }
}
