using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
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
internal sealed partial class WaysText : IWayWords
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
    /// <summary>What the text says is entered.</summary>
    private readonly HashSet<string> _labels = new(StringComparer.Ordinal);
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
                        if (_options.All(x => x.Option != o)) _options.Add((_text.Raw(i + 2, colon - 1), o, ReadAs(o)));
            return;
        }
        foreach (var c in _text.Clauses.Where(c => c.At.Count > 1))
            // («فیلدهای فرم: …»: a line of nothing else)
            foreach (var l in c.Key is not null || c.Headed ? LabelReader.Items(_text, c.At) : LabelReader.Said(_text, c, _who.Performers(c)))
            {
                _labels.Add(ComposerText.Norm(l.Label));
                if (l.Options.Count >= 2) foreach (var o in l.Options) if (_options.All(x => x.Option != o)) _options.Add((l.Label, o, ReadAs(o)));
            }
        // «ثبت رتبه (الف، ب، ج)» in a list of what somebody does: the choices of the information before them
        for (var i = 1; i < Count; i++)
        {
            if (!_text.Tokens[i].Opens || _text.Tokens[i - 1].InParens) continue;
            var from = i;
            while (from > 0 && i - from < 4 && !(from < i && (_text.Tokens[from].Comma || _text.Tokens[from].Colon || _text.Tokens[from].Line)) && _text.SentenceOf(from - 1) == _text.SentenceOf(i) && !Lexicon.Enter.Contains(Word(from - 1)) && Word(from - 1) is not ("و" or "را" or "با" or "به" or "از" or "در" or "شامل" or "یا")) from--;
            if (from == i || !Lexicon.IsData([.. Enumerable.Range(from, i - from).Select(Word)])) continue;
            var to = i;
            while (to < Count && _text.Tokens[to].InParens) to++;
            foreach (var o in LabelReader.Options(_text, [.. Enumerable.Range(i, to - i)])) if (_options.All(x => x.Option != o)) _options.Add((_text.Raw(from, i - 1), o, ReadAs(o)));
        }
    }

    /// <summary>The words of a choice as those of the text are read («داخل شهر»، where «داخل» is read as «در»).</summary>
    private static string[] ReadAs(string option) => [.. ComposerText.Words(option).Select(Lexicon.Read)];

    /// <summary>The choices a text gives, each with its information and its words.</summary>
    internal static List<(string Label, string Option, string[] Words)> ChoicesOf(string text, IReadOnlyList<(string Kind, string Name)> names) => new WaysText(text, names, [], null)._options;

    /// <summary>The description in the plain ways; null when it has none of the others. <paramref name="notes"/>: what they could not hold.</summary>
    public static string? Rewrite(string text, IReadOnlyList<(string Kind, string Name)> names, List<string> notes) => Written(text, names, notes, null, Ways);

    /// <summary>The later instructions in the plain ways, one after the other, over the description they are about: it is read once for all
    /// of them (it is the same for each, and reading it writes no note), not once for each.</summary>
    public static IEnumerable<string> Later(IReadOnlyList<string> instructions, string description, IReadOnlyList<(string Kind, string Name)> names, List<string> notes)
    {
        var of = new WaysText(description, names, notes, null);
        foreach (var instruction in instructions)
        {
            // (a reading past its limit leaves the rest: ReadingTime)
            ReadingTime.Check();
            yield return Written(instruction, names, notes, of, LaterWays) ?? instruction;
        }
    }

    private static string? Written(string text, IReadOnlyList<(string Kind, string Name)> names, List<string> notes, WaysText? of, Way[] ways)
    {
        // (a text no way changed is not read again)
        var (now, read, readOf) = (text, (WaysText?)null, "");
        WaysText Read()
        {
            if (read is null || readOf != now) (read, readOf) = (new WaysText(now, names, notes, of), now);
            return read;
        }
        if (of is null)
        {
            now = Read().Whose() ?? now;
            now = Read().Formed() ?? now;
        }
        now = Read().Each() ?? now;
        now = Read().EachMarks() ?? now;
        now = Read().Listed() ?? now;
        if (of is null)
        {
            now = InVerbs(now);
            now = Read().EachTime() ?? now;
            for (var pass = 0; pass < MaxTimes && Read().Timed() is { } timed && timed != now; pass++) now = timed;
        }
        for (var pass = 0; pass < MaxPasses; pass++)
        {
            if (Read().Once(ways) is not { } next || next == now) break;
            now = next;
        }
        return now == text ? null : now;
    }

    /// <summary>One time through the text: each sentence by the first way that fits it.</summary>
    private string? Once(Way[] ways)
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
        // (the words stand where they stand in what was read: «بعد از OK» is written out there)
        var source = _text.Source;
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
        var opened = After(at);
        // («مرحله دوم: مسئول تدارکات …»)
        if (_text.StageAt(at) is { } stage && at + stage.Length < end && _text.Tokens[at + stage.Length].Colon) opened = Math.Max(opened, at + stage.Length);
        for (var i = at; i < end; i++)
        {
            // (a sentence that begins with «و سپس …»، «در ادامه …» begins again after it)
            if (way.Pattern.Anchored && i > at && !Begins(i)) { if (i > opened) break; continue; }
            foreach (var (to, of) in way.Pattern.Match(this, i))
                if (to > i && new Said(this, i, to, of) is var said && way.Make(said) is { } text && text != _text.Raw(i, to - 1) && !said.Drops) return (i, to, text);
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

    /// <summary>Asked again for every way: known once (a text of nothing but openings has many roads back to its beginning).</summary>
    private bool?[]? _begins;

    public bool Begins(int i) => (_begins ??= new bool?[Count + 1])[i] ??= Begins(i, 0);

    /// <summary>Whether only openings stand before it («در مرحله بعد»: its last word opens too, the words before that do not).</summary>
    private bool Begins(int i, int leads)
    {
        if (Opens(i)) return true;
        if (_text.Tokens[i - 1].Number && _text.Tokens[i].Before.AsSpan().IndexOfAny(".)-–:") >= 0 && Opens(i - 1)) return true;
        // («مرحله دوم: مسئول تدارکات …»: after what its stage is called)
        if (_text.Tokens[i].Colon) for (var n = 1; n <= 4 && i - n >= 0; n++) if (_text.StageAt(i - n) is { } stage && stage.Length == n && Opens(i - n)) return true;
        if (leads == MaxLeads) return false;
        for (var n = 1; n <= 5 && i - n >= 0 && _text.SentenceOf(i - n) == _text.SentenceOf(i); n++)
            if (_text.Starts(i - n, Lexicon.Leads, i) == n && Begins(i - n, leads + 1)) return true;
        return false;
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

    /// <summary>Who does a clause, whatever it comes after («بعد از تأیید او | مدیر مستقیم …»).</summary>
    private List<SaidActor> Doers(Clause c)
    {
        var asides = _who.Asides(c);
        return _who.Performers(asides.Count == 0 ? c : c.With([.. c.At.Where(i => !asides.Any(a => i >= a.From && i <= a.To))]));
    }

    private SaidActor? Named(int from, int to) => _who.NameAt(new Clause { At = [.. Enumerable.Range(from, to - from)] }, 0);

    public IEnumerable<int> WhoAt(int i, int limit)
    {
        if (Someone(i) is not { } to || to > limit || _text.Starts(i, Lexicon.Applicants) != 0) yield break;
        yield return to;
        // («کارشناس | ملک را ارزیابی»: what the work is done on)
        if (to == i + 2 && to < limit && Word(to) is "را" or "رو" && Word(i) is "کارشناس" or "متصدی" or "کارمند" or "مسئول" or "بازرس" or "تکنسین" or "مدیر" or "رئیس") yield return to - 1;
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
            // («بین ۵۰۰ و ۷۰۰»: the «و» between two numbers is no part of the first)
            if (Word(to - 1) == "و") continue;
            if (PersianAmount.TryParse(_text.Raw(i, to - 1), out _)) last = to; else break;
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
        if ((Lexicon.Approve.Contains(Word(i)) || Word(i) == "امضا") && !Lexicon.CodeOf(Word(i - 1), Word(i), Word(i + 1), Word(i + 2))) yield return i + 1;
    }

    /// <summary>The word of a choice, or a quality made of it («کالاهای فروشی» of «فروش»).</summary>
    private static bool OfKind(string option, string word) => ProcessText.SameWord(word, option) || option.Length > 3 && word == option + "ی";

    public IEnumerable<int> OptionAt(int i, int limit)
    {
        foreach (var (_, _, words) in _options.OrderByDescending(o => o.Words.Length))
            if (words.Length > 0 && i + words.Length <= limit && Enumerable.Range(0, words.Length).All(k => OfKind(words[k], Word(i + k)))) yield return i + words.Length;
    }

    public IEnumerable<int> ThingsAt(int i, int limit)
    {
        // («پیشنهاد تکراری رد می‌شود … پیشنهاد جدید را …»: one of them by what is wrong with it, or not)
        if (i + 2 < limit && (Lexicon.Things.Contains(Word(i)) || Word(i) is "کالا" or "کالای" or "مدرک" or "فاکتور" or "دستگاه" or "رزومه" or "طرح" or "مقاله" or "اثر") && (Lexicon.Flaws.Contains(Word(i + 1)) || Lexicon.Soundness.Contains(Word(i + 1)))) yield return i + 1;
        // «خریدهای»، «درخواست‌های خرید»، «مبالغ»
        for (var to = i + 1; to <= Math.Min(limit, i + 4); to++)
            if (Word(to - 1) is "های" or "ها" or "هایی" or "کارکنان" or "کارمندان" or "مشتریان" or "متقاضیان" or "همکاران" or "افراد" or "کسانی" || Word(to - 1).Length > 4 && Word(to - 1).EndsWith("های", StringComparison.Ordinal) || Lexicon.Singular(Word(to - 1)) != Word(to - 1)) { yield return to; yield break; }
    }

    // ================================================================== what was said

    /// <summary>A match, and what the rest of the text says of its words.</summary>
    private sealed class Said(WaysText text, int from, int to, Dictionary<string, (int From, int To)> of)
    {
        private readonly HashSet<string> _asked = new(StringComparer.Ordinal);
        private bool Part(string name, out (int From, int To) s)
        {
            _asked.Add(name);
            return of.TryGetValue(name, out s);
        }

        /// <summary>A part of it that says somebody does something, and that the plain form never looked at: it would be lost («اگر مثبت بود | رئیس شعبه
        /// تأیید می‌کند و درخواست | به اداره چاپ ارسال می‌شود»).</summary>
        public bool Drops => of.Any(x => !_asked.Contains(x.Key) && x.Value.To > x.Value.From && Enumerable.Range(x.Value.From, x.Value.To - x.Value.From).ToList() is var at
            && at.Any(i => !text._text.Tokens[i].InParens && !text._text.Tokens[i].Quoted && (Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.NounVerbs.Contains(text.Word(i)) || Lexicon.Continuous.Contains(text.Word(i)) || Lexicon.JoinedVerb(text.Word(i))))
            && at.Any(i => Lexicon.Work.Contains(text.Word(i)) || Lexicon.WorkToo.Contains(text.Word(i)) || Lexicon.Approve.Contains(text.Word(i)) || Lexicon.Review.Contains(text.Word(i)))
            && (at.Any(i => text.Word(i) == "را") || text._who.All(new Clause { At = at }, labelled: true).Count > 0));

        public string this[string name]
        {
            get
            {
                if (!Part(name, out var s) || s.To <= s.From) return "";
                var words = text._text.Raw(s.From, s.To - 1);
                // («… را ثبت می‌کند (مهلت: ۲ روز)»: with the bracket that closes it)
                return text._text.Tokens[s.To - 1].InParens && words.Count(c => c == '(') > words.Count(c => c == ')') ? words + ")" : words;
            }
        }
        public bool Has(string name) => Part(name, out var s) && s.To > s.From;
        public IEnumerable<string> Words(string name) => Part(name, out var s) ? Enumerable.Range(s.From, s.To - s.From).Select(text.Word) : [];
        public string Word(string name) => Words(name).FirstOrDefault() ?? "";
        /// <summary>The word right after the match, whatever parts them.</summary>
        public string Next => to < text.Count ? text.Word(to) : "";
        /// <summary>Brackets follow it («نمره می‌دهند (۱ تا ۱۰)»).</summary>
        public bool Bracketed => to < text.Count && text._text.Tokens[to].Opens;
        /// <summary>The verb right after a part («ناقص | بود»، «ایراد | داشت»), as it was said.</summary>
        public string WasOf(string name) => Part(name, out var s) && s.To < text.SentenceEnd(from) ? text._text.Raw(s.To, s.To + (s.To + 1 < text.SentenceEnd(from) && text.Word(s.To) is "داشته" or "نداشته" ? 1 : 0)) : "";
        public bool Holds(string name, params string[] words) => Words(name).Any(words.Contains);
        /// <summary>A part without the words at its end that are left out.</summary>
        public string Lead(string name, Func<string, bool> but)
        {
            if (!Part(name, out var s)) return "";
            var end = s.To;
            while (end > s.From && but(text.Word(end - 1))) end--;
            return end > s.From ? text._text.Raw(s.From, end - 1) : "";
        }
        /// <summary>A part up to one of its words, and what comes after that.</summary>
        public (string Before, string After)? Cut(string name, string at)
        {
            if (!Part(name, out var s) || Enumerable.Range(s.From, s.To - s.From).FirstOrDefault(i => text.Word(i) == at, -1) is not (>= 0 and var k)) return null;
            return (k > s.From ? text._text.Raw(s.From, k - 1) : "", k + 1 < s.To ? text._text.Raw(k + 1, s.To - 1) : "");
        }
        /// <summary>A part begins after a pause.</summary>
        public bool After(string name) => Part(name, out var s) && text.Pause(s.From);
        /// <summary>It goes on with another name («…، معاون شعبه و مدیر مالی»).</summary>
        public bool More => to < text.SentenceEnd(from) && (text.Word(to) is "و" or "یا" ? to + 1 < text.SentenceEnd(from) && text.Someone(to + 1) is not null : text.Pause(to) && text.Someone(to) is not null);
        /// <summary>The first of the places, for what stands before it.</summary>
        public string Before => from > 0 && text._text.SentenceOf(from - 1) == text._text.SentenceOf(from) ? text.Word(from - 1) : "";
        /// <summary>Whoever starts, as they were last called before this in the sentence («نتیجه را به مشتری اعلام می‌کند و از او می‌پرسد …»); empty when they were not.</summary>
        public string Applicant => Enumerable.Range(0, from).Reverse().TakeWhile(i => text._text.SentenceOf(i) == text._text.SentenceOf(from)).FirstOrDefault(i => text._text.Starts(i, Lexicon.Applicants) > 0, -1) is >= 0 and var at0 ? text._text.Raw(at0, at0 + text._text.Starts(at0, Lexicon.Applicants) - 1) : "";
        /// <summary>What is said before «را» in front of the match is one of these («درخواست را | رئیس شعبه امضا می‌کند»).</summary>
        public bool Fronted(params string[] words) => from > 1 && words.Contains(text.Word(from - 2));
        /// <summary>A part is some information the text says is entered.</summary>
        public bool Labelled(string name) => text._labels.Contains(ComposerText.Norm(this[name]));
        /// <summary>The same, in the description an instruction is about.</summary>
        public bool Asked(string name) => There._labels.Contains(ComposerText.Norm(this[name]));
        /// <summary>Nobody did anything before this.</summary>
        public bool Early0 => text._text.SentenceOf(from) <= 2 && !text._text.Clauses.Any(c => c.At.Count > 0 && c.At[^1] < from && text._who.Performers(c).Count > 0);
        /// <summary>One of the first sentences, before anybody else does anything.</summary>
        public bool Early => text._text.SentenceOf(from) is > 0 and <= 2 && !text._text.Clauses.Where(c => c.At.Count > 0 && c.At[^1] < from).Any(c => text._who.Performers(c).Any(w => w.Actor.Kind != ActorKinds.Initiator));
        /// <summary>The sentence before gives somebody a time for something, and a part says they did not do it («… باید تا پایان مدت سند را برگرداند. اگر برنگرداند …»).</summary>
        public bool Undone(string name)
        {
            if (!Part(name, out var s) || s.To - s.From is < 1 or > 4) return false;
            // («ظرف سه روز تأیید کند. اگر تأیید نکرد …»: a refusal, not a time that passed)
            if (Words(name).Any(Lexicon.Approve.Contains)) return false;
            var before = Enumerable.Range(0, from).Where(i => text._text.SentenceOf(i) == text._text.SentenceOf(from) - 1 && !text._text.Tokens[i].InParens).ToList();
            // («باید تا دو روز جواب بدهد، اگر نداد …»: said in one breath)
            if (Enumerable.Range(0, from).Where(i => text._text.SentenceOf(i) == text._text.SentenceOf(from) && !text._text.Tokens[i].InParens).ToList() is { Count: >= 4 } same) before = same;
            while (before.Count > 4 && text.Word(before[^1]) is "و" or "ولی" or "اما") before.RemoveAt(before.Count - 1);
            if (before.Count < 4 || !before.Any(i => text.Word(i) is "ظرف" or "حداکثر" or "نهایتا" or "مهلت" or "طی" || text.Word(i) == "تا" && text.Word(i + 1) is not ("از" or "به"))) return false;
            var (did, no) = (text.Word(before[^1]), text.Word(s.To - 1));
            // («… تحویل دهد. اگر تحویل نداد»: the same work)
            // («تا سه روز کارت را صادر می‌کند. اگر صادر نشد …»: the same work, said of what it is done on)
            return (Lexicon.Negates(did, no) || no is "نشد" or "نشود" or "نشه" or "نشده" && s.To - s.From >= 2 && before.Take(before.Count - 1).LastOrDefault(i => text.Word(i) is not ("می" or "را" or "رو" or "هم"), -1) is >= 0 and var deed && ProcessText.SameWord(text.Word(deed), text.Word(s.To - 2))) && Enumerable.Range(s.From, s.To - s.From - 1).Select(text.Word).Where(w => !Lexicon.Filler.Contains(w)).All(w => before.Any(i => ProcessText.SameWord(text.Word(i), w)));
        }

        /// <summary>A length of time was given somebody in this sentence or the one before («برای این کار یک هفته وقت دارد. اگر نتوانست …»).</summary>
        public bool TimedBefore => text._text.Durations.Any(d => d.To < from && text._text.SentenceOf(from) - text._text.SentenceOf(d.From) is 0 or 1 && d.Kind == SaidDuration.Deadline);

        /// <summary>What was asked before this with «… دارد یا نه» and a part speaks of («اعتراض» of «اگر در این مدت اعتراضی نکرد»); null when it was not.</summary>
        public string? Whether(string name)
        {
            var words = Words(name).Where(w => !Lexicon.Filler.Contains(w) && w is not ("هیچ" or "او" or "کارمند" or "کسی")).ToList();
            if (words.Count is 0 or > 3) return null;
            for (var i = 0; i + 3 < from; i++)
                if (text.Word(i) == "که" && Enumerable.Range(i + 1, 4).FirstOrDefault(k => k + 2 < from && text.Word(k) == "دارد" && text.Word(k + 1) == "یا" && text.Word(k + 2) == "نه", -1) is > 0 and var has
                    && Enumerable.Range(i + 1, has - i - 1).ToList() is { Count: > 0 } asked && words.All(w => asked.Any(k => ProcessText.SameWord(text.Word(k), w) || text.Word(k) + "ی" == w))) return text._text.Raw(i + 1, has - 1);
            return null;
        }

        /// <summary>The same words stand somewhere else in the text too (whoever a part names does something there).</summary>
        public bool Elsewhere(string name)
        {
            if (!Part(name, out var s) || s.To <= s.From) return false;
            var said = Enumerable.Range(s.From, s.To - s.From).Select(text.Word).ToList();
            return Enumerable.Range(0, text.Count).Any(i => i != s.From && i + said.Count <= text.Count && Enumerable.Range(0, said.Count).All(k => text.Word(i + k) == said[k]));
        }

        /// <summary>The marks the text named before this, each with what it goes from and to («امتیاز نظم، امتیاز همکاری هر کدام از ۱ تا ۱۰»).</summary>
        public List<(string What, string Limits)> MarksBefore()
        {
            var found = new List<(string What, string Limits)>();
            for (var i = 0; i < from; i++)
            {
                if (text.Word(i) is not ("امتیاز" or "نمره") || text._text.Tokens[i].Quoted) continue;
                var (end, to) = (text.SentenceEnd(i), i + 1);
                while (to < Math.Min(end, from) && to - i <= 5 && !text.Pause(to) && !text._text.Tokens[to].Opens && !text._text.Tokens[to].Number && text.Word(to) is not ("و" or "را" or "رو" or "هر" or "هرکدام" or "هریک" or "همگی" or "از" or "بین" or "می" or "باید") && !Lexicon.Continuous.Contains(text.Word(to)) && !Lexicon.Finite.Contains(text.Word(to))) to++;
                if (to == i + 1) continue;
                var numbers = Enumerable.Range(to, Math.Max(0, end - to)).Where(x => text._text.Tokens[x].Number).Take(2).ToList();
                var limits = numbers is [var low, var high] && high == low + 2 && text.Word(low + 1) is "تا" or "الی" ? $" ({text._text.Raw(low, low)} تا {text._text.Raw(high, high)})" : "";
                if (text._text.Raw(i, to - 1) is var what && !found.Any(x => ComposerText.Norm(x.What) == ComposerText.Norm(what))) found.Add((what, limits));
            }
            return found;
        }

        /// <summary>Somebody approved right before this (whose approval it is, is said already).</summary>
        public bool Approved => text._text.Clauses.LastOrDefault(c => c is { IsCondition: false, IsTime: false, HasVerb: true, At.Count: > 0 } && c.At[^1] < from) is { } last && last.At.Any(i => Lexicon.Approve.Contains(text.Word(i)));
        /// <summary>A part begins with what only opens a sentence («سپس»، «۳-»).</summary>
        public bool Opens(string name) => Part(name, out var s) && (text._text.Starts(s.From, Lexicon.Leads) > 0 || text._text.Tokens[s.From].Number);
        /// <summary>Somebody had to agree before this («رئیس شعبه مقصد هم باید موافق باشد»).</summary>
        public bool Agreed => Enumerable.Range(0, from).Any(i => text.Word(i) is "موافق" or "موافقت");
        /// <summary>Somebody approved somewhere before this.</summary>
        public bool ApprovedBefore => Enumerable.Range(0, from).Any(i => Lexicon.Approve.Contains(text.Word(i)));
        /// <summary>A vote was spoken of before.</summary>
        public bool VotedBefore => Enumerable.Range(0, from).Any(i => text.Word(i) is "رای" or "رایگیری" or "نظر");
        /// <summary>A title and a unit one after the other, each whole in the directory («مدیر مالی اداره مالی»): two of them; null when it is one name.</summary>
        public (string One, string Two)? Split(string name)
        {
            if (!Part(name, out var s)) return null;
            for (var i = s.From + 2; i < s.To; i++)
                if (text.Word(i) is "اداره" or "واحد" or "کمیته" or "هیئت" or "هییت" or "دبیرخانه" or "حسابداری" or "خزانه" && text._who.Holds(text._text.Raw(s.From, i - 1)) && text._who.Holds(text._text.Raw(i, s.To - 1))) return (text._text.Raw(s.From, i - 1), text._text.Raw(i, s.To - 1));
            return null;
        }
        /// <summary>A part is information whoever starts gives («علت»، «شعبه مقصد، دلیل و تاریخ»), said before anybody else does anything.</summary>
        public bool Told(string name) => text._text.SentenceOf(from) <= 2 && !text._text.Clauses.Where(c => c.At.Count > 0 && c.At[^1] < from).Any(c => text._who.Performers(c).Any(w => w.Actor.Kind != ActorKinds.Initiator)) && ComposerText.Words(this[name]).Select(Lexicon.Read).ToList() is { Count: >= 1 and <= 14 } w && w.Any(x => x is "علت" or "دلیل" or "نام" or "تاریخ" or "مبلغ" or "شماره" or "نشانی" or "نوع" or "شرح" or "مدت" or "محل" or "زمان") && !w.Any(x => x is "به" or "که" || Lexicon.Finite.Contains(x));
        /// <summary>What comes after it waits for a decision («پس از تصویب، …»، «در صورت تأیید …»).</summary>
        public bool Decided => Enumerable.Range(to, Math.Max(0, Math.Min(text.Count, to + 40) - to)).Any(i => (Lexicon.Approve.Contains(text.Word(i)) || text.Word(i) is "رد") && Enumerable.Range(Math.Max(to, i - 3), i - Math.Max(to, i - 3)).Any(j => text.Word(j) is "پس" or "بعد" or "صورت" or "اگر" or "از"));
        /// <summary>A part compares with a number, or names a choice.</summary>
        public bool Compares(string name) => Part(name, out var s) && Enumerable.Range(s.From, s.To - s.From).Any(i => text._text.Tokens[i].Number || text.Word(i) is "میلیون" or "میلیارد" or "تومان" or "ریال" || text.OptionAt(i, s.To).Any());
        /// <summary>One of these things was spoken of before («شماره سند» is no paper).</summary>
        public bool Earlier(params string[] words) => Enumerable.Range(0, to).Any(i => words.Contains(text.Word(i)) && text.Word(i - 1) is not ("شماره" or "تاریخ" or "کد" or "مبلغ"));
        public bool Sentence(params string[] words) => Enumerable.Range(0, text.Count).Any(i => text._text.SentenceOf(i) == text._text.SentenceOf(from) && words.Contains(text.Word(i)));
        /// <summary>The sentence alone holds two amounts and one condition («اگر بین ۵۰۰ و ۷۰۰ باشد …»), whatever its neighbours say.</summary>
        public bool AloneBetween
        {
            get
            {
                var (n, ifs) = (0, 0);
                for (var i = 0; i < text.Count; i++)
                    if (text._text.SentenceOf(i) == text._text.SentenceOf(from))
                        if (text.NumberAt(i, text.SentenceEnd(i)).FirstOrDefault() is > 0 and var end) { n++; i = end - 1; }
                        else if (text.Word(i) is "اگر" or "چنانچه") ifs++;
                return n == 2 && ifs == 1;
            }
        }
        /// <summary>An amount was said shortly before this.</summary>
        public bool AmountBefore => Enumerable.Range(Math.Max(0, from - 24), Math.Min(24, from)).Any(i => text._text.SentenceOf(from) - text._text.SentenceOf(i) <= 1 && text.NumberAt(i, from).Any(end => Enumerable.Range(i, Math.Min(end + 1, from) - i).Any(j => text.Word(j) is "میلیون" or "میلیارد" or "هزار" or "تومان" or "ریال" or "درصد") || text._text.Tokens[i].Number && i > 0 && text.Word(i - 1) is "از" or "تا" or "زیر" or "بالای" or "حداکثر" or "حداقل" or "سقف" or "و" or "بین"));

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

        /// <summary>How many different ranges of its kind (money, or time) are said around here: «بالای ۵۰ میلیون»، «تا ۵ روز». Several are a ladder
        /// (<see cref="LadderText"/>); a deadline («ظرف ۲ روز») and the same range said again are none.</summary>
        public int Ranges(string number)
        {
            static bool Time(IEnumerable<string> w) => w.Any(x => x is "روز" or "ساعت" or "هفته" or "ماه" or "سال");
            var here = text._text.SentenceOf(from);
            var time = Time(Words(number));
            var found = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < text.Count; i++)
            {
                if (Math.Abs(text._text.SentenceOf(i) - here) > 1) continue;
                var (more, less) = (text._text.Starts(i, Lexicon.More), text._text.Starts(i, Lexicon.Less));
                if (more > 0 && text.Word(i + more) is "ان" or "این") { found.Add("that"); continue; }
                var n = Math.Max(Math.Max(more, less), text.Word(i) is "تا" or "حداکثر" or "حداقل" ? 1 : 0);
                if (n == 0 || i + n >= text.Count || text.NumberAt(i + n, text.SentenceEnd(i)).FirstOrDefault() is not (> 0 and var end)) continue;
                var words = Enumerable.Range(i + n, Math.Min(text.Count, end + 1) - i - n).Select(text.Word).ToList();
                if (Time(words) != time || text._text.Durations.Any(d => d.From == i + n && d.Kind == SaidDuration.Deadline)) continue;
                found.Add((more > 0 ? ">" : "<") + (PersianAmount.TryParse(string.Join(' ', words.Take(end - i - n)), out var v) ? v.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Join(' ', words)));
            }
            return found.Count;
        }

        public bool First => text._text.SentenceOf(from) == text._text.SentenceOf(0);

        /// <summary>The first of the text who does something is this one («منشی مدیرعامل … . در صورت رد، منشی …»).</summary>
        public bool Began(string name) => Word(name) is { Length: > 0 } head && text._text.Clauses.Where(c => c.At.Count > 0 && c.At[^1] < from).Select(c => text._who.Performers(c)).FirstOrDefault(w => w.Count > 0) is [var first, ..] && ProcessText.SameWord(text.Word(first.From), head)
            && (SameWho(name, first) || Words(name).Count() == 1);

        /// <summary>One word that the first thing done opens with («بازاریاب شماره مشتری … را ثبت می‌کند»): whoever began, though no list knows them.</summary>
        public bool Opened(string name) => Words(name).Count() == 1 && Enumerable.Range(0, from).FirstOrDefault(i => text.Word(i) == Word(name), -1) is >= 0 and var i && (i == 0 || text._text.Tokens[i].Colon || text._text.SentenceOf(i) != text._text.SentenceOf(i - 1)) && (text._text.Tokens[i].Colon || !text._text.Clauses.Any(c => c.HasVerb && c.At.Count > 2 && c.At[^1] < i)) && !Lexicon.Data.Contains(Word(name)) && !Lexicon.Things.Contains(Word(name)) && !Lexicon.Filler.Contains(Word(name));
        /// <summary>Whoever was last said to do something before this, in the text's own words.</summary>
        public string Last => text._text.Clauses.Where(c => c.At.Count > 0 && c.At[^1] < from).Reverse().Select(c => text._who.Performers(c)).FirstOrDefault(w => w.Count > 0) is [.., var w] && w.Actor.Kind != ActorKinds.SameAs ? text._text.Raw(w.From, w.To) : "";

        public SaidActor? Who(string name) => Part(name, out var s) ? text.Named(s.From, s.To) : null;
        public bool SameWho(string a, SaidActor b) => Who(a)?.Actor is { } x && Alike(x, b.Actor);
        /// <summary>Whoever a part names does something in what is said next («بخشنامه برای همه رؤسای شعب ارسال شود. هر رئیس شعبه …»).</summary>
        public bool DoesNext(string name) => Who(name) is { } x && text._text.Clauses.Where(c => c.At.Count > 0 && c.At[0] >= to).Take(2).Any(c => text._who.Performers(c).Any(w => Alike(x.Actor, w.Actor)));
        public bool SameWho(string a, string b) => Who(a)?.Actor is { } x && Who(b)?.Actor is { } y && Alike(x, y);
        /// <summary>Somebody named in a part of it.</summary>
        public SaidActor? Named(string name) => Part(name, out var s) ? text._who.All(new Clause { At = [.. Enumerable.Range(s.From, s.To - s.From)] }, labelled: true).FirstOrDefault(a => a.Actor.Kind != ActorKinds.Initiator) : null;

        /// <summary>
        /// An office of the organisation, not of the country: what «اداره …»، «دفتر …»، «شعبه …» is called is the name of one of its units, or an office every
        /// organisation has («اداره حقوقی»); «اداره مالیات»، «اداره ثبت»، «دفتر اسناد رسمی» stand outside. A title or another kind of unit is somebody of its own.
        /// </summary>
        public bool InHouse(string name) => Word(name) is not ("اداره" or "دفتر" or "شعبه" or "کمیسیون" or "مرکز") || Words(name).Count() == 1
            || Part(name, out var s) && (text._text.Starts(s.From + 1, Lexicon.Offices, s.To) > 0 || Named(name) is { Guess: false } known && known.From == s.From && known.To == s.To - 1);

        private WaysText There => text._of ?? text;

        /// <summary>The clauses elsewhere (in the description an instruction is about) where this person does something.</summary>
        private IEnumerable<(Clause Clause, SaidActor Who)> Doing(PlanActor who)
        {
            var there = There;
            // («کارشناس حقوقی یک هفته فرصت دارد» says nothing they do)
            foreach (var c in there._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false, At.Count: > 0 } && (there != text || c.At[^1] < from || c.At[0] >= to) && !(c.At.Any(i => there.Word(i) is "مهلت" or "وقت" or "فرصت" or "پاسخ" or "جواب" or "کار") && there._text.Durations.Any(d => c.At.Contains(d.From)) && !c.At.Any(i => there.Word(i) is not "پاسخ" && (Lexicon.Enter.Contains(there.Word(i)) || Lexicon.Approve.Contains(there.Word(i)) || Lexicon.Review.Contains(there.Word(i)))))))
                foreach (var a in there.Doers(c)) if (Alike(a.Actor, who)) yield return (c, a);
        }

        /// <summary>They approve elsewhere, beyond this place.</summary>
        public bool Approves(string name) => Who(name) is { } w && Doing(w.Actor).Any(x => x.Clause.At.Any(i => Lexicon.Approve.Contains(There.Word(i)) || Lexicon.Decide.Contains(There.Word(i))));

        /// <summary>Somebody other than whoever starts does this work somewhere before («اداره مالی … پرداخت می‌کند»).</summary>
        public bool Somebody(string noun) => There._text.Clauses.Any(c => c is { IsCondition: false, IsTime: false, At.Count: > 0 } && c.At.Any(i => There.Word(i) == noun) && There._who.Performers(c).Any(a => a.Actor.Kind != ActorKinds.Initiator));
        /// <summary>A part, where there is one, names somebody.</summary>
        public bool Named2(string name) => Has(name) && Named(name) is not null;

        /// <summary>The case goes back in this sentence («… برای اصلاح برمی‌گردد»); money somebody gives back is none («مبلغ را برمی‌گرداند»).</summary>
        public bool GoesBack => Sentence("برگردد", "برگردند", "برمیگردد", "بازگردد", "برگرده", "برمیگرده", "عودت", "اصلاح", "بازگردانده", "برگردانده") || Enumerable.Range(0, text._text.Tokens.Count - 1).Any(i => text._text.SentenceOf(i) == text._text.SentenceOf(from) && text.Word(i) == "برمی" && text.Word(i + 1) is "گردد" or "گردند" or "گرده" or "گردن");
        /// <summary>They do something elsewhere, whatever it is.</summary>
        public bool Works(string name) => Who(name) is { } w && Doing(w.Actor).Any();

        /// <summary>The one who approves elsewhere whose name holds these words («امور شعب» → «مدیر امور شعب»), or the first but one of them.</summary>
        public string? Approver(string? name, string? but = null)
        {
            var called = name is null ? [] : Words(name).ToList();
            var not = but is null ? null : Who(but)?.Actor;
            var there = There;
            foreach (var c in there._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false, At.Count: > 0 } && c.At.Any(i => Lexicon.Approve.Contains(there.Word(i)))))
                foreach (var a in there._who.Performers(c).Where(a => a.Actor.Kind != ActorKinds.Initiator && (not is null || !Alike(a.Actor, not))))
                    if (called.All(w => ComposerText.Words(there._text.Raw(a.From, a.To)).Select(Lexicon.Read).Contains(w))) return there._text.Raw(a.From, a.To);
            return null;
        }

        /// <summary>They do something elsewhere.</summary>
        public bool Acts(string name) => Who(name) is { } w && Doing(w.Actor).Any();
        /// <summary>They were said to do something before this («رئیس شعبه مقصد حداکثر ظرف ۵ روز نظر بدهد» of somebody who only comes later is work of its own).</summary>
        public bool Acted(string name) => Who(name) is { } w && Doing(w.Actor).Any(x => There != text || x.Clause.At[^1] < from);
        public bool Acts(SaidActor? who) => who is not null && Doing(who.Actor).Any();
        /// <summary>They do some work of their own elsewhere: more than that something goes to them.</summary>
        public bool Labours(string name) => Who(name) is { } w && Doing(w.Actor).Any(x => x.Clause.HasVerb && x.Who.Part is SaidActor.Subject or SaidActor.By && !x.Clause.At.Any(i => There.Word(i) is "مهلت" or "فرصت" or "وقت"));
        /// <summary>Something is brought before a body of people here, and the words are of no ladder of amounts («تا ۵۰۰ میلیون در کمیته استان و بیشتر از آن در
        /// کمیته مرکزی مطرح می‌شود»): <paramref name="what"/> is what is brought.</summary>
        public bool Meets(string what)
        {
            var ifs = Enumerable.Range(0, text.Count).Count(i => text._text.SentenceOf(i) == text._text.SentenceOf(from) && text.Word(i) is "اگر" or "چنانچه");
            return Who("who")?.Actor.Kind == ActorKinds.Group && Words(what).Count() <= 6 && !this[what].Contains('،')
                && (Numbers == 0 || ifs == 1 && Before is "بود" or "باشد" or "باشه" or "شد" or "شود" or "بشود" or "داشت" or "است" or "نبود" or "نباشد" or "نداشت")
                && !Words(what).Any(w => w is "از" or "بیشتر" or "بالاتر" or "تا" or "اگر" or "را" || Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || Lexicon.JoinedVerb(w));
        }

        /// <summary>A part begins with somebody.</summary>
        public bool Names(string name) => Part(name, out var s) && text.Someone(s.From) is not null;

        /// <summary>The match opens its sentence, or what follows a title («ثبت سفارش غذا: هر روز …»).</summary>
        public bool Leads => from == 0 || text.Begins(from) || text._text.Tokens[from].Colon;

        /// <summary>Nobody and nothing stands before it in its clause («در پایان | به مشتری زنگ می‌زنند»).</summary>
        public bool Alone => text._text.Clauses.FirstOrDefault(c => c.At.Contains(from)) is not { } c || c.At.TakeWhile(i => i < from).ToList() is { Count: 0 } || text._text.OnlyLeads([.. c.At.TakeWhile(i => i < from)]);

        /// <summary>The words of the match before one of these, the last of it, its second word, and the word after a part: as they are written.</summary>
        public string Before0(params string[] words) => Enumerable.Range(from, to - from).FirstOrDefault(i => words.Contains(text.Word(i)), -1) is > 0 and var at && at > from ? text._text.Raw(from, at - 1) : "";
        public string Last0 => text._text.Raw(to - 1, to - 1);
        public string Second0 => text._text.Raw(from + 1, from + 1);
        /// <summary>The word right after its first part («حکم | صادر»).</summary>
        public string Word1 => of.Values.Where(p => p.To > p.From).Select(p => p.To).DefaultIfEmpty(from).Min() is var next && next < to ? text._text.Raw(next, next) : "";
        public string After0(string name) => Part(name, out var s) && s.To < to ? text._text.Raw(s.To, s.To) : "";

        /// <summary>The first word of the match, as it is written.</summary>
        public string Word0 => text._text.Raw(from, from);

        /// <summary>A part says that nothing is wrong («مشکلی نداشت»، «همه چیز درست بود»، «نبود مغایرت»).</summary>
        public bool Fine(string name)
        {
            var w = Words(name).ToList();
            if (w.Count is 0 or > 7) return false;
            var no = w.Any(x => Lexicon.Negative.Contains(x) || x is "نداشت" or "نبود" or "نباشد" or "نداشته" or "ندارد" or "نیست" or "ندید" or "عدم" or "بدون" or "بی" or "فقدان");
            return w.Any(x => Lexicon.Findings.Contains(x) || x is "موردی" or "خطا" or "خطایی" or "اختلاف" or "اختلافی" or "مانعی" or "ایرادات") ? no
                : !no && w.Any(Lexicon.Fine.Contains);
        }

        /// <summary>One of these words is in the match.</summary>
        public bool Holds0(params string[] words) => Enumerable.Range(from, to - from).Any(i => words.Contains(text.Word(i)));
        /// <summary>«واحد مربوطه» (or «آن واحد»، «مدیر واحد مربوطه») begins a clause after this: what the unit concerned does is said there.</summary>
        public bool Concerned => text._text.Clauses.Any(c => c is { IsCondition: false, HasVerb: true, At.Count: > 2 } && c.At[0] >= to && Enumerable.Range(0, Math.Min(5, c.At.Count - 1)).Any(k =>
            text.Word(c.At[k]) is "واحد" or "شعبه" or "اداره" or "بخش" && (text.Word(c.At[k + 1]) is "مربوط" or "مربوطه" or "ذیربط" or "مذکور" || k > 0 && text.Word(c.At[k - 1]) is "ان" or "این" or "همان") && !(k > 0 && text.Word(c.At[k - 1]) is "به" or "از" or "در")));
        /// <summary>They do something in the matched words themselves.</summary>
        public bool Acts(SaidActor who, bool inside) => inside && text._text.Clauses.Any(c => c is { IsCondition: false, IsTime: false, At.Count: > 0 } && c.At[0] >= from && c.At[^1] < to && text._who.Performers(c).Any(a => Alike(a.Actor, who.Actor)));
        /// <summary>Whoever does the first work of the text, after whoever starts it.</summary>
        public SaidActor? Begins => There._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false, At.Count: > 0 }).SelectMany(c => There._who.Performers(c)).FirstOrDefault(a => a.Actor.Kind != ActorKinds.Initiator);
        /// <summary>Whoever works last before this, whoever started aside.</summary>
        public SaidActor? Latest => There._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false, At.Count: > 0 } && c.At[^1] < from).SelectMany(c => There._who.Performers(c)).LastOrDefault(a => a.Actor.Kind is not (ActorKinds.Initiator or ActorKinds.SameAs));
        /// <summary>Whoever does the last work of the text, but this one.</summary>
        public SaidActor? Ends(string but) => There._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false, At.Count: > 0 }).SelectMany(c => There._who.Performers(c)).LastOrDefault(a => a.Actor.Kind != ActorKinds.Initiator && !SameWho(but, a));
        /// <summary>A name of the description in its own words.</summary>
        public string Written(SaidActor a) => There._text.Raw(a.From, a.To);

        /// <summary>They do this work elsewhere.</summary>
        public bool Does(string name, string work) => Who(name) is { } w && Doing(w.Actor).Any(x => x.Clause.At.Any(i => Same(There.Word(i), Word(work))));

        /// <summary>All they do elsewhere is about these words («… نتیجهٔ استعلام را ثبت می‌کند»).</summary>
        public bool Only(string name, string about) => Who(name) is { } w && Doing(w.Actor).Select(x => x.Clause).ToList() is { Count: > 0 } all && all.All(c => ComposerText.Words(about).Any(x => c.At.Any(i => Same(There.Word(i), x))));

        /// <summary>Whoever does this work elsewhere, in the text's own words; null for none or several.</summary>
        public string? Doer(string work, string? but = null)
        {
            var there = There;
            var not = but is null ? null : Who(but)?.Actor;
            var found = there._text.Clauses.Where(c => c is { IsCondition: false, IsTime: false, HasVerb: true, At.Count: > 0 } && (there != text || c.At[^1] < from || c.At[0] >= to) && c.At.Any(i => Words(work).Any(w => Same(there.Word(i), w) && !Lexicon.Filler.Contains(w))))
                .SelectMany(c => there._who.Performers(c)).Where(a => a.Actor.Kind is not ActorKinds.SameAs && (not is null || !Alike(a.Actor, not))).DistinctBy(a => (a.Actor.Kind, ComposerText.Norm(a.Actor.Name ?? a.Actor.Text))).ToList();
            return found is [var one] ? there._text.Raw(one.From, one.To) : null;
        }

        /// <summary>The information this choice belongs to.</summary>
        public string Label(string option) => text._options.FirstOrDefault(o => o.Words.Length == Words(option).Count() && o.Words.Zip(Words(option)).All(x => OfKind(x.First, x.Second))).Label ?? "";
        public string Option(string option) => text._options.FirstOrDefault(o => o.Words.Length == Words(option).Count() && o.Words.Zip(Words(option)).All(x => OfKind(x.First, x.Second))).Option ?? this[option];

        /// <summary>The sentence goes on with another choice of the same information («درخواست فنی به … ارجاع می‌شود، درخواست مالی به …»): its cases are read together (<see cref="ChoiceText"/>).</summary>
        public bool OtherCase(string option) => Label(option) is { Length: > 0 } label && Option(option) is var said && Part(option, out var at) && Enumerable.Range(at.To, Math.Max(0, text.SentenceEnd(from) - at.To)).Any(i => !text._text.Tokens[i].InParens
            && text._options.Any(o => o.Label == label && o.Option != said && i + o.Words.Length <= text.SentenceEnd(from) && Enumerable.Range(0, o.Words.Length).All(k => OfKind(o.Words[k], text.Word(i + k)))));

        public string Whole => text._text.Raw(from, to - 1);

        /// <summary>The channel the match names («پیامک»، «ایمیل»).</summary>
        public string Channel => Enumerable.Range(from, to - from).Select(text.Word).FirstOrDefault(w => w is "پیامک" or "ایمیل") ?? "پیام";

        /// <summary>All of it stands in parentheses.</summary>
        public bool InParentheses(string name) => Part(name, out var s) && Enumerable.Range(s.From, s.To - s.From).All(i => text._text.Tokens[i].InParens);

        /// <summary>«بررسی مدارک توسط کارشناس حقوقی و تأیید مدیر مالی»: each work with who does it (and on what); null when a part names nobody.</summary>
        public List<(string Work, string? On, string Who, string Name)>? Pieces(string name)
        {
            if (!Part(name, out var s)) return null;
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

        internal static bool Alike(PlanActor a, PlanActor b) => a.Kind == b.Kind && (a.Kind is ActorKinds.InitiatorManager or ActorKinds.Initiator ? a.Levels == b.Levels : ComposerText.Norm(a.Name ?? a.Text) == ComposerText.Norm(b.Name ?? b.Text)
            // («رئیس شعبه مبدأ»، «رئیس شعبه مقصد»: two of them)
            && (a.Unit is null || b.Unit is null || ComposerText.Norm(a.Unit) == ComposerText.Norm(b.Unit)));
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

    private static readonly Dictionary<string, string> Now = new()
    {
        ["کرد"] = "می‌کند", ["کردند"] = "می‌کنند", ["کرده باشد"] = "می‌کند", ["کرده باشند"] = "می‌کنند", ["داد"] = "می‌دهد", ["دادند"] = "می‌دهند", ["داده باشد"] = "می‌دهد", ["داده باشند"] = "می‌دهند", ["گرفت"] = "می‌گیرد", ["گرفتند"] = "می‌گیرند",
        ["شد"] = "می‌شود", ["شدند"] = "می‌شوند", ["نوشت"] = "می‌نویسد", ["نوشتند"] = "می‌نویسند", ["فرستاد"] = "می‌فرستد", ["فرستادند"] = "می‌فرستند", ["خرید"] = "می‌خرد", ["خریدند"] = "می‌خرند", ["کند"] = "می‌کند", ["کنند"] = "می‌کنند",
    };

    /// <summary>«کالا را تحویل گرفتند» → «کالا را تحویل می‌گیرند»; null when its verb is none of these.</summary>
    private static string? Present(string words)
    {
        var w = Bare(words).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var n = 2; n >= 1; n--)
            if (w.Length > n && Now.TryGetValue(ComposerText.Norm(string.Join(' ', w[^n..])), out var now)) return string.Join(' ', w[..^n]) + " " + now;
        return null;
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

    /// <summary>Who does a piece of work said again: the one named with it, when they do it elsewhere, else whoever does.</summary>
    private static string? Whose(Said m, string work, string who) => m.Has(who) ? (Lexicon.Approve.Contains(m.Word(work)) ? m.Approves(who) : m.Does(who, work)) ? m[who] : null : m.Doer(work);

    /// <summary>A range, then who and what they do: under that condition, unless other ranges stand beside it.</summary>
    private static string? First(Said m, string number, string range)
    {
        var rest = m.Words("rest").ToList();
        // («تا ۲ روز» is a deadline)
        if (range == "تا " && !m.Words(number).Any(w => w is "تومان" or "ریال" or "میلیون" or "میلیارد" or "هزار")) return null;
        if (m.Ranges(number) > 1 || !rest.Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w) || Lexicon.Continuous.Contains(w)) || rest[0] is "وقت" or "مهلت" or "فرصت" or "زمان" || m.Whole.Contains("طول", StringComparison.Ordinal)) return null;
        return $"اگر {range}{m[number]} باشد {m["who"]}{(m.Whole.Contains(" هم ", StringComparison.Ordinal) || m.Whole.Contains(" نیز ", StringComparison.Ordinal) ? " هم" : "")} {Done(Bare(m["rest"]))}.";
    }

    /// <summary>They ask for something («بگذارید»، «باید»): no remark.</summary>
    private static bool Asks(IEnumerable<string> words) => words.Any(w => w is "باید" or "لطفا" or "کنید" or "کن" or "بکنید" or "بکن" or "بدهید" or "بده" or "بگذارید" or "بگذار" or "شود" or "بشود" or "بشه" or "بزنید" or "بزن" or "باشد" or "باشه" or "بفرستید" or "بفرست" or "بگیرید" or "بپرسید" or "کند" or "کنند");

    /// <summary>What follows in the sentence, said again unless it only says why («خیلی‌ها گروهشان را نمی‌دانند»، «چون …»).</summary>
    private static string More(Said m, string name)
    {
        if (!m.Has(name)) return "";
        var words = m.Words(name).ToList();
        if (words[0] is "چون" or "زیرا" || !(Asks(words) || words.Any(w => w is "روز" or "ساعت" or "هفته" or "ماه" or "وقت" or "مهلت" or "تومان" or "ریال" or "پیامک" or "ایمیل" or "خبر"))) return "";
        return " و " + Patterns.Replace(m[name], @"^\s*[،,؛]?\s*(?:و\s+)?", "");
    }

    // ------------------------------------------------------------------ plain forms that take more than a line

    private static string Bare(string sentence) => sentence.TrimEnd('.', ' ', '،', '؛');

    private static string Unquoted(string s) => s.Trim(' ', '«', '»', '"', '،', '.');

    /// <summary>«نوع همکاری‌اش تدریس» → «نوع همکاری تدریس»: whose it is, is said already.</summary>
    private static string Theirs(string s) => TheirEnding().Replace(s, "");

    /// <summary>«رضا محمدی اداره مالی»: somebody, and of what office.</summary>
    [GeneratedRegex(@"^(?:آقای|خانم|جناب)?\s*(?<n>\p{L}[\p{L}\u200c]*(?:\s+(?!از\s|اداره|واحد|شعبه|مدیریت|بخش)\p{L}[\p{L}\u200c]*){0,2})\s*(?:از\s+)?(?<u>(?:اداره|واحد|شعبه|مدیریت|بخش)\s.+)?$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex OfOffice();
    [GeneratedRegex(@"^\s*(?:آقای|خانم|جناب)\s+", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Untitled();
    [GeneratedRegex(@"(?<=\p{L})[\u200c]?(?:اش|شان|شون)(?=\s)|(?<=\p{L}{3})(?:شان|شون)(?=\s)", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex TheirEnding();

    /// <summary>What a work is on, as its object («مدارک» → «مدارک را»).</summary>
    private static string Object(string on) => on.Length == 0 || ComposerText.Norm(on) is "نهایی" ? "" : ComposerText.Words(on)[^1] == "را" ? on : on + " را";

    /// <summary>«تا وقتی که رئیس شعبه تأیید نکرده، اداره مالی نباید پول را پرداخت کند»: the approval first, then the work.</summary>
    private static string? Until(Said m)
    {
        if (m.Words("obj").Count() > 4) return null;
        var first = m.Approves("who") ? "" : $"{m["who"]} تأیید می‌کند.";
        // (what waits is said by itself too, or nothing in particular waits: «کار جلو نمی‌رود»)
        if (m.Named("rest") is not { } waits || m.Acts(waits)) return first;
        var rest = Patterns.Replace(m["rest"].Replace("نباید ", "", StringComparison.Ordinal), @"(?<!\p{L})نمی(?=[\s\u200c])", "می");
        return $"{first} سپس {Done(rest)}".Trim();
    }

    /// <summary>«اگر الف (چیزی را) تأیید کرد»: an approval said nowhere else.</summary>
    private static bool Given(Said m) => !(m.Approves("who") || m.Words("obj").Count() > 4 || m.Holds("obj", "و", "یا", "نه", "ظرف", "طی", "دو", "سه") || m.Named("obj") is not null || m.Holds("rest", "وگرنه"));

    /// <summary>A condition on somebody's «no» is in it.</summary>
    private static bool Refuses(IEnumerable<string> words)
    {
        var w = words.ToList();
        return Enumerable.Range(0, w.Count).Any(i => w[i] is "اگر" or "چنانچه" or "صورت" or "صورتی" or "درصورتی" && w.Skip(i + 1).Take(6).Any(x => x is "رد" or "مخالفت" or "عدم" or "نپذیرفت" or "نپذیرد" or "نکند" or "نکرد" or "نکرده" or "نشد" or "نشود" or "نداد" or "ندهد"));
    }

    /// <summary>«اگر رئیس شعبه تأیید کرد، مدیر مالی … و اگر رد کرد، به کارمند برمی‌گردد»: both are about the one approval.</summary>
    private static string? Either(Said m) => !Given(m) || m.Holds("yes", "اگر", "چنانچه", "وگرنه", "گرنه", "غیر") || m.Word("yes") == "که" ? null : $"{m["who"]} {m["obj"]} تأیید می‌کند. {Bare(m["yes"])}. اگر {m["who"]} رد کرد، {m["no"]}";

    /// <summary>«در صورت تأیید به مشتری پیامک و در صورت رد به او ایمیل زده شود»: the verb at the end is of both.</summary>
    private static string? Both(Said m)
    {
        if (m.Words("a").Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w))) return null;
        var end = m["b"].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var verb = Array.FindLastIndex(end, w => ComposerText.Norm(w) is var n && (Lexicon.Inform.Contains(n) || Lexicon.Work.Contains(n) && n is not ("زده" or "داده" or "فرستاده")));
        return verb < 0 || verb == end.Length - 1 ? null : $"در صورت تأیید {m["a"]} {string.Join(' ', end[(verb + 1)..])}. در صورت رد {m["b"]}";
    }

    /// <summary>The second of two has a work of their own («بررسی و معاون اعتباری تأیید می‌کند»), and nothing else is told of them.</summary>
    private static bool Joined(Said m) => m.Words("rest").Any(w => Lexicon.Work.Contains(w) || Lexicon.WorkToo.Contains(w) || Lexicon.Approve.Contains(w)) && !m.Holds("rest", "را", "رو") && m.Words("rest").Count() <= 8;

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

    /// <summary>«پرونده به کارشناس حقوقی ارجاع می‌شود تا او بررسی کند»: they do it. When, for which or how fast it is sent («ظرف دو روز»، «برای مبالغ
    /// بالای …»، «در صورت کسری مدارک») is said of that.</summary>
    private static string? Sent(Said m)
    {
        var words = m.Words("x").ToList();
        // («بر اساس حوزه پیشنهاد (مالی، فناوری) به کارشناس مربوطه ارجاع می‌شود تا …»: by what it goes is said nowhere else)
        if (words.Any(w => w is "اگر" or "پیامک" or "ایمیل" or "اساس" or "براساس" or "بسته" or "حسب" or "برحسب" or "تفکیک" or "مبنای") || words.Count > 12) return null;
        if (!words.Any(w => w is "صورت" or "برای" or "بعد" or "ظرف" or "پس" or "قبل" or "پیش" or "وقتی" or "زمانی" or "هنگامی" or "حداکثر" or "حداقل" or "طی" or "روز" or "ساعت" or "هفته" or "ماه" or "فقط" or "تنها" or "بیشتر" or "کمتر" or "بالای" or "زیر" or "چنانچه" or "همزمان" or "زمان" || char.IsDigit(w[0])))
            return words.Count > 6 ? null : $"{m["who"]} {m["rest"]}";
        // (without the thing that is sent; «پس از ثبت درخواست»، «در صورت کسری مدارک» are whole)
        var sent = m.Lead("x", w => w is "را" or "هم" or "نیز");
        var last = ComposerText.Words(sent);
        var before = last.Length > 1 && last[^1] is "پرونده" or "درخواست" or "موضوع" or "مورد" or "ان" or "کار" && !(Lexicon.Findings.Contains(last[^2]) || Lexicon.Work.Contains(last[^2]) || Lexicon.Approve.Contains(last[^2]) || last[^2] is "وجود" or "نبود" or "عدم" or "این" or "از") ? m.Lead("x", w => w is "را" or "هم" or "نیز" || w == last[^1]) : last.Length == 1 && Lexicon.Things.Contains(last[0]) ? "" : sent;
        return before.Length == 0 ? $"{m["who"]} {m["rest"]}" : $"{before}، {m["who"]} {m["rest"]}";
    }

    /// <summary>
    /// «رئیس شعبه لازم نیست تأیید کند»: their step goes. «… لازم نیست مبالغ کمتر از ۱۰ میلیون را تأیید کند» leaves it for the others, «… شماره سند را ثبت
    /// کند» takes the one field away, «… منتظر قرارداد بماند» lets both go on at once; what is none of these is left to be told.
    /// </summary>
    private static string? NotNeeded(Said m, string whose)
    {
        var words = m.Words("rest").ToList();
        var who = m[whose];
        // «نه، مدیر مالی لازم نیست، همان رئیس شعبه کافی است»
        if (whose == "who" && m.After("rest")) return $"مرحلهٔ {who} را حذف کن.";
        if ((m.Cut("rest", "منتظر") ?? m.Cut("rest", "معطل")) is { } waits)
        {
            var other = m.Named("rest") is { } named ? PersianText.Clean(named.Actor.Text) : m.Doer("rest", whose);
            return other is null || waits.Before.Length > 0 && !ComposerText.Words(waits.Before).All(w => w is "دیگر" or "دیگه" or "اصلا") ? null : $"{who} و {other} معطل هم نمانند";
        }
        static bool Number(string w) => char.IsDigit(w[0]) || w is "میلیون" or "میلیارد" or "هزار";
        if (m.Cut("rest", "را") is not { } cut)
        {
            if (words.Any(Number)) return null;
            return words.All(w => Bare0.Contains(w) || Lexicon.Approve.Contains(w) || Lexicon.Review.Contains(w) || Lexicon.Finite.Contains(w) || Lexicon.Work.Contains(w) && w is not ("ثبت" or "وارد") && m.Does(whose, "rest")) ? $"مرحلهٔ {who} را حذف کن." : null;
        }
        var what = ComposerText.Words(cut.Before);
        var does = ComposerText.Words(cut.After).ToList();
        if (what.Any(Number)) return does.Any(w => Lexicon.Approve.Contains(w) || Lexicon.Review.Contains(w) || w is "ببیند" or "ببینه" or "بینند") ? $"{(what[0] is "برای" ? "" : "برای ")}{cut.Before} {who} لازم نیست {cut.After}" : null;
        // «… درخواست را تأیید کند»، «… پول را پرداخت کند»: all they do
        if (does.Any(Lexicon.Enter.Contains)) return whose == "app" || !m.Only(whose, cut.Before) ? $"فیلد {cut.Before} را حذف کنید" : $"مرحلهٔ {who} را حذف کن.";
        return whose == "who" && does.Any(w => Lexicon.Approve.Contains(w) || Lexicon.Review.Contains(w) || Lexicon.Work.Contains(w) || Lexicon.WorkToo.Contains(w)) || what.All(w => w is "درخواست" or "پرونده" or "ان" or "این" or "فرم" or "کار") ? $"مرحلهٔ {who} را حذف کن." : null;
    }

    /// <summary>Words after «لازم نیست» that name nothing in particular.</summary>
    private static readonly HashSet<string> Bare0 = Lexicon.Set("هم نیز دیگر دیگه اصلا این ان کار کاری در مرحله وسط درخواست پرونده فرم باشد باشه دخالت نظر بدهد بده انجام می به او بیاید بیاد درگیر هیچ جا جایی چیزی ببیند ببینه نگاه کند کنه بکند بکنه شود بشود");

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

    private static string Substitute(Said m, SaidActor away, string by, string said)
    {
        var who = PersianText.Clean(away.Actor.Text);
        m.Note($"شرح می‌گوید در نبود «{who}»، «{m[by]}» کار را انجام می‌دهد؛ این با «جانشین» در کارتابل «{who}» تعیین می‌شود و مرحلهٔ جدا ندارد.");
        return said;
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
        // («اگر کمتر از ۲۰ باشد …، اگر بین ۲۰ تا ۱۰۰ باشد …»: a whole condition, whatever its neighbours say)
        On("<if> {x}? بین/مابین/از {num} تا/و/الی {num2} <is>", m => m.Words("x").Count() <= 6 && !m.Holds("x", "اگر", "که", "از") ? $"اگر {m["x"]} حداقل {m.Full("num", "num2")} و حداکثر {m["num2"]} باشد" : null),
        On("بین {num} تا/و/الی {num2}", m => m.AloneBetween || m.Numbers == 2 && m.Sentence("اگر", "چنانچه", "برای", "مبالغ", "درصورتی") || m.Before is "های" or "ها" || m.Before.EndsWith("های", StringComparison.Ordinal) || m.Numbers == 2 && m.Words("num2").Any(w => w is "تومان" or "ریال") ? $"حداقل {m.Full("num", "num2")} و حداکثر {m["num2"]}" : null),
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
        On("^ <if> {x} <is> و {y} باشد/باشند/باشه/باشن/است/هست/بود/بودند/شد/شود/بشود/بشه/شه", m => TwoOf(m) ? $"اگر {m["x"]} و {m["y"]} باشد" : null),
        On("^ <if> {x} <is> یا {y} باشد/باشند/باشه/باشن/است/هست/بود/بودند/شد/شود/بشود/بشه/شه", m => TwoOf(m) ? $"اگر {m["x"]} یا {m["y"]} باشد" : null),
        On("^ {main} <if> {cond} <is> ،? <else> {rest$}", m => m.Holds("main", "اگر", "و", "که") || m.Named("main") is null ? null : $"اگر {m["cond"]} باشد، {m["main"]}، در غیر این صورت {m["rest"]}"),
        On("^ {main} مگر این_که/اینکه/ان_که/انکه/وقتی? {cond} <is> که در این/ان صورت {rest$}", m => $"اگر {m["cond"]} باشد، {m["rest"]}، در غیر این صورت {m["main"]}"),
        On("^ {main} مگر این_که/اینکه/ان_که/انکه/وقتی? {cond} <is> که {who2} {rest$}", m => m.Holds("cond", "مرخصی", "ماموریت", "غایب", "نبود", "مسافرت") && m.Named("main") is { } away ? Substitute(m, away, "who2", $"{m["main"]}.") : $"اگر {m["cond"]} باشد، {m["who2"]} {m["rest"]}، در غیر این صورت {m["main"]}"),
        // «اگر …، الف. سپس ب. در غیر این صورت ج.»
        On("^ <if> {a$} . {b$} . <else> {c$}", m => m.Words("b").Any(w => w is "اگر" or "چنانچه") || m.Named("b") is null ? null : $"اگر {m["a"]} و سپس {m["b"]}. در غیر این صورت {m["c"]}"),
        // «برای مبالغ بالای … الف … می‌کند و ب … می‌کند. برای بقیه …»: all of the sentence
        On("^ برای مبالغ/مبلغ/موارد <over> {num} {rest$} . برای? <rest> را? {c$}", m => m.Words("rest").Contains("و") ? $"اگر مبلغ بیشتر از {m["num"]} باشد، {m["rest"]}. در غیر این صورت {m["c"]}" : null),
        On("^ برای مبالغ/مبلغ/موارد <under> {num} {rest$} . برای? <rest> را? {c$}", m => m.Words("rest").Contains("و") ? $"اگر مبلغ کمتر از {m["num"]} باشد، {m["rest"]}. در غیر این صورت {m["c"]}" : null),
        On("^ {things} <under> {num} را {who} {ok} <do> و برای? مبالغ/مبلغ_های/موارد? بیشتر/بالاتر {who2} هم/نیز {rest$}", m => $"{m["who"]} تأیید می‌کند. اگر مبلغ حداقل {m["num"]} باشد {m["who2"]} هم تأیید می‌کند."),
        On("^ {things} <upto> {num} را {who} {ok} <do> و برای? مبالغ/مبلغ_های/موارد? بیشتر/بالاتر {who2} هم/نیز {rest$}", m => $"{m["who"]} تأیید می‌کند. اگر مبلغ بیشتر از {m["num"]} باشد {m["who2"]} هم تأیید می‌کند."),
        // «باید علاوه بر الف توسط ب هم تأیید شود»
        On("^ {things} {cond} باید? علاوه بر {who} توسط? {who2} هم/نیز? باید? {ok} <done>", m => (m.Approves("who") ? "" : $"{m["who"]} تأیید می‌کند. ") + $"{m["things"]} {m["cond"]} را {m["who2"]} هم تأیید می‌کند."),
        // «بالای ۵۰ میلیون تومان مدیر مالی هم باید تأیید کند»، «بیشتر از ۵ روز مدیر منابع انسانی هم …»: the only range said, of nothing by name
        On("^ برای? <over> {num} ،? {who} هم/نیز? باید? {rest$}", m => First(m, "num", "بیشتر از ")),
        On("^ برای? <over> {dur} ،? {who} هم/نیز? باید? {rest$}", m => First(m, "dur", "بیشتر از ")),
        On("^ برای? <under> {num} ،? {who} باید? {rest$}", m => First(m, "num", "کمتر از ")),
        On("^ برای? <under> {dur} ،? {who} باید? {rest$}", m => First(m, "dur", "کمتر از ")),
        On("^ برای? <upto> {num} ،? {who} باید? {rest$}", m => First(m, "num", "تا ")),
        On("و <over> {num} {who} هم/نیز باید? {rest$}", m => Lexicon.Finite.Contains(m.Before) || Lexicon.JoinedVerb(m.Before) ? First(m, "num", "بیشتر از ") is { } then ? ". " + then : null : null),
        On("و <over> {dur} {who} هم/نیز باید? {rest$}", m => Lexicon.Finite.Contains(m.Before) || Lexicon.JoinedVerb(m.Before) ? First(m, "dur", "بیشتر از ") is { } then ? ". " + then : null : null),
        On("، <over> {num} {who} هم/نیز باید? {rest$}", m => First(m, "num", "بیشتر از ")),
        On("، <over> {dur} {who} هم/نیز باید? {rest$}", m => First(m, "dur", "بیشتر از ")),
        // «اگر بیشتر از ۵ روز طول کشید به … ارجاع شود»: the deadline passed
        On("^ <if>? <over> {dur} طول_کشید/طول_بکشد/طول_بکشه/طول_کشیده_باشد/معطل_شد/معطل_ماند/معطل_بماند/معطل_شود/گذشت/بگذرد/بگذره ،? {rest$}", m => $"اگر تا {m["dur"]} انجام نشد، {m["rest"]}"),
        On("، <if>? <over> {dur} طول_کشید/طول_بکشد/طول_بکشه/طول_کشیده_باشد/معطل_شد/معطل_ماند/معطل_بماند/معطل_شود/گذشت/بگذرد/بگذره ،? {rest$}", m => $"اگر تا {m["dur"]} انجام نشد، {m["rest"]}"),
        // «برای کارکنان با سابقه کمتر از ۲ سال …»
        On("^ برای {things} با/دارای {x} کمتر/بیشتر/بیش از {num} {rest$}", m => $"اگر {m["x"]} {(m.Sentence("کمتر") ? "کمتر" : "بیشتر")} از {m["num"]} باشد {m["rest"]}"),

        // «… را کمیته به‌جای رئیس شعبه تأیید می‌کند و بقیه را رئیس شعبه»: the rest is his already
        On("^ {things} {cond} را {who} به_جای/بجای/جای {who2} {v} ،? و <rest> {more}? را? {who3} {v2}? $", m => m.SameWho("who2", "who3") && m.Approves("who2") ? $"{m["things"]} {m["cond"]} را {m["who"]} به‌جای {m["who2"]} {m["v"]}" : null),
        On("^ <if> {cond} مستقیم/مستقیما/یک_راست/یکراست/صاف می? رود/میرود/میره/برود/بره برای/به/سراغ {w} $", m => m.Words("cond").Count() <= 6 && m.Doer("w") is not null ? "" : null),
        On("،? <else> مستقیم/مستقیما/یک_راست/یکراست/صاف می? رود/برود/بره/میره/میرود/ارسال_شود/ارجاع_شود پیش/نزد/به/برای/سراغ {who} که/تا? {rest$}?", m => m.Has("rest") ? $". سپس {m["who"]} {m["rest"]}" : $". سپس به {m["who"]} ارجاع می‌شود"),

        // ------------------------------------------------------------- a kind of them: «خریدهای فوری»
        On("^ {things} مربوط_به? {opt} را {who} {mid}? ،? و <rest> {more}? را {who2} {v$}", m => m.Words("more").Count() > 3 ? null : $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]} {m["mid"]} {m["v"]}، در غیر این صورت {m["who2"]} {m["v"]}"),
        On("^ {things} مربوط_به? {opt} را {who} {v} ،? و <rest> {more}? را {who2} هم/نیز? $", m => m.Words("more").Count() > 3 || !m.Words("v").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)) ? null : $"اگر {m.Label("opt")} {m.Option("opt")} باشد {m["who"]} {m["v"]}، در غیر این صورت {m["who2"]} {m["v"]}"),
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
        On("^ <when> {who} {obj}? {ok} <did> {yes} و/ولی/اما/لیکن? <if> او/وی/ایشان/ان? رد/مخالفت <did> {no$}", Either),
        On("^ <when> {who} {obj}? {ok} <did> {yes} و/ولی/اما/لیکن? <if> او/وی/ایشان/ان? {ok2}? <didnt> {no$}", Either),
        On("^ <when> {who} {obj}? {ok} <did> {yes} و/ولی/اما/لیکن? در_صورت رد/مخالفت/عدم_تایید/عدم_موافقت {no$}", Either),
        On("^ <when> {who} {obj}? {ok} <did> {yes$} . و/ولی/اما/لیکن? <if> او/وی/ایشان/ان? رد/مخالفت <did> {no$}", Either),
        On("^ <when> {who} {obj}? {ok} <did> {yes$} . و/ولی/اما/لیکن? <if> او/وی/ایشان/ان? {ok2}? <didnt> {no$}", Either),
        On("^ <when> {who} {obj}? {ok} <did> {yes$} . و/ولی/اما/لیکن? در_صورت رد/مخالفت/عدم_تایید/عدم_موافقت {no$}", Either),
        On("^ <when> {who} {obj}? {ok} <did> {yes$} . <else> {no$}", Either),
        On("^ <when> {who} {obj}? {ok} <did> {yes} ،? و/ولی/اما? <else> {no$}", Either),
        On("^ <when> {who} {ok} <did> که {fact} ، {rest$}", m => m.Approves("who") || m.Words("fact").Count() > 10 ? null : $"{m["who"]} تأیید می‌کند. در صورت تأیید {m["rest"]}"),
        On("^ <when> {who} {obj}? {ok} <did> {rest$}", m => !Given(m) || m.Word("rest") == "که" || Refuses(m.Words("rest")) ? null : $"{m["who"]} {m["obj"]} تأیید می‌کند. {m["rest"]}"),
        On("^ تا وقتی_که/وقتی/زمانی_که/زمانی/هنگامی_که? {who} {obj}? {ok} <didnt> {rest$}", Until),
        On("^ <if> {x} <is> و {who} هم/نیز? {ok} <did> {rest$}", m => m.Approves("who") ? $"اگر {m["x"]} باشد، {m["rest"]}" : null),
        On("^ {who} می? تواند/میتواند/تونه/میتونه {x}? تایید رد یا {back$}", m => m.Holds("back", "برگرداند", "بازگرداند", "برگردونه", "برگردانند", "گرداند") ? $"{m["who"]} {m["x"]} تأیید می‌کند. در صورت رد برای اصلاح به متقاضی برمی‌گردد." : null),
        On("^ {who} {x}? تصمیم نهایی/اخر را? می? گیرد/بگیرد/میگیرد/گیرند/میگیرند/بگیرند/میگیره/گیره $", m => m.Holds("x", "که", "یا") ? null : $"{m["who"]} تأیید می‌کند."),
        On("در صورت {ok} {a} و در صورت رد {b$}", Both),
        On("^ <if> {app} راضی/موافق <isnt> {rest$}", m => m.Holds("rest", "برگردد", "برمیگردد", "گردد", "برگرده", "برمیگرده") ? $"{m["app"]} تأیید می‌کند. اگر رد کرد {m["rest"]}" : null),
        On("^ <if> {cond} <is> درخواست/پرونده/تقاضا/وام/ان رد می_شود/میشود/شود/بشود/می_گردد/گردد و {rest$}", m => m.Holds("rest", "برمی", "برگردد", "برمیگردد", "بازگردد", "بازگردانده", "برگردانده", "عودت", "برگرده", "برمیگرده") ? $"اگر {m["cond"]} باشد {m["rest"]}" : null),
        On("درخواست/پرونده/تقاضا/وام/ان رد می_شود/میشود/می_گردد/میگردد/میشه", m => m.Sentence("اگر", "چنانچه", "صورت") && m.Before is not "اگر" && !m.Sentence("برمی", "برگردد", "برگردند", "برمیگردد", "بازگردد", "بازگردانده", "برگردانده", "برگشت", "عودت", "اصلاح", "برگرده", "برمیگرده") ? "پرونده بسته می‌شود" : null),
        // «در غیر این صورت درخواست با توضیح رد می‌شود»
        On("درخواست/پرونده/تقاضا/وام با {x} رد می_شود/میشود/می_گردد/میگردد/میشه", m => m.Words("x").Count() is 1 or 2 && m.Sentence("اگر", "چنانچه", "صورت", "وگرنه") && !m.GoesBack ? "پرونده بسته می‌شود" : null),
        // «اگر در لیست سیاه بود افتتاح حساب رد می‌شود»: whatever was asked for
        On("^ <if> {c} <is> ،? {x} رد می_شود/میشود/می_گردد/میگردد/میشه/شود/بشود {y$}?", m => m.Words("x").Count() is >= 1 and <= 4 && m.Words("c").Count() <= 8 && m.Named("x") is null && !m.Holds("x", "به", "را", "از", "که", "با", "برای", "در", "و", "اگر", "باید") && !m.Sentence("برمی", "برگردد", "برمیگردد", "بازگردد", "بازگردانده", "برگردانده", "عودت", "اصلاح", "برگرده", "برمیگرده") ? $"اگر {m["c"]} باشد، پرونده بسته می‌شود{More(m, "y")}" : null),
        On("رد می_شود/میشود/می_گردد/میگردد/میشه/خواهد_شد", m => m.Sentence("اگر", "چنانچه", "اگه") && m.Before is "بود" or "باشد" or "باشه" or "نبود" or "نباشد" or "داشت" or "نداشت" or "نباشه" ? "پرونده بسته می‌شود" : null),
        On("غیرقابل/غیر_قابل قبول/پذیرش <is>", _ => "رد شد"),
        On("همان_جا/همانجا رد می_شود/میشود/شود/بشود/میشه/بشه", _ => "پرونده بسته می‌شود"),
        // «اگر … درخواست رد و دلیل به مشتری پیامک می‌شود»: refused, whatever else is done then
        On("پرونده/درخواست/تقاضا/وام/ان خودکار/به_طور_خودکار/بلافاصله/همان_جا/همانجا? رد/ابطال/باطل/منتفی و {rest$}", m => m.Sentence("اگر", "چنانچه", "صورت", "وگرنه") && m.Before is not "اگر" && m.Sentence("شود", "میشود", "گردد", "میگردد", "بشود", "میشه", "بشه")
            && !m.Sentence("برمی", "برگردد", "برگردند", "برمیگردد", "بازگردد", "بازگردانده", "برگردانده", "برگشت", "عودت", "اصلاح", "برگرده", "برمیگرده") ? $"پرونده بسته می‌شود و {m["rest"]}" : null),
        On("پرونده/درخواست/تقاضا/کار/فرایند همان_جا/همانجا/در_همان_جا? بسته/مختومه/متوقف/لغو و {rest$}", m => m.Sentence("شود", "میشود", "گردد", "بشود") ? $"پرونده بسته می‌شود و {m["rest"]}" : null),
        On("در_صورت {x}", m => m.InParentheses("x") && m.Word("x") is "نیاز" or "وجود" or "لزوم" or "تمایل" or "امکان" or "داشتن" ? "اختیاری" : null),
        On("موقع/هنگام/زمان/وقت رد", _ => "در صورت رد"),
        On("^ مخالفت/رد/رد_کردن/نه_گفتن {who} هم/نیز? نباید/نمی? جلوی/جلو کار/پرونده/درخواست/ان را? می? بگیرد/بگیره/گیرد/نمیگیرد/نمیگیره {y$}?", m => (m.Approves("who") ? "" : $"{m["who"]} تأیید می‌کند. ") + $"اگر {m["who"]} رد کرد، کار ادامه پیدا می‌کند{More(m, "y")}."),

        // ------------------------------------------------------------- who does what
        // «هر کی خواست از خونه کار کنه، تاریخ شروع و … رو بنویسه»
        On("هر_کی/هرکی/هر_کس/هرکس/هر_کسی/هرکسی که? خواست/بخواد/بخواهد/می_خواهد/میخواد/می_خواد {x} ، {rest$}", m => m.Words("rest").Any(w => Lexicon.Enter.Contains(w) || w is "بنویسه" or "بنویسد" or "مینویسه" or "نویسد" or "بنویسند" or "بفرستد" or "بفرسته") && !m.Words("x").Any(w => w is "را" or "باید") ? $"متقاضی {m["rest"]}" : null),
        On("^ {app}? {who}? {obj}? {w} و {who2} {rest$}", Shared),
        // «کارشناس اصالت نامه را کنترل و شعبه نگهدارنده را مشخص می‌کند»: the unit is what is chosen; the first work gets its verb
        .. from unit in new[] { "شعبه", "واحد", "اداره", "بخش" }
           select On("{w} و " + unit + " {x} را/رو {rest$}", m => m.Before is "را" or "رو" && m.Words("x").ToList() is [var which] && Lexicon.WhichUnit.Contains(which) && m.Word("rest") is "انتخاب" or "مشخص" or "تعیین" or "معین" or "معلوم" or "وارد" or "ثبت" or "معرفی" && m.Words("rest").Count() <= 4 && Light(m["rest"]) is { } verb ? $"{m["w"]} {verb} و {unit} {m["x"]} را {m["rest"]}" : null),
        // «درخواست را ابتدا صندوق رفاه بررسی می‌کند»
        On("^ {obj} را/رو ابتدا/اول/نخست ،? {rest$}", m => m.Words("obj").Count() <= 6 && !m.Holds("obj", "که", "اگر", "تا", "ابتدا", "اول") && !m.Holds("rest", "را", "رو", "بعد", "سپس") && !m.Words("obj").Any(w => Lexicon.Finite.Contains(w)) && m.Word("rest") is not ("وقت" or "صبح" or "ماه" or "هفته" or "سال" or "به" or "از") ? $"ابتدا {m["obj"]} را {m["rest"]}" : null),
        // «درخواست را اداره اعتبارات بررسی و معاون اعتباری تأیید می‌کند»: what it is done to said first
        On("^ {obj} را/رو {who} {w} و {who2} {rest$}", m => m.Words("obj").Count() <= 6 && !m.Holds("obj", "که", "اگر", "تا", "به", "برای") && Light(m["rest"]) is { } verb && Joined(m) ? $"{m["who"]} {m["obj"]} را {m["w"]} {verb}. {m["who2"]} {m["rest"]}" : null),
        // «اگر مبلغ بالای ۵۰ میلیون باشد، اداره اعتبارات بررسی و معاون اعتباری تأیید می‌کند»، «در غیر این صورت …»: both under it
        .. from under in new[] { "باشد", "باشه", "بود", "نباشد", "نبود", "شد", "نشد", "شود", "نشود", "کرد", "نکرد", "داشت", "نداشت", "داشته_باشد", "نداشته_باشد", "بیشتر_باشد", "صورت" }
           select On(under + " ،? {who} {w} و {who2} {rest$}", m => m.Sentence("اگر", "اگه", "چنانچه", "صورتی", "صورت") && Light(m["rest"]) is { } verb && Joined(m) ? $"{under.Replace('_', ' ')}، {m["who"]} {m["w"]} {verb} و {m["who2"]} {m["rest"]}" : null),
        On("^ {who} {obj}? {w} و به {who2} ارسال/ارجاع/تحویل/فرستاده/منتقل {v$}", m => m.Holds("obj", "و", "که") && m.Words("obj").Count() > 8 ? null : $"{m["who"]} {m["obj"]} {m["w"]} می‌کند." + (m.Acts("who2") || m.Words("who2").ToList() is ["شعبه" or "واحد" or "بخش" or "اداره" or "دفتر" or "باجه" or "محل"] ? "" : $" سپس به {m["who2"]} ارجاع می‌شود.")),
        On("^ <if> {cond} <is> {obj}? به {who} ارسال/ارجاع/فرستاده/داده/سپرده/واگذار <done> . {who2} {rest$}", m => m.SameWho("who", "who2") && !m.Holds("rest", "مهلت", "فرصت", "وقت") ? $"اگر {m["cond"]} باشد {m["who2"]} {m["rest"]}" : null),
        On("^ {w} {o}? توسط/با/بر_عهده/به_عهده {who} و {w2} {o2}? توسط/با/بر_عهده/به_عهده {who2} {end$}", m => m.Words("o").Count() > 4 || m.Words("o2").Count() > 4 || !(m.Holds("end", "است", "باشد", "انجام", "صورت", "بود")) ? null : $"{m["who"]} {Object(m["o"])} {m["w"]} می‌کند. {m["who2"]} {Object(m["o2"])} {m["w2"]} می‌کند."),
        On("^ مسوول/متولی {w} {obj}? {who} <is> $", m => m.Words("obj").Count() > 4 ? null : $"{m["who"]} {Object(m["obj"])} {m["w"]} می‌کند."),
        On("، {list} که {who} پر/تکمیل/وارد/ثبت <do> $", m => m["list"].Contains('،') && !m.Words("list").Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || w is "را" or "که") && m.Named("list") is null ? $". {m["who"]} {m["list"]} را ثبت می‌کند" : null),
        On("ثبت/تکمیل/پر/وارد/تنظیم و ارسال/ارایه/ثبت <do>", m => m.First ? "ثبت می‌کند" : null),
        On("^ نظر {who} هم/نیز? لازم/ضروری/الزامی/نیاز/مورد_نیاز <is>", m => m.Acts("who") ? null : $"{m["who"]} نظر خود را ثبت می‌کند."),
        On("^ نظر {who} هم/نیز? را? گرفته/اخذ/پرسیده/دریافت <done>", m => m.Acts("who") ? null : $"{m["who"]} نظر خود را ثبت می‌کند."),
        On("^ پس/بعد از {event} ، {rest$}", Events),
        On("{who} {who2}", Apposition),
        On("حداقل/دست_کم/لااقل? دو/سه/چهار/2/3/4 نفر از {who}", m => { if (!m.More) return null; m.Note($"شرح می‌گوید تأیید «{Bare(m.Whole.Replace(m["who"], "", StringComparison.Ordinal))} آن‌ها» کافی است؛ مرحله برای همهٔ نام‌برده‌ها گذاشته شد. برای این‌که رأی چند نفرشان کافی باشد، در طراح فرایند یک مرحله با «رأی‌گیری» برای آن‌ها بگذارید."); return m["who"]; }),
        On("دو/سه/چهار/2/3/4 نفر از اعضای/اعضا? {who}", m => { if (m.More) return null; m.Note($"شرح می‌گوید «{m.Whole}»؛ مرحله به «{m["who"]}» سپرده شد. برای این‌که چند نفر رأی بدهند، در طراح فرایند «رأی‌گیری» آن مرحله را تنظیم کنید."); return m["who"]; }),
        On("^ اطلاعات/فیلدهای/فیلد_های/موارد/مشخصات لازم/مورد_نیاز/درخواست/فرم/ضروری? {x}? عبارتند_از/عبارت_است_از/عبارتست_از/عبارت_اند_از/عبارتند_از {list$}", m => $"فرم درخواست شامل {m["list"]} است."),
        On("^ {obj} را بعدا/سپس/نهایتا/بعد {who} {rest$}", m => m.Words("obj").Count() > 6 ? null : $"سپس {m["who"]} {m["obj"]} را {m["rest"]}"),
        On("^ در_نهایت/نهایتا/در_انتها/در_پایان/در_اخر {obj} را {who} {rest$}", m => m.Words("obj").Count() > 6 || m.Named("obj") is not null ? null : $"در پایان {m["who"]} {m["obj"]} را {m["rest"]}"),
        On("^ {x}? به {who} داده/فرستاده/ارسال/ارجاع/سپرده/واگذار/تحویل <done> و/تا/که او/وی/ایشان/انها/ان_ها/انان {rest$}", Sent),
        // «فرم دوم، «مشخصات قرارداد»، مال کارشناس حقوقی است و شماره قرارداد، تاریخ شروع و فایل قرارداد دارد»
        On("^ فرم {x} مال/برای/با/به_عهده/بر_عهده {who} <is> و? {list} <has>", m => (m["list"].Contains('،') || m.Words("list").Contains("و")) && !m.Words("list").Any(w => Lexicon.Finite.Contains(w) || Lexicon.Continuous.Contains(w) || w is "وقت" or "مهلت" or "فرصت") ? $"فرم {m["x"]} را {m["who"]} پر می‌کند: {m["list"]}" : null),
        On("^ {app} {x}? فرم/فرمی را? پر/تکمیل <do> که شامل {list} <is> $", m => $"{m["app"]} درخواست را با {m["list"]} ثبت می‌کند."),
        On("^ {app} با وارد_کردن/درج/نوشتن/ذکر/ثبت {list} ، {obj} ثبت/ارسال/تکمیل/پر <do>", m => m.Word("obj") is "درخواست" or "تقاضا" or "فرم" ? $"{m["app"]} {m["obj"].Replace(" را", "", StringComparison.Ordinal)} را با {m["list"]} ثبت می‌کند" : null),
        On("^ <if> {who} نبود/نباشد/نباشه/حضور_نداشت/غایب_بود/مرخصی_بود/در_مرخصی_بود {who2} {ok} <do>", Substitute),
        On("^ در نبود/غیاب/نبودن/عدم_حضور {who} {who2} {ok} <do>", Substitute),

        // ------------------------------------------------------------- how long
        On("^ {who} و {who2} هر? کدام/یک/هرکدام/هریک? {dur} برای {w} وقت/فرصت/مهلت/زمان <has>", m => m.Does("who", "w") ? null : $"{m["who"]} ظرف {m["dur"]} {m["w"]} می‌کند. {m["who2"]} ظرف {m["dur"]} {m["w"]} می‌کند."),
        // «مدیر مستقیم او یک روز وقت دارد تأیید کند»
        On("{who} تا/حداکثر/فقط/نهایتا? {dur} وقت/فرصت/مهلت/زمان <has> که/تا? {rest$}", m => m.Word("rest") is "و" or "ولی" or "اما" or "اگر" || m.After("rest") || m.Words("rest").Any(Lexicon.Continuous.Contains) && m.Named("rest") is not null && !m.Words("rest").Any(w => Lexicon.Approve.Contains(w) || Lexicon.Work.Contains(w) || Lexicon.Enter.Contains(w) || Lexicon.Review.Contains(w) || Lexicon.Decide.Contains(w)) && !ToDo(m.Words("rest")) || !m.Words("rest").Any(w => Lexicon.Finite.Contains(w)) ? null : $"{m["who"]} ظرف {m["dur"]} {m["rest"]}"),
        On("^ {who} {dur} برای {w} وقت/فرصت/مهلت/زمان <has>", m => m.Does("who", "w") ? $"{m["who"]} {m["dur"]} وقت دارد" : $"{m["who"]} ظرف {m["dur"]} {m["w"]} می‌کند."),
        // «تأیید رئیس شعبه حداکثر ظرف ۲ روز و پرداخت حداکثر ظرف ۴۸ ساعت انجام شود»: of the steps said before
        On("^ {w} {who}? حداکثر/نهایتا? ظرف/طی/تا {dur} و {w2} {who2}? حداکثر/نهایتا? ظرف/طی/تا {dur2} {v$}", m => m.Holds("v", "شود", "بشود", "گیرد", "بگیرد", "پذیرد", "باشد", "شوند") && m.Words("v").Count() <= 4 && Whose(m, "w", "who") is { } a && Whose(m, "w2", "who2") is { } b ? $"{a} {m["dur"]} وقت دارد. {b} {m["dur2"]} وقت دارد." : null),
        On("^ {w} {who}? حداکثر/نهایتا? ظرف/طی/تا {dur} {v$}", m => m.Holds("v", "شود", "بشود", "گیرد", "بگیرد", "پذیرد", "باشد") && m.Words("v").Count() <= 4 && Whose(m, "w", "who") is { } a ? $"{a} {m["dur"]} وقت دارد" : null),
        // («مهلت تأیید …» of several approvals is read by itself)
        On("^ مهلت {w} {dur} <is>", m => !Lexicon.Approve.Contains(m.Word("w")) && m.Doer("w") is { } who ? $"{who} {m["dur"]} وقت دارد" : null),
        // «این کار نباید بیشتر از یک روز طول بکشد وگرنه به مدیر فناوری اطلاعات اطلاع بده»: the deadline of what was just said, and what comes past it
        On("^ این/ان کار/مرحله/اقدام/بررسی/قسمت/مورد? {x}? نباید {y}? <over> {dur} {z}? ،? و? <else> {to$}", m => m.Words("x").Count() <= 4 && m.Words("z").Count() <= 4 && PastDue(m) is { } then ? $"این کار نباید بیشتر از {m["dur"]} طول بکشد. اگر تا {m["dur"]} انجام نشد {then}" : null),
        On("^ این/ان کار/مرحله/اقدام/بررسی/قسمت/مورد? {x}? باید {y}? ظرف/طی/حداکثر_تا/حداکثر/تا/در {dur} {z}? ،? و? <else> {to$}", m => m.Words("x").Count() <= 4 && m.Words("z").Count() <= 4 && PastDue(m) is { } then ? $"این کار باید ظرف {m["dur"]} انجام شود. اگر تا {m["dur"]} انجام نشد {then}" : null),
        On("^ {who} باید? ظرف/طی/حداکثر_تا/حداکثر/تا {dur} {x} ،? و? <else> {to$}", m => m.Words("x").ToList() is { Count: >= 2 } x && (Lexicon.Finite.Contains(x[^1]) || Lexicon.JoinedVerb(x[^1])) && PastDue(m) is { } then ? $"{m["who"]} ظرف {m["dur"]} {m["x"]}. اگر تا {m["dur"]} انجام نشد {then}" : null),
        // «اگر تا دو روز انجام نشد کار به مدیر فناوری اطلاعات می‌رود»
        On("^ <if> تا/ظرف/طی {dur} {x}? انجام/تایید/پاسخ/اقدام/جواب {y}? نشد/نکرد/نداد/نشود/نکند/ندهد/نشده_بود ،? {to$}", m => m.Words("x").Count() <= 3 && m.Words("y").Count() <= 2 && m.Word("to") is "کار" or "پرونده" or "درخواست" or "موضوع" && PastDue(m) is { } then ? $"اگر تا {m["dur"]} انجام نشد {then}" : null),
        On("^ {who} ظرف/طی/حداکثر_تا/حداکثر {dur} {x}? {w} <do> <else> {to$}", m => m.Holds("to", "اطلاع", "خبر", "یاداوری", "ارجاع", "هشدار") ? $"{m["who"]} ظرف {m["dur"]} {m["x"]} {m["w"]} می‌کند. اگر مهلت گذشت {m["to"]}" : null),
        On("^ <if> {who} ظرف/طی/تا {dur} {x}? {w} <didnt> {who2} {x2}? {w2} <do>", m => (m.Does("who", "w") ? $"{m["who"]} {m["dur"]} وقت دارد. " : $"{m["who"]} ظرف {m["dur"]} {m["x"]} {m["w"]} می‌کند. ") + $"اگر مهلت گذشت به {m["who2"]} ارجاع می‌شود."),
        On("^ هیچ مرحله/مرحله_ای/مرحله_ی/کاری/گامی/گام {x}? نباید <over> {dur} {rest$}", m => $"هر مرحله حداکثر {m["dur"]} مهلت دارد."),
        On("^ هیچ مرحله/مرحله_ای/مرحله_ی/کاری/گامی/گام {x}? نباید بیشتر از {dur} {rest$}", m => $"هر مرحله حداکثر {m["dur"]} مهلت دارد."),
        // «مدیر مستقیم نباید بیشتر از یک روز معطل کند»: what they do is said elsewhere
        On("^ {who} نباید {x}? بیشتر از {dur} {y$}", m => m.Words("x").Count() <= 4 && m.Acts("who") ? $"{m["who"]} {m["dur"]} وقت دارد" : null),
        On("^ نهایتا/حداکثر/در_نهایت تا {dur} {who} {rest$}", m => $"{m["who"]} ظرف {m["dur"]} {m["rest"]}"),
        On("^ <if> کل/تمام/همه کار/فرایند/پرونده/روال/مراحل {x}? <over> {dur} {y} به {who} {rest$}", m => { m.Note($"پرونده {m["dur"]} مهلت دارد؛ خبر دادن به «{m["who"]}» در پایان مهلت کل پرونده را در تنظیمات فرایند تعیین کنید."); return $"مهلت کل پرونده {m["dur"]} است."; }),
        On("حداکثر/نهایتا? تا پایان/اخر همان/همین روز", _ => "ظرف یک روز"),
        On("حداکثر/نهایتا? تا فردا", _ => "ظرف یک روز"),
        On("<if> {who} دیر کرد/کردند/کند/کنند/بکند/کنه", m => $"اگر مهلت {m["who"]} گذشت"),
        On("<if> دیر شد/کرد/کردند/شود/کند/بکند/بشود/بشه", _ => "اگر مهلت گذشت"),
        On("^ {x} باید حداقل/حداکثر/دست_کم {dur} قبل/پیش/بعد/پس از {y$}", m => m.Named("x") is not null || !m.Words("y").Any(w => w is "تاریخ" or "شروع" or "روز" or "زمان" or "سررسید") ? null : Rule(m)),

        // ------------------------------------------------------------- the order
        On("^ {dur} که گذشت/بگذرد/بگذره/گذشته ،? {rest$}", m => m.Word("rest") is "و" or "ولی" ? null : $"{m["dur"]} بعد {m["rest"]}"),
        // («قبلاً رئیس شعبه … تأیید می‌کرد»: how it used to be)
        On("^ قبلش/پیشش/قبلا/قبل_ان باید? {who} باید? {rest$}", m => Lexicon.UsedTo.Contains(m.Words("rest").Last()) ? null : $"قبل از آن {m["who"]} {Done(m["rest"])}"),
        // «مدیر مالی پول را پرداخت می‌کند، البته بعد از اینکه کارپردازان کالا را تحویل گرفتند»: work said only there
        On("^ {a} ،? البته/ولی/اما? بعد_از_این_که/بعد_از_اینکه/بعد_از_ان_که/بعد_از_انکه/پس_از_این_که/پس_از_اینکه/پس_از_ان_که/پس_از_انکه/وقتی/وقتی_که/زمانی_که {who} {rest$}", m => m.Acts("who") || m.First || m.Named("a") is null || Present(m["rest"]) is not { } now || !m.Words("a").Any(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)) ? null : $"{m["who"]} {now}. سپس {Bare(m["a"])}"),
        On("^ در این/همین بین/میان/فاصله/حین {who} هم/نیز? {rest$}", m => $"قبل از آن {m["who"]} {m["rest"]}"),
        On("^ {a$} . <at> با ان/این/ان_کار/این_کار {b$}", m => $"{Bare(m["a"])} و هم‌زمان {m["b"]}"),
        // «مسئول تدارکات کالا را می‌خرد. هم‌زمان کارشناس حقوقی قرارداد را تنظیم می‌کند»
        On("^ {a$} . <at> ،? {who} {b$}", m => m.First || m.Word("b") is "و" or "یا" || m.After("b") || m.Holds("a", "اگر", "چنانچه", "وگرنه", "همزمان", "زمان") || m.Holds("b", "زمان", "همزمان") || m.Named("a") is not { } one || m.Named("b") is not null || !m.Acts(one, inside: true) || m.Words("b").Last() is var end && !(Lexicon.Finite.Contains(end) || Lexicon.JoinedVerb(end)) ? null : $"{Bare(m["a"])} و هم‌زمان {m["who"]} {m["b"]}"),
        On("^ {a$} . <at> با {w} {who} ،? {b$}", m => m.Holds("a", m.Word("w")) ? $"{Bare(m["a"])} و هم‌زمان {m["b"]}" : null),
        On("^ {obj} توسط {who} {w} و به {who2} {rest$}", m => m.Words("obj").Count() > 5 ? null : $"{m["obj"]} توسط {m["who"]} {m["w"]} می‌شود و به {m["who2"]} {m["rest"]}"),
        On("^ {obj} توسط {who} {w} و به {app} {rest$}", m => m.Words("obj").Count() > 5 ? null : $"{m["obj"]} توسط {m["who"]} {m["w"]} می‌شود و به {m["app"]} {m["rest"]}"),
        On("^ لازم/نیازی/نیاز/ضروری نیست که? {who} {x}? <under> {num} را? {v} ،? ولی/اما/لیکن/و بالاتر/بیشتر از? ان/این? را? {rest$}", m => m.Words("v").Count() > 3 ? null : $"اگر مبلغ بیشتر از {m["num"]} باشد {m["who"]} {m["rest"]}"),
        On("^ لازم/نیازی/نیاز/ضروری نیست که? {who} {rest$}", m => m.Acts("who") || m.Holds("rest", "ولی", "اما", "مگر", "فقط", "لیکن", "بلکه", "تنها", "اگر") || m.Words("rest").Any(w => char.IsDigit(w[0]) || w is "میلیون" or "میلیارد" or "هزار") || m.Words("rest").Count(w => Lexicon.Finite.Contains(w) || Lexicon.JoinedVerb(w)) > 1 ? null : ""),
        On("^ نیازی/نیاز به {ok} {who} نیست/نداریم $", m => m.Acts("who") ? null : ""),

        // ------------------------------------------------------------- notices
        On("پیامک/ایمیل/خبر/پیام/اطلاع/زنگ {v} بیاید/بیاد/بیایند/بیان {x$}?", m => m.Words("v").ToList() is { Count: <= 2 } v && v[^1] is "بزنید" or "بزن" or "بدهید" or "بده" or "بزنند" or "بزنیم" or "زنیم" or "دهیم" or "بدهیم" or "شود" or "بشه" or "بفرستید" or "زده" or "داده" ? $"{m.Whole[..m.Whole.IndexOf(m["v"], StringComparison.Ordinal)]}{m["v"]} که {(m.Sentence("بیایند", "بیان") ? "بیایند" : "بیاید")} {m["x"]}".Trim() : null),
        On("^ {app} {x}? پیامک/ایمیل/پیام/اعلان می? گیرد/میگیرد/دریافت_می_کند/دریافت_میکند/گیره/میگیره {w1} و {w2$}", m => m.Holds("w1", "بعد", "پس", "قبل", "پیش", "هنگام") && m.Holds("w2", "بعد", "پس", "قبل", "پیش", "هنگام") ? $"{m["w1"]} به {m["app"]} {m.Channel} زده می‌شود. {m["w2"]} به {m["app"]} {m.Channel} زده می‌شود." : null),
        // «کارمند هم ایمیل بگیرد»: it is sent to them
        On("^ {app} هم/نیز? یک/یه? پیامک/ایمیل/پیام/اعلان می? گیرد/میگیرد/بگیرد/بگیرند/گیره/میگیره/بگیره/دریافت_کند/دریافت_می_کند/دریافت_میکند/دریافت_کنه $", m => $"به {m["app"]} {m.Channel} ارسال می‌شود"),
        On("^ {who} هم/نیز? یک/یه? پیامک/ایمیل/پیام/اعلان می? گیرد/میگیرد/بگیرد/بگیرند/گیره/میگیره/بگیره/دریافت_کند/دریافت_می_کند/دریافت_میکند/دریافت_کنه $", m => $"به {m["who"]} {m.Channel} ارسال می‌شود"),
        On("{x} با/از_طریق پیامک و ایمیل {rest$}", m => $"{m["x"]} با پیامک {m["rest"]}. {m["x"]} با ایمیل {m["rest"]}"),
        On("{x} با/از_طریق ایمیل و پیامک {rest$}", m => $"{m["x"]} با ایمیل {m["rest"]}. {m["x"]} با پیامک {m["rest"]}"),
        .. Whens(),
        .. Typed(),
        .. Openings(),
        .. Everyday(),
    ];

    // ================================================================== the ways of a later instruction

    private static readonly Way[] LaterWays =
    [
        .. Amounts,
        // «کدگذاری هم کار مسئول تدارکات نیست، کارشناس فناوری اطلاعات انجامش می‌دهد و باید ظرف دو روز کاری تمام شود»
        On("{who} انجامش/انجام می? دهد/میدهد/بدهد/ده/میده/بده و باید? ظرف/تا/حداکثر/طی? {dur} تمام/انجام/اماده شود/بشود/بشه/شه/باشد/شده_باشد $", m => $"{m["who"]} انجامش می‌دهد. مهلت {m["who"]} {m["dur"]} باشد"),
        On("موقع/هنگام/زمان/وقت رد", _ => "در صورت رد"),
        On("<if> {who} دیر کرد/کردند/کند/کنند/بکند/کنه", m => $"اگر مهلت {m["who"]} گذشت"),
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
        On("که/تا {x} بداند/بدانند/بدونه/بدونن/بفهمد/بفهمند/بفهمه {y$}?", m => m.Sentence("پیامک", "ایمیل", "خبر", "اطلاع", "پیام", "یاداوری") || m.Words("x").Count() > 4 ? null : More(m, "y")),
        // «شماره حساب را نمی‌خواهد بپرسید»، «شماره داخلی به درد نمی‌خورد»
        On("^ {l} را/هم? نمی_خواهد/نمیخواهد/نمی_خواد/نمیخواد/لازم_نیست/نیازی_نیست بپرسید/بپرسیم/بپرسند/بپرسن/بگیرید/بگیریم/بگیرند/بنویسند/وارد_کنند/وارد_کنید {x$}?", m => m.Named("l") is null && m.Words("l").Count() <= 6 ? $"فیلد {m["l"]} را حذف کنید{More(m, "x")}" : null),
        On("^ {l} به درد {x}? نمی_خورد/نمیخورد/نمی_خوره/نمیخوره ،? {rest$}?", m => m.Named("l") is null && m.Words("l").Count() <= 6 ? $"فیلد {m["l"]} را حذف کنید. {m["rest"]}".Trim() : null),
        On("^ {l} هم/نیز/را? <if> خالی/پر_نشده/نوشته_نشده/ننوشته ماند/بماند/بمونه/موند/مونده/بود/باشد/باشه/بگذارند/گذاشتند اشکالی/ایرادی/مشکلی/عیبی/اشکال/مانعی ندارد/نداره/نیست {x$}?", m => m.Words("l").Count() <= 6 ? $"{m["l"]} اختیاری باشد{More(m, "x")}" : null),
        // «موضوع بازدید را خودشان ننویسند، از بین … یکی را انتخاب کنند»
        On("^ {l} را خودشان/خودش/خود_شان/با_دست/آزاد? ننویسند/ننویسد/ننویسه/ننویسن/وارد_نکنند/وارد_نکند ،? {rest$}", m => m.Holds("rest", "انتخاب") && m.Words("l").Count() <= 6 ? $"{m["l"]} را تایپ نکنند، {m["rest"]}" : null),
        On("^ {l} را از? روی/توی/داخل/در? فهرست/لیست/منو/کشو انتخاب کنند/کند/کنن/کنه/بکنند/شود/بشود {list$}", m => m.Named("l") is null && m.Words("l").Count() <= 6 && m["list"].IndexOfAny(['،', ',', '/']) > 0 ? $"گزینه‌های {m["l"]}: {m["list"].TrimStart(':', ' ', '(').TrimEnd(')', '.', ' ')}" : null),
        // «آن‌هایی که شنا را می‌زنند چون خطرش بیشتر است، …»: under that choice
        On("^ ان_هایی/انهایی/ان_ها/کسانی/افرادی/همکارانی/اون_هایی/اونایی/ان_کسانی که {opt} را? می? زنند/زنن/میزنند/میزنن/بزنند/انتخاب_می_کنند/انتخاب_میکنند/انتخاب_کنند/انتخاب_کرده_اند/انتخاب_کردند/خواستند/می_خواهند/میخواهند {why}? ، {rest$}", m => !m.Has("why") || m.Word("why") is "چون" or "زیرا" ? $"اگر {m.Label("opt")} {m.Option("opt")} باشد، {m["rest"]}" : null),
        On("^ مخالفت/رد/رد_کردن/نه_گفتن {who} هم/نیز? نباید/نمی? جلوی/جلو کار/پرونده/درخواست/ان را? می? بگیرد/بگیره/گیرد/نمیگیرد {y$}?", m => $"اگر {m["who"]} رد کرد، کار ادامه پیدا می‌کند{More(m, "y")}."),
        On("^ <if> {cond} پرونده/درخواست/کار/تقاضا/فرایند بسته/تمام/مختومه/رد/متوقف نشود/نشه ،? {rest$}", m => m.Holds("cond", "رد", "نکرد", "نکند", "نداد", "نپذیرفت", "مخالفت", "نشد") ? $"اگر {m["cond"]} {m["rest"]}" : null),
        // «هر کدام از این دو نفر که قرارداد را رد کرد، برگردد پیش کارشناس حقوقی»
        On("^ هر_کدام/هرکدام/هر_یک/هریک/هر_کدوم/هرکدوم از? این/ان/اون? دو/سه? نفر/تایید/تا/مرحله? که {x}? رد/مخالفت <did> ،? {rest$}", m => m.Words("x").Count() <= 4 ? $"اگر یکی از این دو نفر رد کرد، {m["rest"]}" : null),
        // «این که گفتم با رد شدن تمام شود را پس می‌گیرم؛ برگردد به خود رئیس شعبه»
        On("^ این_که/اینکه/ان_که گفتم/گفته_بودم/نوشتم {x} را? پس می_گیرم/میگیرم/می_گیریم . {rest$}", m => m.Holds("x", "رد", "مخالفت") ? $"در صورت رد {m["rest"]}" : null),
        // «خوب شده، فقط چند تا اصلاح: …»
        On("^ {x}? ،? فقط/ولی/اما? چند/یک/دو/سه تا/مورد/نکته? اصلاح/تغییر/نکته/ایراد/مورد دارد/داره/هست/لازم_است/کوچک? ، {rest$}", m => m.Words("x").Count() <= 4 && m.Named("x") is null && !m.Words("x").Any(w => Lexicon.Work.Contains(w)) ? m["rest"] : null),
        // «کسی که نوع همکاری‌اش تدریس است لازم نیست پیش کارشناس حقوقی برود»
        On("^ کسی/کسانی/هرکس/هر_کس/ان_هایی/انهایی/کارمندی/همکاری که {cond} <is> لازم/نیازی/نیاز نیست که? پیش/نزد/به/سراغ/برای? {who} برود/بروند/بره/برن/ارجاع_شود/فرستاده_شود/برسد {y$}?", m => m.Words("cond").Count() <= 7 ? $"کار {m["who"]} فقط وقتی لازم است که {Theirs(m["cond"])} نباشد{(m.Has("y") ? ". " + Patterns.Replace(m["y"], @"^\s*[،,؛]?\s*(?:و\s+)?", "") : "")}" : null),
        // «تأیید مدیر امور شعب فقط برای ساختمان‌هایی باشد که سال ساختشان قبل از ۱۳۷۰ است، بقیه مستقیم بروند برای نصب»
        On("^ {ok} {who} فقط/تنها برای/مال/مخصوص {x} باشد/باشه/است/لازم_است/لازم_باشد که {cond} <is> ،? و? <rest> {y$}", m => m.Words("x").Count() <= 4 && m.Words("cond").Count() <= 9 && !m.Words("y").Any(w => Lexicon.Approve.Contains(w)) ? $"{m["ok"]} {m["who"]} فقط وقتی لازم است که {Theirs(m["cond"])} باشد" : null),
        On("^ {ok} {who} فقط/تنها برای/مال/مخصوص {x} باشد/باشه/است/لازم_است/لازم_باشد که {cond} <is> $", m => m.Words("x").Count() <= 4 && m.Words("cond").Count() <= 9 ? $"{m["ok"]} {m["who"]} فقط وقتی لازم است که {Theirs(m["cond"])} باشد" : null),
        // «آخر کار به‌جای رئیس شعبه، مدیر امور شعب را خبر کنید»
        On("به_جای/بجای/جای {who} ،? {who2} را خبر/خبردار/باخبر/مطلع/در_جریان کنید/کن/کنیم/بکنید/بگذارید/بذارید", m => $"به {m["who"]} خبر ندهید. به {m["who2"]} خبر داده شود"),
        // «منظورم از محمدی، رضا محمدی اداره مالی بود، نه رئیس شعبه ونک»
        On("^ منظورم/منظور_من/منظور از? {a} ،? {x} بود/است/هست/بوده ،? نه? {y$}?", m => m.Words("a").Count() <= 3 && m.Words("x").Count() is >= 2 and <= 7 && OfOffice().Match(m["x"]) is { Success: true } said ? $"به‌جای آقای {Untitled().Replace(m["a"], "")}، آقای {said.Groups["n"].Value.Trim()}{(said.Groups["u"].Success ? " از " + said.Groups["u"].Value.Trim() : "")} این کار را انجام بدهد" : null),
        // «اسم «مصرف ماهانه برق» بشود «میانگین مصرف سالانه»»
        On("^ اسم/نام/عنوان {l} بشود/بشه/شود/باشد/باشه {l2} $", m => m.Named("l") is null && m.Named("l2") is null && m.Words("l").Count() <= 6 && m.Words("l2").Count() <= 6 ? $"اسم «{Unquoted(m["l"])}» را بگذار «{Unquoted(m["l2"])}»" : null),
        On("^ {l} هم/نیز? به دردمان/دردمون/دردم/دردشان/دردشون/کارمان/کارمون/کارم نمی_خورد/نمیخورد/نمی_خوره/نمیخوره/نمی_اید/نمیاد ،? {rest$}?", m => m.Named("l") is null && m.Words("l").Count() <= 6 ? $"فیلد {m["l"]} را حذف کنید." : null),
        // «ترتیب دو تأیید برعکس شود: اول مدیر منابع انسانی، بعد مدیر مالی»
        On("^ ترتیب/جای {x}? را? با_هم/باهم? برعکس/عوض/جابه_جا/جابجا کنید/کن/کنیم/کنین/بشود/شود/بشه/است/باشد ،? اول/ابتدا {who} ،? بعد/سپس/بعدش {who2} $", m => m.Approves("who") || m.Approves("who2") ? $"اول {m["who"]} تأیید کند، بعد {m["who2"]} تأیید کند" : null),
        // «جای این دو تا تأیید را با هم عوض کن، اول امور شعب ببیند بعد منابع انسانی»: by a part of their names
        On("^ ترتیب/جای {x}? را? با_هم/باهم? برعکس/عوض/جابه_جا/جابجا کنید/کن/کنیم/کنین/بشود/شود/بشه/است/باشد ،? اول/ابتدا {a} ببیند/ببینه/بیند/تایید_کند/تایید_کنه/باشد/باشه? ،? بعد/سپس/بعدش {b} ببیند/ببینه/تایید_کند/تایید_کنه/باشد/باشه? $", m => m.Approver("a") is { } a && m.Approver("b") is { } b && a != b ? $"اول {a} تأیید کند، بعد {b} تأیید کند" : null),
        // «اول مدیر مالی»: before whoever else approves
        On("^ اول/ابتدا {who} $", m => m.Approves("who") && m.Approver(null, but: "who") is { } other ? $"اول {m["who"]} تأیید کند، بعد {other} تأیید کند" : null),
        // «تأیید را از خانم رضایی بگیرید و بدهید به مدیر مستقیم»
        On("^ {ok} {x}? را از {who} بگیرید/بگیر/بگیرین و بدهید/بده/بدین/بسپارید/بسپار به {who2} $", m => $"به‌جای {m["who"]}، {m["who2"]} تأیید کند"),
        // «تأیید فقط با منابع انسانی نباشد؛ مدیر منابع انسانی و بعد از او مدیر مالی، هر دو تأیید کنند»
        On("^ {ok} فقط/تنها با/کار/وظیفه {x} نباشد/نباشه/نیست . {rest$}", m => m["rest"]),
        On("^ {who} و بعد/پس/سپس از? او/ان/وی/ایشان? {who2} ،? هر_دو/هردو/هم? {ok} کنند/بکنند/کنن/بکنن/کند $", m => m.Approves("who") && !m.Approves("who2") ? $"بعد از {m["who"]}، {m["who2"]} هم تأیید کند" : null),
        // «ترتیب آن دو تأیید را برعکس کنید؛ اول مدیر مالی، بعد مدیر منابع انسانی»
        On("^ ترتیب {x}? را? برعکس/عوض/جابه_جا/جابجا کنید/کن/کنیم/بشود/شود/است/باشد . اول/ابتدا {rest$}", m => $"اول {m["rest"]}"),
        On("^ اول/ابتدا {who} ،? بعد/سپس/بعدش {who2} $", m => m.Approves("who") || m.Approves("who2") ? $"اول {m["who"]} تأیید کند، بعد {m["who2"]} تأیید کند" : null),
        // «کار کارشناس حقوقی و مدیر مالی به هم ربطی ندارد؛ هم‌زمان انجام بدهند»
        On("^ کار/کارهای {who} و {who2} به هم/همدیگر/یکدیگر ربطی/ربط/کاری/ارتباطی ندارد/نداره/ندارند . هم_زمان/همزمان/با_هم/باهم انجام? بدهند/بدن/دهند/شوند/بشوند/شود/بشه/باشند/باشد/پیش_بروند/جلو_بروند/کنند", m => $"{m["who"]} و {m["who2"]} معطل هم نمانند"),
        On("^ کار/کارهای {who} و {who2} به هم/همدیگر/یکدیگر ربطی/ربط/کاری/ارتباطی ندارد/نداره/ندارند ،? هم_زمان/همزمان/با_هم/باهم انجام? بدهند/بدن/دهند/شوند/بشوند/شود/بشه/باشند/باشد/پیش_بروند/جلو_بروند/کنند", m => $"{m["who"]} و {m["who2"]} معطل هم نمانند"),
        // «خبر صدور هم به جای رئیس شعبه به خود او برسد»
        On("^ خبر/پیامک/ایمیل/پیام/اطلاع {x}? هم/را/نیز? به_جای/بجای/جای {who} به خود? {to} برسد/برود/بره/داده_شود/زده_شود/بدهید/بزنید/بفرستید $", m => m.Holds("to", "او", "وی", "ایشان", "همان", "کارمند", "متقاضی", "همکار", "مشتری", "درخواست") ? $"به {m["who"]} خبر ندهید. به متقاضی خبر داده شود" : $"به {m["who"]} خبر ندهید. به {m["to"]} خبر داده شود"),
        // «مدیر واحد یک روز کاری بیشتر وقت ندارد»
        On("^ {who} {dur} بیشتر وقت/فرصت/مهلت/زمان ندارد/نداره/ندارند/ندارن $", m => $"مهلت {m["who"]} {m["dur"]} باشد"),
        // «مدیر منابع انسانی این وسط چه‌کاره است؟»
        On("^ {who} این_وسط/وسط_کار/اینجا/این_جا/در_این_میان/اصلا? چه_کاره/چکاره/چیکاره/چه_کار/چیکار است/هست/ست/ه? {x$}?", m => $"مرحلهٔ {m["who"]} را حذف کن{More(m, "x")}."),
        On("^ {obj} را {who} {v} ،? {who2} را? درگیر/معطل/اذیت/گرفتار/مشغول نکنید/نکن/نکنیم/نکنین $", m => m.Words("obj").Count() <= 4 && m.Words("v").Count() <= 4 ? $"به‌جای {m["who2"]}، {m["who"]} {m["obj"]} را انجام بدهد" : null),
        // «تدارکات و فناوری اطلاعات لازم نیست منتظر هم بمانند»
        On("^ {a} و {b} لازم_نیست/نیازی_نیست/نباید/نمی_خواهد? منتظر/معطل هم/همدیگر/یکدیگر/همدیگه بمانند/بمونن/باشند/باشن/شوند/نمانند/نمونن/نباشند {x$}?", m => m.Words("a").Count() <= 5 && m.Words("b").Count() <= 5 && (m.Sentence("نیست", "نباید") || m.Sentence("نمانند", "نمونن", "نباشند")) ? $"{m["a"]} و {m["b"]} معطل هم نمانند{More(m, "x")}" : null),
        // «برای کتاب‌های گران مدیر منابع انسانی هم باید تأیید کند. … «ارزش کتاب» را هم بپرسید و هر کدام بالاتر از … بود برود پیش ایشان»
        On("^ {a} {who} {b$} . {c} و هر_کدام/هرکدام/هر_کدوم/هرکدوم/هر_چه/هرچی {x}? <over> {num} <is> {y$}", m => m.Word("a") == "برای" && m.Words("a").Count() <= 5 && m.Holds("y", "ایشان", "او", "وی", "ان", "برود", "بره") && m.Holds("b", "تایید", "تصویب", "موافقت", "ببیند") ? $"{m["who"]} {m["b"]}. {m["c"]}. تأیید {m["who"]} فقط وقتی لازم است که مبلغ بیشتر از {m["num"]} باشد" : null),
        On("^ {ch} را بکن/کن/بکنید/کنید {ch2} $", m => m.Holds("ch", "پیامک", "ایمیل") && m.Holds("ch2", "پیامک", "ایمیل") ? $"به‌جای {m["ch"]}، {m["ch2"]} زده شود" : null),
        On("^ {who} را بردار/بردارید/حذف_کن/حذف_کنید و به_جای/بجای/جای او/ان/اش/ش/وی? {who2} را? {rest$}", m => $"به‌جای {m["who"]}، {m["who2"]} {(m.Approves("who") ? "تأیید کند" : "این کار را انجام بدهد")}."),
        On("^ {who} را هم/نیز? به تاییدکننده/تایید_کننده/تایید_کنندگان/تاییدکنندگان ها/های? اضافه/افزوده {rest$}", m => $"{m["who"]} هم تأیید کند."),
        On("^ {who} نه ،? {who2} {rest$}", m => $"به‌جای {m["who"]}، {m["who2"]} {m["rest"]}"),
        On("^ نه? {who} لازم/نیازی/نیاز نیست که? {rest$}", m => NotNeeded(m, "who")),
        On("^ نه? {app} لازم/نیازی/نیاز نیست که? {rest$}", m => NotNeeded(m, "app")),
        On("^ لازم/نیازی/نیاز/ضروری نیست که? {who} {rest$}", m => NotNeeded(m, "who")),
        On("^ لازم/نیازی/نیاز/ضروری نیست که? {app} {rest$}", m => NotNeeded(m, "app")),
        On("^ {who} نباید {x}? بیشتر از {dur} {y$}", m => m.Words("x").Count() > 4 ? null : $"مهلت {m["who"]} {m["dur"]} باشد"),
        On("^ به_جای/بجای/جای {l} ، {l2} را بپرس/بپرسید/بگیر/بگیرید/بگذار/بگذارید/وارد_کنند ، {list$}", m => m.Named("l") is null && m.Named("l2") is null && (m["list"].IndexOfAny(['،', ',', '/']) > 0 || m.Holds("list", "یا")) && !m.Words("list").Any(w => Lexicon.Finite.Contains(w)) ? $"اسم «{m["l"]}» را بگذار «{m["l2"]}». گزینه‌های {m["l2"]}: {m["list"].TrimEnd('.')}" : null),
        On("^ به_جای/بجای/جای {l} ، {l2} را بپرس/بپرسید/بگیر/بگیرید/بگذار/بگذارید/وارد_کنند", m => m.Named("l") is null && m.Named("l2") is null ? $"اسم «{m["l"]}» را بگذار «{m["l2"]}»" : null),
        On("^ {l} را هم/نیز? اضافه کن/کنید ولی/اما/و اختیاری {rest$}", m => m.Named("l") is null ? $"فیلد {m["l"]} (اختیاری) را هم اضافه کن" : null),
        On("^ یک? فیلد برای {l} و یکی/یک_فیلد/یک هم/دیگر? برای {l2} اضافه {rest$}", m => $"فیلدهای {m["l"]} و {m["l2"]} را هم اضافه کن"),
        On("^ اسم/نام/عنوان فرایند/روال/کار را بگذار/بگذارید/بذار {name$}", m => $"نام فرایند {m["name"]} باشد"),
        On("^ {main} ، بعد/پس/قبل/پیش از {who} $", m => m.Holds("main", "اگر") ? null : $"{(m.Sentence("قبل", "پیش") ? "قبل" : "بعد")} از {m["who"]}، {m["main"]}"),
        On("^ {who} اول/ابتدا {x} ،? بعد/سپس/بعدا {who2} {ok} <do>", m => m.Approves("who2") ? $"قبل از تأیید {m["who2"]}، {m["who"]} {m["x"]}" : null),
        On("^ {who} موقع/هنگام/زمان/وقت/در_زمان {w} {l} هم/را/نیز {rest$}", m => m.Holds("rest", "بنویسد", "نویسد", "ثبت", "وارد", "بنویسه", "درج") && m.Words("l").Count() <= 5 ? $"{m["who"]} {m["l"]} را هم بنویسد" : null),
        // «مسئول تدارکات هم موقع پست کردن شماره مرسوله را کنار تاریخ ارسال بنویسد»
        On("^ {who} هم/نیز? موقع/هنگام/زمان/وقت/در_زمان {x}? کردن/دادن/زدن/گرفتن/شدن/خریدن/فرستادن/تحویل/پرداخت/ارسال/صدور {l} را هم/نیز? {rest$}", m => m.Holds("rest", "بنویسد", "نویسد", "ثبت", "وارد", "بنویسه", "درج") && m.Words("l").Count() <= 5 && m.Words("x").Count() <= 3 && !m.Holds("l", "را") ? $"{m["who"]} {m["l"]} را هم بنویسد" : null),
        // «به رئیس شعبه هم مهلت بدهید، ولی چهار ساعت کاری»
        On("^ به/برای {who} هم/نیز? مهلت/وقت/فرصت/زمان بدهید/بده/بدین/بگذارید/بذارید/بگذار/بذار/بدهیم ،? ولی/اما/فقط/حداکثر/منتها? {dur} $", m => $"مهلت {m["who"]} {m["dur"]} باشد"),
        // «خرید گل را مسئول تدارکات انجام نمی‌دهد، با گروه کارپردازان است»
        On("^ {x} را? {who} انجام نمی_دهد/نمیدهد/نمی_ده/نمیده/ندهد/نده ،? با/بر_عهده/به_عهده/کار/وظیفه {who2} <is>", m => m.Words("x").Count() <= 5 && m.Acts("who") ? $"به‌جای {m["who"]}، {m["who2"]} {m["x"]} را انجام بدهد" : null),
        On("^ {who} {x} و {dur} مهلت/وقت/فرصت/زمان <has>", m => m.Holds("x", "و", "روز", "ساعت") ? null : $"{m["who"]} {m["x"]}. مهلت {m["who"]} {m["dur"]} باشد."),
        On("^ {who} {dur} و {who2} {dur2} مهلت/وقت/فرصت/زمان <has>", m => $"مهلت {m["who"]} {m["dur"]} باشد. مهلت {m["who2"]} {m["dur2"]} باشد."),
        On("^ {who} {dur} مهلت/وقت/فرصت/زمان <has> و بعد/پس از ان/این به {who2} {rest$}", m => $"مهلت {m["who"]} {m["dur"]} باشد. اگر مهلت {m["who"]} گذشت به {m["who2"]} {m["rest"]}"),
        On("^ {w} را به {who} بده/بدهید/بسپار/بسپارید/واگذار_کن و {dur} مهلت/وقت/فرصت {rest$}", m => m.Doer("w", "who") is { } was ? $"به‌جای {was}، {m["who"]} این کار را انجام بدهد. مهلت {m["who"]} {m["dur"]} باشد." : null),
        On("^ {w} را به {who} بده/بدهید/بسپار/بسپارید/واگذار_کن $", m => m.Doer("w", "who") is { } was ? $"به‌جای {was}، {m["who"]} این کار را انجام بدهد." : null),
        On("^ {obj} را {who} {w} <do> $", m => m.Doer("w", "who") is { } was && m.Words("obj").Count() <= 3 ? $"به‌جای {was}، {m["who"]} این کار را انجام بدهد." : null),
        On("^ قبل/بعد/پیش/پس از {x} یک/یه? مرحله/کار/گام {y}? اضافه_کن/اضافه_کنید/بگذار/بگذارید/اضافه_شود/اضافه که {rest$}", m => $"{m.Words("x").Count() switch { _ => m.Whole[..m.Whole.IndexOf(m["x"], StringComparison.Ordinal)] }}{m["x"]}، {m["rest"]}"),
        On("^ {w}? {who} را بگذار/بگذارید/ببر/ببرید/بذار/بیاور/بیاورید به? اول/ابتدا/ابتدای/اول_کار/اول_از_همه کار? $", m => m.Begins is not { } first ? null : m.SameWho("who", first) ? "" : $"کار {m["who"]} قبل از {m.Written(first)} انجام شود."),
        // «مدیر آخرین نفری باشد که پرونده را می‌بیند»
        On("^ {who} اخرین نفری/نفر/کسی/مرحله/مرحله_ای باشد/باشه/است/بشود/بشه {x$}?", m => m.Acts("who") || m.Words("who").Count() == 1 ? m.Ends("who") is { } last ? $"کار {m["who"]} بعد از {m.Written(last)} انجام شود." : null
            // (somebody new)
            : m.Word("x") == "که" && m.Cut("x", "که") is { After.Length: > 0 } does ? $"در پایان {m["who"]} {does.After}" : null),
        On("^ {who} اولین نفری/نفر/کسی/مرحله/مرحله_ای باشد/باشه/است/بشود/بشه {x$}?", m => m.Begins is not { } first ? null : m.SameWho("who", first) ? "" : m.Acts("who") || m.Words("who").Count() == 1 ? $"کار {m["who"]} قبل از {m.Written(first)} انجام شود."
            : m.Word("x") == "که" && m.Cut("x", "که") is { After.Length: > 0 } does ? $"قبل از {m.Written(first)}، {m["who"]} {does.After}" : null),
        On("^ {w} را دو/سه/2/3/هر_دو نفر انجام بدهند/دهند/بدن ،? {who} و {who2} $", m => $"{m["w"]} را {m["who"]} و {m["who2"]} انجام بدهند"),
        On("^ {w} {who} را بگذار/بگذارید/ببر/ببرید/بذار/بیاور بعد/قبل/پیش/پس از {x$}", m => $"{m["w"]} {m["who"]} {(m.Sentence("قبل", "پیش") ? "قبل" : "بعد")} از {m["x"].TrimEnd('.')} انجام شود."),
        .. EverydayLater(),
    ];
}
