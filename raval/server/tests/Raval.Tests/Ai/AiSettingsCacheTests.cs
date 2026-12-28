using System.Collections.Concurrent;
using Raval.Modules.Ai;

namespace Raval.Tests.Ai;

/// <summary>The AI settings cache under refreshes that overlap (the AI loop refreshes it every second, a save at once):
/// settings read before newer ones were applied never replace them, and a refresh returns only once the newest
/// settings are in use (the scheduler's policy and the router's targets follow them in <see cref="AiSettingsCache.Changed"/>).</summary>
public class AiSettingsCacheTests
{
    private readonly ConcurrentQueue<TaskCompletionSource<AiSettings>> _reads = new();
    private readonly AiSettingsCache _cache;

    public AiSettingsCacheTests() => _cache = new AiSettingsCache(_ =>
    {
        var read = new TaskCompletionSource<AiSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        _reads.Enqueue(read);
        return read.Task;
    });

    /// <summary>The read the oldest refresh not yet answered is waiting for.</summary>
    private TaskCompletionSource<AiSettings> NextRead()
    {
        Assert.True(_reads.TryDequeue(out var read), "no refresh is reading");
        return read;
    }

    [Fact]
    public async Task ARefreshThatReadBeforeASaveDoesNotUndoIt()
    {
        var applied = new List<int>();
        _cache.Changed += () => { lock (applied) applied.Add(_cache.Current.MaxQueue); };

        // the loop's refresh reads the settings; an administrator saves new ones and the save refreshes the cache
        var periodic = _cache.Refresh();
        var periodicRead = NextRead();
        var afterSave = _cache.Refresh();
        NextRead().SetResult(new AiSettings { MaxQueue = 7 });
        await afterSave;
        Assert.Equal(7, _cache.Current.MaxQueue);
        // the loop's read ends last, with what it read before the save: not used
        periodicRead.SetResult(new AiSettings { MaxQueue = 100 });
        await periodic;
        Assert.Equal(7, _cache.Current.MaxQueue);

        // settings applied at once are not undone by a refresh that read before them either
        var late = _cache.Refresh();
        var lateRead = NextRead();
        _cache.Set(new AiSettings { MaxQueue = 9 });
        lateRead.SetResult(new AiSettings { MaxQueue = 7 });
        await late;
        Assert.Equal(9, _cache.Current.MaxQueue);

        // refreshes that end in the order they were asked for: each is used, the later one last
        var first = _cache.Refresh();
        var firstRead = NextRead();
        var second = _cache.Refresh();
        var secondRead = NextRead();
        firstRead.SetResult(new AiSettings { MaxQueue = 12 });
        await first;
        secondRead.SetResult(new AiSettings { MaxQueue = 13 });
        await second;
        Assert.Equal(13, _cache.Current.MaxQueue);
        lock (applied) Assert.Equal([7, 9, 12, 13], applied);
    }

    [Fact]
    public async Task ARefreshReturnsOnlyOnceTheNewestSettingsAreInUse()
    {
        using var release = new ManualResetEventSlim();
        var handingOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // what follows the settings (the scheduler's policy, the router's targets) is held while it takes the newer ones
        _cache.Changed += () =>
        {
            if (_cache.Current.MaxQueue != 11) return;
            handingOn.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(30));
        };
        var older = _cache.Refresh();
        var olderRead = NextRead();
        var newer = _cache.Refresh();
        var newerRead = NextRead();
        try
        {
            newerRead.SetResult(new AiSettings { MaxQueue = 11 });
            await handingOn.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // the older refresh's read ends meanwhile: unused, and it returns only once the newer settings are in use
            // (200 ms in which it would return if it did not wait)
            olderRead.SetResult(new AiSettings { MaxQueue = 5 });
            await Task.Delay(200);
            Assert.False(older.IsCompleted);
            Assert.False(newer.IsCompleted);
        }
        finally { release.Set(); }
        await older;
        await newer;
        Assert.Equal(11, _cache.Current.MaxQueue);
    }
}
