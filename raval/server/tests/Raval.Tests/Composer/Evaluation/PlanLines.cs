using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Reading;

namespace Raval.Tests.Composer.Evaluation;

/// <summary>A plan in short lines a person can check at a glance (<c>readings/rules.txt</c>).</summary>
internal static class PlanLines
{
    public static List<string> Of(ProcessReading reading, ReadingPlanner? read)
    {
        if (read is null) return ["nothing"];
        // (a field that picks a person says so: whoever is chosen there does a later step; one with a limit says from where to where)
        var people = reading.Passages.SelectMany(p => p.Labels).Where(l => More(l).Length > 0).GroupBy(l => l.Label).ToDictionary(g => g.Key, g => More(g.First()));
        var start = reading.Passages.FirstOrDefault(x => x.Act == Act.Start)?.Labels ?? [];
        var lines = new List<string> { ("start: " + string.Join("، ", start.Select(l => l.Label + More(l) + (l.Options.Count > 0 ? "[" + string.Join("/", l.Options) + "]" : "") + (l.Optional ? "?" : "")))).TrimEnd() };
        lines.AddRange(Of(read.Plan.Steps, people));
        lines.AddRange(Forms(reading, read));
        if (read.Plan.CaseDue is { } due) lines.Add("case " + due);
        if (read.Doubts.Count > 0 || read.Unread.Count > 0 || reading.Changes.Any(c => c.Kind == SaidChange.Unread)) lines.Add("doubted");
        return lines;
    }

    /// <summary>Which form the text names for the start and for each step («form s2 «استعلام قیمت»»; «own form …» where it is to stand apart).</summary>
    private static IEnumerable<string> Forms(ProcessReading reading, ReadingPlanner read) =>
        reading.Passages.Where(p => p.Act == Act.Start).Select(p => (At: "start", Of: p)).Concat(read.Steps.Where(s => s.Step.Fills.Count > 0).Select(s => (At: s.Step.Id, Of: s.Passage)))
            .Select(x => (x.At, Own: x.At != "start" && (x.Of.OwnForm || reading.EachForm), Name: reading.FormOf(x.Of))).Where(x => x.Own || x.Name is not null).DistinctBy(x => x.At).Select(x => $"{(x.Own ? "own " : "")}form {x.At}{(x.Name is null ? "" : $" «{x.Name}»")}");

    private static string More(SaidLabel l) => (l.Person ? " (شخص)" : "") + (l.Min is null && l.Max is null ? "" : string.Create(System.Globalization.CultureInfo.InvariantCulture, $" <{l.Min}..{l.Max}>")) + (l.Formula is { } f ? " = " + f : "") + (l.Check is { } held ? " " + held : "") + (l.When is { } only ? " when " + only : "")
        // (a table: what each of its rows holds)
        + (l.Columns is { Count: > 0 } columns ? " (" + string.Join(" | ", columns.Select(c => c.Label + More(c) + (c.Options.Count > 0 ? "[" + string.Join("/", c.Options) + "]" : "") + (c.Optional ? "?" : ""))) + ")" : "");

    private static IEnumerable<string> Of(IEnumerable<PlanStep> steps, Dictionary<string, string> people, string indent = "")
    {
        foreach (var s in steps)
        {
            yield return (indent + Line(s, people)).TrimEnd();
            foreach (var b in s.Branches)
            {
                yield return indent + "  - " + (b.Otherwise ? "else" : b.When is { } w ? "if " + Condition(w) : "and");
                foreach (var x in Of(b.Steps, people, indent + "    ")) yield return x;
            }
        }
    }

    private static string Line(PlanStep s, Dictionary<string, string> people)
    {
        var parts = new List<string> { s.Kind };
        if (s.Kind == StepKinds.Notify) parts.Add("to " + Who(s.Notice?.To) + (s.Notice?.Channel is { } c && c != "inbox" ? " by " + c : ""));
        else if (s.Actor is { Kind: not ActorKinds.System }) parts.Add(Who(s.Actor));
        if (s.Fills.Count > 0) parts.Add("{" + string.Join("، ", s.Fills.Select(f => f + people.GetValueOrDefault(f, ""))) + "}");
        if (s.Due is { } due) parts.Add("due " + due);
        if (s.Wait is { } wait) parts.Add(wait + (s.WaitWorking ? " working" : ""));
        if (s.OnlyIf is { } on) parts.Add("if " + Condition(on));
        if (s.OnReject is { } back) parts.Add("reject " + (s.RejectTo is { } where ? "to " + where : back));
        if (s.Escalation is { } late) parts.Add($"late {late.After} {late.Action}{(late.To is { } to ? " " + Who(to) : "")}");
        foreach (var r in s.Reminders) parts.Add(string.Join(" ", new[] { "remind", r.At, r.Every is { } every ? "every " + every : "", r.Manager ? "to manager" : r.To is { } whom ? "to " + Who(whom) : "" }.Where(x => x.Length > 0)));
        return string.Join(" ", parts);
    }

    private static string Who(PlanActor? a) => a is null ? "?" : a.Kind switch
    {
        ActorKinds.Initiator => "initiator",
        ActorKinds.InitiatorManager => a.Of is { } of ? $"manager of «{of}»" : "their manager",
        ActorKinds.ManagerChain => $"their manager {a.Levels} up",
        ActorKinds.UnitManager => "manager of " + (a.Unit ?? a.Name ?? (a.Of is { } chosen ? $"«{chosen}»" : "their unit")),
        ActorKinds.SameAs => "as " + a.Step,
        ActorKinds.Skill => $"skill {a.Name} {a.Levels}",
        _ => a.Kind + " " + (a.Name ?? a.Text) + (a.Unit is { } u ? " in " + u : a.Of is { } field ? $" in «{field}»" : ""),
    } + (a.Pick is { } p ? " " + p : "") + string.Concat((a.Or ?? []).Select(x => "|" + Who(x)));

    private static string Condition(PlanCondition c)
    {
        if (c.All.Count > 0) return "(" + string.Join(" and ", c.All.Select(Condition)) + ")";
        if (c.Any.Count > 0) return "(" + string.Join(" or ", c.Any.Select(Condition)) + ")";
        if (c.Step is { } step) return $"{step} {c.Outcome}";
        return $"[{c.Field} {c.Op}{(c.Value is { } v ? " " + v : "")}{(c.Values.Count > 0 ? " " + string.Join("/", c.Values) : "")}]";
    }
}
