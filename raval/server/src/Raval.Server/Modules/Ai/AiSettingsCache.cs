using Raval.Core.Settings;

namespace Raval.Modules.Ai;

/// <summary>The current <see cref="AiSettings"/> for synchronous hot paths (refreshed every second by the AI
/// background loop; <see cref="Changed"/> fires when an administrator saved new settings). Refreshes run side by side
/// (the loop, tests) and may end in any order: settings read before a later refresh's (or a <see cref="Set"/>) are
/// never applied after them, so a change once applied stays until a newer one, and when a refresh returns the settings
/// it read, or newer ones, are in use (their <see cref="Changed"/> listeners have run).</summary>
internal sealed class AiSettingsCache
{
    private readonly Func<CancellationToken, Task<AiSettings>> _read;
    private readonly Lock _apply = new();
    /// <summary>Refreshes and sets asked for so far (each takes the next number first), and the number of the one whose
    /// settings are current (under <see cref="_apply"/>).</summary>
    private long _asked;
    private long _applied;
    private volatile AiSettings _current = new();
    private volatile bool _loaded;

    public AiSettingsCache(SettingsService settings) : this(ct => settings.Get<AiSettings>(ct)) { }

    /// <summary>A cache that reads the settings with <paramref name="read"/> (tests decide when a read returns).</summary>
    internal AiSettingsCache(Func<CancellationToken, Task<AiSettings>> read) => _read = read;

    public AiSettings Current => _current;
    public bool Loaded => _loaded;
    /// <summary>New settings are current; listeners run in the step that applies them, one change at a time.</summary>
    public event Action? Changed;

    public async Task Refresh(CancellationToken ct = default)
    {
        var asked = Interlocked.Increment(ref _asked);
        AiSettings next;
        try { next = await _read(ct); }
        catch { return; } // database not reachable for a moment: keep the last settings
        Apply(asked, next);
    }

    /// <summary>Tests and admin endpoints: use these settings now.</summary>
    public void Set(AiSettings value) => Apply(Interlocked.Increment(ref _asked), value);

    private void Apply(long asked, AiSettings next)
    {
        lock (_apply)
        {
            // a refresh asked for later was applied first: these settings are older and stay unused (that refresh's
            // listeners ran inside this lock, so its settings are in use when this one returns)
            if (asked < _applied) return;
            _applied = asked;
            _loaded = true;
            if (ReferenceEquals(next, _current)) return;
            _current = next;
            // the scheduler's policy and the router's targets follow before anyone else applies or returns
            Changed?.Invoke();
        }
    }
}
