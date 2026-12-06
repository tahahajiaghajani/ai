using System.Buffers.Binary;
using System.IO.Compression;

namespace Raval.Core.Pdf;

/// <summary>
/// An image a PDF can draw: a JPEG as it is (DCTDecode), a PNG decoded to 8-bit samples (FlateDecode) with its transparency as
/// a soft mask. Other formats (SVG, GIF, WebP) are not read: <see cref="TryRead"/> answers null.
/// </summary>
public sealed class PdfImage
{
    /// <summary>The largest image read (pixels): a bigger one is not decoded.</summary>
    public const long MaxPixels = 40_000_000;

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

    /// <summary>The image of a JPEG or PNG file, or null when the bytes are neither (or are damaged, or too large).</summary>
    public static PdfImage? TryRead(byte[]? data)
    {
        if (data is null || data.Length < 16) return null;
        try
        {
            if (data[0] == 0xFF && data[1] == 0xD8) return Jpeg(data);
            if (data.AsSpan(0, 8).SequenceEqual(PngSignature)) return Png(data);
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

    private static PdfImage? Png(byte[] data)
    {
        int width = 0, height = 0, depth = 0, type = -1, interlace = 0;
        byte[]? palette = null, transparency = null;
        using var idat = new MemoryStream();
        var p = 8;
        while (p + 12 <= data.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p));
            if (length < 0 || p + 12 + length > data.Length) return null;
            var kind = System.Text.Encoding.ASCII.GetString(data, p + 4, 4);
            var chunk = data.AsSpan(p + 8, length);
            switch (kind)
            {
                case "IHDR":
                    width = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk);
                    height = (int)BinaryPrimitives.ReadUInt32BigEndian(chunk[4..]);
                    depth = chunk[8];
                    type = chunk[9];
                    interlace = chunk[12];
                    break;
                case "PLTE": palette = chunk.ToArray(); break;
                case "tRNS": transparency = chunk.ToArray(); break;
                case "IDAT": idat.Write(chunk); break;
            }
            if (kind == "IEND") break;
            p += 12 + length;
        }
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels) return null;
        var channels = type switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (channels == 0 || depth is not (1 or 2 or 4 or 8 or 16) || type == 3 && (palette is null || depth == 16) || type is 2 or 4 or 6 && depth < 8) return null;
        var bits = channels * depth;
        var pixelBytes = Math.Max(1, bits / 8);

        byte[] raw;
        idat.Position = 0;
        using (var z = new ZLibStream(idat, CompressionMode.Decompress))
        using (var ms = new MemoryStream())
        {
            z.CopyTo(ms);
            raw = ms.ToArray();
        }

        var gray = type is 0 or 4;
        var color = new byte[(long)width * height * (gray ? 1 : 3)];
        var alpha = new byte[(long)width * height];
        Array.Fill(alpha, (byte)255);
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

        void Put(byte[] row, int x, int px, int py)
        {
            var at = (long)py * width + px;
            switch (type)
            {
                case 0:
                {
                    var v = Sample(row, x, 0);
                    color[at] = (byte)v;
                    if (transparency is not null && v == Key(0)) { alpha[at] = 0; transparent = true; }
                    break;
                }
                case 4:
                    color[at] = (byte)Sample(row, x, 0);
                    alpha[at] = (byte)Sample(row, x, 1);
                    if (alpha[at] < 255) transparent = true;
                    break;
                case 3:
                {
                    var i = Sample(row, x, 0);
                    if (3 * i + 2 >= palette!.Length) i = 0;
                    color[3 * at] = palette[3 * i];
                    color[3 * at + 1] = palette[3 * i + 1];
                    color[3 * at + 2] = palette[3 * i + 2];
                    if (transparency is not null && i < transparency.Length && transparency[i] < 255) { alpha[at] = transparency[i]; transparent = true; }
                    break;
                }
                default:
                {
                    int r = Sample(row, x, 0), g = Sample(row, x, 1), b = Sample(row, x, 2);
                    color[3 * at] = (byte)r;
                    color[3 * at + 1] = (byte)g;
                    color[3 * at + 2] = (byte)b;
                    if (type == 6) { alpha[at] = (byte)Sample(row, x, 3); if (alpha[at] < 255) transparent = true; }
                    else if (transparency is not null && r == Key(0) && g == Key(1) && b == Key(2)) { alpha[at] = 0; transparent = true; }
                    break;
                }
            }
        }

        var offset = 0;
        // Adam7's passes, or the whole image as one
        (int X, int Y, int DX, int DY)[] passes = interlace == 1
            ? [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)]
            : [(0, 0, 1, 1)];
        foreach (var (x0, y0, dx, dy) in passes)
        {
            var pw = (width - x0 + dx - 1) / dx;
            var ph = (height - y0 + dy - 1) / dy;
            if (pw <= 0 || ph <= 0) continue;
            var rowBytes = (int)(((long)pw * bits + 7) / 8);
            var previous = new byte[rowBytes];
            var row = new byte[rowBytes];
            for (var y = 0; y < ph; y++)
            {
                if (offset + 1 + rowBytes > raw.Length) throw new InvalidDataException("the PNG's data ends early");
                var filter = raw[offset];
                Array.Copy(raw, offset + 1, row, 0, rowBytes);
                offset += 1 + rowBytes;
                Unfilter(filter, row, previous, pixelBytes);
                for (var x = 0; x < pw; x++) Put(row, x, x0 + x * dx, y0 + y * dy);
                (previous, row) = (row, previous);
            }
        }
        return new PdfImage(width, height, gray ? "DeviceGray" : "DeviceRGB", "FlateDecode", PdfSyntax.Deflate(color), transparent ? PdfSyntax.Deflate(alpha) : null);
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
}
