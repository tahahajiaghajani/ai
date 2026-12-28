using System.Text.RegularExpressions;
using Raval.Modules.Composer.Compile;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Kinds that are only how much of it there is (docs/spec/COMPOSER.md §2.1): «پروژه‌ها را بر اساس بودجه دسته‌بندی می‌کنیم: کوچک (زیر ۵۰۰ میلیون)، متوسط (۵۰۰ میلیون تا ۲ میلیارد) و بزرگ (بیش از ۲ میلیارد)»،
/// «تسهیلات خرد (تا ۲۰۰ میلیون) را رئیس شعبه، متوسط (…) را کمیته …»، «تا ۲۰۰ میلیون خرد، بین ۲۰۰ تا ۵۰۰ میلیون متوسط و بالاتر از آن کلان است»، «تا ۵۰ میلیون خرید جزئی است و بالاتر از آن عمده»، «خرید جزئی یعنی
/// تا ۵۰ میلیون …». Nobody chooses them: what is told of each is read as of a kind (<see cref="ChoiceText"/>), and its condition is of the amount. What is compared is the information entered whose unit fits («تا ۳ روز»:
/// «مدت سفر»، and not «تعداد همراهان»); where none does, or it may be of several, the sentence stays as it is and is doubted (<see cref="Unsure"/>).
/// </summary>
internal sealed partial class Bands
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string Word = @"[\p{L}\u200c]+";
    private const string Compares = @"(?:زیر|کمتر(?>\s+)از|پایین[\s\u200c]?تر(?>\s+)از|تا(?>\s+)سقف|تا|حداکثر|بالای|بیش(?>\s+)از|بیشتر(?>\s+)از|بالاتر(?>\s+)از|حداقل|بین|از)";
    /// <summary>How much: an amount with what compares it, or two amounts.</summary>
    private const string Range = @"(?:" + Compares + @"(?:(?>\s+)" + Amount + @"){1,10}|" + Number + @"(?:(?>\s+)" + Amount + @"){0,4}(?>\s+)(?:تا|الی)(?:(?>\s+)" + Amount + @"){1,5})";
    private const string Amount = @"(?:" + Number + @"|هزار|میلیون|میلیارد|تومان|تومن|ریال|یورو|دلار|درصد|دقیقه|روز|هفته|ماه|سال|ساعت|نفر|متر|مترمربع|تن|کیلو|عدد|تا|الی|و)(?![\p{L}\u200c])";
    private const string Based = @"(?:مبلغ|بودجه|ارزش|قیمت|هزینه|رقم|سقف|اعتبار|مدت|تعداد|متراژ|سابقه)";
    /// <summary>What is measured, by the first word of its name.</summary>
    internal const string Measured = @"(?:مبلغ|مبالغ|بودجه|ارزش|قیمت|بها|بهای|هزینه|رقم|سقف|اعتبار|جمع|مجموع|برآورد|مدت|طول|تعداد|شمار|ظرفیت|متراژ|مساحت|زیربنا|سابقه|میزان|مقدار|وزن|حجم|درصد|امتیاز|نمره|ساعت|ساعات)";

    private const string Are = @"(?:است|هست|هستند)(?![\p{L}\u200c])";
    /// <summary>What says that an amount is called so.</summary>
    private const string IsCalled = @"(?:" + Are + @"|(?:محسوب|تلقی|نامیده|گفته|(?:به(?>\s+))?حساب)(?>\s+)می[\s\u200c]?(?:شود|شوند|شه|شن|آید|آیند|کنیم)" + End + @"|می[\s\u200c]?(?:دانیم|گوییم|نامیم|گیم)" + End + @"|در(?>\s+)نظر(?>\s+)می[\s\u200c]?گیریم" + End + ")";
    /// <summary>A word for a kind, or for what it is a kind of: none of an amount, and none that joins.</summary>
    private const string Name = @"(?!(?:" + Compares + @"|و|یا|را|رو|به|با|در|که|هم|باید|ن?می(?:\u200c?(?:گوییم|گیم|نامیم|دانیم|گیریم|شود|شوند|شه|شن|آید|آیند|کنیم))?|آن|ان|این|اون|اگر|اگه|چنانچه|صورتی|صورت|غیر|وگرنه|بقیه|مابقی|یعنی|همان|محسوب|تلقی|نامیده|گفته|حساب|هزار|میلیون|میلیارد|تومان|تومن|ریال|یورو|دلار|درصد|دقیقه|روز|هفته|ماه|سال|ساعت|نفر|است|هست|هستند|باشد|باشه|بود)" + End + ")" + Word;
    private const string If = @"(?:اگر|اگه|چنانچه|در(?>\s+)صورتی(?>[\s\u200c]*)که)";
    /// <summary>What is left: «در غیر این صورت»، «بقیه».</summary>
    private const string Rest = @"(?:در(?>\s+)غیر(?>\s+)این(?>[\s\u200c]*)صورت|و(?>\s*)گرنه|بقیه|مابقی)";
    private const string Be = @"(?:باشد|باشه|باشند|بود)" + End;
    /// <summary>How much in such a sentence: «تا ۲۰۰ میلیون تومان»، «بالاتر از آن».</summary>
    private const string Much = @"(?<r>" + Compares + @"(?:(?:(?>\s+)" + Amount + @"){1,10}?|(?>\s+)(?:آن|ان|این|اون))|(?:بیشتر|بالاتر|کمتر)(?=\s" + Be + ")|" + Rest + ")";
    /// <summary>What stands between two of them, a full stop too.</summary>
    private const string Then = @"(?>\s*)(?:[،,.؛](?>\s*))?(?:(?:و|ولی|اما)(?>\s+))?" + Begin;
    private const string First = @"(?:^|(?<=[.؛\n]))(?![^\S\n]*\n)(?>\s*)";
    private const string Last0 = @"(?>[^\S\n]*)(?=[.؛\n]|$)";
    private const string ItsName = "(?:" + If + @"(?>\s+)(?:(?<o>" + Name + @")(?>\s+)){0,2})?" + Much + @"(?:(?>\s+)" + Be + @")?(?>\s*)(?:[،,](?>\s*))?" + Begin + @"(?:(?:را|رو)(?>\s+))?(?:(?<t>" + Name + @")(?>\s+))?(?<n>" + Name + @")(?:(?>\s+)" + IsCalled + ")?";
    private const string ItsAmount = @"(?:(?:منظور|مقصود|مراد)(?>\s+)از(?>\s+))?(?:(?<t>" + Name + @")(?>\s+))?(?<n>" + Name + @")(?>\s*)(?:[،,:](?>\s*))?" + Begin + @"(?:(?:یعنی|همان|به(?>\s+)معن(?:ی|ای)|عبارت(?>\s+)است(?>\s+)از)(?>\s+))?(?:(?<o>" + Name + @")(?>\s+))?" + Much + @"(?:(?>\s+)" + IsCalled + ")?";

    /// <summary>«کوچک (زیر ۵۰۰ میلیون)».</summary>
    [GeneratedRegex(Begin + @"(?<n>" + Word + @")(?<s>(?>\s*))\((?>\s*)(?<r>" + Range + @")(?>\s*)\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Named();
    /// <summary>«تسهیلات تا ۲۰۰ میلیون تومان خرد، بین ۲۰۰ تا ۵۰۰ میلیون متوسط و بالاتر از آن کلان است»، «تا ۲۰۰ میلیون خرد است و بالاتر از آن کلان»، «تا ۵۰ میلیون تومان خرید جزئی است و بالاتر از آن عمده»، «اگر مبلغ تا ۵۰ میلیون
    /// تومان باشد خرید جزئی است و اگر بیشتر باشد عمده».</summary>
    [GeneratedRegex(First + @"(?:(?<x>" + Name + @"(?:(?>\s+)" + Name + @")?)(?>\s+))?" + ItsName + "(?:" + Then + "(?:" + ItsName + "|" + ItsAmount + ")){1,4}(?:(?>\\s+)" + IsCalled + ")?" + Last0, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Said();
    /// <summary>«خرید جزئی یعنی تا ۵۰ میلیون تومان و خرید عمده یعنی بالاتر از آن»، «خرید جزئی تا ۵۰ میلیون تومان است و خرید عمده بیشتر از ۵۰ میلیون تومان».</summary>
    [GeneratedRegex(First + ItsAmount + "(?:" + Then + "(?:" + ItsAmount + "|" + ItsName + ")){1,4}" + Last0, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Means();
    [GeneratedRegex(@"[^.؟!\n؛;]+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    [GeneratedRegex(Begin + @"(?:بر[\s\u200c]?اساس|از(?>\s+)نظر|از(?>\s+)لحاظ|به(?>\s+)لحاظ|بر[\s\u200c]?حسب|با(?>\s+)توجه(?>\s+)به)(?>\s+)(?<y>" + Based + @"(?:(?>\s+)(?!(?:به|دسته|طبقه|تقسیم|سه|دو|چهار|چند|می)" + End + ")" + Word + @")?)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex By();
    /// <summary>What somebody enters that has an amount, by its whole name: «تعداد همراهان»، «مدت سفر».</summary>
    [GeneratedRegex(Begin + @"(?<y>" + Measured + @"(?:(?>\s+)(?!(?:و|را|رو|یا|هم|است|باشد|به|با|از|که|زیر|تا|بالای|بیش|بیشتر|بین|کمتر|ثبت|وارد|پر|تکمیل|درخواست(?>\s+)(?:را|می)|اعلام|مشخص|تعیین|انتخاب|می)" + End + ")" + Word + @"){0,3}?)(?=(?>[^\S\n]*)(?:[،,.؛:()\n]|$)|(?>\s+)(?:و|را|رو|هم|ثبت|وارد|پر|تکمیل|درخواست|اعلام|مشخص|تعیین|انتخاب|می)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Entered();
    [GeneratedRegex(@"[0-9۰-۹]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Digit();
    [GeneratedRegex(@"\s(?:" + IsCalled + "|یعنی" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsSo();

    /// <summary>«بین ۵۰۰ میلیون و ۲ میلیارد»: two amounts, not one.</summary>
    [GeneratedRegex(@"(?<=" + Begin + @"بین\s+[0-9۰-۹][^،,.؛()\n]{0,24}?(?:هزار|میلیون|میلیارد|تومان|تومن|ریال|درصد|روز|ماه|سال|نفر))\s+و\s+(?=[0-9۰-۹])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Two();
    /// <summary>«اگر مبلغ ۲۰۰ تا ۵۰۰ میلیون تومان باشد»، «برای مبالغ ۲۰۰ تا ۵۰۰ میلیون»: from the one to the other, not up to the second alone.</summary>
    [GeneratedRegex(@"(?=" + Number + @"(?:\s(?:هزار|میلیون|میلیارد))?(?:\s(?:تومان|تومن|ریال))?\s(?:تا|الی)\s" + Number + @"(?:\s(?:هزار|میلیون|میلیارد|تومان|تومن|ریال|درصد)" + End + @"|\s(?:باشد|بود|باشه|است)" + End + @"))(?<!" + Begin + @"(?:بین|از|تا|و|یا|ظرف|طی|حدود)\s)(?<=" + Begin + @"(?:(?:اگر|اگه|چنانچه|در\sصورتی[\s\u200c]?که)\s(?:[^.؛،\n()]{1,50}\s)?|(?:مبالغ|مبلغ|ارزش|قیمت|بودجه|هزینه|رقم|امتیاز|نمره|سقف|وام|تسهیلات|خرید|تراکنش|حواله|چک|فاکتور)(?:[\s\u200c]?های?)?(?:\s(?!(?:بین|از|تا|و|یا|با)" + End + ")" + Word + @"){0,2}\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex From();
    private const string Number = @"(?:(?<![0-9۰-۹.,/٫])[0-9۰-۹]{1,16}(?:[.,/٫][0-9۰-۹]{1,9}){0,6}|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|بیست|سی|چهل|پنجاه|شصت|هفتاد|هشتاد|نود|صد|یکصد|دویست|سیصد|چهارصد|پانصد|ششصد|هفتصد|هشتصد|نهصد)";
    public static string Between(string text) => From().Replace(Two().Replace(text, " تا "), "بین ");

    private readonly List<(string Kind, string Range)> _of = [];
    private string _label = "", _by = "مبلغ", _told = "";
    private readonly HashSet<string> _placed = [];

    /// <summary>The kinds, as choices of one piece of information that is on no form.</summary>
    public IReadOnlyList<(string Label, string Option)> Kinds => [.. _of.Select(o => (_label, o.Kind))];
    /// <summary>Kinds said to be an amount that could be told of nothing entered: nobody chooses them, though nothing is decided by them either.</summary>
    public List<string> Held { get; } = [];
    /// <summary>The sentences that said so.</summary>
    public List<string> Unsure { get; } = [];

    /// <summary>The text without what each kind is; the same text where there are none.</summary>
    public string Take(string text)
    {
        var plain = Told(text, Said().Match(text)) ?? Told(text, Means().Match(text)) ?? InBrackets(text);
        if (_of.Count == 0 && Held.Count == 0) Held.AddRange(NotRead(text));
        return plain;
    }

    /// <summary>The words of a sentence that says what an amount is called, where that is not read: it is doubted as it stands, and no word of it is a kind that anybody chooses.</summary>
    private static IEnumerable<string> NotRead(string text)
    {
        foreach (Match s in Sentence().Matches(text))
        {
            // («وام ضروری تا ۵۰ میلیون است و وام مسکن تا ۵۰۰ میلیون»، «سقف وام ضروری ۵۰ میلیون است»: how much of one there may be)
            if (s.Length > 400 || !Digit().IsMatch(s.Value) || !IsSo().IsMatch(s.Value) || How().Count(s.Value) < 2 || !Beyond().IsMatch(s.Value)) continue;
            var words = ComposerText.Words(s.Value);
            if (words.Select(Lexicon.Read).Any(w => Lexicon.Finite.Contains(w) && !Copulas.Contains(w) || Lexicon.JoinedVerb(w))) continue;
            for (var n = 1; n <= 3; n++) for (var k = 0; k + n <= words.Length; k++) yield return string.Join(' ', words.Skip(k).Take(n));
        }
    }

    [GeneratedRegex(Begin + "(?:" + Compares + @"(?>\s+)(?:[0-9۰-۹]|(?:آن|ان|این|اون)" + End + @")|(?:بیشتر|بالاتر|کمتر|بقیه|مابقی|سایر|باقی|مرز|ملاک|معیار)" + End + ")|(?<=" + Begin + @"مرز(?>\s+)[^.\n]{3,60})[0-9۰-۹]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex How();
    [GeneratedRegex(Begin + @"(?:بالای|بیش(?>\s+)از|بیشتر|بالاتر|حداقل|بقیه|مابقی|سایر|باقی|مرز|ملاک|معیار)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Beyond();
    private static readonly HashSet<string> Copulas = Lexicon.Set("است هست هستند باشد باشه باشند بود شود شوند شه شن دانیم گوییم نامیم گیریم محسوب حساب");

    /// <summary>The kinds told in sentences of their own, which say nothing else; null where these tell none.</summary>
    private string? Told(string text, Match said)
    {
        // (said to be so, and no list of who does what: «تا ۲۰۰ میلیون خزانه، بالاتر از آن مدیرعامل»)
        if (!said.Success || said.Groups["n"].Captures.Any(n => ComposerText.Norm(n.Value) is var one && (KindsText.Somebody(n.Value) || Lexicon.Finite.Contains(one) || Lexicon.Data.Contains(one)))) return null;
        var rest = text[..said.Index] + text[(said.Index + said.Length)..];
        var (kinds, ranges, x) = (said.Groups["n"].Captures.Select(n => Kind(n.Value, rest)).ToList(), said.Groups["r"].Captures.Select(r => r.Value.Trim()).ToList(), said.Groups["x"].Value);
        if (!IsSo().IsMatch(said.Value) && kinds.Zip(said.Groups["n"].Captures).All(k => k.First == k.Second.Value)) return null;
        // («تا ۵۰ میلیون تومان | خرید | جزئی است»: what it is a kind of, one thing in all of them, and its kinds are told of: not «تا ۳ روز مهلت بررسی است و بیشتر از آن تأخیر»)
        var things = said.Groups["t"].Captures.Concat(said.Groups["o"].Captures).Select(t => Bare(t.Value)).Where(t => !Patterns.IsMatch(t, "^" + Measured + End)).DistinctBy(ComposerText.Norm).ToList();
        if (things.Count > 1 || things.Count == 1 && (KindsText.Somebody(things[0]) || kinds.Any(k => !Used(rest, k)))) return null;
        // («وام ضروری تا ۵۰ میلیون است و وام مسکن تا ۵۰۰ میلیون»: how much each may be, and no kinds by it)
        if (said.Groups["n"].Captures[0].Index < said.Groups["r"].Captures[0].Index && (ranges.Count(r => Above().IsMatch(r)) != 1 || ranges.Count(r => Below().IsMatch(r)) > 1 || kinds.Any(k => !Used(rest, k)))) return null;
        string? last = null;
        for (var k = 0; k < kinds.Count; k++)
        {
            // («بالاتر از آن»: of the last amount before it)
            if (!Digit().IsMatch(ranges[k]))
            {
                if (last is null) { _of.Clear(); return null; }
                ranges[k] = (Below().IsMatch(ranges[k]) || Left().IsMatch(ranges[k]) && Above().IsMatch(ranges[k - 1]) ? "تا " : "بالای ") + last;
            }
            last = Last().Match(ranges[k]) is { Success: true } amount ? amount.Value.Trim() : last;
            Add(kinds[k], ranges[k]);
        }
        if (_of.Count < 2) { _of.Clear(); return null; }
        // («تا ۲۰۰ میلیون خرد است …»، «مبلغ تا ۲۰۰ میلیون خرد است …»: of what is told of them later, «خرید خرد را …»)
        var measured = Patterns.IsMatch(x, "^" + Measured + End);
        // («جلسات تا ۱۰ نفر کوچک … هستند. جلسه کوچک را …»: by the word it is told of with later)
        string Later(string thing) => kinds.Any(k => Of(thing, k).IsMatch(rest)) ? thing : KindsText.Before(rest, kinds) ?? thing;
        return !Settle(text, said.Value, x.Length > 0 && !measured ? Later(x) : things.Count == 1 ? Later(things[0]) : KindsText.Before(rest, kinds) ?? "درخواست", measured ? x : null) ? text
            : (text[..said.Index].TrimEnd() + " " + text[(said.Index + said.Length)..].TrimStart('.', '؛', ' ', '\n')).Trim();
    }

    /// <summary>«تسهیلات خرد (تا ۲۰۰ میلیون) را رئیس شعبه، متوسط (…) را …»: the amount in brackets beside each kind.</summary>
    private string InBrackets(string text)
    {
        var named = Named().Matches(text).Where(m => Digit().IsMatch(m.Groups["r"].Value) && ComposerText.Norm(m.Groups["n"].Value) is { Length: > 1 } n && !Lexicon.Data.Contains(n) && !Lexicon.Finite.Contains(n) && !Lexicon.Jobs.Contains(n)
            // («امتیاز فنی (۰ تا ۵۰) و امتیاز اقتصادی (۰ تا ۵۰)»: what each may be)
            && !(Patterns.Match(text[..m.Index], Begin + @"(?<b>" + Word + @")\s+$") is { Success: true } of && Lexicon.Data.Contains(ComposerText.Norm(of.Groups["b"].Value)))).ToList();
        if (named.DistinctBy(m => ComposerText.Norm(m.Groups["r"].Value)).Count() < named.DistinctBy(m => ComposerText.Norm(m.Groups["n"].Value)).Count() || named.DistinctBy(m => ComposerText.Norm(m.Groups["n"].Value)).Count() < 2) return text;
        foreach (var m in named) Add(m.Groups["n"].Value, m.Groups["r"].Value.Trim());
        if (_of.Count < 2) { _of.Clear(); return text; }
        var sentence = Sentence().Matches(text).First(s => named[0].Index >= s.Index && named[0].Index < s.Index + s.Length);
        // (what they are of: «تسهیلات خرد (…)»، «پروژه‌ها را بر اساس بودجه …»)
        var before = Patterns.Match(text[..named[0].Index], Begin + @"(?<x>" + Word + @")\s+$").Groups["x"].Value;
        if (!Settle(text, sentence.Value, before.Length > 0 ? before : Patterns.Match(sentence.Value, @"^\s*(?:این\s+)?(?<x>" + Word + ")").Groups["x"].Value)) return text;
        var plain = Named().Replace(text, m => _of.Any(o => o.Kind == m.Groups["n"].Value) ? m.Groups["n"].Value : m.Value);
        // (a sentence that only tells how they are parted: «… دسته‌بندی می‌کنیم: کوچک، متوسط و بزرگ»)
        var only = Sentence().Matches(plain).First(s => sentence.Index >= s.Index && sentence.Index < s.Index + Math.Max(1, s.Length));
        return Patterns.IsMatch(only.Value, @"(?:دسته[\s\u200c]?بندی|طبقه[\s\u200c]?بندی|تقسیم|تفکیک|جدا)\s+(?:می[\s\u200c]?)?(?:کنیم|شود|شوند|کنند)|(?:داریم|هستند|است)\s*:|:\s*" + string.Join(@"\s*[،,]?\s*(?:و\s+)?", _of.Select(o => Regex.Escape(o.Kind))) + @"\s*$")
            ? (plain[..only.Index].TrimEnd() + " " + plain[(only.Index + only.Length)..].TrimStart('.', '؛', ' ', '\n')).Trim() : plain;
    }

    /// <summary>The conditions of the kinds as conditions of the amount: «اگر نوع پروژه کوچک باشد» → «اگر بودجه زیر ۵۰۰ میلیون باشد».</summary>
    public string Restore(string text)
    {
        if (_of.Count == 0) return text;
        var one = string.Join("|", _of.Select(o => Regex.Escape(o.Kind)));
        return Between(Patterns.Replace(text, Regex.Escape(_label) + $@"\s+(?<o>(?:{one})(?:\s+یا\s+(?:{one}))*)\s+باشد", m => string.Join(" یا ", Patterns.Split(m.Groups["o"].Value, @"\s+یا\s+").Select(o => { _placed.Add(o); return $"{_by} {_of.First(x => x.Kind == o).Range} باشد"; }))));
    }

    /// <summary>What was said of the kinds and is in no condition of the text: of none of them anything was told as of a case, or one is still spoken of by its name («خرید عمده»); null where all of it is said.</summary>
    public string? Lost(string text) => _of.Count > 0 && (_placed.Count == 0 || _of.Any(o => !_placed.Contains(o.Kind) && Of(_label[(_label.IndexOf(' ') + 1)..], o.Kind).IsMatch(text))) ? _told : null;

    /// <summary>«خرید عمده»، «خریدهای عمده».</summary>
    private static Regex Of(string thing, string kind) => new(Begin + Regex.Escape(Bare(thing)) + @"(?:[\s\u200c]?های?)?\s" + Regex.Escape(kind) + End, RegexOptions.None, ReadingTime.Pattern);

    [GeneratedRegex(@"[0-9۰-۹](?:(?!\s(?:تا|الی|و)\s)[^،,()])*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Last();
    [GeneratedRegex("تومان|تومن|ریال", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Currency();
    [GeneratedRegex(@"(?:هزار|میلیون|میلیارد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Scaled();
    [GeneratedRegex("^" + Rest, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Left();
    [GeneratedRegex(@"^(?:بالای|بیش\s+از|(?:بیشتر|بالاتر)(?:\s+از)?|حداقل)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Above();
    [GeneratedRegex(@"^(?:زیر|کمتر(?:\s+از)?|پایین[\s\u200c]?تر\s+از|تا|حداکثر)" + End, RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Below();

    private void Add(string kind, string range)
    {
        if (_of.All(o => ComposerText.Norm(o.Kind) != ComposerText.Norm(kind))) _of.Add((kind, range));
    }

    /// <summary>«خریدهای»، «جلسات» as one of them.</summary>
    private static string Bare(string thing) => string.Join(' ', Patterns.Replace(thing.Trim(), @"[\u200c\s]?ها(?:ی)?$", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Select((w, i) => i == 0 ? KindsText.Singular(w) : w));
    /// <summary>The kind is spoken of there.</summary>
    private static bool Used(string rest, string kind) => Patterns.IsMatch(rest, Begin + Regex.Escape(kind) + End);
    /// <summary>«جزئیه»: «جزئی», as it is called elsewhere.</summary>
    private static string Kind(string said, string rest) => said.EndsWith('ه') && !Used(rest, said) && said[..^1].TrimEnd('\u200c') is { Length: > 1 } bare && Used(rest, bare) ? bare : said;

    /// <summary>What the kinds are of, and what is compared for them; false where that may be none or several of the things entered: the sentence stays, and is doubted.</summary>
    private bool Settle(string text, string sentence, string thing, string? by = null)
    {
        // («تا ۲۰۰ میلیون تومان خرد، بین ۲۰۰ تا ۵۰۰ میلیون متوسط»: one currency)
        if (_of.Select(o => Currency().Match(o.Range)).FirstOrDefault(m => m.Success) is { } money) for (var k = 0; k < _of.Count; k++) if (Scaled().IsMatch(_of[k].Range)) _of[k] = (_of[k].Kind, _of[k].Range + " " + money.Value);
        _label = "نوع " + Bare(thing);
        _told = sentence.Trim();
        if ((by ?? (By().Match(sentence) is { Success: true } told ? told.Groups["y"].Value.Trim() : Compared(text, Bare(thing)))) is { } compared) { _by = compared; return true; }
        Held.AddRange(_of.Select(o => o.Kind));
        Unsure.Add(_told);
        _of.Clear();
        return false;
    }

    private enum Measure { Count, Money, Time, People, Percent, Area, Weight }

    /// <summary>What an amount is counted in.</summary>
    private static Measure In(string range) => ComposerText.Words(range) is var w && w.Any(x => x is "تومان" or "تومن" or "ریال" or "یورو" or "دلار") ? Measure.Money : TimeMeasure.Of(range) is not null ? Measure.Time : w.Contains("نفر") ? Measure.People
        : w.Contains("درصد") ? Measure.Percent : w.Any(x => x is "متر" or "مترمربع") ? Measure.Area : w.Any(x => x is "تن" or "کیلو") ? Measure.Weight : w.Any(x => x is "هزار" or "میلیون" or "میلیارد") ? Measure.Money : Measure.Count;

    /// <summary>
    /// The information entered that the amounts are of, by what they are counted in: «تا ۳ روز» is of «مدت سفر»، «تا ۱۰ نفر» of «تعداد نفرات». Of several it is the one of that thing («سفر کوتاه»: «مدت سفر»، not «مدت اقامت»), else the one
    /// that names nothing else («مبلغ کل»); null where that leaves none, or more than one. An amount of money that nobody is said to enter is «مبلغ», which whoever begins is asked for.
    /// </summary>
    private string? Compared(string text, string thing)
    {
        var unit = _of.Select(o => In(o.Range)).FirstOrDefault(m => m != Measure.Count);
        var of = ComposerText.Norm(thing);
        var said = Entered().Matches(text).Where(m => KindsText.Entered(text, m.Index)).Select(m => Pronoun().Replace(m.Groups["y"].Value.Trim(), "")).DistinctBy(ComposerText.Norm).Select(l => (Label: l, Fits: Fits(l, unit), Words: ComposerText.Words(l).Skip(1).ToList())).Where(l => l.Fits > 0).ToList();
        if (said.Count > 1 && said.Max(l => l.Fits) is var most) said.RemoveAll(l => l.Fits < most);
        if (said.Count > 1 && said.Where(l => l.Words.Any(w => ProcessText.SameWord(w, of))).ToList() is { Count: > 0 } its) said = its;
        if (said.Count > 1 && said.Where(l => l.Words.All(w => Whole.Contains(w) || ProcessText.SameWord(w, of))).ToList() is { Count: > 0 } whole) said = whole;
        return said is [var one] ? one.Label : unit == Measure.Money ? "مبلغ" : null;
    }

    [GeneratedRegex(@"(?>\s+)(?:آن|ان|این|خود|مربوطه|مربوط)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Pronoun();
    /// <summary>Words that name nothing of their own beside what is measured.</summary>
    private static readonly HashSet<string> Whole = Lexicon.Set("کل نهایی درخواستی مورد نیاز درخواست روز روزها روزهای ساعت ساعات هفته ماه سال نفر نفرات افراد تقریبی حدودی لازم");
    private static readonly HashSet<string> Counts = Lexicon.Set("تعداد شمار ظرفیت جمع مجموع میزان مقدار");
    private static readonly HashSet<string> Persons = Lexicon.Set("نفر نفرات افراد همراهان همراه شرکت‌کنندگان شرکت‌کننده اعضا کارکنان پرسنل کارمندان همکاران مهمانان میهمانان مدعوین حاضران حاضرین مسافران مشتریان متقاضیان کارآموزان فراگیران دانشجویان بازدیدکنندگان ساکنان نیرو نیروها");

    /// <summary>How well the information holds an amount counted so: 0 not at all, 1 where nothing better is entered («سابقه خدمت» for days, «سقف اعتبار» for money), 2 well.</summary>
    private static int Fits(string label, Measure unit)
    {
        var w = ComposerText.Words(label).Select(Lexicon.Read).ToArray();
        var time = w.Any(x => TimeMeasure.Of(x) is not null || x is "روزها" or "روزهای" or "ساعات" or "ساعتها");
        var people = w.Skip(1).Any(x => Persons.Contains(x) || Persons.Contains(Lexicon.Singular(x)));
        return unit switch
        {
            // («قیمت واحد»: of one of them, no sum)
            Measure.Money => w.Contains("واحد") || !LabelTypes.Amount(label) && w[0] is not ("رقم" or "بودجه" or "اعتبار" or "ارزش" or "بها" or "بهای") ? 0 : w[0] is "سقف" or "اعتبار" || w.Any(x => x is "پیش" or "پیشپرداخت") ? 1 : 2,
            // («ساعت اضافه‌کار»: how many; «ساعت شروع» is none)
            Measure.Time => w[0] is "مدت" or "طول" || Counts.Contains(w[0]) && time || w[0] is "ساعت" or "ساعات" && LabelTypes.Of(label) == "number" ? 2 : w[0] is "سابقه" ? 1 : 0,
            Measure.People => !Counts.Contains(w[0]) || time ? 0 : people || w.Length == 1 ? 2 : 1,
            Measure.Percent => w.Contains("درصد") ? 2 : 0,
            Measure.Area => w[0] is "متراژ" or "مساحت" or "زیربنا" ? 2 : w[0] is "طول" or "مقدار" or "میزان" ? 1 : 0,
            Measure.Weight => w[0] is "وزن" ? 2 : w[0] is "مقدار" or "میزان" or "حجم" ? 1 : 0,
            _ => w[0] is "امتیاز" or "نمره" || w[0] is "تعداد" or "شمار" && !time && !people ? 2 : Counts.Contains(w[0]) && !time ? 1 : 0,
        };
    }
}
