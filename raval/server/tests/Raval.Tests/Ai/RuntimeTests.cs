using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using Raval.App;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Tests.Ai;

public class LaunchPlannerTests
{
    private static HardwareProfile Profile(string tier, long ramMb, int cores, params GpuInfo[] gpus) =>
        HardwareProfile.From(new HardwareInfo("test", "host", cores * 2, cores, true, false, ramMb, ramMb * 3 / 4, 500_000, gpus),
            new RavalOptions { Resources = { Profile = tier } });

    private static ModelEntry Chat8B => new()
    {
        Name = "qwen3-8b-q4_k_m", File = "qwen3-8b.gguf", Role = ModelRoles.Chat, Size = 5_000L * 1024 * 1024,
        Layers = 36, TrainCtx = 40960, KvBytesPerToken = 36L * 8 * 256 * 2,
    };

    private static ModelEntry Chat3B => new()
    {
        Name = "qwen2.5-3b-q4_k_m", File = "qwen2.5-3b.gguf", Role = ModelRoles.Chat, Size = 2_000L * 1024 * 1024,
        Layers = 36, TrainCtx = 32768, KvBytesPerToken = 36L * 2 * 256 * 2,
    };

    private static ModelEntry Chat14B => new()
    {
        Name = "qwen3-14b-q4_k_m", File = "qwen3-14b.gguf", Role = ModelRoles.ChatLarge, Size = 9_000L * 1024 * 1024,
        Layers = 40, TrainCtx = 40960, KvBytesPerToken = 40L * 8 * 256 * 2,
    };

    private static ModelEntry BgeM3 => new()
    {
        Name = "bge-m3-q8_0", File = "bge-m3.gguf", Role = ModelRoles.Embed, Size = 600L * 1024 * 1024,
        Layers = 24, TrainCtx = 8192, KvBytesPerToken = 24L * 16 * 128 * 2 * 2, Dims = 1024,
    };

    private static readonly LlamaBuild Cpu = new("cpu", "/opt/llama/cpu/llama-server", []);
    private static LlamaBuild Cuda(long freeMb, long totalMb = 24_564) => new("cuda", "/opt/llama/cuda/llama-server", [new LlamaDevice("CUDA", 0, "NVIDIA RTX", totalMb, freeMb)]);
    private static LlamaBuild Vulkan(long freeMb) => new("vulkan", "/opt/llama/vulkan/llama-server", [new LlamaDevice("Vulkan", 0, "AMD Radeon RX 7600", 8176, freeMb)]);

    private static LaunchPlan Plan(string role, ModelEntry m, HardwareProfile p, IReadOnlyList<LlamaBuild> builds, RuntimeOverrides? o = null, long? availableRam = null, long vramOthers = 0) =>
        LaunchPlanner.Plan(new PlanInput(role, m, "/data/models/" + m.File, p, builds, o ?? new RuntimeOverrides(), 18080 + ModelRoles.Index(role), "secret-key",
            availableRam ?? p.Hardware.AvailableRamMb, vramOthers));

    private static string Arg(LaunchPlan plan, string name) => plan.Args[plan.Args.ToList().IndexOf(name) + 1];

    [Fact]
    public void LaptopRunsASmallModelOnTheCpu()
    {
        var p = Profile("laptop", 8_192, 4);
        var plan = Plan(ModelRoles.Chat, Chat3B, p, [Cpu]);
        Assert.True(plan.Ok, plan.Error);
        Assert.Equal("cpu", plan.Backend);
        Assert.Equal(0, plan.GpuLayers);
        Assert.Equal(1, plan.Parallel);
        Assert.Equal(4096, plan.ContextPerSlot);
        Assert.Equal("4096", Arg(plan, "-c"));
        Assert.Equal("1", Arg(plan, "-np"));
        Assert.Equal("0", Arg(plan, "-ngl"));
        Assert.Equal(p.AiThreads.ToString(), Arg(plan, "-t"));
        Assert.Equal("127.0.0.1", Arg(plan, "--host"));
        Assert.Equal("18080", Arg(plan, "--port"));
        Assert.Equal("secret-key", Arg(plan, "--api-key"));
        Assert.Equal(Chat3B.Name, Arg(plan, "--alias"));
        Assert.Contains("--cont-batching", plan.Args);
        Assert.DoesNotContain("--no-mmap", plan.Args);
        Assert.DoesNotContain("secret-key", plan.Display());
    }

    [Fact]
    public void ChatAnswersWithoutThinkingUnlessTheModelAsksForIt()
    {
        var p = Profile("laptop", 8_192, 4);
        Assert.Equal("0", Arg(Plan(ModelRoles.Chat, Chat3B, p, [Cpu]), "--reasoning-budget"));
        Assert.Equal("0", Arg(Plan(ModelRoles.ChatLarge, Chat14B, Profile("large", 65_536, 16), [Cpu]), "--reasoning-budget"));
        Assert.DoesNotContain("--reasoning-budget", Plan(ModelRoles.Embed, BgeM3, p, [Cpu]).Args);
        var thinking = Chat3B;
        thinking.Args = ["--reasoning-budget", "-1"];
        var plan = Plan(ModelRoles.Chat, thinking, p, [Cpu]);
        // the model's own value goes instead of the default
        Assert.Equal("-1", plan.Args[plan.Args.ToList().LastIndexOf("--reasoning-budget") + 1]);
    }

    [Fact]
    public void ServerWithABigNvidiaGpuOffloadsEverything()
    {
        var p = Profile("medium", 32_768, 8, new GpuInfo("NVIDIA RTX 4090", "NVIDIA", 24_564, 23_000, "nvidia-smi"));
        var plan = Plan(ModelRoles.Chat, Chat8B, p, [Cuda(23_000), Cpu]);
        Assert.True(plan.Ok, plan.Error);
        Assert.Equal("cuda", plan.Backend);
        Assert.True(plan.FullOffload);
        Assert.Equal("999", Arg(plan, "-ngl"));
        Assert.Equal(4, plan.Parallel);
        Assert.Equal(16_384, plan.ContextPerSlot);
        Assert.Equal((16_384 * 4).ToString(), Arg(plan, "-c"));
        Assert.True(plan.Threads <= 4);
        Assert.True(plan.EstimatedVramMb > 5_000);
    }

    [Fact]
    public void ContextShrinksSoTheModelStaysOnTheGpu()
    {
        // 12 GB free: the weights fit, 4 × 16k context does not — a shorter context keeps every layer on the GPU
        var p = Profile("medium", 32_768, 8, new GpuInfo("NVIDIA RTX 4070", "NVIDIA", 12_282, 12_000, "nvidia-smi"));
        var plan = Plan(ModelRoles.Chat, Chat8B, p, [Cuda(12_000, 12_282), Cpu]);
        Assert.True(plan.FullOffload, string.Join(" | ", plan.Warnings));
        Assert.True(plan.ContextPerSlot < 16_384);
        Assert.True(plan.ContextPerSlot >= 4_096);
        Assert.NotEmpty(plan.Warnings);
    }

    [Fact]
    public void GpuProbedWhileOurModelRanCountsItOnce()
    {
        // a 16 GB card; "re-detect GPU" ran while the chat model held most of it
        var p = Profile("medium", 32_768, 8, new GpuInfo("NVIDIA RTX A4000", "NVIDIA", 16_376, 15_890, "nvidia-smi"));
        var cold = Plan(ModelRoles.Chat, Chat8B, p, [Cuda(15_890, 16_376), Cpu]);
        Assert.True(cold.FullOffload);
        var reprobed = Cuda(15_890 - cold.EstimatedVramMb, 16_376) with { ModelsVramMb = cold.EstimatedVramMb };
        // the chat model restarts: the memory it just released is free again
        var again = Plan(ModelRoles.Chat, Chat8B, p, [reprobed, Cpu]);
        Assert.True(again.FullOffload, string.Join(" | ", again.Warnings));
        Assert.Equal(cold.ContextPerSlot, again.ContextPerSlot);
        // another role starting beside it: the running chat model is taken off once, not twice
        Assert.Equal("cuda", Plan(ModelRoles.Embed, BgeM3, p, [reprobed, Cpu], vramOthers: cold.EstimatedVramMb).Backend);
    }

    [Fact]
    public void SmallGpuGetsPartOfTheLayers()
    {
        var p = Profile("large", 65_536, 16, new GpuInfo("NVIDIA T400", "NVIDIA", 8_192, 7_500, "nvidia-smi"));
        var plan = Plan(ModelRoles.ChatLarge, Chat14B, p, [Cuda(7_500, 8_192), Cpu]);
        Assert.True(plan.Ok, plan.Error);
        Assert.Equal("cuda", plan.Backend);
        Assert.False(plan.FullOffload);
        Assert.InRange(plan.GpuLayers, 1, 39);
        Assert.Equal(3, plan.Parallel); // the large model gets half of the 6 slots
        Assert.Contains(plan.Warnings, w => w.Contains("لایه"));
    }

    [Fact]
    public void AmdGpuUsesVulkan()
    {
        var p = Profile("small", 16_384, 6);
        var plan = Plan(ModelRoles.Chat, Chat3B, p, [Vulkan(7_900), Cpu]);
        Assert.Equal("vulkan", plan.Backend);
        Assert.True(plan.FullOffload);
        Assert.Equal(2, plan.Parallel);
        Assert.Equal(8_192, plan.ContextPerSlot);
    }

    [Fact]
    public void SettingsCanForceTheCpuAndTheSlots()
    {
        var p = Profile("medium", 32_768, 8, new GpuInfo("NVIDIA RTX 4090", "NVIDIA", 24_564, 23_000, "nvidia-smi"));
        var plan = Plan(ModelRoles.Chat, Chat8B, p, [Cuda(23_000), Cpu], new RuntimeOverrides(Backend: "cpu", Slots: 3, ContextPerSlot: 8192, Threads: 5, ExtraArgs: ["--jinja"]));
        Assert.Equal("cpu", plan.Backend);
        Assert.Equal(0, plan.GpuLayers);
        Assert.Equal(3, plan.Parallel);
        Assert.Equal(8192, plan.ContextPerSlot);
        Assert.Equal("5", Arg(plan, "-t"));
        Assert.Equal("--jinja", plan.Args[^1]);
    }

    [Fact]
    public void EmbeddingAndRerankProcesses()
    {
        var p = Profile("medium", 32_768, 8);
        var embed = Plan(ModelRoles.Embed, BgeM3, p, [Cpu]);
        Assert.Contains("--embedding", embed.Args);
        Assert.Equal("2048", Arg(embed, "-ub"));
        Assert.Equal("2048", Arg(embed, "-b"));
        Assert.Equal(2, embed.Parallel);
        Assert.Equal("18082", Arg(embed, "--port"));
        var rerankModel = new ModelEntry { Name = "bge-reranker-v2-m3", File = "rr.gguf", Role = ModelRoles.Rerank, Size = 600L * 1024 * 1024, Layers = 24, TrainCtx = 8192 };
        var rerank = Plan(ModelRoles.Rerank, rerankModel, p, [Cpu]);
        Assert.Contains("--reranking", rerank.Args);
        Assert.DoesNotContain("--embedding", rerank.Args);
    }

    [Fact]
    public void TightMemoryShrinksTheContextOrWarns()
    {
        var p = Profile("small", 16_384, 6);
        var plan = Plan(ModelRoles.Chat, Chat8B, p, [Cpu], availableRam: 6_500);
        Assert.True(plan.Ok);
        Assert.True(plan.ContextPerSlot * plan.Parallel < 8_192 * 2);
        Assert.NotEmpty(plan.Warnings);
    }

    [Fact]
    public void PromptsKeptInRamAreBoundByWhatTheModelLeaves()
    {
        // llama-server's own default is 8 GiB: on 16 GB it swaps the machine
        var roomy = Plan(ModelRoles.Chat, Chat3B, Profile("server", 65_536, 16), [Cpu]);
        Assert.Equal("2048", Arg(roomy, "--cache-ram"));
        var small = Plan(ModelRoles.Chat, Chat3B, Profile("laptop", 8_192, 4), [Cpu]);
        var kept = long.Parse(Arg(small, "--cache-ram"));
        Assert.InRange(kept, 256, 2047);
        Assert.True(small.EstimatedRamMb <= 8_192 * 3 / 4 * 85 / 100, $"{small.EstimatedRamMb} MB");
        // nothing to spare, and inputs that never come back
        Assert.Equal("0", Arg(Plan(ModelRoles.Chat, Chat3B, Profile("laptop", 8_192, 4), [Cpu], availableRam: 2_900), "--cache-ram"));
        Assert.Equal("0", Arg(Plan(ModelRoles.Embed, BgeM3, Profile("server", 65_536, 16), [Cpu]), "--cache-ram"));
        // an administrator's own bound wins
        var own = Plan(ModelRoles.Chat, Chat3B, Profile("server", 65_536, 16), [Cpu], new RuntimeOverrides(ExtraArgs: ["--cache-ram", "512"]));
        Assert.True(own.Args.ToList().LastIndexOf("512") > own.Args.ToList().IndexOf("--cache-ram"));
    }

    [Fact]
    public void AnOptionTheModelOrTheSettingsNameIsTheirsAndNeverRepeated()
    {
        // llama-server b12870: «DEPRECATED: argument '--cache-ram' specified multiple times … (only last value will be used)»
        var p = Profile("server", 65_536, 16);
        var planned = Plan(ModelRoles.Chat, Chat3B, p, [Cpu]);
        foreach (var option in new[] { "-m", "--host", "--port", "--api-key", "--alias", "-c", "-np", "-t", "-ngl", "--cont-batching", "--cache-ram", "--metrics", "--reasoning-budget" })
            Assert.Single(planned.Args, a => a == option);
        Assert.Equal("2048", Arg(planned, "--cache-ram"));
        static int Count(LaunchPlan plan, params string[] spellings) => plan.Args.Count(spellings.Contains);

        // an administrator's bound on the prompts kept in RAM, however spelt: the planner's own is left out, theirs counts
        foreach (var spelling in new[] { "--cache-ram", "-cram", "--cache_ram" })
        {
            var own = Plan(ModelRoles.Chat, Chat3B, p, [Cpu], new RuntimeOverrides(ExtraArgs: [spelling, "512"]));
            Assert.Equal(1, Count(own, "--cache-ram", "-cram", "--cache_ram"));
            Assert.Equal("512", Arg(own, spelling));
            Assert.Equal(planned.EstimatedRamMb - 2048 + 512, own.EstimatedRamMb);
            Assert.DoesNotContain(own.Warnings, w => w.Contains("cache-ram"));
        }
        // no bound at all: nothing to count, and a warning that says so
        var unbounded = Plan(ModelRoles.Chat, Chat3B, p, [Cpu], new RuntimeOverrides(ExtraArgs: ["--cache-ram", "-1"]));
        Assert.Equal(1, Count(unbounded, "--cache-ram"));
        Assert.Equal("-1", Arg(unbounded, "--cache-ram"));
        Assert.Equal(planned.EstimatedRamMb - 2048, unbounded.EstimatedRamMb);
        Assert.Contains(unbounded.Warnings, w => w.Contains("--cache-ram -1") && w.Contains("بی‌حد"));
        // an embedding model keeps none of its own; an administrator's bound counts there too
        var embed = Plan(ModelRoles.Embed, BgeM3, p, [Cpu]);
        var embedOwn = Plan(ModelRoles.Embed, BgeM3, p, [Cpu], new RuntimeOverrides(ExtraArgs: ["-cram", "300"]));
        Assert.Equal(0, Count(embedOwn, "--cache-ram"));
        Assert.Equal(embed.EstimatedRamMb + 300, embedOwn.EstimatedRamMb);

        // a reasoning model's own budget: the planner's «0» is left out
        var thinking = Chat3B;
        thinking.Args = ["--reasoning-budget", "-1"];
        var think = Plan(ModelRoles.Chat, thinking, p, [Cpu]);
        Assert.Equal(1, Count(think, "--reasoning-budget"));
        Assert.Equal("-1", Arg(think, "--reasoning-budget"));
        // the model's and the settings' both: the settings' come later and are the ones kept, once
        var both = Plan(ModelRoles.Chat, thinking, p, [Cpu], new RuntimeOverrides(ExtraArgs: ["--reasoning_budget", "0", "--jinja"]));
        Assert.Equal(1, Count(both, "--reasoning-budget", "--reasoning_budget"));
        Assert.Equal("0", Arg(both, "--reasoning_budget"));
        Assert.Contains("--jinja", both.Args);

        // threads, layers on the GPU and continuous batching switched off: the administrator's, once
        var tuned = Plan(ModelRoles.Chat, Chat8B, p, [Cuda(23_000), Cpu], new RuntimeOverrides(ExtraArgs: ["--threads", "3", "--n-gpu-layers", "20", "-nocb"]));
        Assert.Equal(1, Count(tuned, "-t", "--threads"));
        Assert.Equal("3", Arg(tuned, "--threads"));
        Assert.Equal(1, Count(tuned, "-ngl", "--gpu-layers", "--n-gpu-layers"));
        Assert.Equal("20", Arg(tuned, "--n-gpu-layers"));
        Assert.DoesNotContain("--cont-batching", tuned.Args);
        Assert.Contains("-nocb", tuned.Args);
        // options the planner does not set stay as given, and refused ones are still refused
        var other = Plan(ModelRoles.Chat, Chat3B, p, [Cpu], new RuntimeOverrides(ExtraArgs: ["--temp", "0.2", "--host", "0.0.0.0", "-fa", "on"]));
        Assert.Equal(["--temp", "0.2", "-fa", "on"], other.Args.SkipWhile(a => a != "--temp").ToArray());
        Assert.Equal("127.0.0.1", Arg(other, "--host"));
        Assert.Contains(other.Warnings, w => w.Contains("--host"));

        // the model's options and the settings' alike, however spelt (a short or a long name, a switch or the one that turns
        // it off): each once, the settings' (the later) kept
        var tunedModel = Chat3B;
        tunedModel.Args = ["--jinja", "--temp", "0.7", "-fa", "on", "-ctk", "q8_0", "--no-context-shift", "-s", "1", "--top-k", "20"];
        var twice = Plan(ModelRoles.Chat, tunedModel, p, [Cpu], new RuntimeOverrides(ExtraArgs:
            ["--jinja", "--temp", "0.2", "--flash_attn", "off", "--cache-type-k", "f16", "--context-shift", "--seed", "7"]));
        Assert.Equal(1, Count(twice, "--jinja"));
        Assert.Equal(1, Count(twice, "--temp"));
        Assert.Equal("0.2", Arg(twice, "--temp"));
        Assert.Equal(1, Count(twice, "-fa", "--flash-attn", "--flash_attn"));
        Assert.Equal("off", Arg(twice, "--flash_attn"));
        Assert.Equal(1, Count(twice, "-ctk", "--cache-type-k"));
        Assert.Equal("f16", Arg(twice, "--cache-type-k"));
        Assert.Equal(1, Count(twice, "--context-shift", "--no-context-shift"));
        Assert.Contains("--context-shift", twice.Args);
        Assert.Equal(1, Count(twice, "-s", "--seed"));
        Assert.Equal("7", Arg(twice, "--seed"));
        Assert.Equal("20", Arg(twice, "--top-k"));
        // a model's -fa without a value (older builds) and the settings' with one: the settings'
        tunedModel.Args = ["-fa"];
        Assert.Equal(["-fa", "on"], Plan(ModelRoles.Chat, tunedModel, p, [Cpu], new RuntimeOverrides(ExtraArgs: ["-fa", "on"])).Args.SkipWhile(a => a != "-fa").ToArray());
        // what llama-server adds up is given once with all of it: tensor overrides as one list (the later first, winning where
        // both name a tensor), the template's arguments as one object (a later key over an earlier)
        tunedModel.Args = ["-ot", "ffn_up=CPU", "--chat-template-kwargs", "{\"enable_thinking\":false,\"a\":1}"];
        var summed = Plan(ModelRoles.Chat, tunedModel, p, [Cpu], new RuntimeOverrides(ExtraArgs:
            ["--override-tensor", "ffn_down=CPU", "--chat-template-kwargs", "{\"a\":2}"]));
        Assert.Equal(1, Count(summed, "-ot", "--override-tensor"));
        Assert.Equal("ffn_down=CPU,ffn_up=CPU", Arg(summed, "--override-tensor"));
        Assert.Equal(1, Count(summed, "--chat-template-kwargs"));
        Assert.Equal("{\"enable_thinking\":false,\"a\":2}", Arg(summed, "--chat-template-kwargs"));
    }

    [Fact]
    public void MissingRuntimeOrTooBigModelIsAnError()
    {
        var p = Profile("laptop", 8_192, 4);
        Assert.False(Plan(ModelRoles.Chat, Chat3B, p, []).Ok);
        var huge = new ModelEntry { Name = "huge", File = "huge.gguf", Role = ModelRoles.Chat, Size = 40_000L * 1024 * 1024, Layers = 80 };
        Assert.Contains("بزرگ", Plan(ModelRoles.Chat, huge, p, [Cpu]).Error);
    }

    [Fact]
    public void ParsesListDevices()
    {
        const string output = """
            ggml_vulkan: Found 2 Vulkan devices:
            Available devices:
              CUDA0: NVIDIA GeForce RTX 4090 (24563 MiB, 23012 MiB free)
              Vulkan0: NVIDIA GeForce RTX 4090 (24576 MiB, 24576 MiB free)
              Vulkan1: llvmpipe (LLVM 15.0.7, 256 bits) (8000 MiB, 8000 MiB free)
            """;
        var devices = LlamaDevices.Parse(output);
        Assert.Equal(2, devices.Count);
        Assert.Equal(new LlamaDevice("CUDA", 0, "NVIDIA GeForce RTX 4090", 24563, 23012), devices[0]);
        Assert.Equal("Vulkan0", devices[1].Id);
        Assert.Empty(LlamaDevices.Parse("Available devices:\n"));
    }

    [Fact]
    public void ReadsGgufHeaders()
    {
        var path = Path.Combine(Path.GetTempPath(), $"raval-gguf-{Guid.NewGuid():N}.gguf");
        try
        {
            GgufFiles.Write(path, "qwen3", layers: 28, ctx: 40960, embedding: 2048, heads: 16, kvHeads: 8, name: "Qwen3 1.7B");
            var info = Gguf.Read(path);
            Assert.Equal("qwen3", info.Architecture);
            Assert.Equal("Qwen3 1.7B", info.Name);
            Assert.Equal("apache-2.0", info.License);
            Assert.Equal(28, info.Layers);
            Assert.Equal(40960, info.ContextLength);
            Assert.True(info.HasChatTemplate);
            Assert.Equal(28L * 8 * (128 + 128) * 2, info.KvBytesPerToken);
            Assert.False(info.IsEncoder);
            Assert.True(Gguf.IsGguf(path));
            File.WriteAllText(path, "not a model");
            Assert.False(Gguf.IsGguf(path));
            Assert.Throws<InvalidDataException>(() => Gguf.Read(path));
        }
        finally { File.Delete(path); }
    }
}

public class ModelRegistryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "raval-models-" + Guid.NewGuid().ToString("N"));
    private readonly RavalOptions _options;
    private readonly ModelRegistry _registry;

    public ModelRegistryTests()
    {
        _options = new RavalOptions { DataDir = _dir };
        _registry = new ModelRegistry(_options, null, "standard");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static byte[] Model(string arch = "qwen3", int? pooling = null)
    {
        var tmp = Path.GetTempFileName();
        try
        {
            GgufFiles.Write(tmp, arch, layers: 4, ctx: 4096, embedding: 1024, padding: 2048, pooling: pooling);
            return File.ReadAllBytes(tmp);
        }
        finally { File.Delete(tmp); }
    }

    [Fact]
    public async Task UploadRegistersHashesAndActivates()
    {
        var bytes = Model();
        var entry = await _registry.SaveUpload(new MemoryStream(bytes), "Qwen3-1.7B-Instruct-Q4_K_M.gguf", new ModelImport(null, "Qwen3 کوچک", null, "Apache-2.0", null, null, null, null), bytes.Length);
        Assert.Equal("qwen3-1.7b-instruct-q4_k_m", entry.Name);
        Assert.Equal(ModelRoles.Chat, entry.Role);
        Assert.True(entry.Active);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), entry.Sha256);
        Assert.Equal(4, entry.Layers);
        Assert.Equal("lite", entry.Tier);
        Assert.True(File.Exists(Path.Combine(_options.ModelsDir, "Qwen3-1.7B-Instruct-Q4_K_M.gguf")));

        // the manifest is the source of truth for another reader (the CLI, a restarted service)
        var other = new ModelRegistry(_options);
        var listed = Assert.Single(await other.List());
        Assert.Equal(entry.Sha256, listed.Sha256);
        Assert.Equal("Apache-2.0", listed.Licence);
        Assert.Equal(entry.Name, other.Active(ModelRoles.Chat)!.Name);

        await Assert.ThrowsAsync<ApiException>(() => _registry.SaveUpload(new MemoryStream("not a model"u8.ToArray()), "x.gguf", new ModelImport(null, null, null, null, null, null, null, null), null));
        await Assert.ThrowsAsync<ApiException>(() => _registry.SaveUpload(new MemoryStream(bytes), "model.bin", new ModelImport(null, null, null, null, null, null, null, null), null));
        Assert.Empty(Directory.GetFiles(_options.ModelsDir, "*.part"));
    }

    [Fact]
    public async Task FolderFilesAreFoundRegisteredAndActivatedPerRole()
    {
        Directory.CreateDirectory(_options.ModelsDir);
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "qwen3-8b-instruct.gguf"), Model());
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "bge-m3-Q8_0.gguf"), Model("bert"));
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "bge-reranker-v2-m3.gguf"), Model("bert", pooling: 4));
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "big-00001-of-00002.gguf"), Model());
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "big-00002-of-00002.gguf"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "mmproj-qwen.gguf"), Model());
        var unlisted = _registry.UnlistedFiles();
        Assert.Equal(4, unlisted.Count);
        Assert.Contains(unlisted, f => f.File == "big-00001-of-00002.gguf" && f.Size > 4096);
        Assert.Equal(ModelRoles.Embed, unlisted.Single(f => f.File.StartsWith("bge-m3")).SuggestedRole);
        Assert.Equal(ModelRoles.Rerank, unlisted.Single(f => f.File.StartsWith("bge-reranker")).SuggestedRole);

        Assert.Equal(4, await _registry.RegisterUnlisted());
        Assert.Empty(_registry.UnlistedFiles());
        var embed = _registry.Active(ModelRoles.Embed)!;
        Assert.Equal("bge-m3-q8_0", embed.Name);
        Assert.Equal(1024, embed.Dims);
        Assert.NotNull(_registry.Active(ModelRoles.Rerank));
        // two chat models: the first registered is active; switching keeps one active per role
        var chats = (await _registry.List()).Where(m => m.Role == ModelRoles.Chat).ToList();
        Assert.Equal(2, chats.Count);
        Assert.Single(chats, m => m.Active);
        var other = chats.Single(m => !m.Active);
        await _registry.Activate(other.Name);
        Assert.Equal(other.Name, _registry.Active(ModelRoles.Chat)!.Name);
        Assert.Single(await _registry.List(), m => m.Role == ModelRoles.Chat && m.Active);
        // background hashing fills in the SHA-256
        await Wait.Until(() => _registry.List().Result.All(m => m.Sha256 is not null), 10_000, "hashes");
    }

    [Fact]
    public async Task VerifyDetectsATamperedFileAndRemoveDeletesIt()
    {
        var bytes = Model();
        var entry = await _registry.SaveUpload(new MemoryStream(bytes), "m.gguf", new ModelImport("m1", null, "chat", null, null, null, null, true), null);
        Assert.Equal("ok", (await _registry.Verify("m1")).Status);
        var path = Path.Combine(_options.ModelsDir, "m.gguf");
        await using (var f = File.OpenWrite(path)) { f.Seek(-10, SeekOrigin.End); f.Write([1, 2, 3]); }
        Assert.Equal("corrupt", (await _registry.Verify("m1")).Status);
        Assert.Null(_registry.Active(ModelRoles.Chat)); // a corrupt model never starts
        await _registry.Remove(entry.Name, deleteFile: true);
        Assert.False(File.Exists(path));
        Assert.Empty(await _registry.List());
    }

    [Fact]
    public async Task RefusedUploadLeavesNoFileBehind()
    {
        var bert = Model("bert");
        // an embedding model uploaded as a chat model: refused once the whole file is in
        var e = await Assert.ThrowsAsync<ApiException>(() => _registry.SaveUpload(new MemoryStream(bert), "bge-m3-Q8_0.gguf",
            new ModelImport(null, null, ModelRoles.Chat, null, null, null, null, null), bert.Length));
        Assert.Equal(400, e.Status);
        Assert.False(File.Exists(Path.Combine(_options.ModelsDir, "bge-m3-Q8_0.gguf")));
        Assert.Empty(_registry.UnlistedFiles());
        // the retry with the right role is not "a file with this name exists"
        var entry = await _registry.SaveUpload(new MemoryStream(bert), "bge-m3-Q8_0.gguf", new ModelImport(null, null, ModelRoles.Embed, null, null, null, null, null), bert.Length);
        Assert.Equal(ModelRoles.Embed, entry.Role);
        // an API client's unknown role or bad name: refused, nothing left either
        await Assert.ThrowsAsync<ApiException>(() => _registry.SaveUpload(new MemoryStream(Model()), "x.gguf", new ModelImport(null, null, "foo", null, null, null, null, null), null));
        await Assert.ThrowsAsync<ApiException>(() => _registry.SaveUpload(new MemoryStream(Model()), "y.gguf", new ModelImport("Bad Name!", null, null, null, null, null, null, null), null));
        // registered but models.json cannot be written: the file does not stay behind unlisted either
        Directory.CreateDirectory(_registry.ManifestPath + ".tmp");
        await Assert.ThrowsAnyAsync<Exception>(() => _registry.SaveUpload(new MemoryStream(Model()), "z.gguf", new ModelImport(null, null, null, null, null, null, null, null), null));
        Directory.Delete(_registry.ManifestPath + ".tmp");
        Assert.Equal(["bge-m3-Q8_0.gguf"], Directory.GetFiles(_options.ModelsDir, "*.gguf").Select(Path.GetFileName));
        Assert.Empty(Directory.GetFiles(_options.ModelsDir, "*.part"));
        Assert.Single(await _registry.List());
    }

    [Fact]
    public async Task RefusedCliImportKeepsTheSourceFile()
    {
        var source = Path.Combine(_dir, "downloads", "bge-m3.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllBytes(source, Model("bert"));
        var chat = new ModelImport(null, null, ModelRoles.Chat, null, null, null, null, null);
        await Assert.ThrowsAsync<ApiException>(() => _registry.ImportFile(source, chat, move: true));
        await Assert.ThrowsAsync<ApiException>(() => _registry.ImportFile(source, chat, move: false));
        Assert.True(File.Exists(source)); // `raval models import --move` refused: the file is where it was
        Assert.False(File.Exists(Path.Combine(_options.ModelsDir, "bge-m3.gguf")));
        var entry = await _registry.ImportFile(source, new ModelImport(null, null, ModelRoles.Embed, null, null, null, null, null), move: true);
        Assert.Equal(ModelRoles.Embed, entry.Role);
        Assert.False(File.Exists(source));
        Assert.True(File.Exists(Path.Combine(_options.ModelsDir, "bge-m3.gguf")));
    }

    [Fact]
    public async Task FailedFileDeleteKeepsTheModelListed()
    {
        var path = Path.Combine(_options.ModelsDir, "locked", "m.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Model());
        await _registry.RegisterExisting("locked/m.gguf", new ModelImport("m1", null, "chat", null, null, null, null, true));
        await Wait.Until(() => _registry.List().Result.Single().Sha256 is not null, what: "hashed");
        using (var hold = Undeletable.Hold(path))
        {
            if (hold is null) return; // nothing on this machine keeps a file from being deleted
            var e = await Assert.ThrowsAsync<ApiException>(() => _registry.Remove("m1", deleteFile: true));
            Assert.Equal(409, e.Status);
            Assert.True(File.Exists(path));
            // still listed, here and for the next reader, and the delete can be tried again
            Assert.Equal("m1", Assert.Single(await _registry.List()).Name);
            Assert.Equal("m1", _registry.Active(ModelRoles.Chat)?.Name);
            Assert.Equal("m1", Assert.Single(await new ModelRegistry(_options).List()).Name);
        }
        await _registry.Remove("m1", deleteFile: true);
        Assert.False(File.Exists(path));
        Assert.Empty(await _registry.List());
    }

    [Fact]
    public async Task ChangeThatCannotBeSavedIsUndoneInMemory()
    {
        await _registry.SaveUpload(new MemoryStream(Model()), "a.gguf", new ModelImport("a", null, "chat", null, null, null, null, true), null);
        await _registry.SaveUpload(new MemoryStream(Model()), "b.gguf", new ModelImport("b", null, "chat", null, null, null, null, false), null);
        // models.json cannot be written (here its temporary file's name is taken by a folder)
        Directory.CreateDirectory(_registry.ManifestPath + ".tmp");
        await Assert.ThrowsAnyAsync<Exception>(() => _registry.Activate("b"));
        Assert.Equal("a", _registry.Active(ModelRoles.Chat)?.Name); // the list in memory agrees with the file
        Directory.Delete(_registry.ManifestPath + ".tmp");
        await _registry.Activate("b");
        Assert.Equal("b", _registry.Active(ModelRoles.Chat)?.Name);
    }

    [Fact]
    public async Task ImportTakesOnlyFilesInsideTheModelsFolder()
    {
        var dir = _options.ModelsDir;
        Assert.True(ModelRegistry.IsInside(dir, Path.GetFullPath(Path.Combine(dir, "sub", "x.gguf"))));
        // a sibling folder whose name starts with the models folder's is not inside it
        Assert.False(ModelRegistry.IsInside(dir, Path.GetFullPath(dir + "-old/x.gguf")));
        Assert.False(ModelRegistry.IsInside(dir, Path.GetFullPath(dir)));

        // POST /models/import with the sibling's full path (on Windows "C:/ProgramData/Raval/models-old/x.gguf")
        var sibling = Path.GetFullPath(dir + "-old/x.gguf");
        Directory.CreateDirectory(Path.GetDirectoryName(sibling)!);
        File.WriteAllBytes(sibling, Model());
        await Assert.ThrowsAsync<ApiException>(() => _registry.RegisterExisting(sibling.Replace('\\', '/'), new ModelImport(null, null, "chat", null, null, null, null, null)));
        await Assert.ThrowsAsync<ApiException>(() => _registry.RegisterExisting("../models-old/x.gguf", new ModelImport(null, null, "chat", null, null, null, null, null)));
        Assert.Empty(await _registry.List());
    }

    [Fact]
    public async Task HandWrittenManifestIsAccepted()
    {
        Directory.CreateDirectory(_options.ModelsDir);
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "chat.gguf"), Model());
        await File.WriteAllTextAsync(Path.Combine(_options.ModelsDir, "models.json"), """
            {
              // written by the installer
              "models": [
                { "name": "Qwen3-Chat", "file": "chat.gguf", "role": "chat", "license": "Apache-2.0", "ctx": 8192, "args": ["--jinja"], "active": true, },
                { "name": "gone", "file": "missing.gguf", "role": "embed" },
                { "name": "escape", "file": "../../etc/passwd", "role": "chat" }
              ]
            }
            """);
        var list = await _registry.List();
        Assert.DoesNotContain(list, m => m.Name == "escape");
        var chat = list.Single(m => m.File == "chat.gguf");
        Assert.Equal("qwen3-chat", chat.Name);
        Assert.Equal("Apache-2.0", chat.Licence);
        Assert.Equal(8192, chat.Ctx);
        Assert.Equal(["--jinja"], chat.Args!);
        Assert.Equal("missing", list.Single(m => m.File == "missing.gguf").Status);
        Assert.Null(_registry.Active(ModelRoles.Embed));
    }

    [Fact]
    public async Task UnreadableManifestIsNeverOverwritten()
    {
        Directory.CreateDirectory(_options.ModelsDir);
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "qwen3-4b.gguf"), Model());
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "qwen3-1.7b.gguf"), Model());
        // a hand edit with a Windows path: "\Q" is not a valid JSON escape
        const string broken = """
            { "models": [ { "name": "qwen3-4b", "file": "qwen\Qwen3-4B.gguf", "role": "chatLarge", "sha256": "ab12", "args": ["--jinja"], "active": true } ] }
            """;
        var path = Path.Combine(_options.ModelsDir, "models.json");
        await File.WriteAllTextAsync(path, broken);

        // the service start registers unlisted files: with an unreadable list every file would look unlisted
        Assert.Equal(0, await _registry.RegisterUnlisted());
        Assert.Equal(broken, await File.ReadAllTextAsync(path));
        Assert.Contains("models.json", _registry.ManifestError);
        Assert.Empty(_registry.UnlistedFiles());
        Assert.Null(_registry.Active(ModelRoles.Chat));
        var refused = await Assert.ThrowsAsync<ApiException>(() => _registry.Activate("qwen3-4b"));
        Assert.Equal(409, refused.Status);
        Assert.Contains("models.json", refused.Message);
        Assert.Equal(broken, await File.ReadAllTextAsync(path));

        // fixed by hand: read again
        await File.WriteAllTextAsync(path, """{ "models": [ { "name": "qwen3-4b", "file": "qwen3-4b.gguf", "role": "chat", "active": true } ] }""");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(5));
        Assert.Equal("qwen3-4b", _registry.Active(ModelRoles.Chat)?.Name);
        Assert.Null(_registry.ManifestError);
        Assert.Equal(1, await _registry.RegisterUnlisted());
    }

    [Fact]
    public async Task ManifestOfSetupIsAccepted()
    {
        // `raval setup` (models beside the installer), `raval models import` and the model pack write App/Cli/ModelsManifest's
        // spelling: sizeBytes, contextLength, license
        Directory.CreateDirectory(_options.ModelsDir);
        File.WriteAllBytes(Path.Combine(_options.ModelsDir, "chat.gguf"), Model());
        await File.WriteAllTextAsync(Path.Combine(_options.ModelsDir, "models.json"), """
            { "models": [ { "name": "qwen3-1.7b", "file": "chat.gguf", "role": "chat", "sizeBytes": 1107409472, "contextLength": 40960,
                            "license": "Apache-2.0", "active": true } ] }
            """);
        var chat = Assert.Single(await _registry.List());
        Assert.Equal(1107409472, chat.SizeBytes);
        Assert.Equal("Apache-2.0", chat.Licence);
        Assert.True(chat.Active);
        Assert.Equal("chat.gguf", _registry.Active(ModelRoles.Chat)?.File);
    }
}

/// <summary>The supervisor with fake processes: lazy load, ready on /health, idle unload, crash restart, admin stop.</summary>
public class LlamaRuntimeTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "raval-runtime-" + Guid.NewGuid().ToString("N"));
    private readonly FakeNetwork _net = new();
    private readonly FakeResources _res = new();
    private readonly ManualTime _time = new();
    private FakeProcessHost _host = null!;
    private HardwareProfile _profile = null!;
    private ModelRegistry _registry = null!;
    private AiSettingsCache _settings = null!;
    private LlamaRuntime _runtime = null!;
    private readonly CancellationTokenSource _stop = new();

    public async Task InitializeAsync()
    {
        var options = new RavalOptions { DataDir = _dir, Ai = { LlamaDir = Path.Combine(_dir, "llama"), BasePort = 31000 + Random.Shared.Next(0, 300) * 20 } };
        Directory.CreateDirectory(Path.Combine(_dir, "llama", "cpu"));
        await File.WriteAllTextAsync(Path.Combine(_dir, "llama", "cpu", LlamaDevices.ExeName), "fake");
        GgufFiles.Write(Path.Combine(options.ModelsDir, "chat-a.gguf"), "qwen3", layers: 4, ctx: 8192, padding: 1024);
        var profile = _profile = HardwareProfile.From(new HardwareInfo("test", "h", 8, 4, true, false, 16_384, 12_000, 100_000, []), new RavalOptions { Resources = { Profile = "small" } });
        _registry = new ModelRegistry(options, null, profile.ModelTier);
        _settings = new AiSettingsCache(_ => Task.FromResult(new AiSettings())); // never refreshed: the test sets them
        _settings.Set(new AiSettings { PreloadChat = false, IdleUnloadMinutes = 5, UnloadIdleOnlyUnderPressure = true });
        _host = new FakeProcessHost(_net) { LoadingChecks = 1 };
        _runtime = new LlamaRuntime(options, profile, _registry, _settings, _res, _host, _net.Factory(), _time, NullLogger<LlamaRuntime>.Instance);
        await _runtime.StartAsync(_stop.Token);
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Unloaded, what: "model found, lazily loadable");
    }

    public async Task DisposeAsync()
    {
        _stop.Cancel();
        await _runtime.StopAsync(CancellationToken.None);
        try { Directory.Delete(_dir, true); } catch { }
    }

    private async Task Ready()
    {
        _runtime.EnsureStarted(ModelRoles.Chat);
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Ready, 10_000, "chat ready");
    }

    [Fact]
    public async Task LoadsLazilyAndServesOnItsPort()
    {
        Assert.Equal(TargetState.Unloaded, _runtime.Availability(ModelRoles.Chat).State);
        Assert.Empty(_host.Started);
        _runtime.EnsureStarted(ModelRoles.Chat);
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State is RoleState.Loading or RoleState.Ready, what: "loading");
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Ready, 10_000, "ready");
        var plan = Assert.Single(_host.Started);
        Assert.Equal("cpu", plan.Backend);
        Assert.Equal(2, plan.Parallel);
        var view = _runtime.View(ModelRoles.Chat);
        Assert.Equal(plan.Port, view.Port);
        Assert.Equal(plan.Args[plan.Args.ToList().IndexOf("--api-key") + 1], view.ApiKey);
        Assert.True(_host.Current(ModelRoles.Chat)!.Server.HealthCalls >= 2); // answered "loading" first
        Assert.Equal(TargetState.Ready, _runtime.Availability(ModelRoles.Chat).State);
        // no model for embeddings: that role stays off
        Assert.Equal(RoleState.Off, _runtime.View(ModelRoles.Embed).State);
    }

    [Fact]
    public async Task IdleModelIsUnloadedOnlyUnderPressure()
    {
        await Ready();
        var process = _host.Current(ModelRoles.Chat)!;
        _time.Advance(TimeSpan.FromMinutes(10));
        await _runtime.Supervise();
        Assert.Equal(RoleState.Ready, _runtime.View(ModelRoles.Chat).State); // normal memory: kept

        _runtime.Begin(ModelRoles.Chat); // a call in flight is never cut
        _res.Pressure = Pressure.High;
        await _runtime.Supervise();
        Assert.Equal(RoleState.Ready, _runtime.View(ModelRoles.Chat).State);
        _runtime.End(ModelRoles.Chat);

        _time.Advance(TimeSpan.FromMinutes(10));
        await _runtime.Supervise();
        Assert.Equal(RoleState.Unloaded, _runtime.View(ModelRoles.Chat).State);
        Assert.True(process.Killed);
        // the next call loads it again
        _res.Pressure = Pressure.Normal;
        await Ready();
        Assert.Equal(2, _host.Started.Count);
    }

    [Fact]
    public async Task CrashRestartsWithBackoff()
    {
        await Ready();
        _host.Current(ModelRoles.Chat)!.Crash();
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Backoff, what: "backoff");
        Assert.Equal(TargetState.Loading, _runtime.Availability(ModelRoles.Chat).State); // callers wait, not fail
        Assert.Single(_host.Started);
        _time.Advance(TimeSpan.FromSeconds(2));
        await _runtime.Supervise();
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Ready, 10_000, "restarted");
        Assert.Equal(2, _host.Started.Count);
        Assert.Equal(1, _runtime.Snapshot().Roles.Single(r => r.Role == ModelRoles.Chat).Restarts);
    }

    [Fact]
    public async Task CrashWithoutOutputIsReportedWithItsExitCode()
    {
        await Ready();
        var process = _host.Current(ModelRoles.Chat)!;
        // Windows' loader stops a llama-server whose CUDA or Visual C++ DLL is missing before it prints anything
        process.Output = [];
        process.Crash(unchecked((int)0xC0000135));
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Backoff, what: "backoff");
        Assert.Contains("0xC0000135", _runtime.View(ModelRoles.Chat).Message);

        _time.Advance(TimeSpan.FromSeconds(2));
        await _runtime.Supervise();
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Ready, 10_000, "restarted");
        var second = _host.Current(ModelRoles.Chat)!;
        second.Output = [];
        second.Crash(3);
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Backoff, what: "backoff again");
        Assert.EndsWith("کد خروج 3", _runtime.View(ModelRoles.Chat).Message);
    }

    [Fact]
    public async Task AdministratorStopAndStart()
    {
        await Ready();
        await _runtime.Stop(ModelRoles.Chat);
        Assert.Equal(RoleState.Stopped, _runtime.View(ModelRoles.Chat).State);
        Assert.Equal(TargetState.Unavailable, _runtime.Availability(ModelRoles.Chat).State);
        _runtime.EnsureStarted(ModelRoles.Chat); // no lazy start after an explicit stop
        await Task.Delay(100);
        Assert.Equal(RoleState.Stopped, _runtime.View(ModelRoles.Chat).State);
        await _runtime.Start(ModelRoles.Chat);
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).State == RoleState.Ready, 10_000, "started again");
    }

    [Fact]
    public async Task RestartPlansWithTheMemoryTheOldProcessFreed()
    {
        // a model whose 2 × 8192 context needs about 4.3 GB of KV cache: it fits 8 GB free, not 8 GB minus itself
        GgufFiles.Write(Path.Combine(_registry.Dir, "chat-kv.gguf"), "qwen3", layers: 64, ctx: 32768, embedding: 4096, heads: 32, kvHeads: 8, padding: 1024);
        await _registry.RegisterExisting("chat-kv.gguf", new ModelImport("chat-kv", null, "chat", null, null, null, null, true));
        await Wait.Until(() => _runtime.View(ModelRoles.Chat).Model?.Name == "chat-kv", what: "chat-kv picked");
        // the machine: 8 GB free less what the running llama-servers hold; the governor samples it every 2 s
        _res.FreshRam = () => 8_000 - _host.Processes.Values.Where(p => !p.HasExited).Sum(p => p.Plan.EstimatedRamMb);
        _res.AvailableRamMb = 8_000;
        await Ready();
        var cold = _host.Started.Last();
        Assert.Equal(8192, cold.ContextPerSlot);
        Assert.Equal(2, cold.Parallel);

        // the last sample was taken while the model ran; the restart plans right after the old process exited
        _res.AvailableRamMb = 8_000 - cold.EstimatedRamMb;
        await _runtime.Restart(ModelRoles.Chat);
        var again = _host.Started.Last();
        Assert.NotSame(cold, again);
        Assert.Equal(cold.ContextPerSlot, again.ContextPerSlot);
        Assert.Equal(cold.Parallel, again.Parallel);
        Assert.Equal(cold.Warnings, again.Warnings);
    }

    [Fact]
    public async Task UnreadableManifestAtStartIsKeptAndTheRolesSayWhy()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-runtime-" + Guid.NewGuid().ToString("N"));
        var options = new RavalOptions { DataDir = dir, Ai = { LlamaDir = Path.Combine(_dir, "llama"), BasePort = 33000 + Random.Shared.Next(0, 300) * 20 } };
        GgufFiles.Write(Path.Combine(options.ModelsDir, "chat-a.gguf"), "qwen3", layers: 4, ctx: 8192, padding: 1024);
        var manifest = Path.Combine(options.ModelsDir, "models.json");
        const string broken = """
            { "models": [ { "name": "chat-a", "file": "models\chat-a.gguf", "role": "chat", "sha256": "ab12", "active": true } ] }
            """;
        await File.WriteAllTextAsync(manifest, broken);
        var registry = new ModelRegistry(options, null, _profile.ModelTier);
        var runtime = new LlamaRuntime(options, _profile, registry, _settings, _res, _host, _net.Factory(), _time, NullLogger<LlamaRuntime>.Instance);
        try
        {
            await runtime.StartAsync(CancellationToken.None);
            await Wait.Until(() => runtime.View(ModelRoles.Chat).Message?.Contains("models.json") == true, what: "the role says why it has no model");
            Assert.Equal(RoleState.Off, runtime.View(ModelRoles.Chat).State);
            Assert.Equal(broken, await File.ReadAllTextAsync(manifest)); // not rewritten from guesses

            // fixed by hand: the service follows the file once it reads it again (the models page lists every 10 s)
            await File.WriteAllTextAsync(manifest, """{ "models": [ { "name": "chat-a", "file": "chat-a.gguf", "role": "chat", "active": true } ] }""");
            File.SetLastWriteTimeUtc(manifest, DateTime.UtcNow.AddSeconds(5));
            Assert.Single(await registry.List());
            await Wait.Until(() => runtime.View(ModelRoles.Chat).State == RoleState.Unloaded, what: "the role follows the fixed list");
        }
        finally
        {
            await runtime.StopAsync(CancellationToken.None);
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    private LlamaBuild Vulkan(long freeMb) =>
        new("vulkan", Path.Combine(_dir, "llama", "vulkan", LlamaDevices.ExeName), [new LlamaDevice("Vulkan", 0, "AMD Radeon RX 7600", 8176, freeMb)]);

    [Fact]
    public async Task GpuRedetectWhileAModelRunsDoesNotCountItsMemoryTwice()
    {
        var cpu = _runtime.Builds.Single(b => b.Backend == "cpu");
        _runtime.SetBuilds([Vulkan(1_500), cpu]);
        await Ready();
        var first = _host.Started.Last();
        Assert.Equal("vulkan", first.Backend);
        Assert.True(first.FullOffload);

        // «شناسایی دوبارهٔ GPU» while the model runs: the device's free memory now leaves out what the model holds
        _runtime.TakeProbe([Vulkan(1_500 - first.EstimatedVramMb), cpu]);
        await _runtime.Restart(ModelRoles.Chat);
        var again = _host.Started.Last();
        Assert.NotSame(first, again);
        Assert.Equal("vulkan", again.Backend);
        Assert.True(again.FullOffload, string.Join(" | ", again.Warnings));
    }

    [UnixFact("the stand-in llama-server is a shell script; Windows runs only a program named llama-server.exe")]
    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    public async Task CancelledGpuRedetectKeepsTheDevicesItHad()
    {
        var dir = Path.Combine(_dir, "llama", "vulkan");
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, LlamaDevices.ExeName);
        await File.WriteAllTextAsync(exe, "#!/bin/sh\nsleep \"$(cat \"$(dirname \"$0\")/delay\" 2>/dev/null || echo 0)\"\n"
            + "echo 'Available devices:'\necho '  Vulkan0: AMD Radeon RX 7600 (8176 MiB, 7900 MiB free)'\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await _runtime.RefreshDevices();
        Assert.Equal(7900, Assert.Single(_runtime.Builds.Single(b => b.Backend == "vulkan").Devices).FreeMb);

        // the administrator closes the page while the probe runs: that request is cancelled, the GPU is still there
        await File.WriteAllTextAsync(Path.Combine(dir, "delay"), "3");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _runtime.RefreshDevices(cts.Token));
        var vulkan = _runtime.Builds.Single(b => b.Backend == "vulkan");
        Assert.Null(vulkan.ProbeError);
        Assert.Equal(7900, Assert.Single(vulkan.Devices).FreeMb);
    }

    [Fact]
    public async Task SwitchingTheActiveModelRestartsTheRole()
    {
        await Ready();
        GgufFiles.Write(Path.Combine(_registry.Dir, "chat-b.gguf"), "qwen3", layers: 4, ctx: 8192, padding: 1024);
        var b = await _registry.RegisterExisting("chat-b.gguf", new ModelImport("chat-b", null, "chat", null, null, null, null, false));
        Assert.False(b.Active);
        await _registry.Activate("chat-b");
        await Wait.Until(() => _host.Started.Count == 2 && _runtime.View(ModelRoles.Chat).State == RoleState.Ready, 10_000, "restarted with chat-b");
        Assert.Equal("chat-b", _runtime.View(ModelRoles.Chat).Model!.Name);
        Assert.EndsWith("chat-b.gguf", _host.Started.Last().Args[1]);
    }
}

/// <summary>A fact that can only run on Unix (a Unix stand-in program, a Linux file tree): on Windows it is reported as
/// skipped, with the reason, rather than passing without running.</summary>
public sealed class UnixFactAttribute : FactAttribute
{
    public UnixFactAttribute(string windows)
    {
        if (OperatingSystem.IsWindows()) Skip = windows;
    }
}
