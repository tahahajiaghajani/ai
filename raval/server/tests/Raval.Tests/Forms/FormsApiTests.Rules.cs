using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Tests.Bpm;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Validation that reads other records and systems: uniqueness over several fields and among some records, named checks
/// (an RQL count over another form, with the designer's Persian message) in the save path and in /validate, and external
/// inquiries through a connection with a time limit and an audit record.
/// </summary>
public partial class FormsApiTests
{
    private static string Tag() => Guid.NewGuid().ToString("N")[..6];

    private static async Task<JsonNode> Refused(HttpResponseMessage r)
    {
        Assert.Equal(422, (int)r.StatusCode);
        return (await FormsKit.ErrorBody(r))["errors"]!;
    }

    private static string First(JsonNode errors, string key) => errors[key]![0]!.GetValue<string>();

    private static string Id(JsonNode record) => record["id"]!.GetValue<string>();

    [DbFact]
    public async Task UniqueOverSeveralFieldsAndAmongSomeRecords()
    {
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "acc" + t);
        var formId = await FormsKit.Form(admin, ws, "acc-" + t, """
            {"components":[
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"thr","label":"تهران"},{"value":"shz","label":"شیراز"}]},
              {"type":"text","key":"accountNo","label":"شمارهٔ حساب","unique":true,"uniqueWith":["branch"]},
              {"type":"select","key":"state","label":"وضعیت کارت","options":[{"value":"active","label":"فعال"},{"value":"blocked","label":"مسدود"}]},
              {"type":"text","key":"card","label":"کارت","unique":true,"uniqueWhere":{"field":"state","op":"eq","value":"active"},
               "uniqueMessage":"کارت فعال دیگری با این شماره هست."},
              {"type":"text","key":"ownerCode","label":"کد مالک","sensitive":true},
              {"type":"text","key":"serial","label":"سریال","unique":true,"uniqueWith":["ownerCode"]}
            ]}
            """);

        // the combination is unique: the same number in another branch is another account
        await FormsKit.Create(admin, formId, new { branch = "thr", accountNo = "100" });
        await FormsKit.Create(admin, formId, new { branch = "shz", accountNo = "100" });
        var dup = await Refused(await FormsKit.TryCreate(admin, formId, new { branch = "thr", accountNo = "100" }));
        Assert.Equal("ترکیب «شمارهٔ حساب» و «شعبه» تکراری است؛ این ترکیب پیش‌تر ثبت شده است.", First(dup, "accountNo"));
        // an empty partner is a value of the combination too
        await FormsKit.Create(admin, formId, new { accountNo = "200" });
        Assert.Contains("تکراری", First(await Refused(await FormsKit.TryCreate(admin, formId, new { accountNo = "200" })), "accountNo"));

        // unique among the active cards only, and only when this one is active
        var first = await FormsKit.Create(admin, formId, new { card = "6037", state = "active" });
        var blocked = await FormsKit.Create(admin, formId, new { card = "6037", state = "blocked" });
        Assert.Equal("کارت فعال دیگری با این شماره هست.", First(await Refused(await FormsKit.TryCreate(admin, formId, new { card = "6037", state = "active" })), "card"));
        // an edit that makes the blocked card active is refused too
        var put = await admin.PutAsJsonAsync($"/api/forms/{formId}/records/{Id(blocked)}", new { data = new { card = "6037", state = "active" }, version = 1 });
        Assert.Equal("کارت فعال دیگری با این شماره هست.", First(await Refused(put), "card"));
        // the check without saving answers the same
        var check = await admin.PostJson($"/api/forms/{formId}/validate", new { data = new { card = "6037", state = "active" } });
        Assert.False(check["valid"]!.GetValue<bool>());
        Assert.Equal("کارت فعال دیگری با این شماره هست.", First(check["errors"]!, "card"));
        Assert.True((await admin.PostJson($"/api/forms/{formId}/validate", new { data = new { card = "6037", state = "blocked" } }))["valid"]!.GetValue<bool>());

        // the active card goes to the recycle bin and another takes its number: restoring it is refused
        Assert.True((await admin.DeleteAsync($"/api/forms/{formId}/records/{Id(first)}")).IsSuccessStatusCode);
        await FormsKit.Create(admin, formId, new { card = "6037", state = "active" });
        var restore = await admin.PostAsJsonAsync($"/api/forms/{formId}/records/{Id(first)}/restore", new { });
        Assert.Equal("کارت فعال دیگری با این شماره هست.", First(await Refused(restore), "card"));

        // a combination with a sensitive field: no answer from the check without saving for someone who may not read it,
        // while saving keeps the combination unique
        await FormsKit.Create(admin, formId, new { serial = "S1", ownerCode = "OC1" });
        var clerkName = "uq_clerk_" + t;
        var clerkId = await app.CreateUser(clerkName);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), clerkId, BuiltinLevels.ContributeLevel.Id);
        var clerk = await app.Login(clerkName);
        Assert.True((await clerk.PostJson($"/api/forms/{formId}/validate", new { data = new { serial = "S1", ownerCode = "OC1" } }))["valid"]!.GetValue<bool>());
        Assert.Contains("تکراری", First(await Refused(await FormsKit.TryCreate(clerk, formId, new { serial = "S1", ownerCode = "OC1" })), "serial"));
        Assert.True((await admin.PostJson($"/api/forms/{formId}/validate", new { data = new { serial = "S1", ownerCode = "OC1" } }))["errors"]!["serial"] is not null);

        // the designer's mistakes are found before publishing
        var lint = await admin.PostJson("/api/forms/lint", new { schema = JsonNode.Parse("""
            {"components":[{"type":"text","key":"a","label":"الف","unique":true,"uniqueWith":["missing","a","tags"],"uniqueWhere":{"field":"ghost","op":"eq","value":1}},
              {"type":"multiselect","key":"tags","label":"برچسب‌ها","options":[{"value":"x","label":"x"}]},
              {"type":"text","key":"b","label":"ب","uniqueWith":["a"]}]}
            """) });
        var issues = lint["issues"]!.AsArray().Select(i => (i!["severity"]!.GetValue<string>(), i["message"]!.GetValue<string>())).ToList();
        Assert.Contains(("error", "فیلد «missing» که «الف» با آن یکتا است در این فرم نیست."), issues);
        Assert.Contains(("error", "«الف» با خودش ترکیب یکتا نمی‌سازد."), issues);
        Assert.Contains(("error", "«برچسب‌ها» از نوع «چندانتخابی» در ترکیب یکتای «الف» جا نمی‌گیرد."), issues);
        Assert.Contains(("error", "شرط یکتایی «الف»: فیلد «ghost» وجود ندارد."), issues);
        Assert.Contains(("warning", "«ب» یکتا نیست؛ ترکیب، شرط و پیام یکتایی آن به کار نمی‌رود."), issues);
    }

    [DbFact]
    public async Task NamedChecksCountOtherRecords()
    {
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "chk" + t);
        var customers = await FormsKit.Form(admin, ws, "cust-" + t, """
            {"components":[{"type":"text","key":"code","label":"کد مشتری"},{"type":"text","key":"name","label":"نام"}]}
            """);
        foreach (var code in new[] { "111", "222", "333" }) await FormsKit.Create(admin, customers, new { code, name = "مشتری " + code });
        var requests = await FormsKit.Form(admin, ws, "req-" + t, $$"""
            {"components":[
              {"type":"text","key":"customer","label":"کد مشتری","required":true},
              {"type":"select","key":"state","label":"وضعیت","options":[{"value":"open","label":"باز"},{"value":"closed","label":"بسته"}]},
              {"type":"number","key":"amount","label":"مبلغ"}],
             "settings":{"checks":[
               {"key":"oneOpen","label":"درخواست باز","where":"state = «باز»","match":[{"field":"customer","value":"customer"}],
                "message":"برای این مشتری درخواست باز دیگری هست.","field":"customer"},
               {"key":"known","label":"مشتری ثبت‌شده","form":"cust-{{t}}","match":[{"field":"code","value":"customer"}],"min":1,
                "message":"مشتری با این کد پیدا نشد."},
               {"key":"few","label":"سقف درخواست‌ها","match":[{"field":"customer","value":"customer"}],"max":2,
                "message":"برای هر مشتری حداکثر سه درخواست ثبت می‌شود.","field":"amount"}]} }
            """);

        // «no open request for this customer»: a second open one is refused beside the field
        var first = await FormsKit.Create(admin, requests, new { customer = "111", state = "open", amount = 5 });
        Assert.Equal("برای این مشتری درخواست باز دیگری هست.", First(await Refused(await FormsKit.TryCreate(admin, requests, new { customer = "111", state = "open" })), "customer"));
        // the record itself is not counted
        var edited = await admin.PutJson($"/api/forms/{requests}/records/{Id(first)}", new { data = new { customer = "111", state = "open", amount = 6 }, version = 1 });
        await FormsKit.Create(admin, requests, new { customer = "222", state = "open" });
        // a limit taken from another form: the customer must exist there (the form's own message, without a field)
        Assert.Equal("مشتری با این کد پیدا نشد.", First(await Refused(await FormsKit.TryCreate(admin, requests, new { customer = "999", state = "open" })), "_"));

        // drafts are neither checked nor counted
        var draft = await FormsKit.Create(admin, requests, new { customer = "333", state = "open" }, "draft");
        await FormsKit.Create(admin, requests, new { customer = "333", state = "open" });
        var submit = await admin.PutAsJsonAsync($"/api/forms/{requests}/records/{Id(draft)}",
            new { data = new { customer = "333", state = "open" }, version = 1, status = "submitted" });
        Assert.Equal("برای این مشتری درخواست باز دیگری هست.", First(await Refused(submit), "customer"));

        // the check without saving answers the same
        var check = await admin.PostJson($"/api/forms/{requests}/validate", new { data = new { customer = "222", state = "open" } });
        Assert.False(check["valid"]!.GetValue<bool>());
        Assert.Equal("برای این مشتری درخواست باز دیگری هست.", First(check["errors"]!, "customer"));

        // closed requests are not open ones; the third request of a customer is the last
        await admin.PutJson($"/api/forms/{requests}/records/{Id(first)}",
            new { data = new { customer = "111", state = "closed", amount = 6 }, version = edited["version"]!.GetValue<int>() });
        var second = await FormsKit.Create(admin, requests, new { customer = "111", state = "open" });
        await admin.PutJson($"/api/forms/{requests}/records/{Id(second)}", new { data = new { customer = "111", state = "closed" }, version = 1 });
        await FormsKit.Create(admin, requests, new { customer = "111", state = "open" });
        var fourth = await Refused(await FormsKit.TryCreate(admin, requests, new { customer = "111", state = "closed" }));
        Assert.Equal("برای هر مشتری حداکثر سه درخواست ثبت می‌شود.", First(fourth, "amount"));

        // a check whose counted form is gone refuses saving with a message that names it
        Assert.True((await admin.DeleteAsync($"/api/forms/{customers}")).IsSuccessStatusCode);
        var gone = await Refused(await FormsKit.TryCreate(admin, requests, new { customer = "222", state = "closed" }));
        Assert.Equal($"بررسی «مشتری ثبت‌شده» انجام نشد: فرم «cust-{t}» پیدا نشد یا منتشر نشده است.", First(gone, "_"));
    }

    [DbFact]
    public async Task ACheckWithoutSavingGivesNoAnswerOnAValueThePersonMayNotRead()
    {
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "chs" + t);
        var people = await FormsKit.Form(admin, ws, "ppl-" + t, """{"components":[{"type":"text","key":"code","label":"کد"}]}""");
        await FormsKit.Create(admin, people, new { code = "4411" });
        var loans = await FormsKit.Form(admin, ws, "lon-" + t, $$"""
            {"components":[{"type":"text","key":"amount","label":"مبلغ"},{"type":"text","key":"nationalCode","label":"کد ملی","sensitive":true}],
             "settings":{"checks":[{"key":"known","label":"شخص ثبت‌شده","form":"ppl-{{t}}","match":[{"field":"code","value":"nationalCode"}],"min":1,
               "message":"این کد ملی ثبت نشده است."}]} }
            """);
        var clerkName = "chs_clerk_" + t;
        var clerkId = await app.CreateUser(clerkName);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, loans), clerkId, BuiltinLevels.ContributeLevel.Id);
        var clerk = await app.Login(clerkName);

        // someone who reads the code masked learns nothing about it from a check without saving; saving still keeps the rule
        Assert.True((await clerk.PostJson($"/api/forms/{loans}/validate", new { data = new { amount = "1", nationalCode = "9999" } }))["valid"]!.GetValue<bool>());
        Assert.Equal("این کد ملی ثبت نشده است.", First(await Refused(await FormsKit.TryCreate(clerk, loans, new { amount = "1", nationalCode = "9999" })), "_"));
        await FormsKit.Create(clerk, loans, new { amount = "1", nationalCode = "4411" });
        // whoever reads it gets the answer
        var check = await admin.PostJson($"/api/forms/{loans}/validate", new { data = new { amount = "1", nationalCode = "9999" } });
        Assert.Equal("این کد ملی ثبت نشده است.", First(check["errors"]!, "_"));
    }

    [DbFact]
    public async Task ChecksReadNoRestrictedFieldAndAskToReadTheCountedForm()
    {
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "chl" + t);
        var other = await FormsKit.Workspace(admin, "cho" + t);
        var clients = await FormsKit.Form(admin, other, "cli-" + t, """
            {"components":[{"type":"text","key":"code","label":"کد"},{"type":"currency","key":"income","label":"درآمد","sensitive":true},
              {"type":"text","key":"note","label":"یادداشت محرمانه","access":{"hiddenFor":[{"type":"everyone"}]}}]}
            """);

        // a check never reads a field of the counted form that is sensitive or hidden from anyone
        var lint = await admin.PostJson("/api/forms/lint", new { schema = JsonNode.Parse($$"""
            {"components":[{"type":"text","key":"client","label":"مشتری"},{"type":"currency","key":"amount","label":"مبلغ"}],
             "settings":{"checks":[
               {"key":"rich","label":"درآمد","form":"cli-{{t}}","match":[{"field":"income","value":"amount"}],"message":"x"},
               {"key":"noted","label":"یادداشت","form":"cli-{{t}}","where":"note = \"x\"","match":[{"field":"code","value":"client"}],"message":"x"},
               {"key":"bad key","label":"نادرست","form":"nope-{{t}}","match":[{"field":"code","value":"ghost"}],"message":"","min":3,"max":1}]} }
            """) });
        var errors = lint["issues"]!.AsArray().Where(i => i!["severity"]!.GetValue<string>() == "error").Select(i => i!["message"]!.GetValue<string>()).ToList();
        Assert.Contains($"بررسی «درآمد»: «درآمد» در فرم «cli-{t}» حساس یا از برخی پنهان است و بررسی آن را نمی‌خواند.", errors);
        Assert.Contains(errors, e => e.StartsWith("بررسی «یادداشت»: شرط آن:", StringComparison.Ordinal) && e.Contains("یادداشت محرمانه", StringComparison.Ordinal));
        Assert.Contains("بررسی «نادرست»: کلید آن باید با حرف کوچک لاتین شروع شود و فقط حرف و عدد لاتین داشته باشد.", errors);
        Assert.Contains("بررسی «نادرست»: پیامی که به ثبت‌کننده نشان داده می‌شود لازم است.", errors);
        Assert.Contains("بررسی «نادرست»: حداقل تعداد از حداکثر بیشتر است.", errors);
        Assert.Contains("بررسی «نادرست»: فیلد «ghost» در این فرم نیست.", errors);
        Assert.Contains($"بررسی «نادرست»: فرم «nope-{t}» پیدا نشد یا منتشر نشده است.", errors);

        // publishing a check over a form the designer may not read is refused; given read access to it, they publish
        var designerName = "chk_designer_" + t;
        var designerId = await app.CreateUser(designerName);
        var designer = await app.Login(designerName);
        var orders = await FormsKit.Form(admin, ws, "ord-" + t, """{"components":[{"type":"text","key":"client","label":"مشتری"}]}""");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, orders), designerId, BuiltinLevels.Design.Id);
        var detail = await designer.GetJson($"/api/forms/{orders}");
        await designer.PutJson($"/api/forms/{orders}", new
        {
            schema = JsonNode.Parse($$"""
                {"components":[{"type":"text","key":"client","label":"مشتری"}],
                 "settings":{"checks":[{"key":"known","label":"مشتری ثبت‌شده","form":"cli-{{t}}","match":[{"field":"code","value":"client"}],"min":1,
                   "message":"مشتری پیدا نشد."}]} }
                """),
            rev = detail["draftRev"]!.GetValue<int>(),
        });
        var refused = await designer.PostAsJsonAsync($"/api/forms/{orders}/publish", new { });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("مشتری ثبت‌شده", await refused.Content.ReadAsStringAsync());
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, clients), designerId, BuiltinLevels.ReadLevel.Id);
        Assert.Equal(2, (await designer.PostJson($"/api/forms/{orders}/publish", new { }))["version"]!.GetValue<int>());
    }

    [DbFact]
    public async Task ACheckIsPublishedOnlyByADesignerWhoReadsEveryRecordItCounts()
    {
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "chr" + t);
        var other = await FormsKit.Workspace(admin, "cro" + t);
        var clients = await FormsKit.Form(admin, other, "crc-" + t, """
            {"components":[{"type":"text","key":"code","label":"کد"},{"type":"text","key":"branch","label":"شعبه"}]}
            """);
        await FormsKit.Create(admin, clients, new { code = "111", branch = "thr" });
        var shirazClient = Id(await FormsKit.Create(admin, clients, new { code = "222", branch = "shz" }));
        const string fields = """[{"type":"text","key":"client","label":"مشتری"},{"type":"text","key":"branch","label":"شعبه"}]""";
        var orders = await FormsKit.Form(admin, ws, "crd-" + t, $$"""{"components":{{fields}}}""");
        var designerName = "chr_designer_" + t;
        var designerId = await app.CreateUser(designerName);
        var designer = await app.Login(designerName);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, orders), designerId, BuiltinLevels.Design.Id);
        // the designer reads the Tehran clients only
        var clientsSid = await FormsKit.SecurableOf(admin, clients);
        await FormsKit.Grant(admin, clientsSid, designerId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"thr"}""");

        async Task<HttpResponseMessage> Publish(HttpClient who, params string[] checks)
        {
            var detail = await who.GetJson($"/api/forms/{orders}");
            await who.PutJson($"/api/forms/{orders}", new
            {
                schema = JsonNode.Parse("""{"components":""" + fields + ""","settings":{"checks":[""" + string.Join(",", checks) + "]}}"),
                rev = detail["draftRev"]!.GetValue<int>(),
            });
            return await who.PostAsJsonAsync($"/api/forms/{orders}/publish", new { });
        }
        var shiraz = $$"""{"key":"shiraz","label":"مشتری شیراز","form":"crc-{{t}}","where":"branch = \"shz\"","match":[{"field":"code","value":"client"}],"message":"هست"}""";

        // the check counts every record of its form: its answer would tell of the Shiraz clients the designer may not read
        var refused = await Publish(designer, shiraz);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("مشتری شیراز", await refused.Content.ReadAsStringAsync());
        // reading the form without a row filter, a record with unique permissions they may not read still keeps it from them
        await FormsKit.Grant(admin, clientsSid, designerId, BuiltinLevels.ReadLevel.Id);
        var sid = (await admin.PostJson($"/api/forms/{clients}/records/{shirazClient}/securable", new { }))["securableId"]!.GetValue<string>();
        await admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = false });
        Assert.Equal(HttpStatusCode.Forbidden, (await Publish(designer, shiraz)).StatusCode);
        await FormsKit.Grant(admin, Guid.Parse(sid), designerId, BuiltinLevels.ReadLevel.Id);
        Assert.True((await Publish(designer, shiraz)).IsSuccessStatusCode);
        // a list that reads «own records only» keeps the others' records from whoever does not design it
        var clientsDetail = await admin.GetJson($"/api/forms/{clients}");
        await admin.PutJson($"/api/forms/{clients}", new
        {
            schema = JsonNode.Parse("""
                {"components":[{"type":"text","key":"code","label":"کد"},{"type":"text","key":"branch","label":"شعبه"}],
                 "settings":{"itemLevel":{"read":"own"}}}
                """),
            rev = clientsDetail["draftRev"]!.GetValue<int>(),
        });
        await admin.PostJson($"/api/forms/{clients}/publish", new { });
        var own = await Publish(designer, shiraz.Replace("\"message\":\"هست\"", "\"message\":\"هنوز هست\""));
        Assert.Equal(HttpStatusCode.Forbidden, own.StatusCode);
        Assert.Contains("مشتری شیراز", await own.Content.ReadAsStringAsync());

        // a check over the form itself counts its records too: a designer whose reading of them is filtered may not publish one
        var limitedName = "chr_limited_" + t;
        var limitedId = await app.CreateUser(limitedName);
        var limited = await app.Login(limitedName);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, orders), limitedId, BuiltinLevels.Design.Id, """{"field":"branch","op":"eq","value":"thr"}""");
        var twin = """{"key":"twin","label":"سفارش همتا","where":"branch = \"shz\"","match":[{"field":"client","value":"client"}],"message":"هست"}""";
        var self = await Publish(limited, shiraz, twin);
        Assert.Equal(HttpStatusCode.Forbidden, self.StatusCode);
        Assert.Contains("سفارش همتا", await self.Content.ReadAsStringAsync());
        // the checks published before are not theirs to answer for: unchanged, they publish
        Assert.True((await Publish(limited, shiraz)).IsSuccessStatusCode);
        Assert.True((await Publish(designer, shiraz, twin)).IsSuccessStatusCode);
    }

    [DbFact]
    public async Task InquiriesGoThroughAConnectionWithATimeLimitAndAnAuditRecord()
    {
        // the bank's ESB: Shahkar (GET) matches codes that end in 1, the civil registry (POST) knows one dead person
        var calls = new ConcurrentQueue<string>();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var server = builder.Build();
        server.MapGet("/esb/shahkar", (HttpContext ctx) =>
        {
            var code = ctx.Request.Query["code"].ToString();
            calls.Enqueue($"shahkar {code} {ctx.Request.Query["mobile"]}");
            return Results.Json(new { matched = code.EndsWith('1') });
        });
        server.MapPost("/esb/registry", async (HttpContext ctx) =>
        {
            var body = JsonNode.Parse(await new StreamReader(ctx.Request.Body).ReadToEndAsync());
            var code = body?["nationalCode"]?.GetValue<string>() ?? "";
            calls.Enqueue($"registry {code}");
            return Results.Json(new { alive = code != "ZQ91" });
        });
        server.MapGet("/esb/slow", async (HttpContext ctx) =>
        {
            try { await Task.Delay(TimeSpan.FromSeconds(6), ctx.RequestAborted); } catch (OperationCanceledException) { }
            return Results.Json(new { matched = true });
        });
        server.MapGet("/esb/down", () => Results.StatusCode(503));
        await server.StartAsync();
        var port = new Uri(server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;

        var admin = await Admin();
        var t = Tag();
        var connection = "esb-" + t;
        await admin.PostJson("/api/process-connections", new { name = connection, title = "گذرگاه آزمایشی", baseUrl = $"http://127.0.0.1:{port}/esb", authType = "none" });
        var ws = await FormsKit.Workspace(admin, "inq" + t);
        var formId = await FormsKit.Form(admin, ws, "kyc-" + t, $$$"""
            {"components":[{"type":"text","key":"nationalCode","label":"کد ملی"},{"type":"text","key":"mobile","label":"همراه"},
              {"type":"text","key":"note","label":"یادداشت"}],
             "settings":{"inquiries":[
               {"key":"shahkar","label":"شاهکار","connection":"{{{connection}}}","path":"shahkar?code={{nationalCode}}&mobile={{mobile}}",
                "okIf":"response.body.matched == true","message":"کد ملی با شمارهٔ همراه هم‌خوان نیست.","field":"mobile","timeoutSeconds":5},
               {"key":"registry","label":"ثبت احوال","connection":"{{{connection}}}","method":"POST","path":"registry",
                "body":"{\"nationalCode\": {{nationalCode}} }","okIf":"response.body.alive == true","message":"این کد ملی در ثبت احوال فعال نیست."}]}}
            """);

        // both pass: one call each, with the record's values, before it is saved
        var ok = await FormsKit.Create(admin, formId, new { nationalCode = "XQ01", mobile = "MOB-A" });
        Assert.Equal(new[] { "registry XQ01", "shahkar XQ01 MOB-A" }, calls.Order(StringComparer.Ordinal).ToArray());
        // a refusal: the inquiry's message beside its field — or above the form
        Assert.Equal("کد ملی با شمارهٔ همراه هم‌خوان نیست.", First(await Refused(await FormsKit.TryCreate(admin, formId, new { nationalCode = "XQ02", mobile = "MOB-A" })), "mobile"));
        Assert.Equal("این کد ملی در ثبت احوال فعال نیست.", First(await Refused(await FormsKit.TryCreate(admin, formId, new { nationalCode = "ZQ91", mobile = "MOB-A" })), "_"));

        // an edit that changes no field an inquiry sends makes no call; one that changes the mobile asks Shahkar again only
        calls.Clear();
        var v2 = await admin.PutJson($"/api/forms/{formId}/records/{Id(ok)}", new { data = new { nationalCode = "XQ01", mobile = "MOB-A", note = "یادداشت" }, version = 1 });
        Assert.Empty(calls);
        await admin.PutJson($"/api/forms/{formId}/records/{Id(ok)}",
            new { data = new { nationalCode = "XQ01", mobile = "MOB-B", note = "یادداشت" }, version = v2["version"]!.GetValue<int>() });
        Assert.Equal(new[] { "shahkar XQ01 MOB-B" }, calls.ToArray());

        // the check without saving asks too
        var check = await admin.PostJson($"/api/forms/{formId}/validate", new { data = new { nationalCode = "XQ02", mobile = "MOB-C" } });
        Assert.Equal("کد ملی با شمارهٔ همراه هم‌خوان نیست.", First(check["errors"]!, "mobile"));

        // every call is audited — which inquiry, how it ended, what it sent by name — never the values
        var audits = (await app.Database.Db.Query<string>(
            "select details::text from core.audit_log where action = 'record.inquiry' and details->>'form' = @key", new { key = "kyc-" + t })).ToList();
        Assert.Equal(9, audits.Count);
        Assert.Contains(audits, d => d.Contains("\"outcome\": \"refused\"") && d.Contains("\"mode\": \"validate\""));
        Assert.Contains(audits, d => d.Contains("\"inquiry\": \"registry\"") && d.Contains("\"outcome\": \"passed\"") && d.Contains("\"fields\": [\"nationalCode\"]"));
        Assert.All(audits, d => { Assert.DoesNotContain("XQ0", d); Assert.DoesNotContain("ZQ91", d); Assert.DoesNotContain("MOB-", d); });

        // a field the answer is compared with (okIf) asks again when it changes, as a field the inquiry sends does
        var named = await FormsKit.Form(admin, ws, "kyn-" + t, $$$"""
            {"components":[{"type":"text","key":"nationalCode","label":"کد ملی"},{"type":"text","key":"fullName","label":"نام"},
              {"type":"text","key":"note","label":"یادداشت"}],
             "settings":{"inquiries":[{"key":"person","label":"ثبت احوال","connection":"{{{connection}}}","method":"POST","path":"registry",
               "body":"{\"nationalCode\": {{nationalCode}} }","okIf":"response.body.alive == true && fullName != 'ممنوع'","message":"ناپذیرفته"}]}}
            """);
        calls.Clear();
        var person = await FormsKit.Create(admin, named, new { nationalCode = "XQ05", fullName = "علی" });
        var p2 = await admin.PutJson($"/api/forms/{named}/records/{Id(person)}", new { data = new { nationalCode = "XQ05", fullName = "علی", note = "x" }, version = 1 });
        Assert.Equal(new[] { "registry XQ05" }, calls.ToArray());
        await admin.PutJson($"/api/forms/{named}/records/{Id(person)}",
            new { data = new { nationalCode = "XQ05", fullName = "رضا", note = "x" }, version = p2["version"]!.GetValue<int>() });
        Assert.Equal(new[] { "registry XQ05", "registry XQ05" }, calls.ToArray());

        // a service that does not answer in time refuses saving, within the time limit
        var slow = await FormsKit.Form(admin, ws, "kys-" + t, $$$"""
            {"components":[{"type":"text","key":"nationalCode","label":"کد ملی"}],
             "settings":{"inquiries":[{"key":"slow","label":"سرویس کند","connection":"{{{connection}}}","path":"slow?c={{nationalCode}}",
               "okIf":"response.body.matched == true","message":"ناپذیرفته","timeoutSeconds":1}]}}
            """);
        var watch = Stopwatch.StartNew();
        var late = await Refused(await FormsKit.TryCreate(admin, slow, new { nationalCode = "XQ01" }));
        watch.Stop();
        Assert.Equal("استعلام «سرویس کند» انجام نشد؛ کمی بعد دوباره تلاش کنید.", First(late, "_"));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"the inquiry took {watch.Elapsed}");
        Assert.Equal("timeout", await app.Database.Db.Scalar<string>(
            "select details->>'code' from core.audit_log where action = 'record.inquiry' and details->>'form' = @key", new { key = "kys-" + t }));

        // one allowed to fail lets the record be saved; the failure is audited
        var lenient = await FormsKit.Form(admin, ws, "kyl-" + t, $$$"""
            {"components":[{"type":"text","key":"nationalCode","label":"کد ملی"}],
             "settings":{"inquiries":[{"key":"down","label":"سرویس از کار افتاده","connection":"{{{connection}}}","path":"down?c={{nationalCode}}",
               "okIf":"response.body.ok == true","message":"ناپذیرفته","onError":"allow"}]}}
            """);
        await FormsKit.Create(admin, lenient, new { nationalCode = "XQ01" });
        Assert.Equal(("failed", "HTTP_503"), await app.Database.Db.One<(string, string)>(
            "select details->>'outcome', details->>'code' from core.audit_log where action = 'record.inquiry' and details->>'form' = @key", new { key = "kyl-" + t }));

        // putting a connection in a form asks for the right a process model needs on it
        var designerName = "inq_designer_" + t;
        var designerId = await app.CreateUser(designerName);
        var designer = await app.Login(designerName);
        var plain = await FormsKit.Form(admin, ws, "kyp-" + t, """{"components":[{"type":"text","key":"nationalCode","label":"کد ملی"}]}""");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, plain), designerId, BuiltinLevels.Design.Id);
        var detail = await designer.GetJson($"/api/forms/{plain}");
        await designer.PutJson($"/api/forms/{plain}", new
        {
            schema = JsonNode.Parse($$$"""
                {"components":[{"type":"text","key":"nationalCode","label":"کد ملی"}],
                 "settings":{"inquiries":[{"key":"shahkar","label":"شاهکار","connection":"{{{connection}}}","path":"shahkar?code={{nationalCode}}",
                   "okIf":"response.body.matched == true","message":"ناپذیرفته"}]}}
                """),
            rev = detail["draftRev"]!.GetValue<int>(),
        });
        var publish = await designer.PostAsJsonAsync($"/api/forms/{plain}/publish", new { });
        Assert.Equal(HttpStatusCode.Forbidden, publish.StatusCode);
        Assert.Contains("گذرگاه آزمایشی", await publish.Content.ReadAsStringAsync());
        Assert.True(await app.Database.Db.Scalar<bool>(
            "select exists(select 1 from core.audit_log where action = 'form.connection_refused' and object_id = @id)", new { id = plain.ToString() }));
        var connectionSecurable = await app.Database.Db.Scalar<Guid>("select securable_id from bpm.connections where name = @connection and deleted_at is null", new { connection });
        await FormsKit.Grant(admin, connectionSecurable, designerId, BuiltinLevels.Design.Id);
        Assert.Equal(2, (await designer.PostJson($"/api/forms/{plain}/publish", new { }))["version"]!.GetValue<int>());

        await server.StopAsync();
    }

    /// <summary>The bank's ESB for the tests of inquiries: Shahkar (GET) matches codes that end in 1; every call is kept.</summary>
    private sealed class Esb : IAsyncDisposable
    {
        private readonly ConcurrentQueue<string> _calls = new();
        private WebApplication? _server;
        public int Port { get; private set; }

        public static async Task<Esb> Start()
        {
            var esb = new Esb();
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            esb._server = builder.Build();
            esb._server.MapGet("/esb/shahkar", (HttpContext ctx) =>
            {
                var code = ctx.Request.Query["code"].ToString();
                esb._calls.Enqueue($"shahkar {code} {ctx.Request.Query["mobile"]}");
                return Results.Json(new { matched = code.EndsWith('1') });
            });
            await esb._server.StartAsync();
            esb.Port = new Uri(esb._server.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First()).Port;
            return esb;
        }

        /// <summary>The calls made since they were last taken, in order.</summary>
        public string[] Take()
        {
            var taken = new List<string>();
            while (_calls.TryDequeue(out var call)) taken.Add(call);
            return [.. taken];
        }

        public async ValueTask DisposeAsync()
        {
            if (_server is null) return;
            await _server.StopAsync();
            await _server.DisposeAsync();
        }
    }

    private const string Mismatch = "کد ملی با شمارهٔ همراه هم‌خوان نیست.";

    /// <summary>A connection to <paramref name="esb"/> and a form whose Shahkar inquiry sends the national code and the mobile
    /// (its refusal shown beside the mobile).</summary>
    private static async Task<Guid> KycForm(HttpClient admin, Esb esb, Guid ws, string key)
    {
        var connection = "esb-" + key;
        await admin.PostJson("/api/process-connections", new { name = connection, title = "گذرگاه آزمایشی", baseUrl = $"http://127.0.0.1:{esb.Port}/esb", authType = "none" });
        return await FormsKit.Form(admin, ws, key, $$$"""
            {"components":[{"type":"text","key":"nationalCode","label":"کد ملی"},{"type":"text","key":"mobile","label":"همراه"},
              {"type":"text","key":"note","label":"یادداشت"}],
             "settings":{"inquiries":[
               {"key":"shahkar","label":"شاهکار","connection":"{{{connection}}}","path":"shahkar?code={{nationalCode}}&mobile={{mobile}}",
                "okIf":"response.body.matched == true","message":"کد ملی با شمارهٔ همراه هم‌خوان نیست.","field":"mobile","timeoutSeconds":5}]}}
            """);
    }

    private Task<string?> Stored(string recordId, string field) =>
        app.Database.Db.Scalar<string?>("select data->>@field from forms.records where id = @id", new { id = Guid.Parse(recordId), field });

    /// <summary>The modes of the audited inquiries of a form, in order.</summary>
    private async Task<string[]> InquiryModes(string formKey) =>
        [.. await app.Database.Db.Query<string>(
            "select details->>'mode' from core.audit_log where action = 'record.inquiry' and details->>'form' = @formKey order by id", new { formKey })];

    [DbFact]
    public async Task AnInlineEditABoardMoveAndABulkChangeMakeTheInquiriesTheyNeed()
    {
        await using var esb = await Esb.Start();
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "inp" + t);
        var formId = await KycForm(admin, esb, ws, "kyp-" + t);
        var record = Id(await FormsKit.Create(admin, formId, new { nationalCode = "XQ01", mobile = "MOB-A" }));
        esb.Take();

        // a PATCH (an inline edit; a board, calendar or timeline move is the same request) of a field the inquiry sends asks it
        // first, outside the save's transaction: its refusal keeps the record as it was, with the inquiry's message beside its field
        var refused = await admin.PatchAsJsonAsync($"/api/forms/{formId}/records/{record}", new { set = new { nationalCode = "XQ02" }, expectedVersion = 1 });
        Assert.Equal(Mismatch, First(await Refused(refused), "mobile"));
        Assert.Equal(["shahkar XQ02 MOB-A"], esb.Take());
        Assert.Equal("XQ01", await Stored(record, "nationalCode"));

        // one it accepts is saved; a change of a field no inquiry reads asks nothing
        var moved = await (await admin.PatchAsJsonAsync($"/api/forms/{formId}/records/{record}", new { set = new { mobile = "MOB-B" }, expectedVersion = 1 })).Json();
        Assert.Equal(2, moved["version"]!.GetValue<int>());
        Assert.Equal(["shahkar XQ01 MOB-B"], esb.Take());
        var noted = await (await admin.PatchAsJsonAsync($"/api/forms/{formId}/records/{record}", new { set = new { note = "یادداشت" }, expectedVersion = 2 })).Json();
        Assert.Equal(3, noted["version"]!.GetValue<int>());
        Assert.Empty(esb.Take());

        // a bulk change takes each record's own path: the inquiry refuses it there too, its message the record's reason
        var bulk = (await admin.PostJson($"/api/forms/{formId}/records/bulk", new
        {
            action = "set",
            records = new[] { new { id = Guid.Parse(record), version = 3 } },
            set = new { nationalCode = "XQ02" },
        }))["id"]!.GetValue<string>();
        var until = DateTime.UtcNow.AddSeconds(30);
        JsonNode summary;
        do
        {
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Engine);
            await Task.Delay(100);
            summary = await admin.GetJson($"/api/forms/{formId}/records/bulk/{bulk}");
        } while (summary["status"]!.GetValue<string>() is "queued" or "running" && DateTime.UtcNow < until);
        Assert.Equal(1, summary["failed"]!.GetValue<int>());
        var item = (await admin.GetJson($"/api/forms/{formId}/records/bulk/{bulk}/items"))["items"]![0]!;
        Assert.Equal("failed", item["status"]!.GetValue<string>());
        Assert.Equal(Mismatch, item["message"]!.GetValue<string>());
        Assert.Equal(["shahkar XQ02 MOB-B"], esb.Take());
        Assert.Equal("XQ01", await Stored(record, "nationalCode"));

        // every call is audited as made by a save
        Assert.Equal(["save", "save", "save", "save"], await InquiryModes("kyp-" + t));
    }

    [DbFact]
    public async Task AProcessStartFormAndTaskFormMakeTheirInquiries()
    {
        await using var esb = await Esb.Start();
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "inf" + t);
        var formKey = "kyf-" + t;
        await KycForm(admin, esb, ws, formKey);
        var officerName = "inq_officer_" + t;
        var officerId = await app.CreateUser(officerName);
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key = "kyc" + t, name = "احراز هویت" }))["id"]!.GetValue<Guid>();
        await admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key = formKey } })}}{{B.User("review", new { assignment = B.ToUser(officerId), form = new { key = formKey } }, "بررسی")}}{{B.End()}}{{B.Flows("start", "review", "end")}}
                """),
        });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        esb.Take();

        // the start form asks the inquiry before the case starts: refused, no case starts
        var refused = await admin.PostAsJsonAsync($"/api/processes/{processId}/start", new { data = new { nationalCode = "XQ02", mobile = "MOB-A" } });
        Assert.Equal(Mismatch, First(await Refused(refused), "mobile"));
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.instances where process_id = @processId", new { processId }));
        var caseId = (await admin.PostJson($"/api/processes/{processId}/start", new { data = new { nationalCode = "XQ01", mobile = "MOB-A" } }))["instanceId"]!.GetValue<Guid>();
        Assert.Equal(["shahkar XQ02 MOB-A", "shahkar XQ01 MOB-A"], esb.Take());

        // the step's form changes the case's record: a code the inquiry refuses keeps the task open and the record as it was
        var officer = await app.Login(officerName);
        var task = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @caseId and node_id = 'review'", new { caseId });
        var record = (await app.Database.Db.Scalar<Guid>("select record_id from bpm.instances where id = @caseId", new { caseId })).ToString();
        var wrong = await officer.PostAsJsonAsync($"/api/tasks/{task}/complete", new { data = new { nationalCode = "XQ02", mobile = "MOB-A" } });
        Assert.Equal(Mismatch, First(await Refused(wrong), "mobile"));
        Assert.Equal("open", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @task", new { task }));
        Assert.Equal("XQ01", await Stored(record, "nationalCode"));
        await officer.PostJson($"/api/tasks/{task}/complete", new { data = new { nationalCode = "XQ01", mobile = "MOB-C" } });
        Assert.Equal(["shahkar XQ02 MOB-A", "shahkar XQ01 MOB-C"], esb.Take());
        Assert.Equal("MOB-C", await Stored(record, "mobile"));
        Assert.Equal(["process", "process", "process", "process"], await InquiryModes(formKey));
    }

    [DbFact]
    public async Task APersonsSaveThatCannotMakeTheInquiryItNeedsIsRefused()
    {
        await using var esb = await Esb.Start();
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "inr" + t);
        var formId = await KycForm(admin, esb, ws, "kyr-" + t);
        var record = Guid.Parse(Id(await FormsKit.Create(admin, formId, new { nationalCode = "XQ01", mobile = "MOB-A" })));
        var clerkName = "inq_clerk_" + t;
        var clerkId = await app.CreateUser(clerkName);
        esb.Take();

        // a person's save inside a transaction of its own, without the run of its inquiries (automation run as its author):
        // nothing is stored that the inquiry was not asked about, whatever the value
        var forms = app.Services.GetRequiredService<IFormRecords>();
        var db = app.Services.GetRequiredService<Db>();
        var who = UserContext.For(new SessionUser(clerkId, clerkName, clerkName, null, false, true, false, "test"));
        foreach (var (id, data) in new (Guid?, object)[]
                 {
                     (record, new { nationalCode = "XQ02", mobile = "MOB-A" }), (record, new { nationalCode = "XQ11", mobile = "MOB-A" }),
                     (null, new { nationalCode = "XQ01", mobile = "MOB-A" }),
                 })
        {
            var e = await Assert.ThrowsAsync<ApiException>(() => db.Tx((c, tx) =>
                forms.Save(tx, who, formId, 1, id, JsonSerializer.SerializeToNode(data)!.AsObject(), new RecordSaveOptions(SkipPermissionCheck: true))));
            Assert.Equal(422, e.Status);
            Assert.Equal("این تغییر استعلام «شاهکار» لازم دارد؛ از صفحهٔ رکورد ثبت کنید.", e.Errors!["mobile"][0]);
        }
        Assert.Empty(esb.Take());
        Assert.Equal("XQ01", await Stored(record.ToString(), "nationalCode"));

        // a change of a field no inquiry reads is saved; the system's own saves (service tasks, automation run as the system)
        // make none
        await db.Tx((c, tx) => forms.Save(tx, who, formId, 1, record, new JsonObject { ["nationalCode"] = "XQ01", ["mobile"] = "MOB-A", ["note"] = "x" },
            new RecordSaveOptions(SkipPermissionCheck: true)));
        await db.Tx((c, tx) => forms.Save(tx, UserContext.System(), formId, 1, record, new JsonObject { ["nationalCode"] = "XQ21", ["mobile"] = "MOB-A" },
            new RecordSaveOptions()));
        Assert.Equal("XQ21", await Stored(record.ToString(), "nationalCode"));
        Assert.Empty(esb.Take());
    }

    [DbFact]
    public async Task AnImportMakesTheInquiriesOfItsRowsAndKeepsOutWhatTheyRefuse()
    {
        await using var esb = await Esb.Start();
        var admin = await Admin();
        var t = Tag();
        var ws = await FormsKit.Workspace(admin, "ini" + t);
        var formKey = "kyi-" + t;
        var formId = await KycForm(admin, esb, ws, formKey);
        var clerkName = "inq_importer_" + t;
        var clerkId = await app.CreateUser(clerkName);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), clerkId, BuiltinLevels.ContributeLevel.Id);
        var clerk = await app.Login(clerkName);
        var blob = await FormsKit.Upload(clerk, "kyc.csv",
            System.Text.Encoding.UTF8.GetBytes("کد ملی,همراه,یادداشت\nXQ01,MOB-A,یک\nXQ02,MOB-A,دو\nXQ21,MOB-C,سه\n"), "text/csv");
        string[] calls = ["shahkar XQ01 MOB-A", "shahkar XQ02 MOB-A", "shahkar XQ21 MOB-C"];

        // the check asks each row's inquiry (outside the import's transaction) and fails the row it refuses with its message
        var check = await clerk.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = false, skipInvalid = true });
        Assert.Equal(2, check["valid"]!.GetValue<int>());
        var error = Assert.Single(check["errors"]!.AsArray())!;
        Assert.Equal(3, error["row"]!.GetValue<int>());
        Assert.Equal(Mismatch, error["errors"]!["mobile"]!.GetValue<string>());
        Assert.Equal(calls, esb.Take().Order());

        // the import asks them again and imports only the rows they accept
        var done = await clerk.PostJson($"/api/forms/{formId}/import", new { blobId = blob, commit = true, skipInvalid = true });
        Assert.Equal(2, done["imported"]!.GetValue<int>());
        Assert.Equal(Mismatch, Assert.Single(done["errors"]!.AsArray())!["errors"]!["mobile"]!.GetValue<string>());
        Assert.Equal(calls, esb.Take().Order());
        Assert.Equal(["XQ01", "XQ21"], await app.Database.Db.Query<string>(
            "select data->>'nationalCode' from forms.records where form_id = @formId and deleted_at is null order by 1", new { formId }));
        Assert.Equal(["import-check", "import-check", "import-check", "import", "import", "import"], await InquiryModes(formKey));

        // an import whose time for inquiries is over asks nothing more: its rows that need one fail, naming it
        var excel = app.Services.GetRequiredService<Raval.Modules.Forms.Services.ExcelIo>();
        var form = (await app.Services.GetRequiredService<Raval.Modules.Forms.Services.FormStore>().Get(formId))!;
        var who = UserContext.For(new SessionUser(clerkId, clerkName, clerkName, null, false, true, false, "test"));
        var late = await excel.Import(who, form, new Raval.Modules.Forms.Services.ImportInput(blob, null, true, true), TimeSpan.Zero);
        Assert.Equal(0, late["imported"]!.GetValue<int>());
        Assert.All(late["errors"]!.AsArray(), e => Assert.Equal(Raval.Modules.Forms.Services.ExcelIo.InquiryLate("شاهکار"), e!["errors"]!["mobile"]!.GetValue<string>()));
        Assert.Equal(3, late["errors"]!.AsArray().Count);
        Assert.Empty(esb.Take());
    }
}
