using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Raval.Core.Http;
using Raval.Modules.Reports;

namespace Raval.Tests.Reports;

/// <summary>
/// The colours a report's visual gives its series and categories: tokens of chart-colors.json (which the web's
/// charts/colors.test.ts reads too) — kept as tokens, refused in Persian when they are none, following their measures.
/// </summary>
public class ChartColorTests
{
    private static JsonObject Cases([CallerFilePath] string here = "") =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "chart-colors.json")))!.AsObject();

    private static readonly JsonObject C = Cases();

    private static void Same(string expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"expected {expected}, got {actual.ToJsonString()}");

    [Fact]
    public void TheTokensAreTheCasesFiles()
    {
        var tokens = C["tokens"]!.AsArray();
        Assert.Equal(tokens.Count, ChartPalette.Tokens.Count);
        Assert.Equal(ChartPalette.Hues, (int)C["hues"]!);
        for (var i = 0; i < tokens.Count; i++)
        {
            var (t, mine) = (tokens[i]!, ChartPalette.Tokens[i]);
            Assert.Equal(t["name"]!.ToString(), mine.Name);
            Assert.Equal(t["light"]!.ToString(), mine.Light);
            Assert.Equal(t["dark"]!.ToString(), mine.Dark);
            Assert.Equal(mine.Light, ChartPalette.Hex(mine.Name));
            Assert.Equal(mine.Dark, ChartPalette.Hex(mine.Name, dark: true));
            Assert.Equal(t["textOnLight"]!.ToString(), ChartPalette.TextOn(mine.Light));
            Assert.Equal(t["textOnDark"]!.ToString(), ChartPalette.TextOn(mine.Dark));
        }
        // a colour is no token, nor is a token written otherwise
        Assert.Null(ChartPalette.Hex("#257de0"));
        Assert.False(ChartPalette.Known("Blue"));
        Assert.False(ChartPalette.Known(null));
    }

    [Fact]
    public void AValueIsKeyedAsTheBrowserKeysIt()
    {
        foreach (var k in C["keys"]!.AsArray())
            Assert.Equal(k!["key"]?.ToString(), ChartColors.Key(k["raw"]?.DeepClone()));
        // as the engine's rows hold them too: values of .NET
        Assert.Equal("4", ChartColors.Key(JsonValue.Create(4L)));
        Assert.Equal("4.5", ChartColors.Key(JsonValue.Create(4.50m)));
        Assert.Equal("0.1", ChartColors.Key(JsonValue.Create(0.1)));
        Assert.Equal("true", ChartColors.Key(JsonValue.Create(true)));
        Assert.Equal("active", ChartColors.Key(JsonValue.Create("active")));
    }

    [Fact]
    public void AVisualKeepsTheColoursItGivesAsTokens()
    {
        var kept = Visuals.Clean(JsonNode.Parse("""
            {"type":"stacked",
             "colors":{"m0":"error","m1":"warning","m2":null,"m9":"info","x":"blue","m3":"neutral"},
             "categoryColors":{"active":"success","":"neutral","4":"info","completed":null}}
            """));
        // a column no measure can be is dropped as other per-measure settings are; null is the default
        Same("""{"type":"stacked","colors":{"m0":"error","m1":"warning","m3":"neutral"},"categoryColors":{"active":"success","":"neutral","4":"info"}}""", kept);
        // an empty map, or what is no map, gives no colours
        Same("""{"type":"bar"}""", Visuals.Clean(JsonNode.Parse("""{"type":"bar","colors":{},"categoryColors":"red"}""")));

        var colors = ChartColors.Of(kept);
        Assert.Equal("#dc3c3d", colors.Measure("m0"));
        Assert.Equal("#fbb315", colors.Measure("m1"));
        Assert.Null(colors.Measure("m2"));
        Assert.Equal("#0aac23", colors.Value(JsonValue.Create("active")));
        Assert.Equal("#8c8c8c", colors.Value(null));
        Assert.Equal("#1b64be", colors.Value(JsonValue.Create(4)));
        Assert.Null(colors.Value(JsonValue.Create("completed")));
        Assert.Null(ChartColors.None.Measure("m0"));
        Assert.Null(ChartColors.Of(Visuals.Clean(null)).Value(JsonValue.Create("active")));
    }

    [Fact]
    public void AColourThatIsNoTokenIsRefusedInPersian()
    {
        static ApiException Refused(JsonNode visual) => Assert.Throws<ApiException>(() => Visuals.Clean(visual));

        var hex = Refused(JsonNode.Parse("""{"colors":{"m0":"#ff0000","m1":"error"}}""")!);
        Assert.Equal(422, hex.Status);
        Assert.Equal("رنگ سری‌های گزارش درست نیست.", hex.Message);
        Assert.Equal(["رنگ «#ff0000» از رنگ‌های نمودار نیست؛ یکی از رنگ‌های فهرست را برگزینید."], hex.Errors!["visual.colors.m0"]);
        Assert.Single(hex.Errors);
        Assert.Contains("«crimson»", Refused(JsonNode.Parse("""{"categoryColors":{"active":"crimson"}}""")!).Errors!["visual.categoryColors.active"][0]);
        Assert.Equal(["رنگ باید یکی از رنگ‌های نمودار باشد."], Refused(JsonNode.Parse("""{"colors":{"m0":3}}""")!).Errors!["visual.colors.m0"]);
        Assert.True(Refused(JsonNode.Parse("""{"categoryColors":{"a":{"hex":"#fff"}}}""")!).Errors!.ContainsKey("visual.categoryColors.a"));
        // a token is written as it is
        Assert.True(Refused(JsonNode.Parse("""{"colors":{"m0":"Error"}}""")!).Errors!.ContainsKey("visual.colors.m0"));

        // more values than a visual colours, or a longer one
        static JsonObject Many(int n)
        {
            var values = new JsonObject();
            for (var i = 0; i < n; i++) values[$"v{i}"] = "blue";
            return new JsonObject { ["categoryColors"] = values };
        }
        Assert.Equal(["حداکثر ۱۰۰ مقدار رنگ جداگانه می‌گیرند."], Refused(Many(Visuals.MaxValueColors + 1)).Errors!["visual.categoryColors"]);
        Assert.Equal(Visuals.MaxValueColors, Visuals.Clean(Many(Visuals.MaxValueColors))["categoryColors"]!.AsObject().Count);
        Assert.Equal(["مقداری که رنگ می‌گیرد حداکثر ۲۰۰ نویسه است."],
            Refused(new JsonObject { ["categoryColors"] = new JsonObject { [new string('x', Visuals.MaxValueLength + 1)] = "blue" } }).Errors!["visual.categoryColors"]);

        // a file's colours are checked as a saved visual's are, whatever else the visual holds
        Assert.Equal(422, Assert.Throws<ApiException>(() => Visuals.ColorsOf(JsonNode.Parse("""{"colors":{"m0":"#000"}}"""))).Status);
        Assert.Equal("#fbb315", Visuals.ColorsOf(JsonNode.Parse("""{"goals":{"m0":{"target":"x"}},"colors":{"m0":"warning"}}""")).Measure("m0"));
        Assert.Null(Visuals.ColorsOf(null).Measure("m0"));
    }

    /// <summary>A measure's colour moves with it, as its goal and series do; a value's colour is the value's, whatever the
    /// measures.</summary>
    [Fact]
    public void AMeasuresColourFollowsItAndAValuesStays()
    {
        static QuerySpec Of(params (string Agg, string? Field)[] measures) => new()
        {
            Dataset = "form:loan", Dimensions = [new() { Field = "branch" }],
            Measures = [.. measures.Select(m => new MeasureSpec { Agg = m.Agg, Field = m.Field })],
        };
        var visual = JsonNode.Parse("""{"type":"bar","colors":{"m0":"error","m1":"success"},"categoryColors":{"active":"info"}}""")!.AsObject();
        var countAndSum = Of(("count", null), ("sum", "amount"));
        Same("""{"type":"bar","colors":{"m1":"error","m0":"success"},"categoryColors":{"active":"info"}}""",
            Visuals.Realign(visual, countAndSum, Of(("sum", "amount"), ("count", null))));
        Same("""{"type":"bar","colors":{"m0":"success"},"categoryColors":{"active":"info"}}""",
            Visuals.Realign(visual, countAndSum, Of(("sum", "amount"))));
        Same("""{"type":"bar","categoryColors":{"active":"info"}}""", Visuals.Realign(visual, countAndSum, Of(("avg", "amount"))));
    }
}
