using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Engine;

/// <summary>Who a task goes to: one assignee, or candidates who claim it (users, groups, units, roles in units).</summary>
/// <param name="Subjects">The people the step is about when its manager rule must not land on them (<c>skipSubject</c>):
/// neither the maker-checker's move nor a delegation hands the step to one of them, and the task keeps them
/// (<see cref="TaskRow.Subjects"/>) so that nothing later does either.</param>
public sealed record AssignmentResult(Guid? Assignee, Guid[] Users, Guid[] Groups, Guid[] Units, JsonArray Roles, Guid? DelegatedFrom = null, string? Note = null,
    Guid[]? Subjects = null)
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
    /// <summary>People the step is already known to be about (an escalation of a task: its <see cref="TaskRow.Subjects"/>),
    /// besides those its rule finds: no delegation is followed to them.</summary>
    public IReadOnlyCollection<Guid> Subjects { get; init; } = [];
    /// <summary>The engine's clock: whose working hours it is when a pool is narrowed to the people on duty.</summary>
    public DateTime Now { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Assignment rules of user tasks: user, candidates (users/groups/units — with their sub-units on request — and roles),
/// initiator, a role in a unit («رئیس شعبهٔ پرونده»: the unit from the initiator, a case variable or expression, or a
/// fixed unit, or the nearest unit of a kind above it), the initiator's manager, the manager of the previous performer,
/// the manager of a person a variable names, the manager chain N levels up, a unit's manager (the unit found the same
/// ways), an expression or a variable naming people, groups, units or roles, the lane's rule, round-robin, least-loaded,
/// skill-based («کارشناس با مهارت تحلیل اعتبار در سطح ۳ به بالا») and "same as step X". A manager rule with
/// <c>skipSubject</c> never lands on the person the step is about (<see cref="Subjects"/>): it goes on to the manager
/// above them. Round-robin, least-loaded and skill rules pick among the people who are available: not away (an active
/// out-of-office delegation), on duty now (their own working days and hours, else the organisation's) and under their
/// capacity — each filter only when it leaves someone; least-loaded weighs open tasks by priority and due date.
/// Out-of-office delegations (iam.delegations) are honoured and the maker-checker rule moves an approval away from an
/// excluded person to their manager.
/// </summary>
public sealed class AssignmentResolver(ExpressionEngine expressions, BusinessCalendar calendar)
{
    /// <summary>Most units a "with sub-units" candidate list may hold (a whole bank is a group or a role, not 5000 units).</summary>
    public const int MaxCandidateUnits = 1000;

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
        var subUnits = rule["includeSubUnits"].B();
        switch (kind)
        {
            case "user":
            case "candidates":
            {
                var users = Ids(principals, "user");
                var groups = Ids(principals, "group");
                var units = Ids(principals, "org_unit");
                var roles = principals.Where(p => p?["type"].S() == "role" && p["id"].G() is not null).Select(p => (p!["id"].G()!.Value, p["unitId"].G())).ToList();
                if (users.Length == 1 && groups.Length == 0 && units.Length == 0 && roles.Count == 0) return AssignmentResult.To(users[0]);
                var r = await Candidates(tx, users, groups, units, roles, subUnits, node, ct);
                if (r.Empty) throw new EngineFault($"برای «{node.DisplayName}» هیچ انجام‌دهنده‌ای انتخاب نشده است.", "assignment");
                return r;
            }
            case "initiator":
                return inst.InitiatorId is { } initiatorId ? AssignmentResult.To(initiatorId) : throw new EngineFault("این پرونده آغازگر ندارد.", "assignment");
            case "initiatorManager":
            {
                var init = inst.InitiatorId ?? throw new EngineFault("این پرونده آغازگر ندارد.", "assignment");
                return await ManagerOf(tx, init, ct) is { } m ? await NotTheSubject(ctx, rule, m, ct) : throw new EngineFault("برای آغازگر مدیری تعریف نشده است.", "assignment");
            }
            case "personManager":
            {
                var name = rule["variable"].S()?.Trim();
                if (string.IsNullOrEmpty(name)) throw new EngineFault("متغیری که شخص را نام می‌برد در قاعدهٔ تخصیص مشخص نیست.", "assignment");
                var people = await People(tx, JsonExt.Path(ctx.Vars, name), ct);
                if (people.Count == 0) throw new EngineFault($"متغیر «{name}» شخصی را نام نمی‌برد.", "assignment");
                if (people.Count > 1) throw new EngineFault($"متغیر «{name}» بیش از یک شخص را نام می‌برد؛ معلوم نیست مدیرِ کدام کار را بگیرد.", "assignment");
                return await ManagerOf(tx, people[0], ct) is { } m ? await NotTheSubject(ctx, rule, m, ct)
                    : throw new EngineFault($"برای شخصی که متغیر «{name}» نام می‌برد مدیری تعریف نشده است.", "assignment");
            }
            case "previousAssigneeManager":
            {
                var prev = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("""
                    select coalesce(on_behalf_of, completed_by) from bpm.tasks
                    where instance_id = @i and status = 'completed' and node_id <> @n and kind in ('user', 'approval', 'manual')
                    order by completed_at desc, id desc limit 1
                    """, new { i = inst.Id, n = node.Id }, ct));
                prev ??= inst.InitiatorId;
                if (prev is null) throw new EngineFault("مرحلهٔ پیشین انجام‌دهنده ندارد.", "assignment");
                return await ManagerOf(tx, prev.Value, ct) is { } m ? await NotTheSubject(ctx, rule, m, ct) : throw new EngineFault("برای انجام‌دهندهٔ مرحلهٔ پیشین مدیری تعریف نشده است.", "assignment");
            }
            case "managerChain":
            {
                var levels = Math.Clamp(rule["levels"].I() ?? 1, 1, 10);
                var current = inst.InitiatorId ?? throw new EngineFault("این پرونده آغازگر ندارد.", "assignment");
                for (var i = 0; i < levels; i++)
                    current = await ManagerOf(tx, current, ct) ?? throw new EngineFault($"زنجیرهٔ مدیران آغازگر به {levels} سطح نمی‌رسد.", "assignment");
                return await NotTheSubject(ctx, rule, current, ct);
            }
            case "unitManager":
            {
                // {unitId} alone (older models) is a fixed unit
                var unit = await UnitFor(ctx, rule, rule["unitFrom"].S() ?? (rule["unitId"] is null ? "initiator" : "fixed"), ct);
                if (rule["unitKind"].S() is { } unitKind)
                    unit = (await Chain(tx, unit.Id, ct)).FirstOrDefault(u => u.Kind == unitKind) is { Name: not null } k ? k
                        : throw new EngineFault($"«{unit.Name}» و واحدهای بالاتر آن واحدی از نوع «{unitKind}» ندارند.", "assignment");
                var head = await HeadOf(tx, unit.Id, ct) ?? throw new EngineFault($"برای واحد «{unit.Name}» مدیری تعریف نشده است.", "assignment");
                var subjects = await Subjects(ctx, rule, ct);
                if (!subjects.Contains(head)) return AssignmentResult.To(head) with { Subjects = Listed(subjects) };
                // the unit's head is the person the step is about: the head of the nearest unit above it who is someone
                // else (units above without a head are passed, as a person's manager is found)
                foreach (var above in (await Chain(tx, unit.Id, ct)).Skip(1))
                    if (await HeadOf(tx, above.Id, ct) is { } h && !subjects.Contains(h))
                        return AssignmentResult.To(h, AboveSubjectNote) with { Subjects = Listed(subjects) };
                throw new EngineFault($"رئیس واحد «{unit.Name}» خودِ {await NameOf(tx, head, ct)} است که این مرحله دربارهٔ اوست و بالاتر از این واحد رئیس دیگری نیست.", "assignment");
            }
            case "initiatorRole":
                return await RoleInUnit(ctx, rule, "initiator", ct);
            case "roleInUnit":
                return await RoleInUnit(ctx, rule, rule["unitFrom"].S() ?? "initiator", ct);
            case "expression":
            {
                JsonNode? v;
                try { v = expressions.Evaluate(rule["expression"].S() ?? "", ctx.Vars); }
                catch (ExpressionException e) { throw new EngineFault("عبارت تخصیص: " + e.Message, "assignment"); }
                return await FromValue(tx, v, node, subUnits, ct);
            }
            case "variable":
            {
                var name = rule["variable"].S() ?? "";
                return await FromValue(tx, JsonExt.Path(ctx.Vars, name), node, subUnits, ct);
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
                var pool = (await ExpandUsers(tx, principals, subUnits, ct)).Where(u => !Excluded(ctx, u)).ToList();
                if (pool.Count == 0) throw new EngineFault($"در فهرست انجام‌دهندگان «{node.DisplayName}» کاربر فعالی نیست.", "assignment");
                return AssignmentResult.To(await Pick(ctx, pool, kind, null, ct));
            }
            case "skill":
                return await Skill(ctx, rule, principals, subUnits, ct);
            case "sameAs":
            {
                var other = rule["nodeId"].S() ?? "";
                var who = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("""
                    select coalesce(on_behalf_of, completed_by, assignee_id) from bpm.tasks
                    where instance_id = @i and node_id = @n and status = 'completed'
                    order by completed_at desc, id desc limit 1
                    """, new { i = inst.Id, n = other }, ct));
                var name = ctx.Model.Nodes.TryGetValue(other, out var on) ? on.DisplayName : other;
                return who is { } w ? AssignmentResult.To(w) : throw new EngineFault($"مرحلهٔ «{name}» هنوز انجام نشده است.", "assignment");
            }
            default:
                throw new EngineFault($"قاعدهٔ تخصیص «{kind}» شناخته نیست.", "assignment");
        }
    }

    private static bool Excluded(AssignmentContext ctx, Guid user) => ctx.Approval && ctx.MakerChecker && ctx.Excluded.Contains(user);

    // ------------------------------------------------------------------------------------------ the person the step is about
    /// <summary>The note on a step a manager rule found above the person it is about.</summary>
    public const string AboveSubjectNote = "مدیرِ یافته‌شده خودِ شخصی بود که این مرحله دربارهٔ اوست؛ به مدیر بالاتر سپرده شد.";

    /// <summary>
    /// Whom a manager rule must not land on (<c>skipSubject</c>): the people the person variable <c>subjectVariable</c>
    /// names (a picker's value, an id or a username, or a list of them — none when it is empty: then nobody is skipped),
    /// else the case's initiator. Without <c>skipSubject</c>, nobody.
    /// </summary>
    private static async Task<HashSet<Guid>> Subjects(AssignmentContext ctx, JsonObject rule, CancellationToken ct)
    {
        if (!rule["skipSubject"].B()) return [];
        var name = rule["subjectVariable"].S()?.Trim();
        if (string.IsNullOrEmpty(name)) return ctx.Instance.InitiatorId is { } initiator ? [initiator] : [];
        return [.. await People(ctx.Tx, JsonExt.Path(ctx.Vars, name), ct)];
    }

    private static Guid[]? Listed(HashSet<Guid> subjects) => subjects.Count == 0 ? null : [.. subjects];

    /// <summary>
    /// The people a step is about (<see cref="Subjects"/>) by its assignment rule — the lane's when it has none — without
    /// resolving whom it goes to: for a task given to someone the rule did not choose (the case going back to a step, to the
    /// person who did it there), so that it keeps them as the rule's own assignment would. Null when the rule is no manager
    /// rule with <c>skipSubject</c> or names nobody.
    /// </summary>
    public static async Task<Guid[]?> SubjectsOf(AssignmentContext ctx, JsonObject? rule, CancellationToken ct, int depth = 0)
    {
        if ((rule is null || rule["rule"].S() == "lane") && depth < 3 && ctx.Node.Lane is { } laneId
            && ctx.Model.Lanes.TryGetValue(laneId, out var lane) && lane.Config["assignment"] is JsonObject laneRule && !ReferenceEquals(laneRule, rule))
            return await SubjectsOf(ctx, laneRule, ct, depth + 1);
        if (rule is null || !Linter.ManagerRules.Contains(rule["rule"].S() ?? "candidates")) return null;
        return Listed(await Subjects(ctx, rule, ct));
    }

    /// <summary>The manager a person-based rule found, or — when that is the person the step is about — the manager above
    /// them (<see cref="ManagerOf"/>), climbing while it is still one of them; nobody left is an assignment incident.</summary>
    private static async Task<AssignmentResult> NotTheSubject(AssignmentContext ctx, JsonObject rule, Guid manager, CancellationToken ct)
    {
        var subjects = await Subjects(ctx, rule, ct);
        if (!subjects.Contains(manager)) return AssignmentResult.To(manager) with { Subjects = Listed(subjects) };
        var current = manager;
        for (var i = 0; i < 20; i++)
        {
            if (await ManagerOf(ctx.Tx, current, ct) is not { } above) break;
            if (!subjects.Contains(above)) return AssignmentResult.To(above, AboveSubjectNote) with { Subjects = Listed(subjects) };
            current = above;
        }
        throw new EngineFault($"مدیرِ یافته‌شده خودِ {await NameOf(ctx.Tx, manager, ct)} است که این مرحله دربارهٔ اوست و مدیر بالاتری برای او تعریف نشده است.", "assignment");
    }

    /// <summary>The unit's head when they are active.</summary>
    private static async Task<Guid?> HeadOf(NpgsqlTransaction tx, Guid unitId, CancellationToken ct) =>
        await tx.Connection!.ExecuteScalarAsync<Guid?>(tx.Cmd("""
            select ou.manager_id from iam.org_units ou join iam.users u on u.id = ou.manager_id
            where ou.id = @unitId and ou.deleted_at is null and u.status = 'active' and u.deleted_at is null
            """, new { unitId }, ct));

    private static async Task<string> NameOf(NpgsqlTransaction tx, Guid userId, CancellationToken ct) =>
        $"«{await tx.Connection!.ExecuteScalarAsync<string?>(tx.Cmd("select display_name from iam.users where id = @userId", new { userId }, ct)) ?? userId.ToString()}»";

    /// <summary>The people a value names — a picker's {type: "user", id}, {id}, {username}, an id, a username or
    /// «user:…», or a list of them — whatever their status: a person who has left is still the one their clearance is
    /// about, and still has a manager.</summary>
    private static async Task<List<Guid>> People(NpgsqlTransaction tx, JsonNode? v, CancellationToken ct)
    {
        var ids = new List<Guid>();
        var names = new List<string>();
        void Text(string? s)
        {
            s = s?.Trim();
            if (s is not null && s.StartsWith("user:", StringComparison.OrdinalIgnoreCase)) s = s[5..].Trim();
            if (string.IsNullOrEmpty(s)) return;
            if (Guid.TryParse(s, out var g)) ids.Add(g);
            else names.Add(s);
        }
        void Add(JsonNode? x)
        {
            switch (x)
            {
                case JsonArray a: foreach (var i in a) Add(i); break;
                case JsonObject o when o["type"].S() is { } type && type != "user": break;
                case JsonObject o: Text((o["id"] ?? o["username"]).S()); break;
                case JsonValue: Text(x.S()); break;
            }
        }
        Add(v);
        if (ids.Count + names.Count == 0) return [];
        return (await tx.Connection!.QueryAsync<Guid>(tx.Cmd("""
            select id from iam.users where (id = any(@ids) or username = any(@names::citext[])) and deleted_at is null order by id
            """, new { ids = ids.ToArray(), names = names.ToArray() }, ct))).Distinct().ToList();
    }

    // ------------------------------------------------------------------------------------------ units
    /// <summary>A unit (not deleted) with its name and kind.</summary>
    private sealed record Unit(Guid Id, string Name, string Kind);

    /// <summary>The unit a rule speaks of: the case's (the initiator's unit when it started), a fixed one, or the one a
    /// case variable or an expression names (its id, code or name, or an object with one of them).</summary>
    private async Task<Unit> UnitFor(AssignmentContext ctx, JsonObject rule, string from, CancellationToken ct)
    {
        var tx = ctx.Tx;
        var c = tx.Connection!;
        switch (from)
        {
            case "initiator":
            {
                var initiator = ctx.Instance.InitiatorId;
                var unitId = ctx.Instance.OrgUnitId ?? (initiator is { } i
                    ? await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select org_unit_id from iam.users where id = @i", new { i }, ct))
                    : null);
                if (unitId is null) throw new EngineFault(initiator is null ? "این پرونده آغازگر ندارد." : "آغازگر پرونده در هیچ واحدی نیست.", "assignment");
                return await UnitById(tx, unitId.Value, ct) ?? throw new EngineFault("واحد آغازگر پرونده حذف شده است.", "assignment");
            }
            case "fixed":
            {
                var id = rule["unitId"].G() ?? throw new EngineFault("واحد قاعدهٔ تخصیص مشخص نیست.", "assignment");
                return await UnitById(tx, id, ct) ?? throw new EngineFault($"واحد «{rule["unitName"].S() ?? id.ToString()}» قاعدهٔ تخصیص حذف شده است.", "assignment");
            }
            case "variable":
            {
                var name = rule["unitVariable"].S();
                if (string.IsNullOrWhiteSpace(name)) throw new EngineFault("متغیر واحد در قاعدهٔ تخصیص مشخص نیست.", "assignment");
                return await UnitFromValue(tx, JsonExt.Path(ctx.Vars, name), $"متغیر «{name}»", ct);
            }
            case "expression":
            {
                JsonNode? v;
                try { v = expressions.Evaluate(rule["unitExpression"].S() ?? "", ctx.Vars); }
                catch (ExpressionException e) { throw new EngineFault("عبارت واحد در تخصیص: " + e.Message, "assignment"); }
                return await UnitFromValue(tx, v, "عبارت واحد", ct);
            }
            default:
                throw new EngineFault($"منبع واحد «{from}» در قاعدهٔ تخصیص شناخته نیست.", "assignment");
        }
    }

    private static async Task<Unit?> UnitById(NpgsqlTransaction tx, Guid id, CancellationToken ct) =>
        await tx.Connection!.QueryFirstOrDefaultAsync<Unit>(tx.Cmd("select id, name, kind from iam.org_units where id = @id and deleted_at is null", new { id }, ct));

    /// <summary>A unit named by a value: its id, its code or its name (a name two units share is refused), or an object
    /// holding one of them ({id}, {code}, {name}, a picker's {type: "org_unit", id}).</summary>
    private static async Task<Unit> UnitFromValue(NpgsqlTransaction tx, JsonNode? v, string source, CancellationToken ct)
    {
        var text = v switch
        {
            JsonObject o => (o["id"] ?? o["code"] ?? o["name"]).S(),
            JsonValue => v.S(),
            _ => null,
        };
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) throw new EngineFault($"{source} واحدی را نام نمی‌برد.", "assignment");
        var rows = (await tx.Connection!.QueryAsync<(Guid Id, string Name, string Kind, int Rank)>(tx.Cmd("""
            select id, name, kind, case when id = @id then 0 when code = @text then 1 else 2 end as rank from iam.org_units
            where deleted_at is null and (id = @id or code = @text or core.fa_normalize(name) = core.fa_normalize(@text))
            order by rank limit 3
            """, new { id = Guid.TryParse(text, out var g) ? g : (Guid?)null, text }, ct))).ToList();
        if (rows.Count == 0) throw new EngineFault($"واحد «{text}» ({source}) پیدا نشد.", "assignment");
        if (rows[0].Rank == 2 && rows.Count > 1) throw new EngineFault($"چند واحد به نام «{text}» هست ({source})؛ کد یا شناسهٔ واحد را به کار ببرید.", "assignment");
        return new Unit(rows[0].Id, rows[0].Name, rows[0].Kind);
    }

    /// <summary>The unit and its ancestors, nearest first.</summary>
    private static async Task<List<Unit>> Chain(NpgsqlTransaction tx, Guid unitId, CancellationToken ct)
    {
        var chain = (await tx.Connection!.QueryAsync<Unit>(tx.Cmd("""
            select ou.id, ou.name, ou.kind from iam.org_units me
            cross join lateral unnest(me.path) with ordinality as p(id, ord)
            join iam.org_units ou on ou.id = p.id
            where me.id = @unitId order by p.ord desc
            """, new { unitId }, ct))).ToList();
        if (chain.Count == 0 && await UnitById(tx, unitId, ct) is { } self) chain.Add(self);
        return chain;
    }

    /// <summary>The units and every unit below them (not deleted), at most <paramref name="limit"/>.</summary>
    private static async Task<Guid[]> WithSubUnits(NpgsqlTransaction tx, Guid[] units, int limit, CancellationToken ct)
    {
        if (units.Length == 0) return units;
        var all = (await tx.Connection!.QueryAsync<Guid>(tx.Cmd("""
            select id from iam.org_units where path && @units and deleted_at is null order by array_length(path, 1), id limit @limit
            """, new { units, limit = limit + 1 }, ct))).ToList();
        if (all.Count > limit)
            throw new EngineFault($"این واحدها با زیرواحدها بیش از {limit} واحد می‌شوند؛ به جای آن یک گروه یا سمت انتخاب کنید.", "assignment");
        return [.. all.Union(units)];
    }

    /// <summary>Candidates of a queue; with <paramref name="subUnits"/> a unit (and a role in a unit) stands for the
    /// unit and every unit below it, written out on the task as the units (and role keys) whose people see it.</summary>
    private static async Task<AssignmentResult> Candidates(NpgsqlTransaction tx, Guid[] users, Guid[] groups, Guid[] units, List<(Guid Role, Guid? Unit)> roles,
        bool subUnits, FlowNode node, CancellationToken ct)
    {
        if (subUnits) units = await WithSubUnits(tx, units, MaxCandidateUnits, ct);
        var roleList = new JsonArray();
        foreach (var (role, unit) in roles.Distinct())
        {
            Guid?[] scopes = unit is { } u && subUnits ? [.. (await WithSubUnits(tx, [u], MaxCandidateUnits, ct)).Select(x => (Guid?)x)] : [unit];
            foreach (var s in scopes) roleList.Add(new JsonObject { ["roleId"] = role.ToString(), ["unitId"] = s?.ToString() });
        }
        return new AssignmentResult(null, users.Distinct().ToArray(), groups.Distinct().ToArray(), units.Distinct().ToArray(), roleList);
    }

    /// <summary>
    /// A role in a unit: the unit comes from the case's initiator, a variable, an expression or is fixed; with a unit
    /// kind the nearest unit of that kind at or above it, else the unit itself and then the units above it, nearest
    /// first. With sub-units the holders in that one unit's subtree count. One holder gets the task; several share it as
    /// a queue of that role (or, with pick = leastLoaded, the least loaded available one gets it).
    /// </summary>
    private async Task<AssignmentResult> RoleInUnit(AssignmentContext ctx, JsonObject rule, string from, CancellationToken ct)
    {
        var c = ctx.Tx.Connection!;
        var tx = ctx.Tx;
        var roleId = rule["roleId"].G() ?? throw new EngineFault("سمت قاعدهٔ تخصیص مشخص نیست.", "assignment");
        var roleName = await c.ExecuteScalarAsync<string?>(tx.Cmd("select name from iam.roles where id = @roleId", new { roleId }, ct))
            ?? throw new EngineFault($"سمت «{rule["roleName"].S() ?? roleId.ToString()}» قاعدهٔ تخصیص حذف شده است.", "assignment");
        var unitKind = rule["unitKind"].S();
        var subUnits = rule["includeSubUnits"].B();
        var leastLoaded = rule["pick"].S() == "leastLoaded";
        var start = await UnitFor(ctx, rule, from, ct);
        var chain = await Chain(tx, start.Id, ct);
        var units = unitKind is null ? chain : chain.Where(x => x.Kind == unitKind).Take(1).ToList();
        if (units.Count == 0) throw new EngineFault($"«{start.Name}» و واحدهای بالاتر آن واحدی از نوع «{unitKind}» ندارند.", "assignment");
        if (subUnits) units = units.Take(1).ToList();
        foreach (var unit in units)
        {
            var holders = (await c.QueryAsync<(Guid User, Guid Unit)>(tx.Cmd($"""
                select distinct ur.user_id, ur.org_unit_id from iam.user_roles ur join iam.users u on u.id = ur.user_id
                where ur.role_id = @roleId and {(subUnits ? "ur.org_unit_id in (select id from iam.org_units where path && array[@unit]::uuid[] and deleted_at is null)" : "ur.org_unit_id = @unit")}
                  and (ur.valid_to is null or ur.valid_to > now()) and u.status = 'active' and u.deleted_at is null
                """, new { roleId, unit = unit.Id }, ct))).ToList();
            var people = holders.Select(h => h.User).Distinct().ToList();
            if (people.Count == 1) return AssignmentResult.To(people[0]);
            if (people.Count > 1)
            {
                var pool = people.Where(p => !Excluded(ctx, p)).ToList();
                if (leastLoaded && pool.Count > 0) return AssignmentResult.To(await Pick(ctx, pool, "leastLoaded", null, ct));
                return new AssignmentResult(null, [], [], [], new JsonArray(holders.Select(h => h.Unit).Distinct()
                    .Select(u => (JsonNode?)new JsonObject { ["roleId"] = roleId.ToString(), ["unitId"] = u.ToString() }).ToArray()));
            }
        }
        var where = subUnits ? $"«{units[0].Name}» و زیرواحدهایش" : unitKind is null ? $"«{start.Name}» و واحدهای بالاتر آن" : $"«{units[0].Name}»";
        throw new EngineFault($"هیچ‌کس سمت «{roleName}» را در {where} ندارد.", "assignment");
    }

    // ------------------------------------------------------------------------------------------ skills
    /// <summary>
    /// People with every listed skill at its minimum level (within the rule's principals when it names any), then the
    /// least-loaded available one (stronger skills break ties) — or, with pick = queue, all of them as candidates.
    /// </summary>
    private async Task<AssignmentResult> Skill(AssignmentContext ctx, JsonObject rule, JsonArray principals, bool subUnits, CancellationToken ct)
    {
        var tx = ctx.Tx;
        var c = tx.Connection!;
        var node = ctx.Node;
        var wanted = (rule["skills"] as JsonArray ?? []).Select(x => (Id: x?["skillId"].G(), Min: Math.Clamp(x?["minLevel"].I() ?? 1, 1, 5)))
            .Where(x => x.Id is not null).GroupBy(x => x.Id!.Value).Select(g => (Id: g.Key, Min: g.Max(x => x.Min))).ToList();
        if (wanted.Count == 0) throw new EngineFault($"برای «{node.DisplayName}» مهارتی انتخاب نشده است.", "assignment");
        var ids = wanted.Select(w => w.Id).ToArray();
        var known = (await c.QueryAsync<(Guid Id, string Name)>(tx.Cmd("select id, name from iam.skills where id = any(@ids) and deleted_at is null", new { ids }, ct)))
            .ToDictionary(x => x.Id, x => x.Name);
        if (ids.FirstOrDefault(i => !known.ContainsKey(i)) is var gone && gone != Guid.Empty)
            throw new EngineFault($"مهارت «{(rule["skills"] as JsonArray)?.FirstOrDefault(x => x?["skillId"].G() == gone)?["name"].S() ?? gone.ToString()}» در فهرست مهارت‌ها نیست.", "assignment");
        var levels = (await c.QueryAsync<(Guid User, int Level)>(tx.Cmd("""
            select us.user_id, sum(us.level)::int from iam.user_skills us
            join unnest(@ids::uuid[], @mins::int[]) as w(skill_id, min_level) on w.skill_id = us.skill_id and us.level >= w.min_level
            join iam.users u on u.id = us.user_id and u.status = 'active' and u.deleted_at is null
            group by us.user_id having count(*) = @n
            """, new { ids, mins = wanted.Select(w => w.Min).ToArray(), n = wanted.Count }, ct))).ToDictionary(x => x.User, x => x.Level);
        IEnumerable<Guid> pool = levels.Keys;
        if (principals.Count > 0) pool = pool.Intersect(await ExpandUsers(tx, principals, subUnits, ct));
        var people = pool.Where(u => !Excluded(ctx, u)).ToList();
        if (people.Count == 0)
        {
            var need = string.Join("، ", wanted.Select(w => $"«{known[w.Id]}» سطح {Digits(w.Min)} یا بالاتر"));
            throw new EngineFault($"کسی با مهارت {need}{(principals.Count > 0 ? " در فهرست انجام‌دهندگان" : "")} برای «{node.DisplayName}» پیدا نشد.", "assignment");
        }
        if (rule["pick"].S() == "queue" && people.Count > 1)
            return new AssignmentResult(null, [.. people.OrderBy(p => p)], [], [], []);
        return AssignmentResult.To(await Pick(ctx, people, "leastLoaded", levels, ct));
    }

    private static string Digits(int n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    // ------------------------------------------------------------------------------------------ availability and load
    /// <summary>What the pickers know of a person: weighted open work, whether they are away, their work profile.</summary>
    public sealed class Load
    {
        public Guid Id { get; set; }
        public double Weight { get; set; }
        public int Open { get; set; }
        public bool Away { get; set; }
        public int? Capacity { get; set; }
        public short[]? WorkDays { get; set; }
        public string? WorkStart { get; set; }
        public string? WorkEnd { get; set; }
    }

    /// <summary>
    /// Load of each person: their open and waiting tasks, each weighing 1 (a task waiting for information ½), scaled by its
    /// priority (−2 … 4 → ×0.5 … ×2) plus 1 when it is overdue and ½ when it falls due within a day; whether an active
    /// out-of-office delegation that covers this process stands for them now; and their work profile.
    /// </summary>
    public static async Task<List<Load>> Loads(NpgsqlTransaction tx, IReadOnlyCollection<Guid> pool, ProcessRow process, DateTime now, CancellationToken ct) =>
        (await tx.Connection!.QueryAsync<Load>(tx.Cmd("""
            select p.id, coalesce(l.weight, 0)::float8 as weight, coalesce(l.open, 0)::int as open,
              exists (select 1 from iam.delegations d join iam.users du on du.id = d.to_user
                      where d.from_user = p.id and d.revoked_at is null and d.valid_from <= now() and d.valid_to > now()
                        and du.status = 'active' and du.deleted_at is null
                        and (coalesce((d.scope->>'all')::boolean, false)
                             or jsonb_exists(coalesce(d.scope->'processes', '[]'::jsonb), @key) or jsonb_exists(coalesce(d.scope->'processes', '[]'::jsonb), @pid))) as away,
              wp.capacity, wp.work_days, wp.work_start, wp.work_end
            from unnest(@pool::uuid[]) as p(id)
            left join lateral (
              select count(*) as open,
                     sum((case when t.status = 'waiting' then 0.5 else 1 end) * (1 + 0.25 * greatest(-2, least(4, t.priority)))
                         + case when t.due_at is null then 0 when t.due_at < @now then 1 when t.due_at < @now + interval '1 day' then 0.5 else 0 end) as weight
              from bpm.tasks t where t.assignee_id = p.id and t.status in ('open', 'waiting')) l on true
            left join iam.work_profiles wp on wp.user_id = p.id
            """, new { pool = pool.Distinct().ToArray(), key = process.Key, pid = process.Id.ToString(), now }, ct))).ToList();

    /// <summary>Whether a person is on duty at <paramref name="utc"/>: their own working days and hours when their
    /// profile has them (a start after the end is a shift that runs past midnight), else the organisation's; the
    /// organisation's holidays count for everyone.</summary>
    public static bool OnDuty(DateTime utc, short[]? days, string? start, string? end, CalendarSnapshot org)
    {
        var hasHours = TimeSpan.TryParse(start, System.Globalization.CultureInfo.InvariantCulture, out var s)
                       & TimeSpan.TryParse(end, System.Globalization.CultureInfo.InvariantCulture, out var e);
        if (days is null && !hasHours) return org.IsWorkingTime(utc);
        if (!hasHours)
        {
            if (org.Continuous) (s, e) = (TimeSpan.Zero, TimeSpan.Zero);
            else (s, e) = (org.Start, org.End);
        }
        var local = Jalali.ToTehran(utc);
        bool Day(DateTime d) => (days is null ? org.WorkDays[CalendarSnapshot.JalaliWeekday(d)] : days.Contains((short)CalendarSnapshot.JalaliWeekday(d)))
                                && !org.Holidays.Contains(DateOnly.FromDateTime(d));
        var t = local.TimeOfDay;
        if (s == e) return Day(local);
        if (s < e) return Day(local) && t >= s && t < e;
        return t >= s ? Day(local) : t < e && Day(local.AddDays(-1));
    }

    /// <summary>
    /// The pool narrowed to the people available now — not away, on duty, under their capacity — each step only when it
    /// leaves someone (when everyone is off, the work still goes to someone and waits for them).
    /// </summary>
    public static List<Load> Available(List<Load> pool, DateTime now, CalendarSnapshot calendar)
    {
        var list = pool;
        foreach (var keep in new Func<Load, bool>[]
                 {
                     p => !p.Away,
                     p => OnDuty(now, p.WorkDays, p.WorkStart, p.WorkEnd, calendar),
                     p => p.Capacity is not { } cap || p.Open < cap,
                 })
        {
            var next = list.Where(keep).ToList();
            if (next.Count > 0) list = next;
        }
        return list;
    }

    /// <summary>Round-robin over the available people (in a stable order), or the least loaded of them — fewer open
    /// tasks, then the higher skill level (skill rule), then a stable order break the ties.</summary>
    private async Task<Guid> Pick(AssignmentContext ctx, List<Guid> pool, string how, IReadOnlyDictionary<Guid, int>? levels, CancellationToken ct)
    {
        if (pool.Count == 1) return pool[0];
        var available = Available(await Loads(ctx.Tx, pool, ctx.Process, ctx.Now, ct), ctx.Now, await calendar.Snapshot(ct));
        if (how == "roundRobin")
        {
            var ordered = available.Select(p => p.Id).OrderBy(u => u).ToList();
            var n = await ctx.Tx.Connection!.ExecuteScalarAsync<long>(ctx.Tx.Cmd("""
                insert into core.counters (scope, value) values (@s, 1)
                on conflict (scope) do update set value = core.counters.value + 1 returning value
                """, new { s = $"bpm:rr:{ctx.Process.Id}:{ctx.Node.Id}" }, ct));
            return ordered[(int)((n - 1) % ordered.Count)];
        }
        return available.OrderBy(p => Math.Round(p.Weight, 6)).ThenBy(p => p.Open).ThenByDescending(p => levels?.GetValueOrDefault(p.Id) ?? 0).ThenBy(p => p.Id).First().Id;
    }

    // ------------------------------------------------------------------------------------------ values naming principals
    private static Guid[] Ids(JsonArray principals, string type) =>
        principals.Where(p => p?["type"].S() == type).Select(p => p!["id"].G()).Where(g => g is not null).Select(g => g!.Value).Distinct().ToArray();

    /// <summary>
    /// Who a value from an expression or a variable names: a user (id or username), a group ("group:نام" or its id), a unit
    /// ("unit:کد" or its id), a role ("role:کد" anywhere, "role:کد@کد-واحد" in a unit, or its id), a picker's object
    /// ({type, id[, unitId]}), {id}/{username}, or a list of them. A bare id is looked up as a user, then a group, a unit
    /// and a role. One user gets the task; anything else becomes the candidates (units with their sub-units on request).
    /// </summary>
    private static async Task<AssignmentResult> FromValue(NpgsqlTransaction tx, JsonNode? v, FlowNode node, bool subUnits, CancellationToken ct)
    {
        var items = new List<(string Type, string Text, string? Unit)>();
        void Add(JsonNode? x)
        {
            switch (x)
            {
                case JsonArray a: foreach (var i in a) Add(i); break;
                case JsonObject o when o["type"].S() is { } type && (o["id"] ?? o["code"] ?? o["username"] ?? o["name"]).S() is { } id:
                    items.Add((type == "unit" ? "org_unit" : type, id.Trim(), o["unitId"].S() ?? o["unitCode"].S())); break;
                case JsonObject o when o["username"].S() is { } un: items.Add(("user", un.Trim(), null)); break;
                case JsonObject o when o["id"].S() is { } oid: items.Add(("any", oid.Trim(), null)); break;
                case JsonValue val when val.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s):
                {
                    s = s.Trim();
                    var colon = s.IndexOf(':');
                    var prefix = colon > 0 ? s[..colon].ToLowerInvariant() : null;
                    if (prefix is "user" or "group" or "unit" or "role")
                    {
                        var rest = s[(colon + 1)..].Trim();
                        string? unit = null;
                        if (prefix == "role" && rest.LastIndexOf('@') is var at and > 0) (rest, unit) = (rest[..at].Trim(), rest[(at + 1)..].Trim());
                        items.Add((prefix == "unit" ? "org_unit" : prefix, rest, unit));
                    }
                    else items.Add((Guid.TryParse(s, out _) ? "any" : "user", s, null));
                    break;
                }
            }
        }
        Add(v);
        if (items.Count == 0) throw new EngineFault($"عبارت تخصیص «{node.DisplayName}» کاربری برنگرداند.", "assignment");
        var c = tx.Connection!;
        string[] Texts(params string[] types) => items.Where(i => types.Contains(i.Type)).Select(i => i.Text).Distinct().ToArray();
        Guid[] GuidsOf(string[] texts) => texts.Select(t => Guid.TryParse(t, out var g) ? g : (Guid?)null).Where(g => g is not null).Select(g => g!.Value).ToArray();
        var userTexts = Texts("user", "any");
        var users = (await c.QueryAsync<Guid>(tx.Cmd("""
            select id from iam.users where (id = any(@ids) or username = any(@names::citext[])) and status = 'active' and deleted_at is null
            """, new { ids = GuidsOf(userTexts), names = Texts("user").Where(t => !Guid.TryParse(t, out _)).ToArray() }, ct))).Distinct().ToList();
        var groupTexts = Texts("group", "any");
        var groups = (await c.QueryAsync<Guid>(tx.Cmd("""
            select id from iam.groups where (id = any(@ids) or core.fa_normalize(name) = any(select core.fa_normalize(x) from unnest(@names::text[]) x)) and deleted_at is null
            """, new { ids = GuidsOf(groupTexts), names = Texts("group") }, ct))).Distinct().ToList();
        var unitTexts = Texts("org_unit", "any");
        var units = (await c.QueryAsync<Guid>(tx.Cmd("""
            select id from iam.org_units where (id = any(@ids) or code = any(@codes)) and deleted_at is null
            """, new { ids = GuidsOf(unitTexts), codes = Texts("org_unit") }, ct))).Distinct().ToList();
        var roleItems = items.Where(i => i.Type is "role" or "any").ToList();
        var roleIds = (await c.QueryAsync<(Guid Id, string Code)>(tx.Cmd("""
            select id, code from iam.roles where id = any(@ids) or code = any(@codes)
            """, new { ids = GuidsOf(roleItems.Select(i => i.Text).ToArray()), codes = roleItems.Where(i => i.Type == "role").Select(i => i.Text).ToArray() }, ct))).ToList();
        var roles = new List<(Guid Role, Guid? Unit)>();
        foreach (var i in roleItems)
        {
            var role = roleIds.FirstOrDefault(r => Guid.TryParse(i.Text, out var rid) ? r.Id == rid : r.Code == i.Text);
            if (role.Code is null) continue;
            // an id that is a user's, a group's or a unit's was meant as that, not as a role
            if (i.Type == "any" && Guid.TryParse(i.Text, out var g) && (users.Contains(g) || groups.Contains(g) || units.Contains(g))) continue;
            Guid? unit = null;
            if (i.Unit is { } u)
            {
                unit = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select id from iam.org_units where (id = @id or code = @u) and deleted_at is null limit 1",
                    new { id = Guid.TryParse(u, out var ug) ? ug : (Guid?)null, u }, ct));
                if (unit is null) throw new EngineFault($"واحد «{u}» در «{i.Text}@{u}» برای «{node.DisplayName}» پیدا نشد.", "assignment");
            }
            roles.Add((role.Id, unit));
        }
        // a bare id names one thing: the first kind it belongs to
        groups.RemoveAll(users.Contains);
        units.RemoveAll(u => users.Contains(u) || groups.Contains(u));
        if (users.Count + groups.Count + units.Count + roles.Count == 0)
            throw new EngineFault($"«{string.Join("، ", items.Select(i => i.Text))}» برای «{node.DisplayName}» کاربر، گروه، واحد یا سمتی نیست.", "assignment");
        if (users.Count == 1 && groups.Count + units.Count + roles.Count == 0) return AssignmentResult.To(users[0]);
        return await Candidates(tx, [.. users], [.. groups], [.. units], roles, subUnits, node, ct);
    }

    /// <summary>Active users behind principals (groups nested, units, roles in units) — pools of round-robin, least-loaded
    /// and skill rules; with <paramref name="subUnits"/> the people of the units below the named ones too.</summary>
    public static async Task<List<Guid>> ExpandUsers(NpgsqlTransaction tx, JsonArray principals, CancellationToken ct) =>
        await ExpandUsers(tx, principals, false, ct);

    public static async Task<List<Guid>> ExpandUsers(NpgsqlTransaction tx, JsonArray principals, bool subUnits, CancellationToken ct) =>
        await ExpandUsers(tx, Ids(principals, "user"), Ids(principals, "group"), Ids(principals, "org_unit"),
            principals.Where(p => p?["type"].S() == "role").Select(p => (p!["id"].G() ?? Guid.Empty, p["unitId"].G())).ToList(), 100_000, ct, subUnits);

    /// <summary>Active users behind candidates: users, members of the groups (nested ones and rule-based ones too), people
    /// of the units (and of the units below them with <paramref name="subUnits"/>), holders of the roles — each part at most
    /// <paramref name="limit"/>.</summary>
    public static async Task<List<Guid>> ExpandUsers(NpgsqlTransaction tx, Guid[] users, Guid[] groups, Guid[] units, List<(Guid Role, Guid? Unit)> roles, int limit,
        CancellationToken ct, bool subUnits = false)
    {
        var c = tx.Connection!;
        var unitClause = subUnits
            ? "u.org_unit_id in (select ou.id from iam.org_units ou where ou.path && @units and ou.deleted_at is null)"
            : "u.org_unit_id = any(@units)";
        var result = (await c.QueryAsync<Guid>(tx.Cmd($"""
            with recursive g(id) as (
              select unnest(@groups::uuid[])
              union
              select gg.child_id from iam.group_groups gg join g on gg.parent_id = g.id)
            select u.id from iam.users u
            where u.status = 'active' and u.deleted_at is null and (
              u.id = any(@users)
              or {unitClause}
              or exists (select 1 from iam.group_members gm where gm.user_id = u.id and gm.group_id in (select id from g)
                         and (gm.expires_at is null or gm.expires_at > now())))
            limit @limit
            """, new { users, groups, units, limit }, ct))).ToHashSet();
        var roleUnit = subUnits
            ? "ur.org_unit_id in (select ou.id from iam.org_units ou where ou.path && array[@unit]::uuid[] and ou.deleted_at is null)"
            : "ur.org_unit_id = @unit";
        foreach (var (role, unit) in roles)
            foreach (var id in await c.QueryAsync<Guid>(tx.Cmd($"""
                select ur.user_id from iam.user_roles ur join iam.users u on u.id = ur.user_id
                where ur.role_id = @role and (@unit::uuid is null or {roleUnit} or ur.org_unit_id is null)
                  and (ur.valid_to is null or ur.valid_to > now()) and u.status = 'active' and u.deleted_at is null
                limit @limit
                """, new { role, unit, limit }, ct)))
                result.Add(id);
        if (groups.Length > 0)
            foreach (var id in await DynamicMembers(tx, groups, limit, ct))
                result.Add(id);
        return [.. result];
    }

    private async Task<AssignmentResult> PostProcess(AssignmentContext ctx, AssignmentResult r, CancellationToken ct)
    {
        if (r.Assignee is not { } assignee) return r;
        string? note = r.Note;
        // the person the step is about (a manager rule with skipSubject, or a task's own) gets it neither way
        HashSet<Guid> subjects = [.. r.Subjects ?? [], .. ctx.Subjects];
        // maker-checker: an excluded person never gets an approval step; it goes one level up (past the person it is about)
        if (ctx.Approval && ctx.MakerChecker && ctx.Excluded.Contains(assignee))
        {
            var manager = await ManagerOf(ctx.Tx, assignee, ct);
            for (var i = 0; i < 20 && manager is { } s && subjects.Contains(s); i++) manager = await ManagerOf(ctx.Tx, s, ct);
            if (manager is { } m && !ctx.Excluded.Contains(m) && !subjects.Contains(m))
            {
                assignee = m;
                note = "به دلیل اصل چهار چشم به مدیر بالاتر سپرده شد.";
            }
        }
        // out-of-office delegation: never followed to, nor through, the person the step is about (their own deputy would hold
        // their step), nor from them (a target naming them is refused as it is: their deputy would act for them on it)
        if (subjects.Contains(assignee)) return r with { Assignee = assignee, Note = note };
        var (to, from) = await Delegate(ctx.Tx, assignee, ctx.Process, ct, subjects);
        if (to != assignee && !(ctx.Approval && ctx.MakerChecker && ctx.Excluded.Contains(to)) && !subjects.Contains(to))
            return r with { Assignee = to, DelegatedFrom = from, Note = note ?? "به جانشین سپرده شد." };
        return r with { Assignee = assignee, Note = note };
    }

    /// <summary>Follows active delegations (at most three hops): the person who acts for <paramref name="user"/> now. The
    /// chain stops before anyone of <paramref name="stopAt"/> (the people a step is about): the last person before them
    /// keeps it.</summary>
    public static async Task<(Guid To, Guid? From)> Delegate(NpgsqlTransaction tx, Guid user, ProcessRow process, CancellationToken ct,
        IReadOnlyCollection<Guid>? stopAt = null)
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
                order by d.created_at desc, d.id desc limit 1
                """, new { current, key = process.Key, pid = process.Id.ToString() }, ct));
            if (next is null || next == user || stopAt?.Contains(next.Value) == true) break;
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
