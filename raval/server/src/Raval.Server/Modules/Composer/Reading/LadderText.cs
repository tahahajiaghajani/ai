using System.Text;
using System.Text.RegularExpressions;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Who approves how much, said as a ladder — «تا ۵۰ میلیون تومان را رئیس شعبه تأیید می‌کند، تا ۲۰۰ میلیون تومان را مدیر مالی و بالاتر از آن را
/// کمیته اعتباری», a list of amounts with someone beside each — written out, every rung a sentence with its whole condition: «اگر
/// مبالغ بیشتر از ۵۰ میلیون تومان و تا ۲۰۰ میلیون تومان باشد، مدیر مالی تأیید می‌کند.» A rung says only what the others do not: its verb, its
/// currency and where the one below it ended are taken from them. «… مدیر مالی هم …» comes on top of the rungs before it. A
/// ladder with a rung nobody can be told for stays as it is.
/// </summary>
internal sealed partial class LadderText
{
    private enum Side { UpTo, Below, Over, From, Between, OverThat, BelowThat, Rest }

    private sealed record Amount(string Said, decimal Value, bool Scaled, string? Currency, bool Time, int Next);

    private sealed class Rung
    {
        public Side Side { get; init; }
        /// <summary>The words of the range itself.</summary>
        public int From { get; init; }
        public int To { get; init; }
        public Amount? A { get; set; }
        public Amount? B { get; set; }
        /// <summary>The words of the whole rung: from, and up to but without.</summary>
        public int Start { get; set; }
        public int End { get; set; }
        public List<SaidActor> Who { get; } = [];
        public string? Act { get; set; }
        /// <summary>What they write down there.</summary>
        public string? Writes { get; set; }
        /// <summary>«بیشتر از ۵ تا ۲۰»: without the first.</summary>
        public bool Above { get; init; }
        /// <summary>«… هم»: besides those of the rungs below.</summary>
        public bool Also { get; set; }
        /// <summary>«بالای ۸۰ ساعت مجاز نیست»: nobody's, refused.</summary>
        public bool Refused { get; set; }
        /// <summary>«کمتر از ۵۰۰ هزار تومان نیاز به تأیید ندارد»: nobody's, and nothing is done.</summary>
        public bool Free { get; set; }
        public string? What { get; set; }
        /// <summary>How long it may take («ظرف سه روز»).</summary>
        public string? Within { get; set; }
        public Amount? Low { get; set; }
        public bool LowIn { get; set; }
        public Amount? High { get; set; }
        public bool HighIn { get; set; }
    }

    private static readonly string[][] UpTo = Lexicon.Phrases("تا سقف", "تا مبلغ", "تا حد", "تا حداکثر", "حداکثر تا", "تا سقف مبلغ", "حداکثر", "تا");
    private static readonly string[][] AtLeast = Lexicon.Phrases("حداقل", "دست کم", "از");
    private static readonly string[][] Rest = Lexicon.Phrases("بقیه", "مابقی", "باقی", "سایر موارد", "بقیه موارد", "بقیه مبالغ", "سایر مبالغ", "در غیر این صورت", "در غیر اینصورت", "وگرنه", "بقیه درخواست ها", "بقیه را");
    private static readonly HashSet<string> Currencies = Lexicon.Set("تومان تومن ریال");
    private static readonly HashSet<string> Scales = Lexicon.Set("هزار میلیون ملیون میلیارد ملیارد تریلیون");
    private static readonly HashSet<string> Times = Lexicon.Set("روز ساعت هفته ماه سال دقیقه");
    private static readonly HashSet<string> Money = Lexicon.Set("مبلغ هزینه قیمت ارزش برآورد بها بهای درآمد مانده بدهی خسارت وجه فاکتور حقوق پاداش اعتبار کسری مغایرت غرامت کارمزد");
    /// <summary>Words of a rung that say neither whose it is nor what is done.</summary>
    private static readonly HashSet<string> Wrapping = Lexicon.Set("""
        برای اگر اگه چنانچه درصورتیکه صورتی صورت که در فقط تنها را رو با به بر عهده و هم نیز باید باشد باشه بود باشند است شود می کافی لازم الزامی کفایت کند کنند ان این انها همین یعنی مورد موارد مبالغ درخواست درخواستهای درخواستها ها های هایی ای ی
        توسط یا امضای صلاحیت اختیار اختیارات حد سقف مسوول مسوولیت شخص خود نفر دارد دارند جزو حدود مجاز بررسی موظف
        """);

    private readonly ProcessText _text;
    private readonly ActorReader _who;

    private LadderText(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        _text = new ProcessText(text);
        _who = new ActorReader(_text, names) { Opening = false };
    }

    /// <summary>The text with its ladders written out; null when it has none.</summary>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names)
    {
        if (!text.Any(char.IsDigit) && !ComposerText.Words(text).Any(Scales.Contains)) return null;
        return new LadderText(text, names).Written();
    }

    private string W(int i) => _text.Word(i);
    private bool Breaks(int i) => i < _text.Tokens.Count && (_text.Tokens[i].Comma || _text.Tokens[i].Colon || _text.Tokens[i].Line || _text.Tokens[i].Before.AsSpan().IndexOfAny("؛;|–—•") >= 0 || W(i) == "و");

    private string? Written()
    {
        var source = _text.Source;
        var sentences = Sentences();
        var made = new StringBuilder();
        var done = 0;
        for (var s = 0; s < sentences.Count; s++)
        {
            var rungs = Ranges(sentences[s]);
            if (rungs.Count == 0 || Frees(sentences[s], true)) continue;
            // the lines, or the sentences, after it that go on with it
            // («… نیازی به تأیید ندارد», told after them: it frees those who approve before them too, so it is no rung; one that names whose is never one)
            var last = s;
            var approved = Enumerable.Range(0, sentences[s].From).Any(i => Lexicon.Approve.Contains(W(i)));
            while (last + 1 < sentences.Count && !Frees(sentences[last + 1], !approved) && _text.Starts(sentences[last + 1].From, Lexicon.Next) == 0 && Ranges(sentences[last + 1]) is { Count: > 0 } more && (Short(sentences[last + 1]) || more[0].Side is Side.OverThat or Side.BelowThat or Side.Rest)) { rungs.AddRange(more); last++; }
            if (rungs.Count < 2 || !rungs.Any(r => r.A is not null) || Plain(sentences, s, last, rungs)) continue;
            var (from, to) = (sentences[s].From, sentences[last].To);
            // (the number of its line stays)
            while (from + 1 < rungs[0].From && _text.Tokens[from].Number && _text.Tokens[from + 1].Before.AsSpan().IndexOfAny(".)-–:") >= 0) from++;
            if (!Split(rungs, from, to) || Said(rungs) || !Bound(rungs) || Allowed(rungs)) continue;
            // («تصویب به همین مبلغ پیشنهادی بستگی دارد: …»: which amount)
            if (rungs.All(r => r.What is null) && Enumerable.Range(from, rungs[0].Start - from).FirstOrDefault(i => W(i) is "مبلغ" or "هزینه" or "قیمت" or "ارزش" or "بها" or "وام" or "خسارت" or "جریمه", -1) is >= 0 and var about
                && Enumerable.Range(about + 1, 4).TakeWhile(i => i < rungs[0].Start && !_text.Tokens[i].Comma && !_text.Tokens[i].Colon && !Wrapping.Contains(W(i)) && !Lexicon.Finite.Contains(W(i)) && !Lexicon.JoinedVerb(W(i)) && W(i) is not ("بستگی" or "وابسته" or "بسته" or "به" or "با" or "و" or "را" or "که" or "از" or "مشخص" or "تعیین" or "فرق" or "می")).ToList() is var goes)
                rungs[0].What = _text.Raw(about, goes.Count > 0 ? goes[^1] : about);
            if (Sentence(rungs) is not { } written) continue;
            var start = rungs[0].Start;
            // «بر اساس مبلغ:»، «سطح تأیید به این شکل است:»: only opens the ladder
            // («سپس اگر …»: what comes after what was said, not another case of it)
            var next = _text.Starts(from, Lexicon.Next) is > 0 and var lead ? _text.Raw(from, from + lead - 1) + " " : "";
            var before = Enumerable.Range(from, start - from).ToList();
            if (before.Count <= 12 && !before.Any(i => Lexicon.Finite.Contains(W(i)) && W(i) is not ("است" or "شود" or "باشد" or "دارد" or "میشود")) && _who.All(Clause(before), labelled: true).Count == 0)
            {
                start = from;
                if (s > 0 && Heading(sentences[s - 1], from)) start = sentences[s - 1].From;
            }
            var head = source.AsSpan(done, Math.Max(0, _text.Tokens[start].Start - done));
            // («۴- مبلغ تا …»: the number of its line stays one)
            made.Append(start > 0 && Numbering(start - 1) ? head.TrimEnd() : head.TrimEnd(" ،؛:-–•و\n")).Append(start > from ? ". " : made.Length > 0 || done > 0 || start > 0 ? " " : "").Append(start > from ? "" : next).Append(written);
            var end = rungs[^1].End;
            done = end >= _text.Tokens.Count ? source.Length : _text.Tokens[end].Start;
            // «… و نتیجه …»: what goes on after the ladder
            if (end < to && W(end) == "و") done = end + 1 < _text.Tokens.Count ? _text.Tokens[end + 1].Start : source.Length;
            made.Append(end < _text.Tokens.Count && end == to && _text.Tokens[end].Line ? '\n' : ' ');
            s = last;
        }
        return made.Length == 0 ? null : made.Append(source.AsSpan(done)).ToString().Trim();
    }

    private static Clause Clause(List<int> at) => new() { At = at };

    private List<(int From, int To)> Sentences()
    {
        var found = new List<(int, int)>();
        for (var i = 0; i < _text.Tokens.Count;)
        {
            var end = i + 1;
            while (end < _text.Tokens.Count && _text.SentenceOf(end) == _text.SentenceOf(i)) end++;
            found.Add((i, end));
            i = end;
        }
        return found;
    }

    /// <summary>«تأیید بر اساس مبلغ است:», «سطوح تأیید:»: the line before the ladder only announces it.</summary>
    private bool Heading((int From, int To) line, int ladder)
    {
        var at = Enumerable.Range(line.From, line.To - line.From).ToList();
        if (at.Count > 14 || at.Any(i => Lexicon.Finite.Contains(W(i)) && W(i) is not ("است" or "شود" or "باشد" or "دارد" or "گردد") || Lexicon.JoinedVerb(W(i))) || Ranges(line).Count > 0 || _who.All(Clause(at), labelled: true).Count > 0) return false;
        return _text.Tokens[ladder].Colon || at.Any(i => W(i) is "اساس" or "بسته" or "حسب" or "جدول" or "ترتیب" or "سطوح" or "سطح" or "اختیارات" or "حدود" or "زیر") && at.Any(i => Lexicon.Approve.Contains(W(i)) || Money.Contains(W(i)) || W(i) is "اختیارات");
    }

    /// <summary>Few words besides the range and who: a line of the ladder.</summary>
    private static bool Short((int From, int To) sentence) => sentence.To - sentence.From <= 18;

    /// <summary>Every rung says all of itself already («اگر … کمتر از ۵ روز باشد، … تأیید می‌کند وگرنه … تأیید می‌کند»).</summary>
    private bool Said(List<Rung> rungs) => rungs.All(r => r.Act is not null && r.Side is not (Side.OverThat or Side.BelowThat) && (r.Side == Side.Rest || Enumerable.Range(r.Start, r.From - r.Start).Any(i => _text.Starts(i, Lexicon.If) > 0)));

    /// <summary>Every rung is a whole sentence already («اگر مبلغ بیشتر از … باشد، مدیر مالی تأیید می‌کند.»): it is read as it is.</summary>
    private bool Plain(List<(int From, int To)> sentences, int first, int last, List<Rung> rungs)
    {
        for (var s = first; s <= last; s++)
        {
            var (from, to) = sentences[s];
            var own = rungs.Where(r => r.From >= from && r.To < to).ToList();
            if (own.Count != 1 || own[0].Side is Side.OverThat or Side.BelowThat && s == first || !Lexicon.Finite.Contains(W(to - 1)) && !Lexicon.JoinedVerb(W(to - 1))) return false;
            if (own[0].Side != Side.Rest && !Enumerable.Range(from, to - from).Any(i => _text.Starts(i, Lexicon.If) > 0)) return false;
        }
        return true;
    }

    // ================================================================== ranges

    private List<Rung> Ranges((int From, int To) sentence)
    {
        var found = new List<Rung>();
        for (var i = sentence.From; i < sentence.To; i++)
        {
            if (_text.Tokens[i].Quoted || _text.Tokens[i].InParens) continue;
            if (Range(i, sentence.To) is not { } r) continue;
            found.Add(r);
            i = r.To;
        }
        return found;
    }

    private Rung? Range(int i, int end)
    {
        string At(int k) => k < end ? W(k) : "";
        Rung Made(Side side, int next, Amount? a = null, Amount? b = null) => new() { Side = side, From = i, To = next - 1, A = a, B = b };
        // «بین ۵۰ تا ۲۰۰ میلیون»، «از ۵۰ تا ۲۰۰ میلیون»، «۵۰ تا ۲۰۰ میلیون»
        var opens = At(i) is "بین" or "مابین" or "از" ? 1 : 0;
        if (Read(i + opens, end) is { } a)
        {
            if ((At(a.Next) == "تا" || At(i) is "بین" or "مابین" && At(a.Next) == "و") && Read(a.Next + 1, end) is { } b && Whole(a, b) is { } low && low.Value < b.Value && !Timed(b, i, end)) return Made(Side.Between, b.Next, low, b);
            if (Timed(a, i, end)) return null;
            if (At(a.Next) == "به" && At(a.Next + 1) is "بالا" or "بعد") return Made(Side.From, a.Next + 2, a);
            if (At(a.Next) is "و" or "یا" && At(a.Next + 1) is "بیشتر" or "بالاتر" or "بالا") return Made(Side.From, a.Next + 2, a);
            if (At(a.Next) is "و" or "یا" && At(a.Next + 1) is "کمتر" or "پایینتر") return Made(Side.UpTo, a.Next + 2, a);
            if (opens == 1 && At(i) == "از" && At(a.Next) is "بیشتر" or "بالاتر") return Made(Side.Over, a.Next + 1, a);
            if (opens == 1 && At(i) == "از" && At(a.Next) is "کمتر" or "پایینتر") return Made(Side.Below, a.Next + 1, a);
            return null;
        }
        foreach (var (phrases, side) in new[] { (Lexicon.Less, Side.Below), (Lexicon.More, Side.Over), (UpTo, Side.UpTo), (AtLeast, Side.From) })
        {
            if (_text.Starts(i, phrases, end) is not (> 0 and var n)) continue;
            if (Read(i + n, end) is { } than && !(side == Side.From && At(i) == "از") && !Timed(than, i, end))
            {
                // «بیشتر از ۵ میلیارد تا ۲۰ میلیارد تومان»، «بالای ۵ و تا ۲۰ میلیارد»
                var to = At(than.Next) == "و" ? than.Next + 1 : than.Next;
                if (side is Side.Over or Side.From && _text.Starts(to, UpTo, end) is > 0 and var upTo && Read(to + upTo, end) is { } top && Whole(than, top) is { } bottom && bottom.Value < top.Value && !Timed(top, i, end))
                    return new Rung { Side = Side.Between, From = i, To = top.Next - 1, A = bottom, B = top, Above = side == Side.Over };
                return Made(side, than.Next, than);
            }
            if (side is Side.Below or Side.Over && At(i + n) is "ان" or "این")
            {
                var that = i + n + (At(i + n + 1) is "مبلغ" or "مقدار" or "حد" or "سقف" ? 2 : 1);
                // «بیشتر از آن و تا ۲۰۰ میلیون تومان»
                var then = At(that) == "و" ? that + 1 : that;
                if (side == Side.Over && _text.Starts(then, UpTo, end) is > 0 and var most && Read(then + most, end) is { } high && !Timed(high, i, end)) return new Rung { Side = Side.OverThat, From = i, To = high.Next - 1, B = high };
                return Made(side == Side.Over ? Side.OverThat : Side.BelowThat, that);
            }
        }
        if (_text.Starts(i, Rest, end) is > 0 and var rest) return Made(Side.Rest, i + rest);
        // «اگر بیشتر باشد»، «بیشتر بود»، «بالاترش»، «تا ۱۰۰ میلیون، بالاتر کمیته اعتباری»
        if (At(i) is "بیشتر" or "بالاتر" or "کمتر" && (At(i + 1) is "باشد" or "باشه" or "بود" or "شد" or "است" || _text.Tokens[i].Owned || Breaks(i) && At(i + 1) is not ("از" or "" or "و") || i > 0 && W(i - 1) == "و" && At(i + 1) is "را" or "با" or "توسط")) return Made(At(i) == "کمتر" ? Side.BelowThat : Side.OverThat, i + 1);
        return null;
    }

    /// <summary>«۴- مبلغ تا ۲۰۰ میلیون …»: the number of a line is no amount.</summary>
    private bool Numbering(int i) => _text.Tokens[i].Number && (i == 0 || _text.SentenceOf(i - 1) != _text.SentenceOf(i)) && i + 1 < _text.Tokens.Count && !_text.Tokens[i + 1].Number && _text.Tokens[i + 1].Before.AsSpan().IndexOfAny(".)-–:") >= 0;

    /// <summary>A number with its unit at this word.</summary>
    private Amount? Read(int i, int end)
    {
        if (i >= end || !(_text.Tokens[i].Number || PersianAmount.TryParse(W(i), out _) && !Scales.Contains(W(i))) || Numbering(i)) return null;
        var last = -1;
        for (var j = i; j < end && j < i + 10; j++)
        {
            if (j > i && _text.Tokens[j].Before.AsSpan().IndexOfAny("،,؛:|\n") >= 0) break;
            if (PersianAmount.TryParse(string.Join(' ', Enumerable.Range(i, j - i + 1).Select(W)), out _)) last = W(j) == "و" ? last : j;
            else if (W(j) != "و") break;
        }
        if (last < 0 || !PersianAmount.TryParse(string.Join(' ', Enumerable.Range(i, last - i + 1).Select(W)), out var n)) return null;
        var words = Enumerable.Range(i, last - i + 1).Select(W).ToList();
        var time = words.LastOrDefault(Times.Contains) ?? (last + 1 < end && Times.Contains(W(last + 1)) ? W(last + 1) : null);
        // («پانصد هزار یورو»: of another money, which stays beside its number)
        if (last + 1 < end && LabelReader.Currencies.Contains(W(last + 1))) return new Amount(_text.Raw(i, last + 1), n.Value, words.Any(Scales.Contains), W(last + 1), false, last + 2);
        return new Amount(_text.Raw(i, last), n.Value * Days(time), words.Any(Scales.Contains), words.FirstOrDefault(Currencies.Contains) is { } c ? c == "ریال" ? "ریال" : "تومان" : null, words.Any(Times.Contains) || i + 1 < end && Times.Contains(W(last + 1)), last + 1);
    }

    /// <summary>Lengths of time are compared in days («یک هفته» is longer than «۵ روز»).</summary>
    private static decimal Days(string? unit) => unit switch { "دقیقه" => 1m / 1440, "ساعت" => 1m / 24, "هفته" => 7, "ماه" => 30, "سال" => 365, _ => 1 };

    /// <summary>«۵۰ تا ۲۰۰ میلیون تومان»: the first number is in what the second is said in.</summary>
    private static Amount? Whole(Amount a, Amount b)
    {
        if (a.Time != b.Time && a.Time) return null;
        // «از ۴ تا ۱۰ روز»
        if (b.Time && !a.Time && ComposerText.Words(b.Said).LastOrDefault(Times.Contains) is { } counted) return a with { Said = a.Said + " " + counted, Value = a.Value * Days(counted), Time = true };
        var unit = ComposerText.Words(b.Said).SkipWhile(w => !Scales.Contains(w) && !Currencies.Contains(w) && !Times.Contains(w)).ToList();
        if (a.Scaled || unit.Count == 0 || !b.Scaled) return a.Currency is null && b.Currency is not null ? a with { Said = a.Said + " " + b.Currency, Currency = b.Currency } : a;
        var said = a.Said + " " + string.Join(' ', unit);
        return PersianAmount.TryParse(string.Join(' ', ComposerText.Words(said).Where(w => !LabelReader.Currencies.Contains(w))), out var n) ? a with { Said = said, Value = n.Value, Scaled = true, Currency = b.Currency } : null;
    }

    /// <summary>A length of time that is no range but a deadline («تا ۲ روز کاری»، «حداکثر ۳ روز وقت دارد»).</summary>
    private bool Timed(Amount a, int i, int end)
    {
        if (!a.Time) return false;
        var next = a.Next < end ? W(a.Next) : "";
        if (next is "کاری" or "اداری" || a.Said.Contains("کاری", StringComparison.Ordinal)) return true;
        if (_text.Starts(i, Lexicon.Less) > 0 || _text.Starts(i, Lexicon.More) > 0 || W(i) is "بین" or "از" || Beyond(a)) return false;
        return !(next == "را" || Enumerable.Range(Math.Max(0, i - 4), Math.Min(4, i)).Any(k => W(k) is "برای" or "اگر" or "اگه" or "مرخصی" or "ماموریت" or "مرخصیهای"));
    }

    /// <summary>«تا ۵ روز رئیس شعبه، | بیشتر از ۵ روز مدیر منابع انسانی»: longer ones are somebody else's, so it measures (a deadline that passes says so:
    /// «بیشتر از ۵ روز طول کشید …»).</summary>
    private bool Beyond(Amount a)
    {
        var sentence = _text.SentenceOf(a.Next - 1);
        for (var j = a.Next; j < _text.Tokens.Count && _text.SentenceOf(j) <= sentence + 1; j++)
        {
            var n = Math.Max(_text.Starts(j, Lexicon.More), W(j) is "از" or "بین" ? 1 : 0);
            if (n == 0 || Read(j + n, _text.Tokens.Count) is not { } b || b.Value < a.Value) continue;
            // («از ۴ تا ۱۰ روز»: the unit comes with the second)
            if (!b.Time && !(W(b.Next) == "تا" && Read(b.Next + 1, _text.Tokens.Count) is { Time: true })) continue;
            return !Enumerable.Range(b.Next, 3).Any(k => W(k) is "طول" or "گذشت" or "بگذرد" or "گذشته" or "کشید" or "بکشد" or "تاخیر" or "معطل" or "ماند" or "بماند" or "مانده" or "شد" or "شود" or "نشد" or "نکرد" or "کاری" or "بعد" or "پس" or "قبل");
        }
        return false;
    }

    // ================================================================== whose rung

    /// <summary>Gives every range the words around it, up to where the next rung begins, and who stands in them.</summary>
    private bool Split(List<Rung> rungs, int from, int to)
    {
        List<SaidActor> Named(int a, int b) => b <= a ? [] : [.. _who.All(Clause([.. Enumerable.Range(a, b - a)]), labelled: true).Where(w => w.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.System))];
        var gaps = Enumerable.Range(0, rungs.Count + 1).Select(g => (From: g == 0 ? from : rungs[g - 1].To + 1, To: g == rungs.Count ? to : rungs[g].From)).ToList();
        var who = gaps.Select(g => Named(g.From, g.To)).ToList();
        // «رئیس شعبه تا سقف ۵۰ میلیون …»: whoever stands before the first range, when nobody follows it before the next
        var first = gaps[0].To;
        while (first > from && !Breaks(first)) first--;
        rungs[0].Start = first;
        if (who[0].LastOrDefault() is { } before && (who[1].Count == 0 || before.From >= first || rungs.Count + 1 > who.Skip(1).Count(w => w.Count > 0) + 1 && who[^1].Count == 0))
        {
            rungs[0].Who.Add(before);
            while (first > from && (first > before.From || !Breaks(first))) first--;
            rungs[0].Start = first;
        }
        for (var i = 0; i < rungs.Count; i++)
        {
            var (gapFrom, gapTo) = gaps[i + 1];
            var here = who[i + 1];
            var r = rungs[i];
            if (r.Who.Count == 0 && NoNeed(gapFrom, gapTo, to) is > 0 and var free)
            {
                (r.Free, r.Act, r.End) = (true, "", free);
                if (i + 1 < rungs.Count) rungs[i + 1].Start = free;
                continue;
            }
            if (r.Who.Count == 0 && here.Count == 0 && Refusing(gapFrom, gapTo, i == rungs.Count - 1) is > 0 and var refused)
            {
                (r.Refused, r.Act, r.End) = (true, "بسته می‌شود", refused);
                if (i + 1 < rungs.Count) rungs[i + 1].Start = refused;
                continue;
            }
            if (r.Who.Count == 0)
            {
                if (here.Count == 0) return false;
                r.Who.Add(here[0]);
                // «… را رئیس شعبه و معاون شعبه تأیید می‌کنند»: both, unless the second is the next range's
                for (var k = 1; k < here.Count; k++)
                {
                    var joined = Enumerable.Range(here[k - 1].To + 1, here[k].From - here[k - 1].To - 1).All(j => W(j) is "و" or "سپس" or "بعد" or "هم" or "نیز" or "یا");
                    if (!joined || i + 1 < rungs.Count && who[i + 2].Count == 0) break;
                    r.Who.Add(here[k]);
                }
            }
            var past = Math.Max(r.To, r.Who[^1].To) + 1;
            if (i + 1 < rungs.Count)
            {
                var next = Enumerable.Range(past, Math.Max(0, gapTo - past)).FirstOrDefault(Breaks, gapTo);
                // («امتیاز بالای ۷۰ به کمیته می‌رود و کمیته تصویب می‌کند. بقیه …»: the same one, and what they do; none of it is of the rest)
                if (here.FirstOrDefault(a => a.From >= next) is { } again && again.Actor.Kind == r.Who[^1].Actor.Kind && again.Actor.Name == r.Who[^1].Actor.Name && _text.SentenceOf(again.From) != _text.SentenceOf(rungs[i + 1].From))
                {
                    (r.End, rungs[i + 1].Start) = (gapTo, gapTo);
                    continue;
                }
                // («… تأیید کند و …»: the comma before a verb ends nothing)
                if (here.FirstOrDefault(a => a.From >= past) is { } theirs && next > theirs.From) return false;
                r.End = next;
                rungs[i + 1].Start = next;
                // («…، مدیر مالی تا سقف ۲۰۰ میلیون تومان و …»: who stands before the next range)
                rungs[i + 1].Who.AddRange(here.Where(a => a.From >= next));
                continue;
            }
            // the last: through its verb, unless something ends it before
            r.End = past;
            if (past >= to || Breaks(past)) break;
            for (var j = past; j < to && !(Breaks(j) && W(j) != "و"); j++)
                if ((Lexicon.Finite.Contains(W(j)) || Lexicon.JoinedVerb(W(j))) && !(j + 1 < to && Lexicon.Finite.Contains(W(j + 1)) && !Breaks(j + 1))) { r.End = j + 1; break; }
            if (r.End == past) r.End = Enumerable.Range(past, to - past).FirstOrDefault(Breaks, to);
        }
        foreach (var r in rungs) if (!Words(r)) return false;
        return !rungs.All(r => r.Refused || r.Free);
    }

    private static readonly string[][] Needless = Lexicon.Phrases("نیاز به تایید ندارد", "نیاز به تایید ندارند", "نیازی به تایید ندارد", "نیازی به تایید ندارند", "نیازی به تایید نیست", "احتیاج به تایید ندارد", "احتیاجی به تایید ندارد", "نیاز به تایید نداره", "نیازی به تایید نداره", "تایید لازم نیست", "تایید نمی خواهد", "تایید نمی خواهند", "تایید نمی خواد", "تایید لازم ندارد", "تایید لازم ندارند", "تایید نیاز ندارد", "بدون تایید", "بدون نیاز به تایید");

    /// <summary>«… نیازی به تأیید (رئیس واحد) ندارد»: a sentence that only says whose approval is not needed.</summary>
    /// <param name="named">Only where it names whose.</param>
    private bool Frees((int From, int To) sentence, bool named)
    {
        var need = Enumerable.Range(sentence.From, sentence.To - sentence.From).FirstOrDefault(i => W(i) is "نیاز" or "نیازی" or "احتیاج" or "احتیاجی" && i + 2 < sentence.To && W(i + 1) == "به" && Lexicon.Approve.Contains(W(i + 2)), -1);
        if (need < 0 || Enumerable.Range(need, sentence.To - need).FirstOrDefault(i => Lexicon.Negative.Contains(W(i)), -1) is not (>= 0 and var not) || not + 1 < sentence.To && W(not + 1) is "و" or "بلکه") return false;
        return !named || not > need + 3;
    }

    /// <summary>«کمتر از ۵۰۰ هزار تومان نیاز به تأیید ندارد (و مستقیم به حسابداری می‌رود)»: where the words that say only that end, else 0. Where it goes on to is
    /// said again of whoever works next, else the words stay.</summary>
    private int NoNeed(int from, int to, int end)
    {
        var at = from;
        while (at < to && W(at) is "را" or "رو" or "باشد" or "باشه" or "بود" or "که" or "هیچ" or "اصلا") at++;
        if (_text.Starts(at, Needless, to) is not (> 0 and var n)) return 0;
        var past = at + n;
        if (past >= to) return to;
        if (W(past) is "و" && Enumerable.Range(past, to - past).Any(i => W(i) is "مستقیم" or "مستقیما" or "یکراست"))
        {
            var last = Enumerable.Range(past, to - past).FirstOrDefault(i => Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i)), -1);
            var goes = _who.All(Clause([.. Enumerable.Range(past, to - past)]), labelled: true).FirstOrDefault();
            // («… به حسابداری می‌رود. … حسابداری سند می‌زند»)
            if (last > 0 && (last + 1 >= to || Breaks(last + 1) || last + 1 < _text.Tokens.Count && _text.SentenceOf(last + 1) != _text.SentenceOf(last)) && goes is not null && Enumerable.Range(end, Math.Max(0, _text.Tokens.Count - end)).Any(i => ProcessText.SameWord(W(i), W(goes.From)))) return last + 1;
            return 0;
        }
        return Breaks(past) || _text.SentenceOf(past) != _text.SentenceOf(past - 1) ? past : 0;
    }

    private static readonly string[][] NotAllowed = Lexicon.Phrases("مجاز نیست", "مجاز نیستند", "مجاز نمی باشد", "قابل قبول نیست", "قابل پذیرش نیست", "پذیرفته نیست", "پذیرفته نمی شود", "قبول نمی شود", "امکان پذیر نیست", "ممکن نیست", "غیرمجاز است", "غیر مجاز است", "رد می شود", "رد شود", "رد بشود", "رد می گردد", "رد می شوند", "رد شوند", "رد می کنیم", "رد می شه", "رد بشه", "رد میشه", "رد میشود", "مجاز نمی شود", "انجام نمی شود");

    /// <summary>«… مجاز نیست و رد می‌شود»: the words of a range that say only that it is refused; where they end, else 0.</summary>
    private int Refusing(int from, int to, bool last)
    {
        var at = from;
        while (at < to && W(at) is "را" or "رو" or "باشد" or "باشه" or "بود" or "درخواست" or "کلا" or "اصلا" or "هم" or "که" || at < to && at == from && _text.Tokens[at].Comma && _text.Starts(at, NotAllowed, to) == 0 && W(at) is "درخواست") at++;
        var said = 0;
        while (at < to && _text.Starts(at, NotAllowed, to) is > 0 and var n)
        {
            at += n;
            said++;
            if (at < to && W(at) is "و" or "پس" && Enumerable.Range(at + 1, 2).FirstOrDefault(k => k < to && _text.Starts(k, NotAllowed, to) > 0) is > 0 and var more) at = more;
        }
        if (said == 0) return 0;
        // (what is said after it holds in that case alone)
        return last ? at >= to ? to : 0 : at >= to || Breaks(at) ? at : 0;
    }

    [GeneratedRegex(@"^امضا\s+(?:(?:می|ب)[\s\u200c]?)?کن(?:د|ند|ه|ن)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Signs();

    /// <summary>What a rung says besides its range and who: the work, what is measured, whether it comes on top.</summary>
    private bool Words(Rung r)
    {
        var rest = Enumerable.Range(r.Start, r.End - r.Start).Where(i => (i < r.From || i > r.To) && !r.Who.Any(w => i >= w.From && i <= w.To)).ToList();
        while (rest.Count > 0 && rest[0] < r.From && _text.Starts(rest[0], Lexicon.Leads) is > 0 and var lead) rest.RemoveRange(0, Math.Min(lead, rest.Count));
        if (r.Refused || r.Free)
        {
            var of = rest.Where(i => i < r.From && !Wrapping.Contains(W(i))).ToList();
            if (of.Count > 0) r.What = _text.Raw(of[0], of[^1]);
            return of.Count <= 4 && !of.Any(i => Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i)));
        }
        // («… را کمیته اعتباری که در این موارد کار کمیتهٔ هزینه را هم انجام می‌دهد»: a remark on who that is)
        if (rest.FindIndex(i => i == r.Who[^1].To + 1 && W(i) == "که") is >= 0 and var remark)
        {
            // («… را کمیسیون معاملات که شماره و تاریخ صورت‌جلسه هم می‌زند»: what they write there)
            var more = rest.Skip(remark + 1).ToList();
            if (more.FindIndex(i => Lexicon.Enter.Contains(W(i)) || W(i) is "میزند" or "میزنه" or "بزند" or "مینویسد" or "مینویسه" or "بنویسد" or "تعیین" or "مشخص") is > 0 and var writes
                && more.Take(writes).Where(i => W(i) is not ("را" or "رو" or "هم" or "نیز" or "باید")).ToList() is { Count: > 0 and <= 14 } of0 && of0.Any(i => Lexicon.Data.Contains(W(i)))) r.Writes = _text.Raw(of0[0], of0[^1]);
            rest.RemoveRange(remark, rest.Count - remark);
        }
        // («هم مدیر مالی و هم معاون شعبه»: the two of them, none on top of the rungs before)
        var both = r.Who.Count > 1 && rest.Count(i => W(i) == "هم") > 1 && rest.Any(i => W(i) == "هم" && i + 1 == r.Who[0].From);
        r.Also = rest.Any(i => W(i) is "هم" or "نیز" or "علاوه") && !both && !rest.Any(i => W(i) is "کافی" or "فقط" or "تنها");
        // («اگر بیشتر بود علاوه بر رئیس شعبه، مدیر مالی هم تأیید کند»: whoever it comes on top of was named before)
        if (r.Also && r.Who.Count > 1 && r.Who[0].From > 1 && W(r.Who[0].From - 1) == "بر" && W(r.Who[0].From - 2) == "علاوه") r.Who.RemoveAt(0);
        var approves = rest.Any(i => Lexicon.Approve.Contains(W(i)) || W(i) is "اوکی");
        var past = Math.Max(r.To, r.Who[^1].To);
        var after = rest.Where(i => i > past).SkipWhile(i => W(i) is "را" or "رو" or "باید" or "هم" or "نیز" or "ان" or "انها").ToList();
        var limit = _text.Durations.FirstOrDefault(d => d.Kind == SaidDuration.Deadline && d.From > past && d.To < r.End);
        if (limit is not null)
        {
            r.Within = "ظرف " + _text.Raw(limit.From, limit.To);
            var from = limit.From;
            while (from - 1 > past && W(from - 1) is "ظرف" or "حداکثر" or "طی" or "مدت" or "در" or "تا" or "عرض") from--;
            after.RemoveAll(i => i >= from && i <= limit.To);
        }
        var sent = after.Count is > 0 and <= 3 && r.Who[0].From > 0 && W(r.Who[0].From - 1) is "به" or "پیش" or "نزد" && after.All(i => W(i) is "می" or "رود" or "میرود" or "برود" or "بره" or "میره" or "ره" or "شود" or "میشود" or "بشود" or "ارسال" or "ارجاع" or "فرستاده" or "داده" or "شوند");
        // («… در کمیته استان و بیشتر از آن در کمیته مرکزی مطرح می‌شود»: whose amount it is decides it)
        if (!approves && after.Any(i => W(i) is "مطرح" or "طرح")) r.Act = "تأیید می‌کند";
        else if (approves) r.Act = rest.Any(i => W(i) == "تصویب") ? "تصویب می‌کند" : "تأیید می‌کند";
        // («… تصویب می‌کند و بیشتر از آن به کمیته اعتباری می‌رود»: to be approved there, as the others are)
        else if (sent) r.Act = null;
        else if (after.Count > 0 && (Lexicon.Finite.Contains(W(after[^1])) || Lexicon.JoinedVerb(W(after[^1]))) && W(after[^1]) is not ("است" or "باشد" or "هست")) r.Act = Joined(after);
        // («تا ۲۰۰ میلیون را رئیس اداره امضا می‌کند، بیشتر از آن را کمیسیون»: whose signature it needs is who approves it, whatever paper was made before)
        if (r.Act is not null && Signs().IsMatch(r.Act)) r.Act = "تأیید می‌کند";
        var what = rest.Where(i => i < r.From && !Wrapping.Contains(W(i)) && !Lexicon.Approve.Contains(W(i))).ToList();
        if (what.Count > 0) r.What = _text.Raw(what[0], what[^1]);
        // («اگر سقف پیشنهادی بالای ۵۰ میلیون بود …»: the ceiling itself is what is compared)
        if (rest.FindIndex(i => i + 1 < r.From && W(i) == "سقف" && rest.Contains(i + 1) && !_text.Tokens[i + 1].Comma && !_text.Tokens[i + 1].Number && (W(i + 1) == "مجاز" || !Wrapping.Contains(W(i + 1))) && !Times.Contains(W(i + 1))) is >= 0 and var ceiling)
        {
            var last = rest[ceiling] + 1;
            while (last + 1 < r.From && last - rest[ceiling] < 4 && rest.Contains(last + 1) && !_text.Tokens[last + 1].Comma && !Wrapping.Contains(W(last + 1)) && !Scales.Contains(W(last + 1))) last++;
            r.What = _text.Raw(rest[ceiling], last);
        }
        // more than a rung says: something else happens here
        return what.Count <= 6 && !rest.Any(i => i < r.From && (Lexicon.Finite.Contains(W(i)) || Lexicon.JoinedVerb(W(i))) && W(i) is not ("است" or "باشد" or "باشه" or "بود" or "کند" or "کنند"))
            && (r.Act is not null || sent || after.All(i => Wrapping.Contains(W(i)) || limit is not null));
    }

    /// <summary>Some words of the text, those between them left out.</summary>
    private string Joined(List<int> at)
    {
        var said = new StringBuilder();
        for (var k = 0; k < at.Count;)
        {
            var to = k;
            while (to + 1 < at.Count && at[to + 1] == at[to] + 1) to++;
            if (said.Length > 0) said.Append(' ');
            said.Append(_text.Raw(at[k], at[to]));
            k = to + 1;
        }
        return said.ToString();
    }

    // ================================================================== from where to where

    /// <summary>«کارشناس تا ۲ روز تأیید یا رد می‌کند. چنانچه تعداد روز از ۵ روز بیشتر باشد …»: the first is how long he may take — a rung would leave nobody for what
    /// lies between them.</summary>
    // («خانم رضایی حداکثر ۴۸ ساعت فرصت دارد»)
    private bool Allowed(List<Rung> rungs) => rungs.Any(r => r.A is { Time: true } && r.To + 1 < _text.Tokens.Count && W(r.To + 1) is "فرصت" or "مهلت" or "وقت" or "زمان") || Enumerable.Range(1, rungs.Count - 1).Any(k => rungs[k - 1] is { Side: Side.UpTo, A: { Time: true } most } first && rungs[k] is { Side: Side.Over or Side.From, A: { Time: true } least } && least.Value > most.Value
        && first.To + 1 < _text.Tokens.Count && W(first.To + 1) is not ("را" or "رو" or "باشد" or "باشه" or "بود" or "است" or "با" or "به" or "بر"));

    /// <summary>Finds the whole range of every rung from the ones around it.</summary>
    private static bool Bound(List<Rung> rungs)
    {
        // «زیر ۵۰ میلیون …، بالای ۲۰۰ میلیون تومان»: one currency for all
        var currency = rungs.SelectMany(r => new[] { r.A?.Currency, r.B?.Currency }).FirstOrDefault(c => c is not null);
        var scaled = rungs.SelectMany(r => new[] { r.A, r.B }).OfType<Amount>().LastOrDefault(a => a.Scaled);
        foreach (var r in rungs)
        {
            if (r.A is { } a) r.A = Named(a);
            if (r.B is { } b) r.B = Named(b);
        }
        Rung? before = null;
        foreach (var r in rungs)
        {
            switch (r.Side)
            {
                case Side.UpTo or Side.Below:
                    (r.High, r.HighIn) = (r.A, r.Side == Side.UpTo);
                    if (before is { High: { } h } && h.Value < r.A!.Value) (r.Low, r.LowIn) = (h, !before.HighIn);
                    break;
                case Side.Over or Side.From:
                    (r.Low, r.LowIn) = (r.A, r.Side == Side.From);
                    if (before is { Low: { } l } && l.Value > r.A!.Value) (r.High, r.HighIn) = (l, !before.LowIn);
                    break;
                case Side.Between:
                    (r.Low, r.High) = (r.A, r.B);
                    (r.LowIn, r.HighIn) = (!r.Above && !(before is { HighIn: true, High: { } same } && same.Value == r.A!.Value), !(before is { LowIn: true, Low: { } top } && top.Value == r.B!.Value));
                    break;
                case Side.OverThat:
                    if (before?.High is not { } over) return false;
                    (r.Low, r.LowIn) = (over, !before.HighIn);
                    if (r.B is not null) (r.High, r.HighIn) = (r.B, true);
                    break;
                case Side.BelowThat:
                    if (before?.Low is not { } below) return false;
                    (r.High, r.HighIn) = (below, !before.LowIn);
                    break;
                default:
                    if (r != rungs[^1] || before is null) return false;
                    if (rungs[0].Low is null && before.High is { } rest) (r.Low, r.LowIn) = (rest, !before.HighIn);
                    else if (rungs[0].High is null && before.Low is { } under) (r.High, r.HighIn) = (under, !before.LowIn);
                    else return false;
                    break;
            }
            if (r.Low is { } from && r.High is { } to && from.Value >= to.Value) return false;
            before = r;
        }
        // («تا ۵۰ میلیون رئیس شعبه … . کمتر از ۵ میلیون نیازی به تأیید ندارد»: the lowest of them begins where that ends)
        foreach (var free in rungs.Where(r => r is { Free: true, Low: null, High: not null }))
            foreach (var r in rungs.Where(r => r is { Free: false, Refused: false, Low: null, High: not null } && r.High.Value > free.High!.Value)) (r.Low, r.LowIn) = (free.High, !free.HighIn);
        return true;

        Amount Named(Amount a)
        {
            if (!a.Scaled && a.Value < 1000 && a.Currency is null && scaled is not null && !a.Time) a = Whole(a, scaled) ?? a;
            return a.Currency is null && currency is not null && !a.Time ? a with { Said = a.Said + " " + currency, Currency = currency } : a;
        }
    }

    /// <summary>The ladder as sentences.</summary>
    private string? Sentence(List<Rung> rungs)
    {
        // «برای ۵۰ تا ۲۰۰ مدیر مالی هم …»: whoever is before goes on through what comes on top
        for (var i = rungs.Count - 2; i >= 0; i--)
            if (rungs[i + 1].Also && rungs[i].High is { } top && rungs[i + 1].Low is { } from && top.Value == from.Value) (rungs[i].High, rungs[i].HighIn) = (rungs[i + 1].High, rungs[i + 1].HighIn);
        var also = rungs.Any(r => r.Also);
        var money = rungs.Any(r => r.Low?.Currency is not null || r.High?.Currency is not null || r.Low?.Scaled is true || r.High?.Scaled is true);
        var what = rungs.Select(r => r.What).FirstOrDefault(w => w is not null && (!money || ComposerText.Words(w).Any(x => Money.Contains(x)) || LabelTypes.Of(w) == "currency" || Lexicon.Read(ComposerText.Words(w)[0]) is "اجاره" or "ودیعه" or "وام" or "تسهیلات" or "قسط" or "مساعده" or "رهن" or "سپرده" or "تنخواه")) ?? (money ? "مبالغ" : rungs.Select(r => r.What).FirstOrDefault(w => w is not null));
        var closed = !also && !rungs.Any(r => r.Free) && (rungs[0].Low is null && rungs[^1].High is null || rungs[0].High is null && rungs[^1].Low is null) && rungs.Zip(rungs.Skip(1)).All(p => p.First.High is { } h && p.Second.Low is { } l && h.Value == l.Value || p.First.Low is { } x && p.Second.High is { } y && x.Value == y.Value);
        var said = new StringBuilder();
        for (var i = 0; i < rungs.Count; i++)
        {
            var r = rungs[i];
            if (r.Free) continue;
            // (the verb said once for all of them, with its time unless this one has its own)
            var of = r.Act is not null ? r : rungs.Skip(i + 1).FirstOrDefault(x => x is { Act: not null, Refused: false, Free: false }) ?? rungs.Take(i).LastOrDefault(x => x is { Act: not null, Refused: false, Free: false });
            var act = ((r.Within ?? of?.Within) is { } within ? within + " " : "") + (of?.Act ?? "تأیید می‌کند");
            var who = r.Refused ? "پرونده" : _text.Raw(r.Who[0].From, r.Who[^1].To);
            var limit = (r.Low, r.High) switch
            {
                (null, null) => null,
                (null, { } h) => (r.HighIn ? "تا " : "کمتر از ") + h.Said,
                ({ } l, null) => (r.LowIn ? "حداقل " : "بیشتر از ") + l.Said,
                ({ } l, { } h) => (r.LowIn ? "حداقل " : "بیشتر از ") + l.Said + " و " + (r.HighIn ? "تا " : "کمتر از ") + h.Said,
            };
            if (said.Length > 0) said.Append(' ');
            said.Append(limit is null ? "" : closed && i == rungs.Count - 1 ? "در غیر این صورت " : $"اگر {(what is null ? "" : what + " ")}{limit} باشد، ").Append(who).Append(r.Writes is null ? " " : $" که {r.Writes} را هم می‌نویسد ").Append(act).Append('.');
        }
        return said.ToString();
    }
}
