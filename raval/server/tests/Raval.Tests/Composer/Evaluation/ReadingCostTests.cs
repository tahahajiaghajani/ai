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
            // (past its limit outside any step too — as the plan is made — the reading says so, and gives no plan: V-COST-3)
            Assert.NotNull(read);
            Assert.True(read.OutOfTime);
            Assert.Empty(read.Plan.Steps);
            Assert.NotEmpty(read.Lost);
            Assert.Equal(ReadingTime.Note, read.Notes[0]);
            Assert.False(read.Sure);
        }
        // (and the next reading has its own time again)
        Assert.Empty(new ProcessReading(text, [], ReadingEvaluationTests.Names).Lost);
    }

    // ================================================================== later instructions (V-COST-1)

    /// <summary>The instructions of the finding: runs of words that only join, each ending in a sentence that says something — and of two
    /// words again and again in turn (VV-COST-1).</summary>
    private static readonly string[] Joins = ["و ", "و یا ", "«و» ", "و سپس ", "هم ", "یا ", "که ", "و تا ", "تا و ", "و بعد ", "و ولی ", "و اما ", "و لذا ", "و یعنی ", "و ضمنا "];

    private const string Short = "کارمند درخواست را ثبت می‌کند. مدیر تأیید می‌کند.";

    private static List<string> Joined(string unit, int count, int length)
    {
        const string tail = "مدیر تأیید می‌کند.";
        return [.. Enumerable.Repeat(string.Concat(Enumerable.Repeat(unit, (length - tail.Length) / unit.Length)) + tail, count)];
    }

    /// <summary>Ordinary instructions of that length: the later instructions of the sets of texts, one after another.</summary>
    private static List<string> Usual(int count, int length)
    {
        var all = new[] { "unseen", "fresh", "final", "last", "next", "after", "later", "newest" }.SelectMany(ReadingEvaluationTests.Set).SelectMany(c => c.Instructions).ToList();
        var (list, k) = (new List<string>(), 0);
        for (var i = 0; i < count; i++)
        {
            var text = new System.Text.StringBuilder();
            while (text.Length < length) text.Append(all[k++ % all.Count]).Append(' ');
            list.Add(text.ToString(0, length));
        }
        return list;
    }

    private static TimeSpan Read(string text, IReadOnlyList<string> instructions)
    {
        var watch = Stopwatch.StartNew();
        ReadingPlanner.Make(new ProcessReading(text, instructions, ReadingEvaluationTests.Names));
        return watch.Elapsed;
    }

    /// <summary>Later instructions made to be slow — as many and as long as the composer takes, of words that only join — are read in about
    /// the time of ordinary instructions of that length, read in the same test, after a short description and after the longest.</summary>
    [Theory]
    [InlineData("short", ComposerService.MaxInstructions, 400)]
    [InlineData("longest", ComposerService.MaxInstructions, 400)]
    [InlineData("short", 4, ComposerService.MaxInstruction)]
    public void Instructions_made_to_be_slow_read_in_about_the_time_of_ordinary_ones(string description, int count, int length)
    {
        Assert.True(count * length <= ComposerService.MaxInstructionsLength);
        var text = description == "short" ? Short : Ordinary();
        var ordinary = Usual(count, length);
        Read(text, ordinary);
        var usual = new[] { Read(text, ordinary), Read(text, ordinary) }.Min();
        output.WriteLine($"ordinary: {count} × {length} characters in {usual.TotalMilliseconds:0} ms");
        var slow = new List<string>();
        foreach (var unit in Joins)
        {
            var instructions = Joined(unit, count, length);
            Assert.All(instructions, i => Assert.True(i.Length <= length && i.Length > length - 10, $"«{unit}»: {i.Length}"));
            var took = Read(text, instructions);
            // (once more before it is called slow: the machine may have been busy with something else)
            if (took > 3 * usual) took = new[] { took, Read(text, instructions) }.Min();
            output.WriteLine($"«{unit}»: {count} × {instructions[0].Length} characters in {took.TotalMilliseconds:0} ms");
            if (took > 3 * usual + TimeSpan.FromSeconds(1)) slow.Add($"«{unit}»: {took.TotalMilliseconds:0} ms, ordinary instructions {usual.TotalMilliseconds:0} ms");
        }
        Assert.True(slow.Count == 0, string.Join("\n", slow));
    }

    /// <summary>A reading that passes its limit while it reads the later instructions leaves the rest of them, as it leaves any step past
    /// it: the reading returns, the person is told, and nothing is thrown at them.</summary>
    [Theory]
    [InlineData("Later")]
    [InlineData("Instruct")]
    public async Task A_reading_past_its_limit_in_the_instructions_leaves_them(string step)
    {
        var instructions = Joined("و ", ComposerService.MaxInstructions, 400);
        var limit = TimeSpan.FromSeconds(3);
        // (the limit passes as the step is entered, as it would were the reading slow there: the step itself sees it)
        static void PastAt(string step, ReadingTime.Scope time) =>
            ReadingTime.Slow = s => { if (s == step) Thread.Sleep(TimeSpan.FromMilliseconds(Math.Max(0, time.Until - Environment.TickCount64) + 20)); return false; };
        try
        {
            using (var time = ReadingTime.Start(limit))
            {
                PastAt(step, time);
                var watch = Stopwatch.StartNew();
                var reading = new ProcessReading(Short, instructions, ReadingEvaluationTests.Names);
                output.WriteLine($"{step}: {watch.Elapsed.TotalMilliseconds:0} ms, not read: {string.Join(", ", reading.Lost)}");
                Assert.Contains(step, reading.Lost);
                Assert.Contains("Instruct", reading.Lost);
                // (no instruction was taken: each is named as one not followed, VV-COST-3)
                Assert.All(reading.Changes, c => Assert.Equal(SaidChange.Unread, c.Kind));
                Assert.Equal(Enumerable.Range(1, instructions.Count), reading.Changes.Select(c => c.Part).Distinct());
                Assert.True(watch.Elapsed < limit + TimeSpan.FromSeconds(2), $"{watch.Elapsed.TotalMilliseconds:0} ms");
            }
            using (var time = ReadingTime.Start(limit))
            {
                PastAt(step, time);
                var reader = new ComposerReader(new TwoNames(), NullLogger<ComposerReader>.Instance);
                var read = await reader.Read(ComposerTestApp.Ctx(Guid.NewGuid(), "someone"), Short, instructions, null, null, new CatalogSnapshot());
                // (what is made of the reading past its limit may stop at its first pattern: then the rules give no draft, and the model or
                // the sentences make it, told so — never an error)
                Assert.NotNull(read);
                Assert.Contains(step, read.Lost);
                Assert.Equal(ReadingTime.Note, read.Notes[0]);
                Assert.False(read.Sure);
            }
        }
        finally { ReadingTime.Slow = null; }
    }

    /// <summary>Later instructions the reading of which is cut in the middle (VV-COST-3): those it read stay read, and every one it did not
    /// come to is named as not followed, never left out without a word.</summary>
    private static readonly List<string> Wishes = ["مهلت تأیید مدیر سه روز باشد.", "مدیر مالی هم بعد از مدیر تأیید کند.", "رئیس شعبه به جای مدیر تأیید کند.", "مهلت کل پرونده یک هفته باشد."];

    /// <summary>The reading's limit passes after the first sentence of the later instructions: the first is followed, and the rest — each
    /// of which the reading follows in time — are named as not followed.</summary>
    [Fact]
    public void Instructions_a_reading_past_its_limit_did_not_come_to_are_named_as_not_followed()
    {
        var whole = new ProcessReading(Short, Wishes, ReadingEvaluationTests.Names);
        Assert.Empty(whole.Lost);
        Assert.DoesNotContain(whole.Changes, c => c.Kind == SaidChange.Unread);
        Assert.Equal(Enumerable.Range(1, Wishes.Count), whole.Changes.Select(c => c.Part).Distinct().Order());
        try
        {
            using var time = ReadingTime.Start(TimeSpan.FromSeconds(3));
            // (Instruct is entered, then each of its sentences: as its second sentence is entered, the limit passes)
            var entered = 0;
            ReadingTime.Slow = s =>
            {
                if (s == "Instruct" && ++entered == 3) Thread.Sleep(TimeSpan.FromMilliseconds(Math.Max(0, time.Until - Environment.TickCount64) + 20));
                return false;
            };
            var reading = new ProcessReading(Short, Wishes, ReadingEvaluationTests.Names);
            Assert.Contains("Instruct", reading.Lost);
            Assert.Equal(whole.Changes.Where(c => c.Part == 1).Select(c => (c.Kind, c.Said, c.Detail)), reading.Changes.Where(c => c.Part == 1).Select(c => (c.Kind, c.Said, c.Detail)));
            Assert.Equal(Enumerable.Range(2, Wishes.Count - 1), reading.Changes.Where(c => c.Kind == SaidChange.Unread).Select(c => c.Part));
        }
        finally { ReadingTime.Slow = null; }
    }

    /// <summary>A pattern of the later instructions past its time as they are entered leaves them all, and the rest of the reading goes on:
    /// its plan is the description's, every instruction is named as not followed — what the composer then asks a model for, and tells
    /// the person — and the plan is not one the rules are sure of.</summary>
    [Fact]
    public async Task A_plan_whose_instructions_ran_out_of_time_names_them_as_not_followed()
    {
        var reader = new ComposerReader(new TwoNames(), NullLogger<ComposerReader>.Instance);
        var who = ComposerTestApp.Ctx(Guid.NewGuid(), "someone");
        var whole = await reader.Read(who, Short, Wishes, null, null, new CatalogSnapshot());
        Assert.NotNull(whole);
        Assert.Empty(whole.UnreadInstructions);
        ReadingTime.Slow = s => s == "Instruct";
        try
        {
            var read = await reader.Read(who, Short, Wishes, null, null, new CatalogSnapshot());
            Assert.NotNull(read);
            Assert.False(read.OutOfTime);
            Assert.Equal(["Instruct"], read.Lost);
            Assert.Equal(ReadingTime.Note, read.Notes[0]);
            Assert.Equal(Wishes.Count, read.UnreadInstructions.Count);
            Assert.Empty(read.Done);
            Assert.False(read.Sure);
        }
        finally { ReadingTime.Slow = null; }
    }

    /// <summary>A text the reading of which runs past its limit — the longest description of two words again and again in turn (read whole,
    /// it takes about twice an ordinary text of its length), and as many such instructions as the composer takes — is read, and a model's
    /// plan held to it, each within the limit and a little more: the evidence of the text stops at the limit too (VV-COST-2), and so does
    /// the holding (V-COST-2), which then takes nothing out of the plan; the person is told, and nothing is thrown.</summary>
    [Fact]
    public async Task A_text_read_past_its_limit_is_read_and_held_in_its_time_and_says_so()
    {
        var text = Run("کارمند درخواست را ثبت می‌کند. ", "و تا ", "مدیر تأیید می‌کند.");
        var instructions = Joined("و تا ", ComposerService.MaxInstructions, 400);
        var limit = TimeSpan.FromSeconds(2);
        var reader = new ComposerReader(new TwoNames(), NullLogger<ComposerReader>.Instance);
        var who = ComposerTestApp.Ctx(Guid.NewGuid(), "someone");
        var watch = Stopwatch.StartNew();
        ReadPlan? read;
        using (ReadingTime.Start(limit)) read = await reader.Read(who, text, instructions, null, null, new CatalogSnapshot());
        var reading = watch.Elapsed;
        var plan = new ComposerPlan { Steps = [new PlanStep { Id = "s1", Kind = StepKinds.Approval, Name = "تأیید مدیر", Due = "P3D", Actor = new PlanActor { Kind = ActorKinds.InitiatorManager, Text = "مدیر" } }] };
        watch.Restart();
        HeldPlan held;
        using (ReadingTime.Start(limit)) held = await reader.Hold(who, plan, text, instructions);
        var holding = watch.Elapsed;
        output.WriteLine($"read in {reading.TotalMilliseconds:0} ms (not read: {string.Join(", ", read?.Lost ?? [])}), held in {holding.TotalMilliseconds:0} ms{(held.OutOfTime ? ", out of time" : "")}");
        Assert.True(reading < limit + TimeSpan.FromSeconds(2), $"read in {reading.TotalMilliseconds:0} ms");
        Assert.True(holding < limit + TimeSpan.FromSeconds(2), $"held in {holding.TotalMilliseconds:0} ms");
        Assert.NotNull(read);
        Assert.Equal(ReadingTime.Note, read.Notes[0]);
        Assert.False(read.Sure);
        Assert.True(held.OutOfTime);
        // (a reading cut short takes nothing out of the plan it holds)
        Assert.Empty(held.Dropped);
        Assert.Equal("P3D", plan.Steps[0].Due);
    }

    private sealed class TwoNames : IComposerDirectory
    {
        public Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string text, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DirectoryHint>>([new DirectoryHint("role", "رئیس شعبه", null), new DirectoryHint("role", "مدیر مالی", null)]);
    }
}
