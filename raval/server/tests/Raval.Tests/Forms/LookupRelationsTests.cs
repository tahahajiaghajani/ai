using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Lookups as relations (audit forms-lookup-relations): a lookup of several records, fields filled from the chosen record
/// on the server as the person saving may read it (masked values stay masked, a mask is never stored), lookupValue in
/// expressions on both sides, and the records that point to a record, listed through the records list's own trimming.
/// </summary>
public class LookupRelationsTests(TestApp app) : IClassFixture<TestApp>
{
    // one signed-in administrator per fixture: sign-ins are rate-limited and the tests of a class share the app
    private static readonly Dictionary<TestApp, HttpClient> Admins = [];

    private async Task<HttpClient> Admin()
    {
        if (Admins.TryGetValue(app, out var signedIn)) return signedIn;
        await app.CreateUser("lookup_admin", admin: true);
        return Admins[app] = await app.Login("lookup_admin");
    }

    private async Task<(HttpClient Client, Guid Id)> User(string name)
    {
        var id = await app.CreateUser(name);
        return (await app.Login(name), id);
    }

    private static async Task Republish(HttpClient admin, Guid formId, string schemaJson)
    {
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = JsonNode.Parse(schemaJson), rev });
        await admin.PostJson($"/api/forms/{formId}/publish", new { note = "نسخهٔ تازه" });
    }

    private static async Task<JsonNode> Data(HttpClient c, Guid formId, JsonNode created) =>
        (await c.GetJson($"/api/forms/{formId}/records/{created["id"]}"))["record"]!["data"]!;

    private static string? Text(JsonNode? n) => n?.GetValue<string>();

    private const string Customers = """
        {"components":[
          {"type":"text","key":"code","label":"کد مشتری"},
          {"type":"text","key":"name","label":"نام"},
          {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true},
          {"type":"currency","key":"creditLimit","label":"سقف اعتبار"},
          {"type":"select","key":"segment","label":"بخش","options":[{"value":"retail","label":"خرد"},{"value":"corp","label":"شرکتی"}]},
          {"type":"text","key":"phone","label":"تلفن"}
        ]}
        """;

    private static string Loans(string customersKey) => $$$"""
        {"components":[
          {"type":"lookup","key":"customer","label":"مشتری","optionsSource":{"formKey":"{{{customersKey}}}","valueField":"code","labelField":"name"},
           "fill":{"customerName":"name","customerCode":"nationalCode","limit":"creditLimit","segmentText":"segment","phone":"phone"}},
          {"type":"text","key":"customerName","label":"نام مشتری"},
          {"type":"nationalCode","key":"customerCode","label":"کد ملی مشتری","sensitive":true},
          {"type":"currency","key":"limit","label":"سقف"},
          {"type":"text","key":"segmentText","label":"بخش مشتری"},
          {"type":"text","key":"phone","label":"تلفن مشتری"},
          {"type":"currency","key":"amount","label":"مبلغ",
           "validation":{"expr":"isEmpty(customer) || value <= lookupValue(customer, 'creditLimit')","exprMessage":"مبلغ از سقف اعتبار مشتری بیشتر است."}},
          {"type":"calc","key":"headroom","label":"باقی‌ماندهٔ سقف","calc":"lookupValue(customer, 'creditLimit') - amount"}
        ]}
        """;

    [DbFact]
    public async Task ALookupFillsFieldsAsThePersonSavingReadsTheChosenRecord()
    {
        var admin = await Admin();
        var (clerk, clerkId) = await User("lookup_clerk");
        var ws = await FormsKit.Workspace(admin, "lookup-fill");
        var customers = await FormsKit.Form(admin, ws, "cust-fill", Customers);
        await FormsKit.Create(admin, customers, new { code = "C1", name = "علی", nationalCode = "0499370899", creditLimit = 100_000_000, segment = "retail", phone = "02112345678" });
        await FormsKit.Create(admin, customers, new { code = "C2", name = "رضا", nationalCode = "0012345679", creditLimit = 50_000_000, segment = "corp", phone = "07112345678" });
        var loans = await FormsKit.Form(admin, ws, "loan-fill", Loans("cust-fill"));
        // the clerk records loans and reads the customers, all but C2, without their sensitive values
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, loans), clerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, customers), clerkId, BuiltinLevels.ReadLevel.Id, """{"field":"code","op":"ne","value":"C2"}""");

        // filled on the server from the source, whatever the browser sent for the fields and the label
        var l1 = await FormsKit.Create(admin, loans, new
        {
            customer = new { value = "C1", label = "تقلبی", fields = new { creditLimit = 999_999_999_999L } },
            customerName = "تقلبی", customerCode = "0012345679", limit = 1, amount = 60_000_000,
        });
        var d1 = await Data(admin, loans, l1);
        Assert.Equal("علی", Text(d1["customer"]!["label"]));
        Assert.Equal(100_000_000, d1["customer"]!["fields"]!["creditLimit"]!.GetValue<long>());
        Assert.Equal("علی", Text(d1["customerName"]));
        Assert.Equal("0499370899", Text(d1["customerCode"]));
        Assert.Equal(100_000_000, d1["limit"]!.GetValue<long>());
        Assert.Equal("خرد", Text(d1["segmentText"]));           // a choice into a text field: its label
        Assert.Equal("02112345678", Text(d1["phone"]));
        Assert.Equal(40_000_000, d1["headroom"]!.GetValue<long>()); // lookupValue in a calculation

        // lookupValue in a validation rule: the limit comes from the chosen record
        var over = await FormsKit.TryCreate(admin, loans, new { customer = "C1", amount = 150_000_000 });
        Assert.Equal(422, (int)over.StatusCode);
        Assert.Equal("مبلغ از سقف اعتبار مشتری بیشتر است.", (await FormsKit.ErrorBody(over))["errors"]!["amount"]![0]!.GetValue<string>());

        // editing another field keeps what was filled (a sent value of a filled field is not taken); another record refills
        await admin.PutJson($"/api/forms/{loans}/records/{l1["id"]}", new { data = new { amount = 70_000_000, customerName = "دستی" } });
        Assert.Equal("علی", Text((await Data(admin, loans, l1))["customerName"]));
        await admin.PutJson($"/api/forms/{loans}/records/{l1["id"]}", new { data = new { customer = "C2", amount = 40_000_000 } });
        var switched = await Data(admin, loans, l1);
        Assert.Equal("رضا", Text(switched["customerName"]));
        Assert.Equal("0012345679", Text(switched["customerCode"]));
        Assert.Equal(10_000_000, switched["headroom"]!.GetValue<long>());
        // an emptied lookup empties what it filled
        await admin.PutJson($"/api/forms/{loans}/records/{l1["id"]}", new { data = new { customer = (string?)null } });
        var cleared = await Data(admin, loans, l1);
        Assert.Null(cleared["customerName"]);
        Assert.Null(cleared["limit"]);
        await admin.PutJson($"/api/forms/{loans}/records/{l1["id"]}", new { data = new { customer = "C1", amount = 60_000_000 } });

        // what choosing gives the browser is what the save takes: the clerk reads the national code masked, so it is withheld
        var pickedByAdmin = await admin.GetJson($"/api/forms/{loans}/pick/customer?value=C1");
        Assert.Equal("0499370899", Text(pickedByAdmin["fill"]!["customerCode"]));
        var pickedByClerk = await clerk.GetJson($"/api/forms/{loans}/pick/customer?value=C1");
        Assert.Null(pickedByClerk["fill"]!["customerCode"]);
        Assert.Equal(["customerCode"], pickedByClerk["withheld"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal("علی", Text(pickedByClerk["fill"]!["customerName"]));
        Assert.Equal(100_000_000, pickedByClerk["fields"]!["creditLimit"]!.GetValue<long>());
        Assert.Equal(404, await clerk.GetAsync($"/api/forms/{loans}/pick/customer?value=C2").Status());   // a record they may not read

        var l2 = await FormsKit.Create(clerk, loans, new { customer = "C1", amount = 1_000_000, customerCode = "0499370899" });
        var d2 = await Data(admin, loans, l2);
        Assert.Equal("علی", Text(d2["customerName"]));
        Assert.Null(d2["customerCode"]);                          // withheld, never the mask stored as a value
        // a record the clerk may not read cannot be chosen
        var hidden = await FormsKit.TryCreate(clerk, loans, new { customer = "C2", amount = 1_000_000 });
        Assert.Equal(422, (int)hidden.StatusCode);
        Assert.Contains("در فهرست مرجع پیدا نشد", await hidden.Content.ReadAsStringAsync());

        // masked values stay masked: the filled field is sensitive, so the clerk reads the admin's loan masked …
        var seen = await clerk.GetJson($"/api/forms/{loans}/records/{l1["id"]}");
        Assert.Equal("••••0899", Text(seen["record"]!["data"]!["customerCode"]));
        // … and their edit of another field keeps the value they could not read
        await clerk.PutJson($"/api/forms/{loans}/records/{l1["id"]}", new { data = new { amount = 2_000_000, customerCode = "••••0899" } });
        Assert.Equal("0499370899", Text((await Data(admin, loans, l1))["customerCode"]));

        // a source field hidden from some people (made so after the lookup was designed) is copied for no one
        await Republish(admin, customers, Customers.Replace("""{"type":"text","key":"phone","label":"تلفن"}""",
            $$$"""{"type":"text","key":"phone","label":"تلفن","access":{"hiddenFor":[{"type":"user","id":"{{{clerkId}}}"}]}}"""));
        var l3 = await FormsKit.Create(admin, loans, new { customer = "C1", amount = 1_000_000 });
        var d3 = await Data(admin, loans, l3);
        Assert.Null(d3["phone"]);
        Assert.Equal("علی", Text(d3["customerName"]));

        // the linter keeps sensitive values sensitive and hidden ones out
        var lint = await admin.PostJson("/api/forms/lint", new
        {
            schema = JsonNode.Parse("""
                {"components":[
                  {"type":"lookup","key":"customer","label":"مشتری","optionsSource":{"formKey":"cust-fill","valueField":"code","labelField":"name"},
                   "fill":{"plain":"nationalCode","tel":"phone","calcd":"name","nope":"name"}},
                  {"type":"text","key":"plain","label":"کد ساده"},
                  {"type":"text","key":"tel","label":"تلفن"},
                  {"type":"calc","key":"calcd","label":"محاسبه","calc":"1"},
                  {"type":"calc","key":"peek","label":"کاوش","calc":"lookupValue(customer, 'nationalCode')"}
                ]}
                """),
        });
        var messages = lint["issues"]!.AsArray().Where(i => Text(i!["severity"]) == "error").Select(i => Text(i!["message"])!).ToList();
        Assert.Contains(messages, m => m.Contains("حساس است؛ «کد ساده» هم باید حساس باشد"));
        Assert.Contains(messages, m => m.Contains("از برخی پنهان است"));
        Assert.Contains(messages, m => m.Contains("از ارجاع پر نمی‌شود"));
        Assert.Contains(messages, m => m.Contains("«nope»") && m.Contains("در این فرم نیست"));
        Assert.Contains(messages, m => m.StartsWith("lookupValue:", StringComparison.Ordinal) && m.Contains("حساس"));
    }

    [DbFact]
    public async Task ALookupHoldsSeveralRecords()
    {
        var admin = await Admin();
        var (editor, editorId) = await User("lookup_editor");
        var ws = await FormsKit.Workspace(admin, "lookup-many");
        var products = await FormsKit.Form(admin, ws, "prod-many", """
            {"components":[{"type":"text","key":"code","label":"کد"},{"type":"text","key":"name","label":"نام"},{"type":"number","key":"price","label":"قیمت"}]}
            """);
        await FormsKit.Create(admin, products, new { code = "P1", name = "قلم", price = 100 });
        await FormsKit.Create(admin, products, new { code = "P2", name = "دفتر", price = 250 });
        await FormsKit.Create(admin, products, new { code = "P3", name = "کیف", price = 1000 });
        var orders = await FormsKit.Form(admin, ws, "order-many", """
            {"components":[
              {"type":"lookup","key":"items","label":"کالاها","multiple":true,"validation":{"max":3},
               "optionsSource":{"formKey":"prod-many","valueField":"code","labelField":"name"}},
              {"type":"calc","key":"total","label":"جمع","calc":"sum(lookupValue(items, 'price'))"},
              {"type":"text","key":"note","label":"یادداشت"}
            ]}
            """);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, orders), editorId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, products), editorId, BuiltinLevels.ReadLevel.Id, """{"field":"code","op":"ne","value":"P3"}""");

        // values or objects, each record once; labels, ids and the columns expressions read from the source
        var o1 = await FormsKit.Create(admin, orders, new { items = new object[] { "P1", new { value = "P2", label = "تقلبی" }, "P1" } });
        var items = (await Data(admin, orders, o1))["items"]!.AsArray();
        Assert.Equal(["قلم", "دفتر"], items.Select(i => Text(i!["label"])));
        Assert.All(items, i => Assert.True(Guid.TryParse(Text(i!["recordId"]), out _)));
        Assert.Equal(350, (await Data(admin, orders, o1))["total"]!.GetValue<long>());

        var missing = await FormsKit.TryCreate(admin, orders, new { items = new[] { "P1", "X9" } });
        Assert.Equal(422, (int)missing.StatusCode);
        var tooMany = await FormsKit.TryCreate(admin, orders, new { items = new[] { "P1", "P2", "P3", "P1x" } });
        Assert.Equal(422, (int)tooMany.StatusCode);
        var four = await FormsKit.Form(admin, ws, "order-many-4", """
            {"components":[{"type":"lookup","key":"items","label":"کالاها","multiple":true,"validation":{"max":2},
              "optionsSource":{"formKey":"prod-many","valueField":"code","labelField":"name"}}]}
            """);
        var overMax = await FormsKit.TryCreate(admin, four, new { items = new[] { "P1", "P2", "P3" } });
        Assert.Equal("حداکثر ۲ مورد مجاز است.", (await FormsKit.ErrorBody(overMax))["errors"]!["items"]![0]!.GetValue<string>());

        // a list of values to filter on, as a multi-select is
        var o2 = await FormsKit.Create(admin, orders, new { items = new[] { "P1", "P3" } });
        var withP2 = await FormsKit.List(admin, orders, new { rql = "items = \"P2\"" });
        Assert.Equal([Text(o1["id"])], withP2["items"]!.AsArray().Select(i => Text(i!["id"])));
        var withP1 = await FormsKit.List(admin, orders, new { rql = "items = \"P1\"" });
        Assert.Equal(2, withP1["total"]!.GetValue<long>());

        // the records chosen before stay as they are: the editor adds one without reading P3, which someone else chose
        await editor.PutJson($"/api/forms/{orders}/records/{o2["id"]}", new { data = new { items = new[] { "P1", "P3", "P2" }, note = "افزوده" } });
        var edited = await Data(admin, orders, o2);
        Assert.Equal(["قلم", "کیف", "دفتر"], edited["items"]!.AsArray().Select(i => Text(i!["label"])));
        Assert.Equal(1350, edited["total"]!.GetValue<long>());
        // but cannot choose it anew
        Assert.Equal(422, (int)(await FormsKit.TryCreate(editor, orders, new { items = new[] { "P3" } })).StatusCode);

        // the linter: a lookup of several records is neither unique nor fills fields
        var lint = await admin.PostJson("/api/forms/lint", new
        {
            schema = JsonNode.Parse("""
                {"components":[
                  {"type":"lookup","key":"items","label":"کالاها","multiple":true,"unique":true,"fill":{"name":"name"},
                   "optionsSource":{"formKey":"prod-many","valueField":"code","labelField":"name"}},
                  {"type":"text","key":"name","label":"نام"}
                ]}
                """),
        });
        var messages = lint["issues"]!.AsArray().Where(i => Text(i!["severity"]) == "error").Select(i => Text(i!["message"])!).ToList();
        Assert.Contains(messages, m => m.Contains("نمی‌تواند یکتا یا نمایه‌دار باشد"));
        Assert.Contains(messages, m => m.Contains("فقط از ارجاع تک‌رکوردی ممکن است"));
    }

    [DbFact]
    public async Task TheRecordsPointingToARecordAreListedThroughTheListsTrimming()
    {
        var admin = await Admin();
        var (viewer, viewerId) = await User("related_viewer");
        var (stranger, _) = await User("related_stranger");
        var ws = await FormsKit.Workspace(admin, "lookup-related");
        var customers = await FormsKit.Form(admin, ws, "cust-rel", """{"components":[{"type":"text","key":"code","label":"کد"},{"type":"text","key":"name","label":"نام"}]}""");
        var c1 = await FormsKit.Create(admin, customers, new { code = "C1", name = "علی" });
        await FormsKit.Create(admin, customers, new { code = "C2", name = "رضا" });
        var loans = await FormsKit.Form(admin, ws, "loan-rel", """
            {"components":[
              {"type":"section","key":"head","label":"سرصفحه","components":[
                {"type":"lookup","key":"customer","label":"مشتری","optionsSource":{"formKey":"cust-rel","valueField":"code","labelField":"name"}}]},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"thr","label":"تهران"},{"value":"shz","label":"شیراز"}]}
            ]}
            """);
        var orders = await FormsKit.Form(admin, ws, "order-rel", """
            {"components":[{"type":"lookup","key":"buyers","label":"خریداران","multiple":true,"optionsSource":{"formKey":"cust-rel","valueField":"code","labelField":"name"}}]}
            """);
        var tickets = await FormsKit.Form(admin, ws, "ticket-rel", $$$"""
            {"components":[{"type":"lookup","key":"customer","label":"مشتری","optionsSource":{"formKey":"cust-rel","valueField":"code","labelField":"name"},
              "access":{"hiddenFor":[{"type":"user","id":"{{{viewerId}}}"}]}}]}
            """);
        var l1 = await FormsKit.Create(admin, loans, new { customer = "C1", branch = "thr" });
        var l2 = await FormsKit.Create(admin, loans, new { customer = "C1", branch = "shz" });
        await FormsKit.Create(admin, loans, new { customer = "C2", branch = "thr" });
        var o1 = await FormsKit.Create(admin, orders, new { buyers = new[] { "C1", "C2" } });
        await FormsKit.Create(admin, orders, new { buyers = new[] { "C2" } });
        await FormsKit.Create(admin, tickets, new { customer = "C1" });

        string Url(string query = "") => $"/api/forms/{customers}/records/{c1["id"]}/related{query}";
        var all = (await admin.GetJson(Url()))["groups"]!.AsArray();
        Assert.Equal(["loan-rel", "order-rel", "ticket-rel"], all.Select(g => Text(g!["formKey"])));
        Assert.Equal([2L, 1L, 1L], all.Select(g => g!["total"]!.GetValue<long>()));
        Assert.Equal(Text(o1["id"]), Text(all[1]!["items"]![0]!["id"]));
        Assert.True(all[1]!["multiple"]!.GetValue<bool>());

        // one group, a page of it (newest first)
        var page2 = (await admin.GetJson(Url($"?form={loans}&field=customer&pageSize=1&page=2")))["groups"]!.AsArray();
        Assert.Single(page2);
        Assert.Equal(2, page2[0]!["total"]!.GetValue<long>());
        Assert.Equal([Text(l1["id"])], page2[0]!["items"]!.AsArray().Select(i => Text(i!["id"])));

        // the viewer reads the customers, the Tehran loans only, no orders, and tickets without their lookup field
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, customers), viewerId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, loans), viewerId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"thr"}""");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, tickets), viewerId, BuiltinLevels.ReadLevel.Id);
        var theirs = (await viewer.GetJson(Url()))["groups"]!.AsArray();
        Assert.Equal(["loan-rel"], theirs.Select(g => Text(g!["formKey"])));
        Assert.Equal(1, theirs[0]!["total"]!.GetValue<long>());
        Assert.Equal([Text(l1["id"])], theirs[0]!["items"]!.AsArray().Select(i => Text(i!["id"])));
        // nothing about a record one may not read
        Assert.Equal(404, await stranger.GetAsync(Url()).Status());

        // deleted records leave the list
        Assert.True((await admin.DeleteAsync($"/api/forms/{loans}/records/{l2["id"]}")).IsSuccessStatusCode);
        Assert.Equal(1, (await admin.GetJson(Url($"?form={loans}")))["groups"]![0]!["total"]!.GetValue<long>());
        // a page past the end is empty and keeps the total
        var none = (await admin.GetJson(Url($"?form={tickets}&field=customer&page=3")))["groups"]!.AsArray();
        Assert.Equal(1, none[0]!["total"]!.GetValue<long>());
        Assert.Empty(none[0]!["items"]!.AsArray());

        // the list is served by the index on the ids lookups point to: with a few thousand records in the form (added in
        // a transaction rolled back at the end, with their statistics), the planner takes it for the related list's condition
        await using var c = await app.Database.Db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        Assert.Equal(new[] { Text(c1["id"])! }, await c.QueryFirstAsync<string[]>(
            "select forms.lookup_refs(data) from forms.records where id = @id", new { id = Guid.Parse(Text(l1["id"])!) }, tx));
        await c.ExecuteAsync("""
            insert into forms.records (id, form_id, form_version, data, status, created_by, owner_id)
            select gen_random_uuid(), r.form_id, r.form_version,
                   jsonb_build_object('customer', jsonb_build_object('value', 'X' || g, 'recordId', gen_random_uuid()::text)), r.status, r.created_by, r.owner_id
            from forms.records r cross join generate_series(1, 3000) g where r.id = @id
            """, new { id = Guid.Parse(Text(l1["id"])!) }, tx);
        await c.ExecuteAsync("analyze forms.records", transaction: tx);
        var plan = string.Join("\n", await c.QueryAsync<string>(
            "explain select r.id from forms.records r where r.form_id = @form and r.deleted_at is null and forms.lookup_refs(r.data) @> array[@id::text]",
            new { form = loans, id = Text(c1["id"]) }, tx));
        Assert.Contains("records_lookup_refs_idx", plan);
    }

    /// <summary>A lookup that depends on a field the person may not change: what it fills and gives lookupValue comes from
    /// the record it stores — read with the value the record keeps for that field, never the one the request sent.</summary>
    [DbFact]
    public async Task ALookupThatDependsOnALockedFieldFillsFromTheRecordItStores()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "lookup-depends");
        var products = await FormsKit.Form(admin, ws, "prod-dep", """
            {"components":[{"type":"text","key":"code","label":"کد کالا"},{"type":"text","key":"branch","label":"شعبه"},
              {"type":"number","key":"price","label":"قیمت"}]}
            """);
        var inA = await FormsKit.Create(admin, products, new { code = "P1", branch = "A", price = 100 });
        var inB = await FormsKit.Create(admin, products, new { code = "P1", branch = "B", price = 1 });
        var orders = await FormsKit.Form(admin, ws, "ord-dep", """
            {"components":[
              {"type":"text","key":"branch","label":"شعبه","default":"A","readOnlyIf":"true"},
              {"type":"lookup","key":"product","label":"کالا","optionsSource":{"formKey":"prod-dep","valueField":"code","labelField":"code",
                "dependsOn":{"field":"branch","targetField":"branch"}},"fill":{"price":"price"}},
              {"type":"number","key":"price","label":"قیمت"},
              {"type":"calc","key":"unit","label":"قیمت واحد","calc":"lookupValue(product, 'price')"}]}
            """);

        // the branch is locked to A; the request names branch B, whose P1 costs 1
        var created = await FormsKit.Create(admin, orders, new { branch = "B", product = "P1" });
        var stored = await Data(admin, orders, created);
        Assert.Equal("A", Text(stored["branch"]));
        Assert.Equal(Text(inA["id"]), Text(stored["product"]!["recordId"]));
        Assert.Equal(100m, stored["price"]!.GetValue<decimal>());
        Assert.Equal(100m, stored["product"]!["fields"]!["price"]!.GetValue<decimal>());
        Assert.Equal(100m, stored["unit"]!.GetValue<decimal>());

        // an edit of the same kind keeps the record to the branch it holds
        await admin.PutJson($"/api/forms/{orders}/records/{created["id"]}", new { data = new { branch = "B", product = "P1", price = 5 } });
        var edited = await Data(admin, orders, created);
        Assert.Equal("A", Text(edited["branch"]));
        Assert.Equal(Text(inA["id"]), Text(edited["product"]!["recordId"]));
        Assert.Equal(100m, edited["price"]!.GetValue<decimal>());
        Assert.NotEqual(Text(inB["id"]), Text(edited["product"]!["recordId"]));

        // the same when the field it depends on is filled by another lookup: the store's branch, not the one sent
        var stores = await FormsKit.Form(admin, ws, "store-dep", """
            {"components":[{"type":"text","key":"code","label":"کد فروشگاه"},{"type":"text","key":"branch","label":"شعبه"}]}
            """);
        await FormsKit.Create(admin, stores, new { code = "S1", branch = "A" });
        var sales = await FormsKit.Form(admin, ws, "sale-dep", """
            {"components":[
              {"type":"lookup","key":"store","label":"فروشگاه","optionsSource":{"formKey":"store-dep","valueField":"code","labelField":"code"},
                "fill":{"branch":"branch"}},
              {"type":"text","key":"branch","label":"شعبه"},
              {"type":"lookup","key":"product","label":"کالا","optionsSource":{"formKey":"prod-dep","valueField":"code","labelField":"code",
                "dependsOn":{"field":"branch","targetField":"branch"}},"fill":{"price":"price"}},
              {"type":"number","key":"price","label":"قیمت"}]}
            """);
        var sale = await Data(admin, sales, await FormsKit.Create(admin, sales, new { store = "S1", branch = "B", product = "P1" }));
        Assert.Equal("A", Text(sale["branch"]));
        Assert.Equal(Text(inA["id"]), Text(sale["product"]!["recordId"]));
        Assert.Equal(100m, sale["price"]!.GetValue<decimal>());
    }
}
