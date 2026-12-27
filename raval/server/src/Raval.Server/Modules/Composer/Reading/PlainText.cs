using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What a writer takes back, asks themselves or explains, made plain before the rules read it: «بعد مسئول تدارکات، نه ببخشید، اول کارشناس …» loses
/// what was taken back, «چه کسی شروع می‌کند؟ کارمند شعبه.» becomes a statement, «رئیس شعبه، یعنی خود من، …» keeps the first name. Words are
/// dropped or put in order; what the text does not say is never added. A text that has none of this stays as it is.
/// </summary>
internal static partial class PlainText
{
    private const string Time = @"(?:[0-9۰-۹]+|یک|یه|دو|سه|چهار|پنج|شش|شیش|هفت|هشت|نه|ده|پانزده|بیست|سی)\s+(?:روز|ساعت|هفته|ماه|دقیقه)(?:\s+(?:کاری|اداری))?";
    private const string Mistake = @"اشتباه\s+(?:گفتم|کردم|نوشتم)";

    /// <summary>«…، نه ببخشید، …»، «…؛ نه، اشتباه گفتم، …»: what is right before is taken back.</summary>
    /// <summary>«به موقع»، «به روز»، «به صرفه»: one word written in two.</summary>
    [GeneratedRegex(@"(?<!\p{L})به (?<w>موقع|صرفه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnTime();
    /// <summary>«(بله یا خیر)»، «(آره/نه)»: one way of writing it.</summary>
    [GeneratedRegex(@"\(\s*(?:بله|بلی|آری|آره|اره)\s*(?:یا|/|،|-|و)\s*(?:خیر|نه)\s*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex YesOrNo();

    [GeneratedRegex(@"(?<=[،,؛;.\s])(?:نه\s*[،,]?\s*(?:ببخشید|" + Mistake + @"|اشتباه\s+شد|صبر\s+کنید)|ببخشید\s*[،,]?\s*(?:" + Mistake + "|نه)|" + Mistake + @")(?!\p{L})\s*[،,؛:.]?\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TakenBack();
    [GeneratedRegex(@"^\s*(?:و\s+)?(?:بعدش|بعد|سپس|در\s+آخر|آخرش|آخر|اول|ابتدا)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Lead();
    [GeneratedRegex(@"^(?:اول|ابتدا)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex First();
    /// <summary>«سه روز است؛ نه، سه روز کم است، همان پنج روز کاری باشد».</summary>
    [GeneratedRegex("(?<a>" + Time + @")(?<mid>[^.\n؛;،,]{0,40}?)\s*[؛;.،,]\s*نه\s*[،,]?\s*" + Time + @"\s+(?:خیلی\s+)?(?:کم|زیاد|کوتاه|طولانی)\s*(?:است|هست|ه)?\s*[،,؛]?\s*(?:همان|همون|پس|بهتر\s+است|بهتره|بگذارید|بگذار|بشود)?\s*(?<b>" + Time + @")(?:\s*(?:باشد|باشه|بشود|شود|بشه|بگذارید|بگذار|خوب\s+است|خوبه))?(?:\s*[،,]\s*[^.\n؛،,]{0,30}?" + Time + ")?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Longer();
    /// <summary>«رئیس شعبه، یعنی خود من، …»: the same said again between two commas.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<w>[\p{L}\u200c]+)\s*[،,]\s*یعنی\s+(?<z>[^،,.؛:!؟?\n]{2,60}?)\s*[،,]\s*(?!و\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ThatIs();
    /// <summary>«…؛ منظورم وقتی است که … باشد، که در آن صورت …»: only then.</summary>
    [GeneratedRegex(@"\s*[؛،,.]\s*منظورم\s+(?:وقتی|زمانی|موقعی|حالتی)\s*(?:است|هست|ه)?\s*(?:که)?\s+(?<c>[^.؛\n]+?)(?:[،,]\s*(?:که\s+)?(?:در\s+آن\s+صورت|در\s+این\s+صورت|آن\s+وقت|اون\s+وقت)\s+|(?=[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnlyThen();
    /// <summary>«اگه گفت نه»: refused.</summary>
    [GeneratedRegex(@"(?<=(?:اگر|اگه|وقتی)\s[^.،,؛\n]{0,40}?)(?<!\p{L})(?:گفت|بگه|بگوید|گفتن|گفتند)\s+نه(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SaidNo();
    /// <summary>«صرفه‌جویی سالانه‌ای که فکر می‌کنه داره»: what they think of it says nothing.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<l>\p{L}[\p{L}\u200c]*)\s+که\s+(?:یکی|یک)\s+از\s+(?:این\s+(?:دو|سه|چهار|پنج|موارد)\s*(?:مورد|حالت|گزینه|مقدار)?\s*:?\s*)?(?<o>[^.؛:()\n]{3,110}?)\s+(?:است|هست|می[\s\u200c]?باشد|باشد)(?=\s*(?:[.،,؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OneOf();
    [GeneratedRegex(@"(?<=\p{L})\u200c?(?:ای|ی)\s+که\s+(?:فکر|گمان|تصور|خیال)\s+می[\s\u200c]?کن\p{L}+\s+(?:دارد|داره|است|هست|لازم\s+است|لازمه)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AsTheyThink();
    /// <summary>«… که صرفه‌جویی‌شون بالای صد میلیون تومنه …»: is.</summary>
    [GeneratedRegex(@"(?<=(?:که|اگر|اگه)\s[^.؛\n]{3,60}\s)(?<u>تومن|تومان|ریال|درصد|نفر)ه(?=\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Is();
    /// <summary>«بعد می‌رسه دست خانم رضایی که مبلغ را تعیین کنه»، «دست کیومرث شریفیه که …»: what they do with it.</summary>
    [GeneratedRegex(@"(?:می[\s\u200c]?(?:ره|رسه|رود|رسد|دن|دهند|دیم|دهیم)\s+)دست\s+(?<n>[^،,.؛\n]{3,50}?)\s*(?:\s+که|[،,])\s+(?:(?:اون|آن|او|ایشون|ایشان)\s+(?:هم\s+)?)?(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InHandsOf();
    [GeneratedRegex(@"(?<!\p{L})دست\s+(?<n>(?:\p{L}+\s+){0,3}\p{L}+ی)ه\s+که\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsInHandsOf();

    /// <summary>«رئیس شعبه مورد نظر»: the branch asked for.</summary>
    [GeneratedRegex(@"(?<h>(?<!\p{L})(?:رئیس|رییس|مدیر|معاون|سرپرست|مسئول)\s+(?:شعبه|شعبهٔ|واحد|اداره|بخش))\s+مورد\s+نظر(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Wanted();

    [GeneratedRegex(@"(?<q>[^.!؟?\n]*[؟?])|(?<s>[^.!؟?\n]+[.!]?)|\n", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Said();
    [GeneratedRegex(@"^(?:نه|خیر|نخیر)(?!\p{L})\s*[،,؛]?\s*(?<r>.*)$", RegexOptions.Singleline, ReadingTime.PatternMs)] private static partial Regex No();
    [GeneratedRegex(@"^(?:بله|بلی|آره|اره)(?!\p{L})\s*[،,؛]?\s*(?<r>.*)$", RegexOptions.Singleline, ReadingTime.PatternMs)] private static partial Regex Yes();
    [GeneratedRegex(@"^(?:لازم\s+نیست|نیازی\s+نیست|نیاز\s+نیست|نمی[\s\u200c]?خواهیم|نمی[\s\u200c]?خوایم|نداریم|ندارد|ندارند|نداره|ندارن|فرقی\s+ندارد|همین\s+کافی\s+است|کافی\s+است|همین)(?:\s|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex NoMore();
    [GeneratedRegex(@"(?<!\s)\s*(?:[،,]\s*)?(?:(?:چه\s+(?:می[\s\u200c]?شود|میشه|کنیم|کار\s+کنیم|اتفاقی\s+می[\s\u200c]?افتد|باید\s+کرد)|چه|چی|چطور)\s*)?[؟?]\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ThenWhat();

    [GeneratedRegex(@"(?<and>\s{1,3}و\s{1,3}|\s{0,3}،\s{0,3}|(?<!\s)\s{1,3})(?:چک[\s\u200c]*لیست|فهرست\s+کنترل|معیارها|معیارهای\s+\p{L}+|شاخص[\s\u200c]?ها|شاخص[\s\u200c]?های\s+\p{L}+|موارد|فرم\s+ارزیابی|جدول\s+ارزیابی|سؤالات|سوالات)\s*\((?<o>[^()\n]{5,250})\)\s*(?:را|رو)\s+(?<verb>(?:تکمیل|پر|ثبت|بررسی|ارزیابی|کنترل|وارد)\s+می[\s\u200c]?کن(?:د|ند))\s+و\s+(?:به\s+هر\s*[\u200c]?(?:کدام|یک|مورد)|هر\s*[\u200c]?(?:کدام|یک|مورد)\s+را)\s+(?:از\s+|بین\s+)?(?<lo>[0-9۰-۹]{1,3})\s*(?:تا|و|الی)\s*(?<hi>[0-9۰-۹]{1,3})\s+(?<what>نمره|امتیاز)\s+(?:می[\s\u200c]?ده(?:د|ند)|می[\s\u200c]?کن(?:د|ند))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex EachMarked();

    /// <summary>«۱- کارمند: … ۲- مدیر مستقیم: … ۳- …» written on in one line.</summary>
    [GeneratedRegex(@"(?<=^|[\s:؛;.،])(?<n>[0-9۰-۹]{1,2})\s?[-–.)ـ]\s*(?=\p{L})", RegexOptions.Multiline, ReadingTime.PatternMs)] private static partial Regex Item();

    /// <summary>«و و و و …»: a word that is only repeated says no more than once, and the rules go over what opens a sentence word by word.</summary>
    [GeneratedRegex(@"(?<!\p{L})(?<w>(?!(?:هزار|میلیون|میلیارد)(?!\p{L}))\p{L}+)(?:[\s\u200c]+\k<w>(?!\p{L})){3,}", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OnlyRepeated();

    /// <summary>«مرحله اول مدیر مستقیم تأیید کند. در مرحله دوم، …»: where a stage opens in running text.</summary>
    [GeneratedRegex(@"(?<=^|[.\n؛;،,:!]\s{0,3}|(?<!\p{L})(?:کند|کنند|بکند|کنه|کنن|دهد|دهند|بدهد|بدهند|بده|بدن|شود|شوند|بشود|بشه|گردد|است|باشد|باشه|نویسد|بنویسد|بزند|زند|میکنه|میشه|میده)\s{1,2}(?=و\s))(?<lead>(?:و\s+|سپس\s+|بعد\s+|بعدش\s+|حالا\s+)?(?:(?:در|برای|طی|توی)\s+)?)(?<w>مرحله[\u200c\s]?ی|مرحله[ٔ]?|گام|فاز|قدم)\s+(?<n>اول|نخست|دوم|سوم|چهارم|پنجم|ششم|هفتم|هشتم|نهم|دهم|[0-9۰-۹]{1,2}|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده)(?:\s+هم)?(?<mark>\s*[:،,–—-]\s*|\s+(?=[\p{L}(])(?!که(?!\p{L})|و(?!\p{L})|یا(?!\p{L})|تا(?!\p{L})))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Stage();

    private static readonly string[][] Counted = [["اول", "نخست", "یک"], ["دوم", "دو"], ["سوم", "سه"], ["چهارم", "چهار"], ["پنجم", "پنج"], ["ششم", "شش"], ["هفتم", "هفت"], ["هشتم", "هشت"], ["نهم", "نه"], ["دهم", "ده"]];

    /// <summary>Stages counted from the first in running text, a line for each («مرحله اول: …»); one that is not of such a count stays in its sentence.</summary>
    private static string Staged(string text)
    {
        var at = new List<Match>();
        foreach (Match m in Stage().Matches(text))
        {
            var said = PersianText.ToLatinDigits(m.Groups["n"].Value);
            var n = int.TryParse(said, out var number) ? number : Array.FindIndex(Counted, c => c.Contains(said)) + 1;
            if (n == at.Count + 1) at.Add(m);
        }
        if (at.Count < 2) return text;
        var made = new StringBuilder();
        var from = 0;
        foreach (var m in at)
        {
            var before = text[from..m.Index].TrimEnd(' ', '\u200c', '،', ',', '؛', ';');
            made.Append(before);
            if (made.Length > 0 && made[^1] != '\n') made.Append('\n');
            made.Append("مرحله ").Append(m.Groups["n"].Value).Append(text[m.Index + m.Length] == '(' ? " " : ": ");
            from = m.Index + m.Length;
        }
        // «مرحله ۱ (کارمند): فیلدهای مرحله: گیرنده گواهی، …»: what the stage has, a line of its own
        return OfStage().Replace(made.Append(text[from..]).ToString(), "\n${k}: ");
    }

    [GeneratedRegex(@"(?<=[:.،]|\p{L})[ \t]+(?<k>فیلدها|مهلت|مسئول|شرط|در صورت رد)(?:ی)?(?:\s*(?:\u200c)?های)?(?:\s+(?:این\s+)?مرحله)?\s*:\s*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfStage();

    /// <summary>«سازوکار پیشنهادات کارکنان به این صورت است که هر کارمند …»: what it is, then how it goes.</summary>
    [GeneratedRegex(@"^\s*(?<t>[^\s.:؛،][^.:\n؛،]{2,89}?)\s+(?:(?:به|بدین)\s+(?:این\s+|اون\s+)?(?:صورت|شکل|ترتیب|نحو|شرح|گونه)|این[\s\u200c]?(?:طور|گونه|جور)(?:ی)?)\s+(?:(?:است|هست|باشد|باشه|می[\s\u200c]?باشد)(?:\s+که|\s*[:،])|که)\s+(?=\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex SaidThus();

    /// <summary>A list numbered from one inside a line, a line for each.</summary>
    private static string Listed(string text)
    {
        var made = new List<string>();
        foreach (var line in text.Split('\n'))
        {
            var from = 0;
            var next = 1;
            var at = new List<int>();
            foreach (Match m in Item().Matches(line))
                if (int.Parse(PersianText.ToLatinDigits(m.Groups["n"].Value), System.Globalization.CultureInfo.InvariantCulture) == next) { at.Add(m.Index); next++; }
            if (at.Count < 3) { made.Add(line); continue; }
            foreach (var i in at) { if (line[from..i].Trim().Length > 0) made.Add(line[from..i].Trim()); from = i; }
            made.Add(line[from..].Trim());
        }
        return string.Join('\n', made);
    }

    /// <summary>«میکند»، «نمیشود»: a verb joined to its «می» in writing (spoken forms — «میکنه» — are known as they are).</summary>
    [GeneratedRegex(@"(?<!\p{L})(?<m>ن?می|بر\u200c?ن?می|باز\u200c?ن?می|در\u200c?ن?می)(?=(?:کن(?:د|ند|یم|ید|م)|کرد(?:ند|یم)?|ش(?:ود|وند|ویم)|شد(?:ند)?|ده(?:د|ند|یم|ید|م)|داد(?:ند|یم)?|گیر(?:د|ند|یم)|گرفت(?:ند)?|رس(?:د|ند|یم)|رو(?:د|ند|یم)|رفت(?:ند)?|یاب(?:د|ند)|گرد(?:د|ند)|گردان(?:د|ند)|دار(?:د|ند)|خواه(?:د|ند|یم|م)|توان(?:د|ند|یم)|زن(?:د|ند|یم)|آی(?:د|ند)|ساز(?:د|ند)|نویس(?:د|ند|یم)|فرست(?:د|ند|یم)|پرداز(?:د|ند)|پذیر(?:د|ند)|گذار(?:د|ند|یم)|خر(?:د|ند|یم)|فروش(?:د|ند)|بند(?:د|ند)|بین(?:د|ند)|گوی(?:د|ند)|پرس(?:د|ند|یم)|آور(?:د|ند|یم)|خوان(?:د|ند)|دان(?:د|ند|یم)|مان(?:د|ند)|کش(?:د|ند)|بر(?:د|ند|یم)|سپار(?:د|ند|یم)|شمار(?:د|ند)|شمر(?:د|ند)|رسان(?:د|ند)|سنج(?:د|ند)|انداز(?:د|ند)|نمای(?:د|ند)|باش(?:د|ند)|انجام(?:د|ند)|افت(?:د|ند))(?!\p{L}))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Joined();

    /// <summary>
    /// What says nothing, folded before any rule reads the text (<see cref="Letters"/>, the form agent's <see cref="FormText.Read"/>, the
    /// sentences' plan <see cref="Pipeline.HeuristicPlanner"/>): three or more blanks, half-spaces and invisible marks in a row (spaces, tabs,
    /// no-break and typographic spaces, zero-width spaces and joiners) as one space — one half-space where none of them is a blank, nothing where
    /// all are marks —, and more than two line breaks in a row, with the blank lines between them, as two. Shorter runs stay as they are, so a
    /// text written as people write reads as it did, and no rule meets a run longer than that: a pattern that tries a run every way would take
    /// time with its length (docs/spec/COMPOSER.md §2.1). Only the reading's copy is folded: the person's own words beside each step are looked
    /// for in the text as they wrote it (<see cref="SaidIn"/>).
    /// </summary>
    public static string Fold(string text)
    {
        StringBuilder? sb = null;
        var copied = 0;
        for (var i = 0; i < text.Length;)
        {
            if (!Folded(text[i])) { i++; continue; }
            var start = i;
            while (i < text.Length && Folded(text[i])) i++;
            if (i - start < 3 || FoldRun(text.AsSpan(start, i - start)) is not { } folded) continue;
            (sb ??= new StringBuilder(text.Length)).Append(text, copied, start - copied).Append(folded);
            copied = i;
        }
        return sb is null ? text : sb.Append(text, copied, text.Length - copied).ToString();
    }

    /// <summary>A run of what <see cref="Fold"/> folds, folded; null where it stays as it is.</summary>
    private static string? FoldRun(ReadOnlySpan<char> run)
    {
        int breaks = 0, first = -1, last = -1;
        for (var k = 0; k < run.Length; k++)
        {
            // («\r\n» is one line break)
            if (!Break(run[k]) || run[k] == '\r' && k + 1 < run.Length && run[k + 1] == '\n') continue;
            breaks++;
            if (first < 0) first = k > 0 && run[k] == '\n' && run[k - 1] == '\r' ? k - 1 : k;
            last = k;
        }
        if (breaks > 2) return Blanks(run[..first]) + "\n\n" + Blanks(run[(last + 1)..]);
        // (one line break or two stay; what is before, between and after them is folded on its own)
        var sb = new StringBuilder(run.Length);
        var changed = false;
        for (var k = 0; k < run.Length;)
        {
            if (Break(run[k])) { sb.Append(run[k++]); continue; }
            var from = k;
            while (k < run.Length && !Break(run[k])) k++;
            var part = Blanks(run[from..k]);
            changed |= part.Length != k - from;
            sb.Append(part);
        }
        return changed ? sb.ToString() : null;
    }

    /// <summary>Blanks, half-spaces and marks in a row: three or more as one space (one half-space where none is a blank, nothing where all are
    /// marks), fewer as they are.</summary>
    private static string Blanks(ReadOnlySpan<char> part)
    {
        if (part.Length < 3) return part.ToString();
        var half = false;
        foreach (var c in part)
            if (c == '\u200c') half = true;
            else if (char.IsWhiteSpace(c)) return " ";
        return half ? "\u200c" : "";
    }

    /// <summary>What <see cref="Fold"/> folds: any blank or line break, a half-space, a zero-width space, joiner or word joiner.</summary>
    private static bool Folded(char c) => char.IsWhiteSpace(c) || c is '\u200c' or '\u200b' or '\u200d' or '\u2060';

    private static bool Break(char c) => c is '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029';

    /// <summary>
    /// The letters the rules are written in: the Arabic keyboard's yeh, kaf and digits as Persian ones, the shapes a PDF or an old program leaves
    /// («ﻻ») as letters, a no-break space as a space, the marks of direction gone, Word's hidden hyphen as the half-space it stands for, and
    /// «میکند» with its half-space. The person's own text stays as they wrote it, its blanks folded (<see cref="Fold"/>).
    /// </summary>
    public static string Letters(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
            switch (ch)
            {
                case '\u064A' or '\u0649': sb.Append('ی'); break;
                case '\u0643': sb.Append('ک'); break;
                case >= '\u0660' and <= '\u0669': sb.Append((char)('۰' + (ch - '\u0660'))); break;
                case '\u00A0' or '\u202F' or (>= '\u2000' and <= '\u200A') or '\u3000': sb.Append(' '); break;
                case '\u200E' or '\u200F' or '\u061C' or '\uFEFF' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'): break;
                case '\u00AC' or '\u00AD': sb.Append('\u200c'); break;
                case >= '\uFB50' and <= '\uFDFB' or >= '\uFE70' and <= '\uFEFC': sb.Append(Letters(ch.ToString().Normalize(NormalizationForm.FormKC))); break;
                default: sb.Append(ch); break;
            }
        var now = LeftOver().Replace(UpToDate().Replace(Compound().Replace(Too().Replace(Joined().Replace(Fold(sb.ToString()), "${m}\u200c"), "${w}ش هم"), "${a}\u200c${b}"), "به\u200cروز"), "مانده");
        now = TakesUp().Replace(now, m => "بردار" + (m.Groups["e"].Success ? m.Groups["e"].Value : m.Groups["s"].Value == "ه" ? "د" : "ند"));
        now = IsTheirs().Replace(Otherwise().Replace(now, "وگرنه"), "او است");
        now = Behind().Replace(now, " ${o} ${r} ");
        return TheirUnit().Replace(now, m => $"{m.Groups["h"].Value} {(m.Groups["u"].Success ? m.Groups["u"].Value : m.Groups["s"].Value[..^1] + "ه")} خودش");
    }

    /// <summary>«نتیجه را (وارد، ناوارد) مشخص می‌کند»: what its brackets say belongs to the name before «را».</summary>
    [GeneratedRegex(@"(?<=[\p{L}\u200c])[ \t]{1,3}(?<r>را|رو)[ \t]{1,3}(?<o>\([^()\n]{2,200}\))[ \t]{1,3}(?=(?:مشخص|تعیین|انتخاب|ثبت|وارد|اعلام|درج|تکمیل|ذکر|می[ \u200c]?نویس|بنویس|می[ \u200c]?کن))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Behind();

    /// <summary>«مدیر واحدش»، «رئیس اداره‌اش»، «مدیر بخششان»: the head of their own unit, as «مدیر واحد خودش».</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<h>مدیر|رئیس|رییس|سرپرست|معاون|مسئول|مسوول)[ \u00A0]+(?:(?<u>واحد|بخش|اداره|شعبه|دایره|قسمت|دفتر)(?:[\s\u200c]?(?:اش|شان|شون)|ش)|(?<s>ادارش|شعبش))(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TheirUnit();

    /// <summary>«پیاده سازی»، «بسته بندی»، «راه اندازی» typed without the half-space: one word.</summary>
    [GeneratedRegex(@"(?<!\p{L})(?<a>پیاده|آماده|مستند|شبیه|بهینه|یکسان|فعال|غیرفعال|ذخیره|شخصی|مسدود|جمع|دسته|بسته|رتبه|طبقه|زمان|قالب|راه|بار|سرمایه|قیمت|علامت|شماره|هدف|نشانه|کد|به[\s\u200c]?روز|اطلاع) (?<b>سازی|بندی|اندازی|گذاری|رسانی)(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Compound();

    /// <summary>«بنر را برمی‌دارد»: takes it up; read apart it would say that it has something («دارد»).</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])بر[\s\u200c]?می[\s\u200c]?(?:دار(?<e>د|ند)|دار(?<s>ه|ن))(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TakesUp();

    /// <summary>«یه روز مونده به آخر مهلت»: how long before, and no verb.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])مونده(?=\s(?:به|تا)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex LeftOver();

    /// <summary>«سیستم را به روز می‌کند»: brought up to date.</summary>
    [GeneratedRegex(@"(?<!\p{L})به\s+روز(?=\s*(?:\u200c?رسانی|می[\s\u200c]|کن(?:د|ند|یم)|شود|بشود|بشه|نمای|شد))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex UpToDate();

    /// <summary>«… تأیید می‌کند و گرنه رئیس شعبه»، «و الا …» written apart: the one word that opens the other way.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])و[ \t\u200c]{1,3}(?:گر[ \t\u200c]{0,2}نه|[اإ]لّ?ا)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Otherwise();

    /// <summary>«تأیید با مدیر مستقیم اوست و …»: «او است», the verb that ends what is said there.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])اوست(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsTheirs();

    /// <summary>«بعدشم»، «آخرشم»، «خودشم» of speech: «بعدش هم».</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<w>بعد|آخر|اخر|اول|خود)شم(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Too();

    /// <summary>«سازوکار …»، «نحوهٔ …»: how it goes, no part of its name.</summary>
    [GeneratedRegex(@"^(?:سازوکار|ساز\s*و\s*کار|روند|نحوه[ٔ]?|نحوه[\u200c\s]?ی|شیوه[ٔ]?|روش|ترتیب|مراحل)\s+(?:انجام\s+|کار\s+)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfHow();

    [GeneratedRegex(@"^\s*(?:(?:برای|جهت|به[\s\u200c]منظور)\s+(?=\p{L}))?(?:(?:فرایند|فرآیند|پروسه|روال|گردش[\s\u200c]*کار)\s+(?!های))?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Flow();

    [GeneratedRegex(@"^\s*\n\s*(?:[-–—•▪●*]|[0-9۰-۹]{1,2}\s*[.)\-–])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Bullets();

    /// <summary>
    /// «درخواست دسترسی به سامانه: کارمند نام سامانه و دلیل را می‌نویسد. …»: what stands before the colon, on the line of what somebody does, is the
    /// process's name; null when the text does not begin so («کارمند: …»، «شرح کار: …» are other headings).
    /// </summary>
    public static string? Titled(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        if (SaidThus().Match(text) is { Success: true } thus && ComposerText.Words(thus.Groups["t"].Value).Select(Lexicon.Read).ToList() is { Count: >= 1 and <= 9 } what && !what.Any(w => Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "را" or "اگر"))
        {
            var called = Flow().Replace(OfHow().Replace(thus.Groups["t"].Value.Trim(), "", 1), "", 1).Trim();
            return $"نام فرایند: {(called.Length < 3 ? thus.Groups["t"].Value.Trim() : called)}\n{text[(thus.Index + thus.Length)..]}";
        }
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (colon is < 5 or > 90 || colon + 1 >= text.Length || text.AsSpan(0, colon).Trim().IndexOfAny("\n.؛;،,؟?!()«»") >= 0) return null;
        var line = text.IndexOf('\n', colon) is >= 0 and var ends ? ends : text.Length;
        // («انتخاب پیمانکار نظافت:» over the lines of a list, too)
        if (text[(colon + 1)..line].Trim() is { Length: < 10 } rest && !(rest.Length == 0 && Bullets().IsMatch(text[line..]))) return null;
        var title = text[..colon].Trim();
        var words = ComposerText.Words(title).Select(Lexicon.Read).ToList();
        if (words.Count is < 2 or > 9 || words.Any(w => Lexicon.Finite.Contains(w) && !Lexicon.NounVerbs.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "که" or "اگر" or "را" or "باید" or "مرحله" or "گام" or "مراحل")) return null;
        static bool Is(IReadOnlyList<string> w, string[][] phrases) => phrases.Any(p => p.SequenceEqual(w));
        if (Is(words, Lexicon.Heading) || Is(words, Lexicon.Aside) || ProcessName.Notice(words) || Lexicon.Keys.Any(k => Is(words, k.Words)) || words[0] is "نام" or "عنوان" or "موضوع") return null;
        var read = new ProcessText(text);
        // («HR» is written out in it: the mark stands elsewhere)
        (text, colon) = (read.Source, read.Source.IndexOf(':', StringComparison.Ordinal));
        var first = Enumerable.Range(0, read.Tokens.Count).FirstOrDefault(i => read.Tokens[i].Start > colon, -1);
        if (first <= 0) return null;
        var who = new ActorReader(read, names) { Opening = false };
        if (who.All(new Clause { At = [.. Enumerable.Range(0, first)] }, labelled: true).Any(a => a.From == 0)) return null;
        // (somebody begins: «کارمند …»، «مدیر مالی …»)
        var after = first;
        while (after < read.Tokens.Count && read.Starts(after, Lexicon.Leads) is > 0 and var lead) after += lead;
        // («هر روز تا ساعت ۹ کارمند …»)
        if (after + 2 < read.Tokens.Count && (read.Word(after) == "هر" && read.Word(after + 1) is "روز" or "هفته" or "ماه" or "شب" or "صبح" or "سال" || after > first && read.Word(after - 1) == "تا" && read.Word(after) is "ساعت" or "پایان" or "اخر" or "ظهر"))
            after = Enumerable.Range(after + 1, Math.Min(6, read.Tokens.Count - after - 1)).FirstOrDefault(i => read.Starts(i, Lexicon.Applicants) > 0 || Lexicon.TitleHeads.Contains(read.Word(i)) || Lexicon.Calling(read.Word(i)), after);
        // («در پایان هر قرارداد، واحد خرید …»)
        if (after > first && after < read.Tokens.Count && read.Word(after - 1) is "پایان" or "ابتدای" or "اخر" or "شروع" or "اغاز") after = Enumerable.Range(after, Math.Min(6, read.Tokens.Count - after)).FirstOrDefault(i => i > after && read.Tokens[i].Comma, after);
        // («هر کاربر …»)
        if (after + 1 < read.Tokens.Count && read.Word(after) is "هر" or "یک") after++;
        if (after >= read.Tokens.Count || read.Starts(after, Lexicon.Applicants) == 0 && !(read.Joined(after + 1) && Lexicon.Makes.Contains(read.Word(after + 1)))
            // («درخواست ضمانت‌نامه: شرکت نام ذی‌نفع، …»)
            && !(read.Word(after) == "شرکت" && Lexicon.Data.Contains(read.Word(after + 1)) && !read.Tokens[after + 1].Comma) && who.NameAt(new Clause { At = [.. Enumerable.Range(after, Math.Min(read.Tokens.Count, after + 12) - after)] }, 0) is null) return null;
        var name = Flow().Replace(title, "", 1).Trim();
        return $"نام فرایند: {(name.Length < 3 ? title : name)}\n{text[(colon + 1)..].TrimStart()}";
    }

    /// <summary>«تیک بزنه که انجام شد»، «تیک «انجام شد» را می‌زند»، «تیک انجام کار را می‌زند»: a yes or a no that is marked there.</summary>
    private static string Ticks(string text) => !text.Contains("تیک", StringComparison.Ordinal) ? text : Ticked().Replace(TickThat().Replace(text, m => $"مشخص می‌کند که {Marked(m.Groups["x"].Value)} یا نه"), m => $"مشخص می‌کند که {Marked(m.Groups["x"].Value)} یا نه");

    private static string Marked(string what)
    {
        var x = what.Trim(' ', '«', '»', '"', '،');
        if (x is "انجام" or "انجام شد" or "انجام کار" or "انجام شدن" or "انجام شده" or "انجام‌شده" or "انجام شده است") return "کار انجام شد";
        var words = ComposerText.Words(x);
        // («تیک موجودی کافی است»: said whole; «تیک تحویل کالا»: that it was done)
        return words.Length > 0 && Lexicon.Read(words[^1]) is var last && (Lexicon.Finite.Contains(last) || Lexicon.JoinedVerb(last)) ? x : x.StartsWith("انجام ", StringComparison.Ordinal) ? $"{x[6..]} انجام شد" : $"{x} انجام شد";
    }

    [GeneratedRegex(@"(?<![\p{L}\u200c])تیک\s+(?:را\s+|رو\s+)?(?:می[\s\u200c]?|ب)?(?:زند|زنند|زنه|زنن)\s+که\s+(?<x>[^\s.،؛\n][^.،؛\n]{2,60}?)(?=\s*(?:[.،؛\n]|$|\sو\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TickThat();
    [GeneratedRegex(@"(?<![\p{L}\u200c])تیک\s+(?<x>«[^«»\n]{2,60}»|(?!با\s|عنوان\s|«)[^\s.،؛:\n«»][^.،؛:\n«»]{1,50}?)\s+(?:را|رو)\s+(?:هم\s+)?(?:می[\s\u200c]?|ب)?(?:زند|زنند|زنه|زنن)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Ticked();

    [GeneratedRegex(@"(?<![\p{L}\u200c])اس[\s\u200c]?ام[\s\u200c]?اس(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sms();

    /// <summary>«(بله یا خیر)» and «تحویل به موقع» written the way the labels are read.</summary>
    /// <summary>«اگر تعداد چک برگشتی صفر بود»، «اگر بدهی ۰ نبود»: a number it is, or is not («رتبه ۱ بود» is a choice).</summary>
    [GeneratedRegex(@"(?<=(?<!\p{L})(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]*که|وقتی)\s(?:[^.،؛\n]{1,40}?\s)?(?:تعداد|مبلغ|امتیاز|مانده|جمع|مجموع|نمره|موجودی|میزان|درصد|مقدار|ظرفیت|کسری|مغایرت|هزینه|قیمت)(?:\s[^.،؛\n]{1,40}?)?(?<!\s(?:از|تا|بالای|زیر|حداقل|حداکثر|هر|شماره|سطح|گروه|نوع|رتبه|درجه|اولویت|طبقه|فاز|کد|مرحله|برابر|با|یا|و|به|بیش|کم|گرید|پایه|کلاس|شعبه|ساعت|سال))\s)(?<n>صفر|[0-9۰-۹]{1,12})(?=\s+(?:بود|باشد|باشه|شد|شود|بشه|نبود|نباشد|نباشه|نشد|نشود)(?!\p{L}))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsNumber();

    public static string YesNo(string said) => YesNo0(OutOf().Replace(Aside().Replace(Ticks(Sms().Replace(said, "پیامک")), "موازی است"), "${x} (۰ تا ${n})"));

    /// <summary>«این دو ارزیابی موازی‌اند».</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])موازی[\s\u200c]*(?:اند|هستند|هستن|ان|می[\s\u200c]?باشند|باشند|باشن)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Aside();
    /// <summary>«امتیاز فنی از ۱۰۰ و توضیحات»: a mark out of so many, as from where to where.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<x>(?:امتیاز|نمره|نمرهٔ)(?:\s(?!کمتر|بیشتر|بالاتر|پایین|بیش|کم\s|حداقل|حداکثر|را\s|رو\s|هر|و\s|که\s|به\s|از\s|یا\s)[\p{L}\u200c]+){0,3})\s+از\s+(?<n>۵|۱۰|۲۰|۵۰|۱۰۰|۱۰۰۰|5|10|20|50|100|1000|صد|ده|بیست|پنج)(?=\s*(?:[،,.)؛:\n]|$)|\s+(?:و|را|رو|می|بدهد|بده|ثبت|وارد)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OutOf();

    private static string YesNo0(string text) => IsNumber().Replace(CountedIn().Replace(OpinionOn().Replace(AskedIf().Replace(AskedAfter().Replace(OnTime().Replace(YesOrNo().Replace(text, "(بله/خیر)"), "به\u200c${w}"), " (بله/خیر) ${ra}"), "${c}"), m => $"نظر درباره {m.Groups["x"].Value.Trim()}{(m.Groups["o"].Success ? $" ({m.Groups["o"].Value})" : "")} را ثبت می‌کند"), " (به ${u}) ${ra} "), "برابر ${n}");

    /// <summary>«مبلغ حواله را به یورو ثبت می‌کند»: what it is counted in, as «مبلغ حواله (به یورو) را …».</summary>
    [GeneratedRegex(@"(?<!\))\s+(?<ra>را|رو)\s+به\s+(?<u>دلار|یورو|درهم|یوان|پوند|لیر|روبل|فرانک|ماه|روز|ساعت|دقیقه|درصد|متر|کیلومتر|کیلوگرم|تن|لیتر|نفر)\s+(?=(?:ثبت|وارد|اعلام|درج|مشخص|تعیین|یادداشت|می[\s\u200c]?نویسد|بنویسد)(?!\p{L}))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex CountedIn();

    /// <summary>«نظر خود را درباره تمدید می‌دهد (تمدید، عدم تمدید)»: what is written down, and from what.</summary>
    [GeneratedRegex(@"(?<!\p{L})نظر(?:\s+(?:خود|خودش|نهایی|خویش))?(?:\s+را)?\s+(?:درباره[ٔ]?|درباره[\s\u200c]?ی|در\s+مورد|راجع\s+به|در\s+خصوص|نسبت\s+به)\s+(?<x>[^.،,؛;:()\n]{2,40}?)\s+(?:را\s+)?(?:(?:اعلام|ثبت|ارائه|ارایه)\s+)?(?:می[\s\u200c]?(?:دهد|کند|نویسد)|بدهد|بنویسد|دهد|کند)(?:\s*\((?<o>[^()\n]{3,80})\))?(?!\p{L})", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OpinionOn();

    /// <summary>«اگر خسارت مالی داشت (بله/خیر) واحد بیمه …»: a condition is a yes or a no anyway.</summary>
    [GeneratedRegex(@"(?<c>(?<!\p{L})(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]*که)\s[^.،,؛;:\n()]{1,70}?(?<!\p{L})(?:داشت|دارد|داره|داشته\s+باش\p{L}+|بود|باشد|باشه|است|هست|شد|شود|بشود|شده\s+باشد|کرد|کند))\s*\(بله/خیر\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AskedIf();

    /// <summary>«رضایت مشتری را (بله/خیر) ثبت می‌کند»: the bracket is of what stands before «را».</summary>
    [GeneratedRegex(@"\s+(?<ra>را|رو)\s+\(بله/خیر\)(?=\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AskedAfter();

    private const string UnitWord = "(?:واحد|اداره|بخش|شعبه|دایره)";
    /// <summary>«واحد مسئول و اولویت را مشخص می‌کند»، «فرم را پر می‌کند: واحد متولی، اولویت»: a unit that is chosen in the case, and what it is called.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<n>" + UnitWord + @"\s(?:مسئول|مسوول|متولی|مربوطه|مقصد|پذیرنده|میزبان|نگهدارنده(?:\sحساب)?|صادرکننده|مبدا|مبدأ))(?=\s*(?:[،,]|\sو\s)[^.\n]{2,200}?\s(?:را|رو)\s[^.\n]{0,40}?(?:مشخص|تعیین|انتخاب|وارد|ثبت)|\s(?:را|رو)\s[^.\n]{0,60}?(?:مشخص|تعیین|انتخاب|وارد|ثبت))|(?<=(?:پر|تکمیل)\s+می[\s\u200c]?کن[^.\n:]{1,4}:[^.\n]{0,300}?[\s،,])(?<n>" + UnitWord + @"\s(?:مسئول|مسوول|متولی|مقصد|پذیرنده|میزبان))(?=\s*(?:[،,.(\n]|\sو\s|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ChosenUnit();
    /// <summary>«آن واحد»، «واحد مربوطه»، «- واحد پاسخ می‌دهد»: that one again.</summary>
    [GeneratedRegex(@"(?<![\p{L}\u200c])(?:(?:آن|همان|این|همین)\s(?<u>" + UnitWord + @")(?![\p{L}\u200c])|(?<u>" + UnitWord + @")\s(?:مربوطه|مربوط|مذکور|ذی[\s\u200c]?ربط)(?![\p{L}\u200c])(?!\sبه\s)|(?<=(?:^|\n|\.\s)\s*(?:[-–•]\s*|[0-9۰-۹]{1,2}\s*[-–.)]\s*)?)(?<u>واحد|بخش|اداره)(?=\s(?:پاسخ|نظر|نتیجه|گزارش|اقدام|رسیدگی|بررسی)\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex UnitAgain();

    [GeneratedRegex(@"(?<![\p{L}\u200c])(?<u>" + UnitWord + @")\sنگهدارنده\s(?:حساب|پرونده|سپرده)(?![\p{L}\u200c])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Keeps();

    /// <summary>The unit that is chosen in the case by one name, wherever it is spoken of («به واحد مربوطه ارجاع می‌دهد. آن واحد …»).</summary>
    public static string OneUnit(string text)
    {
        // («شعبه نگهدارنده حساب را مشخص می‌کند. … به شعبه نگهدارنده می‌رود»: one of them)
        text = Keeps().Replace(text, "${u} نگهدارنده");
        if (ChosenUnit().Match(text) is not { Success: true } chosen) return text;
        var name = chosen.Groups["n"].Value;
        return UnitAgain().Replace(text, m => m.Index != chosen.Index && name.StartsWith(m.Groups["u"].Value + " ", StringComparison.Ordinal) ? name : m.Value);
    }

    /// <summary>The plain text, and whether something was understood that is to be looked at; null when nothing was to be made plain.</summary>
    public static (string Text, bool Guessed)? Rewrite(string text)
    {
        var plain = FieldRule.Beside(Staged(Listed(TableText.Rewrite(OnlyRepeated().Replace(AllNeeded().Replace(text, ""), "${w}")))));
        var guessed = false;
        var back = Withdraw(Longer().Replace(plain, m => m.Groups["b"].Value + m.Groups["mid"].Value));
        if (back != plain) { plain = back; guessed = true; }
        if (Answered(plain) is { } told) { plain = told; guessed = true; }
        plain = ThatIs().Replace(plain, m =>
        {
            var again = m.Groups["z"].Value;
            var verb = Verb(m.Groups["w"].Value);
            // («اطلاعات حساب را ثبت می‌کند، یعنی شماره حساب، نام صاحب حساب، …»: what is entered)
            if (again.Contains(" را ", StringComparison.Ordinal) || again.Contains(" رو ", StringComparison.Ordinal) || Lexicon.IsData([.. ComposerText.Words(again).Select(Lexicon.Read)]) || verb && !again.Contains(" که ", StringComparison.Ordinal)) return m.Value;
            return m.Groups["w"].Value + (verb ? "، " : " ");
        });
        plain = OnlyThen().Replace(plain, "، فقط وقتی ${c}؛ ");
        // «چک‌لیست (نظافت، امنیت، نظم) را تکمیل می‌کند و به هر کدام از ۱ تا ۵ نمره می‌دهد»: a mark for each
        plain = EachMarked().Replace(plain, m =>
        {
            var each = m.Groups["o"].Value.Split(['،', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SelectMany(p => p.Split(" و ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            if (each.Count is < 2 or > 15 || each.Any(w => ComposerText.Words(w).Length is 0 or > 5)) return m.Value;
            var marks = each.Select(w => $"{m.Groups["what"].Value} {w} ({m.Groups["lo"].Value} تا {m.Groups["hi"].Value})").ToList();
            var before = m.Groups["and"].Value.Trim();
            return (before is "و" or "،" ? "، " : " ") + string.Join("، ", marks.SkipLast(1)) + " و " + marks[^1] + " را " + m.Groups["verb"].Value;
        });
        // «ارز گواهی که یکی از یورو، دلار یا پوند است»: its choices
        plain = OneOf().Replace(plain, m =>
        {
            var ways = m.Groups["o"].Value.Split(['،', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).SelectMany(p => p.Split(" یا ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).ToList();
            return ways.Count is < 2 or > 9 || ways.Any(w => ComposerText.Words(w) is not { Length: >= 1 and <= 4 } said || said.Any(x => Lexicon.Finite.Contains(x) || Lexicon.Continuous.Contains(x) || x is "را" or "که" or "به" or "از")) ? m.Value : $"{m.Groups["l"].Value} ({string.Join("، ", ways)})";
        });
        plain = Wanted().Replace(plain, "${h} موردنظر");
        plain = SaidNo().Replace(plain, "رد کرد");
        plain = AsTheyThink().Replace(plain, "");
        plain = Is().Replace(plain, "${u} باشد");
        plain = InHandsOf().Replace(plain, "${n} ");
        plain = IsInHandsOf().Replace(plain, "${n} ");
        return plain == text ? null : (plain, guessed);
    }

    /// <summary>«توجه: همه فیلدها اجباری است.»: as every piece of information is that is not said to be optional.</summary>
    [GeneratedRegex(@"(?<=^|[.؛!\n])(?>\s*)(?:(?:توجه|تذکر|نکته(?:\s{1,3}مهم)?)\s{0,3}:\s{0,3})?(?:(?:تکمیل|پر\s{1,3}کردن|وارد\s{1,3}کردن)\s{1,3})?(?:همه(?:ٔ|[\s\u200c]?ی)?|تمامی?|کلیه(?:ٔ|[\s\u200c]?ی)?)\s{1,3}(?:فیلد[\s\u200c]?ها(?:ی\s{1,3}فرم)?|اطلاعات(?:\s{1,3}فرم)?|موارد)\s{1,3}(?:اجباری|الزامی|ضروری)\s{0,3}\u200c?(?:است|هست|هستند|اند|می[\s\u200c]?باش(?:د|ند))\s{0,3}(?:[.؛!]|(?=\n)|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AllNeeded();

    private static bool Verb(string word) => ComposerText.Words(word) is { Length: > 0 } w && (Lexicon.Finite.Contains(w[^1]) || Lexicon.JoinedVerb(string.Concat(w)));

    /// <summary>Without what is said to have been a mistake: the words up to the comma (or the sentence) before.</summary>
    private static string Withdraw(string text)
    {
        for (var turn = 0; turn < 10 && TakenBack().Match(text) is { Success: true, Index: > 3 } m; turn++)
        {
            var before = text[..m.Index].TrimEnd(' ', '،', ',', '؛', ';', '.');
            var from = before.LastIndexOfAny(['،', ',', '؛', ';', '.', '\n', '!', '؟', '?', ':']) + 1;
            var after = text[(m.Index + m.Length)..];
            if (after.Trim().Length == 0 || before.Length - from < 2) return text;
            var lead = Lead().Match(before[from..]) is { Success: true } l ? l.Value.TrimEnd() : "";
            text = before[..from] + (from > 0 && !lead.StartsWith(' ') ? " " : "") + lead + (lead.Length > 0 ? " " : "") + (lead.Length > 0 ? First().Replace(after, "", 1) : after);
        }
        return text;
    }

    /// <summary>A description told in questions and their answers, as statements; null when it is not.</summary>
    private static string? Answered(string text)
    {
        if (text.Count(ch => ch is '؟' or '?') < 3) return null;
        var said = Said().Matches(text).Select(m => (Question: m.Groups["q"].Success, Text: m.Value.Trim(), Line: m.Value == "\n")).Where(x => x.Text.Length > 0 || x.Line).ToList();
        var made = new StringBuilder();
        string? starter = null;
        var answers = 0;
        for (var i = 0; i < said.Count; i++)
        {
            if (!said[i].Question) { made.Append(said[i].Line ? "\n" : said[i].Text + " "); continue; }
            // the first sentence after a question answers it; what is said after that stands by itself
            var next = i + 1;
            while (next < said.Count && said[next].Line) next++;
            if (next >= said.Count || said[next].Question) continue;
            answers++;
            if (Statement(said[i].Text, said[next].Text.TrimEnd('.', '!', ' '), ref starter) is { Length: > 0 } statement) made.Append(statement.TrimEnd(' ', '.', '،')).Append(". ");
            i = next;
        }
        return answers < 3 ? null : made.ToString().Trim();
    }

    /// <summary>A question and its answer as one statement; empty when they say nothing to do.</summary>
    private static string Statement(string question, string answer, ref string? starter)
    {
        var asks = question.TrimEnd('؟', '?', ' ');
        var words = ComposerText.Words(asks).Select(Lexicon.Read).ToList();
        if (words.Count == 0) return answer;
        if (No().Match(answer) is { Success: true } no) return NoMore().IsMatch(no.Groups["r"].Value) ? "" : no.Groups["r"].Value;
        if (Yes().Match(answer) is { Success: true } yes) return Patterns.Replace(asks, @"^آیا\s+", "") + (yes.Groups["r"].Value is { Length: > 0 } more ? ". " + more : "");
        var who = words.IndexOf("کسی") > 0 || words.Any(w => w is "کی" or "کیست" or "کیه" or "کسانی");
        var enters = words.Any(w => Lexicon.Enter.Contains(w) || w is "بپرسیم" or "میپرسیم" or "لازم");
        // «چه چیزهایی وارد می‌کند؟ شماره مشتری، …»
        if (words.Any(w => w is "چیزهایی" or "چیزی" or "چی" or "چیا" or "چیزها" or "اطلاعاتی" or "فیلدهایی" or "مواردی" or "فیلدها") && enters && !who) return $"{starter ?? "متقاضی"} {answer} را ثبت می‌کند";
        // «چه کسی شروع می‌کند؟ کارمند شعبه، همان که مشتری پیشش آمده»
        if (who && words.Any(w => w is "شروع" or "اغاز" or "درخواست") && !Named(answer).Contains(" را ", StringComparison.Ordinal)) { starter = Named(answer); return ""; }
        // «خود اصلاح با کیست؟ با کارشناس …»
        if (words[^1] is "کیست" or "کیه" && words.Count > 2 && words[^2] is "با" or "کار" or "عهده" or "دست")
        {
            var work = Patterns.Replace(asks, @"\s+(?:با|کار|بر?\s*عهد\p{L}*|دست)\s+\S+$", "");
            var (by, after) = answer.IndexOf('؛') is > 0 and var cut ? (answer[..cut], answer[cut..]) : (answer, "");
            return $"{work} {(Patterns.IsMatch(by, @"^با\s") ? by : "با " + by)} است{after}";
        }
        // «چه کسی اول می‌بیند؟ معاون شعبه، که باید تأیید کند»
        if (who)
        {
            var one = Named(answer);
            var does = Patterns.Replace(answer[one.Length..].TrimStart('،', ',', ' '), @"^که\s+", "");
            if (does.Length > 0) return $"{one} {does}";
            var verb = Patterns.Replace(asks, @"^.*?(?:چه\s+کسانی|چه\s+کسی|کی)\s+(?:(?:اول|بعد|سپس|آخر)\s+)?", "");
            return $"{one} {Patterns.Replace(verb, @"(?:آن\s+را\s+)?می[\s\u200c]?بین\p{L}+$", "بررسی می‌کند")}";
        }
        // «چقدر وقت دارد؟ یک روز کاری»
        if (words.Any(w => w is "چقدر" or "چند" or "کی") && words.Any(w => w is "وقت" or "مهلت" or "فرصت" or "زمان" or "طول")) return answer + (ComposerText.Words(answer) is { Length: > 0 } a && Lexicon.Finite.Contains(a[^1]) ? "" : " مهلت دارد");
        // «اگر تأیید نکرد چه؟ برمی‌گردد به …»
        if (words[0] is "اگر" or "وقتی" || words[0] == "در" && words.Count > 1 && words[1] == "صورت") return ThenWhat().Replace(question, "") + "، " + answer;
        // «این فرایند برای چیست؟»: why
        if (words[^1] is "چیست" or "چیه" or "چی" or "چرا" || words.Contains("چرا") || words.Contains("هدف")) return "";
        return answer;
    }

    /// <summary>Whom an answer names: up to its first comma.</summary>
    private static string Named(string answer) => answer.IndexOfAny(['،', ',', '؛']) is > 0 and var cut ? answer[..cut].Trim() : answer.Trim();
}
