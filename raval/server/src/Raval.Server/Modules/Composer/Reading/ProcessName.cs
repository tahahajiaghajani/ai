using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The process's name from how the person asks for it, where the text as it is read holds none (docs/spec/COMPOSER.md §2.1): «ورکفلوی خرید تجهیزات می‌خواهم که …»،
/// «یه فرم ضمانت‌نامه می‌خوام با گردش کارش»، «می‌خوام فاکتورها با یک فرایند پرداخت بشه»، «ارزیابی تأمین‌کنندگان را می‌خواهیم مکانیزه کنیم»، «مساعده: کارمند …». Only the opening
/// words are looked at, and a name is a few words with no verb in them.
/// </summary>
internal static partial class ProcessName
{
    private const string Flow = @"(?:فرم(?:ی)?|ورک[\s\u200c]?فلو(?:[\s\u200c]?ی)?|فرایندی?|فرآیندی?|گردش[\s\u200c]*کاری?|روال(?:ی)?|پروسه|سیستم(?:ی)?)";
    private const string Want = @"(?:می[\s\u200c]?خوا\p{L}+|لازم\s+دار\p{L}+|نیاز\s+دار\p{L}+|بساز\p{L}*|درست\s+کن\p{L}*|طراحی\s+کن\p{L}*|ایجاد\s+کن\p{L}*|تعریف\s+کن\p{L}*)";
    private const string Greeting = @"^\s*(?:سلام[\s،,.!]*)?(?:لطفا[\p{M}]*\s+)?(?:من\s+)?";
    private const string Few = @"[^\s.،,؛;:()«»][^.،,؛;:()\n«»]{1,59}?";

    /// <summary>«ورکفلوی خرید تجهیزات می‌خواهم»، «یه فرم ضمانت‌نامه می‌خوام»، «فرم تسویه حساب را می‌خواهم: …».</summary>
    [GeneratedRegex(Greeting + @"(?:(?:یک|یه)\s+)?" + Flow + @"\s+(?:(?:ساده|کامل|جدید|خوب|کوچک)\s+)?(?:(?:برای|جهت)\s+)?(?<n>" + Few + @")\s+(?:(?:را|رو)\s+)?" + Want)] private static partial Regex Asked();
    /// <summary>«یک فرایند ساده برای درخواست گواهی: کارمند …».</summary>
    [GeneratedRegex(Greeting + @"(?:یک|یه)\s+" + Flow + @"\s+(?:(?:ساده|کامل|جدید|خوب|کوچک)\s+)?(?:برای|جهت)\s+(?<n>" + Few + @")\s*[:.\n]")] private static partial Regex For();
    /// <summary>«می‌خوام فاکتورهای تأمین‌کننده‌ها با یک فرایند پرداخت بشه».</summary>
    [GeneratedRegex(Greeting + @"می[\s\u200c]?خوا\p{L}+\s+(?:که\s+)?(?<n>" + Few + @")\s+(?:با|توی|در|از\s+طریق)\s+(?:یک|یه)\s+" + Flow + @"\s+(?<v>پرداخت|ثبت|پیگیری|انجام|مدیریت|بررسی|تأیید|تایید|رسیدگی|ارسال|صادر|تهیه)\s+(?:می[\s\u200c]?)?(?:بشه|بشود|شود|شوند|بشوند|بشن|کنیم|کنم)")] private static partial Regex Through();
    /// <summary>«ارزیابی تأمین‌کنندگان را می‌خواهیم مکانیزه کنیم».</summary>
    [GeneratedRegex(Greeting + @"(?<n>" + Few + @")\s+(?:را|رو)\s+می[\s\u200c]?خوا\p{L}+\s+(?:مکانیزه|سیستمی|خودکار|الکترونیکی?|آنلاین|دیجیتالی?|اتوماتیک)")] private static partial Regex Mechanised();
    /// <summary>«وقتی کسی از پرسنل خرابی سیستم دارد فرم پر کند».</summary>
    [GeneratedRegex(@"وقتی\s+(?:کسی|یکی)\s+از\s+(?:پرسنل|همکاران|کارکنان|کارمندان|کاربران|مشتریان)(?:مان|مون)?\s+(?<n>" + Few + @")\s+(?:دارد|داره|داشت|داشته\s+باشد|داشته\s+باشه|دید|ببیند|خواست|می[\s\u200c]?خواهد|می[\s\u200c]?خواد)(?!\p{L})")] private static partial Regex Whoever();
    /// <summary>«مساعده: کارمند مبلغ را …»، «گزارش حادثه در شعبه: هر کس حادثه را دید …»: what stands before the first colon, on the line of what is done.</summary>
    [GeneratedRegex(@"^\s*(?<n>[^\s.،,؛;:()«»][^.،,؛;:()\n«»]{3,59})\s*:\s*\S")] private static partial Regex Before();

    /// <summary>«فرایند خرید این مراحل را دارد»، «برای استخدام این مراحل لازم است»، «مراحل درخواست وام: …».</summary>
    [GeneratedRegex(Greeting + @"(?:(?:" + Flow + @"|روند|برای|جهت)\s+(?<n>" + Few + @")\s+(?:این|دارای|شامل|به\s+(?:این|ترتیب|شرح))\s|(?:مراحل|روند|مسیر|گردش[\s\u200c]*کار)\s+(?<n>" + Few + @")\s*:)")] private static partial Regex Staged();

    [GeneratedRegex(@"^(?:مراحل|مسیر|روند|روال|گردش[\s\u200c]*کار|جریان[\s\u200c]*کار|چرخه|ترتیب|فرایند|فرآیند)(?:\s+(?:کار|فرایند|فرآیند|انجام\s+کار))?(?:\s+|$)")] private static partial Regex Lists();

    /// <summary>A name without the words for a list of stages («مراحل درخواست وام» → «درخواست وام»); null where nothing else is left («گردش کار»، «مراحل فرایند»).</summary>
    public static string? Clean(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || Lists().Match(name) is not { Success: true } list) return name;
        var rest = name[list.Length..].Trim();
        return rest.Length >= 3 && ComposerText.Words(rest).Length > 0 ? rest : null;
    }

    /// <summary>The name a description asks for in its opening words; null when they say none.</summary>
    public static string? Of(string description)
    {
        var text = PlainText.Letters(description);
        if (text.Length > 600) text = text[..600];
        if (Through().Match(text) is { Success: true } through && Named(through.Groups["n"].Value) is { } what) return PlanParser.Short($"{(through.Groups["v"].Value == "صادر" ? "صدور" : through.Groups["v"].Value)} {what}", 120);
        foreach (var asked in new[] { Asked(), For(), Mechanised(), Whoever(), Staged(), Before() })
            if (asked.Match(text) is { Success: true } m && Named(m.Groups["n"].Value) is { } name) return name;
        return null;
    }

    /// <summary>These words as a name: a few, no verb, nobody who does something, no heading of a list («مرحله اول»، «کارمند»).</summary>
    private static string? Named(string words)
    {
        var name = PersianText.Clean(words).Trim();
        name = Lead().Replace(name, "", 1);
        if (Clean(name) is not { } bare) return null;
        name = bare;
        var said = ComposerText.Words(name).Select(Lexicon.Read).ToList();
        if (said.Count is 0 or > 9 || said.Count == 1 && said[0].Length < 4) return null;
        if (said.Any(w => Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "را" or "رو" or "که" or "باید" or "اگر" or "وقتی")) return null;
        if (said[0] is "مرحله" or "گام" or "قدم" or "مراحل" or "فیلدها" or "فیلدهای" or "شرح" or "توضیح" or "نام" or "عنوان" or "موضوع" or "هدف" or "من" or "ما" or "این" or "ان" or "کار" or "داشته" || said[^1] is "به" or "از" or "در" or "با" or "و" or "برای" or "تا" or "یا") return null;
        // («کارمند: مبلغ را وارد می‌کند»: who does it, no name)
        return Lexicon.Applicants.Concat(Lexicon.Anyone).Any(a => a.Length == said.Count && a.SequenceEqual(said)) || Lexicon.TitleHeads.Contains(said[0]) || said.Count <= 3 && (Lexicon.Jobs.Contains(said[0]) || Lexicon.Calling(said[0]) || Lexicon.Doer(said[0]) || said[0] is "واحد" or "اداره" or "بخش" or "گروه" or "کمیته" or "کمیسیون") ? null : PlanParser.Short(name, 120);
    }

    [GeneratedRegex(@"^(?:(?:یک|یه)\s+)?(?:" + Flow + @"\s+)?(?:(?:ساده|کامل|جدید|خوب|کوچک)\s+)?(?:(?:برای|جهت)\s+)?")] private static partial Regex Lead();
}
