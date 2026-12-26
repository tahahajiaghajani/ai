namespace Raval.Core.Access;

/// <summary>
/// Granular permissions (SharePoint "base permissions" + Project Web App "global permissions").
/// Permission levels are named sets of these bits; role assignments give a level to a principal on a securable,
/// with allow or deny (deny wins). Bits never change meaning: add new ones at unused positions.
/// </summary>
[Flags]
public enum Perm : long
{
    None = 0,

    // ---- object permissions (workspace, form/list, process, library, folder, item, report, dashboard)
    BrowseStructure = 1L << 0,   // see that the object exists, open it
    ViewItems = 1L << 1,         // read records, documents, instances
    AddItems = 1L << 2,          // submit forms, upload documents
    EditItems = 1L << 3,
    DeleteItems = 1L << 4,
    ApproveItems = 1L << 5,      // approve drafts / content approval
    ViewVersions = 1L << 6,
    DeleteVersions = 1L << 7,
    ExportData = 1L << 8,        // download, export to Excel, print
    ViewSensitive = 1L << 9,     // see fields marked sensitive unmasked
    Comment = 1L << 10,
    ShareItems = 1L << 11,       // give item-level access (only levels the person holds)
    ManageLists = 1L << 12,      // design forms, lists, libraries, views
    ManagePermissions = 1L << 13,
    ManageWorkspace = 1L << 14,
    StartProcess = 1L << 15,
    DesignProcess = 1L << 16,    // model, publish, version processes and decision tables
    MonitorInstances = 1L << 17, // see every instance of a process
    ManageInstances = 1L << 18,  // cancel, suspend, reassign, retry, migrate
    ViewReports = 1L << 19,
    ManageReports = 1L << 20,
    UseAi = 1L << 21,            // ask the AI about this object's content
    ViewAudit = 1L << 22,        // the object's own audit trail

    // ---- global permissions (granted on the system root)
    ManageUsers = 1L << 40,
    ManageGroups = 1L << 41,
    ManageOrgChart = 1L << 42,
    ManageSecurity = 1L << 43,   // permission levels, policies, authentication
    ManageSystem = 1L << 44,     // settings, calendar, branding, notifications
    ManageAi = 1L << 45,         // models, runtime, quotas
    ManageQueue = 1L << 46,
    ViewAuditLog = 1L << 47,
    ManageBackups = 1L << 48,
    CreateWorkspaces = 1L << 49,
    ManageIntegrations = 1L << 50,
    ViewSystemHealth = 1L << 51,
    ManageDataRetention = 1L << 52,
    ResetPasswords = 1L << 53,
    ViewDirectory = 1L << 54,    // browse users, groups and units (pickers)
}

public static class Perms
{
    public const long ObjectMask = (1L << 40) - 1;
    public const long GlobalMask = ~ObjectMask;

    public static readonly Perm AllObject = Enum.GetValues<Perm>().Where(p => p != Perm.None && ((long)p & ObjectMask) != 0).Aggregate(Perm.None, (a, b) => a | b);
    public static readonly Perm AllGlobal = Enum.GetValues<Perm>().Where(p => ((long)p & GlobalMask) != 0).Aggregate(Perm.None, (a, b) => a | b);
    public static readonly Perm All = AllObject | AllGlobal;

    /// <summary>Management bits a system administrator keeps when separation of duties hides business data.</summary>
    public static readonly Perm AdminManagement = AllGlobal | Perm.BrowseStructure | Perm.ManagePermissions | Perm.ManageWorkspace |
                                                  Perm.ManageLists | Perm.DesignProcess | Perm.ManageReports | Perm.ViewAudit;

    public static bool Has(this Perm granted, Perm required) => (granted & required) == required;

    public sealed record Info(Perm Perm, string Code, string Name, string Group, string Description);

    /// <summary>Catalogue shown in the permission-level editor.</summary>
    public static readonly IReadOnlyList<Info> Catalog =
    [
        new(Perm.BrowseStructure, "browse", "مشاهدهٔ ساختار", "عمومی", "دیدن وجود مورد و باز کردن آن"),
        new(Perm.ViewItems, "view", "مشاهدهٔ داده‌ها", "داده‌ها", "خواندن رکوردها، اسناد و پرونده‌ها"),
        new(Perm.AddItems, "add", "افزودن", "داده‌ها", "ثبت فرم و بارگذاری سند"),
        new(Perm.EditItems, "edit", "ویرایش", "داده‌ها", "ویرایش رکورد و سند"),
        new(Perm.DeleteItems, "delete", "حذف", "داده‌ها", "حذف رکورد و سند"),
        new(Perm.ApproveItems, "approve", "تأیید محتوا", "داده‌ها", "تأیید پیش‌نویس‌ها و نسخه‌ها"),
        new(Perm.ViewVersions, "versions", "مشاهدهٔ نسخه‌ها", "داده‌ها", "تاریخچه و نسخه‌های پیشین"),
        new(Perm.DeleteVersions, "delete_versions", "حذف نسخه‌ها", "داده‌ها", "حذف نسخه‌های پیشین"),
        new(Perm.ExportData, "export", "خروجی و چاپ", "داده‌ها", "دریافت فایل، خروجی اکسل و چاپ"),
        new(Perm.ViewSensitive, "sensitive", "دیدن داده‌های حساس", "داده‌ها", "دیدن فیلدهای حساس بدون ماسک"),
        new(Perm.Comment, "comment", "نظر", "همکاری", "نوشتن نظر و گفتگو"),
        new(Perm.ShareItems, "share", "اشتراک‌گذاری", "همکاری", "دادن دسترسی موردی تا سطح دسترسی خود"),
        new(Perm.ManageLists, "manage_lists", "طراحی فرم و فهرست", "طراحی", "ساخت و ویرایش فرم، فهرست، کتابخانه و نما"),
        new(Perm.ManagePermissions, "manage_permissions", "مدیریت دسترسی", "طراحی", "تعیین دسترسی و قطع/بازگرداندن وراثت"),
        new(Perm.ManageWorkspace, "manage_workspace", "مدیریت فضای کاری", "طراحی", "تنظیمات فضای کاری"),
        new(Perm.StartProcess, "start", "شروع فرایند", "فرایند", "آغاز پرونده‌ی جدید"),
        new(Perm.DesignProcess, "design_process", "طراحی فرایند", "فرایند", "مدل‌سازی، انتشار و نسخه‌بندی فرایند و جدول تصمیم"),
        new(Perm.MonitorInstances, "monitor", "نظارت بر پرونده‌ها", "فرایند", "دیدن همهٔ پرونده‌های فرایند"),
        new(Perm.ManageInstances, "manage_instances", "مدیریت پرونده‌ها", "فرایند", "لغو، تعلیق، ارجاع دوباره و تلاش دوباره"),
        new(Perm.ViewReports, "reports", "مشاهدهٔ گزارش", "گزارش", "دیدن گزارش‌ها و داشبوردها"),
        new(Perm.ManageReports, "manage_reports", "ساخت گزارش", "گزارش", "ساخت و ویرایش گزارش و داشبورد"),
        new(Perm.UseAi, "ai", "استفاده از هوش مصنوعی", "هوش مصنوعی", "پرسش از اسناد و داده‌ها"),
        new(Perm.ViewAudit, "audit", "مشاهدهٔ ممیزی مورد", "امنیت", "رویدادهای ممیزی همین مورد"),
        new(Perm.ManageUsers, "manage_users", "مدیریت کاربران", "سامانه", "افزودن، غیرفعال‌سازی و ویرایش کاربران"),
        new(Perm.ManageGroups, "manage_groups", "مدیریت گروه‌ها", "سامانه", "گروه‌ها و عضویت‌ها"),
        new(Perm.ManageOrgChart, "manage_org", "مدیریت چارت سازمانی", "سامانه", "واحدها، سمت‌ها و مدیران"),
        new(Perm.ManageSecurity, "manage_security", "مدیریت امنیت", "سامانه", "سطوح دسترسی، سیاست‌ها و احراز هویت"),
        new(Perm.ManageSystem, "manage_system", "تنظیمات سامانه", "سامانه", "تنظیمات عمومی، تقویم و اعلان‌ها"),
        new(Perm.ManageAi, "manage_ai", "مدیریت هوش مصنوعی", "سامانه", "مدل‌ها، موتور اجرا و سهمیه‌ها"),
        new(Perm.ManageQueue, "manage_queue", "مدیریت صف", "سامانه", "صف کارها، توقف و اجرای دوباره"),
        new(Perm.ViewAuditLog, "audit_log", "مشاهدهٔ رویدادنگار", "سامانه", "همهٔ رویدادهای ممیزی"),
        new(Perm.ManageBackups, "backups", "پشتیبان‌گیری", "سامانه", "پشتیبان و بازیابی"),
        new(Perm.CreateWorkspaces, "create_workspaces", "ساخت فضای کاری", "سامانه", "ساخت فضای کاری جدید"),
        new(Perm.ManageIntegrations, "integrations", "یکپارچه‌سازی", "سامانه", "اتصال‌ها، توکن‌های API و وب‌هوک‌ها"),
        new(Perm.ViewSystemHealth, "health", "سلامت سامانه", "سامانه", "پایش سخت‌افزار، صف و سرویس‌ها"),
        new(Perm.ManageDataRetention, "retention", "نگهداشت داده", "سامانه", "بایگانی و پاک‌سازی"),
        new(Perm.ResetPasswords, "reset_passwords", "بازنشانی گذرواژه", "سامانه", "بازنشانی گذرواژه و باز کردن قفل حساب"),
        new(Perm.ViewDirectory, "directory", "مشاهدهٔ کاربران", "سامانه", "جستجوی کاربران، گروه‌ها و واحدها"),
    ];

    public static IEnumerable<string> Codes(Perm p) => Catalog.Where(i => p.Has(i.Perm)).Select(i => i.Code);

    public static Perm FromCodes(IEnumerable<string> codes)
    {
        var map = Catalog.ToDictionary(i => i.Code, i => i.Perm);
        return codes.Aggregate(Perm.None, (a, c) => map.TryGetValue(c, out var p) ? a | p : a);
    }
}

/// <summary>Built-in permission levels (seeded; an admin may add custom ones, not edit these).</summary>
public static class BuiltinLevels
{
    public sealed record Level(Guid Id, string Code, string Name, string Description, Perm Perms, string Scope, int Sort);

    private static Guid G(int n) => new($"00000000-0000-0000-0001-{n:D12}");

    private const Perm Read = Perm.BrowseStructure | Perm.ViewItems | Perm.ViewVersions | Perm.ViewReports | Perm.UseAi | Perm.Comment | Perm.ExportData;
    private const Perm Contribute = Read | Perm.AddItems | Perm.EditItems | Perm.DeleteItems | Perm.StartProcess;

    public static readonly Level FullControl = new(G(1), "full_control", "کنترل کامل", "همهٔ دسترسی‌های مورد", Perms.AllObject, "object", 10);
    public static readonly Level Design = new(G(2), "design", "طراحی", "طراحی فرم، فرایند، گزارش و ویرایش داده‌ها",
        Contribute | Perm.ApproveItems | Perm.DeleteVersions | Perm.ManageLists | Perm.DesignProcess | Perm.MonitorInstances | Perm.ManageReports | Perm.ShareItems, "object", 20);
    public static readonly Level Edit = new(G(3), "edit", "ویرایش", "افزودن، ویرایش و حذف داده و نماها", Contribute | Perm.ManageLists | Perm.ShareItems, "object", 30);
    public static readonly Level Approve = new(G(4), "approve", "تأیید", "مشارکت به‌علاوهٔ تأیید و نظارت", Contribute | Perm.ApproveItems | Perm.MonitorInstances, "object", 40);
    public static readonly Level ContributeLevel = new(G(5), "contribute", "مشارکت", "مشاهده، افزودن، ویرایش و حذف داده", Contribute, "object", 50);
    public static readonly Level ReadLevel = new(G(6), "read", "خواندن", "مشاهده و دریافت", Read, "object", 60);
    public static readonly Level Submit = new(G(7), "submit", "ثبت و شروع", "ثبت فرم و شروع فرایند (فقط موارد خود)", Perm.BrowseStructure | Perm.AddItems | Perm.StartProcess | Perm.Comment | Perm.UseAi, "object", 70);
    public static readonly Level ViewOnly = new(G(8), "view_only", "فقط مشاهده", "مشاهده بدون دریافت و خروجی", Perm.BrowseStructure | Perm.ViewItems | Perm.ViewReports, "object", 80);
    public static readonly Level Monitor = new(G(9), "monitor", "ناظر", "نظارت بر پرونده‌ها و گزارش‌ها", Perm.BrowseStructure | Perm.MonitorInstances | Perm.ViewItems | Perm.ViewReports | Perm.ExportData, "object", 90);

    public static readonly Level SystemAdmin = new(G(101), "system_admin", "مدیر سامانه", "همهٔ دسترسی‌های سامانه", Perms.AllGlobal, "global", 110);
    public static readonly Level SecurityAdmin = new(G(102), "security_admin", "مدیر امنیت", "کاربران، گروه‌ها، چارت و سیاست‌های امنیتی (بدون دسترسی به داده‌های کسب‌وکار)",
        Perm.ManageUsers | Perm.ManageGroups | Perm.ManageOrgChart | Perm.ManageSecurity | Perm.ViewAuditLog | Perm.ResetPasswords | Perm.ViewDirectory, "global", 120);
    public static readonly Level Auditor = new(G(103), "auditor", "ممیز", "رویدادنگار و سلامت سامانه، فقط خواندنی", Perm.ViewAuditLog | Perm.ViewSystemHealth | Perm.ViewDirectory, "global", 130);
    public static readonly Level AiAdmin = new(G(104), "ai_admin", "مدیر هوش مصنوعی", "مدل‌ها، صف و پایش منابع", Perm.ManageAi | Perm.ManageQueue | Perm.ViewSystemHealth | Perm.ViewDirectory, "global", 140);
    public static readonly Level Operator = new(G(105), "operator", "راهبر فنی", "صف، پشتیبان‌گیری و سلامت سامانه", Perm.ManageQueue | Perm.ManageBackups | Perm.ViewSystemHealth | Perm.ManageDataRetention, "global", 150);
    public static readonly Level HelpDesk = new(G(106), "help_desk", "پشتیبان کاربران", "بازنشانی گذرواژه و باز کردن قفل حساب", Perm.ResetPasswords | Perm.ViewDirectory, "global", 160);
    public static readonly Level WorkspaceCreator = new(G(107), "workspace_creator", "سازندهٔ فضای کاری", "ساخت فضای کاری جدید", Perm.CreateWorkspaces | Perm.ViewDirectory, "global", 170);
    public static readonly Level Member = new(G(108), "member", "کاربر سازمان", "جستجوی همکاران در انتخابگرها", Perm.ViewDirectory, "global", 180);

    public static readonly IReadOnlyList<Level> All =
        [FullControl, Design, Edit, Approve, ContributeLevel, ReadLevel, Submit, ViewOnly, Monitor,
         SystemAdmin, SecurityAdmin, Auditor, AiAdmin, Operator, HelpDesk, WorkspaceCreator, Member];
}

public static class WellKnown
{
    /// <summary>The system root securable: global permissions and the top of every inheritance chain.</summary>
    public static readonly Guid SystemSecurable = new("00000000-0000-0000-0000-000000000001");
}
