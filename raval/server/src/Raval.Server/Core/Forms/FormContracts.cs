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
/// A form some data went through outside its own records (a process case's variables): a step's form by
/// <see cref="FormId"/>, or a form a process names by <see cref="FormKey"/> — then every form with that key. The data is
/// read by <see cref="Version"/> (the current one when null), or by the version <see cref="RecordId"/> was saved under when
/// that record is the form's; the current version's rules apply as well, as on the record page.
/// </summary>
public sealed record FormRead(Guid? FormId, string? FormKey, int? Version = null, Guid? RecordId = null);

/// <summary>Data read through several forms (<see cref="IFormRecords.ReadThrough"/>): what the person may read of it, the
/// keys they read masked, and the keys whose values never go to a model, whoever asks.</summary>
public sealed record FormReading(JsonObject Data, IReadOnlySet<string> Masked, IReadOnlySet<string> Sensitive);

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
    /// keeps that version's rule (its record masks it); of every form that had the key, a deleted one too. Empty when no
    /// published form had the key. Read afresh on every call, so a publish applies at once.</summary>
    Task<IReadOnlySet<string>> SensitiveKeys(string formKey, CancellationToken ct = default);

    /// <summary>
    /// Data that went through several forms — a process case's variables, which the forms of its steps, of its record and
    /// of the cases its call tree shares data with showed or captured — as this person may read it: each form's reading
    /// applied in turn, as on its record page (<see cref="ForReader"/>: fields hidden for them removed, sensitive values
    /// masked without ViewSensitive), so the strictest of them holds; and the keys sensitive in any version of any of these
    /// forms (<see cref="SensitiveKeys"/>), which never go to a model. Deleted forms count: their data keeps their rules.
    /// The system reads everything. Read afresh on every call.
    /// </summary>
    Task<FormReading> ReadThrough(UserContext who, IReadOnlyCollection<FormRead> forms, JsonObject data, CancellationToken ct = default);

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

    /// <summary>The same for the records of several cases at once (a page of «کارهای من»), each case with the form of its
    /// record: a case that is not open is left out. One read for them all where the implementation can.</summary>
    async Task<IReadOnlyDictionary<(Guid Instance, Guid Form), IReadOnlyDictionary<string, string>>> OpenFieldStates(
        IReadOnlyCollection<(Guid Instance, Guid Form)> cases, CancellationToken ct = default)
    {
        var result = new Dictionary<(Guid Instance, Guid Form), IReadOnlyDictionary<string, string>>();
        foreach (var c in cases.Distinct())
            if (await OpenFieldStates(c.Instance, c.Form, ct) is { } states) result[c] = states;
        return result;
    }
}

/// <summary>
/// An external inquiry a form makes when a record is saved (settings.inquiries: Shahkar, the civil registry … through the
/// bank's ESB): <see cref="Method"/> to <see cref="Path"/> under the base URL of the named <see cref="Connection"/> (its
/// credentials stay there), with <see cref="Body"/> for a POST; {{field}} in them reads <see cref="Values"/> (the record's
/// values), {{secret.name}} a secret value of the connection. The answer passes when <see cref="OkIf"/> — an expression over
/// <c>response</c> {status, headers, body} and the values — holds for a 2xx response.
/// </summary>
public sealed record InquiryCall(string Key, string Label, string Connection, string Method, string Path, string? Body, string OkIf,
    int TimeoutSeconds, IReadOnlyDictionary<string, JsonNode?> Values, Guid? UserId);

/// <summary>How an inquiry ended: the service answered and the answer passed or did not (<see cref="Refused"/>), or the
/// call failed — no answer within the time limit, an error status, a connection that cannot be used (<see cref="Failed"/>).</summary>
public enum InquiryOutcome { Passed, Refused, Failed }

/// <summary>An inquiry's outcome, the response's HTTP status when there was one and a short code of a failure (HTTP_503 …)
/// — never the values sent or received.</summary>
public sealed record InquiryAnswer(InquiryOutcome Outcome, int? Status = null, string? Code = null);

/// <summary>
/// External inquiries of forms, through the named connections of service tasks (implemented by the process module, which
/// keeps the connections, their secrets, allowed hosts and response limits).
/// </summary>
public interface IFormInquiries
{
    /// <summary>Makes the call. Never throws for the service's sake: a failure is <see cref="InquiryOutcome.Failed"/>.</summary>
    Task<InquiryAnswer> Run(InquiryCall call, CancellationToken ct = default);

    /// <summary>Whether a connection of this name exists.</summary>
    Task<bool> Exists(string connection, CancellationToken ct = default);

    /// <summary>Null when <paramref name="who"/> may put the connection in a form — the right a process model needs on it,
    /// «طراحی فرایند»; otherwise why not.</summary>
    Task<InquiryRefusal?> Refusal(UserContext who, string connection, CancellationToken ct = default);
}

/// <summary>Why a connection may not be used, in Persian, and the connection's securable when it exists (a refusal that
/// names it offers «درخواست دسترسی»).</summary>
public sealed record InquiryRefusal(string Message, Guid? SecurableId);
