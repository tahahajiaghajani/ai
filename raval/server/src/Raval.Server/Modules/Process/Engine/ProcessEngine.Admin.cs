using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

public sealed record MigrationInput(int TargetVersion, Dictionary<string, string>? Mapping, bool DryRun);
public sealed record MigrationStep(Guid TokenId, string From, string? FromName, string To, string? ToName, string? Problem);
public sealed record MigrationResult(bool Ok, bool Applied, int FromVersion, int ToVersion, List<MigrationStep> Steps, List<string> Errors);

/// <summary>Operations of people with ManageInstances (the API checks the permission before calling).</summary>
public sealed partial class ProcessEngine
{
    public Task Cancel(UserContext who, Guid instanceId, string? reason, CancellationToken ct) => Cancel(who, instanceId, reason, null, ct);

    /// <summary>
    /// Cancels the case. For an incident of it (<paramref name="forIncident"/>, the incidents list's cancel): only while that
    /// incident is still unresolved, checked in the cancel's own transaction — a selection gone stale (someone retried the
    /// incident since and the case went on) never cancels the case, as the retry of a resolved incident does nothing.
    /// </summary>
    public async Task Cancel(UserContext who, Guid instanceId, string? reason, Guid? forIncident, CancellationToken ct)
    {
        var text = string.IsNullOrWhiteSpace(reason) ? "لغو به دست مدیر فرایند" : reason.Trim();
        await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (inst.Row.Ended) throw ApiException.Conflict("این پرونده پیش‌تر بسته شده است.");
            if (forIncident is { } incident && !await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd(
                    "select exists(select 1 from bpm.incidents where id = @incident and instance_id = @instanceId and resolved_at is null)", new { incident, instanceId }, ct)))
                throw ApiException.NotFound("رخداد پیدا نشد یا پیش‌تر برطرف شده است.");
            await run.CancelInstance(inst, text);
            if (inst.Row.ParentInstanceId is { } pid && inst.Row.ParentTokenId is { } ptid)
            {
                var parent = await run.Load(pid);
                if (parent.Tokens.TryGetValue(ptid, out var call) && call.Live && call.WaitKind == "call")
                    await run.RaiseIncident(parent, call, $"فرایند فراخوانی‌شده ({ProcessText.Case(inst.Row.Number)}) لغو شد.", "call", phase: "enter");
            }
            if (inst.Row.InitiatorId is { } init && init != who.User?.Id)
                await run.Notify(init, "process.cancelled", $"{ProcessText.Case(inst.Row.Number)} لغو شد", text, $"/instances/{inst.Row.Id}", inst.Row.Id);
            await audit.Write(who, "process.instance_cancelled", "instance", instanceId.ToString(), new { reason = text, inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
            return true;
        }, ct);
    }

    public async Task Suspend(UserContext who, Guid instanceId, string? reason, CancellationToken ct) =>
        await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (inst.Row.Status != "active") throw ApiException.Conflict("فقط پرونده‌های در جریان معلق می‌شوند.");
            inst.Row.Status = "suspended";
            inst.Row.SuspendedAt = run.Now;
            inst.Dirty = true;
            // a service call queued for later (an AI task deferred while the model is busy, a retry after a failure) is
            // withdrawn: Resume queues it again, and two jobs for one task would call the service (or the model) twice
            foreach (var t in inst.Tokens.Values.Where(t => t.Live && t.WaitKind == "service"))
                await run.CancelServiceJob(t);
            // open tasks' SLA jobs are parked (a task awaiting information has parked its own already)
            foreach (var task in await run.C.QueryAsync<TaskRow>(run.Tx.Cmd($"select {TaskRow.Columns} from bpm.tasks where instance_id = @instanceId and status = 'open'", new { instanceId }, ct)))
                await run.ParkSla(task);
            await audit.Write(who, "process.instance_suspended", "instance", instanceId.ToString(), new { reason, inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
            return true;
        }, ct);

    /// <summary>Resumes a suspended case: due timers, async steps and service calls are queued again; SLA jobs are re-planned.</summary>
    public async Task Resume(UserContext who, Guid instanceId, CancellationToken ct) =>
        await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (inst.Row.Status != "suspended") throw ApiException.Conflict("این پرونده معلق نیست.");
            inst.Row.Status = "active";
            inst.Row.SuspendedAt = null;
            inst.Dirty = true;
            foreach (var t in inst.Tokens.Values.Where(t => t.Live).ToList())
            {
                if (t.WaitKind == "async") await Enqueue(run.Tx, "bpm.async", new { instanceId, tokenId = t.Id }, run.Now, null, ct);
                if (t.WaitKind == "service") await run.EnqueueService(inst, t, inst.Model.Node(t.NodeId));
            }
            var timers = await run.C.QueryAsync<TimerRow>(run.Tx.Cmd("select id, instance_id, token_id, node_id, kind, due_at, cycle, job_id, status from bpm.timers where instance_id = @instanceId and status = 'waiting'", new { instanceId }, ct));
            foreach (var timer in timers)
            {
                if (timer.JobId is { } old) await run.C.ExecuteAsync(run.Tx.Cmd("update core.jobs set status = 'cancelled', finished_at = now() where id = @old and status = 'queued'", new { old }, ct));
                var job = await Enqueue(run.Tx, "bpm.timer", new { timerId = timer.Id }, timer.DueAt < run.Now ? run.Now : timer.DueAt, $"bpm:timer:{timer.Id}:r{run.Now.Ticks}", ct);
                await run.C.ExecuteAsync(run.Tx.Cmd("update bpm.timers set job_id = @job where id = @id", new { id = timer.Id, job }, ct));
            }
            // the open tasks' parked SLA jobs come back (what came due fires now; what had fired does not fire again)
            foreach (var task in await run.C.QueryAsync<TaskRow>(run.Tx.Cmd($"select {TaskRow.Columns} from bpm.tasks where instance_id = @instanceId and status = 'open'", new { instanceId }, ct)))
            {
                await CancelJobs(run.Tx, $"bpm:sla:{task.Id}:%", ct);
                await run.ResumeSla(task, null);
            }
            // the case's own warning and due jobs that ran while it was suspended did nothing: planned again (a status only rises)
            if (inst.Row.WarnAt is { } iw && Sla.Rank(inst.Row.SlaStatus) < Sla.Rank(Sla.AtRisk))
                await Enqueue(run.Tx, "bpm.sla", new { instanceId, kind = "iwarn" }, iw < run.Now ? run.Now : iw, $"bpm:isla:{instanceId}:warn", ct);
            if (inst.Row.DueAt is { } idue && inst.Row.SlaStatus != Sla.Breached)
                await Enqueue(run.Tx, "bpm.sla", new { instanceId, kind = "idue" }, idue < run.Now ? run.Now : idue, $"bpm:isla:{instanceId}:due", ct);
            await audit.Write(who, "process.instance_resumed", "instance", instanceId.ToString(), new { inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
            return true;
        }, ct);

    /// <summary>
    /// Retries the case's unresolved incidents (or one of them): each is marked resolved, and a token stopped by one runs its
    /// step again. A closed case runs nothing again: an incident it kept unresolved from before its end resolved them (an
    /// escalation's, an event's start without its own deadline) is only marked resolved; with none, it is refused.
    /// </summary>
    public async Task<int> RetryIncidents(UserContext who, Guid instanceId, Guid? incidentId, CancellationToken ct) =>
        await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            var incidents = (await run.C.QueryAsync<(Guid Id, Guid? TokenId, string? Kind)>(run.Tx.Cmd("""
                select id, token_id, kind from bpm.incidents where instance_id = @instanceId and resolved_at is null and (@incidentId::uuid is null or id = @incidentId)
                """, new { instanceId, incidentId }, ct))).ToList();
            if (inst.Row.Ended && incidents.Count == 0) throw ApiException.Conflict("این پرونده بسته شده است.");
            if (incidentId is not null && incidents.Count == 0) throw ApiException.NotFound("رخداد پیدا نشد یا پیش‌تر برطرف شده است.");
            var n = 0;
            foreach (var i in incidents)
            {
                await run.C.ExecuteAsync(run.Tx.Cmd("update bpm.incidents set resolved_at = @now, resolved_by = @by, attempts = attempts + 1 where id = @id",
                    new { id = i.Id, now = run.Now, by = who.User?.Id }, ct));
                if (i.TokenId is { } tid && inst.Tokens.TryGetValue(tid, out var t) && t.Live && t.WaitKind == "incident")
                {
                    await run.RetryIncident(inst, t, i.Kind ?? "node");
                    n++;
                }
            }
            await audit.Write(who, "process.incident_retried", "instance", instanceId.ToString(), new { count = n, inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
            return n;
        }, ct);

    /// <summary>Sets or removes process variables (the change is audited by key; values are not copied into the audit log).</summary>
    /// <summary>Sets and removes case variables. A person changes only the case data they read
    /// (<see cref="ReadCase"/>, as the case page shows it to them): not a variable a form of the case hides from them, nor
    /// one they read masked (sensitive without ViewSensitive) — they would overwrite or delete a value they cannot see.</summary>
    public async Task SetVariables(UserContext who, Guid instanceId, JsonObject? set, string[]? remove, CancellationToken ct) =>
        await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (inst.Row.Ended) throw ApiException.Conflict("این پرونده بسته شده است.");
            if (!who.IsSystem)
            {
                // the new values join the case data for the reading: a key a form hides from them stays out also when new
                var probe = (JsonObject)inst.Vars.DeepClone();
                foreach (var (k, v) in set ?? []) if (!probe.ContainsKey(k)) probe[k] = v?.DeepClone() ?? "";
                var reading = await ReadCase(who, inst.Row, probe, ct);
                foreach (var k in (set?.Select(x => x.Key) ?? []).Concat(remove ?? []))
                    if (probe.ContainsKey(k) && (!reading.Data.ContainsKey(k) || (inst.Vars.ContainsKey(k) && reading.Masked.Contains(k))))
                        throw ApiException.Forbidden($"دادهٔ «{k}» برای شما پنهان یا محرمانه است و تغییر آن ممکن نیست.");
            }
            var keys = new List<string>();
            if (set is not null) foreach (var (k, v) in set) { inst.Vars[k] = v?.DeepClone(); keys.Add(k); }
            foreach (var k in remove ?? []) if (inst.Vars.Remove(k)) keys.Add(k);
            inst.Dirty = true;
            await audit.Write(who, "process.variables_changed", "instance", instanceId.ToString(), new { keys, inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
            return true;
        }, ct);

    /// <summary>Moves a running case to another version of its process with a node mapping (dry run shows the plan).</summary>
    public async Task<MigrationResult> Migrate(UserContext who, Guid instanceId, MigrationInput input, CancellationToken ct) =>
        await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (inst.Row.Ended) throw ApiException.Conflict("این پرونده بسته شده است.");
            var from = await run.C.ExecuteScalarAsync<int>(run.Tx.Cmd("select version from bpm.process_versions where id = @id", new { id = inst.Row.VersionId }, ct));
            var targetId = await run.C.ExecuteScalarAsync<Guid?>(run.Tx.Cmd("select id from bpm.process_versions where process_id = @p and version = @v",
                new { p = inst.Row.ProcessId, v = input.TargetVersion }, ct)) ?? throw ApiException.NotFound("نسخهٔ مقصد پیدا نشد.");
            if (targetId == inst.Row.VersionId) throw ApiException.BadRequest("پرونده همین حالا روی این نسخه است.");
            var target = await models.Get(targetId, run.Tx, ct);
            var steps = new List<MigrationStep>();
            var errors = new List<string>();
            var map = input.Mapping ?? [];
            var live = inst.Tokens.Values.Where(t => t.Live).ToList();
            var forkKeys = new Dictionary<Guid, string>();
            string NewId(string old) => map.TryGetValue(old, out var m) && !string.IsNullOrWhiteSpace(m) ? m : old;
            foreach (var t in live)
            {
                var oldNode = inst.Model.Node(t.NodeId);
                var to = NewId(t.NodeId);
                string? problem = null;
                if (!target.Nodes.TryGetValue(to, out var newNode)) problem = $"«{oldNode.DisplayName}» در نسخهٔ {input.TargetVersion} نیست؛ نگاشت آن را مشخص کنید.";
                else if (!Compatible(oldNode, newNode)) problem = $"«{oldNode.DisplayName}» ({NodeTypes.Label(oldNode.Type)}) با «{newNode.DisplayName}» ({NodeTypes.Label(newNode.Type)}) هم‌نوع نیست.";
                else if (t.WaitKind == "event" && to != t.NodeId) problem = $"پرونده در دروازهٔ رویدادمحور «{oldNode.DisplayName}» منتظر است و جابه‌جا نمی‌شود.";
                else
                {
                    var parentNode = t.ParentId is { } p && inst.Tokens.TryGetValue(p, out var pt) ? NewId(pt.NodeId) : null;
                    if (newNode.Scope != parentNode && !(t.IsMiChild && newNode.Id == parentNode))
                        problem = $"«{newNode.DisplayName}» در نسخهٔ مقصد در زیرفرایند دیگری است.";
                    else if (t.WaitKind == "join" && newNode.Type == NodeTypes.ParallelGateway && t.ForkKey is { } fk && !newNode.Incoming.Contains(fk))
                    {
                        // a parallel join matches waiting tokens to its incoming flows: the branch this token arrived by must
                        // map to the flow of the target version that the same branch now reaches the join by
                        var source = inst.Model.Flows.TryGetValue(fk, out var arrived) ? NewId(arrived.Source) : null;
                        var taken = live.Where(x => x != t && x.WaitKind == "join" && x.NodeId == t.NodeId && x.ParentId == t.ParentId)
                            .Select(x => forkKeys.GetValueOrDefault(x.Id) ?? x.ForkKey).ToHashSet();
                        var candidates = source is null || !target.Nodes.ContainsKey(source)
                            ? []
                            : newNode.Incoming.Where(f => !taken.Contains(f) && target.Flows.TryGetValue(f, out var nf) && (nf.Source == source || target.CanReach(source, nf.Source))).ToList();
                        if (candidates.Count == 1) forkKeys[t.Id] = candidates[0];
                        else problem = $"شاخه‌ای که پرونده با آن به دروازهٔ «{newNode.DisplayName}» رسیده در نسخهٔ {input.TargetVersion} به این دروازه نمی‌رسد؛ نسخه یا نگاشت دیگری انتخاب کنید.";
                    }
                }
                if (problem is not null) errors.Add(problem);
                steps.Add(new MigrationStep(t.Id, t.NodeId, oldNode.DisplayName, to, newNode?.DisplayName, problem));
            }
            if (errors.Count > 0 || input.DryRun) return new MigrationResult(errors.Count == 0, false, from, input.TargetVersion, steps, errors);
            try { await run.Migrate(inst, targetId, target, steps.ToDictionary(s => s.TokenId, s => s.To), forkKeys); }
            catch (EngineFault f) { throw new ApiException(422, "migration", "انتقال پرونده ممکن نشد: " + f.Message); }
            await audit.Write(who, "process.instance_migrated", "instance", instanceId.ToString(),
                new { from, to = input.TargetVersion, mapping = map.Select(kv => new { from = kv.Key, to = kv.Value }), inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
            return new MigrationResult(true, true, from, input.TargetVersion, steps, errors);
        }, ct);

    private static bool Compatible(FlowNode a, FlowNode b) =>
        a.Type == b.Type || a.Type is NodeTypes.UserTask or NodeTypes.ManualTask && b.Type is NodeTypes.UserTask or NodeTypes.ManualTask;
}

public sealed partial class EngineRun
{
    /// <summary>Re-points the live tokens of an instance to nodes of another version (catch timers keep their due time; boundary events
    /// and the events behind event-based gateways are re-armed from the target version; join-waiting tokens get the flow they now arrive by).</summary>
    internal async Task Migrate(InstanceState inst, Guid versionId, ProcessModel target, Dictionary<Guid, string> mapping, IReadOnlyDictionary<Guid, string> forkKeys)
    {
        foreach (var (tokenId, to) in mapping)
        {
            var t = inst.Tokens[tokenId];
            var old = t.NodeId;
            if (forkKeys.TryGetValue(tokenId, out var fk))
            {
                t.ForkKey = fk;
                t.Dirty = true;
            }
            if (t.WaitKind == "event")
            {
                // subscriptions of a gateway are keyed by the events behind it, not by the gateway
                t.NodeId = to;
                t.Dirty = true;
                await ArmEventGateway(inst, t, target.Node(to), target, migrating: true);
                continue;
            }
            await C.ExecuteAsync(Tx.Cmd("update bpm.timers set node_id = @to where token_id = @id and status = 'waiting' and kind = 'catch'", new { id = t.Id, to }, Ct));
            await C.ExecuteAsync(Tx.Cmd("update bpm.subscriptions set node_id = @to where token_id = @id and node_id = @old", new { id = t.Id, to, old }, Ct));
            var jobs = (await C.QueryAsync<Guid?>(Tx.Cmd("update bpm.timers set status = 'cancelled' where token_id = @id and status = 'waiting' and kind = 'boundary' returning job_id", new { id = t.Id }, Ct)))
                .Where(j => j is not null).Select(j => j!.Value).ToArray();
            if (jobs.Length > 0) await C.ExecuteAsync(Tx.Cmd("update core.jobs set status = 'cancelled', finished_at = now() where id = any(@jobs) and status = 'queued'", new { jobs }, Ct));
            await C.ExecuteAsync(Tx.Cmd("delete from bpm.subscriptions where token_id = @id and node_id <> @to", new { id = t.Id, to }, Ct));
            await C.ExecuteAsync(Tx.Cmd("update bpm.tasks set node_id = @to where token_id = @id and status in ('open', 'waiting')", new { id = t.Id, to }, Ct));
            // the incident a step raised without stopping its token (an escalation that reached nobody) stays at the step
            await C.ExecuteAsync(Tx.Cmd("""
                update bpm.incidents x set node_id = @to from bpm.tasks k
                where x.instance_id = @instance and x.token_id is null and x.resolved_at is null and x.details->>'taskId' = k.id::text
                  and k.token_id = @id and k.status in ('open', 'waiting')
                """, new { id = t.Id, to, instance = inst.Row.Id }, Ct));
            t.NodeId = to;
            t.Dirty = true;
            // the same arming as a new activity: message boundaries listen on their correlationKey, not the business key
            if (t.D["armed"].B() && target.Node(to).IsActivity && !t.IsMiChild) await ArmBoundaries(inst, t, target.Node(to), target);
        }
        inst.Row.VersionId = versionId;
        inst.Model = target;
        inst.Dirty = true;
    }
}
