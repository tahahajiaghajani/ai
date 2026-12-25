using System.Text.Json.Nodes;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Storage;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Bpm.Api;

/// <summary>
/// The files in the fields of a case's form records (<c>forms.record_files</c> of the records its steps and its start saved)
/// for the people the process shows them to, who need not read the record through its form's permissions (FormBlobAccess,
/// which this leaves as it is): a step's assignee reads the case record on their task page through the step's field states.
/// A file is readable exactly when a page of its case shows it to the person in its field of that record, as the pages'
/// own code reads it — never a rule beside theirs:
/// <list type="bullet">
/// <item>whoever may see the case (<see cref="ProcessQueries.InstanceRights"/>, the decision of the case page and the task
/// page: its monitors and its participants — initiator, assignees, performers, candidates of an open step …) opens every
/// task page of it (<see cref="ProcessQueries.TaskDetail"/>), read as there (<see cref="ProcessEngine.ReadTask"/>): without
/// the fields the step hides, those the form hides from them, sensitive values masked without ViewSensitive. A done step's
/// page stays open to whoever did it (they stay a participant): they saw the file, and may read it still;</item>
/// <item>its initiator reads the case record through the start form they filled it in with (<see cref="ProcessEngine.ReadStart"/>);</item>
/// <item>its monitors read its variables on the case page (<see cref="ProcessEngine.ReadCase"/>).</item>
/// </list>
/// Pages are read without the person's unsent draft, which is theirs and never checked against the record. Records in the
/// recycle bin serve none, nor do those of a form in it (whose pages are no longer found).
/// </summary>
public sealed class CaseFileAccess(Db db, ProcessQueries queries, ProcessEngine engine) : IBlobAccess
{
    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct)
    {
        if (who.User is not { } me) return false;
        var holders = await db.Query<(Guid RecordId, Guid FormId, string FieldKey, Guid InstanceId)>("""
            select rf.record_id, r.form_id, rf.field_key, r.process_instance_id
            from forms.record_files rf join forms.records r on r.id = rf.record_id join forms.forms f on f.id = r.form_id
            where rf.blob_id = @blobId and r.deleted_at is null and f.deleted_at is null and r.process_instance_id is not null
            limit 20
            """, new { blobId }, ct);
        foreach (var held in holders.GroupBy(h => h.InstanceId))
        {
            var inst = await db.One<InstanceRow>($"select {InstanceRow.Columns} from bpm.instances where id = @id", new { id = held.Key }, ct);
            var p = inst is null ? null : await db.One<ProcessRow>($"select {ProcessRow.Columns} from bpm.processes where id = @pid", new { pid = inst.ProcessId }, ct);
            if (inst is null || p is null) continue;
            var rights = await queries.InstanceRights(who, inst, p, ct);
            if (!rights.View) continue;
            // a page shows the file when it reads one of the records holding it, through that record's own form, and has the
            // file in its field (a page of another form never reads the record: ProcessEngine.RecordOf)
            bool Shown(TaskReading? page) => page is { RecordId: { } rid, FormId: { } fid }
                && held.Any(h => h.RecordId == rid && h.FormId == fid && Shows(page.Data, h.FieldKey, blobId));

            // the task pages, the person's own steps first; the pages of one step over one record read alike (a loop's
            // rounds, a committee's votes) and are read once
            var tasks = await db.Query<TaskRow>($"""
                select {TaskRow.Columns} from bpm.tasks where instance_id = @id and form_key is not null
                order by case when assignee_id = @me or completed_by = @me then 0 else 1 end, created_at desc, id desc
                """, new { id = inst.Id, me = me.Id }, ct);
            var read = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in tasks)
                if (read.Add($"{t.FormId}|{t.FormVersion}|{t.RecordId}|{t.Config?["formMode"].S()}|{t.Config?["defaultFieldState"].S()}|{t.FieldStates?.ToJsonString()}")
                    && Shown(await Readable(() => engine.ReadTask(who, t, inst, withDraft: false, ct))))
                    return true;
            if (inst.InitiatorId == me.Id && Shown(await Readable(() => engine.ReadStart(who, inst, ct)))) return true;
            if (rights.Monitor)
            {
                var variables = (await engine.ReadCase(who, inst, inst.Variables, ct)).Data;
                if (held.Any(h => Shows(variables, h.FieldKey, blobId))) return true;
            }
        }
        return false;
    }

    /// <summary>A page as its reader gets it; none when it can no longer be read (its form was deleted: the page is not found).</summary>
    private static async Task<TaskReading?> Readable(Func<Task<TaskReading?>> read)
    {
        try { return await read(); }
        catch (ApiException e) when (e.Status == 404) { return null; }
    }

    /// <summary>Whether data a page shows has the file in a field, keyed as <c>forms.record_files</c> keys it: the field, or
    /// «grid.column» for a grid's cells. A value masked or left out shows none.</summary>
    private static bool Shows(JsonObject data, string fieldKey, Guid blobId)
    {
        var dot = fieldKey.IndexOf('.');
        if (dot < 0) return Holds(data[fieldKey], blobId);
        var column = fieldKey[(dot + 1)..];
        return data[fieldKey[..dot]] is JsonArray rows && rows.OfType<JsonObject>().Any(row => Holds(row[column], blobId));
    }

    /// <summary>A file value (one file, or a list of them) that is the blob.</summary>
    private static bool Holds(JsonNode? value, Guid blobId) => value switch
    {
        JsonObject file => Guid.TryParse(file["id"].S(), out var id) && id == blobId,
        JsonArray files => files.OfType<JsonObject>().Any(f => Holds(f, blobId)),
        _ => false,
    };
}
