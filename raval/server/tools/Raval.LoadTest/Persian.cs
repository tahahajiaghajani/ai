using System.Text;

namespace Raval.LoadTest;

/// <summary>Persian content for requests: people, branches, loan requests, assistant questions, regulation texts.</summary>
public static class Persian
{
    public static readonly string[] FirstNames =
    [
        "علی", "محمد", "حسین", "رضا", "مهدی", "امیر", "سعید", "حمید", "مجید", "کامران", "بهرام", "فرهاد", "داوود", "یوسف", "جواد",
        "مریم", "زهرا", "فاطمه", "سارا", "نرگس", "لیلا", "مهسا", "الهام", "شیرین", "پریسا", "نازنین", "سمیرا", "مینا", "رویا", "هانیه",
    ];

    public static readonly string[] LastNames =
    [
        "احمدی", "محمدی", "حسینی", "رضایی", "کریمی", "موسوی", "جعفری", "صادقی", "رحیمی", "نوری", "کاظمی", "قاسمی", "طاهری", "یزدانی",
        "فراهانی", "شریفی", "اکبری", "باقری", "مرادی", "هاشمی", "زمانی", "سلطانی", "عباسی", "نجفی", "فاضلی", "تهرانی", "شیرازی",
    ];

    public static readonly (string Value, string Label)[] Branches =
    [
        ("thr", "تهران مرکزی"), ("vnk", "ونک"), ("isf", "اصفهان"), ("shz", "شیراز"), ("tbz", "تبریز"), ("msh", "مشهد"),
    ];

    public static readonly (string Value, string Label)[] LoanTypes =
    [
        ("home", "مسکن"), ("car", "خودرو"), ("marriage", "ازدواج"), ("business", "کسب‌وکار"), ("qarz", "قرض‌الحسنه"),
    ];

    public static readonly string[] Purposes =
    [
        "خرید واحد مسکونی در محدودهٔ شهری و تکمیل پیش‌پرداخت",
        "تأمین سرمایهٔ در گردش واحد تولیدی کوچک",
        "خرید خودروی داخلی برای رفت‌وآمد کاری",
        "هزینه‌های درمان و جراحی اعضای خانواده",
        "تعمیر اساسی واحد مسکونی و نوسازی تأسیسات",
        "خرید تجهیزات کارگاه و ماشین‌آلات سبک",
        "هزینهٔ تحصیل فرزندان در دانشگاه",
    ];

    public static readonly string[] Questions =
    [
        "شرایط دریافت وام قرض‌الحسنهٔ ازدواج در بانک چیست و چه مدارکی لازم است؟",
        "تفاوت تسهیلات مرابحه و جعاله را با یک مثال ساده توضیح بده.",
        "برای مشتری که چک برگشتی دارد چه محدودیت‌هایی در اعطای تسهیلات وجود دارد؟",
        "یک متن کوتاه و مؤدبانه برای اطلاع‌رسانی تأخیر در بررسی پرونده به مشتری بنویس.",
        "سقف کارمزد تسهیلات مسکن در دستورالعمل‌های جاری چقدر است؟",
        "مراحل افتتاح حساب برای اتباع خارجی را خلاصه کن.",
        "چه نکاتی را باید در بررسی صورت‌های مالی یک شرکت کوچک برای اعطای اعتبار در نظر بگیرم؟",
        "نامه‌ای رسمی برای درخواست مدارک تکمیلی از متقاضی وام کسب‌وکار بنویس.",
        "اصول مبارزه با پولشویی در افتتاح حساب را به زبان ساده بگو.",
        "برای ارزیابی ریسک اعتباری مشتری حقوق‌بگیر چه شاخص‌هایی مهم است؟",
        "گزارش کوتاهی از مزایای کارتابل الکترونیک برای شعبه بنویس.",
        "ضمانت‌نامهٔ بانکی چیست و چه انواعی دارد؟",
    ];

    public static readonly string[] SearchTerms =
    [
        "قرض‌الحسنه", "ضامن", "سقف تسهیلات", "کارمزد", "مرخصی", "اقساط معوق", "پولشویی", "افتتاح حساب", "چک برگشتی", "سپرده",
        "نرخ سود", "بازپرداخت", "وثیقه", "اتباع خارجی", "ضمانت‌نامه",
    ];

    private static readonly string[] Lorem =
    [
        "بر", "اساس", "دستورالعمل", "جاری", "بانک", "مرکزی", "اعطای", "تسهیلات", "به", "مشتریان", "حقیقی", "و", "حقوقی", "با",
        "رعایت", "سقف", "مقرر", "و", "دریافت", "تضامین", "کافی", "انجام", "می‌شود", "شعبه", "موظف", "است", "مدارک", "هویتی",
        "متقاضی", "را", "بررسی", "کند", "و", "سوابق", "اعتباری", "او", "را", "از", "سامانهٔ", "سنجش", "دریافت", "نماید", "در",
        "صورت", "وجود", "چک", "برگشتی", "یا", "بدهی", "معوق", "پرونده", "به", "کمیتهٔ", "اعتباری", "ارجاع", "داده", "می‌شود",
        "نرخ", "سود", "و", "کارمزد", "مطابق", "مصوبات", "شورای", "پول", "و", "اعتبار", "تعیین", "می‌گردد", "مدت", "بازپرداخت",
        "حداکثر", "شصت", "ماه", "است", "اقساط", "به", "صورت", "ماهانه", "از", "حساب", "متقاضی", "برداشت", "می‌شود",
    ];

    public static string Name(Random r) => $"{FirstNames[r.Next(FirstNames.Length)]} {LastNames[r.Next(LastNames.Length)]}";

    public static string Words(Random r, int count)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(Lorem[r.Next(Lorem.Length)]);
            if (i % 14 == 13) sb.Append('.');
        }
        sb.Append('.');
        return sb.ToString();
    }

    /// <summary>A valid Iranian national code (check digit per the official algorithm).</summary>
    public static string NationalCode(Random r)
    {
        while (true)
        {
            var d = new int[10];
            for (var i = 0; i < 9; i++) d[i] = r.Next(10);
            if (d.Take(9).Distinct().Count() == 1) continue;
            var sum = 0;
            for (var i = 0; i < 9; i++) sum += d[i] * (10 - i);
            var rem = sum % 11;
            d[9] = rem < 2 ? rem : 11 - rem;
            return string.Concat(d);
        }
    }

    public static string Mobile(Random r) => "0912" + r.Next(1000000, 9999999).ToString("D7");

    /// <summary>Data of one loan request (the load test form).</summary>
    public static Dictionary<string, object?> LoanData(Random r)
    {
        var branch = Branches[r.Next(Branches.Length)].Value;
        var type = LoanTypes[r.Next(LoanTypes.Length)].Value;
        var amount = (long)r.Next(5, 2000) * 10_000_000L;
        return new Dictionary<string, object?>
        {
            ["fullName"] = Name(r),
            ["nationalCode"] = NationalCode(r),
            ["mobile"] = Mobile(r),
            ["branch"] = branch,
            ["loanType"] = type,
            ["amount"] = amount,
            ["term"] = r.Next(6, 61),
            ["rate"] = Math.Round(4 + r.NextDouble() * 19, 1),
            ["requestDate"] = DateTime.UtcNow.AddDays(-r.Next(0, 300)).ToString("yyyy-MM-dd"),
            ["purpose"] = Purposes[r.Next(Purposes.Length)] + " — " + Words(r, 12),
            ["hasGuarantor"] = r.Next(2) == 0,
        };
    }

    public static readonly (string Title, string Topic)[] Documents =
    [
        ("دستورالعمل اعطای تسهیلات قرض‌الحسنه", "قرض‌الحسنه"),
        ("آیین‌نامهٔ مرخصی و مأموریت کارکنان", "مرخصی"),
        ("شیوه‌نامهٔ مبارزه با پولشویی در شعب", "پولشویی"),
        ("ضوابط افتتاح حساب برای اتباع خارجی", "اتباع خارجی"),
        ("دستورالعمل وصول مطالبات و اقساط معوق", "اقساط معوق"),
        ("راهنمای صدور ضمانت‌نامه‌های بانکی", "ضمانت‌نامه"),
        ("مقررات چک و رسیدگی به چک برگشتی", "چک برگشتی"),
        ("سیاست نرخ سود سپرده‌ها و تسهیلات", "نرخ سود"),
    ];

    /// <summary>A regulation-like Persian text of about <paramref name="paragraphs"/> paragraphs with headings and articles.</summary>
    public static string Document(Random r, string title, string topic, int paragraphs)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# " + title).AppendLine();
        for (var p = 1; p <= paragraphs; p++)
        {
            if (p % 3 == 1) sb.AppendLine($"## فصل {p / 3 + 1}: مقررات {topic}").AppendLine();
            sb.Append($"مادهٔ {p}- ").Append("در خصوص ").Append(topic).Append(' ').AppendLine(Words(r, 60 + r.Next(40)));
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public static bool HasPersianLetters(string? s) => s is not null && s.Any(c => c >= '؀' && c <= 'ۿ');
}
