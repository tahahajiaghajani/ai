using System.Runtime.CompilerServices;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Reading;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>What is entered, and as which kind of field (<c>readings/fields.txt</c>): from the words of the label, from what is said beside it, and from the verb —
/// what is uploaded is a file, whatever it is called.</summary>
public class FieldReadingTests
{
    private static readonly Lazy<Dictionary<string, string>> Lines = new(() => Load());

    private static Dictionary<string, string> Load([CallerFilePath] string source = "") =>
        File.ReadAllLines(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(source))!, "readings", "fields.txt"))
            .Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(" = ", 2)).ToDictionary(p => p[0], p => p[1].Trim(), StringComparer.Ordinal);

    public static TheoryData<string> Sentences => [.. Lines.Value.Keys];

    [Theory]
    [MemberData(nameof(Sentences))]
    public void What_is_entered_is_a_field_of_its_kind(string sentence) => Assert.Equal(Lines.Value[sentence], Fields(sentence));

    private static string Fields(string sentence)
    {
        var reading = new ProcessReading($"فرایند نمونه: کارمند موضوع را ثبت می‌کند. {sentence}.", null, ReadingEvaluationTests.Names);
        var added = new List<ReadingForms.Added>();
        var fields = ReadingForms.Make(ReadingPlanner.Make(reading)!, reading, added).SelectMany(f => f.Sections).SelectMany(s => s.Fields)
            .Where(f => !added.Any(a => a.Label == f.Label) && !(f.Label == "موضوع" && !sentence.Contains("موضوع", StringComparison.Ordinal)));
        return string.Join(" | ", fields.Select(Written));
    }

    private static string Written(PlanField f) =>
        $"{f.Label}: {f.Type}{(f.Options.Count > 0 ? $" [{string.Join('/', f.Options)}]" : "")}{(f.Help is { Length: > 0 } help ? $" ({help})" : "")}{(f.Required ? "" : "?")}";
}
