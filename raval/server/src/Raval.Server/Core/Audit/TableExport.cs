using System.Globalization;
using System.Text;
using ClosedXML.Excel;
using Raval.Core.Persian;

namespace Raval.Core.Audit;

/// <summary>
/// The files people take away for auditors and regulators — the users list, the audit log, the access reports — from
/// one writer: an Excel workbook (sheets right to left, a bold frozen header, text cells kept as text so codes keep
/// their leading zeros, numbers as numbers, times as Tehran Jalali text) or a CSV (UTF-8 with BOM, as Excel reads it),
/// named with the Jalali date. A workbook may end with «مشخصات»: what the file is, when and by whom it was made, and
/// with which filters — so a file handed on still says what it shows and as of when.
/// </summary>
public static class TableExport
{
    public const string XlsxType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public const string CsvType = "text/csv; charset=utf-8";

    /// <summary>A sheet of a workbook (or the one table of a CSV). Cells: text, numbers, bool (بله/خیر), DateTime (UTC).</summary>
    public sealed record Sheet(string Name, IReadOnlyList<string> Headers, IEnumerable<object?[]> Rows);

    public sealed record Result(byte[] Content, string Type, string Name);

    /// <summary>The Jalali date (Tehran) a file name carries: 14050914.</summary>
    public static string Stamp(DateTime utc) => Jalali.Format(utc).Replace("/", "");

    /// <summary>A cell as text (CSV, and the text cells of a workbook).</summary>
    public static string? Text(object? v) => v switch
    {
        null => null,
        string s => s,
        bool b => b ? "بله" : "خیر",
        DateTime d => Jalali.Format(d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : d.ToUniversalTime(), true),
        DateTimeOffset o => Jalali.Format(o.UtcDateTime, true),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };

    public static Result Csv(string stem, Sheet sheet, DateTime? at = null)
    {
        // CRLF line ends (RFC 4180) on every system, not the OS's NewLine: the file the Windows service writes is the one tests read
        var sb = new StringBuilder();
        static string Esc(string? s) => s is null ? "" : s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        sb.Append(string.Join(',', sheet.Headers.Select(Esc))).Append("\r\n");
        foreach (var row in sheet.Rows) sb.Append(string.Join(',', row.Select(v => Esc(Text(v))))).Append("\r\n");
        return new([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())], CsvType, $"{stem}-{Stamp(at ?? DateTime.UtcNow)}.csv");
    }

    /// <param name="about">rows of the closing «مشخصات» sheet (none: no such sheet)</param>
    public static Result Xlsx(string stem, IEnumerable<Sheet> sheets, IReadOnlyList<(string Key, object? Value)>? about = null, DateTime? at = null)
    {
        using var wb = new XLWorkbook();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var sheet in sheets) Write(wb, Unique(names, sheet.Name), sheet);
        if (about is { Count: > 0 })
            Write(wb, Unique(names, "مشخصات"), new Sheet("مشخصات", ["", ""], about.Select(a => new[] { (object?)a.Key, a.Value })), header: false);
        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return new(ms.ToArray(), XlsxType, $"{stem}-{Stamp(at ?? DateTime.UtcNow)}.xlsx");
    }

    /// <summary>One table as a workbook or a CSV, as the caller's <c>format</c> asks (anything but "csv" is a workbook).</summary>
    public static Result Write(string? format, string stem, Sheet sheet) => format == "csv" ? Csv(stem, sheet) : Xlsx(stem, [sheet]);

    /// <summary>Excel's sheet names: at most 31 characters, none of : \ / ? * [ ], unique in the workbook.</summary>
    private static string Unique(HashSet<string> names, string name)
    {
        var clean = new string([.. name.Select(c => c is ':' or '\\' or '/' or '?' or '*' or '[' or ']' ? ' ' : c)]).Trim();
        if (clean.Length == 0) clean = "برگه";
        if (clean.Length > 31) clean = clean[..31];
        var candidate = clean;
        for (var i = 2; !names.Add(candidate); i++)
        {
            var suffix = $" ({i})";
            candidate = (clean.Length + suffix.Length > 31 ? clean[..(31 - suffix.Length)] : clean) + suffix;
        }
        return candidate;
    }

    private static void Write(XLWorkbook wb, string name, Sheet sheet, bool header = true)
    {
        var ws = wb.Worksheets.Add(name);
        ws.RightToLeft = true;
        var r = 1;
        if (header)
        {
            for (var i = 0; i < sheet.Headers.Count; i++) ws.Cell(1, i + 1).Value = sheet.Headers[i];
            ws.Row(1).Style.Font.Bold = true;
            ws.SheetView.FreezeRows(1);
            r = 2;
        }
        foreach (var row in sheet.Rows)
        {
            for (var i = 0; i < row.Length; i++)
            {
                var cell = ws.Cell(r, i + 1);
                switch (row[i])
                {
                    case null:
                        break;
                    case int or long or short or decimal or double or float:
                        cell.Value = Convert.ToDouble(row[i], CultureInfo.InvariantCulture);
                        break;
                    default:
                        cell.Value = Text(row[i]) ?? "";
                        cell.Style.NumberFormat.Format = "@"; // codes stay text (leading zeros of national codes and employee numbers)
                        break;
                }
            }
            r++;
        }
        if (!header) ws.Column(1).Style.Font.Bold = true;
        ws.Columns().AdjustToContents(1, Math.Min(r, 200), 6, 80);
    }
}
