using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Settings;
using Raval.Modules.Automation.Model;

namespace Raval.Modules.Automation.Services;

/// <summary>A dispatcher round: outbox rows read, runs queued from them, waiting runs let through (the hourly cap).</summary>
public sealed record DispatchResult(int History, int Comments, int Runs, bool More, int Released = 0);

/// <summary>
/// The outbox reader («automation.dispatch»): reads forms.record_history (bigserial) and forms.record_comments after
/// the cursor (auto.cursor; one dispatcher at a time by an advisory lock), matches enabled rules and queues their
/// runs, all in one transaction.
/// <para>History ids are handed out before the writing transaction commits, so a smaller id can appear after a
/// bigger one. The cursor only moves over consecutive ids; a missing id (a transaction still open, or one rolled
/// back) is waited for. Whoever took it had a transaction id before the snapshot that first saw the gap was taken
/// (every history row follows its record write, which assigned the id, and the missing id was handed out before the
/// next one was committed). So when the gap is first seen the dispatcher takes a transaction id of its own — after
/// that snapshot, hence larger than any of theirs — and passes the gap only in a later snapshot in which every
/// transaction up to that id has ended (snapshot xmin above it): the missing rows are then either visible or never
/// coming. Transaction ids are not ordered like history ids, and a running transaction whose id is not below the
/// snapshot's xmax is not listed in it, so neither of those can bound the wait.</para>
/// <para>Comment ids are time-ordered uuids: comments of the last minutes are read again and the ones already
/// handled are kept in auto.seen_comments.</para>
/// <para>Every round also lets the runs waiting in their rule's line (the hourly cap) through as far as the trailing
/// hour has room (<see cref="RunQueue.Release"/>), for every kind of rule.</para>
/// </summary>
public sealed class Dispatcher(Db db, RunQueue runs, SettingsService settings, ILogger<Dispatcher> log) : Raval.App.Web.IWebOutbox
{
    public const int Batch = 500;
    public static readonly TimeSpan CommentWindow = TimeSpan.FromMinutes(10);
    /// <summary>"RAVAL" + 7 (automation): one dispatcher at a time. An advisory lock takes no transaction id, unlike a
    /// row lock on the cursor, so the dispatcher's own id is still free to be taken after the outbox snapshot.</summary>
    private const long LockKey = 0x52_41_56_41_4C_07;

    private sealed class CursorRow
    {
        public long HistoryId { get; set; }
        public long? GapAt { get; set; }
        public long? GapXmax { get; set; }
        public DateTime CommentsSince { get; set; }
    }

    private sealed class HistoryRow
    {
        /// <summary>The snapshot's xmin: every transaction below it had ended when the rows were read.</summary>
        public long Xmin { get; set; }
        // the lateral side is all nulls when nothing is new: every column nullable
        public long? Id { get; set; }
        public Guid? RecordId { get; set; }
        public string? Action { get; set; }
        public Guid? ChangedBy { get; set; }
        public DateTime? ChangedAt { get; set; }
        public Guid? FormId { get; set; }
        public Guid? WorkspaceId { get; set; }
        public string? RecordStatus { get; set; }
        public bool? Deleted { get; set; }
        public bool? WasDraft { get; set; }
        public JsonObject? Changes { get; set; }
        public int? ProducedDepth { get; set; }
        public Guid? ProducedRule { get; set; }
    }

    private sealed class CommentRow
    {
        public Guid Id { get; set; }
        public Guid RecordId { get; set; }
        public Guid AuthorId { get; set; }
        public DateTime CreatedAt { get; set; }
        public Guid FormId { get; set; }
        public Guid WorkspaceId { get; set; }
        public string RecordStatus { get; set; } = "";
        public bool Deleted { get; set; }
        public int? ProducedDepth { get; set; }
        public Guid? ProducedRule { get; set; }
    }

    private sealed class RuleInfoRow
    {
        public Guid Id { get; set; }
        public Guid WorkspaceId { get; set; }
        public Guid? FormId { get; set; }
        public string TriggerType { get; set; } = "";
        public JsonObject Trigger { get; set; } = [];
        public DateTime EnabledAt { get; set; }
        public Guid OwnerId { get; set; }
        public int RateLimit { get; set; }
        public bool WorkspaceArchived { get; set; }
    }

    /// <summary>Whether a change or a comment of the last moments waits to be read, and a rule is on that reads them.</summary>
    Task<bool> Raval.App.Web.IWebOutbox.Any(CancellationToken ct) => db.Scalar<bool>("""
        select (exists (select 1 from auto.rules r where r.deleted_at is null and r.enabled and r.trigger_type in ('record.created', 'record.updated', 'record.status'))
                and exists (select 1 from forms.record_history h where h.id > (select k.history_id from auto.cursor k where k.id = 1)))
            or (exists (select 1 from auto.rules r where r.deleted_at is null and r.enabled and r.trigger_type = 'record.commented')
                and exists (select 1 from forms.record_comments c where c.id >= @since and c.visibility = 'public' and c.deleted_at is null
                              and not exists (select 1 from auto.seen_comments sc where sc.comment_id = c.id)))
        """, new { since = V7Floor(DateTime.UtcNow.AddSeconds(-30)) }, ct);

    public async Task<DispatchResult> Run(CancellationToken ct)
    {
        var s = await settings.Get<AutomationSettings>(ct);
        var result = await db.Tx(async (c, tx) =>
        {
            // no row lock (it would take a transaction id now, before the outbox snapshot — see History)
            if (!await c.ExecuteScalarAsync<bool>(tx.Cmd("select pg_try_advisory_xact_lock(@k)", new { k = LockKey }, ct)))
                return new DispatchResult(0, 0, 0, false); // another dispatcher is at work
            var cursor = await c.QueryFirstOrDefaultAsync<CursorRow>(tx.Cmd(
                "select history_id, gap_at, gap_xmax, comments_since from auto.cursor where id = 1", ct: ct));
            if (cursor is null) return new DispatchResult(0, 0, 0, false);
            var rules = s.Enabled
                ? (await c.QueryAsync<RuleInfoRow>(tx.Cmd("""
                    select r.id, r.workspace_id, r.form_id, r.trigger_type, r.trigger, r.enabled_at, r.owner_id, r.rate_limit,
                           w.archived_at is not null as workspace_archived
                    from auto.rules r join core.workspaces w on w.id = r.workspace_id
                    where r.deleted_at is null and r.enabled and r.trigger_type in ('record.created', 'record.updated', 'record.status', 'record.commented')
                    """, ct: ct))).Select(r => new RuleRef(r.Id, r.WorkspaceId, r.FormId, r.OwnerId, r.RateLimit, r.EnabledAt, TriggerDef.Parse(r.Trigger),
                        r.WorkspaceArchived)).ToList()
                : [];
            var counter = new RunQueue.Counter();
            var (history, historyRuns, more) = await History(tx, cursor, rules.Where(r => TriggerTypes.FromHistory(r.Def.Type)).ToList(), s, counter, ct);
            var (comments, commentRuns, moreComments) = await Comments(tx, cursor, rules.Where(r => r.Def.Type == TriggerTypes.Commented).ToList(), s, counter, ct);
            // runs waiting in their rule's line (the hourly cap) go as the trailing hour has room: only after the outbox
            // reads, as any write takes this transaction's id (see History)
            var released = s.Enabled ? await runs.Release(tx, s, ct) : 0;
            await c.ExecuteAsync(tx.Cmd("""
                update auto.cursor set history_id = @HistoryId, gap_at = @GapAt, gap_xmax = @GapXmax, comments_since = @CommentsSince, updated_at = now() where id = 1
                """, cursor, ct));
            return new DispatchResult(history, comments, historyRuns + commentRuns, more || moreComments || released >= RunQueue.ReleaseBatch, released);
        }, ct);
        if (result.Runs > 0) log.LogDebug("automation: {Runs} runs queued from {History} history rows and {Comments} comments", result.Runs, result.History, result.Comments);
        return result;
    }

    // ------------------------------------------------------------------------------------------ history

    private async Task<(int Rows, int Runs, bool More)> History(NpgsqlTransaction tx, CursorRow cursor, List<RuleRef> rules, AutomationSettings s,
        RunQueue.Counter counter, CancellationToken ct)
    {
        var c = tx.Connection!;
        var forms = rules.Where(r => r.FormId is not null).Select(r => r.FormId!.Value).Distinct().ToArray();
        var workspaces = rules.Where(r => r.FormId is null).Select(r => r.WorkspaceId).Distinct().ToArray();
        // the snapshot's xmin comes from the same statement as the rows (READ COMMITTED: one snapshot per statement)
        var rows = (await c.QueryAsync<HistoryRow>(tx.Cmd("""
            select s.xmin, h.*
            from (select pg_snapshot_xmin(pg_current_snapshot())::text::bigint as xmin) s
            left join lateral (
              select h.id, h.record_id, h.action, h.changed_by, h.changed_at, r.form_id, f.workspace_id,
                     r.status as record_status, (r.deleted_at is not null) as deleted,
                     case when r.form_id = any(@forms) or f.workspace_id = any(@workspaces) then h.changes end as changes,
                     case when h.action = 'create' and (r.form_id = any(@forms) or f.workspace_id = any(@workspaces))
                          then exists (select 1 from forms.record_history d where d.record_id = h.record_id and d.changes -> '$status' ->> 'from' = 'draft')
                          else false end as was_draft,
                     p.depth as produced_depth, p.rule_id as produced_rule
              from forms.record_history h
              left join forms.records r on r.id = h.record_id
              left join forms.forms f on f.id = r.form_id
              left join auto.produced p on p.event_key = 'h:' || h.id
              where h.id > @after
              order by h.id
              limit @batch
            ) h on true
            order by h.id
            """, new { forms, workspaces, after = cursor.HistoryId, batch = Batch }, ct))).ToList();
        var snapshot = rows[0];
        var events = rows.Where(r => r.Id is not null).ToList();
        var processable = new List<HistoryRow>();
        var expected = cursor.HistoryId + 1;
        var blocked = false;
        foreach (var e in events)
        {
            if (e.Id != expected)
            {
                // ids expected … e.Id-1 are missing. Whoever took them got its transaction id before this snapshot (see
                // the class remarks). A gap seen before is passed once every transaction up to the id taken then has
                // ended as of this snapshot: the missing rows would be visible now, so they were rolled back.
                if (cursor.GapAt == expected && cursor.GapXmax is { } bound && snapshot.Xmin > bound)
                {
                    cursor.GapAt = null;
                    cursor.GapXmax = null;
                }
                else
                {
                    if (cursor.GapAt != expected || cursor.GapXmax is null)
                    {
                        // first seen now: an id assigned after the snapshot, larger than theirs (this transaction has
                        // written nothing yet, so it is assigned here)
                        cursor.GapAt = expected;
                        cursor.GapXmax = await c.ExecuteScalarAsync<long>(tx.Cmd("select pg_current_xact_id()::text::bigint", ct: ct));
                    }
                    blocked = true;
                    break;
                }
            }
            processable.Add(e);
            cursor.HistoryId = e.Id!.Value;
            expected = cursor.HistoryId + 1;
        }
        if (!blocked) { cursor.GapAt = null; cursor.GapXmax = null; }

        var created = 0;
        foreach (var e in processable)
        {
            if (e.FormId is not { } formId || e.WorkspaceId is not { } wsId || e.RecordId is not { } recordId || e.Deleted == true || e.RecordStatus == "draft") continue;
            foreach (var rule in rules)
            {
                if (rule.FormId is { } rf ? rf != formId : rule.WorkspaceId != wsId) continue;
                if (e.ChangedAt < rule.EnabledAt || e.ProducedRule == rule.Id) continue; // a rule never reacts to its own changes
                if (!TriggerMatch.Matches(rule.Def, e.Action ?? "", e.WasDraft == true, e.RecordStatus, e.Changes)) continue;
                var keys = e.Changes?.Select(x => (JsonNode?)JsonValue.Create(x.Key)).ToArray() ?? [];
                var r = await runs.Create(tx, new RunRequest(rule, formId, recordId, "h:" + e.Id, rule.Def.Type,
                    new JsonObject { ["historyId"] = e.Id, ["action"] = e.Action, ["fields"] = new JsonArray(keys) },
                    e.ChangedBy, (e.ProducedDepth ?? 0) + 1), s, counter, ct);
                if (r is not null) created++;
            }
        }
        return (processable.Count, created, !blocked && events.Count == Batch);
    }

    // ------------------------------------------------------------------------------------------ comments

    private async Task<(int Rows, int Runs, bool More)> Comments(NpgsqlTransaction tx, CursorRow cursor, List<RuleRef> rules, AutomationSettings s,
        RunQueue.Counter counter, CancellationToken ct)
    {
        var c = tx.Connection!;
        var now = await c.ExecuteScalarAsync<DateTime>(tx.Cmd("select now()", ct: ct));
        if (rules.Count == 0)
        {
            cursor.CommentsSince = now;
            return (0, 0, false);
        }
        var rows = (await c.QueryAsync<CommentRow>(tx.Cmd("""
            select c.id, c.record_id, c.author_id, c.created_at, r.form_id, f.workspace_id, r.status as record_status,
                   (r.deleted_at is not null) as deleted, p.depth as produced_depth, p.rule_id as produced_rule
            from forms.record_comments c
            join forms.records r on r.id = c.record_id
            join forms.forms f on f.id = r.form_id
            left join auto.produced p on p.event_key = 'c:' || c.id::text
            where c.id >= @floor and c.deleted_at is null
              -- an internal comment is for the record's staff only: no rule reacts to it (its text would reach {{$comment}})
              and c.visibility = 'public'
              and not exists (select 1 from auto.seen_comments sc where sc.comment_id = c.id)
            order by c.id
            limit @batch
            """, new { floor = V7Floor(cursor.CommentsSince), batch = Batch }, ct))).ToList();
        var created = 0;
        foreach (var e in rows)
        {
            if (e.Deleted || e.RecordStatus == "draft") continue;
            foreach (var rule in rules)
            {
                if (rule.FormId is { } rf ? rf != e.FormId : rule.WorkspaceId != e.WorkspaceId) continue;
                if (e.CreatedAt < rule.EnabledAt || e.ProducedRule == rule.Id) continue;
                var r = await runs.Create(tx, new RunRequest(rule, e.FormId, e.RecordId, "c:" + e.Id, TriggerTypes.Commented,
                    new JsonObject { ["commentId"] = e.Id.ToString() }, e.AuthorId, (e.ProducedDepth ?? 0) + 1), s, counter, ct);
                if (r is not null) created++;
            }
        }
        if (rows.Count > 0)
            await c.ExecuteAsync(tx.Cmd("insert into auto.seen_comments (comment_id) select unnest(@ids) on conflict do nothing",
                new { ids = rows.Select(r => r.Id).ToArray() }, ct));
        var floor = now - CommentWindow;
        if (rows.Count < Batch && floor > cursor.CommentsSince) cursor.CommentsSince = floor;
        return (rows.Count, created, rows.Count == Batch);
    }

    /// <summary>The smallest version-7 uuid of a moment (uuid order = time order: the first 48 bits are Unix milliseconds).</summary>
    public static Guid V7Floor(DateTime utc)
    {
        var ms = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        var hex = Math.Max(0, ms).ToString("x12");
        return Guid.Parse($"{hex[..8]}-{hex[8..12]}-0000-0000-000000000000");
    }
}
