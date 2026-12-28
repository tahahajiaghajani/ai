using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Realtime;
using Raval.Core.Seed;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Discussing a record (docs/spec/WORK.md §D): internal comments that only people who read the record through its
/// permissions see — never someone who only submitted it, in no read path (the list, a comment's earlier texts, the
/// mention boxes, the watchers' digest, the watchers list) —, comments their author changes within the window the
/// settings give (the texts they replaced stay readable), and @«group» / @«unit» mentions that notify only the members
/// who may read the comment.
/// </summary>
public class DiscussionTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record Setup(
        HttpClient Admin, HttpClient Clerk, HttpClient Sub, HttpClient Reader, HttpClient Viewer, HttpClient Outsider,
        Guid AdminId, Guid ClerkId, Guid SubId, Guid ReaderId, Guid ViewerId, Guid OutsiderId, Guid FormId, Guid WorkspaceId);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        var adminId = await app.CreateUser("dc_admin", admin: true, displayName: "سرپرست گفتگو");
        var clerkId = await app.CreateUser("dc_clerk", displayName: "کارشناس پرونده");
        var subId = await app.CreateUser("dc_sub", displayName: "متقاضی وام");
        var readerId = await app.CreateUser("dc_reader", displayName: "خوانندهٔ پرونده");
        var viewerId = await app.CreateUser("dc_view", displayName: "ناظر فقط‌دیدنی");
        var outsiderId = await app.CreateUser("dc_out", displayName: "همکار بیرونی");
        var admin = await app.Login("dc_admin");
        var ws = await FormsKit.Workspace(admin, "discussion");
        var formId = await FormsKit.Form(admin, ws, "dc_loans", """
            {"components":[{"type":"text","key":"customer","label":"مشتری","required":true}],"settings":{"titleTemplate":"{{customer}}"}}
            """);
        var sid = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, sid, clerkId, BuiltinLevels.ContributeLevel.Id);
        // writes requests and reads only its own (no ViewItems): the person who submitted a record
        await FormsKit.Grant(admin, sid, subId, BuiltinLevels.Submit.Id);
        await FormsKit.Grant(admin, sid, readerId, BuiltinLevels.ReadLevel.Id);
        // reads every record, may not comment
        await FormsKit.Grant(admin, sid, viewerId, BuiltinLevels.ViewOnly.Id);
        var s = new Setup(admin, await app.Login("dc_clerk"), await app.Login("dc_sub"), await app.Login("dc_reader"), await app.Login("dc_view"),
            await app.Login("dc_out"), adminId, clerkId, subId, readerId, viewerId, outsiderId, formId, ws);
        Setups[app] = s;
        return s;
    }

    private string Url(Setup s, string rid, string tail = "") => $"/api/forms/{s.FormId}/records/{rid}{tail}";

    /// <summary>A request the submitter wrote (they own it and watch it), its creation already announced.</summary>
    private async Task<string> Request(Setup s, string customer)
    {
        var id = (await FormsKit.Create(s.Sub, s.FormId, new { customer }))["id"]!.GetValue<string>();
        await SendDue();
        return id;
    }

    private async Task<string> Comment(HttpClient c, Setup s, string rid, string body, string? visibility = null, object[]? mentions = null) =>
        (await c.PostJson(Url(s, rid, "/comments"), new { body, visibility, mentions }))["id"]!.GetValue<string>();

    /// <summary>A comment the server refuses (422): the message of <paramref name="key"/>.</summary>
    private async Task<string> Refused(HttpClient c, Setup s, string rid, object body, string key = "body")
    {
        var r = await c.PostAsJsonAsync(Url(s, rid, "/comments"), body);
        Assert.Equal(422, (int)r.StatusCode);
        return (await FormsKit.ErrorBody(r))["errors"]![key]![0]!.GetValue<string>();
    }

    private static async Task<string> Title(HttpResponseMessage r) => (await FormsKit.ErrorBody(r))["title"]!.GetValue<string>();

    private static string[] Ids(JsonNode list) => list.AsArray().Select(c => c!["id"]!.GetValue<string>()).ToArray();

    private static string[] Usernames(JsonNode list) => list.AsArray().Select(x => x!["username"]!.GetValue<string>()).ToArray();

    /// <summary>The comment edit window (FormsSettings.CommentEditMinutes), set as an administrator does.</summary>
    private static Task Window(Setup s, int minutes) => s.Admin.PutJson("/api/admin/settings/forms", new { commentEditMinutes = minutes });

    /// <summary>What the watcher job does, with the clock past the debounce.</summary>
    private async Task SendDue()
    {
        using var scope = app.Services.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        await app.Services.GetRequiredService<Collaboration>().SendDue(notifier, DateTime.UtcNow + Collaboration.Debounce + TimeSpan.FromSeconds(5));
        await notifier.Flush();
    }

    private sealed record Note(string Title, string? Body, string? Link);

    private async Task<List<Note>> Notes(Guid userId, string kind, string recordId) =>
        (await app.Database.Db.Query<(string Title, string? Body, string? Link)>("""
            select title, body, link from core.notifications where user_id = @userId and kind = @kind and data->>'recordId' = @recordId order by created_at, id
            """, new { userId, kind, recordId })).Select(x => new Note(x.Title, x.Body, x.Link)).ToList();

    /// <summary>An org unit under <paramref name="parent"/> (default: the organisation).</summary>
    private async Task<Guid> Unit(string name, Guid? parent = null, string? code = null)
    {
        var id = Guid.CreateVersion7();
        await app.Database.Db.Exec("""
            insert into iam.org_units (id, parent_id, name, code, kind, path)
            select @id, p.id, @name, @code, 'department', p.path || @id from iam.org_units p where p.id = @under
            """, new { id, under = parent ?? Seeder.RootOrgUnit, name, code });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    private async Task Place(Guid unit, params Guid[] people)
    {
        await app.Database.Db.Exec("update iam.users set org_unit_id = @unit where id = any(@people)", new { unit, people });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
    }

    private async Task<Guid> Group(string name, params Guid[] members)
    {
        var id = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.groups (id, name) values (@id, @name)", new { id, name });
        await app.Database.Db.Exec("insert into iam.group_members (group_id, user_id) select @id, unnest(@members::uuid[])", new { id, members });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return id;
    }

    // ------------------------------------------------------------------ internal comments

    [DbFact]
    public async Task InternalCommentsStayWithTheRecordsStaff()
    {
        var s = await Init();
        var rid = await Request(s, "درخواست وام مسکن");
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        var pub = await Comment(s.Clerk, s, rid, "مدارک دریافت شد.");
        var secret = await Comment(s.Clerk, s, rid, "**سابقهٔ** چک برگشتی دارد؛ با احتیاط.", "internal");

        // the submitter reads the public comments only; whoever reads the record through its permissions reads both
        Assert.Equal([pub], Ids(await s.Sub.GetJson(Url(s, rid, "/comments"))));
        Assert.Equal([pub, secret], Ids(await s.Reader.GetJson(Url(s, rid, "/comments"))));
        Assert.Equal([pub, secret], Ids(await s.Viewer.GetJson(Url(s, rid, "/comments"))));
        var staff = (await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray();
        Assert.Equal(["public", "internal"], staff.Select(c => c!["visibility"]!.GetValue<string>()).ToArray());

        // for them an internal comment is not there at all: the same answer as for a comment that does not exist
        async Task SameAsMissing(Func<string, Task<HttpResponseMessage>> call)
        {
            var hidden = await call(secret);
            var missing = await call(Guid.NewGuid().ToString());
            Assert.Equal(404, (int)hidden.StatusCode);
            Assert.Equal(404, (int)missing.StatusCode);
            Assert.Equal(await Title(missing), await Title(hidden));
        }
        await SameAsMissing(cid => s.Sub.GetAsync(Url(s, rid, $"/comments/{cid}/edits")));
        await SameAsMissing(cid => s.Sub.PutAsJsonAsync(Url(s, rid, $"/comments/{cid}"), new { body = "متن دیگر" }));
        await SameAsMissing(cid => s.Sub.DeleteAsync(Url(s, rid, $"/comments/{cid}")));

        // nor do they write one; a comment is public or internal, nothing else
        var refused = await s.Sub.PostAsJsonAsync(Url(s, rid, "/comments"), new { body = "من هم ببینم", visibility = "internal" });
        Assert.Equal(403, (int)refused.StatusCode);
        Assert.Contains("ثبت‌کنندهٔ", await Title(refused));
        Assert.Equal("نظر باید «عمومی» یا «داخلی» باشد.", await Refused(s.Clerk, s, rid, new { body = "یادداشت", visibility = "secret" }, "visibility"));
        Assert.Equal([pub], Ids(await s.Sub.GetJson(Url(s, rid, "/comments"))));

        // what the record page offers each of them
        async Task<JsonNode> Permissions(HttpClient c) => (await c.GetJson(Url(s, rid)))["permissions"]!;
        var sub = await Permissions(s.Sub);
        Assert.True(sub["comment"]!.GetValue<bool>());
        Assert.False(sub["internalComments"]!.GetValue<bool>());
        Assert.True((await Permissions(s.Clerk))["internalComments"]!.GetValue<bool>());
        var viewer = await Permissions(s.Viewer);
        Assert.True(viewer["internalComments"]!.GetValue<bool>());
        Assert.False(viewer["comment"]!.GetValue<bool>());

        // an internal comment names only people who may read it — not the submitter, whom a public one may name
        var named = await Refused(s.Clerk, s, rid, new { body = "@dc_sub مدارک را کامل کنید", visibility = "internal" });
        Assert.Contains("@dc_sub", named);
        Assert.Contains("این نظر داخلی", named);
        Assert.Empty(await Notes(s.SubId, "forms.mention", rid));
        await Comment(s.Clerk, s, rid, "@dc_sub لطفاً مدارک را کامل کنید.");
        Assert.Single(await Notes(s.SubId, "forms.mention", rid));
        // nor does the comment box suggest them for one, and only the staff may ask for internal suggestions
        Assert.Equal(["dc_sub"], Usernames(await s.Clerk.GetJson(Url(s, rid, "/mentions?q=dc_sub"))));
        Assert.Empty(Usernames(await s.Clerk.GetJson(Url(s, rid, "/mentions?q=dc_sub&internal=true"))));
        Assert.Equal(["dc_reader"], Usernames(await s.Clerk.GetJson(Url(s, rid, "/mentions?q=dc_reader&internal=true"))));
        Assert.Equal(403, await s.Sub.GetAsync(Url(s, rid, "/mentions?q=dc_&internal=true")).Status());
        Assert.Equal(200, await s.Sub.GetAsync(Url(s, rid, "/mentions?q=dc_")).Status());

        // the watchers' digest: the internal comment only to the watchers who may read it (its marks taken away)
        await SendDue();
        var subNote = Assert.Single(await Notes(s.SubId, "forms.watch", rid));
        Assert.Equal("نظر تازه روی «درخواست وام مسکن»", subNote.Title);
        Assert.Equal("نظر کارشناس پرونده: «مدارک دریافت شد.»", subNote.Body);   // the one that named them came at once
        var readerNote = Assert.Single(await Notes(s.ReaderId, "forms.watch", rid));
        Assert.Contains("نظر داخلی کارشناس پرونده: «سابقهٔ چک برگشتی دارد؛ با احتیاط.»", readerNote.Body);
        Assert.Contains("نظر کارشناس پرونده: «مدارک دریافت شد.»", readerNote.Body);
        // a batch of internal comments alone is no news for the submitter
        await Comment(s.Reader, s, rid, "تأیید کارشناسی انجام شد.", "internal");
        await SendDue();
        Assert.Single(await Notes(s.SubId, "forms.watch", rid));
        Assert.Single(await Notes(s.ClerkId, "forms.watch", rid));

        // nor are they told that someone watches the record because of comments they cannot read
        await Comment(s.Admin, s, rid, "پرونده بررسی شد.", "internal");
        string[] Reasons(JsonNode watchers, string name) =>
            watchers["watchers"]!.AsArray().Single(x => x!["name"]!.GetValue<string>() == name)!["reasons"]!.AsArray().Select(r => r!.GetValue<string>()).ToArray();
        Assert.Equal(["manual"], Reasons(await s.Sub.GetJson(Url(s, rid, "/watchers")), "سرپرست گفتگو"));
        Assert.Equal(["commenter"], Reasons(await s.Reader.GetJson(Url(s, rid, "/watchers")), "سرپرست گفتگو"));
        Assert.Equal(["commenter"], Reasons(await s.Sub.GetJson(Url(s, rid, "/watchers")), "کارشناس پرونده"));

        // deleting stays with the author (or whoever manages the list)
        Assert.Equal(403, await s.Reader.DeleteAsync(Url(s, rid, $"/comments/{secret}")).Status());
        await s.Clerk.DeleteAsync(Url(s, rid, $"/comments/{secret}"));
        Assert.DoesNotContain(secret, Ids(await s.Reader.GetJson(Url(s, rid, "/comments"))));
    }

    [DbFact]
    public async Task ReadingOnlyOnesOwnRecordsIsReadingThemAsTheirSubmitter()
    {
        var s = await Init();
        var leadId = await app.CreateUser("dc_lead", displayName: "سرپرست درخواست‌ها");
        var form = await FormsKit.Form(s.Admin, s.WorkspaceId, "dc_requests", """
            {"components":[{"type":"text","key":"customer","label":"مشتری","required":true}],
             "settings":{"titleTemplate":"{{customer}}","itemLevel":{"read":"own"}}}
            """);
        var sid = await FormsKit.SecurableOf(s.Admin, form);
        await FormsKit.Grant(s.Admin, sid, s.ClerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(s.Admin, sid, leadId, BuiltinLevels.Edit.Id);
        var lead = await app.Login("dc_lead");
        var rid = (await FormsKit.Create(s.Clerk, form, new { customer = "درخواست شخصی" }))["id"]!.GetValue<string>();
        string At(string tail = "") => $"/api/forms/{form}/records/{rid}{tail}";

        // the list shows each of them only the records they wrote: for internal comments they are their submitters
        Assert.False((await s.Clerk.GetJson(At()))["permissions"]!["internalComments"]!.GetValue<bool>());
        Assert.Equal(403, await s.Clerk.PostAsJsonAsync(At("/comments"), new { body = "یادداشت", visibility = "internal" }).Status());
        // whoever manages the list reads every record through its permissions
        Assert.True((await lead.GetJson(At()))["permissions"]!["internalComments"]!.GetValue<bool>());
        await lead.PostJson(At("/comments"), new { body = "بررسی داخلی", visibility = "internal" });
        await lead.PostJson(At("/comments"), new { body = "در دست بررسی است." });
        Assert.Equal(["در دست بررسی است."], (await s.Clerk.GetJson(At("/comments"))).AsArray().Select(c => c!["body"]!.GetValue<string>()).ToArray());
        Assert.Equal(2, (await lead.GetJson(At("/comments"))).AsArray().Count);
    }

    // ------------------------------------------------------------------ edits

    [DbFact]
    public async Task AuthorsEditWithinTheWindowAndReadersSeeTheEarlierTexts()
    {
        var s = await Init();
        await Window(s, 60);
        var rid = await Request(s, "درخواست ویرایش نظر");
        var cid = await Comment(s.Clerk, s, rid, "@dc_reader نسخهٔ نخست");
        Assert.Single(await Notes(s.ReaderId, "forms.mention", rid));
        async Task<JsonNode> Of(HttpClient c) => (await c.GetJson(Url(s, rid, "/comments"))).AsArray().Single(x => x!["id"]!.GetValue<string>() == cid)!;
        var first = await Of(s.Clerk);
        var until = first["editableUntil"]!.GetValue<DateTimeOffset>();
        Assert.InRange(until - DateTimeOffset.UtcNow, TimeSpan.FromMinutes(55), TimeSpan.FromMinutes(61));
        Assert.Equal(0, first["edits"]!.GetValue<int>());
        Assert.Null(first["editedAt"]);
        // only its author is told it may still be changed, and only they may change it
        Assert.Null((await Of(s.Reader))["editableUntil"]);
        var other = await s.Reader.PutAsJsonAsync(Url(s, rid, $"/comments/{cid}"), new { body = "متن دیگر" });
        Assert.Equal(403, (int)other.StatusCode);
        Assert.Equal("فقط نویسندهٔ نظر می‌تواند آن را ویرایش کند.", await Title(other));
        // the same text changes nothing
        await s.Clerk.PutJson(Url(s, rid, $"/comments/{cid}"), new { body = "@dc_reader نسخهٔ نخست" });
        Assert.Equal(0, (await Of(s.Clerk))["edits"]!.GetValue<int>());

        // each edit keeps the text it replaced; only people named for the first time are notified, nobody twice
        Task Edit(string body) => s.Clerk.PutJson(Url(s, rid, $"/comments/{cid}"), new { body });
        await Edit("@dc_reader و @dc_view نسخهٔ دوم");
        await Edit("@dc_view نسخهٔ سوم");
        await Edit("@dc_reader @dc_view **نسخهٔ چهارم**");
        Assert.Single(await Notes(s.ReaderId, "forms.mention", rid));
        var viewerNote = Assert.Single(await Notes(s.ViewerId, "forms.mention", rid));
        Assert.Equal("@dc_reader و @dc_view نسخهٔ دوم", viewerNote.Body);
        var now = await Of(s.Reader);
        Assert.Equal("@dc_reader @dc_view **نسخهٔ چهارم**", now["body"]!.GetValue<string>());
        Assert.Equal(3, now["edits"]!.GetValue<int>());
        Assert.NotNull(now["editedAt"]);
        Assert.Equal(["dc_reader", "dc_view"], Usernames(now["mentions"]!).Order(StringComparer.Ordinal).ToArray());
        var edits = (await s.Reader.GetJson(Url(s, rid, $"/comments/{cid}/edits"))).AsArray();
        Assert.Equal(["@dc_view نسخهٔ سوم", "@dc_reader و @dc_view نسخهٔ دوم", "@dc_reader نسخهٔ نخست"], edits.Select(e => e!["body"]!.GetValue<string>()).ToArray());
        Assert.All(edits, e => Assert.Equal("کارشناس پرونده", e!["replacedByName"]!.GetValue<string>()));
        Assert.Equal(first["createdAt"]!.GetValue<DateTimeOffset>(), edits[edits.Count - 1]!["writtenAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(edits[1]!["replacedAt"]!.GetValue<DateTimeOffset>(), edits[0]!["writtenAt"]!.GetValue<DateTimeOffset>());
        Assert.Equal(3, await app.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = 'record.comment_edited' and object_id = @rid", new { rid }));

        // an edit refused (a mention of someone who cannot read the record, an empty text) changes nothing
        Assert.Equal(422, await s.Clerk.PutAsJsonAsync(Url(s, rid, $"/comments/{cid}"), new { body = "@dc_out نسخهٔ پنجم" }).Status());
        Assert.Equal(422, await s.Clerk.PutAsJsonAsync(Url(s, rid, $"/comments/{cid}"), new { body = "   " }).Status());
        Assert.Equal(3, (await Of(s.Clerk))["edits"]!.GetValue<int>());

        // the window counts from writing the comment, as long as the settings say
        await app.Database.Db.Exec("update forms.record_comments set created_at = created_at - interval '2 hours' where id = @cid::uuid", new { cid });
        Assert.Null((await Of(s.Clerk))["editableUntil"]);
        var late = await s.Clerk.PutAsJsonAsync(Url(s, rid, $"/comments/{cid}"), new { body = "دیر" });
        Assert.Equal(403, (int)late.StatusCode);
        Assert.Equal("مهلت ویرایش این نظر (۶۰ دقیقه پس از نوشتن آن) گذشته است.", await Title(late));
        await Window(s, 180);
        Assert.NotNull((await Of(s.Clerk))["editableUntil"]);
        await Edit("نسخهٔ پنجم");
        await Window(s, 0);
        Assert.Null((await Of(s.Clerk))["editableUntil"]);
        var closed = await s.Clerk.PutAsJsonAsync(Url(s, rid, $"/comments/{cid}"), new { body = "بسته" });
        Assert.Equal(403, (int)closed.StatusCode);
        Assert.Equal("ویرایش نظرها در این سامانه بسته است.", await Title(closed));
        Assert.Equal("نسخهٔ پنجم", (await Of(s.Reader))["body"]!.GetValue<string>());

        // the setting: from none to a week, kept by system administrators
        var tooLong = await s.Admin.PutAsJsonAsync("/api/admin/settings/forms", new { commentEditMinutes = 20_000 });
        Assert.Equal(422, (int)tooLong.StatusCode);
        Assert.NotNull((await FormsKit.ErrorBody(tooLong))["errors"]!["commentEditMinutes"]);
        Assert.Equal(422, await s.Admin.PutAsJsonAsync("/api/admin/settings/forms", new { commentEditMinutes = -1 }).Status());
        Assert.Equal(0, (await s.Admin.GetJson("/api/admin/settings/forms"))["commentEditMinutes"]!.GetValue<int>());
        Assert.Equal(403, await s.Clerk.GetAsync("/api/admin/settings/forms").Status());
        await Window(s, 60);
    }

    // ------------------------------------------------------------------ groups and units

    [DbFact]
    public async Task GroupsAndUnitsReachOnlyTheMembersWhoMayReadTheComment()
    {
        var s = await Init();
        await Window(s, 60);
        var sid = await FormsKit.SecurableOf(s.Admin, s.FormId);
        var ua = await app.CreateUser("dc_ua", displayName: "کارشناس واحد یکم");
        var ub = await app.CreateUser("dc_ub", displayName: "کارشناس واحد دوم");
        var uc = await app.CreateUser("dc_uc", displayName: "کارشناس دفتر بررسی");
        var unit = await Unit("واحد اعتبارات گفتگو", code: "CR-1");
        var office = await Unit("دفتر بررسی گفتگو", unit);
        await Place(unit, ua, ub);
        await Place(office, uc);
        await FormsKit.Grant(s.Admin, sid, ua, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(s.Admin, sid, uc, BuiltinLevels.ReadLevel.Id);
        var committee = await Group("کمیتهٔ اعتبار گفتگو", s.ReaderId, s.SubId, s.OutsiderId, s.ClerkId);
        await Group("همکاران بیرونی گفتگو", s.OutsiderId);
        var rid = await Request(s, "درخواست گروهی");

        // a group: its members who can read the comment hear of it — not the writer, not someone who cannot read the record
        var first = await Comment(s.Clerk, s, rid, "@«کمیتهٔ اعتبار گفتگو» لطفاً بررسی کنید.");
        var readerNote = Assert.Single(await Notes(s.ReaderId, "forms.mention", rid));
        Assert.Equal("کارشناس پرونده «کمیتهٔ اعتبار گفتگو» را در «درخواست گروهی» نام برد", readerNote.Title);
        Assert.Equal($"/forms/{s.FormId}/records/{rid}?comment={first}", readerNote.Link);
        Assert.Single(await Notes(s.SubId, "forms.mention", rid));      // a public comment: the submitter reads it
        Assert.Empty(await Notes(s.OutsiderId, "forms.mention", rid));
        Assert.Empty(await Notes(s.ClerkId, "forms.mention", rid));
        var shown = Assert.Single((await s.Sub.GetJson(Url(s, rid, "/comments"))).AsArray())!;
        var group = Assert.Single(shown["groupMentions"]!.AsArray())!;
        Assert.Equal("group", group["type"]!.GetValue<string>());
        Assert.Equal(committee.ToString(), group["id"]!.GetValue<string>());
        Assert.Equal("کمیتهٔ اعتبار گفتگو", group["name"]!.GetValue<string>());
        Assert.Empty(shown["mentions"]!.AsArray());   // its members are not listed as people named

        // an internal comment: only the members who read the record through its permissions
        await Comment(s.Clerk, s, rid, "@«کمیتهٔ اعتبار گفتگو» نظر کارشناسی آماده است.", "internal");
        Assert.Equal(2, (await Notes(s.ReaderId, "forms.mention", rid)).Count);
        Assert.Single(await Notes(s.SubId, "forms.mention", rid));
        // a group none of whose members may read the comment is refused
        Assert.Equal("هیچ‌یک از اعضای «همکاران بیرونی گفتگو» به این رکورد دسترسی ندارد؛ آن را نام نبرید.",
            await Refused(s.Clerk, s, rid, new { body = "@«همکاران بیرونی گفتگو» ببینید" }));
        Assert.Equal("هیچ‌یک از اعضای «همکاران بیرونی گفتگو» نظرهای داخلی این رکورد را نمی‌بیند؛ آن را نام نبرید.",
            await Refused(s.Clerk, s, rid, new { body = "@«همکاران بیرونی گفتگو» ببینید", visibility = "internal" }));

        // a unit, by its name or its code, with its sub-units
        await Comment(s.Clerk, s, rid, "@«CR-1» نظر واحد را بفرستید.");
        Assert.Single(await Notes(ua, "forms.mention", rid));
        Assert.Single(await Notes(uc, "forms.mention", rid));
        Assert.Empty(await Notes(ub, "forms.mention", rid));   // a member who cannot read the record

        // someone named by username and through a group hears of the comment once
        await Comment(s.Clerk, s, rid, "@dc_reader و @«کمیتهٔ اعتبار گفتگو» جلسه فردا است.");
        var notes = await Notes(s.ReaderId, "forms.mention", rid);
        Assert.Equal(3, notes.Count);
        Assert.Equal("کارشناس پرونده شما را در «درخواست گروهی» نام برد", notes[^1].Title);
        Assert.Equal(2, (await Notes(s.SubId, "forms.mention", rid)).Count);

        // naming another group in an edit tells only its members who had not heard of the comment
        await s.Clerk.PutJson(Url(s, rid, $"/comments/{first}"), new { body = "@«کمیتهٔ اعتبار گفتگو» و @«واحد اعتبارات گفتگو» لطفاً بررسی کنید." });
        Assert.Equal(2, (await Notes(ua, "forms.mention", rid)).Count);
        Assert.Equal(2, (await Notes(uc, "forms.mention", rid)).Count);
        Assert.Equal(3, (await Notes(s.ReaderId, "forms.mention", rid)).Count);
        Assert.Equal(2, (await Notes(s.SubId, "forms.mention", rid)).Count);
        var edited = (await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray().Single(c => c!["id"]!.GetValue<string>() == first)!;
        Assert.Equal(["واحد اعتبارات گفتگو", "کمیتهٔ اعتبار گفتگو"],
            edited["groupMentions"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray());

        // the watchers' digest does not repeat what a mention told them at once
        await SendDue();
        var digest = Assert.Single(await Notes(s.SubId, "forms.watch", rid));
        Assert.Equal("نظر کارشناس پرونده: «@«CR-1» نظر واحد را بفرستید.»", digest.Body);
    }

    [DbFact]
    public async Task GroupMentionsNeedTheDirectoryAndOneClearName()
    {
        var s = await Init();
        var sid = await FormsKit.SecurableOf(s.Admin, s.FormId);
        var north = await Unit("شعبهٔ شمال گفتگو");
        var south = await Unit("شعبهٔ جنوب گفتگو");
        var northOffice = await Unit("دفتر وام گفتگو", north);
        var southOffice = await Unit("دفتر وام گفتگو", south);
        var n = await app.CreateUser("dc_north", displayName: "کارشناس شمال");
        var so = await app.CreateUser("dc_south", displayName: "کارشناس جنوب");
        await Place(northOffice, n);
        await Place(southOffice, so);
        await FormsKit.Grant(s.Admin, sid, n, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(s.Admin, sid, so, BuiltinLevels.ReadLevel.Id);
        var rid = await Request(s, "درخواست نام‌بردن واحد");

        // suggestions: groups and units by name (a unit with the unit it belongs to), for people who may comment; units of
        // one name in the order of the units they belong to, whichever was made first
        var found = (await s.Clerk.GetJson(Url(s, rid, "/mention-groups?q=" + Uri.EscapeDataString("دفتر وام گفتگو")))).AsArray();
        Assert.Equal([southOffice.ToString(), northOffice.ToString()], found.Select(x => x!["id"]!.GetValue<string>()).ToArray());
        Assert.All(found, x => Assert.Equal("org_unit", x!["type"]!.GetValue<string>()));
        Assert.Equal(["شعبهٔ جنوب گفتگو", "شعبهٔ شمال گفتگو"], found.Select(x => x!["detail"]!.GetValue<string>()).ToArray());
        Assert.Equal(404, await s.Outsider.GetAsync(Url(s, rid, "/mention-groups?q=x")).Status());
        Assert.Equal(403, await s.Viewer.GetAsync(Url(s, rid, "/mention-groups?q=x")).Status());

        // two units of one name: the one picked from the suggestions
        Assert.Equal("چند گروه یا واحد «دفتر وام گفتگو» نام دارند؛ آن را از فهرست پیشنهادها برگزینید.",
            await Refused(s.Clerk, s, rid, new { body = "@«دفتر وام گفتگو» ببینید" }));
        await Comment(s.Clerk, s, rid, "@«دفتر وام گفتگو» ببینید", mentions: [new { type = "org_unit", id = southOffice }]);
        Assert.Single(await Notes(so, "forms.mention", rid));
        Assert.Empty(await Notes(n, "forms.mention", rid));
        Assert.Equal("گروه یا واحدی با نام «گروه ناشناخته» پیدا نشد.", await Refused(s.Clerk, s, rid, new { body = "@«گروه ناشناخته» ببینید" }));
        // at most five groups or units in a comment, of at most 500 people each
        Assert.Equal("در هر نظر حداکثر ۵ گروه یا واحد را می‌توان نام برد.", await Refused(s.Clerk, s, rid, new { body = "@«الف» @«ب» @«پ» @«ت» @«ث» @«ج»" }));
        var crowd = await Group("همهٔ کارکنان گفتگو");
        await app.Database.Db.Exec("""
            with people as (
              insert into iam.users (id, username, display_name, password_hash, status)
              select gen_random_uuid(), 'dc_crowd' || g, 'کارمند ' || g, 'x', 'active' from generate_series(1, 501) g
              returning id)
            insert into iam.group_members (group_id, user_id) select @crowd, id from people
            """, new { crowd });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        Assert.Equal("«همهٔ کارکنان گفتگو» بیش از ۵۰۰ عضو دارد؛ گروه یا واحد کوچک‌تری را نام ببرید.",
            await Refused(s.Clerk, s, rid, new { body = "@«همهٔ کارکنان گفتگو» ببینید" }));

        // someone who may not browse colleagues names people by their usernames, not groups
        var noDirectory = await app.CreateUser("dc_nodir", displayName: "همکار بی‌فهرست");
        await FormsKit.Grant(s.Admin, sid, noDirectory, BuiltinLevels.ContributeLevel.Id);
        await s.Admin.PostJson($"/api/securables/{WellKnown.SystemSecurable}/permissions", new
        {
            principalType = "user", principalId = noDirectory, permissionLevelId = BuiltinLevels.Member.Id, effect = "deny",
        });
        var c = await app.Login("dc_nodir");
        Assert.Equal(403, await c.GetAsync(Url(s, rid, "/mention-groups?q=x")).Status());
        Assert.Equal("نام بردن گروه‌ها و واحدها برای شما باز نیست؛ همکاران را با نام کاربری‌شان نام ببرید.",
            await Refused(c, s, rid, new { body = "@«دفتر وام گفتگو» ببینید", mentions = new[] { new { type = "org_unit", id = southOffice } } }));
        await c.PostJson(Url(s, rid, "/comments"), new { body = "@dc_south ببینید" });
        Assert.Equal(2, (await Notes(so, "forms.mention", rid)).Count);
    }

    [DbFact]
    public async Task WhatACommentNamedStaysNamedWhenItsTextIsEdited()
    {
        var s = await Init();
        await Window(s, 60);
        var sid = await FormsKit.SecurableOf(s.Admin, s.FormId);
        var committee = await Group("کمیتهٔ بازبینی گفتگو", s.ReaderId);
        var office = await Unit("دفتر بازبینی گفتگو");
        var ux = await app.CreateUser("dc_ux", displayName: "کارشناس دفتر بازبینی");
        await Place(office, ux);
        await FormsKit.Grant(s.Admin, sid, ux, BuiltinLevels.ReadLevel.Id);
        var leaver = await app.CreateUser("dc_leaver", displayName: "همکار رفتنی");
        await FormsKit.Grant(s.Admin, sid, leaver, BuiltinLevels.ReadLevel.Id);
        var rid = await Request(s, "درخواست نام‌های دگرگون‌شده");
        // the comment box sends the groups a comment names, picked from the suggestions or (editing) kept from the comment
        object[] picks = [new { type = "group", id = committee }, new { type = "org_unit", id = office }];
        const string named = "@«کمیتهٔ بازبینی گفتگو» و @«دفتر بازبینی گفتگو» و @dc_leaver";
        var cid = await Comment(s.Clerk, s, rid, named + " لطفا بررسی کنید", mentions: picks);
        Guid[] told = [s.ReaderId, ux, leaver];
        foreach (var id in told) Assert.Single(await Notes(id, "forms.mention", rid));
        async Task<JsonNode> Shown() => (await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray().Single(x => x!["id"]!.GetValue<string>() == cid)!;
        static string[] GroupNames(JsonNode c) => c["groupMentions"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray();

        // within the edit window the group is renamed, the unit closed and the colleague leaves
        await app.Database.Db.Exec("update iam.groups set name = 'کمیتهٔ اعتبارسنجی گفتگو' where id = @committee", new { committee });
        await app.Database.Db.Exec("update iam.org_units set deleted_at = now() where id = @office", new { office });
        await app.Database.Db.Exec("update iam.users set status = 'disabled' where id = @leaver", new { leaver });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();

        // the writer fixes a typo — through the comment box, and through the API without the picks: what the comment named
        // stays named as it was written, and nobody hears of it again
        await s.Clerk.PutJson(Url(s, rid, $"/comments/{cid}"), new { body = named + " لطفاً بررسی کنید", mentions = picks });
        await s.Clerk.PutJson(Url(s, rid, $"/comments/{cid}"), new { body = named + " لطفاً بررسی کنید." });
        var shown = await Shown();
        Assert.Equal(named + " لطفاً بررسی کنید.", shown["body"]!.GetValue<string>());
        Assert.Equal(["دفتر بازبینی گفتگو", "کمیتهٔ بازبینی گفتگو"], GroupNames(shown));
        Assert.Equal(["dc_leaver"], Usernames(shown["mentions"]!));
        foreach (var id in told) Assert.Single(await Notes(id, "forms.mention", rid));

        // naming them anew is another matter: the group by the name it no longer has, the unit closed, the colleague gone
        Assert.Equal("گروه یا واحدی با نام «کمیتهٔ بازبینی گفتگو» پیدا نشد.", await Refused(s.Clerk, s, rid, new { body = "@«کمیتهٔ بازبینی گفتگو» دوباره", mentions = picks }));
        Assert.Equal("گروه یا واحدی با نام «دفتر بازبینی گفتگو» پیدا نشد.", await Refused(s.Clerk, s, rid, new { body = "@«دفتر بازبینی گفتگو» دوباره", mentions = picks }));
        Assert.Equal("«⁦@dc_leaver⁩» را نمی‌توان در این نظر نام برد: همکاری با این نام کاربری که به این رکورد دسترسی داشته باشد پیدا نشد.",
            await Refused(s.Clerk, s, rid, new { body = "@dc_leaver دوباره" }));
        // and in the comment itself, the group's new name names it (its members heard of the comment already)
        await s.Clerk.PutJson(Url(s, rid, $"/comments/{cid}"), new { body = "@«کمیتهٔ اعتبارسنجی گفتگو» لطفاً بررسی کنید." });
        Assert.Equal(["کمیتهٔ اعتبارسنجی گفتگو"], GroupNames(await Shown()));
        Assert.Empty((await Shown())["mentions"]!.AsArray());
        foreach (var id in told) Assert.Single(await Notes(id, "forms.mention", rid));
    }

    // ------------------------------------------------------------------ plain text of a comment

    [Theory]
    [InlineData("**مهم** و __فوری__", "مهم و فوری")]
    [InlineData("*کج* و _کج_", "کج و کج")]
    [InlineData("با `کد ۱۲` و [سامانه](https://bank.ir/a?b=1)", "با کد ۱۲ و سامانه (https://bank.ir/a?b=1)")]
    [InlineData("```sql\nselect 1\n```", "select 1\n")]
    [InlineData("a*b*c و snake_case_name و ۲*۳*۴ و a**b**c و x__y__z", "a*b*c و snake_case_name و ۲*۳*۴ و a**b**c و x__y__z")]
    [InlineData("***هر دو***", "هر دو")]
    [InlineData("[پیوند](javascript:alert(1))", "[پیوند](javascript:alert(1))")]
    [InlineData("- یکم\n- دوم", "- یکم\n- دوم")]
    public void NotificationsCarryTheTextWithoutItsMarks(string body, string plain) =>
        Assert.Equal(plain, Collaboration.Plain(body));
}
