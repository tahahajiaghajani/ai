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

    /// <summary>The type the label asks for, or null when it says none.</summary>
    public static string? Of(string label)
    {
        var words = ComposerText.Words(label).Select(Lexicon.Read).ToArray();
        if (words.Length == 0) return null;
        if (words[0] is "تعداد") return "number";
        if (words[0] is "امتیاز" or "نمره") return "number";
        // («جمع کل»، «مجموع هزینه‌ها»; «جمع روزها»، «مجموع امتیاز»)
        if (words[0] is "جمع" or "مجموع") return words.Any(w => w is "روز" or "روزها" or "ساعت" or "ساعات" or "امتیاز" or "امتیازات" or "نمره" or "نمرات" or "تعداد" or "نفر" or "نفرات") ? "number" : "currency";
        if (words[0] is "ساعت" or "ساعات" && words.Length > 1 && words[1] is "اضافه" or "اضافهکار" or "اضافهکاری" or "کارکرد" or "تدریس" or "کار" or "مرخصی") return "number";
        if (words[0] is "مدت" or "معدل" or "میانگین") return "number";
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
        if (words[0] is "نظر" or "پاسخ" or "گزارش" or "توضیح" or "توضیحات" or "شرح" or "متن" or "ملاحظات" or "برنامه" or "مشخصات" or "پیشنهاد" or "دستور" or "یادداشت" or "پیشنهادها" or "پیشنهادات" or "نظرات" or "اظهارات" or "خلاصه" or "جمع‌بندی" || (words[0] == "اقدام" && words.Length > 1)) return "textarea";
        if (words[0] is "مانده" or "برآورد" or "براورد" or "ودیعه" or "کارمزد" or "سود" or "بدهی" or "طلب" or "جریمه" or "دستمزد" or "کسری" or "مازاد" or "مالیات" or "عوارض" or "حقوق" or "مزایا" or "قسط" or "بها" or "بهای"
            || words.Length > 1 && words[0] == "حق" && Lexicon.Paired(words[0], words[1])) return "currency";
        // («تضمین لازم»، «وثیقه»: what they give, in words; «سررسید چک»: a day)
        if (words[0] == "سررسید") return "date";
        if (words[0] is "یافته" or "توصیه" or "نقاط" or "توجیه" or "توجیهات" or "استدلال" || words.Length > 1 && words[0] == "راه" && words[1] == "حل") return "textarea";
        if (words[0] is "سقف" && !words.Any(w => w is "روز" or "تعداد" or "ماه")) return "currency";
        if (words[0] is "اسکن" or "کپی" or "نقشه" or "رزومه") return "file";
        if (words[0] == "فایل" || words[0] is "پیوست" or "مستندات" or "مدارک") return words[0] is "مستندات" or "مدارک" ? "files" : "file";
        if (words[0] == "تصویر" && words.Any(w => w.EndsWith("ها", StringComparison.Ordinal) || w == "ها")) return "files";
        // «فهرست حقوق» is a list, «رسید قیمت» a paper: only what the label starts with is its kind
        var suggested = FormAi.Suggest(label).Type;
        if (suggested is "currency" && words[0] is "فهرست" or "لیست" or "نوع" or "وضعیت" or "علت" or "دلیل" or "نتیجه" or "عنوان" or "شماره" or "نام") return null;
        // («فیش حقوقی»، «شناسنامه»: papers, by their own names)
        return suggested ?? (Lexicon.Paper(words[0], words.Length > 1 ? words[1] : "") ? "file" : null);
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
