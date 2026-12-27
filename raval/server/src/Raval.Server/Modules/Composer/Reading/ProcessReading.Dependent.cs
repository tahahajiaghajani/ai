using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Reading;

/// <summary>
/// What a form asks only in one case (docs/spec/COMPOSER.md §2.1): «اگر مرخصی استعلاجی بود گواهی پزشک را هم پیوست می‌کند»، «اگر علت سرقت بود، تصویر گزارش پلیس هم الزامی
/// باشد»، «برای سفر خارجی شماره پاسپورت هم لازم است»، «گواهی پزشک (فقط برای مرخصی استعلاجی)». The condition is over what the same form holds; one that is not is told, and the
/// field may be left empty.
/// </summary>
internal sealed partial class ProcessReading
{
    /// <summary>Information said to be asked under a condition, until all that it may speak of is read.</summary>
    private readonly List<(Passage In, string Label, Clause Only)> _only = [];

    private static readonly HashSet<string> Demands = Lexicon.Set("الزامی اجباری لازم ضروری نیاز الزامیه اجباریه لازمه ضروریه نیازه");
    /// <summary>What is done to give a thing («معرفی ضامن هم لازم است»، «ارائه سند ملکی الزامی است»): the thing itself is what is asked.</summary>
    private static readonly HashSet<string> Giving = Lexicon.Set("معرفی ارائه ارایه آوردن داشتن وجود پیوست ضمیمه تحویل بارگذاری ثبت درج اخذ");
    /// <summary>People and securities somebody has to have («ضامن»، «وثیقه»): what is asked of whoever starts, no work of theirs.</summary>
    private static readonly HashSet<string> Backing = Lexicon.Set("ضامن ضامنین معرف شاهد کفیل وثیقه ضمانت تضمین");
    private static readonly string[][] OnlyFor = Lexicon.Phrases("برای", "در صورت", "درصورت", "اگر", "در صورتی که", "در صورتیکه", "ویژه", "مخصوص", "در مورد", "وقتی", "وقتی که");

    /// <summary>A comparison as a field's condition is written («[نوع مرخصی] = استعلاجی»); null for what is no comparison of information.</summary>
    internal static string? Written(PlanCondition c)
    {
        if (c.Any.Count > 0 || c.Step is not null) return null;
        var parts = (c.Field is null ? c.All : c.All.Prepend(c)).Select(One).ToList();
        return parts.Count > 0 && parts.All(x => x is not null) ? string.Join(" و ", parts) : null;

        static string? One(PlanCondition x) => x is not { Field: { } f, Any.Count: 0, Step: null } ? null : x.Op switch
        {
            ConditionOps.In when x.Values.Count > 0 => $"[{f}] = {string.Join(" یا ", x.Values)}",
            ConditionOps.IsTrue => $"[{f}] = بله", ConditionOps.IsFalse => $"[{f}] = خیر",
            _ when x.Value is null => null,
            null or ConditionOps.Eq => $"[{f}] = {x.Value}", ConditionOps.Neq => $"[{f}] != {x.Value}",
            ConditionOps.Gt => $"[{f}] > {x.Value}", ConditionOps.Gte => $"[{f}] >= {x.Value}", ConditionOps.Lt => $"[{f}] < {x.Value}", ConditionOps.Lte => $"[{f}] <= {x.Value}",
            _ => null,
        };
    }

    /// <summary>The information a condition compares, among these, and how it is written; null when it is of something else.</summary>
    private (string Field, string When)? Compared(Clause only, IReadOnlyList<SaidLabel> among)
    {
        if (among.Count == 0 || Refused(only) || Approved(only) || Late(only)) return null;
        return ConditionReader.Read(this, only, among) is { OnOutcome: false, Fact: null } said && Written(said.Condition) is { } when && (said.Condition.Field ?? said.Condition.All.FirstOrDefault()?.Field) is { } field
            && among.Any(l => Pipeline.PlanParser.SameLabel(l.Label, field)) ? (field, when) : null;
    }

    /// <summary>«… تصویر گزارش پلیس هم الزامی باشد»: what is asked then, by whoever enters what the condition is of. False: it says something else.</summary>
    private bool Demanded(Clause c, List<string> words)
    {
        if (c.Part > 0 || c.At.Count < 2) return false;
        var to = words.Count;
        // («… ضامن هم لازمه»: the verb is in the word)
        while (to > 0 && !Demands.Contains(words[to - 1]) && (Lexicon.Finite.Contains(words[to - 1]) || Lexicon.Continuous.Contains(words[to - 1]) || Lexicon.JoinedVerb(words[to - 1]))) to--;
        if (to < 2 || to == words.Count && c.HasVerb && !words[to - 1].EndsWith('ه') || !Demands.Contains(words[to - 1]) || words.Any(Lexicon.Negative.Contains) || words.Any(w => w.StartsWith("نمی", StringComparison.Ordinal) || w.StartsWith("نیست", StringComparison.Ordinal))) return false;
        to--;
        if (to > 0 && words[to - 1] is "مورد") to--;
        while (to > 0 && words[to - 1] is "هم" or "نیز") to--;
        var from = 0;
        while (from < to && Text.Starts(c.At[from], Lexicon.Leads) is > 0 and var lead && Text.Starts(c.At[from], OnlyFor) == 0) from += lead;
        var only = c.Under;
        var all = Passages.SelectMany(p => p.Labels).ToList();
        // («برای سفر خارجی | شماره پاسپورت هم لازم است»: up to the choice)
        if (from < to && Text.Starts(c.At[from], OnlyFor) is > 0 and var opens)
        {
            only = null;
            for (var end = Math.Min(to - 1, from + opens + 6); end > from + opens && only is null; end--)
                if (new Clause { Index = c.Index, Sentence = c.Sentence, At = [.. c.At.Skip(from).Take(end - from)] } is var head && Compared(head, all) is not null && (end - from - opens < 2 || Compared(new Clause { Index = c.Index, Sentence = c.Sentence, At = [.. c.At.Skip(from).Take(end - from - 1)] }, all) is null)) { only = head; from = end; }
            if (only is null) return false;
            // («برای مبالغ بالای ۵۰ میلیون تومان | پیش‌فاکتور هم …»: with the whole of the amount)
            var past = from;
            while (past < to - 1 && (words[past] is "هزار" or "میلیون" or "میلیارد" or "تومان" or "ریال" or "درصد" or "به" or "بالا" || Lexicon.Units.Contains(words[past]))) past++;
            if (past > from) (only, from) = (new Clause { Index = c.Index, Sentence = c.Sentence, At = [.. c.At.Take(past)] }, past);
        }
        // («گواهی پزشک | فقط برای مرخصی استعلاجی | لازم است»: the thing first, and then its case)
        // («شماره گذرنامه | در صورت خارجی بودن سفر | لازم است»: a condition of the clause that stands inside it)
        var until = to;
        for (var k = from + 1; k < to - 1 && until == to && (only is null || only.At is [var inside, ..] && inside > c.At[from] && inside < c.At[to - 1]); k++)
        {
            var start = words[k] is "فقط" or "تنها" or "صرفا" ? k + 1 : k;
            if (Text.Starts(c.At[start], OnlyFor) is not (> 0 and var word)) continue;
            Clause Of(IEnumerable<int> at) => new() { Index = c.Index, Sentence = c.Sentence, At = [.. at] };
            var its = c.At.Skip(start).Take(to - start).ToList();
            // («خارجی بودن سفر»: the choice alone is what is compared)
            var bare = its.Skip(word).Where(i => W(i) is not ("بودن" or "شدن")).ToList();
            (only, until) = (new[] { Of(its), only, Of(bare), Of(bare.Take(1)) }.FirstOrDefault(x => x is { At.Count: > 0 } && Compared(x, all) is not null) ?? only ?? Of(its), k);
        }
        if (only is null || c.Otherwise || Compared(only, all) is not { } of) return false;
        var thing = c.At.Skip(from).Take(until - from).ToList();
        while (thing.Count > 1 && Giving.Contains(W(thing[0])) && !Text.Tokens[thing[1]].Comma && W(thing[1]) is not ("و" or "به")) thing.RemoveAt(0);
        if (thing.Count is 0 or > 24 || thing.Any(i => Lexicon.Approve.Contains(W(i)) || Lexicon.Review.Contains(W(i)) || Lexicon.Jobs.Contains(W(i)) && W(i) != "کارت" && !(thing.Contains(i - 1) && Lexicon.Paper(W(i - 1), W(i))))) return false;
        var labels = LabelReader.List(Text, thing);
        if (labels.Count == 0 || !labels.All(l => ComposerText.Words(l.Label) is { Length: > 0 and <= 6 } w && (Lexicon.IsData([.. w.Select(Lexicon.Read)]) || Lexicon.Handed(w[0], w.Length > 1 ? w[1] : "") || Backing.Contains(Lexicon.Read(w[0])) || LabelTypes.Of(l.Label) is not null))) return false;
        var asks = Passages.First(p => p.Labels.Any(l => Pipeline.PlanParser.SameLabel(l.Label, of.Field)));
        foreach (var l in labels)
        {
            if (!asks.Labels.Any(x => ComposerText.Norm(x.Label) == ComposerText.Norm(l.Label))) asks.Labels.Add(l);
            _only.Add((asks, l.Label, only));
        }
        Left(c);
        if (c.Under is { } said) Left(said);
        return true;
    }

    /// <summary>«خرید» of «[نوع درخواست] = خرید»; null for another comparison.</summary>
    private static string? Value((string Field, string When) said) => said.When.StartsWith($"[{said.Field}] = ", StringComparison.Ordinal) && said.When[(said.Field.Length + 5)..] is { Length: > 0 } value && !value.Contains('[') ? value : null;

    /// <summary>«… برای مرخصی استعلاجی» beside «نوع مرخصی»: one of the kinds of what another field of the form tells the kind of.</summary>
    private bool OfKind(Passage p, SaidLabel but, int at) => at < but.To && p.Labels.Any(x => x != but && ComposerText.Words(x.Label) is [var head, .. { Length: > 0 } thing] && Lexicon.Read(head) is "نوع" or "علت" or "گروه" or "دسته"
        && at + thing.Length <= but.To && thing.Select((w, i) => ProcessText.SameWord(Lexicon.Read(w), W(at + i))).All(same => same));

    /// <summary>Those that were said to be asked in one case, once everything they may be compared with is read.</summary>
    private void AskedOnly()
    {
        // «نوع مرخصی، تاریخ شروع، گواهی پزشک برای مرخصی استعلاجی»: said in one breath with it
        foreach (var p in Passages)
            for (var k = 0; k < p.Labels.Count; k++)
            {
                if (p.Labels[k] is not { When: null, Options.Count: 0, Columns: null } l || l.From < 0 || l.To - l.From < 3 || l.To >= Text.Tokens.Count) continue;
                var cut = Enumerable.Range(l.From + 1, l.To - l.From - 2).FirstOrDefault(i => W(i) == "برای" && !Text.Tokens[i].Opens && OfKind(p, l, i + 1), -1);
                if (cut < 0 || LabelReader.List(Text, [.. Enumerable.Range(l.From, cut - l.From)]) is not [var its]) continue;
                p.Labels[k] = its;
                _only.Add((p, its.Label, new Clause { Index = -1, At = [.. Enumerable.Range(cut, l.To - cut + 1)] }));
            }
        // «… و گواهی پزشک (فقط برای مرخصی استعلاجی)»: said beside it
        foreach (var p in Passages)
            foreach (var l in p.Labels.Where(l => l is { When: null, Options.Count: 0, Columns: null } && l.From >= 0 && l.To + 1 < Text.Tokens.Count && Text.Tokens[l.To + 1].Opens).ToList())
            {
                var inside = Enumerable.Range(l.To + 1, Text.Tokens.Count - l.To - 1).TakeWhile((i, k) => Text.Tokens[i].InParens && (k == 0 || !Text.Tokens[i].Opens)).SkipWhile(i => W(i) is "فقط" or "تنها" or "صرفا").ToList();
                if (inside.Count is >= 2 and <= 12 && Text.Starts(inside[0], OnlyFor) > 0) _only.Add((p, l.Label, new Clause { Index = -1, At = inside }));
            }
        // (what is said of it more than once: «از دومی شماره صندوق می‌گیریم. سومی باید شماره صندوق بیاورد»)
        var asked = new Dictionary<(Passage, string), (string Field, List<string> Values)>();
        foreach (var (p, label, only) in _only)
        {
            if (p.Labels.FindIndex(l => ComposerText.Norm(l.Label) == ComposerText.Norm(label)) is not (>= 0 and var k)) continue;
            var key = (p, ComposerText.Norm(label));
            if (p.Labels[k].When is not null && !asked.ContainsKey(key)) continue;
            var before = Passages.TakeWhile(x => x != p).Append(p).SelectMany(x => x.Labels).Where(l => l != p.Labels[k]).ToList();
            var of = Compared(only, before);
            // «… = گم کردن کلید یا وارث»: of either
            if (asked.TryGetValue(key, out var other))
            {
                if (of is { } more && more.Field == other.Field && Value(more) is { } value && other.Values.Count > 0)
                {
                    if (!other.Values.Contains(value)) other.Values.Add(value);
                    p.Labels[k] = p.Labels[k] with { When = $"[{other.Field}] = {string.Join(" یا ", other.Values)}" };
                }
                else if (of?.When != p.Labels[k].When) Remarks.Add($"شرح «{label}» را در این حالت هم می‌خواهد: «{Text.Raw(only.At)}». شرط نمایش این فیلد را در طراح فرم کامل کنید.");
                continue;
            }
            if (of is { } first)
            {
                p.Labels[k] = p.Labels[k] with { When = first.When, Optional = false };
                asked[key] = (first.Field, Value(first) is { } one ? [one] : []);
            }
            else
            {
                p.Labels[k] = p.Labels[k] with { Optional = true };
                Remarks.Add($"شرح «{label}» را فقط در این حالت می‌خواهد: «{Text.Raw(only.At)}». این فیلد اختیاری گذاشته شد؛ شرط نمایش آن را در طراح فرم بگذارید.");
            }
        }
        _only.Clear();
    }
}
