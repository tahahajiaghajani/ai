using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Reading;

/// <summary>The field type a label asks for, for the composer: <see cref="FormAi.Suggest"/>, and what that rule cannot know —
/// a count is a number whatever is counted («تعداد اقساط»), «واحد …» is a unit of the organisation, an answer of an expert is
/// a text.</summary>
internal static class LabelTypes
{
    /// <summary>Types so specific that the label decides, whatever else was proposed.</summary>
    private static readonly HashSet<string> Certain = ["nationalCode", "legalId", "sheba", "card", "mobile", "postalCode", "email", "date", "datetime"];

    /// <summary>A type only a label can give, whatever is said of how it is entered («کد ملی (عدد، ۱۰ رقمی)»).</summary>
    public static bool Sure(string type) => Certain.Contains(type);

    public static bool Counted(string type) => type is "number" or "currency" or "percent" or "rating" or "slider";

    /// <summary>«مبلغ ارزی»، «قیمت به دلار»: an amount of another money than the rial.</summary>
    private static bool Foreign(string[] words) => words.Length > 1 && words[0] is "معادل" or "مبلغ" or "قیمت" or "بهای" or "هزینه" or "ارزش" or "مقدار" or "میزان"
        && words.Skip(1).Any(w => w is "ارزی" or "ارز" or "دلار" or "یورو" or "درهم" or "یوان" or "پوند" or "لیر" or "دلاری" or "یورویی" or "روبل" or "ین");

    /// <summary>Whether it is an amount in this other money («معادل یورویی»، «مبلغ (به یورو)» of «یورو»); of no money named: in any other than the rial.</summary>
    public static bool In(SaidLabel l, string? money)
    {
        var words = ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray();
        if (money is null) return l.Unit is { } unit && LabelReader.Currencies.Contains(unit) || Foreign(words);
        return l.Unit == money || words.Any(w => w == money || w == money + "ی" || w == money + "یی") || Foreign(words) && words.Any(w => w is "ارزی" or "ارز");
    }

    /// <summary>An amount of money, whatever money it is.</summary>
    public static bool Amount(string label) => Of(label) == "currency" || Foreign([.. ComposerText.Words(label).Select(Lexicon.Read)]);

    /// <summary>The type the label asks for, or null when it says none.</summary>
    public static string? Of(string label)
    {
        var words = ComposerText.Words(label).Select(Lexicon.Read).ToArray();
        if (words.Length == 0) return null;
        if (words[0] is "تعداد") return "number";
        if (words[0] is "امتیاز" or "نمره") return "number";
        // («جمع کل»، «مجموع هزینه‌ها»; «جمع روزها»، «مجموع امتیاز»)
        if (words[0] is "جمع" or "مجموع") return words.Any(w => w is "روز" or "روزها" or "ساعت" or "ساعات" or "امتیاز" or "امتیازات" or "نمره" or "نمرات" or "تعداد" or "نفر" or "نفرات") ? "number" : "currency";
        // («مانده مرخصی»، «سقف مرخصی»، «کسری کارکرد»: how many days or hours, no money)
        if (words.Length > 1 && words[0] is "مانده" or "سقف" or "کسری" or "مازاد" or "جمع" or "مجموع" or "سهمیه" && words.Skip(1).Any(w => w is "مرخصی" or "کارکرد" or "سهمیه" or "حضور" or "غیبت" or "تاخیر" or "ماموریت" or "روز" or "روزها" or "ساعت" or "ساعات" or "کالا" or "اقساط") && !words.Any(w => w is "مبلغ" or "حقوق" or "هزینه" or "ریال" or "تومان")) return "number";
        if (words[0] is "ساعت" or "ساعات" && words.Length > 1 && words[1] is "اضافه" or "اضافهکار" or "اضافهکاری" or "کارکرد" or "تدریس" or "کار" or "مرخصی") return "number";
        if (words[0] is "مدت" or "معدل" or "میانگین") return "number";
        // («زمان تخمینی»، «زمان لازم»: how long, in the person's own words; «زمان خرابی» is a moment)
        if (words[0] == "زمان" && words.Length > 1 && words[1] is "تخمینی" or "تقریبی" or "لازم" or "موردنیاز" or "مورد" or "براوردی" or "برآوردی" or "صرف" or "پیشبینی") return "text";
        // («عنوان، شرح، مزایا و هزینه»: what is good about it; «حقوق و مزایا»، «مزایای ماهانه» is money)
        if (words is ["مزایا" or "معایب"]) return "textarea";
        // («مهلت رفع»، «موعد تحویل»: a day)
        if (words[0] is "مهلت" or "موعد" && words.Length > 1 && !words.Any(w => w is "روز" or "ماه" or "ساعت" or "هفته")) return "date";
        // («مبلغ ارزی»، «قیمت به دلار»: no rials)
        if (Foreign(words)) return "number";
        if (words[0] == "معادل" && words.Length > 1 && words[1] is "ریالی" or "تومانی" or "ریال" or "تومان") return "currency";
        // («نسبت وام به درآمد»; «نسبت با متوفی» is none)
        if (words[0] == "نسبت" && words.Length > 3 && words.Contains("به")) return "number";
        // («میزان خسارت»: an amount of money; «میزان رضایت» is none)
        if (words[0] is "میزان" or "مقدار" && words.Length > 1 && words[1] is "خسارت" or "بدهی" or "هزینه" or "وام" or "درامد" or "سود" or "جریمه" or "حقوق" or "تسهیلات" or "کسری" or "مازاد" or "پاداش" or "کارمزد") return "currency";
        // («پیش‌پرداخت»، «پیش‌قسط»: money)
        if (words.Length > 1 && words[0] == "پیش" && words[1] is "پرداخت" or "قسط" or "دریافت") return "currency";
        if (words[0] == "موجودی" && words.Length > 1) return words.Skip(1).Any(w => w is "نقد" or "نقدی" or "صندوق" or "حساب" or "ریالی" or "خزانه") ? "currency" : words.Skip(1).Any(w => w is "اول" or "پایان" or "ابتدای" or "انتهای" or "دوره" or "روز" or "ماه" or "سال" or "فعلی" or "قبلی") ? "number" : words.Skip(1).Any(w => w is "انبار" or "کالا" or "قطعه") ? "number" : null;
        // («نسخهٔ نرم‌افزار»: which one, no paper)
        if (words[0] == "نسخه" && words.Any(w => w is "نرم" or "افزار" or "نرمافزار" or "سامانه" or "سیستم" or "برنامه" or "اپلیکیشن")) return "text";
        if (words[0] == "سند" && words.Length > 1) return "file";
        if (words[0] == "مدرک" && words.Length > 1 && words[1] == "تحصیلی") return "text";
        if (words[0] is "لینک" || words[0] == "ادرس" && words.Any(w => w is "اینترنتی" or "سایت" or "وب" or "وبسایت")) return "text";
        if (words[0] == "واحد" && words.Length > 1) return "orgUnit";
        // («نام همکار جایگزین»، «جانشین»: somebody of the organisation)
        if (words.SkipWhile(w => w is "نام" or "اسم").ToArray() is ["همکار" or "جانشین" or "جایگزین", ..] and { Length: <= 3 } whom && !whom.Any(w => w is "شماره" or "سمت" or "کد" or "موبایل" or "تلفن" or "امضا" or "نظر")) return "user";
        if (words[0] is "نظر" or "پاسخ" or "گزارش" or "توضیح" or "توضیحات" or "شرح" or "متن" or "ملاحظات" or "برنامه" or "مشخصات" or "پیشنهاد" or "دستور" or "یادداشت" or "پیشنهادها" or "پیشنهادات" or "نظرات" or "اظهارات" or "خلاصه" or "جمع‌بندی" || (words[0] == "اقدام" && words.Length > 1)
            || words[0] is "اقدامات" or "دلایل" or "علل" or "نکات" or "ایرادات" or "اشکالات" or "نواقص" or "اهداف" or "دستاوردها" or "انتظارات" or "سوابق" or "جزییات" or "دفاعیه" or "دفاعیات") return "textarea";
        if (words[0] is "مانده" or "برآورد" or "براورد" or "ودیعه" or "کارمزد" or "سود" or "بدهی" or "طلب" or "جریمه" or "دستمزد" or "کسری" or "مازاد" or "مالیات" or "عوارض" or "حقوق" or "مزایا" or "قسط" or "بها" or "بهای"
            || words.Length > 1 && words[0] == "حق" && Lexicon.Paired(words[0], words[1])) return "currency";
        // («تضمین لازم»، «وثیقه»: what they give, in words; «سررسید چک»: a day)
        if (words[0] == "سررسید") return "date";
        if (words[0] is "یافته" or "توصیه" or "نقاط" or "توجیه" or "توجیهات" or "استدلال" || words.Length > 1 && words[0] == "راه" && words[1] == "حل") return "textarea";
        if (words[0] is "سقف" && !words.Any(w => w is "روز" or "تعداد" or "ماه")) return "currency";
        if (words[0] is "اسکن" or "کپی" or "نقشه" or "رزومه") return "file";
        if (words[0] == "فایل" || words[0] is "پیوست" or "مستندات" or "مدارک") return words[0] is "مستندات" or "مدارک" ? "files" : "file";
        if (words[0] is "تصویر" or "عکس" && words.Any(w => w.EndsWith("ها", StringComparison.Ordinal) || w is "ها" or "های") || words[0] is "تصاویر" or "عکسها" or "عکسهای") return "files";
        // «فهرست حقوق» is a list, «رسید قیمت» a paper: only what the label starts with is its kind
        var suggested = FormAi.Suggest(label).Type;
        if (suggested is "currency" && words[0] is "فهرست" or "لیست" or "نوع" or "وضعیت" or "علت" or "دلیل" or "نتیجه" or "عنوان" or "شماره" or "نام") return null;
        // («فیش حقوقی»، «شناسنامه»: papers, by their own names)
        return suggested ?? (Lexicon.Handed(words[0], words.Length > 1 ? words[1] : "") ? "file" : null);
    }

    /// <summary>The type of a field: the label's own when it leaves no doubt, else the proposed one, else what the label
    /// suggests. A choice needs choices.</summary>
    public static string Settle(string label, string? proposed, int options)
    {
        var own = Of(label);
        if (options >= 2) return proposed is "radio" or "multiselect" or "checkboxes" ? proposed : "select";
        if (own is not null && Certain.Contains(own)) return own;
        if (proposed is null or "" or "text") return own ?? "text";
        if (proposed is "select" or "radio" or "multiselect" or "checkboxes") return own ?? "text";
        // «تعداد اقساط» as an amount, «شناسه ملی» as a personal code …: the label is right
        if (own is "number" && proposed is "currency" or "percent" && ComposerText.Words(label)[0] == ComposerText.Norm("تعداد")) return own;
        if (own is "currency" && proposed is "number") return own;
        if (own is "orgUnit" && proposed is not "lookup") return own;
        if (proposed is "orgUnit" or "user" && own is null && !ComposerText.Words(label).Any(w => Lexicon.Jobs.Contains(w) || w is "شخص" or "نفر" or "منطقه")) return "text";
        return proposed;
    }
}
