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
    private const string Word = @"(?:یک|یه|دو|سه|چهار|پنج|شش|شیش|هفت|هشت|نه|ده|یازده|دوازده|سیزده|چهارده|پانزده|پونزده|شانزده|شونزده|هفده|هجده|هیجده|نوزده|بیست|سی|چهل|پنجاه|شصت|هفتاد|هشتاد|نود|صد|یکصد|دویست|سیصد)";
    /// <summary>How many: «۷۰»، «هفتاد»، «صد و بیست و پنج».</summary>
    private const string N = @"(?:[0-9۰-۹]+|" + Word + @"(?:(?>\s+)و(?>\s+)" + Word + "){0,2})";
    private const string U = @"(?:روز|ساعت|هفته|ماه|سال|دقیقه)(?:\s+(?:کاری|اداری))?";
    /// <summary>No letter, digit or half-space stands before.</summary>
    private const string Begin = @"(?<![\p{L}\u200c0-9۰-۹])";
    private const string Stop = @"(?![\p{L}\u200c])";
    private const string Tell = @"(?:یادآوری|یاداوری|هشدار|تذکر|اطلاع|خبر|پیام|پیامک|ایمیل|اعلان|اخطار)";

    /// <summary>«روز قبل از شروع دوره»، «شب قبل از سفر»: a day before it.</summary>
    [GeneratedRegex(Begin + @"(?:(?:صبح|عصر|شب|ظهر)\s+)?(?:روز|شب)\s+(?<k>قبل|پیش|بعد|پس)\s+از\s+(?!آن|این|اون)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ADay();
    /// <summary>What says which day it is, or how many, right before «روز قبل از».</summary>
    private static readonly HashSet<string> Which = Lexicon.Set("چند چندین هر همان آن اون این همین از تا");

    /// <summary>«هفتاد | روز قبل از»، «همان | روز بعد از»: so many days, or that day, and not one day.</summary>
    private static bool Counted(string text, int at)
    {
        var to = at;
        while (to > 0 && char.IsWhiteSpace(text[to - 1])) to--;
        var from = to;
        while (from > 0 && (char.IsLetterOrDigit(text[from - 1]) || text[from - 1] == '\u200c')) from--;
        var before = Lexicon.Read(ComposerText.Norm(text[from..to]));
        return before.Length > 0 && (Which.Contains(before) || PersianAmount.TryParse(before, out _));
    }
    /// <summary>«فردای جلسه».</summary>
    [GeneratedRegex(Begin + @"(?:صبح\s+)?فردای\s+(?!آن|این|اون|همان)(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NextDay();
    /// <summary>«یک روز بعد از جلسه» where «تاریخ جلسه» is entered.</summary>
    [GeneratedRegex(@"(?<h>یک روز بعد از )(?<x>\p{L}[\p{L}\u200c]*)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex DayAfter();

    /// <summary>«هفته‌ای یک بار»، «دو روز یک بار».</summary>
    [GeneratedRegex(Begin + @"(?:(?<w>روز|هفته|ماه|سال|ساعت)[\u200c\s]?(?:ی|ای)|(?<!(?:هر|از|تا|ظرف|طی|حداکثر|حداقل|پس\s+از|بعد\s+از)\s)(?<d>" + N + @"\s+" + U + @"))\s+(?:یک|یه|1|۱)[\s\u200c]*(?:بار|دفعه|مرتبه)" + Stop, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Once();

    /// <summary>«به مدیر سامانه ۶۰ روز، ۳۰ روز و ۷ روز قبل از تاریخ انقضا یادآوری شود».</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛;\n!؟?])\s{0,3})(?<pre>(?:[^\s.؛;!؟?،,][^.؛;\n!؟?،,]{0,59}?)?)" + Begin + @"(?<n>" + N + @")(?:\s+(?<u>" + U + @"))?(?:\s*[،,]\s*(?<n>" + N + @")(?:\s+(?<u>" + U + @"))?){0,5}\s*[،,]?\s*و\s+(?<n>" + N + @")\s+(?<u>" + U + @")\s+(?<k>(?:قبل|پیش|بعد|پس)\s+از|مانده\s+(?:به|تا))\s+(?<rest>[^.؛;\n!؟?]*?" + Tell + @"[^.؛;\n!؟?]*)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Several();

    /// <summary>«از تاریخ شروع به کار سه ماه می‌گذرد، بعد …»، «وقتی سه ماه از تاریخ شروع گذشت، …»، «با گذشت سه ماه از تاریخ شروع …».</summary>
    [GeneratedRegex(Begin + @"از\s+(?<x>(?:تاریخ|زمان|روز|سررسید)" + Stop + @"(?:\s+(?!تا\s)[\p{L}\u200c]+){0,4}?)\s+(?<d>" + N + @"\s+" + U + @")\s+(?:که\s+)?(?:می[\s\u200c]?گذرد|گذشت|بگذرد|می[\s\u200c]?گذره|بگذره)\s*[،,]?\s*(?:(?:و\s+)?(?:بعد|سپس|آن[\s\u200c]?وقت|آن[\s\u200c]?گاه)\s+)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Passes();
    [GeneratedRegex(Begin + @"(?:(?:وقتی|زمانی\s+که|هر[\s\u200c]?وقت|بعد\s+از\s+(?:این|آن)[\s\u200c]?که|پس\s+از\s+(?:این|آن)[\s\u200c]?که)\s+(?<d>" + N + @"\s+" + U + @")\s+از\s+(?<x>(?:تاریخ|زمان|روز|سررسید)" + Stop + @"(?:\s+[\p{L}\u200c]+){0,4}?)\s+(?:گذشت|بگذرد|می[\s\u200c]?گذرد|بگذره)|(?:با|بعد\s+از|پس\s+از)\s+گذشت\s+(?<d>" + N + @"\s+" + U + @")\s+از\s+(?<x>(?:تاریخ|سررسید)" + Stop + @"(?:\s+(?!به\s|را\s|و\s)[\p{L}\u200c]+){0,2}?)(?=\s*[،,]))\s*[،,]?\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Passed();
    /// <summary>«اگر سه روز از تاریخ سررسید گذشت و پرداخت نشد».</summary>
    [GeneratedRegex(@"(?<if>" + Begin + @"(?:اگر|اگه|چنانچه|در\s+صورتی\s+که)\s+)(?<d>" + N + @"\s+" + U + @")\s+از\s+(?<x>(?:تاریخ|زمان|روز|سررسید)" + Stop + @"(?:\s+[\p{L}\u200c]+){0,3}?)\s+(?:گذشت|بگذرد|گذشته\s+بود|گذشته\s+باشد)\s+و\s+(?:هنوز\s+)?(?=[^.،,؛;\n]{0,60}?" + Begin + @"(?:بر|باز)?ن\p{L}+)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex LongPast();
    /// <summary>«اگر روز بازگشت رسید و تجهیزات برنگشت».</summary>
    [GeneratedRegex(@"(?<if>" + Begin + @"(?:اگر|اگه|چنانچه|در\s+صورتی\s+که|وقتی)\s+)(?:(?:روز|موعد|زمان|تاریخ)\s+)?(?<x>\p{L}[\p{L}\u200c]*(?:\s+[\p{L}\u200c]+)?)\s+(?:رسید|فرا[\s\u200c]?رسید|برسد|فرا[\s\u200c]?برسد)\s+و\s+(?:هنوز\s+)?(?=[^.،,؛;\n]{0,60}?" + Begin + @"(?:بر)?ن\p{L}+)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Came();

    /// <summary>«وقتی تاریخ مراسم رسید، …»، «روز مراسم که رسید …»: on that day.</summary>
    [GeneratedRegex(Begin + @"(?:(?:وقتی|زمانی\s+که|هر[\s\u200c]?وقت|هر[\s\u200c]?گاه)\s+(?:که\s+)?(?:(?:روز|موعد|زمان|تاریخ)\s+)?(?<x>\p{L}[\p{L}\u200c]*(?:\s+[\p{L}\u200c]+)?)\s+(?:فرا[\s\u200c]?)?(?:رسید|برسد|برسه)|(?:روز|موعد|زمان|تاریخ)\s+(?<x>\p{L}[\p{L}\u200c]*(?:\s+[\p{L}\u200c]+)?)\s+که\s+(?:فرا[\s\u200c]?)?(?:رسید|برسد|برسه))\s*[،,]?\s+(?!و\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Arrives();

    /// <summary>«همان روز به کارمند و سه روز بعد به مدیرش یادآوری شود»: each of them told.</summary>
    [GeneratedRegex(Begin + @"(?:همان\s+روز\s+)?(?<a>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,4}?)و\s+(?<d>" + N + @"\s+" + U + @"\s+(?:بعد|دیگر|بعدش))\s+(?:هم\s+)?(?<b>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,4}?)(?<v>" + Tell + @"\s+[^.،,؛;\n]{2,24})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Then();

    /// <summary>«اگر تا آن تاریخ پس نداد به خودش و اگر یک هفته بعد هم پس نداد به مدیرش پیام برود»: each told so.</summary>
    [GeneratedRegex(Begin + @"(?<if>(?:اگر|اگه|چنانچه)\s+)(?<c>[^.،,؛;\n]{3,60}?\s(?:بر|باز)?ن\p{L}+)\s+(?<a>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,4}?)و\s+(?:اگر|اگه|چنانچه)\s+(?<c2>[^.،,؛;\n]{3,60}?\s(?:بر|باز)?ن\p{L}+)\s*[،,]?\s*(?<b>به\s+(?:(?!و\s|به\s)[\p{L}\u200c]+\s+){1,5}?)(?<v>" + Tell + @"\s+[^.،,؛;\n]{2,24})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Twice();

    /// <summary>«در ۲۴ ساعت جواب نداد»، «حداکثر در ۳ روز نظر بدهد»: within.</summary>
    [GeneratedRegex(Begin + @"در\s+(?=" + N + @"\s+" + U + @"\s+(?!گذشته|اخیر|اول|آخر|آینده|بعد|قبل|پیش|نخست|مختلف)[^.،,؛;\n]{0,60}?" + Begin + @"(?:ن(?:کر|کن|دا|ده|ش|رس|یا|گرف|گیر|فرست|پرداز|نوش|نویس|خر|ز)\p{L}*|جواب|پاسخ|نظر|انجام|بررسی|تأیید|تایید|رفع|اعلام|تمام|پرداخت|ارسال|تحویل))|(?<=" + Begin + @"حداکثر\s+)در\s+(?=" + N + @"\s+" + U + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Within();

    private const string Clock = @"(?:ساعت\s+[0-9۰-۹]{1,2}(?:\s*[:٫/.]\s*[0-9۰-۹]{2})?(?:\s+و\s+(?:نیم|ربع))?(?:\s+(?:صبح|ظهر|بعد[\s\u200c]?از[\s\u200c]?ظهر|عصر|شب))?|ظهر|عصر|غروب|شب|صبح)";
    private const string Tomorrow = @"(?:روز\s+(?:کاری\s+)?(?:بعدی|بعدش|بعد)|فردای\s+(?:آن|همان|همون|اون)\s+روز|فرداش|فردا)";
    /// <summary>«تا ساعت ۱۴»، «تا ظهر روز بعد»، «تا فردا صبح»، «حداکثر تا ظهر روز کاری قبل»: an hour of a day.</summary>
    [GeneratedRegex(Begin + @"(?<!" + Begin + @"(?:از|بین|ساعت)\s[^.؛;\n،,]{0,24})(?<daily>هر\s+روز\s+)?(?:(?:حداکثر|نهایتا[ًَ]?|دیرترین)\s+)?(?:تا\s+(?:(?:قبل|پیش)\s+از\s+)?|(?:قبل|پیش)\s+از\s+(?=(?:ظهر|ساعت\s+[0-9۰-۹])))(?:(?<next>" + Tomorrow + @")\s+" + Clock + "|" + Clock + @"(?:\s+(?:(?:همان|همون)\s+روز|امروز|(?<next>" + Tomorrow + @")|(?<before>(?:همان\s+)?روز\s+(?:کاری\s+)?(?:قبلش|قبلی|قبل|پیش))))?)" + Stop, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Hour();

    private const string Nth = @"(?:[0-9۰-۹]{1,2}(?:[\s\u200c]?(?:ام|م))?|اول|یکم|دوم|سوم|چهارم|پنجم|ششم|هفتم|هشتم|نهم|دهم|یازدهم|دوازدهم|سیزدهم|چهاردهم|پانزدهم|شانزدهم|هفدهم|هجدهم|نوزدهم|بیستم|بیست\s+و\s+(?:یکم|دوم|سوم|چهارم|پنجم|ششم|هفتم|هشتم|نهم)|سی[\s\u200c]?ام)";
    /// <summary>«تا آخر هفته»، «تا پنجم هر ماه»، «تا ۱۴۰۵/۰۲/۰۱»: a day of the calendar that nobody enters.</summary>
    [GeneratedRegex(Begin + @"(?<!" + Begin + @"(?:از|بین)\s[^.؛;\n،,]{0,24})(?:(?:حداکثر|نهایتا[ًَ]?)\s+)?تا\s+(?:(?:پایان|آخر|اخر|انتهای)\s+(?:(?:همان|همون|همین|این)\s+)?(?:هفته|ماه|سال|فصل|برج)(?:\s+(?:جاری|بعد|آینده))?|" + Nth + @"\s+(?:هر\s+ماه|ماه(?:\s+(?:بعد|جاری|آینده))?|(?:هر\s+)?برج)|(?:تاریخ\s+)?[0-9۰-۹]{2,4}/[0-9۰-۹]{1,2}/[0-9۰-۹]{1,4})" + Stop + @"\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfCalendar();

    [GeneratedRegex(@"(?<=[\p{L}\u200c])\s{1,3}(?:در\s{1,3})?(?:همان|همون)\s{1,3}روز\s{1,3}(?!(?:به|برای|از|تا|که|و|یا|است|بعد|قبل|تعطیل)" + Stop + @")(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SameDay();
    /// <summary>«در روز مراسم»، «همان روز تعطیل», where something is done: no day that is written down there, and none that is counted from.</summary>
    [GeneratedRegex(Begin + @"(?<!(?:از|تا|هر|به|برای|قبل|بعد|پس|و|یا|چند|[0-9۰-۹]|" + Word + @")\s|[،,:(]\s?)(?<h>(?:(?:در|سر)\s+)?(?:(?:همان|همون)\s+)?)روز\s+(?<x>\p{L}[\p{L}\u200c]*)(?<y>\s+\p{L}[\p{L}\u200c]*)?(?=\s+\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnTheDay();
    private static readonly HashSet<string> Events = Lexicon.Set("تعطیل مراسم جلسه مصاحبه آزمون رویداد بازدید مسابقه سفر دوره حراج مزایده مناقصه افتتاح تحویل برگزاری اجرا امتحان همایش نمایشگاه اعزام مأموریت کلاس کارگاه قرعه‌کشی انتخابات تعطیلی حادثه");
    private static readonly HashSet<string> Written = Lexicon.Set("را رو و یا است هم نیز بعد قبل پیش پس به هستند باشد شود می که رسید برسد برسه گذشت بود نبود فرا");

    /// <summary>
    /// Times no length and no day of the case can hold, each told: an hour of the day is the end of that day («تا ساعت ۱۴»: «تا پایان همان روز»)، the next day's a working day («تا ظهر روز بعد»), a day of the
    /// calendar («تا آخر هفته») none; «در روز مراسم» is «در تاریخ مراسم» where that is entered. Left as they stood, their words were taken for the beginning of what is entered («ظهر گزارش»).
    /// </summary>
    private static string OfTheClock(string text, List<string>? notes)
    {
        text = Hour().Replace(text, m =>
        {
            // («هر روز تا ساعت ۹ کارمند غذا را انتخاب می‌کند»: every day again)
            if (m.Groups["daily"].Success)
            {
                notes?.Add($"شرح می‌گوید «{m.Value.Trim()}»؛ ساعت روز در شروع و مهلت پرونده نمی‌آید.");
                return m.Groups["daily"].Value.TrimEnd();
            }
            if (m.Groups["before"].Success)
            {
                notes?.Add($"شرح می‌گوید «{m.Value.Trim()}»؛ برای پیش از شروع پرونده مهلتی گذاشته نمی‌شود. اگر دیر ثبت شدن نباید پذیرفته شود، بگویید تاریخ آن حداقل چند روز بعد از امروز باشد.");
                return "";
            }
            notes?.Add($"شرح می‌گوید «{m.Value.Trim()}»؛ مهلت هر مرحله تا پایان یک روز یا به شمار روز و ساعت کاری گذاشته می‌شود و خودِ ساعت در آن نمی‌آید.");
            return m.Groups["next"].Success ? "ظرف یک روز کاری" : "تا پایان همان روز";
        });
        // «کارشناس حقوقی همان روز اصالت نامه را کنترل می‌کند»: by the end of it (not «همان روز به مشتری پیامک می‌رود», which is at once)
        text = SameDay().Replace(text, m => Patterns.Match(text[(m.Index + m.Length)..], @"^[\p{L}\u200c]+").Value is var next && (Events.Contains(Lexicon.Read(ComposerText.Norm(next))) || Entered(text, next) is not null) ? m.Value : StartText.Somebody(text[(text.LastIndexOfAny(['.', '؛', ';', '\n', '؟', '!', '،'], Math.Max(0, m.Index - 1)) + 1)..m.Index].Trim(), out _) ? " تا پایان همان روز " : m.Value);
        text = OfCalendar().Replace(text, m =>
        {
            var from = text.LastIndexOfAny(['.', '؛', ';', '\n', '؟', '!'], m.Index) + 1;
            if (Patterns.IsMatch(text[from..m.Index], Begin + @"(?:اگر|اگه|چنانچه|در\s+صورت|وقتی|هر[\s\u200c]?وقت)" + Stop)) return m.Value;
            notes?.Add($"شرح می‌گوید «{m.Value.Trim()}»؛ مهلت هر مرحله به شمار روز و ساعت کاری یا به تاریخی که در فرم وارد می‌شود گذاشته می‌شود، پس برای آن مهلتی گذاشته نشد. بگویید چند روز کاری فرصت باشد.");
            return "";
        });
        return text;
    }

    /// <summary>«در روز مراسم», where something is done.</summary>
    private static string OnThatDay(string text, List<string>? notes)
    {
        return OnTheDay().Replace(text, m =>
        {
            var (x, y) = (m.Groups["x"].Value, m.Groups["y"].Value);
            var before = text[(text.LastIndexOfAny(['.', '؛', ';', '\n', '؟', '!', '،'], Math.Max(0, m.Index - 1)) + 1)..m.Index].Trim(' ', '-', '>', '•', '*');
            // («اگر در روز تعطیل انجام شود»، «اینکه کار در روز تعطیل انجام می‌شود یا خیر»: that is what is asked; «تعداد روز مأموریت»: how many)
            if (Patterns.IsMatch(before, Begin + @"(?:اگر|اگه|چنانچه|در\s+صورت|وقتی|اینکه|که|آیا)" + Stop) || m.Groups["h"].Length == 0 && before.Length > 0 && !StartText.Somebody(before, out _)) return m.Value;
            foreach (var (name, rest) in new[] { (x + y, ""), (x, y) })
                if (Entered(text, name) is { } day && !Written.Contains(Lexicon.Read(ComposerText.Norm(Following(m, rest))))) return $"در {day}{rest}";
            if (!Events.Contains(Lexicon.Read(ComposerText.Norm(x))) || Written.Contains(Lexicon.Read(ComposerText.Norm(Following(m, y))))) return m.Value;
            notes?.Add($"شرح می‌گوید «{m.Groups["h"].Value}روز {x}»؛ تاریخ آن روز در فرم پرسیده نمی‌شود، پس کار آن مرحله تا آن روز نگه داشته نمی‌شود. اگر باید صبر کند، بگویید تاریخ آن در فرم شروع باشد.");
            return y.TrimStart();
        });
        string Following(Match m, string rest) => rest.Length > 0 ? rest.Trim() : Patterns.Match(text[(m.Index + m.Length)..], @"^\s*(\p{L}[\p{L}\u200c]*)").Groups[1].Value;
    }

    /// <summary>The text with its times in the plain ways.</summary>
    /// <param name="notes">The times that no plain way holds.</param>
    public static string Rewrite(string text, List<string>? notes = null)
    {
        if (!Any().IsMatch(text)) return text;
        text = OfTheClock(text, notes);
        text = Several().Replace(text, m =>
        {
            var units = m.Groups["u"].Captures.Select(c => (c.Index, c.Value)).ToList();
            // («بیست و پنج روز قبل از …»: one number)
            if (units.Count == 1 && m.Groups["n"].Captures is [{ } tens, { } ones] && char.IsLetter(ones.Value[0]) && PersianAmount.TryParse($"{tens.Value} و {ones.Value}", out _)) return m.Value;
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
        text = Arrives().Replace(text, m => Entered(text, m.Groups["x"].Value) is { } day ? $"در {day} " : m.Value);
        text = Then().Replace(text, m => $"{m.Groups["a"].Value}{m.Groups["v"].Value.Trim()} و {m.Groups["d"].Value} {m.Groups["b"].Value}{m.Groups["v"].Value.Trim()}");
        text = Twice().Replace(text, m => $"{m.Groups["if"].Value}{m.Groups["c"].Value} {m.Groups["a"].Value}{m.Groups["v"].Value.Trim()}. {m.Groups["if"].Value}{m.Groups["c2"].Value} {m.Groups["b"].Value}{m.Groups["v"].Value.Trim()}");
        text = ADay().Replace(text, m => Counted(text, m.Index) ? m.Value : $"یک روز {m.Groups["k"].Value} از ");
        text = NextDay().Replace(text, "یک روز بعد از ");
        text = DayAfter().Replace(text, m => m.Groups["x"].Value is not "تاریخ" && Entered(text, m.Groups["x"].Value) is { } day && !Did(text, m.Groups["x"].Value, m.Index) ? m.Groups["h"].Value + day : m.Value);
        text = Once().Replace(text, m => "هر " + (m.Groups["w"].Success ? m.Groups["w"].Value : m.Groups["d"].Value));
        text = TheRest().Replace(Within().Replace(text, "ظرف "), "ظرف ");
        return OnThatDay(text, notes);
    }

    /// <summary>«پیمانکار ۲۴ ساعت وقت دارد و بقیه دو ساعت»: within, for them too.</summary>
    [GeneratedRegex(@"(?<=(?:وقت|فرصت|مهلت)\s{1,3}(?:دارد|داره|دارند|دارن)\s{0,3}(?:[،,]|\sو)\s{1,3}(?:بقیه|سایرین|مابقی)(?:[\s\u200c]?(?:شان|شون|ی\s+آن[\s\u200c]?ها))?\s)(?=" + N + @"\s+" + U + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TheRest();

    /// <summary>The day the text calls «تاریخ …» by these words.</summary>
    private static string? Entered(string text, string of)
    {
        of = of.StartsWith("تاریخ ", StringComparison.Ordinal) ? of[6..].Trim() : of.Trim();
        return Patterns.IsMatch(text, @"تاریخ\s+" + Regex.Escape(of) + @"(?![\p{L}\u200c])") ? "تاریخ " + of : null;
    }

    /// <summary>«انباردار کالا را تحویل می‌گیرد. یک روز بعد از تحویل …»: said before of what somebody does. It is the day after that is done, whatever day was entered for it.</summary>
    private static bool Did(string text, string work, int before)
    {
        if (!Moments.Vague.Contains(Lexicon.Read(ComposerText.Norm(work)))) return false;
        for (var at = text.IndexOf(work, StringComparison.Ordinal); at >= 0 && at < before; at = text.IndexOf(work, at + work.Length, StringComparison.Ordinal))
        {
            if (at > 0 && (char.IsLetter(text[at - 1]) || text[at - 1] == '\u200c')) continue;
            // («تاریخ تحویل»، «محل تحویل»: a name of something else)
            if (NameOf().Match(text, Math.Max(0, at - 12), Math.Min(12, at)).Success) continue;
            var rest = text[(at + work.Length)..Math.Min(before, at + work.Length + 60)];
            if (rest.IndexOfAny(['.', '؛', ';', '\n', '؟', '!', '،']) is >= 0 and var stop) rest = rest[..stop];
            var after = 0;
            foreach (Match next in Letters().Matches(rest))
            {
                if (++after > 6) break;
                var w = Lexicon.Read(ComposerText.Norm(next.Value));
                // («تحویل کالا توسط انباردار انجام می‌شود»)
                if (w is "توسط" or "انجام" or "صورت") return true;
                // («تحویل می‌گیرد»، «تحویل انبار می‌دهد»)
                if (Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Done.Contains(w)) { if (after <= 2) return true; break; }
            }
        }
        return false;
    }

    /// <summary>What a word names something with, right before it («تاریخ | تحویل»).</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?:تاریخ|زمان|موعد|مهلت|روز|ساعت|محل|نشانی|آدرس|شماره|نوع)\s{1,3}$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NameOf();
    [GeneratedRegex(@"\p{L}+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Letters();

    /// <summary>A quick look: does it speak of any length of time or day at all?</summary>
    [GeneratedRegex(@"روز|ساعت|هفته|ماه|سال|فردا|سررسید|دقیقه|ظهر|صبح|عصر|غروب|برج|تاریخ|موعد", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Any();
}
