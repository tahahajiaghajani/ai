using System.Globalization;
using System.Text.Json.Nodes;
using Raval.Core.Http;
using Raval.Core.Pdf;
using Raval.Core.Persian;
using Raval.Core.Storage;

namespace Raval.Modules.Reports;

/// <summary>What a report's or dashboard's PDF says of itself at the top of every page: its title, the organisation, the
/// period and when it was made; at the foot, for whom.</summary>
public sealed record ReportPdfHeader(string Title, PdfBrand Brand, string? GeneratedBy = null, string? Subtitle = null, string? Period = null)
{
    public DateTime GeneratedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Reports and dashboards as PDF files, made on the server (Core/Pdf: no browser, no Office). Every page is headed with the
/// title, the organisation (and its logo), the period and the Jalali date and numbered «صفحهٔ ۱ از ۳»; each report shows
/// its chart as the web draws it — KPI tiles (a gauge's share as a bar), bars, horizontal bars, stacked bars, lines, areas,
/// pies, donuts and funnels in the web's colours, or those its visual gives a measure or a value (<see cref="ChartColors"/>),
/// and right-to-left axes (a chart the file does not draw shows its table alone) —, then its rows as its Excel sheet lists
/// them (the previous period and the change when compared, «جمع کل» from the database's totals), its notes and its summary.
/// Values read as on the screen (the web's <c>fmt</c>), dates in Jalali, digits Persian; the numbers are the result's, never
/// computed here (a chart folds groups beyond its eighth into «سایر» as the web's does).
/// </summary>
public static class ReportPdf
{
    public const string ContentType = "application/pdf";
    /// <summary>The "chart" of a dashboard's text block among its sheets (<see cref="TextSheet"/>).</summary>
    public const string TextChart = "text";
    /// <summary>The "charts" of a dashboard's widget that did not run for its viewer (<see cref="NotRunSheet"/>): one whose
    /// report or data they may not read, and one that failed.</summary>
    public const string UnavailableChart = "unavailable", FailedChart = "failed";
    /// <summary>What a widget whose report or data the viewer may not read says, in a dashboard's PDF as on its page (web
    /// modules/reports/Dashboards.tsx): no error of the dashboard, so said quietly.</summary>
    public const string Unavailable = "دادهٔ این ابزارک برای شما در دسترس نیست";
    /// <summary>The most rows one table of a file lists; a note names the rest (its Excel file holds them all).</summary>
    public const int MaxTableRows = 1000;

    // the web's colours (charts/options.ts): the palette's hues on paper, in their order
    private static readonly PdfColor[] Palette = [.. ChartPalette.Tokens.Take(ChartPalette.Hues).Select(t => PdfColor.Hex(t.Light))];
    private static readonly PdfColor[] Stages =
        [.. new[] { "#0e3d7e", "#0f4a96", "#1757ac", "#1b64be", "#2370cd", "#257de0", "#338ced", "#519ced", "#6aabf1", "#84b9f3" }.Select(PdfColor.Hex)];
    private static readonly PdfColor Ink = PdfColor.Hex("#1f2937"), Ink2 = PdfColor.Hex("#6b7280"), Grid = PdfColor.Hex("#e9ecf1"),
        Muted = PdfColor.Hex("#b8c0cc"), Accent = PdfColor.Hex("#1757ac"), Warn = PdfColor.Hex("#b45309"), Rule = PdfColor.Hex("#d5dbe3");
    private const int MaxSlots = 8;
    private const string Other = "سایر";
    private const float Margin = 36;
    private const float ChartHeight = 210;
    /// <summary>Axis labels, legends and value labels.</summary>
    private const float Small = 7.5f;

    private static PdfFont Regular => PdfFont.Regular;
    private static PdfFont Bold => PdfFont.Bold;

    /// <summary>A dashboard's text block, in its place among the report sheets.</summary>
    public static ExportSheet TextSheet(string? title, string text) => new(title ?? "", new QueryResult(), null, text, TextChart);

    /// <summary>A dashboard's widget that did not run for its viewer, in its place under its own title on the dashboard (never its
    /// report's, which they may not read): as its page shows it, <see cref="Unavailable"/> when they may not read its report or
    /// its data (the run answers 403 or 404: security trimming), else its error — a widget broken for everyone (410
    /// <see cref="ReportStore.WidgetBroken"/>: its report deleted) among them.</summary>
    public static ExportSheet NotRunSheet(string? title, ApiException error) => error.Status is 403 or 404
        ? new(title ?? "", new QueryResult(), null, Unavailable, UnavailableChart)
        : new(title ?? "", new QueryResult(), null, error.Message, FailedChart);

    /// <summary>Whether a sheet is a report's result (not a text block nor a widget that did not run).</summary>
    public static bool IsResult(ExportSheet sheet) => sheet.Chart is not (TextChart or UnavailableChart or FailedChart);

    public static string FileName(string title) => BlobStore.SafeName($"{title} {Jalali.Format(DateTime.UtcNow).Replace('/', '-')}.pdf");

    public static byte[] Document(ReportPdfHeader header, IReadOnlyList<ExportSheet> sheets)
    {
        var doc = new PdfDocument { Title = header.Title, Subject = header.Subtitle, Author = header.Brand.Name, CreatedUtc = header.GeneratedAt };
        var made = Jalali.Format(header.GeneratedAt, withTime: true, persianDigits: true);
        var period = header.Period ?? CommonPeriod(sheets);
        // a table of many columns reads on a page turned sideways
        var wide = sheets.Any(s => IsResult(s) && Headers(s.Result).Count > 7 && !TilesOnly(s.Result, Drawn(s)));
        var flow = new PdfFlow(doc, Margin, f => Head(f, header, period, made), bottomMargin: 44, landscape: wide);
        if (!string.IsNullOrWhiteSpace(header.Subtitle))
        {
            flow.Paragraph(header.Subtitle, Regular, 10, Ink2);
            flow.Space(6);
        }
        // a report alone is the document's title; a dashboard's are its sections
        var titled = sheets.Count != 1 || sheets[0].Title != header.Title;
        if (sheets.Count == 0) flow.Paragraph("بخشی برای آوردن در این فایل نیست.", Regular, 10, Ink2);
        for (var i = 0; i < sheets.Count; i++)
        {
            if (i > 0) flow.Space(18);
            if (sheets[i].Chart == TextChart) TextBlock(flow, sheets[i]);
            else if (!IsResult(sheets[i])) NotRun(flow, sheets[i]);
            else Sheet(flow, sheets[i], titled);
        }
        flow.Footers((page, n, count) => Foot(page, n, count, header));
        return doc.ToArray();
    }

    /// <summary>The period every report of the file is of, when they share one.</summary>
    private static string? CommonPeriod(IReadOnlyList<ExportSheet> sheets)
    {
        var labels = sheets.Where(IsResult).Select(s => s.Result.Period?.Label).Distinct().ToList();
        return labels is [{ } one] ? one : null;
    }

    // ------------------------------------------------------------------------------------------------ page head and foot

    private static void Head(PdfFlow f, ReportPdfHeader h, string? period, string made)
    {
        var page = f.Page;
        var top = f.Y;
        var right = f.Right;
        const float band = 32;
        if (h.Brand.Logo is { } logo)
        {
            var scale = Math.Min(band / logo.Height, 96f / logo.Width);
            var (w, lh) = (logo.Width * scale, logo.Height * scale);
            page.Image(logo, right - w, top + (band - lh) / 2, w, lh);
            right -= w + 8;
        }
        var width = right - f.Left;
        var first = top + Bold.AscentAt(11);
        var org = TextLayout.Line(h.Brand.Name, Bold, 9, width * 0.4f);
        page.Text(org, f.Left, first, Ink2);
        page.Text(h.Title, f.Left + org.Width + 16, first, width - org.Width - 16, Bold, 11, Ink);
        var second = top + 19 + Regular.AscentAt(8.5f);
        var when = TextLayout.Line("تهیه‌شده در " + made, Regular, 8.5f, width * 0.5f);
        page.Text(when, f.Left, second, Ink2);
        if (!string.IsNullOrWhiteSpace(period)) page.Text("دوره: " + period, f.Left + when.Width + 16, second, width - when.Width - 16, Regular, 8.5f, Ink2);
        page.Line(f.Left, top + band + 4, f.Right, top + band + 4, Accent, 1);
        f.Y = top + band + 14;
    }

    private static void Foot(PdfPage page, int n, int count, ReportPdfHeader h)
    {
        var y = page.Height - 22;
        page.Line(Margin, y - 12, page.Width - Margin, y - 12, Rule, 0.5f);
        page.Text($"صفحهٔ {Digits(n)} از {Digits(count)}", Margin, y, page.Width - 2 * Margin, Regular, 8, Ink2, TextAlign.Center);
        if (h.GeneratedBy is { Length: > 0 } by)
            page.Text("تهیه‌شده برای " + by, page.Width / 2 + 50, y, page.Width / 2 - 50 - Margin, Regular, 8, Ink2);
    }

    // ------------------------------------------------------------------------------------------------ sections

    /// <summary>The height a section's heading takes.</summary>
    private static float HeadingHeight => PdfFlow.LineHeight(Bold, 12.5f) + 2;

    /// <summary>A section's heading; it goes to the next page with the first <paramref name="keep"/> points of what it heads
    /// rather than end a page alone.</summary>
    private static void Heading(PdfFlow flow, string title, float keep = 60)
    {
        var lh = PdfFlow.LineHeight(Bold, 12.5f);
        flow.Need(HeadingHeight + keep);
        flow.Page.FillRect(flow.Right - 3, flow.Y + 3, 3, lh - 6, Accent);
        flow.Page.Text(title, flow.Left, flow.Y + Bold.AscentAt(12.5f) * 1.025f, flow.Width - 9, Bold, 12.5f, Ink);
        flow.Space(HeadingHeight);
    }

    private static void TextBlock(PdfFlow flow, ExportSheet sheet)
    {
        if (!string.IsNullOrWhiteSpace(sheet.Title)) Heading(flow, sheet.Title);
        foreach (var para in (sheet.Narrative ?? "").Split('\n')) flow.Paragraph(para.TrimEnd('\r'), Regular, 10, Ink);
    }

    /// <summary>A widget that did not run: its title and one line — in the muted ink when its viewer may not read it (no error
    /// colour: nothing is wrong with the dashboard), in the warning colour when it failed.</summary>
    private static void NotRun(PdfFlow flow, ExportSheet sheet)
    {
        if (!string.IsNullOrWhiteSpace(sheet.Title)) Heading(flow, sheet.Title, PdfFlow.LineHeight(Regular, 10));
        flow.Paragraph(sheet.Narrative ?? "", Regular, 10, sheet.Chart == FailedChart ? Warn : Ink2);
    }

    /// <summary>The chart a sheet is drawn as: its own when that fits the result, else the advisor's (the web's own fallback).</summary>
    private static string Drawn(ExportSheet sheet) => ChartAdvisor.Drawn(sheet.Chart, new QuerySpec { Dataset = sheet.Result.Dataset }, sheet.Result);

    /// <summary>A single value's tiles say all of it: no table under them.</summary>
    private static bool TilesOnly(QueryResult r, string chart) =>
        chart is "kpi" or "gauge" && !r.Dimensions.Any() && r.Measures.Any() && r.Measures.Count() <= 4 && (r.Rows.Count > 0 || r.Totals is not null);

    /// <summary>The height of a horizontal bar chart of <paramref name="n"/> groups, before the page's room limits it.</summary>
    private static float HbarHeight(int n) => Math.Clamp(n * 15f + 36, 140, 560);

    /// <summary>About how tall the first block under a report's heading is, at most <paramref name="room"/> (all a chart may
    /// take): its chart, else the start of its table.</summary>
    private static float FirstBlock(QueryResult r, string chart, float room) => Math.Min(room, chart switch
    {
        "kpi" or "gauge" => 90,
        "bar" or "stacked" or "line" or "area" => ChartHeight + 30,
        "hbar" => HbarHeight(r.Rows.Count) + 30,
        "pie" or "donut" => ChartHeight - 20,
        "funnel" => r.Rows.Count * 24f,
        _ => 90,
    });

    /// <summary>The height of a paragraph across the content box.</summary>
    private static float ParagraphHeight(PdfFlow flow, string text, PdfFont font, float size) =>
        TextLayout.Lines(text, font, size, flow.Width, TextDirection.Rtl).Count * PdfFlow.LineHeight(font, size);

    private static void Sheet(PdfFlow flow, ExportSheet sheet, bool titled)
    {
        var r = sheet.Result;
        var chart = Drawn(sheet);
        var about = new List<string?> { r.DatasetLabel, string.IsNullOrWhiteSpace(sheet.Description) ? r.Period?.Label : sheet.Description };
        if (r.ComparePeriod is not null) about.Add("در مقایسه با " + r.ComparePeriod.Label);
        var line = string.Join(" · ", about.Where(s => !string.IsNullOrWhiteSpace(s)));
        // the chart takes at most what a page holds under its heading and the lines above it (a landscape page holds less):
        // it never runs off the paper, and the heading goes to the next page with it
        var lead = ParagraphHeight(flow, line, Regular, 8.5f) + r.Warnings.Sum(w => ParagraphHeight(flow, w, Regular, 8.5f)) + 8;
        var room = flow.ContentHeight - (titled ? HeadingHeight : 0) - lead;
        if (titled) Heading(flow, sheet.Title, lead + FirstBlock(r, chart, room));
        flow.Paragraph(line, Regular, 8.5f, Ink2);
        foreach (var w in r.Warnings) flow.Paragraph(w, Regular, 8.5f, Warn);
        flow.Space(8);

        var drawn = (r.Rows.Count > 0 || r.Totals is not null) && Chart(flow, r, chart, room, sheet.Colors ?? ChartColors.None);
        if (drawn) flow.Space(12);
        // any result but a single value's tiles lists its rows under its chart
        if (!(drawn && TilesOnly(r, chart))) Table(flow, r);
        Notes(flow, r);
        if (!string.IsNullOrWhiteSpace(sheet.Narrative))
        {
            flow.Space(8);
            flow.Need(PdfFlow.LineHeight(Bold, 10) + 2 * PdfFlow.LineHeight(Regular, 9.5f));
            flow.Paragraph("خلاصه", Bold, 10, Ink);
            flow.Paragraph(sheet.Narrative, Regular, 9.5f, Ink);
        }
    }

    private static void Notes(PdfFlow flow, QueryResult r)
    {
        string? note = null;
        if (r.Rows.Count > MaxTableRows)
            note = $"فقط {Count(MaxTableRows)} ردیف اول از {Count(r.Rows.Count)} ردیف در این فایل آمده است؛ فایل اکسل همه را دارد.";
        else if (r.Truncated) note = $"فقط {Count(r.Rows.Count)} ردیف اول آمده است.";
        if (note is null) return;
        flow.Space(4);
        flow.Paragraph(note, Regular, 8.5f, Ink2);
    }

    // ------------------------------------------------------------------------------------------------ the table

    /// <summary>The table's columns as the Excel sheet has them: the groupings, then each measure (with the previous period's
    /// value and the change when compared).</summary>
    private static List<(string Title, Func<JsonObject, string> Cell, bool Number)> Headers(QueryResult r)
    {
        var list = new List<(string, Func<JsonObject, string>, bool)>();
        foreach (var d in r.Dimensions) list.Add((d.Label, x => Label(x, d), false));
        foreach (var m in r.Measures)
        {
            list.Add((m.Label, x => Value(x[m.Key], m), true));
            if (r.ComparePeriod is not { } compare) continue;
            list.Add(($"{m.Label} ({compare.Label})", x => Value(x[m.Key + "Prev"], m), true));
            list.Add(("تغییر", x => Num(x[m.Key + "Change"]) is { } c ? Change(c) : "—", true));
        }
        return list;
    }

    private static void Table(PdfFlow flow, QueryResult r)
    {
        var headers = Headers(r);
        if (headers.Count == 0) return;
        if (r.Rows.Count == 0)
        {
            flow.Paragraph("برای این گزارش داده‌ای نیست.", Regular, 9, Ink2);
            return;
        }
        var dims = r.Dimensions.Count();
        var columns = headers.Select(h => new PdfColumn(h.Title, h.Number ? 1f : 1.6f, h.Number ? TextAlign.Left : TextAlign.Right)).ToList();
        var rows = r.Rows.Take(MaxTableRows).Select(x => (IReadOnlyList<PdfCell>)headers.Select(h => new PdfCell(h.Cell(x))).ToList());
        IReadOnlyList<PdfCell>? footer = null;
        if (r.Totals is { } totals && dims > 0 && r.Measures.Any())
            footer = headers.Select((h, i) => new PdfCell(i == 0 ? "جمع کل" : i < dims ? "" : h.Cell(totals), Bold: true)).ToList();
        PdfTable.Draw(flow, columns, rows, new PdfTableStyle { FontSize = headers.Count > 9 ? 7.5f : 8.5f }, footer: footer);
    }

    // ------------------------------------------------------------------------------------------------ values as people read them

    private static double? Num(JsonNode? v) => ReportEngine.Num(v) is { } d ? (double)d : null;

    private static string Digits(int n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));
    private static string Count(int n) => PersianText.FormatNumber(n);

    private static bool IsDate(ResultColumn c) => c.Type == "date" || c.Format == "date";

    private static string Date(JsonNode v) =>
        Periods.TryParseInstant(v.ToString(), out var utc, out _) ? Jalali.Format(utc, persianDigits: true) : PersianText.ToPersianDigits(v.ToString());

    /// <summary>A grouping's value as the web's cellLabel reads it: its label, else the value (a date in Jalali), else «(خالی)».</summary>
    internal static string Label(JsonObject row, ResultColumn d)
    {
        if (row[d.Key + "Label"] is { } label) return label.ToString();
        if (row[d.Key] is not { } v) return ReportEngine.Empty;
        return IsDate(d) ? Date(v) : PersianText.ToPersianDigits(v.ToString());
    }

    /// <summary>A measure's value as the web's <c>fmt</c> writes it: «۱۲٬۵۰۰٬۰۰۰ ریال», «۳٫۲ روز», «۸۵٪», a date in Jalali, «—» for none.</summary>
    internal static string Value(JsonNode? v, ResultColumn c)
    {
        if (v is null) return "—";
        if (IsDate(c)) return Date(v);
        if (Num(v) is not { } n)
        {
            var text = v.ToString();
            return text.Length == 0 ? "—" : PersianText.ToPersianDigits(text);
        }
        return Value(n, c.Format, c.Unit);
    }

    internal static string Value(double n, string? format, string? unit) => format switch
    {
        "percent" => Fmt.Percent(n),
        "currency" => Fmt.Number(n, 0) + " ریال",
        "hours" => Math.Abs(n) >= 48 ? Fmt.Number(n / 24, 1) + " روز" : Fmt.Number(n, 1) + " ساعت",
        "days" => Fmt.Number(n, 1) + " روز",
        "seconds" => Fmt.Number(n, 1) + " ثانیه",
        "mb" => Fmt.Number(n, 1) + " مگابایت",
        "integer" => Fmt.Number(n, 0) + (unit is null ? "" : " " + unit),
        _ => Fmt.Number(n, Math.Abs(n) >= 100 ? 0 : 2) + (unit is null ? "" : " " + unit),
    };

    /// <summary>Compact numbers for axes, tiles and labels (the web's <c>fmtCompact</c>): «۱۲٫۵ میلیارد», «۳۴۰ هزار».</summary>
    internal static string Compact(double n, string? format)
    {
        if (format == "percent") return Fmt.Percent(n);
        if (format is "hours" or "days" or "seconds" or "mb") return Value(n, format, null);
        var a = Math.Abs(n);
        var suffix = format == "currency" ? " ریال" : "";
        if (a >= 1e12) return Fmt.Number(n / 1e12, 1) + " هزار میلیارد" + suffix;
        if (a >= 1e9) return Fmt.Number(n / 1e9, 1) + " میلیارد" + suffix;
        if (a >= 1e6) return Fmt.Number(n / 1e6, 1) + " میلیون" + suffix;
        if (a >= 1e4) return Fmt.Number(n / 1e3, 1) + " هزار" + suffix;
        return Fmt.Number(n, a >= 100 ? 0 : 2) + suffix;
    }

    /// <summary>A change against the previous period: «۱۲٪ افزایش», «۵٪ کاهش», «۰٪».</summary>
    internal static string Change(double ratio) => ratio == 0 ? Fmt.Percent(0) : Fmt.Change(ratio);

    private static string Share(double part, double whole) => Fmt.Number(part / whole * 100, 1) + "٪";

    // ------------------------------------------------------------------------------------------------ charts

    /// <summary>Draws the chart within <paramref name="room"/> points of height (its legend included) where it can grow, its
    /// series and categories in the colours its visual gives them.</summary>
    private static bool Chart(PdfFlow flow, QueryResult r, string chart, float room, ChartColors colors) => chart switch
    {
        "kpi" => Tiles(flow, r, gauge: false),
        "gauge" => Tiles(flow, r, gauge: true),
        "bar" or "hbar" or "stacked" or "line" or "area" => Cartesian(flow, r, chart, room, colors),
        "pie" or "donut" => Pie(flow, r, donut: chart == "donut", colors),
        "funnel" => Funnel(flow, r, colors),
        _ => false,
    };

    /// <summary>A colour the visual gives, else the default.</summary>
    private static PdfColor Or(string? hex, PdfColor fallback) => hex is null ? fallback : PdfColor.Hex(hex);

    /// <summary>The measures a chart draws on its one value axis: the first that is no date, and those of its format and unit.</summary>
    private static List<ResultColumn> ChartMeasures(QueryResult r)
    {
        var ms = r.Measures.Where(m => m.Type != "date").ToList();
        if (ms.Count == 0) return ms;
        static string UnitOf(ResultColumn m) => (m.Format ?? "") + "\u001f" + (m.Unit ?? "");
        return ms.Where(m => UnitOf(m) == UnitOf(ms[0])).ToList();
    }

    // ---- KPI tiles and gauges

    private static bool Tiles(PdfFlow flow, QueryResult r, bool gauge)
    {
        var ms = r.Measures.Take(4).ToList();
        if (ms.Count == 0) return false;
        var values = r.Totals ?? (!r.Dimensions.Any() && r.Rows.Count > 0 ? r.Rows[0] : null);
        const float gap = 10, pad = 9;
        var h = gauge ? 80f : 66f;
        flow.Need(h);
        var page = flow.Page;
        var w = Math.Min(230, (flow.Width - gap * (ms.Count - 1)) / ms.Count);
        var top = flow.Y;
        for (var i = 0; i < ms.Count; i++)
        {
            var m = ms[i];
            // the first tile at the right
            var right = flow.Right - i * (w + gap);
            var left = right - w;
            var inner = w - 2 * pad;
            page.StrokeRect(left, top, w, h, Rule, 0.75f);
            page.FillRect(left, top, w, 3, Accent);
            page.Text(m.Label, left + pad, top + 8 + Regular.AscentAt(9), inner, Regular, 9, Ink2);
            var v = values?[m.Key];
            var shown = IsDate(m) ? Value(v, m) : Num(v) is { } n ? Compact(n, m.Format) : "—";
            // a long value is set smaller rather than cut
            var wide = TextLayout.Width(shown, Bold, 17);
            var size = wide > inner ? Math.Max(10, 17 * inner / wide) : 17;
            page.Text(shown, left + pad, top + 22 + Bold.AscentAt(17), inner, Bold, size, Ink);
            if (gauge && Num(v) is { } ratio)
            {
                // the share of the whole, filled from the right
                var fill = (float)Math.Clamp(ratio, 0, 1) * inner;
                page.FillRect(left + pad, top + 52, inner, 5, Grid);
                page.FillRect(right - pad - fill, top + 52, fill, 5, Accent);
            }
            var change = Num(values?[m.Key + "Change"]);
            var sub = change is { } c && r.ComparePeriod is not null ? Change(c) + " نسبت به " + r.ComparePeriod.Label : r.Period?.Label;
            if (sub is not null) page.Text(sub, left + pad, top + h - 8 - Regular.DescentAt(8), inner, Regular, 8, Ink2);
        }
        flow.Space(h);
        return true;
    }

    // ---- bars, lines and areas

    /// <summary>A series of a bar, line or area chart: its points' values, those of «سایر» (grey) and, of the one series of bars,
    /// the colours the visual gives their categories.</summary>
    private sealed record Series(string Name, PdfColor Color, double?[] Values, bool[]? Others = null, PdfColor?[]? Own = null);

    /// <summary>The categories and series a bar, line or area chart draws (the web's <c>cartesian</c>): of two groupings the first
    /// along the axis and the second as series (its seven largest and «سایر»), each in its value's colour; of one each measure
    /// of the first one's unit in its own and, when compared, the first one's previous period in grey — bars of a single
    /// series each in its category's colour, when the visual gives one.</summary>
    private static (List<string> Categories, List<Series> Series, ResultColumn Measure)? Plot(QueryResult r, bool line, ChartColors colors)
    {
        var ds = r.Dimensions.ToList();
        var ms = ChartMeasures(r);
        if (ds.Count == 0 || ms.Count == 0) return null;
        var rows = r.Rows;
        if (ds.Count >= 2)
        {
            var (m, d0, d1) = (ms[0], ds[0], ds[1]);
            var categories = rows.Select(x => Label(x, d0)).Distinct().ToList();
            var order = new List<string>();
            var totals = new Dictionary<string, double>();
            // each series' value (the first of its label), which its colour is of
            var values = new Dictionary<string, JsonNode?>();
            foreach (var x in rows)
            {
                var g = Label(x, d1);
                if (!totals.ContainsKey(g)) { totals[g] = 0; order.Add(g); values[g] = x[d1.Key]; }
                totals[g] += Num(x[m.Key]) ?? 0;
            }
            var ordered = order.OrderByDescending(g => totals[g]).ToList();
            var folded = ordered.Count > MaxSlots;
            var shown = folded ? ordered.Take(MaxSlots - 1).ToHashSet() : ordered.ToHashSet();
            List<string> names = folded ? [.. ordered.Take(MaxSlots - 1), Other] : ordered;
            var cells = new Dictionary<(string, string), double>();
            foreach (var x in rows)
            {
                var g = Label(x, d1);
                var key = (Label(x, d0), shown.Contains(g) ? g : Other);
                cells[key] = cells.GetValueOrDefault(key) + (Num(x[m.Key]) ?? 0);
            }
            var series = names.Select((name, i) => new Series(name, folded && name == Other ? Muted : Or(colors.Value(values.GetValueOrDefault(name)), Palette[i % Palette.Length]),
                categories.Select(c => cells.TryGetValue((c, name), out var v) ? v : line ? (double?)null : 0).ToArray())).ToList();
            return (categories, series, m);
        }
        var d = ds[0];
        var list = ms.Select((m, i) => new Series(m.Label, Or(colors.Measure(m.Key), Palette[i % Palette.Length]), rows.Select(x => Num(x[m.Key])).ToArray(),
            rows.Select(x => x["isOther"] is not null).ToArray())).ToList();
        var prev = ms[0].Key + "Prev";
        if (r.ComparePeriod is not null && rows.Any(x => x.ContainsKey(prev)))
            list.Add(new Series($"{ms[0].Label} ({r.ComparePeriod.Label})", Muted, rows.Select(x => Num(x[prev])).ToArray()));
        // the bars of a result of one measure, drawn alone: each in its category's colour, when the visual gives one (the web's
        // ownBars: a result of more measures is coloured by its measures, whichever of them a chart draws)
        if (!line && list.Count == 1 && r.Measures.Count(m => m.Type != "date") == 1)
            list[0] = list[0] with { Own = [.. rows.Select(x => colors.Value(x[d.Key]) is { } hex ? PdfColor.Hex(hex) : (PdfColor?)null)] };
        return (rows.Select(x => Label(x, d)).ToList(), list, ms[0]);
    }

    /// <summary>The finest step the labels of a format tell apart (<see cref="Compact"/>: whole numbers of a count, tenths of a
    /// duration or a size; the web's <c>LABEL_STEP</c>), 0 for the rest.</summary>
    private static double LabelStep(string? format) => format switch
    {
        "integer" => 1,
        "hours" or "days" or "seconds" or "mb" => 0.1,
        _ => 0,
    };

    /// <summary>Round steps from the lowest value (or zero) to the highest (or zero), never finer than the labels of the format
    /// tell apart: a count of one read «۰٫۲ … ۰٫۸» beside its bars, cases of seconds «۰ ساعت» at every line.</summary>
    private static double[] Ticks(double lo, double hi, string? format)
    {
        lo = Math.Min(lo, 0);
        hi = Math.Max(hi, 0);
        if (hi - lo < 1e-12) hi = lo + 1;
        var raw = (hi - lo) / 5;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var norm = raw / magnitude;
        var step = Math.Max((norm < 1.5 ? 1 : norm < 3 ? 2 : norm < 7 ? 5 : 10) * magnitude, LabelStep(format));
        var first = Math.Floor(lo / step + 1e-9);
        var last = Math.Ceiling(hi / step - 1e-9);
        return Enumerable.Range(0, (int)(last - first) + 1).Select(k => (first + k) * step).ToArray();
    }

    /// <summary>The legend: a square of each series' colour and its name, from the right edge leftwards, wrapping. Returns its
    /// height; draws only on a page.</summary>
    private static float Legend(PdfPage? page, IReadOnlyList<(string Name, PdfColor Color)> items, float left, float right, float top)
    {
        const float square = 7, gap = 14;
        var lh = PdfFlow.LineHeight(Regular, Small);
        var x = right;
        var y = top;
        foreach (var (name, color) in items)
        {
            var label = TextLayout.Line(name, Regular, Small, Math.Min(170, right - left - square - 4));
            var w = square + 4 + label.Width;
            if (x - w < left && x < right)
            {
                x = right;
                y += lh;
            }
            if (page is not null)
            {
                page.FillRect(x - square, y + (lh - square) / 2, square, square, color);
                page.Text(label, x - square - 4 - label.Width, y + Regular.AscentAt(Small) * 1.025f, Ink2);
            }
            x -= w + gap;
        }
        return y + lh - top;
    }

    /// <summary>The labels of the categories along a horizontal axis, centred under their slots; every k-th one when they do not
    /// all fit.</summary>
    private static void AxisLabels(PdfPage page, IReadOnlyList<string> labels, Func<int, float> center, float slot, float y, float left, float right)
    {
        var widest = labels.Max(l => Math.Min(90, TextLayout.Width(l, Regular, Small)));
        var every = Math.Max(1, (int)Math.Ceiling((widest + 6) / slot));
        var box = Math.Min(slot * every - 4, right - left);
        var baseline = y + Regular.AscentAt(Small);
        for (var i = 0; i < labels.Count; i += every)
        {
            var x = Math.Clamp(center(i) - box / 2, left, right - box);
            page.Text(labels[i], x, baseline, box, Regular, Small, Ink2, TextAlign.Center);
        }
    }

    private static bool Cartesian(PdfFlow flow, QueryResult r, string type, float room, ChartColors colors)
    {
        var line = type is "line" or "area";
        if (Plot(r, line, colors) is not { } plot || plot.Categories.Count == 0) return false;
        var (cats, series, m) = plot;
        if (!series.Any(s => s.Values.Any(v => v is not null))) return false;
        var horizontal = type == "hbar";
        var stacked = type == "stacked";
        var n = cats.Count;
        var legend = series.Count > 1 ? series.Select(s => (s.Name, s.Color)).ToList() : new List<(string Name, PdfColor Color)>();
        var legendHeight = legend.Count > 0 ? Legend(null, legend, flow.Left, flow.Right, 0) + 6 : 0;
        // within the room a page leaves it (never less than a column chart's height: on a page of its own it still fits); many
        // groups then get thinner bars, their names every other one or so (the table under the chart lists them all)
        var height = Math.Max(60, Math.Min(horizontal ? HbarHeight(n) : ChartHeight, Math.Max(room, ChartHeight) - legendHeight));
        flow.Need(height + legendHeight);
        var page = flow.Page;
        if (legend.Count > 0) Legend(page, legend, flow.Left, flow.Right, flow.Y);
        var top = flow.Y + legendHeight;
        var bottom = top + height;

        // the value range: stacked bars by their sums above and below zero
        double lo = 0, hi = 0;
        for (var i = 0; i < n; i++)
        {
            double up = 0, down = 0;
            foreach (var s in series)
            {
                if (s.Values[i] is not { } v) continue;
                if (stacked)
                {
                    if (v >= 0) up += v; else down += v;
                }
                else
                {
                    hi = Math.Max(hi, v);
                    lo = Math.Min(lo, v);
                }
            }
            hi = Math.Max(hi, up);
            lo = Math.Min(lo, down);
        }
        var ticks = Ticks(lo, hi, m.Format);
        (lo, hi) = (ticks[0], ticks[^1]);
        var tickLabels = ticks.Select(t => Compact(t, m.Format)).ToList();
        var labelHeight = PdfFlow.LineHeight(Regular, Small) + 2;
        var single = series.Count == 1 && n <= 15 && !stacked;

        if (horizontal)
        {
            // categories down the right side, the first at the top; bars grow leftwards from zero
            var labelWidth = Math.Min(flow.Width * 0.3f, cats.Max(c => TextLayout.Width(c, Regular, Small)) + 8);
            var valueWidth = single ? series[0].Values.Max(v => v is { } x ? TextLayout.Width(Compact(x, m.Format), Regular, Small) : 0) + 6 : 4;
            var plotRight = flow.Right - labelWidth;
            var plotLeft = flow.Left + valueWidth;
            var plotTop = top;
            var plotBottom = bottom - labelHeight;
            float X(double v) => plotRight - (float)((v - lo) / (hi - lo)) * (plotRight - plotLeft);
            var rowHeight = (plotBottom - plotTop) / n;
            float Cy(int i) => plotTop + (i + 0.5f) * rowHeight;
            for (var t = 0; t < ticks.Length; t++)
            {
                var x = X(ticks[t]);
                page.Line(x, plotTop, x, plotBottom, Grid, 0.5f);
                var w = TextLayout.Width(tickLabels[t], Regular, Small);
                page.Text(tickLabels[t], Math.Clamp(x - w / 2, flow.Left, flow.Right - w), plotBottom + 2 + Regular.AscentAt(Small), w + 1, Regular, Small, Ink2,
                    TextAlign.Center);
            }
            if (lo < 0) page.Line(X(0), plotTop, X(0), plotBottom, Muted, 0.75f);
            var lineHeight = PdfFlow.LineHeight(Regular, Small);
            var every = Math.Max(1, (int)Math.Ceiling(lineHeight / rowHeight));
            for (var i = 0; i < n; i += every)
                page.Text(cats[i], plotRight + 4, Cy(i) + Small * 0.35f, labelWidth - 6, Regular, Small, Ink2);
            var k = series.Count;
            var group = Math.Min(rowHeight * 0.72f, k * 16f);
            var bar = group / k;
            for (var i = 0; i < n; i++)
            {
                for (var s = 0; s < k; s++)
                {
                    if (series[s].Values[i] is not { } v) continue;
                    var color = series[s].Others?[i] == true ? Muted : series[s].Own?[i] ?? series[s].Color;
                    var y = Cy(i) - group / 2 + s * bar;
                    var (x0, x1) = (X(0), X(v));
                    page.FillRect(Math.Min(x0, x1), y + bar * 0.06f, Math.Abs(x1 - x0), bar * 0.88f, color);
                    if (single)
                    {
                        var label = Compact(v, m.Format);
                        var w = TextLayout.Width(label, Regular, Small);
                        var at = v >= 0 ? Math.Min(x0, x1) - w - 3 : Math.Max(x0, x1) + 3;
                        page.Text(label, at, Cy(i) + Small * 0.35f, w + 1, Regular, Small, Ink2, TextAlign.Left);
                    }
                }
            }
        }
        else
        {
            // categories along the bottom, the first at the right; the value axis on the right
            var axisWidth = tickLabels.Max(l => TextLayout.Width(l, Regular, Small)) + 6;
            var plotRight = flow.Right - axisWidth;
            var plotLeft = flow.Left;
            var plotTop = top + (single ? labelHeight : 4);
            var plotBottom = bottom - labelHeight;
            float Y(double v) => plotBottom - (float)((v - lo) / (hi - lo)) * (plotBottom - plotTop);
            var slot = (plotRight - plotLeft) / n;
            float Cx(int i) => plotRight - (i + 0.5f) * slot;
            for (var t = 0; t < ticks.Length; t++)
            {
                var y = Y(ticks[t]);
                page.Line(plotLeft, y, plotRight, y, Grid, 0.5f);
                page.Text(tickLabels[t], plotRight + 4, y + Small * 0.35f, axisWidth - 4, Regular, Small, Ink2, TextAlign.Left);
            }
            if (lo < 0) page.Line(plotLeft, Y(0), plotRight, Y(0), Muted, 0.75f);
            AxisLabels(page, cats, Cx, slot, plotBottom + 2, flow.Left, flow.Right);
            if (line)
            {
                foreach (var s in series)
                {
                    var points = new List<(float X, float Y)>();
                    void Flush()
                    {
                        if (points.Count >= 2)
                        {
                            if (type == "area") page.FillPolygon([.. points, (points[^1].X, Y(0)), (points[0].X, Y(0))], s.Color, 0.12f);
                            page.Polyline(points, s.Color, 1.6f);
                        }
                        if (n <= 40 || points.Count == 1)
                            foreach (var (x, y) in points)
                            {
                                page.FillCircle(x, y, 2.6f, PdfColor.White);
                                page.FillCircle(x, y, 1.8f, s.Color);
                            }
                        points.Clear();
                    }
                    for (var i = 0; i < n; i++)
                    {
                        if (s.Values[i] is { } v) points.Add((Cx(i), Y(v)));
                        else Flush();
                    }
                    Flush();
                }
                // a single line says its last value
                var last = series.Count == 1 ? Array.FindLastIndex(series[0].Values, v => v is not null) : -1;
                if (last >= 0)
                {
                    var label = Compact(series[0].Values[last]!.Value, m.Format);
                    var w = TextLayout.Width(label, Bold, Small);
                    page.Text(label, Math.Clamp(Cx(last) - w / 2, plotLeft, plotRight - w), Y(series[0].Values[last]!.Value) - 6, w + 1, Bold, Small, Ink,
                        TextAlign.Center);
                }
            }
            else
            {
                var k = stacked ? 1 : series.Count;
                var group = Math.Min(slot * 0.72f, k * 24f);
                var bar = group / k;
                for (var i = 0; i < n; i++)
                {
                    double up = 0, down = 0;
                    for (var s = 0; s < series.Count; s++)
                    {
                        if (series[s].Values[i] is not { } v) continue;
                        var color = series[s].Others?[i] == true ? Muted : series[s].Own?[i] ?? series[s].Color;
                        if (stacked)
                        {
                            var from = v >= 0 ? up : down;
                            if (v >= 0) up += v; else down += v;
                            var (y0, y1) = (Y(from), Y(from + v));
                            var x = Cx(i) - group / 2;
                            page.FillRect(x, Math.Min(y0, y1), group, Math.Abs(y1 - y0), color);
                            page.StrokeRect(x, Math.Min(y0, y1), group, Math.Abs(y1 - y0), PdfColor.White, 0.6f);
                        }
                        else
                        {
                            // the first series at the right of its group
                            var x = Cx(i) + group / 2 - (s + 1) * bar;
                            var (y0, y1) = (Y(0), Y(v));
                            page.FillRect(x + bar * 0.06f, Math.Min(y0, y1), bar * 0.88f, Math.Abs(y1 - y0), color);
                            if (single)
                            {
                                var label = Compact(v, m.Format);
                                var baseline = v >= 0 ? y1 - 3 : y1 + Regular.AscentAt(Small) + 2;
                                page.Text(label, Cx(i) - slot / 2, baseline, slot, Regular, Small, Ink2, TextAlign.Center);
                            }
                        }
                    }
                }
            }
        }
        flow.Space(legendHeight + height);
        return true;
    }

    // ---- part to whole

    /// <summary>Groups beyond the eighth folded into «سایر», largest first (the web's foldTop).</summary>
    private static List<(string Name, double Value, JsonNode? Raw)> FoldTop(List<(string Name, double Value, JsonNode? Raw)> items)
    {
        if (items.Count <= MaxSlots) return items;
        var sorted = items.OrderByDescending(x => x.Value).ToList();
        return [.. sorted.Take(MaxSlots - 1), (Other, sorted.Skip(MaxSlots - 1).Sum(x => x.Value), null)];
    }

    private static bool Pie(PdfFlow flow, QueryResult r, bool donut, ChartColors colors)
    {
        var d = r.Dimensions.FirstOrDefault();
        var m = ChartMeasures(r).FirstOrDefault();
        if (d is null || m is null) return false;
        var items = FoldTop(r.Rows.Select(x => (Name: Label(x, d), Value: Math.Max(0, Num(x[m.Key]) ?? 0), Raw: x[d.Key])).ToList());
        // each part in its value's colour, «سایر» grey
        var fills = items.Select((x, i) => x.Name == Other ? Muted : Or(colors.Value(x.Raw), Palette[i % Palette.Length])).ToList();
        var total = items.Sum(x => x.Value);
        if (total <= 0) return false;
        const float row = 15;
        var height = Math.Max(ChartHeight - 40, items.Count * row + 16);
        flow.Need(height);
        var page = flow.Page;
        var top = flow.Y;
        var radius = Math.Min(height / 2 - 6, flow.Width * 0.18f);
        var (cx, cy) = (flow.Left + radius + 20, top + height / 2);
        float start = 0;
        for (var i = 0; i < items.Count; i++)
        {
            var sweep = (float)(items[i].Value / total * 360);
            page.Sector(cx, cy, radius, donut ? radius * 0.62f : 0, start, sweep, fills[i], PdfColor.White, 1.2f);
            start += sweep;
        }
        // the legend at the right: colour, name, value and share
        var legendLeft = cx + radius + 30;
        var y = cy - items.Count * row / 2;
        for (var i = 0; i < items.Count; i++)
        {
            page.FillRect(flow.Right - 8, y + (row - 8) / 2, 8, 8, fills[i]);
            var text = $"{items[i].Name}: {Compact(items[i].Value, m.Format)} ({Share(items[i].Value, total)})";
            page.Text(text, legendLeft, y + 2 + Regular.AscentAt(8.5f), flow.Right - 13 - legendLeft, Regular, 8.5f, Ink);
            y += row;
        }
        flow.Space(height);
        return true;
    }

    /// <summary>Stages top to bottom in their order (the result's stages, else as listed), each as wide as its value, with its
    /// share of the first stage (the web's funnel): in the ordinal blues, or the colour the visual gives its value, the text
    /// inside it white or ink as reads on it.</summary>
    private static bool Funnel(PdfFlow flow, QueryResult r, ChartColors colors)
    {
        var d = r.Dimensions.FirstOrDefault();
        var m = ChartMeasures(r).FirstOrDefault();
        var rows = r.Rows.Where(x => x["isOther"] is null).ToList();
        if (d is null || m is null || r.Truncated || rows.Count is < 2 or > ChartAdvisor.MaxFunnelStages) return false;
        var rank = new Dictionary<string, int>();
        foreach (var (stage, i) in (r.Stages ?? []).Select((s, i) => (s, i))) rank.TryAdd(stage, i);
        rows = rows.Select((x, i) => (x, i)).OrderBy(t => rank.GetValueOrDefault(t.x[d.Key]?.ToString() ?? "", int.MaxValue)).ThenBy(t => t.i).Select(t => t.x).ToList();
        var items = rows.Select(x => (Name: Label(x, d), Value: Math.Max(0, Num(x[m.Key]) ?? 0))).ToList();
        var max = Math.Max(1, items.Max(x => x.Value));
        const float bar = 22, gap = 2;
        var height = items.Count * (bar + gap);
        flow.Need(height);
        var page = flow.Page;
        var y = flow.Y;
        var full = flow.Width * 0.84f;
        for (var i = 0; i < items.Count; i++)
        {
            var w = Math.Max(0.1f, (float)(items[i].Value / max)) * full;
            var x = flow.Left + (flow.Width - w) / 2;
            var own = colors.Value(rows[i][d.Key]);
            page.FillRect(x, y, w, bar, Or(own, Stages[i % Stages.Length]));
            var text = $"{items[i].Name}  {Compact(items[i].Value, m.Format)}" + (i > 0 ? $"  ({(items[0].Value > 0 ? Fmt.Percent(items[i].Value / items[0].Value) : "—")})" : "");
            var line = TextLayout.Line(text, Regular, 8.5f);
            var baseline = y + bar / 2 + 8.5f * 0.35f;
            var ink = own is null ? i < 7 ? PdfColor.White : Ink : PdfColor.Hex(ChartPalette.TextOn(own));
            if (line.Width <= w - 8) page.Text(line, x + (w - line.Width) / 2, baseline, ink);
            else page.Text(text, flow.Left, baseline, x - 4 - flow.Left, Regular, 8.5f, Ink);
            y += bar + gap;
        }
        flow.Space(height);
        return true;
    }
}
