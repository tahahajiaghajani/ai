using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Modules.Forms.Services;
using Raval.Modules.Search;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Finding;

/// <summary>
/// The parameters a record predicate adds to its statement (<see cref="RecordSecurity.Predicate"/> and
/// <see cref="RecordSecurity.AcrossForms"/>: the WHERE clause of record lists, exports, suggestions, the header search and
/// «کارهای من») are named for that statement alone. A counter the whole process shared named them before: taken modulo
/// 100000, it gave the second predicate of a «کارهای من» statement the first one's names once other requests had taken
/// 100000 names meanwhile, so the readable clause read the edit clause's values and listed records the person may not
/// read; an int, it turned negative after 2^31 names («@s-83648_me» is «@s» minus something), and every records statement
/// failed until the service restarted.
/// </summary>
public class PredicateNamesTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record Setup(HttpClient Admin, HttpClient Me, Guid MeId, UserContext Who, Guid X, Guid Y, string Hidden, string Shown);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        await app.CreateUser("pn_admin", admin: true, displayName: "مدیر سامانه");
        var meId = await app.CreateUser("pn_me", displayName: "کارشناس");
        var admin = await app.Login("pn_admin");
        var ws = await FormsKit.Workspace(admin, "pnames");
        const string schema = """
            {"components":[
              {"type":"text","key":"customer","label":"مشتری","required":true},
              {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]},
              {"type":"user","key":"reviewer","label":"بررسی‌کننده","responsible":true}
            ],"settings":{"numbering":{"prefix":"PN-","digits":4},"titleTemplate":"{{customer}}"}}
            """;
        // x is read for branch B only (no edits), y read and edited for branch A only: each predicate holds row filters
        var x = await FormsKit.Form(admin, ws, "pn_x", schema);
        var y = await FormsKit.Form(admin, ws, "pn_y", schema);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, x), meId, BuiltinLevels.ReadLevel.Id, """{"field":"branch","op":"eq","value":"B"}""");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, y), meId, BuiltinLevels.ContributeLevel.Id, """{"field":"branch","op":"eq","value":"A"}""");
        // named «مسئول» in two records of y: one of branch B, which is not theirs to read
        var hidden = Id(await FormsKit.Create(admin, y, new { customer = "شرکت پنهان شعبهٔ ب", branch = "B", reviewer = User(meId) }));
        var shown = Id(await FormsKit.Create(admin, y, new { customer = "شرکت پیدای شعبهٔ الف", branch = "A", reviewer = User(meId) }));
        var s = new Setup(admin, await app.Login("pn_me"), meId,
            UserContext.For(new SessionUser(meId, "pn_me", "کارشناس", null, false, true, false, "t")), x, y, hidden, shown);
        Setups[app] = s;
        return s;
    }

    private static object User(Guid id) => new { type = "user", id, name = "?" };
    private static string Id(JsonNode r) => r["id"]!.GetValue<string>();
    private static List<string> Ids(JsonNode list) => list["items"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ToList();

    private static List<string> Found(JsonNode result) =>
        result["groups"]!.AsArray().Single(g => g!["kind"]!.GetValue<string>() == "records")!["items"]!.AsArray()
            .Select(i => i!["id"]!.GetValue<string>()).ToList();

    /// <summary>The numbers RecordSecurity keeps for the whole process — what other requests move while one runs.</summary>
    private static FieldInfo[] Counters() =>
        typeof(RecordSecurity).GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(f => !f.IsLiteral && !f.IsInitOnly && (f.FieldType == typeof(int) || f.FieldType == typeof(long))).ToArray();

    private static object Plus(object value, long by) => value is int i ? (object)unchecked((int)(i + by)) : (long)value + by;

    private static readonly Regex ParameterName = new(@"@([A-Za-z_][A-Za-z0-9_]*)", RegexOptions.CultureInvariant);

    /// <summary>The parameters an SQL text names.</summary>
    private static HashSet<string> Named(string sql) => ParameterName.Matches(sql).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);

    [DbFact]
    public async Task ThePredicatesOfAStatementAreNamedForItAloneAndNeverShareANameInIt()
    {
        var s = await Init();
        async Task<(string View, string Edit, string One, DynamicParameters Args)> Build()
        {
            using var scope = app.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var security = sp.GetRequiredService<RecordSecurity>();
            var visible = await sp.GetRequiredService<FormStore>().Visible(s.Who, null, null, null, true);
            var current = await sp.GetRequiredService<FormSchemas>().Current(visible.Select(v => v.Form), CancellationToken.None);
            Assert.Equal(2, current.Count);
            // what «کارهای من» puts into one statement, and a single form's predicate besides
            var args = new DynamicParameters();
            var view = await security.AcrossForms(s.Who, current, Perm.ViewItems, args);
            var edit = await security.AcrossForms(s.Who, current, Perm.EditItems, args);
            var y = current.Single(c => c.Form.Id == s.Y);
            var one = await security.Predicate(s.Who, y.Form, y.Schema, Perm.ViewItems, args);
            return (view, edit, one, args);
        }
        var first = await Build();
        // other requests run meanwhile, building predicates of their own
        await s.Me.GetJson("/api/me/work");
        await s.Me.GetJson("/api/search?q=" + Uri.EscapeDataString("شرکت"));
        await s.Me.GetJson($"/api/forms/{s.Y}/records");
        var again = await Build();

        // the same statement names its parameters the same way whatever ran before it: nothing the process counts
        Assert.Equal(first.View, again.View);
        Assert.Equal(first.Edit, again.Edit);
        Assert.Equal(first.One, again.One);
        Assert.Equal(first.Args.ParameterNames.Order(), again.Args.ParameterNames.Order());
        // within it, no two predicates share a name, and every name is one the statement holds
        var (view, edit, one) = (Named(first.View), Named(first.Edit), Named(first.One));
        Assert.NotEmpty(view);
        Assert.NotEmpty(edit);
        Assert.NotEmpty(one);
        Assert.Empty(view.Intersect(edit));
        Assert.Empty(view.Intersect(one));
        Assert.Empty(edit.Intersect(one));
        Assert.Subset(first.Args.ParameterNames.ToHashSet(StringComparer.Ordinal), view.Union(edit).Union(one).ToHashSet(StringComparer.Ordinal));
    }

    [DbFact]
    public async Task RecordStatementsWorkWhateverTheProcessCountedBefore()
    {
        var s = await Init();
        Assert.Equal([s.Shown], Ids(await s.Me.GetJson("/api/me/work")));
        // a service that has run for weeks: whatever RecordSecurity counts for the process is at its end
        var counters = Counters();
        var saved = counters.Select(f => f.GetValue(null)!).ToArray();
        foreach (var f in counters) f.SetValue(null, f.FieldType == typeof(int) ? int.MaxValue - 1 : (object)(long.MaxValue - 1));
        try
        {
            for (var round = 0; round < 3; round++)
            {
                var work = await s.Me.GetAsync("/api/me/work");
                Assert.True(work.IsSuccessStatusCode, $"«کارهای من»: {(int)work.StatusCode} {await work.Content.ReadAsStringAsync()}");
                Assert.Equal([s.Shown], Ids((await work.Json())!));
                var search = await s.Me.GetAsync("/api/search?q=" + Uri.EscapeDataString("شرکت پیدای"));
                Assert.True(search.IsSuccessStatusCode, $"search: {(int)search.StatusCode} {await search.Content.ReadAsStringAsync()}");
                Assert.Equal([s.Shown], Found((await search.Json())!));
                Assert.Equal(200, await s.Me.GetAsync($"/api/forms/{s.Y}/records").Status());
                Assert.Equal(200, await s.Me.GetAsync($"/api/forms/{s.Y}/records/{s.Shown}").Status());
                Assert.Equal(404, await s.Me.GetAsync($"/api/forms/{s.Y}/records/{s.Hidden}").Status());
            }
        }
        finally
        {
            for (var k = 0; k < counters.Length; k++) counters[k].SetValue(null, saved[k]);
        }
    }

    [DbFact]
    public async Task MyWorkListsOnlyReadableRecordsWhateverOtherRequestsTakeMeanwhile()
    {
        var s = await Init();
        Assert.Equal(404, await s.Me.GetAsync($"/api/forms/{s.Y}/records/{s.Hidden}").Status());
        Assert.Equal([s.Shown], Ids(await s.Me.GetJson("/api/me/work")));

        // while its count statement runs, other requests take 100000 names of whatever RecordSecurity counts for the process
        var counters = Counters();
        var before = counters.Select(f => f.GetValue(null)!).ToArray();
        var fired = 0;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a =>
            {
                var text = (a.GetTagItem("db.query.text") ?? a.GetTagItem("db.statement"))?.ToString() ?? "";
                if (!text.Contains("as all_count", StringComparison.Ordinal) || Interlocked.Exchange(ref fired, 1) != 0) return;
                for (var k = 0; k < counters.Length; k++) counters[k].SetValue(null, Plus(before[k], 100000));
            },
        };
        ActivitySource.AddActivityListener(listener);
        var raced = await s.Me.GetJson("/api/me/work");
        Assert.Equal(1, fired);
        Assert.True(Ids(raced).SequenceEqual([s.Shown]), "the page holds a record the person may not read: " + raced.ToJsonString());
        Assert.Equal(1, raced["total"]!.GetValue<long>());
    }
}
