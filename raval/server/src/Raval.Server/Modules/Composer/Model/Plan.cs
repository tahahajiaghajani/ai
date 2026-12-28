namespace Raval.Modules.Composer.Model;

// Shared contract of the composer (docs/spec/COMPOSER.md): what the agents produce and the compiler consumes. Nothing here
// is trusted — every name, key, duration and condition is checked by the compiler. Serialised camelCase into
// bpm.compositions.state with ComposerJson.Options. Changes go through the spec, not a workstream.

/// <summary>
/// A process as the composer's agents describe it, before anything is resolved: steps in order (block-structured: a
/// decision or a parallel step holds its branches, one level deep), the people of each step as the person named them
/// (<see cref="PlanActor"/>), the information the process collects (<see cref="PlanForm"/>) and conditions over it, in
/// words and in structure (<see cref="PlanCondition"/>).
/// </summary>
public sealed class ComposerPlan
{
    /// <summary>The process's Persian name.</summary>
    public string Name { get; set; } = "";
    /// <summary>A short Persian description of the process (the process's description when created).</summary>
    public string? Summary { get; set; }
    public string? Category { get; set; }
    /// <summary>Deadline of the whole case: ISO 8601 duration in working time.</summary>
    public string? CaseDue { get; set; }
    /// <summary>The main path in order. Step ids are unique across all steps, branches included.</summary>
    public List<PlanStep> Steps { get; set; } = [];
    /// <summary>The case form first (<see cref="FormRoles.Case"/>), then step forms.</summary>
    public List<PlanForm> Forms { get; set; } = [];
}

public static class StepKinds
{
    /// <summary>A person does work or enters information.</summary>
    public const string Task = "task";
    /// <summary>A person approves or rejects (outcome approve | reject).</summary>
    public const string Approval = "approval";
    /// <summary>The system tells someone (the engine's notification connector).</summary>
    public const string Notify = "notify";
    /// <summary>Waits for a duration (timer).</summary>
    public const string Wait = "wait";
    /// <summary>Exclusive branches chosen by their conditions.</summary>
    public const string Decision = "decision";
    /// <summary>Branches at the same time, joined after.</summary>
    public const string Parallel = "parallel";
    /// <summary>A system operation: a record in a form, a decision table, an inquiry.</summary>
    public const string Operation = "operation";
    /// <summary>Ends the case here (on a branch).</summary>
    public const string End = "end";

    public static readonly string[] All = [Task, Approval, Notify, Wait, Decision, Parallel, Operation, End];
}

public sealed class PlanStep
{
    /// <summary>Latin, unique in the plan («s1»). The BPMN node of a step is <c>Activity_&lt;Id&gt;</c>.</summary>
    public string Id { get; set; } = "";
    /// <summary>Persian, short, with a verb («بررسی کارشناس اعتبارات»).</summary>
    public string Name { get; set; } = "";
    /// <summary>One of <see cref="StepKinds"/>.</summary>
    public string Kind { get; set; } = StepKinds.Task;
    /// <summary>Who does the step (task, approval) — null for system steps.</summary>
    public PlanActor? Actor { get; set; }
    /// <summary>Persian labels of the information this step enters (editable there; required when the field is).</summary>
    public List<string> Fills { get; set; } = [];
    /// <summary>Labels of information hidden from this step's performer (otherwise information entered earlier is read-only).</summary>
    public List<string> Hides { get; set; } = [];
    /// <summary>ISO 8601 duration in working time, or a day the case knows («[تاریخ بازگشت]»، «[تاریخ سفر] - P3D»: <see cref="PlanMoment"/>).</summary>
    public string? Due { get; set; }
    public PlanEscalation? Escalation { get; set; }
    /// <summary>Messages while the step waits to be done («یک روز قبل از پایان مهلت»، «هر روز»), to whoever has it or to somebody else.</summary>
    public List<PlanReminder> Reminders { get; set; } = [];
    /// <summary>approval: what a rejection does — end (default) | initiator (back to the initiator to correct, then this
    /// step again) | previous (back to the step before) | continue (on to the next step).</summary>
    public string? OnReject { get; set; }
    /// <summary>approval, <see cref="OnReject"/> previous: the id of the earlier step it goes back to, when it is not the one right
    /// before («اگر مدیر مالی رد کرد، به رئیس شعبه برگردد»).</summary>
    public string? RejectTo { get; set; }
    /// <summary>The step happens only when this holds (else it is skipped).</summary>
    public PlanCondition? OnlyIf { get; set; }
    /// <summary>Outcomes besides approve/reject the step offers (Persian labels; the compiler makes the keys).</summary>
    public List<string> Outcomes { get; set; } = [];
    /// <summary>notify: whom and what.</summary>
    public PlanNotice? Notice { get; set; }
    /// <summary>wait: ISO 8601 duration, or the day it waits for (<see cref="PlanMoment"/>).</summary>
    public string? Wait { get; set; }
    /// <summary>wait: a length of time that is counted in working time («۱۰ روز کاری»), not by the clock.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool WaitWorking { get; set; }
    /// <summary>operation: what to do.</summary>
    public PlanOperation? Operation { get; set; }
    /// <summary>decision/parallel: the branches (their steps hold no branches of their own).</summary>
    public List<PlanBranch> Branches { get; set; } = [];
    /// <summary>The <see cref="PlanForm.Ref"/> of a step form this step fills instead of the case form.</summary>
    public string? Form { get; set; }

    /// <summary>Everybody it names: who does it, whom it tells, who hears of it when it is late.</summary>
    public IEnumerable<PlanActor> Everybody() => new[] { Actor, Notice?.To, Escalation?.To }.Concat(Reminders.Select(r => r.To)).OfType<PlanActor>();
}

/// <summary>
/// A day the case knows, as a plan writes it where a length of time could stand: information that is entered («[تاریخ بازگشت]»), or so long before or after it («[تاریخ سفر] - P3D»،
/// «[تاریخ تحویل] + P5D»); «[امروز]» is the day the step begins.
/// </summary>
/// <param name="Label">The information, as the plan calls it.</param>
/// <param name="Shift">ISO 8601 duration of calendar time; null: the day itself.</param>
/// <param name="Before">The shift is before that day.</param>
public sealed partial record PlanMoment(string Label, string? Shift = null, bool Before = false)
{
    public const string Today = "امروز";
    /// <summary>In a <see cref="PlanReminder"/>: the deadline of its step.</summary>
    public const string Deadline = "مهلت";

    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*\[\s*(?<l>[^\[\]]{1,200}?)\s*\]\s*(?:(?<s>[+\-−–])\s*(?<d>[Pp][0-9A-Za-z۰-۹.]{1,30})\s*)?$", System.Text.RegularExpressions.RegexOptions.None, ReadingTime.PatternMs)]
    private static partial System.Text.RegularExpressions.Regex Written();

    /// <summary>The moment a deadline or a wait says; null for a length of time (or anything else).</summary>
    public static PlanMoment? Of(string? text) =>
        text is not null && text.Contains('[') && Written().Match(text) is { Success: true } m
            ? m.Groups["d"].Success ? new PlanMoment(m.Groups["l"].Value, m.Groups["d"].Value.ToUpperInvariant(), m.Groups["s"].Value != "+") : new PlanMoment(m.Groups["l"].Value) : null;

    public override string ToString() => Shift is null ? $"[{Label}]" : $"[{Label}] {(Before ? '-' : '+')} {Shift}";

    /// <summary>
    /// The same moment counted from a deadline that is a time of the same day of the case: where the deadline is «[تاریخ جلسه] - P1D», «[تاریخ جلسه] - P2D» is «[مهلت] - P1D», and
    /// «[تاریخ جلسه]» a day after it. Null where a shift is no length of time.
    /// </summary>
    public PlanMoment? FromDeadline(PlanMoment due) => Moved(Deadline, due, back: true);

    /// <summary>The other way: «[مهلت] - P1D» of a step that is due by «[تاریخ جلسه] - P1D» is «[تاریخ جلسه] - P2D».</summary>
    public PlanMoment? OfDay(PlanMoment due) => Moved(due.Label, due, back: false);

    private PlanMoment? Moved(string label, PlanMoment by, bool back)
    {
        if (by.Shift is null) return this with { Label = label };
        if (Shift is null) return new(label, by.Shift, back != by.Before);
        if (!Bpm.Calendar.IsoDuration.TryParse(Shift, out var a) || !Bpm.Calendar.IsoDuration.TryParse(by.Shift, out var b)) return null;
        var gap = a.Approximate * (Before ? -1 : 1) + b.Approximate * (by.Before == back ? 1 : -1);
        var whole = gap.Duration();
        return gap == TimeSpan.Zero ? new(label) : new(label, whole.TotalDays == Math.Floor(whole.TotalDays) ? $"P{whole.TotalDays:0}D" : $"PT{Math.Ceiling(whole.TotalHours):0}H", gap < TimeSpan.Zero);
    }
}

public sealed class PlanBranch
{
    public string? Name { get; set; }
    /// <summary>decision: when this branch is taken.</summary>
    public PlanCondition? When { get; set; }
    /// <summary>decision: the branch taken when no other holds.</summary>
    public bool Otherwise { get; set; }
    public List<PlanStep> Steps { get; set; } = [];
}

public static class ActorKinds
{
    public const string Person = "person";
    public const string Group = "group";
    /// <summary>A business role (سمت): «رئیس شعبه», «کارشناس اعتبارات».</summary>
    public const string Role = "role";
    /// <summary>Anyone in an org unit (they claim the task).</summary>
    public const string Unit = "unit";
    /// <summary>The manager of a named unit, of a kind of unit above the initiator, or of the initiator's unit.</summary>
    public const string UnitManager = "unitManager";
    public const string Initiator = "initiator";
    /// <summary>The manager of whoever started, or of the person <see cref="PlanActor.Of"/> chooses.</summary>
    public const string InitiatorManager = "initiatorManager";
    /// <summary><see cref="PlanActor.Levels"/> levels above the initiator.</summary>
    public const string ManagerChain = "managerChain";
    /// <summary>The manager of the previous step's performer.</summary>
    public const string PreviousManager = "previousManager";
    /// <summary>Whoever did an earlier step (<see cref="PlanActor.Step"/>).</summary>
    public const string SameAs = "sameAs";
    /// <summary>A person holding a skill (<see cref="PlanActor.Name"/>) at a level (<see cref="PlanActor.Levels"/>).</summary>
    public const string Skill = "skill";
    /// <summary>No person (operations, notifications).</summary>
    public const string System = "system";

    public static readonly string[] All =
        [Person, Group, Role, Unit, UnitManager, Initiator, InitiatorManager, ManagerChain, PreviousManager, SameAs, Skill, System];
}

public sealed class PlanActor
{
    /// <summary>The words the person used («رئیس شعبهٔ متقاضی»).</summary>
    public string Text { get; set; } = "";
    /// <summary>One of <see cref="ActorKinds"/>.</summary>
    public string Kind { get; set; } = ActorKinds.Role;
    /// <summary>The name to look up: a person's, group's, role's, unit's or skill's.</summary>
    public string? Name { get; set; }
    /// <summary>role/unitManager: where — "initiator" (the initiator's unit and those above it), a unit's name, or a
    /// unit kind («شعبه», «اداره»).</summary>
    public string? Unit { get; set; }
    /// <summary>managerChain: levels (1–5); skill: the minimum level (1–5).</summary>
    public int? Levels { get; set; }
    /// <summary>initiatorManager: the field of the case that chooses whose manager it is («نام کارمند», where somebody else starts the
    /// case for them: «کارشناس منابع انسانی … برای کارمند ثبت می‌کند. مدیر مستقیم کارمند …»); null is whoever started. unitManager, role: the field
    /// that chooses the unit, when the words do not name it («مدیر واحد» of somebody whose unit is entered, «رئیس همان شعبه»).</summary>
    public string? Of { get; set; }
    /// <summary>claim (the candidates claim it; default) | roundRobin | leastLoaded.</summary>
    public string? Pick { get; set; }
    /// <summary>sameAs: the earlier step's id.</summary>
    public string? Step { get; set; }
    /// <summary>Others who may do it instead («رئیس شعبه <em>یا</em> معاون شعبه»): whoever of them takes it first.</summary>
    public List<PlanActor>? Or { get; set; }
    /// <summary>What the description says right after these words, when it may be a name («مدیر مالی | حسین موسوی»): only the
    /// directory reads it, to recognise a person it holds; it never reaches a model.</summary>
    public string? After { get; set; }
}

public sealed class PlanEscalation
{
    /// <summary>ISO 8601 duration after the step's deadline.</summary>
    public string After { get; set; } = "";
    /// <summary>remind | reassign | notify | end (the case ends without them: «خودکار رد شود») | continue (it goes on without them: «تأیید شده تلقی می‌شود»).</summary>
    public string Action { get; set; } = "remind";
    public PlanActor? To { get; set; }
}

/// <summary>A message while a step waits to be done; what becomes of the step once it is late is <see cref="PlanEscalation"/>.</summary>
public sealed class PlanReminder
{
    /// <summary>When: so long after the step began (ISO 8601, working time), or by its deadline as a <see cref="PlanMoment"/> («[مهلت] - P1D»: a day before it, «[مهلت]»: as it passes,
    /// «[مهلت] + P2D»). Empty where <see cref="Every"/> says it all.</summary>
    public string At { get; set; } = "";
    /// <summary>ISO 8601 duration: again each time so long has passed, until the step is done; null: once.</summary>
    public string? Every { get; set; }
    /// <summary>Who is told; null: whoever has the step.</summary>
    public PlanActor? To { get; set; }
    /// <summary>The manager of whoever has the step is told.</summary>
    public bool Manager { get; set; }
}

public sealed class PlanNotice
{
    public PlanActor? To { get; set; }
    public string? Message { get; set; }
    /// <summary>inbox (default) | email | sms.</summary>
    public string? Channel { get; set; }
}

public sealed class PlanOperation
{
    /// <summary>record (a record in another form) | decision (a decision table) | inquiry (a web service).</summary>
    public string Type { get; set; } = "";
    /// <summary>The form, decision table or connection as the person named it.</summary>
    public string Name { get; set; } = "";
}

public static class ConditionOps
{
    public const string Gt = "gt", Gte = "gte", Lt = "lt", Lte = "lte", Eq = "eq", Neq = "neq", In = "in",
        Empty = "empty", NotEmpty = "notEmpty", IsTrue = "isTrue", IsFalse = "isFalse", Contains = "contains";

    public static readonly string[] All = [Gt, Gte, Lt, Lte, Eq, Neq, In, Empty, NotEmpty, IsTrue, IsFalse, Contains];
}

/// <summary>A condition in structure (a field compared with a value, or a step's outcome, or all/any of others) and in
/// the person's words (<see cref="Text"/>, shown in the preview).</summary>
public sealed class PlanCondition
{
    public string? Text { get; set; }
    /// <summary>The information compared, by its Persian label (or its key).</summary>
    public string? Field { get; set; }
    /// <summary>One of <see cref="ConditionOps"/>.</summary>
    public string? Op { get; set; }
    /// <summary>The value as written: Persian digits, «هزار/میلیون/میلیارد», «ریال/تومان», an option's label — or other information of the case in brackets
    /// («مبلغ درخواستی بیشتر از سقف مجاز»: «[سقف مجاز]»).</summary>
    public string? Value { get; set; }
    /// <summary>The information the field is compared with, where the value names it («[سقف مجاز]»); null for a value.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Against => Value?.Trim() is ['[', _, .., ']'] v && v.IndexOf(']') == v.Length - 1 ? v[1..^1].Trim() : null;
    /// <summary>in: the values.</summary>
    public List<string> Values { get; set; } = [];
    /// <summary>On a step's outcome: the step's id …</summary>
    public string? Step { get; set; }
    /// <summary>… and approve | reject | one of its <see cref="PlanStep.Outcomes"/>.</summary>
    public string? Outcome { get; set; }
    /// <summary>Every one of these (and-ed with the rest of this condition).</summary>
    public List<PlanCondition> All { get; set; } = [];
    /// <summary>At least one of these.</summary>
    public List<PlanCondition> Any { get; set; } = [];
}

public static class FormRoles
{
    /// <summary>The case's form: the start form, edited by the steps (mode "case").</summary>
    public const string Case = "case";
    /// <summary>A form of one step (mode "task": a record of its own).</summary>
    public const string Step = "step";
}

public sealed class PlanForm
{
    /// <summary>The plan's own name for the form ("case", "f2" …), referred to by <see cref="PlanStep.Form"/>.</summary>
    public string Ref { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>One of <see cref="FormRoles"/>.</summary>
    public string Role { get; set; } = FormRoles.Case;
    /// <summary>step forms: the step that fills it.</summary>
    public string? Step { get; set; }
    /// <summary>The key of an existing published form the agent proposes to reuse as is.</summary>
    public string? Existing { get; set; }
    public List<PlanSection> Sections { get; set; } = [];
}

public sealed class PlanSection
{
    public string? Title { get; set; }
    /// <summary>The form the text wants these in, by its name («کارشناس خرید فرم استعلام قیمت را پر می‌کند»): this section of the case form, or a form of its own where the person
    /// says so (docs/spec/COMPOSER.md §3.1).</summary>
    public string? Form { get; set; }
    public List<PlanField> Fields { get; set; } = [];
}

public sealed partial class PlanField
{
    /// <summary>Persian label.</summary>
    public string Label { get; set; } = "";
    /// <summary>One of <c>FormAi</c>'s generated types, or "lookup".</summary>
    public string Type { get; set; } = "text";
    public bool Required { get; set; }
    /// <summary>Choices (Persian labels) of select/radio/multiselect/checkboxes.</summary>
    public List<string> Options { get; set; } = [];
    public string? Help { get; set; }
    /// <summary>Who enters it: "start" (the initiator, on the start form) or a step's id.</summary>
    public string? Step { get; set; }
    /// <summary>The label of a known field (catalog) this one is.</summary>
    public string? Existing { get; set; }
    /// <summary>lookup: the title of the list (a form of kind list) it points to.</summary>
    public string? Lookup { get; set; }
    /// <summary>A Latin key proposed for a new field (the form agent's); without one it is made from the label.</summary>
    public string? Key { get; set; }
    /// <summary>Taken from a form of the organisation that marks it sensitive: the mark stays whatever becomes of that form, and its
    /// options are nowhere in the plan. Never a model's to say.</summary>
    public bool Sensitive { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    /// <summary>The fewest and the most letters or digits of a text («۱۰ رقمی»).</summary>
    public int? MinLength { get; set; }
    public int? MaxLength { get; set; }
    /// <summary>What stands there at first, as the person says it: an option's label, a number, «بله», «امروز».</summary>
    public string? Default { get; set; }
    /// <summary>A number nobody enters: how it is worked out from other information of the form, their labels in brackets («[تعداد] * [قیمت واحد]»,
    /// «([امتیاز فنی] + [امتیاز مالی]) / 2», the days from one date to another «[تاریخ پایان] - [تاریخ شروع] + 1»).</summary>
    public string? Formula { get; set; }
    /// <summary>How it must stand to another of the form: «&gt;= [تاریخ شروع]»، «&lt;= [تعداد درخواستی]»; a date also to the day it is entered: «&gt;= [امروز]»، and so long
    /// after or before it: «&gt;= [امروز] + P3D» («حداقل سه روز قبل از تاریخ شروع درخواست شود»).</summary>
    public string? Check { get; set; }
    /// <summary>Asked only when this holds of others of its form: «[نوع مرخصی] = استعلاجی», «[مبلغ] &gt; ۵۰ میلیون تومان», several values with «یا», several of them with
    /// «و»: shown then, and required then if it is; null: always.</summary>
    public string? When { get; set; }

    /// <summary>One comparison of <see cref="When"/>, each where the one before it ended: what is compared, how, and with what («[نوع مرخصی] = استعلاجی یا زایمان»).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\G\s*(?:و\s+)?\[(?<l>[^\[\]]{1,200})\]\s*(?<o><=|>=|!=|=|<|>)\s*(?<v>\[[^\[\]]{1,200}\]|[^\[\]]{1,200}?)\s*(?=\s+و\s+\[|$)", System.Text.RegularExpressions.RegexOptions.None, ReadingTime.PatternMs)]
    internal static partial System.Text.RegularExpressions.Regex WhenPart();

    /// <summary>grid: what each of its rows holds («جدول هزینه‌ها (تاریخ، شرح، مبلغ)»). A column's own <see cref="Formula"/> is over the others of its row; the form's
    /// formulas name all of a column together («[جدول هزینه‌ها › مبلغ]»: their sum).</summary>
    public List<PlanField> Columns { get; set; } = [];

    /// <summary>What stands between a table and its column in a formula.</summary>
    public const char OfTable = '›';
}

/// <summary>The person's answer to a <see cref="ComposerQuestion"/>.</summary>
public sealed class ComposerAnswer
{
    public string QuestionId { get; set; } = "";
    /// <summary>An option's value, or the person's own text when the question allows it.</summary>
    public string Value { get; set; } = "";
    /// <summary>The words the question was about when it was answered (who does the step): when an instruction changes them, the
    /// answer no longer stands.</summary>
    public string? About { get; set; }
}
