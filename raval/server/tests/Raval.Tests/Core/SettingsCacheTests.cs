using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Holds a reader of <see cref="HeldReadSettings"/> after it has read the row and before the service caches it.</summary>
public sealed class ReadHold
{
    public ManualResetEventSlim Reached { get; } = new();
    public ManualResetEventSlim Released { get; } = new();

    public void Wait()
    {
        Reached.Set();
        Released.Wait(TimeSpan.FromSeconds(30));
    }
}

/// <summary>A section whose reading can be held at one point: in a reader whose flow carries a <see cref="ReadHold"/>, the
/// setter (called while the row is turned into the section, after the database read) waits until the hold is released.</summary>
[SettingsSection("test_held_read", Perm.ManageSystem)]
public sealed class HeldReadSettings
{
    public static readonly AsyncLocal<ReadHold?> Hold = new();
    private List<string> _items = [];

    public List<string> Items
    {
        get => _items;
        set
        {
            _items = value;
            Hold.Value?.Wait();
        }
    }
}

/// <summary>The settings cache under readers that never stop (the queue's lane loops read their section all the time).</summary>
public class SettingsCacheTests(TestDb database) : IClassFixture<TestDb>
{
    private SettingsService NewService() => new(database.Db, new ServiceCollection().BuildServiceProvider());

    /// <summary>A read of the section that stops after the database read until <c>hold</c> is released.</summary>
    private static async Task<(Task<HeldReadSettings> Read, ReadHold Hold)> HeldRead(SettingsService settings)
    {
        var hold = new ReadHold();
        var read = Task.Run(async () =>
        {
            HeldReadSettings.Hold.Value = hold;
            return await settings.Get<HeldReadSettings>();
        });
        Assert.True(await Task.Run(() => hold.Reached.Wait(TimeSpan.FromSeconds(30))), "the reader did not reach the hold");
        return (read, hold);
    }

    [DbFact]
    public async Task AReadThatASaveOvertookIsNotCached()
    {
        var settings = NewService();
        await settings.Set(new HeldReadSettings { Items = ["old"] }, null);

        // a reader has read the row and is still turning it into the section when a save lands
        var (read, hold) = await HeldRead(settings);
        await settings.Set(new HeldReadSettings { Items = ["new"] }, null);
        hold.Released.Set();

        // the reader answers what it read, but the next reader sees the save
        Assert.Equal(["old"], (await read).Items);
        Assert.Equal(["new"], (await settings.Get<HeldReadSettings>()).Items);
    }

    [DbFact]
    public async Task AnUpdateAfterAnOvertakenReadKeepsTheChangeBeforeIt()
    {
        var settings = NewService();
        await settings.Set(new HeldReadSettings(), null);

        var (read, hold) = await HeldRead(settings);
        await settings.Update<HeldReadSettings>(s => s.Items.Add("a"), null);
        hold.Released.Set();
        await read;
        await settings.Update<HeldReadSettings>(s => s.Items.Add("b"), null);

        Assert.Equal(["a", "b"], (await settings.Get<HeldReadSettings>()).Items);
    }

    [DbFact]
    public async Task ChangesMadeAtTheSameTimeAreAllKept()
    {
        var settings = NewService();
        await settings.Update<QueueSettings>(q => q.PausedLanes.Clear(), null);
        string[] lanes = ["ai", "ingest", "notify", "reports", "system"];
        using var stop = new CancellationTokenSource();
        // readers like the queue's lane loops, which read the section again whenever a lane is paused or resumed
        var readers = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                await settings.Get<QueueSettings>();
                await Task.Yield();
            }
        })).ToList();
        try
        {
            for (var round = 0; round < 20; round++)
            {
                await Task.WhenAll(lanes.Select(l => Task.Run(() => settings.Update<QueueSettings>(q => q.PausedLanes.Add(l), null))));
                Assert.Equal(lanes, (await settings.Get<QueueSettings>()).PausedLanes.Order());
                await Task.WhenAll(lanes.Select(l => Task.Run(() => settings.Update<QueueSettings>(q => q.PausedLanes.Remove(l), null))));
                Assert.Empty((await settings.Get<QueueSettings>()).PausedLanes);
            }
        }
        finally
        {
            stop.Cancel();
            await Task.WhenAll(readers);
        }
    }
}
