using System.Globalization;
using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using Raval.Core.Persian;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using S = DocumentFormat.OpenXml.Spreadsheet;
using W = DocumentFormat.OpenXml.Wordprocessing;

namespace Raval.Modules.Documents.Extraction;

/// <summary>DOCX (headings from styles/outline levels, lists, tables, rendered page breaks), XLSX (rows under the
/// header row, dates as Jalali) and PPTX (slide titles, text, tables, notes; page = slide number).</summary>
internal static class OfficeExtractor
{
    // ------------------------------------------------------------------------------------------ DOCX

    public static ExtractedText Docx(Stream s, int maxChars, CancellationToken ct)
    {
        using var doc = WordprocessingDocument.Open(s, false);
        var main = doc.MainDocumentPart ?? throw new ExtractionException("سند Word بدون محتوا است.");
        var body = main.Document?.Body;
        var x = new ExtractedText(maxChars);
        try { x.Title = string.IsNullOrWhiteSpace(doc.PackageProperties.Title) ? null : doc.PackageProperties.Title; } catch { }
        if (body is null) return x;

        var outline = StyleOutlineLevels(main.StyleDefinitionsPart?.Styles);
        // rendered page breaks are reliable when Word saved them; otherwise count explicit breaks
        var rendered = body.Descendants<W.LastRenderedPageBreak>().Any();
        var page = 1;
        var pages = 1;

        bool Walk(OpenXmlElement container)
        {
            foreach (var el in container.ChildElements)
            {
                ct.ThrowIfCancellationRequested();
                switch (el)
                {
                    case W.Paragraph p:
                    {
                        var startPage = page;
                        var text = ParagraphText(p, rendered, ref page);
                        pages = Math.Max(pages, page);
                        var pPr = p.ParagraphProperties;
                        var styleId = pPr?.ParagraphStyleId?.Val?.Value;
                        int? level = pPr?.OutlineLevel?.Val?.Value is int ol ? ol : styleId is not null && outline.TryGetValue(styleId, out var sl) ? sl : null;
                        bool ok;
                        if (level is >= 0 and < 9 && text.Trim().Length is > 0 and <= 200)
                            ok = x.Add(BlockKind.Heading, text, startPage, Math.Min(level.Value + 1, 6));
                        else if (pPr?.NumberingProperties is not null || LegalStructure.Detect(text) is { IsListItem: true })
                            ok = x.Add(BlockKind.ListItem, text, startPage);
                        else ok = x.Add(BlockKind.Paragraph, text, startPage);
                        if (!ok) return false;
                        if (!rendered && pPr?.SectionProperties is not null) page++;
                        break;
                    }
                    case W.Table t:
                        foreach (var row in t.Elements<W.TableRow>())
                        {
                            var cells = row.Elements<W.TableCell>()
                                .Select(c => string.Join(' ', c.Descendants<W.Paragraph>().Select(cp => { var pg = page; return ParagraphText(cp, rendered, ref pg); })).Trim())
                                .Where(c => c.Length > 0);
                            if (!x.Add(BlockKind.TableRow, string.Join(" | ", cells), page)) return false;
                        }
                        break;
                    case W.SdtBlock sdt when sdt.SdtContentBlock is { } content:
                        if (!Walk(content)) return false;
                        break;
                    case W.CustomXmlBlock cx:
                        if (!Walk(cx)) return false;
                        break;
                }
            }
            return true;
        }
        Walk(body);
        x.Pages = pages;
        return x;
    }

    /// <summary>Outline level (0 = heading 1) of every paragraph style, following basedOn chains and built-in names.</summary>
    private static Dictionary<string, int> StyleOutlineLevels(W.Styles? styles)
    {
        var result = new Dictionary<string, int>();
        if (styles is null) return result;
        var all = styles.Elements<W.Style>().Where(st => st.StyleId?.Value is not null).ToDictionary(st => st.StyleId!.Value!, st => st);
        int? Level(W.Style st, int depth)
        {
            if (depth > 10) return null;
            if (st.StyleParagraphProperties?.OutlineLevel?.Val?.Value is int ol) return ol;
            var name = (st.StyleName?.Val?.Value ?? "").Trim().ToLowerInvariant();
            if (name == "title") return 0;
            if (name.StartsWith("heading ", StringComparison.Ordinal) && int.TryParse(name[8..], out var h)) return h - 1;
            if (st.BasedOn?.Val?.Value is { } b && all.TryGetValue(b, out var parent)) return Level(parent, depth + 1);
            return null;
        }
        foreach (var (id, st) in all)
            if (Level(st, 0) is { } l && l < 9) result[id] = l;
        return result;
    }

    private static string ParagraphText(W.Paragraph p, bool rendered, ref int page)
    {
        var sb = new StringBuilder();
        foreach (var run in p.Descendants<W.Run>())
        {
            if (run.Parent is W.MoveFromRun or W.DeletedRun) continue;
            if (run.RunProperties?.Vanish is { } v && (v.Val is null || v.Val.Value)) continue;
            foreach (var c in run.ChildElements)
            {
                switch (c)
                {
                    case W.Text t: sb.Append(t.Text); break;
                    case W.TabChar: sb.Append(' '); break;
                    case W.CarriageReturn: sb.Append(' '); break;
                    case W.NoBreakHyphen: sb.Append('-'); break;
                    case W.LastRenderedPageBreak: if (rendered) page++; break;
                    case W.Break b:
                        if (b.Type?.Value == W.BreakValues.Page) { if (!rendered) page++; }
                        else sb.Append(' ');
                        break;
                }
            }
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------ XLSX

    public static ExtractedText Xlsx(Stream s, int maxChars, CancellationToken ct)
    {
        using var doc = SpreadsheetDocument.Open(s, false);
        var wb = doc.WorkbookPart ?? throw new ExtractionException("فایل Excel بدون برگه است.");
        var x = new ExtractedText(maxChars);
        var shared = wb.SharedStringTablePart?.SharedStringTable?.Elements<S.SharedStringItem>().Select(i => i.InnerText).ToList() ?? [];
        var dateStyles = DateStyleIndexes(wb.WorkbookStylesPart?.Stylesheet);
        var sheets = wb.Workbook?.Sheets?.Elements<S.Sheet>().ToList() ?? [];
        var number = 0;
        foreach (var sheet in sheets)
        {
            number++;
            if (sheet.State?.Value == S.SheetStateValues.Hidden || sheet.State?.Value == S.SheetStateValues.VeryHidden) continue;
            if (sheet.Id?.Value is not { } rid || wb.GetPartById(rid) is not WorksheetPart part) continue;
            if (!x.Add(BlockKind.Heading, "برگهٔ " + (sheet.Name?.Value ?? PersianText.ToPersianDigits(number.ToString())), number, 2)) break;
            List<string>? header = null;
            using var reader = OpenXmlReader.Create(part);
            var stop = false;
            while (!stop && reader.Read())
            {
                if (reader.ElementType != typeof(S.Row) || !reader.IsStartElement) continue;
                ct.ThrowIfCancellationRequested();
                var row = (S.Row)reader.LoadCurrentElement()!;
                var values = new List<string>();
                foreach (var cell in row.Elements<S.Cell>())
                {
                    var col = ColumnIndex(cell.CellReference?.Value) ?? values.Count;
                    while (values.Count < col) values.Add("");
                    values.Add(CellText(cell, shared, dateStyles));
                }
                if (values.All(v => v.Trim().Length == 0)) continue;
                if (header is null) { header = values.Select(v => v.Trim()).ToList(); continue; }
                if (!x.Add(BlockKind.TableRow, TextExtractor.RowText(header, values), number)) stop = true;
            }
            if (header is not null && x.Blocks.LastOrDefault()?.Kind == BlockKind.Heading)
                x.Add(BlockKind.TableRow, string.Join(" | ", header.Where(h => h.Length > 0)), number);
            if (stop) break;
        }
        x.Pages = sheets.Count;
        return x;
    }

    private static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var n = 0;
        foreach (var ch in reference)
        {
            if (ch is >= 'A' and <= 'Z') n = n * 26 + (ch - 'A' + 1);
            else break;
        }
        return n == 0 ? null : n - 1;
    }

    private static HashSet<uint> DateStyleIndexes(S.Stylesheet? ss)
    {
        var result = new HashSet<uint>();
        if (ss?.CellFormats is null) return result;
        var custom = ss.NumberingFormats?.Elements<S.NumberingFormat>()
            .Where(f => f.NumberFormatId?.Value is not null)
            .ToDictionary(f => f.NumberFormatId!.Value, f => f.FormatCode?.Value ?? "") ?? [];
        uint i = 0;
        foreach (var cf in ss.CellFormats.Elements<S.CellFormat>())
        {
            var id = cf.NumberFormatId?.Value ?? 0;
            var isDate = id is >= 14 and <= 22 or >= 45 and <= 47 ||
                         (custom.TryGetValue(id, out var code) && IsDateFormat(code));
            if (isDate) result.Add(i);
            i++;
        }
        return result;
    }

    private static bool IsDateFormat(string code)
    {
        var inQuote = false;
        foreach (var ch in code)
        {
            if (ch == '"') inQuote = !inQuote;
            else if (!inQuote && ch is 'y' or 'Y' or 'd' or 'D') return true;
        }
        return false;
    }

    private static string CellText(S.Cell cell, List<string> shared, HashSet<uint> dateStyles)
    {
        var raw = cell.CellValue?.Text;
        var type = cell.DataType?.Value;
        if (type == S.CellValues.SharedString)
            return int.TryParse(raw, out var i) && i >= 0 && i < shared.Count ? shared[i] : "";
        if (type == S.CellValues.InlineString) return cell.InlineString?.InnerText ?? "";
        if (type == S.CellValues.Boolean) return raw == "1" ? "بله" : "خیر";
        if (type == S.CellValues.Error) return "";
        if (raw is null) return "";
        if (type is null || type == S.CellValues.Number)
        {
            if (cell.StyleIndex?.Value is { } st && dateStyles.Contains(st) &&
                double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var oa) && oa is > 0 and < 2958466)
            {
                var date = DateTime.FromOADate(oa);
                return Jalali.Format(DateTime.SpecifyKind(Jalali.FromTehran(date), DateTimeKind.Utc), withTime: date.TimeOfDay != TimeSpan.Zero);
            }
            if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                return d.ToString("0.##########", CultureInfo.InvariantCulture);
        }
        return raw;
    }

    // ------------------------------------------------------------------------------------------ PPTX

    public static ExtractedText Pptx(Stream s, int maxChars, CancellationToken ct)
    {
        using var doc = PresentationDocument.Open(s, false);
        var pres = doc.PresentationPart ?? throw new ExtractionException("فایل PowerPoint بدون اسلاید است.");
        var x = new ExtractedText(maxChars);
        try { x.Title = string.IsNullOrWhiteSpace(doc.PackageProperties.Title) ? null : doc.PackageProperties.Title; } catch { }
        var ids = pres.Presentation?.SlideIdList?.Elements<P.SlideId>().ToList() ?? [];
        var number = 0;
        foreach (var sid in ids)
        {
            number++;
            ct.ThrowIfCancellationRequested();
            if (sid.RelationshipId?.Value is not { } rid || pres.GetPartById(rid) is not SlidePart slide) continue;
            if (slide.Slide?.Show?.Value == false) continue;
            var tree = slide.Slide?.CommonSlideData?.ShapeTree;
            if (tree is null) continue;
            foreach (var el in tree.Descendants())
            {
                switch (el)
                {
                    case P.Shape shape when shape.TextBody is { } tb:
                    {
                        var ph = shape.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value;
                        var isTitle = ph == P.PlaceholderValues.Title || ph == P.PlaceholderValues.CenteredTitle;
                        foreach (var para in tb.Elements<A.Paragraph>())
                        {
                            var text = DrawingText(para);
                            if (text.Trim().Length == 0) continue;
                            var kind = isTitle ? BlockKind.Heading : para.ParagraphProperties?.Level?.Value > 0 ? BlockKind.ListItem : BlockKind.Paragraph;
                            if (!x.Add(kind, text, number, isTitle ? 2 : 0)) return Done(x, ids.Count);
                        }
                        break;
                    }
                    case A.Table table:
                        foreach (var row in table.Elements<A.TableRow>())
                        {
                            var cells = row.Elements<A.TableCell>().Select(c => string.Join(' ', c.Descendants<A.Paragraph>().Select(DrawingText)).Trim()).Where(c => c.Length > 0);
                            if (!x.Add(BlockKind.TableRow, string.Join(" | ", cells), number)) return Done(x, ids.Count);
                        }
                        break;
                }
            }
            var notes = slide.NotesSlidePart?.NotesSlide?.CommonSlideData?.ShapeTree;
            if (notes is not null)
            {
                var text = string.Join(' ', notes.Descendants<P.Shape>()
                    .Where(sh => sh.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value == P.PlaceholderValues.Body)
                    .SelectMany(sh => sh.TextBody?.Elements<A.Paragraph>() ?? []).Select(DrawingText)).Trim();
                if (text.Length > 0 && !x.Add(BlockKind.Paragraph, "یادداشت: " + text, number)) return Done(x, ids.Count);
            }
        }
        return Done(x, ids.Count);
    }

    private static ExtractedText Done(ExtractedText x, int pages)
    {
        x.Pages = pages;
        return x;
    }

    private static string DrawingText(A.Paragraph p)
    {
        var sb = new StringBuilder();
        foreach (var c in p.ChildElements)
        {
            switch (c)
            {
                case A.Run r: sb.Append(r.Text?.Text); break;
                case A.Field f: sb.Append(f.Text?.Text); break;
                case A.Break: sb.Append(' '); break;
            }
        }
        return sb.ToString();
    }
}
