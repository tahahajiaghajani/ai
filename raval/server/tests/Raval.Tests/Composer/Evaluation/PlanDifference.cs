using Raval.Modules.Composer;
using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Reading;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>
/// How far a plan read from a text is from the plan a careful person made of the same text: the steps are laid side by side
/// (the longest order both keep), and every pair is compared in what matters — kind, who, what is entered, deadline, what a
/// refusal does, condition, whom a notice reaches. Names are not compared (each reader words them); labels are the same when
/// one's telling words are the other's. Used by <see cref="ReadingEvaluationTests"/>.
/// </summary>
internal static class PlanDifference
{
    /// <summary>What a comparison found: the ideal plan's steps, how many of them the read plan has exactly, steps it has besides, and
    /// every difference in words.</summary>
    public sealed record Result(int Steps, int Exact, int Extra, List<string> Differences)
    {
        public bool Perfect => Differences.Count == 0;
    }

    /// <summary>A step where it stands: in the main path, or on a branch.</summary>
    private sealed record Placed(PlanStep Step, PlanStep? Parent, PlanBranch? Branch);

    public static Result Compare(ComposerPlan ideal, IReadOnlyList<PlanField> start, IReadOnlyCollection<string> asked, ComposerPlan? read, IReadOnlyList<SaidLabel> readStart, PlanActor? starter)
    {
        var want = Flat(ideal.Steps).Where(x => x.Step.Kind != StepKinds.End).ToList();
        if (read is null) return new Result(want.Count, 0, 0, ["no plan"]);
        var have = Flat(read.Steps).Where(x => x.Step.Kind != StepKinds.End).ToList();
        var pairs = Align(want, have);
        var ids = pairs.ToDictionary(p => p.Want.Step.Id, p => p.Have.Step.Id, StringComparer.Ordinal);
        var said = new List<string>();
        foreach (var w in want.Where(w => pairs.All(p => p.Want != w))) said.Add($"missing {w.Step.Id} {w.Step.Kind} «{w.Step.Name}» {Who(w.Step.Actor)}");
        foreach (var h in have.Where(h => pairs.All(p => p.Have != h))) said.Add($"extra {h.Step.Id} {h.Step.Kind} «{h.Step.Name}» {Who(h.Step.Actor)}");
        var exact = 0;
        foreach (var (w, h) in pairs)
        {
            var e = Differences(w, h, want, ids, asked, starter);
            if (e.Count == 0) exact++;
            else said.Add($"{w.Step.Id}/{h.Step.Id} «{h.Step.Name}»: {string.Join("; ", e)}");
        }
        if (!SameTime(ideal.CaseDue, read.CaseDue)) said.Add($"case due {ideal.CaseDue} ≠ {read.CaseDue}");
        var (lacks, adds) = (Without(start.Select(f => f.Label), readStart.Select(l => l.Label)), Without(readStart.Select(l => l.Label), start.Select(f => f.Label)));
        if (lacks.Count + adds.Count > 0) said.Add($"start −[{string.Join("، ", lacks)}] +[{string.Join("، ", adds)}]");
        foreach (var f in start)
            if (readStart.FirstOrDefault(l => Norm(l.Label) == Norm(f.Label)) is { } l && !f.Options.Select(Norm).SequenceEqual(l.Options.Select(Norm))) said.Add($"choices of {f.Label}: [{string.Join("، ", f.Options)}] ≠ [{string.Join("، ", l.Options)}]");
        return new Result(want.Count, exact, have.Count - pairs.Count, said);
    }

    private static List<string> Differences(Placed w, Placed h, List<Placed> want, Dictionary<string, string> ids, IReadOnlyCollection<string> asked, PlanActor? starter)
    {
        var (x, y) = (w.Step, h.Step);
        var e = new List<string>();
        if (x.Kind != y.Kind) e.Add($"kind {x.Kind} ≠ {y.Kind}");
        if (x.Kind is StepKinds.Task or StepKinds.Approval)
        {
            var actor = y.Actor;
            // whoever starts the case, named by their job
            if (x.Actor?.Kind == ActorKinds.Initiator && actor?.Name is { } name && name == starter?.Name) actor = new PlanActor { Kind = ActorKinds.Initiator };
            if (Key(x.Actor) != Key(actor)) { if (!(string.IsNullOrEmpty(actor?.Text) && asked.Contains("actor:" + x.Id))) e.Add($"who {Who(x.Actor)} ≠ {Who(actor)}"); }
            else if (x.Actor?.Kind == ActorKinds.SameAs && ids.GetValueOrDefault(x.Actor.Step ?? "") != actor?.Step) e.Add($"same as {x.Actor.Step} ≠ {actor?.Step}");
            if ((x.Actor?.Pick ?? "claim") != (y.Actor?.Pick ?? "claim")) e.Add("pick");
            if (x.Actor?.Levels != y.Actor?.Levels) e.Add($"levels {x.Actor?.Levels} ≠ {y.Actor?.Levels}");
            var (lacks, adds) = (Without(x.Fills, y.Fills), Without(y.Fills, x.Fills));
            if (lacks.Count + adds.Count > 0) e.Add($"enters −[{string.Join("، ", lacks)}] +[{string.Join("، ", adds)}]");
            if (!SameTime(x.Due, y.Due)) e.Add($"due {x.Due} ≠ {y.Due}");
            // back to whoever did the step before, when that is the initiator, is back to the initiator
            var before = want.TakeWhile(p => p != w).LastOrDefault(p => p.Step.Kind is StepKinds.Task or StepKinds.Approval)?.Step.Actor?.Kind == ActorKinds.Initiator;
            var (a, b) = (x.OnReject ?? "end", y.OnReject ?? "end");
            if (x.Kind == StepKinds.Approval && a != b && !(before && new[] { a, b }.All(r => r is "initiator" or "previous"))) e.Add($"refusal {a} ≠ {b}");
            if (string.Join("|", x.Reminders.Select(r => $"{r.At} {r.Every} {r.Manager} {Key(r.To)}").Order(StringComparer.Ordinal)) != string.Join("|", y.Reminders.Select(r => $"{r.At} {r.Every} {r.Manager} {Key(r.To)}").Order(StringComparer.Ordinal))) e.Add($"reminders {string.Join(", ", x.Reminders.Select(r => $"{r.At} {r.Every}"))} ≠ {string.Join(", ", y.Reminders.Select(r => $"{r.At} {r.Every}"))}");
            if (x.Escalation is null != y.Escalation is null) e.Add("escalation");
            else if (x.Escalation is { } late && y.Escalation is { } too && (Key(late.To) != Key(too.To) || !SameTime(late.After, too.After))) e.Add($"late {late.After} {Who(late.To)} ≠ {too.After} {Who(too.To)}");
        }
        if (x.Kind == StepKinds.Notify)
        {
            if (Key(x.Notice?.To) != Key(y.Notice?.To)) e.Add($"to {Who(x.Notice?.To)} ≠ {Who(y.Notice?.To)}");
            if ((x.Notice?.Channel ?? "inbox") != (y.Notice?.Channel ?? "inbox")) e.Add("channel");
        }
        if (x.Kind == StepKinds.Wait && !SameTime(x.Wait, y.Wait)) e.Add($"wait {x.Wait} ≠ {y.Wait}");
        if (!SameCondition(w, h)) e.Add($"when [{Words(Effective(w))}] ≠ [{Words(Effective(h))}]");
        return e;
    }

    // ================================================================== side by side

    private static IEnumerable<Placed> Flat(IEnumerable<PlanStep> steps, PlanStep? parent = null, PlanBranch? branch = null)
    {
        foreach (var s in steps)
        {
            yield return new Placed(s, parent, branch);
            foreach (var b in s.Branches) foreach (var x in Flat(b.Steps, s, b)) yield return x;
        }
    }

    /// <summary>The pairs of the best common order.</summary>
    private static List<(Placed Want, Placed Have)> Align(List<Placed> want, List<Placed> have)
    {
        var (n, m) = (want.Count, have.Count);
        var best = new double[n + 1, m + 1];
        for (var i = n - 1; i >= 0; i--)
            for (var j = m - 1; j >= 0; j--)
            {
                var s = Alike(want[i].Step, have[j].Step);
                best[i, j] = Math.Max(Math.Max(best[i + 1, j], best[i, j + 1]), s > 0 ? best[i + 1, j + 1] + s : 0);
            }
        var pairs = new List<(Placed, Placed)>();
        for (int i = 0, j = 0; i < n && j < m;)
        {
            var s = Alike(want[i].Step, have[j].Step);
            if (s > 0 && Math.Abs(best[i, j] - best[i + 1, j + 1] - s) < 1e-9) { pairs.Add((want[i], have[j])); i++; j++; }
            else if (best[i, j] == best[i + 1, j]) i++;
            else j++;
        }
        return pairs;
    }

    private static double Alike(PlanStep a, PlanStep b)
    {
        static bool System(PlanStep s) => s.Kind is not (StepKinds.Task or StepKinds.Approval);
        if (System(a) || System(b)) return a.Kind != b.Kind ? 0 : a.Kind == StepKinds.Notify ? 2 + (Key(a.Notice?.To) == Key(b.Notice?.To) ? 1 : 0) : 3;
        var (x, y) = (Key(a.Actor), Key(b.Actor));
        var score = x == y ? 3 : x.Name.Length > 0 && x.Name == y.Name ? 2.5 : 0;
        if (a.Kind == b.Kind) score++;
        if (a.Fills.Select(Norm).Intersect(b.Fills.Select(Norm)).Any()) score += 2;
        score += Math.Min(1, 0.4 * Norm(a.Name).Split(' ').Intersect(Norm(b.Name).Split(' ')).Count());
        return score >= 1.4 ? score : 0;
    }

    // ================================================================== who, labels, times

    internal static (string Kind, string Name) Key(PlanActor? a)
    {
        if (a is null) return ("", "");
        // (the manager of whoever is chosen in the case is not the manager of whoever started it)
        if (a.Kind is ActorKinds.InitiatorManager) return (a.Kind, Norm(a.Of));
        if (a.Kind is ActorKinds.Initiator or ActorKinds.ManagerChain or ActorKinds.PreviousManager or ActorKinds.SameAs or ActorKinds.System) return (a.Kind, "");
        var name = Norm(a.Kind == ActorKinds.UnitManager ? a.Unit ?? a.Name : a.Name);
        if (a.Kind == ActorKinds.UnitManager)
        {
            foreach (var head in new[] { "مدیر ", "رییس " }) if (name.StartsWith(head, StringComparison.Ordinal)) name = name[head.Length..];
            if (name is "واحد متقاضی" or "واحد") name = "";
        }
        return (a.Kind, name.StartsWith("گروه ", StringComparison.Ordinal) ? name["گروه ".Length..] : name);
    }

    private static string Who(PlanActor? a) => a is null ? "nobody" : $"{a.Kind}:{a.Name ?? a.Text}{(a.Of is { } of ? $" of «{of}»" : "")}";

    private static string Norm(string? s) => string.Join(' ', ComposerText.Words(s).Select(w => w switch { "اسم" => "نام", _ => w }));

    private static readonly HashSet<string> Particles = Lexicon.Set("ها های و به از را در شده نشده این ان هر شود گردد است شد بود");

    private static HashSet<string> Telling(string label) =>
        [.. ComposerText.Words(label).Where(w => !Particles.Contains(w)).Select(w => w.Length > 4 && w[^1] == 'ی' ? w[..^1] : w)];

    private static bool SameLabel(string a, string b)
    {
        if (Norm(a) == Norm(b)) return true;
        var (x, y) = (Telling(a), Telling(b));
        return x.Count > 0 && y.Count > 0 && (x.IsSubsetOf(y) || y.IsSubsetOf(x));
    }

    /// <summary>Labels of the first without a partner in the second.</summary>
    private static List<string> Without(IEnumerable<string> labels, IEnumerable<string> others)
    {
        var left = others.ToList();
        var missing = new List<string>();
        foreach (var l in labels.OrderBy(Norm, StringComparer.Ordinal))
        {
            var hit = left.FindIndex(o => Norm(o) == Norm(l));
            if (hit < 0) hit = left.FindIndex(o => SameLabel(l, o));
            if (hit < 0) missing.Add(l); else left.RemoveAt(hit);
        }
        return missing;
    }

    private static bool SameTime(string? a, string? b) => string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b) || ProcessText.SameTime(a, b);

    // ================================================================== conditions

    /// <summary>A branch that only goes on where the others end asks nothing of its steps.</summary>
    private static bool Decides(Placed p) => p.Parent?.Kind == StepKinds.Decision && !(p.Branch!.Otherwise && p.Parent.Branches.Where(b => !b.Otherwise).All(b => b.Steps.LastOrDefault()?.Kind == StepKinds.End));

    /// <summary>The step's own condition and its branch's.</summary>
    private static PlanCondition? Effective(Placed p)
    {
        var branch = Decides(p) ? p.Branch!.When : null;
        if (branch is null || p.Step.OnlyIf is null) return branch ?? p.Step.OnlyIf;
        static List<PlanCondition> Parts(PlanCondition c) => c.All.Count > 0 ? c.All : [c];
        return new PlanCondition { All = [.. Parts(branch), .. Parts(p.Step.OnlyIf)] };
    }

    private static bool SameCondition(Placed w, Placed h)
    {
        var (x, y) = (Effective(w), Effective(h));
        if (Same(x, y)) return true;
        // «otherwise» of one test is its opposite
        PlanCondition? Other(Placed p) => Decides(p) && p.Branch!.Otherwise && p.Parent!.Branches.Where(b => !b.Otherwise).ToList() is [{ When: { } only }] ? Opposite(only) : null;
        return Other(w) is { } a && Same(a, y) || Other(h) is { } b && Same(x, b) || Decides(w) && w.Branch!.Otherwise && y is not null && x is null;
    }

    private static PlanCondition? Opposite(PlanCondition c)
    {
        if (c.All.Count + c.Any.Count > 0) return null;
        var op = c.Op switch
        {
            ConditionOps.Gt => ConditionOps.Lte, ConditionOps.Lte => ConditionOps.Gt, ConditionOps.Lt => ConditionOps.Gte, ConditionOps.Gte => ConditionOps.Lt, ConditionOps.Eq or null => ConditionOps.Neq, ConditionOps.Neq => ConditionOps.Eq,
            ConditionOps.IsTrue => ConditionOps.IsFalse, ConditionOps.IsFalse => ConditionOps.IsTrue, _ => null,
        };
        return op is null ? null : new PlanCondition { Field = c.Field, Op = op, Value = c.Value, Values = c.Values };
    }

    private static (string Joiner, List<(string Field, string Op, string Value)> Parts)? Parts(PlanCondition? c)
    {
        if (c is null) return null;
        var (joiner, list) = c.All.Count > 0 ? ("all", c.All) : c.Any.Count > 0 ? ("any", c.Any) : ("one", (List<PlanCondition>)[c]);
        var parts = list.Select(x => x.Step is not null ? ("@outcome", ConditionOps.Eq, x.Outcome ?? "")
            : (x.Field ?? "", x.Op is ConditionOps.In && x.Values.Count == 1 ? ConditionOps.Eq : x.Op ?? ConditionOps.Eq, x.Value is { Length: > 0 } v ? Value(v) : string.Join('|', x.Values.Select(Value).Order(StringComparer.Ordinal)))).ToList();
        if (joiner == "any" && parts.All(p => p.Item2 == ConditionOps.Eq) && parts.Select(p => Norm(p.Item1)).Distinct().Count() == 1) parts = [(parts[0].Item1, ConditionOps.In, string.Join('|', parts.Select(p => p.Item3).Order(StringComparer.Ordinal)))];
        return (parts.Count == 1 ? "one" : joiner, parts);
    }

    private static bool Same(PlanCondition? a, PlanCondition? b)
    {
        var (x, y) = (Parts(a), Parts(b));
        if (x is null || y is null) return x is null && y is null;
        if (x.Value.Joiner != y.Value.Joiner || x.Value.Parts.Count != y.Value.Parts.Count) return false;
        var left = y.Value.Parts.ToList();
        foreach (var (field, op, value) in x.Value.Parts)
        {
            var hit = left.FindIndex(r => SameLabel(r.Field, field) && r.Op == op && (r.Value == value || !value.Any(char.IsAsciiDigit) && SameLabel(r.Value, value)));
            if (hit < 0) return false;
            left.RemoveAt(hit);
        }
        return true;
    }

    /// <summary>A value as it is compared: an amount by its number, words by their search form.</summary>
    private static string Value(string v) => PersianAmount.TryParse(v, out var n) ? n.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) + (n.Toman ? " t" : "") : Amount(Norm(v)) ?? Norm(v);

    /// <summary>«ده نفر», «چهل ساعت»: the number, without what it counts.</summary>
    private static string? Amount(string v) => v.LastIndexOf(' ') is > 0 and var space && PersianAmount.TryParse(v[..space], out var n) ? n.Value.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture) : null;

    private static string Words(PlanCondition? c) => c is null ? "" : Parts(c) is { } p ? string.Join(p.Joiner == "any" ? " or " : " and ", p.Parts.Select(x => $"{x.Field} {x.Op} {x.Value}")) : "";
}
