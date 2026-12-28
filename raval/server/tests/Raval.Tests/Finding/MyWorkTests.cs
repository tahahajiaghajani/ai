using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Tests.Bpm;
using Raval.Tests.Documents;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Finding;

/// <summary>
/// «کارهای من» (GET /api/me/work, POST /api/me/work/assign, docs/spec/WORK.md §E): the records of every form that are the
/// person's — owned, named in a «مسئول» field, watched, mentioned — in one paged list with tabs and counts, holding only
/// records they may read and losing them as soon as they may not; being named in a field hidden or masked for them is
/// not told; «به من بسپار» goes through the record patch path (edit rights, field access, the version seen, history,
/// audit), into the first «مسئول» field the person may change or, without one, the owner.
/// </summary>
public class MyWorkTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record Setup(
        HttpClient Admin, Guid AdminId, HttpClient Lead, Guid LeadId, HttpClient Reader, Guid ReaderId,
        Guid Workspace, Guid Cases, Guid CasesSid, Guid Notes, Guid NotesSid, Guid Locked, Guid LockedSid, Guid Vault);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        var adminId = await app.CreateUser("mw_admin", admin: true, displayName: "مدیر سامانه");
        // list designer of the cases (full control: owner changes, sensitive values), for whom the reviewer is read-only
        var leadId = await app.CreateUser("mw_lead", displayName: "سرپرست اعتبارات");
        // reads the cases (no edits, no sensitive values); the auditor is hidden from them
        var readerId = await app.CreateUser("mw_reader", displayName: "خوانندهٔ پرونده");
        var admin = await app.Login("mw_admin");
        var ws = await FormsKit.Workspace(admin, "mywork");
        var cases = await FormsKit.Form(admin, ws, "mw_cases", $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"user","key":"reviewer","label":"بررسی‌کننده","responsible":true,"access":{"readOnlyFor":[{"type":"user","id":"{{{leadId}}}","name":"lead"}]}},
              {"type":"users","key":"team","label":"گروه کار","responsible":true},
              {"type":"user","key":"auditor","label":"ممیز","responsible":true,"access":{"hiddenFor":[{"type":"user","id":"{{{readerId}}}","name":"reader"}]}},
              {"type":"user","key":"approver","label":"تأییدکننده","responsible":true,"sensitive":true,"mask":"all"},
              {"type":"user","key":"contact","label":"رابط"}
            ],"settings":{"numbering":{"prefix":"MW-","digits":4},"titleTemplate":"{{customer}}"}}
            """);
        // a list without «مسئول» fields: «به من بسپار» makes the person its owner
        var notes = await FormsKit.Form(admin, ws, "mw_notes", """
            {"components":[{"type":"text","key":"subject","label":"موضوع","required":true}],"settings":{"titleTemplate":"{{subject}}"}}
            """);
        // its only «مسئول» field is sensitive: no one without ViewSensitive puts themselves into it
        var locked = await FormsKit.Form(admin, ws, "mw_locked", """
            {"components":[{"type":"text","key":"subject","label":"موضوع","required":true},
              {"type":"user","key":"handler","label":"کارگزار","responsible":true,"sensitive":true,"mask":"all"}],"settings":{"titleTemplate":"{{subject}}"}}
            """);
        // only the administrator reads it
        var vault = await FormsKit.Form(admin, ws, "mw_vault", """
            {"components":[{"type":"text","key":"name","label":"نام","required":true},{"type":"user","key":"keeper","label":"نگهبان","responsible":true}],
             "settings":{"titleTemplate":"{{name}}"}}
            """);
        var casesSid = await FormsKit.SecurableOf(admin, cases);
        var notesSid = await FormsKit.SecurableOf(admin, notes);
        var lockedSid = await FormsKit.SecurableOf(admin, locked);
        foreach (var sid in new[] { casesSid, notesSid, lockedSid }) await FormsKit.Grant(admin, sid, leadId, BuiltinLevels.FullControl.Id);
        await FormsKit.Grant(admin, casesSid, readerId, BuiltinLevels.ReadLevel.Id);
        var s = new Setup(admin, adminId, await app.Login("mw_lead"), leadId, await app.Login("mw_reader"), readerId,
            ws, cases, casesSid, notes, notesSid, locked, lockedSid, vault);
        Setups[app] = s;
        return s;
    }

    /// <summary>A person of one test (their lists hold that test's records only), with a level on the given forms.</summary>
    private async Task<(HttpClient Client, Guid Id)> Person(Setup s, string username, string displayName, Guid level, string? rowFilter = null,
        params Guid[] securables)
    {
        var id = await app.CreateUser(username, displayName: displayName);
        foreach (var sid in securables.Length == 0 ? new[] { s.CasesSid } : securables) await FormsKit.Grant(s.Admin, sid, id, level, rowFilter);
        return (await app.Login(username), id);
    }

    private static object User(Guid id) => new { type = "user", id, name = "?" };

    /// <summary>A case the administrator writes (creator and owner), with people in its fields.</summary>
    private static async Task<string> Case(Setup s, string customer, string branch = "A", Guid? reviewer = null, Guid[]? team = null,
        Guid? auditor = null, Guid? approver = null, Guid? contact = null)
    {
        var data = new Dictionary<string, object?> { ["customer"] = customer, ["branch"] = branch };
        if (reviewer is { } r) data["reviewer"] = User(r);
        if (team is { } t) data["team"] = t.Select(User).ToArray();
        if (auditor is { } a) data["auditor"] = User(a);
        if (approver is { } p) data["approver"] = User(p);
        if (contact is { } c) data["contact"] = User(c);
        return Id(await FormsKit.Create(s.Admin, s.Cases, data));
    }

    private static string Id(JsonNode r) => r["id"]!.GetValue<string>();
    private static string Url(Guid form, string rid, string tail = "") => $"/api/forms/{form}/records/{rid}{tail}";

    private static Task<JsonNode> Work(HttpClient c, string tab = "all", int? page = null, int? pageSize = null) =>
        c.GetJson($"/api/me/work?tab={tab}" + (page is { } p ? $"&page={p}" : "") + (pageSize is { } n ? $"&pageSize={n}" : ""));

    private static List<string> Ids(JsonNode list) => list["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ToList();
    private static JsonNode Item(JsonNode list, string rid) => list["items"]!.AsArray().Single(i => i!["id"]!.GetValue<string>() == rid)!;
    private static List<string> Reasons(JsonNode list, string rid) => Item(list, rid)["reasons"]!.AsArray().Select(r => r!.GetValue<string>()).ToList();
    private static long Count(JsonNode list, string tab) => list["counts"]![tab]!.GetValue<long>();
    private static string? AssignField(JsonNode item) => item["assign"]?["field"]?.GetValue<string>();

    private static Task<HttpResponseMessage> Assign(HttpClient c, Guid form, string rid, int expectedVersion) =>
        c.PostAsJsonAsync("/api/me/work/assign", new { formId = form, recordId = rid, expectedVersion });

    private static Task<HttpResponseMessage> Patch(HttpClient c, Guid form, string rid, Dictionary<string, object?> set, int expectedVersion) =>
        c.PatchAsJsonAsync(Url(form, rid), new { set, expectedVersion });

    private Task<int> VersionOf(string rid) => app.Database.Db.Scalar<int>("select version from forms.records where id = @id", new { id = Guid.Parse(rid) });

    // ------------------------------------------------------------------ the list

    [DbFact]
    public async Task ListsTheRecordsThatAreThePersonsWithTheirReasonsTabsAndCounts()
    {
        var s = await Init();
        var (me, meId) = await Person(s, "mw_t1", "کارشناس یکم", BuiltinLevels.ContributeLevel.Id);
        var assigned = await Case(s, "شرکت مسئول", reviewer: meId);
        var team = await Case(s, "شرکت گروهی", team: [s.AdminId, meId]);
        var own = Id(await FormsKit.Create(me, s.Cases, new { customer = "شرکت خودم", branch = "A" }));
        var mentioned = await Case(s, "شرکت نام‌برده");
        await s.Admin.PostJson(Url(s.Cases, mentioned, "/comments"), new { body = "@mw_t1 لطفاً این را ببینید." });
        var watched = await Case(s, "شرکت دنبال‌شده");
        await me.PostJson(Url(s.Cases, watched, "/watch"), new { });
        // named in a user field that is not «مسئول», or in no field: not theirs
        await Case(s, "شرکت رابط", contact: meId);
        await Case(s, "شرکت دیگر", reviewer: s.AdminId);
        // named in a «مسئول» field of a form they may not read: not shown
        await FormsKit.Create(s.Admin, s.Vault, new { name = "گاوصندوق", keeper = User(meId) });

        var all = await Work(me);
        Assert.Equal(new[] { assigned, team, own, mentioned, watched }.Order(), Ids(all).Order());
        Assert.Equal(5, all["total"]!.GetValue<long>());
        Assert.Equal((5L, 1L, 2L, 4L, 1L), (Count(all, "all"), Count(all, "owned"), Count(all, "assigned"), Count(all, "watching"), Count(all, "mentioned")));
        Assert.Equal(["assigned", "watching"], Reasons(all, assigned));
        Assert.Equal(["assigned", "watching"], Reasons(all, team));
        Assert.Equal(["owned", "watching"], Reasons(all, own));
        Assert.Equal(["mentioned"], Reasons(all, mentioned));
        Assert.Equal(["watching"], Reasons(all, watched));
        // the latest first
        var items = all["items"]!.AsArray();
        Assert.Equal(items.OrderByDescending(i => i!["updatedAt"]!.GetValue<DateTime>()).Select(i => Id(i!)), Ids(all));
        var first = Item(all, own);
        Assert.Equal($"/forms/{s.Cases}/records/{own}", first["link"]!.GetValue<string>());
        Assert.Equal("فرم mw_cases", first["formTitle"]!.GetValue<string>());
        Assert.Equal("فضای mywork", first["workspaceName"]!.GetValue<string>());
        Assert.Equal("شرکت خودم", first["title"]!.GetValue<string>());
        Assert.StartsWith("MW-", first["number"]!.GetValue<string>());
        Assert.Equal(1, first["version"]!.GetValue<int>());
        Assert.False(string.IsNullOrEmpty(first["statusLabel"]!.GetValue<string>()));

        // each tab lists its own, with the same counts
        Assert.Equal([own], Ids(await Work(me, "owned")));
        Assert.Equal(new[] { assigned, team }.Order(), Ids(await Work(me, "assigned")).Order());
        Assert.Equal(new[] { assigned, team, own, watched }.Order(), Ids(await Work(me, "watching")).Order());
        var mentions = await Work(me, "mentioned");
        Assert.Equal([mentioned], Ids(mentions));
        Assert.Equal(1, mentions["total"]!.GetValue<long>());
        Assert.Equal(5, Count(mentions, "all"));
    }

    [DbFact]
    public async Task OnlyReadableRecordsAndTheyLeaveAsSoonAsAccessIsLost()
    {
        var s = await Init();
        var (branch, branchId) = await Person(s, "mw_t2", "کارشناس شعبهٔ ب", BuiltinLevels.ContributeLevel.Id, """{"field":"branch","op":"eq","value":"B"}""");
        var inA = await Case(s, "شرکت شعبهٔ الف", branch: "A", reviewer: branchId);
        var inB = await Case(s, "شرکت شعبهٔ ب", branch: "B", reviewer: branchId);
        var inB2 = await Case(s, "شرکت شعبهٔ ب دوم", branch: "B", reviewer: branchId);
        // the row filter admits branch B only
        var list = await Work(branch);
        Assert.Equal(new[] { inB, inB2 }.Order(), Ids(list).Order());
        Assert.DoesNotContain(inA, Ids(list));
        Assert.Equal((2L, 2L, 2L), (Count(list, "all"), Count(list, "assigned"), Count(list, "watching")));

        // unique permissions that hold no one: gone from the list and its counts
        var sid = Guid.Parse((await s.Admin.PostJson(Url(s.Cases, inB2, "/securable"), new { }))["securableId"]!.GetValue<string>());
        await s.Admin.PostJson($"/api/securables/{sid}/inheritance", new { action = "break", copy = false });
        list = await Work(branch);
        Assert.Equal([inB], Ids(list));
        Assert.Equal(1, Count(list, "all"));
        // given back to them on the record itself: there again
        await FormsKit.Grant(s.Admin, sid, branchId, BuiltinLevels.ReadLevel.Id);
        Assert.Equal(new[] { inB, inB2 }.Order(), Ids(await Work(branch)).Order());

        // moved out of their row filter: gone; back in: there
        (await Patch(s.Admin, s.Cases, inB, new() { ["branch"] = "A" }, await VersionOf(inB))).EnsureSuccessStatusCode();
        Assert.Equal([inB2], Ids(await Work(branch)));
        (await Patch(s.Admin, s.Cases, inB, new() { ["branch"] = "B" }, await VersionOf(inB))).EnsureSuccessStatusCode();
        Assert.Equal(new[] { inB, inB2 }.Order(), Ids(await Work(branch)).Order());

        // a deny on the form ends it all at once — the record with its own permissions too: a form they may not browse is
        // not theirs to open (its records' pages answer «not found» as well)
        await DocsApi.Grant(s.Admin, s.CasesSid, branchId, BuiltinLevels.ReadLevel.Id, effect: "deny");
        list = await Work(branch);
        Assert.Empty(Ids(list));
        Assert.Equal((0L, 0L, 0L), (Count(list, "all"), Count(list, "assigned"), Count(list, "watching")));
        // nor can they take a record they no longer read
        Assert.Equal(404, await Assign(branch, s.Cases, inB, await VersionOf(inB)).Status());
    }

    [DbFact]
    public async Task BeingNamedInAFieldHiddenOrMaskedForThePersonIsNotTold()
    {
        var s = await Init();
        var hidden = await Case(s, "شرکت ممیزی", auditor: s.ReaderId);
        var masked = await Case(s, "شرکت تأیید", approver: s.ReaderId);
        var plain = await Case(s, "شرکت بررسی", reviewer: s.ReaderId);
        var list = await Work(s.Reader);
        // they watch all three, as their record pages say, but are told they are responsible only where they see the value
        Assert.Equal(new[] { hidden, masked, plain }.Order(), Ids(list).Order());
        Assert.Equal(["watching"], Reasons(list, hidden));
        Assert.Equal(["watching"], Reasons(list, masked));
        Assert.Equal(["assigned", "watching"], Reasons(list, plain));
        Assert.Equal([plain], Ids(await Work(s.Reader, "assigned")));
        Assert.Equal(1, Count(list, "assigned"));
        foreach (var rid in new[] { hidden, masked })
        {
            var page = await s.Reader.GetJson(Url(s.Cases, rid, "/watchers"));
            Assert.True(page["watching"]!.GetValue<bool>());
            Assert.Empty(page["reasons"]!.AsArray());
        }
        // they may edit nothing: nothing to take
        Assert.All(list["items"]!.AsArray(), i => Assert.Null(i!["assign"]));
        // who may read the sensitive value is told
        var lead = await Case(s, "شرکت تأیید سرپرست", approver: s.LeadId);
        Assert.Equal(["assigned", "watching"], Reasons(await Work(s.Lead), lead));
    }

    [DbFact]
    public async Task AResponsibleFlagWrittenAsTextCountsAsOnTheRecordsPage()
    {
        var s = await Init();
        // a schema from an import or the API, "responsible":"true": the records page, its watchers and «به من بسپار» read it
        // as «مسئول»
        var form = await FormsKit.Form(s.Admin, s.Workspace, "mw_textflag", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"user","key":"reviewer","label":"بررسی‌کننده","responsible":"true"}
            ],"settings":{"titleTemplate":"{{customer}}"}}
            """);
        var sid = await FormsKit.SecurableOf(s.Admin, form);
        var (me, meId) = await Person(s, "mw_t11", "کارشناس یازدهم", BuiltinLevels.ContributeLevel.Id, null, sid);
        var (lead, _) = await Person(s, "mw_t11_lead", "سرپرست یازدهم", BuiltinLevels.FullControl.Id, null, sid);
        var named = Id(await FormsKit.Create(s.Admin, form, new { customer = "شرکت پرچم متنی", reviewer = User(meId) }));
        var watchers = await me.GetJson(Url(form, named, "/watchers"));
        Assert.True(watchers["watching"]!.GetValue<bool>());
        Assert.Contains("responsible", watchers["reasons"]!.AsArray().Select(r => r!.GetValue<string>()));
        // «کارهای من» says what the record's page says
        var list = await Work(me);
        Assert.Equal([named], Ids(list));
        Assert.Equal(["assigned", "watching"], Reasons(list, named));
        Assert.Equal((1L, 1L), (Count(list, "assigned"), Count(list, "watching")));

        // the field empty: «به من بسپار» offers it — not the owner — and fills what it offered
        var empty = Id(await FormsKit.Create(s.Admin, form, new { customer = "شرکت بی‌بررسی‌کننده" }));
        await s.Admin.PostJson(Url(form, empty, "/comments"), new { body = "@mw_t11_lead ببینید." });
        var item = Item(await Work(lead), empty);
        Assert.Equal("reviewer", AssignField(item));
        var answer = await (await Assign(lead, form, empty, item["version"]!.GetValue<int>())).Json();
        Assert.Equal("reviewer", answer["field"]!.GetValue<string>());
        Assert.Contains("assigned", Reasons(await Work(lead), empty));
    }

    [DbFact]
    public async Task UnwatchingDeletedCommentsAndAnotherOwnerTakeRecordsOut()
    {
        var s = await Init();
        var (me, _) = await Person(s, "mw_t4", "کارشناس چهارم", BuiltinLevels.ContributeLevel.Id);
        var own = Id(await FormsKit.Create(me, s.Cases, new { customer = "شرکت خودم دوم", branch = "A" }));
        Assert.Equal(["owned", "watching"], Reasons(await Work(me), own));
        // the creator unwatches: still owned
        (await me.DeleteAsync(Url(s.Cases, own, "/watch"))).EnsureSuccessStatusCode();
        Assert.Equal(["owned"], Reasons(await Work(me), own));
        Assert.Empty(Ids(await Work(me, "watching")));
        // owned by someone else now: not theirs any more
        (await Patch(s.Admin, s.Cases, own, new() { ["$owner"] = s.AdminId.ToString() }, await VersionOf(own))).EnsureSuccessStatusCode();
        Assert.DoesNotContain(own, Ids(await Work(me)));

        // named in a comment: theirs while the comment stands
        var other = await Case(s, "شرکت نظرخواهی");
        var cid = Guid.Parse((await s.Admin.PostJson(Url(s.Cases, other, "/comments"), new { body = "@mw_t4 نظر شما چیست؟" }))["id"]!.GetValue<string>());
        Assert.Equal([other], Ids(await Work(me, "mentioned")));
        await app.Database.Db.Exec("update forms.record_comments set deleted_at = now() where id = @cid", new { cid });
        var list = await Work(me);
        Assert.DoesNotContain(other, Ids(list));
        Assert.Equal(0, Count(list, "mentioned"));
    }

    /// <summary>A mention in an internal comment is the person's while they read the record's internal comments — through its
    /// permissions, not merely as the one who submitted it — as the comment itself is (docs/spec/WORK.md §D).</summary>
    [DbFact]
    public async Task AMentionInAnInternalCommentIsThePersonsOnlyWhileTheyReadIt()
    {
        var s = await Init();
        var (me, _) = await Person(s, "mw_t16", "کارشناس شانزدهم", BuiltinLevels.ContributeLevel.Id, """{"field":"branch","op":"eq","value":"B"}""");
        var rid = Id(await FormsKit.Create(me, s.Cases, new { customer = "شرکت یادداشت داخلی", branch = "B" }));
        await s.Admin.PostJson(Url(s.Cases, rid, "/comments"), new { body = "@mw_t16 سابقهٔ این مشتری را بررسی کنید.", visibility = "internal" });
        var list = await Work(me, "mentioned");
        Assert.Equal([rid], Ids(list));
        Assert.Equal(["owned", "watching", "mentioned"], Reasons(list, rid));

        // moved out of their row filter: theirs still as its submitter, who reads no internal comment of it
        (await Patch(s.Admin, s.Cases, rid, new() { ["branch"] = "A" }, await VersionOf(rid))).EnsureSuccessStatusCode();
        list = await Work(me);
        Assert.Equal(["owned", "watching"], Reasons(list, rid));
        Assert.Equal(0, Count(list, "mentioned"));
        var mentions = await Work(me, "mentioned");
        Assert.Empty(Ids(mentions));
        Assert.Equal(0, mentions["total"]!.GetValue<long>());

        // a public comment that names them is theirs
        await s.Admin.PostJson(Url(s.Cases, rid, "/comments"), new { body = "@mw_t16 مدارک را کامل کنید." });
        Assert.Equal(["owned", "watching", "mentioned"], Reasons(await Work(me, "mentioned"), rid));
    }

    [DbFact]
    public async Task PagedLatestFirstWithBoundedPagesAndKnownTabs()
    {
        var s = await Init();
        var (me, _) = await Person(s, "mw_t5", "کارشناس پنجم", BuiltinLevels.ContributeLevel.Id);
        var made = new List<string>();
        for (var i = 1; i <= 5; i++) made.Add(Id(await FormsKit.Create(me, s.Cases, new { customer = $"شرکت صفحهٔ {i}", branch = "A" })));
        var pages = new List<JsonNode>();
        for (var p = 1; p <= 3; p++) pages.Add(await Work(me, "owned", page: p, pageSize: 2));
        Assert.Equal([2, 2, 1], pages.Select(p => Ids(p).Count));
        Assert.All(pages, p => Assert.Equal(5, p["total"]!.GetValue<long>()));
        made.Reverse();
        Assert.Equal(made, pages.SelectMany(Ids));
        Assert.Empty(Ids(await Work(me, "owned", page: 4, pageSize: 2)));
        Assert.Equal(100, (await Work(me, pageSize: 1000))["pageSize"]!.GetValue<int>());
        Assert.Equal(400, await me.GetAsync("/api/me/work?tab=everything").Status());
    }

    // ------------------------------------------------------------------ «به من بسپار»

    [DbFact]
    public async Task AssignToMeFillsTheFirstResponsibleFieldThroughTheRecordPatchPath()
    {
        var s = await Init();
        var (me, meId) = await Person(s, "mw_t6", "کارشناس ششم", BuiltinLevels.ContributeLevel.Id);
        var rid = await Case(s, "شرکت بی‌مسئول");
        await s.Admin.PostJson(Url(s.Cases, rid, "/comments"), new { body = "@mw_t6 این پرونده را بردارید." });
        var item = Item(await Work(me), rid);
        Assert.Equal("reviewer", AssignField(item));
        Assert.Equal("بررسی‌کننده", item["assign"]!["label"]!.GetValue<string>());
        var version = item["version"]!.GetValue<int>();

        var answer = await (await Assign(me, s.Cases, rid, version)).Json();
        Assert.True(answer["changed"]!.GetValue<bool>());
        Assert.Equal("reviewer", answer["field"]!.GetValue<string>());
        Assert.Equal(version + 1, answer["version"]!.GetValue<int>());
        Assert.Equal(meId.ToString(), answer["record"]!["data"]!["reviewer"]!["id"]!.GetValue<string>());
        // the record's history and the audit log say who did it, as for any edit
        var change = (await s.Admin.GetJson(Url(s.Cases, rid, "/history"))).AsArray()[0]!;
        Assert.Equal(meId.ToString(), change["changes"]!["reviewer"]!["to"]!["id"]!.GetValue<string>());
        Assert.Equal(meId.ToString(), change["changedBy"]!.GetValue<string>());
        Assert.Equal(1, await app.Database.Db.Scalar<long>(
            "select count(*) from core.audit_log where action = 'record.updated' and object_id = @rid and actor_id = @meId", new { rid, meId }));
        // now theirs: responsible, nothing left to take
        item = Item(await Work(me), rid);
        Assert.Equal(["assigned", "watching", "mentioned"], item["reasons"]!.AsArray().Select(r => r!.GetValue<string>()));
        Assert.Null(item["assign"]);

        // what they saw is stale: 409 with the current version, nothing written
        var stale = await Assign(me, s.Cases, rid, version);
        Assert.Equal(409, (int)stale.StatusCode);
        Assert.Equal("version_conflict", (await FormsKit.ErrorBody(stale))["code"]!.GetValue<string>());
        // already theirs: no new version, no history
        var again = await (await Assign(me, s.Cases, rid, version + 1)).Json();
        Assert.False(again["changed"]!.GetValue<bool>());
        Assert.Equal(version + 1, await VersionOf(rid));
        Assert.Single((await s.Admin.GetJson(Url(s.Cases, rid, "/history"))).AsArray(), h => h!["action"]!.GetValue<string>() == "update");
    }

    [DbFact]
    public async Task AssignToMePassesFieldsThePersonMayNotChangeAndKeepsTheOthersOfAUsersField()
    {
        var s = await Init();
        // the reviewer is read-only for the lead: they join the team, whose members stay
        var rid = await Case(s, "شرکت گروه کار", team: [s.AdminId]);
        await s.Admin.PostJson(Url(s.Cases, rid, "/comments"), new { body = "@mw_lead لطفاً پیگیری کنید." });
        var item = Item(await Work(s.Lead), rid);
        Assert.Equal("team", AssignField(item));
        var answer = await (await Assign(s.Lead, s.Cases, rid, item["version"]!.GetValue<int>())).Json();
        Assert.Equal("team", answer["field"]!.GetValue<string>());
        Assert.Equal([s.AdminId.ToString(), s.LeadId.ToString()], answer["record"]!["data"]!["team"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()));
        Assert.Contains("assigned", Reasons(await Work(s.Lead), rid));

        // a sensitive «مسئول» field is not for who may not read it: nothing to take, and the server says why
        var (clerk, _) = await Person(s, "mw_t7", "کارشناس هفتم", BuiltinLevels.ContributeLevel.Id, null, s.LockedSid);
        var closed = Id(await FormsKit.Create(s.Admin, s.Locked, new { subject = "کار محرمانه" }));
        await s.Admin.PostJson(Url(s.Locked, closed, "/comments"), new { body = "@mw_t7 و @mw_lead ببینید." });
        Assert.Null(Item(await Work(clerk), closed)["assign"]);
        var refused = await Assign(clerk, s.Locked, closed, await VersionOf(closed));
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Contains("مسئول", (await FormsKit.ErrorBody(refused))["title"]!.GetValue<string>());
        Assert.Equal(1, await VersionOf(closed));
        // who may read it may take it
        Assert.Equal("handler", AssignField(Item(await Work(s.Lead), closed)));
        (await Assign(s.Lead, s.Locked, closed, 1)).EnsureSuccessStatusCode();
        Assert.Contains("assigned", Reasons(await Work(s.Lead), closed));
    }

    [DbFact]
    public async Task AssignToMeTakesTheFirstResponsibleFieldTheFormsRulesLeaveOpenInTheRecordsNewState()
    {
        var s = await Init();
        // on branch B the approver locks once filled, the reviewer is read-only, the checker and the auditor's section are not
        // shown: only the team is open there; on branch A the approver is
        var form = await FormsKit.Form(s.Admin, s.Workspace, "mw_rules", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"user","key":"approver","label":"تأییدکننده","responsible":true,"readOnlyIf":"approver && branch == 'B'"},
              {"type":"user","key":"reviewer","label":"بررسی‌کننده","responsible":true,"readOnlyIf":"branch == 'B'"},
              {"type":"user","key":"checker","label":"کنترل‌کننده","responsible":true,"visibleIf":"branch == 'A'"},
              {"type":"section","key":"audit","label":"ممیزی","visibleIf":"branch == 'A'","components":[
                {"type":"user","key":"auditor","label":"ممیز","responsible":true}
              ]},
              {"type":"users","key":"team","label":"گروه کار","responsible":true}
            ],"settings":{"titleTemplate":"{{customer}}"}}
            """);
        var sid = await FormsKit.SecurableOf(s.Admin, form);
        var (me, meId) = await Person(s, "mw_t12", "کارشناس دوازدهم", BuiltinLevels.ContributeLevel.Id, null, sid);
        var inB = Id(await FormsKit.Create(s.Admin, form, new { customer = "شرکت قفل", branch = "B", team = new[] { User(s.AdminId) } }));
        var inA = Id(await FormsKit.Create(s.Admin, form, new { customer = "شرکت باز", branch = "A" }));
        foreach (var rid in new[] { inB, inA }) await s.Admin.PostJson(Url(form, rid, "/comments"), new { body = "@mw_t12 ببینید." });

        var list = await Work(me);
        Assert.Equal("team", AssignField(Item(list, inB)));
        Assert.Equal("approver", AssignField(Item(list, inA)));
        // what the list offered is what «به من بسپار» does
        var b = await Assign(me, form, inB, Item(list, inB)["version"]!.GetValue<int>());
        Assert.True(b.IsSuccessStatusCode, $"{(int)b.StatusCode}: {await b.Content.ReadAsStringAsync()}");
        var answer = await b.Json();
        Assert.Equal(("team", "گروه کار"), (answer["field"]!.GetValue<string>(), answer["label"]!.GetValue<string>()));
        var data = answer["record"]!["data"]!;
        Assert.Equal([s.AdminId.ToString(), meId.ToString()], data["team"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()));
        Assert.Null(data["reviewer"]);
        Assert.Null(data["approver"]);
        var a = await (await Assign(me, form, inA, Item(list, inA)["version"]!.GetValue<int>())).Json();
        Assert.Equal("approver", a["field"]!.GetValue<string>());
        Assert.Equal(meId.ToString(), a["record"]!["data"]!["approver"]!["id"]!.GetValue<string>());
    }

    [DbFact]
    public async Task OnACaseRecordAssignToMeFollowsTheOpenStepAndTheKartable()
    {
        var s = await Init();
        // a process started with the cases form, then a step that keeps the reviewer read-only
        var key = "mwflow" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await s.Admin.PostJson("/api/processes", new { workspaceId = s.Workspace, key, name = "گردش پرونده" }))["id"]!.GetValue<Guid>();
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = "mw_cases" } })}}
            {{B.User("review", new { assignment = B.ToUser(s.AdminId), form = new { key = "mw_cases" }, fieldStates = new { reviewer = "readonly" } }, "بررسی پرونده")}}
            {{B.End()}}{{B.Flows("start", "review", "end")}}
            """);
        await s.Admin.PutJson($"/api/processes/{processId}/draft", new { xml });
        await s.Admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        async Task<(Guid Instance, string Record)> Start(string customer)
        {
            var started = await s.Admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer, branch = "A" } });
            var instanceId = started["instanceId"]!.GetValue<Guid>();
            return (instanceId, (await app.Database.Db.Scalar<Guid>("select id from forms.records where process_instance_id = @instanceId", new { instanceId })).ToString());
        }
        var (_, rid) = await Start("پروندهٔ گردش");
        var (doneCase, done) = await Start("پروندهٔ گردش دوم");
        // list designers, for whom the reviewer is open but for the step, and a clerk who may edit the list's records
        var (designer, designerId) = await Person(s, "mw_t13", "طراح فهرست", BuiltinLevels.FullControl.Id);
        var (second, _) = await Person(s, "mw_t15", "طراح دوم", BuiltinLevels.FullControl.Id);
        var (clerk, _) = await Person(s, "mw_t14", "کارشناس چهاردهم", BuiltinLevels.ContributeLevel.Id);
        foreach (var r in new[] { rid, done })
            await s.Admin.PostJson(Url(s.Cases, r, "/comments"), new { body = "@mw_t13 و @mw_t14 و @mw_t15 این پرونده را ببینید." });

        // the designer is offered the team, the first «مسئول» field the open steps leave open (both cases' steps read at
        // once), and gets it
        var list = await Work(designer);
        Assert.Equal(("team", "team"), (AssignField(Item(list, rid)), AssignField(Item(list, done))));
        var item = Item(list, rid);
        var taken = await Assign(designer, s.Cases, rid, item["version"]!.GetValue<int>());
        Assert.True(taken.IsSuccessStatusCode, $"{(int)taken.StatusCode}: {await taken.Content.ReadAsStringAsync()}");
        var answer = await taken.Json();
        Assert.Equal("team", answer["field"]!.GetValue<string>());
        Assert.Equal([designerId.ToString()], answer["record"]!["data"]!["team"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()));
        // the clerk changes a case's record from the kartable only: nothing offered, and the server says why
        Assert.Null(Item(await Work(clerk), rid)["assign"]);
        var refused = await Assign(clerk, s.Cases, rid, await VersionOf(rid));
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Contains("کارتابل", (await FormsKit.ErrorBody(refused))["title"]!.GetValue<string>());

        // once the second case is finished no step holds its record: the reviewer is open there, the team still here
        var task = (await s.Admin.GetJson("/api/kartable?folder=current"))["items"]!.AsArray().Single(t => t!["instanceId"]!.GetValue<Guid>() == doneCase)!;
        (await s.Admin.PostAsJsonAsync($"/api/tasks/{task["id"]!.GetValue<Guid>()}/complete", new { data = new { } })).EnsureSuccessStatusCode();
        Assert.Equal("completed", (await s.Admin.GetJson($"/api/instances/{doneCase}"))["instance"]!["status"]!.GetValue<string>());
        list = await Work(second);
        Assert.Equal(("team", "reviewer"), (AssignField(Item(list, rid)), AssignField(Item(list, done))));
        (await Assign(second, s.Cases, done, Item(list, done)["version"]!.GetValue<int>())).EnsureSuccessStatusCode();
        Assert.Contains("assigned", Reasons(await Work(second), done));
    }

    [DbFact]
    public async Task WithoutAResponsibleFieldAssignToMeMakesTheOwnerWithListDesignRights()
    {
        var s = await Init();
        var (clerk, _) = await Person(s, "mw_t8", "کارشناس هشتم", BuiltinLevels.ContributeLevel.Id, null, s.NotesSid);
        var rid = Id(await FormsKit.Create(s.Admin, s.Notes, new { subject = "یادداشت بی‌مسئول" }));
        await s.Admin.PostJson(Url(s.Notes, rid, "/comments"), new { body = "@mw_t8 و @mw_lead این را ببینید." });
        // the clerk may edit the record, not change its owner
        Assert.Null(Item(await Work(clerk), rid)["assign"]);
        var refused = await Assign(clerk, s.Notes, rid, 1);
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Equal("تغییر مالک رکورد دسترسی طراحی فهرست می‌خواهد.", (await FormsKit.ErrorBody(refused))["title"]!.GetValue<string>());
        // the lead designs the list: owner
        var item = Item(await Work(s.Lead), rid);
        Assert.Equal("$owner", AssignField(item));
        Assert.Equal("مالک", item["assign"]!["label"]!.GetValue<string>());
        var answer = await (await Assign(s.Lead, s.Notes, rid, 1)).Json();
        Assert.True(answer["changed"]!.GetValue<bool>());
        Assert.Equal("$owner", answer["field"]!.GetValue<string>());
        Assert.Equal(s.LeadId, await app.Database.Db.Scalar<Guid>("select owner_id from forms.records where id = @id", new { id = Guid.Parse(rid) }));
        var change = (await s.Admin.GetJson(Url(s.Notes, rid, "/history"))).AsArray()[0]!;
        Assert.Equal(s.LeadId.ToString(), change["changes"]!["$owner"]!["to"]!["id"]!.GetValue<string>());
        Assert.Equal(["owned", "watching", "mentioned"], Reasons(await Work(s.Lead), rid));
        Assert.Null(Item(await Work(s.Lead), rid)["assign"]);
        // the clerk's list still has it (mentioned), with nothing to take
        Assert.Equal(["mentioned"], Reasons(await Work(clerk), rid));
    }

    [DbFact]
    public async Task AssignToMeOnlyOnRecordsThePersonMayReadAndEdit()
    {
        var s = await Init();
        var (reader, _) = await Person(s, "mw_t10", "خوانندهٔ دوم", BuiltinLevels.ReadLevel.Id);
        var rid = await Case(s, "شرکت خواندنی");
        await s.Admin.PostJson(Url(s.Cases, rid, "/comments"), new { body = "@mw_t10 لطفاً ببینید." });
        // reads it, may not edit it: nothing to take, 403
        Assert.Null(Item(await Work(reader), rid)["assign"]);
        var readOnly = await Assign(reader, s.Cases, rid, 1);
        Assert.Equal(403, (int)readOnly.StatusCode);
        Assert.Equal("اجازهٔ ویرایش این رکورد را ندارید.", (await FormsKit.ErrorBody(readOnly))["title"]!.GetValue<string>());
        // outside their row filter, or a form they may not browse: as if it did not exist
        var (branch, _) = await Person(s, "mw_t9", "کارشناس شعبه", BuiltinLevels.ContributeLevel.Id, """{"field":"branch","op":"eq","value":"B"}""");
        Assert.Equal(404, await Assign(branch, s.Cases, rid, 1).Status());
        await app.CreateUser("mw_out", displayName: "همکار بیرونی");
        var outsider = await app.Login("mw_out");
        var unseen = await Assign(outsider, s.Cases, rid, 1);
        Assert.Equal(404, (int)unseen.StatusCode);
        Assert.Equal("فرم پیدا نشد.", (await FormsKit.ErrorBody(unseen))["title"]!.GetValue<string>());
        Assert.Equal(1, await VersionOf(rid));
        Assert.Empty(Ids(await Work(outsider)));
        // the version seen is needed
        Assert.Equal(400, await s.Lead.PostAsJsonAsync("/api/me/work/assign", new { formId = s.Cases, recordId = rid }).Status());
    }

    [DbFact]
    public async Task SignedInOnly()
    {
        var anonymous = app.Client();
        Assert.Equal(401, await anonymous.GetAsync("/api/me/work").Status());
        Assert.Equal(401, await anonymous.PostAsJsonAsync("/api/me/work/assign", new { formId = Guid.NewGuid(), recordId = Guid.NewGuid(), expectedVersion = 1 }).Status());
    }
}
