using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Ai;
using Raval.Modules.Documents;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>Libraries with «خلاصهٔ خودکار» get a summary of each new document from the chat model (docs.summarize).</summary>
public class SummaryTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>A regulation of <paramref name="chapters"/> chapters of <paramref name="articles"/> articles (≈ 900
    /// characters each), every article with its own marker «MARK{n}Z».</summary>
    private static string Regulation(int chapters, int articles)
    {
        var text = new StringBuilder("آیین‌نامهٔ اعطای تسهیلات به کارکنان\n\n");
        for (var c = 1; c <= chapters; c++)
        {
            text.Append($"فصل {c} - مقررات بخش {c}\n\n");
            for (var a = 1; a <= articles; a++)
            {
                var n = (c - 1) * articles + a;
                text.Append($"ماده {n} - MARK{n}Z ");
                for (var i = 0; i < 8; i++)
                    text.Append("شعبه‌ها موظف‌اند درخواست‌های تسهیلات کارکنان را حداکثر ظرف ده روز کاری بررسی و نتیجه را در سامانه ثبت کنند. ");
                text.Append("\n\n");
            }
        }
        return text.ToString();
    }

    /// <summary>The summary model of these tests: it "summarises" a text into the markers it holds, in order.</summary>
    private static string Markers(ChatRequest req) =>
        "خلاصه: " + string.Join(" ", Regex.Matches(req.Messages[^1].Content, @"MARK\d+Z").Select(m => m.Value).Distinct());

    private static bool IsSummary(ChatRequest req) => req.Messages[0].Content.Contains("خلاصه‌نویس");

    [DbFact]
    public async Task ALongDocumentIsSummarisedWholeWithinTheGatewaysLimits()
    {
        await app.CreateUser("sum_long", admin: true);
        var admin = await app.Login("sum_long");
        var ws = await Workspace(admin, "sumlong");
        var lib = await Library(admin, ws, "sum-long", new { aiEnabled = true });
        ChatRequest? busy = null;
        var summaries = 0;
        app.Ai.Responder = req =>
        {
            if (!IsSummary(req)) return req.JsonSchema is not null ? "{}" : "پاسخ";
            // the model busy once halfway: the job waits and goes on from where it was
            if (Interlocked.Increment(ref summaries) == 4) { busy = req; throw new AiBusyException(1); }
            return Markers(req);
        };
        var before = app.Ai.Requests.Count;
        try
        {
            var text = Regulation(5, 12); // 60 articles, ≈ 53,000 characters
            Assert.True(text.Length > 50_000);
            var doc = await UploadId(admin, lib, "آیین‌نامهٔ تسهیلات.txt", text);
            await WaitJobs(app);
            await admin.PostJson($"/api/documents/{doc}/summarize", new { });
            await WaitJobs(app);

            // every article reaches the summary of the whole: the end of the document as much as its beginning
            var summary = (await admin.GetJson($"/api/documents/{doc}"))["summary"].S();
            Assert.NotNull(summary);
            for (var n = 1; n <= 60; n++) Assert.Contains($"MARK{n}Z", summary);

            // in several calls, each within the smallest context the gateway gives by default: 3,000 tokens of prompt under
            // memory pressure (brownout), 4,096 with the answer on a laptop's slot
            var calls = app.Ai.Requests.Skip(before).Where(IsSummary).Where(c => !ReferenceEquals(c, busy)).ToList();
            Assert.NotNull(busy);
            Assert.True(calls.Count > 3, $"{calls.Count} calls");
            foreach (var call in calls)
            {
                var prompt = Raval.Modules.Ai.Providers.TokenEstimator.Estimate(call.Messages);
                Assert.True(prompt <= 3000, $"a prompt of {prompt} tokens");
                Assert.True(prompt + call.MaxTokens <= 4096 - 32, $"a prompt of {prompt} tokens and an answer of {call.MaxTokens}");
            }
            // each article was read by the model exactly once from the document's text (none skipped, none twice: after the
            // wait the job went on from the batch it was at)
            var read = calls.Where(c => !c.Messages[^1].Content.Contains("خلاصهٔ بخش‌ها"))
                .SelectMany(c => Regex.Matches(c.Messages[^1].Content, @"MARK\d+Z").Select(m => m.Value)).ToList();
            Assert.Equal(60, read.Distinct().Count());
            Assert.Equal(60, read.Count);

            // one call a run: the batches, the merge of the partial summaries that piled up, the whole
            var job = await app.Database.Db.Scalar<string>("""
                select result::text from core.jobs where kind = 'docs.summarize' and payload->>'documentId' = @doc and status = 'done'
                order by finished_at desc limit 1
                """, new { doc = doc.ToString() });
            var result = JsonNode.Parse(job!)!;
            Assert.True(result["parts"]!.GetValue<int>() > SummaryJob.Fanout, job);
            Assert.Equal(calls.Count, result["calls"]!.GetValue<int>());
            Assert.Contains(calls, c => c.Messages[0].Content.Contains("ادغام کن"));
            Assert.Contains("کل سند", calls[^1].Messages[0].Content);
            Assert.Null((await admin.GetJson($"/api/documents/{doc}"))["summarizing"]);
        }
        finally { app.Ai.Responder = null; }
    }

    [Fact]
    public void ThePlanReadsEveryChunkOnceAndCutsOnlyWhatIsTooLongForACall()
    {
        var outline = new List<(int, string?, int)>
        {
            (0, null, 300),                                // a preamble
            (1, "فصل اول › ماده ۱ تا ماده ۲", 2000),
            (2, "فصل اول › ماده ۳", 2000),
            (3, "فصل دوم › ماده ۴", 1500),                // a new chapter once the batch is half full: a new batch
            (4, "فصل دوم › ماده ۵", 15000),               // longer than a call: cut into parts, each a batch
            (5, "ماده ۶", 2000), (6, "ماده ۷", 2000),      // articles without chapters: batches by size only
            (7, "ماده ۸", 2000), (8, "ماده ۹", 2000),
        };
        SummaryBatch[] expected =
        [
            new(0, 2), new(3, 3), new(4, 4, 0, 3), new(4, 4, 1, 3), new(4, 4, 2, 3), new(5, 6), new(7, 8),
        ];
        Assert.Equal(expected, SummaryJob.Plan(outline, 6000));

        // the parts of a chunk cut for size are the chunk: nothing left out or read twice, cut at spaces
        var text = string.Concat(Enumerable.Range(1, 4000).Select(i => $"واژه{i} "));
        for (var parts = 1; parts <= 7; parts++)
        {
            var pieces = Enumerable.Range(0, parts).Select(p => SummaryJob.Slice(text, p, parts)).ToList();
            Assert.Equal(text, string.Concat(pieces));
            Assert.All(pieces.Skip(1), p => Assert.StartsWith(" ", p));
            Assert.All(pieces, p => Assert.InRange(p.Length, text.Length / parts - 200, text.Length / parts + 200));
        }
    }

    [DbFact]
    public async Task TheDocumentSaysHowFarItsSummaryHasGot()
    {
        await app.CreateUser("sum_progress", admin: true);
        var admin = await app.Login("sum_progress");
        var ws = await Workspace(admin, "sumprogress");
        var lib = await Library(admin, ws, "sum-progress", new { aiEnabled = true });
        var doc = await UploadId(admin, lib, "دستورالعمل.txt", "ماده ۱ - متن دستورالعمل");
        await WaitJobs(app);
        Assert.Null((await admin.GetJson($"/api/documents/{doc}"))["summarizing"]);
        // a long document's summary at its fourth batch of nine
        await app.Database.Db.Exec("""
            insert into core.jobs (id, lane, kind, payload, run_at, dedupe_key, progress)
            values (gen_random_uuid(), 'ai', 'docs.summarize', jsonb_build_object('documentId', @doc), now() + interval '1 hour',
                    'docs.summarize:' || @doc, '{"done": 3, "total": 9}')
            """, new { doc = doc.ToString() });
        try
        {
            var summarizing = (await admin.GetJson($"/api/documents/{doc}"))["summarizing"];
            Assert.Equal("queued", summarizing!["status"].S());
            Assert.Equal(3, summarizing["done"]!.GetValue<int>());
            Assert.Equal(9, summarizing["total"]!.GetValue<int>());
        }
        finally { await app.Database.Db.Exec("delete from core.jobs where dedupe_key = 'docs.summarize:' || @doc", new { doc = doc.ToString() }); }
    }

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
    public async Task ASummaryTheModelDidNotWriteIsAskedForOnceMore()
    {
        await app.CreateUser("sum_empty", admin: true);
        var admin = await app.Login("sum_empty");
        var ws = await Workspace(admin, "sumempty");
        var lib = await Library(admin, ws, "sum-empty", new { aiEnabled = true, autoSummary = true });
        var asked = 0;
        app.Ai.Responder = req => !IsSummary(req) ? "پاسخ" : Interlocked.Increment(ref asked) == 2 ? "این آیین‌نامه سقف وام کارکنان را تعیین می‌کند." : "";
        async Task<(string Status, int Attempts, string? Skipped)> Summarised(Guid doc)
        {
            for (var i = 0; ; i++)
            {
                var job = await app.Database.Db.One<(string Status, int Attempts, string? Skipped)>("""
                    select status, attempts, result->>'skipped' from core.jobs where kind = 'docs.summarize' and payload->>'documentId' = @doc
                    """, new { doc = doc.ToString() });
                if (job.Status is "done" or "dead" or "failed") return job;
                Assert.True(i < 900, $"the summary's job is {job}");
                // (the second attempt would come ten seconds after the first)
                await app.Database.Db.Exec("update core.jobs set run_at = now() where kind = 'docs.summarize' and status = 'queued' and run_at > now()");
                await Task.Delay(100);
            }
        }
        try
        {
            var doc = await UploadId(admin, lib, "وام کارکنان.txt", "مادهٔ ۱ - سقف وام کارکنان دو میلیارد ریال است. " + Guid.NewGuid());
            Assert.Equal(("done", 2, null), await Summarised(doc));
            Assert.Equal("این آیین‌نامه سقف وام کارکنان را تعیین می‌کند.", (await admin.GetJson($"/api/documents/{doc}"))["summary"].S());
            // a model that has never a word for it: no summary, and no failed job either
            var never = await UploadId(admin, lib, "وام مدیران.txt", "مادهٔ ۱ - سقف وام مدیران سه میلیارد ریال است. " + Guid.NewGuid());
            Assert.Equal(("done", 2, "empty"), await Summarised(never));
            Assert.Null((await admin.GetJson($"/api/documents/{never}"))["summary"]);
            Assert.Equal(4, asked);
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
