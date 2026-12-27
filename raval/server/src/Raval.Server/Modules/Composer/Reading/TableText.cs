using System.Text.RegularExpressions;
using Raval.Modules.Composer.Compile;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The ways a table is said («جدولی شامل نام کالا، تعداد و قیمت»، «برای هر قلم نام، تعداد و قیمت را وارد می‌کند»، «فهرست کالاها را با نام، تعداد و قیمت هر کدام ثبت می‌کند»), written as
/// its name with what each row holds in brackets («اقلام (نام کالا، تعداد، قیمت)»), which <see cref="LabelReader"/> reads (docs/spec/COMPOSER.md §2.1).
/// </summary>
internal static partial class TableText
{
    private const string Word = @"(?!(?:را|رو|و|یا|با|در|از|به|که|شامل|دارای|حاوی|متشکل|برای|هر|هم|می|ثبت|وارد)(?!\p{L}))[\p{L}\u200c]+";
    /// <summary>What each row holds: up to «را», or the end of the sentence.</summary>
    private const string Items = @"(?:[^.؛;:()\n«»]|\([^()\n]{1,80}\)){4,160}?";
    private const string Enters = @"(?:ثبت|وارد|درج|تکمیل|پر|مشخص|اعلام|تعیین|بنویس|می[\s\u200c]?نویس|بگذار|می[\s\u200c]?گذار|بده|می[\s\u200c]?ده)";
    private const string Holds = @"(?:که\s+)?(?:شامل|حاوی|مشتمل\s+بر|متشکل\s+از|دارای\s+ستون[\s\u200c]?های|با\s+ستون[\s\u200c]?های)(?:\s+(?:ستون[\s\u200c]?های|فیلدهای|موارد))?\s*:?";

    /// <summary>«جدولی شامل …»، «جدول هزینه‌ها با ستون‌های …»، «اقلام درخواستی شامل …»، «فهرست کالاها شامل …».</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<n>(?:(?:یک|یه)\s+)?جدول(?:ی)?(?:\s+" + Word + @"){0,4}|(?:فهرست|لیست|ریز)\s+" + Word + @"(?:\s+" + Word + @"){0,2}|اقلام(?:\s+" + Word + @"){0,3})\s+" + Holds + @"\s*(?<x>" + Items + @")(?=\s+(?:را|رو)(?!\p{L})|\s*(?:[.؛;\n]|$)|\s+(?:است|باشد|باشه|دارد|داشته|می[\s\u200c]?باشد)(?!\p{L}))", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Holding();

    /// <summary>«در یک جدول نام کالا، تعداد و قیمت را وارد می‌کند».</summary>
    [GeneratedRegex(@"(?<!\p{L})(?:در|داخل|توی|به[\s\u200c]صورت)\s+(?<n>(?:(?:یک|یه)\s+)?جدول(?:ی)?(?:\s+" + Word + @"){0,2}?)\s*،?\s+(?<x>" + Items + @")\s+(?:را|رو)\s+(?=" + Enters + ")", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Within();

    /// <summary>«برای هر قلم نام، تعداد و قیمت را وارد می‌کند».</summary>
    [GeneratedRegex(@"(?<!\p{L})(?:برای\s+)?(?:هر|تک[\s\u200c]?تک)\s+(?<of>قلم|کالا|ردیف|قطعه|هزینه|ضامن|عضو|نفر|دستگاه|فرزند|فاکتور|محصول|جنس|دارایی|شاهد|شریک|سهامدار|شرکت[\s\u200c]?کننده)(?:\s+(?:درخواستی|خریداری[\s\u200c]?شده|موردنیاز|مورد\s+نیاز))?\s*،?\s+(?<x>" + Items + @")\s+(?:را|رو)\s+(?=(?:هم\s+|نیز\s+)?" + Enters + ")", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Each();

    /// <summary>«فهرست کالاها را با نام، تعداد و قیمت هر کدام ثبت می‌کند».</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<n>(?:فهرست|لیست|ریز)\s+" + Word + @"(?:\s+" + Word + @"){0,2}|اقلام(?:\s+" + Word + @"){0,2}|جدول\s+" + Word + @"(?:\s+" + Word + @"){0,2})\s+(?:را|رو)\s+(?:همراه\s+)?(?:با|به\s+همراه|شامل)\s+(?<x>" + Items + @")\s+(?<each>(?:هر[\s\u200c]?(?:کدام|یک|کدوم|قلم|ردیف|کالا))\s+)?(?=" + Enters + ")", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Told();

    /// <summary>«هزینه‌ها را در یک جدول با ستون‌های تاریخ، شرح و مبلغ وارد می‌کند».</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<n>" + Word + @"(?:\s+" + Word + @"){0,2})\s+(?:را|رو)\s+(?:در|داخل|توی|به[\s\u200c]صورت)\s+(?:(?:یک|یه)\s+)?جدول(?:ی)?\s+(?:" + Holds + @"|با)\s*(?<x>" + Items + @")\s+(?=" + Enters + ")", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Into();

    private const string Of = @"(?:قلم|کالا|ردیف|سطر|قطعه|هزینه|ضامن|عضو|نفر|دستگاه|فرزند|فاکتور|محصول|جنس|وسیله|مورد|دارایی|شاهد|شریک|سهامدار|کارمند|همکار)";
    private const string EachOf = @"(?:برای\s+|از\s+)?(?:(?:هر|تک[\s\u200c]?تک)\s+" + Of + @"|هر[\s\u200c]?کدام|هر[\s\u200c]?کدوم|هر[\s\u200c]?یک)";
    /// <summary>«فهرست وسایل را وارد می‌کند، برای هر قلم شماره اموال، نام و سال خرید»، «… ثبت می‌کند؛ برای هر قلم نام و تعداد نوشته می‌شود»: what each of the list just told of holds.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<n>(?:فهرست|لیست|ریز)\s+" + Word + @"(?:\s+" + Word + @"){0,2}?|اقلام(?:\s+" + Word + @"){0,2}?)\s+(?<v>(?:را|رو)\s+(?:هم\s+)?(?:" + Enters + @"|می[\s\u200c]?فرست|بفرست|ارسال|ارائه)\p{L}*(?:\s+(?:می[\s\u200c]?)?(?:کن|نمای|ده)\p{L}+)?)\s*[،؛:]\s*(?:و\s+)?" + EachOf + @"\s*:?\s+(?<x>" + Items + @")(?:\s+(?:(?:را|رو)\s+)?(?:هم\s+)?(?:نوشته|ثبت|وارد|ذکر|درج|مشخص)\s+(?:(?:می[\s\u200c]?)?(?:شود|شه|گردد|کند|کنند|کنه))|\s+(?:را|رو)\s+(?:هم\s+)?(?:می[\s\u200c]?|ب)?نویس(?:د|ند|ه))?(?=\s*(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Then();
    /// <summary>«فهرست وسایل (برای هر قلم شماره اموال، نام، سال خرید)».</summary>
    [GeneratedRegex(@"(?<=\p{L}\s*)\(\s*" + EachOf + @"\s*:?\s+(?<x>[^()\n]{4,160})\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Inside();
    /// <summary>«جلوی هر قلم ارزش کارشناسی می‌نویسد»، «قیمت هر قلم را ثبت می‌کند»: of each of what was listed before.</summary>
    [GeneratedRegex(@"(?<!\p{L})(?:جلوی|جلو|مقابل|روبه[\s\u200c]?روی|کنار|برای)\s+(?:هر|تک[\s\u200c]?تک)\s+(?<of>" + Of + @")\s+(?<x>" + Word + @"(?:\s+" + Word + @"){0,3}?(?:\s+و\s+" + Word + @"(?:\s+" + Word + @"){0,2}?)?)\s+(?:(?:را|رو)\s+)?(?:هم\s+)?(?=" + Enters + ")", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex Before();
    [GeneratedRegex(@"(?<!\p{L})(?<x>(?:ساعت|تاریخ|قیمت|مبلغ|ارزش|تعداد|وضعیت|نتیجه|نمره|امتیاز|هزینه|شماره|کد|سریال|نظر)(?:\s+" + Word + @"){0,3}?(?:\s+و\s+" + Word + @"(?:\s+" + Word + @"){0,2}?)?)\s+(?:هر|تک[\s\u200c]?تک)\s+(?<of>" + Of + @")\s+(?:را|رو)\s+(?:هم\s+)?(?=" + Enters + ")", RegexOptions.None, ReadingTime.PatternMs)]
    private static partial Regex OfEach();

    /// <summary>What parts them: a comma or «و», outside brackets («وضعیت (سالم، معیوب)» is one).</summary>
    [GeneratedRegex(@"\s*(?:،\s*(?:و\s+)?|\sو\s+)(?![^()]*\))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Between();
    [GeneratedRegex(@"\s*\([^()]*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Beside();

    /// <summary>What several of each are called.</summary>
    private static readonly Dictionary<string, string> Several = new()
    {
        ["قلم"] = "اقلام", ["کالا"] = "کالاها", ["ردیف"] = "ردیف‌ها", ["قطعه"] = "قطعات", ["هزینه"] = "هزینه‌ها", ["ضامن"] = "ضامن‌ها", ["عضو"] = "اعضا", ["نفر"] = "نفرات", ["دستگاه"] = "دستگاه‌ها", ["فرزند"] = "فرزندان",
        ["سطر"] = "سطرها", ["وسیله"] = "وسایل", ["مورد"] = "موارد", ["کارمند"] = "کارمندان", ["همکار"] = "همکاران", ["فاکتور"] = "فاکتورها", ["محصول"] = "محصولات", ["جنس"] = "اجناس", ["دارایی"] = "دارایی‌ها", ["شاهد"] = "شاهدها", ["شریک"] = "شرکا", ["سهامدار"] = "سهامداران",
    };

    /// <summary>The text with its tables written so; the same text when it has none.</summary>
    public static string Rewrite(string text)
    {
        if (!Hints.Any(h => text.Contains(h, StringComparison.Ordinal))) return text;
        text = Inside().Replace(text, m => Rows(m.Groups["x"].Value) is { } rows ? $"({rows})" : m.Value);
        text = Then().Replace(text, m => Rows(m.Groups["x"].Value) is { } rows ? $"{m.Groups["n"].Value} ({rows}) {m.Groups["v"].Value}" : m.Value);
        text = Before().Replace(text, m => Listed(text, m) is { } many && ComposerText.Words(m.Groups["x"].Value).Any(w => Lexicon.Data.Contains(Lexicon.Read(w))) ? OneMore(m, many) : m.Value);
        text = OfEach().Replace(text, m => Listed(text, m) is { } many ? OneMore(m, many) : m.Value);
        // («فهرست چک‌ها را با تعداد برگه و جمع مبلغ ثبت می‌کند»: what is told of the whole list, unless each of them is meant)
        text = Told().Replace(text, m => Named(m.Groups["n"].Value) is { } name && Rows(m.Groups["x"].Value) is { } rows
            && (m.Groups["each"].Success || rows.Contains('،') && ComposerText.Words(rows)[0] is "نام" or "شرح" or "عنوان" or "کد" && !ComposerText.Words(rows).Any(w => w is "جمع" or "مجموع" or "کل" or "بازه" or "ماه")) ? $"{name} ({rows}) را " : m.Value);
        text = Into().Replace(text, m => Rows(m.Groups["x"].Value) is { } rows ? $"{Last(m.Groups["n"].Value)} ({rows}) را " : m.Value);
        text = Holding().Replace(text, m => Named(m.Groups["n"].Value) is { } name && Rows(m.Groups["x"].Value) is { } rows ? $"{name} ({rows})" : m.Value);
        text = Within().Replace(text, m => Named(m.Groups["n"].Value) is { } name && Rows(m.Groups["x"].Value) is { } rows ? $"{name} ({rows}) را " : m.Value);
        return Each().Replace(text, m => Rows(m.Groups["x"].Value) is { } rows ? $"{Several.GetValueOrDefault(m.Groups["of"].Value, "شرکت‌کنندگان")} ({rows}) را " : m.Value);
    }

    /// <summary>What several of these are called, where a list or a table of them was entered before.</summary>
    private static string? Listed(string text, Match m)
    {
        var before = text[..m.Index];
        var many = Several.GetValueOrDefault(m.Groups["of"].Value, "شرکت‌کنندگان");
        return Patterns.IsMatch(before, @"(?<!\p{L})(?:فهرست|لیست|ریز|جدول|اقلام)(?!\p{L})") || before.Contains(many + " (", StringComparison.Ordinal) ? many : null;
    }

    /// <summary>«جدول ارزش کارشناسی اقلام (شرح، ارزش کارشناسی) را »: a table of its own, by whoever writes it later.</summary>
    private static string OneMore(Match m, string many)
    {
        var x = m.Groups["x"].Value.Trim();
        // («ساعت ورود و خروج هر نفر»: «جدول ساعت‌های نفرات»; no «و» in the name of a table)
        var name = x.Contains(" و ", StringComparison.Ordinal) ? x.Split(' ')[0] + "\u200cهای" : x;
        return $"جدول {name} {many} ({(many is "نفرات" or "همکاران" or "کارمندان" or "اعضا" ? "نام" : "شرح")}، {string.Join("، ", Whole(Between().Split(x).Select(y => y.Trim())))}) را ";
    }

    /// <summary>«ساعت ورود، خروج»: each by its own whole name.</summary>
    private static IEnumerable<string> Whole(IEnumerable<string> items)
    {
        var head = "";
        foreach (var item in items)
        {
            if (Patterns.Match(item, @"^((?:ساعت|تاریخ|زمان)(?:\s+واقعی)?)\s+\p{L}") is { Success: true } h) head = h.Groups[1].Value;
            else if (head.Length > 0 && item is "رفتن" or "رفت" or "خروج" or "پایان" or "برگشت" or "بازگشت" or "اتمام" or "انتها") { yield return $"{head} {item}"; continue; }
            yield return item;
        }
    }

    private static readonly string[] Hints = ["جدول", "فهرست", "لیست", "اقلام", "هر ", "تک‌تک", "تک تک", "ریز "];

    /// <summary>The table's name without what only says that it is one («یک جدول»، «جدولی»: «جدول اقلام»); null for a list that is no table («فهرست»).</summary>
    private static string? Named(string said)
    {
        var words = said.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 0 && words[0] is "یک" or "یه") words.RemoveAt(0);
        if (words.Count == 0) return null;
        if (words[0] == "جدولی") words[0] = "جدول";
        return words is ["جدول"] ? "جدول اقلام" : string.Join(' ', words);
    }

    /// <summary>The words before «را» that name what is written («کارمند هزینه‌ها را در یک جدول …»: whoever does it stays before the table).</summary>
    private static string Last(string said)
    {
        var words = said.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var at = Array.FindLastIndex(words, w => Lexicon.Plural(Lexicon.Read(ComposerText.Norm(w))) || w.EndsWith("ها", StringComparison.Ordinal) || w.EndsWith("های", StringComparison.Ordinal) || w == "اقلام");
        return at < 0 ? said + " جدول اقلام" : string.Join(' ', [.. words[..at], "جدول", .. words[at..]]);
    }

    /// <summary>What each row holds, a comma between: two things at least, most of them information; null when it is something else.</summary>
    private static string? Rows(string said)
    {
        var items = Between().Split(said).Select(x => x.Trim(' ', '،')).Where(x => x.Length > 0).ToList();
        if (items.Count is < 2 or > 15 || items.Select(x => Beside().Replace(x, "")).Any(x => ComposerText.Words(x) is not { Length: > 0 and <= 6 } w || w.Any(y => Lexicon.Finite.Contains(Lexicon.Read(y)) || Lexicon.Read(y) is "را" or "رو" or "اگر" or "که"))) return null;
        var data = items.Count(x => Lexicon.IsData([.. ComposerText.Words(Beside().Replace(x, "")).Select(Lexicon.Read)]) || x.Contains('(', StringComparison.Ordinal));
        return data >= 2 && data * 2 >= items.Count ? string.Join("، ", Whole(items)) : null;
    }
}
