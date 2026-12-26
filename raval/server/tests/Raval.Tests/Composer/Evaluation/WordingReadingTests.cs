using Raval.Modules.Composer.Reading;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>The ways people say each thing (<c>readings/wordings.txt</c>) are each read as they mean, whoever does it and whatever stands
/// around it (<see cref="WordingTexts"/>).</summary>
public class WordingReadingTests(ITestOutputHelper output)
{
    private static readonly WordingTexts Texts = new(Path.Combine(ReadingEvaluationTests.Folder(), "wordings.txt"));

    public static TheoryData<string> Meanings => [.. Texts.All.Select(w => w.Meaning).Distinct()];

    [Theory]
    [MemberData(nameof(Meanings))]
    public void Every_wording_is_read_as_it_means(string meaning) =>
        Right(meaning, Texts.All.Where(w => w.Meaning == meaning).SelectMany(w => Enumerable.Range(0, WordingTexts.Each).Select(n => (w.Said, Texts.Text(w, n)))));

    /// <summary>Wordings drawn at random, put together into whole processes: what one says does not change how another is read.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Wordings_together_are_read_as_each_means(int seed)
    {
        var random = new Random(seed);
        Right($"mixed {seed}", Enumerable.Range(0, 1500).Select(_ =>
        {
            var used = new List<WordingTexts.Wording>();
            var text = Texts.Mixed(random, used);
            return (string.Join(" | ", used.Select(w => w.Said)), text);
        }));
    }

    private void Right(string name, IEnumerable<(string Of, ReadingCase Case)> cases)
    {
        var wrong = new List<string>();
        var (all, doubted) = (0, 0);
        foreach (var (of, c) in cases)
        {
            all++;
            var reading = new ProcessReading(c.Description, c.Instructions, ReadingEvaluationTests.Names);
            var read = ReadingPlanner.Make(reading);
            var start = reading.Passages.FirstOrDefault(p => p.Act == Act.Start);
            var r = PlanDifference.Compare(c.Plan, c.Start, c.Questions, read?.Plan, start?.Labels ?? [], start?.Who.FirstOrDefault()?.Actor);
            if (read is { Doubts.Count: > 0 } or { Unread.Count: > 0 } || reading.Changes.Any(x => x.Kind == SaidChange.Unread)) doubted++;
            var differs = read is null ? "no plan" : PlanRun.Difference(c.Plan, read.Plan);
            var others = r.Differences.Where(d => d.StartsWith("start", StringComparison.Ordinal) || d.StartsWith("case due", StringComparison.Ordinal) || d.StartsWith("choices", StringComparison.Ordinal)).ToList();
            if (differs is not null || others.Count > 0) wrong.Add($"«{of}»: {c.Description}{string.Concat(c.Instructions.Select(s => "\n  >> " + s))}\n    {string.Join("\n    ", others.Prepend(differs).OfType<string>())}");
        }
        output.WriteLine($"{name}: {all - wrong.Count}/{all} right, {doubted} of them left to a model too");
        Assert.True(all > 0);
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {all} misread\n{string.Join("\n\n", wrong.Take(5))}");
    }
}
