using Raval.Modules.Composer.Reading;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>What a grammar of ordinary wordings says (<see cref="GrammarTexts"/>) is read as it was meant: every text, not most of
/// them — a wording that is misread beside one lead or under one condition is a rule that is wrong.</summary>
public class GrammarReadingTests(ITestOutputHelper output)
{
    public static TheoryData<string, int> Grammars => new() { { "in order", 1 }, { "in order", 2 }, { "structures", 1 }, { "structures", 2 }, { "ladders", 1 }, { "ladders", 2 }, { "instructions", 1 }, { "instructions", 2 } };

    [Theory]
    [MemberData(nameof(Grammars))]
    public void Every_text_is_read_as_it_was_put_together(string grammar, int seed)
    {
        const int count = 400;
        var texts = new GrammarTexts(seed);
        var wrong = new List<string>();
        var doubted = 0;
        for (var i = 0; i < count; i++)
        {
            var c = grammar switch { "in order" => texts.InOrder(), "structures" => texts.Structured(), "ladders" => texts.Ladder(), _ => texts.Instructed() };
            var reading = new ProcessReading(c.Description, c.Instructions, ReadingEvaluationTests.Names);
            var read = ReadingPlanner.Make(reading);
            var start = reading.Passages.FirstOrDefault(p => p.Act == Act.Start);
            var r = PlanDifference.Compare(c.Plan, c.Start, c.Questions, read?.Plan, start?.Labels ?? [], start?.Who.FirstOrDefault()?.Actor);
            if (read is { Doubts.Count: > 0 } or { Unread.Count: > 0 } || reading.Changes.Any(x => x.Kind == SaidChange.Unread)) doubted++;
            // (whatever its shape, it must do the same for every case)
            var differs = read is null ? "no plan" : PlanRun.Difference(c.Plan, read.Plan);
            var others = r.Differences.Where(d => d.StartsWith("start", StringComparison.Ordinal) || d.StartsWith("case due", StringComparison.Ordinal) || d.StartsWith("choices", StringComparison.Ordinal)).ToList();
            if (differs is not null || others.Count > 0) wrong.Add($"{c.Description}{string.Concat(c.Instructions.Select(s => "\n  >> " + s))}\n    {string.Join("\n    ", others.Prepend(differs).OfType<string>())}");
        }
        output.WriteLine($"{grammar} {seed}: {count - wrong.Count}/{count} right, {doubted} of them left to a model too");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {count} misread\n{string.Join("\n\n", wrong.Take(5))}");
    }
}
