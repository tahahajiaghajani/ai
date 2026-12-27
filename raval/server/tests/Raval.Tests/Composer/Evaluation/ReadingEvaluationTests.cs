using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// How well the rules read descriptions of processes, without any model (docs/spec/COMPOSER.md §8): sets of texts in many voices
/// — managers and clerks, letters, procedures, tables, notes, speech, later instructions — each with the plan a careful
/// person made of it. Each set was written without knowledge of the rules and measured once before the rules were changed for
/// it; the floors below are what the rules reach now, so a change that reads one text better and three worse is seen.
/// </summary>
public class ReadingEvaluationTests(ITestOutputHelper output)
{
    /// <summary>The names of the sample bank (docs/spec/COMPOSER-SCENARIOS.md).</summary>
    internal static readonly (string Kind, string Name)[] Names =
    [
        .. new[] { "رئیس شعبه", "معاون شعبه", "کارشناس اعتبارات", "کارشناس حقوقی", "مدیر منابع انسانی", "کارشناس منابع انسانی", "مسئول تدارکات", "مدیر مالی", "کارشناس فناوری اطلاعات", "دبیر کمیته اعتباری", "مدیر امور شعب", "بازرس" }.Select(n => ("role", n)),
        .. new[] { "گروه کارشناسان حقوقی", "کمیته اعتباری", "میز خدمت فناوری اطلاعات", "کارپردازان" }.Select(n => ("group", n)),
        .. new[] { "ستاد مرکزی", "اداره اعتبارات", "اداره حقوقی", "اداره منابع انسانی", "اداره پشتیبانی و تدارکات", "اداره فناوری اطلاعات", "اداره مالی", "اداره بازرسی", "مدیریت امور شعب تهران", "شعبه ونک", "شعبه تجریش", "شعبه بازار" }.Select(n => ("unit", n)),
        .. new[] { "احمد احمدی", "علی محمدی", "رضا محمدی", "مریم رضایی", "سارا کریمی", "حسین موسوی" }.Select(n => ("person", n)),
        ("skill", "تحلیل اعتبار"), ("skill", "حقوق قراردادها"),
    ];

    internal static string Folder([CallerFilePath] string source = "") => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source))!, "readings");

    internal static List<ReadingCase> Set(string name) => JsonSerializer.Deserialize<List<ReadingCase>>(File.ReadAllText(Path.Combine(Folder(), name + ".json")), ComposerJson.Options)!;

    /// <param name="exact">Steps of the ideal plans the reading has exactly.</param>
    /// <param name="extra">Steps it has besides, at most.</param>
    /// <param name="perfect">Texts read without any difference.</param>
    [Theory]
    [InlineData("heldout", 134, 0, 21)]
    [InlineData("unseen", 202, 0, 32)]
    [InlineData("fresh", 192, 1, 27)]
    [InlineData("final", 108, 3, 17)]
    [InlineData("last", 100, 0, 21)]
    [InlineData("next", 108, 0, 23)]
    [InlineData("after", 113, 0, 22)]
    [InlineData("later", 112, 0, 22)]
    [InlineData("newest", 121, 0, 22)]
    public void The_rules_read_a_set_of_texts_no_worse_than_before(string set, int exact, int extra, int perfect)
    {
        int steps = 0, right = 0, more = 0, whole = 0;
        var said = new StringBuilder();
        foreach (var c in Set(set))
        {
            var reading = new ProcessReading(c.Description, c.Instructions, Names);
            var read = ReadingPlanner.Make(reading);
            var start = reading.Passages.FirstOrDefault(p => p.Act == Act.Start);
            var r = PlanDifference.Compare(c.Plan, c.Start, c.Questions, read?.Plan, start?.Labels ?? [], start?.Who.FirstOrDefault()?.Actor);
            steps += r.Steps;
            right += r.Exact;
            more += r.Extra;
            if (r.Perfect) whole++;
            else said.AppendLine($"== {c.Name} {r.Exact}/{r.Steps}").AppendJoin("\n", r.Differences.Select(d => "   " + d)).AppendLine();
        }
        output.WriteLine($"{set}: {right}/{steps} steps ({100.0 * right / Math.Max(1, steps):0}%), {more} extra, {whole} texts perfect\n{said}");
        Assert.True(right >= exact, $"{right} exact steps, {exact} before\n{said}");
        Assert.True(more <= extra, $"{more} extra steps, {extra} before\n{said}");
        Assert.True(whole >= perfect, $"{whole} perfect texts, {perfect} before\n{said}");
    }

    /// <summary>
    /// Whatever a person writes is read or left, never thrown at: the texts cut off, without their commas, with words lost or
    /// exchanged, their sentences shuffled, two of them run into each other, with instructions of another.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void No_text_makes_the_rules_throw(int part)
    {
        var texts = new[] { "heldout", "unseen", "fresh", "final", "last", "next", "after", "later", "newest" }.SelectMany(Set).ToList();
        var failed = new List<string>();
        for (var k = part; k < texts.Count * 6; k += 4)
        {
            var rnd = new Random(k * 7919 + 13);
            var (one, other) = (texts[k % texts.Count], texts[rnd.Next(texts.Count)]);
            var text = Spoil(one.Description, rnd);
            if (rnd.Next(4) == 0) text = text[..rnd.Next(0, text.Length)] + " " + Spoil(other.Description, rnd);
            var said = one.Instructions.Concat(rnd.Next(2) == 0 ? other.Instructions : []).Select(i => rnd.Next(2) == 0 ? Spoil(i, rnd) : i).ToList();
            try
            {
                var reading = new ProcessReading(text, said, Names);
                if (ReadingPlanner.Make(reading) is not { } read) continue;
                var evidence = new TextEvidence(reading);
                evidence.Missing(read.Plan, []);
                evidence.Score(read.Plan, []);
                ReadingForms.Make(read, reading, []);
            }
            catch (Exception e) { failed.Add($"{e.GetType().Name}: {e.StackTrace!.Split('\n').First(l => l.Contains("Raval", StringComparison.Ordinal)).Trim()}\n{text}\n{string.Join("\n", said)}"); }
        }
        Assert.True(failed.Count == 0, string.Join("\n\n", failed.Take(3)));
    }

    /// <summary>The longest text the API takes, made of nothing but the words the rules look at most: read in a moment, not in minutes (a walk
    /// over all the words before each word, or a way of saying with many free parts, would show here).</summary>
    [Theory]
    [InlineData("و یا ")]
    [InlineData("و سپس ")]
    [InlineData("که و ")]
    [InlineData("تا سه روز و ")]
    [InlineData("به رئیس شعبه و معاون شعبه یا مدیر مالی ")]
    [InlineData("اگر مبلغ بیشتر از ۵ میلیون تومان باشد رئیس شعبه تأیید می‌کند. ")]
    [InlineData("برای همه همان کسی که تأیید کرده باید قبل از بعد از آن را ")]
    [InlineData("چک‌لیست (نظافت، امنیت) را تکمیل می‌کند و به هر کدام از ")]
    [InlineData("رئیس شعبه تأیید می‌کند، ")]
    [InlineData("مدیر مستقیم → ")]
    [InlineData("ثبت درخواست (کارمند) ← ")]
    [InlineData("۱- ثبت درخواست\n")]
    [InlineData("مرحله ۱: ثبت درخواست. ")]
    [InlineData("تأیید: مدیر مستقیم. ")]
    [InlineData("بعد می‌رود پیش ")]
    [InlineData("و، ")]
    [InlineData("مبلغ و ")]
    [InlineData("و تعداد روز ثبت ")]
    [InlineData("در فرم درخواست مبلغ و ")]
    [InlineData("فرم ارزیابی (امتیاز، نظر). ")]
    [InlineData("کارشناس فرم ارزیابی را پر می‌کند. فرم ارزیابی: امتیاز، نظر. ")]
    [InlineData("فرم اول «ثبت شکایت» که مشتری پر می‌کند و شامل موضوع و ")]
    [InlineData("فرم مرحله ۲: نتیجه، مبلغ. ")]
    public void A_text_made_to_be_slow_is_not(string unit)
    {
        var text = string.Concat(Enumerable.Repeat(unit, ComposerService.MaxDescription / unit.Length));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        string[] later = [text[..Math.Min(text.Length, ComposerService.MaxInstruction)]];
        var read = ReadingPlanner.Make(new ProcessReading(text, later, Names));
        // (the person's own words beside each step are looked for in it too)
        if (read is not null) SaidIn.Of(read.Plan, text, later, read.Plan.Steps.ToDictionary(s => s.Id, _ => text));
        // (some seconds alone; the suite runs others beside it on every processor)
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(60), $"{watch.Elapsed.TotalSeconds:0.0} s for {text.Length} characters of «{unit}»");
    }

    /// <summary>Every pattern of the composer on the longest text, of its own words over and over and of runs of what it skips (spaces, digits, letters without a
    /// space, arrows): none may try every way of cutting a run in parts, which took a minute and a half for a run of spaces before a «؟».</summary>
    [Fact]
    public void No_pattern_tries_a_long_run_every_way()
    {
        var patterns = Composer();
        Assert.True(patterns.Count > 150, $"{patterns.Count}");
        const int most = ComposerService.MaxDescription;
        string[] runs = [new(' ', most), new('\t', most), new('\u00a0', most), new('ا', most), new('۱', most), new('\u200c', most), .. new[] { "ثبت درخواست", "کارمند، ", "مبلغ (", "" }.Select(x => x + new string(' ', most - 20) + "تأیید")];
        var slow = new ConcurrentBag<string>();
        // (line breaks however written, as no reading gives them — it folds them, PlainText.Fold — but a pattern of its own may meet them)
        runs = [.. runs, new('\n', most), string.Concat(Enumerable.Repeat("\r\n", most / 2)), "۱. ثبت درخواست" + new string('\n', most - 20), "و" + new string('\n', most - 20)];
        // (half the processors: the suite's other tests go on beside it)
        Parallel.ForEach(patterns, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, x =>
        {
            var own = System.Text.RegularExpressions.Regex.Matches(x.Made.ToString(), @"\p{L}+").Select(m => m.Value).Where(w => w.Length > 1 && w[0] > 0x600).Concat(["می‌شود", "→", "۵ و", "کلمه‌ها", ":", "(", "- "]).Distinct();
            // (the pattern itself with a limit of time: some seconds are the suite's other tests on every processor)
            var limited = new System.Text.RegularExpressions.Regex(x.Made.ToString(), x.Made.Options, TimeSpan.FromSeconds(20));
            foreach (var text in runs.Concat(own.Select(w => string.Concat(Enumerable.Repeat(w + " ", most / (w.Length + 1))))))
                try { _ = limited.Matches(text).Count; }
                catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { slow.Add($"{x.Name} on «{text[..Math.Min(40, text.Length)]}…»"); break; }
        });
        Assert.True(slow.IsEmpty, string.Join("\n", slow));
    }

    /// <summary>Every pattern of the composer on line breaks, blank lines and blanks of every kind with what lists and joins things («- »، «۱. »،
    /// «و »، «، »), over and over and folded as the reading folds them (<see cref="PlainText.Fold"/>), on half the longest text and on the longest:
    /// none takes much more than twice as long on twice the text, as a pattern that tries a run every way would (R7-COST-1…5). The patterns
    /// of those findings read such runs as they are written too, a run as long as the text after their own words: they take a run once.</summary>
    [Fact]
    public void No_pattern_grows_faster_than_its_text()
    {
        var patterns = Composer();
        const int most = ComposerService.MaxDescription;
        string[] units = ["\n", "\r\n", "\n\n- ", "\n- ", "\n۱. ", "\n۲- ", "\n• ", "- \n", "۱. \n", "و ", "و\n", "و  ", "، ", "،\n", "؛ ", ". ", ".\n", ": ", ":\n", "یا ", "سپس \n", "\t", "\u00a0", "\u200c ", " \u200c", " \n \n", "  "];
        List<Func<int, string>> folded = [.. units.Select(u => (Func<int, string>)(n => PlainText.Fold(string.Concat(Enumerable.Repeat(u, n / u.Length)))))];
        string[] heads = ["کارمند درخواست را ثبت می‌کند.", "فرم درخواست توش", "فرم درخواست داخلش", "کارمند و", "مرحله اول:", "مرحله ۱:", "مرحله اول", "- مرحله ۲", "کارمند درخواست را ثبت می‌کند. آغازگر", "ضمنا", "درخواست را", "ثبت درخواست با", "فرم درخواست شامل", "تا ۲۰۰ میلیون خرد، بالای ۲۰۰ میلیون کلان", "- ", "۱.", "و", "،"];
        string[] tails = ["مدیر تأیید می‌کند.", "x", "", "را ثبت می‌کند"];
        string[] blanks = ["\n", "\r\n", " ", "\t", "\u00a0", "\u200c", "\n ", " \n"];
        List<Func<int, string>> written = [.. heads.SelectMany(h => blanks.SelectMany(b => tails.Select(t => (Func<int, string>)(n => h + string.Concat(Enumerable.Repeat(b, Math.Max(0, n - h.Length - t.Length) / b.Length)) + t))))];
        string[] findings = ["Bands.Said", "FormsText.Inside", "WhoseText.Brings", "WhoseText.Quoted", "StartText.Starter", "StartText.Told", "StartText.By", "StartText.Registered"];
        Assert.All(findings, f => Assert.Contains(patterns, x => x.Name == f));
        var slow = new ConcurrentBag<string>();
        // (half the processors: the suite's other tests go on beside it)
        Parallel.ForEach(patterns, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, x =>
        {
            // (a pattern without a limit of its own is tried with one)
            var made = x.Made.MatchTimeout == System.Text.RegularExpressions.Regex.InfiniteMatchTimeout ? new System.Text.RegularExpressions.Regex(x.Made.ToString(), x.Made.Options, TimeSpan.FromSeconds(5)) : x.Made;
            foreach (var make in findings.Contains(x.Name) ? folded.Concat(written) : folded)
                if (Grows(made, make(most / 2), make(most)) is { } grows) { slow.Add($"{x.Name}: {grows} on «{Shown(make(most))}»"); break; }
        });
        Assert.True(slow.IsEmpty, string.Join("\n", slow));
    }

    private static string Shown(string text) => (text.Length <= 60 ? text : text[..30] + "…" + text[^20..]).Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    /// <summary>The composer's patterns, by their names.</summary>
    internal static List<(string Name, System.Text.RegularExpressions.Regex Made)> Composer() =>
        [.. typeof(StagesText).Assembly.GetTypes().Where(t => t.Namespace?.StartsWith("Raval.Modules.Composer", StringComparison.Ordinal) == true)
            .SelectMany(t => t.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly)
                .Where(m => m.ReturnType == typeof(System.Text.RegularExpressions.Regex) && m.GetParameters().Length == 0)
                .Select(m => (Name: $"{t.Name}.{m.Name}", Made: (System.Text.RegularExpressions.Regex)m.Invoke(null, null)!)))];

    /// <summary>How a pattern takes longer on a text than on its half, where that is more than three times as long and more than a few
    /// milliseconds; null where it is not. The best of three of each, one after the other, and of five more where it seems to grow: what
    /// the other tests take is in both.</summary>
    private static string? Grows(System.Text.RegularExpressions.Regex made, string half, string whole)
    {
        if (Took(made, whole) is not { } once) return "past its time";
        if (once.TotalMilliseconds < 10) return null;
        foreach (var times in new[] { 3, 5 })
        {
            double a = double.MaxValue, b = double.MaxValue;
            for (var i = 0; i < times; i++)
            {
                if (Took(made, half) is not { } h || Took(made, whole) is not { } w) return "past its time";
                (a, b) = (Math.Min(a, h.TotalMilliseconds), Math.Min(b, w.TotalMilliseconds));
            }
            if (b <= 3 * a || b <= 20) return null;
            if (times == 5) return $"{a:0.0} ms, then {b:0.0} ms on twice the text";
        }
        return null;
    }

    private static TimeSpan? Took(System.Text.RegularExpressions.Regex made, string text)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try { _ = made.Matches(text).Count; }
        catch (System.Text.RegularExpressions.RegexMatchTimeoutException) { return null; }
        return watch.Elapsed;
    }

    private static string Spoil(string text, Random rnd)
    {
        if (text.Length < 2) return text;
        var words = text.Split(' ').ToList();
        var units = System.Text.RegularExpressions.Regex.Split(text, @"(?<=[.؛،\n!؟:])").ToList();
        switch (rnd.Next(8))
        {
            case 0: return text[..rnd.Next(1, text.Length)];
            case 1: return text[rnd.Next(0, text.Length)..];
            case 2:
                for (var i = 0; i <= words.Count / 12 && words.Count > 1; i++) words.RemoveAt(rnd.Next(words.Count));
                return string.Join(' ', words);
            case 3: return string.Concat(units.OrderBy(_ => rnd.Next()));
            case 4:
                for (var i = 0; i <= words.Count / 12; i++) { var (a, b) = (rnd.Next(words.Count), rnd.Next(words.Count)); (words[a], words[b]) = (words[b], words[a]); }
                return string.Join(' ', words);
            case 5: return text.Replace("،", "", StringComparison.Ordinal).Replace(".", "", StringComparison.Ordinal);
            case 6:
                for (var i = 0; i <= units.Count / 5; i++) units.Insert(rnd.Next(units.Count), units[rnd.Next(units.Count)]);
                return string.Concat(units);
            default: return text;
        }
    }
}
