using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.Modules.Automation.Model;

/// <summary>What starts a rule (docs/spec/WORK.md §C).</summary>
public static class TriggerTypes
{
    public const string Created = "record.created";
    public const string Updated = "record.updated";
    public const string Status = "record.status";
    public const string Commented = "record.commented";
    public const string Schedule = "schedule";
    public const string Manual = "manual";

    public static readonly string[] All = [Created, Updated, Status, Commented, Schedule, Manual];

    /// <summary>Triggers read from forms.record_history.</summary>
    public static bool FromHistory(string type) => type is Created or Updated or Status;

    /// <summary>Triggers that come from an event (the outbox), not from a clock or a button.</summary>
    public static bool FromEvent(string type) => type is Created or Updated or Status or Commented;

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        [Created] = "ثبت رکورد",
        [Updated] = "ویرایش رکورد",
        [Status] = "تغییر وضعیت",
        [Commented] = "نظر تازه",
        [Schedule] = "زمان‌بندی",
        [Manual] = "دکمهٔ دستی",
    };
}

/// <summary>What a rule does, in the order the author lists them.</summary>
public static class ActionTypes
{
    public const string SetField = "setField";
    public const string Notify = "notify";
    public const string Comment = "comment";
    public const string StartProcess = "startProcess";
    public const string CreateRecord = "createRecord";
    public const string Webhook = "webhook";
    public const string SetOwner = "setOwner";

    public static readonly string[] All = [SetField, Notify, Comment, StartProcess, CreateRecord, Webhook, SetOwner];

    /// <summary>Actions that write inside the record transaction (notifications are inserted there and delivered after commit).</summary>
    public static bool Internal(string type) => type is SetField or Notify or Comment or CreateRecord or SetOwner;

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        [SetField] = "تغییر فیلد",
        [Notify] = "اعلان",
        [Comment] = "نوشتن نظر",
        [StartProcess] = "شروع فرایند",
        [CreateRecord] = "ساخت رکورد",
        [Webhook] = "وب‌هوک",
        [SetOwner] = "تغییر مالک",
    };
}

/// <summary>Why a run did nothing (auto.runs.skip_code).</summary>
public static class SkipCodes
{
    public const string Condition = "condition";
    public const string NoAccess = "no_access";
    public const string Identity = "identity";
    public const string Disabled = "disabled";
    public const string Deleted = "deleted";
    public const string Draft = "draft";
    public const string Depth = "depth";
    public const string RateLimit = "rate_limit";
    public const string RuleLimit = "rule_limit";
    /// <summary>The rule changed while the run waited: its trigger no longer reacts to the run's event.</summary>
    public const string Changed = "rule_changed";
    /// <summary>The rule's workspace is archived (frozen until it is restored: <c>WorkspaceGuard</c>).</summary>
    public const string WorkspaceArchived = "workspace_archived";
}

public sealed class RuleRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid? FormId { get; set; }
    public Guid SecurableId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool Enabled { get; set; }
    public DateTime EnabledAt { get; set; }
    public string TriggerType { get; set; } = "";
    public JsonObject Trigger { get; set; } = [];
    public JsonNode? Condition { get; set; }
    public string? ConditionText { get; set; }
    public JsonArray Actions { get; set; } = [];
    public string RunAs { get; set; } = "owner";
    public Guid OwnerId { get; set; }
    public int RateLimit { get; set; }
    public DateTime? NextRunAt { get; set; }
    public string? LastError { get; set; }
    public DateTime? LastErrorAt { get; set; }
    public int Version { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? UpdatedBy { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    /// <summary>The transition of the form's workflow whose actions this rule runs (made and changed only by publishing the
    /// form, <see cref="Services.WorkflowRules"/>); null for a rule people write.</summary>
    public string? WorkflowTransition { get; set; }

    public const string Columns = """
        r.id, r.workspace_id, r.form_id, r.securable_id, r.name, r.description, r.enabled, r.enabled_at, r.trigger_type, r.trigger,
        r.condition, r.condition_text, r.actions, r.run_as, r.owner_id, r.rate_limit, r.next_run_at, r.last_error, r.last_error_at,
        r.version, r.created_by, r.created_at, r.updated_by, r.updated_at, r.deleted_at, r.workflow_transition
        """;

    public TriggerDef Def => TriggerDef.Parse(Trigger);
}

public sealed class RunRow
{
    public Guid Id { get; set; }
    public Guid RuleId { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid FormId { get; set; }
    public Guid RecordId { get; set; }
    public string EventKey { get; set; } = "";
    public string Trigger { get; set; } = "";
    public JsonObject Event { get; set; } = [];
    public Guid? ActorId { get; set; }
    public int Depth { get; set; }
    public string Status { get; set; } = "queued";
    public string? SkipCode { get; set; }
    public string? Error { get; set; }
    public JsonArray Actions { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public int? DurationMs { get; set; }
    /// <summary>When the run was let through to run (null while it waits in its rule's line: the hourly cap).</summary>
    public DateTime? RunAt { get; set; }
    /// <summary>The rule's enabled_at when the run was queued.</summary>
    public DateTime? RuleEnabledAt { get; set; }

    public const string Columns = """
        ru.id, ru.rule_id, ru.workspace_id, ru.form_id, ru.record_id, ru.event_key, ru.trigger, ru.event, ru.actor_id, ru.depth, ru.status,
        ru.skip_code, ru.error, ru.actions, ru.created_at, ru.started_at, ru.finished_at, ru.duration_ms, ru.run_at, ru.rule_enabled_at
        """;
}

/// <summary>A rule as the builder sends it.</summary>
public sealed record RuleInput(
    Guid? WorkspaceId,
    Guid? FormId,
    string? Name,
    string? Description,
    bool? Enabled,
    JsonObject? Trigger,
    JsonNode? Condition,
    string? ConditionText,
    JsonArray? Actions,
    string? RunAs,
    int? RateLimit,
    int? Version);

/// <summary>"Daily or weekly at a Tehran time". Weekdays: 0 = Saturday … 6 = Friday (as env.weekday).</summary>
public sealed record ScheduleDef(string Frequency, TimeOnly Time, IReadOnlyList<int> Weekdays)
{
    public static ScheduleDef? Parse(JsonNode? n)
    {
        if (n is not JsonObject o) return null;
        var freq = Js.Str(o, "frequency") is "weekly" ? "weekly" : "daily";
        if (!TimeOnly.TryParseExact(Js.Str(o, "time") ?? "", ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) return null;
        var days = Js.IntList(o["weekdays"]).Where(d => d is >= 0 and <= 6).Distinct().Order().ToList();
        return new ScheduleDef(freq, t, days);
    }
}

/// <summary>The trigger JSON, read leniently (the validator reports what is wrong).</summary>
public sealed record TriggerDef(
    string Type,
    IReadOnlyList<string> Fields,
    string StatusField,
    IReadOnlyList<string> From,
    IReadOnlyList<string> To,
    ScheduleDef? Schedule,
    string? Label)
{
    public static TriggerDef Parse(JsonObject? o)
    {
        o ??= [];
        return new TriggerDef(
            Js.Str(o, "type") ?? "",
            Js.StrList(o["fields"]),
            Js.Str(o, "field") is { Length: > 0 } f ? f : "$status",
            Js.StrList(o["from"]),
            Js.StrList(o["to"]),
            ScheduleDef.Parse(o["schedule"]),
            Js.Str(o, "label"));
    }
}

/// <summary>Lenient readers of the rule JSON (strings, numbers and lists as the browser sends them).</summary>
public static class Js
{
    public static string? Str(JsonObject? o, string key) => o is not null && o.TryGetPropertyValue(key, out var v) ? Text(v) : null;

    public static string? Text(JsonNode? v) => v switch
    {
        JsonValue x when x.GetValueKind() == JsonValueKind.String => x.GetValue<string>(),
        JsonValue x when x.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => x.ToJsonString(),
        _ => null,
    };

    public static bool Bool(JsonObject? o, string key) => o is not null && o.TryGetPropertyValue(key, out var v) && v is JsonValue x &&
        (x.GetValueKind() == JsonValueKind.True || (x.GetValueKind() == JsonValueKind.String && x.GetValue<string>() == "true"));

    public static int? Int(JsonObject? o, string key) =>
        o is not null && o.TryGetPropertyValue(key, out var v) && v is JsonValue x && double.TryParse(x.ToJsonString().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? (int)d : null;

    public static List<string> StrList(JsonNode? n) => n switch
    {
        JsonArray a => a.Select(Text).Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!).ToList(),
        JsonValue v when Text(v) is { Length: > 0 } s => [s],
        _ => [],
    };

    public static List<int> IntList(JsonNode? n) =>
        n is JsonArray a ? a.Select(x => int.TryParse(Text(x), NumberStyles.Integer, CultureInfo.InvariantCulture, out var i) ? i : -1).Where(i => i >= 0).ToList() : [];

    /// <summary>Guid of a value: a string, or an object with "id" (principal pickers send {type, id, name}).</summary>
    public static Guid? Id(JsonNode? n) => n switch
    {
        JsonValue v when Guid.TryParse(Text(v), out var g) => g,
        JsonObject o when Guid.TryParse(Str(o, "id"), out var g) => g,
        _ => null,
    };

    public static List<Guid> Ids(JsonNode? n) =>
        n is JsonArray a ? a.Select(Id).Where(g => g is not null).Select(g => g!.Value).Distinct().ToList() : Id(n) is { } one ? [one] : [];
}
