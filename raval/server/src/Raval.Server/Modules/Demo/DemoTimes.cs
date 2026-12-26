using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Seed;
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
/// process, a list's records and a record's history in order, no open step's goal or deadline about to pass at this build
/// nor at any other that would lay it out nearer (<see cref="Check"/> says which builds that follows) — and any of it off
/// throws, the transaction undone. The cases' numbers follow the year they now begin in (<see cref="Renumber"/>).
/// Definitions (forms, processes, libraries, reports) keep the moment they were built; what the server does on its own
/// later (indexing, watch digests, job bookkeeping) and the sealed audit trail keep theirs.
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

    /// <summary>
    /// The time a seeding is allowed from its start (<see cref="DemoContext.BuiltAt"/>, which the stretches' times count from)
    /// to its check of the build's own moment, at its end. The check of every other build (<see cref="AtHand"/>) holds a step
    /// that waits to <see cref="Ahead"/> and this — or the seeding's own time, when it took longer — past the start of the build
    /// that would lay it out nearest its goal or deadline, so no build that seeds as quickly ends within the hour of it: what
    /// that check takes the build's own check takes too, and a layout fails at every hour or at none. The demo seeds in
    /// 15–20 s on four cores shared with other work and in 12 s (draining its background work in 7 more) on the Windows
    /// runner of CI: a quarter of an hour leaves a slower server forty-five times that, and costs a layout a quarter of an
    /// hour of the margins its waiting steps keep (docs/spec/DEMO.md §4.7).
    /// </summary>
    internal static readonly TimeSpan Seeding = TimeSpan.FromMinutes(15);

    /// <summary>A simulated stretch's rows (by the database's clock) and their time, and how long a build gives it that time
    /// (<see cref="DemoTimeStretch.Latest"/>, <see cref="DemoTimeStretch.Anchor"/>, <see cref="DemoTimeStretch.Later"/>).</summary>
    private sealed record Window(DateTime From, DateTime To, DateTime Sim, DateTime? Latest, DateTime? Anchor, bool Later);

    /// <summary>A step that waits: the stretch it came in, and whether its goal and deadline count working time (else calendar
    /// time: 24/7).</summary>
    private sealed record Waiting(Window Window, bool Business);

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
                windows.Add(new Window(stretches[i].From, i + 1 < stretches.Count ? stretches[i + 1].From : end, sim, stretches[i].Latest, stretches[i].Anchor,
                    stretches[i].Later));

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
            // the steps that wait, by the stretch each came in (checked against every build, Check); one written on the real
            // clock came in during its build, and lies as far after the moment it came in, whenever that is
            var waiting = (await c.QueryAsync<(Guid Id, int? Window, DateTime Created, bool Business)>(tx.Cmd("""
                select t.id, w.n, t.created_at, coalesce((t.config->>'businessTime')::boolean, true)
                from bpm.tasks t left join demo_windows w on t.created_at >= w.from_at and t.created_at < w.to_at
                where t.status in ('open', 'waiting')
                """, ct: ct))).ToDictionary(x => x.Id,
                x => new Waiting(x.Window is { } n ? windows[n] : new Window(x.Created, x.Created, x.Created, null, x.Created, false), x.Business));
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
            var now = built > end ? built : end;
            // the seeding's own time, from the moment the stretches count from to this check: what Seeding allows, or more
            var seeding = now - ctx.BuiltAt > Seeding ? now - ctx.BuiltAt : Seeding;
            await Check(c, tx, now, seeding, ctx.BuiltAt, cal, waiting, ct);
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
    /// <summary>
    /// Throws when the times are off: a step done after its deadline, before the one before it or before its case began; a
    /// case started before the previous case of its process; a list's records or a record's history out of order; an open
    /// step's goal or deadline within <see cref="Ahead"/> of this build's end (<paramref name="now"/>: the later of the
    /// database's clock and the engine's) — or of another build's, at another hour or on another day, that would lay it out
    /// nearer (<see cref="AtHand"/>, with <paramref name="seeding"/> from that build's start to its end) —, or one that waits
    /// since a day of the sample history (<see cref="DemoContext.At"/>), whose deadline the check does not follow from build
    /// to build. So a layout that some build would show at hand fails every build.
    /// </summary>
    private static async Task Check(NpgsqlConnection c, NpgsqlTransaction tx, DateTime now, TimeSpan seeding, DateTime builtAt, CalendarSnapshot cal,
        Dictionary<Guid, Waiting> waiting, CancellationToken ct)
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
            """, new { soon = now + Ahead });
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
        // the nights between working days of every build, for a deadline in calendar time
        var nights = new Lazy<Nights>(() => new Nights(cal, builtAt));
        if (waiting.Count > 0)
            foreach (var (id, number, name, warn, due) in await c.QueryAsync<(Guid, string, string, DateTime?, DateTime?)>(tx.Cmd("""
                         select t.id, i.number, t.name, t.warn_at, t.due_at from bpm.tasks t join bpm.instances i on i.id = t.instance_id
                         where t.id = any(@ids) and t.status in ('open', 'waiting') order by i.number, t.id
                         """, new { ids = waiting.Keys.ToArray() }, ct)))
            {
                var w = waiting[id].Window;
                if (w.Latest is null && w.Anchor is null && (warn ?? due) is not null)
                    problems.Add($"waiting since a day of the sample history (DemoContext.At), which builds keep a week or weeks as the holidays fall: {number} «{name}»; "
                        + "a step that waits comes in on DemoContext.OnLastWorkingDay or Ago");
                else if (AtHand(cal, nights, waiting[id], warn, due, Ahead + seeding) is { } when)
                    problems.Add($"open with its goal or deadline at hand for some build (within {Ahead:h\\:mm} of its end, at most {seeding:h\\:mm} after it begins): "
                        + $"{number} «{name}» ({when})");
            }
        if (problems.Count > 0)
            throw new InvalidOperationException("demo: the sample cases' times are off — " + string.Join("; ", problems.Distinct()));
    }

    /// <summary>
    /// The builds, if any, that would show the goal or deadline of the step <paramref name="s"/> within
    /// <paramref name="within"/> of their start (<see cref="Ahead"/> and the seeding's time) — said for the message, null when
    /// none would. Each layout is held to the build that lays the step out nearest its goal and deadline:
    /// <list type="bullet">
    /// <item><see cref="DemoContext.OnLastWorkingDay"/> (and <see cref="DemoContext.Later"/> after it, the same day): every build
    /// until <see cref="DemoTimeStretch.Latest"/> takes the step's day. A goal or deadline in working time lies as much working
    /// time past that latest build whatever day the builds take, so at least a night past it once past it at all — 16 hours
    /// with the demo's calendar, more than <paramref name="within"/> —: held to that build, it is held to every one. One in
    /// calendar time (24/7) lies as far after the step whatever day it took, so it is held to the latest build that takes the
    /// day before the longest break between working days (<see cref="Nights"/>).</item>
    /// <item><see cref="DemoContext.Ago"/> (and Later after it), and a step written on the seeding's own clock, which came in
    /// during its build: a goal or deadline in working time lies as much working time after the build's working moment
    /// (<see cref="DemoTimeStretch.Anchor"/>; the moment it came in) at every hour, and so nearest, in calendar time, a build
    /// at the start of a working day, where it lies that much. One in calendar time lies as far from the step at every hour,
    /// which a build lays out as much working time back from its working moment: it is held to the most calendar time that
    /// working time spans, across the longest nights in a row it reaches over: ⌈that working time ÷ a day's hours⌉ of them
    /// after Ago, whose time begins a day's hours rather than ending the day before's, ⌊that working time ÷ a day's hours⌋ + 1
    /// after Later, whose time may end them, and none on the seeding's own clock.</item>
    /// <item><see cref="DemoContext.At"/>: <see cref="Check"/> refuses a step that waits since then with a goal or a deadline,
    /// however far off (one with neither is never at hand).</item>
    /// </list>
    /// What the rules for calendar time know of the breaks between working days is <see cref="Nights"/>': the weekly days off
    /// and this calendar's holidays, and the fixed holidays of every year. A break that other holidays would lengthen — lunar
    /// ones, which nothing seeds and no demo build has, or any this build's calendar lacks — is not followed.
    /// </summary>
    private static string? AtHand(CalendarSnapshot cal, Lazy<Nights> nights, Waiting s, DateTime? warn, DateTime? due, TimeSpan within)
    {
        var w = s.Window;
        foreach (var (what, at) in new[] { ("goal", warn), ("deadline", due) })
        {
            if (at is not { } x) continue;
            if (w.Latest is { } latest)
            {
                // the builds that take the step's day: from the end of its hours (round the clock: the next day) until latest
                var day = Jalali.ToTehran(w.Sim).Date;
                var first = cal.Continuous ? latest.AddDays(-1) : Jalali.FromTehran(day + cal.End);
                if (s.Business || nights.Value.Longest(1) is not { } longest)
                {
                    if (x < latest + within)
                        return $"its {what} {When(x)} is at hand for a build begun from {When(Max(first, x - within))} until {When(latest)}, Tehran";
                }
                else
                {
                    // the same step laid out by the builds that take the day before the longest break: as many days later
                    var before = longest.From.Date;
                    var x2 = Jalali.FromTehran(Jalali.ToTehran(x) + (before - day));
                    var latest2 = Jalali.FromTehran(longest.To.Date + cal.End);
                    if (x2 < latest2 + within)
                        return $"in calendar time, laid out by a build that takes {Day(before)}, the working day before the longest break between working days, "
                            + $"its {what} {When(x2)} is at hand for a build begun from {When(Max(Jalali.FromTehran(longest.From), x2 - within))} until {When(latest2)}, Tehran";
                }
            }
            else if (w.Anchor is { } anchor)
            {
                if (s.Business)
                {
                    var margin = cal.Between(anchor, x);
                    if (margin < within)
                        return $"its {what} {margin:h\\:mm} of working time after {(w.Sim == anchor ? "it came in" : "the build's working moment")} is at hand for a build begun "
                            + (cal.Continuous ? "at any hour" : $"at {cal.Start:hh\\:mm} of a working day, Tehran");
                }
                else
                {
                    // the working time it came in before the build's working moment (none on the seeding's own clock), and the
                    // nights in a row that much working time back reaches over: the most calendar time it spans before a build.
                    // Ago's time begins a day's hours rather than ending the day before's; Later's may end them, a night earlier
                    var back = cal.Between(w.Sim, anchor);
                    var hours = cal.End - cal.Start;
                    var count = cal.Continuous ? 0
                        : w.Later ? (int)(back / hours) + 1
                        : back <= TimeSpan.Zero ? 0 : (int)Math.Ceiling(back / hours);
                    var across = count > 0 ? nights.Value.Longest(count) : null;
                    var span = back + (across?.Length ?? TimeSpan.Zero);
                    if (x - w.Sim - span < within)
                        return $"its {what} {Span(x - w.Sim)} after it came in, in calendar time, is at hand for "
                            + (across is { } a ? $"a build begun at {When(Jalali.FromTehran(a.To))}, Tehran, which lays it out {Span(span)} before"
                                : back > TimeSpan.Zero ? $"a build at any hour, which lays it out {Span(span)} before" : "the build it came in");
                }
            }
        }
        return null;
    }

    // ------------------------------------------------------------------------------------------ the nights between working days
    /// <summary>
    /// The nights between working days a build may meet — from the end of one working day's hours to the start of the next
    /// one's, the days off between them included —: by the weekly days off and hours of this build's calendar, its holidays,
    /// and the fixed holidays of every year (<see cref="Seeder.FixedHolidaysOf"/>), which the server's start-up and the demo's
    /// seeding give every build's calendar for its year and the years beside it — so a break of a later year counts though
    /// this calendar does not know it yet. Over the 231 years from the year before the build: in 7 × 33 years (84 371 days,
    /// whole weeks) the 33-year arithmetic brings every date back to its weekday and its year's leap, so every break the
    /// fixed holidays make is among them. None round the clock.
    /// </summary>
    private sealed class Nights
    {
        private const int Years = 231;
        private readonly List<(DateTime End, DateTime Start)> _nights = []; // Tehran's wall clock, in order

        public Nights(CalendarSnapshot cal, DateTime built)
        {
            if (cal.Continuous) return;
            var (year, _, _) = Jalali.Parts(built);
            var holidays = new HashSet<DateOnly>(cal.Holidays);
            for (var y = year - 1; y <= year + Years; y++)
                foreach (var (day, _) in Seeder.FixedHolidaysOf(y)) holidays.Add(day);
            var every = new CalendarSnapshot { WorkDays = cal.WorkDays, Start = cal.Start, End = cal.End, Holidays = holidays };
            DateTime? before = null;
            for (DateTime d = Jalali.ToGregorian(year - 1, 1, 1), last = Jalali.ToGregorian(year + Years, 1, 1); d < last; d = d.AddDays(1))
            {
                if (!every.IsWorkingDay(d)) continue;
                if (before is { } b) _nights.Add((b + cal.End, d + cal.Start));
                before = d;
            }
        }

        /// <summary>The <paramref name="count"/> nights in a row that are longest together, the first such: from the end of the
        /// hours before the first of them to the start of the hours after the last (Tehran's wall clock), and their length
        /// (the working days between them aside); null for none.</summary>
        public (DateTime From, DateTime To, TimeSpan Length)? Longest(int count)
        {
            if (count < 1 || _nights.Count < count) return null;
            TimeSpan Night(int i) => _nights[i].Start - _nights[i].End;
            var sum = TimeSpan.Zero;
            for (var i = 0; i < count; i++) sum += Night(i);
            var (best, at) = (sum, 0);
            for (var i = count; i < _nights.Count; i++)
            {
                sum += Night(i) - Night(i - count);
                if (sum > best) (best, at) = (sum, i - count + 1);
            }
            return (_nights[at].End, _nights[at + count - 1].Start, best);
        }
    }

    private static DateTime Max(DateTime a, DateTime b) => a > b ? a : b;

    /// <summary>A length of time: days, hours and minutes.</summary>
    private static string Span(TimeSpan t) => t.Days > 0 ? $"{t.Days} d {t:hh\\:mm}" : $"{t:h\\:mm}";

    /// <summary>A day of Tehran's wall clock.</summary>
    private static string Day(DateTime local) => local.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static string When(DateTime utc) => TehranClock.Format(utc, "ddd yyyy-MM-dd HH:mm");
}
