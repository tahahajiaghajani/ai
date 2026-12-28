using System.Buffers.Binary;
using System.IO.Compression;

namespace Raval.Core.Pdf;

/// <summary>
/// An image a PDF can draw: a JPEG as it is (DCTDecode), a PNG decoded to 8-bit samples (FlateDecode) with its transparency as
/// a soft mask. Other formats (SVG, GIF, WebP) are not read: <see cref="TryRead(byte[])"/> answers null. What reading a file
/// costs the server follows the image it declares, never its compressed data (a small file of a huge stream of zeros, a
/// "decompression bomb", is inflated only as far as its picture needs), and stops at the limits the caller gives.
/// </summary>
public sealed class PdfImage
{
    /// <summary>The largest image read (pixels): a bigger one is not decoded.</summary>
    public const long MaxPixels = 40_000_000;
    /// <summary>The largest interlaced PNG decoded (pixels): its rows are complete only after its last pass, so it is held whole.</summary>
    public const long MaxInterlacedPixels = 16_000_000;
    /// <summary>The widest PNG decoded (pixels), as a JPEG's sides at most: it is decoded a row at a time.</summary>
    public const int MaxWidth = 65_535;
    /// <summary>The most picture data an image holds unless the caller says less (bytes): a JPEG's file, a PNG's compressed
    /// samples and mask.</summary>
    public const long MaxBytes = 64L * 1024 * 1024;

    private PdfImage(int width, int height, string colorSpace, string filter, byte[] data, byte[]? alpha, bool invertedCmyk = false)
    {
        Width = width;
        Height = height;
        ColorSpace = colorSpace;
        Filter = filter;
        Data = data;
        Alpha = alpha;
        InvertedCmyk = invertedCmyk;
    }

    public int Width { get; }
    public int Height { get; }
    internal string ColorSpace { get; }
    internal string Filter { get; }
    internal byte[] Data { get; }
    /// <summary>The soft mask's samples, compressed; null for an opaque image.</summary>
    internal byte[]? Alpha { get; }
    internal bool InvertedCmyk { get; }

    /// <summary>The bytes of picture data the image puts in a PDF: a JPEG's file, a PNG's compressed samples and mask.</summary>
    public long Bytes => Data.LongLength + (Alpha?.LongLength ?? 0);

    /// <summary>The pixels decoded to make the image: a PNG's (a JPEG is drawn as it is, not decoded).</summary>
    public long DecodedPixels => Filter == "DCTDecode" ? 0 : (long)Width * Height;

    /// <summary>The image of a JPEG or PNG file, or null when the bytes are neither (or are damaged, or too large).</summary>
    public static PdfImage? TryRead(byte[]? data) => TryRead(data, MaxPixels, MaxBytes);

    /// <summary>
    /// The image of a JPEG or PNG file, or null when the bytes are neither, are damaged or are too large: a PNG of more than
    /// <paramref name="maxPixels"/> pixels (it is decoded; a JPEG is not, and is held to <see cref="MaxPixels"/>), or an image
    /// whose picture data would pass <paramref name="maxBytes"/> (<see cref="Bytes"/>; a PNG stops decoding when it does).
    /// </summary>
    public static PdfImage? TryRead(byte[]? data, long maxPixels, long maxBytes)
    {
        if (data is null || data.Length < 16) return null;
        try
        {
            if (data[0] == 0xFF && data[1] == 0xD8) return data.LongLength <= maxBytes ? Jpeg(data) : null;
            if (data.AsSpan(0, 8).SequenceEqual(PngSignature)) return Png(data, maxPixels, maxBytes);
            return null;
        }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IndexOutOfRangeException or OverflowException or EndOfStreamException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------------------------------------ JPEG
    private static PdfImage? Jpeg(byte[] data)
    {
        var p = 2;
        var adobeTransform = -1;
        while (p + 4 <= data.Length)
        {
            if (data[p] != 0xFF) return null;
            var marker = data[p + 1];
            if (marker == 0xFF) { p++; continue; }
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) { p += 2; continue; }
            int length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 2));
            if (length < 2 || p + 2 + length > data.Length) return null;
            if (marker == 0xEE && length >= 14 && data.AsSpan(p + 4, 5).SequenceEqual("Adobe"u8)) adobeTransform = data[p + 15];
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                int height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 5));
                int width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(p + 7));
                int components = data[p + 9];
                if (width == 0 || height == 0 || (long)width * height > MaxPixels) return null;
                var space = components switch { 1 => "DeviceGray", 3 => "DeviceRGB", 4 => "DeviceCMYK", _ => null };
                if (space is null) return null;
                // Adobe's CMYK JPEGs store inverted samples
                return new PdfImage(width, height, space, "DCTDecode", data, null, components == 4 && adobeTransform >= 0);
            }
            if (marker == 0xDA) return null;
            p += 2 + length;
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------------ PNG
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>Adam7's seven passes: first column and row, steps.</summary>
    private static readonly (int X, int Y, int DX, int DY)[] Adam7 = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    /// <summary>
    /// A PNG decoded to 8-bit samples. Its compressed data is inflated a row at a time — the row's filter byte, then its
    /// bytes — and never past the rows the image it declares has (each of Adam7's passes counted): whatever follows is never
    /// inflated, as libpng and the browsers ignore it. The rows of an image that is not interlaced go straight into the
    /// PDF's compressed streams, so no uncompressed picture of it is held; an interlaced one is held whole and may be
    /// smaller (<see cref="MaxInterlacedPixels"/>). Decoding stops when its compressed data passes <paramref name="maxBytes"/>.
    /// </summary>
    private static PdfImage? Png(byte[] data, long maxPixels, long maxBytes)
    {
        int width = 0, height = 0, depth = 0, type = -1, interlace = 0;
        byte[]? palette = null, transparency = null;
        using var idat = new MemoryStream(data.Length);    // the compressed image data: at most the file
        var p = 8;
        while (p + 12 <= data.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
            if (length < 0 || (long)p + 12 + length > data.Length) return null;
            var kind = data.AsSpan(p + 4, 4);
            var chunk = data.AsSpan(p + 8, length);
            if (kind.SequenceEqual("IHDR"u8))
            {
                if (length < 13) return null;
                width = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk);
                height = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
                depth = chunk[8];
                type = chunk[9];
                interlace = chunk[12];
            }
            else if (kind.SequenceEqual("PLTE"u8)) palette = chunk.ToArray();
            else if (kind.SequenceEqual("tRNS"u8)) transparency = chunk.ToArray();
            else if (kind.SequenceEqual("IDAT"u8)) idat.Write(chunk);
            else if (kind.SequenceEqual("IEND"u8)) break;
            p += 12 + length;
        }
        var pixels = (long)width * height;
        if (width <= 0 || height <= 0 || width > MaxWidth || pixels > Math.Min(maxPixels, interlace == 1 ? MaxInterlacedPixels : MaxPixels)) return null;
        var channels = type switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0 || interlace is not (0 or 1) || depth is not (1 or 2 or 4 or 8 or 16)
            || type == 3 && (palette is null || depth == 16) || type is 2 or 4 or 6 && depth < 8) return null;
        var bits = channels * depth;
        var pixelBytes = Math.Max(1, bits / 8);
        var gray = type is 0 or 4;
        var samples = gray ? 1 : 3;
        // only an alpha channel or a tRNS chunk makes a pixel transparent: without either no mask is made
        var masked = type is 4 or 6 || transparency is not null;
        var transparent = false;

        int Sample(byte[] row, int x, int c)
        {
            switch (depth)
            {
                case 8: return row[x * channels + c];
                case 16: return row[2 * (x * channels + c)];
                default:
                    var bit = (x * channels + c) * depth;
                    var v = (row[bit >> 3] >> (8 - depth - (bit & 7))) & ((1 << depth) - 1);
                    return type == 3 ? v : v * 255 / ((1 << depth) - 1);
            }
        }
        int Key(int c) => transparency is null || transparency.Length < 2 * (c + 1) ? -1
            : depth == 16 ? transparency[2 * c] : depth < 8 ? BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2 * c)) * 255 / ((1 << depth) - 1)
            : BinaryPrimitives.ReadUInt16BigEndian(transparency.AsSpan(2 * c)) & 0xFF;

        // pixel x of a row into the samples at «at» (and the mask, which exists whenever a pixel can be transparent)
        void Put(byte[] row, int x, byte[] color, byte[]? alpha, long at)
        {
            switch (type)
            {
                case 0:
                {
                    var v = Sample(row, x, 0);
                    color[at] = (byte)v;
                    if (transparency is not null && v == Key(0)) { alpha![at] = 0; transparent = true; }
                    break;
                }
                case 4:
                    color[at] = (byte)Sample(row, x, 0);
                    alpha![at] = (byte)Sample(row, x, 1);
                    if (alpha[at] < 255) transparent = true;
                    break;
                case 3:
                {
                    var i = Sample(row, x, 0);
                    if (3 * i + 2 >= palette!.Length) i = 0;
                    color[3 * at] = palette[3 * i];
                    color[3 * at + 1] = palette[3 * i + 1];
                    color[3 * at + 2] = palette[3 * i + 2];
                    if (transparency is not null && i < transparency.Length && transparency[i] < 255) { alpha![at] = transparency[i]; transparent = true; }
                    break;
                }
                default:
                {
                    int r = Sample(row, x, 0), g = Sample(row, x, 1), b = Sample(row, x, 2);
                    color[3 * at] = (byte)r;
                    color[3 * at + 1] = (byte)g;
                    color[3 * at + 2] = (byte)b;
                    if (type == 6) { alpha![at] = (byte)Sample(row, x, 3); if (alpha[at] < 255) transparent = true; }
                    else if (transparency is not null && r == Key(0) && g == Key(1) && b == Key(2)) { alpha![at] = 0; transparent = true; }
                    break;
                }
            }
        }

        idat.Position = 0;
        using var inflated = new ZLibStream(idat, CompressionMode.Decompress);
        using var colorOut = new Deflated();
        using var alphaOut = masked ? new Deflated() : null;
        // the mask counts once a pixel is transparent (an opaque one is left out)
        bool Over() => colorOut.Length + (transparent ? alphaOut!.Length : 0) > maxBytes;

        if (interlace == 0)
        {
            // row by row, each straight into the compressed samples
            var rowBytes = (int)(((long)width * bits + 7) / 8);
            var previous = new byte[rowBytes];
            var row = new byte[rowBytes];
            var colorRow = new byte[(long)width * samples];
            var alphaRow = masked ? new byte[width] : null;
            for (var y = 0; y < height; y++)
            {
                ReadRow(inflated, row, previous, pixelBytes);
                if (alphaRow is not null) Array.Fill(alphaRow, (byte)255);
                for (var x = 0; x < width; x++) Put(row, x, colorRow, alphaRow, x);
                colorOut.Write(colorRow);
                alphaOut?.Write(alphaRow);
                if (Over()) return null;
                (previous, row) = (row, previous);
            }
        }
        else
        {
            // Adam7: a pass fills every eighth, fourth or second pixel, so the picture is complete only after the last
            var color = new byte[pixels * samples];
            var alpha = masked ? new byte[pixels] : null;
            if (alpha is not null) Array.Fill(alpha, (byte)255);
            foreach (var (x0, y0, dx, dy) in Adam7)
            {
                var pw = (width - x0 + dx - 1) / dx;
                var ph = (height - y0 + dy - 1) / dy;
                if (pw <= 0 || ph <= 0) continue;
                var rowBytes = (int)(((long)pw * bits + 7) / 8);
                var previous = new byte[rowBytes];
                var row = new byte[rowBytes];
                for (var y = 0; y < ph; y++)
                {
                    ReadRow(inflated, row, previous, pixelBytes);
                    for (var x = 0; x < pw; x++) Put(row, x, color, alpha, (long)(y0 + y * dy) * width + x0 + x * dx);
                    (previous, row) = (row, previous);
                }
            }
            colorOut.Write(color);
            if (transparent) alphaOut!.Write(alpha);
            if (Over()) return null;
        }
        var samplesData = colorOut.ToArray();
        var mask = transparent ? alphaOut!.ToArray() : null;
        if (samplesData.LongLength + (mask?.LongLength ?? 0) > maxBytes) return null;
        return new PdfImage(width, height, gray ? "DeviceGray" : "DeviceRGB", "FlateDecode", samplesData, mask);
    }

    /// <summary>One row of a pass inflated — its filter's byte, then its bytes, as much as the row needs and no more — and its
    /// filter undone against the row before it.</summary>
    private static void ReadRow(Stream inflated, byte[] row, byte[] previous, int bpp)
    {
        var filter = inflated.ReadByte();
        if (filter < 0) throw new EndOfStreamException("the PNG's data ends early");
        inflated.ReadExactly(row);
        Unfilter((byte)filter, row, previous, bpp);
    }

    private static void Unfilter(byte filter, byte[] row, byte[] previous, int bpp)
    {
        switch (filter)
        {
            case 0: return;
            case 1: for (var i = bpp; i < row.Length; i++) row[i] += row[i - bpp]; return;
            case 2: for (var i = 0; i < row.Length; i++) row[i] += previous[i]; return;
            case 3: for (var i = 0; i < row.Length; i++) row[i] += (byte)(((i >= bpp ? row[i - bpp] : 0) + previous[i]) / 2); return;
            case 4:
                for (var i = 0; i < row.Length; i++)
                {
                    int a = i >= bpp ? row[i - bpp] : 0, b = previous[i], c = i >= bpp ? previous[i - bpp] : 0;
                    int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
                    row[i] += (byte)(pa <= pb && pa <= pc ? a : pb <= pc ? b : c);
                }
                return;
            default: throw new InvalidDataException($"PNG filter {filter} is not one of the five");
        }
    }

    /// <summary>Samples compressed as they come, as PDF's FlateDecode reads them (zlib), never held whole uncompressed.</summary>
    private sealed class Deflated : IDisposable
    {
        private readonly MemoryStream _out = new();
        private readonly ZLibStream _z;

        public Deflated() => _z = new ZLibStream(_out, CompressionLevel.Optimal, leaveOpen: true);

        /// <summary>The compressed bytes so far (the compressor may still hold a few).</summary>
        public long Length => _out.Length;

        public void Write(ReadOnlySpan<byte> bytes) => _z.Write(bytes);

        public byte[] ToArray()
        {
            _z.Dispose();
            return _out.ToArray();
        }

        public void Dispose()
        {
            _z.Dispose();
            _out.Dispose();
        }
    }
}
