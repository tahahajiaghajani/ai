using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Conditions;
using Raval.Core.Data;

namespace Raval.Modules.Identity;

/// <summary>A side of a separation-of-duties rule: a business role, a group, or a permission level held on one securable.</summary>
public readonly record struct SodSide(string Type, Guid Id, Guid? SecurableId);

/// <summary>A separation-of-duties rule as the checks read it (<c>iam.sod_rules</c>).</summary>
public sealed class SodRule
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string LeftType { get; set; } = "";
    public Guid LeftId { get; set; }
    public string RightType { get; set; } = "";
    public Guid RightId { get; set; }
    public Guid? SecurableId { get; set; }
    public string Enforcement { get; set; } = "block";
    public string? Description { get; set; }

    public SodSide Left => new(LeftType, LeftId, LeftType == "level" ? SecurableId : null);
    public SodSide Right => new(RightType, RightId, RightType == "level" ? SecurableId : null);

    public const string Columns = "id, name, left_type, left_id, right_type, right_id, securable_id, enforcement, description";
}

/// <summary>
/// A group membership or a role holding left out of what people held before a change: renewing or extending it is
/// gaining it again, so the rules hold it to the same check as giving it (a holding in another unit, or a membership
/// through a nested group, still counts).
/// </summary>
public sealed record SodWithout(string Type, Guid Id, Guid? UnitId)
{
    public static SodWithout Membership(Guid groupId) => new("group", groupId, null);
    public static SodWithout Holding(Guid roleId, Guid? unitId) => new("role", roleId, unitId);
}

/// <summary>
/// What people hold of the sides the rules name, read in a fixed number of statements whatever the number of people
/// and rules (inside a transaction on its connection, so what it wrote counts). It mirrors the access engine
/// (<see cref="AccessService"/>), on the large side the way its containment measures are:
/// <list type="bullet">
/// <item>a business role: an unexpired holding of it, in any unit;</item>
/// <item>a group: an unexpired membership (the group not deleted), through nested groups too, or a dynamic group whose
/// rule takes the person in at some moment (<see cref="RuleChange.MayHold"/> over <see cref="PrincipalSet.RuleContext"/>),
/// with the groups it is nested in;</item>
/// <item>a permission level on a securable: every right of the level (its object rights, its global ones on the system
/// root only) given on the securable's ACL to the person — through a grant to them, a group, a unit, a business role in
/// the grant's scope or everyone (<see cref="AccessService.PrincipalMatches"/>) — whether or not its condition or start
/// date holds now, less what a deny takes away for good: no condition, started, no end, and reaching the person for good
/// (them, everyone, their unit, or a group or business role they hold without an end — not through a membership or a
/// holding that ends, nor a dynamic rule that may let them go at some moment: when that lapses the level is theirs, and
/// nothing checks a date passing). A system administrator's bypass of the ACLs is not counted: only what the ACL
/// gives.</item>
/// </list>
/// Deleted people hold nothing; disabled ones keep what they hold (enabling an account is not checked).
/// </summary>
public static class SodHoldings
{
    private sealed class PersonRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string? Title { get; set; }
        public string? EmployeeNo { get; set; }
        public Guid? ManagerId { get; set; }
        public Guid? OrgUnitId { get; set; }
        public JsonObject? Attributes { get; set; }
        public bool IsSystemAdmin { get; set; }
        public string Status { get; set; } = "active";
    }

    /// <summary>What each person of <paramref name="users"/> (null: everyone) holds of the sides of <paramref name="rules"/>;
    /// people not found are left out (they hold nothing).</summary>
    public static async Task<Dictionary<Guid, HashSet<SodSide>>> Load(Db db, IReadOnlyCollection<SodRule> rules, IReadOnlyCollection<Guid>? users,
        SodWithout? without, CancellationToken ct)
    {
        var result = new Dictionary<Guid, HashSet<SodSide>>();
        if (rules.Count == 0 || users is { Count: 0 }) return result;
        var all = users is null;
        var ids = (users ?? []).ToArray();
        var sides = rules.SelectMany(r => new[] { r.Left, r.Right }).ToHashSet();
        var namedGroups = sides.Where(s => s.Type == "group").Select(s => s.Id).ToHashSet();
        var namedRoles = sides.Where(s => s.Type == "role").Select(s => s.Id).ToHashSet();
        var levelSides = sides.Where(s => s.Type == "level" && s.SecurableId is not null).ToList();

        // level rules: the ACL each securable reads now, its unexpired assignments and the rights of the levels
        var aclOf = new Dictionary<Guid, Guid>();
        var grants = new Dictionary<Guid, List<AssignmentRow>>();
        var levelPerms = new Dictionary<Guid, long>();
        if (levelSides.Count > 0)
        {
            var securables = levelSides.Select(s => s.SecurableId!.Value).Distinct().ToArray();
            foreach (var (id, acl) in await db.Query<(Guid, Guid)>("select id, acl_id from iam.securables where id = any(@securables)", new { securables }, ct))
                aclOf[id] = acl;
            var acls = aclOf.Values.Distinct().ToArray();
            foreach (var a in await db.Query<AssignmentRow>("""
                select ra.id, ra.securable_id, ra.principal_type, ra.principal_id, ra.scope_unit_id, ra.include_descendants,
                       ra.permission_level_id, ra.effect, ra.condition, ra.row_filter, ra.valid_from, ra.valid_to, pl.permissions
                from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
                where ra.securable_id = any(@acls) and (ra.valid_to is null or ra.valid_to > now())
                """, new { acls }, ct))
            {
                if (!grants.TryGetValue(a.SecurableId, out var list)) grants[a.SecurableId] = list = [];
                list.Add(a);
            }
            var levels = levelSides.Select(s => s.Id).Distinct().ToArray();
            foreach (var (id, perms) in await db.Query<(Guid, long)>("select id, permissions from iam.permission_levels where id = any(@levels)", new { levels }, ct))
                levelPerms[id] = perms;
        }

        // groups: nesting, and the dynamic groups whose members (or the members of a group they are nested in) matter
        var parents = new Dictionary<Guid, List<Guid>>();
        foreach (var (child, parent) in await db.Query<(Guid, Guid)>("select child_id, parent_id from iam.group_groups", ct: ct))
        {
            if (!parents.TryGetValue(child, out var list)) parents[child] = list = [];
            list.Add(parent);
        }
        HashSet<Guid> Up(IEnumerable<Guid> start)
        {
            var seen = new HashSet<Guid>();
            var stack = new Stack<Guid>(start);
            while (stack.Count > 0)
            {
                var g = stack.Pop();
                if (!seen.Add(g)) continue;
                if (parents.TryGetValue(g, out var ps)) foreach (var p in ps) stack.Push(p);
            }
            return seen;
        }
        var watched = new HashSet<Guid>(namedGroups);
        foreach (var a in grants.Values.SelectMany(g => g))
            if (a.PrincipalType == "group" && a.PrincipalId is { } g) watched.Add(g);
        var dynamicGroups = new List<(Guid Id, JsonNode Rule, HashSet<Guid> Up)>();
        if (watched.Count > 0)
            foreach (var (id, rule) in await db.Query<(Guid, JsonNode)>("select id, rule from iam.groups where kind = 'dynamic' and rule is not null and deleted_at is null", ct: ct))
                if (Up([id]) is var up && up.Overlaps(watched)) dynamicGroups.Add((id, rule, up));

        var people = (await db.Query<PersonRow>("""
            select id, username::text as username, title, employee_no, manager_id, org_unit_id, attributes, is_system_admin, status
            from iam.users where deleted_at is null and (@all or id = any(@ids))
            """, new { all, ids }, ct)).ToList();
        if (people.Count == 0) return result;
        var unitPaths = (await db.Query<(Guid Id, Guid[] Path)>("select id, path from iam.org_units", ct: ct)).ToDictionary(x => x.Id, x => x.Path);
        // each membership and holding with whether it is for good (no end)
        var memberships = new Dictionary<Guid, List<(Guid Group, bool ForGood)>>();
        foreach (var (user, group, forGood) in await db.Query<(Guid, Guid, bool)>("""
            select gm.user_id, gm.group_id, gm.expires_at is null from iam.group_members gm join iam.groups g on g.id = gm.group_id and g.deleted_at is null
            where (gm.expires_at is null or gm.expires_at > now()) and (@all or gm.user_id = any(@ids))
            """, new { all, ids }, ct))
        {
            if (without is { Type: "group" } w && w.Id == group) continue;
            if (!memberships.TryGetValue(user, out var list)) memberships[user] = list = [];
            list.Add((group, forGood));
        }
        var holdings = new Dictionary<Guid, List<(PrincipalSet.RoleHolding Holding, bool ForGood)>>();
        foreach (var (user, role, unit, forGood) in await db.Query<(Guid, Guid, Guid?, bool)>("""
            select user_id, role_id, org_unit_id, valid_to is null from iam.user_roles where (valid_to is null or valid_to > now()) and (@all or user_id = any(@ids))
            """, new { all, ids }, ct))
        {
            if (without is { Type: "role" } w && w.Id == role && w.UnitId == unit) continue;
            if (!holdings.TryGetValue(user, out var list)) holdings[user] = list = [];
            list.Add((new PrincipalSet.RoleHolding(role, unit, unit is { } u && unitPaths.TryGetValue(u, out var path) ? path : []), forGood));
        }

        PrincipalSet Set(PersonRow person, HashSet<Guid> groups, List<PrincipalSet.RoleHolding> roles) => new()
        {
            UserId = person.Id,
            Username = person.Username,
            Title = person.Title,
            EmployeeNo = person.EmployeeNo,
            ManagerId = person.ManagerId,
            Active = person.Status == "active",
            IsSystemAdmin = person.IsSystemAdmin,
            OrgUnitId = person.OrgUnitId,
            OrgUnitPath = person.OrgUnitId is { } ou && unitPaths.TryGetValue(ou, out var op) ? op : [],
            Groups = [.. groups],
            StaticGroups = groups,
            Roles = roles,
            Attributes = person.Attributes ?? new JsonObject(),
            UnitPaths = unitPaths,
        };

        var now = DateTime.UtcNow;
        foreach (var person in people)
        {
            var links = memberships.GetValueOrDefault(person.Id) ?? [];
            var roles = holdings.GetValueOrDefault(person.Id) ?? [];
            var p = Set(person, Up(links.Select(l => l.Group)), [.. roles.Select(r => r.Holding)]);
            // what reaches them for good, for the denies: the memberships and holdings without an end
            var lasting = Set(person, Up(links.Where(l => l.ForGood).Select(l => l.Group)), [.. roles.Where(r => r.ForGood).Select(r => r.Holding)]);
            if (dynamicGroups.Count > 0)
            {
                ConditionContext ctx = p.RuleContext(now), after = lasting.RuleContext(now);
                foreach (var (_, rule, up) in dynamicGroups)
                {
                    bool takes, keeps;
                    // a rule the engine cannot evaluate takes nobody in (AccessService logs it)
                    try
                    {
                        takes = RuleChange.MayHold(rule, ctx);
                        // for good: at every moment, now and once what ends has ended
                        keeps = takes && RuleChange.MustHold(rule, ctx) && RuleChange.MustHold(rule, after);
                    }
                    catch (Exception) { takes = keeps = false; }
                    if (takes) p.Groups.UnionWith(up);
                    if (keeps) lasting.Groups.UnionWith(up);
                }
            }

            var held = new HashSet<SodSide>();
            foreach (var h in p.Roles)
                if (namedRoles.Contains(h.RoleId)) held.Add(new("role", h.RoleId, null));
            foreach (var g in p.Groups)
                if (namedGroups.Contains(g)) held.Add(new("group", g, null));
            Dictionary<Guid, long>? given = null;
            foreach (var side in levelSides)
            {
                var securable = side.SecurableId!.Value;
                if (!aclOf.TryGetValue(securable, out var acl) || !levelPerms.TryGetValue(side.Id, out var rights)) continue;
                given ??= [];
                if (!given.TryGetValue(acl, out var mine)) given[acl] = mine = Given(grants.GetValueOrDefault(acl) ?? [], p, lasting, now);
                var need = rights & (securable == WellKnown.SystemSecurable ? ~0L : Perms.ObjectMask);
                if (need != 0 && (mine & need) == need) held.Add(side);
            }
            result[person.Id] = held;
        }
        return result;
    }

    /// <summary>The rights an ACL gives the person (<paramref name="p"/>) at some moment: unexpired allows (conditions
    /// and start dates count as met) less the denies that always apply (no condition, started, no end) to what reaches
    /// them for good (<paramref name="lasting"/>).</summary>
    private static long Given(List<AssignmentRow> acl, PrincipalSet p, PrincipalSet lasting, DateTime now)
    {
        long allow = 0, deny = 0;
        foreach (var a in acl)
            if (a.Effect != "deny")
            {
                if (AccessService.PrincipalMatches(a, p)) allow |= a.Permissions;
            }
            else if (a.Condition is null && a.ValidTo is null && (a.ValidFrom is not { } from || from <= now) && AccessService.PrincipalMatches(a, lasting))
                deny |= a.Permissions;
        return allow & ~deny;
    }

    /// <summary>The rules broken by what <paramref name="held"/> holds.</summary>
    public static IEnumerable<SodRule> Broken(IEnumerable<SodRule> rules, HashSet<SodSide>? held) =>
        held is null ? [] : rules.Where(r => held.Contains(r.Left) && held.Contains(r.Right));
}
