using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Modules.Automation.Model;

namespace Raval.Modules.Automation.Services;

/// <summary>The few facts about a rule the outbox, the scheduler and the manual button need to queue a run.</summary>
public sealed record RuleRef(Guid Id, Guid WorkspaceId, Guid? FormId, Guid OwnerId, int RateLimit, DateTime EnabledAt, TriggerDef Def);

/// <summary>A run to create: which rule, which record, which event.</summary>
public sealed record RunRequest(RuleRef Rule, Guid FormId, Guid RecordId, string EventKey, string Trigger, JsonObject Event, Guid? ActorId, int Depth);

/// <summary>
/// Creates auto.runs rows and their automation.run jobs inside the caller's transaction. The unique index on
/// (rule, event, record) makes it idempotent — an event runs a rule once however often the outbox is read — and
/// the limits are applied here: chain depth, runs per record per hour, runs per rule per hour (a skipped row tells
/// people why, once per hour, instead of a flood of them).
/// </summary>
public sealed class RunQueue(JobQueue queue)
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
            if (hour >= s.MaxRunsPerRulePerHour)
            {
                // logged once an hour for the rule, not once per record (a loop through processes makes new records)
                if (await c.ExecuteScalarAsync<bool>(tx.Cmd(
                        "select exists(select 1 from auto.runs where rule_id = @rule and skip_code = 'rule_limit' and created_at > now() - interval '1 hour')",
                        new { rule = r.Rule.Id }, ct))) return null;
                skip = SkipCodes.RuleLimit;
                error = $"این قاعده در یک ساعت گذشته {Fa(s.MaxRunsPerRulePerHour)} بار اجرا شده است؛ تا ساعت بعد اجرا نمی‌شود (احتمال چرخه).";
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
            new EnqueueOptions(Priority: 0, OwnerId: r.Rule.OwnerId, DedupeKey: $"{JobKind}:{r.Rule.Id}:{r.EventKey}:{r.RecordId}", MaxAttempts: 3), tx, ct);
        return new Created(id, true);
    }

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));
}
