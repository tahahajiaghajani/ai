using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Modules.Bpm.Model;
using Raval.Modules.Workspaces;

namespace Raval.Modules.Bpm.Engine;

public sealed record ForwardInput(Guid TargetId, string? TargetType, string? Note);
public sealed record CcInput(Guid[] UserIds, string? Note);
/// <param name="To">"previous" (default), "initiator", or "step" — an earlier completed step of the case's path, <paramref name="NodeId"/>.</param>
public sealed record ReturnInput(string? To, string? Reason, string? NodeId = null);
public sealed record InfoInput(string? From, string? Question);
public sealed record ReassignInput(Guid? UserId, Guid[]? Groups, Guid[]? Units, string? Note);

/// <summary>Kartable actions on a task (claim, forward with a margin note, CC, delegate, return, awaiting information, drafts, comments, files).</summary>
public sealed partial class ProcessEngine
{
    private async Task TaskOp(UserContext who, Guid taskId, Func<EngineRun, InstanceState, TaskRow, Task> op, CancellationToken ct)
    {
        who.Require();
        var instanceId = await InstanceOfTask(taskId, ct);
        Guid? workspace = null;
        await CommitteeAudited(who, taskId, () => workspace, () => InRun(who, instanceId, async run =>
        {
            var task = await LoadTask(run.Tx, taskId, ct);
            var inst = await run.Load(task.InstanceId);
            workspace = inst.Process.WorkspaceId;
            await op(run, inst, task);
            return true;
        }, ct), ct);
    }

    /// <summary>Runs a task action; a second committee vote it refused (<see cref="CommitteeVoteRefused"/>, inside the
    /// transaction it rolled back) is audited after that transaction, outside it — and so is a form workflow's transition
    /// the task's form asked for and the person may not take (<see cref="TransitionRefused"/>, refused by the record's save).</summary>
    private async Task CommitteeAudited(UserContext who, Guid taskId, Func<Guid?> workspace, Func<Task> action, CancellationToken ct)
    {
        try { await action(); }
        catch (ApiException e) when (e.Code == CommitteeVoteRefused)
        {
            await audit.Write(who, "process.committee_vote_refused", "task", taskId.ToString(), new { reason = e.Message }, workspace(), null, ct);
            throw;
        }
        catch (TransitionRefused e)
        {
            await e.Audit(audit, who, ct);
            throw;
        }
    }

    /// <summary>One person, one vote: a committee member's vote is not cast by, nor (<paramref name="handoff"/>) claimed by,
    /// handed to or reassigned to <paramref name="person"/> when they have another vote in the committee
    /// (<see cref="EngineRun.CommitteeRefusal"/>). <paramref name="name"/>: the person's name when they are not the one acting.</summary>
    private static async Task DemandCommitteeSeat(EngineRun run, InstanceState inst, TaskRow task, Guid person, string? name, bool handoff = true)
    {
        if (await run.CommitteeRefusal(inst, task, person, holding: handoff) is not { } refusal) return;
        throw new ApiException(403, CommitteeVoteRefused, name is null ? refusal
            : $"«{name}» در این کمیته رأی دیگری دارد و رأی این عضو به او سپرده نمی‌شود؛ هر نفر یک رأی دارد.");
    }

    /// <summary>The code of the refusal to hand a step to a person it is about (403), and to let them manage its case.</summary>
    public const string SubjectRefused = StepSubject.Code;

    /// <summary>A step is never handed — forwarded, delegated, reassigned — to a person it is about (<see cref="TaskRow.Subjects"/>:
    /// a manager rule with <c>skipSubject</c> found them).</summary>
    internal static void DemandNotSubject(TaskRow task, Guid person, string name)
    {
        if (task.Subjects.Contains(person)) throw new ApiException(403, SubjectRefused, SubjectMessage(name));
    }

    internal static string SubjectMessage(string name) => $"این مرحله دربارهٔ «{name}» است و به خودِ او سپرده نمی‌شود.";

    /// <summary>Why a person an open step of a case is about does not manage that case (<see cref="SubjectRefused"/>).</summary>
    public const string ManagedByOthers = StepSubject.ManagedByOthers;

    /// <summary>
    /// Whether an open step of the case — or of a case of its call tree — is about the person (<see cref="TaskRow.Subjects"/>).
    /// They manage that case no more than they hold the step: as one of its managers they would forward, copy or reassign the
    /// step about them, cancel, suspend, migrate the case, change its variables or its permissions, deliver it a message or a
    /// signal, or change its record outside the steps — so the case's managers are others until the step is done
    /// (<see cref="ManagesCase"/>, <c>ProcessQueries.InstanceRights</c>, <see cref="StepSubject"/>).
    /// </summary>
    public Task<bool> AboutThem(UserContext who, InstanceRow i, CancellationToken ct) => AboutThem(db, who, i, ct);

    /// <inheritdoc cref="AboutThem(UserContext, InstanceRow, CancellationToken)"/>
    internal static async Task<bool> AboutThem(Db db, UserContext who, InstanceRow i, CancellationToken ct) =>
        !who.IsSystem && who.User is { } u && await db.Scalar<bool>(AboutCaseSql, new { root = i.RootInstanceId ?? i.Id, me = u.Id }, ct);

    /// <summary>Whether an open step of the call tree rooted at <c>@root</c> is about <c>@me</c> (<see cref="AboutMe"/>).</summary>
    internal const string AboutCaseSql = $"""
        select exists(select 1 from bpm.tasks t join bpm.instances x on x.id = t.instance_id
                      where (x.root_instance_id = @root or x.id = @root) and {AboutMe})
        """;

    /// <summary>An open step <c>t</c> is about <c>@me</c>: written so the open steps' index of subjects answers it
    /// (<c>tasks_subjects_idx</c>, migration 0254) — <c>@me = any(t.subjects)</c> no index answers.</summary>
    internal const string AboutMe = "t.status in ('open', 'waiting') and t.subjects @> array[@me]::uuid[]";

    /// <summary>The roots of the call trees in which an open step is about <c>@me</c> (read from that person's open steps
    /// through the index of subjects).</summary>
    internal const string RootsAboutMe = $"""
        select distinct coalesce(x.root_instance_id, x.id) as root
        from bpm.tasks t join bpm.instances x on x.id = t.instance_id
        where {AboutMe}
        """;

    /// <summary>The cases among <c>@ids</c> an open step of which — or of a case of their call tree — is about <c>@me</c>.</summary>
    internal const string AboutCasesSql = $"""
        with roots as materialized ({RootsAboutMe})
        select i.id from bpm.instances i join roots r on r.root = coalesce(i.root_instance_id, i.id) where i.id = any(@ids)
        """;

    /// <summary>The cases among <paramref name="instances"/> an open step of which — or of a case of its call tree — is about the
    /// person (<see cref="AboutThem(UserContext, InstanceRow, CancellationToken)"/> for many cases in one read); none for the system.</summary>
    internal static async Task<IReadOnlySet<Guid>> AboutThem(Db db, UserContext who, IReadOnlyCollection<Guid> instances, CancellationToken ct)
    {
        if (who.IsSystem || who.User is not { } u || instances.Count == 0) return new HashSet<Guid>();
        return (await db.Query<Guid>(AboutCasesSql, new { me = u.Id, ids = instances.Distinct().ToArray() }, ct)).ToHashSet();
    }

    /// <summary>ManageInstances on the case, refused (<see cref="SubjectRefused"/>) to a person an open step of it is about
    /// (<see cref="AboutThem"/>).</summary>
    private async Task<bool> ManagesCase(UserContext who, InstanceRow i, ProcessRow p, CancellationToken ct)
    {
        if (!await CanManage(who, i, p, ct)) return false;
        if (await AboutThem(who, i, ct)) throw new ApiException(403, SubjectRefused, ManagedByOthers);
        return true;
    }

    /// <summary>The person holding the task (maker-checker applied: the excluded people of an approval step hold nothing). Acting
    /// on it, they have it open (<see cref="Opened"/>): a forward to them can no longer be recalled.</summary>
    private async Task<Acting> Holder(EngineRun run, UserContext who, TaskRow task, InstanceState inst, CancellationToken ct)
    {
        var acting = await ActingFor(who, task, inst.Process, ct) ?? throw ApiException.Forbidden("این کار در کارتابل شما نیست.");
        await DemandMakerChecker(run, inst, task, acting, ct);
        await Opened(run, acting, task, ct);
        return acting;
    }

    /// <summary>Actions a case manager may take too (forward, CC): the holder (maker-checker applied; they have it open, as in
    /// <see cref="Holder"/>), else a manager of the case (null) — never a person an open step of it is about.</summary>
    private async Task<Acting?> HolderOrManager(EngineRun run, UserContext who, TaskRow task, InstanceState inst, CancellationToken ct)
    {
        var acting = await ActingFor(who, task, inst.Process, ct);
        if (acting is not null && !await MakerCheckerExcludes(run, inst, task, acting, ct))
        {
            await Opened(run, acting, task, ct);
            return acting;
        }
        if (await ManagesCase(who, inst.Row, inst.Process, ct)) return null;
        if (acting is not null) throw MakerCheckerError();
        throw ApiException.Forbidden("این کار در کارتابل شما نیست.");
    }

    /// <summary>ManageInstances on the case (its own ACL, or the process's with row filters).</summary>
    public Task<bool> CanManage(UserContext who, InstanceRow i, ProcessRow p, CancellationToken ct) => RowGrant(who, i, p, Perm.ManageInstances, ct);

    /// <summary>A permission on one case: the case's own ACL when it has unique permissions, otherwise the process's
    /// assignments with their row filters evaluated against the case (fields or variables).</summary>
    public async Task<bool> RowGrant(UserContext who, InstanceRow i, ProcessRow p, Perm perm, CancellationToken ct)
    {
        if (who.IsSystem) return true;
        if (who.User is null) return false;
        if (i.SecurableId is { } sid) return await access.Has(who, sid, perm, ct);
        return Reaches(who, await access.Rows(who, p.SecurableId, perm, ct), i);
    }

    /// <summary>Whether a person's row access on the process (<see cref="AccessService.Rows"/>) reaches one of its cases that
    /// has no permissions of its own: <see cref="RowGrant"/> without reading the access again, for many cases at once.</summary>
    public static bool Reaches(UserContext who, RowAccess rows, InstanceRow i)
    {
        if (!rows.Allowed) return false;
        if (rows.All) return true;
        var ctx = rows.Principals!.Context(who.Ip);
        return rows.Filters.Any(f => Raval.Core.Conditions.ConditionEvaluator.Evaluate(f, name => InstanceField(i, name), ctx));
    }

    public static JsonNode? InstanceField(InstanceRow i, string name) => name switch
    {
        "number" => i.Number,
        "title" => i.Title,
        "status" => i.Status,
        "businessKey" => i.BusinessKey,
        "initiatorId" or "initiator" => i.InitiatorId?.ToString(),
        "orgUnitId" => i.OrgUnitId?.ToString(),
        "startedAt" => i.StartedAt.ToString("O"),
        "endedAt" => i.EndedAt?.ToString("O"),
        "slaStatus" => i.SlaStatus,
        "priority" => i.Priority,
        _ => JsonExt.Path(i.Variables.ToDictionary(kv => kv.Key, kv => kv.Value), name)?.DeepClone(),
    };

    /// <summary>Initiator, assignees, performers, CC, forwarders … or a candidate (or their delegate) of an open task.</summary>
    public async Task<bool> IsParticipant(UserContext who, InstanceRow i, ProcessRow p, CancellationToken ct)
    {
        if (who.User is not { } u) return who.IsSystem;
        if (await db.Scalar<bool>("select exists(select 1 from bpm.participants where instance_id = @id and user_id = @u)", new { id = i.Id, u = u.Id }, ct)) return true;
        var open = await db.Query<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id = @id and status in ('open', 'waiting')", new { id = i.Id }, ct);
        foreach (var t in open) if (await ActingFor(who, t, p, ct) is not null) return true;
        return false;
    }

    /// <summary>Maker-checker preview for the task page (outside an engine transaction).</summary>
    public async Task<bool> MakerCheckerBlocked(TaskRow task, InstanceRow inst, Acting acting, CancellationToken ct)
    {
        var excluded = await MakerCheckerExcluded(task, inst, ct);
        return excluded.Contains(acting.UserId) || acting.OnBehalfOf is { } b && excluded.Contains(b);
    }

    /// <summary>
    /// The task page's reading of <see cref="EngineRun.CommitteeRefusal"/> (outside an engine transaction): why
    /// <paramref name="actor"/> may not cast this committee member's vote — they voted in the committee already, or sit on
    /// it and would vote in another member's place — or null. <paramref name="node"/> is the task's step.
    /// </summary>
    public async Task<string?> CommitteeRefusal(TaskRow task, FlowNode? node, Guid actor, CancellationToken ct)
    {
        if (node?.Obj("committee") is null || task.TokenId is not { } tid || !task.Open) return null;
        var child = await db.One<TokenRow>($"select {TokenRow.Columns} from bpm.tokens where id = @tid", new { tid }, ct);
        if (child is not { IsMiChild: true, ParentId: { } bid }) return null;
        var body = await db.One<TokenRow>($"select {TokenRow.Columns} from bpm.tokens where id = @bid and status in ('active', 'waiting')", new { bid }, ct);
        if (body is null) return null;
        // the people its start found (a vote started before they were kept: the members' ids)
        var people = (body.L["people"] as JsonArray ?? body.L["items"] as JsonArray ?? []).Select(p => p.G()).ToList();
        return Committee.Refusal(body.L, child.Loop?["index"].I() ?? 0, actor, people);
    }

    /// <summary>The people who may not hold this approval step (empty when it is not one or maker-checker is off).</summary>
    public async Task<HashSet<Guid>> MakerCheckerExcluded(TaskRow task, InstanceRow inst, CancellationToken ct)
    {
        if (!task.Approval || !(await settings.Get<Raval.Core.Settings.SecuritySettings>(ct)).MakerChecker) return [];
        return (await db.Query<Guid?>("""
            select initiator_id from bpm.instances where id = @id
            union
            select x from bpm.tasks t join bpm.instances i on i.id = t.instance_id
              cross join lateral (values (t.completed_by), (t.on_behalf_of)) v(x)
            where i.root_instance_id = @root and t.status = 'completed' and coalesce((t.config->>'exclusive')::boolean, false)
            """, new { id = inst.Id, root = inst.RootInstanceId ?? inst.Id }, ct)).Where(x => x is not null).Select(x => x!.Value).ToHashSet();
    }

    private static void Allowed(TaskRow task, string action, string label)
    {
        if (!task.ActionAllowed(action)) throw ApiException.BadRequest($"«{label}» برای این مرحله مجاز نیست.");
    }

    /// <summary>The task's holder and its queue's members (as a new task's announcement, ProcessSettings.LivePushLimit).</summary>
    private static Task AffectCandidates(EngineRun run, TaskRow task, CancellationToken ct) => run.AffectHolders(task);

    private static async Task<string> UserName(EngineRun run, Guid id, CancellationToken ct) =>
        await run.C.ExecuteScalarAsync<string?>(run.Tx.Cmd("select display_name from iam.users where id = @id and status = 'active' and deleted_at is null", new { id }, ct))
        ?? throw ApiException.BadRequest("کاربر انتخاب‌شده فعال نیست.");

    // ------------------------------------------------------------------------------------------ claim / unclaim
    public Task Claim(UserContext who, Guid taskId, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        EnsureWorkable(inst, task);
        var me = who.Require().Id;
        if (task.AssigneeId == me) return;
        if (task.AssigneeId is not null) throw ApiException.Conflict("این کار را همکار دیگری برداشته است.", "claimed");
        var acting = await Holder(run, who, task, inst, ct);
        await DemandCommitteeSeat(run, inst, task, me, null);
        // the claimer has the task open: a forward to their queue can no longer be recalled
        await run.C.ExecuteAsync(run.Tx.Cmd("""
            update bpm.tasks set assignee_id = @me, claimed_at = @now, delegated_from = @behalf, opened_at = coalesce(opened_at, now()), opened_by = coalesce(opened_by, @me),
              updated_at = now()
            where id = @id
            """, new { id = task.Id, me, now = run.Now, behalf = acting.OnBehalfOf }, ct));
        await run.Participant(inst.Row.Id, me, "assignee");
        await run.TaskAction(inst.Row.Id, task.Id, "claim", me, acting.OnBehalfOf, null, null);
        await AffectCandidates(run, task, ct);
        run.Affect(me, inst.Row.Id, task.Id);
    }, ct);

    public Task Unclaim(UserContext who, Guid taskId, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        var me = who.Require().Id;
        if (task.AssigneeId != me) throw ApiException.Conflict("این کار در دست شما نیست.");
        if (!task.HasCandidates) throw ApiException.BadRequest("این کار صف گروهی ندارد؛ برای واگذاری آن را ارجاع دهید.");
        await run.C.ExecuteAsync(run.Tx.Cmd("""
            update bpm.tasks set assignee_id = null, claimed_at = null, delegated_from = null, opened_at = null, opened_by = null, updated_at = now() where id = @id
            """, new { id = task.Id }, ct));
        await run.TaskAction(inst.Row.Id, task.Id, "unclaim", me, null, null, null);
        await AffectCandidates(run, task, ct);
        run.Affect(me, inst.Row.Id, task.Id);
    }, ct);

    // ------------------------------------------------------------------------------------------ forward («ارجاع») with a margin note («هامش»)
    public Task Forward(UserContext who, Guid taskId, ForwardInput input, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        EnsureWorkable(inst, task);
        var me = who.Require().Id;
        var acting = await HolderOrManager(run, who, task, inst, ct);
        if (acting is not null) Allowed(task, "forward", "ارجاع");
        if (task.Kind is "info" or "rework") throw ApiException.BadRequest("این کار قابل ارجاع نیست.");
        var type = input.TargetType ?? "user";
        string targetName;
        // what the forward replaced is kept with it: the forwarder may recall it until the receiver opens the task (Recall)
        var before = HolderState(task);
        switch (type)
        {
            case "user":
            {
                if (input.TargetId == me) throw ApiException.BadRequest("نمی‌توانید کار را به خودتان ارجاع دهید.");
                targetName = await UserName(run, input.TargetId, ct);
                DemandNotSubject(task, input.TargetId, targetName);
                if (await MakerCheckerBlocks(run, inst, task, input.TargetId, ct))
                    throw new ApiException(403, "maker_checker", $"طبق اصل چهار چشم «{targetName}» نمی‌تواند این مرحله را انجام دهد.");
                await DemandCommitteeSeat(run, inst, task, input.TargetId, targetName);
                await run.C.ExecuteAsync(run.Tx.Cmd("""
                    update bpm.tasks set assignee_id = @target, claimed_at = @now, delegated_from = null, opened_at = null, opened_by = null, updated_at = now()
                    where id = @id
                    """, new { id = task.Id, target = input.TargetId, now = run.Now }, ct));
                // a receiver the forward brings into the case leaves it again when it is recalled
                if (await run.Participant(inst.Row.Id, input.TargetId, "assignee")) before["receiverJoined"] = true;
                await run.Notify(input.TargetId, "task.forwarded", $"ارجاع: {task.Name}", string.IsNullOrWhiteSpace(input.Note) ? ProcessText.Case(inst.Row.Number) : input.Note, $"/tasks/{task.Id}", inst.Row.Id, task.Id);
                break;
            }
            case "group":
            case "org_unit":
            {
                var table = type == "group" ? "iam.groups" : "iam.org_units";
                targetName = await run.C.ExecuteScalarAsync<string?>(run.Tx.Cmd($"select name from {table} where id = @id and deleted_at is null", new { id = input.TargetId }, ct))
                    ?? throw ApiException.BadRequest("گیرندهٔ ارجاع پیدا نشد.");
                await run.C.ExecuteAsync(run.Tx.Cmd("""
                    update bpm.tasks set assignee_id = null, claimed_at = null, delegated_from = null, candidate_users = '{}',
                      candidate_groups = @groups, candidate_units = @units, candidate_roles = null, candidate_role_keys = '{}',
                      opened_at = null, opened_by = null, updated_at = now()
                    where id = @id
                    """, new
                {
                    id = task.Id,
                    groups = type == "group" ? new[] { input.TargetId } : [],
                    units = type == "org_unit" ? new[] { input.TargetId } : [],
                }, ct));
                var after = await LoadTask(run.Tx, task.Id, ct);
                await AffectCandidates(run, after, ct);
                break;
            }
            default:
                throw ApiException.BadRequest("نوع گیرندهٔ ارجاع درست نیست.");
        }
        await run.Participant(inst.Row.Id, me, "forwarder");
        await run.TaskAction(inst.Row.Id, task.Id, "forward", me, acting?.OnBehalfOf, type == "user" ? input.TargetId : null, input.Note?.Trim(),
            new JsonObject { ["targetType"] = type, ["targetId"] = input.TargetId.ToString(), ["targetName"] = targetName, ["before"] = before });
        await AffectCandidates(run, task, ct);
        run.Affect(me, inst.Row.Id, task.Id);
        await audit.Write(who, "process.task_forwarded", "task", task.Id.ToString(), new { to = targetName, type, instance = inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
    }, ct);

    // ------------------------------------------------------------------------------------------ CC («رونوشت»)
    public Task Cc(UserContext who, Guid taskId, CcInput input, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        var me = who.Require().Id;
        // a CC makes people participants (case page, files, task forms): only from a task that is still in someone's hands
        if (inst.Row.Ended) throw ApiException.Conflict("این پرونده بسته شده است.", "closed");
        if (!task.Open) throw ApiException.Conflict("این کار انجام یا لغو شده است؛ رونوشت فقط از کارهای باز ممکن است.", "done");
        var acting = await HolderOrManager(run, who, task, inst, ct);
        if (acting is not null) Allowed(task, "cc", "رونوشت");
        var users = input.UserIds.Distinct().Where(u => u != me).ToArray();
        if (users.Length == 0) throw ApiException.BadRequest("گیرندهٔ رونوشت را انتخاب کنید.");
        var active = (await run.C.QueryAsync<Guid>(run.Tx.Cmd("select id from iam.users where id = any(@users) and status = 'active' and deleted_at is null", new { users }, ct))).ToList();
        foreach (var u in active)
        {
            await run.C.ExecuteAsync(run.Tx.Cmd("""
                insert into bpm.task_cc (id, task_id, instance_id, user_id, from_user, note, created_at) values (@id, @task, @inst, @u, @me, @note, @now)
                """, new { id = Uuid7.New(), task = task.Id, inst = inst.Row.Id, u, me, note = input.Note?.Trim(), now = run.Now }, ct));
            await run.Participant(inst.Row.Id, u, "cc");
            await run.Notify(u, "task.cc", $"رونوشت: {task.Name}", string.IsNullOrWhiteSpace(input.Note) ? ProcessText.Case(inst.Row.Number) : input.Note, $"/tasks/{task.Id}", inst.Row.Id, task.Id);
        }
        await run.TaskAction(inst.Row.Id, task.Id, "cc", me, acting?.OnBehalfOf, null, input.Note?.Trim(),
            new JsonObject { ["users"] = new JsonArray(active.Select(u => (JsonNode?)u.ToString()).ToArray()) });
    }, ct);

    // ------------------------------------------------------------------------------------------ delegate one task
    public Task DelegateTask(UserContext who, Guid taskId, ForwardInput input, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        EnsureWorkable(inst, task);
        var me = who.Require().Id;
        var acting = await Holder(run, who, task, inst, ct);
        Allowed(task, "delegate", "تفویض");
        if (input.TargetId == me) throw ApiException.BadRequest("نمی‌توانید کار را به خودتان تفویض کنید.");
        var name = await UserName(run, input.TargetId, ct);
        DemandNotSubject(task, input.TargetId, name);
        if (await MakerCheckerBlocks(run, inst, task, input.TargetId, ct))
            throw new ApiException(403, "maker_checker", $"طبق اصل چهار چشم «{name}» نمی‌تواند این مرحله را انجام دهد.");
        await DemandCommitteeSeat(run, inst, task, input.TargetId, name);
        var owner = task.DelegatedFrom ?? acting.OnBehalfOf ?? me;
        await run.C.ExecuteAsync(run.Tx.Cmd("""
            update bpm.tasks set assignee_id = @target, claimed_at = @now, delegated_from = @owner, opened_at = null, opened_by = null, updated_at = now() where id = @id
            """, new { id = task.Id, target = input.TargetId, owner, now = run.Now }, ct));
        await run.Participant(inst.Row.Id, input.TargetId, "assignee");
        await run.Participant(inst.Row.Id, me, "delegator");
        await run.TaskAction(inst.Row.Id, task.Id, "delegate", me, acting.OnBehalfOf, input.TargetId, input.Note?.Trim(), new JsonObject { ["targetName"] = name });
        await run.Notify(input.TargetId, "task.delegated", $"تفویض: {task.Name}", string.IsNullOrWhiteSpace(input.Note) ? ProcessText.Case(inst.Row.Number) : input.Note, $"/tasks/{task.Id}", inst.Row.Id, task.Id);
        run.Affect(me, inst.Row.Id, task.Id);
        await audit.Write(who, "process.task_delegated", "task", task.Id.ToString(), new { to = name, instance = inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
    }, ct);

    // ------------------------------------------------------------------------------------------ return («برگشت»)
    public Task Return(UserContext who, Guid taskId, ReturnInput input, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        EnsureWorkable(inst, task);
        var acting = await Holder(run, who, task, inst, ct);
        Allowed(task, "return", "برگشت");
        if (task.Kind is "info" or "rework") throw ApiException.BadRequest("این کار قابل برگشت نیست.");
        var reason = input.Reason?.Trim();
        if (string.IsNullOrWhiteSpace(reason)) throw ApiException.Validation(new Dictionary<string, string[]> { ["reason"] = ["علت برگشت را بنویسید."] });
        switch (input.To)
        {
            case "initiator":
                await run.ReturnToInitiator(inst, task, acting.UserId, reason);
                break;
            case "step":
                if (string.IsNullOrWhiteSpace(input.NodeId)) throw ApiException.Validation(new Dictionary<string, string[]> { ["nodeId"] = ["مرحلهٔ مقصد برگشت را انتخاب کنید."] });
                await run.ReturnToStep(inst, task, acting.UserId, reason, input.NodeId);
                break;
            default:
                await run.ReturnToPrevious(inst, task, acting.UserId, reason);
                break;
        }
        await audit.Write(who, "process.task_returned", "task", task.Id.ToString(),
            new { to = input.To ?? "previous", node = input.To == "step" ? input.NodeId : null, reason, instance = inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
    }, ct);

    // ------------------------------------------------------------------------------------------ awaiting information («در انتظار اطلاعات»)
    public Task RequestInfo(UserContext who, Guid taskId, InfoInput input, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        EnsureWorkable(inst, task);
        var acting = await Holder(run, who, task, inst, ct);
        Allowed(task, "requestInfo", "درخواست اطلاعات");
        if (task.Kind is "info" or "rework") throw ApiException.BadRequest("برای این کار درخواست اطلاعات ممکن نیست.");
        var question = input.Question?.Trim();
        if (string.IsNullOrWhiteSpace(question)) throw ApiException.Validation(new Dictionary<string, string[]> { ["question"] = ["پرسش را بنویسید."] });
        Guid target = input.From is null or "initiator"
            ? inst.Row.InitiatorId ?? throw ApiException.BadRequest("این پرونده آغازگر ندارد.")
            : Guid.TryParse(input.From, out var g) ? g : throw ApiException.BadRequest("گیرندهٔ درخواست درست نیست.");
        if (target == acting.UserId) throw ApiException.BadRequest("درخواست اطلاعات از خودتان ممکن نیست.");
        await UserName(run, target, ct);
        await run.RequestInfo(inst, task, acting.UserId, target, question);
    }, ct);

    /// <summary>The requester withdraws an open information request; the task continues.</summary>
    public Task CancelInfo(UserContext who, Guid taskId, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        if (task.Status != "waiting") throw ApiException.Conflict("این کار در انتظار اطلاعات نیست.");
        // the SLA jobs it would bring back must not fire into a suspended case (they would be dropped there)
        if (inst.Row.Status == "suspended") throw ApiException.Conflict("این پرونده معلق است؛ پس از ازسرگیری می‌توانید ادامه دهید.", "suspended");
        if (inst.Row.Ended) throw ApiException.Conflict("این پرونده بسته شده است.", "closed");
        var acting = await Holder(run, who, task, inst, ct);
        var info = await run.C.ExecuteScalarAsync<Guid?>(run.Tx.Cmd("select id from bpm.tasks where parent_task_id = @id and status = 'open' order by created_at desc, id desc limit 1", new { id = task.Id }, ct));
        if (info is { } i)
        {
            var infoAssignee = await run.C.ExecuteScalarAsync<Guid?>(run.Tx.Cmd("select assignee_id from bpm.tasks where id = @i", new { i }, ct));
            if (infoAssignee is { } ia) run.Affect(ia, inst.Row.Id, i);
        }
        await run.ResumeAfterInfo(inst, task, acting.UserId, null, info);
    }, ct);

    // ------------------------------------------------------------------------------------------ draft, comments, files
    public Task SaveDraft(UserContext who, Guid taskId, JsonObject data, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        if (!task.Open) throw ApiException.Conflict("این کار بسته شده است.");
        var acting = await Holder(run, who, task, inst, ct);
        await run.C.ExecuteAsync(run.Tx.Cmd("update bpm.tasks set data = @data, draft_by = @me, draft_saved_at = @now, updated_at = now() where id = @id",
            new { id = task.Id, data = new Jsonb(data), me = acting.UserId, now = run.Now }, ct));
        run.Affect(acting.UserId, inst.Row.Id, task.Id);
    }, ct);

    /// <summary>Participants of a case (holders, people in it) and its managers/monitors may comment and attach files.</summary>
    public async Task<bool> CanContribute(UserContext who, InstanceRow i, ProcessRow p, CancellationToken ct)
    {
        if (who.IsSystem) return true;
        if (who.User is null) return false;
        if (await RowGrant(who, i, p, Perm.MonitorInstances, ct) || await CanManage(who, i, p, ct)) return true;
        return await IsParticipant(who, i, p, ct);
    }

    public async Task Comment(UserContext who, Guid instanceId, Guid? taskId, string body, CancellationToken ct)
    {
        var me = who.Require().Id;
        if (string.IsNullOrWhiteSpace(body)) throw ApiException.Validation(new Dictionary<string, string[]> { ["body"] = ["متن نظر خالی است."] });
        if (body.Length > 8000) throw ApiException.BadRequest("نظر بیش از حد طولانی است.");
        await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (!await CanContribute(who, inst.Row, inst.Process, ct)) throw ApiException.Forbidden();
            // the cases of an archived workspace (ended: it is archived only once they are) keep their history as it is
            await WorkspaceGuard.RequireWritable(run.Tx, inst.Process.WorkspaceId, ct);
            if (taskId is { } tid && !await run.C.ExecuteScalarAsync<bool>(run.Tx.Cmd("select exists(select 1 from bpm.tasks where id = @tid and instance_id = @instanceId)", new { tid, instanceId }, ct)))
                throw ApiException.NotFound("کار پیدا نشد.");
            await MarkCaseOpened(who, inst.Row, inst.Process, ct, run);
            await run.AddComment(instanceId, taskId, me, body);
            await run.Participant(instanceId, me, "commenter");
            await AffectCase(run, instanceId, taskId, ct);
            return true;
        }, ct);
    }

    /// <summary>A comment or file changes the case pages of everyone in the case: its participants and the holders of its
    /// open tasks get the live refresh (their open task and case pages reload).</summary>
    private static async Task AffectCase(EngineRun run, Guid instanceId, Guid? taskId, CancellationToken ct)
    {
        foreach (var u in await run.C.QueryAsync<Guid>(run.Tx.Cmd("""
            select u from (
              select user_id from bpm.participants where instance_id = @instanceId
              union select assignee_id from bpm.tasks where instance_id = @instanceId and status in ('open', 'waiting') and assignee_id is not null
              union select unnest(candidate_users) from bpm.tasks where instance_id = @instanceId and status in ('open', 'waiting')
            ) x(u) limit 1000
            """, new { instanceId }, ct)))
            run.Affect(u, instanceId, taskId);
    }

    public async Task<int> Attach(UserContext who, Guid instanceId, Guid? taskId, Guid[] blobIds, CancellationToken ct)
    {
        var me = who.Require().Id;
        if (blobIds.Length == 0) throw ApiException.BadRequest("فایلی انتخاب نشده است.");
        return await InRun(who, instanceId, async run =>
        {
            var inst = await run.Load(instanceId);
            if (!await CanContribute(who, inst.Row, inst.Process, ct)) throw ApiException.Forbidden();
            await WorkspaceGuard.RequireWritable(run.Tx, inst.Process.WorkspaceId, ct);
            var blobs =(await run.C.QueryAsync<(Guid Id, string FileName)>(run.Tx.Cmd(
                "select id, file_name from core.blobs where id = any(@blobIds) and created_by = @me and scan_status <> 'infected'", new { blobIds, me }, ct))).ToList();
            if (blobs.Count == 0) throw ApiException.BadRequest("فایل‌ها پیدا نشدند؛ دوباره بارگذاری کنید.");
            await MarkCaseOpened(who, inst.Row, inst.Process, ct, run);
            foreach (var b in blobs)
                await run.C.ExecuteAsync(run.Tx.Cmd("""
                    insert into bpm.attachments (id, instance_id, task_id, blob_id, name, uploaded_by, created_at) values (@id, @instanceId, @taskId, @blob, @name, @me, @now)
                    """, new { id = Uuid7.New(), instanceId, taskId, blob = b.Id, name = b.FileName, me, now = run.Now }, ct));
            await run.Participant(instanceId, me, "commenter");
            await AffectCase(run, instanceId, taskId, ct);
            return blobs.Count;
        }, ct);
    }

    // ------------------------------------------------------------------------------------------ administration
    public Task Reassign(UserContext who, Guid taskId, ReassignInput input, CancellationToken ct) => TaskOp(who, taskId, async (run, inst, task) =>
    {
        if (!task.Open) throw ApiException.Conflict("این کار بسته شده است.");
        if (!await ManagesCase(who, inst.Row, inst.Process, ct)) throw ApiException.Forbidden();
        await AffectCandidates(run, task, ct);
        if (input.UserId is { } u)
        {
            var name = await UserName(run, u, ct);
            DemandNotSubject(task, u, name);
            if (await MakerCheckerBlocks(run, inst, task, u, ct)) throw new ApiException(403, "maker_checker", $"طبق اصل چهار چشم «{name}» نمی‌تواند این مرحله را انجام دهد.");
            await DemandCommitteeSeat(run, inst, task, u, name);
            await run.C.ExecuteAsync(run.Tx.Cmd("""
                update bpm.tasks set assignee_id = @u, claimed_at = @now, delegated_from = null, opened_at = null, opened_by = null, updated_at = now() where id = @id
                """, new { id = task.Id, u, now = run.Now }, ct));
            await run.Participant(inst.Row.Id, u, "assignee");
            await run.Notify(u, "task.assigned", $"کار جدید: {task.Name}", input.Note ?? ProcessText.Case(inst.Row.Number), $"/tasks/{task.Id}", inst.Row.Id, task.Id);
        }
        else
        {
            var groups = input.Groups ?? [];
            var units = input.Units ?? [];
            if (groups.Length == 0 && units.Length == 0) throw ApiException.BadRequest("انجام‌دهندهٔ جدید را انتخاب کنید.");
            await run.C.ExecuteAsync(run.Tx.Cmd("""
                update bpm.tasks set assignee_id = null, claimed_at = null, delegated_from = null, candidate_users = '{}', candidate_groups = @groups,
                  candidate_units = @units, candidate_roles = null, candidate_role_keys = '{}', opened_at = null, opened_by = null, updated_at = now()
                where id = @id
                """, new { id = task.Id, groups, units }, ct));
            await AffectCandidates(run, await LoadTask(run.Tx, task.Id, ct), ct);
        }
        await run.TaskAction(inst.Row.Id, task.Id, "reassign", who.User?.Id, null, input.UserId, input.Note);
        await audit.Write(who, "process.task_reassigned", "task", task.Id.ToString(), new { input.UserId, input.Groups, input.Units, instance = inst.Row.Number }, inst.Process.WorkspaceId, run.Tx, ct);
    }, ct);
}
