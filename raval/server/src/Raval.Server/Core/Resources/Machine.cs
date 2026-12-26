using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Raval.Core.Resources;

/// <summary>
/// What the firmware and the operating system say about the machine beyond processors and memory: the SMBIOS chassis
/// type, a system battery, whether it is a virtual machine, and the processor's name. Read once at start without extra
/// packages (Windows: the SMBIOS table and the power status from kernel32, the processor's name from the registry;
/// Linux: /sys/class/dmi, /sys/class/power_supply and /proc/cpuinfo). Nothing here throws: what cannot be read stays
/// unknown.
/// </summary>
public sealed record MachineFacts(int? Chassis, bool Battery, bool Virtual, string? CpuName, string? Maker, string? Product)
{
    public static MachineFacts Unknown { get; } = new(null, false, false, null, null, null);

    private static readonly Regex VirtualNames = new(
        @"VMware|VirtualBox|innotek|QEMU|\bKVM\b|Bochs|\bXen\b|HVM domU|Virtual Machine|Parallels|Amazon EC2|Google Compute Engine|OpenStack|Nutanix|BHYVE|Cloud Hypervisor|Alibaba Cloud",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static MachineFacts Detect()
    {
        try
        {
            var facts = OperatingSystem.IsWindows() ? WindowsMachine.Read()
                : OperatingSystem.IsLinux() ? LinuxMachine.Read("/sys", "/proc")
                : Unknown;
            return facts.CpuName is null ? facts with { CpuName = Cpuid.Brand() } : facts;
        }
        catch { return Unknown; }
    }

    /// <summary>The firmware's maker or product name is a hypervisor's (VMware, Hyper-V's "Virtual Machine", KVM …).</summary>
    public static bool IsVirtual(string? maker, string? product) =>
        (maker is not null && VirtualNames.IsMatch(maker)) || (product is not null && VirtualNames.IsMatch(product));
}

/// <summary>The parts of an SMBIOS table the tier decision reads: the chassis type (structure 3), a portable battery
/// (structure 22, which a UPS never adds) and the system's maker and product (structure 1).</summary>
public readonly record struct Smbios(int? Chassis, bool PortableBattery, string? Maker, string? Product)
{
    /// <summary>Walks the structures of a raw SMBIOS table (each a formatted area then its strings, ended by two zero bytes).</summary>
    public static Smbios Parse(ReadOnlySpan<byte> t)
    {
        int? chassis = null;
        var battery = false;
        string? maker = null, product = null;
        var i = 0;
        while (i + 4 <= t.Length)
        {
            var type = t[i];
            var length = t[i + 1];
            if (length < 4 || i + length > t.Length) break;
            var strings = Strings(t, i + length, out var next);
            switch (type)
            {
                case 1 when length >= 6:
                    maker = At(strings, t[i + 4]);
                    product = At(strings, t[i + 5]);
                    break;
                case 3 when length >= 6:
                    chassis ??= t[i + 5] & 0x7F; // bit 7: a chassis lock is present
                    break;
                case 22:
                    battery = true;
                    break;
                case 127:
                    return new(chassis, battery, maker, product);
            }
            i = next;
        }
        return new(chassis, battery, maker, product);
    }

    private static List<string> Strings(ReadOnlySpan<byte> t, int start, out int next)
    {
        var list = new List<string>();
        var j = start;
        if (j + 1 < t.Length && t[j] == 0 && t[j + 1] == 0)
        {
            next = j + 2;
            return list;
        }
        while (j < t.Length)
        {
            var end = t[j..].IndexOf((byte)0);
            if (end < 0) break;
            list.Add(Encoding.ASCII.GetString(t.Slice(j, end)).Trim());
            j += end + 1;
            if (j < t.Length && t[j] == 0)
            {
                next = j + 1;
                return list;
            }
        }
        next = t.Length;
        return list;
    }

    private static string? At(List<string> strings, byte index) =>
        index >= 1 && index <= strings.Count && strings[index - 1].Length > 0 ? strings[index - 1] : null;
}

/// <summary>Linux: DMI and power supplies from sysfs (readable without root), the processor's name from /proc/cpuinfo.</summary>
internal static class LinuxMachine
{
    public static MachineFacts Read(string sys, string proc)
    {
        var dmi = Path.Combine(sys, "class", "dmi", "id");
        int? chassis = int.TryParse(Text(Path.Combine(dmi, "chassis_type")), out var c) ? c : null;
        var maker = Text(Path.Combine(dmi, "sys_vendor"));
        var product = Text(Path.Combine(dmi, "product_name"));
        var battery = false;
        try
        {
            var supplies = Path.Combine(sys, "class", "power_supply");
            if (Directory.Exists(supplies))
                foreach (var d in Directory.EnumerateFileSystemEntries(supplies))
                    // a mouse's or a headset's battery has scope "Device"; the machine's own has none or "System"
                    if (Text(Path.Combine(d, "type")) == "Battery" && Text(Path.Combine(d, "scope")) is not "Device") battery = true;
        }
        catch { }
        string? cpu = null;
        try
        {
            var info = Path.Combine(proc, "cpuinfo");
            if (File.Exists(info))
                cpu = File.ReadLines(info).FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal))?.Split(':', 2)[1].Trim();
        }
        catch { }
        return new(chassis, battery, MachineFacts.IsVirtual(maker, product), string.IsNullOrEmpty(cpu) ? null : cpu, maker, product);
    }

    /// <summary>Display controllers (PCI class 0x03…) from sysfs: vendor, device id and, for amdgpu, video memory.</summary>
    public static List<GpuInfo> Adapters(string sys)
    {
        var list = new List<GpuInfo>();
        var root = Path.Combine(sys, "bus", "pci", "devices");
        if (!Directory.Exists(root)) return list;
        foreach (var d in Directory.EnumerateFileSystemEntries(root).Order(StringComparer.Ordinal))
        {
            var cls = Text(Path.Combine(d, "class"));
            if (cls is null || !cls.StartsWith("0x03", StringComparison.OrdinalIgnoreCase)) continue;
            var vendor = GpuClasses.Vendor(Text(Path.Combine(d, "vendor")));
            var device = Text(Path.Combine(d, "device")) ?? "";
            var vram = long.TryParse(Text(Path.Combine(d, "mem_info_vram_total")), out var bytes) ? bytes / (1024 * 1024) : 0;
            list.Add(new GpuInfo($"{vendor} {device}".Trim(), vendor, vram, 0, "sysfs"));
        }
        return list;
    }

    private static string? Text(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path).Trim() : null; }
        catch { return null; }
    }
}

/// <summary>Windows: the SMBIOS table (GetSystemFirmwareTable 'RSMB'), the power status, the processor's name and the
/// display adapters from the registry.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsMachine
{
    private const uint Rsmb = 0x52534D42; // 'RSMB'

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint provider, uint tableId, [Out] byte[]? buffer, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag;
        public int BatteryLifeTime, BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

    public static MachineFacts Read()
    {
        var smbios = default(Smbios);
        try
        {
            var size = GetSystemFirmwareTable(Rsmb, 0, null, 0);
            if (size > 8)
            {
                var buffer = new byte[size];
                if (GetSystemFirmwareTable(Rsmb, 0, buffer, size) == size)
                {
                    // RawSMBIOSData: calling method, major, minor, DMI revision (one byte each), then the table's length
                    var length = (int)Math.Min(BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(4)), (uint)(buffer.Length - 8));
                    smbios = Smbios.Parse(buffer.AsSpan(8, length));
                }
            }
        }
        catch { }
        var battery = smbios.PortableBattery;
        // 128: no system battery, 255: unknown; a UPS on USB reports itself here too (MachineKind weighs that)
        try { if (GetSystemPowerStatus(out var s) && s.BatteryFlag is not (128 or 255)) battery = true; }
        catch { }
        string? cpu = null;
        try { cpu = (Registry.GetValue(@"HKEY_LOCAL_MACHINE\HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString", null) as string)?.Trim(); }
        catch { }
        return new(smbios.Chassis, battery, MachineFacts.IsVirtual(smbios.Maker, smbios.Product), string.IsNullOrEmpty(cpu) ? null : cpu,
            smbios.Maker, smbios.Product);
    }

    /// <summary>The display adapters of the display class key: name (DriverDesc), vendor (MatchingDeviceId) and video memory.</summary>
    public static List<GpuInfo> Adapters()
    {
        var list = new List<GpuInfo>();
        using var display = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (display is null) return list;
        foreach (var name in display.GetSubKeyNames().Order(StringComparer.Ordinal))
        {
            if (name.Length != 4 || !name.All(char.IsAsciiDigit)) continue;
            try
            {
                using var k = display.OpenSubKey(name);
                if (k?.GetValue("DriverDesc") is not string desc || string.IsNullOrWhiteSpace(desc)) continue;
                var id = k.GetValue("MatchingDeviceId") as string ?? "";
                var ven = Regex.Match(id, "ven_([0-9a-f]{4})", RegexOptions.IgnoreCase);
                var vendor = ven.Success ? GpuClasses.Vendor("0x" + ven.Groups[1].Value)
                    : id.Contains("basicdisplay", StringComparison.OrdinalIgnoreCase) || id.Contains("rdp", StringComparison.OrdinalIgnoreCase) ? "Microsoft"
                    : "unknown";
                long bytes = k.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long q => q,
                    byte[] b when b.Length >= 8 => BinaryPrimitives.ReadInt64LittleEndian(b),
                    _ => 0,
                };
                if (bytes <= 0)
                    bytes = k.GetValue("HardwareInformation.MemorySize") switch
                    {
                        int d => (uint)d,
                        long q => q,
                        byte[] b when b.Length >= 4 => BinaryPrimitives.ReadUInt32LittleEndian(b),
                        _ => 0,
                    };
                list.Add(new GpuInfo(desc.Trim(), vendor, Math.Max(0, bytes) / (1024 * 1024), 0, "registry"));
            }
            catch { }
        }
        return list;
    }
}

/// <summary>The processor's brand string from CPUID (x86), when the operating system did not give the name.</summary>
internal static class Cpuid
{
    public static string? Brand()
    {
        try
        {
            if (!X86Base.IsSupported || (uint)X86Base.CpuId(unchecked((int)0x80000000), 0).Eax < 0x80000004) return null;
            Span<byte> b = stackalloc byte[48];
            for (var k = 0; k < 3; k++)
            {
                var (eax, ebx, ecx, edx) = X86Base.CpuId(unchecked((int)(0x80000002 + k)), 0);
                BinaryPrimitives.WriteInt32LittleEndian(b[(k * 16)..], eax);
                BinaryPrimitives.WriteInt32LittleEndian(b[(k * 16 + 4)..], ebx);
                BinaryPrimitives.WriteInt32LittleEndian(b[(k * 16 + 8)..], ecx);
                BinaryPrimitives.WriteInt32LittleEndian(b[(k * 16 + 12)..], edx);
            }
            var s = Regex.Replace(Encoding.ASCII.GetString(b).Replace("\0", ""), @"\s+", " ").Trim();
            return s.Length == 0 ? null : s;
        }
        catch { return null; }
    }
}

/// <summary>The graphics adapters: NVIDIA's from nvidia-smi (with free memory, which the AI runtime reads), the others
/// from the registry (Windows) or sysfs (Linux) — an NVIDIA adapter there only when nvidia-smi listed none.</summary>
internal static class Graphics
{
    public static List<GpuInfo> Detect()
    {
        var nvidia = NvidiaSmi();
        var others = new List<GpuInfo>();
        try
        {
            if (OperatingSystem.IsWindows()) others = WindowsMachine.Adapters();
            else if (OperatingSystem.IsLinux()) others = LinuxMachine.Adapters("/sys");
        }
        catch { }
        if (nvidia.Count > 0) others.RemoveAll(g => g.Vendor == GpuClasses.Nvidia);
        return [.. nvidia, .. others];
    }

    private static List<GpuInfo> NvidiaSmi()
    {
        var list = new List<GpuInfo>();
        try
        {
            var exe = OperatingSystem.IsWindows() ? "nvidia-smi.exe" : "nvidia-smi";
            var psi = new ProcessStartInfo(exe, "--query-gpu=name,memory.total,memory.free --format=csv,noheader,nounits")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            using var p = Process.Start(psi);
            if (p is null) return list;
            var output = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(5000)) { p.Kill(); return list; }
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split(',').Select(x => x.Trim()).ToArray();
                if (parts.Length >= 3 && long.TryParse(parts[1], out var t) && long.TryParse(parts[2], out var f))
                    list.Add(new GpuInfo(parts[0], GpuClasses.Nvidia, t, f, "nvidia-smi"));
            }
        }
        catch { /* no NVIDIA driver */ }
        return list;
    }
}

/// <summary>A processor's market class from its name: <c>mobile</c> (a laptop's: Intel U/H/P/G…/Y, Core Ultra H/U/V,
/// N-series, AMD U/H/HS/HX, Ryzen AI), <c>desktop</c>, <c>server</c> (Xeon, EPYC …) or <c>unknown</c>.</summary>
public static class CpuClasses
{
    public const string Mobile = "mobile", Desktop = "desktop", Server = "server", Unknown = "unknown";

    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex ServerCpu = new(@"\b(Xeon|EPYC|Opteron|Threadripper|Ampere|Neoverse|Kunpeng|Graviton)\b", Opts);
    private static readonly Regex AlwaysMobile = new(@"\bAtom\b|\bRyzen\s+AI\b|\bRyzen\s+Z\d|Snapdragon|\b[mM]\d?-\dY\d{2}\b", Opts);
    // i7-1165G7, i5-8250U, i9-13980HX, i7-1260P, i7-2630QM, i5-3320M, i7-10510Y, i7-12700K, i5-12400
    private static readonly Regex CoreI = new(@"\bi[3579]-\d{3,5}([A-Z]{0,2})\d?\b", Opts);
    // Core Ultra 7 155H, Core Ultra 9 285K, Core 7 150U, Core 5 120U
    private static readonly Regex CoreSeries = new(@"\bCore(?:\(TM\))?\s+(?:Ultra\s+)?[3579]\s+\d{3}([A-Z]{0,2})\b", Opts);
    // Intel N100, Celeron N4020, Pentium Silver N5000; Celeron/Pentium/Athlon …U
    private static readonly Regex LowPowerMobile = new(@"\b(?:Intel|Celeron|Pentium)\b.*\bN\d{2,4}\b|\b(?:Celeron|Pentium|Athlon)\b.*\b\d{4}U\b|\bAMD\s+\d{4}e\b", RegexOptions.CultureInvariant);
    // Ryzen 7 5800U, Ryzen 9 7945HX, Ryzen 7 PRO 7840U, Ryzen 7 7800X3D, Ryzen 5 5600G
    private static readonly Regex Ryzen = new(@"\bRyzen\s+(?:Threadripper\s+)?\d\s+(?:PRO\s+)?\d{4}([A-Z0-9]{0,4})\b", Opts);

    public static string Of(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Unknown;
        if (ServerCpu.IsMatch(name)) return Server;
        if (AlwaysMobile.IsMatch(name) || LowPowerMobile.IsMatch(name)) return Mobile;
        if (CoreSeries.Match(name) is { Success: true } series)
            return series.Groups[1].Value.ToUpperInvariant() is var s && (s.StartsWith('H') || s.StartsWith('U') || s.StartsWith('V')) ? Mobile : Desktop;
        if (CoreI.Match(name) is { Success: true } core)
        {
            var s = core.Groups[1].Value.ToUpperInvariant();
            return s.StartsWith('U') || s.StartsWith('Y') || s.StartsWith('H') || s.StartsWith('G') || s == "P" || s.Contains('M') ? Mobile : Desktop;
        }
        if (Ryzen.Match(name) is { Success: true } ryzen)
            return ryzen.Groups[1].Value.ToUpperInvariant() is var r && (r.StartsWith('U') || r.StartsWith('H')) ? Mobile : Desktop;
        return Unknown;
    }
}

/// <summary>A graphics adapter's class: <c>mobile</c> (a laptop's: "Laptop GPU", Max-Q, MX, RX …M, Radeon …M, Iris Xe,
/// Arc Graphics), <c>discrete</c>, <c>integrated</c>, <c>server</c> (a server board's management display: ASPEED,
/// Matrox), <c>virtual</c> or <c>unknown</c>.</summary>
public static class GpuClasses
{
    public const string Mobile = "mobile", Discrete = "discrete", Integrated = "integrated", Server = "server", Virtual = "virtual", Unknown = "unknown", None = "none";
    public const string Nvidia = "NVIDIA";

    /// <summary>The strongest first: the machine's class is the first one any of its adapters has.</summary>
    public static readonly string[] Order = [Mobile, Discrete, Integrated, Server, Virtual, Unknown];

    private const RegexOptions Opts = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex MobileName = new(
        @"Laptop GPU|Max-Q|\bMobile\b|\bMX\s?\d{3}\b|\bRX\s?\d{3,4}M\b|\bRadeon(?:\(TM\))?\s+\d{3}M\b|Iris(?:\(R\))?\s+Xe|\bArc(?:\(TM\))?\s+Graphics\b", Opts);
    private static readonly Regex IntelDiscrete = new(@"\bArc(?:\(TM\))?\s+[AB]\d{3}", Opts);

    public static string Of(GpuInfo g)
    {
        switch (g.Vendor)
        {
            case "ASPEED" or "Matrox":
                return Server;
            case "VMware" or "VirtualBox" or "QEMU" or "Red Hat" or "Microsoft" or "Citrix" or "Parallels" or "Cirrus":
                return Virtual;
        }
        if (MobileName.IsMatch(g.Name)) return Mobile;
        return g.Vendor switch
        {
            Nvidia => Discrete,
            "AMD" => g.TotalMb >= 2048 ? Discrete : Integrated,
            "Intel" => IntelDiscrete.IsMatch(g.Name) ? Discrete : Integrated,
            _ => Unknown,
        };
    }

    public static string Summary(IReadOnlyList<GpuInfo> gpus) =>
        gpus.Count == 0 ? None : Order.FirstOrDefault(c => gpus.Any(g => Of(g) == c)) ?? Unknown;

    /// <summary>A PCI vendor id ("0x10de") as a name.</summary>
    public static string Vendor(string? id) => id?.Trim().ToLowerInvariant() switch
    {
        "0x10de" => Nvidia,
        "0x1002" or "0x1022" => "AMD",
        "0x8086" => "Intel",
        "0x1a03" => "ASPEED",
        "0x102b" => "Matrox",
        "0x15ad" => "VMware",
        "0x80ee" => "VirtualBox",
        "0x1234" => "QEMU",
        "0x1af4" => "Red Hat",
        "0x1414" => "Microsoft",
        "0x1013" => "Cirrus",
        "0x5853" => "Citrix",
        "0x1ab8" => "Parallels",
        null or "" => "unknown",
        var other => other,
    };
}

/// <summary>
/// Whether the machine counts as a laptop, and why (in English for the log and <c>raval hw</c>, in Persian for the
/// Operations page). A portable chassis decides; a virtual machine, a server chassis, a server processor or a server
/// board's management display rule it out; otherwise a battery counts only with a laptop's processor or graphics, or
/// when neither the chassis nor the processor is known — a UPS that Windows reports as a battery leaves a desktop or a
/// server what it is.
/// </summary>
public sealed record MachineKind(bool Laptop, string Reason, string Persian)
{
    /// <summary>SMBIOS chassis types of portable machines: portable, laptop, notebook, hand held, sub notebook, tablet,
    /// convertible, detachable.</summary>
    public static readonly int[] PortableChassis = [8, 9, 10, 11, 14, 30, 31, 32];

    /// <summary>Main server chassis, rack mount, multi-system, blade, blade enclosure.</summary>
    public static readonly int[] ServerChassis = [17, 23, 25, 28, 29];

    public static MachineKind Of(HardwareInfo hw)
    {
        if (hw.Virtual) return new(false, "a virtual machine", "ماشین مجازی است.");
        if (hw.Chassis is { } c && PortableChassis.Contains(c))
            return new(true, $"portable chassis ({ChassisName(c)})", $"بدنهٔ دستگاه قابل حمل است ({ChassisPersian(c)}).");
        if (hw.Chassis is { } s && ServerChassis.Contains(s))
            return new(false, $"server chassis ({ChassisName(s)})", $"بدنهٔ دستگاه سرور است ({ChassisPersian(s)}).");
        if (hw.CpuClass == CpuClasses.Server) return new(false, "a server processor", "پردازندهٔ سرور دارد.");
        if (hw.Gpus.Any(g => GpuClasses.Of(g) == GpuClasses.Server))
            return new(false, "a server board's management display", "نمایشگر مدیریتی بُرد سرور دارد.");
        if (!hw.Battery) return new(false, "no battery", "باتری ندارد.");
        if (hw.CpuClass == CpuClasses.Mobile) return new(true, "a battery and a laptop processor", "باتری و پردازندهٔ لپ‌تاپی دارد.");
        if (hw.Gpus.Any(g => GpuClasses.Of(g) == GpuClasses.Mobile))
            return new(true, "a battery and laptop graphics", "باتری و گرافیک لپ‌تاپی دارد.");
        if (hw.Chassis is null or 1 or 2 && hw.CpuClass == CpuClasses.Unknown)
            return new(true, "a battery, with the chassis and the processor unknown", "باتری دارد و نوع بدنه و پردازنده معلوم نیست.");
        return new(false, "a battery with a desktop chassis or processor (a UPS)", "باتری دارد ولی بدنه یا پردازنده‌اش رومیزی است (احتمالاً UPS).");
    }

    public static string ChassisName(int? type) => type switch
    {
        null => "not reported",
        1 => "other", 2 => "unknown", 3 => "desktop", 4 => "low profile desktop", 5 => "pizza box", 6 => "mini tower", 7 => "tower",
        8 => "portable", 9 => "laptop", 10 => "notebook", 11 => "hand held", 12 => "docking station", 13 => "all in one",
        14 => "sub notebook", 15 => "space-saving", 16 => "lunch box", 17 => "main server chassis", 23 => "rack mount",
        24 => "sealed-case PC", 25 => "multi-system chassis", 28 => "blade", 29 => "blade enclosure", 30 => "tablet",
        31 => "convertible", 32 => "detachable", 33 => "IoT gateway", 34 => "embedded PC", 35 => "mini PC", 36 => "stick PC",
        var t => $"type {t}",
    };

    public static string ChassisPersian(int? type) => type switch
    {
        null => "گزارش نشده",
        1 => "دیگر", 2 => "نامعلوم", 3 => "رومیزی", 4 => "رومیزی کم‌ارتفاع", 6 => "مینی‌تاور", 7 => "تاور",
        8 => "قابل حمل", 9 => "لپ‌تاپ", 10 => "نوت‌بوک", 11 => "دستی", 12 => "پایهٔ اتصال لپ‌تاپ", 13 => "همه‌کاره (All-in-One)",
        14 => "نوت‌بوک کوچک", 15 => "کم‌جا", 17 => "سرور", 23 => "رکی", 25 => "چندسیستمی", 28 => "تیغه‌ای (Blade)",
        29 => "محفظهٔ تیغه‌ای", 30 => "تبلت", 31 => "تبدیل‌شونده", 32 => "جداشدنی", 35 => "مینی‌پی‌سی",
        var t => ChassisName(t),
    };
}
