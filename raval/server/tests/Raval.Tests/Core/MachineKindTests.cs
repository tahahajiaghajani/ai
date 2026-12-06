using System.Text;
using Raval.Core.Resources;

namespace Raval.Tests.Core;

/// <summary>What the tier decision reads beyond processors and memory: the SMBIOS table, sysfs, the processor's and the
/// graphics' names, and the rule that makes a machine a laptop.</summary>
public class MachineKindTests
{
    private static byte[] Structure(byte type, byte[] formatted, params string[] strings)
    {
        var bytes = new List<byte> { type, (byte)(4 + formatted.Length), 0x34, 0x12 };
        bytes.AddRange(formatted);
        if (strings.Length == 0) bytes.AddRange([0, 0]);
        else
        {
            foreach (var s in strings) bytes.AddRange([.. Encoding.ASCII.GetBytes(s), 0]);
            bytes.Add(0);
        }
        return [.. bytes];
    }

    private static byte[] Table(params byte[][] structures) => [.. structures.SelectMany(s => s), .. Structure(127, [])];

    [Fact]
    public void TheSmbiosTableGivesTheChassisTheBatteryAndTheMaker()
    {
        // a notebook: system (1), enclosure (3) with the lock bit set, a portable battery (22)
        var laptop = Smbios.Parse(Table(
            Structure(1, [1, 2, 0, 0], "LENOVO", "20XW0026GE"),
            Structure(3, [1, 0x80 | 10, 0, 0, 0], "LENOVO"),
            Structure(22, [1, 2, 3, 4, 5, 6], "Front", "LGC", "5B10W13930")));
        Assert.Equal(new Smbios(10, true, "LENOVO", "20XW0026GE"), laptop);

        // a rack server with a structure that carries no strings in between
        var server = Smbios.Parse(Table(
            Structure(0, [0, 0, 0, 0]),
            Structure(1, [1, 2, 0, 0], "Dell Inc.", "PowerEdge R750"),
            Structure(3, [1, 23, 0, 0, 0], "Dell Inc.")));
        Assert.Equal(new Smbios(23, false, "Dell Inc.", "PowerEdge R750"), server);

        // Hyper-V names itself; a cut table gives what it has without throwing
        var vm = Smbios.Parse(Table(Structure(1, [1, 2, 0, 0], "Microsoft Corporation", "Virtual Machine"), Structure(3, [1, 3, 0, 0, 0], "Microsoft Corporation")));
        Assert.True(MachineFacts.IsVirtual(vm.Maker, vm.Product));
        Assert.False(MachineFacts.IsVirtual("Microsoft Corporation", "Surface Laptop 5"));
        var cut = Table(Structure(3, [1, 9, 0, 0, 0], "HP"), Structure(1, [1, 2, 0, 0], "HP", "EliteBook"));
        Assert.Equal(9, Smbios.Parse(cut.AsSpan(0, cut.Length - 12)).Chassis);
        Assert.Equal(default(Smbios), Smbios.Parse([]));
    }

    [Raval.Tests.Ai.UnixFact("the sysfs tree it builds names PCI devices with «:», which a Windows path cannot hold")]
    public void LinuxReadsTheChassisTheMachinesOwnBatteryAndTheProcessorFromSysfs()
    {
        var root = Path.Combine(Path.GetTempPath(), "raval-sys-" + Guid.NewGuid().ToString("N"));
        try
        {
            void Put(string path, string text)
            {
                var full = Path.Combine(root, path);
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, text);
            }
            Put("sys/class/dmi/id/chassis_type", "9\n");
            Put("sys/class/dmi/id/sys_vendor", "HP\n");
            Put("sys/class/dmi/id/product_name", "HP EliteBook 840 G8 Notebook PC\n");
            Put("sys/class/power_supply/AC/type", "Mains\n");
            // a wireless mouse's battery is the mouse's, not the machine's
            Put("sys/class/power_supply/hidpp_battery_0/type", "Battery\n");
            Put("sys/class/power_supply/hidpp_battery_0/scope", "Device\n");
            Put("proc/cpuinfo", "processor\t: 0\nvendor_id\t: GenuineIntel\nmodel name\t: 11th Gen Intel(R) Core(TM) i5-1145G7 @ 2.60GHz\n");
            Put("sys/bus/pci/devices/0000:00:02.0/class", "0x030000\n");
            Put("sys/bus/pci/devices/0000:00:02.0/vendor", "0x8086\n");
            Put("sys/bus/pci/devices/0000:00:02.0/device", "0x9a49\n");
            Put("sys/bus/pci/devices/0000:01:00.0/class", "0x030200\n");
            Put("sys/bus/pci/devices/0000:01:00.0/vendor", "0x10de\n");
            Put("sys/bus/pci/devices/0000:01:00.0/device", "0x25a2\n");
            Put("sys/bus/pci/devices/0000:03:00.0/class", "0x020000\n"); // a network card
            Put("sys/bus/pci/devices/0000:03:00.0/vendor", "0x8086\n");

            var sys = Path.Combine(root, "sys");
            var proc = Path.Combine(root, "proc");
            var facts = LinuxMachine.Read(sys, proc);
            Assert.Equal(new MachineFacts(9, false, false, "11th Gen Intel(R) Core(TM) i5-1145G7 @ 2.60GHz", "HP", "HP EliteBook 840 G8 Notebook PC"), facts);

            Put("sys/class/power_supply/BAT0/type", "Battery\n");
            Assert.True(LinuxMachine.Read(sys, proc).Battery);

            var gpus = LinuxMachine.Adapters(sys);
            Assert.Equal(new[] { ("Intel", GpuClasses.Integrated), ("NVIDIA", GpuClasses.Discrete) }, gpus.Select(g => (g.Vendor, g.Class)));
            Assert.Equal(MachineFacts.Unknown, LinuxMachine.Read(Path.Combine(root, "none"), Path.Combine(root, "none")));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Theory]
    [InlineData("Intel(R) Core(TM) i7-1165G7 @ 2.80GHz", "mobile")]
    [InlineData("Intel(R) Core(TM) i5-8250U CPU @ 1.60GHz", "mobile")]
    [InlineData("13th Gen Intel(R) Core(TM) i9-13980HX", "mobile")]
    [InlineData("12th Gen Intel(R) Core(TM) i7-1260P", "mobile")]
    [InlineData("Intel(R) Core(TM) i7-2630QM CPU @ 2.00GHz", "mobile")]
    [InlineData("Intel(R) Core(TM) m3-7Y30 CPU @ 1.00GHz", "mobile")]
    [InlineData("Intel(R) Core(TM) Ultra 7 155H", "mobile")]
    [InlineData("Intel(R) Core(TM) Ultra 7 258V", "mobile")]
    [InlineData("Intel(R) Core(TM) 7 150U", "mobile")]
    [InlineData("Intel(R) N100", "mobile")]
    [InlineData("Intel(R) Celeron(R) N4020 CPU @ 1.10GHz", "mobile")]
    [InlineData("AMD Ryzen 7 5800U with Radeon Graphics", "mobile")]
    [InlineData("AMD Ryzen 9 7945HX with Radeon Graphics", "mobile")]
    [InlineData("AMD Ryzen 7 PRO 7840U w/ Radeon 780M Graphics", "mobile")]
    [InlineData("AMD Ryzen AI 9 HX 370 w/ Radeon 890M", "mobile")]
    [InlineData("12th Gen Intel(R) Core(TM) i7-12700K", "desktop")]
    [InlineData("12th Gen Intel(R) Core(TM) i5-12400", "desktop")]
    [InlineData("Intel(R) Core(TM) i7-9700TE CPU @ 1.80GHz", "desktop")]
    [InlineData("Intel(R) Core(TM) Ultra 9 285K", "desktop")]
    [InlineData("AMD Ryzen 7 7800X3D 8-Core Processor", "desktop")]
    [InlineData("AMD Ryzen 5 5600G with Radeon Graphics", "desktop")]
    [InlineData("Intel(R) Xeon(R) Gold 6248R CPU @ 3.00GHz", "server")]
    [InlineData("Intel(R) Xeon(R) Processor @ 2.30GHz", "server")]
    [InlineData("AMD EPYC 7763 64-Core Processor", "server")]
    [InlineData("QEMU Virtual CPU version 2.5+", "unknown")]
    [InlineData(null, "unknown")]
    public void AProcessorsClassComesFromItsName(string? name, string cls) => Assert.Equal(cls, CpuClasses.Of(name));

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4060 Laptop GPU", "NVIDIA", 8188, "mobile")]
    [InlineData("NVIDIA GeForce GTX 1650 with Max-Q Design", "NVIDIA", 4096, "mobile")]
    [InlineData("NVIDIA GeForce MX450", "NVIDIA", 2048, "mobile")]
    [InlineData("NVIDIA GeForce RTX 4090", "NVIDIA", 24564, "discrete")]
    [InlineData("AMD Radeon RX 7600M XT", "AMD", 8192, "mobile")]
    [InlineData("AMD Radeon(TM) Graphics", "AMD", 512, "integrated")]
    [InlineData("AMD Radeon RX 7900 XTX", "AMD", 24560, "discrete")]
    [InlineData("Intel(R) Iris(R) Xe Graphics", "Intel", 128, "mobile")]
    [InlineData("Intel(R) Arc(TM) Graphics", "Intel", 128, "mobile")]
    [InlineData("Intel(R) UHD Graphics 770", "Intel", 128, "integrated")]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", "Intel", 16032, "discrete")]
    [InlineData("ASPEED Graphics Family(WDDM)", "ASPEED", 0, "server")]
    [InlineData("Matrox G200eR2", "Matrox", 16, "server")]
    [InlineData("Microsoft Hyper-V Video", "Microsoft", 0, "virtual")]
    [InlineData("VMware SVGA 3D", "VMware", 0, "virtual")]
    [InlineData("0x1d0f 0x1111", "0x1d0f", 0, "unknown")]
    public void AGraphicsAdaptersClassComesFromItsVendorNameAndMemory(string name, string vendor, long mb, string cls) =>
        Assert.Equal(cls, new GpuInfo(name, vendor, mb, 0, "test").Class);

    [Fact]
    public void TheMachinesGraphicsClassIsItsStrongestAdapters()
    {
        GpuInfo G(string name, string vendor, long mb = 0) => new(name, vendor, mb, 0, "test");
        Assert.Equal("none", GpuClasses.Summary([]));
        Assert.Equal("discrete", GpuClasses.Summary([G("Intel(R) UHD Graphics 630", "Intel"), G("NVIDIA RTX A4000", "NVIDIA", 16376)]));
        Assert.Equal("mobile", GpuClasses.Summary([G("Intel(R) Iris(R) Xe Graphics", "Intel"), G("NVIDIA GeForce RTX 3050 Laptop GPU", "NVIDIA", 4096)]));
        Assert.Equal("discrete", GpuClasses.Summary([G("ASPEED Graphics Family(WDDM)", "ASPEED"), G("NVIDIA L4", "NVIDIA", 23034)]));
        Assert.Equal(("NVIDIA", "AMD", "Intel", "ASPEED", "unknown"),
            (GpuClasses.Vendor("0x10DE"), GpuClasses.Vendor("0x1002"), GpuClasses.Vendor("0x8086"), GpuClasses.Vendor("0x1a03"), GpuClasses.Vendor(null)));
    }

    private static HardwareInfo Machine(int? chassis, bool battery, string? cpu, bool virtualMachine = false, params GpuInfo[] gpus) =>
        new HardwareInfo("test", "test", 16, 8, true, false, 32_768, 16_000, 100_000, gpus)
        {
            Chassis = chassis,
            Battery = battery,
            CpuName = cpu,
            Virtual = virtualMachine,
        };

    private const string MobileCpu = "Intel(R) Core(TM) i7-1165G7 @ 2.80GHz";
    private const string DesktopCpu = "Intel(R) Core(TM) i7-12700 CPU";

    public static TheoryData<string, HardwareInfo, bool, string> Machines() => new()
    {
        { "VM with an emulated notebook", Machine(10, true, MobileCpu, virtualMachine: true), false, "a virtual machine" },
        { "notebook without a battery reading", Machine(10, false, null), true, "portable chassis (notebook)" },
        { "convertible", Machine(31, true, MobileCpu), true, "portable chassis (convertible)" },
        { "rack server with a UPS", Machine(23, true, MobileCpu), false, "server chassis (rack mount)" },
        { "tower with a Xeon and a UPS", Machine(7, true, "Intel(R) Xeon(R) W-2245 CPU @ 3.90GHz"), false, "a server processor" },
        { "server board's display and a UPS", Machine(null, true, null, false, new GpuInfo("ASPEED Graphics Family(WDDM)", "ASPEED", 0, 0, "test")), false, "a server board's management display" },
        { "mini PC with a laptop processor", Machine(35, false, MobileCpu), false, "no battery" },
        { "laptop reporting a desktop chassis", Machine(3, true, MobileCpu), true, "a battery and a laptop processor" },
        { "laptop with a desktop name but laptop graphics", Machine(1, true, DesktopCpu, false, new GpuInfo("NVIDIA GeForce RTX 4070 Laptop GPU", "NVIDIA", 8188, 0, "test")), true, "a battery and laptop graphics" },
        { "battery, nothing else known", Machine(null, true, null), true, "a battery, with the chassis and the processor unknown" },
        { "desktop with a UPS on USB", Machine(7, true, DesktopCpu), false, "a battery with a desktop chassis or processor (a UPS)" },
    };

    [Theory]
    [MemberData(nameof(Machines))]
    public void ALaptopIsTheChassisOrABatteryWithALaptopsParts(string what, HardwareInfo hw, bool laptop, string reason)
    {
        Assert.True(laptop == hw.Laptop, what);
        Assert.Equal(reason, hw.Kind.Reason);
        Assert.False(string.IsNullOrWhiteSpace(hw.Kind.Persian));
        Assert.Equal(laptop ? "laptop" : "medium", HardwareProfile.Classify(hw));
    }
}
