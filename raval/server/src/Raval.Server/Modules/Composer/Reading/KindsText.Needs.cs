using System.Text;
using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Kinds told one by one, spoken of by their number, and what each of them must bring (docs/spec/COMPOSER.md §2.1): «سه جور مشتری داریم: یکی تازه می‌خواهد اجاره کند، یکی کلیدش را گم کرده، یکی هم وارث صاحب صندوق است.
/// اولی باید اندازه صندوق را بگوید و معاون شعبه …. از دومی تعهدنامه می‌گیریم، رئیس شعبه …».
/// </summary>
internal static partial class KindsText
{
    /// <summary>«… سه جور مشتری دارد: یکی …، یکی …، یکی هم …».</summary>
    [GeneratedRegex(@"(?<=(?:^|[.؛\n])\s{0,3})(?<h>\p{L}[^.؛:\n]{2,80}?)\s*[:،]\s*(?<l>یکی(?:شان|شون)?\s[^.؛\n]{3,300})(?=\s*(?:[.؛\n]|$))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Singly();
    [GeneratedRegex(@"(?:\s*[،,]\s*(?:و\s+)?|\s+و\s+)(?=یکی(?:شان|شون)?\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Ones();
    [GeneratedRegex(@"^یکی(?:شان|شون)?\s+(?:هم\s+|دیگر\s+|دیگه\s+)*(?:(?:آن|اون|کسی|کسانی|اونایی|آنهایی|آن\u200cهایی)(?:ی)?\s+)?(?:که\s+)?", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Lead();
    [GeneratedRegex(@"^(?<o>.{2,40}?)\s+(?<c>" + Count + @"\s+" + Kind + @"\s+" + Word + @"(?:\s" + Word + @")?)\s+دار(?:د|ند|ه)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Has();
    /// <summary>«تازه می‌خواهد اجاره کند».</summary>
    [GeneratedRegex(@"^(?:تازه\s+|جدید(?:ا|اً)?\s+)?می[\s\u200c]?خوا(?:هد|هند|د|ن)\s+(?<w>[^،]{2,40}?)\s+(?:کند|کنند|کنه|بگیرد|بگیره|بدهد|بده|داشته\s+باشد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex WantsTo();

    private static string OneByOne(string text) => Singly().Replace(text, m =>
    {
        var ones = Ones().Split(m.Groups["l"].Value).Select(x => AsKind(Lead().Replace(x.Trim(), ""))).ToList();
        if (ones.Count < 2 || !Patterns.IsMatch(m.Groups["h"].Value, Begin + Count + @"\s+" + Kind + End) && !Patterns.IsMatch(m.Groups["h"].Value, Begin + Count + @"\s+" + Kind) || ones.Any(x => x is null)) return m.Value;
        var head = m.Groups["h"].Value.Trim();
        if (Has().Match(head) is { Success: true } has) head = has.Groups["c"].Value + " داریم";
        return $"{head}: {string.Join("، ", ones.Take(ones.Count - 1))} و {ones[^1]}";
    });

    /// <summary>A kind told as a clause, as a name: «اجاره»، «گم کردن کلید»، «وارث صاحب صندوق»; null for what is none.</summary>
    private static string? AsKind(string said)
    {
        said = said.Trim(' ', '،', '.');
        // («وارث صاحب صندوقی است که فوت شده»: «وارث صاحب صندوق»)
        if (Told1().Match(said) is { Success: true } told)
        {
            said = said[..told.Index];
            if (Patterns.Match(said, @"\p{L}{3,}ی$") is { Success: true } one && !OfKind.Contains(ComposerText.Norm(one.Value))) said = said[..^1].TrimEnd('\u200c');
        }
        said = Patterns.Replace(said, @"\s+(?:است|هست|هستند)$", "");
        if (WantsTo().Match(said) is { Success: true } wants) return Patterns.Replace(wants.Groups["w"].Value, @"\s+(?:را|رو)(?=\s|$)", "");
        var words = ComposerText.Words(said);
        if (words.Length is 0 or > 7) return null;
        // («کلیدش را گم کرده»)
        if (Lexicon.Finite.Contains(Lexicon.Read(words[^1])) || words[^1].Length > 3 && words[^1].EndsWith('ه') && words.Length > 1 && CasesText.Deed(words[^1])) return CasesText.Kind(Patterns.Replace(said, @"(?<=\p{L}{2})(?:\u200c?(?:اش|ش|شان|شون))(?=\s+(?:را|رو)\s)", ""));
        return said;
    }

    [GeneratedRegex(@"\s+(?:(?:است|هست|بوده?)\s+)?که\s", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Told1();
    private static readonly HashSet<string> OfKind = Lexicon.Set("مشتری متقاضی حقوقی حقیقی دولتی خصوصی اداری مالی فنی شخصی خارجی داخلی رسمی قراردادی پیمانی بازرگانی تجاری صنعتی مسکونی عادی فوری عمومی اصلی فرعی اینترنتی حضوری غیرحضوری شهری روستایی استانی کشوری ایرانی نقدی اعتباری ریالی ارزی");

    [GeneratedRegex(Begin + @"(?:(?:نوع|دسته|گروه|حالت|مورد|جور)\s+(?<n>اول|دوم|سوم|چهارم|پنجم)|(?<n>اولی|دومی|سومی|چهارمی|پنجمی|آخری)(?:[\s\u200c]?(?:ها|هاش|هاشون|هایشان|یش|شان|شون))?)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Nth();

    /// <summary>«اولی را رئیس شعبه تأیید می‌کند و دومی را اداره حقوقی»: by their names, where one list of kinds stands before them.</summary>
    private static string Ordinals(string text)
    {
        var lists = Choice().Matches(text).Select(m => (At: m.Index + m.Length, Kinds: Items(m.Groups["l"].Value))).Where(x => x.Kinds.Count >= 2).ToList();
        if (lists is not [var (at, kinds)]) return text;
        var tail = text[at..];
        static int Of(string n) => n switch { "اول" or "اولی" => 0, "دوم" or "دومی" => 1, "سوم" or "سومی" => 2, "چهارم" or "چهارمی" => 3, "پنجم" or "پنجمی" => 4, _ => -1 };
        var said = Nth().Matches(tail).Select(m => Of(m.Groups["n"].Value)).ToHashSet();
        if (!said.Contains(0) || !said.Contains(1) || said.Max() >= kinds.Count) return text;
        return text[..at] + Nth().Replace(tail, m => kinds[Of(m.Groups["n"].Value) is >= 0 and var i ? i : kinds.Count - 1]);
    }

    private const string Brings = @"(?:بیاور(?:د|ند)|بیار(?:ه|ن)|بده(?:د|ند)?|بدن|ارائه\s+(?:(?:می[\s\u200c]?|ب)?(?:کن(?:د|ند|ه)|ده(?:د|ند)?))|همراه\s+(?:داشته\s+)?باش(?:د|ه|ند)|داشته\s+باش(?:د|ه|ند)|(?:پیوست|ضمیمه|وارد|بارگذاری)\s+(?:می[\s\u200c]?|ب)?کن(?:د|ه|ند)|تحویل\s+(?:می[\s\u200c]?|ب)?ده(?:د|ند)?|(?:می[\s\u200c]?|ب)نویس(?:د|ه|ند)|(?:می[\s\u200c]?|ب)گو(?:ید|یند)|(?:می[\s\u200c]?|ب)گ(?:ه|ن)|(?:اعلام|مشخص|معلوم|تعیین|ثبت|انتخاب)\s+(?:می[\s\u200c]?|ب)?کن(?:د|ه|ند)|می[\s\u200c]?گیر(?:یم|ند|د|ن)|گرفته\s+(?:می[\s\u200c]?)?شود|می[\s\u200c]?خوا(?:هیم|یم|هد|هند|د|ن)|(?:لازم|نیاز)\s+(?:دار(?:د|ند|ه|ن)|است|داریم))";

    /// <summary>«از گم شدن کلید شماره صندوق و تعهدنامه می‌گیریم، رئیس شعبه …»، «استعلاجی گواهی پزشک می‌خواهد، زایمان گواهی بیمارستان»: what is asked of one kind only, then what is done for it.</summary>
    private static string Needs(string text)
    {
        foreach (var (label, kinds) in Choice().Matches(text).Select(m => (Label: m.Value[..m.Value.IndexOf(" (", StringComparison.Ordinal)], Kinds: Items(m.Groups["l"].Value))).Where(x => x.Kinds.Count >= 2).ToList())
        {
            var any = "(?:" + string.Join("|", kinds.OrderByDescending(k => k.Length).Select(Regex.Escape)) + ")";
            text = Patterns.Replace(text, @"(?<=(?:^|[.؛\n])\s{0,3}(?:و\s|اما\s|ولی\s)?)(?:از\s+|برای\s+)?(?<k>" + any + @")\s+(?:هم\s+)?(?:(?:باید|بایستی)\s+)?(?<f>[^.؛\n]{3,180}?)\s+(?:(?:را|رو)\s+)?(?:(?:هم|باید|بایستی)\s+){0,2}(?<v>" + Brings + @")(?:\s*[،,]\s*(?:و\s+)?(?<r>[^.؛\n]{3,400})|\s+و\s+(?<r>[^.؛\n]{3,400}))?(?=\s*(?:[.؛\n]|$))", m =>
            {
                var made = new StringBuilder();
                var (kind, last) = (m.Groups["k"].Value, m.Groups["k"].Value);
                if (!Papers(m.Groups["f"].Value)) return m.Value;
                made.Append($"اگر {label} {kind} باشد، {m.Groups["f"].Value.Trim()} لازم است.");
                var rest = m.Groups["r"].Value.Trim(' ', '،', ',');
                // («بستری خلاصه پرونده می‌خواهد، عینک نسخه چشم‌پزشک»: the verb is said once)
                while (rest.Length > 0 && Patterns.Match(rest, @"^(?:و\s+)?(?:از\s+|برای\s+)?(?<k>" + any + @")\s+(?:هم\s+)?(?<f>[^.؛\n،,]{3,120}?)(?:\s+(?:(?:را|رو)\s+)?" + Brings + @")?\s*(?:[،,]\s*(?:و\s+)?|\s+و\s+(?=" + any + @"\s)|$)") is { Success: true } next && Papers(next.Groups["f"].Value))
                {
                    last = next.Groups["k"].Value;
                    made.Append($" اگر {label} {last} باشد، {next.Groups["f"].Value.Trim()} لازم است.");
                    rest = rest[next.Length..].Trim(' ', '،', ',');
                }
                if (rest.Length > 0) made.Append(Patterns.IsMatch(rest, "^" + any + @"\s") ? $" {rest}." : $" اگر {label} {last} باشد، {rest}.");
                return made.ToString().TrimEnd('.');
            });
        }
        return text;
    }

    /// <summary>«…، تعداد برگ، و برای شرکت‌ها تصویر آگهی آخرین تغییرات و کارت ملی صاحبان امضا»: what a list asks of some alone, to its end.</summary>
    [GeneratedRegex(@"(?<=[،,]\s{0,3}(?:و\s{1,3})?|\sو\s{1,3})(?:فقط\s{1,3})?(?:برای|ویژه|مخصوص)\s{1,3}(?<k>\p{L}{3,}[\s\u200c]{0,2}ها)\s{1,3}(?:هم\s{1,3})?(?<l>[^.؛\n،,()]{3,120}?)(?=\s{0,3}(?:[.؛\n]|$)|\s{1,3}(?:را|رو)\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfSome();

    private static string AskedOfSome(string text) => OfSome().Replace(text, m => ComposerText.Words(m.Groups["k"].Value)[0] is "هر" or "همه" or "ان" or "این" || !Papers(m.Groups["l"].Value) ? m.Value
        : string.Join("، ", Patterns.Split(m.Groups["l"].Value.Trim(), @"\s+و\s+").Select(x => $"{x.Trim()} (فقط برای {m.Groups["k"].Value.Trim()})")));

    /// <summary>Information or papers, and nobody who does anything.</summary>
    private static bool Papers(string said)
    {
        // («مدت به سال»: what it is counted in)
        said = Patterns.Replace(said, @"\s+به\s+(?:سال|ماه|روز|هفته|ساعت|ریال|تومان|درصد|متر|کیلومتر)(?=\s*(?:[،,]|$)|\s+و\s)", "");
        var items = Patterns.Split(Patterns.Replace(said, @"\s*\([^()]*\)", " (…)"), @"\s*[،,]\s*(?:و\s+)?|\s+و\s+").Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        return items.Count is > 0 and <= 8 && items.All(x => x.Contains('(') || ComposerText.Words(x).Select(Lexicon.Read).ToArray() is { Length: > 0 and <= 7 } w && !w.Any(y => Lexicon.Finite.Contains(y) || Lexicon.Approve.Contains(y) || y is "را" or "رو" or "به" or "که") && !Lexicon.TitleHeads.Contains(w[0])
            && (Lexicon.IsData(w) || Lexicon.Handed(w[0], w.Length > 1 ? w[1] : "") || LabelTypes.Of(x) is not null || w[0].EndsWith("نامه", StringComparison.Ordinal) || w[0] is "نسخه" or "عکس" or "گواهی" or "برگه" or "خلاصه" or "حکم" or "سند" or "کپی" or "اصل" or "رسید" or "فاکتور" or "تاییدیه" or "مجوز" or "معرفی" or "قبض" or "ضامن" or "اندازه" or "مدت" or "کارت" or "نام" or "اگهی" or "نقشه" or "لیست" or "فهرست" or "صورت"));
    }
}
