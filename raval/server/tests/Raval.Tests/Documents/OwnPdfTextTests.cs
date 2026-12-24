using System.Reflection;
using System.Text.Json.Nodes;
using Raval.Core.Pdf;
using Raval.Modules.Demo;
using Raval.Modules.Documents;
using Raval.Modules.Documents.Extraction;
using Raval.Modules.Forms.Model;
using Raval.Modules.Forms.Print;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;
using FieldDef = Raval.Modules.Forms.Model.FieldDef;

namespace Raval.Tests.Documents;

/// <summary>
/// Raval's own PDFs (Core/Pdf: the demo's documents, a record's print, a report) read back as they were written. They carry
/// their text in the order it was typed and are read in that order (PdfExtractor), so «‌», brackets, «۱۲٫۵» and Latin
/// inside Persian come back as the source has them, which the rebuild from glyph positions — kept for every other PDF, and
/// for one under Raval's name that is not drawn that way — got wrong.
/// </summary>
public class OwnPdfTextTests
{
    private static ExtractedText Read(byte[] pdf) => TextExtractor.Extract(new MemoryStream(pdf), "سند.pdf");

    private static string N(string s) => DocText.IndexNormalize(s.Trim());

    /// <summary>Texts as the documents' search reads them (<see cref="DocText.IndexNormalize"/>), in order, with a space at
    /// either end so that a source's text is found as whole words.</summary>
    private static string Normalized(IEnumerable<string> texts) => " " + string.Join(" ", texts.Select(N)) + " ";

    private static string Normalized(ExtractedText x) => Normalized(x.Blocks.Select(b => b.Text));

    private static void Reads(string text, IEnumerable<string> sources) =>
        Assert.All(sources.Where(s => s.Trim().Length > 0), s => Assert.Contains(" " + N(s) + " ", text));

    private static string Raw(ExtractedText x) => string.Join("\n", x.Blocks.Select(b => b.Text));

    public static TheoryData<string> Papers => [.. Demo<DemoPaper>()];
    public static TheoryData<string> Letters => [.. Demo<DemoLetter>()];

    private static IEnumerable<string> Demo<T>() =>
        typeof(DemoEdms.Papers).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == typeof(T)).Select(f => f.Name);

    private static T Demo<T>(string name) => (T)typeof(DemoEdms.Papers).GetField(name)!.GetValue(null)!;

    /// <summary>A demo paper's blocks without its pages' heads and feet: a paragraph a page breaks goes on over them.</summary>
    private static List<string> Body(DemoPaper paper, ExtractedText x)
    {
        var head = N($"{DemoDirectory.OrganisationName} {paper.Title} — {paper.Number}");
        var foot = N(DemoPaper.Fictional);
        return [.. x.Blocks.Select(b => b.Text).Where(t => N(t) != head && !N(t).Contains(foot, StringComparison.Ordinal))];
    }

    [Theory]
    [MemberData(nameof(Papers))]
    public void A_demo_paper_reads_as_its_source(string name)
    {
        var paper = Demo<DemoPaper>(name);
        var x = Read(paper.ToPdf());
        Assert.Null(x.SkipReason);
        var text = Normalized(Body(paper, x));
        var sources = new List<string> { paper.Kind, paper.Title, string.Join(" ", paper.Number, paper.Revision, paper.Owner, paper.EffectiveFrom, paper.Classification) };
        foreach (var raw in paper.Body)
        {
            var line = raw.Trim();
            // a chapter's heading; a table's row, its cells from the first; a paragraph
            sources.Add(line.StartsWith("# ", StringComparison.Ordinal) ? line[2..]
                : line.StartsWith('|') ? string.Join(" ", line.Trim('|').Split('|').Select(c => c.Trim()).Where(c => c.Length > 0))
                : line);
        }
        sources.Add(string.Join(" ", paper.Signatures.Select(s => s.Role)));
        sources.Add(string.Join(" ", paper.Signatures.Select(s => s.Name)));
        sources.Add(string.Join(" ", paper.Signatures.Select(s => s.Title)));
        Reads(text, sources);
        Assert.All(paper.Body.Select(l => l.Trim()).Where(l => l.StartsWith("# ", StringComparison.Ordinal)),
            h => Assert.Contains(x.Blocks, b => b.Kind == BlockKind.Heading && N(b.Text) == N(h[2..])));
    }

    [Theory]
    [MemberData(nameof(Letters))]
    public void A_demo_letter_reads_as_its_source(string name)
    {
        var letter = Demo<DemoLetter>(name);
        var x = Read(letter.ToPdf());
        Assert.Null(x.SkipReason);
        Reads(Normalized(x),
        [
            "بسمه تعالی", letter.Organisation, letter.From, $"شماره: {letter.Number}", $"تاریخ: {letter.Date}", $"پیوست: {letter.Attachments}",
            .. letter.To, "موضوع: " + letter.Subject, "با سلام و احترام،", .. letter.Body,
            "با تجدید احترام", letter.SignedBy, letter.SignerTitle, .. letter.Copies.Select(c => "- " + c),
        ]);
    }

    [Fact]
    public void The_demo_papers_zero_width_non_joiners_decimal_and_marks_come_back_as_typed()
    {
        // what the rebuild from positions made of them: «شرکت نر‌مافزاری», «م‌یرساند», «نسخهٔ ۲٫۴», «نه»
        var notice = Raw(Read(DemoEdms.Papers.ReleaseNotice.ToPdf()));
        Assert.Contains(DemoEdms.Papers.ContractorName, notice);
        Assert.Contains(DemoEdms.Papers.ReleaseNotice.Body.Single(l => l.Contains('٫')).Trim(), notice);
        Assert.Contains("موضوع: " + DemoEdms.Papers.ReleaseNotice.Subject, notice);
        // a letter's own mark («نُه») stays on it
        var marked = Demo<DemoPaper>().Select(Demo<DemoPaper>)
            .SelectMany(p => p.Body.Select(l => l.Trim()).Where(l => !l.StartsWith('|') && !l.StartsWith('#') && l.Any(c => c is >= '\u064B' and <= '\u0652'))
                .Select(l => (Paper: p, Line: l)))
            .ToList();
        Assert.NotEmpty(marked);
        foreach (var paper in marked.GroupBy(m => m.Paper))
        {
            var text = string.Join(" ", Body(paper.Key, Read(paper.Key.ToPdf())));
            Assert.All(paper, m => Assert.Contains(m.Line, text));
        }
    }

    private sealed class Fields(params (string Label, string Value)[] fields) : IPrintValues
    {
        public ParsedSchema Schema { get; } = ParsedSchema.Parse(new JsonObject
        {
            ["components"] = new JsonArray([.. fields.Select((f, i) => (JsonNode)new JsonObject { ["type"] = "text", ["key"] = "f" + i, ["label"] = f.Label })]),
        });
        public bool Visible(FieldEntry entry) => true;
        public string Text(FieldDef field) => fields[int.Parse(field.Key[1..])].Value;
        public IReadOnlyList<JsonObject> Rows(FieldDef grid) => [];
        public string Cell(FieldDef column, JsonObject row) => "";
        public PdfImage? Image(FieldDef field) => null;
        public string Builtin(string key) => "";
    }

    [Fact]
    public void A_record_print_reads_as_its_labels_and_values()
    {
        (string Label, string Value)[] fields =
        [
            ("نام شرکت", "شرکت نرم‌افزاری نوآوران افق"),
            ("شرح خدمت", "احراز هویت دیجیتال (eKYC) برای مشتریان همراه‌بانک"),
            ("نرخ کارمزد", "۱۲٫۵ درصد"),
            ("بستر", "نصب روی Windows Server 2022 با گواهی ISO 9001"),
        ];
        var x = Read(RecordPdf.Document(new PrintLayout(false, [new PrintBlock("fields")]),
            new PrintHead("درخواست خدمت (eKYC)", new PdfBrand("بانک نمونه", null), "۱۲۳", "ثبت‌شده", DateTime.UtcNow, "مدیر", DateTime.UtcNow, null),
            new Fields(fields)));
        var blocks = x.Blocks.Select(b => N(b.Text)).ToList();
        Assert.Contains(N("درخواست خدمت (eKYC)"), blocks);
        // a row of the label–value table: the label, then the value
        Assert.All(fields, f => Assert.Contains(N(f.Label + " " + f.Value), blocks));
        Assert.Contains("شرح خدمت احراز هویت دیجیتال (eKYC) برای مشتریان همراه‌بانک", Raw(x));
    }

    [Fact]
    public void A_report_reads_as_its_title_rows_and_summary()
    {
        static JsonObject Row(string branch, double days) => new() { ["d0"] = branch, ["d0Label"] = branch, ["m0"] = days };
        var result = new QueryResult
        {
            Dataset = "form:service", DatasetLabel = "درخواست خدمت", Noun = "درخواست",
            Columns =
            [
                new ResultColumn { Key = "d0", Label = "شعبه (استان)", Role = "dimension", Type = "text" },
                new ResultColumn { Key = "m0", Label = "میانگین زمان پاسخ", Role = "measure", Type = "number", Format = "days", Agg = "avg" },
            ],
            Rows = [Row("شعبهٔ مرکزی (تهران)", 12.5), Row("باجهٔ ATM 24", 3.2), Row("دفتر نرم‌افزار ISO 9001", 7.8)],
            Totals = new JsonObject { ["m0"] = 7.8 },
        };
        var x = Read(ReportPdf.Document(new ReportPdfHeader("زمان پاسخ (به روز) در شعب", new PdfBrand("بانک نمونه", null), "مریم احمدی"),
            [new ExportSheet("زمان پاسخ", result, "میانگین زمان پاسخ Mobile Bank به تفکیک شعبه", "بیشترین زمان پاسخ ۱۲٫۵ روز (شعبهٔ مرکزی) است.", "bar")]));
        var blocks = x.Blocks.Select(b => N(b.Text)).ToList();
        // the table's rows as the screen writes them
        Assert.Contains(N("شعبه (استان) میانگین زمان پاسخ"), blocks);
        Assert.Contains(N("شعبهٔ مرکزی (تهران) ۱۲٫۵ روز"), blocks);
        Assert.Contains(N("باجهٔ ATM 24 ۳٫۲ روز"), blocks);
        Assert.Contains(N("دفتر نرم‌افزار ISO 9001 ۷٫۸ روز"), blocks);
        Assert.Contains(N("جمع کل ۷٫۸ روز"), blocks);
        Reads(Normalized(x), ["زمان پاسخ (به روز) در شعب", "درخواست خدمت · میانگین زمان پاسخ Mobile Bank به تفکیک شعبه", "بیشترین زمان پاسخ ۱۲٫۵ روز (شعبهٔ مرکزی) است."]);
        Assert.Contains("شعبهٔ مرکزی (تهران) ۱۲٫۵ روز", Raw(x));
    }

    [Fact]
    public void A_pdf_under_ravals_name_not_drawn_as_raval_draws_is_read_from_positions()
    {
        // glyphs of right-to-left lines drawn from left to right (as Word draws them), and drawn by TJ (as Chromium does):
        // read as drawn, the first would read backwards
        string[] logical = ["ماده ۱۲ قانون بانکداری", "سقف تسهیلات قرض‌الحسنه (ازدواج) ۳۰۰ میلیون ریال است."];
        var lines = logical.Select((t, i) => new PdfLine(200, 760 - i * 22, TestFiles.Visual(t))).ToList();
        foreach (var pdf in new[] { TestFiles.PdfBy("Raval", lines), TestFiles.PdfBy("Raval", [.. lines.Select(l => l with { Chromium = true })]) })
        {
            var text = Raw(Read(pdf));
            Assert.All(logical, t => Assert.Contains(t, text));
        }
    }
}

/// <summary>The documents' search over the demo's PDFs: a phrase written with «‌» and one with a decimal find the paper
/// that has them, and what the search shows of it reads as typed.</summary>
public class OwnPdfSearchTests(TestApp app) : IClassFixture<TestApp>
{
    private static async Task<List<Guid>> HeaderSearch(HttpClient c, string q)
    {
        var json = await c.GetJson($"/api/search?q={Uri.EscapeDataString(q)}");
        var docs = json["groups"]!.AsArray().FirstOrDefault(g => g!["kind"].S() == "documents");
        return docs is null ? [] : [.. docs["items"]!.AsArray().Select(i => i!["id"].G())];
    }

    /// <summary>What the documents' search shows of a document for a query: its passages' headings and snippets.</summary>
    private static async Task<string> Shown(HttpClient c, string q, Guid workspaceId, Guid documentId)
    {
        var found = await Search(c, q, $"&workspaceId={workspaceId}&limit=20");
        var passages = found["results"]!.AsArray().Where(r => r!["documentId"].G() == documentId).ToList();
        Assert.True(passages.Count > 0, $"«{q}» did not find the document: {found.ToJsonString()}");
        return string.Join("\n", passages.Select(p => p!["heading"]?.GetValue<string>() + "\n" + p["snippet"].S()));
    }

    [DbFact]
    public async Task A_phrase_with_a_zero_width_non_joiner_and_one_with_a_decimal_find_the_demo_paper()
    {
        await app.CreateUser("ownpdf_admin", admin: true);
        var admin = await app.Login("ownpdf_admin");
        var ws = await Workspace(admin, "ownpdf");
        var lib = await Library(admin, ws, "ownpdf-lib");
        var notice = (await Upload(admin, lib, "اعلام زمان‌بندی.pdf", DemoEdms.Papers.ReleaseNotice.ToPdf()))["documentId"].G();
        var leave = (await Upload(admin, lib, "آیین‌نامهٔ مرخصی.pdf", DemoEdms.Papers.LeavePolicy.ToPdf()))["documentId"].G();
        await WaitJobs(app);

        // «نرم‌افزاری» is one word with its «‌» (read from positions it was «نر» and «مافزاری»): every word of the phrase is
        // found, and the search shows it as typed
        const string company = "شرکت نرم‌افزاری نوآوران";
        Assert.Equal([notice], await HeaderSearch(admin, company));
        Assert.Contains(company, await Shown(admin, company, ws, notice));

        // «۴٫۲» as written (read from positions it was «۲٫۴»)
        const string version = "نسخهٔ ۴٫۲";
        Assert.Contains(notice, await HeaderSearch(admin, version));
        Assert.Contains(version, await Shown(admin, version, ws, notice));

        // and the other paper by its own words, «‌» and marks included
        Assert.Equal([leave], await HeaderSearch(admin, "یکسان‌سازی رویهٔ درخواست"));
    }
}
