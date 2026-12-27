using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Compile;

/// <summary>How what one condition lets through lies to what another does.</summary>
internal enum ConditionRelation
{
    /// <summary>Not about the same information, or nothing that can be compared.</summary>
    Unknown,
    /// <summary>Never both («بیشتر از ۵۰» and «تا ۵۰», two choices).</summary>
    Apart,
    /// <summary>All the first lets through the second does too («بیشتر از ۲۰۰» in «بیشتر از ۵۰»).</summary>
    Narrower,
    Wider,
    Same,
    /// <summary>Some of each («بیشتر از ۵۰» and «کمتر از ۱۰۰»).</summary>
    Across,
}

/// <summary>
/// Whether two conditions over the same information can hold for one case. A decision takes one way only: conditions that can
/// hold together are not its branches — the second would never happen — but conditions of steps one after another.
/// </summary>
internal static class ConditionRanges
{
    private readonly record struct Span(decimal Low, bool LowIn, decimal High, bool HighIn)
    {
        public bool Empty => Low > High || Low == High && !(LowIn && HighIn);
        public Span And(Span o)
        {
            var low = Low > o.Low ? (Low, LowIn) : Low < o.Low ? (o.Low, o.LowIn) : (Low, LowIn && o.LowIn);
            var high = High < o.High ? (High, HighIn) : High > o.High ? (o.High, o.HighIn) : (High, HighIn && o.HighIn);
            return new Span(low.Item1, low.Item2, high.Item1, high.Item2);
        }
    }

    public static ConditionRelation Of(PlanCondition a, PlanCondition b)
    {
        if (Field(a) is not { } f || Field(b) is not { } g || !PlanParser.SameLabel(f, g)) return ConditionRelation.Unknown;
        // («بیشتر از سقف»، «کمتر از سقف»: the same two compared)
        if (a.Against is not null || b.Against is not null)
            return a.Against is not { } u || b.Against is not { } v || !PlanParser.SameLabel(u, v) || Sides(a) is not (> 0 and var s) || Sides(b) is not (> 0 and var t) ? ConditionRelation.Unknown
                : s == t ? ConditionRelation.Same : (s & t) == 0 ? ConditionRelation.Apart : (s & t) == s ? ConditionRelation.Narrower : (s & t) == t ? ConditionRelation.Wider : ConditionRelation.Across;
        // an amount said without its currency is in the other's
        var toman = Tomans(a) ?? Tomans(b) ?? false;
        // («بیشتر از یک سال» lets through less than «بیشتر از شش ماه»; one said without its unit is in the other's)
        var unit = Time(a) ?? Time(b);
        if (Range(a, Tomans(a) ?? toman, unit) is { } x && Range(b, Tomans(b) ?? toman, unit) is { } y)
            // («تا ۲۰۰ میلیون» and «بین ۲۰۰ تا ۵۰۰ میلیون»: they meet at one value only, which is of the one told first)
            return x == y ? ConditionRelation.Same : x.And(y) is var both && (both.Empty || both.Low == both.High && x.Low != x.High && y.Low != y.High) ? ConditionRelation.Apart : both == x ? ConditionRelation.Narrower : both == y ? ConditionRelation.Wider : ConditionRelation.Across;
        if (Choices(a) is { } m && Choices(b) is { } n)
        {
            var common = m.Values.Intersect(n.Values).Count();
            return (m.But, n.But) switch
            {
                (false, false) => common == 0 ? ConditionRelation.Apart : m.Values.SetEquals(n.Values) ? ConditionRelation.Same : common == m.Values.Count ? ConditionRelation.Narrower : common == n.Values.Count ? ConditionRelation.Wider : ConditionRelation.Across,
                (false, true) => common == m.Values.Count ? ConditionRelation.Apart : common == 0 ? ConditionRelation.Narrower : ConditionRelation.Across,
                (true, false) => common == n.Values.Count ? ConditionRelation.Apart : common == 0 ? ConditionRelation.Wider : ConditionRelation.Across,
                _ => m.Values.SetEquals(n.Values) ? ConditionRelation.Same : ConditionRelation.Across,
            };
        }
        if (a.Op is ConditionOps.IsTrue or ConditionOps.IsFalse && b.Op is ConditionOps.IsTrue or ConditionOps.IsFalse) return a.Op == b.Op ? ConditionRelation.Same : ConditionRelation.Apart;
        return ConditionRelation.Unknown;
    }

    /// <summary>Where one of two compared may stand to the other: 1 below, 2 level, 4 above; 0 where that is not what is compared.</summary>
    private static int Sides(PlanCondition c) => c.All.Count + c.Any.Count > 0 ? 0 : c.Op switch
    {
        ConditionOps.Lt => 1, ConditionOps.Lte => 3, ConditionOps.Eq or null => 2, ConditionOps.Neq => 5, ConditionOps.Gte => 6, ConditionOps.Gt => 4, _ => 0,
    };

    /// <summary>Conditions over the same two pieces of information, one of which always holds.</summary>
    public static bool AllSides(IReadOnlyList<PlanCondition> of) => of.Count > 1 && of.All(c => c.Against is { } a && Of(of[0], c) != ConditionRelation.Unknown && PlanParser.SameLabel(a, of[0].Against)) && of.Aggregate(0, (sum, c) => sum | Sides(c)) == 7;

    /// <summary>Numbers no condition says anything of, from one value to another as the conditions write them; no value on a side is no end there, and
    /// the same on both only that value itself («بیشتر از ۵۰ میلیون» and «کمتر از ۵۰ میلیون» say nothing of 50 million).</summary>
    public sealed record Gap(string? From, string? To)
    {
        public bool Point => From is not null && From == To;
    }

    /// <summary>What conditions over one number leave out between them; null when they are not all over one number.</summary>
    public static List<Gap>? Gaps(IReadOnlyList<PlanCondition> of)
    {
        if (of.Count == 0 || Field(of[0]) is not { } field || of.Any(c => Field(c) is not { } f || !PlanParser.SameLabel(f, field))) return null;
        var toman = of.Select(Tomans).FirstOrDefault(t => t is not null) ?? false;
        var unit = of.Select(Time).FirstOrDefault(u => u is not null);
        var spans = new List<(Span Of, string? Low, string? High)>();
        foreach (var c in of)
        {
            if (Range(c, Tomans(c) ?? toman, unit) is not { Empty: false } span) return null;
            var parts = c.All.Count > 0 ? c.All : [c];
            spans.Add((span, parts.FirstOrDefault(x => x.Op is ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Eq)?.Value, parts.FirstOrDefault(x => x.Op is ConditionOps.Lt or ConditionOps.Lte or ConditionOps.Eq)?.Value));
        }
        var gaps = new List<Gap>();
        var (reached, included, said) = (decimal.MinValue, true, (string?)null);
        foreach (var (span, low, high) in spans.OrderBy(x => x.Of.Low).ThenByDescending(x => x.Of.LowIn))
        {
            // (nothing is less than nothing: «از صفر تا ۵۰»)
            var first = reached == decimal.MinValue && span.Low <= 0;
            if (!first && span.Low > reached) gaps.Add(new Gap(said, low));
            else if (!first && span.Low == reached && !span.LowIn && !included) gaps.Add(new Gap(said, said));
            if (span.High > reached) (reached, included, said) = (span.High, span.HighIn, high);
            else if (span.High == reached) included |= span.HighIn;
        }
        if (reached < decimal.MaxValue) gaps.Add(new Gap(said, null));
        return gaps;
    }

    /// <summary>The one piece of information a condition is about, a range («بیش از … تا …») included.</summary>
    public static string? Field(PlanCondition c) => c.Field ?? (c.All.Count > 0 && c.All.Select(x => x.Field).Distinct().ToList() is [{ } one] ? one : null);

    private static bool? Tomans(PlanCondition c)
    {
        foreach (var x in c.All.Count > 0 ? c.All : [c])
        {
            if (x.Value is not { } v) continue;
            if (PersianAmount.TryParse(v, out var n) && n.Toman) return true;
            if (ComposerText.Words(v).Contains("ریال")) return false;
        }
        return null;
    }

    /// <summary>The unit of time a condition names.</summary>
    private static string? Time(PlanCondition c) => (c.All.Count > 0 ? c.All : [c]).Select(x => TimeMeasure.Of(x.Value)).FirstOrDefault(u => u is not null);

    private static Span? Range(PlanCondition c, bool toman, string? unit)
    {
        var all = new Span(decimal.MinValue, true, decimal.MaxValue, true);
        foreach (var x in c.All.Count > 0 ? c.All : [c])
        {
            if (x.Value is not { } v || !PersianAmount.TryParse(v, out var n)) return null;
            var value = toman ? n.Value * 10 : n.Value;
            if (unit is not null) value *= TimeMeasure.Minutes(TimeMeasure.Of(v) ?? Time(c) ?? unit);
            Span? part = x.Op switch
            {
                ConditionOps.Gt => new(value, false, decimal.MaxValue, true), ConditionOps.Gte => new(value, true, decimal.MaxValue, true),
                ConditionOps.Lt => new(decimal.MinValue, true, value, false), ConditionOps.Lte => new(decimal.MinValue, true, value, true),
                ConditionOps.Eq => new(value, true, value, true), _ => null,
            };
            if (part is not { } p) return null;
            all = all.And(p);
        }
        return all;
    }

    private static (HashSet<string> Values, bool But)? Choices(PlanCondition c)
    {
        if (c.All.Count + c.Any.Count > 0 || c.Op is not (ConditionOps.Eq or ConditionOps.Neq or ConditionOps.In or null)) return null;
        var values = (c.Value is { Length: > 0 } v ? c.Values.Append(v) : c.Values).Select(ComposerText.Norm).Where(x => x.Length > 0).ToHashSet(StringComparer.Ordinal);
        return values.Count == 0 ? null : (values, c.Op is ConditionOps.Neq);
    }
}
