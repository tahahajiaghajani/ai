using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Core;

/// <summary>
/// When the search normalisation changes (migration 0040: hamza carriers), what was stored or indexed with the earlier
/// one is rebuilt in the background by core.search_rebuild, which that migration queues on a database holding data (not
/// on a new one): the expression indexes on the normalisation (REINDEX CONCURRENTLY), the chunks' and documents'
/// search vectors and the search text of form records — only the values holding a changed character are rewritten.
/// </summary>
public class SearchRebuildTests(TestApp app) : IClassFixture<TestApp>
{
    private async Task<T> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    }

    private Task<long> OidOf(string index) => Scalar<long>("select to_regclass(@index)::oid::bigint", new { index });

    [DbFact]
    public async Task ValuesStoredWithTheEarlierNormalisationAreRebuilt()
    {
        // a new database: the migration found nothing to rebuild
        Assert.Equal(0, await Scalar<long>("select count(*) from core.jobs where kind = @k", new { k = SearchRebuildJob.KindName }));

        await app.CreateUser("srb_admin", admin: true);
        var admin = await app.Login("srb_admin");
        var ws = await Workspace(admin, "srb");
        var lib = await Library(admin, ws, "board");
        var doc = await UploadId(admin, lib, "اختیارات رئیس.txt", "ماده ۱- رئیس هیئت مدیره مسئول برگزاری جلسات است.");
        var plain = await UploadId(admin, lib, "ساعت کاری.txt", "ساعت کاری شعب از هفت و سی دقیقه تا چهارده است.");
        await WaitJobs(app);
        var form = await FormsKit.Form(admin, ws, "notes", """
            {"components":[{"type":"text","key":"subject","label":"موضوع"},{"type":"text","key":"note","label":"یادداشت"}]}
            """);
        var record = Guid.Parse((await FormsKit.Create(admin, form, new { subject = "جلسه", note = "با حضور رئیس شعبه" }))["id"]!.GetValue<string>());

        // the values as the earlier normalisation stored them: «ئ» kept
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("update docs.chunks set tsv = to_tsvector('simple', coalesce(heading, '') || ' ' || content) where document_id = @doc", new { doc });
            await c.ExecuteAsync("update docs.documents set search = to_tsvector('simple', name), search_base = to_tsvector('simple', name) where id = @doc", new { doc });
            await c.ExecuteAsync("update forms.records set search = to_tsvector('simple', data::text) where id = @record", new { record });
        }
        const string chunksFound = "select count(*) from docs.chunks where document_id = @doc and tsv @@ core.fa_tsquery('رییس')";
        const string documentFound = "select search_base @@ core.fa_tsquery('رییس') from docs.documents where id = @doc";
        const string recordFound = "select search @@ core.fa_tsquery('رییس') from forms.records where id = @record";
        Assert.Equal(0, await Scalar<long>(chunksFound, new { doc }));
        Assert.False(await Scalar<bool>(documentFound, new { doc }));
        Assert.False(await Scalar<bool>(recordFound, new { record }));
        var users = await OidOf("iam.users_search_idx");
        var trigram = await OidOf("docs.chunks_trgm_norm_idx");
        var untouched = await Scalar<string>("select string_agg(xmin::text, ',' order by id) from docs.chunks where document_id = @plain", new { plain });

        await app.Services.GetRequiredService<JobQueue>().Enqueue(Lanes.System, SearchRebuildJob.KindName, new { });
        await FormsKit.WaitJobs(app, SearchRebuildJob.KindName, TimeSpan.FromSeconds(120));
        await FormsKit.WaitJobs(app, "forms.retitle", TimeSpan.FromSeconds(60));

        Assert.Equal("done", await Scalar<string>("select status from core.jobs where kind = @k order by created_at desc limit 1", new { k = SearchRebuildJob.KindName }));
        Assert.True(await Scalar<long>(chunksFound, new { doc }) > 0);
        Assert.True(await Scalar<bool>(documentFound, new { doc }));
        Assert.True(await Scalar<bool>(recordFound, new { record }));
        // the indexes on the normalisation were built again; the chunks without a changed character were not rewritten
        Assert.NotEqual(users, await OidOf("iam.users_search_idx"));
        Assert.NotEqual(trigram, await OidOf("docs.chunks_trgm_norm_idx"));
        Assert.Equal(untouched, await Scalar<string>("select string_agg(xmin::text, ',' order by id) from docs.chunks where document_id = @plain", new { plain }));
        Assert.Equal(0, await Scalar<long>("select count(*) from pg_index where not indisvalid"));

        // the migration queues the rebuild on a database that holds data
        var migration = Migrator.Embedded().Single(m => m.Name.StartsWith("0040_", StringComparison.Ordinal));
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync(migration.Sql);
        Assert.Equal(1, await Scalar<long>("select count(*) from core.jobs where kind = @k and status in ('queued', 'running', 'done') and created_at > now() - interval '1 minute' and dedupe_key = @k",
            new { k = SearchRebuildJob.KindName }));
        await FormsKit.WaitJobs(app, SearchRebuildJob.KindName, TimeSpan.FromSeconds(120));
    }
}

/// <summary>
/// The label of a chosen option is searched (select, checkboxes, a grid's select column) and comes from the form's schema,
/// not from the record: core.search_rebuild rebuilds a record whose only changed character is in such a label too, so it
/// is found after the upgrade as before it (a database of its own: the test changes core.fa_normalize for a while).
/// </summary>
public class OptionLabelSearchRebuildTests(TestApp app) : IClassFixture<TestApp>
{
    private async Task<T> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    }

    // core.fa_normalize as 0001_core.sql defined it: the search normalisation of every installation before 0040
    private const string EarlierNormalize = """
        create or replace function core.fa_normalize(t text) returns text
        language sql immutable parallel safe as $$
          select lower(
            regexp_replace(
              translate(coalesce(t, ''),
                'يكىۀةأإآ٠١٢٣٤٥٦٧٨٩۰۱۲۳۴۵۶۷۸۹' || chr(8204) || chr(1600),
                'یکیههااا01234567890123456789' || ' '),
              '[ً-ْٰ]', '', 'g'))
        $$;
        """;

    /// <summary>Records whose only changed character is in the label of an option they chose are rebuilt; a record of the
    /// same form whose search text holds no changed character is not rewritten.</summary>
    [DbFact]
    public async Task ARecordFoundByTheLabelOfItsOptionIsRebuilt()
    {
        await app.CreateUser("srb2_admin", admin: true);
        var admin = await app.Login("srb2_admin");
        var ws = await Workspace(admin, "srb2");
        var form = await FormsKit.Form(admin, ws, "staff", """
            {"components":[{"type":"text","key":"subject","label":"موضوع"},
              {"type":"select","key":"role","label":"سمت","options":[{"value":"head","label":"رئیس اداره"},{"value":"clerk","label":"کارمند"}]},
              {"type":"checkboxes","key":"bodies","label":"مراجع","options":[{"value":"board","label":"هیئت مدیره"},{"value":"staff","label":"ستاد"}]},
              {"type":"grid","key":"items","label":"اقلام","components":[
                {"type":"select","key":"kind","label":"نوع","options":[{"value":"given","label":"ارائه شده"},{"value":"plain","label":"عادی"}]}]}]}
            """);
        static long Total(System.Text.Json.Nodes.JsonNode n) => n["total"]!.GetValue<long>();
        Guid Id(System.Text.Json.Nodes.JsonNode n) => Guid.Parse(n["id"]!.GetValue<string>());

        // records saved under the earlier normalisation (their search vectors keep «ئ»)
        var current = await Scalar<string>("select pg_get_functiondef('core.fa_normalize(text)'::regprocedure)");
        Guid control;
        await using (var c = await app.Database.Db.OpenAsync()) await c.ExecuteAsync(EarlierNormalize);
        try
        {
            await FormsKit.Create(admin, form, new { subject = "جلسه", role = "head" });
            await FormsKit.Create(admin, form, new { subject = "مصوبه", bodies = new[] { "board" } });
            await FormsKit.Create(admin, form, new { subject = "گزارش", items = new[] { new { kind = "given" } } });
            control = Id(await FormsKit.Create(admin, form, new { subject = "یادداشت", role = "clerk", bodies = new[] { "staff" } }));
        }
        finally
        {
            await using var c = await app.Database.Db.OpenAsync();
            await c.ExecuteAsync(current);
        }
        // after the upgrade, before the rebuild: a search spelled as the label finds nothing
        Assert.Equal(0, Total(await FormsKit.List(admin, form, new { q = "رئیس" })));
        var untouched = await Scalar<string>("select xmin::text from forms.records where id = @control", new { control });

        await app.Services.GetRequiredService<JobQueue>().Enqueue(Lanes.System, SearchRebuildJob.KindName, new { });
        await FormsKit.WaitJobs(app, SearchRebuildJob.KindName, TimeSpan.FromSeconds(120));
        await FormsKit.WaitJobs(app, "forms.retitle", TimeSpan.FromSeconds(60));

        foreach (var (q, subject) in new[] { ("رئیس", "جلسه"), ("رییس", "جلسه"), ("هیئت", "مصوبه"), ("هییت", "مصوبه"), ("ارائه", "گزارش"), ("ارایه", "گزارش") })
        {
            var found = await FormsKit.List(admin, form, new { q });
            Assert.True(Total(found) == 1, $"«{q}»: {found.ToJsonString()}");
            Assert.Equal(subject, found["items"]![0]!["data"]!["subject"]!.GetValue<string>());
        }
        Assert.Equal(untouched, await Scalar<string>("select xmin::text from forms.records where id = @control", new { control }));
    }
}
