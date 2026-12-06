using System.Text.Json.Nodes;

namespace Raval.Modules.Forms.Model;

/// <summary>A status of a form's workflow: an option of its status field, with the category boards and reports group it
/// by (todo «انجام‌نشده», doing «در جریان», done «انجام‌شده») and its colour.</summary>
public sealed record WorkflowStatus(string Value, string Label, string Category, string? Color);

/// <summary>
/// A transition of a form's workflow («گذار»): from some statuses (or <see cref="WorkflowDef.Any"/> status) to one, with
/// who may take it (principals, or the people a field of the record names), a condition on the record as it stands
/// (condition JSON and/or RQL text), the fields it requires and what happens after it (automation actions).
/// </summary>
public sealed class WorkflowTransition
{
    public string Id { get; init; } = "";
    public string Label { get; init; } = "";
    public IReadOnlyList<string> From { get; init; } = [];
    public string To { get; init; } = "";
    /// <summary>People, groups, org units, roles or everyone allowed to take it (none and no <see cref="WhoFields"/>: anyone who may edit the record).</summary>
    public IReadOnlyList<PrincipalRefDef> Who { get; init; } = [];
    /// <summary>Fields of the record (user, users, group, orgUnit; $owner, $createdBy) whose people may take it.</summary>
    public IReadOnlyList<string> WhoFields { get; init; } = [];
    public JsonNode? Condition { get; init; }
    public string? ConditionText { get; init; }
    /// <summary>Fields that must hold a value once the transition is taken (its validators).</summary>
    public IReadOnlyList<string> Require { get; init; } = [];
    /// <summary>Fields shown when the transition is taken (its screen), to fill or change with it; the screens also ask
    /// for the required fields the record leaves empty. The values go with the status in one save, checked as any.</summary>
    public IReadOnlyList<string> Screen { get; init; } = [];
    /// <summary>Automation actions run once after the transition (kept as rules of the form by the automation module).</summary>
    public JsonArray Actions { get; init; } = [];

    public bool FromAny => From.Contains(WorkflowDef.Any);
    public bool Restricted => Who.Count > 0 || WhoFields.Count > 0;
    public bool Conditional => !Raval.Core.Conditions.Condition.IsEmpty(Condition) || !string.IsNullOrWhiteSpace(ConditionText);
}

/// <summary>
/// The workflow section of a form schema (<c>schema.workflow</c>, format: web/src/components/forms/schema.ts):
/// <code>
/// { "field": "status", "initial": "registered",
///   "statuses": [{ "value": "registered", "category": "todo", "color": "blue" }, …],
///   "transitions": [{ "id": "approve", "label": "تأیید", "from": ["review"] | ["*"], "to": "approved",
///                     "who": [{ "type": "group", "id": "…" }], "whoFields": ["reviewer", "$owner"],
///                     "condition": { … }, "conditionText": "amount < 1000", "require": ["note"], "actions": [ … ] }] }
/// </code>
/// The statuses are the options of the status field (a select or radio field with fixed options) in their order. A new
/// record starts in the initial status; afterwards the field changes only along a transition (RecordWorkflow, on every
/// save path). Parsing is lenient (malformed parts are skipped); <see cref="Validation.WorkflowLinter"/> reports them.
/// </summary>
public sealed class WorkflowDef
{
    /// <summary>"from any status" in a transition's from list.</summary>
    public const string Any = "*";
    public static readonly string[] Categories = ["todo", "doing", "done"];
    public static readonly Dictionary<string, string> CategoryLabels = new()
    {
        ["todo"] = "انجام‌نشده", ["doing"] = "در جریان", ["done"] = "انجام‌شده",
    };
    /// <summary>Colours of statuses (the web's tag colours).</summary>
    public static readonly string[] Colors = ["default", "blue", "cyan", "green", "lime", "gold", "orange", "volcano", "red", "magenta", "purple", "geekblue"];

    public string Field { get; init; } = "";
    public FieldDef StatusField { get; init; } = new();
    public string Initial { get; init; } = "";
    public IReadOnlyList<WorkflowStatus> Statuses { get; init; } = [];
    public IReadOnlyList<WorkflowTransition> Transitions { get; init; } = [];

    public WorkflowStatus? Status(string? value) => value is null ? null : Statuses.FirstOrDefault(s => s.Value == value);

    public string Label(string? value) => Status(value)?.Label ?? value ?? "";

    /// <summary>The status a record is in for the workflow: its value when that is a status, the initial status otherwise
    /// (a record saved before the workflow, or with a value no longer among the options).</summary>
    public string Effective(string? value) => Status(value) is { } s ? s.Value : Initial;

    /// <summary>The transition from <paramref name="from"/> to <paramref name="to"/>: one that names <paramref name="from"/>
    /// wins over one from any status; none for staying in the same status.</summary>
    public WorkflowTransition? Find(string from, string to)
    {
        if (from == to) return null;
        return Transitions.FirstOrDefault(t => t.To == to && !t.FromAny && t.From.Contains(from))
               ?? Transitions.FirstOrDefault(t => t.To == to && t.FromAny);
    }

    /// <summary>The transitions out of a status (one per target status), in the workflow's order.</summary>
    public IEnumerable<WorkflowTransition> Out(string from) =>
        Transitions.Where(t => t.To != from && ReferenceEquals(Find(from, t.To), t));

    /// <summary>The statuses a transition leaves: its from list, or for one from any status every status that no transition
    /// naming it leads from to the same target (those take precedence).</summary>
    public IReadOnlyList<string> Sources(WorkflowTransition t) =>
        t.FromAny ? Statuses.Select(s => s.Value).Where(v => v != t.To && ReferenceEquals(Find(v, t.To), t)).ToList() : t.From.Where(v => v != t.To).ToList();

    public static WorkflowDef? Parse(JsonObject? node, Func<string, FieldDef?> field)
    {
        if (node is null || J.Str(node, "field") is not { Length: > 0 } key) return null;
        if (field(key) is not { Type: "select" or "radio" } f || !f.HasStaticOptions) return null;
        var options = f.Options!.Where(o => !string.IsNullOrEmpty(o.Value)).DistinctBy(o => o.Value).ToList();
        if (options.Count == 0) return null;
        var entries = (node["statuses"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var statuses = options.Select(o =>
        {
            var e = entries.FirstOrDefault(x => J.Text(x["value"]) == o.Value);
            var category = e is null ? null : J.Str(e, "category");
            var color = e is null ? null : J.Str(e, "color");
            return new WorkflowStatus(o.Value, o.Label, category is not null && Categories.Contains(category) ? category : "todo",
                color is not null && Colors.Contains(color) ? color : null);
        }).ToList();
        bool IsStatus(string? v) => v is not null && statuses.Any(s => s.Value == v);
        var initial = J.Str(node, "initial") is { } i && IsStatus(i) ? i
            : J.Text(f.Default) is { } d && IsStatus(d) ? d
            : statuses[0].Value;
        var transitions = new List<WorkflowTransition>();
        if (node["transitions"] is JsonArray list)
            for (var n = 0; n < list.Count; n++)
            {
                if (list[n] is not JsonObject t || J.Str(t, "to") is not { } to || !IsStatus(to)) continue;
                var from = Strings(t["from"]).Where(x => x == Any || IsStatus(x)).Distinct().ToList();
                if (from.Count == 0) continue;
                transitions.Add(new WorkflowTransition
                {
                    Id = J.Str(t, "id") is { Length: > 0 } id ? id : $"t{n + 1}",
                    Label = J.Str(t, "label") is { Length: > 0 } label ? label.Trim() : f.OptionLabel(to) ?? to,
                    From = from,
                    To = to,
                    Who = Principals(t["who"]),
                    WhoFields = Strings(t["whoFields"]).Distinct().ToList(),
                    Condition = t["condition"] is JsonObject c ? c.DeepClone() : null,
                    ConditionText = J.Str(t, "conditionText") is { } text && !string.IsNullOrWhiteSpace(text) ? text.Trim() : null,
                    Require = Strings(t["require"]).Distinct().ToList(),
                    Screen = Strings(t["screen"]).Where(s => s != key).Distinct().ToList(),
                    Actions = t["actions"] is JsonArray a ? (JsonArray)a.DeepClone() : [],
                });
            }
        return new WorkflowDef { Field = key, StatusField = f, Initial = initial, Statuses = statuses, Transitions = transitions };
    }

    private static List<string> Strings(JsonNode? n) =>
        n is JsonArray a ? a.Select(J.Text).OfType<string>().Where(s => s.Length > 0).ToList() : [];

    private static List<PrincipalRefDef> Principals(JsonNode? n) =>
        n is JsonArray arr
            ? arr.OfType<JsonObject>().Select(p => new PrincipalRefDef(J.Str(p, "type") ?? "", Guid.TryParse(J.Str(p, "id"), out var g) ? g : null, J.Str(p, "name"))).ToList()
            : [];

    private static readonly string[] ReaderKeys = ["field", "initial", "statuses", "transitions"];
    private static readonly string[] ReaderTransitionKeys = ["id", "label", "from", "to", "require", "screen"];

    /// <summary>
    /// A schema as it is served to people who do not design the form (without ManageLists: the fill page, the record page,
    /// a process's start and task forms): its workflow keeps what screens read — the status field, the initial status, the
    /// statuses, and of each transition its id, title, sources, target, required fields and screen — and loses who may take
    /// it, its conditions and the actions after it (a webhook's address and headers among them; the rules those actions
    /// become are not theirs to read either, <c>RuleStore.Visible</c>). Anything else in the section is left out too. The
    /// schema itself when it has no workflow; otherwise a copy (cached schemas are shared).
    /// </summary>
    public static JsonObject ForReaders(JsonObject schema)
    {
        if (!schema.ContainsKey("workflow")) return schema;
        var copy = (JsonObject)schema.DeepClone();
        if (copy["workflow"] is not JsonObject wf) { copy.Remove("workflow"); return copy; }
        foreach (var key in wf.Select(p => p.Key).Where(k => !ReaderKeys.Contains(k)).ToList()) wf.Remove(key);
        if (wf["transitions"] is JsonArray list)
            wf["transitions"] = new JsonArray(list.OfType<JsonObject>().Select(t => (JsonNode?)new JsonObject(
                ReaderTransitionKeys.Where(t.ContainsKey).Select(k => KeyValuePair.Create(k, t[k]?.DeepClone())))).ToArray());
        else wf.Remove("transitions");
        return copy;
    }

    /// <summary>The statuses as the web reads them (record page, board).</summary>
    public JsonArray StatusesJson() => new(Statuses.Select(s => (JsonNode?)new JsonObject
    {
        ["value"] = s.Value, ["label"] = s.Label, ["category"] = s.Category, ["color"] = s.Color,
    }).ToArray());

    /// <summary>A transition a person may take, as the web reads it: its screen and required fields without those
    /// <paramref name="locked"/> for the person on the record (they cannot fill them with it; RecordWorkflow.Offer).</summary>
    public JsonObject TransitionJson(WorkflowTransition t, IReadOnlySet<string>? locked = null) => new()
    {
        ["id"] = t.Id,
        ["label"] = t.Label,
        ["to"] = t.To,
        ["require"] = new JsonArray(t.Require.Where(r => locked?.Contains(r) != true).Select(r => (JsonNode?)JsonValue.Create(r)).ToArray()),
        ["screen"] = new JsonArray(t.Screen.Where(s => locked?.Contains(s) != true).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
    };
}
