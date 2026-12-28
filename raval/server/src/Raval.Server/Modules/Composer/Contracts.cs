using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Modules.Composer.Model;

namespace Raval.Modules.Composer;

// Shared contract of the composer (docs/spec/COMPOSER.md). Implementations: ComposerCatalog and ComposerDirectory
// (Catalog/, the knowledge workstream), PlanCompiler (Compile/, the compiler workstream); the orchestration (Pipeline/,
// Store/) uses them only through these interfaces.

/// <summary>What the person composing may see of what exists — trimmed exactly like the lists and pickers they use
/// (forms: like /api/forms and the designer's form picker; processes: like /api/processes; decision tables and
/// connections: like /api/processes/reference). Metadata only, never a record's value.</summary>
public interface IComposerCatalog
{
    Task<CatalogSnapshot> Load(UserContext who, Guid workspaceId, CancellationToken ct = default);
}

/// <summary>People, groups, roles, units and skills by Persian name, as the directory pickers find them (ViewDirectory).</summary>
public interface IComposerDirectory
{
    /// <summary>The actor of a step → the engine's assignment rule (<c>Bpm.Engine.AssignmentResolver</c>'s JSON), a Persian
    /// description, and a question when it cannot decide (several matches, none, a role nobody holds …). An answer to the
    /// question (<see cref="ResolveContext.Answer"/>) wins once checked.</summary>
    Task<ActorResolution> Resolve(UserContext who, PlanActor actor, ResolveContext context, CancellationToken ct = default);

    /// <summary>Names of the directory (roles, groups, units, skills — never people) that the text mentions or comes
    /// close to, for the agents' prompts: «رئیس شعبه» (سمت) …, at most <paramref name="max"/>.</summary>
    Task<IReadOnlyList<DirectoryHint>> Hints(UserContext who, string text, int max, CancellationToken ct = default);

    /// <summary>The names the rules read a description by (<c>Reading.ComposerReader</c>), each of kind role, group, unit, skill or
    /// person: roles and skills, the groups and units a word of the text names, and people the text names in full — groups,
    /// units and people only for someone who may browse the directory. They stay in the server: people's names of the
    /// directory never reach a model. A directory without them reads the text by its own words alone.</summary>
    Task<IReadOnlyList<DirectoryHint>> Names(UserContext who, string text, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<DirectoryHint>>([]);
}

/// <summary>Compiles a plan into forms and BPMN, deterministically (no AI): actors resolved, fields canonicalised against the
/// catalog, conditions compiled and checked, both linters run, questions and issues collected.</summary>
public interface IPlanCompiler
{
    Task<Composition> Compile(UserContext who, ComposerPlan plan, CatalogSnapshot catalog, IReadOnlyList<ComposerAnswer> answers,
        CompileOptions options, CancellationToken ct = default);

    /// <summary>The one form of a plan without steps, for the form agent (§9): its fields made as a composition's are, the
    /// organisation's forms like it named.</summary>
    DraftedForm Form(UserContext who, ComposerPlan plan, CatalogSnapshot catalog);
}

public sealed class CompileOptions
{
    /// <summary>A process name the person chose (else the plan's).</summary>
    public string? ProcessName { get; init; }
    /// <summary>A process key the person chose (else made from the name).</summary>
    public string? ProcessKey { get; init; }
    /// <summary>Keys commit found taken in the database (forms and processes): never proposed.</summary>
    public IReadOnlySet<string> TakenFormKeys { get; init; } = new HashSet<string>();
    public IReadOnlySet<string> TakenProcessKeys { get; init; } = new HashSet<string>();
    /// <summary>The process alone (the process agent, §9): forms that do not exist yet are not referred to.</summary>
    public bool ProcessOnly { get; init; }
}

/// <summary>Where a step is in the plan, for sameAs and for questions about it.</summary>
public sealed record StepRef(string Id, string NodeId, string Name, string Kind);

public sealed class ResolveContext
{
    /// <summary>The step the actor belongs to (its id names the question: actor:&lt;StepId&gt;).</summary>
    public required string StepId { get; init; }
    /// <summary>The person's answer to actor:&lt;StepId&gt;, if any.</summary>
    public string? Answer { get; init; }
    /// <summary>The steps before this one, in order (sameAs refers to one of them).</summary>
    public IReadOnlyList<StepRef> Earlier { get; init; } = [];
    public required CatalogSnapshot Catalog { get; init; }
}

public sealed class ActorResolution
{
    /// <summary>The assignment rule, or null when unresolved (then <see cref="Question"/> or an issue says why).</summary>
    public JsonObject? Rule { get; init; }
    /// <summary>Persian description of who («سمت رئیس شعبه (نزدیک‌ترین واحد بالای متقاضی)»).</summary>
    public string Display { get; init; } = "";
    public bool Resolved => Rule is not null;
    public ComposerQuestion? Question { get; init; }
    public IReadOnlyList<ComposerIssue> Issues { get; init; } = [];
    /// <summary>The person's answer named nobody they may see, in Persian: the words of the plan were resolved instead.</summary>
    public string? Unanswered { get; init; }
}

/// <summary>A directory name worth telling the agents about.</summary>
public sealed record DirectoryHint(string Kind, string Name, string? Detail = null);

// ------------------------------------------------------------------------------------------ catalog

public sealed class CatalogSnapshot
{
    public Guid WorkspaceId { get; init; }
    public string WorkspaceName { get; init; } = "";
    /// <summary>The person may read the directory (ViewDirectory): without it no person, group or unit is resolved by name.</summary>
    public bool CanViewDirectory { get; init; }
    public List<CatalogRole> Roles { get; init; } = [];
    /// <summary>Distinct kinds of org units («شعبه», «اداره»).</summary>
    public List<string> UnitKinds { get; init; } = [];
    /// <summary>Published forms and lists the person may browse (any workspace, as the designer's form picker offers them).</summary>
    public List<CatalogForm> Forms { get; init; } = [];
    /// <summary>Distinct fields of those forms by normalised label (the most used definition first).</summary>
    public List<KnownField> Fields { get; init; } = [];
    public List<CatalogProcess> Processes { get; init; } = [];
    /// <summary>Decision tables of the workspace (key, name).</summary>
    public List<CatalogNamed> Decisions { get; init; } = [];
    /// <summary>Process connections the person may use (name, title).</summary>
    public List<CatalogNamed> Connections { get; init; } = [];
    public List<CatalogSkill> Skills { get; init; } = [];
}

public sealed record CatalogRole(Guid Id, string Code, string Name, int Holders, int Units);

public sealed record CatalogSkill(Guid Id, string Code, string Name);

public sealed record CatalogNamed(string Key, string Name);

public sealed class CatalogForm
{
    public Guid Id { get; init; }
    public Guid WorkspaceId { get; init; }
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    /// <summary>form | list.</summary>
    public string Kind { get; init; } = "form";
    public int Version { get; init; }
    public List<CatalogField> Fields { get; init; } = [];
}

/// <summary>A field of a published form version: its definition as the schema holds it (<see cref="Definition"/>: key, type,
/// options, validators, sensitive, mask … — never a value).</summary>
public sealed class CatalogField
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public string Type { get; init; } = "text";
    public bool Required { get; init; }
    public bool Sensitive { get; init; }
    public List<string> Options { get; init; } = [];
    public JsonObject Definition { get; init; } = new();
    /// <summary>Shown or required only under a condition (its own visibleIf/requiredIf or a container's): a record may lack it.</summary>
    public bool Conditional { get; init; }
}

public sealed class KnownField
{
    /// <summary><c>PersianText.Normalize</c>(label).</summary>
    public string NormalizedLabel { get; init; } = "";
    public string Label { get; init; } = "";
    public string Key { get; init; } = "";
    public string Type { get; init; } = "text";
    public bool Sensitive { get; init; }
    /// <summary>The definition to copy (from the form that uses it most recently among the most common definitions).</summary>
    public JsonObject Definition { get; init; } = new();
    /// <summary>Titles of the forms that have it.</summary>
    public List<string> Forms { get; init; } = [];
    public int Count { get; init; }
}

public sealed class CatalogProcess
{
    public Guid Id { get; init; }
    public Guid WorkspaceId { get; init; }
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public string Status { get; init; } = "";
    public int? CurrentVersion { get; init; }
    /// <summary>Names of its user tasks (current version, else draft).</summary>
    public List<string> Steps { get; init; } = [];
    /// <summary>The person may design it.</summary>
    public bool CanDesign { get; init; }
    /// <summary>Its draft differs from its published version (unpublished changes).</summary>
    public bool DraftChanged { get; init; }
}

public static class ComposerJson
{
    /// <summary>camelCase, Persian unescaped, nulls left out: the composition's state and preview.</summary>
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options);
    public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Options);
}
