using System.Text;
using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Conditions and times said without their word (docs/spec/COMPOSER.md §2.1), as people type and speak: «مدارک را چک می‌کند، ناقص باشه برمی‌گردونه، کامل باشه می‌ره برای مدیر مالی»، «قبول شد، به نگهبانی پیام
/// برود، رد شد، فقط به رئیس واحد»، «مسئول رفاه واحد خالی داشت شماره‌اش را می‌زند، نداشت ردش می‌کند». What is wanted of a process is told in the present; a verb of the past, or «باشد», in the middle of a
/// sentence with what is done after it is a condition. «امضا که شد …»، «تیم توسعه که ساخت …» say what comes after something was done.
/// </summary>
internal static partial class IfText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";

    [GeneratedRegex(@"[^.؟?!\n؛;]+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    [GeneratedRegex(@"[\p{L}\p{M}\u200c]+|[0-9۰-۹]+(?:[.,/٫][0-9۰-۹]+)*|[^\s]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bits();

    private static readonly HashSet<string> Past = Lexicon.Set("""
        بود نبود بودند نبودند شد نشد شدند نشدند کرد نکرد کردند نکردند داشت نداشت داشتند نداشتند گذشت نگذشت آمد نیامد آمدند نیامدند اومد نیومد اومدن نیومدن رسید نرسید رسیدند نرسیدند داد نداد دادند ندادند
        گرفت نگرفت گرفتند نگرفتند خواست نخواست خواستند رفت نرفت ماند نماند موند نموند برگشت برنگشت برگشتند برنگشتند بازگشت پذیرفت نپذیرفت پذیرفتند نپذیرفتند خورد نخورد توانست نتوانست تونست نتونست ساخت نساخت
        نوشت ننوشت زد فرستاد نفرستاد آورد نیاورد برد نبرد خرید نخرید دید ندید افتاد نیفتاد برآمد برنیامد گذاشت نگذاشت گفت نگفت
        """);
    /// <summary>Verbs of the past that are more often nouns.</summary>
    private static readonly HashSet<string> Nouns = Lexicon.Set("خرید برگشت بازگشت رسید ساخت گذشت نبود برد رفت داد زد نوشت دید خورد گرفت ماند");
    private static readonly HashSet<string> Been = Lexicon.Set("باشد باشه باشند باشن نباشد نباشه نباشند نباشن");
    /// <summary>«رد کنم دلیلش را هم می‌نویسم»: whoever writes, of what they may do.</summary>
    private static readonly HashSet<string> MayI = Lexicon.Set("کنم نکنم بکنم");
    /// <summary>With one of these in it a clause has its word already, or asks, or is what somebody says, knows or must.</summary>
    private static readonly HashSet<string> Told = Lexicon.Set("اگر اگه چنانچه وقتی هرگاه هروقت زمانی موقعی هنگامی هنگام موقع تا که چون زیرا چرا چی چه چیه کی کجا چقدر چند کدام کدوم چطور چگونه باید نباید بایستی شاید ممکن مگر هر هرکس هرکسی هرکی بعد پس قبل درصورت درصورتی صورت بشرطی شرط انگار ایا اینکه آنکه آنچه قرار سپس همین حالا دیگر دیگه الان قبلا یادم یادمان یادمون کاش نزدیک اینطور اینطوری اینگونه چنین شکل فرم فیلدها همان همون اجباری اختیاری الزامی");
    private static readonly HashSet<string> Leads = Lexicon.Set("و ولی اما لیکن بعد بعدش سپس خب خوب آخرش حالا یا");
    private static readonly HashSet<string> Numbers = Lexicon.Set("یک دو سه چهار پنج شش هفت هشت نه ده بیست سی چهل پنجاه صد دویست سیصد پانصد نیم");
    private static readonly HashSet<string> Yes = Lexicon.Set("تأیید تایید تصویب موافقت امضا قبول پذیرفته پذیرش");

    /// <summary>How long somebody has was said.</summary>
    [GeneratedRegex(@"(?:روز|ساعت|هفته|ماه|دقیقه)(?:\s+کاری)?\s+(?:وقت|فرصت|مهلت|زمان)\s+(?:دار[هد]|دارند|دارن|داده)|(?:وقت|فرصت|مهلت)\s?[^،,]{0,24}?(?:روز|ساعت|هفته|ماه)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TimeGiven();
    [GeneratedRegex(@"^(?:هر\s+(?:دو|سه|چهار|پنج)(?:\s?تا(?:یشان|شون)?)?|هردو|همه(?:\s?شان|\s?شون|\s?ی?\s+آن[\s\u200c]?ها|\s?ی?\s+این[\s\u200c]?ها)?|کار\s+(?:هر\s+(?:دو|سه|چهار)|همه))(?:\s+که)?\s+(?:تمام|تموم|انجام|آماده|حاضر)\s+(?:شد|شدند|کرد|کردند)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AllDone();
    [GeneratedRegex(@"^(?<w>هر\s?(?:کدام|کدوم|یک|کس|کی)(?:\s?شان|\s?شون)?(?:\s+از\s+(?:آن|این)[\s\u200c]?ها)?)\s+(?:که\s+)?(?:کار(?:ش|شان|شون)?\s+(?:را\s+|رو\s+)?(?:که\s+)?)?(?:تمام|تموم|انجام)\s+(?:شد|کرد|کردند|داد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex EachDone();
    [GeneratedRegex(@"^(?<w>هر\s?(?:کدام|کدوم|یک|کس|کی)(?:\s?شان|\s?شون)?(?:\s+از\s+(?:(?:این|آن)\s+(?:دو|سه|چهار|پنج|افراد|مراجع|مراحل)|(?:این|آن)[\s\u200c]?ها))?|یکی(?:\s+از\s+(?:این|آن)[\s\u200c]?ها)?)\s+(?:که\s+)?(?:مخالفت\s+کرد|مخالف\s+(?:بود|باشد|باشه)|رد\s+کرد|تأیید\s+نکرد|تایید\s+نکرد|موافقت\s+نکرد|قبول\s+نکرد|امضا\s+نکرد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AnyRefused();
    /// <summary>«هر جا رد شد علتش را می‌نویسند …»: at whichever of them.</summary>
    [GeneratedRegex(@"^(?:(?:در\s+)?هر\s?(?:جا|کجا|مرحله|مرحله[\s\u200c]?ای)(?:یی)?|هر\s?(?:وقت|موقع))\s+(?:که\s+)?(?:(?:رد|مخالفت)\s+(?:شد|کرد|کردند)|تأیید\s+نشد|تایید\s+نشد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Wherever();
    [GeneratedRegex(@"^(?:هر\s?(?:کس|کسی|کی|کدام|کدوم))\s+(?:که\s+)?(?:(?:این|آن)\s+کار\s+(?:را|رو)|این\s+(?:را|رو)|انجام)\s+(?:نکرد|نداد|انجام\s+نداد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AnyLate();

    [GeneratedRegex(@"^(?:هر\s+)?(?<n>(?!(?:همان|همون|همین|این|آن|ان|در|به|از|با|برای|تا|بر|هنگام|زمان|وقت|صورت|توسط|و)\s)[\p{L}]{2,}(?:\s(?!صورت)[\p{L}]+)?)(?:[\u200c\s]?ها(?:یی|ئی)|[\u200c\s]?ای|\u200cی|ی)\s+که\s+(?<c>[^،,()]{2,70}?\s(?:باشد|باشه|باشند|نباشد|نباشه|نباشند))$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OneThat();
    /// <summary>«… کافی است مگر دسته‌چک ۵۰ برگی باشد که سرپرستی هم باید امضا کند».</summary>
    [GeneratedRegex(@"\s*[،,]?\s+مگر\s+(?:(?:این|آن)[\s\u200c]?که\s+|در\s+صورتی[\s\u200c]?که\s+)?(?<c>[^.؛\n،,]{3,80}?\s(?:باشد|باشه|باشند|بود|شد|کرد|داشت))\s*[،,]?\s*(?:که\s+(?:در\s+آن\s+صورت\s+)?|در\s+آن\s+صورت\s+)(?<r>[^.؛\n]{4,200})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Unless();

    /// <summary>«مرخصی‌هایی که در ایام نوروز گرفته می‌شود نیاز به تأیید معاون شعبه هم دارد»، «برای خریدهایی که از خارج انجام می‌شود، …»: only some of them, and what is done with those.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛;\n])\s{0,3}(?:(?:و|اما|ولی|البته|همچنین|ضمناً?)\s{1,3})?)(?:(?:برای|در\s{1,3}مورد|درباره)\s{1,3})?(?<n>\p{L}{2,30}?)(?:[\u200c ]?ها(?:یی|ئی)|(?<p>ا)نی)\s{1,3}که\s{1,3}(?<c>[^\s.؛;\n،,][^.؛;\n]{2,100}?)\s{1,3}(?<v>(?:(?:گرفته|انجام|ثبت|داده|ارسال|صادر|خریداری|برگزار)\s{1,3}(?:می[\s\u200c]?|ب)?(?:شو(?:د|ند)|شن?ه?))|هست(?:ند)?|است|باش(?:د|ند|ه)|(?<h>ن?)دار(?:د|ند|ه|ن)|(?<d>\p{L}{2,12}ه)[\u200c ]?(?:اند|است))(?![\p{L}\u200c])\s{0,3}[،,]?\s{0,3}(?:(?:را|رو)\s{1,3})?(?<r>[^\s.؛;\n،,][^.؛;\n]{3,200})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Those();
    /// <summary>«نیاز به تأیید معاون شعبه هم دارد»، «به تأیید مدیر مالی هم نیاز دارد»، «باید به تأیید مدیر مالی هم برسد»: who has to approve too.</summary>
    [GeneratedRegex(@"^(?:نیاز(?:ی|مند)?\s{1,3}(?:به\s{1,3})?(?:تأیید|تایید|موافقت|امضای|تصویب)\s{1,3}(?<w>[^،,]{2,50}?)(?<t>\s{1,3}(?:هم|نیز))?\s{1,3}(?:دار(?:د|ند|ه|ن)|است|هستند)|(?:باید\s{1,3})?به\s{1,3}(?:تأیید|تایید|موافقت|امضای|تصویب)\s{1,3}(?<w>[^،,]{2,50}?)(?<t>\s{1,3}(?:هم|نیز))?\s{1,3}(?:نیاز\s{1,3}دار(?:د|ند|ه|ن)|(?:می[\s\u200c]?|ب)رس(?:د|ند|ه|ن)))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NeedsWho();
    /// <summary>«نیازمند پیگیری ویژه هستند و رئیس شعبه …»: why, and then what is done.</summary>
    [GeneratedRegex(@"^نیاز(?:مند)?\s{1,3}(?:به\s{1,3})?[^،,]{2,50}?\s{1,3}(?:دار(?:د|ند|ه|ن)|است|هستند)\s{1,3}و\s{1,3}(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NeedsWhat();
    [GeneratedRegex(@"^(?:در|از|به|برای|خارج|داخل|بیرون|خلاف|بدون|پیش|قبل|بعد|با)\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Placed();

    /// <summary>
    /// A condition told as which of them («مرخصی‌هایی که … گرفته می‌شود نیاز به تأیید معاون شعبه هم دارد»): «اگر مرخصی … باشد، معاون شعبه هم تأیید می‌کند». An amount or a number compared is read as a band where bands are
    /// read; what was refused or approved is an outcome; people who only do something themselves («کارکنانی که می‌خواهند …») are no condition.
    /// </summary>
    private static string OnlyThose(string text) => Those().Replace(text, m =>
    {
        var (thing, of, does) = (m.Groups["n"].Value, m.Groups["c"].Value.Trim(), m.Groups["r"].Value.Trim());
        var words = ComposerText.Words(of).Select(Lexicon.Read).ToList();
        if (words.Any(w => w is "بیش" or "بیشتر" or "کمتر" or "بالای" or "بالا" or "زیر" or "حداقل" or "حداکثر" or "سقف" or "بین" or "که" or "می" or "نمی" || Lexicon.Approve.Contains(w) || Lexicon.Refusal.Contains(w))) return m.Value;
        if (thing is "کارکن" or "پرسنل") thing = "کارمند";
        if (NeedsWho().Match(does) is { Success: true } needs) does = $"{needs.Groups["w"].Value.Trim()}{(needs.Groups["t"].Success ? " هم" : "")} تأیید می‌کند";
        else if (NeedsWhat().Match(does) is { Success: true } why) does = does[why.Length..];
        // («کارمندانی که حادثه داشته‌اند پرونده را …»: they do it — of people, only where somebody else is said to act)
        else if (m.Groups["p"].Success || !Too().IsMatch(does)) return m.Value;
        // (whoever begins it is told of first: «کارکنانی که قصد سفر دارند درخواست … را ثبت می‌کنند»)
        if (m.Groups["p"].Success && m.Index == 0) return m.Value;
        var been = m.Groups["d"].Success ? m.Groups["d"].Value + " باشد" : m.Groups["h"].Success ? (m.Groups["h"].Value.Length > 0 ? "نداشته باشد" : "داشته باشد") : "باشد";
        // («که با ارز انجام می‌شود»: is with it; «که قسطی خریداری می‌شود» keeps its verb)
        if (been == "باشد" && m.Groups["v"].Value.Contains("شو", StringComparison.Ordinal) && !Placed().IsMatch(of)) return m.Value;
        return $"اگر {thing} {of} {been}، {does}";
    });

    [GeneratedRegex(@"(?<![\p{L}\u200c])(?:هم|نیز)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Too();

    [GeneratedRegex(@"(?<=^|[.؛\n]\s{0,3})(?:فقط\s+|تنها\s+|همان\s+)?(?:موافقت|تأیید|تایید|امضای|نظر|تصویب)\s+(?<w>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,4}?)\s+(?:کافی\s?(?:است|ه|هست)|بس\s+است|کفایت\s+می[\s\u200c]?کند)\s*(?:[.؛]\s*|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Enough();

    private readonly record struct Bit(string Text, string Word, int From, int To, bool Inside);
    private enum Verb { None, Main, Past }

    /// <summary>The text with «اگر» and «وقتی» where they were left out; the same text where nothing was.</summary>
    /// <param name="notes">What is said of a refusal that is in no step.</param>
    public static string Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, List<string>? notes = null)
    {
        text = OnlyThose(AnyWay(text, notes));
        // (only of somebody who does it too: «… تأیید می‌کند مگر مبلغ بیشتر باشد که کمیته تأیید می‌کند» is one or the other, and read as such)
        text = Unless().Replace(text, m => Too().IsMatch(m.Groups["r"].Value) ? $". اگر {m.Groups["c"].Value}، {m.Groups["r"].Value}" : m.Value);
        // «موافقت رئیس شعبه کافی است»: told before it, or told by it
        text = Enough().Replace(text, m => !StagesText.Whole(m.Groups["w"].Value, names) ? m.Value : Patterns.IsMatch(text[..m.Index], Regex.Escape(m.Groups["w"].Value) + @"\s[^.\n]{0,160}?(?:تأیید|تایید|موافقت|رد|امضا|تصویب|قبول)") ? "" : $"{m.Groups["w"].Value} تأیید می‌کند. ");
        var made = new StringBuilder();
        var done = 0;
        foreach (Match s in Sentence().Matches(text))
            // (arrows and signs of equality are notes, which are read as such)
            if (s.Length is > 8 and < 900 && s.Value.AsSpan().IndexOfAny("→←⇒=>") < 0 && One(s.Value, names) is { } said)
            {
                made.Append(text, done, s.Index - done).Append(said);
                done = s.Index + s.Length;
            }
        return Decides(Deciders(done == 0 ? text : made.Append(text, done, text.Length - done).ToString(), names), names, notes);
    }

    /// <summary>«اگر مدیر مالی رد کرد تمام است. اگر تأیید کرد …», where nothing was said of him before: that he decides.</summary>
    private static string Deciders(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        // («اگر تأییدکننده موافقت نکرد»: whoever of them)
        if (Decides().Match(text) is not { Success: true } m || !StagesText.Whole(m.Groups["w"].Value, names) || ComposerText.Words(m.Groups["w"].Value) is ["تاییدکننده" or "تصویبکننده" or "امضاکننده" or "مسوول" or "مسئول" or "او" or "وی" or "ایشان" or "طرف", ..] and { Length: 1 } || ComposerText.Norm(m.Groups["w"].Value).Contains("کننده", StringComparison.Ordinal) || Lexicon.Applicants.Any(a => a.SequenceEqual(ComposerText.Words(m.Groups["w"].Value))) || Lexicon.Outside.Contains(ComposerText.Words(m.Groups["w"].Value)[0])
            || ComposerText.ContainsWords(text[..m.Index], m.Groups["w"].Value)) return text;
        var outcome = m.Groups["d"].Value;
        if (Agrees().Match(outcome) is { Success: true } agrees) outcome = agrees.Groups["y"].Success == agrees.Groups["b"].Value.StartsWith('ن') ? "رد کرد" : "تأیید کرد";
        return $"{text[..m.Index]}{m.Groups["w"].Value} تأیید یا رد می‌کند. {m.Groups["i"].Value} {outcome}{text[(m.Index + m.Length)..]}";
    }

    [GeneratedRegex(@"^(?:(?<y>موافق)|مخالف)\s+(?<b>\p{L}+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Agrees();
    [GeneratedRegex(@"(?<=^|[.؛\n]\s{0,3})(?<i>(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]?که))\s+(?<w>[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,4}?)\s+(?<d>(?:رد|مخالفت|قبول|موافقت)\s+(?:کرد|کند|کنه|بکند|نکرد|نکند|نکنه)|(?:موافق|مخالف)\s+(?:بود|نبود|باشد|باشه|نباشد)|(?:ن?پذیرفت|بپذیرد|نپذیرد))(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Decides();

    private static string? One(string said, IReadOnlyList<(string Kind, string Name)> names)
    {
        var depth = 0;
        var bits = new List<Bit>();
        foreach (Match m in Bits().Matches(said))
        {
            if (m.Value is "(" or "«") depth++;
            bits.Add(new Bit(m.Value, ComposerText.Norm(m.Value), m.Index, m.Index + m.Length, depth > 0));
            if (m.Value is ")" or "»" && depth > 0) depth--;
        }
        bool Letter(int i) => i >= 0 && i < bits.Count && char.IsLetter(bits[i].Text[0]);
        bool Comma(int i) => i >= 0 && i < bits.Count && bits[i].Text is "،" or "," or ":";
        // where each clause ends: at its verb
        Verb Of(int i)
        {
            if (!Letter(i) || bits[i].Inside) return Verb.None;
            var w = bits[i].Word;
            if (i > 0 && Lexicon.Continuous.Contains(bits[i - 1].Word)) return Verb.Main;
            if (w.Contains(' ') && w.Split(' ') is [.. , var last] parts && Lexicon.Continuous.Contains(parts[0])) return Lexicon.Finite.Contains(last) || last.Length > 1 ? Verb.Main : Verb.None;
            // («زیاد اومده باشه»، «درست شده بود»: one verb)
            if (Letter(i + 1) && (Been.Contains(bits[i + 1].Word) || bits[i + 1].Word is "بود" or "نبود" or "بودند" or "نبودند") && w.Length > 3 && w[^1] == 'ه') return Verb.None;
            if (Been.Contains(w) || MayI.Contains(w) && i > 0 && (Yes.Contains(bits[i - 1].Word) || bits[i - 1].Word is "رد" or "مخالفت")) return Verb.Past;
            if (Past.Contains(w))
                // («نوع خرید»، «رسید امضاشده»، «تاریخ برگشت»، «برای ساخت»، «در نبود رئیس شعبه»: nouns, unless they are said of something done: «کتاب که برگشت …»)
                return !Nouns.Contains(w) || i > 0 && bits[i - 1].Word == "که" || w == "گذشت" && Comma(i - 1) || w == "نبود" && i > 0 && Letter(i - 1) && bits[i - 1].Word is not ("در" or "علت" or "دلیل" or "صورت" or "بخاطر" or "از") ? Verb.Past : Verb.None;
            return Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w) ? Verb.Main : Verb.None;
        }
        var clauses = new List<(int From, int To, Verb Verb)>();
        var from = 0;
        for (var i = 0; i < bits.Count; i++)
        {
            if (Of(i) is not (not Verb.None and var verb)) continue;
            clauses.Add((from, i, verb));
            from = i + 1;
        }
        if (clauses.All(c => c.Verb != Verb.Past)) return null;
        var edits = new List<(int At, int To, string Text)>();
        string? did = null;
        // (what the case before it says is done, without a verb, stands in this clause too)
        var after0 = -1;
        for (var k = 0; k < clauses.Count; k++)
        {
            var (start, end, verb) = clauses[k];
            if (verb != Verb.Past) continue;
            // («می‌خواهد | غرفه داشته باشد»: what is wanted; «اگر خدمت باشد یا | مبلغ آن بیشتر از … باشد، …»: one condition of two parts)
            if (k > 0 && !Comma(start) && bits[start].Word is not ("و" or "یا" or "ولی" or "اما") && !Enumerable.Range(start, end - start).Any(Comma)) continue;
            if (k > 0 && k != after0 && clauses[k - 1].Verb == Verb.Past && start <= end && (bits[start].Word is "و" or "یا" || !Comma(start) || start + 1 < bits.Count && bits[start + 1].Word is "و" or "یا")) continue;
            // («برمی‌گردونه به خودش، | کامل باشه میره …»: what is left of the clause before it ends at the comma)
            if (k > 0 && Enumerable.Range(start, end - start).LastOrDefault(Comma, -1) is >= 0 and var over) start = over + 1;
            // (a line's number or mark, and what only leads to it)
            while (start < end && (Comma(start) || Leads.Contains(bits[start].Word) || k == 0 && !Letter(start) && !Letter(start + 1) && start < 2 || k == 0 && start < 3 && bits[start].Text is "-" or "–" or ")" or "•" or "*" or "۔")) start++;
            var next = end + 1;
            var comma = Comma(next);
            while (Comma(next)) next++;
            // «بیمه ۱۵ روز وقت داره، گذشت به رئیس رفاه خبر بره»: not done in that time
            if (start == end && bits[end].Word is "گذشت" && next < bits.Count && k > 0 && TimeGiven().IsMatch(said[..bits[end].From]))
            {
                edits.Add((bits[start].From, bits[next].From, "اگر در این مهلت انجام نشد، "));
                continue;
            }
            if (start >= end && !(bits[end].Word is "نبود" or "نداشت" or "نشد" or "بود" or "داشت" or "شد" && edits.Count > 0) || next >= bits.Count || end - start > 12) continue;
            // «هر سه که تمام شد …»: after all of them; «هر کدام کارشان تمام شد باید بنویسند …»: each writes it
            if (AllDone().IsMatch(said[bits[start].From..bits[end].To])) { edits.Add((bits[start].From, bits[next].From, "سپس ")); continue; }
            if (EachDone().Match(said[bits[start].From..bits[end].To]) is { Success: true } each) { edits.Add((bits[start].From, bits[next].From, each.Groups["w"].Value + " ")); continue; }
            // «هر کدام مخالفت کرد وسایل سر جایشان می‌مانند»: whoever of them; «هر کس این کار را نکرد مدیرش باخبر شود»
            if (AnyRefused().Match(said[bits[start].From..bits[end].To]) is { Success: true } any) { edits.Add((bits[start].From, bits[next].From, $"اگر {any.Groups["w"].Value.Trim()} رد کرد، ")); continue; }
            if (Wherever().IsMatch(said[bits[start].From..bits[end].To])) { edits.Add((bits[start].From, bits[next].From, "اگر در هر مرحله رد شد، ")); continue; }
            if (AnyLate().IsMatch(said[bits[start].From..bits[end].To])) { edits.Add((bits[start].From, bits[next].From, "اگر در مهلت انجام نشد، ")); continue; }
            // «نامه‌ای که ایراد داشته باشد با شرح آن به دبیرخانه برمی‌گردد»: of one that is so
            if (OneThat().Match(said[bits[start].From..bits[end].To]) is { Success: true } one && k + 1 < clauses.Count && clauses[k + 1].Verb == Verb.Main && bits[next].Word is not ("و" or "که" or "را" or "رو" or "یا"))
            {
                var thing = one.Groups["n"].Value;
                edits.Add((bits[start].From, bits[next].From, $"اگر {(ComposerText.Norm(thing) is "کس" or "شخص" or "فرد" or "همکار" or "نفر" ? "متقاضی" : thing)} {one.Groups["c"].Value}، "));
                continue;
            }
            // «امضا که شد …»، «تیم توسعه که ساخت …»، «بیشتر از یک ماه که شد …»
            if (Enumerable.Range(start, end - start).FirstOrDefault(i => bits[i].Word == "که", -1) is > 0 and var that)
            {
                // («به همکاری که درخواست را داده بود»، «خود معاونی که گزارش داده بود»: who it is, not when)
                if (that > start && end - that <= 4 && !Enumerable.Range(start, that - start).Any(i => bits[i].Word is "به" or "از" or "با" or "برای" or "توسط" or "خود") && bits[start].Word is not "در" && !Enumerable.Range(start, end - start).Any(i => i != that && Told.Contains(bits[i].Word)) && After(said, bits, start, that, end, names) is { } after)
                {
                    edits.Add((bits[start].From, bits[next].From, after));
                    did = null;
                }
                continue;
            }
            if (Enumerable.Range(start, end - start).Any(i => Told.Contains(bits[i].Word)) || bits[next].Word is "که" or "را" or "رو" || bits[next].Word == "تا" && !(next + 1 < bits.Count && (char.IsDigit(bits[next + 1].Text[0]) || Numbers.Contains(bits[next + 1].Word)))) continue;
            // (both: «کالا رسید و انباردار تحویل می‌گیرد»; «مدارک کامل بود و مبلغ درست بود، …» is one condition of two parts)
            var main = k + 1;
            var ands = bits[next].Word is "و" or "یا";
            while (ands && main < clauses.Count && clauses[main].Verb == Verb.Past && !Enumerable.Range(clauses[main].From, clauses[main].To - clauses[main].From).Any(i => Told.Contains(bits[i].Word)))
            {
                next = clauses[main].To + 1;
                comma = Comma(next);
                while (Comma(next)) next++;
                ands = next < bits.Count && bits[next].Word is "و" or "یا";
                main++;
            }
            if (ands || next >= bits.Count) continue;
            // «قبول شد، به نگهبانی پیام برود، رد شد، | فقط به رئیس واحد»: what is done was said before
            string? left = null;
            // «شبکه قطع باشه | مال واحد ارتباطاته، | قطعه خراب شده باشه …»: a clause without a verb of its own
            if (main < clauses.Count && clauses[main].Verb == Verb.Past && Enumerable.Range(next, clauses[main].To - next).LastOrDefault(Comma, -1) is >= 0 and var closes && closes - next is >= 2 and <= 8) (did, after0) = (null, main);
            else if (main >= clauses.Count)
            {
                if (did is null || !comma) continue;
                left = did;
            }
            else if (clauses[main].Verb != Verb.Main && !(clauses[main].From <= next && MayI.Contains(bits[clauses[main].To].Word))) continue;
            else did = Doing(said, bits, next, clauses[main].To);
            var (lead, rest) = Whose(said, bits, start, end, next, names);
            edits.Add((bits[start].From, bits[next].From, $"{lead}اگر {rest}، "));
            if (left is not null) edits.Add((bits[^1].To, bits[^1].To, " " + left));
            k = main - 1;
        }
        if (edits.Count == 0) return null;
        var made = new StringBuilder();
        var at = 0;
        foreach (var (f, t, word) in edits)
        {
            made.Append(said, at, f - at).Append(word);
            at = t;
        }
        return made.Append(said, at, said.Length - at).ToString();
    }

    /// <summary>Whoever a condition begins with, before it, where what they do is told after it: «مسئول رفاه | واحد خالی داشت | شماره‌اش را می‌زند». (Not of an approval: «مدیر رد کرد تمام است».)</summary>
    private static (string Who, string What) Whose(string said, List<Bit> bits, int start, int end, int next, IReadOnlyList<(string Kind, string Name)> names)
    {
        var whole = said[bits[start].From..bits[end].To];
        if (Enumerable.Range(start, end - start).Any(i => Yes.Contains(bits[i].Word) || bits[i].Word is "رد" or "مخالفت" or "مخالف" or "موافق")) return ("", whole);
        for (var to = Math.Min(end - 1, start + 6); to > start; to--)
        {
            // («مسئول رفاه | واحد خالی داشت»: what they have is two words at least)
            if (end - to < (bits[end].Word is "داشت" or "نداشت" ? 2 : 1)) continue;
            var name = said[bits[start].From..bits[to - 1].To];
            if (StagesText.Whole(name, names) && !StagesText.Whole(said[bits[next].From..bits[Math.Min(bits.Count - 1, next + 1)].To], names)) return (name + " ", said[bits[to].From..bits[end].To]);
        }
        return ("", whole);
    }

    /// <summary>What is done after a condition, in its last words: «پیام برود».</summary>
    private static string Doing(string said, List<Bit> bits, int next, int to)
    {
        var from = to;
        while (from > next && Lexicon.Continuous.Contains(bits[from - 1].Word)) from--;
        if (from > next && char.IsLetter(bits[from - 1].Text[0]) && (Lexicon.Work.Contains(bits[from - 1].Word) || bits[from - 1].Word is "پیام" or "پیامک" or "خبر" or "اطلاع" or "تحویل" or "نامه")) from--;
        return said[bits[from].From..bits[to].To];
    }

    private static readonly Dictionary<string, string> Now = new(StringComparer.Ordinal)
    {
        ["ساخت"] = "می‌سازد", ["کرد"] = "می‌کند", ["کردند"] = "می‌کنند", ["داد"] = "می‌دهد", ["دادند"] = "می‌دهند", ["گرفت"] = "می‌گیرد", ["گرفتند"] = "می‌گیرند", ["نوشت"] = "می‌نویسد", ["زد"] = "می‌زند", ["فرستاد"] = "می‌فرستد",
        ["اورد"] = "می‌آورد", ["برد"] = "می‌برد", ["خرید"] = "می‌خرد", ["گذاشت"] = "می‌گذارد", ["دید"] = "می‌بیند", ["پذیرفت"] = "می‌پذیرد", ["پذیرفتند"] = "می‌پذیرند",
    };

    /// <summary>What comes after something was done: a step of whoever did it («تیم توسعه می‌سازد. سپس …»), the approval told already («سپس …»), or the time of it («وقتی کتاب برگشت، …»).</summary>
    private static string? After(string said, List<Bit> bits, int start, int that, int end, IReadOnlyList<(string Kind, string Name)> names)
    {
        var what = said[bits[start].From..bits[that - 1].To];
        var rest = that + 1 < end ? said[bits[that + 1].From..bits[end - 1].To] : "";
        var verb = bits[end].Word;
        // («ده روز که گذشت …», «هر دو که تأیید کردند …»: read as they stand)
        if (Been.Contains(verb) || MayI.Contains(verb) || verb == "گذشت" || bits[start].Word is "هر" or "هردو" or "همه") return null;
        // «بیشتر از یک ماه که شد»: how much it is
        if (bits[start].Word is "بیشتر" or "کمتر" or "بالای" or "زیر" or "بیش" or "پایین" or "بالاتر" && rest.Length == 0) return $"اگر {what} {said[bits[end].From..bits[end].To]}، ";
        if (that - start == 1 && Yes.Contains(bits[start].Word) && rest.Length == 0 && verb is "شد" or "شدند" or "کرد" or "کردند") return "سپس ";
        if (Now.TryGetValue(verb, out var does) && StagesText.Whole(what, names)) return $"{what} {(rest.Length > 0 ? rest + " " : "")}{does}. سپس ";
        // («حساب‌هایی که صاحبشان پیدا نشد …»: some of many, in one case; «پرونده‌ای که ناقص شد …»: of one that is so)
        if (Many().IsMatch(what)) return null;
        if (that - start <= 2 && Some().Match(what) is { Success: true } some) return StagesText.Titled(some.Groups["n"].Value) ? null : $"اگر {some.Groups["n"].Value} {(rest.Length > 0 ? rest + " " : "")}{said[bits[end].From..bits[end].To]}، ";
        return $"وقتی {what} {(rest.Length > 0 ? rest + " " : "")}{said[bits[end].From..bits[end].To]}، ";
    }

    [GeneratedRegex(@"^(?<n>\p{L}{2,}(?:\s\p{L}+)?)(?:[\u200c\s]ای|\u200cی)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Some();
    [GeneratedRegex(@"ها(?:یی|ئی|ی)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Many();
}
