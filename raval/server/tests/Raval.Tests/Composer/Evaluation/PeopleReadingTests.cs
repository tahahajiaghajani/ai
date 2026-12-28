using System.Collections.Concurrent;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;
using Raval.Modules.Composer.Reading;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>Who does a step, by any title or office and before any work (<c>readings/people.txt</c>): a title is read whole, and no word of the work with it —
/// also in an organisation that has no such name, where the person is asked who it is. Some 27,000 readings on every processor: alone, after the other tests.</summary>
[Collection(EveryProcessor.Name)]
public class PeopleReadingTests(ITestOutputHelper output)
{
    private static readonly Lazy<(string[] Who, string[] What)> Lists = new(() =>
    {
        var lines = File.ReadAllLines(Path.Combine(ReadingEvaluationTests.Folder(), "people.txt")).Where(l => l.Trim().Length > 0 && l[0] != '#').ToList();
        var at = lines.IndexOf("[what]");
        return ([.. lines[1..at]], [.. lines[(at + 1)..]]);
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Whoever_does_it_is_read_by_their_whole_name(bool known)
    {
        var (who, what) = Lists.Value;
        var wrong = new ConcurrentBag<string>();
        // (where the names are known, one in three: they are found by the directory)
        var said = who.SelectMany(w => what.Select(x => (Who: w, Said: x.Contains("{T}", StringComparison.Ordinal) ? x.Replace("{T}", w, StringComparison.Ordinal) : $"{w} {x}"))).Where((_, i) => !known || i % 3 == 0).ToList();
        Parallel.ForEach(said, ParallelLoops.Alone, x =>
        {
            // (a notice alone is no process: somebody does something after it)
            var after = new[] { "اطلاع", "پیامک", "جریان", "نسخه برای" }.Any(x.Said.Contains) ? " ممیز کل پرونده را می‌بندد." : "";
            var read = ReadingPlanner.Make(new ProcessReading($"کارمند موضوع را ثبت می‌کند. {x.Said}.{after}", null, known ? ReadingEvaluationTests.Names : []));
            var steps = PlanParser.Flatten(read?.Plan.Steps ?? []).Where(s => s.Kind is StepKinds.Task or StepKinds.Approval or StepKinds.Notify).Select(s => s.Kind == StepKinds.Notify ? s.Notice?.To?.Text : s.Actor?.Text).ToList();
            if (steps.Count != (after.Length > 0 ? 2 : 1) || ComposerText.Norm(steps[0]) != ComposerText.Norm(x.Who)) wrong.Add($"«{x.Said}» → {(steps.Count == 0 ? "no step" : string.Join(" + ", steps.Select(s => $"«{s}»")))}");
        });
        var all = said.Count;
        output.WriteLine($"{all - wrong.Count}/{all} read right");
        Assert.True(all > 6_000, $"{all}");
        Assert.True(wrong.IsEmpty, $"{wrong.Count} of {all} misread\n{string.Join("\n", wrong.Order(StringComparer.Ordinal).Take(20))}");
    }
}
