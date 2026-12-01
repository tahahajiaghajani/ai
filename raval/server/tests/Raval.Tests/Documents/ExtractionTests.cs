using System.Text;
using Raval.Modules.Documents;
using Raval.Modules.Documents.Extraction;

namespace Raval.Tests.Documents;

public class ExtractionTests
{
    private static ExtractedText Extract(byte[] bytes, string name) => TextExtractor.Extract(new MemoryStream(bytes), name);

    private static string AllText(ExtractedText x) => string.Join("\n", x.Blocks.Select(b => b.Text));

    [Fact]
    public void PersianPdfInVisualOrderIsReadInLogicalOrder()
    {
        // what Word's "save as PDF" produces: glyphs of an RTL line drawn left to right
        Assert.Equal("یرادکناب نوناق ۱۲ هدام", TestFiles.Visual("ماده ۱۲ قانون بانکداری"));
        var pdf = TestFiles.Pdf(
        [
            new PdfLine(300, 760, "یرادکناب نوناق ۱۲ هدام"),
            new PdfLine(200, 740, TestFiles.Visual("سقف تسهیلات قرض‌الحسنه (ازدواج) ۳۰۰ میلیون ریال است.")),
            new PdfLine(100, 700, "Basel III capital ratio"),
        ]);
        var x = Extract(pdf, "circular.pdf");
        Assert.Null(x.SkipReason);
        Assert.Equal(1, x.Pages);
        var text = AllText(x);
        Assert.Contains("ماده ۱۲ قانون بانکداری", text);
        Assert.Contains("سقف تسهیلات قرض‌الحسنه (ازدواج) ۳۰۰ میلیون ریال است.", text);
        Assert.Contains("Basel III capital ratio", text);
        Assert.All(x.Blocks, b => Assert.Equal(1, b.Page));
    }

    [Fact]
    public void ZeroWidthNonJoinersPrintedByChromiumKeepTheirWords()
    {
        // Chromium (Skia) prints «‌» as a space glyph without advance at the x of the next letter: neither a sort tie nor
        // that space may split the word one letter off («کوتا همدت», «م یشود»); a mark inside its letter is no gap either
        string[] logical =
        [
            "ماده ۱ - نرخ سود سپرده کوتاه‌مدت عادی پنج درصد در سال تعیین می‌شود.",
            "ماده ۲ - نرخ سود سپرده سرمایه‌گذاری یک‌ساله بیست و دو درصد است.",
            "تبصره - پرداخت سود به‌صورت ماهانه و به حساب مشتری انجام می‌شود.",
            "ماده ۳ - این بخشنامه از ابتدای فروردین‌ماه لازم‌الاجرا است و به همهٔ شعب ابلاغ می‌شود.",
        ];
        var lines = new List<PdfLine> { new(300, 780, TestFiles.Visual("بخشنامهٔ نرخ سود سپرده‌ها"), 18, Chromium: true) };
        lines.AddRange(logical.Select((t, i) => new PdfLine(80, 740 - i * 22, TestFiles.Visual(t), Chromium: true)));
        var x = Extract(TestFiles.Pdf(lines), "rates.pdf");
        var text = AllText(x);
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Heading && b.Text == "بخشنامه نرخ سود سپرده‌ها");
        foreach (var t in logical) Assert.Contains(t.Replace("ٔ", ""), text);

        // words written with «‌» are found typed either way
        var index = DocText.IndexNormalize(text);
        Assert.Contains(DocText.IndexNormalize("سرمایه گذاری یک ساله"), index);
        Assert.Contains(DocText.IndexNormalize("لازم الاجرا"), index);
    }

    [Fact]
    public void AGlyphFarOffThePageDoesNotSizeTheWork()
    {
        // a crafted page draws one glyph at x = 40 000 000: column detection must not allocate and scan by that span
        var lines = Enumerable.Range(0, 8).Select(i => new PdfLine(80, 760 - i * 18, TestFiles.Visual($"سطر شماره {i} از متن آزمایشی صفحه"))).ToList();
        lines.Add(new PdfLine(40_000_000, 500, "x"));
        var pdf = TestFiles.Pdf(lines);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var text = AllText(Extract(pdf, "far.pdf"));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Contains("سطر شماره 3 از متن آزمایشی صفحه", text);
        Assert.True(allocated < 64L * 1024 * 1024, $"allocated {allocated / 1024 / 1024} MB");
    }

    [Fact]
    public void PresentationFormsAndMixedRunsAreNormalised()
    {
        // presentation-form glyphs (ﻡ ﺍ ﺩ ﻩ) as many PDFs carry them, digits glued to a word, a Latin term inside Persian
        var visual = "ﻩﺩﺍﻡ" ; // «ماده» in visual order with presentation forms (isolated forms suffice for the test)
        var pdf = TestFiles.Pdf([new PdfLine(300, 700, "Windows 10 " + "ﺭﺩ" + " " + visual)]);
        var text = AllText(Extract(pdf, "forms.pdf"));
        Assert.Equal("ماده در Windows 10", text);
    }

    [Fact]
    public void PdfPagesRunningHeadersAndHeadings()
    {
        string[] names = ["اول", "دوم", "سوم", "چهارم"];
        string[] topics = ["اعتبارات اسنادی", "ضمانت‌نامه‌های ارزی", "حساب‌های سپرده", "تسهیلات خرد"];
        var pages = new List<List<PdfLine>>();
        for (var i = 0; i < 4; i++)
            pages.Add(
            [
                new(250, 810, TestFiles.Visual("بانک نمونه - بخشنامه داخلی")),       // running header
                new(380, 760, TestFiles.Visual($"فصل {names[i]} مقررات"), 18),      // larger: a heading
                new(150, 730, TestFiles.Visual($"این فصل دربارهٔ {topics[i]} است و الزام‌ها را بیان می‌کند")),
                new(150, 712, TestFiles.Visual($"رعایت مقررات {topics[i]} برای همه شعب الزامی است")),
                new(150, 694, TestFiles.Visual($"گزارش {topics[i]} هر ماه به اداره مرکزی فرستاده می‌شود")),
                new(290, 30, TestFiles.Visual($"صفحه {i + 1} از 4")),                 // running footer with a number
            ]);
        var x = Extract(TestFiles.Pdf([.. pages]), "multi.pdf");
        Assert.Equal(4, x.Pages);
        var text = AllText(x);
        Assert.DoesNotContain("بانک نمونه", text);
        Assert.DoesNotContain("از 4", text);
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Heading && b.Text == "فصل سوم مقررات" && b.Page == 3);
        // three lines of one paragraph are joined
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Paragraph && b.Page == 2 &&
            b.Text.Contains("ضمانت‌نامه‌های ارزی است") && b.Text.Contains("اداره مرکزی فرستاده می‌شود"));
    }

    [Fact]
    public void TwoColumnRtlPageIsReadRightColumnFirst()
    {
        var lines = new List<PdfLine> { new(150, 800, TestFiles.Visual("عنوان سراسری صفحه که از ستون‌ها عریض‌تر است و هر دو ستون را می‌پوشاند")) };
        string[] ordinals = ["یکم", "دوم", "سوم", "چهارم", "پنجم", "ششم"];
        for (var i = 0; i < ordinals.Length; i++)
        {
            lines.Add(new PdfLine(330, 760 - i * 15, TestFiles.Visual("ستون راست سطر " + ordinals[i])));
            lines.Add(new PdfLine(60, 760 - i * 15, TestFiles.Visual("ستون چپ سطر " + ordinals[i])));
        }
        var text = AllText(Extract(TestFiles.Pdf(lines), "columns.pdf"));
        var last = text.IndexOf("ستون راست سطر ششم", StringComparison.Ordinal);
        var first = text.IndexOf("ستون چپ سطر یکم", StringComparison.Ordinal);
        Assert.True(text.IndexOf("عنوان سراسری", StringComparison.Ordinal) < text.IndexOf("ستون راست سطر یکم", StringComparison.Ordinal), text);
        Assert.True(last >= 0 && first >= 0 && last < first, text);
    }

    [Fact]
    public void Docx()
    {
        var docx = TestFiles.Docx(
        [
            ("Heading1", "آیین‌نامهٔ تسهیلات کارکنان"),
            (null, "ماده ۱- این آیین‌نامه برای کارکنان رسمی است."),
            ("Heading2", "شرایط"),
            ("ListParagraph", "الف) سابقهٔ دست‌کم دو سال"),
        ], [["نوع", "نرخ"], ["مسکن", "۴ درصد"]], pageBreakBeforeTable: true);
        var x = Extract(docx, "rules.docx");
        Assert.Equal("عنوان آزمایشی", x.Title);
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Heading && b.Level == 1 && b.Text == "آیین‌نامهٔ تسهیلات کارکنان");
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Heading && b.Level == 2 && b.Text == "شرایط");
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.ListItem && b.Text.StartsWith("الف)"));
        var row = Assert.Single(x.Blocks, b => b.Kind == BlockKind.TableRow && b.Text.Contains("مسکن"));
        Assert.Equal("مسکن | ۴ درصد", row.Text);
        Assert.Equal(2, row.Page);
    }

    [Fact]
    public void XlsxRowsUnderTheirHeaders()
    {
        var xlsx = TestFiles.Xlsx("نرخ‌ها", ["شعبه", "مبلغ", "تاریخ"],
        [
            ["تهران", 1500000, new DateTime(2026, 3, 21)],
            ["شیراز", 250.5, new DateTime(2025, 3, 21)],
        ]);
        var x = Extract(xlsx, "rates.xlsx");
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Heading && b.Text == "برگهٔ نرخ‌ها");
        Assert.Contains(x.Blocks, b => b.Text == "شعبه: تهران | مبلغ: 1500000 | تاریخ: 1405/01/01");
        Assert.Contains(x.Blocks, b => b.Text == "شعبه: شیراز | مبلغ: 250.5 | تاریخ: 1404/01/01");
    }

    [Fact]
    public void PptxSlides()
    {
        var x = Extract(TestFiles.Pptx(("معرفی سامانه", "روال فرایندها را خودکار می‌کند"), ("گام بعد", "آموزش کاربران")), "deck.pptx");
        Assert.Equal(2, x.Pages);
        Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Heading && b.Text == "گام بعد" && b.Page == 2);
        Assert.Contains(x.Blocks, b => b.Text == "روال فرایندها را خودکار می‌کند" && b.Page == 1);
    }

    [Fact]
    public void PlainTextMarkdownCsvHtml()
    {
        // Windows-1256 (old Persian text files) is detected when the bytes are not UTF-8
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ansi = Encoding.GetEncoding(1256).GetBytes("ماده 1- متن نخست.\nماده 2- متن دوم.");
        var txt = Extract(ansi, "old.txt");
        Assert.Equal(2, txt.Blocks.Count);
        Assert.Equal("ماده 2- متن دوم.", txt.Blocks[1].Text);

        var md = Extract(TestFiles.Utf8("# عنوان اصلی\n\nپاراگراف **مهم** با [پیوند](http://x).\n\n- مورد یکم\n- مورد دوم\n\n| ستون | مقدار |\n|---|---|\n| الف | ۱ |\n"), "a.md");
        Assert.Equal(BlockKind.Heading, md.Blocks[0].Kind);
        Assert.Contains(md.Blocks, b => b.Text == "پاراگراف مهم با پیوند.");
        Assert.Equal(2, md.Blocks.Count(b => b.Kind == BlockKind.ListItem));
        Assert.Contains(md.Blocks, b => b.Kind == BlockKind.TableRow && b.Text == "الف | ۱");

        var csv = Extract(TestFiles.Utf8("نام;مبلغ\n\"علی; رضایی\";۱۰۰\n"), "a.csv");
        Assert.Equal("نام: علی; رضایی | مبلغ: ۱۰۰", Assert.Single(csv.Blocks).Text);

        var html = Extract(TestFiles.Utf8("<html><head><title>صفحه</title><script>alert('x')</script></head><body><h2>بخش اول</h2><p>متن&nbsp;اول</p><table><tr><td>a</td><td>b</td></tr></table></body></html>"), "a.html");
        Assert.Equal("صفحه", html.Title);
        Assert.DoesNotContain("alert", AllText(html));
        Assert.Contains(html.Blocks, b => b.Kind == BlockKind.Heading && b.Level == 2 && b.Text == "بخش اول");
        Assert.Contains(html.Blocks, b => b.Text == "متن اول");
        Assert.Contains(html.Blocks, b => b.Kind == BlockKind.TableRow && b.Text == "a | b");
    }

    [Fact]
    public void ImagesAndOldFormatsAreSkipped()
    {
        Assert.NotNull(Extract([1, 2, 3], "scan.jpg").SkipReason);
        Assert.NotNull(Extract([1, 2, 3], "old.doc").SkipReason);
        Assert.Throws<ExtractionException>(() => Extract(TestFiles.Utf8("not a pdf at all"), "broken.pdf"));
    }

    [Fact]
    public void TextIsTruncatedAtTheLimit()
    {
        var big = string.Join("\n\n", Enumerable.Range(0, 400).Select(i => $"پاراگراف شماره {i} با متنی برای پر کردن حجم فایل."));
        var x = TextExtractor.Extract(new MemoryStream(TestFiles.Utf8(big)), "big.txt", maxChars: 2000);
        Assert.True(x.Truncated);
        Assert.True(x.Chars <= 2000);
    }
}
