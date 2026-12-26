using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Forms.Services;
using Raval.Modules.Reports;

namespace Raval.Modules.Demo;

/// <summary>
/// The sample cases' times, given in one place once they are all seeded (docs/spec/DEMO.md §4.7; the clock is
/// <see cref="DemoContext.At"/>, <see cref="DemoContext.Ago"/> and <see cref="DemoContext.Later"/>). The engine, the record
/// store and SQL's now() write the moment they run, seconds apart; here, in one transaction, every row a simulated stretch
/// wrote takes that stretch's time — so the rows of one engine run keep one time and, ordered by time then id, the order
/// they were written — and so do the times the engine keeps in a case's JSON (who did a step, when). Deadlines move with
/// their steps: an open step's deadline, goal and queued bpm.sla jobs stay as far from its start in working time (calendar
/// time for a 24/7 deadline) as the engine set them, so nothing a waiting case shows is overdue. Then what a presenter would
/// see is checked — every step within its deadline and after the one before it, a case after the previous case of its
/// process, a list's records and a record's history in order, no open goal or deadline about to pass, whatever the hour the
/// package is built — and any of it off throws, the transaction undone. The cases' numbers follow the year they now begin
/// in (<see cref="Renumber"/>). Definitions (forms, processes, libraries, reports) keep the moment they were built; what the
/// server does on its own later (indexing, watch digests, job bookkeeping) and the sealed audit trail keep theirs.
/// </summary>
internal static partial class DemoTimes
{
    /// <summary>The time columns of what a step writes: a case (its tasks, tokens, history, comments, files …), a record and
    /// its history, files and documents, notifications (not the watch digests, which the server sends later on its own).</summary>
    internal static readonly (string Table, string[] Columns, string? Only)[] Columns =
    [
        ("bpm.activity_log", ["started_at", "ended_at"], null),
        ("bpm.attachments", ["created_at", "deleted_at"], null),
        ("bpm.comments", ["created_at", "deleted_at"], null),
        ("bpm.committee_minutes", ["started_at", "decided_at", "created_at"], null),
        ("bpm.drafts", ["created_at", "updated_at"], null),
        ("bpm.incidents", ["created_at", "resolved_at", "noticed_at"], null),
        ("bpm.instances", ["started_at", "ended_at", "updated_at", "suspended_at"], null),
        ("bpm.participants", ["added_at"], null),
        ("bpm.task_actions", ["created_at"], null),
        ("bpm.task_cc", ["created_at", "read_at"], null),
        ("bpm.tasks", ["created_at", "claimed_at", "completed_at", "updated_at", "draft_saved_at", "paused_at", "opened_at"], null),
        ("bpm.tokens", ["created_at", "updated_at"], null),
        ("core.blobs", ["created_at"], null),
        ("core.notifications", ["created_at"], "kind <> 'forms.watch'"),
        ("docs.documents", ["created_at", "updated_at", "checked_out_at", "deleted_at"], null),
        ("docs.document_versions", ["created_at", "approved_at"], null),
        ("forms.records", ["created_at", "updated_at", "submitted_at", "resolved_at", "deleted_at"], null),
        ("forms.record_history", ["changed_at"], null),
        ("forms.record_comments", ["created_at", "edited_at", "deleted_at"], null),
        ("forms.comment_edits", ["written_at", "replaced_at"], null),
        ("forms.record_attachments", ["added_at", "removed_at"], null),
        ("forms.record_links", ["created_at", "removed_at"], null),
        ("forms.record_watchers", ["created_at", "updated_at"], null),
    ];

    /// <summary>How far ahead of the build an open step's goal and deadline must be: the package is drained of the jobs due
    /// within a minute, and nothing the presentation shows waiting may turn «در خطر» while it is built.</summary>
    internal static readonly TimeSpan Ahead = TimeSpan.FromHours(1);

    /// <summary>A simulated stretch's rows (by the database's clock) and their time, and how long a build gives it that time
    /// (<see cref="DemoTimeStretch.Latest"/>, <see cref="DemoTimeStretch.Anchor"/>).</summary>
    private sealed record Window(DateTime From, DateTime To, DateTime Sim, DateTime? Latest, DateTime? Anchor);

    private sealed record Moved(Guid Id, DateTime Real, DateTime Sim, DateTime? DueAt, DateTime? WarnAt, bool Business);

    internal static async Task Apply(DemoContext ctx, CancellationToken ct)
    {
        var stretches = ctx.TimeStretches;
        if (stretches.All(s => s.Simulated is null)) return;
        var db = ctx.Service<Db>();
        var cal = await ctx.Service<BusinessCalendar>().Snapshot(ct);
        var models = ctx.Service<ModelCache>();
        var end = DateTime.SpecifyKind(await db.Scalar<DateTime>("select clock_timestamp()", ct: ct), DateTimeKind.Utc);
        var windows = new List<Window>();
        for (var i = 0; i < stretches.Count; i++)
            if (stretches[i].Simulated is { } sim)
                windows.Add(new Window(stretches[i].From, i + 1 < stretches.Count ? stretches[i + 1].From : end, sim, stretches[i].Latest, stretches[i].Anchor));

        List<DemoRenumbered> renumbered = [];
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                create temp table demo_windows (n int not null, from_at timestamptz not null, to_at timestamptz not null, sim timestamptz not null) on commit drop;
                insert into demo_windows select * from unnest(@ns, @froms, @tos, @sims);
                """, new
            {
                ns = Enumerable.Range(0, windows.Count).ToArray(), froms = windows.Select(w => w.From).ToArray(), tos = windows.Select(w => w.To).ToArray(),
                sims = windows.Select(w => w.Sim).ToArray(),
            }, ct));
            if (await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                    select exists(select 1 from bpm.timers x join demo_windows w on x.created_at >= w.from_at and x.created_at < w.to_at)
                    """, ct: ct)))
                throw new InvalidOperationException("demo: a sample case armed a timer; simulated times do not move timers");

            // the deadlines, read before their steps move: the tasks' (with their SLA jobs) and the cases' own
            var tasks = (await c.QueryAsync<Moved>(tx.Cmd("""
                select t.id, t.created_at as real, w.sim, t.due_at as dueat, t.warn_at as warnat, coalesce((t.config->>'businessTime')::boolean, true) as business
                from bpm.tasks t join demo_windows w on t.created_at >= w.from_at and t.created_at < w.to_at
                where t.due_at is not null or t.warn_at is not null
                """, ct: ct))).ToList();
            var cases = new List<Moved>();
            foreach (var (id, real, sim, due, warn, versionId, settings) in await c.QueryAsync<(Guid, DateTime, DateTime, DateTime?, DateTime?, Guid, string?)>(tx.Cmd("""
                    select i.id, i.started_at, w.sim, i.due_at, i.warn_at, i.version_id, p.settings::text
                    from bpm.instances i join bpm.processes p on p.id = i.process_id
                    join demo_windows w on i.started_at >= w.from_at and i.started_at < w.to_at
                    where i.due_at is not null or i.warn_at is not null
                    """, ct: ct)))
            {
                // the case's deadline is the process's settings' or its model's (EngineRun.CreateInstance)
                var dueConfig = (settings is null ? null : JsonNode.Parse(settings)?["due"] as JsonObject) ?? (await models.Get(versionId, tx, ct)).Config["due"] as JsonObject;
                cases.Add(new Moved(id, real, sim, due, warn, dueConfig?["businessTime"] is null || dueConfig["businessTime"].B()));
            }
            var jobs = (await c.QueryAsync<(Guid Id, string Key, DateTime RunAt)>(tx.Cmd("""
                select id, dedupe_key, run_at from core.jobs where kind = 'bpm.sla' and status = 'queued' and dedupe_key is not null
                """, ct: ct))).ToList();
            // the steps that wait, by the stretch each came in (checked at every hour of the build, Check); one written on the
            // real clock lies as much working time after the moment it came in, whenever that is
            var waiting = (await c.QueryAsync<(Guid Id, int? Window, DateTime Created)>(tx.Cmd("""
                select t.id, w.n, t.created_at from bpm.tasks t left join demo_windows w on t.created_at >= w.from_at and t.created_at < w.to_at
                where t.status in ('open', 'waiting')
                """, ct: ct))).ToDictionary(x => x.Id, x => x.Window is { } n ? windows[n] : new Window(x.Created, x.Created, x.Created, null, x.Created));
            // the cases begun in a simulated stretch: their numbers follow the year they now begin in
            var moved = (await c.QueryAsync<Guid>(tx.Cmd("""
                select i.id from bpm.instances i join demo_windows w on i.started_at >= w.from_at and i.started_at < w.to_at
                """, ct: ct))).ToList();

            // every row a simulated stretch wrote takes its time
            foreach (var (table, columns, only) in Columns)
                foreach (var col in columns)
                    await c.ExecuteAsync(tx.Cmd($"""
                        update {table} x set {col} = w.sim from demo_windows w
                        where x.{col} >= w.from_at and x.{col} < w.to_at{(only is null ? "" : " and x." + only)}
                        """, ct: ct));

            // deadlines as far from their steps in working time as the engine set them, and the jobs that watch them
            DateTime Move(Moved m, DateTime at) => m.Business ? cal.AddWorking(m.Sim, cal.Between(m.Real, at)) : m.Sim + (at - m.Real);
            foreach (var t in tasks)
                await c.ExecuteAsync(tx.Cmd("update bpm.tasks set due_at = @due, warn_at = @warn where id = @Id",
                    new { t.Id, due = t.DueAt is { } d ? Move(t, d) : (DateTime?)null, warn = t.WarnAt is { } w ? Move(t, w) : (DateTime?)null }, ct));
            foreach (var i in cases)
                await c.ExecuteAsync(tx.Cmd("update bpm.instances set due_at = @due, warn_at = @warn where id = @Id",
                    new { i.Id, due = i.DueAt is { } d ? Move(i, d) : (DateTime?)null, warn = i.WarnAt is { } w ? Move(i, w) : (DateTime?)null }, ct));
            var byTask = tasks.ToDictionary(t => t.Id);
            var byCase = cases.ToDictionary(i => i.Id);
            foreach (var j in jobs)
            {
                var parts = j.Key.Split(':');
                if (parts.Length < 3 || !Guid.TryParse(parts[2], out var owner)) continue;
                var m = parts[1] switch { "sla" => byTask.GetValueOrDefault(owner), "isla" => byCase.GetValueOrDefault(owner), _ => null };
                if (m is not null)
                    await c.ExecuteAsync(tx.Cmd("update core.jobs set run_at = @runAt where id = @Id", new { j.Id, runAt = Move(m, j.RunAt) }, ct));
            }

            await MoveJsonTimes(c, tx, windows, ct);
            renumbered = await Renumber(c, tx, moved, ctx.Service<FormStore>(), ct);
            // the build's moment as the engine sees it — a test pins the engine's clock, and the sample history lies before
            // that moment, not before the database's — while the stretches' windows end at the database's clock
            var built = ctx.Service<ProcessClock>().UtcNow;
            await Check(c, tx, built > end ? built : end, cal, waiting, ct);
        }, ct);
        ctx.Renumbered(renumbered);
        ctx.Service<ReportCache>().Clear();
    }

    // ------------------------------------------------------------------------------------------ times kept in JSON
    /// <summary>The engine keeps when a step was done in the case's variables (tasks.{step}.at), its tokens' data and a
    /// return's information: round-trip ISO times of a simulated stretch take its time too.</summary>
    private static async Task MoveJsonTimes(NpgsqlConnection c, NpgsqlTransaction tx, List<Window> windows, CancellationToken ct)
    {
        foreach (var (table, column) in new[] { ("bpm.instances", "variables"), ("bpm.tokens", "data"), ("bpm.tasks", "return_info") })
            foreach (var (id, json) in await c.QueryAsync<(Guid, string)>(tx.Cmd(
                         $"select id, {column}::text from {table} where {column}::text ~ '\\d{{4}}-\\d\\d-\\d\\dT\\d\\d:\\d\\d:\\d\\d'", ct: ct)))
            {
                var node = JsonNode.Parse(json);
                if (node is null || !Rewrite(node, windows)) continue;
                await c.ExecuteAsync(tx.Cmd($"update {table} set {column} = @value where id = @id", new { id, value = new Jsonb(node) }, ct));
            }
    }

    private static bool Rewrite(JsonNode node, List<Window> windows)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject o:
                foreach (var key in o.Select(p => p.Key).ToList())
                    if (o[key] is { } child) changed |= Replace(child, v => o[key] = v, windows);
                break;
            case JsonArray a:
                for (var i = 0; i < a.Count; i++)
                    if (a[i] is { } child) { var at = i; changed |= Replace(child, v => a[at] = v, windows); }
                break;
        }
        return changed;
    }

    private static bool Replace(JsonNode child, Action<JsonNode> set, List<Window> windows)
    {
        if (child is JsonObject or JsonArray) return Rewrite(child, windows);
        if (child is not JsonValue v || !v.TryGetValue<string>(out var s) || !RoundTrip().IsMatch(s)
            || !DateTime.TryParseExact(s, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) || at.Kind != DateTimeKind.Utc)
            return false;
        var w = windows.FirstOrDefault(x => at >= x.From && at < x.To);
        if (w is null) return false;
        set(JsonValue.Create(w.Sim.ToString("O", CultureInfo.InvariantCulture)));
        return true;
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z$")]
    private static partial Regex RoundTrip();

    // ------------------------------------------------------------------------------------------ what a presenter sees
    /// <summary>Throws when the times are off: a step done after its deadline, before the one before it or before its case
    /// began; a case started before the previous case of its process; a list's records or a record's history out of order;
    /// an open step's goal or deadline within <see cref="Ahead"/> of the build (<paramref name="end"/>: the later of the
    /// database's clock and the engine's) — or of a build at another hour that would give the stretch it came in
    /// (<paramref name="waiting"/>) the same time (<see cref="AtHand"/>), so a layout that only some hours of the day would show
    /// at hand is refused at every hour.</summary>
    private static async Task Check(NpgsqlConnection c, NpgsqlTransaction tx, DateTime end, CalendarSnapshot cal, Dictionary<Guid, Window> waiting,
        CancellationToken ct)
    {
        var problems = new List<string>();
        async Task Expect(string what, string sql, object? args = null)
        {
            foreach (var row in await c.QueryAsync<string>(tx.Cmd(sql, args, ct)))
                problems.Add($"{what}: {row}");
        }
        await Expect("done after its deadline", """
            select i.number || ' «' || t.name || '»' from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.status = 'completed' and t.due_at is not null and t.completed_at > t.due_at
            """);
        await Expect("open with its goal or deadline at hand", """
            select i.number || ' «' || t.name || '»' from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.status in ('open', 'waiting') and (t.warn_at < @soon or t.due_at < @soon)
            """, new { soon = end + Ahead });
        await Expect("a step before the one before it", """
            select number || ' «' || name || '»' from (
              select i.number, t.name, t.created_at, t.claimed_at, t.completed_at,
                     lag(t.created_at) over (partition by t.instance_id order by t.id) as before, i.started_at
              from bpm.tasks t join bpm.instances i on i.id = t.instance_id) s
            where s.created_at < s.before or s.created_at < s.started_at or s.claimed_at < s.created_at or s.completed_at < coalesce(s.claimed_at, s.created_at)
            """);
        await Expect("an activity before the one before it", """
            select number || ' «' || coalesce(node_name, node_id) || '»' from (
              select i.number, a.node_name, a.node_id, a.started_at, a.ended_at,
                     lag(a.started_at) over (partition by a.instance_id order by a.id) as before
              from bpm.activity_log a join bpm.instances i on i.id = a.instance_id) s
            where s.started_at < s.before or s.ended_at < s.started_at
            """);
        await Expect("a case before the previous case of its process", """
            select number from (
              select i.number, i.started_at, i.ended_at, lag(i.started_at) over (partition by i.process_id order by i.id) as before
              from bpm.instances i) s
            where s.started_at < s.before or s.ended_at < s.started_at
            """);
        await Expect("a record before the previous record of its list", """
            select coalesce(number, id::text) from (
              select r.id, r.number, r.created_at, r.updated_at, lag(r.created_at) over (partition by r.form_id order by r.id) as before
              from forms.records r) s
            where s.created_at < s.before or s.updated_at < s.created_at
            """);
        await Expect("a record's history out of order", """
            select coalesce(r.number, r.id::text) from (
              select h.record_id, h.changed_at, lag(h.changed_at) over (partition by h.record_id order by h.id) as before
              from forms.record_history h) s join forms.records r on r.id = s.record_id
            where s.changed_at < s.before
            """);
        if (waiting.Count > 0)
            foreach (var (id, number, name, warn, due) in await c.QueryAsync<(Guid, string, string, DateTime?, DateTime?)>(tx.Cmd("""
                         select t.id, i.number, t.name, t.warn_at, t.due_at from bpm.tasks t join bpm.instances i on i.id = t.instance_id
                         where t.id = any(@ids) and t.status in ('open', 'waiting') order by i.number, t.id
                         """, new { ids = waiting.Keys.ToArray() }, ct)))
                if (AtHand(cal, waiting[id], warn, due) is { } when)
                    problems.Add($"open with its goal or deadline at hand at some hour of the build: {number} «{name}» ({when})");
        if (problems.Count > 0)
            throw new InvalidOperationException("demo: the sample cases' times are off — " + string.Join("; ", problems.Distinct()));
    }

    /// <summary>
    /// Whether a step that waits since the stretch <paramref name="w"/> would have its goal or deadline within <see cref="Ahead"/>
    /// of some build that gives the stretch the same time — said for the message (which, and from which hour of the build
    /// on), null when no build would. A stretch of <see cref="DemoContext.At"/> or <see cref="DemoContext.OnLastWorkingDay"/>
    /// keeps its time for every build before <see cref="DemoTimeStretch.Latest"/>: the step must be ahead of that moment.
    /// One of <see cref="DemoContext.Ago"/> lies as much working time before the build's working moment
    /// (<see cref="DemoTimeStretch.Anchor"/>) at every hour, so its goal and deadline lie as much working time after it — a
    /// build at the start of a working day sees no more of it, in calendar time, than that.
    /// </summary>
    private static string? AtHand(CalendarSnapshot cal, Window w, DateTime? warn, DateTime? due)
    {
        foreach (var (what, at) in new[] { ("goal", warn), ("deadline", due) })
        {
            if (at is not { } x) continue;
            if (w.Latest is { } latest)
            {
                if (x < latest + Ahead)
                    return $"its {what} {When(x)} is at hand for a build from {When(x - Ahead)} until {When(latest)}, Tehran";
            }
            else if (w.Anchor is { } anchor && cal.Between(anchor, x) is var margin && margin < Ahead)
                return $"its {what} {margin:h\\:mm} of working time after the build's working moment is at hand for a build "
                    + (cal.Continuous ? "at any hour" : $"at {cal.Start:hh\\:mm} of a working day, Tehran");
        }
        return null;
    }

    private static string When(DateTime utc) => TehranClock.Format(utc, "ddd yyyy-MM-dd HH:mm");
}
