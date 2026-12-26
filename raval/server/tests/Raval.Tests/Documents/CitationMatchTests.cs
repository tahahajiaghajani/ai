using System.Text.Json.Nodes;
using Raval.Modules.Documents;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>Answers of models that write no «[n]» markers still point to the passages that literally hold them.</summary>
public class CitationMatchTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly string[] Passages =
    [
        "ماده ۵- سقف تسهیلات قرض‌الحسنهٔ ازدواج برای هر یک از زوجین سیصد میلیون ریال است.",
        "ماده ۱- صدور ضمانت‌نامهٔ بانکی منوط به ارائهٔ وثیقهٔ ملکی یا سپردهٔ نقدی است.",
    ];

    [Fact]
    public void SentencesAreMatchedToThePassagesThatHoldThem()
    {
        Assert.Equal([1], QueryText.MatchSources("سقف تسهیلات ازدواج سیصد میلیون ریال است.", Passages));
        Assert.Equal([2, 1], QueryText.MatchSources("ضمانت‌نامه به وثیقهٔ ملکی نیاز دارد. وام ازدواج سیصد میلیون ریال است.", Passages));
        Assert.Equal([1], QueryText.MatchSources("سقف تسهیلات ازدواج ۳۰۰ میلیون نیست؛ سیصد میلیون ریال است", Passages));
        Assert.Empty(QueryText.MatchSources("هوا امروز آفتابی و گرم است و باد نمی‌آید.", Passages));
        Assert.Empty(QueryText.MatchSources("بله، درست است.", Passages)); // too short to attribute
        Assert.Empty(QueryText.MatchSources("سقف تسهیلات ازدواج", []));
    }

    [DbFact]
    public async Task AnAnswerWithoutMarkersGetsMatchedSources()
    {
        await app.CreateUser("cm_admin", admin: true);
        var admin = await app.Login("cm_admin");
        var ws = await Workspace(admin, "cm");
        var lib = await Library(admin, ws, "cm-docs", new { aiEnabled = true });
        var loan = await UploadId(admin, lib, "وام ازدواج.txt", Passages[0]);
        await UploadId(admin, lib, "ضمانت‌نامه.txt", Passages[1]);
        await WaitJobs(app);

        app.Ai.Responder = req => req.JsonSchema is not null ? "{}" : "سقف تسهیلات ازدواج برای هر یک از زوجین سیصد میلیون ریال است.";
        try
        {
            var final = Final(await Sse(admin, "/api/rag/ask", new { question = "سقف وام ازدواج چقدر است؟", workspaceId = ws }));
            Assert.Equal("ai", final["mode"].S());
            var cite = Assert.Single(final["citations"]!.AsArray())!;
            Assert.Equal(loan, cite["documentId"].G());
            Assert.True(cite["matched"]!.GetValue<bool>());
            Assert.DoesNotContain("[", final["answer"].S()); // the model's text is not rewritten

            // a marker the model did write wins: no matching then
            app.Ai.Responder = req => req.JsonSchema is not null ? "{}" : "سقف این وام سیصد میلیون ریال است [1].";
            final = Final(await Sse(admin, "/api/rag/ask", new { question = "سقف وام ازدواج چقدر است؟", workspaceId = ws }));
            var own = Assert.Single(final["citations"]!.AsArray())!;
            Assert.Null(own["matched"]);
        }
        finally { app.Ai.Responder = null; }
    }
}
