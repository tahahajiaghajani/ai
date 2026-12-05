using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Raval.Modules.Bpm.Model;

public sealed record ParseResult(ProcessModel? Model, List<LintIssue> Issues)
{
    public bool Ok => Model is not null && !Issues.Any(i => i.IsError);
}

/// <summary>
/// Reads BPMN 2.0 XML (as written by bpmn-js, Camunda Modeler or the AI/simple generators) into the executable
/// <see cref="ProcessModel"/>. Raval's own settings live in one extension element per BPMN element:
/// <c>&lt;bpmn:extensionElements&gt;&lt;raval:config&gt;{ JSON }&lt;/raval:config&gt;&lt;/bpmn:extensionElements&gt;</c>
/// (namespace http://raval.ir/bpmn). Camunda's asyncBefore, collection, elementVariable and decisionRef
/// attributes are read too so models from other tools keep working. DTDs are refused (no entity expansion).
/// </summary>
public static class BpmnParser
{
    public static readonly XNamespace Bpmn = "http://www.omg.org/spec/BPMN/20100524/MODEL";
    public static readonly XNamespace BpmnDi = "http://www.omg.org/spec/BPMN/20100524/DI";
    public static readonly XNamespace Dc = "http://www.omg.org/spec/DD/20100524/DC";
    public static readonly XNamespace Di = "http://www.omg.org/spec/DD/20100524/DI";
    public static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    public static readonly XNamespace Raval = "http://raval.ir/bpmn";
    public static readonly XNamespace Camunda = "http://camunda.org/schema/1.0/bpmn";

    public const int MaxXmlChars = 10 * 1024 * 1024;

    public static XDocument Load(string xml)
    {
        if (xml.Length > MaxXmlChars) throw new XmlException("فایل BPMN بیش از حد بزرگ است.");
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlChars,
            IgnoreComments = true,
        };
        using var sr = new StringReader(xml);
        using var r = XmlReader.Create(sr, settings);
        return XDocument.Load(r, LoadOptions.None);
    }

    /// <summary>
    /// The diagram for people who may see a process but not design it (case pages, published versions): shapes, names,
    /// ids and layout stay; what configures execution goes — extension elements (raval:config with connector URLs,
    /// headers, bodies and SOAP envelopes, AI prompts), other engines' attributes, scripts and expressions.
    /// </summary>
    public static string ForViewer(string? xml)
    {
        if (string.IsNullOrWhiteSpace(xml)) return "";
        XDocument doc;
        try { doc = Load(xml); }
        catch (XmlException) { return ""; }
        string[] logic = ["extensionElements", "script", "conditionExpression", "completionCondition", "loopCardinality"];
        doc.Descendants().Where(e => e.Name.Namespace == Bpmn && logic.Contains(e.Name.LocalName) || e.Name.Namespace == Raval || e.Name.Namespace == Camunda)
            .ToList().Remove();
        foreach (var el in doc.Descendants())
            el.Attributes().Where(a => !a.IsNamespaceDeclaration && (a.Name.Namespace == Raval || a.Name.Namespace == Camunda)).ToList().Remove();
        return (doc.Declaration is { } d ? d + "\n" : "") + doc.Root!.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>An unreadable BPMN file, in Persian and at its place in the file (the XML reader's own text is English and technical).</summary>
    public static string XmlProblem(XmlException e)
    {
        if (e.Message.Contains("DTD", StringComparison.OrdinalIgnoreCase))
            return "فایل BPMN نباید DTD (تعریف نوع سند) داشته باشد؛ آن را از ابتدای فایل بردارید.";
        if (e.LineNumber <= 0) return e.Message.Any(c => c is >= '\u0600' and <= '\u06FF') ? e.Message : "فایل BPMN خوانا نیست.";
        static string Fa(int n) => global::Raval.Core.Persian.PersianText.ToPersianDigits(n.ToString());
        return $"فایل BPMN خوانا نیست: ساختار XML در سطر {Fa(e.LineNumber)}، ستون {Fa(e.LinePosition)} درست نیست یا فایل ناقص است.";
    }

    public static ParseResult Parse(string? xml)
    {
        var issues = new List<LintIssue>();
        if (string.IsNullOrWhiteSpace(xml)) return new(null, [LintIssue.Error("empty", "نمودار فرایند خالی است.")]);
        XDocument doc;
        try { doc = Load(xml); }
        catch (XmlException e) { return new(null, [LintIssue.Error("xml", XmlProblem(e))]); }

        var defs = doc.Root;
        if (defs is null || defs.Name != Bpmn + "definitions")
            return new(null, [LintIssue.Error("not_bpmn", "این فایل یک نمودار BPMN 2.0 نیست.")]);

        var messages = defs.Elements(Bpmn + "message").ToDictionary(e => (string?)e.Attribute("id") ?? "", e => (string?)e.Attribute("name") ?? (string?)e.Attribute("id") ?? "");
        var signals = defs.Elements(Bpmn + "signal").ToDictionary(e => (string?)e.Attribute("id") ?? "", e => (string?)e.Attribute("name") ?? (string?)e.Attribute("id") ?? "");
        var errors = defs.Elements(Bpmn + "error").ToDictionary(e => (string?)e.Attribute("id") ?? "",
            e => (Name: (string?)e.Attribute("name"), Code: (string?)e.Attribute("errorCode") ?? (string?)e.Attribute("name") ?? (string?)e.Attribute("id")));

        var processes = defs.Elements(Bpmn + "process").ToList();
        if (processes.Count == 0) return new(null, [LintIssue.Error("no_process", "نمودار هیچ فرایندی ندارد.")]);
        var executable = processes.Where(p => !string.Equals((string?)p.Attribute("isExecutable"), "false", StringComparison.OrdinalIgnoreCase)).ToList();
        XElement process;
        if (executable.Count == 1) process = executable[0];
        else if (executable.Count > 1)
        {
            // pools of a collaboration: the one with content is executed, the others are documentation
            var withContent = executable.Where(p => p.Elements().Any(e => e.Name.Namespace == Bpmn && NodeTypes.Supported.Contains(e.Name.LocalName))).ToList();
            if (withContent.Count != 1) return new(null, [LintIssue.Error("many_processes", "در یک نمودار فقط یک فرایند اجرایی پشتیبانی می‌شود.")]);
            process = withContent[0];
        }
        else if (processes.Count == 1) process = processes[0];
        else return new(null, [LintIssue.Error("no_executable", "هیچ فرایند اجرایی در نمودار نیست.")]);

        var model = new ProcessModel
        {
            Id = (string?)process.Attribute("id") ?? "Process",
            Name = (string?)process.Attribute("name") ?? (string?)defs.Attribute("name"),
            Config = ReadConfig(process, issues, (string?)process.Attribute("id")),
        };
        var ctx = new Ctx(model, issues, messages, signals, errors);
        ParseScope(process, null, ctx);
        // lanes are declared before the nodes; child lanes come after their parents, so the innermost lane wins
        foreach (var lane in model.Lanes.Values)
            foreach (var nid in lane.NodeIds)
                if (model.Nodes.TryGetValue(nid, out var laneNode)) laneNode.Lane = lane.Id;
        foreach (var participant in defs.Elements(Bpmn + "collaboration").Elements(Bpmn + "participant"))
            if ((string?)participant.Attribute("processRef") == model.Id && string.IsNullOrWhiteSpace(model.Name))
                model.Name = (string?)participant.Attribute("name");

        // incoming/outgoing from the flows (more reliable than the optional <incoming>/<outgoing> children)
        foreach (var f in model.Flows.Values)
        {
            if (!model.Nodes.TryGetValue(f.Source, out var s)) { issues.Add(LintIssue.Error("flow_source", $"مبدأ جریان «{f.Id}» پیدا نشد.", f.Id)); continue; }
            if (!model.Nodes.TryGetValue(f.Target, out var t)) { issues.Add(LintIssue.Error("flow_target", $"مقصد جریان «{f.Id}» پیدا نشد.", f.Id)); continue; }
            if (s.Scope != t.Scope) issues.Add(LintIssue.Error("flow_scope", $"جریان «{f.Id}» از مرز زیرفرایند عبور می‌کند.", f.Id));
            s.Outgoing.Add(f.Id);
            t.Incoming.Add(f.Id);
        }
        foreach (var n in model.Nodes.Values.Where(n => n.Type == NodeTypes.BoundaryEvent))
        {
            if (n.AttachedTo is null || !model.Nodes.TryGetValue(n.AttachedTo, out var host))
            {
                issues.Add(LintIssue.Error("boundary_host", $"رویداد مرزی «{n.DisplayName}» به فعالیتی متصل نیست.", n.Id));
                continue;
            }
            if (!host.IsActivity) issues.Add(LintIssue.Error("boundary_host", $"رویداد مرزی «{n.DisplayName}» فقط روی فعالیت‌ها مجاز است.", n.Id));
            host.Boundaries.Add(n.Id);
            n.Scope = host.Scope;
        }
        foreach (var n in model.Nodes.Values.Where(n => n.DefaultFlow is not null))
            if (!n.Outgoing.Contains(n.DefaultFlow!))
            {
                issues.Add(LintIssue.Error("default_flow", $"مسیر پیش‌فرض «{n.DisplayName}» از خود آن خارج نمی‌شود.", n.Id));
                n.DefaultFlow = null;
            }
        return new(model, issues);
    }

    private sealed record Ctx(ProcessModel Model, List<LintIssue> Issues, Dictionary<string, string> Messages, Dictionary<string, string> Signals,
        Dictionary<string, (string? Name, string? Code)> Errors);

    private static void ParseScope(XElement container, string? scope, Ctx ctx)
    {
        foreach (var el in container.Elements())
        {
            if (el.Name.Namespace != Bpmn) continue;
            var local = el.Name.LocalName;
            switch (local)
            {
                case "sequenceFlow":
                    ParseFlow(el, ctx);
                    continue;
                case "laneSet":
                    ParseLanes(el, ctx);
                    continue;
            }
            if (NodeTypes.Unsupported.Contains(local))
            {
                ctx.Issues.Add(LintIssue.Error("unsupported", $"عنصر «{local}» در موتور روال پشتیبانی نمی‌شود.", (string?)el.Attribute("id")));
                continue;
            }
            if (!NodeTypes.Supported.Contains(local)) continue; // documentation, annotations, data objects, groups …
            var node = ParseNode(el, local, scope, ctx);
            if (node is null) continue;
            if (local == NodeTypes.SubProcess) ParseScope(el, node.Id, ctx);
        }
    }

    private static FlowNode? ParseNode(XElement el, string type, string? scope, Ctx ctx)
    {
        var id = (string?)el.Attribute("id");
        if (string.IsNullOrWhiteSpace(id))
        {
            ctx.Issues.Add(LintIssue.Error("no_id", $"یک عنصر «{type}» شناسه ندارد."));
            return null;
        }
        if (ctx.Model.Nodes.ContainsKey(id) || ctx.Model.Flows.ContainsKey(id))
        {
            ctx.Issues.Add(LintIssue.Error("duplicate_id", $"شناسهٔ «{id}» تکراری است.", id));
            return null;
        }
        var n = new FlowNode
        {
            Id = id,
            Type = type,
            Name = Clean((string?)el.Attribute("name")),
            Scope = scope,
            DefaultFlow = (string?)el.Attribute("default"),
            Config = ReadConfig(el, ctx.Issues, id),
        };
        if (string.Equals((string?)el.Attribute(Camunda + "asyncBefore"), "true", StringComparison.OrdinalIgnoreCase) || n.Bool("asyncBefore"))
            n.AsyncBefore = true;

        if (NodeTypes.IsEvent(type)) n.Event = ParseEventDefinition(el, n, ctx);
        if (type == NodeTypes.BoundaryEvent)
        {
            n.AttachedTo = (string?)el.Attribute("attachedToRef");
            n.CancelActivity = !string.Equals((string?)el.Attribute("cancelActivity"), "false", StringComparison.OrdinalIgnoreCase);
        }
        if (type == NodeTypes.SubProcess && string.Equals((string?)el.Attribute("triggeredByEvent"), "true", StringComparison.OrdinalIgnoreCase))
        {
            n.TriggeredByEvent = true;
            ctx.Issues.Add(LintIssue.Error("event_subprocess", $"زیرفرایند رویدادی «{n.DisplayName}» پشتیبانی نمی‌شود؛ از رویداد مرزی استفاده کنید.", id));
        }
        if (type == NodeTypes.ScriptTask)
        {
            n.ScriptFormat = (string?)el.Attribute("scriptFormat");
            n.Script = el.Element(Bpmn + "script")?.Value;
        }
        if (type == NodeTypes.CallActivity)
            n.CalledElement = n.Str("processKey") ?? (string?)el.Attribute("calledElement");
        if (type is NodeTypes.ReceiveTask or NodeTypes.SendTask)
        {
            var mref = (string?)el.Attribute("messageRef");
            n.MessageName = n.Str("message") ?? (mref is not null && ctx.Messages.TryGetValue(mref, out var mn) ? mn : mref);
        }
        if (type == NodeTypes.BusinessRuleTask && n.Str("decisionKey") is null && (string?)el.Attribute(Camunda + "decisionRef") is { } dref)
            n.Config["decisionKey"] = dref;

        var mi = el.Element(Bpmn + "multiInstanceLoopCharacteristics");
        if (mi is not null)
        {
            var cfg = n.Obj("multiInstance");
            n.MultiInstance = new MultiInstanceDef
            {
                Sequential = string.Equals((string?)mi.Attribute("isSequential"), "true", StringComparison.OrdinalIgnoreCase),
                Cardinality = Expr(mi.Element(Bpmn + "loopCardinality")?.Value) ?? Str(cfg, "cardinality"),
                CompletionCondition = Expr(mi.Element(Bpmn + "completionCondition")?.Value) ?? Str(cfg, "completionCondition"),
                Collection = Str(cfg, "collection") ?? Expr((string?)mi.Attribute(Camunda + "collection")),
                ElementVariable = Str(cfg, "elementVariable") ?? (string?)mi.Attribute(Camunda + "elementVariable"),
                OutputCollection = Str(cfg, "outputCollection"),
            };
        }
        if (el.Element(Bpmn + "standardLoopCharacteristics") is not null)
            ctx.Issues.Add(LintIssue.Error("loop", $"حلقهٔ استاندارد روی «{n.DisplayName}» پشتیبانی نمی‌شود؛ از چندنمونه‌ای یا دروازه استفاده کنید.", id));
        ctx.Model.Nodes[id] = n;
        return n;
    }

    private static EventDef ParseEventDefinition(XElement el, FlowNode n, Ctx ctx)
    {
        var defs = el.Elements().Where(e => e.Name.Namespace == Bpmn && e.Name.LocalName.EndsWith("EventDefinition", StringComparison.Ordinal)).ToList();
        if (defs.Count == 0) return new EventDef { Kind = EventKinds.None };
        if (defs.Count > 1) ctx.Issues.Add(LintIssue.Error("multiple_event", $"رویداد «{n.DisplayName}» چند تعریف دارد؛ فقط یکی پشتیبانی می‌شود.", n.Id));
        var d = defs[0];
        var ev = new EventDef();
        switch (d.Name.LocalName)
        {
            case "timerEventDefinition":
            {
                ev.Kind = EventKinds.Timer;
                var duration = d.Element(Bpmn + "timeDuration")?.Value;
                var date = d.Element(Bpmn + "timeDate")?.Value;
                var cycle = d.Element(Bpmn + "timeCycle")?.Value;
                var timer = new TimerDef { BusinessTime = n.Bool("businessTime") };
                if (!string.IsNullOrWhiteSpace(duration)) { timer.Type = "duration"; timer.Value = duration.Trim(); }
                else if (!string.IsNullOrWhiteSpace(date)) { timer.Type = "date"; timer.Value = date.Trim(); }
                else if (!string.IsNullOrWhiteSpace(cycle))
                {
                    var c = cycle.Trim();
                    if (c.StartsWith("cron:", StringComparison.OrdinalIgnoreCase)) { timer.Type = "cron"; timer.Value = c[5..].Trim(); }
                    else if (!c.StartsWith('R') && c.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length == 5) { timer.Type = "cron"; timer.Value = c; }
                    else { timer.Type = "cycle"; timer.Value = c; }
                }
                else timer.Value = "";
                ev.Timer = timer;
                break;
            }
            case "messageEventDefinition":
            {
                ev.Kind = EventKinds.Message;
                var mref = (string?)d.Attribute("messageRef");
                ev.MessageName = n.Str("message") ?? (mref is not null && ctx.Messages.TryGetValue(mref, out var name) ? name : mref);
                break;
            }
            case "signalEventDefinition":
            {
                ev.Kind = EventKinds.Signal;
                var sref = (string?)d.Attribute("signalRef");
                ev.SignalName = n.Str("signal") ?? (sref is not null && ctx.Signals.TryGetValue(sref, out var name) ? name : sref);
                break;
            }
            case "errorEventDefinition":
            {
                ev.Kind = EventKinds.Error;
                var eref = (string?)d.Attribute("errorRef");
                if (eref is not null && ctx.Errors.TryGetValue(eref, out var err)) { ev.ErrorCode = err.Code; ev.ErrorName = err.Name; }
                else if (eref is not null) ev.ErrorCode = eref;
                if (n.Str("errorCode") is { } code) ev.ErrorCode = code;
                break;
            }
            case "terminateEventDefinition": ev.Kind = EventKinds.Terminate; break;
            case "escalationEventDefinition": ev.Kind = EventKinds.Escalation; break;
            case "linkEventDefinition": ev.Kind = EventKinds.Link; ev.LinkName = (string?)d.Attribute("name") ?? n.Name; break;
            case "conditionalEventDefinition": ev.Kind = EventKinds.Conditional; break;
            case "compensateEventDefinition": ev.Kind = EventKinds.Compensate; break;
            case "cancelEventDefinition": ev.Kind = EventKinds.Cancel; break;
            default: ev.Kind = d.Name.LocalName.Replace("EventDefinition", ""); break;
        }
        return ev;
    }

    private static void ParseFlow(XElement el, Ctx ctx)
    {
        var id = (string?)el.Attribute("id");
        if (string.IsNullOrWhiteSpace(id)) { ctx.Issues.Add(LintIssue.Error("no_id", "یک جریان شناسه ندارد.")); return; }
        if (ctx.Model.Flows.ContainsKey(id) || ctx.Model.Nodes.ContainsKey(id)) { ctx.Issues.Add(LintIssue.Error("duplicate_id", $"شناسهٔ «{id}» تکراری است.", id)); return; }
        var cfg = ReadConfig(el, ctx.Issues, id);
        var cond = cfg["condition"];
        ctx.Model.Flows[id] = new SequenceFlow
        {
            Id = id,
            Source = (string?)el.Attribute("sourceRef") ?? "",
            Target = (string?)el.Attribute("targetRef") ?? "",
            Name = Clean((string?)el.Attribute("name")),
            Expression = Expr(el.Element(Bpmn + "conditionExpression")?.Value),
            Condition = cond is JsonObject ? cond.DeepClone() : null,
        };
    }

    private static void ParseLanes(XElement laneSet, Ctx ctx)
    {
        foreach (var lane in laneSet.Elements(Bpmn + "lane"))
        {
            var id = (string?)lane.Attribute("id") ?? Guid.NewGuid().ToString("N");
            var def = new LaneDef { Id = id, Name = Clean((string?)lane.Attribute("name")), Config = ReadConfig(lane, ctx.Issues, id) };
            def.NodeIds.AddRange(lane.Elements(Bpmn + "flowNodeRef").Select(r => r.Value.Trim()).Where(s => s.Length > 0));
            ctx.Model.Lanes[id] = def;
            foreach (var child in lane.Elements(Bpmn + "childLaneSet")) ParseLanes(child, ctx);
        }
    }

    /// <summary>The JSON of &lt;raval:config&gt; (empty object when absent).</summary>
    public static JsonObject ReadConfig(XElement el, List<LintIssue>? issues, string? id)
    {
        var ext = el.Element(Bpmn + "extensionElements");
        var cfg = ext?.Element(Raval + "config");
        if (cfg is null || string.IsNullOrWhiteSpace(cfg.Value)) return [];
        try
        {
            return JsonNode.Parse(cfg.Value) as JsonObject ?? throw new JsonException("not an object");
        }
        catch (JsonException)
        {
            issues?.Add(LintIssue.Error("config_json", "تنظیمات روال این عنصر قابل خواندن نیست (JSON نادرست).", id));
            return [];
        }
    }

    /// <summary>Strips ${…} / #{…} wrappers of expressions written for other engines.</summary>
    public static string? Expr(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if ((s.StartsWith("${", StringComparison.Ordinal) || s.StartsWith("#{", StringComparison.Ordinal)) && s.EndsWith('}')) s = s[2..^1].Trim();
        if (s.StartsWith('=')) s = s[1..].Trim(); // Zeebe FEEL marker
        return s.Length == 0 ? null : s;
    }

    private static string? Str(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Replace('\n', ' ').Replace('\r', ' ').Trim();
}
