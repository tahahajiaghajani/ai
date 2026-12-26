using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Api;

/// <summary>
/// A kartable folder query. <c>Risk</c> = "high" keeps the tasks predicted to miss their due time (high risk or already
/// past it); <c>Sort</c> = "risk" puts the riskiest first (both read the SLA-breach prediction, <see cref="ITaskRisks"/>).
/// </summary>
public sealed record KartableQuery(string? Folder, string? Queue, string? Q, Guid? ProcessId, bool? Overdue, string? State, int Page = 1, int PageSize = 30,
    string? Risk = null, string? Sort = null);
/// <summary>A case list query; <c>From</c>/<c>To</c> without a zone (the days CasesPage sends) are Tehran's wall clock;
/// <c>Incidents</c> keeps the cases with an unresolved incident. <c>Rql</c>: an RQL text on the fields of the cases report
/// dataset («پرونده‌های فرایند») — how a report's drill into its cases arrives (Reports/Drill.cs) —, ANDed to the list's
/// own visibility.</summary>
public sealed record InstanceQuery(Guid? ProcessId, string? Status, string? Q, string? Sla, DateTime? From, DateTime? To, Guid? Initiator, bool? Mine, int Page = 1, int PageSize = 30,
    bool? Incidents = null, string? Rql = null);

/// <summary>
/// The incidents list: <c>Status</c> open (default), resolved or all; <c>Kind</c> the engine's kind of failure (service,
/// connector, expression …); <c>OlderThanHours</c> keeps those raised at least that long ago; <c>Q</c> searches the case
/// number and title and the error.
/// </summary>
public sealed record IncidentQuery(Guid? ProcessId, string? NodeId, string? Kind, int? OlderThanHours, string? Status, string? Q, int Page = 1, int PageSize = 30);

/// <summary>Read models of the module: kartable folders, case lists (security-trimmed), task and case details, timelines.</summary>
public sealed class ProcessQueries(Db db, AccessService access, ProcessEngine engine, ModelCache models, IServiceProvider services)
{
    private IFormRecords? Forms => services.GetService<IFormRecords>();

    /// <summary>Most tasks of a folder a filter or sort by risk reads (in the folder's own order).</summary>
    public const int RiskScanLimit = 2000;

    // ====================================================================================== who am I (for SQL)
    public sealed record ActorScope(Guid UserId, Guid[] Groups, Guid[] Units, string[] RoleKeys, string[] GlobalRoles, Guid[]? Processes);

    /// <summary>Me and the people who delegated their work to me (with their process scope).</summary>
    public async Task<List<ActorScope>> Actors(UserContext who, CancellationToken ct)
    {
        var me = who.Require().Id;
        var list = new List<ActorScope> { await Scope(me, null, ct) };
        foreach (var d in await engine.Delegations(me, ct))
        {
            Guid[]? procs = null;
            if (!d.All) procs = (await db.Query<Guid>("select id from bpm.processes where key = any(@keys) or id::text = any(@keys)", new { keys = d.Processes }, ct)).ToArray();
            list.Add(await Scope(d.From, procs, ct));
        }
        return list;
    }

    private async Task<ActorScope> Scope(Guid user, Guid[]? procs, CancellationToken ct)
    {
        var p = await access.Principals(user, ct);
        return new ActorScope(user, [.. p.Groups], p.OrgUnitId is { } u ? [u] : [], ProcessEngine.RoleKeysOf(p),
            p.Roles.Where(r => r.UnitId is null).Select(r => r.RoleId.ToString()).Distinct().ToArray(), procs);
    }

    /// <summary>Tasks (alias <paramref name="t"/>) one of the actors may act on: assigned, or claimable through candidates —
    /// never a step about the person (<see cref="TaskRow.Subjects"/>), nor one through a delegation of someone it is about
    /// (as <see cref="ProcessEngine.ActingFor"/>).</summary>
    public static string ActorSql(List<ActorScope> actors, DynamicParameters args, string t = "t", bool claimableOnly = false, string prefix = "x")
    {
        var parts = new List<string>();
        for (var i = 0; i < actors.Count; i++)
        {
            var a = actors[i];
            var n = prefix + i;
            args.Add($"a{n}", a.UserId);
            args.Add($"g{n}", a.Groups);
            args.Add($"u{n}", a.Units);
            args.Add($"r{n}", a.RoleKeys);
            args.Add($"gr{n}", a.GlobalRoles);
            var claimable = $"""
                ({t}.assignee_id is null and not (@a{n} = any({t}.excluded_users)) and (@a{n} = any({t}.candidate_users) or {t}.candidate_groups && @g{n}
                 or {t}.candidate_units && @u{n} or {t}.candidate_role_keys && @r{n}
                 or exists (select 1 from unnest({t}.candidate_role_keys) k where split_part(k, ':', 1) = any(@gr{n}))))
                """;
            var body = claimableOnly ? claimable : $"({t}.assignee_id = @a{n} or {claimable})";
            if (a.Processes is { } procs)
            {
                args.Add($"p{n}", procs);
                body = $"({t}.process_id = any(@p{n}) and {body})";
            }
            // maker-checker: a substitute who is the initiator (or an exclusive performer) of the case does not get its approvals
            if (i > 0) body = $"({body} and not (@a{prefix}0 = any({t}.excluded_users)))";
            // a step about a person: not theirs however it would reach them, nor anyone's for them
            body = i > 0
                ? $"({body} and not (@a{prefix}0 = any({t}.subjects)) and not (@a{n} = any({t}.subjects)))"
                : $"({body} and not (@a{n} = any({t}.subjects)))";
            parts.Add(body);
        }
        return "(" + string.Join(" or ", parts) + ")";
    }

    /// <summary>
    /// SQL: the label of an outcome key — from the step's own outcomes (<paramref name="task"/>.config), else the engine's
    /// built-in ones (returned, cancelled, answer …) — so pages show «تأیید» rather than "approve".
    /// </summary>
    public static string OutcomeLabelSql(string task, string outcome) => $"""
        coalesce((select o->>'label' from jsonb_array_elements(case when jsonb_typeof({task}.config->'outcomes') = 'array' then {task}.config->'outcomes' else '[]'::jsonb end) o
                  where o->>'key' = {outcome} limit 1),
                 case {outcome} when 'returned' then 'برگشت‌خورده' when 'cancelled' then 'لغو شد' when 'answer' then 'پاسخ داده شد'
                   when 'resubmit' then 'ارسال دوباره' when 'withdraw' then 'انصراف از درخواست' when 'error' then 'خطا' end)
        """;

    private static readonly string TaskSelect = $$"""
        select t.id, t.name, t.kind, t.status, t.priority, t.due_at, t.sla_status, t.created_at, t.claimed_at, t.completed_at, t.outcome,
               {{OutcomeLabelSql("t", "t.outcome")}} as outcome_label,
               t.assignee_id, t.delegated_from, t.on_behalf_of, t.instance_id, t.process_id, t.node_id, t.escalation_level,
               jsonb_exists(coalesce(t.return_info, '{}'::jsonb), 'reason') as returned, t.draft_by is not null as has_draft, (t.assignee_id is null) as claimable,
               case when jsonb_typeof(t.config->'outcomes') = 'array' then t.config->'outcomes' end as outcomes,
               i.number, i.title, i.status as instance_status, i.initiator_id, p.name as process_name, p.key as process_key,
               au.display_name as assignee_name, df.display_name as delegated_from_name, iu.display_name as initiator_name,
               case when t.assignee_id is not null and t.assignee_id <> @me then au.display_name end as acting_for
        from bpm.tasks t
        join bpm.instances i on i.id = t.instance_id
        join bpm.processes p on p.id = t.process_id
        left join iam.users au on au.id = t.assignee_id
        left join iam.users df on df.id = t.delegated_from
        left join iam.users iu on iu.id = i.initiator_id
        """;

    // ====================================================================================== kartable
    public async Task<object> Kartable(UserContext who, KartableQuery q, CancellationToken ct)
    {
        var me = who.Require().Id;
        var page = new PageQuery(q.Page, q.PageSize);
        var folder = q.Folder ?? "current";
        switch (folder)
        {
            case "followup": return await FollowUp(me, q, page, ct);
            case "drafts": return await Drafts(me, page, ct);
            case "cc": return await CcList(me, q, page, ct);
        }
        var args = new DynamicParameters();
        args.Add("me", me);
        string where, order;
        var actors = await Actors(who, ct);
        switch (folder)
        {
            case "current":
                where = $"t.status in ('open', 'waiting') and i.status in ('active', 'suspended') and {ActorSql(actors, args)}";
                order = "t.priority desc, (t.sla_status = 'breached') desc, coalesce(t.due_at, 'infinity'::timestamptz), t.created_at desc, t.id desc";
                break;
            case "group":
                where = $"t.status = 'open' and i.status in ('active', 'suspended') and {ActorSql(actors.Take(1).ToList(), args, claimableOnly: true)}";
                if (q.Queue is { } queue && queue.Split(':', 2) is [var type, var id])
                {
                    args.Add("queueId", id);
                    where += type switch
                    {
                        "group" => " and @queueId::uuid = any(t.candidate_groups)",
                        "unit" => " and @queueId::uuid = any(t.candidate_units)",
                        _ => " and @queueId = any(t.candidate_role_keys)",
                    };
                }
                order = "t.priority desc, coalesce(t.due_at, 'infinity'::timestamptz), t.created_at, t.id";
                break;
            case "done":
                where = "(t.completed_by = @me or t.on_behalf_of = @me) and t.status in ('completed', 'returned')";
                order = "t.completed_at desc, t.id desc";
                break;
            default:
                throw ApiException.BadRequest("پوشهٔ کارتابل شناخته نیست.");
        }
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            args.Add("q", "%" + Raval.Core.Persian.PersianText.Normalize(ProcessText.StripBidi(q.Q).Trim()) + "%");
            where += " and core.fa_normalize(t.name || ' ' || coalesce(i.number, '') || ' ' || coalesce(i.title, '') || ' ' || p.name) like @q";
        }
        if (q.ProcessId is { } pid) { args.Add("pid", pid); where += " and t.process_id = @pid"; }
        if (q.Overdue == true) where += " and t.sla_status = 'breached'";
        var open = folder is "current" or "group";
        if (open && (q.Risk == "high" || q.Sort == "risk")) return await ByRisk(who, q, page, where, order, args, ct);
        args.Add("size", page.SafeSize);
        args.Add("offset", page.Offset);
        var items = await db.Rows($"{TaskSelect} where {where} order by {order} limit @size offset @offset", args, ct);
        var total = await db.Scalar<long>($"select count(*) from bpm.tasks t join bpm.instances i on i.id = t.instance_id join bpm.processes p on p.id = t.process_id where {where}", args, ct);
        if (open) await AttachRisks(who, items, ct);
        return new Paged<JsonObject>(items, total, page.SafePage, page.SafeSize);
    }

    /// <summary>
    /// A folder filtered to the tasks predicted to miss their due time and/or ordered by that risk (past due first, then the
    /// likeliest; the folder's own order among equals): the risk of every matching task is read (at most
    /// <see cref="RiskScanLimit"/> of them, in the folder's order), then the page is cut.
    /// </summary>
    private async Task<object> ByRisk(UserContext who, KartableQuery q, PageQuery page, string where, string order, DynamicParameters args, CancellationToken ct)
    {
        var risks = services.GetService<ITaskRisks>() ?? throw new ApiException(503, "risk_unavailable", "پیش‌بینی ریسک مهلت در دسترس نیست.");
        var ids = (await db.Query<Guid>(
            $"select t.id from bpm.tasks t join bpm.instances i on i.id = t.instance_id join bpm.processes p on p.id = t.process_id where {where} order by {order} limit {RiskScanLimit}",
            args, ct)).ToList();
        var tags = await risks.Of(who, ids, ct);
        IEnumerable<Guid> chosen = ids;
        if (q.Risk == "high") chosen = chosen.Where(id => tags.TryGetValue(id, out var r) && r.Level is "high" or "breached");
        if (q.Sort == "risk") chosen = chosen.OrderByDescending(id => tags.TryGetValue(id, out var r) ? RiskRank(r) : -2); // a stable sort
        var all = chosen.ToList();
        var pageIds = all.Skip(page.Offset).Take(page.SafeSize).ToArray();
        args.Add("pageIds", pageIds);
        var rows = pageIds.Length == 0 ? [] : await db.Rows($"{TaskSelect} where t.id = any(@pageIds)", args, ct);
        var at = pageIds.Select((id, n) => (id, n)).ToDictionary(x => x.id, x => x.n);
        var items = rows.OrderBy(r => at[r["id"]!.GetValue<Guid>()]).ToList();
        Attach(items, tags);
        return new Paged<JsonObject>(items, all.Count, page.SafePage, page.SafeSize);
    }

    /// <summary>Past due first, then by the probability of missing the due time; a task without a prediction last.</summary>
    public static double RiskRank(TaskRiskTag r) => r.Level == "breached" ? 2 : r.Risk ?? -1;

    /// <summary>
    /// The SLA-breach prediction on the open tasks of a kartable page. It is extra: when it cannot be read the page is shown
    /// without it.
    /// </summary>
    private async Task AttachRisks(UserContext who, List<JsonObject> items, CancellationToken ct)
    {
        if (services.GetService<ITaskRisks>() is not { } risks) return;
        var open = items.Where(x => x["status"]?.GetValue<string>() == "open").Select(x => x["id"]!.GetValue<Guid>()).ToList();
        if (open.Count == 0) return;
        try { Attach(items, await risks.Of(who, open, ct)); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            services.GetService<ILogger<ProcessQueries>>()?.LogWarning(e, "the SLA-breach risk of kartable tasks could not be read");
        }
    }

    private static void Attach(List<JsonObject> items, IReadOnlyDictionary<Guid, TaskRiskTag> tags)
    {
        foreach (var x in items)
            if (tags.TryGetValue(x["id"]!.GetValue<Guid>(), out var r)) x["risk"] = System.Text.Json.JsonSerializer.SerializeToNode(r, Json.Options);
    }

    /// <summary>The prediction for one open task (the task page), or null.</summary>
    private async Task<TaskRiskTag?> RiskOf(UserContext who, TaskRow task, CancellationToken ct)
    {
        if (task.Status != "open" || services.GetService<ITaskRisks>() is not { } risks) return null;
        try { return (await risks.Of(who, [task.Id], ct)).GetValueOrDefault(task.Id); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            services.GetService<ILogger<ProcessQueries>>()?.LogWarning(e, "the SLA-breach risk of task {Task} could not be read", task.Id);
            return null;
        }
    }

    private async Task<object> FollowUp(Guid me, KartableQuery q, PageQuery page, CancellationToken ct)
    {
        var state = q.State ?? "open";
        var statusSql = state switch { "closed" => "i.status in ('completed', 'cancelled', 'failed')", "all" => "true", _ => "i.status in ('active', 'suspended')" };
        var where = $"""
            {statusSql} and exists (select 1 from bpm.participants pp where pp.instance_id = i.id and pp.user_id = @me and pp.role in ('initiator', 'forwarder', 'delegator'))
            """;
        var args = new DynamicParameters();
        args.Add("me", me);
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            args.Add("q", "%" + Raval.Core.Persian.PersianText.Normalize(ProcessText.StripBidi(q.Q).Trim()) + "%");
            where += " and core.fa_normalize(coalesce(i.number, '') || ' ' || coalesce(i.title, '') || ' ' || coalesce(i.business_key, '') || ' ' || p.name) like @q";
        }
        if (q.ProcessId is { } pid) { args.Add("pid", pid); where += " and i.process_id = @pid"; }
        args.Add("size", page.SafeSize);
        args.Add("offset", page.Offset);
        var items = await db.Rows($"""
            select i.id as instance_id, i.number, i.title, i.status, i.sla_status, i.started_at, i.ended_at, i.due_at, i.end_reason,
                   p.name as process_name, p.key as process_key,
                   (select string_agg(distinct t.name, '، ') from bpm.tasks t where t.instance_id = i.id and t.status in ('open', 'waiting')) as current_steps,
                   (select string_agg(distinct u.display_name, '، ') from bpm.tasks t join iam.users u on u.id = t.assignee_id
                     where t.instance_id = i.id and t.status in ('open', 'waiting')) as current_assignees,
                   array(select distinct pp.role from bpm.participants pp where pp.instance_id = i.id and pp.user_id = @me) as my_roles,
                   case when i.status = 'active' then (select t.id from bpm.tasks t where t.instance_id = i.id and {ProcessEngine.RecallableSql("t", "me")} limit 1) end as recall_task_id
            from bpm.instances i join bpm.processes p on p.id = i.process_id
            where {where} order by i.started_at desc, i.id desc limit @size offset @offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from bpm.instances i join bpm.processes p on p.id = i.process_id where {where}", args, ct);
        return new Paged<JsonObject>(items, total, page.SafePage, page.SafeSize);
    }

    private async Task<object> Drafts(Guid me, PageQuery page, CancellationToken ct)
    {
        var items = await db.Rows("""
            select * from (
              select 'start' as kind, d.id, coalesce(d.title, p.name) as title, d.updated_at, p.id as process_id, p.name as process_name, null::uuid as task_id, null::text as number
              from bpm.drafts d join bpm.processes p on p.id = d.process_id where d.user_id = @me and p.deleted_at is null
              union all
              select 'task', t.id, t.name, t.draft_saved_at, p.id, p.name, t.id, i.number
              from bpm.tasks t join bpm.processes p on p.id = t.process_id join bpm.instances i on i.id = t.instance_id
              where t.draft_by = @me and t.status = 'open'
            ) x order by updated_at desc, id desc limit @size offset @offset
            """, new { me, size = page.SafeSize, offset = page.Offset }, ct);
        var total = await db.Scalar<long>("""
            select (select count(*) from bpm.drafts d join bpm.processes p on p.id = d.process_id where d.user_id = @me and p.deleted_at is null)
                 + (select count(*) from bpm.tasks t where t.draft_by = @me and t.status = 'open')
            """, new { me }, ct);
        return new Paged<JsonObject>(items, total, page.SafePage, page.SafeSize);
    }

    private async Task<object> CcList(Guid me, KartableQuery q, PageQuery page, CancellationToken ct)
    {
        var items = await db.Rows("""
            select c.id, c.task_id, c.instance_id, c.note, c.created_at, c.read_at, fu.display_name as from_name, t.name as task_name,
                   i.number, i.title, i.status as instance_status, p.name as process_name
            from bpm.task_cc c
            join bpm.instances i on i.id = c.instance_id join bpm.processes p on p.id = i.process_id
            left join bpm.tasks t on t.id = c.task_id left join iam.users fu on fu.id = c.from_user
            where c.user_id = @me order by (c.read_at is null) desc, c.created_at desc, c.id desc limit @size offset @offset
            """, new { me, size = page.SafeSize, offset = page.Offset }, ct);
        var total = await db.Scalar<long>("select count(*) from bpm.task_cc where user_id = @me", new { me }, ct);
        return new Paged<JsonObject>(items, total, page.SafePage, page.SafeSize);
    }

    public async Task<object> Counts(UserContext who, CancellationToken ct)
    {
        var me = who.Require().Id;
        var actors = await Actors(who, ct);
        var args = new DynamicParameters();
        args.Add("me", me);
        var all = ActorSql(actors, args, prefix: "a");
        var claim = ActorSql(actors.Take(1).ToList(), args, claimableOnly: true, prefix: "c");
        var row = await db.Row($"""
            select
              (select count(*) from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.status in ('open', 'waiting') and i.status in ('active', 'suspended') and {all}) as current,
              (select count(*) from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.status in ('open', 'waiting') and i.status in ('active', 'suspended') and t.sla_status = 'breached' and {all}) as overdue,
              (select count(*) from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.status = 'open' and i.status in ('active', 'suspended') and t.claimed_at is null and t.assignee_id = @me) as unseen,
              (select count(*) from bpm.tasks t join bpm.instances i on i.id = t.instance_id where t.status = 'open' and i.status in ('active', 'suspended') and {claim}) as group,
              (select count(*) from bpm.instances i where i.status in ('active', 'suspended')
                 and exists (select 1 from bpm.participants pp where pp.instance_id = i.id and pp.user_id = @me and pp.role in ('initiator', 'forwarder', 'delegator'))) as followup,
              (select count(*) from bpm.task_cc where user_id = @me and read_at is null) as cc,
              (select count(*) from bpm.drafts where user_id = @me) + (select count(*) from bpm.tasks where draft_by = @me and status = 'open') as drafts
            """, args, ct);
        return new { counts = row, queues = await Queues(actors[0], me, ct), delegations = actors.Count - 1 };
    }

    private async Task<List<JsonObject>> Queues(ActorScope a, Guid me, CancellationToken ct) =>
        await db.Rows("""
            select 'group:' || g.id as key, 'group' as type, g.name, count(*) as count
            from bpm.tasks t cross join lateral unnest(t.candidate_groups) cg join iam.groups g on g.id = cg
            where t.status = 'open' and t.assignee_id is null and cg = any(@groups) and not (@me = any(t.excluded_users)) and not (@me = any(t.subjects))
            group by g.id, g.name
            union all
            select 'unit:' || ou.id, 'unit', ou.name, count(*)
            from bpm.tasks t cross join lateral unnest(t.candidate_units) cu join iam.org_units ou on ou.id = cu
            where t.status = 'open' and t.assignee_id is null and cu = any(@units) and not (@me = any(t.excluded_users)) and not (@me = any(t.subjects))
            group by ou.id, ou.name
            union all
            select 'role:' || k, 'role', r.name || ' — ' || coalesce(ou.name, 'همهٔ واحدها'), count(*)
            from bpm.tasks t cross join lateral unnest(t.candidate_role_keys) k
            join iam.roles r on r.id::text = split_part(k, ':', 1)
            left join iam.org_units ou on ou.id::text = split_part(k, ':', 2)
            where t.status = 'open' and t.assignee_id is null and (k = any(@roleKeys) or split_part(k, ':', 1) = any(@globalRoles)) and not (@me = any(t.excluded_users)) and not (@me = any(t.subjects))
            group by k, r.name, ou.name
            order by 3
            """, new { groups = a.Groups, units = a.Units, roleKeys = a.RoleKeys, globalRoles = a.GlobalRoles, me }, ct);

    // ====================================================================================== case lists (monitoring), trimmed
    /// <summary>
    /// The cases a person may see: participants (explicit or as candidates of an open task, delegations included),
    /// MonitorInstances on the process (row filters compiled to SQL), and cases with unique permissions granting it.
    /// </summary>
    public async Task<string> VisibleInstances(UserContext who, DynamicParameters args, string i, Guid? processId, CancellationToken ct)
    {
        if (who.IsSystem) return "true";
        var me = who.Require().Id;
        args.Add("vme", me);
        var parts = new List<string>
        {
            $"exists (select 1 from bpm.participants pp where pp.instance_id = {i}.id and pp.user_id = @vme)",
            $"exists (select 1 from bpm.tasks vt where vt.instance_id = {i}.id and vt.status in ('open', 'waiting') and {ActorSql(await Actors(who, ct), args, "vt", prefix: "v")})",
        };
        parts.AddRange(await GrantedInstances(who, args, i, processId, Perm.MonitorInstances, "v", ct));
        return "(" + string.Join(" or ", parts) + ")";
    }

    /// <summary>
    /// The cases a person holds <paramref name="perm"/> on (MonitorInstances, ManageInstances): through the process (all its
    /// cases, or those its row filters let through) or the case's own ACL (unique permissions). SQL over the instance alias
    /// <paramref name="i"/>; "true" for the system, "false" for no case. <paramref name="prefix"/> names its parameters.
    /// </summary>
    public async Task<string> GrantedInstancesSql(UserContext who, DynamicParameters args, string i, Guid? processId, Perm perm, string prefix, CancellationToken ct)
    {
        if (who.IsSystem) return "true";
        var parts = await GrantedInstances(who, args, i, processId, perm, prefix, ct);
        return parts.Count == 0 ? "false" : "(" + string.Join(" or ", parts) + ")";
    }

    private async Task<List<string>> GrantedInstances(UserContext who, DynamicParameters args, string i, Guid? processId, Perm perm, string prefix, CancellationToken ct)
    {
        var parts = new List<string>();
        var processes = await db.Query<(Guid Id, Guid SecurableId)>("select id, securable_id from bpm.processes where (@processId::uuid is null or id = @processId)", new { processId }, ct);
        var all = new List<Guid>();
        var n = 0;
        foreach (var p in processes)
        {
            var rows = await access.Rows(who, p.SecurableId, perm, ct);
            if (!rows.Allowed) continue;
            if (rows.All) { all.Add(p.Id); continue; }
            var ctx = rows.Principals!.Context(who.Ip);
            var filters = new List<string>();
            foreach (var f in rows.Filters)
            {
                var compiler = new ConditionSql(name => InstanceColumn(i, name), ctx, args, $"{prefix}rf{n++}_");
                filters.Add(compiler.Compile(f));
            }
            args.Add($"{prefix}p{n}", p.Id);
            parts.Add($"({i}.process_id = @{prefix}p{n} and {i}.securable_id is null and ({string.Join(" or ", filters)}))");
            n++;
        }
        if (all.Count > 0)
        {
            args.Add($"{prefix}all", all.ToArray());
            parts.Add($"({i}.process_id = any(@{prefix}all) and {i}.securable_id is null)");
        }
        var acls = await access.AclIdsWith(who, perm, ct);
        if (acls.Count > 0)
        {
            args.Add($"{prefix}acls", acls.ToArray());
            parts.Add($"({i}.securable_id is not null and exists (select 1 from iam.securables s where s.id = {i}.securable_id and s.acl_id = any(@{prefix}acls)))");
        }
        return parts;
    }

    /// <summary>Instance fields for row filters: columns by name, anything else a variable — its jsonb (Json kind), so the
    /// case lists compare it by its JSON type as one case does in memory (ProcessEngine.InstanceField: the variable's JSON):
    /// a number as a number, a list as a list, a text as text.</summary>
    public static (string Sql, FieldKind Kind)? InstanceColumn(string i, string name) => name switch
    {
        "number" => ($"{i}.number", FieldKind.Text),
        "title" => ($"{i}.title", FieldKind.Text),
        "status" => ($"{i}.status", FieldKind.Text),
        "businessKey" => ($"{i}.business_key", FieldKind.Text),
        "initiatorId" or "initiator" => ($"{i}.initiator_id", FieldKind.Uuid),
        "orgUnitId" => ($"{i}.org_unit_id", FieldKind.Uuid),
        "startedAt" => ($"{i}.started_at", FieldKind.Date),
        "endedAt" => ($"{i}.ended_at", FieldKind.Date),
        "slaStatus" => ($"{i}.sla_status", FieldKind.Text),
        "priority" => ($"{i}.priority", FieldKind.Number),
        _ when name.Split('.').All(Raval.Core.Expressions.JsonVars.IsIdentifier) =>
            ($"({i}.variables #> '{{{name.Replace(".", ",")}}}')", FieldKind.Json),
        _ => null,
    };

    public async Task<Paged<JsonObject>> Instances(UserContext who, InstanceQuery q, CancellationToken ct)
    {
        var page = new PageQuery(q.Page, q.PageSize);
        var args = new DynamicParameters();
        var where = new List<string> { await VisibleInstances(who, args, "i", q.ProcessId, ct) };
        if (q.ProcessId is { } pid) { args.Add("pid", pid); where.Add("i.process_id = @pid"); }
        if (!string.IsNullOrWhiteSpace(q.Status)) { args.Add("status", q.Status.Split(',')); where.Add("i.status = any(@status)"); }
        if (!string.IsNullOrWhiteSpace(q.Sla)) { args.Add("sla", q.Sla); where.Add("i.sla_status = @sla"); }
        // a day or time without a zone is Tehran's (never the database session's zone): TehranClock.Instant
        if (q.From is { } from) { args.Add("from", TehranClock.Instant(from)); where.Add("i.started_at >= @from"); }
        if (q.To is { } to) { args.Add("to", TehranClock.Instant(to)); where.Add("i.started_at < @to"); }
        if (q.Initiator is { } init) { args.Add("init", init); where.Add("i.initiator_id = @init"); }
        if (q.Mine == true && who.User is { } u) { args.Add("mine", u.Id); where.Add("exists (select 1 from bpm.participants mp where mp.instance_id = i.id and mp.user_id = @mine)"); }
        if (q.Incidents == true) where.Add("exists (select 1 from bpm.incidents ix where ix.instance_id = i.id and ix.resolved_at is null)");
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            args.Add("q", "%" + Raval.Core.Persian.PersianText.Normalize(ProcessText.StripBidi(q.Q).Trim()) + "%");
            where.Add("core.fa_normalize(coalesce(i.number, '') || ' ' || coalesce(i.title, '') || ' ' || coalesce(i.business_key, '')) like @q");
        }
        // the cases a report's group holds, said in RQL on the cases dataset's fields (they read the case row i only)
        if (!string.IsNullOrWhiteSpace(q.Rql) && services.GetService<Raval.Modules.Reports.ReportEngine>() is { } reports)
            where.Add(await Raval.Modules.Reports.DrillService.RqlCondition(reports, who, "instances", q.Rql, args, "rq", ct));
        args.Add("size", page.SafeSize);
        args.Add("offset", page.Offset);
        var sql = string.Join(" and ", where);
        var items = await db.Rows($"""
            select i.id, i.number, i.title, i.status, i.sla_status, i.started_at, i.ended_at, i.due_at, i.business_key, i.end_reason, i.current_nodes,
                   i.parent_instance_id, p.id as process_id, p.name as process_name, p.key as process_key, v.version, u.display_name as initiator_name,
                   (select count(*) from bpm.incidents x where x.instance_id = i.id and x.resolved_at is null) as incidents,
                   (select string_agg(distinct t.name, '، ') from bpm.tasks t where t.instance_id = i.id and t.status in ('open', 'waiting')) as current_steps,
                   array(select distinct t.name from bpm.tasks t where t.instance_id = i.id and t.status in ('open', 'waiting') order by 1) as current_step_names
            from bpm.instances i join bpm.processes p on p.id = i.process_id join bpm.process_versions v on v.id = i.version_id
            left join iam.users u on u.id = i.initiator_id
            where {sql} order by i.started_at desc, i.id desc limit @size offset @offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from bpm.instances i where {sql}", args, ct);
        return new Paged<JsonObject>(items, total, page.SafePage, page.SafeSize);
    }

    // ====================================================================================== incidents across cases
    /// <summary>
    /// The incidents of the cases the person monitors (MonitorInstances on the process, its row filters, or on the case's own
    /// ACL — taking part in a case is not monitoring it), newest first, with whether they may manage each case (retry,
    /// cancel), and what the filters offer: the processes of the incidents they monitor, and the steps and kinds of the
    /// chosen process's (all of them, so a chosen one stays on offer), each with its count under the status filter.
    /// </summary>
    public async Task<object> Incidents(UserContext who, IncidentQuery q, CancellationToken ct)
    {
        var page = new PageQuery(q.Page, q.PageSize);
        var args = new DynamicParameters();
        var monitored = await GrantedInstancesSql(who, args, "i", q.ProcessId, Perm.MonitorInstances, "m", ct);
        var status = (q.Status ?? "open") switch
        {
            "open" => "x.resolved_at is null",
            "resolved" => "x.resolved_at is not null",
            "all" => "true",
            _ => throw ApiException.BadRequest("وضعیت خطا شناخته نیست."),
        };
        var where = new List<string> { monitored, status };
        if (q.ProcessId is { } pid) { args.Add("pid", pid); where.Add("i.process_id = @pid"); }
        if (!string.IsNullOrWhiteSpace(q.NodeId)) { args.Add("node", q.NodeId.Trim()); where.Add("x.node_id = @node"); }
        if (!string.IsNullOrWhiteSpace(q.Kind)) { args.Add("kind", q.Kind.Trim()); where.Add("coalesce(x.kind, 'node') = @kind"); }
        // the database's clock, as the incident's own time is (bpm.incidents.created_at)
        if (q.OlderThanHours is > 0 and var hours) { args.Add("olderThan", hours); where.Add("x.created_at <= now() - make_interval(hours => @olderThan)"); }
        if (!string.IsNullOrWhiteSpace(q.Q))
        {
            args.Add("q", "%" + Raval.Core.Persian.PersianText.Normalize(ProcessText.StripBidi(q.Q).Trim()) + "%");
            where.Add("core.fa_normalize(coalesce(i.number, '') || ' ' || coalesce(i.title, '') || ' ' || x.error) like @q");
        }
        var manage = await GrantedInstancesSql(who, args, "i", q.ProcessId, Perm.ManageInstances, "g", ct);
        // a case an open step of which (or of a case of its call tree) is about the person is managed by others (Rights.Subject)
        args.Add("subjectMe", who.User?.Id ?? Guid.Empty);
        const string AboutMe = """
            exists(select 1 from bpm.tasks st join bpm.instances sx on sx.id = st.instance_id
                   where (sx.root_instance_id = coalesce(i.root_instance_id, i.id) or sx.id = coalesce(i.root_instance_id, i.id))
                     and st.status in ('open', 'waiting') and st.subjects @> array[@subjectMe]::uuid[])
            """;
        var about = who.IsSystem ? "false" : AboutMe;
        args.Add("size", page.SafeSize);
        args.Add("offset", page.Offset);
        var sql = string.Join(" and ", where);
        const string From = "bpm.incidents x join bpm.instances i on i.id = x.instance_id join bpm.processes p on p.id = i.process_id";
        var items = await db.Rows($"""
            select x.id, x.instance_id, x.node_id, coalesce(x.kind, 'node') as kind, x.error, x.attempts, x.created_at, x.resolved_at,
                   ru.display_name as resolved_by_name, i.number, i.title, i.status as instance_status, p.id as process_id, p.name as process_name,
                   (select a.node_name from bpm.activity_log a where a.instance_id = x.instance_id and a.node_id = x.node_id order by a.id desc limit 1) as node_name,
                   g.manage and not g.about as can_manage, g.manage and g.about as subject
            from {From} left join iam.users ru on ru.id = x.resolved_by
            cross join lateral (select {manage} as manage, {about} as about) g
            where {sql} order by x.created_at desc, x.id desc limit @size offset @offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from {From} where {sql}", args, ct);
        // what the filters offer: the processes across all the person monitors (not only the chosen one), the steps and
        // kinds of the chosen process; of any status, counted under the status filter
        var everywhere = q.ProcessId is null ? monitored : await GrantedInstancesSql(who, args, "i", null, Perm.MonitorInstances, "f", ct);
        var processes = await db.Rows($"""
            select p.id, p.name, count(*) filter (where {status}) as count from {From} where {everywhere} group by p.id, p.name order by p.name
            """, args, ct);
        var chosen = q.ProcessId is null ? monitored : $"{monitored} and i.process_id = @pid";
        var nodes = q.ProcessId is null ? [] : await db.Rows($"""
            select x.node_id, max((select a.node_name from bpm.activity_log a where a.instance_id = x.instance_id and a.node_id = x.node_id order by a.id desc limit 1)) as node_name,
                   count(*) filter (where {status}) as count
            from {From} where {chosen} group by x.node_id order by 2, 1
            """, args, ct);
        var kinds = await db.Rows($"""
            select coalesce(x.kind, 'node') as kind, count(*) filter (where {status}) as count from {From} where {chosen} group by 1 order by 1
            """, args, ct);
        // why a row marked subject is not theirs to retry or cancel (the page says it on the row)
        return new { items, total, page = page.SafePage, pageSize = page.SafeSize, facets = new { processes, nodes, kinds }, managedByOthers = ProcessEngine.ManagedByOthers };
    }

    // ====================================================================================== single case rights
    /// <param name="Subject">ManageInstances or ManagePermissions is granted, but an open step of the case is about the person
    /// (<see cref="ProcessEngine.AboutThem(UserContext, InstanceRow, CancellationToken)"/>): until it is done the case's
    /// managers are others, so <paramref name="Manage"/> and <paramref name="ManagePermissions"/> are false
    /// (<see cref="StepSubject"/>).</param>
    public sealed record Rights(bool View, bool Monitor, bool Manage, bool Participant, bool ManagePermissions, bool Subject = false);

    public async Task<Rights> InstanceRights(UserContext who, InstanceRow i, ProcessRow p, CancellationToken ct)
    {
        if (who.IsSystem) return new Rights(true, true, true, true, true);
        var granted = await engine.RowGrant(who, i, p, Perm.ManageInstances, ct);
        var monitor = granted || await engine.RowGrant(who, i, p, Perm.MonitorInstances, ct);
        var participant = await engine.IsParticipant(who, i, p, ct);
        var managePerms = await access.Has(who, i.SecurableId ?? p.SecurableId, Perm.ManagePermissions, ct);
        // neither the case nor its permissions: as one who manages its permissions they would give the case to a colleague of
        // their choosing to manage, or take it from its managers
        var subject = (granted || managePerms) && await engine.AboutThem(who, i, ct);
        return new Rights(monitor || participant, monitor, granted && !subject, participant, managePerms && !subject, subject);
    }

    /// <summary>The refusal of a case action to someone whose <see cref="Rights"/> do not let them manage the case.</summary>
    public static ApiException ManageRefusal(Rights rights) => rights.Subject
        ? new ApiException(403, ProcessEngine.SubjectRefused, ProcessEngine.ManagedByOthers)
        : ApiException.Forbidden("مدیریت پرونده‌های این فرایند در اختیار شما نیست.");

    public async Task<(InstanceRow Instance, ProcessRow Process, Rights Rights)> Instance(UserContext who, Guid id, CancellationToken ct)
    {
        var i = await db.One<InstanceRow>($"select {InstanceRow.Columns} from bpm.instances where id = @id", new { id }, ct) ?? throw ApiException.NotFound("پرونده پیدا نشد.");
        var p = await db.One<ProcessRow>($"select {ProcessRow.Columns} from bpm.processes where id = @pid", new { pid = i.ProcessId }, ct) ?? throw ApiException.NotFound("پرونده پیدا نشد.");
        var rights = await InstanceRights(who, i, p, ct);
        if (!rights.View) throw ApiException.NotFound("پرونده پیدا نشد.");
        return (i, p, rights);
    }

    // ====================================================================================== timeline
    public async Task<List<JsonObject>> Timeline(Guid instanceId, CancellationToken ct)
    {
        var activities = await db.Rows($"""
            select 'activity' as type, a.id::text as key, a.node_id, a.node_type, a.node_name, a.started_at as at, a.ended_at, a.outcome, a.task_id,
                   {OutcomeLabelSql("t", "a.outcome")} as outcome_label, u.display_name as actor_name, ob.display_name as on_behalf_of_name,
                   a.data -> 'decision' as decision
            from bpm.activity_log a
            left join iam.users u on u.id = a.actor_id
            left join bpm.tasks t on t.id = a.task_id
            left join iam.users ob on ob.id = t.on_behalf_of
            where a.instance_id = @instanceId and a.node_type not in ('exclusiveGateway', 'parallelGateway', 'inclusiveGateway', 'eventBasedGateway')
            order by a.id
            """, new { instanceId }, ct);
        var actions = await db.Rows("""
            select 'action' as type, a.id::text as key, a.action, a.note, a.data - 'before' as data, a.created_at as at, a.task_id, t.name as task_name,
                   u.display_name as actor_name, tu.display_name as target_name, ob.display_name as on_behalf_of_name
            from bpm.task_actions a
            left join bpm.tasks t on t.id = a.task_id
            left join iam.users u on u.id = a.actor_id
            left join iam.users tu on tu.id = a.target_user_id
            left join iam.users ob on ob.id = a.on_behalf_of
            where a.instance_id = @instanceId and a.action not in ('complete', 'draft')
            order by a.created_at, a.id
            """, new { instanceId }, ct);
        var comments = await db.Rows("""
            select 'comment' as type, c.id::text as key, c.body as note, c.created_at as at, c.task_id, t.name as task_name, u.display_name as actor_name
            from bpm.comments c left join iam.users u on u.id = c.author_id left join bpm.tasks t on t.id = c.task_id
            where c.instance_id = @instanceId and c.deleted_at is null
            order by c.created_at, c.id
            """, new { instanceId }, ct);
        // the initiator's corrections after «برگشت به آغازگر» are tasks, not nodes of the model: listed as steps of their own,
        // at the time they were sent again (an open one right after the return that created it)
        var reworks = await db.Rows($"""
            select 'activity' as type, t.id::text as key, t.node_id, 'userTask' as node_type, t.name as node_name,
                   case when t.status = 'open' then t.created_at + interval '1 millisecond' else coalesce(t.completed_at, t.created_at) end as at,
                   t.completed_at as ended_at, case when t.status = 'cancelled' then 'cancelled' else t.outcome end as outcome, t.id as task_id,
                   {OutcomeLabelSql("t", "case when t.status = 'cancelled' then 'cancelled' else t.outcome end")} as outcome_label,
                   u.display_name as actor_name, ob.display_name as on_behalf_of_name
            from bpm.tasks t
            left join iam.users u on u.id = coalesce(t.completed_by, t.assignee_id)
            left join iam.users ob on ob.id = t.on_behalf_of
            where t.instance_id = @instanceId and t.kind = 'rework'
            order by at, t.id
            """, new { instanceId }, ct);
        // one moment of a case is one engine run (its rows share run.Now), and a run writes in this order: the correction the
        // initiator sends again, what the person wrote (comments), what they did (actions), then the steps it led to. Each
        // list is read in the order it was written (ids grow in it) and the stable sort below keeps the lists in that order
        // among equal times. Entries of different runs that share a moment (a clock stood still) come list by list.
        return [.. reworks.Concat(comments).Concat(actions).Concat(activities).OrderBy(x => x["at"]?.GetValue<DateTime>() ?? DateTime.MinValue)];
    }

    // ====================================================================================== task detail
    public async Task<object> TaskDetail(UserContext who, Guid taskId, CancellationToken ct)
    {
        var me = who.Require().Id;
        var task = await db.One<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where id = @taskId", new { taskId }, ct) ?? throw ApiException.NotFound("کار پیدا نشد.");
        var (inst, p, rights) = await Instance(who, task.InstanceId, ct);
        var acting = task.Open ? await engine.ActingFor(who, task, p, ct) : null;
        var model = await models.Get(inst.VersionId, ct: ct);
        var node = model.Nodes.GetValueOrDefault(task.NodeId);
        // maker-checker: the initiator and exclusive performers (or people acting for them) see the step but hold nothing;
        // so does, in a committee, whoever has another vote in it (one person, one vote)
        var blocked = acting is not null && await engine.MakerCheckerBlocked(task, inst, acting, ct);
        var committeeRefusal = acting is not null && !blocked ? await engine.CommitteeRefusal(task, node, acting.UserId, ct) : null;
        blocked = blocked || committeeRefusal is not null;
        var holder = acting is not null && task.Open && !blocked;
        var contribute = rights.View;

        // the page shows the case: a forward of this task (or of another of the case) to the reader can no longer be recalled
        await engine.MarkCaseOpened(who, inst, p, ct);

        // form: schema + field states + data. Every viewer of the case reaches this page (CC, candidates, monitors): the data
        // is read the way the record page reads it (sensitive values masked without ViewSensitive, fields hidden for the
        // person removed), and fields this step hides are not sent at all — hiding them is not left to the browser
        object? form = null;
        var reading = await engine.ReadTask(who, task, inst, withDraft: true, ct);
        if (reading is { } r)
            form = new
            {
                formId = task.FormId, formKey = task.FormKey, version = task.FormVersion, r.Mode, r.Schema, fieldStates = ProcessEngine.StatesJson(r.States), r.Data, r.RecordId,
                readOnly = !holder || task.Status != "open", available = r.Schema is not null || Forms is null,
            };
        // the seal of what the holder reads here (their unsent draft aside): initials and signatures are given over it (keyed
        // by the installation's master key: without one nothing is sealed)
        var attest = holder && task.Status == "open" && inst.Status == "active" && engine.CanSeal;
        var seal = attest ? await engine.SealOf(who, task, inst, ct, reading is { OwnDraft: false } ? reading : null) : null;
        // a signature is given in the person's own session (never with an API token: AuthModule.Reauthenticate)
        var signWith = attest && who.User is { IsApiToken: false } ? await AuthModule.ReauthenticateWith(me, services, ct) : null;
        // the same previous step the engine would return to, offered only when it comes before this step on the way forward and
        // returning there cannot strand the case (ProcessModel.IsReturnTarget, as the engine checks it)
        var previous = holder ? await db.One<(string? NodeId, Guid? By)>(EngineRun.PreviousStepSql, new { i = inst.Id, created = task.CreatedAt, id = task.Id }, ct) : default;
        var hasPrevious = previous.NodeId is { } prevId && previous.By is not null && model.Nodes.TryGetValue(prevId, out var prevNode)
            && model.Nodes.TryGetValue(task.NodeId, out var here) && prevNode.Scope == here.Scope && model.IsReturnTarget(prevId, task.NodeId);
        var regular = task.Kind is not ("info" or "rework");
        // the returns the engine takes from here: none from one instance of a multi-instance step, and to an earlier step only
        // while no parallel branch or side path runs beside this one (EngineRun.CanGoBack)
        var mayReturn = holder && task.Status == "open" && regular && task.ActionAllowed("return");
        var live = mayReturn
            ? (await db.Query<TokenRow>($"select {TokenRow.Columns} from bpm.tokens where instance_id = @i and status in ('active', 'waiting')", new { i = inst.Id }, ct)).ToList()
            : [];
        var token = live.FirstOrDefault(x => x.Id == task.TokenId);
        var goBack = token is not null && EngineRun.CanGoBack(token, live);
        var returnSteps = goBack
            ? EngineRun.ReturnTargets(model, task, await db.Query<ReturnTargetRow>(EngineRun.ReturnTargetsSql, new { i = inst.Id, created = task.CreatedAt, id = task.Id }, ct))
            : [];
        var actions = new
        {
            complete = holder && task.Status == "open" && inst.Status == "active",
            claim = task.Status == "open" && task.AssigneeId is null && acting is not null && !blocked,
            unclaim = task.Status == "open" && task.AssigneeId == me && task.HasCandidates,
            forward = task.Status == "open" && regular && (holder && task.ActionAllowed("forward") || rights.Manage),
            cc = task.Open && (holder && task.ActionAllowed("cc") || rights.Manage),
            @delegate = task.Status == "open" && regular && holder && task.ActionAllowed("delegate"),
            returnPrevious = goBack && hasPrevious,
            returnInitiator = token is { IsMiChild: false } && inst.InitiatorId is not null,
            returnStep = returnSteps.Count > 0,
            requestInfo = task.Status == "open" && regular && holder && task.ActionAllowed("requestInfo"),
            cancelInfo = task.Status == "waiting" && holder,
            saveDraft = task.Status == "open" && holder && task.FormKey is not null,
            comment = contribute,
            attach = contribute,
            reassign = task.Open && rights.Manage,
            paraf = attest,
            sign = attest && signWith is not null,
            recall = task.Status == "open" && inst.Status == "active" && await engine.CanRecall(me, task.Id, ct),
        };
        var names = await db.Rows("""
            select (select display_name from iam.users where id = @a) as assignee, (select display_name from iam.users where id = @d) as delegated_from,
                   (select display_name from iam.users where id = @c) as completed_by, (select display_name from iam.users where id = @o) as on_behalf_of,
                   (select display_name from iam.users where id = @init) as initiator
            """, new { a = task.AssigneeId, d = task.DelegatedFrom, c = task.CompletedBy, o = task.OnBehalfOf, init = inst.InitiatorId }, ct);
        var candidates = await db.Rows("""
            select 'user' as type, id, display_name as name from iam.users where id = any(@users)
            union all select 'group', id, name from iam.groups where id = any(@groups)
            union all select 'org_unit', id, name from iam.org_units where id = any(@units)
            union all select 'role', r.id, r.name || coalesce(' — ' || ou.name, '') from iam.roles r
              join lateral unnest(@roleKeys::text[]) k on split_part(k, ':', 1) = r.id::text
              left join iam.org_units ou on ou.id::text = split_part(k, ':', 2)
            """, new { users = task.CandidateUsers, groups = task.CandidateGroups, units = task.CandidateUnits, roleKeys = task.CandidateRoleKeys }, ct);
        var info = await db.Rows("""
            select t.id, t.status, t.description as question, t.created_at, t.completed_at, t.comment as answer, u.display_name as assignee_name
            from bpm.tasks t left join iam.users u on u.id = t.assignee_id where t.parent_task_id = @id order by t.created_at, t.id
            """, new { id = task.Id }, ct);
        return new
        {
            task = new
            {
                task.Id, task.Name, task.Description, task.Kind, task.Status, task.Priority, task.DueAt, task.WarnAt, task.SlaStatus, task.CreatedAt, task.ClaimedAt,
                task.CompletedAt, task.Outcome, task.Comment, task.NodeId, task.AssigneeId, task.DelegatedFrom, task.EscalationLevel, task.ReturnInfo, task.PausedAt,
                task.Approval, outcomes = task.Outcomes, note = task.Config?["note"].S(), names = names.FirstOrDefault(), candidates,
                outcomeLabel = task.Outcome is { } key ? task.Outcomes.FirstOrDefault(o => o?["key"].S() == key)?["label"].S() ?? key switch
                {
                    "resubmit" => "ارسال دوباره", "withdraw" => "انصراف از درخواست", "answer" => "پاسخ داده شد", _ => null,
                } : null,
                nodeType = node?.Type, actingFor = acting?.OnBehalfOf is { } b && b != me ? b : (Guid?)null,
            },
            instance = new
            {
                inst.Id, inst.Number, inst.Title, inst.Status, inst.BusinessKey, inst.StartedAt, inst.DueAt, inst.SlaStatus, inst.InitiatorId,
                process = new { p.Id, p.Key, p.Name },
            },
            form,
            actions,
            makerChecker = committeeRefusal ?? (blocked ? ProcessEngine.MakerCheckerMessage : null),
            // why a manager of the case manages it no more while a step of it about them is open (Rights.Subject)
            managedByOthers = rights.Subject ? ProcessEngine.ManagedByOthers : null,
            canAct = holder,
            risk = await RiskOf(who, task, ct),
            seal,
            signWith,
            returnSteps = returnSteps.Select(x => new { x.NodeId, x.Name, x.ByName, x.CompletedAt }),
            infoRequests = info,
            history = await Timeline(inst.Id, ct),
            attachments = await Attachments(inst.Id, ct),
        };
    }

    // ====================================================================================== printable case file
    /// <summary>
    /// The case file to print («نسخهٔ چاپی پرونده»), for anyone who may see the case: its header, the form data as the person
    /// reads it on the given step's page (else on the latest step with a form; monitors without one get the case data as the
    /// case page shows it to them), the steps, the history, every initial and signature (person, time, step, seal) and the
    /// files. Printing is audited; a forward to the reader can no longer be recalled (<see cref="ProcessEngine.MarkCaseOpened"/>).
    /// </summary>
    public async Task<object> CaseFile(UserContext who, Guid id, Guid? taskId, AuditService audit, CancellationToken ct)
    {
        var (inst, p, rights) = await Instance(who, id, ct);
        await engine.MarkCaseOpened(who, inst, p, ct);
        var formTask = taskId is { } tid
            ? await db.One<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where id = @tid and instance_id = @id", new { tid, id }, ct) ?? throw ApiException.NotFound("کار پیدا نشد.")
            : await db.One<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where instance_id = @id and form_key is not null and kind <> 'info' order by created_at desc, id desc limit 1", new { id }, ct);
        var reading = formTask is null ? null : await engine.ReadTask(who, formTask, inst, withDraft: false, ct);
        var caseData = reading is null && rights.Monitor ? await engine.ReadCase(who, inst, inst.Variables, ct) : null;
        var tasks = await db.Rows($"""
            select t.id, t.name, t.kind, t.status, t.node_id, t.created_at, t.completed_at, t.due_at, t.sla_status, t.outcome, {OutcomeLabelSql("t", "t.outcome")} as outcome_label,
                   t.comment, au.display_name as assignee_name, cu.display_name as completed_by_name, ob.display_name as on_behalf_of_name
            from bpm.tasks t left join iam.users au on au.id = t.assignee_id left join iam.users cu on cu.id = t.completed_by left join iam.users ob on ob.id = t.on_behalf_of
            where t.instance_id = @id and t.kind <> 'info' order by t.created_at, t.id
            """, new { id }, ct);
        var signatures = await db.Rows("""
            select a.id, a.action, a.created_at as at, a.note, a.data->>'seal' as seal, a.data->>'method' as method, coalesce((a.data->>'bulk')::boolean, false) as bulk,
                   coalesce(a.data->>'step', t.name) as step, u.display_name as actor_name, ob.display_name as on_behalf_of_name
            from bpm.task_actions a left join bpm.tasks t on t.id = a.task_id left join iam.users u on u.id = a.actor_id left join iam.users ob on ob.id = a.on_behalf_of
            where a.instance_id = @id and a.action in ('paraf', 'sign') order by a.created_at, a.id
            """, new { id }, ct);
        var initiator = inst.InitiatorId is { } ini ? await db.Scalar<string?>("select display_name from iam.users where id = @ini", new { ini }, ct) : null;
        await audit.Write(who, "process.case_printed", "instance", id.ToString(), new { inst.Number, task = formTask?.Id }, p.WorkspaceId, ct: ct);
        return new
        {
            instance = new
            {
                inst.Id, inst.Number, inst.Title, inst.Status, inst.BusinessKey, inst.StartedAt, inst.EndedAt, inst.EndReason, inst.DueAt, inst.SlaStatus,
                initiatorName = initiator, process = new { p.Id, p.Key, p.Name },
            },
            form = reading is null ? null : new
            {
                taskId = formTask!.Id, taskName = formTask.Name, formId = formTask.FormId, version = formTask.FormVersion, reading.Schema,
                fieldStates = ProcessEngine.StatesJson(reading.States), reading.Data,
            },
            variables = caseData?.Data,
            tasks,
            history = await Timeline(id, ct),
            signatures,
            attachments = await Attachments(id, ct),
            printedBy = who.DisplayName,
            printedAt = DateTime.UtcNow,
        };
    }

    public async Task<List<JsonObject>> Attachments(Guid instanceId, CancellationToken ct) =>
        await db.Rows("""
            select a.id, a.blob_id, a.name, a.created_at, a.task_id, u.display_name as uploaded_by_name, b.size, b.content_type
            from bpm.attachments a join core.blobs b on b.id = a.blob_id left join iam.users u on u.id = a.uploaded_by
            where a.instance_id = @instanceId and a.deleted_at is null order by a.created_at, a.id
            """, new { instanceId }, ct);

    // ====================================================================================== instance detail
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, string> ViewerXmlCache = new();

    /// <summary>A published version's XML as a person sees it: the whole model for designers, the bare diagram for everyone else.</summary>
    public static async Task<string> XmlFor(UserContext who, AccessService access, ProcessRow p, Guid versionId, string xml, CancellationToken ct) =>
        who.IsSystem || await access.Has(who, p.SecurableId, Perm.DesignProcess, ct)
            ? xml
            : ViewerXmlCache.GetOrAdd(versionId, _ => BpmnParser.ForViewer(xml)); // published versions never change

    public async Task<object> InstanceDetail(UserContext who, Guid id, CancellationToken ct)
    {
        var (inst, p, rights) = await Instance(who, id, ct);
        // the reader sees the whole case: a forward of a task of it to them can no longer be recalled
        await engine.MarkCaseOpened(who, inst, p, ct);
        var version = await db.One<(int Version, string Xml)>("select version, bpmn_xml from bpm.process_versions where id = @v", new { v = inst.VersionId }, ct);
        version.Xml = await XmlFor(who, access, p, inst.VersionId, version.Xml, ct);
        var activity = (await db.Query<(string NodeId, bool Ended, string? Outcome)>("""
            select node_id, ended_at is not null, outcome from bpm.activity_log where instance_id = @id
            """, new { id }, ct)).ToList();
        var tokens = await db.Rows("select id, node_id, status, wait_kind, parent_id, created_at, call_instance_id from bpm.tokens where instance_id = @id and status in ('active', 'waiting')", new { id }, ct);
        var incidents = await db.Rows("""
            select x.id, x.node_id, x.error, x.kind, x.created_at, x.resolved_at, x.attempts, u.display_name as resolved_by_name
            from bpm.incidents x left join iam.users u on u.id = x.resolved_by where x.instance_id = @id order by x.created_at desc, x.id desc
            """, new { id }, ct);
        var tasks = await db.Rows($"""
            select t.id, t.name, t.kind, t.status, t.node_id, t.created_at, t.completed_at, t.due_at, t.sla_status, t.outcome, {OutcomeLabelSql("t", "t.outcome")} as outcome_label,
                   au.display_name as assignee_name, cu.display_name as completed_by_name, ob.display_name as on_behalf_of_name
            from bpm.tasks t left join iam.users au on au.id = t.assignee_id left join iam.users cu on cu.id = t.completed_by left join iam.users ob on ob.id = t.on_behalf_of
            where t.instance_id = @id order by t.created_at, t.id
            """, new { id }, ct);
        var timers = await db.Rows("select id, node_id, kind, due_at, status from bpm.timers where instance_id = @id and status = 'waiting' order by due_at, id", new { id }, ct);
        var children = await db.Rows("""
            select i.id, i.number, i.status, i.started_at, p.name as process_name from bpm.instances i join bpm.processes p on p.id = i.process_id
            where i.parent_instance_id = @id order by i.started_at, i.id
            """, new { id }, ct);
        var parent = inst.ParentInstanceId is { } pid
            ? await db.Row("select i.id, i.number, p.name as process_name from bpm.instances i join bpm.processes p on p.id = i.process_id where i.id = @pid", new { pid }, ct)
            : null;
        var versions = await db.Query<int>("select version from bpm.process_versions where process_id = @p order by version", new { p = p.Id }, ct);
        var initiator = inst.InitiatorId is { } ini ? await db.Scalar<string?>("select display_name from iam.users where id = @ini", new { ini }, ct) : null;
        // monitors see the variables as the forms the case's data went through let them read it (ProcessEngine.ReadCase):
        // without the fields those forms hide from them, sensitive values masked without ViewSensitive
        var reading = rights.Monitor ? await engine.ReadCase(who, inst, inst.Variables, ct) : null;
        return new
        {
            instance = new
            {
                inst.Id, inst.Number, inst.Title, inst.Status, inst.BusinessKey, inst.StartedAt, inst.EndedAt, inst.EndReason, inst.DueAt, inst.SlaStatus,
                inst.SuspendedAt, inst.InitiatorId, initiatorName = initiator, inst.RecordId, inst.SecurableId, inst.CurrentNodes, version = version.Version,
                process = new { p.Id, p.Key, p.Name, p.SecurableId, p.CurrentVersion },
            },
            rights,
            // why a manager of the case manages it no more while a step of it about them is open (Rights.Subject)
            managedByOthers = rights.Subject ? ProcessEngine.ManagedByOthers : null,
            xml = version.Xml,
            activeNodes = inst.CurrentNodes,
            completedNodes = activity.Where(a => a.Ended && a.Outcome != "cancelled").Select(a => a.NodeId).Distinct(),
            incidentNodes = incidents.Where(x => x["resolvedAt"] is null).Select(x => x["nodeId"]?.GetValue<string>()).Distinct(),
            variables = reading?.Data,
            maskedVariables = reading?.Masked.Order(StringComparer.Ordinal),
            tokens = rights.Monitor ? tokens : null,
            tasks,
            timers,
            incidents = rights.Monitor ? incidents : null,
            children,
            parent,
            versions,
            timeline = await Timeline(id, ct),
            attachments = await Attachments(id, ct),
            minutes = await db.Rows("""
                select id, node_id, title, approved, outcome, reason, decided_at from bpm.committee_minutes where instance_id = @id order by decided_at, id
                """, new { id }, ct),
        };
    }

    /// <summary>A committee's minutes («صورتجلسه») for the people who may see the case: its votes, comments and decision.</summary>
    public async Task<JsonObject> Minutes(UserContext who, Guid instanceId, Guid minutesId, CancellationToken ct)
    {
        var (inst, p, _) = await Instance(who, instanceId, ct);
        var row = await db.Row("""
            select id, node_id, title, approved, outcome, reason, rules, votes, started_at, decided_at
            from bpm.committee_minutes where id = @minutesId and instance_id = @instanceId
            """, new { minutesId, instanceId }, ct) ?? throw ApiException.NotFound("صورتجلسه پیدا نشد.");
        row["instance"] = new JsonObject { ["id"] = inst.Id.ToString(), ["number"] = inst.Number, ["title"] = inst.Title, ["processName"] = p.Name };
        return row;
    }
}
