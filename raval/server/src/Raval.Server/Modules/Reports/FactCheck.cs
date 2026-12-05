using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>
/// Whether a text a model wrote from facts (<see cref="Narrative.Polish"/>, the insights' recommendations) keeps to them.
/// <list type="bullet">
/// <item>Every number in it — in digits or in words («چهارصد و پنجاه»), with its magnitude («میلیون», «هزار میلیارد») and
/// unit («٪», «برابر», ریال/تومان, ساعت/روز …), fraction words («نیمی», «یک سوم») too — is a number of a fact.</item>
/// <item>A label (a grouping's value, a time bucket, a compared period, a quoted name) or a measure in a number's clause is
/// tied to the nearest number there (on a tie, the one before it), and that number is the label's in a fact
/// (<see cref="Fact.Pairs"/>, or the fact has both when it pairs nothing) or the measure's. A number tied to none, in a
/// sentence that names labels, is one of theirs, unless a fact without labels has it.</item>
/// <item>A change word («افزایش», «کاهش», «رشد», «افت» …) with numbers is the direction of a fact one of them is of; none
/// turns the change of the facts its clause is about or gives one to a trend that has none, and where no fact changes, a
/// text claims no change. A word of level («بالا», «پایین») does not turn a level a fact calls unusual. In advice (the
/// recommendations) a change word that no fact gives a direction to is a goal, not a claim. «کاهش دهید», «افزایش یابد» and
/// the like state no direction.</item>
/// </list>
/// The report's period (<see cref="Fact.Context"/>) may be named anywhere. A number it cannot read is no fact.
/// </summary>
public static partial class FactCheck
{
    /// <summary>Null when the text keeps to the facts; else what it does not keep to (for logs and tests).</summary>
    public static string? Problem(string text, IReadOnlyList<Fact> facts, bool advice = false)
    {
        var vocabulary = new Vocabulary();
        foreach (var f in facts) vocabulary.Add(f);
        var values = facts.SelectMany(f => f.Values).Distinct().ToList();
        foreach (var v in values) vocabulary.Add(v, label: true);
        var known = facts.Select(Known.Of).ToList();
        known.Add(Known.Scope(facts.SelectMany(f => f.Context).Distinct()));
        var labels = known.SelectMany(k => k.Labels).Concat(values.Select(KeyOf)).ToHashSet(StringComparer.Ordinal);
        var terms = known.SelectMany(k => k.Terms).ToHashSet(StringComparer.Ordinal);
        var anyChange = known.Any(k => k.Change != 0 || k.Flat);
        var doc = Reading.Of(text, vocabulary);
        if (doc.Unread is { } unread) return $"عدد «{unread}» خوانده نشد.";
        // the period alone names nothing a number belongs to
        var anchors = doc.Anchors.Where(a => a.Keys.Any(k => labels.Contains(k) || terms.Contains(k))).ToList();
        foreach (var sentence in doc.Sentence.Distinct())
        {
            var inSentence = anchors.Where(a => doc.Sentence[a.Start] == sentence).ToList();
            var named = inSentence.SelectMany(a => a.Keys).Where(labels.Contains).ToHashSet(StringComparer.Ordinal);
            var clauses = Enumerable.Range(0, doc.Words.Count).Where(i => doc.Sentence[i] == sentence).Select(i => doc.Clause[i]).Distinct();
            foreach (var clause in clauses)
            {
                var quantities = doc.Quantities.Where(q => doc.Clause[q.Start] == clause).ToList();
                var inClause = inSentence.Where(a => doc.Clause[a.Start] == clause).ToList();
                var carriers = new Dictionary<Quantity, List<Known>>();
                foreach (var q in quantities)
                {
                    var with = known.Where(k => k.Quantities.Any(x => Same(q, x))).ToList();
                    if (with.Count == 0) return $"عدد «{doc.Text(q.Start, q.End)}» در واقعیت‌ها نیست.";
                    carriers[q] = with;
                }
                // a label (a measure) belongs to the nearest number of its clause, unless another label (measure) is nearer to
                // that number; the period's numbers belong to nothing
                var bindable = quantities.Where(q => carriers[q].Any(k => !k.IsScope)).ToList();
                var tied = new HashSet<Quantity>();
                static int Gap(Anchor a, Quantity q) => q.Start > a.End ? q.Start - a.End : a.Start - q.End;
                bool IsLabel(Anchor a) => a.Keys.Any(labels.Contains);
                if (bindable.Count > 0)
                    foreach (var a in inClause)
                    {
                        var near = bindable.MinBy(q => (Gap(a, q), q.Start));
                        if (inClause.Any(b => b != a && IsLabel(b) == IsLabel(a) && Gap(b, near) < Gap(a, near))) continue;
                        tied.Add(near);
                        if (!carriers[near].Any(k => k.Ties(a.Keys, near)))
                            return $"«{doc.Text(near.Start, near.End)}» از آنِ «{doc.Text(a.Start, a.End)}» نیست.";
                    }
                if (named.Count > 0)
                    foreach (var q in bindable.Where(q => !tied.Contains(q)))
                        if (carriers[q].All(k => k.Labels.Count > 0) && !carriers[q].Any(k => k.Names(named, q)))
                            return $"«{doc.Text(q.Start, q.End)}» از آنِ برچسب‌های جمله‌اش نیست.";
                // directions: a clause that goes both ways has nothing to hold to; a change word speaks to the facts' changes,
                // a word of level («بالا», «پایین‌ترین») only to the levels they call unusual
                var ways = doc.Directions.Where(d => doc.Clause[d.At] == clause).ToList();
                if (ways.Count == 0 || ways.Any(d => d.Sign != ways[0].Sign)) continue;
                var (sign, change, word) = (ways[0].Sign, ways.Any(d => d.Change), doc.Words[ways[0].At]);
                var about = quantities.Count > 0
                    ? quantities.SelectMany(q => carriers[q]).Distinct().ToList()
                    : About(known, (inClause.Count > 0 ? inClause : inSentence).SelectMany(a => a.Keys).ToHashSet(StringComparer.Ordinal));
                var directed = about.Where(k => change ? k.Change != 0 || k.Flat : k.Level != 0).ToList();
                if (directed.Any(k => (change ? k.Change : k.Level) == sign)) continue;
                if (directed.Count > 0) return $"جهت «{word}» با واقعیت‌ها نمی‌خواند.";
                if (change && !advice && (quantities.Count > 0 || !anyChange)) return $"«{word}» در واقعیت‌ها نیست.";
            }
        }
        return null;
    }

    /// <summary>The facts a clause without numbers speaks of: those it names — by what only some facts have, when it names
    /// such (a month, «روند»), rather than by the measure all of them are of.</summary>
    private static List<Known> About(List<Known> known, HashSet<string> keys)
    {
        var anchored = known.Where(k => k.Anchors.Count > 0).ToList();
        var specific = keys.Where(key => anchored.Any(k => !k.Anchors.Contains(key))).ToHashSet(StringComparer.Ordinal);
        var by = specific.Count > 0 ? specific : keys;
        return [.. known.Where(k => k.Anchors.Overlaps(by))];
    }

    /// <summary>A fact's labels: its own, those its pairs tie, quoted names («…») and dates in its text.</summary>
    private static IEnumerable<string> LabelsOf(Fact f) =>
        f.Labels.Concat(f.Pairs.Select(p => p.Label)).Concat(Quoted().Matches(f.Text).Select(m => m.Groups[1].Value))
            .Concat(Dates().Matches(AsciiDigits(f.Text)).Select(m => m.Value));

    // ------------------------------------------------------------------------------------------ numbers
    private enum Unit { None, Percent, Times, Fraction, Rial, Toman, Second, Minute, Hour, Day, Week, Month, Year }

    private readonly record struct Quantity(decimal Value, Unit Unit, int Start, int End);

    /// <summary>The same number: equal values, and the same unit where a unit says what the number is (a percent, a ratio, a
    /// fraction) or both name one.</summary>
    private static bool Same(Quantity a, Quantity b) =>
        a.Value == b.Value && (Strict(a.Unit) || Strict(b.Unit) ? a.Unit == b.Unit : a.Unit == Unit.None || b.Unit == Unit.None || a.Unit == b.Unit);

    private static bool Strict(Unit u) => u is Unit.Percent or Unit.Times or Unit.Fraction;

    private static readonly Dictionary<string, Unit> Units = new(StringComparer.Ordinal)
    {
        ["٪"] = Unit.Percent, ["درصد"] = Unit.Percent, ["درصدی"] = Unit.Percent, ["برابر"] = Unit.Times, ["برابری"] = Unit.Times,
        ["ریال"] = Unit.Rial, ["ریالی"] = Unit.Rial, ["تومان"] = Unit.Toman, ["تومن"] = Unit.Toman, ["تومانی"] = Unit.Toman,
        ["ثانیه"] = Unit.Second, ["دقیقه"] = Unit.Minute, ["ساعت"] = Unit.Hour, ["روز"] = Unit.Day, ["هفته"] = Unit.Week,
        ["ماه"] = Unit.Month, ["سال"] = Unit.Year,
    };

    /// <summary>Units written together with a number word («دوبرابر», «صددرصد»).</summary>
    private static readonly string[] GluedUnits = ["برابری", "برابر", "درصدی", "درصد"];

    private static readonly Dictionary<string, decimal> Halves = new(StringComparer.Ordinal)
    {
        ["نیم"] = 0.5m, ["نیمی"] = 0.5m, ["نصف"] = 0.5m, ["نصفه"] = 0.5m, ["ربع"] = 0.25m,
    };

    private static readonly Dictionary<string, decimal> Small = new(StringComparer.Ordinal) { ["یک"] = 1, ["دو"] = 2, ["سه"] = 3 };
    private static readonly Dictionary<string, decimal> Ordinals = new(StringComparer.Ordinal) { ["سوم"] = 3, ["چهارم"] = 4, ["پنجم"] = 5, ["دهم"] = 10 };

    // ------------------------------------------------------------------------------------------ directions
    private readonly record struct Way(int Sign, bool Change, int At);

    private static readonly Dictionary<string, (int Sign, bool Change)> DirectionWords = new(StringComparer.Ordinal)
    {
        ["افزایش"] = (1, true), ["افزایشی"] = (1, true), ["رشد"] = (1, true), ["صعود"] = (1, true), ["صعودی"] = (1, true), ["جهش"] = (1, true),
        ["بالا"] = (1, false), ["بالاتر"] = (1, false),
        ["کاهش"] = (-1, true), ["کاهشی"] = (-1, true), ["افت"] = (-1, true), ["نزول"] = (-1, true), ["نزولی"] = (-1, true), ["سقوط"] = (-1, true),
        ["پایین"] = (-1, false), ["پائین"] = (-1, false),
    };

    /// <summary>Verbs that make a word of direction advice, not a statement about the data («کاهش دهید», «افزایش یابد»).</summary>
    private static readonly HashSet<string> Advice = ["دهید", "بدهید", "دهیم", "بدهیم", "دهند", "بدهند", "دهد", "بدهد", "دادن", "یابد", "بیابد"];

    /// <summary>Words that start a new clause unless they join a number's or a name's words.</summary>
    private static readonly HashSet<string> Joins = ["و", "اما", "ولی", "که"];

    // ------------------------------------------------------------------------------------------ labels and measures
    private sealed record Anchor(string[] Keys, int Start, int End);

    /// <summary>Labels and measures as normalised word sequences: a label also without its year («فروردین» of «فروردین
    /// ۱۴۰۵»), a date also spoken («۱۰ آبان ۱۴۰۵», «۱۰ آبان» of ۱۴۰۵/۰۸/۱۰).</summary>
    private sealed class Vocabulary
    {
        private readonly Dictionary<string, List<(string[] Words, string Key)>> _byFirst = new(StringComparer.Ordinal);
        private readonly HashSet<string> _seen = new(StringComparer.Ordinal);

        /// <summary>Years of the labels: written alone («در ۱۴۰۵») they name a time, not an amount.</summary>
        public HashSet<string> Years { get; } = new(StringComparer.Ordinal);

        public void Add(Fact f)
        {
            foreach (var label in LabelsOf(f).Concat(f.Context)) Add(label, label: true);
            foreach (var term in f.Terms) Add(term, label: false);
        }

        public void Add(string text, bool label)
        {
            var words = WordsOf(text);
            if (words.Length == 0) return;
            var key = string.Join(' ', words);
            Years.UnionWith(words.Where(w => Year().IsMatch(w)));
            if (words.All(w => Digits().IsMatch(w)) && !(words.Length == 1 && Year().IsMatch(words[0]))) return; // a number names nothing
            Put(words, key);
            if (!label) return;
            if (words.Length >= 2 && Year().IsMatch(words[^1])) Put(words[..^1], key);
            if (words.Length == 1 && DateWord().Match(words[0]) is { Success: true } d
                && int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture) is >= 1 and <= 12 and var month)
            {
                var spoken = WordsOf($"{d.Groups[3].Value} {Jalali.MonthNames[month - 1]} {d.Groups[1].Value}");
                Years.Add(spoken[^1]);
                Put(spoken, key);
                Put(spoken[..^1], key);
            }
        }

        private void Put(string[] words, string key)
        {
            if (!_seen.Add(string.Join(' ', words) + "\n" + key)) return;
            if (!_byFirst.TryGetValue(words[0], out var list)) _byFirst[words[0]] = list = [];
            list.Add((words, key));
        }

        /// <summary>The keys of the longest entries that start at <paramref name="i"/>, within its sentence, and the index after them.</summary>
        public (string[] Keys, int Next)? Match(List<string> words, List<int> sentence, int i)
        {
            var best = 0;
            var keys = new List<string>();
            foreach (var (entry, key) in Candidates(words[i]))
            {
                var end = i + entry.Length;
                if (end > words.Count || sentence[end - 1] != sentence[i] || entry.Length < best) continue;
                var ok = true;
                for (var j = 0; j < entry.Length && ok; j++)
                    ok = words[i + j] == entry[j] || (j == entry.Length - 1 && Suffixed(words[i + j], entry[j]));
                if (!ok) continue;
                if (entry.Length > best) { best = entry.Length; keys.Clear(); }
                if (!keys.Contains(key)) keys.Add(key);
            }
            return best == 0 ? null : (keys.ToArray(), i + best);
        }

        /// <summary>Entries that start with <paramref name="word"/>, and one-word entries it is a suffixed form of.</summary>
        private IEnumerable<(string[] Words, string Key)> Candidates(string word)
        {
            if (_byFirst.TryGetValue(word, out var exact))
                foreach (var e in exact) yield return e;
            foreach (var suffix in Suffixes)
                if (word.Length > suffix.Length && word.EndsWith(suffix, StringComparison.Ordinal) && _byFirst.TryGetValue(word[..^suffix.Length], out var stem))
                    foreach (var e in stem.Where(e => e.Words.Length == 1)) yield return e;
        }

        private static readonly string[] Suffixes = ["هایی", "های", "ها", "یی", "ای", "ی"];

        /// <summary>A word with a plural or ezafe ending joined to it («درخواستها», «تهرانی»).</summary>
        private static bool Suffixed(string word, string stem) =>
            word.Length > stem.Length && word.StartsWith(stem, StringComparison.Ordinal) && Suffixes.Contains(word[stem.Length..]);
    }

    /// <summary>What a fact says, read as a text is: its numbers, labels and measures, the label each pair ties to its number,
    /// the direction it changes in and the level it calls unusual (each 0 for none or both ways).</summary>
    private sealed class Known
    {
        public List<Quantity> Quantities { get; private init; } = [];
        public HashSet<string> Labels { get; private init; } = new(StringComparer.Ordinal);
        public HashSet<string> Terms { get; private init; } = new(StringComparer.Ordinal);
        public HashSet<string> Anchors { get; private init; } = new(StringComparer.Ordinal);
        public List<(string Label, Quantity Value)> Pairs { get; private init; } = [];
        public int Change { get; private init; }
        public int Level { get; private init; }
        public bool Flat { get; private init; }
        public bool IsScope { get; private init; }

        public static Known Of(Fact f)
        {
            var own = new Vocabulary();
            own.Add(f);
            var read = Reading.Of(f.Text, own);
            int One(bool change) => read.Directions.Where(d => d.Change == change).Select(d => d.Sign).Distinct().ToList() is [var only] ? only : 0;
            var labels = LabelsOf(f).Select(KeyOf).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
            var terms = f.Terms.Select(KeyOf).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
            return new Known
            {
                Quantities = read.Quantities, Labels = labels, Terms = terms,
                Anchors = new HashSet<string>(labels.Concat(terms), StringComparer.Ordinal),
                Pairs = [.. f.Pairs.Select(p => (Label: KeyOf(p.Label), Value: Reading.Of(p.Value, own).Quantities.Select(q => (Quantity?)q).FirstOrDefault()))
                    .Where(p => p.Label.Length > 0 && p.Value is not null).Select(p => (p.Label, p.Value!.Value))],
                Change = f.Flat ? 0 : One(change: true),
                Level = One(change: false),
                Flat = f.Flat,
            };
        }

        /// <summary>The numbers of the report's period («۳۰ روز اخیر» written «سی روز اخیر»): they may be written and belong to no label.</summary>
        public static Known Scope(IEnumerable<string> context) =>
            new() { Quantities = Reading.Of(string.Join("\n", context), new Vocabulary()).Quantities, IsScope = true };

        /// <summary>Whether <paramref name="keys"/> (a label or a measure) may own <paramref name="q"/> here: the fact is of the
        /// measure, or a pair ties the label to it, or the fact pairs nothing and has the label.</summary>
        public bool Ties(string[] keys, Quantity q) =>
            keys.Any(Terms.Contains) || (keys.Any(Labels.Contains) && (Pairs.Count == 0 || Pairs.Any(p => keys.Contains(p.Label) && Same(q, p.Value))));

        /// <summary>Whether <paramref name="q"/> is a number of one of <paramref name="named"/> here.</summary>
        public bool Names(HashSet<string> named, Quantity q) =>
            Pairs.Count == 0 ? Labels.Overlaps(named) : Pairs.Any(p => named.Contains(p.Label) && Same(q, p.Value));
    }

    // ------------------------------------------------------------------------------------------ reading a text
    private enum Kind { Word, Sentence, Clause }

    private readonly record struct Token(string Text, Kind Kind);

    [GeneratedRegex(@"(1[2-5][0-9]{2})\s*/\s*([0-9]{1,2})\s*/\s*([0-9]{1,2})")] private static partial Regex Dates();
    [GeneratedRegex(@"^date_([0-9]+)_([0-9]+)_([0-9]+)$")] private static partial Regex DateWord();
    [GeneratedRegex(@"(?<=[0-9]),(?=[0-9]{3}(?![0-9]))")] private static partial Regex Thousands();
    [GeneratedRegex(@"date_[0-9]+_[0-9]+_[0-9]+|[0-9]+(?:\.[0-9]+)?|[\p{L}\p{M}]+|\S")] private static partial Regex TokenRegex();
    [GeneratedRegex(@"«([^«»]+)»")] private static partial Regex Quoted();
    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)?$")] private static partial Regex Digits();
    [GeneratedRegex(@"^1[2-5][0-9]{2}$")] private static partial Regex Year();

    /// <summary>Any decimal digit (Persian, Arabic-Indic or of another script) as its ASCII digit.</summary>
    private static string AsciiDigits(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s) sb.Append(char.IsDigit(c) && c is < '0' or > '9' ? (char)('0' + (int)char.GetNumericValue(c)) : c);
        return sb.ToString();
    }

    /// <summary>Words, sentence ends and clause marks of a text, normalised as questions are (<see cref="NlParser.Normalize"/>):
    /// a Jalali date is one word, thousands separators go, a line break ends a sentence.</summary>
    private static IEnumerable<Token> Tokens(string text)
    {
        static string N(Group g) => int.Parse(g.Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        var s = Dates().Replace(AsciiDigits(text), m => $" date_{N(m.Groups[1])}_{N(m.Groups[2])}_{N(m.Groups[3])} ");
        s = Thousands().Replace(NlParser.Normalize(s).Replace('\n', '¶').Replace('\r', ' '), "");
        foreach (Match m in TokenRegex().Matches(s))
        {
            var t = m.Value;
            if (t is "." or "!" or "?" or "؟" or "¶" or "…") yield return new Token(t, Kind.Sentence);
            else if (t is "،" or "," or "؛" or ";" or ":") yield return new Token(t, Kind.Clause);
            else if (t == "٪" || char.IsLetterOrDigit(t[0]))
                foreach (var w in Unglued(t)) yield return new Token(w, Kind.Word);
        }
    }

    private static IEnumerable<string> Unglued(string word)
    {
        foreach (var unit in GluedUnits)
            if (word.Length > unit.Length && word.EndsWith(unit, StringComparison.Ordinal) && NlParser.IsNumberWord(word[..^unit.Length]))
                return [word[..^unit.Length], unit];
        return [word];
    }

    private static string[] WordsOf(string s) => [.. Tokens(s).Where(t => t.Kind == Kind.Word).Select(t => t.Text)];

    private static string KeyOf(string s) => string.Join(' ', WordsOf(s));

    /// <summary>A text as words, each with its sentence and clause, and the numbers, labels and measures, and directions in it.</summary>
    private sealed class Reading
    {
        public List<string> Words { get; } = [];
        public List<int> Sentence { get; } = [];
        public List<int> Clause { get; } = [];
        public List<Quantity> Quantities { get; } = [];
        public List<Anchor> Anchors { get; } = [];
        public List<Way> Directions { get; } = [];

        /// <summary>A group of digits read as no number (too large for one).</summary>
        public string? Unread { get; private set; }

        public string Text(int start, int end) => string.Join(' ', Words.Skip(start).Take(end - start + 1));

        public static Reading Of(string text, Vocabulary vocabulary)
        {
            var r = new Reading();
            var run = new List<int>(); // the run of words between punctuation each word is in
            var (sentence, current) = (0, 0);
            foreach (var t in Tokens(text))
            {
                if (t.Kind == Kind.Sentence) (sentence, current) = (sentence + 1, current + 1);
                else if (t.Kind == Kind.Clause) current++;
                else { r.Words.Add(t.Text); r.Sentence.Add(sentence); run.Add(current); }
            }
            var n = r.Words.Count;
            var used = new bool[n];
            // labels and measures first: a number in a name («شعبه ۱۲», «۳۰ روز اخیر») is the name's
            for (var i = 0; i < n; i++)
            {
                if (vocabulary.Match(r.Words, r.Sentence, i) is not { } hit) continue;
                r.Anchors.Add(new Anchor(hit.Keys, i, hit.Next - 1));
                Array.Fill(used, true, i, hit.Next - i);
                i = hit.Next - 1;
            }
            // numbers, within a run of words between punctuation and names
            for (var i = 0; i < n; i++)
            {
                if (used[i]) continue;
                var end = i;
                while (end + 1 < n && !used[end + 1] && run[end + 1] == run[i]) end++;
                var words = r.Words.GetRange(i, end - i + 1);
                for (var j = 0; j < words.Count; j++)
                {
                    if (vocabulary.Years.Contains(words[j])) { used[i + j] = true; continue; }
                    if (Number(words, j) is not { } q) continue;
                    r.Quantities.Add(q with { Start = i + q.Start, End = i + q.End });
                    Array.Fill(used, true, i + q.Start, q.End - q.Start + 1);
                    j = q.End;
                }
                i = end;
            }
            for (var i = 0; i < n && r.Unread is null; i++)
                if (!used[i] && Digits().IsMatch(r.Words[i])) r.Unread = r.Words[i];
            var clause = 0;
            for (var i = 0; i < n; i++)
            {
                if (i > 0 && (run[i] != run[i - 1] || (!used[i] && Joins.Contains(r.Words[i])))) clause++;
                r.Clause.Add(clause);
            }
            for (var i = 0; i < n; i++)
            {
                if (used[i] || !DirectionWords.TryGetValue(r.Words[i], out var d)) continue;
                var verb = i + 1 < n && r.Words[i + 1] is "می" or "نمی" ? i + 2 : i + 1;
                if (verb < n && Advice.Contains(r.Words[verb])) continue;
                r.Directions.Add(new Way(d.Sign, d.Change, i));
            }
            return r;
        }

        /// <summary>The number that starts at <paramref name="j"/> of <paramref name="words"/>, positions within them.</summary>
        private static Quantity? Number(List<string> words, int j)
        {
            if (Halves.TryGetValue(words[j], out var half)) return new Quantity(half, Unit.Fraction, j, j);
            if (Small.TryGetValue(words[j], out var top) && j + 1 < words.Count && Ordinals.TryGetValue(words[j + 1], out var bottom))
                return new Quantity(top / bottom, Unit.Fraction, j, j + 1);
            var percentFirst = words[j] == "٪" && j + 1 < words.Count; // «٪۴۵»
            if (NlParser.ReadNumber(words, percentFirst ? j + 1 : j, out var next, bareScale: true) is not { } value) return null;
            if (percentFirst) return new Quantity(value, Unit.Percent, j, next - 1);
            if (next < words.Count && Units.TryGetValue(words[next], out var unit)) return new Quantity(value, unit, j, next);
            return new Quantity(value, Unit.None, j, next - 1);
        }
    }
}
