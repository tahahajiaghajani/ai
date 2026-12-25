using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>One sheet of an exported workbook; <paramref name="Chart"/> is how the report is drawn (a pivot keeps its layout),
/// <paramref name="Colors"/> the colours its visual gives its series and categories (a PDF draws them; Excel has no chart).</summary>
public sealed record ExportSheet(string Title, QueryResult Result, string? Description, string? Narrative, string? Chart = null, ChartColors? Colors = null);

/// <summary>
/// Excel export (ClosedXML): one right-to-left sheet per report with a title, the period and Jalali generation
/// date, Persian column headers, numbers kept as numbers with formats (amounts, percentages, hours), the
/// previous-period columns when compared, a grand-total row and the narrative under the table. A pivot keeps its layout
/// (<see cref="PivotTotals"/>): the last grouping across — a column per value and measure, then «جمع» —, the others down,
/// an outer grouping's rows under its subtotal row (folded by Excel's outline), and the database's exact subtotals.
/// </summary>
public static class ExcelExport
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string Font = "Tahoma";

    public static byte[] Workbook(IReadOnlyList<ExportSheet> sheets, string? generatedBy = null)
    {
        using var wb = new XLWorkbook();
        wb.Style.Font.FontName = Font;
        wb.Style.Font.FontSize = 10;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets) Write(wb, sheet, SheetName(sheet.Title, names), generatedBy);
        if (sheets.Count == 0) wb.Worksheets.Add("گزارش").RightToLeft = true;
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public static string SheetName(string title, HashSet<string> used)
    {
        var clean = new string((title ?? "گزارش").Select(c => "[]:*?/\\".Contains(c) ? ' ' : c).ToArray()).Trim();
        if (clean.Length == 0) clean = "گزارش";
        if (clean.Length > 28) clean = clean[..28].Trim();
        var name = clean;
        for (var i = 2; !used.Add(name); i++) name = $"{clean[..Math.Min(clean.Length, 25)]} {PersianText.ToPersianDigits(i.ToString(System.Globalization.CultureInfo.InvariantCulture))}";
        return name;
    }

    private static string NumberFormat(string? format) => format switch
    {
        "integer" => "#,##0",
        "currency" => "#,##0",
        "percent" => "0.0%",
        "hours" or "days" or "seconds" or "mb" => "#,##0.0",
        _ => "#,##0.##",
    };

    private static void Set(IXLCell cell, JsonNode? v, ResultColumn c)
    {
        if (v is null) return;
        if (c.Role == "measure" && c.Type != "date" && ReportEngine.Num(v) is { } d)
        {
            cell.Value = (double)d;
            cell.Style.NumberFormat.Format = NumberFormat(c.Format);
            return;
        }
        if (c.Type == "date" && Periods.TryParseInstant(v.ToString(), out var utc, out _))
        {
            cell.Value = Jalali.Format(utc, withTime: false);
            return;
        }
        // text stays text (as TableExport keeps it): a national code, an account or a record number keeps its leading zeros
        cell.Value = v.ToString();
        cell.Style.NumberFormat.Format = "@";
    }

    private static void Head(IXLRange range) =>
        range.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#EEF2F7"))
            .Border.SetOutsideBorder(XLBorderStyleValues.Thin).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center).Alignment.SetWrapText();

    private static void Write(XLWorkbook wb, ExportSheet sheet, string name, string? generatedBy)
    {
        var ws = wb.Worksheets.Add(name);
        ws.RightToLeft = true;
        var r = sheet.Result;
        const int top = 4;
        var (row, cols, header) = sheet.Chart == "pivot" && r.Pivot is { Complete: true } pivot && r.Measures.Any() && r.Dimensions.Count() >= 2
            ? Pivot(ws, r, pivot, top)
            : Table(ws, r, top);

        ws.Cell(1, 1).Value = sheet.Title;
        ws.Range(1, 1, 1, Math.Max(cols, 4)).Merge().Style.Font.SetBold().Font.SetFontSize(14);
        var sub = new List<string> { r.DatasetLabel };
        if (sheet.Description is { Length: > 0 } desc) sub.Add(desc);
        else if (r.Period is not null) sub.Add(r.Period.Label);
        sub.Add("تهیه‌شده در " + Jalali.Format(DateTime.UtcNow, withTime: true, persianDigits: true) + (generatedBy is null ? "" : " برای " + generatedBy));
        ws.Cell(2, 1).Value = string.Join(" · ", sub.Where(s => !string.IsNullOrWhiteSpace(s)));
        ws.Range(2, 1, 2, Math.Max(cols, 4)).Merge().Style.Font.SetFontColor(XLColor.Gray);

        if (r.Truncated)
        {
            ws.Cell(row, 1).Value = $"فقط {PersianText.ToPersianDigits(r.Rows.Count.ToString())} ردیف اول آمده است" + (header > top ? "؛ جمع‌ها همهٔ داده‌ها را می‌شمارند." : ".");
            ws.Cell(row, 1).Style.Font.SetItalic();
            row++;
        }
        if (!string.IsNullOrWhiteSpace(sheet.Narrative))
        {
            row++;
            ws.Cell(row, 1).Value = "خلاصه";
            ws.Cell(row, 1).Style.Font.SetBold();
            row++;
            ws.Cell(row, 1).Value = sheet.Narrative;
            var range = ws.Range(row, 1, row, Math.Max(cols, 6)).Merge();
            range.Style.Alignment.SetWrapText().Alignment.SetVertical(XLAlignmentVerticalValues.Top);
            ws.Row(row).Height = Math.Min(400, 18 * (1 + sheet.Narrative!.Length / 90));
        }
        ws.SheetView.FreezeRows(header);
        for (var c = 1; c <= cols; c++)
        {
            ws.Column(c).AdjustToContents(header, Math.Min(row, header + 500));
            if (ws.Column(c).Width > 60) ws.Column(c).Width = 60;
            if (ws.Column(c).Width < 10) ws.Column(c).Width = 10;
        }
    }

    /// <summary>The rows as listed: the groupings, the measures (with the previous period's value and the change when compared)
    /// and the grand total. Returns the next free row, the columns used and the header row.</summary>
    private static (int Row, int Cols, int Header) Table(IXLWorksheet ws, QueryResult r, int headerRow)
    {
        var dims = r.Dimensions.ToList();
        var measures = r.Measures.ToList();
        var compare = r.ComparePeriod is not null;
        // header layout: dimension labels, measures, then previous value + change per measure when compared
        var headers = new List<(string Label, Func<JsonObject, JsonNode?> Value, ResultColumn Col)>();
        var list = measures.Count == 0;
        foreach (var d in dims)
        {
            // a list's number is a number (formatted as its field is) where its value is shown; any other value is its label, as text
            if (list && d.Type == "number")
                headers.Add((d.Label, row => ReportEngine.Num(row[d.Key]) is not null ? row[d.Key] : row[d.Key + "Label"] ?? row[d.Key],
                    new ResultColumn { Key = d.Key, Role = "measure", Type = "number", Format = d.Format ?? "decimal", Unit = d.Unit }));
            else headers.Add((d.Label, row => row[d.Key + "Label"] ?? row[d.Key], new ResultColumn { Key = d.Key, Role = "dimension", Type = "text" }));
        }
        foreach (var m in measures)
        {
            headers.Add((m.Label, row => row[m.Key], m));
            if (compare)
            {
                headers.Add(($"{m.Label} ({r.ComparePeriod!.Label})", row => row[m.Key + "Prev"], m));
                headers.Add(("درصد تغییر", row => row[m.Key + "Change"], new ResultColumn { Key = m.Key + "Change", Role = "measure", Type = "number", Format = "percent" }));
            }
        }
        if (headers.Count == 0) headers.Add(("", _ => null, new ResultColumn()));
        var cols = headers.Count;
        for (var c = 0; c < cols; c++)
        {
            ws.Cell(headerRow, c + 1).Value = headers[c].Label;
            Head(ws.Range(headerRow, c + 1, headerRow, c + 1));
        }
        var row = headerRow + 1;
        foreach (var data in r.Rows)
        {
            for (var c = 0; c < cols; c++) Set(ws.Cell(row, c + 1), headers[c].Value(data), headers[c].Col);
            row++;
        }
        if (r.Totals is not null && dims.Count > 0 && measures.Count > 0)
        {
            ws.Cell(row, 1).Value = "جمع کل";
            for (var c = dims.Count; c < cols; c++) Set(ws.Cell(row, c + 1), headers[c].Value(r.Totals), headers[c].Col);
            ws.Range(row, 1, row, cols).Style.Font.SetBold().Border.SetTopBorder(XLBorderStyleValues.Double);
            row++;
        }
        if (r.Rows.Count > 0) ws.Range(headerRow, 1, row - 1, cols).Style.Border.SetInsideBorder(XLBorderStyleValues.Hair).Border.SetOutsideBorder(XLBorderStyleValues.Thin);
        return (row, cols, headerRow);
    }

    /// <summary>A pivot: the groupings down (an outer one's values as subtotal rows, its inner ones under each, grouped in the
    /// outline), a column per value across and measure, «جمع» per measure, and «جمع کل» — every total the database's.</summary>
    private static (int Row, int Cols, int Header) Pivot(IXLWorksheet ws, QueryResult r, PivotTotals p, int top)
    {
        var dims = r.Dimensions.ToDictionary(c => c.Key);
        var down = p.Rows.Select(k => dims[k]).ToList();
        var across = dims[p.Column];
        var measures = r.Measures.ToList();
        var nm = measures.Count;
        static string Key(JsonObject row, string k) => row[k] is JsonNode n ? n.ToJsonString() : "\u0000";
        static string Label(JsonObject row, string k) => row[k + "Label"]?.ToString() ?? row[k]?.ToString() ?? ReportEngine.Empty;
        var cells = r.Rows.Where(x => x["isOther"] is null).ToList();
        // the values across as the rows list them; a time bucket's in time order
        var columns = cells.DistinctBy(x => Key(x, across.Key)).Select(x => (Key: Key(x, across.Key), Label: Label(x, across.Key), Value: x[across.Key])).ToList();
        if (across.Bucket is not null)
            columns.Sort((a, b) => ReportEngine.Num(a.Value) is { } x && ReportEngine.Num(b.Value) is { } y ? x.CompareTo(y) : string.CompareOrdinal(a.Key, b.Key));
        var byCell = new Dictionary<string, JsonObject>();
        foreach (var x in cells) byCell.TryAdd(string.Join("\u001f", down.Select(d => Key(x, d.Key))) + "\u001e" + Key(x, across.Key), x);
        var totals = new Dictionary<string, JsonObject>();
        foreach (var t in p.Totals)
            if (t["by"] is JsonArray by)
            {
                var keys = by.Select(k => k!.ToString()).ToList();
                totals.TryAdd(string.Join(",", keys) + "|" + string.Join("\u001f", keys.Select(k => Key(t, k))), t);
            }
        JsonObject? Total(string[] by, params string[] values) => totals.GetValueOrDefault(string.Join(",", by) + "|" + string.Join("\u001f", values));

        // headers: the groupings down over both rows; a value across over its measures; «جمع»
        var (h1, h2) = (top, top + 1);
        for (var i = 0; i < down.Count; i++)
        {
            ws.Cell(h1, i + 1).Value = down[i].Label;
            Head(ws.Range(h1, i + 1, h2, i + 1).Merge());
        }
        var first = down.Count + 1;
        var groups = columns.Select(c => c.Label).Append("جمع").ToList();
        for (var g = 0; g < groups.Count; g++)
        {
            var c0 = first + g * nm;
            ws.Cell(h1, c0).Value = groups[g];
            Head(ws.Range(h1, c0, h1, c0 + nm - 1).Merge());
            for (var j = 0; j < nm; j++)
            {
                ws.Cell(h2, c0 + j).Value = measures[j].Label;
                Head(ws.Range(h2, c0 + j, h2, c0 + j));
            }
        }
        var cols = first - 1 + groups.Count * nm;

        var row = h2 + 1;
        // a row's values: per value across (its cell or subtotal), then its total
        void Values(int at, Func<string, JsonObject?> cell, JsonObject? total)
        {
            for (var ci = 0; ci <= columns.Count; ci++)
            {
                var src = ci < columns.Count ? cell(columns[ci].Key) : total;
                if (src is null) continue;
                for (var j = 0; j < nm; j++) Set(ws.Cell(at, first + ci * nm + j), src[measures[j].Key], measures[j]);
            }
            ws.Range(at, first + columns.Count * nm, at, cols).Style.Font.SetBold();
        }
        var outer = down[0];
        var across1 = new[] { outer.Key, across.Key };
        foreach (var o in cells.DistinctBy(x => Key(x, outer.Key)))
        {
            var ok = Key(o, outer.Key);
            ws.Cell(row, 1).Value = Label(o, outer.Key);
            if (down.Count == 1)
            {
                Values(row, c => byCell.GetValueOrDefault(ok + "\u001e" + c), Total([outer.Key], ok));
                row++;
                continue;
            }
            var inner = down[1];
            Values(row, c => Total(across1, ok, c), Total([outer.Key], ok));
            ws.Range(row, 1, row, cols).Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#F7F9FC"));
            row++;
            var start = row;
            foreach (var x in cells.Where(x => Key(x, outer.Key) == ok).DistinctBy(x => Key(x, inner.Key)))
            {
                var ik = Key(x, inner.Key);
                ws.Cell(row, 2).Value = Label(x, inner.Key);
                Values(row, c => byCell.GetValueOrDefault(ok + "\u001f" + ik + "\u001e" + c), Total([outer.Key, inner.Key], ok, ik));
                row++;
            }
            if (row > start) ws.Rows(start, row - 1).Group();
        }
        ws.Outline.SummaryVLocation = XLOutlineSummaryVLocation.Top;
        ws.Cell(row, 1).Value = "جمع کل";
        Values(row, c => Total([across.Key], c), r.Totals);
        ws.Range(row, 1, row, cols).Style.Font.SetBold().Border.SetTopBorder(XLBorderStyleValues.Double);
        row++;
        ws.Range(h1, 1, row - 1, cols).Style.Border.SetInsideBorder(XLBorderStyleValues.Hair).Border.SetOutsideBorder(XLBorderStyleValues.Thin);
        return (row, cols, h2);
    }
}
