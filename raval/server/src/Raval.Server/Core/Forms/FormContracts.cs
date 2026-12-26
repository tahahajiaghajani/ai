using System.Text.Json.Nodes;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Http;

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
    int? ExpectedVersion = null,
    // the external inquiries of a person's save (FormInquiryRun): without it a save that needs one is refused
    FormInquiryRun? Inquiries = null,
    // the case that creates the record (the engine: a start form, or a step's first save of the case form): the number to
    // offer it (called with null); while the form has a record with the one offered, called again with the highest sequence
    // the form's numbers have in that number's pattern, for one past it. Null when there is none (a case already started
    // offers its own number once) — the record then takes the form's own number (RecordStore.NumberFor)
    Func<long?, Task<string?>>? CaseNumber = null);

/// <summary>
/// The external inquiries (settings.inquiries: Shahkar, the civil registry … through <see cref="IFormInquiries"/>) of one
/// record a person saves through <see cref="IFormRecords.Save"/> (<see cref="RecordSaveOptions.Inquiries"/>). No service is
/// called while a transaction is open: a save that needs inquiries without an outcome for its values throws
/// <see cref="FormInquiriesDue"/>, the caller's transaction rolls back, they are made outside it (<see cref="FormInquiriesDue.Make"/>,
/// each within its time limit and audited) and the transaction runs again with this same run — <see cref="Attempts{T}"/>
/// does all of it. A person's save without a run is refused when an inquiry is due, whatever the path (nothing is stored
/// that an inquiry was not asked about); the system's own saves (service tasks, automation run as the system) make none.
/// </summary>
public sealed class FormInquiryRun(string mode)
{
    /// <summary>save | validate | import | import-check | process — the audit record of each inquiry says which.</summary>
    public string Mode { get; } = mode;

    /// <summary>The stored version of the record the outcomes were made for (0 for a new record): a record changed
    /// meanwhile is asked about again.</summary>
    public int? Version { get; set; }

    /// <summary>Each inquiry's outcome (by its key) with the values it was made with, as text: an outcome answers for those
    /// values only.</summary>
    public Dictionary<string, (string Sent, InquiryAnswer Answer)> Outcomes { get; } = new(StringComparer.Ordinal);

    /// <summary>Set when the caller can no longer make inquiries for this record (an import whose time for them ran out): a
    /// due inquiry without an outcome then refuses the save with this message for its label instead of being asked for.</summary>
    public Func<string, string>? Refusal { get; set; }

    /// <summary>Runs <paramref name="transaction"/> — the caller's own transaction, which saves the record with this run — and
    /// when inquiries are due makes them outside it and runs it again; a record changed meanwhile is asked about again, twice
    /// at most (then 409).</summary>
    public static async Task<T> Attempts<T>(Func<Task<T>> transaction, CancellationToken ct = default)
    {
        for (var round = 0; ; round++)
        {
            try { return await transaction(); }
            catch (FormInquiriesDue due)
            {
                if (round >= 2) throw ApiException.Conflict("این رکورد در این فاصله تغییر کرد؛ صفحه را دوباره بارگذاری کنید و دوباره ثبت کنید.", "version_conflict");
                await due.Make(ct);
            }
        }
    }
}

/// <summary>Thrown by <see cref="IFormRecords.Save"/> when inquiries a person's save needs have no outcome for its values in
/// its <see cref="FormInquiryRun"/>: the transaction it was thrown in rolls back before they are made (<see cref="Make"/>).</summary>
public sealed class FormInquiriesDue(IReadOnlyList<string> labels, Func<CancellationToken, Task> make) : Exception("inquiries are due")
{
    /// <summary>The labels of the inquiries to make.</summary>
    public IReadOnlyList<string> Labels { get; } = labels;

    /// <summary>Makes them at once — outside any transaction, each within its own time limit, each call audited — and keeps
    /// their outcomes in the run.</summary>
    public Task Make(CancellationToken ct = default) => make(ct);
}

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
    /// numbers new records, writes history; throws ApiException.Validation with per-field Persian messages. A person's save
    /// of a form with external inquiries passes <see cref="RecordSaveOptions.Inquiries"/> and runs its transaction through
    /// <see cref="FormInquiryRun.Attempts{T}"/> (the save throws <see cref="FormInquiriesDue"/> until they are made);
    /// without one, a save that needs an inquiry is refused.</summary>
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

    /// <summary>The cases among <paramref name="instances"/> that an open step — of the case, or of a case of its call tree —
    /// is about the person (<see cref="StepSubject"/>): while it is open they change the case's record outside its steps no
    /// more than they manage the case. Empty for the system.</summary>
    Task<IReadOnlySet<Guid>> AboutThem(UserContext who, IReadOnlyCollection<Guid> instances, CancellationToken ct = default);
}

/// <summary>
/// A person an open step of a case is about (a manager rule with skipSubject found them: the step decides on them) does not
/// manage that case while the step is open: not its steps, its actions or its permissions, nor its record outside the steps
/// — its managers are others until the step is done (docs/spec/MODULES.md, the process module). The refusal they get.
/// </summary>
public static class StepSubject
{
    /// <summary>The code of the refusal (403).</summary>
    public const string Code = "step_subject";

    /// <summary>Why a person an open step of a case is about does not manage that case.</summary>
    public const string ManagedByOthers = "مرحلهٔ بازی از این پرونده دربارهٔ خودِ شماست؛ تا آن مرحله باز است، پرونده را دیگران مدیریت می‌کنند.";

    public static ApiException Refusal() => new(403, Code, ManagedByOthers);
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
