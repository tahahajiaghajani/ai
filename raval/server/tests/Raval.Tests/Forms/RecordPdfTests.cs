using System.Text.Json.Nodes;
using Raval.Core.Pdf;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Print;
using Raval.Tests.Infrastructure;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Forms;

/// <summary>
/// A record's print (<see cref="RecordPdf"/>) keeps what it shows on the paper whichever way its pages turn: a value a row of
/// the label–value table cannot hold on a page (fewer lines on a landscape page than on a portrait one) leaves the table for
/// paragraphs that run across pages, whole, and a label is never drawn taller than a page.
/// </summary>
public class RecordPdfTests
{
    /// <summary>The print's bottom margin and the baseline of its foot (points from the bottom of the paper).</summary>
    private const float BottomMargin = 54, FootBaseline = 32;

    private sealed class Values(string label, string text) : IPrintValues
    {
        public ParsedSchema Schema { get; } = ParsedSchema.Parse(new JsonObject
        {
            ["components"] = new JsonArray(new JsonObject { ["type"] = "textarea", ["key"] = "note", ["label"] = label }),
        });
        public bool Visible(FieldEntry entry) => true;
        public string Text(FieldDef field) => text;
        public IReadOnlyList<JsonObject> Rows(FieldDef grid) => [];
        public string Cell(FieldDef column, JsonObject row) => "";
        public PdfImage? Image(FieldDef field) => null;
        public string Builtin(string key) => "";
    }

    private static byte[] Print(bool landscape, string label, string text) =>
        RecordPdf.Document(new PrintLayout(landscape, [new PrintBlock("fields")]),
            new PrintHead("گزارش کار", new PdfBrand("سازمان نمونه", null), "۱۲۳", "ثبت‌شده", DateTime.UtcNow, "مدیر", DateTime.UtcNow, null),
            new Values(label, text));

    /// <summary>The lines of text drawn below the content box: off the paper, or in the foot's band over the foot.</summary>
    private static (int OffPaper, int InFoot) Below(byte[] pdf)
    {
        using var doc = PdfReader.Open(pdf);
        var baselines = doc.GetPages()
            .SelectMany(p => p.Letters.Where(l => l.Value.Trim().Length > 0).Select(l => Math.Round(l.StartBaseLine.Y, 1)).Distinct()).ToList();
        return (baselines.Count(y => y < 0), baselines.Count(y => y is >= 0 and < BottomMargin && Math.Abs(y - FootBaseline) > 1.5));
    }

    private static string Item(int i) => "بند " + PrintText.Fa(i) + " از فهرست کارها";

    [Theory]
    [InlineData(true, 27)]
    [InlineData(true, 33)]
    [InlineData(true, 40)]
    [InlineData(false, 40)]
    [InlineData(false, 120)]
    public void A_long_value_stays_on_the_paper_whole_whichever_way_the_page_turns(bool landscape, int lines)
    {
        var text = string.Join("\n", Enumerable.Range(1, lines).Select(Item));
        var pdf = Print(landscape, "شرح کار", text);
        var (offPaper, inFoot) = Below(pdf);
        Assert.True(offPaper == 0 && inFoot == 0,
            $"{(landscape ? "landscape" : "portrait")}, {lines} lines: {offPaper} line(s) of text below the paper, {inFoot} in the foot's band");
        // every line of it, none cut
        var all = PdfText.All(pdf);
        Assert.All(Enumerable.Range(1, lines), i => Assert.Contains(Item(i), all));
        Assert.DoesNotContain("…", all);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_label_is_never_drawn_taller_than_a_page(bool landscape)
    {
        var label = string.Join(" ", Enumerable.Repeat("اینجانب با آگاهی کامل از مفاد قرارداد و پیوست‌های آن و پذیرش همهٔ شرایط", 60));
        var pdf = Print(landscape, label, "بله");
        var (offPaper, inFoot) = Below(pdf);
        Assert.True(offPaper == 0 && inFoot == 0,
            $"{(landscape ? "landscape" : "portrait")}: {offPaper} line(s) of text below the paper, {inFoot} in the foot's band");
        // the value is printed; what of the label a page cannot hold ends with «…»
        var all = PdfText.All(pdf);
        Assert.Contains("بله", all);
        Assert.Contains("…", all);
    }
}
