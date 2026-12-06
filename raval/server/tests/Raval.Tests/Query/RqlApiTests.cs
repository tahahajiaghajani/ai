using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Ai;
using Raval.Core.Access;
using Raval.Modules.Reports;
using Raval.Tests.Core;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Query;

/// <summary>
/// RQL end to end: the records list/query endpoints (narrowing only what the person can read), the report query, and
/// /api/query/rql/{fields,parse,translate} with the fake AI (prompt contents, retry with the parser's errors, 503/429).
/// </summary>
public class RqlApiTests(TestApp app) : IClassFixture<TestApp>
{
    private const string LoanSchema = """
        {"components":[
          {"type":"text","key":"fullName","label":"نام و نام خانوادگی","required":true},
          {"type":"currency","key":"amount","label":"مبلغ","required":true},
          {"type":"select","key":"status","label":"وضعیت","options":[
            {"value":"registered","label":"ثبت‌شده"},{"value":"reviewing","label":"در حال بررسی"},{"value":"approved","label":"تأییدشده"}]},
          {"type":"select","key":"branch","label":"شعبه","options":[{"value":"thr","label":"تهران"},{"value":"shz","label":"شیراز"}]},
          {"type":"date","key":"dueDate","label":"سررسید"},
          {"type":"text","key":"income","label":"درآمد","sensitive":true},
          {"type":"select","key":"risk","label":"ریسک","sensitive":true,"options":[{"value":"low","label":"ریسک پایین محرمانه"}]}
        ]}
        """;

    private sealed record Setup(HttpClient Admin, HttpClient Clerk, HttpClient Outsider, Guid AdminId, Guid ClerkId, Guid FormId, Guid Workspace);

    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        var adminId = await app.CreateUser("rql_admin", admin: true, displayName: "مدیر سامانه");
        var clerkId = await app.CreateUser("rql_clerk", displayName: "کارمند شعبهٔ تهران");
        await app.CreateUser("rql_out");
        await FormsKit.SetAttributes(app, clerkId, """{"branch":"thr"}""");
        var admin = await app.Login("rql_admin");
        var ws = await FormsKit.Workspace(admin, "rqlws");
        var formId = await FormsKit.Form(admin, ws, "rqloan", LoanSchema);
        // the clerk reads only the records of their branch
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), clerkId, BuiltinLevels.ReadLevel.Id,
            """{"field":"branch","op":"eq","ref":"user.attributes.branch"}""");
        foreach (var (name, amount, status, branch, due) in new[]
                 {
                     ("علی رضایی", 750_000_000L, "registered", "thr", "2026-11-30"),
                     ("مریم احمدی", 600_000_000L, "reviewing", "shz", "2026-10-01"),
                     ("رضا کریمی", 900_000_000L, "approved", "thr", "2026-12-20"),
                     ("سارا محمدی", 100_000_000L, "registered", "thr", "2026-09-15"),
                 })
            await FormsKit.Create(admin, formId, new { fullName = name, amount, status, branch, dueDate = due, income = "۵۰ میلیون", risk = "low" });
        var setup = new Setup(admin, await app.Login("rql_clerk"), await app.Login("rql_out"), adminId, clerkId, formId, ws);
        Setups[app] = setup;
        return setup;
    }

    private static long Total(JsonNode list) => list["total"]!.GetValue<long>();
    private static List<string> Names(JsonNode list) => list["items"]!.AsArray().Select(i => i!["data"]!["fullName"]!.GetValue<string>()).ToList();

    [DbFact]
    public async Task RecordsQueryNarrowsWithRqlInPersianOrEnglish()
    {
        var s = await Init();
        var fa = await FormsKit.List(s.Admin, s.FormId, new { rql = "مبلغ > 500,000,000 و وضعیت در («ثبت‌شده», «در حال بررسی») مرتب بر اساس مبلغ نزولی" });
        var en = await FormsKit.List(s.Admin, s.FormId, new { rql = "amount > 500000000 AND status IN (\"ثبت‌شده\", \"در حال بررسی\") ORDER BY amount DESC" });
        Assert.Equal(["علی رضایی", "مریم احمدی"], Names(fa));
        Assert.Equal(Names(fa), Names(en));

        // AND-ed with the other filters; ORDER BY replaces the sort parameter
        var both = await FormsKit.List(s.Admin, s.FormId, new
        {
            rql = "amount >= 100000000 ORDER BY amount ASC",
            sort = "amount:desc",
            filter = JsonNode.Parse("""{"field":"branch","op":"eq","value":"thr"}"""),
        });
        Assert.Equal(["سارا محمدی", "علی رضایی", "رضا کریمی"], Names(both));

        // the GET list takes it as a query parameter; dates are Jalali
        var due = await s.Admin.GetJson($"/api/forms/{s.FormId}/records?rql={Uri.EscapeDataString("سررسید >= 1405/09/01 ORDER BY dueDate")}");
        Assert.Equal(["علی رضایی", "رضا کریمی"], Names(due));
    }

    [DbFact]
    public async Task WrongRqlIsA400WithPersianMessagesAndPositions()
    {
        var s = await Init();
        var r = await s.Admin.PostAsJsonAsync($"/api/forms/{s.FormId}/records/query", new { rql = "شعبه = «تهران» و مبلع > 5" });
        Assert.Equal(400, (int)r.StatusCode);
        var body = await FormsKit.ErrorBody(r);
        Assert.Equal("rql_invalid", body["code"]!.GetValue<string>());
        Assert.Equal("فیلد «مبلع» شناخته نیست؛ منظورتان «مبلغ» است؟", body["errors"]!["rql"]![0]!.GetValue<string>());
        var position = body["extra"]!["rql"]![0]!;
        Assert.Equal(17, position["start"]!.GetValue<int>());
        Assert.Equal(21, position["end"]!.GetValue<int>());
        Assert.Equal(400, await s.Admin.GetAsync($"/api/forms/{s.FormId}/export?rql={Uri.EscapeDataString("amount >")}").Status());
    }

    /// <summary>Numbers and dates beyond what RQL reads are a Persian 400 at the value on every endpoint, never a 500.</summary>
    [DbTheory]
    [InlineData("amount = 79228162514264337593543950336", "عدد «79228162514264337593543950336» بیش از اندازه بزرگ یا پررقم است (حداکثر ۱۵ رقم معنادار).")]
    [InlineData("سررسید >= startOfYear(-1500)", "تاریخ «startOfYear(-1500)» بیش از حد دور است.")]
    [InlineData("سررسید < -20000m", "تاریخ «-20000m» بیش از حد دور است.")]
    public async Task OutOfRangeValuesAreAPersian400(string rql, string message)
    {
        var s = await Init();
        var list = await s.Admin.PostAsJsonAsync($"/api/forms/{s.FormId}/records/query", new { rql });
        Assert.Equal(400, (int)list.StatusCode);
        Assert.Equal(message, (await FormsKit.ErrorBody(list))["errors"]!["rql"]![0]!.GetValue<string>());
        Assert.Equal(400, await s.Admin.GetAsync($"/api/forms/{s.FormId}/export?rql={Uri.EscapeDataString(rql)}").Status());
        var parsed = await s.Admin.PostJson("/api/query/rql/parse", new { text = rql, formId = s.FormId });
        Assert.Equal(message, parsed["errors"]![0]!["message"]!.GetValue<string>());
        app.Services.GetRequiredService<Catalog>().Invalidate();
        var spec = new { dataset = "form:rqloan", measures = new[] { new { agg = "count" } } };
        var report = await s.Admin.PostAsJsonAsync("/api/reports/query", new { spec, rql = rql.Replace("سررسید", "dueDate") });
        Assert.Equal(400, (int)report.StatusCode);
    }

    [DbFact]
    public async Task RqlNeverBypassesRowSecurityOrSensitiveFields()
    {
        var s = await Init();
        Assert.Equal(3, Total(await FormsKit.List(s.Clerk, s.FormId)));
        // a Shiraz record exists, but the clerk's row filter keeps it out whatever the text says
        Assert.Equal(0, Total(await FormsKit.List(s.Clerk, s.FormId, new { rql = "branch = «شیراز»" })));
        Assert.Equal(3, Total(await FormsKit.List(s.Clerk, s.FormId, new { rql = "amount > 0 OR branch = shz OR branch IS EMPTY" })));
        Assert.Equal(2, Total(await FormsKit.List(s.Clerk, s.FormId, new { rql = "fullName ~ «رضا»" })));
        // no probing of sensitive values without ViewSensitive (the admin may)
        var r = await s.Clerk.PostAsJsonAsync($"/api/forms/{s.FormId}/records/query", new { rql = "income ~ «۵۰»" });
        Assert.Equal(400, (int)r.StatusCode);
        Assert.Equal("جستجو روی «درآمد» برای شما مجاز نیست.", (await FormsKit.ErrorBody(r))["errors"]!["rql"]![0]!.GetValue<string>());
        Assert.Equal(4, Total(await FormsKit.List(s.Admin, s.FormId, new { rql = "income ~ «۵۰»" })));
        Assert.Equal(404, await s.Outsider.PostAsJsonAsync($"/api/forms/{s.FormId}/records/query", new { rql = "amount > 0" }).Status());
    }

    [DbFact]
    public async Task ParseEndpointGivesConditionSortErrorsAndText()
    {
        var s = await Init();
        var ok = await s.Admin.PostJson("/api/query/rql/parse", new { text = "amount > 500,000,000 AND status IN (\"ثبت‌شده\") ORDER BY amount DESC", formId = s.FormId });
        Assert.Equal("""{"all":[{"field":"amount","op":"gt","value":500000000},{"field":"status","op":"in","value":["registered"]}]}""", ok["condition"]!.ToJsonString());
        Assert.Equal("desc", ok["sort"]![0]!["dir"]!.GetValue<string>());
        Assert.Empty(ok["errors"]!.AsArray());
        Assert.Equal("مبلغ > 500000000 AND وضعیت IN («ثبت‌شده») ORDER BY مبلغ DESC", ok["text"]!.GetValue<string>());

        var fa = await s.Admin.PostJson("/api/query/rql/parse", new { text = "مبلغ > ۵ و شعبه = تهران", formId = s.FormId });
        Assert.Equal("مبلغ > 5 و شعبه = «تهران»", fa["text"]!.GetValue<string>());

        var bad = await s.Admin.PostJson("/api/query/rql/parse", new { text = "مبلع > 5", formId = s.FormId });
        Assert.Null(bad["condition"]);
        Assert.Equal(0, bad["errors"]![0]!["start"]!.GetValue<int>());
        Assert.Equal(4, bad["errors"]![0]!["end"]!.GetValue<int>());

        // people are written by name: the directory gives the id, the text keeps the name
        var named = await s.Admin.PostJson("/api/query/rql/parse", new { text = "ثبت‌کننده = «مدیر سامانه»", formId = s.FormId });
        Assert.Equal("$createdBy", named["condition"]!["field"]!.GetValue<string>());
        Assert.Equal(s.AdminId.ToString(), named["condition"]!["value"]!.GetValue<string>());
        Assert.Equal("ثبت‌کننده = «مدیر سامانه»", named["text"]!.GetValue<string>());
        var unknown = await s.Admin.PostJson("/api/query/rql/parse", new { text = "ثبت‌کننده = «کسی دیگر»", formId = s.FormId });
        Assert.Equal("کاربر «کسی دیگر» پیدا نشد.", unknown["errors"]![0]!["message"]!.GetValue<string>());
        // by default everyone may browse the directory (seeded «کاربر سازمان» level), usernames win over display names
        var clerk = await s.Clerk.PostJson("/api/query/rql/parse", new { text = "ثبت‌کننده = rql_admin", formId = s.FormId });
        Assert.Equal(s.AdminId.ToString(), clerk["condition"]!["value"]!.GetValue<string>());
        Assert.Equal("ثبت‌کننده = «rql_admin»", clerk["text"]!.GetValue<string>());
        // units by code or name (a label of several words needs no quotes)
        foreach (var text in new[] { "واحد ثبت‌کننده = root", "واحد ثبت‌کننده در («سازمان»)" })
        {
            var unit = await s.Admin.PostJson("/api/query/rql/parse", new { text, formId = s.FormId });
            Assert.Empty(unit["errors"]!.AsArray());
            Assert.Contains(Raval.Core.Seed.Seeder.RootOrgUnit.ToString(), unit["condition"]!.ToJsonString());
        }

        Assert.Equal(404, await s.Outsider.PostAsJsonAsync("/api/query/rql/parse", new { text = "amount > 1", formId = s.FormId }).Status());
        Assert.Equal(400, await s.Admin.PostAsJsonAsync("/api/query/rql/parse", new { text = "amount > 1" }).Status());
    }

    [DbFact]
    public async Task FieldsEndpointListsWhatThePersonMayFilter()
    {
        var s = await Init();
        var fields = (await s.Clerk.GetJson($"/api/query/rql/fields?formId={s.FormId}")).AsArray();
        var income = fields.Single(f => f!["key"]!.GetValue<string>() == "income")!;
        Assert.False(income["filterable"]!.GetValue<bool>());
        Assert.True(income["sensitive"]!.GetValue<bool>());
        var status = fields.Single(f => f!["key"]!.GetValue<string>() == "$status")!;
        Assert.Equal("choice", status["family"]!.GetValue<string>());
        Assert.Contains(status["options"]!.AsArray(), o => o!["label"]!.GetValue<string>() == "ثبت‌شده");
        Assert.True((await s.Admin.GetJson($"/api/query/rql/fields?formId={s.FormId}")).AsArray()
            .Single(f => f!["key"]!.GetValue<string>() == "income")!["filterable"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task TranslationPromptHasFieldsAndOptionsButNoValuesAndNoSensitiveFields()
    {
        var s = await Init();
        app.Ai.Requests.Clear();
        app.Ai.Responder = _ => """{"rql": "amount > 500000000 AND status IN («ثبت‌شده») ORDER BY $createdAt DESC"}""";
        try
        {
            var r = await s.Admin.PostJson("/api/query/rql/translate", new { question = "درخواست‌های بالای ۵۰۰ میلیون ثبت‌شده، جدیدترها اول", formId = s.FormId });
            Assert.Equal("amount > 500000000 AND status IN («ثبت‌شده») ORDER BY $createdAt DESC", r["rql"]!.GetValue<string>());
            Assert.Equal("amount", r["condition"]!["all"]![0]!["field"]!.GetValue<string>());
            Assert.Empty(r["errors"]!.AsArray());
            var request = Assert.Single(app.Ai.Requests);
            Assert.NotNull(request.JsonSchema);
            var prompt = string.Join("\n", request.Messages.Select(m => m.Content));
            Assert.Contains("amount | مبلغ | عدد", prompt);
            Assert.DoesNotContain('\r', prompt); // the same lines from the Windows service
            Assert.Contains("«در حال بررسی»", prompt);
            Assert.Contains("«تهران»", prompt);
            // never record values, never a sensitive field (not even its options)
            foreach (var value in new[] { "علی رضایی", "750000000", "۵۰ میلیون", "income", "درآمد", "ریسک پایین محرمانه", "risk" })
                Assert.DoesNotContain(value, prompt);
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task TranslationRetriesOnceWithTheParserErrors()
    {
        var s = await Init();
        app.Ai.Requests.Clear();
        var answers = new Queue<string>(["""{"rql": "مبلع > 5"}""", """{"rql": "مبلغ > 5"}"""]);
        app.Ai.Responder = _ => answers.Dequeue();
        try
        {
            var r = await s.Admin.PostJson("/api/query/rql/translate", new { question = "مبلغ بیشتر از ۵", formId = s.FormId });
            Assert.Equal("مبلغ > 5", r["rql"]!.GetValue<string>());
            Assert.Empty(r["errors"]!.AsArray());
            Assert.Equal(2, app.Ai.Requests.Count);
            Assert.Contains("فیلد «مبلع» شناخته نیست", app.Ai.Requests[1].Messages[^1].Content);

            // still wrong after the retry: the errors come back for the person to fix by hand
            app.Ai.Responder = _ => """{"rql": "رنگ = «قرمز»"}""";
            var wrong = await s.Admin.PostJson("/api/query/rql/translate", new { question = "قرمزها", formId = s.FormId });
            Assert.Null(wrong["condition"]);
            Assert.NotEmpty(wrong["errors"]!.AsArray());
        }
        finally { app.Ai.Responder = null; }
    }

    /// <summary>The retry's parser messages never name a sensitive field: no «did you mean «درآمد»», no «not allowed for you»
    /// — for a clerk who may not search it and for an administrator who may (it is never described to the model).</summary>
    [DbFact]
    public async Task TheTranslationRetryNeverNamesASensitiveField()
    {
        var s = await Init();
        foreach (var (client, first) in new[] { (s.Clerk, "incom > 5"), (s.Clerk, "income > 5"), (s.Admin, "incom > 5"), (s.Admin, "rsk = «x»") })
        {
            app.Ai.Requests.Clear();
            var answers = new Queue<string>([$$"""{"rql": "{{first}}"}""", """{"rql": "amount > 5"}"""]);
            app.Ai.Responder = _ => answers.Dequeue();
            try
            {
                var r = await client.PostJson("/api/query/rql/translate", new { question = "درآمد بیشتر از ۵", formId = s.FormId });
                Assert.Equal("amount > 5", r["rql"]!.GetValue<string>());
                Assert.Equal(2, app.Ai.Requests.Count);
                var retry = app.Ai.Requests[1].Messages[^1].Content;
                Assert.DoesNotContain("درآمد", retry);
                Assert.DoesNotContain("ریسک", retry);
                Assert.DoesNotContain("مجاز نیست", retry);
                Assert.Contains("شناخته نیست", retry);
            }
            finally { app.Ai.Responder = null; }
        }
    }

    [DbFact]
    public async Task TranslationDegradesWhenAiIsUnavailableOrBusy()
    {
        var s = await Init();
        app.Ai.Available = false;
        try
        {
            var r = await s.Admin.PostAsJsonAsync("/api/query/rql/translate", new { question = "مبلغ بیشتر از ۵", formId = s.FormId });
            Assert.Equal(503, (int)r.StatusCode);
            Assert.Equal("ai_unavailable", (await FormsKit.ErrorBody(r))["code"]!.GetValue<string>());
        }
        finally { app.Ai.Available = true; }
        app.Ai.Responder = _ => throw new AiBusyException(7);
        try
        {
            var r = await s.Admin.PostAsJsonAsync("/api/query/rql/translate", new { question = "مبلغ بیشتر از ۵", formId = s.FormId });
            Assert.Equal(429, (int)r.StatusCode);
            Assert.Equal("7", r.Headers.RetryAfter?.ToString());
        }
        finally { app.Ai.Responder = null; }
        // the manual path keeps working
        Assert.Equal(3, Total(await FormsKit.List(s.Admin, s.FormId, new { rql = "amount > 500000000" })));
    }

    [DbFact]
    public async Task ReportQueryAcceptsRqlForFormDatasets()
    {
        var s = await Init();
        app.Services.GetRequiredService<Catalog>().Invalidate();
        var spec = new { dataset = "form:rqloan", measures = new[] { new { agg = "count" } }, dimensions = new[] { new { field = "branch" } } };
        var all = await s.Admin.PostJson("/api/reports/query", new { spec });
        Assert.Equal(4, all["result"]!["totals"]!["m0"]!.GetValue<long>());
        var big = await s.Admin.PostJson("/api/reports/query", new { spec, rql = "مبلغ > 500,000,000 و وضعیت در («ثبت‌شده», «در حال بررسی»)" });
        Assert.Equal(2, big["result"]!["totals"]!["m0"]!.GetValue<long>());
        Assert.Equal("all", big["spec"]!["filters"]!.AsObject().Single().Key);

        // the clerk's row security applies to reports as well
        var clerk = await s.Clerk.PostJson("/api/reports/query", new { spec, rql = "branch = «شیراز»" });
        Assert.Equal(0, clerk["result"]!["totals"]!["m0"]!.GetValue<long>());

        var bad = await s.Admin.PostAsJsonAsync("/api/reports/query", new { spec, rql = "branch = «مشهد»" });
        Assert.Equal(400, (int)bad.StatusCode);
        Assert.Equal("«مشهد» از گزینه‌های «شعبه» نیست.", (await FormsKit.ErrorBody(bad))["errors"]!["rql"]![0]!.GetValue<string>());
        var parsed = await s.Admin.PostJson("/api/query/rql/parse", new { text = "amount > 5 ORDER BY branch DESC", datasetKey = "form:rqloan" });
        Assert.Empty(parsed["errors"]!.AsArray());
    }
}
