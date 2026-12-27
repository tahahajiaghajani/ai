using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

public sealed partial class EngineRun
{
    public static JsonArray DefaultOutcomes(bool approval) => approval
        ?
        [
            new JsonObject { ["key"] = "approve", ["label"] = "تأیید", ["type"] = "positive" },
            new JsonObject { ["key"] = "reject", ["label"] = "رد", ["type"] = "negative", ["requireComment"] = true },
        ]
        : [new JsonObject { ["key"] = "done", ["label"] = "انجام شد", ["type"] = "positive" }];

    /// <summary>People who may not complete approval steps of this case: the initiator and performers of exclusive steps (the whole call tree).</summary>
    public async Task<HashSet<Guid>> ExcludedUsers(InstanceState inst)
    {
        var rows = await C.QueryAsync<Guid?>(Tx.Cmd("""
            select initiator_id from bpm.instances where id = @id
            union
            select x from bpm.tasks t join bpm.instances i on i.id = t.instance_id
              cross join lateral (values (t.completed_by), (t.on_behalf_of)) v(x)
            where i.root_instance_id = @root and t.status = 'completed' and coalesce((t.config->>'exclusive')::boolean, false)
            """, new { id = inst.Row.Id, root = inst.Row.RootInstanceId ?? inst.Row.Id }, Ct));
        return rows.Where(r => r is not null).Select(r => r!.Value).ToHashSet();
    }

    private static string? CaseFormKey(InstanceState inst) =>
        inst.Row.CaseFormKey ?? inst.Model.NoneStarts(null).FirstOrDefault()?.Obj("form")?["key"].S();

    private async Task<(Guid? FormId, int? Version, string? Key, string Mode)> ResolveTaskForm(InstanceState inst, FlowNode node, JsonObject? formCfg)
    {
        var key = formCfg?["key"].S();
        if (key is null) return (null, null, null, "none");
        var caseKey = CaseFormKey(inst);
        var mode = formCfg!["mode"].S() ?? (caseKey is null || caseKey == key ? "case" : "task");
        // the case has a record of another form already: the step keeps a record of its own (ProcessEngine.RecordOf)
        if (mode == "case" && inst.Row.RecordId is not null && inst.Row.CaseFormKey is { } recordKey && recordKey != key) mode = "task";
        var version = formCfg["version"].I();
        Guid? formId = null;
        if (_e.Forms is { } forms)
        {
            var def = await forms.GetFormByKey(key, version, Ct) ?? throw new EngineFault($"فرم «{key}» پیدا نشد یا منتشر نشده است.", "form");
            formId = def.Id;
            version = def.Version;
        }
        return (formId, version, key, mode);
    }

    /// <summary>Creates the task of a user/manual task node and puts the token in the kartable.</summary>
    private async Task CreateUserTask(InstanceState inst, TokenRow t, FlowNode node)
    {
        var approval = node.Bool("approval");
        var makerChecker = (await _e.Settings.Get<SecuritySettings>(Ct)).MakerChecker;
        var excluded = approval && makerChecker ? await ExcludedUsers(inst) : [];
        var vars = VarsFor(inst, t);
        var context = new AssignmentContext
        {
            Tx = Tx, Instance = inst.Row, Process = inst.Process, Model = inst.Model, Node = node, Vars = vars,
            Approval = approval, MakerChecker = makerChecker, Excluded = excluded, Now = Now,
        };
        AssignmentResult assignment;
        // a step the case goes back to goes to whoever did it there and keeps the people its rule says it is about, as the
        // rule's own assignment does — unless it is now about that person: then the rule finds whom it goes to
        var forced = t.D["forceAssignee"].G();
        var forcedSubjects = forced is null ? null : await AssignmentResolver.SubjectsOf(context, node.Obj("assignment"), Ct);
        if (forced is { } person && forcedSubjects?.Contains(person) != true)
            assignment = AssignmentResult.To(person, t.D["forceNote"].S()) with { Subjects = forcedSubjects };
        else assignment = await _e.Assignment.Resolve(context, node.Obj("assignment"), Ct);
        // a committee member's vote never reaches someone who has another vote in the committee
        assignment = await CommitteeRoute(inst, t, node, assignment);
        var (formId, formVersion, formKey, mode) = await ResolveTaskForm(inst, node, node.Obj("form"));
        DateTime? due = null, warn = null;
        if (node.Obj("due") is { } dueCfg) (due, warn) = await DueAndWarn(inst, dueCfg, Now, vars, $"مهلت «{node.DisplayName}»");
        var config = new JsonObject
        {
            ["outcomes"] = node.Arr("outcomes")?.DeepClone() ?? DefaultOutcomes(approval),
            ["actions"] = node.Arr("actions")?.DeepClone(),
            ["approval"] = approval,
            ["exclusive"] = node.Bool("exclusive"),
            ["defaultFieldState"] = node.Str("defaultFieldState"),
            ["formMode"] = mode,
            ["outcomeVariable"] = node.Str("outcomeVariable"),
            ["reminders"] = node.Arr("reminders")?.DeepClone(),
            ["escalations"] = new JsonArray(Linter.Escalations(node).Select(e => (JsonNode?)e.DeepClone()).ToArray()),
            ["note"] = assignment.Note,
            ["businessTime"] = node.Obj("due")?["businessTime"] is null || node.Obj("due")!["businessTime"].B(),
        };
        var name = _e.Render(node.Str("title"), vars) ?? node.DisplayName;
        var description = _e.Render(node.Str("description"), vars);
        var kind = node.Type == NodeTypes.ManualTask ? "manual" : approval ? "approval" : "user";
        var task = new TaskRow
        {
            Id = Uuid7.New(), InstanceId = inst.Row.Id, TokenId = t.Id, ProcessId = inst.Row.ProcessId, NodeId = node.Id, Name = name,
            Description = description, Kind = kind, FormId = formId, FormVersion = formVersion, FormKey = formKey,
            RecordId = mode == "case" ? inst.Row.RecordId : null, AssigneeId = assignment.Assignee, CandidateUsers = assignment.Users,
            CandidateGroups = assignment.Groups, CandidateUnits = assignment.Units, CandidateRoles = assignment.Roles, CandidateRoleKeys = assignment.RoleKeys,
            ExcludedUsers = [.. excluded], Subjects = assignment.Subjects ?? [], Priority = node.Config["priority"].I() ?? inst.Row.Priority, DueAt = due, WarnAt = warn, CreatedAt = Now,
            DelegatedFrom = assignment.DelegatedFrom, FieldStates = node.Obj("fieldStates")?.DeepClone() as JsonObject, Config = config,
            ReturnInfo = t.D["returnInfo"]?.DeepClone() as JsonObject, Approval = approval,
        };
        // the boundaries first: when one cannot be armed (an incident) no task is left open in anyone's kartable
        await Wait(inst, t, "task");
        await InsertTask(task);
        t.D.Remove("forceAssignee");
        t.D.Remove("forceNote");
        t.D.Remove("returnInfo");
        if (t.ActivityId is { } aid) await C.ExecuteAsync(Tx.Cmd("update bpm.activity_log set task_id = @task where id = @aid", new { task = task.Id, aid }, Ct));
        await Announce(inst, task);
        await ScheduleSla(task);
    }

    public async Task InsertTask(TaskRow t)
    {
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.tasks (id, instance_id, token_id, process_id, node_id, name, description, kind, form_id, form_version, form_key, record_id,
              assignee_id, candidate_users, candidate_groups, candidate_units, candidate_roles, candidate_role_keys, excluded_users, subjects, status, priority,
              due_at, warn_at, created_at, claimed_at, delegated_from, field_states, config, return_info, approval, parent_task_id, sla_status, updated_at)
            values (@Id, @InstanceId, @TokenId, @ProcessId, @NodeId, @Name, @Description, @Kind, @FormId, @FormVersion, @FormKey, @RecordId,
              @AssigneeId, @CandidateUsers, @CandidateGroups, @CandidateUnits, @roles, @CandidateRoleKeys, @ExcludedUsers, @Subjects, @Status, @Priority,
              @DueAt, @WarnAt, @CreatedAt, @claimed, @DelegatedFrom, @states, @config, @ret, @Approval, @ParentTaskId, 'on_track', now())
            """, new
        {
            t.Id, t.InstanceId, t.TokenId, t.ProcessId, t.NodeId, t.Name, t.Description, t.Kind, t.FormId, t.FormVersion, t.FormKey, t.RecordId,
            t.AssigneeId, t.CandidateUsers, t.CandidateGroups, t.CandidateUnits, roles = new Jsonb(t.CandidateRoles), t.CandidateRoleKeys, t.ExcludedUsers,
            t.Subjects, t.Status, t.Priority, t.DueAt, t.WarnAt, t.CreatedAt, claimed = t.AssigneeId is null ? (DateTime?)null : t.CreatedAt, t.DelegatedFrom,
            states = new Jsonb(t.FieldStates), config = new Jsonb(t.Config), ret = new Jsonb(t.ReturnInfo), t.Approval, t.ParentTaskId,
        }, Ct));
        CreatedTasks.Add(t.Id);
    }

    /// <summary>Participants, notifications and live refresh for a new task.</summary>
    public async Task Announce(InstanceState inst, TaskRow task)
    {
        var link = $"/tasks/{task.Id}";
        var body = $"{inst.Process.Name} · {ProcessText.Case(inst.Row.Number)}";
        if (task.DelegatedFrom is { } from)
        {
            var fromName = await C.ExecuteScalarAsync<string?>(Tx.Cmd("select display_name from iam.users where id = @from", new { from }, Ct));
            body += $" · به جانشینی از {fromName}";
            await Participant(inst.Row.Id, from, "assignee");
        }
        if (task.AssigneeId is { } a)
        {
            await Participant(inst.Row.Id, a, task.Kind == "info" ? "info" : "assignee");
            await Notify(a, "task.assigned", $"کار جدید: {task.Name}", body, link, inst.Row.Id, task.Id);
        }
        foreach (var u in task.CandidateUsers)
            await Notify(u, "task.available", $"کار جدید در صف: {task.Name}", body, link, inst.Row.Id, task.Id);
        if (task.AssigneeId is null) await AffectHolders(task);
    }

    /// <summary>Everyone whose kartable holds the task: its assignee and the members of its queue (<see cref="QueueMembers"/>).</summary>
    public async Task AffectHolders(TaskRow task)
    {
        if (task.AssigneeId is { } a) Affect(a, task.InstanceId, task.Id);
        foreach (var u in await QueueMembers(task)) Affect(u, task.InstanceId, task.Id);
    }

    /// <summary>The members of the task's queue: its candidate users and the members of its candidate groups (nested and
    /// rule-based ones too), units and roles — at most ProcessSettings.LivePushLimit of each.</summary>
    private async Task<List<Guid>> QueueMembers(TaskRow task)
    {
        var people = new List<Guid>(task.CandidateUsers);
        var roles = (task.CandidateRoles ?? []).Select(r => (r?["roleId"].G() ?? Guid.Empty, r?["unitId"].G())).ToList();
        if (task.CandidateGroups.Length > 0 || task.CandidateUnits.Length > 0 || roles.Count > 0)
        {
            var limit = (await _e.Settings.Get<ProcessSettings>(Ct)).LivePushLimit;
            people.AddRange(await AssignmentResolver.ExpandUsers(Tx, [], task.CandidateGroups, task.CandidateUnits, roles, limit, Ct));
        }
        return [.. people.Distinct()];
    }

    /// <summary>Whom a notice about the task's progress (at risk, overdue, a reminder) is for: its assignee, else everyone
    /// in its queue (a group's, a unit's or a role's task is all of its members', not only its candidate users') but the
    /// people maker-checker keeps from it and the people it is about (<see cref="TaskRow.Subjects"/>).</summary>
    public async Task<List<Guid>> NoticeHolders(TaskRow task) =>
        task.AssigneeId is { } a ? [a] : [.. (await QueueMembers(task)).Except(task.ExcludedUsers).Except(task.Subjects)];

    // ------------------------------------------------------------------------------------------ SLA
    private static bool BusinessTime(TaskRow task) => task.Config?["businessTime"] is null || task.Config["businessTime"].B();

    /// <summary>Whether a reminder/escalation counts working time (its own setting, else the task's).</summary>
    internal static bool BusinessTime(TaskRow task, string list, int index) =>
        task.Config?[list] is JsonArray a && index < a.Count && a[index]?["businessTime"] is { } b ? b.B() : BusinessTime(task);

    /// <summary>Escalation <paramref name="index"/> of a task (null when the task has no such row).</summary>
    internal static JsonObject? Escalation(TaskRow task, int index) =>
        task.Config?["escalations"] is JsonArray a && index >= 0 && index < a.Count ? a[index] as JsonObject : null;

    /// <summary>When an escalation level first fires: a time after the task's start, its goal, its deadline, or a time
    /// past the deadline (nothing for a level tied to a deadline the task does not have).</summary>
    private static DateTime? EscalationAt(TaskRow task, JsonObject e, int index, CalendarSnapshot cal)
    {
        var business = BusinessTime(task, "escalations", index);
        IsoDuration? after = IsoDuration.TryParse(e["after"].S(), out var a) && !a.IsZero ? a : null;
        return Linter.EscalationOn(e) switch
        {
            "start" => after is { } s ? cal.Add(task.CreatedAt, s, business) : null,
            "goal" => task.WarnAt,
            "pastDeadline" when task.DueAt is { } d => after is { } p ? cal.Add(d, p, business) : d,
            "deadline" => task.DueAt,
            _ => null,
        };
    }

    /// <summary>Plans the warning, due, reminder and escalation jobs of a new task. <paramref name="skipFired"/> (a task paused
    /// before pauses parked its jobs) leaves out what already happened.</summary>
    public async Task ScheduleSla(TaskRow task, bool skipFired = false)
    {
        var fired = skipFired
            ? (await C.QueryAsync<string>(Tx.Cmd("select dedupe_key from core.jobs where kind = 'bpm.sla' and status = 'done' and dedupe_key like @p",
                new { p = $"bpm:sla:{task.Id}:%" }, Ct))).ToHashSet()
            : [];
        async Task Plan(object payload, DateTime at, string key)
        {
            if (!fired.Contains(key)) await _e.Enqueue(Tx, "bpm.sla", payload, at, key, Ct);
        }
        if (task.WarnAt is { } w) await Plan(new { taskId = task.Id, kind = "warn" }, w, $"bpm:sla:{task.Id}:warn");
        if (task.DueAt is { } d) await Plan(new { taskId = task.Id, kind = "due" }, d, $"bpm:sla:{task.Id}:due");
        var cal = await _e.Calendar.Snapshot(Ct);
        if (task.Config?["reminders"] is JsonArray reminders)
            for (var i = 0; i < reminders.Count; i++)
                if (reminders[i] is JsonObject r && IsoDuration.TryParse(r["after"].S(), out var after))
                    await Plan(new { taskId = task.Id, kind = "remind", index = i, left = Math.Max(0, (r["times"].I() ?? 1) - 1) },
                        cal.Add(task.CreatedAt, after, BusinessTime(task, "reminders", i)), $"bpm:sla:{task.Id}:remind{i}:{Math.Max(0, (r["times"].I() ?? 1) - 1)}");
        if (task.Config?["escalations"] is JsonArray escalations)
            for (var i = 0; i < escalations.Count; i++)
                if (escalations[i] is JsonObject e && EscalationAt(task, e, i, cal) is { } when)
                    await Plan(new { taskId = task.Id, kind = "escalate", index = i, round = 1 }, when, $"bpm:sla:{task.Id}:esc{i}");
    }

    /// <summary>
    /// Stops a task's SLA (awaiting information, the case suspended): the jobs still to come are withdrawn and kept on the
    /// task (config.slaParked) with their times, so a resume brings back exactly those — nothing that already happened.
    /// </summary>
    internal async Task ParkSla(TaskRow task)
    {
        var parked = (await C.QueryAsync<(string Payload, DateTime RunAt, string Key)>(Tx.Cmd("""
            update core.jobs set status = 'cancelled', finished_at = now() where status = 'queued' and dedupe_key like @p
            returning payload::text, run_at, dedupe_key
            """, new { p = $"bpm:sla:{task.Id}:%" }, Ct))).ToList();
        var list = new JsonArray(parked.Select(j => (JsonNode?)new JsonObject
        {
            ["payload"] = JsonNode.Parse(j.Payload), ["runAt"] = DateTime.SpecifyKind(j.RunAt, DateTimeKind.Utc).ToString("O"), ["key"] = j.Key,
        }).ToArray());
        await C.ExecuteAsync(Tx.Cmd("""
            update bpm.tasks set config = coalesce(config, '{}'::jsonb) || jsonb_build_object('slaParked', coalesce(config->'slaParked', '[]'::jsonb) || @list::jsonb), updated_at = now()
            where id = @id
            """, new { id = task.Id, list = list.ToJsonString() }, Ct));
    }

    /// <summary>
    /// Brings back the jobs a pause parked: warning and due at the task's (possibly moved) times, and so the escalation
    /// levels tied to its goal or deadline; reminders, escalations after a time from the start and later rounds moved by
    /// the paused time (<paramref name="pausedAt"/>: awaiting information stops the clock) or at their own time (a
    /// suspended case: what came due fires now). A task paused before jobs were parked is planned again without what fired.
    /// </summary>
    internal async Task ResumeSla(TaskRow task, DateTime? pausedAt)
    {
        if (task.Config?["slaParked"] is not JsonArray parked)
        {
            await ScheduleSla(task, skipFired: true);
            return;
        }
        await C.ExecuteAsync(Tx.Cmd("update bpm.tasks set config = config - 'slaParked', updated_at = now() where id = @id", new { id = task.Id }, Ct));
        task.Config.Remove("slaParked");
        var cal = await _e.Calendar.Snapshot(Ct);
        var jobs = new List<(JsonObject Payload, string Key, DateTime At, DateTime RunAt)>();
        foreach (var j in parked.OfType<JsonObject>())
        {
            if (j["payload"] is not JsonObject payload || j["key"].S() is not { } key
                || !DateTime.TryParse(j["runAt"].S(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var runAt)) continue;
            var index = payload["index"].I() ?? 0;
            DateTime? at = payload["kind"].S() switch
            {
                "warn" => task.WarnAt,
                "due" => task.DueAt,
                "escalate" when (payload["round"].I() ?? 1) == 1 && Escalation(task, index) is { } e && Linter.EscalationOn(e) != "start" => EscalationAt(task, e, index, cal),
                var kind => pausedAt is { } p ? Shifted(cal, runAt.ToUniversalTime(), p, BusinessTime(task, kind == "remind" ? "reminders" : "escalations", index)) : runAt,
            };
            if (at is { } when) jobs.Add((payload, key, when < Now ? Now : when, runAt.ToUniversalTime()));
        }
        // queued in a defined order, as ScheduleSla queues them (jobs due at the same moment are taken in the order they are
        // queued): the goal, the deadline, reminders and escalation levels at the same moment in turn, then as they were
        // planned and by their place in the step's lists — a case suspended past several of them brings them all back for
        // now (the parked list keeps no order: it comes from an UPDATE … RETURNING)
        static int Turn(JsonObject payload) => payload["kind"].S() switch { "warn" => 0, "due" => 1, "remind" => 2, _ => 3 };
        foreach (var (payload, key, at, _) in jobs.OrderBy(j => j.At).ThenBy(j => Turn(j.Payload)).ThenBy(j => j.RunAt)
                     .ThenBy(j => j.Payload["index"].I() ?? 0).ThenBy(j => j.Key, StringComparer.Ordinal))
            await _e.Enqueue(Tx, "bpm.sla", payload.DeepClone(), at, key, Ct);
    }

    /// <summary>A time planned before a pause, moved by the paused time (working time when the event counts working time).</summary>
    private DateTime Shifted(CalendarSnapshot cal, DateTime at, DateTime pausedAt, bool business)
    {
        var left = business ? cal.Between(pausedAt, at) : at - pausedAt;
        if (left < TimeSpan.Zero) left = TimeSpan.Zero;
        return business ? cal.AddWorking(Now, left) : Now + left;
    }

    private async Task CancelTasksOf(InstanceState inst, TokenRow t, string reason, Closing? closing = null)
    {
        // a boundary timer closes the steps: what their deadlines planned up to its moment happens first
        if (closing is { } c) await _e.SlaBeforeClose(this, inst, t, c, Ct);
        var rows = (await C.QueryAsync<TaskRow>(Tx.Cmd($$"""
            update bpm.tasks set status = 'cancelled', completed_at = @now, updated_at = now(),
              return_info = coalesce(return_info, '{}'::jsonb) || jsonb_build_object('cancelReason', @reason::text)
            where token_id = @id and status in ('open', 'waiting') returning {{TaskRow.Columns}}
            """, new { id = t.Id, now = Now, reason }, Ct))).ToList();
        foreach (var r in rows)
        {
            // a group task leaves the queue of everyone in the group too, not only its holder's kartable
            await AffectHolders(r);
            await ProcessEngine.CancelJobs(Tx, $"bpm:sla:{r.Id}:%", Ct);
        }
        await EndStepIncidents(t.InstanceId, rows);
        if (rows.Count > 0)
            foreach (var info in await C.QueryAsync<(Guid Id, Guid? AssigneeId)>(Tx.Cmd("""
                update bpm.tasks set status = 'cancelled', completed_at = @now, updated_at = now() where parent_task_id = any(@ids) and status in ('open', 'waiting') returning id, assignee_id
                """, new { ids = rows.Select(r => r.Id).ToArray(), now = Now }, Ct)))
                if (info.AssigneeId is { } ai) Affect(ai, t.InstanceId, info.Id);
    }

    // ------------------------------------------------------------------------------------------ completion
    /// <summary>Marks a task done, records its outcome in the variables and moves the token on.</summary>
    public async Task CompleteTask(InstanceState inst, TaskRow task, Guid actor, Guid? onBehalfOf, string outcome, JsonObject data, string? comment, Guid? recordId)
    {
        await C.ExecuteAsync(Tx.Cmd("""
            update bpm.tasks set status = 'completed', completed_at = @now, completed_by = @actor, on_behalf_of = @behalf, outcome = @outcome, comment = @comment,
              data = @data, record_id = coalesce(@recordId, record_id), draft_by = null, assignee_id = coalesce(assignee_id, @actor),
              claimed_at = coalesce(claimed_at, @now), updated_at = now()
            where id = @id
            """, new { id = task.Id, now = Now, actor, behalf = onBehalfOf, outcome, comment, data = new Jsonb(data), recordId }, Ct));
        await ProcessEngine.CancelJobs(Tx, $"bpm:sla:{task.Id}:%", Ct);
        await EndStepIncidents(inst.Row.Id, [task]);
        if (task.Kind is not ("info" or "rework"))
        {
            Merge(inst, data);
            inst.Vars["outcome"] = outcome;
            if (task.Config?["outcomeVariable"].S() is { } ov && JsonVars.IsIdentifier(ov)) inst.Vars[ov] = outcome;
            if (inst.Vars["tasks"] is not JsonObject tasks) inst.Vars["tasks"] = tasks = [];
            tasks[task.NodeId] = new JsonObject
            {
                ["outcome"] = outcome, ["by"] = actor.ToString(), ["onBehalfOf"] = onBehalfOf?.ToString(), ["at"] = Now.ToString("O"), ["comment"] = comment,
            };
            inst.Dirty = true;
        }
        if (!string.IsNullOrWhiteSpace(comment) && task.Kind != "info") await AddComment(inst.Row.Id, task.Id, actor, comment);
        await TaskAction(inst.Row.Id, task.Id, "complete", actor, onBehalfOf, null, comment, new JsonObject { ["outcome"] = outcome });
        await Participant(inst.Row.Id, actor, "performer");
        if (onBehalfOf is { } b) await Participant(inst.Row.Id, b, "performer");
        Affect(actor, inst.Row.Id, task.Id);
        if (task.AssigneeId is { } a) Affect(a, inst.Row.Id, task.Id);
        foreach (var u in task.CandidateUsers) Affect(u, inst.Row.Id, task.Id);
        if (task.TokenId is { } tid && inst.Tokens.TryGetValue(tid, out var token) && token.Live && token.WaitKind == "task")
        {
            token.D["outcome"] = outcome;
            token.D["by"] = actor.ToString();
            // a multi-instance vote keeps who voted for whom and when (results, a committee's minutes)
            if (onBehalfOf is { } behalf) token.D["onBehalfOf"] = behalf.ToString();
            token.D["at"] = Now.ToString("O");
            if (comment is not null) token.D["comment"] = comment;
            token.Status = "active";
            token.Dirty = true;
            Leave(inst, token);
        }
    }

    public async Task AddComment(Guid instanceId, Guid? taskId, Guid author, string body) =>
        await C.ExecuteAsync(Tx.Cmd("insert into bpm.comments (id, instance_id, task_id, author_id, body, created_at) values (@id, @instanceId, @taskId, @author, @body, @now)",
            new { id = Uuid7.New(), instanceId, taskId, author, body = body.Trim(), now = Now }, Ct));

    public async Task TaskAction(Guid instanceId, Guid? taskId, string action, Guid? actor, Guid? onBehalfOf, Guid? target, string? note, JsonObject? data = null)
    {
        await C.ExecuteAsync(Tx.Cmd("""
            insert into bpm.task_actions (id, task_id, instance_id, action, actor_id, on_behalf_of, target_user_id, note, data, created_at)
            values (@id, @taskId, @instanceId, @action, @actor, @onBehalfOf, @target, @note, @data, @now)
            """, new { id = Uuid7.New(), taskId, instanceId, action, actor, onBehalfOf, target, note, data = new Jsonb(data), now = Now }, Ct));
    }

    // ------------------------------------------------------------------------------------------ return («برگشت»)
    /// <summary>The step before a task (@i instance, @created the task's creation, @id the task): node and who did it.</summary>
    public const string PreviousStepSql = """
        select node_id, coalesce(on_behalf_of, completed_by) from bpm.tasks
        where instance_id = @i and status = 'completed' and kind in ('user', 'approval', 'manual') and created_at <= @created and id <> @id
        order by completed_at desc, id desc limit 1
        """;

    /// <summary>Sends the case back to the step before this one (to the person who did it).</summary>
    public async Task ReturnToPrevious(InstanceState inst, TaskRow task, Guid actor, string reason)
    {
        var token = task.TokenId is { } tid && inst.Tokens.TryGetValue(tid, out var tk) && tk.Live ? tk : throw ApiException.Conflict("این کار دیگر فعال نیست.");
        var node = inst.Model.Node(task.NodeId);
        if (!CanGoBack(token, inst.Tokens.Values))
            throw ApiException.Conflict("در مسیرهای موازی یا چندنمونه‌ای برگشت به مرحلهٔ قبل ممکن نیست؛ به آغازگر برگردانید یا ارجاع دهید.");
        var p = await C.QueryFirstOrDefaultAsync<(string NodeId, Guid? By)>(Tx.Cmd(PreviousStepSql, new { i = inst.Row.Id, created = task.CreatedAt, id = task.Id }, Ct));
        if (p.NodeId is null || p.By is null || !inst.Model.Nodes.TryGetValue(p.NodeId, out var prevNode) || prevNode.Scope != node.Scope)
            throw ApiException.BadRequest("مرحلهٔ قبلی برای برگشت پیدا نشد؛ پرونده را به آغازگر برگردانید.");
        // the step done last is not always the one before this: a side path's step, or a later step of a loop's earlier round
        if (!inst.Model.Precedes(p.NodeId, node.Id))
            throw ApiException.Conflict($"«{prevNode.DisplayName}» پیش از این مرحله در مسیر پرونده نیست و برگشت به آن، پرونده را از این مرحله رد می‌کند؛ مرحلهٔ مقصد را از فهرست برگشت انتخاب کنید یا پرونده را به آغازگر برگردانید.");
        if (!inst.Model.CanReturn(p.NodeId, node.Id))
            throw ApiException.Conflict($"«{prevNode.DisplayName}» در شاخه‌ای موازی است که پیش‌تر به هم پیوسته است و برگشت به آن پرونده را متوقف می‌کند؛ پرونده را به آغازگر برگردانید یا ارجاع دهید.");
        await CloseReturned(inst, task, actor, reason, "previous");
        await ClearWaits(token);
        await LogEnd(token, "returned", actor);
        MoveTo(token, p.NodeId, null);
        token.D["forceAssignee"] = p.By.Value.ToString();
        token.D["returnInfo"] = await ReturnInfo(actor, reason, node.DisplayName);
        Enter(inst, token);
    }

    /// <summary>Sends the case to its initiator for correction; resubmitting brings it back to this step.</summary>
    public async Task ReturnToInitiator(InstanceState inst, TaskRow task, Guid actor, string reason)
    {
        var token = task.TokenId is { } tid && inst.Tokens.TryGetValue(tid, out var tk) && tk.Live ? tk : throw ApiException.Conflict("این کار دیگر فعال نیست.");
        var initiator = inst.Row.InitiatorId ?? throw ApiException.BadRequest("این پرونده آغازگر ندارد.");
        if (token.IsMiChild) throw ApiException.Conflict("در مرحله‌های چندنمونه‌ای برگشت به آغازگر ممکن نیست.");
        var node = inst.Model.Node(task.NodeId);
        await CloseReturned(inst, task, actor, reason, "initiator");
        await LogEnd(token, "returned", actor);
        token.ActivityId = null;
        token.WaitKind = "rework";
        token.D["returner"] = actor.ToString();
        token.Dirty = true;
        var caseKey = CaseFormKey(inst);
        var (formId, formVersion, formKey, _) = caseKey is null
            ? ((Guid?)null, (int?)null, (string?)null, "none")
            : await ResolveTaskForm(inst, node, new JsonObject { ["key"] = caseKey, ["mode"] = "case" });
        var (states, defaultState) = caseKey is null ? (null, null) : await InitiatorStates(inst, caseKey);
        var rework = new TaskRow
        {
            Id = Uuid7.New(), InstanceId = inst.Row.Id, TokenId = token.Id, ProcessId = inst.Row.ProcessId, NodeId = node.Id,
            Name = $"اصلاح و ارسال دوباره: {inst.Process.Name}", Description = reason, Kind = "rework", FormId = formId, FormVersion = formVersion,
            FormKey = formKey, RecordId = inst.Row.RecordId, AssigneeId = initiator, CreatedAt = Now, Priority = task.Priority, FieldStates = states,
            Config = new JsonObject
            {
                ["outcomes"] = new JsonArray(
                    new JsonObject { ["key"] = "resubmit", ["label"] = "ارسال دوباره", ["type"] = "positive" },
                    new JsonObject { ["key"] = "withdraw", ["label"] = "انصراف از درخواست", ["type"] = "negative" }),
                ["actions"] = new JsonArray("comment", "attach"),
                ["formMode"] = "case",
                ["defaultFieldState"] = defaultState,
            },
            ReturnInfo = await ReturnInfo(actor, reason, node.DisplayName),
        };
        await InsertTask(rework);
        await Announce(inst, rework);
    }

    /// <summary>
    /// The field states the initiator had where the case record was filled in — the start event with the case form, else
    /// the step that first saved it — so a correction never opens fields later steps decided (limits, grades, opinions).
    /// </summary>
    private async Task<(JsonObject? States, string? Default)> InitiatorStates(InstanceState inst, string caseKey)
    {
        var node = ProcessEngine.InitiatorStart(inst.Model, caseKey);
        if (node is null)
        {
            var nodeId = await C.ExecuteScalarAsync<string?>(Tx.Cmd("""
                select node_id from bpm.tasks where instance_id = @i and form_key = @caseKey and status = 'completed' and kind in ('user', 'approval', 'manual')
                order by completed_at, id limit 1
                """, new { i = inst.Row.Id, caseKey }, Ct));
            node = nodeId is null ? null : inst.Model.Nodes.GetValueOrDefault(nodeId);
        }
        return (node?.Obj("fieldStates")?.DeepClone() as JsonObject, node?.Str("defaultFieldState"));
    }

    /// <summary>The initiator resubmitted or withdrew a returned case.</summary>
    public async Task FinishRework(InstanceState inst, TaskRow rework, string outcome)
    {
        var token = rework.TokenId is { } tid && inst.Tokens.TryGetValue(tid, out var tk) && tk.Live && tk.WaitKind == "rework" ? tk : null;
        if (token is null) return;
        if (outcome == "withdraw")
        {
            // the initiator withdraws the request: the whole case ends, also when the return came from a called process
            // (cancelling only the child would leave the caller waiting at its call activity forever)
            var root = inst.Row.RootInstanceId is { } rid && rid != inst.Row.Id ? await Load(rid) : inst;
            await CancelInstance(root, "انصراف آغازگر");
            return;
        }
        if (token.D["returner"].G() is { } returner)
        {
            token.D["forceAssignee"] = returner.ToString();
            token.D["forceNote"] = "پس از اصلاح آغازگر دوباره ارسال شد.";
        }
        token.D["returnInfo"] = new JsonObject { ["resubmitted"] = true, ["at"] = Now.ToString("O") };
        token.D.Remove("returner");
        token.WaitKind = null;
        token.Status = "active";
        token.Dirty = true;
        Enter(inst, token);
    }

    /// <param name="target">more of where it went, for the case history (the step of a return to an earlier step)</param>
    private async Task CloseReturned(InstanceState inst, TaskRow task, Guid actor, string reason, string to, JsonObject? target = null)
    {
        await C.ExecuteAsync(Tx.Cmd("""
            update bpm.tasks set status = 'returned', completed_at = @now, completed_by = @actor, comment = @reason, updated_at = now(),
              return_info = coalesce(return_info, '{}'::jsonb) || jsonb_build_object('returnedTo', @to::text)
            where id = @id
            """, new { id = task.Id, now = Now, actor, reason, to }, Ct));
        await ProcessEngine.CancelJobs(Tx, $"bpm:sla:{task.Id}:%", Ct);
        await EndStepIncidents(inst.Row.Id, [task]);
        await C.ExecuteAsync(Tx.Cmd("update bpm.tasks set status = 'cancelled', completed_at = @now where parent_task_id = @id and status in ('open', 'waiting')", new { id = task.Id, now = Now }, Ct));
        await AddComment(inst.Row.Id, task.Id, actor, "برگشت: " + reason);
        var data = target ?? [];
        data["to"] = to;
        await TaskAction(inst.Row.Id, task.Id, "return", actor, null, null, reason, data);
        Affect(actor, inst.Row.Id, task.Id);
    }

    private async Task<JsonObject> ReturnInfo(Guid actor, string reason, string fromNode) => new()
    {
        ["by"] = actor.ToString(),
        ["byName"] = await C.ExecuteScalarAsync<string?>(Tx.Cmd("select display_name from iam.users where id = @actor", new { actor }, Ct)),
        ["reason"] = reason,
        ["from"] = fromNode,
        ["at"] = Now.ToString("O"),
    };

    // ------------------------------------------------------------------------------------------ awaiting information («در انتظار اطلاعات»)
    public async Task RequestInfo(InstanceState inst, TaskRow task, Guid actor, Guid from, string question)
    {
        // the clock stops: what is left is kept in the SLA's own time base (working time, or calendar time for a 24/7 SLA)
        var cal = await _e.Calendar.Snapshot(Ct);
        var business = BusinessTime(task);
        long? Left(DateTime at)
        {
            var left = business ? cal.Between(Now, at) : at - Now;
            return (long)Math.Round(Math.Max(0, left.TotalSeconds));
        }
        long? remaining = task.DueAt is { } d ? Left(d) : null;
        long? warnRemaining = task.WarnAt is { } w ? Left(w) : null;
        await C.ExecuteAsync(Tx.Cmd("""
            update bpm.tasks set status = 'waiting', paused_at = @now, sla_remaining_seconds = @remaining, warn_remaining_seconds = @warnRemaining, updated_at = now()
            where id = @id
            """, new { id = task.Id, now = Now, remaining, warnRemaining }, Ct));
        await ParkSla(task);
        var info = new TaskRow
        {
            Id = Uuid7.New(), InstanceId = inst.Row.Id, ProcessId = inst.Row.ProcessId, NodeId = task.NodeId, Name = $"درخواست اطلاعات: {task.Name}",
            Description = question, Kind = "info", AssigneeId = from, CreatedAt = Now, Priority = task.Priority, ParentTaskId = task.Id,
            Config = new JsonObject
            {
                ["outcomes"] = new JsonArray(new JsonObject { ["key"] = "answer", ["label"] = "ارسال پاسخ", ["type"] = "positive", ["requireComment"] = true }),
                ["actions"] = new JsonArray("comment", "attach"),
            },
        };
        await InsertTask(info);
        await Announce(inst, info);
        await TaskAction(inst.Row.Id, task.Id, "request_info", actor, null, from, question);
        Affect(actor, inst.Row.Id, task.Id);
    }

    /// <summary>The information arrived (or the request was withdrawn): the task continues and its SLA resumes.</summary>
    public async Task ResumeAfterInfo(InstanceState inst, TaskRow parent, Guid actor, string? answer, Guid? infoTaskId)
    {
        var cal = await _e.Calendar.Snapshot(Ct);
        var row = await C.QueryFirstAsync<TaskRow>(Tx.Cmd($"select {TaskRow.Columns} from bpm.tasks where id = @id", new { id = parent.Id }, Ct));
        var business = BusinessTime(row);
        DateTime From(long seconds) => business ? cal.AddWorking(Now, TimeSpan.FromSeconds(Math.Max(0, seconds))) : Now + TimeSpan.FromSeconds(Math.Max(0, seconds));
        DateTime? due = row.SlaRemainingSeconds is { } r ? From(r) : row.DueAt;
        DateTime? warn = row.WarnRemainingSeconds is { } wr ? From(wr) : row.WarnAt;
        await C.ExecuteAsync(Tx.Cmd("""
            update bpm.tasks set status = 'open', paused_at = null, sla_remaining_seconds = null, warn_remaining_seconds = null, due_at = @due, warn_at = @warn, updated_at = now()
            where id = @id and status = 'waiting'
            """, new { id = parent.Id, due, warn }, Ct));
        if (infoTaskId is { } iid)
            await C.ExecuteAsync(Tx.Cmd("update bpm.tasks set status = 'cancelled', completed_at = @now where id = @iid and status in ('open', 'waiting')", new { iid, now = Now }, Ct));
        var pausedAt = row.PausedAt ?? Now;
        row.DueAt = due;
        row.WarnAt = warn;
        row.Status = "open";
        await ResumeSla(row, pausedAt);
        if (answer is not null) await AddComment(inst.Row.Id, parent.Id, actor, "پاسخ درخواست اطلاعات: " + answer);
        await TaskAction(inst.Row.Id, parent.Id, answer is null ? "resume" : "answer_info", actor, null, null, answer);
        if (row.AssigneeId is { } a)
            await Notify(a, "task.info", answer is null ? $"ادامهٔ کار: {row.Name}" : $"پاسخ درخواست اطلاعات: {row.Name}", answer, $"/tasks/{row.Id}", inst.Row.Id, row.Id);
    }
}
