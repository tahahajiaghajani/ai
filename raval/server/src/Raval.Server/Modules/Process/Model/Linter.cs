using System.Text.Json.Nodes;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Bpm.Model;

/// <summary>What the linter needs to know about other definitions (forms, decision tables, processes).</summary>
public interface IReferenceChecker
{
    /// <summary>False when the forms module is not installed: form keys cannot be verified.</summary>
    bool FormsAvailable { get; }
    /// <summary>Field keys of the form (null = form unknown).</summary>
    Task<IReadOnlyCollection<string>?> FormFields(string key, int? version, CancellationToken ct);
    Task<bool> DecisionExists(string key, CancellationToken ct);
    /// <summary>Published versions of a process (null = unknown key; empty = never published).</summary>
    Task<int[]?> ProcessVersions(string key, CancellationToken ct);
    /// <summary>A named connection of service tasks (null = unknown).</summary>
    Task<ConnectionRef?> Connection(string name, CancellationToken ct) => Task.FromResult<ConnectionRef?>(null);
}

/// <summary>A named connection as models see it: its base URL and the names of its secret values (never the values).</summary>
public sealed record ConnectionRef(string Name, string BaseUrl, IReadOnlySet<string> Values);

/// <summary>
/// Checks a model before publishing: errors block publishing, warnings are shown in the designer. Rules: dead
/// ends, unreachable nodes, missing default flows, user tasks without assignment, service tasks without an
/// error path, waits without a timer, unknown forms/decisions/processes, maker-checker conflicts, invalid
/// timers, scripts and conditions, unsupported BPMN.
/// </summary>
public static class Linter
{
    public static readonly string[] AssignmentRules =
    [
        "user", "candidates", "initiator", "initiatorRole", "roleInUnit", "initiatorManager", "previousAssigneeManager", "personManager",
        "managerChain", "unitManager", "expression", "variable", "lane", "roundRobin", "leastLoaded", "skill", "sameAs",
    ];

    /// <summary>Rules that find a manager: with <c>skipSubject</c> one that would land on the person the step is about
    /// (whom the person variable <c>subjectVariable</c> names, else the initiator) goes to the manager above them.</summary>
    public static readonly string[] ManagerRules = ["unitManager", "initiatorManager", "personManager", "previousAssigneeManager", "managerChain"];

    /// <summary>Where a role-in-unit or unit-manager rule finds its unit.</summary>
    public static readonly string[] UnitSources = ["initiator", "fixed", "variable", "expression"];

    public static readonly string[] ConnectorTypes = ["http", "soap", "email", "notification", "formRecord", "ai", "setVariables", "dmn"];

    public static List<LintIssue> Check(ProcessModel m, ExpressionEngine expr)
    {
        var issues = new List<LintIssue>();
        var rootStarts = m.InScope(null).Where(n => n.Type == NodeTypes.StartEvent).ToList();
        if (rootStarts.Count == 0) issues.Add(LintIssue.Error("no_start", "فرایند رویداد شروع ندارد."));
        if (rootStarts.Count(n => n.Event?.Kind == EventKinds.None) > 1) issues.Add(LintIssue.Error("many_starts", "فرایند بیش از یک رویداد شروع ساده دارد."));
        if (!m.Nodes.Values.Any(n => n.Type == NodeTypes.EndEvent)) issues.Add(LintIssue.Warning("no_end", "فرایند رویداد پایان ندارد."));

        foreach (var sp in m.Nodes.Values.Where(n => n.Type == NodeTypes.SubProcess && !n.TriggeredByEvent))
        {
            var starts = m.InScope(sp.Id).Where(n => n.Type == NodeTypes.StartEvent).ToList();
            if (starts.Count != 1 || starts[0].Event?.Kind != EventKinds.None)
                issues.Add(LintIssue.Error("subprocess_start", $"زیرفرایند «{sp.DisplayName}» باید دقیقاً یک رویداد شروع ساده داشته باشد.", sp.Id));
        }

        CheckDue(m.Config["due"] as JsonObject, "مهلت پرونده", null, expr, issues);
        foreach (var n in m.Nodes.Values) CheckNode(m, n, expr, issues);
        foreach (var f in m.Flows.Values) CheckFlow(m, f, expr, issues);
        CheckReachability(m, issues);
        CheckMakerChecker(m, issues);
        return issues;
    }

    private static void CheckNode(ProcessModel m, FlowNode n, ExpressionEngine expr, List<LintIssue> issues)
    {
        var name = n.DisplayName;
        void Err(string code, string msg) => issues.Add(LintIssue.Error(code, msg, n.Id));
        void Warn(string code, string msg) => issues.Add(LintIssue.Warning(code, msg, n.Id));
        var kind = n.Event?.Kind ?? EventKinds.None;

        // ---------------------------------------------------------------- shape
        if (n.Type == NodeTypes.StartEvent && n.Incoming.Count > 0) Err("start_incoming", $"رویداد شروع «{name}» نباید ورودی داشته باشد.");
        // a boundary event happens on its activity: a path that leads to it would pass it by as if it had happened
        if (n.Type == NodeTypes.BoundaryEvent && n.Incoming.Count > 0) Err("boundary_incoming", $"رویداد مرزی «{name}» نباید ورودی داشته باشد؛ روی فعالیتی که به آن چسبیده رخ می‌دهد.");
        if (n.Type == NodeTypes.EndEvent && n.Outgoing.Count > 0) Err("end_outgoing", $"رویداد پایان «{name}» نباید خروجی داشته باشد.");
        if (n.Type != NodeTypes.EndEvent && n.Outgoing.Count == 0)
        {
            if (n.IsActivity) Warn("implicit_end", $"«{name}» خروجی ندارد و مسیر همان‌جا پایان می‌یابد؛ یک رویداد پایان اضافه کنید.");
            else if (!(n.Type == NodeTypes.IntermediateThrowEvent && kind == EventKinds.Link))
                Err("dead_end", $"«{name}» خروجی ندارد (بن‌بست).");
        }

        // ---------------------------------------------------------------- events
        switch (n.Type)
        {
            case NodeTypes.StartEvent:
                if (n.Scope is null ? kind is not (EventKinds.None or EventKinds.Timer or EventKinds.Message or EventKinds.Signal) : kind != EventKinds.None)
                    Err("event_kind", $"نوع رویداد شروع «{name}» پشتیبانی نمی‌شود.");
                break;
            case NodeTypes.EndEvent:
                if (kind is not (EventKinds.None or EventKinds.Terminate or EventKinds.Error or EventKinds.Message or EventKinds.Signal))
                    Err("event_kind", $"نوع رویداد پایان «{name}» پشتیبانی نمی‌شود.");
                if (kind == EventKinds.Error && string.IsNullOrWhiteSpace(n.Event?.ErrorCode))
                    Warn("error_code", $"رویداد پایان خطای «{name}» کد خطا ندارد.");
                break;
            case NodeTypes.IntermediateCatchEvent:
                if (kind is not (EventKinds.Timer or EventKinds.Message or EventKinds.Signal or EventKinds.Link))
                    Err("event_kind", $"نوع رویداد میانی «{name}» پشتیبانی نمی‌شود.");
                if (kind == EventKinds.Message) Warn("long_wait", $"«{name}» منتظر پیام است؛ برای انتظار طولانی یک زمان‌سنج (دروازهٔ رویدادمحور) بگذارید.");
                break;
            case NodeTypes.IntermediateThrowEvent:
                if (kind is not (EventKinds.None or EventKinds.Message or EventKinds.Signal or EventKinds.Link))
                    Err("event_kind", $"نوع رویداد ارسالی «{name}» پشتیبانی نمی‌شود.");
                break;
            case NodeTypes.BoundaryEvent:
                if (kind is not (EventKinds.Timer or EventKinds.Message or EventKinds.Signal or EventKinds.Error))
                    Err("event_kind", $"نوع رویداد مرزی «{name}» پشتیبانی نمی‌شود.");
                if (kind == EventKinds.Error && !n.CancelActivity) Err("error_interrupting", $"رویداد مرزی خطای «{name}» باید قطع‌کننده باشد.");
                break;
        }
        if (kind == EventKinds.Timer)
        {
            var t = n.Event!.Timer;
            if (t is null || TimerSpec.Validate(t.Type, t.Value) is { } terr) Err("timer", $"«{name}»: {(t is null ? "زمان‌سنج تعریف نشده است." : TimerSpec.Validate(t.Type, t.Value))}");
            else if (t.Type == "cycle" && n.Type != NodeTypes.StartEvent && !(n.Type == NodeTypes.BoundaryEvent && !n.CancelActivity))
                Warn("timer_cycle", $"تکرار زمان‌سنج «{name}» فقط در رویداد شروع یا مرزی غیرقطع‌کننده معنا دارد؛ فقط بار اول اجرا می‌شود.");
        }
        if (kind == EventKinds.Message && string.IsNullOrWhiteSpace(n.Event?.MessageName)) Err("message_name", $"رویداد پیام «{name}» نام پیام ندارد.");
        if (kind == EventKinds.Signal && string.IsNullOrWhiteSpace(n.Event?.SignalName)) Err("signal_name", $"رویداد سیگنال «{name}» نام سیگنال ندارد.");
        if (kind == EventKinds.Link)
        {
            if (string.IsNullOrWhiteSpace(n.Event?.LinkName)) Err("link_name", $"رویداد پیوند «{name}» نام ندارد.");
            else if (n.Type == NodeTypes.IntermediateThrowEvent &&
                     !m.InScope(n.Scope).Any(x => x.Type == NodeTypes.IntermediateCatchEvent && x.Event?.Kind == EventKinds.Link && x.Event.LinkName == n.Event.LinkName))
                Err("link_target", $"برای پیوند «{n.Event.LinkName}» رویداد دریافت هم‌نام پیدا نشد.");
        }

        // ---------------------------------------------------------------- activities
        switch (n.Type)
        {
            case NodeTypes.UserTask:
                CheckAssignment(m, n, n.Obj("assignment"), expr, issues, required: true);
                if (n.Obj("due") is null && !HasTimerBoundary(m, n)) Warn("no_due", $"برای «{name}» مهلت انجام یا زمان‌سنج تعیین نشده است.");
                CheckDue(n.Obj("due"), $"مهلت «{name}»", n.Id, expr, issues);
                foreach (var r in n.Arr("reminders") ?? [])
                {
                    CheckDuration(n, r as JsonObject, "after", issues);
                    CheckDuration(n, r as JsonObject, "repeat", issues);
                }
                var level = 0;
                foreach (var e in Escalations(n))
                {
                    level++;
                    CheckEscalation(n, e, level, n.Obj("due") is not null, issues);
                    if (e["to"] is JsonObject to) CheckAssignment(m, n, to, expr, issues, required: false);
                }
                if (n.Arr("outcomes") is { } outcomes)
                {
                    var keys = outcomes.Select(o => o?["key"]?.GetValue<string>()).ToList();
                    if (keys.Any(string.IsNullOrWhiteSpace)) Err("outcome_key", $"یکی از نتیجه‌های «{name}» کلید ندارد.");
                    if (keys.Distinct().Count() != keys.Count) Err("outcome_key", $"کلید نتیجه‌های «{name}» تکراری است.");
                }
                break;
            case NodeTypes.ManualTask:
                if (n.Obj("assignment") is { } ma) CheckAssignment(m, n, ma, expr, issues, required: false);
                break;
            case NodeTypes.ServiceTask:
            case NodeTypes.SendTask:
            {
                var c = n.Obj("connector");
                if (c is null)
                {
                    if (n.Type == NodeTypes.ServiceTask || string.IsNullOrWhiteSpace(n.MessageName))
                        Err("no_connector", $"برای «{name}» اتصال (کانکتور) تعریف نشده است.");
                    break;
                }
                CheckConnector(n, c, expr, issues);
                if (!m.BoundariesOf(n.Id).Any(b => b.Event?.Kind == EventKinds.Error) && (c["type"]?.GetValue<string>() is "http" or "soap" or "email" or "ai"))
                    Warn("no_error_path", $"«{name}» مسیر خطا (رویداد مرزی خطا) ندارد؛ خطاها به رخداد تبدیل می‌شوند.");
                break;
            }
            case NodeTypes.ScriptTask:
                if (string.IsNullOrWhiteSpace(n.Script)) Err("script_empty", $"اسکریپت «{name}» خالی است.");
                else if (n.ScriptFormat is { } f && !f.Equals("javascript", StringComparison.OrdinalIgnoreCase) && !f.Equals("js", StringComparison.OrdinalIgnoreCase))
                    Err("script_format", $"زبان اسکریپت «{name}» باید JavaScript باشد.");
                else if (expr.ScriptSyntaxError(n.Script) is { } se) Err("script_syntax", $"اسکریپت «{name}»: {se}");
                break;
            case NodeTypes.BusinessRuleTask:
                if (n.Str("decisionKey") is null) Err("no_decision", $"برای «{name}» جدول تصمیم انتخاب نشده است.");
                break;
            case NodeTypes.ReceiveTask:
                if (string.IsNullOrWhiteSpace(n.MessageName)) Err("message_name", $"«{name}» نام پیام ندارد.");
                if (!HasTimerBoundary(m, n)) Warn("long_wait", $"«{name}» منتظر پیام است و زمان‌سنج ندارد.");
                break;
            case NodeTypes.CallActivity:
                if (string.IsNullOrWhiteSpace(n.CalledElement)) Err("no_called", $"فرایند فراخوانی‌شده در «{name}» مشخص نیست.");
                if (n.Str("binding") is { } b && b is not ("latest" or "fixed")) Err("binding", $"نوع اتصال نسخه در «{name}» باید latest یا fixed باشد.");
                if (n.Str("binding") == "fixed" && n.Config["version"] is null) Err("binding", $"شمارهٔ نسخهٔ ثابت در «{name}» مشخص نیست.");
                break;
        }
        if (n.MultiInstance is { } mi)
        {
            if (string.IsNullOrWhiteSpace(mi.Collection) && string.IsNullOrWhiteSpace(mi.Cardinality))
                Err("mi_source", $"چندنمونه‌ای «{name}» مجموعه یا تعداد ندارد.");
            foreach (var (label, e) in new[] { ("مجموعه", mi.Collection), ("تعداد", mi.Cardinality), ("شرط پایان", mi.CompletionCondition) })
                if (!string.IsNullOrWhiteSpace(e) && expr.SyntaxError(e) is { } se) Err("mi_expr", $"{label} چندنمونه‌ای «{name}»: {se}");
            if (mi.ElementVariable is { } ev && !JsonVars.IsIdentifier(ev)) Err("mi_var", $"نام متغیر عضو در «{name}» باید شناسهٔ لاتین باشد.");
        }
        if (n.Obj("committee") is { } committee) CheckCommittee(n, committee, expr, issues);

        // ---------------------------------------------------------------- gateways
        if (NodeTypes.IsGateway(n.Type))
        {
            var outs = n.Outgoing.Select(m.Flow).ToList();
            if (n.Type is NodeTypes.ExclusiveGateway or NodeTypes.InclusiveGateway && outs.Count > 1)
            {
                var nonDefault = outs.Where(f => f.Id != n.DefaultFlow).ToList();
                if (n.Type == NodeTypes.ExclusiveGateway && nonDefault.Any(f => !f.HasCondition))
                    Err("no_condition", $"همهٔ مسیرهای خروجی «{name}» جز مسیر پیش‌فرض باید شرط داشته باشند.");
                if (n.DefaultFlow is null)
                    Warn("no_default", $"«{name}» مسیر پیش‌فرض ندارد؛ اگر هیچ شرطی برقرار نباشد پرونده متوقف می‌شود.");
                if (n.Type == NodeTypes.InclusiveGateway && nonDefault.All(f => !f.HasCondition))
                    Warn("no_condition", $"هیچ‌یک از مسیرهای «{name}» شرط ندارد؛ همه با هم اجرا می‌شوند.");
            }
            if (n.Type == NodeTypes.ParallelGateway && outs.Any(f => f.HasCondition))
                Warn("parallel_condition", $"شرط مسیرهای خروجی «{name}» نادیده گرفته می‌شود (دروازهٔ موازی).");
            if (n.Type == NodeTypes.EventBasedGateway)
            {
                if (outs.Count < 2) Warn("event_gateway", $"دروازهٔ رویدادمحور «{name}» باید دست‌کم دو مسیر داشته باشد.");
                foreach (var f in outs)
                {
                    var t = m.Nodes.GetValueOrDefault(f.Target);
                    if (t is null) continue;
                    var ok = t.Type == NodeTypes.ReceiveTask ||
                             t.Type == NodeTypes.IntermediateCatchEvent && t.Event?.Kind is EventKinds.Timer or EventKinds.Message or EventKinds.Signal;
                    if (!ok) Err("event_gateway_target", $"پس از دروازهٔ رویدادمحور «{name}» فقط رویداد انتظار (زمان، پیام، سیگنال) مجاز است.");
                    else if (t.Incoming.Count > 1) Err("event_gateway_target", $"رویداد «{t.DisplayName}» پس از دروازهٔ رویدادمحور نباید ورودی دیگری داشته باشد.");
                }
                if (!outs.Any(f => m.Nodes.GetValueOrDefault(f.Target)?.Event?.Kind == EventKinds.Timer))
                    Warn("long_wait", $"دروازهٔ رویدادمحور «{name}» زمان‌سنج ندارد؛ ممکن است همیشه منتظر بماند.");
            }
        }
    }

    public static IEnumerable<JsonObject> Escalations(FlowNode n)
    {
        if (n.Obj("escalation") is { } one) yield return one;
        foreach (var e in n.Arr("escalations") ?? []) if (e is JsonObject o) yield return o;
    }

    /// <summary>When an escalation level fires: a time after the task's start, at its goal, at its deadline, or a time past
    /// the deadline (then optionally again every «repeat», «times» rounds in all).</summary>
    public static readonly string[] EscalationLevels = ["start", "goal", "deadline", "pastDeadline"];

    /// <summary>The level an escalation fires at; older rows without «on»: after their time from the start, else at the deadline.</summary>
    public static string EscalationOn(JsonObject e) =>
        e["on"] is JsonValue v && v.TryGetValue<string>(out var on) && EscalationLevels.Contains(on) ? on
        : e["after"] is JsonValue a && a.TryGetValue<string>(out var after) && !string.IsNullOrWhiteSpace(after) ? "start" : "deadline";

    private static bool HasTimerBoundary(ProcessModel m, FlowNode n) => m.BoundariesOf(n.Id).Any(b => b.Event?.Kind == EventKinds.Timer);

    private static void CheckDuration(FlowNode n, JsonObject? cfg, string key, List<LintIssue> issues) => CheckDuration(n.DisplayName, n.Id, cfg, key, issues);

    private static void CheckDuration(string name, string? id, JsonObject? cfg, string key, List<LintIssue> issues)
    {
        if (cfg?[key] is not JsonValue v || !v.TryGetValue<string>(out var s) || string.IsNullOrWhiteSpace(s)) return;
        if (!IsoDuration.TryParse(s, out _)) issues.Add(LintIssue.Error("duration", $"مدت «{s}» در «{name}» درست نیست (نمونه: P2D یا PT4H).", id));
    }

    private static string? Text(JsonObject? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;

    /// <summary>
    /// A committee rule (<see cref="CommitteeRule"/>): a user task whose members come from a multi-instance collection, a
    /// chair when the chair must approve or may veto, a positive quorum, and outcomes the step offers; a list of members
    /// written out in the collection (as the designer writes it) is checked against the quorum and the chair.
    /// </summary>
    private static void CheckCommittee(FlowNode n, JsonObject cfg, ExpressionEngine expr, List<LintIssue> issues)
    {
        var name = n.DisplayName;
        void Err(string message) => issues.Add(LintIssue.Error("committee", message, n.Id));
        static string Fa(int x) => PersianText.ToPersianDigits(x.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (n.Type != NodeTypes.UserTask)
        {
            Err($"«{name}»: رأی‌گیری کمیته فقط روی کار کاربر ممکن است.");
            return;
        }
        if (n.MultiInstance is not { } mi || string.IsNullOrWhiteSpace(mi.Collection))
        {
            Err($"اعضای کمیتهٔ «{name}» مشخص نیست: کمیته چندنمونه‌ای با مجموعهٔ اعضا لازم دارد.");
            return;
        }
        var rule = CommitteeRule.Of(cfg)!;
        if (cfg["quorum"] is { } quorum && quorum.I() is not > 0) Err($"شمار رأی موافق لازم در کمیتهٔ «{name}» باید عددی مثبت باشد.");
        if ((rule.ChairMustApprove || rule.VetoOutcome is not null) && rule.Chair is null)
            Err($"رئیس کمیتهٔ «{name}» تعیین نشده است؛ «موافقت رئیس لازم است» و «حق وتو» رئیس می‌خواهند.");
        if (rule.Chair is { } chair && !Guid.TryParse(chair, out _) && expr.SyntaxError(chair) is { } se) Err($"رئیس کمیتهٔ «{name}»: {se}");
        var keys = (n.Arr("outcomes") ?? EngineRun.DefaultOutcomes(n.Bool("approval"))).Select(o => o?["key"].S()).ToHashSet();
        foreach (var (label, key) in new[] { ("موافقت", rule.ApproveOutcome), ("رد", rule.RejectOutcome), ("وتو", rule.VetoOutcome) })
            if (key is not null && !keys.Contains(key)) Err($"نتیجهٔ «{key}» ({label}) در کمیتهٔ «{name}» از نتیجه‌های این کار نیست.");
        if (rule.VetoOutcome is not null && rule.VetoOutcome == rule.ApproveOutcome) Err($"در کمیتهٔ «{name}» نتیجهٔ وتو همان نتیجهٔ موافقت است.");
        if (FixedMembers(mi.Collection) is { } members)
        {
            if (members.Count == 0) Err($"کمیتهٔ «{name}» عضوی ندارد.");
            else if (rule.Needed(members.Count) > members.Count) Err($"کمیتهٔ «{name}» {Fa(rule.Needed(members.Count))} رأی موافق لازم دارد اما {Fa(members.Count)} عضو دارد.");
            if (rule.Chair is { } c && Guid.TryParse(c, out var chairId) && !members.Any(x => Guid.TryParse(x, out var g) && g == chairId))
                Err($"رئیس کمیتهٔ «{name}» در فهرست اعضای آن نیست.");
            // one person, one vote: the engine stops a committee that lists someone twice
            if (members.GroupBy(x => Guid.TryParse(x, out var g) ? g.ToString() : x.Trim().ToLowerInvariant()).Any(g => g.Count() > 1))
                Err($"در فهرست اعضای کمیتهٔ «{name}» یک نفر دو بار آمده است؛ هر عضو یک رأی دارد.");
        }
    }

    /// <summary>The members when a collection is a list written out (["id", …], as the designer's committee writes it); null for any other expression.</summary>
    public static List<string>? FixedMembers(string? collection)
    {
        if (string.IsNullOrWhiteSpace(collection) || !collection.TrimStart().StartsWith('[')) return null;
        try { return JsonNode.Parse(collection) is JsonArray a ? [.. a.Select(x => x.S() ?? x?.ToJsonString() ?? "")] : null; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// A due definition (a task's, or the case's with <paramref name="id"/> null): its durations, the syntax of its
    /// expression, and that it gives a deadline at all — a fixed duration, an expression or a decision table.
    /// </summary>
    public static void CheckDue(JsonObject? due, string what, string? id, ExpressionEngine expr, List<LintIssue> issues)
    {
        if (due is null) return;
        foreach (var key in new[] { "duration", "goal", "warnBefore" }) CheckDuration(what, id, due, key, issues);
        var expression = Text(due, "expression");
        var decision = Text(due, "decisionKey");
        if (expression is not null && !expression.Split('.').All(JsonVars.IsIdentifier) && expr.SyntaxError(expression) is { } se)
            issues.Add(LintIssue.Error("due_expression", $"{what}: عبارت مهلت: {se}", id));
        if (Text(due, "duration") is null && expression is null && decision is null)
            issues.Add(LintIssue.Warning("due_empty", $"{what} مدت، عبارت یا جدول تصمیم ندارد؛ مهلتی گذاشته نمی‌شود.", id));
        if (expression is not null && decision is not null)
            issues.Add(LintIssue.Warning("due_sources", $"{what} هم عبارت دارد هم جدول تصمیم؛ جدول تصمیم به کار می‌رود.", id));
        if (decision is null && expression is null && IsoDuration.TryParse(Text(due, "duration"), out var d) && IsoDuration.TryParse(Text(due, "goal"), out var g)
            && g.Approximate >= d.Approximate)
            issues.Add(LintIssue.Warning("due_goal", $"{what}: زمان هدف دیرتر از مهلت نیست؛ هدف همان مهلت می‌شود.", id));
    }

    /// <summary>An escalation level: when it fires, its times and its action (its target is an assignment rule, checked as one).</summary>
    private static void CheckEscalation(FlowNode n, JsonObject e, int level, bool hasDue, List<LintIssue> issues)
    {
        var name = n.DisplayName;
        var label = Text(e, "label") ?? $"سطح {Raval.Core.Persian.PersianText.ToPersianDigits(level.ToString())}";
        void Err(string msg) => issues.Add(LintIssue.Error("escalation", $"تشدید «{label}» در «{name}»: {msg}", n.Id));
        CheckDuration(n, e, "after", issues);
        CheckDuration(n, e, "repeat", issues);
        if (e["on"] is not null && (Text(e, "on") is not { } on || !EscalationLevels.Contains(on))) Err("زمان آن (شروع، هدف، مهلت یا پس از مهلت) شناخته نیست.");
        var at = EscalationOn(e);
        if (at is "start" or "pastDeadline" && Text(e, "after") is null) Err("مدتِ «پس از» تعیین نشده است.");
        if (at is not "start" && !hasDue)
            issues.Add(LintIssue.Warning("escalation_no_due", $"تشدید «{label}» در «{name}» به هدف یا مهلت کار بسته است اما این کار مهلت ندارد؛ اجرا نمی‌شود.", n.Id));
        if (Text(e, "action") is { } action && action is not ("notify" or "reassign")) Err($"کنش «{action}» شناخته نیست (اعلان یا واگذاری).");
        if (e["times"] is { } tn && (tn is not JsonValue tv || !tv.TryGetValue<int>(out var times) || times is < 1 or > 100)) Err("تعداد دفعه‌ها باید از ۱ تا ۱۰۰ باشد.");
        else if (e["times"] is JsonValue t2 && t2.TryGetValue<int>(out var n2) && n2 > 1 && Text(e, "repeat") is null)
            issues.Add(LintIssue.Warning("escalation_repeat", $"تشدید «{label}» در «{name}» چند بار است اما فاصلهٔ تکرار ندارد؛ یک بار اجرا می‌شود.", n.Id));
    }

    private static void CheckAssignment(ProcessModel m, FlowNode n, JsonObject? a, ExpressionEngine expr, List<LintIssue> issues, bool required)
    {
        var name = n.DisplayName;
        if (a is null)
        {
            if (n.Lane is { } lane && m.Lanes.TryGetValue(lane, out var l) && l.Config["assignment"] is JsonObject) return;
            if (required) issues.Add(LintIssue.Error("no_assignment", $"برای «{name}» انجام‌دهنده (قاعدهٔ تخصیص) تعیین نشده است.", n.Id));
            return;
        }
        var rule = a["rule"]?.GetValue<string>() ?? "";
        if (!AssignmentRules.Contains(rule))
        {
            issues.Add(LintIssue.Error("assignment_rule", $"قاعدهٔ تخصیص «{rule}» در «{name}» شناخته نیست.", n.Id));
            return;
        }
        var principals = a["principals"] as JsonArray;
        bool Missing(string key) => a[key] is null || a[key] is JsonValue v && v.TryGetValue<string>(out var s) && string.IsNullOrWhiteSpace(s);
        string? Text(string key) => a[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        // a role in a unit and a unit's manager: {unitId} alone (older models) is a fixed unit, nothing is the initiator's
        var unitFrom = Text("unitFrom") ?? (rule == "unitManager" && !Missing("unitId") ? "fixed" : "initiator");
        var skills = (a["skills"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        string? problem = rule switch
        {
            "user" or "candidates" or "roundRobin" or "leastLoaded" when principals is not { Count: > 0 } => "هیچ کاربر یا گروهی انتخاب نشده است",
            "user" when principals!.Any(p => p?["type"]?.GetValue<string>() != "user") => "در قاعدهٔ «کاربر» فقط کاربر انتخاب کنید",
            "initiatorRole" or "roleInUnit" when Missing("roleId") => "سمت انتخاب نشده است",
            "roleInUnit" or "unitManager" when !UnitSources.Contains(unitFrom) => $"منبع واحد «{unitFrom}» شناخته نیست",
            "roleInUnit" or "unitManager" when unitFrom == "fixed" && Missing("unitId") => "واحد انتخاب نشده است",
            "roleInUnit" or "unitManager" when unitFrom == "variable" && Missing("unitVariable") => "متغیری که واحد را نام می‌برد مشخص نیست",
            "roleInUnit" or "unitManager" when unitFrom == "expression" && Missing("unitExpression") => "عبارت واحد خالی است",
            "roleInUnit" or "unitManager" when unitFrom == "expression" && expr.SyntaxError(Text("unitExpression") ?? "") is { } ue => "عبارت واحد: " + ue,
            "roleInUnit" or "initiatorRole" when Text("pick") is { } pick && pick is not ("queue" or "leastLoaded") => $"شیوهٔ انتخاب «{pick}» شناخته نیست",
            "skill" when skills.Count == 0 || skills.Any(x => x["skillId"] is null) => "مهارتی انتخاب نشده است",
            "skill" when skills.Any(x => x["minLevel"] is JsonValue lv && (!lv.TryGetValue<int>(out var l) || l is < 1 or > 5)) => "سطح مهارت باید از ۱ تا ۵ باشد",
            "skill" when Text("pick") is { } pick && pick is not ("queue" or "leastLoaded") => $"شیوهٔ انتخاب «{pick}» شناخته نیست",
            "expression" when Missing("expression") => "عبارت خالی است",
            "expression" when expr.SyntaxError(a["expression"]!.GetValue<string>()) is { } se => "عبارت: " + se,
            "variable" when Missing("variable") => "نام متغیر خالی است",
            "personManager" when Missing("variable") => "متغیری که شخص را نام می‌برد مشخص نیست",
            "personManager" when !VariablePath(Text("variable")) => $"«{Text("variable")}» نام متغیر نیست",
            "sameAs" when Missing("nodeId") => "مرحلهٔ مرجع انتخاب نشده است",
            "sameAs" when !m.Nodes.TryGetValue(a["nodeId"]!.GetValue<string>(), out var target) || target.Type is not (NodeTypes.UserTask or NodeTypes.ManualTask) => "مرحلهٔ مرجع یک کار کاربر نیست",
            "lane" when n.Lane is null || !m.Lanes.TryGetValue(n.Lane, out var ln) || ln.Config["assignment"] is not JsonObject => "این کار در خطی (lane) با قاعدهٔ تخصیص نیست",
            _ => null,
        };
        problem ??= SubjectProblem(a, rule);
        if (problem is not null) issues.Add(LintIssue.Error("assignment", $"تخصیص «{name}»: {problem}.", n.Id));
    }

    /// <summary>The option that keeps a manager rule off the person the step is about: on or off, only on a rule that finds
    /// a manager, and its person variable (none: the initiator) a variable's name.</summary>
    private static string? SubjectProblem(JsonObject a, string rule)
    {
        var skip = a["skipSubject"];
        if (skip is not null && (skip is not JsonValue sv || !sv.TryGetValue<bool>(out _)))
            return "گزینهٔ «اگر مدیر، خودِ همین شخص بود، به مدیر بالاتر برسد» باید روشن یا خاموش باشد";
        if (skip.B() && !ManagerRules.Contains(rule))
            return "گزینهٔ «اگر مدیر، خودِ همین شخص بود، به مدیر بالاتر برسد» فقط برای قاعده‌هایی است که مدیری را می‌یابند";
        if (a["subjectVariable"] is { } subject && (subject is not JsonValue v || !v.TryGetValue<string>(out var variable) || !VariablePath(variable, allowEmpty: true)))
            return $"«{(subject is JsonValue t && t.TryGetValue<string>(out var text) ? text : subject.ToJsonString())}» نام متغیرِ شخصی که این مرحله دربارهٔ اوست نیست";
        return null;
    }

    /// <summary>A variable or a dotted path into one (employee, applicant.id).</summary>
    private static bool VariablePath(string? s, bool allowEmpty = false) =>
        string.IsNullOrWhiteSpace(s) ? allowEmpty : s.Trim().Split('.').All(JsonVars.IsIdentifier);

    private static void CheckConnector(FlowNode n, JsonObject c, ExpressionEngine expr, List<LintIssue> issues)
    {
        var name = n.DisplayName;
        var type = c["type"]?.GetValue<string>() ?? "";
        if (!ConnectorTypes.Contains(type))
        {
            issues.Add(LintIssue.Error("connector_type", $"نوع اتصال «{type}» در «{name}» شناخته نیست.", n.Id));
            return;
        }
        bool Has(string key) => c[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) || c[key] is JsonArray { Count: > 0 } || c[key] is JsonObject;
        string? missing = type switch
        {
            "http" when !Has("url") && !Has("connection") => "نشانی (URL)",
            "soap" when !Has("url") && !Has("connection") => "نشانی سرویس",
            "soap" when !Has("envelope") => "پاکت SOAP",
            "email" when !Has("to") => "گیرنده",
            "email" when !Has("subject") => "موضوع",
            "notification" when !Has("to") => "گیرنده",
            "notification" when !Has("title") => "عنوان",
            "formRecord" when !Has("formKey") => "فرم",
            "ai" when !Has("prompt") => "متن درخواست",
            "ai" when !Has("resultVariable") => "متغیر نتیجه",
            "setVariables" when !Has("assignments") => "مقداردهی‌ها",
            "dmn" when !Has("decisionKey") => "جدول تصمیم",
            _ => null,
        };
        if (missing is not null) issues.Add(LintIssue.Error("connector", $"اتصال «{name}»: {missing} مشخص نیست.", n.Id));
        if (type == "http" && c["method"]?.GetValue<string>() is { } method && method.ToUpperInvariant() is not ("GET" or "POST" or "PUT" or "PATCH" or "DELETE"))
            issues.Add(LintIssue.Error("connector", $"روش HTTP «{method}» در «{name}» پشتیبانی نمی‌شود.", n.Id));
        // credentials live in connections, never in the model (drafts, published versions, exported files)
        foreach (var f in InlineSecrets.Find(c))
            issues.Add(LintIssue.Error("inline_secret", f.Expression
                ? $"{f.Place} در «{name}» مقدارش را از عبارتی درون {{{{…}}}} می‌گیرد؛ در جای اعتبارنامه، {{{{…}}}} فقط نام یک متغیر (مانند {{{{loginToken}}}}) یا {{{{secret.نام}}}} از یک «اتصال» را می‌پذیرد، چون هر متنی که در عبارت نوشته شود در مدل می‌ماند."
                : $"{f.Place} در «{name}» اعتبارنامه‌ای (گذرواژه، توکن یا کلید) را مستقیم در مدل نگه می‌دارد؛ آن را در یک «اتصال» بگذارید و از احراز هویت و سرآیندهای اتصال یا {{{{secret.نام}}}} استفاده کنید.", n.Id));
        var connection = c["connection"] is JsonValue cv && cv.TryGetValue<string>(out var cs) && !string.IsNullOrWhiteSpace(cs);
        if (connection && !InlineSecrets.CallTypes.Contains(type))
            issues.Add(LintIssue.Error("connector", $"اتصال نام‌دار فقط در فراخوانی REST و SOAP به کار می‌رود («{name}»).", n.Id));
        if (!connection && InlineSecrets.SecretNames(c).Count > 0)
            issues.Add(LintIssue.Error("secret_without_connection", $"«{name}» مقدار محرمانه ({{{{secret.…}}}}) می‌خواند اما اتصالی برای آن انتخاب نشده است.", n.Id));
        if (type == "setVariables" && c["assignments"] is JsonArray assigns)
            foreach (var a in assigns)
            {
                var target = a?["target"]?.GetValue<string>();
                var e = a?["expression"]?.GetValue<string>();
                if (target is null || !JsonVars.IsIdentifier(target)) issues.Add(LintIssue.Error("connector", $"نام متغیر «{target}» در «{name}» درست نیست.", n.Id));
                if (!string.IsNullOrWhiteSpace(e) && expr.SyntaxError(e) is { } se) issues.Add(LintIssue.Error("connector", $"عبارت «{target}» در «{name}»: {se}", n.Id));
            }
    }

    private static void CheckFlow(ProcessModel m, SequenceFlow f, ExpressionEngine expr, List<LintIssue> issues)
    {
        if (!string.IsNullOrWhiteSpace(f.Expression) && expr.SyntaxError(f.Expression) is { } se)
            issues.Add(LintIssue.Error("condition_syntax", $"شرط جریان «{f.Name ?? f.Id}»: {se}", f.Id));
        if (f.Condition is not null && Raval.Core.Conditions.Condition.Validate(f.Condition) is { Count: > 0 } errs)
            issues.Add(LintIssue.Error("condition", $"شرط جریان «{f.Name ?? f.Id}»: {string.Join(" ", errs)}", f.Id));
        if (m.Nodes.TryGetValue(f.Source, out var src) && src.DefaultFlow == f.Id && f.HasCondition)
            issues.Add(LintIssue.Warning("default_condition", $"شرط مسیر پیش‌فرض «{f.Name ?? f.Id}» نادیده گرفته می‌شود.", f.Id));
    }

    private static void CheckReachability(ProcessModel m, List<LintIssue> issues)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>(m.InScope(null).Where(n => n.Type == NodeTypes.StartEvent).Select(n => n.Id));
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id) || !m.Nodes.TryGetValue(id, out var n)) continue;
            foreach (var f in n.Outgoing) if (m.Flows.TryGetValue(f, out var flow)) stack.Push(flow.Target);
            foreach (var b in n.Boundaries) stack.Push(b);
            if (n.Type == NodeTypes.SubProcess) foreach (var s in m.NoneStarts(n.Id)) stack.Push(s.Id);
            if (n.Event?.Kind == EventKinds.Link && n.Type == NodeTypes.IntermediateThrowEvent)
                foreach (var c in m.InScope(n.Scope).Where(x => x.Type == NodeTypes.IntermediateCatchEvent && x.Event?.LinkName == n.Event.LinkName)) stack.Push(c.Id);
        }
        foreach (var n in m.Nodes.Values.Where(n => !seen.Contains(n.Id) && !n.TriggeredByEvent && n.Type != NodeTypes.BoundaryEvent))
        {
            if (n.Type == NodeTypes.IntermediateCatchEvent && n.Event?.Kind == EventKinds.Link) continue;
            issues.Add(LintIssue.Warning("unreachable", $"«{n.DisplayName}» از رویداد شروع قابل دسترسی نیست.", n.Id));
        }
        // a node from which no end can be reached loops forever
        foreach (var n in m.Nodes.Values.Where(n => seen.Contains(n.Id) && n.Type is not (NodeTypes.EndEvent or NodeTypes.BoundaryEvent)))
        {
            if (n.Outgoing.Count == 0) continue;
            if (!CanFinish(m, n.Id))
                issues.Add(LintIssue.Warning("no_way_out", $"از «{n.DisplayName}» هیچ مسیری به پایان نمی‌رسد (حلقهٔ بی‌پایان).", n.Id));
        }
    }

    private static bool CanFinish(ProcessModel m, string from)
    {
        var seen = new HashSet<string>();
        var stack = new Stack<string>();
        stack.Push(from);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!seen.Add(id) || !m.Nodes.TryGetValue(id, out var n)) continue;
            if (n.Type == NodeTypes.EndEvent || n.Outgoing.Count == 0 && n.IsActivity) return true;
            if (n.Event?.Kind == EventKinds.Link && n.Type == NodeTypes.IntermediateThrowEvent)
                foreach (var c in m.InScope(n.Scope).Where(x => x.Type == NodeTypes.IntermediateCatchEvent && x.Event?.LinkName == n.Event.LinkName)) stack.Push(c.Id);
            foreach (var f in n.Outgoing) if (m.Flows.TryGetValue(f, out var flow)) stack.Push(flow.Target);
            foreach (var b in n.Boundaries) stack.Push(b);
        }
        return false;
    }

    private static void CheckMakerChecker(ProcessModel m, List<LintIssue> issues)
    {
        var approvals = m.Nodes.Values.Where(n => n.Type == NodeTypes.UserTask && n.Bool("approval")).ToList();
        foreach (var a in approvals)
        {
            var rule = a.Obj("assignment")?["rule"]?.GetValue<string>();
            if (rule == "initiator")
                issues.Add(LintIssue.Warning("maker_checker", $"مرحلهٔ تأیید «{a.DisplayName}» به آغازگر سپرده شده است؛ با اصل چهار چشم آغازگر نمی‌تواند آن را تأیید کند.", a.Id));
            if (rule == "sameAs" && a.Obj("assignment")?["nodeId"]?.GetValue<string>() is { } other && m.Nodes.TryGetValue(other, out var o) && o.Bool("exclusive"))
                issues.Add(LintIssue.Warning("maker_checker", $"مرحلهٔ تأیید «{a.DisplayName}» به انجام‌دهندهٔ «{o.DisplayName}» سپرده شده که مرحلهٔ انحصاری است.", a.Id));
        }
        // static separation of duties: two approval steps given to the same fixed people
        var fixedUsers = approvals
            .Where(a => a.Obj("assignment")?["rule"]?.GetValue<string>() == "user")
            .Select(a => (Node: a, Key: string.Join(",", (a.Obj("assignment")!["principals"] as JsonArray ?? []).Select(p => p?["id"]?.ToString()).OrderBy(x => x))))
            .GroupBy(x => x.Key).Where(g => g.Count() > 1 && g.Key.Length > 0);
        foreach (var g in fixedUsers)
            issues.Add(LintIssue.Warning("sod", $"مرحله‌های تأیید {string.Join("، ", g.Select(x => "«" + x.Node.DisplayName + "»"))} به یک شخص سپرده شده‌اند (تفکیک وظایف).", g.First().Node.Id));
    }

    /// <summary>Checks references to forms, decision tables and called processes.</summary>
    public static async Task<List<LintIssue>> CheckReferences(ProcessModel m, IReferenceChecker refs, CancellationToken ct = default)
    {
        var issues = new List<LintIssue>();
        if (Text(m.Config["due"] as JsonObject, "decisionKey") is { } caseTable && !await refs.DecisionExists(caseTable, ct))
            issues.Add(LintIssue.Error("unknown_decision", $"جدول تصمیم مهلت پرونده «{caseTable}» در فضای کاری این فرایند پیدا نشد."));
        foreach (var n in m.Nodes.Values)
        {
            var forms = new List<JsonObject>();
            if (n.Obj("form") is { } f) forms.Add(f);
            if (n.Obj("connector") is { } con && con["type"]?.GetValue<string>() == "formRecord") forms.Add(con);
            foreach (var form in forms)
            {
                var key = (form["key"] ?? form["formKey"])?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(key)) continue;
                int? version = form["version"] is JsonValue vv && vv.TryGetValue<int>(out var vi) ? vi : null;
                if (!refs.FormsAvailable)
                {
                    issues.Add(LintIssue.Warning("form_unverified", $"ماژول فرم‌ها در دسترس نیست؛ فرم «{key}» بررسی نشد.", n.Id));
                    continue;
                }
                var fields = await refs.FormFields(key, version, ct);
                if (fields is null) issues.Add(LintIssue.Error("unknown_form", $"فرم «{key}» در «{n.DisplayName}» پیدا نشد یا منتشر نشده است.", n.Id));
                else if (form == n.Obj("form") && n.Obj("fieldStates") is { } states)
                    foreach (var (field, _) in states)
                        if (!fields.Contains(field)) issues.Add(LintIssue.Warning("unknown_field", $"فیلد «{field}» در فرم «{key}» نیست (وضعیت فیلدهای «{n.DisplayName}»).", n.Id));
            }
            if (n.Obj("connector") is { } call && call["connection"] is JsonValue cn && cn.TryGetValue<string>(out var cname) && !string.IsNullOrWhiteSpace(cname))
            {
                var conn = await refs.Connection(cname, ct);
                if (conn is null) issues.Add(LintIssue.Error("unknown_connection", $"اتصال «{cname}» در «{n.DisplayName}» پیدا نشد.", n.Id));
                else
                {
                    var url = call["url"] is JsonValue uv && uv.TryGetValue<string>(out var us) ? us : "";
                    if (ConnectionUrls.Within(new Uri(conn.BaseUrl), InlineSecrets.StaticPrefix(url)) is null)
                        issues.Add(LintIssue.Error("connection_url",
                            $"نشانی «{url}» در «{n.DisplayName}» بیرون از نشانی پایهٔ اتصال «{cname}» ({conn.BaseUrl}) است یا میزبانش از متغیرها ساخته می‌شود؛ با اتصال، مسیری زیر نشانی پایه بنویسید.", n.Id));
                    foreach (var secret in InlineSecrets.SecretNames(call).Where(x => !conn.Values.Contains(x)))
                        issues.Add(LintIssue.Error("unknown_secret", $"مقدار محرمانهٔ «{secret}» در اتصال «{cname}» تعریف نشده است («{n.DisplayName}»).", n.Id));
                }
            }
            // a model's table keys are those of its own workspace (the checker of a process knows it)
            if (Dmn.DecisionPins.KeyOf(n) is { } decision && !await refs.DecisionExists(decision, ct))
                issues.Add(LintIssue.Error("unknown_decision", $"جدول تصمیم «{decision}» («{n.DisplayName}») در فضای کاری این فرایند پیدا نشد.", n.Id));
            if (Text(n.Obj("due"), "decisionKey") is { } dueTable && !await refs.DecisionExists(dueTable, ct))
                issues.Add(LintIssue.Error("unknown_decision", $"جدول تصمیم مهلت «{dueTable}» («{n.DisplayName}») در فضای کاری این فرایند پیدا نشد.", n.Id));
            if (n.Type == NodeTypes.CallActivity && !string.IsNullOrWhiteSpace(n.CalledElement))
            {
                var versions = await refs.ProcessVersions(n.CalledElement, ct);
                if (versions is null) issues.Add(LintIssue.Error("unknown_process", $"فرایند «{n.CalledElement}» در «{n.DisplayName}» پیدا نشد.", n.Id));
                else if (versions.Length == 0) issues.Add(LintIssue.Warning("unpublished_process", $"فرایند «{n.CalledElement}» هنوز منتشر نشده است.", n.Id));
                else if (n.Str("binding") == "fixed" && n.Config["version"] is JsonValue v && v.TryGetValue<int>(out var ver) && !versions.Contains(ver))
                    issues.Add(LintIssue.Error("unknown_version", $"نسخهٔ {ver} فرایند «{n.CalledElement}» وجود ندارد.", n.Id));
            }
        }
        return issues;
    }

    public sealed record LintResult(ProcessModel? Model, List<LintIssue> Issues)
    {
        public bool CanPublish => Model is not null && !Issues.Any(i => i.IsError);
    }

    /// <summary>Parse + structural checks + references.</summary>
    public static async Task<LintResult> Run(string? xml, ExpressionEngine expr, IReferenceChecker? refs, CancellationToken ct = default)
    {
        var parsed = BpmnParser.Parse(xml);
        var issues = new List<LintIssue>(parsed.Issues);
        if (parsed.Model is null) return new(null, issues);
        issues.AddRange(Check(parsed.Model, expr));
        if (refs is not null) issues.AddRange(await CheckReferences(parsed.Model, refs, ct));
        // one message per element and code is enough
        var distinct = issues.GroupBy(i => (i.ElementId, i.Code, i.Message)).Select(g => g.First())
            .OrderBy(i => i.IsError ? 0 : 1).ToList();
        return new(parsed.Model, distinct);
    }
}
