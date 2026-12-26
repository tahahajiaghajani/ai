using Raval.Core.Pdf;

namespace Raval.Modules.Demo;

/// <summary>Sample files for the demo's uploads (a medical certificate, a resume, a policy …): small PDFs made on the server
/// (<see cref="Raval.Core.Pdf"/>, the bundled Vazirmatn), so the package carries real documents that open, print and index.</summary>
public static class DemoFiles
{
    public const string PdfType = "application/pdf";

    /// <summary>A one-page A4 PDF: the organisation's name, <paramref name="title"/> as the heading, then each paragraph, and
    /// a closing line saying it is fictional. Long text wraps and flows onto more pages.</summary>
    public static byte[] Pdf(string title, params string[] paragraphs)
    {
        var doc = new PdfDocument { Title = title, Author = DemoDirectory.OrganisationName, Subject = "نسخهٔ نمایشی" };
        var flow = new PdfFlow(doc, margin: 56);
        var muted = PdfColor.Hex("#6b7280");
        var ink = PdfColor.Hex("#111827");
        flow.Paragraph(DemoDirectory.OrganisationName, PdfFont.Bold, 11, muted);
        flow.Space(10);
        flow.Paragraph(title, PdfFont.Bold, 16, ink);
        flow.Space(14);
        foreach (var p in paragraphs)
        {
            flow.Paragraph(p, PdfFont.Regular, 11, ink);
            flow.Space(8);
        }
        flow.Space(18);
        flow.Paragraph("این سند ساختگی است و برای نسخهٔ نمایشی ساخته شده است.", PdfFont.Regular, 9, muted);
        return doc.ToArray();
    }
}
