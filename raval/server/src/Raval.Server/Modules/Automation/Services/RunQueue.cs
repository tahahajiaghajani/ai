using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Automation.Model;

namespace Raval.Modules.Automation.Services;

/// <summary>The few facts about a rule the outbox, the scheduler and the manual button need to queue a run.</summary>
public sealed record RuleRef(Guid Id, Guid WorkspaceId, Guid? FormId, Guid OwnerId, int RateLimit, DateTime EnabledAt, TriggerDef Def);

/// <summary>A run to create: which rule, which record, which event.</summary>
public sealed record RunRequest(RuleRef Rule, Guid FormId, Guid RecordId, string EventKey, string Trigger, JsonObject Event, Guid? ActorId, int Depth);

/// <summary>
/// Creates auto.runs rows and their automation.run jobs inside the caller's transaction. The unique index on
/// (rule, event, record) makes it idempotent — an event runs a rule once however often the outbox is read — and
/// the limits are applied here: chain depth and runs per record per hour skip (a skipped row tells people why, once
/// per hour, instead of a flood of them); runs per rule per hour <b>defer</b>: a run over the rule's hourly cap is kept
/// and waits until the hours after have room for it (a busy form never loses the records that came after the cap, a
/// loop through processes slows down to the cap), and the rule's owner is told once an hour.
/// </summary>
public sealed class RunQueue(JobQueue queue, Db db, LiveEvents live, ILogger<RunQueue> log)
{
    public const string JobKind = "automation.run";

    /// <summary>Per transaction: runs of each rule in the last hour (counted once, then kept up to date).</summary>
    public sealed class Counter
    {
        internal readonly Dictionary<Guid, long> RuleHour = [];
    }

    public sealed record Created(Guid RunId, bool Queued);

    public async Task<Created?> Create(NpgsqlTransaction tx, RunRequest r, AutomationSettings s, Counter counter, CancellationToken ct)
    {
        var c = tx.Connection!;
        string? skip = null, error = null;
        DateTime? deferTo = null;
        if (r.Depth > s.Depth)
        {
            skip = SkipCodes.Depth;
            error = $"زنجیرهٔ قاعده‌ها از {Fa(s.Depth)} مرحله گذشت؛ برای جلوگیری از چرخه اجرا نشد.";
        }
        else
        {
            if (!counter.RuleHour.TryGetValue(r.Rule.Id, out var hour))
                counter.RuleHour[r.Rule.Id] = hour = await c.ExecuteScalarAsync<long>(tx.Cmd(
                    "select count(*) from auto.runs where rule_id = @rule and created_at > now() - interval '1 hour' and status <> 'skipped'", new { rule = r.Rule.Id }, ct));
            var cap = Math.Max(1, s.MaxRunsPerRulePerHour);
            if (hour >= cap)
            {
                // over the rule's hourly cap: the run waits for an hour with room (the cap's worth of runs per hour after
                // this one), it is never dropped
                var hours = Math.Ceiling((hour - cap + 1) / (double)cap);
                deferTo = DateTime.UtcNow.AddHours(hours);
                error = $"این قاعده در یک ساعت گذشته بیش از {Fa(cap)} بار اجرا شده است؛ این اجرا تا {Jalali.Format(deferTo.Value, true, persianDigits: true)} به تأخیر افتاد (سقف اجرای ساعتی قاعده).";
                await TellOwner(tx, r.Rule, cap, ct);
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
            }
        }
        var id = Guid.CreateVersion7();
        var inserted = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("""
            insert into auto.runs (id, rule_id, workspace_id, form_id, record_id, event_key, trigger, event, actor_id, depth, status, skip_code, error, finished_at, duration_ms)
            values (@id, @rule, @ws, @form, @record, @key, @trigger, @ev, @actor, @depth,
                    case when @skip::text is null then 'queued' else 'skipped' end, @skip, @error,
                    case when @skip::text is null then null else now() end, case when @skip::text is null then null else 0 end)
            on conflict (rule_id, event_key, record_id) do nothing
            returning id
            """, new
        {
            id, rule = r.Rule.Id, ws = r.Rule.WorkspaceId, form = r.FormId, record = r.RecordId, key = r.EventKey, trigger = r.Trigger,
            ev = new Jsonb(r.Event), actor = r.ActorId, depth = r.Depth, skip, error,
        }, ct));
        if (inserted is null) return null;
        if (skip is not null) return new Created(id, false);
        counter.RuleHour[r.Rule.Id] = counter.RuleHour.GetValueOrDefault(r.Rule.Id) + 1;
        await queue.Enqueue(Lanes.Engine, JobKind, new JsonObject { ["runId"] = id.ToString() },
            new EnqueueOptions(Priority: 0, RunAt: deferTo, OwnerId: r.Rule.OwnerId, DedupeKey: $"{JobKind}:{r.Rule.Id}:{r.EventKey}:{r.RecordId}", MaxAttempts: 3), tx, ct);
        return new Created(id, true);
    }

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
        log.LogWarning("automation rule {Rule} reached {Cap} runs in an hour: further runs are deferred", rule.Id, cap);
        var notifier = new Notifier(db, live, queue);
        await notifier.Add(tx, new NotificationInput(rule.OwnerId, RuleLimitNotice, $"قاعدهٔ «{title}» به سقف اجرای ساعتی رسید",
            $"این قاعده در یک ساعت گذشته {Fa(cap)} بار اجرا شده است؛ اجراهای بعدی حذف نمی‌شوند و با تأخیر (هر ساعت تا {Fa(cap)} اجرا) انجام می‌شوند. اگر چرخه‌ای در کار نیست، سقف را در تنظیمات خودکارسازی بالا ببرید.",
            $"/automation/rules/{rule.Id}", new { rule = rule.Id.ToString(), cap }), ct);
        db.AfterCommit(() => _ = notifier.Flush());
    }

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
