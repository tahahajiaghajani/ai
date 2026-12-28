using System.Text.RegularExpressions;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// How a test's own parallel loop runs. A loop without a bound (no options) starts one more worker on every thread the
/// pool has or adds, for as long as it runs, and every other test in the process waits behind its workers for a thread at
/// each step of its own: a connection's answer, a timer, the test server. On CI the 27,280 readings of
/// <c>PeopleReadingTests</c> did so for a minute and a half: every connection the tests beside them opened meanwhile ran out
/// of its fifteen seconds (the fixtures of a class, two restore tests at their start and their end), and PostgreSQL's log
/// fell silent as if the server had stopped, while the server waited for the test host.
/// </summary>
public static class ParallelLoops
{
    /// <summary>A loop that runs beside the rest of the suite: on half the processors.</summary>
    public static ParallelOptions Beside => new() { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) };

    /// <summary>A loop of a class in <see cref="EveryProcessor"/>, which runs alone: on every processor, never a thread more
    /// (a loop without a bound keeps adding threads for as long as it runs).</summary>
    public static ParallelOptions Alone => new() { MaxDegreeOfParallelism = Environment.ProcessorCount };

    /// <summary>The parallel loops of a C# source whose options name no bound, as «line: the call's first line».</summary>
    public static List<string> Unbounded(string source)
    {
        // what comments and literals say is blanked (lines and places kept), so that neither a «(» in a text nor a loop
        // in a comment is read as code
        var code = Regex.Replace(source, """//[^\n]*|/\*[\s\S]*?\*/|@"(?:[^"]|"")*"|"(?:[^"\\\n]|\\.)*"|'(?:[^'\\\n]|\\.)+'""",
            m => Regex.Replace(m.Value, @"[^\n]", " "));
        var lines = source.Split('\n');
        var found = new List<string>();
        foreach (Match m in Regex.Matches(code, @"\bParallel\s*\.\s*For(Each)?\s*(<[^()]*?>)?\s*\("))
        {
            var args = Arguments(code, m.Index + m.Length - 1);
            // the options are an argument before the body (the last one): For(from, to, options, …), ForEach(items, options, …)
            var bounded = args.SkipLast(1).Any(a => Regex.IsMatch(a,
                @"^\s*(parallelOptions\s*:\s*)?(new\s*(ParallelOptions\s*)?(\(\s*\)\s*)?\{[^}]*\bMaxDegreeOfParallelism\b|ParallelLoops\s*\.\s*(Beside|Alone)\b)"));
            if (bounded) continue;
            var line = code[..m.Index].Count(c => c == '\n');
            found.Add($"{line + 1}: {lines[line].Trim()}");
        }
        return found;
    }

    /// <summary>The arguments of the call whose «(» is at <paramref name="open"/>, split where a comma is outside any bracket.</summary>
    private static List<string> Arguments(string code, int open)
    {
        var args = new List<string>();
        var (depth, start) = (0, open + 1);
        for (var i = open; i < code.Length; i++)
        {
            var c = code[i];
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}' && --depth == 0) { args.Add(code[start..i]); return args; }
            else if (c == ',' && depth == 1) { args.Add(code[start..i]); start = i + 1; }
        }
        args.Add(code[start..]);
        return args;
    }
}

/// <summary>
/// Classes whose loops keep every processor busy for a minute or more (thousands of readings of the composer): one class
/// at a time, after every other collection, so that no test waits beside them (<see cref="ParallelLoops"/>).
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EveryProcessor
{
    public const string Name = "every processor: alone, after the others";
}
