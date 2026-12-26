using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.Modules.Bpm.Model;

/// <summary>BPMN element types the engine knows (local names of the BPMN 2.0 XML elements).</summary>
public static class NodeTypes
{
    public const string StartEvent = "startEvent";
    public const string EndEvent = "endEvent";
    public const string IntermediateCatchEvent = "intermediateCatchEvent";
    public const string IntermediateThrowEvent = "intermediateThrowEvent";
    public const string BoundaryEvent = "boundaryEvent";
    public const string Task = "task";
    public const string UserTask = "userTask";
    public const string ManualTask = "manualTask";
    public const string ServiceTask = "serviceTask";
    public const string ScriptTask = "scriptTask";
    public const string SendTask = "sendTask";
    public const string ReceiveTask = "receiveTask";
    public const string BusinessRuleTask = "businessRuleTask";
    public const string SubProcess = "subProcess";
    public const string CallActivity = "callActivity";
    public const string ExclusiveGateway = "exclusiveGateway";
    public const string ParallelGateway = "parallelGateway";
    public const string InclusiveGateway = "inclusiveGateway";
    public const string EventBasedGateway = "eventBasedGateway";

    public static readonly HashSet<string> Supported =
    [
        StartEvent, EndEvent, IntermediateCatchEvent, IntermediateThrowEvent, BoundaryEvent, Task, UserTask, ManualTask, ServiceTask,
        ScriptTask, SendTask, ReceiveTask, BusinessRuleTask, SubProcess, CallActivity, ExclusiveGateway, ParallelGateway, InclusiveGateway,
        EventBasedGateway,
    ];

    /// <summary>Elements recognised but not executable (lint error).</summary>
    public static readonly HashSet<string> Unsupported = ["complexGateway", "transaction", "adHocSubProcess", "subChoreography", "callChoreography", "choreographyTask"];

    public static bool IsActivity(string t) => t is Task or UserTask or ManualTask or ServiceTask or ScriptTask or SendTask or ReceiveTask or BusinessRuleTask or SubProcess or CallActivity;
    public static bool IsGateway(string t) => t is ExclusiveGateway or ParallelGateway or InclusiveGateway or EventBasedGateway;
    public static bool IsEvent(string t) => t is StartEvent or EndEvent or IntermediateCatchEvent or IntermediateThrowEvent or BoundaryEvent;

    public static string Label(string t) => t switch
    {
        StartEvent => "رویداد شروع",
        EndEvent => "رویداد پایان",
        IntermediateCatchEvent => "رویداد میانی (انتظار)",
        IntermediateThrowEvent => "رویداد میانی (ارسال)",
        BoundaryEvent => "رویداد مرزی",
        UserTask => "کار کاربر",
        ManualTask => "کار دستی",
        ServiceTask => "کار سرویس",
        ScriptTask => "کار اسکریپت",
        SendTask => "ارسال پیام",
        ReceiveTask => "دریافت پیام",
        BusinessRuleTask => "قاعدهٔ کسب‌وکار",
        SubProcess => "زیرفرایند",
        CallActivity => "فراخوانی فرایند",
        ExclusiveGateway => "دروازهٔ انحصاری",
        ParallelGateway => "دروازهٔ موازی",
        InclusiveGateway => "دروازهٔ فراگیر",
        EventBasedGateway => "دروازهٔ رویدادمحور",
        _ => "کار",
    };
}

public static class EventKinds
{
    public const string None = "none";
    public const string Timer = "timer";
    public const string Message = "message";
    public const string Signal = "signal";
    public const string Error = "error";
    public const string Terminate = "terminate";
    public const string Escalation = "escalation";
    public const string Link = "link";
    public const string Conditional = "conditional";
    public const string Compensate = "compensate";
    public const string Cancel = "cancel";
}

/// <summary>
/// The executable model of one published process version (stored as JSON in process_versions.model). Built by
/// <see cref="BpmnParser"/> from the BPMN XML; immutable once published.
/// </summary>
public sealed class ProcessModel
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>Every flow node of the process, sub-process content included (BPMN ids are unique per file).</summary>
    public Dictionary<string, FlowNode> Nodes { get; set; } = [];
    public Dictionary<string, SequenceFlow> Flows { get; set; } = [];
    public Dictionary<string, LaneDef> Lanes { get; set; } = [];
    /// <summary>Process-level raval configuration (numbering, title template, due, sensitive variables).</summary>
    public JsonObject Config { get; set; } = [];

    public FlowNode Node(string id) => Nodes.TryGetValue(id, out var n) ? n : throw new InvalidOperationException($"node '{id}' not in the model");
    public SequenceFlow Flow(string id) => Flows.TryGetValue(id, out var f) ? f : throw new InvalidOperationException($"flow '{id}' not in the model");

    /// <summary>Nodes directly inside a scope (null = the process itself, otherwise a sub-process id).</summary>
    public IEnumerable<FlowNode> InScope(string? scope) => Nodes.Values.Where(n => n.Scope == scope);

    /// <summary>The none start events of a scope (where a scope's tokens begin).</summary>
    public List<FlowNode> NoneStarts(string? scope) =>
        InScope(scope).Where(n => n.Type == NodeTypes.StartEvent && (n.Event is null || n.Event.Kind == EventKinds.None)).ToList();

    public IEnumerable<FlowNode> BoundariesOf(string activityId) =>
        Nodes.TryGetValue(activityId, out var a) ? a.Boundaries.Select(Node) : [];

    /// <summary>Serializer of models: camelCase properties, BPMN ids as dictionary keys untouched, nulls kept (queries test them).</summary>
    public static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString,
    };

    public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);
    public static ProcessModel FromJson(string json) => JsonSerializer.Deserialize<ProcessModel>(json, JsonOptions) ?? new ProcessModel();
    public static ProcessModel FromJson(JsonNode node) => node.Deserialize<ProcessModel>(JsonOptions) ?? new ProcessModel();

    /// <summary>
    /// Whether a task at <paramref name="at"/> may send its case back to the step <paramref name="target"/> («برگشت»): the
    /// step comes before it on the process's way forward (<see cref="Precedes"/>), and going back there cannot strand the
    /// case at a parallel join (<see cref="CanReturn"/>).
    /// </summary>
    public bool IsReturnTarget(string target, string at) => Precedes(target, at) && CanReturn(target, at);

    /// <summary>
    /// Whether <paramref name="from"/> comes before <paramref name="to"/> on the process's way forward: a path of sequence
    /// flows, boundary events and links leads from one to the other without going round a loop — without a flow back to a
    /// step the way from a start event has already passed (a rework loop's way back). A case sent back to such a step comes
    /// forward to <paramref name="to"/> again. A step of a side path that ends elsewhere (a reminder after a non-interrupting
    /// timer) does not come before it, nor does a step after it that leads back to it only round a loop — sending the case
    /// there would skip the steps in between, <paramref name="to"/> itself among them.
    /// </summary>
    public bool Precedes(string from, string to)
    {
        if (from == to) return false;
        var back = BackFlows();
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id)) continue;
            foreach (var next in Next(id))
            {
                if (back.Contains((id, next))) continue;
                if (next == to) return true;
                stack.Push(next);
            }
        }
        return false;
    }

    private HashSet<(string From, string To)>? _backFlows;

    /// <summary>
    /// The ways back of the process's loops: the moves (flow, boundary event, link) into a step that the way to it from a
    /// start event is still on (a depth-first walk from the start events, then from whatever they do not reach). Computed
    /// once per model; models are immutable once published.
    /// </summary>
    private HashSet<(string From, string To)> BackFlows()
    {
        if (_backFlows is { } known) return known;
        var back = new HashSet<(string, string)>();
        var state = new Dictionary<string, bool>(); // true: on the current path; false: done
        var roots = Nodes.Values.Where(n => n.Type == NodeTypes.StartEvent).Select(n => n.Id).Concat(Nodes.Keys).ToList();
        foreach (var root in roots)
        {
            if (state.ContainsKey(root)) continue;
            state[root] = true;
            var path = new Stack<(string Node, IEnumerator<string> Next)>();
            path.Push((root, Next(root).GetEnumerator()));
            while (path.Count > 0)
            {
                var (node, next) = path.Peek();
                if (!next.MoveNext())
                {
                    state[node] = false;
                    path.Pop();
                    continue;
                }
                var target = next.Current;
                if (!state.TryGetValue(target, out var onPath))
                {
                    state[target] = true;
                    path.Push((target, Next(target).GetEnumerator()));
                }
                else if (onPath) back.Add((node, target));
            }
        }
        return _backFlows = back;
    }

    /// <summary>Where a token goes from a node: the targets of its flows, its boundary events, the catch events its link throws to.</summary>
    private IEnumerable<string> Next(string id)
    {
        if (!Nodes.TryGetValue(id, out var n)) yield break;
        foreach (var f in n.Outgoing)
            if (Flows.TryGetValue(f, out var flow)) yield return flow.Target;
        foreach (var b in n.Boundaries) yield return b;
        if (n.Type == NodeTypes.IntermediateThrowEvent && n.Event is { Kind: EventKinds.Link } link)
            foreach (var c in InScope(n.Scope).Where(x => x.Type == NodeTypes.IntermediateCatchEvent && x.Event?.Kind == EventKinds.Link && x.Event.LinkName == link.LinkName))
                yield return c.Id;
    }

    /// <summary>
    /// Whether a token moved back to <paramref name="from"/> reaches <paramref name="to"/> again without arriving alone at a
    /// parallel join (whose other branches are gone, so it would wait forever): every parallel join on the way must come
    /// after a parallel split on the way. True when no sequence flow leads there (link events …): no join waits then. Only
    /// one half of a return's check: <see cref="IsReturnTarget"/>.
    /// </summary>
    public bool CanReturn(string from, string to)
    {
        if (!CanReach(from, to)) return true;
        var seen = new HashSet<(string, int)>();
        var stack = new Stack<(string Node, int Open)>();
        stack.Push((from, 0));
        while (stack.Count > 0)
        {
            var (id, open) = stack.Pop();
            if (!seen.Add((id, open)) || !Nodes.TryGetValue(id, out var n)) continue;
            foreach (var next in n.Outgoing.Select(f => Flows.TryGetValue(f, out var flow) ? flow.Target : null).Concat(n.Boundaries))
            {
                if (next is null) continue;
                if (next == to) return true;
                if (!Nodes.TryGetValue(next, out var t)) continue;
                var o = open;
                if (t.Type == NodeTypes.ParallelGateway)
                {
                    if (t.Incoming.Count > 1)
                    {
                        if (o == 0) continue; // a join reached by this token alone
                        o--;
                    }
                    if (t.Outgoing.Count > 1) o = Math.Min(o + 1, 20);
                }
                stack.Push((next, o));
            }
        }
        return false;
    }

    /// <summary>Whether <paramref name="target"/> is reachable from <paramref name="from"/> following sequence flows and boundary
    /// events, within the scope (not through <paramref name="avoid"/>).</summary>
    public bool CanReach(string from, string target, string? avoid = null)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id) || !Nodes.TryGetValue(id, out var n)) continue;
            foreach (var f in n.Outgoing)
            {
                if (!Flows.TryGetValue(f, out var flow)) continue;
                if (flow.Target == target) return true;
                if (flow.Target != avoid) stack.Push(flow.Target);
            }
            foreach (var b in n.Boundaries) if (b != avoid) stack.Push(b);
        }
        return false;
    }
}

public sealed class FlowNode
{
    public string Id { get; set; } = "";
    public string Type { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>Enclosing sub-process id (null at the process level).</summary>
    public string? Scope { get; set; }
    public List<string> Incoming { get; set; } = [];
    public List<string> Outgoing { get; set; } = [];
    public string? DefaultFlow { get; set; }
    public EventDef? Event { get; set; }
    /// <summary>Boundary events: the activity they are attached to.</summary>
    public string? AttachedTo { get; set; }
    public bool CancelActivity { get; set; } = true;
    /// <summary>Activities: their boundary event ids.</summary>
    public List<string> Boundaries { get; set; } = [];
    public MultiInstanceDef? MultiInstance { get; set; }
    /// <summary>Run in a job before entering (asynchronous continuation).</summary>
    public bool AsyncBefore { get; set; }
    public string? Lane { get; set; }
    public string? Script { get; set; }
    public string? ScriptFormat { get; set; }
    /// <summary>Call activity: the called process key; send/receive tasks: the message name.</summary>
    public string? CalledElement { get; set; }
    public string? MessageName { get; set; }
    public bool TriggeredByEvent { get; set; }
    /// <summary>raval:config of the element (form, field states, assignment, due, connector, …).</summary>
    public JsonObject Config { get; set; } = [];

    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? NodeTypes.Label(Type) : Name!;
    public bool IsActivity => NodeTypes.IsActivity(Type);

    public string? Str(string key) => Config[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
    public bool Bool(string key) => Config[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
    public JsonObject? Obj(string key) => Config[key] as JsonObject;
    public JsonArray? Arr(string key) => Config[key] as JsonArray;
}

public sealed class EventDef
{
    public string Kind { get; set; } = EventKinds.None;
    public TimerDef? Timer { get; set; }
    public string? MessageName { get; set; }
    public string? SignalName { get; set; }
    /// <summary>Error events: the error code (null on a boundary = catch every error).</summary>
    public string? ErrorCode { get; set; }
    public string? ErrorName { get; set; }
    public string? LinkName { get; set; }
}

public sealed class TimerDef
{
    /// <summary>duration | date | cycle | cron</summary>
    public string Type { get; set; } = "duration";
    public string Value { get; set; } = "";
    /// <summary>Durations count working time of the business calendar.</summary>
    public bool BusinessTime { get; set; }
}

public sealed class MultiInstanceDef
{
    public bool Sequential { get; set; }
    /// <summary>Expression for the number of instances (when there is no collection).</summary>
    public string? Cardinality { get; set; }
    /// <summary>Expression returning an array; one instance per item.</summary>
    public string? Collection { get; set; }
    public string? ElementVariable { get; set; }
    public string? CompletionCondition { get; set; }
    /// <summary>Variable that receives one entry per completed instance ({item, outcome, by}).</summary>
    public string? OutputCollection { get; set; }
}

public sealed class SequenceFlow
{
    public string Id { get; set; } = "";
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>JavaScript condition (conditionExpression; ${…} wrappers removed).</summary>
    public string? Expression { get; set; }
    /// <summary>Condition-language condition (raval:config {"condition": …}, edited with the condition builder).</summary>
    public JsonNode? Condition { get; set; }

    public bool HasCondition => !string.IsNullOrWhiteSpace(Expression) || (Condition is not null && !Raval.Core.Conditions.Condition.IsEmpty(Condition));
}

public sealed class LaneDef
{
    public string Id { get; set; } = "";
    public string? Name { get; set; }
    public JsonObject Config { get; set; } = [];
    public List<string> NodeIds { get; set; } = [];
}

/// <summary>A problem found while parsing or linting a model.</summary>
public sealed record LintIssue(string Severity, string Code, string Message, string? ElementId = null)
{
    public static LintIssue Error(string code, string message, string? element = null) => new("error", code, message, element);
    public static LintIssue Warning(string code, string message, string? element = null) => new("warning", code, message, element);
    public bool IsError => Severity == "error";
}
