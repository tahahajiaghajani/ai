using System.Text.RegularExpressions;
using Raval.Modules.Ai;

namespace Raval.Tests.Ai;

/// <summary>The switches of the AI settings page are exactly the features AI calls are made for: a switch whose key
/// no call sends does nothing, and a feature without a switch can only be stopped with the master switch.</summary>
public class FeatureKeyTests
{
    private static string ServerSource()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var src = Path.Combine(dir.FullName, "src", "Raval.Server");
            if (Directory.Exists(src)) return src;
        }
        throw new DirectoryNotFoundException("server/src/Raval.Server not found above " + AppContext.BaseDirectory);
    }

    private static SortedSet<string> FeaturesCalled()
    {
        var used = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(ServerSource(), "*.cs", SearchOption.AllDirectories))
            foreach (Match m in Regex.Matches(File.ReadAllText(file), @"new AiCaller\([^;]*?,\s*""([a-z_.]+)"""))
                used.Add(m.Groups[1].Value);
        return used;
    }

    [Fact]
    public void EveryFeatureACallIsMadeForHasASwitchAndEverySwitchIsSent()
    {
        var called = FeaturesCalled();
        Assert.Contains("assistant", called);
        var known = AiSettings.KnownFeatures.Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        Assert.Equal([], called.Where(f => !known.Contains(f)).ToArray()); // calls nobody can switch off
        Assert.Equal([], known.Where(f => !called.Contains(f)).ToArray()); // switches that switch nothing
    }

    [Fact]
    public void SwitchesSavedUnderTheirEarlierKeysStillApply()
    {
        var s = new AiSettings { Features = { ["process.summary"] = false, ["process.task"] = false } };
        Assert.False(s.FeatureEnabled("process.case_summary"));
        Assert.False(s.FeatureEnabled("process.ai_task"));
        Assert.True(s.FeatureEnabled("process.generate"));
        s.Features["process.ai_task"] = true; // the current key wins
        Assert.True(s.FeatureEnabled("process.ai_task"));
        s.Features["process"] = false;
        Assert.False(s.FeatureEnabled("process.generate"));
    }
}
