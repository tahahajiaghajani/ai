using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Bpm.Engine;

/// <param name="Unattended">An event's start (a timer, a signal, a message a process threw): nobody would see a refusal, so
/// a case deadline that cannot be read starts the case with its fixed duration (or none) and a case incident instead of
/// refusing it (<see cref="EngineRun.CreateInstance"/>).</param>
public sealed record StartInput(JsonObject? Data, string? BusinessKey = null, Guid? DraftId = null, string? StartNodeId = null, bool Unattended = false);
public sealed record StartResult(Guid InstanceId, string? Number, Guid? TaskId);
public sealed record CompleteInput(string? Outcome, JsonObject? Data, string? Comment);
public sealed record CompleteResult(Guid InstanceId, Guid? NextTaskId);
public sealed record Acting(Guid UserId, Guid? OnBehalfOf);
public sealed record DelegationScope(Guid From, bool All, string[] Processes);

public sealed class TimerRow
{
    public Guid Id { get; set; }
    public Guid InstanceId { get; set; }
    public Guid TokenId { get; set; }
    public string NodeId { get; set; } = "";
    public string Kind { get; set; } = "";
    public DateTime DueAt { get; set; }
    public string? Cycle { get; set; }
    public Guid? JobId { get; set; }
    public string Status { get; set; } = "";
}

/// <summary>
/// The process engine as the rest of the server sees it (scoped: one per request or job). Every operation runs in
/// one transaction that locks the root instance row of the case, advances tokens synchronously to the next wait
/// states, and after commit flushes notifications and pushes "kartable.changed" to the people affected.
/// </summary>
public sealed partial class ProcessEngine(
    Db db,
    ExpressionEngine expressions,
    AccessService access,
    JobQueue queue,
    Notifier notifier,
    SettingsService settings,
    BusinessCalendar calendar,
    ModelCache models,
    AssignmentResolver assignment,
    AuditService audit,
    ProcessClock clock,
    LiveEvents live,
    ExternalConnectors connectors,
    AiTaskCalls aiCalls,
    IServiceProvider services,
    ILogger<ProcessEngine> log)
{
    internal Db Db => db;
    internal ExpressionEngine Expressions => expressions;
    internal AccessService Access => access;
    internal Notifier Notifier => notifier;
    internal SettingsService Settings => settings;
    internal BusinessCalendar Calendar => calendar;
    internal ModelCache Models => models;
    internal AssignmentResolver Assignment => assignment;
    internal ProcessClock Clock => clock;
    internal ILogger Log => log;
    internal AuditService Audit => audit;

    /// <summary>The forms module (optional: without it task forms are kept as task data only).</summary>
    public IFormRecords? Forms => services.GetService<IFormRecords>();

    // ====================================================================================== infrastructure
    internal async Task<Guid> Enqueue(NpgsqlTransaction tx, string kind, object payload, DateTime runAt, string? dedupe, CancellationToken ct, int maxAttempts = 5,
        string lane = Lanes.Engine) =>
        await queue.Enqueue(lane, kind, payload, new EnqueueOptions(Priority: 10, RunAt: runAt, DedupeKey: dedupe, MaxAttempts: maxAttempts), tx, ct);

    internal static Task CancelJobs(NpgsqlTransaction tx, string dedupePattern, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(tx.Cmd("update core.jobs set status = 'cancelled', finished_at = now() where status = 'queued' and dedupe_key like @p",
            new { p = dedupePattern }, ct));

    /// <summary>Case number with the Jalali year: {prefix}-{1405}-{00042} (counter row-locked per process and year);
    /// <paramref name="past"/>: the sequence the number must come after (its start form has records numbered up to it in
    /// this pattern, <see cref="RecordSaveOptions.CaseNumber"/>) — the counter moves on past it.</summary>
    public static async Task<string> NextNumber(NpgsqlTransaction tx, ProcessRow p, ProcessModel? model, DateTime now, CancellationToken ct, long? past = null)
    {
        var (jy, _, _) = Jalali.Parts(now);
        var n = await tx.Connection!.ExecuteScalarAsync<long>(tx.Cmd("""
            insert into core.counters (scope, value) values (@s, coalesce(@past, 0) + 1)
            on conflict (scope) do update set value = greatest(core.counters.value, coalesce(@past, 0)) + 1 returning value
            """, new { s = $"bpm:{p.Id}:{jy}", past }, ct));
        var cfg = p.Settings["numbering"] as JsonObject ?? model?.Config["numbering"] as JsonObject;
        var prefix = cfg?["prefix"].S()?.Trim();
        var digits = Math.Clamp(cfg?["digits"].I() ?? 5, 1, 12);
        var seq = n.ToString("D" + digits);
        return string.IsNullOrEmpty(prefix) ? $"{jy}-{seq}" : $"{prefix}-{jy}-{seq}";
    }

    public string? RenderTitle(ProcessRow p, ProcessModel model, JsonObject vars)
    {
        var template = p.Settings["titleTemplate"].S() ?? model.Config["titleTemplate"].S();
        if (template is null) return null;
        var d = new Dictionary<string, JsonNode?>();
        foreach (var (k, v) in vars) if (JsonVars.IsIdentifier(k)) d[k] = v;
        var s = Render(template, d);
        return string.IsNullOrWhiteSpace(s) ? null : s.Length > 300 ? s[..300] : s;
    }

    /// <summary>Renders a {{…}} template; a broken expression gives null (the caller falls back).</summary>
    public string? Render(string? template, IReadOnlyDictionary<string, JsonNode?> vars)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        try { return Templates.Render(template, vars, expressions).Trim(); }
        catch (ExpressionException) { return null; }
    }

    public static async Task LockRoot(NpgsqlTransaction tx, Guid instanceId, CancellationToken ct)
    {
        var root = await tx.Connection!.ExecuteScalarAsync<Guid?>(tx.Cmd("select coalesce(root_instance_id, id) from bpm.instances where id = @instanceId", new { instanceId }, ct))
            ?? throw ApiException.NotFound("پرونده پیدا نشد.");
        await tx.Connection!.ExecuteAsync(tx.Cmd("select 1 from bpm.instances where id = @root for update", new { root }, ct));
    }

    /// <summary>One engine transaction (root locked when an instance is given), then notifications and live push.</summary>
    public async Task<T> InRun<T>(UserContext who, Guid? instanceId, Func<EngineRun, Task<T>> work, CancellationToken ct)
    {
        EngineRun? run = null;
        var result = await db.Tx(async (_, tx) =>
        {
            if (instanceId is { } id) await LockRoot(tx, id, ct);
            run = new EngineRun(this, tx, who, clock.UtcNow, ct);
            var r = await work(run);
            await run.Run();
            return r;
        }, ct);
        await AfterCommit(run!);
        return result;
    }

    private async Task AfterCommit(EngineRun run)
    {
        // the AI task calls this change left without their task give their place in the AI queue back
        aiCalls.Check(run.Instances);
        try { await notifier.Flush(); } catch (Exception e) { log.LogDebug(e, "notification flush failed"); }
        if (run.Affected.Count == 0) return;
        try
        {
            // per person, naming only their own cases and tasks, coalesced (a busy group queue would otherwise push to every
            // member on every task event)
            await live.KartableChanged(run.Affected);
        }
        catch (Exception e) { log.LogDebug(e, "live push failed"); }
    }

    // ====================================================================================== who may act
    public static bool IsCandidate(TaskRow t, PrincipalSet p) =>
        t.CandidateUsers.Contains(p.UserId)
        || t.CandidateGroups.Any(p.Groups.Contains)
        || p.OrgUnitId is { } u && t.CandidateUnits.Contains(u)
        || RoleMatch(t.CandidateRoleKeys, p);

    public static bool RoleMatch(IEnumerable<string> keys, PrincipalSet p)
    {
        foreach (var k in keys)
        {
            var parts = k.Split(':');
            if (parts.Length != 2 || !Guid.TryParse(parts[0], out var role)) continue;
            Guid? unit = parts[1] == "*" ? null : Guid.TryParse(parts[1], out var u) ? u : null;
            if (p.Roles.Any(h => h.RoleId == role && (unit is null || h.UnitId is null || h.UnitId == unit))) return true;
        }
        return false;
    }

    /// <summary>The role keys a person matches in SQL: "role:unit" for each holding and "role:*" for any unit.</summary>
    public static string[] RoleKeysOf(PrincipalSet p) =>
        p.Roles.SelectMany(h => new[] { $"{h.RoleId}:*", h.UnitId is { } u ? $"{h.RoleId}:{u}" : null }).Where(x => x is not null).Select(x => x!).Distinct().ToArray();

    /// <summary>People who delegated their work to <paramref name="me"/> now (out of office).</summary>
    public async Task<List<DelegationScope>> Delegations(Guid me, CancellationToken ct)
    {
        var rows = await db.Query<(Guid From, JsonNode? Scope)>("""
            select d.from_user, d.scope from iam.delegations d join iam.users u on u.id = d.from_user
            where d.to_user = @me and d.revoked_at is null and d.valid_from <= now() and d.valid_to > now() and u.deleted_at is null
            """, new { me }, ct);
        return rows.GroupBy(r => r.From).Select(g =>
        {
            var all = g.Any(r => r.Scope?["all"].B() == true || r.Scope?["processes"] is null);
            var procs = g.SelectMany(r => (r.Scope?["processes"] as JsonArray ?? []).Select(x => x.S() ?? "")).Where(x => x.Length > 0).Distinct().ToArray();
            return new DelegationScope(g.Key, all, procs);
        }).ToList();
    }

    public static bool Covers(DelegationScope d, ProcessRow p) => d.All || d.Processes.Contains(p.Key) || d.Processes.Contains(p.Id.ToString());

    /// <summary>Whether (and for whom) a person may work on a task: assignee, candidate, or delegate of either — never one of
    /// the people the step is about (<see cref="TaskRow.Subjects"/>), however it would reach them (a delegation of whoever
    /// holds it, a queue they are in), nor anyone for one of them.</summary>
    public async Task<Acting?> ActingFor(UserContext who, TaskRow task, ProcessRow process, CancellationToken ct)
    {
        if (who.User is not { } u) return null;
        if (task.Subjects.Contains(u.Id)) return null;
        if (task.AssigneeId == u.Id) return new Acting(u.Id, task.DelegatedFrom);
        if (task.AssigneeId is null && IsCandidate(task, await access.Principals(u.Id, ct))) return new Acting(u.Id, null);
        foreach (var d in await Delegations(u.Id, ct))
        {
            if (!Covers(d, process) || task.Subjects.Contains(d.From)) continue;
            if (task.AssigneeId == d.From) return new Acting(u.Id, d.From);
            if (task.AssigneeId is null && IsCandidate(task, await access.Principals(d.From, ct))) return new Acting(u.Id, d.From);
        }
        return null;
    }

    public static async Task<TaskRow> LoadTask(NpgsqlTransaction tx, Guid taskId, CancellationToken ct) =>
        await tx.Connection!.QueryFirstOrDefaultAsync<TaskRow>(tx.Cmd($"select {TaskRow.Columns} from bpm.tasks where id = @taskId for update", new { taskId }, ct))
        ?? throw ApiException.NotFound("کار پیدا نشد.");

    public async Task<Guid> InstanceOfTask(Guid taskId, CancellationToken ct) =>
        await db.Scalar<Guid?>("select instance_id from bpm.tasks where id = @taskId", new { taskId }, ct) ?? throw ApiException.NotFound("کار پیدا نشد.");

    // ====================================================================================== start
    /// <param name="alongside">Work committed in the same transaction as the new case (it gets the case id; throwing rolls the start back).</param>
    public async Task<StartResult> Start(UserContext who, ProcessRow p, StartInput input, CancellationToken ct, Func<EngineRun, Guid, Task>? alongside = null)
    {
        if (p.CurrentVersion is null || p.Status != "published") throw ApiException.BadRequest("این فرایند هنوز منتشر نشده است.");
        if (p.DeletedAt is not null) throw ApiException.NotFound("فرایند پیدا نشد.");
        var versionId = await db.Scalar<Guid>("select id from bpm.process_versions where process_id = @id and version = @v", new { id = p.Id, v = p.CurrentVersion }, ct);
        var model = await models.Get(versionId, ct: ct);
        var start = input.StartNodeId is { } sid
            ? model.Nodes.GetValueOrDefault(sid) ?? throw ApiException.BadRequest("رویداد شروع پیدا نشد.")
            : model.NoneStarts(null).FirstOrDefault() ?? throw ApiException.BadRequest("این فرایند با پیام یا زمان‌بندی آغاز می‌شود و شروع دستی ندارد.");
        var data = input.Data ?? [];
        var instanceId = Uuid7.New();
        var userId = who.User?.Id;
        // the start form is looked up before the transaction: from its save on, the form's numbering counter stays locked until commit
        var formKey = start.Obj("form")?["key"].S();
        var startForm = formKey is not null && Forms is { } lookup
            ? await lookup.GetFormByKey(formKey, start.Obj("form")!["version"].I(), ct)
              ?? throw ApiException.BadRequest($"فرم شروع «{formKey}» پیدا نشد یا منتشر نشده است.")
            : null;
        // the external inquiries the start form needs are made outside the engine's transaction, which then runs again
        var inquiries = new FormInquiryRun("process");
        var result = await FormInquiryRun.Attempts(() => InRun(who, null, async run =>
        {
            // an archived workspace's processes start no case (WorkspaceGuard): by hand, by message, by timer or by automation
            await WorkspaceGuard.RequireWritable(run.Tx, p.WorkspaceId, ct);
            Guid? recordId = null;
            var vars = new JsonObject();
            // the record of the start form takes the case's number, so that people see one number for both: the store asks for
            // it once it holds the form's numbering (as before, the form's lock before the process's counter) and, while the
            // form has a record with the one offered, for one past the highest the form has in its pattern; the case keeps the
            // last, the one its record took
            string? number = null;
            async Task<string?> CaseNumber(long? past) => number = await NextNumber(run.Tx, p, model, run.Now, ct, past);
            if (startForm is { } def && Forms is { } forms)
            {
                var fields = forms.Fields(def.Schema);
                var states = EffectiveStates(start.Obj("fieldStates"), start.Str("defaultFieldState"), fields);
                var saved = await forms.Save(run.Tx, who, def.Id, def.Version, null, Writable(data, fields, states),
                    new RecordSaveOptions(states, "submitted", instanceId, SkipPermissionCheck: true, Inquiries: inquiries, CaseNumber: CaseNumber), ct);
                recordId = saved.RecordId;
                foreach (var (k, v) in saved.Data) vars[k] = v?.DeepClone();
            }
            else foreach (var (k, v) in formKey is null ? data : Filter(data, start.Obj("fieldStates"), start.Str("defaultFieldState"), out _)) vars[k] = v?.DeepClone();
            var inst = await run.CreateInstance(p, versionId, model, userId, vars, string.IsNullOrWhiteSpace(input.BusinessKey) ? null : input.BusinessKey.Trim(),
                null, null, recordId, userId, instanceId, input.Unattended, number);
            inst.Row.CaseFormKey = formKey;
            run.Enter(inst, run.NewToken(inst, start.Id, null));
            if (input.DraftId is { } draft && userId is { } me)
                await run.C.ExecuteAsync(run.Tx.Cmd("delete from bpm.drafts where id = @draft and user_id = @me", new { draft, me }, ct));
            if (alongside is not null) await alongside(run, instanceId);
            await audit.Write(who, "process.started", "instance", instanceId.ToString(), new { process = p.Key, number = inst.Row.Number }, p.WorkspaceId, run.Tx, ct);
            return inst.Row.Number;
        }, ct), ct);
        Guid? task = userId is { } uid
            ? await db.Scalar<Guid?>("select id from bpm.tasks where instance_id = @instanceId and assignee_id = @uid and status = 'open' order by created_at, id limit 1", new { instanceId, uid }, ct)
            : null;
        return new StartResult(instanceId, result, task);
    }

    // ====================================================================================== complete
    /// <summary>The code of the refusal of a second committee vote by one person (403).</summary>
    public const string CommitteeVoteRefused = "committee_vote";

    public async Task<CompleteResult> Complete(UserContext who, Guid taskId, CompleteInput input, CancellationToken ct)
    {
        var me = who.Require().Id;
        var instanceId = await InstanceOfTask(taskId, ct);
        Guid? workspace = null;
        // the external inquiries the task form needs are made outside the engine's transaction, which then runs again
        var inquiries = new FormInquiryRun("process");
        await CommitteeAudited(who, taskId, () => workspace, () => FormInquiryRun.Attempts(() => InRun(who, instanceId, Work, ct), ct), ct);
        var next = await db.Scalar<Guid?>("""
            select t.id from bpm.tasks t join bpm.instances i on i.id = t.instance_id
            where i.root_instance_id = (select root_instance_id from bpm.instances where id = @instanceId)
              and t.status = 'open' and t.assignee_id = @me order by t.created_at desc, t.id desc limit 1
            """, new { instanceId, me }, ct);
        return new CompleteResult(instanceId, next);

        async Task<bool> Work(EngineRun run)
        {
            var task = await LoadTask(run.Tx, taskId, ct);
            var inst = await run.Load(task.InstanceId);
            workspace = inst.Process.WorkspaceId;
            EnsureWorkable(inst, task);
            var acting = await ActingFor(who, task, inst.Process, ct) ?? throw ApiException.Forbidden("این کار در کارتابل شما نیست.");
            var outcomes = task.Outcomes;
            var outcome = input.Outcome ?? (outcomes.Count == 1 ? outcomes[0]?["key"].S() : null)
                ?? throw ApiException.Validation(new Dictionary<string, string[]> { ["outcome"] = ["نتیجهٔ کار را انتخاب کنید."] });
            var def = outcomes.FirstOrDefault(o => o?["key"].S() == outcome) ?? throw ApiException.BadRequest("این نتیجه برای این کار تعریف نشده است.");
            if (def["requireComment"].B() && string.IsNullOrWhiteSpace(input.Comment))
                throw ApiException.Validation(new Dictionary<string, string[]> { ["comment"] = ["برای این نتیجه نوشتن توضیح لازم است."] });
            await DemandMakerChecker(run, inst, task, acting, ct);
            if (task.Kind == "info")
            {
                await run.CompleteTask(inst, task, acting.UserId, acting.OnBehalfOf, "answer", [], input.Comment, null);
                if (task.ParentTaskId is { } parentId) await run.ResumeAfterInfo(inst, await LoadTask(run.Tx, parentId, ct), acting.UserId, input.Comment, null);
                return true;
            }
            // one person, one vote: not a second vote in a committee, nor a member's vote cast by another member
            await DemandCommitteeSeat(run, inst, task, acting.UserId, null, handoff: false);
            var (data, recordId) = outcome == "withdraw" && task.Kind == "rework"
                ? ([], null)
                : await SaveTaskForm(run, inst, task, input.Data ?? [], who, inquiries, ct);
            await run.CompleteTask(inst, task, acting.UserId, acting.OnBehalfOf, outcome, data, input.Comment, recordId);
            if (task.Kind == "rework") await run.FinishRework(inst, task, outcome);
            await audit.Write(who, "process.task_completed", "task", taskId.ToString(),
                new { outcome, onBehalfOf = acting.OnBehalfOf, instance = inst.Row.Number, step = task.Name }, inst.Process.WorkspaceId, run.Tx, ct);
            return true;
        }
    }

    internal static void EnsureWorkable(InstanceState inst, TaskRow task)
    {
        if (inst.Row.Status == "suspended") throw ApiException.Conflict("این پرونده معلق است؛ پس از ازسرگیری می‌توانید ادامه دهید.", "suspended");
        if (inst.Row.Ended) throw ApiException.Conflict("این پرونده بسته شده است.", "closed");
        if (task.Status == "waiting") throw ApiException.Conflict("این کار در انتظار اطلاعات است؛ ابتدا درخواست اطلاعات را ببندید.", "waiting");
        if (task.Status != "open") throw ApiException.Conflict("این کار قبلاً انجام یا لغو شده است.", "done");
    }

    public const string MakerCheckerMessage = "طبق اصل چهار چشم، آغازگر پرونده یا انجام‌دهندهٔ مرحلهٔ انحصاری نمی‌تواند این مرحله را تأیید کند یا آن را به دیگری بسپارد.";

    internal static ApiException MakerCheckerError() => new(403, "maker_checker", MakerCheckerMessage);

    /// <summary>Maker-checker: the initiator and performers of exclusive steps (and anyone acting for them) may not hold an approval step.</summary>
    internal async Task<bool> MakerCheckerExcludes(EngineRun run, InstanceState inst, TaskRow task, Acting acting, CancellationToken ct)
    {
        if (!task.Approval || !(await settings.Get<SecuritySettings>(ct)).MakerChecker) return false;
        var excluded = await run.ExcludedUsers(inst);
        return excluded.Contains(acting.UserId) || acting.OnBehalfOf is { } b && excluded.Contains(b);
    }

    /// <summary>Maker-checker: the initiator and performers of exclusive steps may not complete, claim or route an approval step.</summary>
    internal async Task DemandMakerChecker(EngineRun run, InstanceState inst, TaskRow task, Acting acting, CancellationToken ct)
    {
        if (await MakerCheckerExcludes(run, inst, task, acting, ct)) throw MakerCheckerError();
    }

    internal async Task<bool> MakerCheckerBlocks(EngineRun run, InstanceState inst, TaskRow task, Guid user, CancellationToken ct) =>
        task.Approval && (await settings.Get<SecuritySettings>(ct)).MakerChecker && (await run.ExcludedUsers(inst)).Contains(user);

    /// <summary>Field states of a step: explicit ones, the step's default for the others.</summary>
    public static Dictionary<string, string>? EffectiveStates(JsonObject? states, string? defaultState, IReadOnlyList<FormField>? fields)
    {
        var result = new Dictionary<string, string>();
        if (states is not null) foreach (var (k, v) in states) if (v.S() is { } s) result[k] = s;
        if (defaultState is not null && fields is not null)
            foreach (var f in fields) result.TryAdd(f.Key, defaultState);
        return result.Count == 0 ? null : result;
    }

    /// <summary>
    /// What a person's form data may change in this step: read-only and hidden fields are dropped, and fields of type
    /// hidden only pass when the step makes them editable — the engine saves with SkipPermissionCheck, which the forms
    /// module treats as trusted (it would accept a hidden field from the engine, not from a person).
    /// </summary>
    public static JsonObject Writable(JsonObject data, IReadOnlyList<FormField> fields, IReadOnlyDictionary<string, string>? states)
    {
        var hiddenType = fields.Where(f => f.Type == "hidden").Select(f => f.Key).ToHashSet(StringComparer.Ordinal);
        var result = new JsonObject();
        foreach (var (k, v) in data)
        {
            var st = states?.GetValueOrDefault(k);
            if (st is "readonly" or "hidden") continue;
            if (hiddenType.Contains(k) && st is not ("editable" or "required")) continue;
            result[k] = v?.DeepClone();
        }
        return result;
    }

    /// <summary>
    /// The task page shows a person the form data through <see cref="IFormRecords.ForReader"/> (masked without
    /// ViewSensitive); what comes back unchanged from that view is the real value, never the mask — also for a new record
    /// prefilled from the case variables, where the forms module has no stored value to recognise a mask against.
    /// </summary>
    private static async Task<JsonObject> Unmasked(IFormRecords forms, UserContext who, FormDefinition def, Guid? recordId, InstanceState inst,
        IReadOnlyList<FormField> fields, JsonObject data, CancellationToken ct)
    {
        if (who.IsSystem || data.Count == 0) return data;
        var source = recordId is { } rid ? await forms.GetRecordData(rid, ct) : null;
        if (source is null)
        {
            source = [];
            foreach (var (k, v) in inst.Vars)
                if (fields.Any(f => f.Key == k)) source[k] = v?.DeepClone();
        }
        var shown = await forms.ForReader(who, def.Id, def.Version, recordId, source, ct);
        var result = (JsonObject)data.DeepClone();
        foreach (var (k, v) in data)
            if (source.TryGetPropertyValue(k, out var real) && shown.TryGetPropertyValue(k, out var masked)
                && !JsonNode.DeepEquals(masked, real) && JsonNode.DeepEquals(v, masked))
                result[k] = real?.DeepClone();
        return result;
    }

    /// <summary>Field states for an API response (a JsonObject keeps field keys exactly as written).</summary>
    public static JsonObject? StatesJson(IReadOnlyDictionary<string, string>? states) =>
        states is null ? null : new JsonObject(states.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value)));

    /// <summary>Without the forms module: required states are checked and read-only/hidden fields dropped.</summary>
    private static JsonObject Filter(JsonObject data, JsonObject? states, string? defaultState, out Dictionary<string, string[]> errors)
    {
        errors = [];
        var result = new JsonObject();
        foreach (var (k, v) in data)
        {
            var st = states?[k].S() ?? defaultState;
            if (st is "readonly" or "hidden") continue;
            result[k] = v?.DeepClone();
        }
        if (states is not null)
            foreach (var (k, v) in states)
                if (v.S() == "required" && ConditionEvaluator.IsBlank(result[k])) errors[k] = [$"«{k}» لازم است."];
        return result;
    }

    private async Task<(JsonObject Data, Guid? RecordId)> SaveTaskForm(EngineRun run, InstanceState inst, TaskRow task, JsonObject data, UserContext who,
        FormInquiryRun inquiries, CancellationToken ct)
    {
        if (task.FormKey is null) return ([], null);
        // the case record only for a step of its form, else the step's own (RecordOf)
        var (mode, target) = RecordOf(task, inst.Row);
        var defaultState = task.Config?["defaultFieldState"].S();
        if (Forms is { } forms && task.FormId is { } formId)
        {
            var def = await forms.GetForm(formId, task.FormVersion, ct) ?? throw ApiException.BadRequest("فرم این کار پیدا نشد.");
            var fields = forms.Fields(def.Schema);
            var states = EffectiveStates(task.FieldStates, defaultState, fields);
            data = await Unmasked(forms, who, def, target, inst, fields, data, ct);
            // the case's record made at a step takes the case's number — offered once: a case already started keeps its own,
            // and its record takes the form's number when the form has a record with the case's
            Func<long?, Task<string?>>? caseNumber = null;
            if (mode == "case" && inst.Row.RecordId is null)
            {
                var offer = inst.Row.Number;
                caseNumber = past => Task.FromResult(past is null ? offer : null);
            }
            var saved = await forms.Save(run.Tx, who, formId, def.Version, target, Writable(data, fields, states),
                new RecordSaveOptions(states, "submitted", inst.Row.Id, SkipPermissionCheck: true, Inquiries: inquiries, CaseNumber: caseNumber), ct);
            if (mode == "case" && inst.Row.RecordId is null)
            {
                inst.Row.RecordId = saved.RecordId;
                inst.Row.CaseFormKey ??= task.FormKey;
                inst.Dirty = true;
            }
            return (saved.Data, saved.RecordId);
        }
        var filtered = Filter(data, task.FieldStates, defaultState, out var errors);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        if (mode == "case") inst.Row.CaseFormKey ??= task.FormKey;
        return (filtered, null);
    }

    // ====================================================================================== messages & signals
    public sealed record MessageResult(string Status, Guid? InstanceId);

    /// <summary>Delivers a message to one waiting subscription (by name and correlation key) or starts a process with a matching message start event.
    /// A case an open step of which is about the person is not theirs to deliver to (<see cref="AboutThem(UserContext, InstanceRow, CancellationToken)"/>):
    /// when such a case was all that waited for the message, they are refused with why (<see cref="SubjectRefused"/>) and no process starts with it.</summary>
    public async Task<MessageResult> CorrelateMessage(UserContext who, string name, string? correlationKey, JsonObject? vars, string? businessKey, CancellationToken ct)
    {
        var subs = (await db.Query<(Guid Id, Guid InstanceId, Guid TokenId, string NodeId, Guid ProcessId, Guid SecurableId)>("""
            select s.id, s.instance_id, s.token_id, s.node_id, i.process_id, coalesce(i.securable_id, p.securable_id)
            from bpm.subscriptions s join bpm.instances i on i.id = s.instance_id join bpm.processes p on p.id = i.process_id
            where s.kind = 'message' and s.name = @name and s.correlation_key is not distinct from @correlationKey and i.status = 'active'
            order by s.created_at, s.id limit 20
            """, new { name, correlationKey }, ct)).ToList();
        var about = await AboutThem(db, who, subs.Select(s => s.InstanceId).ToList(), ct);
        var aboutThem = false;
        foreach (var s in subs)
        {
            if (!who.IsSystem && !await access.Has(who, s.SecurableId, Perm.ManageInstances, ct)) continue;
            if (about.Contains(s.InstanceId)) { aboutThem = true; continue; }
            var delivered = await InRun(who, s.InstanceId, async run =>
            {
                if (!await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd("select exists(select 1 from bpm.subscriptions where id = @id)", new { id = s.Id }, ct))) return false;
                var inst = await run.Load(s.InstanceId);
                if (inst.Row.Status != "active") return false;
                await run.Deliver(inst, s.TokenId, s.NodeId, vars);
                return true;
            }, ct);
            if (delivered) return new MessageResult("delivered", s.InstanceId);
        }
        // the message was for their own case: it starts nothing else in its place
        if (aboutThem) throw new ApiException(403, SubjectRefused, ManagedByOthers);
        foreach (var (p, nodeId) in await EventStarts("message", name, ct))
        {
            if (!who.IsSystem && !await access.Has(who, p.SecurableId, Perm.StartProcess, ct)) continue;
            // a message a process threw has nobody to refuse: an unreadable case deadline does not lose it
            var r = await Start(who, p, new StartInput(vars, businessKey ?? correlationKey, null, nodeId, Unattended: who.IsSystem), ct);
            return new MessageResult("started", r.InstanceId);
        }
        return new MessageResult("none", null);
    }

    /// <summary>Broadcasts a signal to every waiting subscription and starts processes with a matching signal start event. The
    /// cases an open step of which is about the person do not hear it from them (<see cref="AboutThem(UserContext, InstanceRow, CancellationToken)"/>);
    /// when they were all it would reach, the person is refused with why (<see cref="SubjectRefused"/>).</summary>
    public async Task<int> BroadcastSignal(UserContext who, string name, JsonObject? vars, CancellationToken ct)
    {
        var (count, _, aboutThem) = await Signal(who, name, vars, null, ct);
        if (count == 0 && aboutThem) throw new ApiException(403, SubjectRefused, ManagedByOthers);
        return count;
    }

    /// <summary>
    /// The job of a signal a process threw: each process with a matching signal start starts on its own — its start is
    /// recorded in the job's payload («started») in the start's own transaction, one that cannot start does not keep the
    /// others from starting, and the job's retry (for those that could not) starts no process twice; a delivered
    /// subscription is gone, so no catch event hears the signal twice either.
    /// </summary>
    public async Task<JobOutcome> SignalJob(Guid jobId, JsonObject payload, CancellationToken ct)
    {
        var (n, failed, _) = await Signal(UserContext.System(), payload["name"].S() ?? "", payload["variables"] as JsonObject, (jobId, payload), ct);
        return failed.Count == 0
            ? JobOutcome.Done(new JsonObject { ["delivered"] = n })
            : JobOutcome.Retry($"این فرایندها با سیگنال آغاز نشدند: {string.Join("؛ ", failed)}");
    }

    /// <returns>How many subscriptions heard the signal and processes started with it, the processes that did not start (a
    /// job's), and whether a case the person may manage was passed over because an open step of it is about them.</returns>
    private async Task<(int Count, List<string> Failed, bool AboutThem)> Signal(UserContext who, string name, JsonObject? vars, (Guid Id, JsonObject Payload)? job,
        CancellationToken ct)
    {
        var subs = (await db.Query<(Guid Id, Guid InstanceId, Guid TokenId, string NodeId, Guid SecurableId)>("""
            select s.id, s.instance_id, s.token_id, s.node_id, coalesce(i.securable_id, p.securable_id)
            from bpm.subscriptions s join bpm.instances i on i.id = s.instance_id join bpm.processes p on p.id = i.process_id
            where s.kind = 'signal' and s.name = @name and i.status = 'active' order by s.created_at, s.id limit 5000
            """, new { name }, ct)).ToList();
        var count = 0;
        var about = await AboutThem(db, who, subs.Select(s => s.InstanceId).ToList(), ct);
        var aboutThem = false;
        foreach (var g in subs.GroupBy(s => s.InstanceId))
        {
            if (!who.IsSystem && !await access.Has(who, g.First().SecurableId, Perm.ManageInstances, ct)) continue;
            // a case an open step of which is about the person: its managers are others (ManagedByOthers)
            if (about.Contains(g.Key)) { aboutThem = true; continue; }
            count += await InRun(who, g.Key, async run =>
            {
                var inst = await run.Load(g.Key);
                if (inst.Row.Status != "active") return 0;
                var n = 0;
                foreach (var s in g)
                {
                    if (!await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd("select exists(select 1 from bpm.subscriptions where id = @id)", new { id = s.Id }, ct))) continue;
                    await run.Deliver(inst, s.TokenId, s.NodeId, vars);
                    n++;
                }
                return n;
            }, ct);
        }
        var started = (job?.Payload["started"] as JsonArray ?? []).Select(x => x.G()).OfType<Guid>().ToHashSet();
        var failed = new List<string>();
        foreach (var (p, nodeId) in await EventStarts("signal", name, ct))
        {
            if (!who.IsSystem && !await access.Has(who, p.SecurableId, Perm.StartProcess, ct)) continue;
            if (started.Contains(p.Id)) continue; // an earlier run of the job started it
            Func<EngineRun, Guid, Task>? mark = job is not { } j ? null : (run, _) => run.C.ExecuteAsync(run.Tx.Cmd("""
                update core.jobs set payload = jsonb_set(payload, '{started}', coalesce(payload->'started', '[]'::jsonb) || to_jsonb(@process::text)) where id = @id
                """, new { id = j.Id, process = p.Id.ToString() }, ct));
            // a signal's start is an event's: nobody is there to be refused (StartInput.Unattended)
            try
            {
                await Start(who, p, new StartInput(vars, null, null, nodeId, Unattended: true), ct, mark);
                count++;
            }
            catch (Exception e) when (job is not null && e is not OperationCanceledException)
            {
                log.LogWarning(e, "signal {Name} did not start process {Process}", name, p.Key);
                failed.Add($"«{p.Name}»: {e.Message}");
            }
        }
        return (count, failed, aboutThem);
    }

    /// <summary>Published processes whose current version starts with a message/signal of that name (none of an archived
    /// workspace: those start no case until it is restored).</summary>
    private async Task<List<(ProcessRow Process, string NodeId)>> EventStarts(string kind, string name, CancellationToken ct)
    {
        var field = kind == "message" ? "messageName" : "signalName";
        var rows = await db.Query<ProcessRow>($"""
            select {string.Join(", ", ProcessRow.Columns.Split(", ").Select(c => "p." + c))} from bpm.processes p
            join bpm.process_versions v on v.process_id = p.id and v.version = p.current_version
            join core.workspaces w on w.id = p.workspace_id and w.archived_at is null
            where p.deleted_at is null and p.status = 'published'
              and jsonb_path_exists(v.model, '$.nodes.* ? (@.type == "startEvent" && @.scope == null && @.event.kind == $kind && @.event.{field} == $name)',
                                    jsonb_build_object('kind', @kind::text, 'name', @name::text))
            """, new { kind, name }, ct);
        var result = new List<(ProcessRow, string)>();
        foreach (var p in rows)
        {
            var versionId = await db.Scalar<Guid>("select id from bpm.process_versions where process_id = @id and version = @v", new { id = p.Id, v = p.CurrentVersion }, ct);
            var model = await models.Get(versionId, ct: ct);
            var node = model.InScope(null).FirstOrDefault(n => n.Type == NodeTypes.StartEvent && n.Event?.Kind == kind &&
                (kind == "message" ? n.Event.MessageName : n.Event.SignalName) == name);
            if (node is not null) result.Add((p, node.Id));
        }
        return result;
    }

    // ====================================================================================== jobs
    public async Task FireTimer(Guid timerId, CancellationToken ct)
    {
        var timer = await db.One<TimerRow>("select id, instance_id, token_id, node_id, kind, due_at, cycle, job_id, status from bpm.timers where id = @timerId", new { timerId }, ct);
        if (timer is null || timer.Status != "waiting") return;
        await InRun(UserContext.System(), timer.InstanceId, async run =>
        {
            var row = await run.C.QueryFirstOrDefaultAsync<(string? Status, Guid? JobId)>(run.Tx.Cmd("select status, job_id from bpm.timers where id = @timerId", new { timerId }, ct));
            if (row.Status != "waiting") return false;
            var inst = await run.Load(timer.InstanceId);
            if (inst.Row.Status == "suspended") return false; // queued again when the case resumes
            await run.C.ExecuteAsync(run.Tx.Cmd("update bpm.timers set status = 'fired' where id = @timerId", new { timerId }, ct));
            if (inst.Row.Ended) return false;
            // the moment the timer stands for: when its job was due (a job run late still closes a step at that moment; a
            // resumed case's timer that came due while it was suspended is due at the resume), else when it was planned
            var at = (row.JobId is { } job ? await run.C.ExecuteScalarAsync<DateTime?>(run.Tx.Cmd("select run_at from core.jobs where id = @job", new { job }, ct)) : null)
                ?? timer.DueAt;
            await run.FireTimer(inst, timer.TokenId, timer.NodeId, timer.Kind, timer.Cycle, at);
            return true;
        }, ct);
    }

    public async Task ContinueAsync(Guid instanceId, Guid tokenId, CancellationToken ct) =>
        await InRun(UserContext.System(), instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (inst.Row.Status != "active") return false;
            if (!inst.Tokens.TryGetValue(tokenId, out var t) || !t.Live || t.WaitKind != "async") return false;
            t.Status = "active";
            t.WaitKind = null;
            t.Dirty = true;
            run.Enter(inst, t);
            return true;
        }, ct);

    private readonly record struct ServiceSnapshot(JsonObject Config, Dictionary<string, JsonNode?> Vars, string NodeId, string NodeName, Guid? Initiator, HashSet<string> Sensitive);

    /// <summary>Whether this job is the one that calls the service for the token (jobs queued before the token kept its
    /// job's id call for it as before).</summary>
    private static bool CallsFor(TokenRow t, Guid jobId) => t.Data?[EngineRun.ServiceJobKey].G() is not { } owner || owner == jobId;

    /// <summary>A service task's call: the connector runs outside any transaction, the result is applied under the case lock.</summary>
    public async Task<JobOutcome> RunService(Guid instanceId, Guid tokenId, Guid jobId, int attempt, int maxAttempts, CancellationToken ct)
    {
        // an AI task's call may wait long for the model: registered before the case is read, so whatever leaves the task
        // without it from now on (the case cancelled or suspended, a boundary event, another job) aborts it once committed
        using var call = aiCalls.Begin(jobId, instanceId, tokenId, ct);
        var snap = await db.Tx(async (_, tx) =>
        {
            var run = new EngineRun(this, tx, UserContext.System(), clock.UtcNow, ct);
            var inst = await run.Load(instanceId);
            if (inst.Row.Status != "active" || !inst.Tokens.TryGetValue(tokenId, out var t) || t.WaitKind != "service" || !CallsFor(t, jobId)) return (ServiceSnapshot?)null;
            var node = inst.Model.Node(t.NodeId);
            return new ServiceSnapshot(node.Obj("connector") ?? [], run.VarsFor(inst, t), node.Id, node.DisplayName, inst.Row.InitiatorId, await SensitiveKeys(inst, ct));
        }, ct);
        if (snap is not { } s) return JobOutcome.Done(new JsonObject { ["result"] = "stale" });
        call.NodeId = s.NodeId;
        ConnectorOutcome? outcome = null;
        if (ExternalConnectors.IsExternal(s.Config["type"].S()))
        {
            try
            {
                outcome = await connectors.Execute(new ConnectorCall(s.Config, s.Vars, instanceId, s.NodeId, s.NodeName, s.Initiator, s.Sensitive),
                    s.Config["type"].S() == "ai" ? call.Token : ct);
            }
            catch (OperationCanceledException) when (call.Aborted && !ct.IsCancellationRequested)
            {
                // the case went on without this call: nothing to apply
                return JobOutcome.Done(new JsonObject { ["result"] = "stale" });
            }
        }
        call.Dispose();
        // the service is busy (the AI queue, memory pressure): the case keeps waiting at the task and the job comes back
        // after the pause, without using up an attempt (the failed attempts before it still count)
        if (outcome?.Defer is { } pause) return JobOutcome.Defer(pause);
        var final = await InRun(UserContext.System(), instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (inst.Row.Status != "active" || !inst.Tokens.TryGetValue(tokenId, out var t) || !t.Live || t.WaitKind != "service" || t.NodeId != s.NodeId
                || !CallsFor(t, jobId)) return "stale";
            var node = inst.Model.Node(t.NodeId);
            if (outcome is null)
            {
                try
                {
                    run.Merge(inst, await run.LocalConnector(inst, t, node, s.Config));
                    t.Status = "active";
                    t.Dirty = true;
                    run.Leave(inst, t);
                    return "ok";
                }
                catch (Exception e) when (e is EngineFault or ApiException { Status: < 500 })
                {
                    outcome = ConnectorOutcome.Fail(e.Message);
                }
            }
            if (outcome.Success)
            {
                run.Merge(inst, outcome.Variables);
                t.Status = "active";
                t.Dirty = true;
                run.Leave(inst, t);
                return "ok";
            }
            var boundaries = inst.Model.BoundariesOf(node.Id).Where(b => b.Event?.Kind == EventKinds.Error).ToList();
            if (outcome.ErrorCode is { } code && (!outcome.Technical || boundaries.Any(b => b.Event!.ErrorCode == code)))
            {
                await run.ThrowError(inst, t, code, outcome.ErrorMessage, fromEndEvent: false);
                return "error";
            }
            if (attempt < maxAttempts) return "retry";
            if (boundaries.Any(b => b.Event!.ErrorCode is null))
            {
                await run.ThrowError(inst, t, "SERVICE_FAILED", outcome.ErrorMessage, fromEndEvent: false);
                return "error";
            }
            await run.RaiseIncident(inst, t, outcome.ErrorMessage ?? "فراخوانی سرویس ناموفق بود.", "service");
            return "incident";
        }, ct);
        if (final == "retry") return JobOutcome.Retry(outcome?.ErrorMessage ?? "خطای اتصال", outcome?.RetryAfter);
        return JobOutcome.Done(new JsonObject { ["result"] = final });
    }

    /// <summary>Variables never sent to a model: the «sensitiveVariables» of the processes of the case's call tree and the
    /// fields the forms its data went through mark sensitive in their current version or in any older one
    /// (<see cref="ReadCase"/>: a case's data may have been captured under any of them, or in another case of the tree). Read
    /// on every call, never kept: a newer form version or a change of the process settings applies to the next summary or
    /// AI task at once.</summary>
    public async Task<HashSet<string>> SensitiveKeys(InstanceState inst, CancellationToken ct) =>
        [.. (await ReadCase(UserContext.System(), inst.Row, [], ct)).Sensitive];

    public async Task<JobOutcome> DeliverMessageJob(JsonObject payload, int attempt, CancellationToken ct)
    {
        var name = payload["name"].S() ?? "";
        var r = await CorrelateMessage(UserContext.System(), name, payload["correlationKey"].S(), payload["variables"] as JsonObject, null, ct);
        if (r.Status != "none") return JobOutcome.Done(new JsonObject { ["status"] = r.Status, ["instanceId"] = r.InstanceId?.ToString() });
        // nobody waits yet: the receiver may reach its catch event shortly
        if (attempt < 5) return JobOutcome.Retry($"هیچ فرایندی منتظر پیام «{name}» نیست.", TimeSpan.FromSeconds(30 * attempt));
        log.LogWarning("message {Name} was not delivered: nobody waits for it", name);
        return JobOutcome.Done(new JsonObject { ["status"] = "dropped" });
    }

    // ------------------------------------------------------------------------------------------ SLA, reminders, escalation
    /// <summary>An SLA job: the case's goal or deadline, or one of a task's (<see cref="TaskSla"/>). <paramref name="jobId"/>:
    /// the job's own id, whose due time is the moment it stands for (without it, the job queued under its key).</summary>
    public async Task<JobOutcome> SlaJob(JsonObject payload, CancellationToken ct, Guid? jobId = null)
    {
        var kind = payload["kind"].S() ?? "";
        if (payload["instanceId"].G() is { } instanceId)
        {
            await InRun(UserContext.System(), instanceId, async run =>
            {
                var inst = await run.Load(instanceId);
                if (inst.Row.Status != "active") return false;
                var status = kind == "idue" ? Sla.Breached : Sla.AtRisk;
                if (Sla.Rank(status) > Sla.Rank(inst.Row.SlaStatus)) { inst.Row.SlaStatus = status; inst.Dirty = true; }
                // the case passing its goal or deadline is a level of its own in the case history and the audit log, once
                // (a resumed case plans the job again; a task's breach raises the case's status without being this level),
                // and in turn: the goal is never later than the deadline, whose job records it first when the goal's own job,
                // due at the same moment (both came due while the case was suspended), has not run yet — it may run after
                string[] levels = kind != "idue" ? ["goal"] : inst.Row.WarnAt is null ? ["deadline"] : ["goal", "deadline"];
                foreach (var level in levels)
                    if (!await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd("""
                        select exists(select 1 from bpm.task_actions where instance_id = @instanceId and task_id is null and action = @action)
                        """, new { instanceId, action = "sla_" + level }, ct)))
                        await SlaLevel(run, inst, null, level, ct);
                return true;
            }, ct);
            return JobOutcome.Done();
        }
        var taskId = payload["taskId"].G() ?? Guid.Empty;
        var instance = await db.Scalar<Guid?>("select instance_id from bpm.tasks where id = @taskId", new { taskId }, ct);
        if (instance is null) return JobOutcome.Done();
        await InRun(UserContext.System(), instance.Value, async run =>
        {
            var task = await LoadTask(run.Tx, taskId, ct);
            var inst = await run.Load(task.InstanceId);
            if (task.Status != "open" || inst.Row.Status != "active") return false;
            // an interrupting boundary timer due before this job closed the step at its moment, though its own job may run
            // after this one: what was due after the step closed never happens. One due at this very moment closes the
            // step right after this job's part (SlaBeforeClose does the same when the timer's job runs first).
            var at = await SlaMoment(run, taskId, payload, jobId, ct);
            var closing = await ClosingTimer(run, task, ct);
            if (closing is { } first && first.At < at) return false;
            await TaskSla(run, inst, task, payload, closing is { } same && same.At == at ? same.Boundary : null, ct);
            return true;
        }, ct);
        return JobOutcome.Done();
    }

    /// <summary>
    /// What a task's SLA job does: the goal or the deadline passes, a reminder goes out, an escalation level fires. Each
    /// happens once, whoever comes to it first — its own job, a job tied to it (a level passes its goal or deadline first, a
    /// deadline its goal), the boundary timer that closes the step at or after its moment (<see cref="SlaBeforeClose"/>), or
    /// its job taken again after a worker stopped before marking it done: the goal and the deadline by the task's SLA status,
    /// a reminder and a level by their record in the case history. <paramref name="closedBy"/>: the boundary event that
    /// closes the step at this job's very moment — a reassignment level then only notifies (<see cref="Escalate"/>).
    /// </summary>
    private async Task TaskSla(EngineRun run, InstanceState inst, TaskRow task, JsonObject payload, string? closedBy, CancellationToken ct)
    {
        var kind = payload["kind"].S() ?? "";
        var link = $"/tasks/{task.Id}";
        // the assignee, else the task's whole queue (its groups', units' and roles' members too): a queued task's
        // notices reach the people who may pick it up, not only its candidate users
        async Task Tell(string type, string title)
        {
            foreach (var u in await run.NoticeHolders(task)) await run.Notify(u, type, title, ProcessText.Case(inst.Row.Number), link, inst.Row.Id, task.Id);
        }
        // the goal and the deadline pass once each and in turn, whichever job comes to them first: jobs due at one moment
        // (a goal as late as the deadline, both come due while the task waited, a level tied to them) may run in any
        // order — engine workers take them at once and the case lock lets either in first — so the deadline passes the
        // goal first (it is never later) and a level tied to either passes it first (see "escalate")
        async Task GoalPassed()
        {
            if (task.SlaStatus != Sla.OnTrack) return;
            await SetTaskSla(run, inst, task, Sla.AtRisk, ct);
            await Tell("task.at_risk", $"مهلت «{task.Name}» رو به پایان است");
            await SlaLevel(run, inst, task, "goal", ct);
        }
        async Task DeadlinePassed()
        {
            if (task.SlaStatus == Sla.Breached) return;
            if (task.WarnAt is not null) await GoalPassed();
            await SetTaskSla(run, inst, task, Sla.Breached, ct);
            await Tell("task.overdue", $"مهلت «{task.Name}» گذشت");
            await SlaLevel(run, inst, task, "deadline", ct);
        }
        switch (kind)
        {
            case "warn":
                await GoalPassed();
                break;
            case "due":
                await DeadlinePassed();
                break;
            case "remind":
            {
                var index = payload["index"].I() ?? 0;
                var left = payload["left"].I() ?? 0;
                // once: its record says which reminder of which list it was
                if (await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd("""
                    select exists(select 1 from bpm.task_actions where task_id = @id and action = 'remind' and data @> jsonb_build_object('index', @index, 'left', @left))
                    """, new { id = task.Id, index, left }, ct))) break;
                await Tell("task.reminder", $"یادآوری: {task.Name}");
                if (left > 0 && task.Config?["reminders"] is JsonArray rs && index < rs.Count && rs[index] is JsonObject r && IsoDuration.TryParse(r["repeat"].S(), out var repeat))
                {
                    var cal = await calendar.Snapshot(ct);
                    var business = r["businessTime"] is null || r["businessTime"].B();
                    await Enqueue(run.Tx, "bpm.sla", new { taskId = task.Id, kind = "remind", index, left = left - 1 }, cal.Add(run.Now, repeat, business),
                        $"bpm:sla:{task.Id}:remind{index}:{left - 1}", ct);
                }
                await run.TaskAction(inst.Row.Id, task.Id, "remind", null, null, task.AssigneeId, null, new JsonObject { ["index"] = index, ["left"] = left });
                break;
            }
            case "escalate":
            {
                var index = payload["index"].I() ?? 0;
                // a level tied to the goal or the deadline comes after it, in the case history and the audit log: its
                // own job is due at the same moment (or before) but may run after this one, and then finds it done
                switch (EngineRun.Escalation(task, index) is { } level ? Linter.EscalationOn(level) : null)
                {
                    case "goal" when task.WarnAt is not null:
                        await GoalPassed();
                        break;
                    case "deadline" or "pastDeadline" when task.DueAt is not null:
                        await DeadlinePassed();
                        break;
                }
                await Escalate(run, inst, task, index, Math.Max(1, payload["round"].I() ?? 1), closedBy, ct);
                break;
            }
        }
    }

    /// <summary>
    /// An interrupting boundary timer closes the token's step at its moment (<paramref name="closing"/>: when its job was
    /// due): what the step's deadline planned up to that moment and has not happened yet — its goal, its deadline,
    /// reminders, escalation levels — happens first, in the order it was due, as its own jobs would have done it whichever
    /// job a worker takes first (each then finds its part done, or the step closed). What is due at the very moment of the
    /// close happens too, but a reassignment level then only notifies (a step being closed is handed to nobody); what is
    /// due after it never happens: its job is withdrawn with the step. The jobs whose part ran here are done.
    /// </summary>
    internal async Task SlaBeforeClose(EngineRun run, InstanceState inst, TokenRow token, EngineRun.Closing closing, CancellationToken ct)
    {
        var tasks = (await run.C.QueryAsync<Guid>(run.Tx.Cmd("select id from bpm.tasks where token_id = @id and status = 'open' order by created_at, id",
            new { id = token.Id }, ct))).ToList();
        foreach (var id in tasks)
        {
            var jobs = (await run.C.QueryAsync<(Guid Id, string Payload, DateTime RunAt)>(run.Tx.Cmd("""
                select id, payload::text, run_at from core.jobs
                where kind = 'bpm.sla' and dedupe_key like @p and status in ('queued', 'running') and run_at <= @at
                order by run_at, id
                """, new { p = $"bpm:sla:{id}:%", at = closing.At }, ct))).ToList();
            if (jobs.Count == 0) continue;
            foreach (var job in jobs)
            {
                // read again for each: a level before it may have handed the step over or raised its status
                var task = await LoadTask(run.Tx, id, ct);
                if (task.Status != "open") break;
                if (JsonNode.Parse(job.Payload) is JsonObject payload)
                    await TaskSla(run, inst, task, payload, job.RunAt == closing.At ? closing.Boundary : null, ct);
            }
            // a job a worker holds finds the step closed and does nothing; one still queued is not withdrawn as if its part
            // had not happened
            await run.C.ExecuteAsync(run.Tx.Cmd("""
                update core.jobs set status = 'done', finished_at = now(), result = '{"result":"boundary"}'::jsonb where id = any(@ids) and status = 'queued'
                """, new { ids = jobs.Select(j => j.Id).ToArray() }, ct));
        }
    }

    /// <summary>The interrupting boundary timer still to fire that closes the task's step first — on its activity, on a
    /// sub-process around it or on the activity that called its case — with its moment (when its job is due) and name.</summary>
    private async Task<EngineRun.Closing?> ClosingTimer(EngineRun run, TaskRow task, CancellationToken ct)
    {
        var timers = await run.C.QueryAsync<(Guid VersionId, string NodeId, DateTime At)>(run.Tx.Cmd("""
            with recursive up(id, depth) as (
              select @token::uuid, 0
              union all
              select coalesce(k.parent_id, i.parent_token_id), up.depth + 1
              from up join bpm.tokens k on k.id = up.id join bpm.instances i on i.id = k.instance_id
              where up.depth < 64 and coalesce(k.parent_id, i.parent_token_id) is not null)
            select i.version_id, tm.node_id, j.run_at
            from up join bpm.timers tm on tm.token_id = up.id and tm.kind = 'boundary' and tm.status = 'waiting'
            join core.jobs j on j.id = tm.job_id and j.status in ('queued', 'running')
            join bpm.instances i on i.id = tm.instance_id
            order by j.run_at, j.id
            """, new { token = task.TokenId }, ct));
        foreach (var (versionId, nodeId, at) in timers)
            if ((await models.Get(versionId, run.Tx, ct)).Nodes.GetValueOrDefault(nodeId) is { CancelActivity: true } node)
                return new EngineRun.Closing(at, node.DisplayName);
        return null;
    }

    /// <summary>The moment an SLA job stands for: when it was due (a job run late is still of its moment); without its id
    /// (called directly), the job queued under its key; else now.</summary>
    private static async Task<DateTime> SlaMoment(EngineRun run, Guid taskId, JsonObject payload, Guid? jobId, CancellationToken ct)
    {
        DateTime? at;
        if (jobId is { } id) at = await run.C.ExecuteScalarAsync<DateTime?>(run.Tx.Cmd("select run_at from core.jobs where id = @id", new { id }, ct));
        else
        {
            var index = payload["index"].I() ?? 0;
            var round = payload["round"].I() ?? 1;
            var key = (payload["kind"].S() ?? "") switch
            {
                "remind" => $"remind{index}:{payload["left"].I() ?? 0}",
                "escalate" => round > 1 ? $"esc{index}r{round}" : $"esc{index}",
                var other => other,
            };
            at = await run.C.ExecuteScalarAsync<DateTime?>(run.Tx.Cmd("""
                select run_at from core.jobs where dedupe_key = @key and status in ('queued', 'running') order by run_at, id limit 1
                """, new { key = $"bpm:sla:{taskId}:{key}" }, ct));
        }
        return at ?? run.Now;
    }

    private static async Task SetTaskSla(EngineRun run, InstanceState inst, TaskRow task, string status, CancellationToken ct)
    {
        await run.C.ExecuteAsync(run.Tx.Cmd("update bpm.tasks set sla_status = @status, updated_at = now() where id = @id", new { id = task.Id, status }, ct));
        task.SlaStatus = status;
        if (Sla.Rank(status) > Sla.Rank(inst.Row.SlaStatus)) { inst.Row.SlaStatus = status; inst.Dirty = true; }
    }

    /// <summary>A task (or, without one, the case) passed its goal or its deadline: recorded in the case history and the audit log.</summary>
    private async Task SlaLevel(EngineRun run, InstanceState inst, TaskRow? task, string level, CancellationToken ct)
    {
        var dueAt = task is null ? inst.Row.DueAt : task.DueAt;
        await run.TaskAction(inst.Row.Id, task?.Id, "sla_" + level, null, null, null, null,
            new JsonObject { ["level"] = level, ["dueAt"] = dueAt?.ToString("O"), ["goalAt"] = (task is null ? inst.Row.WarnAt : task.WarnAt)?.ToString("O") });
        await audit.Write(UserContext.System(), task is null ? $"process.instance_{level}_passed" : $"process.task_{level}_passed",
            task is null ? "instance" : "task", (task?.Id ?? inst.Row.Id).ToString(),
            new { instance = inst.Row.Number, step = task?.Name, dueAt }, inst.Process.WorkspaceId, run.Tx, ct);
    }

    /// <summary>
    /// An escalation level fires: it notifies its target, or hands the task to it — the target is an assignment rule like a
    /// task's (a person, a role in a unit, a unit's head, a group, an expression …; by default the manager of whoever holds
    /// the task, or of the initiator; with «queueManager» of a queued one the manager more than half of its people share,
    /// <see cref="QueueManager"/>). The default target passes over a manager the step is about, or whom maker-checker keeps
    /// from an approval step, for the manager above them. A person away is replaced by their deputy; a queue target (several
    /// holders of a role, a group, a unit) is notified as its members (at most ProcessSettings.LivePushLimit) and takes the
    /// task as its shared queue. Each firing is recorded under the level's label in the case history and the audit log, with
    /// whom it reached or why it reached nobody — once a round, whoever comes to it first (<see cref="TaskSla"/>); a level
    /// with «repeat» plans its next round (a later round of a reassignment only notifies, and so does a reassignment at the
    /// moment a boundary timer closes the step: <paramref name="closedBy"/>).
    /// </summary>
    private async Task Escalate(EngineRun run, InstanceState inst, TaskRow task, int index, int round, string? closedBy, CancellationToken ct)
    {
        if (EngineRun.Escalation(task, index) is not { } e) return;
        var level = index + 1;
        if (await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd("""
            select exists(select 1 from bpm.task_actions where task_id = @id and action = 'escalate' and data @> jsonb_build_object('level', @level, 'round', @round))
            """, new { id = task.Id, level, round }, ct))) return;
        var label = e["label"].S() is { } l && !string.IsNullOrWhiteSpace(l) ? l.Trim() : $"سطح {PersianText.ToPersianDigits(level.ToString())}";
        var on = Linter.EscalationOn(e);
        var action = e["action"].S() == "reassign" ? "reassign" : "notify";
        string? problem = null;
        AssignmentResult? target = null;
        // the manager the default level passed over for the manager above them (a person the step is about, or whom
        // maker-checker keeps from it), and the case history's note
        string? passedOver = null, passedNote = null;
        var nobodyAbove = false;
        var to = e["to"] as JsonObject;
        if (to?["rule"].S() is null or "assigneeManager")
        {
            // whose manager: the holder's; of a task still in its queue the initiator's, or with «queueManager» the one more
            // than half of the queue's people share (the initiator's when no manager is)
            var m = task.AssigneeId is { } holder ? await AssignmentResolver.ManagerOf(run.Tx, holder, ct)
                : e["queueManager"].B() && await QueueManager(run, task, ct) is { } shared ? shared
                : inst.Row.InitiatorId is { } init ? await AssignmentResolver.ManagerOf(run.Tx, init, ct) : null;
            if (m is { } first)
            {
                // a manager who is a person the step is about, or whom maker-checker keeps from an approval step (the
                // initiator, whoever did an earlier exclusive step), is passed over for the manager above them, climbing while
                // it is still one of them (as a manager rule with skipSubject climbs, as an approval's assignment climbs past
                // the initiator); a delegation is followed to, through or from none of the people the step is about — never
                // their deputy acting for them on it — nor to a deputy maker-checker keeps from it
                var excluded = task.Approval && (await settings.Get<SecuritySettings>(ct)).MakerChecker ? await run.ExcludedUsers(inst) : [];
                bool Barred(Guid p) => task.Subjects.Contains(p) || excluded.Contains(p);
                Guid? found = first, told = null;
                for (var i = 0; i < 20 && found is { } s && Barred(s); i++)
                {
                    // the first of them maker-checker keeps from the step may still be told of it
                    if (told is null && !task.Subjects.Contains(s)) told = s;
                    found = await AssignmentResolver.ManagerOf(run.Tx, s, ct);
                }
                // nobody above may take it: that first one is only told (a reassignment notifies them, below)
                if ((found is { } free && !Barred(free) ? free : told) is { } above)
                {
                    // nobody acts on the step for someone maker-checker keeps from it: their deputy is not followed, nor a
                    // delegation to a deputy it keeps from it
                    var (deputy, away) = Barred(above) ? (above, (Guid?)null) : await AssignmentResolver.Delegate(run.Tx, above, inst.Process, ct, task.Subjects);
                    if (excluded.Contains(deputy)) (deputy, away) = (above, null);
                    target = AssignmentResult.To(deputy) with { DelegatedFrom = deputy != above ? away : null };
                    if (above != first)
                    {
                        passedOver = await PersonName(run, first, ct);
                        passedNote = task.Subjects.Contains(first)
                            ? $"این مرحله دربارهٔ «{passedOver}» است؛ تشدید به مدیر بالاتر از او رسید."
                            : $"طبق اصل چهار چشم «{passedOver}» نمی‌تواند این مرحله را انجام دهد؛ تشدید به مدیر بالاتر از او رسید.";
                    }
                }
                else
                {
                    // nobody above them: the escalation reaches nobody, and the case's monitors hear of it (an incident below)
                    problem = $"این مرحله دربارهٔ «{await PersonName(run, first, ct)}» است و بالاتر از او مدیری نیست؛ تشدید به کسی نرسید.";
                    nobodyAbove = true;
                }
            }
            else problem = "برای انجام‌دهندهٔ این کار مدیری تعریف نشده است.";
        }
        else
        {
            try
            {
                target = await assignment.Resolve(new AssignmentContext
                {
                    Tx = run.Tx, Instance = inst.Row, Process = inst.Process, Model = inst.Model, Node = inst.Model.Node(task.NodeId), Vars = run.VarsFor(inst, null),
                    Now = run.Now, Subjects = task.Subjects,
                }, to, ct);
            }
            catch (EngineFault f)
            {
                problem = f.Message;
                log.LogWarning("escalation target of task {Task}: {Error}", task.Id, f.Message);
            }
        }
        var targetName = target is null ? null : await Describe(run, target, ct);
        var people = new List<Guid>();
        if (target?.Assignee is { } one) people.Add(one);
        else if (target is { Empty: false } queue)
            people.AddRange(await AssignmentResolver.ExpandUsers(run.Tx, queue.Users, queue.Groups, queue.Units,
                queue.Roles.Select(r => (r?["roleId"].G() ?? Guid.Empty, r?["unitId"].G())).ToList(), (await settings.Get<ProcessSettings>(ct)).LivePushLimit, ct));
        // a step is escalated to no person it is about: neither handed to them nor told to them
        var aboutTarget = target?.Assignee is { } named && task.Subjects.Contains(named);
        people.RemoveAll(task.Subjects.Contains);
        if (aboutTarget) problem = $"این مرحله دربارهٔ «{targetName}» است؛ به او سپرده یا اعلان نشد.";
        await run.C.ExecuteAsync(run.Tx.Cmd("update bpm.tasks set escalation_level = greatest(escalation_level, @level), updated_at = now() where id = @id",
            new { id = task.Id, level }, ct));

        var caseText = ProcessText.Case(inst.Row.Number);
        var link = $"/tasks/{task.Id}";
        var handed = false;
        if (action == "reassign" && target is { Empty: false } && round == 1 && !aboutTarget)
        {
            // a boundary timer closes the step at this very moment: a step being closed is handed to nobody
            if (closedBy is not null) problem = $"این مرحله در همین لحظه با «{closedBy}» بسته شد؛ به «{targetName}» سپرده نشد و فقط اعلان شد.";
            else if (target.Assignee is { } person)
            {
                if (await MakerCheckerBlocks(run, inst, task, person, ct)) problem = $"طبق اصل چهار چشم «{targetName}» نمی‌تواند این مرحله را انجام دهد؛ فقط اعلان شد.";
                // one person, one vote: a committee member's vote is not handed to someone who has another one
                else if (person != task.AssigneeId && await run.CommitteeRefusal(inst, task, person, holding: true) is not null)
                    problem = $"«{targetName}» در این کمیته رأی دیگری دارد؛ رأی این عضو به او سپرده نشد و فقط اعلان شد.";
                else if (person != task.AssigneeId)
                {
                    await run.C.ExecuteAsync(run.Tx.Cmd("""
                        update bpm.tasks set assignee_id = @person, claimed_at = @now, delegated_from = @from, updated_at = now() where id = @id
                        """, new { id = task.Id, person, from = target.DelegatedFrom, now = run.Now }, ct));
                    await run.Participant(inst.Row.Id, person, "assignee");
                    await run.Notify(person, "task.escalated", $"کار تشدیدشده: {task.Name}", $"{caseText} — {label}: این کار به شما سپرده شد.", link, inst.Row.Id, task.Id);
                    handed = true;
                }
            }
            else if (!SameQueue(task, target))
            {
                // the queue takes the task from whoever held it: anyone in it may pick it up
                await run.C.ExecuteAsync(run.Tx.Cmd("""
                    update bpm.tasks set assignee_id = null, claimed_at = null, delegated_from = null, candidate_users = @Users, candidate_groups = @Groups,
                      candidate_units = @Units, candidate_roles = @roles, candidate_role_keys = @RoleKeys, updated_at = now()
                    where id = @id
                    """, new { id = task.Id, target.Users, target.Groups, target.Units, roles = new Jsonb(target.Roles), target.RoleKeys }, ct));
                foreach (var u in people)
                    await run.Notify(u, "task.escalated", $"کار تشدیدشده در صف: {task.Name}", $"{caseText} — {label}: این کار به صف شما آمد.", link, inst.Row.Id, task.Id);
                await run.AffectHolders(await LoadTask(run.Tx, task.Id, ct));
                handed = true;
            }
            if (handed && task.AssigneeId is { } old && old != target.Assignee) run.Affect(old, inst.Row.Id, task.Id);
        }
        if (!handed)
        {
            // a notice links to the task: whoever an escalation tells may open it and its case (they become participants, as
            // the people a CC reaches do) — a notice never points at something its reader cannot see
            await run.Participants(inst.Row.Id, people, "escalation");
            var why = on == "goal" ? "از زمان هدف گذشته است" : on is "deadline" or "pastDeadline" ? "از مهلت گذشته است" : "هنوز انجام نشده است";
            foreach (var u in people)
                await run.Notify(u, "task.escalated", $"تشدید: {task.Name}", $"{caseText} — {label}: {why}.", link, inst.Row.Id, task.Id);
        }
        var effective = handed ? "reassign" : "notify";
        await run.TaskAction(inst.Row.Id, task.Id, "escalate", null, null, target?.Assignee, problem ?? passedNote, new JsonObject
        {
            ["level"] = level, ["label"] = label, ["on"] = on, ["round"] = round, ["action"] = effective, ["targetName"] = targetName, ["reached"] = people.Count,
            ["passedOver"] = passedOver,
        });
        await audit.Write(UserContext.System(), "process.task_escalated", "task", task.Id.ToString(),
            new { instance = inst.Row.Number, step = task.Name, level, label, on, round, action = effective, to = targetName, reached = people.Count, problem, passedOver },
            inst.Process.WorkspaceId, run.Tx, ct);
        // an escalation that has nobody left to reach above the person the step is about is a problem of the org chart the
        // case's monitors must see: an incident of the case at the step (one while it is unresolved), which they hear of
        if (nobodyAbove) await run.RaiseCaseIncident(inst, task.NodeId, problem!, "assignment", new JsonObject { ["phase"] = "escalation", ["taskId"] = task.Id.ToString() });

        // a repeating level (every day past the deadline …) plans its next round
        var times = Math.Clamp(e["times"].I() ?? 1, 1, 100);
        if (round < times && IsoDuration.TryParse(e["repeat"].S(), out var repeat) && !repeat.IsZero)
        {
            var cal = await calendar.Snapshot(ct);
            await Enqueue(run.Tx, "bpm.sla", new { taskId = task.Id, kind = "escalate", index, round = round + 1 },
                cal.Add(run.Now, repeat, EngineRun.BusinessTime(task, "escalations", index)), $"bpm:sla:{task.Id}:esc{index}r{round + 1}", ct);
        }
    }

    /// <summary>
    /// The manager a level with «queueManager» reaches while a task is still in its queue: the one more than half of the
    /// queue's active people share — the people the task waits for, not whoever started the case, whose manager has nothing
    /// to do with their being late. The whole queue counts (its candidate users and every member of its groups, units and
    /// roles; not the people maker-checker keeps from it nor those it is about), each person's manager found as
    /// <see cref="AssignmentResolver.ManagerOf"/> finds it — their active direct manager, else the active head of their unit
    /// or of the nearest unit above it that is someone else — in one statement besides the queue's own, so neither its size
    /// nor the order its people are read in changes the answer. Null when no manager has a majority.
    /// </summary>
    private async Task<Guid?> QueueManager(EngineRun run, TaskRow task, CancellationToken ct)
    {
        var roles = (task.CandidateRoles ?? []).Select(r => (r?["roleId"].G() ?? Guid.Empty, r?["unitId"].G())).ToList();
        var queue = await AssignmentResolver.ExpandUsers(run.Tx, task.CandidateUsers, task.CandidateGroups, task.CandidateUnits, roles, int.MaxValue, ct);
        var people = queue.Except(task.ExcludedUsers).Except(task.Subjects).ToArray();
        if (people.Length == 0) return null;
        return await run.C.ExecuteScalarAsync<Guid?>(run.Tx.Cmd("""
            with recursive people as (
              select u.id, u.org_unit_id,
                     case when m.status = 'active' and m.deleted_at is null and u.manager_id <> u.id then u.manager_id end as direct
              from iam.users u left join iam.users m on m.id = u.manager_id
              where u.id = any(@people) and u.status = 'active' and u.deleted_at is null),
            climb(person, unit, depth, manager) as (
              select p.id, p.org_unit_id, 0, null::uuid from people p where p.direct is null and p.org_unit_id is not null
              union all
              select c.person, ou.parent_id, c.depth + 1,
                     case when m.status = 'active' and m.deleted_at is null and ou.manager_id <> c.person then ou.manager_id end
              from climb c join iam.org_units ou on ou.id = c.unit left join iam.users m on m.id = ou.manager_id
              where c.manager is null and c.depth < 20),
            found as (select person, manager from climb where manager is not null),
            managers as (select coalesce(p.direct, f.manager) as manager from people p left join found f on f.person = p.id)
            select manager from managers where manager is not null
            group by manager having count(*) * 2 > (select count(*) from people)
            """, new { people }, ct));
    }

    /// <summary>A person's name whatever their status (the person a clearance is about may have left).</summary>
    private static async Task<string> PersonName(EngineRun run, Guid id, CancellationToken ct) =>
        await run.C.ExecuteScalarAsync<string?>(run.Tx.Cmd("select display_name from iam.users where id = @id", new { id }, ct)) ?? id.ToString();

    /// <summary>Whether the task already sits in exactly this queue (nobody holds it and its candidates are the target's).</summary>
    private static bool SameQueue(TaskRow task, AssignmentResult target) =>
        task.AssigneeId is null && task.CandidateUsers.ToHashSet().SetEquals(target.Users) && task.CandidateGroups.ToHashSet().SetEquals(target.Groups)
        && task.CandidateUnits.ToHashSet().SetEquals(target.Units) && task.CandidateRoleKeys.ToHashSet().SetEquals(target.RoleKeys);

    /// <summary>Whom an escalation reached, as people read it: a person's name, or the queue's groups, units and roles.</summary>
    private static async Task<string?> Describe(EngineRun run, AssignmentResult target, CancellationToken ct)
    {
        if (target.Assignee is { } a)
            return await run.C.ExecuteScalarAsync<string?>(run.Tx.Cmd("select display_name from iam.users where id = @a", new { a }, ct));
        var names = (await run.C.QueryAsync<string>(run.Tx.Cmd("""
            select display_name from iam.users where id = any(@users)
            union all select name from iam.groups where id = any(@groups)
            union all select name from iam.org_units where id = any(@units)
            """, new { users = target.Users, groups = target.Groups, units = target.Units }, ct))).ToList();
        foreach (var r in target.Roles.OfType<JsonObject>())
            if (r["roleId"].G() is { } role && await run.C.ExecuteScalarAsync<string?>(run.Tx.Cmd("""
                select ro.name || coalesce(' (' || u.name || ')', '') from iam.roles ro left join iam.org_units u on u.id = @unit where ro.id = @role
                """, new { role, unit = r["unitId"].G() }, ct)) is { } n)
                names.Add(n);
        return names.Count == 0 ? null : string.Join("، ", names.Take(8)) + (names.Count > 8 ? "، …" : "");
    }

    // ------------------------------------------------------------------------------------------ timer start events
    /// <summary>Schedules the timer start events of a newly published version (older versions' schedules are withdrawn).</summary>
    public async Task ScheduleTimerStarts(NpgsqlTransaction tx, ProcessRow p, Guid versionId, ProcessModel model, CancellationToken ct)
    {
        await CancelJobs(tx, $"bpm:tstart:{p.Id}:%", ct);
        var cal = await calendar.Snapshot(ct);
        foreach (var n in model.InScope(null).Where(n => n.Type == NodeTypes.StartEvent && n.Event?.Kind == EventKinds.Timer && n.Event.Timer is not null))
        {
            var (due, remaining) = FirstStart(n.Event!.Timer!, clock.UtcNow, cal);
            if (due is null) continue;
            await Enqueue(tx, "bpm.timer.start", new { processId = p.Id, versionId, nodeId = n.Id, cycle = remaining }, due.Value, $"bpm:tstart:{p.Id}:{n.Id}:{due.Value.Ticks}", ct);
        }
    }

    private static (DateTime? Due, string? Remaining) FirstStart(TimerDef def, DateTime now, CalendarSnapshot cal)
    {
        switch (def.Type)
        {
            case "date":
                return TimerSpec.TryParseDate(def.Value, out var at) && at > now ? (at, null) : (null, null);
            case "duration":
                return IsoDuration.TryParse(def.Value, out var d) ? (cal.Add(now, d, def.BusinessTime), null) : (null, null);
            case "cycle":
                if (!CycleSpec.TryParse(def.Value, out var c) || c!.Repeats == 0) return (null, null);
                return (c.Start is { } s && s > now ? s : cal.Add(now, c.Interval, def.BusinessTime), c.Next());
            case "cron":
                return JalaliCron.TryParse(def.Value, out var cron, out _) ? (cron!.Next(now), "cron:" + def.Value) : (null, null);
            default:
                return (null, null);
        }
    }

    private sealed class OccurrenceStarted : Exception;

    /// <summary>
    /// One occurrence of a timer start event: its case, the job's record of that case and the next occurrence commit in one
    /// transaction. A job runs at least once — a run after that commit (a lost finish, a restart) starts nothing again.
    /// </summary>
    public async Task<JobOutcome> TimerStartJob(Guid jobId, JsonObject payload, CancellationToken ct)
    {
        if (payload["instanceId"].G() is { } started) return JobOutcome.Done(new JsonObject { ["instanceId"] = started.ToString(), ["result"] = "already started" });
        if (payload.ContainsKey("skipped")) return JobOutcome.Done(new JsonObject { ["result"] = "workspace archived" });
        var processId = payload["processId"].G() ?? Guid.Empty;
        var versionId = payload["versionId"].G() ?? Guid.Empty;
        var nodeId = payload["nodeId"].S() ?? "";
        var p = await db.One<ProcessRow>($"select {ProcessRow.Columns} from bpm.processes where id = @processId", new { processId }, ct);
        if (p is null || p.DeletedAt is not null || p.Status != "published") return JobOutcome.Done(new JsonObject { ["result"] = "process gone" });
        var current = await db.Scalar<Guid?>("select id from bpm.process_versions where process_id = @processId and version = @v", new { processId, v = p.CurrentVersion }, ct);
        if (current != versionId) return JobOutcome.Done(new JsonObject { ["result"] = "superseded" });
        var cycle = payload["cycle"].S();
        if (await SkippedWhileArchived(jobId, p, versionId, nodeId, cycle, ct)) return JobOutcome.Done(new JsonObject { ["result"] = "workspace archived" });
        try
        {
            var r = await Start(UserContext.System(), p, new StartInput([], null, null, nodeId, Unattended: true), ct, async (run, instanceId) =>
            {
                var marked = await run.C.ExecuteAsync(run.Tx.Cmd("""
                    update core.jobs set payload = payload || jsonb_build_object('instanceId', @instanceId::text)
                    where id = @jobId and not jsonb_exists(payload, 'instanceId') and not jsonb_exists(payload, 'skipped')
                    """, new { jobId, instanceId }, ct));
                // another run of this job committed its case meanwhile, or passed the occurrence while the workspace was archived
                if (marked == 0) throw new OccurrenceStarted();
                if (cycle is not null) await QueueNextStart(run.Tx, processId, versionId, nodeId, cycle, run.Now, ct);
            });
            return JobOutcome.Done(new JsonObject { ["instanceId"] = r.InstanceId.ToString() });
        }
        catch (OccurrenceStarted) { return JobOutcome.Done(new JsonObject { ["result"] = "already started" }); }
    }

    /// <summary>
    /// An occurrence of a timer start event whose process's workspace is archived starts no case, and the schedule goes on:
    /// the next occurrence is queued, so the timer starts cases again once the workspace is restored. The job's mark
    /// (<c>skipped</c>) commits with that next occurrence: a run after it queues nothing again. False when the workspace is
    /// not archived (the start then asks again inside its own transaction).
    /// </summary>
    private async Task<bool> SkippedWhileArchived(Guid jobId, ProcessRow p, Guid versionId, string nodeId, string? cycle, CancellationToken ct)
    {
        if (await WorkspaceGuard.ArchivedName(db, p.WorkspaceId, ct) is null) return false;
        var skipped = false;
        await db.Tx(async (c, tx) =>
        {
            if (await WorkspaceGuard.Archived(tx, [p.WorkspaceId], ct) is null) return;     // restored meanwhile: the case starts
            skipped = true;
            var marked = await c.ExecuteAsync(tx.Cmd("""
                update core.jobs set payload = payload || jsonb_build_object('skipped', true)
                where id = @jobId and not jsonb_exists(payload, 'skipped') and not jsonb_exists(payload, 'instanceId')
                """, new { jobId }, ct));
            if (marked > 0 && cycle is not null) await QueueNextStart(tx, p.Id, versionId, nodeId, cycle, clock.UtcNow, ct);
        }, ct);
        return skipped;
    }

    /// <summary>Queues the next occurrence of a repeating timer start (the rest of its cycle, or its cron) after <paramref name="now"/>.</summary>
    private async Task QueueNextStart(NpgsqlTransaction tx, Guid processId, Guid versionId, string nodeId, string cycle, DateTime now, CancellationToken ct)
    {
        var cal = await calendar.Snapshot(ct);
        var model = await models.Get(versionId, tx, ct);
        var def = model.Node(nodeId).Event!.Timer!;
        var (due, remaining) = cycle.StartsWith("cron:", StringComparison.Ordinal)
            ? FirstStart(new TimerDef { Type = "cron", Value = cycle[5..] }, now, cal)
            : FirstStart(new TimerDef { Type = "cycle", Value = cycle, BusinessTime = def.BusinessTime }, now, cal);
        if (due is not null)
            await Enqueue(tx, "bpm.timer.start", new { processId, versionId, nodeId, cycle = remaining }, due.Value, $"bpm:tstart:{processId}:{nodeId}:{due.Value.Ticks}", ct);
    }
}
