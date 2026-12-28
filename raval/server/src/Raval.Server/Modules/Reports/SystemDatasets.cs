using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Conditions;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Documents;

namespace Raval.Modules.Reports;

/// <summary>
/// Built-in datasets: process instances, tasks and the activity log (row security = the process module's rule:
/// monitor permission on the process and its row filters, monitoring granted on a case's own ACL, or participation
/// in the case), documents (the documents module's own read scope, DocAccess.Scope: library rows and row filters,
/// folder/document ACLs and their row filters, and the version each person reads — the current draft only for editors,
/// approvers and its author, whose status, file and time the others do not see), users (directory permission, contact
/// fields sensitive), audit log (auditors) and AI usage (AI administrators).
/// </summary>
public static partial class SystemDatasets
{
    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_\\-]{0,63}$")] public static partial Regex SafeKeyRegex();
    public static bool SafeKey(string? key) => key is not null && SafeKeyRegex().IsMatch(key);
    public static string Lit(string key) => "'" + key.Replace("'", "''") + "'";

    // ------------------------------------------------------------------------------------------ field helpers
    internal static FieldDef Text(string key, string label, string sql, string[]? syn = null, bool hc = false, bool dim = true, string? stage = null) =>
        new() { Key = key, Label = label, Type = FieldType.Text, Sql = sql, Kind = FieldKind.Text, Synonyms = syn ?? [], HighCardinality = hc, Dimension = dim, StageSql = stage };

    internal static FieldDef Num(string key, string label, string sql, string format, string? unit = null, string[]? syn = null, bool dim = false) =>
        new() { Key = key, Label = label, Type = FieldType.Number, Sql = sql, Kind = FieldKind.Number, Measure = true, Dimension = dim, Format = format, Unit = unit, Synonyms = syn ?? [] };

    internal static FieldDef Date(string key, string label, string sql, string[]? syn = null) =>
        new() { Key = key, Label = label, Type = FieldType.Date, Sql = sql, Kind = FieldKind.Date, Synonyms = syn ?? [], Format = "date" };

    internal static FieldDef Bool(string key, string label, string sql, string[]? syn = null) =>
        new() { Key = key, Label = label, Type = FieldType.Bool, Sql = sql, Kind = FieldKind.Bool, Synonyms = syn ?? [] };

    internal static FieldDef Select(string key, string label, string sql, OptionDef[] options, string[]? syn = null) =>
        new() { Key = key, Label = label, Type = FieldType.Select, Sql = sql, Kind = FieldKind.Text, Options = options, Synonyms = syn ?? [] };

    internal static FieldDef Ref(FieldType type, string key, string label, string sql, string[]? syn = null) =>
        new() { Key = key, Label = label, Type = type, Sql = sql, Kind = FieldKind.Uuid, Synonyms = syn ?? [] };

    private static OptionDef[] O(params (string V, string L)[] o) => o.Select(x => new OptionDef(x.V, x.L)).ToArray();

    public static readonly OptionDef[] InstanceStatus = O(("active", "در جریان"), ("suspended", "معلق"), ("completed", "پایان‌یافته"), ("cancelled", "لغوشده"), ("failed", "ناموفق"));
    public static readonly OptionDef[] SlaStatus = O(("on_track", "در مسیر"), ("at_risk", "در خطر"), ("breached", "نقض‌شده"));
    public static readonly OptionDef[] TaskStatus = O(("open", "باز"), ("completed", "انجام‌شده"), ("cancelled", "لغوشده"));
    public static readonly OptionDef[] TaskKind = O(("user", "کاربری"), ("approval", "تأیید"), ("manual", "دستی"));
    public static readonly OptionDef[] Outcomes = O(("approve", "تأیید"), ("approved", "تأیید"), ("reject", "رد"), ("rejected", "رد"), ("return", "برگشت"),
        ("returned", "برگشت"), ("forward", "ارجاع"), ("done", "انجام"), ("complete", "انجام"), ("cancel", "لغو"));
    public static readonly OptionDef[] NodeTypes = O(("userTask", "کار کاربری"), ("serviceTask", "کار سرویس"), ("scriptTask", "اسکریپت"),
        ("businessRuleTask", "قاعدهٔ تصمیم"), ("sendTask", "ارسال"), ("receiveTask", "دریافت"), ("manualTask", "کار دستی"), ("startEvent", "شروع"),
        ("endEvent", "پایان"), ("exclusiveGateway", "درگاه انحصاری"), ("parallelGateway", "درگاه موازی"), ("inclusiveGateway", "درگاه فراگیر"),
        ("eventBasedGateway", "درگاه رویدادی"), ("intermediateCatchEvent", "رویداد میانی (انتظار)"), ("intermediateThrowEvent", "رویداد میانی (ارسال)"),
        ("boundaryEvent", "رویداد مرزی"), ("subProcess", "زیرفرایند"), ("callActivity", "فراخوانی فرایند"));
    public static readonly OptionDef[] DocStatus = O(("draft", "پیش‌نویس"), ("pending_approval", "در انتظار تأیید"), ("published", "منتشرشده"));
    public static readonly OptionDef[] IndexStatus = O(("pending", "در صف"), ("indexing", "در حال نمایه‌سازی"), ("indexed", "نمایه‌شده"), ("failed", "ناموفق"), ("skipped", "ردشده"));
    public static readonly OptionDef[] FileKinds = O(("pdf", "PDF"), ("word", "Word"), ("excel", "Excel"), ("powerpoint", "PowerPoint"), ("image", "تصویر"), ("text", "متن"), ("other", "سایر"));
    public static readonly OptionDef[] UserStatus = O(("active", "فعال"), ("disabled", "غیرفعال"));
    public static readonly OptionDef[] UserSource = O(("local", "محلی"), ("ldap", "دامنه (AD)"));
    public static readonly OptionDef[] AiStatus = O(("ok", "موفق"), ("error", "خطا"), ("rejected", "ردشده"), ("cancelled", "لغوشده"), ("timeout", "پایان مهلت"));
    public static readonly OptionDef[] AiPriorities = O(("interactive", "تعاملی"), ("standard", "عادی"), ("background", "پس‌زمینه"), ("bulk", "انبوه"),
        ("Interactive", "تعاملی"), ("Standard", "عادی"), ("Background", "پس‌زمینه"), ("Bulk", "انبوه"));

    private const string Hours = "hours";

    /// <summary>Where in its case a step comes, 0 at the start to 1 at the end (now, while it runs): the stage of process steps.
    /// Relative, so a short rejected case's end does not come before a long approved one's last approval.</summary>
    private static string CaseShare(string at) =>
        $"coalesce(extract(epoch from ({at} - i.started_at)) / nullif(extract(epoch from (coalesce(i.ended_at, now()) - i.started_at)), 0), 0)";

    // ------------------------------------------------------------------------------------------ datasets
    public static IReadOnlyList<DatasetDef> All { get; } = Build();

    private static List<DatasetDef> Build() =>
    [
        new()
        {
            Key = "instances", Label = "پرونده‌های فرایند", Noun = "پرونده", Group = "process",
            Description = "هر پرونده (نمونهٔ اجرای فرایند) یک ردیف است.",
            Synonyms = ["پرونده", "پرونده فرایند", "نمونه فرایند", "نمونه", "درخواست", "کیس", "فرایند", "فرآیند"],
            From = "bpm.instances i join bpm.processes p on p.id = i.process_id and p.deleted_at is null",
            DefaultTime = "startedAt", MeField = "initiator", UnitField = "orgUnit", DefaultMeasureField = "durationHours",
            ListFields = ["number", "title", "process", "status", "initiator", "startedAt", "dueAt", "overdue"],
            ScopeOf = (sc, _, ct) => sc.Memo("process-scope", () => ProcessScope(sc, ct)),
            Fields =
            [
                Ref(FieldType.Process, "process", "فرایند", "i.process_id", ["فرآیند", "نوع فرایند", "نوع پرونده"]),
                Select("status", "وضعیت", "i.status", InstanceStatus, ["وضعیت پرونده"]),
                Select("slaStatus", "وضعیت موعد", "i.sla_status", SlaStatus, ["وضعیت sla", "sla"]),
                Ref(FieldType.User, "initiator", "آغازکننده", "i.initiator_id", ["آغازگر", "شروع کننده", "درخواست دهنده", "متقاضی", "ایجاد کننده"]),
                Ref(FieldType.Unit, "orgUnit", "واحد", "i.org_unit_id", ["واحد سازمانی", "شعبه", "اداره"]),
                Date("startedAt", "تاریخ شروع", "i.started_at", ["تاریخ ایجاد", "زمان شروع", "تاریخ ثبت", "شروع"]),
                Date("endedAt", "تاریخ پایان", "i.ended_at", ["تاریخ اتمام", "زمان پایان", "پایان"]),
                Date("dueAt", "موعد", "i.due_at", ["سررسید", "مهلت"]),
                Num("priority", "اولویت", "i.priority::numeric", "integer", dim: true),
                Num("durationHours", "مدت پرونده", "case when i.ended_at is not null then extract(epoch from (i.ended_at - i.started_at)) / 3600.0 end", Hours, "ساعت",
                    ["مدت", "مدت رسیدگی", "زمان رسیدگی", "زمان انجام", "مدت انجام", "طول پرونده"]),
                Num("ageDays", "سن پرونده", "extract(epoch from (coalesce(i.ended_at, now()) - i.started_at)) / 86400.0", "days", "روز", ["عمر پرونده"]),
                Bool("overdue", "دارای تأخیر", "(i.due_at is not null and coalesce(i.ended_at, now()) > i.due_at)", ["معوق", "تاخیری", "عقب افتاده", "دیرکرد", "با تاخیر"]),
                Text("number", "شمارهٔ پرونده", "i.number", ["شماره"], hc: true),
                Text("title", "عنوان پرونده", "i.title", ["عنوان"], hc: true),
                Text("businessKey", "کلید کسب‌وکار", "i.business_key", hc: true),
            ],
        },
        new()
        {
            Key = "tasks", Label = "کارهای فرایند", Noun = "کار", Group = "process",
            Description = "هر کار کارتابل (مرحلهٔ انسانی یک پرونده) یک ردیف است.",
            Synonyms = ["کار", "کارها", "وظیفه", "تسک", "کارتابل", "ارجاع", "مرحله کاری"],
            From = "bpm.tasks t join bpm.instances i on i.id = t.instance_id join bpm.processes p on p.id = t.process_id and p.deleted_at is null left join iam.users au on au.id = t.assignee_id",
            DefaultTime = "createdAt", MeField = "assignee", UnitField = "assigneeUnit", DefaultMeasureField = "durationHours",
            ListFields = ["step", "process", "assignee", "status", "createdAt", "dueAt", "overdue"],
            ScopeOf = (sc, _, ct) => sc.Memo("process-scope", () => ProcessScope(sc, ct)),
            Fields =
            [
                Ref(FieldType.Process, "process", "فرایند", "t.process_id", ["فرآیند", "نوع فرایند"]),
                Text("step", "مرحله", "t.name", ["گام", "نام کار", "عنوان کار", "فعالیت", "نام مرحله"], stage: CaseShare("t.created_at")),
                Select("status", "وضعیت", "t.status", TaskStatus, ["وضعیت کار"]),
                Ref(FieldType.User, "assignee", "مسئول", "t.assignee_id", ["انجام دهنده", "کارشناس", "کاربر", "شخص", "کارمند", "همکار", "فرد", "افراد"]),
                Ref(FieldType.Unit, "assigneeUnit", "واحد مسئول", "au.org_unit_id", ["واحد", "شعبه", "واحد سازمانی", "اداره"]),
                Ref(FieldType.User, "completedBy", "انجام‌دهنده", "t.completed_by", ["تکمیل کننده", "تایید کننده"]),
                Select("outcome", "نتیجه", "t.outcome", Outcomes, ["تصمیم", "نتیجه کار"]),
                Select("kind", "نوع کار", "t.kind", TaskKind),
                Date("createdAt", "تاریخ ایجاد", "t.created_at", ["تاریخ ارجاع", "زمان ایجاد", "زمان ارجاع", "ایجاد"]),
                Date("completedAt", "تاریخ انجام", "t.completed_at", ["تاریخ تکمیل", "زمان انجام", "زمان تکمیل"]),
                Date("dueAt", "موعد", "t.due_at", ["سررسید", "مهلت"]),
                Num("durationHours", "مدت انجام", "case when t.completed_at is not null then extract(epoch from (t.completed_at - t.created_at)) / 3600.0 end", Hours, "ساعت",
                    ["مدت", "زمان انجام", "زمان رسیدگی", "مدت رسیدگی", "طول انجام", "سرعت"]),
                Num("waitHours", "زمان انتظار تا برداشتن", "case when t.claimed_at is not null then extract(epoch from (t.claimed_at - t.created_at)) / 3600.0 end", Hours, "ساعت", ["انتظار", "زمان انتظار"]),
                Num("ageHours", "سن کار باز", "case when t.status = 'open' then extract(epoch from (now() - t.created_at)) / 3600.0 end", Hours, "ساعت", ["سن کار", "عمر کار"]),
                Bool("overdue", "دارای تأخیر", "(t.due_at is not null and coalesce(t.completed_at, now()) > t.due_at)", ["معوق", "تاخیری", "عقب افتاده", "دیرکرد", "با تاخیر"]),
                Select("slaStatus", "وضعیت موعد", "t.sla_status", SlaStatus, ["وضعیت sla", "sla"]),
                Num("slaMet", "انجام به‌موقع", "case when t.due_at is null or t.completed_at is null then null when t.completed_at <= t.due_at then 1 else 0 end", "percent", null,
                    ["درصد انجام به موقع", "به موقع", "رعایت موعد", "نرخ رعایت sla", "درصد رعایت موعد"]),
                Num("priority", "اولویت", "t.priority::numeric", "integer", dim: true),
                Num("escalationLevel", "سطح تشدید", "t.escalation_level::numeric", "integer", syn: ["تشدید"], dim: true),
            ],
        },
        new()
        {
            Key = "activity", Label = "رویدادهای فرایند", Noun = "رویداد", Group = "process",
            Description = "هر گام اجراشده در پرونده‌ها (رویدادنگار موتور فرایند) یک ردیف است.",
            Synonyms = ["رویداد فرایند", "رویداد", "فعالیت", "گام", "لاگ فرایند", "تاریخچه پرونده"],
            From = "bpm.activity_log a join bpm.instances i on i.id = a.instance_id join bpm.processes p on p.id = a.process_id and p.deleted_at is null left join iam.users au on au.id = a.actor_id",
            DefaultTime = "startedAt", MeField = "actor", UnitField = "actorUnit", DefaultMeasureField = "durationHours",
            ListFields = ["node", "process", "actor", "startedAt", "endedAt", "outcome"],
            ScopeOf = (sc, _, ct) => sc.Memo("process-scope", () => ProcessScope(sc, ct)),
            Fields =
            [
                Ref(FieldType.Process, "process", "فرایند", "a.process_id", ["فرآیند"]),
                Text("node", "گام", "coalesce(a.node_name, a.node_id)", ["فعالیت", "مرحله", "نام گام"], stage: CaseShare("a.started_at")),
                Select("nodeType", "نوع گام", "a.node_type", NodeTypes),
                Ref(FieldType.User, "actor", "انجام‌دهنده", "a.actor_id", ["کاربر", "شخص", "کارمند"]),
                Ref(FieldType.Unit, "actorUnit", "واحد انجام‌دهنده", "au.org_unit_id", ["واحد", "شعبه"]),
                Date("startedAt", "زمان شروع", "a.started_at", ["تاریخ", "تاریخ شروع"]),
                Date("endedAt", "زمان پایان", "a.ended_at", ["تاریخ پایان"]),
                Num("durationHours", "مدت گام", "case when a.ended_at is not null then extract(epoch from (a.ended_at - a.started_at)) / 3600.0 end", Hours, "ساعت", ["مدت", "زمان انجام"]),
                Text("outcome", "نتیجه", "a.outcome"),
            ],
        },
        new()
        {
            Key = "documents", Label = "اسناد", Noun = "سند", Group = "document",
            Description = "هر سند کتابخانه‌ها یک ردیف است.",
            Synonyms = ["سند", "مدرک", "فایل", "مستند", "بخشنامه", "پرونده الکترونیک"],
            // the scope joins what the documents module reads with (DocAccess: l the library, ls its securable, ds the document's
            // scope securable, vis.vid the version the person reads) and vv, that version
            From = "docs.documents d",
            DefaultTime = "createdAt", MeField = "createdBy", DefaultMeasureField = "sizeMb",
            ListFields = ["name", "library", "status", "fileKind", "createdBy", "createdAt", "sizeMb"],
            ScopeOf = (sc, _, ct) => DocumentScope(sc, ct), AiScoped = true,
            Fields =
            [
                Ref(FieldType.Library, "library", "کتابخانه", "d.library_id", ["مخزن", "کتابخانه اسناد"]),
                Select("status", "وضعیت", Seen("d.status", "vv.status"), DocStatus, ["وضعیت سند"]),
                Select("fileKind", "نوع فایل", FileKindSql(Seen("d.content_type", "vv.content_type")), FileKinds, ["قالب فایل", "نوع سند"]),
                Num("sizeMb", "حجم", $"{Seen("d.size", "vv.size")} / 1048576.0", "mb", "مگابایت", ["اندازه", "حجم فایل"]),
                Date("createdAt", "تاریخ بارگذاری", "d.created_at", ["تاریخ ایجاد", "زمان بارگذاری"]),
                Date("updatedAt", "آخرین تغییر", Seen("d.updated_at", "vv.created_at"), ["تاریخ تغییر"]),
                Ref(FieldType.User, "createdBy", "بارگذاری‌کننده", "d.created_by", ["ایجاد کننده", "نویسنده"]),
                Select("indexStatus", "وضعیت نمایه", Seen("d.index_status", "vv.index_status"), IndexStatus, ["نمایه"]),
                new FieldDef
                {
                    Key = "tags", Label = "برچسب", Type = FieldType.Multi, ElementType = FieldType.Text, Sql = "d.tags", Kind = FieldKind.TextArray,
                    ArraySql = "d.tags", ArrayIsJsonb = false, Synonyms = ["برچسب ها", "تگ"],
                },
                Bool("checkedOut", "تحویل‌گرفته (در حال ویرایش)", "(d.checked_out_by is not null)", ["تحویل گرفته", "قفل"]),
                Text("name", "نام فایل", "d.name", ["نام"], hc: true),
            ],
        },
        new()
        {
            Key = "users", Label = "کاربران", Noun = "کاربر", Group = "directory",
            Description = "کاربران فعال و غیرفعال سامانه.",
            Synonyms = ["کاربر", "کارمند", "کارکنان", "پرسنل", "همکاران", "کاربران سامانه"],
            From = "iam.users u",
            DefaultTime = "createdAt", UnitField = "orgUnit",
            ListFields = ["displayName", "title", "orgUnit", "manager", "status", "lastLoginAt"],
            ScopeOf = (sc, _, ct) => GlobalScope(sc, "u.deleted_at is null", g => g.Has(Perm.ViewDirectory), g => g.Has(Perm.ManageUsers), ct),
            Fields =
            [
                Ref(FieldType.Unit, "orgUnit", "واحد", "u.org_unit_id", ["واحد سازمانی", "شعبه", "اداره"]),
                Select("status", "وضعیت", "u.status", UserStatus),
                Select("source", "نوع حساب", "u.source", UserSource, ["منبع حساب"]),
                Text("title", "سمت", "u.title", ["عنوان شغلی", "پست"]),
                Date("createdAt", "تاریخ ایجاد", "u.created_at", ["تاریخ عضویت"]),
                Date("lastLoginAt", "آخرین ورود", "u.last_login_at", ["زمان ورود"]),
                Ref(FieldType.User, "manager", "مدیر", "u.manager_id", ["مدیر مستقیم", "سرپرست"]),
                Bool("mfaEnabled", "ورود دومرحله‌ای", "u.mfa_enabled", ["دو مرحله ای", "mfa"]),
                Text("displayName", "نام", "u.display_name", ["نام کاربر"], hc: true),
                new FieldDef { Key = "email", Label = "ایمیل", Type = FieldType.Text, Sql = "u.email::text", Sensitive = true, Mask = "all", HighCardinality = true },
                new FieldDef { Key = "mobile", Label = "تلفن همراه", Type = FieldType.Text, Sql = "u.mobile", Sensitive = true, Mask = "last4", HighCardinality = true, Synonyms = ["موبایل"] },
            ],
        },
        new()
        {
            Key = "audit", Label = "رویدادنگار ممیزی", Noun = "رویداد ممیزی", Group = "admin",
            Description = "رویدادهای امنیتی و تغییرات (فقط ممیزان).",
            Synonyms = ["ممیزی", "رویدادنگار", "لاگ", "رویداد امنیتی", "گزارش ممیزی"],
            From = "core.audit_log g",
            DefaultTime = "at", MeField = "actor",
            ListFields = ["at", "actor", "action", "objectType", "workspace", "ip"],
            ScopeOf = (sc, _, ct) => GlobalScope(sc, "true", g => g.Has(Perm.ViewAuditLog), g => g.Has(Perm.ViewAuditLog), ct),
            Fields =
            [
                Date("at", "زمان", "g.at", ["تاریخ"]),
                Ref(FieldType.User, "actor", "کاربر", "g.actor_id", ["انجام دهنده", "شخص"]),
                Text("action", "عملیات", "g.action", ["رویداد", "نوع رویداد"]),
                Text("area", "حوزه", "split_part(g.action, '.', 1)", ["بخش"]),
                Text("objectType", "نوع مورد", "g.object_type"),
                Ref(FieldType.Workspace, "workspace", "فضای کاری", "g.workspace_id"),
                Text("ip", "نشانی IP", "g.ip", ["ip", "آی پی"], hc: true),
            ],
        },
        new()
        {
            Key = "aiUsage", Label = "مصرف هوش مصنوعی", Noun = "درخواست هوش مصنوعی", Group = "admin",
            Description = "هر فراخوانی مدل‌های هوش مصنوعی یک ردیف است (فقط مدیران هوش مصنوعی).",
            Synonyms = ["هوش مصنوعی", "مصرف مدل", "مصرف توکن", "توکن", "ai"],
            From = "ai.usage x",
            DefaultTime = "at", MeField = "user", DefaultMeasureField = "tokens",
            ListFields = ["at", "user", "feature", "model", "status", "tokens", "durationSeconds"],
            ScopeOf = (sc, _, ct) => GlobalScope(sc, "true", g => g.Has(Perm.ManageAi) || g.Has(Perm.ViewSystemHealth), g => g.Has(Perm.ManageAi), ct),
            Fields =
            [
                Date("at", "زمان", "x.at", ["تاریخ"]),
                Ref(FieldType.User, "user", "کاربر", "x.user_id", ["شخص"]),
                Text("feature", "قابلیت", "x.feature", ["کاربرد"]),
                Text("provider", "ارائه‌دهنده", "x.provider"),
                Text("model", "مدل", "x.model"),
                Select("priority", "اولویت", "x.priority", AiPriorities),
                Select("status", "وضعیت", "x.status", AiStatus),
                Num("queueSeconds", "زمان انتظار در صف", "x.queue_ms / 1000.0", "seconds", "ثانیه", ["انتظار", "صف"]),
                Num("durationSeconds", "مدت پاسخ", "x.duration_ms / 1000.0", "seconds", "ثانیه", ["مدت", "زمان پاسخ"]),
                Num("tokensIn", "توکن ورودی", "x.tokens_in::numeric", "integer"),
                Num("tokensOut", "توکن خروجی", "x.tokens_out::numeric", "integer"),
                Num("tokens", "توکن", "(coalesce(x.tokens_in, 0) + coalesce(x.tokens_out, 0))::numeric", "integer", syn: ["مصرف توکن", "کل توکن"]),
            ],
        },
    ];

    // ------------------------------------------------------------------------------------------ scopes
    private static async Task<Scope> GlobalScope(ScopeContext sc, string predicate, Func<Perm, bool> visible, Func<Perm, bool> sensitive, CancellationToken ct)
    {
        var g = await sc.Global(ct);
        if (!sc.IsSystem && !visible(g)) return Scope.Hidden;
        return new Scope { Predicate = predicate, ViewSensitive = sc.IsSystem || sensitive(g) };
    }

    /// <summary>
    /// The compiler of one monitor row filter (on a process securable), reading cases exactly as the process module does
    /// (ProcessQueries.InstanceColumn): case columns by name, anything else a case variable (a dotted path) by its JSON type,
    /// whatever <paramref name="filter"/> compares it with.
    /// </summary>
    public static ConditionSql InstanceRowFilter(JsonNode filter, ConditionContext ctx, DynamicParameters args, string prefix)
    {
        _ = filter; // the columns no longer depend on the rule (they did when variables compared as numbers where it named one)
        return new ConditionSql(name => ProcessQueries.InstanceColumn("i", name), ctx, args, prefix);
    }

    /// <summary>Cases that follow their process's permissions: no securable of their own, or one that still inherits.</summary>
    private const string InstanceInherits = "(i.securable_id is null or exists (select 1 from iam.securables s where s.id = i.securable_id and s.inherits))";

    /// <summary>
    /// Instances a person may see — the process module's rule (ProcessQueries.VisibleInstances): every case of the
    /// processes they monitor (or the cases their monitor row filters allow), cases with unique permissions that
    /// grant them monitoring, and cases they take part in: recorded participants (initiator, assignees, performers,
    /// CC, forwarders, delegators, commenters) and open or waiting work they may act on now — assigned to them, or
    /// still claimable as a candidate — or on behalf of someone who delegated the process to them.
    /// The predicate is over alias <c>i</c> (bpm.instances).
    /// </summary>
    public static async Task<Scope> ProcessScope(ScopeContext sc, CancellationToken ct)
    {
        if (await sc.SeesEverything(ct)) return new Scope { Predicate = sc.ContainerOnly ? InstanceInherits : "true" };
        var p = await sc.Principals(ct);
        if (p is null || !p.Active) return Scope.Hidden;
        var ps = new SqlParams("sp");
        var parts = new List<string>();
        var monitorAll = new List<Guid>();
        var ctx = await sc.Condition(ct);
        var procs = await sc.Db.Query<(Guid Id, Guid SecurableId)>("select id, securable_id from bpm.processes where deleted_at is null", ct: ct);
        var n = 0;
        foreach (var (id, sec) in procs)
        {
            var rows = await sc.Rows(sec, Perm.MonitorInstances, ct);
            if (!rows.Allowed) continue;
            if (rows.All) { monitorAll.Add(id); continue; }
            var dp = new DynamicParameters();
            var filter = string.Join(" or ", rows.Filters.Select(f => InstanceRowFilter(f, ctx, dp, $"spf{n++}_").Compile(f)));
            ps.Merge(dp);
            parts.Add($"(i.process_id = {ps.Add(id)} and {InstanceInherits} and ({filter}))");
        }
        if (monitorAll.Count > 0) parts.Insert(0, $"(i.process_id = any({ps.Add(monitorAll.ToArray())}) and {InstanceInherits})");
        // unique permissions: monitoring granted on the case's own ACL (reading it is not monitoring it)
        var acls = await sc.MonitorAcls(ct);
        if (acls.Count > 0)
            parts.Add($"(i.securable_id is not null and exists (select 1 from iam.securables s where s.id = i.securable_id and not s.inherits and s.acl_id = any({ps.Add(acls.ToArray())})))");

        var me = ps.Add(p.UserId);
        parts.Add($"exists (select 1 from bpm.participants pp where pp.instance_id = i.id and pp.user_id = {me})");
        var actors = await Actors(sc, p, ct);
        var adp = new DynamicParameters();
        var acting = ProcessQueries.ActorSql(actors, adp, "vt", prefix: "spa");
        ps.Merge(adp);
        parts.Add($"exists (select 1 from bpm.tasks vt where vt.instance_id = i.id and vt.status in ('open', 'waiting') and {acting})");
        return new Scope { Predicate = "(" + string.Join(" or ", parts) + ")", Args = ps.Values };
    }

    /// <summary>The person and the people who delegated their work to them now, each with the processes the delegation covers
    /// (same as ProcessQueries.Actors).</summary>
    private static async Task<List<ProcessQueries.ActorScope>> Actors(ScopeContext sc, PrincipalSet me, CancellationToken ct)
    {
        static ProcessQueries.ActorScope Actor(PrincipalSet p, Guid[]? processes) =>
            new(p.UserId, [.. p.Groups], p.OrgUnitId is { } u ? [u] : [], ProcessEngine.RoleKeysOf(p),
                p.Roles.Where(r => r.UnitId is null).Select(r => r.RoleId.ToString()).Distinct().ToArray(), processes);
        var list = new List<ProcessQueries.ActorScope> { Actor(me, null) };
        var delegations = await sc.Db.Query<(Guid From, JsonNode? Scope)>("""
            select d.from_user, d.scope from iam.delegations d join iam.users u on u.id = d.from_user
            where d.to_user = @me and d.revoked_at is null and d.valid_from <= now() and d.valid_to > now() and u.deleted_at is null
            """, new { me = me.UserId }, ct);
        foreach (var g in delegations.GroupBy(d => d.From))
        {
            var all = g.Any(d => d.Scope?["all"] is JsonValue a && a.TryGetValue<bool>(out var b) && b || d.Scope?["processes"] is null);
            Guid[]? processes = null;
            if (!all)
            {
                var keys = g.SelectMany(d => d.Scope?["processes"] as JsonArray ?? []).Select(x => x is JsonValue v && v.TryGetValue<string>(out var s) ? s : null)
                    .Where(s => !string.IsNullOrEmpty(s)).Distinct().ToArray();
                processes = (await sc.Db.Query<Guid>("select id from bpm.processes where key = any(@keys) or id::text = any(@keys)", new { keys }, ct)).ToArray();
            }
            list.Add(Actor(await sc.Access.Principals(g.Key, ct), processes));
        }
        return list;
    }

    /// <summary>
    /// A column of the version the person reads (DocAccess: <c>vis.vid</c>, <c>vv</c> that version): the document's own — those
    /// of its current version — when they read the current version, else the version's. The documents module lists documents
    /// so (DocumentService.List): readers of the published version do not get the draft's status, file or time.
    /// </summary>
    private static string Seen(string current, string version) => $"(case when vis.vid = d.current_version_id then {current} else {version} end)";

    private static string FileKindSql(string contentType) => $"""
        case when {contentType} ilike '%pdf%' then 'pdf'
             when {contentType} ilike '%word%' or {contentType} ilike '%msword%' then 'word'
             when {contentType} ilike '%sheet%' or {contentType} ilike '%excel%' then 'excel'
             when {contentType} ilike '%presentation%' or {contentType} ilike '%powerpoint%' then 'powerpoint'
             when {contentType} ilike 'image/%' then 'image'
             when {contentType} ilike 'text/%' then 'text' else 'other' end
        """;

    /// <summary>The version a person reads, after the documents module's joins (which define <c>vis</c>).</summary>
    private const string VisibleVersion = " left join docs.document_versions vv on vv.id = vis.vid";

    /// <summary>
    /// Documents a person may see — the documents module's own read scope (DocAccess.Scope, the SQL of its lists, counts,
    /// search and retrieval): documents under their library's ACL by the library's row access (all rows or the row filters of
    /// the granting assignments), documents under unique permissions (their own or a folder's) by that ACL and its row
    /// filters; and only when the person reads a version of it — the published one, or the current draft for those who edit
    /// or approve there and for its author. The scope brings its joins (<c>l</c> the library, <c>ls</c> its securable,
    /// <c>ds</c> the document's scope securable, <c>vis</c> the version read) and <c>vv</c>, that version. Rows that go to a
    /// model (<see cref="ScopeContext.ForAi"/>) come only from libraries whose AI is open to the person (DocAccess.AiRefusal).
    /// </summary>
    public static async Task<Scope> DocumentScope(ScopeContext sc, CancellationToken ct)
    {
        if (!sc.IsSystem && await sc.Principals(ct) is not { Active: true }) return Scope.Hidden;
        var read = await sc.Documents.Scope(sc.Who, await sc.Documents.Libraries(ct: ct), sc.ForAi, ct);
        var ps = new SqlParams("sd");
        ps.Merge(read.Args());
        return new Scope { Joins = read.Joins + VisibleVersion, Predicate = read.Where, Args = ps.Values };
    }

    public static JsonObject? AsObject(JsonNode? n) => n as JsonObject;
}
