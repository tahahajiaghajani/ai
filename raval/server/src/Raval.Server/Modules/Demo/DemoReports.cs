using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Modules.Reports;

namespace Raval.Modules.Demo;

/// <summary>
/// The demo's dashboards (docs/DEMO_FA.md «داشبوردها»): each workspace's dashboard and the reports on it, made by the person
/// who runs the workspace through the reports' own services — as hr.head, pmo.head and sec.head, so each needs «ساخت گزارش» on
/// the workspace and each spec is checked against what that person may read — in that workspace, whose «گزارش‌ها» tab lists
/// them. Each report and dashboard has permissions of its own: its owner manages it, its readers read it and nobody else sees
/// it. The reports read live data — the sample cases and whatever the presentation adds — and every reader sees only the rows
/// their permissions give them (a manager outside a team, their own requests or none). The project office also has an
/// infographic of its portfolio, which all its readers may read whole, and an example data alert (told in the app only: the
/// demo sends no e-mail). Seeded after the three workspaces, so their forms and processes exist; the alert after their sample
/// cases, so its first check finds the open critical risk.
/// </summary>
public sealed class DemoReports : IDemoWorkspace
{
    public int Order => 40;
    public string Key => "reports";

    /// <summary>«داشبورد منابع انسانی»: hr.head's, read by HR's team and the managers.</summary>
    public static class Hr
    {
        public const string Owner = "hr.head";
        public const string Dashboard = "داشبورد منابع انسانی";
        public const string LeaveAtAGlance = "مرخصی‌ها در یک نگاه";
        public const string LeaveByType = "مرخصی‌ها بر اساس نوع";
        public const string LeaveByUnit = "مرخصی‌ها بر اساس واحد";
        public const string LeaveByMonth = "مرخصی‌های روزانه بر اساس ماه شروع";
        public const string Recruitment = "قیف درخواست‌های جذب نیرو";
        public const string Clearances = "تسویه‌حساب‌ها";
        public const string Processes = "پرونده‌های فرایندهای منابع انسانی";
        public static readonly IReadOnlyList<string> Reports = [LeaveAtAGlance, LeaveByType, LeaveByUnit, LeaveByMonth, Recruitment, Clearances, Processes];
        public static readonly IReadOnlyList<DemoPrincipal> Readers = [DemoPrincipal.Group("hr-team"), DemoPrincipal.Group("managers")];
        /// <summary>The recruitment funnel's stages: the steps every request goes through, from HR's review to the contract (not
        /// the CEO's approval, which only some requests need).</summary>
        public static readonly IReadOnlyList<string> RecruitmentStages =
        [
            DemoHr.Recruitment.HrReview, DemoHr.Recruitment.DeputyApproval, DemoHr.Recruitment.Screening, DemoHr.Recruitment.Interview,
            DemoHr.Recruitment.Contract,
        ];
    }

    /// <summary>«داشبورد دفتر مدیریت پروژه» and «اینفوگرافیک سبد پروژه‌ها»: pmo.head's, read by the project office, the IT deputy
    /// and the CEO.</summary>
    public static class Pmo
    {
        public const string Owner = "pmo.head";
        public const string Dashboard = "داشبورد دفتر مدیریت پروژه";
        public const string Infographic = "اینفوگرافیک سبد پروژه‌ها";
        public const string ApprovedInvoices = "صورتحساب‌های تأییدشدهٔ دوازده ماه اخیر";
        public const string OpenRisks = "ریسک‌های باز";
        public const string RisksByCategory = "ریسک‌ها بر اساس دسته و سطح";
        public const string RiskMatrix = "ماتریس احتمال و اثر ریسک‌ها";
        public const string InvoicesByContractor = "مبلغ صورتحساب‌ها بر اساس پیمانکار و وضعیت";
        public const string ProjectsByStatus = "پروژه‌ها بر اساس وضعیت";
        public const string CcbDecisions = "تصمیم‌های کمیتهٔ کنترل تغییرات";
        public const string Processes = "پرونده‌های فرایندهای مدیریت پروژه";
        public static readonly IReadOnlyList<string> Reports =
            [ApprovedInvoices, OpenRisks, RisksByCategory, RiskMatrix, InvoicesByContractor, ProjectsByStatus, CcbDecisions, Processes];
        public static readonly IReadOnlyList<DemoPrincipal> Readers =
            [DemoPrincipal.Group("pmo-team"), DemoPrincipal.Person("it.deputy"), DemoPrincipal.Person("ceo")];
        /// <summary>The example alert: an open risk scored critical (15 or more) tells pmo.head in the app.</summary>
        public const string Alert = "ریسک بحرانی باز در سبد پروژه‌ها";
    }

    /// <summary>«داشبورد اسناد و مکاتبات»: sec.head's, read by the secretariat and the managers.</summary>
    public static class Edms
    {
        public const string Owner = "sec.head";
        public const string Dashboard = "داشبورد اسناد و مکاتبات";
        public const string Loans = "امانت اسناد";
        public const string LettersByUnit = "نامه‌های وارده بر اساس واحد گیرنده و وضعیت";
        public const string ApprovalsByType = "درخواست‌های تأیید سند بر اساس نوع";
        public const string Processes = "پرونده‌های فرایندهای اسناد و مکاتبات";
        public static readonly IReadOnlyList<string> Reports = [Loans, LettersByUnit, ApprovalsByType, Processes];
        public static readonly IReadOnlyList<DemoPrincipal> Readers = [DemoPrincipal.Group("secretariat-team"), DemoPrincipal.Group("managers")];
    }

    // ============================================================================================ Seed
    public async Task Seed(DemoContext ctx, CancellationToken ct)
    {
        await SeedHr(ctx, ct);
        await SeedPmo(ctx, ct);
        await SeedEdms(ctx, ct);
        ctx.Note($"Reports: «{Hr.Dashboard}» ({Hr.Owner}), «{Pmo.Dashboard}» and «{Pmo.Infographic}» ({Pmo.Owner}), «{Edms.Dashboard}» ({Edms.Owner}), "
                 + $"{Hr.Reports.Count + Pmo.Reports.Count + Edms.Reports.Count} reports in their workspaces' «گزارش‌ها» tabs.");
    }

    /// <summary>The example alert, as pmo.head on «ریسک‌های باز»: checked now and then daily, told in the app (no e-mail).</summary>
    public async Task SeedCases(DemoContext ctx, CancellationToken ct)
    {
        var report = await ReportId(ctx, Pmo.OpenRisks, ct);
        await ctx.With(Pmo.Owner, (sp, who) => sp.GetRequiredService<AlertStore>().Create(who, report,
            new AlertInput(Pmo.Alert, "m0", "gt", 0, "total", null, EveryMinutes: 1440, CooldownMinutes: 1440, Enabled: true), ct));
        ctx.Note($"Reports: the alert «{Pmo.Alert}» on «{Pmo.OpenRisks}» tells {Pmo.Owner} in the app while a critical risk is open.");
    }

    // -------------------------------------------------------------------------------------------- منابع انسانی
    private static async Task SeedHr(DemoContext ctx, CancellationToken ct)
    {
        var ws = ctx.Workspace(DemoHr.WorkspaceKey);
        var leave = "form:" + DemoHr.LeaveKey;
        var recruitment = await ctx.Process(DemoHr.RecruitmentKey, ct);
        var clearance = await ctx.Process(DemoHr.ClearanceKey, ct);
        var processes = await ProcessIds(ctx, ct, DemoHr.LeaveKey, DemoHr.RecruitmentKey, DemoHr.ClearanceKey);
        var registered = Is("attendanceRegistered", true);

        var atAGlance = await Report(ctx, Hr.Owner, ws, Hr.LeaveAtAGlance, "درخواست‌های مرخصی، آن‌هایی که در حضور و غیاب ثبت شده‌اند و میانگین روزهای هر مرخصی روزانه",
            Spec(leave, [], [
                Count("درخواست‌های مرخصی"),
                Count("ثبت‌شده در حضور و غیاب", registered),
                Measure("avg", "days", "میانگین روز هر مرخصی", Cond("leaveType", "ne", "hourly")),
                Measure("sum", "days", "روزهای مرخصی ثبت‌شده", Is("attendanceRegistered", true)),
            ]), Visual("kpi"), ct);
        // each type of leave in one colour on both charts that draw the types, not in the slot each chart happens to give it
        JsonObject TypeColors() => new() { ["annual"] = "blue", ["sick"] = "orange", ["hourly"] = "teal", ["unpaid"] = "violet" };
        var byType = await Report(ctx, Hr.Owner, ws, Hr.LeaveByType, "سهم هر نوع مرخصی از درخواست‌ها",
            Spec(leave, [Dim("leaveType")], [Count("درخواست‌ها")]), Visual("donut").With("categoryColors", TypeColors()), ct);
        var byUnit = await Report(ctx, Hr.Owner, ws, Hr.LeaveByUnit, "درخواست‌های مرخصی هر واحد و روزهای آن‌ها",
            Spec(leave, [Dim("orgUnit")], [Count("درخواست‌ها"), Measure("sum", "days", "روزهای مرخصی")]), Visual("hbar"), ct);
        // the types as the second grouping: a series for each type there is, none drawn empty
        var byMonth = await Report(ctx, Hr.Owner, ws, Hr.LeaveByMonth, "مرخصی‌های روزانه بر اساس ماه شروع، به تفکیک نوع (مرخصی ساعتی تاریخ شروع ندارد)",
            Spec(leave, [Dim("fromDate", "jalali_month"), Dim("leaveType")], [Count("درخواست‌ها")],
                filters: All(Cond("fromDate", "notEmpty"), Cond("leaveType", "ne", "hourly"))), Visual("stacked").With("categoryColors", TypeColors()), ct);
        // the steps every request goes through, in their order: the CEO's approval, of some requests only, would widen it again
        var funnel = await Report(ctx, Hr.Owner, ws, Hr.Recruitment,
            "درخواست‌های جذب نیرو در هر مرحله‌ای که همهٔ درخواست‌ها از آن می‌گذرند، از بررسی کارشناسی تا صدور حکم (تأیید مدیرعامل فقط برای برخی درخواست‌هاست)",
            Spec("tasks", [Dim("step")], [Count("درخواست‌ها")],
                filters: All(Is("process", recruitment.Id.ToString()), Cond("status", "ne", "cancelled"), Cond("step", "in", new JsonArray([.. Hr.RecruitmentStages.Select(step => (JsonNode?)step)])))),
            Visual("funnel"), ct);
        var clearances = await Report(ctx, Hr.Owner, ws, Hr.Clearances, "پرونده‌های تسویه‌حساب در جریان و پایان‌یافته و میانگین زمان تسویه",
            Spec("instances", [], [
                Count("در جریان", Is("status", "active")),
                Count("پایان‌یافته", Is("status", "completed")),
                Measure("avg", "durationHours", "میانگین زمان تسویه"),
            ], filters: Is("process", clearance.Id.ToString())), Visual("kpi"), ct);
        var cases = await Report(ctx, Hr.Owner, ws, Hr.Processes, "پرونده‌های هر فرایند منابع انسانی و میانگین زمان چرخهٔ آن‌ها",
            ProcessView(processes), ProcessVisual(), ct);

        var dashboard = await Dashboard(ctx, Hr.Owner, ws, Hr.Dashboard, "مرخصی‌ها، جذب نیرو و تسویه‌حساب کارکنان", "dashboard", [
            Widget("kpi", atAGlance, 24, Hr.LeaveAtAGlance),
            Widget("report", byType, 8, Hr.LeaveByType),
            Widget("report", byUnit, 8, Hr.LeaveByUnit),
            Widget("report", byMonth, 8, Hr.LeaveByMonth),
            Widget("report", funnel, 12, Hr.Recruitment),
            Widget("kpi", clearances, 12, Hr.Clearances),
            Widget("report", cases, 24, Hr.Processes),
        ], null, ct);

        await Share(ctx, Hr.Owner, Hr.Readers, "داشبورد منابع انسانی را تیم سرمایهٔ انسانی و مدیران می‌بینند",
            [atAGlance, byType, byUnit, byMonth, funnel, clearances, cases], [dashboard], ct);
    }

    // -------------------------------------------------------------------------------------------- مدیریت پروژه
    private static async Task SeedPmo(DemoContext ctx, CancellationToken ct)
    {
        var ws = ctx.Workspace(DemoPmo.WorkspaceKey);
        var risk = "form:" + DemoPmo.RiskKey;
        var invoice = "form:" + DemoPmo.InvoiceKey;
        var change = await ctx.Process(DemoPmo.ChangeKey, ct);
        var processes = await ProcessIds(ctx, ct, DemoPmo.RiskKey, DemoPmo.InvoiceKey, DemoPmo.ChangeKey, DemoPmo.CharterKey);
        // the bands of the risk form's own «سطح ریسک» (score = probability × impact)
        var critical = Cond("score", "gte", 15);
        JsonObject Band(int from, int below) => All(Cond("score", "gte", from), Cond("score", "lt", below));

        // approved: the accounting voucher is registered (after the IT deputy's approval); of the last twelve months, not of the
        // calendar year — a package built or shown in Farvardin would leave out the invoices of Esfand —, so the tile reads the
        // same whichever day the package is built and shown (no other demo report or alert has a period)
        var approved = await Report(ctx, Pmo.Owner, ws, Pmo.ApprovedInvoices,
            "مبلغ پیش از مالیات صورتحساب‌های دوازده ماه اخیر (به تاریخ صورتحساب) که سند حسابداری آن‌ها ثبت شده است",
            Spec(invoice, [], [Measure("sum", "amount", "مبلغ تأییدشده"), Count("صورتحساب‌های تأییدشده")],
                filters: Cond("voucherNumber", "notEmpty"), timeRange: new JsonObject { ["field"] = "invoiceDate", ["preset"] = "last_12_months" }),
            Visual("kpi"), ct);
        // open: its case still runs — until «ریسک بسته شد», with or without the closing date (the close step does not require
        // it), and a risk sent back to its owner stays open whatever date was written; whoever reads the risk but not its case
        // (its status reads empty to them) has the closing date alone
        JsonObject StillOpen() => Any(Cond("caseStatus", "in", new JsonArray("active", "suspended")),
            All(Cond("caseStatus", "empty"), Cond("closedOn", "empty")));
        var open = await Report(ctx, Pmo.Owner, ws, Pmo.OpenRisks, "ریسک‌هایی که هنوز بسته نشده‌اند و آن‌هایی که امتیازشان بحرانی است",
            Spec(risk, [], [
                Count("ریسک‌های بحرانی باز", All(Cond("score", "gte", 15), StillOpen())),
                Count("ریسک‌های باز", StillOpen()),
                Count("همهٔ ریسک‌ها"),
            ]), Visual("kpi").With("goals", new JsonObject { ["m0"] = new JsonObject { ["better"] = "lower", ["target"] = 0, ["critical"] = 1 } }), ct);
        // the levels in the colours of what they mean: critical an error, high a warning, the calmer two calm
        var byCategory = await Report(ctx, Pmo.Owner, ws, Pmo.RisksByCategory, "ریسک‌های هر دسته به تفکیک سطح (امتیاز احتمال × اثر)",
            Spec(risk, [Dim("category")], [
                Count("بحرانی", critical),
                Count("بالا", Band(8, 15)),
                Count("متوسط", Band(4, 8)),
                Count("کم", Band(1, 4)),
            ]), Visual("stacked").With("colors", new JsonObject { ["m0"] = "error", ["m1"] = "warning", ["m2"] = "info", ["m3"] = "neutral" }), ct);
        var matrix = await Report(ctx, Pmo.Owner, ws, Pmo.RiskMatrix, "تعداد ریسک‌ها در هر خانهٔ احتمال وقوع و شدت اثر",
            Spec(risk, [Dim("probability"), Dim("impact")], [Count("ریسک‌ها")]), Visual("heatmap"), ct);
        // paid in the colour of what is done, under way calm, rejected an error
        var byContractor = await Report(ctx, Pmo.Owner, ws, Pmo.InvoicesByContractor, "مبلغ پیش از مالیات صورتحساب‌های هر پیمانکار: پرداخت‌شده، در جریان و ردشده (ریال)",
            Spec(invoice, [Dim("contractor")], [
                Measure("sum", "amount", "پرداخت‌شده", Cond("paymentDate", "notEmpty")),
                Measure("sum", "amount", "در جریان", All(Cond("paymentDate", "empty"), Is("caseStatus", "active"))),
                Measure("sum", "amount", "ردشده", All(Cond("voucherNumber", "empty"), Cond("caseStatus", "ne", "active"))),
            ]), Visual("stacked").With("colors", new JsonObject { ["m0"] = "success", ["m1"] = "info", ["m2"] = "error" }), ct);
        // a proposal grey, a running project calm, a stopped one a warning, a closed one done
        var projects = await Report(ctx, Pmo.Owner, ws, Pmo.ProjectsByStatus, "پروژه‌های سبد در هر وضعیت، بودجهٔ مصوب و میانگین پیشرفت آن‌ها",
            Spec("form:" + DemoPmo.ProjectsKey, [Dim("status")], [
                Count("پروژه‌ها"), Measure("sum", "budget", "بودجهٔ مصوب"), Measure("avg", "progress", "میانگین پیشرفت"),
            ]), Visual("donut", measure: "m0").With("categoryColors", new JsonObject
            {
                [DemoPmo.Projects.Proposed] = "neutral", [DemoPmo.Projects.Active] = "info", [DemoPmo.Projects.OnHold] = "warning",
                [DemoPmo.Projects.Closed] = "success",
            }), ct);
        var ccb = await Report(ctx, Pmo.Owner, ws, Pmo.CcbDecisions, "تصمیم‌های کمیته دربارهٔ درخواست‌های تغییر پروژه‌ها",
            Spec("tasks", [], [
                Count("تصویب", Is("outcome", "approve")),
                Count("رد", Is("outcome", "reject")),
                Count("تعویق", Is("outcome", "defer")),
            ], filters: All(Is("process", change.Id.ToString()), Is("step", DemoPmo.Change.Ccb), Is("status", "completed"))), Visual("kpi"), ct);
        var cases = await Report(ctx, Pmo.Owner, ws, Pmo.Processes, "پرونده‌های هر فرایند مدیریت پروژه و میانگین زمان چرخهٔ آن‌ها",
            ProcessView(processes), ProcessVisual(), ct);

        var dashboard = await Dashboard(ctx, Pmo.Owner, ws, Pmo.Dashboard, "ریسک‌ها، صورتحساب پیمانکاران، پروژه‌ها و درخواست‌های تغییر", "dashboard", [
            Widget("kpi", approved, 12, Pmo.ApprovedInvoices),
            Widget("kpi", open, 12, Pmo.OpenRisks),
            Widget("report", byCategory, 12, Pmo.RisksByCategory),
            Widget("report", matrix, 12, Pmo.RiskMatrix),
            Widget("report", byContractor, 24, Pmo.InvoicesByContractor),
            Widget("report", projects, 12, Pmo.ProjectsByStatus),
            Widget("kpi", ccb, 12, Pmo.CcbDecisions),
            Widget("report", cases, 24, Pmo.Processes),
        ], null, ct);

        // the portfolio at a glance, of the projects list alone: everyone the project office shares it with reads all of it
        const string Running = "در حال اجرا";
        JsonObject Figure(string type, string title, int span, string measure, string? row = null) =>
            new JsonObject { ["type"] = type, ["reportId"] = projects.ToString(), ["span"] = span, ["title"] = title, ["measure"] = measure, ["row"] = row };
        var stat = (string title, string measure, string icon) => Figure("stat", title, 6, measure, Running).With("icon", icon);
        var infographic = await Dashboard(ctx, Pmo.Owner, ws, Pmo.Infographic, "سبد پروژه‌های فناوری اطلاعات در یک نگاه", "infographic", [
            stat("پروژه‌های در حال اجرا", "m0", "rocket"),
            stat("بودجهٔ مصوب پروژه‌های در حال اجرا", "m1", "money"),
            stat("میانگین پیشرفت پروژه‌های در حال اجرا", "m2", "flag"),
            Figure("stat", "پروژه‌های پیشنهادی", 6, "m0", "پیشنهادی").With("icon", "star"),
            Figure("pictogram", "سهم پروژه‌های در حال اجرا از سبد", 12, "m0", Running).With("icons", 10).With("icon", "rocket"),
            Figure("compare", "پروژه‌های در حال اجرا و متوقف", 12, "m0", Running).With("other", "متوقف"),
            Figure("callout", "سبد پروژه‌ها", 24, "m0")
                .With("text", "سبد پروژه‌ها {total} پروژه دارد: {value:در حال اجرا} پروژه در حال اجراست و بیشترین گروه «{top}» با {top.value} پروژه است."),
        ], new JsonObject { ["canvas"] = "wide", ["subtitle"] = "دفتر مدیریت پروژه‌ها" }, ct);

        await Share(ctx, Pmo.Owner, Pmo.Readers, "داشبورد دفتر مدیریت پروژه را تیم مدیریت پروژه، معاون فناوری اطلاعات و مدیرعامل می‌بینند",
            [approved, open, byCategory, matrix, byContractor, projects, ccb, cases], [dashboard, infographic], ct);
    }

    // -------------------------------------------------------------------------------------------- اسناد و مکاتبات
    private static async Task SeedEdms(DemoContext ctx, CancellationToken ct)
    {
        var ws = ctx.Workspace(DemoEdms.WorkspaceKey);
        var processes = await ProcessIds(ctx, ct, DemoEdms.ApprovalKey, DemoEdms.LetterKey, DemoEdms.LoanKey);

        var loans = await Report(ctx, Edms.Owner, ws, Edms.Loans, "اسنادی که تحویل شده و هنوز بازنگشته‌اند، بازگشته‌ها و همهٔ درخواست‌های امانت",
            Spec("form:" + DemoEdms.LoanKey, [], [
                Count("امانت‌های بازنگشته", All(Cond("handedOverOn", "notEmpty"), Cond("returnedOn", "empty"))),
                Count("بازگشته", Cond("returnedOn", "notEmpty")),
                Count("همهٔ درخواست‌های امانت"),
            ]), Visual("kpi"), ct);
        // the case's status as a grouping, not a filter: readers who may see no case still read the chart (masked); a running
        // case calm, an ended one done, a suspended one a warning, a cancelled one grey, a failed one an error
        var letters = await Report(ctx, Edms.Owner, ws, Edms.LettersByUnit, "نامه‌های وارده‌ای که به هر واحد ارجاع شده، به تفکیک وضعیت پرونده",
            Spec("form:" + DemoEdms.LetterKey, [Dim("receivingUnit"), Dim("caseStatus")], [Count("نامه‌ها")]), Visual("stacked").With("categoryColors", new JsonObject
            {
                ["active"] = "info", ["suspended"] = "warning", ["completed"] = "success", ["cancelled"] = "neutral", ["failed"] = "error",
            }), ct);
        var approvals = await Report(ctx, Edms.Owner, ws, Edms.ApprovalsByType, "درخواست‌های تأیید سند و سندهای منتشرشدهٔ هر نوع",
            Spec("form:" + DemoEdms.ApprovalKey, [Dim("docType")], [Count("درخواست‌ها"), Count("منتشرشده", Cond("publishedOn", "notEmpty"))]),
            // the documents published in the colour of what is done
            Visual("bar").With("colors", new JsonObject { ["m1"] = "success" }), ct);
        var cases = await Report(ctx, Edms.Owner, ws, Edms.Processes, "پرونده‌های هر فرایند اسناد و مکاتبات و میانگین زمان چرخهٔ آن‌ها",
            ProcessView(processes), ProcessVisual(), ct);

        var dashboard = await Dashboard(ctx, Edms.Owner, ws, Edms.Dashboard, "نامه‌های وارده، تأیید و انتشار اسناد و امانت اسناد بایگانی", "dashboard", [
            Widget("kpi", loans, 24, Edms.Loans),
            Widget("report", letters, 12, Edms.LettersByUnit),
            Widget("report", approvals, 12, Edms.ApprovalsByType),
            Widget("report", cases, 24, Edms.Processes),
        ], null, ct);

        await Share(ctx, Edms.Owner, Edms.Readers, "داشبورد اسناد و مکاتبات را دبیرخانه و مدیران می‌بینند",
            [loans, letters, approvals, cases], [dashboard], ct);
    }

    // ============================================================================================ helpers
    /// <summary>A workspace's processes, a case per row: how many, how many are open and their average cycle time.</summary>
    private static JsonObject ProcessView(IReadOnlyList<Guid> processes) =>
        Spec("instances", [Dim("process")], [
            Count("پرونده‌ها"),
            Count("در جریان", Is("status", "active")),
            Measure("avg", "durationHours", "میانگین زمان چرخه"),
        ], filters: Cond("process", "in", new JsonArray([.. processes.Select(id => (JsonNode?)id.ToString())])));

    /// <summary>Cases as bars, the cycle time as a line on its own axis.</summary>
    private static JsonObject ProcessVisual() =>
        Visual("bar").With("series", new JsonObject { ["m2"] = new JsonObject { ["type"] = "line", ["axis"] = "right" } });

    private static async Task<List<Guid>> ProcessIds(DemoContext ctx, CancellationToken ct, params string[] keys)
    {
        var ids = new List<Guid>();
        foreach (var key in keys) ids.Add((await ctx.Process(key, ct)).Id);
        return ids;
    }

    private static Task<Guid> Report(DemoContext ctx, string owner, DemoWorkspaceRef ws, string title, string description, JsonObject spec, JsonObject visual,
        CancellationToken ct) =>
        ctx.With(owner, (sp, who) => sp.GetRequiredService<ReportStore>().CreateReport(who,
            new ReportInput(ws.Id, title, description, AsSent(spec), AsSent(visual), "manual", null), ct));

    private static Task<Guid> Dashboard(DemoContext ctx, string owner, DemoWorkspaceRef ws, string title, string description, string kind,
        JsonObject[] widgets, JsonObject? settings, CancellationToken ct) =>
        ctx.With(owner, (sp, who) => sp.GetRequiredService<ReportStore>().CreateDashboard(who,
            new DashboardInput(ws.Id, title, description, kind, AsSent(new JsonArray([.. widgets])), null, settings is null ? null : AsSent(settings)), ct));

    /// <summary>The JSON as the browser's request gives it to the store (read from text: a whole number reads as any number type).</summary>
    private static JsonNode AsSent(JsonNode node) => JsonNode.Parse(node.ToJsonString())!;

    /// <summary>
    /// Gives the reports and dashboards permissions of their own (none inherited from the workspace: its team manages the
    /// workspace, not these): the owner manages each, the readers read each — a dashboard and every report on it, as a widget
    /// runs its report as the viewer.
    /// </summary>
    private static async Task Share(DemoContext ctx, string owner, IReadOnlyList<DemoPrincipal> readers, string reason,
        IReadOnlyList<Guid> reports, IReadOnlyList<Guid> dashboards, CancellationToken ct)
    {
        var db = ctx.Service<Db>();
        var securables = (await db.Query<Guid>("select securable_id from rpt.reports where id = any(@reports)", new { reports = reports.ToArray() }, ct))
            .Concat(await db.Query<Guid>("select securable_id from rpt.dashboards where id = any(@dashboards)", new { dashboards = dashboards.ToArray() }, ct))
            .ToList();
        if (securables.Count != reports.Count + dashboards.Count) throw new InvalidOperationException("demo: a report or dashboard has no securable");
        foreach (var sid in securables)
        {
            await ctx.BreakInheritance(sid, ct: ct);
            await ctx.Grant(sid, DemoPrincipal.Person(owner), "full_control", "سازندهٔ گزارش آن را اداره می‌کند", ct: ct);
            foreach (var reader in readers) await ctx.Grant(sid, reader, "read", reason, ct: ct);
        }
    }

    private static async Task<Guid> ReportId(DemoContext ctx, string title, CancellationToken ct) =>
        await ctx.Service<Db>().Scalar<Guid?>("select id from rpt.reports where title = @title and deleted_at is null order by created_at, id limit 1", new { title }, ct)
        ?? throw new InvalidOperationException($"demo: no report «{title}»");

    private static JsonObject Spec(string dataset, JsonObject[] dimensions, JsonObject[] measures, JsonObject? filters = null, JsonObject? timeRange = null)
    {
        var spec = new JsonObject
        {
            ["dataset"] = dataset, ["dimensions"] = new JsonArray([.. dimensions]), ["measures"] = new JsonArray([.. measures]),
        };
        if (filters is not null) spec["filters"] = filters;
        if (timeRange is not null) spec["timeRange"] = timeRange;
        return spec;
    }

    private static JsonObject Dim(string field, string? bucket = null) =>
        bucket is null ? new JsonObject { ["field"] = field } : new JsonObject { ["field"] = field, ["bucket"] = bucket };

    private static JsonObject Count(string label, JsonObject? filter = null) => Measure("count", null, label, filter);

    private static JsonObject Measure(string agg, string? field, string label, JsonObject? filter = null)
    {
        var m = new JsonObject { ["agg"] = agg, ["label"] = label };
        if (field is not null) m["field"] = field;
        if (filter is not null) m["filter"] = filter;
        return m;
    }

    private static JsonObject Is(string field, JsonNode value) => Cond(field, "eq", value);

    private static JsonObject Cond(string field, string op, JsonNode? value = null)
    {
        var c = new JsonObject { ["field"] = field, ["op"] = op };
        if (value is not null) c["value"] = value;
        return c;
    }

    private static JsonObject All(params JsonObject[] conditions) => new() { ["all"] = new JsonArray([.. conditions]) };

    private static JsonObject Any(params JsonObject[] conditions) => new() { ["any"] = new JsonArray([.. conditions]) };

    private static JsonObject Visual(string type, string? measure = null) =>
        measure is null ? new JsonObject { ["type"] = type } : new JsonObject { ["type"] = type, ["measure"] = measure };

    private static JsonObject Widget(string type, Guid reportId, int span, string title) =>
        new() { ["type"] = type, ["reportId"] = reportId.ToString(), ["span"] = span, ["title"] = title };
}

file static class JsonObjectExtensions
{
    /// <summary>The object with one more property (for building a widget in one expression).</summary>
    public static JsonObject With(this JsonObject o, string key, JsonNode? value)
    {
        o[key] = value;
        return o;
    }
}
