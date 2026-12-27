using System.Text.Json.Nodes;

namespace Raval.Modules.Composer.Model;

// Shared contract of the composer (docs/spec/COMPOSER.md): the compiler's result, which is also the preview the web page
// shows (serialised camelCase with ComposerJson.Options) and everything commit needs.

/// <summary>A compiled plan: the forms to create or reuse, the BPMN, the steps as the preview lists them, the issues and
/// the questions. Built by <see cref="Contracts.IPlanCompiler"/>; nothing in it has been written to the database.</summary>
public sealed class Composition
{
    public string Name { get; set; } = "";
    public string? Summary { get; set; }
    public string? Category { get; set; }
    /// <summary>Suggested process key (lower-case Latin, unique among the keys the compiler was told are taken).</summary>
    public string ProcessKey { get; set; } = "";
    /// <summary>BPMN 2.0 XML with diagram (<c>BpmnWriter.Write</c>); referring to the forms by their <see cref="ComposedForm.Key"/>.</summary>
    public string Xml { get; set; } = "";
    public List<ComposedForm> Forms { get; set; } = [];
    /// <summary>Every step in the order of the plan (branches after the step that holds them).</summary>
    public List<ComposedStep> Steps { get; set; } = [];
    public List<ComposerIssue> Issues { get; set; } = [];
    public List<ComposerQuestion> Questions { get; set; } = [];
    /// <summary>Existing processes like this one, best first.</summary>
    public List<SimilarProcess> SimilarProcesses { get; set; } = [];
    public ReuseCounts Reuse { get; set; } = new();

    public bool HasErrors => Issues.Any(i => i.Severity == ComposerIssue.Error);
    /// <summary>A required question nobody has answered yet.</summary>
    public bool HasOpenQuestions => Questions.Any(q => q.Required && !q.Answered);
}

public sealed class ComposedForm
{
    /// <summary>The plan's <see cref="PlanForm.Ref"/>.</summary>
    public string Ref { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>case | step (<see cref="FormRoles"/>).</summary>
    public string Role { get; set; } = FormRoles.Case;
    /// <summary>new (created at commit, published as version 1) | existing (reused as is).</summary>
    public string Status { get; set; } = "new";
    /// <summary>The form's key: proposed for a new form, the existing form's otherwise.</summary>
    public string Key { get; set; } = "";
    public Guid? ExistingFormId { get; set; }
    public int? ExistingVersion { get; set; }
    /// <summary>The schema to create (new forms); null for an existing form.</summary>
    public JsonObject? Schema { get; set; }
    public List<ComposedField> Fields { get; set; } = [];
}

public sealed class ComposedField
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "text";
    /// <summary>Persian name of the type (<c>FieldTypes.Labels</c>).</summary>
    public string TypeLabel { get; set; } = "";
    public bool Required { get; set; }
    public bool Sensitive { get; set; }
    public List<string> Options { get; set; } = [];
    /// <summary>What is set on it, in words: from where to where, how long, what stands there at first, how it is worked out, what it is held to.</summary>
    public List<string> Settings { get; set; } = [];
    /// <summary>Who enters it: "start" or a step's id.</summary>
    public string? Step { get; set; }
    /// <summary>Taken from an existing form's field (key, type, options, validators): that form's title …</summary>
    public string? ReusedFromForm { get; set; }
    /// <summary>… and that field's key.</summary>
    public string? ReusedFromKey { get; set; }
}

public sealed class ComposedStep
{
    /// <summary>The plan's step id.</summary>
    public string Id { get; set; } = "";
    /// <summary>The BPMN node's id.</summary>
    public string NodeId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary><see cref="StepKinds"/>, or "start" for the start event.</summary>
    public string Kind { get; set; } = "";
    /// <summary>Persian name of the kind.</summary>
    public string KindLabel { get; set; } = "";
    /// <summary>The containing step's id when this step is on a branch.</summary>
    public string? ParentId { get; set; }
    /// <summary>The branch's name or condition in words.</summary>
    public string? Branch { get; set; }
    /// <summary>Who does it, in Persian («سمت رئیس شعبه (نزدیک‌ترین واحد بالای متقاضی)»).</summary>
    public string? Actor { get; set; }
    /// <summary>The actor was resolved to the directory (false: a question or an issue says why).</summary>
    public bool ActorResolved { get; set; }
    /// <summary>The engine's assignment rule (JSON of <c>Bpm.Engine.AssignmentResolver</c>).</summary>
    public JsonObject? Assignment { get; set; }
    /// <summary>The <see cref="ComposedForm.Ref"/> it shows, and the mode (case | task).</summary>
    public string? FormRef { get; set; }
    public string? FormMode { get; set; }
    /// <summary>Field labels by state at this step.</summary>
    public List<string> Editable { get; set; } = [];
    public List<string> Required { get; set; } = [];
    public List<string> ReadOnly { get; set; } = [];
    public List<string> Hidden { get; set; } = [];
    /// <summary>The deadline in Persian («۲ روز کاری»).</summary>
    public string? Due { get; set; }
    /// <summary>What happens while the step waits and when it is late, in Persian and in the plan's own words for people («۱ روز کاری پیش از پایان مهلت یادآوری می‌شود»، «اگر در مهلت
    /// انجام نشد، پرونده خودکار پایان می‌یابد»).</summary>
    public List<string> Late { get; set; } = [];
    /// <summary>When the step happens, in Persian (its OnlyIf or its branch's condition).</summary>
    public string? Condition { get; set; }
    /// <summary>The compiled expression of that condition.</summary>
    public string? Expression { get; set; }
    /// <summary>The person's own words the step comes from, as they wrote them, for whoever checks the draft; null when none say it.</summary>
    public string? Said { get; set; }
}

/// <summary>Something the preview tells the person. Errors block commit.</summary>
public sealed record ComposerIssue(string Severity, string Message, string? Ref = null, string? Code = null)
{
    public const string Error = "error";
    public const string Warning = "warning";
    public const string Info = "info";

    /// <summary>Codes the orchestration sends back to an agent to repair (structure: steps, actors, conditions; forms: fields).</summary>
    public static readonly IReadOnlySet<string> StructureCodes = new HashSet<string>
    {
        "no_steps", "unknown_step", "bad_condition", "unknown_field", "unknown_option", "bad_value", "empty_branch",
        "no_actor", "bad_duration", "bad_kind", "same_as_later",
    };

    public static readonly IReadOnlySet<string> FormCodes = new HashSet<string>
    {
        "no_fields", "bad_field", "duplicate_field", "unknown_fill",
    };

    public static IReadOnlySet<string> RepairableCodes { get; } = StructureCodes.Union(FormCodes).ToHashSet();
}

/// <summary>A question the composer cannot settle alone («کدام احمدی؟»). Ids are stable across compilations of the same
/// plan (actor:&lt;stepId&gt;, form:&lt;ref&gt;, lookup:&lt;label&gt;, entered:&lt;label&gt;, operation:&lt;stepId&gt;, process:similar …) so answers keep.</summary>
public sealed class ComposerQuestion
{
    public string Id { get; set; } = "";
    /// <summary>actor | form | field | operation | process | general.</summary>
    public string Kind { get; set; } = "general";
    /// <summary>Persian question.</summary>
    public string Text { get; set; } = "";
    public List<QuestionOption> Options { get; set; } = [];
    /// <summary>The person may answer with their own text.</summary>
    public bool AllowText { get; set; }
    /// <summary>The step id or form ref it is about.</summary>
    public string? About { get; set; }
    /// <summary>Commit waits for an answer.</summary>
    public bool Required { get; set; } = true;
    /// <summary>The person's answer, when there is one (the compiler applied it).</summary>
    public string? Answer { get; set; }
    public bool Answered => Answer is not null;
}

public sealed record QuestionOption(string Value, string Label, string? Detail = null);

public sealed class SimilarProcess
{
    public Guid Id { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>0–1.</summary>
    public double Score { get; set; }
    /// <summary>The person may design it and its draft has no unpublished changes: commit may write this composition as its new draft.</summary>
    public bool CanReplaceDraft { get; set; }
}

public sealed class ReuseCounts
{
    public int ExistingForms { get; set; }
    public int NewForms { get; set; }
    public int ReusedFields { get; set; }
    public int NewFields { get; set; }
}
