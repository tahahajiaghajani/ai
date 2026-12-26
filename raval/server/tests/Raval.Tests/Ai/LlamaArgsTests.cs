using Raval.App;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Runtime;

namespace Raval.Tests.Ai;

/// <summary>Administrators tune the bundled llama-server with extra arguments, but can never open it to the network,
/// add an API key or make it read, write or fetch files with the service account's rights.</summary>
public class LlamaArgsTests
{
    [Fact]
    public void TuningOptionsPass()
    {
        string[] args = ["--jinja", "-fa", "on", "--reasoning-budget", "-1", "-ctk", "q8_0", "--temp", "0.6", "-ot", "exps=CPU", "-lm", "mmap+mlock", "--load-mode", "none"];
        var (allowed, rejected) = LlamaServerArgs.Split(args);
        Assert.Equal(args, allowed);
        Assert.Empty(rejected);
        Assert.Empty(LlamaServerArgs.Errors(args, "extraArgs"));
    }

    /// <summary>Options the bundled llama.cpp build (packaging/deps.json) no longer knows stop llama-server at start
    /// («invalid argument»), and the settings' arguments go to every role: refused on save, dropped at launch.</summary>
    [Theory]
    [InlineData("--mlock", null)]
    [InlineData("--no-mmap", null)]
    [InlineData("-dt", "0.1")]
    [InlineData("--defrag-thold", "0.1")]
    [InlineData("--attention", "causal")]
    public void OptionsTheBundledBuildDoesNotKnowAreRefused(string option, string? value)
    {
        string[] args = value is null ? ["--jinja", option] : ["--jinja", option, value];
        var (allowed, rejected) = LlamaServerArgs.Split(args);
        Assert.Equal(["--jinja"], allowed);
        Assert.Equal(value is null ? [option] : [option, value], rejected);
        var refused = Assert.Throws<ApiException>(() => LlamaServerArgs.Validate(args, "extraArgs"));
        Assert.Contains(option, Assert.Single(refused.Errors!["extraArgs"]));
    }

    /// <summary>
    /// Flash attention takes a value in the bundled build, in lower case: without one it reads the next argument as its
    /// value and stops (or, last, finds none). Saving it without one is refused; one stored so — older builds took none,
    /// meaning on — goes as «on», and a value in capitals in lower case.
    /// </summary>
    [Fact]
    public void FlashAttentionGoesWithItsValue()
    {
        foreach (var bare in new[] { new[] { "-fa" }, ["--jinja", "--flash-attn"], ["--flash-attn", "--temp", "0.5"], ["--flash_attn", "yes"] })
        {
            var refused = Assert.Throws<ApiException>(() => LlamaServerArgs.Validate(bare, "extraArgs"));
            Assert.Contains(refused.Errors!["extraArgs"], m => m.Contains("on، off یا auto"));
        }
        LlamaServerArgs.Validate(["-fa", "on"], "extraArgs");
        LlamaServerArgs.Validate(["--flash-attn", "AUTO", "--jinja"], "extraArgs");

        Assert.Equal(["-fa", "on"], LlamaServerArgs.Split(["-fa"]).Allowed);
        Assert.Equal(["-fa", "on", "--jinja"], LlamaServerArgs.Split(["-fa", "--jinja"]).Allowed);
        Assert.Equal(["--flash-attn", "auto"], LlamaServerArgs.Split(["--flash-attn", "AUTO"]).Allowed);
        Assert.Equal(["--flash-attn", "off"], LlamaServerArgs.Split(["--flash-attn", "off"]).Allowed);
    }

    /// <summary>Settings saved by an earlier version with options the bundled build refuses still start every role: those
    /// options are dropped (and said so), a bare flash attention goes with «on».</summary>
    [Fact]
    public void ArgumentsStoredEarlierStillStartTheRuntime()
    {
        var profile = HardwareProfile.From(new HardwareInfo("test", "host", 8, 4, true, false, 16_384, 12_000, 500_000, []),
            new RavalOptions { Resources = { Profile = "medium" } });
        var model = new ModelEntry
        {
            Name = "chat-q4", File = "chat.gguf", Role = ModelRoles.Chat, Size = 2_000L * 1024 * 1024, Layers = 28, TrainCtx = 32768,
            KvBytesPerToken = 28L * 2 * 256 * 2, Args = ["--mlock", "-dt", "0.1"],
        };
        var plan = LaunchPlanner.Plan(new PlanInput(ModelRoles.Chat, model, "/data/models/chat.gguf", profile, [new LlamaBuild("cpu", "/opt/llama/cpu/llama-server", [])],
            new RuntimeOverrides(ExtraArgs: ["--no-mmap", "--attention", "causal", "--jinja", "-fa"]), 18080, "secret-key", 12_000, 0));
        Assert.True(plan.Ok, plan.Error);
        foreach (var gone in new[] { "--mlock", "-dt", "0.1", "--no-mmap", "--attention", "causal" }) Assert.DoesNotContain(gone, plan.Args);
        Assert.Contains("--jinja", plan.Args);
        Assert.Equal("on", plan.Args[plan.Args.ToList().IndexOf("-fa") + 1]);
        Assert.Contains(plan.Warnings, w => w.Contains("--mlock") && w.Contains("--no-mmap"));
    }

    [Theory]
    [InlineData("--host", "0.0.0.0")]
    [InlineData("--port", "80")]
    [InlineData("--api-key", "k")]
    [InlineData("--api_key", "k")]
    [InlineData("--api-key-file", "C:\\keys.txt")]
    [InlineData("--path", "C:\\")]
    [InlineData("--log-file", "C:\\raval\\wwwroot\\app.js")]
    [InlineData("-m", "C:\\other.gguf")]
    [InlineData("-mu", "http://lan-host/payload")]
    [InlineData("-hf", "org/model")]
    [InlineData("--rpc", "10.0.0.9:50052")]
    [InlineData("--chat-template-file", "C:\\raval\\raval.json")]
    [InlineData("--alias", "other")]
    [InlineData("-np", "64")]
    [InlineData("--host=0.0.0.0", null)]
    [InlineData("-v", null)]
    public void OptionsThatOpenTheRuntimeOrUseFilesAreRefused(string option, string? value)
    {
        var (allowed, rejected) = LlamaServerArgs.Split(value is null ? ["--jinja", option] : ["--jinja", option, value]);
        Assert.Equal(["--jinja"], allowed);
        Assert.Equal(value is null ? [option] : [option, value], rejected);
        Assert.Throws<ApiException>(() => LlamaServerArgs.Validate(["--jinja", option], "extraArgs"));
    }

    [Fact]
    public void AValueNeverCarriesAnOption()
    {
        // llama.cpp would take "--host" as the temperature: it is judged as the option it looks like, and the temperature,
        // left without a value, is not passed either
        var (allowed, rejected) = LlamaServerArgs.Split(["--temp", "--host", "0.0.0.0"]);
        Assert.Empty(allowed);
        Assert.Equal(["--temp", "--host", "0.0.0.0"], rejected);
    }

    /// <summary>The plan of a chat role with these extra arguments (as <see cref="ArgumentsStoredEarlierStillStartTheRuntime"/>).</summary>
    private static LaunchPlan PlanWith(params string[] extra)
    {
        var profile = HardwareProfile.From(new HardwareInfo("test", "host", 8, 4, true, false, 16_384, 12_000, 500_000, []),
            new RavalOptions { Resources = { Profile = "medium" } });
        var model = new ModelEntry
        {
            Name = "chat-q4", File = "chat.gguf", Role = ModelRoles.Chat, Size = 2_000L * 1024 * 1024, Layers = 28, TrainCtx = 32768,
            KvBytesPerToken = 28L * 2 * 256 * 2,
        };
        var plan = LaunchPlanner.Plan(new PlanInput(ModelRoles.Chat, model, "/data/models/chat.gguf", profile, [new LlamaBuild("cpu", "/opt/llama/cpu/llama-server", [])],
            new RuntimeOverrides(ExtraArgs: extra), 18080, "secret-key", 12_000, 0));
        Assert.True(plan.Ok, plan.Error);
        return plan;
    }

    /// <summary>
    /// The load mode (-lm, which replaced --mlock and --no-mmap) is one of the bundled build's: auto, none, mmap, mlock,
    /// mmap+mlock or dio, in lower case — the build stops at start on another value, one in capitals or none at all, for
    /// every role. One in capitals is passed in lower case; another, or none, is refused on save with the modes it may be,
    /// and dropped at launch, said so.
    /// </summary>
    [Fact]
    public void TheLoadModeIsOneTheBundledBuildKnows()
    {
        foreach (var mode in new[] { "auto", "none", "mmap", "mlock", "mmap+mlock", "dio" }) LlamaServerArgs.Validate(["-lm", mode], "extraArgs");
        LlamaServerArgs.Validate(["--load-mode", "MLOCK"], "extraArgs");
        Assert.Equal(["--load-mode", "mmap+mlock", "--jinja"], LlamaServerArgs.Split(["--load-mode", "MMAP+MLOCK", "--jinja"]).Allowed);

        foreach (var (args, said) in new (string[], string)[]
        {
            (["-lm", "mlock+mmap"], "‎-lm mlock+mmap‎ را نمی‌پذیرد"), (["--load-mode", "V"], "‎--load-mode V‎ را نمی‌پذیرد"),
            (["-lm"], "‎-lm‎ مقدار می‌خواهد"), (["-lm", "--jinja"], "‎-lm‎ مقدار می‌خواهد"),
        })
        {
            var refused = Assert.Throws<ApiException>(() => LlamaServerArgs.Validate(args, "extraArgs"));
            var message = Assert.Single(refused.Errors!["extraArgs"]);
            Assert.Contains(said, message);
            Assert.Contains("auto، none، mmap، mlock، mmap+mlock یا dio", message);
        }
        var (allowed, rejected) = LlamaServerArgs.Split(["-lm", "mlock+mmap", "--jinja"]);
        Assert.Equal(["--jinja"], allowed);
        Assert.Equal(["-lm", "mlock+mmap"], rejected);
        (allowed, rejected) = LlamaServerArgs.Split(["-lm", "--jinja"]);
        Assert.Equal(["--jinja"], allowed);
        Assert.Equal(["-lm"], rejected);

        // stored before the check: the runtime still starts, without it
        var bad = PlanWith("-lm", "mlock+mmap", "--jinja");
        Assert.DoesNotContain("-lm", bad.Args);
        Assert.DoesNotContain("mlock+mmap", bad.Args);
        Assert.Contains("--jinja", bad.Args);
        Assert.Contains(bad.Warnings, w => w.Contains("-lm mlock+mmap"));
        var capitals = PlanWith("-lm", "MLOCK");
        Assert.Equal("mlock", capitals.Args[capitals.Args.ToList().IndexOf("-lm") + 1]);
    }

    /// <summary>An option that takes a value, given none, is refused on save and never passed: llama-server would take the
    /// next argument as its value (another option, or one Raval plans) or stop at start.</summary>
    [Fact]
    public void AnOptionThatTakesAValueIsNeverPassedWithoutOne()
    {
        foreach (var args in new[] { new[] { "--temp" }, ["-t", "--jinja"], ["--jinja", "-ctk"] })
        {
            var refused = Assert.Throws<ApiException>(() => LlamaServerArgs.Validate(args, "extraArgs"));
            Assert.Contains(refused.Errors!["extraArgs"], m => m.Contains($"‎{args.First(a => a != "--jinja")}‎ مقدار می‌خواهد"));
        }
        var (allowed, rejected) = LlamaServerArgs.Split(["-t", "--jinja"]);
        Assert.Equal(["--jinja"], allowed);
        Assert.Equal(["-t"], rejected);
        LlamaServerArgs.Validate(["-t", "4", "--temp", "-0.5", "--jinja"], "extraArgs");

        var plan = PlanWith("--jinja", "-ctk");
        Assert.DoesNotContain("-ctk", plan.Args);
        Assert.Contains(plan.Warnings, w => w.Contains("-ctk"));
    }

    [Fact]
    public void TheLaunchKeepsTheRuntimeOnLoopbackBehindItsKey()
    {
        var profile = HardwareProfile.From(new HardwareInfo("test", "host", 8, 4, true, false, 16_384, 12_000, 500_000, []),
            new RavalOptions { Resources = { Profile = "medium" } });
        var model = new ModelEntry
        {
            Name = "chat-q4", File = "chat.gguf", Role = ModelRoles.Chat, Size = 2_000L * 1024 * 1024, Layers = 28, TrainCtx = 32768,
            KvBytesPerToken = 28L * 2 * 256 * 2,
            // stored before arguments were checked (models.json edited by hand, older versions)
            Args = ["-m", "C:\\other.gguf", "--temp", "0.5"],
        };
        var plan = LaunchPlanner.Plan(new PlanInput(ModelRoles.Chat, model, "/data/models/chat.gguf", profile, [new LlamaBuild("cpu", "/opt/llama/cpu/llama-server", [])],
            new RuntimeOverrides(ExtraArgs: ["--host", "0.0.0.0", "--api-key", "k", "--path", "C:\\", "--jinja"]), 18080, "secret-key", 12_000, 0));
        Assert.True(plan.Ok, plan.Error);
        var args = plan.Args.ToList();
        Assert.Equal(1, args.Count(a => a == "--host"));
        Assert.Equal("127.0.0.1", args[args.IndexOf("--host") + 1]);
        Assert.Equal(1, args.Count(a => a == "--api-key"));
        Assert.Equal("secret-key", args[args.IndexOf("--api-key") + 1]);
        Assert.Equal(1, args.Count(a => a == "-m"));
        Assert.DoesNotContain("--path", args);
        Assert.DoesNotContain("C:\\other.gguf", args);
        Assert.Contains("--jinja", args);
        Assert.Equal("0.5", args[args.IndexOf("--temp") + 1]);
        Assert.Contains(plan.Warnings, w => w.Contains("--host") && w.Contains("--path") && w.Contains("-m"));
    }
}
