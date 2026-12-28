namespace Raval.Modules.Demo;

/// <summary>
/// The organisation of the demo (docs/spec/DEMO.md §4.3) as data: «بانک نمونه», its units with their managers, its people,
/// business roles with their holders and groups with their members. <see cref="DemoSeeder"/> builds it through the identity
/// services; the workspaces (<see cref="IDemoWorkspace"/>) and the scenario tests name its entries by key
/// (<see cref="DemoContext.User"/>, <see cref="DemoContext.Unit"/>, <see cref="DemoContext.Role"/>,
/// <see cref="DemoContext.Group"/>). Every name is fictional.
/// </summary>
public static class DemoDirectory
{
    /// <summary>The key of the root unit (the seeded «سازمان», renamed «بانک نمونه»; its code stays ROOT).</summary>
    public const string RootKey = "root";
    public const string OrganisationName = "بانک نمونه";
    /// <summary>Where every demo person's mail goes: <c>&lt;username&gt;@bank.example</c>.</summary>
    public const string MailDomain = "bank.example";

    /// <param name="Key">The unit's code (also the key the workspaces use).</param>
    /// <param name="Parent">The parent unit's key (<see cref="RootKey"/> for the top units).</param>
    /// <param name="Manager">The manager's username.</param>
    public sealed record UnitDef(string Key, string Name, string Parent, string Manager);

    /// <param name="Unit">The unit's key the person sits in.</param>
    /// <param name="Former">A former employee (left, cleared or being cleared): kept as a disabled account and not a demo
    /// account; the HR clearance cases (§4.7) are about them.</param>
    public sealed record PersonDef(string Username, string Name, string Title, string Unit, string Mobile, string EmployeeNo, bool Former = false)
    {
        public string Email => $"{Username}@{MailDomain}";
    }

    /// <param name="Holders">Usernames; each holds the role in their own unit.</param>
    public sealed record RoleDef(string Code, string Name, string Description, IReadOnlyList<string> Holders);

    /// <param name="Key">The group's key in code (groups have names only; the key maps to <see cref="Name"/>).</param>
    public sealed record GroupDef(string Key, string Name, string Description, IReadOnlyList<string> Members);

    public static readonly IReadOnlyList<UnitDef> Units =
    [
        new("hr", "معاونت سرمایهٔ انسانی و پشتیبانی", RootKey, "hr.deputy"),
        new("hr-personnel", "ادارهٔ امور کارکنان", "hr", "hr.head"),
        new("hr-training", "ادارهٔ آموزش و توسعه", "hr", "hr.training"),
        new("it", "معاونت فناوری اطلاعات", RootKey, "it.deputy"),
        new("it-pmo", "دفتر مدیریت پروژه‌ها", "it", "pmo.head"),
        new("it-dev", "ادارهٔ توسعهٔ نرم‌افزار", "it", "dev.head"),
        new("it-infra", "ادارهٔ زیرساخت و شبکه", "it", "infra.head"),
        new("fin", "معاونت مالی", RootKey, "fin.deputy"),
        new("fin-acc", "ادارهٔ حسابداری", "fin", "fin.acc"),
        new("fin-treasury", "ادارهٔ خزانه‌داری", "fin", "fin.treasury"),
        new("sec", "ادارهٔ دبیرخانه و اسناد", RootKey, "sec.head"),
        new("legal", "ادارهٔ حقوقی و قراردادها", RootKey, "legal.head"),
    ];

    /// <summary>The root unit's manager.</summary>
    public const string RootManager = "ceo";

    public static readonly IReadOnlyList<PersonDef> People =
    [
        new(DemoSeeder.AdminUsername, "مدیر سامانه", "راهبر سامانه", RootKey, "09121000100", "1000"),
        new("ceo", "دکتر کامران رستگار", "مدیرعامل", RootKey, "09121000101", "1001"),
        new("hr.deputy", "مریم احمدی", "معاون سرمایهٔ انسانی", "hr", "09121000102", "1002"),
        new("hr.head", "رضا کریمی", "رئیس امور کارکنان", "hr-personnel", "09121000103", "1003"),
        new("hr.expert", "زهرا موسوی", "کارشناس امور کارکنان", "hr-personnel", "09121000104", "1004"),
        new("hr.training", "سارا نوری", "رئیس آموزش و توسعه", "hr-training", "09121000105", "1005"),
        new("it.deputy", "حمید صادقی", "معاون فناوری اطلاعات", "it", "09121000106", "1006"),
        new("pmo.head", "نرگس جعفری", "رئیس دفتر مدیریت پروژه‌ها", "it-pmo", "09121000107", "1007"),
        new("pm.hosseini", "امیر حسینی", "مدیر پروژه", "it-pmo", "09121000108", "1008"),
        new("pm.mohammadi", "لیلا محمدی", "مدیر پروژه", "it-pmo", "09121000109", "1009"),
        new("dev.head", "بهزاد کاظمی", "رئیس توسعهٔ نرم‌افزار", "it-dev", "09121000110", "1010"),
        new("dev.ghasemi", "محمد قاسمی", "کارشناس ارشد نرم‌افزار", "it-dev", "09121000111", "1011"),
        new("infra.head", "فاطمه رحیمی", "رئیس زیرساخت و شبکه", "it-infra", "09121000112", "1012"),
        new("fin.deputy", "بهرام اکبری", "معاون مالی", "fin", "09121000113", "1013"),
        new("fin.acc", "الهام شریفی", "رئیس حسابداری", "fin-acc", "09121000114", "1014"),
        new("fin.treasury", "جواد یزدانی", "خزانه‌دار", "fin-treasury", "09121000115", "1015"),
        new("sec.head", "نیلوفر فرهادی", "رئیس دبیرخانه و اسناد", "sec", "09121000116", "1016"),
        new("sec.archive", "کیوان فتحی", "مسئول بایگانی", "sec", "09121000117", "1017"),
        new("legal.head", "شیرین صالحی", "رئیس حقوقی و قراردادها", "legal", "09121000118", "1018"),
        // former employees: the subjects of the sample clearance cases (HR), disabled once cleared
        new("ali.rezaei", "علی رضایی", "کارشناس شبکه", "it-infra", "09121000150", "0950", Former: true),
        new("mina.sadri", "مینا صدری", "کارشناس حسابداری", "fin-acc", "09121000151", "0951", Former: true),
        new("negin.soltani", "نگین سلطانی", "کارشناس آموزش", "hr-training", "09121000152", "0952", Former: true),
    ];

    public static readonly IReadOnlyList<RoleDef> Roles =
    [
        new("hr-expert", "کارشناس منابع انسانی", "ثبت مرخصی، جذب و تسویه‌حساب کارکنان", ["hr.expert"]),
        new("training-expert", "کارشناس آموزش", "برنامه‌ریزی دوره‌های آموزشی", ["hr.training"]),
        new("project-manager", "مدیر پروژه", "مدیریت پروژه‌ها و صورتحساب پیمانکاران", ["pm.hosseini", "pm.mohammadi"]),
        new("pmo-manager", "مدیر دفتر پروژه‌ها", "کنترل پروژه‌ها و منشورها", ["pmo.head"]),
        new("accountant", "کارشناس مالی", "ثبت اسناد مالی و تسویهٔ مالی", ["fin.acc"]),
        new("treasurer", "خزانه‌دار", "پرداخت‌ها", ["fin.treasury"]),
        new("secretariat", "مسئول دبیرخانه", "ثبت نامه‌ها و انتشار اسناد", ["sec.head"]),
        new("archivist", "مسئول بایگانی", "امانت و بایگانی اسناد", ["sec.archive"]),
        new("legal-expert", "کارشناس حقوقی", "بررسی قراردادها و اسناد محرمانه", ["legal.head"]),
        new("it-support", "مسئول تجهیزات و دسترسی‌ها", "تحویل تجهیزات و حساب‌های کاربری", ["infra.head"]),
    ];

    public static readonly IReadOnlyList<GroupDef> Groups =
    [
        new("managers", "مدیران", "مدیرعامل و مدیران همهٔ واحدها",
            ["ceo", .. Units.Select(u => u.Manager)]),
        new("hr-team", "تیم سرمایهٔ انسانی", "کارکنان معاونت سرمایهٔ انسانی", ["hr.deputy", "hr.head", "hr.expert", "hr.training"]),
        new("recruitment-committee", "کمیتهٔ جذب", "بررسی درخواست‌های جذب نیرو", ["hr.deputy", "hr.head", "it.deputy"]),
        new("pmo-team", "تیم مدیریت پروژه", "دفتر مدیریت پروژه‌ها", ["pmo.head", "pm.hosseini", "pm.mohammadi"]),
        new("ccb", "کمیتهٔ کنترل تغییرات", "تصمیم دربارهٔ درخواست‌های تغییر پروژه‌ها", ["it.deputy", "pmo.head", "dev.head"]),
        new("risk-committee", "کمیتهٔ ریسک", "تصمیم دربارهٔ ریسک‌های بالای پروژه‌ها", ["it.deputy", "pmo.head", "fin.deputy", "legal.head"]),
        new("finance-team", "تیم مالی", "کارکنان معاونت مالی", ["fin.deputy", "fin.acc", "fin.treasury"]),
        new("doc-reviewers", "بازبینان اسناد", "بازبینی کیفی آیین‌نامه‌ها و دستورالعمل‌ها", ["legal.head", "hr.head", "dev.head"]),
        new("secretariat-team", "دبیرخانه", "دبیرخانه و بایگانی", ["sec.head", "sec.archive"]),
    ];

    /// <summary>A person by username (throws for an unknown one).</summary>
    public static PersonDef Person(string username) =>
        People.FirstOrDefault(p => p.Username == username) ?? throw new InvalidOperationException($"demo: no person «{username}» in the directory");

    /// <summary>The demo accounts: every person but the former employees.</summary>
    public static IEnumerable<PersonDef> Accounts => People.Where(p => !p.Former);

    /// <summary>The username of a unit's manager (<see cref="RootManager"/> for the root).</summary>
    public static string ManagerOf(string unitKey) =>
        unitKey == RootKey ? RootManager
        : Units.FirstOrDefault(u => u.Key == unitKey)?.Manager ?? throw new InvalidOperationException($"demo: no unit «{unitKey}» in the directory");
}
