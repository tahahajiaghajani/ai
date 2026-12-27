using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Raval.Tests.Composer.Pipeline;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// What reading a description costs (docs/spec/COMPOSER.md §2.1, R7-COST-1…5): a text made to be slow — a run of empty lines, of blanks
/// after the words a pattern waits for, a hundred and more late conditions — is read in about the time of an ordinary text of its length;
/// what says nothing is folded before any rule reads it, and the person's own words beside each step are still theirs; a reading that runs
/// out of time tells the person so and is never an error. They run alone (<see cref="Timed"/>): what they measure is the reading, not the
/// tests beside it.
/// </summary>
[Collection(Timed.Name)]
public class ReadingCostTests(ITestOutputHelper output)
{
    private const int Most = ComposerService.MaxDescription;

    private static string Run(string head, string run, string tail) =>
        head + string.Concat(Enumerable.Repeat(run, (Most - head.Length - tail.Length) / run.Length)) + tail;

    /// <summary>The texts of the findings, each as long as a description may be.</summary>
    private static readonly string[] Shapes = ["lines", "crlf", "inside", "inside-of", "and", "stage", "starter", "besides", "reminders"];

    private static string Text(string name) => name switch
    {
        // R7-COST-1: «کارمند درخواست را ثبت می‌کند.» + empty lines + «مدیر تأیید می‌کند.»
        "lines" => Run("کارمند درخواست را ثبت می‌کند.", "\n", "مدیر تأیید می‌کند."),
        "crlf" => Run("کارمند درخواست را ثبت می‌کند.", "\r\n", "مدیر تأیید می‌کند."),
        // R7-COST-2: blanks after what a form holds
        "inside" => Run("فرم درخواست توش", " ", "مدیر تأیید می‌کند."),
        "inside-of" => Run("فرم درخواست داخلش", " ", "نام و تاریخ است. کارمند فرم درخواست را پر می‌کند. مدیر تأیید می‌کند."),
        // R7-COST-3: after «و», after a stage's colon
        "and" => Run("کارمند و", " ", "مدیر تأیید می‌کند."),
        "stage" => Run("مرحله اول:", " ", "کارمند درخواست را ثبت می‌کند.\nمرحله دوم: مدیر تأیید می‌کند."),
        // R7-COST-5: after whoever starts, after «ضمنا»
        "starter" => Run("کارمند درخواست را ثبت می‌کند. آغازگر", " ", "مدیر تأیید می‌کند."),
        "besides" => Run("کارمند درخواست را ثبت می‌کند. ضمنا", " ", "مدیر تأیید می‌کند."),
        // R7-COST-4: a late condition after another
        "reminders" => Reminders(),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    private static string Reminders()
    {
        const string last = "سپس کارشناس آن را ثبت می‌کند.";
        var text = new System.Text.StringBuilder("کارمند درخواست را ثبت می‌کند. مدیر ظرف دو روز تأیید می‌کند. ");
        for (var i = 1; ; i++)
        {
            var one = $"اگر تا {Persian(i)} روز تأیید نکرد به مدیرش یادآوری شود. ";
            if (text.Length + one.Length + last.Length > Most) break;
            text.Append(one);
        }
        return text.Append(last).ToString();
    }

    private static string Persian(int n) => string.Concat(n.ToString(System.Globalization.CultureInfo.InvariantCulture).Select(c => (char)('۰' + (c - '0'))));

    /// <summary>An ordinary text of the same length: the descriptions of a set of texts, one after another.</summary>
    private static string Ordinary()
    {
        var text = new System.Text.StringBuilder();
        foreach (var c in ReadingEvaluationTests.Set("heldout").Concat(ReadingEvaluationTests.Set("unseen")))
        {
            text.Append(c.Description.Trim()).Append('\n');
            if (text.Length >= Most) break;
        }
        return text.ToString(0, Most);
    }

    private static TimeSpan Read(string text)
    {
        var watch = Stopwatch.StartNew();
        ReadingPlanner.Make(new ProcessReading(text, [], ReadingEvaluationTests.Names));
        return watch.Elapsed;
    }

    /// <summary>A text made to be slow, of the longest a description may be, is read in about the time of an ordinary text of that length,
    /// read in the same test: a run is read once, and a late condition after another costs what its words do.</summary>
    [Fact]
    public void A_text_made_to_be_slow_reads_in_about_the_time_of_an_ordinary_one()
    {
        var ordinary = Ordinary();
        Assert.Equal(Most, ordinary.Length);
        Read(ordinary);
        var usual = new[] { Read(ordinary), Read(ordinary) }.Min();
        output.WriteLine($"ordinary: {Most} characters in {usual.TotalMilliseconds:0} ms");
        var slow = new List<string>();
        foreach (var name in Shapes)
        {
            var text = Text(name);
            Assert.True(text.Length <= Most && text.Length > Most - 100, $"{name}: {text.Length}");
            var took = Read(text);
            // (once more before it is called slow: the machine may have been busy with something else)
            if (took > 3 * usual) took = new[] { took, Read(text) }.Min();
            output.WriteLine($"{name}: {text.Length} characters in {took.TotalMilliseconds:0} ms");
            if (took > 3 * usual + TimeSpan.FromSeconds(1)) slow.Add($"{name}: {took.TotalMilliseconds:0} ms, an ordinary text {usual.TotalMilliseconds:0} ms");
        }
        Assert.True(slow.Count == 0, string.Join("\n", slow));
    }

    /// <summary>What says nothing is folded before any rule reads the text: three or more blanks, half-spaces or invisible marks in a row,
    /// more than two line breaks in a row; fewer stay as they are, so a text written as people write reads as it did.</summary>
    [Theory]
    [InlineData("الف   ب", "الف ب")]
    [InlineData("الف  ب", "الف  ب")]
    [InlineData("الف\t\t\tب", "الف ب")]
    [InlineData("الف\u00a0\u00a0\u00a0\u00a0ب", "الف ب")]
    [InlineData("الف \u200c ب", "الف ب")]
    [InlineData("می\u200c\u200c\u200cشود", "می\u200cشود")]
    [InlineData("الف\u200b\u200d\u2060ب", "الفب")]
    [InlineData("الف\n\nب", "الف\n\nب")]
    [InlineData("الف\n\n\n\n\nب", "الف\n\nب")]
    [InlineData("الف\r\n\r\n\r\nب", "الف\n\nب")]
    [InlineData("الف. \n   \n\t\n   ب", "الف. \n\n ب")]
    [InlineData("- الف\n    - ب", "- الف\n - ب")]
    [InlineData("الف\r\nب", "الف\r\nب")]
    public void What_says_nothing_is_folded(string text, string folded) => Assert.Equal(folded, PlainText.Fold(text));

    /// <summary>Folding changes no word: the same plan as of the text written plainly, and the person's own words beside each step are of
    /// the text as they wrote it.</summary>
    [Fact]
    public async Task A_text_with_runs_reads_as_written_plainly_and_is_quoted_as_written()
    {
        var reader = new ComposerReader(new TwoNames(), NullLogger<ComposerReader>.Instance);
        var who = ComposerTestApp.Ctx(Guid.NewGuid(), "someone");
        const string plain = "کارمند درخواست وام را با مبلغ وام ثبت می‌کند. رئیس شعبه درخواست را تأیید می‌کند. اگر مبلغ وام بیش از ۵۰۰ میلیون تومان باشد مدیر مالی هم تأیید می‌کند.";
        const string spread = "کارمند     درخواست وام را با مبلغ وام ثبت می‌کند.\n\n\n\n\n\nرئیس شعبه\t\t\tدرخواست را تأیید می‌کند.   \u200c\u200c\u200c\nاگر مبلغ وام بیش از ۵۰۰ میلیون تومان باشد مدیر مالی هم\u00a0\u00a0\u00a0تأیید می‌کند.";
        var a = await reader.Read(who, plain, [], null, null, new CatalogSnapshot());
        var b = await reader.Read(who, spread, [], null, null, new CatalogSnapshot());
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(a.Plan.Steps, ComposerJson.Options), System.Text.Json.JsonSerializer.Serialize(b.Plan.Steps, ComposerJson.Options));
        Assert.Equal(a.Quotes.Keys.Order(), b.Quotes.Keys.Order());
        Assert.NotEmpty(b.Quotes);
        foreach (var (id, quote) in b.Quotes)
            Assert.True(ComposerText.Norm(spread).Contains(ComposerText.Norm(quote.TrimEnd('…')), StringComparison.Ordinal), $"{id}: «{quote}»");
    }

    /// <summary>A step a pattern of which runs past its time is not taken, the reading goes on, and the person is told in plain words
    /// that a part of the text was not read: never an error.</summary>
    [Fact]
    public async Task A_step_past_its_time_is_told_to_the_person_and_never_thrown()
    {
        var reader = new ComposerReader(new TwoNames(), NullLogger<ComposerReader>.Instance);
        var who = ComposerTestApp.Ctx(Guid.NewGuid(), "someone");
        const string text = "کارمند درخواست وام را با مبلغ وام ثبت می‌کند. رئیس شعبه درخواست را تأیید می‌کند.";
        var sure = await reader.Read(who, text, [], null, null, new CatalogSnapshot());
        Assert.NotNull(sure);
        Assert.Empty(sure.Lost);
        Assert.DoesNotContain(ReadingTime.Note, sure.Notes);
        // (as a pattern of the step past its limit would: ReadingTime.Slow is this thread's, and the reading runs on it)
        ReadingTime.Slow = step => step is "Bands" or "Forms";
        try
        {
            var read = await reader.Read(who, text, [], null, null, new CatalogSnapshot());
            Assert.NotNull(read);
            Assert.Equal(["Bands", "Forms"], read.Lost);
            Assert.Equal(ReadingTime.Note, read.Notes[0]);
            Assert.False(read.Sure);
            // (what the other steps read is still read)
            Assert.Equal(sure.Plan.Steps.Count, read.Plan.Steps.Count);
        }
        finally { ReadingTime.Slow = null; }
    }

    /// <summary>A reading past its own limit takes none of the steps left, and is no error either.</summary>
    [Fact]
    public async Task A_reading_past_its_limit_takes_no_more_steps()
    {
        const string text = "کارمند درخواست وام را با مبلغ وام ثبت می‌کند. رئیس شعبه درخواست را تأیید می‌کند.";
        using (ReadingTime.Start(TimeSpan.FromMilliseconds(-10)))
        {
            var reading = new ProcessReading(text, [], ReadingEvaluationTests.Names);
            Assert.Contains("Letters", reading.Lost);
            var reader = new ComposerReader(new TwoNames(), NullLogger<ComposerReader>.Instance);
            var read = await reader.Read(ComposerTestApp.Ctx(Guid.NewGuid(), "someone"), text, [], null, null, new CatalogSnapshot());
            if (read is not null)
            {
                Assert.NotEmpty(read.Lost);
                Assert.Equal(ReadingTime.Note, read.Notes[0]);
                Assert.False(read.Sure);
            }
        }
        // (and the next reading has its own time again)
        Assert.Empty(new ProcessReading(text, [], ReadingEvaluationTests.Names).Lost);
    }

    private sealed class TwoNames : IComposerDirectory
    {
        public Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string text, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DirectoryHint>>([new DirectoryHint("role", "رئیس شعبه", null), new DirectoryHint("role", "مدیر مالی", null)]);
    }
}
