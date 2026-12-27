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
            s.Kind == StepKinds.Approval ? "refused " + (s.OnReject ?? "end") : "", s.Escalation is { } late ? $"late {late.Action} {Time(late.After)} {Who(late.To)}" : "", string.Join(" ", s.Reminders.Select(r => $"remind {r.At} {r.Every} {(r.Manager ? "manager" : r.To is null ? "" : Who(r.To))}")), s.Actor?.Pick is { } pick and not "claim" ? pick : "",
        }.Where(p => p.Length > 0));

        // («همان کارشناس»: whoever did that step)
        string Who(PlanActor? a)
        {
            for (var n = 0; n < 5 && a is { Kind: ActorKinds.SameAs, Step: { } step } && all.TryGetValue(step, out var earlier); n++) a = earlier.Actor;
            var (kind, name) = PlanDifference.Key(a);
            return kind + ":" + name;
        }
    }

    // ================================================================== who does what, in the engine (MadeProcess)

    /// <summary>A choice none of the conditions name.</summary>
    public const string Other = "-";

    /// <summary>The initiator's correction of a request sent back, in a list of steps.</summary>
    public const string Correction = "correction";

    /// <summary>The cases worth trying of one plan.</summary>
    public static IEnumerable<IReadOnlyDictionary<string, object>> Cases(ComposerPlan plan) => Cases([.. Conditions(plan.Steps)]);

    /// <summary>What the conditions compare a field with.</summary>
    public static HashSet<string> Named(ComposerPlan plan, string label) =>
        Conditions(plan.Steps).Where(c => c.Field is not null && ComposerText.Norm(c.Field) == ComposerText.Norm(label)).SelectMany(c => c.Values.Append(c.Value ?? "")).Select(ComposerText.Norm).ToHashSet(StringComparer.Ordinal);

    public static bool InParallel(ComposerPlan plan) => All(plan.Steps).Any(s => s.Kind == StepKinds.Parallel);

    /// <summary>The steps people do for given values, by their ids in order, <see cref="Correction"/> where the request is corrected.</summary>
    /// <param name="refused">The approval refused the first time it is done; null when the case never comes to it (or ends beside others at work).</param>
    /// <param name="byHand">The operations somebody does by hand.</param>
    public static List<string>? Route(ComposerPlan plan, IReadOnlyDictionary<string, object> values, string? refused = null, IReadOnlySet<string>? byHand = null)
    {
        var all = All(plan.Steps).ToDictionary(s => s.Id, StringComparer.Ordinal);
        var ended = false;
        var through = Done(plan.Steps, new Dictionary<string, string>());
        if (refused is null) return through;
        var at = through.IndexOf(refused);
        if (at < 0) return null;
        var beside = plan.Steps.Where(s => s.Kind == StepKinds.Parallel).FirstOrDefault(s => All(s.Branches.SelectMany(b => b.Steps)).Any(x => x.Id == refused));
        switch (all[refused].OnReject ?? "end")
        {
            case "continue":
                ended = false;
                return Done(plan.Steps, new Dictionary<string, string> { [refused] = "reject" });
            case "initiator": return [.. through[..(at + 1)], Correction, .. through[at..]];
            case "previous" when beside is not null: return null;
            case "previous":
                // the step it names, else the one before it — of those this case came to: where there is none, whoever began corrects it
                var order = all.Keys.ToList();
                var from = all[refused].RejectTo is { } to && all.ContainsKey(to) ? order.IndexOf(to) + 1 : order.IndexOf(refused);
                var back = through[..at].FindLastIndex(id => order.IndexOf(id) < from);
                return back < 0 ? [.. through[..(at + 1)], Correction, .. through[at..]] : [.. through[..(at + 1)], .. through[back..]];
            // (the others at work beside it stop with it: how far they came is nobody's to say)
            default: return beside is null ? through[..(at + 1)] : null;
        }

        List<string> Done(IEnumerable<PlanStep> steps, IReadOnlyDictionary<string, string> outcomes)
        {
            var done = new List<string>();
            foreach (var s in steps)
            {
                if (ended) break;
                if (s.OnlyIf is { } only && !Holds(only, values, outcomes)) continue;
                if (s.Kind == StepKinds.Parallel) foreach (var b in s.Branches) done.AddRange(Done(b.Steps, outcomes));
                // (exactly the amount that «بیشتر از» and «کمتر از» leave out goes the last way, and the preview says so)
                else if (s.Kind == StepKinds.Decision) done.AddRange(Done((s.Branches.FirstOrDefault(b => b.When is { } w && Holds(w, values, outcomes)) ?? s.Branches.FirstOrDefault(b => b.Otherwise)
                    ?? (s.Branches.All(b => b.When is not null) && ConditionRanges.Gaps([.. s.Branches.Select(b => b.When!)]) is { Count: > 0 } gaps && gaps.All(g => g.Point) ? s.Branches[^1] : null))?.Steps ?? [], outcomes));
                else if (s.Kind == StepKinds.End) ended = true;
                else if (s.Kind is StepKinds.Task or StepKinds.Approval || byHand?.Contains(s.Id) is true) done.Add(s.Id);
            }
            return done;
        }
    }

    private static string Time(string? iso) => IsoDuration.TryParse(iso ?? "", out var d) && !d.IsZero ? d.Approximate.ToString() : iso ?? "";

    public static IEnumerable<PlanStep> All(IEnumerable<PlanStep> steps) => steps.SelectMany(s => All(s.Branches.SelectMany(b => b.Steps)).Prepend(s));

    private static IEnumerable<PlanCondition> Conditions(IEnumerable<PlanStep> steps) =>
        All(steps).SelectMany(s => s.Branches.Select(b => b.When).Append(s.OnlyIf)).OfType<PlanCondition>().SelectMany(Single);

    private static IEnumerable<PlanCondition> Single(PlanCondition c) => c.All.Count + c.Any.Count > 0 ? c.All.Concat(c.Any).SelectMany(Single) : [c];

    /// <summary>The cases worth trying: a value below, at and above every number, and every choice (and none of them), of all that is asked.</summary>
    private static IEnumerable<Dictionary<string, object>> Cases(List<PlanCondition> conditions)
    {
        IEnumerable<Dictionary<string, object>> cases = [[]];
        // (two compared with one another: the second stands still, or at what it is compared with itself, and the first is below, level and above)
        var still = conditions.Where(c => c.Against is not null).Select(c => ComposerText.Norm(c.Against)).Distinct().ToDictionary(k => k, k => conditions.Where(c => c.Against is null && ComposerText.Norm(c.Field) == k)
            .SelectMany(c => c.Values.Append(c.Value ?? "")).Select(Number).OfType<decimal>().FirstOrDefault(Level), StringComparer.Ordinal);
        foreach (var (key, at) in still) if (conditions.All(c => ComposerText.Norm(c.Field) != key)) cases = cases.Select(c => new Dictionary<string, object>(c) { [key] = at }).ToList();
        foreach (var of in conditions.Where(c => c.Field is not null).GroupBy(c => ComposerText.Norm(c.Field)))
        {
            var tried = of.SelectMany(c => c.Against is { } other ? [still[ComposerText.Norm(other)].ToString(System.Globalization.CultureInfo.InvariantCulture)] : c.Values.Append(c.Value ?? "")).Where(v => v.Length > 0).Distinct().SelectMany(v => Number(v) is { } n ? new object[] { n - 1, n, n + 1 } : [ComposerText.Norm(v), Other]).Distinct().ToList();
            if (tried.Count == 0) tried = [true, false];
            cases = cases.SelectMany(c => tried.Select(v => new Dictionary<string, object>(c) { [of.Key] = v })).Take(4000).ToList();
        }
        return cases;
    }

    /// <summary>What stands on the other side of a comparison of two pieces of information; of days: so many after the first of the year.</summary>
    public const decimal Level = 60;

    private static decimal? Number(string v) => PersianAmount.TryParse(v, out var n) ? n.Toman ? n.Value * 10 : n.Value : null;

    /// <param name="outcomes">What was decided at a step; approved where nothing is said.</param>
    private static bool Holds(PlanCondition c, IReadOnlyDictionary<string, object> values, IReadOnlyDictionary<string, string>? outcomes = null)
    {
        if (c.All.Count > 0) return c.All.All(x => Holds(x, values, outcomes));
        if (c.Any.Count > 0) return c.Any.Any(x => Holds(x, values, outcomes));
        if (c.Field is null || !values.TryGetValue(ComposerText.Norm(c.Field), out var has)) return c.Step is { } step && outcomes?.GetValueOrDefault(step) == "reject" ? c.Outcome == "reject" : c.Outcome != "reject";
        if (c.Op is ConditionOps.IsTrue or ConditionOps.IsFalse) return has is true == c.Op is ConditionOps.IsTrue;
        if (c.Against is { } than)
            return has is decimal one && values.GetValueOrDefault(ComposerText.Norm(than)) is decimal other && c.Op switch { ConditionOps.Gt => one > other, ConditionOps.Gte => one >= other, ConditionOps.Lt => one < other, ConditionOps.Lte => one <= other, ConditionOps.Neq => one != other, _ => one == other };
        var same = c.Values.Append(c.Value ?? "").Where(v => v.Length > 0).Any(v => has is decimal d ? Number(v) == d : has is string s && ComposerText.Norm(v) == s);
        if (c.Op is ConditionOps.Eq or ConditionOps.In or null) return same;
        if (c.Op is ConditionOps.Neq) return !same;
        return has is decimal x && Number(c.Value ?? "") is { } y && c.Op switch { ConditionOps.Gt => x > y, ConditionOps.Gte => x >= y, ConditionOps.Lt => x < y, ConditionOps.Lte => x <= y, _ => false };
    }
}
