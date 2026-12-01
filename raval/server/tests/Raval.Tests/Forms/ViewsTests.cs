using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Tests.Bpm;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Board, calendar and timeline views (docs/spec/WORK.md §A): saved layouts, board columns and date windows under the
/// records page's own security (row filters, unique permissions, field access, sensitive fields), and moves (PATCH)
/// validated and recorded like any edit.
/// </summary>
public class ViewsTests(TestApp app) : IClassFixture<TestApp>
{
    private const string BranchFilter = """{"field":"branch","op":"eq","ref":"user.attributes.branch"}""";

    private sealed class World
    {
        public HttpClient Admin = null!, U1 = null!, U2 = null!, Reader = null!, Designer = null!, Sens = null!, Reviewer = null!;
        public Guid U1Id, U2Id, ReviewerId, Workspace;
        /// <summary>The loans of the counting tests (never changed) and a second loan form for moves.</summary>
        public Guid Loans, Moves;
        public readonly Dictionary<string, Guid> R = [];
    }

    // xUnit makes a new instance per test: the world is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, World> Worlds = [];

    private static string Schema(Guid u1) => $$$"""
        {"components":[
          {"type":"text","key":"customer","label":"مشتری","required":true},
          {"type":"currency","key":"amount","label":"مبلغ","required":true},
          {"type":"select","key":"status","label":"وضعیت وام","required":true,"options":[
            {"value":"new","label":"ثبت‌شده"},{"value":"review","label":"در حال بررسی"},{"value":"approved","label":"تأییدشده"},{"value":"rejected","label":"ردشده"}]},
          {"type":"textarea","key":"rejectReason","label":"دلیل رد","requiredIf":"status == 'rejected'"},
          {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
          {"type":"date","key":"start","label":"آغاز"},
          {"type":"date","key":"due","label":"سررسید"},
          {"type":"datetime","key":"meeting","label":"جلسه"},
          {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
          {"type":"select","key":"risk","label":"ریسک","sensitive":true,"options":[{"value":"low","label":"کم"},{"value":"high","label":"زیاد"}]},
          {"type":"date","key":"privateDate","label":"تاریخ خصوصی","sensitive":true},
          {"type":"select","key":"grade","label":"درجهٔ داخلی","options":[{"value":"g1","label":"یک"},{"value":"g2","label":"دو"}],
           "access":{"hiddenFor":[{"type":"user","id":"{{{u1}}}","name":"u1"}]}},
          {"type":"date","key":"secretDate","label":"تاریخ داخلی","access":{"hiddenFor":[{"type":"user","id":"{{{u1}}}","name":"u1"}]}},
          {"type":"text","key":"officer","label":"کارشناس","access":{"readOnlyFor":[{"type":"user","id":"{{{u1}}}","name":"u1"}]}},
          {"type":"text","key":"lockedNote","label":"یادداشت تأیید","readOnlyIf":"status == 'approved'"},
          {"type":"user","key":"assignee","label":"مسئول"}
        ]}
        """;

    private async Task<World> Init()
    {
        if (Worlds.TryGetValue(app, out var existing)) return existing;
        var w = new World();
        await app.CreateUser("vw_admin", admin: true);
        w.U1Id = await app.CreateUser("vw_u1", displayName: "کاربر شعبهٔ الف");
        w.U2Id = await app.CreateUser("vw_u2", displayName: "کاربر شعبهٔ ب");
        var readerId = await app.CreateUser("vw_reader", displayName: "خواننده");
        var designerId = await app.CreateUser("vw_designer", displayName: "طراح فهرست");
        var sensId = await app.CreateUser("vw_sens", displayName: "کارشناس داده‌های حساس");
        w.ReviewerId = await app.CreateUser("vw_reviewer", displayName: "کارشناس بررسی");
        await FormsKit.SetAttributes(app, w.U1Id, """{"branch":"A"}""");
        await FormsKit.SetAttributes(app, w.U2Id, """{"branch":"B"}""");
        w.Admin = await app.Login("vw_admin");
        w.Workspace = await FormsKit.Workspace(w.Admin, "views");

        async Task<Guid> LoanForm(string key)
        {
            var id = await FormsKit.Form(w.Admin, w.Workspace, key, Schema(w.U1Id));
            var sid = await FormsKit.SecurableOf(w.Admin, id);
            await FormsKit.Grant(w.Admin, sid, w.U1Id, BuiltinLevels.ContributeLevel.Id, BranchFilter);
            await FormsKit.Grant(w.Admin, sid, w.U2Id, BuiltinLevels.ContributeLevel.Id, BranchFilter);
            await FormsKit.Grant(w.Admin, sid, readerId, BuiltinLevels.ReadLevel.Id);
            await FormsKit.Grant(w.Admin, sid, designerId, BuiltinLevels.Edit.Id);
            await FormsKit.Grant(w.Admin, sid, sensId, BuiltinLevels.FullControl.Id);
            return id;
        }
        w.Loans = await LoanForm("loans");
        w.Moves = await LoanForm("loan-moves");

        async Task Add(string name, object data) => w.R[name] = Guid.Parse((await FormsKit.Create(w.Admin, w.Loans, data))["id"]!.GetValue<string>());
        await Add("L1", new { customer = "الف ۱", amount = 100, status = "new", branch = "A", start = "2025-12-01", due = "2025-12-05", meeting = "2025-11-30T21:00:00Z",
            nationalCode = "0499370899", risk = "low", grade = "g1", secretDate = "2025-12-01", privateDate = "2025-12-01" });
        await Add("L2", new { customer = "الف ۲", amount = 200, status = "review", branch = "A", start = "2025-11-20", due = "2025-12-03", risk = "high", grade = "g2" });
        await Add("L3", new { customer = "ب ۱", amount = 300, status = "review", branch = "B", start = "2025-12-10", due = "2025-12-12", risk = "low" });
        await Add("L4", new { customer = "ب ۲", amount = 400, status = "approved", branch = "B", start = "2026-01-05" });
        await Add("L5", new { customer = "الف ۳", amount = 500, status = "approved", branch = "A" });
        // L6: branch A, but unique permissions without anyone's access (only system administrators read it)
        await Add("L6", new { customer = "الف ۴", amount = 600, status = "new", branch = "A", start = "2025-12-02", risk = "low" });
        var s6 = (await w.Admin.PostJson($"/api/forms/{w.Loans}/records/{w.R["L6"]}/securable", new { }))["securableId"]!.GetValue<string>();
        await w.Admin.PostJson($"/api/securables/{s6}/inheritance", new { action = "break", copy = false });
        // L7: unique permissions that let vw_sens contribute but withhold ViewSensitive, which the form gives them
        await Add("L7", new { customer = "ب ۳", amount = 700, status = "new", branch = "B", risk = "high" });
        var s7 = (await w.Admin.PostJson($"/api/forms/{w.Loans}/records/{w.R["L7"]}/securable", new { }))["securableId"]!.GetValue<string>();
        await w.Admin.PostJson($"/api/securables/{s7}/inheritance", new { action = "break", copy = false });
        await FormsKit.Grant(w.Admin, Guid.Parse(s7), sensId, BuiltinLevels.ContributeLevel.Id);

        w.U1 = await app.Login("vw_u1");
        w.U2 = await app.Login("vw_u2");
        w.Reader = await app.Login("vw_reader");
        w.Designer = await app.Login("vw_designer");
        w.Sens = await app.Login("vw_sens");
        w.Reviewer = await app.Login("vw_reviewer");
        Worlds[app] = w;
        return w;
    }

    // ------------------------------------------------------------------------------------------ helpers

    private static Task<JsonNode> Board(HttpClient c, Guid form, object group, object? extra = null)
    {
        var body = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(extra ?? new { }))!.AsObject();
        body["group"] = JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(group));
        return c.PostJson($"/api/forms/{form}/records/query", body);
    }

    private static Task<HttpResponseMessage> TryQuery(HttpClient c, Guid form, object body) => c.PostAsJsonAsync($"/api/forms/{form}/records/query", body);

    private static Dictionary<string, long> Counts(JsonNode board) =>
        board["groups"]!.AsArray().ToDictionary(g => g!["value"]?.GetValue<string>() ?? "(none)", g => g!["count"]!.GetValue<long>());

    private static List<string> Customers(JsonNode list) =>
        list["items"]!.AsArray().Select(i => i!["data"]!["customer"]!.GetValue<string>()).OrderBy(x => x, StringComparer.Ordinal).ToList();

    private static Task<HttpResponseMessage> Patch(HttpClient c, Guid form, Guid record, object set, int? expectedVersion) =>
        c.PatchAsJsonAsync($"/api/forms/{form}/records/{record}", new { set, expectedVersion });

    private static async Task<int> Version(HttpClient c, Guid form, Guid record) =>
        (await c.GetJson($"/api/forms/{form}/records/{record}"))["record"]!["version"]!.GetValue<int>();

    private async Task<Guid> NewMove(World w, object data) =>
        Guid.Parse((await FormsKit.Create(w.Admin, w.Moves, data))["id"]!.GetValue<string>());

    private static async Task<(int Status, JsonNode Body)> Fail(Task<HttpResponseMessage> call)
    {
        var r = await call;
        return ((int)r.StatusCode, JsonNode.Parse(await r.Content.ReadAsStringAsync())!);
    }

    // ------------------------------------------------------------------------------------------ saved views

    [DbFact]
    public async Task ALoanFormWithAStatusSelectShowsAsABoard()
    {
        var w = await Init();
        // a shared board view: columns from the status options with a WIP limit, branch swimlanes, card fields, colour
        var viewId = Guid.Parse((await w.Admin.PostJson($"/api/forms/{w.Loans}/views", new
        {
            name = "بورد وام‌ها",
            shared = true,
            isDefault = false,
            definition = new
            {
                layout = "board",
                columns = new[] { "$number", "customer" },
                board = new
                {
                    field = "status",
                    columns = new object[] { new { value = "new", wip = 2 }, new { value = "review", label = "بررسی" }, new { value = "approved" }, new { value = (string?)null, label = "بی‌وضعیت" } },
                    swimlane = "branch",
                    cardFields = new[] { "amount", "branch" },
                    colorField = "branch",
                },
            },
        }))["id"]!.GetValue<string>());
        var saved = (await w.Admin.GetJson($"/api/forms/{w.Loans}/views")).AsArray().Single(v => v!["id"]!.GetValue<string>() == viewId.ToString())!["definition"]!;
        Assert.Equal("board", saved["layout"]!.GetValue<string>());
        Assert.Equal("status", saved["board"]!["field"]!.GetValue<string>());
        Assert.Equal(2, saved["board"]!["columns"]![0]!["wip"]!.GetValue<int>());
        Assert.Null(saved["board"]!["columns"]![3]!["value"]);
        Assert.Equal("branch", saved["board"]!["swimlane"]!.GetValue<string>());
        Assert.Null(saved["calendar"]);

        // the columns: every status with its count and first cards, presented (masked) as in the table
        var board = await Board(w.Admin, w.Loans, new { field = "status", limit = 10 }, new { viewId });
        var counts = Counts(board);
        Assert.Equal(3, counts["new"]);
        Assert.Equal(2, counts["review"]);
        Assert.Equal(2, counts["approved"]);
        Assert.Equal(7, board["total"]!.GetValue<long>());
        var review = board["groups"]!.AsArray().Single(g => g!["value"]!.GetValue<string>() == "review")!;
        Assert.Equal("در حال بررسی", review["label"]!.GetValue<string>());
        Assert.Equal(2, review["records"]!.AsArray().Count);
        Assert.All(board["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray()), r => Assert.True(r!["editable"]!.GetValue<bool>()));

        // swimlanes: one group per (status, branch)
        var lanes = await Board(w.Admin, w.Loans, new { field = "status", lane = "branch", limit = 10 });
        var reviewA = lanes["groups"]!.AsArray().Single(g => g!["value"]!.GetValue<string>() == "review" && g["lane"]!.GetValue<string>() == "A")!;
        Assert.Equal(1, reviewA["count"]!.GetValue<long>());
        Assert.Equal("الف", reviewA["laneLabel"]!.GetValue<string>());
        Assert.Equal("branch", lanes["lane"]!.GetValue<string>());

        // a column loads further cards on its own (per-column paging)
        var more = await Board(w.Admin, w.Loans, new { field = "status", limit = 1, offset = 1, values = new[] { "review" } });
        var only = more["groups"]!.AsArray().Single()!;
        Assert.Equal("review", only["value"]!.GetValue<string>());
        Assert.Equal(2, only["count"]!.GetValue<long>());
        Assert.Single(only["records"]!.AsArray());
        // «بدون مقدار» is asked for with null
        var none = await Board(w.Admin, w.Loans, new { field = "risk", limit = 5, values = new string?[] { null } });
        Assert.Equal(2, none["groups"]!.AsArray().Single()!["count"]!.GetValue<long>());   // L4, L5 have no risk
        Assert.Equal("بدون مقدار", none["groups"]![0]!["label"]!.GetValue<string>());

        // the owner and the status are board fields too; a text field is not
        var owners = await Board(w.Admin, w.Loans, new { field = "$owner", limit = 1 });
        Assert.Equal("vw_admin", owners["groups"]![0]!["label"]!.GetValue<string>());
        Assert.Equal(400, (int)(await TryQuery(w.Admin, w.Loans, new { group = new { field = "customer" } })).StatusCode);
    }

    [DbFact]
    public async Task ViewDefinitionsAreValidatedAgainstTheFormsFields()
    {
        var w = await Init();
        async Task<JsonNode> Errors(object definition)
        {
            var r = await w.Admin.PostAsJsonAsync($"/api/forms/{w.Loans}/views", new { name = "نادرست", shared = false, isDefault = false, definition });
            Assert.Equal(422, (int)r.StatusCode);
            return (await FormsKit.ErrorBody(r))["errors"]!;
        }
        Assert.NotNull((await Errors(new { layout = "kanban" }))["layout"]);
        Assert.NotNull((await Errors(new { layout = "board" }))["board"]);                                         // the chosen layout needs its options
        Assert.Contains("مناسب نیست", (await Errors(new { layout = "board", board = new { field = "customer" } }))["board.field"]![0]!.GetValue<string>());
        Assert.NotNull((await Errors(new { layout = "board", board = new { field = "status", columns = new[] { new { value = "lost" } } } }))["board.columns"]);
        Assert.NotNull((await Errors(new { layout = "board", board = new { field = "status", columns = new[] { new { value = "new", wip = -3 } } } }))["board.columns"]);
        Assert.NotNull((await Errors(new { layout = "board", board = new { field = "status", swimlane = "status" } }))["board.swimlane"]);
        Assert.NotNull((await Errors(new { layout = "board", board = new { field = "status", cardFields = new[] { "nothing" } } }))["board.cardFields"]);
        Assert.NotNull((await Errors(new { layout = "calendar", calendar = new { start = "customer" } }))["calendar.start"]);
        Assert.NotNull((await Errors(new { layout = "timeline", timeline = new { start = "start" } }))["timeline.end"]);
        Assert.NotNull((await Errors(new { layout = "table", rql = "مبلغ >" }))["rql"]);

        // a calendar on a system date and a timeline over two date fields are fine; options of other layouts are kept
        var id = (await w.Admin.PostJson($"/api/forms/{w.Loans}/views", new
        {
            name = "تقویم", shared = false, isDefault = false,
            definition = new { layout = "calendar", calendar = new { start = "$createdAt", colorField = "$status" }, timeline = new { start = "start", end = "due", groupBy = "branch" } },
        }))["id"]!.GetValue<string>();
        var def = (await w.Admin.GetJson($"/api/forms/{w.Loans}/views")).AsArray().Single(v => v!["id"]!.GetValue<string>() == id)!["definition"]!;
        Assert.Equal("calendar", def["layout"]!.GetValue<string>());
        Assert.Equal("$createdAt", def["calendar"]!["start"]!.GetValue<string>());
        Assert.Equal("due", def["timeline"]!["end"]!.GetValue<string>());
        Assert.Equal("branch", def["timeline"]!["groupBy"]!.GetValue<string>());
    }

    [DbFact]
    public async Task OldSavedViewsStillLoadAsTables()
    {
        var w = await Init();
        // a view saved before layouts existed (no layout, no RQL text, no options)
        var oldId = Guid.CreateVersion7();
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("""
                insert into forms.views (id, form_id, name, owner_id, definition, is_default)
                values (@id, @formId, 'نمای قدیمی', null, cast(@def as jsonb), false)
                """, new
            {
                id = oldId, formId = w.Loans,
                def = """{"columns":["$number","customer","amount"],"filter":{"field":"branch","op":"eq","value":"A"},"sort":[{"field":"amount","dir":"desc"}],"groupBy":"status","pageSize":20}""",
            });
        var listed = (await w.Admin.GetJson($"/api/forms/{w.Loans}/views")).AsArray().Single(v => v!["id"]!.GetValue<string>() == oldId.ToString())!;
        Assert.Equal("table", listed["definition"]!["layout"]!.GetValue<string>());
        Assert.Equal(3, listed["definition"]!["columns"]!.AsArray().Count);

        var page = await FormsKit.List(w.Admin, w.Loans, new { viewId = oldId });
        Assert.Equal(4, page["total"]!.GetValue<long>());                                       // branch A: L1, L2, L5, L6
        Assert.Equal(20, page["pageSize"]!.GetValue<int>());
        Assert.Equal("table", page["view"]!["definition"]!["layout"]!.GetValue<string>());
        Assert.NotNull(page["groups"]);                                                         // its group by still counts
        var amounts = page["items"]!.AsArray().Select(i => i!["data"]!["amount"]!.GetValue<long>()).ToList();
        Assert.Contains(600L, amounts);

        // saving it again (e.g. renaming) keeps it a table
        await w.Admin.PutJson($"/api/forms/{w.Loans}/views/{oldId}", new { name = "نمای قدیمی ۲", shared = true, isDefault = false, definition = listed["definition"] });
        var again = (await w.Admin.GetJson($"/api/forms/{w.Loans}/views")).AsArray().Single(v => v!["id"]!.GetValue<string>() == oldId.ToString())!;
        Assert.Equal("table", again["definition"]!["layout"]!.GetValue<string>());
    }

    [DbFact]
    public async Task SavedViewsKeepTheirRqlText()
    {
        var w = await Init();
        var id = (await w.Admin.PostJson($"/api/forms/{w.Loans}/views", new
        {
            name = "مبلغ‌های بالا", shared = false, isDefault = false,
            definition = new { layout = "board", rql = "مبلغ >= 300 ORDER BY مبلغ DESC", board = new { field = "status" } },
        }))["id"]!.GetValue<string>();
        var def = (await w.Admin.GetJson($"/api/forms/{w.Loans}/views")).AsArray().Single(v => v!["id"]!.GetValue<string>() == id)!["definition"]!;
        Assert.Equal("مبلغ >= 300 ORDER BY مبلغ DESC", def["rql"]!.GetValue<string>());

        // the view's text runs by itself (in every layout), the request's own text replaces it, an empty one clears it
        Assert.Equal(5, (await FormsKit.List(w.Admin, w.Loans, new { viewId = id }))["total"]!.GetValue<long>());       // 300…700
        Assert.Equal(5, (await Board(w.Admin, w.Loans, new { field = "status" }, new { viewId = id }))["total"]!.GetValue<long>());
        Assert.Equal(2, (await FormsKit.List(w.Admin, w.Loans, new { viewId = id, rql = "amount >= 600" }))["total"]!.GetValue<long>());
        Assert.Equal(7, (await FormsKit.List(w.Admin, w.Loans, new { viewId = id, rql = "" }))["total"]!.GetValue<long>());
        // the same in the address (the list's GET and the export link): an empty rql= clears the view's text
        Assert.Equal(7, (await w.Admin.GetJson($"/api/forms/{w.Loans}/records?viewId={id}&rql="))["total"]!.GetValue<long>());
        Assert.Equal(5, (await w.Admin.GetJson($"/api/forms/{w.Loans}/records?viewId={id}"))["total"]!.GetValue<long>());
        var first = (await FormsKit.List(w.Admin, w.Loans, new { viewId = id }))["items"]![0]!["data"]!["amount"]!.GetValue<long>();
        Assert.Equal(700, first);                                                                // its ORDER BY too
        // the RQL only narrows what the person may read
        Assert.Equal(1, (await FormsKit.List(w.U1, w.Loans, new { rql = "amount >= 300" }))["total"]!.GetValue<long>()); // L5
    }

    // ------------------------------------------------------------------------------------------ security of columns and windows

    [DbFact]
    public async Task CountsNeverIncludeHiddenRecords()
    {
        var w = await Init();
        // u1: branch A by row filter, L6 withheld by its unique permissions
        var u1 = await Board(w.U1, w.Loans, new { field = "status", limit = 10 });
        Assert.Equal(new Dictionary<string, long> { ["new"] = 1, ["review"] = 1, ["approved"] = 1 }, Counts(u1));
        Assert.Equal(3, u1["total"]!.GetValue<long>());
        Assert.Equal((await FormsKit.List(w.U1, w.Loans))["total"]!.GetValue<long>(), u1["total"]!.GetValue<long>());   // same as the table
        Assert.DoesNotContain(u1["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray()), r => r!["data"]!["customer"]!.GetValue<string>() == "الف ۴");
        // u2: branch B, L7 withheld
        Assert.Equal(new Dictionary<string, long> { ["review"] = 1, ["approved"] = 1 }, Counts(await Board(w.U2, w.Loans, new { field = "status" })));
        // swimlanes by owner and RQL narrow the same readable set
        Assert.Equal(3, (await Board(w.U1, w.Loans, new { field = "status", lane = "$owner" }))["total"]!.GetValue<long>());
        Assert.Equal(new Dictionary<string, long> { ["approved"] = 1 }, Counts(await Board(w.U1, w.Loans, new { field = "status" }, new { rql = "amount >= 300" })));
        // a column asked for explicitly is still trimmed
        Assert.Equal(1, (await Board(w.U1, w.Loans, new { field = "status", values = new[] { "new" } }))["groups"]![0]!["count"]!.GetValue<long>());
        // the calendar window counts the same way
        var window = await FormsKit.List(w.U1, w.Loans, new { window = new { field = "start", from = "2025-12-01", to = "2025-12-31" } });
        Assert.Equal(1, window["total"]!.GetValue<long>());                                     // L1 (not L6, not L3)
        // nothing for an outsider of the form
        await app.CreateUser("vw_outsider");
        var outsider = await app.Login("vw_outsider");
        Assert.Equal(404, (int)(await TryQuery(outsider, w.Loans, new { group = new { field = "status" } })).StatusCode);
    }

    [DbFact]
    public async Task HiddenAndSensitiveFieldsNeitherGroupNorWindow()
    {
        var w = await Init();
        async Task Refused(HttpClient c, object body, string label)
        {
            var (status, error) = await Fail(TryQuery(c, w.Loans, body));
            Assert.Equal(403, status);
            Assert.Contains(label, error["title"]!.GetValue<string>());
            Assert.Null(error["groups"]);
        }
        // a field hidden from u1 (field access) and a sensitive one without ViewSensitive: no columns, lanes or windows
        await Refused(w.U1, new { group = new { field = "grade" } }, "درجهٔ داخلی");
        await Refused(w.U1, new { group = new { field = "status", lane = "grade" } }, "درجهٔ داخلی");
        await Refused(w.U1, new { group = new { field = "risk" } }, "ریسک");
        await Refused(w.Reader, new { group = new { field = "risk" } }, "ریسک");
        await Refused(w.U1, new { window = new { field = "secretDate", from = "2025-12-01", to = "2025-12-31" } }, "تاریخ داخلی");
        await Refused(w.U1, new { window = new { field = "start", end = "secretDate", from = "2025-12-01", to = "2025-12-31" } }, "تاریخ داخلی");
        await Refused(w.Reader, new { window = new { field = "privateDate", from = "2025-12-01", to = "2025-12-31" } }, "تاریخ خصوصی");

        // people who may read them can: the administrator groups by risk; values in the cards stay masked for the others
        var admin = Counts(await Board(w.Admin, w.Loans, new { field = "risk" }));
        Assert.Equal(3, admin["low"]);                                                           // L1, L3, L6
        Assert.Equal(2, admin["high"]);                                                          // L2, L7
        var cards = (await Board(w.U1, w.Loans, new { field = "status", limit = 10 }))["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray()).ToList();
        var l1 = cards.Single(r => r!["data"]!["customer"]!.GetValue<string>() == "الف ۱")!;
        Assert.Equal("••••0899", l1["data"]!["nationalCode"]!.GetValue<string>());
        Assert.Null(l1["data"]!["grade"]);                                                       // hidden for u1: not in the card either
        Assert.Contains("risk", l1["masked"]!.AsArray().Select(x => x!.GetValue<string>()));

        // ViewSensitive on the form does not reach a record whose unique permissions withhold it: vw_sens reads L7 but
        // its risk neither counts in a risk column nor shows in one
        var sens = await Board(w.Sens, w.Loans, new { field = "risk", limit = 10 });
        Assert.Equal(new Dictionary<string, long> { ["low"] = 2, ["high"] = 1, ["(none)"] = 2 }, Counts(sens));
        Assert.DoesNotContain(sens["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray()), r => r!["data"]!["customer"]!.GetValue<string>() == "ب ۳");
        Assert.Equal(6, (await Board(w.Sens, w.Loans, new { field = "status" }))["total"]!.GetValue<long>());   // L7 is still on the status board
    }

    [DbFact]
    public async Task ACalendarShowsRecordsOnTheirJalaliDates()
    {
        var w = await Init();
        async Task<List<string>> Window(object window, HttpClient? c = null) => Customers(await FormsKit.List(c ?? w.Admin, w.Loans, new { window }));

        // آذر ۱۴۰۴ = 2025-11-22 … 2025-12-21: records starting in it, and with an end date those spanning into it (L2)
        Assert.Equal(["الف ۱", "الف ۴", "ب ۱"], await Window(new { field = "start", from = "1404/09/01", to = "1404/09/30" }));
        Assert.Equal(["الف ۱", "الف ۲", "الف ۴", "ب ۱"], await Window(new { field = "start", end = "due", from = "1404/09/01", to = "1404/09/30" }));
        // one Jalali day: ۱۰ آذر ۱۴۰۴ is 2025-12-01 (L1 starts that day; L2 runs through it)
        Assert.Equal(["الف ۱"], await Window(new { field = "start", from = "۱۴۰۴/۰۹/۱۰", to = "۱۴۰۴/۰۹/۱۰" }));
        Assert.Equal(["الف ۱", "الف ۲"], await Window(new { field = "start", end = "due", from = "2025-12-01", to = "2025-12-01" }));
        // a window inside a long item still shows it (it spans the whole window)
        Assert.Equal(["الف ۲"], await Window(new { field = "start", end = "due", from = "2025-11-25", to = "2025-11-26" }));
        // date-times fall on their Tehran day: 2025-11-30T21:00Z is ۱۴۰۴/۰۹/۱۰ 00:30 in Tehran
        Assert.Equal(["الف ۱"], await Window(new { field = "meeting", from = "2025-12-01", to = "2025-12-01" }));
        Assert.Empty(await Window(new { field = "meeting", from = "2025-11-30", to = "2025-11-30" }));
        // system dates: every record was created today (Tehran)
        var today = DateTime.UtcNow.AddMinutes(210).ToString("yyyy-MM-dd");
        Assert.Equal(7, (await FormsKit.List(w.Admin, w.Loans, new { window = new { field = "$createdAt", from = today, to = today } }))["total"]!.GetValue<long>());
        // records come earliest first, editable flags included
        var list = await FormsKit.List(w.Admin, w.Loans, new { window = new { field = "start", end = "due", from = "1404/09/01", to = "1404/09/30" } });
        Assert.Equal("الف ۲", list["items"]![0]!["data"]!["customer"]!.GetValue<string>());
        Assert.True(list["items"]![0]!["editable"]!.GetValue<bool>());
        // a reader sees the same days, without edit rights
        var read = await FormsKit.List(w.Reader, w.Loans, new { window = new { field = "start", from = "1404/09/01", to = "1404/09/30" } });
        Assert.Equal(2, read["total"]!.GetValue<long>());                                       // L1, L3 (L6 is unique)
        Assert.All(read["items"]!.AsArray(), i => Assert.False(i!["editable"]!.GetValue<bool>()));
        // nonsense windows are refused
        Assert.Equal(400, (int)(await TryQuery(w.Admin, w.Loans, new { window = new { field = "start", from = "2025-12-31", to = "2025-12-01" } })).StatusCode);
        Assert.Equal(400, (int)(await TryQuery(w.Admin, w.Loans, new { window = new { field = "customer", from = "2025-12-01", to = "2025-12-31" } })).StatusCode);
        Assert.Equal(400, (int)(await TryQuery(w.Admin, w.Loans, new { window = new { field = "start", from = "دیروز", to = "2025-12-31" } })).StatusCode);
    }

    // ------------------------------------------------------------------------------------------ moves (PATCH)

    [DbFact]
    public async Task DraggingACardChangesTheFieldAndItsHistory()
    {
        var w = await Init();
        var id = await NewMove(w, new { customer = "انتقال ۱", amount = 1000, status = "new", branch = "A" });
        var v = await Version(w.U1, w.Moves, id);
        var r = await (await Patch(w.U1, w.Moves, id, new { status = "review" }, v)).Json();
        Assert.Equal(v + 1, r["version"]!.GetValue<int>());
        Assert.Equal("review", r["record"]!["data"]!["status"]!.GetValue<string>());
        Assert.True(r["record"]!["editable"]!.GetValue<bool>());
        var history = (await w.Admin.GetJson($"/api/forms/{w.Moves}/records/{id}/history")).AsArray();
        var change = history[0]!["changes"]!["status"]!;
        Assert.Equal("update", history[0]!["action"]!.GetValue<string>());
        Assert.Equal("new", change["from"]!.GetValue<string>());
        Assert.Equal("review", change["to"]!.GetValue<string>());
        Assert.Equal("کاربر شعبهٔ الف", history[0]!["changedByName"]!.GetValue<string>());
        // the same move again changes nothing (no new version, no history)
        var same = await (await Patch(w.U1, w.Moves, id, new { status = "review" }, v + 1)).Json();
        Assert.Equal(v + 1, same["version"]!.GetValue<int>());
        Assert.Equal(history.Count, (await w.Admin.GetJson($"/api/forms/{w.Moves}/records/{id}/history")).AsArray().Count);
        // a calendar drag moves both dates; the audit log has the update
        var moved = await (await Patch(w.U1, w.Moves, id, new { start = "1404/09/15", due = "2025-12-10" }, v + 1)).Json();
        Assert.Equal("2025-12-06", moved["record"]!["data"]!["start"]!.GetValue<string>());
        Assert.Equal("2025-12-10", moved["record"]!["data"]!["due"]!.GetValue<string>());
        await using var c = await app.Database.Db.OpenAsync();
        Assert.True(await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = 'record.updated' and object_id = @id", new { id = id.ToString() }) >= 2);
    }

    [DbFact]
    public async Task ACardWhoseRequiredFieldIsEmptyInTheTargetStateIsRefused()
    {
        var w = await Init();
        var id = await NewMove(w, new { customer = "انتقال ۲", amount = 2000, status = "review", branch = "A" });
        var v = await Version(w.U1, w.Moves, id);
        // «ردشده» needs a reason (requiredIf): the move is refused with the form's own message, nothing changes
        var (status, error) = await Fail(Patch(w.U1, w.Moves, id, new { status = "rejected" }, v));
        Assert.Equal(422, status);
        Assert.Equal("«دلیل رد» لازم است.", error["errors"]!["rejectReason"]![0]!.GetValue<string>());
        var stored = (await w.Admin.GetJson($"/api/forms/{w.Moves}/records/{id}"))["record"]!;
        Assert.Equal("review", stored["data"]!["status"]!.GetValue<string>());
        Assert.Equal(v, stored["version"]!.GetValue<int>());
        // with the reason the move goes through
        var ok = await (await Patch(w.U1, w.Moves, id, new { status = "rejected", rejectReason = "سابقهٔ نامناسب" }, v)).Json();
        Assert.Equal("rejected", ok["record"]!["data"]!["status"]!.GetValue<string>());

        // a draft moved to «ثبت‌شده» ($status) is validated whole and numbered; back to draft is not a transition
        var draft = Guid.Parse((await FormsKit.Create(w.U1, w.Moves, new { customer = "پیش‌نویس", status = "new", branch = "A" }, "draft"))["id"]!.GetValue<string>());
        var dv = await Version(w.U1, w.Moves, draft);
        var (s2, e2) = await Fail(Patch(w.U1, w.Moves, draft, new Dictionary<string, object> { ["$status"] = "submitted" }, dv));
        Assert.Equal(422, s2);
        Assert.Equal("«مبلغ» لازم است.", e2["errors"]!["amount"]![0]!.GetValue<string>());
        var submitted = await (await Patch(w.U1, w.Moves, draft, new Dictionary<string, object> { ["$status"] = "submitted", ["amount"] = 50 }, dv)).Json();
        Assert.Equal("submitted", submitted["record"]!["status"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(submitted["record"]!["number"]!.GetValue<string>()));
        Assert.Equal(400, (await Fail(Patch(w.U1, w.Moves, draft, new Dictionary<string, object> { ["$status"] = "draft" }, dv + 1))).Status);

        // a value the form's rules keep read-only in the new state is refused, not silently dropped
        var approved = await NewMove(w, new { customer = "انتقال ۳", amount = 3000, status = "review", branch = "A" });
        var av = await Version(w.U1, w.Moves, approved);
        var (s3, e3) = await Fail(Patch(w.U1, w.Moves, approved, new { status = "approved", lockedNote = "پس از تأیید" }, av));
        Assert.Equal(422, s3);
        Assert.Contains("یادداشت تأیید", e3["title"]!.GetValue<string>());
        Assert.Equal("review", (await w.Admin.GetJson($"/api/forms/{w.Moves}/records/{approved}"))["record"]!["data"]!["status"]!.GetValue<string>());
    }

    [DbFact]
    public async Task APersonWithoutEditPermissionCannotMove()
    {
        var w = await Init();
        var a = await NewMove(w, new { customer = "انتقال ۴", amount = 4000, status = "new", branch = "A" });
        var b = await NewMove(w, new { customer = "انتقال ۵", amount = 5000, status = "new", branch = "B" });
        var v = await Version(w.Admin, w.Moves, a);
        // the reader reads but may not edit: refused, and the board says so beforehand
        var (status, error) = await Fail(Patch(w.Reader, w.Moves, a, new { status = "review" }, v));
        Assert.Equal(403, status);
        Assert.Equal("اجازهٔ ویرایش این رکورد را ندارید.", error["title"]!.GetValue<string>());
        var readerCards = (await Board(w.Reader, w.Moves, new { field = "status" }))["groups"]!.AsArray().SelectMany(g => g!["records"]!.AsArray()).ToList();
        Assert.NotEmpty(readerCards);
        Assert.All(readerCards, r => Assert.False(r!["editable"]!.GetValue<bool>()));
        // u1 does not even learn that branch B's record exists
        Assert.Equal(404, (await Fail(Patch(w.U1, w.Moves, b, new { status = "review" }, 1))).Status);
        // fields u1 may not change: read-only and hidden for them (field access)
        var (s1, e1) = await Fail(Patch(w.U1, w.Moves, a, new { officer = "خودم" }, v));
        Assert.Equal(403, s1);
        Assert.Equal("«کارشناس» برای شما قابل ویرایش نیست.", e1["title"]!.GetValue<string>());
        Assert.Equal(403, (await Fail(Patch(w.U1, w.Moves, a, new { grade = "g1" }, v))).Status);
        // system fields, unknown fields and a missing version
        Assert.Equal(400, (await Fail(Patch(w.U1, w.Moves, a, new Dictionary<string, object> { ["$createdAt"] = "2025-01-01" }, v))).Status);
        Assert.Equal(400, (await Fail(Patch(w.U1, w.Moves, a, new { nothing = 1 }, v))).Status);
        Assert.Equal(400, (await Fail(Patch(w.U1, w.Moves, a, new { status = "review" }, null))).Status);
        // the owner changes only with list design rights
        var (s4, e4) = await Fail(Patch(w.U1, w.Moves, a, new Dictionary<string, object> { ["$owner"] = w.U2Id.ToString() }, v));
        Assert.Equal(403, s4);
        Assert.Contains("طراحی فهرست", e4["title"]!.GetValue<string>());
        var owned = await (await Patch(w.Designer, w.Moves, a, new Dictionary<string, object> { ["$owner"] = w.U2Id.ToString() }, v)).Json();
        Assert.Equal(w.U2Id.ToString(), owned["record"]!["ownerId"]!.GetValue<string>());
        var history = (await w.Admin.GetJson($"/api/forms/{w.Moves}/records/{a}/history")).AsArray();
        Assert.Equal("مالک", history[0]!["changes"]!["$owner"]!["label"]!.GetValue<string>());
        Assert.Equal("کاربر شعبهٔ ب", history[0]!["changes"]!["$owner"]!["to"]!["name"]!.GetValue<string>());
    }

    [DbFact]
    public async Task MovesAreNoOracleOnSensitiveValues()
    {
        var w = await Init();
        var id = await NewMove(w, new { customer = "انتقال ۷", amount = 7000, status = "new", branch = "A", nationalCode = "0499370899" });
        var v = await Version(w.U1, w.Moves, id);
        // u1 may not read the national code: writing the stored value and writing another look the same (a new version)
        var same = await (await Patch(w.U1, w.Moves, id, new { nationalCode = "0499370899" }, v)).Json();
        Assert.Equal(v + 1, same["version"]!.GetValue<int>());
        Assert.Equal("••••0899", same["record"]!["data"]!["nationalCode"]!.GetValue<string>());
        var other = await (await Patch(w.U1, w.Moves, id, new { nationalCode = "0012345679" }, v + 1)).Json();
        Assert.Equal(v + 2, other["version"]!.GetValue<int>());
        Assert.Equal("••••5679", other["record"]!["data"]!["nationalCode"]!.GetValue<string>());
        // the administrator reads it: the same value again changes nothing
        Assert.Equal(v + 2, (await (await Patch(w.Admin, w.Moves, id, new { nationalCode = "0012345679" }, v + 2)).Json())["version"]!.GetValue<int>());
        // a mask is not a value
        var (status, error) = await Fail(Patch(w.U1, w.Moves, id, new { nationalCode = "••••5679" }, v + 2));
        Assert.Equal(422, status);
        Assert.Contains("کد ملی", error["title"]!.GetValue<string>());
    }

    [DbFact]
    public async Task StaleMovesGetTheCurrentVersion()
    {
        var w = await Init();
        var id = await NewMove(w, new { customer = "انتقال ۶", amount = 6000, status = "new", branch = "A" });
        var v = await Version(w.U1, w.Moves, id);
        await (await Patch(w.Admin, w.Moves, id, new { status = "review" }, v)).Json();
        // another person moved the card meanwhile: 409 with the current version, nothing changes
        var (status, error) = await Fail(Patch(w.U1, w.Moves, id, new { status = "approved" }, v));
        Assert.Equal(409, status);
        Assert.Equal(v + 1, error["extra"]!["version"]!.GetValue<int>());
        Assert.Equal("review", (await w.Admin.GetJson($"/api/forms/{w.Moves}/records/{id}"))["record"]!["data"]!["status"]!.GetValue<string>());
        Assert.Equal(409, (await Fail(Patch(w.U1, w.Moves, id, new { status = "review" }, v))).Status);      // even when nothing would change
        // a move that takes the record out of what u1 may read answers without it
        var gone = await (await Patch(w.U1, w.Moves, id, new { branch = "B" }, v + 1)).Json();
        Assert.False(gone["readable"]!.GetValue<bool>());
        Assert.Null(gone["record"]);
    }

    [DbFact]
    public async Task TheOpenStepOfACaseDecidesWhatMoves()
    {
        var w = await Init();
        // a loan process: started with the loan form, then a review step that locks the status and the amount
        var key = "loanflow" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await w.Admin.PostJson("/api/processes", new { workspaceId = w.Workspace, key, name = "گردش وام" }))["id"]!.GetValue<Guid>();
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = "loan-moves" } })}}
            {{B.User("review", new { assignment = B.ToUser(w.ReviewerId), form = new { key = "loan-moves" }, fieldStates = new { status = "readonly", amount = "readonly" } }, "بررسی وام")}}
            {{B.End()}}{{B.Flows("start", "review", "end")}}
            """);
        await w.Admin.PutJson($"/api/processes/{processId}/draft", new { xml });
        await w.Admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        var started = await w.Admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer = "پرونده", amount = 9000, status = "new", branch = "A" } });
        var instanceId = started["instanceId"]!.GetValue<Guid>();
        Guid recordId;
        await using (var c = await app.Database.Db.OpenAsync())
            recordId = await c.ExecuteScalarAsync<Guid>("select id from forms.records where process_instance_id = @instanceId", new { instanceId });
        var v = await Version(w.Admin, w.Moves, recordId);

        // the list designer moves the card only where the open step allows it
        var (status, error) = await Fail(Patch(w.Admin, w.Moves, recordId, new { status = "review" }, v));
        Assert.Equal(403, status);
        Assert.Equal("«وضعیت وام» در مرحلهٔ جاری پروندهٔ این رکورد قابل تغییر نیست.", error["title"]!.GetValue<string>());
        var moved = await (await Patch(w.Admin, w.Moves, recordId, new { start = "2025-12-07" }, v)).Json();
        Assert.Equal("2025-12-07", moved["record"]!["data"]!["start"]!.GetValue<string>());
        // others change a case's record only from the kartable — refused, and the board says so beforehand
        var (s2, e2) = await Fail(Patch(w.U1, w.Moves, recordId, new { start = "2025-12-08" }, v + 1));
        Assert.Equal(403, s2);
        Assert.Contains("پرونده", e2["title"]!.GetValue<string>());
        var u1Card = (await Board(w.U1, w.Moves, new { field = "status", limit = 50 }))["groups"]!.AsArray()
            .SelectMany(g => g!["records"]!.AsArray()).Single(r => r!["id"]!.GetValue<string>() == recordId.ToString())!;
        Assert.False(u1Card["editable"]!.GetValue<bool>());

        // once the case is finished, no step holds the record
        var task = (await w.Reviewer.GetJson("/api/kartable?folder=current"))["items"]!.AsArray().Single(t => t!["instanceId"]!.GetValue<Guid>() == instanceId)!;
        await w.Reviewer.PostJson($"/api/tasks/{task["id"]!.GetValue<Guid>()}/complete", new { data = new { } });
        Assert.Equal("completed", (await w.Admin.GetJson($"/api/instances/{instanceId}"))["instance"]!["status"]!.GetValue<string>());
        var after = await Version(w.Admin, w.Moves, recordId);
        var done = await (await Patch(w.Admin, w.Moves, recordId, new { status = "approved" }, after)).Json();
        Assert.Equal("approved", done["record"]!["data"]!["status"]!.GetValue<string>());
    }
}
