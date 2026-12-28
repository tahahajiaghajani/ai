using Raval.Core.Auth;
using Raval.Core.Persian;
using Raval.Modules.Composer.Model;
using Raval.Modules.Composer.Pipeline;

namespace Raval.Modules.Composer.Reading;

/// <summary>A plan read from the person's words, and what the reading knows about itself.</summary>
public sealed class ReadPlan
{
    public required ComposerPlan Plan { get; init; }
    /// <summary>What was decided where the text left something open, for the person.</summary>
    public List<string> Notes { get; init; } = [];
    /// <summary>Sentences of the description that are in no step, and names, durations or amounts of it the plan lacks.</summary>
    public List<string> Unread { get; init; } = [];
    /// <summary>Words of the text it is not certain were understood: a model, where there is one, reads the text too.</summary>
    public List<string> Doubts { get; init; } = [];
    /// <summary>Later instructions the rules could not follow.</summary>
    public List<string> UnreadInstructions { get; init; } = [];
    /// <summary>What was done with the later instructions, in the person's language.</summary>
    public List<string> Done { get; init; } = [];
    /// <summary>The text says nothing about what whoever starts enters.</summary>
    public bool NoStartFields { get; init; }
    /// <summary>Of what was proposed for the start, the labels that still stand there.</summary>
    public List<string> Proposed { get; init; } = [];
    /// <summary>The person's own words each step comes from, by its id («start» is whoever starts), for the preview (<see cref="SaidIn"/>).</summary>
    public Dictionary<string, string> Quotes { get; init; } = [];
    /// <summary>The ids of the steps by where the text says them, for the next reading: an instruction changes no step's id.</summary>
    public Dictionary<string, string> StepIds { get; init; } = [];
    /// <summary>How well the plan fits the text (<see cref="TextEvidence.Score"/>).</summary>
    public double Fit { get; init; }
    /// <summary>The steps of the reading that ran out of time (<see cref="ReadingTime"/>): what they would have read is not read, and the
    /// person is told so (<see cref="ReadingTime.Note"/>, the first of <see cref="Notes"/>).</summary>
    public List<string> Lost { get; init; } = [];
    /// <summary>Everything the text says is in the plan, and nothing in it is a guess: no model could add to it.</summary>
    public bool Sure => Unread.Count == 0 && UnreadInstructions.Count == 0 && Doubts.Count == 0 && Lost.Count == 0;
    /// <summary>The reading ran out of time (<see cref="ReadingTime"/>) before it gave a plan: <see cref="Plan"/> is empty, and the model or the
    /// sentences make it, with <see cref="ReadingTime.Note"/> for the person — as with no reading at all, the person is told why.</summary>
    public bool OutOfTime { get; init; }

    internal static ReadPlan Late(IEnumerable<string> lost) => new() { Plan = new ComposerPlan(), OutOfTime = true, Lost = [.. lost], Notes = [ReadingTime.Note] };
}

/// <summary>What <see cref="IComposerReader.Hold"/> took out of a model's plan, and how well the rest fits the text.</summary>
public sealed record HeldPlan(List<string> Dropped, List<string> Missing, double Fit)
{
    /// <summary>The reading of the text ran out of time (<see cref="ReadingTime"/>): nothing a reading cut short did not see is taken out of the
    /// plan, and the person is told that a part of the text was not read (<see cref="ReadingTime.Note"/>).</summary>
    public bool OutOfTime { get; init; }
}

/// <summary>Reads a description (and the later instructions) into a plan by rules, and holds a model's plan to the text.</summary>
public interface IComposerReader
{
    /// <summary>The plan the text gives, or null when it cannot be read well enough: the model (or, without one, the
    /// sentences) then makes it — and so too when the reading ran out of time before it gave a plan, which comes back as one of nothing
    /// (<see cref="ReadPlan.OutOfTime"/>) so that the person is told. <paramref name="ids"/>: the step ids of the earlier reading.
    /// <paramref name="catalog"/>: what the person may see of the organisation's forms: one the text names is proposed as it is.
    /// <paramref name="proposed"/>: the fields proposed for the start of a description that names none.</summary>
    Task<ReadPlan?> Read(UserContext who, string description, IReadOnlyList<string> instructions, string? name, IReadOnlyDictionary<string, string>? ids, CatalogSnapshot catalog, IReadOnlyList<PlanField>? proposed = null, CancellationToken ct = default);

    /// <summary>Takes out of a model's plan what the text does not say (a deadline, an amount, a notification, a person nobody
    /// named), and says what the plan still lacks; within the time of a reading (<see cref="HeldPlan.OutOfTime"/>).</summary>
    Task<HeldPlan> Hold(UserContext who, ComposerPlan plan, string description, IReadOnlyList<string> instructions, CancellationToken ct = default);
}

public sealed class ComposerReader(IComposerDirectory directory, ILogger<ComposerReader> log) : IComposerReader
{
    /// <summary>Most sentences quoted in a note.</summary>
    private const int MaxQuoted = 4;

    private Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string description, IReadOnlyList<string> instructions, CancellationToken ct) =>
        directory.Names(who, description + "\n" + string.Join("\n", instructions), ct);

    private static ProcessReading Reading(IReadOnlyList<DirectoryHint> names, string description, IReadOnlyList<string> instructions, IReadOnlyList<PlanField>? proposed = null) =>
        new(description, instructions, names.Select(n => (n.Kind, n.Name)), proposed?.Select(f => new SaidLabel(f.Label, f.Options, f.Lookup, !f.Required, -1, -1)).ToList());

    public async Task<ReadPlan?> Read(UserContext who, string description, IReadOnlyList<string> instructions, string? name, IReadOnlyDictionary<string, string>? ids, CatalogSnapshot catalog, IReadOnlyList<PlanField>? proposed = null, CancellationToken ct = default)
    {
        try
        {
            var read = Read(await Names(who, description, instructions, ct), description, instructions, name, ids, catalog, proposed ?? []);
            // (the steps, never the words: they are the person's own)
            if (read is { Lost.Count: > 0 }) log.LogWarning("A description took the rules past their time; not read: {Steps}", string.Join(", ", read.Lost));
            return read;
        }
        // (past its time outside the steps it leaves, it gives no plan; the person is told so on whatever is made instead)
        catch (Exception e) when (Stumbled(e)) { return ReadingTime.Out(e) ? ReadPlan.Late([nameof(Read)]) : null; }
    }

    private bool Stumbled(Exception e) => Stumbled(e, log);

    /// <summary>Whatever a person writes: a text the rules stumble over is one they do not read (the words are never logged: they are the
    /// person's own). The form agent's reading (<see cref="Drafts.FormDrafts"/>) goes by it too.</summary>
    internal static bool Stumbled(Exception e, ILogger log)
    {
        if (ReadingTime.Out(e))
        {
            // (a pattern or the whole reading past its time, outside the steps that are left then: the model, or the sentences, read it)
            log.LogWarning("A description took the rules past their time: {Kind} at {Where}", e.GetType().Name, e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains(nameof(Raval), StringComparison.Ordinal))?.Trim());
            return true;
        }
        if (e is not (ArgumentException or InvalidOperationException or IndexOutOfRangeException or NullReferenceException or KeyNotFoundException or ArithmeticException))
            return false;
        log.LogError("The rules failed on a description: {Kind} at {Where}", e.GetType().Name, e.StackTrace?.Split('\n').FirstOrDefault(l => l.Contains(nameof(Raval), StringComparison.Ordinal))?.Trim());
        return true;
    }

    private static ReadPlan? Read(IReadOnlyList<DirectoryHint> names, string description, IReadOnlyList<string> instructions, string? name, IReadOnlyDictionary<string, string>? ids, CatalogSnapshot catalog, IReadOnlyList<PlanField> proposed)
    {
        // (a reading has a limit of time of its own: past it, the steps left are not taken and the person is told)
        using var time = ReadingTime.Start();
        var reading = Reading(names, description, instructions, proposed);
        // (a reading cut short that gives no plan may be one that would have given it: the person is told)
        if (Planned(reading, ids) is not { } read) return reading.Lost.Count > 0 ? ReadPlan.Late(reading.Lost) : null;
        var plan = read.Plan;
        plan.Name = ProcessName.Settle(plan.Name, name, description, reading);
        plan.Summary = Summary(plan);
        var added = new List<ReadingForms.Added>();
        plan.Forms = ReadingForms.Make(read, reading, added);
        var starts = reading.Passages.FirstOrDefault(p => p.Act == Act.Start);
        var start = starts?.Labels.Select(l => l.Label).ToList() ?? [];
        // what was proposed stands as it was proposed
        var standing = proposed.Where(f => start.Contains(f.Label)).ToList();
        foreach (var section in plan.Forms.Where(f => f.Role == FormRoles.Case).SelectMany(f => f.Sections))
            for (var i = 0; i < section.Fields.Count; i++)
                if (section.Fields[i] is { Step: null or "start" } field && standing.Find(f => f.Label == field.Label) is { } as0) section.Fields[i] = as0;
        // «کارمند درخواست مرخصی را ثبت می‌کند»: the organisation has that form (what a later instruction asks for besides is added to it)
        var known = proposed.Count == 0 && (starts is null || !starts.Labels.Any(l => l.From >= 0 && reading.Text.PartOf(l.From) == 0)) && KnownForms.AtStart(plan, catalog, starts is null ? "" : Said(reading, starts));
        if (known)
        {
            // (what the text does not name is not asked of a form that has no place for it)
            foreach (var s in plan.Forms[0].Sections) s.Fields.RemoveAll(f => added.Any(a => a.Label == f.Label));
            plan.Forms[0].Sections.RemoveAll(s => s.Fields.Count == 0);
            added.Clear();
        }
        KnownForms.InSteps(plan, catalog, read.Steps.GroupBy(s => s.Step.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => Said(reading, g.First().Passage), StringComparer.Ordinal));
        added.RemoveAll(a => PlanParser.FindField(plan, a.Label) is null);
        // what a condition compares and nobody is said to enter is entered at the start — but the days between two dates are counted from them
        foreach (var f in TextEvidence.Compared(PlanParser.Flatten(plan.Steps)).Distinct().ToList())
            if (PlanParser.FindField(plan, f) is null && !Counted(plan, reading, read.Notes, f)) read.Notes.Add($"شرح نمی‌گوید چه کسی «{f}» را وارد می‌کند؛ در فرم آغاز پرسیده می‌شود.");
        var evidence = new TextEvidence(reading);
        var unread = Quoted(read.Unread.Where(c => c.Part == 0).GroupBy(c => c.Sentence).Select(g => reading.Text.Raw([.. g.SelectMany(c => c.At).Order()]))
            .Concat(evidence.Missing(plan, start).Select(g => g.Words)).Select(reading.AsWritten));
        PlanParser.EnsureForms(plan, fillGaps: true);
        if (added.Count > 0) read.Notes.Add($"این فیلدهای اختیاری برای ثبت نتیجهٔ کارها گذاشته شدند و در شرح نیستند: {string.Join("، ", added.Select(a => $"«{a.Label}»").Distinct())}.");
        if (read.Starter is { } starter) read.Notes.Add($"شرح می‌گوید «{starter}» درخواست را ثبت می‌کند؛ پس از ساخت، دسترسی «شروع فرایند» را به همان‌ها بدهید.");
        // an approval the text does not say the refusal of ends the case
        if (PlanParser.Flatten(plan.Steps).Where(s => s.Kind == StepKinds.Approval && s.OnReject is null).Select(s => $"«{s.Name}»").ToList() is { Count: > 0 } silent)
            read.Notes.Add($"شرح نمی‌گوید اگر {string.Join(" یا ", silent.Take(MaxQuoted))} رد شود چه شود؛ پرونده پایان می‌یابد. اگر باید برای اصلاح برگردد، بگویید.");
        for (var i = 0; i < read.Notes.Count; i++) read.Notes[i] = reading.AsWritten(read.Notes[i]);
        // (a step's words with the condition it stands under)
        var words = read.Steps.GroupBy(s => s.Step.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => (g.First().Passage.When is { At.Count: > 0 } when ? reading.Text.Raw(when.At) + " " : "") + Said(reading, g.First().Passage), StringComparer.Ordinal);
        if (starts is not null) words[SaidIn.Start] = Said(reading, starts);
        return new ReadPlan
        {
            Quotes = SaidIn.Of(plan, description, instructions, words),
            Plan = plan, Notes = [.. reading.Lost.Count > 0 ? [ReadingTime.Note] : Array.Empty<string>(), .. read.Notes.Distinct()], Lost = [.. reading.Lost], Unread = unread, Doubts = [.. read.Doubts], StepIds = read.Ids, Fit = evidence.Score(plan, start), NoStartFields = start.Count == 0 && !known, Proposed = [.. standing.Select(f => f.Label)],
            UnreadInstructions = [.. reading.Changes.Where(c => c.Kind == SaidChange.Unread).Select(c => c.Said).Distinct()],
            Done = [.. reading.Changes.Select(c => Told(c, read)).OfType<string>().Distinct()],
        };
    }

    /// <summary>«اگر بیشتر از ده روز شد» where the first and the last day are entered: a field that counts them, beside the last (<see cref="WorkedOut.OfDates"/>);
    /// so too by how much a number rises or falls (<see cref="WorkedOut.OfChange"/>).</summary>
    private static bool Counted(ComposerPlan plan, ProcessReading reading, List<string> notes, string label)
    {
        // («اگر افزایش اجاره بیش از ۲۵ درصد باشد»: from what it is now and what is asked for)
        if (WorkedOut.OfChange(label, [.. reading.Passages.SelectMany(p => p.Labels)]) is { } change && PlanParser.FindField(plan, change.First) is not null)
            foreach (var section in plan.Forms.SelectMany(f => f.Sections))
            {
                var at = section.Fields.FindIndex(f => PlanParser.SameLabel(f.Label, change.Last));
                if (at < 0) continue;
                section.Fields.Insert(at + 1, new PlanField { Label = label, Type = ComposerText.Words(label).Contains("درصد") ? "percent" : section.Fields[at].Type, Step = section.Fields[at].Step, Formula = change.Formula });
                notes.Add($"«{label}» در شرح مقایسه می‌شود و کسی آن را وارد نمی‌کند؛ از «{change.First}» و «{change.Last}» خودکار حساب می‌شود.");
                return true;
            }
        // («اگر بیشتر از ۴ ساعت بود»: from when to when; minutes are asked for)
        var hours = !TextEvidence.Conditions(PlanParser.Flatten(plan.Steps)).Any(c => c.Field is { } f && PlanParser.SameLabel(f, label) && c.Value?.Contains("دقیقه", StringComparison.Ordinal) == true)
            ? WorkedOut.OfTimes(label, [.. reading.Passages.SelectMany(p => p.Labels)]) : null;
        if ((WorkedOut.OfDates(label, [.. reading.Passages.SelectMany(p => p.Labels)]) ?? hours) is not { } days || PlanParser.FindField(plan, days.First) is null) return false;
        foreach (var section in plan.Forms.SelectMany(f => f.Sections))
        {
            var at = section.Fields.FindIndex(f => PlanParser.SameLabel(f.Label, days.Last));
            if (at < 0) continue;
            section.Fields.Insert(at + 1, new PlanField { Label = label, Type = "number", Step = section.Fields[at].Step, Formula = days.Formula, Help = ComposerText.Words(label).Any(w => w is "روز" or "ساعت") ? null : $"خودکار حساب می‌شود، به {(days == hours ? "ساعت" : "روز")}" });
            notes.Add($"«{label}» در شرح مقایسه می‌شود و کسی آن را وارد نمی‌کند؛ از «{days.First}» تا «{days.Last}» خودکار شمرده می‌شود.");
            return true;
        }
        return false;
    }

    /// <summary>What the text says about a passage, in its own words.</summary>
    private static string Said(ProcessReading reading, Passage p) => reading.Moments.Words(string.Join(' ', p.Clauses.Where(c => c.At.Count > 0).Select(c => reading.AsWritten(c) ?? reading.Text.Raw(c.At))));

    /// <summary>The plan of a reading; none past the reading's limit, which then names the planning with the steps it did not take.</summary>
    private static ReadingPlanner? Planned(ProcessReading reading, IReadOnlyDictionary<string, string>? ids)
    {
        try { return ReadingPlanner.Make(reading, ids); }
        catch (Exception e) when (ReadingTime.Out(e))
        {
            reading.Lost.Add(nameof(ReadingPlanner));
            return null;
        }
    }

    /// <summary>The steps in one line, as the preview's summary.</summary>
    private static string? Summary(ComposerPlan plan)
    {
        var names = PlanParser.Flatten(plan.Steps).Where(s => s.Kind is not (StepKinds.Decision or StepKinds.Parallel or StepKinds.End)).Select(s => s.Name).Where(n => n.Length > 0).ToList();
        return names.Count == 0 ? null : PlanParser.Short(string.Join(" ← ", names), 300);
    }

    public async Task<HeldPlan> Hold(UserContext who, ComposerPlan plan, string description, IReadOnlyList<string> instructions, CancellationToken ct = default)
    {
        try { return Hold(await Names(who, description, instructions, ct), description, instructions, plan); }
        catch (Exception e) when (Stumbled(e)) { return new HeldPlan([], [], 0) { OutOfTime = ReadingTime.Out(e) }; }
    }

    private static HeldPlan Hold(IReadOnlyList<DirectoryHint> names, string description, IReadOnlyList<string> instructions, ComposerPlan plan)
    {
        // (the reading that holds a plan has the limit of a reading, and its evidence with it: ReadingTime)
        using var time = ReadingTime.Start();
        var reading = Reading(names, description, instructions);
        var evidence = new TextEvidence(reading);
        // (what a reading cut short did not see is not taken out: it may be what it would have read; past the limit while the plan is held,
        // what was taken out before it is still told)
        var dropped = new List<string>();
        if (reading.Lost.Count == 0)
        {
            try { Drop(plan, evidence, dropped); }
            catch (Exception e) when (ReadingTime.Out(e)) { reading.Lost.Add(nameof(Drop)); }
            dropped.Reverse();
        }
        // («۱۰ روز کاری صبر می‌کنیم»: what a wait is counted in is the text's to say)
        foreach (var s in PlanParser.Flatten(plan.Steps).Where(s => s is { Kind: StepKinds.Wait, Wait: not null })) s.WaitWorking = reading.InWorkingTime(s.Wait!);
        // (its forms come later: what the start form will hold is neither missed nor counted against it)
        var start = plan.Forms.Count > 0 ? plan.Forms.SelectMany(f => f.Sections).SelectMany(s => s.Fields).Where(f => f.Step is null or "start").Select(f => f.Label).ToList()
            : reading.Passages.FirstOrDefault(p => p.Act == Act.Start)?.Labels.Select(l => l.Label).ToList() ?? [];
        var missing = evidence.Missing(plan, start);
        return new HeldPlan(dropped, Quoted(missing.Select(m => m.Words)), evidence.Score(plan, start)) { OutOfTime = reading.Lost.Count > 0 };
    }

    /// <summary>What the text does not say, out of the plan: each named for the note (last first: the caller turns them round).</summary>
    private static void Drop(ComposerPlan plan, TextEvidence evidence, List<string> dropped)
    {
        void Say(string what) { if (!dropped.Contains(what)) dropped.Add(what); }
        if (plan.CaseDue is { } due && !evidence.SaysTime(due)) { plan.CaseDue = null; Say("مهلت پرونده"); }
        PlanCondition? Held(PlanCondition? c, string of)
        {
            if (c is null) return null;
            c.All.RemoveAll(x => Held(x, of) is null);
            c.Any.RemoveAll(x => Held(x, of) is null);
            if (evidence.SaysAmount(c)) return c;
            Say($"شرط «{of}»");
            return null;
        }
        void Walk(List<PlanStep> steps)
        {
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                var s = steps[i];
                if (s.Kind == StepKinds.Notify && !evidence.SaysNotices) { steps.RemoveAt(i); Say($"اطلاع‌رسانی «{s.Name}»"); continue; }
                if (s.Due is not null && !evidence.SaysTime(s.Due)) { s.Due = null; Say($"مهلت «{s.Name}»"); }
                if (s.Escalation is { } e && !(evidence.SaysTime(e.After) && (e.After.Length > 0 || evidence.SaysLate))) { s.Escalation = null; Say($"پیگیری «{s.Name}»"); }
                if (s.OnlyIf is not null) s.OnlyIf = Held(s.OnlyIf, s.Name);
                // somebody nobody named: the person is asked
                if (s.Kind is StepKinds.Task or StepKinds.Approval && s.Actor is { } a && !evidence.SaysActor(a)) { s.Actor = new PlanActor { Text = "" }; Say($"انجام‌دهندهٔ «{s.Name}»"); }
                s.Fills.RemoveAll(f => { var said = evidence.SaysLabel(f); if (!said) Say($"«{f}»"); return !said; });
                foreach (var b in s.Branches) { b.When = Held(b.When, b.Name ?? s.Name); Walk(b.Steps); }
            }
        }
        Walk(plan.Steps);
    }

    private static List<string> Quoted(IEnumerable<string> sentences) => [.. sentences.Select(s => PlanParser.Short(s, 160)).OfType<string>().Distinct().Take(MaxQuoted)];

    /// <summary>A change of a later instruction, told in a few words.</summary>
    private static string? Told(SaidChange c, ReadingPlanner read)
    {
        string? step = c.About is { } p ? read.Steps.FirstOrDefault(s => s.Passage == p)?.Step.Name : null;
        string Duration() => Bpm.Calendar.IsoDuration.TryParse(c.Detail, out var d) ? Compile.CompileText.Duration(d, true) : c.Detail ?? "";
        return c.Kind switch
        {
            SaidChange.Removed => $"برداشته شد: «{PlanParser.Short(c.Detail, 80)}»",
            SaidChange.FieldRemoved => $"فیلد «{c.Detail}» از فرم برداشته شد.",
            SaidChange.FieldAdded => $"فیلد «{c.Detail}» افزوده شد.",
            SaidChange.FieldChanged => $"فیلد «{c.Detail}» تغییر کرد.",
            SaidChange.Who when step is not null => $"«{step}» به «{c.Detail}» سپرده شد.",
            SaidChange.Due when c.Detail is not null => step is null ? $"مهلت مراحل {Duration()} شد." : $"مهلت «{step}» {Duration()} شد.",
            SaidChange.Due when step is not null => $"مهلت «{step}» برداشته شد.",
            SaidChange.Case => $"مهلت کل پرونده {Duration()} شد.",
            SaidChange.Amount => $"مبلغ شرط «{c.Detail}» شد.",
            SaidChange.When when step is not null => $"شرط «{step}» تغییر کرد.",
            SaidChange.Reject when step is not null => $"نتیجهٔ رد در «{step}» تغییر کرد.",
            SaidChange.Reject => "نتیجهٔ رد در تأییدها تغییر کرد.",
            SaidChange.Pick when step is not null => $"کارهای «{step}» {(c.Detail == "roundRobin" ? "به نوبت" : "به کم‌کارترین")} داده می‌شود.",
            SaidChange.Moved when step is not null => $"جای «{step}» تغییر کرد.",
            SaidChange.Added when step is not null => $"«{step}» افزوده شد.",
            SaidChange.Together => "این کارها هم‌زمان شدند.",
            SaidChange.Notice => $"اطلاع‌رسانی با {(c.Detail == "sms" ? "پیامک" : "ایمیل")} شد.",
            SaidChange.Named => $"نام فرایند «{c.Detail}» شد.",
            _ => null,
        };
    }
}
