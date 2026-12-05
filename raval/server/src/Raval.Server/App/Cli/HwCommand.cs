using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Resources;

namespace Raval.App.Install;

/// <summary>
/// <c>raval hw [--json]</c>: the hardware Raval sees, whether the machine counts as a laptop and why, the tier that
/// resources.profile gives it and what that tier sizes (database pool, workers per queue lane, AI slots, context,
/// threads and model tier). <c>--json</c> prints the same for scripts and CI.
/// </summary>
public static class HwCommand
{
    public const string Usage = """
        raval hw [--json] [--data-dir DIR]
          The hardware Raval sees (processors, memory, graphics, chassis, battery), whether the machine counts as a
          laptop and why, and the tier resources.profile gives it: database pool, workers per queue lane, AI slots,
          context per slot, threads and model tier. A laptop gets the laptop tier (one AI slot, a 4096 context, the lite
          model) unless resources.profile says otherwise: `raval setup --profile server|<tier>` or the Operations page
          («سخت‌افزار») change it. --json prints the same as JSON.
        """;

    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return Task.FromResult(0); }
        var options = RavalConfig.Load(Cli.Option(args, "--data-dir"));
        var profile = HardwareProfile.From(HardwareInfo.Detect(options.DataDir), options);
        Console.WriteLine(Cli.Flag(args, "--json") ? Json(profile).ToJsonString(Indented) : Text(profile));
        return Task.FromResult(0);
    }

    /// <summary>The report as JSON: the hardware (with chassis, battery, the processor's and the graphics' classes and the
    /// laptop decision in <c>kind</c>), then the tier, how it was chosen and what it sizes.</summary>
    public static JsonObject Json(HardwareProfile p)
    {
        var hw = p.Hardware;
        return new JsonObject
        {
            ["hardware"] = JsonSerializer.SerializeToNode(hw, Indented),
            ["profile"] = new JsonObject
            {
                ["tier"] = p.Tier,
                ["configured"] = p.Configured,
                ["source"] = p.Source,
                ["laptop"] = hw.Laptop,
                ["reason"] = hw.Kind.Reason,
                ["dbPoolSize"] = p.DbPoolSize,
                ["laneConcurrency"] = JsonSerializer.SerializeToNode(p.LaneConcurrency),
                ["aiSlots"] = p.AiSlots,
                ["aiContext"] = p.AiContext,
                ["aiThreads"] = p.AiThreads,
                ["modelTier"] = p.ModelTier,
            },
        };
    }

    /// <summary>The report for people, one fact per line.</summary>
    public static string Text(HardwareProfile p)
    {
        var hw = p.Hardware;
        static string Gb(long mb) => (mb / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
        var gpus = hw.Gpus.Count == 0 ? "none found"
            : string.Join("; ", hw.Gpus.Select(g => $"{g.Name} ({g.Class}{(g.TotalMb > 0 ? ", " + Gb(g.TotalMb) : "")})"));
        var s = new StringBuilder();
        s.AppendLine($"machine    {hw.Machine} ({hw.Os})");
        s.AppendLine($"processor  {hw.CpuName ?? "name unknown"} ({hw.CpuClass}): {hw.LogicalCores} logical / {hw.PhysicalCores} physical cores" +
                     $"{(hw.Avx2 ? ", AVX2" : "")}{(hw.Avx512 ? ", AVX-512" : "")}");
        s.AppendLine($"memory     {Gb(hw.TotalRamMb)} ({Gb(hw.AvailableRamMb)} free)");
        s.AppendLine($"graphics   {gpus}");
        s.AppendLine($"chassis    {MachineKind.ChassisName(hw.Chassis)}{(hw.Chassis is { } c ? $" (SMBIOS type {c})" : "")}; battery: {(hw.Battery ? "yes" : "no")}; " +
                     $"virtual machine: {(hw.Virtual ? "yes" : "no")}");
        s.AppendLine($"laptop     {(hw.Laptop ? "yes" : "no")}: {hw.Kind.Reason}");
        s.AppendLine($"tier       {p.Tier} ({p.Source}; resources.profile = {p.Configured})");
        s.AppendLine($"sizing     database pool {p.DbPoolSize}; lane workers {string.Join(", ", p.LaneConcurrency.Select(l => $"{l.Key} {l.Value}"))}");
        s.Append($"AI         {p.AiSlots} slot(s), context {p.AiContext} per slot, {p.AiThreads} threads, model tier {p.ModelTier}");
        return s.ToString();
    }
}
