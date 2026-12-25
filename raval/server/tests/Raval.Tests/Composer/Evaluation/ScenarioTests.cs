using Raval.Tests.Composer.Knowledge;
using Raval.Tests.Core;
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
