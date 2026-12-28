using Raval.App;
using Raval.Core.Resources;

namespace Raval.Tests.Core;

public class HardwareProfileTests
{
    private static HardwareInfo Machine(long ramMb, int cores) =>
        new("test", "test", cores, Math.Max(1, cores / 2), true, false, ramMb, ramMb / 2, 100_000, []);

    /// <summary>A notebook: the SMBIOS chassis says so (the laptop flag of the tier decision).</summary>
    private static HardwareInfo Laptop(long ramMb, int cores) => Machine(ramMb, cores) with { Chassis = 10, Battery = true };

    [Fact]
    public void AFourCoreBankVmKeepsEngineWorkersForTimersNextToAutomationsAndConnectors()
    {
        // 4 vCPU / 16 GB is a common VM size in a bank: the laptop tier by cores (RAM adds no CPU), with the database pool of
        // 12 (enough once no transaction waits for a second connection) — but the engine lane, where timers, SLA,
        // continuations, automations and connector calls share their workers, needs more than two of them at peak
        var p = HardwareProfile.From(Machine(16_384, 4), new RavalOptions());
        Assert.Equal("laptop", p.Tier);
        Assert.Equal(12, p.DbPoolSize);
        Assert.True(p.LaneConcurrency["engine"] >= 4, $"engine workers {p.LaneConcurrency["engine"]}");
        // all lanes busy at once still leave pooled connections for people's requests
        Assert.True(p.LaneConcurrency.Values.Sum() <= p.DbPoolSize - 2, $"{p.LaneConcurrency.Values.Sum()} workers on a pool of {p.DbPoolSize}");
        foreach (var tier in HardwareProfile.Tiers)
        {
            var t = HardwareProfile.From(Machine(16_384, 4), new RavalOptions { Resources = { Profile = tier } });
            Assert.True(t.LaneConcurrency.Values.Sum() <= t.DbPoolSize - 2, tier);
        }
    }

    [Fact]
    public void TheProfileIsDescribedInOneLine()
    {
        var line = HardwareProfile.From(Machine(16_384, 4), new RavalOptions()).Describe();
        Assert.Contains("laptop", line);
        Assert.Contains("pool 12", line);
        Assert.Contains("engine 4", line);
        Assert.Contains("4 cores", line);
        Assert.Contains("auto from 4 logical processors and 16 GB of memory", line);
        Assert.Contains("laptop: no, no battery", line);
    }

    public static TheoryData<int, int, string> Grid() => new()
    {
        // threads, GB, tier — 4 logical processors or under 12 GB is the laptop tier on any machine
        { 4, 8, "laptop" }, { 4, 16, "laptop" }, { 4, 32, "laptop" }, { 4, 64, "laptop" },
        { 8, 8, "laptop" }, { 8, 16, "small" }, { 8, 32, "small" }, { 8, 64, "small" },
        { 16, 8, "laptop" }, { 16, 16, "small" }, { 16, 32, "medium" }, { 16, 64, "large" },
        { 32, 8, "laptop" }, { 32, 16, "small" }, { 32, 32, "medium" }, { 32, 64, "large" },
    };

    [Theory]
    [MemberData(nameof(Grid))]
    public void AMachineIsSizedByMemoryAndProcessorsAndALaptopGetsTheLaptopTier(int threads, int gb, string tier)
    {
        Assert.Equal(tier, HardwareProfile.Classify(Machine(gb * 1024L, threads)));
        // the same machine as a laptop: one AI slot, a 4096 context and the lite model, whatever its size …
        var laptop = Laptop(gb * 1024L, threads);
        Assert.Equal("laptop", HardwareProfile.Classify(laptop));
        var p = HardwareProfile.From(laptop, new RavalOptions());
        Assert.Equal(("laptop", 1, 4096, "lite"), (p.Tier, p.AiSlots, p.AiContext, p.ModelTier));
        // … and half of its cores for the model, so the person working on it keeps a responsive machine
        Assert.Equal(Math.Max(2, laptop.PhysicalCores / 2), p.AiThreads);
        // "server" sizes it by memory and processors as any other machine; a tier in resources.profile wins
        Assert.Equal(tier, HardwareProfile.From(laptop, new RavalOptions { Resources = { Profile = "server" } }).Tier);
        Assert.Equal("large", HardwareProfile.From(laptop, new RavalOptions { Resources = { Profile = "large" } }).Tier);
    }

    [Theory]
    [InlineData(16, 12_287, "laptop")] // under 12 GB
    [InlineData(16, 12_288, "small")]
    [InlineData(16, 24_575, "small")]  // under 24 GB
    [InlineData(16, 24_576, "medium")]
    [InlineData(16, 49_151, "medium")] // under 48 GB
    [InlineData(16, 49_152, "large")]
    [InlineData(16, 98_303, "large")]  // under 96 GB
    [InlineData(16, 98_304, "xlarge")]
    [InlineData(5, 98_304, "small")]   // 5 to 8 logical processors: small whatever the memory
    [InlineData(8, 98_304, "small")]
    [InlineData(9, 98_304, "xlarge")]
    public void TheTiersChangeAtTheirBoundaries(int threads, long ramMb, string tier) =>
        Assert.Equal(tier, HardwareProfile.Classify(Machine(ramMb, threads)));

    [Fact]
    public void ThePlacesThatServeOthersKeepTheirSizeAndTheChoiceIsRecorded()
    {
        var server = Machine(65_536, 32);
        var p = HardwareProfile.From(server, new RavalOptions());
        Assert.Equal(("large", "auto"), (p.Tier, p.Configured));
        // threads on a server: physical cores minus a reserve for PostgreSQL and the web server
        Assert.Equal(12, p.AiThreads);
        // case and spaces do not matter; anything unknown counts as auto
        Assert.Equal("server", HardwareProfile.From(server, new RavalOptions { Resources = { Profile = " Server " } }).Configured);
        Assert.Equal("auto", HardwareProfile.From(server, new RavalOptions { Resources = { Profile = "huge" } }).Configured);
        Assert.Equal("large", HardwareProfile.From(server, new RavalOptions { Resources = { Profile = "huge" } }).Tier);
        // the reason in words, for raval hw and the Operations page
        var laptop = HardwareProfile.From(Laptop(32_768, 16), new RavalOptions());
        Assert.Equal("auto: a laptop", laptop.Source);
        Assert.Contains("لپ‌تاپ", laptop.SourcePersian);
        Assert.Equal("set in resources.profile", HardwareProfile.From(server, new RavalOptions { Resources = { Profile = "small" } }).Source);
        Assert.StartsWith("server: from 16 logical processors and 32 GB", HardwareProfile.From(laptop.Hardware, new RavalOptions { Resources = { Profile = "server" } }).Source);
        Assert.Equal("auto", HardwareProfile.Choice(null));
        Assert.Equal(["auto", "server", "laptop", "small", "medium", "large", "xlarge"], HardwareProfile.Choices);
    }
}
