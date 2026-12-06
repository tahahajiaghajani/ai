using System.Buffers.Binary;
using HarfBuzzSharp;
using HbBuffer = HarfBuzzSharp.Buffer;
using HbFont = HarfBuzzSharp.Font;

namespace Raval.Core.Pdf;

/// <summary>One glyph HarfBuzz chose for a run of text: its id, the index (into the shaped string) of the first character it
/// draws, and its advance and offsets in font units.</summary>
internal readonly record struct ShapedGlyph(ushort Gid, int Cluster, int XAdvance, int XOffset, int YOffset);

/// <summary>
/// A TrueType font for PDF files: the bundled Vazirmatn (regular and bold, the web app's font: Persian and Latin), its
/// metrics, HarfBuzz shaping of a run of text (joining forms, ligatures, marks, mirrored brackets) and the subset of the
/// glyphs a document draws (<see cref="Subset"/>). Nothing is read from the operating system: the fonts are resources of
/// raval.exe, so a file looks the same on every server.
/// </summary>
public sealed class PdfFont
{
    private static readonly Lazy<PdfFont> RegularFont = new(() => Load("Vazirmatn-Regular", false));
    private static readonly Lazy<PdfFont> BoldFont = new(() => Load("Vazirmatn-Bold", true));

    /// <summary>Vazirmatn Regular.</summary>
    public static PdfFont Regular => RegularFont.Value;
    /// <summary>Vazirmatn Bold.</summary>
    public static PdfFont Bold => BoldFont.Value;

    private static readonly Language Persian = new("fa");

    public string PostScriptName { get; }
    public bool IsBold { get; }
    internal byte[] Data { get; }
    public int UnitsPerEm { get; }
    /// <summary>hhea ascender and descender (negative), font units.</summary>
    public int Ascent { get; }
    public int Descent { get; }
    public int CapHeight { get; }
    public (short XMin, short YMin, short XMax, short YMax) Box { get; }
    public int GlyphCount { get; }

    private readonly ushort[] _advances;
    private readonly HbFont _font;
    private readonly Lock _shaping = new();

    private PdfFont(string name, bool bold, byte[] data)
    {
        PostScriptName = name;
        IsBold = bold;
        Data = data;
        var tables = TrueType.Tables(data);
        var head = TrueType.Table(data, tables, "head");
        UnitsPerEm = BinaryPrimitives.ReadUInt16BigEndian(head[18..]);
        Box = (BinaryPrimitives.ReadInt16BigEndian(head[36..]), BinaryPrimitives.ReadInt16BigEndian(head[38..]),
            BinaryPrimitives.ReadInt16BigEndian(head[40..]), BinaryPrimitives.ReadInt16BigEndian(head[42..]));
        var hhea = TrueType.Table(data, tables, "hhea");
        Ascent = BinaryPrimitives.ReadInt16BigEndian(hhea[4..]);
        Descent = BinaryPrimitives.ReadInt16BigEndian(hhea[6..]);
        int metrics = BinaryPrimitives.ReadUInt16BigEndian(hhea[34..]);
        GlyphCount = BinaryPrimitives.ReadUInt16BigEndian(TrueType.Table(data, tables, "maxp")[4..]);
        var os2 = TrueType.Table(data, tables, "OS/2");
        CapHeight = BinaryPrimitives.ReadUInt16BigEndian(os2) >= 2 && os2.Length >= 90 ? BinaryPrimitives.ReadInt16BigEndian(os2[88..]) : Ascent;
        var hmtx = TrueType.Table(data, tables, "hmtx");
        _advances = new ushort[GlyphCount];
        ushort last = 0;
        for (var g = 0; g < GlyphCount; g++)
        {
            if (g < metrics) last = BinaryPrimitives.ReadUInt16BigEndian(hmtx[(4 * g)..]);
            _advances[g] = last;
        }
        // HarfBuzz keeps its own copy of the font (Duplicate): the face and font live as long as the process
        using var blob = new Blob(System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(data, 0), data.Length, MemoryMode.Duplicate);
        var face = new Face(blob, 0);
        face.MakeImmutable();
        _font = new HbFont(face);
        _font.SetFunctionsOpenType();
        _font.SetScale(UnitsPerEm, UnitsPerEm);
    }

    private static PdfFont Load(string name, bool bold)
    {
        var asm = typeof(PdfFont).Assembly;
        var resource = $"Raval.Resources.Fonts.{name}.ttf";
        using var s = asm.GetManifestResourceStream(resource) ?? throw new InvalidOperationException($"font {resource} is not built into raval.exe");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return new PdfFont(name, bold, ms.ToArray());
    }

    /// <summary>The glyph's own advance (hmtx), font units.</summary>
    public int Advance(ushort gid) => gid < _advances.Length ? _advances[gid] : 0;

    /// <summary>The glyph's width as the PDF states it (/W, thousandths of the size): where a viewer moves the pen after it.</summary>
    internal int PdfWidth(ushort gid) => (int)Math.Round(Advance(gid) * 1000.0 / UnitsPerEm);

    /// <summary>Points per font unit at a size.</summary>
    public float Scale(float size) => size / UnitsPerEm;

    /// <summary>The line's ascent and descent (positive) in points at a size.</summary>
    public float AscentAt(float size) => Ascent * Scale(size);
    public float DescentAt(float size) => -Descent * Scale(size);

    /// <summary>
    /// Shapes <paramref name="text"/>[<paramref name="start"/>, +<paramref name="length"/>) in one direction, the rest of the
    /// text as context (Arabic joining across the edges). The glyphs come in visual order (left to right) with the index of the
    /// first character each draws (clusters at character level: a mark keeps its own). Zero-width non-joiners stay glyphs, so
    /// the text a PDF reader extracts keeps them («شعبه‌ها»).
    /// </summary>
    internal ShapedGlyph[] Shape(string text, int start, int length, bool rtl)
    {
        if (length <= 0) return [];
        using var buffer = new HbBuffer();
        buffer.AddUtf16(text, start, length);
        buffer.GuessSegmentProperties();
        buffer.Direction = rtl ? Direction.RightToLeft : Direction.LeftToRight;
        buffer.Language = Persian;
        buffer.ClusterLevel = ClusterLevel.MonotoneCharacters;
        buffer.Flags = BufferFlags.PreserveDefaultIgnorables;
        // one HarfBuzz font per typeface, never shaped from two threads at once
        lock (_shaping) _font.Shape(buffer);
        var infos = buffer.GetGlyphInfoSpan();
        var positions = buffer.GetGlyphPositionSpan();
        var glyphs = new ShapedGlyph[infos.Length];
        for (var i = 0; i < infos.Length; i++)
            glyphs[i] = new ShapedGlyph((ushort)infos[i].Codepoint, (int)infos[i].Cluster, positions[i].XAdvance, positions[i].XOffset, positions[i].YOffset);
        return glyphs;
    }
}

/// <summary>Reading and subsetting TrueType font files (big-endian tables, glyf outlines).</summary>
internal static class TrueType
{
    public static uint Tag(string s) => (uint)(s[0] << 24 | s[1] << 16 | s[2] << 8 | s[3]);

    public static Dictionary<uint, (int Offset, int Length)> Tables(byte[] font)
    {
        int count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        var tables = new Dictionary<uint, (int, int)>();
        for (var i = 0; i < count; i++)
        {
            var rec = font.AsSpan(12 + 16 * i);
            tables[BinaryPrimitives.ReadUInt32BigEndian(rec)] = ((int)BinaryPrimitives.ReadUInt32BigEndian(rec[8..]), (int)BinaryPrimitives.ReadUInt32BigEndian(rec[12..]));
        }
        return tables;
    }

    public static ReadOnlySpan<byte> Table(byte[] font, Dictionary<uint, (int Offset, int Length)> tables, string tag) =>
        tables.TryGetValue(Tag(tag), out var t) ? font.AsSpan(t.Offset, t.Length) : throw new InvalidDataException($"the font has no {tag} table");

    // composite glyph flags
    private const int Arg1And2AreWords = 0x0001, MoreComponents = 0x0020, WeHaveAScale = 0x0008, WeHaveAnXAndYScale = 0x0040, WeHaveATwoByTwo = 0x0080;

    /// <summary>
    /// The font with only the outlines of <paramref name="used"/> (and the components they are built of): glyph ids stay as
    /// they are (the PDF maps its codes to them), the other glyphs are empty. Layout tables (GSUB, GPOS, GDEF), the
    /// character map and glyph names are left out — the PDF draws glyphs by id; hinting and the metrics stay.
    /// </summary>
    public static byte[] Subset(byte[] font, IEnumerable<ushort> used)
    {
        var tables = Tables(font);
        var head = Table(font, tables, "head");
        var longOffsets = BinaryPrimitives.ReadInt16BigEndian(head[50..]) == 1;
        int glyphCount = BinaryPrimitives.ReadUInt16BigEndian(Table(font, tables, "maxp")[4..]);
        var loca = Table(font, tables, "loca");
        var glyf = Table(font, tables, "glyf");
        var offsets = new int[glyphCount + 1];
        for (var g = 0; g <= glyphCount; g++)
            offsets[g] = longOffsets ? (int)BinaryPrimitives.ReadUInt32BigEndian(loca[(4 * g)..]) : 2 * BinaryPrimitives.ReadUInt16BigEndian(loca[(2 * g)..]);
        (int Start, int End) Range(int g) => (offsets[g], offsets[g + 1]);

        // the glyphs drawn, .notdef and every component of a composite glyph
        var keep = new SortedSet<int> { 0 };
        var todo = new Stack<int>(used.Where(g => g < glyphCount).Select(g => (int)g));
        while (todo.Count > 0)
        {
            var g = todo.Pop();
            if (!keep.Add(g) && g != 0) continue;
            var (s, e) = Range(g);
            if (e - s < 10 || BinaryPrimitives.ReadInt16BigEndian(glyf[s..]) >= 0) continue;
            var p = s + 10;
            while (true)
            {
                int flags = BinaryPrimitives.ReadUInt16BigEndian(glyf[p..]);
                int component = BinaryPrimitives.ReadUInt16BigEndian(glyf[(p + 2)..]);
                if (component < glyphCount && !keep.Contains(component)) todo.Push(component);
                p += 4 + ((flags & Arg1And2AreWords) != 0 ? 4 : 2);
                if ((flags & WeHaveAScale) != 0) p += 2;
                else if ((flags & WeHaveAnXAndYScale) != 0) p += 4;
                else if ((flags & WeHaveATwoByTwo) != 0) p += 8;
                if ((flags & MoreComponents) == 0) break;
            }
        }

        var newGlyf = new MemoryStream();
        var newLoca = new byte[4 * (glyphCount + 1)];
        for (var g = 0; g < glyphCount; g++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(newLoca.AsSpan(4 * g), (uint)newGlyf.Length);
            if (!keep.Contains(g)) continue;
            var (s, e) = Range(g);
            newGlyf.Write(glyf[s..e]);
            while (newGlyf.Length % 4 != 0) newGlyf.WriteByte(0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(newLoca.AsSpan(4 * glyphCount), (uint)newGlyf.Length);

        var newHead = head.ToArray();
        BinaryPrimitives.WriteInt16BigEndian(newHead.AsSpan(50), 1); // long loca offsets
        BinaryPrimitives.WriteUInt32BigEndian(newHead.AsSpan(8), 0); // checkSumAdjustment, set below
        // post version 3: no glyph names
        var post = Table(font, tables, "post")[..32].ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(post, 0x00030000);

        var output = new List<(uint Tag, byte[] Data)>
        {
            (Tag("head"), newHead), (Tag("loca"), newLoca), (Tag("glyf"), newGlyf.ToArray()), (Tag("post"), post),
        };
        foreach (var tag in new[] { "hhea", "maxp", "hmtx", "OS/2", "name", "cvt ", "fpgm", "prep", "gasp" })
            if (tables.TryGetValue(Tag(tag), out var t)) output.Add((Tag(tag), font.AsSpan(t.Offset, t.Length).ToArray()));
        return Write(BinaryPrimitives.ReadUInt32BigEndian(font), output);
    }

    private static byte[] Write(uint version, List<(uint Tag, byte[] Data)> tables)
    {
        tables.Sort((a, b) => a.Tag.CompareTo(b.Tag));
        var headerLength = 12 + 16 * tables.Count;
        var total = headerLength + tables.Sum(t => (t.Data.Length + 3) & ~3);
        var output = new byte[total];
        BinaryPrimitives.WriteUInt32BigEndian(output, version);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(4), (ushort)tables.Count);
        var selector = (int)Math.Floor(Math.Log2(tables.Count));
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(6), (ushort)(16 << selector));
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(8), (ushort)selector);
        BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(10), (ushort)(16 * tables.Count - (16 << selector)));
        var pos = headerLength;
        var headAt = -1;
        for (var i = 0; i < tables.Count; i++)
        {
            var (tag, data) = tables[i];
            if (tag == Tag("head")) headAt = pos;
            data.CopyTo(output, pos);
            var padded = (data.Length + 3) & ~3;
            var rec = output.AsSpan(12 + 16 * i);
            BinaryPrimitives.WriteUInt32BigEndian(rec, tag);
            BinaryPrimitives.WriteUInt32BigEndian(rec[4..], Checksum(output.AsSpan(pos, padded)));
            BinaryPrimitives.WriteUInt32BigEndian(rec[8..], (uint)pos);
            BinaryPrimitives.WriteUInt32BigEndian(rec[12..], (uint)data.Length);
            pos += padded;
        }
        if (headAt >= 0) BinaryPrimitives.WriteUInt32BigEndian(output.AsSpan(headAt + 8), 0xB1B0AFBA - Checksum(output));
        return output;
    }

    private static uint Checksum(ReadOnlySpan<byte> data)
    {
        uint sum = 0;
        var i = 0;
        for (; i + 3 < data.Length; i += 4) sum += BinaryPrimitives.ReadUInt32BigEndian(data[i..]);
        if (i < data.Length)
        {
            Span<byte> last = stackalloc byte[4];
            data[i..].CopyTo(last);
            sum += BinaryPrimitives.ReadUInt32BigEndian(last);
        }
        return sum;
    }
}
