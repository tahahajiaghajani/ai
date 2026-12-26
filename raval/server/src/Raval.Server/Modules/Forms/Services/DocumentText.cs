using System.Text;
using DocumentFormat.OpenXml.Packaging;
using UglyToad.PdfPig;

namespace Raval.Modules.Forms.Services;

/// <summary>
/// Plain text of an uploaded document for "fill from document": PDF (letters regrouped into lines; right-to-left lines
/// put back in logical order with left-to-right runs such as numbers kept), DOCX paragraphs, plain text. Images have no
/// text without OCR (a later step): null.
/// </summary>
public static class DocumentText
{
    public const int MaxChars = 20_000;

    public static string? Extract(byte[] bytes, string fileName, string? contentType)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        var type = (contentType ?? "").Split(';')[0].Trim().ToLowerInvariant();
        string? text = ext switch
        {
            ".pdf" => Pdf(bytes),
            ".docx" => Docx(bytes),
            ".txt" or ".md" or ".csv" or ".json" or ".xml" or ".html" or ".htm" => Plain(bytes),
            _ when type == "application/pdf" => Pdf(bytes),
            _ when type.StartsWith("text/", StringComparison.Ordinal) => Plain(bytes),
            _ => null,
        };
        if (text is null) return null;
        text = text.Replace("\r\n", "\n").Trim();
        return text.Length > MaxChars ? text[..MaxChars] : text;
    }

    private static string Plain(byte[] bytes)
    {
        var s = Encoding.UTF8.GetString(bytes);
        return s.Length > 0 && s[0] == '﻿' ? s[1..] : s;
    }

    private static string Docx(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var doc = WordprocessingDocument.Open(ms, false);
        var body = doc.MainDocumentPart?.Document?.Body;
        if (body is null) return "";
        var sb = new StringBuilder();
        foreach (var p in body.Descendants<DocumentFormat.OpenXml.Wordprocessing.Paragraph>())
        {
            var t = p.InnerText;
            if (t.Length > 0) sb.AppendLine(t);
            if (sb.Length > MaxChars) break;
        }
        return sb.ToString();
    }

    private static bool IsRtl(char c) => c is >= '֐' and <= 'ࣿ' or >= 'יִ' and <= '﷿' or >= 'ﹰ' and <= '﻿';
    private static bool IsLtr(char c) => char.IsAsciiLetterOrDigit(c) || c is >= '۰' and <= '۹' || c is '.' or '/' or ':' or '@' or '-' or '+';

    private static string Pdf(byte[] bytes)
    {
        using var doc = PdfDocument.Open(bytes);
        var sb = new StringBuilder();
        foreach (var page in doc.GetPages())
        {
            var letters = page.Letters.Where(l => !string.IsNullOrEmpty(l.Value)).ToList();
            if (letters.Count == 0) continue;
            // group by baseline (lines), top to bottom
            var lines = new List<List<UglyToad.PdfPig.Content.Letter>>();
            foreach (var l in letters.OrderByDescending(l => l.StartBaseLine.Y))
            {
                var line = lines.LastOrDefault();
                var tolerance = Math.Max(1.5, l.PointSize * 0.35);
                if (line is not null && Math.Abs(line[0].StartBaseLine.Y - l.StartBaseLine.Y) <= tolerance) line.Add(l);
                else lines.Add([l]);
            }
            foreach (var line in lines)
            {
                var rtl = line.Count(l => IsRtl(l.Value[0])) > line.Count(l => char.IsAsciiLetter(l.Value[0]));
                var ordered = rtl ? line.OrderByDescending(l => l.StartBaseLine.X).ToList() : line.OrderBy(l => l.StartBaseLine.X).ToList();
                var text = new StringBuilder();
                for (var i = 0; i < ordered.Count; i++)
                {
                    if (i > 0)
                    {
                        var prev = ordered[i - 1];
                        var gap = rtl ? prev.StartBaseLine.X - ordered[i].EndBaseLine.X : ordered[i].StartBaseLine.X - prev.EndBaseLine.X;
                        if (gap > Math.Max(prev.Width, 1) * 0.3) text.Append(' ');
                    }
                    text.Append(ordered[i].Value);
                }
                var s = text.ToString();
                if (rtl) s = ReverseLtrRuns(s);
                sb.AppendLine(s);
            }
            if (sb.Length > MaxChars) break;
        }
        return sb.ToString();
    }

    /// <summary>In a right-to-left line read from right to left, numbers and Latin words came out reversed: restore them.</summary>
    private static string ReverseLtrRuns(string s)
    {
        var sb = new StringBuilder(s.Length);
        var i = 0;
        while (i < s.Length)
        {
            if (!IsLtr(s[i])) { sb.Append(s[i++]); continue; }
            var j = i;
            while (j < s.Length && (IsLtr(s[j]) || (s[j] == ' ' && j + 1 < s.Length && IsLtr(s[j + 1]) && char.IsAsciiLetter(s[j + 1])))) j++;
            var run = s[i..j].ToCharArray();
            Array.Reverse(run);
            sb.Append(run);
            i = j;
        }
        return sb.ToString();
    }
}
