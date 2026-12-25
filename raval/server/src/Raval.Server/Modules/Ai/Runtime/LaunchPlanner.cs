using System.Diagnostics;
using System.Text.RegularExpressions;
using Raval.Core.Resources;

namespace Raval.Modules.Ai.Runtime;

/// <summary>A GPU (or other accelerator) as llama-server --list-devices reports it.</summary>
public sealed record LlamaDevice(string Backend, int Index, string Name, long TotalMb, long FreeMb)
{
    public string Id => Backend + Index;
}

/// <summary>An installed llama.cpp build: &lt;llamaDir&gt;/{cuda,vulkan,cpu}/llama-server(.exe).</summary>
public sealed record LlamaBuild(string Backend, string Executable, IReadOnlyList<LlamaDevice> Devices, string? ProbeError = null)
{
    /// <summary>Video memory our own running models held when the devices were probed (their plans' estimate): the
    /// free memory a probe reports leaves it out, the planner adds it back.</summary>
    public long ModelsVramMb { get; init; }
}

public static partial class LlamaDevices
{
    public static readonly string[] Backends = ["cuda", "vulkan", "cpu"];
    public static string ExeName => OperatingSystem.IsWindows() ? "llama-server.exe" : "llama-server";

    /// <summary>Builds present under <paramref name="llamaDir"/> (devices not probed yet).</summary>
    public static IReadOnlyList<LlamaBuild> Discover(string llamaDir) =>
        Backends.Select(b => new LlamaBuild(b, Path.Combine(llamaDir, b, ExeName), []))
            .Where(b => File.Exists(b.Executable)).ToList();

    [GeneratedRegex(@"^\s*([A-Za-z_]+?)(\d+)\s*:\s*(.+?)\s*\(\s*(\d+)\s*MiB\s*,\s*(\d+)\s*MiB\s+free\s*\)\s*$", RegexOptions.Multiline)]
    private static partial Regex DeviceLine();

    /// <summary>Parses "Available devices:" lines, e.g. "  CUDA0: NVIDIA RTX A4000 (16376 MiB, 15890 MiB free)".
    /// Software renderers (llvmpipe, SwiftShader, Microsoft Basic Render Driver) are ignored.</summary>
    public static IReadOnlyList<LlamaDevice> Parse(string output)
    {
        var list = new List<LlamaDevice>();
        foreach (Match m in DeviceLine().Matches(output ?? ""))
        {
            var name = m.Groups[3].Value.Trim();
            if (name.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) || name.Contains("lavapipe", StringComparison.OrdinalIgnoreCase)
                || name.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase) || name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
                continue;
            list.Add(new LlamaDevice(m.Groups[1].Value, int.Parse(m.Groups[2].Value), name, long.Parse(m.Groups[4].Value), long.Parse(m.Groups[5].Value)));
        }
        return list;
    }

    /// <summary>Runs "llama-server --list-devices" (15 s limit).</summary>
    public static async Task<LlamaBuild> Probe(LlamaBuild build, CancellationToken ct = default)
    {
        if (build.Backend == "cpu") return build;
        try
        {
            var psi = new ProcessStartInfo(build.Executable)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(build.Executable)!,
            };
            psi.ArgumentList.Add("--list-devices");
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("process did not start");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = p.StandardError.ReadToEndAsync(timeout.Token);
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { p.Kill(true); } catch { }
                ct.ThrowIfCancellationRequested(); // the caller gave up: no answer, not a device-less GPU
                throw new TimeoutException("--list-devices did not answer in 15 s");
            }
            var text = await stdout + "\n" + await stderr;
            return build with { Devices = Parse(text).Where(d => Matches(build.Backend, d.Backend)).ToList() };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { return build with { ProbeError = e.Message }; }
    }

    private static bool Matches(string build, string device) => build switch
    {
        "cuda" => device.StartsWith("CUDA", StringComparison.OrdinalIgnoreCase),
        "vulkan" => device.StartsWith("Vulkan", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };
}

/// <summary>Runtime options from <c>AiSettings</c> that change how a model is launched.</summary>
public sealed record RuntimeOverrides(
    string Backend = "auto",
    int GpuLayers = -1,
    int Slots = 0,
    int ContextPerSlot = 0,
    int Threads = 0,
    IReadOnlyList<string>? ExtraArgs = null);

public sealed record PlanInput(
    string Role,
    ModelEntry Model,
    string ModelPath,
    HardwareProfile Profile,
    IReadOnlyList<LlamaBuild> Builds,
    RuntimeOverrides Overrides,
    int Port,
    string ApiKey,
    /// <summary>RAM free for this model now (MB).</summary>
    long AvailableRamMb,
    /// <summary>Video memory other roles' plans already take (MB).</summary>
    long VramUsedByOthersMb = 0);

public sealed record LaunchPlan(
    string Role,
    string Backend,
    string Executable,
    IReadOnlyList<string> Args,
    int GpuLayers,
    bool FullOffload,
    int Threads,
    int Parallel,
    int ContextPerSlot,
    int ContextTotal,
    int Port,
    long EstimatedRamMb,
    long EstimatedVramMb,
    IReadOnlyList<string> Warnings,
    string? Error = null)
{
    public bool Ok => Error is null;

    /// <summary>The command line for logs and the admin page (API key masked).</summary>
    public string Display()
    {
        var parts = new List<string> { Path.GetFileName(Executable) };
        for (var i = 0; i < Args.Count; i++)
        {
            var a = Args[i];
            parts.Add(i > 0 && Args[i - 1] == "--api-key" ? "••••" : a.Contains(' ') ? $"\"{a}\"" : a);
        }
        return string.Join(' ', parts);
    }
}

/// <summary>
/// Hardware-aware launch of llama-server (a pure function, tested for several machines):
/// <list type="bullet">
/// <item>backend: CUDA when the cuda build sees an NVIDIA GPU with room, else Vulkan (AMD/Intel/NVIDIA without CUDA),
/// else CPU — or the backend forced in the settings;</item>
/// <item>-ngl from free video memory (minus what the other roles' plans take and a reserve) against the model's
/// layer size plus its KV cache: all layers when they fit, a part otherwise, CPU when none fit;</item>
/// <item>--parallel = slots (chat: HardwareProfile.AiSlots; large chat: half; embeddings/reranker: a few),
/// context = AiContext × slots capped by the model's trained context and by memory, --threads from AiThreads
/// (fewer when the model runs fully on the GPU), --cont-batching, mmap (default), bind 127.0.0.1 with an API key;</item>
/// <item>embeddings get --embedding and rerankers --reranking, with a batch that holds a whole input.</item>
/// <item>--cache-ram bounds the prompts llama-server keeps in RAM by what the model leaves of its budget.</item>
/// <item>an option the model's or the settings' arguments name (any of its spellings) is theirs: the planner leaves its own
/// out — llama-server takes the last of a repeated option and warns that the repetition is deprecated (b12870) — and of
/// theirs the last one goes; an administrator's --cache-ram counts in the estimate of RAM.</item>
/// </list>
/// </summary>
public static class LaunchPlanner
{
    private const long ReserveVramMb = 600;
    private const long ComputeOverheadMb = 450;
    private const long MaxPromptCacheMb = 2048;
    /// <summary>Less than this holds no prompt worth keeping.</summary>
    private const long MinPromptCacheMb = 256;

    /// <summary>The options the planner sets, each with every spelling llama-server reads it by (a switch with the one that
    /// turns it off).</summary>
    private static readonly string[][] PlannedOptions =
    [
        ["-m", "--model"], ["--host"], ["--port"], ["--api-key"], ["-a", "--alias"], ["-c", "--ctx-size"], ["-np", "--parallel"],
        ["-t", "--threads"], ["-ngl", "--gpu-layers", "--n-gpu-layers"], ["-cb", "--cont-batching", "-nocb", "--no-cont-batching"],
        ["-cram", "--cache-ram"], ["--metrics"], ["--embedding", "--embeddings"], ["--reranking", "--rerank"], ["-b", "--batch-size"],
        ["-ub", "--ubatch-size"], ["--reasoning-budget"],
    ];

    /// <summary>Which of <see cref="PlannedOptions"/> an argument is (-1: none of them).</summary>
    private static int Planned(string arg)
    {
        var name = LlamaServerArgs.NameOf(arg);
        return Array.FindIndex(PlannedOptions, spellings => spellings.Contains(name, StringComparer.Ordinal));
    }

    public static LaunchPlan Plan(PlanInput input)
    {
        var warnings = new List<string>();
        var o = input.Overrides;
        var m = input.Model;
        var role = input.Role;
        var embedLike = role is ModelRoles.Embed or ModelRoles.Rerank;
        LaunchPlan Fail(string error) => new(role, "", "", [], 0, false, 0, 0, 0, 0, input.Port, 0, 0, warnings, error);

        if (input.Builds.Count == 0) return Fail("موتور llama.cpp نصب نشده است (پوشهٔ llama با زیرپوشه‌های cpu، vulkan یا cuda).");

        // ---- slots and context
        var profileSlots = Math.Max(1, o.Slots > 0 ? o.Slots : input.Profile.AiSlots);
        var parallel = role switch
        {
            ModelRoles.Chat => profileSlots,
            ModelRoles.ChatLarge => Math.Max(1, profileSlots / 2),
            _ => Math.Clamp(input.Profile.AiSlots / 2, 1, 4),
        };
        var trainCtx = m.TrainCtx is > 0 ? m.TrainCtx.Value : embedLike ? 512 : 4096;
        // embeddings/reranking: one input must fit one micro-batch; 2048 tokens holds a document chunk and keeps the
        // attention buffer small (it grows with the square of the batch)
        var wanted = embedLike ? Math.Min(trainCtx, 2048)
            : o.ContextPerSlot > 0 ? o.ContextPerSlot : input.Profile.AiContext;
        if (m.Ctx is > 0) wanted = Math.Min(wanted, m.Ctx.Value);
        var ctx = Math.Max(embedLike ? 128 : 1024, Math.Min(wanted, trainCtx));
        if (!embedLike && wanted > trainCtx) warnings.Add($"طول متن هر slot به طول آموزش مدل ({trainCtx}) محدود شد.");

        // ---- sizes
        var weightsMb = Math.Max(1, m.SizeBytes / (1024 * 1024));
        var kvBytesPerToken = m.KvBytesPerToken is > 0 ? m.KvBytesPerToken.Value : (long)(weightsMb * 1024 * 1024 * 2.5e-5);
        double KvMb(int perSlot, int slots) => kvBytesPerToken * (double)perSlot * slots / (1024 * 1024);
        var layers = Math.Max(1, m.Layers ?? 32);

        // ---- memory: shrink context, then slots, until weights + KV fit the free RAM (CPU) — re-checked for the GPU below
        var ramBudget = Math.Max(512, (long)(input.AvailableRamMb * 0.85));
        if (weightsMb + ComputeOverheadMb > input.Profile.Hardware.TotalRamMb && input.Profile.Hardware.TotalRamMb > 0)
            return Fail($"مدل ({weightsMb / 1024.0:0.#} گیگابایت) برای حافظهٔ این دستگاه بزرگ است؛ مدل کوچک‌تری انتخاب کنید.");

        // ---- backend
        var forced = o.Backend is "cpu" or "vulkan" or "cuda" ? o.Backend : null;
        LlamaBuild? Build(string b) => input.Builds.FirstOrDefault(x => x.Backend == b);
        var cpu = Build("cpu");
        var nvidia = input.Profile.Hardware.Gpus.Where(g => g.Vendor == "NVIDIA").ToList();
        // free video memory without our own models: a probe taken while they ran ("re-detect GPU") lists less, so what
        // they held then is added back — the plans of the roles still running are subtracted below (VramUsedByOthersMb)
        long Listed(LlamaBuild b) => b.Devices.Count == 0 ? 0 : Math.Min(b.Devices.Sum(d => d.TotalMb), b.Devices.Sum(d => d.FreeMb) + b.ModelsVramMb);
        long FreeVram(LlamaBuild b)
        {
            if (b.Backend == "vulkan") return Listed(b);
            if (b.Backend != "cuda") return 0;
            var listed = Listed(b);
            var smi = nvidia.Sum(g => g.FreeMb);
            if (listed > 0 && smi > 0) return Math.Min(listed, smi); // the more careful of the two readings
            if (listed > 0) return listed;
            return b.ProbeError is not null ? smi : 0;              // probe failed: trust nvidia-smi
        }
        LlamaBuild? gpu = null;
        if (forced is not null)
        {
            var f = Build(forced);
            if (f is null) warnings.Add($"نسخهٔ {forced} موتور نصب نیست؛ انتخاب خودکار.");
            else if (forced == "cpu") gpu = null;
            else gpu = f;
            if (f is null) forced = null;
        }
        if (forced is null)
            foreach (var b in new[] { "cuda", "vulkan" })
                if (Build(b) is { } candidate && FreeVram(candidate) - input.VramUsedByOthersMb >= 1024)
                {
                    gpu = candidate;
                    break;
                }

        // ---- GPU layers
        var ngl = 0;
        var full = false;
        long vramMb = 0;
        if (gpu is not null)
        {
            var budget = FreeVram(gpu) - input.VramUsedByOthersMb - ReserveVramMb;
            var perLayer = weightsMb / (double)(layers + 1);
            bool FitsAll(int c) => weightsMb + KvMb(c, parallel) + ComputeOverheadMb <= budget;
            if (o.GpuLayers >= 0) ngl = Math.Min(o.GpuLayers, layers + 1);
            else
            {
                if (!FitsAll(ctx) && !embedLike && weightsMb + ComputeOverheadMb <= budget)
                {
                    // a shorter context that keeps every layer on the GPU is much faster than splitting the model
                    var floor = Math.Min(ctx, 4096);
                    var c = ctx;
                    while (!FitsAll(c) && c > floor) c = Math.Max(floor, c / 2 / 256 * 256);
                    if (FitsAll(c))
                    {
                        warnings.Add($"برای اجرای کامل روی GPU، طول متن هر slot از {ctx} به {c} کاهش یافت.");
                        ctx = c;
                    }
                }
                ngl = FitsAll(ctx) ? layers + 1
                    : (int)Math.Clamp(Math.Floor((budget - ComputeOverheadMb) / (perLayer + KvMb(ctx, parallel) / layers)), 0, layers);
            }
            var kvPerLayer = KvMb(ctx, parallel) / layers;
            full = ngl > layers;
            if (ngl == 0 && forced is null)
            {
                warnings.Add("حافظهٔ گرافیکی آزاد کافی نیست؛ مدل روی پردازنده اجرا می‌شود.");
                gpu = null;
            }
            else
            {
                vramMb = (long)Math.Ceiling(full ? weightsMb + KvMb(ctx, parallel) + ComputeOverheadMb
                    : ngl * (perLayer + kvPerLayer) + ComputeOverheadMb);
                if (!full) warnings.Add($"فقط {ngl} از {layers} لایه روی GPU جا شد؛ سرعت کمتر از اجرای کامل روی GPU است.");
            }
        }
        if (gpu is null && cpu is null)
        {
            if (input.Builds.Count == 0) return Fail("موتور llama.cpp نصب نیست.");
            // only GPU builds installed: run with no layers offloaded
            gpu = input.Builds[0];
            ngl = 0;
            warnings.Add("نسخهٔ CPU موتور نصب نیست؛ نسخهٔ GPU بدون بارگذاری لایه روی GPU اجرا می‌شود.");
        }

        // ---- RAM for what stays on the CPU (weights are memory-mapped; KV for CPU layers)
        double CpuFraction() => gpu is null || ngl == 0 ? 1.0 : full ? 0.0 : Math.Max(0, 1 - ngl / (double)(layers + 1));
        long RamNeed(int perSlot, int slots) => (long)Math.Ceiling(weightsMb * CpuFraction() + KvMb(perSlot, slots) * CpuFraction() + ComputeOverheadMb * 0.5);
        var minCtx = embedLike ? Math.Min(ctx, 512) : Math.Min(ctx, 2048);
        while (RamNeed(ctx, parallel) > ramBudget && ctx > minCtx)
            ctx = Math.Max(minCtx, ctx / 2 / 256 * 256);
        while (RamNeed(ctx, parallel) > ramBudget && parallel > 1) parallel--;
        var ramMb = RamNeed(ctx, parallel);
        if (ramMb > ramBudget)
            warnings.Add($"حافظهٔ آزاد کم است ({input.AvailableRamMb} مگابایت آزاد، نیاز حدود {ramMb}). سامانه ممکن است کند شود.");
        else if (ctx < wanted && !embedLike)
            warnings.Add($"برای حافظهٔ آزاد، طول متن هر slot به {ctx} و تعداد slot به {parallel} کاهش یافت.");

        // ---- the model's and the settings' own options (only tuning options: never another address, key, model or file, also
        // when stored before they were checked): one the planner sets is theirs — the planner leaves its own out, and of theirs
        // the last one goes (llama-server used the last value of a repeated option and now warns that repeating it is deprecated)
        var (named, refused) = LlamaServerArgs.Options([.. m.Args ?? [], .. o.ExtraArgs ?? []]);
        if (refused.Count > 0) warnings.Add($"آرگومان‌های نامجاز llama-server کنار گذاشته شد: {string.Join(" ", refused)}");
        var extra = named.Where((x, i) => Planned(x.Option) is var p && (p < 0 || !named.Skip(i + 1).Any(y => Planned(y.Option) == p))).ToList();
        var theirs = extra.Select(x => Planned(x.Option)).Where(p => p >= 0).ToHashSet();
        bool Theirs(string option) => theirs.Contains(Planned(option));

        // ---- prompts kept in RAM between requests (--cache-ram): left to itself llama-server keeps up to 8 GiB of them whatever the
        // machine has, outside every estimate made here. Half of what the model leaves of its budget, at most 2 GiB; none for
        // embeddings and the reranker, whose inputs do not come back. An administrator's bound is the one kept: counted when
        // it is one, a warning when there is none (-1).
        long promptsMb;
        if (Theirs("--cache-ram"))
        {
            var bound = extra.Last(x => Planned(x.Option) == Planned("--cache-ram")).Value;
            promptsMb = long.TryParse(bound, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var mb) ? mb : 0;
            if (promptsMb < 0)
            {
                promptsMb = 0;
                warnings.Add("آرگومان ‎--cache-ram -1‎ حافظهٔ پرامپت‌های نگه‌داشته را بی‌حد می‌کند: llama-server تا هر اندازه که بخواهد از حافظه برمی‌دارد و برآورد حافظهٔ این مدل آن را در بر نمی‌گیرد؛ بهتر است حدی به مگابایت بدهید.");
            }
        }
        else
        {
            promptsMb = embedLike ? 0 : Math.Clamp((ramBudget - ramMb) / 2, 0, MaxPromptCacheMb);
            if (promptsMb < MinPromptCacheMb) promptsMb = 0;
        }

        // ---- threads
        var threads = Math.Max(1, o.Threads > 0 ? o.Threads : input.Profile.AiThreads);
        if (embedLike) threads = Math.Max(1, Math.Min(threads, Math.Max(2, threads / 2)));
        if (full) threads = Math.Min(threads, 4);

        // ---- arguments
        var build = gpu ?? cpu!;
        var args = new List<string>();
        void Add(string option, params string[] values)
        {
            if (Theirs(option)) return;
            args.Add(option);
            args.AddRange(values);
        }
        Add("-m", input.ModelPath);
        Add("--host", "127.0.0.1");
        Add("--port", input.Port.ToString());
        Add("--api-key", input.ApiKey);
        Add("--alias", m.Name);
        Add("-c", (ctx * parallel).ToString());
        Add("-np", parallel.ToString());
        Add("-t", threads.ToString());
        Add("-ngl", (full ? 999 : ngl).ToString());
        Add("--cont-batching");
        Add("--cache-ram", promptsMb.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add("--metrics");
        if (role == ModelRoles.Embed)
        {
            Add("--embedding");
            Add("-b", ctx.ToString());
            Add("-ub", ctx.ToString());
        }
        if (role == ModelRoles.Rerank)
        {
            Add("--reranking");
            Add("-b", ctx.ToString());
            Add("-ub", ctx.ToString());
        }
        // chat answers come without "thinking": a reasoning model (Qwen3 of the laptop pack, R1 distills…) would otherwise
        // spend most of a CPU's time and of max_tokens on hidden reasoning before the first visible word. A model's own
        // args (["--reasoning-budget", "-1"]) turn it back on.
        if (role is ModelRoles.Chat or ModelRoles.ChatLarge) Add("--reasoning-budget", "0");
        foreach (var (option, value) in extra)
        {
            args.Add(option);
            if (value is not null) args.Add(value);
        }

        return new LaunchPlan(role, build.Backend, build.Executable, args, gpu is null ? 0 : ngl, full, threads, parallel, ctx, ctx * parallel,
            input.Port, ramMb + promptsMb, vramMb, warnings);
    }

    /// <summary>Seconds a load usually takes (from the model size; refined by the measured load time).</summary>
    public static int EstimateLoadSeconds(ModelEntry? m, TimeSpan? measured) =>
        measured is { } t ? (int)Math.Ceiling(t.TotalSeconds) : m is null ? 10 : 3 + (int)Math.Ceiling(m.SizeBytes / (400.0 * 1024 * 1024));
}
