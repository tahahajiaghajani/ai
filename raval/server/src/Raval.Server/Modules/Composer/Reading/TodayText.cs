using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// How it goes today, told before what is wanted (docs/spec/COMPOSER.md §2.1): «الان خودپرداز که خراب می‌شود من به پشتیبانی زنگ می‌زنم … چیزی که می‌خواهیم این است که متصدی …»، «هر بار به من زنگ می‌زنند. از این
/// به بعد رئیس واحد …»، «مشکل ما این است که … می‌گویند ندیدیم، پس …». None of it is a step of the process; a note says what was passed over. Who writes («من کارشناس رفاهم و …»، «من که رئیس حراستم») is kept: the text
/// speaks of what they do afterwards.
/// </summary>
internal static partial class TodayText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string Want = @"می[\s\u200c]?خوا(?:هیم|هم|ایم|یم|م)";

    /// <summary>What is wanted begins here.</summary>
    [GeneratedRegex(Begin + @"(?:" + Want + @"\s+(?:که\s+)?)?(?:(?:(?:آن|اون)\s?)?(?:چیزی|کاری|آنچه|انچه)\s+که\s+(?:ما\s+|من\s+)?(?:" + Want + @"|لازم\s+داریم|نیاز\s+داریم|مد\s?نظر(?:مان|مون|م)?(?:\s+است)?)\s+(?:این\s+است|این\s+هست|اینه|این)\s*(?:که\s+|:\s*)?|از\s+(?:این|حالا|الان|امروز|این\s+پس)\s+به\s+بعد\s*[،,]?\s*|از\s+این\s+پس\s*[،,]?\s*|(?:حالا|برای\s+همین|بنابراین|به\s+همین\s+(?:دلیل|خاطر)|پس)\s+(?:ما\s+|من\s+)?" + Want + @"\s+(?:که\s+)?|(?:ما|من)\s+(?:در\s+[\p{L}\u200c]+(?:\s[\p{L}\u200c]+)?\s+)?" + Want + @"\s+(?:که\s+)?(?=(?:خودش|خودشان|هر|فقط)\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Wanted();
    /// <summary>Words of how it goes now, and of what is wrong with it.</summary>
    [GeneratedRegex(Begin + @"(?:الان|الآن|در\s+حال\s+حاضر|در\s+حال[\s\u200c]?حاضر|فعلا|فعلاً|تا\s+(?:حالا|الان|کنون)|تاکنون|هر\s+(?:بار|دفعه|سال)|همیشه|قبلا|قبلاً|مشکل(?:مان|مون|م)?|درد|گرفتاری|دردسر|دردسرها|شکایت\s+دار(?:یم|م)|گله|دلخوری|کلافه|سردرگم|گم\s+می[\s\u200c]?(?:شود|شه)|نمی[\s\u200c]?دان(?:د|یم|م|ند)|نمی[\s\u200c]?دون(?:ه|یم|م|ن)|معلوم\s+نیست|خوب\s+نیست|غر\s+می|ندیدیم)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Now();
    /// <summary>«مشکل ما این است که … ندیدیم، پس …»، «درد من این است که پوشه می‌رود و برنمی‌گردد».</summary>
    [GeneratedRegex(Begin + @"(?:مشکل|درد|گرفتاری|دغدغه)(?:\s?(?:ما|من|اصلی|اصلی\s+ما|مان|مون|م))?\s+(?:این\s+است|این\s+هست|اینه|این)\s+که\s+(?<x>[^.\n]{3,240}?)(?:\s*[،,]\s*(?:پس|بنابراین|برای\s+همین|به\s+همین\s+(?:دلیل|خاطر))\s+|(?=\s*(?:[.\n]|$)))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Trouble();
    [GeneratedRegex(@"[^.؟?!\n]+[.؟?!\n]*\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    /// <summary>«فرض کنید مشتری زنگ می‌زند …»: how a case comes about.</summary>
    [GeneratedRegex(@"^\s*(?:مثلا\s+|مثلاً\s+)?فرض\s+کن(?:ید|ین)?\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Suppose();
    /// <summary>«من کارشناس رفاهم و …»، «من که رئیس حراستم»، «بنده مسئول بایگانی راکد هستم و …».</summary>
    [GeneratedRegex(Begin + @"(?:من|بنده|اینجانب)\s+(?<k>که\s+)?(?<t>[\p{L}\u200c]+(?:\s(?!(?:و|که|از|در|به|تا)\s)[\p{L}\u200c]+){0,4}?)(?:\u200cام|(?<!\u200cا)\u200c?م|\s+هستم)(?=\s*(?:[،,.؛\n]|$)|\s)(?<a>\s*(?:[،,]|و" + End + @"))?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IAm();
    /// <summary>«از این به بعد | این‌طور باشد: …»، «… | همه‌جا به این ترتیب انجام شود. …».</summary>
    [GeneratedRegex(@"^\s*(?:(?:همه[\s\u200c]?جا|کار|کارها|روال|همه[\s\u200c]?چیز)\s+)?(?:این[\s\u200c]?(?:طور|طوری|گونه|جور|جوری)|به\s+(?:این|همین)\s+(?:شکل|ترتیب|صورت|روش))\s*(?:باشد|باشه|شود|بشه|انجام\s+(?:شود|بشه|گیرد))\s*[:.،]?\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex LikeThis();
    [GeneratedRegex(@"^\s*(?:خودش|خودشان|خودشون|خود\s+(?:او|ایشان|همکار|همکارمان|کارمند))\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Himself();

    /// <summary>«روال اسقاط وسایل قدیمی را به ترتیب می‌نویسم:»: what the text is about, and nothing anybody writes in the case.</summary>
    [GeneratedRegex(@"^\s*(?:(?:من|ما|حالا|پس)\s+)?(?<x>(?:روال|فرایند|فرآیند|مراحل|گردش\s+کار|ترتیب|نحوه|روند|جریان|داستان|ماجرا|موضوع)[^.\n:؛]{2,90}?)\s+(?:را|رو)\s+(?:(?:برای(?:تان|تون|ت|\s+شما)|به\s+ترتیب|مرحله\s+به\s+مرحله|این[\s\u200c]?طور|این[\s\u200c]?طوری|در\s+زیر|در\s+ادامه|خلاصه|کامل|اینجا|یکی[\s\u200c]?یکی)\s+){0,3}(?:می[\s\u200c]?نویس(?:م|یم)|نوشت(?:م|ه[\s\u200c]?ام)|می[\s\u200c]?گ(?:ویم|م|وییم|یم)|(?:توضیح|شرح)\s+می[\s\u200c]?(?:دهم|دم|دهیم|دیم)|تعریف\s+می[\s\u200c]?کن(?:م|یم)|عرض\s+می[\s\u200c]?کن(?:م|یم)|آورده[\s\u200c]?ام)\s*[:.؛]\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Told();

    /// <summary>«بقیه‌اش خودش برود جلو»: that it is a process.</summary>
    [GeneratedRegex(@"(?<!\s)\s{0,3}[،,.؛]?\s{0,3}(?:و\s{1,3})?بقیه(?:[\s\u200c]?(?:اش|ش|ی\s+(?:کار|آن|مراحل)))?\s+(?:هم\s+)?(?:(?:خودش|خودکار|سیستمی|خود[\s\u200c]?به[\s\u200c]?خود)\s+)(?:(?:باید\s+)?(?:بره|برود|می[\s\u200c]?ره|می[\s\u200c]?رود)\s+(?:جلو|پیش)|(?:جلو|پیش)\s+(?:بره|برود|می[\s\u200c]?ره|می[\s\u200c]?رود)|انجام\s+(?:بشه|شود))(?=\s*(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ByItself();
    /// <summary>«رئیس صندوق خودمون»: ours, as all of them are.</summary>
    [GeneratedRegex(@"(?<=" + Begin + @"(?!(?:برای|باید|سپس|بعد|هم|اگر|اگه|چون|وقتی|که|از|به|با|را|رو|و|یا|در|تا)\s)[\p{L}\u200c]{3,}\s)خود(?:مان|مون)\s+(?!(?:را|رو|هم|می|باید)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Ours();

    /// <summary>The text from what is wanted on; the same text where it tells of nothing else.</summary>
    public static string Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, List<string> notes)
    {
        text = Ours().Replace(ByItself().Replace(Told().Replace(text, "${x}:\n", 1), ""), "");
        var (me, now) = Writer(text, names);
        var passed = new List<string>();
        // «الان … . چیزی که می‌خواهیم این است که …»: all before it, where it tells how it goes now
        if (Wanted().Matches(now).FirstOrDefault(m => m.Index > 12 && Now().IsMatch(now[..m.Index])) is { } wanted && now.Length - wanted.Index - wanted.Length > 40)
        {
            passed.Add(now[..wanted.Index].Trim());
            now = LikeThis().Replace(Himself().Replace(now[(wanted.Index + wanted.Length)..], "متقاضی ", 1), "", 1);
        }
        // «مشکل ما این است که …، پس …»
        for (var pass = 0; pass < 3 && Trouble().Match(now) is { Success: true } m && now.Length - m.Length > 40; pass++)
        {
            passed.Add(m.Value.Trim(' ', '،', ','));
            now = $"{now[..m.Index].TrimEnd(' ', '،', 'و')}{(now[..m.Index].Trim().Length > 0 && !now[..m.Index].TrimEnd().EndsWith('.') ? ". " : " ")}{now[(m.Index + m.Length)..].TrimStart(' ', '،', '.')}".TrimStart();
        }
        // «الان …» at the beginning, sentence by sentence, and «فرض کنید …»
        for (var pass = 0; pass < 4 && Sentence().Match(now) is { Success: true, Index: 0 } first && now.Length - first.Length > 60 && (Suppose().IsMatch(first.Value) || Today().IsMatch(first.Value)); pass++)
        {
            passed.Add(first.Value.Trim());
            now = now[first.Length..];
        }
        if (passed.Count > 0) notes.Add($"این جمله‌ها وضع فعلی را توضیح می‌دهند و در فرایند نیامدند: {string.Join("، ", passed.Select(p => $"«{(p.Length > 160 ? p[..160].TrimEnd() + "…" : p.TrimEnd('.', ' '))}»"))}. اگر کاری از آن‌ها باید در فرایند باشد، بگویید.");
        return me is null ? now : $"من {me} هستم. {now}";
    }

    /// <summary>A sentence of how it goes now («الان از پیام‌رسان و تلفن به ما می‌رسد و باید جمعش کنم»).</summary>
    [GeneratedRegex(Begin + @"(?:(?<!(?:همین|از|تا)\s)(?:الان|الآن)|در\s+حال[\s\u200c]?حاضر|فعلا|فعلاً|تا\s+(?:حالا|الان|کنون)|تاکنون)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Today();

    private static (string? Me, string Text) Writer(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        foreach (Match m in IAm().Matches(text))
        {
            var title = m.Groups["t"].Value.TrimEnd('\u200c');
            if (!StagesText.Whole(title, names) && !StagesText.Titled(title)) continue;
            var (before, after) = (text[..m.Index], text[(m.Index + m.Length)..].TrimStart());
            // («تا من که رئیس حراستم قبول یا رد کنم»: he does it there)
            return (title, m.Groups["k"].Success ? $"{before}من {after}" : (before + after).TrimStart(' ', '،', '.'));
        }
        return (null, text);
    }
}
