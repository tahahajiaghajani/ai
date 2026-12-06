using System.Buffers.Binary;
using System.IO.Compression;
using Raval.Core.Pdf;

namespace Raval.Tests.Core;

/// <summary>
/// The images a PDF draws (Core/Pdf/PdfImage): every PNG colour type, depth, filter and Adam7 decoded to the samples it holds;
/// what reading one costs the server follows the image it declares, never its compressed data (a "decompression bomb" is
/// inflated only as far as its picture needs), a picture not interlaced is never held whole, and the caller's limits hold.
/// </summary>
public class PdfImageTests
{
    // ------------------------------------------------------------------------------------------------ a PNG encoder (tests only)

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    private static void Chunk(Stream s, string type, ReadOnlySpan<byte> data)
    {
        var head = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(head, (uint)data.Length);
        System.Text.Encoding.ASCII.GetBytes(type, head.AsSpan(4));
        s.Write(head);
        s.Write(data);
        var body = new byte[4 + data.Length];
        head.AsSpan(4).CopyTo(body);
        data.CopyTo(body.AsSpan(4));
        var crc = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(body));
        s.Write(crc);
    }

    private static readonly (int X, int Y, int DX, int DY)[] Adam7 = [(0, 0, 8, 8), (4, 0, 8, 8), (0, 4, 4, 8), (2, 0, 4, 4), (0, 2, 2, 4), (1, 0, 2, 2), (0, 1, 1, 2)];

    private static int Channels(int type) => type switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => throw new ArgumentOutOfRangeException(nameof(type)) };

    /// <summary>
    /// A PNG of the colour type and depth given, each pixel's samples from <paramref name="pixel"/> (in the depth's range),
    /// every row filtered by <paramref name="filter"/> (5: the five in turn, row after row), interlaced by Adam7 or not, its
    /// data split over several IDAT chunks.
    /// </summary>
    internal static byte[] Encode(int w, int h, int type, int depth, Func<int, int, int[]> pixel, int filter = 0, bool interlace = false,
        byte[]? palette = null, byte[]? trns = null, int idatChunks = 3)
    {
        var channels = Channels(type);
        var bits = channels * depth;
        var bpp = Math.Max(1, bits / 8);
        var raw = new MemoryStream();
        var rowNo = 0;
        foreach (var (x0, y0, dx, dy) in interlace ? Adam7 : [(0, 0, 1, 1)])
        {
            var pw = (w - x0 + dx - 1) / dx;
            var ph = (h - y0 + dy - 1) / dy;
            if (pw <= 0 || ph <= 0) continue;
            var rowBytes = (pw * bits + 7) / 8;
            var previous = new byte[rowBytes];
            for (var y = 0; y < ph; y++)
            {
                var row = new byte[rowBytes];
                for (var x = 0; x < pw; x++)
                {
                    var values = pixel(x0 + x * dx, y0 + y * dy);
                    for (var c = 0; c < channels; c++)
                    {
                        var v = values[c];
                        var at = (x * channels + c) * depth;
                        if (depth == 16) BinaryPrimitives.WriteUInt16BigEndian(row.AsSpan(at / 8), (ushort)v);
                        else if (depth == 8) row[at / 8] = (byte)v;
                        else row[at >> 3] |= (byte)(v << (8 - depth - (at & 7)));
                    }
                }
                var f = filter == 5 ? rowNo++ % 5 : filter;
                var line = new byte[rowBytes];
                for (var i = 0; i < rowBytes; i++)
                {
                    int a = i >= bpp ? row[i - bpp] : 0, b = previous[i], c = i >= bpp ? previous[i - bpp] : 0;
                    int pa = Math.Abs(b - c), pb = Math.Abs(a - c), pc = Math.Abs(a + b - 2 * c);
                    var predicted = f switch { 0 => 0, 1 => a, 2 => b, 3 => (a + b) / 2, _ => pa <= pb && pa <= pc ? a : pb <= pc ? b : c };
                    line[i] = (byte)(row[i] - predicted);
                }
                raw.WriteByte((byte)f);
                raw.Write(line);
                previous = row;
            }
        }
        byte[] compressed;
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw.ToArray());
            compressed = z.ToArray();
        }
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)h);
        ihdr[8] = (byte)depth;
        ihdr[9] = (byte)type;
        ihdr[12] = (byte)(interlace ? 1 : 0);
        Chunk(png, "IHDR", ihdr);
        if (palette is not null) Chunk(png, "PLTE", palette);
        if (trns is not null) Chunk(png, "tRNS", trns);
        var part = Math.Max(1, (compressed.Length + idatChunks - 1) / idatChunks);
        for (var at = 0; at < compressed.Length; at += part) Chunk(png, "IDAT", compressed.AsSpan(at, Math.Min(part, compressed.Length - at)));
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    /// <summary>A PNG of <paramref name="w"/>×<paramref name="h"/> RGBA pixels whose IDAT inflates to <paramref name="inflatedMb"/> MB
    /// of zeros, whatever the picture needs: the first rows are the image, the rest is never needed.</summary>
    internal static byte[] Bomb(int inflatedMb, int w = 1, int h = 1, bool interlace = false)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)h);
        ihdr[8] = 8;
        ihdr[9] = 6;
        ihdr[12] = (byte)(interlace ? 1 : 0);
        Chunk(png, "IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.SmallestSize, true))
            {
                var zeros = new byte[1 << 20];
                for (var i = 0; i < inflatedMb; i++) zs.Write(zeros);
            }
            Chunk(png, "IDAT", z.ToArray());
        }
        Chunk(png, "IEND", []);
        return png.ToArray();
    }

    private static byte[] Inflate(byte[] zlib)
    {
        using var z = new ZLibStream(new MemoryStream(zlib), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        z.CopyTo(ms);
        return ms.ToArray();
    }

    // ------------------------------------------------------------------------------------------------ decoding

    /// <summary>A sample of <paramref name="depth"/> bits as the PDF's 8-bit one (16 bits: its high byte; fewer: scaled).</summary>
    private static byte To8(int v, int depth) => depth switch { 16 => (byte)(v >> 8), 8 => (byte)v, _ => (byte)(v * 255 / ((1 << depth) - 1)) };

    /// <summary>A value of 0…<paramref name="max"/> spread over the range from a small number.</summary>
    private static int Spread(int n, int max) => (int)(unchecked((uint)n * 2654435761u) % (uint)(max + 1));

    /// <summary>A byte that does not compress: a hash of the pixel and channel.</summary>
    private static int Noise(int x, int y, int c)
    {
        var h = unchecked((uint)(x * 73856093) ^ (uint)(y * 19349663) ^ (uint)(c * 83492791));
        h ^= h >> 13;
        h = unchecked(h * 0x5bd1e995);
        h ^= h >> 15;
        return (int)(h & 255);
    }

    public static TheoryData<int, int, int, bool> Formats()
    {
        var data = new TheoryData<int, int, int, bool>();
        foreach (var interlace in new[] { false, true })
        {
            foreach (var depth in new[] { 1, 2, 4, 8, 16 }) data.Add(0, depth, 5, interlace);    // gray
            foreach (var depth in new[] { 8, 16 })
            {
                data.Add(2, depth, 5, interlace);                                              // RGB
                data.Add(4, depth, 5, interlace);                                              // gray and alpha
                data.Add(6, depth, 5, interlace);                                              // RGBA
            }
            foreach (var depth in new[] { 1, 2, 4, 8 }) data.Add(3, depth, 5, interlace);    // palette
            foreach (var filter in new[] { 0, 1, 2, 3, 4 }) data.Add(6, 8, filter, interlace);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void Every_png_format_decodes_to_its_samples(int type, int depth, int filter, bool interlace)
    {
        // 13×11: neither side a multiple of Adam7's eight, so its passes have rows of every length
        const int w = 13, h = 11;
        var max = (1 << depth) - 1;
        var paletteSize = type == 3 ? 1 << depth : 0;
        var palette = type == 3 ? Enumerable.Range(0, 3 * paletteSize).Select(i => (byte)(i * 37 + 11)).ToArray() : null;
        int[] Pixel(int x, int y) => type switch
        {
            0 => [Spread(x * 7 + y * 3, max)],
            3 => [(x + y * 5) % paletteSize],
            4 => [Spread(x * 11 + y, max), Spread(x + y * 13 + 1000, max)],
            2 => [Spread(x * 31 + y, max), Spread(x + y * 17 + 1000, max), Spread(x * y + 2000, max)],
            _ => [Spread(x * 31 + y, max), Spread(x + y * 17 + 1000, max), Spread(x * y + 2000, max), Spread(x * 3 + y * 29 + 3000, max)],
        };
        var image = PdfImage.TryRead(Encode(w, h, type, depth, Pixel, filter, interlace, palette));
        Assert.NotNull(image);
        Assert.Equal((w, h), (image.Width, image.Height));
        var gray = type is 0 or 4;
        Assert.Equal(gray ? "DeviceGray" : "DeviceRGB", image.ColorSpace);
        Assert.Equal("FlateDecode", image.Filter);
        var color = Inflate(image.Data);
        Assert.Equal(w * h * (gray ? 1 : 3), color.Length);
        var alpha = image.Alpha is null ? null : Inflate(image.Alpha);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var v = Pixel(x, y);
                var at = y * w + x;
                byte[] expected = type switch
                {
                    0 or 4 => [To8(v[0], depth)],
                    3 => [palette![3 * v[0]], palette[3 * v[0] + 1], palette[3 * v[0] + 2]],
                    _ => [To8(v[0], depth), To8(v[1], depth), To8(v[2], depth)],
                };
                Assert.True(expected.AsSpan().SequenceEqual(color.AsSpan(at * expected.Length, expected.Length)), $"pixel ({x}, {y})");
                if (type is 4 or 6) Assert.Equal(To8(v[type == 4 ? 1 : 3], depth), alpha![at]);
            }
        // only an alpha channel makes a mask here (no tRNS)
        Assert.Equal(type is 4 or 6, alpha is not null);
        Assert.Equal(image.Data.LongLength + (image.Alpha?.LongLength ?? 0), image.Bytes);
        Assert.Equal((long)w * h, image.DecodedPixels);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Transparency_chunks_make_the_mask(bool interlace)
    {
        // a palette with an alpha per entry: entries past the tRNS list are opaque
        var palette = Enumerable.Range(0, 12).Select(i => (byte)(i * 20)).ToArray();
        byte[] trns = [0, 128];
        var paletted = PdfImage.TryRead(Encode(5, 3, 3, 8, (x, y) => [(x + y) % 4], interlace: interlace, palette: palette, trns: trns))!;
        var expected = Enumerable.Range(0, 15).Select(at => (at % 5 + at / 5) % 4 is var i && i < trns.Length ? trns[i] : (byte)255).ToArray();
        Assert.Equal(expected, Inflate(paletted.Alpha!));
        Assert.Equal(Enumerable.Range(0, 15).SelectMany(at => palette.Skip(3 * ((at % 5 + at / 5) % 4)).Take(3)).ToArray(), Inflate(paletted.Data));

        // a gray key and an RGB key: the pixels of that value are transparent, the others opaque
        var keyed = PdfImage.TryRead(Encode(4, 2, 0, 8, (x, _) => [x * 60], interlace: interlace, trns: [0, 60]))!;
        Assert.Equal(new byte[] { 255, 0, 255, 255, 255, 0, 255, 255 }, Inflate(keyed.Alpha!));
        var rgbKey = PdfImage.TryRead(Encode(3, 1, 2, 8, (x, _) => [x, 7, 9], interlace: interlace, trns: [0, 1, 0, 7, 0, 9]))!;
        Assert.Equal(new byte[] { 255, 0, 255 }, Inflate(rgbKey.Alpha!));
        // a key no pixel has: no mask
        Assert.Null(PdfImage.TryRead(Encode(3, 1, 2, 8, (x, _) => [x, 7, 9], interlace: interlace, trns: [0, 200, 0, 7, 0, 9]))!.Alpha);
        // an alpha channel that is opaque everywhere: no mask
        Assert.Null(PdfImage.TryRead(Encode(3, 2, 6, 8, (x, y) => [x, y, 3, 255], interlace: interlace))!.Alpha);
    }

    [Fact]
    public void Damaged_or_unknown_pngs_are_not_read()
    {
        var good = Encode(4, 4, 2, 8, (x, y) => [x, y, 0]);
        Assert.NotNull(PdfImage.TryRead(good));
        // data that ends before the image does
        Assert.Null(PdfImage.TryRead(Encode(4, 4, 2, 8, (x, y) => [x, y, 0])[..^30]));
        var truncated = Encode(40, 40, 2, 8, (x, y) => [x * 6, y * 6, (x ^ y) * 3]);
        var idatAt = truncated.AsSpan().IndexOf("IDAT"u8) - 4;
        var shortened = (byte[])truncated.Clone();
        BinaryPrimitives.WriteUInt32BigEndian(shortened.AsSpan(idatAt), 20);   // the first IDAT claims 20 bytes: the rest reads as other chunks
        Assert.Null(PdfImage.TryRead(shortened));
        // a filter byte no PNG has
        Assert.Null(PdfImage.TryRead(Corrupt(Encode(4, 4, 2, 8, (x, y) => [x, y, 0], idatChunks: 1))));
        // an interlace method, colour type or depth PNG does not define
        foreach (var (at, value) in new[] { (28, (byte)2), (25, (byte)5), (24, (byte)3) })
        {
            var bad = (byte[])good.Clone();
            bad[at] = value;
            Assert.Null(PdfImage.TryRead(bad));
        }

        static byte[] Corrupt(byte[] png)
        {
            // re-encode the first row's filter byte as 7
            var copy = (byte[])png.Clone();
            var at = copy.AsSpan().IndexOf("IDAT"u8) - 4;
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(at));
            var raw = Inflate(copy.AsSpan(at + 8, length).ToArray());
            raw[0] = 7;
            using var z = new MemoryStream();
            using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw);
            using var png2 = new MemoryStream();
            png2.Write(copy.AsSpan(0, at));
            Chunk(png2, "IDAT", z.ToArray());
            Chunk(png2, "IEND", []);
            return png2.ToArray();
        }
    }

    // ------------------------------------------------------------------------------------------------ what it costs

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_png_is_inflated_only_as_far_as_the_image_it_declares(bool interlace)
    {
        // 128 MB of zeros behind a picture of one pixel: a file of about 127 KB
        var png = Bomb(128, interlace: interlace);
        Assert.InRange(png.Length, 100_000, 200_000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var image = PdfImage.TryRead(png);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.NotNull(image);
        Assert.Equal((1, 1), (image.Width, image.Height));
        Assert.Equal(new byte[] { 0, 0, 0 }, Inflate(image.Data));
        Assert.True(allocated < 4L << 20, $"a {png.Length / 1024} KB PNG of one pixel made the decoder allocate {allocated >> 20} MB");
    }

    [Fact]
    public void A_large_png_of_little_data_is_decoded_a_row_at_a_time()
    {
        // 4000×4000 RGBA of zeros: 64 MB of samples in a file of about 62 KB, never held whole
        var png = Bomb(64, 4000, 4000);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var image = PdfImage.TryRead(png);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.NotNull(image);
        Assert.Equal((4000, 4000), (image.Width, image.Height));
        Assert.Equal(16_000_000L, image.DecodedPixels);
        Assert.Equal(48_000_000, Inflate(image.Data).Length);
        Assert.True(allocated < 8L << 20, $"a {png.Length / 1024} KB PNG of 4000×4000 made the decoder allocate {allocated >> 20} MB");

        // interlaced, its rows are complete only after the last pass: it is held whole, and may be smaller
        Assert.NotNull(PdfImage.TryRead(Bomb(64, 4000, 4000, interlace: true)));
        Assert.Null(PdfImage.TryRead(Bomb(1, 5000, 4000, interlace: true)));
        // wider than a JPEG may be, or more pixels than any image: not read
        Assert.Null(PdfImage.TryRead(Bomb(1, 70_000, 1)));
        Assert.Null(PdfImage.TryRead(Bomb(1, 8000, 6000)));
    }

    [Fact]
    public void The_callers_limits_hold()
    {
        var png = Encode(100, 80, 6, 8, (x, y) => [x, y, (x * y) & 255, 200]);
        var image = PdfImage.TryRead(png)!;
        Assert.Equal(8000L, image.DecodedPixels);
        // too many pixels to decode, or more picture data than given: not read
        Assert.Null(PdfImage.TryRead(png, maxPixels: 7999, maxBytes: PdfImage.MaxBytes));
        Assert.NotNull(PdfImage.TryRead(png, maxPixels: 8000, maxBytes: image.Bytes));
        Assert.Null(PdfImage.TryRead(png, maxPixels: 8000, maxBytes: image.Bytes - 1));
        // a picture whose samples do not compress stops decoding once its data passes the limit
        var noise = Encode(600, 600, 2, 8, (x, y) => [Noise(x, y, 0), Noise(x, y, 1), Noise(x, y, 2)]);
        var allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
        Assert.Null(PdfImage.TryRead(noise, PdfImage.MaxPixels, maxBytes: 64 * 1024));
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - allocatedBefore < 4L << 20);
        Assert.True(PdfImage.TryRead(noise)!.Bytes > 64 * 1024);
        // a JPEG is drawn as it is: its file is its data
        var jpeg = Jpeg(640, 480);
        Assert.Equal((long)jpeg.Length, PdfImage.TryRead(jpeg)!.Bytes);
        Assert.Equal(0L, PdfImage.TryRead(jpeg)!.DecodedPixels);
        Assert.Null(PdfImage.TryRead(jpeg, PdfImage.MaxPixels, maxBytes: jpeg.Length - 1));
        Assert.NotNull(PdfImage.TryRead(jpeg, maxPixels: 1, maxBytes: jpeg.Length));
    }

    /// <summary>The head of a baseline JPEG (SOI, a frame of 3 components): what <see cref="PdfImage"/> reads of one.</summary>
    internal static byte[] Jpeg(int w, int h)
    {
        var sof = new byte[] { 0xFF, 0xC0, 0, 17, 8, (byte)(h >> 8), (byte)h, (byte)(w >> 8), (byte)w, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1 };
        return [0xFF, 0xD8, .. sof, 0xFF, 0xD9, .. new byte[64]];
    }
}
