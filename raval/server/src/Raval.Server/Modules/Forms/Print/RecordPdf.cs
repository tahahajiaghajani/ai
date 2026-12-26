using System.Text.Json.Nodes;
using Raval.Core.Pdf;
using Raval.Core.Persian;
using Raval.Core.Storage;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms.Print;

/// <summary>What a record's print says of itself on every page: the form, the organisation (and its logo), the record's
/// number, date and status, who printed it and when, and the address its verification QR opens (none: a template's preview).</summary>
public sealed record PrintHead(string FormTitle, PdfBrand Brand, string? Number, string Status, DateTime Date, string PrintedBy, DateTime PrintedAt,
    string? VerifyUrl);

/// <summary>
/// A record as a PDF, made on the server (Core/Pdf: no browser, no Office) by a print template (<see cref="PrintLayout"/>):
/// every page headed with the form's title, the organisation and its logo, the record's number, Jalali date and status and
/// the verification QR (a link to <c>/verify/{token}</c> as well), and footed with «صفحهٔ ۱ از ۲», who printed it and when, and
/// the verification address in writing. Blocks follow in the template's order: headings and paragraphs with their
/// placeholders filled, fields as a two-column table (label, value; sections and tabs as headings, a grid as its own table
/// with its totals, an image or signature drawn, a long text as paragraphs that run across pages), blocks repeated over a
/// grid's rows, rules and signature boxes. What it shows comes from <see cref="IPrintValues"/> only: a field the reader may
/// not see is not in the file, a masked value stays masked.
/// </summary>
public static class RecordPdf
{
    public const string ContentType = "application/pdf";

    private static readonly PdfColor Ink = PdfColor.Hex("#1f2937"), Ink2 = PdfColor.Hex("#6b7280"), Accent = PdfColor.Hex("#1757ac"),
        Rule = PdfColor.Hex("#d5dbe3"), LabelFill = PdfColor.Hex("#f3f5f8"), Muted = PdfColor.Hex("#b8c0cc");
    private const float Margin = 36;
    /// <summary>The verification QR's side (and the height of the page head).</summary>
    private const float QrSize = 64;
    /// <summary>A value longer than this many lines — or than a row holds on a page of the print (<see cref="PdfTable.RowLines"/>:
    /// fewer on a landscape page) — leaves the table for paragraphs under its label, whole.</summary>
    private const int TableLines = 40;
    private const float ValueSize = 9.5f;

    private static PdfFont Regular => PdfFont.Regular;
    private static PdfFont Bold => PdfFont.Bold;

    private static readonly PdfTableStyle Pairs = new() { FontSize = ValueSize, Zebra = null, MaxLines = TableLines + 5 };
    private static readonly PdfTableStyle Grid = new() { FontSize = 8.5f, MaxLines = 20 };

    public static string FileName(string formTitle, string? number) =>
        BlobStore.SafeName($"{formTitle}{(string.IsNullOrWhiteSpace(number) ? "" : " " + number)} {Jalali.Format(DateTime.UtcNow).Replace('/', '-')}.pdf");

    public static byte[] Document(PrintLayout layout, PrintHead head, IPrintValues values)
    {
        var doc = new PdfDocument
        {
            Title = string.IsNullOrWhiteSpace(head.Number) ? head.FormTitle : $"{head.FormTitle} {head.Number}",
            Author = head.Brand.Name, Subject = head.FormTitle, CreatedUtc = head.PrintedAt,
        };
        var flow = new PdfFlow(doc, Margin, f => Head(f, head), bottomMargin: 54, landscape: layout.Landscape);
        foreach (var block in layout.Blocks) Block(flow, block, values);
        flow.Footers((page, n, count) => Foot(page, n, count, head));
        return doc.ToArray();
    }

    // ------------------------------------------------------------------------------------------------ page head and foot

    private static void Head(PdfFlow f, PrintHead h)
    {
        var page = f.Page;
        var top = f.Y;
        // the QR at the left edge, the record's number, date and status beside it
        if (h.VerifyUrl is { } url)
        {
            PdfQr.Draw(page, url, f.Left, top, QrSize);
            page.Link(f.Left, top, QrSize, QrSize, url);
        }
        else
        {
            page.StrokeRect(f.Left, top, QrSize, QrSize, Muted, 0.75f);
            page.Text("QR", f.Left, top + QrSize / 2 + 4, QrSize, Bold, 10, Muted, TextAlign.Center);
        }
        const float metaWidth = 150;
        var metaX = f.Left + QrSize + 10;
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(h.Number)) lines.Add("شماره: " + h.Number);
        lines.Add("تاریخ: " + Jalali.Format(h.Date, persianDigits: true));
        lines.Add("وضعیت: " + h.Status);
        var y = top + 14;
        foreach (var line in lines)
        {
            page.Text(line, metaX, y, metaWidth, Regular, 9, Ink, TextAlign.Right);
            y += 17;
        }
        // the logo, the form's title and the organisation at the right
        var right = f.Right;
        if (h.Brand.Logo is { } logo)
        {
            var scale = Math.Min(52f / logo.Height, 110f / logo.Width);
            var (w, lh) = (logo.Width * scale, logo.Height * scale);
            page.Image(logo, right - w, top + (QrSize - lh) / 2, w, lh);
            right -= w + 10;
        }
        var titleX = metaX + metaWidth + 12;
        var titleWidth = Math.Max(40, right - titleX);
        page.Text(h.FormTitle, titleX, top + 24, titleWidth, Bold, 14, Ink);
        page.Text(h.Brand.Name, titleX, top + 44, titleWidth, Regular, 9.5f, Ink2);
        page.Line(f.Left, top + QrSize + 6, f.Right, top + QrSize + 6, Accent, 1);
        f.Y = top + QrSize + 18;
    }

    private static void Foot(PdfPage page, int n, int count, PrintHead h)
    {
        var y = page.Height - 32;
        var width = page.Width - 2 * Margin;
        page.Line(Margin, y - 11, page.Width - Margin, y - 11, Rule, 0.5f);
        page.Text($"صفحهٔ {PrintText.Fa(n)} از {PrintText.Fa(count)}", Margin, y, width, Regular, 8, Ink2, TextAlign.Center);
        page.Text($"چاپ: {h.PrintedBy} · {Jalali.Format(h.PrintedAt, withTime: true, persianDigits: true)}", page.Width / 2 + 45, y,
            page.Width / 2 - 45 - Margin, Regular, 8, Ink2);
        if (h.VerifyUrl is not { } url) return;
        // the address the QR opens, for whoever cannot scan it
        var line = page.Text("صحت‌سنجی این سند: " + url, Margin, y + 13, width, Regular, 7, Ink2, TextAlign.Center);
        page.Link(Margin + (width - line.Width) / 2, y + 5, line.Width, 11, url);
    }

    // ------------------------------------------------------------------------------------------------ blocks

    private static void Block(PdfFlow flow, PrintBlock block, IPrintValues values)
    {
        switch (block.Type)
        {
            case "heading":
            {
                var text = Fill(block.Text, values).Trim();
                if (text.Length == 0) return;
                if (!flow.AtTop) flow.Space(6);
                flow.Paragraph(text, Bold, 14, Ink, TextAlign.Center);
                flow.Space(8);
                return;
            }
            case "text":
            {
                var text = Fill(block.Text, values).Trim('\n', ' ');
                if (text.Length == 0) return;
                flow.Paragraph(text, Regular, 10.5f, Ink);
                flow.Space(8);
                return;
            }
            case "fields":
                Fields(flow, block, values);
                return;
            case "repeat":
                Repeat(flow, block, values);
                return;
            case "divider":
                flow.Need(12);
                flow.Page.Line(flow.Left, flow.Y + 5, flow.Right, flow.Y + 5, Rule, 0.75f);
                flow.Space(12);
                return;
            case "signatures":
                Signatures(flow, block.Labels);
                return;
        }
    }

    /// <summary>A text with its placeholders filled: the record's and the print's values, a field's value when the reader sees the
    /// field ("" otherwise), and within a repeated block the row's cells and its number.</summary>
    private static string Fill(string? text, IPrintValues values, FieldDef? grid = null, JsonObject? row = null, int index = 0) =>
        PrintLayout.Fill(text, key =>
        {
            if (grid is not null && row is not null)
            {
                if (key == PrintLayout.Index) return PrintText.Fa(index);
                if (grid.Components?.FirstOrDefault(c => c.Key == key) is { } column) return values.Cell(column, row);
            }
            if (key.StartsWith("$", StringComparison.Ordinal)) return values.Builtin(key);
            return values.Schema.ByKey.TryGetValue(key, out var e) && values.Visible(e) ? values.Text(e.Field) : "";
        });

    /// <summary>A section's heading: kept with the start of what it heads.</summary>
    private static void Heading(PdfFlow flow, string title, float size = 11.5f)
    {
        var lh = PdfFlow.LineHeight(Bold, size);
        flow.Need(lh + 40);
        if (!flow.AtTop) flow.Space(4);
        flow.Page.FillRect(flow.Right - 3, flow.Y + 3, 3, lh - 6, Accent);
        flow.Page.Text(title, flow.Left, flow.Y + Bold.AscentAt(size) * 1.025f, flow.Width - 9, Bold, size, Ink);
        flow.Space(lh + 3);
    }

    private static void Fields(PdfFlow flow, PrintBlock block, IPrintValues values)
    {
        if (!string.IsNullOrWhiteSpace(block.Title)) Heading(flow, block.Title.Trim());
        if (block.Fields.Count > 0)
        {
            // the fields the template names, in its order
            var chosen = block.Fields.Select(k => values.Schema.ByKey.GetValueOrDefault(k)).OfType<FieldEntry>().Where(values.Visible).ToList();
            FieldRows(flow, chosen, values);
            flow.Space(8);
            return;
        }
        // every field the reader sees, in the form's order; sections and tabs head their fields
        foreach (var (heading, entries) in Groups(values.Schema))
        {
            var visible = entries.Where(values.Visible).ToList();
            if (visible.Count == 0) continue;
            if (!string.IsNullOrWhiteSpace(heading)) Heading(flow, heading.Trim(), 10.5f);
            FieldRows(flow, visible, values);
            flow.Space(8);
        }
    }

    /// <summary>The form's fields in its order, in groups: those under a section or a tab with its label, the others without one.</summary>
    private static List<(string? Heading, List<FieldEntry> Entries)> Groups(ParsedSchema schema)
    {
        var groups = new List<(string? Heading, List<FieldEntry> Entries)> { (null, []) };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Walk(JsonArray? list, int depth)
        {
            if (list is null || depth > 12) return;
            foreach (var c in list.OfType<JsonObject>())
            {
                switch (J.Str(c, "type"))
                {
                    case "section":
                        groups.Add((J.Str(c, "label"), []));
                        Walk(c["components"] as JsonArray, depth + 1);
                        groups.Add((null, []));
                        break;
                    case "columns":
                        foreach (var column in (c["columns"] as JsonArray ?? []).OfType<JsonObject>()) Walk(column["components"] as JsonArray, depth + 1);
                        break;
                    case "tabs":
                        foreach (var tab in (c["tabs"] as JsonArray ?? []).OfType<JsonObject>())
                        {
                            groups.Add((J.Str(tab, "label"), []));
                            Walk(tab["components"] as JsonArray, depth + 1);
                        }
                        groups.Add((null, []));
                        break;
                    default:
                        if (J.Str(c, "key") is { } key && seen.Add(key) && schema.ByKey.TryGetValue(key, out var entry)) groups[^1].Entries.Add(entry);
                        break;
                }
            }
        }
        Walk(schema.Raw["components"] as JsonArray, 0);
        return groups;
    }

    /// <summary>Fields as label–value rows; a grid as its own table, a long text as paragraphs under its label (a row is never
    /// taller than a page: the table cuts a label a page cannot hold).</summary>
    private static void FieldRows(PdfFlow flow, IReadOnlyList<FieldEntry> entries, IPrintValues values)
    {
        var columns = new[] { new PdfColumn("", 32), new PdfColumn("", 68) };
        var valueWidth = flow.Width * 68 / 100 - 2 * Pairs.Padding;
        var rowLines = Math.Min(TableLines, PdfTable.RowLines(flow, Pairs));
        var pending = new List<IReadOnlyList<PdfCell>>();
        void Flush()
        {
            if (pending.Count == 0) return;
            PdfTable.Draw(flow, columns, pending, Pairs, heading: false);
            pending.Clear();
        }
        foreach (var entry in entries)
        {
            var f = entry.Field;
            var label = new PdfCell(f.Label, LabelFill, Bold: true);
            if (f.Type == "grid")
            {
                Flush();
                flow.Space(4);
                Caption(flow, f.Label);
                GridTable(flow, f, (f.Components ?? []).Where(c => c.Type != "hidden").ToList(), values.Rows(f), values);
                flow.Space(4);
                continue;
            }
            if (f.Type is "image" or "signature" && values.Image(f) is { } image)
            {
                pending.Add([label, new PdfCell(null, Image: image, ImageHeight: f.Type == "signature" ? 60 : 110)]);
                continue;
            }
            var text = values.Text(f);
            var direction = PrintText.LeftToRight.Contains(f.Type) ? TextDirection.Ltr : TextDirection.Auto;
            if (TextLayout.Lines(text, Regular, ValueSize, valueWidth, direction).Count > rowLines)
            {
                Flush();
                Caption(flow, f.Label);
                flow.Paragraph(text, Regular, ValueSize, Ink, direction: direction == TextDirection.Ltr ? TextDirection.Ltr : TextDirection.Rtl);
                flow.Space(6);
                continue;
            }
            pending.Add([label, new PdfCell(text, Direction: direction)]);
        }
        Flush();
    }

    private static void Caption(PdfFlow flow, string text)
    {
        var lh = PdfFlow.LineHeight(Bold, 9.5f);
        flow.Need(lh + 30);
        flow.Page.Text(text, flow.Left, flow.Y + Bold.AscentAt(9.5f) * 1.025f, flow.Width, Bold, 9.5f, Ink2);
        flow.Space(lh + 2);
    }

    /// <summary>A grid's rows as a table: their number, the columns, and the totals the grid asks for (none of a column a reader
    /// sees masked).</summary>
    private static void GridTable(PdfFlow flow, FieldDef grid, IReadOnlyList<FieldDef> columns, IReadOnlyList<JsonObject> rows, IPrintValues values)
    {
        if (rows.Count == 0)
        {
            flow.Paragraph("ردیفی ثبت نشده است.", Regular, 9, Ink2);
            return;
        }
        var table = new List<PdfColumn> { new("ردیف", 0.5f, TextAlign.Center) };
        table.AddRange(columns.Select(c => new PdfColumn(c.Label, 1, TextAlign.Right, PrintText.LeftToRight.Contains(c.Type) ? TextDirection.Ltr : TextDirection.Auto)));
        var cells = rows.Select((row, i) => (IReadOnlyList<PdfCell>)[new PdfCell(PrintText.Fa(i + 1)), .. columns.Select(c => new PdfCell(values.Cell(c, row)))]).ToList();
        IReadOnlyList<PdfCell>? footer = null;
        var totals = grid.Totals ?? [];
        if (columns.Any(c => totals.Contains(c.Key)))
        {
            var sums = new List<PdfCell> { new("جمع", Bold: true) };
            foreach (var c in columns)
            {
                if (!totals.Contains(c.Key) || rows.Any(r => RecordSecurity.LooksMasked(r[c.Key]))) { sums.Add(new PdfCell("")); continue; }
                var sum = rows.Sum(r => J.Num(r[c.Key]) ?? 0);
                sums.Add(new PdfCell(PrintText.Value(c, JsonValue.Create(sum), false), Bold: true));
            }
            footer = sums;
        }
        PdfTable.Draw(flow, table, cells, Grid, heading: true, footer);
    }

    private static void Repeat(PdfFlow flow, PrintBlock block, IPrintValues values)
    {
        if (block.Field is null || !values.Schema.ByKey.TryGetValue(block.Field, out var entry) || entry.Field.Type != "grid" || !values.Visible(entry)) return;
        var grid = entry.Field;
        var rows = values.Rows(grid);
        if (!string.IsNullOrWhiteSpace(block.Title)) Heading(flow, block.Title.Trim());
        if (!string.IsNullOrWhiteSpace(block.Text))
        {
            // a paragraph per row
            for (var i = 0; i < rows.Count; i++)
            {
                var text = Fill(block.Text, values, grid, rows[i], i + 1).Trim('\n', ' ');
                if (text.Length == 0) continue;
                flow.Paragraph(text, Regular, 10.5f, Ink);
                flow.Space(4);
            }
            flow.Space(6);
            return;
        }
        var all = grid.Components ?? [];
        var columns = (block.Columns.Count > 0 ? block.Columns.Select(k => all.FirstOrDefault(c => c.Key == k)).OfType<FieldDef>() : all)
            .Where(c => c.Type != "hidden").ToList();
        GridTable(flow, grid, columns, rows, values);
        flow.Space(8);
    }

    /// <summary>Boxes side by side for signatures and seals, each titled.</summary>
    private static void Signatures(PdfFlow flow, IReadOnlyList<string> labels)
    {
        if (labels.Count == 0) return;
        const float height = 72, gap = 14;
        flow.Need(height + 10);
        flow.Space(6);
        var width = (flow.Width - gap * (labels.Count - 1)) / labels.Count;
        var x = flow.Right;
        foreach (var label in labels)
        {
            x -= width;
            flow.Page.StrokeRect(x, flow.Y, width, height, Muted, 0.75f);
            flow.Page.Text(label, x + 6, flow.Y + 8 + Bold.AscentAt(9), width - 12, Bold, 9, Ink2, TextAlign.Center);
            x -= gap;
        }
        flow.Space(height + 8);
    }
}
