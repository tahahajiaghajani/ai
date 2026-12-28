using System.Text.Json.Nodes;
using Npgsql;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Http;

namespace Raval.Core.Forms;

/// <summary>
/// The actions that follow the transitions of a form's workflow (<c>schema.workflow.transitions[].actions</c>: automation
/// action types — setField, notify, comment, startProcess, createRecord, webhook, setOwner). The automation module keeps
/// them as rules of the form: made, changed and removed only by publishing the form (the rules page shows them read-only),
/// run as the person who published it, once per transition taken (the outbox queues one run per history row of the
/// change). The forms module calls it from its single publish path (<c>FormStore.Publish</c>).
/// </summary>
public interface IWorkflowActions
{
    /// <summary>Checks the actions of a schema about to be published as the person publishing it (they must be able to
    /// make such rules): Persian errors under the key "workflow"; none when all is well.</summary>
    Task<IDictionary<string, string[]>> Check(UserContext publisher, Guid formId, JsonObject schema, CancellationToken ct);

    /// <summary>Makes the form's workflow rules what the published schema says, inside the publishing transaction.</summary>
    Task Sync(NpgsqlTransaction tx, UserContext publisher, Guid formId, JsonObject schema, CancellationToken ct);
}

/// <summary>
/// A transition of a form's workflow refused to the person taking it: they are none of the people it allows, or the
/// who-field that names them they set themselves (docs/spec/WORK.md §G). A 422 like any refusal of the workflow (its
/// errors name the status field), thrown by the save inside its transaction; the refusal of a person is security-relevant,
/// so the code that runs the transaction audits it once that rolled back, outside it (<see cref="Audit"/>: written inside,
/// the row would roll back with the change it refuses) — the record's PUT, the board's PATCH and bulk changes, and a
/// process task's form. A check of the values (<c>…/validate</c>) audits nothing.
/// </summary>
public sealed class TransitionRefused : ApiException
{
    public const string AuditAction = "record.transition_refused";

    public Guid RecordId { get; }
    public Guid? WorkspaceId { get; }
    /// <summary>The audit event's details: the form, the transition (id and label), the statuses and the Persian reason.</summary>
    public object Details { get; }

    public TransitionRefused(IDictionary<string, string[]> errors, string message, Guid recordId, Guid? workspaceId, object details)
        : base(422, "validation", message)
    {
        Errors = errors;
        RecordId = recordId;
        WorkspaceId = workspaceId;
        Details = details;
    }

    /// <summary>Audits the refusal after the transaction it rolled back (never pass that transaction).</summary>
    public Task Audit(AuditService audit, UserContext who, CancellationToken ct) =>
        audit.Write(who, AuditAction, "record", RecordId.ToString(), Details, WorkspaceId, null, ct);
}
