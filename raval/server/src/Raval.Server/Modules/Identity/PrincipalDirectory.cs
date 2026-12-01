using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Conditions;
using Raval.Core.Data;

namespace Raval.Modules.Identity;

/// <summary>
/// The other direction of access decisions: which people are behind a principal (group with nested and dynamic
/// members, org unit subtree, business role in a unit) and who holds a permission on a securable. Mirrors the
/// semantics of <see cref="AccessService"/>: a group's members are its direct members, the members of its child
/// groups (recursively) and, for a dynamic group, the people its rule matches (evaluated over the static groups).
/// </summary>
public sealed class PrincipalDirectory(Db db, AccessService access, ILogger<PrincipalDirectory> log)
{
    private sealed class CtxRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public Guid? OrgUnitId { get; set; }
        public Guid[]? Path { get; set; }
        public JsonObject? Attributes { get; set; }
        public Guid[]? Roles { get; set; }
    }

    /// <summary>Static group memberships (direct + nested parents, unexpired) of active people.</summary>
    public async Task<Dictionary<Guid, HashSet<Guid>>> StaticGroups(IReadOnlyCollection<Guid>? users = null, CancellationToken ct = default)
    {
        var rows = await db.Query<(Guid UserId, Guid GroupId)>("""
            with recursive m(user_id, group_id) as (
              select gm.user_id, gm.group_id
              from iam.group_members gm join iam.groups g on g.id = gm.group_id and g.deleted_at is null
              where (gm.expires_at is null or gm.expires_at > now()) and (@all or gm.user_id = any(@users))
              union
              select m.user_id, gg.parent_id from iam.group_groups gg join m on gg.child_id = m.group_id)
            select user_id, group_id from m
            """, new { all = users is null, users = (users ?? []).ToArray() }, ct);
        var map = new Dictionary<Guid, HashSet<Guid>>();
        foreach (var (u, g) in rows)
        {
            if (!map.TryGetValue(u, out var set)) map[u] = set = [];
            set.Add(g);
        }
        return map;
    }

    /// <summary>Condition contexts of active people as the access engine builds them (before dynamic groups are added).</summary>
    public async Task<List<ConditionContext>> Contexts(IReadOnlyCollection<Guid>? users = null, CancellationToken ct = default)
    {
        var rows = await db.Query<CtxRow>("""
            select u.id, u.username::text as username, u.org_unit_id, coalesce(ou.path, '{}') as path, u.attributes,
                   array(select distinct ur.role_id from iam.user_roles ur where ur.user_id = u.id and (ur.valid_to is null or ur.valid_to > now())) as roles
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
            where u.deleted_at is null and u.status = 'active' and (@all or u.id = any(@users))
            """, new { all = users is null, users = (users ?? []).ToArray() }, ct);
        var groups = await StaticGroups(users, ct);
        var now = DateTime.UtcNow;
        return rows.Select(r => new ConditionContext
        {
            UserId = r.Id,
            Username = r.Username,
            OrgUnitId = r.OrgUnitId,
            OrgUnitPath = r.Path ?? [],
            Groups = groups.TryGetValue(r.Id, out var g) ? [.. g] : [],
            Roles = r.Roles ?? [],
            Attributes = r.Attributes ?? new JsonObject(),
            NowUtc = now,
        }).ToList();
    }

    /// <summary>Active people a dynamic-group rule matches.</summary>
    public async Task<List<Guid>> MatchRule(JsonNode rule, CancellationToken ct = default)
    {
        var result = new List<Guid>();
        foreach (var ctx in await Contexts(null, ct))
        {
            try { if (ConditionEvaluator.Evaluate(rule, _ => null, ctx)) result.Add(ctx.UserId); }
            catch (Exception e) { log.LogDebug(e, "rule evaluation failed for {User}", ctx.UserId); }
        }
        return result;
    }

    /// <summary>Everyone who counts as a member of the group for access decisions.</summary>
    public async Task<HashSet<Guid>> GroupMembers(Guid groupId, CancellationToken ct = default)
    {
        var members = (await db.Query<Guid>("""
            with recursive sub(id) as (
              select @groupId::uuid
              union
              select gg.child_id from iam.group_groups gg join sub on gg.parent_id = sub.id)
            select distinct gm.user_id
            from iam.group_members gm
            join sub on sub.id = gm.group_id
            join iam.groups g on g.id = gm.group_id and g.deleted_at is null
            join iam.users u on u.id = gm.user_id and u.deleted_at is null and u.status = 'active'
            where gm.expires_at is null or gm.expires_at > now()
            """, new { groupId }, ct)).ToHashSet();
        var g = await db.One<(string Kind, JsonNode? Rule)>("select kind, rule from iam.groups where id = @groupId and deleted_at is null", new { groupId }, ct);
        if (g.Kind == "dynamic" && g.Rule is not null)
            foreach (var u in await MatchRule(g.Rule, ct)) members.Add(u);
        return members;
    }

    /// <summary>People an assignment's principal stands for (validity, conditions and deny are decided by the caller).</summary>
    public async Task<HashSet<Guid>> UsersOf(string principalType, Guid? principalId, Guid? scopeUnitId, bool includeDescendants, CancellationToken ct = default)
    {
        switch (principalType)
        {
            case "user":
                return principalId is { } u ? [u] : [];
            case "group":
                return principalId is { } g ? await GroupMembers(g, ct) : [];
            case "org_unit":
                if (principalId is not { } unit) return [];
                return (await db.Query<Guid>("""
                    select u.id from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
                    where u.deleted_at is null and u.status = 'active'
                      and (u.org_unit_id = @unit or (@desc and @unit = any(ou.path)))
                    """, new { unit, desc = includeDescendants }, ct)).ToHashSet();
            case "role":
                if (principalId is not { } role) return [];
                return (await db.Query<Guid>("""
                    select distinct ur.user_id
                    from iam.user_roles ur
                    join iam.users u on u.id = ur.user_id and u.deleted_at is null and u.status = 'active'
                    left join iam.org_units ou on ou.id = ur.org_unit_id
                    where ur.role_id = @role and (ur.valid_to is null or ur.valid_to > now())
                      and (@scope::uuid is null or ur.org_unit_id is null or ur.org_unit_id = @scope or (@desc and @scope = any(ou.path)))
                    """, new { role, scope = scopeUnitId, desc = includeDescendants }, ct)).ToHashSet();
            case "everyone":
                return (await db.Query<Guid>("select id from iam.users where deleted_at is null and status = 'active'", ct: ct)).ToHashSet();
            default:
                return [];
        }
    }

    /// <summary>
    /// People who hold <paramref name="perm"/> on the securable through an explicit grant (people behind "everyone"
    /// and system administrators who are not named on the ACL are left out). Each candidate is checked with the
    /// access engine, so deny, validity and conditions are respected.
    /// </summary>
    public async Task<List<Guid>> UsersWith(Guid securableId, Perm perm, int limit = 50, CancellationToken ct = default)
    {
        var s = await access.Securable(securableId, ct);
        if (s is null) return [];
        var candidates = new HashSet<Guid>();
        foreach (var a in await access.Acl(s.AclId, ct))
        {
            if (a.Effect != "allow" || !((Perm)a.Permissions).Has(perm) || a.PrincipalType == "everyone") continue;
            foreach (var u in await UsersOf(a.PrincipalType, a.PrincipalId, a.ScopeUnitId, a.IncludeDescendants, ct))
            {
                candidates.Add(u);
                if (candidates.Count >= 1000) break;
            }
        }
        var result = new List<Guid>();
        foreach (var u in candidates)
        {
            if ((await access.EffectiveFor(u, securableId, null, ct)).Has(perm)) result.Add(u);
            if (result.Count >= limit) break;
        }
        return result;
    }

    /// <summary>Holders of a global permission (security officers, auditors, operators), falling back to system administrators.</summary>
    public async Task<List<Guid>> GlobalHolders(Perm perm, int limit = 50, CancellationToken ct = default)
    {
        var list = await UsersWith(WellKnown.SystemSecurable, perm, limit, ct);
        if (list.Count == 0)
            list = (await db.Query<Guid>("select id from iam.users where is_system_admin and deleted_at is null and status = 'active' order by created_at limit @limit",
                new { limit }, ct)).ToList();
        return list;
    }
}
