using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Settings;
using Raval.Modules.Automation.Services;

namespace Raval.Modules.Automation;

/// <summary>
/// «automation.dispatch» (lane engine): reads the outbox and queues runs. It keeps itself alive — every pass ends with
/// Continue (a few seconds when idle, at once while more events wait) — and the recurring registration only revives
/// it if it ever dies, so a rule reacts within seconds without a trigger on the forms module's tables.
/// </summary>
public sealed class DispatchJob(Dispatcher dispatcher, SettingsService settings) : IJobHandler
{
    public const string KindName = "automation.dispatch";
    public string Kind => KindName;
    public string Lane => Lanes.Engine;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var r = await dispatcher.Run(ct);
        var idle = TimeSpan.FromSeconds(Math.Clamp((await settings.Get<AutomationSettings>(ct)).DispatchSeconds, 1, 60));
        return JobOutcome.Continue(r.More ? TimeSpan.Zero : idle);
    }
}

/// <summary>«automation.run» (lane engine): one run of one rule on one record.</summary>
public sealed class RunJob(RuleRunner runner) : IJobHandler
{
    public string Kind => RunQueue.JobKind;
    public string Lane => Lanes.Engine;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        if (!Guid.TryParse(job.Get<string>("runId"), out var runId)) return JobOutcome.Fail("runId is missing");
        return await runner.Run(runId, job.Attempt, job.MaxAttempts, ct);
    }
}

/// <summary>«automation.schedule» (lane engine, every minute): schedule triggers whose time has come.</summary>
public sealed class ScheduleJob(Scheduler scheduler) : IJobHandler
{
    public const string KindName = "automation.schedule";
    public string Kind => KindName;
    public string Lane => Lanes.Engine;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct) =>
        JobOutcome.Done(new System.Text.Json.Nodes.JsonObject { ["runs"] = await scheduler.RunDue(ct) });
}

/// <summary>«automation.cleanup» (lane system, nightly): old runs and outbox bookkeeping.</summary>
public sealed class CleanupJob(Db db, SettingsService settings) : IJobHandler
{
    public const string KindName = "automation.cleanup";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var s = await settings.Get<AutomationSettings>(ct);
        var skipped = await db.Exec("delete from auto.runs where status = 'skipped' and created_at < now() - make_interval(days => @d)",
            new { d = Math.Max(1, s.KeepSkippedRunsDays) }, ct);
        var old = await db.Exec("delete from auto.runs where status in ('ok', 'failed') and created_at < now() - make_interval(days => @d)",
            new { d = Math.Max(7, s.KeepRunsDays) }, ct);
        var produced = await db.Exec("delete from auto.produced p where p.created_at < now() - interval '1 day' and not exists (select 1 from auto.runs r where r.id = p.run_id)", ct: ct);
        var seen = await db.Exec("delete from auto.seen_comments where seen_at < now() - interval '1 day'", ct: ct);
        return JobOutcome.Done(new System.Text.Json.Nodes.JsonObject { ["skipped"] = skipped, ["runs"] = old, ["produced"] = produced, ["seen"] = seen });
    }
}
