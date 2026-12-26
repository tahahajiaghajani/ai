using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Settings;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Providers;
using Raval.Tests.Composer.Knowledge;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// The live evaluation (docs/spec/COMPOSER.md §8): the 20 scenarios with a real model behind the server's own AI gateway,
/// as an OpenAI-compatible provider (a llama.cpp server with the bundled model, or a larger on-prem model). Never a gate:
/// it runs only with <c>RAVAL_LIVE_AI</c> (the provider's base URL, e.g. http://127.0.0.1:18080/v1) and writes a report
/// (<c>RAVAL_LIVE_REPORT</c>, else composer-live-report.md in the test output). <c>RAVAL_LIVE_MODEL</c> names the model,
/// <c>RAVAL_LIVE_SCENARIOS</c> (comma-separated name prefixes) runs some only, <c>RAVAL_LIVE_FOLDER</c> other texts in the same shape,
/// <c>RAVAL_LIVE_TIMEOUT</c> (seconds) gives a
/// slow CPU more than the interactive time limit.
/// </summary>
public class LiveScenarioTests(LiveBankTestApp app, ITestOutputHelper output) : IClassFixture<LiveBankTestApp>
{
    [LiveAiFact]
    public async Task Scores_a_real_model_on_the_scenarios()
    {
        var only = (Environment.GetEnvironmentVariable("RAVAL_LIVE_SCENARIOS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var results = new List<ScenarioResult>();
        var report = Environment.GetEnvironmentVariable("RAVAL_LIVE_REPORT") is { Length: > 0 } r ? r : Path.Combine(AppContext.BaseDirectory, "composer-live-report.md");
        foreach (var s in Scenario.All(Environment.GetEnvironmentVariable("RAVAL_LIVE_FOLDER")).Where(s => only.Length == 0 || only.Any(o => s.Name.StartsWith(o, StringComparison.Ordinal))))
        {
            var (_, who) = await app.BankDesigner();
            ScenarioResult result;
            try { result = await ScenarioRunner.Run(app, s, who, byName: true, maxRuns: 80); }
            catch (Exception e)
            {
                result = new ScenarioResult { Name = s.Name, Status = "exception" };
                result.Checks.Add(new Check("اجرا", false, e.Message));
            }
            results.Add(result);
            if (result.State is { } state) await File.WriteAllTextAsync(Path.ChangeExtension(report, null) + "-" + s.Name + ".state.json", state);
            output.WriteLine($"{result.Name}: {result.Status} {result.Passed}/{result.Checks.Count} in {result.Took.TotalSeconds:0}s");
            // written after each scenario: a long run that is stopped still leaves its report
            await File.WriteAllTextAsync(report, ScenarioRunner.Report(results, LiveBankTestApp.Model));
        }
        output.WriteLine(ScenarioRunner.Report(results, LiveBankTestApp.Model));
    }
}

/// <summary>Runs only when <c>RAVAL_LIVE_AI</c> names a model server.</summary>
public sealed class LiveAiFactAttribute : FactAttribute
{
    public LiveAiFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("RAVAL_LIVE_AI"))) Skip = "RAVAL_LIVE_AI is not set (live evaluation of the composer)";
    }
}

/// <summary>The sample bank with the server's real AI gateway and the live model as its only chat provider.</summary>
public sealed class LiveBankTestApp : BankTestApp
{
    public static string Model => Environment.GetEnvironmentVariable("RAVAL_LIVE_MODEL") is { Length: > 0 } m ? m : "qwen3-4b-instruct-2507";

    protected override bool RealAi => true;

    protected override async Task Seed()
    {
        await SeedBank();
        if (Environment.GetEnvironmentVariable("RAVAL_LIVE_AI") is not { Length: > 0 } url) return;
        var settings = Services.GetRequiredService<SettingsService>();
        var ai = await settings.Get<AiSettings>();
        if (int.TryParse(Environment.GetEnvironmentVariable("RAVAL_LIVE_TIMEOUT"), out var seconds) && seconds > 0)
        {
            ai.InteractiveTimeoutSeconds = seconds;
            ai.StallTimeoutSeconds = Math.Max(ai.StallTimeoutSeconds, seconds);
            ai.MaxInteractiveWaitSeconds = Math.Max(ai.MaxInteractiveWaitSeconds, seconds);
        }
        await settings.Set(ai, null);
        var store = Services.GetRequiredService<ProviderStore>();
        await store.Create(new ProviderInput("live", url, Environment.GetEnvironmentVariable("RAVAL_LIVE_KEY") ?? "none",
            new ProviderModels(Model), true, 10, 1, new ProviderOptions()), null);
        await Services.GetRequiredService<ProviderRouter>().Reload();
    }
}
