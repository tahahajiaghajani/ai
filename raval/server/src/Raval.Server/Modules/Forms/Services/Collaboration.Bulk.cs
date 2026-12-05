using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Realtime;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Forms.Services;

/// <summary>What a bulk change did, as its watchers are told of it: the action, the keys it set (set), the comment's text and
/// the person who made it (who started the operation, whoever ended it).</summary>
public sealed record BulkChange(Guid BulkId, string Action, IReadOnlyList<string> Keys, string? Comment, Guid ActorId, string ActorName);

/// <summary>
/// Watchers and bulk changes (<see cref="BulkOps"/>, docs/spec/WORK.md §E): instead of one notification per record and
/// watcher (<see cref="SendDue"/>), each watcher gets one notification for all the records of the operation they watch
/// and can read — titled by the count, naming the first records. What it tells follows the digest's rules: the fields
/// changed only when they are not hidden for the watcher (an edit of only such fields, or of the owner alone, is not
/// mentioned at all), who changed them only to watchers who may read the history of every record it names, a
/// comment with its author to every reader; no values, so nothing masked or overwritten since can show; drafts'
/// changes are announced once they are submitted.
/// </summary>
public sealed partial class Collaboration
{
    /// <summary>Records a bulk notification names; the rest are counted.</summary>
    private const int BulkNamed = 8;

    /// <summary>
    /// One record's own event of a bulk change — its history row (<paramref name="historyId"/>) or comment
    /// (<paramref name="commentId"/>) — taken out of the debounced notifications under the record's digest lock, inside the
    /// caller's transaction, which stores the watchers returned with the record's result: both or neither, so a change
    /// whose watchers could not be stored stays with the debounced notifications. Either the event is still unsent and
    /// taken here, or the digest has already told it (null); once the operation <paramref name="bulkId"/> has ended (its
    /// notifications sent or being sent) nothing is taken either. As the digest does, people put into or taken out of a
    /// «مسئول» field by the change go on watching. Returns the record's watchers now, without <paramref name="actor"/>
    /// (their own change is not news to them); whether each may read the record is decided when the operation's
    /// notifications are sent.
    /// </summary>
    public async Task<Guid[]?> TakeForBulk(NpgsqlTransaction tx, Guid bulkId, Guid recordId, long? historyId, Guid? commentId, Guid actor,
        CancellationToken ct)
    {
        var c = tx.Connection!;
        await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@k, 0))", new { k = "forms.watch:" + recordId }, ct));
        // after the record's lock, as the digest takes them; an operation that ended meanwhile sent its notifications
        if (await c.ExecuteScalarAsync<bool?>(tx.Cmd("select status in ('queued', 'running') from forms.bulk_ops where id = @bulkId for share",
                new { bulkId }, ct)) != true) return null;
        var taken = (await c.QueryAsync<long>(tx.Cmd("""
            delete from forms.watch_events where record_id = @recordId
              and ((@historyId::bigint is not null and history_id = @historyId) or (@commentId::uuid is not null and comment_id = @commentId))
            returning id
            """, new { recordId, historyId, commentId }, ct))).ToList();
        if (taken.Count == 0) return null;
        var row = await c.QueryFirstOrDefaultAsync<RecordRow>(tx.Cmd($"select {RecordStore.Cols} from forms.records r where r.id = @recordId", new { recordId }, ct));
        var form = row is null ? null : await forms.Get(row.FormId, ct, tx);
        if (row is null || form is null) return null;
        // a draft is its writer's work in progress: its changes are announced once it is submitted; comments on it are news
        if (historyId is not null && row.Status == "draft") return null;
        var current = (await forms.Current(form, ct)).Parsed;
        var schema = (await forms.Version(form.Id, row.FormVersion, ct, tx))?.Parsed ?? current;
        if (historyId is not null)
        {
            var history = (await c.QueryAsync<HistoryRow>(tx.Cmd("""
                select h.id, h.action, h.changes, h.changed_by, null as changed_by_name, h.changed_at from forms.record_history h
                where h.id = @historyId and h.record_id = @recordId
                """, new { historyId, recordId }, ct))).ToList();
            await KeepAssignees(tx, row, schema, current, history, ct);
        }
        return (await EffectiveWatchers(tx, row, schema, current, ct)).Where(w => w.Id != actor).Select(w => w.Id).ToArray();
    }

    /// <summary>
    /// The notifications of a finished bulk change, inside the transaction that finishes it: one per watcher in
    /// <paramref name="told"/> (the records whose change they are to hear of), about the records they can read now (the
    /// predicate of every list: ViewItems, DeleteItems for records now in the recycle bin). Returns how many were sent.
    /// </summary>
    public async Task<int> BulkNotices(NpgsqlTransaction tx, FormRow form, BulkChange change, IReadOnlyList<(Guid UserId, Guid[] Records)> told,
        Notifier notifier, CancellationToken ct)
    {
        if (told.Count == 0) return 0;
        var c = tx.Connection!;
        var current = (await forms.Current(form, ct)).Parsed;
        var deleted = change.Action == "delete";
        var people = (await c.QueryAsync<(Guid Id, string Name)>(tx.Cmd(
            "select id, display_name from iam.users where id = any(@ids) and status = 'active' and deleted_at is null",
            new { ids = told.Select(t => t.UserId).Distinct().ToArray() }, ct))).ToDictionary(p => p.Id, p => p.Name);
        var sent = 0;
        foreach (var (userId, recordIds) in told)
        {
            if (userId == change.ActorId || !people.TryGetValue(userId, out var name)) continue;
            var reader = Reader(userId, name);
            if (!(await forms.Perms(reader, form, ct)).Has(Perm.BrowseStructure)) continue;
            var args = new DynamicParameters();
            args.Add("ids", recordIds);
            args.Add("formId", form.Id);
            var pred = await security.Predicate(reader, form, current, deleted ? Perm.DeleteItems : Perm.ViewItems, args, ct);
            var rows = (await c.QueryAsync<RecordRow>(tx.Cmd($"""
                select {RecordStore.Cols} from forms.records r {RecordSecurity.Join}
                where r.id = any(@ids) and r.form_id = @formId and r.deleted_at is {(deleted ? "not null" : "null")} and {pred}
                """, args, ct))).ToList();
            // in the order of the operation
            var order = recordIds.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
            rows = rows.OrderBy(r => order.GetValueOrDefault(r.Id)).ToList();
            if (rows.Count == 0) continue;
            if (await BulkNotice(reader, form, current, change, rows, ct) is not { } n) continue;
            await notifier.Add(tx, new NotificationInput(userId, "forms.watch", n.Title, n.Body, n.Link,
                new { formId = form.Id, bulkId = change.BulkId, records = rows.Count }), ct);
            sent++;
        }
        return sent;
    }

    /// <summary>One watcher's notification of a bulk change to <paramref name="rows"/> (records they can read); null when
    /// nothing in it is theirs to know.</summary>
    private async Task<Composed?> BulkNotice(UserContext reader, FormRow form, ParsedSchema current, BulkChange change, List<RecordRow> rows,
        CancellationToken ct)
    {
        var me = reader.User!.Id;
        // who made the change: to those who may read the history of every record named (ViewVersions, or owning it)
        var history = true;
        var perms = new Dictionary<Guid, Perm>();
        foreach (var row in rows)
        {
            if (row.OwnerId == me) continue;
            var key = row.SecurableId ?? Guid.Empty;
            if (!perms.TryGetValue(key, out var p)) perms[key] = p = await security.RecordPerms(reader, form, row.SecurableId, ct);
            if (!p.Has(Perm.ViewVersions)) { history = false; break; }
        }
        var actorName = change.ActorName;
        string? line;
        switch (change.Action)
        {
            case "set":
            {
                // a field hidden for them on any of the records (its version's rules or the current ones) is not named
                var hidden = new HashSet<string>(StringComparer.Ordinal);
                foreach (var version in rows.Select(r => r.FormVersion).Distinct())
                {
                    var schema = (await forms.Version(form.Id, version, ct))?.Parsed ?? current;
                    foreach (var (k, v) in await security.FieldAccess(reader, schema, current, ct))
                        if (v == "hidden") hidden.Add(k);
                }
                var parts = new List<string>();
                foreach (var key in change.Keys)
                {
                    if (key == "$status") parts.Add("«وضعیت»");
                    else if (!key.StartsWith('$') && !hidden.Contains(key) && current.Field(key) is { Type: not "hidden" } f) parts.Add($"«{f.Label}»");
                }
                if (parts.Count == 0) return null;
                line = (history ? $"{actorName}: " : "") + "تغییر گروهی در " + string.Join("، ", parts);
                break;
            }
            case "delete":
                line = history ? $"{actorName} این رکوردها را حذف کرد." : "این رکوردها حذف شدند.";
                break;
            case "comment":
                line = $"نظر {actorName}: «{Clip(change.Comment ?? "", 160)}»";
                break;
            default:
                return null;
        }
        var n = rows.Count;
        var first = Name(rows[0], form);
        var title = change.Action switch
        {
            "delete" => n == 1 ? $"«{first}» حذف شد" : $"{Fa(n)} رکورد «{form.Title}» حذف شد",
            "comment" => n == 1 ? $"نظر تازه روی «{first}»" : $"نظر تازه روی {Fa(n)} رکورد «{form.Title}»",
            _ => n == 1 ? $"«{first}» تغییر کرد" : $"{Fa(n)} رکورد «{form.Title}» تغییر کرد",
        };
        var names = string.Join("، ", rows.Take(BulkNamed).Select(r => $"«{Name(r, form)}»"));
        if (n > BulkNamed) names += $" و {Fa(n - BulkNamed)} رکورد دیگر";
        var body = line + "\n" + names;
        if (body.Length > 1000) body = body[..999] + "…";
        var link = n == 1 ? $"/forms/{form.Id}/records/{rows[0].Id}" : $"/forms/{form.Id}/records";
        return new Composed(title, body, link, n);
    }
}
