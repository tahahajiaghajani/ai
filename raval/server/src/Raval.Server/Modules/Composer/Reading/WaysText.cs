using System.Text;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// Common ways of saying a thing, turned into the plain one the rules read right (docs/spec/COMPOSER.md §2.1): «تا وقتی که رئیس شعبه تأیید نکرده،
/// اداره مالی نباید پول را پرداخت کند» is «رئیس شعبه تأیید می‌کند. سپس اداره مالی پول را پرداخت می‌کند». Each way is a pattern
/// (<see cref="WayPattern"/>) and what it says plainly; one that needs to know what the rest of the text says asks it (who approves elsewhere, who
/// does some work). A wording that is read wrong becomes one line here, with its case in <c>readings/rules.txt</c>. What the plain form cannot hold
/// is told in a note.
/// </summary>
internal sealed class WaysText : IWayWords
{
    /// <summary>The plain way of a match; null when it is not that after all, "" when the sentence says nothing new.</summary>
    private delegate string? Plain(Said m);

    private sealed record Way(WayPattern Pattern, Plain Make);

    private static Way On(string pattern, Plain make) => new(new WayPattern(pattern), make);

    /// <summary>Most times a text is gone through: a plain form may be another way's beginning.</summary>
    private const int MaxPasses = 4;

    private readonly ProcessText _text;
    private readonly ActorReader _who;
    private readonly int[] _ends;
    private readonly Dictionary<int, int?> _people = [];
    private readonly List<(string Label, string Option, string[] Words)> _options = [];
    /// <summary>The description a later instruction is about.</summary>
    private readonly WaysText? _of;
    private readonly List<string> _notes;

    private WaysText(string text, IReadOnlyList<(string Kind, string Name)> names, List<string> notes, WaysText? of)
    {
        _text = new ProcessText(text);
        _who = new ActorReader(_text, names) { Opening = false };
        (_notes, _of) = (notes, of);
        _ends = new int[_text.Tokens.Count];
        for (var i = _ends.Length - 1; i >= 0; i--) _ends[i] = i + 1 < _ends.Length && _text.SentenceOf(i + 1) == _text.SentenceOf(i) ? _ends[i + 1] : i + 1;
        if (of is not null)
        {
            _options = [.. of._options];
            // («گزینه‌های رشته: فوتسال، شنا. آن‌هایی که شنا را …»: what it gives itself)
            for (var i = 0; i + 3 < Count; i++)
                if (Word(i) is "گزینه" && Word(i + 1) is "های" or "ها" && Enumerable.Range(i + 2, Math.Min(7, _ends[i] - i - 2)).FirstOrDefault(j => _text.Tokens[j].Colon, -1) is > 0 and var colon && colon > i + 2)
                    foreach (var o in LabelReader.Options(_text, [.. Enumerable.Range(colon, _ends[i] - colon)]))
                        if (_options.All(x => x.Option != o)) _options.Add((_text.Raw(i + 2, colon - 1), o, ComposerText.Words(o)));
            return;
        }
        foreach (var c in _text.Clauses.Where(c => c.At.Count > 1))
            foreach (var l in LabelReader.Said(_text, c, _who.Performers(c)).Where(l => l.Options.Count >= 2))
                foreach (var o in l.Options)
                    if (_options.All(x => x.Option != o)) _options.Add((l.Label, o, ComposerText.Words(o)));
    }

    /// <summary>The description in the plain ways; null when it has none of the others. <paramref name="notes"/>: what they could not hold.</summary>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, List<string> notes) => Written(text, names, notes, null, Ways);

    /// <summary>A later instruction in the plain ways, over the description it is about.</summary>
    public static string Later(string instruction, string description, IReadOnlyList<(string Kind, string Name)> names, List<string> notes)
    {
        var of = new WaysText(description, names, notes, null);
        return Written(instruction, names, notes, of, LaterWays) ?? instruction;
    }

    private static string? Written(string text, IReadOnlyList<(string Kind, string Name)> names, List<string> notes, WaysText? of, Way[] ways)
    {
        var now = text;
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            var one = new WaysText(now, names, notes, of);
            if (one.Once(now, ways) is not { } next || next == now) break;
            now = next;
        }
        return now == text ? null : now;
    }

    /// <summary>One time through the text: each sentence by the first way that fits it.</summary>
    private string? Once(string source, Way[] ways)
    {
        var edits = new List<(int From, int To, string Text)>();
        for (var at = 0; at < Count;)
        {
            var end = _ends[at];
            var words = Enumerable.Range(at, end - at).Select(Word).ToHashSet(StringComparer.Ordinal);
            if (end < Count) words.UnionWith(Enumerable.Range(end, _ends[end] - end).Select(Word));
            if (end < Count && _ends[end] < Count) words.UnionWith(Enumerable.Range(_ends[end], _ends[_ends[end]] - _ends[end]).Select(Word));
            var next = end;
            foreach (var way in ways)
            {
                if (!way.Pattern.May(words) || Fit(way, at, end) is not { } made) continue;
                edits.Add((made.From, made.To, made.Text));
                next = Math.Max(end, _ends[made.To - 1]);
                break;
            }
            at = next;
        }
        if (edits.Count == 0) return null;
        var sb = new StringBuilder();
        var done = 0;
        foreach (var (from, to, text) in edits)
        {
            sb.Append(source.AsSpan(done, Start(from) - done));
            sb.Append(text);
            done = _text.Tokens[to - 1].End;
            // «احمد احمدی (مدیر مالی)»: with the bracket that closes it
            if (_text.Tokens[to - 1].InParens && !_text.Tokens[from].InParens && done < source.Length && source[done] is ')' or ']') done++;
            // the mark that ended it, when the plain form ends itself or says nothing
            while (done < source.Length && (text.Length == 0 || text[^1] == '.') && source[done] is '.' or '،' or '؛' or ' ' && !(source[done] == ' ' && text.Length > 0)) done++;
            if (text.Length > 0 && text[^1] == '.' && done < source.Length && !char.IsWhiteSpace(source[done])) sb.Append(' ');
        }
        return sb.Append(source.AsSpan(done)).ToString().Trim();
        // (a bracket or a quotation mark that opens there stays)
        int Start(int token) => _text.Tokens[token].Start;
    }

    private (int From, int To, string Text)? Fit(Way way, int at, int end)
    {
        for (var i = at; i < end; i++)
        {
            foreach (var (to, of) in way.Pattern.Match(this, i))
                if (to > i && way.Make(new Said(this, i, to, of)) is { } text && text != _text.Raw(i, to - 1)) return (i, to, text);
            // (a sentence that begins with «و سپس …» begins again after it)
            if (way.Pattern.Anchored && i > at && !Begins(i)) break;
        }
        return null;
    }

    // ================================================================== the words

    public int Count => _text.Tokens.Count;
    public string Word(int i) => _text.Word(i);
    public int SentenceEnd(int i) => i < _ends.Length ? _ends[i] : i;
    public bool Pause(int i) => _text.Tokens[i].Comma || _text.Tokens[i].Before.Contains('؛') || _text.Tokens[i].Colon;

    private bool Opens(int i) => i == 0 || _text.SentenceOf(i) != _text.SentenceOf(i - 1);

    /// <summary>Most openings before what a sentence says («و سپس در پایان …»).</summary>
    private const int MaxLeads = 6;

    public bool Begins(int i)
    {
        for (var leads = 0; !Opens(i); leads++)
        {
            if (leads == MaxLeads) return false;
            if (Enumerable.Range(1, 4).FirstOrDefault(n => i - n >= 0 && _text.SentenceOf(i - n) == _text.SentenceOf(i) && _text.Starts(i - n, Lexicon.Leads) == n) is not (> 0 and var lead)) return _text.Tokens[i - 1].Number && _text.Tokens[i].Before.AsSpan().IndexOfAny(".)-–:") >= 0 && Opens(i - 1);
            i -= lead;
        }
        return true;
    }

    public int After(int i)
    {
        for (var leads = 0; leads < MaxLeads && i < Count && _text.Starts(i, Lexicon.Leads) is > 0 and var n && i + n < SentenceEnd(i); leads++) i += n;
        return i;
    }

    /// <summary>Someone named from this word on: where the name ends.</summary>
    private int? Someone(int i)
    {
        if (_people.TryGetValue(i, out var known)) return known;
        return _people[i] = _who.NameAt(new Clause { At = [.. Enumerable.Range(i, Math.Min(SentenceEnd(i), i + 14) - i)] }, 0)?.To + 1;
    }

    private SaidActor? Named(int from, int to) => _who.NameAt(new Clause { At = [.. Enumerable.Range(from, to - from)] }, 0);

    public IEnumerable<int> WhoAt(int i, int limit)
    {
        if (Someone(i) is { } to && to <= limit && _text.Starts(i, Lexicon.Applicants) == 0) yield return to;
    }

    public IEnumerable<int> ApplicantAt(int i, int limit)
    {
        if (_text.Starts(i, Lexicon.Applicants) is > 0 and var n) yield return i + n;
    }

    public IEnumerable<int> NumberAt(int i, int limit)
    {
        if (!_text.Tokens[i].Number && !(PersianAmount.TryParse(Word(i), out _) && Word(i) is not ("و" or "نه" or "ریال" or "مبلغ" or "معادل" or "روز" or "ماه" or "سال" or "هفته" or "ساعت" or "دقیقه" or "نفر" or "بار" or "مورد" or "قسط" or "عدد" or "درصد" or "تومان"))) yield break;
        var last = 0;
        for (var to = i + 1; to <= Math.Min(limit, i + 9); to++)
        {
            if (Word(to - 1) == "و" && !(to < limit && (_text.Tokens[to].Number || PersianAmount.TryParse(Word(to), out _)))) break;
            if (PersianAmount.TryParse(_text.Raw(i, to - 1), out _)) last = to; else if (Word(to - 1) != "و") break;
        }
        if (last > 0) yield return last;
    }

    public IEnumerable<int> DurationAt(int i, int limit)
    {
        foreach (var d in _text.Durations.Where(d => d.From == i)) yield return d.To + 1;
    }

    public IEnumerable<int> WorkAt(int i)
    {
        if (!_text.Tokens[i].Quoted && (Lexicon.Work.Contains(Word(i)) || Lexicon.WorkToo.Contains(Word(i)) || Lexicon.Approve.Contains(Word(i)))) yield return i + 1;
    }

    public IEnumerable<int> ApproveAt(int i)
    {
        if (Lexicon.Approve.Contains(Word(i)) || Word(i) == "امضا") yield return i + 1;
    }

    public IEnumerable<int> OptionAt(int i, int limit)
    {
        foreach (var (_, _, words) in _options.OrderByDescending(o => o.Words.Length))
            if (words.Length > 0 && i + words.Length <= limit && Enumerable.Range(0, words.Length).All(k => ProcessText.SameWord(Word(i + k), words[k]))) yield return i + words.Length;
    }

    public IEnumerable<int> ThingsAt(int i, int limit)
    {
        // «خریدهای»، «درخواست‌های خرید»، «مبالغ»
        for (var to = i + 1; to <= Math.Min(limit, i + 4); to++)
            if (Word(to - 1) is "های" or "ها" or "هایی" or "کارکنان" or "کارمندان" or "مشتریان" or "متقاضیان" or "همکاران" or "افراد" or "کسانی" || Word(to - 1).Length > 4 && Word(to - 1).EndsWith("های", StringComparison.Ordinal) || Lexicon.Singular(Word(to - 1)) != Word(to - 1)) { yield return to; yield break; }
    }

    // ================================================================== what was said

    /// <summary>A match, and what the rest of the text says of its words.</summary>
    private sealed class Said(WaysText text, int from, int to, Dictionary<string, (int From, int To)> of)
    {
        public string this[string name] => of.TryGetValue(name, out var s) && s.To > s.From ? text._text.Raw(s.From, s.To - 1) : "";
        public bool Has(string name) => of.TryGetValue(name, out var s) && s.To > s.From;
        public IEnumerable<string> Words(string name) => of.TryGetValue(name, out var s) ? Enumerable.Range(s.From, s.To - s.From).Select(text.Word) : [];
        public string Word(string name) => Words(name).FirstOrDefault() ?? "";
        public bool Holds(string name, params string[] words) => Words(name).Any(words.Contains);
        /// <summary>The first of the places, for what stands before it.</summary>
        public string Before => from > 0 && text._text.SentenceOf(from - 1) == text._text.SentenceOf(from) ? text.Word(from - 1) : "";
        public bool Sentence(params string[] words) => Enumerable.Range(0, text.Count).Any(i => text._text.SentenceOf(i) == text._text.SentenceOf(from) && words.Contains(text.Word(i)));
        /// <summary>How many amounts are said around here: in the sentence, the one before it and the one after.</summary>
        public int Numbers
        {
            get
            {
                var here = text._text.SentenceOf(from);
                var n = 0;
                for (var i = 0; i < text.Count; i++)
                    if (Math.Abs(text._text.SentenceOf(i) - here) <= 1 && text.NumberAt(i, text.SentenceEnd(i)).FirstOrDefault() is > 0 and var end) { n++; i = end - 1; }
                return n;
            }
        }

        public bool First => text._text.SentenceOf(from) == text._text.SentenceOf(0);

        public SaidActor? Who(string name) => of.TryGetValue(name, out var s) ? text.Named(s.From, s.To) : null;
        public bool SameWho(string a, string b) => Who(a)?.Actor is { } x && Who(b)?.Actor is { } y && Alike(x, y);
        /// <summary>Somebody named in a part of it.</summary>
        public SaidActor? Named(string name) => of.TryGetValue(name, out var s) ? text._who.All(new Clause { At = [.. Enumerable.Range(s.From, s.To - s.From)] }, labelled: true).FirstOrDefault(a => a.Actor.Kind != ActorKinds.Initiator) : null;

        private WaysText There => text._of ?? text;

        /// <summary>The clauses elsewhere (in the description an instruction is about) where this person does something.</summary>
        private IEnumerable<(Clause Clause, SaidActor Who)> Doing(PlanActor who)
        {
            var there = There;
            foreach (var c in there._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false } && (there != text || c.At[^1] < from || c.At[0] >= to)))
                foreach (var a in there._who.Performers(c)) if (Alike(a.Actor, who)) yield return (c, a);
        }

        /// <summary>They approve elsewhere, beyond this place.</summary>
        public bool Approves(string name) => Who(name) is { } w && Doing(w.Actor).Any(x => x.Clause.At.Any(i => Lexicon.Approve.Contains(There.Word(i))));

        /// <summary>They do something elsewhere.</summary>
        public bool Acts(string name) => Who(name) is { } w && Doing(w.Actor).Any();
        public bool Acts(SaidActor? who) => who is not null && Doing(who.Actor).Any();

        /// <summary>They do this work elsewhere.</summary>
        public bool Does(string name, string work) => Who(name) is { } w && Doing(w.Actor).Any(x => x.Clause.At.Any(i => Same(There.Word(i), Word(work))));

        /// <summary>Whoever does this work elsewhere, in the text's own words; null for none or several.</summary>
        public string? Doer(string work, string? but = null)
        {
            var there = There;
            var not = but is null ? null : Who(but)?.Actor;
            var found = there._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false, HasVerb: true } && (there != text || c.At[^1] < from || c.At[0] >= to) && c.At.Any(i => Words(work).Any(w => Same(there.Word(i), w) && !Lexicon.Filler.Contains(w))))
                .SelectMany(c => there._who.Performers(c)).Where(a => a.Actor.Kind is not ActorKinds.SameAs && (not is null || !Alike(a.Actor, not))).DistinctBy(a => (a.Actor.Kind, ComposerText.Norm(a.Actor.Name ?? a.Actor.Text))).ToList();
            return found is [var one] ? there._text.Raw(one.From, one.To) : null;
        }

        /// <summary>The information this choice belongs to.</summary>
        public string Label(string option) => text._options.FirstOrDefault(o => o.Words.Length == Words(option).Count() && o.Words.Zip(Words(option)).All(x => ProcessText.SameWord(x.First, x.Second))).Label ?? "";
        public string Option(string option) => text._options.FirstOrDefault(o => o.Words.Length == Words(option).Count() && o.Words.Zip(Words(option)).All(x => ProcessText.SameWord(x.First, x.Second))).Option ?? this[option];

        public string Whole => text._text.Raw(from, to - 1);

        /// <summary>The channel the match names («پیامک»، «ایمیل»).</summary>
        public string Channel => Enumerable.Range(from, to - from).Select(text.Word).FirstOrDefault(w => w is "پیامک" or "ایمیل") ?? "پیام";

        /// <summary>All of it stands in parentheses.</summary>
        public bool InParentheses(string name) => of.TryGetValue(name, out var s) && Enumerable.Range(s.From, s.To - s.From).All(i => text._text.Tokens[i].InParens);

        /// <summary>«بررسی مدارک توسط کارشناس حقوقی و تأیید مدیر مالی»: each work with who does it (and on what); null when a part names nobody.</summary>
        public List<(string Work, string? On, string Who, string Name)>? Pieces(string name)
        {
            if (!of.TryGetValue(name, out var s)) return null;
            var found = new List<(string, string?, string, string)>();
            string? work = null, on = null;
            for (var i = s.From; i < s.To;)
            {
                if (text.Word(i) is "و" or "توسط" or "نهایی") { i++; continue; }
                if (text.Someone(i) is { } next && next <= s.To && text._text.Starts(i, Lexicon.Applicants) == 0)
                {
                    if (work is null) return null;
                    of["\0" + found.Count] = (i, next);
                    found.Add((work, on, text._text.Raw(i, next - 1), "\0" + found.Count));
                    (on, i) = (null, next);
                    continue;
                }
                if (text.WorkAt(i).Any()) { if (work is not null && found.Count == 0) return null; (work, on) = (text._text.Raw(i, i), null); of["\0w" + found.Count] = (i, i + 1); i++; continue; }
                // what the work is on: up to «توسط» or whoever does it
                var to = i;
                while (to < s.To && text.Word(to) is not ("توسط" or "و") && !(to > i && text.Someone(to) is not null)) to++;
                if (work is null || to - i > 4 || to >= s.To) return null;
                (on, i) = (text._text.Raw(i, to - 1), to);
            }
            return found.Count == 0 ? null : found;
        }

        public void Note(string note) { if (!text._notes.Contains(note)) text._notes.Add(note); }

        /// <summary>«۵۰» of «بین ۵۰ تا ۲۰۰ میلیون تومان»: with the scale and the currency only the other says.</summary>
        public string Full(string number, string by)
        {
            var (own, other) = (Words(number).ToList(), Words(by).ToList());
            static bool Scale(string w) => w is "هزار" or "میلیون" or "میلیارد";
            static bool Unit(string w) => w is "تومان" or "ریال" or "روز" or "درصد" or "قسط" or "ماه" or "سال" or "نفر" or "ساعت";
            var scale = own.Any(Scale) ? "" : string.Concat(other.Where(Scale).Select(w => " " + w));
            var unit = own.Any(Unit) ? "" : string.Concat(other.Where(Unit).Select(w => " " + w));
            return this[number] + scale + unit;
        }

        private static bool Alike(PlanActor a, PlanActor b) => a.Kind == b.Kind && (a.Kind is ActorKinds.InitiatorManager or ActorKinds.Initiator ? a.Levels == b.Levels : ComposerText.Norm(a.Name ?? a.Text) == ComposerText.Norm(b.Name ?? b.Text));
        private static bool Same(string a, string b) => ProcessText.SameWord(a, b) || Lexicon.SameWork(a, b);
    }

    /// <summary>«پرداخت کند» → «پرداخت می‌کند»: what is said as a wish or a «must», said as it is done.</summary>
    private static string Done(string words)
    {
        var w = words.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (w.Length == 0) return words;
        var last = ComposerText.Norm(w[^1]);
        if (last is "کند" or "کنند" or "نماید" or "نمایند" or "دهد" or "دهند" or "شود" or "شوند" or "گردد" or "گیرد" or "رسد" && !(w.Length > 1 && ComposerText.Norm(w[^2]) is "می" or "برمی")) w[^1] = "می‌" + w[^1];
        else if (last.Length > 3 && last[0] == 'ب' && Lexicon.Finite.Contains(last) && last is not ("بود" or "بودند" or "برگردد")) w[^1] = "می‌" + w[^1][1..];
        return string.Join(' ', w);
    }

    /// <summary>The verb a sentence ends with, after its last word of work («پرداخت | می‌کند»); null when it is another.</summary>
    private static string? Light(string words)
    {
        var w = words.TrimEnd('.', ' ', '،').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var n = 1; n <= 2 && n < w.Length; n++)
        {
            var tail = string.Join(' ', w[^n..]);
            var norm = ComposerText.Norm(tail);
            if (norm is "می کند" or "می کنند" or "میکند" or "میکنند" or "کند" or "کنند" or "می نماید" or "می نمایند" or "نماید" or "نمایند" or "میکنه" or "میکنن" or "کنه" or "کنن" or "بکند" or "می کنه" or "می کنن") return tail;
        }
        return null;
    }

    /// <summary>They ask for something («بگذارید»، «باید»): no remark.</summary>
    private static bool Asks(IEnumerable<string> words) => words.Any(w => w is "باید" or "لطفا" or "کنید" or "کن" or "بکنید" or "بکن" or "بدهید" or "بده" or "بگذارید" or "بگذار" or "شود" or "بشود" or "بشه" or "بزنید" or "بزن" or "باشد" or "باشه" or "بفرستید" or "بفرست" or "بگیرید" or "بپرسید" or "کند" or "کنند");

    // ------------------------------------------------------------------ plain forms that take more than a line

    private static string Bare(string sentence) => sentence.TrimEnd('.', ' ', '،', '؛');

    /// <summary>What a work is on, as its object («مدارک» → «مدارک را»).</summary>
    private static string Object(string on) => on.Length == 0 || ComposerText.Norm(on) is "نهایی" ? "" : ComposerText.Words(on)[^1] == "را" ? on : on + " را";

    /// <summary>«تا وقتی که رئیس شعبه تأیید نکرده، اداره مالی نباید پول را پرداخت کند»: the approval first, then the work.</summary>
    private static string? Until(Said m)
    {
        if (m.Words("obj").Count() > 4) return null;
        var first = m.Approves("who") ? "" : $"{m["who"]} تأیید می‌کند.";
        // (what waits is said by itself too, or nothing in particular waits: «کار جلو نمی‌رود»)
        if (m.Named("rest") is not { } waits || m.Acts(waits)) return first;
        var rest = System.Text.RegularExpressions.Regex.Replace(m["rest"].Replace("نباید ", "", StringComparison.Ordinal), @"(?<!\p{L})نمی(?=[\s\u200c])", "می");
        return $"{first} سپس {Done(rest)}".Trim();
    }

    /// <summary>«در صورت تأیید به مشتری پیامک و در صورت رد به او ایمیل زده شود»: the verb at the end is of both.</summary>
    private static string? Both(Said m)
    {
        if (m.Words("a").Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w))) return null;
        var end = m["b"].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = Array.FindLastIndex(end, w => ComposerText.Norm(w) is var n && (Lexicon.Inform.Contains(n) || Lexicon.Work.Contains(n) && n is not ("زده" or "داده" or "فرستاده")));
        return verb < 0 || verb == end.Length - 1 ? null : $"در صورت تأیید {m["a"]} {string.Join(' ', end[(verb + 1)..])}. در صورت رد {m["b"]}";
    }

    /// <summary>«رئیس شعبه تأیید و اداره مالی پرداخت می‌کند»: the verb at the end is of both.</summary>
    private static string? Shared(Said m)
    {
        if (m.Has("app") == m.Has("who") || Light(m["rest"]) is not { } verb) return null;
        var on = m.Words("obj").ToList();
        if (on.Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w) || w is "که" or "اگر" or "تا" or "توسط") || on.Count > 0 && on[^1] is "نتیجه" or "گزارش" or "نظر" or "شماره" or "تاریخ" or "و" or "برای" or "از" or "به") return null;
        if (!m.Words("rest").Any(w => Lexicon.Work.Contains(w) || Lexicon.WorkToo.Contains(w) || Lexicon.Approve.Contains(w))) return null;
        var who = m.Has("app") ? m["app"] : m["who"];
        return $"{who} {m["obj"]} {m["w"]} {verb}{(m.Holds("rest", "زمان", "همزمان") ? " و" : ".")} {m["who2"]} {m["rest"]}";
    }

    /// <summary>«پس از بررسی مدارک توسط کارشناس حقوقی و تأیید مدیر مالی، …»: work said nowhere else is done first.</summary>
    private static string? Events(Said m)
    {
        if (m.Pieces("event") is not { } pieces) return null;
        // (one approval alone is placed as it is said)
        if (pieces is [var one] && Lexicon.Approve.Contains(ComposerText.Norm(one.Work))) return null;
        var first = new StringBuilder();
        foreach (var (work, on, who, name) in pieces)
        {
            var approve = Lexicon.Approve.Contains(ComposerText.Norm(work));
            if (approve ? m.Approves(name) : m.Acts(name)) continue;
            first.Append(approve ? $"{who} تأیید می‌کند. " : $"{who} {Object(on ?? "")} {work} می‌کند. ");
        }
        return first.Length == 0 ? null : $"{first}سپس {m["rest"]}";
    }

    /// <summary>«احمد احمدی (مدیر مالی)»، «مدیر مالی (احمد احمدی)»: one person, by name and by title.</summary>
    private static string? Apposition(Said m)
    {
        if (!m.InParentheses("who2") || m.InParentheses("who")) return null;
        if (m.Who("who")?.Actor.Kind == ActorKinds.Person) return m["who"];
        return m.Who("who2")?.Actor.Kind == ActorKinds.Person ? m["who2"] : null;
    }

    /// <summary>«در نبود رئیس شعبه، معاون شعبه تأیید می‌کند»: a stand-in, which people set for themselves (delegation), not another step.</summary>
    private static string? Substitute(Said m)
    {
        m.Note($"شرح می‌گوید در نبود «{m["who"]}»، «{m["who2"]}» کار را انجام می‌دهد؛ این با «جانشین» در کارتابل «{m["who"]}» تعیین می‌شود و مرحلهٔ جدا ندارد.");
        return m.Approves("who") ? "" : $"{m["who"]} تأیید می‌کند.";
    }

    /// <summary>«مرخصی باید حداقل سه روز قبل از تاریخ شروع درخواست شود»: a rule of the form, no step's.</summary>
    private static string Rule(Said m)
    {
        m.Note($"این قاعده در فرایند نیامده است و در تنظیمات فرم تعیین می‌شود: «{Bare(m.Whole)}».");
        return "";
    }

    // ================================================================== the ways of a description

    private const string Ok = "تایید/تصویب/موافقت/امضا/مجوز/تاییدی";
    private const string Over = "بیشتر/بزرگ_تر/بزرگتر/بالاتر", Below = "کمتر/کم_تر/کوچک_تر/کوچکتر/پایین_تر/پایینتر";

    /// <summary>Said of amounts anywhere, in a description and in what is asked later.</summary>
    private static readonly Way[] Amounts =
    [
        On($"{Over} یا مساوی از/با/بر? {{num}}", m => $"حداقل {m["num"]}"),
        On($"مساوی یا {Over} از? {{num}}", m => $"حداقل {m["num"]}"),
        On($"{Below} یا مساوی از/با/بر? {{num}}", m => $"حداکثر {m["num"]}"),
        On($"مساوی یا {Below} از? {{num}}", m => $"حداکثر {m["num"]}"),
        // (a ladder of several ranges is read by itself)
        On("بین {num} تا/و/الی {num2}", m => m.Numbers == 2 && m.Sentence("اگر", "چنانچه", "برای", "مبالغ", "درصورتی") || m.Before is "های" or "ها" || m.Before.EndsWith("های", StringComparison.Ordinal) || m.Numbers == 2 && m.Words("num2").Any(w => w is "تومان" or "ریال") ? $"حداقل {m.Full("num", "num2")} و حداکثر {m["num2"]}" : null),
        On("از? {num} به بالا/بالاتر/بیشتر", m => m.Before is "سطح" or "رتبه" or "درجه" || m.Numbers > 1 ? null : $"حداقل {m["num"]}"),
        On("از? {num} به پایین/پایین_تر/کمتر", m => m.Before is "سطح" or "رتبه" or "درجه" || m.Numbers > 1 ? null : $"حداکثر {m["num"]}"),
        On("<over> {num} <isnt>", m => $"حداکثر {m["num"]} باشد"),
        On("<under> {num} <isnt>", m => $"حداقل {m["num"]} باشد"),
        On($"از {{num}} {Over} <isnt>", m => $"حداکثر {m["num"]} باشد"),
        On($"از {{num}} {Below} <isnt>", m => $"حداقل {m["num"]} باشد"),
        On("از {num} گذشت/بگذرد/بگذره/گذشته_باشد/گذشته_بود/رد_شد/رد_شود/فراتر_رفت/فراتر_رود/فراتر_برود/تجاوز_کرد/تجاوز_کند/عبور_کرد/عبور_کند/بالا_زد", m => m.Words("num").Any(w => w is "روز" or "ساعت") ? null : $"بیشتر از {m["num"]} باشد"),
        On("به {num} رسید/برسد/برسه/رسیده_باشد", m => m.Sentence("اگر", "چنانچه", "وقتی") ? $"حداقل {m["num"]} باشد" : null),
        On("بالغ بر {num}", m => $"حداقل {m["num"]}"),
    ];

    private static readonly Way[] Ways =
    [
        .. Amounts,

        // ------------------------------------------------------------- conditions
        // «اگر نوع خرید خدمات باشد و مبلغ بیشتر از … باشد»
        On("^ <if> {x} <is> و/یا {y} <is>", m => m.Named("y") is null && !m.Holds("x", "اگر", "باشد", "بود", "یا", "و") && !m.Holds("y", "اگر", "باشد", "بود") && m.Words("y").Any(w => w is "از" or "بالای" or "زیر" or "حداقل" or "حداکثر" or "تا") ? $"اگر {m["x"]} {(m.Holds("x", "یا") ? "یا" : "و")} {m["y"]} باشد" : null),
        On("^ {main} <if> {cond} <is> ،? <else> {rest$}", m => m.Holds("main", "اگر", "و", "که") || m.Named("main") is null ? null : $"اگر {m["cond"]} باشد، {m["main"]}، در غیر این صورت {m["rest"]}"),
        On("^ {main} مگر این_که/اینکه/ان_که/انکه/وقتی? {cond} <is> که در این/ان صورت {rest$}", m => $"اگر {m["cond"]} باشد، {m["rest"]}، در غیر این صورت {m["main"]}"),
        // «اگر …، الف. سپس ب. در غیر این صورت ج.»
        On("^ <if> {a$} . {b$} . <else> {c$}", m => m.Words("b").Any(w => w is "اگر" or "چنانچه") || m.Named("b") is null ? null : $"اگر {m["a"]} و سپس {m["b"]}. در غیر این صورت {m["c"]}"),
        // «برای مبالغ بالای … الف … می‌کند و ب … می‌کند. برای بقیه …»: all of the sentence
        On("^ برای مبالغ/مبلغ/موارد <over> {num} {rest$} . برای? <rest> را? {c$}", m => m.Words("rest").Contains("و") ? $"اگر مبلغ بیشتر از {m["num"]} باشد، {m["rest"]}. در غیر این صورت {m["c"]}" : null),
        On("^ برای مبالغ/مبلغ/موارد <under> {num} {rest$} . برای? <rest> را? {c$}", m => m.Words("rest").Contains("و") ? $"اگر مبلغ کمتر از {m["num"]} باشد، {m["rest"]}. در غیر این صورت {m["c"]}" : null),
        On("^ {things} <under> {num} را {who} {ok} <do> و برای? مبالغ/مبلغ_های/موارد? بیشتر/بالاتر {who2} هم/نیز {rest$}", m => $"{m["who"]} تأیید می‌کند. اگر مبلغ حداقل {m["num"]} باشد {m["who2"]} هم تأیید می‌کند."),
        On("^ {things} <upto> {num} را {who} {ok} <do> و برای? مبالغ/مبلغ_های/موارد? بیشتر/بالاتر {who2} هم/نیز {rest$}", m => $"{m["who"]} تأیید می‌کند. اگر مبلغ بیشتر از {m["num"]} باشد {m["who2"]} هم تأیید می‌کند."),
        // «باید علاوه بر الف توسط ب هم تأیید شود»
        On("^ {things} {cond} باید? علاوه بر {who} توسط? {who2} هم/نیز? باید? {ok} <done>", m => (m.Approves("who") ? "" : $"{m["who"]} تأیید می‌کند. ") + $"{m["things"]} {m["cond"]} را {m["who2"]} هم تأیید می‌کند."),
        // «برای کارکنان با سابقه کمتر از ۲ سال …»
        On("^ برای {things} با/دارای {x} کمتر/بیشتر/بیش از {num} {rest$}", m => $"اگر {m["x"]} {(m.Sentence("کمتر") ? "کمتر" : "بیشتر")} از {m["num"]} باشد {m["rest"]}"),

        // ------------------------------------------------------------- a kind of them: «خریدهای فوری»
        On("^ {things} مربوط_به? {opt} را {who} {mid}? ،? و <rest> {more}? را {who2} {v$}", m => m.Words("more").Count() > 3 ? null : $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]} {m["mid"]} {m["v"]}، در غیر این صورت {m["who2"]} {m["v"]}"),
        On("^ {things} مربوط_به? {opt} به {who} ارجاع/ارسال/فرستاده/داده/سپرده/واگذار <done> و <rest> {more}? را {who2} {v$}", m => m.Words("more").Count() > 3 ? null : $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]} {m["v"]}، در غیر این صورت {m["who2"]} {m["v"]}"),
        On("^ {things} مربوط_به? {opt} نیازی/نیاز به {rest$}", m => m.Holds("rest", "ندارند", "ندارد", "نیست", "ندارن", "نداره") ? $"اگر {m.Label("opt")} {m.Option("opt")} باشد نیازی به {m["rest"]}" : null),
        On("^ {things} {opt} و {things2} <over> {num} را {rest$}", m => $"اگر {m.Label("opt")} {m.Option("opt")} یا مبلغ بیشتر از {m["num"]} باشد {m["rest"]}"),
        On("^ {things} {opt} را {who} ظرف {dur} و {things2} {opt2} را ظرف {dur2} {v$}", m => $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]} ظرف {m["dur"]} {m["v"]}. اگر {m.Label("opt2")} {m.Option("opt2")} باشد {m["who"]} ظرف {m["dur2"]} {m["v"]}"),

        // ------------------------------------------------------------- not needed
        On("^ {cond} بدون {ok} {x}? و <rest> {more}? را {who} {ok2} <do>", m => $"{m["who"]} تأیید می‌کند. {m["cond"]} نیازی به تأیید {m["who"]} ندارند."),
        On("^ برای? {cond} " + Ok + " لازم/ضروری/نیاز نیست . <else> {who} {ok2} <do>", m => $"{m["who"]} تأیید می‌کند. {m["cond"]} نیازی به تأیید {m["who"]} ندارند."),
        On("^ برای? {cond} به {ok} نیازی/نیاز نیست/ندارد/ندارند . <else> {who} {ok2} <do>", m => $"{m["who"]} تأیید می‌کند. {m["cond"]} نیازی به تأیید {m["who"]} ندارند."),
        On("به? {ok} {who} نمی_خواهند/نمی_خواهد/نمیخواهند/نمیخواهد/نمی_خواد/نمیخواد/نمیخوان/لازم_ندارند/لازم_ندارد/لازم_ندارن/نیاز_ندارند/نیاز_ندارد/نیازی_ندارند/نیازی_ندارد/احتیاج_ندارند/احتیاجی_ندارند", m => $"نیازی به تأیید {m["who"]} ندارند"),

        // ------------------------------------------------------------- what an approval leads to
        On("^ <when> {who} {obj}? {ok} <did> {rest$}", m => m.Approves("who") || m.Words("obj").Count() > 4 || m.Holds("obj", "و", "یا", "نه", "ظرف", "طی", "دو", "سه") || m.Named("obj") is not null || m.Holds("rest", "وگرنه") ? null : $"{m["who"]} {m["obj"]} تأیید می‌کند. {m["rest"]}"),
        On("^ تا وقتی_که/وقتی/زمانی_که/زمانی/هنگامی_که? {who} {obj}? {ok} <didnt> {rest$}", Until),
        On("^ <if> {x} <is> و {who} هم/نیز? {ok} <did> {rest$}", m => m.Approves("who") ? $"اگر {m["x"]} باشد، {m["rest"]}" : null),
        On("^ {who} می? تواند/میتواند/تونه/میتونه {x}? تایید رد یا {back$}", m => m.Holds("back", "برگرداند", "بازگرداند", "برگردونه", "برگردانند", "گرداند") ? $"{m["who"]} {m["x"]} تأیید می‌کند. در صورت رد برای اصلاح به متقاضی برمی‌گردد." : null),
        On("^ {who} {x}? تصمیم نهایی/اخر را? می? گیرد/بگیرد/میگیرد/گیرند/میگیرند/بگیرند/میگیره/گیره $", m => m.Holds("x", "که", "یا") ? null : $"{m["who"]} تأیید می‌کند."),
        On("در صورت {ok} {a} و در صورت رد {b$}", Both),
        On("^ <if> {app} راضی/موافق <isnt> {rest$}", m => m.Holds("rest", "برگردد", "برمیگردد", "گردد", "برگرده", "برمیگرده") ? $"{m["app"]} تأیید می‌کند. اگر رد کرد {m["rest"]}" : null),
        On("درخواست/پرونده/تقاضا/وام/ان رد می_شود/میشود/می_گردد/میگردد/میشه", m => m.Sentence("اگر", "چنانچه", "صورت") && m.Before is not "اگر" ? "پرونده بسته می‌شود" : null),
        On("غیرقابل/غیر_قابل قبول/پذیرش <is>", _ => "رد شد"),
        On("پرونده/درخواست/تقاضا/کار/فرایند همان_جا/همانجا/در_همان_جا? بسته/مختومه/متوقف/لغو و {rest$}", m => m.Sentence("شود", "میشود", "گردد", "بشود") ? $"پرونده بسته می‌شود و {m["rest"]}" : null),
        On("در_صورت {x}", m => m.InParentheses("x") && m.Word("x") is "نیاز" or "وجود" or "لزوم" or "تمایل" or "امکان" or "داشتن" ? "اختیاری" : null),
        On("موقع/هنگام/زمان/وقت رد", _ => "در صورت رد"),
        On("^ مخالفت/رد/رد_کردن/نه_گفتن {who} هم/نیز? نباید/نمی? جلوی/جلو کار/پرونده/درخواست/ان را? می? بگیرد/بگیره/گیرد/نمیگیرد/نمیگیره {y$}?", m => (m.Approves("who") ? "" : $"{m["who"]} تأیید می‌کند. ") + $"اگر {m["who"]} رد کرد، کار ادامه پیدا می‌کند."),

        // ------------------------------------------------------------- who does what
        On("^ {app}? {who}? {obj}? {w} و {who2} {rest$}", Shared),
        On("^ {who} {obj}? {w} و به {who2} ارسال/ارجاع/تحویل/فرستاده/منتقل {v$}", m => m.Holds("obj", "و", "که") && m.Words("obj").Count() > 8 ? null : $"{m["who"]} {m["obj"]} {m["w"]} می‌کند." + (m.Acts("who2") ? "" : $" سپس به {m["who2"]} ارجاع می‌شود.")),
        On("^ <if> {cond} <is> {obj}? به {who} ارسال/ارجاع/فرستاده/داده/سپرده/واگذار <done> . {who2} {rest$}", m => m.SameWho("who", "who2") ? $"اگر {m["cond"]} باشد {m["who2"]} {m["rest"]}" : null),
        On("^ {w} {o}? توسط/با/بر_عهده/به_عهده {who} و {w2} {o2}? توسط/با/بر_عهده/به_عهده {who2} {end$}", m => m.Words("o").Count() > 4 || m.Words("o2").Count() > 4 || !(m.Holds("end", "است", "باشد", "انجام", "صورت", "بود")) ? null : $"{m["who"]} {Object(m["o"])} {m["w"]} می‌کند. {m["who2"]} {Object(m["o2"])} {m["w2"]} می‌کند."),
        On("^ مسوول/متولی {w} {obj}? {who} <is> $", m => m.Words("obj").Count() > 4 ? null : $"{m["who"]} {Object(m["obj"])} {m["w"]} می‌کند."),
        On("ثبت/تکمیل/پر/وارد/تنظیم و ارسال/ارایه/ثبت <do>", m => m.First ? "ثبت می‌کند" : null),
        On("^ نظر {who} هم/نیز? لازم/ضروری/الزامی/نیاز/مورد_نیاز <is>", m => m.Acts("who") ? null : $"{m["who"]} نظر خود را ثبت می‌کند."),
        On("^ نظر {who} هم/نیز? را? گرفته/اخذ/پرسیده/دریافت <done>", m => m.Acts("who") ? null : $"{m["who"]} نظر خود را ثبت می‌کند."),
        On("^ پس/بعد از {event} ، {rest$}", Events),
        On("{who} {who2}", Apposition),
        On("دو/سه/چهار/2/3/4 نفر از اعضای/اعضا? {who}", m => { m.Note($"شرح می‌گوید «{m.Whole}»؛ مرحله به «{m["who"]}» سپرده شد. برای این‌که چند نفر رأی بدهند، در طراح فرایند «رأی‌گیری» آن مرحله را تنظیم کنید."); return m["who"]; }),
        On("^ اطلاعات/فیلدهای/فیلد_های/موارد/مشخصات لازم/مورد_نیاز/درخواست/فرم/ضروری? {x}? عبارتند_از/عبارت_است_از/عبارتست_از/عبارت_اند_از/عبارتند_از {list$}", m => $"فرم درخواست شامل {m["list"]} است."),
        On("^ {obj} را بعدا/سپس/نهایتا/بعد {who} {rest$}", m => m.Words("obj").Count() > 6 ? null : $"سپس {m["who"]} {m["obj"]} را {m["rest"]}"),
        On("^ در_نهایت/نهایتا/در_انتها/در_پایان/در_اخر {obj} را {who} {rest$}", m => m.Words("obj").Count() > 6 || m.Named("obj") is not null ? null : $"در پایان {m["who"]} {m["obj"]} را {m["rest"]}"),
        On("{who} یک {who2} انتخاب/تعیین/معرفی/مشخص <do>", m => $"{m["who"]} نام {m["who2"]} را ثبت می‌کند"),
        On("^ {x}? به {who} داده/فرستاده/ارسال/ارجاع/سپرده/واگذار/تحویل <done> و/تا/که او/وی/ایشان/انها/ان_ها/انان {rest$}", m => m.Words("x").Any(w => w is "اگر" or "پیامک" or "ایمیل") || m.Words("x").Count() > 6 ? null : $"{m["who"]} {m["rest"]}"),
        On("^ {app} {x}? فرم/فرمی را? پر/تکمیل <do> که شامل {list} <is> $", m => $"{m["app"]} درخواست را با {m["list"]} ثبت می‌کند."),
        On("^ {app} با وارد_کردن/درج/نوشتن/ذکر/ثبت {list} ، {obj} ثبت/ارسال/تکمیل/پر <do>", m => m.Word("obj") is "درخواست" or "تقاضا" or "فرم" ? $"{m["app"]} {m["obj"].Replace(" را", "", StringComparison.Ordinal)} را با {m["list"]} ثبت می‌کند" : null),
        On("^ <if> {who} نبود/نباشد/نباشه/حضور_نداشت/غایب_بود/مرخصی_بود/در_مرخصی_بود {who2} {ok} <do>", Substitute),
        On("^ در نبود/غیاب/نبودن/عدم_حضور {who} {who2} {ok} <do>", Substitute),

        // ------------------------------------------------------------- how long
        On("^ {who} و {who2} هر? کدام/یک/هرکدام/هریک? {dur} برای {w} وقت/فرصت/مهلت/زمان <has>", m => m.Does("who", "w") ? null : $"{m["who"]} ظرف {m["dur"]} {m["w"]} می‌کند. {m["who2"]} ظرف {m["dur"]} {m["w"]} می‌کند."),
        On("^ {who} {dur} برای {w} وقت/فرصت/مهلت/زمان <has>", m => m.Does("who", "w") ? $"{m["who"]} {m["dur"]} وقت دارد" : $"{m["who"]} ظرف {m["dur"]} {m["w"]} می‌کند."),
        // («مهلت تأیید …» of several approvals is read by itself)
        On("^ مهلت {w} {dur} <is>", m => !Lexicon.Approve.Contains(m.Word("w")) && m.Doer("w") is { } who ? $"{who} {m["dur"]} وقت دارد" : null),
        On("^ {who} ظرف/طی/حداکثر_تا/حداکثر {dur} {x}? {w} <do> <else> {to$}", m => m.Holds("to", "اطلاع", "خبر", "یاداوری", "ارجاع", "هشدار") ? $"{m["who"]} ظرف {m["dur"]} {m["x"]} {m["w"]} می‌کند. اگر مهلت گذشت {m["to"]}" : null),
        On("^ <if> {who} ظرف/طی/تا {dur} {x}? {w} <didnt> {who2} {x2}? {w2} <do>", m => (m.Does("who", "w") ? $"{m["who"]} {m["dur"]} وقت دارد. " : $"{m["who"]} ظرف {m["dur"]} {m["x"]} {m["w"]} می‌کند. ") + $"اگر مهلت گذشت به {m["who2"]} ارجاع می‌شود."),
        On("^ هیچ مرحله/مرحله_ای/مرحله_ی/کاری/گامی/گام {x}? نباید <over> {dur} {rest$}", m => $"هر مرحله حداکثر {m["dur"]} مهلت دارد."),
        On("^ هیچ مرحله/مرحله_ای/مرحله_ی/کاری/گامی/گام {x}? نباید بیشتر از {dur} {rest$}", m => $"هر مرحله حداکثر {m["dur"]} مهلت دارد."),
        On("^ نهایتا/حداکثر/در_نهایت تا {dur} {who} {rest$}", m => $"{m["who"]} ظرف {m["dur"]} {m["rest"]}"),
        On("^ <if> کل/تمام/همه کار/فرایند/پرونده/روال/مراحل {x}? <over> {dur} {y} به {who} {rest$}", m => { m.Note($"پرونده {m["dur"]} مهلت دارد؛ خبر دادن به «{m["who"]}» در پایان مهلت کل پرونده را در تنظیمات فرایند تعیین کنید."); return $"مهلت کل پرونده {m["dur"]} است."; }),
        On("حداکثر/نهایتا? تا پایان/اخر همان/همین روز", _ => "ظرف یک روز"),
        On("حداکثر/نهایتا? تا فردا", _ => "ظرف یک روز"),
        On("<if> دیر شد/کرد/کردند/شود/کند/بکند/بشود/بشه", _ => "اگر مهلت گذشت"),
        On("^ {x} باید حداقل/حداکثر/دست_کم {dur} قبل/پیش/بعد/پس از {y$}", m => m.Named("x") is not null || !m.Words("y").Any(w => w is "تاریخ" or "شروع" or "روز" or "زمان" or "سررسید") ? null : Rule(m)),

        // ------------------------------------------------------------- the order
        On("^ {dur} که گذشت/بگذرد/بگذره/گذشته ،? {rest$}", m => m.Word("rest") is "و" or "ولی" ? null : $"{m["dur"]} بعد {m["rest"]}"),
        On("^ قبلش/پیشش/قبلا/قبل_ان باید? {who} باید? {rest$}", m => $"قبل از آن {m["who"]} {Done(m["rest"])}"),
        On("^ در این/همین بین/میان/فاصله/حین {who} هم/نیز? {rest$}", m => $"قبل از آن {m["who"]} {m["rest"]}"),
        On("^ {a$} . <at> با ان/این/ان_کار/این_کار {b$}", m => $"{Bare(m["a"])} و هم‌زمان {m["b"]}"),
        On("^ {a$} . <at> با {w} {who} ،? {b$}", m => m.Holds("a", m.Word("w")) ? $"{Bare(m["a"])} و هم‌زمان {m["b"]}" : null),
        On("^ {obj} توسط {who} {w} و به {who2} {rest$}", m => m.Words("obj").Count() > 5 ? null : $"{m["obj"]} توسط {m["who"]} {m["w"]} می‌شود و به {m["who2"]} {m["rest"]}"),
        On("^ {obj} توسط {who} {w} و به {app} {rest$}", m => m.Words("obj").Count() > 5 ? null : $"{m["obj"]} توسط {m["who"]} {m["w"]} می‌شود و به {m["app"]} {m["rest"]}"),
        On("^ لازم/نیازی/نیاز/ضروری نیست که? {who} {rest$}", m => m.Acts("who") ? null : ""),
        On("^ نیازی/نیاز به {ok} {who} نیست/نداریم $", m => m.Acts("who") ? null : ""),

        // ------------------------------------------------------------- notices
        On("به {app} یاداوری شود/بشود/بشه/می_شود/میشود/می_کنیم/میکنیم/کنیم/کنید/کن/کنند", m => $"به {m["app"]} خبر داده شود"),
        On("به {who} یاداوری شود/بشود/بشه/می_شود/میشود/می_کنیم/میکنیم/کنیم/کنید/کن/کنند", m => $"به {m["who"]} خبر داده شود"),
        On("^ {app} {x}? پیامک/ایمیل/پیام/اعلان می? گیرد/میگیرد/دریافت_می_کند/دریافت_میکند/گیره/میگیره {w1} و {w2$}", m => m.Holds("w1", "بعد", "پس", "قبل", "پیش", "هنگام") && m.Holds("w2", "بعد", "پس", "قبل", "پیش", "هنگام") ? $"{m["w1"]} به {m["app"]} {m.Channel} زده می‌شود. {m["w2"]} به {m["app"]} {m.Channel} زده می‌شود." : null),
        On("{x} با/از_طریق پیامک و ایمیل {rest$}", m => $"{m["x"]} با پیامک {m["rest"]}. {m["x"]} با ایمیل {m["rest"]}"),
        On("{x} با/از_طریق ایمیل و پیامک {rest$}", m => $"{m["x"]} با ایمیل {m["rest"]}. {m["x"]} با پیامک {m["rest"]}"),
    ];

    // ================================================================== the ways of a later instruction

    private static readonly Way[] LaterWays =
    [
        .. Amounts,
        On("موقع/هنگام/زمان/وقت رد", _ => "در صورت رد"),
        On("<if> دیر شد/کرد/کردند/شود/کند/بکند/بشود/بشه", _ => "اگر مهلت گذشت"),
        // «۲ میلیارد دیگر عددی نیست، بکنیدش ۵ میلیارد»
        On("^ {num} دیگر/دیگه? عددی/پولی/رقمی/چیزی/مبلغی/زیاد/کافی نیست/نیس ،? {x}? {num2} {y}? $", m => m.Words("x").Count() <= 3 ? $"به‌جای {m["num"]}، {m.Full("num2", "num")} باشد" : null),
        On("^ {num} {x}? کم/زیاد/پایین/بالا/ناچیز است/هست ،? {x2}? {num2} {y}? $", m => m.Words("x").Count() <= 3 && m.Words("x2").Count() <= 3 && !m.Holds("num2", "روز", "ساعت") && !m.Holds("x", "روز", "ساعت", "هفته", "ماه") && !m.Holds("y", "روز", "ساعت", "هفته", "ماه") ? $"به‌جای {m["num"]}، {m.Full("num2", "num")} باشد" : null),
        // «آن ۴ ساعت که گفتم شدنی نیست، …؛ ۸ ساعت کاری منطقی‌تر است»
        On("^ ان/این? {dur} {x}? شدنی/عملی/ممکن/منطقی/واقعی/واقع_بینانه نیست/نیس ،? {y}? {dur2} {z}? است/هست/باشد/باشه $", m => $"{m["dur"]} کم است، {m["dur2"]} وقت بدهید"),
        On("^ ان/این? {dur} {x}? شدنی/عملی/ممکن/منطقی/واقعی/واقع_بینانه نیست/نیس ،? {y}? . {dur2} {z}? است/هست/باشد/باشه $", m => $"{m["dur"]} کم است، {m["dur2"]} وقت بدهید"),
        On("درخواست/کار/پرونده? برود/بره/می_رود/میرود/میره به? مرحله بعد/بعدی", m => m.Sentence("رد", "نکرد", "نپذیرفت", "مخالفت") ? "کار ادامه پیدا می‌کند" : null),
        On("،? تا ان/این/اون موقع/وقت/زمان {x$}", m => Asks(m.Words("x")) ? null : ""),
        // «که راننده بداند کجا برود»: what for
        On("که/تا {x} بداند/بدانند/بدونه/بدونن/بفهمد/بفهمند/بفهمه {y$}?", m => m.Sentence("پیامک", "ایمیل", "خبر", "اطلاع", "پیام", "یاداوری") || m.Words("x").Count() > 4 ? null : ""),
        // «شماره حساب را نمی‌خواهد بپرسید»، «شماره داخلی به درد نمی‌خورد»
        On("^ {l} را/هم? نمی_خواهد/نمیخواهد/نمی_خواد/نمیخواد/لازم_نیست/نیازی_نیست بپرسید/بپرسیم/بپرسند/بپرسن/بگیرید/بگیریم/بگیرند/بنویسند/وارد_کنند/وارد_کنید {x$}?", m => m.Named("l") is null && m.Words("l").Count() <= 6 ? $"فیلد {m["l"]} را حذف کنید" : null),
        On("^ {l} به درد {x}? نمی_خورد/نمیخورد/نمی_خوره/نمیخوره ،? {rest$}?", m => m.Named("l") is null && m.Words("l").Count() <= 6 ? $"فیلد {m["l"]} را حذف کنید. {m["rest"]}".Trim() : null),
        On("^ {l} هم/نیز/را? <if> خالی/پر_نشده/نوشته_نشده/ننوشته ماند/بماند/بمونه/موند/مونده/بود/باشد/باشه/بگذارند/گذاشتند اشکالی/ایرادی/مشکلی/عیبی/اشکال/مانعی ندارد/نداره/نیست {x$}?", m => m.Words("l").Count() <= 6 ? $"{m["l"]} اختیاری باشد" : null),
        // «موضوع بازدید را خودشان ننویسند، از بین … یکی را انتخاب کنند»
        On("^ {l} را خودشان/خودش/خود_شان/با_دست/آزاد? ننویسند/ننویسد/ننویسه/ننویسن/وارد_نکنند/وارد_نکند ،? {rest$}", m => m.Holds("rest", "انتخاب") && m.Words("l").Count() <= 6 ? $"{m["l"]} را تایپ نکنند، {m["rest"]}" : null),
        On("^ {l} را از? روی/توی/داخل/در? فهرست/لیست/منو/کشو انتخاب کنند/کند/کنن/کنه/بکنند/شود/بشود {list$}", m => m.Named("l") is null && m.Words("l").Count() <= 6 && m["list"].IndexOfAny(['،', ',', '/']) > 0 ? $"گزینه‌های {m["l"]}: {m["list"].TrimStart(':', ' ', '(').TrimEnd(')', '.', ' ')}" : null),
        // «آن‌هایی که شنا را می‌زنند چون خطرش بیشتر است، …»: under that choice
        On("^ ان_هایی/انهایی/ان_ها/کسانی/افرادی/همکارانی/اون_هایی/اونایی/ان_کسانی که {opt} را? می? زنند/زنن/میزنند/میزنن/بزنند/انتخاب_می_کنند/انتخاب_میکنند/انتخاب_کنند/انتخاب_کرده_اند/انتخاب_کردند/خواستند/می_خواهند/میخواهند {why}? ، {rest$}", m => !m.Has("why") || m.Word("why") is "چون" or "زیرا" ? $"اگر {m.Label("opt")} {m.Option("opt")} باشد، {m["rest"]}" : null),
        On("^ مخالفت/رد/رد_کردن/نه_گفتن {who} هم/نیز? نباید/نمی? جلوی/جلو کار/پرونده/درخواست/ان را? می? بگیرد/بگیره/گیرد/نمیگیرد {y$}?", m => $"اگر {m["who"]} رد کرد، کار ادامه پیدا می‌کند."),
        On("^ <if> {cond} پرونده/درخواست/کار/تقاضا/فرایند بسته/تمام/مختومه/رد/متوقف نشود/نشه ،? {rest$}", m => m.Holds("cond", "رد", "نکرد", "نکند", "نداد", "نپذیرفت", "مخالفت", "نشد") ? $"اگر {m["cond"]} {m["rest"]}" : null),
        // «مدیر منابع انسانی این وسط چه‌کاره است؟»
        On("^ {who} این_وسط/وسط_کار/اینجا/این_جا/در_این_میان/اصلا? چه_کاره/چکاره/چیکاره/چه_کار/چیکار است/هست/ست/ه? {x$}?", m => $"مرحلهٔ {m["who"]} را حذف کن."),
        On("^ {obj} را {who} {v} ،? {who2} را? درگیر/معطل/اذیت/گرفتار/مشغول نکنید/نکن/نکنیم/نکنین $", m => m.Words("obj").Count() <= 4 && m.Words("v").Count() <= 4 ? $"به‌جای {m["who2"]}، {m["who"]} {m["obj"]} را انجام بدهد" : null),
        // «تدارکات و فناوری اطلاعات لازم نیست منتظر هم بمانند»
        On("^ {a} و {b} لازم_نیست/نیازی_نیست/نباید/نمی_خواهد? منتظر/معطل هم/همدیگر/یکدیگر/همدیگه بمانند/بمونن/باشند/باشن/شوند/نمانند/نمونن/نباشند {x$}?", m => m.Words("a").Count() <= 5 && m.Words("b").Count() <= 5 && (m.Sentence("نیست", "نباید") || m.Sentence("نمانند", "نمونن", "نباشند")) ? $"{m["a"]} و {m["b"]} معطل هم نمانند" : null),
        // «برای کتاب‌های گران مدیر منابع انسانی هم باید تأیید کند. … «ارزش کتاب» را هم بپرسید و هر کدام بالاتر از … بود برود پیش ایشان»
        On("^ {a} {who} {b$} . {c} و هر_کدام/هرکدام/هر_کدوم/هرکدوم/هر_چه/هرچی {x}? <over> {num} <is> {y$}", m => m.Word("a") == "برای" && m.Words("a").Count() <= 5 && m.Holds("y", "ایشان", "او", "وی", "ان", "برود", "بره") && m.Holds("b", "تایید", "تصویب", "موافقت", "ببیند") ? $"{m["who"]} {m["b"]}. {m["c"]}. تأیید {m["who"]} فقط وقتی لازم است که مبلغ بیشتر از {m["num"]} باشد" : null),
        On("^ {ch} را بکن/کن/بکنید/کنید {ch2} $", m => m.Holds("ch", "پیامک", "ایمیل") && m.Holds("ch2", "پیامک", "ایمیل") ? $"به‌جای {m["ch"]}، {m["ch2"]} زده شود" : null),
        On("^ {who} را بردار/بردارید/حذف_کن/حذف_کنید و به_جای/بجای/جای او/ان/اش/ش/وی? {who2} را? {rest$}", m => $"به‌جای {m["who"]}، {m["who2"]} {(m.Approves("who") ? "تأیید کند" : "این کار را انجام بدهد")}."),
        On("^ {who} را هم/نیز? به تاییدکننده/تایید_کننده/تایید_کنندگان/تاییدکنندگان ها/های? اضافه/افزوده {rest$}", m => $"{m["who"]} هم تأیید کند."),
        On("^ {who} نه ،? {who2} {rest$}", m => $"به‌جای {m["who"]}، {m["who2"]} {m["rest"]}"),
        On("^ نه? {who} لازم نیست {rest$}", m => $"مرحلهٔ {m["who"]} را حذف کن."),
        On("^ به_جای/بجای/جای {l} ، {l2} را بپرس/بپرسید/بگیر/بگیرید/بگذار/بگذارید/وارد_کنند", m => m.Named("l") is null && m.Named("l2") is null ? $"اسم «{m["l"]}» را بگذار «{m["l2"]}»" : null),
        On("^ {l} را هم/نیز? اضافه کن/کنید ولی/اما/و اختیاری {rest$}", m => m.Named("l") is null ? $"فیلد {m["l"]} (اختیاری) را هم اضافه کن" : null),
        On("^ یک? فیلد برای {l} و یکی/یک_فیلد/یک هم/دیگر? برای {l2} اضافه {rest$}", m => $"فیلدهای {m["l"]} و {m["l2"]} را هم اضافه کن"),
        On("^ اسم/نام/عنوان فرایند/روال/کار را بگذار/بگذارید/بذار {name$}", m => $"نام فرایند {m["name"]} باشد"),
        On("^ {main} ، بعد/پس/قبل/پیش از {who} $", m => m.Holds("main", "اگر") ? null : $"{(m.Sentence("قبل", "پیش") ? "قبل" : "بعد")} از {m["who"]}، {m["main"]}"),
        On("^ {who} اول/ابتدا {x} ،? بعد/سپس/بعدا {who2} {ok} <do>", m => m.Approves("who2") ? $"قبل از تأیید {m["who2"]}، {m["who"]} {m["x"]}" : null),
        On("^ {who} موقع/هنگام/زمان/وقت/در_زمان {w} {l} هم/را/نیز {rest$}", m => m.Holds("rest", "بنویسد", "نویسد", "ثبت", "وارد", "بنویسه", "درج") && m.Words("l").Count() <= 5 ? $"{m["who"]} {m["l"]} را هم بنویسد" : null),
        On("^ {who} {x} و {dur} مهلت/وقت/فرصت/زمان <has>", m => m.Holds("x", "و", "روز", "ساعت") ? null : $"{m["who"]} {m["x"]}. مهلت {m["who"]} {m["dur"]} باشد."),
        On("^ {who} {dur} و {who2} {dur2} مهلت/وقت/فرصت/زمان <has>", m => $"مهلت {m["who"]} {m["dur"]} باشد. مهلت {m["who2"]} {m["dur2"]} باشد."),
        On("^ {who} {dur} مهلت/وقت/فرصت/زمان <has> و بعد/پس از ان/این به {who2} {rest$}", m => $"مهلت {m["who"]} {m["dur"]} باشد. اگر مهلت {m["who"]} گذشت به {m["who2"]} {m["rest"]}"),
        On("^ {w} را به {who} بده/بدهید/بسپار/بسپارید/واگذار_کن و {dur} مهلت/وقت/فرصت {rest$}", m => m.Doer("w", "who") is { } was ? $"به‌جای {was}، {m["who"]} این کار را انجام بدهد. مهلت {m["who"]} {m["dur"]} باشد." : null),
        On("^ {w} را به {who} بده/بدهید/بسپار/بسپارید/واگذار_کن $", m => m.Doer("w", "who") is { } was ? $"به‌جای {was}، {m["who"]} این کار را انجام بدهد." : null),
        On("^ {obj} را {who} {w} <do> $", m => m.Doer("w", "who") is { } was && m.Words("obj").Count() <= 3 ? $"به‌جای {was}، {m["who"]} این کار را انجام بدهد." : null),
        On("^ قبل/بعد/پیش/پس از {x} یک/یه? مرحله/کار/گام {y}? اضافه_کن/اضافه_کنید/بگذار/بگذارید/اضافه_شود/اضافه که {rest$}", m => $"{m.Words("x").Count() switch { _ => m.Whole[..m.Whole.IndexOf(m["x"], StringComparison.Ordinal)] }}{m["x"]}، {m["rest"]}"),
        On("^ {w} {who} را بگذار/بگذارید/ببر/ببرید/بذار/بیاور بعد/قبل/پیش/پس از {x$}", m => $"{m["w"]} {m["who"]} {(m.Sentence("قبل", "پیش") ? "قبل" : "بعد")} از {m["x"].TrimEnd('.')} انجام شود."),
    ];
}
