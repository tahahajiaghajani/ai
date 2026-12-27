using Raval.Modules.Composer.Compile;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>Something the text says that a plan lacks, or the other way: what it is, and the words.</summary>
internal sealed record Gap(string Kind, string Words)
{
    public const string Actor = "actor", Duration = "duration", Amount = "amount", Notice = "notice", Label = "label", Clause = "clause", Condition = "condition", Approval = "approval";
}

/// <summary>
/// A plan held to the words of the person (docs/spec/COMPOSER.md §2.1), whoever made it: what the text says and the plan lacks
/// (<see cref="Missing"/>), what the plan says and the text does not (<see cref="Invented"/>), and how well it fits
/// (<see cref="Score"/>). Only facts that can be read for certain count: names of the organisation, durations, amounts,
/// notifications, information named to be entered.
/// </summary>
internal sealed class TextEvidence(ProcessReading reading)
{
    private readonly ProcessText _text = reading.Text;

    /// <summary>Everyone the text names to do or be told something (<see cref="ProcessReading.People"/>): gathered once, as it is the text's
    /// and no plan's, and each of them costs a reading of who a clause names. Past the reading's limit the gathering stops where it is, and
    /// the reading is one cut short (<see cref="ProcessReading.Lost"/>).</summary>
    private List<(PlanActor Actor, Clause Clause)> People => _people ??= [.. reading.People()];
    private List<(PlanActor Actor, Clause Clause)>? _people;

    // ================================================================== what the plan lacks

    public List<Gap> Missing(ComposerPlan plan, IEnumerable<string> startLabels)
    {
        var gaps = new List<Gap>();
        var steps = PlanParser.Flatten(plan.Steps).ToList();
        var actors = steps.SelectMany(s => s.Everybody()).SelectMany(Each).ToList();
        // («اگر دیر شد به مدیرش اطلاع داده شود»: the engine finds the manager of whoever is late, and the plan names nobody there)
        var theirs = steps.Any(s => s.Escalation is { Action: "notify" or "reassign", To: null } || s.Reminders.Any(r => r.Manager));
        foreach (var (actor, clause) in People)
            if (!(theirs && reading.OfWhoeverIsLate(clause)) && !Each(actor).All(x => actors.Any(a => Covers(a, x))) && gaps.All(g => g.Words != actor.Text)) gaps.Add(new Gap(Gap.Actor, _text.Raw(clause.At)));
        var times = Times(plan, steps).SelectMany(t => t).Concat(steps.SelectMany(s => s.Reminders).Select(r => r.Every).OfType<string>()).ToList();
        foreach (var d in reading.Times())
            if (!times.Any(t => SameTime(t, d.Iso))) gaps.Add(new Gap(Gap.Duration, _text.Raw(_text.ClauseAt(d.From).At)));
        var compared = Conditions(steps).Select(c => PersianAmount.TryParse(c.Value, out var v) ? (decimal?)v.Value : null).OfType<decimal>().ToHashSet();
        foreach (var (value, clause) in reading.ComparedAmounts())
            if (!compared.Contains(value) && !compared.Contains(value * 10) && !compared.Contains(value / 10)) gaps.Add(new Gap(Gap.Amount, _text.Raw(clause.At)));
        // («اسم راننده» is «نام راننده»)
        static string Known(string label) => string.Join(' ', ComposerText.Words(label).Select(w => w == "اسم" ? "نام" : Lexicon.Read(w)));
        var fills = steps.SelectMany(s => s.Fills).Concat(startLabels).Select(Known).ToList();
        foreach (var (label, _) in reading.Entered())
            if (Known(label) is var l && !fills.Any(f => f == l || ComposerText.ContainsWords(f, l) || ComposerText.ContainsWords(l, f) || ComposerText.Similarity(f, l) >= 0.75)) gaps.Add(new Gap(Gap.Label, label));
        return gaps;
    }

    // ================================================================== what the text lacks

    /// <summary>What a plan says that the text does not: durations and amounts nobody said, somebody nobody named, notifications
    /// and approvals the text has no word for, information it does not name.</summary>
    public List<Gap> Invented(ComposerPlan plan)
    {
        var gaps = new List<Gap>();
        var steps = PlanParser.Flatten(plan.Steps).ToList();
        foreach (var t in Times(plan, steps).DistinctBy(t => t[0], StringComparer.OrdinalIgnoreCase)) if (!t.Any(SaysTime)) gaps.Add(new Gap(Gap.Duration, t[0]));
        foreach (var c in Conditions(steps)) if (!SaysAmount(c)) gaps.Add(new Gap(Gap.Amount, c.Value!));
        foreach (var s in steps)
        {
            if (s.Kind is StepKinds.Task or StepKinds.Approval && s.Actor is { } a && !SaysActor(a)) gaps.Add(new Gap(Gap.Actor, a.Text));
            if (s.Kind == StepKinds.Notify && !SaysNotices) gaps.Add(new Gap(Gap.Notice, s.Name));
            foreach (var f in s.Fills) if (!SaysLabel(f)) gaps.Add(new Gap(Gap.Label, f));
        }
        return gaps;
    }

    public bool SaysTime(string? iso) => string.IsNullOrWhiteSpace(iso) || _text.Durations.Any(d => SameTime(iso, d.Iso));

    /// <summary>A time of a plan is one the text says: as long, or the same day of the case.</summary>
    private bool SameTime(string plan, string said) => PlanMoment.Of(plan) is { } day
        ? new[] { false, true }.Any(wait => PlanMoment.Of(reading.Moments.Of(said, wait)) is { } its && PlanParser.SameLabel(day.Label, its.Label) && day.Before == its.Before && (day.Shift is null ? its.Shift is null : ProcessText.SameTime(day.Shift, its.Shift)))
        : ProcessText.SameTime(plan, said);

    /// <summary>A number a condition compares with is one the text says (a choice or a text always passes here).</summary>
    public bool SaysAmount(PlanCondition c) =>
        c.Op is not (ConditionOps.Gt or ConditionOps.Gte or ConditionOps.Lt or ConditionOps.Lte) || c.Value is null || !PersianAmount.TryParse(c.Value, out var v) || _text.SaysNumber(v.Value);

    /// <summary>The words given for who does a step are the text's (whoever starts, their managers and the system need none).</summary>
    public bool SaysActor(PlanActor a) =>
        a.Kind is ActorKinds.Initiator or ActorKinds.SameAs or ActorKinds.System or ActorKinds.PreviousManager || a.Text.Length == 0
        || _text.Covers(a.Text) >= 0.5 || (a.Name is { Length: > 0 } name && _text.Covers(name) >= 0.5)
        || (a.Kind is ActorKinds.InitiatorManager or ActorKinds.ManagerChain or ActorKinds.UnitManager && _text.Tokens.Any(t => Lexicon.Heads.Contains(t.Word) || t.Word is "مدیران" or "مافوق"));

    /// <summary>The text says what becomes of something not done in time.</summary>
    public bool SaysLate => reading.Passages.Any(p => p.Act == Act.Escalate) || _text.Clauses.Any(reading.Late);

    /// <summary>The text says somebody is told something.</summary>
    public bool SaysNotices => _text.Tokens.Any(t => Lexicon.Inform.Contains(t.Word)) || _text.Clauses.Any(c => c.HasVerb && reading.VerbNoun(c) is "اعلام" or "ابلاغ" or "یاداوری");

    public bool SaysLabel(string label) => _text.Covers(label) >= 0.5 || _text.Says(label);

    // ================================================================== how well it fits

    /// <summary>What is covered, less what is invented (each invention costs as much as two things said and left out).</summary>
    public double Score(ComposerPlan plan, IEnumerable<string> startLabels)
    {
        var said = People.Count + reading.Times().Count() + reading.ComparedAmounts().Count() + reading.Entered().Count();
        var missing = Missing(plan, startLabels).Count;
        return said - missing - 2 * Invented(plan).Count;
    }

    // ================================================================== a plan's facts

    /// <summary>The times a plan holds, each in the ways the text may say it: what is so long before or after a deadline that is a day of the case may be told by that day
    /// («دو روز قبل از تاریخ جلسه یادآوری شود» of a step that is due a day before it).</summary>
    private static IEnumerable<string[]> Times(ComposerPlan plan, List<PlanStep> steps)
    {
        foreach (var t in steps.SelectMany(s => new[] { s.Due, s.Wait }).Append(plan.CaseDue)) if (!string.IsNullOrEmpty(t)) yield return [t];
        foreach (var s in steps)
        {
            var due = PlanMoment.Of(s.Due);
            string[] Ways(string shift, PlanMoment at) => due is not null && at.OfDay(due) is { } day ? [shift, day.ToString()] : [shift];
            if (s.Escalation?.After is { Length: > 0 } after) yield return PlanMoment.Of(after) is null ? Ways(after, new PlanMoment(PlanMoment.Deadline, after)) : [after];
            foreach (var r in s.Reminders)
                if (PlanMoment.Of(r.At) is not { Label: PlanMoment.Deadline } m) { if (r.At.Length > 0) yield return [r.At]; }
                else if (m.Shift is { } shift) yield return Ways(shift, m);
        }
    }

    public static IEnumerable<PlanCondition> Conditions(IEnumerable<PlanStep> steps) =>
        steps.SelectMany(s => s.Branches.Select(b => b.When).Append(s.OnlyIf)).OfType<PlanCondition>().SelectMany(c => c.All.Concat(c.Any).Append(c));

    /// <summary>Every information the conditions compare, also the one another is compared with («[سقف مجاز]»).</summary>
    public static IEnumerable<string> Compared(IEnumerable<PlanStep> steps) => Conditions(steps).SelectMany(c => new[] { c.Field, c.Against }).Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f!);

    private static IEnumerable<PlanActor> Each(PlanActor a) => a.Or is { Count: > 0 } or ? or.Prepend(a) : [a];

    /// <summary>The plan's someone is the one the text names, whatever kind each was given.</summary>
    private static bool Covers(PlanActor plan, PlanActor said)
    {
        if (said.Kind is ActorKinds.InitiatorManager) return plan.Kind is ActorKinds.InitiatorManager or ActorKinds.UnitManager or ActorKinds.ManagerChain;
        if (said.Kind is ActorKinds.ManagerChain) return plan.Kind is ActorKinds.ManagerChain || ComposerText.ContainsWords(plan.Text, "بالاتر");
        if (said.Kind is ActorKinds.UnitManager && string.IsNullOrEmpty(said.Unit)) return plan.Kind is ActorKinds.UnitManager or ActorKinds.InitiatorManager;
        var words = ComposerText.Words(said.Unit is { Length: > 0 } unit && said.Kind == ActorKinds.UnitManager ? unit : said.Name ?? said.Text);
        var have = ComposerText.Words(plan.Text).Concat(ComposerText.Words(plan.Name)).Concat(ComposerText.Words(plan.Unit)).ToHashSet(StringComparer.Ordinal);
        return words.Length > 0 && words.Count(w => have.Contains(w) || have.Any(h => ProcessText.SameWord(h, w))) >= Math.Max(1, words.Length * 0.6);
    }
}
