using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>
/// An infographic's number widgets against infographic-cases.json, which the web (src/modules/reports/infographic.test.ts)
/// reads too: the same numbers, placeholders, shares, pairs and refusals on both sides.
/// </summary>
public class InfographicTests
{
    private static JsonObject Cases([CallerFilePath] string here = "") =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "infographic-cases.json")))!.AsObject();

    private static readonly JsonObject C = Cases();

    /// <summary>A result of the cases file as the engine gives it.</summary>
    public static QueryResult Result(JsonNode? node)
    {
        var o = node!.AsObject();
        static PeriodInfo? Period(JsonNode? p) => p is JsonObject x
            ? new PeriodInfo(DateTime.Parse(x["from"]!.ToString(), null, System.Globalization.DateTimeStyles.RoundtripKind),
                DateTime.Parse(x["to"]!.ToString(), null, System.Globalization.DateTimeStyles.RoundtripKind), x["label"]!.ToString())
            : null;
        var result = new QueryResult
        {
            Columns = o["columns"]!.AsArray().Select(c => new ResultColumn
            {
                Key = c!["key"]!.ToString(), Label = c["label"]!.ToString(), Role = c["role"]!.ToString(), Type = c["type"]!.ToString(),
                Agg = c["agg"]?.ToString(), Format = c["format"]?.ToString(), Unit = c["unit"]?.ToString(),
            }).ToList(),
            Rows = o["rows"]!.AsArray().Select(r => r!.DeepClone().AsObject()).ToList(),
            Totals = o["totals"]?.DeepClone() as JsonObject,
            Period = Period(o["period"]),
        };
        result.ComparePeriod = Period(o["comparePeriod"]);
        return result;
    }

    private static QueryResult Of(JsonNode c) => Result(C["results"]![c["result"]!.ToString()]);
    private static string? S(JsonNode c, string key) => c[key]?.ToString();

    [Fact]
    public void TheWidgetsIconsCanvasesAndPlaceholdersAreTheOnesTheWebKnows()
    {
        Assert.Equal(C["icons"]!.AsArray().Select(x => x!.ToString()), Infographic.Icons);
        Assert.Equal(C["iconCounts"]!.AsArray().Select(x => x!.GetValue<int>()), Infographic.IconCounts);
        Assert.Equal(Infographic.MaxText, C["maxText"]!.GetValue<int>());
        Assert.Equal(C["placeholders"]!.AsArray().Select(p => (p![0]!.ToString(), p[1]!.GetValue<bool>())), Infographic.Placeholders);
        Assert.Equal(C["canvases"]!.AsArray().Select(c => (c!["name"]!.ToString(), c["label"]!.ToString(), c["width"]!.GetValue<double>(), c["height"]!.GetValue<double>())),
            Infographic.Canvases.Select(c => (c.Name, c.Label, c.Width, c.Height)));
        Assert.Equal(["stat", "pictogram", "compare", "callout"], Infographic.Types);
    }

    [Fact]
    public void ItsNumbersReadAsTheReportsDo()
    {
        foreach (var n in C["numbers"]!.AsArray())
            Assert.Equal(n![3]!.ToString(), Fmt.Value(n[0]!.GetValue<double>(), n[1]?.ToString(), n[2]?.ToString()));
        foreach (var n in C["changes"]!.AsArray())
            Assert.Equal(n![1]!.ToString(), Fmt.Change(n[0]!.GetValue<double>()));
    }

    [Fact]
    public void PlaceholdersAreFilledFromTheResult()
    {
        foreach (var c in C["fills"]!.AsArray().OfType<JsonNode>())
            Assert.True(Infographic.Fill(S(c, "text")!, Of(c), S(c, "measure"), S(c, "row")) == S(c, "expected"),
                $"{S(c, "text")} → «{Infographic.Fill(S(c, "text")!, Of(c), S(c, "measure"), S(c, "row"))}», expected «{S(c, "expected")}» ({S(c, "note")})");
    }

    [Fact]
    public void ACalloutsTextHasNoNumberOfItsOwn()
    {
        foreach (var c in C["problems"]!.AsArray().OfType<JsonNode>())
            Assert.True(Infographic.Problem(S(c, "text")) == S(c, "expected"), $"«{S(c, "text")}»: «{Infographic.Problem(S(c, "text"))}»");
    }

    [Fact]
    public void ATextTypedOnItHoldsNoNumberButAYear()
    {
        foreach (var c in C["typed"]!.AsArray().OfType<JsonNode>())
            Assert.True(Infographic.TypedProblem(S(c, "text"), S(c, "where")!) == S(c, "expected"),
                $"«{S(c, "text")}»: «{Infographic.TypedProblem(S(c, "text"), S(c, "where")!)}» ({S(c, "note")})");
    }

    [Fact]
    public void AStatAPictogramAndAPairReadTheirGroups()
    {
        foreach (var c in C["stats"]!.AsArray().OfType<JsonNode>())
        {
            var s = Infographic.StatOf(Of(c), S(c, "measure"), S(c, "row"), S(c, "title"));
            var e = c["expected"];
            if (e is null) { Assert.Null(s); continue; }
            Assert.True(s is not null && (s.Label, s.Text, s.Change) == (S(e, "label"), S(e, "text"), S(e, "change")),
                $"{c.ToJsonString()} → {s}");
        }
        foreach (var c in C["pictograms"]!.AsArray().OfType<JsonNode>())
        {
            var p = Infographic.PictogramOf(Of(c), S(c, "measure"), S(c, "row"), c["icons"]?.GetValue<int>());
            var e = c["expected"];
            if (e is null) { Assert.True(p is null, $"{c.ToJsonString()} → {p}"); continue; }
            Assert.True(p is not null && (p.Filled, p.Of, p.Share, p.Caption) == (e["filled"]!.GetValue<int>(), e["of"]!.GetValue<int>(), S(e, "share"), S(e, "caption")),
                $"{c.ToJsonString()} → {p}");
        }
        foreach (var c in C["compares"]!.AsArray().OfType<JsonNode>())
        {
            var p = Infographic.CompareOf(Of(c), S(c, "measure"), S(c, "row"), S(c, "other"));
            var e = c["expected"];
            if (e is null) { Assert.True(p is null, $"{c.ToJsonString()} → {p}"); continue; }
            Assert.True(p is not null
                && (p.A.Label, p.A.Text, p.B.Label, p.B.Text, p.Sentence) == (e["a"]![0]!.ToString(), e["a"]![1]!.ToString(), e["b"]![0]!.ToString(), e["b"]![1]!.ToString(), S(e, "sentence")),
                $"{c.ToJsonString()} → {p}");
        }
    }

    [Fact]
    public void AWidgetSaysInWordsWhatItShows()
    {
        // the sheet of a delivered or exported infographic: each number widget's sentence, as its recipient's result has it
        var byBranch = Result(C["results"]!["byBranch"]);
        JsonObject W(object o) => JsonSerializer.SerializeToNode(o)!.AsObject();
        Assert.Equal("تعداد وام · تهران: ۱۲۰", Infographic.Sentence(W(new { type = "stat", row = "تهران" }), byBranch));
        Assert.Equal("وام‌های تهران: ۴ از هر ۱۰ (۴۱٫۴٪)", Infographic.Sentence(W(new { type = "pictogram", row = "تهران", icons = 10, title = "وام‌های تهران" }), byBranch));
        Assert.Equal("تهران: ۱۲۰، اصفهان: ۸۰ (تهران ۵۰٪ بیشتر از اصفهان)", Infographic.Sentence(W(new { type = "compare", row = "تهران", other = "اصفهان" }), byBranch));
        Assert.Equal("۱۲۰ وام در تهران از ۲۹۰", Infographic.Sentence(W(new { type = "callout", row = "تهران", text = "{value} وام در تهران از {total}" }), byBranch));
        var compared = Result(C["results"]!["compared"]);
        Assert.Equal("تعداد وام: ۲۰۰ (۲۵٪ افزایش نسبت به ماه گذشته (آبان ۱۴۰۵))", Infographic.Sentence(W(new { type = "stat" }), compared));
        // a chart, a text: their report's own narrative
        Assert.Null(Infographic.Sentence(W(new { type = "report" }), byBranch));
        Assert.Null(Infographic.Sentence(W(new { type = "text", text = "یادداشت" }), byBranch));
        // a pictogram that cannot be drawn says nothing of its own
        Assert.Null(Infographic.Sentence(W(new { type = "pictogram" }), byBranch));
    }
}

/// <summary>Infographic widgets on a dashboard: stored as sent (and cleaned), refused with numbers typed in, run for each
/// viewer as their own result has it, and said in their own words in the dashboard's Excel file.</summary>
public class InfographicApiTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;

    private async Task<string> ByBranch(HttpClient analyst) => (await analyst.PostJson("/api/reports", new
    {
        workspaceId = S.Workspace, title = "وام‌ها به تفکیک شعبه",
        spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
    }))["id"]!.ToString();

    [DbFact]
    public async Task NumberWidgetsAreStoredCleanedAndTheirTextHoldsNoTypedNumber()
    {
        var analyst = await fx.Client("rpt_analyst");
        var report = await ByBranch(analyst);
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "اینفوگرافیک وام", kind = "infographic",
            layout = new object[]
            {
                new { id = "s1", type = "stat", reportId = report, span = 6, measure = "m0", row = " تهران ", icon = "bank" },
                new { id = "p1", type = "pictogram", reportId = report, span = 6, row = "اصفهان", icon = "nuclear", icons = 7 },
                new { id = "c1", type = "compare", reportId = report, span = 12, measure = "drop table", row = "تهران", other = "اصفهان", icon = "user" },
                new { id = "t1", type = "callout", reportId = report, span = 24, text = "  {value:تهران} وام در تهران و {value:اصفهان} در اصفهان  " },
                new { id = "x1", type = "stat", span = 6 },
            },
            settings = new { theme = "green", canvas = "a4-landscape" },
        }))["id"]!.ToString();
        var dash = await analyst.GetJson($"/api/dashboards/{d}");
        var layout = dash["layout"]!.AsArray();
        // a number widget without its report is dropped like a chart without one
        Assert.Equal(["s1", "p1", "c1", "t1"], layout.Select(w => w!["id"]!.ToString()));
        Assert.Equal(("m0", "تهران", "bank"), (layout[0]!["measure"]!.ToString(), layout[0]!["row"]!.ToString(), layout[0]!["icon"]!.ToString()));
        // an icon not offered and a count of icons not offered: the widget's own
        Assert.Equal(("user", 10), (layout[1]!["icon"]!.ToString(), layout[1]!["icons"]!.GetValue<int>()));
        // a measure that is no measure's key is none (the first); a pair takes no icon
        Assert.Null(layout[2]!["measure"]);
        Assert.Null(layout[2]!["icon"]);
        Assert.Equal("اصفهان", layout[2]!["other"]!.ToString());
        Assert.Equal("{value:تهران} وام در تهران و {value:اصفهان} در اصفهان", layout[3]!["text"]!.ToString());
        Assert.Equal("a4-landscape", dash["settings"]!["canvas"]!.ToString());
        Assert.Equal("green", dash["settings"]!["theme"]!.ToString());

        // a canvas not offered is free; the other settings stay
        Assert.Equal(HttpStatusCode.OK, (await analyst.PutAsJsonAsync($"/api/dashboards/{d}", new { title = "اینفوگرافیک وام", settings = new { theme = "green", canvas = "a0" } })).StatusCode);
        var settings = (await analyst.GetJson($"/api/dashboards/{d}"))["settings"]!;
        Assert.Null(settings["canvas"]);
        Assert.Equal("green", settings["theme"]!.ToString());

        // a number typed into a callout's text is refused with the reason, and so is a placeholder it does not know
        async Task Refused(string text)
        {
            var r = await analyst.PutAsJsonAsync($"/api/dashboards/{d}", new
            {
                title = "اینفوگرافیک وام", layout = new object[] { new { id = "t1", type = "callout", reportId = report, span = 24, text } },
            });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            var errors = JsonNode.Parse(await r.Content.ReadAsStringAsync())!["errors"]!["layout"]!.AsArray();
            Assert.Equal(Infographic.Problem(text), Assert.Single(errors)!.ToString());
        }
        await Refused("{value} وام از ۲۰۰ وام");
        Assert.Contains("به‌جای «۲۰۰» جای‌نگهداری", Infographic.Problem("{value} وام از ۲۰۰ وام"));
        await Refused("{amount} وام");
        await Refused("");
        Assert.Equal(4, (await analyst.GetJson($"/api/dashboards/{d}"))["layout"]!.AsArray().Count);
    }

    /// <summary>
    /// «اعداد از داده‌های سامانه», the foot of an infographic, holds for what is typed on it too: a number widget's title (a
    /// stat's label, which its sentence in the Excel file and the email repeats) on any page, and on an infographic every
    /// widget's title, a text widget and the page's own title, subtitle and description, type no number — a year aside.
    /// </summary>
    [DbFact]
    public async Task NothingTypedOnAnInfographicHoldsANumberButAYear()
    {
        var analyst = await fx.Client("rpt_analyst");
        var report = await ByBranch(analyst);
        async Task<HttpResponseMessage> Save(string? id, string kind, object[]? layout, string title = "اینفوگرافیک رضایت", object? settings = null, string? description = null)
        {
            var body = new { workspaceId = S.Workspace, title, description, kind, layout, settings };
            return id is null ? await analyst.PostAsJsonAsync("/api/dashboards", body) : await analyst.PutAsJsonAsync($"/api/dashboards/{id}", body);
        }
        async Task Refused(HttpResponseMessage r, string field, string text, string where)
        {
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            var errors = JsonNode.Parse(await r.Content.ReadAsStringAsync())!["errors"]![field]!.AsArray();
            Assert.Equal(Infographic.TypedProblem(text, where), Assert.Single(errors)!.ToString());
        }
        object Callout(string? title) => new { id = "t1", type = "callout", reportId = report, span = 24, text = "{value} وام", title };
        object Stat(string? title) => new { id = "s1", type = "stat", reportId = report, span = 6, title };
        object Text(string text) => new { id = "x1", type = "text", span = 24, text };
        object Chart(string title) => new { id = "c1", type = "report", reportId = report, span = 12, title };

        // the sentence of a callout as its title, a stat's label, a text widget: each refused with the number it types
        await Refused(await Save(null, "infographic", [Callout("۹۸٪ مشتریان راضی‌اند")]), "layout", "۹۸٪ مشتریان راضی‌اند", "عنوان");
        await Refused(await Save(null, "infographic", [Stat("رضایت ۹۹٪")]), "layout", "رضایت ۹۹٪", "برچسب");
        var claim = "۹۸٪ مشتریان از وام‌های ما راضی‌اند و ۱۲۰۰ وام در ماه پرداخت می‌شود.";
        await Refused(await Save(null, "infographic", [Text(claim)]), "layout", claim, "متن");
        await Refused(await Save(null, "infographic", [Chart("۱۰ شعبهٔ برتر")]), "layout", "۱۰ شعبهٔ برتر", "عنوان");
        // and the page's own head
        await Refused(await Save(null, "infographic", [], settings: new { subtitle = "رضایت ۹۸٪" }), "settings", "رضایت ۹۸٪", "زیرعنوان");
        await Refused(await Save(null, "infographic", [], title: "۹۸٪ رضایت"), "title", "۹۸٪ رضایت", "عنوان اینفوگرافیک");
        await Refused(await Save(null, "infographic", [], description: "۹۸٪ رضایت"), "description", "۹۸٪ رضایت", "توضیح");

        // a year is no claim of the data
        var ok = await Save(null, "infographic", [Stat("وام‌های ۱۴۰۵"), Callout("عملکرد 2026"), Text("گزارش سال ۱۴۰۵ شعب تهران")], title: "اینفوگرافیک ۱۴۰۵",
            settings: new { subtitle = "سال ۱۴۰۵" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var infographic = (await ok.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.ToString();
        Assert.Equal("وام‌های ۱۴۰۵", (await analyst.GetJson($"/api/dashboards/{infographic}"))["layout"]![0]!["title"]!.ToString());

        // a dashboard's text and titles are its own; a number widget's title is not, on any page
        var plain = await Save(null, "dashboard", [Text("پاسخ هر درخواست تا ۴۸ ساعت"), Chart("۱۰ شعبهٔ برتر")], title: "داشبورد ۲ شعبه");
        Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
        var dashboard = (await plain.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.ToString();
        await Refused(await Save(dashboard, "dashboard", [Stat("رضایت ۹۹٪")], title: "داشبورد ۲ شعبه"), "layout", "رضایت ۹۹٪", "برچسب");
        // turned into an infographic, what it already has is checked too (its layout kept)
        await Refused(await Save(dashboard, "infographic", null, title: "داشبورد شعبه"), "layout", "پاسخ هر درخواست تا ۴۸ ساعت", "متن");
        Assert.Equal("dashboard", (await analyst.GetJson($"/api/dashboards/{dashboard}"))["kind"]!.ToString());
    }

    [DbFact]
    public async Task NumberWidgetsRunAsEachViewerAndSayTheirNumbersInTheExcelFile()
    {
        var analyst = await fx.Client("rpt_analyst");
        var report = await ByBranch(analyst);
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "اینفوگرافیک شعبه‌ها", kind = "infographic",
            layout = new object[]
            {
                new { id = "s1", type = "stat", reportId = report, span = 8, row = "تهران", icon = "bank" },
                new { id = "t1", type = "callout", reportId = report, span = 16, text = "{value:تهران} وام در تهران و {value:اصفهان} وام در اصفهان" },
            },
        }))["id"]!.ToString();
        var tehran = S.Records.Count(x => !x.Shared && x.Branch == "tehran");
        var isfahan = S.Records.Count(x => !x.Shared && x.Branch == "isfahan");

        // each widget runs its report for the viewer: the analyst's result has both branches
        var run = await analyst.PostJson($"/api/dashboards/{d}/run", new { });
        var callout = run["widgets"]!.AsArray().First(w => w!["id"]!.ToString() == "t1")!;
        Assert.True(callout["ok"]!.GetValue<bool>());
        var rows = callout["output"]!["result"]!["rows"]!.AsArray();
        Assert.Equal(tehran, (int)ReportEngine.Num(rows.First(r => r!["d0Label"]!.ToString() == "تهران")!["m0"])!);

        // the callout as each one reads it: the Tehran reader's result has no Isfahan, so no number for it
        var text = "{value:تهران} وام در تهران و {value:اصفهان} وام در اصفهان";
        var spec = ReportsFixture.Spec(ReportSeed.Dataset, "branch");
        Assert.Equal($"{Fmt.Number(tehran, 0)} وام در تهران و {Fmt.Number(isfahan, 0)} وام در اصفهان", Infographic.Fill(text, await fx.Run(S.Analyst, spec, "kpi"), null, null));
        var forTehranReader = await fx.Run(S.TehranReader, spec, "kpi");
        Assert.DoesNotContain(forTehranReader.Rows, r => r["d0Label"]?.ToString() == "اصفهان");
        var readerTehran = (double)ReportEngine.Num(forTehranReader.Rows.Single(r => r["d0Label"]?.ToString() == "تهران")["m0"])!;
        Assert.Equal($"{Fmt.Number(readerTehran, 0)} وام در تهران و — وام در اصفهان", Infographic.Fill(text, forTehranReader, null, null));
        var reader = await fx.Client("rpt_tehran");
        var forReader = (await reader.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]!.AsArray().First(w => w!["id"]!.ToString() == "t1")!;
        Assert.DoesNotContain(forReader["output"]!["result"]!["rows"]!.AsArray(), r => r!["d0Label"]!.ToString() == "اصفهان");

        // the dashboard's Excel file says each number widget's sentence with the numbers of the one who exports it
        var export = await analyst.GetAsync($"/api/dashboards/{d}/export");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        using var wb = new XLWorkbook(await export.Content.ReadAsStreamAsync());
        var cells = wb.Worksheets.SelectMany(s => s.CellsUsed()).Select(c => c.GetString()).ToList();
        var measure = (await fx.Run(S.Analyst, spec, "kpi")).Measures.First().Label;
        Assert.Contains($"{measure} · تهران: {Fmt.Number(tehran, 0)}", cells);
        Assert.Contains($"{Fmt.Number(tehran, 0)} وام در تهران و {Fmt.Number(isfahan, 0)} وام در اصفهان", cells);
    }
}
