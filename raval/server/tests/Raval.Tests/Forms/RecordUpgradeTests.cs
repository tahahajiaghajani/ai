using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Modules.Workspaces;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Moving records to the current version of their form (Modules/Forms/Services/RecordStore.Upgrade.cs, docs/spec/MODULES.md
/// §1): one record with a mapping of renamed fields, checked by the current version, with every value kept in its history;
/// drafts submitted and list items edited under the current version (the form's settings); and never a value shown to more
/// people than its version showed it to.
/// </summary>
public class RecordUpgradeTests(TestApp app) : IClassFixture<TestApp>
{
    // one signed-in administrator per fixture: sign-ins are rate-limited and the tests of a class share the app
    private static readonly Dictionary<TestApp, HttpClient> Admins = [];

    private async Task<HttpClient> Admin()
    {
        if (Admins.TryGetValue(app, out var signedIn)) return signedIn;
        await app.CreateUser("upg_admin", admin: true);
        return Admins[app] = await app.Login("upg_admin");
    }

    private async Task<(HttpClient Client, Guid Id)> User(string name)
    {
        var id = await app.CreateUser(name);
        return (await app.Login(name), id);
    }

    private static async Task Publish(HttpClient admin, Guid formId, string schema)
    {
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = JsonNode.Parse(schema), rev });
        await admin.PostJson($"/api/forms/{formId}/publish", new { });
    }

    private static async Task<Guid> Create(HttpClient c, Guid formId, object data, string? status = null) =>
        Guid.Parse((await FormsKit.Create(c, formId, data, status))["id"]!.GetValue<string>());

    private static Task<HttpResponseMessage> Move(HttpClient c, Guid formId, Guid rid, object body) =>
        c.PostAsJsonAsync($"/api/forms/{formId}/records/{rid}/upgrade", body);

    private static Task<HttpResponseMessage> Put(HttpClient c, Guid formId, Guid rid, object body) =>
        c.PutAsJsonAsync($"/api/forms/{formId}/records/{rid}", body);

    private async Task<(JsonObject Data, int FormVersion, string Status)> Stored(Guid rid)
    {
        var row = await app.Database.Db.One<(JsonObject Data, int FormVersion, string Status)>(
            "select data, form_version, status from forms.records where id = @rid", new { rid });
        return row;
    }

    private static async Task<JsonNode> Fails(Task<HttpResponseMessage> request, HttpStatusCode status)
    {
        var r = await request;
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == status, $"{(int)r.StatusCode}: {text}");
        return JsonNode.Parse(text)!;
    }

    private static string[] Keys(JsonNode? list) =>
        list!.AsArray().Select(x => x!["key"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();

    /// <summary>The JSON as written, Persian letters unescaped (to look for a value in it).</summary>
    private static string Text(JsonNode n) =>
        n.ToJsonString(new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    [DbFact]
    public async Task ARecordMovesWithAMappingAndKeepsEveryValueInItsHistory()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "upg-map");
        const string v1 = """
            {"components":[{"type":"text","key":"name","label":"نام","required":true},{"type":"text","key":"phone","label":"تلفن"},
              {"type":"textarea","key":"note","label":"یادداشت"},{"type":"text","key":"qty","label":"تعداد"}]}
            """;
        var formId = await FormsKit.Form(admin, ws, "upg-map", v1, kind: "form");
        var rid = await Create(admin, formId, new { name = "علی", phone = "02188776655", note = "قدیمی", qty = "۱۲" });
        // version 2: the phone is now «شمارهٔ تماس», the note is gone, the count a number and every record has a priority
        await Publish(admin, formId, """
            {"components":[{"type":"text","key":"name","label":"نام","required":true},{"type":"text","key":"tel","label":"شمارهٔ تماس"},
              {"type":"number","key":"qty","label":"تعداد"},
              {"type":"select","key":"priority","label":"اولویت","default":"normal","options":[{"value":"normal","label":"عادی"},{"value":"high","label":"فوری"}]}]}
            """);

        var view = await admin.GetJson($"/api/forms/{formId}/records/{rid}");
        Assert.Equal(1, view["upgrade"]!["from"]!.GetValue<int>());
        Assert.Equal(2, view["upgrade"]!["to"]!.GetValue<int>());
        Assert.True(view["upgrade"]!["canMove"]!.GetValue<bool>());
        // a form's records keep their version when edited, unless its settings say otherwise
        Assert.False(view["upgrade"]!["onEdit"]!.GetValue<bool>());
        var preview = await admin.GetJson($"/api/forms/{formId}/records/{rid}/upgrade");
        Assert.Equal(["note", "phone"], Keys(preview["dropped"]));
        Assert.Equal(["priority", "tel"], Keys(preview["added"]));
        Assert.Equal("normal", preview["data"]!["priority"]!.GetValue<string>());
        Assert.Equal(12, preview["data"]!["qty"]!.GetValue<int>());
        Assert.True(preview["canMove"]!.GetValue<bool>());
        Assert.Equal(0, preview["refused"]!.AsObject().Count);

        var moved = await (await Move(admin, formId, rid, new { mapping = new[] { new { from = "phone", to = "tel" } }, formVersion = 2 })).Json();
        Assert.True(moved["moved"]!.GetValue<bool>());
        var (data, formVersion, _) = await Stored(rid);
        Assert.Equal(2, formVersion);
        Assert.Equal("02188776655", data["tel"]!.GetValue<string>());
        Assert.Equal("normal", data["priority"]!.GetValue<string>());
        Assert.Equal(12, data["qty"]!.GetValue<int>());
        Assert.False(data.ContainsKey("phone"));
        Assert.False(data.ContainsKey("note"));

        // the move is one history row: every value it took from the record is there, under the labels of its version
        var history = (await admin.GetJson($"/api/forms/{formId}/records/{rid}/history")).AsArray();
        var last = history[0]!;
        Assert.Equal("upgrade", last["action"]!.GetValue<string>());
        Assert.Equal("نسخهٔ فرم", last["changes"]!["$formVersion"]!["label"]!.GetValue<string>());
        Assert.Equal(1, last["changes"]!["$formVersion"]!["from"]!.GetValue<int>());
        Assert.Equal(2, last["changes"]!["$formVersion"]!["to"]!.GetValue<int>());
        Assert.Equal("یادداشت", last["changes"]!["note"]!["label"]!.GetValue<string>());
        Assert.Equal("قدیمی", last["changes"]!["note"]!["from"]!.GetValue<string>());
        Assert.Null(last["changes"]!["note"]!["to"]);
        Assert.Equal("02188776655", last["changes"]!["tel"]!["to"]!.GetValue<string>());
        Assert.Equal(1, await app.Database.Db.Scalar<long>(
            "select count(*) from core.audit_log where action = 'record.upgraded' and object_id = @id", new { id = rid.ToString() }));

        // already on the current version: nothing to move, nothing written
        var again = await (await Move(admin, formId, rid, new { })).Json();
        Assert.False(again["moved"]!.GetValue<bool>());
        Assert.Equal(history.Count, (await admin.GetJson($"/api/forms/{formId}/records/{rid}/history")).AsArray().Count);
        Assert.Null((await admin.GetJson($"/api/forms/{formId}/records/{rid}"))["upgrade"]);
    }

    [DbFact]
    public async Task TheCurrentVersionChecksAMoveAndDraftsAreSubmittedUnderIt()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "upg-check");
        var formId = await FormsKit.Form(admin, ws, "upg-check", """{"components":[{"type":"text","key":"name","label":"نام","required":true}]}""", kind: "form");
        var submitted = await Create(admin, formId, new { name = "رضا" });
        var draft = await Create(admin, formId, new { name = "سارا" }, "draft");
        var parked = await Create(admin, formId, new { name = "نگار" }, "draft");
        // version 2 asks for the city
        await Publish(admin, formId, """
            {"components":[{"type":"text","key":"name","label":"نام","required":true},{"type":"text","key":"city","label":"شهر","required":true}]}
            """);

        // an edit of a form's record keeps its version
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, formId, submitted, new { data = new { name = "رضا ۲" } })).StatusCode);
        Assert.Equal(1, (await Stored(submitted)).FormVersion);
        // the move alone does not give it what the current version asks for
        var refused = await Fails(Move(admin, formId, submitted, new { }), HttpStatusCode.UnprocessableEntity);
        Assert.NotNull(refused["errors"]!["city"]);
        Assert.Equal(1, (await Stored(submitted)).FormVersion);
        var preview = await admin.GetJson($"/api/forms/{formId}/records/{submitted}/upgrade");
        Assert.NotNull(preview["errors"]!["city"]);
        // edited on the current version, it moves with the value it needs: an update that is also a move
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, formId, submitted, new { data = new { name = "رضا ۲", city = "تهران" }, formVersion = 2 })).StatusCode);
        var (data, version, _) = await Stored(submitted);
        Assert.Equal((2, "تهران"), (version, data["city"]!.GetValue<string>()));
        var last = (await admin.GetJson($"/api/forms/{formId}/records/{submitted}/history")).AsArray()[0]!;
        Assert.Equal("update", last["action"]!.GetValue<string>());
        Assert.NotNull(last["changes"]!["$formVersion"]);
        // a page that edited it on the version it had is stale now
        Assert.Equal("form_version_changed", (await Fails(Put(admin, formId, submitted, new { data = new { name = "رضا ۳" }, formVersion = 1 }),
            HttpStatusCode.Conflict))["code"]!.GetValue<string>());

        // a draft is edited on the current version and submitted under it (settings.upgrade.drafts, on unless turned off)
        Assert.True((await admin.GetJson($"/api/forms/{formId}/records/{draft}"))["upgrade"]!["onEdit"]!.GetValue<bool>());
        var missing = await Fails(Put(admin, formId, draft, new { data = new { name = "سارا" }, status = "submitted" }), HttpStatusCode.UnprocessableEntity);
        Assert.NotNull(missing["errors"]!["city"]);
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, formId, draft, new { data = new { name = "سارا", city = "شیراز" }, status = "submitted" })).StatusCode);
        var moved = await Stored(draft);
        Assert.Equal((2, "submitted", "شیراز"), (moved.FormVersion, moved.Status, moved.Data["city"]!.GetValue<string>()));

        // turned off, a draft is submitted by the version it was started on
        await Publish(admin, formId, """
            {"components":[{"type":"text","key":"name","label":"نام","required":true},{"type":"text","key":"city","label":"شهر","required":true}],
             "settings":{"upgrade":{"drafts":false}}}
            """);
        Assert.False((await admin.GetJson($"/api/forms/{formId}/records/{parked}"))["upgrade"]!["onEdit"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, formId, parked, new { data = new { name = "نگار" }, status = "submitted" })).StatusCode);
        Assert.Equal((1, "submitted"), ((await Stored(parked)).FormVersion, (await Stored(parked)).Status));
    }

    [DbFact]
    public async Task EditsOfAListUseItsCurrentVersion()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "upg-list");
        const string v1 = """{"components":[{"type":"text","key":"title","label":"عنوان"},{"type":"text","key":"old","label":"کهنه"}]}""";
        const string v2 = """{"components":[{"type":"text","key":"title","label":"عنوان"},{"type":"text","key":"extra","label":"افزوده","default":"پیش‌فرض"}]}""";
        var listId = await FormsKit.Form(admin, ws, "upg-list", v1);
        var item = await Create(admin, listId, new { title = "الف", old = "x" });
        await Publish(admin, listId, v2);

        Assert.True((await admin.GetJson($"/api/forms/{listId}/records/{item}"))["upgrade"]!["onEdit"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, listId, item, new { data = new { title = "ب" } })).StatusCode);
        var (data, version, _) = await Stored(item);
        Assert.Equal(2, version);
        Assert.Equal("ب", data["title"]!.GetValue<string>());
        Assert.Equal("پیش‌فرض", data["extra"]!.GetValue<string>());
        Assert.False(data.ContainsKey("old"));
        var last = (await admin.GetJson($"/api/forms/{listId}/records/{item}/history")).AsArray()[0]!;
        Assert.Equal("update", last["action"]!.GetValue<string>());
        Assert.Equal("x", last["changes"]!["old"]!["from"]!.GetValue<string>());

        // a list whose settings keep its items' versions: an edit keeps it, an edit on the current version moves it
        var keepId = await FormsKit.Form(admin, ws, "upg-keep", v1);
        var kept = await Create(admin, keepId, new { title = "الف", old = "x" });
        await Publish(admin, keepId, v2.Replace("]}", """],"settings":{"upgrade":{"edits":false}}}""", StringComparison.Ordinal));
        Assert.False((await admin.GetJson($"/api/forms/{keepId}/records/{kept}"))["upgrade"]!["onEdit"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, keepId, kept, new { data = new { title = "ب", old = "y" } })).StatusCode);
        Assert.Equal((1, "y"), ((await Stored(kept)).FormVersion, (await Stored(kept)).Data["old"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.OK, (await Put(admin, keepId, kept, new { data = new { title = "پ" }, formVersion = 2 })).StatusCode);
        Assert.Equal(2, (await Stored(kept)).FormVersion);
        // a version no page edits on is refused
        Assert.Equal(HttpStatusCode.Conflict, (await Put(admin, keepId, kept, new { data = new { title = "ت" }, formVersion = 7 })).StatusCode);
    }

    [DbFact]
    public async Task AMoveNeverShowsAValueToMorePeopleThanItsVersionDid()
    {
        var admin = await Admin();
        var (clerk, clerkId) = await User("upg_clerk");
        var ws = await FormsKit.Workspace(admin, "upg-sec");
        var formId = await FormsKit.Form(admin, ws, "upg-sec", $$$"""
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"account","label":"حساب","sensitive":true},
              {"type":"text","key":"memo","label":"یادداشت محرمانه","access":{"hiddenFor":[{"type":"user","id":"{{{clerkId}}}","name":"c"}]}}]}
            """, kind: "form");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), clerkId, BuiltinLevels.ContributeLevel.Id);
        var rid = await Create(admin, formId, new { name = "الف", account = "AB-123456", memo = "رمز گاوصندوق" });
        // version 2 marks nothing sensitive and hides nothing
        await Publish(admin, formId, """
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"account","label":"حساب"},
              {"type":"text","key":"memo","label":"یادداشت محرمانه"}]}
            """);

        // the clerk edits the record, but moving it would show the account unmasked and the memo to them: refused
        var refused = await Fails(Move(clerk, formId, rid, new { }), HttpStatusCode.UnprocessableEntity);
        Assert.NotNull(refused["errors"]!["account"]);
        Assert.NotNull(refused["errors"]!["memo"]);
        Assert.Equal(1, (await Stored(rid)).FormVersion);
        var preview = Text(await clerk.GetJson($"/api/forms/{formId}/records/{rid}/upgrade"));
        Assert.DoesNotContain("AB-123456", preview);
        Assert.DoesNotContain("گاوصندوق", preview);
        Assert.False(JsonNode.Parse(preview)!["canMove"]!.GetValue<bool>());
        // nor does an edit of it on the current version move it
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Put(clerk, formId, rid, new { data = new { name = "ب" }, formVersion = 2 })).StatusCode);

        // the form's designer, who reads the values, decides
        Assert.Equal(HttpStatusCode.OK, (await Move(admin, formId, rid, new { })).StatusCode);
        Assert.Equal(2, (await Stored(rid)).FormVersion);

        // a record of a process case keeps its version (the case's tasks name it)
        var inCase = await Create(admin, formId, new { name = "پرونده" });
        await app.Database.Db.Exec("update forms.records set form_version = 1, process_instance_id = gen_random_uuid() where id = @inCase", new { inCase });
        Assert.Equal("in_case", (await Fails(Move(admin, formId, inCase, new { }), HttpStatusCode.Conflict))["code"]!.GetValue<string>());
        Assert.False((await admin.GetJson($"/api/forms/{formId}/records/{inCase}"))["upgrade"]!["canMove"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task SensitiveValuesGoOnlyIntoSensitiveFieldsAndOldRowsKeepTheirMasks()
    {
        var admin = await Admin();
        var (clerk, clerkId) = await User("upg_reader");
        var ws = await FormsKit.Workspace(admin, "upg-mask");
        var formId = await FormsKit.Form(admin, ws, "upg-mask", """
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"nationalCode","key":"nid","label":"کد ملی","sensitive":true}]}
            """, kind: "form");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), clerkId, BuiltinLevels.ContributeLevel.Id);
        var rid = await Create(admin, formId, new { name = "علی", nid = "0499370899" });
        // version 2 drops the national code and adds a code that is not sensitive
        await Publish(admin, formId, """
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"code","label":"کد"}]}
            """);

        // not into a field that is not sensitive, even by the designer
        var mapped = await Fails(Move(admin, formId, rid, new { mapping = new[] { new { from = "nid", to = "code" } } }), HttpStatusCode.UnprocessableEntity);
        Assert.Contains("حساس", mapped["errors"]!["code"]![0]!.GetValue<string>());
        Assert.Equal(1, (await Stored(rid)).FormVersion);

        // moved without it: the value is in the history only, masked for the clerk in every row by the version that had it
        Assert.Equal(HttpStatusCode.OK, (await Move(admin, formId, rid, new { })).StatusCode);
        Assert.False((await Stored(rid)).Data.ContainsKey("nid"));
        var seen = await clerk.GetJson($"/api/forms/{formId}/records/{rid}/history");
        Assert.DoesNotContain("0499370899", seen.ToJsonString());
        var move = seen.AsArray()[0]!;
        Assert.Equal("upgrade", move["action"]!.GetValue<string>());
        Assert.Equal("••••0899", move["changes"]!["nid"]!["from"]!.GetValue<string>());
        Assert.True(move["changes"]!["nid"]!["masked"]!.GetValue<bool>());
        Assert.Contains("0499370899", (await admin.GetJson($"/api/forms/{formId}/records/{rid}/history")).ToJsonString());
    }

    // version 1 masks the whole value; version 2 keeps the fields sensitive with the mask that shows their last four characters
    private const string WholeMasked = """
        {"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"account","label":"حساب","sensitive":true,"mask":"all"},
          {"type":"text","key":"card","label":"کارت","sensitive":true,"mask":"all"},
          {"type":"grid","key":"pins","label":"رمزها","components":[{"type":"text","key":"bank","label":"بانک"},
            {"type":"text","key":"pin","label":"رمز","sensitive":true,"mask":"all"}]}]}
        """;

    private const string LastFour = """
        {"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"account","label":"حساب","sensitive":true},
          {"type":"text","key":"cardNo","label":"شمارهٔ کارت","sensitive":true,"mask":"last4"},
          {"type":"grid","key":"pins","label":"رمزها","components":[{"type":"text","key":"bank","label":"بانک"},
            {"type":"text","key":"pin","label":"رمز","sensitive":true}]}]}
        """;

    [DbFact]
    public async Task AWeakerMaskShowsNoMoreOfAValueThanItsVersionDid()
    {
        var admin = await Admin();
        var (clerk, clerkId) = await User("upg_wclerk");
        var (reader, readerId) = await User("upg_wreader");
        var ws = await FormsKit.Workspace(admin, "upg-weak");
        var formId = await FormsKit.Form(admin, ws, "upg-weak", WholeMasked, kind: "form");
        var sec = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, sec, clerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, sec, readerId, BuiltinLevels.ReadLevel.Id);
        var rid = await Create(admin, formId, new { name = "الف", account = "AB-123456" });
        var grid = await Create(admin, formId, new { name = "ب", pins = new[] { new { bank = "ملی", pin = "98765" } } });
        var card = await Create(admin, formId, new { name = "پ", card = "6037991234567890" });
        await Publish(admin, formId, LastFour);

        // the record as it would move shows no more of the value than its version did, a table's cells neither, and it does
        // not move for them
        foreach (var person in new[] { reader, clerk })
        {
            var preview = await person.GetJson($"/api/forms/{formId}/records/{rid}/upgrade");
            Assert.DoesNotContain("3456", Text(preview));
            Assert.NotNull(preview["refused"]!["account"]);
            Assert.False(preview["canMove"]!.GetValue<bool>());
            var cells = await person.GetJson($"/api/forms/{formId}/records/{grid}/upgrade");
            Assert.DoesNotContain("8765", Text(cells));
            Assert.NotNull(cells["refused"]!["pins"]);
        }
        // the clerk edits the record, but neither a move nor a check on the current version shows them more of it
        Assert.NotNull((await Fails(Move(clerk, formId, rid, new { }), HttpStatusCode.UnprocessableEntity))["errors"]!["account"]);
        Assert.NotNull((await Fails(Move(clerk, formId, grid, new { }), HttpStatusCode.UnprocessableEntity))["errors"]!["pins"]);
        var check = Text(await clerk.PostJson($"/api/forms/{formId}/validate", new { data = new { name = "الف" }, recordId = rid, formVersion = 2 }));
        Assert.DoesNotContain("3456", check);
        Assert.Equal((1, 1), ((await Stored(rid)).FormVersion, (await Stored(grid)).FormVersion));
        Assert.Equal("••••••", (await reader.GetJson($"/api/forms/{formId}/records/{rid}"))["record"]!["data"]!["account"]!.GetValue<string>());

        // a value masked whole goes only into a field that masks it whole, even by the designer: one record or many
        var mapped = await Fails(Move(admin, formId, card, new { mapping = new[] { new { from = "card", to = "cardNo" } } }), HttpStatusCode.UnprocessableEntity);
        Assert.Contains("به همان اندازه بپوشاند", mapped["errors"]!["cardNo"]![0]!.GetValue<string>());
        var bulk = await admin.PostAsJsonAsync($"/api/forms/{formId}/records/bulk",
            new { action = "upgrade", records = new[] { new { id = card, version = 1 } }, mapping = new[] { new { from = "card", to = "cardNo" } } });
        Assert.Equal(HttpStatusCode.BadRequest, bulk.StatusCode);
        Assert.Contains("به همان اندازه بپوشاند", (await FormsKit.ErrorBody(bulk))["title"]!.GetValue<string>());
        Assert.Equal(1, (await Stored(card)).FormVersion);

        // the designer, who reads the values, decides; the rows written under version 1 keep its mask
        Assert.Equal(HttpStatusCode.OK, (await Move(admin, formId, rid, new { })).StatusCode);
        Assert.Equal("••••3456", (await reader.GetJson($"/api/forms/{formId}/records/{rid}"))["record"]!["data"]!["account"]!.GetValue<string>());
        var created = (await reader.GetJson($"/api/forms/{formId}/records/{rid}/history")).AsArray().Single(h => h!["action"]!.GetValue<string>() == "create")!;
        Assert.Equal("••••••", created["changes"]!["account"]!["to"]!.GetValue<string>());
    }

    [DbFact]
    public async Task AnEditOfAListItemKeepsItsVersionWhenTheCurrentOneMasksLess()
    {
        var admin = await Admin();
        var (clerk, clerkId) = await User("upg_lclerk");
        var (reader, readerId) = await User("upg_lreader");
        var ws = await FormsKit.Workspace(admin, "upg-weak-list");
        var listId = await FormsKit.Form(admin, ws, "upg-weak-list", WholeMasked);
        var sec = await FormsKit.SecurableOf(admin, listId);
        await FormsKit.Grant(admin, sec, clerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, sec, readerId, BuiltinLevels.ReadLevel.Id);
        var item = await Create(admin, listId, new { name = "ب", account = "CD-987654" });
        await Publish(admin, listId, LastFour);

        // lists move on an edit, but not this item for the clerk: their edit keeps its version, and it reads as it did
        var seen = await clerk.GetJson($"/api/forms/{listId}/records/{item}");
        Assert.False(seen["upgrade"]!["onEdit"]!.GetValue<bool>());
        var account = seen["record"]!["data"]!["account"]!.GetValue<string>();
        Assert.Equal("••••••", account);
        Assert.Equal(HttpStatusCode.OK, (await Put(clerk, listId, item, new { data = new { name = "ب۲", account } })).StatusCode);
        var (data, version, _) = await Stored(item);
        Assert.Equal((1, "ب۲", "CD-987654"), (version, data["name"]!.GetValue<string>(), data["account"]!.GetValue<string>()));
        Assert.Equal("••••••", (await reader.GetJson($"/api/forms/{listId}/records/{item}"))["record"]!["data"]!["account"]!.GetValue<string>());
        Assert.DoesNotContain("7654", (await FormsKit.List(reader, listId)).ToJsonString());
    }

    [DbFact]
    public async Task AMoveTellsNobodyAnythingOfAValueHiddenFromThem()
    {
        var admin = await Admin();
        var (reader, readerId) = await User("upg_hreader");
        var (clerk, clerkId) = await User("upg_hclerk");
        var ws = await FormsKit.Workspace(admin, "upg-hid");
        var hidden = $$"""{"hiddenFor":[{"type":"user","id":"{{readerId}}","name":"r"},{"type":"user","id":"{{clerkId}}","name":"c"}]}""";
        // version 1 hides a memo and the salary from both and masks the bonus; version 2 shows the memo to everyone, keeps
        // the salary hidden and the bonus masked, and asks for a band when the salary is high and a grade when the bonus is
        var listId = await FormsKit.Form(admin, ws, "upg-hid", $$"""
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"textarea","key":"memo","label":"یادداشت انضباطی","access":{{hidden}}},
              {"type":"number","key":"salary","label":"حقوق","access":{{hidden}}},{"type":"number","key":"bonus","label":"پاداش","sensitive":true,"mask":"all"}]}
            """);
        var sec = await FormsKit.SecurableOf(admin, listId);
        await FormsKit.Grant(admin, sec, readerId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, sec, clerkId, BuiltinLevels.ContributeLevel.Id);
        var filled = await Create(admin, listId, new { name = "الف", memo = "اخطار کتبی", salary = 5000, bonus = 900 });
        var empty = await Create(admin, listId, new { name = "الف", salary = 500, bonus = 90 });
        await Publish(admin, listId, $$"""
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"textarea","key":"memo","label":"یادداشت انضباطی"},
              {"type":"number","key":"salary","label":"حقوق","access":{{hidden}}},{"type":"number","key":"bonus","label":"پاداش","sensitive":true,"mask":"all"},
              {"type":"text","key":"band","label":"رده","requiredIf":"salary >= 1000"},{"type":"text","key":"grade","label":"درجه","requiredIf":"bonus > 100"}]}
            """);

        // the two records read alike for them, and so do their previews and their pages' notes
        foreach (var person in new[] { reader, clerk })
        {
            Assert.Equal(Text((await person.GetJson($"/api/forms/{listId}/records/{empty}"))["record"]!["data"]!),
                Text((await person.GetJson($"/api/forms/{listId}/records/{filled}"))["record"]!["data"]!));
            var a = await person.GetJson($"/api/forms/{listId}/records/{filled}/upgrade");
            var b = await person.GetJson($"/api/forms/{listId}/records/{empty}/upgrade");
            foreach (var part in new[] { "data", "refused", "errors", "canMove" }) Assert.Equal(Text(b[part]!), Text(a[part]!));
            Assert.NotNull(a["refused"]!["$hidden"]);
            Assert.Equal(Text((await person.GetJson($"/api/forms/{listId}/records/{empty}"))["upgrade"]!),
                Text((await person.GetJson($"/api/forms/{listId}/records/{filled}"))["upgrade"]!));
        }
        // nor does the clerk's move or edit of them: neither moves, whatever the memo holds
        Assert.NotNull((await Fails(Move(clerk, listId, empty, new { }), HttpStatusCode.UnprocessableEntity))["errors"]!["memo"]);
        Assert.NotNull((await Fails(Move(clerk, listId, filled, new { }), HttpStatusCode.UnprocessableEntity))["errors"]!["memo"]);
        Assert.Equal(HttpStatusCode.OK, (await Put(clerk, listId, empty, new { data = new { name = "ب" } })).StatusCode);
        Assert.Equal(1, (await Stored(empty)).FormVersion);

        // the designer reads both: their preview tells what the current version asks of each, and they move them
        var asked = (await admin.GetJson($"/api/forms/{listId}/records/{filled}/upgrade"))["errors"]!;
        Assert.NotNull(asked["band"]);
        Assert.NotNull(asked["grade"]);
        Assert.Equal(HttpStatusCode.OK, (await Move(admin, listId, empty, new { })).StatusCode);
        Assert.Equal(2, (await Stored(empty)).FormVersion);
    }

    [DbFact]
    public async Task OnlyAPersonWhoMayEditARecordLearnsWhyItWouldNotMove()
    {
        var admin = await Admin();
        var (reader, readerId) = await User("upg_noedit");
        var (clerk, clerkId) = await User("upg_noedit_clerk");
        var ws = await FormsKit.Workspace(admin, "upg-noedit");
        // version 2 masks the account less: its move is refused to everyone but the designer
        var listId = await FormsKit.Form(admin, ws, "upg-noedit", """
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"account","label":"حساب","sensitive":true,"mask":"all"}]}
            """);
        var sec = await FormsKit.SecurableOf(admin, listId);
        await FormsKit.Grant(admin, sec, readerId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, sec, clerkId, BuiltinLevels.ContributeLevel.Id);
        var rid = await Create(admin, listId, new { name = "الف", account = "AB-123456" });
        var inCase = await Create(admin, listId, new { name = "ب" });
        await app.Database.Db.Exec("update forms.records set process_instance_id = gen_random_uuid() where id = @id", new { id = inCase });
        await Publish(admin, listId, """
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"text","key":"account","label":"حساب","sensitive":true}]}
            """);

        // the reader may read the records, not change them: refused as an edit is, before anything of the move is decided
        foreach (var record in new[] { rid, inCase })
        {
            Assert.Null((await Fails(Move(reader, listId, record, new { }), HttpStatusCode.Forbidden))["errors"]);
            await Fails(reader.PostAsJsonAsync($"/api/forms/{listId}/validate", new { recordId = record, data = new { name = "ج" }, formVersion = 2 }),
                HttpStatusCode.Forbidden);
        }
        // whoever may edit it is told why it does not move
        Assert.NotNull((await Fails(Move(clerk, listId, rid, new { }), HttpStatusCode.UnprocessableEntity))["errors"]!["account"]);
        var check = await clerk.PostAsJsonAsync($"/api/forms/{listId}/validate", new { recordId = rid, data = new { name = "ج" }, formVersion = 2 });
        Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        Assert.False((await check.Content.ReadFromJsonAsync<JsonObject>())!["valid"]!.GetValue<bool>());
        Assert.Equal(1, (await Stored(rid)).FormVersion);
    }

    [DbFact]
    public async Task AMoveTakesTheRecordAsThePersonSawItAndNothingOfAnArchivedWorkspace()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "upg-stale");
        var formId = await FormsKit.Form(admin, ws, "upg-stale", """{"components":[{"type":"text","key":"a","label":"الف"}]}""", kind: "form");
        var rid = await Create(admin, formId, new { a = "۱" });
        await Publish(admin, formId, """{"components":[{"type":"text","key":"a","label":"الف"},{"type":"text","key":"b","label":"ب"}]}""");

        // the current version the person saw is not current any more
        Assert.Equal("form_version_changed", (await Fails(Move(admin, formId, rid, new { formVersion = 1 }), HttpStatusCode.Conflict))["code"]!.GetValue<string>());
        // the record changed since they saw it
        Assert.Equal("version_conflict", (await Fails(Move(admin, formId, rid, new { version = 7 }), HttpStatusCode.Conflict))["code"]!.GetValue<string>());
        // a pair that is not a field of the current version
        Assert.Equal(HttpStatusCode.BadRequest, (await Move(admin, formId, rid, new { mapping = new[] { new { from = "a", to = "a" } } })).StatusCode);

        // an archived workspace is frozen: its records do not move
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/api/workspaces/{ws}/archive", null)).StatusCode);
        Assert.Equal(WorkspaceGuard.Code, (await Fails(Move(admin, formId, rid, new { }), HttpStatusCode.Conflict))["code"]!.GetValue<string>());
        Assert.False((await admin.GetJson($"/api/forms/{formId}/records/{rid}"))["upgrade"]!["canMove"]!.GetValue<bool>());
        Assert.Equal(1, (await Stored(rid)).FormVersion);
    }
}
