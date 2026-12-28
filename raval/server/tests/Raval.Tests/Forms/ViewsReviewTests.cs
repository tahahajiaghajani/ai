using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Tests.Bpm;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Findings of the views review (docs/spec/WORK.md §A): a move never tells a sensitive value the form's rules lock, a
/// board request is bounded like a table page, a window day with a time that does not exist is a bad request, and a
/// move keeps what the open step of the record's case requires.
/// </summary>
public class ViewsReviewTests(TestApp app) : IClassFixture<TestApp>
{
    private static Task<HttpResponseMessage> Patch(HttpClient c, Guid form, Guid record, object set, int? expectedVersion) =>
        c.PatchAsJsonAsync($"/api/forms/{form}/records/{record}", new { set, expectedVersion });

    private static async Task<int> Version(HttpClient c, Guid form, Guid record) =>
        (await c.GetJson($"/api/forms/{form}/records/{record}"))["record"]!["version"]!.GetValue<int>();

    private static async Task<string> Text(HttpResponseMessage r) => $"{(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}";

    private static async Task<Guid> NewRecord(HttpClient c, Guid form, object data) =>
        Guid.Parse((await FormsKit.Create(c, form, data))["id"]!.GetValue<string>());

    private async Task<JsonNode?> Stored(Guid record)
    {
        await using var c = await app.Database.Db.OpenAsync();
        var data = await c.ExecuteScalarAsync<string>("select data::text from forms.records where id = @record", new { record });
        return JsonNode.Parse(data!);
    }

    // ------------------------------------------------------------------------------------------ sensitive values the rules lock

    [DbFact]
    public async Task AMoveIsNoOracleOnASensitiveValueTheFormsRulesLock()
    {
        await app.CreateUser("rv_admin", admin: true);
        var userId = await app.CreateUser("rv_user", displayName: "کارشناس");
        var admin = await app.Login("rv_admin");
        var ws = await FormsKit.Workspace(admin, "rv-oracle");
        var form = await FormsKit.Form(admin, ws, "rv-secret", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"status","label":"وضعیت","options":[{"value":"new","label":"ثبت‌شده"},{"value":"approved","label":"تأییدشده"}]},
              {"type":"text","key":"secret","label":"کد محرمانه","sensitive":true,"mask":"all","readOnlyIf":"status == 'approved'"},
              {"type":"text","key":"pin","label":"رمز پرونده","sensitive":true,"mask":"all","readOnlyIf":"pin == 'K-1'"}
            ]}
            """);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, form), userId, BuiltinLevels.ContributeLevel.Id);
        var user = await app.Login("rv_user");

        var id = await NewRecord(admin, form, new { customer = "مشتری", status = "new", secret = "S-4821" });
        var v = await Version(admin, form, id);
        (await Patch(admin, form, id, new { status = "approved" }, v)).EnsureSuccessStatusCode();          // the code is locked from now on

        var page = await user.GetJson($"/api/forms/{form}/records/{id}");
        Assert.Equal("••••••", page["record"]!["data"]!["secret"]!.GetValue<string>());
        Assert.True(page["permissions"]!["edit"]!.GetValue<bool>());
        Assert.False(page["permissions"]!["viewSensitive"]!.GetValue<bool>());

        // the record page's full edit answers alike for the stored value and another one
        foreach (var guess in new[] { "S-0000", "S-4821" })
        {
            var put = await user.PutAsJsonAsync($"/api/forms/{form}/records/{id}",
                new { data = new { customer = "مشتری", status = "approved", secret = guess }, version = await Version(user, form, id) });
            Assert.True((int)put.StatusCode == 200, await Text(put));
        }

        // a move of the locked code: refused alike, whether or not the value is the stored one, and nothing changes
        var before = await Version(user, form, id);
        var wrong = await Patch(user, form, id, new { secret = "S-0000" }, before);
        var right = await Patch(user, form, id, new { secret = "S-4821" }, before);
        Assert.True((int)wrong.StatusCode == (int)right.StatusCode, $"wrong guess → {await Text(wrong)}; right guess → {await Text(right)}");
        Assert.Equal(422, (int)right.StatusCode);
        Assert.Equal("«کد محرمانه» در این وضعیت رکورد قابل ویرایش نیست.", (await FormsKit.ErrorBody(right))["title"]!.GetValue<string>());
        Assert.Equal(before, await Version(user, form, id));
        Assert.Equal("S-4821", (await Stored(id))!["secret"]!.GetValue<string>());

        // a rule that reads the sensitive value itself («رمز پرونده» is locked while it is K-1): the answer to a value is the
        // same whatever is stored — it depends on the value asked for, never on the one the person may not read
        var locked = await NewRecord(admin, form, new { customer = "قفل", status = "new", pin = "K-1" });
        var open = await NewRecord(admin, form, new { customer = "باز", status = "new", pin = "Z-9" });
        foreach (var guess in new[] { "K-1", "K-7" })
        {
            var a = await Patch(user, form, locked, new { pin = guess }, await Version(user, form, locked));
            var b = await Patch(user, form, open, new { pin = guess }, await Version(user, form, open));
            Assert.True((int)a.StatusCode == (int)b.StatusCode, $"{guess}: stored K-1 → {await Text(a)}; stored Z-9 → {await Text(b)}");
        }
    }

    // ------------------------------------------------------------------------------------------ board requests are bounded

    [DbFact]
    public async Task OneBoardRequestIsBoundedLikeATablePage()
    {
        await app.CreateUser("rb_admin", admin: true);
        var readerId = await app.CreateUser("rb_reader", displayName: "خواننده");
        var admin = await app.Login("rb_admin");
        var ws = await FormsKit.Workspace(admin, "rv-bounded");
        var options = string.Join(",", Enumerable.Range(0, 300).Select(i => $$"""{"value":"o{{i}}","label":"مرحلهٔ {{i}}"}"""));
        var form = await FormsKit.Form(admin, ws, "rv-many", $$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"stage","label":"مرحله","options":[{{options}}]},
              {"type":"select","key":"desk","label":"میز","options":[{"value":"d1","label":"میز ۱"},{"value":"d2","label":"میز ۲"},{"value":"d3","label":"میز ۳"},{"value":"d4","label":"میز ۴"}]}
            ]}
            """);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, form), readerId, BuiltinLevels.ReadLevel.Id);
        var reader = await app.Login("rb_reader");
        // 20 records in each of the 300 stages, 5 of them at each of the 4 desks
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("""
                insert into forms.records (id, form_id, form_version, data, status)
                select gen_random_uuid(), @form, 1,
                       jsonb_build_object('customer', 'مشتری ' || g, 'stage', 'o' || (g % 300), 'desk', 'd' || (1 + (g / 300) % 4)), 'submitted'
                from generate_series(1, 6000) g
                """, new { form });
        static List<string> Ids(JsonNode? group) => group!["records"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()).ToList();

        // a table page is capped
        Assert.Equal(500, (await FormsKit.List(reader, form, new { pageSize = 100000 }))["items"]!.AsArray().Count);

        // a board request too: every column keeps its count, the cards stop at the request's cap (first columns first)
        var board = await FormsKit.List(reader, form, new { group = new { field = "stage", limit = 100 } });
        var groups = board["groups"]!.AsArray();
        var cards = groups.Sum(g => g!["records"]!.AsArray().Count);
        Assert.True(cards <= 1000, $"one board request returned {cards} cards");
        var cap = board["cap"]!.GetValue<int>();
        Assert.True(cards <= cap && cap <= 1000, $"one board request returned {cards} cards (cap {cap})");
        Assert.Equal(300, groups.Count);
        Assert.Equal(6000, board["total"]!.GetValue<long>());
        Assert.All(groups, g => Assert.Equal(20, g!["count"]!.GetValue<long>()));
        var perCell = board["limit"]!.GetValue<int>();
        Assert.True(perCell is >= 1 and < 20, $"{perCell} cards a column");
        // every column gets its first cards — the same ones it gets when asked for by itself
        Assert.All(groups, g => Assert.Equal(perCell, g!["records"]!.AsArray().Count));
        var o7 = groups.Single(g => g!["value"]!.GetValue<string>() == "o7");
        var alone = await FormsKit.List(reader, form, new { group = new { field = "stage", limit = perCell, values = new[] { "o7" } } });
        Assert.Equal(Ids(o7), Ids(alone["groups"]!.AsArray().Single()));
        // a single column asked for by itself still gets its whole page, and its next page from where it left off
        var column = await FormsKit.List(reader, form, new { group = new { field = "stage", limit = 100, values = new[] { "o7" } } });
        Assert.Equal(20, column["groups"]!.AsArray().Single()!["records"]!.AsArray().Count);
        var next = await FormsKit.List(reader, form, new { group = new { field = "stage", limit = 100, offset = perCell, values = new[] { "o7" } } });
        Assert.Equal(Ids(column["groups"]![0]).Skip(perCell), Ids(next["groups"]![0]));

        // swimlanes: 1200 cells of 5 — more cells than the cap has cards: the first ones get one each, the others none,
        // and those load by themselves
        var lanes = await FormsKit.List(reader, form, new { group = new { field = "stage", lane = "desk", limit = 100 } });
        var cells = lanes["groups"]!.AsArray();
        Assert.Equal(1200, cells.Count);
        Assert.Equal(lanes["cap"]!.GetValue<int>(), cells.Sum(g => g!["records"]!.AsArray().Count));
        Assert.All(cells, g => Assert.Equal(5, g!["count"]!.GetValue<long>()));
        var empty = cells.Last(g => g!["records"]!.AsArray().Count == 0)!;
        var one = await FormsKit.List(reader, form, new
        {
            group = new { field = "stage", lane = "desk", limit = 20, values = new[] { empty["value"]!.GetValue<string>() }, lanes = new[] { empty["lane"]!.GetValue<string>() } },
        });
        Assert.Equal(5, one["groups"]!.AsArray().Single()!["records"]!.AsArray().Count);
    }

    // ------------------------------------------------------------------------------------------ days and times that do not exist

    [DbFact]
    public async Task AWindowDayWithAnImpossibleTimeIsABadRequestNotAServerError()
    {
        await app.CreateUser("rw_admin", admin: true);
        var admin = await app.Login("rw_admin");
        var ws = await FormsKit.Workspace(admin, "rv-window");
        var form = await FormsKit.Form(admin, ws, "rv-dates", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"date","key":"start","label":"آغاز"},
              {"type":"datetime","key":"meeting","label":"جلسه"}
            ]}
            """);
        foreach (var day in new[] { "1404/09/10 25:00", "1404/09/10 23:99", "۱۴۰۴/۰۹/۱۰ ۲۴:۰۰" })
        {
            var r = await admin.PostAsJsonAsync($"/api/forms/{form}/records/query", new { window = new { field = "start", from = day, to = "1404/09/30" } });
            Assert.True((int)r.StatusCode == 400, $"{day}: {await Text(r)}");
        }
        // a date field given such a value is a validation error, not a server error
        var id = await NewRecord(admin, form, new { customer = "مشتری", start = "2025-12-01" });
        var patch = await Patch(admin, form, id, new { start = "1404/09/10 25:00" }, await Version(admin, form, id));
        Assert.True((int)patch.StatusCode == 422, await Text(patch));
        Assert.Equal("تاریخ درست نیست.", (await FormsKit.ErrorBody(patch))["errors"]!["start"]![0]!.GetValue<string>());

        // Tehran's midnight did not exist on ۲ فروردین in the years of daylight saving (clocks went from 00:00 to 01:00):
        // the day still starts, at 01:00 (20:30 UTC the evening before)
        var spring = await NewRecord(admin, form, new { customer = "بهار ۱۴۰۰", start = "1400/01/02", meeting = "2021-03-22" });
        var stored = (await Stored(spring))!;
        Assert.Equal("2021-03-22", stored["start"]!.GetValue<string>());
        Assert.Equal("2021-03-21T20:30:00.000Z", stored["meeting"]!.GetValue<string>());
        var window = await FormsKit.List(admin, form, new { window = new { field = "start", from = "1400/01/02", to = "1400/01/02" } });
        Assert.Equal(1, window["total"]!.GetValue<long>());
        Assert.Equal(1, (await FormsKit.List(admin, form, new { window = new { field = "meeting", from = "1400/01/02", to = "1400/01/02" } }))["total"]!.GetValue<long>());
    }

    // ------------------------------------------------------------------------------------------ one Tehran clock

    /// <summary>Before 1314 Tehran's clock is its local mean time, +03:25:44, which the calendar (web views/dates.ts),
    /// formatJalali and the server's .NET clock read as +03:26 (whole minutes). A calendar's window, the list's Jalali day
    /// groups and core.jalali_date read it the same way (core.tehran_time), so an instant within those 16 seconds of midnight
    /// falls on one day everywhere; since 1314 the clock is Asia/Tehran's own (the embedded table), summer time before 1401
    /// included.</summary>
    [DbFact]
    public async Task AnInstantBefore1314FallsOnTheDayTheCalendarShowsIt()
    {
        var db = app.Database.Db;
        foreach (var (at, local) in new[]
        {
            ("1930-06-15T20:34:10Z", "1930-06-16 00:00:10"), ("1930-06-15T20:33:59Z", "1930-06-15 23:59:59"),
            ("2021-06-16T19:29:59Z", "2021-06-16 23:59:59"), ("2021-06-16T19:30:00Z", "2021-06-17 00:00:00"),
            ("2021-09-21T20:29:00Z", "2021-09-21 23:59:00"), ("2025-12-01T20:30:00Z", "2025-12-02 00:00:00"),
        })
        {
            var clock = await db.Scalar<string>("select to_char(core.tehran_time(cast(@at as timestamptz)), 'YYYY-MM-DD HH24:MI:SS')", new { at });
            Assert.True(clock == local, $"{at}: core.tehran_time = {clock}, the calendar's clock = {local}");
        }
        Assert.Equal("1309-03-26", await db.Scalar<string>("select core.jalali_date(cast('1930-06-15T20:34:10Z' as timestamptz))"));
        Assert.Equal("1309-03-25", await db.Scalar<string>("select core.jalali_date(cast('1930-06-15T20:33:59Z' as timestamptz))"));

        await app.CreateUser("rc_admin", admin: true);
        var admin = await app.Login("rc_admin");
        var ws = await FormsKit.Workspace(admin, "rv-clock");
        var form = await FormsKit.Form(admin, ws, "rv-clock", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"datetime","key":"meeting","label":"جلسه"}
            ]}
            """);
        var after = await NewRecord(admin, form, new { customer = "پس از نیمه‌شب", meeting = "1930-06-15T20:34:10.000Z" });
        var before = await NewRecord(admin, form, new { customer = "پیش از نیمه‌شب", meeting = "1930-06-15T20:33:59.000Z" });
        await using (var c = await db.OpenAsync())
        {
            await c.ExecuteAsync("update forms.records set created_at = '1930-06-15T20:34:10Z' where id = @after", new { after });
            await c.ExecuteAsync("update forms.records set updated_at = '1930-06-15T20:33:59Z' where id = @before", new { before });
        }
        async Task<List<string>> Day(string field, string day) =>
            (await FormsKit.List(admin, form, new { window = new { field, from = day, to = day } }))["items"]!.AsArray()
                .Select(i => i!["data"]!["customer"]!.GetValue<string>()).ToList();
        Assert.Equal(["پس از نیمه‌شب"], await Day("meeting", "1930-06-16"));
        Assert.Equal(["پیش از نیمه‌شب"], await Day("meeting", "1930-06-15"));
        Assert.Equal(["پس از نیمه‌شب"], await Day("meeting", "1309/03/26"));
        Assert.Equal(["پس از نیمه‌شب"], await Day("$createdAt", "1930-06-16"));
        Assert.Empty(await Day("$createdAt", "1930-06-15"));
        Assert.Equal(["پیش از نیمه‌شب"], await Day("$updatedAt", "1930-06-15"));
        // the list's day groups name the same days
        var groups = (await FormsKit.List(admin, form, new { groupBy = "meeting" }))["groups"]!.AsArray()
            .Select(g => $"{g!["label"]!.GetValue<string>()}={g["count"]!.GetValue<long>()}").ToList();
        Assert.Equal(["۱۳۰۹/۰۳/۲۵=1", "۱۳۰۹/۰۳/۲۶=1"], groups);
    }

    // ------------------------------------------------------------------------------------------ the open step's required fields

    [DbFact]
    public async Task AMoveKeepsWhatTheOpenStepRequires()
    {
        await app.CreateUser("rs_admin", admin: true);
        var reviewerId = await app.CreateUser("rs_reviewer", displayName: "کارشناس بررسی");
        var admin = await app.Login("rs_admin");
        var ws = await FormsKit.Workspace(admin, "rv-step");
        var form = await FormsKit.Form(admin, ws, "rv-step", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"text","key":"note","label":"یادداشت","required":true}
            ]}
            """);
        var key = "rvstep" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key, name = "بررسی پرونده" }))["id"]!.GetValue<Guid>();
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = "rv-step" } })}}
            {{B.User("review", new { assignment = B.ToUser(reviewerId), form = new { key = "rv-step" }, fieldStates = new { branch = "required", note = "hidden" } }, "بررسی")}}
            {{B.End()}}{{B.Flows("start", "review", "end")}}
            """);
        await admin.PutJson($"/api/processes/{processId}/draft", new { xml });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        var started = await admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer = "پرونده", branch = "A", note = "نخست" } });
        var instanceId = started["instanceId"]!.GetValue<Guid>();
        Guid recordId;
        await using (var c = await app.Database.Db.OpenAsync())
            recordId = await c.ExecuteScalarAsync<Guid>("select id from forms.records where process_instance_id = @instanceId", new { instanceId });
        var v = await Version(admin, form, recordId);

        // the open step requires the branch: emptying it from a board is refused with the form's message, as in the kartable
        var r = await Patch(admin, form, recordId, new { branch = (string?)null }, v);
        Assert.True((int)r.StatusCode == 422, await Text(r));
        Assert.Equal("«شعبه» لازم است.", (await FormsKit.ErrorBody(r))["errors"]!["branch"]![0]!.GetValue<string>());
        Assert.Equal("A", (await Stored(recordId))!["branch"]!.GetValue<string>());
        Assert.Equal(v, await Version(admin, form, recordId));

        // the step's states are the ones a move is checked with, as the kartable checks its saves: a field the step hides
        // (here emptied behind the form's back, as an import may leave it) does not hold up a move it has no part in
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("update forms.records set data = data - 'note' where id = @recordId", new { recordId });
        var moved = await Patch(admin, form, recordId, new { branch = "B" }, v);
        Assert.True((int)moved.StatusCode == 200, await Text(moved));
        Assert.Equal("B", (await Stored(recordId))!["branch"]!.GetValue<string>());
    }
}
