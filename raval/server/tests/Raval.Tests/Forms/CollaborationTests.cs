using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Realtime;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Collaboration on records (docs/spec/WORK.md §D): watchers and their debounced notifications, @mentions in comments,
/// links between records of any forms — and that none of it reveals a record, a title or a value the person cannot read.
/// Notifications are sent by calling <see cref="Collaboration.SendDue"/> with a clock moved forward, as the job does.
/// </summary>
public class CollaborationTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record Setup(
        HttpClient Admin, HttpClient Clerk, HttpClient Reader, HttpClient Full, HttpClient Outsider, HttpClient Other,
        Guid AdminId, Guid ClerkId, Guid ReaderId, Guid FullId, Guid OutsiderId, Guid OtherId, Guid Rev1Id, Guid Rev2Id,
        Guid FormId, Guid VaultId, HttpClient ViewOnly, Guid ViewOnlyId, Guid WorkspaceId);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        var adminId = await app.CreateUser("co_admin", admin: true, displayName: "مدیر سامانه");
        var clerkId = await app.CreateUser("co_clerk", displayName: "کارشناس وام");
        var readerId = await app.CreateUser("co_reader", displayName: "خوانندهٔ پرونده");
        var fullId = await app.CreateUser("co_full", displayName: "مدیر اعتبارات");
        var outsiderId = await app.CreateUser("co_out", displayName: "همکار بیرونی");
        var otherId = await app.CreateUser("co_other", displayName: "کارشناس شعبهٔ ب");
        var rev1 = await app.CreateUser("co_rev1", displayName: "بررسی‌کنندهٔ یکم");
        var rev2 = await app.CreateUser("co_rev2", displayName: "بررسی‌کنندهٔ دوم");
        // reads the records, not their history (the built-in «فقط مشاهده» level has no ViewVersions)
        var viewOnlyId = await app.CreateUser("co_view", displayName: "ناظر فقط‌دیدنی");
        var admin = await app.Login("co_admin");
        var ws = await FormsKit.Workspace(admin, "collab");
        var formId = await FormsKit.Form(admin, ws, "collab_loans", $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"currency","key":"amount","label":"مبلغ"},
              {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
              {"type":"textarea","key":"note","label":"یادداشت داخلی","access":{"hiddenFor":[{"type":"user","id":"{{{readerId}}}","name":"reader"}]}},
              {"type":"user","key":"reviewer","label":"بررسی‌کننده","responsible":true},
              {"type":"user","key":"auditor","label":"ممیز","responsible":true,"access":{"hiddenFor":[{"type":"user","id":"{{{readerId}}}","name":"reader"}]}}
            ],"settings":{"titleTemplate":"{{customer}}"}}
            """);
        var sid = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, sid, clerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, sid, readerId, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, sid, fullId, BuiltinLevels.FullControl.Id);
        await FormsKit.Grant(admin, sid, otherId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"B"}""");
        await FormsKit.Grant(admin, sid, rev1, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, sid, rev2, BuiltinLevels.ReadLevel.Id);
        await FormsKit.Grant(admin, sid, viewOnlyId, BuiltinLevels.ViewOnly.Id);
        // a form only the administrator reads
        var vault = await FormsKit.Form(admin, ws, "collab_vault", """
            {"components":[{"type":"text","key":"name","label":"نام","required":true}],"settings":{"titleTemplate":"{{name}}"}}
            """);
        var s = new Setup(admin, await app.Login("co_clerk"), await app.Login("co_reader"), await app.Login("co_full"), await app.Login("co_out"),
            await app.Login("co_other"), adminId, clerkId, readerId, fullId, outsiderId, otherId, rev1, rev2, formId, vault,
            await app.Login("co_view"), viewOnlyId, ws);
        Setups[app] = s;
        return s;
    }

    private static object User(Guid id) => new { type = "user", id, name = "?" };

    /// <summary>A loan written by the clerk (creator and owner), its creation already announced.</summary>
    private async Task<string> Loan(Setup s, string customer, Guid? reviewer = null, Guid? auditor = null, string branch = "A")
    {
        var data = new Dictionary<string, object?> { ["customer"] = customer, ["branch"] = branch, ["amount"] = 1_000_000 };
        if (reviewer is { } r) data["reviewer"] = User(r);
        if (auditor is { } a) data["auditor"] = User(a);
        var id = (await FormsKit.Create(s.Clerk, s.FormId, data))["id"]!.GetValue<string>();
        await SendDue();
        return id;
    }

    private string Url(Setup s, string rid, string tail = "") => $"/api/forms/{s.FormId}/records/{rid}{tail}";

    private Task Edit(Setup s, HttpClient c, string rid, object data) => c.PutJson(Url(s, rid), new { data });

    /// <summary>What the watcher job does, with the clock <paramref name="ahead"/> (default: past the debounce).</summary>
    private async Task<DigestResult> SendDue(TimeSpan? ahead = null)
    {
        using var scope = app.Services.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        var r = await app.Services.GetRequiredService<Collaboration>().SendDue(notifier, DateTime.UtcNow + (ahead ?? Collaboration.Debounce + TimeSpan.FromSeconds(5)));
        await notifier.Flush();
        return r;
    }

    private sealed record Note(string Title, string? Body, string? Link);

    private async Task<List<Note>> Notes(Guid userId, string kind, string recordId)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return (await c.QueryAsync<(string Title, string? Body, string? Link)>("""
            select title, body, link from core.notifications where user_id = @userId and kind = @kind and data->>'recordId' = @recordId order by created_at, id
            """, new { userId, kind, recordId })).Select(x => new Note(x.Title, x.Body, x.Link)).ToList();
    }

    private static string Text(Note n) => n.Title + "\n" + n.Body + "\n" + n.Link;

    // ------------------------------------------------------------------ watchers

    [DbFact]
    public async Task ThreeQuickEditsGiveOneNotification()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت سه ویرایش");
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        foreach (var amount in new[] { 2_000_000, 3_000_000, 4_000_000 }) await Edit(s, s.Admin, rid, new { amount });

        // the record is not quiet for long enough yet
        await SendDue(TimeSpan.Zero);
        Assert.Empty(await Notes(s.ReaderId, "forms.watch", rid));

        await SendDue();
        var reader = Assert.Single(await Notes(s.ReaderId, "forms.watch", rid));
        Assert.Contains("۳ تغییر", reader.Title);
        Assert.Contains("شرکت سه ویرایش", reader.Title);
        Assert.Contains("«مبلغ»", reader.Body);
        Assert.Contains("۴٬۰۰۰٬۰۰۰ ریال", reader.Body);
        Assert.Equal($"/forms/{s.FormId}/records/{rid}", reader.Link);
        // the creator watches automatically; whoever made the edits hears nothing of them
        Assert.Single(await Notes(s.ClerkId, "forms.watch", rid));
        Assert.Empty(await Notes(s.AdminId, "forms.watch", rid));
        // nothing is sent twice
        await SendDue();
        Assert.Single(await Notes(s.ReaderId, "forms.watch", rid));

        // a later edit, and a status change, give the next one
        await s.Admin.PutJson(Url(s, rid), new { data = new { amount = 5_000_000 }, status = "archived" });
        await SendDue();
        var second = await Notes(s.ReaderId, "forms.watch", rid);
        Assert.Equal(2, second.Count);
        Assert.Contains("وضعیت: «بایگانی»", second[1].Body);
    }

    [DbFact]
    public async Task WatchersAreNotifiedOnlyWhileTheyCanReadAndSeeNoMaskedOrHiddenValue()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت محرمانه");
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        await s.Full.PostJson(Url(s, rid, "/watch"), new { });
        await Edit(s, s.Admin, rid, new { nationalCode = "0499370899", note = "متن کاملاً محرمانه", amount = 7_000_000 });
        await SendDue();

        // the reader: masked national code, nothing of the field hidden from them (neither its value nor its label)
        var reader = Text(Assert.Single(await Notes(s.ReaderId, "forms.watch", rid)));
        Assert.DoesNotContain("0499370899", reader);
        Assert.Contains("••••0899", reader);
        Assert.DoesNotContain("متن کاملاً محرمانه", reader);
        Assert.DoesNotContain("یادداشت داخلی", reader);
        Assert.Contains("۷٬۰۰۰٬۰۰۰ ریال", reader);
        // someone who may see everything gets everything
        var full = Text(Assert.Single(await Notes(s.FullId, "forms.watch", rid)));
        Assert.Contains("0499370899", full);
        Assert.Contains("متن کاملاً محرمانه", full);

        // an edit of nothing but the hidden field is no news for the reader
        await Edit(s, s.Admin, rid, new { note = "متن دیگری" });
        await SendDue();
        Assert.Single(await Notes(s.ReaderId, "forms.watch", rid));
        Assert.Equal(2, (await Notes(s.FullId, "forms.watch", rid)).Count);

        // once the reader may no longer read the record (unique permissions denying them), they hear nothing more
        var sid = (await s.Admin.PostJson(Url(s, rid, "/securable"), new { }))["securableId"]!.GetValue<string>();
        await s.Admin.PostJson($"/api/securables/{sid}/permissions", new
        {
            principalType = "user", principalId = s.ReaderId, permissionLevelId = BuiltinLevels.ReadLevel.Id, effect = "deny",
        });
        Assert.Equal(404, await s.Reader.GetAsync(Url(s, rid)).Status());
        await Edit(s, s.Admin, rid, new { amount = 8_000_000 });
        await SendDue();
        Assert.Single(await Notes(s.ReaderId, "forms.watch", rid));
        Assert.Equal(3, (await Notes(s.FullId, "forms.watch", rid)).Count);
        // and the record's watchers list no longer shows them to others
        var watchers = (await s.Full.GetJson(Url(s, rid, "/watchers")))["watchers"]!.AsArray();
        Assert.DoesNotContain(watchers, w => w!["userId"]!.GetValue<string>() == s.ReaderId.ToString());
        Assert.Equal(404, await s.Reader.GetAsync(Url(s, rid, "/watchers")).Status());
    }

    [DbFact]
    public async Task AutomaticAndExplicitWatchersWithTrimmedReasons()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت ناظران", reviewer: s.Rev1Id, auditor: s.Rev2Id);

        // the creator (also the owner) and the people in «مسئول» fields watch
        var clerk = await s.Clerk.GetJson(Url(s, rid, "/watchers"));
        Assert.True(clerk["watching"]!.GetValue<bool>());
        Assert.Equal(["creator", "owner"], clerk["reasons"]!.AsArray().Select(x => x!.GetValue<string>()).Order().ToArray());
        string[] Names(JsonNode w) => w["watchers"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray();
        Assert.Contains("بررسی‌کنندهٔ یکم", Names(clerk));
        Assert.Contains("بررسی‌کنندهٔ دوم", Names(clerk));

        // the auditor field is hidden from the reader: the list does not tell them who is in it
        var reader = await s.Reader.GetJson(Url(s, rid, "/watchers"));
        Assert.False(reader["watching"]!.GetValue<bool>());
        Assert.Contains("بررسی‌کنندهٔ یکم", Names(reader));
        Assert.DoesNotContain("بررسی‌کنندهٔ دوم", Names(reader));

        // watch / unwatch
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        reader = await s.Reader.GetJson(Url(s, rid, "/watchers"));
        Assert.True(reader["watching"]!.GetValue<bool>());
        Assert.Equal(["manual"], reader["reasons"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Contains("خوانندهٔ پرونده", Names(await s.Clerk.GetJson(Url(s, rid, "/watchers"))));

        // unwatching is kept: commenting again does not bring the clerk back
        await s.Clerk.DeleteAsync(Url(s, rid, "/watch"));
        Assert.False((await s.Clerk.GetJson(Url(s, rid, "/watchers")))["watching"]!.GetValue<bool>());
        await s.Clerk.PostJson(Url(s, rid, "/comments"), new { body = "مدارک کامل است." });
        Assert.False((await s.Clerk.GetJson(Url(s, rid, "/watchers")))["watching"]!.GetValue<bool>());
        await SendDue();
        Assert.Empty(await Notes(s.ClerkId, "forms.watch", rid));
        Assert.Single(await Notes(s.ReaderId, "forms.watch", rid)); // the comment reached the reader

        // people who comment watch from then on
        await s.Full.PostJson(Url(s, rid, "/comments"), new { body = "بررسی شد." });
        var full = await s.Full.GetJson(Url(s, rid, "/watchers"));
        Assert.True(full["watching"]!.GetValue<bool>());
        Assert.Contains("commenter", full["reasons"]!.AsArray().Select(x => x!.GetValue<string>()));

        // nobody outside the record learns anything
        Assert.Equal(404, await s.Outsider.GetAsync(Url(s, rid, "/watchers")).Status());
        Assert.Equal(404, await s.Other.GetAsync(Url(s, rid, "/watchers")).Status());
        Assert.Equal(404, await s.Other.PostAsJsonAsync(Url(s, rid, "/watch"), new { }).Status());
    }

    [DbFact]
    public async Task ReassignedPeopleHearOfItAndKeepWatching()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت جابه‌جایی", reviewer: s.Rev1Id);
        Assert.Contains("ثبت کرد", Assert.Single(await Notes(s.Rev1Id, "forms.watch", rid)).Body);

        await Edit(s, s.Admin, rid, new { reviewer = User(s.Rev2Id) });
        await SendDue();
        // the one who was taken off hears of it, as does the new reviewer
        Assert.Equal(2, (await Notes(s.Rev1Id, "forms.watch", rid)).Count);
        Assert.Contains("«بررسی‌کننده»: بررسی‌کنندهٔ دوم", Assert.Single(await Notes(s.Rev2Id, "forms.watch", rid)).Body);
        // and keeps watching
        var rev1 = await app.Login("co_rev1");
        Assert.True((await rev1.GetJson(Url(s, rid, "/watchers")))["watching"]!.GetValue<bool>());
        await Edit(s, s.Admin, rid, new { amount = 9_000_000 });
        await SendDue();
        Assert.Equal(3, (await Notes(s.Rev1Id, "forms.watch", rid)).Count);
    }

    [DbFact]
    public async Task DraftsAreAnnouncedOnceSubmitted()
    {
        var s = await Init();
        var rid = (await FormsKit.Create(s.Clerk, s.FormId, new { customer = "شرکت پیش‌نویس", branch = "A", reviewer = User(s.Rev1Id) }, status: "draft"))["id"]!.GetValue<string>();
        await Edit(s, s.Clerk, rid, new { amount = 3_000_000 });
        await SendDue();
        Assert.Empty(await Notes(s.Rev1Id, "forms.watch", rid));

        // a comment on the draft is news for its watchers all the same
        await s.Full.PostJson(Url(s, rid, "/comments"), new { body = "لطفاً پیش از ثبت، مبلغ را بازبینی کنید." });
        await SendDue();
        Assert.StartsWith("نظر تازه روی", Assert.Single(await Notes(s.ClerkId, "forms.watch", rid)).Title);
        Assert.Single(await Notes(s.Rev1Id, "forms.watch", rid));

        await s.Clerk.PutJson(Url(s, rid), new { data = new { }, status = "submitted" });
        await SendDue();
        var notes = await Notes(s.Rev1Id, "forms.watch", rid);
        Assert.Equal(2, notes.Count);
        Assert.Contains("وضعیت: «ثبت‌شده»", notes[1].Body);
    }

    [DbFact]
    public async Task WatchersWhoMayNotReadTheHistoryHearOnlyHowTheRecordNowStands()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت میانی");
        await s.ViewOnly.PostJson(Url(s, rid, "/watch"), new { });
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        // the view-only person reads the record, not its history
        Assert.Equal(403, await s.ViewOnly.GetAsync(Url(s, rid, "/history")).Status());

        // a value and a status that stood for a moment, both overwritten before anyone was told
        await Edit(s, s.Admin, rid, new { amount = 9_000_000 });
        await s.Admin.PutJson(Url(s, rid), new { data = new { }, status = "archived" });
        await s.Full.PutJson(Url(s, rid), new { data = new { amount = 2_000_000 }, status = "submitted" });
        Assert.Equal(2_000_000, (await s.ViewOnly.GetJson(Url(s, rid)))["record"]!["data"]!["amount"]!.GetValue<decimal>());
        await SendDue();

        var note = Assert.Single(await Notes(s.ViewOnlyId, "forms.watch", rid));
        var viewOnly = Text(note);
        Assert.DoesNotContain("۹٬۰۰۰٬۰۰۰", viewOnly);   // the value in between
        Assert.DoesNotContain("بایگانی", viewOnly);      // the status in between (now as it was before: not news)
        Assert.DoesNotContain("وضعیت", viewOnly);
        Assert.DoesNotContain("مدیر سامانه", viewOnly);  // nor who made which change
        Assert.DoesNotContain("مدیر اعتبارات", viewOnly);
        Assert.Contains("«مبلغ»: ۲٬۰۰۰٬۰۰۰ ریال", viewOnly);   // the record as it now stands
        Assert.Equal("«شرکت میانی» تغییر کرد", note.Title);

        // whoever may read the history hears of each change and who made it
        var reader = Text(Assert.Single(await Notes(s.ReaderId, "forms.watch", rid)));
        Assert.Contains("۹٬۰۰۰٬۰۰۰", reader);
        Assert.Contains("وضعیت: «بایگانی»", reader);
        Assert.Contains("مدیر سامانه", reader);

        // a field changed and changed back is no news to them either; a comment is
        await Edit(s, s.Admin, rid, new { branch = "B" });
        await Edit(s, s.Full, rid, new { branch = "A" });
        await s.Full.PostJson(Url(s, rid, "/comments"), new { body = "شعبه درست شد." });
        await SendDue();
        var second = (await Notes(s.ViewOnlyId, "forms.watch", rid))[1];
        Assert.Equal("نظر تازه روی «شرکت میانی»", second.Title);
        Assert.DoesNotContain("شعبه»", Text(second));
        Assert.Contains("«شعبه درست شد.»", second.Body);
    }

    [DbFact]
    public async Task PeopleTakenOutOfAResponsibleFieldAreNoLongerCalledResponsible()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت جانشین", reviewer: s.Rev1Id);
        await Edit(s, s.Admin, rid, new { reviewer = User(s.Rev2Id) });
        await SendDue();
        JsonNode? Listed(JsonNode w, Guid id) => w["watchers"]!.AsArray().FirstOrDefault(x => x!["userId"]!.GetValue<string>() == id.ToString());
        string[] Reasons(JsonNode? x) => x?["reasons"]!.AsArray().Select(r => r!.GetValue<string>()).ToArray() ?? [];

        // the field holds the second reviewer only; the view-only person may not read who held it before
        Assert.Equal(s.Rev2Id.ToString(), (await s.ViewOnly.GetJson(Url(s, rid)))["record"]!["data"]!["reviewer"]!["id"]!.GetValue<string>());
        Assert.Equal(403, await s.ViewOnly.GetAsync(Url(s, rid, "/history")).Status());
        var viewOnly = await s.ViewOnly.GetJson(Url(s, rid, "/watchers"));
        Assert.Equal(["responsible"], Reasons(Listed(viewOnly, s.Rev2Id)));
        // the first reviewer still watches: to them it is a watcher like any other, neither «مسئول» nor «پیش‌تر مسئول»
        Assert.Equal(["manual"], Reasons(Listed(viewOnly, s.Rev1Id)));

        // someone who reads the history is told why they still watch
        var reader = await s.Reader.GetJson(Url(s, rid, "/watchers"));
        Assert.Equal(["former"], Reasons(Listed(reader, s.Rev1Id)));
        Assert.Equal(["responsible"], Reasons(Listed(reader, s.Rev2Id)));
        var rev1 = await app.Login("co_rev1");
        var theirs = await rev1.GetJson(Url(s, rid, "/watchers"));
        Assert.True(theirs["watching"]!.GetValue<bool>());
        Assert.Equal(["former"], theirs["reasons"]!.AsArray().Select(r => r!.GetValue<string>()).ToArray());

        // put back into the field, they are «مسئول» again
        await Edit(s, s.Admin, rid, new { reviewer = User(s.Rev1Id) });
        await SendDue();
        Assert.Equal(["responsible"], Reasons(Listed(await s.ViewOnly.GetJson(Url(s, rid, "/watchers")), s.Rev1Id)));
    }

    [DbFact]
    public async Task PeopleAssignedAfterTheyUnwatchedWatchAgainUntilTheyUnwatchOnceMore()
    {
        var s = await Init();
        var rev1 = await app.Login("co_rev1");
        var rid = await Loan(s, "شرکت واگذاری");
        // the first reviewer unwatched the record before it concerned them
        await rev1.DeleteAsync(Url(s, rid, "/watch"));
        Assert.False((await rev1.GetJson(Url(s, rid, "/watchers")))["watching"]!.GetValue<bool>());

        // now it is assigned to them: they hear of it and watch it
        await Edit(s, s.Admin, rid, new { reviewer = User(s.Rev1Id) });
        await SendDue();
        Assert.Contains("«بررسی‌کننده»: بررسی‌کنندهٔ یکم", Assert.Single(await Notes(s.Rev1Id, "forms.watch", rid)).Body);
        var theirs = await rev1.GetJson(Url(s, rid, "/watchers"));
        Assert.True(theirs["watching"]!.GetValue<bool>());
        Assert.Equal(["responsible"], theirs["reasons"]!.AsArray().Select(r => r!.GetValue<string>()).ToArray());

        // unwatching once assigned is their choice, and it stands
        await rev1.DeleteAsync(Url(s, rid, "/watch"));
        await Edit(s, s.Admin, rid, new { amount = 5_000_000 });
        await SendDue();
        Assert.False((await rev1.GetJson(Url(s, rid, "/watchers")))["watching"]!.GetValue<bool>());
        Assert.Single(await Notes(s.Rev1Id, "forms.watch", rid));

        // as does unwatching right after an assignment, before anyone was told of it
        var rev2 = await app.Login("co_rev2");
        var other = await Loan(s, "شرکت واگذاری دوم");
        await Edit(s, s.Admin, other, new { reviewer = User(s.Rev2Id) });
        await rev2.DeleteAsync(Url(s, other, "/watch"));
        await SendDue();
        Assert.False((await rev2.GetJson(Url(s, other, "/watchers")))["watching"]!.GetValue<bool>());
        Assert.Empty(await Notes(s.Rev2Id, "forms.watch", other));
    }

    [DbFact]
    public async Task MaskedValuesAndCodesReadLeftToRightInNotifications()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت کد ملی");
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        await s.Full.PostJson(Url(s, rid, "/watch"), new { });
        await Edit(s, s.Admin, rid, new { nationalCode = "0499370899", customer = "Pars Leasing شرکت" });
        await SendDue();
        // isolated (LRI … PDI): in a right-to-left line the masked «••••0899» would otherwise read «0899••••» (an ordinal
        // comparison: a culture-aware one passes over the invisible isolates)
        var reader = Assert.Single(await Notes(s.ReaderId, "forms.watch", rid)).Body!;
        Assert.Contains("«کد ملی»: \u2066••••0899\u2069", reader, StringComparison.Ordinal);
        // a code reads left to right; other text with Latin letters keeps its own direction (FSI … PDI)
        var full = Assert.Single(await Notes(s.FullId, "forms.watch", rid)).Body!;
        Assert.Contains("«کد ملی»: \u20660499370899\u2069", full, StringComparison.Ordinal);
        Assert.Contains("«مشتری»: \u2068Pars Leasing شرکت\u2069", full, StringComparison.Ordinal);
        // Persian text needs no isolate
        await Edit(s, s.Admin, rid, new { customer = "شرکت کد ملی" });
        await SendDue();
        Assert.EndsWith("«مشتری»: شرکت کد ملی", (await Notes(s.FullId, "forms.watch", rid))[1].Body!, StringComparison.Ordinal);
    }

    [DbFact]
    public async Task TheDigestJobKeepsItselfGoing()
    {
        await Init();
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            await using var c = await app.Database.Db.OpenAsync();
            var job = await c.QueryFirstOrDefaultAsync<(string Status, DateTime? StartedAt, string? LastError)>(
                "select status, started_at, last_error from core.jobs where kind = @k order by created_at desc limit 1", new { k = WatchDigestJob.KindName });
            Assert.Null(job.LastError);
            if (job.StartedAt is not null && job.Status == "queued") break;   // it ran, and waits for its next pass
            Assert.True(DateTime.UtcNow < until, "the watcher job did not run");
            await Task.Delay(200);
        }
    }

    [DbFact]
    public async Task AutomationRulesCanNotifyTheWatchersWhoCanReadTheRecord()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت اتوماسیون", reviewer: s.Rev1Id);
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        await s.ViewOnly.PostJson(Url(s, rid, "/watch"), new { });
        // people who chose to watch and may not read this record (another branch; no access at all), and one who unwatched
        await app.Database.Db.Exec("insert into forms.record_watchers (record_id, user_id, watching, reason) select @rid::uuid, unnest(@ids::uuid[]), true, 'manual'",
            new { rid, ids = new[] { s.OtherId, s.OutsiderId } });
        await (await app.Login("co_rev1")).DeleteAsync(Url(s, rid, "/watch"));

        var rule = new
        {
            workspaceId = s.WorkspaceId, formId = s.FormId, name = "یادآوری به دنبال‌کنندگان", enabled = true,
            trigger = new { type = "manual" },
            actions = new object[] { new { type = "notify", special = new[] { "watchers" }, title = "یادآوری پرونده", body = "لطفاً پرونده را ببینید." } },
        };
        // «آزمایش روی یک رکورد»: who would hear of it
        var dry = await s.Full.PostJson("/api/automation/dry-run", new { rule, recordId = rid });
        Assert.True(dry["valid"]!.GetValue<bool>(), dry.ToJsonString());
        Assert.Equal(new[] { "خوانندهٔ پرونده", "کارشناس وام", "ناظر فقط‌دیدنی" }.Order(StringComparer.Ordinal),
            dry["actions"]![0]!["preview"]!["recipients"]!.AsArray().Select(x => x!.GetValue<string>()).Order(StringComparer.Ordinal));

        // saved and run from the record page: the watchers who can read the record are told, nobody else
        var ruleId = (await s.Full.PostJson("/api/automation/rules", rule))["id"]!.GetValue<string>();
        await s.Clerk.PostJson($"/api/automation/rules/{ruleId}/run", new { recordId = rid });
        await FormsKit.WaitJobs(app, "automation.run");
        var told = await app.Database.Db.Query<Guid>("select user_id from core.notifications where kind = 'automation' and data->>'recordId' = @rid", new { rid });
        Assert.Equal(new[] { s.ClerkId, s.ReaderId, s.ViewOnlyId }.Order(), told.Order());
    }

    // ------------------------------------------------------------------ mentions

    [DbFact]
    public async Task MentionsReachReadersAndOutsidersAreRefused()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت نام‌بردن");
        string[] Usernames(JsonNode list) => list.AsArray().Select(x => x!["username"]!.GetValue<string>()).ToArray();

        // suggestions: people who can read this record, nobody else
        var suggested = Usernames(await s.Clerk.GetJson(Url(s, rid, "/mentions?q=co_")));
        Assert.Contains("co_reader", suggested);
        Assert.Contains("co_full", suggested);
        Assert.DoesNotContain("co_out", suggested);
        Assert.DoesNotContain("co_other", suggested);   // reads branch B only
        Assert.DoesNotContain("co_clerk", suggested);   // not oneself
        Assert.Contains("co_reader", Usernames(await s.Clerk.GetJson(Url(s, rid, "/mentions?q=" + Uri.EscapeDataString("خواننده")))));
        // and only for people who can read the record: no oracle on other records
        Assert.Equal(404, await s.Outsider.GetAsync(Url(s, rid, "/mentions?q=co_")).Status());
        Assert.Equal(404, await s.Other.GetAsync(Url(s, rid, "/mentions?q=co_")).Status());

        // a mention of a reader: a notification that opens the comment
        await s.Full.PostJson(Url(s, rid, "/watch"), new { });
        var cid = (await s.Clerk.PostJson(Url(s, rid, "/comments"), new { body = "@co_reader و @CO_FULL لطفاً مدارک را ببینید." }))["id"]!.GetValue<string>();
        var note = Assert.Single(await Notes(s.ReaderId, "forms.mention", rid));
        Assert.Equal($"/forms/{s.FormId}/records/{rid}?comment={cid}", note.Link);
        Assert.Contains("کارشناس وام", note.Title);
        Assert.Contains("شرکت نام‌بردن", note.Title);
        Assert.Single(await Notes(s.FullId, "forms.mention", rid));
        var comment = (await s.Reader.GetJson(Url(s, rid, "/comments"))).AsArray().Single(c => c!["id"]!.GetValue<string>() == cid)!;
        Assert.Equal(["co_full", "co_reader"], Usernames(comment["mentions"]!).Order().ToArray());
        // a watcher who was named heard of the comment at once: the digest does not repeat it
        await SendDue();
        Assert.Empty(await Notes(s.FullId, "forms.watch", rid));

        // a mention of someone who cannot read the record is refused: nothing written, nothing sent
        async Task<string> Refused(string body)
        {
            var r = await s.Clerk.PostAsJsonAsync(Url(s, rid, "/comments"), new { body });
            Assert.Equal(422, (int)r.StatusCode);
            return (await FormsKit.ErrorBody(r))["errors"]!["body"]![0]!.GetValue<string>();
        }
        var outsider = await Refused("@co_out این را ببینید");
        Assert.Contains("@co_out", outsider);
        // the same answer for a person who cannot read this record and for an account that does not exist
        Assert.Equal(outsider.Replace("@co_out", "@x"), (await Refused("@co_other لطفاً")).Replace("@co_other", "@x"));
        Assert.Equal(outsider.Replace("@co_out", "@x"), (await Refused("@nobody_here لطفاً")).Replace("@nobody_here", "@x"));
        Assert.Single((await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray());
        Assert.Empty(await Notes(s.OutsiderId, "forms.mention", rid));
        Assert.Empty(await Notes(s.OtherId, "forms.mention", rid));

        // an e-mail address is no mention
        await s.Clerk.PostJson(Url(s, rid, "/comments"), new { body = "نامه به ali@bank.ir فرستاده شد." });
        Assert.Equal(2, (await s.Clerk.GetJson(Url(s, rid, "/comments"))).AsArray().Count);
    }

    [DbFact]
    public async Task SuggestionsNeedTheDirectoryAndPutTheConversationFirst()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت پیشنهاد");
        string First(JsonNode list) => list.AsArray()[0]!["username"]!.GetValue<string>();
        // by name «مدیر اعتبارات» comes after «بررسی‌کننده…» and «خوانندهٔ…»; once they have commented, they come first
        Assert.NotEqual("co_full", First(await s.Clerk.GetJson(Url(s, rid, "/mentions"))));
        await s.Full.PostJson(Url(s, rid, "/comments"), new { body = "دیدم." });
        Assert.Equal("co_full", First(await s.Clerk.GetJson(Url(s, rid, "/mentions"))));

        // someone who may not search colleagues (no directory permission) gets no suggestions, and may still name a reader
        var noDirectory = await app.CreateUser("co_nodir", displayName: "همکار بی‌فهرست");
        await FormsKit.Grant(s.Admin, await FormsKit.SecurableOf(s.Admin, s.FormId), noDirectory, BuiltinLevels.ContributeLevel.Id);
        await s.Admin.PostJson($"/api/securables/{WellKnown.SystemSecurable}/permissions", new
        {
            principalType = "user", principalId = noDirectory, permissionLevelId = BuiltinLevels.Member.Id, effect = "deny",
        });
        var c = await app.Login("co_nodir");
        Assert.Equal(403, await c.GetAsync(Url(s, rid, "/mentions?q=co_")).Status());
        await c.PostJson(Url(s, rid, "/comments"), new { body = "@co_reader لطفاً ببینید." });
        Assert.Single(await Notes(s.ReaderId, "forms.mention", rid));

        // nor are they told who chose to watch the record (the others in the list are on the page anyway)
        string[] Names(JsonNode w) => w["watchers"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray();
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        Assert.Contains("خوانندهٔ پرونده", Names(await s.Clerk.GetJson(Url(s, rid, "/watchers"))));
        var theirs = await c.GetJson(Url(s, rid, "/watchers"));
        Assert.DoesNotContain("خوانندهٔ پرونده", Names(theirs));
        Assert.Contains("کارشناس وام", Names(theirs));   // the writer of the record
        await c.PostJson(Url(s, rid, "/watch"), new { });
        Assert.Contains("manual", (await c.GetJson(Url(s, rid, "/watchers")))["reasons"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    // ------------------------------------------------------------------ links

    [DbFact]
    public async Task LinksShowTheOtherRecordOnlyToItsReaders()
    {
        var s = await Init();
        var a = await Loan(s, "شرکت مبدأ");
        var b = await Loan(s, "شرکت مقصد");
        var c = await Loan(s, "شرکت سوم");
        var secret = (await FormsKit.Create(s.Admin, s.VaultId, new { name = "پروندهٔ فوق‌سری" }))["id"]!.GetValue<string>();
        string Links(string rid, bool removed = false) => Url(s, rid, "/links" + (removed ? "?removed=true" : ""));
        string VaultLinks(string rid) => $"/api/forms/{s.VaultId}/records/{rid}/links";

        // the administrator links the loan to a record of a form only they read
        await s.Admin.PostJson(Links(a), new { kind = "blocks", targetId = secret });
        var clerkView = await s.Clerk.GetJson(Links(a));
        var item = Assert.Single(clerkView["items"]!.AsArray())!;
        Assert.Equal("blocks", item["kind"]!.GetValue<string>());
        Assert.True(item["confidential"]!.GetValue<bool>());
        Assert.Null(item["record"]);
        var raw = clerkView.ToJsonString();
        Assert.DoesNotContain("فوق‌سری", raw);
        Assert.DoesNotContain(secret, raw);
        Assert.DoesNotContain(s.VaultId.ToString(), raw);
        Assert.DoesNotContain("collab_vault", raw);
        // the administrator sees the record, and the other end shows the inverse kind
        Assert.Equal("پروندهٔ فوق‌سری", (await s.Admin.GetJson(Links(a)))["items"]![0]!["record"]!["title"]!.GetValue<string>());
        var back = Assert.Single((await s.Admin.GetJson(VaultLinks(secret)))["items"]!.AsArray())!;
        Assert.Equal("blocked_by", back["kind"]!.GetValue<string>());
        Assert.Equal(a, back["record"]!["id"]!.GetValue<string>());

        // a record the person cannot read is «not found», exactly like one that does not exist
        var hidden = await s.Clerk.PostAsJsonAsync(Links(a), new { kind = "relates", targetId = secret });
        var missing = await s.Clerk.PostAsJsonAsync(Links(a), new { kind = "relates", targetId = Guid.NewGuid() });
        Assert.Equal(404, (int)hidden.StatusCode);
        Assert.Equal(404, (int)missing.StatusCode);
        Assert.Equal((await FormsKit.ErrorBody(missing))["title"]!.GetValue<string>(), (await FormsKit.ErrorBody(hidden))["title"]!.GetValue<string>());
        // creating needs edit permission on the record
        Assert.Equal(403, await s.Reader.PostAsJsonAsync(Links(a), new { kind = "relates", targetId = b }).Status());
        Assert.Equal(422, await s.Clerk.PostAsJsonAsync(Links(a), new { kind = "loves", targetId = b }).Status());
        Assert.Equal(422, await s.Clerk.PostAsJsonAsync(Links(a), new { kind = "relates", targetId = a }).Status());

        // relates is one link whichever side it is made from
        var related = (await s.Clerk.PostJson(Links(a), new { kind = "relates", targetId = b }))["id"]!.GetValue<string>();
        Assert.Equal(409, await s.Clerk.PostAsJsonAsync(Links(a), new { kind = "relates", targetId = b }).Status());
        Assert.Equal(409, await s.Clerk.PostAsJsonAsync(Links(b), new { kind = "relates", targetId = a }).Status());
        // parent and child: one parent per record, never each other's parent
        await s.Clerk.PostJson(Links(a), new { kind = "parent", targetId = c });
        Assert.Equal("child", (await s.Reader.GetJson(Links(c)))["items"]!.AsArray().Single(x => x!["kind"]!.GetValue<string>() != "relates")!["kind"]!.GetValue<string>());
        Assert.Equal(409, await s.Clerk.PostAsJsonAsync(Links(b), new { kind = "parent", targetId = c }).Status());
        Assert.Equal(409, await s.Clerk.PostAsJsonAsync(Links(c), new { kind = "parent", targetId = a }).Status());
        Assert.Equal(409, await s.Clerk.PostAsJsonAsync(Links(a), new { kind = "child", targetId = c }).Status());

        // taking a link away (edit permission; kept for the activity stream)
        Assert.Equal(403, await s.Reader.DeleteAsync(Links(a) + "/" + related).Status());
        await s.Clerk.DeleteAsync(Links(a) + "/" + related);
        Assert.DoesNotContain((await s.Clerk.GetJson(Links(a)))["items"]!.AsArray(), x => x!["id"]!.GetValue<string>() == related);
        var removed = (await s.Clerk.GetJson(Links(a, removed: true)))["items"]!.AsArray().Single(x => x!["id"]!.GetValue<string>() == related)!;
        Assert.NotNull(removed["removedAt"]);
        Assert.Equal("کارشناس وام", removed["removedByName"]!.GetValue<string>());
        Assert.Equal(404, await s.Clerk.DeleteAsync(Links(a) + "/" + related).Status());

        // links of a record are for its readers only
        Assert.Equal(404, await s.Outsider.GetAsync(Links(a)).Status());
        Assert.Equal(404, await s.Other.GetAsync(Links(a)).Status());
        var readerView = await s.Reader.GetJson(Links(a));
        Assert.False(readerView["canEdit"]!.GetValue<bool>());
        Assert.True((await s.Clerk.GetJson(Links(a)))["canEdit"]!.GetValue<bool>());
    }

    // ------------------------------------------------------------------ mention parsing (shared with the web)

    private static readonly Lazy<JsonArray> Cases = new(() => JsonNode.Parse(File.ReadAllText(CasesFile()))!["cases"]!.AsArray());

    private static string CasesFile([CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", "mention-cases.json");
        if (File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Forms", "mention-cases.json");
            if (File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("mention-cases.json not found");
    }

    public static TheoryData<string> MentionCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in Cases.Value) data.Add(c!["name"]!.GetValue<string>());
        return data;
    }

    [Theory]
    [MemberData(nameof(MentionCases))]
    public void ParsesMentionsLikeTheWeb(string name)
    {
        var c = Cases.Value.Single(x => x!["name"]!.GetValue<string>() == name)!;
        var expected = c["mentions"]!.AsArray().Select(m => new MentionToken(m!["username"]!.GetValue<string>(), m["start"]!.GetValue<int>(), m["end"]!.GetValue<int>()));
        Assert.Equal(expected, Collaboration.ParseMentions(c["text"]!.GetValue<string>()));
    }

    private static readonly Lazy<JsonArray> GroupCases = new(() => JsonNode.Parse(File.ReadAllText(CasesFile()))!["groupCases"]!.AsArray());

    public static TheoryData<string> GroupMentionCases()
    {
        var data = new TheoryData<string>();
        foreach (var c in GroupCases.Value) data.Add(c!["name"]!.GetValue<string>());
        return data;
    }

    [Theory]
    [MemberData(nameof(GroupMentionCases))]
    public void ParsesGroupMentionsLikeTheWeb(string name)
    {
        var c = GroupCases.Value.Single(x => x!["name"]!.GetValue<string>() == name)!;
        var expected = c["groups"]!.AsArray().Select(m => new GroupMentionToken(m!["name"]!.GetValue<string>(), m["start"]!.GetValue<int>(), m["end"]!.GetValue<int>()));
        Assert.Equal(expected, Collaboration.ParseGroupMentions(c["text"]!.GetValue<string>()));
    }

    [Fact]
    public void LinkKindsReadBackFromBothEnds()
    {
        var (self, other) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var kind in Collaboration.LinkLabels.Keys)
        {
            var stored = Collaboration.Stored(kind, self, other)!.Value;
            Assert.Equal(kind, Collaboration.Seen(stored.Kind, stored.From == self));
        }
        Assert.Null(Collaboration.Stored("loves", self, other));
        Assert.Equal("child", Collaboration.Seen("parent", fromSide: false));
        Assert.Equal("relates", Collaboration.Seen("relates", fromSide: false));
    }
}
