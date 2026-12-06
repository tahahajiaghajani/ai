using System.Text;
using System.Text.RegularExpressions;

namespace Raval.Tests.Core;

/// <summary>
/// Rows one transaction or engine run writes share their time (<c>now()</c>, <c>run.Now</c>): the tasks of a
/// multi-instance step, the cases a call activity starts, the documents of one deletion, the reviews of one campaign. A
/// list or pick ordered only by a time left them in whatever order PostgreSQL met them, and read page by page it sorted
/// an early page and a late one differently, so one row showed twice and another never
/// (<c>KartableTests.EveryFolderReadPageByPageShowsEachTaskOnceInItsOrder</c>). Every ORDER BY in the server that ends
/// with a time is followed by a key that tells such rows apart (raval/CLAUDE.md, Database).
/// </summary>
public partial class SqlOrderTests
{
    [Fact]
    public void NoListOrPickEndsItsOrderWithATime()
    {
        var src = ServerSource();
        var built = new[] { "bin", "obj" }.Select(d => Path.Combine(src, d) + Path.DirectorySeparatorChar).ToArray();
        var clauses = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !built.Any(f.StartsWith))
            .SelectMany(f => OrderClauses(Path.GetRelativePath(src, f), File.ReadAllText(f)))
            .ToList();
        var offenders = clauses.Where(c => TimeKey().IsMatch(c.Keys[^1])).Select(c => $"{c.File}:{c.Line}: order by {c.Text}").ToList();
        Assert.True(offenders.Count == 0, "ordered by a time with nothing after it to tell rows of one moment apart (add the id):\n" + string.Join("\n", offenders));
        // the scan reads the server's SQL: the cases list and the timeline's comments are among what it read
        Assert.Contains(clauses, c => c.File.EndsWith("ProcessQueries.cs") && c.Text == "i.started_at desc, i.id desc");
        Assert.Contains(clauses, c => c.File.EndsWith("ProcessQueries.cs") && c.Text == "c.created_at, c.id");
    }

    /// <summary>The scan finds what it is meant to find, and leaves alone what ends with a key after the time.</summary>
    [Fact]
    public void TheScanFindsAnOrderThatEndsWithATime()
    {
        const string code = """
            var a = await db.Rows("select id from x.t where y = @y order by created_at desc limit 20", new { y }, ct);
            var b = await db.Rows($"select id from x.t t where {where} order by t.priority desc, t.due_at limit @size offset @offset", args, ct);
            var c = await db.Rows("select id from x.t order by r.started_at desc, r.id desc limit 1", ct: ct);
            var d = await db.Rows("select (array_agg(s order by at desc, id desc))[1] from x.t order by max(updated_at) desc, 1", ct: ct);
            var e = await db.Rows("select id from x.t order by at nulls last", ct: ct);
            """;
        var clauses = OrderClauses("x.cs", code).ToList();
        Assert.Equal(["created_at desc", "t.priority desc, t.due_at", "r.started_at desc, r.id desc", "at desc, id desc", "max(updated_at) desc, 1", "at nulls last"],
            clauses.Select(c => c.Text));
        Assert.Equal([true, true, false, false, false, true], clauses.Select(c => TimeKey().IsMatch(c.Keys[^1])));
        Assert.Equal([1, 2, 3, 4, 4, 5], clauses.Select(c => c.Line));
    }

    private sealed record Clause(string File, int Line, string Text, string[] Keys);

    /// <summary>Each ORDER BY in the text: its keys up to where the clause ends (LIMIT, OFFSET, a locking clause, the
    /// string's end, a closing parenthesis, the end of the line).</summary>
    private static IEnumerable<Clause> OrderClauses(string file, string text)
    {
        foreach (Match m in OrderBy().Matches(text))
        {
            var sb = new StringBuilder();
            var depth = 0;
            for (var i = m.Index + m.Length; i < text.Length; i++)
            {
                var ch = text[i];
                if (ch == '(') depth++;
                else if (ch == ')')
                {
                    if (depth == 0) break;
                    depth--;
                }
                if (depth == 0 && ClauseEnd().IsMatch(text.AsSpan(i, Math.Min(12, text.Length - i)))) break;
                sb.Append(ch);
            }
            var clause = sb.ToString().Trim();
            var keys = TopLevelComma().Split(clause).Select(k => k.Trim()).ToArray();
            yield return new Clause(file, text.AsSpan(0, m.Index).Count('\n') + 1, clause, keys);
        }
    }

    [GeneratedRegex(@"\border\s+by\s", RegexOptions.IgnoreCase)]
    private static partial Regex OrderBy();

    [GeneratedRegex(@"^(limit\b|offset\b|for\s+(update|share|key|no)\b|union\b|fetch\b|returning\b|""|;|\r|\n)", RegexOptions.IgnoreCase)]
    private static partial Regex ClauseEnd();

    [GeneratedRegex(@",(?![^()]*\))")]
    private static partial Regex TopLevelComma();

    /// <summary>A column holding a time (<c>at</c>, <c>…_at</c>, <c>…_time</c>, <c>…_date</c>, <c>…_on</c>), with its
    /// direction: the last key of an order that leaves rows of one moment unsorted.</summary>
    [GeneratedRegex(@"^(?:[a-z_][a-z0-9_]*\.)?(?:at|time|date|[a-z0-9_]*_(?:at|time|date|on))(?:\s+(?:asc|desc))?(?:\s+nulls\s+(?:first|last))?$", RegexOptions.IgnoreCase)]
    private static partial Regex TimeKey();

    private static string ServerSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var src = Path.Combine(dir.FullName, "src", "Raval.Server");
            if (Directory.Exists(src)) return src;
        }
        throw new DirectoryNotFoundException("server/src/Raval.Server not found above " + AppContext.BaseDirectory);
    }
}
