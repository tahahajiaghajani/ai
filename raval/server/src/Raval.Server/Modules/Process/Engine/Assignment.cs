using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

/// <summary>Who a task goes to: one assignee, or candidates who claim it (users, groups, units, roles in units).</summary>
public sealed record AssignmentResult(Guid? Assignee, Guid[] Users, Guid[] Groups, Guid[] Units, JsonArray Roles, Guid? DelegatedFrom = null, string? Note = null)
{
    public static AssignmentResult To(Guid user, string? note = null) => new(user, [], [], [], [], null, note);
    public bool Empty => Assignee is null && Users.Length == 0 && Groups.Length == 0 && Units.Length == 0 && Roles.Count == 0;
    public string[] RoleKeys => Roles.Select(r => RoleKey(r?["roleId"].G(), r?["unitId"].G())).Where(k => k is not null).Select(k => k!).Distinct().ToArray();
    public static string? RoleKey(Guid? role, Guid? unit) => role is null ? null : $"{role}:{(unit is null ? "*" : unit.ToString())}";
}

public sealed class AssignmentContext
{
    public required NpgsqlTransaction Tx { get; init; }
    public required InstanceRow Instance { get; init; }
    public required ProcessRow Process { get; init; }
    public required ProcessModel Model { get; init; }
    public required FlowNode Node { get; init; }
    public required IReadOnlyDictionary<string, JsonNode?> Vars { get; init; }
    public bool Approval { get; init; }
    public bool MakerChecker { get; init; }
    public IReadOnlyCollection<Guid> Excluded { get; init; } = [];
}

/// <summary>
/// Assignment rules of user tasks: user, candidates (users/groups/units/roles), initiator, a role in the initiator's
/// unit or the nearest unit of a kind («رئیس شعبهٔ آغازگر»), the initiator's manager, the manager of the previous
/// performer, the manager chain N levels up, a unit's manager, an expression, a variable, the lane's rule,
/// round-robin, least-loaded and "same as step X". Out-of-office delegations (iam.delegations) are honoured and
/// the maker-checker rule moves an approval away from an excluded person to their manager.
/// </summary>
public sealed class AssignmentResolver(ExpressionEngine expressions)
{
    public async Task<AssignmentResult> Resolve(AssignmentContext ctx, JsonObject? rule, CancellationToken ct, int depth = 0)
    {
        var raw = await Raw(ctx, rule, ct, depth);
        return await PostProcess(ctx, raw, ct);
    }

    private async Task<AssignmentResult> Raw(AssignmentContext ctx, JsonObject? rule, CancellationToken ct, int depth)
    {
        var c = ctx.Tx.Connection!;
        var tx = ctx.Tx;
        var inst = ctx.Instance;
        var node = ctx.Node;
        if (rule is null)
        {
            if (node.Lane is { } laneId && ctx.Model.Lanes.TryGetValue(laneId, out var lane) && lane.Config["assignment"] is JsonObject laneRule && depth < 3)
                return await Raw(ctx, laneRule, ct, depth + 1);
            throw new EngineFault($"برای «{node.DisplayName}» قاعدهٔ تخصیص تعریف نشده است.", "assignment");
        }
        var kind = rule["rule"].S() ?? "candidates";
        var principals = rule["principals"] as JsonArray ?? [];
        switch (kind)
        {
            case "user":
            case "candidates":
            {
                var users = Ids(principals, "user");
                var groups = Ids(principals, "group");
                var units = Ids(principals, "org_unit");
                var roles = new JsonArray(principals.Where(p => p?["type"].S() == "role" && p["id"].G() is not null)
                    .Select(p => (JsonNode?)new JsonObject { ["roleId"] = p!["id"].G().ToString(), ["unitId"] = p["unitId"].G()?.ToString() }).ToArray());
                if (users.Length == 1 && groups.Length == 0 && units.Length == 0 && roles.Count == 0) return AssignmentResult.To(users[0]);
                var r = new AssignmentResult(null, users, groups, units, roles);
                if (r.Empty) throw new EngineFault($"برای «{node.DisplayName}» هیچ انجام‌دهنده‌ای انتخاب نشده است.", "assignment");
                return r;
            }
            case "initiator":
                return inst.InitiatorId is { } initiatorId ? AssignmentResult.To(initiatorId) : throw new EngineFault("این پرونده آغازگر ندارد.", "assignment");
            case "initiatorManager":
            {
                var init = inst.InitiatorId ?? throw new EngineFault("این پرونده آغازگر ندارد.", "assignment");
                return await ManagerOf(tx, init, ct) is { } m ? AssignmentResult.To(m) : throw new EngineFault("برای آغازگر مدیری تعریف نشده است.", "assignment");
            }
            case "previousAssigneeManager":
            {
                var prev = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("""
                    select coalesce(on_behalf_of, completed_by) from bpm.tasks
                    where instance_id = @i and status = 'completed' and node_id <> @n and kind in ('user', 'approval', 'manual')
                    order by completed_at desc limit 1
                    """, new { i = inst.Id, n = node.Id }, ct));
                prev ??= inst.InitiatorId;
                if (prev is null) throw new EngineFault("مرحلهٔ پیشین انجام‌دهنده ندارد.", "assignment");
                return await ManagerOf(tx, prev.Value, ct) is { } m ? AssignmentResult.To(m) : throw new EngineFault("برای انجام‌دهندهٔ مرحلهٔ پیشین مدیری تعریف نشده است.", "assignment");
            }
            case "managerChain":
            {
                var levels = Math.Clamp(rule["levels"].I() ?? 1, 1, 10);
                var current = inst.InitiatorId ?? throw new EngineFault("این پرونده آغازگر ندارد.", "assignment");
                for (var i = 0; i < levels; i++)
                    current = await ManagerOf(tx, current, ct) ?? throw new EngineFault($"زنجیرهٔ مدیران آغازگر به {levels} سطح نمی‌رسد.", "assignment");
                return AssignmentResult.To(current);
            }
            case "unitManager":
            {
                var unit = rule["unitId"].G() ?? throw new EngineFault("واحد قاعدهٔ تخصیص مشخص نیست.", "assignment");
                var m = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("""
                    select ou.manager_id from iam.org_units ou join iam.users u on u.id = ou.manager_id
                    where ou.id = @unit and u.status = 'active' and u.deleted_at is null
                    """, new { unit }, ct));
                return m is { } mm ? AssignmentResult.To(mm) : throw new EngineFault("برای این واحد مدیری تعریف نشده است.", "assignment");
            }
            case "initiatorRole":
                return await InitiatorRole(ctx, rule, ct);
            case "expression":
            {
                JsonNode? v;
                try { v = expressions.Evaluate(rule["expression"].S() ?? "", ctx.Vars); }
                catch (ExpressionException e) { throw new EngineFault("عبارت تخصیص: " + e.Message, "assignment"); }
                return await FromValue(tx, v, node, ct);
            }
            case "variable":
            {
                var name = rule["variable"].S() ?? "";
                return await FromValue(tx, JsonExt.Path(ctx.Vars, name), node, ct);
            }
            case "lane":
            {
                if (depth >= 3 || node.Lane is null || !ctx.Model.Lanes.TryGetValue(node.Lane, out var lane) || lane.Config["assignment"] is not JsonObject lr || lr["rule"].S() == "lane")
                    throw new EngineFault($"خط (lane) «{node.DisplayName}» قاعدهٔ تخصیص ندارد.", "assignment");
                return await Raw(ctx, lr, ct, depth + 1);
            }
            case "roundRobin":
            case "leastLoaded":
            {
                var pool = (await ExpandUsers(tx, principals, ct)).Where(u => !(ctx.Approval && ctx.MakerChecker && ctx.Excluded.Contains(u))).OrderBy(u => u).ToList();
                if (pool.Count == 0) throw new EngineFault($"در فهرست انجام‌دهندگان «{node.DisplayName}» کاربر فعالی نیست.", "assignment");
                if (kind == "roundRobin")
                {
                    var n = await c.ExecuteScalarAsync<long>(tx.Cmd("""
                        insert into core.counters (scope, value) values (@s, 1)
                        on conflict (scope) do update set value = core.counters.value + 1 returning value
                        """, new { s = $"bpm:rr:{ctx.Process.Id}:{node.Id}" }, ct));
                    return AssignmentResult.To(pool[(int)((n - 1) % pool.Count)]);
                }
                var least = await c.ExecuteScalarAsync<Guid>(tx.Cmd("""
                    select u from unnest(@pool) as u
                    order by (select count(*) from bpm.tasks t where t.assignee_id = u and t.status in ('open', 'waiting')), u
                    limit 1
                    """, new { pool = pool.ToArray() }, ct));
                return AssignmentResult.To(least);
            }
            case "sameAs":
            {
                var other = rule["nodeId"].S() ?? "";
                var who = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("""
                    select coalesce(on_behalf_of, completed_by, assignee_id) from bpm.tasks
                    where instance_id = @i and node_id = @n and status = 'completed'
                    order by completed_at desc limit 1
                    """, new { i = inst.Id, n = other }, ct));
                var name = ctx.Model.Nodes.TryGetValue(other, out var on) ? on.DisplayName : other;
                return who is { } w ? AssignmentResult.To(w) : throw new EngineFault($"مرحلهٔ «{name}» هنوز انجام نشده است.", "assignment");
            }
            default:
                throw new EngineFault($"قاعدهٔ تخصیص «{kind}» شناخته نیست.", "assignment");
        }
    }

    private async Task<AssignmentResult> PostProcess(AssignmentContext ctx, AssignmentResult r, CancellationToken ct)
    {
        if (r.Assignee is not { } assignee) return r;
        string? note = r.Note;
        // maker-checker: an excluded person never gets an approval step; it goes one level up
        if (ctx.Approval && ctx.MakerChecker && ctx.Excluded.Contains(assignee))
        {
            var manager = await ManagerOf(ctx.Tx, assignee, ct);
            if (manager is { } m && !ctx.Excluded.Contains(m))
            {
                assignee = m;
                note = "به دلیل اصل چهار چشم به مدیر بالاتر سپرده شد.";
            }
        }
        // out-of-office delegation
        var (to, from) = await Delegate(ctx.Tx, assignee, ctx.Process, ct);
        if (to != assignee && !(ctx.Approval && ctx.MakerChecker && ctx.Excluded.Contains(to)))
            return r with { Assignee = to, DelegatedFrom = from, Note = note ?? "به جانشین سپرده شد." };
        return r with { Assignee = assignee, Note = note };
    }

    /// <summary>Follows active delegations (at most three hops): the person who acts for <paramref name="user"/> now.</summary>
    public static async Task<(Guid To, Guid? From)> Delegate(NpgsqlTransaction tx, Guid user, ProcessRow process, CancellationToken ct)
    {
        var current = user;
        Guid? from = null;
        for (var hop = 0; hop < 3; hop++)
        {
            var next = await tx.Connection!.ExecuteScalarAsync<Guid?>(tx.Cmd("""
                select d.to_user from iam.delegations d join iam.users u on u.id = d.to_user
                where d.from_user = @current and d.revoked_at is null and d.valid_from <= now() and d.valid_to > now()
                  and u.status = 'active' and u.deleted_at is null
                  and (coalesce((d.scope->>'all')::boolean, false)
                       or jsonb_exists(coalesce(d.scope->'processes', '[]'::jsonb), @key) or jsonb_exists(coalesce(d.scope->'processes', '[]'::jsonb), @pid))
                order by d.created_at desc limit 1
                """, new { current, key = process.Key, pid = process.Id.ToString() }, ct));
            if (next is null || next == user) break;
            from ??= current;
            current = next.Value;
        }
        return (current, from);
    }

    /// <summary>The person's manager: users.manager_id, else the manager of their unit (or of the units above).</summary>
    public static async Task<Guid?> ManagerOf(NpgsqlTransaction tx, Guid userId, CancellationToken ct)
    {
        var c = tx.Connection!;
        var u = await c.QueryFirstOrDefaultAsync<(Guid? ManagerId, Guid? OrgUnitId)>(tx.Cmd("""
            select case when m.status = 'active' and m.deleted_at is null then u.manager_id end, u.org_unit_id
            from iam.users u left join iam.users m on m.id = u.manager_id where u.id = @userId
            """, new { userId }, ct));
        if (u.ManagerId is { } direct && direct != userId) return direct;
        var unit = u.OrgUnitId;
        for (var i = 0; unit is not null && i < 20; i++)
        {
            var row = await c.QueryFirstOrDefaultAsync<(Guid? ManagerId, Guid? ParentId)>(tx.Cmd("""
                select case when m.status = 'active' and m.deleted_at is null then ou.manager_id end, ou.parent_id
                from iam.org_units ou left join iam.users m on m.id = ou.manager_id where ou.id = @unit
                """, new { unit }, ct));
            if (row.ManagerId is { } mid && mid != userId) return mid;
            unit = row.ParentId;
        }
        return null;
    }

    private static async Task<AssignmentResult> InitiatorRole(AssignmentContext ctx, JsonObject rule, CancellationToken ct)
    {
        var c = ctx.Tx.Connection!;
        var tx = ctx.Tx;
        var roleId = rule["roleId"].G() ?? throw new EngineFault("سمت قاعدهٔ تخصیص مشخص نیست.", "assignment");
        var roleName = rule["roleName"].S() ?? await c.ExecuteScalarAsync<string?>(tx.Cmd("select name from iam.roles where id = @roleId", new { roleId }, ct)) ?? "سمت";
        var unitKind = rule["unitKind"].S();
        var initiator = ctx.Instance.InitiatorId ?? throw new EngineFault("این پرونده آغازگر ندارد.", "assignment");
        var unitId = ctx.Instance.OrgUnitId ?? await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select org_unit_id from iam.users where id = @initiator", new { initiator }, ct))
            ?? throw new EngineFault("آغازگر پرونده در هیچ واحدی نیست.", "assignment");
        // the initiator's unit and its ancestors, nearest first
        var chain = (await c.QueryAsync<(Guid Id, string Kind)>(tx.Cmd("""
            select ou.id, ou.kind from iam.org_units me
            cross join lateral unnest(me.path) with ordinality as p(id, ord)
            join iam.org_units ou on ou.id = p.id
            where me.id = @unitId order by p.ord desc
            """, new { unitId }, ct))).ToList();
        if (chain.Count == 0) chain.Add((unitId, ""));
        IEnumerable<Guid> candidatesUnits = unitKind is null ? chain.Select(x => x.Id) : chain.Where(x => x.Kind == unitKind).Select(x => x.Id).Take(1);
        foreach (var unit in candidatesUnits)
        {
            var holders = (await c.QueryAsync<Guid>(tx.Cmd("""
                select distinct ur.user_id from iam.user_roles ur join iam.users u on u.id = ur.user_id
                where ur.role_id = @roleId and ur.org_unit_id = @unit and (ur.valid_to is null or ur.valid_to > now())
                  and u.status = 'active' and u.deleted_at is null
                """, new { roleId, unit }, ct))).ToList();
            if (holders.Count == 1) return AssignmentResult.To(holders[0]);
            if (holders.Count > 1)
                return new AssignmentResult(null, [], [], [], [new JsonObject { ["roleId"] = roleId.ToString(), ["unitId"] = unit.ToString() }]);
        }
        var where = unitKind is null ? "واحد آغازگر و واحدهای بالاتر" : "واحد آغازگر";
        throw new EngineFault($"هیچ‌کس سمت «{roleName}» را در {where} ندارد.", "assignment");
    }

    private static Guid[] Ids(JsonArray principals, string type) =>
        principals.Where(p => p?["type"].S() == type).Select(p => p!["id"].G()).Where(g => g is not null).Select(g => g!.Value).Distinct().ToArray();

    /// <summary>Users from an expression/variable value: id, username, {id}, or arrays of them.</summary>
    private static async Task<AssignmentResult> FromValue(NpgsqlTransaction tx, JsonNode? v, FlowNode node, CancellationToken ct)
    {
        var raw = new List<string>();
        void Add(JsonNode? x)
        {
            switch (x)
            {
                case JsonArray a: foreach (var i in a) Add(i); break;
                case JsonObject o when o["id"] is not null: raw.Add(o["id"].S() ?? ""); break;
                case JsonValue val when val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s): raw.Add(s.Trim()); break;
            }
        }
        Add(v);
        if (raw.Count == 0) throw new EngineFault($"عبارت تخصیص «{node.DisplayName}» کاربری برنگرداند.", "assignment");
        var ids = raw.Select(s => Guid.TryParse(s, out var g) ? g : (Guid?)null).Where(g => g is not null).Select(g => g!.Value).ToArray();
        var names = raw.Where(s => !Guid.TryParse(s, out _)).ToArray();
        var users = (await tx.Connection!.QueryAsync<Guid>(tx.Cmd("""
            select id from iam.users where (id = any(@ids) or username = any(@names::citext[])) and status = 'active' and deleted_at is null
            """, new { ids, names }, ct))).Distinct().ToArray();
        if (users.Length == 0) throw new EngineFault($"کاربر «{string.Join("، ", raw)}» برای «{node.DisplayName}» پیدا نشد.", "assignment");
        return users.Length == 1 ? AssignmentResult.To(users[0]) : new AssignmentResult(null, users, [], [], []);
    }

    /// <summary>Active users behind principals (groups nested, units, roles in units) — pools of round-robin and least-loaded.</summary>
    public static async Task<List<Guid>> ExpandUsers(NpgsqlTransaction tx, JsonArray principals, CancellationToken ct) =>
        await ExpandUsers(tx, Ids(principals, "user"), Ids(principals, "group"), Ids(principals, "org_unit"),
            principals.Where(p => p?["type"].S() == "role").Select(p => (p!["id"].G() ?? Guid.Empty, p["unitId"].G())).ToList(), 100_000, ct);

    /// <summary>Active users behind candidates: users, members of the groups (nested ones and rule-based ones too), people
    /// of the units, holders of the roles — each part at most <paramref name="limit"/>.</summary>
    public static async Task<List<Guid>> ExpandUsers(NpgsqlTransaction tx, Guid[] users, Guid[] groups, Guid[] units, List<(Guid Role, Guid? Unit)> roles, int limit, CancellationToken ct)
    {
        var c = tx.Connection!;
        var result = (await c.QueryAsync<Guid>(tx.Cmd("""
            with recursive g(id) as (
              select unnest(@groups::uuid[])
              union
              select gg.child_id from iam.group_groups gg join g on gg.parent_id = g.id)
            select u.id from iam.users u
            where u.status = 'active' and u.deleted_at is null and (
              u.id = any(@users)
              or u.org_unit_id = any(@units)
              or exists (select 1 from iam.group_members gm where gm.user_id = u.id and gm.group_id in (select id from g)
                         and (gm.expires_at is null or gm.expires_at > now())))
            limit @limit
            """, new { users, groups, units, limit }, ct))).ToHashSet();
        foreach (var (role, unit) in roles)
            foreach (var id in await c.QueryAsync<Guid>(tx.Cmd("""
                select ur.user_id from iam.user_roles ur join iam.users u on u.id = ur.user_id
                where ur.role_id = @role and (@unit::uuid is null or ur.org_unit_id = @unit or ur.org_unit_id is null)
                  and (ur.valid_to is null or ur.valid_to > now()) and u.status = 'active' and u.deleted_at is null
                limit @limit
                """, new { role, unit, limit }, ct)))
                result.Add(id);
        if (groups.Length > 0)
            foreach (var id in await DynamicMembers(tx, groups, limit, ct))
                result.Add(id);
        return [.. result];
    }

    private sealed class Person
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string? Title { get; set; }
        public string? EmployeeNo { get; set; }
        public Guid? ManagerId { get; set; }
        public Guid? OrgUnitId { get; set; }
        public JsonObject? Attributes { get; set; }
        public Guid[]? UnitPath { get; set; }
        public Guid[]? Groups { get; set; }
        public Guid[]? Roles { get; set; }
    }

    /// <summary>
    /// Active members of the rule-based (dynamic) groups among <paramref name="groups"/> and the groups nested in them, at
    /// most <paramref name="limit"/>. They are no rows of iam.group_members: as AccessService decides a person's groups,
    /// each rule is evaluated against the person — attributes, unit, title, manager, their own groups (with the groups
    /// those are nested in) and roles — and a broken rule matches nobody. Read only when such a group is involved.
    /// </summary>
    private static async Task<List<Guid>> DynamicMembers(NpgsqlTransaction tx, Guid[] groups, int limit, CancellationToken ct)
    {
        var c = tx.Connection!;
        var rules = (await c.QueryAsync<(Guid Id, JsonNode Rule)>(tx.Cmd("""
            with recursive g(id) as (
              select unnest(@groups::uuid[])
              union
              select gg.child_id from iam.group_groups gg join g on gg.parent_id = g.id)
            select gr.id, gr.rule from iam.groups gr
            where gr.id in (select id from g) and gr.kind = 'dynamic' and gr.rule is not null and gr.deleted_at is null
            """, new { groups }, ct))).ToList();
        if (rules.Count == 0) return [];
        var unitPaths = (await c.QueryAsync<(Guid Id, Guid[] Path)>(tx.Cmd("select id, path from iam.org_units", ct: ct))).ToDictionary(x => x.Id, x => x.Path);
        var people = await c.QueryAsync<Person>(tx.Cmd("""
            with recursive m(user_id, group_id) as (
              select gm.user_id, gm.group_id from iam.group_members gm join iam.groups gr on gr.id = gm.group_id and gr.deleted_at is null
              where gm.expires_at is null or gm.expires_at > now()
              union
              select m.user_id, gg.parent_id from iam.group_groups gg join m on gg.child_id = m.group_id),
            mg as (select user_id, array_agg(group_id) as groups from m group by user_id),
            mr as (select user_id, array_agg(distinct role_id) as roles from iam.user_roles where valid_to is null or valid_to > now() group by user_id)
            select u.id, u.username::text as username, u.title, u.employee_no, u.manager_id, u.org_unit_id, u.attributes,
                   ou.path as unit_path, mg.groups, mr.roles
            from iam.users u
            left join iam.org_units ou on ou.id = u.org_unit_id
            left join mg on mg.user_id = u.id
            left join mr on mr.user_id = u.id
            where u.status = 'active' and u.deleted_at is null
            """, ct: ct));
        var now = DateTime.UtcNow;
        var result = new List<Guid>();
        foreach (var p in people)
        {
            var who = new Raval.Core.Conditions.ConditionContext
            {
                UserId = p.Id, Username = p.Username, Title = p.Title, EmployeeNo = p.EmployeeNo, ManagerId = p.ManagerId, OrgUnitId = p.OrgUnitId,
                OrgUnitPath = p.UnitPath ?? [], Groups = p.Groups ?? [], Roles = p.Roles ?? [], Attributes = p.Attributes ?? new JsonObject(),
                NowUtc = now, UnitPaths = unitPaths,
            };
            if (!rules.Any(r => Member(r.Rule, who))) continue;
            result.Add(p.Id);
            if (result.Count >= limit) break;
        }
        return result;
    }

    private static bool Member(JsonNode rule, Raval.Core.Conditions.ConditionContext who)
    {
        try { return Raval.Core.Conditions.ConditionEvaluator.Evaluate(rule, _ => null, who); }
        catch { return false; } // a broken rule matches nobody (as in AccessService)
    }
}
