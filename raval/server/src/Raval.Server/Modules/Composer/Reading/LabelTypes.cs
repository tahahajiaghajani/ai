using Raval.Modules.Forms.Services;

namespace Raval.Modules.Composer.Reading;

/// <summary>The field type a label asks for, for the composer: <see cref="FormAi.Suggest"/>, and what that rule cannot know —
/// a count is a number whatever is counted («تعداد اقساط»), «واحد …» is a unit of the organisation, an answer of an expert is
/// a text.</summary>
internal static class LabelTypes
{
    /// <summary>Types so specific that the label decides, whatever else was proposed.</summary>
    private static readonly HashSet<string> Certain = ["nationalCode", "legalId", "sheba", "card", "mobile", "postalCode", "email", "date", "datetime"];

    /// <summary>The type the label asks for, or null when it says none.</summary>
    public static string? Of(string label)
    {
        var words = ComposerText.Words(label).Select(Lexicon.Read).ToArray();
        if (words.Length == 0) return null;
        if (words[0] is "تعداد") return "number";
        if (words[0] is "امتیاز" or "نمره") return "number";
        if (words[0] is "مدت") return "number";
        if (words[0] == "واحد" && words.Length > 1) return "orgUnit";
        if (words[0] is "نظر" or "پاسخ" or "گزارش" or "توضیح" or "توضیحات" or "شرح" or "متن" or "ملاحظات" or "برنامه" or "مشخصات" or "پیشنهاد" || (words[0] == "اقدام" && words.Length > 1)) return "textarea";
        if (words[0] is "مانده" or "برآورد" or "براورد" or "ودیعه" or "کارمزد") return "currency";
        if (words[0] is "سقف" && !words.Any(w => w is "روز" or "تعداد" or "ماه")) return "currency";
        if (words[0] == "فایل" || words[0] is "پیوست" or "مستندات" or "مدارک") return words[0] is "مستندات" or "مدارک" ? "files" : "file";
        if (words[0] == "تصویر" && words.Any(w => w.EndsWith("ها", StringComparison.Ordinal) || w == "ها")) return "files";
        // «فهرست حقوق» is a list, «رسید قیمت» a paper: only what the label starts with is its kind
        var suggested = FormAi.Suggest(label).Type;
        if (suggested is "currency" && words[0] is "فهرست" or "نوع" or "وضعیت" or "علت" or "دلیل" or "نتیجه" or "عنوان" or "شماره" or "نام") return null;
        return suggested;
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
