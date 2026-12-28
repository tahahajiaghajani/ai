using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Conditions;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>What the rule-based parser understood from a question.</summary>
public sealed class NlParse
{
    public QuerySpec? Spec { get; set; }
    public double Confidence { get; set; }
    /// <summary>Words not understood, as the person wrote them.</summary>
    public List<string> Unknown { get; } = [];
    /// <summary>What the answer left out or assumed (a confidential field mentioned, a measure word not understood).</summary>
    public List<string> Notes { get; } = [];
    /// <summary>Display labels of filter values the parser matched (field + value → label).</summary>
    public Dictionary<string, string> ValueLabels { get; } = new(StringComparer.Ordinal);
    public string? Error { get; set; }
    /// <summary>The question asks for a value of a field the person may not see: no report answers it (not even one about
    /// another field, and the question goes to no model).</summary>
    public string? Refusal { get; set; }
}

/// <summary>A dataset a question may be about: its score, the weight of its name in the question and the number of
/// question words its fields and options explain.</summary>
public sealed record DatasetMatch(DatasetDef Dataset, Scope Scope, double Score, double Name, int Evidence);

/// <summary>
/// Rule-based Persian question → <see cref="QuerySpec"/> without any model: dataset and field names (labels,
/// synonyms, plural forms), option labels and known values (units, people, processes, text values),
/// aggregations («تعداد/مجموع/میانگین/بیشترین/کمترین/میانه»), groupings («به تفکیک/بر اساس/هر/کدام»), Jalali
/// buckets («روزانه/هفتگی/ماهانه/فصلی/سالانه/روزهای هفته»), time phrases («امروز/این هفته/ماه جاری/ماه گذشته/فصل جاری/
/// امسال/پارسال/۳۰ روز اخیر/۶ ماه گذشته/خرداد ۱۴۰۵/از … تا …»), comparisons with numbers («بیشتر از ۱۰۰ میلیون تومان»),
/// top N («۱۰ تای اول/۵ شعبهٔ برتر»), sort, «من/واحد من», negation, previous-period comparison and chart words.
/// </summary>
public static partial class NlParser
{
    // ------------------------------------------------------------------------------------------ text
    [GeneratedRegex(@"(1[2-5]\d{2})\s*[/\-]\s*(\d{1,2})\s*[/\-]\s*(\d{1,2})")] private static partial Regex JalaliDate();
    [GeneratedRegex(@"(?<=\d),(?=\d{3})")] private static partial Regex Thousands();
    [GeneratedRegex(@"[^\p{L}\p{N}\s\.⟨⟩٪]")] private static partial Regex Punct();
    [GeneratedRegex(@"\s+")] private static partial Regex Spaces();
    [GeneratedRegex(@"^\d+(\.\d+)?$")] private static partial Regex Numeric();

    /// <summary>Normalised text: PersianText.Normalize plus hamza marks removed and Persian separators/percent unified.</summary>
    public static string Normalize(string s)
    {
        var n = PersianText.Normalize(s);
        var sb = new StringBuilder(n.Length);
        foreach (var ch in n)
        {
            switch (ch)
            {
                case 'ٔ' or 'ٕ' or 'ٰ' or 'ء': continue;
                case 'ؤ': sb.Append('و'); continue;
                case '٫': sb.Append('.'); continue;
                case '٬': sb.Append(','); continue;
                case '%' or '٪': sb.Append(" ٪ "); continue;
                default: sb.Append(ch); continue;
            }
        }
        return sb.ToString();
    }

    private static readonly HashSet<string> Plural = ["ها", "های", "هایی", "ی", "هاي"];

    public static string Stem(string t)
    {
        if (t.Length > 5 && t.EndsWith("هایی", StringComparison.Ordinal)) return t[..^4];
        if (t.Length > 4 && t.EndsWith("های", StringComparison.Ordinal)) return t[..^3];
        if (t.Length > 3 && t.EndsWith("ها", StringComparison.Ordinal)) return t[..^2];
        return t;
    }

    /// <summary>Stemmed tokens of a phrase (plural markers dropped), as used for matching.</summary>
    public static string[] Tokens(string text)
    {
        var t = Thousands().Replace(Normalize(text), "");
        t = Punct().Replace(t, " ");
        return Spaces().Split(t.Trim()).Select(x => x.Trim('.')).Where(x => x.Length > 0 && !Plural.Contains(x)).Select(Stem).ToArray();
    }

    // ------------------------------------------------------------------------------------------ vocabulary
    /// <summary>Restricted: the name of a sensitive field the person may not see (recognised only to say so).</summary>
    internal enum K { Dataset, Field, Option, Agg, People, Distinct, Share, DimMarker, Which, Bucket, Trend, Time, TopDesc, TopAsc, SortDesc, SortAsc, Chart, Compare, Me, MyUnit, Negation, Comparator, Number, Currency, Restricted, List, Cumulative }

    internal sealed record Phrase(string[] Stems, K Kind, object? Payload, int Priority = 0);
    internal sealed record Hit(int Start, int Len, K Kind, object? Payload, int Priority)
    {
        public int End => Start + Len;
    }

    internal sealed record AggWord(string Agg, string? CompareOp);
    internal sealed record OptionHit(FieldDef Field, string Value, string Label);
    /// <summary>A dataset's name in a question; weak when it is a generic word that is not the dataset's own noun
    /// («درخواست» of process cases, whose noun is «پرونده», while a form «درخواست وام» is named for it).</summary>
    internal sealed record DatasetName(DatasetDef Dataset, bool Weak);

    private static IEnumerable<Phrase> P(K kind, object? payload, int prio, params string[] phrases) =>
        phrases.Select(p => new Phrase(Tokens(p), kind, payload, prio)).Where(p => p.Stems.Length > 0);

    private static readonly List<Phrase> Generic = BuildGeneric();

    private static List<Phrase> BuildGeneric()
    {
        var v = new List<Phrase>();
        v.AddRange(P(K.Agg, new AggWord("count", null), 0, "تعداد", "شمار", "چه تعداد", "چند", "چندتا", "چند تا", "آمار", "شمارش"));
        v.AddRange(P(K.Agg, new AggWord("sum", null), 0, "مجموع", "جمع", "جمع کل", "کل", "حاصل جمع", "سرجمع", "جمعا", "روی هم رفته"));
        v.AddRange(P(K.Agg, new AggWord("avg", null), 0, "میانگین", "متوسط", "معدل", "به طور متوسط", "به طور میانگین", "بطور متوسط", "بطور میانگین", "به صورت میانگین"));
        v.AddRange(P(K.Agg, new AggWord("max", null), 0, "بیشترین", "بیش ترین", "بیشینه", "ماکزیمم", "بالاترین", "بزرگترین", "بزرگ ترین", "بیشتر", "بیش تر", "بیشتری", "زیادترین"));
        v.AddRange(P(K.Agg, new AggWord("max", "lte"), 0, "حداکثر"));
        v.AddRange(P(K.Agg, new AggWord("min", null), 0, "کمترین", "کم ترین", "کمینه", "مینیمم", "پایین ترین", "کوچکترین", "کوچک ترین", "کمتر", "کم تر", "کمتری"));
        v.AddRange(P(K.Agg, new AggWord("min", "gte"), 0, "حداقل", "دست کم"));
        v.AddRange(P(K.Agg, new AggWord("median", null), 0, "میانه"));
        v.AddRange(P(K.Agg, new AggWord("p90", null), 0, "صدک", "صدک 90", "صدک نود"));
        v.AddRange(P(K.Agg, new AggWord("count_distinct", null), 1, "تعداد یکتا", "تعداد متمایز", "تعداد غیر تکراری"));
        v.AddRange(P(K.People, null, 1, "چند نفر", "تعداد افراد", "تعداد نفرات", "چه کسانی", "تعداد اشخاص", "چند کاربر"));
        v.AddRange(P(K.Distinct, null, 0, "مختلف", "متفاوت", "یکتا", "متمایز", "غیر تکراری"));
        // «درصد/نرخ X»: the rate of a condition among the rows (or each group's share of the total); «سهم»: the share
        v.AddRange(P(K.Share, null, 0, "نسبت", "توزیع"));
        v.AddRange(P(K.Share, "percent", 0, "درصد", "٪"));
        v.AddRange(P(K.Share, "share", 0, "سهم"));
        v.AddRange(P(K.Share, "rate", 0, "نرخ"));
        // a running total along time («تعداد تجمعی وام‌ها به تفکیک ماه»)
        v.AddRange(P(K.Cumulative, null, 1, "تجمعی", "تجمیعی", "به صورت تجمعی", "به شکل تجمعی"));
        v.AddRange(P(K.DimMarker, null, 0, "به تفکیک", "تفکیک", "بر اساس", "براساس", "بر حسب", "برحسب", "به ازای", "به ازای هر", "هر", "در هر",
            "برای هر", "گروه بندی", "گروه بندی بر اساس", "دسته بندی", "دسته بندی بر اساس", "per", "by", "به تفکیک هر", "تفکیک شده بر اساس"));
        v.AddRange(P(K.Which, null, 0, "کدام", "کدام یک", "کدامیک", "کدوم"));
        v.AddRange(P(K.Which, "person", 1, "چه کسی", "چه کسانی", "کدام کاربر", "کدام همکار", "کدام فرد", "چه افرادی", "کدام افراد"));
        void B(string bucket, params string[] ps) => v.AddRange(P(K.Bucket, bucket, 2, ps));
        B("day", "روزانه", "روز به روز", "هر روز", "به تفکیک روز", "بر اساس روز", "در هر روز", "روز های ماه");
        B("week", "هفتگی", "هر هفته", "هفته به هفته", "به تفکیک هفته", "بر اساس هفته", "در هر هفته");
        B("jalali_month", "ماهانه", "ماهیانه", "ماه به ماه", "هر ماه", "به تفکیک ماه", "بر اساس ماه", "در هر ماه", "ماه ها");
        B("jalali_quarter", "فصلی", "هر فصل", "فصل به فصل", "به تفکیک فصل", "بر اساس فصل", "در هر فصل");
        B("jalali_year", "سالانه", "سالیانه", "هر سال", "سال به سال", "به تفکیک سال", "بر اساس سال", "در هر سال");
        B("hour", "ساعتی", "ساعت به ساعت", "هر ساعت", "به تفکیک ساعت", "بر اساس ساعت", "ساعات روز", "ساعت روز", "ساعت های روز", "در ساعات", "ساعات");
        B("weekday", "روز هفته", "روزهای هفته", "به تفکیک روز هفته", "بر اساس روز هفته", "روزهای مختلف هفته", "روز های هفته");
        B("month_of_year", "ماه های سال", "ماه سال", "به تفکیک ماه سال");
        v.AddRange(P(K.Trend, null, 0, "روند", "سیر", "تغییرات", "روند تغییرات", "در طول زمان", "طی زمان"));
        void T(string preset, params string[] ps) => v.AddRange(P(K.Time, new TimeRangeSpec { Preset = preset }, 1, ps));
        T("today", "امروز", "امروزه");
        T("yesterday", "دیروز");
        T("this_week", "این هفته", "هفته جاری", "هفته حاضر");
        T("last_week", "هفته گذشته", "هفته قبل", "هفته پیش");
        T("last_7_days", "هفته اخیر", "یک هفته اخیر", "یک هفته گذشته");
        T("this_month", "این ماه", "ماه جاری", "ماه حاضر", "ماه کنونی");
        T("last_month", "ماه گذشته", "ماه قبل", "ماه پیش");
        T("last_30_days", "ماه اخیر", "یک ماه اخیر", "یک ماه گذشته", "سی روز اخیر", "30 روز اخیر", "30 روز گذشته");
        T("this_quarter", "این فصل", "فصل جاری", "فصل حاضر");
        T("last_quarter", "فصل گذشته", "فصل قبل", "فصل پیش");
        T("this_year", "امسال", "سال جاری", "این سال", "از ابتدای سال", "از اول سال", "از اول امسال", "از ابتدای امسال", "سال کنونی");
        T("last_year", "پارسال", "سال گذشته", "سال قبل", "سال پیش");
        T("last_12_months", "سال اخیر", "یک سال اخیر", "یک سال گذشته", "12 ماه اخیر", "12 ماه گذشته", "دوازده ماه اخیر");
        T("all", "همه زمان ها", "کل دوره", "از ابتدا", "تا کنون", "تاکنون");
        v.AddRange(P(K.TopDesc, null, 1, "تای اول", "تا اول", "مورد اول", "مورد برتر", "تای برتر", "تا برتر", "اول", "برتر", "نخست", "برترین", "بهترین",
            "پرکارترین", "پر کار ترین", "پرتعدادترین", "پر تعداد ترین", "پرتکرارترین", "پر تکرار ترین", "رتبه اول", "top"));
        v.AddRange(P(K.TopAsc, null, 1, "تای آخر", "تا آخر", "مورد آخر", "آخر", "کم کارترین", "کم کار ترین", "بدترین", "کم تعداد ترین", "کمترین تعداد"));
        v.AddRange(P(K.SortDesc, null, 3, "نزولی", "از بیشترین به کمترین", "از زیاد به کم", "از بیشتر به کمتر", "به ترتیب بیشترین", "از بالا به پایین"));
        v.AddRange(P(K.SortAsc, null, 3, "صعودی", "از کمترین به بیشترین", "از کم به زیاد", "از کمتر به بیشتر", "به ترتیب کمترین", "از پایین به بالا"));
        void C(string chart, params string[] ps) => v.AddRange(P(K.Chart, chart, 2, ps));
        C("pie", "دایره ای", "دایره", "کیکی", "پای", "نمودار دایره ای", "دایره‌ای");
        C("donut", "دونات", "حلقه ای", "حلقوی", "دوناتی");
        C("bar", "میله ای", "ستونی", "میله", "ستون", "نمودار ستونی", "نمودار میله ای", "باری");
        C("hbar", "میله ای افقی", "ستونی افقی", "افقی", "نمودار افقی");
        C("stacked", "انباشته", "پشته ای", "روی هم", "ستونی انباشته");
        C("line", "خطی", "نمودار خطی", "خط");
        C("area", "سطحی", "ناحیه ای", "مساحتی");
        C("scatter", "پراکندگی", "نقطه ای", "پراکنش", "نمودار پراکندگی");
        C("bubble", "حبابی", "حباب", "نمودار حبابی");
        C("heatmap", "نقشه حرارتی", "حرارتی", "گرمایی", "هیت مپ", "نقشه گرمایی");
        C("calendar", "تقویم", "تقویمی", "تقویم حرارتی", "نقشه تقویمی");
        C("funnel", "قیفی", "قیف", "نمودار قیفی");
        C("gauge", "عقربه ای", "گیج", "درجه ای", "سرعت سنج", "کیلومتر شمار");
        C("treemap", "درختی", "نقشه درختی", "مستطیلی");
        C("sankey", "سنکی", "جریان", "جریانی", "نمودار جریان");
        C("radar", "راداری", "رادار", "عنکبوتی");
        C("map", "نقشه", "نقشه ای", "روی نقشه", "نقشه ایران", "نقشه جغرافیایی");
        C("table", "جدول", "جدولی");
        // the rows themselves, not figures about them: a list («فهرست وام‌های بالای یک میلیارد با شعبه»)
        v.AddRange(P(K.List, null, 2, "فهرست", "لیست", "ریز", "جزئیات", "اسامی"));
        C("pivot", "جدول محوری", "پیوت", "ماتریس", "جدول متقاطع");
        C("kpi", "کارت", "کارت عدد", "شاخص کلیدی");
        v.AddRange(P(K.Compare, "previous_period", 3, "مقایسه", "در مقایسه با دوره قبل", "مقایسه با دوره قبل", "نسبت به دوره قبل", "نسبت به ماه قبل",
            "مقایسه با ماه قبل", "نسبت به ماه گذشته", "مقایسه با ماه گذشته", "نسبت به هفته قبل", "نسبت به هفته گذشته", "نسبت به فصل قبل",
            "نسبت به فصل گذشته", "در مقایسه با قبل", "در مقایسه با دوره گذشته", "نسبت به دوره گذشته", "مقایسه با هفته قبل", "مقایسه با فصل قبل",
            "با ماه قبل", "با ماه گذشته", "با هفته قبل", "با هفته گذشته", "با فصل قبل", "با فصل گذشته", "با دوره قبل", "با دوره گذشته"));
        v.AddRange(P(K.Compare, "previous_year", 4, "نسبت به سال قبل", "نسبت به سال گذشته", "مقایسه با سال قبل", "مقایسه با سال گذشته", "نسبت به پارسال",
            "مقایسه با پارسال", "در مقایسه با پارسال", "در مقایسه با سال قبل", "در مقایسه با سال گذشته", "مدت مشابه سال قبل", "مشابه سال قبل",
            "مدت مشابه پارسال", "دوره مشابه سال قبل", "با سال قبل", "با سال گذشته", "با پارسال"));
        v.AddRange(P(K.Me, null, 0, "من", "خودم", "مال من", "اینجانب", "شخص من", "بنده"));
        v.AddRange(P(K.MyUnit, null, 1, "واحد من", "شعبه من", "واحد خودم", "شعبه خودم", "اداره من", "واحد ما", "شعبه ما"));
        v.AddRange(P(K.Negation, null, 0, "غیر", "بدون", "به جز", "بجز", "به غیر از", "غیر از", "منهای", "به استثنای", "جز"));
        v.AddRange(P(K.Comparator, "gt", 1, "بیشتر از", "بیش از", "بالای", "بالاتر از", "بزرگتر از", "بزرگ تر از", "فراتر از", "افزون بر", "بالا تر از", "زیادتر از"));
        v.AddRange(P(K.Comparator, "lt", 1, "کمتر از", "کم تر از", "زیر", "پایین تر از", "کوچکتر از", "کوچک تر از", "پایین تر", "کم از"));
        v.AddRange(P(K.Comparator, "between", 1, "بین", "مابین", "میان"));
        v.AddRange(P(K.Comparator, "eq", 1, "برابر", "برابر با", "مساوی", "مساوی با", "دقیقا"));
        v.AddRange(P(K.Comparator, "lte", 1, "تا سقف", "نهایتا", "حداکثر تا", "یا کمتر"));
        v.AddRange(P(K.Comparator, "gte", 1, "یا بیشتر", "به بالا", "و بیشتر"));
        v.AddRange(P(K.Currency, 10m, 2, "تومان", "تومن", "هزار تومان"));
        v.AddRange(P(K.Currency, 1m, 2, "ریال"));
        return v;
    }

    /// <summary>Extra Persian phrases of common option values (statuses, outcomes) besides their labels.</summary>
    private static readonly Dictionary<string, string[]> OptionSynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["active"] = ["فعال", "در جریان", "جاری", "باز", "در حال انجام", "در دست اقدام", "در دست بررسی", "در حال بررسی"],
        ["completed"] = ["پایان یافته", "تمام شده", "خاتمه یافته", "بسته شده", "انجام شده", "تکمیل شده", "بسته", "مختومه"],
        ["cancelled"] = ["لغو شده", "لغو", "ابطال شده", "باطل شده"],
        ["suspended"] = ["معلق", "متوقف", "متوقف شده", "تعلیق شده"],
        ["failed"] = ["ناموفق", "خطادار", "با خطا", "شکست خورده"],
        ["open"] = ["باز", "انجام نشده", "در انتظار", "جاری", "در جریان", "باقی مانده", "مانده", "در کارتابل"],
        ["on_track"] = ["در مسیر"],
        ["at_risk"] = ["در خطر", "پرخطر", "پر خطر"],
        ["breached"] = ["نقض شده", "نقض", "رد شده از موعد"],
        ["published"] = ["منتشر شده", "منتشرشده"],
        ["draft"] = ["پیش نویس"],
        ["pending_approval"] = ["در انتظار تایید"],
        ["approve"] = ["تایید شده", "تایید", "پذیرفته شده", "موافقت شده", "تصویب شده"],
        ["approved"] = ["تایید شده", "تایید", "پذیرفته شده", "موافقت شده", "تصویب شده"],
        ["reject"] = ["رد شده", "رد", "مردود", "عدم موافقت"],
        ["rejected"] = ["رد شده", "رد", "مردود", "عدم موافقت"],
        ["disabled"] = ["غیرفعال", "غیر فعال"],
    };

    /// <summary>A yes/no field whose «no» rate another field measures («درصد به‌موقع» = average of slaMet).</summary>
    private static readonly Dictionary<string, string> NegatedRate = new(StringComparer.Ordinal) { ["overdue"] = "slaMet" };

    /// <summary>Phrases that mean a boolean field is false («به‌موقع» = not overdue).</summary>
    private static readonly Dictionary<string, string[]> NegatedBool = new(StringComparer.Ordinal)
    {
        ["overdue"] = ["به موقع", "در موعد", "بدون تاخیر", "سر وقت", "سروقت"],
    };

    private static readonly HashSet<string> Stop =
    [
        "را", "رو", "از", "به", "در", "با", "که", "و", "یا", "این", "آن", "اون", "برای", "تا", "است", "هست", "بود", "شده", "شد", "اند", "کن", "کنید",
        "بده", "بدهید", "بدید", "نشان", "نمایش", "گزارش", "نمودار", "لطفا", "چقدر", "چه", "چطور", "چگونه", "ای", "یک", "هم", "مورد", "موارد",
        "داشته", "دارد", "دارند", "داشتند", "داشت", "کرده", "بوده", "میزان", "مقدار", "می", "خواهم", "میخواهم", "بیاور", "ببینم", "بگو", "بگید",
        "رسم", "بکش", "اطلاعات", "داده", "کل", "همه", "تمام", "تمامی", "کلیه", "ثبت", "شده", "اند", "بر", "مربوط", "مرتبط", "طی", "طول", "توسط",
        "چند", "آیا", "ها", "ی", "نمودار", "ارائه", "تهیه", "لیست", "فهرست", "باشد", "هستند", "بودند", "شدند", "شده‌اند", "شدن", "شود",
        "صورت", "شکل", "قالب", "کنید", "بکشید",
    ];

    // ------------------------------------------------------------------------------------------ numbers and dates
    private static readonly Dictionary<string, decimal> NumberWords = new(StringComparer.Ordinal)
    {
        ["یک"] = 1, ["یه"] = 1, ["دو"] = 2, ["سه"] = 3, ["چهار"] = 4, ["پنج"] = 5, ["شش"] = 6, ["شیش"] = 6, ["هفت"] = 7, ["هشت"] = 8,
        ["ده"] = 10, ["یازده"] = 11, ["دوازده"] = 12, ["سیزده"] = 13, ["چهارده"] = 14, ["پانزده"] = 15, ["پونزده"] = 15, ["شانزده"] = 16,
        ["هفده"] = 17, ["هجده"] = 18, ["هیجده"] = 18, ["نوزده"] = 19, ["بیست"] = 20, ["سی"] = 30, ["چهل"] = 40, ["پنجاه"] = 50, ["شصت"] = 60,
        ["هفتاد"] = 70, ["هشتاد"] = 80, ["نود"] = 90, ["صد"] = 100, ["یکصد"] = 100, ["دویست"] = 200, ["سیصد"] = 300, ["چهارصد"] = 400,
        ["پانصد"] = 500, ["ششصد"] = 600, ["هفتصد"] = 700, ["هشتصد"] = 800, ["نهصد"] = 900,
    };

    private static readonly Dictionary<string, decimal> Scales = new(StringComparer.Ordinal) { ["هزار"] = 1_000m, ["میلیون"] = 1_000_000m, ["ملیون"] = 1_000_000m, ["میلیارد"] = 1_000_000_000m, ["ملیارد"] = 1_000_000_000m };

    private static readonly string[] NineContext = ["تا", "مورد", "روز", "ماه", "هفته", "سال", "ساعت", "نفر"];

    internal sealed record Tok(string Stem, decimal? Number, int Date);

    /// <summary>Tokens with number phrases merged («دو میلیون و پانصد هزار» → 2500000, «۱۰۰ میلیون» → 100000000) and
    /// explicit Jalali dates as placeholders.</summary>
    internal static List<Tok> Lex(string question, out List<DateTime> dates)
    {
        var found = new List<DateTime>();
        var text = JalaliDate().Replace(Normalize(question), m =>
        {
            var y = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var mo = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var d = int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            if (mo is < 1 or > 12 || d < 1 || d > Jalali.DaysInMonth(y, mo)) return " ";
            found.Add(Jalali.ToUtc(y, mo, d));
            return $" ⟨{found.Count - 1}⟩ ";
        });
        dates = found;
        text = Thousands().Replace(text, "");
        text = Punct().Replace(text, " ");
        var raw = Spaces().Split(text.Trim()).Select(x => x.Trim('.')).Where(x => x.Length > 0 && !Plural.Contains(x)).ToList();
        var toks = new List<Tok>();
        for (var i = 0; i < raw.Count; i++)
        {
            var w = raw[i];
            if (w.StartsWith('⟨') && w.EndsWith('⟩') && int.TryParse(w[1..^1], out var di)) { toks.Add(new Tok(w, null, di)); continue; }
            if (ReadNumber(raw, i, out var j) is { } value)
            {
                toks.Add(new Tok(raw[i], value, -1));
                // keep the original words' positions: one token per consumed word, the first carries the value
                for (var k = i + 1; k < j; k++) toks.Add(new Tok("⟨n⟩", null, -1));
                i = j - 1;
                continue;
            }
            toks.Add(new Tok(Stem(w), null, -1));
        }
        return toks;
    }

    /// <summary>
    /// The number phrase that starts at <paramref name="i"/> of normalised words (<see cref="Normalize"/>: Latin digits, «.»
    /// for the decimal point), and the index after it (<paramref name="next"/>): digits, number words and «نیم», scales and
    /// the «و» that joins their parts — «دو میلیون و پانصد هزار» → 2500000, «۱۲٫۵ هزار میلیارد» → 12.5·10¹², «صد و بیست» → 120.
    /// Digits come at the start, after a scale or after «و»: two groups of digits are two numbers («۱۲۰ و ۵», «بین ۵۰ و ۱۰۰»),
    /// and so are a number word and digits after it («دو ۱۴۰۵»), unless a scale or «و» joins them («۲ میلیون و ۵۰۰ هزار»,
    /// «صد و ۲۰»). With <paramref name="bareScale"/> a scale may start the phrase («میلیون» → 1000000). Null when no number
    /// starts there, or when it is too large for a decimal.
    /// </summary>
    internal static decimal? ReadNumber(IReadOnlyList<string> words, int i, out int next, bool bareScale = false)
    {
        next = i;
        var start = IsNumberStart(words, i) || (bareScale && Scales.ContainsKey(words[i]));
        if (!start) return null;
        decimal total = 0, current = 0;
        decimal? lastScale = null;
        var (j, any, digits, open) = (i, false, false, true); // open: digits may come next
        try
        {
            while (j < words.Count)
            {
                var t = words[j];
                if (Numeric().IsMatch(t))
                {
                    if (!open || !decimal.TryParse(t, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d)) break;
                    current += d;
                    (any, digits, open) = (true, true, false);
                }
                else if (NumberWords.TryGetValue(t, out var nw) && (t != "سی" || any || j + 1 < words.Count)) { current += nw; (any, digits, open) = (true, false, false); }
                // «نه» is nine after «و» in a number («نود و نه») or before a counted word («نه روز»), else «no»
                else if (t == "نه" && ((any && words[j - 1] == "و") || (j + 1 < words.Count && NineContext.Contains(words[j + 1]))))
                { current += 9; (any, digits, open) = (true, false, false); }
                else if (t == "نیم" && any) { current += 0.5m; open = false; }
                else if (Scales.TryGetValue(t, out var sc) && (any || bareScale && j == i))
                {
                    // «هزار میلیارد»: a larger scale right after a smaller one scales all before it
                    if (current == 0 && lastScale is { } ls && sc > ls) total *= sc;
                    else total += (current == 0 ? 1 : current) * sc;
                    (current, lastScale, any, digits, open) = (0, sc, true, false, true);
                }
                else if (t == "و" && any && j + 1 < words.Count
                         && (Numeric().IsMatch(words[j + 1]) ? !digits : NumberWords.ContainsKey(words[j + 1]) || words[j + 1] is "نیم" or "نه")) open = true;
                else break;
                j++;
            }
            if (!any) return null;
            next = j;
            return total + current;
        }
        catch (OverflowException) { return null; }
    }

    private static bool IsNumberStart(IReadOnlyList<string> raw, int i)
    {
        var t = raw[i];
        if (Numeric().IsMatch(t)) return true;
        if (NumberWords.ContainsKey(t)) return t != "یک" || (i + 1 < raw.Count && (Scales.ContainsKey(raw[i + 1]) || NineContext.Contains(raw[i + 1]) || raw[i + 1] == "و"));
        return t == "نه" && i + 1 < raw.Count && NineContext.Contains(raw[i + 1]);
    }

    /// <summary>A number word or a scale: «دو», «صد», «هزار», «میلیون».</summary>
    internal static bool IsNumberWord(string word) => NumberWords.ContainsKey(word) || Scales.ContainsKey(word);

    // ------------------------------------------------------------------------------------------ matching
    private static IEnumerable<Hit> Find(IReadOnlyList<Tok> toks, IEnumerable<Phrase> vocab)
    {
        foreach (var p in vocab)
            for (var i = 0; i + p.Stems.Length <= toks.Count; i++)
            {
                var ok = true;
                for (var j = 0; j < p.Stems.Length && ok; j++) ok = toks[i + j].Stem == p.Stems[j];
                if (ok) yield return new Hit(i, p.Stems.Length, p.Kind, p.Payload, p.Priority);
            }
    }

    /// <summary>Longest matches first, then priority, then position; no two hits share a token.</summary>
    private static List<Hit> Select(IEnumerable<Hit> hits, bool[] taken)
    {
        var result = new List<Hit>();
        foreach (var h in hits.OrderByDescending(h => h.Len).ThenByDescending(h => h.Priority).ThenBy(h => h.Start))
        {
            var free = true;
            for (var k = h.Start; k < h.End && free; k++) free = !taken[k];
            if (!free) continue;
            for (var k = h.Start; k < h.End; k++) taken[k] = true;
            result.Add(h);
        }
        return result.OrderBy(h => h.Start).ToList();
    }

    /// <summary>Words that name records in general («درخواست»): as a dataset's name they are weak unless they are its own noun.</summary>
    private static readonly HashSet<string> GenericNouns = ["درخواست", "پرسشنامه", "فرم", "فهرست", "لیست", "گزارش", "اطلاعات", "سامانه", "ثبت"];

    /// <param name="choosing">for choosing the dataset: without the columns of related rows (a form's case columns), whose words are not
    /// the dataset's own</param>
    private static IEnumerable<Phrase> DatasetVocab(DatasetDef ds, bool viewSensitive, bool choosing = false)
    {
        var noun = Tokens(ds.Noun).FirstOrDefault();
        foreach (var s in ds.Synonyms.Append(ds.Label).Append(ds.Noun).Distinct())
            foreach (var ph in P(K.Dataset, null, 0, s))
                yield return ph with { Payload = new DatasetName(ds, ph.Stems.Length == 1 && GenericNouns.Contains(ph.Stems[0]) && ph.Stems[0] != noun) };
        foreach (var f in ds.Fields)
        {
            if (choosing && f.Related) continue;
            if (f.Sensitive && !viewSensitive)
            {
                // known by name only, so that the answer can say it is confidential (its words are not read as anything else)
                foreach (var s in f.Synonyms.Append(f.Label).Append(f.Key).Distinct())
                    foreach (var ph in P(K.Restricted, f, 1, s)) yield return ph;
                continue;
            }
            foreach (var s in f.Synonyms.Append(f.Label).Append(f.Key).Distinct())
                foreach (var ph in P(K.Field, f, 1, s)) yield return ph;
            if (f.Options is not null)
                foreach (var o in f.Options)
                {
                    var labels = new List<string> { o.Label };
                    if (OptionSynonyms.TryGetValue(o.Value, out var extra)) labels.AddRange(extra);
                    if (o.Value.Length > 2 && o.Value.Any(char.IsLetter)) labels.Add(o.Value);
                    foreach (var l in labels.Distinct())
                        foreach (var ph in P(K.Option, new OptionHit(f, o.Value, o.Label), 2, l)) yield return ph;
                }
            if (f.Type == FieldType.Bool && NegatedBool.TryGetValue(f.Key, out var neg))
                foreach (var ph in P(K.Option, new OptionHit(f, "false", "خیر"), 3, neg)) yield return ph;
        }
    }

    /// <summary>Picks the dataset a question is about: dataset names weigh most, field and option names add up.</summary>
    public static (DatasetDef Dataset, Scope Scope, double Score)? ChooseDataset(string question, IReadOnlyList<(DatasetDef Dataset, Scope Scope)> datasets, string? hint = null)
    {
        if (hint is not null && datasets.FirstOrDefault(d => d.Dataset.Key == hint) is { Dataset: not null } h) return (h.Dataset, h.Scope, 1);
        return RankDatasets(question, datasets) is [var best, ..] ? (best.Dataset, best.Scope, best.Score) : null;
    }

    /// <summary>
    /// The datasets a question may be about, best first: a dataset's name weighs three per word (two for a weak name), each
    /// word its fields and options explain one (a confidential field's name too). Ties keep the catalogue's order, and a
    /// tie of names goes to the longer name.
    /// </summary>
    public static List<DatasetMatch> RankDatasets(string question, IReadOnlyList<(DatasetDef Dataset, Scope Scope)> datasets)
    {
        var toks = Lex(question, out _);
        var matches = new List<(DatasetMatch Match, int Order)>();
        foreach (var (ds, scope) in datasets)
        {
            // time, grouping, comparison and chart words are no field names («به تفکیک ماه»), unless a longer name holds them
            // («در جریان» of process cases, not the chart word «جریان»): longest first, as the parser reads the question
            var hits = Select(Find(toks, Generic.Where(p => p.Kind is K.Time or K.Bucket or K.Compare or K.Chart).Concat(DatasetVocab(ds, scope.ViewSensitive, choosing: true))),
                new bool[toks.Count]);
            var name = hits.Where(x => x.Kind == K.Dataset).Select(x => x.Len * (((DatasetName)x.Payload!).Weak ? 2.0 : 3.0)).DefaultIfEmpty(0).Max();
            var evidence = hits.Where(x => x.Kind is K.Field or K.Option or K.Restricted).Sum(x => x.Len);
            var score = name + evidence;
            if (score <= 0) continue;
            matches.Add((new DatasetMatch(ds, scope, score, name, evidence), matches.Count));
        }
        return matches.OrderByDescending(m => m.Match.Score).ThenByDescending(m => m.Match.Name).ThenBy(m => m.Order).Select(m => m.Match).ToList();
    }

    /// <summary>Other datasets the question fits about as well as the chosen one: named in it too, close in score and with
    /// at least as many of its words explained («تعداد درخواست‌ها» with a form «درخواست وام» and process cases).</summary>
    public static List<DatasetMatch> Alternatives(IReadOnlyList<DatasetMatch> ranked)
    {
        if (ranked.Count < 2) return [];
        var best = ranked[0];
        return ranked.Skip(1).Where(m => m.Name > 0 && m.Score >= best.Score - 1 && m.Evidence >= best.Evidence).ToList();
    }

    // ------------------------------------------------------------------------------------------ parsing
    /// <param name="values">known values of fields (units, people, processes, text values) for value matching</param>
    public static NlParse Parse(string question, DatasetDef ds, Scope scope, IReadOnlyDictionary<string, IReadOnlyList<OptionDef>>? values, DateTime nowUtc)
    {
        var result = new NlParse();
        var toks = Lex(question, out var dates);
        if (toks.Count == 0) { result.Error = "پرسش خالی است."; return result; }
        var taken = new bool[toks.Count];
        var hits = new List<Hit>();

        // relative periods with numbers: «۳۰ روز اخیر», «۶ ماه گذشته», «۲ سال اخیر»
        for (var i = 0; i + 2 < toks.Count; i++)
        {
            if (toks[i].Number is not { } n || n < 1 || n > 3650 || n != Math.Floor(n)) continue;
            var unit = toks[i + 1].Stem switch { "روز" => "day", "هفته" => "week", "ماه" => "month", "سال" => "year", _ => null };
            var recent = toks[i + 2].Stem is "اخیر" or "گذشته" or "قبل" or "پیش" or "آخر" or "اخیرا" or "اخير";
            if (unit is null || !recent) continue;
            hits.Add(new Hit(i, 3, K.Time, new TimeRangeSpec { Preset = "last_n", Last = (int)n, Unit = unit }, 5));
            for (var k = i; k < i + 3; k++) taken[k] = true;
        }
        // Jalali month / season (+ year) and «سال ۱۴۰۴»
        for (var i = 0; i < toks.Count; i++)
        {
            if (taken[i]) continue;
            var mi = Array.IndexOf(Jalali.MonthNames.Select(m => Normalize(m)).ToArray(), toks[i].Stem);
            var si = Array.IndexOf(Periods.Seasons.Select(m => Normalize(m)).ToArray(), toks[i].Stem);
            if (mi < 0 && si < 0 && toks[i].Stem != "سال") continue;
            int? year = i + 1 < toks.Count && !taken[i + 1] && toks[i + 1].Number is { } y && y is >= 1300 and <= 1500 ? (int)y : null;
            var len = year is null ? 1 : 2;
            if (year is null && i + 1 < toks.Count && toks[i + 1].Stem is "امسال" or "جاری") len = 2;
            var (cy, cm, _) = Jalali.Parts(nowUtc);
            TimeRangeSpec? tr = null;
            if (mi >= 0) tr = new TimeRangeSpec { JalaliYear = year ?? (mi + 1 > cm ? cy - 1 : cy), JalaliMonth = mi + 1 };
            else if (si >= 0) tr = new TimeRangeSpec { JalaliYear = year ?? (si * 3 + 1 > cm ? cy - 1 : cy), JalaliQuarter = si + 1 };
            else if (year is not null) tr = new TimeRangeSpec { JalaliYear = year };
            if (tr is null) continue;
            hits.Add(new Hit(i, len, K.Time, tr, 5));
            for (var k = i; k < i + len; k++) taken[k] = true;
        }
        // explicit dates: «از ۱۴۰۵/۰۱/۰۱ تا ۱۴۰۵/۰۳/۳۱»
        if (dates.Count > 0)
        {
            DateTime? from = null, to = null;
            for (var i = 0; i < toks.Count; i++)
            {
                if (toks[i].Date < 0) continue;
                var prev = i > 0 ? toks[i - 1].Stem : "";
                var d = dates[toks[i].Date];
                if (prev == "تا" || (from is not null && to is null)) to = d; else from ??= d;
                taken[i] = true;
                if (i > 0 && prev is "از" or "تا") taken[i - 1] = true;
            }
            var tr = new TimeRangeSpec
            {
                Preset = "custom",
                From = from is null ? null : JalaliIso(from.Value),
                To = to is null ? null : JalaliIso(to.Value),
            };
            hits.Add(new Hit(toks.FindIndex(t => t.Date >= 0), 1, K.Time, tr, 6));
        }

        var vocab = new List<Phrase>(Generic);
        vocab.AddRange(DatasetVocab(ds, scope.ViewSensitive));
        if (values is not null)
            foreach (var (key, list) in values)
                if (ds.Field(key) is { } f)
                    foreach (var o in list)
                        if (o.Label.Length >= 2)
                            foreach (var ph in P(K.Option, new OptionHit(f, o.Value, o.Label), 2, o.Label))
                                if (f.Type != FieldType.User || ph.Stems.Length >= 2) vocab.Add(ph);
        for (var i = 0; i < toks.Count; i++)
            if (toks[i].Number is not null && !taken[i]) hits.Add(new Hit(i, 1, K.Number, toks[i].Number, 0));
        foreach (var h in hits.Where(h => h.Kind == K.Number)) taken[h.Start] = true;
        hits.AddRange(Select(Find(toks, vocab), taken));
        hits = hits.OrderBy(h => h.Start).ThenByDescending(h => h.Len).ToList();

        Interpret(result, toks, hits, taken, ds, scope, stem => Spelling(question, stem));
        for (var i = 0; i < result.Unknown.Count; i++) result.Unknown[i] = Spelling(question, result.Unknown[i]);
        return result;
    }

    /// <summary>A word of the question as the person wrote it («درآمد», «درخواست‌ها»), found by its matching form; the
    /// matching form itself when no single word gives it.</summary>
    public static string Spelling(string question, string stem)
    {
        foreach (var word in Words().Split(question))
        {
            var w = word.Trim('.', '،', '؛', '؟', '!', '?', ',', ';', ':', '«', '»', '"', '(', ')');
            if (w.Length > 0 && Tokens(w).Contains(stem, StringComparer.Ordinal)) return w;
        }
        return stem;
    }

    [GeneratedRegex(@"\s+")] private static partial Regex Words();

    private static string JalaliIso(DateTime utc)
    {
        var (y, m, d) = Jalali.Parts(utc);
        return $"{y:0000}/{m:00}/{d:00}";
    }

    private sealed class Builder
    {
        public readonly List<MeasureSpec> Measures = [];
        public readonly List<DimensionSpec> Dimensions = [];
        public readonly List<JsonObject> Filters = [];
        public readonly List<FieldDef> Candidates = [];
        public readonly List<TimeRangeSpec> Times = [];
        public int? PendingLimit;
        /// <summary>«۱۰ وام …»: how many rows a list keeps.</summary>
        public int? ListLimit;
        public bool PersonQuestion;
        public FieldDef? TimeField;
        public string? Bucket;
        public bool Trend, Share, Ranking, Me, MyUnit, Cumulative;
        /// <summary>«درصد» (percent), «سهم» (share), «نرخ» (rate): the first such word and where it ends.</summary>
        public string? ShareWord;
        public int ShareAt = -1;
        /// <summary>The conditions on options and yes/no fields the question names (their filters, where each begins): «نرخ/درصد X»
        /// reads one as what is rated.</summary>
        public readonly List<(JsonObject Filter, int At)> Flags = [];
        /// <summary>A list is asked for («فهرست», «لیست»); with a figure (<see cref="Totalled"/>) or a grouping (<see cref="Grouped"/>) asked
        /// for too, it is a table of those instead.</summary>
        public bool List, Totalled, Grouped;
        /// <summary>«بیشترین/کمترین X» in a list: its rows ordered by X.</summary>
        public (FieldDef Field, string Dir)? ListOrder;
        public TimeRangeSpec? Time => Times.Count == 0 ? null : Compare is not null && Times.Count > 1 ? Times[0] : Times[^1];
        public string? SortDir;
        public int? Limit;
        public string? Chart;
        public string? Compare;
    }

    private static void Interpret(NlParse result, List<Tok> toks, List<Hit> hits, bool[] taken, DatasetDef ds, Scope scope, Func<string, string> spelling)
    {
        var b = new Builder();
        var restricted = new List<FieldDef>();
        FieldDef? restrictedMeasure = null;
        bool Covered(int k) => taken[k] || hits.Any(x => x.Start <= k && k < x.End);
        // «مجموع سودآوری»: the word after a measure word, when nothing explains it
        string? Unexplained(int k) => k < toks.Count && !Covered(k) && toks[k].Number is null && toks[k].Date < 0 && toks[k].Stem != "⟨n⟩"
            && !Stop.Contains(toks[k].Stem) ? toks[k].Stem : null;
        string? unknownMeasure = null;
        var measureNamed = false;
        string? pendingAgg = null;
        var pendingAggEnd = -10;
        var pendingDimEnd = -10;
        var chainEnd = -10;
        var negEnd = -10;
        string? pendingOp = null;
        var pendingOpEnd = -10;
        FieldDef? lastField = null;
        var lastFieldEnd = -10;
        decimal? firstBetween = null;
        var datasetNamed = false;

        void AddMeasure(string agg, FieldDef? f)
        {
            if (b.Measures.Any(m => m.Agg == agg && m.Field == f?.Key)) return;
            if (f is not null && !Aggregations.For(f, QueryCompiler.Masked(f, scope)).Contains(agg)) return;
            b.Measures.Add(new MeasureSpec { Agg = agg, Field = f?.Key });
        }
        void AddDim(FieldDef f)
        {
            if (f.IsTime) { b.TimeField = f; b.Bucket ??= "jalali_month"; return; }
            if (b.Dimensions.Any(d => d.Field == f.Key) || !(f.Dimension)) return;
            if (f.Type == FieldType.Multi && b.Dimensions.Any(d => ds.Field(d.Field)?.Type == FieldType.Multi)) return;
            b.Dimensions.Add(new DimensionSpec { Field = f.Key });
        }
        JsonObject? AddFilter(FieldDef f, string op, JsonNode? value)
        {
            if (!f.Filterable || QueryCompiler.Masked(f, scope)) return null;
            var existing = b.Filters.FirstOrDefault(x => x.Str("field") == f.Key && x.Str("op") is "eq" or "in" && op is "eq");
            if (existing is not null)
            {
                var vals = existing["value"] is JsonArray a ? a : new JsonArray(existing["value"]?.DeepClone());
                vals.Add(value?.DeepClone());
                existing["op"] = "in";
                existing["value"] = vals;
                return existing;
            }
            var ne = b.Filters.FirstOrDefault(x => x.Str("field") == f.Key && x.Str("op") is "ne" or "nin" && op is "ne");
            if (ne is not null)
            {
                var vals = ne["value"] is JsonArray a ? a : new JsonArray(ne["value"]?.DeepClone());
                vals.Add(value?.DeepClone());
                ne["op"] = "nin";
                ne["value"] = vals;
                return ne;
            }
            var added = new JsonObject { ["field"] = f.Key, ["op"] = op, ["value"] = value };
            b.Filters.Add(added);
            return added;
        }
        void Flag(JsonObject? filter, int at)
        {
            if (filter is not null && b.Flags.All(x => x.Filter != filter)) b.Flags.Add((filter, at));
        }
        decimal Currency(int numberEnd, FieldDef? f)
        {
            var c = hits.FirstOrDefault(h => h.Kind == K.Currency && h.Start >= numberEnd && h.Start <= numberEnd + 1);
            return c is not null && f?.Format == "currency" ? (decimal)c.Payload! : 1m;
        }

        for (var i = 0; i < hits.Count; i++)
        {
            var h = hits[i];
            var next = i + 1 < hits.Count ? hits[i + 1] : null;
            bool Near(Hit? n, int gap = 1) => n is not null && n.Start - h.End <= gap;
            switch (h.Kind)
            {
                case K.Dataset:
                    datasetNamed = true;
                    if (pendingAgg is "max" or "min" && h.Start - pendingAggEnd <= 2)
                    {
                        // «بیشترین درخواست» = rank by count
                        b.Ranking = true;
                        b.SortDir = pendingAgg == "max" ? "desc" : "asc";
                        AddMeasure("count", null);
                        pendingAgg = null;
                    }
                    else if (pendingAgg == "count") { AddMeasure("count", null); pendingAgg = null; }
                    break;
                case K.Agg:
                {
                    var a = (AggWord)h.Payload!;
                    if (a.CompareOp is { } op && next?.Kind == K.Number && Near(next)) { pendingOp = op; pendingOpEnd = h.End; break; }
                    if (pendingAgg is "max" or "min" && a.Agg == "count" && h.Start - pendingAggEnd <= 1)
                    {
                        b.Ranking = true;
                        b.SortDir = pendingAgg == "max" ? "desc" : "asc";
                    }
                    if (a.Agg is "max" or "min" && next?.Kind == K.Number && Near(next))
                    {
                        // «بیشتر ۱۰۰» rarely; treat «بیشتر/کمتر» directly before a number as a comparator
                        pendingOp = a.Agg == "max" ? "gt" : "lt";
                        pendingOpEnd = h.End;
                        break;
                    }
                    pendingAgg = a.Agg;
                    pendingAggEnd = h.End;
                    // a figure asked for: counted, summed, averaged (the largest or smallest may order a list instead)
                    if (a.Agg is not ("max" or "min")) b.Totalled = true;
                    if (a.Agg == "count") AddMeasure("count", null);
                    else unknownMeasure ??= Unexplained(h.End);
                    break;
                }
                case K.People:
                    b.Totalled = true;
                    if (ds.Field(ds.MeField) is { } person) AddMeasure("count_distinct", person);
                    else AddMeasure("count", null);
                    break;
                case K.List: b.List = true; break;
                case K.Distinct:
                    b.Totalled = true;
                    if (lastField is not null && h.Start - lastFieldEnd <= 1 && b.Measures.Count > 0 && b.Measures[^1].Agg == "count")
                    {
                        b.Measures.RemoveAt(b.Measures.Count - 1);
                        AddMeasure("count_distinct", lastField);
                        b.Dimensions.RemoveAll(d => d.Field == lastField.Key);
                        b.Candidates.Remove(lastField);
                    }
                    break;
                case K.Share:
                    b.Share = b.Grouped = true;
                    if (h.Payload is string word && b.ShareWord is null) (b.ShareWord, b.ShareAt) = (word, h.End);
                    break;
                case K.Cumulative: b.Cumulative = b.Grouped = true; break;
                case K.DimMarker: pendingDimEnd = h.End; b.Grouped = true; break;
                case K.Which: pendingDimEnd = h.End; b.Ranking = b.Grouped = true; if (h.Payload is "person") b.PersonQuestion = true; break;
                case K.Bucket:
                    b.Grouped = true;
                    b.Bucket = (string)h.Payload!;
                    if (next?.Kind == K.Field && ((FieldDef)next.Payload!).IsTime && Near(next, 2)) { b.TimeField = (FieldDef)next.Payload!; i++; }
                    break;
                case K.Trend: b.Trend = b.Grouped = true; break;
                case K.Time:
                    b.Times.Add((TimeRangeSpec)h.Payload!);
                    break;
                case K.TopDesc or K.TopAsc:
                {
                    b.SortDir = h.Kind == K.TopDesc ? "desc" : "asc";
                    b.Ranking = true;
                    var num = hits.Where(x => x.Kind == K.Number && x.End <= h.Start && h.Start - x.End <= 3).LastOrDefault()
                              ?? hits.FirstOrDefault(x => x.Kind == K.Number && x.Start >= h.End && x.Start - h.End <= 2);
                    if (num is not null && (decimal)num.Payload! is var n && n is >= 1 and <= 1000 && n == Math.Floor(n))
                    {
                        b.Limit = (int)n;
                        taken[num.Start] = true;
                        hits.Remove(num);
                        if (hits.IndexOf(h) is var idx && idx >= 0) i = idx;
                    }
                    else b.Limit ??= h.Kind == K.TopDesc && h.Len > 1 ? 10 : b.Limit;
                    break;
                }
                case K.SortDesc: b.SortDir = "desc"; break;
                case K.SortAsc: b.SortDir = "asc"; break;
                case K.Chart: b.Chart = (string)h.Payload!; break;
                case K.Compare: b.Compare = (string)h.Payload!; b.Grouped = true; break;
                case K.Me: b.Me = true; break;
                case K.MyUnit: b.MyUnit = true; break;
                case K.Negation: negEnd = h.End; break;
                case K.Comparator:
                    pendingOp = (string)h.Payload!;
                    pendingOpEnd = h.End;
                    if (pendingOp is "gte" or "lte" && i > 0 && hits[i - 1].Kind == K.Number && lastField is not null)
                    {
                        // «۵۰۰ میلیون یا بیشتر»: the number came first
                        var n = (decimal)hits[i - 1].Payload! * Currency(hits[i - 1].End, lastField);
                        b.Filters.RemoveAll(x => x.Str("field") == lastField.Key && x.Str("op") == "eq");
                        AddFilter(lastField, pendingOp, n);
                        pendingOp = null;
                    }
                    break;
                case K.Number:
                {
                    var n = (decimal)h.Payload!;
                    if (pendingOp is not null && h.Start - pendingOpEnd <= 2)
                    {
                        var explicitField = lastField is not null && lastField.IsNumeric && h.Start - lastFieldEnd <= 3 ? lastField : b.Candidates.LastOrDefault(c => c.IsNumeric);
                        var unit = h.End < toks.Count ? toks[h.End].Stem : "";
                        var unitDays = unit switch { "روز" => 1m, "هفته" => 7m, "ماه" => 30m, "سال" => 365m, "ساعت" => 1m / 24, "دقیقه" => 1m / 1440, _ => 0m };
                        if (unitDays > 0 && explicitField is null && ds.Field(ds.DefaultTime) is { } ageField && pendingOp is not "between" and not "eq")
                        {
                            // «کارهای باز بیش از ۳ روز» = older than three days
                            b.Filters.Add(new JsonObject { ["field"] = ageField.Key, ["op"] = pendingOp is "gt" or "gte" ? "olderThanDays" : "withinLastDays", ["value"] = Math.Round(n * unitDays, 3) });
                            taken[h.End] = true;
                            pendingOp = null;
                            break;
                        }
                        var f = explicitField ?? ds.Field(ds.DefaultMeasureField);
                        if (f is null) { pendingOp = null; break; }
                        if (unitDays > 0 && f.Format is "hours") { n *= unitDays * 24; taken[h.End] = true; }
                        else if (unitDays > 0 && f.Format is "days") { n *= unitDays; taken[h.End] = true; }
                        if (f.Format == "percent" && n > 1) n /= 100;
                        n *= Currency(h.End, f);
                        if (pendingOp == "between")
                        {
                            if (firstBetween is null) { firstBetween = n; pendingOpEnd = h.End + 1; break; }
                            AddFilter(f, "between", new JsonArray(Math.Min(firstBetween.Value, n), Math.Max(firstBetween.Value, n)));
                            firstBetween = null;
                        }
                        else AddFilter(f, pendingOp, n);
                        b.Candidates.Remove(f);
                        pendingOp = null;
                        break;
                    }
                    if (n is >= 1300 and <= 1500 && n == Math.Floor(n) && b.Times.Count == 0) { b.Times.Add(new TimeRangeSpec { JalaliYear = (int)n }); break; }
                    if (n is >= 1 and <= 1000 && n == Math.Floor(n) && next?.Kind == K.Dataset && Near(next)) b.ListLimit ??= (int)n;
                    if (n is >= 1 and <= 100 && n == Math.Floor(n) && next?.Kind == K.Field && Near(next))
                    {
                        b.PendingLimit = (int)n;
                        // «۵ شعبه …»: rows that are values of a grouping, not records (a list of them is a ranking)
                        if (((FieldDef)next.Payload!).Dimension) b.Grouped = true;
                    }
                    break;
                }
                case K.Field:
                {
                    var f = (FieldDef)h.Payload!;
                    lastField = f;
                    lastFieldEnd = h.End;
                    var negated = h.Start - negEnd <= 1;
                    if (pendingAgg is not null && pendingAgg != "count" && h.Start - pendingAggEnd <= 3)
                    {
                        var agg = pendingAgg;
                        pendingAgg = null;
                        if (f.IsNumeric || (f.IsTime && agg is "max" or "min") || (f.Type == FieldType.Bool && agg is "avg" or "sum"))
                        {
                            measureNamed = true;
                            // «فهرست وام‌ها با بیشترین مبلغ»: a list ordered by it
                            if (agg is "max" or "min" && f.Type != FieldType.Bool) b.ListOrder ??= (f, agg == "max" ? "desc" : "asc");
                            if (agg is "max" or "min" && f.IsNumeric && (b.Ranking || b.Dimensions.Count > 0 || pendingDimEnd >= 0))
                            {
                                // «کدام شعبه بیشترین مبلغ را داشته» → rank groups by the total
                                b.SortDir = agg == "max" ? "desc" : "asc";
                                b.Ranking = true;
                                AddMeasure(DefaultAgg(f), f);
                            }
                            else AddMeasure(agg, f);
                            break;
                        }
                        if (agg is "max" or "min")
                        {
                            // «بیشترین شعبه» → rank by count
                            b.Ranking = true;
                            b.SortDir = agg == "max" ? "desc" : "asc";
                            AddMeasure("count", null);
                            AddDim(f);
                            break;
                        }
                        if (agg == "count_distinct") { AddMeasure("count_distinct", f); break; }
                    }
                    if (h.Start - pendingDimEnd <= 2) { AddDim(f); pendingDimEnd = -10; chainEnd = h.End; break; }
                    if (chainEnd >= 0 && h.Start == chainEnd + 1 && toks[chainEnd].Stem == "و" && (f.Dimension || f.IsTime)) { AddDim(f); chainEnd = h.End; break; }
                    if (next?.Kind is K.Comparator or K.Number && Near(next, 1) && f.IsNumeric) break;
                    if (f.Type == FieldType.Bool) { Flag(AddFilter(f, "eq", !negated), h.Start); break; }
                    if (f.IsTime) { b.TimeField ??= f; break; }
                    if (f.IsNumeric) { b.Candidates.Add(f); break; }
                    if (next?.Kind == K.Option && Near(next) && ((OptionHit)next.Payload!).Field.Key == f.Key) break; // «وضعیت تأیید شده»
                    if (next?.Kind == K.Me && Near(next)) { b.Filters.Add(new JsonObject { ["field"] = f.Key, ["op"] = "isMe" }); i++; break; }
                    if (next?.Kind == K.Distinct && Near(next)) break;
                    b.Candidates.Add(f);
                    break;
                }
                case K.Restricted:
                {
                    var f = (FieldDef)h.Payload!;
                    if (!restricted.Contains(f)) restricted.Add(f);
                    // «مجموع درآمد ماهانه»: the value asked for is confidential; no other measure answers instead
                    if (pendingAgg is not null and not "count" && h.Start - pendingAggEnd <= 3) { restrictedMeasure ??= f; pendingAgg = null; }
                    break;
                }
                case K.Option:
                {
                    var o = (OptionHit)h.Payload!;
                    var negated = h.Start - negEnd <= 1;
                    result.ValueLabels[o.Field.Key + "\u001f" + o.Value] = o.Label;
                    JsonNode? value = o.Field.Type == FieldType.Bool ? JsonValue.Create(o.Value == "true") : JsonValue.Create(o.Value);
                    if (o.Field.Type == FieldType.Bool) Flag(AddFilter(o.Field, "eq", negated ? !(o.Value == "true") : o.Value == "true"), h.Start);
                    else if (o.Field.Type == FieldType.Multi)
                    {
                        var contains = new JsonObject { ["field"] = o.Field.Key, ["op"] = negated ? "ncontains" : "contains", ["value"] = o.Value };
                        b.Filters.Add(contains);
                        Flag(contains, h.Start);
                    }
                    else Flag(AddFilter(o.Field, negated ? "ne" : "eq", value), h.Start);
                    b.Candidates.Remove(o.Field);
                    break;
                }
            }
        }

        // ------------------------------------------------------------------ assemble
        if (restrictedMeasure is { } secret)
        {
            result.Refusal = result.Error = $"«{secret.Label}» محرمانه است و اجازهٔ دیدن آن را ندارید؛ گزارشی برای این پرسش ساخته نشد.";
            return;
        }
        if (restricted.Count > 0)
            result.Notes.Add($"{string.Join(" و ", restricted.Select(f => $"«{f.Label}»"))} {(restricted.Count == 1 ? "محرمانه است" : "محرمانه‌اند")} و در این گزارش به کار نرفت.");

        if (b.Me && ds.Field(ds.MeField) is { } meField && !b.Filters.Any(x => x.Str("op") == "isMe"))
            b.Filters.Add(new JsonObject { ["field"] = meField.Key, ["op"] = "isMe" });
        if (b.MyUnit && ds.Field(ds.UnitField) is { } unitField)
            b.Filters.Add(new JsonObject { ["field"] = unitField.Key, ["op"] = "inMyUnit" });

        if (b.List && !b.Totalled && !b.Grouped)
        {
            // «فهرست …»: the rows themselves, with the fields the question names (else the dataset's own columns)
            Finish(ListSpec(b, ds));
            return;
        }
        // «فهرست تعداد … به تفکیک …»: a table of the figures
        if (b.List) b.Chart ??= "table";

        // «درصد کارهای معوق», «نرخ تأیید وام‌ها به تفکیک شعبه»: the rate of the condition the question names among the rows — of a
        // yes/no field its average, else the rows that meet it over all of them (a formula over two counts, never a count of them)
        var rated = false;
        if (b.ShareWord is "percent" or "rate" && b.Measures.All(m => m.Agg == "count" && m.Field is null && Condition.IsEmpty(m.Filter)))
        {
            var live = b.Flags.Where(x => b.Filters.Contains(x.Filter)).ToList();
            // the condition right after the word («نرخ تأیید وام‌های مسکن»), else the last one after it — the ones before it say which
            // rows («درصد کارهای انجام شده به موقع») —, else the last one before the word («کارهای معوق چند درصدند»)
            var rate = live.FirstOrDefault(x => x.At == b.ShareAt).Filter
                ?? live.Where(x => x.At > b.ShareAt).OrderByDescending(x => x.At).Select(x => x.Filter).FirstOrDefault()
                ?? live.Where(x => x.At < b.ShareAt).OrderByDescending(x => x.At).Select(x => x.Filter).FirstOrDefault();
            if (rate is not null && ds.Field(rate.Str("field")) is { } rf)
            {
                var eq = rate.Str("op") == "eq" && rf.Type == FieldType.Bool;
                var positive = eq && rate["value"] is JsonValue fv && fv.TryGetValue<bool>(out var bv) && bv;
                var complement = eq && !positive && NegatedRate.TryGetValue(rf.Key, out var ck) ? ds.Field(ck) : null;
                b.Filters.Remove(rate);
                b.Measures.Clear();
                if (positive) AddMeasure("avg", rf);
                else if (complement is not null) AddMeasure("avg", complement);
                else
                {
                    var what = RateSubject(ds, rf, rate, result.ValueLabels);
                    b.Measures.Add(new MeasureSpec { Agg = Aggregations.Formula, Formula = "m1 / m2", Format = "percent", Label = $"{(b.ShareWord == "rate" ? "نرخ" : "درصد")} {what}" });
                    b.Measures.Add(new MeasureSpec { Agg = "count", Filter = new JsonObject { ["all"] = new JsonArray(rate) } });
                    b.Measures.Add(new MeasureSpec { Agg = "count" });
                }
                rated = true;
            }
        }
        if (b.Measures.Count == 0)
        {
            var numeric = b.Candidates.FirstOrDefault(c => c.IsNumeric);
            if (numeric is not null && pendingAgg is not "count") AddMeasure(pendingAgg is { } pa && pa != "count" && Aggregations.For(numeric, false).Contains(pa) ? pa : DefaultAgg(numeric), numeric);
            else if (pendingAgg is "sum" or "avg" && ds.Field(ds.DefaultMeasureField) is { } dm) AddMeasure(pendingAgg, dm);
            else AddMeasure("count", null);
        }
        if (unknownMeasure is not null && !measureNamed && b.Measures.Count > 0)
        {
            // what was asked for is not known: say what stands in for it instead of answering about another field silently
            var m = b.Measures[0];
            var shown = m.Field is null ? $"تعداد {ds.Noun}" : $"{Aggregations.Name(m.Agg)} «{ds.Field(m.Field)?.Label ?? m.Field}»";
            result.Notes.Add($"«{spelling(unknownMeasure)}» شناخته نشد؛ {shown} آمده است.");
        }
        foreach (var c in b.Candidates.Where(c => c.IsNumeric).ToList()) b.Candidates.Remove(c);

        var categorical = b.Candidates.Where(c => c.Dimension && !c.HighCardinality).ToList();
        if (b.Dimensions.Count == 0 && categorical.Count > 0 && (b.Chart is not null || b.Share || b.Ranking || b.Bucket is null || !string.IsNullOrEmpty(b.Compare)))
            AddDim(categorical[0]);
        if (b.Dimensions.Count == 0 && b.Ranking && b.Measures.Count > 0 && b.Bucket is null)
        {
            // «کدام … بیشترین …» without a grouping word: group by the first categorical field mentioned, else the person field
            var g = b.Candidates.FirstOrDefault(c => c.Dimension) ?? (b.Chart is not null || b.PersonQuestion ? ds.Field(ds.MeField) : null);
            if (g is not null) AddDim(g);
        }
        if (b.Limit is null && b.PendingLimit is not null && b.Ranking) b.Limit = b.PendingLimit;

        var timeField = b.TimeField ?? ds.Field(ds.DefaultTime);
        if (b.Trend && b.Bucket is null) b.Bucket = AutoBucket(b.Time);
        // a running total runs along a continuous time grouping (by the period's size unless the question names one)
        var cumulative = b.Cumulative && !rated && timeField is not null && b.Measures.Any(m => m.Agg is "count" or "sum" && !m.IsFormula);
        if (cumulative && b.Bucket is null) b.Bucket = AutoBucket(b.Time);
        cumulative &= Buckets.IsContinuous(b.Bucket);
        if (b.Bucket is not null && timeField is not null)
            b.Dimensions.Insert(0, new DimensionSpec { Field = timeField.Key, Bucket = b.Bucket });
        if (b.Dimensions.Count > QueryCompiler.MaxDimensions) b.Dimensions.RemoveRange(QueryCompiler.MaxDimensions, b.Dimensions.Count - QueryCompiler.MaxDimensions);

        var spec = new QuerySpec { Dataset = ds.Key, Measures = b.Measures, Dimensions = b.Dimensions, Chart = b.Chart ?? ((b.Trend || cumulative) && b.Dimensions.Count > 0 ? "line" : null) };
        if (cumulative)
            foreach (var m in spec.Measures.Where(m => m.Agg is "count" or "sum" && !m.IsFormula)) m.Window = "cumulative";
        // «سهم/درصد … به تفکیک …» with no condition of its own to rate: each group's share of the total
        else if (!rated && b.ShareWord is "share" or "percent" && spec.Dimensions.Count > 0 && spec.Measures is [{ Agg: "count" or "sum", IsFormula: false } only])
            only.Window = "percent_of_total";
        if (b.Filters.Count > 0) spec.Filters = new JsonObject { ["all"] = new JsonArray(b.Filters.Select(x => (JsonNode)x).ToArray()) };
        if (b.Time is not null && timeField is not null)
        {
            spec.TimeRange = b.Time;
            if (timeField.Key != ds.DefaultTime) spec.TimeRange.Field = timeField.Key;
        }
        if (b.Compare is not null)
        {
            spec.Compare = b.Compare;
            spec.TimeRange ??= new TimeRangeSpec { Preset = b.Compare == "previous_year" ? "this_year" : "this_month" };
        }
        if (spec.Dimensions.Count > 0)
        {
            if (b.SortDir is not null && !(spec.Dimensions[0].Bucket is not null && !b.Ranking))
                spec.Sort = [new SortSpec { By = "m0", Dir = b.SortDir }];
            if (b.Limit is not null) spec.Limit = b.Limit;
            else if (b.Ranking && spec.Dimensions.All(d => d.Bucket is null)) spec.Limit = 10;
            if (spec.Limit is not null && spec.Sort.Count == 0 && spec.Dimensions.All(d => d.Bucket is null)) spec.Sort = [new SortSpec { By = "m0", Dir = "desc" }];
            if (b.Chart is "pie" or "donut" or "treemap" || b.Share) spec.Others = spec.Limit is not null;
        }

        Finish(spec);

        void Finish(QuerySpec spec)
        {
            if (b.Filters.Count > 0 && spec.Filters is null) spec.Filters = new JsonObject { ["all"] = new JsonArray(b.Filters.Select(x => (JsonNode)x).ToArray()) };
            // confidence: share of meaningful words understood
            var meaningful = 0;
            var understood = 0;
            for (var k = 0; k < toks.Count; k++)
            {
                if (toks[k].Stem == "⟨n⟩") continue;
                var stop = Stop.Contains(toks[k].Stem);
                var covered = taken[k] || hits.Any(x => x.Start <= k && k < x.End);
                if (stop && !covered) continue;
                meaningful++;
                if (covered) understood++;
                else if (result.Unknown.Count < 8) result.Unknown.Add(toks[k].Stem);
            }
            var coverage = meaningful == 0 ? 0 : (double)understood / meaningful;
            result.Confidence = Math.Round(Math.Clamp((datasetNamed ? 0.35 : 0.2) + 0.65 * coverage, 0, 1), 2);
            result.Spec = spec;
        }
    }

    /// <summary>
    /// A list a question asks for («فهرست وام‌های بالای یک میلیارد با شعبه»): a column for what names each row, the fields the
    /// question names — the ones it mentions, groups by, compares with a number or orders by — and the date the rows are listed
    /// by; the dataset's own columns when it names none. Its filters and period are the question's; «بیشترین/کمترین X» orders the
    /// rows by X, and «۱۰ تای اول» or «۱۰ وام …» keeps that many.
    /// </summary>
    private static QuerySpec ListSpec(Builder b, DatasetDef ds)
    {
        var timeField = b.TimeField ?? ds.Field(ds.DefaultTime);
        var columns = new List<DimensionSpec>();
        void Col(FieldDef? f)
        {
            if (f is not null && columns.Count < QueryCompiler.MaxColumns && columns.All(c => c.Field != f.Key)) columns.Add(new DimensionSpec { Field = f.Key });
        }
        var named = new List<FieldDef>();
        named.AddRange(b.Dimensions.Select(d => ds.Field(d.Field)).OfType<FieldDef>());
        named.AddRange(b.Candidates);
        named.AddRange(b.Measures.Select(m => ds.Field(m.Field)).OfType<FieldDef>());
        named.AddRange(b.Filters.Where(x => x.Str("op") is "gt" or "gte" or "lt" or "lte" or "between").Select(x => ds.Field(x.Str("field"))).OfType<FieldDef>());
        var defaults = Catalog.ListFields(ds);
        if (named.Count == 0) foreach (var k in defaults) Col(ds.Field(k));
        else
        {
            Col(ds.Field(defaults.FirstOrDefault()));
            foreach (var f in named) Col(f);
            Col(timeField);
        }
        var spec = new QuerySpec { Dataset = ds.Key, Dimensions = columns, Chart = "table" };
        if (b.Time is not null && timeField is not null)
        {
            spec.TimeRange = b.Time;
            if (timeField.Key != ds.DefaultTime) spec.TimeRange.Field = timeField.Key;
        }
        if (b.ListOrder is { } order) spec.Sort = [new SortSpec { By = order.Field.Key, Dir = order.Dir }];
        else if (b.SortDir is { } dir && named.FirstOrDefault(f => f.IsNumeric) is { } figure) spec.Sort = [new SortSpec { By = figure.Key, Dir = dir }];
        spec.Limit = b.Limit ?? b.PendingLimit ?? b.ListLimit;
        return spec;
    }

    /// <summary>Sum for amounts and counts, average for durations, rates and other measures.</summary>
    public static string DefaultAgg(FieldDef f) => f.Format is "currency" or "mb" || f.Key is "tokens" or "tokensIn" or "tokensOut" ? "sum" : "avg";

    /// <summary>What a rate is of: «تأیید شده», «معوق», «نتیجه بررسی: …» (in guillemets).</summary>
    private static string RateSubject(DatasetDef ds, FieldDef f, JsonObject leaf, IReadOnlyDictionary<string, string> valueLabels)
    {
        var op = leaf.Str("op");
        if (f.Type == FieldType.Bool && op == "eq") return leaf["value"] is JsonValue v && v.TryGetValue<bool>(out var yes) && !yes ? $"«نه {f.Label}»" : $"«{f.Label}»";
        if (op is "eq" or "contains" && leaf["value"] is JsonValue one && ConditionEvaluator.Str(one) is { } value)
            return $"«{(valueLabels.TryGetValue(f.Key + "\u001f" + value, out var l) ? l : f.OptionLabel(value) ?? value)}»";
        return $"«{NlService.LeafText(ds, leaf, valueLabels) ?? f.Label}»";
    }

    private static string AutoBucket(TimeRangeSpec? tr)
    {
        var p = Periods.Resolve(tr, DateTime.UtcNow);
        if (p is null) return "jalali_month";
        var days = (p.To - p.From).TotalDays;
        return days <= 45 ? "day" : days <= 130 ? "week" : days <= 1100 ? "jalali_month" : "jalali_year";
    }
}
