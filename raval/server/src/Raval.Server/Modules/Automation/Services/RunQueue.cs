using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Automation.Model;

namespace Raval.Modules.Automation.Services;

/// <summary>The few facts about a rule the outbox, the scheduler and the manual button need to queue a run
/// (<paramref name="WorkspaceArchived"/>: its runs are skipped, <see cref="SkipCodes.WorkspaceArchived"/>).</summary>
public sealed record RuleRef(Guid Id, Guid WorkspaceId, Guid? FormId, Guid OwnerId, int RateLimit, DateTime EnabledAt, TriggerDef Def,
    bool WorkspaceArchived = false);

/// <summary>A run to create: which rule, which record, which event.</summary>
public sealed record RunRequest(RuleRef Rule, Guid FormId, Guid RecordId, string EventKey, string Trigger, JsonObject Event, Guid? ActorId, int Depth);

/// <summary>
/// Creates auto.runs rows and their automation.run jobs inside the caller's transaction. The unique index on
/// (rule, event, record) makes it idempotent — an event runs a rule once however often the outbox is read — and
/// the limits are applied here: chain depth and runs per record per hour skip (a skipped row tells people why, once
/// per hour, instead of a flood of them); runs per rule per hour <b>wait in line</b>: a run over the rule's hourly cap
/// is kept without a job, and <see cref="Release"/> (every dispatcher round) lets the rule's waiting runs through, oldest
/// first, as far as the runs let through in the trailing hour leave room. No hour runs more than the cap, a later event
/// queues behind the ones already waiting (a busy form never loses the records that came after the cap, a loop through
/// processes slows down to the cap), a raised cap counts at once, and the rule's owner is told once an hour.
/// </summary>
public sealed class RunQueue(JobQueue queue, Backlog backlog, Db db, LiveEvents live, ILogger<RunQueue> log)
{
    public const string JobKind = "automation.run";

    /// <summary>Runs let through per dispatcher round at most (the round after goes on at once).</summary>
    public const int ReleaseBatch = 500;

    /// <summary>One rule's line as a transaction sees it: runs let through in the trailing hour, runs waiting.</summary>
    internal sealed class Line
    {
        public long Recent;
        public long Waiting;
        public bool Told;
    }

    /// <summary>Per transaction: each rule's line (read once, then kept up to date).</summary>
    public sealed class Counter
    {
        internal readonly Dictionary<Guid, Line> Lines = [];
    }

    public sealed record Created(Guid RunId, bool Queued);

    public static int Cap(AutomationSettings s) => Math.Max(1, s.MaxRunsPerRulePerHour);

    public async Task<Created?> Create(NpgsqlTransaction tx, RunRequest r, AutomationSettings s, Counter counter, CancellationToken ct)
    {
        var c = tx.Connection!;
        string? skip = null, error = null;
        Line? line = null;
        var wait = false;
        var cap = Cap(s);
        if (r.Rule.WorkspaceArchived)
        {
            // an event read after the archive (a record saved just before it): written down as skipped, as the run of an
            // event queued before it is when it comes up (RuleRunner)
            skip = SkipCodes.WorkspaceArchived;
            error = WorkspaceArchived;
        }
        else if (r.Depth > s.Depth)
        {
            skip = SkipCodes.Depth;
            error = $"زنجیرهٔ قاعده‌ها از {Fa(s.Depth)} مرحله گذشت؛ برای جلوگیری از چرخه اجرا نشد.";
        }
        else
        {
            var perRecord = await c.QueryFirstAsync<(long Runs, bool Logged)>(tx.Cmd("""
                select count(*) filter (where status <> 'skipped'), coalesce(bool_or(skip_code = 'rate_limit'), false)
                from auto.runs where rule_id = @rule and record_id = @record and created_at > now() - interval '1 hour'
                """, new { rule = r.Rule.Id, record = r.RecordId }, ct));
            if (perRecord.Runs >= r.Rule.RateLimit)
            {
                if (perRecord.Logged) return null;
                skip = SkipCodes.RateLimit;
                error = $"سقف {Fa(r.Rule.RateLimit)} اجرا در ساعت برای این رکورد پر شده است.";
            }
            else
            {
                line = await LineOf(tx, r.Rule.Id, counter, ct);
                // over the rule's hourly cap, or runs of it already waiting: this one waits behind them, it is never dropped
                wait = line.Waiting > 0 || line.Recent >= cap;
                if (wait) error = Waiting(cap);
                // the owner's (or the engine lane's) backlog is full: it waits in line the same way (Core/Jobs/Backlog.cs)
                else if ((await backlog.Room(c, tx, Lanes.Engine, r.Rule.OwnerId, 1, ct)).Full is { } full)
                {
                    wait = true;
                    error = WaitingForQueue(full);
                }
            }
        }
        var id = Guid.CreateVersion7();
        var inserted = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("""
            insert into auto.runs (id, rule_id, workspace_id, form_id, record_id, event_key, trigger, event, actor_id, depth, status, skip_code, error,
                                   finished_at, duration_ms, run_at, rule_enabled_at)
            values (@id, @rule, @ws, @form, @record, @key, @trigger, @ev, @actor, @depth,
                    case when @skip::text is null then 'queued' else 'skipped' end, @skip, @error,
                    case when @skip::text is null then null else now() end, case when @skip::text is null then null else 0 end,
                    case when @skip::text is null and not @wait then now() end, @enabledAt)
            on conflict (rule_id, event_key, record_id) do nothing
            returning id
            """, new
        {
            id, rule = r.Rule.Id, ws = r.Rule.WorkspaceId, form = r.FormId, record = r.RecordId, key = r.EventKey, trigger = r.Trigger,
            ev = new Jsonb(r.Event), actor = r.ActorId, depth = r.Depth, skip, error, wait, enabledAt = r.Rule.EnabledAt,
        }, ct));
        if (inserted is null) return null;
        if (skip is not null) return new Created(id, false);
        if (wait)
        {
            line!.Waiting++;
            // the owner hears of the cap when it is reached (not of a run that only queues behind others: just after the
            // cap was raised, say)
            if (!line.Told && line.Recent >= cap)
            {
                await TellOwner(tx, r.Rule, cap, ct);
                line.Told = true;
            }
            return new Created(id, true);
        }
        line!.Recent++;
        await Enqueue(tx, r.Rule.Id, r.Rule.OwnerId, id, r.EventKey, r.RecordId, ct);
        return new Created(id, true);
    }

    private static async Task<Line> LineOf(NpgsqlTransaction tx, Guid rule, Counter counter, CancellationToken ct)
    {
        if (counter.Lines.TryGetValue(rule, out var line)) return line;
        var (recent, waiting) = await tx.Connection!.QueryFirstAsync<(long, long)>(tx.Cmd("""
            select (select count(*) from auto.runs where rule_id = @rule and status <> 'skipped' and run_at > now() - interval '1 hour'),
                   (select count(*) from auto.runs where rule_id = @rule and status = 'queued' and run_at is null)
            """, new { rule }, ct));
        return counter.Lines[rule] = new Line { Recent = recent, Waiting = waiting };
    }

    private Task<Guid> Enqueue(NpgsqlTransaction tx, Guid rule, Guid owner, Guid runId, string eventKey, Guid recordId, CancellationToken ct) =>
        queue.Enqueue(Lanes.Engine, JobKind, new JsonObject { ["runId"] = runId.ToString() },
            new EnqueueOptions(Priority: 0, OwnerId: owner, DedupeKey: $"{JobKind}:{rule}:{eventKey}:{recordId}", MaxAttempts: 3), tx, ct);

    /// <summary>
    /// Lets waiting runs through (every dispatcher round, inside its transaction): each rule's oldest first, as many as the
    /// runs let through in its trailing hour leave room for under the cap as it is now, at most <see cref="ReleaseBatch"/>.
    /// Waiting runs of a rule deleted, switched off, or switched off and on again since they were queued are not run: a
    /// rule never reacts to events from before it was switched on (the outbox does not queue them either). Returns how
    /// many were let through.
    /// </summary>
    public async Task<int> Release(NpgsqlTransaction tx, AutomationSettings s, CancellationToken ct)
    {
        var c = tx.Connection!;
        await c.ExecuteAsync(tx.Cmd("""
            update auto.runs ru set status = 'skipped', skip_code = @code, finished_at = now(), duration_ms = 0,
              error = case when r.deleted_at is null and r.enabled then @reenabled else @off end
            from auto.rules r
            where ru.status = 'queued' and ru.run_at is null and r.id = ru.rule_id
              and (r.deleted_at is not null or not r.enabled or r.enabled_at > ru.rule_enabled_at)
            """, new { code = SkipCodes.Disabled, reenabled = SwitchedOnAgain, off = SwitchedOff }, ct));
        var lines = (await c.QueryAsync<(Guid Rule, Guid Owner, long Recent)>(tx.Cmd("""
            select w.rule_id, r.owner_id,
                   (select count(*) from auto.runs x where x.rule_id = w.rule_id and x.status <> 'skipped' and x.run_at > now() - interval '1 hour')
            from (select distinct rule_id from auto.runs where status = 'queued' and run_at is null) w
            join auto.rules r on r.id = w.rule_id
            """, ct: ct))).ToList();
        var cap = Cap(s);
        var released = 0;
        foreach (var (rule, owner, recent) in lines)
        {
            var room = (int)Math.Min(cap - recent, ReleaseBatch - released);
            if (room <= 0) continue;
            // no further than the owner's backlog has room for: the rest go on waiting, and say why
            var (fits, full) = await backlog.Room(c, tx, Lanes.Engine, owner, room, ct);
            if (fits <= 0)
            {
                var why = WaitingForQueue(full!);
                await c.ExecuteAsync(tx.Cmd("""
                    update auto.runs set error = @why where rule_id = @rule and status = 'queued' and run_at is null and error is distinct from @why
                    """, new { rule, why }, ct));
                continue;
            }
            room = (int)fits;
            var through = await c.QueryAsync<(Guid Id, string EventKey, Guid RecordId)>(tx.Cmd("""
                update auto.runs set run_at = now(), error = null
                where id in (select id from auto.runs where rule_id = @rule and status = 'queued' and run_at is null order by line_seq limit @room)
                returning id, event_key, record_id
                """, new { rule, room }, ct));
            foreach (var x in through)
            {
                await Enqueue(tx, rule, owner, x.Id, x.EventKey, x.RecordId, ct);
                released++;
            }
        }
        if (released > 0) log.LogDebug("automation: {Runs} waiting runs let through", released);
        return released;
    }

    /// <summary>A waiting run's reason (the run log shows it until the run is let through).</summary>
    private static string Waiting(int cap) =>
        $"این قاعده به سقف اجرای ساعتی خود ({Fa(cap)} اجرا در ساعت) رسیده است؛ این اجرا حذف نمی‌شود و به نوبت، پس از اجراهای در نوبتِ پیش از خود، انجام می‌شود (سقف اجرای ساعتی قاعده).";

    /// <summary>A run waiting because its owner's backlog of queued jobs (or the engine lane's) is full.</summary>
    internal static string WaitingForQueue(BacklogFull full) => full.Reason == "owner"
        ? $"{Fa(full.Cap)} کار مالک این قاعده در صف «{Lanes.Persian(full.Lane)}» در انتظار است؛ این اجرا حذف نمی‌شود و وقتی جا باز شود به نوبت انجام می‌شود."
        : $"صف «{Lanes.Persian(full.Lane)}» پر است؛ این اجرا حذف نمی‌شود و وقتی جا باز شود به نوبت انجام می‌شود.";

    /// <summary>Why a run queued before its rule was switched off and on again is not run.</summary>
    public const string SwitchedOnAgain = "قاعده پس از این رویداد خاموش و دوباره روشن شده است؛ قاعده به رویدادهای پیش از روشن شدن دوباره‌اش واکنش نشان نمی‌دهد.";

    /// <summary>Why a run of a rule switched off or deleted is not run.</summary>
    public const string SwitchedOff = "قاعده غیرفعال یا حذف شده است.";

    /// <summary>Why a rule of an archived workspace runs nothing (its runs, and its schedule's occurrences on the rule).</summary>
    public const string WorkspaceArchived = "فضای کاری این قاعده بایگانی شده است؛ تا بازگردانی آن، قاعده اجرا نمی‌شود.";

    public const string RuleLimitNotice = "automation.rule_limit";

    /// <summary>Once an hour per rule: its owner is told that the rule reached its hourly cap and its runs now wait.</summary>
    private async Task TellOwner(NpgsqlTransaction tx, RuleRef rule, int cap, CancellationToken ct)
    {
        var c = tx.Connection!;
        // one notice an hour for the rule (a lock keeps two dispatch rounds from both sending it)
        await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended(@k, 0))", new { k = "auto.rule_limit:" + rule.Id }, ct));
        if (await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                select exists(select 1 from core.notifications where user_id = @owner and kind = @kind and data->>'rule' = @rule and created_at > now() - interval '1 hour')
                """, new { owner = rule.OwnerId, kind = RuleLimitNotice, rule = rule.Id.ToString() }, ct))) return;
        var title = (await c.ExecuteScalarAsync<string?>(tx.Cmd("select name from auto.rules where id = @id", new { id = rule.Id }, ct))) ?? "";
        log.LogWarning("automation rule {Rule} reached {Cap} runs in an hour: further runs wait in line", rule.Id, cap);
        var notifier = new Notifier(db, live, queue);
        await notifier.Add(tx, new NotificationInput(rule.OwnerId, RuleLimitNotice, $"قاعدهٔ «{title}» به سقف اجرای ساعتی رسید",
            $"این قاعده در یک ساعت گذشته {Fa(cap)} بار اجرا شده است؛ اجراهای بعدی حذف نمی‌شوند و به نوبت (هر ساعت تا {Fa(cap)} اجرا) انجام می‌شوند. اگر چرخه‌ای در کار نیست، سقف را در تنظیمات خودکارسازی بالا ببرید تا اجراهای در نوبت بی‌درنگ انجام شوند.",
            $"/automation/rules/{rule.Id}", new { rule = rule.Id.ToString(), cap }), ct);
        db.AfterCommit(() => _ = notifier.Flush());
    }

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
