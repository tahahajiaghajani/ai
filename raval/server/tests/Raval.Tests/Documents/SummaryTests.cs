using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>Libraries with «خلاصهٔ خودکار» get a summary of each new document from the chat model (docs.summarize).</summary>
public class SummaryTests(TestApp app) : IClassFixture<TestApp>
{
    [DbFact]
    public async Task NewDocumentsOfAnAutoSummaryLibraryAreSummarised()
    {
        await app.CreateUser("sum_admin", admin: true);
        var admin = await app.Login("sum_admin");
        var ws = await Workspace(admin, "sum");
        var auto = await Library(admin, ws, "sum-auto", new { aiEnabled = true, autoSummary = true });
        var plain = await Library(admin, ws, "sum-plain");
        app.Ai.Responder = req => req.JsonSchema is not null ? "{}" :
            req.Messages[0].Content.Contains("خلاصه‌نویس") ? "</think>\n\nاین آیین‌نامه سقف وام مسکن کارکنان را دو میلیارد ریال تعیین می‌کند." : "پاسخ";
        try
        {
            const string text = "مادهٔ ۱ - سقف وام مسکن کارکنان دو میلیارد ریال است و بازپرداخت آن شصت ماه است.";
            var summarised = await UploadId(admin, auto, "وام مسکن.txt", text);
            var other = await UploadId(admin, plain, "وام مسکن ۲.txt", text);
            await WaitJobs(app);

            var doc = await admin.GetJson($"/api/documents/{summarised}");
            Assert.Equal("این آیین‌نامه سقف وام مسکن کارکنان را دو میلیارد ریال تعیین می‌کند.", doc["summary"].S());
            Assert.NotNull(doc["summaryAt"]);
            Assert.Null((await admin.GetJson($"/api/documents/{other}"))["summary"]);
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task ADocumentTheModelNeverSummarisesInTimeUsesUpTheJobsAttempts()
    {
        await app.CreateUser("sum_slow", admin: true);
        var admin = await app.Login("sum_slow");
        var ws = await Workspace(admin, "sumslow");
        var lib = await Library(admin, ws, "sum-slow", new { aiEnabled = true, autoSummary = true });
        // the model works on the summary until the call's deadline (a CPU model and a long document)
        app.Ai.Responder = req => req.Messages[0].Content.Contains("خلاصه‌نویس")
            ? throw new Raval.Core.Ai.AiBusyException(30, "پاسخ مدل بیش از حد طول کشید؛ کمی بعد دوباره تلاش کنید.") { ModelTimedOut = true }
            : "پاسخ";
        try
        {
            var doc = await UploadId(admin, lib, "آیین‌نامهٔ کند.txt", "مادهٔ ۱ - متن طولانی آیین‌نامه " + Guid.NewGuid());
            // a failed attempt is recorded, as for any failure (not «busy, ask again» with the count started afresh for ever)
            (int Attempts, string? Error) job = default;
            for (var i = 0; i < 300 && job.Attempts == 0; i++)
            {
                await Task.Delay(100);
                job = await app.Database.Db.One<(int, string?)>("""
                    select attempts, last_error from core.jobs where kind = 'docs.summarize' and payload->>'documentId' = @doc and status = 'queued'
                    """, new { doc = doc.ToString() });
            }
            Assert.Equal(1, job.Attempts);
            Assert.Contains("بیش از حد طول کشید", job.Error);
        }
        finally
        {
            app.Ai.Responder = null;
            await app.Database.Db.Exec("update core.jobs set status = 'cancelled' where kind = 'docs.summarize' and status = 'queued'");
        }
    }
}
