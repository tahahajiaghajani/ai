using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>
/// Whether a text a model wrote from facts (<see cref="Narrative.Polish"/>, the insights' recommendations) keeps to them.
/// <list type="bullet">
/// <item>Every number in it — in digits or in words («چهارصد و پنجاه»), with its magnitude («میلیون», «هزار میلیارد») and
/// unit («٪», «برابر», ریال/تومان, ساعت/روز …), fraction words («نیمی», «یک سوم») too — is a number of a fact. A vague
/// magnitude («هزاران», «صدها», «ده‌ها», «چند میلیون») is a number no fact states. A year of the labels is a year where a word
/// of time dates it («آبان ۱۴۰۵», «سال ۱۴۰۵», «در ۱۴۰۵»), a number elsewhere («در این دوره ۱۴۰۵ درخواست»). The report's
/// period (<see cref="Fact.Context"/>) may be named anywhere, its numbers with their own unit («سی روز», not «۳۰ درخواست»).</item>
/// <item>A label (a grouping's value, a time bucket, a compared period, a quoted name) or a measure in a number's clause is
/// tied to the nearest number there (on a tie, the one before it), and that number is the label's in a fact
/// (<see cref="Fact.Pairs"/>, or the fact has both when it pairs nothing) or the measure's; «الف و ب به ترتیب ۱ و ۲» ties
/// them in their order. A number no label ties, that only facts with labels have, is one of the labels of its sentence —
/// or, where its sentence names none, of a sentence next to it that names labels and states no number («بیشترین ۴۵۰ است.
/// این مقدار از آنِ شیراز است.»).</item>
/// <item>A word of change — «افزایش», «کاهش», «رشد», «افت», «کم/زیاد/بیشتر شده», «کاسته شده», «بالا رفته», «پایین آمده»,
/// a comparative with a number or against an earlier time («۸٪ کمتر», «بیشتر از قبل», «کمتر از مهر») — with numbers is the
/// direction of a fact one of them is of; none turns the change of the facts its clause is about or gives one to a fact
/// that has none, and where no fact changes, a text claims no change. «X نسبت به Y» measures from Y: from where the fact
/// starts (<see cref="Fact.Since"/>) it is the fact's direction, from where it ends the opposite one. A word denied
/// («کاهش نداشته», «بدون افزایش», «بالا نرفته») is not a direction a fact states. A word of level — «بالا», «پایین», a
/// superlative («بیشترین», «کمترین», «در صدر») or a comparison with the others («بالاتر از بقیه», «کمتر از تهران») — does
/// not turn the level a fact gives (unusual, the highest, the lowest). In advice (the recommendations) a change word that no
/// fact gives a direction to is a goal, not a claim. «کاهش دهید», «افزایش یابد» and the like state no direction.</item>
/// </list>
/// A number it cannot read is no fact.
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
        bool IsLabel(Anchor a) => a.Keys.Any(labels.Contains);
        var carriers = new Dictionary<Quantity, List<Known>>();
        foreach (var q in doc.Quantities)
        {
            var with = known.Where(k => k.Has(q)).ToList();
            if (with.Count == 0)
                return q.Unit == Unit.Vague
                    ? $"«{doc.Text(q.Start, q.End)}» عددی تقریبی است و در واقعیت‌ها نیست."
                    : $"عدد «{doc.Text(q.Start, q.End)}» در واقعیت‌ها نیست.";
            carriers[q] = with;
        }
        // the period's numbers belong to nothing
        var bindable = doc.Quantities.Where(q => carriers[q].Any(k => !k.IsScope)).ToList();
        var byLabel = new HashSet<Quantity>(); // numbers a label ties
        var (listedNames, listedNumbers) = (new HashSet<Anchor>(), new HashSet<Quantity>());
        foreach (var (a, q) in Respectively(doc, anchors, bindable))
        {
            listedNames.Add(a);
            listedNumbers.Add(q);
            if (!carriers[q].Any(k => k.Ties(a.Keys, q))) return $"«{doc.Text(q.Start, q.End)}» از آنِ «{doc.Text(a.Start, a.End)}» نیست.";
            if (IsLabel(a)) byLabel.Add(q);
        }
        // a label (a measure) belongs to the nearest number of its clause, unless another label (measure) is nearer to that number
        static int Gap(Anchor a, Quantity q) => q.Start > a.End ? q.Start - a.End : a.Start - q.End;
        foreach (var clause in doc.Clause.Distinct())
        {
            var numbers = bindable.Where(q => doc.Clause[q.Start] == clause && !listedNumbers.Contains(q)).ToList();
            if (numbers.Count == 0) continue;
            var inClause = anchors.Where(a => doc.Clause[a.Start] == clause && !listedNames.Contains(a)).ToList();
            foreach (var a in inClause)
            {
                var near = numbers.MinBy(q => (Gap(a, q), q.Start));
                if (inClause.Any(b => b != a && IsLabel(b) == IsLabel(a) && Gap(b, near) < Gap(a, near))) continue;
                if (!carriers[near].Any(k => k.Ties(a.Keys, near)))
                    return $"«{doc.Text(near.Start, near.End)}» از آنِ «{doc.Text(a.Start, a.End)}» نیست.";
                if (IsLabel(a)) byLabel.Add(near);
            }
        }
        // a number no label ties, that only facts with labels have, is one of the labels of its sentence — or, where its
        // sentence names none, of a sentence next to it that names labels and states no number of its own
        var sentences = doc.Sentence.Distinct().ToList();
        HashSet<string> Named(int s) =>
            anchors.Where(a => doc.Sentence[a.Start] == s && IsLabel(a)).SelectMany(a => a.Keys).Where(labels.Contains).ToHashSet(StringComparer.Ordinal);
        var stating = bindable.Select(q => doc.Sentence[q.Start]).ToHashSet();
        foreach (var q in bindable.Where(q => !byLabel.Contains(q)))
        {
            if (!carriers[q].All(k => k.Labels.Count > 0)) continue;
            var at = sentences.IndexOf(doc.Sentence[q.Start]);
            var named = Named(sentences[at]);
            if (named.Count > 0)
            {
                if (!carriers[q].Any(k => k.Names(named, q))) return $"«{doc.Text(q.Start, q.End)}» از آنِ برچسب‌های جمله‌اش نیست.";
                continue;
            }
            foreach (var next in new[] { at - 1, at + 1 })
                if (next >= 0 && next < sentences.Count && !stating.Contains(sentences[next])) named.UnionWith(Named(sentences[next]));
            if (named.Count > 0 && !carriers[q].Any(k => k.Names(named, q)))
                return $"«{doc.Text(q.Start, q.End)}» از آنِ برچسب‌های جمله‌های کنارش نیست.";
        }
        // directions, clause by clause: a word of change speaks to the facts' changes, one of level («بالا», «بیشترین») to the
        // levels they give
        foreach (var clause in doc.Clause.Distinct())
        {
            var ways = doc.Directions.Where(d => doc.Clause[d.At] == clause).ToList();
            if (ways.Count == 0) continue;
            var sentence = doc.Sentence[ways[0].At];
            var quantities = doc.Quantities.Where(q => doc.Clause[q.Start] == clause).ToList();
            var inSentence = anchors.Where(a => doc.Sentence[a.Start] == sentence).ToList();
            var inClause = inSentence.Where(a => doc.Clause[a.Start] == clause).ToList();
            var spoken = inSentence.SelectMany(a => a.Keys).ToHashSet(StringComparer.Ordinal);
            // «X نسبت به Y», «X کمتر از Y»: the clause speaks of X, not of what it is compared with
            var compared = ways.Where(w => w.Compares && w.Ref is not null).SelectMany(w => w.Ref!.Keys).ToHashSet(StringComparer.Ordinal);
            var about = quantities.Count > 0
                ? quantities.SelectMany(q => carriers[q]).Distinct().ToList()
                : About(known, (inClause.Count > 0 ? inClause : inSentence).SelectMany(a => a.Keys).Where(k => !compared.Contains(k)).ToHashSet(StringComparer.Ordinal));
            // a comparison with a label is a change when it is with where a fact starts or ends (a month before), else a level
            // («کمتر از تهران»)
            bool Measures(Known k, Anchor r) => k.Since.Count > 0 && (k.Since.Overlaps(r.Keys) || (k.Labels.Overlaps(r.Keys) && k.Since.Overlaps(spoken)));
            Sense SenseOf(Way w) => w.Sense != Sense.Compare ? w.Sense : known.Any(k => Measures(k, w.Ref!)) ? Sense.Change : Sense.Level;
            foreach (var sense in new[] { Sense.Change, Sense.Level })
            {
                var these = ways.Where(w => SenseOf(w) == sense).ToList();
                if (these.Count == 0) continue;
                var directed = about.Where(k => sense == Sense.Change ? k.Change != 0 || k.Flat : k.Level != 0).ToList();
                // measured from where the fact ends («مهر نسبت به آبان»), its change is the other way round
                int Expected(Known k, Way w) => sense == Sense.Level ? k.Level
                    : w.Ref is { } r && Measures(k, r) && !k.Since.Overlaps(r.Keys) ? -k.Change : k.Change;
                var claims = these.Where(w => !w.Negated).ToList();
                // a clause that goes both ways has nothing to hold to
                if (claims.Count > 0 && claims.All(w => w.Sign == claims[0].Sign) && !claims.Any(w => directed.Any(k => Expected(k, w) == w.Sign)))
                {
                    var word = doc.Text(claims[0].At, claims[0].End);
                    if (directed.Count > 0) return $"جهت «{word}» با واقعیت‌ها نمی‌خواند.";
                    if (sense == Sense.Change && !advice && (quantities.Count > 0 || !anyChange)) return $"«{word}» در واقعیت‌ها نیست.";
                }
                foreach (var w in these.Where(w => w.Negated))
                    if (directed.Any(k => Expected(k, w) == w.Sign)) return $"نفیِ «{doc.Text(w.At, w.End)}» با واقعیت‌ها نمی‌خواند.";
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

    /// <summary>«الف و ب به ترتیب ۱ و ۲» (or «۱ و ۲ به ترتیب الف و ب»): each listed label or measure with the listed number
    /// in its place.</summary>
    private static IEnumerable<(Anchor Name, Quantity Number)> Respectively(Reading doc, List<Anchor> anchors, List<Quantity> numbers)
    {
        for (var i = 0; i < doc.Words.Count; i++)
        {
            int end;
            if (doc.Words[i] == "بترتیب") end = i;
            else if (doc.Words[i] == "به" && i + 1 < doc.Words.Count && doc.Words[i + 1] == "ترتیب" && doc.Sentence[i + 1] == doc.Sentence[i]) end = i + 1;
            else continue;
            var s = doc.Sentence[i];
            var names = anchors.Where(a => doc.Sentence[a.Start] == s).OrderBy(a => a.Start).ToList();
            var stated = numbers.Where(q => doc.Sentence[q.Start] == s).OrderBy(q => q.Start).ToList();
            // the names listed before it and the numbers after it, else the numbers before and the names after
            var before = Listed(doc, names.Where(a => a.End < i).Reverse());
            before.Reverse();
            var after = stated.Where(q => q.Start > end).ToList();
            var n = Math.Min(before.Count, after.Count);
            if (n >= 2)
            {
                for (var k = 0; k < n; k++) yield return (before[before.Count - n + k], after[k]);
                continue;
            }
            var listed = Listed(doc, names.Where(a => a.Start > end));
            var earlier = stated.Where(q => q.End < i).ToList();
            n = Math.Min(listed.Count, earlier.Count);
            if (n >= 2)
                for (var k = 0; k < n; k++) yield return (listed[k], earlier[earlier.Count - n + k]);
        }
    }

    /// <summary>The names of a list, from the one nearest to «به ترتیب» on: names joined by «و», «یا» or a comma.</summary>
    private static List<Anchor> Listed(Reading doc, IEnumerable<Anchor> walk)
    {
        var list = new List<Anchor>();
        foreach (var a in walk)
        {
            if (list.Count > 0)
            {
                var last = list[^1];
                var (from, to) = a.Start > last.End ? (last.End + 1, a.Start - 1) : (a.End + 1, last.Start - 1);
                var joined = true;
                for (var k = from; k <= to && joined; k++) joined = doc.Words[k] is "و" or "یا" or "ها" or "های";
                if (!joined) break;
            }
            list.Add(a);
        }
        return list;
    }

    /// <summary>A fact's labels: its own, those its pairs tie, quoted names («…») and dates in its text.</summary>
    private static IEnumerable<string> LabelsOf(Fact f) =>
        f.Labels.Concat(f.Pairs.Select(p => p.Label)).Concat(Quoted().Matches(f.Text).Select(m => m.Groups[1].Value))
            .Concat(Dates().Matches(AsciiDigits(f.Text)).Select(m => m.Value));

    // ------------------------------------------------------------------------------------------ numbers
    private enum Unit { None, Percent, Times, Fraction, Rial, Toman, Second, Minute, Hour, Day, Week, Month, Year, Vague }

    private readonly record struct Quantity(decimal Value, Unit Unit, int Start, int End);

    /// <summary>The same number: equal values, and the same unit where a unit says what the number is (a percent, a ratio, a
    /// fraction) or both name one. A vague magnitude is no number.</summary>
    private static bool Same(Quantity a, Quantity b) =>
        a.Unit != Unit.Vague && b.Unit != Unit.Vague && a.Value == b.Value
        && (Strict(a.Unit) || Strict(b.Unit) ? a.Unit == b.Unit : a.Unit == Unit.None || b.Unit == Unit.None || a.Unit == b.Unit);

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

    /// <summary>Magnitudes a vague amount is made of: «ده‌ها», «صدها», «هزاران», «میلیون‌ها», «چند هزار».</summary>
    private static readonly HashSet<string> Magnitudes = ["ده", "صد", "هزار", "میلیون", "ملیون", "میلیارد", "ملیارد"];

    private static readonly HashSet<string> Plurals = ["ها", "های", "هایی"];

    private static readonly HashSet<string> VagueWords =
        [.. Magnitudes.SelectMany(m => Plurals.Select(p => m + p)), "هزاران", "میلیونان", "چندصد", "چندهزار"];

    /// <summary>Counted things: a labels' year right before one is a count («۱۴۰۵ مورد»), not a year.</summary>
    private static readonly HashSet<string> Counters = ["مورد", "عدد", "فقره", "نفر", "بار", "واحد"];

    /// <summary>Words that date a year written after them: a month, a season, «سال», «امسال».</summary>
    private static readonly HashSet<string> Dating =
        [.. Jalali.MonthNames.Concat(Periods.Seasons).Concat(["سال", "امسال", "پارسال"]).Select(w => NlParser.Normalize(w).Trim())];

    /// <summary>Words a year may follow as a year unless a unit or a count follows it («در ۱۴۰۵», but «در ۱۴۰۵ مورد»).</summary>
    private static readonly HashSet<string> MaybeDating = ["در", "طی", "تا", "از", "پایان", "ابتدای", "اول", "اوایل", "اواخر", "نیمه", "انتهای", "سراسر"];

    // ------------------------------------------------------------------------------------------ directions
    /// <summary>What a word of direction speaks of: a change, a level, or — a comparison with a label — whichever the facts
    /// make of that label (<see cref="Problem"/>).</summary>
    private enum Sense { Change, Level, Compare }

    private enum WordKind { Change, Level, Comparative, Superlative, Amount, Participle }

    private enum RefKind { None, Label, Earlier, Others }

    /// <summary>A word of direction (from <paramref name="At"/> to <paramref name="End"/>): its sign and sense, whether it is
    /// denied, and the label it is measured or compared from (<paramref name="Compares"/>: by «نسبت به», «در مقایسه با» or a
    /// comparative's «از», not by «از … تا»).</summary>
    private readonly record struct Way(int Sign, Sense Sense, int At, int End, bool Negated, Anchor? Ref, bool Compares);

    private static readonly Dictionary<string, (int Sign, WordKind Kind)> DirectionWords = new(StringComparer.Ordinal)
    {
        ["افزایش"] = (1, WordKind.Change), ["افزایشی"] = (1, WordKind.Change), ["رشد"] = (1, WordKind.Change), ["صعود"] = (1, WordKind.Change),
        ["صعودی"] = (1, WordKind.Change), ["جهش"] = (1, WordKind.Change), ["فزونی"] = (1, WordKind.Change), ["ترقی"] = (1, WordKind.Change),
        ["کاهش"] = (-1, WordKind.Change), ["کاهشی"] = (-1, WordKind.Change), ["افت"] = (-1, WordKind.Change), ["نزول"] = (-1, WordKind.Change),
        ["نزولی"] = (-1, WordKind.Change), ["سقوط"] = (-1, WordKind.Change), ["تنزل"] = (-1, WordKind.Change),
        ["بالا"] = (1, WordKind.Level), ["پایین"] = (-1, WordKind.Level), ["پائین"] = (-1, WordKind.Level),
        ["بیشتر"] = (1, WordKind.Comparative), ["زیادتر"] = (1, WordKind.Comparative), ["بالاتر"] = (1, WordKind.Comparative),
        ["کمتر"] = (-1, WordKind.Comparative), ["پایینتر"] = (-1, WordKind.Comparative), ["پائینتر"] = (-1, WordKind.Comparative),
        ["بیشترین"] = (1, WordKind.Superlative), ["بالاترین"] = (1, WordKind.Superlative), ["بیشینه"] = (1, WordKind.Superlative),
        ["صدر"] = (1, WordKind.Superlative), ["کمترین"] = (-1, WordKind.Superlative), ["پایینترین"] = (-1, WordKind.Superlative),
        ["پائینترین"] = (-1, WordKind.Superlative), ["کمینه"] = (-1, WordKind.Superlative),
        ["زیاد"] = (1, WordKind.Amount), ["بیش"] = (1, WordKind.Amount), ["کم"] = (-1, WordKind.Amount),
        ["افزوده"] = (1, WordKind.Participle), ["کاسته"] = (-1, WordKind.Participle), ["کاهیده"] = (-1, WordKind.Participle),
    };

    /// <summary>Verbs that make a word of direction advice, not a statement about the data («کاهش دهید», «افزایش یابد»).</summary>
    private static readonly HashSet<string> Advice = ["دهید", "بدهید", "دهیم", "بدهیم", "دهند", "بدهند", "دهد", "بدهد", "دادن", "یابد", "بیابد"];

    /// <summary>«شدن» and its kin: «کم شده», «بیشتر شد», «کاسته می‌شود» tell a change.</summary>
    private static readonly HashSet<string> Becoming = ["شده", "شد", "شود", "شوند", "شدند", "شدن", "گشته", "گشت", "گردیده", "گردید", "گردد"];

    /// <summary>«رفتن» and «آمدن»: «بالا رفته», «پایین آمده» tell a change («آ» is read as «ا»).</summary>
    private static readonly HashSet<string> Moving = ["رفته", "رفت", "رود", "روند", "رفتند", "رفتن", "امده", "امد", "اید", "ایند", "امدند", "امدن"];

    /// <summary>Verbs that, with «ن», deny the word of direction before them («کاهش نداشته», «افزایش نیافته»).</summary>
    private static readonly HashSet<string> Verbs =
    [
        "داشته", "داشت", "دارد", "دارند", "داشتند", "یافته", "یافت", "یابد", "یافتند", "بوده", "بود", "کرده", "کرد", "کند", "کنند", "کردند",
        "رسیده", "رسید", "رسد", "گرفته", "گرفت", "داده", "داد", "دهد", .. Becoming, .. Moving,
    ];

    /// <summary>Words before one of direction that deny it («بدون افزایش», «عدم کاهش», «نه افزایش»).</summary>
    private static readonly HashSet<string> Denying = ["بدون", "عدم", "نه"];

    /// <summary>Words of an earlier time a comparison is against («بیشتر از قبل», «نسبت به ماه گذشته»).</summary>
    private static readonly HashSet<string> Earlier = ["قبل", "پیش", "گذشته", "سابق", "قبلی", "پیشین", "قبلش"];

    /// <summary>Words of the others a comparison is against («بالاتر از بقیه», «کمتر از میانگین»).</summary>
    private static readonly HashSet<string> Others = ["بقیه", "سایر", "دیگر", "دیگران", "میانگین", "میانه", "متوسط", "معمول", "همه"];

    /// <summary>A negative verb: «نداشته», «نشده», «نیست», «نیامده», «نمی …».</summary>
    private static bool Negative(string w) =>
        w is "نیست" or "نیستند" or "نمی" || (w.Length > 2 && w[0] == 'ن' && (Verbs.Contains(w[1..]) || (w[1] == 'ی' && Verbs.Contains(w[2..]))));

    /// <summary>Whether <paramref name="w"/> is one of <paramref name="verbs"/>, and whether denied («نشده», «نرفته», «نیامده»).</summary>
    private static (bool Is, bool Not) VerbOf(string? w, HashSet<string> verbs)
    {
        if (w is null) return (false, false);
        if (verbs.Contains(w)) return (true, false);
        return w.Length > 2 && w[0] == 'ن' && (verbs.Contains(w[1..]) || (w[1] == 'ی' && verbs.Contains(w[2..]))) ? (true, true) : (false, false);
    }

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

        /// <summary>Years of the labels: dated («آبان ۱۴۰۵», «در ۱۴۰۵») they name a time, not an amount.</summary>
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
    /// the labels its change is measured from, the direction it changes in and the level it gives (each 0 for none or both
    /// ways).</summary>
    private sealed class Known
    {
        public List<Quantity> Quantities { get; private init; } = [];
        public HashSet<string> Labels { get; private init; } = new(StringComparer.Ordinal);
        public HashSet<string> Terms { get; private init; } = new(StringComparer.Ordinal);
        public HashSet<string> Anchors { get; private init; } = new(StringComparer.Ordinal);
        public HashSet<string> Since { get; private init; } = new(StringComparer.Ordinal);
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
            int One(Sense sense) => read.Directions.Where(d => !d.Negated && (d.Sense == Sense.Compare ? Sense.Level : d.Sense) == sense)
                .Select(d => d.Sign).Distinct().ToList() is [var only] ? only : 0;
            var labels = LabelsOf(f).Select(KeyOf).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
            var terms = f.Terms.Select(KeyOf).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);
            return new Known
            {
                Quantities = read.Quantities, Labels = labels, Terms = terms,
                Anchors = new HashSet<string>(labels.Concat(terms), StringComparer.Ordinal),
                Since = f.Since.Select(KeyOf).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal),
                Pairs = [.. f.Pairs.Select(p => (Label: KeyOf(p.Label), Value: Reading.Of(p.Value, own).Quantities.Select(q => (Quantity?)q).FirstOrDefault()))
                    .Where(p => p.Label.Length > 0 && p.Value is not null).Select(p => (p.Label, p.Value!.Value))],
                Change = f.Flat ? 0 : One(Sense.Change),
                Level = One(Sense.Level),
                Flat = f.Flat,
            };
        }

        /// <summary>The numbers of the report's period («۳۰ روز اخیر» written «سی روز اخیر»): they may be written and belong to
        /// no label, with their own unit only (the period's 30 days are no 30 requests).</summary>
        public static Known Scope(IEnumerable<string> context) => new()
        {
            // its year («امسال (۱۴۰۵)») is a date: written dated it is read as one, written as a count it is no number of it
            Quantities = [.. Reading.Of(string.Join("\n", context), new Vocabulary()).Quantities
                .Where(q => !(q.Unit == Unit.None && decimal.IsInteger(q.Value) && q.Value is >= 1200 and <= 1599))],
            IsScope = true,
        };

        /// <summary>Whether <paramref name="q"/> is one of the fact's numbers.</summary>
        public bool Has(Quantity q) => Quantities.Any(x => IsScope ? x.Unit == q.Unit && x.Value == q.Value && q.Unit != Unit.Vague : Same(q, x));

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
            string? Word(int k, int of) => k >= 0 && k < n && run[k] == run[of] ? r.Words[k] : null;
            // a labels' year after a word of time is a year («آبان ۱۴۰۵», «سال ۱۴۰۵», «در ۱۴۰۵»), not before a unit or a count
            bool Dated(int p) =>
                Word(p - 1, p) is { } before && (Dating.Contains(before)
                    || (MaybeDating.Contains(before) && !(Word(p + 1, p) is { } after && (Units.ContainsKey(after) || Counters.Contains(after)))));
            // numbers, within a run of words between punctuation and names
            for (var i = 0; i < n; i++)
            {
                if (used[i]) continue;
                var end = i;
                while (end + 1 < n && !used[end + 1] && run[end + 1] == run[i]) end++;
                var words = r.Words.GetRange(i, end - i + 1);
                for (var j = 0; j < words.Count; j++)
                {
                    if (vocabulary.Years.Contains(words[j]) && Dated(i + j)) { used[i + j] = true; continue; }
                    if (Vague(words, j) is var to and >= 0)
                    {
                        r.Quantities.Add(new Quantity(0, Unit.Vague, i + j, i + to));
                        Array.Fill(used, true, i + j, to - j + 1);
                        j = to;
                        continue;
                    }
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
            r.ReadDirections(run, used);
            return r;
        }

        /// <summary>The words of direction, each read with the words around it: «تر»/«ترین» after it, the verb after it (advice,
        /// «شده», «رفته», denied), a denial before or soon after it, and what it is measured or compared from.</summary>
        private void ReadDirections(List<int> run, bool[] used)
        {
            var n = Words.Count;
            var ways = new List<Way>();
            for (var i = 0; i < n; i++)
            {
                if (used[i] || !DirectionWords.TryGetValue(Words[i], out var d)) continue;
                var at = i;
                string? Word(int k) => k >= 0 && k < n && run[k] == run[at] ? Words[k] : null;
                var (kind, end) = (d.Kind, i);
                if (kind is WordKind.Level or WordKind.Amount && Word(i + 1) is "تر" or "ترین")
                    (kind, end) = (Word(i + 1) == "تر" ? WordKind.Comparative : WordKind.Superlative, i + 1);
                var v = end + 1;
                var negated = false;
                if (Word(v) == "می") v++;
                else if (Word(v) == "نمی") (v, negated) = (v + 1, true);
                var verb = Word(v);
                if (verb is not null && Advice.Contains(verb)) continue;
                var (becomes, notBecoming) = VerbOf(verb, Becoming);
                var (moves, notMoving) = VerbOf(verb, Moving);
                if (moves && verb is "روند" && v == end + 1) moves = false; // «روند» alone is a trend
                negated |= (becomes && notBecoming) || (moves && notMoving);
                if (Word(i - 1) is { } before && Denying.Contains(before)) negated = true;
                for (var k = end + 1; !negated && k <= end + 4 && Word(k) is { } w; k++)
                {
                    if (Joins.Contains(w) || DirectionWords.ContainsKey(w)) break;
                    negated = Negative(w);
                }
                var (reference, refKind, compares) = Reference(i, end, kind == WordKind.Comparative);
                Sense? sense = kind switch
                {
                    WordKind.Change => Sense.Change,
                    WordKind.Level => moves ? Sense.Change : Sense.Level,
                    WordKind.Superlative => Sense.Level,
                    WordKind.Amount or WordKind.Participle => becomes ? Sense.Change : null,
                    // a comparative: against an earlier time or with a number («۸٪ کمتر») a change, against the others a level,
                    // against a label what the facts make of it; else a quantifier («بیشتر درخواست‌ها»)
                    _ => becomes || refKind == RefKind.Earlier ? Sense.Change
                        : refKind == RefKind.Others ? Sense.Level
                        : refKind == RefKind.Label ? Sense.Compare
                        : Quantities.Any(q => q.End < i && q.End >= i - 2 && run[q.End] == run[i]) ? Sense.Change : null,
                };
                if (sense is null) continue;
                ways.Add(new Way(d.Sign, sense.Value, i, end, negated, refKind == RefKind.Label ? reference : null, compares));
                i = end;
            }
            // «افزایش یا کاهشی دیده نمی‌شود», «نه افزایش و نه کاهش»: a denial covers the words joined to the denied one
            for (var k = ways.Count - 2; k >= 0; k--)
            {
                var (a, b) = (ways[k], ways[k + 1]);
                if (!b.Negated || a.Negated || run[a.End] != run[b.At]) continue;
                var joined = true;
                for (var j = a.End + 1; j < b.At && joined; j++) joined = Words[j] is "یا" or "و" or "نه";
                if (joined) ways[k] = a with { Negated = true };
            }
            Directions.AddRange(ways);
        }

        /// <summary>What the word of direction at <paramref name="i"/>..<paramref name="end"/> is measured or compared from: what
        /// follows «از» right after a comparative, else «نسبت به», «در مقایسه با», «در قیاس با» in its clause (the nearest), else
        /// before it in its sentence, else «از» before a comparative in its clause («آبان از مهر کمتر») or, for a change, a label
        /// after «از» in its clause («از فروردین تا آبان»).</summary>
        private (Anchor? Label, RefKind Kind, bool Compares) Reference(int i, int end, bool comparative)
        {
            var n = Words.Count;
            (Anchor? Label, RefKind Kind) Read(int p)
            {
                if (p >= n || Sentence[p] != Sentence[i]) return (null, RefKind.None);
                if (Anchors.FirstOrDefault(a => a.Start == p) is { } anchor) return (anchor, RefKind.Label);
                for (var k = p; k < n && k < p + 3 && Sentence[k] == Sentence[i]; k++)
                    if (Earlier.Contains(Words[k])) return (null, RefKind.Earlier);
                for (var k = p; k < n && k < p + 2 && Sentence[k] == Sentence[i]; k++)
                    if (Others.Contains(Words[k])) return (null, RefKind.Others);
                return (null, RefKind.None);
            }
            if (comparative && end + 1 < n && Words[end + 1] == "از" && Clause[end + 1] == Clause[i])
            {
                var (than, kind) = Read(end + 2);
                if (kind != RefKind.None) return (than, kind, true);
            }
            int? Marker(int k) =>
                k + 2 < n && Sentence[k + 2] == Sentence[i] && ((Words[k] == "نسبت" && Words[k + 1] == "به") || (Words[k] is "مقایسه" or "قیاس" && Words[k + 1] == "با"))
                    ? k + 2 : null;
            var markers = Enumerable.Range(0, n).Where(k => Sentence[k] == Sentence[i] && k != i).Select(k => (At: k, Ref: Marker(k))).Where(m => m.Ref is not null).ToList();
            foreach (var m in markers.Where(m => Clause[m.At] == Clause[i]).OrderBy(m => Math.Abs(m.At - i)).Concat(markers.Where(m => m.At < i).OrderByDescending(m => m.At)))
            {
                var (of, kind) = Read(m.Ref!.Value);
                if (kind != RefKind.None) return (of, kind, true);
            }
            // «از Y» of its clause: before a comparative («X از Y کمتر»), or where a change starts («از فروردین تا آبان»)
            var froms = Enumerable.Range(0, n).Where(k => Clause[k] == Clause[i] && Words[k] == "از").ToList();
            if (comparative)
                foreach (var k in froms.Where(k => k < i).OrderByDescending(k => k))
                {
                    var (than, kind) = Read(k + 1);
                    if (kind != RefKind.None) return (than, kind, true);
                }
            else
                foreach (var k in froms)
                    if (Anchors.FirstOrDefault(a => a.Start == k + 1) is { } from) return (from, RefKind.Label, false);
            return (null, RefKind.None, false);
        }

        /// <summary>A vague magnitude that starts at <paramref name="j"/> («ده‌ها», «صدها هزار», «هزاران», «چند میلیون»): the
        /// index of its last word, or -1.</summary>
        private static int Vague(List<string> words, int j)
        {
            int end;
            if (words[j] is "چند" or "چندین" && j + 1 < words.Count && Magnitudes.Contains(words[j + 1])) end = j + 1;
            else if (Magnitudes.Contains(words[j]) && j + 1 < words.Count && Plurals.Contains(words[j + 1])) end = j + 1;
            else if (VagueWords.Contains(words[j])) end = j;
            else return -1;
            while (end + 1 < words.Count && (Magnitudes.Contains(words[end + 1]) || VagueWords.Contains(words[end + 1]) || Plurals.Contains(words[end + 1]))) end++;
            return end;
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
