using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Raval.Core.Persian;

namespace Raval.Core.Pdf;

/// <summary>An RGB colour.</summary>
public readonly record struct PdfColor(byte R, byte G, byte B)
{
    public static readonly PdfColor Black = new(0, 0, 0);
    public static readonly PdfColor White = new(255, 255, 255);

    /// <summary>A colour from «#1f4e8c» (or «#abc»).</summary>
    public static PdfColor Hex(string hex)
    {
        var h = hex.TrimStart('#');
        if (h.Length == 3) h = string.Concat(h.Select(c => $"{c}{c}"));
        if (h.Length != 6) throw new FormatException($"«{hex}» is not a colour");
        return new PdfColor(Convert.ToByte(h[..2], 16), Convert.ToByte(h[2..4], 16), Convert.ToByte(h[4..6], 16));
    }

    internal string Operands => $"{PdfSyntax.N(R / 255f)} {PdfSyntax.N(G / 255f)} {PdfSyntax.N(B / 255f)}";
}

/// <summary>Where a line of text sits in the box it is drawn in.</summary>
public enum TextAlign { Right, Left, Center }

/// <summary>Number formatting of PDF operands.</summary>
internal static class PdfSyntax
{
    public static string N(float v)
    {
        var r = MathF.Round(v, 3);
        return r == 0 ? "0" : r.ToString("0.###", CultureInfo.InvariantCulture);
    }

    /// <summary>A text string: UTF-16BE with its byte-order mark, as hex.</summary>
    public static string Text(string s)
    {
        var sb = new StringBuilder("<FEFF");
        foreach (var c in s) sb.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
        return sb.Append('>').ToString();
    }

    /// <summary>A name (/Name), characters outside the regular set as #xx.</summary>
    public static string Name(string s)
    {
        var sb = new StringBuilder("/");
        foreach (var b in Encoding.UTF8.GetBytes(s))
            sb.Append(b is > 0x20 and < 0x7F && "()<>[]{}/%#".IndexOf((char)b) < 0 ? ((char)b).ToString() : $"#{b:X2}");
        return sb.ToString();
    }

    /// <summary>A literal string of ASCII text (a link's address): backslashes and parentheses escaped.</summary>
    public static string Ascii(string s) =>
        "(" + new string(s.Where(c => c is >= ' ' and <= '~').ToArray()).Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)") + ")";

    public static byte[] Deflate(ReadOnlySpan<byte> data)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
        return ms.ToArray();
    }
}

/// <summary>
/// A PDF document written without a browser or Office: pages drawn with <see cref="PdfPage"/>, text in the bundled fonts
/// (embedded as subsets, every code with its characters in a ToUnicode map, so the text can be searched and copied),
/// images and links. Persian documents read right to left (<c>/Direction /R2L</c>, language fa-IR).
/// </summary>
public sealed class PdfDocument
{
    public const float A4Width = 595.28f, A4Height = 841.89f;

    /// <summary>The /Producer of every PDF written here. The documents' text extraction reads such a PDF in the order it was
    /// drawn (<c>Modules/Documents/Extraction/PdfExtractor.cs</c>), which <see cref="PdfPage.Text(TextLine, float, float, PdfColor)"/>
    /// makes the text's: a piece of a line is one text object (BT … ET) of Tj in the order of the text, upright.</summary>
    public const string Producer = "Raval";

    public string? Title { get; set; }
    public string? Author { get; set; }
    public string? Subject { get; set; }
    public string? Keywords { get; set; }
    public string Creator { get; set; } = "Raval";
    public bool RightToLeft { get; set; } = true;
    public string Language { get; set; } = "fa-IR";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    private readonly List<PdfPage> _pages = [];
    private readonly Dictionary<PdfFont, FontUse> _fonts = [];
    private readonly Dictionary<PdfImage, string> _images = [];
    private readonly SortedDictionary<int, string> _alphas = [];

    public IReadOnlyList<PdfPage> Pages => _pages;

    public PdfPage AddPage(float width = A4Width, float height = A4Height)
    {
        var page = new PdfPage(this, width, height);
        _pages.Add(page);
        return page;
    }

    internal FontUse Font(PdfFont font)
    {
        if (!_fonts.TryGetValue(font, out var use)) _fonts[font] = use = new FontUse(font, "F" + (_fonts.Count + 1));
        return use;
    }

    internal string Image(PdfImage image)
    {
        if (!_images.TryGetValue(image, out var name)) _images[image] = name = "Im" + (_images.Count + 1);
        return name;
    }

    /// <summary>The graphics state of a fill opacity (percent).</summary>
    internal string Alpha(int percent)
    {
        if (!_alphas.TryGetValue(percent, out var name)) _alphas[percent] = name = "GS" + percent;
        return name;
    }

    /// <summary>The finished file.</summary>
    public byte[] ToArray()
    {
        if (_pages.Count == 0) AddPage();
        var objects = new Dictionary<int, byte[]>();
        var next = 4; // 1 catalog, 2 page tree, 3 information
        int Reserve() => next++;

        var fontObjects = _fonts.Values.ToDictionary(f => f, _ => (Type0: Reserve(), Cid: Reserve(), Descriptor: Reserve(), File: Reserve(), Unicode: Reserve(), Map: Reserve()));
        var imageObjects = _images.Keys.ToDictionary(i => i, i => (Image: Reserve(), Mask: i.Alpha is null ? 0 : Reserve()));
        var alphaObjects = _alphas.Keys.ToDictionary(a => a, _ => Reserve());
        var pageObjects = _pages.Select(p => (Page: Reserve(), Content: Reserve(), Links: p.Links.Select(_ => Reserve()).ToList())).ToList();

        objects[1] = Ascii($"<< /Type /Catalog /Pages 2 0 R /Lang {PdfSyntax.Ascii(Language)} /ViewerPreferences << /DisplayDocTitle true{(RightToLeft ? " /Direction /R2L" : "")} >> >>");
        objects[2] = Ascii($"<< /Type /Pages /Kids [{string.Join(" ", pageObjects.Select(p => $"{p.Page} 0 R"))}] /Count {_pages.Count} >>");
        objects[3] = Ascii(Information());

        for (var i = 0; i < _pages.Count; i++)
        {
            var page = _pages[i];
            var (pageNo, contentNo, links) = pageObjects[i];
            var resources = new StringBuilder("<< /ProcSet [/PDF /Text /ImageB /ImageC]");
            if (page.Fonts.Count > 0)
                resources.Append(" /Font << ").AppendJoin(" ", _fonts.Values.Where(f => page.Fonts.Contains(f.Name)).Select(f => $"/{f.Name} {fontObjects[f].Type0} 0 R")).Append(" >>");
            if (page.Images.Count > 0)
                resources.Append(" /XObject << ").AppendJoin(" ", _images.Where(x => page.Images.Contains(x.Value)).Select(x => $"/{x.Value} {imageObjects[x.Key].Image} 0 R")).Append(" >>");
            if (page.States.Count > 0)
                resources.Append(" /ExtGState << ").AppendJoin(" ", _alphas.Where(a => page.States.Contains(a.Value)).Select(a => $"/{a.Value} {alphaObjects[a.Key]} 0 R")).Append(" >>");
            resources.Append(" >>");
            var annots = links.Count == 0 ? "" : $" /Annots [{string.Join(" ", links.Select(l => $"{l} 0 R"))}]";
            objects[pageNo] = Ascii($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {PdfSyntax.N(page.Width)} {PdfSyntax.N(page.Height)}] /Resources {resources}{annots} /Contents {contentNo} 0 R >>");
            objects[contentNo] = Stream("", Encoding.ASCII.GetBytes(page.Content.ToString()));
            for (var l = 0; l < links.Count; l++)
            {
                var (x1, y1, x2, y2, uri) = page.Links[l];
                objects[links[l]] = Ascii($"<< /Type /Annot /Subtype /Link /Rect [{PdfSyntax.N(x1)} {PdfSyntax.N(y1)} {PdfSyntax.N(x2)} {PdfSyntax.N(y2)}] /Border [0 0 0] /A << /S /URI /URI {PdfSyntax.Ascii(uri)} >> >>");
            }
        }

        foreach (var (use, no) in fontObjects) WriteFont(objects, use, no);
        foreach (var (image, no) in imageObjects)
        {
            var mask = no.Mask == 0 ? "" : $" /SMask {no.Mask} 0 R";
            var decode = image.ColorSpace == "DeviceCMYK" && image.InvertedCmyk ? " /Decode [1 0 1 0 1 0 1 0]" : "";
            objects[no.Image] = Stream($"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} /ColorSpace /{image.ColorSpace} /BitsPerComponent 8{decode} /Filter /{image.Filter}{mask}", image.Data, compress: false);
            if (image.Alpha is { } alpha)
                objects[no.Mask] = Stream($"/Type /XObject /Subtype /Image /Width {image.Width} /Height {image.Height} /ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /FlateDecode", alpha, compress: false);
        }
        foreach (var (percent, no) in alphaObjects)
            objects[no] = Ascii($"<< /Type /ExtGState /ca {PdfSyntax.N(percent / 100f)} /CA {PdfSyntax.N(percent / 100f)} >>");

        using var file = new MemoryStream();
        Write(file, "%PDF-1.7\n%âãÏÓ\n", latin1: true);
        var offsets = new long[next];
        for (var no = 1; no < next; no++)
        {
            offsets[no] = file.Position;
            Write(file, $"{no} 0 obj\n");
            file.Write(objects[no]);
            Write(file, "\nendobj\n");
        }
        var id = Convert.ToHexString(SHA256.HashData(file.ToArray())[..16]);
        var xref = file.Position;
        var table = new StringBuilder($"xref\n0 {next}\n0000000000 65535 f \n");
        for (var no = 1; no < next; no++) table.Append(offsets[no].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
        table.Append($"trailer\n<< /Size {next} /Root 1 0 R /Info 3 0 R /ID [<{id}> <{id}>] >>\nstartxref\n{xref}\n%%EOF\n");
        Write(file, table.ToString());
        return file.ToArray();
    }

    private string Information()
    {
        var tehran = Jalali.ToTehran(CreatedUtc);
        var offset = (int)Math.Round((tehran - CreatedUtc).TotalMinutes);
        var date = $"(D:{tehran.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)}{(offset >= 0 ? '+' : '-')}{Math.Abs(offset) / 60:00}'{Math.Abs(offset) % 60:00}')";
        var sb = new StringBuilder("<<");
        if (!string.IsNullOrEmpty(Title)) sb.Append(" /Title ").Append(PdfSyntax.Text(Title));
        if (!string.IsNullOrEmpty(Author)) sb.Append(" /Author ").Append(PdfSyntax.Text(Author));
        if (!string.IsNullOrEmpty(Subject)) sb.Append(" /Subject ").Append(PdfSyntax.Text(Subject));
        if (!string.IsNullOrEmpty(Keywords)) sb.Append(" /Keywords ").Append(PdfSyntax.Text(Keywords));
        sb.Append(" /Creator ").Append(PdfSyntax.Text(Creator)).Append(" /Producer ").Append(PdfSyntax.Text(Producer));
        sb.Append(" /CreationDate ").Append(date).Append(" /ModDate ").Append(date).Append(" >>");
        return sb.ToString();
    }

    /// <summary>
    /// A font as a Type 0 font over a TrueType CIDFont: its codes are numbered as the document uses them, each code one glyph
    /// with the characters it stands for (the same glyph drawn for two different texts, as a mirrored bracket or a shared
    /// form, gets two codes), the glyphs embedded as a subset, and the ToUnicode map giving every code its characters.
    /// </summary>
    private static void WriteFont(Dictionary<int, byte[]> objects, FontUse use, (int Type0, int Cid, int Descriptor, int File, int Unicode, int Map) no)
    {
        var font = use.Font;
        var codes = use.Codes;
        var gids = codes.Select(c => c.Gid).Distinct().Order().ToList();
        var tag = new string(SHA256.HashData(Encoding.ASCII.GetBytes(string.Join(",", gids))).Take(6).Select(b => (char)('A' + b % 26)).ToArray());
        var name = $"{tag}+{font.PostScriptName}";
        int K(int units) => (int)Math.Round(units * 1000.0 / font.UnitsPerEm);

        objects[no.Type0] = Ascii($"<< /Type /Font /Subtype /Type0 /BaseFont {PdfSyntax.Name(name)} /Encoding /Identity-H /DescendantFonts [{no.Cid} 0 R] /ToUnicode {no.Unicode} 0 R >>");
        var widths = new StringBuilder();
        for (var cid = 1; cid < codes.Count; cid++) widths.Append(font.PdfWidth(codes[cid].Gid)).Append(cid % 16 == 0 ? '\n' : ' ');
        objects[no.Cid] = Ascii($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont {PdfSyntax.Name(name)} /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> " +
            $"/FontDescriptor {no.Descriptor} 0 R /DW 0 /W [1 [{widths.ToString().TrimEnd()}]] /CIDToGIDMap {no.Map} 0 R >>");
        var box = font.Box;
        objects[no.Descriptor] = Ascii($"<< /Type /FontDescriptor /FontName {PdfSyntax.Name(name)} /Flags 4 /FontBBox [{K(box.XMin)} {K(box.YMin)} {K(box.XMax)} {K(box.YMax)}] " +
            $"/ItalicAngle 0 /Ascent {K(font.Ascent)} /Descent {K(font.Descent)} /CapHeight {K(font.CapHeight)} /StemV {(font.IsBold ? 140 : 80)} /FontFile2 {no.File} 0 R >>");
        var subset = TrueType.Subset(font.Data, gids);
        objects[no.File] = Stream($"/Length1 {subset.Length}", subset);
        var map = new byte[2 * codes.Count];
        for (var cid = 0; cid < codes.Count; cid++)
        {
            map[2 * cid] = (byte)(codes[cid].Gid >> 8);
            map[2 * cid + 1] = (byte)codes[cid].Gid;
        }
        objects[no.Map] = Stream("", map);
        objects[no.Unicode] = Stream("", Encoding.ASCII.GetBytes(ToUnicode(codes)));
    }

    private static string ToUnicode(List<(ushort Gid, string Text)> codes)
    {
        var sb = new StringBuilder("""
            /CIDInit /ProcSet findresource begin
            12 dict begin
            begincmap
            /CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def
            /CMapName /Adobe-Identity-UCS def
            /CMapType 2 def
            1 begincodespacerange
            <0000> <FFFF>
            endcodespacerange

            """);
        for (var start = 1; start < codes.Count; start += 100)
        {
            var count = Math.Min(100, codes.Count - start);
            sb.Append(count).Append(" beginbfchar\n");
            for (var cid = start; cid < start + count; cid++)
            {
                sb.Append('<').Append(cid.ToString("X4", CultureInfo.InvariantCulture)).Append("> <");
                foreach (var c in codes[cid].Text) sb.Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
                sb.Append(">\n");
            }
            sb.Append("endbfchar\n");
        }
        sb.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        return sb.ToString();
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s);

    private static byte[] Stream(string dictionary, byte[] data, bool compress = true)
    {
        var body = compress ? PdfSyntax.Deflate(data) : data;
        var head = Encoding.ASCII.GetBytes($"<< {(dictionary.Length > 0 ? dictionary + " " : "")}{(compress ? "/Filter /FlateDecode " : "")}/Length {body.Length} >>\nstream\n");
        var tail = Encoding.ASCII.GetBytes("\nendstream");
        var all = new byte[head.Length + body.Length + tail.Length];
        head.CopyTo(all, 0);
        body.CopyTo(all, head.Length);
        tail.CopyTo(all, head.Length + body.Length);
        return all;
    }

    private static void Write(Stream s, string text, bool latin1 = false) => s.Write(latin1 ? Encoding.Latin1.GetBytes(text) : Encoding.ASCII.GetBytes(text));
}

/// <summary>The codes a document uses of one font: each a glyph and the characters it stands for.</summary>
internal sealed class FontUse(PdfFont font, string name)
{
    public PdfFont Font { get; } = font;
    public string Name { get; } = name;
    /// <summary>By code: code 0 is .notdef.</summary>
    public List<(ushort Gid, string Text)> Codes { get; } = [(0, "")];
    private readonly Dictionary<(ushort, string), ushort> _codes = [];

    public ushort Code(ushort gid, string text)
    {
        if (_codes.TryGetValue((gid, text), out var code)) return code;
        if (Codes.Count > ushort.MaxValue) throw new InvalidOperationException("too many different glyphs for one PDF font");
        code = (ushort)Codes.Count;
        Codes.Add((gid, text));
        _codes[(gid, text)] = code;
        return code;
    }
}

/// <summary>
/// A page to draw on, in points with the origin at the top left corner (y grows downwards); the content stream turns it into
/// PDF's own coordinates.
/// </summary>
public sealed class PdfPage
{
    private readonly PdfDocument _doc;

    internal PdfPage(PdfDocument doc, float width, float height)
    {
        _doc = doc;
        Width = width;
        Height = height;
    }

    public float Width { get; }
    public float Height { get; }
    internal StringBuilder Content { get; } = new();
    internal HashSet<string> Fonts { get; } = [];
    internal HashSet<string> Images { get; } = [];
    internal HashSet<string> States { get; } = [];
    internal List<(float X1, float Y1, float X2, float Y2, string Uri)> Links { get; } = [];

    private float Y(float y) => Height - y;
    private static string N(float v) => PdfSyntax.N(v);

    public void FillRect(float x, float y, float w, float h, PdfColor color)
    {
        if (w <= 0 || h <= 0) return;
        Content.Append($"{color.Operands} rg {N(x)} {N(Y(y + h))} {N(w)} {N(h)} re f\n");
    }

    /// <summary>Rectangles filled as one shape (no seams between neighbours).</summary>
    public void FillRects(IEnumerable<(float X, float Y, float W, float H)> rects, PdfColor color)
    {
        var sb = new StringBuilder($"{color.Operands} rg");
        var any = false;
        foreach (var (x, y, w, h) in rects)
        {
            sb.Append($" {N(x)} {N(Y(y + h))} {N(w)} {N(h)} re");
            any = true;
        }
        if (any) Content.Append(sb).Append(" f\n");
    }

    public void StrokeRect(float x, float y, float w, float h, PdfColor color, float lineWidth = 0.5f) =>
        Content.Append($"{color.Operands} RG {N(lineWidth)} w [] 0 d {N(x)} {N(Y(y + h))} {N(w)} {N(h)} re S\n");

    public void Line(float x1, float y1, float x2, float y2, PdfColor color, float lineWidth = 0.5f, float dash = 0) =>
        Content.Append($"{color.Operands} RG {N(lineWidth)} w {(dash > 0 ? $"[{N(dash)} {N(dash)}]" : "[]")} 0 d {N(x1)} {N(Y(y1))} m {N(x2)} {N(Y(y2))} l S\n");

    public void Polyline(IReadOnlyList<(float X, float Y)> points, PdfColor color, float lineWidth = 1)
    {
        if (points.Count < 2) return;
        var sb = new StringBuilder($"{color.Operands} RG {N(lineWidth)} w [] 0 d 1 J 1 j {N(points[0].X)} {N(Y(points[0].Y))} m");
        for (var i = 1; i < points.Count; i++) sb.Append($" {N(points[i].X)} {N(Y(points[i].Y))} l");
        Content.Append(sb).Append(" S 0 J 0 j\n");
    }

    /// <summary>A filled polygon, at an opacity (1: opaque).</summary>
    public void FillPolygon(IReadOnlyList<(float X, float Y)> points, PdfColor color, float opacity = 1)
    {
        if (points.Count < 3) return;
        var sb = new StringBuilder("q ");
        if (opacity < 1)
        {
            var state = _doc.Alpha(Math.Clamp((int)Math.Round(opacity * 100), 0, 100));
            States.Add(state);
            sb.Append($"/{state} gs ");
        }
        sb.Append($"{color.Operands} rg {N(points[0].X)} {N(Y(points[0].Y))} m");
        for (var i = 1; i < points.Count; i++) sb.Append($" {N(points[i].X)} {N(Y(points[i].Y))} l");
        Content.Append(sb).Append(" h f Q\n");
    }

    public void FillCircle(float cx, float cy, float r, PdfColor color) => Sector(cx, cy, r, 0, 0, 360, color, null);

    /// <summary>A pie slice or (with an inner radius) a ring segment; angles in degrees, clockwise from twelve o'clock. An edge
    /// colour draws its outline (the gap between slices).</summary>
    public void Sector(float cx, float cy, float outer, float inner, float start, float sweep, PdfColor color, PdfColor? edge, float edgeWidth = 1)
    {
        if (sweep <= 0 || outer <= 0) return;
        sweep = Math.Min(sweep, 360);
        var sb = new StringBuilder($"{color.Operands} rg ");
        if (edge is { } e) sb.Append($"{e.Operands} RG {N(edgeWidth)} w [] 0 d ");
        (float X, float Y) At(float r, float deg)
        {
            var a = deg * MathF.PI / 180;
            return (cx + r * MathF.Sin(a), cy - r * MathF.Cos(a));
        }
        void Arc(float r, float from, float to)
        {
            // Bézier segments of at most 90 degrees, in either direction
            var segments = (int)Math.Ceiling(Math.Abs(to - from) / 90f);
            var step = (to - from) / segments;
            for (var s = 0; s < segments; s++)
            {
                var a0 = from + s * step;
                var a1 = a0 + step;
                var k = 4f / 3f * MathF.Tan(step * MathF.PI / 180 / 4) * r;
                var p0 = At(r, a0);
                var p3 = At(r, a1);
                var t0 = (MathF.Cos(a0 * MathF.PI / 180), MathF.Sin(a0 * MathF.PI / 180));
                var t1 = (MathF.Cos(a1 * MathF.PI / 180), MathF.Sin(a1 * MathF.PI / 180));
                var p1 = (p0.X + k * t0.Item1, p0.Y + k * t0.Item2);
                var p2 = (p3.X - k * t1.Item1, p3.Y - k * t1.Item2);
                sb.Append($"{N(p1.Item1)} {N(Y(p1.Item2))} {N(p2.Item1)} {N(Y(p2.Item2))} {N(p3.X)} {N(Y(p3.Y))} c ");
            }
        }
        var first = At(outer, start);
        if (inner > 0)
        {
            sb.Append($"{N(first.X)} {N(Y(first.Y))} m ");
            Arc(outer, start, start + sweep);
            var back = At(inner, start + sweep);
            sb.Append($"{N(back.X)} {N(Y(back.Y))} l ");
            Arc(inner, start + sweep, start);
        }
        else
        {
            if (sweep < 360) sb.Append($"{N(cx)} {N(Y(cy))} m {N(first.X)} {N(Y(first.Y))} l ");
            else sb.Append($"{N(first.X)} {N(Y(first.Y))} m ");
            Arc(outer, start, start + sweep);
        }
        sb.Append(edge is null ? "h f\n" : "h B\n");
        Content.Append(sb);
    }

    /// <summary>A laid-out line with its left edge at <paramref name="x"/> and its baseline at <paramref name="baseline"/>. The glyphs
    /// are written in the order of the text, each at its place.</summary>
    public void Text(TextLine line, float x, float baseline, PdfColor color)
    {
        if (line.Glyphs.Count == 0) return;
        var use = _doc.Font(line.Font);
        Fonts.Add(use.Name);
        var sb = new StringBuilder($"BT /{use.Name} {N(line.Size)} Tf {color.Operands} rg ");
        float penX = float.NaN, penY = float.NaN;
        var run = new StringBuilder();
        void Flush()
        {
            if (run.Length == 0) return;
            sb.Append('<').Append(run).Append("> Tj ");
            run.Clear();
        }
        foreach (var g in line.Glyphs)
        {
            var gx = x + g.X;
            var gy = Y(baseline) + g.Y;
            if (float.IsNaN(penX) || MathF.Abs(gx - penX) > 0.005f || MathF.Abs(gy - penY) > 0.005f)
            {
                Flush();
                sb.Append($"1 0 0 1 {N(gx)} {N(gy)} Tm ");
            }
            run.Append(use.Code(g.Gid, g.Text).ToString("X4", CultureInfo.InvariantCulture));
            penX = gx + line.Font.PdfWidth(g.Gid) * line.Size / 1000f;
            penY = gy;
        }
        Flush();
        Content.Append(sb).Append("ET\n");
    }

    /// <summary>One line of text in the box [x, x + width), aligned; returns the line drawn.</summary>
    public TextLine Text(string? text, float x, float baseline, float width, PdfFont font, float size, PdfColor color, TextAlign align = TextAlign.Right,
        TextDirection direction = TextDirection.Auto)
    {
        var line = TextLayout.Line(text, font, size, width, direction);
        Text(line, align switch { TextAlign.Left => x, TextAlign.Center => x + (width - line.Width) / 2, _ => x + width - line.Width }, baseline, color);
        return line;
    }

    public void Image(PdfImage image, float x, float y, float w, float h)
    {
        var name = _doc.Image(image);
        Images.Add(name);
        Content.Append($"q {N(w)} 0 0 {N(h)} {N(x)} {N(Y(y + h))} cm /{name} Do Q\n");
    }

    /// <summary>A link to an address over a box of the page.</summary>
    public void Link(float x, float y, float w, float h, string uri) => Links.Add((x, Y(y + h), x + w, Y(y), uri));
}
