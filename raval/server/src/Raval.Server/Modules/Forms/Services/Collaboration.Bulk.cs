using System.Text.Json.Nodes;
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

/// <summary>A bulk change's own event taken out of the debounced notifications: the record's watchers then, and the record's
/// history up to which the change is told (later changes are kept for the operation's notification).</summary>
public sealed record BulkTaken(Guid[] Watchers, long HistoryId);

/// <summary>
/// Watchers and bulk changes (<see cref="BulkOps"/>, docs/spec/WORK.md §F): instead of one notification per record and
/// watcher (<see cref="SendDue"/>), each watcher gets one notification for all the records of the operation they watch
/// and can read — titled by the count, naming the first records — sent by the digest once the operation has ended and
/// its records are quiet (<see cref="Debounce"/>, at the latest <see cref="MaxWait"/> after it ended), and telling the
/// changes that followed it on those records until then too (an automation rule reacting to the change, a quick edit):
/// the digest keeps them for it (<see cref="HoldForBulk"/>) instead of telling them record by record. What it tells
/// follows the digest's rules: the fields changed only when they are not hidden for the watcher (an edit of only such
/// fields, or of the owner alone, is not mentioned at all), who changed them only to watchers who may read the history of
/// every record it names, a comment with its author to every reader; no values, so nothing masked or overwritten since
/// can show; drafts' changes are announced once they are submitted.
/// </summary>
public sealed partial class Collaboration
{
    /// <summary>Records a bulk notification names; the rest are counted.</summary>
    private const int BulkNamed = 8;

    /// <summary>Lines of later changes a bulk notification tells; the rest are counted.</summary>
    private const int BulkLaterLines = 5;

    /// <summary>Operations whose notifications one pass of the digest sends at most.</summary>
    private const int BulkPerPass = 20;

    /// <summary>
    /// One record's own event of a bulk change — its history row (<paramref name="historyId"/>) or comment
    /// (<paramref name="commentId"/>) — taken out of the debounced notifications under the record's digest lock, inside the
    /// caller's transaction, which stores what is returned with the record's result: both or neither, so a change whose
    /// watchers could not be stored stays with the debounced notifications. Either the event is still unsent and taken
    /// here, or the digest has already told it (null); once the notifications of the operation <paramref name="bulkId"/>
    /// are sent (or being sent) nothing is taken either. As the digest does, people put into or taken out of a «مسئول»
    /// field by the change go on watching. Returns the record's watchers now, without <paramref name="actor"/> (their own
    /// change is not news to them) — whether each may read the record is decided when the operation's notifications are
    /// sent — and the record's history the change is told up to: its own row, or for a comment the record's last one.
    /// </summary>
    public async Task<BulkTaken?> TakeForBulk(NpgsqlTransaction tx, Guid bulkId, Guid recordId, long? historyId, Guid? commentId, Guid actor,
        CancellationToken ct)
    {
        var c = tx.Connection!;
        await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@k, 0))", new { k = "forms.watch:" + recordId }, ct));
        // after the record's lock, as the digest takes them; the operation's notifications, once sent, are not added to
        if (await c.ExecuteScalarAsync<bool?>(tx.Cmd("select noticed_at is null from forms.bulk_ops where id = @bulkId for share",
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
        var watchers = (await EffectiveWatchers(tx, row, schema, current, ct)).Where(w => w.Id != actor).Select(w => w.Id).ToArray();
        var upTo = historyId ?? await c.ExecuteScalarAsync<long>(tx.Cmd(
            "select coalesce(max(id), 0) from forms.record_history where record_id = @recordId", new { recordId }, ct));
        return new BulkTaken(watchers, upTo);
    }

    /// <summary>
    /// Field and status changes of a record (<paramref name="history"/>, the digest's) that follow a bulk change of it whose
    /// notification is not sent yet — rows after the history the change is told up to — are taken out and kept for that
    /// notification with the record's watchers now (<paramref name="watchers"/>): an automation rule reacting to the change,
    /// or a quick edit after it, is told there, once for all the operation's records, instead of in a notification of its
    /// own per record. Only for a record that notification names, one it leaves in the list: not after a bulk deletion (a
    /// record brought back and changed is told on its own, with its return), nor for a record in the recycle bin (its
    /// deletion is told on its own, with what came before it). Called by the digest under the record's lock; the
    /// operation's row is held until it commits, so its notification, which claims that row, is sent with them. Returns
    /// whether any were kept.
    /// </summary>
    private async Task<bool> HoldForBulk(NpgsqlTransaction tx, RecordRow row, List<HistoryRow> history, List<Watcher> watchers, CancellationToken ct)
    {
        if (row.DeletedAt is not null || !history.Any(h => h.Action is "update" or "status")) return false;
        var c = tx.Connection!;
        // the latest operation that changed the record before a row is the one it follows
        var holds = (await c.QueryAsync<(Guid BulkId, long HistoryId)>(tx.Cmd("""
            select i.bulk_id, i.history_id from forms.bulk_items i join forms.bulk_ops o on o.id = i.bulk_id
            where i.record_id = @recordId and i.history_id is not null and o.noticed_at is null and o.action <> 'delete'
            order by i.history_id desc
            for share of o
            """, new { recordId = row.Id }, ct))).ToList();
        if (holds.Count == 0) return false;
        var kept = new List<(Guid BulkId, long HistoryId)>();
        history.RemoveAll(h =>
        {
            if (h.Action is not ("update" or "status")) return false;
            foreach (var (bulkId, upTo) in holds)
                if (h.Id > upTo) { kept.Add((bulkId, h.Id)); return true; }
            return false;
        });
        if (kept.Count == 0) return false;
        await c.ExecuteAsync(tx.Cmd("""
            insert into forms.bulk_follow_ups (bulk_id, history_id, record_id, watchers)
            select t.bulk_id, t.history_id, @recordId, @watchers from unnest(@bulks::uuid[], @ids::bigint[]) as t(bulk_id, history_id)
            on conflict do nothing
            """, new
        {
            recordId = row.Id, bulks = kept.Select(k => k.BulkId).ToArray(), ids = kept.Select(k => k.HistoryId).ToArray(),
            watchers = watchers.Select(w => w.Id).ToArray(),
        }, ct));
        return true;
    }

    /// <summary>
    /// The notifications of bulk changes due at <paramref name="nowUtc"/>: operations that ended <see cref="Debounce"/> ago
    /// and whose records have no later field change still waiting in the digest (it keeps them for the operation; a
    /// deletion waits for none), or that ended <see cref="MaxWait"/> ago. Run by <see cref="SendDue"/> after the records'
    /// own digests.
    /// </summary>
    private async Task<(int Sent, bool More)> SendBulkNotices(Notifier notifier, DateTime nowUtc, CancellationToken ct)
    {
        var due = (await db.Query<Guid>("""
            select o.id from forms.bulk_ops o
            where o.noticed_at is null and o.finished_at is not null
              and (o.finished_at <= @stale or (o.finished_at <= @quiet and (o.action = 'delete' or not exists (
                select 1 from forms.bulk_items i
                join forms.watch_events e on e.record_id = i.record_id and e.history_id > i.history_id
                join forms.record_history h on h.id = e.history_id and h.action in ('update', 'status')
                where i.bulk_id = o.id and i.history_id is not null))))
            order by o.finished_at, o.id limit @n
            """, new { quiet = nowUtc - Debounce, stale = nowUtc - MaxWait, n = BulkPerPass + 1 }, ct)).ToList();
        var sent = 0;
        foreach (var bulkId in due.Take(BulkPerPass))
            try { sent += await SendBulk(bulkId, notifier, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "bulk {Bulk}: watchers' notification failed", bulkId); }
        return (sent, due.Count > BulkPerPass);
    }

    private sealed class BulkNoticeRow
    {
        public Guid FormId { get; set; }
        public Guid CreatedBy { get; set; }
        public string Action { get; set; } = "";
        public JsonObject Params { get; set; } = [];
        public string? ActorName { get; set; }
    }

    /// <summary>A later change of one of an operation's records, kept for its notification (<see cref="HoldForBulk"/>).</summary>
    private sealed class LaterRow
    {
        public long HistoryId { get; set; }
        public Guid RecordId { get; set; }
        public Guid[] Watchers { get; set; } = [];
        public JsonObject Changes { get; set; } = [];
        public Guid? ChangedBy { get; set; }
        public string? ChangedByName { get; set; }
    }

    /// <summary>One operation's notifications, once: the operation's row is claimed (a digest keeping a later change for it
    /// has committed it before, or keeps it no more), then one notification per watcher.</summary>
    private async Task<int> SendBulk(Guid bulkId, Notifier notifier, CancellationToken ct) => await db.Tx(async (c, tx) =>
    {
        var op = await c.QueryFirstOrDefaultAsync<BulkNoticeRow>(tx.Cmd("""
            with o as (
              update forms.bulk_ops set noticed_at = now() where id = @bulkId and noticed_at is null and finished_at is not null
              returning form_id, created_by, action, params
            )
            select o.form_id, o.created_by, o.action, o.params, u.display_name as actor_name from o left join iam.users u on u.id = o.created_by
            """, new { bulkId }, ct));
        var form = op is null ? null : await forms.Get(op.FormId, ct, tx);
        if (op is null || form is null) return 0;
        var changed = (await c.QueryAsync<(Guid RecordId, Guid[] Watchers)>(tx.Cmd(
            "select record_id, watchers from forms.bulk_items where bulk_id = @bulkId and status = 'done' and watchers is not null order by seq",
            new { bulkId }, ct))).ToList();
        var later = (await c.QueryAsync<LaterRow>(tx.Cmd("""
            select f.history_id, f.record_id, f.watchers, h.changes, h.changed_by, u.display_name as changed_by_name
            from forms.bulk_follow_ups f join forms.record_history h on h.id = f.history_id left join iam.users u on u.id = h.changed_by
            where f.bulk_id = @bulkId order by f.history_id
            """, new { bulkId }, ct))).ToList();
        if (changed.Count == 0) return 0;
        var keys = op.Params["set"] is JsonObject set ? set.Select(x => x.Key).ToArray() : [];
        var change = new BulkChange(bulkId, op.Action, keys, J.Str(op.Params, "body"), op.CreatedBy, op.ActorName ?? "");
        return await BulkNotices(tx, form, change, changed, later, notifier, ct);
    }, ct);

    /// <summary>
    /// One notification per watcher of a bulk change: of the records whose change they are to hear of
    /// (<paramref name="changed"/>, the operation's order) and of the later changes kept for it they did not make
    /// themselves (<paramref name="later"/>) — about the records they can read now (the predicate of every list:
    /// ViewItems, DeleteItems for records now in the recycle bin). Returns how many were sent.
    /// </summary>
    private async Task<int> BulkNotices(NpgsqlTransaction tx, FormRow form, BulkChange change, List<(Guid RecordId, Guid[] Watchers)> changed,
        List<LaterRow> later, Notifier notifier, CancellationToken ct)
    {
        var told = new Dictionary<Guid, (HashSet<Guid> Changed, List<LaterRow> Later)>();
        (HashSet<Guid> Changed, List<LaterRow> Later) Of(Guid userId) =>
            told.TryGetValue(userId, out var t) ? t : told[userId] = ([], []);
        foreach (var (recordId, watchers) in changed)
            foreach (var w in watchers) Of(w).Changed.Add(recordId);
        foreach (var l in later)
            foreach (var w in l.Watchers.Where(w => w != l.ChangedBy)) Of(w).Later.Add(l);
        if (told.Count == 0) return 0;
        var c = tx.Connection!;
        var current = (await forms.Current(form, ct)).Parsed;
        var deleted = change.Action == "delete";
        var order = changed.Select((x, i) => (x.RecordId, i)).ToDictionary(x => x.RecordId, x => x.i);
        var people = (await c.QueryAsync<(Guid Id, string Name)>(tx.Cmd(
            "select id, display_name from iam.users where id = any(@ids) and status = 'active' and deleted_at is null",
            new { ids = told.Keys.ToArray() }, ct))).ToDictionary(p => p.Id, p => p.Name);
        var sent = 0;
        foreach (var (userId, (mine, theirs)) in told)
        {
            if (!people.TryGetValue(userId, out var name)) continue;
            var reader = Reader(userId, name);
            if (!(await forms.Perms(reader, form, ct)).Has(Perm.BrowseStructure)) continue;
            var args = new DynamicParameters();
            args.Add("ids", mine.Concat(theirs.Select(l => l.RecordId)).Distinct().ToArray());
            args.Add("formId", form.Id);
            var pred = await security.Predicate(reader, form, current, deleted ? Perm.DeleteItems : Perm.ViewItems, args, ct);
            var rows = (await c.QueryAsync<RecordRow>(tx.Cmd($"""
                select {RecordStore.Cols} from forms.records r {RecordSecurity.Join}
                where r.id = any(@ids) and r.form_id = @formId and r.deleted_at is {(deleted ? "not null" : "null")} and {pred}
                """, args, ct))).ToList();
            // in the order of the operation
            rows = rows.OrderBy(r => order.GetValueOrDefault(r.Id)).ToList();
            if (rows.Count == 0) continue;
            if (await BulkNotice(reader, form, current, change, rows, mine, theirs, ct) is not { } n) continue;
            await notifier.Add(tx, new NotificationInput(userId, "forms.watch", n.Title, n.Body, n.Link,
                new { formId = form.Id, bulkId = change.BulkId, records = rows.Count }), ct);
            sent++;
        }
        return sent;
    }

    /// <summary>One watcher's notification of a bulk change to <paramref name="rows"/> (records they can read): the change,
    /// when it is theirs to hear of on any of them (<paramref name="changed"/>), and the later changes kept for it
    /// (<paramref name="later"/>), by who made them; null when nothing in it is theirs to know.</summary>
    private async Task<Composed?> BulkNotice(UserContext reader, FormRow form, ParsedSchema current, BulkChange change, List<RecordRow> rows,
        HashSet<Guid> changed, List<LaterRow> later, CancellationToken ct)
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
        var shown = rows.Select(r => r.Id).ToHashSet();
        var mine = rows.Any(r => changed.Contains(r.Id));
        var theirs = later.Where(l => shown.Contains(l.RecordId)).ToList();
        // a field hidden for them on any of the records (its version's rules or the current ones) is not named
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        if ((mine && change.Action == "set") || theirs.Count > 0)
            foreach (var version in rows.Select(r => r.FormVersion).Distinct())
            {
                var schema = (await forms.Version(form.Id, version, ct))?.Parsed ?? current;
                foreach (var (k, v) in await security.FieldAccess(reader, schema, current, ct))
                    if (v == "hidden") hidden.Add(k);
            }
        List<string> Labels(IEnumerable<string> keys)
        {
            var parts = new List<string>();
            foreach (var key in keys.Distinct())
            {
                if (key == "$status") parts.Add("«وضعیت»");
                else if (!key.StartsWith('$') && !hidden.Contains(key) && current.Field(key) is { Type: not "hidden" } f) parts.Add($"«{f.Label}»");
            }
            return parts;
        }

        var actorName = change.ActorName;
        var lines = new List<string>();
        if (mine)
            switch (change.Action)
            {
                case "set" when Labels(change.Keys) is { Count: > 0 } parts:
                    lines.Add((history ? $"{actorName}: " : "") + "تغییر گروهی در " + string.Join("، ", parts));
                    break;
                case "delete":
                    lines.Add(history ? $"{actorName} این رکوردها را حذف کرد." : "این رکوردها حذف شدند.");
                    break;
                case "comment":
                    lines.Add($"نظر {actorName}: «{Clip(change.Comment ?? "", 160)}»");
                    break;
                case "upgrade":
                    lines.Add(history ? $"{actorName} این رکوردها را به نسخهٔ تازهٔ فرم منتقل کرد." : "این رکوردها به نسخهٔ تازهٔ فرم منتقل شدند.");
                    break;
            }
        var said = lines.Count;
        // what followed on these records, by who made it (to readers of every record's history) — the fields only
        var n = rows.Count;
        var groups = theirs.GroupBy(l => history ? l.ChangedBy : null)
            .Select(g => (Actor: g.First().ChangedByName ?? "سامانه", Records: g.Select(l => l.RecordId).Distinct().Count(),
                Parts: Labels(g.SelectMany(l => l.Changes.Select(x => x.Key)))))
            .Where(g => g.Parts.Count > 0).ToList();
        foreach (var g in groups.Take(BulkLaterLines))
            lines.Add((said > 0 ? "سپس " : "") + (history ? $"{g.Actor}: " : "") + "تغییر در " + string.Join("، ", g.Parts)
                + (g.Records < n ? $" ({Fa(g.Records)} رکورد)" : ""));
        if (groups.Count > BulkLaterLines) lines.Add($"و {Fa(groups.Count - BulkLaterLines)} تغییر دیگر");
        if (lines.Count == 0) return null;

        var first = Name(rows[0], form);
        var title = (said > 0 ? change.Action : "set") switch
        {
            "delete" => n == 1 ? $"«{first}» حذف شد" : $"{Fa(n)} رکورد «{form.Title}» حذف شد",
            "comment" => n == 1 ? $"نظر تازه روی «{first}»" : $"نظر تازه روی {Fa(n)} رکورد «{form.Title}»",
            "upgrade" => n == 1 ? $"«{first}» به نسخهٔ تازهٔ فرم منتقل شد" : $"{Fa(n)} رکورد «{form.Title}» به نسخهٔ تازهٔ فرم منتقل شد",
            _ => n == 1 ? $"«{first}» تغییر کرد" : $"{Fa(n)} رکورد «{form.Title}» تغییر کرد",
        };
        var names = string.Join("، ", rows.Take(BulkNamed).Select(r => $"«{Name(r, form)}»"));
        if (n > BulkNamed) names += $" و {Fa(n - BulkNamed)} رکورد دیگر";
        var body = string.Join("\n", lines) + "\n" + names;
        if (body.Length > 1000) body = body[..999] + "…";
        var link = n == 1 ? $"/forms/{form.Id}/records/{rows[0].Id}" : $"/forms/{form.Id}/records";
        return new Composed(title, body, link, n);
    }
}
