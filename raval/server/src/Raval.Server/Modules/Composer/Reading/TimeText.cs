using System.Text.RegularExpressions;
using Raval.Modules.Composer.Compile;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Everyday ways of saying when, in the few the rest of the reading knows (docs/spec/COMPOSER.md §2.1): «فردای جلسه» is «یک روز بعد از تاریخ جلسه» where that day is entered,
/// «هفته‌ای یک بار» is «هر هفته», «۶۰، ۳۰ و ۷ روز قبل از انقضا … یادآوری شود» is three sentences. It comes before the days are taken (<see cref="Moments"/>), and a text that says none of
/// this stays as it is.
/// </summary>
internal static partial class TimeText
{
    private const string N = @"(?:[0-9۰-۹]+|یک|یه|دو|سه|چهار|پنج|شش|شیش|هفت|هشت|نه|ده|پانزده|بیست|سی|چهل|شصت|نود)";
    private const string U = @"(?:روز|ساعت|هفته|ماه|سال|دقیقه)(?:\s+(?:کاری|اداری))?";
    /// <summary>No letter, digit or half-space stands before.</summary>
    private const string Begin = @"(?<![\p{L}\u200c0-9۰-۹])";
    private const string Stop = @"(?![\p{L}\u200c])";
    private const string Tell = @"(?:یادآوری|یاداوری|هشدار|تذکر|اطلاع|خبر|پیام|پیامک|ایمیل|اعلان|اخطار)";

    /// <summary>«روز قبل از شروع دوره»، «شب قبل از سفر»: a day before it.</summary>
    [GeneratedRegex(Begin + @"(?<!(?:" + N + @"|چند|هر|همان|آن|اون|این|همین|از|تا|چندین)\s)(?:(?:صبح|عصر|شب|ظهر)\s+)?(?:روز|شب)\s+(?<k>قبل|پیش|بعد|پس)\s+از\s+(?!آن|این|اون)")] private static partial Regex ADay();
    /// <summary>«فردای جلسه».</summary>
    [GeneratedRegex(Begin + @"(?:صبح\s+)?فردای\s+(?!آن|این|اون|همان)(?=\p{L})")] private static partial Regex NextDay();
    /// <summary>«یک روز بعد از جلسه» where «تاریخ جلسه» is entered.</summary>
    [GeneratedRegex(@"(?<h>یک روز بعد از )(?<x>\p{L}[\p{L}\u200c]*)")] private static partial Regex DayAfter();

    /// <summary>«هفته‌ای یک بار»، «دو روز یک بار».</summary>
    [GeneratedRegex(Begin + @"(?:(?<w>روز|هفته|ماه|سال|ساعت)[\u200c\s]?(?:ی|ای)|(?<!(?:هر|از|تا|ظرف|طی|حداکثر|حداقل|پس\s+از|بعد\s+از)\s)(?<d>" + N + @"\s+" + U + @"))\s+(?:یک|یه|1|۱)[\s\u200c]*(?:بار|دفعه|مرتبه)" + Stop)] private static partial Regex Once();

    /// <summary>«به مدیر سامانه ۶۰ روز، ۳۰ روز و ۷ روز قبل از تاریخ انقضا یادآوری شود».</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛;\n!؟?])\s{0,3})(?<pre>(?:[^\s.؛;!؟?،,][^.؛;\n!؟?،,]{0,59}?)?)" + Begin + @"(?<n>" + N + @")(?:\s+(?<u>" + U + @"))?(?:\s*[،,]\s*(?<n>" + N + @")(?:\s+(?<u>" + U + @"))?){0,5}\s*[،,]?\s*و\s+(?<n>" + N + @")\s+(?<u>" + U + @")\s+(?<k>(?:قبل|پیش|بعد|پس)\s+از|مانده\s+(?:به|تا))\s+(?<rest>[^.؛;\n!؟?]*?" + Tell + @"[^.؛;\n!؟?]*)")] private static partial Regex Several();

    /// <summary>«از تاریخ شروع به کار سه ماه می‌گذرد، بعد …»، «وقتی سه ماه از تاریخ شروع گذشت، …»، «با گذشت سه ماه از تاریخ شروع …».</summary>
    [GeneratedRegex(Begin + @"از\s+(?<x>(?:تاریخ|زمان|روز|سررسید)" + Stop + @"(?:\s+(?!تا\s)[\p{L}\u200c]+){0,4}?)\s+(?<d>" + N + @"\s+" + U + @")\s+(?:که\s+)?(?:می[\s\u200c]?گذرد|گذشت|بگذرد|می[\s\u200c]?گذره|بگذره)\s*[،,]?\s*(?:(?:و\s+)?(?:بعد|سپس|آن[\s\u200c]?وقت|آن[\s\u200c]?گاه)\s+)?")] private static partial Regex Passes();
    [GeneratedRegex(Begin + @"(?:(?:وقتی|زمانی\s+که|هر[\s\u200c]?وقت|بعد\s+از\s+(?:این|آن)[\s\u200c]?که|پس\s+از\s+(?:این|آن)[\s\u200c]?که)\s+(?<d>" + N + @"\s+" + U + @")\s+از\s+(?<x>(?:تاریخ|زمان|روز|سررسید)" + Stop + @"(?:\s+[\p{L}\u200c]+){0,4}?)\s+(?:گذشت|بگذرد|می[\s\u200c]?گذرد|بگذره)|(?:با|بعد\s+از|پس\s+از)\s+گذشت\s+(?<d>" + N + @"\s+" + U + @")\s+از\s+(?<x>(?:تاریخ|سررسید)" + Stop + @"(?:\s+(?!به\s|را\s|و\s)[\p{L}\u200c]+){0,2}?)(?=\s*[،,]))\s*[،,]?\s*")] private static partial Regex Passed();
    /// <summary>«اگر سه روز از تاریخ سررسید گذشت و پرداخت نشد».</summary>
    [GeneratedRegex(@"(?<if>" + Begin + @"(?:اگر|اگه|چنانچه|در\s+صورتی\s+که)\s+)(?<d>" + N + @"\s+" + U + @")\s+از\s+(?<x>(?:تاریخ|زمان|روز|سررسید)" + Stop + @"(?:\s+[\p{L}\u200c]+){0,3}?)\s+(?:گذشت|بگذرد|گذشته\s+بود|گذشته\s+باشد)\s+و\s+(?:هنوز\s+)?(?=[^.،,؛;\n]{0,60}?" + Begin + @"(?:بر|باز)?ن\p{L}+)")] private static partial Regex LongPast();
    /// <summary>«اگر روز بازگشت رسید و تجهیزات برنگشت».</summary>
    [GeneratedRegex(@"(?<if>" + Begin + @"(?:اگر|اگه|چنانچه|در\s+صورتی\s+که|وقتی)\s+)(?:(?:روز|موعد|زمان|تاریخ)\s+)?(?<x>\p{L}[\p{L}\u200c]*(?:\s+[\p{L}\u200c]+)?)\s+(?:رسید|فرا[\s\u200c]?رسید|برسد|فرا[\s\u200c]?برسد)\s+و\s+(?:هنوز\s+)?(?=[^.،,؛;\n]{0,60}?" + Begin + @"(?:بر)?ن\p{L}+)")] private static partial Regex Came();

    /// <summary>«همان روز به کارمند و سه روز بعد به مدیرش یادآوری شود»: each of them told.</summary>
    [GeneratedRegex(Begin + @"(?:همان\s+روز\s+)?(?<a>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,4}?)و\s+(?<d>" + N + @"\s+" + U + @"\s+(?:بعد|دیگر|بعدش))\s+(?:هم\s+)?(?<b>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,4}?)(?<v>" + Tell + @"\s+[^.،,؛;\n]{2,24})")] private static partial Regex Then();

    /// <summary>«اگر تا آن تاریخ پس نداد به خودش و اگر یک هفته بعد هم پس نداد به مدیرش پیام برود»: each told so.</summary>
    [GeneratedRegex(Begin + @"(?<if>(?:اگر|اگه|چنانچه)\s+)(?<c>[^.،,؛;\n]{3,60}?\s(?:بر|باز)?ن\p{L}+)\s+(?<a>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,4}?)و\s+(?:اگر|اگه|چنانچه)\s+(?<c2>[^.،,؛;\n]{3,60}?\s(?:بر|باز)?ن\p{L}+)\s*[،,]?\s*(?<b>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,5}?)(?<v>" + Tell + @"\s+[^.،,؛;\n]{2,24})")] private static partial Regex Twice();

    /// <summary>«در ۲۴ ساعت جواب نداد»، «حداکثر در ۳ روز نظر بدهد»: within.</summary>
    [GeneratedRegex(Begin + @"در\s+(?=" + N + @"\s+" + U + @"\s+(?!گذشته|اخیر|اول|آخر|آینده|بعد|قبل|پیش|نخست|مختلف)[^.،,؛;\n]{0,60}?" + Begin + @"(?:ن\p{L}+|جواب|پاسخ|نظر|انجام|بررسی|تأیید|تایید|رفع|اعلام|تمام|پرداخت|ارسال|تحویل))|(?<=" + Begin + @"حداکثر\s+)در\s+(?=" + N + @"\s+" + U + ")")] private static partial Regex Within();

    /// <summary>The text with its times in the plain ways.</summary>
    public static string Rewrite(string text)
    {
        if (!Any().IsMatch(text)) return text;
        text = Several().Replace(text, m =>
        {
            var units = m.Groups["u"].Captures.Select(c => (c.Index, c.Value)).ToList();
            var last = units[^1].Value;
            var times = m.Groups["n"].Captures.Select((n, i) => (n.Value, Unit: units.FirstOrDefault(u => u.Index > n.Index && (i + 1 == m.Groups["n"].Captures.Count || u.Index < m.Groups["n"].Captures[i + 1].Index)).Value ?? last)).ToList();
            var after = m.Groups["k"].Value[0] is 'ب' || m.Groups["k"].Value.StartsWith("پس", StringComparison.Ordinal);
            if (times.All(t => t.Unit == last) && times.All(t => PersianAmount.TryParse(t.Value, out _)))
                times = [.. after ? times.OrderBy(Amount) : times.OrderByDescending(Amount)];
            return string.Join(". ", times.Select(t => $"{m.Groups["pre"].Value}{t.Value} {t.Unit} {m.Groups["k"].Value} {m.Groups["rest"].Value.Trim()}"));
            static decimal Amount((string Value, string Unit) t) => PersianAmount.TryParse(t.Value, out var n) ? n.Value : 0;
        });
        text = LongPast().Replace(text, m => $"{m.Groups["if"].Value}تا {m.Groups["d"].Value} بعد از {m.Groups["x"].Value} ");
        text = Passed().Replace(text, m => $"{m.Groups["d"].Value} بعد از {m.Groups["x"].Value} ");
        text = Passes().Replace(text, m => $"{m.Groups["d"].Value} بعد از {m.Groups["x"].Value} ");
        text = Came().Replace(text, m => Entered(text, m.Groups["x"].Value) is { } day ? $"{m.Groups["if"].Value}تا {day} " : m.Value);
        text = Then().Replace(text, m => $"{m.Groups["a"].Value}{m.Groups["v"].Value.Trim()} و {m.Groups["d"].Value} {m.Groups["b"].Value}{m.Groups["v"].Value.Trim()}");
        text = Twice().Replace(text, m => $"{m.Groups["if"].Value}{m.Groups["c"].Value} {m.Groups["a"].Value}{m.Groups["v"].Value.Trim()}. {m.Groups["if"].Value}{m.Groups["c2"].Value} {m.Groups["b"].Value}{m.Groups["v"].Value.Trim()}");
        text = ADay().Replace(text, m => $"یک روز {m.Groups["k"].Value} از ");
        text = NextDay().Replace(text, "یک روز بعد از ");
        text = DayAfter().Replace(text, m => m.Groups["x"].Value is not "تاریخ" && Entered(text, m.Groups["x"].Value) is { } day ? m.Groups["h"].Value + day : m.Value);
        text = Once().Replace(text, m => "هر " + (m.Groups["w"].Success ? m.Groups["w"].Value : m.Groups["d"].Value));
        return Within().Replace(text, "ظرف ");
    }

    /// <summary>The day the text calls «تاریخ …» by these words.</summary>
    private static string? Entered(string text, string of)
    {
        of = of.StartsWith("تاریخ ", StringComparison.Ordinal) ? of[6..].Trim() : of.Trim();
        return Regex.IsMatch(text, @"تاریخ\s+" + Regex.Escape(of) + @"(?![\p{L}\u200c])") ? "تاریخ " + of : null;
    }

    /// <summary>A quick look: does it speak of any length of time or day at all?</summary>
    [GeneratedRegex(@"روز|ساعت|هفته|ماه|سال|فردا|سررسید|دقیقه")] private static partial Regex Any();
}
