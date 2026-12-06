using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Raval.App;

namespace Raval.Core.Resources;

/// <summary>A graphics adapter: NVIDIA's from nvidia-smi (with free memory), the others from the registry or sysfs.</summary>
public sealed record GpuInfo(string Name, string Vendor, long TotalMb, long FreeMb, string Source)
{
    /// <summary>mobile, discrete, integrated, server, virtual or unknown (<see cref="GpuClasses"/>).</summary>
    public string Class => GpuClasses.Of(this);
}

public sealed record HardwareInfo(
    string Os,
    string Machine,
    int LogicalCores,
    int PhysicalCores,
    bool Avx2,
    bool Avx512,
    long TotalRamMb,
    long AvailableRamMb,
    long DataDiskFreeMb,
    IReadOnlyList<GpuInfo> Gpus)
{
    /// <summary>SMBIOS chassis type (3 desktop, 9 laptop, 10 notebook, 23 rack mount …); null when the firmware does not say.</summary>
    public int? Chassis { get; init; }

    /// <summary>A system battery (on Windows a UPS on USB reports itself as one too: <see cref="MachineKind"/> weighs that).</summary>
    public bool Battery { get; init; }

    /// <summary>The firmware names a hypervisor (VMware, Hyper-V, KVM …).</summary>
    public bool Virtual { get; init; }

    /// <summary>The processor's name, e.g. "Intel(R) Core(TM) i7-1165G7 @ 2.80GHz".</summary>
    public string? CpuName { get; init; }

    /// <summary>mobile, desktop, server or unknown (<see cref="CpuClasses"/>).</summary>
    public string CpuClass => CpuClasses.Of(CpuName);

    /// <summary>The strongest class among the graphics adapters (<see cref="GpuClasses"/>); none without one.</summary>
    public string GpuClass => GpuClasses.Summary(Gpus);

    /// <summary>Whether this machine is a laptop, and why.</summary>
    public MachineKind Kind => MachineKind.Of(this);

    [JsonIgnore] public bool Laptop => Kind.Laptop;

    public static HardwareInfo Detect(string? dataDir = null)
    {
        var (total, avail) = Memory.Read();
        long diskFree = 0;
        try { if (dataDir is not null) diskFree = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dataDir))!).AvailableFreeSpace / (1024 * 1024); } catch { }
        var facts = MachineFacts.Detect();
        return new HardwareInfo(
            RuntimeInformation.OSDescription,
            Environment.MachineName,
            Environment.ProcessorCount,
            PhysicalCoreCount(),
            System.Runtime.Intrinsics.X86.Avx2.IsSupported,
            System.Runtime.Intrinsics.X86.Avx512F.IsSupported,
            total, avail, diskFree,
            Graphics.Detect())
        {
            Chassis = facts.Chassis,
            Battery = facts.Battery,
            Virtual = facts.Virtual,
            CpuName = facts.CpuName,
        };
    }

    private static int PhysicalCoreCount()
    {
        try
        {
            if (OperatingSystem.IsLinux() && File.Exists("/proc/cpuinfo"))
            {
                var lines = File.ReadAllLines("/proc/cpuinfo");
                var pairs = new HashSet<string>();
                string phys = "0";
                foreach (var l in lines)
                {
                    if (l.StartsWith("physical id", StringComparison.Ordinal)) phys = l.Split(':')[1].Trim();
                    else if (l.StartsWith("core id", StringComparison.Ordinal)) pairs.Add(phys + ":" + l.Split(':')[1].Trim());
                }
                if (pairs.Count > 0) return pairs.Count;
            }
            if (OperatingSystem.IsWindows())
            {
                var n = Windows.PhysicalCores();
                if (n > 0) return n;
            }
        }
        catch { }
        return Math.Max(1, Environment.ProcessorCount / 2);
    }
}

/// <summary>Memory and CPU readings without extra packages (Windows: kernel32, Linux: /proc).</summary>
public static class Memory
{
    public static (long TotalMb, long AvailableMb) Read()
    {
        try
        {
            if (OperatingSystem.IsWindows()) return Windows.Memory();
            if (File.Exists("/proc/meminfo"))
            {
                long total = 0, avail = 0;
                foreach (var l in File.ReadLines("/proc/meminfo"))
                {
                    if (l.StartsWith("MemTotal:", StringComparison.Ordinal)) total = long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024;
                    else if (l.StartsWith("MemAvailable:", StringComparison.Ordinal)) avail = long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024;
                }
                // containers: respect the cgroup limit
                var limit = CgroupLimitMb();
                if (limit > 0 && limit < total)
                {
                    var used = Process.GetCurrentProcess().WorkingSet64 / (1024 * 1024);
                    return (limit, Math.Max(0, Math.Min(avail, limit - used)));
                }
                return (total, avail);
            }
        }
        catch { }
        var gc = GC.GetGCMemoryInfo();
        return (gc.TotalAvailableMemoryBytes / (1024 * 1024), (gc.TotalAvailableMemoryBytes - gc.MemoryLoadBytes) / (1024 * 1024));
    }

    private static long CgroupLimitMb()
    {
        try
        {
            if (File.Exists("/sys/fs/cgroup/memory.max"))
            {
                var s = File.ReadAllText("/sys/fs/cgroup/memory.max").Trim();
                if (s != "max" && long.TryParse(s, out var b)) return b / (1024 * 1024);
            }
        }
        catch { }
        return 0;
    }
}

internal static class Windows
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength; public uint dwMemoryLoad; public ulong ullTotalPhys; public ulong ullAvailPhys;
        public ulong ullTotalPageFile; public ulong ullAvailPageFile; public ulong ullTotalVirtual; public ulong ullAvailVirtual; public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationship, IntPtr buffer, ref uint length);

    public static (long, long) Memory()
    {
        var m = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (!GlobalMemoryStatusEx(ref m)) return (0, 0);
        return ((long)(m.ullTotalPhys / (1024 * 1024)), (long)(m.ullAvailPhys / (1024 * 1024)));
    }

    public static (long Idle, long Total)? CpuTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return null;
        return (idle, kernel + user); // kernel time includes idle
    }

    public static int PhysicalCores()
    {
        uint len = 0;
        GetLogicalProcessorInformationEx(0 /* RelationProcessorCore */, IntPtr.Zero, ref len);
        if (len == 0) return 0;
        var buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (!GetLogicalProcessorInformationEx(0, buf, ref len)) return 0;
            int count = 0, offset = 0;
            while (offset < len)
            {
                var size = Marshal.ReadInt32(buf, offset + 4);
                count++;
                offset += size;
            }
            return count;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }
}

/// <summary>System CPU usage between two samples.</summary>
public sealed class CpuSampler
{
    private (long Idle, long Total)? _last;

    public double Sample()
    {
        (long Idle, long Total)? now = null;
        if (OperatingSystem.IsWindows()) now = Windows.CpuTimes();
        else if (File.Exists("/proc/stat"))
        {
            var parts = File.ReadLines("/proc/stat").First().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(long.Parse).ToArray();
            var idle = parts[3] + (parts.Length > 4 ? parts[4] : 0);
            now = (idle, parts.Sum());
        }
        if (now is null) return 0;
        var prev = _last;
        _last = now;
        if (prev is null) return 0;
        var dt = now.Value.Total - prev.Value.Total;
        var di = now.Value.Idle - prev.Value.Idle;
        return dt <= 0 ? 0 : Math.Clamp(100.0 * (dt - di) / dt, 0, 100);
    }
}

/// <summary>
/// Sizing decided once at start from the hardware (overridable in raval.json resources.profile): database pool,
/// worker counts per queue lane, AI parallel slots and context size, and the default local model tier.
/// </summary>
public sealed record HardwareProfile(
    string Tier,
    int DbPoolSize,
    IReadOnlyDictionary<string, int> LaneConcurrency,
    int AiSlots,
    int AiContext,
    int AiThreads,
    string ModelTier,
    HardwareInfo Hardware)
{
    public static readonly string[] Tiers = ["laptop", "small", "medium", "large", "xlarge"];

    /// <summary>The values of resources.profile: auto (from the hardware; a laptop gets the laptop tier), server (from
    /// memory and processors only, for a machine that serves others even when it looks like a laptop) or a tier.</summary>
    public static readonly string[] Choices = ["auto", "server", .. Tiers];

    /// <summary>The resources.profile this sizing was made from: auto, server or a tier (anything else counts as auto).</summary>
    public string Configured { get; init; } = "auto";

    /// <summary>A resources.profile value as one of <see cref="Choices"/> (unknown or empty: auto).</summary>
    public static string Choice(string? value) =>
        value?.Trim().ToLowerInvariant() is { } v && Choices.Contains(v) ? v : "auto";

    public static HardwareProfile From(HardwareInfo hw, RavalOptions options)
    {
        var configured = Choice(options.Resources.Profile);
        var tier = Tiers.Contains(configured) ? configured : Classify(hw, server: configured == "server");
        // keep cores for PostgreSQL and the web server: llama.cpp threads = physical cores minus a reserve; on a laptop in
        // the laptop tier half of them, so the person working on it keeps a responsive machine while the model answers
        var aiThreads = tier == "laptop" && hw.Laptop
            ? Math.Max(2, hw.PhysicalCores / 2)
            : Math.Max(2, hw.PhysicalCores - (hw.PhysicalCores >= 16 ? 4 : hw.PhysicalCores >= 8 ? 2 : 1));
        HardwareProfile sized = tier switch
        {
            // the engine lane's jobs are short database work, but timers, SLA, continuations, automation runs and connector
            // calls share its workers: two were too few on a 4-core VM at peak (automations 30-40 s behind)
            "laptop" => new(tier, 12, Lanes(4, 1, 1, 2, 1, 1), 1, 4096, aiThreads, "lite", hw),
            "small" => new(tier, 20, Lanes(4, 2, 1, 2, 1, 1), 2, 8192, aiThreads, "standard", hw),
            "medium" => new(tier, 30, Lanes(6, 3, 2, 3, 2, 2), 4, 16384, aiThreads, "standard", hw),
            "large" => new(tier, 50, Lanes(8, 4, 3, 4, 3, 2), 6, 32768, aiThreads, "large", hw),
            _ => new("xlarge", 80, Lanes(12, 6, 4, 4, 4, 2), 8, 65536, aiThreads, "large", hw),
        };
        return sized with { Configured = configured };
    }

    /// <summary>Most queued jobs one person may have in a lane, of work they ask for (the queue settings' cap overrides it;
    /// <see cref="Jobs.Backlog"/>).</summary>
    public int BacklogPerOwner => Tier switch { "laptop" => 500, "small" => 1_000, "medium" => 2_000, "large" => 5_000, _ => 10_000 };

    /// <summary>Most queued jobs in a lane before work people ask for is refused (the queue settings' cap overrides it).</summary>
    public int BacklogPerLane => Tier switch { "laptop" => 5_000, "small" => 10_000, "medium" => 20_000, "large" => 50_000, _ => 100_000 };

    /// <summary>Heavy requests (exports, imports, report runs) served at once; more wait in a short line (<see cref="HeavyWork"/>).</summary>
    public int HeavyRequests => Tier switch { "laptop" => 2, "small" => 3, "medium" => 4, "large" => 6, _ => 8 };

    /// <summary>The sizing in one line (logged at start-up): tier and how it was chosen, machine, database pool, lane workers, AI slots.</summary>
    public string Describe() =>
        $"hardware profile {Tier} ({Source}; {Hardware.LogicalCores} cores, {Hardware.TotalRamMb / 1024.0:0.#} GB RAM, laptop: " +
        $"{(Hardware.Laptop ? "yes" : "no")}, {Hardware.Kind.Reason}): database pool {DbPoolSize}, " +
        $"lane workers {string.Join(", ", LaneConcurrency.Select(l => $"{l.Key} {l.Value}"))}, AI slots {AiSlots}, context {AiContext}, " +
        $"threads {AiThreads}, model tier {ModelTier}";

    /// <summary>How the tier was chosen, in words: resources.profile's tier, or what auto or server gave on this hardware.</summary>
    public string Source => Configured switch
    {
        _ when Tiers.Contains(Configured) => "set in resources.profile",
        "auto" when Hardware.Laptop => "auto: a laptop",
        "auto" => $"auto from {Hardware.LogicalCores} logical processors and {Gb(Hardware.TotalRamMb)} GB of memory",
        _ => $"server: from {Hardware.LogicalCores} logical processors and {Gb(Hardware.TotalRamMb)} GB of memory, whatever the chassis and battery",
    };

    /// <summary><see cref="Source"/> in Persian (the Operations page).</summary>
    public string SourcePersian => Configured switch
    {
        _ when Tiers.Contains(Configured) => "در raval.json (resources.profile) تعیین شده است.",
        "auto" when Hardware.Laptop => "خودکار: این دستگاه لپ‌تاپ است.",
        "auto" => $"خودکار، از روی {Fa(Hardware.LogicalCores)} پردازندهٔ منطقی و {Fa(Gb(Hardware.TotalRamMb))} گیگابایت حافظه.",
        _ => $"سرور: از روی {Fa(Hardware.LogicalCores)} پردازندهٔ منطقی و {Fa(Gb(Hardware.TotalRamMb))} گیگابایت حافظه، بی‌توجه به بدنه و باتری.",
    };

    private static string Gb(long mb) => (mb / 1024.0).ToString("0.#", CultureInfo.InvariantCulture);

    private static string Fa(object n) => Persian.PersianText.ToPersianDigits(Convert.ToString(n, CultureInfo.InvariantCulture)!.Replace('.', '٫'));

    /// <summary>
    /// The tier of this hardware: a laptop (<see cref="HardwareInfo.Kind"/>) gets the laptop tier — one AI slot, a 4096
    /// context and the lite model keep it responsive — unless <paramref name="server"/>; any other machine one by memory
    /// and logical processors.
    /// </summary>
    public static string Classify(HardwareInfo hw, bool server = false)
    {
        if (!server && hw.Laptop) return "laptop";
        var ram = hw.TotalRamMb / 1024.0;
        if (ram < 12 || hw.LogicalCores <= 4) return "laptop";
        if (ram < 24 || hw.LogicalCores <= 8) return "small";
        if (ram < 48) return "medium";
        if (ram < 96) return "large";
        return "xlarge";
    }

    private static Dictionary<string, int> Lanes(int engine, int ai, int ingest, int notify, int reports, int system) => new()
    {
        ["engine"] = engine, ["ai"] = ai, ["ingest"] = ingest, ["notify"] = notify, ["reports"] = reports, ["system"] = system,
    };
}
