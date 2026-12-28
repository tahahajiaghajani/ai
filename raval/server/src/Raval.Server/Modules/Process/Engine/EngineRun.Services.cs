using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Jobs;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Dmn;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

public sealed partial class EngineRun
{
    private static readonly HashSet<string> Builtins = ["initiator", "instanceId", "caseNumber", "businessKey", "loopCounter", "nrOfInstances", "nrOfCompletedInstances", "nrOfActiveInstances"];

    // ------------------------------------------------------------------------------------------ service / send task
    private async Task ServiceTaskNode(InstanceState inst, TokenRow t, FlowNode node)
    {
        var c = node.Obj("connector");
        if (c is null)
        {
            if (node.Type == NodeTypes.SendTask && !string.IsNullOrWhiteSpace(node.MessageName))
            {
                await SendMessage(inst, t, node, node.MessageName!);
                Leave(inst, t);
                return;
            }
            throw new EngineFault($"برای «{node.DisplayName}» اتصال (کانکتور) تعریف نشده است.", "connector");
        }
        if (ExternalConnectors.IsExternal(c["type"].S()) || c["async"].B())
        {
            await Wait(inst, t, "service");
            await EnqueueService(inst, t, node);
            return;
        }
        Merge(inst, await LocalConnector(inst, t, node, c));
        Leave(inst, t);
    }

    /// <summary>Queues the call of a service task. The token keeps the job's id (<see cref="ServiceJobKey"/>): only that job
    /// calls the service for it — a job queued earlier for the same wait (a deferred AI task when the case was suspended
    /// and resumed) finds itself replaced and calls nothing.</summary>
    public async Task EnqueueService(InstanceState inst, TokenRow t, FlowNode node)
    {
        var connector = node.Obj("connector");
        var retries = connector?["retries"].I() ?? (await _e.Settings.Get<ProcessSettings>(Ct)).ConnectorRetries;
        // a model call waits in the AI queue (behind people at the assistant; not at all under memory pressure): it runs in
        // the AI lane, so the engine lane's few workers stay free for timers, SLA, continuations and automations
        var job = connector?["type"].S() == "ai"
            ? await _e.Enqueue(Tx, AiServiceTaskJob.KindName, new { instanceId = inst.Row.Id, tokenId = t.Id }, Now, null, Ct, Math.Clamp(retries, 1, 20), Lanes.Ai)
            : await _e.Enqueue(Tx, "bpm.service", new { instanceId = inst.Row.Id, tokenId = t.Id }, Now, null, Ct, Math.Clamp(retries, 1, 20));
        t.D[ServiceJobKey] = job.ToString();
        t.Dirty = true;
    }

    /// <summary>Token data: the job that calls the service the token waits for.</summary>
    public const string ServiceJobKey = "serviceJob";

    /// <summary>Withdraws the queued call of a service task (a suspended case: Resume queues it again).</summary>
    public async Task CancelServiceJob(TokenRow t)
    {
        if (t.Data?[ServiceJobKey].G() is { } job)
            await C.ExecuteAsync(Tx.Cmd("update core.jobs set status = 'cancelled', finished_at = now() where id = @job and status = 'queued'", new { job }, Ct));
    }

    /// <summary>Connectors that run inside the transaction: set variables, decision table, notification, form record.</summary>
    public async Task<JsonObject> LocalConnector(InstanceState inst, TokenRow t, FlowNode node, JsonObject c)
    {
        var vars = VarsFor(inst, t);
        switch (c["type"].S())
        {
            case "setVariables":
            {
                var result = new JsonObject();
                var scope = new Dictionary<string, JsonNode?>(vars);
                foreach (var a in c["assignments"] as JsonArray ?? [])
                {
                    var target = a?["target"].S();
                    if (target is null || !JsonVars.IsIdentifier(target)) continue;
                    var expr = a?["expression"].S();
                    var v = string.IsNullOrWhiteSpace(expr) ? a?["value"]?.DeepClone() : Eval(expr, scope, $"مقدار «{target}» در «{node.DisplayName}»")?.DeepClone();
                    result[target] = v;
                    scope[target] = v?.DeepClone();
                }
                return result;
            }
            case "dmn":
                return await Decide(inst, t, c["decisionKey"].S(), c["resultVariable"].S(), c["spreadOutputs"].B());
            case "notification":
            {
                var title = SafeRender(c["title"].S(), vars) ?? node.DisplayName;
                var body = SafeRender(c["body"].S(), vars);
                var link = SafeRender(c["link"].S(), vars) ?? $"/instances/{inst.Row.Id}";
                var users = await Targets(inst, t, c["to"]);
                foreach (var u in users) await Notify(u, "process.notification", title, body, link, inst.Row.Id);
                return c["resultVariable"].S() is { } rv && JsonVars.IsIdentifier(rv) ? new JsonObject { [rv] = users.Count } : [];
            }
            case "formRecord":
                return await SaveFormRecord(inst, t, node, c, vars);
            default:
                throw new EngineFault($"نوع اتصال «{c["type"].S()}» در «{node.DisplayName}» شناخته نیست.", "connector");
        }
    }

    private string? SafeRender(string? template, IReadOnlyDictionary<string, JsonNode?> vars)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        try { return Templates.Render(template, vars, _e.Expressions); }
        catch (ExpressionException e) { throw new EngineFault("قالب متن: " + e.Message, "expression"); }
    }

    /// <summary>Recipients: principals ({type,id}), "initiator", "participants", "assignees" or an expression returning user ids.</summary>
    private async Task<List<Guid>> Targets(InstanceState inst, TokenRow t, JsonNode? spec)
    {
        var users = new HashSet<Guid>();
        if (spec is JsonArray arr)
        {
            var principals = new JsonArray();
            foreach (var p in arr)
            {
                switch (p.S())
                {
                    case "initiator" when p is JsonValue:
                        if (inst.Row.InitiatorId is { } i) users.Add(i);
                        continue;
                    case "participants" when p is JsonValue:
                        users.UnionWith(await C.QueryAsync<Guid>(Tx.Cmd("select distinct user_id from bpm.participants where instance_id = @id", new { id = inst.Row.Id }, Ct)));
                        continue;
                    case "assignees" when p is JsonValue:
                        users.UnionWith((await C.QueryAsync<Guid?>(Tx.Cmd("select assignee_id from bpm.tasks where instance_id = @id and status in ('open', 'waiting')", new { id = inst.Row.Id }, Ct)))
                            .Where(x => x is not null).Select(x => x!.Value));
                        continue;
                }
                if (p is JsonObject o) principals.Add(o.DeepClone());
            }
            if (principals.Count > 0) users.UnionWith(await AssignmentResolver.ExpandUsers(Tx, principals, Ct));
        }
        else if (spec.S() is { } expr && !string.IsNullOrWhiteSpace(expr))
        {
            var v = Eval(expr, VarsFor(inst, t), "گیرندگان اعلان");
            var ids = (v is JsonArray a ? a.Select(x => x.G()) : [v.G()]).Where(g => g is not null).Select(g => g!.Value).ToArray();
            users.UnionWith(await C.QueryAsync<Guid>(Tx.Cmd("select id from iam.users where id = any(@ids) and status = 'active'", new { ids }, Ct)));
        }
        return [.. users];
    }

    private async Task<JsonObject> SaveFormRecord(InstanceState inst, TokenRow t, FlowNode node, JsonObject c, Dictionary<string, JsonNode?> vars)
    {
        var forms = _e.Forms ?? throw new EngineFault("ماژول فرم‌ها در دسترس نیست؛ ثبت رکورد ممکن نشد.", "form");
        var key = c["formKey"].S() ?? throw new EngineFault($"فرم اتصال «{node.DisplayName}» مشخص نیست.", "form");
        var def = await forms.GetFormByKey(key, c["version"].I(), Ct) ?? throw new EngineFault($"فرم «{key}» پیدا نشد یا منتشر نشده است.", "form");
        var data = new JsonObject();
        switch (c["mapping"])
        {
            case JsonArray list:
                foreach (var m in list)
                {
                    var field = m?["field"].S();
                    var expr = m?["expression"].S();
                    if (field is null || expr is null) continue;
                    data[field] = Eval(expr, vars, $"مقدار فیلد «{field}»")?.DeepClone();
                }
                break;
            case JsonObject map:
                foreach (var (field, e) in map)
                    if (e.S() is { } expr) data[field] = Eval(expr, vars, $"مقدار فیلد «{field}»")?.DeepClone();
                break;
            default:
                foreach (var f in forms.Fields(def.Schema))
                    if (vars.TryGetValue(f.Key, out var v) && v is not null) data[f.Key] = v.DeepClone();
                break;
        }
        Guid? recordId = null;
        if (c["mode"].S() == "update")
            recordId = JsonExt.Path(vars, c["recordIdVariable"].S() ?? "recordId").G() ?? throw new EngineFault("شناسهٔ رکوردِ به‌روزرسانی در متغیرها پیدا نشد.", "form");
        var saved = await forms.Save(Tx, UserContext.System(), def.Id, def.Version, recordId, data,
            new RecordSaveOptions(Status: "submitted", ProcessInstanceId: inst.Row.Id, SkipPermissionCheck: true), Ct);
        var rv = c["resultVariable"].S() is { } r && JsonVars.IsIdentifier(r) ? r : "recordId";
        return new JsonObject { [rv] = saved.RecordId.ToString(), [rv + "Number"] = saved.Number };
    }

    // ------------------------------------------------------------------------------------------ script & business rule
    private void ScriptTaskNode(InstanceState inst, TokenRow t, FlowNode node)
    {
        var vars = VarsFor(inst, t);
        var obj = new JsonObject();
        foreach (var (k, v) in vars) obj[k] = v?.DeepClone();
        JsonObject updated;
        try { updated = _e.Expressions.RunScript(node.Script ?? "", obj); }
        catch (ExpressionException e) { throw new EngineFault($"اسکریپت «{node.DisplayName}»: {e.Message}", "script"); }
        var locals = new HashSet<string>();
        for (var x = t; x is not null; x = x.ParentId is { } p && inst.Tokens.TryGetValue(p, out var pt) ? pt : null)
            if (x.Vars is { } lv) foreach (var (k, _) in lv) locals.Add(k);
        var changes = new JsonObject();
        foreach (var (k, v) in updated)
        {
            if (Builtins.Contains(k) || locals.Contains(k)) continue;
            if (inst.Vars.TryGetPropertyValue(k, out var old) && JsonNode.DeepEquals(old, v)) continue;
            changes[k] = v?.DeepClone();
        }
        Merge(inst, changes);
        Leave(inst, t);
    }

    private async Task BusinessRule(InstanceState inst, TokenRow t, FlowNode node)
    {
        Merge(inst, await Decide(inst, t, node.Str("decisionKey"), node.Str("resultVariable"), node.Bool("spreadOutputs")));
        Leave(inst, t);
    }

    /// <summary>
    /// Evaluates a decision table by key; the result goes to resultVariable (default "decision"), outputs spread on request.
    /// The table is the one the case's process version was published with, at the version it had then (bpm.process_decisions,
    /// <see cref="DecisionPins"/>): an edit of the table reaches versions published after it, never a running case. The step
    /// records the table, that version and the rules that matched (numbered from 1) in its activity row.
    /// A version published before tables were pinned whose table was gone at the upgrade (0251 pins only the tables it
    /// finds) is pinned when it first decides once the table is back, to its version then — as the upgrade pinned the
    /// others: a table of the process's workspace first. Versions published since are pinned at publish (or not published).
    /// </summary>
    private async Task<JsonObject> Decide(InstanceState inst, TokenRow t, string? key, string? resultVariable, bool spread)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new EngineFault("جدول تصمیم مشخص نیست.", "decision");
        var table = await PinnedDecision(inst, key, anyWorkspace: true);
        if (table.Id == Guid.Empty) throw new EngineFault($"جدول تصمیم «{key}» برای این نسخهٔ فرایند ثبت نشده است.", "decision");
        var def = DecisionDefinition.From(JsonNode.Parse(table.Definition));
        var result = DecisionEngine.Evaluate(def, VarsFor(inst, t), _e.Expressions);
        if (t.ActivityId is { } activity)
        {
            // what decided: never the inputs or outputs (they are case data, read through the forms' rules)
            var record = new JsonObject
            {
                ["decision"] = new JsonObject
                {
                    ["key"] = key, ["id"] = table.Id, ["name"] = table.Name, ["version"] = table.Version, ["hitPolicy"] = result.HitPolicy,
                    ["matchedRules"] = new JsonArray(result.MatchedRules.Select(r => (JsonNode?)JsonValue.Create(r + 1)).ToArray()),
                },
            };
            await C.ExecuteAsync(Tx.Cmd("update bpm.activity_log set data = coalesce(data, '{}'::jsonb) || @record where id = @activity",
                new { record = new Jsonb(record), activity }, Ct));
        }
        var rv = resultVariable is not null && JsonVars.IsIdentifier(resultVariable) ? resultVariable : "decision";
        var vars = new JsonObject { [rv] = result.Value?.DeepClone() };
        if (spread)
        {
            // each output column into its own variable: a one-output table's result is the bare value, so the names come from
            // the matched rule's outputs (single-result policies) or the table's one output column (an aggregate); lists of
            // results (collect, rule/output order) have nothing to spread
            var named = result.Value as JsonObject
                ?? (result.HitPolicy is "UNIQUE" or "FIRST" or "ANY" or "PRIORITY" && result.Outputs.Count > 0 ? result.Outputs[0] : null)
                ?? (def.Outputs.Count == 1 && result.Value is not JsonArray ? new JsonObject { [def.Outputs[0].Name] = result.Value?.DeepClone() } : null);
            if (named is not null)
                foreach (var (k, v) in named) if (JsonVars.IsIdentifier(k)) vars[k] = v?.DeepClone();
        }
        return vars;
    }

    /// <summary>
    /// The table the case's process version decides with under <paramref name="key"/>, at its pinned version (see
    /// <see cref="Decide"/>; <c>Id</c> empty: none). A key the version has no pin for is pinned at its first use to the
    /// table the process's workspace has then — another workspace's only for a step's table (<paramref name="anyWorkspace"/>,
    /// as the upgrade that brought pins did): a case's due table set in the process settings is never another workspace's.
    /// </summary>
    internal async Task<(Guid Id, string Name, int Version, string Definition)> PinnedDecision(InstanceState inst, string key, bool anyWorkspace)
    {
        var versionId = inst.Row.VersionId;
        Task<(Guid Id, string Name, int Version, string Definition)> Pinned() => C.QueryFirstOrDefaultAsync<(Guid Id, string Name, int Version, string Definition)>(Tx.Cmd("""
            select d.id, d.name, v.version, v.definition::text
            from bpm.process_decisions pd
            join bpm.decision_versions v on v.decision_id = pd.decision_id and v.version = pd.decision_version
            join bpm.decisions d on d.id = pd.decision_id
            where pd.version_id = @versionId and pd.decision_key = @key
            """, new { versionId, key }, Ct));
        var table = await Pinned();
        if (table.Id == Guid.Empty)
        {
            // the table row is share-locked until the run commits: an edit or a delete at the same time waits, then sees the pin
            await C.ExecuteAsync(Tx.Cmd("""
                with d as (
                  select id, version from bpm.decisions
                  where key = @key and deleted_at is null and (@anyWorkspace or workspace_id = @workspaceId)
                  order by (workspace_id = @workspaceId) desc nulls last, updated_at desc, id desc
                  limit 1 for share
                )
                insert into bpm.process_decisions (version_id, decision_key, decision_id, decision_version)
                select @versionId, @key, id, version from d
                on conflict do nothing
                """, new { versionId, key, workspaceId = inst.Process.WorkspaceId, anyWorkspace }, Ct));
            table = await Pinned();
        }
        return table;
    }

    // ------------------------------------------------------------------------------------------ messages & signals
    /// <summary>Messages to other instances go through a job (no locks across call trees).</summary>
    private async Task SendMessage(InstanceState inst, TokenRow t, FlowNode node, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new EngineFault($"«{node.DisplayName}» نام پیام ندارد.");
        await _e.Enqueue(Tx, "bpm.message", new
        {
            name, correlationKey = CorrelationKey(inst, t, node), variables = OutgoingVariables(inst, node), sourceInstanceId = inst.Row.Id,
        }, Now, null, Ct, 6);
    }

    private async Task SendSignal(InstanceState inst, TokenRow t, FlowNode node, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new EngineFault($"«{node.DisplayName}» نام سیگنال ندارد.");
        await _e.Enqueue(Tx, "bpm.signal", new { name, variables = OutgoingVariables(inst, node), sourceInstanceId = inst.Row.Id }, Now, null, Ct, 3);
    }

    private static JsonObject OutgoingVariables(InstanceState inst, FlowNode node)
    {
        var result = new JsonObject();
        var spec = node.Config["variables"];
        if (spec.S() == "all")
        {
            foreach (var (k, v) in inst.Vars) if (k != "tasks") result[k] = v?.DeepClone();
        }
        else if (spec is JsonArray names)
            foreach (var n in names)
                if (n.S() is { } name && inst.Vars.TryGetPropertyValue(name, out var v)) result[name] = v?.DeepClone();
        return result;
    }

    /// <summary>A message or signal arrived for a waiting token (catch event, receive task, boundary or event-based gateway).</summary>
    public async Task Deliver(InstanceState inst, Guid tokenId, string nodeId, JsonObject? vars)
    {
        if (!inst.Tokens.TryGetValue(tokenId, out var t) || !t.Live) return;
        var node = inst.Model.Node(nodeId);
        if (t.WaitKind == "event")
        {
            await TriggerEventGateway(inst, t, nodeId, vars);
            return;
        }
        if (node.Type == NodeTypes.BoundaryEvent)
        {
            await TriggerBoundary(inst, t, node, vars);
            return;
        }
        if (t.NodeId != nodeId || t.WaitKind is not ("message" or "signal")) return;
        Merge(inst, vars);
        t.Status = "active";
        t.Dirty = true;
        Leave(inst, t);
    }

    /// <summary>A timer of this instance is due; <paramref name="at"/>: the moment it stands for (when its job was due).</summary>
    public async Task FireTimer(InstanceState inst, Guid tokenId, string nodeId, string kind, string? cycle, DateTime? at = null)
    {
        if (!inst.Tokens.TryGetValue(tokenId, out var t) || !t.Live) return;
        var node = inst.Model.Node(nodeId);
        switch (kind)
        {
            case "catch" when t.WaitKind == "timer" && t.NodeId == nodeId:
                t.Status = "active";
                t.Dirty = true;
                Leave(inst, t);
                break;
            case "event" when t.WaitKind == "event":
                await TriggerEventGateway(inst, t, nodeId, null);
                break;
            case "boundary":
                if (!node.CancelActivity && cycle is not null) await CreateTimer(inst, t, node, "boundary", cycle);
                await TriggerBoundary(inst, t, node, null, node.CancelActivity ? new Closing(at ?? Now, node.DisplayName) : null);
                break;
        }
    }

    /// <summary>Retries the step of an incident: a service call is queued again, other steps run again.</summary>
    public async Task RetryIncident(InstanceState inst, TokenRow t, string kind)
    {
        var phase = t.D["phase"].S() ?? "enter";
        t.D.Remove("phase");
        t.D.Remove("prevWait");
        var node = inst.Model.Node(t.NodeId);
        // only a service call is queued again; anything else (a call activity whose called case was cancelled …) runs its step again
        if (phase == "service" && node.Type is NodeTypes.ServiceTask or NodeTypes.SendTask)
        {
            await Wait(inst, t, "service");
            await EnqueueService(inst, t, node);
            return;
        }
        // a step that failed while being entered starts again from nothing: tasks it may have left open are withdrawn first
        if (phase != "leave") await CancelTasksOf(inst, t, "تکرار مرحله پس از رفع خطا");
        t.Status = "active";
        t.WaitKind = null;
        t.Dirty = true;
        if (phase == "leave") Leave(inst, t);
        else Enter(inst, t);
    }
}
