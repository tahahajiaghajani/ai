using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Storage;

namespace Raval.Modules.Bpm.Engine;

/// <summary>Timer events, boundary timers and event-gateway timers (lane engine).</summary>
public sealed class TimerJob(ProcessEngine engine) : IJobHandler
{
    public string Kind => "bpm.timer";
    public string Lane => Lanes.Engine;
    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        await engine.FireTimer(job.Payload["timerId"].G() ?? Guid.Empty, ct);
        return JobOutcome.Done();
    }
}

/// <summary>Asynchronous continuation (asyncBefore).</summary>
public sealed class AsyncContinuationJob(ProcessEngine engine) : IJobHandler
{
    public string Kind => "bpm.async";
    public string Lane => Lanes.Engine;
    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        await engine.ContinueAsync(job.Payload["instanceId"].G() ?? Guid.Empty, job.Payload["tokenId"].G() ?? Guid.Empty, ct);
        return JobOutcome.Done();
    }
}

/// <summary>Service task calls (connectors), retried with backoff, then an incident.</summary>
public sealed class ServiceTaskJob(ProcessEngine engine) : IJobHandler
{
    public string Kind => "bpm.service";
    public string Lane => Lanes.Engine;
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct) =>
        engine.RunService(job.Payload["instanceId"].G() ?? Guid.Empty, job.Payload["tokenId"].G() ?? Guid.Empty, job.Id, job.Attempt, job.MaxAttempts, ct);
}

/// <summary>
/// AI tasks (service tasks with the "ai" connector) in the AI lane: the call waits for the model in the AI queue, behind
/// people at the assistant and not at all under memory pressure, and must never hold one of the engine lane's few
/// workers meanwhile (timers, SLA, continuations and automations would stop). The AI lane yields to memory pressure.
/// </summary>
public sealed class AiServiceTaskJob(ProcessEngine engine) : IJobHandler
{
    public const string KindName = "bpm.service.ai";
    public string Kind => KindName;
    public string Lane => Lanes.Ai;
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct) =>
        engine.RunService(job.Payload["instanceId"].G() ?? Guid.Empty, job.Payload["tokenId"].G() ?? Guid.Empty, job.Id, job.Attempt, job.MaxAttempts, ct);
}

/// <summary>Messages thrown by processes (intermediate/end message events, send tasks).</summary>
public sealed class MessageJob(ProcessEngine engine) : IJobHandler
{
    public string Kind => "bpm.message";
    public string Lane => Lanes.Engine;
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct) => engine.DeliverMessageJob(job.Payload, job.Attempt, ct);
}

/// <summary>Signals thrown by processes.</summary>
public sealed class SignalJob(ProcessEngine engine) : IJobHandler
{
    public string Kind => "bpm.signal";
    public string Lane => Lanes.Engine;
    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var n = await engine.BroadcastSignal(UserContext.System(), job.Payload["name"].S() ?? "", job.Payload["variables"] as JsonObject, ct);
        return JobOutcome.Done(new JsonObject { ["delivered"] = n });
    }
}

/// <summary>SLA warnings and breaches, reminders and escalations of tasks and cases.</summary>
public sealed class SlaJob(ProcessEngine engine) : IJobHandler
{
    public string Kind => "bpm.sla";
    public string Lane => Lanes.Engine;
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct) => engine.SlaJob(job.Payload, ct);
}

/// <summary>Timer start events of published processes.</summary>
public sealed class TimerStartJob(ProcessEngine engine) : IJobHandler
{
    public string Kind => "bpm.timer.start";
    public string Lane => Lanes.Engine;
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct) => engine.TimerStartJob(job.Id, job.Payload, ct);
}

/// <summary>Files attached to a case: readable by everyone who may see the case.</summary>
public sealed class ProcessBlobAccess(Db db, ProcessEngine engine) : IBlobAccess
{
    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct)
    {
        if (who.User is null) return false;
        var instances = await db.Query<Guid>("select distinct instance_id from bpm.attachments where blob_id = @blobId and deleted_at is null limit 20", new { blobId }, ct);
        foreach (var id in instances)
        {
            var row = await db.One<InstanceRow>($"select {InstanceRow.Columns} from bpm.instances where id = @id", new { id }, ct);
            var p = row is null ? null : await db.One<ProcessRow>($"select {ProcessRow.Columns} from bpm.processes where id = @pid", new { pid = row.ProcessId }, ct);
            if (row is not null && p is not null && await engine.CanContribute(who, row, p, ct)) return true;
        }
        return false;
    }
}
