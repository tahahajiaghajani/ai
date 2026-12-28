using Raval.Modules.Composer;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>What a composer pattern may take: none reads a text for longer than the reading's limit of a match, however the text is
/// made (docs/spec/COMPOSER.md §2.1).</summary>
public class PatternLimitTests
{
    /// <summary>Every pattern of the composer has the reading's limit of time (<see cref="ReadingTime.PatternMs"/>), and none is made at
    /// run time without it: the composer calls <see cref="Patterns"/>, never the static methods of Regex, which have none.</summary>
    [Fact]
    public void Every_pattern_has_a_limit_of_time()
    {
        var patterns = ReadingEvaluationTests.Composer();
        Assert.True(patterns.Count > 150, $"{patterns.Count}");
        Assert.All(patterns, x => Assert.True(x.Made.MatchTimeout == ReadingTime.Pattern, $"{x.Name}: {x.Made.MatchTimeout}"));
        var composer = Path.Combine(Server(), "Modules", "Composer");
        var calls = Directory.EnumerateFiles(composer, "*.cs", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "Patterns.cs")
            .SelectMany(f => File.ReadLines(f).Select((line, i) => (File: f, Line: i + 1, Text: line)))
            .Where(x => System.Text.RegularExpressions.Regex.IsMatch(x.Text, @"(?<![\w.])(?:System\.Text\.RegularExpressions\.)?Regex\s*\.\s*(?:Match|IsMatch|Matches|Replace|Split|Count|EnumerateMatches|EnumerateSplits)\s*\("))
            .Select(x => $"{Path.GetRelativePath(composer, x.File)}:{x.Line}").ToList();
        Assert.True(calls.Count == 0, "Regex's static methods in the composer (use Patterns): " + string.Join(", ", calls));
        // (the scan reads the sources)
        Assert.Contains("Patterns.Match(", File.ReadAllText(Path.Combine(composer, "Reading", "WaysText.Times.cs")), StringComparison.Ordinal);
    }

    private static string Server()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var src = Path.Combine(dir.FullName, "src", "Raval.Server");
            if (Directory.Exists(src)) return src;
        }
        throw new DirectoryNotFoundException("server/src/Raval.Server not found above " + AppContext.BaseDirectory);
    }
}
