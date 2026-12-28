using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Bpm.Model;

/// <summary>A simplified process (what the simple designer and the AI produce): nodes and flows without diagram data.</summary>
public sealed class SimpleModel
{
    public string? Name { get; set; }
    public string? Key { get; set; }
    public List<SimpleNode> Nodes { get; set; } = [];
    public List<SimpleFlow> Flows { get; set; } = [];
    public JsonObject? Config { get; set; }
}

public sealed class SimpleNode
{
    public string Id { get; set; } = "";
    /// <summary>start | end | userTask | manualTask | serviceTask | scriptTask | businessRuleTask | sendTask | receiveTask | callActivity |
    /// exclusiveGateway | parallelGateway | inclusiveGateway | eventBasedGateway | timer | message | signal | errorEnd | terminateEnd |
    /// boundaryTimer (on the activity <see cref="AttachedTo"/>, which it interrupts)</summary>
    public string Type { get; set; } = "userTask";
    public string? Name { get; set; }
    /// <summary>raval:config of the element.</summary>
    public JsonObject? Config { get; set; }
    /// <summary>timer, boundaryTimer: ISO duration, or a date (<see cref="BpmnWriter.DateValue"/>); message/signal events: the name; errorEnd: the code; scriptTask: the script.</summary>
    public string? Value { get; set; }
    /// <summary>boundaryTimer: the activity it stands on.</summary>
    public string? AttachedTo { get; set; }
}

public sealed class SimpleFlow
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string? Name { get; set; }
    /// <summary>JavaScript condition over the process variables.</summary>
    public string? Condition { get; set; }
    public bool Default { get; set; }
}

/// <summary>
/// Turns a <see cref="SimpleModel"/> into BPMN 2.0 XML with diagram interchange (auto-layout: layers by the
/// longest path from the start, left to right; back edges routed below). The result opens in bpmn-js.
/// </summary>
public static class BpmnWriter
{
    private static readonly XNamespace B = BpmnParser.Bpmn, BDi = BpmnParser.BpmnDi, Dc = BpmnParser.Dc, Di = BpmnParser.Di, Xsi = BpmnParser.Xsi, R = BpmnParser.Raval;

    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["start"] = "start", ["startEvent"] = "start", ["end"] = "end", ["endEvent"] = "end",
        ["userTask"] = "userTask", ["task"] = "userTask", ["approval"] = "userTask", ["humanTask"] = "userTask",
        ["manualTask"] = "manualTask", ["serviceTask"] = "serviceTask", ["service"] = "serviceTask", ["scriptTask"] = "scriptTask", ["script"] = "scriptTask",
        ["businessRuleTask"] = "businessRuleTask", ["decision"] = "businessRuleTask", ["sendTask"] = "sendTask", ["receiveTask"] = "receiveTask",
        ["callActivity"] = "callActivity", ["exclusiveGateway"] = "exclusiveGateway", ["gateway"] = "exclusiveGateway", ["xor"] = "exclusiveGateway",
        ["parallelGateway"] = "parallelGateway", ["parallel"] = "parallelGateway", ["and"] = "parallelGateway",
        ["inclusiveGateway"] = "inclusiveGateway", ["or"] = "inclusiveGateway", ["eventBasedGateway"] = "eventBasedGateway",
        ["boundaryTimer"] = "boundaryTimer", ["timer"] = "timer", ["wait"] = "timer", ["message"] = "message", ["signal"] = "signal",
        ["errorEnd"] = "errorEnd", ["terminateEnd"] = "terminateEnd",
    };

    /// <summary>Cleans a simplified model: known types, unique XML ids, one start, ends for open paths, valid flows.</summary>
    public static SimpleModel Normalize(SimpleModel input)
    {
        var m = new SimpleModel { Name = string.IsNullOrWhiteSpace(input.Name) ? "فرایند جدید" : input.Name.Trim(), Key = input.Key, Config = input.Config };
        var idMap = new Dictionary<string, string>();
        var used = new HashSet<string>();
        foreach (var n in input.Nodes)
        {
            if (!Aliases.TryGetValue(n.Type ?? "", out var type)) type = "userTask";
            var id = UniqueId(n.Id, type, used);
            if (!string.IsNullOrWhiteSpace(n.Id)) idMap.TryAdd(n.Id, id);
            m.Nodes.Add(new SimpleNode { Id = id, Type = type, Name = n.Name?.Trim(), Config = n.Config?.DeepClone() as JsonObject, Value = n.Value, AttachedTo = n.AttachedTo });
        }
        // a timer on an activity that is none of the model's is no event of it
        foreach (var n in m.Nodes.Where(n => n.Type == "boundaryTimer").ToList())
        {
            n.AttachedTo = idMap.GetValueOrDefault(n.AttachedTo ?? "");
            if (m.Nodes.Any(h => h.Id == n.AttachedTo && IsActivity(h.Type))) continue;
            m.Nodes.Remove(n);
            foreach (var key in idMap.Where(x => x.Value == n.Id).Select(x => x.Key).ToList()) idMap.Remove(key);
        }
        foreach (var n in m.Nodes.Where(n => n.Type != "boundaryTimer")) n.AttachedTo = null;
        foreach (var f in input.Flows)
        {
            if (!idMap.TryGetValue(f.From ?? "", out var from) || !idMap.TryGetValue(f.To ?? "", out var to) || from == to) continue;
            // nothing leads to an event on an activity
            if (m.Nodes.Any(n => n.Id == to && n.Type == "boundaryTimer")) continue;
            m.Flows.Add(new SimpleFlow { From = from, To = to, Name = f.Name?.Trim(), Condition = string.IsNullOrWhiteSpace(f.Condition) ? null : f.Condition.Trim(), Default = f.Default });
        }
        // exactly one start
        var starts = m.Nodes.Where(n => n.Type == "start").ToList();
        foreach (var extra in starts.Skip(1)) extra.Type = "userTask";
        if (starts.Count == 0)
        {
            var start = new SimpleNode { Id = UniqueId("StartEvent", "start", used), Type = "start", Name = "شروع" };
            // the first node nothing leads to, else the first at all — never an event on an activity, which nothing leads to
            var first = m.Nodes.FirstOrDefault(n => n.Type != "boundaryTimer" && m.Flows.All(f => f.To != n.Id)) ?? m.Nodes.FirstOrDefault(n => n.Type != "boundaryTimer");
            m.Nodes.Insert(0, start);
            if (first is not null) m.Flows.Add(new SimpleFlow { From = start.Id, To = first.Id });
        }
        var startId = m.Nodes.First(n => n.Type == "start").Id;
        m.Flows.RemoveAll(f => f.To == startId);
        // every open path ends in an end event
        var ends = m.Nodes.Where(n => n.Type is "end" or "errorEnd" or "terminateEnd").ToList();
        foreach (var n in m.Nodes.ToList())
        {
            if (n.Type is "end" or "errorEnd" or "terminateEnd") { m.Flows.RemoveAll(f => f.From == n.Id); continue; }
            if (m.Flows.Any(f => f.From == n.Id)) continue;
            var end = ends.FirstOrDefault(e => e.Type == "end");
            if (end is null)
            {
                end = new SimpleNode { Id = UniqueId("EndEvent", "end", used), Type = "end", Name = "پایان" };
                m.Nodes.Add(end);
                ends.Add(end);
            }
            m.Flows.Add(new SimpleFlow { From = n.Id, To = end.Id });
        }
        // defaults only on gateways/activities with several outgoing flows; at most one per node
        foreach (var g in m.Flows.GroupBy(f => f.From))
        {
            var defaults = g.Where(f => f.Default).ToList();
            foreach (var d in defaults.Skip(1)) d.Default = false;
            if (g.Count() == 1) foreach (var f in g) f.Default = false;
        }
        return m;
    }

    private static string UniqueId(string? wanted, string type, HashSet<string> used)
    {
        var prefix = type switch
        {
            "start" => "StartEvent", "end" or "errorEnd" or "terminateEnd" => "EndEvent", "timer" or "message" or "signal" or "boundaryTimer" => "Event",
            _ when type.EndsWith("Gateway", StringComparison.Ordinal) => "Gateway", _ => "Activity",
        };
        var sb = new StringBuilder();
        foreach (var ch in wanted ?? "")
            if (char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-') sb.Append(ch);
        var id = sb.ToString();
        if (id.Length == 0 || !(char.IsAsciiLetter(id[0]) || id[0] == '_')) id = prefix + "_" + (id.Length == 0 ? (used.Count + 1).ToString(CultureInfo.InvariantCulture) : id);
        var candidate = id;
        for (var i = 2; !used.Add(candidate); i++) candidate = id + "_" + i;
        return candidate;
    }

    private static (int W, int H) Size(string type) => type switch
    {
        "start" or "end" or "errorEnd" or "terminateEnd" or "timer" or "message" or "signal" or "boundaryTimer" => (36, 36),
        _ when type.EndsWith("Gateway", StringComparison.Ordinal) => (50, 50),
        _ => (100, 80),
    };

    /// <summary>Types an event can stand on.</summary>
    private static bool IsActivity(string type) => type.EndsWith("Task", StringComparison.Ordinal) || type == "callActivity";

    private const string DatePrefix = "date:";

    /// <summary>A timer's value that is a date (ISO or Jalali, or an expression «${…}» that gives one) and not a length of time.</summary>
    public static string DateValue(string date) => DatePrefix + date;

    /// <summary>A timer's definition: a duration, or a date (<see cref="DateValue"/>).</summary>
    private static XElement TimerDefinition(SimpleNode n)
    {
        var (name, value) = n.Value is { } v && v.StartsWith(DatePrefix, StringComparison.Ordinal) ? ("timeDate", v[DatePrefix.Length..]) : ("timeDuration", string.IsNullOrWhiteSpace(n.Value) ? "P1D" : n.Value);
        return new XElement(B + "timerEventDefinition", new XAttribute("id", n.Id + "_def"), new XElement(B + name, new XAttribute(Xsi + "type", "bpmn:tFormalExpression"), value));
    }

    public static string Write(SimpleModel input)
    {
        var m = Normalize(input);
        var key = string.IsNullOrWhiteSpace(m.Key) ? "process" : new string(m.Key.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-').ToArray());
        var processId = "Process_" + (key.Length == 0 ? "1" : key);
        var outgoing = m.Flows.GroupBy(f => f.From).ToDictionary(g => g.Key, g => g.ToList());
        var flowIds = new Dictionary<SimpleFlow, string>();
        for (var i = 0; i < m.Flows.Count; i++) flowIds[m.Flows[i]] = $"Flow_{i + 1}";

        var definitions = new XElement(B + "definitions",
            new XAttribute(XNamespace.Xmlns + "bpmn", B.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "bpmndi", BDi.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "dc", Dc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "di", Di.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xsi", Xsi.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "raval", R.NamespaceName),
            new XAttribute("id", "Definitions_1"),
            new XAttribute("targetNamespace", "http://raval.ir/bpmn/process"),
            new XAttribute("exporter", "Raval"),
            new XAttribute("exporterVersion", "1.0"));
        var messages = new Dictionary<string, string>();
        var errors = new Dictionary<string, string>();
        var signals = new Dictionary<string, string>();
        string Ref(Dictionary<string, string> map, string prefix, string name)
        {
            if (!map.TryGetValue(name, out var id)) map[name] = id = $"{prefix}_{map.Count + 1}";
            return id;
        }

        var process = new XElement(B + "process", new XAttribute("id", processId), new XAttribute("name", m.Name ?? ""), new XAttribute("isExecutable", "true"));
        if (m.Config is { Count: > 0 }) process.Add(Ext(m.Config));
        foreach (var n in m.Nodes)
        {
            var el = n.Type switch
            {
                "start" => new XElement(B + "startEvent"),
                "end" or "errorEnd" or "terminateEnd" => new XElement(B + "endEvent"),
                "timer" or "message" or "signal" => new XElement(B + "intermediateCatchEvent"),
                "boundaryTimer" => new XElement(B + "boundaryEvent", new XAttribute("attachedToRef", n.AttachedTo!), new XAttribute("cancelActivity", "true")),
                _ => new XElement(B + n.Type),
            };
            el.Add(new XAttribute("id", n.Id));
            if (!string.IsNullOrWhiteSpace(n.Name)) el.Add(new XAttribute("name", n.Name));
            var outs = outgoing.GetValueOrDefault(n.Id) ?? [];
            if (outs.FirstOrDefault(f => f.Default) is { } def) el.Add(new XAttribute("default", flowIds[def]));
            if (n.Config is { Count: > 0 }) el.Add(Ext(n.Config));
            foreach (var f in m.Flows.Where(f => f.To == n.Id)) el.Add(new XElement(B + "incoming", flowIds[f]));
            foreach (var f in outs) el.Add(new XElement(B + "outgoing", flowIds[f]));
            switch (n.Type)
            {
                case "timer" or "boundaryTimer":
                    el.Add(TimerDefinition(n));
                    break;
                case "message":
                    el.Add(new XElement(B + "messageEventDefinition", new XAttribute("id", n.Id + "_def"), new XAttribute("messageRef", Ref(messages, "Message", n.Value ?? n.Name ?? n.Id))));
                    break;
                case "signal":
                    el.Add(new XElement(B + "signalEventDefinition", new XAttribute("id", n.Id + "_def"), new XAttribute("signalRef", Ref(signals, "Signal", n.Value ?? n.Name ?? n.Id))));
                    break;
                case "errorEnd":
                    el.Add(new XElement(B + "errorEventDefinition", new XAttribute("id", n.Id + "_def"), new XAttribute("errorRef", Ref(errors, "Error", n.Value ?? "ERROR"))));
                    break;
                case "terminateEnd":
                    el.Add(new XElement(B + "terminateEventDefinition", new XAttribute("id", n.Id + "_def")));
                    break;
                case "scriptTask":
                    el.Add(new XAttribute("scriptFormat", "javascript"));
                    el.Add(new XElement(B + "script", n.Value ?? "return {};"));
                    break;
                case "receiveTask" or "sendTask" when !string.IsNullOrWhiteSpace(n.Value):
                    el.Add(new XAttribute("messageRef", Ref(messages, "Message", n.Value!)));
                    break;
                case "callActivity" when !string.IsNullOrWhiteSpace(n.Value):
                    el.Add(new XAttribute("calledElement", n.Value!));
                    break;
            }
            process.Add(el);
        }
        foreach (var f in m.Flows)
        {
            var el = new XElement(B + "sequenceFlow", new XAttribute("id", flowIds[f]), new XAttribute("sourceRef", f.From), new XAttribute("targetRef", f.To));
            if (!string.IsNullOrWhiteSpace(f.Name)) el.Add(new XAttribute("name", f.Name));
            if (f.Condition is not null && !f.Default)
                el.Add(new XElement(B + "conditionExpression", new XAttribute(Xsi + "type", "bpmn:tFormalExpression"), f.Condition));
            process.Add(el);
        }
        foreach (var (name, id) in messages) definitions.Add(new XElement(B + "message", new XAttribute("id", id), new XAttribute("name", name)));
        foreach (var (name, id) in signals) definitions.Add(new XElement(B + "signal", new XAttribute("id", id), new XAttribute("name", name)));
        foreach (var (code, id) in errors) definitions.Add(new XElement(B + "error", new XAttribute("id", id), new XAttribute("name", code), new XAttribute("errorCode", code)));
        definitions.Add(process);
        definitions.Add(Diagram(m, processId, flowIds));
        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), definitions);
        return doc.Declaration + "\n" + doc.Root!.ToString();
    }

    private static XElement Ext(JsonObject config) =>
        new(B + "extensionElements", new XElement(R + "config", config.ToJsonString(ProcessModel.JsonOptions)));

    /// <summary>Layered left-to-right layout with orthogonal edges.</summary>
    private static XElement Diagram(SimpleModel m, string processId, Dictionary<SimpleFlow, string> flowIds)
    {
        var layer = Layers(m);
        var rows = new Dictionary<string, int>();
        foreach (var g in m.Nodes.GroupBy(n => layer[n.Id]).OrderBy(g => g.Key))
        {
            var i = 0;
            foreach (var n in g.Where(n => n.AttachedTo is null)) rows[n.Id] = i++;
        }
        var center = new Dictionary<string, (double X, double Y, int W, int H)>();
        foreach (var n in m.Nodes.OrderBy(n => n.AttachedTo is null ? 0 : 1))
        {
            var (w, h) = Size(n.Type);
            // an event on an activity sits on its lower edge
            center[n.Id] = n.AttachedTo is { } host ? (center[host].X + center[host].W / 2.0 - 22, center[host].Y + center[host].H / 2.0, w, h) : (160 + layer[n.Id] * 180, 140 + rows[n.Id] * 130, w, h);
        }
        var onEdge = m.Nodes.Where(n => n.AttachedTo is not null).Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        var maxY = center.Values.Select(c => c.Y + c.H / 2.0).DefaultIfEmpty(200).Max();
        var plane = new XElement(BDi + "BPMNPlane", new XAttribute("id", "BPMNPlane_1"), new XAttribute("bpmnElement", processId));
        foreach (var n in m.Nodes)
        {
            var c = center[n.Id];
            var shape = new XElement(BDi + "BPMNShape", new XAttribute("id", n.Id + "_di"), new XAttribute("bpmnElement", n.Id));
            if (n.Type == "exclusiveGateway") shape.Add(new XAttribute("isMarkerVisible", "true"));
            shape.Add(Bounds(c.X - c.W / 2.0, c.Y - c.H / 2.0, c.W, c.H));
            if (n.Type is "start" or "end" or "errorEnd" or "terminateEnd" or "timer" or "message" or "signal" || n.Type.EndsWith("Gateway", StringComparison.Ordinal))
                shape.Add(new XElement(BDi + "BPMNLabel", Bounds(c.X - 50, c.Y + c.H / 2.0 + 6, 100, 27)));
            // (its way out goes down from it: the name stands before it)
            else if (n.AttachedTo is not null) shape.Add(new XElement(BDi + "BPMNLabel", Bounds(c.X - 86, c.Y + 8, 66, 14)));
            plane.Add(shape);
        }
        var lane = 0;
        foreach (var f in m.Flows)
        {
            var s = center[f.From];
            var t = center[f.To];
            var edge = new XElement(BDi + "BPMNEdge", new XAttribute("id", flowIds[f] + "_di"), new XAttribute("bpmnElement", flowIds[f]));
            var points = new List<(double, double)>();
            if (onEdge.Contains(f.From) && layer[f.To] > layer[f.From])
            {
                // down between the rows, along, and into the left side of where it goes
                var y = s.Y + s.H / 2.0 + 14;
                var tx = t.X - t.W / 2.0;
                points.Add((s.X, s.Y + s.H / 2.0));
                points.Add((s.X, y));
                points.Add((tx - 20, y));
                points.Add((tx - 20, t.Y));
                points.Add((tx, t.Y));
            }
            else if (layer[f.To] > layer[f.From])
            {
                var sx = s.X + s.W / 2.0;
                var tx = t.X - t.W / 2.0;
                points.Add((sx, s.Y));
                if (Math.Abs(s.Y - t.Y) > 0.5)
                {
                    var mx = sx + Math.Max(20, (tx - sx) / 2);
                    points.Add((mx, s.Y));
                    points.Add((mx, t.Y));
                }
                points.Add((tx, t.Y));
            }
            else
            {
                // back edge: below everything
                var y = maxY + 40 + 20 * lane++;
                points.Add((s.X, s.Y + s.H / 2.0));
                points.Add((s.X, y));
                points.Add((t.X, y));
                points.Add((t.X, t.Y + t.H / 2.0));
            }
            foreach (var (x, y) in points)
                edge.Add(new XElement(Di + "waypoint", new XAttribute("x", Num(x)), new XAttribute("y", Num(y))));
            if (!string.IsNullOrWhiteSpace(f.Name))
            {
                // on the flow's own segment: the middle of a straight flow; the vertical part of a bending one (its first
                // corner is still on the source's row, which the straight flow of the same source shares); the bottom run of a back edge
                var (lx, ly) = points.Count switch
                {
                    2 => ((points[0].Item1 + points[1].Item1) / 2 - 45, points[0].Item2 - 20),
                    4 when layer[f.To] > layer[f.From] => (points[1].Item1 + 4, (points[1].Item2 + points[2].Item2) / 2 - 7),
                    4 => ((points[1].Item1 + points[2].Item1) / 2 - 45, points[1].Item2 - 18),
                    _ => (points[0].Item1 + 4, points[0].Item2 - 20),
                };
                edge.Add(new XElement(BDi + "BPMNLabel", Bounds(lx, ly, 90, 14)));
            }
            plane.Add(edge);
        }
        return new XElement(BDi + "BPMNDiagram", new XAttribute("id", "BPMNDiagram_1"), plane);
    }

    private static XElement Bounds(double x, double y, double w, double h) =>
        new(Dc + "Bounds", new XAttribute("x", Num(x)), new XAttribute("y", Num(y)), new XAttribute("width", Num(w)), new XAttribute("height", Num(h)));

    private static string Num(double v) => Math.Round(v).ToString(CultureInfo.InvariantCulture);

    /// <summary>Longest-path layers from the start, ignoring back edges (DFS).</summary>
    private static Dictionary<string, int> Layers(SimpleModel m)
    {
        var outs = m.Flows.GroupBy(f => f.From).ToDictionary(g => g.Key, g => g.Select(f => f.To).ToList());
        // an event on an activity begins where the activity is
        var events = m.Nodes.Where(n => n.AttachedTo is not null).ToList();
        foreach (var n in events) (outs.TryGetValue(n.AttachedTo!, out var list) ? list : outs[n.AttachedTo!] = []).Add(n.Id);
        var back = new HashSet<(string, string)>();
        var state = new Dictionary<string, int>();
        void Dfs(string id)
        {
            state[id] = 1;
            foreach (var to in outs.GetValueOrDefault(id) ?? [])
            {
                var s = state.GetValueOrDefault(to);
                if (s == 1) back.Add((id, to));
                else if (s == 0) Dfs(to);
            }
            state[id] = 2;
        }
        foreach (var start in m.Nodes.Where(n => n.Type == "start")) Dfs(start.Id);
        foreach (var n in m.Nodes) if (state.GetValueOrDefault(n.Id) == 0) Dfs(n.Id);
        var layer = m.Nodes.ToDictionary(n => n.Id, _ => 0);
        // relax in topological order (no back edges): at most N passes
        for (var pass = 0; pass < m.Nodes.Count; pass++)
        {
            var changed = false;
            foreach (var n in events) if (layer[n.Id] != layer[n.AttachedTo!]) { layer[n.Id] = layer[n.AttachedTo!]; changed = true; }
            foreach (var f in m.Flows)
            {
                if (back.Contains((f.From, f.To))) continue;
                if (layer[f.To] < layer[f.From] + 1) { layer[f.To] = layer[f.From] + 1; changed = true; }
            }
            if (!changed) break;
        }
        return layer;
    }

    /// <summary>A minimal executable diagram for a new process: start → end.</summary>
    public static string Empty(string key, string name) => Write(new SimpleModel
    {
        Key = key,
        Name = name,
        Nodes = [new SimpleNode { Id = "StartEvent_1", Type = "start", Name = "شروع" }, new SimpleNode { Id = "EndEvent_1", Type = "end", Name = "پایان" }],
        Flows = [new SimpleFlow { From = "StartEvent_1", To = "EndEvent_1" }],
    });

    // ------------------------------------------------------------------------------------------ simple designer
    /// <summary>A linear approval chain: steps with approvers, optional conditions (skip the step when false), deadlines and what a rejection does.</summary>
    public static SimpleModel ApprovalChain(ApprovalChainInput input)
    {
        var m = new SimpleModel { Name = input.Name, Key = input.Key };
        var startCfg = new JsonObject();
        if (input.StartForm is { } sf && sf["key"].S() is not null) startCfg["form"] = sf.DeepClone();
        m.Nodes.Add(new SimpleNode { Id = "StartEvent_1", Type = "start", Name = "ثبت درخواست", Config = startCfg });
        var approved = new SimpleNode { Id = "EndEvent_Approved", Type = "end", Name = "تأیید شد" };
        var rejected = new SimpleNode { Id = "EndEvent_Rejected", Type = "end", Name = "رد شد" };
        var steps = input.Steps.Where(s => !string.IsNullOrWhiteSpace(s.Name)).ToList();
        // entry node of each step (its condition gateway when it has one)
        var entries = new List<string>();
        for (var i = 0; i < steps.Count; i++) entries.Add(string.IsNullOrWhiteSpace(steps[i].Condition) ? $"Activity_Step{i + 1}" : $"Gateway_If{i + 1}");
        string Next(int i) => i + 1 < steps.Count ? entries[i + 1] : approved.Id;
        m.Flows.Add(new SimpleFlow { From = "StartEvent_1", To = steps.Count > 0 ? entries[0] : approved.Id });
        var needRejected = false;
        for (var i = 0; i < steps.Count; i++)
        {
            var s = steps[i];
            var taskId = $"Activity_Step{i + 1}";
            if (!string.IsNullOrWhiteSpace(s.Condition))
            {
                m.Nodes.Add(new SimpleNode { Id = entries[i], Type = "exclusiveGateway", Name = s.ConditionLabel ?? "نیاز به این مرحله؟" });
                m.Flows.Add(new SimpleFlow { From = entries[i], To = taskId, Name = "بله", Condition = s.Condition });
                m.Flows.Add(new SimpleFlow { From = entries[i], To = Next(i), Name = "خیر", Default = true });
            }
            var cfg = new JsonObject { ["approval"] = true, ["assignment"] = s.Assignment?.DeepClone() };
            if (!string.IsNullOrWhiteSpace(s.Due)) cfg["due"] = new JsonObject { ["duration"] = s.Due, ["businessTime"] = true };
            if (s.Form is { } form)
            {
                cfg["form"] = form.DeepClone();
                // an approver reviews the request, not rewrites it: read-only unless the step says otherwise (the designer's default too)
                cfg["defaultFieldState"] = string.IsNullOrWhiteSpace(s.DefaultFieldState) ? "readonly" : s.DefaultFieldState;
            }
            else if (!string.IsNullOrWhiteSpace(s.DefaultFieldState)) cfg["defaultFieldState"] = s.DefaultFieldState;
            if (s.FieldStates is { } fs) cfg["fieldStates"] = fs.DeepClone();
            if (s.Exclusive) cfg["exclusive"] = true;
            m.Nodes.Add(new SimpleNode { Id = taskId, Type = "userTask", Name = s.Name.Trim(), Config = cfg });
            var gw = $"Gateway_Outcome{i + 1}";
            m.Nodes.Add(new SimpleNode { Id = gw, Type = "exclusiveGateway", Name = "نتیجه؟" });
            m.Flows.Add(new SimpleFlow { From = taskId, To = gw });
            m.Flows.Add(new SimpleFlow { From = gw, To = Next(i), Name = "تأیید", Condition = $"tasks.{taskId}.outcome == \"approve\"" });
            if (s.OnReject == "initiator")
            {
                var rework = $"Activity_Rework{i + 1}";
                var reworkGw = $"Gateway_Rework{i + 1}";
                m.Nodes.Add(new SimpleNode
                {
                    Id = rework, Type = "userTask", Name = "اصلاح درخواست",
                    Config = new JsonObject
                    {
                        ["assignment"] = new JsonObject { ["rule"] = "initiator" },
                        ["outcomes"] = new JsonArray(
                            new JsonObject { ["key"] = "resubmit", ["label"] = "ارسال دوباره", ["type"] = "positive" },
                            new JsonObject { ["key"] = "withdraw", ["label"] = "انصراف", ["type"] = "negative" }),
                        ["form"] = startCfg["form"]?.DeepClone(),
                    },
                });
                m.Nodes.Add(new SimpleNode { Id = reworkGw, Type = "exclusiveGateway", Name = "ارسال دوباره؟" });
                m.Flows.Add(new SimpleFlow { From = gw, To = rework, Name = "رد", Default = true });
                m.Flows.Add(new SimpleFlow { From = rework, To = reworkGw });
                m.Flows.Add(new SimpleFlow { From = reworkGw, To = taskId, Name = "بله", Condition = $"tasks.{rework}.outcome == \"resubmit\"" });
                m.Flows.Add(new SimpleFlow { From = reworkGw, To = rejected.Id, Name = "انصراف", Default = true });
            }
            else m.Flows.Add(new SimpleFlow { From = gw, To = rejected.Id, Name = "رد", Default = true });
            needRejected = true;
        }
        m.Nodes.Add(approved);
        if (needRejected) m.Nodes.Add(rejected);
        if (input.Due is { Length: > 0 } due) m.Config = new JsonObject { ["due"] = new JsonObject { ["duration"] = due, ["businessTime"] = true } };
        return m;
    }
}

public sealed class ApprovalChainInput
{
    public string Name { get; set; } = "";
    public string? Key { get; set; }
    public JsonObject? StartForm { get; set; }
    /// <summary>Deadline of the whole case (ISO duration in working time).</summary>
    public string? Due { get; set; }
    public List<ApprovalStep> Steps { get; set; } = [];
}

public sealed class ApprovalStep
{
    public string Name { get; set; } = "";
    public JsonObject? Assignment { get; set; }
    /// <summary>The step is needed only when this JavaScript condition is true (e.g. amount > 500000000).</summary>
    public string? Condition { get; set; }
    public string? ConditionLabel { get; set; }
    public string? Due { get; set; }
    /// <summary>end (default) | initiator (back to the initiator for correction).</summary>
    public string? OnReject { get; set; }
    public JsonObject? Form { get; set; }
    public JsonObject? FieldStates { get; set; }
    public string? DefaultFieldState { get; set; }
    public bool Exclusive { get; set; }
}
