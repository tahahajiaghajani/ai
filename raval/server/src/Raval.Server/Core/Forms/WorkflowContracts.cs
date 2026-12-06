using System.Text.Json.Nodes;
using Npgsql;
using Raval.Core.Auth;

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
