using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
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
/// AI around processes, always with a non-AI path: a draft process from a Persian description (read by rules first, a model
/// asked only for what they are not sure of — <see cref="IProcessDrafts"/>; never saved nor published automatically), a case
/// summary for the task page (no sensitive fields; without a
/// model a factual summary from the database) and data-driven assignee suggestions.
/// </summary>
public sealed class ProcessAi(IAiGateway ai, Db db, AccessService access, AuditService audit, SettingsService settings, ProcessQueries queries, ProcessEngine engine,
    ExpressionEngine expressions, ProcessDefinitions definitions, IProcessDrafts drafts)
{
    /// <summary>Longest description of a draft, in characters; a longer one is refused, never cut.</summary>
    public const int MaxDescription = 8000;

    /// <summary>A draft for the designer from a Persian description (<see cref="IProcessDrafts"/>: who does each step found in the
    /// directory, the organisation's forms used, what is left open told); nothing is saved or published. It is for whoever may design
    /// the process — the one being designed (<paramref name="processId"/>), else one made in the workspace (<paramref name="workspaceId"/>),
    /// as <see cref="ProcessDefinitions.Create"/> asks — and audited without the words.</summary>
    public async Task<object> Generate(UserContext who, string? description, string? name, Guid? workspaceId, Guid? processId, CancellationToken ct)
    {
        Guid workspace;
        if (processId is { } id) workspace = (await definitions.Visible(who, id, Perm.DesignProcess, ct)).WorkspaceId;
        else if (workspaceId is { } wid)
        {
            var ws = await db.One<(Guid Id, Guid SecurableId)>("select id, securable_id from core.workspaces where id = @wid", new { wid }, ct);
            if (ws.Id == Guid.Empty) throw ApiException.NotFound("فضای کاری پیدا نشد.");
            await access.Demand(who, ws.SecurableId, Perm.DesignProcess, ct, "برای ساخت پیش‌نویس فرایند در این فضای کاری دسترسی طراحی فرایند لازم است.");
            workspace = ws.Id;
        }
        else throw ApiException.Validation(new Dictionary<string, string[]> { ["workspaceId"] = ["فرایند یا فضای کاری‌ای را که پیش‌نویس برای آن است مشخص کنید."] });
        var text = description?.Trim() ?? "";
        if (text.Length < 10) throw ApiException.Validation(new Dictionary<string, string[]> { ["description"] = ["فرایند را دست‌کم در یک جمله شرح دهید."] });
        if (text.Length > MaxDescription) throw ApiException.Validation(new Dictionary<string, string[]> { ["description"] = ["شرح فرایند حداکثر ۸۰۰۰ نویسه است."] });
        var s = await settings.Get<ProcessSettings>(ct);
        var draft = await drafts.Draft(who, new ProcessDraftRequest(text, name, workspace, s.AiProcessGeneration, processId), ct);
        var lint = await Linter.Run(draft.Xml, expressions, definitions.References, ct);
        await audit.Write(who, "process.ai_generate", processId is null ? "workspace" : "process", (processId ?? workspace).ToString(),
            new { length = text.Length, ai = draft.Ai, notes = draft.Notes.Count }, workspace, ct: ct);
        return new { xml = draft.Xml, issues = lint.Issues, ai = draft.Ai, notes = draft.Notes, name = draft.Name, variables = draft.Variables, similar = draft.Similar };
    }

    // ------------------------------------------------------------------------------------------ case summary
    /// <summary>A summary of the case for the person asking: its history and the case data they may read
    /// (<see cref="Readable"/>) go to the model, and the summary comes back to them (who has then read the case: a forward to
    /// them can no longer be recalled, <see cref="ProcessEngine.MarkCaseOpened"/>).</summary>
    public async Task<object> Summarize(UserContext who, Guid instanceId, CancellationToken ct)
    {
        var (inst, p, rights) = await queries.Instance(who, instanceId, ct);
        await engine.MarkCaseOpened(who, inst, p, ct);
        var timeline = await queries.Timeline(instanceId, ct);
        var initiator = inst.InitiatorId is { } ini ? await db.Scalar<string?>("select display_name from iam.users where id = @ini", new { ini }, ct) : null;
        var open = await db.Query<string>("select name from bpm.tasks where instance_id = @instanceId and status in ('open', 'waiting')", new { instanceId }, ct);
        // '\n' and not AppendLine (the OS newline): the Windows service sends the model the prompt the tests see
        var facts = new StringBuilder();
        facts.Append($"فرایند: {p.Name} · پرونده {inst.Number} · {inst.Title}").Append('\n');
        facts.Append($"آغاز: {Jalali.Format(inst.StartedAt, true)} توسط {initiator ?? "سامانه"} · وضعیت: {StatusLabel(inst.Status)}").Append('\n');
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
            if (line is not null) facts.Append(line).Append('\n');
        }
        var vars = new StringBuilder();
        foreach (var (k, v) in (await Readable(who, inst, rights, ct)).Take(40))
            vars.Append($"{k}: {Truncate(v is JsonValue jv && jv.TryGetValue<string>(out var sv) ? sv : v!.ToJsonString(), 200)}").Append('\n');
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
            if (r.Content.Trim() is not { Length: > 0 } summary)
                return new { summary = fallback, ai = false, message = "مدل پاسخی ننوشت؛ خلاصهٔ واقعی از سوابق پرونده نمایش داده شد." };
            return new { summary, ai = true, facts = fallback };
        }
        catch (Exception e) when (e is AiUnavailableException or AiBusyException)
        {
            return new { summary = fallback, ai = false, message = e.Message };
        }
    }

    /// <summary>
    /// The case's variables this person may read, for what is made from them and given back to them (the case summary):
    /// <list type="bullet">
    /// <item>never a sensitive one (<see cref="ProcessEngine.ReadCase"/>): the processes of the case's call tree list it, or a
    /// form the case's data went through marks it sensitive in any version — the forms of the case's steps, of its record
    /// and of its process version's nodes, and those of every case its call tree shares data with (a call activity hands
    /// the parent's variables to the child and the child's back), also a form its process version no longer names;</item>
    /// <item>never a field one of those forms hides from the person — field access «hiddenFor» of the version the data was
    /// read by or of the current one, as the task page reads the case data (<see cref="IFormRecords.ForReader"/>);</item>
    /// <item>for people who are not monitors of the case — the case page shows the variables to monitors only — only fields
    /// a step of the case shows on its task page (the step's form version without the fields the step hides; everyone
    /// who views the case may open each of its steps).</item>
    /// </list>
    /// </summary>
    private async Task<JsonObject> Readable(UserContext who, InstanceRow inst, ProcessQueries.Rights rights, CancellationToken ct)
    {
        var data = new JsonObject();
        foreach (var (k, v) in inst.Variables)
            if (k is not ("tasks" or "outcome") && v is not null) data[k] = v.DeepClone();
        if (data.Count == 0) return data;
        var reading = await engine.ReadCase(who, inst, data, ct);
        var result = new JsonObject();
        // without a forms module no field has access rules, and steps show no form: the variables are the monitors' alone
        if (engine.Forms is not { } forms)
        {
            if (who.IsSystem || rights.Monitor)
                foreach (var (k, v) in data)
                    if (!reading.Sensitive.Contains(k)) result[k] = v?.DeepClone();
            return result;
        }
        // each step showing a form reads the case data as its task page does (ProcessQueries.TaskDetail)
        var shownBySteps = new HashSet<string>(StringComparer.Ordinal);
        if (!who.IsSystem && !rights.Monitor)
        {
            var steps = await db.Query<(Guid FormId, int? Version, JsonObject? States, string? DefaultState)>("""
                select distinct t.form_id, t.form_version, t.field_states, t.config->>'defaultFieldState'
                from bpm.tasks t where t.instance_id = @id and t.form_id is not null
                """, new { id = inst.Id }, ct);
            foreach (var step in steps)
            {
                if (await forms.GetForm(step.FormId, step.Version, ct) is not { } def) continue;
                var fields = forms.Fields(def.Schema);
                var states = ProcessEngine.EffectiveStates(step.States, step.DefaultState, fields);
                foreach (var f in fields)
                    if (states?.GetValueOrDefault(f.Key) != "hidden") shownBySteps.Add(f.Key);
            }
        }
        foreach (var (k, v) in data)
        {
            // left out for the person or masked by one of the forms (sensitive there): not readable here
            if (reading.Sensitive.Contains(k) || reading.Masked.Contains(k) || !reading.Data.TryGetPropertyValue(k, out var shown) || !JsonNode.DeepEquals(shown, v)) continue;
            if (who.IsSystem || rights.Monitor || shownBySteps.Contains(k)) result[k] = v?.DeepClone();
        }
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
        // never the person asking, the current holder (or the one they act for), anyone maker-checker keeps off this step nor
        // a person it is about: a forward to any of them is refused
        var excluded = task.ExcludedUsers.Concat(task.Subjects).ToHashSet();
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
