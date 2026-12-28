using System.Text;
using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What is wrong, told case by case with who sees to each (docs/spec/COMPOSER.md §2.1): «اگر شبکه قطع باشد واحد ارتباطات رسیدگی می‌کند. اگر قطعه خراب شده باشد پیمانکار تعمیر می‌کند. اگر پول تمام شده باشد …». Alone each would
/// be a question of its own, answered with yes or no by whoever comes before; together they are one: «نوع خرابی (قطع بودن شبکه، خراب شدن قطعه، تمام شدن پول)», chosen by whoever looked at it before them, or
/// where the case begins. Only states nobody enters: amounts, approvals and choices the text lists are read as they stand; and only where they are told in one breath, of one thing
/// («اگر مشکل نرم‌افزاری بود …، اگر سخت‌افزاری بود …»), or of something that is wrong — «اگر سفر خارجی باشد …. اگر ویزا لازم باشد …» may both be so.
/// </summary>
internal static partial class CasesText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string If = @"(?:اگر|اگه|چنانچه|در\s+صورتی[\s\u200c]?که)";
    private const string Been = @"(?:بوده\s+باش(?:د|ه)|باشد|باشه|باشند|بود|است|هست)";

    [GeneratedRegex(@"[^.؟?!\n؛;]+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    [GeneratedRegex(@"(?:(?<=^\s{0,3}(?:(?:و|ولی|اما|حالا)\s{1,3})?)|[،,]\s{0,3}(?:و\s{1,3})?|\sو\s{1,3}|(?<=\s))(?=" + If + @"\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Before();
    /// <summary>One case: how it is, and what is done then.</summary>
    [GeneratedRegex(@"^" + If + @"\s+(?<c>[^،,:()]{2,60}?\s(?:(?:نمی|می)[\s\u200c]?(?:شد|شود|کرد|کند|آمد|آید|خورد)|" + Been + @"|نبود|نباشد|نباشه|شد|نشد|کرد|نکرد|داشت|نداشت|داشته\s+باش(?:د|ه)|نداشته\s+باش(?:د|ه)|افتاد|نیفتاد|خورد|شکست|سوخت|ماند|نماند|آمد|نیامد|ریخت))\s*[،,]?\s+(?<a>\S.{3,220}?)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Case();
    /// <summary>Said of an amount, of an approval, of a length of time or of something the text has a name for.</summary>
    [GeneratedRegex(@"[0-9۰-۹]|" + Begin + @"(?:بیشتر|کمتر|بالای|بالاتر|زیر|پایین|حداقل|حداکثر|بیش|از|تا|نوع|اولویت|وضعیت|سطح|درجه|مبلغ|نتیجه|نظر|رأی|رای|تأیید|تایید|تصویب|موافقت|موافق|مخالفت|مخالف|رد|قبول|کامل|ناقص|درست|صحیح|معتبر|موجود|آزاد|مثبت|منفی|سالم|معیوب|لازم|نیاز|متقاضی(?!\s+[\p{L}\u200c]+\s+(?:باش|بود))|مشتری(?!\s+[\p{L}\u200c]+\s+(?:باش|بود))(?!\s+(?:هم\s+)?(?:گیر|جا))|کارمند|مدیر|رئیس|کارشناس|مدارک|مهلت|موعد|پاسخ|جواب|کسی|یکی|هر|هیچ)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Other();
    /// <summary>Something is wrong.</summary>
    [GeneratedRegex(Begin + @"(?<w>خرابی|مشکل|ایراد|نقص|حادثه|شکایت|خطا|عیب|اختلال|اشکال|قطعی|آسیب)(?:ات|ها|\s?ی?)?" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Trouble();
    [GeneratedRegex(Begin + @"(?:خراب|قطع|گیر|تمام|تموم|کنده|شکسته|سوخته|نشتی|آسیب|روشن|باز|کار|وصل|هنگ|کند|قفل|گم|پاره)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Wrong();
    [GeneratedRegex(Begin + @"(?:تأیید|تایید|تصویب|موافقت|امضا|رد)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Decides();
    /// <summary>Whoever says it looked at it.</summary>
    [GeneratedRegex(Begin + @"(?:بررسی|کنترل|بازدید|عیب[\s\u200c]?یابی|ارزیابی|چک|نگاه|معاینه|تست|آزمایش|رسیدگی)\s+(?:می[\s\u200c]?|ب)?کن(?:د|ند|ه|ن)\s*$|" + Begin + @"(?:می[\s\u200c]?بین(?:د|ند|ه)|سر\s+می[\s\u200c]?زن(?:د|ه))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Looks();
    [GeneratedRegex(@"^(?:هم\s+)?(?:کار|مال|وظیفه(?:ٔ|ی|\u200cی)?|(?:به|بر)\s+عهده(?:ٔ|ی|\u200cی)?|با)\s+(?<w>[^،,]{3,50}?)(?:\s+(?:است|هست)|[\u200c]?ه)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Theirs();
    [GeneratedRegex(@"^(?<w>[^،,]{3,50}?)\s+(?:باید\s+)?(?:بیاید|بیاد|بیایند|بیان|می[\s\u200c]?آید|میاد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Comes();

    /// <summary>What is of one kind or another from the beginning.</summary>
    private static readonly HashSet<string> Kinds = Lexicon.Set("درخواست تقاضا سفر مأموریت مرخصی خرید سفارش قرارداد پروژه نامه پرونده کالا خدمت وام تسهیلات ضمانت‌نامه حساب مشتری متقاضی مراجع حواله انتقال پرداخت سند قطعه تجهیزات آموزش دوره بازدید جلسه رویداد گزارش");

    private sealed record One(string State, string Does, string Subject, string Quality);

    private const string Num = @"(?:[0-9۰-۹]+(?:[.,٫٬/][0-9۰-۹]+)*|(?:یک|یه|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|بیست|سی|چهل|پنجاه|شصت|هفتاد|هشتاد|نود|صد|دویست|سیصد|چهارصد|پانصد|ششصد|هفتصد|هشتصد|نهصد)(?:\s+و\s+(?:یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|نیم|ده|بیست|سی|چهل|پنجاه|شصت|هفتاد|هشتاد|نود))?)(?:\s+(?:هزار|میلیون|میلیارد))?(?:\s+(?:تومان|تومن|ریال))?(?![\p{L}\u200c])(?!\s+(?:و\s+\p{L}+\s+)?(?:روز|ساعت|هفته|ماه|سال|دقیقه|نفر|درصد|بار|قسط|برگ|عدد|مرحله)(?!\p{L}))";
    private const string Range = @"(?:(?:تا|زیر|کمتر\s+از|حداکثر)\s+(?:سقف\s+)?" + Num + @"|از\s+" + Num + @"\s+تا\s+" + Num + @"|بین\s+" + Num + @"\s+(?:و|تا)\s+" + Num + @"|(?:بیشتر|بالاتر|بیش)\s+از\s+(?:" + Num + @"|(?:آن|اون|این)(?!\p{L}))|بالای\s+" + Num + @"|(?:بیشتر|بالاتر)ش(?!\p{L}))";
    /// <summary>«اگر کم آمده باشد، تا دو میلیون تومان را تحویلدار واریز می‌کند»: an amount inside a case.</summary>
    [GeneratedRegex(@"^(?<n>\s*(?:[0-9۰-۹]{1,2}\s*[-–.)]\s*|[-–•*]\s*)?(?:و\s+|ولی\s+)?)(?<if>" + If + @"\s+(?<c>[^،,:()\n]{2,60}?\s" + Been + @"))\s*[،,]?\s+(?<rest>" + Range + @"\s.+)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Within();
    [GeneratedRegex(@"^\s*(?:[0-9۰-۹]{1,2}\s*[-–.)]\s*|[-–•*]\s*)?(?:(?:و|ولی|اما)\s+)?(?<r>" + Range + @")\s*(?:[،,]\s*)?(?:(?:را|رو)\s+)?(?<a>\S.+?)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Rung();
    [GeneratedRegex(@"(?<!\s)\s{0,3}[،,]\s{0,3}(?:و\s{1,3})?(?=" + Range + @"\s)|(?<!\s)\s{1,3}و\s{1,3}(?=" + Range + @"\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Rungs();
    [GeneratedRegex(Num, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Number();
    [GeneratedRegex(@"(?:تومان|تومن|ریال)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Money();

    /// <summary>
    /// «اگر کم آمده باشد تا دو میلیون تومان را تحویلدار واریز می‌کند. از دو میلیون تا بیست میلیون رئیس شعبه … . بیشتر از بیست میلیون …»: the amounts are of that case alone, and each is said with it.
    /// </summary>
    private static string Amounts(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        var sentences = Sentence().Matches(text).Where(m => m.Value.Trim().Length > 0).ToList();
        for (var k = 0; k < sentences.Count; k++)
        {
            if (Within().Match(sentences[k].Value) is not { Success: true } m) continue;
            var rungs = new List<(string Range, string Does)>();
            var last = k;
            bool Take(string said)
            {
                var parts = Rungs().Split(said);
                foreach (var part in parts)
                    if (Rung().Match(part) is { Success: true } r) rungs.Add((r.Groups["r"].Value, r.Groups["a"].Value));
                    else return false;
                return true;
            }
            if (!Take(m.Groups["rest"].Value)) continue;
            while (last + 1 < sentences.Count && Rung().IsMatch(sentences[last + 1].Value) && Take(sentences[last + 1].Value)) last++;
            if (rungs.Count < 2 || rungs.Select(r => Money().Match(r.Range).Value).FirstOrDefault(v => v.Length > 0) is not { } money) continue;
            var made = new StringBuilder();
            var top = "";
            // («کم آمده باشد» of «وضعیت (کم، زیاد)»: by the information it is of)
            var of = m.Groups["c"].Value;
            if (WaysText.ChoicesOf(text, names).FirstOrDefault(o => o.Option.Length > 1 && ComposerText.ContainsWords(of, o.Option)) is { Label: { Length: > 0 } label, Option: var option } && !ComposerText.ContainsWords(of, label)) of = $"{label} {option} باشد";
            foreach (var (range, does) in rungs)
            {
                var numbers = Number().Matches(range).Select(n => n.Value.Trim()).ToList();
                var said = numbers.Count == 0 ? $"بیشتر از {top}" : numbers.Count == 2 ? $"بین {numbers[0]} تا {numbers[1]}" : range;
                if (!Money().IsMatch(said)) said += " " + money;
                if (numbers.Count > 0) top = numbers[^1];
                made.Append(made.Length > 0 ? " " : "").Append($"اگر {of} و مبلغ {said} باشد، {does.TrimEnd('.', ' ', '،')}.");
            }
            var over = sentences[last].Index + sentences[last].Length;
            while (over < text.Length && text[over] is '.' or '؛' or ' ') over++;
            return $"{text[..sentences[k].Index]}{m.Groups["n"].Value}{made}{(over < text.Length && text[over] == '\n' ? "" : " ")}{text[over..]}".TrimEnd();
        }
        return text;
    }

    /// <summary>The text with such cases as one choice; the same text where it tells of none.</summary>
    public static string Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        text = Amounts(text, names);
        if (!text.Contains("اگ", StringComparison.Ordinal) && !text.Contains("چنانچه", StringComparison.Ordinal) && !text.Contains("صورتی", StringComparison.Ordinal)) return text;
        var sentences = Sentence().Matches(text).Where(m => m.Value.Trim().Length > 0).ToList();
        for (var k = 0; k < sentences.Count; k++)
        {
            var run = new List<One>();
            var last = k;
            var breath = false;
            for (var n = k; n < sentences.Count && Cases(sentences[n].Value) is { Count: > 0 } more; n++)
            {
                run.AddRange(more);
                last = n;
                breath |= more.Count > 2;
            }
            if (run.Count < 2) continue;
            var before = text[..sentences[k].Index];
            // «اگر مشکل نرم‌افزاری بود …، اگر سخت‌افزاری بود …»: kinds of one thing, by the words that tell them apart
            var of = run[0].Subject.Trim();
            var shared = of.Length > 0 && !of.Contains(' ') && (Trouble().IsMatch(of) || Kinds.Contains(Lexicon.Read(ComposerText.Norm(of)))) && run[0].Quality is { Length: > 0 } && !run[0].Quality.Contains(' ') && run.Skip(1).Any(x => x.Subject.Length == 0 && !x.Quality.Contains(' '));
            var wrong = Trouble().IsMatch(before) || run.Count(x => Wrong().IsMatch(x.State)) * 2 > run.Count;
            if (!shared && (!(run.Count > 2 && (breath || wrong)) || run.Any(x => Decides().IsMatch(x.Does)))) { k = last; continue; }
            // (a choice the text has already is read as it stands)
            var known = WaysText.ChoicesOf(text, names);
            if (run.Any(x => known.Any(o => ComposerText.ContainsWords(x.State, o.Option)))) { k = last; continue; }
            var label = shared ? $"نوع {of}" : Trouble().Match(before) is { Success: true } trouble ? $"نوع {(trouble.Groups["w"].Value is "قطعی" or "آسیب" ? "مشکل" : trouble.Groups["w"].Value)}" : "وضعیت";
            var options = run.Select(x => shared && (x.Subject.Length == 0 || x.Subject.Trim() == of) ? x.Quality : Noun(x)).ToList();
            if (options.Any(o => o.Length < 2) || options.Distinct().Count() < options.Count) { k = last; continue; }
            var list = $"{label} ({string.Join("، ", options)})";
            var made = new StringBuilder();
            // («میز خدمت نوع مشکل را مشخص می‌کند. اگر مشکل نرم‌افزاری بود …»: it is asked already, and these are its answers)
            var asked = Patterns.Matches(before, Begin + Regex.Escape(label) + @"(?=\s+(?!\()|\s*[،,])").LastOrDefault();
            // whoever looks at it right before says which it is; else it is said where the case begins
            // (what kind of request it is, is said by whoever makes it)
            var looked = !(shared && !Trouble().IsMatch(of)) && k > 0 && sentences.Take(k - 1).Any(s => Lexicon.Finite.Overlaps(ComposerText.Words(s.Value).Select(Lexicon.Read))) && Looks().IsMatch(sentences[k - 1].Value.TrimEnd());
            if (asked is not null) made.Append(before[..asked.Index]).Append(list).Append(before[(asked.Index + asked.Length)..]).Append(before.Length > 0 && char.IsWhiteSpace(before[^1]) ? "" : " ");
            else made.Append(looked ? $"{before.TrimEnd(' ', '.', '\n', '؛')} و {list} را مشخص می‌کند. " : $"{before}{(before.TrimEnd() is { Length: > 0 } b && b[^1] is not ('.' or '؛' or ':') ? ". " : before.Length > 0 && !char.IsWhiteSpace(before[^1]) ? " " : "")}فرم شروع این فیلد را هم داشته باشد: {list}. ");
            made.Append(string.Join(' ', run.Select((x, i) => $"اگر {label} {options[i]} باشد، {x.Does}.")));
            var over = sentences[last].Index + sentences[last].Length;
            while (over < text.Length && text[over] is '.' or '؛' or ' ') over++;
            return made.Append(over < text.Length && text[over] == '\n' ? "" : " ").Append(text.AsSpan(over)).ToString().TrimEnd();
        }
        return text;
    }

    /// <summary>The cases of a sentence that says nothing else.</summary>
    private static List<One>? Cases(string sentence)
    {
        var parts = Before().Split(sentence).Select(p => p.Trim(' ', '،', ',')).Where(p => p.Length > 0 && p is not ("و" or "ولی" or "اما" or "حالا")).ToList();
        if (parts.Count == 0) return null;
        var made = new List<One>();
        foreach (var part in parts)
        {
            if (Case().Match(part) is not { Success: true } m || Other().IsMatch(m.Groups["c"].Value)) return null;
            var does = m.Groups["a"].Value.TrimEnd(' ', '،', ',');
            if (does.EndsWith(" و", StringComparison.Ordinal)) does = does[..^2];
            // («مال واحد ارتباطات است»، «پیمانکار باید بیاید»: they see to it)
            if (Theirs().Match(does) is { Success: true } theirs) does = $"{theirs.Groups["w"].Value} رسیدگی می‌کند";
            else if (Comes().Match(does) is { Success: true } comes) does = $"{comes.Groups["w"].Value} رسیدگی می‌کند";
            var (subject, quality) = Parted(m.Groups["c"].Value);
            made.Add(new One(m.Groups["c"].Value, does, subject, quality));
        }
        return made;
    }

    private static readonly Dictionary<string, string> Deeds = new(StringComparer.Ordinal)
    {
        ["شده"] = "شدن", ["شد"] = "شدن", ["کرده"] = "کردن", ["کرد"] = "کردن", ["خورده"] = "خوردن", ["خورد"] = "خوردن", ["افتاده"] = "افتادن", ["افتاد"] = "افتادن", ["رفته"] = "رفتن", ["رفت"] = "رفتن", ["مانده"] = "ماندن", ["ماند"] = "ماندن",
        ["آمده"] = "آمدن", ["آمد"] = "آمدن", ["شکسته"] = "شکستن", ["شکست"] = "شکستن", ["سوخته"] = "سوختن", ["سوخت"] = "سوختن", ["ریخته"] = "ریختن", ["ریخت"] = "ریختن", ["داشت"] = "داشتن", ["داشته"] = "داشتن", ["گرفته"] = "گرفتن",
        ["زده"] = "زدن", ["داده"] = "دادن", ["نشده"] = "نشدن", ["نشد"] = "نشدن", ["نکرده"] = "نکردن", ["نکرد"] = "نکردن", ["نداشت"] = "نداشتن", ["نداشته"] = "نداشتن", ["نیامد"] = "نیامدن", ["نماند"] = "نماندن", ["نبود"] = "نبودن", ["نباشد"] = "نبودن", ["نباشه"] = "نبودن",
    };

    /// <summary>«قطعه خراب شده باشد»: what it is said of, and how that is («خراب شدن»).</summary>
    private static (string Subject, string Quality) Parted(string state)
    {
        var w = Patterns.Replace(state, @"\s+(?:هم|نیز|را|رو)(?=\s)", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        var not = false;
        // «روشن نمی‌شد»، «باز نمی شد»
        if (Patterns.Match(w[^1], @"^(?<n>ن)?می\u200c?(?<v>\p{L}+)$") is { Success: true } goes) { not = goes.Groups["n"].Success; w[^1] = goes.Groups["v"].Value; }
        else if (w.Count > 2 && w[^2] is "نمی" or "می") { not = w[^2] == "نمی"; w.RemoveAt(w.Count - 2); }
        var verb = w[^1] switch { "شود" => "شد", "کند" => "کرد", "آید" => "آمد", var v => v };
        w.RemoveAt(w.Count - 1);
        if (Patterns.IsMatch(verb, "^" + Been + "$"))
        {
            // («بد بوده باشد»)
            if (w.Count > 1 && w[^1] == "بوده") w.RemoveAt(w.Count - 1);
            if (w.Count > 0 && Deeds.TryGetValue(w[^1], out var done)) { verb = done; w.RemoveAt(w.Count - 1); }
            else verb = "";
        }
        else verb = Deeds.GetValueOrDefault(verb, verb);
        if (not && verb.Length > 0 && !verb.StartsWith('ن')) verb = verb.StartsWith('آ') ? "نیا" + verb[1..] : "ن" + verb;
        // («پول تمام شده»: «تمام شدن»; «دستگاه شکسته»: «شکستن»; «شبکه قطع»: «قطع»)
        var quality = w.Count > 0 && (verb.Length == 0 || w.Count > 1) ? w[^1] : "";
        if (quality.Length > 0) w.RemoveAt(w.Count - 1);
        return (string.Join(' ', w), $"{quality} {verb}".Trim());
    }

    /// <summary>A participle a state is told with («کلیدش را گم کرده»).</summary>
    internal static bool Deed(string word) => Deeds.ContainsKey(word);

    /// <summary>A state as the name of a kind: «گم کردن کلید» of «کلید را گم کرده»; null for what is none.</summary>
    internal static string? Kind(string state) => Parted(state.EndsWith("است", StringComparison.Ordinal) ? state : state + " است") is var (subject, quality) && quality.Length > 0 ? Noun(new One(state, "", subject, quality)) : null;

    /// <summary>«خراب شدن قطعه»، «قطع بودن شبکه»: the case as a choice.</summary>
    private static string Noun(One x) => x.Subject.Length == 0 ? x.Quality : x.Quality.Contains(' ') || x.Quality.EndsWith("ن", StringComparison.Ordinal) && Deeds.ContainsValue(x.Quality) ? $"{x.Quality} {x.Subject}" : $"{x.Quality} بودن {x.Subject}";
}
