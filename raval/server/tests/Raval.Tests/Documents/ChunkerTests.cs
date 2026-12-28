using Raval.Modules.Documents;
using Raval.Modules.Documents.Extraction;

namespace Raval.Tests.Documents;

public class ChunkerTests
{
    private static List<TextBlock> Paragraphs(params string[] texts) => texts.Select(t => new TextBlock(BlockKind.Paragraph, t, 1)).ToList();

    [Theory]
    [InlineData("ماده ۱۲- بانک‌ها موظف‌اند …", 4, "ماده ۱۲")]
    [InlineData("ماده 5 : تعاریف", 4, "ماده ۵")]
    [InlineData("ماده واحده - قانون اصلاح …", 4, "ماده واحده")]
    [InlineData("ماده بیست و یکم - حدود اختیارات", 4, "ماده بیست و یکم")]
    [InlineData("تبصره ۲ - در صورت تأخیر …", 5, "تبصره ۲")]
    [InlineData("تبصره: شعب مرزی مستثنا هستند.", 5, "تبصره")]
    [InlineData("فصل دوم - تسهیلات قرض‌الحسنه", 2, "فصل دوم - تسهیلات قرض‌الحسنه")]
    [InlineData("بند الف - سپرده‌های کوتاه‌مدت", 6, "بند الف")]
    [InlineData("ب) مدارک هویتی", 6, "بند ب")]
    [InlineData("۳- گزارش ماهانه", 6, "بند ۳")]
    public void DetectsPersianLegalMarkers(string text, int level, string label)
    {
        var m = LegalStructure.Detect(text);
        Assert.NotNull(m);
        Assert.Equal(level, m!.Level);
        Assert.Equal(label, m.Label);
    }

    [Theory]
    [InlineData("طبق ماده ۱۲ قانون پولی و بانکی، بانک‌ها …")]
    [InlineData("مادهٔ اولیهٔ این محصول از خارج وارد می‌شود")]
    [InlineData("تبصره‌های این ماده در پیوست آمده است")]
    [InlineData("فصل جدیدی از همکاری‌های دو بانک آغاز شد که در آن همهٔ شعب استان‌ها شرکت دارند و نتایج آن در گزارش سالانهٔ هیئت‌مدیره و مجمع عمومی می‌آید")]
    [InlineData("۱۴۰۲-۰۵-۱۲ تاریخ ابلاغ")]
    public void SentencesAreNotMarkers(string text) => Assert.Null(LegalStructure.Detect(text));

    [Fact]
    public void ChunksFollowArticlesNotesAndChapters()
    {
        var blocks = Paragraphs(
            "فصل اول - کلیات",
            "ماده ۱- این دستورالعمل برای همهٔ شعب لازم‌الاجراست.",
            "ماده ۲- تعاریف واژه‌های این دستورالعمل در پیوست آمده است.",
            "تبصره ۱- شعب مناطق آزاد تابع دستورالعمل جداگانه‌اند.",
            "فصل دوم - تسهیلات قرض‌الحسنه",
            "ماده ۳- سقف تسهیلات ازدواج سیصد میلیون ریال است.",
            "تبصره - بازپرداخت در شصت قسط ماهانه انجام می‌شود.");
        var chunks = Chunker.Split(blocks);
        // a chapter starts a new chunk; small articles of one chapter are merged
        Assert.Equal(2, chunks.Count);
        Assert.Equal("فصل اول - کلیات › ماده ۱ تا ماده ۲", chunks[0].Heading);
        Assert.Contains("تبصره ۱- شعب مناطق آزاد", chunks[0].Content);
        Assert.StartsWith("فصل دوم - تسهیلات قرض‌الحسنه › ماده ۳", chunks[1].Heading);
        Assert.Contains("شصت قسط", chunks[1].Content);
        Assert.DoesNotContain("فصل اول", chunks[1].Content);
    }

    [Fact]
    public void APreambleLineKeepsTheArticleRangeOfTheHeading()
    {
        // a title line before the first article (no chapter heading): «ماده ۱ تا ماده ۲», never a dangling «تا ماده ۲»
        var chunks = Chunker.Split(Paragraphs(
            "دستورالعمل محرمانهٔ خزانهٔ مرکزی",
            "ماده ۱ - کلید گاوصندوق نزد دو نفر نگه‌داری می‌شود.",
            "ماده ۲ - موجودی هر روز شمارش می‌شود.",
            "تبصره - گزارش شمارش به مدیر شعبه داده می‌شود."));
        Assert.Equal("ماده ۱ تا ماده ۲", Assert.Single(chunks).Heading);
        Assert.StartsWith("دستورالعمل محرمانهٔ خزانهٔ مرکزی", chunks[0].Content);
        Assert.Equal("ماده ۱", Assert.Single(Chunker.Split(Paragraphs("مقدمه‌ای کوتاه", "ماده ۱ - متن ماده."))).Heading);
        // a chunk that starts with a note of the first article still names the articles, not the note
        var noted = Chunker.Split(Paragraphs("فصل اول - کلیات", "ماده ۱ - متن.", "تبصره ۱ - متن تبصره.", "ماده ۲ - متن دوم."));
        Assert.Equal("فصل اول - کلیات › ماده ۱ تا ماده ۲", Assert.Single(noted).Heading);
    }

    [Fact]
    public void LongArticlesAreSplitWithOverlapAndKeepTheirPath()
    {
        var sentence = "مشتری باید مدارک هویتی، گواهی اشتغال به کار و ضامن معتبر را پیش از امضای قرارداد به شعبه تحویل دهد.";
        var longText = "ماده ۷- " + string.Join(" ", Enumerable.Repeat(sentence, 60));
        var blocks = new List<TextBlock>
        {
            new(BlockKind.Heading, "شرایط عمومی", 3, 1),
            new(BlockKind.Paragraph, longText, 3),
            new(BlockKind.Paragraph, "ماده ۸- این دستورالعمل از تاریخ ابلاغ اجرا می‌شود.", 4),
        };
        var o = new ChunkOptions(TargetTokens: 300, MaxTokens: 400, OverlapTokens: 60);
        var chunks = Chunker.Split(blocks, o);
        var article7 = chunks.Where(c => c.Heading!.Contains("ماده ۷")).ToList();
        Assert.True(article7.Count >= 3);
        Assert.All(article7, c => Assert.True(c.Tokens <= o.MaxTokens + o.OverlapTokens * 2, $"{c.Tokens} tokens"));
        Assert.All(article7, c => Assert.StartsWith("شرایط عمومی › ماده ۷", c.Heading));
        Assert.All(article7, c => Assert.Equal(3, c.Page));
        // consecutive pieces share text (overlap)
        Assert.Contains(sentence, article7[1].Content[..Math.Min(400, article7[1].Content.Length)]);
        var last = chunks[^1];
        Assert.Equal("شرایط عمومی › ماده ۸", last.Heading);
        Assert.Equal(4, last.Page);
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Ord));
    }

    [Fact]
    public void TableRowsAreGroupedWithoutMixingProse()
    {
        var blocks = new List<TextBlock> { new(BlockKind.Heading, "برگهٔ نرخ‌ها", 1, 2) };
        blocks.AddRange(Enumerable.Range(1, 120).Select(i => new TextBlock(BlockKind.TableRow, $"شعبه: شعبهٔ شمارهٔ {i} | مانده: {i * 1000} ریال | وضعیت: فعال", 1)));
        blocks.Add(new TextBlock(BlockKind.Paragraph, "توضیح پایانی جدول.", 1));
        var chunks = Chunker.Split(blocks, new ChunkOptions(300, 400, 50));
        Assert.True(chunks.Count(c => c.Kind == "table") >= 3);
        Assert.All(chunks.Where(c => c.Kind == "table"), c => Assert.DoesNotContain("توضیح پایانی", c.Content));
        Assert.Equal("text", chunks[^1].Kind);
        Assert.All(chunks, c => Assert.Equal("برگهٔ نرخ‌ها", c.Heading));
    }
}

public class QueryTextTests
{
    [Fact]
    public void TermsDropStopWordsAndStemSuffixes()
    {
        var terms = QueryText.Terms("سقف تسهیلات قرض‌الحسنهٔ ازدواج در بانک‌ها چقدر است؟");
        var words = terms.Select(t => t.Word).ToList();
        Assert.Equal(["سقف", "تسهیلات", "قرض", "الحسنه", "ازدواج", "بانک"], words);
        Assert.Equal("تسهیل", terms[1].Stem);
        Assert.Contains("'تسهیل':*", QueryText.TsQuery(terms));
        Assert.Empty(QueryText.Terms("آیا این چیست؟"));
        Assert.Equal(["12", "ماده"], QueryText.Terms("ماده ۱۲").Select(t => t.Word).OrderBy(x => x));
    }

    [Fact]
    public void CoverageIsPrefixAwareAndNumbersExact()
    {
        var terms = QueryText.Terms("تسهیلاتی ماده ۱۲");
        Assert.Equal(1.0, QueryText.Coverage(terms, DocText.IndexNormalize("ماده ۱۲ - تسهیلات کارکنان")));
        Assert.Equal(2.0 / 3, QueryText.Coverage(terms, DocText.IndexNormalize("ماده ۱۲۰ - تسهیلات")), 3);
    }

    [Fact]
    public void CitationsAreParsedAndCleaned()
    {
        var answer = "سقف تسهیلات ۳۰۰ میلیون ریال است [۱]. بازپرداخت شصت قسط است [2، 3] و [9].";
        Assert.Equal([1, 2, 3, 9], QueryText.Citations(answer));
        var clean = QueryText.CleanCitations(answer, 3);
        Assert.Equal("سقف تسهیلات ۳۰۰ میلیون ریال است [1]. بازپرداخت شصت قسط است [2][3] و .", clean);
        Assert.True(QueryText.SaysNotFound("متأسفانه پاسخ در اسناد پیدا نشد."));
        Assert.False(QueryText.SaysNotFound("سقف ۳۰۰ میلیون است [1]."));
    }

    [Fact]
    public void SnippetCentresOnTheFirstMatch()
    {
        var content = string.Join(" ", Enumerable.Repeat("متن مقدمه که ربطی ندارد.", 30)) + " سقف تسهیلات ازدواج سیصد میلیون ریال است. " +
                      string.Join(" ", Enumerable.Repeat("ادامهٔ متن.", 30));
        var s = QueryText.Snippet(content, QueryText.Terms("تسهیلات ازدواج"));
        Assert.Contains("سقف تسهیلات ازدواج", s);
        Assert.StartsWith("…", s);
        Assert.True(s.Length < 300);
    }

    [Fact]
    public void IndexNormalisationMatchesSql()
    {
        Assert.Equal("ماده 12 کارمندان می شود", DocText.IndexNormalize("مادهٔ ۱۲ كارمندان مي‌شود"));
        var (norm, map) = DocText.IndexNormalizeWithMap("مادهٔ ۱۲");
        Assert.Equal("ماده 12", norm);
        Assert.Equal(norm.Length, map.Length);
        Assert.Equal(7, map[^1]);
    }
}
