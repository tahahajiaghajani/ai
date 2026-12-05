using System.Text.Json.Nodes;
using Npgsql;
using Raval.Core.Auth;

namespace Raval.Core.Forms;

/// <summary>A published (or draft) form version. Schema format: docs/spec/FORMS.md (same as web/src/components/forms/schema.ts).</summary>
public sealed record FormDefinition(
    Guid Id,
    string Key,
    string Title,
    int Version,
    JsonObject Schema,
    Guid WorkspaceId,
    Guid SecurableId,
    string Kind);

public sealed record RecordSaveOptions(
    // field key → hidden | readonly | editable | required (process step overrides of the schema)
    IReadOnlyDictionary<string, string>? FieldStates = null,
    string Status = "submitted",
    Guid? ProcessInstanceId = null,
    // the engine already decided the person may write this record (task assignee)
    bool SkipPermissionCheck = false,
    // optimistic concurrency: the version the person edited
    int? ExpectedVersion = null);

public sealed record RecordSaveResult(Guid RecordId, string? Number, int Version, JsonObject Data);

/// <summary>Field metadata used by reports, conditions and AI (flattened schema).</summary>
public sealed record FormField(string Key, string Label, string Type, bool Sensitive, bool Multiple, IReadOnlyList<(string Value, string Label)> Options);

/// <summary>
/// Records of forms, as other modules see them (implemented by Modules/Forms). The process engine saves task
/// forms through <see cref="Save"/> inside its own transaction so a task completes atomically with its data.
/// </summary>
public interface IFormRecords
{
    Task<FormDefinition?> GetForm(Guid formId, int? version = null, CancellationToken ct = default);
    Task<FormDefinition?> GetFormByKey(string key, int? version = null, CancellationToken ct = default);

    /// <summary>Validates (server rules, field states, permissions unless skipped), computes calculated fields,
    /// numbers new records, writes history; throws ApiException.Validation with per-field Persian messages.</summary>
    Task<RecordSaveResult> Save(NpgsqlTransaction tx, UserContext who, Guid formId, int version, Guid? recordId, JsonObject data,
        RecordSaveOptions options, CancellationToken ct = default);

    Task<JsonObject?> GetRecordData(Guid recordId, CancellationToken ct = default);

    /// <summary>Form data as this person may read it in another module's page (a task form), exactly as on the record
    /// page: fields hidden for them removed, sensitive values masked without ViewSensitive (on the record when it has
    /// unique permissions, else on the form). With <paramref name="recordId"/> the data is read by the version that record
    /// was saved under (and the current one), whatever <paramref name="version"/> the caller's step is bound to; without,
    /// by <paramref name="version"/> and the current one.</summary>
    Task<JsonObject> ForReader(UserContext who, Guid formId, int? version, Guid? recordId, JsonObject data, CancellationToken ct = default);

    /// <summary>Keys of a form's fields whose values never go to a model (case summaries, AI tasks): marked sensitive — or, for
    /// a grid, with a sensitive cell — in its current version or in any older one, since data captured under an older version
    /// keeps that version's rule (its record masks it). Empty when no published form has the key. Read afresh on every call,
    /// so a publish applies at once.</summary>
    Task<IReadOnlySet<string>> SensitiveKeys(string formKey, CancellationToken ct = default);

    /// <summary>Validation only: field key → messages (empty = valid).</summary>
    IReadOnlyDictionary<string, string[]> Validate(JsonObject schema, JsonObject data, IReadOnlyDictionary<string, string>? fieldStates);

    IReadOnlyList<FormField> Fields(JsonObject schema);
}

/// <summary>
/// The open steps of process cases, as the forms module needs them when a case's record changes outside the kartable
/// (a board move: docs/spec/WORK.md §A). Implemented by the process module.
/// </summary>
public interface ICaseSteps
{
    /// <summary>Null when the case is not open (completed, cancelled, failed or unknown); otherwise field key → state
    /// (hidden | readonly | editable | required) of the form's fields in the case's open user tasks on that form (the most
    /// restrictive state when parallel tasks disagree), empty when no open task shows the form.</summary>
    Task<IReadOnlyDictionary<string, string>?> OpenFieldStates(Guid instanceId, Guid formId, CancellationToken ct = default);
}
