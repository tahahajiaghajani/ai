using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Persian;
using Raval.Core.Seed;
using Raval.Modules.Reports;

namespace Raval.Tests.Reports;

/// <summary>
/// province-cases.json: Iran's 31 provinces and how names match them, which the server (<see cref="Provinces"/>), the web
/// (web/src/lib/provinces.test.ts) and the bundled map (web/public/maps/iran-provinces.json, web/scripts/iran-map.py) all
/// read; and the map of Iran the reports draw a measure by provinces on.
/// </summary>
public class ProvinceTests
{
    private static readonly DateTime Now = Jalali.ToUtc(1405, 9, 10, 15, 30);

    private static readonly Lazy<JsonObject> Cases = new(() => JsonNode.Parse(File.ReadAllText(Beside("province-cases.json")))!.AsObject());

    private static string Beside(string name, [CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", name);
        if (File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Reports", name);
            if (File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(name + " not found");
    }

    /// <summary>The map the web registers (raval/web/public/maps/iran-provinces.json).</summary>
    private static string MapFile([CallerFilePath] string source = "")
    {
        string[] rest = ["web", "public", "maps", "iran-provinces.json"];
        // tests/Raval.Tests/Reports → raval
        var raval = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source) ?? "", "..", "..", "..", ".."));
        if (File.Exists(Path.Combine([raval, .. rest]))) return Path.Combine([raval, .. rest]);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine([dir.FullName, .. rest]))) return Path.Combine([dir.FullName, .. rest]);
        throw new FileNotFoundException("web/public/maps/iran-provinces.json not found");
    }

    private static IEnumerable<JsonObject> Each(string key) => Cases.Value[key]!.AsArray().Select(x => x!.AsObject());
    private static List<string> Texts(JsonNode? a) => [.. a!.AsArray().Select(x => x!.GetValue<string>())];

    [Fact]
    public void TheTableIsTheOneTheWebAndTheMapRead()
    {
        Assert.Equal(Each("provinces").Select(p => (p.Str("code"), p.Str("name"), p.Str("en"), string.Join("|", Texts(p["aliases"])))),
            Provinces.All.Select(p => ((string?)p.Code, (string?)p.Name, (string?)p.English, string.Join("|", p.Aliases))));
        Assert.Equal(31, Provinces.All.Select(p => p.Code).Distinct().Count());
        // the option set a choice field and an org unit's «استان» take: the code, labelled with the Persian name
        Assert.Equal(Provinces.All.Select(p => (p.Code, p.Name)), Provinces.Options.Select(o => (o.Value, o.Label)));
    }

    [Fact]
    public void ANameMatchesItsProvinceHoweverItIsWritten()
    {
        foreach (var c in Each("matches"))
        {
            var found = Provinces.Match(c.Str("text"))?.Code;
            Assert.True(found == c.Str("code"), $"«{c.Str("text")}»: {found ?? "none"}, not {c.Str("code") ?? "none"}");
        }
        // every name of the table, typed with Arabic yeh and kaf, or with «استان» before it
        foreach (var p in Provinces.All)
            foreach (var name in new[] { p.Code, p.Name, p.English }.Concat(p.Aliases))
            {
                Assert.Same(p, Provinces.Match(name));
                Assert.Same(p, Provinces.Match(name.Replace('ی', 'ي').Replace('ک', 'ك')));
                Assert.Same(p, Provinces.Match("استان " + name));
            }
        Assert.Null(Provinces.Match(null));
    }

    /// <summary>A result of one grouping (<paramref name="bucket"/>: a time bucket) and <paramref name="measures"/> counts.</summary>
    private static QueryResult ByGroup(IEnumerable<(string? Value, string? Label, double N)> rows, int measures = 1, string? bucket = null) => new()
    {
        Dataset = "x", DatasetLabel = "درخواست‌ها", Noun = "درخواست", AsOf = Now,
        Columns =
        [
            new ResultColumn { Key = "d0", Label = "استان", Role = "dimension", Bucket = bucket },
            .. Enumerable.Range(0, measures).Select(j => new ResultColumn { Key = $"m{j}", Label = $"سنجه {j}", Role = "measure", Agg = "count", Format = "integer", Type = "number" }),
        ],
        Rows = [.. rows.Select(x =>
        {
            var row = new JsonObject { ["d0"] = x.Value, ["d0Label"] = x.Label };
            for (var j = 0; j < measures; j++) row[$"m{j}"] = x.N + j;
            return row;
        })],
    };

    [Fact]
    public void AGroupingIsByProvincesWhenMostOfItsGroupsNameOne()
    {
        foreach (var c in Each("groupings"))
        {
            var labels = Texts(c["labels"]);
            var unmatched = Texts(c["unmatched"]);
            var g = Provinces.Grouping(ByGroup(labels.Select((l, i) => ((string?)l, (string?)l, (double)i + 1))));
            Assert.True((g is not null) == c["province"]!.GetValue<bool>(), string.Join("، ", labels));
            Assert.Equal(unmatched, labels.Where(l => Provinces.Match(l) is null));
            if (g is not null) Assert.Equal(unmatched, g.Unmatched);
        }

        // the option set's codes with their names (a choice field, an org unit's «استان»), a code without a label; the
        // «سایر» row of a cut list and the empty group are no province and do not count against the rest
        var coded = ByGroup([("IR-23", "تهران", 40), ("IR-10", "اصفهان", 25), ("IR-09", "خراسان رضوی", 12), ("", "", 3), (null, null, 2), ("IR-07", null, 2)]);
        coded.Rows.Add(new JsonObject { ["d0"] = null, ["d0Label"] = "سایر", ["m0"] = 9, ["isOther"] = true });
        var grouping = Provinces.Grouping(coded)!;
        Assert.Equal(["IR-23", "IR-10", "IR-09", "IR-07"], grouping.Rows.Select(x => x.Province.Code));
        Assert.Same(coded.Rows[0], grouping.Rows[0].Row);
        Assert.Empty(grouping.Unmatched);

        // nor are months, or provinces by a second grouping
        Assert.Null(Provinces.Grouping(ByGroup([("1405-01", "تهران", 1), ("1405-02", "اصفهان", 2), ("1405-03", "فارس", 3)], bucket: "jalali_month")));
        var two = ByGroup([("IR-23", "تهران", 1), ("IR-10", "اصفهان", 2), ("IR-07", "فارس", 3)]);
        two.Columns.Insert(1, new ResultColumn { Key = "d1", Label = "نوع وام", Role = "dimension" });
        Assert.Null(Provinces.Grouping(two));
    }

    [Fact]
    public void AMeasureByProvincesIsDrawnOnTheMap()
    {
        var spec = new QuerySpec { Dataset = "x", Measures = [new()] };
        var provinces = ByGroup([("IR-23", "تهران", 40), ("IR-10", "اصفهان", 25), ("IR-09", "خراسان رضوی", 12), ("IR-07", "فارس", 7)]);
        var choice = ChartAdvisor.Recommend(spec, provinces);
        Assert.Equal(("map", "پراکندگی در استان‌ها"), (choice.Type, choice.Reason));
        Assert.Contains("bar", choice.Alternatives);
        Assert.Contains("map", ChartAdvisor.Types);
        Assert.Equal("نقشهٔ ایران", ChartAdvisor.Name("map"));
        Assert.Equal("map", ChartAdvisor.Drawn(null, spec, provinces));
        Assert.Equal("bar", ChartAdvisor.Drawn("bar", spec, provinces));

        // a group that names no province is not on the map: the reason says which
        var unnamed = ByGroup([("IR-23", "تهران", 40), ("IR-10", "اصفهان", 25), ("IR-09", "خراسان رضوی", 12), ("IR-07", "فارس", 7), ("x", "نامشخص", 3)]);
        Assert.Equal(("map", "پراکندگی در استان‌ها؛ ۱ گروه با استانی جور نشد: «نامشخص»"), (ChartAdvisor.Recommend(spec, unnamed).Type, ChartAdvisor.Recommend(spec, unnamed).Reason));
        Assert.Equal("۵ گروه با استانی جور نشد: «الف»، «ب»، «ج» و …", Provinces.NotMatched(["الف", "ب", "ج", "د", "ه"]));

        // two measures fit it (the first is drawn) but are not advised onto it
        var twoMeasures = ByGroup([("IR-23", "تهران", 40), ("IR-10", "اصفهان", 25), ("IR-07", "فارس", 7)], measures: 2);
        Assert.True(ChartAdvisor.Fits("map", spec, twoMeasures));
        Assert.NotEqual("map", ChartAdvisor.Recommend(spec, twoMeasures).Type);
        Assert.Equal("map", ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Chart = "map" }, twoMeasures).Type);

        // the seeded branches (two provinces and a city) are no provinces: a map asked for is not drawn, and says why
        var branches = ByGroup([("tehran", "تهران", 5), ("isfahan", "اصفهان", 3), ("mashhad", "مشهد", 2)]);
        Assert.False(ChartAdvisor.Fits("map", spec, branches));
        var instead = ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Chart = "map" }, branches);
        Assert.NotEqual("map", instead.Type);
        Assert.StartsWith("نمودار نقشهٔ ایران برای این نتیجه مناسب نیست؛ ", instead.Reason);
        Assert.Equal(instead.Type, ChartAdvisor.Drawn("map", spec, branches));
        // nor is a total
        var total = ByGroup([(null, null, 80)]);
        total.Columns.RemoveAll(c => c.Role == "dimension");
        Assert.False(ChartAdvisor.Fits("map", spec, total));
    }

    [Fact]
    public void TheWordForAMapAsksForIt()
    {
        var full = new Scope { ViewSensitive = true };
        NlParse Parse(string q) => NlParser.Parse(q, ReportPureTests.Loan, full, null, Now);
        var p = Parse("تعداد درخواست‌های وام به تفکیک استان واحد ثبت روی نقشه");
        Assert.Equal(("map", "orgUnitProvince"), (p.Spec!.Chart, p.Spec.Dimensions.Single().Field));
        p = Parse("نقشه درخواست‌های وام به تفکیک استان شعبه");
        Assert.Equal(("map", "orgUnitProvince"), (p.Spec!.Chart, p.Spec.Dimensions.Single().Field));
        // the other «نقشه»s keep their charts
        Assert.Equal("heatmap", Parse("نقشه حرارتی وام‌ها بر اساس نوع وام و شعبه").Spec!.Chart);
        Assert.Equal("treemap", Parse("نقشه درختی وام‌ها بر اساس نوع وام").Spec!.Chart);
        // a form's records by the province of the unit that recorded them: the option set's names
        var field = ReportPureTests.Loan.Fields.Single(f => f.Key == "orgUnitProvince");
        Assert.Equal(("استان واحد ثبت", 31), (field.Label, field.Options!.Count));
        Assert.Equal(Provinces.Options.Select(o => o.Label), field.Options.Select(o => o.Label));
    }

    [Fact]
    public void TheBundledMapDrawsEveryProvinceUnderItsName()
    {
        var file = MapFile();
        var map = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.Equal("FeatureCollection", map.Str("type"));
        var features = map["features"]!.AsArray().Select(f => f!.AsObject()).ToList();
        Assert.Equal(Provinces.All.Select(p => (p.Code, p.Name)), features.Select(f => (f["properties"].Str("code")!, f["properties"].Str("name")!)));
        foreach (var f in features)
        {
            var g = f["geometry"]!.AsObject();
            List<JsonArray> polygons = g.Str("type") switch
            {
                "Polygon" => [g["coordinates"]!.AsArray()],
                "MultiPolygon" => g["coordinates"]!.AsArray().Select(x => x!.AsArray()).ToList(),
                var t => throw new Xunit.Sdk.XunitException($"{f["properties"].Str("code")}: {t}"),
            };
            foreach (var ring in polygons.SelectMany(p => p).Select(r => r!.AsArray()))
            {
                var points = ring.Select(pt => (X: pt![0]!.GetValue<double>(), Y: pt[1]!.GetValue<double>())).ToList();
                Assert.True(points.Count >= 4 && points[0] == points[^1], $"{f["properties"].Str("code")}: a ring that is not closed");
                // inside Iran's box (longitude 44–64, latitude 25–40)
                Assert.All(points, pt => Assert.True(pt.X is > 43.5 and < 63.5 && pt.Y is > 24.5 and < 40, $"{pt}"));
            }
        }
        // small enough to load on the first map drawn
        Assert.InRange(new FileInfo(file).Length, 20_000, 300_000);
    }
}

/// <summary>A form's records by the province of the unit that recorded them (the unit's «استان» attribute), as each person
/// may see them, and on the map once they span provinces.</summary>
public class ProvinceReportTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;

    [Fact]
    public async Task RecordsGroupByTheProvinceOfTheirUnit()
    {
        var db = fx.App.Database.Db;
        await db.Exec("""
            update iam.org_units set attributes = attributes || jsonb_build_object('province', case when id = @t then 'IR-23' else 'IR-10' end)
            where id in (@t, @i)
            """, new { t = S.UnitTehran, i = S.UnitIsfahan });
        var spec = ReportsFixture.Spec(ReportSeed.Dataset, "orgUnitProvince");
        var r = await fx.Run(S.Admin, spec);
        var rows = r.Rows.Where(x => x["isOther"] is null).ToDictionary(x => x["d0"]!.ToString(), x => (x["d0Label"]?.ToString(), ReportEngine.Num(x["m0"])));
        var live = S.Records;
        Assert.Equal(("تهران", (decimal?)live.Count(x => x.Branch == "tehran")), rows["IR-23"]);
        Assert.Equal(("اصفهان", (decimal?)live.Count(x => x.Branch != "tehran")), rows["IR-10"]);
        // two provinces are no map yet
        Assert.False(ChartAdvisor.Fits("map", spec, r));

        // the Tehran reader's rows are Tehran's alone
        var tehran = await fx.Run(S.TehranReader, spec);
        Assert.Equal(["IR-23"], tehran.Rows.Where(x => x["isOther"] is null).Select(x => x["d0"]!.ToString()));

        // a third unit in Fars records some of them: the advisor draws them on the map
        var shiraz = Guid.CreateVersion7();
        await db.Exec("""
            insert into iam.org_units (id, parent_id, name, code, kind, path, attributes) values (@s, @root, 'شعبه شیراز', 'B-SHZ', 'branch', array[@root, @s]::uuid[], '{"province":"IR-07"}');
            update forms.records set org_unit_id = @s where id = any(@ids);
            """, new { s = shiraz, root = Seeder.RootOrgUnit, ids = live.Where(x => x.Branch != "tehran").Take(3).Select(x => x.Id).ToArray() });
        fx.App.Services.GetRequiredService<ReportCache>().Clear();
        r = await fx.Run(S.Admin, spec);
        Assert.Equal(["IR-07", "IR-10", "IR-23"], r.Rows.Select(x => x["d0"]!.ToString()).Order(StringComparer.Ordinal));
        Assert.Equal("map", ChartAdvisor.Recommend(spec, r).Type);
        Assert.Equal(3m, ReportEngine.Num(r.Rows.Single(x => x["d0"]!.ToString() == "IR-07")["m0"]));
    }
}
