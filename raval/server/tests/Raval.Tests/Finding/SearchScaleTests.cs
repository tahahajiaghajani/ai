using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Modules.Forms.Services;
using Raval.Modules.Search;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Finding;

/// <summary>
/// The header search over many forms (docs/spec/WORK.md §E): the statements it sends do not grow with the number of forms
/// — right after a permission change neither — each form's row-level security is in its one WHERE clause, the answer
/// comes within its time bound, and a group that outruns its budget is cut short while the others still come. Its own
/// fixture: hundreds of forms would slow every other search test.
/// </summary>
public class SearchScaleTests(TestApp app) : IClassFixture<TestApp>
{
    private const int PerForm = 24, Base = 40, Grown = 400;

    // forms g = 1…: every fifth has permissions of its own — of those, g % 10 = 0 the reader reads for branch B only
    // (row filter), g % 10 = 5 not at all; the others inherit the workspace, which the reader reads. In every third form,
    // record 1 has unique permissions that hold no one and record 2 unique permissions that hold the reader.
    // Record n is of branch A when n is odd, B when even.
    private static bool Readable(int g, int n) =>
        g % 10 != 5 && (g % 3 == 0 && n <= 2 ? n == 2 : g % 10 != 0 || n % 2 == 0);

    private sealed record Setup(Guid Admin, Guid Reader, Guid Workspace, Guid WorkspaceSec, Guid WorkspaceAcl, UserContext Who);

    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        var adminId = await app.CreateUser("ss_admin", admin: true, displayName: "مدیر سامانه");
        var readerId = await app.CreateUser("ss_reader", displayName: "خوانندهٔ فهرست‌ها");
        var admin = await app.Login("ss_admin");
        var ws = await FormsKit.Workspace(admin, "scale");
        var wsSec = Guid.Parse((await admin.GetJson($"/api/workspaces/{ws}"))["securableId"]!.GetValue<string>());
        await FormsKit.Grant(admin, wsSec, readerId, BuiltinLevels.ReadLevel.Id);
        var wsAcl = await app.Database.Db.Scalar<Guid>("select acl_id from iam.securables where id = @wsSec", new { wsSec });
        var s = new Setup(adminId, readerId, ws, wsSec, wsAcl,
            UserContext.For(new SessionUser(readerId, "ss_reader", "خوانندهٔ فهرست‌ها", null, false, true, false, "t")));
        await Forms(s, 1, Base);
        Setups[app] = s;
        return s;
    }

    private static readonly JsonObject Schema = JsonNode.Parse("""
        {"components":[
          {"type":"text","key":"customer","label":"مشتری"},
          {"type":"select","key":"branch","label":"شعبه","options":[{"value":"A","label":"الف"},{"value":"B","label":"ب"}]}
        ],"settings":{"numbering":{"prefix":"SC-","digits":4},"titleTemplate":"{{customer}}"}}
        """)!.AsObject();

    /// <summary>Forms <paramref name="from"/>…<paramref name="to"/> with <see cref="PerForm"/> records each, written at once.</summary>
    private async Task Forms(Setup s, int from, int to)
    {
        await app.Database.Db.Exec("""
            insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, owner_id, title)
            select md5('ss-sec-' || g)::uuid, 'form', @wsSec, case when g % 5 = 0 then md5('ss-sec-' || g)::uuid else @wsAcl end,
                   g % 5 <> 0, @ws, @admin, 'scale_' || g
            from generate_series(@from, @to) g;
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, row_filter)
            select gen_random_uuid(), md5('ss-sec-' || g)::uuid, 'user', @reader, @read, '{"field":"branch","op":"eq","value":"B"}'::jsonb
            from generate_series(@from, @to) g where g % 10 = 0;
            insert into forms.forms (id, workspace_id, securable_id, key, title, kind, status, current_version, draft_schema, settings, created_by)
            select md5('ss-form-' || g)::uuid, @ws, md5('ss-sec-' || g)::uuid, 'scale_' || g, 'فهرست مقیاس ' || g, 'list', 'published', 1,
                   @schema, @settings, @admin
            from generate_series(@from, @to) g;
            insert into forms.form_versions (form_id, version, schema, published_by)
            select md5('ss-form-' || g)::uuid, 1, @schema, @admin from generate_series(@from, @to) g;
            insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, owner_id, title)
            select md5('ss-rec-' || g || '-' || n)::uuid, 'record', md5('ss-sec-' || g)::uuid, md5('ss-rec-' || g || '-' || n)::uuid, false, @ws, @admin, 'SC-' || n
            from generate_series(@from, @to) g, generate_series(1, 2) n where g % 3 = 0;
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
            select gen_random_uuid(), md5('ss-rec-' || g || '-2')::uuid, 'user', @reader, @read from generate_series(@from, @to) g where g % 3 = 0;
            insert into forms.records (id, form_id, form_version, number, title, data, status, securable_id, owner_id, created_by, updated_by, search)
            select md5('ss-r-' || g || '-' || n)::uuid, md5('ss-form-' || g)::uuid, 1, 'SC-1405-' || lpad(n::text, 4, '0'), 'مشتری ' || n || ' فهرست ' || g,
                   jsonb_build_object('customer', 'مشتری ' || n || ' فهرست ' || g, 'branch', case when n % 2 = 0 then 'B' else 'A' end), 'submitted',
                   case when g % 3 = 0 and n <= 2 then md5('ss-rec-' || g || '-' || n)::uuid end, @admin, @admin, @admin,
                   core.fa_tsv('SC-1405-' || lpad(n::text, 4, '0') || ' مشتری ' || n || ' فهرست ' || g || ' کالای همگانی')
            from generate_series(@from, @to) g, generate_series(1, @per) n;
            """, new
        {
            from, to, ws = s.Workspace, wsSec = s.WorkspaceSec, wsAcl = s.WorkspaceAcl, admin = s.Admin, reader = s.Reader,
            read = BuiltinLevels.ReadLevel.Id, schema = new Jsonb(Schema), settings = new Jsonb(Schema["settings"]), per = PerForm,
        });
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
    }

    // ------------------------------------------------------------------ counting statements

    private static readonly AsyncLocal<bool> Counting = new();

    private sealed record Run(int Statements, TimeSpan Took, JsonObject Result, List<string> Sql);

    /// <summary>One search as the reader, counting the statements it sends (Npgsql's activities of this flow only).</summary>
    private async Task<Run> Search(Setup s, string q, SearchLimits? limits = null)
    {
        var sql = new List<string>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => Counting.Value ? ActivitySamplingResult.AllData : ActivitySamplingResult.None,
            ActivityStopped = a =>
            {
                var text = a.GetTagItem("db.query.text") ?? a.GetTagItem("db.statement");
                if (text is not null) lock (sql) sql.Add(text.ToString()!);
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var scope = app.Services.CreateScope();
        var search = ActivatorUtilities.CreateInstance<SearchService>(scope.ServiceProvider, limits ?? SearchLimits.Default);
        Counting.Value = true;
        try
        {
            var clock = Stopwatch.StartNew();
            var result = await search.Search(s.Who, q, SearchService.MaxLimit, CancellationToken.None);
            var took = clock.Elapsed;
            // as a client reads it
            return new Run(sql.Count, took, JsonNode.Parse(result.ToJsonString())!.AsObject(), sql);
        }
        finally { Counting.Value = false; }
    }

    /// <summary>Right after a permission change (nothing cached), then again.</summary>
    private async Task<(Run Cold, Run Warm)> ColdAndWarm(Setup s, string q)
    {
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        return (await Search(s, q), await Search(s, q));
    }

    private static JsonNode Group(JsonObject result, string kind) => result["groups"]!.AsArray().Single(g => g!["kind"]!.GetValue<string>() == kind)!;

    /// <summary>The form numbers (g) and record numbers (n) of the records found.</summary>
    private async Task<List<(int G, int N)>> Found(JsonObject result)
    {
        var keys = (await app.Database.Db.Query<(Guid Id, string Key)>("select id, key from forms.forms where key like 'scale\\_%'"))
            .ToDictionary(x => x.Id.ToString(), x => int.Parse(x.Key["scale_".Length..]));
        return Group(result, "records")["items"]!.AsArray()
            .Select(i => (keys[i!["formId"]!.GetValue<string>()], int.Parse(i["number"]!.GetValue<string>()["SC-1405-".Length..]))).ToList();
    }

    private static string Explain(Run small, Run large) =>
        $"statements with {Base} forms:\n  {string.Join("\n  ", small.Sql)}\nwith {Grown} forms:\n  {string.Join("\n  ", large.Sql)}";

    /// <summary>Statements apart from reading form versions not read before (once for good: versions never change).</summary>
    private static int Statements(Run r) => r.Sql.Count(s => !s.Contains("forms.form_versions", StringComparison.Ordinal));

    [DbFact]
    public async Task StatementsDoNotGrowWithTheFormsAndTheAnswerIsBounded()
    {
        var s = await Init();
        var (smallCold, smallWarm) = await ColdAndWarm(s, "SC-1405-0001");
        Assert.True(smallCold.Statements > 0, "Npgsql reports no statements");
        await Forms(s, Base + 1, Grown);
        var (largeCold, largeWarm) = await ColdAndWarm(s, "SC-1405-0001");

        // as many statements over 400 forms as over 40, right after a permission change and once cached; the versions of
        // the 360 new forms read in one statement
        Assert.True(Statements(smallCold) == Statements(largeCold), Explain(smallCold, largeCold));
        Assert.True(smallWarm.Statements == largeWarm.Statements, Explain(smallWarm, largeWarm));
        Assert.Equal(1, largeCold.Statements - Statements(largeCold));
        Assert.True(largeWarm.Statements < Statements(largeCold));

        // within the bound, every group answered
        foreach (var run in new[] { largeCold, largeWarm })
        {
            Assert.True(run.Took < SearchLimits.Default.GroupBudget, $"the search took {run.Took.TotalMilliseconds:0} ms");
            Assert.All(run.Result["groups"]!.AsArray(), g => Assert.False(g!["timedOut"]!.GetValue<bool>()));
        }

        // the number names a record in each of the 400 forms: capped, and none the reader may not read
        var records = Group(largeWarm.Result, "records");
        Assert.Equal(SearchService.MaxLimit, records["items"]!.AsArray().Count);
        Assert.True(records["more"]!.GetValue<bool>());
        Assert.All(await Found(largeWarm.Result), x => Assert.True(Readable(x.G, x.N), $"record {x.N} of form {x.G} is not the reader's"));
        // a number of branch B: the forms read for branch B only count too, the forms not read at all never
        Assert.All(await Found((await Search(s, "SC-1405-0002")).Result), x => Assert.True(Readable(x.G, x.N), $"record {x.N} of form {x.G} is not the reader's"));
        // words found in every record: the same
        var words = await Search(s, "کالای همگانی");
        Assert.Equal(SearchService.MaxLimit, Group(words.Result, "records")["items"]!.AsArray().Count);
        Assert.All(await Found(words.Result), x => Assert.True(Readable(x.G, x.N), $"record {x.N} of form {x.G} is not the reader's"));
        Assert.Equal(largeWarm.Statements, words.Statements);
    }

    [DbFact]
    public async Task TheOneWhereClauseAdmitsExactlyTheRecordsThePersonReads()
    {
        var s = await Init();
        // every record of every form, through the predicate the search puts in its WHERE clause
        using var scope = app.Services.CreateScope();
        var visible = await scope.ServiceProvider.GetRequiredService<FormStore>().Visible(s.Who, null, null, null, false);
        var current = await scope.ServiceProvider.GetRequiredService<FormSchemas>().Current(visible.Select(v => v.Form), CancellationToken.None);
        var args = new DynamicParameters();
        var readable = await scope.ServiceProvider.GetRequiredService<RecordSecurity>().AcrossForms(s.Who, current, Perm.ViewItems, args);
        var admitted = (await app.Database.Db.Query<(string Key, string Number)>($"""
            select f.key, r.number from forms.records r {RecordSecurity.Join} join forms.forms f on f.id = r.form_id
            where r.deleted_at is null and f.key like 'scale\_%' and {readable}
            """, args)).Select(x => (G: int.Parse(x.Key["scale_".Length..]), N: int.Parse(x.Number["SC-1405-".Length..]))).ToHashSet();
        var forms = await app.Database.Db.Scalar<int>("select count(*)::int from forms.forms where key like 'scale\\_%'");
        var expected = (from g in Enumerable.Range(1, forms) from n in Enumerable.Range(1, PerForm) where Readable(g, n) select (G: g, N: n)).ToHashSet();
        Assert.True(expected.SetEquals(admitted),
            $"admitted but not readable: {string.Join(", ", admitted.Except(expected).Take(10))}; readable but not admitted: {string.Join(", ", expected.Except(admitted).Take(10))}");
    }

    [DbFact]
    public async Task AGroupThatOutrunsItsBudgetIsCutShortAndTheOthersStillCome()
    {
        var s = await Init();
        var budget = TimeSpan.FromMilliseconds(300);
        // someone's long change holds the records: the records group waits for them — until its budget ends, when its
        // statement is cancelled in the database
        await using (var c = await app.Database.Db.OpenAsync())
        await using (var tx = await c.BeginTransactionAsync())
        {
            await c.ExecuteAsync("lock table forms.records in access exclusive mode", transaction: tx);
            var cut = await Search(s, "فهرست", new SearchLimits(SearchLimits.Default.Budget, budget));
            Assert.True(cut.Took >= budget && cut.Took < SearchLimits.Default.GroupBudget, $"the search took {cut.Took.TotalMilliseconds:0} ms");
            var records = Group(cut.Result, "records");
            Assert.True(records["timedOut"]!.GetValue<bool>());
            Assert.Empty(records["items"]!.AsArray());
            // the other groups still come: the forms the reader may browse, and the cases and documents (none here)
            foreach (var kind in new[] { "cases", "documents", "forms", "workspaces" })
                Assert.False(Group(cut.Result, kind)["timedOut"]!.GetValue<bool>(), kind);
            var forms = Group(cut.Result, "forms")["items"]!.AsArray();
            Assert.NotEmpty(forms);
            Assert.DoesNotContain(forms, f => int.Parse(f!["key"]!.GetValue<string>()["scale_".Length..]) % 10 == 5);
            await tx.RollbackAsync();
        }
        // the whole budget spent: no timed group runs
        var spent = await Search(s, "فهرست", new SearchLimits(TimeSpan.Zero, SearchLimits.Default.GroupBudget));
        foreach (var kind in new[] { "records", "cases", "documents" })
            Assert.True(Group(spent.Result, kind)["timedOut"]!.GetValue<bool>(), kind);
        // and with time, the records come again
        Assert.NotEmpty(Group((await Search(s, "فهرست")).Result, "records")["items"]!.AsArray());
    }
}
