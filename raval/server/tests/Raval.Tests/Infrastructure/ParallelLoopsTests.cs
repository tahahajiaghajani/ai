using System.Runtime.CompilerServices;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// No test's parallel loop takes every thread of the process (<see cref="ParallelLoops"/>): each says how many of its
/// bodies run at a time, in the call — <see cref="ParallelLoops"/>' options or <c>new ParallelOptions {
/// MaxDegreeOfParallelism = … }</c>.
/// </summary>
public class ParallelLoopsTests
{
    [Fact]
    public void Every_parallel_loop_of_the_tests_says_how_many_run_at_a_time()
    {
        Assert.Equal(["2: Parallel.ForEach(items, x => Read(x));"], ParallelLoops.Unbounded("var n = 0;\nParallel.ForEach(items, x => Read(x));"));
        Assert.Single(ParallelLoops.Unbounded("Parallel.For(0, 9, Read);"));
        Assert.Single(ParallelLoops.Unbounded("""Parallel.ForEach(new[] { "مبلغ (", "x" }, x => Read(x));"""));
        Assert.Single(ParallelLoops.Unbounded("Parallel.ForEach(items, x => Read(x, new ParallelOptions { MaxDegreeOfParallelism = 2 }));"));
        Assert.Empty(ParallelLoops.Unbounded("Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ => Read());"));
        Assert.Empty(ParallelLoops.Unbounded("Parallel.ForEach(items.Where(x => x.Ok), ParallelLoops.Beside, x =>\n{\n    Read(x, \")\");\n});"));
        Assert.Empty(ParallelLoops.Unbounded("""Parallel.ForEach<string>(new[] { "مبلغ (" }, ParallelLoops.Alone, x => Read(x));"""));
        Assert.Empty(ParallelLoops.Unbounded("// Parallel.ForEach(items, x => Read(x)) was a loop without a bound\nvar s = \"Parallel.For(0, 9, Read)\";"));

        var tests = TestsFolder();
        var files = Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories)
            .Where(f => Path.GetRelativePath(tests, f).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0].ToLowerInvariant() is not ("bin" or "obj"))
            .ToList();
        Assert.Contains(files, f => f.EndsWith("PeopleReadingTests.cs", StringComparison.Ordinal)); // the scan reads the sources
        var unbounded = files.SelectMany(f => ParallelLoops.Unbounded(File.ReadAllText(f)).Select(l => $"{Path.GetRelativePath(tests, f)}:{l}")).ToList();
        Assert.True(unbounded.Count == 0, "parallel loops without a bound: ParallelLoops.Beside beside the other tests, ParallelLoops.Alone in a class of "
                                          + $"the collection «{EveryProcessor.Name}»\n" + string.Join("\n", unbounded));
    }

    private static string TestsFolder([CallerFilePath] string source = "") => Path.GetDirectoryName(Path.GetDirectoryName(source))!;
}
