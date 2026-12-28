using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Exceptions;
using UglyToad.PdfPig.Graphics.Operations.TextObjects;
using UglyToad.PdfPig.Graphics.Operations.TextShowing;
using RavalPdf = Raval.Core.Pdf.PdfDocument;

namespace Raval.Modules.Documents.Extraction;

/// <summary>
/// PDF text with PdfPig, rebuilt from glyph positions: glyphs → lines (baseline) → words (gaps) → logical order.
/// Persian PDFs usually carry glyphs in visual order (left to right), so a right-to-left line read naïvely comes out
/// reversed; every word is read back from visual to logical order (RTL runs reversed and brackets mirrored, digit
/// and Latin runs kept) and the words of a line are ordered by its direction (a simplified Unicode bidi algorithm).
/// Raval's own PDFs (<see cref="RavalPdf.Producer"/>) carry their text in logical order and are read as drawn instead
/// (<see cref="AsDrawn"/>), unless they do not look drawn that way. Also: Arabic presentation forms to letters, running
/// headers/footers dropped, two-column pages read column by column, larger single lines become headings, page numbers kept.
/// </summary>
internal static class PdfExtractor
{
    private sealed record PWord(string Text, char Cls, double X0, double X1);

    private sealed class PLine
    {
        public double Y;
        public double Size;
        public List<PWord> Words = [];
        public string Text = "";
        public bool Rtl;
        public double X0 => Words.Count == 0 ? 0 : Words.Min(w => w.X0);
        public double X1 => Words.Count == 0 ? 0 : Words.Max(w => w.X1);
        public int Chars => Words.Sum(w => w.Text.Length);
    }

    private sealed class PPage
    {
        public int Number;
        public bool HasImages;
        public bool Rtl;
        /// <summary>Read as drawn (<see cref="AsDrawn"/>): its lines keep the order they were drawn in, each piece drawn
        /// on a line one of its words, and neither direction nor columns apply.</summary>
        public bool AsDrawn;
        public List<PLine> Lines = [];
    }

    /// <summary>A glyph on the page; <see cref="Index"/> is its place in the content stream (ties of x keep that order).</summary>
    private readonly record struct Glyph(string Value, double X0, double X1, double Y, double Size, int Index);

    private const string Zwnj = "‌";

    /// <summary>Wider than any real page in points (A0 landscape is 3370, a PDF page at most 14400).</summary>
    private const double MaxPageWidth = 14_400;

    public static ExtractedText Extract(Stream s, int maxChars, CancellationToken ct)
    {
        var bytes = TextExtractor.ReadAll(s);
        PdfDocument pdf;
        try { pdf = PdfDocument.Open(bytes, new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true }); }
        catch (PdfDocumentEncryptedException e) { throw new ExtractionException("فایل PDF گذرواژه دارد و خوانده نمی‌شود.", e); }
        using (pdf)
        {
            string? title = null, producer = null;
            try { title = pdf.Information?.Title; } catch { /* broken info dictionary */ }
            try { producer = pdf.Information?.Producer; } catch { /* broken info dictionary */ }
            // a PDF of Raval's own is read as drawn, unless a page of it is not drawn as Raval draws; any other from positions
            var pages = (string.Equals(producer?.Trim(), RavalPdf.Producer, StringComparison.Ordinal) ? Read(pdf, AsDrawn, maxChars, ct) : null)
                        ?? Read(pdf, ReadPage, maxChars, ct)!;
            var chars = pages.Sum(p => p.Lines.Sum(l => l.Chars));
            if (pages.Count > 0 && chars < 20 * pages.Count && pages.Any(p => p.HasImages))
            {
                var skipped = ExtractedText.Skipped("PDF تصویری (اسکن‌شده) است؛ متن‌خوانی (OCR) در نسخه‌های بعدی اضافه می‌شود.");
                skipped.Pages = pdf.NumberOfPages;
                return skipped;
            }
            var x = new ExtractedText(maxChars) { Pages = pdf.NumberOfPages, Title = string.IsNullOrWhiteSpace(title) ? null : DocText.CleanExtracted(title).Trim() };
            RemoveRunningLines(pages);
            foreach (var p in pages)
                if (!Emit(p, x)) break;
            return x;
        }
    }

    /// <summary>The pages read one way until more than <paramref name="maxChars"/> are read; null when a page cannot be read that way.</summary>
    private static List<PPage>? Read(PdfDocument pdf, Func<Page, PPage?> read, int maxChars, CancellationToken ct)
    {
        var pages = new List<PPage>();
        var chars = 0;
        foreach (var page in pdf.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            if (read(page) is not { } p) return null;
            pages.Add(p);
            chars += p.Lines.Sum(l => l.Chars);
            if (chars > maxChars) break;
        }
        return pages;
    }

    private static double SizeOf(Letter l) => l.PointSize > 0.5 ? l.PointSize : Math.Max(Math.Abs(l.BoundingBox.Height), 8);

    // ------------------------------------------------------------------------------------------ Raval's own PDFs

    /// <summary>
    /// A page of a PDF Raval made (<c>Core/Pdf</c>): each piece of a line is one text object (BT … ET) whose glyphs come in the
    /// order of the text, every code with its characters in the ToUnicode map, so its letters as drawn are the text as it
    /// was typed — «‌», brackets, «۱۲٫۵» and marks included, which the rebuild from positions misplaces. Pieces drawn one
    /// after another on one baseline (a table row's cells, a page head's two sides) make a line, and the lines keep the
    /// order they were drawn in. Null when the page is not drawn that way — text shown otherwise than by Tj, outside a text
    /// object or not upright, or right-to-left letters drawn from left to right (visual order) — so it is read from positions.
    /// </summary>
    private static PPage? AsDrawn(Page page)
    {
        var pp = new PPage { Number = page.Number, AsDrawn = true };
        try { pp.HasImages = page.NumberOfImages > 0; } catch { /* image parsing problems do not matter for text */ }
        var letters = page.Letters;
        if (letters.Count == 0) return pp;

        // the text object of each text-showing operation, in their order (a letter's TextSequence counts them from 1)
        var objectOf = new List<int>();
        int objects = 0, open = -1;
        foreach (var op in page.Operations)
            switch (op)
            {
                case BeginText: open = objects++; break;
                case EndText: open = -1; break;
                case ShowText: objectOf.Add(open); break;
                case ShowTextsWithPositioning or MoveToNextLineShowText or MoveToNextLineShowTextWithSpacing: return null;
            }
        var pieces = new List<List<Letter>>();
        var last = -1;
        foreach (var l in letters)
        {
            var shown = l.TextSequence - 1;
            if (l.TextOrientation != TextOrientation.Horizontal || shown < 0 || shown >= objectOf.Count || objectOf[shown] < 0) return null;
            if (pieces.Count == 0 || objectOf[shown] != last) pieces.Add([]);
            last = objectOf[shown];
            pieces[^1].Add(l);
        }

        // right-to-left letters in the order of the text go from right to left; in visual order from left to right
        int leftward = 0, rightward = 0;
        foreach (var piece in pieces)
        {
            double? prev = null;
            foreach (var l in piece)
            {
                if (l.Value.Length == 0 || !char.IsLetter(l.Value[0]) || !DocText.IsRtl(l.Value[0])) continue;
                var at = l.StartBaseLine.X;
                if (prev is { } p)
                {
                    if (at < p - 0.01) leftward++;
                    else if (at > p + 0.01) rightward++;
                }
                prev = at;
            }
        }
        if (rightward > leftward) return null;

        var sizes = new List<List<double>>();
        foreach (var piece in pieces)
        {
            var text = DocText.CleanExtracted(string.Concat(piece.Select(l => l.Value))).Trim();
            if (text.Length == 0) continue;
            var y = Median(piece.Select(l => l.StartBaseLine.Y));
            var size = Median(piece.Select(SizeOf));
            var word = new PWord(text, Class(text), piece.Min(l => Math.Min(l.StartBaseLine.X, l.EndBaseLine.X)),
                piece.Max(l => Math.Max(l.StartBaseLine.X, l.EndBaseLine.X)));
            if (pp.Lines.Count > 0 && Math.Abs(pp.Lines[^1].Y - y) <= Math.Max(1.0, 0.45 * Math.Max(pp.Lines[^1].Size, size)))
            {
                pp.Lines[^1].Words.Add(word);
                sizes[^1].AddRange(piece.Select(SizeOf));
                continue;
            }
            pp.Lines.Add(new PLine { Y = y, Size = size, Words = [word] });
            sizes.Add([.. piece.Select(SizeOf)]);
        }
        for (var i = 0; i < pp.Lines.Count; i++)
        {
            var line = pp.Lines[i];
            line.Size = Median(sizes[i]);
            line.Text = string.Join(' ', line.Words.Select(w => w.Text));
        }
        return pp;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    // ------------------------------------------------------------------------------------------ page → lines

    private static PPage ReadPage(Page page)
    {
        var pp = new PPage { Number = page.Number };
        try { pp.HasImages = page.NumberOfImages > 0; } catch { /* image parsing problems do not matter for text */ }
        var letters = page.Letters;
        if (letters.Count == 0) return pp;

        // the dominant text direction of the page (landscape pages often carry rotated text): unit vector u along
        // the baseline, v perpendicular to it; coordinates are projected so lines are rows of constant y
        var dominant = letters.GroupBy(l => l.TextOrientation).OrderByDescending(g => g.Count()).First().Key;
        double ux = 0, uy = 0;
        foreach (var l in letters)
            if (l.TextOrientation == dominant) { ux += l.EndBaseLine.X - l.StartBaseLine.X; uy += l.EndBaseLine.Y - l.StartBaseLine.Y; }
        var len = Math.Sqrt(ux * ux + uy * uy);
        if (len < 1e-6) (ux, uy, len) = (1, 0, 1);
        ux /= len; uy /= len;
        double vx = -uy, vy = ux;

        var glyphs = new List<Glyph>(letters.Count);
        foreach (var l in letters)
        {
            if (l.TextOrientation != dominant || string.IsNullOrEmpty(l.Value)) continue;
            var x0 = l.StartBaseLine.X * ux + l.StartBaseLine.Y * uy;
            var x1 = l.EndBaseLine.X * ux + l.EndBaseLine.Y * uy;
            if (x1 < x0) (x0, x1) = (x1, x0);
            var y = l.StartBaseLine.X * vx + l.StartBaseLine.Y * vy;
            glyphs.Add(new Glyph(l.Value, x0, Math.Max(x1, x0 + 0.01), y, SizeOf(l), glyphs.Count));
        }

        // lines: glyphs whose baselines are within a fraction of the font size
        glyphs.Sort((a, b) => b.Y.CompareTo(a.Y));
        var rows = new List<(double Y, double Size, List<Glyph> G)>();
        foreach (var g in glyphs)
        {
            if (rows.Count > 0)
            {
                var r = rows[^1];
                if (Math.Abs(r.Y - g.Y) <= Math.Max(1.0, 0.45 * Math.Max(r.Size, g.Size)))
                {
                    r.G.Add(g);
                    continue;
                }
            }
            rows.Add((g.Y, g.Size, [g]));
        }

        foreach (var (y, _, row) in rows)
        {
            // glyphs with ink in visual order (ties in content order: List.Sort is not stable); space glyphs take no part
            // in that order, they only say where words break (Separators)
            var ink = row.Where(g => !string.IsNullOrWhiteSpace(g.Value)).OrderBy(g => g.X0).ThenBy(g => g.Index).ToList();
            if (ink.Count == 0) continue;
            var size = ink.Select(g => g.Size).OrderBy(z => z).ElementAt(ink.Count / 2);
            var (breaks, joins) = Separators(row, ink, size);
            var line = new PLine { Y = y, Size = size };
            // words: split at space glyphs and at gaps wider than a tenth of the font size, measured from the right edge
            // of the ink so far (a mark drawn inside its letter is no gap)
            var word = new List<Glyph>();
            var right = double.NegativeInfinity;
            for (var i = 0; i < ink.Count; i++)
            {
                var g = ink[i];
                if (i > 0 && (breaks[i] || g.X0 - right > 0.12 * size))
                {
                    if (word.Count > 0) line.Words.Add(MakeWord(word));
                    word = [];
                    right = double.NegativeInfinity;
                }
                else if (joins[i] && word.Count > 0) word.Add(g with { Value = Zwnj, X1 = g.X0 });
                // combining marks drawn as separate glyphs (tanwin, shadda) would land on the wrong letter once reordered
                if (!g.Value.All(ch => char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.NonSpacingMark)) word.Add(g);
                right = Math.Max(right, g.X1);
            }
            if (word.Count > 0) line.Words.Add(MakeWord(word));
            if (line.Words.Count == 0) continue;
            pp.Lines.Add(line);
        }
        // direction by words: a Persian page reads its mixed lines right to left, an English page left to right
        var rtl = pp.Lines.Sum(l => l.Words.Count(w => w.Cls == 'R'));
        var ltr = pp.Lines.Sum(l => l.Words.Count(w => w.Cls == 'L'));
        pp.Rtl = rtl > 0 && rtl >= ltr;
        foreach (var l in pp.Lines) Finish(l, pp.Rtl);
        return pp;
    }

    /// <summary>
    /// What the space glyphs of a line mean, as flags on the glyph with ink that follows each: a word break, or — a
    /// space drawn without advance (the next letter starts where it starts) between two right-to-left letters — a
    /// zero-width non-joiner. Chromium (Skia) prints «‌» that way, so «می‌شود» stays one word instead of «م یشود».
    /// </summary>
    private static (bool[] Breaks, bool[] Joins) Separators(List<Glyph> row, List<Glyph> ink, double size)
    {
        var breaks = new bool[ink.Count];
        var joins = new bool[ink.Count];
        var tol = Math.Max(0.05, 0.02 * size);
        foreach (var b in row)
        {
            if (!string.IsNullOrWhiteSpace(b.Value)) continue;
            // the first glyph with ink that starts where the blank starts or after it
            int lo = 0, hi = ink.Count;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                if (ink[mid].X0 < b.X0 - tol) lo = mid + 1;
                else hi = mid;
            }
            if (lo == 0 || lo == ink.Count) continue; // before or after the ink of the line
            if (ink[lo].X0 - b.X0 <= tol && Rtl(ink[lo - 1]) && Rtl(ink[lo])) joins[lo] = true;
            else breaks[lo] = true;
        }
        return (breaks, joins);

        static bool Rtl(Glyph g) => g.Value.Length > 0 && DocText.IsRtl(g.Value[0]);
    }

    private static bool Direction(List<PWord> words, bool pageRtl)
    {
        var rtl = words.Count(w => w.Cls == 'R');
        var ltr = words.Count(w => w.Cls == 'L');
        if (rtl == 0 && ltr == 0) return pageRtl;
        return pageRtl ? rtl > 0 : rtl > ltr;
    }

    private static void Finish(PLine l, bool pageRtl)
    {
        l.Rtl = Direction(l.Words, pageRtl);
        l.Text = LineText(l.Words, l.Rtl);
    }

    // ------------------------------------------------------------------------------------------ visual → logical

    private static char Class(string unit)
    {
        foreach (var ch in unit)
        {
            if (DocText.IsRtl(ch)) return 'R';
            if (DocText.IsDigit(ch)) return 'N';
            if (char.IsLetter(ch)) return 'L';
        }
        return 'O';
    }

    /// <summary>A word from its glyphs in visual (left-to-right) order.</summary>
    private static PWord MakeWord(List<Glyph> glyphs)
    {
        var units = glyphs.Select(g => DocText.CleanExtracted(g.Value)).ToList();
        var cls = units.Select(Class).ToArray();
        int rtl = cls.Count(c => c == 'R'), ltr = cls.Count(c => c == 'L');
        string text;
        if (rtl == 0) text = string.Concat(units);
        else
        {
            // inside an RTL word, digit and Latin runs keep their order (with separators between two of them, «۱۴۰۲/۰۵»)
            var ltrUnit = new bool[units.Count];
            for (var i = 0; i < units.Count; i++)
                ltrUnit[i] = cls[i] is 'L' or 'N' ||
                             (cls[i] == 'O' && i > 0 && i < units.Count - 1 && cls[i - 1] is 'L' or 'N' && cls[i + 1] is 'L' or 'N');
            var runs = new List<(bool Ltr, List<string> U)>();
            for (var i = 0; i < units.Count; i++)
            {
                if (runs.Count == 0 || runs[^1].Ltr != ltrUnit[i]) runs.Add((ltrUnit[i], []));
                runs[^1].U.Add(units[i]);
            }
            var sb = new StringBuilder();
            for (var r = runs.Count - 1; r >= 0; r--)
            {
                var (isLtr, u) = runs[r];
                if (isLtr) foreach (var s in u) sb.Append(s);
                else
                    for (var i = u.Count - 1; i >= 0; i--)
                        sb.Append(u[i].Length == 1 ? DocText.Mirror(u[i][0]).ToString() : u[i]);
            }
            text = sb.ToString();
        }
        var c = rtl > 0 ? 'R' : ltr > 0 ? 'L' : cls.Contains('N') ? 'N' : 'O';
        return new PWord(text, c, glyphs[0].X0, glyphs[^1].X1);
    }

    /// <summary>Orders the words of a line (given left to right) for reading in the line's direction.</summary>
    private static string LineText(List<PWord> words, bool rtl)
    {
        if (words.Count == 0) return "";
        // resolved direction per word: numbers and neutrals follow the line unless they sit between two opposite words
        var strong = rtl ? 'R' : 'L';
        var weak = rtl ? 'L' : 'R';
        var res = new char[words.Count];
        for (var i = 0; i < words.Count; i++)
        {
            var c = words[i].Cls;
            if (c is 'R' or 'L') { res[i] = c; continue; }
            char? left = null, right = null;
            for (var j = i - 1; j >= 0; j--) if (words[j].Cls is 'R' or 'L') { left = words[j].Cls; break; }
            for (var j = i + 1; j < words.Count; j++) if (words[j].Cls is 'R' or 'L') { right = words[j].Cls; break; }
            // a number right after a Latin word belongs to it («Windows 10», «ISO 9001») even inside a Persian line
            res[i] = (left == weak && right == weak) || (rtl && c == 'N' && i > 0 && res[i - 1] == 'L') ? weak : strong;
        }
        var runs = new List<(char D, List<string> W)>();
        for (var i = 0; i < words.Count; i++)
        {
            if (runs.Count == 0 || runs[^1].D != res[i]) runs.Add((res[i], []));
            runs[^1].W.Add(words[i].Text);
        }
        var parts = new List<string>(words.Count);
        IEnumerable<(char D, List<string> W)> order = rtl ? Enumerable.Reverse(runs) : runs;
        foreach (var (d, w) in order)
        {
            if (d == 'R') for (var i = w.Count - 1; i >= 0; i--) parts.Add(w[i]);
            else parts.AddRange(w);
        }
        return string.Join(' ', parts);
    }

    // ------------------------------------------------------------------------------------------ running headers

    /// <summary>Drops lines repeated at the top or bottom of most pages (bank name, «صفحه ۳ از ۱۰», page numbers).</summary>
    private static void RemoveRunningLines(List<PPage> pages)
    {
        if (pages.Count < 3) return;
        static string Key(string t)
        {
            var sb = new StringBuilder();
            foreach (var ch in DocText.IndexNormalize(t)) sb.Append(char.IsDigit(ch) ? '#' : ch);
            return sb.ToString().Replace(" ", "");
        }
        var counts = new Dictionary<string, int>();
        var candidates = new List<(PPage Page, PLine Line, string Key)>();
        foreach (var p in pages)
        {
            if (p.Lines.Count < 3) continue;
            var ordered = p.Lines.OrderByDescending(l => l.Y).ToList();
            var edge = ordered.Take(2).Concat(ordered.TakeLast(2)).Distinct();
            var seen = new HashSet<string>();
            foreach (var l in edge)
            {
                var k = Key(l.Text);
                if (k.Length == 0 || k.Length > 120) continue;
                candidates.Add((p, l, k));
                if (seen.Add(k)) counts[k] = counts.GetValueOrDefault(k) + 1;
            }
        }
        var threshold = Math.Max(3, (int)Math.Ceiling(pages.Count * 0.5));
        foreach (var (p, l, k) in candidates)
            if (counts.GetValueOrDefault(k) >= threshold) p.Lines.Remove(l);
    }

    // ------------------------------------------------------------------------------------------ page → blocks

    private static bool Emit(PPage page, ExtractedText x)
    {
        if (page.Lines.Count == 0) return true;
        // a page read as drawn keeps that order; one rebuilt from positions is read from the top, column by column
        var lines = page.AsDrawn ? page.Lines : page.Lines.OrderByDescending(l => l.Y).ToList();
        var weighted = lines.SelectMany(l => Enumerable.Repeat(l.Size, Math.Max(1, l.Chars))).OrderBy(z => z).ToList();
        var body = weighted[weighted.Count / 2];
        if (page.AsDrawn) return Paragraphs(lines, body, page.Number, x);

        foreach (var sequence in Columns(lines, page.Rtl))
            if (!Paragraphs(sequence, body, page.Number, x)) return false;
        return true;
    }

    /// <summary>
    /// Reading sequences of a page. A two-column page has a vertical gutter that (almost) no line crosses; lines
    /// that cross it (titles) split the page into bands, and inside a band the first column (the right one on a
    /// right-to-left page) is read before the other.
    /// </summary>
    private static IEnumerable<List<PLine>> Columns(List<PLine> lines, bool rtl)
    {
        var gutter = FindGutter(lines);
        if (gutter is null)
        {
            yield return lines;
            yield break;
        }
        var (gl, gr) = gutter.Value;
        var mid = (gl + gr) / 2;
        var left = new List<PLine>();
        var right = new List<PLine>();
        List<PLine> First() => rtl ? right : left;
        List<PLine> Second() => rtl ? left : right;
        foreach (var l in lines)
        {
            if (l.Words.Any(w => w.X1 > gl && w.X0 < gr))
            {
                // a line that runs through the gutter (a title): the columns above it are read first
                if (First().Count > 0) yield return new List<PLine>(First());
                if (Second().Count > 0) yield return new List<PLine>(Second());
                left.Clear();
                right.Clear();
                yield return new List<PLine> { l };
                continue;
            }
            var lw = l.Words.Where(w => (w.X0 + w.X1) / 2 < mid).ToList();
            var rw = l.Words.Where(w => (w.X0 + w.X1) / 2 >= mid).ToList();
            if (lw.Count > 0) left.Add(Part(l, lw, rtl));
            if (rw.Count > 0) right.Add(Part(l, rw, rtl));
        }
        if (First().Count > 0) yield return new List<PLine>(First());
        if (Second().Count > 0) yield return new List<PLine>(Second());
    }

    private static PLine Part(PLine l, List<PWord> words, bool pageRtl)
    {
        if (words.Count == l.Words.Count) return l;
        var p = new PLine { Y = l.Y, Size = l.Size, Words = words, Rtl = Direction(words, pageRtl) };
        p.Text = LineText(words, p.Rtl);
        return p;
    }

    /// <summary>The widest vertical strip in the middle half of the text that at most 8% of the lines touch, if at
    /// least a quarter of the lines have text on both sides of it. Text wider than any page (a glyph drawn far off the
    /// page) has no columns: the work here is sized by that width.</summary>
    private static (double Left, double Right)? FindGutter(List<PLine> lines)
    {
        if (lines.Count < 6) return null;
        var x0 = lines.Min(l => l.X0);
        var x1 = lines.Max(l => l.X1);
        var width = x1 - x0;
        if (width is < 100 or > MaxPageWidth) return null;
        const double step = 2;
        var bins = (int)Math.Ceiling(width / step) + 1;
        var cover = new int[bins];
        foreach (var l in lines)
        {
            var touched = new bool[bins];
            foreach (var w in l.Words)
                for (var b = (int)((w.X0 - x0) / step); b <= (int)((w.X1 - x0) / step) && b < bins; b++) touched[b] = true;
            for (var b = 0; b < bins; b++) if (touched[b]) cover[b]++;
        }
        var limit = Math.Max(1, (int)(lines.Count * 0.08));
        int from = (int)(bins * 0.25), to = (int)(bins * 0.75);
        int bestStart = -1, bestLen = 0, runStart = -1;
        for (var b = from; b <= to + 1; b++)
        {
            var low = b <= to && cover[b] <= limit;
            if (low && runStart < 0) runStart = b;
            if (!low && runStart >= 0)
            {
                if (b - runStart > bestLen) { bestLen = b - runStart; bestStart = runStart; }
                runStart = -1;
            }
        }
        if (bestLen * step < 8) return null;
        var gl = x0 + bestStart * step;
        var gr = x0 + (bestStart + bestLen) * step;
        var both = lines.Count(l => l.Words.Any(w => w.X1 <= gl + step) && l.Words.Any(w => w.X0 >= gr - step));
        if (both < lines.Count * 0.25) return null;
        return (gl, gr);
    }

    /// <summary>Lines of one reading sequence → paragraphs (by vertical gaps, size changes and legal markers) and headings.</summary>
    private static bool Paragraphs(List<PLine> lines, double body, int page, ExtractedText x)
    {
        var para = new List<PLine>();
        bool Flush()
        {
            if (para.Count == 0) return true;
            var text = string.Join(' ', para.Select(l => l.Text));
            var size = para.Max(l => l.Size);
            var ok = true;
            if (para.Count <= 2 && size >= body * 1.15 && text.Length <= 150 && LegalStructure.Detect(text) is null or { Level: <= 3 })
                ok = x.Add(BlockKind.Heading, text, page, size >= body * 1.6 ? 1 : size >= body * 1.3 ? 2 : 3);
            else
            {
                var marker = LegalStructure.Detect(text);
                ok = x.Add(marker is { IsListItem: true } ? BlockKind.ListItem : BlockKind.Paragraph, text, page);
            }
            para.Clear();
            return ok;
        }
        PLine? prev = null;
        foreach (var l in lines)
        {
            if (prev is not null)
            {
                var gap = prev.Y - l.Y;
                var lineHeight = Math.Max(prev.Size, l.Size);
                var newPara = gap > 1.75 * lineHeight || gap < -0.5 * lineHeight ||
                              Math.Abs(l.Size - prev.Size) > 0.15 * Math.Max(prev.Size, 1) ||
                              LegalStructure.Detect(l.Text) is not null;
                if (newPara && !Flush()) return false;
            }
            para.Add(l);
            prev = l;
        }
        return Flush();
    }
}
