using System.Globalization;
using Raval.Core.Pdf;
using Raval.Core.Persian;

namespace Raval.Modules.Demo;

/// <summary>A signature box at the end of a <see cref="DemoPaper"/>: what the person did (تهیه، بازبینی، تصویب …), their
/// name and their title.</summary>
public sealed record DemoSignature(string Role, string Name, string Title);

/// <summary>
/// A sample regulation, instruction, procedure or contract of the demo's libraries (docs/spec/DEMO.md §4.6) as a multi-page
/// A4 PDF made with <see cref="Raval.Core.Pdf"/>: the organisation and the document on every page's head, a title block
/// with its identity (number, revision, owner, date, classification), chapters, numbered articles with their notes and
/// items, tables, the signature boxes and «صفحهٔ n از N». The text is written the way Iranian regulations are («فصل اول -
/// کلیات»، «ماده ۱ - …»، «تبصره - …»، «الف) …»), so the documents' extraction
/// (Documents/Extraction/LegalStructure) heads each chunk with its article, and search finds every word of it.
/// </summary>
/// <param name="Body">The text in order. A line starting "# " is a chapter's heading; lines starting "|" are the rows of
/// a table, cells between the bars (the first row is its heading); a line starting «تبصره», a letter and «)» («الف)») or a
/// number and «-» («۱-») is indented under the article it belongs to; any other line is a paragraph.</param>
public sealed record DemoPaper(string Title, string Kind, string Number, string Revision, string Owner, string EffectiveFrom, string Classification,
    IReadOnlyList<string> Body, IReadOnlyList<DemoSignature> Signatures)
{
    internal const float Margin = 56;
    internal const float Size = 10.5f;
    internal const float Indent = 18;
    internal static readonly PdfColor Ink = PdfColor.Hex("#111827");
    internal static readonly PdfColor Muted = PdfColor.Hex("#6b7280");
    internal static readonly PdfColor Rule = PdfColor.Hex("#d1d5db");
    /// <summary>The workspace's colour (orange).</summary>
    internal static readonly PdfColor Accent = PdfColor.Hex("#c2410c");
    internal static readonly PdfTableStyle TableStyle = new() { FontSize = 9.5f, HeaderFill = PdfColor.Hex("#fff1e6") };

    /// <summary>The words a reader is told the document is not real with (every page's foot).</summary>
    public const string Fictional = "سند ساختگی — نسخهٔ نمایشی";

    /// <summary>The paper as a PDF file, made at <paramref name="made"/> (now when not given): the seeding gives its build's
    /// moment, so a paper it makes twice — the file a request carries and the one published from it — is the same file,
    /// one in the store, however many seconds apart it was made.</summary>
    public byte[] ToPdf(DateTime? made = null)
    {
        var doc = new PdfDocument { Title = Title, Author = DemoDirectory.OrganisationName, Subject = Kind, Keywords = Number, CreatedUtc = made ?? DateTime.UtcNow };
        var flow = new PdfFlow(doc, Margin, Head, bottomMargin: 58);
        flow.Paragraph(Kind, PdfFont.Bold, 11, Accent);
        flow.Space(2);
        flow.Paragraph(Title, PdfFont.Bold, 17, Ink);
        flow.Space(10);
        PdfTable.Draw(flow,
            [new("شمارهٔ سند", 1.1f), new("ویرایش", 0.6f), new("واحد مالک", 1.7f), new("تاریخ اجرا", 0.9f), new("طبقه‌بندی", 0.8f)],
            [new PdfCell[] { Number, Revision, Owner, EffectiveFrom, Classification }], TableStyle);
        flow.Space(14);

        var table = new List<string[]>();
        foreach (var raw in Body)
        {
            var line = raw.Trim();
            if (line.StartsWith('|'))
            {
                table.Add([.. line.Trim('|').Split('|').Select(c => c.Trim())]);
                continue;
            }
            if (table.Count > 0) Table(flow, table);
            if (line.Length == 0) continue;
            if (line.StartsWith("# ", StringComparison.Ordinal)) Heading(flow, line[2..].Trim());
            else if (IsIndented(line)) Text(flow, line, Indent, 4);
            else Text(flow, line, 0, 7);
        }
        if (table.Count > 0) Table(flow, table);

        if (Signatures.Count > 0)
        {
            flow.Space(12);
            flow.Need(90);
            PdfTable.Draw(flow, [.. Signatures.Select(s => new PdfColumn(s.Role, 1, TextAlign.Center))],
                [Signatures.Select(s => new PdfCell(s.Name, Bold: true, Align: TextAlign.Center)).ToArray(),
                 Signatures.Select(s => new PdfCell(s.Title, Align: TextAlign.Center)).ToArray(),
                 Signatures.Select(_ => new PdfCell("امضا: ــــــــــــــــ", Align: TextAlign.Center)).ToArray()], TableStyle with { Zebra = null });
        }
        flow.Footers(Foot);
        return doc.ToArray();
    }

    /// <summary>A note, a lettered or a numbered item: indented under its article.</summary>
    private static bool IsIndented(string line) =>
        line.StartsWith("تبصره", StringComparison.Ordinal)
        || (line.Length > 2 && line.IndexOf(')') is > 0 and <= 4 && !line[..line.IndexOf(')')].Contains(' '))
        || (line.Length > 2 && char.IsDigit(line[0]) && line.IndexOf('-') is > 0 and <= 3);

    private void Head(PdfFlow f)
    {
        var top = f.Y;
        var baseline = top + PdfFont.Bold.AscentAt(9);
        var org = TextLayout.Line(DemoDirectory.OrganisationName, PdfFont.Bold, 9, f.Width * 0.4f);
        f.Page.Text(org, f.Right - org.Width, baseline, Ink);
        f.Page.Text($"{Title} — {Number}", f.Left, baseline, f.Width - org.Width - 16, PdfFont.Regular, 8.5f, Muted, TextAlign.Left);
        f.Page.Line(f.Left, top + 17, f.Right, top + 17, Accent, 0.8f);
        f.Y = top + 30;
    }

    private void Foot(PdfPage page, int n, int count) => DemoPaperParts.Foot(page, n, count, Number);

    /// <summary>A chapter's heading with the accent bar; it moves to the next page with the start of what it heads.</summary>
    private static void Heading(PdfFlow flow, string title)
    {
        var lh = PdfFlow.LineHeight(PdfFont.Bold, 12.5f);
        flow.Space(4);
        flow.Need(lh + 50);
        flow.Page.FillRect(flow.Right - 3, flow.Y + 3, 3, lh - 6, Accent);
        flow.Page.Text(title, flow.Left, flow.Y + PdfFont.Bold.AscentAt(12.5f) * 1.025f, flow.Width - 9, PdfFont.Bold, 12.5f, Ink);
        flow.Space(lh + 4);
    }

    /// <summary>A paragraph right-aligned <paramref name="indent"/> points in from the right edge, then <paramref name="after"/>
    /// points of space (more than a line's air, so the extraction reads where one paragraph ends).</summary>
    internal static void Text(PdfFlow flow, string text, float indent, float after, PdfFont? font = null, float size = Size, PdfColor? color = null)
    {
        var f = font ?? PdfFont.Regular;
        var lh = PdfFlow.LineHeight(f, size);
        foreach (var line in TextLayout.Lines(text, f, size, flow.Width - indent, TextDirection.Rtl))
        {
            flow.Need(lh);
            flow.Page.Text(line, flow.Right - indent - line.Width, flow.Y + f.AscentAt(size) * 1.025f, color ?? Ink);
            flow.Space(lh);
        }
        flow.Space(after);
    }

    private static void Table(PdfFlow flow, List<string[]> rows)
    {
        var columns = rows[0].Select(t => new PdfColumn(t)).ToList();
        flow.Space(2);
        PdfTable.Draw(flow, columns, rows.Skip(1).Select(r => columns.Select((_, i) => new PdfCell(i < r.Length ? r[i] : "")).ToArray()), TableStyle);
        flow.Space(10);
        rows.Clear();
    }
}

/// <summary>
/// A sample letter as a one-page A4 PDF (<see cref="Raval.Core.Pdf"/>): «بسمه تعالی», the letterhead of
/// <paramref name="Organisation"/> (the bank's for its own letters in «بایگانی مکاتبات», the sender's for the scans of
/// incoming letters) with the number, date and attachments, the addressee, the subject, the body (numbered lines indented)
/// and the signature with its copies.
/// </summary>
public sealed record DemoLetter(string Organisation, string Number, string Date, string Attachments, string From, IReadOnlyList<string> To,
    string Subject, IReadOnlyList<string> Body, string SignedBy, string SignerTitle, IReadOnlyList<string> Copies)
{
    /// <summary>The letter as a PDF file, made at <paramref name="made"/> (now when not given), as <see cref="DemoPaper.ToPdf"/>.</summary>
    public byte[] ToPdf(DateTime? made = null)
    {
        var doc = new PdfDocument { Title = Subject, Author = Organisation, Subject = "نامهٔ اداری", Keywords = Number, CreatedUtc = made ?? DateTime.UtcNow };
        var flow = new PdfFlow(doc, DemoPaper.Margin, bottomMargin: 58);
        var page = flow.Page;
        var top = flow.Y;
        page.Text("بسمه تعالی", flow.Left, top + PdfFont.Bold.AscentAt(11), flow.Width, PdfFont.Bold, 11, DemoPaper.Ink, TextAlign.Center);
        // the letterhead: the bank and the unit at the right, number, date and attachments at the left
        var head = top + 26;
        page.Text(Organisation, flow.Right - 260, head + PdfFont.Bold.AscentAt(15), 260, PdfFont.Bold, 15, DemoPaper.Accent);
        page.Text(From, flow.Right - 260, head + 24 + PdfFont.Regular.AscentAt(9.5f), 260, PdfFont.Regular, 9.5f, DemoPaper.Muted);
        string[] facts = [$"شماره: {Number}", $"تاریخ: {Date}", $"پیوست: {Attachments}"];
        for (var i = 0; i < facts.Length; i++)
            page.Text(facts[i], flow.Left, head + i * 16 + PdfFont.Regular.AscentAt(9.5f), 190, PdfFont.Regular, 9.5f, DemoPaper.Ink, TextAlign.Right);
        flow.Y = head + 56;
        page.Line(flow.Left, flow.Y, flow.Right, flow.Y, DemoPaper.Accent, 0.8f);
        flow.Space(18);

        foreach (var line in To) DemoPaper.Text(flow, line, 0, 1, PdfFont.Bold, 11);
        flow.Space(8);
        DemoPaper.Text(flow, "موضوع: " + Subject, 0, 10, PdfFont.Bold, 11);
        DemoPaper.Text(flow, "با سلام و احترام،", 0, 6);
        foreach (var raw in Body)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            DemoPaper.Text(flow, line, char.IsDigit(line[0]) ? DemoPaper.Indent : 0, char.IsDigit(line[0]) ? 3 : 7);
        }
        flow.Space(10);
        // the signature at the left, as Persian letters sign
        flow.Need(70);
        page = flow.Page;
        float Line(string text, PdfFont font, float size, PdfColor color, float y)
        {
            page.Text(text, flow.Left, y + font.AscentAt(size), 200, font, size, color, TextAlign.Center);
            return y + PdfFlow.LineHeight(font, size);
        }
        var sy = Line("با تجدید احترام", PdfFont.Regular, DemoPaper.Size, DemoPaper.Ink, flow.Y);
        sy = Line(SignedBy, PdfFont.Bold, 11, DemoPaper.Ink, sy + 6);
        sy = Line(SignerTitle, PdfFont.Regular, 9.5f, DemoPaper.Muted, sy);
        flow.Y = sy + 18;
        if (Copies.Count > 0)
        {
            DemoPaper.Text(flow, "رونوشت:", 0, 1, PdfFont.Bold, 9, DemoPaper.Muted);
            foreach (var c in Copies) DemoPaper.Text(flow, "- " + c, DemoPaper.Indent, 1, size: 9, color: DemoPaper.Muted);
        }
        flow.Footers((p, n, count) => DemoPaperParts.Foot(p, n, count, Number));
        return doc.ToArray();
    }
}

internal static class DemoPaperParts
{
    private static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    /// <summary>«صفحهٔ n از N» in the middle, the document's number at the right and that it is fictional at the left.</summary>
    public static void Foot(PdfPage page, int n, int count, string number)
    {
        var y = page.Height - 28;
        var width = page.Width - 2 * DemoPaper.Margin;
        page.Line(DemoPaper.Margin, y - 12, page.Width - DemoPaper.Margin, y - 12, DemoPaper.Rule, 0.5f);
        page.Text($"صفحهٔ {Fa(n)} از {Fa(count)}", DemoPaper.Margin, y, width, PdfFont.Regular, 8, DemoPaper.Muted, TextAlign.Center);
        page.Text(number, page.Width - DemoPaper.Margin - 150, y, 150, PdfFont.Regular, 8, DemoPaper.Muted);
        page.Text(DemoPaper.Fictional, DemoPaper.Margin, y, 150, PdfFont.Regular, 8, DemoPaper.Muted, TextAlign.Left);
    }
}
