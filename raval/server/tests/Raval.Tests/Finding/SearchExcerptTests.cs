using Raval.Modules.Search;

namespace Raval.Tests.Finding;

/// <summary>
/// The header search's excerpts (<see cref="Excerpts"/>): the words of the search found as <c>core.fa_tsquery</c> reads
/// them — the search form of both texts, every word whole but the last, which is a prefix — and marked in the text as
/// written, in UTF-16 positions as the browser counts them.
/// </summary>
public class SearchExcerptTests
{
    private static Excerpt? Of(string q, string? shown, params ExcerptSource[] sources) =>
        Excerpts.Of(SearchWords.Of(q, SearchForm.Records)!, SearchForm.Records, shown, sources);

    private static Excerpt? OfDocument(string q, string? shown, params ExcerptSource[] sources) =>
        Excerpts.Of(SearchWords.Of(q, SearchForm.Documents)!, SearchForm.Documents, shown, sources);

    /// <summary>The marked pieces of an excerpt.</summary>
    private static string[] Marked(Excerpt e) => e.Marks.Select(m => e.Text[m.Start..m.End]).ToArray();

    [Fact]
    public void AZwnjPhraseIsMarkedAsItIsWritten()
    {
        var e = Of("صورت‌حساب‌های معوق", "پروندهٔ نمونه", new ExcerptSource("شرح", "پرداخت صورت‌حساب‌های معوق شعبهٔ مرکزی"))!;
        Assert.Equal("شرح: پرداخت صورت‌حساب‌های معوق شعبهٔ مرکزی", e.Text);
        // the parts of one word joined by ZWNJs are one mark; the words apart are marks apart
        Assert.Equal(["صورت‌حساب‌های", "معوق"], Marked(e));
        // typed with spaces it finds the same words (the search reads a ZWNJ as a space)
        Assert.Equal(["صورت‌حساب‌های", "معوق"], Marked(Of("صورت حساب های معوق", null, new ExcerptSource("شرح", "پرداخت صورت‌حساب‌های معوق"))!));
    }

    [Fact]
    public void LettersAreComparedInTheirSearchFormAndMarkedAsWritten()
    {
        // Arabic yeh and kaf, a hamza carrier, Persian digits and a vowel mark: the text keeps its letters
        var e = Of("مسوول علی کریمی ۱۲", null, new ExcerptSource(null, "مسئول پرونده: علي كريمي، شعبهٔ 12"))!;
        Assert.Equal(["مسئول", "علي", "كريمي", "12"], Marked(e));
        // a mark, a hamza or a tatweel after a word's last letter is part of the word
        Assert.Equal(["مادهٔ", "اجزاء"], Marked(Of("ماده اجزا", null, new ExcerptSource(null, "مادهٔ سوم اجزاء قرارداد"))!));
        Assert.Equal(["کـتاب"], Marked(Of("کتاب", null, new ExcerptSource(null, "این کـتاب"))!));
    }

    [Fact]
    public void TheLastWordIsAPrefixTheOthersAreWhole()
    {
        Assert.Equal(["پارسا", "صنعتی"], Marked(Of("پارسا صنع", null, new ExcerptSource(null, "شرکت پارسا صنعتی"))!));
        // «صنع» is not the last word: it is whole, so «صنعتی» is not it
        Assert.Equal(["پارسا"], Marked(Of("صنع پارسا", null, new ExcerptSource(null, "شرکت پارسا صنعتی"))!));
        // nor is a part inside a word
        Assert.Null(Of("رسا", null, new ExcerptSource(null, "شرکت پارسا")));
    }

    [Fact]
    public void WhatTheListShowsAlreadyNeedsNoExcerpt()
    {
        var sources = new[] { new ExcerptSource("شرح", "شرکت پارسا صنعت با بدهی معوق") };
        // the title holds every word: no excerpt
        Assert.Null(Of("پارسا صنعت", "پارسا صنعت ••••0899 SX-1405-0001", sources));
        Assert.Null(Of("sx-1405-0001", "پارسا صنعت SX-1405-0001", sources));
        // a word the title does not hold: the text holding it, all the words it holds marked
        var e = Of("پارسا معوق", "پارسا صنعت", sources)!;
        Assert.Equal(["پارسا", "معوق"], Marked(e));
        // no text holds what the title does not: none
        Assert.Null(Of("پارسا صنعت", "پارسا", new ExcerptSource("شرح", "پارسا")));
    }

    [Fact]
    public void TheTextHoldingTheMostNewWordsIsChosenThenTheFirst()
    {
        var e = Of("الماس آبی", null,
            new ExcerptSource("الف", "الماس"),
            new ExcerptSource("ب", "الماس آبی"),
            new ExcerptSource("ج", "آبی الماس"))!;
        Assert.StartsWith("ب: ", e.Text);
        // words the title shows count after the new ones
        e = Of("الماس آبی", "آبی", new ExcerptSource("الف", "الماس"), new ExcerptSource("ب", "آبی الماس"))!;
        Assert.StartsWith("ب: ", e.Text);
        Assert.Equal(["آبی", "الماس"], Marked(e));
        e = Of("الماس آبی", "آبی", new ExcerptSource("الف", "الماس"), new ExcerptSource("ب", "آبی"))!;
        Assert.StartsWith("الف: ", e.Text);
    }

    [Fact]
    public void ALongTextIsCutAtWordsAroundItsFirstNewWord()
    {
        var words = Enumerable.Range(1, 60).Select(i => "واژه" + i).ToList();
        words[40] = "زبرجد";
        var text = string.Join(' ', words);
        var e = Of("زبرجد", null, new ExcerptSource(null, text))!;
        Assert.StartsWith("…", e.Text);
        Assert.EndsWith("…", e.Text);
        Assert.InRange(e.Text.Length, 60, Excerpts.Length + 2);
        Assert.Equal(["زبرجد"], Marked(e));
        // no word is halved: the piece is words of the text
        var piece = e.Text.Trim('…');
        Assert.Contains(" " + piece + " ", " " + text + " ");
        // about Before characters before the word
        Assert.InRange(e.Marks[0].Start, 10, Excerpts.Before + 12);
        // near the end the room goes before the word, and nothing is cut after it
        words[40] = "واژه41";
        words[58] = "زبرجد";
        text = string.Join(' ', words);
        e = Of("زبرجد", null, new ExcerptSource(null, text))!;
        Assert.StartsWith("…", e.Text);
        Assert.EndsWith("واژه60", e.Text);
        Assert.InRange(e.Text.Length, Excerpts.Length - 10, Excerpts.Length + 1);
        // spaces and line breaks read as one space
        e = Of("زبرجد", null, new ExcerptSource("شرح", "سطر نخست\r\n\r\n  زبرجد\tسبز"))!;
        Assert.Equal("شرح: سطر نخست زبرجد سبز", e.Text);
        Assert.Equal(["زبرجد"], Marked(e));
    }

    [Fact]
    public void MarksCountUtf16UnitsAsTheBrowserDoes()
    {
        var e = Of("کهربا", null, new ExcerptSource(null, "😀 کهربا"))!;
        Assert.Equal([(3, 8)], e.Marks);
        Assert.Equal("کهربا", e.Text[3..8]);
    }

    [Fact]
    public void AmountsAndDatesReadInPersianDigitsWithTheirMarksInPlace()
    {
        var e = Of("1500000", null, new ExcerptSource("مبلغ", "1500000", PersianDigits: true))!;
        Assert.Equal("مبلغ: ۱۵۰۰۰۰۰", e.Text);
        Assert.Equal(["۱۵۰۰۰۰۰"], Marked(e));
        // the label keeps its letters; a text that is no amount keeps its digits
        Assert.Equal("کد: AB-1500000", Of("1500000", null, new ExcerptSource("کد", "AB-1500000"))!.Text);
    }

    [Fact]
    public void ADocumentsZwnjWordsAreFoundJoinedWhereTheSearchJoinsThem()
    {
        // typed without the ZWNJ: the document's content is searched with its ZWNJ words joined (docs.joined_words)
        var e = OfDocument("ضمانتنامه", "مصوبه", new ExcerptSource(null, "صدور ضمانت‌نامه‌های ارزی", Joined: true))!;
        Assert.Equal(["ضمانت‌نامه‌های"], Marked(e));
        // a record's text is not, nor is a document's text the search does not join
        Assert.Null(Of("ضمانتنامه", null, new ExcerptSource(null, "صدور ضمانت‌نامه‌های ارزی")));
        Assert.Null(OfDocument("ضمانتنامه", null, new ExcerptSource("خلاصه", "صدور ضمانت‌نامه‌های ارزی")));
        // the documents' search form also drops joiners and direction marks
        Assert.Equal(["ضمانت\u200Dنامه"], Marked(OfDocument("ضمانتنامه", null, new ExcerptSource(null, "صدور ضمانت\u200Dنامه"))!));
        // a title shown with its ZWNJ words holds them joined too
        Assert.Null(OfDocument("ضمانتنامه", "ضمانت‌نامه", new ExcerptSource(null, "ضمانت‌نامه", Joined: true)));
    }

    [Fact]
    public void NoWordsNoExcerpt()
    {
        Assert.Null(SearchWords.Of("«؟!»", SearchForm.Records));
        Assert.Null(SearchWords.Of("", SearchForm.Documents));
    }

    /// <summary>The texts are read as they are asked for, and none after one that holds every word of the search: no text
    /// after it could come before it.</summary>
    [Fact]
    public void NoTextIsReadAfterOneHoldingEveryWord()
    {
        static IEnumerable<ExcerptSource> Sources()
        {
            yield return new ExcerptSource("موضوع", "وام مسکن");
            yield return new ExcerptSource("شرح", "درخواست وام مسکن کارکنان شعبه");
            throw new InvalidOperationException("a text after one holding every word was read");
        }
        var e = Excerpts.Of(SearchWords.Of("مسکن کارکنان", SearchForm.Records)!, SearchForm.Records, null, Sources());
        Assert.Equal("شرح: درخواست وام مسکن کارکنان شعبه", e!.Text);
    }

    /// <summary>
    /// A record's excerpt reads the first <see cref="SearchService.ExcerptChars"/> characters of each value, and no further
    /// value once that many are read (its search text ends after a whole field the same way): a value of megabytes costs
    /// no more than its first hundred thousand characters.
    /// </summary>
    [Fact]
    public void ARecordsExcerptReadsTheFirstOfEachValueAndNoFurtherOnceItHasReadEnough()
    {
        var schema = Raval.Modules.Forms.Model.ParsedSchema.Parse(System.Text.Json.Nodes.JsonNode.Parse("""
            {"components":[
              {"type":"textarea","key":"long","label":"شرح"},
              {"type":"text","key":"next","label":"پیگیری"},
              {"type":"text","key":"past","label":"پس از آن"}
            ]}
            """)!.AsObject());
        var data = new System.Text.Json.Nodes.JsonObject
        {
            ["long"] = "آغاز " + new string('ب', 3 * SearchService.ExcerptChars),
            ["next"] = "پیگیری شعبه",
            ["past"] = "یادداشت پایانی",
        };
        var sources = SearchService.RecordSources(schema, data, schema).ToList();
        Assert.Equal(["شرح", "پیگیری"], sources.Select(x => x.Label));
        Assert.Equal(SearchService.ExcerptChars, sources[0].Text.Length);
        Assert.StartsWith("آغاز ", sources[0].Text);
        Assert.Equal("پیگیری شعبه", sources[1].Text);
    }

    /// <summary>A grid's text is cut as it is made: rows past what is asked for are not read.</summary>
    [Fact]
    public void AGridsTextIsCutAsItIsMade()
    {
        var schema = Raval.Modules.Forms.Model.ParsedSchema.Parse(System.Text.Json.Nodes.JsonNode.Parse("""
            {"components":[{"type":"grid","key":"items","label":"اقلام","components":[
              {"type":"text","key":"name","label":"کالا"},
              {"type":"text","key":"code","label":"رمز","sensitive":true}
            ]}]}
            """)!.AsObject());
        var grid = schema.Field("items")!;
        var rows = new System.Text.Json.Nodes.JsonArray(Enumerable.Range(1, 50_000)
            .Select(i => (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonObject { ["name"] = "کالای " + i, ["code"] = "رمز" + i }).ToArray());
        var text = Raval.Modules.Forms.Model.ValueText.GridText(grid, rows, null, 100);
        Assert.Equal(100, text.Length);
        Assert.StartsWith("کالای 1 کالای 2 ", text);
        Assert.DoesNotContain("رمز", text);
        // a record's excerpt reads a grid so
        var source = Assert.Single(SearchService.RecordSources(schema, new System.Text.Json.Nodes.JsonObject { ["items"] = rows.DeepClone() }, schema));
        Assert.Equal(SearchService.ExcerptChars, source.Text.Length);
        Assert.StartsWith("کالای 1 کالای 2 ", source.Text);
    }
}
