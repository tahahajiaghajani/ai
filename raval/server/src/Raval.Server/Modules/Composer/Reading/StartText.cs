using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// The start told after what follows it (docs/spec/COMPOSER.md §2.1): «مدیر مستقیم درخواست را تأیید می‌کند. … درخواست را خود کارمند ثبت می‌کند»، «… ثبت درخواست با کارشناس هر واحد است»، «… شروع‌کننده کارمند است».
/// Read where it stands it would be the last step, and the first of the others would begin the case. It is put before the first sentence that says what is done, only where nothing before it says who
/// asks for it or registers it.
/// </summary>
internal static partial class StartText
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string Word = @"[\p{L}\u200c]+";
    // (the blanks after «ضمنا» are taken once, and who begins with what is not one: R7-COST-5)
    private const string Lead = @"^\s*(?:(?:البته|ضمنا|ضمناً|در\s+ضمن|راستی)(?>\s*(?:[،,]\s*)?)(?<=\s))?";
    /// <summary>What begins a case: the request, or the form of it.</summary>
    private const string Request = @"(?<o>(?:این\s+)?(?:فرم\s+درخواست|فرم\s+اولیه|درخواست|تقاضا)(?:\s+(?!(?:را|رو|توسط|با|از|هم|خود)" + End + ")" + Word + @"){0,2}?)";
    private const string Who = @"(?:خود\s+)?(?<w>[^.،,؛;:()\n\s][^.،,؛;:()\n]{1,44}?)";
    private const string Does = @"(?:می[\s\u200c]?(?:کند|کنند|کنه|کنن|دهد|دهند|ده|دن|نویسد)|کند|کنند|بکند|بدهد|دهد)";
    private const string Is = @"(?:\s+(?:است|هست|می[\s\u200c]?باشد)|[\u200c\s]?ه)";

    /// <summary>«درخواست را خود کارمند ثبت می‌کند»، «درخواست را کارمند می‌دهد و مبلغ را می‌نویسد».</summary>
    [GeneratedRegex(Lead + Request + @"\s+(?:را|رو)\s+(?:هم\s+)?" + Who + @"\s+(?<v>(?:(?:ثبت|وارد|پر|تکمیل|ارسال|ایجاد|شروع|آغاز)\s+)?" + Does + @")(?<r>\s+و\s+[^.\n]{3,160})?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Told();
    /// <summary>«درخواست توسط کارشناس هر واحد با ذکر مبلغ ثبت می‌شود».</summary>
    [GeneratedRegex(Lead + Request + @"\s+(?:هم\s+)?(?:توسط|از\s+(?:طرف|سوی))\s+" + Who + @"(?<r>\s+با\s+(?:ذکر|اعلام|ثبت|درج|وارد\s+کردن|مشخصات)\s+[^.\n]{3,160}?)?\s+(?:ثبت|وارد|ارسال|ایجاد|تکمیل|پر|داده|شروع|آغاز)\s+می[\s\u200c]?(?:شود|شه|گردد)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex By();
    /// <summary>«ثبت درخواست با کارشناس هر واحد است».</summary>
    [GeneratedRegex(Lead + @"ثبت\s+(?:اولیه\s+)?" + Request + @"\s+(?:هم\s+)?(?:با|(?:بر|به)\s+عهد(?:ه|ۀ)[\u200cٔ]?ی?|کار|وظیف(?:ه|ۀ)[\u200cٔ]?ی?)\s+" + Who + Is + @"\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex With();
    /// <summary>«شروع‌کننده کارمند است»، «فرایند را کارمند شروع می‌کند».</summary>
    [GeneratedRegex(Lead + @"(?:(?:شروع[\s\u200c]?کننده|آغاز[\s\u200c]?کننده|آغازگر|درخواست[\s\u200c]?کننده|درخواست[\s\u200c]?دهنده)[\u200cٔ]?ی?(?:\s+(?:این\s+)?(?:فرایند|فرآیند|کار|روال|درخواست))?\s+(?:هم\s+)?" + Who + Is + @"|(?:این\s+)?(?:فرایند|فرآیند|کار|روال|پرونده)\s+(?:را|رو)\s+(?:هم\s+)?" + Who + @"\s+(?:شروع|آغاز)\s+می[\s\u200c]?(?:کند|کنند|کنه|کنن))\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Starter();

    /// <summary>Somebody asks for it, or writes something down.</summary>
    [GeneratedRegex(Begin + @"(?:درخواست|تقاضا|شکایت|سفارش)(?:\s+(?!(?:را|رو|توسط)" + End + ")" + Word + @"){0,3}?\s+(?:می[\s\u200c]?|ب)?(?:دهد|دهند|ده|دن|کند|کنند|کنه|دارد|داره|زند)" + End + "|" + Begin + @"(?:ثبت|وارد|پر|تکمیل|اعلام|ارسال|تشکیل|ایجاد|گزارش|بارگذاری|پیوست|انتخاب|شروع|آغاز)\s+(?:می[\s\u200c]?)?(?:کند|کنند|کنه|کنن|نماید|نمایند|دهد|دهند|شود|شه|گردد)" + End + "|" + Begin + @"می[\s\u200c]?(?:نویسد|نویسند|نویسه|فرستد)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Began();
    /// <summary>All it says is that somebody looks at it, or approves it.</summary>
    [GeneratedRegex(Begin + @"(?:تأیید|تایید|تصویب|بررسی|کنترل|ارزیابی|بازبینی|رسیدگی)\s+می[\s\u200c]?(?:کند|کنند|کنه|کنن)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Looks();
    /// <summary>What is said here comes after something: it begins nothing.</summary>
    [GeneratedRegex(@"^\s*(?:و\s+)?(?:اگر|اگه|چنانچه|در\s+صورت|بعد|سپس|پس\s+از|قبل|در\s+نهایت|در\s+پایان|آخر|نهایتا)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex After();
    [GeneratedRegex(@"[^.؟!\n؛;]+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    [GeneratedRegex(@"^\s*(?:[-–•*●▪]|[0-9۰-۹]{1,2}\s*[-–.)]|مرحله|گام|قدم)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Listed();

    /// <summary>«نامه دادگاه در دبیرخانه ثبت می‌شود با شماره و تاریخ نامه و تصویر آن»: where the case is registered, is who begins it.</summary>
    // (what comes with it begins with one blank at most: a run of blanks after «با» is not cut every way, R7-COST-5)
    [GeneratedRegex(Lead + @"(?:(?:ابتدا|اول|نخست)\s+)?(?<o>" + Word + @"(?:\s+(?!(?:را|رو|توسط|با|از|هم|خود|در|به|که|تا|شامل|همراه)" + End + ")" + Word + @"){0,3}?)(?<a>\s+(?:با|شامل|به\s+همراه|همراه\s+با)\s+(?!\s\s)[^.\n]{3,200}?)?\s+در\s+(?<w>(?:دبیرخانه|حسابداری|خزانه|خزانه[\s\u200c]?داری|انبار|باجه|شعبه|حراست|نگهبانی|بایگانی|کارگزینی|تدارکات|روابط\s+عمومی|مرکز\s+تماس)(?:\s+(?:مرکزی|بانک|شعبه|اداره|ستاد|منطقه|سرپرستی|استان|مرکز))?|(?:اداره|واحد|بخش|دایره|معاونت|مدیریت)\s+(?!(?:ثبت|وارد)" + End + ")" + Word + @"(?:\s+(?!(?:ثبت|وارد|دریافت)" + End + ")" + Word + @"){0,2}?)\s+(?:دریافت\s+و\s+)?(?:ثبت|وارد)\s+(?:می[\s\u200c]?)?(?:شود|شه|گردد)(?:(?<r>\s+(?:با|شامل|به\s+همراه|همراه\s+با)\s+[^.\n]{3,300})|(?<x>\s+و\s+[^.\n]{3,300}))?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Registered();

    /// <summary>«سرایدار خرابی ساختمان را گزارش می‌دهد»، «کارمند مشکل را اطلاع می‌دهد»: that is how the case begins.</summary>
    [GeneratedRegex(Lead + @"(?:(?:ابتدا|اول|نخست)\s+)?(?<w>\p{L}(?:[^\s.،,؛;:()]|\s(?![\s])){1,39}?)\s+(?<o>(?:خرابی|مشکل|ایراد|نقص|حادثه|شکایت|درخواست|نیاز|کمبود|تخلف|پیشنهاد|اعتراض|مغایرت|اختلال|قطعی|مفقودی|سرقت|موضوع)(?:\s+(?!(?:را|رو|به|از|در|با|که)" + End + ")" + Word + @"){0,3}?)\s+(?:را|رو)\s+(?:(?:در\s+(?:سامانه|سیستم)|سریع|فوری)\s+)?(?:گزارش|اعلام|اطلاع|خبر)\s+(?:می[\s\u200c]?)?(?:ده(?:د|ند)?|کن(?:د|ند|ه))(?<x>\s+و\s+[^.\n]{3,300})?\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Reports();

    /// <summary>The first thing that is done, told as registered in some office, as what that office does.</summary>
    private static string AtOffice(string text)
    {
        if (Sentence().Matches(text).FirstOrDefault(x => ComposerText.Words(x.Value).Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w))) is not { } first) return text;
        if (Reports().Match(first.Value) is { Success: true } r && Somebody(r.Groups["w"].Value, out _)) return $"{text[..(first.Index + first.Value.Length - first.Value.TrimStart().Length)]}{r.Groups["w"].Value.Trim()} {r.Groups["o"].Value.Trim()} را ثبت می‌کند{r.Groups["x"].Value}{text[(first.Index + first.Length)..]}";
        if (Registered().Match(first.Value) is not { Success: true } m) return text;
        // («درخواست مرخصی در سامانه ثبت می‌شود»: that says nobody)
        var with0 = (m.Groups["a"].Success ? m.Groups["a"] : m.Groups["r"]).Value.Trim();
        var begins = first.Index + first.Value.Length - first.Value.TrimStart().Length;
        return $"{text[..begins]}{m.Groups["w"].Value.Trim()} {m.Groups["o"].Value.Trim()} را {(with0.Length > 0 ? with0 + " " : "")}ثبت می‌کند{m.Groups["x"].Value}{text[(first.Index + first.Length)..]}";
    }

    /// <summary>The text with its start first; the same text where it stands there already or is told nowhere.</summary>
    public static string Rewrite(string text) => AtRequest(First(AtOffice(text)));

    /// <summary>«واحد متقاضی نوع اقلام را هنگام درخواست مشخص می‌کند», told at the end: it is entered where the request is.</summary>
    private static string AtRequest(string text)
    {
        foreach (Match s in Sentence().Matches(text))
        {
            if (With0().Match(s.Value) is not { Success: true } m || m.Groups["w"].Success && !(Somebody(m.Groups["w"].Value, out var own) && (own || m.Groups["w"].Value.Contains("متقاضی", StringComparison.Ordinal)))) continue;
            var before = text[..s.Index];
            if (Sentence().Matches(before).FirstOrDefault(x => Asks(x.Value) && ComposerText.Words(x.Value).Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w))) is not { } starts) return text;
            var end = starts.Index + starts.Length;
            var rest = text[(s.Index + s.Length)..].TrimStart('.', '؛', ' ');
            return $"{text[..end].TrimEnd()}. فرم شروع این فیلد را هم داشته باشد: {m.Groups["x"].Value.Trim()}. {text[end..s.Index].TrimStart('.', '؛', ' ').TrimEnd()} {rest}".TrimEnd();
        }
        return text;
    }

    [GeneratedRegex(@"^\s*(?:(?<w>(?:واحد\s+)?(?:متقاضی|کارمند|مشتری|درخواست[\s\u200c]?کننده|همکار|کاربر)|(?:کارشناس|رئیس|مدیر)\s+واحد\s+متقاضی)\s+)?(?<x>[^\s.،:\n](?:[^\s.،:\n]|\s(?!\s)){1,59}?)\s+(?:(?:را|رو)\s+)?(?:هم\s+)?(?:در\s+)?(?:هنگام|موقع|زمان|وقت|حین)\s+(?:ثبت\s+|ارائه[ٔ\u200c]?ی?\s+)?(?:درخواست|تقاضا)\s+(?:را\s+)?(?:مشخص|وارد|ثبت|تعیین|انتخاب|اعلام|ذکر)\s+(?:می[\s\u200c]?(?:کند|کنند|کنه|شود|شه)|کند|شود)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex With0();

    private static string First(string text)
    {
        var all = Sentence().Matches(text).ToList();
        // «واحد حقوقی قراردادها را بررسی می‌کند. … کارشناس واحد متقاضی پیش‌نویس را بارگذاری می‌کند»: whoever asks begins it, whatever is told before of who looks at it
        for (var n = 1; n < Math.Min(all.Count, 4); n++)
        {
            var s = all[n];
            var line = text.LastIndexOf('\n', s.Index) + 1;
            if (After().IsMatch(s.Value) || !Began().IsMatch(s.Value) || Listed().IsMatch(text.AsSpan(line, Math.Min(12, text.Length - line)))) continue;
            var words = ComposerText.Words(s.Value).Select(Lexicon.Read).Take(5).ToList();
            if (!Lexicon.Applicants.Any(a => a.SequenceEqual(words.Take(a.Length))) && !(words.Count > 1 && (Lexicon.TitleHeads.Contains(words[0]) || words[0] == "واحد") && words.Take(4).Contains("متقاضی"))) continue;
            if (all.Take(n).Any(x => Began().IsMatch(x.Value)) || all.Take(n).FirstOrDefault(x => ComposerText.Words(x.Value).Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w))) is not { } looks
                || !Looks().IsMatch(looks.Value) || After().IsMatch(looks.Value)) break;
            var over = s.Index + s.Length;
            while (over < text.Length && text[over] is '.' or '؛' or ';' or ' ') over++;
            var begins = looks.Index + looks.Value.Length - looks.Value.TrimStart().Length;
            return (text[..begins] + s.Value.Trim() + ". " + text[begins..s.Index].TrimEnd() + " " + text[over..]).TrimEnd();
        }
        for (var n = 1; n < all.Count; n++)
        {
            var s = all[n];
            var line = text.LastIndexOf('\n', s.Index) + 1;
            if (Listed().IsMatch(text.AsSpan(line, Math.Min(12, text.Length - line)))) continue;
            var (plain, m) = With().Match(s.Value) is { Success: true } with ? (true, with) : Starter().Match(s.Value) is { Success: true } starter ? (true, starter) : Told().Match(s.Value) is { Success: true } told ? (false, told) : (false, By().Match(s.Value));
            if (!m.Success || !Somebody(m.Groups["w"].Value, out var own)) continue;
            // (it was begun already; «ارزیاب ملک را بازدید می‌کند و کاربری را می‌نویسد. … درخواست ارزیابی را متصدی ثبت می‌کند»: that is no request)
            var called = ComposerText.Words(m.Groups["o"].Value).Length > 1;
            if (all.Take(n).Any(x => Began().IsMatch(x.Value) && !After().IsMatch(x.Value) && (!called || Asks(x.Value)))) return text;
            var first = all.Take(n).FirstOrDefault(x => ComposerText.Words(x.Value).Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)));
            if (first is null) return text;
            // («… مدیر مستقیم تأیید می‌کند. درخواست را حسابدار ثبت می‌کند»: the last of them may do that too, unless what is told first can begin nothing)
            if (!plain && !own && !called && !After().IsMatch(first.Value) && !ComposerText.Words(first.Value).Select(Lexicon.Read).Any(w => Lexicon.Approve.Contains(w) || Lexicon.Review.Contains(w)) && !Patterns.IsMatch(first.Value, @"(?:داریم|دارد|دارند|هستند|است)\s*[:،]?\s*$")) return text;
            var what = m.Groups["o"].Success ? Patterns.Replace(m.Groups["o"].Value.Trim(), @"^این\s+", "") : "درخواست";
            var verb = m.Groups["v"].Success && !Patterns.IsMatch(m.Groups["v"].Value, "شروع|آغاز") ? m.Groups["v"].Value : "ثبت می‌کند";
            var with0 = m.Groups["r"].Success && m.Groups["r"].Value.TrimStart().StartsWith("با", StringComparison.Ordinal);
            var said = $"{m.Groups["w"].Value.Trim()} {what} را {(with0 ? m.Groups["r"].Value.Trim() + " " : "")}{verb}{(with0 ? "" : m.Groups["r"].Value)}. ";
            var end = s.Index + s.Length;
            while (end < text.Length && text[end] is '.' or '؛' or ';' or ' ') end++;
            var at = first.Index + first.Value.Length - first.Value.TrimStart().Length;
            return (text[..at] + said + text[at..s.Index].TrimEnd() + " " + text[end..]).TrimEnd();
        }
        return text;
    }

    /// <summary>Somebody who asks for something, or a request: «کارمند شرح مشکل را ثبت می‌کند»، «دبیرخانه درخواست را ثبت می‌کند».</summary>
    private static bool Asks(string said)
    {
        var w = ComposerText.Words(said).Select(Lexicon.Read).ToList();
        return w.Any(x => x is "درخواست" or "تقاضا" or "فرم" or "شکایت") || Lexicon.Applicants.Concat(Lexicon.Anyone).Any(a => Enumerable.Range(0, Math.Min(3, Math.Max(0, w.Count - a.Length + 1))).Any(k => a.SequenceEqual(w.Skip(k).Take(a.Length))));
    }

    /// <summary>These words name who does something; <paramref name="own"/>: whoever asks for it («خود متقاضی»، «هر کارمند»).</summary>
    internal static bool Somebody(string words, out bool own)
    {
        var w = ComposerText.Words(words).Select(Lexicon.Read).ToList();
        own = w.Count > 0 && (Lexicon.Applicants.Concat(Lexicon.Anyone).Any(a => w.Count >= a.Length && a.SequenceEqual(w.Take(a.Length))) || w[0] == "هر");
        return w.Count is > 0 and <= 6 && (own || Lexicon.TitleHeads.Contains(w[0]) || Lexicon.Jobs.Contains(w[0]) || Lexicon.Calling(w[0]) || Lexicon.Doer(w[0]) || w[0] is "واحد" or "شعبه" or "اداره" or "بخش" or "دبیرخانه") && !w.Any(x => Lexicon.Finite.Contains(x) || x is "را" or "اول" or "ابتدا" or "بعد" or "سپس");
    }
}
