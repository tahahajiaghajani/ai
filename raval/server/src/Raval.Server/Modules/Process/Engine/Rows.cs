using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

public sealed class ProcessRow
{
    public Guid Id { get; set; }
    public Guid WorkspaceId { get; set; }
    public Guid SecurableId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Category { get; set; }
    public string? Icon { get; set; }
    public string Status { get; set; } = "draft";
    public int? CurrentVersion { get; set; }
    public string? DraftXml { get; set; }
    public JsonObject Settings { get; set; } = [];
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
    public DateTime? DraftUpdatedAt { get; set; }
    public Guid? DraftUpdatedBy { get; set; }

    public const string Columns = "id, workspace_id, securable_id, key, name, description, category, icon, status, current_version, settings, created_by, created_at, updated_at, deleted_at, draft_updated_at, draft_updated_by";
}

public sealed class VersionRow
{
    public Guid Id { get; set; }
    public Guid ProcessId { get; set; }
    public int Version { get; set; }
    public JsonNode? Model { get; set; }
    public Guid? PublishedBy { get; set; }
    public DateTime PublishedAt { get; set; }
    public string? Note { get; set; }
}

public sealed class InstanceRow
{
    public Guid Id { get; set; }
    public Guid ProcessId { get; set; }
    public Guid VersionId { get; set; }
    public string? Number { get; set; }
    public string? Title { get; set; }
    public string Status { get; set; } = "active";
    public string? BusinessKey { get; set; }
    public JsonObject Variables { get; set; } = [];
    public Guid? InitiatorId { get; set; }
    public Guid? OrgUnitId { get; set; }
    public Guid? RecordId { get; set; }
    public Guid? ParentInstanceId { get; set; }
    public Guid? ParentTokenId { get; set; }
    public Guid? RootInstanceId { get; set; }
    public int Priority { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    public DateTime? DueAt { get; set; }
    public DateTime? WarnAt { get; set; }
    public string SlaStatus { get; set; } = "on_track";
    public string[] CurrentNodes { get; set; } = [];
    public Guid? SecurableId { get; set; }
    public string? EndReason { get; set; }
    public DateTime? SuspendedAt { get; set; }
    public Guid? StartedBy { get; set; }
    /// <summary>The form of the case record (start form, or the first task form saved in case mode).</summary>
    public string? CaseFormKey { get; set; }
    public int Version { get; set; }

    public const string Columns = "id, process_id, version_id, number, title, status, business_key, variables, initiator_id, org_unit_id, record_id, parent_instance_id, parent_token_id, root_instance_id, priority, started_at, ended_at, due_at, warn_at, sla_status, current_nodes, securable_id, end_reason, suspended_at, started_by, case_form_key, version";
    public bool Ended => Status is "completed" or "cancelled" or "failed";
}

public sealed class TokenRow
{
    public Guid Id { get; set; }
    public Guid InstanceId { get; set; }
    public string NodeId { get; set; } = "";
    /// <summary>active | waiting | done | cancelled</summary>
    public string Status { get; set; } = "active";
    public Guid? ParentId { get; set; }
    /// <summary>The sequence flow the token arrived by (parallel join bookkeeping).</summary>
    public string? ForkKey { get; set; }
    public JsonObject? Loop { get; set; }
    public JsonObject? Vars { get; set; }
    public string? WaitKind { get; set; }
    public long? ActivityId { get; set; }
    public Guid? CallInstanceId { get; set; }
    public JsonObject? Data { get; set; }
    public DateTime CreatedAt { get; set; }

    public bool IsNew { get; set; }
    public bool Dirty { get; set; }

    public const string Columns = "id, instance_id, node_id, status, parent_id, fork_key, loop, vars, wait_kind, activity_id, call_instance_id, data, created_at";
    public bool Live => Status is "active" or "waiting";
    public bool IsMiChild => Loop?["child"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public JsonObject D => Data ??= [];
    public JsonObject L => Loop ??= [];
}

public sealed class TaskRow
{
    public Guid Id { get; set; }
    public Guid InstanceId { get; set; }
    public Guid? TokenId { get; set; }
    public Guid ProcessId { get; set; }
    public string NodeId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>user | approval | manual | rework | info</summary>
    public string Kind { get; set; } = "user";
    public Guid? FormId { get; set; }
    public int? FormVersion { get; set; }
    public string? FormKey { get; set; }
    public Guid? RecordId { get; set; }
    public Guid? AssigneeId { get; set; }
    public Guid[] CandidateUsers { get; set; } = [];
    public Guid[] CandidateGroups { get; set; } = [];
    public Guid[] CandidateUnits { get; set; } = [];
    public JsonArray? CandidateRoles { get; set; }
    public string[] CandidateRoleKeys { get; set; } = [];
    public Guid[] ExcludedUsers { get; set; } = [];
    /// <summary>The people the step is about when its manager rule must not land on them (<c>skipSubject</c>,
    /// <see cref="AssignmentResult.Subjects"/>): none of them holds it, claims it, is handed it or acts on it for whoever
    /// holds it (<see cref="ProcessEngine.ActingFor"/>, the kartable's <c>ProcessQueries.ActorSql</c>).</summary>
    public Guid[] Subjects { get; set; } = [];
    /// <summary>open | waiting | completed | cancelled | returned</summary>
    public string Status { get; set; } = "open";
    public int Priority { get; set; }
    public DateTime? DueAt { get; set; }
    public DateTime? WarnAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public Guid? CompletedBy { get; set; }
    public Guid? OnBehalfOf { get; set; }
    public string? Outcome { get; set; }
    public string? Comment { get; set; }
    public JsonObject? Data { get; set; }
    public Guid? DelegatedFrom { get; set; }
    public int EscalationLevel { get; set; }
    public string SlaStatus { get; set; } = "on_track";
    public JsonObject? FieldStates { get; set; }
    public JsonObject? Config { get; set; }
    public Guid? DraftBy { get; set; }
    public DateTime? DraftSavedAt { get; set; }
    public DateTime? PausedAt { get; set; }
    public long? SlaRemainingSeconds { get; set; }
    public long? WarnRemainingSeconds { get; set; }
    public Guid? ParentTaskId { get; set; }
    public JsonObject? ReturnInfo { get; set; }
    public bool Approval { get; set; }

    public const string Columns = """
        id, instance_id, token_id, process_id, node_id, name, description, kind, form_id, form_version, form_key, record_id, assignee_id,
        candidate_users, candidate_groups, candidate_units, candidate_roles, candidate_role_keys, excluded_users, status, priority, due_at, warn_at,
        created_at, claimed_at, completed_at, completed_by, on_behalf_of, outcome, comment, data, delegated_from, escalation_level, sla_status,
        field_states, config, draft_by, draft_saved_at, paused_at, sla_remaining_seconds, warn_remaining_seconds, parent_task_id, return_info, approval,
        subjects
        """;

    public bool Open => Status is "open" or "waiting";
    public bool HasCandidates => CandidateUsers.Length > 0 || CandidateGroups.Length > 0 || CandidateUnits.Length > 0 || CandidateRoleKeys.Length > 0;
    public JsonArray Outcomes => Config?["outcomes"] as JsonArray ?? [];
    public bool ActionAllowed(string action) => Config?["actions"] is not JsonArray a || a.Any(x => x?.GetValue<string>() == action);
}

/// <summary>An engine problem that stops a token (an incident an operator can fix and retry), not the request.</summary>
public sealed class EngineFault(string message, string kind = "node") : Exception(message)
{
    public string Kind { get; } = kind;
}

/// <summary>The engine's notion of "now" (tests move it forward to fire timers, or freeze it for exact SLA arithmetic).</summary>
public sealed class ProcessClock
{
    public TimeSpan Offset { get; set; }
    /// <summary>A fixed instant (tests): "now" stands still until <see cref="Advance"/> moves it, whatever the machine load.</summary>
    public DateTime? Frozen { get; set; }
    public DateTime UtcNow => Frozen ?? DateTime.UtcNow + Offset;

    /// <summary>Moves "now" forward: the frozen instant when there is one, the offset otherwise.</summary>
    public void Advance(TimeSpan by)
    {
        if (Frozen is { } f) Frozen = f + by;
        else Offset += by;
    }

    /// <summary>Back to the machine's clock.</summary>
    public void Reset()
    {
        Frozen = null;
        Offset = TimeSpan.Zero;
    }
}

/// <summary>Published models never change: parsed once per version.</summary>
public sealed class ModelCache(Db db)
{
    private readonly ConcurrentDictionary<Guid, ProcessModel> _models = new();

    public async Task<ProcessModel> Get(Guid versionId, NpgsqlTransaction? tx = null, CancellationToken ct = default)
    {
        if (_models.TryGetValue(versionId, out var m)) return m;
        const string sql = "select model::text from bpm.process_versions where id = @versionId";
        var node = tx is not null
            ? await tx.Connection!.ExecuteScalarAsync<string>(tx.Cmd(sql, new { versionId }, ct))
            : await db.Scalar<string>(sql, new { versionId }, ct);
        if (node is null) throw new EngineFault("نسخهٔ فرایند پیدا نشد.");
        m = ProcessModel.FromJson(node);
        _models[versionId] = m;
        return m;
    }

    /// <summary>Drops a version's model after its stored model was rewritten (the move of inline credentials).</summary>
    public void Forget(Guid versionId) => _models.TryRemove(versionId, out _);
}

[SettingsSection("process", Perm.ManageIntegrations)]
public sealed class ProcessSettings : IValidatedSettings
{
    /// <summary>Checked when an administrator saves the section: what the «یکپارچه‌سازی» page refuses is refused here too.</summary>
    public Dictionary<string, string[]> Validate() => ProcessSettingsRules.Errors(this);

    /// <summary>Hosts service tasks may call (empty = any). Exact names or *.domain. A JSON null (an API client, a section
    /// stored before the API checked it) is the list left out: empty.</summary>
    public List<string> ConnectorAllowedHosts { get; set => field = value ?? []; } = [];
    public int ConnectorTimeoutSeconds { get; set; } = 30;
    public int ConnectorMaxResponseKb { get; set; } = 4096;
    /// <summary>Attempts of a failing service task before it becomes an incident.</summary>
    public int ConnectorRetries { get; set; } = 3;
    public bool AiCaseSummary { get; set; } = true;
    public bool AiProcessGeneration { get; set; } = true;
    /// <summary>The composer («ساخت کامل با هوش مصنوعی», docs/spec/COMPOSER.md): forms, steps and who does them from a
    /// description. Off: no new composition starts and no model is asked for one; those already made can still be read,
    /// answered, retried, cancelled and created, every stage that would ask a model building from the description's
    /// sentences instead.</summary>
    public bool AiComposer { get; set; } = true;
    public bool AiTasks { get; set; } = true;
    /// <summary>Guard against models that loop without a wait state.</summary>
    public int MaxStepsPerTransaction { get; set; } = 5000;
    /// <summary>Live push to the members of candidate groups/units/roles of a new task (bounded).</summary>
    public int LivePushLimit { get; set; } = 300;
}

/// <summary>Persian texts the engine writes (notifications, incidents, summaries).</summary>
public static class ProcessText
{
    /// <summary>A Latin run (a case number) inside Persian text, isolated left-to-right (LRI … PDI): after Persian letters the
    /// bidi algorithm would otherwise lay «1405-00001» out as «00001-1405».</summary>
    public static string Ltr(string? s) => string.IsNullOrEmpty(s) ? "" : "⁦" + s + "⁩";

    /// <summary>«پروندهٔ 1405-00001», the number isolated.</summary>
    public static string Case(string? number) => "پروندهٔ " + Ltr(number);

    /// <summary>Search input without bidi controls (text copied from the messages above carries them).</summary>
    public static string StripBidi(string s) =>
        string.Concat(s.Where(c => c is not ('‎' or '‏' or >= '‪' and <= '‮' or >= '⁦' and <= '⁩')));
}

public static class Sla
{
    public const string OnTrack = "on_track";
    public const string AtRisk = "at_risk";
    public const string Breached = "breached";
    public static int Rank(string s) => s switch { Breached => 2, AtRisk => 1, _ => 0 };
}

public static class JsonExt
{
    public static string? S(this JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n is JsonValue v2 ? v2.ToJsonString() : null;
    public static bool B(this JsonNode? n) => n is JsonValue v && (v.TryGetValue<bool>(out var b) ? b : v.TryGetValue<string>(out var s) && s == "true");
    public static int? I(this JsonNode? n) => n is JsonValue v ? (v.TryGetValue<int>(out var i) ? i : v.TryGetValue<long>(out var l) ? (int)l : v.TryGetValue<double>(out var d) ? (int)d : v.TryGetValue<string>(out var s) && int.TryParse(s, out var p) ? p : null) : null;
    public static Guid? G(this JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g) ? g : n is JsonObject o && o["id"] is JsonValue iv && iv.TryGetValue<string>(out var s2) && Guid.TryParse(s2, out var g2) ? g2 : null;
    public static JsonNode? Clone(this JsonNode? n) => n?.DeepClone();

    /// <summary>Reads a dotted path (a.b.c) from variables.</summary>
    public static JsonNode? Path(IReadOnlyDictionary<string, JsonNode?> vars, string path)
    {
        var parts = path.Split('.');
        if (!vars.TryGetValue(parts[0], out var node)) return null;
        foreach (var p in parts.Skip(1))
        {
            node = node switch
            {
                JsonObject o => o[p],
                JsonArray a when int.TryParse(p, out var i) && i >= 0 && i < a.Count => a[i],
                _ => null,
            };
            if (node is null) return null;
        }
        return node;
    }
}
