using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Numbers nobody enters (docs/spec/COMPOSER.md §2.1): said to be worked out — with how («مبلغ کل از ضرب تعداد در قیمت واحد به دست می‌آید»، «مبلغ کل
/// (تعداد × قیمت واحد)») or without it («تعداد روز خودکار حساب شود») —, and totals of several numbers the text names («مجموع امتیاز» beside «امتیاز فنی» and
/// «امتیاز اقتصادی»). Each becomes a formula over labels (<see cref="Model.PlanField.Formula"/>); what cannot be one is told and entered as any other.
/// </summary>
internal static partial class WorkedOut
{
    /// <summary>What a sentence, or the brackets beside a label, say of a number that is worked out.</summary>
    /// <param name="Label">The words before it; the last of them name it.</param>
    /// <param name="Kind">«x» (<paramref name="Of"/> one after another by their signs), «%» (a share of one), «a» (their average), null when the text only says
    /// that it is worked out, or from what.</param>
    /// <param name="Of">The words for each thing it is worked out from, and the sign before each.</param>
    /// <param name="Share">The share, in percent.</param>
    /// <param name="Text">The words themselves.</param>
    public sealed record Said(string Label, char? Kind, IReadOnlyList<(char Sign, string Words)> Of, decimal? Share, string Text);

    private sealed record Token(string Word, int From, int To);

    /// <summary>The most words of a sentence that says how a number is worked out.</summary>
    private const int Longest = 34;

    [GeneratedRegex(@"[\p{L}\p{M}\p{N}٫٬]+|[=×*÷/+−–\-%٪،,()«»:]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Pieces();
    [GeneratedRegex(@"[^.؛;\n!؟?]+(?:(?<=[0-9۰-۹])\.(?=[0-9۰-۹])[^.؛;\n!؟?]+)*", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Sentences();
    [GeneratedRegex(@"\s*\((?<x>[^()\n]{2,90})\)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Brackets();

    private static readonly HashSet<string> Itself = Lexicon.Set("خودکار اتوماتیک سیستمی خودبخود محاسباتی محاسبهای"), System = Lexicon.Set("سیستم سامانه نرمافزار برنامه");
    /// <summary>Verbs and what stands before them: nothing of these is information.</summary>
    private static readonly HashSet<string> Verbs = Lexicon.Set("می شود شه بشود بشه گردد کند کنه بکند بکنه اید بیاید است هست باشد باشه میشود میشه میکند میکنه میاید میاد شوند بشوند میشوند خواهد شد داده زده گرفته پر تعیین دست حاصل محاسبه حساب بدست به گذاشته نوشته درج");
    private static readonly HashSet<string> Works = Lexicon.Set("محاسبه حساب بدست");
    private static readonly HashSet<string> Joints = Lexicon.Set("= برابر مساوی معادل را رو باید خودش خود از حاصل حاصلضرب حاصلجمع ضرب جمع مجموع تفاضل تفاوت اختلاف فاصله میانگین معدل بصورت بطور براساس");

    // ================================================================== from the text

    /// <summary>The text without what it says of numbers that are worked out, and what that is.</summary>
    public static (string Text, List<Said> Found) Take(string text)
    {
        var found = new List<Said>();
        if (!Speaks(text)) return (text, found);
        // «مبلغ کل (تعداد × قیمت واحد)»، «جمع کل (خودکار)»
        text = Brackets().Replace(text, m =>
        {
            var kept = new List<string>();
            Said? one = null;
            foreach (var part in m.Groups["x"].Value.Split('،', ','))
                if (one is null && Before(text, m.Index) is { } label && Inside(label, part) is { } said) one = said;
                else kept.Add(part.Trim());
            if (one is null) return m.Value;
            found.Add(one);
            return kept.Count == 0 ? "" : $" ({string.Join("، ", kept)})";
        });
        // a sentence of its own, or a part of one («… را ثبت می‌کند و مبلغ کل خودکار حساب می‌شود»)
        var sb = new StringBuilder();
        var done = 0;
        foreach (Match s in Sentences().Matches(text))
        {
            var tokens = Tokens(text, s.Index, s.Index + s.Length);
            var starts = Enumerable.Range(0, tokens.Count).Where(i => i == 0 || tokens[i].Word is "،" or "," || tokens[i].Word == "و" && i > 0 && Verbs.Contains(tokens[i - 1].Word)).ToList();
            var ends = Enumerable.Range(1, tokens.Count).Where(i => i == tokens.Count || i < tokens.Count && tokens[i].Word is "،" or "," || i < tokens.Count && tokens[i].Word == "و" && Verbs.Contains(tokens[i - 1].Word)).OrderDescending().ToList();
            foreach (var from in starts)
            {
                var first = tokens[from].Word is "،" or "," or "و" ? from + 1 : from;
                var to = ends.FirstOrDefault(e => e > first && e - first <= Longest && Sentence(text, tokens.GetRange(first, e - first)) is not null, -1);
                if (to < 0) continue;
                var said = Sentence(text, tokens.GetRange(first, to - first))!;
                // («مالیات و مبلغ کل خودکار حساب می‌شوند»: each of them)
                if (said.Kind is null && !Total(said.Label) && Each(said.Label, Tokens(said.Label, 0, said.Label.Length)) is { Count: > 1 } several) found.AddRange(several.Select(l => said with { Label = l }));
                else found.Add(said);
                var begins = tokens[from].From;
                var closes = tokens[to - 1].To;
                // (the rest of the sentence begins without what tied it to this)
                if (from == 0 && to < tokens.Count && tokens[to].Word is "،" or "," or "و") closes = tokens[to].To;
                sb.Append(text.AsSpan(done, begins - done));
                done = closes;
                break;
            }
        }
        text = sb.Append(text.AsSpan(done)).ToString();
        return (Empties().Replace(text, m => m.Value.Contains('\n') ? "\n" : ""), found);
    }

    [GeneratedRegex(@"(?<=[.؛;\n]|^)[ \t]*[.؛;]", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Empties();

    private static bool Speaks(string text) => ComposerText.Norm(text) is var n && (text.AsSpan().IndexOfAny("=×÷*") >= 0 || Hints.Any(h => n.Contains(h, StringComparison.Ordinal)));
    private static readonly string[] Hints = ["محاسب", "حساب", "خودکار", "اتوماتیک", "ضرب", "جمع", "مجموع", "تفاضل", "اختلاف", "تفاوت", "منهای", "تقسیم", "میانگین", "معدل", "درصد", "سیستمی", "به دست", "بدست"];

    private static List<Token> Tokens(string text, int from, int to) =>
        [.. Pieces().Matches(text[from..to]).Select(m => new Token(m.Value is "-" or "–" or "−" ? "-" : m.Value is "*" ? "×" : m.Value is "٪" ? "%" : Lexicon.Read(ComposerText.Norm(m.Value)) is { Length: > 0 } w ? w : m.Value, from + m.Index, from + m.Index + m.Length))];

    private static string Raw(string text, List<Token> at) => at.Count == 0 ? "" : text[at[0].From..at[^1].To].Trim(' ', '،', ':', '«', '»');

    /// <summary>The words before brackets that name what they are beside: back to the comma, the «و» or the colon.</summary>
    private static string? Before(string text, int at)
    {
        var tokens = Tokens(text, Math.Max(0, at - 60), at);
        var from = tokens.Count;
        while (from > 0 && tokens.Count - from < 5 && tokens[from - 1].Word is not ("،" or "," or ":" or ")" or "(" or "و" or "را" or "رو" or "که") && !Lexicon.Finite.Contains(tokens[from - 1].Word) && !Lexicon.Continuous.Contains(tokens[from - 1].Word)) from--;
        return from == tokens.Count ? null : Raw(text, tokens[from..]);
    }

    /// <summary>What a piece of the brackets beside a label says: «تعداد × قیمت واحد»، «محاسباتی»، «خودکار محاسبه شود»، «جمع دو مبلغ».</summary>
    private static Said? Inside(string label, string part)
    {
        var tokens = Tokens(part, 0, part.Length);
        var (rest, itself, works) = Bare(tokens);
        while (rest.Count > 0 && rest[0].Word is "فرمول" or ":" or "=" or "از" or "برابر" or "با" or "یعنی") rest.RemoveAt(0);
        if (rest.Count == 0) return itself || works ? new(label, null, [], null, part.Trim()) : null;
        // («محیط (تست / عملیاتی)»: choices)
        return !(rest.Any(t => t.Word == "/") && !tokens.Any(t => t.Word == "=")) && Worked(part, rest) is { } said ? said with { Label = label, Text = part.Trim() } : null;
    }

    /// <summary>The words left without those that only say that it is worked out, by the system, and the verb.</summary>
    private static (List<Token> Left, bool Itself, bool Works) Bare(List<Token> tokens)
    {
        var rest = tokens.ToList();
        var (works, itself) = (false, false);
        Verb();
        for (var i = 0; i < rest.Count; i++)
        {
            var two = i + 1 < rest.Count ? rest[i + 1].Word : "";
            var n = rest[i].Word is "به" && two is "صورت" or "شکل" or "طور" && i + 2 < rest.Count && Itself.Contains(rest[i + 2].Word) ? 3 : rest[i].Word is "بصورت" or "بطور" && Itself.Contains(two) ? 2 : rest[i].Word is "خود" && two is "به" or "سیستم" or "سامانه" ? (i + 2 < rest.Count && rest[i + 2].Word == "خود" ? 3 : 2)
                : rest[i].Word is "نرم" && two == "افزار" || rest[i].Word is "محاسبه" && two == "ای" ? 2 : rest[i].Word is "توسط" && System.Contains(two) ? 2 : Itself.Contains(rest[i].Word) || System.Contains(rest[i].Word) && (i == 0 || rest[i - 1].Word is "را" or "رو" or "خود" or "توسط" or "باید") || rest[i].Word == "خودش" || rest[i].Word == "خود" && works && i == rest.Count - 1 ? 1 : 0;
            if (n == 0) continue;
            itself = true;
            rest.RemoveRange(i--, n);
        }
        while (rest.Count > 0 && rest[^1].Word is "و" or "،" or ",") rest.RemoveAt(rest.Count - 1);
        Verb();
        return (rest, itself, works);

        // («… حساب می‌شود»، «… به دست می‌آید»; «گردش حساب» and «افتتاح حساب» are none)
        void Verb()
        {
            var said = false;
            while (rest.Count > 0 && Verbs.Contains(rest[^1].Word) && !(Works.Contains(rest[^1].Word) && !said && !itself))
            {
                works |= said && (Works.Contains(rest[^1].Word) || rest[^1].Word is "دست" or "حاصل");
                said |= !Works.Contains(rest[^1].Word);
                rest.RemoveAt(rest.Count - 1);
            }
        }
    }

    /// <summary>«مبلغ کل از ضرب تعداد در قیمت واحد به دست می‌آید»، «تعداد روز را سیستم حساب کند»، «مالیات ۹ درصد مبلغ است»؛ null for any other sentence.</summary>
    private static Said? Sentence(string text, List<Token> tokens)
    {
        if (tokens.Count is < 2 or > Longest) return null;
        var at = tokens.SkipWhile(t => t.Word is "و" or "سپس" or "ضمنا" or "همچنین" or "البته" or "فیلد" or "مقدار" or "هم").ToList();
        // «سیستم مبلغ کل را حساب می‌کند»
        if (at.Count > 3 && (System.Contains(at[0].Word) || at[0].Word is "خود" && System.Contains(at[1].Word)) && at.FindIndex(t => t.Word is "را" or "رو") is > 1 and <= 7 and var ra)
        {
            var from = at[0].Word == "خود" ? 2 : 1;
            at = [.. at[from..(ra + 1)], at[0] with { Word = "سیستم" }, .. at[(ra + 1)..]];
        }
        var joint = -1;
        for (var i = 1; i < at.Count && (i <= 6 || i <= 20 && at.Take(i).Any(t => t.Word is "و" or "،" or ",")); i++)
            if (Joints.Contains(at[i].Word) || Itself.Contains(at[i].Word) || System.Contains(at[i].Word) || at[i].Word is "به" or "با" && i + 1 < at.Count && at[i + 1].Word is "صورت" or "طور" or "توجه" || at[i].Word is "بر" && i + 1 < at.Count && at[i + 1].Word is "اساس" or "مبنای" || at[i].Word is "خود" or "توسط"
                || Works.Contains(at[i].Word) && i + 1 < at.Count && Verbs.Contains(at[i + 1].Word) && !Works.Contains(at[i + 1].Word)
                || at[i].Word.All(char.IsDigit) && i + 1 < at.Count && at[i + 1].Word is "درصد" or "%")
            {
                // («الف و ب خودکار حساب می‌شوند»: several of them only where nothing else is said)
                if (at.Take(i).Any(t => t.Word is "و" or "،" or ",") && !(Itself.Contains(at[i].Word) || at[i].Word is "را" or "رو" or "بصورت" or "بطور" || at[i].Word == "به" && at[i + 1].Word is "صورت" or "طور")) return null;
                // («الف، ب، پ خودکار حساب شود»: the last of the list alone; «جمع حقوق و مزایا» is one)
                if (at.Take(i).Any(t => t.Word is "و" or "،" or ",") && !(at[i].Word is "را" or "رو" || at[^1].Word is "شوند" or "میشوند" or "بشوند" or "باشند" or "هستند" or "گردند" or "بشن" or "میشن" or "شن" || Total(Raw(text, at[..i])) && !at.Take(i).Any(t => t.Word is "،" or ","))) return null;
                joint = i;
                break;
            }
        if (joint < 1) return null;
        var named = at[..joint];
        while (named.Count > 1 && named[^1].Word is "هم" or "نیز") named.RemoveAt(named.Count - 1);
        if (named[0].Word is "در" or "به" or "از" or "با" or "بر" or "تا" or "پس" or "بعد" or "قبل" or "هر" || named.Any(t => Verbs.Contains(t.Word) && t.Word is not ("حساب" or "به" or "پر") || t.Word is "که" or "اگر" or "برای" or ":" or "(" || t.Word.All(char.IsDigit)) || named.All(t => t.Word is "این" or "ان" or "همه")) return null;
        var label = Raw(text, named);
        var (rest, itself, works) = Bare(at[joint..]);
        var says = rest.Any(t => t.Word is "=" or "برابر" or "مساوی" or "معادل") || at[^1].Word is "است" or "هست" or "باشد" or "باشه";
        while (rest.Count > 0)
        {
            var n = rest[0].Word is "=" or "برابر" or "مساوی" or "معادل" or "با" or "را" or "رو" or "باید" or "است" or "هم" or "نیز" or ":" or "براساس" ? 1 : rest[0].Word is "بر" && rest.Count > 1 && rest[1].Word is "اساس" or "مبنای" ? 2 : 0;
            if (rest[0].Word == "با" && rest.Count > 2 && rest[1].Word == "توجه") n = 3;
            if (rest[0].Word == "از" && rest.Count > 1) n = rest[1].Word is "روی" or "طریق" ? 2 : 1;
            if (n == 0) break;
            rest.RemoveRange(0, n);
        }
        if (rest.Count == 0) return (itself || works && Total(label) && at[^1].Word is "شود" or "بشود" or "میشود" or "شه" or "بشه" or "گردد") && (works || at[^1].Word is "است" or "باشد" or "باشه" or "شود" or "بشود" or "کند") ? new(label, null, [], null, Raw(text, tokens)) : null;
        // («… را وارد می‌کند، …»: something else is said first)
        if (rest.Any(t => t.Word is "می" or "کند" or "کنند" or "شود" or "میکند" or "میشود" or "را" or "رو" or "اگر" or "که")) return null;
        // («کارشناس مبلغ را محاسبه می‌کند»: somebody does it)
        if (at.Skip(joint).Any(t => t.Word is "را" or "رو") && !itself) return null;
        if ((works || says || itself) && Worked(text, rest) is { } said) return said with { Label = label, Text = Raw(text, tokens) };
        // «تعداد روز از روی تاریخ شروع و پایان محاسبه می‌شود»
        return works && (itself || at.Skip(joint).Any(t => t.Word is "از" or "اساس" or "توجه" or "براساس" or "مبنای")) && Each(text, rest) is { Count: > 0 } of && of.Count <= 6 ? new(label, null, [.. of.Select(o => ('+', o))], null, Raw(text, tokens)) : null;
    }

    /// <summary>«ضرب تعداد در قیمت واحد»، «تعداد × قیمت واحد»، «جمع الف و ب منهای پ»، «۹ درصد مبلغ» as what is done with what.</summary>
    private static Said? Worked(string text, List<Token> at)
    {
        string W(int k) => k >= 0 && k < at.Count ? at[k].Word : "";
        // «۹ درصد مبلغ»، «۹٪ از مبلغ»
        if (W(0).Length is > 0 and <= 4 && PersianAmount.TryParse(W(0), out var share) && W(1) is "درصد" or "%" && at.Count > 2) return new("", '%', [('+', Raw(text, at[(W(2) == "از" ? 3 : 2)..]))], share.Value, "");
        var signed = Signs(at);
        if (signed.Count == 0 || signed.Any(p => p.At.Count == 0)) return null;
        var parts = new List<(char Sign, string Words)>();
        var kind = 'x';
        foreach (var (sign, of) in signed)
        {
            // «ضرب تعداد در قیمت واحد»، «جمع الف و ب»: the name of what is done comes first
            if (Called(text, of) is not { } called) { if (of.Count > 7) return null; parts.Add((sign, Raw(text, of))); continue; }
            if (called.Kind == 'a' && signed.Count > 1 || sign is '*' or '/' && called.Of.Any(o => o.Sign is '+' or '-') && called.Of.Count > 1 || sign == '-' && called.Of.Count > 1) return null;
            kind = called.Kind ?? kind;
            parts.AddRange(called.Of.Select((o, n) => (n == 0 ? sign : o.Sign, o.Words)));
        }
        return signed.Count > 1 || Called(text, at) is not null ? new("", kind, parts, null, "") : null;
    }

    /// <summary>What stands between the signs («تعداد × قیمت واحد»، «ورودی منهای خروجی»، «مبلغ به‌علاوهٔ مالیات»), and the sign before each.</summary>
    private static List<(char Sign, List<Token> At)> Signs(List<Token> at)
    {
        string W(int k) => k >= 0 && k < at.Count ? at[k].Word : "";
        var parts = new List<(char Sign, List<Token> At)> { ('+', []) };
        for (var k = 0; k < at.Count; k++)
        {
            var (sign, n) = W(k) switch
            {
                "×" or "ضربدر" => ('*', 1), "ضرب" when W(k + 1) == "در" => ('*', 2), "÷" or "/" => ('/', 1), "تقسیم" or "بخش" when W(k + 1) is "بر" or "به" => ('/', 2),
                "+" or "بعلاوه" or "باضافه" => ('+', 1), "به" when W(k + 1) is "علاوه" or "اضافه" => ('+', W(k + 2) == "ی" ? 3 : 2), "-" or "منهای" => ('-', 1), _ => (' ', 0),
            };
            if (n == 0) { parts[^1].At.Add(at[k]); continue; }
            parts.Add((sign, []));
            k += n - 1;
        }
        return parts.Count <= 8 ? parts : [];
    }

    /// <summary>«ضرب تعداد در قیمت واحد»، «تقسیم مبلغ بر تعداد»، «کسر تخفیف از مبلغ»، «تفاضل ورودی و خروجی»، «جمع الف و ب»، «میانگین نمره‌ها».</summary>
    private static Said? Called(string text, List<Token> at)
    {
        var from = at.Count > 0 && at[0].Word == "حاصل" ? 1 : 0;
        if (from >= at.Count) return null;
        int Next(params string[] words) => at.FindIndex(Math.Min(at.Count, from + 2), t => words.Contains(t.Word)) is > 0 and var k && k + 1 < at.Count ? k : -1;
        Said Of(char sign, List<Token> a, List<Token> b) => new("", null, [('+', Raw(text, a)), (sign, Raw(text, b))], null, "");
        switch (at[from].Word)
        {
            case "حاصلضرب" or "ضرب" when Next("در", "و") is > 0 and var by: return Of('*', at[(from + 1)..by], at[(by + 1)..]);
            case "تقسیم" when Next("بر", "به") is > 0 and var over: return Of('/', at[(from + 1)..over], at[(over + 1)..]);
            case "کسر" or "تفریق" when Next("از") is > 0 and var less: return Of('-', at[(less + 1)..], at[(from + 1)..less]);
            case "تفاضل" or "تفاوت" or "اختلاف" or "فاصله" when Next("و", "از", "تا", "با") is > 0 and var apart: return Of('-', at[(from + 1)..apart], at[(apart + 1)..]);
            case "حاصلجمع" or "جمع" or "مجموع" when Each(text, at[(from + 1)..]) is { Count: > 0 } all: return new("", null, [.. all.Select(o => ('+', o))], null, "");
            case "میانگین" or "معدل" when Each(text, at[(from + 1)..]) is { Count: > 0 } all: return new("", 'a', [.. all.Select(o => ('+', o))], null, "");
            default: return null;
        }
    }

    private static List<string> Each(string text, List<Token> at)
    {
        var parts = new List<List<Token>> { new() };
        foreach (var t in at)
            if (t.Word is "و" or "،" or "," or "+" or "با" or "تا") parts.Add([]);
            else parts[^1].Add(t);
        return [.. parts.Where(p => p.Count > 0).Select(p => Raw(text, p)).Where(p => p.Length > 0)];
    }

    // ================================================================== over labels

    /// <summary>Information in the order it is entered, with its type.</summary>
    /// <param name="At">Which of them is entered when.</param>
    public sealed record Entered(SaidLabel Label, string Type, int At)
    {
        public string[] Words { get; } = ComposerText.Words(Label.Label).Select(Lexicon.Read).ToArray();
        public bool Number => LabelTypes.Counted(Type);
        public bool Money => Type == "currency";
        public bool Date => Type is "date" or "datetime";
    }

    /// <summary>The information some words name: whole, else the only one that has them all.</summary>
    public static Entered? Named(string said, IReadOnlyList<Entered> all)
    {
        var words = Telling(ComposerText.Words(said).Select(Lexicon.Read));
        if (words.Count == 0) return null;
        bool Same(Entered e) => Telling(e.Words) is var l && l.Count == words.Count && l.Zip(words).All(x => ProcessText.SameWord(x.First, x.Second));
        return all.FirstOrDefault(Same) ?? (all.Where(e => words.All(w => e.Words.Any(x => ProcessText.SameWord(x, w)))).ToList() is [var one] ? one : null);
    }

    private static List<string> Telling(IEnumerable<string> words) => words.ToList() is var all && all.Where(w => !Lexicon.Filler.Contains(w) && w is not ("این" or "ان" or "ها" or "های" or "هر")).ToList() is { Count: > 0 } telling ? telling : all;

    /// <summary>The formula of what was said, over the labels there are; null, and why, when it cannot be one.</summary>
    public static (string? Formula, List<Entered> Of, string? Why) Make(Said said, string label, IReadOnlyList<Entered> all)
    {
        const string Unsaid = "شرح نمی‌گوید از چه حساب می‌شود";
        var others = all.Where(e => !PlanParser.SameLabel(e.Label.Label, label)).ToList();
        if (said.Kind is null)
        {
            // «از روی تاریخ شروع و پایان»: those it names, else what it can be of
            var days = others.Where(e => e.Date).ToList();
            var named = said.Of.Select(x => Named(x.Words, others) ?? (days.Count == 2 && ComposerText.Words(x.Words).Select(Lexicon.Read).FirstOrDefault(w => Starts.Contains(w) || Ends.Contains(w)) is { } side ? days.FirstOrDefault(d => d.Words.Any(w => Starts.Contains(side) ? Starts.Contains(w) : Ends.Contains(w))) : null)).OfType<Entered>().Distinct().ToList();
            var (formula, of) = Derive(label, named.Count >= 2 ? named : others);
            // («جمع حقوق و مزایا خودکار باشد»: of every amount there is)
            if (formula is null && named.Count >= 2 && named.All(x => x.Number)) (formula, of) = Sum(named);
            if (formula is null && named.Count == 0 && Totals.Contains(ComposerText.Words(label).Select(Lexicon.Read).FirstOrDefault() ?? "")) (formula, of) = Sum(Several("", others));
            return (formula, of, formula is null ? Unsaid : null);
        }
        var parts = new List<(char Sign, string Text, Entered? Of)>();
        foreach (var (sign, words) in said.Of)
            if (Named(words, others) is { } e) parts.Add((sign, $"[{e.Label.Label}]", e));
            else if (PersianAmount.TryParse(words, out var n)) parts.Add((sign, n.Value.ToString(CultureInfo.InvariantCulture), null));
            // «جمع دو مبلغ بالا»، «مجموع امتیازها»: more than one by one name
            else if ((said.Kind == 'a' || sign == '+' && said.Of.Count == 1) && Several(words, others) is { Count: >= 2 } several) parts.AddRange(several.Select(s => ('+', $"[{s.Label.Label}]", (Entered?)s)));
            else return (null, [], $"«{words}» در فرم نیست");
        var from = parts.Select(p => p.Of).OfType<Entered>().Distinct().ToList();
        if (from.Count == 0) return (null, [], Unsaid);
        if (said.Kind == '%') return ($"{parts[0].Text} * {said.Share!.Value.ToString(CultureInfo.InvariantCulture)} / 100", from, null);
        if (parts.Count == 1) return (null, [], Unsaid);
        if (parts is [_, { Sign: '-' }] && from.Count == 2 && from.All(x => x.Date)) return (Days(from, label), from, null);
        if (from.FirstOrDefault(x => x.Date) is { } day) return (null, [], $"«{day.Label.Label}» عدد نیست");
        var made = parts[0].Text + string.Concat(parts.Skip(1).Select(p => $" {(said.Kind == 'a' ? '+' : p.Sign)} {p.Text}"));
        return (said.Kind == 'a' ? $"({made}) / {parts.Count}" : made, from, null);
    }

    private static readonly HashSet<string> Starts = Lexicon.Set("شروع اغاز ابتدا رفت اعزام ورود"), Ends = Lexicon.Set("پایان اتمام انتها خاتمه برگشت بازگشت خروج");
    private static readonly HashSet<string> Totals = Lexicon.Set("جمع مجموع سرجمع"), Means = Lexicon.Set("میانگین معدل متوسط");

    /// <summary>«تاریخ پایان مرخصی» is the end of what «تاریخ شروع مرخصی» begins: whether a label is that beginning; null for a label that ends nothing.</summary>
    public static Func<string, bool>? Begins(string label)
    {
        static List<string>? But(string of, HashSet<string> side) => ComposerText.Words(of).Select(Lexicon.Read).ToList() is var w && w.Count(side.Contains) == 1 ? [.. w.Where(x => !side.Contains(x))] : null;
        return But(label, Ends) is { } ends ? other => But(other, Starts) is { } begins && begins.SequenceEqual(ends) : null;
    }

    /// <summary>«اگر بیشتر از ده روز شد» where the first and the last day are entered and nobody enters how many they are: the days between them, and the date that
    /// ends them; null where there is no such pair, or more than one.</summary>
    public static (string Formula, string First, string Last)? OfDates(string label, IReadOnlyList<SaidLabel> labels)
    {
        var words = ComposerText.Words(label).Select(Lexicon.Read).ToArray();
        if (words.Length is 0 or > 4 || !(words[0] is "مدت" or "طول" || words[0] is "تعداد" or "میزان" && words.Length > 1 && words[1] is "روز" or "روزها" or "روزهای") || words.Any(Totals.Contains)) return null;
        var dates = labels.Select((l, at) => new Entered(l, ReadingForms.Field(l, "start").Type, at)).Where(e => e.Date).ToList();
        if (dates.Where(d => d.Words.Any(Starts.Contains)).ToList() is not [var first] || dates.Where(d => d.Words.Any(Ends.Contains)).ToList() is not [var last] || first == last) return null;
        return (Days([first, last], label), first.Label.Label, last.Label.Label);
    }

    /// <summary>«اگر بیشتر از ۴ ساعت بود» where «ساعت شروع» and «ساعت پایان» are entered: the hours from one to the other; null where there is no such pair.</summary>
    public static (string Formula, string First, string Last)? OfTimes(string label, IReadOnlyList<SaidLabel> labels)
    {
        var words = ComposerText.Words(label).Select(Lexicon.Read).ToArray();
        if (words.Length is 0 or > 4 || !(words[0] is "مدت" or "طول" || words[0] is "تعداد" or "میزان" && words.Length > 1 && words[1] is "ساعت" or "ساعات" or "ساعتها") || words.Any(Totals.Contains)) return null;
        var times = labels.Select((l, at) => new Entered(l, ReadingForms.Field(l, "start").Type, at)).Where(e => e.Type == "time").ToList();
        if (times.Where(d => d.Words.Any(Starts.Contains)).ToList() is not [var first] || times.Where(d => d.Words.Any(Ends.Contains)).ToList() is not [var last] || first == last) return null;
        return ($"[{last.Label.Label}] - [{first.Label.Label}]", first.Label.Label, last.Label.Label);
    }

    private static readonly HashSet<string> Old = Lexicon.Set("فعلی قبلی قدیم قدیمی جاری پیشین سابق پایه اولیه کنونی"), New = Lexicon.Set("جدید پیشنهادی درخواستی توافقی توافق نهایی تازه آتی");

    /// <summary>«اگر افزایش اجاره بیش از ۲۵ درصد باشد» where «اجاره فعلی» and «اجاره پیشنهادی» are entered and nobody enters by how much they differ: the
    /// difference, in hundredths of the first where a percentage is meant; null where there is no such pair, or more than one.</summary>
    public static (string Formula, string First, string Last)? OfChange(string label, IReadOnlyList<SaidLabel> labels)
    {
        var words = ComposerText.Words(label).Select(Lexicon.Read).ToList();
        var falls = words.Contains("کاهش");
        if (!falls && !words.Any(w => w is "افزایش" or "رشد" or "تغییر" or "اختلاف" or "تفاوت")) return null;
        var about = words.Where(w => w is not ("درصد" or "میزان" or "مقدار" or "مبلغ" or "افزایش" or "کاهش" or "رشد" or "تغییر" or "اختلاف" or "تفاوت" or "نرخ" or "دو") && !Lexicon.Filler.Contains(w) && !Old.Contains(w) && !New.Contains(w)).ToList();
        if (about.Count is 0 or > 3) return null;
        var numbers = labels.Select((l, at) => new Entered(l, ReadingForms.Field(l, "start").Type, at)).Where(e => e.Number && about.All(w => e.Words.Any(x => ProcessText.SameWord(x, w)))).ToList();
        if (numbers.Where(e => e.Words.Any(Old.Contains)).ToList() is not [var was] || numbers.Where(e => e.Words.Any(New.Contains)).ToList() is not [var now] || was == now) return null;
        var (more, less) = falls ? (was, now) : (now, was);
        var by = $"[{more.Label.Label}] - [{less.Label.Label}]";
        return (words.Contains("درصد") ? $"({by}) / [{was.Label.Label}] * 100" : by, was.Label.Label, now.Label.Label);
    }

    /// <summary>The days from the earlier of two dates to the later, both counted (nights are one fewer).</summary>
    private static string Days(List<Entered> two, string label)
    {
        var last = two.FirstOrDefault(d => d.Words.Any(Ends.Contains)) ?? two.First(d => d != (two.FirstOrDefault(x => x.Words.Any(Starts.Contains)) ?? two[0]));
        var first = two.First(d => d != last);
        return $"[{last.Label.Label}] - [{first.Label.Label}]" + (ComposerText.Words(label).Any(w => w is "شب" or "شبها" or "فاصله" or "اختلاف" or "تاخیر") ? "" : " + 1");
    }

    /// <summary>More than one number by one name («امتیازها»، «دو مبلغ بالا»، «هزینه‌ها»).</summary>
    private static List<Entered> Several(string said, IReadOnlyList<Entered> all)
    {
        var words = Telling(ComposerText.Words(said).Select(Lexicon.Read)).Where(w => w is not ("دو" or "سه" or "چهار" or "بالا" or "فوق" or "قبلی" or "همه" or "تمام" or "کل" or "مورد" or "بالایی" or "ردیف" or "موارد" or "اقلام")).ToList();
        // (a mark by its other name)
        if (words is ["نمره" or "نمرات" or "امتیاز" or "امتیازات" or "نمرهها" or "امتیازها"]) return [.. all.Where(e => e.Number && !e.Money && e.Words.Any(w => w is "نمره" or "نمرات" or "امتیاز" or "امتیازات") && !e.Words.Any(w => Totals.Contains(w) || Means.Contains(w)))];
        if (words.Count == 0) return [.. all.Where(e => e.Money && !e.Words.Any(w => Totals.Contains(w) || w is "هر" or "واحد"))];
        return [.. all.Where(e => e.Number && e.Words.Length > 0 && !e.Words.Any(w => Totals.Contains(w) || w is "هر" or "واحد") && (words.All(w => e.Words.Any(x => ProcessText.SameWord(x, w))) || Telling(e.Words).All(x => words.Any(w => ProcessText.SameWord(x, w)))
            // («مبالغ» are the amounts of money)
            || words is ["مبلغ" or "مبالغ" or "هزینه" or "هزینهها"] && e.Money))];
    }

    private static (string? Formula, List<Entered> Of) Sum(List<Entered> of) => of.Count < 2 ? (null, []) : (string.Join(" + ", of.Select(e => $"[{e.Label.Label}]")), of);

    /// <summary>What a number can be worked out from, by its name: days from two dates, a total from the count and the price of one, or from several numbers
    /// that share its words, an average from several marks.</summary>
    public static (string? Formula, List<Entered> Of) Derive(string label, IReadOnlyList<Entered> all)
    {
        var words = ComposerText.Words(label).Select(Lexicon.Read).ToArray();
        if (words.Length == 0) return (null, []);
        var own = Totals.Contains(words[0]) || Means.Contains(words[0]) ? words.Skip(1).ToList() : [.. words];
        if (words.Any(w => w is "روز" or "روزها" or "روزهای" or "ایام" or "شب" or "شبها" or "مدت" or "طول") && !words.Any(Totals.Contains) && all.Where(e => e.Date).ToList() is { Count: >= 2 } dates)
        {
            var first = dates.Where(d => d.Words.Any(Starts.Contains)).ToList();
            var last = dates.Where(d => d.Words.Any(Ends.Contains)).ToList();
            var two = first is [var a] && last is [var b] ? [a, b] : dates.Count == 2 ? dates : null;
            return two is null ? (null, []) : (Days(two, label), two);
        }
        // («اگر میانگین زیر ۳ بود»: of all the marks)
        if (Means.Contains(words[0]) && Several(own.Count == 0 ? "امتیاز" : string.Join(' ', own), all) is { Count: >= 2 } marks) return ($"({string.Join(" + ", marks.Select(e => $"[{e.Label.Label}]"))}) / {marks.Count}", marks);
        var whole = words.Contains("کل") || words.Any(Totals.Contains) || words.Contains("نهایی");
        if (!whole) return (null, []);
        // «تعداد، قیمت واحد و مبلغ کل»: how many, times the price of one
        var counts = all.Where(e => e.Number && !e.Money && e.Words[0] is "تعداد" or "مقدار" or "متراژ" or "وزن" or "حجم").ToList();
        var prices = all.Where(e => e.Money && (e.Words.Any(w => w is "واحد" or "فی" or "هر" or "نرخ") || e.Words is ["قیمت"])).ToList();
        var rest = own.Where(w => w is not ("کل" or "نهایی" or "مبلغ" or "مبالغ" or "قیمت" or "بهای" or "بها" or "ها" or "های" or "ی" or "تمام" or "همه")).ToList();
        if (rest.Count == 0 && counts is [var count] && prices is [var price]) return ($"[{count.Label.Label}] * [{price.Label.Label}]", [count, price]);
        var several = Several(rest.Count == 0 ? "مبلغ" : string.Join(' ', rest), all).Where(e => !e.Words.Contains("کل")).ToList();
        // (amounts and counts are not added together)
        return several.Any(e => e.Money) && several.Any(e => !e.Money) ? (null, []) : Sum(several);
    }

    /// <summary>
    /// The labels with what is worked out among them: what the text says is (<paramref name="said"/>), a total named beside its parts («هزینه بلیت، هزینه
    /// هتل و جمع کل را وارد می‌کند») and one the text only compares («اگر مجموع امتیاز بالای ۷۰ باشد»). Each stands where the last of its parts is entered.
    /// </summary>
    /// <param name="groups">The labels of each who enters some, in order; changed.</param>
    /// <param name="compared">Totals the text compares, by its words.</param>
    /// <param name="cannot">Told of what cannot be worked out: what was said, its name, why, and whether it is entered then.</param>
    /// <param name="totalled">Told of a total the text does not say is worked out.</param>
    public static void Apply(IReadOnlyList<Said> said, IReadOnlyList<List<SaidLabel>> groups, IEnumerable<string> compared, Action<Said, string, string, bool>? cannot = null, Action<string>? totalled = null)
    {
        List<Entered> All() => [.. groups.SelectMany((g, at) => g.Select(l => new Entered(l, ReadingForms.Field(l, "start").Type, at)))];
        void Put(string label, SaidLabel? old, string formula, List<Entered> of)
        {
            var one = (old ?? new SaidLabel(label, [], null, false, -1, -1)) with { Formula = formula, Optional = false, Must = false, Min = null, Max = null, Given = null };
            // (a number, whatever its name)
            // (money by money is no money: «نسبت وام به درآمد»)
            var ratio = of.Any(e => e.Money && formula.Contains($"/ [{e.Label.Label}]", StringComparison.Ordinal));
            if (!LabelTypes.Counted(ReadingForms.Field(one, "start").Type)) one = one with { Kind = of.Any(e => e.Money) && !ratio ? "currency" : "number", Options = [], YesNo = false, List = null };
            if (old is null && !ratio && of.Any(e => e.Money) && LabelTypes.Of(label) is not "currency") one = one with { Kind = "currency" };
            var to = groups[of.Max(e => e.At)];
            if (old is not null && to.IndexOf(old) is >= 0 and var i) { to[i] = one; return; }
            foreach (var g in groups) if (old is not null) g.Remove(old);
            to.Add(one);
        }
        // (a total of what a table holds: its column added up — of what each row comes to where it holds how many and the price of one)
        (string Formula, List<Entered> Of)? OfTable(string label)
        {
            if (Added(label, [.. groups.SelectMany((g, at) => g.Where(l => l.Columns is { Count: > 0 }).Select(l => (Table: l, At: at)))]) is not { } sum) return null;
            if (sum.Row is { } row)
                foreach (var g in groups)
                    for (var i = 0; i < g.Count; i++)
                        if (g[i].Columns is { } columns && g[i].Label == sum.Table.Label && !columns.Any(c => c.Label == row.Label)) g[i] = g[i] with { Columns = [.. columns, row] };
            var one = new SaidLabel($"{sum.Table.Label} {PlanField.OfTable} {sum.Column}", [], null, false, sum.Table.From, sum.Table.To);
            return ($"[{one.Label}]", [new Entered(one, sum.Money ? "currency" : "number", sum.At)]);
        }
        foreach (var s in said)
        {
            // («مبلغ هر ردیف = تعداد × قیمت واحد»: over the columns of one table)
            if (s.Kind == 'x' && s.Of.Count > 1 && Row(s, groups)) continue;
            var all = All();
            // (the brackets stand after the last words before them)
            var words = ComposerText.Words(s.Label);
            var old = Enumerable.Range(0, words.Length).Select(k => string.Join(' ', words[k..])).Select(w => all.FirstOrDefault(e => PlanParser.SameLabel(e.Label.Label, w))).FirstOrDefault(e => e is not null) ?? (s.Kind is null ? Named(s.Label, all) : null);
            // («… (تعداد × قیمت واحد) خودکار حساب می‌شود»: said already)
            if (s.Kind is null && old?.Label.Formula is not null) continue;
            var name = old?.Label.Label ?? s.Label;
            var (formula, of, why) = Make(s, name, all);
            if (formula is null && s.Of.Count <= 1 && OfTable(s.Of.Count == 1 ? $"جمع {s.Of[0].Words}" : name) is { } rows) (formula, of) = (rows.Formula, rows.Of);
            // («موجودی اول دوره + ورودی − خروجی»: what is added up is a number, whatever its name)
            if (formula is not null)
                foreach (var e in of.Where(e => !e.Number && !e.Date))
                    if (groups[e.At].IndexOf(e.Label) is >= 0 and var i) groups[e.At][i] = e.Label with { Kind = of.Any(x => x.Money) ? "currency" : "number", Options = [], YesNo = false };
            if (formula is null) cannot?.Invoke(s, name, why ?? "شرح نمی‌گوید از چه حساب می‌شود", old is not null);
            else Put(name, old?.Label, formula, of);
        }
        // («اقلام (نام کالا، تعداد، قیمت واحد، مبلغ کل)»: what each row comes to)
        foreach (var g in groups)
            for (var i = 0; i < g.Count; i++)
                if (g[i].Columns is { } columns && columns.FirstOrDefault(c => c.Formula is null && Total(c.Label)) is { } comes
                    && Derive(comes.Label, [.. columns.Where(c => c != comes).Select((c, at) => new Entered(c, ReadingForms.Field(c, "start").Type, at))]) is { Formula: { } made } && made.Contains('*'))
                {
                    g[i] = g[i] with { Columns = [.. columns.Select(c => c == comes ? c with { Formula = made, Kind = "currency", Must = false, Optional = false, Min = null, Max = null } : c)] };
                    totalled?.Invoke(comes.Label);
                }
        foreach (var total in All().Where(e => e.Label.Formula is null && e.Number && Total(e.Label.Label)).ToList())
        {
            // (whoever enters it after others gave its parts was asked to: it stays theirs)
            var (formula, of) = Derive(total.Label.Label, [.. All().Where(e => e.At <= total.At && e.Label != total.Label)]);
            if (formula is null && OfTable(total.Label.Label) is { } rows) (formula, of) = (rows.Formula, rows.Of);
            if (formula is null || of.Max(e => e.At) != total.At) continue;
            Put(total.Label.Label, total.Label, formula, of);
            totalled?.Invoke(total.Label.Label);
        }
        foreach (var label in compared.DistinctBy(ComposerText.Norm))
        {
            var all = All();
            if (!Total(label) || all.Any(e => Total(e.Label.Label) && Telling(ComposerText.Words(label).Select(Lexicon.Read)).All(w => e.Words.Any(x => ProcessText.SameWord(x, w))))) continue;
            var (formula, of) = Derive(label, all);
            if (formula is null && OfTable(label) is { } rows) (formula, of) = (rows.Formula, rows.Of);
            if (formula is not null) Put(label, null, formula, of);
        }
    }

    /// <summary>What each row of a table comes to, where it holds how many and the price of one.</summary>
    private const string OfRow = "مبلغ ردیف";

    /// <summary>
    /// The column a total adds up («جمع کل هزینه‌ها» of «جدول هزینه‌ها (تاریخ، شرح، مبلغ)»، «جمع قیمت قطعات» of «قطعات (نام، تعداد، قیمت)»), and the column to be made for it where
    /// each row comes to how many times the price of one; null where no table, or more than one, can be meant.
    /// </summary>
    private static (SaidLabel Table, int At, string Column, bool Money, SaidLabel? Row)? Added(string label, IReadOnlyList<(SaidLabel Table, int At)> tables)
    {
        static bool Same(string a, string b) => ProcessText.SameWord(a, b) || ProcessText.SameWord(Lexicon.Singular(a), Lexicon.Singular(b));
        static string[] Of(string l) => [.. ComposerText.Words(l).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w) && w is not ("جدول" or "جدولی" or "فهرست" or "لیست" or "ریز" or "ها" or "های" or "ی"))];
        var words = Of(label).Where(w => !Totals.Contains(w) && w is not ("کل" or "نهایی" or "تمام" or "همه" or "این" or "ان")).ToList();
        var found = new List<(SaidLabel Table, int At, string Column, bool Money, SaidLabel? Row)>();
        foreach (var (table, at) in tables.DistinctBy(t => t.Table.Label))
        {
            var its = Of(table.Label);
            var columns = table.Columns!.Select(c => (Said: c, Words: Of(c.Label), Field: ReadingForms.Field(c, "start"))).Where(c => LabelTypes.Counted(c.Field.Type)).ToList();
            var counts = columns.Where(c => c.Field.Type != "currency" && c.Field.Type != "percent" && c.Words.Length > 0 && c.Words[0] is "تعداد" or "مقدار" or "متراژ" or "وزن" or "حجم").ToList();
            var money = columns.Where(c => c.Field.Type == "currency").ToList();
            // the words name the table, a column of it, or both; «مبلغ»، «هزینه» are any money
            var named = columns.Where(c => words.Any(w => c.Words.Any(x => Same(x, w)))).ToList();
            if (!words.All(w => its.Any(x => Same(x, w)) || named.Any(c => c.Words.Any(x => Same(x, w))) || money.Count > 0 && w is "مبلغ" or "مبالغ" or "هزینه" or "قیمت" or "ریالی")) continue;
            var priced = counts.Count == 1 ? money.Where(c => c.Words.Any(w => w is "واحد" or "فی" or "نرخ") || c.Words is ["قیمت", ..] or ["بها", ..] or ["بهای", ..]).ToList() : [];
            // («مبلغ کل» of each row is there already)
            var whole = money.Where(c => !priced.Contains(c)).ToList();
            var one = named.Count == 1 && !priced.Contains(named[0]) ? named[0] : whole.Count == 1 && (named.Count == 0 || named.All(money.Contains)) ? whole[0] : default;
            if (one.Said is not null) found.Add((table, at, one.Said.Label, one.Field.Type == "currency", null));
            else if (priced.Count == 1 && whole.Count == 0)
                found.Add((table, at, OfRow, true, new SaidLabel(OfRow, [], null, false, -1, -1, Kind: "currency", Formula: $"[{counts[0].Said.Label}] * [{priced[0].Said.Label}]")));
            else if (money.Count == 1) found.Add((table, at, money[0].Said.Label, true, null));
            else if (money.Count == 0 && counts.Count == 1 && columns.Count == 1) found.Add((table, at, counts[0].Said.Label, false, null));
        }
        return found is [var only] ? only : null;
    }

    /// <summary>«مبلغ هر ردیف از ضرب تعداد در قیمت واحد به دست می‌آید» where these are columns of one table: a column worked out so; false when they are not.</summary>
    private static bool Row(Said s, IReadOnlyList<List<SaidLabel>> groups)
    {
        foreach (var g in groups)
            for (var i = 0; i < g.Count; i++)
            {
                if (g[i].Columns is not { Count: > 1 } columns) continue;
                var all = columns.Select((c, at) => new Entered(c, ReadingForms.Field(c, "start").Type, at)).ToList();
                var of = s.Of.Select(o => Named(o.Words, all)).ToList();
                if (of.Any(e => e is null || !e.Number)) continue;
                var name = ComposerText.Words(s.Label).Where(w => w is not ("هر" or "ردیف" or "سطر" or "قلم" or "کالا" or "مورد")).ToList() is { Count: > 0 } said && columns.FirstOrDefault(c => PlanParser.SameLabel(c.Label, string.Join(' ', said))) is { } there ? there.Label
                    : columns.FirstOrDefault(c => PlanParser.SameLabel(c.Label, s.Label))?.Label ?? (ComposerText.Words(s.Label).Any(w => w is "ردیف" or "سطر" or "قلم" or "هر") ? OfRow : s.Label);
                var formula = string.Concat(of.Select((e, n) => (n == 0 ? "" : $" {s.Of[n].Sign} ") + $"[{e!.Label.Label}]"));
                var made = new SaidLabel(name, [], null, false, -1, -1, Kind: of.Any(e => e!.Money) ? "currency" : "number", Formula: formula);
                g[i] = g[i] with { Columns = columns.Any(c => c.Label == name) ? [.. columns.Select(c => c.Label == name ? made : c)] : [.. columns, made] };
                return true;
            }
        return false;
    }

    /// <summary>A total by its own name, which a text that names its parts too means to be worked out («جمع کل»، «مجموع امتیاز»، «مبلغ کل»).</summary>
    public static bool Total(string label) => ComposerText.Words(label).Select(Lexicon.Read).ToArray() is { Length: > 0 } w && (Totals.Contains(w[0]) || Means.Contains(w[0]) || w is ["مبلغ" or "قیمت" or "هزینه" or "بهای" or "بها", "کل"]);
}
