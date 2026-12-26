using System.Buffers.Binary;
using System.IO.Compression;
using Raval.Core.Pdf;
using PdfDocument = Raval.Core.Pdf.PdfDocument;
using ZXing;
using ZXing.Common;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Core;

/// <summary>
/// The PDF writer (Core/Pdf) without a browser or Office: Persian shaped by HarfBuzz and laid out by the bidirectional algorithm,
/// read back by PdfPig as it was typed (every code's characters in the ToUnicode map, written in the order of the text), fonts
/// embedded as subsets, images and QR codes that decode.
/// </summary>
public class PdfTests
{
    private static PdfReader Read(byte[] pdf) => PdfReader.Open(pdf);

    private static byte[] OneLinePerText(params string[] texts)
    {
        var doc = new PdfDocument { Title = "آزمایش" };
        var page = doc.AddPage();
        var y = 60f;
        foreach (var t in texts)
        {
            page.Text(t, 40, y, page.Width - 80, PdfFont.Regular, 14, PdfColor.Black);
            y += 30;
        }
        return doc.ToArray();
    }

    [Theory]
    [InlineData("گزارش فروش شعبه‌ها ۱۴۰۵")]
    [InlineData("مبلغ وام: ۱۲٬۵۰۰٬۰۰۰ ریال (۸۵٪)")]
    [InlineData("«لا» و «لله» و (الف) [ب] {پ}")]
    [InlineData("سلام abc ۱۲۳ دنیا")]
    [InlineData("Total 12,345.50 IRR - report #7")]
    [InlineData("می‌خواهم نامه‌ای بنویسم؛ آیا؟")]
    [InlineData("ك ي ٤٥ ۴۵ إ أ ؤ ئ ة")]
    [InlineData("شمارهٔ ۱۴۰۵/۰۹/۱۵ — ساعت ۱۰:۳۰")]
    public void Text_is_read_back_as_it_was_typed(string text)
    {
        using var pdf = Read(OneLinePerText(text));
        var page = pdf.GetPage(1);
        Assert.Equal(text, page.Text);
    }

    [Fact]
    public void Right_to_left_text_runs_from_the_right_and_numbers_inside_it_left_to_right()
    {
        using var pdf = Read(OneLinePerText("گزارش ۱۲۳ abc"));
        var letters = pdf.GetPage(1).Letters;
        double X(string v) => letters.First(l => l.Value == v).StartBaseLine.X;
        // the first word is at the right; the digits read left to right; the Latin word is left of the digits
        Assert.True(X("گ") > X("ش"));
        Assert.True(X("ش") > X("۱"));
        Assert.True(X("۱") < X("۲") && X("۲") < X("۳"));
        Assert.True(X("a") < X("۱"));
        Assert.True(X("a") < X("b") && X("b") < X("c"));
        // aligned right in its box (40 .. width-40)
        var right = letters.Max(l => l.BoundingBox.Right);
        Assert.InRange(right, PdfDocument.A4Width - 40 - 2, PdfDocument.A4Width - 40 + 0.5);
    }

    [Fact]
    public void Bidi_puts_a_left_to_right_phrase_inside_persian_in_its_place()
    {
        const string text = "سلام abc ۱۲۳ دنیا";
        var types = Bidi.Types(text, 0, text.Length);
        var p = Bidi.ParagraphLevel(types, TextDirection.Auto);
        Assert.Equal(1, p);
        var runs = Bidi.VisualRuns(types, Bidi.Levels(types, p), 0, text.Length, p).Select(r => (text.Substring(r.Start, r.Length), r.Level)).ToList();
        // left to right on the page: «دنیا», the Latin phrase with its number, «سلام»
        Assert.Equal([(" دنیا", 1), ("abc ۱۲۳", 2), ("سلام ", 1)], runs);
        // numbers after Persian are Arabic numbers (W2): a separate left-to-right run
        const string money = "مبلغ ۱۲٬۵۰۰ ریال";
        types = Bidi.Types(money, 0, money.Length);
        runs = Bidi.VisualRuns(types, Bidi.Levels(types, 1), 0, money.Length, 1).Select(r => (money.Substring(r.Start, r.Length), r.Level)).ToList();
        Assert.Equal([(" ریال", 1), ("۱۲٬۵۰۰", 2), ("مبلغ ", 1)], runs);
        // a left-to-right paragraph keeps its order
        Assert.Equal(0, Bidi.ParagraphLevel(Bidi.Types("ABC سلام", 0, 8), TextDirection.Auto));
    }

    [Fact]
    public void Long_paragraphs_wrap_at_spaces_and_keep_every_word()
    {
        var text = string.Join(" ", Enumerable.Repeat("درخواست تسهیلات مسکن شعبهٔ مرکزی تهران", 12));
        var lines = TextLayout.Lines(text, PdfFont.Regular, 11, 200, TextDirection.Rtl);
        Assert.True(lines.Count > 5);
        Assert.All(lines, l => Assert.True(l.Width <= 200.01f, $"{l.Width}: {l.Text}"));
        Assert.Equal(text.Split(' '), lines.SelectMany(l => l.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        // a limit of lines ends the last kept with «…»
        var three = TextLayout.Lines(text, PdfFont.Regular, 11, 200, TextDirection.Rtl, maxLines: 3);
        Assert.Equal(3, three.Count);
        Assert.EndsWith("…", three[2].Text);
        Assert.True(three[2].Width <= 200.01f);
        // one line cut to a width
        var cut = TextLayout.Line(text, PdfFont.Regular, 11, 120);
        Assert.EndsWith("…", cut.Text);
        Assert.True(cut.Width <= 120.01f);
        // a word wider than the line breaks between its letters
        var word = TextLayout.Lines("ABCDEFGHIJKLMNOPQRSTUVWXYZABCDEFGHIJKLMNOPQRSTUVWXYZ", PdfFont.Regular, 11, 60, TextDirection.Ltr);
        Assert.True(word.Count > 2);
        Assert.Equal("ABCDEFGHIJKLMNOPQRSTUVWXYZABCDEFGHIJKLMNOPQRSTUVWXYZ", string.Concat(word.Select(l => l.Text)));
    }

    [Fact]
    public void Fonts_are_embedded_as_small_subsets_with_their_names()
    {
        var bytes = OneLinePerText("گزارش فروش شعبه‌ها ۱۴۰۵", "Bold?");
        Assert.True(bytes.Length < 40_000, $"{bytes.Length} bytes");
        using var pdf = Read(bytes);
        var page = pdf.GetPage(1);
        Assert.All(page.Letters, l => Assert.Contains("Vazirmatn-Regular", l.FontName));
        Assert.Equal("آزمایش", pdf.Information.Title);
        Assert.Equal("Raval", pdf.Information.Producer);
        // the subset is a font PdfPig reads: its glyphs have outlines (non-empty boxes)
        Assert.All(page.Letters.Where(l => l.Value.Trim().Length > 0 && l.Value != "‌"), l => Assert.True(l.BoundingBox.Width > 0, $"«{l.Value}» has no outline"));
    }

    [Fact]
    public void Pages_carry_images_links_and_shapes()
    {
        var doc = new PdfDocument();
        var page = doc.AddPage();
        var image = PdfImage.TryRead(Png(3, 2, rgba: true))!;
        Assert.NotNull(image);
        Assert.Equal((3, 2), (image.Width, image.Height));
        page.Image(image, 100, 100, 30, 20);
        page.Link(100, 100, 30, 20, "https://raval.bank.local/verify/abc");
        page.Sector(300, 300, 50, 25, 0, 120, PdfColor.Hex("#257de0"), PdfColor.White);
        page.FillPolygon([(10, 10), (50, 10), (30, 40)], PdfColor.Hex("#f47230"), 0.3f);
        var second = doc.AddPage();
        second.Text("صفحهٔ دوم", 40, 60, 300, PdfFont.Bold, 12, PdfColor.Black);
        using var pdf = Read(doc.ToArray());
        Assert.Equal(2, pdf.NumberOfPages);
        var first = pdf.GetPage(1);
        Assert.Single(first.GetImages());
        Assert.Equal("https://raval.bank.local/verify/abc", first.GetHyperlinks().Single().Uri);
        Assert.Contains(first.Paths, p => p.IsFilled);
        Assert.Equal("صفحهٔ دوم", pdf.GetPage(2).Text);
        Assert.Null(PdfImage.TryRead("<svg/>"u8.ToArray()));
        Assert.Null(PdfImage.TryRead(Png(3, 2, rgba: true)[..40]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_table_row_is_never_taller_than_a_page(bool landscape)
    {
        // a page headed by 100 points, a table repeating its heading, a cell of 80 lines a style would let through whole
        const float bottom = 50;
        var doc = new PdfDocument();
        var flow = new PdfFlow(doc, 36, f => f.Y += 100, bottomMargin: bottom, landscape: landscape);
        flow.Paragraph("پیش از جدول", PdfFont.Regular, 10, PdfColor.Black);
        var tall = string.Join("\n", Enumerable.Range(1, 80).Select(i => "سطر " + i));
        PdfTable.Draw(flow, [new PdfColumn("عنوان", 1), new PdfColumn("شرح", 3)], [["یکم", tall], ["دوم", "کوتاه"]], new PdfTableStyle { MaxLines = 200 },
            footer: ["جمع", tall]);
        using var pdf = Read(doc.ToArray());
        var baselines = pdf.GetPages().SelectMany(p => p.Letters.Where(l => l.Value.Trim().Length > 0).Select(l => l.StartBaseLine.Y)).ToList();
        Assert.True(baselines.All(y => y >= bottom), $"lowest baseline {baselines.Min():0.0}, the content box ends at {bottom}");
        // the rows are cut to what a page holds below the heading, and say so; the next row follows
        var text = string.Join("\n", pdf.GetPages().Select(p => p.Text));
        Assert.Contains("…", text);
        Assert.Contains("سطر 20", text);
        Assert.DoesNotContain("سطر 80", text);
        Assert.Contains("کوتاه", text);
    }

    [Fact]
    public void A_qr_code_drawn_on_a_page_decodes_to_its_text()
    {
        const string text = "https://raval.bank.local/verify/AbC123_-xyz";
        var doc = new PdfDocument();
        var page = doc.AddPage();
        PdfQr.Draw(page, text, 400, 600, 120);
        using var pdf = Read(doc.ToArray());
        // the dark squares the page fills, drawn into a bitmap and read by a decoder
        var squares = pdf.GetPage(1).Paths.Where(p => p.IsFilled).SelectMany(p => p).Select(s => s.GetDrawnRectangle()).OfType<UglyToad.PdfPig.Core.PdfRectangle>()
            .Where(r => r.Width < 119).ToList();
        Assert.NotEmpty(squares);
        Assert.Equal(text, Decode(squares, 400, PdfDocument.A4Height - 600 - 120, 120));
    }

    /// <summary>Rasterises rectangles (PDF coordinates) inside the square at (x, y) of side size and decodes the QR code.</summary>
    /// <remarks>The picture is the code alone, upright, with its quiet zone, so it is read as a pure barcode: ZXing's general
    /// detector, which looks for the three finder patterns in a photograph, misses about one valid code in a hundred
    /// (measured over 30 000 random print addresses, ZXing's own encoder's codes as well), and a print's address carries a random
    /// token, so a test reading it that way failed now and then. Read as a pure barcode, every one of them decoded; the
    /// general detector is still tried after it.</remarks>
    internal static string? Decode(IEnumerable<UglyToad.PdfPig.Core.PdfRectangle> squares, double x, double y, double size)
    {
        const int px = 480;
        var scale = px / size;
        var lum = new byte[px * px];
        Array.Fill(lum, (byte)255);
        foreach (var r in squares)
            for (var yy = (int)Math.Round((y + size - r.Top) * scale); yy < (int)Math.Round((y + size - r.Bottom) * scale); yy++)
                for (var xx = (int)Math.Round((r.Left - x) * scale); xx < (int)Math.Round((r.Right - x) * scale); xx++)
                    if (xx is >= 0 and < px && yy is >= 0 and < px) lum[yy * px + xx] = 0;
        string? Read(bool pure)
        {
            var hints = new Dictionary<DecodeHintType, object>
            {
                [DecodeHintType.POSSIBLE_FORMATS] = new List<BarcodeFormat> { BarcodeFormat.QR_CODE },
                [DecodeHintType.TRY_HARDER] = true,
            };
            if (pure) hints[DecodeHintType.PURE_BARCODE] = true;
            var source = new RGBLuminanceSource(lum, px, px, RGBLuminanceSource.BitmapFormat.Gray8);
            return new MultiFormatReader().decode(new BinaryBitmap(new HybridBinarizer(source)), hints)?.Text;
        }
        return Read(pure: true) ?? Read(pure: false);
    }

    private static uint Crc32(byte[] data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    /// <summary>A small PNG: RGBA (or gray) pixels, filter 0, one IDAT.</summary>
    internal static byte[] Png(int w, int h, bool rgba)
    {
        var channels = rgba ? 4 : 1;
        var raw = new byte[h * (1 + w * channels)];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w * channels; x++) raw[y * (1 + w * channels) + 1 + x] = (byte)(x * 40 + y * 90);
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            var len = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(len, (uint)data.Length);
            ms.Write(len);
            var body = System.Text.Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            ms.Write(body);
            var crc = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crc, Crc32(body));
            ms.Write(crc);
        }
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, (uint)w);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), (uint)h);
        ihdr[8] = 8;
        ihdr[9] = (byte)(rgba ? 6 : 0);
        Chunk("IHDR", ihdr);
        using (var z = new MemoryStream())
        {
            using (var zs = new ZLibStream(z, CompressionLevel.Optimal, true)) zs.Write(raw);
            Chunk("IDAT", z.ToArray());
        }
        Chunk("IEND", []);
        return ms.ToArray();
    }
}
