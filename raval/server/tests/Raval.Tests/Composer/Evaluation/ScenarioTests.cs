using Raval.Tests.Composer.Knowledge;
using Raval.Tests.Core;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// The composer's offline evaluation (docs/spec/COMPOSER.md §8): every scenario of <c>scenarios/*.json</c> through the real
/// pipeline on the sample bank, the model answering as the scenario recorded; every expectation must hold.
/// </summary>
public class ScenarioTests(BankTestApp app, ITestOutputHelper output) : IClassFixture<BankTestApp>
{
    public static IEnumerable<object[]> Names() => Scenario.All().Select(s => new object[] { s.Name });

    [DbTheory]
    [MemberData(nameof(Names))]
    public async Task Scenario_composes_as_expected(string name)
    {
        var s = Scenario.All().Single(x => x.Name == name);
        app.Reset();
        app.Rules = false;
        app.Ai.Responder = ScenarioRunner.Recorded(s);
        var (_, who) = await app.BankDesigner();
        var r = await ScenarioRunner.Run(app, s, who);
        output.WriteLine($"{r.Name}: {r.Passed}/{r.Checks.Count}");
        foreach (var c in r.Checks) output.WriteLine($"{(c.Ok ? "✓" : "✗")} {c.What}{(c.Detail is null ? "" : " — " + c.Detail)}");
        Assert.True(r.Passed == r.Checks.Count, $"{r.Name}: {r.Passed}/{r.Checks.Count}\n{r.Failed}");
        Assert.True(r.AiUsed);
    }

    /// <summary>The same descriptions with no model at all: every process is made whole and without an error, in seconds. What the scenarios
    /// expect and the rules do not give is the wording of a field the description does not name («نتیجه استعلام»), so this is a floor.</summary>
    [DbFact]
    public async Task Without_a_model_the_rules_make_every_process()
    {
        var results = new List<ScenarioResult>();
        foreach (var s in Scenario.All())
        {
            app.Reset();
            app.Rules = true;
            app.Ai.Available = false;
            var (_, who) = await app.BankDesigner();
            results.Add(await ScenarioRunner.Run(app, s, who, byName: true));
        }
        var (passed, all) = (results.Sum(r => r.Passed), results.Sum(r => r.Checks.Count));
        output.WriteLine($"{passed}/{all}");
        foreach (var r in results) output.WriteLine($"{r.Name}: {r.Status} {r.Passed}/{r.Checks.Count} in {r.Took.TotalSeconds:0.0}s\n{r.Failed}");
        Assert.All(results, r => Assert.True(r is { Status: "ready", Errors.Count: 0, AiUsed: false }, $"{r.Name}: {r.Status} {string.Join("; ", r.Errors)}"));
        Assert.True(passed >= 392, $"{passed} of {all} expectations, 392 before\n{string.Join("\n", results.Where(r => r.Failed.Length > 0).Select(r => r.Name + "\n" + r.Failed))}");
    }

    [Fact]
    public void There_are_twenty_scenarios_with_answers_and_expectations()
    {
        var all = Scenario.All();
        Assert.Equal(20, all.Count);
        Assert.All(all, s =>
        {
            Assert.False(string.IsNullOrWhiteSpace(s.Description));
            Assert.NotNull(s.Answers["structure"]);
            Assert.NotNull(s.Answers["forms"]);
            Assert.NotEmpty(s.Expect.Steps);
        });
    }
}
