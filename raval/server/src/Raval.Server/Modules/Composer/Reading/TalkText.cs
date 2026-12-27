using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// How people talk while they tell a process (docs/spec/COMPOSER.md §2.1): «می‌ره کمیته مسکن، نه صبر کن، قبلش رئیس اداره خودش باید بگه لازمه، بعد کمیته …»، «هر کی هم که بهش خونه ندادیم خبرش کنید و بگید چرا»،
/// «کلید رو توی هر دو حالت سرایدار تحویل می‌ده»، «یک ماه یا کمتره دیگه شلوغش نکن». Told in the order it is done, and without what is only said to whoever listens.
/// </summary>
internal static partial class TalkText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string S = @"\s{1,3}";
    /// <summary>A few words of one clause.</summary>
    private const string Some = @"[^.؛\n،,()]";
    private const string Wait = @"(?:نه" + S + @")?(?:صبر" + S + @"کن(?:ید|ین)?|وایسا(?:ید|ین)?|ببخشید|ی[هک]" + S + @"لحظه|اشتباه" + S + @"(?:گفتم|شد)|نه)";
    private const string First = @"(?:قبلش|قبل" + S + @"از" + S + @"(?:آن|ان|اون|این|اونجا)|پیش" + S + @"از" + S + @"(?:آن|این)|اولش|اول)";

    /// <summary>«می‌ره کمیته مسکن، نه صبر کن، قبلش …»: what goes before it is told after it.</summary>
    [GeneratedRegex(Begin + @"(?:می[\s\u200c]?(?:ره|رود|رن|روند)|بره|برود|ارجاع" + S + @"می[\s\u200c]?شود|فرستاده" + S + @"می[\s\u200c]?شود)" + S + @"(?:(?:به|برای|پیش|نزد|دست)" + S + @")?(?<w>" + Some + @"{3,40}?)\s{0,3}[،,]\s{0,3}" + Wait + @"\s{0,3}[،,]?\s{0,3}(?:که" + S + @")?" + First + S, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex GoesAfter();
    /// <summary>«کمیته تأیید می‌کند، نه صبر کن، قبلش مدیر مالی نظر می‌دهد».</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n]|بعد|سپس)\s{0,3})(?<a>" + Some + @"{6,90}?\s(?:می[\s\u200c]?(?:کند|کنه|کنند|کنن|دهد|ده|دهند|دن|زند|زنه|نویسد|نویسه|گیرد|گیره)|کند|کنه))\s{0,3}[،,.]\s{0,3}" + Wait + @"\s{0,3}[،,]?\s{0,3}(?:که" + S + @")?" + First + S + @"(?<b>[^.؛\n]{6,200}?)(?=\s{0,3}[،,]\s{0,3}(?:و" + S + @")?(?:بعد|سپس|بعدش)" + End + @"|\s{0,3}(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex DoneAfter();

    /// <summary>«رئیس اداره‌اش باید بگه این آدم واقعا لازمه»: that is his approval.</summary>
    [GeneratedRegex(Begin + @"(?:باید|بایستی)" + S + @"(?:بگ(?:ه|ن)|بگو(?:ید|یند)|تشخیص" + S + @"بده(?:د|ند)?|گواهی" + S + @"(?:کند|کنه|بده(?:د)?))" + S + @"(?:که" + S + @")?(?<c>" + Some + @"{0,70}?)(?:لازم(?:ه|" + S + @"(?:است|هست|دارد|داره))|ضروری(?:ه|" + S + @"است)|درست(?:ه|" + S + @"است)|بلامانع(?:ه|" + S + @"است)|(?:مشکلی|اشکالی|مانعی|ایرادی)" + S + @"(?:نداره|ندارد|نیست|وجود" + S + @"ندارد)|موافق(?:ه|م|" + S + @"است)|صلاح(?:ه|" + S + @"است)|اوکی(?:ه|" + S + @"است))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex MustSay();
    [GeneratedRegex(Begin + @"(?:چی|چه|چیست|چند|چقدر|کجا|کی|کدام|کدوم|چرا|چطور|یا)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asks();

    /// <summary>«هر کی هم که بهش خونه ندادیم محترمانه خبرش کنید و بگید چرا»: of every refusal.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n])\s{0,3})(?:و" + S + @")?(?:به" + S + @")?هر[\s\u200c]?(?:کی|کس|کسی|کدام)" + S + @"(?:هم" + S + @")?(?:که" + S + @")?" + Some + @"{0,60}?(?:ندادیم|نداد(?:ند|ن)?|رد(?:ش)?" + S + @"(?:شد|کردیم|کردند|کردن)|(?:قبول|موافقت|تأیید|تایید|پذیرفته)" + S + @"ن(?:شد|کردیم|کردند)|نپذیرفتیم)" + End + @"\s{0,3}[،,]?\s{0,3}" + Some + @"{0,30}?(?:خبرش" + S + @"کن(?:ید|ین)?|(?:خبر|اطلاع)" + S + @"(?:بد(?:ید|ین|ه)|بدهید|داده" + S + @"شود|بدیم|بدهیم)|بگ(?:ید|ین|ویید|یم|وییم))" + End
        + @"(?<y>\s{0,3}(?:و" + S + @")?(?:بهش" + S + @")?(?:بگ(?:ید|ین|ویید|یم|وییم)" + S + @"(?:که" + S + @")?چرا|" + Some + @"{0,12}?(?:علت|دلیل)(?:ش|" + S + @"آن|" + S + @"رد)?" + S + @"(?:را|رو|هم)" + Some + @"{0,20}))?(?=\s{0,3}(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Refused();

    /// <summary>«کلید رو توی هر دو حالت سرایدار تحویل می‌ده»: the case first.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n])\s{0,3})(?<o>" + Some + @"{2,40}?" + S + @"(?:را|رو))" + S + @"(?:در|تو|توی)" + S + @"(?<n>هر" + S + @"(?:دو|سه|چهار)" + S + @"(?:حالت|صورت|مورد))" + S, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Either();

    /// <summary>«چند تا عکس از وضع خونه می‌ذاره»، «یه عکس هم از دستگاه می‌گیرد و می‌گذارد».</summary>
    [GeneratedRegex(Begin + @"(?<n>چند(?:[\s\u200c]?تا|ین)?|دو" + S + @"سه" + S + @"تا|یکی" + S + @"دو" + S + @"تا|ی[هک])" + S + @"(?<p>عکس|تصویر|فیلم)" + S + @"(?:هم" + S + @")?از" + S + @"(?<x>" + Some + @"{2,40}?)" + S + @"(?:هم" + S + @")?(?:(?:می[\s\u200c]?|ب)?(?:ذار(?:ه|ن)|گذار(?:د|ند)|فرست(?:ه|د|ند))|(?:پیوست|ضمیمه|بارگذاری)" + S + @"(?:می[\s\u200c]?|ب)?کن(?:د|ه|ند))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Photos();

    /// <summary>«یک ماه یا کمتره»، «۵ نفر یا بیشتر باشد».</summary>
    [GeneratedRegex(Begin + @"(?<n>(?:یک|یه|دو|سه|چهار|پنج|شش|ده|بیست|سی|[0-9۰-۹]{1,4})" + S + @"(?:(?:هزار|میلیون|میلیارد)" + S + @")?(?:ماه|روز|هفته|سال|ساعت|نفر|عدد|تا|تومان|تومن|ریال|درصد))" + S + @"(?:یا|و)" + S + @"(?<c>کمتر|بیشتر|بالاتر|پایین[\s\u200c]?تر)(?:ه|" + S + @"(?:است|هست|باشد|باشه|بود|شد))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OrLess();

    /// <summary>«بیشتر از یک ماه که شد می‌ره کمیته»، «کمتر از ۵ نفر که بود …»: a case, for all that the sentence tells.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n])\s{0,3}(?:(?:و|ولی|اما|حالا)" + S + @")?)(?<c>(?:(?:مبلغ|مدت|تعداد|رقم)(?:ش)?" + S + @")?(?:بیشتر|کمتر|بالاتر|بیش|پایین[\s\u200c]?تر)" + S + @"از" + S + Some + @"{2,40}?)" + S + @"که" + S + @"(?:شد|بشه|بود|باشد|باشه)\s{0,3}[،,]?\s{0,3}(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WhenMore();

    /// <summary>«یه پیام بره که به فکر تخلیه باشن»: to those it is about.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<m>(?:ی[هک]" + S + @")?(?:پیامک?|خبر|یادآوری|هشدار)" + S + @"(?:هم" + S + @")?(?:بره|برود|بیاد|بیاید|ارسال" + S + @"(?:شود|بشه)|داده" + S + @"(?:شود|بشه)))" + S + @"(?=که" + S + Some + @"{2,60}?(?:باشن|باشند|کنن|کنند|بدن|بدهند|برن|بروند|بیان|بیایند)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ToThem();

    /// <summary>What is only said to whoever listens.</summary>
    [GeneratedRegex(@"(?:\s{0,3}[،,]?\s{0,3})(?<![\p{L}\u200c])(?:دیگ(?:ه|ر)" + S + @")?(?:شلوغش" + S + @"نکن(?:ید|ین)?|سخت(?:ش)?" + S + @"نگیر(?:ید|ین)?|معطلش" + S + @"نکن(?:ید|ین)?|پیچیده[\s\u200c]?(?:اش|ش)?" + S + @"نکن(?:ید|ین)?|طولش" + S + @"ند(?:ه|ید|ین|هید)|خودت" + S + @"(?:می[\s\u200c]?دونی|درستش" + S + @"کن))" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Asides();
    [GeneratedRegex(@"(?<=(?:^|[.؛\n])\s{0,3})(?:آهان|آها|اهان|راستی|اوه|عه|خب|اینم" + S + @"بگم|یادم" + S + @"رفت(?:" + S + @"بگ(?:م|ویم))?|(?>" + S + @")|[،,]){2,8}(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Forgot();

    /// <summary>The text told in order; the same text where it is.</summary>
    /// <param name="notes">What is said of a refusal and is always so.</param>
    public static string Rewrite(string text, List<string> notes)
    {
        text = Forgot().Replace(text, m => m.Value.Contains("یادم", StringComparison.Ordinal) || m.Value.Contains("بگم", StringComparison.Ordinal) ? "" : m.Value);
        text = Asides().Replace(text, "");
        text = OrLess().Replace(text, m => $"{(m.Groups["c"].Value is "کمتر" || m.Groups["c"].Value.StartsWith("پایین", StringComparison.Ordinal) ? "حداکثر" : "حداقل")} {m.Groups["n"].Value} باشد");
        for (var pass = 0; pass < 3 && GoesAfter().Match(text) is { Success: true } m; pass++)
        {
            var (whom, rest) = (m.Groups["w"].Value.Trim(), text[(m.Index + m.Length)..]);
            var stop = rest.IndexOfAny(['.', '\n', '؛']) is >= 0 and var at ? at : rest.Length;
            // («بعد کمیته …»: it, by its first word; else it is told at the end of the sentence)
            var again = Patterns.Match(rest[..stop], @"(?:بعد(?:ش)?|سپس)" + S + "(?:(?:می[\\s\\u200c]?(?:ره|رود))" + S + ")?" + Regex.Escape(whom.Split(' ')[0]) + End);
            var told = again.Success && !rest[again.Index..].StartsWith(again.Value + whom[whom.Split(' ')[0].Length..], StringComparison.Ordinal) ? again.Value + whom[whom.Split(' ')[0].Length..] : null;
            text = text[..m.Index] + (told is not null ? rest[..again.Index] + told + rest[(again.Index + again.Length)..] : again.Success ? rest : $"{rest[..stop]}، بعد به {whom} می‌رود{rest[stop..]}");
        }
        text = DoneAfter().Replace(text, m => $"{m.Groups["b"].Value.Trim()}، بعد {m.Groups["a"].Value.Trim()}");
        text = MustSay().Replace(text, m => Asks().IsMatch(m.Groups["c"].Value) ? m.Value : "باید تأیید کند");
        text = WhenMore().Replace(text, "اگر ${c} باشد، ");
        text = ToThem().Replace(text, m =>
        {
            // («برای مدیر مالی یه پیام بره که …»: said to whom)
            var said = text[(text.LastIndexOfAny(['.', '؛', '\n', '،'], Math.Max(0, m.Index - 1)) + 1)..m.Index];
            if (Patterns.Matches(said, Begin + "(?:به|برای)" + S + @"(?<w>[\p{L}\u200c]+)").Any(x => ComposerText.Norm(x.Groups["w"].Value) is var w && (Lexicon.TitleHeads.Contains(w) || Lexicon.Jobs.Contains(w) || Lexicon.People(w) || Lexicon.Applicants.Any(a => a[0] == w) || w is "او" or "خودش" or "همه" or "مشتری"))) return m.Value;
            notes.Add($"شرح نمی‌گوید «{m.Groups["m"].Value}» به چه کسی؛ گیرندهٔ آن آغازکننده گذاشته شد.");
            return $"به متقاضی {m.Groups["m"].Value} ";
        });
        text = Refused().Replace(text, m =>
        {
            if (m.Groups["y"].Success && !notes.Contains(ProcessReading.ReasonAsked)) notes.Add(ProcessReading.ReasonAsked);
            return "در صورت رد، به متقاضی اطلاع داده می‌شود";
        });
        text = Either().Replace(text, m => $"در {m.Groups["n"].Value} {m.Groups["o"].Value} ");
        return Photos().Replace(text, m => $"{m.Groups["p"].Value}{(m.Groups["n"].Value is "یه" or "یک" ? "" : "‌های")} {m.Groups["x"].Value} را پیوست می‌کند");
    }
}
