using System.Globalization;
using System.IO.Compression;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Raval.Tests.Documents;

/// <summary>A line of a test PDF: glyphs drawn left to right from (X, Y) — Persian lines are given in visual order,
/// the way Word and most PDF producers write them. <paramref name="Chromium"/>: as Chromium (Skia) prints, a
/// zero-width non-joiner is a space glyph without advance at the x of the next letter, and a combining mark a glyph
/// without width a little inside the next letter.</summary>
public sealed record PdfLine(double X, double Y, string Visual, double Size = 12, bool Chromium = false);

/// <summary>Builds test files in memory: PDF (hand-written, a TrueType font with a ToUnicode map so any Unicode text
/// can be drawn without a font file), DOCX, XLSX, PPTX and ZIP.</summary>
public static class TestFiles
{
    /// <summary>Visual (left-to-right) order of a right-to-left line: words reversed, letters of RTL words reversed with
    /// brackets mirrored, digit runs kept.</summary>
    public static string Visual(string logical)
    {
        static bool Ltr(char ch) => char.IsDigit(ch) || ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z';
        static char Mirror(char ch) => ch switch { '(' => ')', ')' => '(', '«' => '»', '»' => '«', '[' => ']', ']' => '[', _ => ch };
        var words = logical.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var visual = new List<string>();
        foreach (var w in words)
        {
            if (!w.Any(c => c >= '؀' && c <= 'ۿ' && !char.IsDigit(c))) { visual.Add(w); continue; }
            var runs = new List<(bool Ltr, string Text)>();
            foreach (var ch in w)
            {
                var l = Ltr(ch);
                if (runs.Count == 0 || runs[^1].Ltr != l) runs.Add((l, ""));
                runs[^1] = (l, runs[^1].Text + ch);
            }
            var sb = new StringBuilder();
            for (var i = runs.Count - 1; i >= 0; i--)
                sb.Append(runs[i].Ltr ? runs[i].Text : new string(runs[i].Text.Reverse().Select(Mirror).ToArray()));
            visual.Add(sb.ToString());
        }
        visual.Reverse();
        return string.Join(' ', visual);
    }

    public static byte[] Pdf(params List<PdfLine>[] pages) => Write(null, pages);

    /// <summary><see cref="Pdf"/> with an /Info dictionary naming <paramref name="producer"/> as the program that made it.</summary>
    public static byte[] PdfBy(string producer, params List<PdfLine>[] pages) => Write(producer, pages);

    private static byte[] Write(string? producer, List<PdfLine>[] pages)
    {
        var chars = pages.SelectMany(p => p).SelectMany(l => l.Visual).Where(c => c != ' ').Distinct().ToList();
        if (chars.Count > 220) throw new ArgumentException("too many distinct characters for a one-byte test font");
        var code = new Dictionary<char, int> { [' '] = 0x20 };
        for (var i = 0; i < chars.Count; i++) code[chars[i]] = 0x21 + i;
        var chromium = pages.Any(p => p.Any(l => l.Chromium));
        static bool Mark(char ch) => char.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark;
        int Width(int c) => c == 0x20 ? 250 : chromium && code.FirstOrDefault(x => x.Value == c).Key is var ch && ch != default && Mark(ch) ? 0 : 500;

        var cmap = new StringBuilder();
        cmap.Append("/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n");
        cmap.Append("/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n");
        cmap.Append(code.Count).Append(" beginbfchar\n");
        foreach (var (ch, c) in code) cmap.Append($"<{c:X2}> <{(int)ch:X4}>\n");
        cmap.Append("endbfchar\nendcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");

        var objects = new List<string>();
        int Add(string body) { objects.Add(body); return objects.Count; }
        var catalog = Add("");        // 1
        var pagesObj = Add("");       // 2
        var cmapObj = Add(Stream(cmap.ToString()));
        var descriptor = Add("<< /Type /FontDescriptor /FontName /RavalTest /Flags 32 /FontBBox [0 -250 1000 850] /ItalicAngle 0 /Ascent 850 /Descent -250 /CapHeight 700 /StemV 80 >>");
        var widths = string.Join(" ", Enumerable.Range(0x20, 224).Select(i => Width(i).ToString(CultureInfo.InvariantCulture)));
        var font = Add($"<< /Type /Font /Subtype /TrueType /BaseFont /RavalTest /FirstChar 32 /LastChar 255 /Widths [{widths}] /ToUnicode {cmapObj} 0 R /FontDescriptor {descriptor} 0 R >>");
        var kids = new List<int>();
        foreach (var page in pages)
        {
            var content = new StringBuilder();
            foreach (var l in page)
            {
                if (l.Chromium)
                {
                    // TJ numbers move the pen back (positive) or on (negative) by thousandths of the font size
                    content.Append(CultureInfo.InvariantCulture, $"BT /F1 {l.Size} Tf {l.X} {l.Y} Td [<");
                    foreach (var ch in l.Visual)
                        content.Append(ch == '‌' ? "20> 250 <" : Mark(ch) ? $">-100 <{code[ch]:X2}> 100 <" : code[ch].ToString("X2"));
                    content.Append(">] TJ ET\n");
                    continue;
                }
                content.Append(CultureInfo.InvariantCulture, $"BT /F1 {l.Size} Tf {l.X} {l.Y} Td <");
                foreach (var ch in l.Visual) content.Append(code[ch].ToString("X2"));
                content.Append("> Tj ET\n");
            }
            var contentObj = Add(Stream(content.ToString()));
            kids.Add(Add($"<< /Type /Page /Parent {pagesObj} 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 {font} 0 R >> >> /Contents {contentObj} 0 R >>"));
        }
        objects[catalog - 1] = $"<< /Type /Catalog /Pages {pagesObj} 0 R >>";
        objects[pagesObj - 1] = $"<< /Type /Pages /Kids [{string.Join(" ", kids.Select(k => $"{k} 0 R"))}] /Count {kids.Count} >>";
        var info = producer is null ? 0 : Add($"<< /Producer ({producer}) >>");

        var sb = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (var i = 0; i < objects.Count; i++)
        {
            offsets.Add(Encoding.ASCII.GetByteCount(sb.ToString()));
            sb.Append(i + 1).Append(" 0 obj\n").Append(objects[i]).Append("\nendobj\n");
        }
        var xref = Encoding.ASCII.GetByteCount(sb.ToString());
        sb.Append("xref\n0 ").Append(objects.Count + 1).Append("\n0000000000 65535 f \n");
        foreach (var off in offsets) sb.Append(off.ToString("D10")).Append(" 00000 n \n");
        sb.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R").Append(info == 0 ? "" : $" /Info {info} 0 R")
            .Append(" >>\nstartxref\n").Append(xref).Append("\n%%EOF\n");
        return Encoding.ASCII.GetBytes(sb.ToString());

        static string Stream(string s) => $"<< /Length {Encoding.ASCII.GetByteCount(s)} >>\nstream\n{s}endstream";
    }

    /// <summary>Right-aligned RTL lines of a page, 18 points apart, in visual order.</summary>
    public static List<PdfLine> RtlPage(params string[] logicalLines)
    {
        var y = 780.0;
        var list = new List<PdfLine>();
        foreach (var line in logicalLines)
        {
            if (line.Length == 0) { y -= 18; continue; }
            var visual = Visual(line);
            list.Add(new PdfLine(560 - visual.Length * 6, y, visual));
            y -= 18;
        }
        return list;
    }

    public static byte[] Docx(IEnumerable<(string? Style, string Text)> paragraphs, string[][]? table = null, bool pageBreakBeforeTable = false)
    {
        using var ms = new MemoryStream();
        using (var doc = WordprocessingDocument.Create(ms, WordprocessingDocumentType.Document))
        {
            var main = doc.AddMainDocumentPart();
            var styles = main.AddNewPart<StyleDefinitionsPart>();
            styles.Styles = new W.Styles(
                new W.Style(new W.StyleName { Val = "heading 1" }, new W.StyleParagraphProperties(new W.OutlineLevel { Val = 0 })) { Type = W.StyleValues.Paragraph, StyleId = "Heading1" },
                new W.Style(new W.StyleName { Val = "heading 2" }, new W.BasedOn { Val = "Heading1" }, new W.StyleParagraphProperties(new W.OutlineLevel { Val = 1 })) { Type = W.StyleValues.Paragraph, StyleId = "Heading2" },
                new W.Style(new W.StyleName { Val = "List Paragraph" }) { Type = W.StyleValues.Paragraph, StyleId = "ListParagraph" });
            var body = new W.Body();
            foreach (var (style, text) in paragraphs)
            {
                var p = new W.Paragraph();
                if (style is not null) p.Append(new W.ParagraphProperties(new W.ParagraphStyleId { Val = style }));
                p.Append(new W.Run(new W.Text(text) { Space = SpaceProcessingModeValues.Preserve }));
                body.Append(p);
            }
            if (table is not null)
            {
                if (pageBreakBeforeTable) body.Append(new W.Paragraph(new W.Run(new W.LastRenderedPageBreak(), new W.Text("جدول نرخ‌ها"))));
                var t = new W.Table();
                foreach (var row in table)
                    t.Append(new W.TableRow(row.Select(c => new W.TableCell(new W.Paragraph(new W.Run(new W.Text(c))))).ToArray()));
                body.Append(t);
            }
            main.Document = new W.Document(body);
            doc.PackageProperties.Title = "عنوان آزمایشی";
        }
        return ms.ToArray();
    }

    public static byte[] Xlsx(string sheet, string[] header, IEnumerable<object[]> rows)
    {
        using var ms = new MemoryStream();
        using (var doc = SpreadsheetDocument.Create(ms, SpreadsheetDocumentType.Workbook))
        {
            var wb = doc.AddWorkbookPart();
            wb.Workbook = new S.Workbook();
            var styles = wb.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = new S.Stylesheet(
                new S.Fonts(new S.Font()), new S.Fills(new S.Fill()), new S.Borders(new S.Border()),
                new S.CellFormats(new S.CellFormat(), new S.CellFormat { NumberFormatId = 14, ApplyNumberFormat = true }));
            var ws = wb.AddNewPart<WorksheetPart>();
            var data = new S.SheetData();
            var r = 1u;
            data.Append(Row(r++, header.Cast<object>().ToArray()));
            foreach (var row in rows) data.Append(Row(r++, row));
            ws.Worksheet = new S.Worksheet(data);
            wb.Workbook.AppendChild(new S.Sheets(new S.Sheet { Id = wb.GetIdOfPart(ws), SheetId = 1, Name = sheet }));
        }
        return ms.ToArray();

        static S.Row Row(uint index, object[] values)
        {
            var row = new S.Row { RowIndex = index };
            for (var i = 0; i < values.Length; i++)
            {
                var reference = (char)('A' + i) + index.ToString(CultureInfo.InvariantCulture);
                row.Append(values[i] switch
                {
                    DateTime d => new S.Cell { CellReference = reference, StyleIndex = 1, CellValue = new S.CellValue(d.ToOADate().ToString(CultureInfo.InvariantCulture)) },
                    int or long or double or decimal => new S.Cell { CellReference = reference, DataType = S.CellValues.Number, CellValue = new S.CellValue(Convert.ToString(values[i], CultureInfo.InvariantCulture)!) },
                    _ => new S.Cell { CellReference = reference, DataType = S.CellValues.InlineString, InlineString = new S.InlineString(new S.Text(values[i]?.ToString() ?? "")) },
                });
            }
            return row;
        }
    }

    public static byte[] Pptx(params (string Title, string Body)[] slides)
    {
        using var ms = new MemoryStream();
        using (var doc = PresentationDocument.Create(ms, PresentationDocumentType.Presentation))
        {
            var pres = doc.AddPresentationPart();
            var ids = new P.SlideIdList();
            uint id = 256;
            foreach (var (title, body) in slides)
            {
                var part = pres.AddNewPart<SlidePart>();
                part.Slide = new P.Slide(new P.CommonSlideData(new P.ShapeTree(
                    new P.NonVisualGroupShapeProperties(new P.NonVisualDrawingProperties { Id = 1, Name = "" }, new P.NonVisualGroupShapeDrawingProperties(), new P.ApplicationNonVisualDrawingProperties()),
                    new P.GroupShapeProperties(),
                    Shape(2, title, P.PlaceholderValues.Title),
                    Shape(3, body, P.PlaceholderValues.Body))));
                ids.Append(new P.SlideId { Id = id++, RelationshipId = pres.GetIdOfPart(part) });
            }
            pres.Presentation = new P.Presentation(ids, new P.SlideSize { Cx = 9144000, Cy = 6858000 }, new P.NotesSize { Cx = 6858000, Cy = 9144000 });
        }
        return ms.ToArray();

        static P.Shape Shape(uint id, string text, P.PlaceholderValues type) => new(
            new P.NonVisualShapeProperties(new P.NonVisualDrawingProperties { Id = id, Name = "s" + id }, new P.NonVisualShapeDrawingProperties(),
                new P.ApplicationNonVisualDrawingProperties(new P.PlaceholderShape { Type = type })),
            new P.ShapeProperties(),
            new P.TextBody(new A.BodyProperties(), new A.ListStyle(), new A.Paragraph(new A.Run(new A.Text(text)))));
    }

    public static byte[] Zip(params (string Path, byte[] Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var (path, content) in entries)
            {
                var e = zip.CreateEntry(path);
                if (path.EndsWith('/')) continue;
                using var s = e.Open();
                s.Write(content);
            }
        return ms.ToArray();
    }

    public static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}
