using Raval.Core.Settings;

namespace Raval.Modules.Ai;

/// <summary>The current <see cref="AiSettings"/> for synchronous hot paths (refreshed every second by the AI
/// background loop; <see cref="Changed"/> fires when an administrator saved new settings).</summary>
internal sealed class AiSettingsCache(SettingsService settings)
{
    private volatile AiSettings _current = new();
    private volatile bool _loaded;

    public AiSettings Current => _current;
    public bool Loaded => _loaded;
    public event Action? Changed;

    public async Task Refresh(CancellationToken ct = default)
    {
        AiSettings next;
        try { next = await settings.Get<AiSettings>(ct); }
        catch { return; } // database not reachable for a moment: keep the last settings
        _loaded = true;
        if (ReferenceEquals(next, _current)) return;
        _current = next;
        Changed?.Invoke();
    }

    /// <summary>Tests and admin endpoints: use these settings now.</summary>
    public void Set(AiSettings value)
    {
        _current = value;
        _loaded = true;
        Changed?.Invoke();
    }
}
