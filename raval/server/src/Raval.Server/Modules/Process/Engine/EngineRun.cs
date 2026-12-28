using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Dmn;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Workspaces;
using NT = Raval.Modules.Bpm.Model.NodeTypes;

namespace Raval.Modules.Bpm.Engine;

/// <summary>An instance loaded and locked for one engine transaction.</summary>
public sealed class InstanceState
{
    public required InstanceRow Row { get; init; }
    public required ProcessModel Model { get; set; }
    public required ProcessRow Process { get; init; }
    public Dictionary<Guid, TokenRow> Tokens { get; } = [];
    public bool Dirty { get; set; }
    public JsonObject Vars => Row.Variables;
    public IEnumerable<TokenRow> LiveIn(Guid? scope) => Tokens.Values.Where(t => t.Live && t.ParentId == scope);
}

/// <summary>
/// One engine transaction: instances of one call-activity tree are locked (root row FOR UPDATE), tokens move
/// through an agenda of small steps until every token waits (task, timer, message, call, join, incident) or
/// ends, then all changes are written in the same transaction as the person's action. A failing step turns
/// its token into an incident instead of failing the person's action.
/// </summary>
public sealed partial class EngineRun
{
    private readonly ProcessEngine _e;
    private readonly Dictionary<Guid, InstanceState> _instances = [];
    private readonly Queue<Func<Task>> _agenda = new();
    private int _steps;
    private ConditionContext? _condCtx;

    public NpgsqlConnection C { get; }
    public NpgsqlTransaction Tx { get; }
    public UserContext Who { get; }
    public DateTime Now { get; }
    public CancellationToken Ct { get; }
    /// <summary>People whose kartable changed, each with the cases and tasks that changed for them (live push after commit;
    /// open task and case pages refresh only for what the push names). One run can span cases with different people — a
    /// call activity opens the child case in the parent's step — and a person hears only of their own.</summary>
    public Dictionary<Guid, Raval.Core.Realtime.KartableChange> Affected { get; } = [];
    public List<Guid> CreatedTasks { get; } = [];
    public IReadOnlyCollection<InstanceState> Instances => _instances.Values;

    /// <summary>Records that <paramref name="user"/>'s kartable changed: the case and (when one) the task of theirs.</summary>
    public void Affect(Guid user, Guid instanceId, Guid? taskId = null)
    {
        if (!Affected.TryGetValue(user, out var change)) Affected[user] = change = new Raval.Core.Realtime.KartableChange();
        change.Instances.Add(instanceId);
        if (taskId is { } t) change.Tasks.Add(t);
    }

    internal EngineRun(ProcessEngine engine, NpgsqlTransaction tx, UserContext who, DateTime now, CancellationToken ct)
    {
        _e = engine;
        Tx = tx;
        C = tx.Connection!;
        Who = who;
        Now = now;
        Ct = ct;
    }

    private Guid? ActorId => Who.User?.Id;

    // ====================================================================================== loading
    public async Task<InstanceState> Load(Guid instanceId)
    {
        if (_instances.TryGetValue(instanceId, out var s)) return s;
        var row = await C.QueryFirstOrDefaultAsync<InstanceRow>(Tx.Cmd($"select {InstanceRow.Columns} from bpm.instances where id = @instanceId", new { instanceId }, Ct))
            ?? throw ApiException.NotFound("پرونده پیدا نشد.");
        var process = await C.QueryFirstAsync<ProcessRow>(Tx.Cmd($"select {ProcessRow.Columns} from bpm.processes where id = @id", new { id = row.ProcessId }, Ct));
        var model = await _e.Models.Get(row.VersionId, Tx, Ct);
        var state = new InstanceState { Row = row, Model = model, Process = process };
        foreach (var t in await C.QueryAsync<TokenRow>(Tx.Cmd($"select {TokenRow.Columns} from bpm.tokens where instance_id = @instanceId and status in ('active', 'waiting')", new { instanceId }, Ct)))
            state.Tokens[t.Id] = t;
        _instances[instanceId] = state;
        return state;
    }

    public TokenRow NewToken(InstanceState inst, string nodeId, Guid? parent)
    {
        var t = new TokenRow { Id = Uuid7.New(), InstanceId = inst.Row.Id, NodeId = nodeId, Status = "active", ParentId = parent, IsNew = true, CreatedAt = Now };
        inst.Tokens[t.Id] = t;
        return t;
    }

    private static void MoveTo(TokenRow t, string nodeId, string? via)
    {
        t.NodeId = nodeId;
        t.ForkKey = via;
        t.Status = "active";
        t.WaitKind = null;
        t.ActivityId = null;
        t.Data = null;
        t.Dirty = true;
    }

    private static void Consume(TokenRow t)
    {
        t.Status = "done";
        t.WaitKind = null;
        t.Dirty = true;
    }

    // ====================================================================================== agenda
    private void Schedule(Func<Task> step) => _agenda.Enqueue(step);

    private void Step(InstanceState inst, TokenRow t, string phase, Func<Task> body) => Schedule(async () =>
    {
        if (!t.Live || inst.Row.Ended) return;
        try { await body(); }
        catch (Exception ex) when (ex is EngineFault or ApiException { Status: < 500 })
        {
            await Incident(inst, t, ex, phase);
        }
    });

    /// <summary>Executes the node the token stands on.</summary>
    public void Enter(InstanceState inst, TokenRow t) => Step(inst, t, "enter", () => DoEnter(inst, t));

    /// <summary>Completes the node the token stands on and follows its outgoing flows.</summary>
    public void Leave(InstanceState inst, TokenRow t) => Step(inst, t, "leave", () => DoLeave(inst, t));

    /// <summary>Runs the agenda to the next wait states, settles inclusive joins, writes everything.</summary>
    public async Task Run()
    {
        var max = Math.Max(100, (await _e.Settings.Get<ProcessSettings>(Ct)).MaxStepsPerTransaction);
        while (true)
        {
            while (_agenda.TryDequeue(out var step))
            {
                if (++_steps > max) throw new ApiException(422, "engine_loop", "فرایند بدون رسیدن به یک مرحلهٔ انتظار در حلقه افتاد؛ مدل فرایند را بررسی کنید.");
                await step();
            }
            if (!await SettleInclusiveJoins()) break;
        }
        await Flush();
    }

    // ====================================================================================== enter / leave
    private async Task DoEnter(InstanceState inst, TokenRow t)
    {
        var node = inst.Model.Node(t.NodeId);
        var miBody = node.MultiInstance is not null && node.IsActivity && !t.IsMiChild;
        t.Status = "active";
        t.WaitKind = null;
        t.Dirty = true;
        if (t.ActivityId is null && !miBody) t.ActivityId = await LogStart(inst, t, node);
        if (node.AsyncBefore && !t.D["async"].B())
        {
            t.D["async"] = true;
            await Wait(inst, t, "async");
            await _e.Enqueue(Tx, "bpm.async", new { instanceId = inst.Row.Id, tokenId = t.Id }, Now, null, Ct);
            return;
        }
        if (miBody) { await StartMultiInstance(inst, t, node); return; }
        switch (node.Type)
        {
            case NT.StartEvent:
            case NT.BoundaryEvent:
            case NT.Task:
                Leave(inst, t);
                break;
            case NT.EndEvent:
                await EndEventNode(inst, t, node);
                break;
            case NT.ManualTask:
                if (node.Obj("assignment") is not null || node.Lane is not null && inst.Model.Lanes.GetValueOrDefault(node.Lane)?.Config["assignment"] is JsonObject)
                    await CreateUserTask(inst, t, node);
                else Leave(inst, t);
                break;
            case NT.UserTask:
                await CreateUserTask(inst, t, node);
                break;
            case NT.ServiceTask:
            case NT.SendTask:
                await ServiceTaskNode(inst, t, node);
                break;
            case NT.ScriptTask:
                ScriptTaskNode(inst, t, node);
                break;
            case NT.BusinessRuleTask:
                await BusinessRule(inst, t, node);
                break;
            case NT.ReceiveTask:
                await Wait(inst, t, "message");
                await Subscribe(inst, t, node.Id, "message", node.MessageName ?? throw new EngineFault($"«{node.DisplayName}» نام پیام ندارد."), CorrelationKey(inst, t, node));
                break;
            case NT.SubProcess:
            {
                var start = inst.Model.NoneStarts(node.Id).FirstOrDefault() ?? throw new EngineFault($"زیرفرایند «{node.DisplayName}» رویداد شروع ندارد.");
                await Wait(inst, t, "scope");
                Enter(inst, NewToken(inst, start.Id, t.Id));
                break;
            }
            case NT.CallActivity:
                await EnterCallActivity(inst, t, node);
                break;
            case NT.ExclusiveGateway:
                await Exclusive(inst, t, node);
                break;
            case NT.ParallelGateway:
                await Parallel(inst, t, node);
                break;
            case NT.InclusiveGateway:
                await Inclusive(inst, t, node);
                break;
            case NT.EventBasedGateway:
                await EventGateway(inst, t, node);
                break;
            case NT.IntermediateCatchEvent:
                await CatchEvent(inst, t, node);
                break;
            case NT.IntermediateThrowEvent:
                await ThrowEvent(inst, t, node);
                break;
            default:
                throw new EngineFault($"عنصر «{node.DisplayName}» قابل اجرا نیست.");
        }
    }

    private async Task DoLeave(InstanceState inst, TokenRow t)
    {
        var node = inst.Model.Node(t.NodeId);
        var flows = t.IsMiChild ? null : await SelectFlows(inst, t, node);
        await ClearWaits(t);
        await LogEnd(t, t.D["outcome"].S(), t.D["by"].G());
        if (t.IsMiChild) { await MiChildCompleted(inst, t); return; }
        if (flows!.Count == 0)
        {
            Consume(t);
            await CheckScope(inst, t.ParentId, null);
            return;
        }
        Take(inst, t, flows);
    }

    /// <summary>Outgoing flows of a non-gateway node: unconditional and true conditional ones; the default when none.</summary>
    private async Task<List<SequenceFlow>> SelectFlows(InstanceState inst, TokenRow t, FlowNode node)
    {
        var outs = node.Outgoing.Select(inst.Model.Flow).ToList();
        if (outs.Count <= 1) return outs;
        var chosen = new List<SequenceFlow>();
        foreach (var f in outs)
        {
            if (f.Id == node.DefaultFlow) continue;
            if (!f.HasCondition || await FlowTrue(inst, t, f)) chosen.Add(f);
        }
        if (chosen.Count == 0 && node.DefaultFlow is { } d) chosen.Add(inst.Model.Flow(d));
        if (chosen.Count == 0) throw new EngineFault($"هیچ‌یک از شرط‌های خروجی «{node.DisplayName}» برقرار نبود.", "condition");
        return chosen;
    }

    private void Take(InstanceState inst, TokenRow t, IReadOnlyList<SequenceFlow> flows)
    {
        for (var i = 0; i < flows.Count; i++)
        {
            var token = i == 0 ? t : NewToken(inst, flows[i].Target, t.ParentId);
            MoveTo(token, flows[i].Target, flows[i].Id);
            Enter(inst, token);
        }
    }

    /// <summary>Puts a token in a wait state; activities arm their boundary events when they start waiting.</summary>
    private async Task Wait(InstanceState inst, TokenRow t, string kind)
    {
        t.Status = "waiting";
        t.WaitKind = kind;
        t.Dirty = true;
        var node = inst.Model.Node(t.NodeId);
        if (node.IsActivity && !t.IsMiChild && kind is "task" or "service" or "message" or "scope" or "mi" or "call" && !t.D["armed"].B())
        {
            // armed only when every boundary is: a failure (an incident) leaves nothing half-armed, and the retry arms them all
            try { await ArmBoundaries(inst, t, node); }
            catch
            {
                await ClearWaits(t);
                throw;
            }
            t.D["armed"] = true;
        }
    }

    // ====================================================================================== scopes
    private async Task CheckScope(InstanceState inst, Guid? scope, FlowNode? endNode)
    {
        if (inst.Row.Ended || inst.LiveIn(scope).Any()) return;
        if (scope is null)
        {
            await CompleteInstance(inst, endNode?.Name);
            return;
        }
        if (!inst.Tokens.TryGetValue(scope.Value, out var s) || !s.Live || s.WaitKind != "scope") return;
        s.Status = "active";
        s.WaitKind = null;
        s.Dirty = true;
        Leave(inst, s);
    }

    private async Task EndEventNode(InstanceState inst, TokenRow t, FlowNode node)
    {
        switch (node.Event?.Kind)
        {
            case EventKinds.Error:
                await LogEnd(t, "error");
                await ThrowError(inst, t, node.Event.ErrorCode ?? "ERROR", node.Event.ErrorName ?? node.Name, fromEndEvent: true);
                return;
            case EventKinds.Terminate:
                await LogEnd(t);
                Consume(t);
                foreach (var x in inst.LiveIn(t.ParentId).ToList()) await CancelToken(inst, x, "پایان قطعی");
                await CheckScope(inst, t.ParentId, node);
                return;
            case EventKinds.Message:
                await SendMessage(inst, t, node, node.Event.MessageName!);
                break;
            case EventKinds.Signal:
                await SendSignal(inst, t, node, node.Event.SignalName!);
                break;
        }
        await LogEnd(t);
        Consume(t);
        await CheckScope(inst, t.ParentId, node);
    }

    private async Task CompleteInstance(InstanceState inst, string? reason)
    {
        if (inst.Row.Ended) return;
        // a called instance's outputs are computed before it is marked completed: a failing mapping leaves the child
        // open with an incident at its end (fix the variables, retry), not a completed child and a parent waiting forever
        InstanceState? parent = null;
        TokenRow? callToken = null;
        JsonObject? outputs = null;
        if (inst.Row.ParentInstanceId is { } pid && inst.Row.ParentTokenId is { } ptid)
        {
            parent = await Load(pid);
            if (parent.Tokens.TryGetValue(ptid, out var pt) && pt.Live && pt.WaitKind == "call")
            {
                callToken = pt;
                outputs = Outputs(inst, parent.Model.Node(pt.NodeId));
            }
        }
        inst.Row.Status = "completed";
        inst.Row.EndedAt = Now;
        inst.Row.EndReason = reason;
        inst.Dirty = true;
        await ProcessEngine.CancelJobs(Tx, $"bpm:isla:{inst.Row.Id}:%", Ct);
        await EndIncidents(inst);
        if (parent is not null)
        {
            if (callToken is not null)
            {
                Merge(parent, outputs);
                callToken.Status = "active";
                callToken.WaitKind = null;
                callToken.Dirty = true;
                Leave(parent, callToken);
            }
            return;
        }
        if (inst.Row.InitiatorId is { } init)
            await Notify(init, "process.completed", $"{ProcessText.Case(inst.Row.Number)} به پایان رسید", Join(inst.Process.Name, reason), $"/instances/{inst.Row.Id}", inst.Row.Id);
    }

    /// <summary>Ends an instance whose error nobody caught (and the call activities above it).</summary>
    private async Task FailInstance(InstanceState inst, string reason)
    {
        if (inst.Row.Ended) return;
        foreach (var x in inst.LiveIn(null).ToList()) await CancelToken(inst, x, "خطا");
        inst.Row.Status = "failed";
        inst.Row.EndedAt = Now;
        inst.Row.EndReason = reason;
        inst.Dirty = true;
        await ProcessEngine.CancelJobs(Tx, $"bpm:isla:{inst.Row.Id}:%", Ct);
        await EndIncidents(inst);
        if (inst.Row.InitiatorId is { } init && inst.Row.ParentInstanceId is null)
            await Notify(init, "process.failed", $"{ProcessText.Case(inst.Row.Number)} با خطا پایان یافت", Join(inst.Process.Name, reason), $"/instances/{inst.Row.Id}", inst.Row.Id);
    }

    /// <summary>Cancels an instance and everything under it (tasks, timers, called instances).</summary>
    public async Task CancelInstance(InstanceState inst, string reason, string status = "cancelled", Closing? closing = null)
    {
        if (inst.Row.Ended) return;
        foreach (var x in inst.LiveIn(null).ToList()) await CancelToken(inst, x, reason, closing);
        inst.Row.Status = status;
        inst.Row.EndedAt = Now;
        inst.Row.EndReason = reason;
        inst.Dirty = true;
        await ProcessEngine.CancelJobs(Tx, $"bpm:isla:{inst.Row.Id}:%", Ct);
        await EndIncidents(inst);
    }

    /// <summary>
    /// A case that ends — completed, failed or cancelled — keeps no unresolved incident: nothing of it runs again, so none
    /// could be retried, and its monitors would see it marked and listed among the open errors for good. Its tokens'
    /// incidents end with them; this ends those that stop no token (<see cref="RaiseCaseIncident"/>, an event's start without
    /// its own deadline).
    /// </summary>
    private Task EndIncidents(InstanceState inst) =>
        C.ExecuteAsync(Tx.Cmd("update bpm.incidents set resolved_at = @now where instance_id = @id and resolved_at is null", new { id = inst.Row.Id, now = Now }, Ct));

    /// <summary>
    /// The incidents a step raised without stopping its token (<see cref="RaiseCaseIncident"/>: its escalation had nobody left
    /// to reach) are over once the step is — done, returned or cancelled, also while the case goes on: its monitors are not
    /// left the problem of a step that is no more. Only a step an escalation has reached can have one
    /// (<see cref="TaskRow.EscalationLevel"/>, which the escalation raises before the incident).
    /// </summary>
    internal async Task EndStepIncidents(Guid instanceId, IEnumerable<TaskRow> tasks)
    {
        var ids = tasks.Where(t => t.EscalationLevel > 0).Select(t => t.Id.ToString()).ToArray();
        if (ids.Length == 0) return;
        await C.ExecuteAsync(Tx.Cmd("""
            update bpm.incidents set resolved_at = @now
            where instance_id = @instanceId and token_id is null and resolved_at is null and details->>'taskId' = any(@ids)
            """, new { instanceId, ids, now = Now }, Ct));
    }

    /// <summary>Cancels a token, its children, its tasks, timers, subscriptions and called instance (<paramref name="closing"/>:
    /// a boundary timer closes them, <see cref="Closing"/>).</summary>
    public async Task CancelToken(InstanceState inst, TokenRow t, string reason, Closing? closing = null)
    {
        if (!t.Live) return;
        foreach (var child in inst.Tokens.Values.Where(x => x.Live && x.ParentId == t.Id).ToList()) await CancelToken(inst, child, reason, closing);
        if (t.WaitKind is "task" or "rework" || t.WaitKind == "incident") await CancelTasksOf(inst, t, reason, closing);
        if (t.CallInstanceId is { } ci && t.WaitKind is "call" or "incident")
        {
            var called = await Load(ci);
            await CancelInstance(called, reason, closing: closing);
        }
        await ClearWaits(t);
        await LogEnd(t, "cancelled");
        await C.ExecuteAsync(Tx.Cmd("update bpm.incidents set resolved_at = @now where token_id = @id and resolved_at is null", new { id = t.Id, now = Now }, Ct));
        t.Status = "cancelled";
        t.WaitKind = null;
        t.Dirty = true;
    }

    // ====================================================================================== gateways
    private async Task Exclusive(InstanceState inst, TokenRow t, FlowNode node)
    {
        var outs = node.Outgoing.Select(inst.Model.Flow).ToList();
        SequenceFlow? chosen = outs.Count == 1 ? outs[0] : null;
        if (chosen is null)
        {
            foreach (var f in outs)
            {
                if (f.Id == node.DefaultFlow) continue;
                if (!f.HasCondition || await FlowTrue(inst, t, f)) { chosen = f; break; }
            }
            chosen ??= node.DefaultFlow is { } d ? inst.Model.Flow(d) : null;
        }
        if (chosen is null) throw new EngineFault($"هیچ‌یک از شرط‌های «{node.DisplayName}» برقرار نبود و مسیر پیش‌فرض ندارد.", "condition");
        await LogEnd(t, chosen.Name ?? chosen.Id);
        Take(inst, t, [chosen]);
    }

    private async Task Parallel(InstanceState inst, TokenRow t, FlowNode node)
    {
        if (node.Incoming.Count > 1)
        {
            await Wait(inst, t, "join");
            var waiting = inst.LiveIn(t.ParentId).Where(x => x.WaitKind == "join" && x.NodeId == node.Id).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToList();
            var picked = new List<TokenRow>();
            foreach (var flow in node.Incoming)
            {
                var tok = waiting.FirstOrDefault(x => x.ForkKey == flow);
                if (tok is null) return; // a branch is still running
                picked.Add(tok);
            }
            foreach (var x in picked)
            {
                await LogEnd(x);
                Consume(x);
            }
            var joined = NewToken(inst, node.Id, t.ParentId);
            Take(inst, joined, node.Outgoing.Select(inst.Model.Flow).ToList());
            return;
        }
        await LogEnd(t);
        Take(inst, t, node.Outgoing.Select(inst.Model.Flow).ToList());
    }

    private async Task Inclusive(InstanceState inst, TokenRow t, FlowNode node)
    {
        if (node.Incoming.Count > 1)
        {
            await Wait(inst, t, "join");
            if (InclusiveReady(inst, node, t.ParentId)) await FireInclusive(inst, node, t.ParentId);
            return;
        }
        await InclusiveSplit(inst, t, node);
    }

    /// <summary>An inclusive join fires when no other token of its scope can still reach it.</summary>
    private static bool InclusiveReady(InstanceState inst, FlowNode node, Guid? scope)
    {
        foreach (var x in inst.LiveIn(scope))
        {
            if (x.NodeId == node.Id && x.WaitKind == "join") continue;
            if (x.NodeId == node.Id || inst.Model.CanReach(x.NodeId, node.Id)) return false;
        }
        return true;
    }

    private async Task FireInclusive(InstanceState inst, FlowNode node, Guid? scope)
    {
        var waiting = inst.LiveIn(scope).Where(x => x.WaitKind == "join" && x.NodeId == node.Id).ToList();
        if (waiting.Count == 0) return;
        // decide the outgoing paths before anything changes (a failing condition leaves the join waiting as an incident)
        var chosen = await InclusiveFlows(inst, waiting[0], node);
        foreach (var x in waiting)
        {
            await LogEnd(x, string.Join("، ", chosen.Select(f => f.Name ?? f.Id)));
            Consume(x);
        }
        Take(inst, NewToken(inst, node.Id, scope), chosen);
    }

    private async Task InclusiveSplit(InstanceState inst, TokenRow t, FlowNode node)
    {
        var chosen = await InclusiveFlows(inst, t, node);
        await LogEnd(t, string.Join("، ", chosen.Select(f => f.Name ?? f.Id)));
        Take(inst, t, chosen);
    }

    private async Task<List<SequenceFlow>> InclusiveFlows(InstanceState inst, TokenRow t, FlowNode node)
    {
        var outs = node.Outgoing.Select(inst.Model.Flow).ToList();
        var chosen = new List<SequenceFlow>();
        if (outs.Count == 1) chosen.Add(outs[0]);
        else
        {
            foreach (var f in outs)
            {
                if (f.Id == node.DefaultFlow) continue;
                if (!f.HasCondition || await FlowTrue(inst, t, f)) chosen.Add(f);
            }
            if (chosen.Count == 0 && node.DefaultFlow is { } d) chosen.Add(inst.Model.Flow(d));
        }
        if (chosen.Count == 0) throw new EngineFault($"هیچ‌یک از شرط‌های «{node.DisplayName}» برقرار نبود و مسیر پیش‌فرض ندارد.", "condition");
        return chosen;
    }

    /// <summary>After the agenda drains, waiting inclusive joins whose other paths are gone fire.</summary>
    private async Task<bool> SettleInclusiveJoins()
    {
        var fired = false;
        foreach (var inst in _instances.Values.Where(i => !i.Row.Ended))
        {
            var groups = inst.Tokens.Values
                .Where(t => t.Live && t.WaitKind == "join" && inst.Model.Nodes.GetValueOrDefault(t.NodeId)?.Type == NT.InclusiveGateway)
                .GroupBy(t => (t.NodeId, t.ParentId)).ToList();
            foreach (var g in groups)
            {
                var node = inst.Model.Node(g.Key.NodeId);
                if (!InclusiveReady(inst, node, g.Key.ParentId)) continue;
                var any = g.First();
                Step(inst, any, "enter", () => FireInclusive(inst, node, g.Key.ParentId));
                fired = true;
            }
        }
        return fired;
    }

    private async Task EventGateway(InstanceState inst, TokenRow t, FlowNode node)
    {
        await Wait(inst, t, "event");
        await ArmEventGateway(inst, t, node, inst.Model, migrating: false);
    }

    /// <summary>Subscribes to the events behind an event-based gateway. After a migration the gateway's messages and
    /// signals are subscribed again from the target version, and timers still behind it keep their due time.</summary>
    internal async Task ArmEventGateway(InstanceState inst, TokenRow t, FlowNode gateway, ProcessModel model, bool migrating)
    {
        var targets = gateway.Outgoing.Select(f => model.Node(model.Flow(f).Target)).ToList();
        var keep = new HashSet<string>();
        if (migrating)
        {
            var timerTargets = targets.Where(x => x.Type != NT.ReceiveTask && x.Event?.Kind == EventKinds.Timer).Select(x => x.Id).ToArray();
            var gone = (await C.QueryAsync<Guid?>(Tx.Cmd("""
                update bpm.timers set status = 'cancelled' where token_id = @id and status = 'waiting' and kind = 'event' and not (node_id = any(@timerTargets)) returning job_id
                """, new { id = t.Id, timerTargets }, Ct))).Where(j => j is not null).Select(j => j!.Value).ToArray();
            if (gone.Length > 0)
                await C.ExecuteAsync(Tx.Cmd("update core.jobs set status = 'cancelled', finished_at = now() where id = any(@gone) and status = 'queued'", new { gone }, Ct));
            keep = (await C.QueryAsync<string>(Tx.Cmd("select node_id from bpm.timers where token_id = @id and status = 'waiting' and kind = 'event'", new { id = t.Id }, Ct))).ToHashSet();
            await C.ExecuteAsync(Tx.Cmd("delete from bpm.subscriptions where token_id = @id", new { id = t.Id }, Ct));
        }
        foreach (var target in targets)
        {
            if (target.Type == NT.ReceiveTask)
                await Subscribe(inst, t, target.Id, "message", target.MessageName ?? "", CorrelationKey(inst, t, target));
            else switch (target.Event?.Kind)
            {
                case EventKinds.Timer: if (!keep.Contains(target.Id)) await CreateTimer(inst, t, target, "event"); break;
                case EventKinds.Message: await Subscribe(inst, t, target.Id, "message", target.Event.MessageName ?? "", CorrelationKey(inst, t, target)); break;
                case EventKinds.Signal: await Subscribe(inst, t, target.Id, "signal", target.Event.SignalName ?? "", null); break;
            }
        }
    }

    /// <summary>The first event behind an event-based gateway happened: the others are withdrawn.</summary>
    public async Task TriggerEventGateway(InstanceState inst, TokenRow t, string targetId, JsonObject? vars)
    {
        var gateway = inst.Model.Node(t.NodeId);
        var flow = gateway.Outgoing.Select(inst.Model.Flow).FirstOrDefault(f => f.Target == targetId) ?? throw new EngineFault("رویداد پس از دروازه پیدا نشد.");
        await ClearWaits(t);
        await LogEnd(t, inst.Model.Node(targetId).Name);
        if (vars is not null) Merge(inst, vars);
        MoveTo(t, targetId, flow.Id);
        t.ActivityId = await LogStart(inst, t, inst.Model.Node(targetId));
        Leave(inst, t);
    }

    // ====================================================================================== events
    private async Task CatchEvent(InstanceState inst, TokenRow t, FlowNode node)
    {
        switch (node.Event?.Kind)
        {
            case EventKinds.Timer:
                await Wait(inst, t, "timer");
                await CreateTimer(inst, t, node, "catch");
                break;
            case EventKinds.Message:
                await Wait(inst, t, "message");
                await Subscribe(inst, t, node.Id, "message", node.Event.MessageName ?? "", CorrelationKey(inst, t, node));
                break;
            case EventKinds.Signal:
                await Wait(inst, t, "signal");
                await Subscribe(inst, t, node.Id, "signal", node.Event.SignalName ?? "", null);
                break;
            default:
                Leave(inst, t);
                break;
        }
    }

    private async Task ThrowEvent(InstanceState inst, TokenRow t, FlowNode node)
    {
        switch (node.Event?.Kind)
        {
            case EventKinds.Message:
                await SendMessage(inst, t, node, node.Event.MessageName ?? "");
                break;
            case EventKinds.Signal:
                await SendSignal(inst, t, node, node.Event.SignalName ?? "");
                break;
            case EventKinds.Link:
            {
                var target = inst.Model.InScope(node.Scope).FirstOrDefault(x => x.Type == NT.IntermediateCatchEvent && x.Event?.Kind == EventKinds.Link && x.Event.LinkName == node.Event.LinkName)
                    ?? throw new EngineFault($"مقصد پیوند «{node.Event.LinkName}» پیدا نشد.");
                await LogEnd(t);
                MoveTo(t, target.Id, null);
                t.ActivityId = await LogStart(inst, t, target);
                Leave(inst, t);
                return;
            }
        }
        Leave(inst, t);
    }

    /// <summary>Arms the boundary events of an activity (of <paramref name="model"/> when a migration re-arms them on the target version).</summary>
    internal async Task ArmBoundaries(InstanceState inst, TokenRow t, FlowNode node, ProcessModel? model = null)
    {
        foreach (var b in (model ?? inst.Model).BoundariesOf(node.Id))
            switch (b.Event?.Kind)
            {
                case EventKinds.Timer: await CreateTimer(inst, t, b, "boundary"); break;
                case EventKinds.Message: await Subscribe(inst, t, b.Id, "message", b.Event.MessageName ?? "", CorrelationKey(inst, t, b)); break;
                case EventKinds.Signal: await Subscribe(inst, t, b.Id, "signal", b.Event.SignalName ?? "", null); break;
            }
    }

    /// <summary>
    /// A boundary timer closing its activity's steps: its moment (when its job was due) and its name. What the steps'
    /// deadlines planned up to that moment happens before they close (<see cref="ProcessEngine.SlaBeforeClose"/>).
    /// </summary>
    public readonly record struct Closing(DateTime At, string Boundary);

    /// <summary>A boundary event of a waiting activity happened (interrupting ones cancel the activity first; a timer's
    /// <paramref name="closing"/> lets what its steps' deadlines planned up to its moment happen first).</summary>
    public async Task TriggerBoundary(InstanceState inst, TokenRow activity, FlowNode boundary, JsonObject? vars, Closing? closing = null)
    {
        if (vars is not null) Merge(inst, vars);
        if (boundary.CancelActivity) await CancelToken(inst, activity, "رویداد مرزی «" + boundary.DisplayName + "»", closing);
        var token = NewToken(inst, boundary.Id, activity.ParentId);
        token.ActivityId = await LogStart(inst, token, boundary);
        Leave(inst, token);
    }

    /// <summary>Throws a BPMN error: the nearest matching error boundary (activity, enclosing sub-processes, calling
    /// activities of parent instances) catches it; uncaught, the instance fails.</summary>
    public async Task ThrowError(InstanceState inst, TokenRow from, string code, string? message, bool fromEndEvent)
    {
        var state = inst;
        var current = from;
        var skipSelf = fromEndEvent;
        for (var guard = 0; guard < 100; guard++)
        {
            var node = state.Model.Node(current.NodeId);
            if (node.IsActivity && !skipSelf)
            {
                var activity = current.IsMiChild && current.ParentId is { } b && state.Tokens.TryGetValue(b, out var body) ? body : current;
                var catcher = state.Model.BoundariesOf(activity.NodeId)
                    .Where(x => x.Event?.Kind == EventKinds.Error && (x.Event.ErrorCode is null || x.Event.ErrorCode == code))
                    .OrderBy(x => x.Event!.ErrorCode == code ? 0 : 1).FirstOrDefault();
                if (catcher is not null)
                {
                    await TriggerBoundary(state, activity, catcher, new JsonObject { ["errorCode"] = code, ["errorMessage"] = message });
                    return;
                }
                current = activity;
            }
            skipSelf = false;
            if (current.ParentId is { } p && state.Tokens.TryGetValue(p, out var parentToken))
            {
                current = parentToken;
                continue;
            }
            if (state.Row.ParentInstanceId is { } pi && state.Row.ParentTokenId is { } pt)
            {
                var parent = await Load(pi);
                await CancelInstance(state, $"خطای «{message ?? code}»", "failed");
                if (!parent.Tokens.TryGetValue(pt, out var call) || !call.Live) return;
                state = parent;
                current = call;
                continue;
            }
            await FailInstance(state, message ?? code);
            return;
        }
    }

    // ====================================================================================== multi-instance
    private async Task StartMultiInstance(InstanceState inst, TokenRow body, FlowNode node)
    {
        var mi = node.MultiInstance!;
        var vars = VarsFor(inst, body);
        JsonArray? items = null;
        int n;
        if (!string.IsNullOrWhiteSpace(mi.Collection))
        {
            var v = Eval(mi.Collection, vars, $"مجموعهٔ چندنمونه‌ای «{node.DisplayName}»");
            items = v switch
            {
                JsonArray a => a,
                null => [],
                _ => throw new EngineFault($"مجموعهٔ چندنمونه‌ای «{node.DisplayName}» آرایه نیست."),
            };
            n = items.Count;
        }
        else
        {
            var v = Eval(mi.Cardinality ?? "0", vars, $"تعداد چندنمونه‌ای «{node.DisplayName}»");
            n = (int)(ConditionEvaluator.Num(v) ?? throw new EngineFault($"تعداد چندنمونه‌ای «{node.DisplayName}» عدد نیست."));
        }
        if (n > 1000) throw new EngineFault($"چندنمونه‌ای «{node.DisplayName}» بیش از ۱۰۰۰ نمونه دارد.");
        var committee = CommitteeRule.Of(node.Obj("committee"));
        var (chair, people) = committee is null ? (null, null) : await CommitteeStart(node, committee, items, vars);
        body.Loop = new JsonObject
        {
            ["n"] = n, ["completed"] = 0, ["active"] = 0, ["next"] = 0, ["sequential"] = mi.Sequential,
            ["outcomes"] = new JsonObject(), ["results"] = new JsonArray(),
        };
        if (items is not null) body.L["items"] = items.DeepClone();
        if (committee is not null)
        {
            body.L["startedAt"] = Now.ToString("O");
            body.L["chair"] = chair;
            // the person of each member's place: no vote is routed to, nor cast by, someone who has another one
            body.L["people"] = people;
        }
        await Wait(inst, body, "mi");
        if (n <= 0)
        {
            await FinishMultiInstance(inst, body);
            return;
        }
        for (var i = 0; i < (mi.Sequential ? 1 : n); i++) StartMiChild(inst, body, node, i);
    }

    private void StartMiChild(InstanceState inst, TokenRow body, FlowNode node, int i)
    {
        var loop = body.L;
        var child = NewToken(inst, node.Id, body.Id);
        child.Loop = new JsonObject { ["child"] = true, ["index"] = i };
        child.Vars = new JsonObject { ["loopCounter"] = i };
        if (node.MultiInstance!.ElementVariable is { } ev && loop["items"] is JsonArray items && i < items.Count) child.Vars[ev] = items[i]?.DeepClone();
        loop["active"] = (loop["active"].I() ?? 0) + 1;
        loop["next"] = i + 1;
        body.Dirty = true;
        Enter(inst, child);
    }

    private async Task MiChildCompleted(InstanceState inst, TokenRow child)
    {
        if (child.ParentId is not { } bid || !inst.Tokens.TryGetValue(bid, out var body) || !body.Live)
        {
            Consume(child);
            return;
        }
        var node = inst.Model.Node(body.NodeId);
        var mi = node.MultiInstance!;
        var loop = body.L;
        var n = loop["n"].I() ?? 0;
        var completed = (loop["completed"].I() ?? 0) + 1;
        var active = Math.Max(0, (loop["active"].I() ?? 1) - 1);
        var outcome = child.D["outcome"].S();
        var outcomes = loop["outcomes"]?.DeepClone() as JsonObject ?? [];
        if (outcome is not null) outcomes[outcome] = (outcomes[outcome].I() ?? 0) + 1;
        var index = child.Loop?["index"].I() ?? 0;
        // a vote's member is the collection's item at its place (what the element variable was given): a step that assigns
        // its members by place (committee[loopCounter]) has no element variable, and its chair is still recognised
        var item = (loop["items"] is JsonArray all && index >= 0 && index < all.Count ? all[index]
            : mi.ElementVariable is { } ev ? child.Vars?[ev] : null)?.DeepClone();
        var result = new JsonObject
        {
            ["index"] = index, ["item"] = item, ["outcome"] = outcome, ["by"] = child.D["by"]?.DeepClone(),
            ["onBehalfOf"] = child.D["onBehalfOf"]?.DeepClone(), ["comment"] = child.D["comment"]?.DeepClone(), ["at"] = child.D["at"]?.DeepClone(),
        };
        var soFar = loop["results"]?.DeepClone() as JsonArray ?? [];
        soFar.Add(result.DeepClone());

        // the completion condition is evaluated before anything is counted: when it fails (an incident on this child,
        // retried later) the body's counters, outcomes and results must not already include the child. A committee
        // ends as soon as its vote is decided (EngineRun.Committee); the condition sees who voted what so far
        // (results: {index, item, outcome, by, onBehalfOf, comment, at}) and this child's vote (result)
        var done = completed >= n;
        if (!done && CommitteeRule.Of(node.Obj("committee")) is { } rule)
            done = Committee.Decide(rule, n, soFar.OfType<JsonObject>().ToList(), loop["chair"].S(), final: false).Decided;
        if (!done && !string.IsNullOrWhiteSpace(mi.CompletionCondition))
        {
            var vars = VarsFor(inst, body, ("nrOfInstances", n), ("nrOfCompletedInstances", completed), ("nrOfActiveInstances", active),
                ("outcomes", outcomes.DeepClone()), ("loopCounter", index), ("results", soFar.DeepClone()), ("result", result.DeepClone()));
            done = EvalBool(mi.CompletionCondition, vars, $"شرط پایان چندنمونه‌ای «{node.DisplayName}»");
        }

        Consume(child);
        loop["completed"] = completed;
        loop["active"] = active;
        loop["outcomes"] = outcomes;
        loop["results"] = soFar;
        body.Dirty = true;
        if (done)
        {
            foreach (var x in inst.Tokens.Values.Where(x => x.Live && x.ParentId == body.Id).ToList()) await CancelToken(inst, x, "پایان چندنمونه‌ای");
            await FinishMultiInstance(inst, body);
        }
        else if (mi.Sequential && (loop["next"].I() ?? n) < n)
            StartMiChild(inst, body, node, loop["next"].I() ?? n);
    }

    private async Task FinishMultiInstance(InstanceState inst, TokenRow body)
    {
        var node = inst.Model.Node(body.NodeId);
        if (node.MultiInstance!.OutputCollection is { } oc && JsonVars.IsIdentifier(oc))
        {
            inst.Vars[oc] = body.L["results"]?.DeepClone() ?? new JsonArray();
            inst.Dirty = true;
        }
        if (CommitteeRule.Of(node.Obj("committee")) is { } rule) await CommitteeDecided(inst, body, node, rule);
        body.Status = "active";
        body.WaitKind = null;
        body.Dirty = true;
        Leave(inst, body);
    }

    // ====================================================================================== call activity
    private async Task EnterCallActivity(InstanceState inst, TokenRow t, FlowNode node)
    {
        var key = node.CalledElement ?? throw new EngineFault($"فرایند فراخوانی‌شدهٔ «{node.DisplayName}» مشخص نیست.");
        var p = await C.QueryFirstOrDefaultAsync<ProcessRow>(Tx.Cmd($"select {ProcessRow.Columns} from bpm.processes where key = @key and deleted_at is null", new { key }, Ct))
            ?? throw new EngineFault($"فرایند «{key}» پیدا نشد.");
        // an archived workspace's processes start no case, called ones neither: the call waits as an incident until it is restored
        if (await WorkspaceGuard.Archived(Tx, [p.WorkspaceId], Ct) is { } frozen)
            throw new EngineFault($"فرایند «{p.Name}» در فضای کاری بایگانی‌شدهٔ «{frozen}» است و پرونده‌ای در آن آغاز نمی‌شود؛ پس از بازگردانی فضای کاری دوباره تلاش کنید.");
        int? version = node.Str("binding") == "fixed" ? node.Config["version"].I() : p.CurrentVersion;
        if (version is null) throw new EngineFault($"فرایند «{p.Name}» نسخهٔ منتشرشده ندارد.");
        var versionId = await C.ExecuteScalarAsync<Guid?>(Tx.Cmd("select id from bpm.process_versions where process_id = @pid and version = @version", new { pid = p.Id, version }, Ct))
            ?? throw new EngineFault($"نسخهٔ {version} فرایند «{p.Name}» پیدا نشد.");
        var model = await _e.Models.Get(versionId, Tx, Ct);
        var start = model.NoneStarts(null).FirstOrDefault() ?? throw new EngineFault($"فرایند «{p.Name}» رویداد شروع ساده ندارد.");
        var vars = Inputs(inst, t, node);
        await Wait(inst, t, "call");
        var child = await CreateInstance(p, versionId, model, inst.Row.InitiatorId, vars, inst.Row.BusinessKey, inst, t, null, ActorId);
        t.CallInstanceId = child.Row.Id;
        t.Dirty = true;
        Enter(child, NewToken(child, start.Id, null));
    }

    private JsonObject Inputs(InstanceState inst, TokenRow t, FlowNode node)
    {
        var vars = VarsFor(inst, t);
        var spec = node.Config["inputs"];
        var result = new JsonObject();
        if (spec is JsonArray list)
        {
            foreach (var m in list)
            {
                var target = m?["target"].S();
                var source = m?["source"].S();
                if (target is null || source is null) continue;
                result[target] = Mapped(source, vars, $"ورودی «{target}» در «{node.DisplayName}»");
            }
            return result;
        }
        if (spec.S() == "none") return result;
        foreach (var (k, v) in inst.Vars) if (k != "tasks") result[k] = v?.DeepClone();
        return result;
    }

    /// <summary>The variables a finished called instance hands back to its parent (computed before anything changes).</summary>
    private JsonObject Outputs(InstanceState child, FlowNode node)
    {
        var spec = node.Config["outputs"];
        var result = new JsonObject();
        if (spec.S() == "none") return result;
        if (spec is JsonArray list)
        {
            var vars = VarsFor(child, null);
            foreach (var m in list)
            {
                var target = m?["target"].S();
                var source = m?["source"].S();
                if (target is null || source is null) continue;
                result[target] = Mapped(source, vars, $"خروجی «{target}» در «{node.DisplayName}»");
            }
        }
        else foreach (var (k, v) in child.Vars) if (k != "tasks") result[k] = v?.DeepClone();
        return result;
    }

    /// <summary>A mapping source: a variable or dotted path (missing → empty), else an expression.</summary>
    private JsonNode? Mapped(string source, IReadOnlyDictionary<string, JsonNode?> vars, string label) =>
        (source.Split('.').All(JsonVars.IsIdentifier) ? JsonExt.Path(vars, source) : Eval(source, vars, label))?.DeepClone();

    // ====================================================================================== instances
    /// <param name="unattended">An event's start (<see cref="StartInput.Unattended"/>): a case deadline that cannot be read
    /// does not refuse it — the case starts with the fixed duration (or no deadline) and an incident naming the problem.</param>
    /// <param name="number">the case's number, taken already (its start form's record took it); none: the next</param>
    public async Task<InstanceState> CreateInstance(ProcessRow p, Guid versionId, ProcessModel model, Guid? initiator, JsonObject vars, string? businessKey,
        InstanceState? parent, TokenRow? parentToken, Guid? recordId, Guid? startedBy, Guid? instanceId = null, bool unattended = false, string? number = null)
    {
        var id = instanceId ?? Uuid7.New();
        number ??= await ProcessEngine.NextNumber(Tx, p, model, Now, Ct);
        Guid? unit = initiator is { } u ? await C.ExecuteScalarAsync<Guid?>(Tx.Cmd("select org_unit_id from iam.users where id = @u", new { u }, Ct)) : null;
        var row = new InstanceRow
        {
            Id = id, ProcessId = p.Id, VersionId = versionId, Number = number, Status = "active", BusinessKey = businessKey,
            Variables = vars, InitiatorId = initiator, OrgUnitId = unit, RecordId = recordId, ParentInstanceId = parent?.Row.Id,
            ParentTokenId = parentToken?.Id, RootInstanceId = parent?.Row.RootInstanceId ?? parent?.Row.Id ?? id,
            Priority = parent?.Row.Priority ?? p.Settings["priority"].I() ?? 0, StartedAt = Now, StartedBy = startedBy,
        };
        row.Title = _e.RenderTitle(p, model, vars) ?? p.Name;
        var state = new InstanceState { Row = row, Model = model, Process = p };
        var due = p.Settings["due"] as JsonObject ?? model.Config["due"] as JsonObject;
        string? dueProblem = null;
        if (due is not null)
        {
            // the case's deadline may come from the start form (a date promised to the customer) or a decision table; a
            // value that is none of the accepted kinds stops a person's start with the reason (a called case: an incident).
            // An event's start has nobody to tell: refusing it would end a timer's cycle, retry a signal's other starts or
            // lose a message — the case starts on the fixed duration (none without one) with an incident instead
            try { (row.DueAt, row.WarnAt) = await DueAndWarn(state, due, Now, VarsFor(state, null), "مهلت پرونده"); }
            catch (EngineFault f) when (parentToken is null && unattended)
            {
                dueProblem = f.Message;
                var fixedDue = due.DeepClone().AsObject();
                foreach (var key in new[] { "expression", "decisionKey", "decisionOutput" }) fixedDue.Remove(key);
                try { (row.DueAt, row.WarnAt) = await DueAndWarn(state, fixedDue, Now, VarsFor(state, null), "مهلت پرونده"); }
                catch (EngineFault) { (row.DueAt, row.WarnAt) = (null, null); }
            }
            catch (EngineFault f) when (parentToken is null) { throw new ApiException(422, "sla", f.Message); }
        }
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.instances (id, process_id, version_id, number, title, status, business_key, variables, initiator_id, org_unit_id, record_id,
              parent_instance_id, parent_token_id, root_instance_id, priority, started_at, due_at, warn_at, started_by)
            values (@Id, @ProcessId, @VersionId, @Number, @Title, 'active', @BusinessKey, @vars, @InitiatorId, @OrgUnitId, @RecordId,
              @ParentInstanceId, @ParentTokenId, @RootInstanceId, @Priority, @StartedAt, @DueAt, @WarnAt, @StartedBy)
            """, new
        {
            row.Id, row.ProcessId, row.VersionId, row.Number, row.Title, row.BusinessKey, vars = new Jsonb(vars), row.InitiatorId, row.OrgUnitId,
            row.RecordId, row.ParentInstanceId, row.ParentTokenId, row.RootInstanceId, row.Priority, row.StartedAt, row.DueAt, row.WarnAt, row.StartedBy,
        }, Ct));
        if (initiator is { } ini) await Participant(id, ini, "initiator");
        if (dueProblem is not null)
        {
            var fallback = row.DueAt is null ? "پرونده بدون مهلت آغاز شد." : "پرونده با مهلت ثابت فرایند آغاز شد.";
            await C.ExecuteAsync(Tx.Cmd("""
                insert into bpm.incidents (id, instance_id, token_id, node_id, error, details, kind) values (@iid, @id, null, null, @error, @details, 'sla')
                """, new
            {
                iid = Uuid7.New(), id, error = $"{dueProblem} {fallback}",
                details = new Jsonb(new JsonObject { ["phase"] = "start", ["dueAt"] = row.DueAt?.ToString("O") }),
            }, Ct));
            _e.Log.LogWarning("process {Process} case {Number} started by an event without its own deadline: {Error}", p.Key, number, dueProblem);
        }
        if (row.WarnAt is { } wa) await _e.Enqueue(Tx, "bpm.sla", new { instanceId = id, kind = "iwarn" }, wa, $"bpm:isla:{id}:warn", Ct);
        if (row.DueAt is { } da) await _e.Enqueue(Tx, "bpm.sla", new { instanceId = id, kind = "idue" }, da, $"bpm:isla:{id}:due", Ct);
        _instances[id] = state;
        return state;
    }

    /// <summary>Makes a person a participant of the case in a role; true when they were not one in that role yet.</summary>
    public async Task<bool> Participant(Guid instanceId, Guid userId, string role) =>
        await C.ExecuteAsync(Tx.Cmd("insert into bpm.participants (instance_id, user_id, role) values (@instanceId, @userId, @role) on conflict do nothing",
            new { instanceId, userId, role }, Ct)) > 0;

    /// <summary>Makes several people participants of the case at once (a queue's members told about one of its tasks).</summary>
    public async Task Participants(Guid instanceId, IEnumerable<Guid> users, string role)
    {
        var ids = users.Distinct().ToArray();
        if (ids.Length == 0) return;
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.participants (instance_id, user_id, role) select @instanceId, u, @role from unnest(@ids) u on conflict do nothing
            """, new { instanceId, ids, role }, Ct));
    }

    /// <summary>
    /// The deadline and the goal (the at-risk warning) of a due definition {duration | expression | decisionKey
    /// [decisionOutput], businessTime, goal | warnBefore}. The deadline is a fixed duration, or what an expression over
    /// the case's variables or a decision table (by product, amount …) gives: a duration (P3D, PT4H), a date or date-time
    /// (a date promised to the customer: Tehran's wall clock unless it names a zone, or a Jalali date), a number of days,
    /// or {deadline, goal} — the fixed duration when it gives nothing, no SLA when there is none. Durations and days count
    /// working time unless businessTime is false. The goal is the table's or expression's «goal», else the goal duration
    /// from the start, else warnBefore before the deadline, else 80% of the way; never after the deadline.
    /// </summary>
    public async Task<(DateTime? Due, DateTime? Warn)> DueAndWarn(InstanceState inst, JsonObject due, DateTime from, IReadOnlyDictionary<string, JsonNode?> vars, string label)
    {
        var business = due["businessTime"] is null || due["businessTime"].B();
        var cal = await _e.Calendar.Snapshot(Ct);
        JsonNode? computed = null;
        if (due["decisionKey"].S() is { Length: > 0 } key)
        {
            computed = await DecisionValue(inst, key, vars, label);
            if (computed is JsonObject o && due["decisionOutput"].S() is { Length: > 0 } output)
                computed = new JsonObject { ["deadline"] = o[output]?.DeepClone(), ["goal"] = o["goal"]?.DeepClone() };
        }
        else if (due["expression"].S() is { } expression && !string.IsNullOrWhiteSpace(expression))
            // a variable or a field (promisedDate, loan.deadline) that is not set gives nothing (the fixed duration), not an error
            computed = expression.Trim().Split('.').All(JsonVars.IsIdentifier) ? JsonExt.Path(vars, expression.Trim())?.DeepClone() : Eval(expression, vars, label);
        JsonNode? deadline = computed, goal = null;
        if (computed is JsonObject parts)
        {
            deadline = parts["deadline"] ?? parts["due"];
            goal = parts["goal"];
        }
        if (computed is JsonArray) throw new EngineFault($"{label}: به جای یک مهلت فهرستی از مقدارها به دست آمد.", "sla");
        var dueAt = DueValue(deadline, from, business, cal, label);
        if (dueAt is null && IsoDuration.TryParse(due["duration"].S(), out var d) && !d.IsZero) dueAt = cal.Add(from, d, business);
        if (dueAt is not { } at) return (null, null);
        DateTime? warn = DueValue(goal, from, business, cal, label + " (هدف)");
        if (warn is null && IsoDuration.TryParse(due["goal"].S(), out var g) && !g.IsZero) warn = cal.Add(from, g, business);
        var total = business ? cal.Between(from, at) : at - from;
        if (warn is null && IsoDuration.TryParse(due["warnBefore"].S(), out var wb) && !wb.IsZero)
        {
            var before = business ? cal.Between(from, cal.Add(from, wb, true)) : wb.Approximate;
            var lead = total - before;
            warn = lead <= TimeSpan.Zero ? from : business ? cal.AddWorking(from, lead) : from + lead;
        }
        warn ??= business ? cal.AddWorking(from, total * 0.8) : from + total * 0.8;
        if (warn > at) warn = at;
        if (warn < from) warn = from;
        return (at, warn);
    }

    /// <summary>
    /// A deadline or goal an expression or a decision table gave: a duration from <paramref name="from"/>, a date or
    /// date-time, or a number of days (a fraction counts as a whole day; none or fewer = due now); nothing → null.
    /// </summary>
    internal static DateTime? DueValue(JsonNode? value, DateTime from, bool business, CalendarSnapshot cal, string label)
    {
        if (value is null) return null;
        if (value is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.Number && ConditionEvaluator.Num(v) is { } number) return Days((double)number);
        var text = value is JsonValue s && s.GetValueKind() == System.Text.Json.JsonValueKind.String ? s.GetValue<string>().Trim() : null;
        if (text is null) throw new EngineFault($"{label}: «{value.ToJsonString()}» مدت، تاریخ یا تعداد روز نیست.", "sla");
        if (text.Length == 0) return null;
        if (IsoDuration.TryParse(text, out var d)) return cal.Add(from, d, business);
        if (TimerSpec.TryParseDate(text, out var date)) return date;
        if (double.TryParse(Raval.Core.Persian.PersianText.ToLatinDigits(text), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var n))
            return Days(n);
        throw new EngineFault($"{label}: «{text}» مدت (مثل P3D یا PT4H)، تاریخ یا تعداد روز نیست.", "sla");

        DateTime Days(double days)
        {
            if (double.IsNaN(days) || double.IsInfinity(days) || days > 3650) throw new EngineFault($"{label}: «{days}» روز مهلت درستی نیست.", "sla");
            var whole = (int)Math.Ceiling(days);
            return whole <= 0 ? from : cal.Add(from, new IsoDuration(0, 0, 0, whole, 0, 0, 0), business);
        }
    }

    /// <summary>
    /// A due table's result for the given variables: the table of the process's workspace at the version the case's process
    /// version was published with, as a business rule task's (<see cref="PinnedDecision"/>); an unknown table or an
    /// evaluation error is a fault of the step.
    /// </summary>
    private async Task<JsonNode?> DecisionValue(InstanceState inst, string key, IReadOnlyDictionary<string, JsonNode?> vars, string label)
    {
        var table = await PinnedDecision(inst, key, anyWorkspace: false);
        if (table.Id == Guid.Empty) throw new EngineFault($"{label}: جدول تصمیم «{key}» در فضای کاری این فرایند پیدا نشد.", "decision");
        try { return DecisionEngine.Evaluate(DecisionDefinition.From(JsonNode.Parse(table.Definition)), vars, _e.Expressions).Value; }
        catch (Exception e) when (e is DecisionException or ExpressionException) { throw new EngineFault($"{label}: {e.Message}", "decision"); }
    }

    // ====================================================================================== timers & subscriptions
    public async Task CreateTimer(InstanceState inst, TokenRow t, FlowNode node, string kind, string? cycleOverride = null)
    {
        var def = node.Event?.Timer ?? throw new EngineFault($"زمان‌سنج «{node.DisplayName}» تعریف نشده است.");
        var (due, remaining) = await TimerDue(inst, t, def, cycleOverride);
        if (due is null) return;
        var id = Uuid7.New();
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.timers (id, instance_id, token_id, node_id, kind, due_at, cycle) values (@id, @inst, @token, @node, @kind, @due, @cycle)
            """, new { id, inst = inst.Row.Id, token = t.Id, node = node.Id, kind, due, cycle = remaining }, Ct));
        var job = await _e.Enqueue(Tx, "bpm.timer", new { timerId = id }, due.Value, $"bpm:timer:{id}", Ct);
        await C.ExecuteAsync(Tx.Cmd("update bpm.timers set job_id = @job where id = @id", new { id, job }, Ct));
        t.D["w"] = true;
        t.Dirty = true;
    }

    /// <summary>When a timer fires and what is left of its cycle.</summary>
    private async Task<(DateTime? Due, string? Remaining)> TimerDue(InstanceState inst, TokenRow t, TimerDef def, string? cycleOverride)
    {
        var type = def.Type;
        var value = cycleOverride ?? def.Value;
        if (cycleOverride is not null) type = cycleOverride.StartsWith("cron:", StringComparison.Ordinal) ? "cron" : "cycle";
        if (type == "cron" && value.StartsWith("cron:", StringComparison.Ordinal)) value = value[5..];
        if (TimerSpec.IsExpression(value))
        {
            var v = Eval(TimerSpec.StripExpression(value), VarsFor(inst, t), "زمان‌سنج");
            value = v.S() ?? throw new EngineFault("عبارت زمان‌سنج مقداری برنگرداند.");
        }
        var cal = await _e.Calendar.Snapshot(Ct);
        switch (type)
        {
            case "duration":
                return IsoDuration.TryParse(value, out var d) ? (cal.Add(Now, d, def.BusinessTime), null) : throw new EngineFault($"مدت «{value}» درست نیست.");
            case "date":
                return TimerSpec.TryParseDate(value, out var at) ? (at < Now ? Now : at, null) : throw new EngineFault($"تاریخ «{value}» درست نیست.");
            case "cycle":
            {
                if (!CycleSpec.TryParse(value, out var c)) throw new EngineFault($"تکرار «{value}» درست نیست.");
                if (c!.Repeats == 0) return (null, null);
                var first = c.Start is { } s && s > Now ? s : cal.Add(Now, c.Interval, def.BusinessTime);
                return (first, c.Next());
            }
            case "cron":
            {
                if (!JalaliCron.TryParse(value, out var cron, out var err)) throw new EngineFault(err ?? "زمان‌بندی درست نیست.");
                return (cron!.Next(Now), "cron:" + value);
            }
            default:
                throw new EngineFault("نوع زمان‌سنج شناخته نیست.");
        }
    }

    public async Task Subscribe(InstanceState inst, TokenRow t, string nodeId, string kind, string name, string? correlationKey)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new EngineFault("نام پیام یا سیگنال خالی است.");
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.subscriptions (id, instance_id, token_id, node_id, kind, name, correlation_key) values (@id, @inst, @token, @node, @kind, @name, @key)
            """, new { id = Uuid7.New(), inst = inst.Row.Id, token = t.Id, node = nodeId, kind, name, key = correlationKey }, Ct));
        t.D["w"] = true;
        t.Dirty = true;
    }

    private string? CorrelationKey(InstanceState inst, TokenRow t, FlowNode node)
    {
        var expr = node.Str("correlationKey");
        if (expr is null) return inst.Row.BusinessKey;
        return Eval(expr, VarsFor(inst, t), $"کلید همبستگی «{node.DisplayName}»").S();
    }

    /// <summary>Withdraws a token's timers and subscriptions.</summary>
    private async Task ClearWaits(TokenRow t)
    {
        if (!t.D["w"].B()) return;
        var jobs = (await C.QueryAsync<Guid?>(Tx.Cmd("update bpm.timers set status = 'cancelled' where token_id = @id and status = 'waiting' returning job_id", new { id = t.Id }, Ct)))
            .Where(j => j is not null).Select(j => j!.Value).ToArray();
        if (jobs.Length > 0)
            await C.ExecuteAsync(Tx.Cmd("update core.jobs set status = 'cancelled', finished_at = now() where id = any(@jobs) and status = 'queued'", new { jobs }, Ct));
        await C.ExecuteAsync(Tx.Cmd("delete from bpm.subscriptions where token_id = @id", new { id = t.Id }, Ct));
        t.D.Remove("w");
        t.Dirty = true;
    }

    // ====================================================================================== incidents
    /// <summary>The job that tells a process's monitors of its new incidents (Api.IncidentNoticeJob): one queued per process.</summary>
    public const string IncidentNoticeKind = "bpm.incident-notice";
    /// <summary>Its dedupe key: one notice job of a process queued or running at a time.</summary>
    public static string IncidentNoticeKey(Guid processId) => $"bpm:incident-notice:{processId}";

    private async Task Incident(InstanceState inst, TokenRow t, Exception ex, string phase)
    {
        var kind = ex switch
        {
            EngineFault f => f.Kind,
            ExpressionException => "expression",
            DecisionException => "decision",
            _ => "node",
        };
        t.D["phase"] = phase;
        t.D["prevWait"] = t.WaitKind;
        t.Status = "waiting";
        t.WaitKind = "incident";
        t.Dirty = true;
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.incidents (id, instance_id, token_id, node_id, error, details, kind) values (@id, @inst, @token, @node, @error, @details, @kind)
            """, new
        {
            id = Uuid7.New(), inst = inst.Row.Id, token = t.Id, node = t.NodeId, error = ex.Message,
            details = new Jsonb(new JsonObject { ["phase"] = phase, ["type"] = ex.GetType().Name }), kind,
        }, Ct));
        _e.Log.LogWarning("process incident {Instance} at {Node}: {Error}", inst.Row.Number, t.NodeId, ex.Message);
        // the process's monitors hear of it: one notice job queued per process (it waits out the half hour since the last notice)
        await _e.Enqueue(Tx, IncidentNoticeKind, new { processId = inst.Row.ProcessId }, Now, IncidentNoticeKey(inst.Row.ProcessId), Ct, maxAttempts: 3);
    }

    /// <summary>
    /// Raises an incident of the case that stops no token (as an event's start without its own deadline does): a problem its
    /// monitors must see and fix outside the case — an escalation with nobody left to reach. One per step while it is
    /// unresolved (<paramref name="details"/>' taskId); a retry only marks it resolved, and it is over once its step is
    /// (<see cref="EndStepIncidents"/>) or the case ends (<see cref="EndIncidents"/>). The process's monitors hear of it.
    /// </summary>
    public async Task RaiseCaseIncident(InstanceState inst, string? nodeId, string message, string kind, JsonObject details)
    {
        if (await C.ExecuteScalarAsync<bool>(Tx.Cmd("""
                select exists(select 1 from bpm.incidents where instance_id = @inst and token_id is null and resolved_at is null and kind = @kind
                              and details->>'taskId' is not distinct from @task)
                """, new { inst = inst.Row.Id, kind, task = details["taskId"].S() }, Ct)))
            return;
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.incidents (id, instance_id, token_id, node_id, error, details, kind) values (@id, @inst, null, @node, @error, @details, @kind)
            """, new { id = Uuid7.New(), inst = inst.Row.Id, node = nodeId, error = message, details = new Jsonb(details), kind }, Ct));
        _e.Log.LogWarning("process incident {Instance} at {Node}: {Error}", inst.Row.Number, nodeId, message);
        await _e.Enqueue(Tx, IncidentNoticeKind, new { processId = inst.Row.ProcessId }, Now, IncidentNoticeKey(inst.Row.ProcessId), Ct, maxAttempts: 3);
    }

    /// <summary>Raises an incident on a token from outside the agenda: a service task out of retries (phase service: a retry
    /// calls the service again), or a called instance cancelled by an operator (phase enter: a retry enters the call activity again).</summary>
    public Task RaiseIncident(InstanceState inst, TokenRow t, string message, string kind, string phase = "service") =>
        Incident(inst, t, new EngineFault(message, kind), phase);

    // ====================================================================================== variables & expressions
    public Dictionary<string, JsonNode?> VarsFor(InstanceState inst, TokenRow? t, params (string Key, JsonNode? Value)[] extra)
    {
        var d = new Dictionary<string, JsonNode?>();
        foreach (var (k, v) in inst.Vars) if (JsonVars.IsIdentifier(k)) d[k] = v;
        var chain = new List<TokenRow>();
        for (var x = t; x is not null && chain.Count < 50; x = x.ParentId is { } p && inst.Tokens.TryGetValue(p, out var pt) ? pt : null) chain.Add(x);
        for (var i = chain.Count - 1; i >= 0; i--)
            if (chain[i].Vars is { } lv)
                foreach (var (k, v) in lv) d[k] = v;
        d["initiator"] = inst.Row.InitiatorId?.ToString();
        d["instanceId"] = inst.Row.Id.ToString();
        d["caseNumber"] = inst.Row.Number;
        d["businessKey"] = inst.Row.BusinessKey;
        foreach (var (k, v) in extra) d[k] = v;
        return d;
    }

    public void Merge(InstanceState inst, JsonObject? values)
    {
        if (values is null) return;
        foreach (var (k, v) in values) inst.Vars[k] = v?.DeepClone();
        inst.Dirty = true;
    }

    private JsonNode? Eval(string expression, IReadOnlyDictionary<string, JsonNode?> vars, string label)
    {
        try { return _e.Expressions.Evaluate(expression, vars); }
        catch (ExpressionException e) { throw new EngineFault($"{label}: {e.Message}", "expression"); }
    }

    private bool EvalBool(string expression, IReadOnlyDictionary<string, JsonNode?> vars, string label)
    {
        try { return _e.Expressions.EvaluateBool(expression, vars); }
        catch (ExpressionException e) { throw new EngineFault($"{label}: {e.Message}", "expression"); }
    }

    private async Task<bool> FlowTrue(InstanceState inst, TokenRow t, SequenceFlow f)
    {
        var vars = VarsFor(inst, t);
        if (!string.IsNullOrWhiteSpace(f.Expression)) return EvalBool(f.Expression, vars, $"شرط مسیر «{f.Name ?? f.Id}»");
        if (f.Condition is not null && !Condition.IsEmpty(f.Condition))
        {
            var ctx = await ConditionCtx(inst);
            return ConditionEvaluator.Evaluate(f.Condition, name => JsonExt.Path(vars, name), ctx);
        }
        return true;
    }

    /// <summary>user.* in gateway conditions: the person acting now, else the initiator.</summary>
    private async Task<ConditionContext> ConditionCtx(InstanceState inst)
    {
        if (_condCtx is not null) return _condCtx;
        var uid = ActorId ?? inst.Row.InitiatorId;
        _condCtx = uid is { } u ? (await _e.Access.Principals(u, Ct)).Context(Who.Ip, Now) : new ConditionContext { NowUtc = Now };
        return _condCtx;
    }

    // ====================================================================================== activity log & output
    private async Task<long> LogStart(InstanceState inst, TokenRow t, FlowNode node) =>
        await C.ExecuteScalarAsync<long>(Tx.Cmd("""
            insert into bpm.activity_log (instance_id, process_id, version_id, node_id, node_type, node_name, token_id, started_at)
            values (@inst, @process, @version, @node, @type, @name, @token, @now) returning id
            """, new { inst = inst.Row.Id, process = inst.Row.ProcessId, version = inst.Row.VersionId, node = node.Id, type = node.Type, name = node.Name, token = t.Id, now = Now }, Ct));

    private async Task LogEnd(TokenRow t, string? outcome = null, Guid? actor = null, JsonObject? data = null)
    {
        if (t.ActivityId is not { } id) return;
        await C.ExecuteAsync(Tx.Cmd("""
            update bpm.activity_log set ended_at = @now, outcome = coalesce(@outcome, outcome), actor_id = coalesce(@actor, actor_id), data = coalesce(@data, data)
            where id = @id and ended_at is null
            """, new { id, now = Now, outcome, actor, data = new Jsonb(data) }, Ct));
    }

    /// <summary>A notification about a case (and one of its tasks); the person's kartable push names them.</summary>
    public async Task Notify(Guid userId, string kind, string title, string? body, string? link, Guid instanceId, Guid? taskId = null)
    {
        // Data is never null: the core Notifier cannot store a null data column (Dapper refuses a null Jsonb parameter)
        await _e.Notifier.Add(Tx, new Raval.Core.Realtime.NotificationInput(userId, kind, title, body, link, Data: new { kind, link }), Ct);
        Affect(userId, instanceId, taskId);
    }

    private static string? Join(params string?[] parts)
    {
        var s = string.Join(" — ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        return s.Length == 0 ? null : s;
    }

    /// <summary>Writes tokens and instance rows changed in this run.</summary>
    private async Task Flush()
    {
        foreach (var inst in _instances.Values)
        {
            foreach (var t in inst.Tokens.Values.Where(t => t.IsNew || t.Dirty))
            {
                var args = new
                {
                    t.Id, t.InstanceId, t.NodeId, t.Status, t.ParentId, t.ForkKey, loop = new Jsonb(t.Loop), vars = new Jsonb(t.Vars), t.WaitKind,
                    t.ActivityId, t.CallInstanceId, data = new Jsonb(t.Data is { Count: > 0 } ? t.Data : null), t.CreatedAt,
                };
                if (t.IsNew)
                    await C.ExecuteAsync(Tx.Cmd("""
                        insert into bpm.tokens (id, instance_id, node_id, status, parent_id, fork_key, loop, vars, wait_kind, activity_id, call_instance_id, data, created_at, updated_at)
                        values (@Id, @InstanceId, @NodeId, @Status, @ParentId, @ForkKey, @loop, @vars, @WaitKind, @ActivityId, @CallInstanceId, @data, @CreatedAt, now())
                        """, args, Ct));
                else
                    await C.ExecuteAsync(Tx.Cmd("""
                        update bpm.tokens set node_id = @NodeId, status = @Status, parent_id = @ParentId, fork_key = @ForkKey, loop = @loop, vars = @vars,
                          wait_kind = @WaitKind, activity_id = @ActivityId, call_instance_id = @CallInstanceId, data = @data, updated_at = now()
                        where id = @Id
                        """, args, Ct));
                t.IsNew = false;
                t.Dirty = false;
            }
            var r = inst.Row;
            r.CurrentNodes = inst.Tokens.Values.Where(t => t.Live).Select(t => t.NodeId).Distinct().ToArray();
            await C.ExecuteAsync(Tx.Cmd("""
                update bpm.instances set status = @Status, variables = @vars, current_nodes = @CurrentNodes, title = @Title, ended_at = @EndedAt,
                  end_reason = @EndReason, due_at = @DueAt, warn_at = @WarnAt, sla_status = @SlaStatus, record_id = @RecordId, suspended_at = @SuspendedAt,
                  version_id = @VersionId, case_form_key = @CaseFormKey, updated_at = now(), version = version + 1
                where id = @Id
                """, new
            {
                r.Id, r.Status, vars = new Jsonb(r.Variables), r.CurrentNodes, r.Title, r.EndedAt, r.EndReason, r.DueAt, r.WarnAt, r.SlaStatus,
                r.RecordId, r.SuspendedAt, r.VersionId, r.CaseFormKey,
            }, Ct));
            if (r.Ended)
                await C.ExecuteAsync(Tx.Cmd("update bpm.tokens set status = 'cancelled', updated_at = now() where instance_id = @id and status in ('active', 'waiting')", new { id = r.Id }, Ct));
        }
    }
}
