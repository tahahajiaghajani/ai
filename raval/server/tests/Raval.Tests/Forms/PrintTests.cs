using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Forms.Print;
using Raval.Modules.Forms.Services;
using Raval.Modules.Workspaces;
using Raval.Tests.Core;
using Raval.Tests.Infrastructure;
using UglyToad.PdfPig.Content;
using A4 = Raval.Core.Pdf.PdfDocument;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Forms;

/// <summary>
/// Prints of records (Modules/Forms/Print): a PDF the server draws of what the reader may see of the record — masked as they
/// see it, without the fields hidden from them — in Persian with Jalali dates; print templates with placeholders and blocks
/// repeated over a grid's rows; the right of «خروجی و چاپ» or owning the record; every print kept with the record and
/// audited, its file only for who may see all it shows; the verification QR checked by anyone without revealing data; the
/// records of an archived workspace print as they read, its templates frozen with its forms.
/// </summary>
public class PrintTests(TestApp app) : IClassFixture<TestApp>
{
    private const string FormTitle = "درخواست تسهیلات";

    private sealed record Setup(HttpClient Admin, HttpClient Reader, HttpClient Viewer, HttpClient Owner, Guid ReaderId, Guid ViewerId, Guid FormId,
        Guid R1, string R1Number, Guid R3);

    // xUnit makes a new instance per test: the setup is shared per fixture (tests of a class run one at a time)
    private static readonly Dictionary<TestApp, Setup> Setups = [];

    private static string Schema(Guid readerId) => $$$"""
        {"components":[
          {"type":"text","key":"customer","label":"نام مشتری","required":true},
          {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
          {"type":"textarea","key":"note","label":"یادداشت داخلی","access":{"hiddenFor":[{"type":"user","id":"{{{readerId}}}","name":"reader"}]}},
          {"type":"date","key":"loanDate","label":"تاریخ وام"},
          {"type":"currency","key":"amount","label":"مبلغ وام"},
          {"type":"select","key":"unit","label":"واحد","options":[{"value":"A","label":"شعبهٔ مرکزی"},{"value":"B","label":"شعبهٔ غرب"}]},
          {"type":"grid","key":"items","label":"اقلام","totals":["price"],"components":[
            {"type":"text","key":"title","label":"شرح"},
            {"type":"number","key":"qty","label":"تعداد"},
            {"type":"currency","key":"price","label":"بها"}
          ]},
          {"type":"image","key":"photo","label":"تصویر مدرک"}
        ]}
        """;

    private static object Loan(string customer, Guid? photo = null) => new
    {
        customer, nationalCode = "0499370899", note = "محرمانهٔ داخلی", loanDate = "2024-03-20", amount = 25000000, unit = "A",
        items = new object[] { new { title = "لپ‌تاپ", qty = 2, price = 1500000 }, new { title = "چاپگر", qty = 1, price = 700000 } },
        photo = photo is { } p ? new { id = p.ToString() } : null,
    };

    /// <summary>A published form with a Persian title.</summary>
    private static async Task<Guid> NewForm(HttpClient admin, Guid workspaceId, string key, string schema)
    {
        var id = Guid.Parse((await admin.PostJson("/api/forms", new { workspaceId, key, title = FormTitle, kind = "list" }))["id"]!.GetValue<string>());
        var detail = await admin.GetJson($"/api/forms/{id}");
        await admin.PutJson($"/api/forms/{id}", new { schema = JsonNode.Parse(schema), rev = detail["draftRev"]!.GetValue<int>() });
        await admin.PostJson($"/api/forms/{id}/publish", new { note = "نسخهٔ نخست" });
        return id;
    }

    private async Task<Setup> Init()
    {
        if (Setups.TryGetValue(app, out var existing)) return existing;
        await app.CreateUser("prt_admin", admin: true, displayName: "مدیر سامانه");
        var readerId = await app.CreateUser("prt_reader", displayName: "کارشناس اعتبارات");
        var viewerId = await app.CreateUser("prt_viewer", displayName: "بازبین");
        var ownerId = await app.CreateUser("prt_owner", displayName: "متقاضی");
        var admin = await app.Login("prt_admin");
        var ws = await FormsKit.Workspace(admin, "prints");
        var formId = await NewForm(admin, ws, "loans", Schema(readerId));
        var securable = await FormsKit.SecurableOf(admin, formId);
        await FormsKit.Grant(admin, securable, readerId, BuiltinLevels.ReadLevel.Id);   // «خروجی و چاپ», not «دیدن داده‌های حساس»
        await FormsKit.Grant(admin, securable, viewerId, BuiltinLevels.ViewOnly.Id);    // reads, takes nothing away
        await FormsKit.Grant(admin, securable, ownerId, BuiltinLevels.Submit.Id);       // their own records only
        var photo = await FormsKit.Upload(admin, "photo.png", PdfTests.Png(3, 2, rgba: true), "image/png");
        var r1 = await FormsKit.Create(admin, formId, Loan("شرکت آلفا", photo));
        var owner = await app.Login("prt_owner");
        var r3 = await FormsKit.Create(owner, formId, new { customer = "فروشگاه بتا", nationalCode = "0012345679", note = "پیگیری شود", loanDate = "2025-03-21", amount = 1000000 });
        var setup = new Setup(admin, await app.Login("prt_reader"), await app.Login("prt_viewer"), owner, readerId, viewerId, formId,
            Guid.Parse(r1["id"]!.GetValue<string>()), r1["number"]!.GetValue<string>(), Guid.Parse(r3["id"]!.GetValue<string>()));
        Setups[app] = setup;
        return setup;
    }

    // ------------------------------------------------------------------------------------------------ helpers

    private sealed class PrintRow
    {
        public Guid Id { get; set; }
        public int RecordVersion { get; set; }
        public string[] Shown { get; set; } = [];
        public string[] Masked { get; set; } = [];
        public Guid BlobId { get; set; }
        public byte[] ContentHash { get; set; } = [];
        public string KeyId { get; set; } = "";
        public Guid PrintedBy { get; set; }
        public string? TemplateName { get; set; }
        public DateTime PrintedAt { get; set; }
    }

    private async Task<PrintRow> Latest(Guid recordId)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.QuerySingleAsync<PrintRow>("""
            select id, record_version, shown, masked, blob_id, content_hash, key_id, printed_by, template_name, printed_at
            from forms.record_prints where record_id = @recordId order by printed_at desc limit 1
            """, new { recordId });
    }

    private static Task<HttpResponseMessage> TryPrint(HttpClient c, Guid formId, Guid recordId, Guid? templateId = null) =>
        c.PostAsJsonAsync($"/api/forms/{formId}/records/{recordId}/print", new { templateId });

    /// <summary>Prints a record: the PDF and the print kept with it.</summary>
    private async Task<(byte[] Bytes, PrintRow Row)> Print(HttpClient c, Guid formId, Guid recordId, Guid? templateId = null)
    {
        var r = await TryPrint(c, formId, recordId, templateId);
        Assert.True(r.StatusCode == HttpStatusCode.OK, $"{(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        Assert.Equal(RecordPdf.ContentType, r.Content.Headers.ContentType!.MediaType);
        var name = r.Content.Headers.ContentDisposition!.FileNameStar ?? r.Content.Headers.ContentDisposition.FileName!;
        Assert.EndsWith(".pdf", name.Trim('"'), StringComparison.Ordinal);
        var bytes = await r.Content.ReadAsByteArrayAsync();
        PdfText.IsPdf(bytes);
        return (bytes, await Latest(recordId));
    }

    private static void Has(string text, string piece) =>
        Assert.True(text.Contains(piece, StringComparison.Ordinal), $"«{piece}» is not in:\n{text}");

    private static void Line(Page page, string label, string line)
    {
        var lines = PdfText.Lines(page, label);
        Assert.True(lines.Contains(line), $"«{line}» is not among the lines of «{label}»: {string.Join(" | ", lines)}");
    }

    /// <summary>The address of the print's verification QR: decoded from the squares drawn at the head's left, and the link
    /// on them and on the address written at the foot.</summary>
    private static string QrUrl(byte[] bytes)
    {
        using var pdf = PdfReader.Open(bytes);
        var page = pdf.GetPage(1);
        var links = page.GetHyperlinks().Select(l => l.Uri).Distinct().ToList();
        var url = Assert.Single(links);
        Assert.Equal(url, PdfTests.Decode(PdfText.Filled(page, "#000000"), 36, A4.A4Height - 36 - 64, 64));
        return url;
    }

    private static string TokenOf(string url) => url[(url.LastIndexOf('/') + 1)..];

    private async Task<JsonObject> Verify(string token)
    {
        var anonymous = app.Client();                       // nobody signed in
        return (await anonymous.GetJson($"/api/verify/{token}")).AsObject();
    }

    private async Task<long> Count(string sql, object args)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.ExecuteScalarAsync<long>(sql, args);
    }

    // ------------------------------------------------------------------------------------------------ the PDF

    [DbFact]
    public async Task PrintIsAPersianPdfOfTheRecordKeptAndAudited()
    {
        var s = await Init();
        var (bytes, row) = await Print(s.Admin, s.FormId, s.R1);
        var text = PdfText.All(bytes);
        using var pdf = PdfReader.Open(bytes);
        Assert.Equal(1, pdf.NumberOfPages);
        var page = pdf.GetPage(1);

        // the head: the form, the record's number, Jalali date (Persian digits) and status; the foot: pages and who printed it
        DateTime submitted;
        await using (var c = await app.Database.Db.OpenAsync())
            submitted = await c.ExecuteScalarAsync<DateTime>("select coalesce(submitted_at, created_at) from forms.records where id = @id", new { id = s.R1 });
        Has(text, FormTitle);
        Has(text, "شماره: " + s.R1Number);
        Has(text, "تاریخ: " + Jalali.Format(submitted, persianDigits: true));
        Has(text, "وضعیت: ثبت‌شده");
        Has(text, "صفحهٔ ۱ از ۱");
        Has(text, "چاپ: مدیر سامانه");
        Has(text, Jalali.Format(row.PrintedAt, withTime: true, persianDigits: true));

        // every field as the screen shows it: Persian digits, Jalali dates, amounts in rials, option labels
        Line(page, "نام مشتری", "نام مشتریشرکت آلفا");
        Line(page, "کد ملی", "کد ملی0499370899");
        Line(page, "یادداشت داخلی", "یادداشت داخلیمحرمانهٔ داخلی");
        Line(page, "تاریخ وام", "تاریخ وام۱۴۰۳/۰۱/۰۱");
        Line(page, "مبلغ وام", "مبلغ وام۲۵٬۰۰۰٬۰۰۰ ریال");
        Line(page, "واحد", "واحدشعبهٔ مرکزی");
        // the grid as its own table: the row's number, its cells and the totals it asks for
        Line(page, "لپ‌تاپ", "۱لپ‌تاپ۲۱٬۵۰۰٬۰۰۰ ریال");
        Line(page, "چاپگر", "۲چاپگر۱۷۰۰٬۰۰۰ ریال");
        Line(page, "جمع", "جمع۲٬۲۰۰٬۰۰۰ ریال");
        // the image field drawn, the text in the bundled Vazirmatn
        Assert.Single(page.GetImages());
        Assert.All(page.Letters, l => Assert.Contains("Vazirmatn", l.FontName));

        // kept with the record: the version it shows, what it shows, the keyed hash; the file is the one given
        Assert.Equal(["amount", "customer", "items", "loanDate", "nationalCode", "note", "photo", "unit"], row.Shown);
        Assert.Empty(row.Masked);
        Assert.Equal(1, row.RecordVersion);
        Assert.Equal(32, row.ContentHash.Length);
        Assert.Matches("^[0-9a-f]{16}$", row.KeyId);
        Assert.Null(row.TemplateName);
        var file = await s.Admin.GetAsync($"/api/files/{row.BlobId}?download=true");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(bytes, await file.Content.ReadAsByteArrayAsync());

        // audited, with the print it made
        await using (var c = await app.Database.Db.OpenAsync())
        {
            var details = JsonNode.Parse(await c.QuerySingleAsync<string>(
                "select details::text from core.audit_log where action = 'record.printed' and object_id = @rid and details->>'print' = @print",
                new { rid = s.R1.ToString(), print = row.Id.ToString() }))!;
            Assert.Equal("pdf", details["format"]!.GetValue<string>());
            Assert.Equal(1, details["recordVersion"]!.GetValue<int>());
            Assert.Empty(details["masked"]!.AsArray());
        }

        // the prints of the record, newest first
        var prints = (await s.Admin.GetJson($"/api/forms/{s.FormId}/records/{s.R1}/prints")).AsArray();
        var listed = prints.First()!;
        Assert.Equal(row.Id.ToString(), listed["id"]!.GetValue<string>());
        Assert.Equal("مدیر سامانه", listed["printedByName"]!.GetValue<string>());
        Assert.True(listed["current"]!.GetValue<bool>());
        Assert.True(listed["canDownload"]!.GetValue<bool>());
        Assert.Equal(row.BlobId.ToString(), listed["blobId"]!.GetValue<string>());
    }

    [DbFact]
    public async Task ReaderPrintIsMaskedWithoutTheFieldsHiddenFromThemAndOnlyTheirsReachThem()
    {
        var s = await Init();
        var (bytes, mine) = await Print(s.Reader, s.FormId, s.R1);
        var text = PdfText.All(bytes);
        using (var pdf = PdfReader.Open(bytes))
        {
            var page = pdf.GetPage(1);
            Line(page, "کد ملی", "کد ملی••••0899");
            Line(page, "نام مشتری", "نام مشتریشرکت آلفا");
        }
        Assert.DoesNotContain("0499370899", text);
        Assert.DoesNotContain("یادداشت داخلی", text);
        Assert.DoesNotContain("محرمانهٔ داخلی", text);
        Has(text, "چاپ: کارشناس اعتبارات");

        // kept as it was made: the note not shown, the national code shown masked
        Assert.DoesNotContain("note", mine.Shown);
        Assert.Contains("nationalCode", mine.Shown);
        Assert.Equal(["nationalCode"], mine.Masked);
        Assert.Equal(s.ReaderId, mine.PrintedBy);
        Assert.Equal(1, await Count("""
            select count(*) from core.audit_log
            where action = 'record.printed' and object_id = @rid and details->>'print' = @print and details->'masked' = '["nationalCode"]'::jsonb
            """, new { rid = s.R1.ToString(), print = mine.Id.ToString() }));

        // the administrator's print shows the note and the code unmasked: listed for the reader, not theirs to take
        var (_, theirs) = await Print(s.Admin, s.FormId, s.R1);
        var prints = (await s.Reader.GetJson($"/api/forms/{s.FormId}/records/{s.R1}/prints")).AsArray();
        var listedMine = prints.Single(p => p!["id"]!.GetValue<string>() == mine.Id.ToString())!;
        var listedTheirs = prints.Single(p => p!["id"]!.GetValue<string>() == theirs.Id.ToString())!;
        Assert.True(listedMine["canDownload"]!.GetValue<bool>());
        Assert.False(listedTheirs["canDownload"]!.GetValue<bool>());
        Assert.Null(listedTheirs["blobId"]);
        Assert.Equal(403, await s.Reader.GetAsync($"/api/files/{theirs.BlobId}").Status());
        // the reader's print reaches the administrator (who may print and see it all), not someone who may not print
        Assert.Equal(200, await s.Admin.GetAsync($"/api/files/{mine.BlobId}").Status());
        Assert.Equal(403, await s.Viewer.GetAsync($"/api/files/{mine.BlobId}").Status());
    }

    [DbFact]
    public async Task TakingAPrintsFileIsAuditedWhetherTheBrowserShowsOrSavesIt()
    {
        var s = await Init();
        // the reader's print (masked as they read it) is the administrator's to take
        var (_, print) = await Print(s.Reader, s.FormId, s.R1);
        Assert.Equal(200, await s.Admin.GetAsync($"/api/files/{print.BlobId}").Status());                 // shown in the browser
        Assert.Equal(200, await s.Admin.GetAsync($"/api/files/{print.BlobId}?download=true").Status());   // saved
        // a refused read takes nothing and leaves nothing
        Assert.Equal(403, await s.Viewer.GetAsync($"/api/files/{print.BlobId}").Status());

        // each read is one row naming the record and the print it took, in the record's workspace, never a bare file
        List<(string Actor, string Details, Guid? Workspace)> rows;
        await using (var c = await app.Database.Db.OpenAsync())
            rows = (await c.QueryAsync<(string, string, Guid?)>("""
                select a.actor_name, a.details::text, a.workspace_id from core.audit_log a
                where a.action = 'record.print_downloaded' and a.object_type = 'record' and a.object_id = @rid and a.details->>'print' = @print
                order by a.id
                """, new { rid = s.R1.ToString(), print = print.Id.ToString() })).ToList();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("مدیر سامانه", r.Actor));
        Assert.Equal([true, false], rows.Select(r => JsonNode.Parse(r.Details)!["inline"]!.GetValue<bool>()));
        Assert.All(rows, r => Assert.Equal(1, JsonNode.Parse(r.Details)!["recordVersion"]!.GetValue<int>()));
        Assert.All(rows, r => Assert.NotNull(r.Workspace));
        Assert.Equal(0, await Count("select count(*) from core.audit_log where action = 'file.downloaded' and object_id = @blob",
            new { blob = print.BlobId.ToString() }));
    }

    [DbFact]
    public async Task PrintingNeedsExportOrOwningTheRecord()
    {
        var s = await Init();
        // «فقط مشاهده» reads the record but neither prints it nor sees its prints
        Assert.Equal(200, await s.Viewer.GetAsync($"/api/forms/{s.FormId}/records/{s.R1}").Status());
        Assert.Equal(403, await TryPrint(s.Viewer, s.FormId, s.R1).Status());
        Assert.Equal(403, await s.Viewer.GetAsync($"/api/forms/{s.FormId}/records/{s.R1}/prints").Status());
        Assert.Equal(0, await Count("select count(*) from forms.record_prints where printed_by = @by", new { by = s.ViewerId }));

        // whoever owns a record prints it without «خروجی و چاپ» — as they read it, the national code masked — and only theirs
        var (bytes, row) = await Print(s.Owner, s.FormId, s.R3);
        var text = PdfText.All(bytes);
        Has(text, "فروشگاه بتا");
        Has(text, "••••5679");
        Has(text, "۱۴۰۴/۰۱/۰۱");
        Assert.DoesNotContain("0012345679", text);
        Assert.Equal(404, await TryPrint(s.Owner, s.FormId, s.R1).Status());
        var listed = (await s.Owner.GetJson($"/api/forms/{s.FormId}/records/{s.R3}/prints")).AsArray().Single()!;
        Assert.True(listed["canDownload"]!.GetValue<bool>());
        Assert.Equal(200, await s.Owner.GetAsync($"/api/files/{row.BlobId}").Status());
        // it shows the note, which is hidden from the reader: their right to print the record does not take this file
        Assert.Equal(403, await s.Reader.GetAsync($"/api/files/{row.BlobId}").Status());
    }

    [DbFact]
    public async Task PrintOfAnEarlierVersionGoesOnlyToThoseWhoMayReadTheRecordsHistory()
    {
        var s = await Init();
        // «ناظر» prints (ExportData) but may not read a record's earlier versions (no «مشاهدهٔ نسخه‌ها»)
        var monitorId = await app.CreateUser("prt_monitor", displayName: "ناظر");
        var ownerId = await app.CreateUser("prt_history_owner", displayName: "متقاضی دوم");
        var ws = await FormsKit.Workspace(s.Admin, "prints_history");
        var formId = await NewForm(s.Admin, ws, "history_loans",
            """{"components":[{"type":"text","key":"customer","label":"نام مشتری"},{"type":"currency","key":"amount","label":"مبلغ"}]}""");
        var securable = await FormsKit.SecurableOf(s.Admin, formId);
        await FormsKit.Grant(s.Admin, securable, monitorId, BuiltinLevels.Monitor.Id);
        await FormsKit.Grant(s.Admin, securable, s.ReaderId, BuiltinLevels.ReadLevel.Id);    // «خواندن» reads the history
        await FormsKit.Grant(s.Admin, securable, ownerId, BuiltinLevels.Submit.Id);
        var monitor = await app.Login("prt_monitor");
        var owner = await app.Login("prt_history_owner");
        var rid = Guid.Parse((await FormsKit.Create(owner, formId, new { customer = "شرکت نخستین", amount = 1000 }))["id"]!.GetValue<string>());

        // the record as it is: the monitor takes the administrator's print of it
        var (_, first) = await Print(s.Admin, formId, rid);
        var listed = (await monitor.GetJson($"/api/forms/{formId}/records/{rid}/prints")).AsArray().Single()!;
        Assert.True(listed["current"]!.GetValue<bool>());
        Assert.True(listed["canDownload"]!.GetValue<bool>());
        Assert.Equal(200, await monitor.GetAsync($"/api/files/{first.BlobId}?download=true").Status());

        // corrected since: that print shows a value the record no longer has — its history, which the monitor may not read
        var view = await s.Admin.GetJson($"/api/forms/{formId}/records/{rid}");
        await s.Admin.PutJson($"/api/forms/{formId}/records/{rid}", new { data = new { customer = "شرکت اصلاح‌شده" }, version = view["record"]!["version"]!.GetValue<int>() });
        Assert.Equal(403, await monitor.GetAsync($"/api/forms/{formId}/records/{rid}/history").Status());
        var old = (await monitor.GetJson($"/api/forms/{formId}/records/{rid}/prints")).AsArray().Single()!;
        Assert.Equal(1, old["recordVersion"]!.GetValue<int>());
        Assert.False(old["current"]!.GetValue<bool>());
        Assert.False(old["canDownload"]!.GetValue<bool>());
        Assert.Null(old["blobId"]);
        Assert.Equal(403, await monitor.GetAsync($"/api/files/{first.BlobId}?download=true").Status());
        Assert.Equal(403, await monitor.GetAsync($"/api/files/{first.BlobId}").Status());

        // those who may read the history take it: «مشاهدهٔ نسخه‌ها», or owning the record (as on its page)
        foreach (var reader in new[] { s.Reader, owner })
        {
            Assert.Equal(200, await reader.GetAsync($"/api/forms/{formId}/records/{rid}/history").Status());
            var theirs = (await reader.GetJson($"/api/forms/{formId}/records/{rid}/prints")).AsArray().Single()!;
            Assert.True(theirs["canDownload"]!.GetValue<bool>());
            Assert.Equal(first.BlobId.ToString(), theirs["blobId"]!.GetValue<string>());
            var file = await reader.GetAsync($"/api/files/{first.BlobId}?download=true");
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            Has(PdfText.All(await file.Content.ReadAsByteArrayAsync()), "شرکت نخستین");
        }

        // printed again, the record as it is now reaches the monitor again
        var (_, second) = await Print(s.Admin, formId, rid);
        var now = (await monitor.GetJson($"/api/forms/{formId}/records/{rid}/prints")).AsArray();
        Assert.True(now.Single(p => p!["id"]!.GetValue<string>() == second.Id.ToString())!["canDownload"]!.GetValue<bool>());
        Assert.False(now.Single(p => p!["id"]!.GetValue<string>() == first.Id.ToString())!["canDownload"]!.GetValue<bool>());
        Assert.Equal(200, await monitor.GetAsync($"/api/files/{second.BlobId}?download=true").Status());
    }

    // ------------------------------------------------------------------------------------------------ templates

    [DbFact]
    public async Task TemplateFillsPlaceholdersAndRepeatsTheGridsRows()
    {
        var s = await Init();
        var body = JsonNode.Parse("""
            {"orientation":"portrait","blocks":[
              {"type":"heading","text":"تأییدیهٔ تسهیلات {{$number}}"},
              {"type":"text","text":"مشتری: {{customer}} · مبلغ: {{amount}}"},
              {"type":"text","text":"تاریخ وام: {{loanDate}} · یادداشت: {{note}}"},
              {"type":"repeat","field":"items","title":"اقلام درخواستی","text":"{{$index}}. {{title}} به شمار {{qty}}"},
              {"type":"repeat","field":"items","columns":["title","price"]},
              {"type":"fields","title":"شناسهٔ مشتری","fields":["nationalCode","note"]},
              {"type":"divider"},
              {"type":"signatures","labels":["امضای متقاضی","امضای کارشناس"]}
            ]}
            """);
        var id = Guid.Parse((await s.Admin.PostJson($"/api/forms/{s.FormId}/print-templates", new { name = "نامهٔ تأیید", body, isDefault = true }))["id"]!.GetValue<string>());
        try
        {
            var (bytes, row) = await Print(s.Reader, s.FormId, s.R1, id);
            var text = PdfText.All(bytes);
            Has(text, "تأییدیهٔ تسهیلات " + s.R1Number);
            Has(text, "مشتری: شرکت آلفا · مبلغ: ۲۵٬۰۰۰٬۰۰۰ ریال");
            // a field hidden from the reader fills its placeholder with nothing, and is left out of the fields block
            Has(text, "تاریخ وام: ۱۴۰۳/۰۱/۰۱ · یادداشت:");
            Assert.DoesNotContain("محرمانهٔ داخلی", text);
            Assert.DoesNotContain("یادداشت داخلی", text);
            // a paragraph per row, then the chosen columns as a table
            Has(text, "اقلام درخواستی");
            Has(text, "۱. لپ‌تاپ به شمار ۲");
            Has(text, "۲. چاپگر به شمار ۱");
            using (var pdf = PdfReader.Open(bytes))
            {
                var page = pdf.GetPage(1);
                Line(page, "لپ‌تاپ", "۱لپ‌تاپ۱٬۵۰۰٬۰۰۰ ریال");
                Line(page, "جمع", "جمع۲٬۲۰۰٬۰۰۰ ریال");
                Line(page, "کد ملی", "کد ملی••••0899");
            }
            Has(text, "شناسهٔ مشتری");
            Has(text, "امضای متقاضی");
            Has(text, "امضای کارشناس");
            Assert.DoesNotContain("0499370899", text);
            Assert.Equal("نامهٔ تأیید", row.TemplateName);
            Assert.Equal(["amount", "customer", "items", "loanDate", "nationalCode"], row.Shown);

            // the form's default template is the one the record page's «چاپ» uses
            var (byDefault, again) = await Print(s.Admin, s.FormId, s.R1);
            Has(PdfText.All(byDefault), "تأییدیهٔ تسهیلات " + s.R1Number);
            Assert.Equal("نامهٔ تأیید", again.TemplateName);
        }
        finally
        {
            await s.Admin.DeleteAsync($"/api/forms/{s.FormId}/print-templates/{id}");
        }
    }

    private static JsonObject Body(params string[] blocks) =>
        JsonNode.Parse($$"""{"orientation":"portrait","blocks":[{{string.Join(",", blocks)}}]}""")!.AsObject();

    [DbFact]
    public async Task TemplatesAreDesignedWithTheDesignRightCheckedAndAudited()
    {
        var s = await Init();
        var url = $"/api/forms/{s.FormId}/print-templates";
        var good = Body("""{"type":"heading","text":"{{$form}} {{customer}}"}""", """{"type":"fields"}""");

        // anyone who may open the form lists them (to choose one when printing); only a designer makes them
        Assert.Equal(200, await s.Reader.GetAsync(url).Status());
        Assert.Equal(403, await s.Reader.PostAsJsonAsync(url, new { name = "قالب", body = good }).Status());
        Assert.Equal(403, await s.Reader.PostAsJsonAsync($"{url}/preview", new { body = good }).Status());

        // checked before it is kept: its name, its placeholders, the grid a block repeats over, its signatures
        var bad = await s.Admin.PostAsJsonAsync(url, new
        {
            name = " ",
            body = Body("""{"type":"text","text":"بند {{nope}}"}""", """{"type":"repeat","field":"customer"}""", """{"type":"signatures","labels":[]}""",
                """{"type":"repeat","field":"items","text":"{{qty}} {{missing}}"}"""),
        });
        Assert.Equal(422, (int)bad.StatusCode);
        var errors = (await FormsKit.ErrorBody(bad))["errors"]!.AsObject();
        Assert.Equal(["blocks[0].text", "blocks[1].field", "blocks[2].labels", "blocks[3].text", "name"], errors.Select(e => e.Key).Order(StringComparer.Ordinal));
        Assert.Contains("{{nope}}", errors["blocks[0].text"]![0]!.GetValue<string>());
        Assert.Contains("{{missing}}", errors["blocks[3].text"]![0]!.GetValue<string>());

        // made, made default (one default per form), renamed, deleted: each audited
        async Task<Guid> Make(string name, bool isDefault) =>
            Guid.Parse((await s.Admin.PostJson(url, new { name, body = good, isDefault }))["id"]!.GetValue<string>());
        var a = await Make("قالب الف", true);
        var b = await Make("قالب ب", true);
        var list = (await s.Admin.GetJson(url)).AsArray();
        Assert.True(list.Single(t => t!["id"]!.GetValue<string>() == b.ToString())!["isDefault"]!.GetValue<bool>());
        Assert.False(list.Single(t => t!["id"]!.GetValue<string>() == a.ToString())!["isDefault"]!.GetValue<bool>());
        await s.Admin.PutJson($"{url}/{a}", new { name = "قالب الف (ویرایش)", body = good });
        Assert.Contains((await s.Admin.GetJson(url)).AsArray(), t => t!["name"]!.GetValue<string>() == "قالب الف (ویرایش)");
        Assert.Equal(200, await s.Admin.DeleteAsync($"{url}/{b}").Status());
        Assert.DoesNotContain((await s.Admin.GetJson(url)).AsArray(), t => t!["id"]!.GetValue<string>() == b.ToString());
        Assert.Equal(404, await TryPrint(s.Admin, s.FormId, s.R1, b).Status());          // a deleted template prints nothing
        Assert.Equal(404, await s.Admin.DeleteAsync($"{url}/{b}").Status());
        Assert.Equal(200, await s.Admin.DeleteAsync($"{url}/{a}").Status());
        foreach (var (action, n) in new[] { ("form.print_template_created", 2L), ("form.print_template_updated", 1L), ("form.print_template_deleted", 2L) })
            Assert.Equal(n, await Count("select count(*) from core.audit_log where action = @action and details->>'template' in (@a, @b)",
                new { action, a = a.ToString(), b = b.ToString() }));

        // the preview: the draft's fields as their labels, no record, nothing kept; turned when the template says so
        var before = await Count("select count(*) from forms.record_prints", new { });
        var preview = await s.Admin.PostAsJsonAsync($"{url}/preview", new
        {
            body = JsonNode.Parse("""{"orientation":"landscape","blocks":[{"type":"text","text":"برای {{customer}}"},{"type":"fields","fields":["customer","items"]}]}"""),
        });
        Assert.Equal(HttpStatusCode.OK, preview.StatusCode);
        var bytes = await preview.Content.ReadAsByteArrayAsync();
        var text = PdfText.All(bytes);
        Has(text, "برای ‹نام مشتری›");
        Has(text, "‹شرح›");
        Assert.DoesNotContain("شرکت آلفا", text);
        using (var pdf = PdfReader.Open(bytes))
        {
            var page = pdf.GetPage(1);
            Assert.True(page.Width > page.Height);
            Assert.Empty(page.GetHyperlinks());                                           // no QR to check
        }
        Assert.Equal(before, await Count("select count(*) from forms.record_prints", new { }));
    }

    // ------------------------------------------------------------------------------------------------ verification

    [DbFact]
    public async Task VerificationChecksThePrintsHashWithoutRevealingData()
    {
        var s = await Init();
        var created = await FormsKit.Create(s.Admin, s.FormId, Loan("شرکت گاما"));
        var rid = Guid.Parse(created["id"]!.GetValue<string>());
        var (bytes, row) = await Print(s.Admin, s.FormId, rid);
        var url = QrUrl(bytes);
        Assert.StartsWith("http://localhost/verify/", url, StringComparison.Ordinal);
        Has(PdfText.All(bytes), "صحت‌سنجی این سند: " + url);
        var token = TokenOf(url);
        Assert.Equal(43, token.Length);

        // anyone, signed in or not: the print is genuine and the record is as printed — and nothing of its data
        var check = await Verify(token);
        Assert.Equal(["deleted", "form", "number", "organization", "printedAt", "printedAtText", "recordVersion", "unchanged", "valid"],
            check.Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.True(check["valid"]!.GetValue<bool>());
        Assert.Equal(FormTitle, check["form"]!.GetValue<string>());
        Assert.Equal(created["number"]!.GetValue<string>(), check["number"]!.GetValue<string>());
        Assert.Equal(1, check["recordVersion"]!.GetValue<int>());
        Assert.True(check["unchanged"]!.GetValue<bool>());
        Assert.False(check["deleted"]!.GetValue<bool>());
        Assert.Equal(Jalali.Format(row.PrintedAt, withTime: true, persianDigits: true), check["printedAtText"]!.GetValue<string>());
        var said = string.Join("\n", check.Select(p => p.Value is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : p.Value?.ToJsonString()));
        foreach (var secret in new[] { "شرکت گاما", "0499370899", "محرمانه", "مدیر سامانه", "25000000", "۲۵٬۰۰۰٬۰۰۰" })
            Assert.DoesNotContain(secret, said);

        // a token changed by one character, made up or of another site is not a print of this server
        var flipped = token[..30] + (token[30] == 'A' ? 'Q' : 'A') + token[31..];
        foreach (var wrong in new[] { flipped, "abc", PrintSeal.Token(Guid.CreateVersion7(), row.ContentHash), new string('A', 43) })
        {
            var refused = await Verify(wrong);
            Assert.False(refused["valid"]!.GetValue<bool>());
            Assert.Single(refused);
        }

        // the record changed since: still a genuine print, of a version that is no longer the record's
        var view = await s.Admin.GetJson($"/api/forms/{s.FormId}/records/{rid}");
        await s.Admin.PutJson($"/api/forms/{s.FormId}/records/{rid}", new { data = new { customer = "شرکت گاما (اصلاح)" }, version = view["record"]!["version"]!.GetValue<int>() });
        var changed = await Verify(token);
        Assert.True(changed["valid"]!.GetValue<bool>());
        Assert.False(changed["unchanged"]!.GetValue<bool>());
        Assert.Equal(1, changed["recordVersion"]!.GetValue<int>());
        // printed again: the new print is of the record as it is
        var (again, _) = await Print(s.Admin, s.FormId, rid);
        var now = await Verify(TokenOf(QrUrl(again)));
        Assert.True(now["unchanged"]!.GetValue<bool>());
        Assert.Equal(2, now["recordVersion"]!.GetValue<int>());

        // a print made under another master key cannot be compared again: whether it changed is not known
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("update forms.record_prints set key_id = 'another-key' where id = @id", new { id = row.Id });
        var otherKey = await Verify(token);
        Assert.True(otherKey["valid"]!.GetValue<bool>());
        Assert.Null(otherKey["unchanged"]);

        // the record deleted: the print stays genuine, the record is gone
        Assert.Equal(200, await s.Admin.DeleteAsync($"/api/forms/{s.FormId}/records/{rid}").Status());
        var deleted = await Verify(TokenOf(QrUrl(again)));
        Assert.True(deleted["valid"]!.GetValue<bool>());
        Assert.True(deleted["deleted"]!.GetValue<bool>());
        Assert.False(deleted["unchanged"]!.GetValue<bool>());
        // a deleted record is not printed
        Assert.Equal(404, await TryPrint(s.Admin, s.FormId, rid).Status());
    }

    [DbFact]
    public async Task TheQrOpensTheServersOwnAddressWhateverHostTheRequestNames()
    {
        var s = await Init();
        var rid = Guid.Parse((await FormsKit.Create(s.Admin, s.FormId, Loan("شرکت میزبان")))["id"]!.GetValue<string>());
        async Task<string> PrintAt(string host)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/api/forms/{s.FormId}/records/{rid}/print")
            {
                Content = JsonContent.Create(new { templateId = (Guid?)null }),
            };
            request.Headers.Host = host;
            var r = await s.Admin.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var bytes = await r.Content.ReadAsByteArrayAsync();
            var url = QrUrl(bytes);
            Has(PdfText.All(bytes), "صحت‌سنجی این سند: " + url);
            return url;
        }

        // whoever sends the request names its Host: without the «عمومی» settings' address the QR opens the name setup gave
        // the server (here localhost, which listens on no port of its own), never the one the request names
        Assert.StartsWith("http://localhost/verify/", await PrintAt("evil.example"), StringComparison.Ordinal);
        var settings = app.Services.GetRequiredService<SettingsService>();
        var before = (await settings.Get<GeneralSettings>()).PublicUrl;
        await settings.Update<GeneralSettings>(g => g.PublicUrl = "https://raval.bank.local/", null);
        try
        {
            Assert.StartsWith("https://raval.bank.local/verify/", await PrintAt("evil.example"), StringComparison.Ordinal);
        }
        finally
        {
            await settings.Update<GeneralSettings>(g => g.PublicUrl = before, null);
        }
    }

    // ------------------------------------------------------------------------------------------------ archived workspaces

    [DbFact]
    public async Task ArchivedWorkspacePrintsItsRecordsButTakesNoTemplates()
    {
        var s = await Init();
        var ws = await FormsKit.Workspace(s.Admin, "prints_old");
        var formId = await NewForm(s.Admin, ws, "old_loans", """{"components":[{"type":"text","key":"customer","label":"نام مشتری"}]}""");
        var rid = Guid.Parse((await FormsKit.Create(s.Admin, formId, new { customer = "شرکت دلتا" }))["id"]!.GetValue<string>());
        var url = $"/api/forms/{formId}/print-templates";
        var tid = Guid.Parse((await s.Admin.PostJson(url, new { name = "رسید بایگانی", body = Body("""{"type":"heading","text":"رسید {{customer}}"}""") }))["id"]!.GetValue<string>());
        var (before, _) = await Print(s.Admin, formId, rid);
        Assert.Equal(HttpStatusCode.OK, (await s.Admin.PostAsync($"/api/workspaces/{ws}/archive", null)).StatusCode);

        // a record of an archived workspace stays readable, and so printable — by the form's templates, or every field: a print
        // changes nothing of the workspace (the print kept is the log of a read, as its audit is)
        var (bytes, row) = await Print(s.Admin, formId, rid);
        Has(PdfText.All(bytes), "شرکت دلتا");
        var (byTemplate, _) = await Print(s.Admin, formId, rid, tid);
        Has(PdfText.All(byTemplate), "رسید شرکت دلتا");
        Assert.Equal(3, (await s.Admin.GetJson($"/api/forms/{formId}/records/{rid}/prints")).AsArray().Count);
        Assert.Equal(3, await Count("select count(*) from core.audit_log where action = 'record.printed' and object_id = @rid", new { rid = rid.ToString() }));
        Assert.Equal(1, row.RecordVersion);
        foreach (var print in new[] { before, bytes }) Assert.True((await Verify(TokenOf(QrUrl(print))))["valid"]!.GetValue<bool>());

        // its templates are its form's design: frozen with it
        foreach (var refused in new[]
                 {
                     await s.Admin.PostAsJsonAsync(url, new { name = "قالب", body = Body("""{"type":"fields"}""") }),
                     await s.Admin.PutAsJsonAsync($"{url}/{tid}", new { name = "رسید", body = Body("""{"type":"fields"}""") }),
                     await s.Admin.DeleteAsync($"{url}/{tid}"),
                 })
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Equal(WorkspaceGuard.Code, (await FormsKit.ErrorBody(refused))["code"]!.GetValue<string>());
        }
        Assert.Equal("رسید بایگانی", Assert.Single((await s.Admin.GetJson(url)).AsArray())!["name"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------------------------------------ the seal (no database)

    private static RecordRow Row(string json, int version = 3, string status = "submitted", string? number = "LN-1405-0007") => new()
    {
        Id = new Guid("0195f0aa-0000-7000-8000-000000000001"), FormId = new Guid("0195f0aa-0000-7000-8000-000000000002"), FormVersion = 2,
        Version = version, Status = status, Number = number, Data = JsonNode.Parse(json)!.AsObject(),
    };

    [Fact]
    public void SealHashesTheRecordVersionCanonicallyUnderTheServersKey()
    {
        var seal = new PrintSeal(new RavalOptions { Security = { MasterKey = SecretProtector.NewKey() } });
        const string data = """{"b":1.50,"a":"نام \"x\"","c":{"z":[1,2],"y":null}}""";
        var row = Row(data);
        // the same version whatever the order of its keys
        var reordered = Row("""{"c":{"y":null,"z":[1,2]},"a":"نام \"x\"","b":1.50}""");
        Assert.Equal(PrintSeal.Canonical(row), PrintSeal.Canonical(reordered));
        Assert.Equal(seal.Hash(row), seal.Hash(reordered));
        Assert.Equal("""raval-record/1|0195f0aa-0000-7000-8000-000000000002|0195f0aa-0000-7000-8000-000000000001|3|2|"LN-1405-0007"|"submitted"|{"a":"نام \"x\"","b":1.50,"c":{"y":null,"z":[1,2]}}""",
            PrintSeal.Canonical(row));
        // any change of the version, its status, number or data is another hash
        foreach (var other in new[] { Row(data, version: 4), Row(data, status: "draft"), Row(data, number: null), Row("""{"b":1.5,"a":"نام \"x\"","c":{"z":[1,2],"y":null}}"""),
                     Row("""{"b":1.50,"a":"نام \"x\"","c":{"z":[2,1],"y":null}}""") })
            Assert.NotEqual(seal.Hash(row), seal.Hash(other));

        // another server's key makes another hash, and says so by its id
        var another = new PrintSeal(new RavalOptions { Security = { MasterKey = SecretProtector.NewKey() } });
        Assert.NotEqual(seal.KeyId, another.KeyId);
        Assert.NotEqual(seal.Hash(row), another.Hash(row));
        // without a master key there is no print to check: refused in Persian
        var none = new PrintSeal(new RavalOptions { Security = { MasterKey = null } });
        Assert.Null(none.KeyId);
        var e = Assert.Throws<ApiException>(() => none.Hash(row));
        Assert.Equal(503, e.Status);
        Assert.Equal("no_master_key", e.Code);

        // the token: the print's id and the hash's first half, base64url
        var id = Guid.CreateVersion7();
        var hash = seal.Hash(row);
        var token = PrintSeal.Token(id, hash);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
        Assert.True(PrintSeal.TryRead(token, out var back, out var part));
        Assert.Equal(id, back);
        Assert.True(PrintSeal.Matches(hash, part));
        Assert.False(PrintSeal.Matches(seal.Hash(Row(data, version: 4)), part));
        foreach (var wrong in new[] { "", "abc", token + "AAAA", "!" + token[1..], new string('A', 100) })
            Assert.False(PrintSeal.TryRead(wrong, out _, out _));
    }
}
