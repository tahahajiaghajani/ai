using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// What a plan does for a case: the steps done, in order, for given values. Two plans that do the same for every case are the
/// same plan in another shape (a decision, or conditions on the steps after one another), and two that look alike are not
/// when a way of a decision is never taken.
/// </summary>
internal static class PlanRun
{
    /// <summary>The first case the two plans treat differently, in words; null when there is none.</summary>
    public static string? Difference(ComposerPlan one, ComposerPlan other)
    {
        foreach (var values in Cases([.. Conditions(one.Steps), .. Conditions(other.Steps)]))
        {
            var (a, b) = (Done(one, values), Done(other, values));
            if (a.SequenceEqual(b, StringComparer.Ordinal)) continue;
            var k = Enumerable.Range(0, Math.Min(a.Count, b.Count)).TakeWhile(i => a[i] == b[i]).Count();
            return $"when {string.Join("، ", values.Select(v => $"{v.Key} = {v.Value}"))}: {(k < a.Count ? a[k] : "nothing more")} ≠ {(k < b.Count ? b[k] : "nothing more")}";
        }
        return null;
    }

    public static List<string> Done(ComposerPlan plan, IReadOnlyDictionary<string, object> values)
    {
        var all = All(plan.Steps).ToDictionary(s => s.Id, StringComparer.Ordinal);
        return [.. Run(plan.Steps)];

        IEnumerable<string> Run(IEnumerable<PlanStep> steps)
        {
            foreach (var s in steps)
            {
                if (s.OnlyIf is { } only && !Holds(only, values)) continue;
                if (s.Kind == StepKinds.Parallel)
                {
                    // (at the same time: in no order)
                    foreach (var line in s.Branches.SelectMany(b => Run(b.Steps)).Order(StringComparer.Ordinal)) yield return "‖ " + line;
                    yield return "‖";
                }
                else if (s.Kind == StepKinds.Decision)
                {
                    var way = s.Branches.FirstOrDefault(b => b.When is { } w && Holds(w, values)) ?? s.Branches.FirstOrDefault(b => b.Otherwise);
                    foreach (var line in Run(way?.Steps ?? [])) yield return line;
                }
                else if (s.Kind != StepKinds.End) yield return Line(s);
            }
        }

        string Line(PlanStep s) => string.Join(' ', new[]
        {
            s.Kind, s.Kind == StepKinds.Notify ? "to " + Who(s.Notice?.To) + " " + (s.Notice?.Channel ?? "inbox") : s.Kind == StepKinds.Wait ? Time(s.Wait) : Who(s.Actor),
            s.Fills.Count > 0 ? "{" + string.Join("، ", s.Fills.Select(ComposerText.Norm).Order(StringComparer.Ordinal)) + "}" : "", s.Due is { } due ? "due " + Time(due) : "",
            s.Kind == StepKinds.Approval ? "refused " + (s.OnReject ?? "end") : "", s.Escalation is { } late ? $"late {late.Action} {Time(late.After)} {Who(late.To)}" : "", s.Actor?.Pick is { } pick and not "claim" ? pick : "",
        }.Where(p => p.Length > 0));

        // («همان کارشناس»: whoever did that step)
        string Who(PlanActor? a)
        {
            for (var n = 0; n < 5 && a is { Kind: ActorKinds.SameAs, Step: { } step } && all.TryGetValue(step, out var earlier); n++) a = earlier.Actor;
            var (kind, name) = PlanDifference.Key(a);
            return kind + ":" + name;
        }
    }

    private static string Time(string? iso) => IsoDuration.TryParse(iso ?? "", out var d) && !d.IsZero ? d.Approximate.ToString() : iso ?? "";

    private static IEnumerable<PlanStep> All(IEnumerable<PlanStep> steps) => steps.SelectMany(s => All(s.Branches.SelectMany(b => b.Steps)).Prepend(s));

    private static IEnumerable<PlanCondition> Conditions(IEnumerable<PlanStep> steps) =>
        All(steps).SelectMany(s => s.Branches.Select(b => b.When).Append(s.OnlyIf)).OfType<PlanCondition>().SelectMany(Single);

    private static IEnumerable<PlanCondition> Single(PlanCondition c) => c.All.Count + c.Any.Count > 0 ? c.All.Concat(c.Any).SelectMany(Single) : [c];

    /// <summary>The cases worth trying: a value below, at and above every number, and every choice (and none of them), of all that is asked.</summary>
    private static IEnumerable<Dictionary<string, object>> Cases(List<PlanCondition> conditions)
    {
        IEnumerable<Dictionary<string, object>> cases = [[]];
        foreach (var of in conditions.Where(c => c.Field is not null).GroupBy(c => ComposerText.Norm(c.Field)))
        {
            var tried = of.SelectMany(c => c.Values.Append(c.Value ?? "")).Where(v => v.Length > 0).Distinct().SelectMany(v => Number(v) is { } n ? new object[] { n - 1, n, n + 1 } : [ComposerText.Norm(v), "-"]).Distinct().ToList();
            if (tried.Count == 0) tried = [true, false];
            cases = cases.SelectMany(c => tried.Select(v => new Dictionary<string, object>(c) { [of.Key] = v })).Take(4000).ToList();
        }
        return cases;
    }

    private static decimal? Number(string v) => PersianAmount.TryParse(v, out var n) ? n.Toman ? n.Value * 10 : n.Value : null;

    private static bool Holds(PlanCondition c, IReadOnlyDictionary<string, object> values)
    {
        if (c.All.Count > 0) return c.All.All(x => Holds(x, values));
        if (c.Any.Count > 0) return c.Any.Any(x => Holds(x, values));
        if (c.Field is null || !values.TryGetValue(ComposerText.Norm(c.Field), out var has)) return c.Outcome != "reject";
        if (c.Op is ConditionOps.IsTrue or ConditionOps.IsFalse) return has is true == c.Op is ConditionOps.IsTrue;
        var same = c.Values.Append(c.Value ?? "").Where(v => v.Length > 0).Any(v => has is decimal d ? Number(v) == d : has is string s && ComposerText.Norm(v) == s);
        if (c.Op is ConditionOps.Eq or ConditionOps.In or null) return same;
        if (c.Op is ConditionOps.Neq) return !same;
        return has is decimal x && Number(c.Value ?? "") is { } y && c.Op switch { ConditionOps.Gt => x > y, ConditionOps.Gte => x >= y, ConditionOps.Lt => x < y, ConditionOps.Lte => x <= y, _ => false };
    }
}
