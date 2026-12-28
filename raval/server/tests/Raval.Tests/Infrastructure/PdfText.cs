using System.Globalization;
using System.Text;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Infrastructure;

/// <summary>What a reader of a PDF the server made finds in it (PdfPig): its text as typed, the lines a label is on, the shapes
/// and the text of a colour.</summary>
internal static class PdfText
{
    /// <summary>A file's bytes are a PDF.</summary>
    public static void IsPdf(byte[] bytes) => Assert.Equal("%PDF-", Encoding.ASCII.GetString(bytes, 0, Math.Min(5, bytes.Length)));

    /// <summary>All the text of the file, page after page.</summary>
    public static string All(byte[] pdf)
    {
        using var doc = PdfReader.Open(pdf);
        return string.Join("\n", doc.GetPages().Select(p => p.Text));
    }

    /// <summary>The text of every line of the page with <paramref name="label"/> on it, its pieces in the order they are written
    /// (a table row: its cells, the first column's first).</summary>
    public static List<string> Lines(Page page, string label)
    {
        var letters = page.Letters;
        var text = new StringBuilder();
        var starts = new int[letters.Count];
        for (var i = 0; i < letters.Count; i++)
        {
            starts[i] = text.Length;
            text.Append(letters[i].Value);
        }
        var all = text.ToString();
        var lines = new List<string>();
        for (var at = all.IndexOf(label, StringComparison.Ordinal); at >= 0; at = all.IndexOf(label, at + label.Length, StringComparison.Ordinal))
        {
            var y = letters[Array.FindLastIndex(starts, s => s <= at)].StartBaseLine.Y;
            lines.Add(string.Concat(letters.Where(l => Math.Abs(l.StartBaseLine.Y - y) < 0.5).Select(l => l.Value)));
        }
        return lines;
    }

    /// <summary>The rectangles the page fills with a colour (<c>#rrggbb</c>).</summary>
    public static List<PdfRectangle> Filled(Page page, string hex)
    {
        double Part(int at) => int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var (r, g, b) = (Part(1), Part(3), Part(5));
        return page.Paths.Where(p => p.IsFilled && p.FillColor is { } c && Near(c.ToRGBValues(), (r, g, b)))
            .SelectMany(p => p).Select(s => s.GetDrawnRectangle()).OfType<PdfRectangle>().ToList();
    }

    /// <summary>The shapes (any outline) the page fills with a colour.</summary>
    public static int Shapes(Page page, string hex)
    {
        double Part(int at) => int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var (r, g, b) = (Part(1), Part(3), Part(5));
        return page.Paths.Count(p => p.IsFilled && p.FillColor is { } c && Near(c.ToRGBValues(), (r, g, b)));
    }

    /// <summary>The outlines (lines and shapes) the page strokes with a colour.</summary>
    public static int Stroked(Page page, string hex)
    {
        double Part(int at) => int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var (r, g, b) = (Part(1), Part(3), Part(5));
        return page.Paths.Count(p => p.IsStroked && p.StrokeColor is { } c && Near(c.ToRGBValues(), (r, g, b)));
    }

    /// <summary>The text the page writes in a colour, its letters in the order they are written.</summary>
    public static string Written(Page page, string hex)
    {
        double Part(int at) => int.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
        var (r, g, b) = (Part(1), Part(3), Part(5));
        return string.Concat(page.Letters.Where(l => l.Color is { } c && Near(c.ToRGBValues(), (r, g, b))).Select(l => l.Value));
    }

    private static bool Near((double R, double G, double B) a, (double R, double G, double B) b) =>
        Math.Abs(a.R - b.R) < 0.01 && Math.Abs(a.G - b.G) < 0.01 && Math.Abs(a.B - b.B) < 0.01;
}
