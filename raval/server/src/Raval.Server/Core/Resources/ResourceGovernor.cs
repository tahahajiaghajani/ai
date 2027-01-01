using System.Diagnostics;
using Raval.Core.Access;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.App;

namespace Raval.Core.Resources;

public enum Pressure { Normal = 0, High = 1, Critical = 2 }

public sealed record ResourceSnapshot(
    DateTime At,
    double CpuPercent,
    long TotalRamMb,
    long AvailableRamMb,
    double MemoryLoadPercent,
    long ProcessWorkingSetMb,
    long GcHeapMb,
    Pressure Pressure,
    bool OffPeak,
    int ActiveRequests);

[SettingsSection("queue", Perm.ManageQueue)]
public sealed class QueueSettings : IValidatedSettings
{
    /// <summary>Overrides of the per-lane worker count chosen from the hardware profile (lane → workers).</summary>
    public Dictionary<string, int> LaneConcurrency { get; set; } = [];
    /// <summary>Changed only by pausing and resuming a lane (POST /api/admin/queue/lanes/{lane}/pause|resume, audited).</summary>
    [KeptOnSave] public List<string> PausedLanes { get; set; } = [];
    /// <summary>Tehran-time window for bulk work (jobs with negative priority), e.g. 19:00–07:00.</summary>
    public string OffPeakStart { get; set; } = "19:00";
    public string OffPeakEnd { get; set; } = "07:00";
    /// <summary>Under this CPU percent (and normal memory) bulk work may also run during working hours.</summary>
    public int IdleCpuPercent { get; set; } = 35;
    /// <summary>Time limits of one run in minutes, by job kind or by lane (a kind's wins; <see cref="Jobs.JobLimits"/>).</summary>
    public Dictionary<string, int> TimeLimitMinutes { get; set; } = [];
    /// <summary>Most queued jobs one person may have in a lane, of work they ask for (uploads, AI requests, automation runs;
    /// <see cref="Jobs.Backlog"/>); 0 = the hardware profile's.</summary>
    public int MaxQueuedPerOwner { get; set; }
    /// <summary>Most queued jobs in a lane before work people ask for is refused; 0 = the hardware profile's.</summary>
    public int MaxQueuedPerLane { get; set; }

    public const int MinBacklog = 10, MaxBacklog = 1_000_000;

    public Dictionary<string, string[]> Validate()
    {
        var e = new Dictionary<string, string[]>();
        const string range = "بین ۱۰ و ۱٬۰۰۰٬۰۰۰ باشد (خالی = از روی سخت‌افزار).";
        if (MaxQueuedPerOwner != 0 && MaxQueuedPerOwner is < MinBacklog or > MaxBacklog) e["maxQueuedPerOwner"] = ["سقف کارهای در صف هر نفر باید " + range];
        if (MaxQueuedPerLane != 0 && MaxQueuedPerLane is < MinBacklog or > MaxBacklog) e["maxQueuedPerLane"] = ["سقف کارهای در صف هر خط باید " + range];
        if (MaxQueuedPerOwner > 0 && MaxQueuedPerLane > 0 && MaxQueuedPerOwner > MaxQueuedPerLane)
            e["maxQueuedPerOwner"] = ["سقف هر نفر نمی‌تواند از سقف خط بیشتر باشد."];
        var limits = TimeLimitMinutes.Where(x => string.IsNullOrWhiteSpace(x.Key) || x.Value < 1 || x.Value > Jobs.JobLimits.MaxMinutes).Select(x => x.Key).ToList();
        if (limits.Count > 0)
            e["timeLimitMinutes"] = [$"مهلت اجرا باید بین ۱ و {PersianText.ToPersianDigits(Jobs.JobLimits.MaxMinutes.ToString())} دقیقه باشد: {string.Join("، ", limits)}"];
        var lanes = LaneConcurrency.Where(x => x.Value < 0 || x.Value > 64).Select(x => x.Key).ToList();
        if (lanes.Count > 0) e["laneConcurrency"] = [$"کارگر هم‌زمان هر خط باید بین ۱ و ۶۴ باشد: {string.Join("، ", lanes)}"];
        return e;
    }
}

/// <summary>
/// Samples memory and CPU every two seconds and turns them into a pressure level with hysteresis. The job
/// queue and the AI scheduler ask it before admitting work: under High pressure background lanes pause and
/// background AI work waits; under Critical only interactive work and the process engine run.
/// </summary>
public sealed class ResourceGovernor(RavalOptions options, SettingsService settings, ILogger<ResourceGovernor> log) : BackgroundService
{
    private readonly CpuSampler _cpu = new();
    private readonly double[] _cpuWindow = new double[15];
    private int _cpuIdx;
    private int _activeRequests;
    private volatile ResourceSnapshot _last = new(DateTime.UtcNow, 0, 0, 0, 0, 0, 0, Pressure.Normal, false, 0);

    public ResourceSnapshot Current => _last;
    public Pressure Pressure => _last.Pressure;
    public event Action<Pressure, Pressure>? PressureChanged;

    public void RequestStarted() => Interlocked.Increment(ref _activeRequests);
    public void RequestEnded() => Interlocked.Decrement(ref _activeRequests);
    public int ActiveRequests => Volatile.Read(ref _activeRequests);

    /// <summary>Average CPU over the last 30 seconds.</summary>
    public double CpuAverage => _cpuWindow.Average();

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await SampleAsync(); }
            catch (Exception e) { log.LogDebug(e, "resource sample failed"); }
            await Task.Delay(TimeSpan.FromSeconds(2), stop).ContinueWith(_ => { });
        }
    }

    public async Task<ResourceSnapshot> SampleAsync()
    {
        var cpu = _cpu.Sample();
        _cpuWindow[_cpuIdx++ % _cpuWindow.Length] = cpu;
        var (total, avail) = Memory.Read();
        var load = total > 0 ? 100.0 * (total - avail) / total : 0;
        var proc = Process.GetCurrentProcess();
        var prev = _last.Pressure;
        var high = options.Resources.MemoryHighPercent;
        var critical = options.Resources.MemoryCriticalPercent;
        // hysteresis: leave a level only 4 points below its threshold
        var pressure = load >= critical || (prev == Pressure.Critical && load >= critical - 4) ? Pressure.Critical
            : load >= high || (prev >= Pressure.High && load >= high - 4) ? Pressure.High
            : Pressure.Normal;
        var q = await settings.Get<QueueSettings>();
        var snap = new ResourceSnapshot(DateTime.UtcNow, Math.Round(cpu, 1), total, avail, Math.Round(load, 1),
            proc.WorkingSet64 / (1024 * 1024), GC.GetTotalMemory(false) / (1024 * 1024), pressure, InOffPeak(q, DateTime.UtcNow), ActiveRequests);
        _last = snap;
        if (pressure != prev)
        {
            log.LogWarning("resource pressure {From} → {To} (memory load {Load}%, available {Avail} MB)", prev, pressure, snap.MemoryLoadPercent, avail);
            if (pressure > prev) GC.Collect(1, GCCollectionMode.Optimized, false);
            PressureChanged?.Invoke(prev, pressure);
        }
        return snap;
    }

    public static bool InOffPeak(QueueSettings q, DateTime utc)
    {
        if (!TimeOnly.TryParse(q.OffPeakStart, out var s) || !TimeOnly.TryParse(q.OffPeakEnd, out var e)) return false;
        var local = Jalali.ToTehran(utc);
        var t = TimeOnly.FromDateTime(local);
        // Fridays are off-peak all day
        if (local.DayOfWeek == DayOfWeek.Friday) return true;
        return s <= e ? t >= s && t < e : t >= s || t < e;
    }

    /// <summary>May a lane claim work now? Engine and notifications always run; others yield to memory pressure.</summary>
    public bool LaneMayRun(string lane) => (Pressure, lane) switch
    {
        (_, "engine" or "notify") => true,
        (Pressure.Critical, _) => false,
        (Pressure.High, "ingest" or "reports" or "system") => false,
        _ => true,
    };

    /// <summary>Bulk work (negative priority) runs off-peak, or when the machine is idle. The web edition's process is awake
    /// only while it has something to do, so its average says nothing of idleness: there bulk work runs at any hour, one job
    /// at a time while people's requests are in hand (<see cref="Jobs.JobWorker"/>).</summary>
    public async Task<bool> BulkMayRun()
    {
        if (options.Web.Enabled) return Pressure == Pressure.Normal;
        var q = await settings.Get<QueueSettings>();
        return Pressure == Pressure.Normal && (_last.OffPeak || CpuAverage < q.IdleCpuPercent);
    }
}

/// <summary>Counts in-flight requests of signed-in people (the queue yields to them under load).</summary>
public sealed class ActiveRequestMiddleware(RequestDelegate next, ResourceGovernor governor)
{
    public async Task Invoke(HttpContext ctx)
    {
        if (!ctx.Request.Path.StartsWithSegments("/api")) { await next(ctx); return; }
        governor.RequestStarted();
        try { await next(ctx); }
        finally { governor.RequestEnded(); }
    }
}
