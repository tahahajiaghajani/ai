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
        var auto = await Library(admin, ws, "sum-auto", new { autoSummary = true });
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
}
