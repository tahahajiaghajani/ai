using System.Text.Json.Nodes;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer.Compile;

/// <summary>A step of the plan with what the compiler learns about it. The plan itself is never changed: it is the
/// agents' JSON, compiled again with every answer.</summary>
internal sealed class StepInfo
{
    public required PlanStep Plan { get; init; }
    /// <summary>The plan's id made a safe, unique Latin name (it becomes part of node ids and of expressions).</summary>
    public required string Id { get; init; }
    /// <summary>One of <see cref="StepKinds"/> (an unknown kind compiles as a task, with an error).</summary>
    public required string Kind { get; init; }
    /// <summary>Position in the plan read top to bottom, a decision or parallel step before its branches.</summary>
    public required int Order { get; init; }
    public required string Name { get; init; }
    public StepInfo? Parent { get; init; }
    public int BranchIndex { get; init; } = -1;
    public List<List<StepInfo>> Branches { get; } = [];
    /// <summary>The step's main BPMN node (its task, timer, split gateway or end event).</summary>
    public string NodeId { get; set; } = "";

    /// <summary>Compiled as a user task: tasks, approvals and operations done by hand.</summary>
    public bool Person { get; set; }
    /// <summary>An operation compiled as a task «انجام دستی: …».</summary>
    public bool Manual { get; set; }
    /// <summary>Steps done before this one on every path to it (<see cref="ResolveContext.Earlier"/> keeps their refs).</summary>
    public List<StepInfo> Before { get; set; } = [];

    public JsonObject? Assignment { get; set; }
    public string? ActorDisplay { get; set; }
    public bool ActorResolved { get; set; }
    /// <summary>A question or an issue already says why the step has nobody: the linter's own «no assignment» is noise.</summary>
    public bool ActorReported { get; set; }
    /// <summary>notify: the notification connector's recipients.</summary>
    public JsonNode? NotifyTo { get; set; }

    public FormInfo? StepForm { get; set; }
    public List<FieldInfo> Hides { get; } = [];
    /// <summary>Field states of the form this step shows, in field order.</summary>
    public List<(FieldInfo Field, string State)> States { get; } = [];

    public IsoDuration? Due { get; set; }
    /// <summary>The deadline as a day the case knows: an expression over its variables (<see cref="PlanMoment"/>); then <see cref="Due"/> is null.</summary>
    public string? DueBy { get; set; }
    /// <summary>That day (or what a wait waits for) in words.</summary>
    public string? DueText { get; set; }
    /// <summary>The deadline that is as many days as were entered, as an expression that gives a length of time; null for a day.</summary>
    public string? DueIn { get; set; }
    /// <summary>When the task is taken back and the case ends or goes on by itself: a timer's value.</summary>
    public string? Timeout { get; set; }
    /// <summary>That time since the step began; null where it is the day its deadline is.</summary>
    public IsoDuration? ClosedAfter { get; set; }
    /// <summary>The deadline is said to come near so long before it (the engine tells whoever has the task then); null: when most of the time is gone.</summary>
    public IsoDuration? WarnBefore { get; set; }
    /// <summary>What happens while the step waits and when it is late, in words (<see cref="ComposedStep.Late"/>).</summary>
    public List<string> Late { get; } = [];
    public string? OnlyIfText { get; set; }
    public string? OnlyIfExpr { get; set; }
    public bool OnlyIfFailed { get; set; }
    /// <summary>decision: each branch's condition (null expression for the default branch).</summary>
    public List<(string? Text, string? Expr, bool Default, bool Failed)> BranchConditions { get; } = [];

    /// <summary>operation record/decision: the form key or decision table key.</summary>
    public string? OperationKey { get; set; }
    public string? OperationTitle { get; set; }
    public JsonArray? Outcomes { get; set; }
    public JsonArray? Reminders { get; set; }
    public JsonArray? Escalations { get; set; }
    /// <summary>approval → initiator: the rework task's node.</summary>
    public string? ReworkNodeId { get; set; }

    public bool IsBlock => Kind is StepKinds.Decision or StepKinds.Parallel;

    public StepRef Ref() => new(Id, NodeId, Name, Kind);

    /// <summary>All steps inside this one's branches, in plan order.</summary>
    public IEnumerable<StepInfo> Descendants() =>
        Branches.SelectMany(b => b).SelectMany(s => s.Descendants().Prepend(s));

    /// <summary>The decision or parallel step this one sits in, at any depth.</summary>
    public IEnumerable<StepInfo> Ancestors()
    {
        for (var p = Parent; p is not null; p = p.Parent) yield return p;
    }
}

/// <summary>A form of the composition: new (created at commit) or an existing published form reused as is.</summary>
internal sealed class FormInfo
{
    public PlanForm? Plan { get; init; }
    public required string Ref { get; init; }
    public required string Title { get; set; }
    /// <summary><see cref="FormRoles"/>.</summary>
    public required string Role { get; init; }
    /// <summary>The steps that fill a step form (the first one enters it).</summary>
    public List<StepInfo> Steps { get; } = [];
    public CatalogForm? Existing { get; set; }
    /// <summary>A new form that starts as a copy of this existing one (the answer «new» to form:&lt;ref&gt;).</summary>
    public CatalogForm? CopyOf { get; set; }
    public string Key { get; set; } = "";
    public List<FieldInfo> Fields { get; } = [];
    /// <summary>Sections of a new form: their titles and fields, in order.</summary>
    public List<(string Title, List<FieldInfo> Fields)> Sections { get; } = [];
    /// <summary>Labels of plan fields left out because the person chose to reuse a form without them.</summary>
    public List<string> Dropped { get; } = [];
    public JsonObject? Schema { get; set; }
    /// <summary>The form's fields as the plan gives them, with their section (a running number and its title); the case
    /// form gathers every case form's.</summary>
    public List<(int Section, string Title, PlanField Field)> PlanFields { get; } = [];

    public bool IsNew => Existing is null;
}

/// <summary>A field of a composed form and who enters it.</summary>
/// <summary>A column of a table: what the plan calls it, and its field.</summary>
internal sealed record TableColumn(string Label, string Key, string Type, bool Sensitive);

internal sealed class FieldInfo
{
    public required FormInfo Form { get; init; }
    public PlanField? Plan { get; init; }
    public required string Key { get; set; }
    public required string Label { get; init; }
    public required string Type { get; set; }
    /// <summary>Required when entered (the plan's, or the existing form's).</summary>
    public bool Required { get; set; }
    public bool Sensitive { get; set; }
    public List<(string Value, string Label)> Options { get; set; } = [];
    /// <summary>grid: its columns, for the formulas that add one up.</summary>
    public List<TableColumn> Columns { get; } = [];
    /// <summary>The schema node of a field of a new form.</summary>
    public JsonObject? Definition { get; set; }
    public string? ReusedFromForm { get; set; }
    public string? ReusedFromKey { get; set; }
    /// <summary>The labels the plan may call it by (its own, the existing field's).</summary>
    public List<string> Aliases { get; } = [];
    /// <summary>An existing form's field shown or required only under a condition: a record may lack it.</summary>
    public bool Conditional { get; set; }
    /// <summary>When it is asked, in words («نوع مرخصی برابر استعلاجی»); null: always.</summary>
    public string? When { get; set; }
    /// <summary>Nobody enters it: a formula works it out (<see cref="PlanField.Formula"/>).</summary>
    public bool Worked { get; set; }
    /// <summary>The initiator enters it on the start form.</summary>
    public bool AtStart { get; set; }
    /// <summary>The steps that enter or edit it.</summary>
    public List<StepInfo> FilledBy { get; } = [];

    /// <summary>The first step that enters it; null for the start.</summary>
    public StepInfo? EnteredBy => AtStart || FilledBy.Count == 0 ? null : FilledBy.MinBy(s => s.Order);

    public string EnteredAt => EnteredBy?.Id ?? "start";
}

/// <summary>An open end of a compiled fragment: a node whose next flow is not drawn yet, with the name, condition and
/// default the flow will carry.</summary>
internal sealed record Exit(string From, string? Name = null, string? Condition = null, bool Default = false);
