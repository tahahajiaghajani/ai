using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// A field hidden from a person, or sensitive, in the form version older records were saved under stays hidden or masked on
/// those records after a newer version lifts it (lists show each record by its own version and the current one). Filters,
/// RQL, sorts, groups and suggestions must not reveal it either: on those records the field reads as empty.
/// </summary>
public class RecordQueryVersionTests(TestApp app) : IClassFixture<TestApp>
{
    // one signed-in administrator per fixture: sign-ins are rate-limited and the tests of a class share the app
    private static readonly Dictionary<TestApp, HttpClient> Admins = [];

    private async Task<HttpClient> Admin()
    {
        if (Admins.TryGetValue(app, out var signedIn)) return signedIn;
        await app.CreateUser("ver_q_admin", admin: true);
        return Admins[app] = await app.Login("ver_q_admin");
    }

    private static List<string> Names(JsonNode list) => list["items"]!.AsArray().Select(i => i!["data"]!["fullName"]!.GetValue<string>()).ToList();

    private static async Task<List<string>> Query(HttpClient c, Guid formId, object query)
    {
        var r = await c.PostAsJsonAsync($"/api/forms/{formId}/records/query", query);
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, body);
        return Names(JsonNode.Parse(body)!);
    }

    /// <summary>Version 1 protects the salary (<paramref name="protect"/> gives the field's extra JSON for the clerk's id) and
    /// holds «الف» (100,000,000) and «ب» (900,000,000); version 2 lifts it and holds «ج» (700,000,000).</summary>
    private async Task<(HttpClient Admin, Guid FormId, HttpClient Clerk, Guid ClerkId, string B)> Setup(string key, Func<Guid, string> protect)
    {
        var admin = await Admin();
        var clerkId = await app.CreateUser(key + "_clerk");
        var ws = await FormsKit.Workspace(admin, key + "ws");
        string Schema(string extra) => $$"""
            {"components":[
              {"type":"text","key":"fullName","label":"نام"},
              {"type":"currency","key":"salary","label":"حقوق"{{extra}}}
            ]}
            """;
        var formId = await FormsKit.Form(admin, ws, key + "-loans", Schema(protect(clerkId)));
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), clerkId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Create(admin, formId, new { fullName = "الف", salary = 100_000_000 });
        var b = (await FormsKit.Create(admin, formId, new { fullName = "ب", salary = 900_000_000 }))["id"]!.GetValue<string>();
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = JsonNode.Parse(Schema("")), rev });
        await admin.PostJson($"/api/forms/{formId}/publish", new { note = "نسخهٔ دوم" });
        await FormsKit.Create(admin, formId, new { fullName = "ج", salary = 700_000_000 });
        return (admin, formId, await app.Login(key + "_clerk"), clerkId, b);
    }

    /// <summary>Nothing the clerk asks singles out «الف» or «ب» by the salary the list does not show them.</summary>
    private static async Task NoProbing(HttpClient clerk, Guid formId)
    {
        Assert.Equal(["ج"], await Query(clerk, formId, new { rql = "salary > 500000000" }));
        Assert.Empty(await Query(clerk, formId, new { rql = "حقوق < 500,000,000" }));
        Assert.Equal(["ج"], await Query(clerk, formId, new { filter = JsonNode.Parse("""{"field":"salary","op":"gt","value":500000000}""") }));
        Assert.Empty(await Query(clerk, formId, new { filter = JsonNode.Parse("""{"field":"salary","op":"eq","value":900000000}""") }));
        // on version 1 records the salary reads as empty, as the list shows it to the clerk
        Assert.Equal(["ب", "الف"], await Query(clerk, formId, new { rql = "salary IS EMPTY" }));
        Assert.Equal(["ب", "الف"], await Query(clerk, formId, new { rql = "NOT salary > 500000000" }));
        // neither the order (ORDER BY, the sort parameter) nor the group counts follow the values the list does not show
        Assert.Equal(["ج", "ب", "الف"], await Query(clerk, formId, new { rql = "ORDER BY salary DESC" }));
        Assert.Equal(["ج", "ب", "الف"], await Query(clerk, formId, new { rql = "ORDER BY salary ASC" }));
        Assert.Equal(["ج", "ب", "الف"], await Query(clerk, formId, new { sort = "salary:asc" }));
        var grouped = await FormsKit.List(clerk, formId, new { groupBy = "salary" });
        var groups = grouped["groups"]!.AsArray().Select(g => (g!["value"]?.GetValue<string>(), g["count"]!.GetValue<long>())).ToList();
        Assert.Equal(new List<(string?, long)> { ("700000000", 1), (null, 2) }, groups);
        // nor do suggestions of values
        var suggested = (await clerk.GetJson($"/api/forms/{formId}/suggest?field=salary")).AsArray().Select(s => s!["value"]!.GetValue<string>()).ToList();
        Assert.Equal(["700000000"], suggested);
    }

    [DbFact]
    public async Task AFieldHiddenInTheVersionOfOlderRecordsCannotBeProbed()
    {
        var (_, formId, clerk, _, _) = await Setup("hv", id => $$""","access":{"hiddenFor":[{"type":"user","id":"{{id}}","name":"clerk"}]}""");
        var items = (await FormsKit.List(clerk, formId))["items"]!.AsArray();
        Assert.Equal(["ج", "ب", "الف"], items.Select(i => i!["data"]!["fullName"]!.GetValue<string>()));
        Assert.Null(items[1]!["data"]!["salary"]);
        Assert.Null(items[2]!["data"]!["salary"]);
        Assert.Equal(700_000_000, items[0]!["data"]!["salary"]!.GetValue<long>());
        await NoProbing(clerk, formId);
    }

    [DbFact]
    public async Task AFieldSensitiveInTheVersionOfOlderRecordsCannotBeProbed()
    {
        var (admin, formId, clerk, _, b) = await Setup("sv", _ => ""","sensitive":true""");
        var items = (await FormsKit.List(clerk, formId))["items"]!.AsArray();
        Assert.Equal("••••0000", items[1]!["data"]!["salary"]!.GetValue<string>());
        Assert.Equal(["salary"], items[1]!["masked"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Equal(700_000_000, items[0]!["data"]!["salary"]!.GetValue<long>());
        await NoProbing(clerk, formId);

        // ViewSensitive on the form does not reach «ب» once it has its own permissions without it: the officer sees its
        // salary masked, so it takes no part in filters, sorts or groups over the salary either
        var officerId = await app.CreateUser("sv_officer");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), officerId, BuiltinLevels.FullControl.Id);
        var sid = (await admin.PostJson($"/api/forms/{formId}/records/{b}/securable", new { }))["securableId"]!.GetValue<string>();
        await admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = false });
        await FormsKit.Grant(admin, Guid.Parse(sid), officerId, BuiltinLevels.ReadLevel.Id);
        var officer = await app.Login("sv_officer");
        var seen = (await FormsKit.List(officer, formId))["items"]!.AsArray();
        Assert.Equal("••••0000", seen.Single(i => i!["data"]!["fullName"]!.GetValue<string>() == "ب")!["data"]!["salary"]!.GetValue<string>());
        Assert.Equal(100_000_000, seen.Single(i => i!["data"]!["fullName"]!.GetValue<string>() == "الف")!["data"]!["salary"]!.GetValue<long>());
        Assert.Equal(["ج"], await Query(officer, formId, new { rql = "salary > 500000000" }));
        Assert.DoesNotContain("900000000", (await FormsKit.List(officer, formId, new { groupBy = "salary" }))["groups"]!.ToJsonString());
        Assert.Equal(["ج", "الف"], await Query(officer, formId, new { rql = "ORDER BY salary DESC" }));
    }

    [DbFact]
    public async Task GridCellsSensitiveInTheVersionOfOlderRecordsAreNotSearched()
    {
        var admin = await Admin();
        var clerkId = await app.CreateUser("gq_clerk");
        var ws = await FormsKit.Workspace(admin, "gqws");
        string Schema(bool sensitive) => $$"""
            {"components":[
              {"type":"text","key":"fullName","label":"نام"},
              {"type":"grid","key":"items","label":"اقلام","components":[
                {"type":"text","key":"title","label":"شرح"},
                {"type":"number","key":"price","label":"بها","sensitive":{{(sensitive ? "true" : "false")}}}]}
            ]}
            """;
        var formId = await FormsKit.Form(admin, ws, "gq-orders", Schema(sensitive: true));
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), clerkId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Create(admin, formId, new { fullName = "الف", items = new[] { new { title = "میز", price = 123456789 } } });
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = JsonNode.Parse(Schema(sensitive: false)), rev });
        await admin.PostJson($"/api/forms/{formId}/publish", new { });

        var clerk = await app.Login("gq_clerk");
        Assert.Equal("••••6789", (await FormsKit.List(clerk, formId))["items"]![0]!["data"]!["items"]![0]!["price"]!.GetValue<string>());
        // a grid's rows are compared as text: a row guessed whole would confirm the masked price
        var guess = JsonNode.Parse("""{"field":"items","op":"contains","value":"{\"price\": 123456789, \"title\": \"میز\"}"}""");
        Assert.Equal(["الف"], await Query(admin, formId, new { filter = guess }));
        Assert.Empty(await Query(clerk, formId, new { filter = guess }));
    }

    [DbFact]
    public async Task LookupsDoNotOfferWhatTheirSourceHidesOnOlderRecords()
    {
        var admin = await Admin();
        var readerId = await app.CreateUser("lk_reader");
        var ws = await FormsKit.Workspace(admin, "lkws");
        async Task<(Guid Source, Guid Orders)> Forms(string key, string protect)
        {
            string Source(string extra) => $$"""{"components":[{"type":"text","key":"customer","label":"مشتری"{{extra}}}]}""";
            var source = await FormsKit.Form(admin, ws, key, Source(protect));
            await FormsKit.Create(admin, source, new { customer = "شرکت پیشین" });
            var rev = (await admin.GetJson($"/api/forms/{source}"))["draftRev"]!.GetValue<int>();
            await admin.PutJson($"/api/forms/{source}", new { schema = JsonNode.Parse(Source("")), rev });
            await admin.PostJson($"/api/forms/{source}/publish", new { });
            await FormsKit.Create(admin, source, new { customer = "شرکت تازه" });
            var orders = await FormsKit.Form(admin, ws, key + "-orders", $$$"""
                {"components":[{"type":"lookup","key":"account","label":"حساب","optionsSource":{"formKey":"{{{key}}}","valueField":"customer","labelField":"customer"}}]}
                """);
            foreach (var form in new[] { source, orders })
                await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, form), readerId, BuiltinLevels.ReadLevel.Id);
            return (source, orders);
        }
        static async Task<List<string>> Options(HttpClient c, Guid orders, string query = "") =>
            (await c.GetJson($"/api/forms/{orders}/options/account{query}")).AsArray().Select(o => o!["label"]!.GetValue<string>()).ToList();

        // version 1 of the source hid the customer from the reader: its records offer it neither as options nor as labels
        var (hiddenSource, hiddenOrders) = await Forms("lk-hidden", $$""","access":{"hiddenFor":[{"type":"user","id":"{{readerId}}","name":"r"}]}""");
        var reader = await app.Login("lk_reader");
        Assert.Null((await FormsKit.List(reader, hiddenSource))["items"]![1]!["data"]!["customer"]);
        Assert.Equal(["شرکت تازه"], await Options(reader, hiddenOrders));
        Assert.Empty(await Options(reader, hiddenOrders, "?values=" + Uri.EscapeDataString("شرکت پیشین")));
        Assert.Equal(["شرکت تازه", "شرکت پیشین"], (await Options(admin, hiddenOrders)).Order(StringComparer.Ordinal));

        // version 1 made it sensitive: lookups never take sensitive values, whoever asks
        var (_, sensitiveOrders) = await Forms("lk-sensitive", ""","sensitive":true""");
        Assert.Equal(["شرکت تازه"], await Options(reader, sensitiveOrders));
        Assert.Equal(["شرکت تازه"], await Options(admin, sensitiveOrders));
    }
}
