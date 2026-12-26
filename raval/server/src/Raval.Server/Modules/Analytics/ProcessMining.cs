using System.Text.Json.Nodes;
using Raval.Modules.Reports;

namespace Raval.Modules.Analytics;

/// <summary>One executed node of a case (bpm.activity_log).</summary>
public sealed record LogEvent(Guid CaseId, string NodeId, string NodeType, string Name, DateTime Start, DateTime? End, Guid? Actor, Guid? ActorUnit, long Seq);

/// <summary>A case (process instance) of the event log.</summary>
public sealed record CaseInfo(Guid Id, DateTime Started, DateTime? Ended, string Status, string? Number = null);
/// <summary>A case an analysis row stands for (its page: /instances/{id}): the cases a variant or a step's slowest are.</summary>
public sealed record CaseRef(Guid Id, string? Number);

public sealed record MiningSummary(int Cases, int Completed, int Active, int Events, double? MeanHours, double? MedianHours, double? P90Hours, DateTime? From, DateTime? To);
public sealed record NodeStat(string Id, string Name, string Type, int Count, int Cases, double? MeanHours, double? MedianHours, double? P90Hours, double? MeanWaitHours, int ReworkCases);
public sealed record EdgeStat(string Source, string Target, int Count, int Cases, double? MeanHours, double? MedianHours);
public sealed record VariantStat(int Rank, string[] Activities, string[] Labels, int Cases, double Share, double? MeanHours, double? MedianHours,
    IReadOnlyList<CaseRef>? Examples = null);
public sealed record ReworkActivity(string Id, string Name, int Cases, int Extra);
public sealed record ReworkStat(int Cases, double Share, List<ReworkActivity> Activities, List<EdgeStat> SelfLoops);
public sealed record Handover(Guid From, Guid To, int Count);
public sealed record Bottleneck(string Id, string Name, int Cases, double? MeanWaitHours, double? MeanProcessingHours, double? P90Hours, double TimeShare, string Reason,
    IReadOnlyList<CaseRef>? Slowest = null);
public sealed record SlowUnit(string Activity, string ActivityName, Guid Unit, int Count, double MeanHours, double Ratio);
public sealed record Deviation(string Source, string Target, int Count, int Cases);
public sealed record ConformanceResult(bool Available, double Fitness, int ConformingCases, int Cases, List<Deviation> Deviations, List<string> NotInModel, List<string> NeverExecuted);

public sealed class MiningResult
{
    public required MiningSummary Summary { get; init; }
    public required List<NodeStat> Nodes { get; init; }
    public required List<EdgeStat> Edges { get; init; }
    public required List<VariantStat> Variants { get; init; }
    public required ReworkStat Rework { get; init; }
    public required List<Handover> PeopleHandovers { get; init; }
    public required List<Handover> UnitHandovers { get; init; }
    public required List<Bottleneck> Bottlenecks { get; init; }
    public required List<SlowUnit> SlowUnits { get; init; }
    public ConformanceResult? Conformance { get; init; }
}

/// <summary>
/// Process mining over the engine's event log: directly-follows graph with frequency and performance, variants,
/// rework (repeated activities, self-loops), handovers between people and units, bottlenecks (where the time goes)
/// with slow units per activity, and conformance of every transition against the model's flows.
/// </summary>
public static class ProcessMining
{
    public const string Start = "__start__";
    public const string End = "__end__";

    /// <summary>Activities are the nodes people care about: not gateways, not the start/end events, not containers.</summary>
    public static bool IsActivity(string? nodeType)
    {
        var t = (nodeType ?? "").ToLowerInvariant();
        if (t.StartsWith("bpmn:", StringComparison.Ordinal)) t = t[5..];
        return !(t.Contains("gateway") || t is "startevent" or "endevent" or "sequenceflow" or "subprocess" or "process" or "lane" or "participant");
    }

    private static double Hours(TimeSpan t) => Math.Max(0, t.TotalHours);
    private static double? Mean(List<double> xs) => xs.Count == 0 ? null : Math.Round(xs.Average(), 3);
    private static double? Med(List<double> xs) => xs.Count == 0 ? null : Math.Round(Stats.Median(xs), 3);
    private static double? P90(List<double> xs) => xs.Count == 0 ? null : Math.Round(Stats.Quantile(xs, 0.9), 3);

    /// <summary>Activities of each case in order (start time, then log order).</summary>
    public static Dictionary<Guid, List<LogEvent>> Traces(IEnumerable<LogEvent> events) =>
        events.Where(e => IsActivity(e.NodeType)).GroupBy(e => e.CaseId)
            .ToDictionary(g => g.Key, g => g.OrderBy(e => e.Start).ThenBy(e => e.Seq).ToList());

    /// <summary>The most cases a variant or a step lists (links to their pages).</summary>
    public const int MaxExamples = 10;

    public static MiningResult Mine(IReadOnlyList<CaseInfo> cases, IReadOnlyList<LogEvent> events, ProcessModelInfo? model = null)
    {
        var traces = Traces(events);
        var names = new Dictionary<string, (string Name, string Type)> { [Start] = ("شروع", "start"), [End] = ("پایان", "end") };
        foreach (var e in events.Where(e => IsActivity(e.NodeType))) names.TryAdd(e.NodeId, (e.Name, e.NodeType));

        var nodeDur = new Dictionary<string, List<double>>();
        var nodeWait = new Dictionary<string, List<double>>();
        var nodeCount = new Dictionary<string, int>();
        var nodeCases = new Dictionary<string, HashSet<Guid>>();
        var edgeDur = new Dictionary<(string, string), List<double>>();
        var edgeCount = new Dictionary<(string, string), int>();
        var edgeCases = new Dictionary<(string, string), HashSet<Guid>>();
        var variants = new Dictionary<string, (string[] Ids, List<Guid> Cases)>();
        var reworkCases = new Dictionary<string, HashSet<Guid>>();
        var reworkExtra = new Dictionary<string, int>();
        var people = new Dictionary<(Guid, Guid), int>();
        var units = new Dictionary<(Guid, Guid), int>();
        var unitDur = new Dictionary<(string, Guid), List<double>>();
        var throughput = new Dictionary<Guid, double>();
        // the time each case spent at each step (waiting before it and in it): a step's slowest cases
        var caseTime = new Dictionary<string, Dictionary<Guid, double>>();
        var casesWithRework = 0;

        void Edge(string a, string b, Guid c, double? hours)
        {
            var k = (a, b);
            edgeCount[k] = edgeCount.GetValueOrDefault(k) + 1;
            (edgeCases.TryGetValue(k, out var set) ? set : edgeCases[k] = []).Add(c);
            if (hours is { } h) (edgeDur.TryGetValue(k, out var l) ? l : edgeDur[k] = []).Add(h);
        }

        foreach (var c in cases)
        {
            if (c.Ended is { } ended && c.Status == "completed") throughput[c.Id] = Hours(ended - c.Started);
            if (!traces.TryGetValue(c.Id, out var trace) || trace.Count == 0) continue;
            var ids = trace.Select(e => e.NodeId).ToArray();
            var key = string.Join("→", ids);
            if (!variants.TryGetValue(key, out var v)) variants[key] = v = (ids, []);
            v.Cases.Add(c.Id);
            var counts = new Dictionary<string, int>();
            for (var i = 0; i < trace.Count; i++)
            {
                var e = trace[i];
                counts[e.NodeId] = counts.GetValueOrDefault(e.NodeId) + 1;
                nodeCount[e.NodeId] = nodeCount.GetValueOrDefault(e.NodeId) + 1;
                (nodeCases.TryGetValue(e.NodeId, out var ns) ? ns : nodeCases[e.NodeId] = []).Add(c.Id);
                if (e.End is { } end)
                {
                    var d = Hours(end - e.Start);
                    (nodeDur.TryGetValue(e.NodeId, out var nd) ? nd : nodeDur[e.NodeId] = []).Add(d);
                    if (e.ActorUnit is { } u) (unitDur.TryGetValue((e.NodeId, u), out var ud) ? ud : unitDur[(e.NodeId, u)] = []).Add(d);
                }
                var prevEnd = i == 0 ? c.Started : trace[i - 1].End ?? trace[i - 1].Start;
                var wait = Hours(e.Start - prevEnd);
                (nodeWait.TryGetValue(e.NodeId, out var nw) ? nw : nodeWait[e.NodeId] = []).Add(wait);
                var spent = caseTime.TryGetValue(e.NodeId, out var perCase) ? perCase : caseTime[e.NodeId] = [];
                spent[c.Id] = spent.GetValueOrDefault(c.Id) + Math.Max(0, wait) + (e.End is { } fin ? Math.Max(0, Hours(fin - e.Start)) : 0);
                Edge(i == 0 ? Start : trace[i - 1].NodeId, e.NodeId, c.Id, wait);
                if (i > 0)
                {
                    var p = trace[i - 1];
                    if (p.Actor is { } pa && e.Actor is { } ea && pa != ea) people[(pa, ea)] = people.GetValueOrDefault((pa, ea)) + 1;
                    if (p.ActorUnit is { } pu && e.ActorUnit is { } eu && pu != eu) units[(pu, eu)] = units.GetValueOrDefault((pu, eu)) + 1;
                }
            }
            if (c.Status == "completed")
            {
                var last = trace[^1];
                Edge(last.NodeId, End, c.Id, c.Ended is { } en ? Hours(en - (last.End ?? last.Start)) : null);
            }
            var repeated = counts.Where(x => x.Value > 1).ToList();
            if (repeated.Count > 0) casesWithRework++;
            foreach (var (node, n) in repeated)
            {
                (reworkCases.TryGetValue(node, out var rc) ? rc : reworkCases[node] = []).Add(c.Id);
                reworkExtra[node] = reworkExtra.GetValueOrDefault(node) + n - 1;
            }
        }

        var nodes = nodeCount.Select(kv => new NodeStat(kv.Key, names[kv.Key].Name, names[kv.Key].Type, kv.Value, nodeCases[kv.Key].Count,
                Mean(nodeDur.GetValueOrDefault(kv.Key) ?? []), Med(nodeDur.GetValueOrDefault(kv.Key) ?? []), P90(nodeDur.GetValueOrDefault(kv.Key) ?? []),
                Mean(nodeWait.GetValueOrDefault(kv.Key) ?? []), reworkCases.GetValueOrDefault(kv.Key)?.Count ?? 0))
            .OrderByDescending(n => n.Count).ToList();
        var edges = edgeCount.Select(kv => new EdgeStat(kv.Key.Item1, kv.Key.Item2, kv.Value, edgeCases[kv.Key].Count,
                Mean(edgeDur.GetValueOrDefault(kv.Key) ?? []), Med(edgeDur.GetValueOrDefault(kv.Key) ?? [])))
            .OrderByDescending(e => e.Count).ToList();
        var traced = variants.Values.Sum(v => v.Cases.Count);
        var numbers = new Dictionary<Guid, string?>();
        var started = new Dictionary<Guid, DateTime>();
        foreach (var c in cases) { numbers[c.Id] = c.Number; started[c.Id] = c.Started; }
        List<CaseRef> Refs(IEnumerable<Guid> ids) => [.. ids.Take(MaxExamples).Select(id => new CaseRef(id, numbers.GetValueOrDefault(id)))];
        var variantList = variants.Values.OrderByDescending(v => v.Cases.Count).ThenBy(v => v.Ids.Length).Take(25)
            .Select((v, i) =>
            {
                var tp = v.Cases.Where(throughput.ContainsKey).Select(c => throughput[c]).ToList();
                // the latest cases of the path first
                var latest = v.Cases.OrderByDescending(c => started.GetValueOrDefault(c));
                return new VariantStat(i + 1, v.Ids, v.Ids.Select(id => names.TryGetValue(id, out var n) ? n.Name : id).ToArray(), v.Cases.Count,
                    traced == 0 ? 0 : Math.Round((double)v.Cases.Count / traced, 4), Mean(tp), Med(tp), Refs(latest));
            }).ToList();

        // where the time goes: waiting before + working in each activity
        var timeByNode = nodes.ToDictionary(n => n.Id, n =>
            (nodeWait.GetValueOrDefault(n.Id)?.Sum() ?? 0) + (nodeDur.GetValueOrDefault(n.Id)?.Sum() ?? 0));
        var totalTime = timeByNode.Values.Sum();
        var bottlenecks = nodes.Where(n => n.Count >= 1 && totalTime > 0)
            .Select(n =>
            {
                var share = timeByNode[n.Id] / totalTime;
                var wait = n.MeanWaitHours ?? 0;
                var proc = n.MeanHours ?? 0;
                var reason = wait > proc
                    ? $"بیشتر زمان، انتظار پیش از این گام است (میانگین {Fmt.Value(wait, "hours", null)})."
                    : $"انجام این گام زمان‌بر است (میانگین {Fmt.Value(proc, "hours", null)}).";
                var all = (nodeWait.GetValueOrDefault(n.Id) ?? []).Zip(nodeDur.GetValueOrDefault(n.Id) ?? [], (a, b) => a + b).ToList();
                var slowest = (caseTime.GetValueOrDefault(n.Id) ?? []).OrderByDescending(x => x.Value).Select(x => x.Key);
                return new Bottleneck(n.Id, n.Name, n.Cases, n.MeanWaitHours, n.MeanHours, P90(all.Count > 0 ? all : nodeWait.GetValueOrDefault(n.Id) ?? []), Math.Round(share, 4), reason,
                    Refs(slowest));
            })
            .OrderByDescending(b => b.TimeShare).Take(5).ToList();

        var slow = new List<SlowUnit>();
        foreach (var ((node, unit), list) in unitDur)
        {
            if (list.Count < 3 || nodeDur.GetValueOrDefault(node) is not { Count: >= 3 } all) continue;
            var overall = all.Average();
            var mean = list.Average();
            if (overall > 0 && mean / overall >= 1.5)
                slow.Add(new SlowUnit(node, names[node].Name, unit, list.Count, Math.Round(mean, 3), Math.Round(mean / overall, 2)));
        }

        var tps = throughput.Values.ToList();
        var summary = new MiningSummary(cases.Count, cases.Count(c => c.Status == "completed"), cases.Count(c => c.Status == "active"), events.Count(e => IsActivity(e.NodeType)),
            Mean(tps), Med(tps), P90(tps), cases.Count == 0 ? null : cases.Min(c => c.Started), cases.Count == 0 ? null : cases.Max(c => c.Started));
        return new MiningResult
        {
            Summary = summary,
            Nodes = nodes,
            Edges = edges,
            Variants = variantList,
            Rework = new ReworkStat(casesWithRework, traced == 0 ? 0 : Math.Round((double)casesWithRework / traced, 4),
                reworkCases.Select(kv => new ReworkActivity(kv.Key, names[kv.Key].Name, kv.Value.Count, reworkExtra[kv.Key])).OrderByDescending(r => r.Cases).ToList(),
                edges.Where(e => e.Source == e.Target).ToList()),
            PeopleHandovers = people.Select(kv => new Handover(kv.Key.Item1, kv.Key.Item2, kv.Value)).OrderByDescending(h => h.Count).Take(40).ToList(),
            UnitHandovers = units.Select(kv => new Handover(kv.Key.Item1, kv.Key.Item2, kv.Value)).OrderByDescending(h => h.Count).Take(40).ToList(),
            Bottlenecks = bottlenecks,
            SlowUnits = slow.OrderByDescending(s => s.Ratio).Take(10).ToList(),
            Conformance = model is null ? null : Conform(cases, traces, model),
        };
    }

    /// <summary>Every transition of every case (start → first, a → b, last → end for completed cases) checked against the model.</summary>
    public static ConformanceResult Conform(IReadOnlyList<CaseInfo> cases, Dictionary<Guid, List<LogEvent>> traces, ProcessModelInfo model)
    {
        if (!model.HasFlows) return new ConformanceResult(false, 0, 0, 0, [], [], []);
        var total = 0;
        var ok = 0;
        var conforming = 0;
        var counted = 0;
        var dev = new Dictionary<(string, string), (int Count, HashSet<Guid> Cases)>();
        var unknown = new HashSet<string>();
        var executed = new HashSet<string>();
        foreach (var c in cases)
        {
            if (!traces.TryGetValue(c.Id, out var trace) || trace.Count == 0) continue;
            counted++;
            var seq = new List<string> { Start };
            seq.AddRange(trace.Select(e => e.NodeId));
            if (c.Status == "completed") seq.Add(End);
            var fine = true;
            for (var i = 1; i < seq.Count; i++)
            {
                var a = seq[i - 1];
                var b = seq[i];
                if (b is not End) executed.Add(b);
                if (b is not End && !model.Activities.Contains(b)) unknown.Add(b);
                total++;
                if (model.Allows(a, b)) { ok++; continue; }
                fine = false;
                var k = (a, b);
                var (count, set) = dev.TryGetValue(k, out var x) ? x : (0, new HashSet<Guid>());
                set.Add(c.Id);
                dev[k] = (count + 1, set);
            }
            if (fine) conforming++;
        }
        return new ConformanceResult(true, total == 0 ? 1 : Math.Round((double)ok / total, 4), conforming, counted,
            dev.Select(kv => new Deviation(kv.Key.Item1, kv.Key.Item2, kv.Value.Count, kv.Value.Cases.Count)).OrderByDescending(d => d.Count).Take(20).ToList(),
            [.. unknown], model.Activities.Where(a => !executed.Contains(a)).ToList());
    }
}

/// <summary>
/// What a process model allows, read tolerantly from <c>bpm.process_versions.model</c> (nodes/elements + flows/
/// sequenceFlows/edges with source/target or sourceRef/targetRef, boundary events attached to their host, nested
/// sub-processes): activity a may be directly followed by b when b is reachable from a through gateways and events
/// only, activities on different branches of a parallel/inclusive split may interleave, multi-instance activities
/// may repeat.
/// </summary>
public sealed class ProcessModelInfo
{
    private readonly HashSet<(string, string)> _allowed = [];
    public HashSet<string> Activities { get; } = [];
    public Dictionary<string, (string Type, string Name)> Nodes { get; } = [];
    public bool HasFlows { get; private set; }

    public bool Allows(string a, string b) => _allowed.Contains((a, b));
    public IEnumerable<(string From, string To)> Allowed => _allowed;

    private static string? S(JsonNode? n, params string[] keys)
    {
        foreach (var k in keys)
            if (n is JsonObject o && o[k] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0) return s;
        return null;
    }

    private static string TypeOf(JsonNode n)
    {
        var t = S(n, "type", "$type", "kind", "elementType") ?? "";
        if (t.Contains(':')) t = t[(t.IndexOf(':') + 1)..];
        return t;
    }

    public static ProcessModelInfo Parse(JsonNode? model)
    {
        var m = new ProcessModelInfo();
        if (model is not JsonObject root) return m;
        var flows = new List<(string S, string T)>();
        var multi = new HashSet<string>();

        void AddNode(string id, JsonNode n)
        {
            var type = TypeOf(n);
            m.Nodes[id] = (type, S(n, "name", "label", "title") ?? id);
            if (n is JsonObject o && (o["multiInstance"] is not null || o["loopCharacteristics"] is not null || o["isMultiInstance"] is JsonValue { } mv && mv.ToString() == "true"))
                multi.Add(id);
            if (S(n, "attachedTo", "attachedToRef", "attachedToId", "host") is { } host) flows.Add((host, id));
            foreach (var key in new[] { "next", "targets" })
                if (n is JsonObject on && on[key] is JsonArray nx)
                    foreach (var t in nx) if (t is JsonValue tv && tv.TryGetValue<string>(out var ts)) flows.Add((id, ts));
            foreach (var key in new[] { "nodes", "elements", "flowElements", "children", "activities" })
                if (n is JsonObject on2 && on2[key] is JsonNode child) Collect(child);
            foreach (var key in new[] { "flows", "sequenceFlows", "edges", "transitions", "connections" })
                if (n is JsonObject on3 && on3[key] is JsonNode f) CollectFlows(f);
        }

        void Collect(JsonNode container)
        {
            switch (container)
            {
                case JsonArray arr:
                    foreach (var n in arr)
                        if (n is not null && S(n, "id") is { } id)
                        {
                            if (TypeOf(n).Contains("sequenceflow", StringComparison.OrdinalIgnoreCase)) CollectFlow(n);
                            else AddNode(id, n);
                        }
                    break;
                case JsonObject obj:
                    foreach (var (id, n) in obj)
                        if (n is JsonObject) AddNode(S(n, "id") ?? id, n);
                    break;
            }
        }

        void CollectFlow(JsonNode f)
        {
            var s = S(f, "source", "sourceRef", "from", "sourceId");
            var t = S(f, "target", "targetRef", "to", "targetId");
            if (s is not null && t is not null) flows.Add((s, t));
        }

        void CollectFlows(JsonNode container)
        {
            switch (container)
            {
                case JsonArray arr: foreach (var f in arr) if (f is not null) CollectFlow(f); break;
                case JsonObject obj: foreach (var (_, f) in obj) if (f is not null) CollectFlow(f); break;
            }
        }

        foreach (var key in new[] { "nodes", "elements", "flowElements", "activities" })
            if (root[key] is JsonNode n) Collect(n);
        foreach (var key in new[] { "flows", "sequenceFlows", "edges", "transitions", "connections" })
            if (root[key] is JsonNode f) CollectFlows(f);
        if (root["process"] is JsonObject p) AddNode(S(p, "id") ?? "process", p);

        m.HasFlows = flows.Count > 0;
        foreach (var (id, (type, _)) in m.Nodes) if (ProcessMining.IsActivity(type)) m.Activities.Add(id);
        var succ = flows.GroupBy(f => f.S).ToDictionary(g => g.Key, g => g.Select(x => x.T).Distinct().ToList());
        var pred = flows.GroupBy(f => f.T).ToDictionary(g => g.Key, g => g.Select(x => x.S).Distinct().ToList());
        bool IsEnd(string id) => m.Nodes.TryGetValue(id, out var n) && n.Type.Contains("endevent", StringComparison.OrdinalIgnoreCase) || !succ.ContainsKey(id) && !m.Activities.Contains(id);

        // directly-follows through non-activities (gateways, events)
        IEnumerable<string> Reach(string from)
        {
            var seen = new HashSet<string>();
            var stack = new Stack<string>(succ.GetValueOrDefault(from) ?? []);
            while (stack.Count > 0)
            {
                var x = stack.Pop();
                if (!seen.Add(x)) continue;
                if (m.Activities.Contains(x)) { yield return x; continue; }
                if (IsEnd(x)) yield return ProcessMining.End;
                foreach (var y in succ.GetValueOrDefault(x) ?? []) stack.Push(y);
            }
        }
        foreach (var a in m.Activities)
            foreach (var b in Reach(a)) m._allowed.Add((a, b));
        var starts = m.Nodes.Where(n => n.Value.Type.Contains("startevent", StringComparison.OrdinalIgnoreCase)).Select(n => n.Key).ToList();
        if (starts.Count == 0) starts = m.Nodes.Keys.Where(k => !pred.ContainsKey(k)).ToList();
        foreach (var s in starts)
        {
            if (m.Activities.Contains(s)) m._allowed.Add((ProcessMining.Start, s));
            foreach (var b in Reach(s)) m._allowed.Add((ProcessMining.Start, b));
        }
        foreach (var a in multi.Where(m.Activities.Contains)) m._allowed.Add((a, a));

        // interleaving on parallel / inclusive branches
        foreach (var (g, (type, _)) in m.Nodes)
        {
            var t = type.ToLowerInvariant();
            if (!(t.Contains("parallel") || t.Contains("inclusive")) || succ.GetValueOrDefault(g) is not { Count: >= 2 } outs) continue;
            var branches = outs.Select(o =>
            {
                var acts = new HashSet<string>();
                var seen = new HashSet<string>();
                var stack = new Stack<string>([o]);
                while (stack.Count > 0)
                {
                    var x = stack.Pop();
                    if (!seen.Add(x)) continue;
                    var xt = m.Nodes.TryGetValue(x, out var xn) ? xn.Type.ToLowerInvariant() : "";
                    if (xt == t && (pred.GetValueOrDefault(x)?.Count ?? 0) >= 2) continue; // the join
                    if (m.Activities.Contains(x)) acts.Add(x);
                    foreach (var y in succ.GetValueOrDefault(x) ?? []) stack.Push(y);
                }
                return acts;
            }).ToList();
            for (var i = 0; i < branches.Count; i++)
                for (var j = 0; j < branches.Count; j++)
                    if (i != j)
                        foreach (var a in branches[i])
                            foreach (var b in branches[j]) m._allowed.Add((a, b));
        }
        return m;
    }
}
