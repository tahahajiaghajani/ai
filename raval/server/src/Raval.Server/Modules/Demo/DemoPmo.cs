using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Persian;
using static Raval.Modules.Demo.DemoBpmn;
using SimpleModel = Raval.Modules.Bpm.Model.SimpleModel;

namespace Raval.Modules.Demo;

/// <summary>
/// The workspace «مدیریت پروژه» (docs/spec/DEMO.md §4.5, sample cases §4.7): the lists «پروژه‌ها» (with its status workflow)
/// and «پیمانکاران» (with the contractors' sensitive Sheba), and four processes — the risk register, contractors'
/// invoices, change requests and the project charter, whose last step adds the project to «پروژه‌ها» through the formRecord
/// connector. <see cref="Seed"/> builds and permits them, <see cref="SeedCases"/> fills the lists and drives the sample
/// cases through the engine as the people themselves. Step and end names are constants here: the scenario tests
/// (tests/Raval.Tests/Demo/DemoPmoTests.cs) find the tasks by them.
/// </summary>
public sealed class DemoPmo : IDemoWorkspace
{
    public const string WorkspaceKey = "pmo";
    public const string WorkspaceName = "مدیریت پروژه";
    /// <summary>The quick sign-in's group for the people of this workspace (attributes.demoHint).</summary>
    public const string HintName = "مدیریت پروژه";

    /// <summary>The list «پروژه‌ها» (status workflow; the IT units and the managers read it, the PMO team keeps it).</summary>
    public const string ProjectsKey = "projects";
    /// <summary>The list «پیمانکاران» (Sheba sensitive, masked to its last four digits; the PMO team keeps it).</summary>
    public const string ContractorsKey = "contractors";
    public const string RiskKey = "risk";
    public const string InvoiceKey = "invoice";
    public const string ChangeKey = "change-request";
    public const string CharterKey = "project-charter";

    /// <summary>The custom permission level «خواندن با داده‌های حساس» (read + ViewSensitive) the finance team holds on
    /// invoices, so that the accountant and the treasurer read the contractor's Sheba whole; created by
    /// <see cref="DemoPmoHelpers.EnsurePermissionLevel"/>.</summary>
    public const string ReadSensitiveLevel = "read_sensitive";

    /// <summary>The end every rejected PMO case reaches.</summary>
    public const string Rejected = "رد شد";

    /// <summary>«پروژه‌ها»: the status workflow (values of the status field and the ids of its transitions).</summary>
    public static class Projects
    {
        public const string Name = "پروژه‌ها";
        public const string StatusField = "status";
        public const string Proposed = "proposed";
        public const string Active = "active";
        public const string OnHold = "onHold";
        public const string Closed = "closed";
        /// <summary>proposed → active: the PMO manager.</summary>
        public const string StartTransition = "start";
        /// <summary>active → onHold: the PMO manager or the project's manager, giving the reason (holdReason).</summary>
        public const string HoldTransition = "hold";
        /// <summary>onHold → active: the PMO manager.</summary>
        public const string ResumeTransition = "resume";
        /// <summary>active → closed: the PMO manager, once the progress is 100%.</summary>
        public const string CloseTransition = "close";
        /// <summary>The five projects the sample data lists (<see cref="SeedCases"/>), with their status after it.</summary>
        public static readonly IReadOnlyList<ProjectDef> Seeded =
        [
            new("PRJ-101", "پیاده‌سازی بانکداری باز", "pm.hosseini", "it.deputy", "it-dev", -120, 240, 18_000_000_000, 35, Active,
                "درگاه API بانکداری باز برای شرکت‌های فناوری مالی: حساب‌ها، تراکنش‌ها و پرداخت، با احراز هویت OAuth و پایش مصرف"),
            new("PRJ-102", "نوسازی سامانهٔ کارت", "pm.mohammadi", "fin.deputy", "it-dev", -200, 60, 25_000_000_000, 70, Active,
                "جایگزینی سامانهٔ صدور و مدیریت کارت با نسخه‌ای سازگار با شاپرک و کارت‌های بدون تماس"),
            new("PRJ-103", "مهاجرت مرکز داده", "pm.hosseini", "it.deputy", "it-infra", -90, 300, 42_000_000_000, 20, OnHold,
                "انتقال سرورها و سامانه‌های اصلی به مرکز دادهٔ تازه با کمترین توقف خدمت",
                "در انتظار امضای قرارداد اجارهٔ فضای مرکز دادهٔ پشتیبان؛ تا آن زمان جابه‌جایی تجهیزات انجام نمی‌شود."),
            new("PRJ-104", "احراز هویت دیجیتال (eKYC)", "pm.mohammadi", "ceo", "it-dev", 20, 380, 9_500_000_000, 0, Proposed,
                "افتتاح حساب غیرحضوری با تطبیق چهره، استعلام ثبت احوال و امضای دیجیتال"),
            new("PRJ-105", "همراه‌بانک نسخهٔ ۵", "pm.hosseini", "it.deputy", "it-dev", -400, -15, 12_000_000_000, 100, Closed,
                "بازطراحی همراه‌بانک با ورود بیومتریک، انتقال کارت‌به‌کارت و پرداخت قبوض"),
        ];
        /// <summary>The projects the sample charters add (proposed, linked to their charter's case).</summary>
        public static readonly string[] FromCharters = ["PRJ-106", "PRJ-107"];
        public static ProjectDef ByCode(string code) => Seeded.First(p => p.Code == code);
    }

    /// <summary>A project of the sample data: its manager, sponsor and unit by the directory's names, its dates in days from
    /// the day of seeding, and the status the seeding leaves it in (<see cref="Projects"/>; a held project says why).</summary>
    public sealed record ProjectDef(string Code, string Name, string Manager, string Sponsor, string Unit, int StartIn, int EndIn, long Budget,
        int Progress, string Status, string Description, string? HoldReason = null);

    /// <summary>«پیمانکاران»: the five fictional companies of the sample data (national ids and Shebas pass their checksums).</summary>
    public static class Contractors
    {
        public const string Name = "پیمانکاران";
        public static readonly IReadOnlyList<ContractorDef> Seeded =
        [
            new("شرکت داده‌پردازان آرمان", "10320045613", "411122334455", "software", "مهندس سعید آرمان‌فر", "09122000101", "info@arman-dp.example",
                "IR540012000000214507811301", "1404-PMO-018", 25_000_000_000, 300),
            new("شرکت فناوران شبکهٔ پارس", "10861097320", "411198765432", "infrastructure", "مهندس نادر پارسا", "09122000102", "contracts@pars-net.example",
                "IR580017000000301122456702", "1404-PMO-022", 40_000_000_000, 420),
            new("شرکت امن‌پردازان سپهر", "10320088745", "411155667788", "security", "مهندس لادن سپهری", "09122000103", "office@sepehr-sec.example",
                "IR710018000000400987321503", "1404-PMO-031", 12_000_000_000, 200),
            new("شرکت مشاوران فرآیند نوین", "10102419350", "411133445566", "consulting", "دکتر پیمان نوین", "09122000104", "info@novin-process.example",
                "IR520054000000110654987004", "1403-PMO-047", 6_000_000_000, 90),
            new("شرکت پرداخت‌گستر افق", "10845032169", "411177889900", "payments", "مهندس هانیه افقی", "09122000105", "sales@ofogh-pay.example",
                "IR470056000000880123456705", "1404-PMO-009", 30_000_000_000, 330),
        ];
        /// <summary>A seeded contractor by a part of its name (آرمان، پارس، سپهر، نوین، افق).</summary>
        public static ContractorDef ByName(string part) => Seeded.First(c => c.Name.Contains(part, StringComparison.Ordinal));
    }

    /// <summary>A contractor of the sample data; its lookup value in a case form is its national id.</summary>
    public sealed record ContractorDef(string Name, string NationalId, string EconomicCode, string Activity, string ContactPerson, string Mobile,
        string Email, string Sheba, string ContractNumber, long ContractCeiling, int ContractEndsIn);

    /// <summary>«ثبت و پایش ریسک»: steps, ends and the fields each step fills.</summary>
    public static class Risk
    {
        public const string Name = "ثبت و پایش ریسک";
        public const string Assessment = "ارزیابی ریسک";
        public const string Committee = "تصمیم کمیتهٔ ریسک";
        public const string Actions = "اجرای اقدامات پاسخ";
        public const string Close = "تأیید و بستن ریسک";
        public const string Closed = "ریسک بسته شد";
        /// <summary>From this score (probability × impact) on, the risk committee decides.</summary>
        public const int CommitteeScore = 12;
        public static readonly string[] AssessmentFields = ["probability", "impact", "riskOwner", "strategy", "responseActions", "deadline"];
        public static readonly string[] CommitteeFields = ["committeeDecision", "committeeBudget", "committeeNote"];
        public static readonly string[] ExecutionFields = ["actionsTaken", "evidence"];
        public static readonly string[] ClosingFields = ["monitoringNotes", "closedOn"];
    }

    /// <summary>«تأیید صورتحساب پیمانکار»: steps, ends and the fields each step fills.</summary>
    public static class Invoice
    {
        public const string Name = "تأیید صورتحساب پیمانکار";
        public const string PmoControl = "کنترل دفتر مدیریت پروژه";
        public const string Fix = "اصلاح صورتحساب";
        public const string DeputyApproval = "تأیید معاون فناوری";
        /// <summary>The approval above the PMO's control when the IT deputy did that control (an invoice of the PMO's head, by
        /// the four-eyes rule): the CEO approves in the deputy's place, so that nobody approves one invoice twice.</summary>
        public const string CeoApproval = "تأیید مدیرعامل";
        public const string Accounting = "بررسی و ثبت سند مالی";
        public const string Payment = "پرداخت";
        public const string Paid = "پرداخت شد";
        /// <summary>Above this total (amount and 10% VAT, rials) the IT deputy approves as well (the CEO when the IT deputy
        /// did the PMO's control).</summary>
        public const long DeputyTotal = 2_000_000_000;
        /// <summary>What the initiator may change when the PMO asks for a correction.</summary>
        public static readonly string[] FixFields = ["invoiceNumber", "invoiceDate", "period", "services", "amount", "acceptedProgress", "invoiceFile"];
        public static readonly string[] AccountingFields = ["accountCode", "voucherNumber"];
        public static readonly string[] PaymentFields = ["paymentDate", "trackingNumber"];
    }

    /// <summary>«درخواست تغییر»: steps, ends and the fields each step fills.</summary>
    public static class Change
    {
        public const string Name = "درخواست تغییر";
        public const string Analysis = "تحلیل اثر";
        public const string Ccb = "تصمیم کمیتهٔ کنترل تغییرات";
        public const string Apply = "اعمال تغییر در برنامه";
        public const string Applied = "تغییر اعمال شد";
        public const string Deferred = "به تعویق افتاد";
        public static readonly string[] AnalysisFields = ["timeImpactDays", "costImpact", "scopeImpact", "changeRisks", "recommendation"];
        public static readonly string[] CcbFields = ["ccbResolution"];
        public static readonly string[] ApplyFields = ["baselineUpdated", "newEndDate"];
    }

    /// <summary>«منشور و شروع پروژه»: steps, ends and the fields each step fills.</summary>
    public static class Charter
    {
        public const string Name = "منشور و شروع پروژه";
        public const string PmoReview = "بررسی دفتر مدیریت پروژه";
        public const string Fix = "اصلاح منشور";
        public const string DeputyApproval = "تأیید معاون فناوری";
        public const string CeoApproval = "تأیید مدیرعامل";
        public const string AssignManager = "تعیین مدیر پروژه";
        public const string Started = "پروژه آغاز شد";
        /// <summary>Above this budget (rials) the CEO approves as well — unless he proposed the charter or approved it already
        /// in the IT deputy's place (a charter of the IT deputy's own, or one the IT deputy reviewed in the PMO's place).</summary>
        public const long CeoBudget = 10_000_000_000;
        public static readonly string[] ReviewFields = ["priority", "pmoAssessment"];
        public static readonly string[] AssignFields = ["projectManager"];
    }

    /// <summary>The people the PMO's presentation shows (the quick sign-in lists them under «مدیریت پروژه»).</summary>
    public static readonly string[] People =
    [
        "pmo.head", "pm.hosseini", "pm.mohammadi", "it.deputy", "dev.head", "dev.ghasemi", "infra.head", "ceo", "fin.deputy", "fin.acc",
        "fin.treasury", "legal.head",
    ];

    /// <summary>Who oversees the PMO from above it: they read its risks and invoices (the contractor's Sheba masked) and
    /// monitor its four processes, so its dashboard reads for them as for the PMO (docs/DEMO_FA.md).</summary>
    public static readonly string[] Overseers = ["it.deputy", DemoDirectory.RootManager];

    public int Order => 20;
    public string Key => WorkspaceKey;

    // ============================================================================================ Seed
    public async Task Seed(DemoContext ctx, CancellationToken ct)
    {
        var ws = await ctx.CreateWorkspace(WorkspaceKey, WorkspaceName, "پروژه‌ها، پیمانکاران، ریسک‌ها، صورتحساب‌ها، درخواست‌های تغییر و منشور پروژه‌ها",
            "project", "indigo", ct: ct);
        await ctx.Grant(ws.SecurableId, DemoPrincipal.Group("pmo-team"), "full_control", "تیم مدیریت پروژه فضای کاری را اداره می‌کند", ct: ct);

        // the lists: the IT units choose projects in risks and change requests, the managers follow the portfolio
        var projects = await ctx.CreateForm(WorkspaceKey, ProjectsKey, Projects.Name, ProjectsList(ctx), kind: "list",
            description: "سبد پروژه‌های فناوری اطلاعات با وضعیت، بودجه و پیشرفت", icon: "project", ct: ct);
        await ctx.Grant(projects.SecurableId, DemoPrincipal.Unit("it", includeSubUnits: true), "read",
            "واحدهای فناوری اطلاعات پروژه‌ها را می‌بینند و در ریسک و درخواست تغییر انتخاب می‌کنند", ct: ct);
        await ctx.Grant(projects.SecurableId, DemoPrincipal.Group("managers"), "read", "مدیران سبد پروژه‌ها را دنبال می‌کنند", ct: ct);
        await ctx.CreateForm(WorkspaceKey, ContractorsKey, "پیمانکاران", ContractorsList(), kind: "list",
            description: "پیمانکاران طرف قرارداد با شناسهٔ ملی، شمارهٔ شبا و سقف قرارداد", icon: "solution", ct: ct);

        // the case forms: whoever starts a process chooses its lookups on its form (BrowseStructure); a record of a case
        // form is never added outside its process (itemLevel.edit = none)
        var risk = await ctx.CreateForm(WorkspaceKey, RiskKey, Risk.Name, RiskForm(), description: "شناسایی، ارزیابی، پاسخ و پایش ریسک‌های پروژه", icon: "warning", ct: ct);
        var invoice = await ctx.CreateForm(WorkspaceKey, InvoiceKey, Invoice.Name, InvoiceForm(), description: "صورتحساب پیمانکار با مالیات، سند مالی و پرداخت", icon: "audit", ct: ct);
        var change = await ctx.CreateForm(WorkspaceKey, ChangeKey, Change.Name, ChangeForm(), description: "درخواست تغییر دامنه، زمان، هزینه یا فنی پروژه", icon: "swap", ct: ct);
        var charter = await ctx.CreateForm(WorkspaceKey, CharterKey, Charter.Name, CharterForm(), description: "منشور پروژهٔ تازه تا تعیین مدیر پروژه", icon: "flag", ct: ct);

        // the finance team reads invoices with the contractor's Sheba whole (a level of its own: read + sensitive data)
        await ctx.EnsurePermissionLevel(ReadSensitiveLevel, "خواندن با داده‌های حساس",
            "دسترسی «خواندن» به‌علاوهٔ دیدن فیلدهای حساس بدون ماسک (مانند شمارهٔ شبا)", BuiltinLevels.ReadLevel.Perms | Perm.ViewSensitive, ct);
        await ctx.Grant(invoice.SecurableId, DemoPrincipal.Group("finance-team"), ReadSensitiveLevel, "تیم مالی صورتحساب‌ها را با شمارهٔ شبای کامل می‌بیند", ct: ct);
        // the IT deputy and the CEO read the risks and the invoices (the PMO's dashboard is theirs as well); the Sheba stays
        // masked for them as for everyone outside the PMO and finance
        foreach (var person in Overseers)
            foreach (var form in new[] { risk, invoice })
                await ctx.Grant(form.SecurableId, DemoPrincipal.Person(person), "read",
                    "معاون فناوری اطلاعات و مدیرعامل ریسک‌ها و صورتحساب‌ها را می‌خوانند (شبای پیمانکار پوشیده)", ct: ct);

        var riskProcess = await ctx.CreateProcess(WorkspaceKey, RiskKey, Risk.Name, RiskProcess(ctx), new DemoProcessOptions(
            "ریسک‌های پروژه از گزارش تا بستن: ارزیابی مدیر پروژه، کمیتهٔ ریسک برای امتیاز ۱۲ و بیشتر، اقدامات پاسخ و پایش", WorkspaceName, "warning",
            Settings: Settings("RK", "ریسک: {{title}}")), ct);
        var invoiceProcess = await ctx.CreateProcess(WorkspaceKey, InvoiceKey, Invoice.Name, InvoiceProcess(ctx), new DemoProcessOptions(
            "کنترل دفتر مدیریت پروژه، تأیید معاون فناوری برای بیش از دو میلیارد ریال، سند مالی و پرداخت", WorkspaceName, "audit",
            Settings: Settings("INV", "صورتحساب {{invoiceNumber}} — {{contractor.label}}")), ct);
        var changeProcess = await ctx.CreateProcess(WorkspaceKey, ChangeKey, Change.Name, ChangeProcess(ctx), new DemoProcessOptions(
            "تحلیل اثر تغییر، تصمیم کمیتهٔ کنترل تغییرات و به‌روزرسانی برنامهٔ پروژه", WorkspaceName, "swap",
            Settings: Settings("CR", "تغییر: {{title}}")), ct);
        var charterProcess = await ctx.CreateProcess(WorkspaceKey, CharterKey, Charter.Name, CharterProcess(ctx), new DemoProcessOptions(
            "منشور پروژه تا تأیید، تعیین مدیر پروژه و ثبت در فهرست پروژه‌ها", WorkspaceName, "flag",
            Settings: Settings("PC", "منشور {{name}}")), ct);

        // who starts what (each grant copies the workspace's permissions first: the PMO team keeps managing them)
        foreach (var (form, process) in new[] { (risk, riskProcess), (change, changeProcess) })
        {
            await ctx.Grant(process.SecurableId, DemoPrincipal.Unit("it", includeSubUnits: true), "submit", "واحدهای فناوری اطلاعات ریسک و درخواست تغییر ثبت می‌کنند", ct: ct);
            await ctx.Grant(form.SecurableId, DemoPrincipal.Unit("it", includeSubUnits: true), "submit", ct: ct);
        }
        await ctx.Grant(invoiceProcess.SecurableId, DemoPrincipal.Role("project-manager"), "submit", "مدیران پروژه صورتحساب پیمانکاران را ثبت می‌کنند", ct: ct);
        await ctx.Grant(invoice.SecurableId, DemoPrincipal.Role("project-manager"), "submit", ct: ct);
        await ctx.Grant(invoiceProcess.SecurableId, DemoPrincipal.Group("finance-team"), "monitor", "تیم مالی پرونده‌های صورتحساب را دنبال می‌کند", ct: ct);
        await ctx.Grant(charterProcess.SecurableId, DemoPrincipal.Group("managers"), "submit", "مدیران منشور پروژهٔ تازه پیشنهاد می‌دهند", ct: ct);
        await ctx.Grant(charter.SecurableId, DemoPrincipal.Group("managers"), "submit", ct: ct);
        // ... and follow the PMO's cases: their steps and status read in lists and reports as the PMO reads them
        foreach (var person in Overseers)
            foreach (var process in new[] { riskProcess, invoiceProcess, changeProcess, charterProcess })
                await ctx.Grant(process.SecurableId, DemoPrincipal.Person(person), "monitor",
                    "معاون فناوری اطلاعات و مدیرعامل پرونده‌های دفتر مدیریت پروژه را دنبال می‌کنند", ct: ct);
        // ... and open the workspace from «فضاهای کاری», to reach the lists of risks and invoices: view only, last, so no form
        // with permissions of its own copies it — only «پیمانکاران», which inherits the workspace's, reads for them (masked)
        foreach (var person in Overseers)
            await ctx.Grant(ws.SecurableId, DemoPrincipal.Person(person), "view_only",
                "معاون فناوری اطلاعات و مدیرعامل فهرست ریسک‌ها و صورتحساب‌ها را از فضای کاری باز می‌کنند", ct: ct);

        foreach (var person in People) ctx.Hint(person, HintName);
    }

    private static JsonObject Settings(string prefix, string titleTemplate) => new()
    {
        ["titleTemplate"] = titleTemplate,
        ["numbering"] = new JsonObject { ["prefix"] = prefix, ["digits"] = 4 },
    };

    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    // -------------------------------------------------------------------------------------------- lists
    /// <summary>«پروژه‌ها» and its status workflow: پیشنهادی → در حال اجرا ⇄ متوقف, در حال اجرا → بسته‌شده (at 100%).</summary>
    private static JsonObject ProjectsList(DemoContext ctx)
    {
        var pmoManager = $$"""{"type": "role", "id": "{{ctx.Role("pmo-manager")}}", "name": "مدیر دفتر پروژه‌ها"}""";
        return Json("""
            {
              "components": [
                {"type": "text", "key": "name", "label": "نام پروژه", "required": true, "width": 16, "validation": {"maxLength": 120}},
                {"type": "text", "key": "code", "label": "کد پروژه", "required": true, "width": 8, "unique": true,
                 "uniqueMessage": "پروژه‌ای با این کد ثبت شده است.",
                 "validation": {"pattern": "^PRJ-[0-9]{3}$", "patternMessage": "کد پروژه به شکل PRJ-101 است."}},
                {"type": "user", "key": "projectManager", "label": "مدیر پروژه", "required": true, "width": 8},
                {"type": "user", "key": "sponsor", "label": "حامی پروژه", "required": true, "width": 8},
                {"type": "orgUnit", "key": "unit", "label": "واحد مجری", "required": true, "width": 8},
                {"type": "date", "key": "startDate", "label": "تاریخ شروع", "required": true, "width": 8},
                {"type": "date", "key": "endDate", "label": "تاریخ پایان", "required": true, "width": 8,
                 "validation": {"expr": "isEmpty(startDate) || diffDays(value, startDate) > 0", "exprMessage": "تاریخ پایان باید پس از تاریخ شروع باشد."}},
                {"type": "calc", "key": "durationDays", "label": "مدت (روز)", "width": 8,
                 "calc": "iif(isEmpty(startDate) || isEmpty(endDate), 0, diffDays(endDate, startDate))"},
                {"type": "currency", "key": "budget", "label": "بودجهٔ مصوب (ریال)", "required": true, "width": 12, "showWords": true, "validation": {"min": 0}},
                {"type": "percent", "key": "progress", "label": "درصد پیشرفت", "width": 12, "decimals": 0, "default": 0, "validation": {"min": 0, "max": 100}},
                {"type": "select", "key": "status", "label": "وضعیت", "required": true, "width": 8, "default": "proposed",
                 "options": [{"value": "proposed", "label": "پیشنهادی"}, {"value": "active", "label": "در حال اجرا"},
                             {"value": "onHold", "label": "متوقف"}, {"value": "closed", "label": "بسته‌شده"}]},
                {"type": "textarea", "key": "holdReason", "label": "علت توقف", "validation": {"maxLength": 500}},
                {"type": "textarea", "key": "description", "label": "اهداف و شرح پروژه"}
              ],
              "workflow": {
                "field": "status",
                "initial": "proposed",
                "statuses": [
                  {"value": "proposed", "category": "todo", "color": "blue"},
                  {"value": "active", "category": "doing", "color": "geekblue"},
                  {"value": "onHold", "category": "doing", "color": "orange"},
                  {"value": "closed", "category": "done", "color": "green"}
                ],
                "transitions": [
                  {"id": "start", "label": "شروع اجرا", "from": ["proposed"], "to": "active", "who": [__PMO__]},
                  {"id": "hold", "label": "توقف پروژه", "from": ["active"], "to": "onHold", "who": [__PMO__], "whoFields": ["projectManager"],
                   "screen": ["holdReason"], "require": ["holdReason"]},
                  {"id": "resume", "label": "ازسرگیری اجرا", "from": ["onHold"], "to": "active", "who": [__PMO__]},
                  {"id": "close", "label": "بستن پروژه", "from": ["active"], "to": "closed", "who": [__PMO__],
                   "condition": {"field": "progress", "op": "gte", "value": 100}}
                ]
              },
              "settings": {"titleTemplate": "{{name}}", "itemLevel": {"edit": "none"}}
            }
            """.Replace("__PMO__", pmoManager, StringComparison.Ordinal));
    }

    private static JsonObject ContractorsList() => Json("""
        {
          "components": [
            {"type": "text", "key": "name", "label": "نام شرکت", "required": true, "width": 16, "validation": {"maxLength": 120}},
            {"type": "legalId", "key": "nationalId", "label": "شناسهٔ ملی", "required": true, "width": 8, "unique": true,
             "uniqueMessage": "پیمانکاری با این شناسهٔ ملی ثبت شده است."},
            {"type": "text", "key": "economicCode", "label": "کد اقتصادی", "required": true, "width": 8,
             "validation": {"pattern": "^[0-9]{12}$", "patternMessage": "کد اقتصادی دوازده رقم است."}},
            {"type": "select", "key": "activity", "label": "زمینهٔ فعالیت", "required": true, "width": 8,
             "options": [{"value": "software", "label": "توسعهٔ نرم‌افزار"}, {"value": "infrastructure", "label": "زیرساخت و شبکه"},
                         {"value": "security", "label": "امنیت اطلاعات"}, {"value": "consulting", "label": "مشاوره و مدیریت پروژه"},
                         {"value": "payments", "label": "سامانه‌های پرداخت و کارت"}]},
            {"type": "text", "key": "contactPerson", "label": "نماینده و رابط", "required": true, "width": 8},
            {"type": "mobile", "key": "mobile", "label": "تلفن همراه رابط", "required": true, "width": 8},
            {"type": "email", "key": "email", "label": "ایمیل", "width": 8},
            {"type": "sheba", "key": "sheba", "label": "شمارهٔ شبا", "required": true, "width": 12, "sensitive": true, "mask": "last4"},
            {"type": "text", "key": "contractNumber", "label": "شمارهٔ قرارداد", "required": true, "width": 12},
            {"type": "currency", "key": "contractCeiling", "label": "سقف قرارداد (ریال)", "required": true, "width": 12, "showWords": true,
             "validation": {"min": 0}},
            {"type": "date", "key": "contractEnd", "label": "پایان قرارداد", "width": 12}
          ],
          "settings": {"titleTemplate": "{{name}}", "itemLevel": {"edit": "none"}}
        }
        """);

    // -------------------------------------------------------------------------------------------- case forms
    /// <summary>The risk register: the reporter's part, the project manager's assessment (score and level calculated), the
    /// committee's decision (shown from a score of 12), the owner's actions and the closing review.</summary>
    private static JsonObject RiskForm() => Json("""
        {
          "components": [
            {"type": "lookup", "key": "project", "label": "پروژه", "required": true, "width": 12,
             "optionsSource": {"formKey": "projects", "valueField": "code", "labelField": "name", "filter": {"field": "status", "op": "ne", "value": "closed"}},
             "fill": {"projectManager": "projectManager"}},
            {"type": "user", "key": "projectManager", "label": "مدیر پروژه", "width": 12, "help": "از پروژهٔ انتخاب‌شده پر می‌شود و ارزیابی با اوست"},
            {"type": "text", "key": "title", "label": "عنوان ریسک", "required": true, "width": 16, "validation": {"maxLength": 150}},
            {"type": "select", "key": "category", "label": "دستهٔ ریسک", "required": true, "width": 8,
             "options": [{"value": "technical", "label": "فنی"}, {"value": "schedule", "label": "زمان‌بندی"}, {"value": "cost", "label": "هزینه"},
                         {"value": "vendor", "label": "پیمانکار و تأمین"}, {"value": "security", "label": "امنیت اطلاعات"},
                         {"value": "compliance", "label": "مقررات و انطباق"}, {"value": "resource", "label": "منابع انسانی"}]},
            {"type": "textarea", "key": "description", "label": "شرح ریسک", "required": true, "validation": {"maxLength": 1000}},
            {"type": "textarea", "key": "causes", "label": "علت‌ها و نشانه‌ها", "required": true},
            {"type": "textarea", "key": "consequences", "label": "پیامدهای احتمالی", "required": true},
            {"type": "number", "key": "probability", "label": "احتمال وقوع (۱ تا ۵)", "width": 6, "decimals": 0, "validation": {"min": 1, "max": 5}},
            {"type": "number", "key": "impact", "label": "شدت اثر (۱ تا ۵)", "width": 6, "decimals": 0, "validation": {"min": 1, "max": 5}},
            {"type": "calc", "key": "score", "label": "امتیاز ریسک", "width": 6, "calc": "coalesce(probability, 0) * coalesce(impact, 0)"},
            {"type": "calc", "key": "level", "label": "سطح ریسک", "width": 6,
             "calc": "iif(score >= 15, 'بحرانی', iif(score >= 8, 'بالا', iif(score >= 4, 'متوسط', iif(score >= 1, 'کم', 'ارزیابی‌نشده'))))"},
            {"type": "user", "key": "riskOwner", "label": "مالک ریسک", "width": 12, "help": "کسی که اقدامات پاسخ را انجام می‌دهد"},
            {"type": "select", "key": "strategy", "label": "راهبرد پاسخ", "width": 12,
             "options": [{"value": "avoid", "label": "اجتناب"}, {"value": "mitigate", "label": "کاهش"}, {"value": "transfer", "label": "انتقال"},
                         {"value": "accept", "label": "پذیرش"}]},
            {"type": "textarea", "key": "responseActions", "label": "اقدامات پاسخ برنامه‌ریزی‌شده"},
            {"type": "date", "key": "deadline", "label": "مهلت انجام اقدامات", "width": 12},
            {"type": "radio", "key": "committeeDecision", "label": "تصمیم کمیتهٔ ریسک", "width": 12, "visibleIf": "score >= 12",
             "options": [{"value": "approved", "label": "تأیید برنامهٔ پاسخ"}, {"value": "revised", "label": "تأیید با اصلاح برنامه"}]},
            {"type": "currency", "key": "committeeBudget", "label": "بودجهٔ مصوب پاسخ (ریال)", "width": 12, "showWords": true, "visibleIf": "score >= 12",
             "validation": {"min": 0}},
            {"type": "textarea", "key": "committeeNote", "label": "مصوبهٔ کمیته", "visibleIf": "score >= 12"},
            {"type": "textarea", "key": "actionsTaken", "label": "اقدامات انجام‌شده"},
            {"type": "file", "key": "evidence", "label": "مستندات اقدام", "accept": ".pdf,.jpg,.jpeg,.png,.docx,.xlsx", "maxSizeMb": 10},
            {"type": "textarea", "key": "monitoringNotes", "label": "یادداشت‌های پایش"},
            {"type": "date", "key": "closedOn", "label": "تاریخ بستن ریسک", "width": 12}
          ],
          "settings": {"titleTemplate": "{{title}}", "itemLevel": {"edit": "none"}}
        }
        """);

    /// <summary>A contractor's invoice: the project, the contractor (its Sheba filled, sensitive), the amounts with 10% VAT
    /// and total calculated, the accounting voucher and the payment.</summary>
    private static JsonObject InvoiceForm() => Json("""
        {
          "components": [
            {"type": "lookup", "key": "project", "label": "پروژه", "required": true, "width": 12,
             "optionsSource": {"formKey": "projects", "valueField": "code", "labelField": "name", "filter": {"field": "status", "op": "ne", "value": "proposed"}}},
            {"type": "lookup", "key": "contractor", "label": "پیمانکار", "required": true, "width": 12,
             "optionsSource": {"formKey": "contractors", "valueField": "nationalId", "labelField": "name"},
             "fill": {"sheba": "sheba"}},
            {"type": "sheba", "key": "sheba", "label": "شمارهٔ شبای پیمانکار", "width": 12, "sensitive": true, "mask": "last4",
             "help": "از فهرست پیمانکاران پر می‌شود"},
            {"type": "text", "key": "invoiceNumber", "label": "شمارهٔ صورتحساب", "required": true, "width": 6, "validation": {"maxLength": 30}},
            {"type": "date", "key": "invoiceDate", "label": "تاریخ صورتحساب", "required": true, "width": 6},
            {"type": "text", "key": "period", "label": "دورهٔ صورتحساب", "required": true, "width": 12, "help": "مثلاً «مهر و آبان ۱۴۰۵» یا «فاز دوم»"},
            {"type": "textarea", "key": "services", "label": "شرح خدمات انجام‌شده", "required": true, "validation": {"maxLength": 1000}},
            {"type": "currency", "key": "amount", "label": "مبلغ پیش از مالیات (ریال)", "required": true, "width": 8, "showWords": true, "validation": {"min": 1}},
            {"type": "calc", "key": "vat", "label": "مالیات بر ارزش افزوده ۱۰٪ (ریال)", "width": 8, "calc": "round(coalesce(amount, 0) * 0.1, 0)"},
            {"type": "calc", "key": "total", "label": "مبلغ کل (ریال)", "width": 8, "calc": "coalesce(amount, 0) + coalesce(vat, 0)"},
            {"type": "percent", "key": "acceptedProgress", "label": "درصد پیشرفت تأییدشده", "required": true, "width": 12, "decimals": 0,
             "validation": {"min": 0, "max": 100}},
            {"type": "file", "key": "invoiceFile", "label": "تصویر صورتحساب", "required": true, "width": 12, "accept": ".pdf,.jpg,.jpeg,.png", "maxSizeMb": 10},
            {"type": "text", "key": "accountCode", "label": "کد حساب", "width": 6,
             "validation": {"pattern": "^[0-9]{4,10}$", "patternMessage": "کد حساب چهار تا ده رقم است."}},
            {"type": "text", "key": "voucherNumber", "label": "شمارهٔ سند حسابداری", "width": 6},
            {"type": "date", "key": "paymentDate", "label": "تاریخ پرداخت", "width": 6,
             "validation": {"expr": "isEmpty(invoiceDate) || diffDays(value, invoiceDate) >= 0", "exprMessage": "تاریخ پرداخت نباید پیش از تاریخ صورتحساب باشد."}},
            {"type": "text", "key": "trackingNumber", "label": "شمارهٔ پیگیری پرداخت", "width": 6}
          ],
          "settings": {"titleTemplate": "صورتحساب {{invoiceNumber}}", "itemLevel": {"edit": "none"}}
        }
        """);

    private static JsonObject ChangeForm() => Json("""
        {
          "components": [
            {"type": "lookup", "key": "project", "label": "پروژه", "required": true, "width": 12,
             "optionsSource": {"formKey": "projects", "valueField": "code", "labelField": "name", "filter": {"field": "status", "op": "ne", "value": "closed"}},
             "fill": {"projectManager": "projectManager"}},
            {"type": "user", "key": "projectManager", "label": "مدیر پروژه", "width": 12, "help": "از پروژهٔ انتخاب‌شده پر می‌شود و تحلیل اثر با اوست"},
            {"type": "text", "key": "title", "label": "عنوان تغییر", "required": true, "width": 16, "validation": {"maxLength": 150}},
            {"type": "select", "key": "changeType", "label": "نوع تغییر", "required": true, "width": 8,
             "options": [{"value": "scope", "label": "دامنه"}, {"value": "time", "label": "زمان"}, {"value": "cost", "label": "هزینه"},
                         {"value": "technical", "label": "فنی"}]},
            {"type": "textarea", "key": "description", "label": "شرح تغییر", "required": true, "validation": {"maxLength": 1000}},
            {"type": "textarea", "key": "justification", "label": "دلیل و توجیه", "required": true},
            {"type": "radio", "key": "urgency", "label": "فوریت", "required": true, "width": 12, "default": "normal",
             "options": [{"value": "normal", "label": "عادی"}, {"value": "urgent", "label": "فوری"}, {"value": "critical", "label": "بحرانی"}]},
            {"type": "file", "key": "attachment", "label": "پیوست", "width": 12, "accept": ".pdf,.docx,.xlsx,.png,.jpg,.jpeg", "maxSizeMb": 10},
            {"type": "number", "key": "timeImpactDays", "label": "اثر بر زمان (روز)", "width": 8, "decimals": 0, "validation": {"min": -365, "max": 365}},
            {"type": "currency", "key": "costImpact", "label": "اثر بر هزینه (ریال)", "width": 8, "showWords": true},
            {"type": "select", "key": "recommendation", "label": "پیشنهاد مدیر پروژه", "width": 8,
             "options": [{"value": "approve", "label": "تصویب"}, {"value": "reject", "label": "رد"}, {"value": "defer", "label": "تعویق"}]},
            {"type": "textarea", "key": "scopeImpact", "label": "اثر بر دامنه و کیفیت"},
            {"type": "textarea", "key": "changeRisks", "label": "ریسک‌های اجرای تغییر"},
            {"type": "textarea", "key": "ccbResolution", "label": "مصوبهٔ کمیتهٔ کنترل تغییرات"},
            {"type": "checkbox", "key": "baselineUpdated", "label": "خط مبنای برنامه و بودجه به‌روز شد", "width": 12},
            {"type": "date", "key": "newEndDate", "label": "تاریخ پایان تازهٔ پروژه", "width": 12}
          ],
          "settings": {"titleTemplate": "{{title}}", "itemLevel": {"edit": "none"}}
        }
        """);

    /// <summary>A project charter; its keys are those of «پروژه‌ها» where they meet (name, code, unit, sponsor, dates, budget,
    /// projectManager), as the formRecord connector maps them.</summary>
    private static JsonObject CharterForm() => Json("""
        {
          "components": [
            {"type": "text", "key": "name", "label": "نام پروژه", "required": true, "width": 16, "validation": {"maxLength": 120}},
            {"type": "text", "key": "code", "label": "کد پیشنهادی پروژه", "required": true, "width": 8,
             "validation": {"pattern": "^PRJ-[0-9]{3}$", "patternMessage": "کد پروژه به شکل PRJ-101 است."}},
            {"type": "orgUnit", "key": "unit", "label": "واحد درخواست‌کننده", "required": true, "width": 12, "defaultExpr": "currentUnit()"},
            {"type": "user", "key": "sponsor", "label": "حامی پروژه", "required": true, "width": 12},
            {"type": "textarea", "key": "goals", "label": "اهداف و منافع مورد انتظار", "required": true},
            {"type": "textarea", "key": "scope", "label": "دامنهٔ پروژه", "required": true},
            {"type": "textarea", "key": "outOfScope", "label": "خارج از دامنه"},
            {"type": "textarea", "key": "deliverables", "label": "محصولات و تحویل‌دادنی‌ها", "required": true},
            {"type": "currency", "key": "budget", "label": "بودجهٔ برآوردی (ریال)", "required": true, "width": 8, "showWords": true, "validation": {"min": 1}},
            {"type": "date", "key": "startDate", "label": "تاریخ شروع", "required": true, "width": 8},
            {"type": "date", "key": "endDate", "label": "تاریخ پایان", "required": true, "width": 8,
             "validation": {"expr": "isEmpty(startDate) || diffDays(value, startDate) > 0", "exprMessage": "تاریخ پایان باید پس از تاریخ شروع باشد."}},
            {"type": "textarea", "key": "stakeholders", "label": "ذی‌نفعان کلیدی"},
            {"type": "textarea", "key": "initialRisks", "label": "ریسک‌های اولیه"},
            {"type": "select", "key": "priority", "label": "اولویت", "width": 8,
             "options": [{"value": "high", "label": "بالا"}, {"value": "medium", "label": "متوسط"}, {"value": "low", "label": "پایین"}]},
            {"type": "textarea", "key": "pmoAssessment", "label": "ارزیابی دفتر مدیریت پروژه"},
            {"type": "user", "key": "projectManager", "label": "مدیر پروژه", "width": 12}
          ],
          "settings": {"titleTemplate": "منشور {{name}}", "itemLevel": {"edit": "none"}}
        }
        """);

    // -------------------------------------------------------------------------------------------- processes
    private static SimpleModel RiskProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        string[] later = [.. Risk.CommitteeFields, .. Risk.ExecutionFields, .. Risk.ClosingFields];
        return Model(
        [
            Start("start", "ثبت ریسک", RiskKey, States(("hidden", [.. Risk.AssessmentFields, "score", "level", .. later]))),
            Task("assess", Risk.Assessment, a.Variable("projectManager"), RiskKey, "P2D", States(("required", Risk.AssessmentFields), ("hidden", later))),
            Xor("scoreCheck", "امتیاز ۱۲ یا بیشتر؟"),
            Task("committee", Risk.Committee, a.Group("risk-committee"), RiskKey, "P3D",
                States(("required", ["committeeDecision", "committeeNote"]), ("editable", ["committeeBudget"]),
                    ("hidden", [.. Risk.ExecutionFields, .. Risk.ClosingFields]))),
            Task("actions", Risk.Actions, a.Variable("riskOwner"), RiskKey, "P3D",
                States(("required", ["actionsTaken"]), ("editable", ["evidence"]), ("hidden", Risk.ClosingFields))),
            // whoever assessed it reviews what was done: closes it, or sends it back to the owner with the reason
            Approval("close", Risk.Close, a.SameAs("assess"), RiskKey, "P2D", States(("required", ["monitoringNotes"]), ("editable", ["closedOn"])),
                Outcomes(new("approve", "بستن ریسک"), new("reject", "بازگشت به اجرای اقدامات", "negative", RequireComment: true))),
            Xor("closeResult", "ریسک بسته شود؟"),
            Notify("notifyClosed", "اطلاع به دست‌اندرکاران", "ریسک «{{title}}» بسته شد", "سطح ریسک: {{level}}", "participants"),
            End("closed", Risk.Closed),
        ],
        [
            .. Chain("start", "assess", "scoreCheck"),
            Flow("scoreCheck", "committee", "امتیاز ۱۲ یا بیشتر", $"score >= {Risk.CommitteeScore}"),
            Default("scoreCheck", "actions", "کمتر از ۱۲"),
            Flow("committee", "actions"),
            .. Chain("actions", "close", "closeResult"),
            Flow("closeResult", "notifyClosed", "بستن", Approved("close")),
            Default("closeResult", "actions", "بازگشت به اقدامات"),
            Flow("notifyClosed", "closed"),
        ]);
    }

    /// <summary>
    /// «تأیید صورتحساب پیمانکار»: the PMO controls it (or sends it back to its author; an invoice of the PMO's head goes to the
    /// IT deputy by the four-eyes rule), a total above two billion rials needs the IT deputy's approval — the CEO's when the IT
    /// deputy did the control, so that nobody approves one invoice twice —, then accounting records it and the treasury pays.
    /// </summary>
    private static SimpleModel InvoiceProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        var itDeputy = ctx.User(DemoDirectory.Units.Single(u => u.Key == "it").Manager);
        string[] finance = [.. Invoice.AccountingFields, .. Invoice.PaymentFields];
        var financeHidden = States(("hidden", finance));
        return Model(
        [
            Start("start", "ثبت صورتحساب", InvoiceKey, financeHidden),
            Approval("control", Invoice.PmoControl, a.Role("pmo-manager"), InvoiceKey, "P2D", financeHidden,
                Outcomes(new("approve", "تأیید"), new("revise", "نیاز به اصلاح", "negative", RequireComment: true))),
            Xor("controlResult", "نتیجهٔ کنترل؟"),
            Task("fix", Invoice.Fix, a.Initiator(), InvoiceKey, "P2D", States(("editable", Invoice.FixFields), ("hidden", finance))),
            Xor("bigInvoice", "مبلغ کل بیش از ۲ میلیارد ریال؟"),
            Xor("deputyControlled", "کنترل با معاون فناوری بوده؟"),
            Approval("deputy", Invoice.DeputyApproval, a.UnitManager("it"), InvoiceKey, "P2D", financeHidden),
            Xor("deputyResult", "نظر معاون فناوری؟"),
            Approval("ceo", Invoice.CeoApproval, a.UnitManager(DemoDirectory.RootKey), InvoiceKey, "P2D", financeHidden),
            Xor("ceoResult", "نظر مدیرعامل؟"),
            Task("accounting", Invoice.Accounting, a.Role("accountant"), InvoiceKey, "P2D",
                States(("required", Invoice.AccountingFields), ("hidden", Invoice.PaymentFields))),
            Task("payment", Invoice.Payment, a.Role("treasurer"), InvoiceKey, "P2D", States(("required", Invoice.PaymentFields))),
            Notify("notifyPaid", "اطلاع پرداخت به مدیر پروژه", "صورتحساب {{invoiceNumber}} پرداخت شد", "شمارهٔ پیگیری: {{trackingNumber}}", "initiator"),
            End("paid", Invoice.Paid),
            Notify("notifyRejected", "اطلاع رد صورتحساب", "صورتحساب {{invoiceNumber}} تأیید نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            .. Chain("start", "control", "controlResult"),
            Flow("controlResult", "fix", "نیاز به اصلاح", OutcomeIs("control", "revise")),
            Default("controlResult", "bigInvoice", "تأیید"),
            Flow("fix", "control"),
            Flow("bigInvoice", "deputyControlled", "بیش از ۲ میلیارد ریال", $"total > {Invoice.DeputyTotal}"),
            Default("bigInvoice", "accounting", "تا ۲ میلیارد ریال"),
            // the IT deputy who controlled it in the PMO's place does not approve it again: the CEO does
            Flow("deputyControlled", "ceo", "بله؛ تأیید با مدیرعامل", DoneBy("control", itDeputy)),
            Default("deputyControlled", "deputy", "خیر"),
            Flow("deputy", "deputyResult"),
            Flow("deputyResult", "accounting", "تأیید", Approved("deputy")),
            Default("deputyResult", "notifyRejected", "رد"),
            Flow("ceo", "ceoResult"),
            Flow("ceoResult", "accounting", "تأیید", Approved("ceo")),
            Default("ceoResult", "notifyRejected", "رد"),
            .. Chain("accounting", "payment", "notifyPaid", "paid"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    private static SimpleModel ChangeProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        string[] later = [.. Change.CcbFields, .. Change.ApplyFields];
        return Model(
        [
            Start("start", "ثبت درخواست تغییر", ChangeKey, States(("hidden", [.. Change.AnalysisFields, .. later]))),
            Task("analysis", Change.Analysis, a.Variable("projectManager"), ChangeKey, "P3D",
                States(("required", ["timeImpactDays", "costImpact", "scopeImpact", "recommendation"]), ("editable", ["changeRisks"]), ("hidden", later))),
            Approval("ccb", Change.Ccb, a.Group("ccb"), ChangeKey, "P3D", States(("editable", Change.CcbFields), ("hidden", Change.ApplyFields)),
                Outcomes(new("approve", "تصویب"), new("reject", "رد", "negative", RequireComment: true), new("defer", "تعویق", "neutral", RequireComment: true))),
            Xor("ccbResult", "تصمیم کمیته؟"),
            // whoever analysed the change puts it into the plan
            Task("apply", Change.Apply, a.SameAs("analysis"), ChangeKey, "P2D", States(("required", ["baselineUpdated"]), ("editable", ["newEndDate"]))),
            Notify("notifyApplied", "اطلاع تصویب به درخواست‌کننده", "تغییر «{{title}}» تصویب و در برنامهٔ پروژه اعمال شد", null, "initiator"),
            End("applied", Change.Applied),
            Notify("notifyDeferred", "اطلاع تعویق به درخواست‌کننده", "تصمیم دربارهٔ تغییر «{{title}}» به تعویق افتاد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("deferred", Change.Deferred),
            Notify("notifyRejected", "اطلاع رد به درخواست‌کننده", "تغییر «{{title}}» تصویب نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            .. Chain("start", "analysis", "ccb", "ccbResult"),
            Flow("ccbResult", "apply", "تصویب", Approved("ccb")),
            Flow("ccbResult", "notifyDeferred", "تعویق", OutcomeIs("ccb", "defer")),
            Default("ccbResult", "notifyRejected", "رد"),
            .. Chain("apply", "notifyApplied", "applied"),
            Flow("notifyDeferred", "deferred"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    /// <summary>
    /// «منشور و شروع پروژه»: the PMO reviews (or sends it back to its author; a charter of the PMO's head goes to the IT deputy
    /// by the four-eyes rule), the IT deputy approves (a charter of the IT deputy's own goes to the CEO by the four-eyes rule;
    /// one the IT deputy reviewed in the PMO's place goes to the CEO instead of him, whatever its budget), and more than ten
    /// billion rials needs the CEO too — unless the CEO proposed it himself or has approved it already in the deputy's place:
    /// nobody approves his own charter, nor twice. Then the PMO names the project's manager and the project joins «پروژه‌ها».
    /// </summary>
    private static SimpleModel CharterProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        var ceo = ctx.User(DemoDirectory.RootManager);
        var itDeputy = ctx.User(DemoDirectory.Units.Single(u => u.Key == "it").Manager);
        var managerHidden = States(("hidden", Charter.AssignFields));
        return Model(
        [
            Start("start", "ثبت منشور پروژه", CharterKey, States(("hidden", [.. Charter.ReviewFields, .. Charter.AssignFields]))),
            Approval("review", Charter.PmoReview, a.Role("pmo-manager"), CharterKey, "P3D",
                States(("required", Charter.ReviewFields), ("hidden", Charter.AssignFields)),
                Outcomes(new("approve", "تأیید"), new("revise", "بازگشت برای اصلاح", "negative", RequireComment: true))),
            Xor("reviewResult", "نظر دفتر مدیریت پروژه؟"),
            Xor("deputyReviewed", "بررسی با معاون فناوری بوده؟"),
            Task("fix", Charter.Fix, a.Initiator(), CharterKey, "P2D",
                States(("readonly", Charter.ReviewFields), ("hidden", Charter.AssignFields)), defaultFieldState: "editable"),
            Approval("deputy", Charter.DeputyApproval, a.UnitManager("it"), CharterKey, "P2D", managerHidden),
            Xor("deputyResult", "نظر معاون فناوری؟"),
            Xor("bigBudget", "بودجه بیش از ۱۰ میلیارد ریال؟"),
            Xor("ceoAlready", "پیشنهاد یا تأیید مدیرعامل؟"),
            Approval("ceo", Charter.CeoApproval, a.UnitManager(DemoDirectory.RootKey), CharterKey, "P2D", managerHidden),
            Xor("ceoResult", "نظر مدیرعامل؟"),
            Task("assign", Charter.AssignManager, a.Role("pmo-manager"), CharterKey, "P2D", States(("required", Charter.AssignFields))),
            // the project joins «پروژه‌ها» (proposed, linked to this case): the connector saves it as the system
            Service("createProject", "ثبت پروژه در فهرست پروژه‌ها", new JsonObject
            {
                ["type"] = "formRecord",
                ["formKey"] = ProjectsKey,
                ["mapping"] = new JsonObject
                {
                    ["name"] = "name", ["code"] = "code", ["projectManager"] = "projectManager", ["sponsor"] = "sponsor", ["unit"] = "unit",
                    ["startDate"] = "startDate", ["endDate"] = "endDate", ["budget"] = "budget", ["progress"] = "0", ["description"] = "goals",
                },
                ["resultVariable"] = "projectRecordId",
            }),
            Service("notifyStarted", "اطلاع به مدیر پروژه و درخواست‌کننده", new JsonObject
            {
                ["type"] = "notification",
                ["to"] = "[initiator, projectManager.id]",
                ["title"] = "پروژهٔ «{{name}}» با کد {{code}} آغاز شد",
                ["body"] = "مدیر پروژه: {{projectManager.name}}",
            }),
            End("started", Charter.Started),
            Notify("notifyRejected", "اطلاع رد منشور", "منشور پروژهٔ «{{name}}» تأیید نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            .. Chain("start", "review", "reviewResult"),
            Flow("reviewResult", "fix", "بازگشت برای اصلاح", OutcomeIs("review", "revise")),
            Default("reviewResult", "deputyReviewed", "تأیید"),
            Flow("fix", "review"),
            // the IT deputy who reviewed it in the PMO's place does not approve it again: the CEO does
            Flow("deputyReviewed", "ceo", "بله؛ تأیید با مدیرعامل", DoneBy("review", itDeputy)),
            Default("deputyReviewed", "deputy", "خیر"),
            Flow("deputy", "deputyResult"),
            Flow("deputyResult", "bigBudget", "تأیید", Approved("deputy")),
            Default("deputyResult", "notifyRejected", "رد"),
            Flow("bigBudget", "ceoAlready", "بیش از ۱۰ میلیارد ریال", $"budget > {Charter.CeoBudget}"),
            Default("bigBudget", "assign", "تا ۱۰ میلیارد ریال"),
            Flow("ceoAlready", "assign", "بله؛ تأیید دوباره لازم نیست", $"{InitiatorIs(ceo)} || {DoneBy("deputy", ceo)}"),
            Default("ceoAlready", "ceo", "خیر"),
            Flow("ceo", "ceoResult"),
            Flow("ceoResult", "assign", "تأیید", Approved("ceo")),
            Default("ceoResult", "notifyRejected", "رد"),
            .. Chain("assign", "createProject", "notifyStarted", "started"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    // ============================================================================================ sample data (§4.7)
    public async Task SeedCases(DemoContext ctx, CancellationToken ct)
    {
        await ContractorRecords(ctx, ct);
        await ProjectRecords(ctx, ct);
        await RiskCases(ctx, ct);
        await InvoiceCases(ctx, ct);
        await ChangeCases(ctx, ct);
        await CharterCases(ctx, ct);
    }

    private static async Task ContractorRecords(DemoContext ctx, CancellationToken ct)
    {
        // entered one after another when the PMO set its lists up, weeks ago
        await ctx.At(-42, "09:10", ct);
        foreach (var c in Contractors.Seeded)
        {
            await ctx.AddRecord("pmo.head", ContractorsKey, new JsonObject
            {
                ["name"] = c.Name, ["nationalId"] = c.NationalId, ["economicCode"] = c.EconomicCode, ["activity"] = c.Activity,
                ["contactPerson"] = c.ContactPerson, ["mobile"] = c.Mobile, ["email"] = c.Email, ["sheba"] = c.Sheba,
                ["contractNumber"] = c.ContractNumber, ["contractCeiling"] = c.ContractCeiling, ["contractEnd"] = ctx.Day(c.ContractEndsIn),
            }, ct: ct);
            await ctx.Later("PT15M", ct);
        }
    }

    /// <summary>The five projects, moved along their status workflow by the people allowed to: the PMO manager starts them,
    /// a project's own manager holds it, the PMO manager closes the one at 100%. Entered one a day when the list was set up,
    /// held and closed weeks later.</summary>
    private static async Task ProjectRecords(DemoContext ctx, CancellationToken ct)
    {
        var entered = -40;
        foreach (var p in Projects.Seeded)
        {
            var closing = p.Status == Projects.Closed;
            await ctx.At(entered++, "09:30", ct);
            var saved = await ctx.AddRecord("pmo.head", ProjectsKey, new JsonObject
            {
                ["name"] = p.Name, ["code"] = p.Code, ["projectManager"] = ctx.UserValue(p.Manager), ["sponsor"] = ctx.UserValue(p.Sponsor),
                ["unit"] = ctx.UnitValue(p.Unit), ["startDate"] = ctx.Day(p.StartIn), ["endDate"] = ctx.Day(p.EndIn), ["budget"] = p.Budget,
                ["progress"] = closing ? 90 : p.Progress, ["description"] = p.Description,
            }, ct: ct);
            if (p.Status == Projects.Proposed) continue;
            await ctx.Later("PT20M", ct);
            var version = await ctx.ChangeRecord("pmo.head", ProjectsKey, saved.RecordId, saved.Version, new JsonObject { [Projects.StatusField] = Projects.Active }, ct);
            if (p.Status == Projects.OnHold)
            {
                await ctx.At(-18, "14:30", ct);
                await ctx.ChangeRecord(p.Manager, ProjectsKey, saved.RecordId, version, new JsonObject
                {
                    [Projects.StatusField] = Projects.OnHold, ["holdReason"] = p.HoldReason,
                }, ct);
            }
            else if (closing)
            {
                await ctx.At(-11, "15:00", ct);
                version = await ctx.ChangeRecord(p.Manager, ProjectsKey, saved.RecordId, version, new JsonObject { ["progress"] = p.Progress }, ct);
                await ctx.At(-10, "10:15", ct);
                await ctx.ChangeRecord("pmo.head", ProjectsKey, saved.RecordId, version, new JsonObject { [Projects.StatusField] = Projects.Closed }, ct);
            }
        }
    }

    private static async Task RiskCases(DemoContext ctx, CancellationToken ct)
    {
        // 3 × 3 = 9 («بالا», below the committee): the project's manager assesses, the owner acts, the manager closes it
        await ctx.At(-12, "10:30", ct);
        var token = await ctx.StartCase("dev.ghasemi", RiskKey, new JsonObject
        {
            ["project"] = "PRJ-101", ["title"] = "ناپایداری سرویس صدور توکن در بار بالا", ["category"] = "technical",
            ["description"] = "در آزمون بار، سرویس صدور توکن OAuth بالاتر از ۸۰۰ درخواست در ثانیه با خطای پایان مهلت پاسخ می‌دهد.",
            ["causes"] = "پیکربندی پیش‌فرض استخر اتصال پایگاه داده و نبود حافظهٔ نهان برای توکن‌های معتبر",
            ["consequences"] = "قطع خدمت شرکای بانکداری باز در ساعات اوج و جریمهٔ سطح خدمت قراردادها",
        }, ct);
        await ctx.At(-11, "09:15", ct);
        await ctx.CompleteTask("pm.hosseini", token.Id, Risk.Assessment, null, new JsonObject
        {
            ["probability"] = 3, ["impact"] = 3, ["riskOwner"] = ctx.UserValue("dev.head"), ["strategy"] = "mitigate",
            ["responseActions"] = "افزودن حافظهٔ نهان توکن، تنظیم استخر اتصال و تکرار آزمون بار پیش از استقرار", ["deadline"] = ctx.StepDay(14),
        }, ct: ct);
        await ctx.At(-10, "13:50", ct);
        var loadTest = await ctx.UploadFile("dev.head", "گزارش-آزمون-بار-توکن.pdf", DemoFiles.Pdf("گزارش آزمون بار سرویس صدور توکن",
            "آزمون پس از افزودن حافظهٔ نهان و تنظیم استخر اتصال: ۱۵۰۰ درخواست در ثانیه به مدت یک ساعت.",
            "میانگین زمان پاسخ ۴۲ میلی‌ثانیه و نرخ خطا صفر بود."), DemoFiles.PdfType, ct);
        await ctx.CompleteTask("dev.head", token.Id, Risk.Actions, null, new JsonObject
        {
            ["actionsTaken"] = "حافظهٔ نهان توکن افزوده و استخر اتصال تنظیم شد؛ آزمون بار با ۱۵۰۰ درخواست در ثانیه بی‌خطا گذشت.", ["evidence"] = loadTest,
        }, ct: ct);
        await ctx.At(-8, "10:20", ct);
        await ctx.CompleteTask("pm.hosseini", token.Id, Risk.Close, "approve", new JsonObject
        {
            ["monitoringNotes"] = "نرخ خطای سرویس توکن در روزهای پس از استقرار زیر یک دهم درصد ماند.", ["closedOn"] = ctx.StepDay(),
        }, ct: ct);
        await ctx.ExpectEnded(token.Id, Risk.Closed, ct);

        // 4 × 5 = 20 («بحرانی»): the risk committee approves a budget for the response
        await ctx.At(-10, "08:50", ct);
        var power = await ctx.StartCase("infra.head", RiskKey, new JsonObject
        {
            ["project"] = "PRJ-103", ["title"] = "تأخیر پیمانکار در راه‌اندازی برق اضطراری مرکز دادهٔ تازه", ["category"] = "vendor",
            ["description"] = "نصب UPS و ژنراتور مرکز دادهٔ تازه سه هفته از برنامه عقب است و بی آن مهاجرت سامانه‌های اصلی ممکن نیست.",
            ["causes"] = "تأخیر در ترخیص تجهیزات وارداتی و کمبود نیروی متخصص پیمانکار",
            ["consequences"] = "توقف مهاجرت، تمدید اجارهٔ مرکز دادهٔ فعلی و خطر قطع خدمت هنگام خاموشی",
        }, ct);
        await ctx.At(-10, "11:30", ct);
        await ctx.CompleteTask("pm.hosseini", power.Id, Risk.Assessment, null, new JsonObject
        {
            ["probability"] = 4, ["impact"] = 5, ["riskOwner"] = ctx.UserValue("infra.head"), ["strategy"] = "mitigate",
            ["responseActions"] = "اجارهٔ ژنراتور سیار تا پایان نصب، اعمال جریمهٔ تأخیر قرارداد و مهاجرت مرحله‌ای سامانه‌های کم‌اهمیت",
            ["deadline"] = ctx.StepDay(21),
        }, ct: ct);
        await ctx.At(-8, "14:10", ct);
        await ctx.CompleteTask("it.deputy", power.Id, Risk.Committee, null, new JsonObject
        {
            ["committeeDecision"] = "approved", ["committeeBudget"] = 1_500_000_000,
            ["committeeNote"] = "اجارهٔ ژنراتور سیار با بودجهٔ یک و نیم میلیارد ریال تصویب شد؛ گزارش پیشرفت هر هفته به کمیته برسد.",
        }, ct: ct);
        await ctx.At(-6, "09:30", ct);
        var generator = await ctx.UploadFile("infra.head", "صورت‌جلسهٔ-نصب-ژنراتور.pdf", DemoFiles.Pdf("صورت‌جلسهٔ تحویل و آزمون ژنراتور سیار",
            "ژنراتور سیار ۵۰۰ کیلوولت‌آمپری در محل مرکز دادهٔ تازه نصب و با بار کامل دو ساعت آزموده شد.",
            "پیمانکار تحویل UPS را تا دو هفتهٔ دیگر تعهد کرد."), DemoFiles.PdfType, ct);
        await ctx.CompleteTask("infra.head", power.Id, Risk.Actions, null, new JsonObject
        {
            ["actionsTaken"] = "ژنراتور سیار نصب و آزمون شد و جریمهٔ تأخیر به پیمانکار ابلاغ شد؛ دو سامانهٔ کم‌اهمیت منتقل شدند.", ["evidence"] = generator,
        }, ct: ct);
        await ctx.At(-5, "11:00", ct);
        await ctx.CompleteTask("pm.hosseini", power.Id, Risk.Close, "approve", new JsonObject
        {
            ["monitoringNotes"] = "برق اضطراری پایدار است؛ تحویل UPS در جلسهٔ هفتگی پروژه پیگیری می‌شود.", ["closedOn"] = ctx.StepDay(),
        }, ct: ct);
        await ctx.ExpectEnded(power.Id, Risk.Closed, ct);

        // 2 × 3 = 6 («متوسط») and 1 × 3 = 3 («کم»), below the committee: «ریسک‌ها بر اساس دسته و سطح» draws every level in its
        // colour — most of a portfolio's risks are not critical
        await ctx.At(-9, "09:40", ct);
        var certificate = await ctx.StartCase("infra.head", RiskKey, new JsonObject
        {
            ["project"] = "PRJ-101", ["title"] = "تمدید نشدن به‌موقع گواهی امنیتی درگاه شرکای بانکداری باز", ["category"] = "security",
            ["description"] = "گواهی TLS درگاه شرکا سالانه تمدید می‌شود و یادآوری آن به صندوق نامهٔ یک نفر می‌رود.",
            ["causes"] = "تمدید دستی گواهی‌ها و نبود پایش تاریخ انقضا",
            ["consequences"] = "قطع اتصال شرکا تا نصب گواهی تازه",
        }, ct);
        await ctx.At(-9, "14:20", ct);
        await ctx.CompleteTask("pm.hosseini", certificate.Id, Risk.Assessment, null, new JsonObject
        {
            ["probability"] = 2, ["impact"] = 3, ["riskOwner"] = ctx.UserValue("infra.head"), ["strategy"] = "mitigate",
            ["responseActions"] = "پایش خودکار تاریخ انقضای گواهی‌ها و هشدار یک ماه پیش از آن به گروه زیرساخت", ["deadline"] = ctx.StepDay(10),
        }, ct: ct);
        await ctx.At(-7, "10:15", ct);
        await ctx.CompleteTask("infra.head", certificate.Id, Risk.Actions, null, new JsonObject
        {
            ["actionsTaken"] = "پایش انقضای همهٔ گواهی‌های درگاه‌ها به سامانهٔ پایش افزوده شد و هشدار به گروه زیرساخت می‌رود.",
        }, ct: ct);
        await ctx.At(-6, "13:30", ct);
        await ctx.CompleteTask("pm.hosseini", certificate.Id, Risk.Close, "approve", new JsonObject
        {
            ["monitoringNotes"] = "هشدار آزمایشی انقضا به گروه زیرساخت رسید.", ["closedOn"] = ctx.StepDay(),
        }, ct: ct);
        await ctx.ExpectEnded(certificate.Id, Risk.Closed, ct);

        await ctx.At(-7, "11:05", ct);
        var manuals = await ctx.StartCase("dev.ghasemi", RiskKey, new JsonObject
        {
            ["project"] = "PRJ-102", ["title"] = "دیر رسیدن راهنمای کاربری صدور کارت به شعب", ["category"] = "schedule",
            ["description"] = "راهنمای کاربری نسخهٔ تازهٔ صدور کارت ممکن است چند روز پس از استقرار به شعب برسد.",
            ["causes"] = "نوشتن راهنما پس از پایان آزمون پذیرش",
            ["consequences"] = "پرسش‌های بیشتر شعب از پشتیبانی در روزهای نخست",
        }, ct);
        await ctx.At(-6, "10:40", ct);
        await ctx.CompleteTask("pm.mohammadi", manuals.Id, Risk.Assessment, null, new JsonObject
        {
            ["probability"] = 1, ["impact"] = 3, ["riskOwner"] = ctx.UserValue("dev.ghasemi"), ["strategy"] = "accept",
            ["responseActions"] = "نوشتن راهنما هم‌زمان با آزمون پذیرش و فرستادن پیش‌نویس به دو شعبهٔ نمونه", ["deadline"] = ctx.StepDay(7),
        }, ct: ct);
        await ctx.At(-4, "09:20", ct);
        await ctx.CompleteTask("dev.ghasemi", manuals.Id, Risk.Actions, null, new JsonObject
        {
            ["actionsTaken"] = "پیش‌نویس راهنما به دو شعبهٔ نمونه رفت و نسخهٔ نهایی پیش از استقرار آماده شد.",
        }, ct: ct);
        await ctx.At(-3, "14:00", ct);
        await ctx.CompleteTask("pm.mohammadi", manuals.Id, Risk.Close, "approve", new JsonObject
        {
            ["monitoringNotes"] = "راهنما هم‌زمان با استقرار به همهٔ شعب رسید.", ["closedOn"] = ctx.StepDay(),
        }, ct: ct);
        await ctx.ExpectEnded(manuals.Id, Risk.Closed, ct);

        // waiting: 4 × 4 = 16, reported on the last working day in the morning and assessed after noon, in the risk
        // committee's queue
        await ctx.OnLastWorkingDay("08:40", ct);
        var legacy = await ctx.StartCase("dev.head", RiskKey, new JsonObject
        {
            ["project"] = "PRJ-102", ["title"] = "وابستگی به تنها کارشناس سامانهٔ کارت قدیمی", ["category"] = "resource",
            ["description"] = "دانش تبدیل داده‌های سامانهٔ کارت قدیمی فقط نزد یک کارشناس است که سه ماه دیگر بازنشسته می‌شود.",
            ["causes"] = "نبود مستندات فنی سامانهٔ قدیمی و جانشین‌پروری نشدن در سال‌های گذشته",
            ["consequences"] = "توقف مهاجرت داده‌ها، خطای تبدیل در حساب کارت‌ها و تأخیر در بهره‌برداری",
        }, ct);
        await ctx.OnLastWorkingDay("13:10", ct);
        await ctx.CompleteTask("pm.mohammadi", legacy.Id, Risk.Assessment, null, new JsonObject
        {
            ["probability"] = 4, ["impact"] = 4, ["riskOwner"] = ctx.UserValue("dev.head"), ["strategy"] = "mitigate",
            ["responseActions"] = "مستندسازی فرایندهای تبدیل، آموزش دو کارشناس جانشین و قرارداد مشاورهٔ پس از بازنشستگی", ["deadline"] = ctx.StepDay(30),
        }, ct: ct);
        await ctx.ExpectQueued(legacy.Id, Risk.Committee, ["it.deputy", "pmo.head", "fin.deputy", "legal.head"], ct);
        ctx.Note($"PMO: risk {legacy.Number} (score 16) waits at «{Risk.Committee}» in the risk committee's queue.");
    }

    private static async Task InvoiceCases(DemoContext ctx, CancellationToken ct)
    {
        // the PMO asks for a correction once, then it is paid (1.21 billion rials with VAT: no deputy); a week from the PMO
        // to the treasury
        await ctx.At(-14, "10:00", ct);
        var api = await ctx.StartCase("pm.hosseini", InvoiceKey, await InvoiceData(ctx, "pm.hosseini", "PRJ-101", "آرمان", "ARM-1404-112", -3,
            "فاز دوم درگاه API", "توسعهٔ سرویس‌های حساب و تراکنش درگاه بانکداری باز و مستندات API برای شرکا", 1_200_000_000, 35, ct), ct);
        await ctx.At(-13, "11:20", ct);
        await ctx.CompleteTask("pmo.head", api.Id, Invoice.PmoControl, "revise",
            comment: "پیشرفت تأییدشدهٔ این فاز در گزارش ماهانه ۳۰ درصد است؛ مبلغ را بر همین پایه اصلاح کنید.", ct: ct);
        await ctx.At(-12, "09:10", ct);
        await ctx.CompleteTask("pm.hosseini", api.Id, Invoice.Fix, null, new JsonObject { ["amount"] = 1_100_000_000, ["acceptedProgress"] = 30 }, ct: ct);
        await ctx.At(-11, "14:30", ct);
        await ctx.CompleteTask("pmo.head", api.Id, Invoice.PmoControl, "approve", ct: ct);
        await ctx.At(-10, "10:40", ct);
        await ctx.CompleteTask("fin.acc", api.Id, Invoice.Accounting, null, new JsonObject { ["accountCode"] = "520301", ["voucherNumber"] = "1404-2231" }, ct: ct);
        await ctx.At(-9, "13:15", ct);
        await ctx.CompleteTask("fin.treasury", api.Id, Invoice.Payment, null, new JsonObject
        {
            ["paymentDate"] = ctx.StepDay(), ["trackingNumber"] = "PAYA-1404-778120",
        }, ct: ct);
        await ctx.ExpectEnded(api.Id, Invoice.Paid, ct);

        // 2.64 billion rials with VAT: the IT deputy approves as well
        await ctx.At(-11, "09:30", ct);
        var cards = await ctx.StartCase("pm.mohammadi", InvoiceKey, await InvoiceData(ctx, "pm.mohammadi", "PRJ-102", "افق", "OFQ-2291", -4,
            "مرحلهٔ سوم: مهاجرت کارت‌ها", "مهاجرت داده‌های دو میلیون کارت به سامانهٔ تازه و آزمون یکپارچگی با شاپرک", 2_400_000_000, 70, ct), ct);
        await ctx.At(-10, "13:00", ct);
        await ctx.CompleteTask("pmo.head", cards.Id, Invoice.PmoControl, "approve", ct: ct);
        await ctx.At(-9, "10:20", ct);
        await ctx.CompleteTask("it.deputy", cards.Id, Invoice.DeputyApproval, "approve", comment: "با گزارش پیشرفت مرحلهٔ سوم مطابقت دارد.", ct: ct);
        await ctx.At(-8, "11:45", ct);
        await ctx.CompleteTask("fin.acc", cards.Id, Invoice.Accounting, null, new JsonObject { ["accountCode"] = "520302", ["voucherNumber"] = "1404-2307" }, ct: ct);
        await ctx.At(-7, "10:30", ct);
        await ctx.CompleteTask("fin.treasury", cards.Id, Invoice.Payment, null, new JsonObject
        {
            ["paymentDate"] = ctx.StepDay(), ["trackingNumber"] = "SATNA-1404-310245",
        }, ct: ct);
        await ctx.ExpectEnded(cards.Id, Invoice.Paid, ct);

        // the reject path: the deputy turns down an advance for a project on hold
        await ctx.At(-7, "09:00", ct);
        var racks = await ctx.StartCase("pm.hosseini", InvoiceKey, await InvoiceData(ctx, "pm.hosseini", "PRJ-103", "پارس", "PNT-0457", -1,
            "پیش‌پرداخت تجهیزات", "خرید و نصب رک‌ها و کابل‌کشی ساخت‌یافتهٔ مرکز دادهٔ تازه", 3_000_000_000, 20, ct), ct);
        await ctx.At(-6, "10:40", ct);
        await ctx.CompleteTask("pmo.head", racks.Id, Invoice.PmoControl, "approve", ct: ct);
        await ctx.At(-5, "15:00", ct);
        await ctx.CompleteTask("it.deputy", racks.Id, Invoice.DeputyApproval, "reject",
            comment: "پروژه متوقف است؛ تا امضای قرارداد اجارهٔ فضای مرکز داده، پیش‌پرداخت تجهیزات انجام نمی‌شود.", ct: ct);
        await ctx.ExpectEnded(racks.Id, Rejected, ct);

        // waiting: a penetration test's invoice, sent on the last working day in the morning, checked by the PMO before noon
        // and its voucher registered in the afternoon, at the treasury
        await ctx.OnLastWorkingDay("08:15", ct);
        var pentest = await ctx.StartCase("pm.mohammadi", InvoiceKey, await InvoiceData(ctx, "pm.mohammadi", "PRJ-102", "سپهر", "SPH-1404-031", -2,
            "آزمون نفوذ سامانهٔ کارت", "آزمون نفوذ جعبه‌خاکستری سامانهٔ تازهٔ کارت و آزمون دوباره پس از رفع آسیب‌پذیری‌ها", 850_000_000, 100, ct), ct);
        await ctx.OnLastWorkingDay("11:05", ct);
        await ctx.CompleteTask("pmo.head", pentest.Id, Invoice.PmoControl, "approve", ct: ct);
        await ctx.OnLastWorkingDay("14:20", ct);
        await ctx.CompleteTask("fin.acc", pentest.Id, Invoice.Accounting, null, new JsonObject { ["accountCode"] = "520302", ["voucherNumber"] = "1404-2364" }, ct: ct);
        await ctx.ExpectWaiting(pentest.Id, Invoice.Payment, "fin.treasury", ct);
        ctx.Note($"PMO: invoice {pentest.Number} waits at «{Invoice.Payment}» in fin.treasury's kartable.");
    }

    /// <summary>An invoice's start data, with the contractor's invoice as a PDF uploaded by the project manager; the invoice
    /// is dated <paramref name="dated"/> days from the day it is sent (<see cref="DemoContext.StepDay"/>).</summary>
    private static async Task<JsonObject> InvoiceData(DemoContext ctx, string manager, string project, string contractor, string number, int dated,
        string period, string services, long amount, int progress, CancellationToken ct)
    {
        var c = Contractors.ByName(contractor);
        var file = await ctx.UploadFile(manager, $"صورتحساب-{number}.pdf", DemoFiles.Pdf($"صورتحساب فروش خدمات {number}",
            $"فروشنده: {c.Name} — شناسهٔ ملی {PersianText.ToPersianDigits(c.NationalId)}", $"دوره: {period}", $"شرح خدمات: {services}",
            $"مبلغ پیش از مالیات: {PersianText.FormatNumber(amount)} ریال؛ مالیات بر ارزش افزوده ۱۰ درصد: {PersianText.FormatNumber(Math.Round(amount * 0.1m))} ریال."), DemoFiles.PdfType, ct);
        return new JsonObject
        {
            ["project"] = project, ["contractor"] = c.NationalId, ["invoiceNumber"] = number, ["invoiceDate"] = ctx.StepDay(dated), ["period"] = period,
            ["services"] = services, ["amount"] = amount, ["acceptedProgress"] = progress, ["invoiceFile"] = file,
        };
    }

    private static async Task ChangeCases(DemoContext ctx, CancellationToken ct)
    {
        // a scope change: approved by the committee, the project manager updates the plan
        await ctx.At(-9, "09:40", ct);
        var balance = await ctx.StartCase("dev.ghasemi", ChangeKey, new JsonObject
        {
            ["project"] = "PRJ-101", ["title"] = "افزودن سرویس استعلام لحظه‌ای مانده به درگاه API", ["changeType"] = "scope",
            ["description"] = "شرکای بانکداری باز سرویس استعلام لحظه‌ای مانده را خواسته‌اند که در دامنهٔ فاز دوم نیست.",
            ["justification"] = "سه شرکت فناوری مالی امضای قرارداد همکاری را به این سرویس مشروط کرده‌اند.", ["urgency"] = "urgent",
        }, ct);
        await ctx.At(-8, "11:00", ct);
        await ctx.CompleteTask("pm.hosseini", balance.Id, Change.Analysis, null, new JsonObject
        {
            ["timeImpactDays"] = 20, ["costImpact"] = 900_000_000, ["scopeImpact"] = "یک سرویس تازه با آزمون امنیتی آن به فاز دوم افزوده می‌شود.",
            ["changeRisks"] = "فشار بر تیم توسعه هم‌زمان با آزمون بار", ["recommendation"] = "approve",
        }, ct: ct);
        await ctx.At(-6, "14:30", ct);
        await ctx.CompleteTask("pmo.head", balance.Id, Change.Ccb, "approve", new JsonObject
        {
            ["ccbResolution"] = "با افزایش بیست‌روزهٔ زمان و ۹۰۰ میلیون ریال بودجه تصویب شد.",
        }, ct: ct);
        await ctx.At(-5, "10:15", ct);
        await ctx.CompleteTask("pm.hosseini", balance.Id, Change.Apply, null, new JsonObject { ["baselineUpdated"] = true, ["newEndDate"] = ctx.Day(260) }, ct: ct);
        await ctx.ExpectEnded(balance.Id, Change.Applied, ct);

        // a time change: the go-live moves past the new year's holidays
        await ctx.At(-8, "10:20", ct);
        var golive = await ctx.StartCase("infra.head", ChangeKey, new JsonObject
        {
            ["project"] = "PRJ-102", ["title"] = "جابه‌جایی استقرار سامانهٔ کارت به پس از تعطیلات نوروز", ["changeType"] = "time",
            ["description"] = "استقرار نهایی سامانهٔ کارت با پنجرهٔ توقف تغییرات پایان سال هم‌زمان شده است.",
            ["justification"] = "در پنجرهٔ توقف پایان سال هیچ تغییری در زیرساخت پرداخت مجاز نیست.", ["urgency"] = "normal",
        }, ct);
        await ctx.At(-7, "13:30", ct);
        await ctx.CompleteTask("pm.mohammadi", golive.Id, Change.Analysis, null, new JsonObject
        {
            ["timeImpactDays"] = 25, ["costImpact"] = 0, ["scopeImpact"] = "دامنه و کیفیت تغییری نمی‌کند.",
            ["changeRisks"] = "هم‌زمانی با پایان قرارداد پشتیبانی سامانهٔ قدیمی", ["recommendation"] = "approve",
        }, ct: ct);
        await ctx.At(-5, "09:50", ct);
        await ctx.CompleteTask("it.deputy", golive.Id, Change.Ccb, "approve", new JsonObject
        {
            ["ccbResolution"] = "تصویب شد؛ قرارداد پشتیبانی سامانهٔ قدیمی یک ماه تمدید شود.",
        }, ct: ct);
        await ctx.At(-4, "11:10", ct);
        await ctx.CompleteTask("pm.mohammadi", golive.Id, Change.Apply, null, new JsonObject { ["baselineUpdated"] = true, ["newEndDate"] = ctx.Day(85) }, ct: ct);
        await ctx.ExpectEnded(golive.Id, Change.Applied, ct);

        // deferred until the regulator's rules are out
        await ctx.At(-6, "11:30", ct);
        var cloud = await ctx.StartCase("dev.ghasemi", ChangeKey, new JsonObject
        {
            ["project"] = "PRJ-104", ["title"] = "تطبیق چهره با سرویس ابری به جای استقرار داخلی", ["changeType"] = "technical",
            ["description"] = "به جای خرید و استقرار موتور تطبیق چهره، از سرویس ابری یک ارائه‌دهندهٔ داخلی استفاده شود.",
            ["justification"] = "هزینهٔ راه‌اندازی کمتر و بهره‌برداری زودتر", ["urgency"] = "normal",
        }, ct);
        await ctx.At(-5, "14:00", ct);
        await ctx.CompleteTask("pm.mohammadi", cloud.Id, Change.Analysis, null, new JsonObject
        {
            ["timeImpactDays"] = -40, ["costImpact"] = -1_200_000_000, ["scopeImpact"] = "نگهداری داده‌های چهره به بیرون از بانک می‌رود.",
            ["changeRisks"] = "انطباق با ضوابط نگهداری داده‌های زیستی مشتریان", ["recommendation"] = "defer",
        }, ct: ct);
        await ctx.At(-3, "10:45", ct);
        await ctx.CompleteTask("dev.head", cloud.Id, Change.Ccb, "defer",
            comment: "تا اعلام ضوابط بانک مرکزی دربارهٔ سرویس‌های ابری، تصمیم به تعویق می‌افتد.", ct: ct);
        await ctx.ExpectEnded(cloud.Id, Change.Deferred, ct);
    }

    private static async Task CharterCases(DemoContext ctx, CancellationToken ct)
    {
        // 6.5 billion rials: the PMO and the IT deputy approve, the PMO names the manager, the project joins the list
        await ctx.At(-17, "09:10", ct);
        var complaints = await ctx.StartCase("dev.head", CharterKey, new JsonObject
        {
            ["name"] = "سامانهٔ یکپارچهٔ رسیدگی به شکایات مشتریان", ["code"] = "PRJ-106", ["sponsor"] = ctx.UserValue("it.deputy"),
            ["goals"] = "ثبت شکایت از همهٔ کانال‌ها در یک جا، پیگیری با مهلت پاسخ و گزارش ماهانه به هیئت‌مدیره",
            ["scope"] = "ثبت از شعبه، تلفن‌بانک، همراه‌بانک و وب؛ ارجاع به واحدها؛ پیامک وضعیت به مشتری",
            ["outOfScope"] = "رسیدگی حقوقی به دعاوی و پرداخت خسارت",
            ["deliverables"] = "سامانهٔ ثبت و پیگیری، داشبورد مدیریتی، آموزش کارکنان شعب",
            ["budget"] = 6_500_000_000, ["startDate"] = ctx.Day(30), ["endDate"] = ctx.Day(270),
            ["stakeholders"] = "معاونت بانکداری خرد، شعب، مرکز تماس و ادارهٔ حقوقی",
            ["initialRisks"] = "مقاومت شعب در برابر ثبت الکترونیکی و یکپارچگی با مرکز تماس",
        }, ct);
        await ctx.At(-16, "10:30", ct);
        await ctx.CompleteTask("pmo.head", complaints.Id, Charter.PmoReview, "approve", new JsonObject
        {
            ["priority"] = "medium", ["pmoAssessment"] = "با راهبرد تجربهٔ مشتری هم‌راستاست و برآورد هزینه واقع‌بینانه است.",
        }, ct: ct);
        await ctx.At(-15, "12:00", ct);
        await ctx.CompleteTask("it.deputy", complaints.Id, Charter.DeputyApproval, "approve", ct: ct);
        await ctx.At(-14, "09:20", ct);
        await ctx.CompleteTask("pmo.head", complaints.Id, Charter.AssignManager, null, new JsonObject { ["projectManager"] = ctx.UserValue("pm.mohammadi") }, ct: ct);
        await ctx.ExpectEnded(complaints.Id, Charter.Started, ct);

        // 16 billion rials: returned once for a clearer estimate, then the CEO approves as well
        await ctx.At(-13, "10:10", ct);
        var soc = await ctx.StartCase("infra.head", CharterKey, new JsonObject
        {
            ["name"] = "مرکز عملیات امنیت (SOC)", ["code"] = "PRJ-107", ["sponsor"] = ctx.UserValue("it.deputy"),
            ["goals"] = "پایش شبانه‌روزی رویدادهای امنیتی و پاسخ به حادثه در کمتر از یک ساعت",
            ["scope"] = "سامانهٔ مدیریت رویداد امنیتی، تیم سه‌نوبته، فرایندهای پاسخ به حادثه",
            ["outOfScope"] = "امنیت فیزیکی شعب",
            ["deliverables"] = "SIEM راه‌اندازی‌شده، دستورالعمل‌های پاسخ به حادثه، گزارش‌های ماهانهٔ تهدیدها",
            ["budget"] = 15_000_000_000, ["startDate"] = ctx.Day(45), ["endDate"] = ctx.Day(410),
            ["stakeholders"] = "معاونت فناوری اطلاعات، ادارهٔ حقوقی، مدیریت ریسک",
            ["initialRisks"] = "کمبود نیروی متخصص امنیت و هزینهٔ مجوزهای سالانه",
        }, ct);
        await ctx.At(-12, "13:20", ct);
        await ctx.CompleteTask("pmo.head", soc.Id, Charter.PmoReview, "revise", new JsonObject
        {
            ["priority"] = "high", ["pmoAssessment"] = "ضروری است؛ هزینهٔ نیروی سه‌نوبته و مجوزهای سالانه جدا برآورد شود.",
        }, comment: "هزینهٔ نیروی انسانی سه‌نوبته و هزینهٔ سالانهٔ مجوزها را جدا برآورد و در بودجه بیاورید.", ct: ct);
        await ctx.At(-10, "09:30", ct);
        await ctx.CompleteTask("infra.head", soc.Id, Charter.Fix, null, new JsonObject
        {
            ["budget"] = 16_000_000_000,
            ["deliverables"] = "SIEM راه‌اندازی‌شده، تیم سه‌نوبته (۹ نفر)، دستورالعمل‌های پاسخ به حادثه، مجوزهای سه‌ساله، گزارش‌های ماهانهٔ تهدیدها",
        }, ct: ct);
        await ctx.At(-9, "11:40", ct);
        await ctx.CompleteTask("pmo.head", soc.Id, Charter.PmoReview, "approve", new JsonObject
        {
            ["priority"] = "high", ["pmoAssessment"] = "برآورد اصلاح شد؛ با الزامات امنیتی بانک مرکزی هم‌راستاست.",
        }, ct: ct);
        await ctx.At(-8, "10:00", ct);
        await ctx.CompleteTask("it.deputy", soc.Id, Charter.DeputyApproval, "approve", ct: ct);
        await ctx.At(-7, "12:15", ct);
        await ctx.CompleteTask("ceo", soc.Id, Charter.CeoApproval, "approve", comment: "با اولویت بالا آغاز شود.", ct: ct);
        await ctx.At(-6, "10:30", ct);
        await ctx.CompleteTask("pmo.head", soc.Id, Charter.AssignManager, null, new JsonObject { ["projectManager"] = ctx.UserValue("pm.hosseini") }, ct: ct);
        await ctx.ExpectEnded(soc.Id, Charter.Started, ct);
    }
}
