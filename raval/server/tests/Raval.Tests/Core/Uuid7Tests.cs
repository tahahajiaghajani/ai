using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// Ids keep the order the server made them in (<see cref="Uuid7"/>), so what is read back "order by id" or "order by
/// created_at, id" — jobs due at one moment, the entries one engine run writes into a case's history, the notifications
/// of one transaction — comes back in the order it was written. <see cref="Guid.CreateVersion7()"/> leaves everything
/// after the millisecond random: two ids of one millisecond sorted either way, and a deadline's job and the escalation
/// tied to it (queued together for the same moment) ran in either order.
/// </summary>
public class Uuid7Tests
{
    [Fact]
    public void IdsGrowInTheOrderTheyAreMadeAlsoWithinOneMillisecond()
    {
        var ids = Enumerable.Range(0, 100_000).Select(_ => Uuid7.New()).ToList();
        // most of them share a millisecond with the id before them: that is the case the order must hold in
        var sameMillisecond = ids.Zip(ids.Skip(1)).Count(p => Uuid7.UnixMs(p.First) == Uuid7.UnixMs(p.Second));
        Assert.True(sameMillisecond > ids.Count / 2, $"only {sameMillisecond} of {ids.Count} ids shared a millisecond with the one before");
        for (var i = 1; i < ids.Count; i++)
        {
            Assert.True(ids[i - 1].CompareTo(ids[i]) < 0, $"id {i} ({ids[i]}) is not after id {i - 1} ({ids[i - 1]})");
            // the text form sorts as PostgreSQL sorts uuids (byte by byte)
            Assert.True(string.CompareOrdinal(ids[i - 1].ToString(), ids[i].ToString()) < 0, $"id {i} ({ids[i]}) is not after id {i - 1} ({ids[i - 1]}) as text");
        }
    }

    [Fact]
    public void IdsAreVersion7WithTheTimeTheyWereMadeAt()
    {
        var before = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var ids = Enumerable.Range(0, 1000).Select(_ => Uuid7.New()).ToList();
        var after = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        Assert.All(ids, id =>
        {
            var text = id.ToString();
            Assert.Equal('7', text[14]); // version 7
            Assert.Contains(text[19], "89ab"); // RFC 9562 variant
            // another test making ids at once can move the count into the next milliseconds, never far
            Assert.InRange(Uuid7.UnixMs(id), before, after + 1000);
        });
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void IdsMadeOnManyThreadsAtOnceAreUniqueAndEachThreadsGrow()
    {
        var perThread = Enumerable.Range(0, 8).Select(_ => new List<Guid>(20_000)).ToArray();
        Parallel.For(0, perThread.Length, new ParallelOptions { MaxDegreeOfParallelism = perThread.Length }, t =>
        {
            for (var i = 0; i < 20_000; i++) perThread[t].Add(Uuid7.New());
        });
        Assert.Equal(perThread.Sum(l => l.Count), perThread.SelectMany(l => l).Distinct().Count());
        foreach (var list in perThread)
            for (var i = 1; i < list.Count; i++) Assert.True(list[i - 1].CompareTo(list[i]) < 0);
    }

    [Fact]
    public void TheCountGrowsWithinAMillisecondAndCarriesIntoTheNext()
    {
        const long ms = 1_767_225_600_000; // 2026-01-01
        Assert.Equal(ms << 12, Uuid7.Next(0, ms)); // the first id of a millisecond
        Assert.Equal((ms << 12) | 6, Uuid7.Next((ms << 12) | 5, ms)); // the next one in the same millisecond
        Assert.Equal((ms + 1) << 12, Uuid7.Next((ms << 12) | 5, ms + 1)); // the clock moved on: a new millisecond
        Assert.Equal((ms << 12) | 6, Uuid7.Next((ms << 12) | 5, ms - 3)); // the clock stepped back: still after the last
        Assert.Equal((ms + 1) << 12, Uuid7.Next((ms << 12) | 0xFFF, ms)); // 4096 in one millisecond: the next one's
    }

    /// <summary>PostgreSQL orders the ids as they were made ("order by id" in the queue, a case's history, the lists).</summary>
    [DbFact]
    public async Task PostgreSqlOrdersTheIdsAsTheyWereMade()
    {
        var ids = Enumerable.Range(0, 5000).Select(_ => Uuid7.New()).ToArray();
        var shuffled = ids.OrderBy(_ => Random.Shared.Next()).ToArray();
        await using var c = new NpgsqlConnection(TestDb.ServerConnection);
        await c.OpenAsync();
        var sorted = (await c.QueryAsync<Guid>("select id from unnest(@shuffled) as x(id) order by id", new { shuffled })).ToArray();
        Assert.Equal(ids, sorted);
    }

    /// <summary>Every id the server makes comes from <see cref="Uuid7"/>: one <see cref="Guid.CreateVersion7()"/> would
    /// bring back rows of one millisecond in either order wherever its ids are sorted.</summary>
    [Fact]
    public void TheServerMakesItsIdsWithUuid7()
    {
        var src = ServerSource();
        var own = Path.Combine(src, "Core", "Data", "Uuid7.cs");
        var built = new[] { "bin", "obj" }.Select(d => Path.Combine(src, d) + Path.DirectorySeparatorChar).ToArray();
        var calls = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => f != own && !built.Any(f.StartsWith))
            .Where(f => Regex.IsMatch(File.ReadAllText(f), @"\bGuid\s*\.\s*CreateVersion7\s*\("))
            .Select(f => Path.GetRelativePath(src, f))
            .ToList();
        Assert.True(calls.Count == 0, "Guid.CreateVersion7() in the server (use Uuid7.New()): " + string.Join(", ", calls));
        Assert.Contains("Uuid7.New()", File.ReadAllText(Path.Combine(src, "Core", "Jobs", "Jobs.cs"))); // the scan reads the sources
    }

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
