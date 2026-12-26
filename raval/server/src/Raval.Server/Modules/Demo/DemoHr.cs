using System.Text.Json.Nodes;
using Raval.Core.Persian;
using static Raval.Modules.Demo.DemoBpmn;

namespace Raval.Modules.Demo;

/// <summary>
/// The workspace «منابع انسانی» (docs/spec/DEMO.md §4.4, sample cases §4.7) and the worked example of an
/// <see cref="IDemoWorkspace"/>: <see cref="Seed"/> creates the workspace and its permissions, publishes the case forms and
/// a list, builds the three processes with <see cref="DemoBpmn"/> and <see cref="DemoContext.Assign"/>, and names the
/// people the quick sign-in groups under it; <see cref="SeedCases"/> drives the sample cases through the engine as the
/// people themselves and checks where each ends or waits. Step and end names are constants here: the scenario tests
/// (tests/Raval.Tests/Demo/DemoHrTests.cs) find the tasks by them.
/// </summary>
public sealed class DemoHr : IDemoWorkspace
{
    public const string WorkspaceKey = "hr";
    public const string WorkspaceName = "منابع انسانی";
    /// <summary>The quick sign-in's group for the people of this workspace (attributes.demoHint).</summary>
    public const string HintName = "منابع انسانی";

    public const string LeaveKey = "leave-request";
    public const string RecruitmentKey = "recruitment";
    public const string ClearanceKey = "clearance";
    /// <summary>The list «دوره‌های آموزشی» (hr-team keeps it, everyone reads it).</summary>
    public const string TrainingKey = "training-courses";

    /// <summary>The end every rejected HR case reaches.</summary>
    public const string Rejected = "رد شد";

    /// <summary>«درخواست مرخصی»: steps and ends.</summary>
    public static class Leave
    {
        public const string Name = "درخواست مرخصی";
        /// <summary>The direct manager's approval (everyone but the CEO, who has no manager above him).</summary>
        public const string ManagerApproval = "تأیید مدیر مستقیم";
        /// <summary>The second level for more than three days: the manager of the direct manager — unless the direct manager is
        /// the CEO (a deputy's leave, or the leave of a unit directly under the CEO), whose approval is the last level.</summary>
        public const string DeputyApproval = "تأیید معاون";
        /// <summary>The CEO's own leave: the HR deputy arranges his substitute and the notice to the board (nobody above him
        /// approves it), then امور کارکنان registers it.</summary>
        public const string CeoLeave = "هماهنگی معاون سرمایهٔ انسانی";
        public const string Registration = "ثبت در امور کارکنان";
        public const string Done = "تأیید و ثبت شد";
        /// <summary>The fields only امور کارکنان fills (hidden before its step).</summary>
        public static readonly string[] HrFields = ["attendanceRegistered", "remainingBalance", "hrNote"];
    }

    /// <summary>«درخواست جذب و استخدام نیرو»: steps and ends.</summary>
    public static class Recruitment
    {
        public const string Name = "درخواست جذب و استخدام نیرو";
        public const string HrReview = "بررسی کارشناسی منابع انسانی";
        public const string DeputyApproval = "تأیید معاون سرمایهٔ انسانی";
        public const string CeoApproval = "تأیید مدیرعامل";
        public const string Screening = "غربالگری و معرفی نامزدها";
        public const string Interview = "مصاحبهٔ تخصصی";
        public const string Contract = "صدور حکم و قرارداد";
        public const string Hired = "استخدام انجام شد";
        public const string NotHired = "بدون استخدام";
        /// <summary>Above these the CEO approves too: more than <see cref="CeoHeadcount"/> people or a monthly salary above
        /// <see cref="CeoSalary"/> rials — unless he asked for them himself or approved already in the HR deputy's place.</summary>
        public const int CeoHeadcount = 2;
        public const long CeoSalary = 800_000_000;
        public static readonly string[] ReviewFields = ["budgetLine", "hrOpinion"];
        public static readonly string[] ScreeningFields = ["candidates", "resumes"];
        public static readonly string[] InterviewFields = ["selectedCandidate", "interviewScore", "recommendation"];
        public static readonly string[] ContractFields = ["startDate", "contractNumber"];
    }

    /// <summary>«تسویه‌حساب کارکنان»: steps and ends.</summary>
    public static class Clearance
    {
        public const string Name = "تسویه‌حساب کارکنان";
        public const string Handover = "تحویل کار و اموال";
        public const string Equipment = "تسویهٔ تجهیزات و دسترسی‌ها";
        public const string Finance = "تسویهٔ مالی";
        public const string Documents = "تسویهٔ اسناد";
        public const string FinalApproval = "تأیید نهایی و صدور برگ تسویه";
        public const string Done = "برگ تسویه صادر شد";
        public static readonly string[] HandoverFields = ["workHandedOver", "handoverTo"];
        public static readonly string[] EquipmentFields = ["laptopReturned", "accountsDisabled"];
        public static readonly string[] FinanceFields = ["loanBalance", "advanceBalance", "totalDebt", "financeSettled"];
        public static readonly string[] DocumentFields = ["documentsReturned"];
        public static readonly string[] FinalFields = ["certificateNumber"];
    }

    /// <summary>The people HR's presentation shows (the quick sign-in lists them under «منابع انسانی»).</summary>
    public static readonly string[] People =
    [
        "ceo", "hr.deputy", "hr.head", "hr.expert", "hr.training", "it.deputy", "pmo.head", "pm.hosseini", "pm.mohammadi",
        "dev.head", "dev.ghasemi", "infra.head", "fin.acc", "sec.head", "sec.archive",
    ];

    public int Order => 10;
    public string Key => WorkspaceKey;

    // ============================================================================================ Seed
    public async Task Seed(DemoContext ctx, CancellationToken ct)
    {
        var ws = await ctx.CreateWorkspace(WorkspaceKey, WorkspaceName, "مرخصی، جذب نیرو، تسویه‌حساب و آموزش کارکنان", "team", "green", ct: ct);
        // everyone starts a leave request and sees their own; the HR team manages the workspace
        await ctx.Grant(ws.SecurableId, DemoPrincipal.Everyone, "submit", "همهٔ کارکنان درخواست مرخصی ثبت می‌کنند", ct: ct);
        await ctx.Grant(ws.SecurableId, DemoPrincipal.Group("hr-team"), "full_control", "تیم سرمایهٔ انسانی فضای کاری را اداره می‌کند", ct: ct);

        var leave = await ctx.CreateForm(WorkspaceKey, LeaveKey, Leave.Name, LeaveForm(), description: "فرم درخواست مرخصی استحقاقی، استعلاجی، بدون حقوق و ساعتی", icon: "calendar", ct: ct);
        // a unit's manager reads the leave of its people and of the units under it (the unit the request was made in), as
        // the HR dashboard counts it for them; the HR team reads all of it, everyone else their own
        await ctx.Grant(leave.SecurableId, DemoPrincipal.Group("managers"), "read", "مدیر هر واحد مرخصی‌های کارکنان واحد خود و زیرمجموعه‌اش را می‌بیند",
            rowFilter: new JsonObject { ["field"] = "$orgUnit", ["op"] = "inMyUnitTree" }, ct: ct);
        await ctx.CreateForm(WorkspaceKey, RecruitmentKey, Recruitment.Name, RecruitmentForm(), description: "درخواست نیرو، بررسی، گزینش و قرارداد", icon: "user-add", ct: ct);
        await ctx.CreateForm(WorkspaceKey, ClearanceKey, Clearance.Name, ClearanceForm(), description: "تسویهٔ کار، تجهیزات، مالی و اسناد کارمندی که می‌رود", icon: "logout", ct: ct);
        var training = await ctx.CreateForm(WorkspaceKey, TrainingKey, "دوره‌های آموزشی", TrainingList(), kind: "list", description: "تقویم دوره‌های آموزشی کارکنان", icon: "read", ct: ct);
        await ctx.Grant(training.SecurableId, DemoPrincipal.Everyone, "read", "همه تقویم آموزشی را می‌بینند", ct: ct);

        await ctx.CreateProcess(WorkspaceKey, LeaveKey, Leave.Name, LeaveProcess(ctx), new DemoProcessOptions(
            "مرخصی با تأیید مدیر، تأیید معاون برای بیش از سه روز و ثبت در امور کارکنان؛ مرخصی مدیرعامل با هماهنگی معاون سرمایهٔ انسانی", WorkspaceName, "calendar",
            Settings: Settings("LV", "{{leaveType == 'hourly' ? 'مرخصی ساعتی' : 'مرخصی ' + faDigits(days) + ' روزه'}}")), ct);
        var recruitment = await ctx.CreateProcess(WorkspaceKey, RecruitmentKey, Recruitment.Name, RecruitmentProcess(ctx), new DemoProcessOptions(
            "درخواست نیروی تازه از سوی مدیران تا صدور حکم", WorkspaceName, "user-add", Settings: Settings("RC", "جذب {{jobTitle}}")), ct);
        var clearance = await ctx.CreateProcess(WorkspaceKey, ClearanceKey, Clearance.Name, ClearanceProcess(ctx), new DemoProcessOptions(
            "تسویهٔ هم‌زمان کار، تجهیزات، مالی و اسناد و صدور برگ تسویه", WorkspaceName, "logout", Settings: Settings("CL", "تسویه‌حساب {{employee.name}}")), ct);

        // only managers ask for people, only HR clears someone: these two processes keep their own permissions
        await ctx.BreakInheritance(recruitment.SecurableId, ct: ct);
        await ctx.Grant(recruitment.SecurableId, DemoPrincipal.Group("hr-team"), "full_control", ct: ct);
        await ctx.Grant(recruitment.SecurableId, DemoPrincipal.Group("managers"), "submit", "مدیران درخواست جذب نیرو می‌دهند", ct: ct);
        await ctx.BreakInheritance(clearance.SecurableId, ct: ct);
        await ctx.Grant(clearance.SecurableId, DemoPrincipal.Group("hr-team"), "full_control", ct: ct);
        await ctx.Grant(clearance.SecurableId, DemoPrincipal.Role("hr-expert"), "submit", "کارشناس منابع انسانی تسویه‌حساب را آغاز می‌کند", ct: ct);

        foreach (var person in People) ctx.Hint(person, HintName);
    }

    private static JsonObject Settings(string prefix, string titleTemplate) => new()
    {
        ["titleTemplate"] = titleTemplate,
        ["numbering"] = new JsonObject { ["prefix"] = prefix, ["digits"] = 4 },
    };

    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    // -------------------------------------------------------------------------------------------- forms
    private static JsonObject LeaveForm() => Json("""
        {
          "components": [
            {"type": "select", "key": "leaveType", "label": "نوع مرخصی", "required": true, "default": "annual", "width": 12,
             "options": [{"value": "annual", "label": "استحقاقی"}, {"value": "sick", "label": "استعلاجی"},
                         {"value": "unpaid", "label": "بدون حقوق"}, {"value": "hourly", "label": "ساعتی"}]},
            {"type": "user", "key": "substitute", "label": "جانشین در مدت مرخصی", "width": 12, "visibleIf": "leaveType != 'hourly'",
             "help": "همکاری که در نبود شما کارها را پیگیری می‌کند"},
            {"type": "date", "key": "fromDate", "label": "از تاریخ", "required": true, "width": 8, "visibleIf": "leaveType != 'hourly'"},
            {"type": "date", "key": "toDate", "label": "تا تاریخ", "required": true, "width": 8, "visibleIf": "leaveType != 'hourly'",
             "validation": {"expr": "isEmpty(fromDate) || diffDays(value, fromDate) >= 0", "exprMessage": "تاریخ پایان نباید پیش از تاریخ شروع باشد."}},
            {"type": "calc", "key": "days", "label": "تعداد روز", "width": 8, "visibleIf": "leaveType != 'hourly'",
             "calc": "iif(isEmpty(fromDate) || isEmpty(toDate), 0, diffDays(toDate, fromDate) + 1)"},
            {"type": "date", "key": "leaveDate", "label": "تاریخ مرخصی ساعتی", "required": true, "width": 8, "visibleIf": "leaveType == 'hourly'"},
            {"type": "time", "key": "fromTime", "label": "از ساعت", "required": true, "width": 8, "visibleIf": "leaveType == 'hourly'"},
            {"type": "time", "key": "toTime", "label": "تا ساعت", "required": true, "width": 8, "visibleIf": "leaveType == 'hourly'",
             "validation": {"expr": "isEmpty(fromTime) || value > fromTime", "exprMessage": "ساعت پایان باید پس از ساعت شروع باشد."}},
            {"type": "file", "key": "medicalCertificate", "label": "گواهی پزشک", "visibleIf": "leaveType == 'sick'", "requiredIf": "leaveType == 'sick'",
             "accept": ".pdf,.jpg,.jpeg,.png", "maxSizeMb": 5, "help": "برای مرخصی استعلاجی گواهی پزشک یا بیمارستان لازم است"},
            {"type": "mobile", "key": "contactMobile", "label": "شمارهٔ تماس در مدت مرخصی", "width": 12},
            {"type": "textarea", "key": "reason", "label": "توضیحات", "requiredIf": "leaveType == 'unpaid'", "validation": {"maxLength": 500}},
            {"type": "checkbox", "key": "attendanceRegistered", "label": "در سامانهٔ حضور و غیاب ثبت شد", "width": 12},
            {"type": "number", "key": "remainingBalance", "label": "ماندهٔ مرخصی استحقاقی (روز)", "width": 12, "decimals": 1,
             "validation": {"min": 0, "max": 90}},
            {"type": "textarea", "key": "hrNote", "label": "یادداشت امور کارکنان"}
          ],
          "settings": {"titleTemplate": "مرخصی {{leaveType}}", "itemLevel": {"edit": "none"}}
        }
        """);

    private const string Degrees = """
        [{"value": "diploma", "label": "دیپلم"}, {"value": "associate", "label": "کاردانی"}, {"value": "bachelor", "label": "کارشناسی"},
         {"value": "master", "label": "کارشناسی ارشد"}, {"value": "phd", "label": "دکتری"}]
        """;

    private static JsonObject RecruitmentForm() => Json($$$"""
        {
          "components": [
            {"type": "text", "key": "jobTitle", "label": "عنوان شغل", "required": true, "width": 12, "validation": {"maxLength": 100}},
            {"type": "orgUnit", "key": "requestingUnit", "label": "واحد درخواست‌کننده", "required": true, "width": 12, "defaultExpr": "currentUnit()"},
            {"type": "number", "key": "headcount", "label": "تعداد نیروی مورد نیاز", "required": true, "width": 8, "decimals": 0, "default": 1,
             "validation": {"min": 1, "max": 20}},
            {"type": "select", "key": "contractType", "label": "نوع قرارداد", "required": true, "width": 8,
             "options": [{"value": "permanent", "label": "رسمی"}, {"value": "contract", "label": "قراردادی"},
                         {"value": "project", "label": "پروژه‌ای"}, {"value": "intern", "label": "کارآموزی"}]},
            {"type": "radio", "key": "reason", "label": "علت درخواست", "required": true, "width": 8,
             "options": [{"value": "replacement", "label": "جایگزینی"}, {"value": "expansion", "label": "توسعهٔ فعالیت"}]},
            {"type": "select", "key": "minDegree", "label": "حداقل مدرک تحصیلی", "required": true, "width": 8, "options": {{{Degrees}}}},
            {"type": "text", "key": "fieldsOfStudy", "label": "رشته‌های تحصیلی مرتبط", "width": 8},
            {"type": "number", "key": "yearsExperience", "label": "حداقل سابقهٔ کار (سال)", "width": 8, "decimals": 0, "validation": {"min": 0, "max": 30}},
            {"type": "textarea", "key": "duties", "label": "شرح وظایف", "required": true},
            {"type": "textarea", "key": "skills", "label": "مهارت‌های لازم"},
            {"type": "currency", "key": "proposedSalary", "label": "حقوق پیشنهادی ماهانه (ریال)", "required": true, "width": 12, "showWords": true,
             "validation": {"min": 0}},
            {"type": "date", "key": "neededBy", "label": "تاریخ نیاز", "required": true, "width": 12},
            {"type": "radio", "key": "budgetLine", "label": "ردیف بودجهٔ مصوب دارد؟", "width": 12,
             "options": [{"value": "yes", "label": "بله"}, {"value": "no", "label": "خیر"}]},
            {"type": "textarea", "key": "hrOpinion", "label": "نظر کارشناسی منابع انسانی"},
            {"type": "grid", "key": "candidates", "label": "نامزدهای معرفی‌شده", "maxRows": 10, "components": [
              {"type": "text", "key": "fullName", "label": "نام و نام خانوادگی", "required": true},
              {"type": "select", "key": "degree", "label": "مدرک", "options": {{{Degrees}}}},
              {"type": "number", "key": "years", "label": "سابقه (سال)", "decimals": 0, "validation": {"min": 0, "max": 40}},
              {"type": "number", "key": "score", "label": "امتیاز آزمون", "decimals": 0, "validation": {"min": 0, "max": 100}}
            ]},
            {"type": "files", "key": "resumes", "label": "رزومهٔ نامزدها", "accept": ".pdf,.doc,.docx", "maxSizeMb": 10},
            {"type": "text", "key": "selectedCandidate", "label": "نامزد برگزیده", "width": 8},
            {"type": "number", "key": "interviewScore", "label": "امتیاز مصاحبه (از ۱۰۰)", "width": 8, "decimals": 0, "validation": {"min": 0, "max": 100}},
            {"type": "select", "key": "recommendation", "label": "نتیجهٔ مصاحبه", "width": 8,
             "options": [{"value": "hire", "label": "استخدام شود"}, {"value": "reserve", "label": "ذخیره برای نیاز بعدی"}, {"value": "reject", "label": "رد شود"}]},
            {"type": "date", "key": "startDate", "label": "تاریخ شروع به کار", "width": 12},
            {"type": "text", "key": "contractNumber", "label": "شمارهٔ قرارداد", "width": 12}
          ],
          "settings": {"titleTemplate": "جذب {{jobTitle}}", "itemLevel": {"edit": "none"}}
        }
        """);

    private static JsonObject ClearanceForm() => Json("""
        {
          "components": [
            {"type": "user", "key": "employee", "label": "کارمند", "required": true, "width": 12},
            {"type": "text", "key": "personnelNumber", "label": "شمارهٔ پرسنلی", "required": true, "width": 12,
             "validation": {"pattern": "^[0-9]{3,8}$", "patternMessage": "شمارهٔ پرسنلی سه تا هشت رقم است."}},
            {"type": "orgUnit", "key": "unit", "label": "واحد محل خدمت", "required": true, "width": 12},
            {"type": "date", "key": "lastWorkingDay", "label": "آخرین روز کاری", "required": true, "width": 12},
            {"type": "select", "key": "reason", "label": "علت تسویه", "required": true, "width": 12,
             "options": [{"value": "resignation", "label": "استعفا"}, {"value": "retirement", "label": "بازنشستگی"},
                         {"value": "contractEnd", "label": "پایان قرارداد"}, {"value": "transfer", "label": "انتقال"}]},
            {"type": "textarea", "key": "notes", "label": "توضیحات"},
            {"type": "checkbox", "key": "workHandedOver", "label": "کارها، پرونده‌ها و اموال تحویل گرفته شد", "width": 12},
            {"type": "user", "key": "handoverTo", "label": "تحویل‌گیرندهٔ کارها", "width": 12},
            {"type": "checkbox", "key": "laptopReturned", "label": "رایانه و تجهیزات بازگردانده شد", "width": 12},
            {"type": "checkbox", "key": "accountsDisabled", "label": "حساب‌های کاربری و دسترسی‌ها غیرفعال شد", "width": 12},
            {"type": "currency", "key": "loanBalance", "label": "ماندهٔ وام (ریال)", "width": 8, "showWords": true, "validation": {"min": 0}},
            {"type": "currency", "key": "advanceBalance", "label": "ماندهٔ مساعده (ریال)", "width": 8, "showWords": true, "validation": {"min": 0}},
            {"type": "calc", "key": "totalDebt", "label": "جمع بدهی (ریال)", "width": 8, "calc": "coalesce(loanBalance, 0) + coalesce(advanceBalance, 0)"},
            {"type": "checkbox", "key": "financeSettled", "label": "بدهی‌ها تسویه یا از حقوق کسر شد", "width": 12},
            {"type": "checkbox", "key": "documentsReturned", "label": "اسناد و پرونده‌های امانی بازگردانده شد", "width": 12},
            {"type": "text", "key": "certificateNumber", "label": "شمارهٔ برگ تسویه‌حساب", "width": 12}
          ],
          "settings": {"titleTemplate": "تسویه‌حساب {{employee}}", "itemLevel": {"edit": "none"}}
        }
        """);

    private static JsonObject TrainingList() => Json("""
        {
          "components": [
            {"type": "text", "key": "title", "label": "عنوان دوره", "required": true, "width": 16},
            {"type": "select", "key": "category", "label": "حوزه", "required": true, "width": 8,
             "options": [{"value": "technical", "label": "فنی و فناوری"}, {"value": "banking", "label": "بانکی"},
                         {"value": "managerial", "label": "مدیریتی"}, {"value": "security", "label": "امنیت اطلاعات"},
                         {"value": "general", "label": "مهارت‌های عمومی"}]},
            {"type": "text", "key": "provider", "label": "برگزارکننده", "width": 12},
            {"type": "select", "key": "deliveryMode", "label": "شیوهٔ برگزاری", "required": true, "width": 12,
             "options": [{"value": "inPerson", "label": "حضوری"}, {"value": "online", "label": "مجازی"}, {"value": "blended", "label": "ترکیبی"}]},
            {"type": "date", "key": "startDate", "label": "تاریخ شروع", "required": true, "width": 8},
            {"type": "number", "key": "durationHours", "label": "مدت (ساعت)", "required": true, "width": 8, "decimals": 0, "validation": {"min": 1, "max": 200}},
            {"type": "number", "key": "capacity", "label": "ظرفیت (نفر)", "required": true, "width": 8, "decimals": 0, "validation": {"min": 1, "max": 500}},
            {"type": "currency", "key": "costPerPerson", "label": "هزینهٔ هر نفر (ریال)", "width": 12, "showWords": true, "validation": {"min": 0}},
            {"type": "calc", "key": "totalCost", "label": "هزینهٔ کل (ریال)", "width": 12, "calc": "coalesce(costPerPerson, 0) * coalesce(capacity, 0)"},
            {"type": "orgUnit", "key": "audience", "label": "واحد مخاطب", "width": 12},
            {"type": "select", "key": "courseStatus", "label": "وضعیت", "required": true, "width": 12, "default": "planned",
             "options": [{"value": "planned", "label": "برنامه‌ریزی‌شده"}, {"value": "open", "label": "ثبت‌نام باز"},
                         {"value": "running", "label": "در حال برگزاری"}, {"value": "done", "label": "برگزار شد"}]},
            {"type": "textarea", "key": "description", "label": "سرفصل‌ها و توضیحات"}
          ],
          "settings": {"numbering": {"enabled": true, "prefix": "TC", "digits": 3}, "titleTemplate": "{{title}}", "itemLevel": {"edit": "none"}}
        }
        """);

    // -------------------------------------------------------------------------------------------- processes
    /// <summary>
    /// «درخواست مرخصی»: the direct manager approves; more than three days goes one level higher (the manager's manager)
    /// unless the direct manager who approved is the CEO — a deputy's leave, or that of a unit directly under the CEO, is the
    /// CEO's to approve and nobody's above him. The CEO's own leave has no approver above him: the HR deputy arranges it
    /// (his substitute, the notice to the board) and امور کارکنان registers it like every other.
    /// </summary>
    private static Raval.Modules.Bpm.Model.SimpleModel LeaveProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        var ceo = ctx.User(DemoDirectory.RootManager);
        var hrHidden = States(("hidden", Leave.HrFields));
        return Model(
        [
            Start("start", "ثبت درخواست مرخصی", LeaveKey, hrHidden),
            Xor("byCeo", "مرخصی مدیرعامل؟"),
            Task("ceoLeave", Leave.CeoLeave, a.UnitManager("hr"), LeaveKey, "P1D", hrHidden),
            Approval("manager", Leave.ManagerApproval, a.InitiatorManager(), LeaveKey, "P1D", hrHidden),
            Xor("managerResult", "نظر مدیر؟"),
            Xor("longLeave", "بیش از سه روز؟"),
            Xor("ceoApproved", "مدیر مستقیم، مدیرعامل است؟"),
            Approval("deputy", Leave.DeputyApproval, a.ManagerChain(2), LeaveKey, "P1D", hrHidden),
            Xor("deputyResult", "نظر معاون؟"),
            Task("register", Leave.Registration, a.Role("hr-expert"), LeaveKey, "P2D",
                States(("required", ["attendanceRegistered", "remainingBalance"]), ("editable", ["hrNote"]))),
            Notify("notifyDone", "اطلاع به درخواست‌کننده", "مرخصی شما تأیید و در امور کارکنان ثبت شد", null, "initiator"),
            End("done", Leave.Done),
            Notify("notifyRejected", "اطلاع رد درخواست", "درخواست مرخصی شما تأیید نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            Flow("start", "byCeo"),
            Flow("byCeo", "ceoLeave", "بله", InitiatorIs(ceo)),
            Default("byCeo", "manager", "خیر"),
            Flow("ceoLeave", "register"),
            Flow("manager", "managerResult"),
            Flow("managerResult", "longLeave", "تأیید", Approved("manager")),
            Default("managerResult", "notifyRejected", "رد"),
            Flow("longLeave", "ceoApproved", "بیش از ۳ روز", "days > 3"),
            Default("longLeave", "register", "تا ۳ روز"),
            Flow("ceoApproved", "register", "بله؛ تأیید مدیرعامل بس است", DoneBy("manager", ceo)),
            Default("ceoApproved", "deputy", "خیر"),
            Flow("deputy", "deputyResult"),
            Flow("deputyResult", "register", "تأیید", Approved("deputy")),
            Default("deputyResult", "notifyRejected", "رد"),
            Flow("register", "notifyDone"),
            Flow("notifyDone", "done"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    /// <summary>
    /// «درخواست جذب و استخدام نیرو»: HR reviews, the HR deputy approves (a request of the HR deputy's own goes to the CEO by
    /// the four-eyes rule), and more than two people or a high salary needs the CEO too — unless the CEO asked for them himself
    /// or has approved already in the deputy's place: nobody approves his own request, nor twice.
    /// </summary>
    private static Raval.Modules.Bpm.Model.SimpleModel RecruitmentProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        var ceo = ctx.User(DemoDirectory.RootManager);
        static string[] Fields(params string[][] groups) => [.. groups.SelectMany(g => g)];
        return Model(
        [
            Start("start", "ثبت درخواست جذب", RecruitmentKey,
                States(("hidden", Fields(Recruitment.ReviewFields, Recruitment.ScreeningFields, Recruitment.InterviewFields, Recruitment.ContractFields)))),
            Task("review", Recruitment.HrReview, a.Role("hr-expert"), RecruitmentKey, "P2D",
                States(("required", Recruitment.ReviewFields), ("hidden", Fields(Recruitment.ScreeningFields, Recruitment.InterviewFields, Recruitment.ContractFields)))),
            Approval("deputy", Recruitment.DeputyApproval, a.UnitManager("hr"), RecruitmentKey, "P2D",
                States(("hidden", Fields(Recruitment.ScreeningFields, Recruitment.InterviewFields, Recruitment.ContractFields)))),
            Xor("deputyResult", "نظر معاون؟"),
            Xor("needsCeo", "نیاز به تأیید مدیرعامل؟"),
            Xor("ceoAlready", "درخواست یا تأیید مدیرعامل؟"),
            Approval("ceo", Recruitment.CeoApproval, a.UnitManager(DemoDirectory.RootKey), RecruitmentKey, "P2D",
                States(("hidden", Fields(Recruitment.ScreeningFields, Recruitment.InterviewFields, Recruitment.ContractFields)))),
            Xor("ceoResult", "نظر مدیرعامل؟"),
            Task("screening", Recruitment.Screening, a.Role("hr-expert"), RecruitmentKey, "P5D",
                States(("required", ["candidates"]), ("editable", ["resumes"]), ("hidden", Fields(Recruitment.InterviewFields, Recruitment.ContractFields)))),
            // the manager who asked interviews (sameAs cannot point at the start event: the initiator is the one who started it)
            Task("interview", Recruitment.Interview, a.Initiator(), RecruitmentKey, "P3D",
                States(("required", Recruitment.InterviewFields), ("hidden", Recruitment.ContractFields))),
            Xor("hire", "استخدام؟"),
            Task("contract", Recruitment.Contract, a.Role("hr-expert"), RecruitmentKey, "P3D", States(("required", Recruitment.ContractFields))),
            Notify("notifyHired", "اطلاع به مدیر درخواست‌کننده", "حکم نیروی تازهٔ {{jobTitle}} صادر شد", null, "initiator"),
            End("hired", Recruitment.Hired),
            Notify("notifyNotHired", "اطلاع پایان بدون استخدام", "برای {{jobTitle}} نامزد مناسبی برگزیده نشد", null, "initiator"),
            End("notHired", Recruitment.NotHired),
            Notify("notifyRejected", "اطلاع رد درخواست", "درخواست جذب {{jobTitle}} تأیید نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            .. Chain("start", "review", "deputy", "deputyResult"),
            Flow("deputyResult", "needsCeo", "تأیید", Approved("deputy")),
            Default("deputyResult", "notifyRejected", "رد"),
            Flow("needsCeo", "ceoAlready", "بیش از دو نفر یا حقوق بالا", $"headcount > {Recruitment.CeoHeadcount} || proposedSalary > {Recruitment.CeoSalary}"),
            Default("needsCeo", "screening", "خیر"),
            Flow("ceoAlready", "screening", "بله؛ تأیید دوباره لازم نیست", $"{InitiatorIs(ceo)} || {DoneBy("deputy", ceo)}"),
            Default("ceoAlready", "ceo", "خیر"),
            Flow("ceo", "ceoResult"),
            Flow("ceoResult", "screening", "تأیید", Approved("ceo")),
            Default("ceoResult", "notifyRejected", "رد"),
            .. Chain("screening", "interview", "hire"),
            Flow("hire", "contract", "استخدام شود", "recommendation == \"hire\""),
            Default("hire", "notifyNotHired", "خیر"),
            .. Chain("contract", "notifyHired", "hired"),
            Flow("notifyNotHired", "notHired"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    private static Raval.Modules.Bpm.Model.SimpleModel ClearanceProcess(DemoContext ctx)
    {
        var a = ctx.Assign;
        // each branch sees the case and its own fields only (IT does not see the employee's debts)
        JsonObject Branch(string[] own, string required)
        {
            var others = Clearance.HandoverFields.Concat(Clearance.EquipmentFields).Concat(Clearance.FinanceFields).Concat(Clearance.DocumentFields)
                .Concat(Clearance.FinalFields).Except(own).ToArray();
            var states = States(("hidden", others), ("editable", own));
            foreach (var f in required.Split(',', StringSplitOptions.RemoveEmptyEntries)) states[f] = "required";
            states.Remove("totalDebt");
            return states;
        }
        return Model(
        [
            Start("start", "ثبت تسویه‌حساب", ClearanceKey,
                States(("hidden", [.. Clearance.HandoverFields, .. Clearance.EquipmentFields, .. Clearance.FinanceFields, .. Clearance.DocumentFields, .. Clearance.FinalFields]))),
            And("split", "تسویه‌های هم‌زمان"),
            // the head of the employee's unit, or the head above when the employee heads it: nobody hands over to themselves
            Task("handover", Clearance.Handover, a.UnitManagerOf("unit", notAbout: "employee"), ClearanceKey, "P2D", Branch(Clearance.HandoverFields, "workHandedOver")),
            Task("equipment", Clearance.Equipment, a.Role("it-support"), ClearanceKey, "P2D", Branch(Clearance.EquipmentFields, "laptopReturned,accountsDisabled")),
            // three working days: the sample clearance waits here since the morning of the last working day, and its goal
            // (80 %) must stay past the end of the next one's hours, the latest the package can be built with that day
            // (DemoContext.OnLastWorkingDay; two days would put it at 13:18 of that day)
            Task("finance", Clearance.Finance, a.Role("accountant"), ClearanceKey, "P3D", Branch(Clearance.FinanceFields, "financeSettled")),
            Task("documents", Clearance.Documents, a.Role("archivist"), ClearanceKey, "P2D", Branch(Clearance.DocumentFields, "documentsReturned")),
            And("join", "پایان تسویه‌ها"),
            Approval("final", Clearance.FinalApproval, a.UnitManager("hr-personnel", notAbout: "employee"), ClearanceKey, "P1D", States(("editable", Clearance.FinalFields))),
            Xor("finalResult", "نظر رئیس امور کارکنان؟"),
            Notify("notifyDone", "اطلاع به همهٔ دست‌اندرکاران", "برگ تسویه‌حساب {{employee.name}} صادر شد", null, "participants"),
            End("done", Clearance.Done),
            Notify("notifyRejected", "اطلاع رد تسویه", "تسویه‌حساب {{employee.name}} تأیید نشد", "دلیل در یادداشت‌های پرونده آمده است.", "initiator"),
            End("rejected", Rejected),
        ],
        [
            Flow("start", "split"),
            Flow("split", "handover"), Flow("split", "equipment"), Flow("split", "finance"), Flow("split", "documents"),
            Flow("handover", "join"), Flow("equipment", "join"), Flow("finance", "join"), Flow("documents", "join"),
            Flow("join", "final"),
            Flow("final", "finalResult"),
            Flow("finalResult", "notifyDone", "تأیید", Approved("final")),
            Default("finalResult", "notifyRejected", "رد"),
            Flow("notifyDone", "done"),
            Flow("notifyRejected", "rejected"),
        ]);
    }

    // ============================================================================================ sample cases (§4.7)
    public async Task SeedCases(DemoContext ctx, CancellationToken ct)
    {
        await LeaveCases(ctx, ct);
        await RecruitmentCases(ctx, ct);
        await ClearanceCases(ctx, ct);
        await TrainingCourses(ctx, ct);
    }

    private static async Task LeaveCases(DemoContext ctx, CancellationToken ct)
    {
        // three days of annual leave of a developer, three weeks ahead: his manager approves the next morning, HR registers it
        // before noon
        await ctx.At(-9, "13:40", ct);
        var developer = await ctx.StartCase("dev.ghasemi", LeaveKey, new JsonObject
        {
            ["leaveType"] = "annual", ["fromDate"] = ctx.StepDay(22), ["toDate"] = ctx.StepDay(24), ["contactMobile"] = "09121000111",
            ["reason"] = "سفر به زادگاه",
        }, ct);
        await ctx.At(-8, "09:10", ct);
        await ctx.CompleteTask("dev.head", developer.Id, Leave.ManagerApproval, "approve", comment: "کارهای انتشار نسخه پیش از آن تمام می‌شود؛ موافقم.", ct: ct);
        await ctx.At(-8, "11:25", ct);
        await ctx.CompleteTask("hr.expert", developer.Id, Leave.Registration, null, new JsonObject
        {
            ["attendanceRegistered"] = true, ["remainingBalance"] = 21, ["hrNote"] = "در سامانهٔ حضور و غیاب ثبت شد.",
        }, ct: ct);
        await ctx.ExpectEnded(developer.Id, Leave.Done, ct);

        // two days of annual leave: the manager approves the next morning, HR registers it
        await ctx.At(-6, "09:20", ct);
        var short1 = await ctx.StartCase("pm.hosseini", LeaveKey, new JsonObject
        {
            ["leaveType"] = "annual", ["fromDate"] = ctx.StepDay(14), ["toDate"] = ctx.StepDay(15), ["substitute"] = ctx.UserValue("pm.mohammadi"),
            ["contactMobile"] = "09121000108", ["reason"] = "سفر خانوادگی",
        }, ct);
        await ctx.At(-5, "08:50", ct);
        await ctx.CompleteTask("pmo.head", short1.Id, Leave.ManagerApproval, "approve", comment: "با هماهنگی خانم محمدی موافقم.", ct: ct);
        await ctx.At(-5, "11:35", ct);
        await ctx.CompleteTask("hr.expert", short1.Id, Leave.Registration, null, new JsonObject
        {
            ["attendanceRegistered"] = true, ["remainingBalance"] = 18, ["hrNote"] = "در سامانهٔ حضور و غیاب ثبت شد.",
        }, ct: ct);
        await ctx.ExpectEnded(short1.Id, Leave.Done, ct);

        // five days of sick leave with the doctor's certificate, asked for on the way back: more than three days, so the
        // deputy approves too
        await ctx.At(-3, "08:40", ct);
        var certificate = await ctx.UploadFile("pm.mohammadi", "گواهی-پزشک.pdf", DemoFiles.Pdf("گواهی استراحت پزشکی",
            "بیمار خانم لیلا محمدی به علت عفونت حاد تنفسی از تاریخ مراجعه به مدت پنج روز به استراحت در منزل نیاز دارد.",
            "مهر و امضای پزشک معالج — درمانگاه نمونه"), DemoFiles.PdfType, ct);
        var sick = await ctx.StartCase("pm.mohammadi", LeaveKey, new JsonObject
        {
            ["leaveType"] = "sick", ["fromDate"] = ctx.StepDay(-6), ["toDate"] = ctx.StepDay(-2), ["medicalCertificate"] = certificate,
            ["substitute"] = ctx.UserValue("pm.hosseini"), ["contactMobile"] = "09121000109", ["reason"] = "استراحت پزشکی به تجویز پزشک",
        }, ct);
        await ctx.At(-3, "10:15", ct);
        await ctx.CompleteTask("pmo.head", sick.Id, Leave.ManagerApproval, "approve", ct: ct);
        await ctx.At(-2, "09:05", ct);
        await ctx.CompleteTask("it.deputy", sick.Id, Leave.DeputyApproval, "approve", comment: "سلامت باشند.", ct: ct);
        await ctx.At(-2, "13:40", ct);
        await ctx.CompleteTask("hr.expert", sick.Id, Leave.Registration, null, new JsonObject
        {
            ["attendanceRegistered"] = true, ["remainingBalance"] = 24, ["hrNote"] = "گواهی پزشک بررسی و مرخصی استعلاجی ثبت شد.",
        }, ct: ct);
        await ctx.ExpectEnded(sick.Id, Leave.Done, ct);

        // the reject path: the manager turns it down with a reason the same afternoon
        await ctx.At(-2, "10:30", ct);
        var rejected = await ctx.StartCase("sec.archive", LeaveKey, new JsonObject
        {
            ["leaveType"] = "annual", ["fromDate"] = ctx.StepDay(20), ["toDate"] = ctx.StepDay(23), ["contactMobile"] = "09121000117",
            ["reason"] = "شرکت در مراسم عروسی برادر",
        }, ct);
        await ctx.At(-2, "14:05", ct);
        await ctx.CompleteTask("sec.head", rejected.Id, Leave.ManagerApproval, "reject",
            comment: "این روزها هم‌زمان با بازرسی سالانهٔ بایگانی است؛ لطفاً برای هفتهٔ بعد از آن درخواست دهید.", ct: ct);
        await ctx.ExpectEnded(rejected.Id, Rejected, ct);

        // ... and asks the next morning for three days of the week after the inspection instead: approved, registered
        await ctx.At(-1, "08:45", ct);
        var again = await ctx.StartCase("sec.archive", LeaveKey, new JsonObject
        {
            ["leaveType"] = "annual", ["fromDate"] = ctx.StepDay(26), ["toDate"] = ctx.StepDay(28), ["contactMobile"] = "09121000117",
            ["reason"] = "سفر خانوادگی، در هفتهٔ پس از بازرسی سالانهٔ بایگانی",
        }, ct);
        await ctx.At(-1, "10:20", ct);
        await ctx.CompleteTask("sec.head", again.Id, Leave.ManagerApproval, "approve", ct: ct);
        await ctx.At(-1, "13:30", ct);
        await ctx.CompleteTask("hr.expert", again.Id, Leave.Registration, null, new JsonObject
        {
            ["attendanceRegistered"] = true, ["remainingBalance"] = 15, ["hrNote"] = "در سامانهٔ حضور و غیاب ثبت شد.",
        }, ct: ct);
        await ctx.ExpectEnded(again.Id, Leave.Done, ct);

        // waiting: two hours of leave, asked for an hour and a half ago, in the manager's kartable
        await ctx.Ago("PT1H30M", ct);
        var waiting = await ctx.StartCase("dev.ghasemi", LeaveKey, new JsonObject
        {
            ["leaveType"] = "hourly", ["leaveDate"] = ctx.StepWorkingDay(2), ["fromTime"] = "14:00", ["toTime"] = "16:00", ["contactMobile"] = "09121000111",
            ["reason"] = "انجام کار اداری شخصی",
        }, ct);
        await ctx.ExpectWaiting(waiting.Id, Leave.ManagerApproval, "dev.head", ct);
        ctx.Note($"HR: leave case {waiting.Number} of dev.ghasemi waits at «{Leave.ManagerApproval}» in dev.head's kartable.");
    }

    private static async Task RecruitmentCases(DemoContext ctx, CancellationToken ct)
    {
        // one developer: HR and its deputy approve, no CEO; about two weeks from the request to the contract
        await ctx.At(-18, "09:00", ct);
        var dev = await ctx.StartCase("dev.head", RecruitmentKey, new JsonObject
        {
            ["jobTitle"] = "کارشناس ارشد توسعهٔ نرم‌افزار", ["headcount"] = 1, ["contractType"] = "contract", ["reason"] = "expansion",
            ["minDegree"] = "bachelor", ["fieldsOfStudy"] = "مهندسی کامپیوتر، فناوری اطلاعات", ["yearsExperience"] = 5,
            ["duties"] = "توسعه و نگهداری سامانه‌های بانکداری اینترنتی، بازبینی کد و همکاری در طراحی سرویس‌ها",
            ["skills"] = "C#، ASP.NET Core، PostgreSQL، آزمون‌نویسی خودکار", ["proposedSalary"] = 600_000_000, ["neededBy"] = ctx.StepDay(45),
        }, ct);
        await Hire(ctx, dev, "dev.head", ceo: false, ["سعید مرادی", "نگار امینی", "پویا شفیعی"], "نگار امینی", contract: 118,
            [(-17, "10:30"), (-16, "11:15"), (-12, "14:20"), (-10, "10:00"), (-8, "12:30")], ct);

        // three project controllers: above two people, so the CEO approves as well; the interviews find none of the
        // candidates ready for the bank's projects, so it ends without hiring (the funnel narrows at the contract)
        await ctx.At(-15, "08:45", ct);
        var pmo = await ctx.StartCase("pmo.head", RecruitmentKey, new JsonObject
        {
            ["jobTitle"] = "کارشناس کنترل پروژه", ["headcount"] = 3, ["contractType"] = "project", ["reason"] = "expansion",
            ["minDegree"] = "bachelor", ["fieldsOfStudy"] = "مهندسی صنایع، مدیریت پروژه", ["yearsExperience"] = 2,
            ["duties"] = "برنامه‌ریزی و کنترل زمان و هزینهٔ پروژه‌های فناوری، تهیهٔ گزارش‌های پیشرفت ماهانه",
            ["skills"] = "MSP، تحلیل ارزش کسب‌شده، گزارش‌نویسی", ["proposedSalary"] = 450_000_000, ["neededBy"] = ctx.StepDay(60),
        }, ct);
        await Hire(ctx, pmo, "pmo.head", ceo: true, ["مهسا کرمانی", "علیرضا توکلی", "هانیه رسولی", "کاوه نادری"], chosen: null, contract: null,
            [(-14, "09:30"), (-13, "13:10"), (-12, "10:40"), (-9, "11:00"), (-7, "14:00")], ct);
    }

    /// <summary>A recruitment case along its presentation path: review, approvals, screening with resumes, the initiator's
    /// interview and — when it chooses someone (<paramref name="chosen"/>) — the contract, each step when <paramref name="at"/>
    /// says (<see cref="DemoContext.At"/>); without one it ends there, without hiring.</summary>
    private static async Task Hire(DemoContext ctx, DemoCase c, string initiator, bool ceo, string[] candidates, string? chosen, int? contract,
        (int Day, string Clock)[] at, CancellationToken ct)
    {
        var next = 0;
        Task Then() => ctx.At(at[next].Day, at[next++].Clock, ct);
        await Then();
        await ctx.CompleteTask("hr.expert", c.Id, Recruitment.HrReview, null, new JsonObject
        {
            ["budgetLine"] = "yes", ["hrOpinion"] = "نیاز با چارت سازمانی واحد هم‌خوان است و ردیف بودجهٔ آن در برنامهٔ امسال پیش‌بینی شده است.",
        }, ct: ct);
        await Then();
        await ctx.CompleteTask("hr.deputy", c.Id, Recruitment.DeputyApproval, "approve", ct: ct);
        if (ceo)
        {
            await Then();
            await ctx.CompleteTask("ceo", c.Id, Recruitment.CeoApproval, "approve", comment: "با جذب موافقم؛ از نیروهای بومی استفاده شود.", ct: ct);
        }
        await Then();
        var rows = new JsonArray();
        var resumes = new JsonArray();
        for (var i = 0; i < candidates.Length; i++)
        {
            rows.Add(new JsonObject { ["fullName"] = candidates[i], ["degree"] = i == 0 ? "master" : "bachelor", ["years"] = 6 - i, ["score"] = 88 - i * 7 });
            if (i < 2)
                resumes.Add(await ctx.UploadFile("hr.expert", $"رزومه-{i + 1}.pdf", DemoFiles.Pdf($"رزومهٔ {candidates[i]}",
                    $"نام: {candidates[i]}", "سوابق کاری، مهارت‌ها و دوره‌های گذرانده در این برگه آمده است."), DemoFiles.PdfType, ct));
        }
        await ctx.CompleteTask("hr.expert", c.Id, Recruitment.Screening, null, new JsonObject { ["candidates"] = rows, ["resumes"] = resumes }, ct: ct);
        await Then();
        if (chosen is null || contract is not { } serial)
        {
            await ctx.CompleteTask(initiator, c.Id, Recruitment.Interview, null, new JsonObject
            {
                ["selectedCandidate"] = candidates[0], ["interviewScore"] = 58, ["recommendation"] = "reject",
            }, comment: "هیچ‌یک از نامزدها تجربهٔ کنترل پروژه‌های بانکی را نداشت؛ پس از بازنگری شرح شغل دوباره درخواست می‌دهیم.", ct: ct);
            await ctx.ExpectEnded(c.Id, Recruitment.NotHired, ct);
            return;
        }
        await ctx.CompleteTask(initiator, c.Id, Recruitment.Interview, null, new JsonObject
        {
            ["selectedCandidate"] = chosen, ["interviewScore"] = 86, ["recommendation"] = "hire",
        }, ct: ct);
        await Then();
        await ctx.CompleteTask("hr.expert", c.Id, Recruitment.Contract, null, new JsonObject
        {
            ["startDate"] = ctx.StepDay(30), ["contractNumber"] = PaperNumber(ctx, "ق", serial),
        }, ct: ct);
        await ctx.ExpectEnded(c.Id, Recruitment.Hired, ct);
    }

    private static async Task ClearanceCases(DemoContext ctx, CancellationToken ct)
    {
        // a network expert who resigned: their manager is also the one who takes back the equipment; two working days
        await ctx.At(-14, "10:00", ct);
        var ali = await ctx.StartCase("hr.expert", ClearanceKey, new JsonObject
        {
            ["employee"] = ctx.UserValue("ali.rezaei"), ["personnelNumber"] = "0950", ["unit"] = ctx.UnitValue("it-infra"),
            ["lastWorkingDay"] = ctx.StepWorkingDay(-1), ["reason"] = "resignation", ["notes"] = "استعفا برای ادامهٔ تحصیل در خارج از کشور",
        }, ct);
        await Clear(ctx, ali, manager: "infra.head", handoverTo: "infra.head", loan: 45_000_000, advance: 0, certificate: 41,
            [(-14, "13:30"), (-13, "09:10"), (-13, "11:45"), (-12, "08:50"), (-12, "13:20")], ct);

        // an accountant who retired
        await ctx.At(-9, "09:15", ct);
        var mina = await ctx.StartCase("hr.expert", ClearanceKey, new JsonObject
        {
            ["employee"] = ctx.UserValue("mina.sadri"), ["personnelNumber"] = "0951", ["unit"] = ctx.UnitValue("fin-acc"),
            ["lastWorkingDay"] = ctx.StepDay(0), ["reason"] = "retirement", ["notes"] = "بازنشستگی پس از سی سال خدمت",
        }, ct);
        await Clear(ctx, mina, manager: "fin.acc", handoverTo: "fin.acc", loan: 0, advance: 12_000_000, certificate: 42,
            [(-9, "11:00"), (-9, "14:10"), (-8, "10:30"), (-8, "13:00"), (-7, "09:30")], ct);

        // in progress: a training expert whose contract has ended (she heads no unit: her unit's manager takes her work back);
        // her work, laptop and documents were handed over the same day, and accounting has yet to settle her accounts
        await ctx.OnLastWorkingDay("08:30", ct);
        var negin = await ctx.StartCase("hr.expert", ClearanceKey, new JsonObject
        {
            ["employee"] = ctx.UserValue("negin.soltani"), ["personnelNumber"] = "0952", ["unit"] = ctx.UnitValue("hr-training"),
            ["lastWorkingDay"] = ctx.StepWorkingDay(-1), ["reason"] = "contractEnd", ["notes"] = "پایان قرارداد سه‌ساله؛ تمدید نشد",
        }, ct);
        await ctx.OnLastWorkingDay("10:15", ct);
        await ctx.CompleteTask("hr.training", negin.Id, Clearance.Handover, null, new JsonObject
        {
            ["workHandedOver"] = true, ["handoverTo"] = ctx.UserValue("hr.training"),
        }, ct: ct);
        await ctx.OnLastWorkingDay("11:40", ct);
        await ctx.CompleteTask("infra.head", negin.Id, Clearance.Equipment, null, new JsonObject { ["laptopReturned"] = true, ["accountsDisabled"] = true }, ct: ct);
        await ctx.OnLastWorkingDay("13:05", ct);
        await ctx.CompleteTask("sec.archive", negin.Id, Clearance.Documents, null, new JsonObject { ["documentsReturned"] = true }, ct: ct);
        await ctx.ExpectWaiting(negin.Id, Clearance.Finance, "fin.acc", ct);
        ctx.Note($"HR: clearance {negin.Number} of negin.soltani waits at «{Clearance.Finance}» in fin.acc's kartable.");
    }

    /// <summary>A clearance along its presentation path: the four parallel branches, then the final approval, each step when
    /// <paramref name="at"/> says (<see cref="DemoContext.At"/>).</summary>
    private static async Task Clear(DemoContext ctx, DemoCase c, string manager, string handoverTo, long loan, long advance, int certificate,
        (int Day, string Clock)[] at, CancellationToken ct)
    {
        await ctx.At(at[0].Day, at[0].Clock, ct);
        await ctx.CompleteTask(manager, c.Id, Clearance.Handover, null, new JsonObject
        {
            ["workHandedOver"] = true, ["handoverTo"] = ctx.UserValue(handoverTo),
        }, ct: ct);
        await ctx.At(at[1].Day, at[1].Clock, ct);
        await ctx.CompleteTask("infra.head", c.Id, Clearance.Equipment, null, new JsonObject { ["laptopReturned"] = true, ["accountsDisabled"] = true }, ct: ct);
        await ctx.At(at[2].Day, at[2].Clock, ct);
        await ctx.CompleteTask("fin.acc", c.Id, Clearance.Finance, null, new JsonObject
        {
            ["loanBalance"] = loan, ["advanceBalance"] = advance, ["financeSettled"] = true,
        }, comment: loan + advance > 0 ? "بدهی از آخرین حقوق کسر شد." : null, ct: ct);
        await ctx.At(at[3].Day, at[3].Clock, ct);
        await ctx.CompleteTask("sec.archive", c.Id, Clearance.Documents, null, new JsonObject { ["documentsReturned"] = true }, ct: ct);
        await ctx.At(at[4].Day, at[4].Clock, ct);
        await ctx.CompleteTask("hr.head", c.Id, Clearance.FinalApproval, "approve", new JsonObject { ["certificateNumber"] = PaperNumber(ctx, "ت", certificate) }, ct: ct);
        await ctx.ExpectEnded(c.Id, Clearance.Done, ct);
    }

    /// <summary>The number HR gives a paper it issues (a contract, a clearance certificate): its series, the Jalali year of the
    /// step and a serial («ق/۱۴۰۵/۱۱۸») — not the case's number, which follows the year the case began in (DemoTimes).</summary>
    private static string PaperNumber(DemoContext ctx, string series, int serial) =>
        PersianText.ToPersianDigits($"{series}/{Jalali.ToJalali(ctx.StepDate.ToDateTime(TimeOnly.MinValue)).Year}/{serial}");

    private static async Task TrainingCourses(DemoContext ctx, CancellationToken ct)
    {
        // each listed weeks before it starts (Listed: the working day and time; the course's dates stay from today, as its
        // status says where it is now)
        (string Title, string Category, string Provider, string Mode, int Start, int Hours, int Capacity, long Cost, string Unit, string Status, string About,
            (int Day, string Clock) Listed)[] courses =
        [
            ("آشنایی با مقررات مبارزه با پولشویی", "banking", "پژوهشکدهٔ پولی و بانکی", "online", -40, 8, 120, 1_500_000, DemoDirectory.RootKey, "done",
                "قوانین و آیین‌نامه‌ها، شناسایی مشتری و گزارش معاملات مشکوک", (-45, "10:00")),
            ("امنیت اطلاعات برای همهٔ کارکنان", "security", "ادارهٔ زیرساخت و شبکه", "blended", -10, 6, 200, 0, DemoDirectory.RootKey, "running",
                "گذرواژه‌ها، فیشینگ، طبقه‌بندی اطلاعات و گزارش رخداد", (-25, "09:30")),
            ("معماری سرویس‌گرا با دات‌نت", "technical", "ادارهٔ آموزش و توسعه", "inPerson", 14, 24, 15, 9_000_000, "it-dev", "open",
                "طراحی سرویس‌ها، صف‌ها، آزمون‌پذیری و استقرار", (-12, "11:00")),
            ("مدیریت پروژه به روش PMBOK", "managerial", "انجمن مدیریت پروژه", "inPerson", 30, 32, 20, 12_000_000, "it-pmo", "planned",
                "برنامه‌ریزی، کنترل هزینه و زمان، مدیریت ریسک و ذی‌نفعان", (-8, "13:15")),
            ("نگارش مکاتبات اداری", "general", "ادارهٔ دبیرخانه و اسناد", "online", 45, 4, 60, 500_000, DemoDirectory.RootKey, "planned",
                "ساختار نامه، آیین نگارش فارسی و طبقه‌بندی مکاتبات", (-4, "10:40")),
        ];
        foreach (var c in courses)
        {
            await ctx.At(c.Listed.Day, c.Listed.Clock, ct);
            await ctx.AddRecord("hr.training", TrainingKey, new JsonObject
            {
                ["title"] = c.Title, ["category"] = c.Category, ["provider"] = c.Provider, ["deliveryMode"] = c.Mode, ["startDate"] = ctx.Day(c.Start),
                ["durationHours"] = c.Hours, ["capacity"] = c.Capacity, ["costPerPerson"] = c.Cost, ["audience"] = ctx.UnitValue(c.Unit),
                ["courseStatus"] = c.Status, ["description"] = c.About,
            }, ct: ct);
        }
    }
}
