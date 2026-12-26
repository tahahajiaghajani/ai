using Raval.Core.Ai;
using Raval.Core.Resources;

namespace Raval.Modules.Ai.Scheduling;

/// <summary>
/// What the AI scheduler and runtime need from the machine (implemented over <see cref="ResourceGovernor"/>;
/// tests replace it to drive memory pressure and off-peak decisions).
/// </summary>
public interface IAiResources
{
    Pressure Pressure { get; }
    /// <summary>Bulk work may run (off-peak or idle machine, normal memory) — cached, refreshed by <see cref="Refresh"/>.</summary>
    bool BulkMayRun { get; }
    /// <summary>API requests of people in flight right now.</summary>
    int ActiveRequests { get; }
    /// <summary>Free RAM (MB) as last sampled (every 2 s) — for display.</summary>
    long AvailableRamMb { get; }
    /// <summary>Free RAM (MB) read now. A model launch plans with this: right after a llama-server ended (restart,
    /// model switch) the last sample may still count that process's memory as used.</summary>
    long ReadAvailableRamMb();
    Task Refresh(CancellationToken ct = default);
    event Action<Pressure, Pressure>? PressureChanged;
}

internal sealed class GovernorResources : IAiResources, IDisposable
{
    private readonly ResourceGovernor _governor;
    private volatile bool _bulk;

    public GovernorResources(ResourceGovernor governor)
    {
        _governor = governor;
        _governor.PressureChanged += OnChanged;
    }

    public Pressure Pressure => _governor.Pressure;
    public bool BulkMayRun => _bulk;
    public int ActiveRequests => _governor.ActiveRequests;
    public long AvailableRamMb => _governor.Current.AvailableRamMb > 0 ? _governor.Current.AvailableRamMb : Memory.Read().AvailableMb;
    public long ReadAvailableRamMb() => Memory.Read().AvailableMb is > 0 and var now ? now : AvailableRamMb;
    public event Action<Pressure, Pressure>? PressureChanged;

    private void OnChanged(Pressure from, Pressure to) => PressureChanged?.Invoke(from, to);

    public async Task Refresh(CancellationToken ct = default)
    {
        try { _bulk = await _governor.BulkMayRun(); }
        catch { _bulk = false; }
    }

    public void Dispose() => _governor.PressureChanged -= OnChanged;
}

/// <summary>
/// Admission control from memory pressure: under High pressure Background waits; Critical admits only Interactive;
/// Bulk runs only when the governor allows bulk work (off-peak or an idle machine).
/// </summary>
internal static class Admission
{
    public static bool Allows(AiPriority priority, Pressure pressure, bool bulkMayRun) => priority switch
    {
        AiPriority.Interactive => true,
        AiPriority.Standard => pressure != Pressure.Critical,
        AiPriority.Background => pressure == Pressure.Normal,
        _ => pressure == Pressure.Normal && bulkMayRun,
    };
}
