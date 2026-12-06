using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Realtime;
using Raval.Modules.Forms.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>
/// Collaboration on a record many people have to do with (docs/spec/WORK.md §D): people who watched it and can no longer
/// read it, and colleagues whose names match but who may not read it, never push the people who can read it out of the
/// watcher list, the notifications or the @ suggestions — every limit counts people who can read the record, after the
/// access check. Its own fixture: the hundreds of colleagues it adds would slow every other collaboration test.
/// </summary>
public class CollaborationScaleTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record Setup(HttpClient Admin, HttpClient Clerk, HttpClient Reader, Guid ClerkId, Guid ReaderId, Guid FormId, Guid BranchB, Guid Readers);

    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        await app.CreateUser("sc_admin", admin: true, displayName: "مدیر سامانه");
        var clerkId = await app.CreateUser("sc_clerk", displayName: "کارشناس وام");
        var readerId = await app.CreateUser("sc_reader", displayName: "خوانندهٔ پرونده");
        var admin = await app.Login("sc_admin");
        var ws = await FormsKit.Workspace(admin, "crowd");
        var formId = await FormsKit.Form(admin, ws, "crowd_loans", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"currency","key":"amount","label":"مبلغ"}
            ],"settings":{"titleTemplate":"{{customer}}"}}
            """);
        var sid = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, sid, clerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(admin, sid, readerId, BuiltinLevels.ReadLevel.Id);
        // a group that reads the records of branch B only, and one that reads them all
        var branchB = await Group("خوانندگان شعبهٔ ب");
        var readers = await Group("خوانندگان همهٔ وام‌ها");
        await admin.PostJson($"/api/securables/{sid}/permissions", new
        {
            principalType = "group", principalId = branchB, permissionLevelId = BuiltinLevels.ReadLevel.Id,
            rowFilter = JsonNode.Parse("""{"field":"branch","op":"eq","value":"B"}"""),
        });
        await admin.PostJson($"/api/securables/{sid}/permissions", new { principalType = "group", principalId = readers, permissionLevelId = BuiltinLevels.ReadLevel.Id });
        var s = new Setup(admin, await app.Login("sc_clerk"), await app.Login("sc_reader"), clerkId, readerId, formId, branchB, readers);
        Setups[app] = s;
        return s;
    }

    private async Task<Guid> Group(string name)
    {
        var id = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.groups (id, name) values (@id, @name)", new { id, name });
        return id;
    }

    /// <summary>Active colleagues «{name} 001…» (optionally members of a group), with no access of their own.</summary>
    private async Task<Guid[]> People(int n, string prefix, string name, Guid? group = null)
    {
        await using var c = await app.Database.Db.OpenAsync();
        var ids = (await c.QueryAsync<Guid>("""
            insert into iam.users (id, username, display_name, password_hash, status)
            select gen_random_uuid(), @prefix || g, @name || ' ' || lpad(g::text, 3, '0'), 'x', 'active' from generate_series(1, @n) g
            returning id
            """, new { prefix, name, n })).ToArray();
        if (group is { } g)
            await c.ExecuteAsync("insert into iam.group_members (group_id, user_id) select @g, unnest(@ids::uuid[])", new { g, ids });
        app.Services.GetRequiredService<AccessService>().InvalidatePrincipals();
        return ids;
    }

    /// <summary>People who chose to watch the record (whether or not they may read it now).</summary>
    private async Task Watching(string rid, IEnumerable<Guid> people) =>
        await app.Database.Db.Exec("insert into forms.record_watchers (record_id, user_id, watching, reason) select @rid::uuid, unnest(@ids::uuid[]), true, 'manual'",
            new { rid, ids = people.ToArray() });

    private async Task<string> Loan(Setup s, string customer, string branch = "A")
    {
        var id = (await FormsKit.Create(s.Clerk, s.FormId, new { customer, branch, amount = 1_000_000 }))["id"]!.GetValue<string>();
        await SendDue();
        return id;
    }

    private string Url(Setup s, string rid, string tail = "") => $"/api/forms/{s.FormId}/records/{rid}{tail}";

    private async Task SendDue()
    {
        using var scope = app.Services.CreateScope();
        var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
        await app.Services.GetRequiredService<Collaboration>().SendDue(notifier, DateTime.UtcNow + Collaboration.Debounce + TimeSpan.FromSeconds(5));
        await notifier.Flush();
    }

    private async Task<int> Notes(Guid userId, string recordId) =>
        await app.Database.Db.Scalar<int>("select count(*)::int from core.notifications where user_id = @userId and kind = 'forms.watch' and data->>'recordId' = @recordId",
            new { userId, recordId });

    private static string[] Names(JsonNode w) => w["watchers"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()).ToArray();

    // ------------------------------------------------------------------ watchers

    [DbFact]
    public async Task OwnWatchStateAndTheListSurviveManyWhoCanNoLongerReadTheRecord()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت پرمخاطب");
        // by name they all come before the people who can read the record: some may read nothing here any more,
        // the others only the records of branch B
        await Watching(rid, await People(120, "sc_gone_", "000 همکار پیشین"));
        await Watching(rid, await People(120, "sc_bwatch_", "001 همکار شعبهٔ ب", s.BranchB));

        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });
        var w = await s.Reader.GetJson(Url(s, rid, "/watchers"));
        Assert.True(w["watching"]!.GetValue<bool>(), "after «دنبال کردن» the page says: " + w.ToJsonString());
        Assert.Equal(["manual"], w["reasons"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal(["خوانندهٔ پرونده", "کارشناس وام"], Names(w).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(2, w["count"]!.GetValue<int>());
        Assert.False(w["more"]!.GetValue<bool>());

        // and the button can take it back
        await s.Reader.DeleteAsync(Url(s, rid, "/watch"));
        Assert.False((await s.Reader.GetJson(Url(s, rid, "/watchers")))["watching"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task ReadersAreNotifiedWhateverTheNumberOfWatchersWhoCannotRead()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت فراموش‌شده");
        await Watching(rid, await People(520, "sc_gone_b_", "000 همکار پیشین دیگر"));
        await Watching(rid, await People(60, "sc_bwatch_b_", "001 همکار دیگر شعبهٔ ب", s.BranchB));
        await s.Reader.PostJson(Url(s, rid, "/watch"), new { });

        await s.Admin.PutJson(Url(s, rid), new { data = new { amount = 3_000_000 } });
        await SendDue();
        Assert.Equal(1, await Notes(s.ReaderId, rid));
        Assert.Equal(1, await Notes(s.ClerkId, rid));   // the writer of the record
        // and nobody who may not read it
        Assert.Equal(2, await app.Database.Db.Scalar<int>("select count(*)::int from core.notifications where kind = 'forms.watch' and data->>'recordId' = @rid", new { rid }));
    }

    [DbFact]
    public async Task TheListStopsAtItsLimitOfReadersAndSaysThereAreMore()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت پرطرفدار");
        // a hundred people who may read every loan watch it, among a hundred who may not read this one
        await Watching(rid, await People(100, "sc_fan_", "002 هوادار", s.Readers));
        await Watching(rid, await People(100, "sc_bfan_", "002 هوادار شعبهٔ ب", s.BranchB));

        var w = await s.Clerk.GetJson(Url(s, rid, "/watchers"));
        Assert.True(w["watching"]!.GetValue<bool>());          // the clerk, the 101st by name
        Assert.Equal(100, w["count"]!.GetValue<int>());
        Assert.True(w["more"]!.GetValue<bool>());
        Assert.DoesNotContain(Names(w), n => n.Contains("شعبهٔ ب"));
    }

    // ------------------------------------------------------------------ @ suggestions

    [DbFact]
    public async Task SuggestionsFindReadersBehindPeopleWhoCannotRead()
    {
        var s = await Init();
        var rid = await Loan(s, "شرکت پیشنهادها");
        async Task<string[]> Suggested(HttpClient c, Guid form, string record, string q) =>
            (await c.GetJson($"/api/forms/{form}/records/{record}/mentions?q=" + Uri.EscapeDataString(q))).AsArray().Select(x => x!["username"]!.GetValue<string>()).ToArray();

        // colleagues whose names match «خواننده» and come before the reader by name, none of whom may read the record:
        // some without any access, the others readers of branch B
        await People(60, "sc_old_", "خوانندهٔ اسبق");
        await People(60, "sc_breader_", "خوانندهٔ الف", s.BranchB);
        Assert.Equal(["sc_reader"], await Suggested(s.Clerk, s.FormId, rid, "خواننده"));

        // a form everyone may read in part (branch B): nobody can be ruled out before asking, the reader is found all the same
        var open = await FormsKit.Form(s.Admin, await FormsKit.Workspace(s.Admin, "crowd_open"), "crowd_open", """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]}
            ]}
            """);
        var sid = await FormsKit.SecurableOf(s.Admin, open);
        await s.Admin.PostJson($"/api/securables/{sid}/permissions", new
        {
            principalType = "everyone", permissionLevelId = BuiltinLevels.ReadLevel.Id,
            rowFilter = JsonNode.Parse("""{"field":"branch","op":"eq","value":"B"}"""),
        });
        await FormsKit.Grant(s.Admin, sid, s.ClerkId, BuiltinLevels.ContributeLevel.Id);
        await FormsKit.Grant(s.Admin, sid, s.ReaderId, BuiltinLevels.ReadLevel.Id);
        var other = (await FormsKit.Create(s.Clerk, open, new { customer = "شرکت باز", branch = "A" }))["id"]!.GetValue<string>();
        Assert.Equal(["sc_reader"], await Suggested(s.Clerk, open, other, "خواننده"));
    }
}
