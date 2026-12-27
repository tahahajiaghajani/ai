using System.Text.RegularExpressions;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Kinds that are only how much of it there is (docs/spec/COMPOSER.md §2.1): «پروژه‌ها را بر اساس بودجه دسته‌بندی می‌کنیم: کوچک (زیر ۵۰۰ میلیون)، متوسط (۵۰۰ میلیون تا ۲ میلیارد) و بزرگ (بیش از ۲ میلیارد)»،
/// «تسهیلات خرد (تا ۲۰۰ میلیون) را رئیس شعبه، متوسط (…) را کمیته …»، «تا ۲۰۰ میلیون خرد، بین ۲۰۰ تا ۵۰۰ میلیون متوسط و بالاتر از آن کلان است». Nobody chooses them: what is told of each is read as of a kind
/// (<see cref="ChoiceText"/>), and its condition is of the amount.
/// </summary>
internal sealed partial class Bands
{
    private const string Begin = @"(?<![\p{L}\u200c])";
    private const string End = @"(?![\p{L}\u200c])";
    private const string Word = @"[\p{L}\u200c]+";
    private const string Compares = @"(?:زیر|کمتر\s+از|پایین[\s\u200c]?تر\s+از|تا|حداکثر|بالای|بیش\s+از|بیشتر\s+از|بالاتر\s+از|حداقل|بین|از)";
    /// <summary>How much: an amount with what compares it, or two amounts.</summary>
    private const string Range = @"(?:" + Compares + @"(?:\s+" + Amount + @"){1,10}|" + Number + @"(?:\s+" + Amount + @"){0,4}\s+(?:تا|الی)(?:\s+" + Amount + @"){1,5})";
    private const string Amount = @"(?:" + Number + @"|هزار|میلیون|میلیارد|تومان|تومن|ریال|یورو|دلار|درصد|روز|ماه|سال|ساعت|نفر|متر|مترمربع|تن|کیلو|عدد|تا|الی|و)(?![\p{L}\u200c])";
    private const string Of = @"(?:مبلغ|بودجه|ارزش|قیمت|هزینه|رقم|سقف|اعتبار|مدت|تعداد|متراژ|سابقه)";

    private const string Are = @"(?:است|هست|هستند)(?![\p{L}\u200c])";
    /// <summary>Blanks of any kind, given back only before a line break: what may end a sentence in them is only a line break (R7-COST-1).</summary>
    private const string Blanks = @"(?>[^\S\n]*)(?:\n(?>[^\S\n]*))*";

    /// <summary>«کوچک (زیر ۵۰۰ میلیون)».</summary>
    [GeneratedRegex(Begin + @"(?<n>" + Word + @")(?<s>\s*)\(\s*(?<r>" + Range + @")\s*\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Named();
    /// <summary>«تسهیلات تا ۲۰۰ میلیون تومان خرد، بین ۲۰۰ تا ۵۰۰ میلیون متوسط و بالاتر از آن کلان است»، «تا ۲۰۰ میلیون خرد است و بالاتر از آن کلان».</summary>
    // (one start for a run of blanks and line breaks, the first it may start at, and its blanks taken once: R7-COST-1)
    [GeneratedRegex(@"(?:^|(?<=[.؛\n]))(?<!(?:^|[.؛\n])\s*?\n)(?>\s*)(?:(?<x>(?!" + Compares + End + ")" + Word + @"(?:\s+(?!" + Compares + End + ")" + Word + @")?)\s+)?(?:(?:(?:و|،)\s*)?(?<r>" + Compares + @"(?:(?:\s+" + Amount + @"){1,10}?|\s+(?:آن|ان|این)))\s+(?:را\s+)?(?<n>(?!(?:تا|از|و|میلیون|میلیارد|هزار|تومان|تومن|ریال|درصد|روز|ماه|سال|نفر)" + End + ")" + Word + @")(?:\s+" + Are + @")?" + Blanks + @"(?:[،,]" + Blanks + @")?(?:و" + Blanks + @"(?<=\s))?){2,5}(?:" + Are + @"|حساب\s+می[\s\u200c]?(?:شود|شوند|کنیم)|محسوب\s+می[\s\u200c]?(?:شود|شوند)|می[\s\u200c]?(?:دانیم|گوییم|نامیم)|در\s+نظر\s+می[\s\u200c]?گیریم)?\s*(?=[.؛\n]|$)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Said();
    [GeneratedRegex(@"[^.؟!\n؛;]+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentence();
    [GeneratedRegex(Begin + @"(?:بر[\s\u200c]?اساس|از\s+نظر|از\s+لحاظ|به\s+لحاظ|بر[\s\u200c]?حسب|با\s+توجه\s+به)\s+(?<y>" + Of + @"(?:\s+(?!(?:به|دسته|طبقه|تقسیم|سه|دو|چهار|چند|می)" + End + ")" + Word + @")?)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex By();
    [GeneratedRegex(Begin + @"(?<y>" + Of + @")(?:\s+(?!(?:و|را|رو|یا|است|باشد|زیر|تا|بالای|بیش|بین|کمتر)" + End + ")" + Word + @")?(?=\s*(?:[،,.]|$)|\s+(?:و|را|رو|ثبت|وارد)" + End + ")", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Entered();
    [GeneratedRegex(@"[0-9۰-۹]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Digit();
    [GeneratedRegex(@"\s(?:" + Are + @"|(?:حساب|محسوب|نظر)\s|می[\s\u200c]?(?:دانیم|گوییم|نامیم))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex IsSo();

    /// <summary>«بین ۵۰۰ میلیون و ۲ میلیارد»: two amounts, not one.</summary>
    [GeneratedRegex(@"(?<=" + Begin + @"بین\s+[0-9۰-۹][^،,.؛()\n]{0,24}?(?:هزار|میلیون|میلیارد|تومان|تومن|ریال|درصد|روز|ماه|سال|نفر))\s+و\s+(?=[0-9۰-۹])", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Two();
    /// <summary>«اگر مبلغ ۲۰۰ تا ۵۰۰ میلیون تومان باشد»، «برای مبالغ ۲۰۰ تا ۵۰۰ میلیون»: from the one to the other, not up to the second alone.</summary>
    [GeneratedRegex(@"(?=" + Number + @"(?:\s(?:هزار|میلیون|میلیارد))?(?:\s(?:تومان|تومن|ریال))?\s(?:تا|الی)\s" + Number + @"(?:\s(?:هزار|میلیون|میلیارد|تومان|تومن|ریال|درصد)" + End + @"|\s(?:باشد|بود|باشه|است)" + End + @"))(?<!" + Begin + @"(?:بین|از|تا|و|یا|ظرف|طی|حدود)\s)(?<=" + Begin + @"(?:(?:اگر|اگه|چنانچه|در\sصورتی[\s\u200c]?که)\s(?:[^.؛،\n()]{1,50}\s)?|(?:مبالغ|مبلغ|ارزش|قیمت|بودجه|هزینه|رقم|امتیاز|نمره|سقف|وام|تسهیلات|خرید|تراکنش|حواله|چک|فاکتور)(?:[\s\u200c]?های?)?(?:\s(?!(?:بین|از|تا|و|یا|با)" + End + ")" + Word + @"){0,2}\s))", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex From();
    private const string Number = @"(?:(?<![0-9۰-۹.,/٫])[0-9۰-۹]{1,16}(?:[.,/٫][0-9۰-۹]{1,9}){0,6}|یک|دو|سه|چهار|پنج|شش|هفت|هشت|نه|ده|بیست|سی|چهل|پنجاه|شصت|هفتاد|هشتاد|نود|صد|یکصد|دویست|سیصد|چهارصد|پانصد|ششصد|هفتصد|هشتصد|نهصد)";
    public static string Between(string text) => From().Replace(Two().Replace(text, " تا "), "بین ");

    private readonly List<(string Kind, string Range)> _of = [];
    private string _label = "", _by = "مبلغ";

    /// <summary>The kinds, as choices of one piece of information that is on no form.</summary>
    public IReadOnlyList<(string Label, string Option)> Kinds => [.. _of.Select(o => (_label, o.Kind))];

    /// <summary>The text without what each kind is; the same text where there are none.</summary>
    public string Take(string text)
    {
        var said = Said().Match(text);
        var named = Named().Matches(text).Where(m => Digit().IsMatch(m.Groups["r"].Value) && ComposerText.Norm(m.Groups["n"].Value) is { Length: > 1 } n && !Lexicon.Data.Contains(n) && !Lexicon.Finite.Contains(n) && !Lexicon.Jobs.Contains(n)
            // («امتیاز فنی (۰ تا ۵۰) و امتیاز اقتصادی (۰ تا ۵۰)»: what each may be)
            && !(Patterns.Match(text[..m.Index], Begin + @"(?<b>" + Word + @")\s+$") is { Success: true } of && Lexicon.Data.Contains(ComposerText.Norm(of.Groups["b"].Value)))).ToList();
        if (named.DistinctBy(m => ComposerText.Norm(m.Groups["r"].Value)).Count() < named.DistinctBy(m => ComposerText.Norm(m.Groups["n"].Value)).Count()) named = [];
        // (said to be so, and no list of who does what: «تا ۲۰۰ میلیون خزانه، بالاتر از آن مدیرعامل»)
        if (said.Success && IsSo().IsMatch(said.Value) && !said.Groups["n"].Captures.Any(n => KindsText.Somebody(n.Value) || Lexicon.Finite.Contains(ComposerText.Norm(n.Value)) || Lexicon.Data.Contains(ComposerText.Norm(n.Value))))
        {
            string? above = null;
            for (var k = 0; k < said.Groups["n"].Captures.Count; k++)
            {
                var range = said.Groups["r"].Captures[k].Value.Trim();
                // («بالاتر از آن»: of the last amount before it)
                if (!Digit().IsMatch(range)) { if (above is null) return text; range = "بالای " + above; }
                above = Last().Match(range) is { Success: true } last ? last.Value.Trim() : above;
                Add(said.Groups["n"].Captures[k].Value, range);
            }
            if (_of.Count < 2) { _of.Clear(); return text; }
            // («تا ۲۰۰ میلیون خرد است …»، «مبلغ تا ۲۰۰ میلیون خرد است …»: of what is told of them later, «خرید خرد را …»)
            var x = said.Groups["x"].Value;
            var amount = Patterns.IsMatch(x, "^" + Of + End);
            Settle(text, said.Value, x.Length == 0 || amount ? KindsText.Before(text[..said.Index] + text[(said.Index + said.Length)..], [.. _of.Select(o => o.Kind)]) ?? "درخواست" : x);
            if (amount) _by = x;
            return (text[..said.Index].TrimEnd() + " " + text[(said.Index + said.Length)..].TrimStart('.', '؛', ' ', '\n')).Trim();
        }
        if (named.DistinctBy(m => ComposerText.Norm(m.Groups["n"].Value)).Count() < 2) return text;
        foreach (var m in named) Add(m.Groups["n"].Value, m.Groups["r"].Value.Trim());
        if (_of.Count < 2) { _of.Clear(); return text; }
        var sentence = Sentence().Matches(text).First(s => named[0].Index >= s.Index && named[0].Index < s.Index + s.Length);
        // (what they are of: «تسهیلات خرد (…)»، «پروژه‌ها را بر اساس بودجه …»)
        var before = Patterns.Match(text[..named[0].Index], Begin + @"(?<x>" + Word + @")\s+$").Groups["x"].Value;
        Settle(text, sentence.Value, before.Length > 0 ? before : Patterns.Match(sentence.Value, @"^\s*(?:این\s+)?(?<x>" + Word + ")").Groups["x"].Value);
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
        return Between(Patterns.Replace(text, Regex.Escape(_label) + $@"\s+(?<o>(?:{one})(?:\s+یا\s+(?:{one}))*)\s+باشد", m => string.Join(" یا ", Patterns.Split(m.Groups["o"].Value, @"\s+یا\s+").Select(o => $"{_by} {_of.First(x => x.Kind == o).Range} باشد"))));
    }

    [GeneratedRegex(@"[0-9۰-۹](?:(?!\s(?:تا|الی|و)\s)[^،,()])*$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Last();
    [GeneratedRegex("تومان|تومن|ریال", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Currency();
    [GeneratedRegex(@"(?:هزار|میلیون|میلیارد)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Scaled();

    private void Add(string kind, string range)
    {
        if (_of.All(o => ComposerText.Norm(o.Kind) != ComposerText.Norm(kind))) _of.Add((kind, range));
    }

    private void Settle(string text, string sentence, string thing)
    {
        // («تا ۲۰۰ میلیون تومان خرد، بین ۲۰۰ تا ۵۰۰ میلیون متوسط»: one currency)
        if (_of.Select(o => Currency().Match(o.Range)).FirstOrDefault(m => m.Success) is { } money) for (var k = 0; k < _of.Count; k++) if (Scaled().IsMatch(_of[k].Range)) _of[k] = (_of[k].Kind, _of[k].Range + " " + money.Value);
        _label = "نوع " + Patterns.Replace(thing.Trim(), @"[\u200c\s]?ها(?:ی)?$", "");
        _by = By().Match(sentence) is { Success: true } by ? by.Groups["y"].Value.Trim() : Entered().Matches(text).FirstOrDefault() is { } entered ? entered.Groups["y"].Value : "مبلغ";
    }
}
