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
    [GeneratedRegex(Greeting + @"(?:(?:یک|یه)\s+)?" + Flow + @"\s+(?:(?:ساده|کامل|جدید|خوب|کوچک)\s+)?(?:(?:برای|جهت)\s+)?(?<n>" + Few + @")\s+(?:(?:را|رو)\s+)?" + Want, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asked();
    /// <summary>«یک فرایند ساده برای درخواست گواهی: کارمند …».</summary>
    [GeneratedRegex(Greeting + @"(?:یک|یه)\s+" + Flow + @"\s+(?:(?:ساده|کامل|جدید|خوب|کوچک)\s+)?(?:برای|جهت)\s+(?<n>" + Few + @")\s*[:.\n]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex For();
    /// <summary>«می‌خوام فاکتورهای تأمین‌کننده‌ها با یک فرایند پرداخت بشه».</summary>
    [GeneratedRegex(Greeting + @"می[\s\u200c]?خوا\p{L}+\s+(?:که\s+)?(?<n>" + Few + @")\s+(?:با|توی|در|از\s+طریق)\s+(?:یک|یه)\s+" + Flow + @"\s+(?<v>پرداخت|ثبت|پیگیری|انجام|مدیریت|بررسی|تأیید|تایید|رسیدگی|ارسال|صادر|تهیه)\s+(?:می[\s\u200c]?)?(?:بشه|بشود|شود|شوند|بشوند|بشن|کنیم|کنم)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Through();
    /// <summary>«ارزیابی تأمین‌کنندگان را می‌خواهیم مکانیزه کنیم».</summary>
    [GeneratedRegex(Greeting + @"(?<n>" + Few + @")\s+(?:را|رو)\s+می[\s\u200c]?خوا\p{L}+\s+(?:مکانیزه|سیستمی|خودکار|الکترونیکی?|آنلاین|دیجیتالی?|اتوماتیک|از\s+(?:حالت\s+|روی\s+)?کاغذ(?:ی|بازی)?\s+(?:در|خارج|بیرون|بیر)|(?:روی|در|توی|وارد)\s+(?:سامانه|سیستم|نرم[\s\u200c]?افزار)|سامان\s|سر\s+و\s+سامان)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Mechanised();
    /// <summary>«وقتی کسی از پرسنل خرابی سیستم دارد فرم پر کند».</summary>
    [GeneratedRegex(@"وقتی\s+(?:کسی|یکی)\s+از\s+(?:پرسنل|همکاران|کارکنان|کارمندان|کاربران|مشتریان)(?:مان|مون)?\s+(?<n>" + Few + @")\s+(?:دارد|داره|داشت|داشته\s+باشد|داشته\s+باشه|دید|ببیند|خواست|می[\s\u200c]?خواهد|می[\s\u200c]?خواد)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whoever();
    /// <summary>«می‌خواهم وقتی کسی درخواست تعمیر می‌دهد …»، «وقتی مشتری درخواست وام داد …».</summary>
    [GeneratedRegex(@"(?:وقتی|هر[\s\u200c]?وقت|هرگاه)\s+(?:که\s+)?(?:کسی|یکی|کارمند(?:ی)?|همکار(?:ی)?|مشتری|متقاضی|کاربر(?:ی)?|شعبه|پرسنل)\s+(?<n>(?:درخواست|تقاضای?|شکایت)\s+[^\s.،,؛:()]+(?:\s+[^\s.،,؛:()]+){0,2}?)\s+(?:(?:را|رو)\s+)?(?:می[\s\u200c]?دهد|داد|دهد|بدهد|می[\s\u200c]?ده|بده|می[\s\u200c]?کند|کرد|ثبت|داشت|دارد)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Upon();
    /// <summary>«مساعده: کارمند مبلغ را …»، «گزارش حادثه در شعبه: هر کس حادثه را دید …»: what stands before the first colon, on the line of what is done.</summary>
    [GeneratedRegex(@"^\s*(?<n>[^\s.،,؛;:()«»][^.،,؛;:()\n«»]{3,59})\s*:\s*\S", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Before();

    /// <summary>«همکاران می‌توانند درخواست وام بدهند».</summary>
    [GeneratedRegex(@"^\s*[^.،,؛:()\n]{2,40}?\s(?:می[\s\u200c]?توان(?:د|ند)|می[\s\u200c]?تون(?:ه|ن))\s+(?<n>(?:درخواست|تقاضای?)\s+[^\s.،,؛:()]+(?:\s+[^\s.،,؛:()]+){0,2}?)\s+(?:(?:را|رو)\s+)?(?:بده|ثبت|بکن|کن|ارائه|ارسال|داشته)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex May();
    /// <summary>«متقاضی کارت اعتباری نوع کارت را وارد می‌کند»: what is asked for.</summary>
    [GeneratedRegex(@"^\s*(?:متقاضی|متقاضیان|درخواست[\s\u200c]?کننده)\s+(?<n>(?:وام|تسهیلات|کارت|ضمانت[\s\u200c]?نامه|حساب|مرخصی|انتقال|مساعده|بیمه|اعتبار|مجوز|خسارت|حواله|دسته[\s\u200c]?چک)(?:\s+(?:اعتباری|بانکی|نقدی|هدیه|مسکن|ازدواج|ضروری|خودرو|ارزی|ریالی|جاری|خرد|کلان|استعلاجی|استحقاقی|درمانی|تکمیلی))?)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Applicant();
    /// <summary>«مأموریت‌ها به دو صورت داخلی و خارجی هستند»: how many kinds, in the first sentence.</summary>
    [GeneratedRegex(@"^\s*[\p{L}\u200c]+(?:\s+[\p{L}\u200c]+){0,3}?\s+(?:(?:به|در|بر)\s+)?(?:دو|سه|چهار|پنج|شش|چند|[2-6۲-۶])\s+(?:نوع|دسته|گروه|حالت|صورت|شکل|مدل|طبقه|قسم|جور|سطح|رده)(?:ی|ٔ)?(?:[\u200c\s]?(?:ه[\u200c\s]?)?(?:اند|هستند|است))?(?=\s|[:،.]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Kinds();

    [GeneratedRegex(@"^\s*درخواست[\u200c\s]?ها(?:ی)?\s+(?<n>[\p{L}\u200c]+(?:\s+[\p{L}\u200c]+)?)\s+به\s+(?:شکل|صورت)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InForms();

    /// <summary>«فرایند خرید این مراحل را دارد»، «برای استخدام این مراحل لازم است»، «مراحل درخواست وام: …».</summary>
    [GeneratedRegex(Greeting + @"(?:(?:" + Flow + @"|روند|برای|جهت)\s+(?<n>" + Few + @")\s+(?:این|دارای|شامل|به\s+(?:این|ترتیب|شرح)|(?:یک|دو|سه|چهار|پنج|شش|چند|[0-9۰-۹]{1,2})[\s\u200c]*(?:تا\s+)?فرم)\s|(?:مراحل|روند|مسیر|گردش[\s\u200c]*کار)\s+(?<n>" + Few + @")\s*:)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Staged();

    [GeneratedRegex(@"^(?:مراحل|مسیر|روند|روال|گردش[\s\u200c]*کار|جریان[\s\u200c]*کار|چرخه|ترتیب|فرایند|فرآیند|ورک[\s\u200c]?فلو(?:[\s\u200c]?ی)?)(?:\s+(?:کار|فرایند|فرآیند|انجام\s+کار))?(?:\s+|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Lists();
    /// <summary>«سه مرحله‌ای»: how it is, not what it is called.</summary>
    [GeneratedRegex(@"^(?:(?:یک|یه)\s+)?(?:" + Flow + @"\s+)?(?:(?:ساده|کامل|جدید|خوب|کوچک)\s+(?:و\s+)?)?(?:دو|سه|چهار|پنج|شش|هفت|هشت|چند|[0-9۰-۹]{1,2})[\s\u200c]*(?:مرحله|گام)(?:[\s\u200c]*(?:ای|ی))?(?:\s+(?:(?:برای|جهت)\s+)?|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Staged2();

    /// <summary>A name without the words for a list of stages («مراحل درخواست وام» → «درخواست وام»); null where nothing else is left («گردش کار»، «مراحل فرایند»).</summary>
    public static string? Clean(string? name)
    {
        // («درخواست خرید: ۱. ثبت درخواست …»: what follows is its list)
        if (name is not null && ItsList().Match(name) is { Success: true, Index: > 2 } list0) name = name[..list0.Index].Trim();
        if (name is not null && Notice(ComposerText.Words(name).Select(Lexicon.Read).ToList())) return null;
        if (name is not null && Staged2().Match(name) is { Success: true } how) name = name[how.Length..].Trim() is { Length: >= 3 } called ? called : null;
        if (string.IsNullOrWhiteSpace(name) || Lists().Match(name) is not { Success: true } list) return name;
        var rest = name[list.Length..].Trim();
        return rest.Length >= 3 && ComposerText.Words(rest).Length > 0 ? rest : null;
    }

    [GeneratedRegex(@"[:：]\s{0,5}\(?[0-9۰-۹]{1,2}(?:\s{0,3}[.)\-–]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ItsList();

    private static readonly HashSet<string> Notices = Lexicon.Set("توجه نکته مهم فوری یادداشت تذکر هشدار پیوست ضمیمه توضیح توضیحات ملاحظات محرمانه سلام خلاصه تاریخ مورخ");

    /// <summary>A person's name begins so («خانم رضایی»).</summary>
    internal static bool Somebody(string word) => word is "اقای" or "اقا" or "خانم" or "خانوم" or "جناب" or "سرکار";

    /// <summary>«توجه: …»، «نکته مهم: …»، «۱۴۰۵/۰۲/۰۱: …»: what a remark is headed by, or a day; no process is called so.</summary>
    internal static bool Notice(IReadOnlyList<string> words) => words.Count > 0 && (words.Count <= 3 && words.All(w => Notices.Contains(w) || w is "و" or "قابل" or "مهمه" || w.All(char.IsDigit)) || words.All(w => !w.Any(char.IsLetter)));

    /// <summary>The name given, else the one the reading found, else how the person asks for it («یه فرم ضمانت‌نامه می‌خوام با گردش کارش»), else the form that is filled in first.</summary>
    public static string Settle(string? read, string? given, string description, ProcessReading reading)
    {
        if (!string.IsNullOrWhiteSpace(given)) return given.Trim();
        var form = reading.Passages.FirstOrDefault(p => p.Act == Act.Start) is { } begun ? reading.FormOf(begun) : null;
        // (what the first form is called is less than what the person calls the whole)
        if (!string.IsNullOrWhiteSpace(read) && ComposerText.Words(read)[0] is not ("یک" or "یه") && (form is null || ComposerText.Norm(read) != ComposerText.Norm(form))) return read;
        // («فرم شماره ۲»، «فرم A»: no name of a process)
        return Of(description) ?? (form is not null && form.Length > 2 && !form.StartsWith("شماره", StringComparison.Ordinal) ? form : null) ?? read ?? "";
    }

    /// <summary>The name a description asks for in its opening words; null when they say none.</summary>
    public static string? Of(string description)
    {
        var text = PlainText.Letters(description);
        if (text.Length > 600) text = text[..600];
        if (Through().Match(text) is { Success: true } through && Named(through.Groups["n"].Value) is { } what) return PlanParser.Short($"{(through.Groups["v"].Value == "صادر" ? "صدور" : through.Groups["v"].Value)} {what}", 120);
        foreach (var asked in new[] { Asked(), For(), Mechanised(), Whoever(), Upon(), Staged(), Before() })
            if (asked.Match(text) is { Success: true } m && Named(m.Groups["n"].Value) is { } name) return name;
        if (May().Match(text) is { Success: true } may && Named(may.Groups["n"].Value) is { } asks) return asks;
        if (Applicant().Match(text) is { Success: true } applies) return "درخواست " + PersianText.Clean(applies.Groups["n"].Value).Trim();
        // («مأموریت‌ها به دو صورت داخلی و خارجی هستند. …»)
        if (Kinds().Match(text) is { Success: true } kinds && KindsText.Thing(kinds.Value) is { } thing) return Named(thing);
        // («درخواست‌های تجهیزات به شکل خرید نو، تعمیر یا جابجایی ثبت می‌شود»)
        return InForms().Match(text) is { Success: true } forms ? Named("درخواست " + forms.Groups["n"].Value) : null;
    }

    /// <summary>These words as a name: a few, no verb, nobody who does something, no heading of a list («مرحله اول»، «کارمند»).</summary>
    private static string? Named(string words)
    {
        var name = PersianText.Clean(words).Trim();
        name = Lead().Replace(name, "", 1);
        // («درخواست‌های پشتیبانی دو دسته‌اند: …»)
        name = KindsText.Thing(name) ?? name;
        if (Clean(name) is not { } bare) return null;
        name = bare;
        var said = ComposerText.Words(name).Select(Lexicon.Read).ToList();
        if (said.Count is 0 or > 9 || said.Count == 1 && said[0].Length < 4) return null;
        // («یک فرایند برای خانم رضایی می‌خواهم»: for whom)
        if (Somebody(said[0])) return null;
        if (said.Any(w => Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "را" or "رو" or "که" or "باید" or "اگر" or "وقتی")) return null;
        if (said[0] is "فرمها" || said is ["فرم", "ها" or "های", ..]) return null;
        // («ثبت درخواست: کارمند»: its first stage)
        if (said is ["ثبت", "درخواست"] or ["ثبت", "اولیه"] or ["درخواست"] or ["شروع", ..]) return null;
        if (said[0] is "مرحله" or "گام" or "قدم" or "مراحل" or "فیلدها" or "فیلدهای" or "شرح" or "توضیح" or "نام" or "عنوان" or "موضوع" or "هدف" or "من" or "ما" or "این" or "ان" or "کار" or "داشته" or "نوع" or "انواع" or "اولویت" or "اولویتها" or "گزینه" or "گزینهها" or "گزینههای" || said[^1] is "به" or "از" or "در" or "با" or "و" or "برای" or "تا" or "یا") return null;
        // («کارمند: مبلغ را وارد می‌کند»: who does it, no name)
        return Lexicon.Applicants.Concat(Lexicon.Anyone).Any(a => a.Length == said.Count && a.SequenceEqual(said)) || Lexicon.TitleHeads.Contains(said[0]) || said.Count <= 3 && (Lexicon.Jobs.Contains(said[0]) || Lexicon.Calling(said[0]) || Lexicon.Doer(said[0]) || said[0] is "واحد" or "اداره" or "بخش" or "گروه" or "کمیته" or "کمیسیون") ? null : PlanParser.Short(name, 120);
    }

    [GeneratedRegex(@"^(?:(?:یک|یه)\s+)?(?:" + Flow + @"\s+)?(?:(?:ساده|کامل|جدید|خوب|کوچک)\s+)?(?:(?:برای|جهت)\s+)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Lead();
}
