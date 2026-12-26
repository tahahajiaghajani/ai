using System.Globalization;
using System.Text.Json.Nodes;
using Raval.Core.Data;
using Raval.Core.Persian;
using static Raval.Modules.Demo.DemoBpmn;

namespace Raval.Modules.Demo;

/// <summary>
/// The workspace «مدیریت اسناد و مکاتبات» (docs/spec/DEMO.md §4.6, sample cases §4.7). <see cref="Seed"/> creates the
/// workspace and its permissions, three document libraries with permissions of their own — «آیین‌نامه‌ها و دستورالعمل‌ها»
/// (everyone reads, the reviewers and the secretariat keep it), «قراردادها» (confidential: legal keeps it, finance and the
/// managers read it) and «بایگانی مکاتبات» (the secretariat's) — the case forms and the processes «تأیید و انتشار سند»,
/// «نامهٔ وارده و ارجاع» and «درخواست امانت سند». <see cref="SeedCases"/> uploads the Persian sample documents
/// (<see cref="Papers"/>, PDFs made with Core/Pdf) as the people who keep them — their ingestion runs as jobs — and drives
/// the sample cases through the engine as the people themselves. The libraries' AI stays off: the demo guide says how to
/// switch it on to show answers from the documents. Names are constants here: the scenario tests
/// (tests/Raval.Tests/Demo/DemoEdmsTests.cs) find steps, ends and libraries by them.
/// </summary>
public sealed partial class DemoEdms : IDemoWorkspace
{
    public const string WorkspaceKey = "edms";
    public const string WorkspaceName = "مدیریت اسناد و مکاتبات";
    /// <summary>The quick sign-in's group for the people of this workspace (attributes.demoHint).</summary>
    public const string HintName = "اسناد";

    public const string ApprovalKey = "doc-approval";
    public const string LetterKey = "incoming-letter";
    public const string LoanKey = "doc-loan";

    /// <summary>The end every rejected case of this workspace reaches.</summary>
    public const string Rejected = "رد شد";

    /// <summary>The document libraries (keys are unique across the system, hence the prefix) and their folders.</summary>
    public static class Libraries
    {
        public const string PoliciesKey = "edms-policies";
        public const string PoliciesName = "آیین‌نامه‌ها و دستورالعمل‌ها";
        public const string ContractsKey = "edms-contracts";
        public const string ContractsName = "قراردادها";
        public const string LettersKey = "edms-letters";
        public const string LettersName = "بایگانی مکاتبات";

        public const string RegulationsFolder = "آیین‌نامه‌ها";
        public const string InstructionsFolder = "دستورالعمل‌ها";
        public const string ProceduresFolder = "روش‌های اجرایی";
        public const string IncomingFolder = "نامه‌های وارده";
        public const string OutgoingFolder = "نامه‌های صادره";
    }

    /// <summary>«تأیید و انتشار سند»: steps and ends.</summary>
    public static class DocApproval
    {
        public const string Name = "تأیید و انتشار سند";
        public const string Review = "بازبینی کیفی";
        public const string Fix = "اصلاح سند";
        /// <summary>The owning unit's manager (one level up when that manager sent the document or reviewed it — nobody approves
        /// one document twice; none for a document of the CEO's own office the CEO sends himself).</summary>
        public const string OwnerApproval = "تأیید مدیر واحد مالک";
        public const string LegalApproval = "تأیید حقوقی";
        public const string Publish = "ثبت و انتشار";
        public const string Published = "منتشر شد";
        /// <summary>The review's outcomes: approve, or «نیاز به اصلاح» (with a comment), which sends the document back to
        /// its initiator.</summary>
        public const string Revise = "revise";
        /// <summary>The fields only the secretariat fills (hidden before its step).</summary>
        public static readonly string[] PublishFields = ["docNumber", "publishedOn"];
    }

    /// <summary>«نامهٔ وارده و ارجاع»: steps and ends.</summary>
    public static class Letter
    {
        public const string Name = "نامهٔ وارده و ارجاع";
        public const string Referral = "بررسی و ارجاع";
        public const string Action = "اقدام و تهیهٔ پاسخ";
        public const string Confirm = "تأیید پاسخ";
        public const string Outgoing = "ثبت و ارسال نامهٔ صادره";
        public const string Replied = "پاسخ ارسال شد";
        public const string Archived = "اقدام و بایگانی شد";
        /// <summary>The confirmation's outcomes: approve («تأیید پاسخ»), or back to the expert (with a comment).</summary>
        public const string Revise = "revise";
        public static readonly string[] ReferralFields = ["referTo", "managerNote", "replyDeadline"];
        public static readonly string[] ActionFields = ["draftReply", "replyAttachment", "writtenReply"];
        public static readonly string[] OutgoingFields = ["outgoingNo", "sentOn", "sendMethod"];
    }

    /// <summary>«درخواست امانت سند»: steps and ends.</summary>
    public static class Loan
    {
        public const string Name = "درخواست امانت سند";
        /// <summary>The direct manager's approval (none for the CEO: his request goes to the archive directly).</summary>
        public const string ManagerApproval = "تأیید مدیر مستقیم";
        public const string ArchiveReview = "بررسی بایگانی";
        public const string LegalApproval = "تأیید حقوقی";
        public const string Handover = "تحویل سند";
        public const string Return = "بازگشت سند";
        public const string Returned = "سند بازگشت داده شد";
        public const string Unavailable = "سند در دسترس نیست";
        public static readonly string[] ArchiveFields = ["available", "docClassification", "shelf", "archiveNote"];
        public static readonly string[] HandoverFields = ["handedOverOn", "returnDue"];
        public static readonly string[] ReturnFields = ["returnedOn", "returnCondition"];
    }

    /// <summary>The head of legal: the one legal expert, who approves confidential documents and loans.</summary>
    public const string LegalHead = "legal.head";
    /// <summary>The group whose members review documents' quality (each a unit's manager).</summary>
    public const string ReviewersGroup = "doc-reviewers";

    /// <summary>The people this workspace's presentation shows (the quick sign-in lists them under «اسناد»).</summary>
    public static readonly string[] People =
    [
        "sec.head", "sec.archive", "legal.head", "hr.deputy", "hr.head", "hr.expert", "dev.head", "dev.ghasemi", "fin.deputy", "fin.acc",
        "pmo.head", "pm.hosseini", "pm.mohammadi",
    ];

    public int Order => 30;
    public string Key => WorkspaceKey;

    // ============================================================================================ Seed
    public async Task Seed(DemoContext ctx, CancellationToken ct)
    {
        var ws = await ctx.CreateWorkspace(WorkspaceKey, WorkspaceName,
            "تأیید و انتشار اسناد، نامه‌های وارده و صادره، امانت اسناد بایگانی و کتابخانه‌های آیین‌نامه‌ها، قراردادها و مکاتبات", "folder-open", "orange", ct: ct);
        // everyone sends a document for approval and asks to borrow one; the secretariat runs the workspace
        await ctx.Grant(ws.SecurableId, DemoPrincipal.Everyone, "submit", "همهٔ کارکنان سند برای تأیید می‌فرستند و امانت سند می‌خواهند", ct: ct);
        await ctx.Grant(ws.SecurableId, DemoPrincipal.Group("secretariat-team"), "full_control", "دبیرخانه و اسناد فضای کاری را اداره می‌کند", ct: ct);

        await CreateLibraries(ctx, ct);

        await ctx.CreateForm(WorkspaceKey, ApprovalKey, DocApproval.Name, ApprovalForm(), description: "فرم تأیید، ثبت و انتشار آیین‌نامه‌ها، دستورالعمل‌ها و روش‌های اجرایی", icon: "file-done", ct: ct);
        await ctx.CreateForm(WorkspaceKey, LetterKey, Letter.Name, LetterForm(), description: "ثبت نامهٔ وارده در دبیرخانه، ارجاع، پاسخ و نامهٔ صادره", icon: "mail", ct: ct);
        await ctx.CreateForm(WorkspaceKey, LoanKey, Loan.Name, LoanForm(), description: "امانت اصل یا نسخهٔ الکترونیکی اسناد بایگانی و بازگشت آن", icon: "container", ct: ct);

        await ctx.CreateProcess(WorkspaceKey, ApprovalKey, DocApproval.Name, ApprovalProcess(ctx), new DemoProcessOptions(
            "بازبینی کیفی، تأیید مدیر واحد مالک، تأیید حقوقی برای اسناد محرمانه و ثبت و انتشار در دبیرخانه", WorkspaceName, "file-done",
            Settings: Settings("DA", "{{docTitle}} (ویرایش {{faDigits(revision)}})")), ct);
        var letters = await ctx.CreateProcess(WorkspaceKey, LetterKey, Letter.Name, LetterProcess(ctx), new DemoProcessOptions(
            "ثبت نامهٔ وارده، ارجاع مدیر واحد گیرنده، اقدام کارشناس، تأیید پاسخ و ارسال نامهٔ صادره", WorkspaceName, "mail",
            Settings: Settings("IL", "{{subject}} — {{senderOrg}}")), ct);
        await ctx.CreateProcess(WorkspaceKey, LoanKey, Loan.Name, LoanProcess(ctx), new DemoProcessOptions(
            "امانت سند با تأیید مدیر مستقیم، بررسی بایگانی، تأیید حقوقی برای اسناد محرمانه، تحویل و بازگشت", WorkspaceName, "container",
            Settings: Settings("DL", "امانت {{documentTitle}}")), ct);

        // only the secretariat registers incoming letters: this process keeps its own permissions
        await ctx.BreakInheritance(letters.SecurableId, ct: ct);
        await ctx.Grant(letters.SecurableId, DemoPrincipal.Group("secretariat-team"), "full_control", "نامه‌های وارده را دبیرخانه ثبت می‌کند", ct: ct);

        foreach (var person in People) ctx.Hint(person, HintName);
    }

    private static JsonObject Settings(string prefix, string titleTemplate) => new()
    {
        ["titleTemplate"] = titleTemplate,
        ["numbering"] = new JsonObject { ["prefix"] = prefix, ["digits"] = 4 },
    };

    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    // -------------------------------------------------------------------------------------------- libraries
    /// <summary>The kinds of document, in the approval form and the policies library alike.</summary>
    private const string DocTypes = """
        [{"value": "regulation", "label": "آیین‌نامه"}, {"value": "instruction", "label": "دستورالعمل"},
         {"value": "procedure", "label": "روش اجرایی"}, {"value": "form", "label": "فرم"}, {"value": "report", "label": "گزارش"}]
        """;

    /// <summary>
    /// The three libraries, each with permissions of its own (inheriting the workspace's would let everyone add documents):
    /// their AI stays off (a new library's switch is off; «قراردادها» is confidential, so it never reaches a model).
    /// </summary>
    private static async Task CreateLibraries(DemoContext ctx, CancellationToken ct)
    {
        var policies = await ctx.CreateLibrary(WorkspaceKey, Libraries.PoliciesKey, Libraries.PoliciesName,
            "آیین‌نامه‌ها، دستورالعمل‌ها و روش‌های اجرایی مصوب بانک", Json($$$"""
            {
              "sensitivity": "internal",
              "allowedExtensions": [".pdf", ".doc", ".docx"],
              "columns": [
                {"key": "docType", "label": "نوع سند", "type": "select", "required": true, "options": {{{DocTypes}}}},
                {"key": "docNumber", "label": "شمارهٔ سند", "type": "text"},
                {"key": "revision", "label": "ویرایش", "type": "number"},
                {"key": "ownerUnit", "label": "واحد مالک", "type": "orgUnit"},
                {"key": "effectiveFrom", "label": "تاریخ اجرا", "type": "date"}
              ]
            }
            """), ct: ct);
        await ctx.BreakInheritance(policies.SecurableId, ct: ct);
        await ctx.Grant(policies.SecurableId, DemoPrincipal.Everyone, "read", "همهٔ کارکنان آیین‌نامه‌ها و دستورالعمل‌ها را می‌خوانند", ct: ct);
        await ctx.Grant(policies.SecurableId, DemoPrincipal.Group("doc-reviewers"), "edit", "بازبینان اسناد", ct: ct);
        await ctx.Grant(policies.SecurableId, DemoPrincipal.Group("secretariat-team"), "edit", "دبیرخانه اسناد مصوب را منتشر می‌کند", ct: ct);
        foreach (var folder in new[] { Libraries.RegulationsFolder, Libraries.InstructionsFolder, Libraries.ProceduresFolder })
            await ctx.CreateFolder(policies.Id, folder, ct: ct);

        var contracts = await ctx.CreateLibrary(WorkspaceKey, Libraries.ContractsKey, Libraries.ContractsName,
            "قراردادهای بانک با پیمانکاران و تأمین‌کنندگان (محرمانه)", Json("""
            {
              "sensitivity": "confidential",
              "allowedExtensions": [".pdf"],
              "columns": [
                {"key": "contractNumber", "label": "شمارهٔ قرارداد", "type": "text", "required": true},
                {"key": "counterparty", "label": "طرف قرارداد", "type": "text", "required": true},
                {"key": "amount", "label": "مبلغ قرارداد (ریال)", "type": "currency"},
                {"key": "startDate", "label": "تاریخ شروع", "type": "date"},
                {"key": "endDate", "label": "تاریخ پایان", "type": "date"}
              ]
            }
            """), ct: ct);
        await ctx.BreakInheritance(contracts.SecurableId, ct: ct);
        // legal keeps the contracts (adds and edits them); finance and the managers read them; nobody else sees them
        await ctx.Grant(contracts.SecurableId, DemoPrincipal.Role("legal-expert"), "contribute", "ادارهٔ حقوقی قراردادها را نگه می‌دارد", ct: ct);
        await ctx.Grant(contracts.SecurableId, DemoPrincipal.Group("finance-team"), "read", "تیم مالی قراردادها را برای پرداخت می‌خواند", ct: ct);
        await ctx.Grant(contracts.SecurableId, DemoPrincipal.Group("managers"), "read", "مدیران قراردادها را می‌خوانند", ct: ct);

        var letters = await ctx.CreateLibrary(WorkspaceKey, Libraries.LettersKey, Libraries.LettersName,
            "نامه‌های وارده و صادرهٔ بانک", Json("""
            {
              "sensitivity": "internal",
              "columns": [
                {"key": "direction", "label": "نوع نامه", "type": "select", "required": true,
                 "options": [{"value": "incoming", "label": "وارده"}, {"value": "outgoing", "label": "صادره"}]},
                {"key": "letterNumber", "label": "شمارهٔ نامه", "type": "text"},
                {"key": "letterDate", "label": "تاریخ نامه", "type": "date"},
                {"key": "counterpart", "label": "فرستنده یا گیرنده", "type": "text"}
              ]
            }
            """), ct: ct);
        await ctx.BreakInheritance(letters.SecurableId, ct: ct);
        await ctx.Grant(letters.SecurableId, DemoPrincipal.Group("secretariat-team"), "edit", "بایگانی مکاتبات با دبیرخانه است", ct: ct);
        foreach (var folder in new[] { Libraries.IncomingFolder, Libraries.OutgoingFolder })
            await ctx.CreateFolder(letters.Id, folder, ct: ct);
    }

    // -------------------------------------------------------------------------------------------- forms
    private static JsonObject ApprovalForm() => Json($$$"""
        {
          "components": [
            {"type": "text", "key": "docTitle", "label": "عنوان سند", "required": true, "width": 16, "validation": {"maxLength": 200}},
            {"type": "select", "key": "docType", "label": "نوع سند", "required": true, "width": 8, "options": {{{DocTypes}}}},
            {"type": "number", "key": "revision", "label": "شمارهٔ ویرایش", "required": true, "width": 8, "decimals": 0, "default": 1,
             "validation": {"min": 1, "max": 99}},
            {"type": "orgUnit", "key": "ownerUnit", "label": "واحد مالک سند", "required": true, "width": 8, "defaultExpr": "currentUnit()",
             "help": "مدیر این واحد سند را پیش از انتشار تأیید می‌کند"},
            {"type": "radio", "key": "confidentiality", "label": "طبقه‌بندی", "required": true, "width": 8, "default": "internal",
             "options": [{"value": "normal", "label": "عادی"}, {"value": "internal", "label": "داخلی"}, {"value": "confidential", "label": "محرمانه"}],
             "help": "سند محرمانه پیش از انتشار به تأیید ادارهٔ حقوقی هم می‌رسد"},
            {"type": "textarea", "key": "summary", "label": "خلاصهٔ سند و تغییرات این ویرایش", "required": true, "validation": {"maxLength": 1000}},
            {"type": "file", "key": "docFile", "label": "فایل سند", "required": true, "accept": ".pdf,.doc,.docx", "maxSizeMb": 20},
            {"type": "date", "key": "validUntil", "label": "اعتبار تا", "width": 12},
            {"type": "text", "key": "keywords", "label": "کلیدواژه‌ها", "width": 12, "help": "واژه‌هایی که سند با آن‌ها جست‌وجو می‌شود؛ با «،» جدا کنید"},
            {"type": "text", "key": "docNumber", "label": "شمارهٔ سند", "width": 12, "validation": {"maxLength": 50}},
            {"type": "date", "key": "publishedOn", "label": "تاریخ انتشار", "width": 12}
          ],
          "settings": {"titleTemplate": "{{docTitle}}", "itemLevel": {"edit": "none"}}
        }
        """);

    private static JsonObject LetterForm() => Json("""
        {
          "components": [
            {"type": "date", "key": "registeredOn", "label": "تاریخ ثبت در دبیرخانه", "required": true, "width": 8, "defaultExpr": "today()"},
            {"type": "text", "key": "senderOrg", "label": "سازمان فرستنده", "required": true, "width": 16, "validation": {"maxLength": 200}},
            {"type": "text", "key": "senderLetterNo", "label": "شمارهٔ نامهٔ فرستنده", "required": true, "width": 8, "validation": {"maxLength": 50}},
            {"type": "date", "key": "senderLetterDate", "label": "تاریخ نامهٔ فرستنده", "required": true, "width": 8,
             "validation": {"expr": "isEmpty(registeredOn) || diffDays(registeredOn, value) >= 0", "exprMessage": "تاریخ نامه نباید پس از تاریخ ثبت باشد."}},
            {"type": "radio", "key": "urgency", "label": "فوریت", "required": true, "width": 8, "default": "normal",
             "options": [{"value": "normal", "label": "عادی"}, {"value": "urgent", "label": "فوری"}, {"value": "immediate", "label": "آنی"}]},
            {"type": "text", "key": "subject", "label": "موضوع", "required": true, "validation": {"maxLength": 200}},
            {"type": "textarea", "key": "summary", "label": "خلاصهٔ نامه", "required": true, "validation": {"maxLength": 1000}},
            {"type": "select", "key": "classification", "label": "طبقه‌بندی", "required": true, "width": 12, "default": "normal",
             "options": [{"value": "normal", "label": "عادی"}, {"value": "confidential", "label": "محرمانه"}, {"value": "veryConfidential", "label": "خیلی محرمانه"}]},
            {"type": "orgUnit", "key": "receivingUnit", "label": "واحد گیرنده", "required": true, "width": 12,
             "help": "مدیر این واحد نامه را بررسی و ارجاع می‌دهد"},
            {"type": "file", "key": "letterScan", "label": "تصویر نامه", "required": true, "accept": ".pdf,.jpg,.jpeg,.png,.tif,.tiff", "maxSizeMb": 20},
            {"type": "files", "key": "attachments", "label": "پیوست‌های نامه", "accept": ".pdf,.jpg,.jpeg,.png,.doc,.docx,.xlsx", "maxSizeMb": 20},
            {"type": "user", "key": "referTo", "label": "ارجاع به", "width": 12, "help": "کارشناسی که اقدام و پیش‌نویس پاسخ را بر عهده دارد"},
            {"type": "date", "key": "replyDeadline", "label": "مهلت پاسخ", "width": 12,
             "validation": {"expr": "isEmpty(registeredOn) || diffDays(value, registeredOn) >= 0", "exprMessage": "مهلت پاسخ نباید پیش از تاریخ ثبت باشد."}},
            {"type": "textarea", "key": "managerNote", "label": "دستور مدیر", "validation": {"maxLength": 1000}},
            {"type": "textarea", "key": "draftReply", "label": "پیش‌نویس پاسخ یا گزارش اقدام", "validation": {"maxLength": 4000}},
            {"type": "file", "key": "replyAttachment", "label": "پیوست پاسخ", "accept": ".pdf,.doc,.docx", "maxSizeMb": 20},
            {"type": "radio", "key": "writtenReply", "label": "پاسخ کتبی لازم است؟", "width": 12,
             "options": [{"value": "yes", "label": "بله"}, {"value": "no", "label": "خیر"}]},
            {"type": "text", "key": "outgoingNo", "label": "شمارهٔ نامهٔ صادره", "width": 8, "validation": {"maxLength": 50}},
            {"type": "date", "key": "sentOn", "label": "تاریخ ارسال", "width": 8},
            {"type": "select", "key": "sendMethod", "label": "روش ارسال", "width": 8,
             "options": [{"value": "post", "label": "پست سفارشی"}, {"value": "courier", "label": "پیک"},
                         {"value": "email", "label": "پست الکترونیکی"}, {"value": "eLetter", "label": "سامانهٔ مکاتبات الکترونیکی دولت"}]}
          ],
          "settings": {"titleTemplate": "{{subject}}", "itemLevel": {"edit": "none"}}
        }
        """);

    private static JsonObject LoanForm() => Json("""
        {
          "components": [
            {"type": "text", "key": "documentTitle", "label": "عنوان سند یا پرونده", "required": true, "width": 16, "validation": {"maxLength": 200}},
            {"type": "text", "key": "documentNumber", "label": "شمارهٔ سند یا پرونده", "width": 8, "validation": {"maxLength": 50}},
            {"type": "radio", "key": "copyType", "label": "نوع امانت", "required": true, "width": 12, "default": "physical",
             "options": [{"value": "physical", "label": "اصل فیزیکی"}, {"value": "electronic", "label": "نسخهٔ الکترونیکی"}]},
            {"type": "date", "key": "neededOn", "label": "تاریخ نیاز", "required": true, "width": 6},
            {"type": "number", "key": "days", "label": "مدت امانت (روز)", "required": true, "width": 6, "decimals": 0, "default": 7,
             "validation": {"min": 1, "max": 30}, "help": "حداکثر سی روز"},
            {"type": "textarea", "key": "reason", "label": "علت درخواست", "required": true, "validation": {"maxLength": 500}},
            {"type": "radio", "key": "available", "label": "سند در بایگانی موجود است؟", "width": 8,
             "options": [{"value": "yes", "label": "بله"}, {"value": "no", "label": "خیر"}]},
            {"type": "select", "key": "docClassification", "label": "طبقه‌بندی سند", "width": 8,
             "options": [{"value": "normal", "label": "عادی"}, {"value": "internal", "label": "داخلی"}, {"value": "confidential", "label": "محرمانه"}],
             "help": "امانت سند محرمانه به تأیید ادارهٔ حقوقی هم می‌رسد"},
            {"type": "text", "key": "shelf", "label": "محل نگهداری (قفسه و ردیف)", "width": 8, "requiredIf": "available == 'yes'", "validation": {"maxLength": 100}},
            {"type": "textarea", "key": "archiveNote", "label": "یادداشت بایگانی", "validation": {"maxLength": 500}},
            {"type": "date", "key": "handedOverOn", "label": "تاریخ تحویل", "width": 12},
            {"type": "calc", "key": "returnDue", "label": "مهلت بازگشت", "width": 12,
             "calc": "iif(isEmpty(handedOverOn), '', faDigits(jalali(addDays(handedOverOn, days))))"},
            {"type": "date", "key": "returnedOn", "label": "تاریخ بازگشت", "width": 12,
             "validation": {"expr": "isEmpty(handedOverOn) || diffDays(value, handedOverOn) >= 0", "exprMessage": "تاریخ بازگشت نباید پیش از تاریخ تحویل باشد."}},
            {"type": "select", "key": "returnCondition", "label": "وضعیت سند هنگام بازگشت", "width": 12,
             "options": [{"value": "intact", "label": "سالم و کامل"}, {"value": "damaged", "label": "آسیب‌دیده"}, {"value": "incomplete", "label": "ناقص"}]}
          ],
          "settings": {"titleTemplate": "امانت {{documentTitle}}", "itemLevel": {"edit": "none"}}
        }
        """);

    // -------------------------------------------------------------------------------------------- processes
    /// <summary>
    /// «تأیید و انتشار سند»: the reviewers (or back to its author), the manager of the unit that owns it — one level up when
    /// that manager sent it, by the four-eyes rule, or reviewed it; a document of the CEO's own office the CEO sends himself has
    /// nobody above him, and his sending it is its approval — legal for a confidential one, and the secretariat publishes it.
    /// Nobody approves one document twice: legal does not approve again what legal's head has approved already (as its
    /// reviewer or its unit's manager), nor what the CEO has approved when legal's step would go to him (a document legal's
    /// head sends himself).
    /// </summary>
    private static Raval.Modules.Bpm.Model.SimpleModel ApprovalProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        var ceo = ctx.User(DemoDirectory.RootManager);
        var legalHead = ctx.User(LegalHead);
        var ceoOffice = ctx.Unit(DemoDirectory.RootKey);
        var hidePublish = States(("hidden", DocApproval.PublishFields));
        // a reviewer who manages the unit that owns the document: that unit's approval goes one level above him
        var reviewerOwns = string.Join(" || ", DemoDirectory.Groups.Single(g => g.Key == ReviewersGroup).Members
            .SelectMany(m => DemoDirectory.Units.Where(u => u.Manager == m).Select(u => $"{DoneBy("review", ctx.User(m))} && ownerUnit.id == \"{ctx.Unit(u.Key)}\"")));
        // legal's head has approved it already — as its reviewer or its unit's manager —, or sent it himself and the CEO, to
        // whom legal's step would go by the four-eyes rule, has approved it as its unit's manager
        var legalGiven = $"{DoneBy("review", legalHead)} || tasks.owner != null && ({DoneBy("owner", legalHead)} || {InitiatorIs(legalHead)} && {DoneBy("owner", ceo)})";
        return Model(
        [
            Start("start", "ارسال سند برای تأیید", ApprovalKey, hidePublish),
            Approval("review", DocApproval.Review, a.Group(ReviewersGroup), ApprovalKey, "P2D", hidePublish,
                Outcomes(new("approve", "تأیید"), new(DocApproval.Revise, "نیاز به اصلاح", "negative", RequireComment: true))),
            Xor("reviewResult", "نتیجهٔ بازبینی؟"),
            // the initiator corrects the document (every field of the start may change) and sends it back to the review
            Task("fix", DocApproval.Fix, a.Initiator(), ApprovalKey, "P2D", hidePublish, defaultFieldState: "editable"),
            Xor("ownOffice", "سند دفتر مدیرعامل از سوی خود او؟"),
            Xor("reviewerOwns", "بازبین، مدیر واحد مالک است؟"),
            Approval("owner", DocApproval.OwnerApproval, a.UnitManagerOf("ownerUnit"), ApprovalKey, "P2D", hidePublish),
            Xor("ownerResult", "نظر مدیر واحد مالک؟"),
            Approval("ownerAbove", DocApproval.OwnerApproval, a.PreviousAssigneeManager(), ApprovalKey, "P2D", hidePublish),
            Xor("ownerAboveResult", "نظر مدیر بالاتر؟"),
            Xor("confidential", "سند محرمانه است؟"),
            Xor("legalGiven", "تأیید حقوقی پیش‌تر داده شده؟"),
            Approval("legal", DocApproval.LegalApproval, a.Role("legal-expert"), ApprovalKey, "P2D", hidePublish),
            Xor("legalResult", "نظر حقوقی؟"),
            Task("publish", DocApproval.Publish, a.Role("secretariat"), ApprovalKey, "P1D", States(("required", DocApproval.PublishFields))),
            Notify("notifyPublished", "اطلاع انتشار", "سند «{{docTitle}}» با شمارهٔ {{docNumber}} منتشر شد", null, "participants"),
            End("published", DocApproval.Published),
            Notify("notifyRejected", "اطلاع رد سند", "سند «{{docTitle}}» تأیید نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            .. Chain("start", "review", "reviewResult"),
            Flow("reviewResult", "fix", "نیاز به اصلاح", OutcomeIs("review", DocApproval.Revise)),
            Default("reviewResult", "ownOffice", "تأیید"),
            Flow("fix", "review"),
            Flow("ownOffice", "confidential", "بله", $"{InitiatorIs(ceo)} && ownerUnit != null && ownerUnit.id == \"{ceoOffice}\""),
            Default("ownOffice", "reviewerOwns", "خیر"),
            Flow("reviewerOwns", "ownerAbove", "بله؛ تأیید با مدیر بالاتر", $"ownerUnit != null && ({reviewerOwns})"),
            Default("reviewerOwns", "owner", "خیر"),
            Flow("owner", "ownerResult"),
            Flow("ownerResult", "confidential", "تأیید", Approved("owner")),
            Default("ownerResult", "notifyRejected", "رد"),
            Flow("ownerAbove", "ownerAboveResult"),
            Flow("ownerAboveResult", "confidential", "تأیید", Approved("ownerAbove")),
            Default("ownerAboveResult", "notifyRejected", "رد"),
            Flow("confidential", "legalGiven", "محرمانه", "confidentiality == \"confidential\""),
            Default("confidential", "publish", "عادی یا داخلی"),
            Flow("legalGiven", "publish", "بله؛ تأیید دوباره لازم نیست", legalGiven),
            Default("legalGiven", "legal", "خیر"),
            Flow("legal", "legalResult"),
            Flow("legalResult", "publish", "تأیید", Approved("legal")),
            Default("legalResult", "notifyRejected", "رد"),
            .. Chain("publish", "notifyPublished", "published"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    private static Raval.Modules.Bpm.Model.SimpleModel LetterProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        string[] Later(params string[][] groups) => [.. groups.SelectMany(g => g)];
        return Model(
        [
            Start("start", "ثبت نامهٔ وارده", LetterKey, States(("hidden", Later(Letter.ReferralFields, Letter.ActionFields, Letter.OutgoingFields)))),
            Task("referral", Letter.Referral, a.UnitManagerOf("receivingUnit"), LetterKey, "P1D",
                States(("required", ["referTo"]), ("editable", ["managerNote", "replyDeadline"]), ("hidden", Later(Letter.ActionFields, Letter.OutgoingFields)))),
            Task("action", Letter.Action, a.Variable("referTo"), LetterKey, "P3D",
                States(("required", ["draftReply", "writtenReply"]), ("editable", ["replyAttachment"]), ("hidden", Letter.OutgoingFields))),
            // the manager who referred the letter confirms the answer, or sends it back to the expert with a comment
            Approval("confirm", Letter.Confirm, a.SameAs("referral"), LetterKey, "P1D", States(("hidden", Letter.OutgoingFields)),
                Outcomes(new("approve", "تأیید پاسخ"), new(Letter.Revise, "بازگشت به کارشناس", "negative", RequireComment: true))),
            Xor("confirmResult", "نظر مدیر؟"),
            Xor("needsLetter", "پاسخ کتبی لازم است؟"),
            Task("outgoing", Letter.Outgoing, a.Role("secretariat"), LetterKey, "P1D", States(("required", Letter.OutgoingFields))),
            Notify("notifySent", "اطلاع ارسال پاسخ", "پاسخ نامهٔ «{{subject}}» با شمارهٔ {{outgoingNo}} فرستاده شد", null, "participants"),
            End("replied", Letter.Replied),
            Notify("notifyArchived", "اطلاع پایان اقدام", "نامهٔ «{{subject}}» اقدام و بایگانی شد", null, "initiator"),
            End("archived", Letter.Archived),
        ],
        [
            .. Chain("start", "referral", "action", "confirm", "confirmResult"),
            Flow("confirmResult", "action", "بازگشت به کارشناس", OutcomeIs("confirm", Letter.Revise)),
            Default("confirmResult", "needsLetter", "تأیید"),
            Flow("needsLetter", "outgoing", "بله", "writtenReply == \"yes\""),
            Default("needsLetter", "notifyArchived", "خیر"),
            .. Chain("outgoing", "notifySent", "replied"),
            Flow("notifyArchived", "archived"),
        ]);
    }

    /// <summary>
    /// «درخواست امانت سند»: the direct manager approves — the CEO, who has none, asks the archive directly — the archive
    /// checks it is there and how it is classified, legal approves a confidential one (not a request of legal's head: the CEO
    /// approved it as his manager, and legal's step would go to the CEO again by the four-eyes rule), the archive hands it
    /// over and takes it back.
    /// </summary>
    private static Raval.Modules.Bpm.Model.SimpleModel LoanProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        var ceo = ctx.User(DemoDirectory.RootManager);
        var legalHead = ctx.User(LegalHead);
        var later = States(("hidden", [.. Loan.ArchiveFields, .. Loan.HandoverFields, .. Loan.ReturnFields]));
        var afterArchive = States(("hidden", [.. Loan.HandoverFields, .. Loan.ReturnFields]));
        var giveBack = Task("return", Loan.Return, a.Role("archivist"), LoanKey, "P7D", States(("required", Loan.ReturnFields)));
        // the return is due when the loan ends: as many calendar days as were asked for, from the handover
        giveBack.Config!["due"] = new JsonObject { ["expression"] = "days", ["duration"] = "P7D", ["businessTime"] = false };
        return Model(
        [
            Start("start", "ثبت درخواست امانت", LoanKey, later),
            Xor("byCeo", "درخواست مدیرعامل؟"),
            Approval("manager", Loan.ManagerApproval, a.InitiatorManager(), LoanKey, "P1D", later),
            Xor("managerResult", "نظر مدیر؟"),
            Task("archive", Loan.ArchiveReview, a.Role("archivist"), LoanKey, "P1D",
                States(("required", ["available", "docClassification"]), ("editable", ["shelf", "archiveNote"]), ("hidden", [.. Loan.HandoverFields, .. Loan.ReturnFields]))),
            Xor("availableResult", "سند موجود است؟"),
            Xor("confidential", "سند محرمانه است؟"),
            Xor("ownLegal", "درخواست خود رئیس حقوقی؟"),
            Approval("legal", Loan.LegalApproval, a.Role("legal-expert"), LoanKey, "P1D", afterArchive),
            Xor("legalResult", "نظر حقوقی؟"),
            Task("handover", Loan.Handover, a.Role("archivist"), LoanKey, "P1D", States(("required", ["handedOverOn"]), ("hidden", Loan.ReturnFields))),
            Notify("notifyHandedOver", "اطلاع تحویل سند", "سند «{{documentTitle}}» تحویل شما شد", "مهلت بازگشت: {{returnDue}}", "initiator"),
            giveBack,
            End("returned", Loan.Returned),
            Notify("notifyUnavailable", "اطلاع در دسترس نبودن سند", "سند «{{documentTitle}}» در بایگانی در دسترس نیست", "توضیح بایگانی در پرونده آمده است.", "initiator"),
            End("unavailable", Loan.Unavailable),
            Notify("notifyRejected", "اطلاع رد درخواست", "درخواست امانت «{{documentTitle}}» تأیید نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            Flow("start", "byCeo"),
            Flow("byCeo", "archive", "بله", InitiatorIs(ceo)),
            Default("byCeo", "manager", "خیر"),
            Flow("manager", "managerResult"),
            Flow("managerResult", "archive", "تأیید", Approved("manager")),
            Default("managerResult", "notifyRejected", "رد"),
            Flow("archive", "availableResult"),
            Flow("availableResult", "notifyUnavailable", "موجود نیست", "available == \"no\""),
            Default("availableResult", "confidential", "موجود است"),
            Flow("confidential", "ownLegal", "محرمانه", "docClassification == \"confidential\""),
            Default("confidential", "handover", "عادی یا داخلی"),
            Flow("ownLegal", "handover", "بله؛ مدیرعامل تأیید کرده است", InitiatorIs(legalHead)),
            Default("ownLegal", "legal", "خیر"),
            Flow("legal", "legalResult"),
            Flow("legalResult", "handover", "تأیید", Approved("legal")),
            Default("legalResult", "notifyRejected", "رد"),
            .. Chain("handover", "notifyHandedOver", "return", "returned"),
            Flow("notifyUnavailable", "unavailable"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    // ============================================================================================ sample cases (§4.7)
    public async Task SeedCases(DemoContext ctx, CancellationToken ct)
    {
        await ApprovalCases(ctx, ct);
        await LibraryDocuments(ctx, ct);
        await LetterCases(ctx, ct);
        await LoanCases(ctx, ct);
    }

    /// <summary>A day <paramref name="days"/> from today as a document prints it («۱۴۰۵/۱۰/۰۳»).</summary>
    private static string JalaliDay(DemoContext ctx, int days) => JalaliDay(ctx.Today.AddDays(days));

    private static string JalaliDay(DateOnly d)
    {
        var (y, m, dd) = Jalali.ToJalali(d.Year, d.Month, d.Day);
        return PersianText.ToPersianDigits(string.Create(CultureInfo.InvariantCulture, $"{y:0000}/{m:00}/{dd:00}"));
    }

    /// <summary>The sample documents dated from today, so the package looks recent wherever it is imported.</summary>
    private static DemoPaper Dated(DemoContext ctx, DemoPaper paper, int days) => paper with { EffectiveFrom = JalaliDay(ctx, days) };

    /// <summary>A letter dated the day it was written (the letters of the sample cases: the days before they came in, the
    /// day a reply went out).</summary>
    private static DemoLetter Dated(DemoLetter letter, DateOnly day) => letter with { Date = JalaliDay(day) };

    /// <summary>The leave policy as revision 3 approves it (the first case, two weeks before the package is built) and the
    /// secretariat files it (planned to take effect next week).</summary>
    private static DemoPaper LeavePolicy(DemoContext ctx) => Dated(ctx, Papers.LeavePolicy, 7);

    /// <summary>The working day (as <see cref="DemoContext.At"/> takes it) <paramref name="after"/> working days after
    /// <paramref name="day"/>, or across long holidays the last one within <paramref name="days"/> calendar days of it (at
    /// worst <paramref name="day"/> itself): a loan comes back before its deadline whenever the package is built.</summary>
    private static int Within(DemoContext ctx, int day, int after, int days)
    {
        var limit = ctx.WorkingDate(day).AddDays(days - 1);
        var n = Math.Min(day + after, -1);
        while (n > day && ctx.WorkingDate(n) > limit) n--;
        return n;
    }

    private static async Task ApprovalCases(DemoContext ctx, CancellationToken ct)
    {
        // the leave policy's third revision: a reviewer approves, the owner unit's manager approves, the secretariat publishes;
        // four working days
        await ctx.At(-12, "09:30", ct);
        var leaveFile = await ctx.UploadFile("hr.expert", "آیین‌نامه-مرخصی-کارکنان-ویرایش-۳.pdf", LeavePolicy(ctx).ToPdf(ctx.BuiltAt), DemoFiles.PdfType, ct);
        var leave = await ctx.StartCase("hr.expert", ApprovalKey, new JsonObject
        {
            ["docTitle"] = Papers.LeavePolicy.Title, ["docType"] = "regulation", ["revision"] = 3, ["ownerUnit"] = ctx.UnitValue("hr-personnel"),
            ["confidentiality"] = "internal",
            ["summary"] = "ویرایش سوم: انتقال حداکثر نُه روز مرخصی استفاده‌نشده به سال بعد، سقف دوازده ساعت مرخصی ساعتی در ماه و ثبت همهٔ مرخصی‌ها از راه فرایند «درخواست مرخصی».",
            ["docFile"] = leaveFile, ["validUntil"] = ctx.Day(730), ["keywords"] = "مرخصی، مرخصی استحقاقی، مرخصی استعلاجی، جانشین",
        }, ct);
        await ctx.At(-11, "10:45", ct);
        await ctx.CompleteTask("legal.head", leave.Id, DocApproval.Review, "approve", comment: "از نظر شکلی و حقوقی ایرادی ندارد.", ct: ct);
        await ctx.At(-10, "13:20", ct);
        await ctx.CompleteTask("hr.head", leave.Id, DocApproval.OwnerApproval, "approve", ct: ct);
        await ctx.At(-9, "09:40", ct);
        await ctx.CompleteTask("sec.head", leave.Id, DocApproval.Publish, null, new JsonObject
        {
            ["docNumber"] = Papers.LeavePolicy.Number, ["publishedOn"] = ctx.StepDay(),
        }, ct: ct);
        await ctx.ExpectEnded(leave.Id, DocApproval.Published, ct);

        // a confidential instruction: the reviewer asks for a correction, the initiator fixes it, then the owner unit's
        // manager and legal approve before the secretariat publishes it
        var authority = Dated(ctx, Papers.FinancialAuthority, 7);
        var draft = authority with { Body = [.. authority.Body.Where(l => !l.Contains("هیئت‌مدیره", StringComparison.Ordinal))] };
        await ctx.At(-8, "09:20", ct);
        var draftFile = await ctx.UploadFile("fin.acc", "دستورالعمل-اختیارات-مالی-ویرایش-۴.pdf", draft.ToPdf(ctx.BuiltAt), DemoFiles.PdfType, ct);
        var financial = await ctx.StartCase("fin.acc", ApprovalKey, new JsonObject
        {
            ["docTitle"] = Papers.FinancialAuthority.Title, ["docType"] = "instruction", ["revision"] = 4, ["ownerUnit"] = ctx.UnitValue("fin"),
            ["confidentiality"] = "confidential",
            ["summary"] = "ویرایش چهارم: سقف اختیار هر مقام در معاملات و تعهد هزینه به‌روز شد و منع تقسیم معامله افزوده شد.",
            ["docFile"] = draftFile, ["validUntil"] = ctx.Day(365), ["keywords"] = "اختیارات مالی، سقف معاملات، تعهد هزینه",
        }, ct);
        await ctx.At(-7, "14:00", ct);
        await ctx.CompleteTask("dev.head", financial.Id, DocApproval.Review, DocApproval.Revise,
            comment: "جدول سقف اختیارات ردیف معاملات بیش از یکصد میلیارد ریال را ندارد و تبصرهٔ تأیید حقوقی به آن اشاره می‌کند؛ لطفاً تکمیل شود.", ct: ct);
        await ctx.At(-6, "10:30", ct);
        var fixedFile = await ctx.UploadFile("fin.acc", "دستورالعمل-اختیارات-مالی-ویرایش-۴-اصلاح‌شده.pdf", authority.ToPdf(ctx.BuiltAt), DemoFiles.PdfType, ct);
        await ctx.CompleteTask("fin.acc", financial.Id, DocApproval.Fix, null, new JsonObject
        {
            ["docFile"] = fixedFile,
            ["summary"] = "ویرایش چهارم: سقف اختیار هر مقام، از رئیس اداره تا هیئت‌مدیره، در معاملات و تعهد هزینه به‌روز شد و منع تقسیم معامله افزوده شد.",
        }, comment: "ردیف هیئت‌مدیره به جدول افزوده شد.", ct: ct);
        await ctx.At(-5, "09:15", ct);
        await ctx.CompleteTask("dev.head", financial.Id, DocApproval.Review, "approve", ct: ct);
        await ctx.At(-4, "11:40", ct);
        await ctx.CompleteTask("fin.deputy", financial.Id, DocApproval.OwnerApproval, "approve", ct: ct);
        await ctx.At(-3, "10:05", ct);
        await ctx.CompleteTask("legal.head", financial.Id, DocApproval.LegalApproval, "approve", comment: "تبصرهٔ تأیید حقوقی معاملات بزرگ درست آمده است.", ct: ct);
        await ctx.At(-3, "14:15", ct);
        await ctx.CompleteTask("sec.head", financial.Id, DocApproval.Publish, null, new JsonObject
        {
            ["docNumber"] = Papers.FinancialAuthority.Number, ["publishedOn"] = ctx.StepDay(),
        }, ct: ct);
        await ctx.ExpectEnded(financial.Id, DocApproval.Published, ct);

        // waiting: the project management method's second revision, sent this morning, in the reviewers' queue
        var method = Dated(ctx, Papers.ProjectMethod, 7) with { Revision = "۲" };
        await ctx.Ago("PT3H", ct);
        var methodFile = await ctx.UploadFile("pm.hosseini", "روش-اجرایی-مدیریت-پروژه-ویرایش-۲.pdf", method.ToPdf(ctx.BuiltAt), DemoFiles.PdfType, ct);
        var waiting = await ctx.StartCase("pm.hosseini", ApprovalKey, new JsonObject
        {
            ["docTitle"] = Papers.ProjectMethod.Title, ["docType"] = "procedure", ["revision"] = 2, ["ownerUnit"] = ctx.UnitValue("it-pmo"),
            ["confidentiality"] = "internal",
            ["summary"] = "ویرایش دوم: گزارش ماهانهٔ شاخص‌های ارزش کسب‌شده، ارجاع ریسک‌های پرامتیاز به کمیتهٔ ریسک و ثبت درس‌آموخته‌ها در اختتام.",
            ["docFile"] = methodFile, ["validUntil"] = ctx.Day(730), ["keywords"] = "مدیریت پروژه، کنترل تغییرات، ارزش کسب‌شده",
        }, ct);
        await ctx.ExpectQueued(waiting.Id, DocApproval.Review, ["legal.head", "hr.head", "dev.head"], ct);
        ctx.Note($"EDMS: document approval {waiting.Number} of pm.hosseini waits at «{DocApproval.Review}» in the doc-reviewers' queue (legal.head, hr.head, dev.head).");
    }

    /// <summary>The policies and the contract in their libraries, uploaded by the people who keep them (the secretariat
    /// publishes what was approved — the leave policy once its approval is published —, the older policies and the contract
    /// filed when the libraries were set up, weeks ago; legal files its contracts).</summary>
    private static async Task LibraryDocuments(DemoContext ctx, CancellationToken ct)
    {
        var db = ctx.Service<Db>();
        var policies = await LibraryId(db, Libraries.PoliciesKey, ct);
        (DemoPaper Paper, string File, string Folder, string Type, int Revision, string Unit, int Effective, string[] Tags, int Day, string Clock)[] papers =
        [
            (LeavePolicy(ctx), "آیین‌نامه-مرخصی-کارکنان.pdf", Libraries.RegulationsFolder, "regulation", 3, "hr-personnel", 7, ["مرخصی", "منابع انسانی"], -9, "10:30"),
            (Dated(ctx, Papers.SecurityPolicy, -45), "دستورالعمل-امنیت-اطلاعات.pdf", Libraries.InstructionsFolder, "instruction", 2, "it", -45,
                ["امنیت اطلاعات", "فناوری اطلاعات"], -34, "09:15"),
            (Dated(ctx, Papers.ProjectMethod, -170), "روش-اجرایی-مدیریت-پروژه.pdf", Libraries.ProceduresFolder, "procedure", 1, "it-pmo", -170, ["مدیریت پروژه"],
                -38, "10:00"),
            (Dated(ctx, Papers.RecordsRetention, -140), "دستورالعمل-نگهداری-و-امحای-سوابق.pdf", Libraries.InstructionsFolder, "instruction", 1, "sec", -140,
                ["بایگانی", "سوابق"], -38, "10:20"),
        ];
        foreach (var p in papers)
        {
            await ctx.At(p.Day, p.Clock, ct);
            await ctx.UploadDocument("sec.head", policies, await FolderId(db, policies, p.Folder, ct), p.File, p.Paper.ToPdf(ctx.BuiltAt), DemoFiles.PdfType,
                p.Paper.Title, metadata: new JsonObject
                {
                    ["docType"] = p.Type, ["docNumber"] = p.Paper.Number, ["revision"] = p.Revision, ["ownerUnit"] = ctx.UnitValue(p.Unit),
                    ["effectiveFrom"] = ctx.Day(p.Effective),
                }, tags: [.. p.Tags], ct: ct);
        }

        var contract = Dated(ctx, Papers.SupportContract, -85);
        await ctx.At(-37, "11:30", ct);
        await ctx.UploadDocument("legal.head", await LibraryId(db, Libraries.ContractsKey, ct), null, "قرارداد-پشتیبانی-همراه-بانک.pdf", contract.ToPdf(ctx.BuiltAt),
            DemoFiles.PdfType, contract.Title, metadata: new JsonObject
            {
                ["contractNumber"] = contract.Number, ["counterparty"] = Papers.ContractorName, ["amount"] = 48_000_000_000L,
                ["startDate"] = ctx.Day(-85), ["endDate"] = ctx.Day(-85 + 364),
            }, tags: ["پشتیبانی نرم‌افزار", "همراه‌بانک"], ct: ct);
    }

    private static async Task<Guid> LibraryId(Db db, string key, CancellationToken ct) =>
        await db.Scalar<Guid?>("select id from docs.libraries where key = @key and deleted_at is null", new { key }, ct)
            ?? throw new InvalidOperationException($"demo: no library «{key}»");

    private static async Task<Guid> FolderId(Db db, Guid libraryId, string name, CancellationToken ct) =>
        await db.Scalar<Guid?>("select id from docs.folders where library_id = @libraryId and name = @name and deleted_at is null order by created_at, id limit 1",
            new { libraryId, name }, ct) ?? throw new InvalidOperationException($"demo: no folder «{name}»");

    private static async Task LetterCases(DemoContext ctx, CancellationToken ct)
    {
        // the server supplier offers to renew its support: IT's deputy refers it to infrastructure, whose head drafts the
        // answer the next afternoon; confirmed the morning after and sent by post
        await ctx.At(-9, "09:40", ct);
        var supportScan = await ctx.UploadFile("sec.archive", "نامهٔ-۵۶۰-پایاسامانه.pdf", Dated(Papers.SupportRenewal, ctx.StepWorkingDate(-2)).ToPdf(ctx.BuiltAt),
            DemoFiles.PdfType, ct);
        var support = await ctx.StartCase("sec.archive", LetterKey, new JsonObject
        {
            ["registeredOn"] = ctx.StepDay(), ["senderOrg"] = Papers.SupplierName, ["senderLetterNo"] = Papers.SupportRenewal.Number,
            ["senderLetterDate"] = ctx.StepWorkingDay(-2), ["urgency"] = "normal", ["subject"] = Papers.SupportRenewal.Subject,
            ["summary"] = "دورهٔ پشتیبانی سخت‌افزاری شش سرور مرکز داده ماه آینده تمام می‌شود؛ شرکت تمدید دوساله با همان سطح خدمت را پیشنهاد داده و پاسخ کتبی خواسته است.",
            ["classification"] = "normal", ["receivingUnit"] = ctx.UnitValue("it"), ["letterScan"] = supportScan,
        }, ct);
        await ctx.At(-9, "11:05", ct);
        await ctx.CompleteTask("it.deputy", support.Id, Letter.Referral, null, new JsonObject
        {
            ["referTo"] = ctx.UserValue("infra.head"), ["managerNote"] = "وضع خرابی‌های دو سال گذشته را بررسی و پیش‌نویس پاسخ را آماده کنید.",
            ["replyDeadline"] = ctx.StepWorkingDay(3),
        }, ct: ct);
        await ctx.At(-8, "13:20", ct);
        await ctx.CompleteTask("infra.head", support.Id, Letter.Action, null, new JsonObject
        {
            ["draftReply"] = "در دو سال گذشته سه خرابی پیش آمد که هر سه در مهلت قرارداد رفع شد. تمدید دوساله پذیرفته می‌شود به شرط افزودن بازدید پیشگیرانهٔ فصلی؛ قرارداد تازه از راه ادارهٔ حقوقی تنظیم می‌شود.",
            ["writtenReply"] = "yes",
        }, ct: ct);
        await ctx.At(-7, "08:55", ct);
        await ctx.CompleteTask("it.deputy", support.Id, Letter.Confirm, "approve", ct: ct);
        await ctx.At(-7, "10:30", ct);
        await ctx.CompleteTask("sec.head", support.Id, Letter.Outgoing, null, new JsonObject
        {
            ["outgoingNo"] = "ص/۱۴۰۵/۲۲۴", ["sentOn"] = ctx.StepDay(), ["sendMethod"] = "post",
        }, ct: ct);
        await ctx.ExpectEnded(support.Id, Letter.Replied, ct);

        // the auditor asks for documents: finance's deputy refers it to accounting the same morning, the answer is confirmed
        // and sent three days later
        await ctx.At(-7, "08:50", ct);
        var auditScan = await ctx.UploadFile("sec.head", "نامهٔ-۴۱۲-حسابرسی.pdf", Dated(Papers.AuditRequest, ctx.StepWorkingDate(-2)).ToPdf(ctx.BuiltAt), DemoFiles.PdfType, ct);
        var audit = await ctx.StartCase("sec.head", LetterKey, new JsonObject
        {
            ["registeredOn"] = ctx.StepDay(), ["senderOrg"] = Papers.AuditorName, ["senderLetterNo"] = Papers.AuditRequest.Number,
            ["senderLetterDate"] = ctx.StepWorkingDay(-2), ["urgency"] = "urgent", ["subject"] = Papers.AuditRequest.Subject,
            ["summary"] = "حسابرس مستقل تراز آزمایشی، صورت مغایرت حساب‌های بانکی، فهرست قراردادهای بزرگ و صورت‌جلسه‌های کمیتهٔ حسابرسی را ظرف ده روز کاری خواسته است.",
            ["classification"] = "normal", ["receivingUnit"] = ctx.UnitValue("fin"), ["letterScan"] = auditScan,
        }, ct);
        await ctx.At(-7, "11:30", ct);
        await ctx.CompleteTask("fin.deputy", audit.Id, Letter.Referral, null, new JsonObject
        {
            ["referTo"] = ctx.UserValue("fin.acc"), ["managerNote"] = "مستندات را آماده و پیش‌نویس پاسخ را تا سه روز دیگر ارائه کنید.",
            ["replyDeadline"] = ctx.StepWorkingDay(3),
        }, ct: ct);
        var reply = Dated(Papers.AuditReply, ctx.WorkingDate(-4));
        await ctx.At(-5, "14:10", ct);
        var replyFile = await ctx.UploadFile("fin.acc", "پیش‌نویس-پاسخ-حسابرسی.pdf", reply.ToPdf(ctx.BuiltAt), DemoFiles.PdfType, ct);
        await ctx.CompleteTask("fin.acc", audit.Id, Letter.Action, null, new JsonObject
        {
            ["draftReply"] = "مستندات چهارگانه آماده شد و نسخهٔ الکترونیکی آن‌ها پیوست پاسخ است؛ اصل اسناد برای بازدید حسابرس در بایگانی نگهداری می‌شود.",
            ["replyAttachment"] = replyFile, ["writtenReply"] = "yes",
        }, ct: ct);
        await ctx.At(-4, "09:45", ct);
        await ctx.CompleteTask("fin.deputy", audit.Id, Letter.Confirm, "approve", ct: ct);
        await ctx.At(-4, "13:30", ct);
        await ctx.CompleteTask("sec.head", audit.Id, Letter.Outgoing, null, new JsonObject
        {
            ["outgoingNo"] = reply.Number, ["sentOn"] = ctx.StepDay(), ["sendMethod"] = "courier",
        }, ct: ct);
        await ctx.ExpectEnded(audit.Id, Letter.Replied, ct);
        // the secretariat files the letter it sent
        await ctx.At(-4, "14:20", ct);
        var letters = await LibraryId(ctx.Service<Db>(), Libraries.LettersKey, ct);
        await ctx.UploadDocument("sec.archive", letters, await FolderId(ctx.Service<Db>(), letters, Libraries.OutgoingFolder, ct), "نامهٔ-ص-۱۴۰۵-۲۳۱.pdf",
            reply.ToPdf(ctx.BuiltAt), DemoFiles.PdfType, reply.Subject, metadata: new JsonObject
            {
                ["direction"] = "outgoing", ["letterNumber"] = reply.Number, ["letterDate"] = ctx.StepDay(), ["counterpart"] = Papers.AuditorName,
            }, tags: ["حسابرسی"], ct: ct);

        // the contractor announces a release: the PMO's head refers it to the project manager, sends the report back once,
        // then confirms it; no written reply, so the case ends archived; routed within hours, closed in three days
        await ctx.At(-4, "10:15", ct);
        var releaseScan = await ctx.UploadFile("sec.archive", "نامهٔ-۳۸۷-نوآوران-افق.pdf", Dated(Papers.ReleaseNotice, ctx.StepWorkingDate(-1)).ToPdf(ctx.BuiltAt),
            DemoFiles.PdfType, ct);
        var release = await ctx.StartCase("sec.archive", LetterKey, new JsonObject
        {
            ["registeredOn"] = ctx.StepDay(), ["senderOrg"] = Papers.ContractorName, ["senderLetterNo"] = Papers.ReleaseNotice.Number,
            ["senderLetterDate"] = ctx.StepWorkingDay(-1), ["urgency"] = "normal", ["subject"] = Papers.ReleaseNotice.Subject,
            ["summary"] = "پیمانکار پشتیبانی آماده بودن نسخهٔ ۴٫۲ همراه‌بانک را اعلام کرده و استقرار در نخستین پنجشنبهٔ ماه آینده را پیشنهاد داده است.",
            ["classification"] = "normal", ["receivingUnit"] = ctx.UnitValue("it-pmo"), ["letterScan"] = releaseScan,
        }, ct);
        await ctx.At(-4, "13:40", ct);
        await ctx.CompleteTask("pmo.head", release.Id, Letter.Referral, null, new JsonObject
        {
            ["referTo"] = ctx.UserValue("pm.hosseini"), ["managerNote"] = "زمان استقرار را با برنامهٔ انتشار تطبیق دهید و نتیجه را گزارش کنید.",
            ["replyDeadline"] = ctx.StepWorkingDay(2),
        }, ct: ct);
        await ctx.At(-3, "11:00", ct);
        await ctx.CompleteTask("pm.hosseini", release.Id, Letter.Action, null, new JsonObject
        {
            ["draftReply"] = "زمان پیشنهادی با برنامهٔ انتشار هم‌خوان است و استقرار در پنجرهٔ نگهداری انجام می‌شود.", ["writtenReply"] = "no",
        }, ct: ct);
        await ctx.At(-3, "14:30", ct);
        await ctx.CompleteTask("pmo.head", release.Id, Letter.Confirm, Letter.Revise,
            comment: "نظر ادارهٔ زیرساخت دربارهٔ پنجرهٔ نگهداری و نسخهٔ پشتیبان را هم بگیرید و در گزارش بیاورید.", ct: ct);
        await ctx.At(-2, "10:20", ct);
        await ctx.CompleteTask("pm.hosseini", release.Id, Letter.Action, null, new JsonObject
        {
            ["draftReply"] = "با ادارهٔ زیرساخت و شبکه هماهنگ شد: استقرار در نخستین پنجشنبهٔ ماه آینده از ساعت ۲۲ انجام می‌شود و نسخهٔ پشتیبان پیش از آن گرفته می‌شود. نتیجه تلفنی به شرکت اعلام شد و پاسخ کتبی لازم نیست.",
            ["writtenReply"] = "no",
        }, ct: ct);
        await ctx.At(-2, "13:50", ct);
        await ctx.CompleteTask("pmo.head", release.Id, Letter.Confirm, "approve", ct: ct);
        await ctx.ExpectEnded(release.Id, Letter.Archived, ct);

        // a training institute offers a course: HR's deputy refers it to training, whose head enrols six people the next day;
        // no written reply, so the case ends archived once the deputy confirms
        await ctx.At(-3, "09:10", ct);
        var courseScan = await ctx.UploadFile("sec.head", "نامهٔ-۲۹۸-آموزش-پارسه.pdf", Dated(Papers.CourseOffer, ctx.StepWorkingDate(-1)).ToPdf(ctx.BuiltAt),
            DemoFiles.PdfType, ct);
        var course = await ctx.StartCase("sec.head", LetterKey, new JsonObject
        {
            ["registeredOn"] = ctx.StepDay(), ["senderOrg"] = Papers.InstituteName, ["senderLetterNo"] = Papers.CourseOffer.Number,
            ["senderLetterDate"] = ctx.StepWorkingDay(-1), ["urgency"] = "normal", ["subject"] = Papers.CourseOffer.Subject,
            ["summary"] = "مؤسسه دورهٔ سه‌روزهٔ امنیت سایبری در بانکداری الکترونیک را در دو نوبت برگزار می‌کند و از بانک خواسته کارکنان فناوری اطلاعات را معرفی کند.",
            ["classification"] = "normal", ["receivingUnit"] = ctx.UnitValue("hr"), ["letterScan"] = courseScan,
        }, ct);
        await ctx.At(-3, "11:20", ct);
        await ctx.CompleteTask("hr.deputy", course.Id, Letter.Referral, null, new JsonObject
        {
            ["referTo"] = ctx.UserValue("hr.training"), ["managerNote"] = "با نیازسنجی آموزشی امسال مقایسه کنید و اگر مناسب است ثبت‌نام کنید.",
            ["replyDeadline"] = ctx.StepWorkingDay(5),
        }, ct: ct);
        await ctx.At(-2, "10:40", ct);
        await ctx.CompleteTask("hr.training", course.Id, Letter.Action, null, new JsonObject
        {
            ["draftReply"] = "سرفصل‌ها با نیاز آموزشی کارکنان فناوری اطلاعات هم‌خوان است. شش نفر از ادارهٔ توسعهٔ نرم‌افزار و ادارهٔ زیرساخت و شبکه در نوبت دوم ثبت‌نام شدند؛ ثبت‌نام از سامانهٔ مؤسسه انجام شد و پاسخ کتبی لازم نیست.",
            ["writtenReply"] = "no",
        }, ct: ct);
        await ctx.At(-1, "09:30", ct);
        await ctx.CompleteTask("hr.deputy", course.Id, Letter.Confirm, "approve", ct: ct);
        await ctx.ExpectEnded(course.Id, Letter.Archived, ct);

        // waiting: the insurer's letter, registered two hours ago, at «بررسی و ارجاع» for the deputy of human capital
        await ctx.Ago("PT2H", ct);
        var insuranceScan = await ctx.UploadFile("sec.head", "نامهٔ-۱۲۵۴-بیمه.pdf", Dated(Papers.InsuranceRenewal, ctx.StepWorkingDate(-2)).ToPdf(ctx.BuiltAt),
            DemoFiles.PdfType, ct);
        var waiting = await ctx.StartCase("sec.head", LetterKey, new JsonObject
        {
            ["registeredOn"] = ctx.StepDay(), ["senderOrg"] = Papers.InsurerName, ["senderLetterNo"] = Papers.InsuranceRenewal.Number,
            ["senderLetterDate"] = ctx.StepWorkingDay(-2), ["urgency"] = "urgent", ["subject"] = Papers.InsuranceRenewal.Subject,
            ["summary"] = "بیمه‌گر پیشنهاد تمدید یک‌سالهٔ بیمهٔ تکمیلی درمان کارکنان با افزایش پانزده درصدی حق بیمه را فرستاده و فهرست به‌روز کارکنان را خواسته است.",
            ["classification"] = "normal", ["receivingUnit"] = ctx.UnitValue("hr"), ["letterScan"] = insuranceScan,
        }, ct);
        await ctx.ExpectWaiting(waiting.Id, Letter.Referral, "hr.deputy", ct);
        ctx.Note($"EDMS: incoming letter {waiting.Number} of sec.head waits at «{Letter.Referral}» in hr.deputy's kartable.");
    }

    private static async Task LoanCases(DemoContext ctx, CancellationToken ct)
    {
        // an internal project file: the manager approves, the archive hands it over the next morning and takes it back days later
        await ctx.At(-11, "09:00", ct);
        var project = await ctx.StartCase("pm.mohammadi", LoanKey, new JsonObject
        {
            ["documentTitle"] = "پروندهٔ پروژهٔ سامانهٔ همراه‌بانک - فاز یک", ["documentNumber"] = "پ/۱۴۰۳/۰۱۸", ["copyType"] = "physical",
            ["neededOn"] = ctx.StepWorkingDay(1), ["days"] = 7, ["reason"] = "بررسی درس‌آموخته‌های فاز یک برای برنامه‌ریزی فاز دو",
        }, ct);
        await ctx.At(-11, "11:30", ct);
        await ctx.CompleteTask("pmo.head", project.Id, Loan.ManagerApproval, "approve", ct: ct);
        await ctx.At(-11, "14:00", ct);
        await ctx.CompleteTask("sec.archive", project.Id, Loan.ArchiveReview, null, new JsonObject
        {
            ["available"] = "yes", ["docClassification"] = "internal", ["shelf"] = "قفسهٔ ۱۲، ردیف ۳", ["archiveNote"] = "پرونده کامل است: دو زونکن.",
        }, ct: ct);
        await ctx.At(-10, "09:15", ct);
        await ctx.CompleteTask("sec.archive", project.Id, Loan.Handover, null, new JsonObject { ["handedOverOn"] = ctx.StepDay() }, ct: ct);
        await ctx.At(Within(ctx, -10, 3, 7), "12:30", ct);
        await ctx.CompleteTask("sec.archive", project.Id, Loan.Return, null, new JsonObject
        {
            ["returnedOn"] = ctx.StepDay(), ["returnCondition"] = "intact",
        }, ct: ct);
        await ctx.ExpectEnded(project.Id, Loan.Returned, ct);

        // the original of a confidential contract for the auditor: legal approves too; the auditor reads it at the bank the
        // next day and it comes back that afternoon
        await ctx.At(-6, "08:40", ct);
        var contract = await ctx.StartCase("fin.acc", LoanKey, new JsonObject
        {
            ["documentTitle"] = "اصل " + Papers.SupportContract.Title, ["documentNumber"] = Papers.SupportContract.Number, ["copyType"] = "physical",
            ["neededOn"] = ctx.StepWorkingDay(1), ["days"] = 3, ["reason"] = "ارائه به حسابرس مستقل در رسیدگی به قراردادهای بیش از ده میلیارد ریال",
        }, ct);
        await ctx.At(-6, "10:10", ct);
        await ctx.CompleteTask("fin.deputy", contract.Id, Loan.ManagerApproval, "approve", ct: ct);
        await ctx.At(-6, "11:30", ct);
        await ctx.CompleteTask("sec.archive", contract.Id, Loan.ArchiveReview, null, new JsonObject
        {
            ["available"] = "yes", ["docClassification"] = "confidential", ["shelf"] = "گاوصندوق اسناد محرمانه، ردیف ۱", ["archiveNote"] = "اصل قرارداد با دو پیوست.",
        }, ct: ct);
        await ctx.At(-6, "14:20", ct);
        await ctx.CompleteTask("legal.head", contract.Id, Loan.LegalApproval, "approve",
            comment: "فقط برای ارائه به حسابرس و در محل بانک؛ از آن رونوشت گرفته نشود.", ct: ct);
        await ctx.At(-5, "08:30", ct);
        await ctx.CompleteTask("sec.archive", contract.Id, Loan.Handover, null, new JsonObject { ["handedOverOn"] = ctx.StepDay() }, ct: ct);
        await ctx.At(-5, "14:45", ct);
        await ctx.CompleteTask("sec.archive", contract.Id, Loan.Return, null, new JsonObject
        {
            ["returnedOn"] = ctx.StepDay(), ["returnCondition"] = "intact",
        }, ct: ct);
        await ctx.ExpectEnded(contract.Id, Loan.Returned, ct);

        // the reject path: the manager turns it down with a reason
        await ctx.At(-2, "10:50", ct);
        var minutes = await ctx.StartCase("pm.hosseini", LoanKey, new JsonObject
        {
            ["documentTitle"] = "صورت‌جلسه‌های هیئت‌مدیرهٔ سال ۱۴۰۴", ["copyType"] = "electronic", ["neededOn"] = ctx.StepWorkingDay(2), ["days"] = 5,
            ["reason"] = "آشنایی با مصوبات مربوط به پروژه‌های فناوری اطلاعات",
        }, ct);
        await ctx.At(-2, "13:30", ct);
        await ctx.CompleteTask("pmo.head", minutes.Id, Loan.ManagerApproval, "reject",
            comment: "مصوبات مربوط به پروژه‌ها در گزارش ماهانهٔ دفتر آمده است؛ صورت‌جلسه‌های کامل لازم نیست.", ct: ct);
        await ctx.ExpectEnded(minutes.Id, Rejected, ct);

        // out on loan: the as-built drawings of the head office for two weeks of cabling work — approved, found and handed
        // over the same day, due back when the two weeks end
        await ctx.OnLastWorkingDay("08:20", ct);
        var drawings = await ctx.StartCase("infra.head", LoanKey, new JsonObject
        {
            ["documentTitle"] = "نقشه‌های چون‌ساخت تأسیسات و شبکهٔ ساختمان مرکزی", ["documentNumber"] = "ن/۱۳۹۸/۰۰۷", ["copyType"] = "physical",
            ["neededOn"] = ctx.StepDay(), ["days"] = 14, ["reason"] = "طراحی مسیر کابل‌کشی تازهٔ مرکز داده و هماهنگی با پیمانکار تأسیسات",
        }, ct);
        await ctx.OnLastWorkingDay("09:35", ct);
        await ctx.CompleteTask("it.deputy", drawings.Id, Loan.ManagerApproval, "approve", ct: ct);
        await ctx.OnLastWorkingDay("10:50", ct);
        await ctx.CompleteTask("sec.archive", drawings.Id, Loan.ArchiveReview, null, new JsonObject
        {
            ["available"] = "yes", ["docClassification"] = "internal", ["shelf"] = "قفسهٔ نقشه‌ها، کشوی ۴", ["archiveNote"] = "سه لولهٔ نقشه، فهرست برگ‌ها پیوست است.",
        }, ct: ct);
        await ctx.OnLastWorkingDay("13:10", ct);
        await ctx.CompleteTask("sec.archive", drawings.Id, Loan.Handover, null, new JsonObject { ["handedOverOn"] = ctx.StepDay() }, ct: ct);
        await ctx.ExpectWaiting(drawings.Id, Loan.Return, "sec.archive", ct);
        ctx.Note($"EDMS: document loan {drawings.Number} of infra.head is out until its return, in sec.archive's kartable at «{Loan.Return}».");
    }
}
