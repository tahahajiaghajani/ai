using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;
using static Raval.Tests.Demo.DemoScenario;
using DocsApi = Raval.Tests.Documents.DocsApi;
using FormsKit = Raval.Tests.Forms.FormsKit;

namespace Raval.Tests.Demo;

/// <summary>
/// The workspace «مدیریت اسناد و مکاتبات» (docs/spec/DEMO.md §4.6, §4.7) on a seeded TestApp: its three libraries with
/// their own permissions and classification (a person outside legal, finance and the managers never reads a contract;
/// the AI of every library is off until the administrator switches it on, never the contracts'), its Persian sample
/// documents read back and found by search once indexed, and every process along its presentation path as the people
/// themselves, over HTTP — each step in exactly the expected person's kartable — with its rework or reject path: a
/// document sent back for correction and, when confidential, through legal; an incoming letter routed to the receiving
/// unit's manager, then to the person referred to and back; a loan of a confidential document through legal, refused by
/// the manager or not found in the archive.
/// </summary>
public sealed class DemoEdmsTests(DemoFixture demo, ITestOutputHelper output) : IClassFixture<DemoFixture>
{
    private DemoScenario S => demo.Scenario;
    private Raval.Core.Data.Db Db => demo.App.Database.Db;
    private static readonly HttpStatusCode[] Refused = [HttpStatusCode.Forbidden, HttpStatusCode.NotFound];

    // ============================================================================================ helpers
    /// <summary>A PDF the person uploads (POST /api/files), as a file field's value.</summary>
    private async Task<JsonObject> UploadPdf(string username, string name, string title)
    {
        var id = await FormsKit.Upload(await S.As(username), name, DemoFiles.Pdf(title, "متن نمونه برای آزمون نسخهٔ نمایشی."), DemoFiles.PdfType);
        return new JsonObject { ["id"] = id.ToString(), ["name"] = name };
    }

    private async Task<ScenarioCase> SendForApproval(string initiator, string title, string type, string unit, string confidentiality) =>
        await S.Start(initiator, DemoEdms.ApprovalKey, new JsonObject
        {
            ["docTitle"] = title, ["docType"] = type, ["revision"] = 1, ["ownerUnit"] = await S.UnitValue(unit), ["confidentiality"] = confidentiality,
            ["summary"] = "نسخهٔ نخست سند برای تأیید و انتشار.", ["docFile"] = await UploadPdf(initiator, "پیش‌نویس.pdf", title), ["validUntil"] = Day(365),
            ["keywords"] = "آزمون",
        });

    /// <summary>Registers an incoming letter for the unit (the form's default dates its registration today).</summary>
    private async Task<ScenarioCase> Register(string registrar, string unit, string subject, string urgency = "normal") =>
        await S.Start(registrar, DemoEdms.LetterKey, new JsonObject
        {
            ["senderOrg"] = "سازمان نمونهٔ فرستنده", ["senderLetterNo"] = "۱۰۰/۱۴۰۵", ["senderLetterDate"] = Day(-1), ["urgency"] = urgency,
            ["subject"] = subject, ["summary"] = "خلاصهٔ نامه برای آزمون.", ["classification"] = "normal", ["receivingUnit"] = await S.UnitValue(unit),
            ["letterScan"] = await UploadPdf(registrar, "نامه.pdf", subject),
        });

    private Task<ScenarioCase> AskToBorrow(string initiator, string title, int days = 5) =>
        S.Start(initiator, DemoEdms.LoanKey, new
        {
            documentTitle = title, documentNumber = "آ/۱۴۰۵/۰۰۱", copyType = "physical", neededOn = Day(1), days, reason = "بررسی سوابق برای آزمون",
        });

    /// <summary>A sample document of the workspace's libraries by its title.</summary>
    private async Task<Guid> DocumentId(string title) =>
        await Db.Scalar<Guid?>("""
            select d.id from docs.documents d join docs.libraries l on l.id = d.library_id
            where d.title = @title and l.key like 'edms-%' and d.deleted_at is null order by d.created_at, d.id limit 1
            """, new { title }) ?? throw new Xunit.Sdk.XunitException($"no document «{title}»");

    private async Task<Guid> LibraryId(string key) => await Db.Scalar<Guid>("select id from docs.libraries where key = @key", new { key });

    /// <summary>The documents a header search (GET /api/search) shows the person.</summary>
    private async Task<List<Guid>> HeaderSearch(string username, string q)
    {
        var json = await (await S.As(username)).GetJson($"/api/search?q={Uri.EscapeDataString(q)}");
        var docs = json["groups"]!.AsArray().FirstOrDefault(g => g!["kind"]!.GetValue<string>() == "documents");
        return docs is null ? [] : [.. docs["items"]!.AsArray().Select(i => Guid.Parse(i!["id"]!.GetValue<string>()))];
    }

    private async Task<HttpStatusCode> Read(string username, string url) => (await (await S.As(username)).GetAsync(url)).StatusCode;

    private static JsonNode States(JsonNode page) => page["form"]!["fieldStates"]!;

    private static string JalaliText(string isoDay)
    {
        var d = DateOnly.ParseExact(isoDay, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var (y, m, dd) = Jalali.ToJalali(d.Year, d.Month, d.Day);
        return PersianText.ToPersianDigits(string.Create(CultureInfo.InvariantCulture, $"{y:0000}/{m:00}/{dd:00}"));
    }

    // ============================================================================================ what is published
    [DbFact]
    public async Task EveryEdmsFormAndProcessIsPublishedAndLintClean()
    {
        var admin = await S.As(DemoSeeder.AdminUsername);
        var ws = await Db.One<(Guid Id, string Name, string Color, string Icon)>("select id, name, color, icon from core.workspaces where key = @key",
            new { key = DemoEdms.WorkspaceKey });
        Assert.Equal((DemoEdms.WorkspaceName, "orange", "folder-open"), (ws.Name, ws.Color, ws.Icon));
        foreach (var key in new[] { DemoEdms.ApprovalKey, DemoEdms.LetterKey, DemoEdms.LoanKey })
        {
            var f = await Db.One<(Guid Id, string Status, Guid Workspace, string Schema)>("""
                select f.id, f.status, f.workspace_id, v.schema::text from forms.forms f join forms.form_versions v on v.form_id = f.id and v.version = f.current_version
                where f.key = @key and f.deleted_at is null
                """, new { key });
            Assert.Equal(("published", ws.Id), (f.Status, f.Workspace));
            var lint = await admin.PostJson("/api/forms/lint", new { schema = JsonNode.Parse(f.Schema), formId = f.Id });
            Assert.True(lint["issues"]!.AsArray().Count == 0, $"form «{key}»: {lint["issues"]!.ToJsonString()}");
            var fields = JsonNode.Parse(f.Schema)!["components"]!.AsArray().Count;
            Assert.True(key == DemoEdms.LetterKey ? fields >= 16 : fields is >= 8 and <= 16, $"form «{key}» has {fields} fields");

            var p = await Db.One<(Guid Id, string Status, Guid Workspace, string Xml)>("""
                select p.id, p.status, p.workspace_id, v.bpmn_xml from bpm.processes p join bpm.process_versions v on v.process_id = p.id and v.version = p.current_version
                where p.key = @key and p.deleted_at is null
                """, new { key });
            Assert.Equal(("published", ws.Id), (p.Status, p.Workspace));
            var issues = (await admin.PostJson($"/api/processes/{p.Id}/lint", new { xml = p.Xml }))["issues"]!.AsArray()
                .Where(i => i!["severity"]!.GetValue<string>() is "error" or "warning").ToList();
            Assert.True(issues.Count == 0, $"process «{key}»: {string.Join(" | ", issues.Select(i => i!.ToJsonString()))}");
        }
    }

    [DbFact]
    public async Task TheEdmsPeopleAreToldWhatToTryThere()
    {
        var hints = (await Db.Query<(string User, string? Hints)>("select username::text, (attributes->'demoHint')::text from iam.users where demo"))
            .ToDictionary(x => x.User, x => x.Hints);
        foreach (var person in DemoEdms.People)
            Assert.Contains(DemoEdms.HintName, JsonNode.Parse(hints[person] ?? "[]")!.AsArray().Select(x => x!.GetValue<string>()));
    }

    // ============================================================================================ libraries
    [DbFact]
    public async Task TheThreeLibrariesKeepTheirOwnPermissionsAndTheirAiIsOffUntilTheAdministratorSwitchesItOn()
    {
        var libraries = (await Db.Query<(Guid Id, string Key, string Name)>("""
            select l.id, l.key, l.name from docs.libraries l join core.workspaces w on w.id = l.workspace_id
            where w.key = @key and l.deleted_at is null order by l.created_at, l.id
            """, new { key = DemoEdms.WorkspaceKey })).ToList();
        Assert.Equal(
            [(DemoEdms.Libraries.PoliciesKey, DemoEdms.Libraries.PoliciesName), (DemoEdms.Libraries.ContractsKey, DemoEdms.Libraries.ContractsName),
             (DemoEdms.Libraries.LettersKey, DemoEdms.Libraries.LettersName)],
            libraries.Select(l => (l.Key, l.Name)));
        var admin = await S.As(DemoSeeder.AdminUsername);
        foreach (var (id, key, _) in libraries)
        {
            var l = await admin.GetJson($"/api/libraries/{id}");
            Assert.False(l["settings"]!["aiEnabled"]!.GetValue<bool>(), key);
            Assert.False(string.IsNullOrEmpty(l["aiOff"]?.GetValue<string>()), key);
            Assert.True(l["uniquePermissions"]!.GetValue<bool>(), key);
            Assert.Equal(key == DemoEdms.Libraries.ContractsKey ? "confidential" : "internal", l["settings"]!["sensitivity"]!.GetValue<string>());
        }
        // the sample documents, each in its own place, in the order they were filed (ids grow in it; their dates are the
        // sample's own, weeks apart: DemoTimes)
        var documents = await Db.Query<(string Library, string Folder, string Title)>("""
            select l.key, coalesce(f.name, ''), d.title from docs.documents d join docs.libraries l on l.id = d.library_id
            left join docs.folders f on f.id = d.folder_id
            where l.key like 'edms-%' and d.deleted_at is null order by d.id
            """);
        Assert.Equal(
            [(DemoEdms.Libraries.PoliciesKey, DemoEdms.Libraries.RegulationsFolder, DemoEdms.Papers.LeavePolicy.Title),
             (DemoEdms.Libraries.PoliciesKey, DemoEdms.Libraries.InstructionsFolder, DemoEdms.Papers.SecurityPolicy.Title),
             (DemoEdms.Libraries.PoliciesKey, DemoEdms.Libraries.ProceduresFolder, DemoEdms.Papers.ProjectMethod.Title),
             (DemoEdms.Libraries.PoliciesKey, DemoEdms.Libraries.InstructionsFolder, DemoEdms.Papers.RecordsRetention.Title),
             (DemoEdms.Libraries.ContractsKey, "", DemoEdms.Papers.SupportContract.Title),
             (DemoEdms.Libraries.LettersKey, DemoEdms.Libraries.OutgoingFolder, DemoEdms.Papers.AuditReply.Subject)],
            documents.Take(6));

        // the policies are everyone's to read; the contract only legal's, finance's and the managers'; the letters the secretariat's
        var policy = await DocumentId(DemoEdms.Papers.LeavePolicy.Title);
        var contract = await DocumentId(DemoEdms.Papers.SupportContract.Title);
        var letter = await DocumentId(DemoEdms.Papers.AuditReply.Subject);
        foreach (var u in new[] { "pm.hosseini", "dev.ghasemi", "sec.archive", "fin.acc" })
            Assert.Equal(HttpStatusCode.OK, await Read(u, $"/api/documents/{policy}"));
        foreach (var u in new[] { "legal.head", "fin.deputy", "fin.acc", "fin.treasury", "ceo", "sec.head", "hr.head" })
            Assert.True(await Read(u, $"/api/documents/{contract}") == HttpStatusCode.OK, $"{u} reads the contract");
        foreach (var u in new[] { "pm.hosseini", "pm.mohammadi", "dev.ghasemi", "hr.expert", "sec.archive" })
        {
            Assert.Contains(await Read(u, $"/api/documents/{contract}"), Refused);
            Assert.Contains(await Read(u, $"/api/documents/{contract}/content"), Refused);
            Assert.Contains(await Read(u, $"/api/libraries/{await LibraryId(DemoEdms.Libraries.ContractsKey)}"), Refused);
        }
        Assert.Equal(HttpStatusCode.OK, await Read("sec.archive", $"/api/documents/{letter}"));
        foreach (var u in new[] { "pm.hosseini", "fin.acc", "legal.head" })
            Assert.Contains(await Read(u, $"/api/documents/{letter}"), Refused);

        // who keeps each library: a reader cannot add to it
        var pdf = DemoFiles.Pdf("سند آزمون", "متن سند آزمون.");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await DocsApi.UploadRaw(await S.As("pm.hosseini"), await LibraryId(DemoEdms.Libraries.PoliciesKey), "آزمون.pdf", pdf)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await DocsApi.UploadRaw(await S.As("fin.acc"), await LibraryId(DemoEdms.Libraries.ContractsKey), "آزمون.pdf", pdf)).StatusCode);
        Assert.Contains((await DocsApi.UploadRaw(await S.As("dev.ghasemi"), await LibraryId(DemoEdms.Libraries.LettersKey), "آزمون.pdf", pdf)).StatusCode, Refused);

        // the guide's way to show answers from the documents: the administrator reviews who reads the policies and switches
        // their AI on — sending the library's whole settings back, as its settings page does; the secretariat, who keeps the
        // library, may not; the contracts' never (confidential). The test switches it off again whatever happens.
        var (policies, contracts) = (libraries[0].Id, libraries[1].Id);
        var settings = (await admin.GetJson($"/api/libraries/{policies}"))["settings"]!.AsObject();
        settings["aiEnabled"] = true;
        Assert.Equal(HttpStatusCode.Forbidden, (await (await S.As("sec.head")).PutAsJsonAsync($"/api/libraries/{policies}", new { settings })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Read("sec.head", $"/api/libraries/{policies}/ai-review"));
        Assert.True((await admin.GetJson($"/api/libraries/{policies}/ai-review"))["readers"]!.GetValue<int>() >= DemoEdms.People.Length);
        try
        {
            await admin.PutJson($"/api/libraries/{policies}", new { settings });
            var opened = await admin.GetJson($"/api/libraries/{policies}");
            Assert.True(opened["settings"]!["aiEnabled"]!.GetValue<bool>());
            Assert.Null(opened["aiOff"]?.GetValue<string>());
            Assert.Equal(5, opened["settings"]!["columns"]!.AsArray().Count);
            var closed = (await admin.GetJson($"/api/libraries/{contracts}"))["settings"]!.AsObject();
            closed["aiEnabled"] = true;
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"/api/libraries/{contracts}", new { settings = closed })).StatusCode);
            await DocsApi.WaitJobs(demo.App);
        }
        finally
        {
            settings["aiEnabled"] = false;
            await admin.PutJson($"/api/libraries/{policies}", new { settings });
            await DocsApi.WaitJobs(demo.App);
        }
        Assert.False((await admin.GetJson($"/api/libraries/{policies}"))["settings"]!["aiEnabled"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task TheSampleDocumentsAreReadBackAndFoundByAPersianWordOnlyByTheirReaders()
    {
        await DocsApi.WaitJobs(demo.App);
        var reader = await S.As("legal.head");
        foreach (var paper in new[] { DemoEdms.Papers.LeavePolicy, DemoEdms.Papers.SecurityPolicy, DemoEdms.Papers.ProjectMethod,
                     DemoEdms.Papers.RecordsRetention, DemoEdms.Papers.SupportContract })
        {
            var content = await reader.GetJson($"/api/documents/{await DocumentId(paper.Title)}/content");
            Assert.Equal("indexed", content["indexStatus"]!.GetValue<string>());
            Assert.True(content["pages"]!.GetValue<int>() >= 2, $"«{paper.Title}» has {content["pages"]} pages");
            var headings = content["chunks"]!.AsArray().Select(c => c!["heading"]?.GetValue<string>() ?? "").ToList();
            Assert.True(headings.Any(h => h.Contains("ماده ۱", StringComparison.Ordinal)), $"«{paper.Title}»: {string.Join(" | ", headings)}");
            output.WriteLine($"{paper.Title}: {content["pages"]} pages, {headings.Count} chunks");
        }

        var retention = await DocumentId(DemoEdms.Papers.RecordsRetention.Title);
        var security = await DocumentId(DemoEdms.Papers.SecurityPolicy.Title);
        var leave = await DocumentId(DemoEdms.Papers.LeavePolicy.Title);
        var contract = await DocumentId(DemoEdms.Papers.SupportContract.Title);
        // a word of the body, by anyone who reads the policies (the AI is off: plain full-text search)
        Assert.Equal([retention], DocsApi.DocumentIds(await DocsApi.Search(await S.As("pm.hosseini"), DemoEdms.Papers.RetentionWord)));
        Assert.Contains(retention, await HeaderSearch("pm.hosseini", DemoEdms.Papers.RetentionWord));
        Assert.Equal([security], DocsApi.DocumentIds(await DocsApi.Search(await S.As("dev.ghasemi"), DemoEdms.Papers.SecurityWord)));
        Assert.Contains(security, await HeaderSearch("dev.ghasemi", DemoEdms.Papers.SecurityWord));
        Assert.Contains(leave, DocsApi.DocumentIds(await DocsApi.Search(await S.As("hr.expert"), "مرخصی استعلاجی")));
        // the contract is found by its readers only
        Assert.Contains(contract, DocsApi.DocumentIds(await DocsApi.Search(await S.As("legal.head"), DemoEdms.Papers.ContractWord)));
        Assert.Contains(contract, await HeaderSearch("fin.deputy", DemoEdms.Papers.ContractWord));
        foreach (var u in new[] { "dev.ghasemi", "pm.hosseini", "sec.archive" })
        {
            Assert.DoesNotContain(contract, DocsApi.DocumentIds(await DocsApi.Search(await S.As(u), DemoEdms.Papers.ContractWord)));
            Assert.DoesNotContain(contract, await HeaderSearch(u, DemoEdms.Papers.ContractWord));
        }
    }

    [DbFact]
    public void TheSamplePapersAreFictionalPersianPdfsOfAFewPages()
    {
        foreach (var paper in new[] { DemoEdms.Papers.LeavePolicy, DemoEdms.Papers.SecurityPolicy, DemoEdms.Papers.ProjectMethod,
                     DemoEdms.Papers.RecordsRetention, DemoEdms.Papers.SupportContract })
        {
            var pdf = paper.ToPdf();
            PdfText.IsPdf(pdf);
            using var doc = UglyToad.PdfPig.PdfDocument.Open(pdf);
            Assert.True(doc.NumberOfPages >= 2, $"«{paper.Title}» has {doc.NumberOfPages} pages");
            var text = PdfText.All(pdf);
            Assert.Contains(paper.Title, text);
            Assert.Contains("ماده ۱", text);
            Assert.Contains("سند ساختگی", text);
            Assert.Contains(PersianText.ToPersianDigits(string.Create(CultureInfo.InvariantCulture, $"صفحهٔ 1 از {doc.NumberOfPages}")), text);
        }
        var letter = PdfText.All(DemoEdms.Papers.AuditReply.ToPdf());
        Assert.Contains(DemoEdms.Papers.AuditReply.Subject, letter);
        Assert.Contains(DemoEdms.Papers.AuditorName, letter);
    }

    // ============================================================================================ تأیید و انتشار سند
    [DbFact]
    public async Task ADocumentIsReviewedApprovedByItsUnitsManagerAndPublishedByTheSecretariat()
    {
        var c = await SendForApproval("hr.expert", "دستورالعمل اضافه‌کار", "instruction", "hr-personnel", "internal");
        Assert.StartsWith("DA-", c.Number);
        Assert.Equal("دستورالعمل اضافه‌کار (ویرایش ۱)", (await S.CasePage(c))["instance"]!["title"]!.GetValue<string>());
        // any of the reviewers takes it; the publishing fields are not theirs
        var review = await S.ExpectQueue(c, DemoEdms.DocApproval.Review, "dev.head", "hr.head", "legal.head");
        var page = await S.TaskPage("legal.head", review);
        Assert.All(DemoEdms.DocApproval.PublishFields, f => Assert.Equal("hidden", States(page)[f]!.GetValue<string>()));
        Assert.Equal("readonly", States(page)["docTitle"]!.GetValue<string>());
        Assert.Equal("دستورالعمل اضافه‌کار", page["form"]!["data"]!["docTitle"]!.GetValue<string>());
        await S.Complete("legal.head", review, "approve");
        // the manager of the unit that owns the document
        await S.Step(c, DemoEdms.DocApproval.OwnerApproval, "hr.head", "approve");
        // not confidential: no legal step; the secretariat gives it its number
        var publish = await S.ExpectTask(c, DemoEdms.DocApproval.Publish, "sec.head");
        Assert.Equal("required", States(await S.TaskPage("sec.head", publish))["docNumber"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("sec.head", publish, data: new { publishedOn = Day(0) })).StatusCode);
        await S.Complete("sec.head", publish, data: new { docNumber = "دس/۱۴۰۵/۰۲۰", publishedOn = Day(0) });
        await S.ExpectEnd(c, DemoEdms.DocApproval.Published);
        Assert.Equal(0, await Db.Scalar<long>("select count(*) from bpm.tasks where instance_id = @id and node_id = 'legal'", new { id = c.Id }));
        await S.ExpectNotified("hr.expert", c, "منتشر شد");
        await S.ExpectNotified("legal.head", c, "دس/۱۴۰۵/۰۲۰");
    }

    [DbFact]
    public async Task AConfidentialDocumentSentBackForCorrectionReturnsToTheReviewAndGoesThroughLegal()
    {
        var c = await SendForApproval("fin.acc", "دستورالعمل تنخواه‌گردان", "instruction", "fin", "confidential");
        var review = await S.ExpectQueue(c, DemoEdms.DocApproval.Review, "dev.head", "hr.head", "legal.head");
        // sending it back needs the reason
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("dev.head", review, DemoEdms.DocApproval.Revise)).StatusCode);
        await S.Complete("dev.head", review, DemoEdms.DocApproval.Revise, comment: "سقف تنخواه هر واحد را در ماده ۳ بنویسید.");
        // the initiator corrects it: every field of the start may change, the publishing fields stay hidden
        var fix = await S.ExpectTask(c, DemoEdms.DocApproval.Fix, "fin.acc");
        var page = await S.TaskPage("fin.acc", fix);
        Assert.Equal("editable", States(page)["summary"]!.GetValue<string>());
        Assert.Equal("hidden", States(page)["docNumber"]!.GetValue<string>());
        await S.Complete("fin.acc", fix, data: new
        {
            summary = "سقف تنخواه هر واحد در ماده ۳ آمد.", docFile = await UploadPdf("fin.acc", "پیش‌نویس-اصلاح‌شده.pdf", "دستورالعمل تنخواه‌گردان"),
        });
        // back to the reviewers, then the unit's manager, then legal because it is confidential
        await S.Complete("hr.head", await S.ExpectQueue(c, DemoEdms.DocApproval.Review, "dev.head", "hr.head", "legal.head"), "approve");
        await S.Step(c, DemoEdms.DocApproval.OwnerApproval, "fin.deputy", "approve");
        await S.Step(c, DemoEdms.DocApproval.LegalApproval, "legal.head", "approve", comment: "از نظر حقوقی مانعی ندارد.");
        await S.Step(c, DemoEdms.DocApproval.Publish, "sec.head", data: new { docNumber = "دس/۱۴۰۵/۰۲۱", publishedOn = Day(0) });
        await S.ExpectEnd(c, DemoEdms.DocApproval.Published);
        Assert.Equal("سقف تنخواه هر واحد در ماده ۳ آمد.", (await S.Variables(c))["summary"]!.GetValue<string>());
    }

    [DbFact]
    public async Task ADocumentItsUnitsManagerRejectsEndsRejectedWithItsReason()
    {
        var c = await SendForApproval("pm.mohammadi", "روش اجرایی تحویل نرم‌افزار", "procedure", "it-pmo", "normal");
        await S.Complete("legal.head", await S.ExpectQueue(c, DemoEdms.DocApproval.Review, "dev.head", "hr.head", "legal.head"), "approve");
        var owner = await S.ExpectTask(c, DemoEdms.DocApproval.OwnerApproval, "pmo.head");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("pmo.head", owner, "reject")).StatusCode);
        await S.Complete("pmo.head", owner, "reject", comment: "این روش با روش اجرایی مدیریت پروژه‌ها هم‌پوشانی دارد.");
        await S.ExpectEnd(c, DemoEdms.Rejected);
        await S.ExpectNoTask(c, DemoEdms.DocApproval.Publish);
        await S.ExpectNotified("pm.mohammadi", c, "تأیید نشد");
    }

    [DbFact]
    public async Task TheUnitsManagerWhoSendsADocumentNeitherReviewsNorApprovesIt()
    {
        // hr.head is a reviewer and the manager of the unit that owns the document: the review is the other reviewers', and the
        // owner's approval goes to hr.head's own manager
        var c = await SendForApproval("hr.head", "آیین‌نامهٔ پاداش کارکنان", "regulation", "hr-personnel", "internal");
        await S.Complete("dev.head", await S.ExpectQueue(c, DemoEdms.DocApproval.Review, "dev.head", "legal.head"), "approve");
        await S.Step(c, DemoEdms.DocApproval.OwnerApproval, "hr.deputy", "approve");
        await S.ExpectTask(c, DemoEdms.DocApproval.Publish, "sec.head");
    }

    // ============================================================================================ نامهٔ وارده و ارجاع
    [DbFact]
    public async Task AnIncomingLetterGoesToTheReceivingUnitsManagerThenToWhomTheyReferItAndIsAnswered()
    {
        var c = await Register("sec.archive", "it-dev", "درخواست اتصال به درگاه پرداخت", "urgent");
        Assert.StartsWith("IL-", c.Number);
        Assert.Equal(Day(0), (await S.Variables(c))["registeredOn"]!.GetValue<string>());
        // the manager of the receiving unit refers it
        var referral = await S.ExpectTask(c, DemoEdms.Letter.Referral, "dev.head");
        var page = await S.TaskPage("dev.head", referral);
        Assert.Equal("required", States(page)["referTo"]!.GetValue<string>());
        Assert.Equal("readonly", States(page)["subject"]!.GetValue<string>());
        Assert.All(DemoEdms.Letter.ActionFields.Concat(DemoEdms.Letter.OutgoingFields), f => Assert.Equal("hidden", States(page)[f]!.GetValue<string>()));
        Assert.NotNull(page["form"]!["data"]!["letterScan"]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("dev.head", referral, data: new { managerNote = "بررسی شود." })).StatusCode);
        await S.Complete("dev.head", referral, data: new
        {
            referTo = await S.UserValue("dev.ghasemi"), managerNote = "پیش‌نویس پاسخ را با شرایط فنی اتصال آماده کنید.", replyDeadline = Day(3),
        });
        // the person referred to drafts the answer
        var action = await S.ExpectTask(c, DemoEdms.Letter.Action, "dev.ghasemi");
        var actionPage = await S.TaskPage("dev.ghasemi", action);
        Assert.Equal("required", States(actionPage)["draftReply"]!.GetValue<string>());
        Assert.Equal("readonly", States(actionPage)["managerNote"]!.GetValue<string>());
        Assert.Equal("hidden", States(actionPage)["outgoingNo"]!.GetValue<string>());
        await S.Complete("dev.ghasemi", action, data: new
        {
            draftReply = "اتصال پس از امضای قرارداد محرمانگی و آزمون در محیط آزمایشی ممکن است.", writtenReply = "yes",
            replyAttachment = await UploadPdf("dev.ghasemi", "پاسخ.pdf", "پیش‌نویس پاسخ"),
        });
        // the manager who referred it confirms the answer, then the secretariat sends the letter
        await S.Step(c, DemoEdms.Letter.Confirm, "dev.head", "approve");
        var outgoing = await S.ExpectTask(c, DemoEdms.Letter.Outgoing, "sec.head");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("sec.head", outgoing, data: new { sendMethod = "eLetter" })).StatusCode);
        await S.Complete("sec.head", outgoing, data: new { outgoingNo = "ص/۱۴۰۵/۳۰۵", sentOn = Day(0), sendMethod = "eLetter" });
        await S.ExpectEnd(c, DemoEdms.Letter.Replied);
        await S.ExpectNotified("sec.archive", c, "ص/۱۴۰۵/۳۰۵");
        await S.ExpectNotified("dev.ghasemi", c, "فرستاده شد");
    }

    [DbFact]
    public async Task AnAnswerTheManagerSendsBackReturnsToTheExpertAndALetterNeedingNoReplyIsArchived()
    {
        var c = await Register("sec.head", "fin", "اعلام نرخ کارمزد خدمات بانکی");
        await S.Step(c, DemoEdms.Letter.Referral, "fin.deputy", data: new { referTo = await S.UserValue("fin.treasury"), replyDeadline = Day(2) });
        await S.Step(c, DemoEdms.Letter.Action, "fin.treasury", data: new { draftReply = "نرخ‌ها در سامانه به‌روز شد.", writtenReply = "no" });
        var confirm = await S.ExpectTask(c, DemoEdms.Letter.Confirm, "fin.deputy");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("fin.deputy", confirm, DemoEdms.Letter.Revise)).StatusCode);
        await S.Complete("fin.deputy", confirm, DemoEdms.Letter.Revise, comment: "تاریخ اجرای نرخ‌های تازه را هم بنویسید.");
        // back to the expert, then to the manager again
        await S.Step(c, DemoEdms.Letter.Action, "fin.treasury",
            data: new { draftReply = "نرخ‌ها از نخستین روز ماه آینده در سامانه اجرا می‌شود.", writtenReply = "no" });
        await S.Step(c, DemoEdms.Letter.Confirm, "fin.deputy", "approve");
        // no written reply: acted on and archived, with no outgoing letter
        await S.ExpectEnd(c, DemoEdms.Letter.Archived);
        Assert.Equal(0, await Db.Scalar<long>("select count(*) from bpm.tasks where instance_id = @id and node_id = 'outgoing'", new { id = c.Id }));
        await S.ExpectNotified("sec.head", c, "بایگانی شد");
    }

    [DbFact]
    public async Task OnlyTheSecretariatRegistersLettersAndAnyoneAsksForApprovalOrALoan()
    {
        foreach (var u in new[] { "sec.head", "sec.archive" })
            Assert.Contains(DemoEdms.LetterKey, await S.Startable(u));
        foreach (var u in new[] { "pm.hosseini", "dev.head", "fin.deputy", "legal.head", "hr.expert" })
        {
            var startable = await S.Startable(u);
            Assert.DoesNotContain(DemoEdms.LetterKey, startable);
            Assert.Contains(DemoEdms.ApprovalKey, startable);
            Assert.Contains(DemoEdms.LoanKey, startable);
        }
        var letter = new
        {
            senderOrg = "سازمان نمونه", subject = "نامهٔ آزمون", classification = "normal", urgency = "normal", senderLetterNo = "۱", senderLetterDate = Day(-1),
            receivingUnit = await S.UnitValue("fin"),
        };
        Assert.Contains(await S.TryStart("pm.hosseini", DemoEdms.LetterKey, letter), Refused);
        Assert.Contains(await S.TryStart("fin.deputy", DemoEdms.LetterKey, letter), Refused);
        // a case's record is not made outside its process
        foreach (var key in new[] { DemoEdms.ApprovalKey, DemoEdms.LetterKey, DemoEdms.LoanKey })
        {
            var form = await Db.Scalar<Guid>("select id from forms.forms where key = @key", new { key });
            var direct = await (await S.As("pm.hosseini")).PostAsJsonAsync($"/api/forms/{form}/records", new { data = new { docTitle = "x", subject = "x", documentTitle = "x" } });
            Assert.Equal(HttpStatusCode.Forbidden, direct.StatusCode);
        }
    }

    // ============================================================================================ درخواست امانت سند
    [DbFact]
    public async Task ALoanIsApprovedByTheManagerHandedOverByTheArchiveAndReturnedOnTime()
    {
        var c = await AskToBorrow("dev.ghasemi", "پروندهٔ فنی سامانهٔ همراه‌بانک", days: 5);
        Assert.StartsWith("DL-", c.Number);
        Assert.Equal("امانت پروندهٔ فنی سامانهٔ همراه‌بانک", (await S.CasePage(c))["instance"]!["title"]!.GetValue<string>());
        // the requester's own manager
        var manager = await S.ExpectTask(c, DemoEdms.Loan.ManagerApproval, "dev.head");
        var managerPage = await S.TaskPage("dev.head", manager);
        Assert.All(DemoEdms.Loan.ArchiveFields, f => Assert.Equal("hidden", States(managerPage)[f]!.GetValue<string>()));
        await S.Complete("dev.head", manager, "approve");
        // the archivist finds it: its shelf is required once it is available
        var archive = await S.ExpectTask(c, DemoEdms.Loan.ArchiveReview, "sec.archive");
        Assert.Equal("required", States(await S.TaskPage("sec.archive", archive))["available"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await S.TryComplete("sec.archive", archive, data: new { available = "yes", docClassification = "internal" })).StatusCode);
        await S.Complete("sec.archive", archive, data: new { available = "yes", docClassification = "internal", shelf = "قفسهٔ ۳، ردیف ۲" });
        // internal: no legal step; the handover gives the return date
        await S.Step(c, DemoEdms.Loan.Handover, "sec.archive", data: new { handedOverOn = Day(0) });
        Assert.Equal(JalaliText(Day(5)), (await S.Variables(c))["returnDue"]!.GetValue<string>());
        await S.ExpectNotified("dev.ghasemi", c, "تحویل شما شد");
        // the return is due when the loan ends: as many calendar days as were asked for
        var giveBack = await S.ExpectTask(c, DemoEdms.Loan.Return, "sec.archive");
        var (created, due) = await Db.One<(DateTime Created, DateTime? Due)>("select created_at, due_at from bpm.tasks where id = @giveBack", new { giveBack });
        Assert.NotNull(due);
        Assert.InRange((due!.Value - created).TotalHours, 5 * 24 - 1, 5 * 24 + 1);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await S.TryComplete("sec.archive", giveBack, data: new { returnedOn = Day(-1), returnCondition = "intact" })).StatusCode);
        await S.Complete("sec.archive", giveBack, data: new { returnedOn = Day(0), returnCondition = "intact" });
        await S.ExpectEnd(c, DemoEdms.Loan.Returned);
        Assert.Equal(0, await Db.Scalar<long>("select count(*) from bpm.tasks where instance_id = @id and node_id = 'legal'", new { id = c.Id }));
    }

    [DbFact]
    public async Task ALoanOfAConfidentialDocumentGoesThroughLegal()
    {
        var c = await AskToBorrow("hr.expert", "پروندهٔ دعوای حقوقی کارمند پیشین", days: 2);
        await S.Step(c, DemoEdms.Loan.ManagerApproval, "hr.head", "approve");
        await S.Step(c, DemoEdms.Loan.ArchiveReview, "sec.archive", data: new { available = "yes", docClassification = "confidential", shelf = "گاوصندوق ۱" });
        var legal = await S.ExpectTask(c, DemoEdms.Loan.LegalApproval, "legal.head");
        Assert.Equal("readonly", States(await S.TaskPage("legal.head", legal))["docClassification"]!.GetValue<string>());
        await S.Complete("legal.head", legal, "approve", comment: "فقط برای مطالعه در محل.");
        await S.Step(c, DemoEdms.Loan.Handover, "sec.archive", data: new { handedOverOn = Day(0) });
        await S.Step(c, DemoEdms.Loan.Return, "sec.archive", data: new { returnedOn = Day(1), returnCondition = "intact" });
        await S.ExpectEnd(c, DemoEdms.Loan.Returned);
    }

    [DbFact]
    public async Task ALoanLegalOrTheManagerRefusesOrTheArchiveCannotFindEndsSo()
    {
        // legal refuses a confidential document
        var confidential = await AskToBorrow("pm.mohammadi", "قرارداد محرمانهٔ خرید تجهیزات", days: 3);
        await S.Step(confidential, DemoEdms.Loan.ManagerApproval, "pmo.head", "approve");
        await S.Step(confidential, DemoEdms.Loan.ArchiveReview, "sec.archive", data: new { available = "yes", docClassification = "confidential", shelf = "گاوصندوق ۲" });
        await S.Step(confidential, DemoEdms.Loan.LegalApproval, "legal.head", "reject", comment: "این قرارداد در جریان رسیدگی حقوقی است.");
        await S.ExpectEnd(confidential, DemoEdms.Rejected);
        await S.ExpectNotified("pm.mohammadi", confidential, "تأیید نشد");
        // the manager refuses
        var refused = await AskToBorrow("fin.treasury", "صورت‌حساب‌های سال ۱۳۹۸");
        var manager = await S.ExpectTask(refused, DemoEdms.Loan.ManagerApproval, "fin.deputy");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("fin.deputy", manager, "reject")).StatusCode);
        await S.Complete("fin.deputy", manager, "reject", comment: "نسخهٔ الکترونیکی در سامانهٔ مالی هست.");
        await S.ExpectEnd(refused, DemoEdms.Rejected);
        await S.ExpectNoTask(refused, DemoEdms.Loan.ArchiveReview);
        // the archive does not have it
        var missing = await AskToBorrow("dev.ghasemi", "نقشه‌های ساختمان قدیم");
        await S.Step(missing, DemoEdms.Loan.ManagerApproval, "dev.head", "approve");
        await S.Step(missing, DemoEdms.Loan.ArchiveReview, "sec.archive",
            data: new { available = "no", docClassification = "internal", archiveNote = "این پرونده در سال ۱۴۰۰ امحا شده است." });
        await S.ExpectEnd(missing, DemoEdms.Loan.Unavailable);
        await S.ExpectNotified("dev.ghasemi", missing, "در دسترس نیست");
    }

    // ============================================================================================ the sample cases (§4.7)
    [DbFact]
    public async Task TheSampleCasesEndOrWaitAsThePresentationShows()
    {
        async Task<List<(Guid Id, string Number, string Initiator, string Status, string? End)>> First(string key, int n) =>
            [.. await Db.Query<(Guid, string, string, string, string?)>("""
                select i.id, i.number, u.username::text, i.status, i.end_reason from bpm.instances i join bpm.processes p on p.id = i.process_id
                join iam.users u on u.id = i.initiator_id where p.key = @key order by i.started_at, i.id limit @n
                """, new { key, n })];
        var approvals = await First(DemoEdms.ApprovalKey, 3);
        Assert.Equal(
            [("hr.expert", "completed", DemoEdms.DocApproval.Published), ("fin.acc", "completed", DemoEdms.DocApproval.Published), ("pm.hosseini", "active", null)],
            approvals.Select(x => (x.Initiator, x.Status, x.End)));
        var letters = await First(DemoEdms.LetterKey, 5);
        Assert.Equal(
            [("sec.archive", "completed", DemoEdms.Letter.Replied), ("sec.head", "completed", DemoEdms.Letter.Replied), ("sec.archive", "completed", DemoEdms.Letter.Archived),
             ("sec.head", "completed", DemoEdms.Letter.Archived), ("sec.head", "active", null)],
            letters.Select(x => (x.Initiator, x.Status, x.End)));
        var loans = await First(DemoEdms.LoanKey, 4);
        Assert.Equal(
            [("pm.mohammadi", "completed", DemoEdms.Loan.Returned), ("fin.acc", "completed", DemoEdms.Loan.Returned), ("pm.hosseini", "completed", DemoEdms.Rejected),
             ("infra.head", "active", null)],
            loans.Select(x => (x.Initiator, x.Status, x.End)));

        // who did what: the corrected confidential document went through legal, the answer was sent back once, the
        // confidential loan went through legal
        async Task<List<(string Node, string? By, string? Outcome)>> Steps(Guid id) =>
            [.. await Db.Query<(string, string?, string?)>("""
                select t.node_id, u.username::text, t.outcome from bpm.tasks t left join iam.users u on u.id = t.completed_by
                where t.instance_id = @id and t.status = 'completed' order by t.completed_at, t.id
                """, new { id })];
        Assert.Equal(
            [("review", "legal.head", "approve"), ("owner", "hr.head", "approve"), ("publish", "sec.head", "done")],
            await Steps(approvals[0].Id));
        Assert.Equal(
            [("review", "dev.head", DemoEdms.DocApproval.Revise), ("fix", "fin.acc", "done"), ("review", "dev.head", "approve"), ("owner", "fin.deputy", "approve"),
             ("legal", "legal.head", "approve"), ("publish", "sec.head", "done")],
            await Steps(approvals[1].Id));
        Assert.Equal(
            [("referral", "it.deputy", "done"), ("action", "infra.head", "done"), ("confirm", "it.deputy", "approve"), ("outgoing", "sec.head", "done")],
            await Steps(letters[0].Id));
        Assert.Equal(
            [("referral", "fin.deputy", "done"), ("action", "fin.acc", "done"), ("confirm", "fin.deputy", "approve"), ("outgoing", "sec.head", "done")],
            await Steps(letters[1].Id));
        Assert.Equal(
            [("referral", "pmo.head", "done"), ("action", "pm.hosseini", "done"), ("confirm", "pmo.head", DemoEdms.Letter.Revise), ("action", "pm.hosseini", "done"),
             ("confirm", "pmo.head", "approve")],
            await Steps(letters[2].Id));
        Assert.Equal(
            [("referral", "hr.deputy", "done"), ("action", "hr.training", "done"), ("confirm", "hr.deputy", "approve")],
            await Steps(letters[3].Id));
        Assert.Equal(
            [("manager", "fin.deputy", "approve"), ("archive", "sec.archive", "done"), ("legal", "legal.head", "approve"), ("handover", "sec.archive", "done"),
             ("return", "sec.archive", "done")],
            await Steps(loans[1].Id));

        // the waiting ones: a document at the reviewers', a letter at «بررسی و ارجاع» of the receiving unit's manager, and a
        // physical loan handed over and not yet back — at «بازگشت سند» in the archivist's kartable, due back when it ends
        await S.ExpectQueue(new ScenarioCase(approvals[2].Id, approvals[2].Number, DemoEdms.ApprovalKey, "pm.hosseini"),
            DemoEdms.DocApproval.Review, "dev.head", "hr.head", "legal.head");
        await S.ExpectTask(new ScenarioCase(letters[4].Id, letters[4].Number, DemoEdms.LetterKey, "sec.head"), DemoEdms.Letter.Referral, "hr.deputy");
        var outOnLoan = new ScenarioCase(loans[3].Id, loans[3].Number, DemoEdms.LoanKey, "infra.head");
        await S.ExpectTask(outOnLoan, DemoEdms.Loan.Return, "sec.archive");
        Assert.Equal(
            [("manager", "it.deputy", "approve"), ("archive", "sec.archive", "done"), ("handover", "sec.archive", "done")],
            await Steps(loans[3].Id));
        var lent = await S.Variables(outOnLoan);
        Assert.Equal("physical", lent["copyType"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(lent["handedOverOn"]?.GetValue<string>()));
        Assert.True(string.IsNullOrEmpty(lent["returnedOn"]?.GetValue<string>()));
        var due = await Db.Scalar<DateTime>("""
            select t.due_at from bpm.tasks t where t.instance_id = @id and t.status = 'open' and t.node_id = 'return'
            """, new { id = loans[3].Id });
        Assert.True(due > DateTime.UtcNow, $"the loan was due back {due:u}");
        // the letter's answer is filed in the archive of correspondence
        var reply = await Db.One<(string Folder, string? Number)>("""
            select f.name, d.metadata->>'letterNumber' from docs.documents d join docs.folders f on f.id = d.folder_id
            join docs.libraries l on l.id = d.library_id where l.key = @key and d.title = @title and d.deleted_at is null
            """, new { key = DemoEdms.Libraries.LettersKey, title = DemoEdms.Papers.AuditReply.Subject });
        Assert.Equal((DemoEdms.Libraries.OutgoingFolder, DemoEdms.Papers.AuditReply.Number), reply);
        Assert.Equal(DemoEdms.Papers.AuditReply.Number, (await S.Variables(new ScenarioCase(letters[1].Id, letters[1].Number, DemoEdms.LetterKey, "sec.head")))
            ["outgoingNo"]!.GetValue<string>());
    }

    [DbFact]
    public async Task TheReviewersOfTheWaitingSampleDocumentDownloadItAndNobodyOutsideItsCaseDoes()
    {
        // the sample document of pm.hosseini waiting in the reviewers' queue (docs/DEMO_FA.md, «تأیید و انتشار سند»): none of
        // the reviewers reads the form's records through its permissions, yet the review step shows them the document — so
        // they open it, as the presentation does
        var waiting = await Db.One<(Guid Id, string Number)>("""
            select i.id, i.number from bpm.instances i join bpm.processes p on p.id = i.process_id join iam.users u on u.id = i.initiator_id
            where p.key = @key and u.username = 'pm.hosseini' and i.status = 'active' order by i.started_at, i.id limit 1
            """, new { key = DemoEdms.ApprovalKey });
        var c = new ScenarioCase(waiting.Id, waiting.Number, DemoEdms.ApprovalKey, "pm.hosseini");
        var review = await S.ExpectQueue(c, DemoEdms.DocApproval.Review, "dev.head", "hr.head", "legal.head");
        var fileId = "";
        foreach (var reviewer in new[] { "legal.head", "hr.head", "dev.head" })
        {
            var page = await S.TaskPage(reviewer, review);
            Assert.Equal("readonly", States(page)["docFile"]!.GetValue<string>());
            var file = page["form"]!["data"]!["docFile"]!;
            fileId = file["id"]!.GetValue<string>();
            var r = await (await S.As(reviewer)).GetAsync($"/api/files/{fileId}?download=true");
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{reviewer} could not download the document: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
            Assert.Equal(DemoFiles.PdfType, r.Content.Headers.ContentType?.MediaType);
            var bytes = await r.Content.ReadAsByteArrayAsync();
            Assert.Equal(file["size"]!.GetValue<long>(), bytes.Length);
            Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
            // the download is audited as every download is
            Assert.True(await Db.Scalar<bool>("""
                select exists(select 1 from core.audit_log a join iam.users u on u.id = a.actor_id
                              where a.action = 'file.downloaded' and a.object_id = @fileId and u.username = @reviewer)
                """, new { fileId, reviewer }), $"{reviewer}'s download was not audited");
        }
        // a person outside the case reads neither the case nor its document
        foreach (var outsider in new[] { "pm.mohammadi", "fin.treasury" })
        {
            var client = await S.As(outsider);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/instances/{c.Id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/files/{fileId}")).StatusCode);
        }
    }
}
