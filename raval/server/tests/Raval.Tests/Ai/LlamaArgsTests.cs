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
        string[] args = ["--jinja", "-fa", "on", "--reasoning-budget", "-1", "-ctk", "q8_0", "--temp", "0.6", "-ot", "exps=CPU", "--mlock", "--no-mmap", "-fa"];
        var (allowed, rejected) = LlamaServerArgs.Split(args);
        Assert.Equal(args, allowed);
        Assert.Empty(rejected);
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
        // llama.cpp would take "--host" as the temperature: it is judged as the option it looks like
        var (allowed, rejected) = LlamaServerArgs.Split(["--temp", "--host", "0.0.0.0"]);
        Assert.Equal(["--temp"], allowed);
        Assert.Equal(["--host", "0.0.0.0"], rejected);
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
