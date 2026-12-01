using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>One sheet of an exported workbook.</summary>
public sealed record ExportSheet(string Title, QueryResult Result, string? Description, string? Narrative);

/// <summary>
/// Excel export (ClosedXML): one right-to-left sheet per report with a title, the period and Jalali generation
/// date, Persian column headers, numbers kept as numbers with formats (amounts, percentages, hours), the
/// previous-period columns when compared, a grand-total row and the narrative under the table.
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
        cell.Value = v.ToString();
    }

    private static void Write(XLWorkbook wb, ExportSheet sheet, string name, string? generatedBy)
    {
        var ws = wb.Worksheets.Add(name);
        ws.RightToLeft = true;
        var r = sheet.Result;
        var dims = r.Dimensions.ToList();
        var measures = r.Measures.ToList();
        var compare = r.ComparePeriod is not null;
        // header layout: dimension labels, measures, then previous value + change per measure when compared
        var headers = new List<(string Label, Func<JsonObject, JsonNode?> Value, ResultColumn Col)>();
        foreach (var d in dims) headers.Add((d.Label, row => row[d.Key + "Label"] ?? row[d.Key], new ResultColumn { Key = d.Key, Role = "dimension", Type = "text" }));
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

        ws.Cell(1, 1).Value = sheet.Title;
        ws.Range(1, 1, 1, Math.Max(cols, 4)).Merge().Style.Font.SetBold().Font.SetFontSize(14);
        var sub = new List<string> { r.DatasetLabel };
        if (sheet.Description is { Length: > 0 } desc) sub.Add(desc);
        else if (r.Period is not null) sub.Add(r.Period.Label);
        sub.Add("تهیه‌شده در " + Jalali.Format(DateTime.UtcNow, withTime: true, persianDigits: true) + (generatedBy is null ? "" : " برای " + generatedBy));
        ws.Cell(2, 1).Value = string.Join(" · ", sub.Where(s => !string.IsNullOrWhiteSpace(s)));
        ws.Range(2, 1, 2, Math.Max(cols, 4)).Merge().Style.Font.SetFontColor(XLColor.Gray);

        const int headerRow = 4;
        for (var c = 0; c < cols; c++)
        {
            var cell = ws.Cell(headerRow, c + 1);
            cell.Value = headers[c].Label;
            cell.Style.Font.SetBold().Fill.SetBackgroundColor(XLColor.FromHtml("#EEF2F7"))
                .Border.SetOutsideBorder(XLBorderStyleValues.Thin).Alignment.SetHorizontal(XLAlignmentHorizontalValues.Center).Alignment.SetWrapText();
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
        if (r.Truncated)
        {
            ws.Cell(row, 1).Value = $"فقط {PersianText.ToPersianDigits(r.Rows.Count.ToString())} ردیف اول آمده است.";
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
        ws.SheetView.FreezeRows(headerRow);
        for (var c = 1; c <= cols; c++)
        {
            ws.Column(c).AdjustToContents(headerRow, Math.Min(row, headerRow + 500));
            if (ws.Column(c).Width > 60) ws.Column(c).Width = 60;
            if (ws.Column(c).Width < 10) ws.Column(c).Width = 10;
        }
    }
}
