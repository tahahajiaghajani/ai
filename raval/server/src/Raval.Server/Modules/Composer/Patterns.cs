using System.Text.RegularExpressions;

namespace Raval.Modules.Composer;

/// <summary>
/// The composer's patterns made at run time (of a kind's or a label's words, or used once): <see cref="Regex"/>'s own, each with the limit
/// of time of every composer pattern (<see cref="ReadingTime.PatternMs"/>) and not begun past the reading's limit (<see cref="ReadingTime.Check"/>).
/// The composer calls no static <see cref="Regex"/> method of its own (<c>ReadingEvaluationTests</c> sees to it).
/// </summary>
internal static class Patterns
{
    public static Match Match(string input, string pattern, RegexOptions options = RegexOptions.None)
    {
        ReadingTime.Check();
        return Regex.Match(input, pattern, options, ReadingTime.Pattern);
    }

    public static bool IsMatch(string input, string pattern, RegexOptions options = RegexOptions.None)
    {
        ReadingTime.Check();
        return Regex.IsMatch(input, pattern, options, ReadingTime.Pattern);
    }

    public static MatchCollection Matches(string input, string pattern, RegexOptions options = RegexOptions.None)
    {
        ReadingTime.Check();
        return Regex.Matches(input, pattern, options, ReadingTime.Pattern);
    }

    public static string Replace(string input, string pattern, string replacement, RegexOptions options = RegexOptions.None)
    {
        ReadingTime.Check();
        return Regex.Replace(input, pattern, replacement, options, ReadingTime.Pattern);
    }

    public static string Replace(string input, string pattern, MatchEvaluator evaluator, RegexOptions options = RegexOptions.None)
    {
        ReadingTime.Check();
        return Regex.Replace(input, pattern, evaluator, options, ReadingTime.Pattern);
    }

    public static string[] Split(string input, string pattern, RegexOptions options = RegexOptions.None)
    {
        ReadingTime.Check();
        return Regex.Split(input, pattern, options, ReadingTime.Pattern);
    }
}
