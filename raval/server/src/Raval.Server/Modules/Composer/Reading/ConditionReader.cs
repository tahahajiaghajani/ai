using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>A condition of the text in structure: over information the text says is entered, over an approval's outcome, or
/// over a fact nobody is said to enter (<see cref="Fact"/>).</summary>
internal sealed record SaidCondition(PlanCondition Condition, bool OnOutcome = false, string? Fact = null, bool Negative = false);

/// <summary>
/// Reads what a clause compares («اگر مبلغ وام بیش از ۵۰۰ میلیون ریال باشد» → مبلغ وام &gt; ۵۰۰ میلیون ریال): a number with the
/// label its words or its unit name, a choice of a label («اگر سیار باشد»), a yes/no, an approval's outcome — else the fact
/// itself, for the plan to have someone enter it. A label the text does not have is given as the text words it.
/// </summary>
internal static partial class ConditionReader
{
    private static readonly string[][] Equal = Lexicon.Phrases("برابر با", "برابر", "مساوی با", "مساوی", "معادل");
    private static readonly HashSet<string> Noise = Lexicon.Set("پس بعد سپس انگاه حالا اگر چنانچه فقط تنها ولی اما و که برای در صورتی صورت وقتی هرگاه درخواست درخواستهایی هایی ها های ان انها این اش البته مورد خصوص باشد بود است شد شود نیز هم را به از با همه تمام پرونده مگر جز بجز غیر اینکه یا وثایق مبالغ هنوز همچنان حالتی");
    private static readonly HashSet<string> Money = Lexicon.Set("ریال تومان میلیون میلیارد هزار");

    /// <summary>A condition with the ones joined to it («اگر مبلغ … باشد یا مانده بدهی … بگذرد»).</summary>
    /// <param name="labels">What the text says was entered before, the latest last.</param>
    public static SaidCondition Read(ProcessReading reading, Clause c, IReadOnlyList<SaidLabel> labels)
    {
        var first = One(reading, c, labels);
        var joined = reading.Text.Clauses.Where(x => x != c && x.IsCondition && x.Under == c && x.Sentence == c.Sentence).ToList();
        if (joined.Count == 0 || first.OnOutcome) return first;
        var parts = new List<PlanCondition> { first.Condition };
        foreach (var x in joined) if (One(reading, x, labels) is { OnOutcome: false } also) parts.Add(also.Condition);
        if (parts.Count == 1) return first;
        var said = reading.Text.Raw(c.At[0], joined[^1].At[^1]);
        var either = joined.Any(x => reading.Text.Word(x.At[0]) == "یا");
        return first with { Condition = either ? new PlanCondition { Text = said, Any = parts } : new PlanCondition { Text = said, All = parts }, Fact = first.Fact };
    }

    private static SaidCondition One(ProcessReading reading, Clause c, IReadOnlyList<SaidLabel> labels)
    {
        var text = reading.Text;
        var said = text.Raw(c.At);
        // («اگر بحرانی بود (کسی داخل گیر کرده)»: what it means, said beside it)
        if (c.At.Any(i => text.Tokens[i].InParens) && c.At.Where(i => !text.Tokens[i].InParens).ToList() is { Count: >= 2 } bare && c.At.Where(i => text.Tokens[i].InParens).ToList() is var beside && !beside.Any(i => text.Tokens[i].Number || PersianAmount.TryParse(text.Word(i), out _)) && !beside.Any(i => text.Tokens[i].Comma || text.Word(i) == "یا")
            && beside.Any(i => Lexicon.Finite.Contains(text.Word(i)) || Lexicon.Done.Contains(text.Word(i)) || Lexicon.JoinedVerb(text.Word(i)))) c = c.With(bare);
        var words = c.At.Select(text.Word).ToList();
        var negative = words.Any(Lexicon.Negative.Contains) || words.Contains("عدم");
        // «مگر این‌که …»، «به‌جز آن‌هایی که …»: the other way round
        SaidCondition Known(PlanCondition x) => new(c.Negated ? Not(x) ?? x : x);
        SaidCondition Turned(SaidCondition x) => c.Negated && Not(x.Condition) is { } other ? x with { Condition = other } : x;
        var numbers = Comparisons(text, c, labels, said);
        if (numbers.Count > 0)
        {
            // «کسری‌های بالای ۲۰ میلیون»: a kind and an amount together; «… یا حوزه رویداد ورزشی باشد»: either
            List<PlanCondition> parts = [.. numbers];
            if (Choice(text, c, labels, said, negative) is { } kind && numbers.All(n => !ComposerText.Norm(kind.Field).Equals(ComposerText.Norm(n.Field), StringComparison.Ordinal))) parts.Insert(0, kind);
            else if (YesNo(text, c, labels, said, negative) is { } also && c.At.Any(i => text.Word(i) is "و" or "یا")) parts.Add(also);
            else if (Written(text, c, labels, said, numbers) is { } written) parts.Add(written);
            // («بدون حقوق باشد یا مدت آن بیشتر از ده روز باشد»: the words of one side are none of the other's)
            if (Halves(text, c, labels, said) is { } two) return Turned(two);
            // («اگر تعداد صفر نبود»)
            if (parts is [{ Op: ConditionOps.Eq } level] && negative) level.Op = ConditionOps.Neq;
            if (parts.Count == 1) return Known(parts[0]);
            var either = c.At.Any(i => text.Word(i) == "یا" && i > 0 && !text.Tokens[i].InParens && !(i + 1 < text.Tokens.Count && text.Word(i + 1) is "بیشتر" or "بالاتر" or "کمتر" or "نه" or "خیر"));
            return Known(either ? new PlanCondition { Text = said, Any = parts } : new PlanCondition { Text = said, All = parts });
        }
        if (Between(text, c, labels, said, negative) is { } two0) return Known(two0);
        // «اگر باز هم پرداخت نشد»: asked once more, not what was answered before
        var again = c.At.FindIndex(i => text.Word(i) is "باز" or "دوباره" or "مجددا" or "همچنان" or "هنوز" || text.Word(i) == "بازهم") is >= 0 and <= 3 and var once && text.Clauses.Any(x => x.IsCondition && x.Index < c.Index && x.Part == c.Part && c.At.Skip(once + 1).Select(text.Word).Count(w => Lexicon.Work.Contains(w) && x.At.Any(i => text.Word(i) == w)) > 0
            // («کتاب را پس نداد … باز هم پس نداد»: the same words, whatever the work is called)
            || text.Clauses.Any(x => x.IsCondition && x.Index < c.Index && x.Part == c.Part && c.At.Skip(once + 1).Select(text.Word).Where(w => w is not ("هم" or "را" or "رو")).ToList() is { Count: > 0 } said2 && said2.All(w => x.At.Any(i => text.Word(i) == w))));
        if (again && !reading.Approved(c) && !reading.SaidNo(c))
        {
            var fact1 = "این بار " + Fact(text, c.With([.. c.At.Where(i => text.Word(i) is not ("باز" or "بازهم" or "دوباره" or "مجددا" or "همچنان" or "هنوز" or "هم"))]));
            if (ComposerText.Words(fact1).Length == 3) fact1 += " شد";
            return new SaidCondition(new PlanCondition { Text = said, Field = fact1, Op = negative ^ c.Negated ? ConditionOps.IsFalse : ConditionOps.IsTrue }, Fact: fact1, Negative: negative);
        }
        if (Halves(text, c, labels, said) is { } halves) return Turned(halves);
        if (Choice(text, c, labels, said, negative) is { } choice) return Known(choice);
        if (YesNo(text, c, labels, said, negative) is { } yes) return Known(yes);
        if (reading.Outsider(c)) { }
        else if (reading.SaidNo(c)) return new SaidCondition(new PlanCondition { Text = said, Outcome = "reject" }, OnOutcome: true);
        if (!reading.Outsider(c) && reading.Approved(c)) return new SaidCondition(new PlanCondition { Text = said, Outcome = "approve" }, OnOutcome: true);
        negative ^= c.Negated;
        var fact = Wanted(text, c) ?? Fact(text, c);
        return new SaidCondition(new PlanCondition { Text = said, Field = fact, Op = negative ? ConditionOps.IsFalse : ConditionOps.IsTrue }, Fact: fact, Negative: negative);
    }

    /// <summary>
    /// «اگر نوع مرخصی بدون حقوق یا مدت آن بیشتر از ده روز باشد»، «اگر مبلغ بیشتر از ده میلیون و مشتری جدید باشد»: two things joined in one condition, each read by its
    /// own words; null where one side says nothing by itself («رتبه A یا B باشد»، «بین ۵ و ۱۰»).
    /// </summary>
    private static SaidCondition? Halves(ProcessText text, Clause c, IReadOnlyList<SaidLabel> labels, string said)
    {
        // the verb at the end is of both sides
        var verb = c.At.AsEnumerable().Reverse().TakeWhile(i => Lexicon.Finite.Contains(text.Word(i)) || Lexicon.Negative.Contains(text.Word(i)) || Lexicon.Continuous.Contains(text.Word(i))).Reverse().ToList();
        for (var k = 1; k + 1 < c.At.Count - verb.Count; k++)
        {
            var w = text.Word(c.At[k]);
            if (w is not ("یا" or "و") || text.Tokens[c.At[k]].InParens) continue;
            var (left, right) = (c.At.Take(k).ToList(), c.At.Skip(k + 1).ToList());
            if (!left.Any(i => verb.Contains(i)) && !Lexicon.Finite.Contains(text.Word(left[^1]))) left.AddRange(verb);
            var (a, b) = (Alone(left), Alone(right));
            if (a is null || b is null || a.Fact is not null && b.Fact is not null || Fields(a.Condition).Intersect(Fields(b.Condition)).Any()) continue;
            var parts = new List<PlanCondition> { a.Condition, b.Condition };
            // («خریدهای فوری و خریدهای بالای ۱۰ میلیون را …»: these and those, each of them)
            string? Things(List<int> at, int j) => text.Word(at[j]) is var things && j + 1 < at.Count && text.Word(at[j + 1]) is "ها" or "های" or "هایی" ? things : new[] { "های", "ها" }.FirstOrDefault(e => things.Length > e.Length + 1 && things.EndsWith(e, StringComparison.Ordinal)) is { } end ? things[..^end.Length] : null;
            var each = !c.IsCondition && Things(right, 0) is { } those && Enumerable.Range(0, left.Count).Any(j => Things(left, j) == those);
            return new SaidCondition(w == "یا" || each ? new PlanCondition { Text = said, Any = parts } : new PlanCondition { Text = said, All = parts }, Fact: a.Fact ?? b.Fact, Negative: (a.Fact is null ? b : a).Negative);
        }
        return null;

        static IEnumerable<string> Fields(PlanCondition x) => x.All.Concat(x.Any).SelectMany(Fields).Append(ComposerText.Norm(x.Field)).Where(f => f.Length > 0);

        SaidCondition? Alone(List<int> at)
        {
            var half = c.With(at);
            var negative = at.Any(i => Lexicon.Negative.Contains(text.Word(i)) || text.Word(i) == "عدم");
            var numbers = Comparisons(text, half, labels, said);
            if (numbers.Count > 0) return numbers.All(n => n.Field is { Length: > 0 }) ? new(numbers.Count == 1 ? numbers[0] : new PlanCondition { Text = said, All = numbers }) : null;
            if ((Between(text, half, labels, said, negative) ?? Choice(text, half, labels, said, negative) ?? YesNo(text, half, labels, said, negative)) is { } known) return new(known);
            // (something is said of something: «مشتری جدید»، «موضوع محرمانه»)
            var telling = at.Where(i => !Noise.Contains(text.Word(i)) && !Lexicon.Finite.Contains(text.Word(i)) && !Lexicon.Negative.Contains(text.Word(i))).ToList();
            if (telling.Count is < 2 or > 5 || telling.Any(i => text.Tokens[i].Number)) return null;
            var last = text.Word(telling[^1]);
            var marked = Lexicon.Marked.Contains(last) || Lexicon.Flaws.Contains(last) || Lexicon.Fine.Contains(last) || Lexicon.Soundness.Contains(last);
            // («موضوع قرارداد خارجی»: what an information is to say)
            if (!marked && labels.LastOrDefault(l => l.Options.Count == 0 && !l.YesNo && text.Find(l.Label).Any(p => p.From == telling[0] && p.To >= telling[0] && telling.IndexOf(p.To) is >= 0 and var end && end < telling.Count - 1)) is { } of)
                return new(new PlanCondition { Text = said, Field = of.Label, Op = negative ? ConditionOps.Neq : ConditionOps.Eq, Value = text.Raw(telling.Skip(telling.IndexOf(text.Find(of.Label).First(p => p.From == telling[0]).To) + 1).ToList()) });
            if (!marked && !Lexicon.State(last) && !(last.Length > 4 && last.EndsWith('ی'))) return null;
            var fact = Fact(text, half);
            return new(new PlanCondition { Text = said, Field = fact, Op = negative ? ConditionOps.IsFalse : ConditionOps.IsTrue }, Fact: fact, Negative: negative);
        }
    }

    // ------------------------------------------------------------------ numbers

    /// <summary>The opposite of a condition, a list of them included (not «all» is «any not»).</summary>
    public static PlanCondition? Not(PlanCondition x)
    {
        if (Opposites(x.All) is { } a) return new PlanCondition { Text = "جز این: " + x.Text, Any = a };
        if (Opposites(x.Any) is { } b) return new PlanCondition { Text = "جز این: " + x.Text, All = b };
        return PlanParser.Opposite(x);
    }

    private static List<PlanCondition>? Opposites(List<PlanCondition> list)
    {
        var turned = list.Select(PlanParser.Opposite).OfType<PlanCondition>().ToList();
        return list.Count > 0 && turned.Count == list.Count ? turned : null;
    }

    private static List<PlanCondition> Comparisons(ProcessText text, Clause c, IReadOnlyList<SaidLabel> labels, string said)
    {
        var found = new List<PlanCondition>();
        var past = 0;
        // («اگر مشتری تا ۳ تماس پاسخ نداد»، «بعد از سه بار مراجعه نکرد»: how often it was tried, nothing is compared)
        if (c.At.Count > 3 && Lexicon.Negative.Contains(text.Word(c.At[^1])) && text.Word(c.At[^1]) is not ("نبود" or "نباشد" or "نباشه" or "نیست") && Enumerable.Range(1, c.At.Count - 2).Any(k => text.Word(c.At[k]) is "تماس" or "بار" or "نوبت" or "مرتبه" or "دفعه" or "تذکر" or "اخطار" or "پیگیری" or "مراجعه" && (text.Tokens[c.At[k - 1]].Number || PersianAmount.TryParse(text.Word(c.At[k - 1]), out _)))) return found;
        for (var k = 0; k < c.At.Count; k++)
        {
            var (op, length) = text.Starts(c.At[k], Lexicon.More) is > 0 and var more ? (ConditionOps.Gt, more)
                : text.Starts(c.At[k], Lexicon.Less) is > 0 and var less ? (ConditionOps.Lt, less)
                : text.Starts(c.At[k], Lexicon.AtLeast) is > 0 and var least ? (ConditionOps.Gte, least)
                : text.Starts(c.At[k], Lexicon.AtMost) is > 0 and var most ? (ConditionOps.Lte, most)
                : text.Starts(c.At[k], Equal) is > 0 and var equal ? (ConditionOps.Eq, equal)
                // «سال ساخت قبل از ۱۳۷۰»، «تاریخ ثبت بعد از ۱۴۰۰»: a year
                : text.Word(c.At[k]) is "قبل" or "پیش" or "بعد" or "پس" && k + 2 < c.At.Count && text.Word(c.At[k + 1]) == "از" && text.Tokens[c.At[k + 2]].Word is { Length: 4 } year && int.TryParse(year, out var when0) && when0 is > 1250 and < 1500 ? (text.Word(c.At[k]) is "قبل" or "پیش" ? ConditionOps.Lt : ConditionOps.Gt, 2)
                // «وثایق با ارزش تا ۳ میلیارد تومان»
                : text.Word(c.At[k]) == "تا" && k + 1 < c.At.Count && (text.Tokens[c.At[k + 1]].Number || PersianAmount.TryParse(text.Word(c.At[k + 1]), out _)) ? (ConditionOps.Lte, 1)
                // «برآورد هزینه از دو میلیارد تومان بیشتر باشد»
                : text.Word(c.At[k]) == "از" && Enumerable.Range(k + 1, Math.Max(0, Math.Min(c.At.Count, k + 8) - k - 1)).FirstOrDefault(j => text.Word(c.At[j]) is "بیشتر" or "بالاتر" or "کمتر" or "پایینتر" or "بگذرد" or "بگذره" or "تجاوز" or "عبور", -1) is > 0 and var said2
                    && PersianAmount.TryParse(string.Join(' ', c.At.Skip(k + 1).Take(said2 - k - 1).Select(text.Word).Where(w => w is not ("هم" or "نیز"))), out _) ? (text.Word(c.At[said2]) is "کمتر" or "پایینتر" ? ConditionOps.Lt : ConditionOps.Gt, 1) : (null, 0);
            // («بیشتر از ۵۰ میلیون و | کمتر از ۲۰۰ میلیون»: «و کمتر» goes on to a number of its own)
            if (op is null || text.Word(c.At[k]) is "و" or "یا" && k + length < c.At.Count && text.Word(c.At[k + length]) == "از") continue;
            var from = k + length;
            // «برای این کار حداکثر ۲ روز وقت دارد» is a deadline, nothing is compared
            if (text.Durations.Any(d => d.Kind == SaidDuration.Deadline && c.At.Skip(from).Take(3).Contains(d.From))) continue;
            var to = from;
            string? value = null;
            for (var j = from; j < c.At.Count && j < from + 9; j++)
            {
                // «بیش از صد میلیون تومان و تعداد …»: the number ended
                if (value is not null && text.Word(c.At[j]) == "و" && !(j + 1 < c.At.Count && (text.Tokens[c.At[j + 1]].Number || PersianAmount.TryParse(text.Word(c.At[j + 1]), out _)))) break;
                if (!PersianAmount.TryParse(string.Join(' ', c.At.Skip(from).Take(j - from + 1).Select(text.Word)), out _)) { if (value is not null || j - from >= 2) break; continue; }
                value = text.Raw(c.At[from], c.At[j]);
                to = j + 1;
            }
            // «۵ هزار میلیارد میلیارد میلیارد …»: cut anywhere it would be another amount
            if (value is not null && to < c.At.Count && text.Word(c.At[to]) is "هزار" or "میلیون" or "میلیارد") return [];
            // «… و بالاتر از آن را کمیته …»: the amount just said
            if (value is null && from < c.At.Count && text.Word(c.At[from]) is "ان" or "این")
            {
                for (var j = c.At[k] - 1; j > 0 && j > c.At[k] - 14 && value is null; j--)
                    if (PersianAmount.TryParse(text.Word(j), out _) || text.Tokens[j].Number || text.Word(j) is "تومان" or "ریال")
                    {
                        var start = j;
                        while (start > 0 && PersianAmount.TryParse(string.Join(' ', Enumerable.Range(start - 1, j - start + 2).Select(text.Word)), out _)) start--;
                        if (PersianAmount.TryParse(string.Join(' ', Enumerable.Range(start, j - start + 1).Select(text.Word)), out _)) value = text.Raw(start, j);
                    }
                to = from + 1;
            }
            // «۵۰ میلیون یا بیشتر»: the number comes first
            var first = k;
            if (value is null)
            {
                for (var j = k - 1; j >= Math.Max(0, k - 6); j--)
                    if (PersianAmount.TryParse(string.Join(' ', c.At.Skip(j).Take(k - j).Select(text.Word)), out _)) (value, first) = (text.Raw(c.At[j], c.At[k - 1]), j);
                    else if (value is not null) break;
                if (value is null) continue;
            }
            // «مبلغ قسط بیش از ۳۰ درصد حقوق»: a share of something else is no number to compare with, but a question
            if ((ComposerText.Words(value).Contains("درصد") || to < c.At.Count && text.Word(c.At[to]) == "درصد") && Math.Max(to, c.At.Skip(from).ToList().FindIndex(i => text.Word(i) == "درصد") + from + 1) is var share && share < c.At.Count && text.Word(c.At[share]) is { Length: > 2 } of0
                && !Lexicon.Finite.Contains(of0) && !Lexicon.Continuous.Contains(of0) && !text.Tokens[c.At[share]].Comma && of0 is not ("بیشتر" or "کمتر" or "بالاتر" or "افزایش" or "کاهش" or "باشد" or "تخفیف" or "بود" or "رشد" or "را" or "یا")) return [];
            var before = c.At.Skip(past).Take(Math.Max(0, first - past)).ToList();
            while (past == 0 && before.Count > 0 && text.Starts(before[0], Lexicon.Next) is > 0 and var opens) before.RemoveRange(0, Math.Min(opens, before.Count));
            // («در کلاس مبتدی، بین ۵۰ تا ۸۰ در متوسط و بالای ۸۰ در پیشرفته»: ways of a list, no information they are compared with)
            if (!c.IsCondition && found.Count == 0 && before.Count > 1 && text.Word(before[0]) is "در" or "به" or "با" && (text.Tokens[c.At[k]].Comma || before.Skip(1).Any(i => text.Tokens[i].Comma && !text.Tokens[i].InParens))) return [];
            var after = c.At.Skip(to).Take(3).Concat(c.At.Skip(from).Take(to - from)).ToList();
            var money = c.At.Skip(from).Take(to - from + 1).Any(i => Money.Contains(text.Word(i))) || ComposerText.Words(value).Any(Money.Contains);
            var field = found.Count > 0 && before.All(i => Noise.Contains(text.Word(i))) ? found[^1].Field
                // («قیمت پایه زیر ۱۰۰ میلیون … ۱۰۰ میلیون و بالاتر …»: the same amount, of the same thing)
                : first < k && before.All(i => Noise.Contains(text.Word(i))) && text.Clauses.Where(x => x.Index < c.Index && x.Index >= c.Index - 8 && x.Part == c.Part).Reverse().SelectMany(x => Comparisons(text, x, labels, said)).FirstOrDefault(x => x.Field is { Length: > 0 } && PersianAmount.TryParse(x.Value, out var its) && PersianAmount.TryParse(value, out var mine) && its.Value == mine.Value) is { } same ? same.Field
                : LabelFor(text, before, after, labels, money);
            // «مرخصی‌های بیش از یک هفته» where «تعداد روز» was entered: in what it is counted in
            if (field is null && !money) (field, value) = Counted(text, labels, value);
            // «… بیشتر از یک ماه باشد …، اگر بیشتر از ۱۰ روز باشد …»: the length of time just compared, or the only one entered
            if (field is null && !money && before.All(i => Noise.Contains(text.Word(i))) && TimeMeasure.Of(value) is not null)
                field = (c.IsCondition ? text.Clauses.Where(x => x.IsCondition && x.Index < c.Index && x.Index >= c.Index - 8 && x.Part == c.Part) : []).Reverse().SelectMany(x => Comparisons(text, x, labels, said)).FirstOrDefault(x => x.Field is { Length: > 0 } && TimeMeasure.Of(x.Value) is not null)?.Field
                    ?? (labels.Where(l => ComposerText.Words(l.Label) is ["مدت", ..] or ["طول", ..]).ToList() is [var lasts] ? lasts.Label : null)
                    // («تعداد روز مرخصی»، «ساعات اضافه‌کار»: the one counted in it)
                    ?? (labels.Where(l => Counting(l, ComposerText.Words(value).Append(to < c.At.Count ? text.Word(c.At[to]) : "").LastOrDefault(w => TimeMeasure.Of(w) is not null))).ToList() is [var many] ? many.Label : null);
            // «اگر امتیاز کمتر از ۵۰۰ باشد …. اگر بین ۵۰۰ و ۷۰۰ باشد …»: what was just compared
            if (field is null && c.IsCondition && before.All(i => Noise.Contains(text.Word(i))))
                field = text.Clauses.Where(x => x.IsCondition && x.Index < c.Index && x.Index >= c.Index - 8 && x.Part == c.Part).Reverse().SelectMany(x => Comparisons(text, x, labels, said)).FirstOrDefault(x => x.Field is { Length: > 0 } && TimeMeasure.Of(x.Value) is null == (TimeMeasure.Of(value) is null) && (money || !ComposerText.Words(x.Value).Any(Money.Contains)))?.Field;
            found.Add(new PlanCondition { Text = said, Field = field ?? Measured(Phrase(text, before) ?? Looked(text, c, money), [.. c.At.Skip(to).Take(1).Select(text.Word).Concat(ComposerText.Words(value))], money), Op = op, Value = value });
            past = to;
            k = Math.Max(k, to - 1);
        }
        // «… تا ۱۵۰ میلیون تومان باشد …، و اگر بیشتر باشد …»: the amount just compared
        if (found.Count == 0 && c.At.Count <= 6 && c.At.FindIndex(i => text.Word(i) is "بیشتر" or "بالاتر" or "کمتر" or "پایینتر") is >= 0 and var bare && !(bare + 1 < c.At.Count && text.Word(c.At[bare + 1]) == "از")
            && text.Clauses.LastOrDefault(x => x.Index < c.Index && (x.IsCondition || x.Inline) && x.Index >= c.Index - 6 && Comparisons(text, x, labels, said) is [{ Value: not null }] or [{ Value: not null }, { Value: not null }]) is { } before0
            // («بین ۵۰۰ و ۷۰۰ …، اگر بیشتر باشد …»: than the upper of the two)
            && Comparisons(text, before0, labels, said).OrderBy(x => PersianAmount.TryParse(x.Value, out var at) ? at.Value : 0).ToList() is var range && (text.Word(c.At[bare]) is "بیشتر" or "بالاتر" ? range[^1] : range[0]) is var other)
            found.Add(new PlanCondition { Text = said, Field = other.Field, Op = text.Word(c.At[bare]) is "بیشتر" or "بالاتر" ? (other.Op is ConditionOps.Lt ? ConditionOps.Gte : ConditionOps.Gt) : other.Op is ConditionOps.Gt ? ConditionOps.Lte : ConditionOps.Lt, Value = other.Value });
        return found;
    }

    private static readonly string[][] Above = Lexicon.Phrases("بیشتر از", "بالاتر از", "بزرگتر از", "بزرگ‌تر از", "زیادتر از", "فراتر از", "بیش از", "بالای", "بعد از", "پس از", "دیرتر از");
    private static readonly string[][] Below = Lexicon.Phrases("کمتر از", "پایین‌تر از", "پایینتر از", "کوچکتر از", "کوچک‌تر از", "زیر", "قبل از", "پیش از", "زودتر از");
    private static readonly string[][] Level = Lexicon.Phrases("برابر با", "برابر", "مساوی با", "مساوی", "معادل", "منطبق با", "مطابق با", "مطابق", "یکسان با", "هم‌اندازه");
    private static readonly HashSet<string> Over0 = Lexicon.Set("بیشتر بالاتر بزرگتر زیادتر فراتر بگذرد گذشت بگذره تجاوز عبور دیرتر بعد");
    private static readonly HashSet<string> Under0 = Lexicon.Set("کمتر پایینتر پایین‌تر کوچکتر زودتر قبل");
    private static readonly HashSet<string> Alike0 = Lexicon.Set("برابر مساوی یکی یکسان مطابق منطبق مطابقت تطابق همخوانی هم‌خوانی همخوان معادل");
    private static readonly HashSet<string> Unlike0 = Lexicon.Set("مغایر مغایرت متفاوت تفاوت اختلاف فرق نابرابر ناهمخوان ناهمخوانی");

    /// <summary>
    /// «اگر مبلغ درخواستی بیشتر از سقف مجاز بود»، «اگر مبلغ فاکتور با مبلغ سفارش برابر نبود»، «اگر تاریخ تحویل بعد از تاریخ قرارداد بود»: two pieces of information the text says are
    /// entered, both amounts, numbers or days, compared with one another.
    /// </summary>
    private static PlanCondition? Between(ProcessText text, Clause c, IReadOnlyList<SaidLabel> labels, string said, bool negative)
    {
        static string? Kind(SaidLabel l) => l.Options.Count > 0 || l.YesNo || l.Paper || l.Person ? null : l.Kind ?? LabelTypes.Of(l.Label) switch { "currency" => "currency", "date" => "date", { } t when LabelTypes.Counted(t) => "number", _ => null };
        // (every name the clause says whole, the longest at each place)
        var named = labels.DistinctBy(l => ComposerText.Norm(l.Label)).Where(l => Kind(l) is not null)
            .SelectMany(l => text.Find(l.Label).Where(p => c.At.Contains(p.From) && c.At.Contains(p.To)).Select(p => (Label: l, p.From, p.To)))
            .OrderByDescending(x => x.To - x.From).ThenBy(x => x.From).ToList();
        for (var i = 0; i < named.Count; i++) named.RemoveAll(x => !ReferenceEquals(x.Label, named[i].Label) && x.From >= named[i].From && x.To <= named[i].To);
        foreach (var other in named.OrderByDescending(x => x.From))
        {
            var at = c.At.IndexOf(other.From);
            var past = c.At.IndexOf(other.To) + 1;
            if (at < 2) continue;
            string? op = null;
            var before = at;
            for (var k = Math.Max(0, at - 3); k < at && op is null; k++)
            {
                var (sign, length) = text.Starts(c.At[k], Above) is > 0 and var above ? (ConditionOps.Gt, above) : text.Starts(c.At[k], Below) is > 0 and var below ? (ConditionOps.Lt, below) : text.Starts(c.At[k], Level) is > 0 and var level ? (ConditionOps.Eq, level) : (null, 0);
                if (sign is not null && k + length == at) (op, before) = (sign, k);
            }
            // «از سقف بیشتر بود»، «از سقف بگذرد»، «با مبلغ سفارش برابر نبود»، «و مبلغ سفارش یکی نبود»
            var after = c.At.Skip(past).Take(3).Select(text.Word).ToList();
            if (op is null && text.Word(c.At[at - 1]) == "از") (op, before) = (after.Any(Over0.Contains) ? ConditionOps.Gt : after.Any(Under0.Contains) ? ConditionOps.Lt : null, at - 1);
            if (op is null && text.Word(c.At[at - 1]) is "با" or "و") (op, before) = (after.Any(Unlike0.Contains) ? ConditionOps.Neq : after.Any(Alike0.Contains) ? ConditionOps.Eq : null, at - 1);
            if (op is null) continue;
            var words = c.At.Take(before).ToList();
            if (words.Count == 0) continue;
            var kind = Kind(other.Label);
            var first = named.Where(x => x.To < c.At[before] && Kind(x.Label) == kind && !PlanParser.SameLabel(x.Label.Label, other.Label.Label)).Select(x => x.Label.Label).FirstOrDefault()
                // («اگر مبلغ بیشتر از سقف مجاز بود» where «مبلغ درخواستی» was entered)
                ?? (kind == "date" ? null : LabelFor(text, words, [], [.. labels.Where(l => Kind(l) == kind && !PlanParser.SameLabel(l.Label, other.Label.Label))], kind == "currency"));
            if (first is null) continue;
            var condition = new PlanCondition { Text = said, Field = first, Op = op, Value = $"[{other.Label.Label}]" };
            return negative ? Not(condition) : condition;
        }
        return null;
    }

    /// <summary>Information that says how many of a unit of time: «تعداد روز مرخصی»، «میزان ساعت»، «ساعات اضافه‌کار»، but not «ساعت شروع».</summary>
    private static bool Counting(SaidLabel l, string? unit)
    {
        if (unit is null || l.Options.Count > 0 || l.YesNo || LabelTypes.Of(l.Label) is "date" or "datetime" or "time") return false;
        var words = ComposerText.Words(l.Label).Select(Lexicon.Read).ToArray();
        bool Unit(string w) => w == unit || Lexicon.Singular(w) == unit || unit == "ساعت" && w == "ساعات" || unit == "روز" && w == "ایام";
        return words.Length > 1 && (words[0] is "تعداد" or "میزان" or "مقدار" or "جمع" or "مجموع" or "کل" && words.Skip(1).Any(Unit) || Unit(words[0]) && words[0] != unit);
    }

    /// <summary>Weeks where days are entered, years where months are: the number in the unit of the one information counted so.</summary>
    private static (string? Field, string Value) Counted(ProcessText text, IReadOnlyList<SaidLabel> labels, string value)
    {
        var words = ComposerText.Words(value);
        foreach (var (whole, part, n) in new[] { ("هفته", "روز", 7), ("سال", "ماه", 12), ("روز", "ساعت", 24) })
        {
            if (words.Length < 2 || words[^1] != whole || !PersianAmount.TryParse(string.Join(' ', words[..^1]), out var said)) continue;
            bool Counts(SaidLabel l, string unit) => l.Unit == unit || ComposerText.Words(l.Label) is { Length: > 1 } w && w.Contains(unit) && w[0] is "تعداد" or "مدت" or "میزان";
            if (labels.Any(l => Counts(l, whole)) || labels.Where(l => Counts(l, part)).ToList() is not [var one]) continue;
            return (one.Label, PersianText.ToPersianDigits((said.Value * n).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)) + " " + part);
        }
        return (null, value);
    }

    /// <summary>The label a comparison is about: by the words before it, else by the unit after its number, else the only
    /// amount entered so far.</summary>
    private static string? LabelFor(ProcessText text, List<int> before, List<int> after, IReadOnlyList<SaidLabel> labels, bool money)
    {
        double Score(SaidLabel l, List<int> at)
        {
            var telling = ComposerText.Words(l.Was ?? l.Label).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w)).ToList();
            if (telling.Count == 0) return 0;
            var have = at.Select(text.Word).Where(w => !Noise.Contains(w)).ToList();
            return (double)telling.Count(w => have.Any(h => ProcessText.SameWord(h, w))) / telling.Count;
        }
        // («اصلاح اسناد بالاتر از ۵۰ میلیون تومان» is not about «شرح اصلاح»; «بیش از ۲۰ درصد» about what is said in percent)
        // («وام‌های بیش از ۳۶ قسط»: no amount of money)
        var counts = !money && after.Any(i => Lexicon.Counted.Contains(text.Word(i)));
        // («اگر مرخصی بیشتر از ۵ روز باشد» is about neither «دلیل مرخصی» nor «تاریخ پایان مرخصی»)
        // («تعداد روزها» is not «روزهای مورد نظر»: how many, not which)
        var many = before.Any(i => text.Word(i) == "تعداد");
        // («اگر ساعت بیشتر از ۴ بود» is how long, not «ساعت پایان»)
        bool Fits(SaidLabel l) => l.Options.Count == 0 && !l.YesNo && !l.Paper && (LabelTypes.Of(l.Label) != "time" || after.Any(i => text.Raw(i, i).Contains(':'))) && !(LabelTypes.Of(l.Label) is "textarea" or "file" or "files" or "image" && ComposerText.Words(l.Label)[0] is not "مشخصات") && !(many && LabelTypes.Of(l.Label) is null or "text" or "textarea") && !(counts && LabelTypes.Of(l.Label) == "currency") && !(money && ComposerText.Words(l.Label)[0] is "تعداد" or "مدت" or "زمان" or "ساعت" or "طول" or "سابقه" or "سن" or "درصد" or "امتیاز" or "نمره" or "رتبه" or "سطح" or "اولویت" or "ظرفیت")
            && !((money || counts) && (LabelTypes.Of(l.Label) is "textarea" or "date" or "datetime" or "file" or "files" or "nationalCode" or "mobile" or "phone" or "orgUnit" or "email" || ComposerText.Words(l.Label)[0] is "شماره" or "کد" or "شناسه" or "نام" or "عنوان" or "موضوع" or "سریال" or "دلیل" or "علت" or "نوع" or "محل" or "نشانی" or "ادرس" or "وضعیت"));
        // («بیش از پانصد هزار یورو» beside «مبلغ اعتبار» and «معادل یورویی»: what is said in that money; an amount in rials is not compared with what is in another)
        if (money)
        {
            var coin = after.Select(text.Word).FirstOrDefault(LabelReader.Currencies.Contains);
            if (coin is not null && labels.Where(l => Fits(l) && LabelTypes.In(l, coin)).ToList() is { Count: > 0 } such) return such.OrderByDescending(l => Score(l, before)).First().Label;
            if (coin is null && labels.Any(l => Fits(l) && LabelTypes.Amount(l.Label) && !LabelTypes.In(l, null))) labels = [.. labels.Where(l => !LabelTypes.In(l, null))];
        }
        // («جمع هزینه‌ها» is no «مبلغ هر هزینه»: a total is information of its own)
        if (before.Any(i => text.Word(i) is "جمع" or "مجموع" or "سرجمع") && !labels.Any(l => Fits(l) && ComposerText.Words(l.Label).Any(w => w is "جمع" or "مجموع" or "سرجمع" or "کل"))) return null;
        // («اگر میانگین نمره کمتر از ۳ شد»: none of the marks themselves)
        if (before.FirstOrDefault(i => text.Word(i) is "اختلاف" or "تفاوت" or "تفاضل" or "میانگین" or "معدل", -1) is >= 0 and var apart
            // («هر کدام نمره می‌دهند. اگر میانگین نمره بالای ۷۰ بود»: of the one mark there is)
            && !(text.Word(apart) is "میانگین" or "معدل" && labels.Any(l => ComposerText.Words(l.Label) is [var mark] && before.Contains(apart + 1) && ProcessText.SameWord(Lexicon.Read(mark), text.Word(apart + 1)))) && !labels.Any(l => Fits(l) && ComposerText.Words(l.Label).Contains(text.Word(apart)))) return null;
        if (!money && labels.Where(l => l.Unit is { } u && after.Any(i => ProcessText.SameWord(text.Word(i), u))).ToList() is { Count: > 0 } measured && (measured.Count == 1 || before.All(i => Noise.Contains(text.Word(i))))) return measured[^1].Label;
        // «مبلغ درخواست» beside «مبلغ مصوب»: the one said by its whole name
        if (labels.Where(l => Fits(l) && text.Find(l.Was ?? l.Label).Any(p => before.Contains(p.From) && before.Contains(p.To))).OrderByDescending(l => ComposerText.Words(l.Label).Length).FirstOrDefault() is { } named) return named.Label;
        // («مأموریت‌های بیشتر از ۳ روز» is not «هدف مأموریت»: what a label is about, or a measure, must be said)
        bool Head(SaidLabel l) => money || !counts || ComposerText.Words(l.Was ?? l.Label).Select(Lexicon.Read).FirstOrDefault(w => !Lexicon.Filler.Contains(w)) is { } head && (before.Any(i => ProcessText.SameWord(text.Word(i), head)) || Measures.Contains(head) || head is "تعداد" or "روز" or "روزهای" or "ساعت" or "ساعات" or "ماه" or "سال" or "تاریخ" || l.Unit is not null || LabelTypes.Of(l.Label) is "number" or "percent");
        var best = labels.Select((l, i) => (l, i, s: Fits(l) && Head(l) ? Score(l, before) : 0)).Where(x => x.s > 0).OrderByDescending(x => x.s).ThenByDescending(x => money && LabelTypes.Amount(x.l.Label)).ThenByDescending(x => x.i).FirstOrDefault();
        var unit = labels.Select((l, i) => (l, i, s: Fits(l) ? Score(l, after) : 0)).Where(x => x.s >= 0.5).OrderByDescending(x => x.s).ThenByDescending(x => x.i).FirstOrDefault();
        // «بیشتر از ۲۰۰ مهمان»: what is counted, right after the number
        if (!money && after.SkipWhile(i => text.Tokens[i].Number || PersianAmount.TryParse(text.Word(i), out _) || text.Word(i) == "از").FirstOrDefault(-1) is >= 0 and var counted && text.Word(counted).Length > 2 && labels.LastOrDefault(l => Fits(l) && ComposerText.Words(l.Was ?? l.Label) is { Length: >= 2 } w && w[0] is "تعداد" or "میزان" or "مقدار" && w.Skip(1).Any(x => ProcessText.SameWord(x, text.Word(counted)))) is { } of) return of.Label;
        // «تغییرات بالای ۳۰ نفر روز»: its unit names it better than «تغییر» does
        if (unit.l is not null && !money && (best.l is null || unit.s > best.s)) return unit.l.Label;
        if (best.l is not null && (best.s >= 0.5 || labels.Count(l => Score(l, before) > 0) == 1)) return best.l.Label;
        // «تا ۲۰ درصد رئیس شعبه، تا ۵۰ درصد مدیر منطقه»: of the one share there is («درصد بخشودگی پیشنهادی»)
        if (!money && after.Any(i => text.Word(i) == "درصد") && before.All(i => Noise.Contains(text.Word(i)) || Lexicon.Finite.Contains(text.Word(i)) || text.Word(i) == "درصد") && labels.Where(l => Fits(l) && (LabelTypes.Of(l.Label) == "percent" || l.Unit == "درصد")).ToList() is [var share]) return share.Label;
        if (!money) return null;
        // «تا پنجاه میلیون تومان را مدیر مالی …» without a word about which amount: the last one entered
        // («سه استعلام قیمت پیوست می‌کند. اگر مبلغ …»: a paper is no amount)
        var amounts = labels.Where(l => !l.Paper && LabelTypes.Amount(l.Label)).ToList();
        // («مبلغ سپرده = مبلغ ضمانت‌نامه × درصد سپرده»: a share of what is asked for, not that itself)
        if (amounts.Where(l => l.Formula is null || WorkedOut.Total(l.Label)).ToList() is { Count: > 0 } asked0) amounts = asked0;
        // («مبلغ وام» rather than «مانده بدهی»: the amount that is asked for)
        if (amounts.Count > 1 && amounts.Where(l => ComposerText.Words(l.Label)[0] == "مبلغ").ToList() is [var asked] && before.All(i => Noise.Contains(text.Word(i)) || Lexicon.Finite.Contains(text.Word(i)))) return asked.Label;
        return amounts.Count == 1 || before.All(i => Noise.Contains(text.Word(i)) || Lexicon.Finite.Contains(text.Word(i))) ? amounts.LastOrDefault()?.Label : null;
    }

    /// <summary>«سابقه کار را بررسی می‌کند و اگر کمتر از ۲ سال بود …»: what was looked at right before it.</summary>
    private static string? Looked(ProcessText text, Clause c, bool money)
    {
        if (!c.IsCondition || text.Clauses.LastOrDefault(x => x.Index < c.Index && x.Sentence == c.Sentence && x.HasVerb) is not { } x0 || x0.At.FindLastIndex(i => text.Word(i) == "را") is not (> 0 and var ra)) return null;
        var from = ra;
        while (from > 0 && ra - from < 4 && !text.Tokens[x0.At[from]].Comma && text.Word(x0.At[from - 1]) is not ("و" or "به" or "از" or "در" or "با" or "باید" or "سپس" or "بعد")) from--;
        // (the words of who looks at it stand before it)
        for (var k = from; k < ra; k++)
            if (ComposerText.Words(text.Raw(x0.At[k], x0.At[ra - 1])) is { Length: > 0 and <= 3 } w && (money ? LabelTypes.Amount(string.Join(' ', w)) : Measures.Contains(w[0]) || w[0] is "تعداد" or "مدت")) return text.Raw(x0.At[k], x0.At[ra - 1]);
        return null;
    }

    /// <summary>What a number measures that nothing in the text is named for: «اگر بیشتر از ۵ روز باشد» → «تعداد روز»، «اگر مرخصی بیشتر از ۵ روز باشد» →
    /// «تعداد روز مرخصی»، «اگر خرید بیشتر از ۵۰ میلیون تومان باشد» → «مبلغ خرید».</summary>
    private static string? Measured(string? phrase, string[] number, bool money)
    {
        var unit = money ? null : number.FirstOrDefault(Lexicon.Counted.Contains);
        if (!money && phrase is not null && unit is null or "ساعت" && ComposerText.Words(phrase) is ["ساعت" or "ساعات" or "ساعتها"]) return "تعداد ساعت";
        if (phrase is null) return money ? "مبلغ" : unit switch { null => null, "درصد" => "درصد", "نفر" => "تعداد نفرات", _ => "تعداد " + unit };
        var words = ComposerText.Words(phrase);
        // («کاهش قیمت بیش از ۱۰ درصد»: by how much, in hundredths — no amount of money)
        if (unit == "درصد" && words.Length is > 1 and <= 4 && Lexicon.Read(words[0]) is "افزایش" or "کاهش" or "رشد" or "تغییر" or "تفاوت" or "اختلاف" or "نوسان") return "درصد " + phrase;
        if (!money && unit is null || words.Length > 3 || Measures.Contains(words[0]) || LabelTypes.Of(phrase) is "number" or "currency" or "percent" or "date" or "datetime") return phrase;
        var one = Many().Replace(phrase, "");
        return money ? "مبلغ " + one : unit switch { "درصد" => "درصد " + one, _ when TimeMeasure.Of(unit) is not null => $"تعداد {unit} {one}", _ => "تعداد " + phrase };
    }

    private static readonly HashSet<string> Measures = Lexicon.Set("مدت طول میزان مقدار سن سابقه سنوات فاصله زمان درصد سهم نرخ سود معدل حجم وزن متراژ مساحت حقوق درامد گردش تاخیر دیرکرد فروش سرمایه بدهی موجودی کسری مازاد مغایرت خسارت ضرر زیان تخفیف جریمه سقف جمع مجموع");
    [GeneratedRegex(@"[\s\u200c]?(?:ها|های|هایی)$", RegexOptions.None, ReadingTime.PatternMs)] private static partial Regex Many();

    /// <summary>The words before a comparison, as a label («اگر برآورد قیمت» → «برآورد قیمت»).</summary>
    private static string? Phrase(ProcessText text, List<int> at)
    {
        // («مدیر مالی: تأیید برای مبالغ بیشتر از ۵۰ میلیون تومان»: who it is and that they approve are no name of the amount)
        var kept = at.Skip(Math.Max(0, at.FindLastIndex(i => text.Tokens[i].Colon))).SkipWhile(i => Noise.Contains(text.Word(i))).ToList();
        while (kept.Count > 0 && Noise.Contains(text.Word(kept[^1]))) kept.RemoveAt(kept.Count - 1);
        return kept.Count is 0 or > 6 || kept.All(i => Lexicon.Approve.Contains(text.Word(i)) || Lexicon.Review.Contains(text.Word(i))) ? null : text.Raw(kept);
    }

    // ------------------------------------------------------------------ choices and yes/no

    private static PlanCondition? Choice(ProcessText text, Clause c, IReadOnlyList<SaidLabel> labels, string said, bool negative)
    {
        (SaidLabel Label, List<string> Options, double Named)? best = null;
        for (var i = 0; i < labels.Count; i++)
        {
            var l = labels[i];
            if (l.Options.Count < 2) continue;
            // the label's own words are not its choice («نوع مغایرت» holds none of «کسری، اضافه»)
            var named = text.Find(l.Label).Where(p => c.At.Contains(p.From)).ToList();
            var own = ComposerText.Words(l.Label).Select(Lexicon.Read).ToHashSet(StringComparer.Ordinal);
            var hits = l.Options.Where(o => text.Find(o).Any(p => c.At.Contains(p.From) && !named.Any(n => p.From >= n.From && p.To <= n.To) && !(p.From == p.To && own.Contains(text.Word(p.From)) && ComposerText.Norm(o) != text.Word(p.From)))).ToList();
            // «وثیقه بیشتر» holds «بیشتر»: the longest choice only
            // («انسداد و رفع انسداد»: both, each in words of its own)
            hits = hits.Where(o => !hits.Any(other => other != o && ComposerText.ContainsWords(other, o)) || text.Find(o).Any(p => c.At.Contains(p.From) && !named.Any(n => p.From >= n.From && p.To <= n.To) && !hits.Where(other => other != o && ComposerText.ContainsWords(other, o)).SelectMany(other => text.Find(other)).Any(x => p.From >= x.From && p.To <= x.To))).ToList();
            // («اگر کالا موجود بود» where «کالا» is a kind too: it is said how the thing is, not which)
            if (!named.Any()) hits = hits.Where(o => !text.Find(o).Where(p => c.At.Contains(p.From)).All(p => c.At.Contains(p.To + 1) && (text.Word(p.To + 1) is "موجود" or "ناموجود" || Lexicon.State(text.Word(p.To + 1))) && !l.Options.Any(x => x != o && ComposerText.Words(x).Select(Lexicon.Read).Contains(text.Word(p.To + 1))))).ToList();
            // («در کلاس مبتدی، بین ۵۰ تا ۸۰ در متوسط و بالای ۸۰ در پیشرفته»: every one of them is no condition)
            if (hits.Count == 0 || hits.Count > 2 && hits.Count == l.Options.Count && !named.Any()) continue;
            var score = text.Covers(l.Label, c.At) + i * 0.001;
            if (best is null || score > best.Value.Named) best = (l, hits, score);
        }
        if (best is null && Reworded(text, c, labels, said) is { } reworded) return reworded;
        if (best is not { } b) return null;
        // «اگر رفع نشده بود»: the negative is the choice's own word, unless another one is said
        var chosen = b.Options.SelectMany(o => text.Find(o)).Where(p => c.At.Contains(p.From)).ToList();
        negative = c.At.Any(i => (Lexicon.Negative.Contains(text.Word(i)) || text.Word(i) == "عدم") && !chosen.Any(p => i >= p.From && i <= p.To));
        var contains = c.At.Any(i => text.Word(i) == "شامل");
        return b.Options.Count > 1
            ? new PlanCondition { Text = said, Field = b.Label.Label, Op = negative ? ConditionOps.Neq : ConditionOps.In, Values = b.Options }
            : new PlanCondition { Text = said, Field = b.Label.Label, Op = contains ? ConditionOps.Contains : negative ? ConditionOps.Neq : ConditionOps.Eq, Value = b.Options[0] };
    }

    /// <summary>«… بیشتر از یک میلیارد تومان یا موضوع قرارداد خارجی باشد»: what an information without choices is to say, beside a comparison.</summary>
    private static PlanCondition? Written(ProcessText text, Clause c, IReadOnlyList<SaidLabel> labels, string said, List<PlanCondition> numbers)
    {
        foreach (var l in labels.Where(l => l.Options.Count == 0 && !l.YesNo && numbers.All(n => !PlanParser.SameLabel(n.Field, l.Label))).Reverse())
            foreach (var (from, to) in text.Find(l.Label).Where(p => c.At.Contains(p.From) && c.At.Contains(p.To)))
            {
                var (first, last) = (c.At.IndexOf(from), c.At.IndexOf(to));
                if (first == 0 || text.Word(c.At[first - 1]) is not ("و" or "یا")) continue;
                var value = c.At.Skip(last + 1).TakeWhile(i => text.Word(i) is not ("و" or "یا" or "باشد" or "باشند" or "بود" or "است" or "باشه" or "هست")).ToList();
                if (value.Count is >= 1 and <= 3 && !value.Any(i => text.Tokens[i].Number || text.Tokens[i].InParens || Lexicon.Finite.Contains(text.Word(i)) || text.Word(i) is "از" or "در" or "به" or "بیش" or "را") && (last + 1 + value.Count == c.At.Count || text.Word(c.At[last + 1 + value.Count]) is not ("و" or "یا")))
                    return new PlanCondition { Text = said, Field = l.Label, Op = c.At.Skip(last).Any(i => Lexicon.Negative.Contains(text.Word(i))) ? ConditionOps.Neq : ConditionOps.Eq, Value = text.Raw(value) };
            }
        return null;
    }

    /// <summary>A choice said in other words: most of its telling words are in the clause, no other choice as many, and both say yes
    /// or both say no («احراز نشد» ↔ «احراز نشود»).</summary>
    private static PlanCondition? Reworded(ProcessText text, Clause c, IReadOnlyList<SaidLabel> labels, string said)
    {
        static string Form(string w) => w switch
        {
            "نشده" or "نشدن" or "نشود" or "نشدند" or "نگردد" or "نشه" => "نشد", "شده" or "شدن" or "شود" or "گردد" or "شدند" or "بشود" or "بشه" => "شد", "نیامده" or "نیاید" => "نیامد", "امده" or "بیاید" or "امدن" => "امد",
            "نداده" or "ندادن" => "نداد", "داده" or "دادن" => "داد", "نکرده" or "نکردن" or "نکند" => "نکرد", "کرده" or "کردن" => "کرد", _ => Lexicon.Singular(w),
        };
        var words = c.At.Select(i => Form(text.Word(i))).ToHashSet(StringComparer.Ordinal);
        var no = words.Any(w => w is "نشد" or "نیامد" or "نداد" or "نکرد" or "عدم" or "رد");
        (SaidLabel Label, string Option, double Share)? best = null;
        foreach (var l in labels.Where(l => l.Options.Count >= 2))
            foreach (var o in l.Options)
            {
                var option = ComposerText.Words(o).Select(w => Form(Lexicon.Read(w))).ToList();
                var telling = option.Where(w => w is not ("شد" or "نشد" or "است" or "از" or "به" or "و" or "را" or "در" or "دارد" or "عدم")).ToList();
                if (telling.Count == 0 || option.Any(w => w is "نشد" or "رد") != no && option.Any(w => w is "شد" or "نشد")) continue;
                // «رد شد» alone is an approval's «no»; with the label's own words it is that label's choice
                if (telling.All(w => Lexicon.Approve.Contains(w) || Lexicon.Refusal.Contains(w)) && !ComposerText.Words(l.Label).Select(Lexicon.Read).Any(w => !Lexicon.Filler.Contains(w) && !Lexicon.Data.Contains(w) && words.Any(x => ProcessText.SameWord(x, w)))) continue;
                // («تمدید» and «عدم تمدید» are two choices, each by all its words)
                if (option.Contains("عدم") != words.Contains("عدم") && l.Options.Any(x => ComposerText.Words(x).Select(Lexicon.Read).Contains("عدم"))) continue;
                // the label's own words around it count too («نتیجهٔ احراز اصالت: احراز شد»)
                var share = (double)telling.Count(w => words.Any(x => ProcessText.SameWord(x, w))) / telling.Count;
                if (share < 0.6 || telling.Count == 1 && option.Count == 1 && !l.Options.Any(x => ComposerText.Words(x).Select(Lexicon.Read).Contains("عدم"))) continue;
                if (best is null || share > best.Value.Share) best = (l, o, share);
            }
        // («اگر ارجاع شد» after «تصمیم (قبول، رد، ارجاع به کارشناس حقوقی)»: the one choice that begins so)
        if (best is null && c.At.Select(text.Word).Where(w => w.Length > 2 && !Noise.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Continuous.Contains(w)).ToList() is { Count: 1 or 2 } own && !own.Any(w => Lexicon.Approve.Contains(w) || Lexicon.Refusal.Contains(w))
            && labels.Where(l => l.Options.Count >= 2).SelectMany(l => l.Options.Select(o => (Label: l, Option: o, Words: ComposerText.Words(o).Select(Lexicon.Read).ToList()))).Where(x => x.Words.Count > own.Count && x.Words.Take(own.Count).Zip(own).All(p => ProcessText.SameWord(p.First, p.Second))).ToList() is [var begins])
            best = (begins.Label, begins.Option, 1);
        return best is { } b ? new PlanCondition { Text = said, Field = b.Label.Label, Op = c.At.Any(i => text.Word(i) == "عدم") && !ComposerText.Words(b.Option).Select(Lexicon.Read).Contains("عدم") ? ConditionOps.Neq : ConditionOps.Eq, Value = b.Option } : null;
    }

    private static PlanCondition? YesNo(ProcessText text, Clause c, IReadOnlyList<SaidLabel> labels, string said, bool negative)
    {
        var asked = labels.Where(l => l.YesNo).ToList();
        if (asked.Count == 0) return null;
        // «یک تیک «موجودی کافی است». اگر این تیک نخورده بود …؛ اگر خورده بود …»
        if (c.At.All(i => text.Word(i) is "تیک" or "خورده" or "نخورده" or "خورد" or "نخورد" or "زده" or "نزده" or "زد" or "نزد" or "این" or "ان" or "گزینه" or "را" or "اگر" or "چنانچه" or "بود" or "نبود" or "باشد" or "نباشد" or "شد" or "نشد" or "شده" or "نشده" or "بخورد" or "در" or "صورت" or "که" or "و" or "ولی" or "اما")
            && c.At.Any(i => text.Word(i) is "تیک" or "خورده" or "نخورده" or "خورد" or "نخورد") && asked[^1].From < c.At[0]) return new PlanCondition { Text = said, Field = asked[^1].Label, Op = c.At.Any(i => text.Word(i) is "نخورده" or "نخورد" or "نزده" or "نزد" or "نبود" or "نباشد" or "نشد" or "نشده") ? ConditionOps.IsFalse : ConditionOps.IsTrue };
        // «نظر می‌دهد که خسارت قابل پرداخت است یا خیر. در صورت مثبت بودن نظر …؛ اگر نظر منفی بود …»: the last question somebody answered
        if (c.At.FindIndex(i => text.Word(i) is "مثبت" or "منفی") is >= 0 and var sign && c.At.All(i => text.Word(i) is "مثبت" or "منفی" or "نظر" or "نتیجه" or "پاسخ" or "جواب" or "بررسی" or "کارشناسی" or "بودن" or "در" or "صورت" or "اگر" or "چنانچه" or "که" or "و" or "ولی" or "اما" or "این" or "ان" or "او" || Lexicon.Finite.Contains(text.Word(i)) || Lexicon.Negative.Contains(text.Word(i)))
            && !asked.Any(l => ComposerText.Words(l.Label).Any(w => w is "مثبت" or "منفی")) && asked[^1].From < c.At[0]) return new PlanCondition { Text = said, Field = asked[^1].Label, Op = text.Word(c.At[sign]) == "مثبت" ^ negative ? ConditionOps.IsTrue : ConditionOps.IsFalse };
        // «اگر معیوب بود» after «سالم است یا نه»: the question said no to by the word that denies it
        var own0 = c.At.Select(text.Word).Where(w => w.Length > 1 && !Noise.Contains(w) && !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Continuous.Contains(w) && !Lexicon.Done.Contains(w)).ToList();
        // «اگر بدهی داشت» after «بدهی صفر است»: there is some
        if (!negative && c.At.Any(i => text.Word(i) is "داشت" or "دارد" or "داشتن" or "داره" or "مانده") && asked.LastOrDefault(l => ComposerText.Words(l.Label) is var zero && zero.Contains("صفر") && own0.Count > 0 && own0.All(w => zero.Any(x => ProcessText.SameWord(Lexicon.Read(x), w)))) is { } none)
            return new PlanCondition { Text = said, Field = none.Label, Op = ConditionOps.IsFalse };
        if (own0.Count is >= 1 and <= 6)
            foreach (var l in asked.AsEnumerable().Reverse())
            {
                var its = ComposerText.Words(l.Label).Select(Lexicon.Read).ToList();
                if (own0.Where(w => !its.Any(x => ProcessText.SameWord(x, w))).ToList() is not [var no0] || !its.Any(x => Lexicon.Deny(x, no0) && !own0.Contains(x))) continue;
                return new PlanCondition { Text = said, Field = l.Label, Op = negative ? ConditionOps.IsTrue : ConditionOps.IsFalse };
            }
        // («نوع درخواست عادی» is not what «نوع درخواست فوری است» asks: each says something the other does not)
        bool Another(SaidLabel l)
        {
            var its = ComposerText.Words(l.Label).Select(Lexicon.Read).ToList();
            var own = c.At.Select(text.Word).Where(w => w.Length > 2 && !Noise.Contains(w) && !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Continuous.Contains(w) && !Lexicon.Done.Contains(w) && !Lexicon.Negative.Contains(w)).ToList();
            return own.Any(w => !its.Any(x => Alike(x, w) || w[0] == 'ن' && w[1..] == x)) && its.Where(w => w.Length > 2 && !Noise.Contains(w) && !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Done.Contains(w)).Any(x => !own.Any(w => Alike(x, w)));
        }
        var best = asked.Select((l, i) => (l, i, s: Share(text, l.Label, c))).Where(x => x.s >= 0.6 && (x.s >= 0.99 || !Another(x.l))).OrderByDescending(x => x.s).ThenByDescending(x => x.i).FirstOrDefault();
        // «نرسیده» for «رسیده است»: the question's own word, said no to
        var asks = asked.SelectMany(l => ComposerText.Words(l.Label)).ToHashSet(StringComparer.Ordinal);
        var telling = c.At.Select(text.Word).Select(w => w.Length > 4 && w.StartsWith("نیا", StringComparison.Ordinal) && asks.Contains("ا" + w[3..]) ? "ا" + w[3..] : w.Length > 4 && w[0] == 'ن' && asks.Contains(w[1..]) ? w[1..] : w == "جا" && asks.Contains("جای") ? "جای" : w).Where(w => !Noise.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Continuous.Contains(w)).ToList();
        if (c.At.Select(text.Word).Any(w => w.Length > 4 && (w[0] == 'ن' && asks.Contains(w[1..]) || w.StartsWith("نیا", StringComparison.Ordinal) && asks.Contains("ا" + w[3..])))) negative = true;
        // «اگه داشت …، اگه نداشت …» after «چک برگشتی داره یا نه»
        if (best.l is null && telling.Count == 0) best = (asked[^1], 0, 1);
        // «در صورت احراز تقلب» for «محرز بودن تقلب»: the one question about it
        // («سند محرمانه بود» is not what «سندی کم است» asks)
        if (best.l is null && telling.Count is 1 or 2 && asked.Where(l => ComposerText.Words(l.Label).Any(w => w.Length > 2 && telling.Any(t => ProcessText.SameWord(t, w)))).ToList() is [var one]
            && !telling.Any(t => (Lexicon.Marked.Contains(t) || Lexicon.Flaws.Contains(t)) && !ComposerText.Words(one.Label).Any(w => ProcessText.SameWord(t, w)))) best = (one, 0, 1);
        // «چنانچه این مهلت به پایان نرسیده باشد» after «که مهلت قانونی نگهداری دفاتر به پایان رسیده است یا خیر»: all it says is asked there
        // («اگر کارمند ساعت کاهش‌یافته بخواهد» after «تمایل به ساعت کاری کاهش‌یافته»: whose it is goes without saying)
        var about = telling.Where(w => w is not ("کارمند" or "مشتری" or "متقاضی" or "همکار" or "او" or "وی")).ToList();
        if (best.l is null && about.Count >= 2 && asked.Where(l => ComposerText.Words(l.Label) is var its && about.All(t => its.Any(w => ProcessText.SameWord(t, w)))).ToList() is [var whole]) best = (whole, 0, 1);
        return best.l is null ? null : new PlanCondition { Text = said, Field = best.l.Label, Op = negative ? ConditionOps.IsFalse : ConditionOps.IsTrue };
    }

    /// <summary>How much of a question's telling words (no verbs, no «انجام/کار») a clause says.</summary>
    private static double Share(ProcessText text, string label, Clause c)
    {
        var telling = ComposerText.Words(label).Select(Lexicon.Read).Where(w => !Lexicon.Filler.Contains(w) && !Lexicon.Finite.Contains(w) && !Lexicon.Done.Contains(w) && w is not ("انجام" or "کار")).Distinct().ToList();
        return telling.Count == 0 ? 0 : (double)telling.Count(w => c.At.Any(i => Alike(text.Word(i), w))) / telling.Count;
    }

    /// <summary>One word, or one state as a noun and as a quality («در صورت امکان تعمیر» asks what «تعمیر ممکن است» answered).</summary>
    private static bool Alike(string a, string b) => ProcessText.SameWord(a, b) || Lexicon.SameState(a, b);

    private static IEnumerable<List<int>> Runs(List<int> at)
    {
        var run = new List<int>();
        foreach (var i in at)
        {
            if (run.Count > 0 && i != run[^1] + 1) { yield return run; run = []; }
            run.Add(i);
        }
        if (run.Count > 0) yield return run;
    }

    /// <summary>«اگر لازم باشد شکایت تنظیم می‌کند» asks «نیاز به تنظیم شکایت»: what for is said after it.</summary>
    private static string? Wanted(ProcessText text, Clause c)
    {
        var words = c.At.Select(text.Word).Where(w => w is not ("اگر" or "چنانچه" or "هم" or "و" or "ولی" or "اما") && !Lexicon.Finite.Contains(w)).ToList();
        if (words is not ([var one]) || one is not ("لازم" or "نیاز" or "ضروری" or "صلاح") || text.Clauses.FirstOrDefault(x => x.Under == c && x.HasVerb) is not { } then) return null;
        var does = then.At.FindLastIndex(i => Lexicon.Work.Contains(text.Word(i)) || Lexicon.WorkToo.Contains(text.Word(i)) || Lexicon.Approve.Contains(text.Word(i)));
        if (does < 0) return null;
        // («شکایت | تنظیم»، «قرارداد را | اصلاح»: the word or two before it, no one's name)
        var before = then.At.Take(does).Where(i => text.Word(i) != "را").Reverse().TakeWhile(i => text.Word(i) is not ("و" or "به" or "از" or "در" or "با" or "که" or "باید" or "هم") && !text.Tokens[i].Comma && !Lexicon.Jobs.Contains(text.Word(i)) && Lexicon.Things.Contains(text.Word(i))).Take(2).Reverse().ToList();
        return $"نیاز به {text.Raw(then.At[does], then.At[does])}" + (before.Count == 0 ? "" : " " + text.Raw(before));
    }

    /// <summary>What the condition says, as a yes/no someone enters: «اگر چک تسویه نشده بود» → «چک تسویه شده».</summary>
    private static string Fact(ProcessText text, Clause c)
    {
        var at = c.At.SkipWhile(i => text.Word(i) is "اگر" or "چنانچه" or "ولی" or "اما" or "و" or "یا" or "فقط" or "تنها" or "که" or "صورتی" or "صورت" or "هرگاه" or "مگر" or "اینکه" or "این" or "هنوز" or "وقتی" || (text.Word(i) == "در" && text.Word(i + 1) is "صورت" or "صورتی")).ToList();
        var last = text.Word(at.Count > 0 ? at[^1] : -1);
        // «وام هنوز تسویه نشده بود» asks «وام تسویه شده است»
        while (at.Count > 2 && at.FindIndex(1, i => text.Word(i) is "هنوز" or "همچنان") is > 0 and var still && still < at.Count - 1) at = [.. at.Take(still), .. at.Skip(still + 1)];
        var state = false;
        while (at.Count > 1 && text.Word(at[^1]) is "بود" or "باشد" or "است" or "نبود" or "نباشد" or "نیست" or "باشه" or "نباشه" or "شد" or "شود" or "نشد" or "نشود") { state |= text.Word(at[^1]) is not ("شد" or "شود" or "نشد" or "نشود"); at.RemoveAt(at.Count - 1); }
        // (words taken out of the middle leave what stands around them)
        var raw = at.Count == 0 ? "" : string.Join(' ', Runs(at).Select(r => text.Raw(r)));
        // «مشتری از پاسخ راضی» → «رضایت مشتری از پاسخ»
        if (at.Count > 1 && text.Word(at[^1]) == "راضی") raw = "رضایت " + text.Raw(at.SkipLast(1).ToList());
        else if (state && (at.Count > 1 || at.Count == 1 && text.Word(at[0]) is var said0 && (Lexicon.State(said0) || said0.Length > 4 && said0.EndsWith('ی') || said0 is "موجود" or "معتبر" or "خالی" or "ازاد" or "فعال" or "سالم" or "ممکن" or "مجاز"))) raw += " است";
        // («اگر جا باشد»)
        else if (state && at.Count == 1 && text.Word(at[0]) is "جا" or "ظرفیت" or "فضا" or "موجودی" or "اعتبار" or "بودجه" or "سهمیه" or "وقت") raw += " هست";
        else if ((at.Count > 1 || at.Count == 1 && text.Word(at[0]) is "حل" or "رفع" or "تعمیر" or "پیدا" or "تکمیل" or "تسویه" or "انجام" or "نصب" or "پرداخت" or "واریز" or "وصول" or "برگردانده" or "تحویل" or "ارسال" or "دریافت" or "فرستاده") && last is "شد" or "نشد" or "شود" or "نشود") raw += " شد";
        // the fact in the affirmative, whatever the condition asks
        foreach (var (no, yes) in new[] { ("نداشته است", "دارد"), ("داشته است", "دارد"), ("نشده", "شده"), ("نکرده", "کرده"), ("نداده", "داده"), ("نرسیده", "رسیده"), ("نداشت", "دارد"), ("ندارد", "دارد"), ("نداره", "دارد"), ("نکرد", "کرد"), ("نداد", "داد"), ("نپذیرفت", "پذیرفت"), ("داشت", "دارد") })
            raw = Patterns.Replace(raw, $@"(?<!\p{{L}}){no}(?!\p{{L}})", yes);
        // («تجهیزات تا فردا برنگشت»: «برگشت»)
        if (at.Count > 0 && Lexicon.Came.TryGetValue(text.Word(at[^1]), out var came) && text.Raw(at[^1], at[^1]) is var not && raw.EndsWith(not, StringComparison.Ordinal))
            // («برگشت» alone is a noun: «برگشته است»)
            raw = at.Count == 1 ? (came is "آمد" or "رسید" or "خرید" or "فرستاد" or "برگرداند" ? came == "آمد" ? "آمده" : came + "ه" : came.EndsWith('ه') ? came : came + "ه") + " است" : raw[..^not.Length] + came;
        // «انبار قطعه را تحویل می‌دهد و اگر در انبار نبود …»: what was just spoken of
        if (at.Count > 1 && text.Word(at[0]) == "در" && state && text.Clauses.LastOrDefault(x => x.Index < c.Index && x.Sentence == c.Sentence && x.HasVerb) is { } before && before.At.FindIndex(i => text.Word(i) == "را") is > 0 and var ra
            && !Lexicon.Finite.Contains(text.Word(before.At[ra - 1])) && text.Word(before.At[ra - 1]) is not ("ان" or "این" or "انها" or "خود")) raw = text.Raw(before.At[ra - 1], before.At[ra - 1]) + " " + raw;
        return PlanParser.Short(raw, 80) ?? "نتیجهٔ بررسی";
    }
}
