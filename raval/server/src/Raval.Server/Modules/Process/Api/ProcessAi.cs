using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Api;

/// <summary>
/// AI around processes, always with a non-AI path: generating a draft process from a Persian description
/// (LLM → simplified JSON → validated → BPMN with auto-layout; never published automatically; without a model a
/// rule-based draft is built from the sentences), a case summary for the task page (no sensitive fields; without a
/// model a factual summary from the database) and data-driven assignee suggestions.
/// </summary>
public sealed partial class ProcessAi(IAiGateway ai, Db db, SettingsService settings, ProcessQueries queries, ProcessEngine engine, ModelCache models,
    ExpressionEngine expressions, ProcessDefinitions definitions, ILogger<ProcessAi> log)
{
    private static readonly JsonNode Schema = JsonNode.Parse("""
        {
          "type": "object",
          "properties": {
            "name": { "type": "string" },
            "nodes": { "type": "array", "items": { "type": "object", "properties": {
              "id": { "type": "string" },
              "type": { "type": "string", "enum": ["start", "end", "userTask", "serviceTask", "scriptTask", "exclusiveGateway", "parallelGateway", "inclusiveGateway", "timer"] },
              "name": { "type": "string" },
              "approval": { "type": "boolean" },
              "assignment": { "type": "object", "properties": {
                "rule": { "type": "string", "enum": ["initiator", "initiatorManager", "previousAssigneeManager", "managerChain", "initiatorRole"] },
                "roleName": { "type": "string" }, "levels": { "type": "integer" } } },
              "due": { "type": "string" },
              "timer": { "type": "string" } }, "required": ["id", "type", "name"] } },
            "flows": { "type": "array", "items": { "type": "object", "properties": {
              "from": { "type": "string" }, "to": { "type": "string" }, "name": { "type": "string" },
              "condition": { "type": "string" }, "default": { "type": "boolean" } }, "required": ["from", "to"] } },
            "variables": { "type": "array", "items": { "type": "object", "properties": {
              "key": { "type": "string" }, "label": { "type": "string" }, "type": { "type": "string" } } } }
          },
          "required": ["name", "nodes", "flows"]
        }
        """)!;

    private const string GeneratePrompt = """
        تو طراح فرایندهای بانکی با BPMN هستی. از توضیح کاربر یک فرایند اجرایی ساده بساز و فقط JSON مطابق ساختار خواسته‌شده برگردان.
        قواعد:
        - نام گام‌ها فارسی، کوتاه و با فعل باشد (مثل «بررسی کارشناس اعتبارات»).
        - انواع گره: start، end، userTask (کار انسانی)، serviceTask (فراخوانی سامانهٔ دیگر)، exclusiveGateway (تصمیم)، parallelGateway (کارهای هم‌زمان)، timer (انتظار با مدت ISO مثل P2D).
        - برای هر userTask قاعدهٔ تخصیص بده: initiator (آغازگر)، initiatorManager (مدیر مستقیم آغازگر)، previousAssigneeManager، managerChain با levels، یا initiatorRole با roleName (مثل «رئیس شعبه»).
        - گام‌های تأیید را approval=true بگذار؛ نتیجهٔ هر گام در متغیر tasks.<id>.outcome با مقدار approve یا reject است.
        - شرط جریان‌های خروجی دروازه‌ها عبارت JavaScript روی متغیرهای لاتین است، مثل amount > 500000000 یا tasks.review.outcome == "approve"؛ یک جریان خروجی هر دروازه را default بگذار.
        - مهلت هر کار را در due با مدت ISO در زمان کاری بنویس (مثل P1D یا PT4H).
        - شناسه‌ها لاتین، بدون فاصله و یکتا باشند. یک start و دست‌کم یک end بگذار.
        - متغیرهای لازم فرم را در variables با کلید لاتین و برچسب فارسی بیاور.
        """;

    public async Task<object> Generate(UserContext who, string? description, string? name, CancellationToken ct)
    {
        var text = description?.Trim() ?? "";
        if (text.Length < 10) throw ApiException.Validation(new Dictionary<string, string[]> { ["description"] = ["فرایند را دست‌کم در یک جمله شرح دهید."] });
        if (text.Length > 8000) text = text[..8000];
        var s = await settings.Get<ProcessSettings>(ct);
        SimpleModel model;
        string? note = null;
        var usedAi = false;
        JsonArray? variables = null;
        if (s.AiProcessGeneration && ai.IsAvailable(AiCapability.Chat))
        {
            try
            {
                var json = await ai.ChatJson([ChatMessage.System(GeneratePrompt), ChatMessage.User(text)], Schema,
                    new AiCaller(who.User?.Id, "process.generate", AiPriority.Standard), maxTokens: 3000, ct: ct);
                model = await FromAi(json, ct);
                variables = json["variables"] as JsonArray;
                usedAi = model.Nodes.Count > 0;
                if (!usedAi) { model = await Heuristic(text, ct); note = "پاسخ هوش مصنوعی گامی نداشت؛ پیش‌نویس ساده‌ای از متن ساخته شد."; }
            }
            catch (Exception e) when (e is AiUnavailableException or AiBusyException or ApiException { Code: "ai_bad_output" })
            {
                log.LogInformation("process generation fell back to the rule-based draft: {Message}", e.Message);
                model = await Heuristic(text, ct);
                note = "هوش مصنوعی پاسخ نداد؛ پیش‌نویس ساده‌ای از جمله‌های متن ساخته شد.";
            }
        }
        else
        {
            model = await Heuristic(text, ct);
            note = "هوش مصنوعی در دسترس نیست؛ پیش‌نویس ساده‌ای از جمله‌های متن ساخته شد.";
        }
        if (!string.IsNullOrWhiteSpace(name)) model.Name = name.Trim();
        var xml = BpmnWriter.Write(model);
        var lint = await Linter.Run(xml, expressions, definitions.References, ct);
        return new { xml, issues = lint.Issues, ai = usedAi, note, name = model.Name, variables };
    }

    /// <summary>The model's JSON → a simplified model (roles resolved by name, bad conditions dropped).</summary>
    private async Task<SimpleModel> FromAi(JsonNode json, CancellationToken ct)
    {
        var m = new SimpleModel { Name = json["name"].S() };
        foreach (var n in json["nodes"] as JsonArray ?? [])
        {
            if (n is not JsonObject o) continue;
            var node = new SimpleNode { Id = o["id"].S() ?? "", Type = o["type"].S() ?? "userTask", Name = o["name"].S() };
            var cfg = new JsonObject();
            if (o["approval"].B()) cfg["approval"] = true;
            if (o["due"].S() is { } due && Calendar.IsoDuration.TryParse(due, out _)) cfg["due"] = new JsonObject { ["duration"] = due, ["businessTime"] = true };
            if (o["assignment"] is JsonObject a && a["rule"].S() is { } rule)
            {
                var assignment = new JsonObject { ["rule"] = rule };
                if (rule == "managerChain") assignment["levels"] = Math.Clamp(a["levels"].I() ?? 1, 1, 5);
                if (rule == "initiatorRole")
                {
                    var roleName = a["roleName"].S() ?? "";
                    var role = await db.One<(Guid Id, string Name)>("""
                        select id, name from iam.roles where core.fa_normalize(name) = core.fa_normalize(@roleName)
                           or core.fa_normalize(name) like '%' || core.fa_normalize(@roleName) || '%' order by length(name) limit 1
                        """, new { roleName }, ct);
                    if (role.Id != Guid.Empty) { assignment["roleId"] = role.Id.ToString(); assignment["roleName"] = role.Name; }
                    else assignment = null;
                }
                if (assignment is not null) cfg["assignment"] = assignment;
            }
            if (node.Type == "timer") node.Value = o["timer"].S() is { } t && Calendar.IsoDuration.TryParse(t, out _) ? t : "P1D";
            node.Config = cfg.Count > 0 ? cfg : null;
            m.Nodes.Add(node);
        }
        foreach (var f in json["flows"] as JsonArray ?? [])
        {
            if (f is not JsonObject o) continue;
            var condition = o["condition"].S();
            if (condition is not null && expressions.SyntaxError(condition) is not null) condition = null;
            m.Flows.Add(new SimpleFlow { From = o["from"].S() ?? "", To = o["to"].S() ?? "", Name = o["name"].S(), Condition = condition, Default = o["default"].B() });
        }
        return m;
    }

    [GeneratedRegex(@"\n+|(?:^|\s)(?:[0-9۰-۹]+[\.\)\-])\s+|\s(?:سپس|بعد از آن|پس از آن|و بعد|در نهایت|و در پایان|و سپس)\s|[.؛;]\s*")]
    private static partial Regex StepSplit();

    /// <summary>Without a model: one approval step per sentence, assignments guessed from words like «مدیر» or «رئیس شعبه».</summary>
    private async Task<SimpleModel> Heuristic(string text, CancellationToken ct)
    {
        var parts = StepSplit().Split(text).Select(p => p.Trim(' ', '،', ',', '-', '•')).Where(p => p.Length >= 4).Take(15).ToList();
        if (parts.Count == 0) parts.Add(text.Length > 60 ? text[..60] : text);
        var steps = new List<ApprovalStep>();
        var roles = (await db.Query<(Guid Id, string Name)>("select id, name from iam.roles order by length(name) desc", ct: ct)).ToList();
        foreach (var part in parts)
        {
            var normalized = PersianText.Normalize(part);
            JsonObject? assignment = null;
            var role = roles.FirstOrDefault(r => normalized.Contains(PersianText.Normalize(r.Name)));
            if (role.Id != Guid.Empty) assignment = new JsonObject { ["rule"] = "initiatorRole", ["roleId"] = role.Id.ToString(), ["roleName"] = role.Name };
            else if (normalized.Contains("مدیر")) assignment = new JsonObject { ["rule"] = "initiatorManager" };
            else if (normalized.Contains("متقاضی") || normalized.Contains("اغازگر")) assignment = new JsonObject { ["rule"] = "initiator" };
            var title = part.Length > 60 ? part[..60] : part;
            steps.Add(new ApprovalStep { Name = title, Assignment = assignment, Due = "P2D" });
        }
        return BpmnWriter.ApprovalChain(new ApprovalChainInput { Name = "فرایند پیشنهادی", Steps = steps });
    }

    // ------------------------------------------------------------------------------------------ case summary
    /// <summary>A summary of the case for the person asking: its history and the case data they may read
    /// (<see cref="Readable"/>) go to the model, and the summary comes back to them.</summary>
    public async Task<object> Summarize(UserContext who, Guid instanceId, CancellationToken ct)
    {
        var (inst, p, rights) = await queries.Instance(who, instanceId, ct);
        var timeline = await queries.Timeline(instanceId, ct);
        var model = await models.Get(inst.VersionId, ct: ct);
        var state = new InstanceState { Row = inst, Model = model, Process = p };
        var sensitive = await engine.SensitiveKeys(state, ct);
        var initiator = inst.InitiatorId is { } ini ? await db.Scalar<string?>("select display_name from iam.users where id = @ini", new { ini }, ct) : null;
        var open = await db.Query<string>("select name from bpm.tasks where instance_id = @instanceId and status in ('open', 'waiting')", new { instanceId }, ct);
        var facts = new StringBuilder();
        facts.AppendLine($"فرایند: {p.Name} · پرونده {inst.Number} · {inst.Title}");
        facts.AppendLine($"آغاز: {Jalali.Format(inst.StartedAt, true)} توسط {initiator ?? "سامانه"} · وضعیت: {StatusLabel(inst.Status)}");
        foreach (var e in timeline.TakeLast(60))
        {
            var at = e["at"]?.GetValue<DateTime>() is { } d ? Jalali.Format(d, true) : "";
            var line = e["type"]?.GetValue<string>() switch
            {
                "activity" when e["nodeType"]?.GetValue<string>() is "userTask" or "manualTask" =>
                    $"{at} — مرحلهٔ «{e["nodeName"]}»" + (e["actorName"] is { } a ? $" توسط {a}" : "") + (e["outcome"] is { } o ? $"، نتیجه: {o}" : ""),
                "action" => $"{at} — {ActionLabel(e["action"]?.GetValue<string>())} {e["targetName"]}" + (e["note"] is { } n ? $": {n}" : ""),
                "comment" => $"{at} — نظر {e["actorName"]}: {Truncate(e["note"]?.GetValue<string>(), 300)}",
                _ => null,
            };
            if (line is not null) facts.AppendLine(line);
        }
        var vars = new StringBuilder();
        foreach (var (k, v) in (await Readable(who, inst, model, rights, sensitive, ct)).Take(40))
            vars.AppendLine($"{k}: {Truncate(v is JsonValue jv && jv.TryGetValue<string>(out var sv) ? sv : v!.ToJsonString(), 200)}");
        var fallback = $"{ProcessText.Case(inst.Number)} در فرایند «{p.Name}» در {Jalali.Format(inst.StartedAt, true, true)} " +
                       $"{(initiator is null ? "" : $"توسط {initiator} ")}آغاز شد. وضعیت: {StatusLabel(inst.Status)}." +
                       (open.Any() ? $" مرحلهٔ جاری: {string.Join("، ", open)}." : "") +
                       $" تعداد رویدادهای ثبت‌شده: {PersianText.ToPersianDigits(timeline.Count.ToString())}.";
        var s = await settings.Get<ProcessSettings>(ct);
        if (!s.AiCaseSummary || !ai.IsAvailable(AiCapability.Chat))
            return new { summary = fallback, ai = false, message = "هوش مصنوعی در دسترس نیست؛ خلاصهٔ واقعی از سوابق پرونده نمایش داده شد." };
        try
        {
            var r = await ai.Chat(new ChatRequest
            {
                Messages =
                [
                    ChatMessage.System("تو دستیار کارتابل بانکی هستی. از سوابق پرونده خلاصه‌ای کوتاه (حداکثر ۶ جمله) به فارسی بنویس: وضعیت فعلی، تصمیم‌های گرفته‌شده و نکات مهم برای مرحلهٔ بعد. عدد و تاریخی را که در داده‌ها نیست ننویس."),
                    ChatMessage.User("سوابق:\n" + facts + (vars.Length > 0 ? "\nداده‌های پرونده:\n" + vars : "")),
                ],
                MaxTokens = 600,
                Temperature = 0.2,
            }, new AiCaller(who.User?.Id, "process.case_summary", AiPriority.Interactive), ct);
            return new { summary = r.Content.Trim(), ai = true, facts = fallback };
        }
        catch (Exception e) when (e is AiUnavailableException or AiBusyException)
        {
            return new { summary = fallback, ai = false, message = e.Message };
        }
    }

    /// <summary>
    /// The case's variables this person may read, for what is made from them and given back to them (the case summary):
    /// <list type="bullet">
    /// <item>never a sensitive one: <see cref="ProcessEngine.SensitiveKeys"/>, and the fields marked sensitive in any version of
    /// a form a step of the case showed (also one its process version no longer names, after a migration);</item>
    /// <item>never a field a form of the case hides from the person — field access «hiddenFor» of the version a record was
    /// saved under or of the current one, as the task page reads the case data (<see cref="IFormRecords.ForReader"/>):
    /// the forms of the case's steps, of its record and of its process version's nodes all count;</item>
    /// <item>for people who are not monitors of the case — the case page shows the variables to monitors only — only fields
    /// a step of the case shows on its task page (the step's form version without the fields the step hides; everyone
    /// who views the case may open each of its steps).</item>
    /// </list>
    /// </summary>
    private async Task<JsonObject> Readable(UserContext who, InstanceRow inst, ProcessModel model, ProcessQueries.Rights rights,
        HashSet<string> sensitive, CancellationToken ct)
    {
        var data = new JsonObject();
        foreach (var (k, v) in inst.Variables)
            if (k is not ("tasks" or "outcome") && !sensitive.Contains(k) && v is not null) data[k] = v.DeepClone();
        if (data.Count == 0) return data;
        // without a forms module no field has access rules, and steps show no form: the variables are the monitors' alone
        if (engine.Forms is not { } forms) return who.IsSystem || rights.Monitor ? data : [];
        var hidden = new HashSet<string>(StringComparer.Ordinal);
        var seenForms = new HashSet<string>(StringComparer.Ordinal);
        var seenReads = new HashSet<(Guid, int?, Guid?)>();
        async Task Read(FormDefinition def, int? version, Guid? recordId)
        {
            if (seenForms.Add(def.Key)) hidden.UnionWith(await forms.SensitiveKeys(def.Key, ct));
            if (who.IsSystem || !seenReads.Add((def.Id, version, recordId))) return;
            // left out for the person, or masked (sensitive in a record's own version): not readable here
            var shown = await forms.ForReader(who, def.Id, version, recordId, data, ct);
            foreach (var (k, v) in data)
                if (!shown.TryGetPropertyValue(k, out var s) || !JsonNode.DeepEquals(s, v)) hidden.Add(k);
        }
        // each step showing a form reads the case data as its task page does (ProcessQueries.TaskDetail)
        var steps = await db.Query<(Guid FormId, int? Version, Guid? RecordId, JsonObject? States, string? DefaultState)>("""
            select distinct t.form_id, t.form_version,
                   case when coalesce(t.config->>'formMode', 'case') = 'case' then i.record_id else t.record_id end,
                   t.field_states, t.config->>'defaultFieldState'
            from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where t.instance_id = @id and t.form_id is not null
            """, new { id = inst.Id }, ct);
        var shownBySteps = new HashSet<string>(StringComparer.Ordinal);
        foreach (var step in steps)
        {
            if (await forms.GetForm(step.FormId, step.Version, ct) is not { } def) continue;
            var fields = forms.Fields(def.Schema);
            var states = ProcessEngine.EffectiveStates(step.States, step.DefaultState, fields);
            foreach (var f in fields)
                if (states?.GetValueOrDefault(f.Key) != "hidden") shownBySteps.Add(f.Key);
            await Read(def, step.Version, step.RecordId);
        }
        // the case record's form (read by the record's own version) and the forms of the version's nodes (the start form,
        // steps still to come)
        var caseKey = inst.CaseFormKey ?? model.NoneStarts(null).FirstOrDefault()?.Obj("form")?["key"].S();
        var keys = model.Nodes.Values.Select(n => n.Obj("form")?["key"].S()).Append(caseKey).OfType<string>().Distinct();
        foreach (var key in keys)
            if (await forms.GetFormByKey(key, ct: ct) is { } def)
                await Read(def, null, key == caseKey ? inst.RecordId : null);
        var result = new JsonObject();
        foreach (var (k, v) in data)
            if (!hidden.Contains(k) && (who.IsSystem || rights.Monitor || shownBySteps.Contains(k))) result[k] = v?.DeepClone();
        return result;
    }

    private static string? Truncate(string? s, int n) => s is null ? null : s.Length > n ? s[..n] + "…" : s;

    public static string StatusLabel(string s) => s switch
    {
        "active" => "در جریان", "suspended" => "معلق", "completed" => "پایان‌یافته", "cancelled" => "لغوشده", "failed" => "ناموفق", _ => s,
    };

    public static string ActionLabel(string? a) => a switch
    {
        "forward" => "ارجاع به", "delegate" => "تفویض به", "cc" => "رونوشت", "return" => "برگشت", "request_info" => "درخواست اطلاعات از",
        "answer_info" => "پاسخ درخواست اطلاعات", "resume" => "ادامهٔ کار", "claim" => "برداشتن کار", "unclaim" => "رها کردن کار",
        "reassign" => "واگذاری دوباره به", "escalate" => "تشدید", "remind" => "یادآوری", _ => a ?? "",
    };

    // ------------------------------------------------------------------------------------------ assignee suggestions
    /// <summary>Who could take this task: candidates (or past performers of the step) ranked by open load, then speed.</summary>
    public async Task<object> SuggestAssignees(UserContext who, Guid taskId, CancellationToken ct)
    {
        var task = await db.One<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where id = @taskId", new { taskId }, ct) ?? throw ApiException.NotFound("کار پیدا نشد.");
        var (inst, p, rights) = await queries.Instance(who, task.InstanceId, ct);
        if (!rights.Manage && await engine.ActingFor(who, task, p, ct) is null) throw ApiException.Forbidden();
        var pool = await db.Tx(async (_, tx) =>
        {
            var roles = (task.CandidateRoles ?? []).Select(r => (r?["roleId"].G() ?? Guid.Empty, r?["unitId"].G())).ToList();
            return await AssignmentResolver.ExpandUsers(tx, task.CandidateUsers, task.CandidateGroups, task.CandidateUnits, roles, 200, ct);
        }, ct);
        if (pool.Count == 0)
            pool = (await db.Query<Guid>("""
                select coalesce(on_behalf_of, completed_by) from bpm.tasks where process_id = @p and node_id = @n and status = 'completed'
                  and completed_at > now() - interval '180 days' and completed_by is not null
                group by 1 order by count(*) desc limit 20
                """, new { p = task.ProcessId, n = task.NodeId }, ct)).ToList();
        // never the person asking, the current holder (or the one they act for) nor anyone maker-checker keeps off this step:
        // a forward to any of them is refused
        var excluded = task.ExcludedUsers.ToHashSet();
        excluded.UnionWith(await engine.MakerCheckerExcluded(task, inst, ct));
        foreach (var x in new[] { who.User?.Id, task.AssigneeId, task.DelegatedFrom }) if (x is { } id) excluded.Add(id);
        var rows = await db.Rows("""
            select u.id as user_id, u.display_name as name, ou.name as unit,
                   (select count(*) from bpm.tasks t where t.assignee_id = u.id and t.status in ('open', 'waiting')) as open_tasks,
                   (select count(*) from bpm.tasks t where t.completed_by = u.id and t.process_id = @p and t.node_id = @n) as done_here,
                   (select round(avg(extract(epoch from t.completed_at - t.created_at) / 3600)::numeric, 1) from bpm.tasks t
                     where t.completed_by = u.id and t.process_id = @p and t.node_id = @n and t.completed_at > now() - interval '180 days') as avg_hours
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
            where u.id = any(@pool) and u.status = 'active'
            order by open_tasks, avg_hours nulls last, done_here desc
            limit 10
            """, new { pool = pool.Where(x => !excluded.Contains(x)).ToArray(), p = task.ProcessId, n = task.NodeId }, ct);
        return new { items = rows, basis = "بار کاری باز، سرعت انجام همین مرحله در ۶ ماه گذشته" };
    }
}
