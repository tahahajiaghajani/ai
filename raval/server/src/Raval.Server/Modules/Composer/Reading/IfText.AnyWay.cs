using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What is done whichever way it went, told as what looks like a condition (docs/spec/COMPOSER.md §2.1): «نتیجه هر چه بود به مشتری پیامک می‌شود»، «چه تأیید شود چه رد، نتیجه به او خبر داده می‌شود»،
/// «…، حتی اگر رئیس شعبه مخالفت کرده باشد». Each is «در هر صورت …», which the plan knows (<see cref="ProcessReading.EitherWay"/>).
/// </summary>
internal static partial class IfText
{
    private const string Did = @"(?:\s{1,3}(?:کرده?|شده?|شود|بشه|شه|کند|کنند|کنه|بود|بوده|باشد|باشه)(?:\s{1,3}(?:باشد|باشند|باشه|باشن|است|بودند))?)?";
    private const string Yes1 = @"(?:تأیید|تایید|قبول|موافقت|موافق|تصویب|پذیرفته)";
    private const string No1 = @"(?:مخالفت|مخالف|رد|نپذیر\p{L}*|" + Yes1 + @"\s{1,3}ن\p{L}{1,8})";

    [GeneratedRegex(Begin + @"(?<r>نتیجه|جواب|پاسخ|تصمیم)\s{1,3}هر[\s\u200c]?(?:چه|چی)(?:\s{1,3}که)?\s{1,3}(?:بود|باشد|باشه|شد|بشه|شود|هست)" + End + @"\s{0,3}[،,]?\s{0,3}", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Whatever();
    [GeneratedRegex(Begin + @"(?:(?<r>نتیجه|درخواست|پرونده)\s{1,3})?(?:خواه|چه)\s{1,3}" + Yes1 + Did + @"\s{0,3}(?:[،,]\s{0,3})?(?:و\s{1,3})?(?:خواه|چه)\s{1,3}(?:" + No1 + @"|نه|ن(?:شود|شد|شه|باشد|کند|کرد))" + End + Did + @"\s{0,3}[،,]?\s{0,3}", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OneOrOther();
    [GeneratedRegex(@"\s{0,3}[،,]?\s{0,3}(?:و\s{1,3})?(?<![\p{L}\u200c])حتی\s{1,3}(?:(?:اگر|اگه|وقتی|(?:زمانی|در\s{1,3}صورتی)[\s\u200c]{0,2}که)\s{1,3}[^.؛\n،,]{0,80}?(?<![\p{L}\u200c])" + No1 + @"|در\s{1,3}صورت\s{1,3}(?:رد|مخالفت|عدم\s{1,3}" + Yes1 + "))" + End + Did
        + @"(?:\s{0,3}[،,]?\s{0,3}که\s{1,3}در\s{1,3}(?:آن|ان|این)\s{1,3}(?:صورت|حالت)\s{1,3}(?<y>[^.؛\n]{3,90}))?(?=\s{0,3}(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Even();
    /// <summary>«نتیجه در هر صورت به متقاضی پیامک می‌شود»: said first, as it is read.</summary>
    [GeneratedRegex(Begin + @"(?<r>(?:نتیجه|جواب|پاسخ|تصمیم)(?:\s{1,3}(?:درخواست|نهایی|کار|بررسی))?)\s{1,3}(?<w>در\s{1,3}هر\s{1,3}(?:صورت|حال|دو\s{1,3}صورت|دو\s{1,3}حالت|سه\s{1,3}حالت))\s{1,3}", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex InTheMiddle();
    [GeneratedRegex(@"(?:علت|دلیل)(?:ش|\s|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex ItsReason();
    /// <summary>Where whatever is told of it begins: after what somebody else does before it in the same sentence.</summary>
    [GeneratedRegex(@"(?:می[\s\u200c]?(?:کند|کنند|کنه|دهد|دهند|ده|شود|شوند|شه|نویسد|زند)|کند|شود)\s{0,3}(?:[،,]\s{0,3}(?:و\s{1,3})?|\s{1,3}?و\s{1,3})(?:بعد\s{1,3}|سپس\s{1,3})?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AfterDeed();

    /// <summary>The text with «در هر صورت» for what only says that it is done either way.</summary>
    internal static string AnyWay(string text, List<string>? notes)
    {
        text = InTheMiddle().Replace(Whatever().Replace(text, "در هر صورت ${r} "), "${w} ${r} ");
        text = OneOrOther().Replace(text, m => $"در هر صورت {(m.Groups["r"].Success ? m.Groups["r"].Value + " " : "")}");
        for (var pass = 0; pass < 4 && Even().Match(text) is { Success: true } m; pass++)
        {
            var from = text.LastIndexOfAny(['.', '؛', '\n'], Math.Max(0, m.Index - 1)) + 1;
            if (AfterDeed().Matches(text[from..m.Index]).LastOrDefault() is { } deed) from += deed.Index + deed.Length;
            while (from < m.Index && char.IsWhiteSpace(text[from])) from++;
            if (m.Groups["y"] is { Success: true } more)
            {
                if (!ItsReason().IsMatch(more.Value)) notes?.Add($"شرح برای حالت رد می‌گوید «{more.Value.Trim()}»؛ این در فرایند نیامده است. اگر کاری لازم دارد، آن را به‌صورت یک مرحله بگویید.");
                else if (notes is not null && !notes.Contains(ProcessReading.ReasonAsked)) notes.Add(ProcessReading.ReasonAsked);
            }
            var said = text[from..m.Index];
            text = $"{text[..from]}{(said.Contains("در هر ", StringComparison.Ordinal) ? "" : "در هر صورت ")}{said}{text[(m.Index + m.Length)..]}";
        }
        return text;
    }

    private const string Someone = @"[\p{L}\u200c]+(?:\s[\p{L}\u200c]+){0,4}?";
    private const string Not = @"(?:اگ(?:ر|ه)\s{1,3})?(?:نداشت|نبود|نباشد|نباشه|نشد|نداره|ندارد|نداشته\s{1,3}باش(?:د|ه))\s{0,3}[،,]?";
    /// <summary>«مسئول رفاه اگر واحد خالی داشت، شماره‌اش را می‌زند، اگر نداشت، ردش می‌کند»; also with «اگر» before who it is.</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n،,])\s{0,3}(?:(?:و|بعد|سپس)\s{1,3})?)(?:(?<w>" + Someone + @")\s{1,3}(?:هم\s{1,3})?اگ(?:ر|ه)|اگ(?:ر|ه)\s{1,3}(?<w>" + Someone + @"))\s{1,3}(?<c>[^.؛\n،,]{2,60}?\s(?:داشت|داشته\s{1,3}باش(?:د|ه)|بود|باشد|باشه|شد))\s{0,3}[،,]?\s{1,3}(?<a>[^.؛\n]{3,120}?)\s{0,3}[،,]?\s{0,3}(?:و\s{1,3})?(?:" + Not + @"|وگرنه|والا|در\s{1,3}غیر\s{1,3}این[\s\u200c]?صورت)\s{0,3}[،,]?\s{0,3}(?:(?:درخواست|تقاضا|آن|اون)(?:ش)?\s{1,3}(?:را|رو)\s{1,3})?رد(?:ش)?\s{1,3}(?:می[\s\u200c]?(?:کند|کنه|شود|شه)|کند|شود)(?=\s{0,3}(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex HasOrRefuses();
    [GeneratedRegex(@"(?<h>شماره|نام|کد|آدرس|نشانی|مبلغ|تاریخ|محل)(?:\u200c?(?:ش|اش))(?=\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Its();

    /// <summary>Whoever goes on where something is so and refuses where it is not decides there: that is their approval, and what they write besides is entered in it.</summary>
    private static string Decides(string text, IReadOnlyList<(string Kind, string Name)> names, List<string>? notes)
    {
        // (one that is of somebody else may hold another: «اگر مدت حداکثر یک ماه باشد، مسئول رفاه اگر واحد خالی داشت …»)
        for (var from = 0; from < text.Length && HasOrRefuses().Match(text, from) is { Success: true } m;)
        {
            from = m.Index + 1;
            var (who, so, does) = (m.Groups["w"].Value.Trim(), m.Groups["c"].Value.Trim(), m.Groups["a"].Value.Trim(' ', '،', ','));
            // («اگر مسئول رفاه واحد خالی داشت»: the whole of their title)
            var all = $"{who} {so}".Split(' ');
            var title = Enumerable.Range(1, Math.Min(5, all.Length - 2)).LastOrDefault(n => StagesText.Whole(string.Join(' ', all.Take(n)), names));
            // (what is approved or refused in so many words is read as it stands)
            if (title == 0 || ComposerText.Words(does).Select(Lexicon.Read).Any(w => Lexicon.Approve.Contains(w) || w is "امضا" or "رد")) continue;
            (who, so) = (string.Join(' ', all.Take(title)), string.Join(' ', all.Skip(title)));
            // («واحد خالی داشت شماره‌اش را می‌زند»: the number of it)
            if (ComposerText.Words(so) is { Length: > 1 } words && !Lexicon.Finite.Contains(words[0]) && !Lexicon.Data.Contains(words[0])) does = Its().Replace(does, x => $"{x.Groups["h"].Value} {so.Split(' ')[0]}");
            notes?.Add($"شرح می‌گوید «{who}» اگر «{so}» ادامه می‌دهد و اگر نه رد می‌کند؛ این همان تأیید یا رد اوست و فیلد جدایی ندارد.");
            var told = $"{who} تأیید می‌کند و {does}";
            (text, from) = ($"{text[..m.Index]}{told}{text[(m.Index + m.Length)..]}", m.Index + told.Length);
        }
        return text;
    }
}
