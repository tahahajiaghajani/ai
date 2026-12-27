using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Composer.Model;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Composer.Compile;

// §3.4 steps → BPMN: the block-structured plan compiled to a SimpleModel (BpmnWriter writes the XML and the layout).
internal sealed partial class CompileRun
{
    private readonly List<SimpleNode> _nodes = [];
    private readonly List<SimpleFlow> _flows = [];
    private readonly HashSet<string> _nodeIds = new(StringComparer.Ordinal);
    /// <summary>The step each node belongs to (its gateways and rework task too): lint issues name steps.</summary>
    private readonly Dictionary<string, StepInfo> _nodeStep = new(StringComparer.Ordinal);
    /// <summary>The node a path enters a step by: its condition gateway, else its own node.</summary>
    private readonly Dictionary<StepInfo, string> _entry = [];
    /// <summary>What a rejection does at each approval (end | initiator | previous | continue).</summary>
    private readonly Dictionary<StepInfo, string> _onReject = [];
    /// <summary>previous: the step a rejection goes back to.</summary>
    private readonly Dictionary<StepInfo, List<StepInfo>> _backTo = [];
    /// <summary>Blocks a rejection goes back to: a parallel split must not get a second incoming flow (it would be a join).</summary>
    private readonly HashSet<StepInfo> _loopTargets = [];
    private SimpleModel? _model;
    private string? _rejected, _rejectedAll;

    private SimpleModel BuildModel(string name)
    {
        foreach (var s in _all) _nodeIds.Add(s.NodeId);
        _nodeIds.Add("StartEvent_1");
        _nodeIds.Add("EndEvent_1");
        foreach (var s in _all)
        {
            var wanted = (s.Plan.OnReject ?? "").Trim().ToLowerInvariant();
            if (s.Kind != StepKinds.Approval)
            {
                if (wanted.Length > 0 && wanted != "end") Info($"«{s.Name}» تأیید نیست؛ آنچه برای «رد» آن گفته شده بود نادیده گرفته شد.", s.Id);
                continue;
            }
            if (wanted.Length == 0) wanted = "end";
            if (wanted is not ("end" or "initiator" or "previous" or "continue"))
            {
                Warning($"«{s.Plan.OnReject}» برای ردِ «{s.Name}» شناخته نیست؛ رد پرونده را پایان می‌دهد.", s.Id);
                wanted = "end";
            }
            _onReject[s] = wanted;
            if (wanted == "previous" && BackTo(s) is { Count: > 0 } targets) { _backTo[s] = targets; _loopTargets.UnionWith(targets); }
        }

        AddNode("StartEvent_1", "start", "ثبت درخواست", Shows(new JsonObject(), _case, _startStates, closed: false), null);
        var exits = Sequence(_top, [new Exit("StartEvent_1")], inParallel: false);
        if (exits.Count > 0)
        {
            AddNode("EndEvent_1", "end", "پایان", null, null);
            Connect(exits, "EndEvent_1");
        }
        _model = new SimpleModel { Name = name, Key = _processKey, Nodes = _nodes, Flows = _flows, Config = ProcessConfig() };
        return _model;
    }

    // ------------------------------------------------------------------------------------------ graph helpers
    private SimpleNode AddNode(string id, string type, string? name, JsonObject? config, StepInfo? step)
    {
        var node = new SimpleNode { Id = id, Type = type, Name = string.IsNullOrWhiteSpace(name) ? null : name, Config = config };
        _nodes.Add(node);
        if (step is not null) _nodeStep[id] = step;
        return node;
    }

    /// <summary>A node id made from a step's: its own when free, else with «_2», «_3» … (a plan id may end like a suffix).</summary>
    private string Fresh(string wanted)
    {
        var candidate = wanted;
        for (var i = 2; !_nodeIds.Add(candidate); i++) candidate = wanted + "_" + i;
        return candidate;
    }

    private void Connect(IEnumerable<Exit> exits, string to)
    {
        foreach (var e in exits)
            _flows.Add(new SimpleFlow { From = e.From, To = to, Name = e.Name, Condition = e.Default ? null : e.Condition, Default = e.Default });
    }

    private void Flow(string from, string to) => _flows.Add(new SimpleFlow { From = from, To = to });

    /// <summary>Connects the path to the step's node; the node is the step's entry unless a condition gateway is.</summary>
    private void Enter(StepInfo s, string nodeId, List<Exit> incoming, bool entered)
    {
        Connect(incoming, nodeId);
        if (!entered) _entry[s] = nodeId;
    }

    // ------------------------------------------------------------------------------------------ sequences and steps
    /// <summary>Steps one after another; returns the open ends of the last (none when the path ends).</summary>
    private List<Exit> Sequence(IReadOnlyList<StepInfo> steps, List<Exit> incoming, bool inParallel)
    {
        var exits = incoming;
        foreach (var s in steps)
        {
            if (exits.Count == 0)
            {
                Error("bad_kind", $"«{s.Name}» پس از پایانِ مسیرش آمده و هرگز انجام نمی‌شود؛ «پایان» آخرین مرحلهٔ مسیرش است.", s.Id);
                continue;
            }
            exits = Step(s, exits, inParallel);
        }
        return exits;
    }

    /// <summary>A step, behind a gateway «نیاز به این مرحله؟» when it has a condition (yes: the step; default: past it).</summary>
    private List<Exit> Step(StepInfo s, List<Exit> incoming, bool inParallel)
    {
        if (s.Plan.OnlyIf is null) return Body(s, incoming, inParallel, entered: false);
        var gate = AddNode(Fresh($"Gateway_{s.Id}_if"), "exclusiveGateway", "نیاز به این مرحله؟", null, s);
        Connect(incoming, gate.Id);
        _entry[s] = gate.Id;
        // a condition that did not compile (an error says so) never holds: the model stays valid for the preview
        var body = Body(s, [new Exit(gate.Id, "بله", s.OnlyIfExpr ?? "false")], inParallel, entered: true);
        return [.. body, new Exit(gate.Id, "خیر", Default: true)];
    }

    private List<Exit> Body(StepInfo s, List<Exit> incoming, bool inParallel, bool entered)
    {
        switch (s.Kind)
        {
            case StepKinds.Decision:
                return DecisionBlock(s, incoming, inParallel, entered);
            case StepKinds.Parallel:
                return ParallelBlock(s, incoming, entered);
            case StepKinds.End:
                // on a parallel branch a plain end would end that branch only and the join would wait for ever
                Enter(s, AddNode(s.NodeId, inParallel ? "terminateEnd" : "end", s.Name, null, s).Id, incoming, entered);
                return [];
            case StepKinds.Wait:
            {
                var timer = AddNode(s.NodeId, "timer", s.Name, s.Plan.WaitWorking && PlanMoment.Of(s.Plan.Wait) is null ? new JsonObject { ["businessTime"] = true } : null, s);
                timer.Value = WaitFor(s);
                Enter(s, timer.Id, incoming, entered);
                return [new Exit(timer.Id)];
            }
            case StepKinds.Notify:
            {
                var notify = AddNode(s.NodeId, "serviceTask", s.Name, NotifyConfig(s), s);
                Enter(s, notify.Id, incoming, entered);
                return [new Exit(notify.Id)];
            }
            case StepKinds.Operation when !s.Manual:
            {
                var record = string.Equals((s.Plan.Operation?.Type ?? "").Trim(), "record", StringComparison.OrdinalIgnoreCase);
                var node = record
                    ? AddNode(s.NodeId, "serviceTask", s.Name, RecordConfig(s), s)
                    : AddNode(s.NodeId, "businessRuleTask", s.Name, new JsonObject { ["decisionKey"] = s.OperationKey, ["resultVariable"] = "decision_" + s.Id }, s);
                Enter(s, node.Id, incoming, entered);
                return [new Exit(node.Id)];
            }
            default:
            {
                var task = AddNode(s.NodeId, "userTask", TaskName(s), TaskConfig(s), s);
                Enter(s, task.Id, incoming, entered);
                var exits = s.Kind == StepKinds.Approval ? Approval(s, task.Id, inParallel) : [new Exit(task.Id)];
                Timer(s, task.Id, exits, inParallel);
                return exits;
            }
        }
    }

    private string WaitDuration(StepInfo s)
    {
        if (string.IsNullOrWhiteSpace(s.Plan.Wait))
        {
            Error("bad_duration", $"برای «{s.Name}» گفته نشده چه مدت منتظر می‌ماند.", s.Id);
            return "P1D";
        }
        if (Duration(s.Plan.Wait, $"زمان انتظار «{s.Name}»", s.Id, working: s.Plan.WaitWorking) is not { } wait) return "P1D";
        s.DueText = CompileText.Duration(wait, s.Plan.WaitWorking);
        return wait.ToString();
    }

    /// <summary>The form a node shows and what may be entered in it there. Of a form that is only described
    /// (<see cref="CompileOptions.ProcessOnly"/>) nothing is said: it does not exist.</summary>
    /// <param name="closed">What the step does not enter is read-only for its performer (fields of later versions of the form too).</param>
    private JsonObject Shows(JsonObject node, FormInfo form, List<(FieldInfo Field, string State)> states, bool closed = true)
    {
        if (options.ProcessOnly && form.IsNew) return node;
        node["form"] = form.Role == FormRoles.Step ? new JsonObject { ["key"] = form.Key, ["mode"] = "task" } : new JsonObject { ["key"] = form.Key };
        node["fieldStates"] = StatesJson(states);
        if (closed) node["defaultFieldState"] = "readonly";
        return node;
    }

    private JsonObject TaskConfig(StepInfo s)
    {
        var c = new JsonObject();
        if (s.Assignment is { } a) c["assignment"] = a.DeepClone();
        // («درخواست‌دهنده تأیید می‌کند که مشکل حل شده»: whoever started says so themselves — an approval of the engine's would go to their manager, by the four-eyes rule)
        var own = s.Kind == StepKinds.Approval && Rule(s.Assignment) == "initiator";
        if (s.Kind == StepKinds.Approval && !own) c["approval"] = true;
        Shows(c, s.StepForm ?? _case, s.States);
        if (s.DueBy is { } by) c["due"] = new JsonObject { ["expression"] = by, ["businessTime"] = true };
        else if (s.Due is { } due) c["due"] = new JsonObject { ["duration"] = due.ToString(), ["businessTime"] = true };
        if (s.WarnBefore is { } near && c["due"] is JsonObject limit) limit["warnBefore"] = near.ToString();
        if ((s.Outcomes ?? (own ? EngineDefaults(true) : null)) is { } outcomes) c["outcomes"] = outcomes.DeepClone();
        if (s.Reminders is { } reminders) c["reminders"] = reminders.DeepClone();
        if (s.Escalations is { } escalations) c["escalations"] = escalations.DeepClone();
        return c;
    }

    private JsonObject NotifyConfig(StepInfo s)
    {
        var connector = new JsonObject
        {
            ["type"] = "notification",
            ["to"] = (s.NotifyTo ?? new JsonArray("initiator")).DeepClone(),
            ["title"] = PlainTemplate(s.Name),
        };
        var message = (s.Plan.Notice?.Message ?? "").Replace('ي', 'ی').Replace('ك', 'ک').Trim();
        if (message.Length > 0) connector["body"] = PlainTemplate(message);
        return new JsonObject { ["connector"] = connector };
    }

    /// <summary>A record in another form: the engine copies the case variables named like its fields. Said when that
    /// leaves it empty or without a field it requires (the designer maps them).</summary>
    private JsonObject RecordConfig(StepInfo s)
    {
        var target = catalog.Forms.First(f => f.Key == s.OperationKey);
        var keys = _forms.SelectMany(f => f.Fields).Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        if (!target.Fields.Any(f => keys.Contains(f.Key)))
            Warning($"هیچ‌یک از اطلاعات پرونده هم‌نام فیلدهای «{target.Title}» نیست؛ «{s.Name}» رکوردی خالی ثبت می‌کند تا نگاشت آن را در طراح فرایند کامل کنید.", s.Id);
        var missing = target.Fields.Where(f => f.Required && !keys.Contains(f.Key)).Select(f => f.Label).ToList();
        if (missing.Count > 0)
            Warning($"{CompileText.Quoted(missing)} در «{target.Title}» لازم است اما در پرونده نیست؛ «{s.Name}» خطا می‌دهد مگر نگاشت آن را در طراح فرایند کامل کنید.", s.Id);
        return new JsonObject { ["connector"] = new JsonObject { ["type"] = "formRecord", ["formKey"] = target.Key } };
    }

    // ------------------------------------------------------------------------------------------ approvals
    /// <summary>An approval's outcome gateway «نتیجه؟»: approval goes on; a rejection does what <see cref="PlanStep.OnReject"/> says.</summary>
    private List<Exit> Approval(StepInfo s, string taskId, bool inParallel)
    {
        var onReject = _onReject.GetValueOrDefault(s, "end");
        if (onReject == "continue") return [new Exit(taskId)];
        var gate = AddNode(Fresh($"Gateway_{s.Id}_outcome"), "exclusiveGateway", "نتیجه؟", null, s);
        Flow(taskId, gate.Id);
        // with outcomes of its own, every outcome that is not negative goes on; a negative one is a rejection
        var goOn = s.Outcomes is null ? ["approve"]
            : s.Outcomes.OfType<JsonObject>().Where(o => J.Str(o, "type") != "negative").Select(o => J.Str(o, "key")).OfType<string>().ToList();
        if (goOn.Count == 0) goOn = ["approve"];
        var approve = new Exit(gate.Id, "تأیید", string.Join(" || ", goOn.Select(k => $"tasks.{taskId}.outcome == {Js(k)}")));
        var reject = new Exit(gate.Id, "رد", Default: true);
        switch (onReject)
        {
            case "previous" when _backTo.TryGetValue(s, out var targets) && targets.All(_entry.ContainsKey):
                GoBack(s, reject, targets, inParallel);
                break;
            case "previous" or "initiator":
                if (onReject == "previous")
                    Info($"پیش از «{s.Name}» مرحله‌ای نیست که رد به آن برگردد؛ درخواست برای اصلاح به آغازکننده برمی‌گردد.", s.Id);
                Rework(s, reject, inParallel);
                break;
            default:
                Connect([reject], RejectedEnd(inParallel));
                break;
        }
        return [approve];
    }

    /// <summary>A rejection goes back to the step before that this case came to: a step only some cases need is no place to go back to in the others —
    /// it would be passed by and whoever refused would have the same request again. Where there is none, whoever began corrects it.</summary>
    private void GoBack(StepInfo s, Exit reject, List<StepInfo> targets, bool inParallel)
    {
        var maybe = targets.TakeWhile(t => Needed(t) is not null).ToList();
        var sure = targets.Skip(maybe.Count).FirstOrDefault();
        if (maybe.Count == 0) { Connect([reject], _entry[sure!]); return; }
        var gate = AddNode(Fresh($"Gateway_{s.Id}_back"), "exclusiveGateway", "برگشت به کدام مرحله؟", null, s);
        Connect([reject], gate.Id);
        foreach (var t in maybe) _flows.Add(new SimpleFlow { From = gate.Id, To = _entry[t], Name = t.Name, Condition = Needed(t) });
        if (sure is not null) _flows.Add(new SimpleFlow { From = gate.Id, To = _entry[sure], Name = sure.Name, Default = true });
        else Rework(s, new Exit(gate.Id, "آغازکننده", Default: true), inParallel);
        Info($"رد «{s.Name}» به «{targets[0].Name}» برمی‌گردد؛ در پرونده‌ای که آن مرحله لازم نبوده، به {(targets.Count > 1 ? $"«{targets[1].Name}»" : "آغازکننده")}.", s.Id);
    }

    /// <summary>The initiator corrects the request (the start form's fields) and sends it again — to the approval's entry,
    /// so its condition is decided again on the corrected data — or withdraws it (as <c>BpmnWriter.ApprovalChain</c>).</summary>
    private void Rework(StepInfo s, Exit reject, bool inParallel)
    {
        var again = Shows(new JsonObject { ["assignment"] = new JsonObject { ["rule"] = "initiator" } }, _case, _startStates);
        again["outcomes"] = new JsonArray(
            new JsonObject { ["key"] = "resubmit", ["label"] = "ارسال دوباره", ["type"] = "positive" },
            new JsonObject { ["key"] = "withdraw", ["label"] = "انصراف", ["type"] = "negative" });
        var rework = AddNode(Fresh($"Activity_{s.Id}_rework"), "userTask", "اصلاح درخواست", again, s);
        s.ReworkNodeId = rework.Id;
        Connect([reject], rework.Id);
        var gate = AddNode(Fresh($"Gateway_{s.Id}_rework"), "exclusiveGateway", "ارسال دوباره؟", null, s);
        Flow(rework.Id, gate.Id);
        _flows.Add(new SimpleFlow { From = gate.Id, To = _entry[s], Name = "بله", Condition = $"tasks.{rework.Id}.outcome == \"resubmit\"" });
        _flows.Add(new SimpleFlow { From = gate.Id, To = RejectedEnd(inParallel), Name = "انصراف", Default = true });
    }

    /// <summary>The end «رد شد»: a terminate end on a parallel branch, so the other branches stop with it.</summary>
    private string RejectedEnd(bool inParallel)
    {
        if (inParallel) return _rejectedAll ??= AddNode(Fresh("EndEvent_RejectedAll"), "terminateEnd", "رد شد", null, null).Id;
        return _rejected ??= AddNode(Fresh("EndEvent_Rejected"), "end", "رد شد", null, null).Id;
    }

    /// <summary>The earlier step the plan names for a rejection (<see cref="PlanStep.RejectTo"/>), when every path here goes past it and
    /// none out of a parallel branch.</summary>
    private StepInfo? Named(StepInfo s)
    {
        if (string.IsNullOrWhiteSpace(s.Plan.RejectTo)) return null;
        var named = StepById(s.Plan.RejectTo);
        if (named is { Person: true } && s.Before.Contains(named) && s.Ancestors().TakeWhile(a => a != named.Parent).All(a => a.Kind == StepKinds.Decision)) return named;
        Info($"رد «{s.Name}» نمی‌تواند به «{named?.Name ?? s.Plan.RejectTo}» برگردد؛ به مرحلهٔ پیش از آن برمی‌گردد.", s.Id);
        return null;
    }

    /// <summary>The steps a rejection may go back to, the nearest first (<see cref="Named"/>, <see cref="PreviousOf"/>): each one only some cases come to is followed
    /// by the one before it, up to the first every case comes to.</summary>
    private List<StepInfo> BackTo(StepInfo s)
    {
        var to = new List<StepInfo>();
        for (var x = Named(s) ?? PreviousOf(s); x is not null; x = PreviousOf(x))
        {
            to.Add(x);
            if (!Sometimes(x)) break;
        }
        return to;
    }

    /// <summary>Not every case that comes this far has somebody do this step (or one of the steps of a block).</summary>
    private static bool Sometimes(StepInfo x) =>
        x.Plan.OnlyIf is not null || x.Kind == StepKinds.Decision && !(x.BranchConditions.Any(b => b.Default) && x.Branches.All(b => b.Any(y => y.Person || y.IsBlock)));

    /// <summary>When a case needs a step, as an expression; null when every case does.</summary>
    private static string? Needed(StepInfo x)
    {
        var when = new List<string>();
        if (x.Plan.OnlyIf is not null) when.Add(x.OnlyIfExpr ?? "false");
        if (x.Kind == StepKinds.Decision && Sometimes(x))
        {
            // the ways somebody does something on; the default way is taken when no other is
            var ways = Enumerable.Range(0, x.Branches.Count).Where(i => x.Branches[i].Any(y => y.Person || y.IsBlock)).ToList();
            var others = x.BranchConditions.Where(b => !b.Default).Select(b => Paren(b.Expr ?? "false")).ToList();
            var taken = ways.Where(i => !x.BranchConditions[i].Default).Select(i => Paren(x.BranchConditions[i].Expr ?? "false")).ToList();
            if (ways.Any(i => x.BranchConditions[i].Default)) taken.Add(others.Count == 0 ? "true" : $"!({string.Join(" || ", others)})");
            when.Add(taken.Count == 0 ? "false" : string.Join(" || ", taken));
        }
        return when.Count == 0 ? null : when.Count == 1 ? when[0] : string.Join(" && ", when.Select(Paren));
    }

    /// <summary>
    /// Where «back to the previous step» goes: the nearest earlier step of the same path that a person does (or a block),
    /// else — on a decision's branch — the one before the decision. Never out of a parallel branch: the other branches
    /// would be waiting at the join.
    /// </summary>
    private StepInfo? PreviousOf(StepInfo s)
    {
        var siblings = s.Parent is null ? _top : s.Parent.Branches[s.BranchIndex];
        for (var j = siblings.IndexOf(s) - 1; j >= 0; j--)
            if (siblings[j].Person || siblings[j].IsBlock) return siblings[j];
        return s.Parent is { Kind: StepKinds.Decision } p ? PreviousOf(p) : null;
    }

    // ------------------------------------------------------------------------------------------ blocks
    /// <summary>
    /// An exclusive split with each branch's condition, the branches, and an exclusive merge. The «otherwise» branch is the
    /// default; without one it is the last branch where one of the conditions always holds (<see cref="Rest"/>), else the path past
    /// the block: what the person said happens in some cases happens in no other.
    /// </summary>
    private List<Exit> DecisionBlock(StepInfo s, List<Exit> incoming, bool inParallel, bool entered)
    {
        if (s.Branches.Count == 0)
        {
            Error("empty_branch", $"تصمیم «{s.Name}» هیچ مسیری ندارد.", s.Id);
            return incoming;
        }
        var split = AddNode(s.NodeId, "exclusiveGateway", s.Name, null, s);
        Enter(s, split.Id, incoming, entered);
        var defaults = Enumerable.Range(0, s.Branches.Count).Where(i => s.BranchConditions[i].Default).ToList();
        foreach (var extra in defaults.Skip(1))
            Error("bad_condition", $"تصمیم «{s.Name}» بیش از یک مسیر «در غیر این صورت» دارد («{BranchName(s, extra)}»).", s.Id);
        var defaultIndex = defaults.Count > 0 ? defaults[0] : -1;
        if (defaultIndex < 0 && s.Branches.Count > 1) defaultIndex = Rest(s);
        if (s.Branches.Count == 1 && defaultIndex == 0)
            Warning($"تصمیم «{s.Name}» فقط مسیر «در غیر این صورت» دارد و همیشه همان می‌رود.", s.Id);
        var exits = new List<Exit>();
        for (var i = 0; i < s.Branches.Count; i++)
        {
            var (_, expr, isDefault, _) = s.BranchConditions[i];
            Exit first;
            if (i == defaultIndex) first = new Exit(split.Id, BranchName(s, i), Default: true);
            else
            {
                if (!isDefault && s.Plan.Branches[i]?.When is null)
                    Error("bad_condition", $"مسیر «{BranchName(s, i)}» از تصمیم «{s.Name}» شرط ندارد.", s.Id);
                first = new Exit(split.Id, BranchName(s, i), expr ?? "false");
            }
            exits.AddRange(Sequence(s.Branches[i], [first], inParallel));
        }
        if (defaultIndex < 0) exits.Add(new Exit(split.Id, "در غیر این صورت", Default: true));
        if (exits.Count <= 1) return exits;
        var merge = AddNode(Fresh($"Gateway_{s.Id}_merge"), "exclusiveGateway", null, null, s);
        Connect(exits, merge.Id);
        return [new Exit(merge.Id)];
    }

    /// <summary>Most choices no way is said for that are named.</summary>
    private const int MaxLeft = 8;

    /// <summary>
    /// The way a decision without «در غیر این صورت» goes when none of its conditions holds: its last branch where one of them always does — every
    /// choice of a field, yes and no, approved and refused, a whole range of numbers —, else past the block (-1). What the conditions leave
    /// out is told, by name where it is a number or a choice («درخواست‌ها سه نوع است: برقی، مکانیکی و ساختمانی» with nobody for «ساختمانی»): the person may have forgotten it.
    /// </summary>
    private int Rest(StepInfo s)
    {
        var last = s.Branches.Count - 1;
        var when = s.Plan.Branches.Select(b => b?.When).OfType<PlanCondition>().ToList();
        if (when.Count < s.Branches.Count || s.BranchConditions.Any(b => b.Failed)) return -1;
        var gaps = when.Any(w => w.Any.Count > 0) ? null : ConditionRanges.Gaps(when);
        List<string> left = [];
        if (gaps is null ? !Every(when, out left) : gaps.Any(g => !g.Point))
        {
            if (gaps?.Where(g => g.From is not null && g.To is not null).ToList() is { Count: > 0 } holes)
                Warning($"شرح نمی‌گوید اگر «{ConditionRanges.Field(when[0])}» {string.Join(" یا ", holes.Select(g => g.Point ? $"درست «{g.From}»" : $"بین «{g.From}» و «{g.To}»"))} باشد چه شود؛ آن‌گاه هیچ‌یک از مسیرهای «{s.Name}» انجام نمی‌شود. اگر باید کاری انجام شود، بگویید.", s.Id);
            else if (left.Count > 0)
                Warning($"در «{s.Name}» برای {string.Join(" یا ", left.Take(MaxLeft).Select(x => $"«{x}»"))}{(left.Count > MaxLeft ? " یا …" : "")} راهی گذاشته نشد و آن‌گاه هیچ‌یک از مسیرهایش انجام نمی‌شود. اگر باید کاری انجام شود، بگویید.", s.Id);
            else Info($"هرگاه هیچ‌کدام از شرط‌های «{s.Name}» برقرار نباشد، هیچ‌یک از مسیرهایش انجام نمی‌شود و روال ادامه می‌یابد.", s.Id);
            return -1;
        }
        var (text, expr, _, failed) = s.BranchConditions[last];
        s.BranchConditions[last] = (text, expr, true, failed);
        if (gaps is { Count: > 0 })
            Warning($"شرح نمی‌گوید اگر «{ConditionRanges.Field(when[0])}» درست {string.Join(" یا ", gaps.Select(g => $"«{g.From}»"))} باشد چه شود؛ آن‌گاه مسیر «{BranchName(s, last)}» می‌رود.", s.Id);
        return last;
    }

    /// <summary>Whether one of these conditions, none of them over a number, always holds; of one field's choices, also those none of them speaks of.</summary>
    private bool Every(List<PlanCondition> when, out List<string> left)
    {
        left = [];
        if (when.Any(c => c.All.Count + c.Any.Count > 0)) return false;
        if (when[0].Against is not null) return ConditionRanges.AllSides(when);
        // «تأیید شد … رد شد …»: every outcome of the step
        if (when.All(c => !string.IsNullOrWhiteSpace(c.Step)))
        {
            if (when.Select(c => c.Step).Distinct().Count() > 1 || when.Any(c => Op(c.Op) is not (null or ConditionOps.Eq)) || StepById(when[0].Step) is not { } step) return false;
            var all = (step.Outcomes ?? EngineDefaults(step.Kind == StepKinds.Approval)).OfType<JsonObject>().Select(o => J.Str(o, "key")).OfType<string>().ToHashSet(StringComparer.Ordinal);
            all.ExceptWith(when.Select(c => OutcomeOf(step, PersianText.Clean(c.Outcome) is { Length: > 0 } o ? o : c.Value)?.Key).OfType<string>());
            return all.Count == 0;
        }
        if (ComposerText.Norm(when[0].Field) is not { Length: > 0 } label || when.Any(c => ComposerText.Norm(c.Field) != label)
            || _forms.SelectMany(f => f.Fields).FirstOrDefault(f => f.Aliases.Any(a => ComposerText.Norm(a) == label)) is not { } field) return false;
        if (FieldTypes.Boolean.Contains(field.Type)) return when.Any(c => Op(c.Op) == ConditionOps.IsTrue) && when.Any(c => Op(c.Op) == ConditionOps.IsFalse);
        if (field.Type is not ("select" or "radio") || field.Options.Count == 0) return false;
        var open = field.Options.Select(o => o.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var c in when)
        {
            var named = (PersianText.Clean(c.Value) is { Length: > 0 } v ? c.Values.Append(v) : c.Values).Select(x => Chosen(field, x)).OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (Op(c.Op) is null or ConditionOps.Eq or ConditionOps.In) open.ExceptWith(named);
            else if (Op(c.Op) == ConditionOps.Neq) open.IntersectWith(named);
            else return false;
        }
        // (a choice that a step of its own is for, beside this decision, is spoken of)
        var beside = Reading.TextEvidence.Conditions(Pipeline.PlanParser.Flatten(plan.Steps)).Where(c => !when.Contains(c) && ComposerText.Norm(c.Field) == label && Op(c.Op) is null or ConditionOps.Eq or ConditionOps.In)
            .SelectMany(c => c.Values.Append(c.Value ?? "")).Select(x => Chosen(field, x)).ToHashSet(StringComparer.Ordinal);
        left.AddRange(field.Options.Where(o => open.Contains(o.Value) && !beside.Contains(o.Value)).Select(o => o.Label));
        return open.Count == 0;
    }

    /// <summary>
    /// A parallel split, the branches and a parallel join. The join waits for one token per incoming flow, so a branch
    /// with several open ends merges them first; a branch that ends the case adds none.
    /// </summary>
    private List<Exit> ParallelBlock(StepInfo s, List<Exit> incoming, bool entered)
    {
        var branches = Enumerable.Range(0, s.Branches.Count).Where(i => s.Branches[i].Count > 0).ToList();
        foreach (var i in Enumerable.Range(0, s.Branches.Count).Where(i => s.Branches[i].Count == 0))
            Warning($"مسیر «{BranchName(s, i)}» از «{s.Name}» مرحله‌ای ندارد.", s.Id);
        if ((s.Plan.Branches ?? []).Any(b => b?.When is not null || b?.Otherwise == true))
            Warning($"مسیرهای «{s.Name}» با هم انجام می‌شوند؛ شرط مسیرها نادیده گرفته شد (برای مسیر شرطی «تصمیم» بگذارید).", s.Id);
        if (branches.Count == 0)
        {
            Error("empty_branch", $"«{s.Name}» هیچ مسیری با مرحله ندارد.", s.Id);
            return incoming;
        }
        if (!entered && (incoming.Count > 1 || _loopTargets.Contains(s)))
        {
            // a parallel gateway with several incoming flows is a join: paths meet before the split
            var gate = AddNode(Fresh($"Gateway_{s.Id}_in"), "exclusiveGateway", null, null, s);
            Connect(incoming, gate.Id);
            _entry[s] = gate.Id;
            incoming = [new Exit(gate.Id)];
            entered = true;
        }
        var split = AddNode(s.NodeId, "parallelGateway", s.Name, null, s);
        Enter(s, split.Id, incoming, entered);
        var joins = new List<Exit>();
        foreach (var i in branches)
        {
            var ends = Sequence(s.Branches[i], [new Exit(split.Id, BranchName(s, i))], inParallel: true);
            if (ends.Count == 0) continue;
            if (ends.Count > 1)
            {
                var merge = AddNode(Fresh($"Gateway_{s.Id}_b{i + 1}"), "exclusiveGateway", null, null, s);
                Connect(ends, merge.Id);
                ends = [new Exit(merge.Id)];
            }
            joins.Add(ends[0]);
        }
        if (joins.Count == 0) return [];
        var join = AddNode(Fresh($"Gateway_{s.Id}_join"), "parallelGateway", null, null, s);
        Connect(joins, join.Id);
        return [new Exit(join.Id)];
    }

    /// <summary>A branch's name in the preview and on its flow: its own, its condition in words, or «مسیر n».</summary>
    private static string BranchName(StepInfo s, int i)
    {
        if (PersianText.Clean(s.Plan.Branches.ElementAtOrDefault(i)?.Name) is { Length: > 0 } name) return name;
        if (s.Kind == StepKinds.Decision && i < s.BranchConditions.Count && s.BranchConditions[i].Text is { Length: > 0 } text) return text;
        return $"مسیر {CompileText.Digits(i + 1)}";
    }
}
