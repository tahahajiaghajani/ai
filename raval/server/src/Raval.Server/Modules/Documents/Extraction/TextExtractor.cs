using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Raval.Modules.Documents.Extraction;

public enum BlockKind { Heading, Paragraph, ListItem, TableRow }

/// <summary>One structural piece of a document: a heading (Level 1–6), a paragraph, a list item or a table row,
/// with the page (PDF/DOCX page, slide, sheet) it starts on.</summary>
public sealed record TextBlock(BlockKind Kind, string Text, int? Page = null, int Level = 0);

public sealed class ExtractedText
{
    private readonly int _maxChars;
    private int _chars;

    public ExtractedText(int maxChars = int.MaxValue) => _maxChars = maxChars;

    public List<TextBlock> Blocks { get; } = [];
    public int? Pages { get; set; }
    public string? Title { get; set; }
    /// <summary>The file had more text than the limit; only the beginning was kept.</summary>
    public bool Truncated { get; private set; }
    /// <summary>Not indexed on purpose (image, scanned PDF, unsupported type): the Persian reason.</summary>
    public string? SkipReason { get; set; }
    public int Chars => _chars;

    /// <summary>Adds a block (cleaned, empty ones dropped); false once the character limit is reached.</summary>
    public bool Add(BlockKind kind, string? text, int? page = null, int level = 0)
    {
        if (Truncated) return false;
        var t = DocText.Squash(DocText.CleanExtracted(text).Replace('\n', ' ')).Trim();
        if (t.Length == 0) return true;
        if (_chars + t.Length > _maxChars)
        {
            Truncated = true;
            var room = _maxChars - _chars;
            if (room > 200) { Blocks.Add(new TextBlock(kind, t[..room], page, level)); _chars += room; }
            return false;
        }
        Blocks.Add(new TextBlock(kind, t, page, level));
        _chars += t.Length;
        return true;
    }

    public static ExtractedText Skipped(string reason) => new() { SkipReason = reason };
}

/// <summary>A file that cannot be read (corrupt, password protected): the Persian message is shown on the document.</summary>
public sealed class ExtractionException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Text extraction for indexing: PDF (PdfPig, RTL lines reordered), DOCX/XLSX/PPTX (Open XML SDK), TXT/MD/CSV/HTML.
/// Images and unknown types are skipped (OCR is a later step). Output keeps structure (headings, list items, table
/// rows) and page numbers for the chunker.
/// </summary>
public static partial class TextExtractor
{
    static TextExtractor() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".tif", ".tiff", ".svg", ".heic"];
    public static readonly string[] TextExtensions = [".txt", ".md", ".markdown", ".csv", ".tsv", ".html", ".htm", ".log", ".json", ".xml"];
    public static readonly string[] OfficeExtensions = [".docx", ".xlsx", ".pptx", ".docm", ".xlsm", ".pptm"];

    public static bool IsImage(string ext) => ImageExtensions.Contains(ext);
    public static bool IsSupported(string ext) => ext == ".pdf" || TextExtensions.Contains(ext) || OfficeExtensions.Contains(ext);

    public static ExtractedText Extract(Stream content, string fileName, int maxChars = 4_000_000, CancellationToken ct = default)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (IsImage(ext)) return ExtractedText.Skipped("تصویر است؛ متن‌خوانی (OCR) در نسخه‌های بعدی اضافه می‌شود.");
        try
        {
            return ext switch
            {
                ".pdf" => PdfExtractor.Extract(content, maxChars, ct),
                ".docx" or ".docm" => OfficeExtractor.Docx(content, maxChars, ct),
                ".xlsx" or ".xlsm" => OfficeExtractor.Xlsx(content, maxChars, ct),
                ".pptx" or ".pptm" => OfficeExtractor.Pptx(content, maxChars, ct),
                ".md" or ".markdown" => Markdown(Decode(ReadAll(content)), maxChars),
                ".csv" => Delimited(Decode(ReadAll(content)), maxChars, null),
                ".tsv" => Delimited(Decode(ReadAll(content)), maxChars, '\t'),
                ".html" or ".htm" => Html(Decode(ReadAll(content)), maxChars),
                ".txt" or ".log" or ".json" or ".xml" => Plain(Decode(ReadAll(content)), maxChars),
                ".doc" or ".xls" or ".ppt" or ".rtf" => ExtractedText.Skipped("قالب قدیمی Office پشتیبانی نمی‌شود؛ فایل را با قالب جدید (docx/xlsx/pptx) ذخیره کنید."),
                _ => ExtractedText.Skipped("متن این نوع فایل استخراج نمی‌شود."),
            };
        }
        catch (ExtractionException) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (Exception e)
        {
            throw new ExtractionException("فایل خوانده نشد؛ ممکن است آسیب‌دیده یا رمزدار باشد.", e);
        }
    }

    internal static byte[] ReadAll(Stream s)
    {
        if (s is MemoryStream ms0 && ms0.TryGetBuffer(out var seg) && seg.Offset == 0 && s.Position == 0) return seg.Array![..(int)s.Length];
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>UTF-8/UTF-16 with or without BOM; invalid UTF-8 is read as Windows-1256 (old Persian text files).</summary>
    public static string Decode(byte[] b)
    {
        if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF) return Encoding.UTF8.GetString(b, 3, b.Length - 3);
        if (b.Length >= 2 && b[0] == 0xFF && b[1] == 0xFE) return Encoding.Unicode.GetString(b, 2, b.Length - 2);
        if (b.Length >= 2 && b[0] == 0xFE && b[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(b, 2, b.Length - 2);
        try { return new UTF8Encoding(false, true).GetString(b); }
        catch (DecoderFallbackException) { return Encoding.GetEncoding(1256).GetString(b); }
    }

    // ------------------------------------------------------------------------------------------ plain text

    /// <summary>Paragraphs are separated by blank lines (or every line when the file has none); a line that starts
    /// with a legal marker («ماده ۵ -», «تبصره ۲:») or a list marker always starts a new paragraph.</summary>
    public static ExtractedText Plain(string text, int maxChars)
    {
        var x = new ExtractedText(maxChars);
        var lines = DocText.CleanExtracted(text).Split('\n');
        var blankSeparated = lines.Any(l => l.Trim().Length == 0);
        var para = new StringBuilder();
        var kind = BlockKind.Paragraph;
        void Flush()
        {
            if (para.Length > 0) x.Add(kind, para.ToString());
            para.Clear();
            kind = BlockKind.Paragraph;
        }
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) { Flush(); continue; }
            var marker = LegalStructure.Detect(line);
            if (!blankSeparated || marker is not null) Flush();
            if (marker is { IsListItem: true }) kind = BlockKind.ListItem;
            if (para.Length > 0) para.Append(' ');
            para.Append(line);
        }
        Flush();
        return x;
    }

    // ------------------------------------------------------------------------------------------ markdown

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")] private static partial Regex MdHeading();
    [GeneratedRegex(@"^\s*(?:[-*+]|\d+[.)])\s+(.*)$")] private static partial Regex MdList();
    [GeneratedRegex(@"^\s*\|?\s*:?-{3,}:?\s*(\|\s*:?-{3,}:?\s*)*\|?\s*$")] private static partial Regex MdTableSep();
    [GeneratedRegex(@"!\[([^\]]*)\]\([^)]*\)")] private static partial Regex MdImage();
    [GeneratedRegex(@"\[([^\]]+)\]\([^)]*\)")] private static partial Regex MdLink();
    [GeneratedRegex(@"(\*\*|__|`)")] private static partial Regex MdEmphasis();

    private static string MdInline(string s) => MdEmphasis().Replace(MdLink().Replace(MdImage().Replace(s, "$1"), "$1"), "");

    public static ExtractedText Markdown(string text, int maxChars)
    {
        var x = new ExtractedText(maxChars);
        var lines = DocText.CleanExtracted(text).Split('\n');
        var para = new StringBuilder();
        var inCode = false;
        void Flush()
        {
            if (para.Length > 0) x.Add(BlockKind.Paragraph, MdInline(para.ToString()));
            para.Clear();
        }
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                Flush();
                inCode = !inCode;
                continue;
            }
            if (inCode) { x.Add(BlockKind.Paragraph, line); continue; }
            if (line.Trim().Length == 0) { Flush(); continue; }
            if (MdHeading().Match(line) is { Success: true } h)
            {
                Flush();
                x.Add(BlockKind.Heading, MdInline(h.Groups[2].Value), level: h.Groups[1].Value.Length);
                continue;
            }
            // setext heading: the next line is === or ---
            if (i + 1 < lines.Length && para.Length == 0 && Regex.IsMatch(lines[i + 1].Trim(), "^(=+|-+)$") && lines[i + 1].Trim().Length >= 3)
            {
                x.Add(BlockKind.Heading, MdInline(line), level: lines[i + 1].Trim()[0] == '=' ? 1 : 2);
                i++;
                continue;
            }
            if (line.TrimStart().StartsWith('|'))
            {
                Flush();
                if (MdTableSep().IsMatch(line)) continue;
                var cells = line.Trim().Trim('|').Split('|').Select(c => MdInline(c.Trim())).Where(c => c.Length > 0);
                x.Add(BlockKind.TableRow, string.Join(" | ", cells));
                continue;
            }
            if (MdList().Match(line) is { Success: true } li)
            {
                Flush();
                x.Add(BlockKind.ListItem, MdInline(li.Groups[1].Value));
                continue;
            }
            if (LegalStructure.Detect(line.Trim()) is not null) Flush();
            if (para.Length > 0) para.Append(' ');
            para.Append(line.Trim().TrimStart('>').Trim());
        }
        Flush();
        return x;
    }

    // ------------------------------------------------------------------------------------------ csv

    /// <summary>Rows as «ستون: مقدار | ستون: مقدار» under the header row (delimiter detected when not given).</summary>
    public static ExtractedText Delimited(string text, int maxChars, char? delimiter)
    {
        var x = new ExtractedText(maxChars);
        text = DocText.CleanExtracted(text);
        var d = delimiter ?? DetectDelimiter(text);
        string[]? header = null;
        foreach (var row in ParseDelimited(text, d))
        {
            if (row.All(c => c.Trim().Length == 0)) continue;
            if (header is null) { header = row.Select(c => c.Trim()).ToArray(); continue; }
            if (!x.Add(BlockKind.TableRow, RowText(header, row))) break;
        }
        if (header is not null && x.Blocks.Count == 0) x.Add(BlockKind.TableRow, string.Join(" | ", header));
        return x;
    }

    internal static string RowText(IReadOnlyList<string> header, IReadOnlyList<string> row)
    {
        var parts = new List<string>();
        for (var i = 0; i < row.Count; i++)
        {
            var v = row[i].Trim();
            if (v.Length == 0) continue;
            var h = i < header.Count ? header[i] : "";
            parts.Add(h.Length > 0 ? $"{h}: {v}" : v);
        }
        return string.Join(" | ", parts);
    }

    private static char DetectDelimiter(string text)
    {
        var sample = text.Split('\n').Take(10).ToList();
        char best = ',';
        var bestScore = -1;
        foreach (var c in new[] { ',', ';', '\t', '|', '،' })
        {
            var counts = sample.Select(l => l.Count(ch => ch == c)).Where(n => n > 0).ToList();
            if (counts.Count == 0) continue;
            var score = counts.Count * 10 - (counts.Max() - counts.Min());
            if (score > bestScore) { bestScore = score; best = c; }
        }
        return best;
    }

    internal static IEnumerable<List<string>> ParseDelimited(string text, char d)
    {
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
                continue;
            }
            if (ch == '"' && cell.Length == 0) { quoted = true; continue; }
            if (ch == d) { row.Add(cell.ToString()); cell.Clear(); continue; }
            if (ch == '\n')
            {
                row.Add(cell.ToString());
                cell.Clear();
                yield return row;
                row = [];
                continue;
            }
            cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(cell.ToString());
            yield return row;
        }
    }

    // ------------------------------------------------------------------------------------------ html

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)] private static partial Regex HtmlComment();
    [GeneratedRegex(@"<(script|style|noscript|template|svg|iframe|object|head)\b[^>]*>.*?</\1\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)] private static partial Regex HtmlDrop();
    [GeneratedRegex(@"<title[^>]*>(.*?)</title\s*>", RegexOptions.Singleline | RegexOptions.IgnoreCase)] private static partial Regex HtmlTitle();
    [GeneratedRegex(@"<(/?)([a-zA-Z][a-zA-Z0-9]*)\b[^>]*?(/?)>")] private static partial Regex HtmlTag();

    private static readonly HashSet<string> HtmlBlocks =
        ["p", "div", "br", "section", "article", "header", "footer", "main", "aside", "nav", "ul", "ol", "table", "thead", "tbody",
         "blockquote", "pre", "dd", "dt", "dl", "hr", "form", "fieldset", "figure", "figcaption", "address", "caption"];

    public static ExtractedText Html(string html, int maxChars)
    {
        var x = new ExtractedText(maxChars);
        x.Title = HtmlTitle().Match(html) is { Success: true } t ? WebUtility.HtmlDecode(t.Groups[1].Value).Trim() : null;
        html = HtmlDrop().Replace(HtmlComment().Replace(html, " "), " ");
        var text = new StringBuilder();
        var kind = BlockKind.Paragraph;
        var level = 0;
        var cells = new List<string>();
        var inRow = false;
        void Flush()
        {
            var s = WebUtility.HtmlDecode(text.ToString());
            text.Clear();
            if (inRow) { if (s.Trim().Length > 0) cells.Add(s.Trim()); return; }
            x.Add(kind, s, level: kind == BlockKind.Heading ? level : 0);
            kind = BlockKind.Paragraph;
            level = 0;
        }
        var pos = 0;
        foreach (Match m in HtmlTag().Matches(html))
        {
            text.Append(html, pos, m.Index - pos).Append(' ');
            pos = m.Index + m.Length;
            var closing = m.Groups[1].Value == "/";
            var tag = m.Groups[2].Value.ToLowerInvariant();
            if (tag.Length == 2 && tag[0] == 'h' && tag[1] is >= '1' and <= '6')
            {
                Flush();
                if (!closing) { kind = BlockKind.Heading; level = tag[1] - '0'; }
                continue;
            }
            switch (tag)
            {
                case "tr":
                    Flush();
                    if (!closing) { inRow = true; cells.Clear(); }
                    else if (inRow)
                    {
                        inRow = false;
                        x.Add(BlockKind.TableRow, string.Join(" | ", cells));
                        cells.Clear();
                    }
                    continue;
                case "td" or "th":
                    if (inRow) Flush();
                    continue;
                case "li":
                    Flush();
                    if (!closing) kind = BlockKind.ListItem;
                    continue;
            }
            if (HtmlBlocks.Contains(tag)) Flush();
        }
        text.Append(html, pos, html.Length - pos);
        inRow = false;
        Flush();
        return x;
    }
}
