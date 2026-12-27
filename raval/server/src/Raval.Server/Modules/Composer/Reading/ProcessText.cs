using System.Globalization;
using System.Text;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Compile;

namespace Raval.Modules.Composer.Reading;

/// <summary>A word of the text: how it is read (<see cref="Lexicon.Read"/> over the search form), where it stands, and the
/// marks between it and the word before.</summary>
internal sealed record Token(string Word, int Start, int End, string Before, bool InParens, bool Quoted, string? Ending = null)
{
    /// <summary>A pronoun ending was taken off it («مدیرش»): it is somebody's.</summary>
    public bool Owned => Ending is not null;
    public bool Comma => Before.Contains('،') || Before.Contains(',');
    public bool Colon => Before.Contains(':') || Before.Contains('：');
    public bool Opens => Before.Contains('(') || Before.Contains('[');
    public bool Line => Before.Contains('\n');
    public bool Dash => Before.AsSpan().IndexOfAny("-–—") >= 0;
    public bool Bullet => Line && Before.AsSpan().IndexOfAny("-–—•▪●*") >= 0;
    public bool Number => char.IsAsciiDigit(Word[0]);
}

/// <summary>
/// A clause: what one verb says (Persian ends a clause with its verb), or a verbless phrase. A clause that only says when
/// something happens («اگر مبلغ بیش از ۵۰۰ میلیون ریال باشد») is a condition; the clauses it decides stand under it.
/// </summary>
internal sealed class Clause
{
    public int Index { get; set; }
    public int Sentence { get; init; }
    /// <summary>0: the description; n: the person's n-th later instruction.</summary>
    public int Part { get; init; }
    /// <summary>The numbered or titled stage («مرحله ۲: …») it belongs to; 0 before the first one and in running text.</summary>
    public int Stage { get; init; }
    /// <summary>The first clause of its stage: the stage's title.</summary>
    public bool Title { get; init; }
    /// <summary>A line of a list («- شماره حساب»، «• …»).</summary>
    public bool Bullet { get; init; }
    public List<int> At { get; init; } = [];
    public bool HasVerb { get; init; }

    public bool IsCondition { get; set; }
    /// <summary>It only says when, not whether («وقتی هر دو تمام شد»).</summary>
    public bool IsTime { get; set; }
    /// <summary>«در غیر این صورت …»: what happens when the condition before it does not hold.</summary>
    public bool Otherwise { get; set; }
    public Clause? Under { get; set; }
    /// <summary>The condition may not reach this far («اگر … رئیس تأیید می‌کند و سپس مالی پرداخت می‌کند»).</summary>
    public bool Loose { get; set; }
    /// <summary>It holds a comparison itself («برای مبالغ بالای ۵۰۰ میلیون …»).</summary>
    public bool Inline { get; set; }
    /// <summary>Said together with the other clauses of its sentence («هم‌زمان …»).</summary>
    public bool Together { get; set; }
    /// <summary>What a labelled line gives («مسئول: …» → actor).</summary>
    public string? Key { get; set; }
    /// <summary>It names who decides what the condition after it says («رئیسش | اگه اجازه داد»).</summary>
    public bool Decides { get; set; }
    /// <summary>The condition says when it does not happen («مگر این‌که …»، «به‌جز آن‌هایی که …»).</summary>
    public bool Negated { get; set; }
    /// <summary>A heading of a paper, or words under one that says nothing to do («هدف»، «سوابق»).</summary>
    public bool Headed { get; set; }

    /// <summary>The clause with only some of its words.</summary>
    public Clause With(List<int> at) => new()
    {
        Index = Index, Sentence = Sentence, Part = Part, Stage = Stage, Title = Title, Bullet = Bullet, At = at, HasVerb = HasVerb, IsCondition = IsCondition, IsTime = IsTime,
        Otherwise = Otherwise, Under = Under, Loose = Loose, Inline = Inline, Together = Together, Key = Key, Negated = Negated, Decides = Decides, Headed = Headed,
    };
}

/// <summary>A duration the text says, and what it is: a deadline, a wait, or a value that is compared.</summary>
internal sealed record SaidDuration(string Iso, string Kind, string Scope, int From, int To)
{
    public const string Deadline = "deadline", Wait = "wait", Value = "value";
    /// <summary>step: the clause's own; each: every step; case: the whole case.</summary>
    public const string Step = "step", Each = "each", Case = "case";
}

/// <summary>
/// The description of a process (and the person's later instructions) as words, sentences, stages and clauses — the evidence
/// a plan is held to (docs/spec/COMPOSER.md §2.1). Reading is by rules, the same every time: the text is never rewritten and
/// nothing is guessed about what it does not say.
/// </summary>
internal sealed class ProcessText
{
    public string Source { get; }
    public IReadOnlyList<Token> Tokens { get; }
    public IReadOnlyList<Clause> Clauses { get; }
    /// <summary>Every number said, in figures or words; one said in tomans also in rials.</summary>
    public IReadOnlySet<decimal> Numbers { get; }
    public IReadOnlyList<SaidDuration> Durations { get; }
    /// <summary>It is written in numbered or titled stages.</summary>
    public bool Structured { get; }

    /// <summary>Where each later instruction starts in <see cref="Source"/>.</summary>
    private readonly List<int> _parts = [];
    private readonly int[] _sentence;
    private readonly int[] _stage;
    private readonly int[] _clause;
    /// <summary>Words that open a condition whatever they are («فقط | در صورتی لازم است | که …»).</summary>
    private readonly HashSet<int> _forced = [];
    /// <summary>Words a condition starts with before its «اگر» («مبلغ فاکتور اگر …»).</summary>
    private readonly HashSet<int> _late = [];
    /// <summary>Stages that say their parts happen together («مرحله دوم: دو کار هم‌زمان»).</summary>
    private readonly HashSet<int> _parallelParts = [];

    public ProcessText(string description, IReadOnlyList<string>? instructions = null)
    {
        var source = new StringBuilder(Expand(description));
        foreach (var said in instructions ?? [])
        {
            if (source.Length > 0) source.Append('\n');
            _parts.Add(source.Length);
            source.Append(Expand(said));
        }
        Source = source.ToString();
        Tokens = Tokenize(Source);
        _clause = new int[Tokens.Count];
        (_sentence, _stage) = Sentences();
        Structured = _stage.Length > 0 && _stage.Max() >= 2;
        Clauses = Split();
        foreach (var c in Clauses)
            foreach (var t in c.At) _clause[t] = c.Index;
        Numbers = ReadNumbers();
        Durations = ReadDurations();
    }

    // ================================================================== words

    /// <summary>Latin abbreviations people mix in, in the words the organisation's names use.</summary>
    private static readonly (string Pattern, string Word)[] Latin =
        [(@"\bHR\b", "منابع انسانی"), (@"\bIT\b", "فناوری اطلاعات"), (@"\bSLA\b", "مهلت"), (@"\bOK\b", "تأیید"), (@"\be-?mail\b", "ایمیل"), (@"\bSMS\b", "پیامک"),
         (@"\breject(?:ed)?\b", "رد"), (@"\bapproved?\b", "تأیید"), (@"\b(?:notif|notify|notification|alert)\b", "اطلاع"), (@"\bdeadline\b", "مهلت"), (@"\bsubmit\b", "ثبت"), (@"\bupload\b", "بارگذاری"), (@"\bassign\b", "ارجاع"), (@"\bworkflow\b", "گردش کار")];

    /// <summary>Signs of comparison before a number, in words.</summary>
    private static readonly (string Pattern, string Word)[] Symbols =
        [(@"\s*(?:>=|≥)\s*(?=[\d۰-۹])", " حداقل "), (@"\s*(?:<=|≤)\s*(?=[\d۰-۹])", " حداکثر "), (@"(?<![-=→>])\s*>\s*(?=[\d۰-۹])", " بیش از "), (@"(?<![-=<])\s*<\s*(?=[\d۰-۹])", " کمتر از ")];

    private static string Expand(string text)
    {
        foreach (var (pattern, word) in Latin)
            if (text.AsSpan().ContainsAnyInRange('A', 'z')) text = System.Text.RegularExpressions.Regex.Replace(text, pattern, word, System.Text.RegularExpressions.RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
        // «هزینه تمدید > 50 میلیون تومان»
        if (text.AsSpan().IndexOfAny("<>≥≤") >= 0)
            foreach (var (pattern, word) in Symbols) text = System.Text.RegularExpressions.Regex.Replace(text, pattern, word, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));
        return text;
    }

    private static List<Token> Tokenize(string text)
    {
        var list = new List<Token>();
        var before = new StringBuilder();
        var depth = 0;
        var quoted = false;
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (char.IsLetterOrDigit(ch))
            {
                var start = i;
                if (char.IsDigit(ch))
                    while (i < text.Length && (char.IsDigit(text[i]) || InsideNumber(text, i))) i++;
                else
                    while (i < text.Length && (char.IsLetter(text[i]) || char.GetUnicodeCategory(text[i]) == UnicodeCategory.NonSpacingMark)) i++;
                var raw = text[start..i];
                // «ماده ۱ ـ کارمند …»: the stretching mark alone is a dash
                if (raw.Trim('ـ').Length == 0) { before.Append('–'); continue; }
                var norm = char.IsDigit(ch) ? "" : ComposerText.Norm(raw);
                // «رئیس محترم شعبه»
                if (norm is "محترم" or "گرامی" or "عزیز" or "بزرگوار") continue;
                // «نامه را حتماً مدیر مالی تأیید می‌کند»: words that only press
                if (Lexicon.Pressing.Contains(norm)) continue;
                // «شماره پرسنلیشو میزنه»: the object marker is in the word
                if (norm.Length > 3 && Lexicon.WithObject(norm) is { } bare)
                {
                    var cut = Math.Max(start + 1, i - (norm.Length - bare.Length));
                    list.Add(new Token(Lexicon.Read(bare), start, cut, before.ToString(), depth > 0, quoted, norm.Length - bare.Length > 1 ? "ش" : null));
                    list.Add(new Token("را", cut, i, "", depth > 0, quoted));
                    before.Clear();
                    continue;
                }
                // «برای پیش‌دبستانی‌هاست»: «ها» and «است»
                if (norm.EndsWith("هاست", StringComparison.Ordinal))
                {
                    var cut = Math.Max(start + 1, i - 2);
                    list.Add(new Token(norm[..^2], start, cut, before.ToString(), depth > 0, quoted));
                    list.Add(new Token("است", cut, i, "", depth > 0, quoted));
                    before.Clear();
                    continue;
                }
                var (word, ending) = char.IsDigit(ch) ? (PersianText.ToLatinDigits(raw).Replace("٬", "").Replace(",", "").Replace("،", ""), null) : Lexicon.ReadWord(norm);
                // «گزارش بازدید به همراه برآورد هزینه»
                // («درخواست خود را به همراه …»: with it)
                if (word is "همراه" or "انضمام" && list.Count > 0 && list[^1].Word == "به" && before.Length == 0) { list[^1] = list[^1] with { Word = list.Count > 1 && list[^2].Word == "را" ? "با" : "و", End = i }; continue; }
                if (word.Length > 0)
                {
                    list.Add(new Token(word, start, i, before.ToString(), depth > 0, quoted, ending));
                    before.Clear();
                }
                continue;
            }
            if (ch is '(' or '[') depth++;
            else if (ch is ')' or ']') depth = Math.Max(0, depth - 1);
            // «…» is a name or a message, whatever words it holds
            else if (ch == '«') quoted = text.IndexOf('»', i) is var close && close > i && close - i < 200;
            else if (ch == '»') quoted = false;
            // a half-space or a direction mark is no mark between words
            if (ch == '\n' || (!char.IsWhiteSpace(ch) && char.GetUnicodeCategory(ch) != UnicodeCategory.Format)) before.Append(ch);
            i++;
        }
        return list;
    }

    /// <summary>A mark inside a number: a decimal point, or a comma with three digits after it («۱، ۲» is two numbers).</summary>
    private static bool InsideNumber(string text, int i)
    {
        if (i + 1 >= text.Length || !char.IsDigit(text[i + 1]) || !(text[i] is '٬' or ',' or '٫' or '.' or '/' or '،')) return false;
        if (text[i] is '.' or '٫' or '/') return true;
        var n = 0;
        for (var j = i + 1; j < text.Length && char.IsDigit(text[j]); j++) n++;
        return n == 3;
    }

    /// <summary>The second half of a word («پیش‌ | پرداخت»): written to the one before with a joiner.</summary>
    public bool Joined(int i) => i > 0 && i < Tokens.Count && Tokens[i - 1].End < Source.Length && Source[Tokens[i - 1].End] == '\u200c';

    public string Word(int i) => i >= 0 && i < Tokens.Count ? Tokens[i].Word : "";

    /// <summary>Whether the words of <paramref name="phrase"/> start at <paramref name="at"/> (within <paramref name="end"/>).</summary>
    public bool Is(int at, string[] phrase, int end = int.MaxValue)
    {
        if (at < 0 || at + phrase.Length > Math.Min(Tokens.Count, end)) return false;
        for (var k = 0; k < phrase.Length; k++)
            if (Tokens[at + k].Word != phrase[k]) return false;
        return true;
    }

    /// <summary>The length of the longest phrase that starts at <paramref name="at"/>, 0 for none.</summary>
    public int Starts(int at, string[][] phrases, int end = int.MaxValue)
    {
        foreach (var p in phrases)
            // («بعد هم‌زمان …»: «بعد»، and at the same time)
            if (Is(at, p, end) && !(p.Length > 1 && p[^1] == "هم" && at + p.Length < Tokens.Count && Tokens[at + p.Length].Word == "زمان")) return p.Length;
        return 0;
    }

    /// <summary>The same word, or one with a plural, ezafe or pronoun ending («فرم» ↔ «فرمها»).</summary>
    public static bool SameWord(string a, string b)
    {
        if (a == b || Lexicon.Singular(a) == Lexicon.Singular(b)) return true;
        // («کارپردازها» for «کارپردازان»)
        if (a.Length == b.Length && a.Length > 6 && a[..^2] == b[..^2] && a[^2..] is "ها" or "ان" && b[^2..] is "ها" or "ان") return true;
        var (longer, shorter) = a.Length >= b.Length ? (a, b) : (b, a);
        if (shorter.Length < 3 || !longer.StartsWith(shorter, StringComparison.Ordinal)) return false;
        // («مالیات» is no «مالی»، «عملیات» no «عملی»: the plural is of nouns, never of what ends with «ی»)
        if (shorter[^1] == 'ی' && longer.Length == shorter.Length + 2 && longer.EndsWith("ات", StringComparison.Ordinal)) return false;
        return longer[shorter.Length..] is "ها" or "های" or "هایی" or "ی" or "یی" or "ش" or "اش" or "شان" or "ان" or "ات" or "ه";
    }

    private static readonly HashSet<string> Endings = Lexicon.Set("ها های هایی ی ای اش شان");

    /// <summary>
    /// Where the words of a phrase stand one after another (endings written apart — «پرونده‌ها» — may stand between them):
    /// the first and last word of each place.
    /// </summary>
    public List<(int From, int To)> Find(string? phrase)
    {
        var words = ComposerText.Words(phrase).Select(Lexicon.Read).Where(w => !Endings.Contains(w)).ToArray();
        var found = new List<(int, int)>();
        if (words.Length == 0) return found;
        for (var i = 0; i < Tokens.Count; i++)
        {
            var at = i;
            var k = 0;
            while (k < words.Length && at < Tokens.Count)
            {
                if (SameWord(Tokens[at].Word, words[k])) { k++; at++; continue; }
                if (k > 0 && Endings.Contains(Tokens[at].Word)) { at++; continue; }
                break;
            }
            if (k == words.Length) { found.Add((i, at - 1)); i = at - 1; }
        }
        return found;
    }

    public bool Says(string? phrase) => Find(phrase).Count > 0;

    /// <summary>The share (0–1) of a label's telling words that the text, or some of its words, holds.</summary>
    public double Covers(string? phrase, IEnumerable<int>? within = null)
    {
        var words = ComposerText.Words(phrase).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w)).Distinct().ToList();
        if (words.Count == 0) return 0;
        var have = (within is null ? Tokens.Select(t => t.Word) : within.Select(i => Tokens[i].Word)).ToHashSet(StringComparer.Ordinal);
        return (double)words.Count(w => have.Contains(w) || have.Any(t => SameWord(t, w))) / words.Count;
    }

    /// <summary>The text from one word to another, as written.</summary>
    public string Raw(int from, int to) => PersianText.Clean(Source[Tokens[Math.Min(from, to)].Start..Tokens[Math.Max(from, to)].End]);

    public string Raw(IReadOnlyList<int> at) => at.Count == 0 ? "" : Raw(at[0], at[^1]);

    /// <summary>The part of the text a word is in: 0 the description, n the n-th later instruction.</summary>
    public int PartOf(int token) => _parts.FindLastIndex(start => Tokens[token].Start >= start) + 1;

    public Clause ClauseAt(int token) => Clauses[_clause[token]];

    /// <summary>The sentence a token is in, words no clause holds («و» between two) included.</summary>
    public int SentenceOf(int token) => _sentence[token];

    // ================================================================== sentences and stages

    private static readonly string[][] StageWords = Lexicon.Phrases("مرحله", "گام", "فاز", "قدم", "ماده", "بند", "تبصره", "قسمت");
    private static readonly HashSet<string> Letters = Lexicon.Set("الف ب پ ت ج د ه و ز");
    /// <summary>Where each stage's number is («ماده ۳» → its stage), for what refers to it («مشمول ماده ۳ نیستند»).</summary>
    private readonly Dictionary<(string Word, string Number), int> _stageOf = [];
    private static readonly HashSet<string> Ordinals =
        Lexicon.Set("اول دوم سوم چهارم پنجم ششم هفتم هشتم نهم دهم یازدهم دوازدهم یک دو سه چهار پنج شش هفت هشت نه ده نخست اخر پایانی");

    private static bool Ends(string before) => before.AsSpan().IndexOfAny("\n.!?؟؛;•▪●") >= 0;

    /// <summary>How many words one sentence has at most: some three times the longest a person writes. What is read of a sentence is held against its other words, so one of
    /// thousands of words would take minutes.</summary>
    private const int LongestSentence = 400;

    /// <summary>The sentence of each word, and its stage: a line that starts with «۱.»، «۲-۱)» or «مرحله ۲:» starts one.</summary>
    private (int[] Sentence, int[] Stage) Sentences()
    {
        var sentence = new int[Tokens.Count];
        var stage = new int[Tokens.Count];
        int s = 0, n = 0, together = -1, numbered = -1, began = 0;
        for (var i = 0; i < Tokens.Count; i++)
        {
            // «۱. اعلام نیاز»: the mark after a stage's number ends nothing
            // («(نوع مرخصی: استحقاقی، استعلاجی؛ از تاریخ؛ تا تاریخ)»: nor do the semicolons inside brackets)
            var first = i == 0 || (Ends(Tokens[i].Before) && i != numbered && !(Tokens[i].InParens && Tokens[i - 1].InParens && !Ends(Tokens[i].Before.Replace("؛", "").Replace(";", ""))));
            // (words without any end: what is told is over long before; at the next «و» or comma, or right there)
            var long0 = !first && i - began >= LongestSentence && (Tokens[i].Comma || Tokens[i].Word == "و" || i - began >= LongestSentence + 40);
            if (i > 0 && first || long0) (s, began) = (s + 1, i);
            // the stages are the description's: what is said later speaks of them
            if (PartOf(i) > 0) { sentence[i] = s; stage[i] = 0; continue; }
            if (first && Marker(i) is var (length, part) && length > 0)
            {
                n++;
                numbered = i + length;
                if (!Tokens[i].Number) _stageOf[(Tokens[i].Word, length > 1 ? Tokens[i + length - 1].Word : "")] = n;
                else if (length == 1) foreach (var called in new[] { "بند", "مورد", "ردیف", "شماره", "مرحله", "گام", "قسمت" }) _stageOf.TryAdd((called, Tokens[i].Word), n);
                if (part && together >= 0) _parallelParts.Add(n);
                else
                {
                    // «مرحله دوم: دو کار هم‌زمان» and then its parts «۲-۱)»، «۲-۲)»
                    together = -1;
                    for (var j = i + length; j < Tokens.Count && (j == i + length || !Ends(Tokens[j].Before)); j++)
                        if (Starts(j, Lexicon.Together) > 0) together = n;
                }
            }
            // the words of the number itself belong to its line
            sentence[i] = s;
            stage[i] = n;
        }
        return (sentence, stage);
    }

    /// <summary>How many words at <paramref name="i"/> number a stage («۱)»، «مرحلهٔ دوم:»), and whether it numbers a part of
    /// one («۲-۱)»); 0 for none.</summary>
    private (int Length, bool Part) Marker(int i)
    {
        string Next(int j) => j < Tokens.Count ? Tokens[j].Before : "\n";
        static bool Closes(string before) => before.AsSpan().IndexOfAny(".)-–—:：") >= 0;
        if (i > 0 && !Tokens[i].Line) return (0, false);
        var t = Tokens[i];
        if (t.Number && t.Word.Length <= 2)
        {
            if (i + 1 < Tokens.Count && Tokens[i + 1].Number && Tokens[i + 1].Word.Length <= 2 && Next(i + 1) is "-" or "–" or "." && Closes(Next(i + 2))) return (2, true);
            if (Closes(Next(i + 1))) return (1, false);
        }
        // «تبصره: …»
        if (t.Word == "تبصره" && Closes(Next(i + 1))) return (1, false);
        if (Starts(i, StageWords) is > 0 and var n && i + n < Tokens.Count && (Tokens[i + n].Number || Ordinals.Contains(Tokens[i + n].Word) || (t.Word is "بند" or "قسمت" && Letters.Contains(Tokens[i + n].Word))))
            return Closes(Next(i + n + 1)) || Next(i + n + 1).Contains('(') || Next(i + n + 1).Contains('\n') ? (n + 1, false) : (0, false);
        return (0, false);
    }

    /// <summary>The stage a reference in the text names («ماده ۳»، «بند ۲»), and how many words it takes.</summary>
    public (int Stage, int Length)? StageAt(int i)
    {
        if (i + 1 >= Tokens.Count || Starts(i, StageWords) == 0 && Word(i) is not ("مورد" or "ردیف" or "شماره")) return null;
        return Tokens[i + 1].Before.Length == 0 && StageOf(Tokens[i].Word, Tokens[i + 1].Word) is { } n ? (n, 2) : null;
    }

    private int? StageOf(string word, string number) =>
        _stageOf.TryGetValue((word, number), out var n) || word is "مورد" or "ردیف" or "شماره" or "بند" or "گام" or "مرحله" && (_stageOf.TryGetValue(("مرحله", number), out n) || _stageOf.TryGetValue(("ردیف", number), out n)) ? n : null;

    /// <summary>The stages some words name together («ردیف‌های ۳ و ۴»، «مرحلهٔ ۵ یا ۶»).</summary>
    public List<int> StagesAt(IReadOnlyList<int> at)
    {
        var found = new List<int>();
        for (var k = 0; k + 1 < at.Count; k++)
        {
            var word = Word(at[k]);
            if (Starts(at[k], StageWords) == 0 && word is not ("مورد" or "ردیف" or "شماره") && Lexicon.Singular(word) == word) continue;
            word = Lexicon.Singular(word);
            var j = k + 1;
            while (j < at.Count && Word(at[j]) is "های" or "ها" or "ی") j++;
            for (; j < at.Count; j++)
            {
                if (Word(at[j]) is "و" or "یا" or "تا") continue;
                if (!(Tokens[at[j]].Number || Ordinals.Contains(Word(at[j]))) || StageOf(word, Word(at[j])) is not { } n) break;
                if (!found.Contains(n)) found.Add(n);
            }
        }
        return found;
    }

    // ================================================================== clauses

    private List<Clause> Split()
    {
        var clauses = new List<Clause>();
        Clause? block = null;
        var otherwise = false;
        var skipped = false;
        var i = 0;
        while (i < Tokens.Count)
        {
            var end = i;
            while (end < Tokens.Count && _sentence[end] == _sentence[i]) end++;
            var newStage = i == 0 || _stage[i] != _stage[i - 1];
            var start = i;
            // «هدف» over a paragraph: it and its paragraph say nothing to do; «شرح کار»: only a heading
            if (PartOf(i) > 0 || newStage || Tokens[i].Before.Count(ch => ch == '\n') > 1) skipped = false;
            if (PartOf(i) == 0 && HeadingAt(i + (newStage ? Marker(i).Length : 0), end) is { } heading)
            {
                skipped = heading == "aside";
                block = null;
                otherwise = false;
                clauses.Add(new Clause { Sentence = _sentence[i], Stage = _stage[i], At = [.. Enumerable.Range(i, end - i)], Title = newStage && _stage[i] > 0, Headed = true });
                i = end;
                continue;
            }
            if (PartOf(i) > 0)
            {
                // «۲. مهلت …»: a numbered list of instructions
                if (i > 0 && (Tokens[i].Line || PartOf(i) != PartOf(i - 1)) && Marker(i) is { Length: 1 } && Tokens[i].Number) start++;
                if (PartOf(i) != PartOf(Math.Max(0, i - 1)) || i == 0) { block = null; otherwise = false; }
            }
            else if (newStage) { start += Marker(i).Length; block = null; otherwise = false; }
            // «الف)»، «ب)»: a part of a stage, its own condition ends the one before
            else if (start + 1 < end && Tokens[start].Line && Tokens[start].Word is "الف" or "ب" or "ج" or "د" or "پ" && Tokens[start + 1].Before.AsSpan().IndexOfAny(")-–.:") >= 0) { start++; block = null; otherwise = false; }
            var before = clauses.Count;
            Sentence(start, end, newStage && PartOf(i) == 0, clauses, end < Tokens.Count && Tokens[end].Colon);
            // a condition that ends with «:» decides the lines after it («اگر مغایر بود:»)
            var opened = clauses.Count > before && clauses[^1].At.Count > 0 && end < Tokens.Count && Tokens[end].Colon && Tokens[end].Line;
            if (opened && clauses[^1] is { IsCondition: true } condition && clauses.Skip(before).All(c => c.IsCondition)) { block = condition; otherwise = false; }
            else if (opened && clauses.Count == before + 1 && clauses[^1] is { Otherwise: true, HasVerb: false }) { block = null; otherwise = true; clauses.RemoveAt(clauses.Count - 1); }
            else
                foreach (var c in clauses.Skip(before))
                {
                    if (block is not null && !c.IsCondition) c.Under ??= block;
                    if (otherwise && !c.IsCondition && c.Under is null) c.Otherwise = true;
                }
            if (skipped) foreach (var c in clauses.Skip(before)) c.Headed = true;
            i = end;
        }
        for (var c = 0; c < clauses.Count; c++) clauses[c].Index = c;
        return clauses;
    }

    /// <summary>A heading alone on its line: «aside» for one under which nothing to do is said, «body» for one that only introduces.</summary>
    private string? HeadingAt(int from, int end)
    {
        if (from >= end || end - from > 5 || !(from == 0 || Tokens[from].Line || from > 0 && Tokens[from - 1].Number) || end < Tokens.Count && !Tokens[end].Line) return null;
        return Starts(from, Lexicon.Aside, end) == end - from ? "aside" : Starts(from, Lexicon.Heading, end) == end - from ? "body" : null;
    }

    /// <summary>The clauses of a sentence, its conditions, and what stands under each.</summary>
    private void Sentence(int from, int end, bool title, List<Clause> all, bool opensLines)
    {
        if (from >= end)
        {
            return;
        }
        var sentence = _sentence[from];
        var stage = _stage[from];
        Clause New(IEnumerable<int> at, bool verb) => new()
        {
            Sentence = sentence, Part = PartOf(from), Stage = stage, At = [.. at], HasVerb = verb, Title = title && stage > 0, Bullet = Tokens[from].Bullet,
            Together = _parallelParts.Contains(stage),
        };

        // a labelled line: «مسئول: رئیس شعبه»; «فرم:» with its fields on the lines after it
        if (KeyOf(from, end, opensLines, !all.Any(c => c.HasVerb)) is { } key)
        {
            var value = Enumerable.Range(key.Next, end - key.Next).ToList();
            var labelled = New(value, value.Any(j => EndsClause(j, end)));
            labelled.Key = key.Kind;
            if (key.Kind == "when") labelled.IsCondition = true;
            all.Add(labelled);
            return;
        }

        // «برای حساب‌های راکد این کار را می‌کنیم: متصدی شعبه …»: what is before a colon only introduces what comes after
        for (var j = from + 1; j < end; j++)
            if (Tokens[j].Colon && !Tokens[j].InParens && Enumerable.Range(j, end - j).Any(k => EndsClause(k, end)) && (Enumerable.Range(from, j - from).Any(k => EndsClause(k, j)) || Opening(from, j) is ("if", _)))
            {
                if (Enters(from, j) && Listed(j, end))
                {
                    all.Add(New(Enumerable.Range(from, end - from), true));
                    return;
                }
                var first = all.Count;
                Sentence(from, j, title, all, false);
                var said = all.Count;
                Sentence(j, end, false, all, false);
                // «اگر پذیرایی لازم است: کارپردازان …»: what is before the colon decides what is after it
                if (all.Count > said && all.Skip(first).Take(said - first).All(c => c.IsCondition) && said > first)
                    foreach (var c in all.Skip(said)) { if (!c.IsCondition) c.Under ??= all[said - 1]; }
                // «دو کار هم‌زمان پیش می‌رود: …، و …»
                if (all.Skip(first).Take(said - first).Any(c => c.Together)) foreach (var c in all.Skip(said)) c.Together = true;
                return;
            }

        // by verbs
        var pieces = new List<Clause>();
        var start = from;
        for (var j = from; j < end; j++)
        {
            if (!EndsClause(j, end)) continue;
            var stop = j + 1;
            // what follows the verb in parentheses, after a colon or «یعنی» is still this clause's («ثبت می‌کند: شماره چک، مبلغ»)
            if (stop < end && (Tokens[stop].Opens || Tokens[stop].Colon || Tokens[stop].Word is "یعنی" or "شامل" || (Tokens[stop].Word == "با" && Word(stop + 1) is "این" or "اطلاعات")))
            {
                var last = stop;
                if (Tokens[stop].Opens) while (last < end && Tokens[last].InParens) last++;
                else last = end;
                if (!Enumerable.Range(stop, last - stop).Any(k => EndsClause(k, end))) stop = last;
            }
            pieces.Add(New(Enumerable.Range(start, stop - start), true));
            start = stop;
            j = stop - 1;
        }
        if (start < end)
        {
            // «میذاره تو سیستم»، «بیاد شعبه»: a place said after the verb is still the clause's
            var tail = Enumerable.Range(start, end - start).ToList();
            // («اگر رد کرد | برگردد به کارمند»: a verb of its own, its place said after it)
            var goes = tail.Any(k => Lexicon.Leads2.Contains(Word(k)) || Lexicon.Finite.Contains(Word(k)) && !Tokens[k].Quoted && !Tokens[k].InParens && !Lexicon.NounVerbs.Contains(Word(k)));
            if (goes && pieces.Count > 0) pieces.Add(New(tail, true));
            else if (pieces.Count > 0 && tail.Count <= 3 && !Tokens[start].Comma && Tokens[start].Before.Length == 0 && Word(start) is not ("و" or "ولی" or "اما" or "سپس" or "بعد" or "یا")) pieces[^1] = New(pieces[^1].At.Concat(tail), true);
            else pieces.Add(New(tail, false));
        }
        // «کد کارت را میزنه | تو سیستم و یه پیام …»: the place still belongs to the verb before it
        for (var p = 1; p < pieces.Count; p++)
            if (pieces[p].At is { Count: > 4 } led && Word(led[0]) == "در" && Tokens[led[0]].Before.Length == 0 && Word(led[1]) is "سیستم" or "سامانه" or "پرونده" or "فرم" or "دفتر" or "کارتابل" && Word(led[2]) == "و")
            {
                pieces[p - 1] = New(pieces[p - 1].At.Concat(led.Take(2)), true);
                pieces[p] = New(led.Skip(2), pieces[p].HasVerb);
            }
        // «چه همراه‌بانک داشته باشد چه نداشته باشد»: either way
        for (var p = 0; p + 1 < pieces.Count; p++)
            if (Either(pieces[p]) && Either(pieces[p + 1])) { _either.UnionWith(pieces[p].At.Concat(pieces[p + 1].At)); pieces.RemoveRange(p--, 2); if (p < -1 || pieces.Count == 0) break; }
        // «این کار را کسی انجام می‌دهد که عضو میز خدمت است»
        for (var p = 0; p + 1 < pieces.Count; p++)
            if (pieces[p].At.Any(i => Word(i) is "کسی" or "شخصی" or "فردی") && !pieces[p].At.Any(i => Word(i) == "که") && Word(pieces[p + 1].At[0]) == "که" && pieces[p + 1].At.Count <= 9) { pieces[p] = New(pieces[p].At.Concat(pieces[p + 1].At), true); pieces.RemoveAt(p + 1); }
        // «فرمی پر می‌کند که شماره کلید، … در آن است»
        for (var p = 0; p + 1 < pieces.Count; p++)
            if (pieces[p].At.Any(i => Word(i) is "فرمی" or "فرم") && pieces[p + 1].At is { Count: > 2 } held && Word(held[0]) == "که" && held.Any(i => Tokens[i].Comma)) { pieces[p] = New(pieces[p].At.Concat(held), true); pieces.RemoveAt(p + 1); }
        for (var p = 0; p < pieces.Count; p++)
            if (Gap(pieces[p]) is { } gap) { pieces.Insert(p + 1, New(pieces[p].At.Skip(gap), true)); pieces[p] = New(pieces[p].At.Take(gap), true); p++; }

        // «این نامه فقط در صورتی لازم است که …»: the condition of what was said before
        for (var p = 0; p + 1 < pieces.Count; p++)
            if (OnlyWhen(pieces[p]) is { } cut && Word(pieces[p + 1].At[0]) == "که" && pieces[p + 1].At.Count > 1)
            {
                var about = pieces[p].At.Take(cut).ToList();
                var opening = pieces[p].At.Skip(cut).Take(1);
                _forced.Add(pieces[p].At[cut]);
                pieces[p + 1] = New(opening.Concat(pieces[p + 1].At), true);
                // («نامهٔ فک رهن فقط وقتی لازم است که …» of a later instruction names the step)
                if (about.Count <= 4 && !about.Any(i => Lexicon.Work.Contains(Word(i)) || Lexicon.Jobs.Contains(Word(i))) && (PartOf(from) == 0 || about.Count == 0)) pieces.RemoveAt(p);
                else pieces[p] = New(about, true);
            }

        // «همان مدیری که تأیید کرده بود گزارش را …»، «قبل از این‌که پیمانکار معرفی شود، …»: a relative clause goes with the one
        // after it, once
        var whole = new List<Clause>();
        for (var p = 0; p < pieces.Count; p++)
        {
            if (p + 1 < pieces.Count && (Relative(pieces[p]) || EventOf(pieces[p])) && pieces[p + 1].HasVerb)
            {
                var joined = pieces[p].At.Concat(pieces[p + 1].At);
                // «پرداخت که انجام شد، | به همان همکاری که درخواست داده بود | خبر داده شود»
                if (p + 2 < pieces.Count && pieces[p + 2].HasVerb && Relative(pieces[p + 1]) && Word(pieces[p + 1].At[^1]) is "بود" or "بودند" && !Tokens[pieces[p + 2].At[0]].Comma) { joined = joined.Concat(pieces[p + 2].At); p++; }
                whole.Add(New(joined, true));
                p++;
            }
            else whole.Add(pieces[p]);
        }

        var result = Conditions(whole, end, New);
        // «بالای ۲۰ میلیون تومن باشه مدیر مالی هم باید تأیید کنه»: a condition without «اگر»
        for (var r = 0; r + 1 < result.Count; r++)
            if (result[r] is { HasVerb: true, IsCondition: false, IsTime: false, Under: null } c && Word(c.At[^1]) is "باشد" or "باشه" or "بود" or "شد" or "شود" or "بشه" or "باشند" && Compares(c) && c.At.Count <= 14
                // («تعداد باید بزرگ‌تر از صفر باشد و …»: how it must be, no case of it)
                && !c.At.Any(i => Word(i) is "باید" or "نباید")) c.IsCondition = true;
        for (var r = 0; r + 1 < result.Count; r++)
            if (result[r] is { HasVerb: true, IsCondition: false, IsTime: false, Under: null, Otherwise: false, At.Count: >= 2 and <= 6 } c && Supposed(c) && result[r + 1] is { HasVerb: true, IsCondition: false } then && Word(then.At[0]) != "و" && Orders(then)) c.IsCondition = true;
        Under(result, all, from, end, stage, sentence);
        all.AddRange(result.Where(c => c.At.Count > 0));
    }

    /// <summary>«رد کرد»، «ایراد داشت»، «درج حقوق خواسته بود»: something that may have been, said before what is then to be done.</summary>
    private bool Supposed(Clause c) => Starts(c.At[0], Lexicon.Leads) == 0 && !c.At.Any(i => Word(i) is "که" or "را" or "به" or "از" || Tokens[i].Number)
        && (Word(c.At[^1]) is "کرد" or "نکرد" or "شد" or "نشد" or "داد" or "نداد" or "داشت" or "نداشت" or "بود" or "نبود" && c.At.Any(i => Lexicon.Refusal.Contains(Word(i)) || Lexicon.Findings.Contains(Word(i)) || Lexicon.Approve.Contains(Word(i)))
            || Word(c.At[^1]) is "بود" && Word(c.At[^2]) is "خواسته" or "نخواسته" || Word(c.At[^1]) is "خواست" or "نخواست"
            // «هر کدام رد کردند، پیشنهاد برگردد»
            || Word(c.At[0]) is "هر" or "هرکدام" or "هرکدوم" or "هریک" or "هرکس" or "هرکی" or "یکیشون" or "یکیشان" && c.At.Any(i => Lexicon.Refusal.Contains(Word(i))));

    /// <summary>It says what is to be done («باید …»، «برگردد»، «تأیید کند»).</summary>
    private bool Orders(Clause c) => c.At.Any(i => Word(i) is "تمام" or "بسته" or "مختومه" or "تمومه" or "تمامه" or "منتفی") && Word(c.At[^1]) is "است" or "تمومه" or "تمامه" or "شود" or "میشود" || c.At.Any(i => Word(i) is "باید" or "برگردد" or "برگرده" or "برمیگرده" or "برگرداند") || Word(c.At[^1]) is "کند" or "کنه" or "کنند" or "کنن" or "بکنه" or "شود" or "بشه" or "بشود" or "برود" or "بره" or "بدهد" or "بده" or "بنویسه" or "بنویسد" or "ببینه";

    private readonly HashSet<int> _either = [];

    /// <summary>«چه … باشد»، not «چه کسی …».</summary>
    private bool Either(Clause c) => c.HasVerb && c.At.FindIndex(i => Word(i) == "چه") is >= 0 and var k && k + 1 < c.At.Count && OnlyLeads(c.At.Take(k).ToList())
        && Word(c.At[k + 1]) is not ("کسی" or "کسانی" or "چیزی" or "چیزهایی" or "روزی" or "کاری" or "قدر" or "وقت" or "وقتی" or "ساعتی" or "مدت" or "مدتی" or "نوع" or "نوعی" or "طور" or "زمانی" or "تاریخی" or "مبلغی" or "شد");

    /// <summary>A list of short items: commas between them, none a sentence of its own.</summary>
    private bool Listed(int from, int end)
    {
        var items = new List<int>();
        var start = from;
        for (var k = from + 1; k <= end; k++)
            if (k == end || (Tokens[k].Comma && !Tokens[k].InParens)) { items.Add(Enumerable.Range(start, k - start).Count(x => !Tokens[x].InParens)); start = k; }
        return items.Count >= 2 && items.All(n => n <= 8) && !Enumerable.Range(from, end - from).Any(k => Lexicon.Continuous.Contains(Word(k)));
    }

    /// <summary>The words up to a colon end with a verb that enters («این‌ها را بنویسد:», «ثبت می‌کند:»).</summary>
    private bool Enters(int from, int colon) =>
        Enumerable.Range(Math.Max(from, colon - 3), Math.Min(3, colon - from)).Any(k => Lexicon.Enter.Contains(Word(k)) || Word(k) is "بزنه" or "میزنه" or "بگوید" or "بگه");

    private static readonly string[][] OnlyIf = Lexicon.Phrases("فقط در صورتی", "تنها در صورتی", "فقط وقتی", "تنها وقتی", "فقط زمانی", "تنها زمانی", "فقط برای وقتی", "تنها برای وقتی", "فقط در حالتی", "فقط برای زمانی", "فقط هنگامی", "در صورتی", "وقتی", "زمانی");

    /// <summary>Where «فقط در صورتی … است» starts in a clause that goes on with «که …»; null when it does not say so.</summary>
    private int? OnlyWhen(Clause c)
    {
        if (!c.HasVerb || Word(c.At[^1]) is not ("است" or "هست" or "شود" or "گردد" or "دارد" or "میشود" or "میشه")) return null;
        for (var k = 0; k < c.At.Count; k++)
            if (Starts(c.At[k], OnlyIf) is > 0 and var n && k + n < c.At.Count && Word(c.At[k + n]) != "که" && c.At.Count - k - n <= 3) return k;
        return null;
    }

    /// <summary>«قبل از این‌که پیمانکار معرفی شود»: a clause that only places the next one.</summary>
    private bool EventOf(Clause c)
    {
        var k = 0;
        while (k < c.At.Count && Starts(c.At[k], Lexicon.Leads) is > 0 and var lead) k += lead;
        if (k >= c.At.Count || Math.Max(Starts(c.At[k], Lexicon.BeforeThat), Starts(c.At[k], Lexicon.AfterThat)) is not (> 0 and var n) || k + n >= c.At.Count) return false;
        return Word(c.At[k + n]) is "اینکه" or "انکه" || (Word(c.At[k + n]) is "این" or "ان" && k + n + 1 < c.At.Count && Word(c.At[k + n + 1]) == "که");
    }

    private static readonly string[][] PassingApproval = Lexicon.Phrases("پس از تایید", "بعد از تایید", "پس از موافقت", "پس از تصویب", "با تایید", "پس از اخذ تایید");

    /// <summary>«درخواست توسط … ثبت و پس از تأیید … به … ارجاع می‌شود»: the first verb is left out, and someone else follows.
    /// Where the second clause starts, or null.</summary>
    private int? Gap(Clause c)
    {
        if (!c.HasVerb) return null;
        for (var k = 2; k + 3 < c.At.Count; k++)
        {
            // («محل تحویل و شماره همراه توسط …»: a piece of information, not a verb left out)
            if (!Lexicon.Work.Contains(Word(c.At[k])) || Word(c.At[k + 1]) != "و" || Tokens[c.At[k]].InParens || Tokens[c.At[k]].Quoted || Lexicon.Data.Contains(Word(c.At[k - 1]))) continue;
            var rest = c.At.Skip(k + 2).ToList();
            if (rest.Any(i => Word(i) == "توسط" || Starts(i, PassingApproval) > 0)) return k + 1;
        }
        return null;
    }

    /// <summary>Takes the conditions out of the clauses that hold them.</summary>
    private List<Clause> Conditions(List<Clause> pieces, int end, Func<IEnumerable<int>, bool, Clause> make)
    {
        var result = new List<Clause>();
        List<int>? pending = null;
        foreach (var piece in pieces)
        {
            var at = pending is null ? piece.At : [.. pending, .. piece.At];
            var verb = piece.HasVerb;
            pending = null;
            var open = -1;
            for (var k = 0; k < at.Count && open < 0; k++) if (Opening(at[k], end) is not null) open = k;
            if (open < 0) { result.Add(make(at, verb)); continue; }
            var (kind, length) = Opening(at[open], end)!.Value;
            var lead = at.Take(open).ToList();
            // «… و اگر رد کرد …»: what is before «و» is a clause of its own, verb or not
            if (lead.Count > 1 && Word(lead[^1]) is "و" or "ولی" or "اما" && !OnlyLeads(lead)) { result.Add(make(lead.SkipLast(1), false)); lead = []; }
            var bare = OnlyLeads(lead);
            var rest = at.Skip(open + length).ToList();
            if (kind == "else")
            {
                var main = make((bare ? [] : lead).Concat(rest), verb);
                if (main.At.Count == 0) main = make(at.Skip(open).Take(length), false);
                main.Otherwise = true;
                result.Add(main);
                continue;
            }
            if (kind == "case")
            {
                // «در صورت تأیید، اداره مالی …»: the condition ends at the comma, else after its noun
                var cut = Noun(rest);
                var when = make(at.Skip(open).Take(length + cut), false);
                when.IsCondition = true;
                var after = rest.Skip(cut).ToList();
                result.Add(when);
                // in the middle («مدیر بالاتر در صورت نیاز تأیید می‌کند») or after what it decides
                var main = (bare ? [] : lead).Concat(after).ToList();
                if (main.Count == 0) continue;
                var said = make(main, verb && after.Count > 0);
                if (after.Count == 0) { said.Under = when; result.Insert(result.Count - 1, said); }
                else result.Add(said);
                continue;
            }
            // «مبلغ فاکتور اگر ده میلیون تومان یا بیشتر بود …»: what is compared comes first
            if (kind == "if" && lead.Count is >= 1 and <= 5 && Lexicon.IsData([.. lead.SkipWhile(i => Starts(i, Lexicon.Leads) > 0).Select(i => Word(i))]) && !lead.Any(i => Word(i) is "را" or "به")
                && at.Skip(open + length).Take(9).Any(i => Tokens[i].Number || IsNumberWord(Word(i)))) { open = 0; lead = []; bare = true; _late.Add(at[0]); }
            // «اگر …»: the clause up to its verb is the condition; words before it belong to what it decides
            var condition = make(at.Skip(open), verb);
            condition.Negated = kind == "unless";
            if (kind == "when" || (kind != "unless" && IsTimeOnly(condition, open < at.Count ? at[open] : at[0]))) condition.IsTime = true;
            else condition.IsCondition = true;
            // «رئیسش اگه اجازه داد …»، «کارشناس حقوقی اگه ایراد گرفت …»: whoever is before «اگر» decides that
            if (!bare && kind == "if" && lead.Count <= 6 && Outcome(condition) && !lead.Any(i => Word(i) is "را" or "به"))
            {
                var decides = make(lead, false);
                decides.Decides = true;
                result.Add(decides);
                result.Add(condition);
                continue;
            }
            result.Add(condition);
            if (!bare) pending = lead;
        }
        if (pending is not null)
        {
            // «رئیس شعبه تأیید می‌کند، اگر مبلغ …»: said before its condition
            var said = make(pending, false);
            var condition = result.FindLastIndex(c => c.IsCondition || c.IsTime);
            if (result[condition].IsCondition) said.Under = result[condition];
            result.Insert(condition, said);
        }
        return result;
    }

    /// <summary>A short condition on what somebody decides or finds («اجازه داد»، «رد کرد»، «ایراد گرفت»).</summary>
    private bool Outcome(Clause c) => c.At.Count <= 6 && c.At.Any(i => Lexicon.Approve.Contains(Word(i)) || Lexicon.Refusal.Contains(Word(i)) || Lexicon.Findings.Contains(Word(i))) && !c.At.Any(i => Tokens[i].Number);

    /// <summary>How many words the noun after «در صورت» takes: up to the comma, else the noun and what goes with it.</summary>
    private int Noun(List<int> rest)
    {
        for (var k = 1; k < rest.Count && k <= 8; k++)
            if (Tokens[rest[k]].Comma) return k;
        var cut = Math.Min(1, rest.Count);
        if (rest.Count > 1 && Word(rest[0]) is "عدم" or "وجود" or "بروز" or "داشتن" or "مشاهده" or "نبود" or "کمبود" or "کسری") cut = 2;
        // («در صورت تأمین بودجه | کارمند را …»)
        if (rest.Count > 2 && Word(rest[0]) == "تامین" && Word(rest[1]) is "بودجه" or "اعتبار" or "منابع" or "وجه" or "مالی") cut = 2;
        while (cut < rest.Count && Word(rest[cut]) is "نهایی" or "اولیه" or "شدن" or "بودن" or "نبودن" or "درخواست" or "مدارک" or "ان" or "در" or "نقص") cut++;
        // («در صورت خارجی بودن سفر | شماره گذرنامه لازم است», where «نوع سفر» is entered: of what it is said)
        if (cut > 1 && cut < rest.Count && Word(rest[cut - 1]) is "بودن" or "نبودن" && Enumerable.Range(1, rest[0]).Any(i => Word(i) == Word(rest[cut]) && Word(i - 1) is "نوع" or "وضعیت" or "محل" or "گروه")) cut++;
        return cut;
    }

    /// <summary>Openings of what comes when the rest is over.</summary>
    private static readonly string[][] AfterAll = Lexicon.Phrases("سپس", "بعد", "بعدش", "پس از ان", "بعد از ان", "در اخر", "در پایان", "در نهایت", "در انتها", "نهایتا", "اخر سر", "اخرش");

    private void Under(List<Clause> result, List<Clause> all, int from, int end, int stage, int sentence)
    {
        Clause? current = null;
        var decided = false;
        var other = false;
        var together = Enumerable.Range(from, end - from).Any(j => Starts(j, Lexicon.Together, end) > 0);
        for (var r = 0; r < result.Count; r++)
        {
            var c = result[r];
            // «… هم‌زمان نظر می‌دهند | و در آخر معاون شعبه تصمیم می‌گیرد»: what is said to come after it does
            if (together && r > 0 && c.At.Count > 0 && !c.At.Any(i => Starts(i, Lexicon.Together) > 0) && Enumerable.Range(0, Math.Min(2, c.At.Count)).Any(k => (k == 0 || Word(c.At[0]) == "و") && Starts(c.At[k], AfterAll) > 0) && result.Take(r).Any(x => x.Together)) together = false;
            c.Together |= together;
            if (c.IsTime) continue;
            if (c.IsCondition) { current = c; decided = false; other = false; continue; }
            // «…، ولی در هر صورت مدیر بازاریابی تأیید می‌کند»: whichever way it went
            if (c.At.Count > 2 && Enumerable.Range(0, Math.Min(3, c.At.Count)).Any(k => Starts(c.At[k], EitherWay) > 0)) { c.Under = null; c.Otherwise = false; decided = true; current = null; other = false; continue; }
            if (c.Otherwise) other = true;
            if (c.Under is not null || c.Otherwise) { decided = true; continue; }
            // («…، وگرنه به مشتری ایمیل می‌شود و کار تمام است»: both)
            if (other) { c.Otherwise = true; c.Loose = current is not null && Resumes(c); continue; }
            if (current is not null)
            {
                // «اگر … باشد و … نداشته باشد رئیس …»: a second condition joined to the first
                if (!decided && c.HasVerb && (r + 1 >= result.Count || !result[r + 1].IsCondition) && Joined(c) && (r + 1 < result.Count || result.Take(r).Any(x => !x.IsCondition && !x.IsTime) || all.Count > 0)) { c.IsCondition = true; c.Under = current; continue; }
                c.Under = current;
                c.Loose = decided && Resumes(c);
                decided = true;
            }
            c.Inline = Compares(c);
        }
        if (current is null || decided) return;
        // a condition nothing follows decides what was said before it: in its sentence, else in its stage
        var before = result.TakeWhile(c => c != current).LastOrDefault(c => !c.IsCondition && !c.IsTime);
        if (before is null && !result.Any(c => !c.IsCondition && !c.IsTime))
            before = all.LastOrDefault(c => !c.IsCondition && !c.IsTime && c.Key is null && !c.Bullet && c.Stage == stage && c.Part == PartOf(from) && (stage > 0 || c.Sentence == sentence - 1));
        if (before is not null) before.Under ??= current;
    }

    /// <summary>«مسئول: …»: the kind of a labelled line and where its value starts.</summary>
    private (string Kind, int Next)? KeyOf(int from, int end, bool opensLines, bool top)
    {
        foreach (var (kind, phrases) in Lexicon.Keys)
            foreach (var w in phrases)
            {
                if (!Is(from, w, end)) continue;
                // «از: …»، «به: …» are the head of a letter only over its text
                if (kind == "letter" && (!top || _stage[from] > 0 || from > 0 && !Tokens[from].Line || from + w.Length >= end || !Tokens[from + w.Length].Colon)) continue;
                // «موضوع: …» names the process only on top
                if (kind == "name" && _stage[from] > 0) continue;
                var next = from + w.Length;
                if (next == end) { if (opensLines) return (kind, next); continue; }
                if (Tokens[next].Colon || Tokens[next].Before.Contains('=')) return (kind, next);
                // «فرم جداگانه «صورت‌جلسه مصاحبه» با این فیلدها: …»
                if (kind == "fields" && Tokens[from].Line && Enumerable.Range(next, Math.Min(end - next, 9)).FirstOrDefault(j => Tokens[j].Colon, -1) is > 0 and var colon
                    && !Enumerable.Range(from, colon - from).Any(j => EndsClause(j, end))) return (kind, colon);
            }
        return null;
    }

    private static readonly string[][] EitherWay = Lexicon.Phrases("در هر صورت", "در هر حال", "در هر دو صورت", "در هر دو حالت", "به هر حال");

    /// <summary>The verb of a clause ends at this word.</summary>
    private bool EndsClause(int i, int end)
    {
        var w = Tokens[i].Word;
        if (Tokens[i].Quoted) return false;
        // «نتیجهٔ احراز (احراز شد، احراز نشد)»: what is in parentheses says nothing of its own
        if (Tokens[i].InParens && Enumerable.Range(Math.Max(0, i - 40), Math.Min(40, i)).LastOrDefault(j => _sentence[j] == _sentence[i] && !Tokens[j].InParens, -1) >= 0) return false;
        // «تعداد نفرات، خانه شخصی دارد (بله/خیر) و شهر محل خدمت را می‌نویسد»: a question with its answers, among what is written
        if (i + 1 < end && !Tokens[i].InParens && Tokens[i + 1].InParens && Word(i + 1) is "بله" or "خیر" or "بلی" or "اری") return false;
        // «جنبهٔ حقوقی دارد یا نه را ثبت می‌کند»: a question inside the clause; «نگاه می‌کنه چک برگشتی داره یا نه»: it ends with «نه»
        if (Word(i + 1) == "یا" && Word(i + 2) is "نه" or "خیر") return false;
        // (… and «… است یا نه ثبت می‌کند» goes on to its verb)
        if (w is "نه" or "خیر" && Word(i - 1) == "یا" && i > 1 && (Lexicon.Finite.Contains(Word(i - 2)) || Lexicon.JoinedVerb(Word(i - 2))))
            return i + 1 >= end || Word(i + 1) is not ("را" or "،") && !Tokens[i + 1].Comma && !(Lexicon.Work.Contains(Word(i + 1)) && (Lexicon.Continuous.Contains(Word(i + 2)) || Lexicon.Finite.Contains(Word(i + 2)) || Lexicon.JoinedVerb(Word(i + 2))));
        // «برود برای تأیید مدیر امور شعب»، «برگردد دست خود کارمند»: where it goes is still said
        if (Lexicon.Leads2.Contains(w) && i + 1 < end && Tokens[i + 1].Before.Length == 0 && Word(i + 1) is "به" or "برای" or "دست" or "نزد" or "پیش" or "سمت" or "سراغ") return false;
        // «موضوع به اداره بازرسی اطلاع داده شده و رسیدگی خاتمه می‌یابد»، «مدارک را با اصل تطبیق داده و مانده را درج می‌کند»
        if (Lexicon.Done.Contains(w) && i + 2 < end && (Word(i + 1) == "و" || Tokens[i + 1].Comma) && Participle(i, end)) return true;
        // «میره اداره بازرسی»: where it goes comes after the spoken verb
        if (Lexicon.Goes.Contains(w)) return i + 1 >= end || Tokens[i + 1].Before.Length > 0 || Word(i + 1) is "و" or "تا" or "که";
        if (i > 0 && Lexicon.Continuous.Contains(Tokens[i - 1].Word) && _sentence[i] == _sentence[i - 1] && Tokens[i].Before.Length == 0)
            return (!Lexicon.Modal.Contains(w) || Lexicon.Wants.Contains(w) || i + 1 >= end || Tokens[i + 1].Comma)
                && !(i > 1 && i + 1 < end && w is "باشد" or "باشند" && Lexicon.Duty.Contains(Tokens[i - 2].Word));
        // «… میخواد، بعد …»: nothing follows it that it could be the modal of
        if (Lexicon.JoinedVerb(w)) return !(w.StartsWith("می", StringComparison.Ordinal) || w.StartsWith("نمی", StringComparison.Ordinal)) || w[(w[0] == 'ن' ? 3 : 2)..] is var stem && (!Lexicon.Modal.Contains(stem) || Lexicon.Wants.Contains(stem)) || i + 1 >= end || Tokens[i + 1].Comma;
        // «اگر اشتباه نبوده، به متصدی خبر داده شود»، «اگر اشتباه بوده همان متصدی تماس می‌گیرد»: a perfect without «است» closes its condition
        if (i > 0 && i + 1 < end && (w is "بوده" or "نبوده" or "داشته" or "نداشته" || Lexicon.Done.Contains(w) || w[0] == 'ن' && Lexicon.Done.Contains(w[1..])) && (Tokens[i + 1].Comma || w is "بوده" or "نبوده" && Word(i + 1) is not ("و" or "یا" or "که" or "اند" or "ام" or "ایم") && !Lexicon.Finite.Contains(Word(i + 1))) && Wondered(i)) return true;
        if (!Lexicon.Finite.Contains(w)) return false;
        // «موظف است گزارش را ثبت نماید»، «سه روز فرصت دارد که تأیید کند»: the real verb comes after
        if (i > 0 && i + 1 < end && Lexicon.Duty.Contains(Tokens[i - 1].Word) && (w is "است" or "هست" or "هستند" or "نیست" or "نیستند" || (w is "دارد" or "دارند" or "داره" or "دارن" && Word(i + 1) is "که" or "تا"))) return false;
        if (w is "نیست" or "نداره" or "ندارد" && i > 0 && Tokens[i - 1].Word is "لازم" or "نیازی" or "نیاز" or "ضرورتی" && i + 2 < end && Tokens[i + 1].Before.Length == 0 && Word(i + 1) is not ("و" or "که" or "ولی" or "اما") && Enumerable.Range(i + 1, end - i - 1).Any(k => Lexicon.Finite.Contains(Word(k)) || Lexicon.JoinedVerb(Word(k)))) return false;
        // «تاریخ رفت»: a past verb right after such a noun is its name, not what happened
        if (i > 0 && Lexicon.NounVerbs.Contains(w) && Tokens[i].Before.Length == 0 && Lexicon.Data.Contains(Tokens[i - 1].Word)) return false;
        // «… و رسید تحویل را»: such a verb with a word right after it is a noun
        if (w == "رسید" && i > 0 && (Word(i - 1) is "و" or "تصویر" or "شماره" || !Enumerable.Range(Math.Max(0, i - 5), Math.Min(5, i)).Any(j => _sentence[j] == _sentence[i] && Word(j) is "به" or "از" or "که" or "وقتی" or "تا")
            && Enumerable.Range(i + 1, Math.Max(0, Math.Min(end, i + 6) - i - 1)).Any(j => Word(j) == "را")) && i + 1 < end && Tokens[i + 1].Before.Length == 0 && Word(i + 1) is not ("و" or "که" or "تا" or "یا")) return false;
        // «اگر کالا سالم بود رسید صادر می‌شود»: a receipt that is issued, after the verb of the condition
        if (Receipt(i, end)) return false;
        // «کارشناس خرید رسید پیوست می‌کند»: a receipt that is handed in, said without «را» («… به انبار رسید» came there)
        if (w == "رسید" && i > 0 && i + 2 < end && Tokens[i].Before.Length == 0 && Tokens[i + 1].Before.Length == 0 && Word(i + 1) is "پیوست" or "بارگذاری" or "ضمیمه" or "اسکن" or "صادر"
            && !Enumerable.Range(Math.Max(0, i - 5), Math.Min(5, i)).Any(j => _sentence[j] == _sentence[i] && Word(j) is "به" or "وقتی" or "که" or "اگر")) return false;
        // «قرار شد به ستاد فرستاده شود»: what was decided follows
        if (i > 0 && Word(i - 1) == "قرار" && i + 2 < end && !Tokens[i + 1].Comma) return false;
        // «داده شده است»: the last of a run of verbs ends it; «ایراد داشت برگردد …» are two
        return i + 1 >= end || !(Lexicon.Finite.Contains(Tokens[i + 1].Word) && Tokens[i + 1].Before.Length == 0) || Receipt(i + 1, end) || (w is not ("شده" or "کرده") && (Word(i + 1) is "تمومه" or "تمامه" or "برگردد" or "برگردند" or "بازگردد" or "برگرده" or "برمیگرده" or "برمیگردد" || Lexicon.Does(Word(i + 1)) && w is "بود" or "بودند" or "نبود" or "نبودند" or "باشد" or "باشند" or "نباشد" or "نباشند" or "باشه" or "نباشه" or "داشت" or "داشتند" or "نداشت" or "نداشتند" or "دارد" or "ندارد" or "داره" or "نداره" or "است" or "هست" or "نیست" or "شد" or "نشد" or "شود" or "نشود" or "بشود" or "بشه" or "نشه" or "کرد" or "نکرد"));
    }

    /// <summary>«رسید» right after a verb and before what is done with it is a receipt («اگر کالا سالم بود رسید صادر می‌شود»), not a verb.</summary>
    private bool Receipt(int i, int end) => Word(i) == "رسید" && i > 0 && i + 2 < end && Tokens[i].Before.Length == 0 && Tokens[i + 1].Before.Length == 0
        && (Lexicon.Finite.Contains(Word(i - 1)) || Lexicon.JoinedVerb(Word(i - 1))) && Word(i + 1) is "صادر" or "ثبت" or "تحویل" or "انبار" or "چاپ" or "موقت" or "نهایی" or "بارگذاری" or "تایید" or "امضا";

    /// <summary>The words before this one, back to a comma or the start of the sentence, open with «اگر».</summary>
    private bool Wondered(int i)
    {
        var from = i;
        while (from > 0 && i - from < 10 && _sentence[from - 1] == _sentence[i] && !Tokens[from].Comma) from--;
        while (from < i && Word(from) is "و" or "ولی" or "اما" or "حالا" or "حال") from++;
        // («می‌خوام | وقتی یکی رمزش رو فراموش کرده، متصدی باجه …»)
        while (from < i && (Lexicon.JoinedVerb(Word(from)) || Lexicon.Continuous.Contains(Word(from)) || Word(from) is "خوام" or "خواهم" or "خوایم" or "خواهیم" or "که" or "سلام")) from++;
        return Starts(from, Lexicon.If, i) > 0 || Word(from) is "وقتی" && Tokens[i + 1].Comma;
    }

    /// <summary>A participle that is this clause's verb («… را تطبیق داده و …»), not a word about a noun («اقدام انجام‌شده و تاریخ»)
    /// nor of a clause about who does something («همان کسی که … بررسی نموده»).</summary>
    private bool Participle(int i, int end)
    {
        var from = i;
        while (from > 0 && _sentence[from - 1] == _sentence[i] && !(Lexicon.Finite.Contains(Word(from - 1)) && Tokens[from].Before.Length + (Word(from) is "و" ? 1 : 0) > 0)
            && !(Word(from - 1) is "بود" or "بودند" && Lexicon.Done.Contains(Word(from - 2)))) from--;
        var said = Enumerable.Range(from, i - from).ToList();
        if (said.Any(j => Word(j) == "که") || said.Count < 3) return false;
        // the clause goes on to a verb of its own
        if (!Enumerable.Range(i + 2, Math.Max(0, end - i - 2)).Any(j => Lexicon.Continuous.Contains(Word(j)) || Lexicon.Finite.Contains(Word(j)) || Lexicon.JoinedVerb(Word(j)))) return false;
        if (Word(i) == "شده") return Word(i - 1) is "داده" or "رسانده" or "فرستاده" or "گذاشته" or "سپرده" or "گرفته";
        return said.Any(j => Word(j) == "را") && (i == 0 || Lexicon.Work.Contains(Word(i - 1)) || Word(i - 1) is "تطبیق" or "انجام" or "قرار") && Word(i) is "داده" or "کرده" or "نموده" or "گرفته";
    }

    /// <summary>«همان کسی که … بود»، «کارشناسی که خبر را ثبت کرده بود»: a clause about who does the next.</summary>
    private bool Relative(Clause c)
    {
        for (var k = 0; k < c.At.Count; k++)
        {
            if (Opening(c.At[k], int.MaxValue) is not null) return false;
            if (k == 0 || Word(c.At[k]) != "که") continue;
            // «بعد میره روابط عمومی که متن نهایی را بنویسن»: what it goes there for
            if (c.At.Take(k).Any(i => Lexicon.Goes.Contains(Word(i)) || Lexicon.Leads2.Contains(Word(i)))) return false;
            if (c.At.Count - k > 3 && Lexicon.Done.Contains(Word(c.At[^2])) && Lexicon.Finite.Contains(Word(c.At[^1])) && Word(c.At[^1]) is not ("بود" or "بودند" or "است" or "باشد" or "باشند" or "شد" or "شود" or "شده")) return false;
            if (Word(c.At[k - 1]) is "این" or "ان" or "کند" or "کنه" or "صورتی" || Tokens[c.At[k]].Before.Length > 0) return false;
            // «همان کسی که برآورد کرده تغییر را اجرا می‌کند»: the relative clause ended before, and this is whole
            return !Enumerable.Range(k + 1, Math.Max(0, c.At.Count - k - 3)).Any(j => IsVerb(Word(c.At[j])) && !Enumerable.Range(j + 1, c.At.Count - j - 1).All(x => IsVerb(Word(c.At[x]))));
        }
        return false;
    }

    private static bool IsVerb(string w) =>
        Lexicon.Done.Contains(w) || Lexicon.Goes.Contains(w) || Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w);

    /// <summary>A condition opens at this word: «if» with a clause of its own, «case» with a noun, «else».</summary>
    private (string Kind, int Length)? Opening(int i, int end)
    {
        if (_forced.Contains(i)) return ("if", 1);
        if (Starts(i, Lexicon.Else, end) is > 0 and var e) return ("else", e);
        if (Starts(i, Lexicon.Unless, end) is > 0 and var u && !(Word(i) == "غیر" && Word(i + 1) != "از")) return ("unless", u);
        if (Starts(i, Lexicon.Whenever, end) is > 0 and var ever) return ("when", ever);
        if (Starts(i, Lexicon.If, end) is > 0 and var f) return ("if", f);
        // «به شرط تأیید مدیر مالی» needs his approval first: what it says is an order, not a condition
        if (Starts(i, Lexicon.InCase, end) is > 0 and var c && i + c < Tokens.Count && !Lexicon.NotCase.Contains(Tokens[i + c].Word)
            && !(Starts(i, Lexicon.Given, end) > 0 && Lexicon.Approve.Contains(Tokens[i + c].Word))) return ("case", c);
        return null;
    }

    /// <summary>«وقتی هر دو تمام شد»: when, not whether.</summary>
    private bool IsTimeOnly(Clause c, int at) =>
        Starts(Word(at) is "فقط" or "تنها" ? at + 1 : at, Lexicon.When) > 0 && !Compares(c) && !c.At.Any(i => Lexicon.Negative.Contains(Tokens[i].Word))
        && (c.At.Any(i => Lexicon.Finished.Contains(Tokens[i].Word)) || !(Word(c.At[^1]) is "است" or "باشد" or "بود" or "باشه" or "هست" or "دارد" or "داشت"));

    /// <summary>Most openings one after another («و سپس در پایان …»); more of them open nothing, and are not gone over again for every word.</summary>
    public const int MaxLeads = 12;
    /// <summary>No phrase of the word lists is longer.</summary>
    public const int MaxPhrase = 8;

    /// <summary>Only words a clause may start with («و»، «سپس»، «در نهایت»).</summary>
    public bool OnlyLeads(IReadOnlyList<int> at)
    {
        var k = 0;
        for (var leads = 0; k < at.Count; leads++)
        {
            if (leads == MaxLeads) return false;
            var run = k;
            while (run + 1 < at.Count && run < k + MaxPhrase && at[run + 1] == at[run] + 1) run++;
            var n = Starts(at[k], Lexicon.Leads, at[run] + 1);
            if (n == 0) return false;
            k += n;
        }
        return true;
    }

    /// <summary>A second condition joined to the first with «و/یا»: a verb without «می» or «باید».</summary>
    private bool Joined(Clause c) =>
        c.At.Count > 1 && Word(c.At[0]) is "و" or "یا" && c.At.Count <= 4 && c.At.Any(i => Lexicon.Refusal.Contains(Tokens[i].Word) || Lexicon.Findings.Contains(Tokens[i].Word)) && !c.At.Any(i => Lexicon.Continuous.Contains(Tokens[i].Word) || Tokens[i].Word == "باید")
        // «یک روز از مهلتش گذشت و ننوشت»
        || c.At.Count is 2 or 3 && Word(c.At[0]) == "و" && Lexicon.Negative.Contains(Word(c.At[^1])) && Word(c.At[^1]) is not ("نکن" or "نکنید" or "نده" or "ندهید" or "نیست")
        || c.At.Count > 1 && Word(c.At[0]) is "و" or "یا" && !c.At.Any(i => Lexicon.Continuous.Contains(Tokens[i].Word) || Tokens[i].Word == "باید" || Lexicon.JoinedVerb(Tokens[i].Word))
        && Word(c.At[^1]) is "باشد" or "نباشد" or "بود" or "نبود" or "باشند" or "نشد" or "نشود" or "داشت" or "نداشت" or "دارد" or "ندارد" or "باشه" or "نباشه" or "بگذرد" or "بگذره";

    /// <summary>«… و سپس»، «در پایان»: the text goes on, maybe past the condition.</summary>
    private bool Resumes(Clause c) => c.At.Take(4).Any(i => Tokens[i].Word is "سپس" or "بعد" or "پایان" or "نهایت" or "انتها" or "ادامه" or "پس" or "نهایتا");

    /// <summary>A comparison with a number that is no deadline, without a condition word.</summary>
    private bool Compares(Clause c)
    {
        if (c.At.Any(i => Tokens[i].Word is "نباید")) return false;
        // («مبلغ درخواستی (حداکثر ۵۰۰ میلیون ریال) و علت را ثبت می‌کند»: what may be entered, not when it is)
        // («کیفیت (۱ تا ۵) و قیمت (۱ تا ۵) را امتیاز می‌دهد»)
        if (c.HasVerb && c.At.Any(i => Tokens[i].InParens) && (c.At.Any(i => Lexicon.Enter.Contains(Word(i)) && !Tokens[i].InParens) || c.At.Where(i => Tokens[i].InParens).All(i => Tokens[i].Number || IsNumberWord(Word(i)) || Word(i) is "تا" or "الی" or "از" or "بین" or "و")) && !c.At.Any(i => Lexicon.Approve.Contains(Word(i)))) c = c.With([.. c.At.Where(i => !Tokens[i].InParens)]);
        // «خبرهایی که جنبهٔ حقوقی دارند را خانم کریمی هم تأیید می‌کند»: only those
        if (c.At.Take(5).ToList().FindIndex(i => Word(i) == "که") is > 0 and var that && (Word(c.At[that - 1]) is "هایی" or "ی" || Word(c.At[that - 1]).EndsWith("هایی", StringComparison.Ordinal)) && !Lexicon.Jobs.Contains(Word(c.At[0])) && c.At.Any(i => Word(i) == "را")) return true;
        for (var k = 0; k < c.At.Count; k++)
        {
            var n = Math.Max(Starts(c.At[k], Lexicon.More), Starts(c.At[k], Lexicon.Less));
            if (n > 0 && c.At.Skip(k + n).Take(3).Any(i => Tokens[i].Number || IsNumberWord(Tokens[i].Word))) return true;
            // «مبالغ حداقل ۵۰ میلیون تومان را …»: an amount of money, said of the things themselves (not «حداقل دو نفر»، «حداکثر سه روز»)
            if (k is > 0 and <= 5 && Starts(c.At[k], Lexicon.Limits) is > 0 and var limit && k + limit < c.At.Count && (Tokens[c.At[k + limit]].Number || IsNumberWord(Word(c.At[k + limit]))) && c.At.Skip(k + limit + 1).Take(3).Any(i => Word(i) is "هزار" or "میلیون" or "میلیارد" or "تومان" or "ریال")
                && !c.At.Take(k).Any(i => Word(i) is "را" or "باید" or "به" or "تا" || Lexicon.Finite.Contains(Word(i)))) return true;
            if (Word(c.At[k]) == "از" && k + 1 < c.At.Count && (Tokens[c.At[k + 1]].Number || IsNumberWord(Word(c.At[k + 1]))) && c.At.Skip(k + 2).Take(6).ToList().FindIndex(i => Word(i) is "بیشتر" or "بالاتر" or "کمتر" or "پایینتر") is >= 0 and var said
                && PersianAmount.TryParse(string.Join(' ', c.At.Skip(k + 1).Take(said + 1).Select(Word)), out _) && !c.At.Skip(k + 1 + said).Take(5).Any(i => Word(i) is "طول" or "وقت" or "نبرد" or "نکشد")) return true;
            // («تا ۲۵ هر ماه»، «تا ۱۵ام»: a day)
            if (Word(c.At[k]) == "تا" && k + 2 < c.At.Count && Tokens[c.At[k + 1]].Number && (Word(c.At[k + 2]) == "هر" || Word(c.At[k + 2]) is "ام" or "امین" or "فروردین" or "اردیبهشت" or "خرداد" or "تیر" or "مرداد" or "شهریور" or "مهر" or "ابان" or "اذر" or "دی" or "بهمن" or "اسفند")) return false;
            // «تا پنجاه میلیون تومان را مدیر مالی …»، «و بالاتر از آن را کمیته …»
            if (k <= 2 && ((n > 0 && k + n < c.At.Count && Word(c.At[k + n]) is "ان" or "این") || (Word(c.At[k]) == "تا" && k + 1 < c.At.Count && (Tokens[c.At[k + 1]].Number || IsNumberWord(Word(c.At[k + 1])))))
                && c.At.Skip(k + 1).Take(7).Any(i => Word(i) == "را")) return true;
        }
        return false;
    }

    // ================================================================== numbers and durations

    private static readonly HashSet<string> NotNumbers = Lexicon.Set("ریال تومان روز ماه سال هفته ساعت دقیقه نفر بار مورد قسط عدد درصد مبلغ معادل و نه");

    private static bool IsNumberWord(string w) => !NotNumbers.Contains(w) && PersianAmount.TryParse(w, out _);

    private HashSet<decimal> ReadNumbers()
    {
        var found = new HashSet<decimal>();
        for (var i = 0; i < Tokens.Count; i++)
        {
            if (!Tokens[i].Number && !IsNumberWord(Tokens[i].Word)) continue;
            PersianAmount.Result? best = null;
            var last = i;
            for (var j = i; j < Tokens.Count && j < i + 10 && _sentence[j] == _sentence[i]; j++)
            {
                if (j > i && Tokens[j].Comma) break;
                if (!PersianAmount.TryParse(string.Join(' ', Enumerable.Range(i, j - i + 1).Select(x => Tokens[x].Word)), out var r)) break;
                best = r;
                last = j;
            }
            if (best is not { } b) continue;
            found.Add(b.Value);
            if (b.Toman) found.Add(b.Value * 10);
            i = last;
        }
        return found;
    }

    /// <summary>A number of a plan is one the text says: as it is, or as rials for tomans (and the other way).</summary>
    public bool SaysNumber(decimal v) => Numbers.Contains(v) || Numbers.Contains(v * 10) || Numbers.Contains(v / 10);

    private List<SaidDuration> ReadDurations()
    {
        var found = new List<SaidDuration>();
        for (var i = 0; i < Tokens.Count; i++)
        {
            if (!Lexicon.Units.Contains(Tokens[i].Word)) continue;
            // the number right before the unit («۲ روز»، «یک هفته»، «چهل و هشت ساعت»)
            var from = i;
            while (from > 0 && from > i - 5 && _sentence[from - 1] == _sentence[i] && Tokens[from].Before.Length == 0
                   // («موضوع بند ۵ دو روز کاری»: the first is another number)
                   && !(Tokens[from - 1].Number && from < i && (Tokens[from].Number || Tokens[from].Word is not ("هزار" or "میلیون" or "میلیارد" or "و")))
                   && (Tokens[from - 1].Number || IsNumberWord(Tokens[from - 1].Word) || (Tokens[from - 1].Word == "و" && from > 1 && IsNumberWord(Tokens[from - 2].Word)))) from--;
            if (from == i || !PersianAmount.TryParse(string.Join(' ', Enumerable.Range(from, i - from).Select(x => Tokens[x].Word)), out var n) || n.Value <= 0) continue;
            if (Iso(n.Value, Tokens[i].Word) is not { } iso) continue;
            var to = i;
            while (to + 1 < Tokens.Count && Tokens[to + 1].Before.Length == 0 && Tokens[to + 1].Word is "کاری" or "اداری" or "ی") to++;
            var (kind, scope) = Among(from) || Lasts(from, to) ? (SaidDuration.Value, SaidDuration.Step) : Kind(from, to);
            found.Add(new SaidDuration(iso, kind, scope, from, to));
        }
        return found;
    }

    /// <summary>«فیلم فقط ۷ روز در دسترس است»، «مجوز یک ماه اعتبار دارد»: how long a thing lasts, not how long somebody has.</summary>
    private bool Lasts(int from, int to) =>
        Enumerable.Range(to + 1, 4).Any(i => i < Tokens.Count && _sentence[i] == _sentence[to] && (Word(i) is "دسترس" or "اعتبار" or "معتبر" or "نگهداری" or "نگه" or "ضمانت" or "گارانتی" || Word(i) == "قابل" && Word(i + 1) is "مشاهده" or "استفاده" or "دسترسی" or "دسترس" or "رویت") && !Enumerable.Range(to + 1, i - to).Any(j => Tokens[j].Comma))
        && !Enumerable.Range(Math.Max(0, from - 6), Math.Min(6, from)).Any(i => _sentence[i] == _sentence[from] && (Word(i) is "مهلت" or "فرصت" or "وقت" or "ظرف" or "طی"
            // («سابقه تا دو سال قابل مشاهده باشد»: as long as that)
            || Word(i) == "تا" && !Enumerable.Range(to + 1, 4).Any(j => j < Tokens.Count && _sentence[j] == _sentence[to] && Word(j) is "نگه" or "نگهداری" or "قابل" or "معتبر")));

    /// <summary>«نوع دورکاری (نصف روز، یک روز، یک هفته)»: one of several lengths of time in brackets is a choice, no deadline.</summary>
    private bool Among(int i)
    {
        if (!Tokens[i].InParens) return false;
        var (from, to) = (i, i);
        while (from > 0 && Tokens[from - 1].InParens && !Tokens[from].Opens) from--;
        while (to + 1 < Tokens.Count && Tokens[to + 1].InParens && !Tokens[to + 1].Opens) to++;
        return Enumerable.Range(from, to - from + 1).Count(k => Lexicon.Units.Contains(Tokens[k].Word)) >= 2 && Enumerable.Range(from + 1, to - from).Any(k => Tokens[k].Comma || Tokens[k].Before.Contains('/') || Tokens[k].Word == "یا")
            && !Enumerable.Range(from, to - from + 1).Any(k => Tokens[k].Word is "مهلت" or "ظرف" or "حداکثر" or "وقت" or "طی");
    }

    private static string? Iso(decimal n, string unit)
    {
        // («۵ میلیارد … ماه»: no length of time)
        if (n > 9999) return null;
        var whole = n == Math.Floor(n) ? (int)n : -1;
        if (unit.StartsWith("روز", StringComparison.Ordinal)) return whole > 0 ? $"P{whole}D" : null;
        if (unit.StartsWith("هفته", StringComparison.Ordinal)) return whole > 0 ? $"P{whole}W" : null;
        if (unit.StartsWith("ماه", StringComparison.Ordinal)) return whole > 0 ? $"P{whole}M" : null;
        if (unit.StartsWith("سال", StringComparison.Ordinal)) return whole > 0 ? $"P{whole}Y" : null;
        if (unit.StartsWith("ساعت", StringComparison.Ordinal)) return whole > 0 ? $"PT{whole}H" : $"PT{(int)(n * 60)}M";
        return unit.StartsWith("دقیقه", StringComparison.Ordinal) && whole > 0 ? $"PT{whole}M" : null;
    }

    private static readonly string[][] Deadlines = Lexicon.Phrases("ظرف", "حداکثر", "مهلت", "طی", "در مدت", "فرصت", "تا", "در عرض", "کمتر از", "در کمتر از", "موعد", "وقت", "نباید", "در");
    private static readonly string[][] Waits = Lexicon.Phrases("صبر", "منتظر", "انتظار", "پس از گذشت", "بعد از گذشت", "پس از", "بعد از", "مکث", "توقف", "گذشت", "بگذرد", "بعد", "پس از ان");
    private static readonly string[][] EachStep = Lexicon.Phrases("هر مرحله", "هر یک از مراحل", "هر کدام از مراحل", "همه مراحل", "همه ی مراحل", "تمام مراحل", "تمامی مراحل", "کلیه مراحل", "هر گام", "هر نفر", "هر کس", "هر کار", "هر کدام", "هر یک", "هریک");
    private static readonly string[][] EachOfThem = Lexicon.Phrases("هر کدام", "هر یک", "هریک", "هرکدام", "هر دو", "هردو");
    private static readonly string[][] WholeCase = Lexicon.Phrases("کل فرایند", "کل فراینده", "کل پرونده", "کل درخواست", "کل کار", "کل مراحل", "در مجموع", "مجموعا", "از ابتدا تا انتها", "کل مدت", "سرجمع", "از زمان ثبت تا پایان", "از ثبت تا پایان", "از اغاز تا پایان", "از ابتدا تا پایان", "از شروع تا پایان", "از لحظه ثبت تا پایان", "از اول تا اخر", "از اول تا اخرش", "از ثبت تا", "از زمان ثبت تا", "از اغاز تا", "از شروع تا", "از ابتدا تا", "از لحظه ثبت تا", "سرتاسر", "کل این کار", "کل این فرایند", "کل این روال", "سر جمع", "همه کارها", "همه فرایند", "تمام فرایند", "کل روال", "کل ماجرا", "کل ماجرا", "کل قضیه", "کل داستان", "کل جریان", "کل گردش", "کل گردش کار");

    private static readonly string[][] Lengths = Lexicon.Phrases("طول", "وقت", "مهلت", "زمان ببرد", "نکشد", "نبرد");
    private static readonly string[][] MustNot = Lexicon.Phrases("نباید"), MustNot3 = Lexicon.Phrases("نباید", "حداکثر", "ظرف"), Past = Lexicon.Phrases("تجاوز", "بیشتر", "فراتر"), Within = Lexicon.Phrases("حداکثر", "ظرف", "مهلت", "طی", "در مدت", "در عرض", "تا");
    private readonly Dictionary<(int Sentence, string[][] Words), bool> _saidIn = [];

    private (string Kind, string Scope) Kind(int from, int to)
    {
        var clause = Clauses[_clause[from]];
        var s = _sentence[from];
        bool Near(string[][] words, int before, int after)
        {
            for (var j = Math.Max(0, from - before); j < from; j++)
                if (_sentence[j] == s && Starts(j, words, from) is > 0 and var n && j + n + (before - 1) >= from) return true;
            for (var j = to + 1; j <= Math.Min(Tokens.Count - 1, to + after); j++)
                if (_sentence[j] == s && Starts(j, words) > 0) return true;
            return false;
        }
        // (asked once of each sentence: one of nothing but lengths of time would be gone through for every one of them)
        bool InSentence(string[][] words)
        {
            if (_saidIn.TryGetValue((s, words), out var known)) return known;
            var (first, last) = (from, from);
            while (first > 0 && _sentence[first - 1] == s) first--;
            while (last + 1 < Tokens.Count && _sentence[last + 1] == s) last++;
            var found = false;
            for (var j = first; j <= last && !found; j++) found = Starts(j, words) > 0;
            return _saidIn[(s, words)] = found;
        }
        // «از ثبت نامه تا تحویل پاسخ نباید بیش از ده روز کاری بگذرد»: the whole of it
        var whole = Enumerable.Range(Math.Max(0, from - 16), Math.Min(16, from)).Where(j => _sentence[j] == s && Word(j) == "از" && Word(j + 1) is "ثبت" or "زمان" or "لحظه" or "اغاز" or "شروع" or "دریافت" or "وصول" or "اعلام" or "درخواست" or "ارسال" or "ابتدا" or "اول").ToList() is { Count: > 0 } since
            && Enumerable.Range(since[0] + 2, Math.Max(0, from - since[0] - 2)).Any(j => Word(j) == "تا" && !Tokens[j + 1].Number && !IsNumberWord(Word(j + 1)));
        if (whole && (InSentence(MustNot3) || Near(Lexicon.More, 3, 0))) return (SaidDuration.Deadline, SaidDuration.Case);
        // («درخواست‌های تا ۵ روز»، «درخواست‌های کمتر از ۵ روز»)
        var ranged = Word(from - 1) == "تا" ? from - 2 : Enumerable.Range(Math.Max(1, from - 3), Math.Min(3, Math.Max(0, from - 1))).Where(j => Starts(j, Lexicon.Less) is > 0 and var n && j + n == from).Select(j => j - 1).DefaultIfEmpty(-1).First();
        if (ranged > 0 && (Word(ranged) is "های" or "هایی" || Word(ranged).EndsWith("های", StringComparison.Ordinal))) return (SaidDuration.Value, SaidDuration.Step);
        // («اداره مالی و اداره بازرسی … هر یک ظرف دو روز کاری نظر خود را ثبت می‌کنند»: of those named there)
        var theirs = clause is { HasVerb: true, At.Count: > 6 } && Word(clause.At[^1]) is "کنند" or "دهند" or "نویسند" or "نمایند" or "گذارند" or "کنن" or "میکنند" or "میدهند" && clause.At.Any(i => i < from && Starts(i, EachOfThem) > 0) && !clause.At.Any(i => Word(i) is "مرحله" or "مراحل" or "گام");
        var scope = InSentence(WholeCase) ? SaidDuration.Case : InSentence(EachStep) && !theirs ? SaidDuration.Each : SaidDuration.Step;
        if (clause.Key == "due") return (SaidDuration.Deadline, scope);
        if (clause.Key == "escalation") return (SaidDuration.Wait, scope);
        // «مدت مرخصی (حداکثر ۱۲ روز) و علت را وارد می‌کند»: how much may be written there, not by when
        if (Limits(from, to)) return (SaidDuration.Value, scope);
        // «این کار بیشتر از سه روز کاری طول نکشد»، «بیشتر از … وقت نبرد»
        if (Near(Lexicon.More, 3, 0) && Enumerable.Range(to + 1, Math.Max(0, Math.Min(Tokens.Count, to + 6) - to - 1)).Any(j => _sentence[j] == s && Lexicon.Negative.Contains(Tokens[j].Word) || Tokens[j].Word is "نمی" or "نبرد")
            && Enumerable.Range(to + 1, Math.Max(0, Math.Min(Tokens.Count, to + 5) - to - 1)).Any(j => Tokens[j].Word is "طول" or "وقت" or "زمان" or "مهلت")) return (SaidDuration.Deadline, scope);
        // «کنترل می‌کند که از ۸۰ ساعت بیشتر نباشد»: what is looked at, no time for it
        if (Word(from - 1) is "از" or "حداکثر" or "حداقل" && Enumerable.Range(Math.Max(1, from - 5), Math.Min(5, Math.Max(0, from - 1))).LastOrDefault(j => Word(j) == "که" && _sentence[j] == s, -1) is > 0 and var looked && Enumerable.Range(Math.Max(0, looked - 4), Math.Min(4, looked)).Any(j => _sentence[j] == s && (Lexicon.Review.Contains(Word(j)) || Word(j) is "چک" or "دقت" or "مراقب" or "مواظب" or "مطمئن"))
            && Enumerable.Range(to + 1, Math.Max(0, Math.Min(Tokens.Count, to + 4) - to - 1)).Any(j => _sentence[j] == s && Word(j) is "بیشتر" or "بالاتر" or "کمتر" or "فراتر" or "تجاوز" or "باشد" or "باشند" or "باشه" or "است") && !InSentence(Lengths)) return (SaidDuration.Value, scope);
        // «نباید بیش از ۲۰ روز کاری طول بکشد»
        if (InSentence(MustNot) && (Near(Lexicon.More, 3, 0) || Near(Past, 3, 3))) return (SaidDuration.Deadline, scope);
        if (Tokens[to].Word is "روزه" or "ساعته" && to + 2 < Tokens.Count && _sentence[to + 1] == s && Tokens[to + 1].Before.Length == 0 && !clause.IsCondition && Word(to + 1) is not ("را" or "و" or "به" or "از" or "در" or "که" or "با" or "است" or "ای" or "یا" or "هم") && !Lexicon.Finite.Contains(Word(to + 1)) && !Lexicon.JoinedVerb(Word(to + 1)) && !Lexicon.Continuous.Contains(Word(to + 1)) && !Lexicon.Data.Contains(Word(from - 1)) && Word(from - 1) is not ("مرخصی" or "ماموریت" or "دوره" or "سفر")) return (SaidDuration.Deadline, scope);
        if (Near(Lexicon.More, 3, 0) || Near(Lexicon.AtLeast, 2, 2)) return (SaidDuration.Value, scope);
        // («کمتر از یک سال سابقه دارند»: how long they have been there)
        if (Enumerable.Range(to + 1, Math.Max(0, Math.Min(Tokens.Count, to + 4) - to - 1)).Any(j => _sentence[j] == s && Tokens[j].Word is "سابقه" or "سن" or "تجربه")) return (SaidDuration.Value, scope);
        // «برای تعداد روز کمتر از ۵ روز»: compared with what is counted so
        if (Enumerable.Range(Math.Max(1, from - 4), Math.Max(0, Math.Min(4, from - 1))).Any(j => j < from && _sentence[j - 1] == s && Starts(j, Lexicon.Less) is > 0 and var n && j + n == from && (Word(j - 1) is "مدت" or "سابقه" or "مرخصی" or "ماموریت" or "سن" || Lexicon.Units.Contains(Word(j - 1)) && Word(j - 2) is "تعداد" or "مدت" or "میزان"))) return (SaidDuration.Value, scope);
        if (clause.IsCondition) return (Near(Waits, 3, 5) ? SaidDuration.Wait : SaidDuration.Value, scope);
        // «سی روز پس از …»، «۳ روز بعد»، «پس از ۱۰ روز»
        if (Near(Waits, 3, 2) && !Near(Within, 3, 0)) return (SaidDuration.Wait, scope);
        // «مهلت مدیر اداره پشتیبانی و تدارکات ده روز است»: however long the name between
        if (Near(Deadlines, 3, 2) || !clause.IsCondition && clause.At.Count > 0 && Word(clause.At[^1]) is "است" or "هست" or "باشد" or "باشه" && clause.At.Any(i => i < from && Word(i) is "مهلت" or "فرصت")) return (SaidDuration.Deadline, scope);
        // «(۲ روز کاری)» after a step: working time is a deadline
        if (Tokens[to].Word is "کاری" or "اداری" || Tokens[from].InParens) return (SaidDuration.Deadline, scope);
        return (SaidDuration.Value, scope);
    }

    /// <summary>A length of time in brackets beside a name of information that «را» follows, and not said to be a deadline.</summary>
    private bool Limits(int from, int to)
    {
        if (!Tokens[from].InParens || Word(from - 1) is "ظرف" or "مهلت" or "طی" || Word(from - 2) is "ظرف" or "مهلت") return false;
        var opens = from;
        while (opens > 0 && Tokens[opens].InParens && !Tokens[opens].Opens && _sentence[opens - 1] == _sentence[from]) opens--;
        var closes = to;
        while (closes < Tokens.Count && Tokens[closes].InParens && !(closes > to && Tokens[closes].Opens) && _sentence[closes] == _sentence[from]) closes++;
        if (!Tokens[opens].Opens || opens == 0) return false;
        // (the name before it: «مدت»، «دوره بازپرداخت»)
        var name = opens - 1;
        while (name >= 0 && opens - name <= 4 && _sentence[name] == _sentence[from] && !Lexicon.Data.Contains(Word(name)) && !(name < opens - 1 && Tokens[name + 1].Comma) && Word(name) is not ("و" or "را" or "،")) name--;
        if (name < 0 || opens - name > 4 || !Lexicon.Data.Contains(Word(name)) || _sentence[name] != _sentence[from]) return false;
        for (var i = closes; i < Tokens.Count && _sentence[i] == _sentence[from]; i++)
            if (Word(i) is "را" or "رو" && !Tokens[i].InParens) return true;
            else if (Lexicon.Finite.Contains(Word(i)) || Lexicon.JoinedVerb(Word(i))) return false;
        return false;
    }

    /// <summary>Whether a sentence begins with one of these openings right before or in this clause («سپس اگر …»).</summary>
    public bool Opens(Clause c, string[][] phrases)
    {
        if (c.At.Count == 0) return false;
        for (var i = c.At[0]; i < Tokens.Count && _sentence[i] == _sentence[c.At[0]] && Starts(i, Lexicon.Leads) is > 0 and var lead; i += lead) if (Starts(i, phrases) > 0) return true;
        for (var i = c.At[0] - 1; i >= 0 && i > c.At[0] - 5 && _sentence[i] == _sentence[c.At[0]]; i--) if (Starts(i, phrases) > 0 && i + Starts(i, phrases) == c.At[0]) return true;
        return false;
    }

    /// <summary>Whether a sentence says one of these words.</summary>
    public bool Says(int sentence, string[][] phrases) => Enumerable.Range(0, Tokens.Count).Any(i => _sentence[i] == sentence && Starts(i, phrases) > 0);

    /// <summary>The same length of time, however written («P7D» and «P1W», «PT48H» and «P2D»).</summary>
    public static bool SameTime(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        return IsoDuration.TryParse(a, out var x) && IsoDuration.TryParse(b, out var y) && !x.IsZero && x.Approximate == y.Approximate;
    }
}
