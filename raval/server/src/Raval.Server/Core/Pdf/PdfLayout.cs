using QRCoder;

namespace Raval.Core.Pdf;

/// <summary>
/// Content laid out down the pages of a document: a content box inside the margins, a cursor (<see cref="Y"/>), a header drawn
/// at the top of every page the flow opens, and page breaks where a block no longer fits.
/// </summary>
public sealed class PdfFlow
{
    private readonly Action<PdfFlow>? _header;
    private readonly bool _landscape;

    public PdfFlow(PdfDocument doc, float margin = 36, Action<PdfFlow>? header = null, float bottomMargin = 0, bool landscape = false)
    {
        Doc = doc;
        Margin = margin;
        BottomMargin = bottomMargin > 0 ? bottomMargin : margin;
        _header = header;
        _landscape = landscape;
        Page = null!;
        NewPage();
    }

    public PdfDocument Doc { get; }
    public PdfPage Page { get; private set; }
    public float Margin { get; }
    public float BottomMargin { get; }
    public float Left => Margin;
    public float Right => Page.Width - Margin;
    public float Top => Margin;
    public float Bottom => Page.Height - BottomMargin;
    public float Width => Right - Left;
    /// <summary>Where the next block goes (points from the top of the page).</summary>
    public float Y { get; set; }
    /// <summary>The cursor is where the page's content starts: nothing was drawn below its header yet.</summary>
    public bool AtTop { get; private set; }
    private float _contentTop;
    /// <summary>The height of the page's content box, below its header: the most that a block drawn whole on one page (a table's
    /// row) may take. A landscape page holds less than a portrait one.</summary>
    public float ContentHeight => Bottom - _contentTop;

    public void NewPage()
    {
        Page = _landscape ? Doc.AddPage(PdfDocument.A4Height, PdfDocument.A4Width) : Doc.AddPage();
        Y = Top;
        _header?.Invoke(this);
        _contentTop = Y;
        AtTop = true;
    }

    /// <summary>Opens a new page when <paramref name="height"/> does not fit below the cursor (never on a page still empty); true
    /// when it did.</summary>
    public bool Need(float height)
    {
        if (Y + height <= Bottom || Y <= _contentTop + 0.01f) return false;
        NewPage();
        return true;
    }

    public void Space(float height)
    {
        Y += height;
        AtTop = false;
    }

    /// <summary>The height of a line of text at a size (the font's ascent and descent, with a little air).</summary>
    public static float LineHeight(PdfFont font, float size) => (font.AscentAt(size) + font.DescentAt(size)) * 1.05f;

    /// <summary>A paragraph across the content box (or <paramref name="width"/> from the right edge), wrapped and broken across pages
    /// line by line.</summary>
    public void Paragraph(string? text, PdfFont font, float size, PdfColor color, TextAlign align = TextAlign.Right, TextDirection direction = TextDirection.Rtl,
        float? width = null, int maxLines = int.MaxValue)
    {
        var w = width ?? Width;
        var lh = LineHeight(font, size);
        foreach (var line in TextLayout.Lines(text, font, size, w, direction, maxLines))
        {
            Need(lh);
            var x = align switch { TextAlign.Left => Right - w, TextAlign.Center => Right - w + (w - line.Width) / 2, _ => Right - line.Width };
            Page.Text(line, x, Y + font.AscentAt(size) * 1.025f, color);
            Space(lh);
        }
    }

    /// <summary>Draws every page's footer once the document is complete (it knows the page count: «صفحهٔ ۲ از ۵»).</summary>
    public void Footers(Action<PdfPage, int, int> footer)
    {
        for (var i = 0; i < Doc.Pages.Count; i++) footer(Doc.Pages[i], i + 1, Doc.Pages.Count);
    }
}

/// <summary>A column of a <see cref="PdfTable"/>: its heading, its share of the width and how its cells align.</summary>
public sealed record PdfColumn(string Title, float Weight = 1, TextAlign Align = TextAlign.Right, TextDirection Direction = TextDirection.Auto);

/// <summary>A cell: its text (or image), and optionally its own background, weight and alignment.</summary>
public sealed record PdfCell(string? Text, PdfColor? Fill = null, bool Bold = false, TextAlign? Align = null, PdfImage? Image = null, float ImageHeight = 60,
    TextDirection? Direction = null)
{
    public static implicit operator PdfCell(string? text) => new(text);
}

/// <summary>The look of a table.</summary>
public sealed record PdfTableStyle
{
    public float FontSize { get; init; } = 9;
    public float Padding { get; init; } = 4;
    public PdfColor Text { get; init; } = PdfColor.Hex("#1f2937");
    public PdfColor HeaderText { get; init; } = PdfColor.Hex("#1f2937");
    public PdfColor HeaderFill { get; init; } = PdfColor.Hex("#eef2f7");
    public PdfColor Border { get; init; } = PdfColor.Hex("#d5dbe3");
    public PdfColor? Zebra { get; init; } = PdfColor.Hex("#f9fafb");
    /// <summary>The most lines a cell's text takes (the rest ends with «…»).</summary>
    public int MaxLines { get; init; } = 12;
}

/// <summary>
/// A table drawn right to left (its first column at the right edge), the heading repeated at the top of every page it runs
/// onto; cells wrap their text and a row grows to its tallest cell. A row is never split across pages, so it is never taller
/// than a page: a cell's text is cut («…») at the lines a page holds below the heading (<see cref="RowLines"/>) — whoever
/// must show a long text whole gives it its own paragraphs instead.
/// </summary>
public static class PdfTable
{
    /// <summary>The most lines of a cell's text (in the style's size) that a row holds and still fits a page of the flow below
    /// <paramref name="above"/> points (the heading repeated over it): fewer on a landscape page than on a portrait one.</summary>
    public static int RowLines(PdfFlow flow, PdfTableStyle style, float above = 0)
    {
        var lh = Math.Max(PdfFlow.LineHeight(PdfFont.Regular, style.FontSize), PdfFlow.LineHeight(PdfFont.Bold, style.FontSize));
        return Math.Max(1, (int)((flow.ContentHeight - above - 2 * style.Padding) / lh));
    }

    public static void Draw(PdfFlow flow, IReadOnlyList<PdfColumn> columns, IEnumerable<IReadOnlyList<PdfCell>> rows, PdfTableStyle? style = null,
        bool heading = true, IReadOnlyList<PdfCell>? footer = null)
    {
        if (columns.Count == 0) return;
        style ??= new PdfTableStyle();
        var total = columns.Sum(c => Math.Max(0.01f, c.Weight));
        var widths = columns.Select(c => flow.Width * Math.Max(0.01f, c.Weight) / total).ToArray();
        var headingRow = columns.Select(c => new PdfCell(c.Title, style.HeaderFill, true)).ToList();
        // a row fits a page under the heading repeated over it
        var above = heading ? Measure(headingRow, columns, widths, style).Height : 0;
        style = style with { MaxLines = Math.Min(style.MaxLines, RowLines(flow, style, above)) };

        float Height(IReadOnlyList<PdfCell> row) => Measure(row, columns, widths, style).Height;
        void Heading()
        {
            if (!heading) return;
            Row(flow, headingRow, columns, widths, style, style.HeaderText, null);
        }

        if (heading) flow.Need(Height(headingRow) + 18);
        Heading();
        var index = 0;
        foreach (var row in rows)
        {
            var h = Height(row);
            if (flow.Need(h)) Heading();
            Row(flow, row, columns, widths, style, style.Text, index % 2 == 1 ? style.Zebra : null);
            index++;
        }
        if (footer is not null)
        {
            if (flow.Need(Height(footer))) Heading();
            Row(flow, footer, columns, widths, style, style.Text, style.HeaderFill);
        }
    }

    private static (float Height, List<List<TextLine>> Lines) Measure(IReadOnlyList<PdfCell> row, IReadOnlyList<PdfColumn> columns, float[] widths, PdfTableStyle style)
    {
        var lines = new List<List<TextLine>>();
        var height = 0f;
        for (var i = 0; i < columns.Count; i++)
        {
            var cell = i < row.Count ? row[i] : new PdfCell("");
            var font = cell.Bold ? PdfFont.Bold : PdfFont.Regular;
            var inner = Math.Max(4, widths[i] - 2 * style.Padding);
            var cellLines = cell.Image is null || !string.IsNullOrEmpty(cell.Text)
                ? TextLayout.Lines(cell.Text, font, style.FontSize, inner, cell.Direction ?? columns[i].Direction, style.MaxLines)
                : [];
            lines.Add(cellLines);
            var h = cellLines.Count * PdfFlow.LineHeight(font, style.FontSize);
            if (cell.Image is { } image) h += ImageSize(image, inner, cell.ImageHeight).Height + (cellLines.Count > 0 ? 2 : 0);
            height = Math.Max(height, h);
        }
        return (height + 2 * style.Padding, lines);
    }

    private static (float Width, float Height) ImageSize(PdfImage image, float maxWidth, float maxHeight)
    {
        var scale = Math.Min(maxWidth / image.Width, maxHeight / image.Height);
        return (image.Width * scale, image.Height * scale);
    }

    private static void Row(PdfFlow flow, IReadOnlyList<PdfCell> row, IReadOnlyList<PdfColumn> columns, float[] widths, PdfTableStyle style, PdfColor text, PdfColor? fill)
    {
        var (height, lines) = Measure(row, columns, widths, style);
        var page = flow.Page;
        var right = flow.Right;
        var top = flow.Y;
        for (var i = 0; i < columns.Count; i++)
        {
            var cell = i < row.Count ? row[i] : new PdfCell("");
            var left = right - widths[i];
            if ((cell.Fill ?? fill) is { } f) page.FillRect(left, top, widths[i], height, f);
            page.StrokeRect(left, top, widths[i], height, style.Border, 0.5f);
            var font = cell.Bold ? PdfFont.Bold : PdfFont.Regular;
            var lh = PdfFlow.LineHeight(font, style.FontSize);
            var y = top + style.Padding;
            var inner = widths[i] - 2 * style.Padding;
            var align = cell.Align ?? columns[i].Align;
            foreach (var line in lines[i])
            {
                var x = align switch
                {
                    TextAlign.Left => left + style.Padding,
                    TextAlign.Center => left + style.Padding + (inner - line.Width) / 2,
                    _ => right - style.Padding - line.Width,
                };
                page.Text(line, x, y + font.AscentAt(style.FontSize) * 1.025f, text);
                y += lh;
            }
            if (cell.Image is { } image)
            {
                if (lines[i].Count > 0) y += 2;
                var (w, h) = ImageSize(image, inner, cell.ImageHeight);
                var x = align switch { TextAlign.Left => left + style.Padding, TextAlign.Center => left + (widths[i] - w) / 2, _ => right - style.Padding - w };
                page.Image(image, x, y, w, h);
            }
            right = left;
        }
        flow.Space(height);
    }
}

/// <summary>QR codes drawn as vector squares (sharp at every size, nothing to decode on the server).</summary>
public static class PdfQr
{
    /// <summary>The modules of a QR code of the text (error correction M), with its quiet zone: [row, column], true = dark.</summary>
    public static bool[,] Modules(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var matrix = data.ModuleMatrix;
        var n = matrix.Count;
        var modules = new bool[n, n];
        for (var r = 0; r < n; r++)
            for (var c = 0; c < n; c++) modules[r, c] = matrix[r][c];
        return modules;
    }

    /// <summary>Draws the QR code of the text in the square at (x, y) of side <paramref name="size"/>, on white.</summary>
    public static void Draw(PdfPage page, string text, float x, float y, float size)
    {
        var modules = Modules(text);
        var n = modules.GetLength(0);
        var cell = size / n;
        page.FillRect(x, y, size, size, PdfColor.White);
        var squares = new List<(float X, float Y, float W, float H)>();
        for (var r = 0; r < n; r++)
        {
            for (var c = 0; c < n;)
            {
                if (!modules[r, c]) { c++; continue; }
                var s = c;
                while (c < n && modules[r, c]) c++;
                squares.Add((x + s * cell, y + r * cell, (c - s) * cell, cell));
            }
        }
        page.FillRects(squares, PdfColor.Black);
    }
}
