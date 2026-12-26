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
    [InlineData("next", 107, 0, 23)]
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
