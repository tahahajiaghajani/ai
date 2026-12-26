using System.Text.Json.Nodes;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Demo;

/// <summary>
/// Building blocks of a demo process: <see cref="SimpleModel"/> nodes and flows with the raval:config the engine reads
/// (assignment, form, fieldStates, defaultFieldState, approval, due, notification connector), so that every demo process
/// is drawn the same way and lints clean. <see cref="BpmnWriter"/> lays them out. Assignments come from
/// <see cref="DemoContext.Assign"/> (they need the directory's ids). The JSON given to a builder is copied, so one
/// <see cref="States"/> object or assignment may serve several nodes. DemoHr.cs is the worked example (approvals with their
/// gateways, a condition on a case variable, a parallel split and join, notifications, per-step field states).
/// </summary>
public static class DemoBpmn
{
    /// <summary>The start event; with <paramref name="formKey"/> the case form people fill to start (its record is the case's).</summary>
    /// <param name="fieldStates">Fields the start hides or makes read-only, e.g. <c>States(("hidden", ["hrNote"]))</c>.</param>
    public static SimpleNode Start(string id, string name, string? formKey = null, JsonObject? fieldStates = null)
    {
        var config = new JsonObject();
        if (formKey is not null) config["form"] = new JsonObject { ["key"] = formKey };
        if (fieldStates is { Count: > 0 }) config["fieldStates"] = fieldStates.DeepClone();
        return new SimpleNode { Id = id, Type = "start", Name = name, Config = config };
    }

    /// <summary>
    /// A person's step (user task). With <paramref name="formKey"/> it shows the case form (the start form's key: the same
    /// record) with <paramref name="defaultFieldState"/> for every field (read-only by default: a step reviews, it does not
    /// rewrite) and <paramref name="fieldStates"/> for its own fields. <paramref name="due"/> is an ISO duration in business
    /// time (every demo step has one; the linter warns without it). No escalation: the package is imported weeks later.
    /// </summary>
    /// <param name="outcomes">The step's buttons ([{key, label, requireComment?}]); none: one «انجام شد».</param>
    public static SimpleNode Task(string id, string name, JsonObject assignment, string? formKey = null, string due = "P1D",
        JsonObject? fieldStates = null, string defaultFieldState = "readonly", JsonArray? outcomes = null, bool approval = false, int? priority = null)
    {
        var config = new JsonObject
        {
            ["assignment"] = assignment.DeepClone(),
            ["due"] = new JsonObject { ["duration"] = due, ["businessTime"] = true },
        };
        if (approval) config["approval"] = true;
        if (outcomes is not null) config["outcomes"] = outcomes.DeepClone();
        if (formKey is not null)
        {
            config["form"] = new JsonObject { ["key"] = formKey };
            config["defaultFieldState"] = defaultFieldState;
            if (fieldStates is { Count: > 0 }) config["fieldStates"] = fieldStates.DeepClone();
        }
        if (priority is { } p) config["priority"] = p;
        return new SimpleNode { Id = id, Type = "userTask", Name = name, Config = config };
    }

    /// <summary>An approval: a <see cref="Task"/> with the outcomes approve («تأیید») and reject («رد»، which needs a
    /// comment), or <paramref name="outcomes"/> (e.g. approve and «نیاز به اصلاح»). Follow it with an <see cref="Xor"/> whose
    /// <see cref="Flow"/> on <see cref="Approved"/> (or <see cref="OutcomeIs"/>) goes on and whose <see cref="Default"/> goes
    /// to the reject path. The maker-checker rule keeps the initiator off it.</summary>
    public static SimpleNode Approval(string id, string name, JsonObject assignment, string? formKey = null, string due = "P1D", JsonObject? fieldStates = null,
        JsonArray? outcomes = null) =>
        Task(id, name, assignment, formKey, due, fieldStates, outcomes: outcomes, approval: true);

    /// <summary>The condition «this approval was approved»: <c>tasks.&lt;id&gt;.outcome == "approve"</c>.</summary>
    public static string Approved(string taskId) => OutcomeIs(taskId, "approve");

    /// <summary>The condition «this step ended with the outcome <paramref name="key"/>»: <c>tasks.&lt;id&gt;.outcome == "key"</c>
    /// (the engine keeps each step's outcome under tasks.&lt;node id&gt;).</summary>
    public static string OutcomeIs(string taskId, string key) => $"tasks.{taskId}.outcome == \"{key}\"";

    /// <summary>The condition «the case was started by <paramref name="person"/>» (<c>initiator == "id"</c>: the engine gives
    /// every condition the initiator's id), e.g. the CEO, whom no manager above approves: a gateway on it sends the CEO's own
    /// request another way instead of to a manager the organisation does not have.</summary>
    public static string InitiatorIs(Guid person) => $"initiator == \"{person}\"";

    /// <summary>The condition «<paramref name="person"/> did this step» — themselves or through whoever acted for them (the
    /// engine keeps who completed each step under tasks.&lt;id&gt;.by, and for whom under onBehalfOf): e.g. the CEO already
    /// approved, as the direct manager or in place of a deputy who started the case, so no second approval of theirs follows.</summary>
    public static string DoneBy(string taskId, Guid person) => $"(tasks.{taskId}.onBehalfOf || tasks.{taskId}.by) == \"{person}\"";

    /// <summary>A step's buttons for <see cref="Task"/> or <see cref="Approval"/>: <c>Outcomes(new("approve", "تأیید"),
    /// new("revise", "نیاز به اصلاح", "negative", RequireComment: true))</c>. A rework loop is a flow from the step's gateway on
    /// <c>OutcomeIs(step, "revise")</c> to a task of <see cref="DemoAssignments.Initiator"/> that flows back to the step.</summary>
    public static JsonArray Outcomes(params DemoOutcome[] outcomes) => new([.. outcomes.Select(o =>
    {
        var x = new JsonObject { ["key"] = o.Key, ["label"] = o.Label, ["type"] = o.Type };
        if (o.RequireComment) x["requireComment"] = true;
        return (JsonNode?)x;
    })]);

    /// <summary>A notification (service task) to <paramref name="to"/>: "initiator", "participants", "assignees" or
    /// principals; <paramref name="title"/> and <paramref name="body"/> may hold {{variable}} placeholders. The notice links to
    /// the case.</summary>
    public static SimpleNode Notify(string id, string name, string title, string? body = null, params string[] to)
    {
        var connector = new JsonObject
        {
            ["type"] = "notification",
            ["to"] = new JsonArray([.. (to.Length == 0 ? ["initiator"] : to).Select(t => (JsonNode?)t)]),
            ["title"] = title,
        };
        if (body is not null) connector["body"] = body;
        return Service(id, name, connector);
    }

    /// <summary>A service task running a connector (<c>{type: "formRecord" | "notification" | …, …}</c>, as the designer's
    /// connector panel writes it; the linter checks its fields).</summary>
    public static SimpleNode Service(string id, string name, JsonObject connector) =>
        new() { Id = id, Type = "serviceTask", Name = name, Config = new JsonObject { ["connector"] = connector.DeepClone() } };

    /// <summary>An exclusive gateway (one way out: the first flow whose condition holds, else the default).</summary>
    public static SimpleNode Xor(string id, string name) => new() { Id = id, Type = "exclusiveGateway", Name = name };

    /// <summary>A parallel gateway (split: every way at once; join: waits for all).</summary>
    public static SimpleNode And(string id, string name) => new() { Id = id, Type = "parallelGateway", Name = name };

    /// <summary>An end event; its name is the case's end («تأیید و ثبت شد»، «رد شد» …) that lists and tests read.</summary>
    public static SimpleNode End(string id, string name) => new() { Id = id, Type = "end", Name = name };

    /// <summary>A sequence flow, with a JavaScript condition over the case's variables when it leaves an exclusive gateway.</summary>
    public static SimpleFlow Flow(string from, string to, string? name = null, string? condition = null) =>
        new() { From = from, To = to, Name = name, Condition = condition };

    /// <summary>The default flow of an exclusive gateway (taken when no condition holds; every demo gateway has one).</summary>
    public static SimpleFlow Default(string from, string to, string? name = null) => new() { From = from, To = to, Name = name, Default = true };

    /// <summary>Flows along a chain of nodes: <c>Chain("start", "review", "end")</c>.</summary>
    public static IEnumerable<SimpleFlow> Chain(params string[] ids)
    {
        for (var i = 0; i + 1 < ids.Length; i++) yield return Flow(ids[i], ids[i + 1]);
    }

    /// <summary>Field states of a step: <c>States(("required", ["a", "b"]), ("hidden", ["c"]))</c> →
    /// <c>{a: "required", b: "required", c: "hidden"}</c> (states: hidden, readonly, editable, required).</summary>
    public static JsonObject States(params (string State, string[] Fields)[] groups)
    {
        var o = new JsonObject();
        foreach (var (state, fields) in groups)
            foreach (var f in fields) o[f] = state;
        return o;
    }

    /// <summary>A model from its nodes and flows.</summary>
    public static SimpleModel Model(IEnumerable<SimpleNode> nodes, IEnumerable<SimpleFlow> flows) => new() { Nodes = [.. nodes], Flows = [.. flows] };
}

/// <summary>A button of a step (<see cref="DemoBpmn.Outcomes"/>): its key (Latin, what conditions read), its Persian label,
/// its look (positive, negative, neutral) and whether it needs a comment.</summary>
public sealed record DemoOutcome(string Key, string Label, string Type = "positive", bool RequireComment = false);

/// <summary>
/// Assignment rules of demo steps by the directory's names (<see cref="DemoContext.Assign"/>): the ids the engine needs are
/// looked up, the names go along for the designer.
/// </summary>
public sealed class DemoAssignments
{
    private readonly DemoContext _ctx;
    internal DemoAssignments(DemoContext ctx) => _ctx = ctx;

    /// <summary>The person who started the case.</summary>
    public JsonObject Initiator() => new() { ["rule"] = "initiator" };

    /// <summary>The initiator's manager (their manager, else the manager of their unit or the first unit above it with one).</summary>
    public JsonObject InitiatorManager() => new() { ["rule"] = "initiatorManager" };

    /// <summary>The initiator's manager <paramref name="levels"/> levels up (2: the manager's manager).</summary>
    public JsonObject ManagerChain(int levels) => new() { ["rule"] = "managerChain", ["levels"] = levels };

    /// <summary>The manager of whoever did the case's previous person's step (themselves or through whoever acted for them):
    /// e.g. the approval one level above a reviewer who manages the unit whose approval would come to him next, so that
    /// nobody approves one case twice.</summary>
    public JsonObject PreviousAssigneeManager() => new() { ["rule"] = "previousAssigneeManager" };

    /// <summary>One person.</summary>
    public JsonObject Person(string username) => new()
    {
        ["rule"] = "user",
        ["principals"] = new JsonArray(new JsonObject { ["type"] = "user", ["id"] = _ctx.User(username).ToString(), ["name"] = _ctx.NameOf(username) }),
    };

    /// <summary>A group's members as a queue (each sees the step; the first to take it does it).</summary>
    public JsonObject Group(string groupKey) => new()
    {
        ["rule"] = "candidates",
        ["principals"] = new JsonArray(new JsonObject { ["type"] = "group", ["id"] = _ctx.Group(groupKey).ToString() }),
    };

    /// <summary>The holders of a business role in a unit (default: the whole organisation, sub-units included): one holder is
    /// assigned the step, several share it as a queue.</summary>
    public JsonObject Role(string code, string unitKey = DemoDirectory.RootKey, bool includeSubUnits = true) => new()
    {
        ["rule"] = "roleInUnit",
        ["roleId"] = _ctx.Role(code).ToString(),
        ["unitFrom"] = "fixed",
        ["unitId"] = _ctx.Unit(unitKey).ToString(),
        ["includeSubUnits"] = includeSubUnits,
    };

    /// <summary>The manager of a fixed unit; with <paramref name="notAbout"/> (a user field of the case form, e.g.
    /// "employee") never the person the step is about: when they head the unit, the head of the nearest unit above.</summary>
    public JsonObject UnitManager(string unitKey, string? notAbout = null) => NotAbout(new()
    {
        ["rule"] = "unitManager",
        ["unitFrom"] = "fixed",
        ["unitId"] = _ctx.Unit(unitKey).ToString(),
    }, notAbout);

    /// <summary>The manager of the unit a case variable names (an orgUnit field of the case form, e.g. "unit"); with
    /// <paramref name="notAbout"/> never the person the step is about, as <see cref="UnitManager"/>.</summary>
    public JsonObject UnitManagerOf(string variable, string? notAbout = null) => NotAbout(new()
    {
        ["rule"] = "unitManager",
        ["unitFrom"] = "variable",
        ["unitVariable"] = variable,
    }, notAbout);

    /// <summary>A manager rule that passes over the person the user field <paramref name="variable"/> names
    /// (<c>skipSubject</c>, docs/spec/MODULES.md: assignment rules).</summary>
    private static JsonObject NotAbout(JsonObject rule, string? variable)
    {
        if (variable is null) return rule;
        rule["skipSubject"] = true;
        rule["subjectVariable"] = variable;
        return rule;
    }

    /// <summary>The person a case variable names: a user field of the case form (e.g. "projectManager", filled by the
    /// starter or by a lookup's fill, or "referTo", filled at an earlier step). The field must hold a person by then.</summary>
    public JsonObject Variable(string variable) => new()
    {
        ["rule"] = "variable",
        ["variable"] = variable,
    };

    /// <summary>Whoever completed an earlier person's step of the case (<paramref name="nodeId"/>: a user task's id, not the
    /// start event — for the starter use <see cref="Initiator"/>). Approvals given so check the maker-checker rule.</summary>
    public JsonObject SameAs(string nodeId) => new()
    {
        ["rule"] = "sameAs",
        ["nodeId"] = nodeId,
    };

    /// <summary>The people of an org unit (and its sub-units) as a queue.</summary>
    public JsonObject UnitQueue(string unitKey, bool includeSubUnits = false) => new()
    {
        ["rule"] = "candidates",
        ["principals"] = new JsonArray(new JsonObject { ["type"] = "org_unit", ["id"] = _ctx.Unit(unitKey).ToString() }),
        ["includeSubUnits"] = includeSubUnits,
    };
}
