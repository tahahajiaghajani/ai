namespace Raval.Core.Pdf;

/// <summary>A glyph of a laid-out line: its id, the characters of the text it stands for (empty for the second glyph of one
/// character), and where it sits: <c>X</c> from the line's left edge, <c>Y</c> above the baseline, in points.</summary>
internal readonly record struct LineGlyph(ushort Gid, string Text, float X, float Y);

/// <summary>
/// One line of shaped text, ready to draw: its glyphs in the order of the text (logical order: a PDF reader extracts the
/// text as it was typed, «گزارش فروش ۱۴۰۵»), each at its visual place, and its width.
/// </summary>
public sealed class TextLine
{
    internal TextLine(PdfFont font, float size, string text, float width, List<LineGlyph> glyphs)
    {
        Font = font;
        Size = size;
        Text = text;
        Width = width;
        Glyphs = glyphs;
    }

    public PdfFont Font { get; }
    public float Size { get; }
    /// <summary>The characters the line draws, in their order.</summary>
    public string Text { get; }
    public float Width { get; }
    internal List<LineGlyph> Glyphs { get; }

    public static TextLine Empty(PdfFont font, float size) => new(font, size, "", 0, []);
}

/// <summary>
/// Lays text out in lines: paragraphs (one per line break of the text), the bidirectional algorithm, HarfBuzz shaping of
/// each run, and line breaks at spaces (inside a word only when the word alone is wider than the line).
/// </summary>
public static class TextLayout
{
    private const char Ellipsis = '…';

    /// <summary>The lines of <paramref name="text"/> at most <paramref name="maxWidth"/> wide (no limit when 0 or less); with
    /// <paramref name="maxLines"/>, the last one kept ends with «…» when the text goes on.</summary>
    public static List<TextLine> Lines(string? text, PdfFont font, float size, float maxWidth, TextDirection direction = TextDirection.Auto, int maxLines = int.MaxValue)
    {
        maxLines = Math.Max(1, maxLines);
        var lines = new List<TextLine>();
        var normalized = (text ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ');
        foreach (var paragraph in normalized.Split('\n'))
        {
            Bidi.T[] types = [];
            byte[] levels = [];
            var p = 1;
            List<(int Start, int End)> ranges = [(0, 0)];
            if (paragraph.Length > 0)
            {
                types = Bidi.Types(paragraph, 0, paragraph.Length);
                p = Bidi.ParagraphLevel(types, direction);
                levels = Bidi.Levels(types, p);
                ranges = Break(paragraph, levels, font, size, maxWidth);
            }
            foreach (var (s, e) in ranges)
            {
                if (lines.Count == maxLines)
                {
                    // the text goes on past the lines kept: the last one says so
                    lines[^1] = Truncated(lines[^1].Text + Ellipsis, font, size, maxWidth, direction);
                    return lines;
                }
                lines.Add(paragraph.Length == 0 ? TextLine.Empty(font, size) : Build(paragraph, types, levels, s, e, p, font, size));
            }
        }
        if (lines.Count == 0) lines.Add(TextLine.Empty(font, size));
        return lines;
    }

    /// <summary>One line of the text (line breaks become spaces), cut with «…» to fit <paramref name="maxWidth"/> when it is wider
    /// (no limit when 0 or less).</summary>
    public static TextLine Line(string? text, PdfFont font, float size, float maxWidth = 0, TextDirection direction = TextDirection.Auto)
    {
        var one = (text ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
        var line = Shape(one, font, size, direction);
        return maxWidth <= 0 || line.Width <= maxWidth + 0.01f ? line : Truncated(one, font, size, maxWidth, direction);
    }

    /// <summary>The width of the text on one line, in points.</summary>
    public static float Width(string? text, PdfFont font, float size) => Line(text, font, size).Width;

    private static TextLine Shape(string text, PdfFont font, float size, TextDirection direction)
    {
        if (text.Length == 0) return TextLine.Empty(font, size);
        var types = Bidi.Types(text, 0, text.Length);
        var p = Bidi.ParagraphLevel(types, direction);
        return Build(text, types, Bidi.Levels(types, p), 0, text.Length, p, font, size);
    }

    /// <summary>The longest beginning of the text (whole characters, without the white space it ends with) that fits with «…».</summary>
    private static TextLine Truncated(string text, PdfFont font, float size, float maxWidth, TextDirection direction)
    {
        var body = text.EndsWith(Ellipsis) ? text[..^1] : text;
        var whole = Shape(body + Ellipsis, font, size, direction);
        if (maxWidth <= 0 || whole.Width <= maxWidth + 0.01f) return whole;
        // characters' widths: drop from the end until it fits
        var lo = 0;
        var hi = body.Length;
        TextLine? best = null;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            var cut = mid;
            if (cut > 0 && cut < body.Length && char.IsLowSurrogate(body[cut])) cut--;
            var candidate = Shape(body[..cut].TrimEnd() + Ellipsis, font, size, direction);
            if (candidate.Width <= maxWidth + 0.01f) { best = candidate; lo = mid + 1; }
            else hi = mid - 1;
        }
        return best ?? Shape(Ellipsis.ToString(), font, size, direction);
    }

    private static bool Space(char c) => c is ' ' or '​' or '　' or (>= ' ' and <= ' ');

    /// <summary>Line ranges of a paragraph: greedy, at spaces; a word wider than a line breaks between its characters.</summary>
    private static List<(int Start, int End)> Break(string text, byte[] levels, PdfFont font, float size, float maxWidth)
    {
        var n = text.Length;
        if (maxWidth <= 0) return [(0, n)];
        // each character's advance (a ligature's on its first character), from the paragraph shaped run by run
        var advance = new float[n];
        var starts = new bool[n + 1];
        var scale = font.Scale(size);
        for (var i = 0; i < n;)
        {
            var j = i;
            while (j < n && levels[j] == levels[i]) j++;
            foreach (var g in font.Shape(text, i, j - i, levels[i] % 2 == 1))
            {
                advance[g.Cluster] += g.XAdvance * scale;
                starts[g.Cluster] = true;
            }
            i = j;
        }
        starts[n] = true;
        var ranges = new List<(int, int)>();
        var start = 0;
        while (start < n)
        {
            var width = 0f;
            var lastBreak = -1;
            var end = n;
            for (var i = start; i < n; i++)
            {
                if (!Space(text[i]) && width + advance[i] > maxWidth + 0.01f && i > start)
                {
                    if (lastBreak >= start) end = lastBreak + 1;
                    else
                    {
                        // no space on the line: break inside the word, at a character's edge (never inside a ligature or before a mark)
                        end = i;
                        while (end > start + 1 && !starts[end]) end--;
                        if (!starts[end] || end <= start) { end = start + 1; while (end < n && !starts[end]) end++; }
                    }
                    break;
                }
                width += advance[i];
                if (Space(text[i])) lastBreak = i;
            }
            while (end < n && Space(text[end])) end++;
            ranges.Add((start, end));
            start = end;
        }
        if (ranges.Count == 0) ranges.Add((0, n));
        return ranges;
    }

    /// <summary>A line [start, end) of a paragraph: its trailing white space left out, its runs in visual order shaped, its glyphs
    /// kept in the order of the text.</summary>
    private static TextLine Build(string text, Bidi.T[] types, byte[] levels, int start, int end, int p, PdfFont font, float size)
    {
        while (end > start && Space(text[end - 1])) end--;
        if (end <= start) return TextLine.Empty(font, size);
        var scale = font.Scale(size);
        var placed = new List<(int Cluster, int Order, LineGlyph Glyph)>();
        var x = 0f;
        var order = 0;
        foreach (var run in Bidi.VisualRuns(types, levels, start, end, p))
        {
            var glyphs = font.Shape(text, run.Start, run.Length, run.Level % 2 == 1);
            // each cluster's characters: from its index to the next cluster of the run; its first glyph stands for them
            var clusters = glyphs.Select(g => g.Cluster).Distinct().Order().ToList();
            var named = new HashSet<int>();
            foreach (var g in glyphs)
            {
                var at = clusters.BinarySearch(g.Cluster);
                var next = at + 1 < clusters.Count ? clusters[at + 1] : run.Start + run.Length;
                var chars = named.Add(g.Cluster) ? text[g.Cluster..next] : "";
                placed.Add((g.Cluster, chars.Length > 0 ? 0 : 1 + order, new LineGlyph(g.Gid, chars, x + g.XOffset * scale, g.YOffset * scale)));
                x += g.XAdvance * scale;
                order++;
            }
        }
        var ordered = placed.OrderBy(g => g.Cluster).ThenBy(g => g.Order).Select(g => g.Glyph).ToList();
        return new TextLine(font, size, text[start..end], x, ordered);
    }
}
