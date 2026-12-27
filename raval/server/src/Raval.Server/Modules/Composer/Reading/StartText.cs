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
    private const string Lead = @"^(?>\s*)(?:(?:البته|ضمنا|ضمناً|در(?>\s+)ضمن|راستی)(?>[\s،,]+))?(?:(?:(?:در(?>\s+))?(?:ابتدا|آغاز)|اول(?:(?>\s+)از(?>\s+)همه)?|نخست)(?>[\s،,]+))?";
    /// <summary>What begins a case: the request, or the form of it.</summary>
    private const string Request = @"(?<o>(?:این(?>\s+))?(?:فرم(?>\s+)درخواست|فرم(?>\s+)اولیه|درخواست|تقاضا)(?:(?>\s+)(?!(?:را|رو|توسط|با|از|هم|خود)" + End + ")" + Word + @"){0,2}?)";
    private const string Who = @"(?:خود(?>\s+))?(?<w>[^\s.،,؛;:()][^.،,؛;:()\n]{1,44}?)";
    /// <summary>What is entered then, between who and the verb: «… کارمند | با مقصد و تاریخ شروع | ثبت می‌کند»; not «با تأیید مدیر».</summary>
    private const string Fields = @"(?<f>(?>\s+)(?:با|شامل|به(?>\s+)همراه|همراه(?>\s+)با)(?>\s+)(?!(?:تأیید|تایید|مجوز|اجازه|موافقت|هماهنگی|نظر|امضا|امضای|کمک|همکاری|حضور|دستور)" + End + @")[^\s.][^.\n]{1,199}?)";
    private const string By0 = @"(?>\s+)(?:توسط|از(?>\s+)(?:طرف|سوی))(?>\s+)";
    private const string Does = @"(?:می[\s\u200c]?(?:کند|کنند|کنه|کنن|دهد|دهند|ده|دن|نویسد)|کند|کنند|بکند|بدهد|دهد)";
    private const string Is = @"(?:(?>\s+)(?:است|هست|می[\s\u200c]?باشد)|[\u200c\s]?ه)";

    /// <summary>«درخواست را خود کارمند ثبت می‌کند»، «درخواست را کارمند با مقصد و تاریخ ثبت می‌کند»، «درخواست را کارمند می‌دهد و مبلغ را می‌نویسد».</summary>
    [GeneratedRegex(Lead + Request + @"(?>\s+)(?:را|رو)(?>\s+)(?:(?:هم|اول|ابتدا|نخست)(?>\s+))?" + Who + Fields + @"?(?>\s+)(?<v>(?:(?:ثبت|وارد|پر|تکمیل|ارسال|ایجاد|شروع|آغاز)(?>\s+))?" + Does + @")(?<r>(?>\s+)و(?>\s+)[^\s.][^.\n]{2,159})?(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Told();
    /// <summary>«درخواست را هر کارمندی می‌تواند ثبت کند: شرح کالا، تعداد»، «درخواست خرید را کارمند ثبت می‌کند: …»: with what it holds after it.</summary>
    [GeneratedRegex(Lead + Request + @"(?>\s+)(?:را|رو)(?>\s+)" + Who + @"(?>\s+)(?:(?:می[\s\u200c]?تواند|می[\s\u200c]?توانند|میتواند|میتوانند|باید)(?>\s+))?(?:ثبت|وارد|پر|تکمیل|ارسال)(?>\s+)" + Does + @"(?<l>(?>\s*):(?>\s*)[^\s.][^.\n]{2,399})?(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Listing();
    /// <summary>«درخواست توسط کارشناس هر واحد با ذکر مبلغ ثبت می‌شود»، «درخواست با مبلغ و شرح توسط کارمند ثبت می‌شود».</summary>
    [GeneratedRegex(Lead + Request + Fields + @"?(?:(?>\s+)هم)?" + By0 + Who + Fields + @"?(?>\s+)(?:ثبت|وارد|ارسال|ایجاد|تکمیل|پر|داده|شروع|آغاز)(?>\s+)می[\s\u200c]?(?:شود|شه|گردد)(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex By();
    /// <summary>«ثبت درخواست با کارشناس هر واحد است».</summary>
    [GeneratedRegex(Lead + @"ثبت(?>\s+)(?:اولیه(?>\s+))?" + Request + @"(?>\s+)(?:هم(?>\s+))?(?:با|(?:بر|به)(?>\s+)عهد(?:ه|ۀ)[\u200cٔ]?ی?|کار|وظیف(?:ه|ۀ)[\u200cٔ]?ی?)(?>\s+)" + Who + Is + @"(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex With();
    /// <summary>«شروع‌کننده کارمند است»، «فرایند را کارمند شروع می‌کند».</summary>
    [GeneratedRegex(Lead + @"(?:(?:شروع[\s\u200c]?کننده|آغاز[\s\u200c]?کننده|آغازگر|درخواست[\s\u200c]?کننده|درخواست[\s\u200c]?دهنده)[\u200cٔ]?ی?(?:(?>\s+)(?:این(?>\s+))?(?:فرایند|فرآیند|کار|روال|درخواست))?(?>\s+)(?:هم(?>\s+))?" + Who + Is + @"|(?:این(?>\s+))?(?:فرایند|فرآیند|کار|روال|پرونده)(?>\s+)(?:را|رو)(?>\s+)(?:هم(?>\s+))?" + Who + @"(?>\s+)(?:شروع|آغاز)(?>\s+)می[\s\u200c]?(?:کند|کنند|کنه|کنن))(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Starter();
    /// <summary>«این فرایند با ثبت درخواست مرخصی توسط کارمند با تاریخ شروع و تاریخ پایان شروع می‌شود»، «… شروع می‌شود که مقصد را وارد می‌کند».</summary>
    [GeneratedRegex(Lead + @"(?:(?:این(?>\s+))?(?:فرایند|فرآیند|کار|روال|روند|پرونده|گردش(?>\s+)کار)(?>\s+))?(?:با|از)(?>\s+)(?:ثبت|ارسال|ارائهٔ?|ارائه\u200cی|تکمیل|پر(?>\s+)کردن|وارد(?>\s+)کردن)(?>\s+)" + Request + Fields + "?" + By0 + Who + Fields + @"?(?>\s+)(?:شروع|آغاز)(?>\s+)می[\s\u200c]?(?:شود|شه|گردد)(?:(?>[\s،,]+)(?:که|و)(?>\s+)(?<x>[^\s.][^.\n]{2,159}))?(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Begins();
    /// <summary>«ثبت درخواست تنخواه توسط کارمند با مبلغ و شرح هزینه است»، «مرحله اول ثبت …»: what is entered then, told without a verb of its own.</summary>
    [GeneratedRegex(@"^(?>\s*)(?<b>(?:(?:مرحله|گام|قدم)(?>[\s\u200c]*)(?:ی[\s\u200c])?(?:[0-9۰-۹]{1,2}|یک|اول|نخست)(?>[\s:،,]+))?)ثبت(?>\s+)(?:اولیه(?>\s+))?(?<o>" + Word + @"(?:(?>\s+)(?!(?:را|رو|توسط|با|از|هم|خود)" + End + ")" + Word + @"){0,3}?)" + Fields + "?" + By0 + Who + Fields + "?" + Is + @"(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Registers();
    /// <summary>«متصدی درخواست پرداخت را با مبلغ و شماره شبا ثبت می‌کند»: whoever enters what is asked for.</summary>
    [GeneratedRegex(Lead + Who + @"(?>\s+)" + Request + @"(?>\s+)(?:را|رو)" + Fields + @"(?>\s+)(?:ثبت|وارد|پر|تکمیل|ارسال|ایجاد)(?>\s+)" + Does + @"(?>\s*)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Files();
    [GeneratedRegex(Lead, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Opening();
    /// <summary>«… ثبت می‌کند | و پس از تأیید، مسئول تدارکات …»: what comes later stays where it is told.</summary>
    [GeneratedRegex(@"(?<=(?:کند|کنند|کنه|کنن|دهد|دهند|نویسد|شود|شه))(?>[\s،,]+)و(?>\s+)(?=(?:سپس|بعد|پس|در(?>\s+)نهایت|در(?>\s+)پایان)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AndThen();

    /// <summary>Somebody asks for it, or writes something down.</summary>
    [GeneratedRegex(Begin + @"(?:درخواست|تقاضا|شکایت|سفارش)(?:\s+(?!(?:را|رو|توسط)" + End + ")" + Word + @"){0,3}?\s+(?:می[\s\u200c]?|ب)?(?:دهد|دهند|ده|دن|کند|کنند|کنه|دارد|داره|زند)" + End + "|" + Begin + @"(?:ثبت|وارد|پر|تکمیل|اعلام|ارسال|تشکیل|ایجاد|گزارش|بارگذاری|پیوست|انتخاب|شروع|آغاز)\s+(?:می[\s\u200c]?)?(?:کند|کنند|کنه|کنن|نماید|نمایند|دهد|دهند|شود|شه|گردد)" + End + "|" + Begin + @"می[\s\u200c]?(?:نویسد|نویسند|نویسه|فرستد)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Began();
    /// <summary>All it says is that somebody looks at it, or approves it.</summary>
    [GeneratedRegex(Begin + @"(?:تأیید|تایید|تصویب|بررسی|کنترل|ارزیابی|بازبینی|رسیدگی)\s+می[\s\u200c]?(?:کند|کنند|کنه|کنن)\s*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Looks();
    /// <summary>What is said here comes after something: it begins nothing.</summary>
    [GeneratedRegex(@"^\s*(?:و\s+)?(?:اگر|اگه|چنانچه|در\s+صورت|بعد|سپس|پس\s+از|قبل|در\s+نهایت|در\s+پایان|آخر|نهایتا)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex After();
    [GeneratedRegex(@"[^.؟!\n؛;]+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    /// <summary>«در ابتدا»، «اول»: said to be the first thing.</summary>
    [GeneratedRegex(@"^(?>[\s،,]*)(?:(?:البته|ضمنا|ضمناً|در(?>\s+)ضمن|راستی)(?>[\s،,]+))?(?:(?:در(?>\s+))?(?:ابتدا|آغاز)|اول(?:(?>\s+)از(?>\s+)همه)?|نخست)[\s،,]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex AtFirst();
    private static readonly HashSet<string> Copulas = Lexicon.Set("است هست هستند باشد باشه باشند بود بودند دارد دارند داره دارن داریم");
    private static readonly HashSet<string> Signs = Lexicon.Set("امضا تصمیم ارجاع مطرح رد");

    /// <summary>What a sentence says is done, one after another: whether each is only that somebody looks at the case, decides it or gets it («اگر مبلغ بیشتر از … باشد به مدیر مالی می‌رود»). None of that begins a case.</summary>
    private static List<bool> Judged(string said)
    {
        var w = ComposerText.Words(said).Select(Lexicon.Read).ToList();
        var found = new List<bool>();
        for (var i = 0; i < w.Count; i++)
        {
            if (Copulas.Contains(w[i]) || !(Lexicon.Finite.Contains(w[i]) && !Lexicon.NounVerbs.Contains(w[i]) || Lexicon.JoinedVerb(w[i]))) continue;
            var of = i - 1;
            while (of >= 0 && (Lexicon.Continuous.Contains(w[of]) || w[of] is "هم" or "نیز" or "را" or "باید")) of--;
            found.Add(of >= 0 && (Lexicon.Approve.Contains(w[of]) || Lexicon.Review.Contains(w[of]) || Signs.Contains(w[of])) || w[i] is "رود" or "میرود" or "برود" or "بره" or "میره" or "ره");
        }
        return found;
    }

    /// <summary>«تا ۱۰ میلیون تومان، تأیید با رئیس شعبه»، «خرید بر اساس مبلغ دو دسته دارد:»، «اگر … مدیر مالی تأیید می‌کند وگرنه رئیس شعبه»: who decides what, and nothing that is done.</summary>
    private static bool OnlyDecides(IEnumerable<string> before)
    {
        // («تأیید بر اساس نوع مرخصی: / استحقاقی: مدیر مستقیم»: what they do is said in the heading alone)
        var (decides, somebody) = (false, false);
        foreach (var said in before)
        {
            var judged = Judged(said);
            if (judged.Contains(false)) return false;
            decides |= judged.Count > 0 || Approves(said);
            somebody |= Names(said);
        }
        return decides && somebody;
    }

    private static bool Approves(string said) => ComposerText.Words(said).Any(Lexicon.Approve.Contains);

    /// <summary>Somebody of the organisation is spoken of, and it is no wish («می‌خواهیم … سریع رسیدگی شود»).</summary>
    private static bool Names(string said) => ComposerText.Words(said).Select(Lexicon.Read).ToList() is var w && !w.Any(Lexicon.Wants.Contains) && w.Any(x => Lexicon.TitleHeads.Contains(x) || Lexicon.Doer(x) || Lexicon.Jobs.Contains(x) && !Lexicon.Applicants.Any(a => a is [var one] && one == x));

    /// <summary>Somebody of the organisation does something here, or it is theirs to approve («تأیید با رئیس شعبه»): not «چه کسی تصمیم بگیرد به مبلغ بستگی دارد»، «وقتی مشتری می‌گوید …، کار از دست چند نفر رد می‌شود».</summary>
    private static bool Theirs(string said) => Names(said) && (Judged(said).Count > 0 || Approves(said));

    /// <summary>Somebody began it before: they ask for it or write something down, and nobody had looked at it by then.</summary>
    private static bool Begun(IReadOnlyList<Match> before, bool called = false)
        => before.Select(x => Judged(x.Value)).FirstOrDefault(j => j.Count > 0) is not [true, ..] && before.Any(x => Began().IsMatch(x.Value) && !After().IsMatch(x.Value) && (!called || Asks(x.Value)));

    /// <summary>The first thing somebody does before is to look at it or approve it: it was asked for by then.</summary>
    private static bool Looked(IReadOnlyList<Match> before) => before.Any(x => Theirs(x.Value)) && before.Select(x => Judged(x.Value)).FirstOrDefault(j => j.Count > 0) is [true, ..];

    /// <summary>What is measured in what is decided before is written down here («اگر مبلغ بیشتر از … باشد … . متصدی مبلغ را ثبت می‌کند»).</summary>
    private static bool Enters(string said, IEnumerable<string> before) => Measured().Matches(said).Select(m => m.Value).ToHashSet() is { Count: > 0 } its && before.Any(x => x.Any(char.IsDigit) && Measured().Matches(x).Any(m => its.Contains(m.Value)));
    [GeneratedRegex(Begin + "(?:" + Bands.Measured + ")" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Measured();
    [GeneratedRegex(@"^\s*(?:[-–•*●▪]|[0-9۰-۹]{1,2}\s*[-–.)]|مرحله|گام|قدم)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Listed();
    /// <summary>The request as a stage of a list, told without a verb: «مراحل: ثبت درخواست، …»، «۱- ثبت درخواست توسط کارمند»، «ثبت درخواست (کارمند) ← …».</summary>
    [GeneratedRegex(@"(?:^|[:،,؛;\n←→>]|[0-9۰-۹][-–.)]|[-–•*●▪])[ \t]{0,3}ثبت\s{1,3}(?:اولیه\s{1,3})?(?:درخواست|تقاضا|فرم|شکایت|سفارش|گزارش|نیاز|پیشنهاد)(?:\s{1,3}(?!(?:را|رو|می)(?![\p{L}]))[^\s.:،,؛;\n()←→>]{1,30}){0,8}?\s{0,3}(?:[،,؛;.\n()←→>]|[0-9۰-۹]{1,2}[-–.)]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Filed();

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
        text = Sentence().Replace(text, s => s.Length < 500 && Registers().Match(s.Value) is { Success: true } m && m.Groups["f"].Success && Somebody(m.Groups["w"].Value, out _) ? $"{s.Value[..(s.Length - s.Value.TrimStart().Length)]}{m.Groups["b"].Value}{m.Groups["w"].Value.Trim()} {m.Groups["o"].Value.Trim()} را {m.Groups["f"].Value.Trim()} ثبت می‌کند" : s.Value);
        var all = Sentence().Matches(text).ToList();
        static bool Says(Match x) => ComposerText.Words(x.Value).Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w));
        // «واحد حقوقی قراردادها را بررسی می‌کند. … کارشناس واحد متقاضی پیش‌نویس را بارگذاری می‌کند»: whoever asks begins it, whatever is told before of who looks at it
        for (var n = 1; n < Math.Min(all.Count, 16); n++)
        {
            var s = all[n];
            var line = text.LastIndexOf('\n', s.Index) + 1;
            if (After().IsMatch(s.Value) || !Began().IsMatch(s.Value) || Listed().IsMatch(text.AsSpan(line, Math.Min(12, text.Length - line)))) continue;
            // («۱- ثبت درخواست توسط کارمند ۲- تأیید مدیر … . کارمند مبلغ را وارد می‌کند»: the request is the first stage of a list, and this is said of it)
            if (Filed().IsMatch(text.AsSpan(0, s.Index))) break;
            var before = all.Take(n).ToList();
            var words = ComposerText.Words(s.Value[Opening().Match(s.Value).Length..]).Select(Lexicon.Read).Take(5).ToList();
            var decided = OnlyDecides(before.Select(x => x.Value));
            if (!Lexicon.Applicants.Any(a => a.SequenceEqual(words.Take(a.Length))) && !(words.Count > 1 && (Lexicon.TitleHeads.Contains(words[0]) || words[0] == "واحد") && words.Take(4).Contains("متقاضی")))
            {
                // («اگر مبلغ بیشتر از ۱۰ میلیون باشد مدیر مالی تأیید می‌کند وگرنه رئیس شعبه. متصدی مبلغ و شرح را ثبت می‌کند»: it is written down before it is decided)
                if (decided && Enters(s.Value, before.Select(x => x.Value)) && words.Count > 0 && (Lexicon.TitleHeads.Contains(words[0]) || Lexicon.Jobs.Contains(words[0]) || Lexicon.Doer(words[0]))) return Moved(before, s);
                // («مدیر مالی پرداخت را تأیید می‌کند و صندوق … . متصدی درخواست پرداخت را با مبلغ و شماره شبا ثبت می‌کند»: by somebody who does nothing else before)
                if (Looked(before) && Files().Match(Parts(s.Value).Own) is { Success: true } files && Somebody(files.Groups["w"].Value, out _) && !before.Any(x => ComposerText.ContainsWords(x.Value, files.Groups["w"].Value))) return Moved(before, s);
                continue;
            }
            if (before.FirstOrDefault(Says) is { } looks && n < 4 && Looks().IsMatch(looks.Value) && !After().IsMatch(looks.Value) && !before.Any(x => Began().IsMatch(x.Value))) return Moved(before, s);
            // («مدیر مستقیم درخواست را تأیید می‌کند و کارشناس آن را ثبت می‌کند. کارمند درخواست را با … ثبت می‌کند»: what was approved was asked for before; «… ابتدا کارمند …» says so itself)
            if (decided || AtFirst().IsMatch(s.Value) && before.Any(x => Theirs(x.Value)) && !Begun(before) || ComposerText.Words(s.Value).Any(w => w is "درخواست" or "تقاضا") && Looked(before)) return Moved(before, s);
            break;
        }
        for (var n = 1; n < all.Count; n++)
        {
            var s = all[n];
            var line = text.LastIndexOf('\n', s.Index) + 1;
            if (Listed().IsMatch(text.AsSpan(line, Math.Min(12, text.Length - line)))) continue;
            var (own0, then) = Parts(s.Value);
            var (plain, m) = With().Match(own0) is { Success: true } with ? (true, with) : Starter().Match(own0) is { Success: true } starter ? (true, starter) : Begins().Match(own0) is { Success: true } begins ? (true, begins) : Told().Match(own0) is { Success: true } told ? (false, told) : Listing().Match(own0) is { Success: true } listing ? (false, listing) : (false, By().Match(own0));
            if (!m.Success || !Somebody(m.Groups["w"].Value, out var own)) continue;
            // (it was begun already; «ارزیاب ملک را بازدید می‌کند و کاربری را می‌نویسد. … درخواست ارزیابی را متصدی ثبت می‌کند»: that is no request)
            var called = ComposerText.Words(m.Groups["o"].Value).Length > 1;
            if (Begun(all.Take(n).ToList(), called)) return text;
            if (all.Take(n).FirstOrDefault(Says) is not { } first) return text;
            // («… مدیر مستقیم تأیید می‌کند. درخواست را حسابدار ثبت می‌کند»: the last of them may do that too, unless what is told first can begin nothing)
            if (!plain && !own && !called && !After().IsMatch(first.Value) && !ComposerText.Words(first.Value).Select(Lexicon.Read).Any(w => Lexicon.Approve.Contains(w) || Lexicon.Review.Contains(w)) && !Patterns.IsMatch(first.Value, @"(?:داریم|دارد|دارند|هستند|است)\s*[:،]?\s*$")) return text;
            var what = m.Groups["o"].Success ? Patterns.Replace(m.Groups["o"].Value.Trim(), @"^این\s+", "") : "درخواست";
            var verb = m.Groups["v"].Success && !Patterns.IsMatch(m.Groups["v"].Value, "شروع|آغاز") ? m.Groups["v"].Value : "ثبت می‌کند";
            var fields = m.Groups["f"].Success ? m.Groups["f"].Value.Trim() + " " : "";
            var more = m.Groups["l"].Success ? m.Groups["l"].Value.TrimEnd() : m.Groups["r"].Success ? " " + m.Groups["r"].Value.Trim() : m.Groups["x"].Success ? " و " + m.Groups["x"].Value.Trim() : "";
            return Moved(all.Take(n).ToList(), s, $"{m.Groups["w"].Value.Trim()} {what} را {fields}{verb}{more}", then);
        }
        return text;

        // (what is said to come after it stays where it is told)
        static (string Own, string Then) Parts(string said) => AndThen().Match(said) is { Success: true } and ? (said[..and.Index], said[(and.Index + and.Length)..].Trim()) : (said, "");

        string Moved(List<Match> before, Match s, string? told = null, string? then = null)
        {
            // (put first, it needs no «البته اول از همه»)
            if (told is null) (told, then) = Parts(s.Value[Opening().Match(s.Value).Length..]);
            // (before the first sentence, not before the title; of a list without verbs, before the heading over it: «تأیید بر اساس مبلغ:»)
            var theirs = before.FindIndex(x => Theirs(x.Value) || Approves(x.Value));
            while (theirs > 0 && before[theirs - 1].Value.TrimEnd().EndsWith(':')) theirs--;
            if ((before.FirstOrDefault(Says) ?? before.ElementAtOrDefault(theirs)) is not { } to) return text;
            var at = to.Index + to.Value.Length - to.Value.TrimStart().Length;
            var over = s.Index + s.Length;
            while (over < text.Length && text[over] is '.' or '؛' or ';' or ' ') over++;
            var between = text[at..s.Index].TrimEnd();
            if (then is { Length: > 0 }) between += (between.EndsWith('.') ? " " : ". ") + then + ". ";
            // (a line of a list begins on a line of its own)
            return (text[..at] + told.Trim() + (Listed().IsMatch(to.Value) ? ".\n" : ". ") + between + (text[s.Index - 1] == '\n' && over < text.Length ? "\n" : " ") + text[over..].TrimStart()).TrimEnd();
        }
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
