using System.Text.Json.Nodes;
using Raval.Core.Pdf;
using Raval.Core.Persian;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Reports;

/// <summary>
/// A report's PDF (ReportPdf, no browser and no Office) read back by PdfPig: the Persian title, period, Jalali date and page
/// numbers at the top and foot of every page, each chart drawn as the web draws it, the rows and «جمع کل» as the Excel sheet
/// has them, the values as the screen writes them.
/// </summary>
public class ReportPdfTests
{
    /// <summary>1405/01/01 00:00 in Tehran.</summary>
    private static readonly DateTime Nowruz = new(2026, 3, 20, 20, 30, 0, DateTimeKind.Utc);

    private const string Blue = "#257de0"; // the web's first series colour
    private const string FirstStage = "#0e3d7e"; // a funnel's first stage

    private static readonly string[] Branches = ["تهران", "اصفهان", "مشهد", "تبریز", "شیراز", "اهواز"];
    private static readonly int[] Counts = [89, 34, 21, 15, 12, 8]; // 179

    private static ResultColumn Dim(string key, string label, string type = "text") => new() { Key = key, Label = label, Role = "dimension", Type = type };

    private static ResultColumn Measure(string key, string label, string? format = "integer", string agg = "count") =>
        new() { Key = key, Label = label, Role = "measure", Type = "number", Format = format, Agg = agg };

    private static JsonObject Row(params (string Key, JsonNode? Value)[] cells)
    {
        var o = new JsonObject();
        foreach (var (k, v) in cells) o[k] = v;
        return o;
    }

    private static QueryResult ByBranch() => new()
    {
        Dataset = "form:loan", DatasetLabel = "درخواست وام", Noun = "درخواست",
        Columns = [Dim("d0", "شعبه"), Measure("m0", "تعداد درخواست")],
        Rows = [.. Branches.Select((b, i) => Row(("d0", b), ("d0Label", b), ("m0", Counts[i])))],
        Totals = Row(("m0", 179)),
        Period = new PeriodInfo(Nowruz.AddDays(-30), Nowruz, "۳۰ روز اخیر"),
    };

    private static byte[] Pdf(string title, params ExportSheet[] sheets) =>
        ReportPdf.Document(new ReportPdfHeader(title, new PdfBrand("بانک نمونه", null), "مریم احمدی") { GeneratedAt = Nowruz }, sheets);

    private static byte[] Chart(QueryResult r, string chart) => Pdf("نمودار", new ExportSheet("نمودار", r, null, null, chart));

    [Fact]
    public void A_report_reads_back_with_its_title_period_rows_totals_and_page_numbers()
    {
        var bytes = Pdf("درخواست‌ها به تفکیک شعبه",
            new ExportSheet("درخواست‌ها به تفکیک شعبه", ByBranch(), "تعداد درخواست‌ها به تفکیک شعبه", "بیشترین سهم از آن شعبهٔ مرکزی است.", "bar"));
        PdfText.IsPdf(bytes);
        using var pdf = PdfReader.Open(bytes);
        Assert.Equal(1, pdf.NumberOfPages);
        Assert.Equal("درخواست‌ها به تفکیک شعبه", pdf.Information.Title);
        Assert.Equal("بانک نمونه", pdf.Information.Author);
        var page = pdf.GetPage(1);
        var text = page.Text;
        // the head: organisation, title, the Jalali time it was made and the period
        Assert.Contains("بانک نمونه", text);
        Assert.Contains("درخواست‌ها به تفکیک شعبه", text);
        Assert.Contains("تهیه‌شده در ۱۴۰۵/۰۱/۰۱ ۰۰:۰۰", text);
        Assert.Contains("دوره: ۳۰ روز اخیر", text);
        Assert.Contains("درخواست وام · تعداد درخواست‌ها به تفکیک شعبه", text);
        // the rows as the Excel sheet has them, the total from the result
        Assert.Contains("شعبهتعداد درخواست", PdfText.Lines(page, "تعداد درخواست"));
        Assert.Contains("تهران۸۹", PdfText.Lines(page, "تهران"));
        Assert.Contains("اهواز۸", PdfText.Lines(page, "اهواز"));
        Assert.Contains("جمع کل۱۷۹", PdfText.Lines(page, "جمع کل"));
        Assert.Contains("خلاصه", text);
        Assert.Contains("بیشترین سهم از آن شعبهٔ مرکزی است.", text);
        // the foot
        Assert.Contains("صفحهٔ ۱ از ۱", text);
        Assert.Contains("تهیه‌شده برای مریم احمدی", text);
        // text, not pictures of text: every letter in the embedded Vazirmatn
        Assert.All(page.Letters, l => Assert.Contains("Vazirmatn", l.FontName));
    }

    [Fact]
    public void Bars_stand_one_per_group_the_first_at_the_right_each_as_tall_as_its_value()
    {
        using var pdf = PdfReader.Open(Chart(ByBranch(), "bar"));
        var page = pdf.GetPage(1);
        var bars = PdfText.Filled(page, Blue).OrderByDescending(b => b.Left).ToList();
        Assert.Equal(Branches.Length, bars.Count);
        for (var i = 0; i < bars.Count; i++)
            Assert.Equal(Counts[i] / 89.0, bars[i].Height / bars[0].Height, 2);
        // all on one baseline (zero), and each value written above its bar
        Assert.All(bars, b => Assert.Equal(bars[0].Bottom, b.Bottom, 1));
        Assert.Contains("۸۹", page.Text);
    }

    [Fact]
    public void Horizontal_bars_grow_leftwards_the_first_group_at_the_top()
    {
        using var pdf = PdfReader.Open(Chart(ByBranch(), "hbar"));
        var bars = PdfText.Filled(pdf.GetPage(1), Blue).OrderByDescending(b => b.Top).ToList();
        Assert.Equal(Branches.Length, bars.Count);
        for (var i = 0; i < bars.Count; i++)
            Assert.Equal(Counts[i] / 89.0, bars[i].Width / bars[0].Width, 2);
        // zero is at the right: every bar ends there
        Assert.All(bars, b => Assert.Equal(bars[0].Right, b.Right, 1));
    }

    [Fact]
    public void Stacked_bars_have_a_series_per_second_grouping_with_a_legend()
    {
        string[] statuses = ["تأیید شده", "در انتظار", "رد شده"];
        var r = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Dim("d0", "شعبه"), Dim("d1", "نتیجه"), Measure("m0", "تعداد")],
            Rows = [.. Branches.Take(3).SelectMany((b, i) => statuses.Select((s, j) => Row(("d0", b), ("d0Label", b), ("d1", s), ("d1Label", s), ("m0", 10 * (i + 1) + j))))],
            Totals = Row(("m0", 189)),
        };
        using var pdf = PdfReader.Open(Chart(r, "stacked"));
        var page = pdf.GetPage(1);
        // the largest series first, in the first colour: one piece in each of the three bars, and its square in the legend
        Assert.Equal(4, PdfText.Filled(page, Blue).Count);
        Assert.All(statuses, s => Assert.Contains(s, page.Text));
        Assert.Contains("جمع کل۱۸۹", PdfText.Lines(page, "جمع کل"));
    }

    [Fact]
    public void Lines_and_areas_mark_every_point()
    {
        foreach (var chart in new[] { "line", "area" })
        {
            using var pdf = PdfReader.Open(Chart(ByBranch(), chart));
            var page = pdf.GetPage(1);
            // a dot per point (a white ring under each, in white), the line itself stroked
            Assert.True(PdfText.Shapes(page, Blue) >= Branches.Length, chart);
            Assert.True(PdfText.Stroked(page, Blue) >= 1, chart);
            Assert.Contains("جمع کل۱۷۹", PdfText.Lines(page, "جمع کل"));
        }
    }

    [Theory]
    [InlineData("pie")]
    [InlineData("donut")]
    public void Pies_and_donuts_list_each_part_with_its_share(string chart)
    {
        using var pdf = PdfReader.Open(Chart(ByBranch(), chart));
        var text = pdf.GetPage(1).Text;
        // 89 of 179
        Assert.Contains("تهران: ۸۹ (۴۹٫۷٪)", text);
        Assert.Contains("اهواز: ۸ (۴٫۵٪)", text);
    }

    [Fact]
    public void A_pie_of_many_parts_folds_the_smallest_into_others()
    {
        var r = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Dim("d0", "شعبه"), Measure("m0", "تعداد")],
            Rows = [.. Enumerable.Range(1, 10).Select(i => Row(("d0", $"b{i}"), ("d0Label", "شعبهٔ " + PersianText.ToPersianDigits(i.ToString())), ("m0", 100 - i)))],
            Totals = Row(("m0", 945)),
        };
        var text = PdfText.All(Chart(r, "pie"));
        // the seven largest and «سایر» (8 + 9 + 10: 92 + 91 + 90)
        Assert.Contains("شعبهٔ ۷: ۹۳", text);
        Assert.Contains("سایر: ۲۷۳", text);
        Assert.DoesNotContain("شعبهٔ ۸:", text);
    }

    [Fact]
    public void A_funnel_narrows_stage_by_stage_in_its_order()
    {
        string[] stages = ["ثبت‌شده", "بررسی", "تأیید", "پرداخت"];
        var r = new QueryResult
        {
            Dataset = "instances", DatasetLabel = "پرونده‌ها",
            Columns = [Dim("d0", "مرحله"), Measure("m0", "تعداد")],
            // listed out of order: the result's stages put them in theirs
            Rows = [.. new[] { 2, 0, 3, 1 }.Select(i => Row(("d0", stages[i]), ("d0Label", stages[i]), ("m0", 1000 / (i + 1))))],
            Totals = Row(("m0", 2083)),
            Stages = [.. stages],
        };
        using var pdf = PdfReader.Open(Chart(r, "funnel"));
        var page = pdf.GetPage(1);
        var first = PdfText.Filled(page, FirstStage).Single();
        Assert.Equal(0.5, PdfText.Filled(page, "#0f4a96").Single().Width / first.Width, 2);
        // each stage's share of the first
        Assert.Contains("تأیید  ۳۳۳  (۳۳٫۳٪)", page.Text);
    }

    // ---- the colours a report's visual gives (ChartColors): the web's charts/options.ts draws them alike

    private const string Error = "#dc3c3d", Warning = "#fbb315", Success = "#0aac23", Info = "#1b64be";

    private static ExportSheet Coloured(QueryResult r, string chart, string visual) =>
        new("نمودار", r, null, null, chart, ChartColors.Of(Visuals.Clean(JsonNode.Parse(visual))));

    /// <summary>A measure's series wears the colour its visual gives it — its bars, its line and its square in the legend —;
    /// another keeps the palette's slot it has without one.</summary>
    [Fact]
    public void A_measures_series_wears_the_colour_its_visual_gives()
    {
        var r = new QueryResult
        {
            Dataset = "form:risks", DatasetLabel = "ریسک‌ها",
            Columns = [Dim("d0", "دسته"), Measure("m0", "بحرانی"), Measure("m1", "بالا"), Measure("m2", "متوسط")],
            Rows = [.. Branches.Take(4).Select((b, i) => Row(("d0", b), ("d0Label", b), ("m0", i + 1), ("m1", 2 * i + 1), ("m2", 3)))],
            Totals = Row(("m0", 10), ("m1", 16), ("m2", 12)),
        };
        foreach (var chart in new[] { "stacked", "bar", "hbar" })
        {
            using var pdf = PdfReader.Open(Pdf("ریسک‌ها", Coloured(r, chart, """{"colors":{"m0":"error","m1":"warning"}}""")));
            var page = pdf.GetPage(1);
            // a piece for each of the four categories and the square in the legend
            Assert.Equal(5, PdfText.Filled(page, Error).Count);
            Assert.Equal(5, PdfText.Filled(page, Warning).Count);
            // the third keeps the palette's third; the first two slots are nobody's
            Assert.Equal(5, PdfText.Filled(page, "#00b894").Count);
            Assert.Empty(PdfText.Filled(page, Blue));
            Assert.Empty(PdfText.Filled(page, "#f47230"));
        }
        using (var pdf = PdfReader.Open(Pdf("ریسک‌ها", Coloured(r, "line", """{"colors":{"m0":"error"}}"""))))
        {
            var page = pdf.GetPage(1);
            Assert.True(PdfText.Stroked(page, Error) >= 1);
            Assert.Equal(0, PdfText.Stroked(page, Blue));
            Assert.True(PdfText.Stroked(page, "#f47230") >= 1);
        }
    }

    /// <summary>The bars of a result of one measure each wear the colour its visual gives their category, the rest the series'
    /// own; beside the previous period's, or of a result of more measures (even where the chart draws one of them), and on a
    /// line, a series keeps one colour.</summary>
    [Fact]
    public void A_single_series_bars_wear_their_categories_colours()
    {
        const string visual = """{"colors":{"m0":"info"},"categoryColors":{"تهران":"error","اهواز":"warning"}}""";
        foreach (var chart in new[] { "bar", "hbar" })
        {
            using var pdf = PdfReader.Open(Pdf("شعبه‌ها", Coloured(ByBranch(), chart, visual)));
            var page = pdf.GetPage(1);
            Assert.Single(PdfText.Filled(page, Error));
            Assert.Single(PdfText.Filled(page, Warning));
            Assert.Equal(Branches.Length - 2, PdfText.Filled(page, Info).Count);
            Assert.Empty(PdfText.Filled(page, Blue));
        }
        // compared with the previous period, a bar's colour is its series' (beside the grey of the previous one)
        var compared = ByBranch();
        foreach (var row in compared.Rows) row["m0Prev"] = 5;
        compared.ComparePeriod = new PeriodInfo(Nowruz.AddDays(-60), Nowruz.AddDays(-30), "۳۰ روز قبل");
        using (var pdf = PdfReader.Open(Pdf("شعبه‌ها", Coloured(compared, "bar", visual))))
        {
            var page = pdf.GetPage(1);
            Assert.Empty(PdfText.Filled(page, Error));
            Assert.Equal(Branches.Length + 1, PdfText.Filled(page, Info).Count);
        }
        // of two measures of two units the file draws the first alone, its bars in its colour (the screen draws both)
        var amounts = ByBranch();
        amounts.Columns.Add(Measure("m1", "مجموع مبلغ", "currency", "sum"));
        foreach (var row in amounts.Rows) row["m1"] = 1e9;
        using (var pdf = PdfReader.Open(Pdf("شعبه‌ها", Coloured(amounts, "bar", visual))))
        {
            var page = pdf.GetPage(1);
            Assert.Empty(PdfText.Filled(page, Error));
            Assert.Empty(PdfText.Filled(page, Warning));
            Assert.Equal(Branches.Length, PdfText.Filled(page, Info).Count);
        }
        using (var pdf = PdfReader.Open(Pdf("شعبه‌ها", Coloured(ByBranch(), "line", visual))))
        {
            var page = pdf.GetPage(1);
            Assert.True(PdfText.Shapes(page, Info) >= Branches.Length);
            Assert.Equal(0, PdfText.Shapes(page, Error));
        }
    }

    /// <summary>Of two groupings, a series of the second wears the colour its visual gives its value — the raw value, whatever
    /// the label says —, a value without one its slot; «سایر» stays grey.</summary>
    [Fact]
    public void A_second_groupings_series_wears_the_colour_of_its_value()
    {
        (string Raw, string Label)[] statuses = [("approved", "تأیید شده"), ("pending", "در انتظار"), ("rejected", "رد شده")];
        var r = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Dim("d0", "شعبه"), Dim("d1", "نتیجه"), Measure("m0", "تعداد")],
            Rows = [.. Branches.Take(3).SelectMany((b, i) => statuses.Select((s, j) => Row(("d0", b), ("d0Label", b), ("d1", s.Raw), ("d1Label", s.Label), ("m0", 10 * (i + 1) + j))))],
            Totals = Row(("m0", 189)),
        };
        using var pdf = PdfReader.Open(Pdf("نتیجه‌ها", Coloured(r, "stacked", """{"categoryColors":{"approved":"success","rejected":"error","تأیید شده":"info"}}""")));
        var page = pdf.GetPage(1);
        // one piece in each of the three bars and the square in the legend
        Assert.Equal(4, PdfText.Filled(page, Success).Count);
        Assert.Equal(4, PdfText.Filled(page, Error).Count);
        // «در انتظار» is the second largest: the palette's second slot; the label names no colour
        Assert.Equal(4, PdfText.Filled(page, "#f47230").Count);
        Assert.Empty(PdfText.Filled(page, Blue));
        Assert.Empty(PdfText.Filled(page, Info));
    }

    /// <summary>A part of a pie or a donut wears the colour its visual gives its value, its square in the legend too.</summary>
    [Theory]
    [InlineData("pie")]
    [InlineData("donut")]
    public void A_values_part_wears_the_colour_its_visual_gives(string chart)
    {
        (string Raw, string Label, int Count)[] statuses = [("active", "در حال اجرا", 12), ("onHold", "متوقف", 3), ("closed", "بسته شده", 7), ("proposed", "پیشنهادی", 5)];
        var r = new QueryResult
        {
            Dataset = "form:projects", DatasetLabel = "پروژه‌ها",
            Columns = [Dim("d0", "وضعیت"), Measure("m0", "تعداد")],
            Rows = [.. statuses.Select(s => Row(("d0", s.Raw), ("d0Label", s.Label), ("m0", s.Count)))],
            Totals = Row(("m0", 27)),
        };
        using var pdf = PdfReader.Open(Pdf("پروژه‌ها", Coloured(r, chart, """{"categoryColors":{"active":"info","onHold":"warning","closed":"success"}}""")));
        var page = pdf.GetPage(1);
        // its part and its square in the legend
        Assert.Equal(2, PdfText.Shapes(page, Info));
        Assert.Equal(2, PdfText.Shapes(page, Warning));
        Assert.Equal(2, PdfText.Shapes(page, Success));
        Assert.Single(PdfText.Filled(page, Info));
        // the fourth keeps the palette's fourth slot; the first is nobody's
        Assert.Equal(2, PdfText.Shapes(page, "#f2a600"));
        Assert.Equal(0, PdfText.Shapes(page, Blue));
        Assert.Contains("متوقف: ۳ (۱۱٫۱٪)", page.Text);
    }

    /// <summary>A funnel's stage wears the colour its visual gives its value, its text white or the ink, as reads on it; the
    /// other stages keep the blues of their places.</summary>
    [Fact]
    public void A_funnels_stage_wears_the_colour_of_its_value_with_text_that_reads_on_it()
    {
        string[] stages = ["ثبت", "بررسی", "تأیید", "پرداخت"];
        var r = new QueryResult
        {
            Dataset = "instances", DatasetLabel = "پرونده‌ها",
            Columns = [Dim("d0", "مرحله"), Measure("m0", "تعداد")],
            Rows = [.. stages.Select((s, i) => Row(("d0", $"s{i}"), ("d0Label", s), ("m0", 1000 / (i + 1))))],
            Totals = Row(("m0", 2083)),
        };
        using var pdf = PdfReader.Open(Pdf("پرونده‌ها", Coloured(r, "funnel", """{"categoryColors":{"s2":"warning","s3":"error"}}""")));
        var page = pdf.GetPage(1);
        Assert.Single(PdfText.Filled(page, Warning));
        Assert.Single(PdfText.Filled(page, Error));
        Assert.Single(PdfText.Filled(page, FirstStage));
        Assert.Single(PdfText.Filled(page, "#0f4a96"));
        // the third place's blue is the heading's mark alone (no stage of the funnel's height)
        Assert.DoesNotContain(PdfText.Filled(page, "#1757ac"), b => b.Height > 20);
        // white on the blues and on error's red, the ink on warning's amber
        var white = PdfText.Written(page, "#ffffff");
        Assert.Contains("ثبت", white);
        Assert.Contains("پرداخت", white);
        Assert.DoesNotContain("تأیید", white);
        Assert.Contains("تأیید  ۳۳۳  (۳۳٫۳٪)", PdfText.Written(page, "#1f2937"));
    }

    [Fact]
    public void A_single_value_is_its_tiles_with_the_change_and_no_table()
    {
        var r = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Measure("m0", "تعداد درخواست"), Measure("m1", "مبلغ کل", "currency", "sum"), Measure("m2", "زمان رسیدگی", "hours", "avg")],
            Rows = [Row(("m0", 179), ("m1", 223_750_000_000L), ("m2", 61.5), ("m0Change", 0.12))],
            Totals = Row(("m0", 179), ("m1", 223_750_000_000L), ("m2", 61.5), ("m0Change", 0.12)),
            Period = new PeriodInfo(Nowruz.AddDays(-30), Nowruz, "ماه جاری"),
            ComparePeriod = new PeriodInfo(Nowruz.AddDays(-60), Nowruz.AddDays(-30), "ماه گذشته"),
        };
        var text = PdfReader.Open(Chart(r, "kpi")).GetPage(1).Text;
        Assert.Contains("تعداد درخواست۱۷۹۱۲٪ افزایش نسبت به ماه گذشته", text);
        Assert.Contains("۲۲۳٫۸ میلیارد ریال", text);
        Assert.Contains("۲٫۶ روز", text);
        Assert.DoesNotContain("جمع کل", text);
    }

    [Fact]
    public void A_gauge_fills_its_share()
    {
        var r = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Measure("m0", "نرخ تأیید", "percent", "avg")],
            Rows = [Row(("m0", 0.62))],
            Totals = Row(("m0", 0.62)),
        };
        using var pdf = PdfReader.Open(Chart(r, "gauge"));
        var page = pdf.GetPage(1);
        Assert.Contains("۶۲٪", page.Text);
        // the track (grid colour) and its 62% (the accent), both 5pt high
        var track = PdfText.Filled(page, "#e9ecf1").Single(x => Math.Abs(x.Height - 5) < 0.1);
        var share = PdfText.Filled(page, "#1757ac").Single(x => Math.Abs(x.Height - 5) < 0.1);
        Assert.Equal(0.62, share.Width / track.Width, 2);
        Assert.Equal(track.Right, share.Right, 1);
    }

    [Theory]
    [InlineData("treemap")]
    [InlineData("table")]
    public void A_chart_the_file_does_not_draw_leaves_its_table(string chart)
    {
        using var pdf = PdfReader.Open(Chart(ByBranch(), chart));
        var page = pdf.GetPage(1);
        Assert.Empty(PdfText.Filled(page, Blue));
        Assert.Contains("تهران۸۹", PdfText.Lines(page, "تهران"));
        Assert.Contains("جمع کل۱۷۹", PdfText.Lines(page, "جمع کل"));
    }

    [Fact]
    public void A_dashboard_has_its_text_blocks_and_reports_as_sections()
    {
        var bytes = ReportPdf.Document(new ReportPdfHeader("داشبورد تسهیلات", new PdfBrand("بانک نمونه", null), "مریم احمدی", "نمای ماهانهٔ درخواست‌ها"),
        [
            ReportPdf.TextSheet("یادداشت", "اعداد این داشبورد از سامانه است.\nبرای جزئیات به گزارش هر شعبه مراجعه کنید."),
            new ExportSheet("درخواست‌ها به تفکیک شعبه", ByBranch(), null, null, "bar"),
            new ExportSheet("سهم شعبه‌ها", ByBranch(), null, null, "donut"),
        ]);
        var text = PdfText.All(bytes);
        Assert.Contains("داشبورد تسهیلات", text);
        Assert.Contains("نمای ماهانهٔ درخواست‌ها", text);
        Assert.Contains("یادداشت", text);
        Assert.Contains("اعداد این داشبورد از سامانه است.", text);
        Assert.Contains("برای جزئیات به گزارش هر شعبه مراجعه کنید.", text);
        Assert.Contains("درخواست‌ها به تفکیک شعبه", text);
        Assert.Contains("سهم شعبه‌ها", text);
        // both of the same period: the head says it once for the file
        Assert.Contains("دوره: ۳۰ روز اخیر", text);
    }

    [Fact]
    public void A_wide_table_turns_the_page_and_a_long_one_runs_over_pages_with_its_heads()
    {
        var wide = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Dim("d0", "شعبه"), .. Enumerable.Range(0, 8).Select(i => Measure($"m{i}", "سنجهٔ " + PersianText.ToPersianDigits(i.ToString())))],
            Rows = [.. Branches.Select(b => Row([("d0", b), ("d0Label", b), .. Enumerable.Range(0, 8).Select(i => ($"m{i}", (JsonNode?)i))]))],
        };
        using (var pdf = PdfReader.Open(Chart(wide, "table")))
            Assert.True(pdf.GetPage(1).Width > pdf.GetPage(1).Height);

        var r = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Dim("d0", "شعبه"), Measure("m0", "تعداد")],
            Rows = [.. Enumerable.Range(1, 1200).Select(i => Row(("d0", $"b{i}"), ("d0Label", "شعبهٔ " + PersianText.ToPersianDigits(i.ToString())), ("m0", 5)))],
            Totals = Row(("m0", 6000)),
        };
        using var many = PdfReader.Open(Chart(r, "table"));
        Assert.True(many.NumberOfPages > 2);
        var pages = many.GetPages().ToList();
        var count = PersianText.ToPersianDigits(many.NumberOfPages.ToString());
        // every page headed with the title and the table's column titles, and numbered
        Assert.All(pages, p => Assert.Contains("نمودار", p.Text));
        Assert.Contains("شعبهتعداد", PdfText.Lines(pages[1], "تعداد"));
        Assert.Contains($"صفحهٔ ۲ از {count}", pages[1].Text);
        var all = string.Join("\n", pages.Select(p => p.Text));
        Assert.Contains("شعبهٔ ۱۰۰۰", all);
        Assert.DoesNotContain("شعبهٔ ۱۰۰۱", all);
        Assert.Contains("فقط ۱٬۰۰۰ ردیف اول از ۱٬۲۰۰ ردیف در این فایل آمده است؛ فایل اکسل همه را دارد.", all);
        Assert.Contains("جمع کل۶٬۰۰۰", pages.SelectMany(p => PdfText.Lines(p, "جمع کل")));
    }

    [Theory]
    [InlineData(true, 31)]
    [InlineData(true, 40)]
    [InlineData(false, 40)]
    [InlineData(false, 90)]
    public void A_horizontal_bar_chart_of_many_groups_stays_on_the_paper_and_with_its_heading(bool landscape, int groups)
    {
        var names = Enumerable.Range(1, groups).Select(i => "استان " + PersianText.ToPersianDigits(i.ToString())).ToList();
        var byProvince = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Dim("d0", "استان"), Measure("m0", "تعداد")],
            Rows = [.. names.Select((n, i) => Row(("d0", n), ("d0Label", n), ("m0", 500 - i)))],
        };
        // a table of eight columns after it turns the whole file sideways; a report before it puts its heading lower on a page
        var columns = landscape ? 7 : 2;
        var detail = new QueryResult
        {
            Dataset = "form:loan", DatasetLabel = "درخواست وام",
            Columns = [Dim("d0", "شعبه"), .. Enumerable.Range(0, columns).Select(i => Measure($"m{i}", "سنجهٔ " + PersianText.ToPersianDigits((i + 1).ToString())))],
            Rows = [.. Branches.Select(b => Row([("d0", b), ("d0Label", b), .. Enumerable.Range(0, columns).Select(i => ($"m{i}", (JsonNode?)(i + 1)))]))],
        };
        const string title = "وام‌ها به تفکیک استان";
        var bytes = Pdf("داشبورد استان‌ها", new ExportSheet("درخواست‌ها به تفکیک شعبه", ByBranch(), null, null, "table"),
            new ExportSheet(title, byProvince, null, null, "hbar"), new ExportSheet("جزئیات", detail, null, null, "table"));

        using var pdf = PdfReader.Open(bytes);
        var pages = pdf.GetPages().ToList();
        Assert.Equal(landscape, pages[0].Width > pages[0].Height);
        var drawn = pages.Select(p => (p.Number, Bars: PdfText.Filled(p, Blue))).Where(x => x.Bars.Count > 0).ToList();
        // a bar for every group, all on one page, above the foot (the content box ends 44 points above the paper's edge)
        var page = Assert.Single(drawn);
        Assert.Equal(groups, page.Bars.Count);
        Assert.True(page.Bars.All(b => b.Bottom >= 44 && b.Top <= pages[0].Height - 36),
            $"{(landscape ? "landscape" : "portrait")}, {groups} groups: the lowest bar ends {page.Bars.Min(b => b.Bottom):0.0} points above the paper's edge");
        // its heading on the same page
        Assert.Contains(title, pages[page.Number - 1].Text);
    }

    [Fact]
    public void A_value_axis_ticks_no_finer_than_its_labels_tell_apart()
    {
        static QueryResult Of(ResultColumn measure, params double[] values)
        {
            string[] groups = ["فنی", "پیمانکار و تأمین", "منابع انسانی"];
            return new()
            {
                Dataset = "form:risk", DatasetLabel = "ثبت و پایش ریسک", Noun = "ریسک", Columns = [Dim("d0", "دستهٔ ریسک"), measure],
                Rows = [.. groups.Select((g, i) => Row(("d0", g), ("d0Label", g), ("m0", values[i])))],
            };
        }

        // one risk of each kind: the axis beside the bars read «۰٫۲ … ۰٫۸» of a risk (the demo's project dashboard)
        var risks = PdfText.All(Chart(Of(Measure("m0", "تعداد"), 1, 1, 1), "stacked"));
        Assert.DoesNotContain("۰٫", risks);
        Assert.Contains("پیمانکار و تأمین", risks);
        // cases of seconds: «۰ ساعت» at every line of the axis; now its foot and a tenth of an hour above it
        var cycles = PdfText.All(Chart(Of(Measure("m0", "میانگین زمان چرخه", "hours", "avg"), 0.001, 0.002, 0.003), "line"));
        Assert.Contains("۰٫۱ ساعت", cycles);
        // a mean of scores keeps its finer steps
        var scores = PdfText.All(Chart(Of(Measure("m0", "میانگین امتیاز", null, "avg"), 0.2, 0.4, 1), "bar"));
        Assert.Contains("۰٫۸", scores);
    }

    [Fact]
    public void An_empty_result_says_so()
    {
        var r = new QueryResult { Dataset = "form:loan", DatasetLabel = "درخواست وام", Columns = [Dim("d0", "شعبه"), Measure("m0", "تعداد")] };
        Assert.Contains("برای این گزارش داده‌ای نیست.", PdfText.All(Chart(r, "bar")));
        Assert.Contains("بخشی برای آوردن در این فایل نیست.", PdfText.All(Pdf("خالی")));
    }

    [Fact]
    public void Values_read_as_the_screen_writes_them()
    {
        Assert.Equal("۱۲٬۵۰۰٬۰۰۰ ریال", ReportPdf.Value(12_500_000, "currency", null));
        Assert.Equal("۳ روز", ReportPdf.Value(72, "hours", null));
        Assert.Equal("۵٫۵ ساعت", ReportPdf.Value(5.5, "hours", null));
        Assert.Equal("۸۵٫۳٪", ReportPdf.Value(0.853, "percent", null));
        Assert.Equal("۴۲ پرونده", ReportPdf.Value(42, "integer", "پرونده"));
        Assert.Equal("۳٫۱۴", ReportPdf.Value(3.14159, null, null));
        Assert.Equal("۲۲۳٫۸ میلیارد ریال", ReportPdf.Compact(223_750_000_000, "currency"));
        Assert.Equal("۳۴ هزار", ReportPdf.Compact(34_000, null));
        Assert.Equal("۹٬۹۹۹", ReportPdf.Compact(9_999, null));
        Assert.Equal("۱۲٪ افزایش", ReportPdf.Change(0.12));
        Assert.Equal("۵٪ کاهش", ReportPdf.Change(-0.05));
        Assert.Equal("۰٪", ReportPdf.Change(0));
        Assert.Equal("—", ReportPdf.Value(null, Measure("m0", "x")));
        // groupings: a label, a date in Jalali, a value in Persian digits, or «(خالی)»
        var date = Dim("d0", "روز", "date");
        Assert.Equal("۱۴۰۵/۰۱/۰۱", ReportPdf.Label(Row(("d0", "2026-03-21")), date));
        Assert.Equal("۱۴۰۵/۰۱/۰۱", ReportPdf.Label(Row(("d0", "2026-03-20T20:30:00Z")), date));
        Assert.Equal("۱۲", ReportPdf.Label(Row(("d0", 12)), Dim("d0", "اقساط")));
        Assert.Equal("(خالی)", ReportPdf.Label(Row(), Dim("d0", "شعبه")));
    }
}
