using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Jobs;
using Raval.Modules.Documents;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

public class IngestionTests(TestApp app) : IClassFixture<TestApp>
{
    private async Task<(HttpClient Admin, Guid Ws, Guid Lib)> Setup(string key, object? settings = null)
    {
        await app.CreateUser(key + "_admin", admin: true);
        var admin = await app.Login(key + "_admin");
        var ws = await Workspace(admin, key);
        return (admin, ws, await Library(admin, ws, key + "-lib", settings));
    }

    [DbFact]
    public async Task OfficeFilesAreIndexedWithTheirStructure()
    {
        var (admin, ws, lib) = await Setup("office");
        var docx = TestFiles.Docx(
        [
            ("Heading1", "آیین‌نامهٔ تسهیلات کارکنان"),
            (null, "ماده ۱- وام مسکن کارکنان رسمی تا دو میلیارد ریال است."),
            (null, "تبصره - کارکنان قراردادی مشمول این ماده نیستند."),
        ], [["نوع", "نرخ"], ["مسکن", "۴ درصد"]]);
        var xlsx = TestFiles.Xlsx("نرخ‌ها", ["شعبه", "نرخ"], [["تهران", 18], ["تبریز", 17]]);
        var d1 = (await Upload(admin, lib, "آیین‌نامه.docx", docx))["documentId"].G();
        var d2 = (await Upload(admin, lib, "نرخ‌ها.xlsx", xlsx))["documentId"].G();
        await WaitJobs(app);

        var c1 = await admin.GetJson($"/api/documents/{d1}/content");
        Assert.Equal("indexed", c1["indexStatus"].S());
        var chunks = c1["chunks"]!.AsArray();
        Assert.Contains(chunks, c => c!["heading"]?.GetValue<string>() == "آیین‌نامهٔ تسهیلات کارکنان › ماده ۱" && c["content"].S().Contains("تبصره"));
        Assert.Contains(chunks, c => c!["content"].S().Contains("مسکن | ۴ درصد"));
        Assert.Equal("content", (await admin.GetJson($"/api/documents/{d1}"))["preview"].S());

        var c2 = await admin.GetJson($"/api/documents/{d2}/content");
        Assert.Contains(c2["chunks"]!.AsArray(), c => c!["content"].S().Contains("شعبه: تبریز | نرخ: 17"));

        var r = await Search(admin, "وام مسکن کارکنان قراردادی", $"&workspaceId={ws}");
        Assert.Equal(d1, r["results"]![0]!["documentId"].G());
    }

    [DbFact]
    public async Task AChangedEmbeddingModelIsReEmbeddedAndItsOldIndexDropped()
    {
        var (admin, ws, lib) = await Setup("remb", new { aiEnabled = true }); // only a library whose AI is on is embedded
        var doc = await UploadId(admin, lib, "متن.txt", "متن آزمایشی برای بردارسازی دوباره با مدل تازه.");
        // a library whose AI is off, with vectors of the old model (made while it was on)
        var off = await UploadId(admin, await Library(admin, ws, "remb-off-lib"), "خاموش.txt", "متن کتابخانه‌ای که هوش مصنوعی آن خاموش است.");
        await WaitJobs(app);
        var vectors = app.Services.GetRequiredService<VectorIndexes>();
        Guid versionId, offVersionId;
        await using (var c = await app.Database.Db.OpenAsync())
        {
            // as if an older three-dimensional model had embedded the chunks
            await c.ExecuteAsync("update docs.chunks set embedding = '[1,0,0]'::vector, embed_model = 'old-model' where document_id = any(@ids)", new { ids = new[] { doc, off } });
            versionId = await c.ExecuteScalarAsync<Guid>("select current_version_id from docs.documents where id = @doc", new { doc });
            offVersionId = await c.ExecuteScalarAsync<Guid>("select current_version_id from docs.documents where id = @off", new { off });
        }
        await vectors.Ensure("old-model", 3);
        var oldIndex = VectorIndexes.Name("old-model", 3);

        await using var scope = app.Services.CreateAsyncScope();
        var sweep = scope.ServiceProvider.GetRequiredService<EmbedSweepJob>();
        var r = await sweep.Sweep();
        Assert.Equal(1, r["stale"]!.GetValue<int>());
        await using (var c = await app.Database.Db.OpenAsync())
        {
            Assert.True(await c.ExecuteScalarAsync<bool>("""
                select exists(select 1 from core.jobs where kind = 'docs.embed' and priority = -10 and payload->>'versionId' = @v and (payload->>'bulk')::boolean)
                """, new { v = versionId.ToString() }));
            // the library whose AI is off is not embedded again; its vectors of the old model, never to be used, are dropped
            Assert.False(await c.ExecuteScalarAsync<bool>("select exists(select 1 from core.jobs where kind = 'docs.embed' and payload->>'versionId' = @v)",
                new { v = offVersionId.ToString() }));
            Assert.Equal(0, await c.ExecuteScalarAsync<long>("select count(*) from docs.chunks where document_id = @off and (embedding is not null or embed_model is not null)", new { off }));
        }

        // bulk work waits for off-peak hours; run the queued step here
        var handler = scope.ServiceProvider.GetRequiredService<EmbedJob>();
        var outcome = await handler.Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = EmbedJob.KindName, Lane = Lanes.Ingest, Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
            Payload = new JsonObject { ["versionId"] = versionId.ToString(), ["bulk"] = true },
        }, CancellationToken.None);
        Assert.NotEqual(JobOutcomeKind.Fail, outcome.Kind);

        await sweep.Sweep();
        await using (var c = await app.Database.Db.OpenAsync())
        {
            Assert.Equal(0, await c.ExecuteScalarAsync<long>("select count(*) from docs.chunks where document_id = @doc and embed_model <> 'fake-embed'", new { doc }));
            Assert.Equal(64, await c.ExecuteScalarAsync<int>("select vector_dims(embedding) from docs.chunks where document_id = @doc limit 1", new { doc }));
            Assert.False(await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_indexes where indexname = @oldIndex)", new { oldIndex }));
            Assert.False(await c.ExecuteScalarAsync<bool>("select exists(select 1 from docs.vector_indexes where model = 'old-model')"));
            await c.ExecuteAsync("update core.jobs set status = 'cancelled' where kind = 'docs.embed' and status = 'queued' and priority < 0");
        }
    }

    [DbFact]
    public async Task AVersionWhoseLastAttemptTheTimeLimitCutIsMarkedFailed()
    {
        var (admin, _, lib) = await Setup("cut", new { });
        var doc = await UploadId(admin, lib, "یادداشت.txt", "متن یکتای آزمون مهلت اجرا " + Guid.NewGuid());
        await WaitJobs(app);
        var db = app.Database.Db;
        var version = await db.Scalar<Guid>("select current_version_id from docs.documents where id = @doc", new { doc });
        async Task<string> Cut(int attempt, bool outOfTime)
        {
            await db.Exec("update docs.document_versions set index_status = 'indexing' where id = @version; update docs.documents set index_status = 'indexing' where id = @doc", new { version, doc });
            using var scope = app.Services.CreateScope();
            using var over = new CancellationTokenSource();
            over.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scope.ServiceProvider.GetRequiredService<IngestJob>().Handle(new JobContext
            {
                Id = Guid.NewGuid(), Kind = IngestJob.KindName, Lane = Lanes.Ingest, Attempt = attempt, MaxAttempts = 3, Services = scope.ServiceProvider,
                Payload = new JsonObject { ["versionId"] = version }, TimeUp = () => outOfTime,
            }, over.Token));
            return (await admin.GetJson($"/api/documents/{doc}"))["indexStatus"]!.GetValue<string>();
        }
        // another attempt follows, and after the server's stop the same one again
        Assert.Equal("indexing", await Cut(2, outOfTime: true));
        Assert.Equal("indexing", await Cut(3, outOfTime: false));
        Assert.Equal("failed", await Cut(3, outOfTime: true));
    }

    [DbFact]
    public async Task AVersionWhoseFileIsGoneFailsAtOnceAndNoSummaryWaitsForIt()
    {
        var (admin, _, lib) = await Setup("gone", new { aiEnabled = true });
        var doc = await UploadId(admin, lib, "یادداشت.txt", "متن یکتای آزمون فایل گم‌شده " + Guid.NewGuid());
        await WaitJobs(app);
        Guid version;
        await using (var c = await app.Database.Db.OpenAsync())
        {
            version = await c.ExecuteScalarAsync<Guid>("select current_version_id from docs.documents where id = @doc", new { doc });
            // the stored file's folder is missing (a restore without the blobs folder): DirectoryNotFoundException
            await c.ExecuteAsync("update core.blobs set storage_path = 'zz/zz/missing' where id = (select blob_id from docs.document_versions where id = @version)", new { version });
        }
        await admin.PostJson($"/api/documents/{doc}/reindex", new { });
        await WaitJobs(app); // a retried ingest job fails WaitJobs
        Assert.Equal("failed", (await admin.GetJson($"/api/documents/{doc}"))["indexStatus"]!.GetValue<string>());

        // a version left «indexing» by a job that died does not keep a summary job polling every 30 seconds for ever
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("update docs.document_versions set index_status = 'indexing' where id = @version", new { version });
            await admin.PostJson($"/api/documents/{doc}/summarize", new { });
            string? status = null;
            for (var i = 0; i < 150 && status != "done"; i++)
            {
                await Task.Delay(100);
                status = await c.ExecuteScalarAsync<string?>("""
                    select status from core.jobs where kind = 'docs.summarize' and payload->>'documentId' = @doc order by created_at desc limit 1
                    """, new { doc = doc.ToString() });
            }
            Assert.Equal("done", status);
        }
    }
}
