using Raval.App;
using Raval.Core.Resources;

namespace Raval.Tests.Core;

public class HardwareProfileTests
{
    private static HardwareInfo Machine(long ramMb, int cores) =>
        new("test", "test", cores, Math.Max(1, cores / 2), true, false, ramMb, ramMb / 2, 100_000, []);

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
    }
}
