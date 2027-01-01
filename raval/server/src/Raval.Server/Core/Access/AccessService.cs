using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Core.Access;

/// <summary>Everything a person "is" for access decisions: user, groups (direct, nested, dynamic), org unit and its
/// ancestors, business roles per unit, ABAC attributes.</summary>
public sealed class PrincipalSet
{
    public Guid UserId { get; init; }
    public string Username { get; init; } = "";
    public string? Title { get; init; }
    public string? EmployeeNo { get; init; }
    public Guid? ManagerId { get; init; }
    public bool Active { get; init; }
    public bool IsSystemAdmin { get; init; }
    public Guid? OrgUnitId { get; init; }
    public Guid[] OrgUnitPath { get; init; } = [];
    public HashSet<Guid> Groups { get; init; } = [];
    /// <summary>Of <see cref="Groups"/>, those the person is in by membership (direct or nested), without the ones dynamic
    /// rules add: what dynamic rules see (null: all of <see cref="Groups"/>).</summary>
    public HashSet<Guid>? StaticGroups { get; init; }
    public List<RoleHolding> Roles { get; init; } = [];
    public JsonObject Attributes { get; init; } = new();
    /// <summary>Paths of all org units (shared, cached by <see cref="AccessService"/>) for "inMyUnitTree" in memory.</summary>
    public IReadOnlyDictionary<Guid, Guid[]>? UnitPaths { get; init; }

    public sealed record RoleHolding(Guid RoleId, Guid? UnitId, Guid[] UnitPath);

    /// <summary>What a condition reads of the person, on a request from <paramref name="ip"/> at <paramref name="now"/>.</summary>
    public ConditionContext Context(string? ip = null, DateTime? now = null) => Build(Groups, ip, now);

    /// <summary>What a dynamic group's rule reads of the person, as <see cref="AccessService"/> evaluates it each time it
    /// loads them: their groups by membership only (a rule sees no dynamic group) and no network address.</summary>
    public ConditionContext RuleContext(DateTime? now = null) => Build(StaticGroups ?? Groups, null, now);

    private ConditionContext Build(IEnumerable<Guid> groups, string? ip, DateTime? now) => new()
    {
        UserId = UserId,
        Username = Username,
        Title = Title,
        EmployeeNo = EmployeeNo,
        ManagerId = ManagerId,
        OrgUnitId = OrgUnitId,
        OrgUnitPath = OrgUnitPath,
        Groups = [.. groups],
        Roles = [.. Roles.Select(r => r.RoleId).Distinct()],
        Attributes = Attributes,
        NowUtc = now ?? DateTime.UtcNow,
        Ip = ip,
        UnitPaths = UnitPaths,
    };
}

public sealed class SecurableRow
{
    public Guid Id { get; set; }
    public string Type { get; set; } = "";
    public Guid? ParentId { get; set; }
    public Guid AclId { get; set; }
    public bool Inherits { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid? OwnerId { get; set; }
    public string? Title { get; set; }
    public string Sensitivity { get; set; } = "internal";
}

public sealed class AssignmentRow
{
    public Guid Id { get; set; }
    public Guid SecurableId { get; set; }
    public string PrincipalType { get; set; } = "";
    public Guid? PrincipalId { get; set; }
    public Guid? ScopeUnitId { get; set; }
    public bool IncludeDescendants { get; set; }
    public Guid PermissionLevelId { get; set; }
    public string Effect { get; set; } = "allow";
    public JsonNode? Condition { get; set; }
    public JsonNode? RowFilter { get; set; }
    public DateTime? ValidFrom { get; set; }
    public DateTime? ValidTo { get; set; }
    public long Permissions { get; set; }
}

/// <summary>Item-level reading rights inside a container (list, library, process).</summary>
public sealed record RowAccess(bool Allowed, bool All, IReadOnlyList<JsonNode> Filters, PrincipalSet? Principals)
{
    public static readonly RowAccess None = new(false, false, [], null);
}

public sealed record EffectiveExplanation(Perm Effective, Perm Allowed, Perm Denied, bool SystemAdmin, Guid AclId,
    IReadOnlyList<(AssignmentRow Assignment, bool Matched, string Why)> Assignments);

/// <summary>
/// Effective permissions: allow levels of every matching assignment on the securable's ACL, minus deny levels.
/// Caches: principal sets (60 s, invalidated on membership changes), ACLs and securables (invalidated on every
/// permission change). Single process per server, so in-memory invalidation is enough; where several share a database (the
/// web edition), each forgets what the others changed before its next request (<see cref="Raval.App.Web.WebCaches"/>).
/// </summary>
public sealed class AccessService(Db db, SettingsService settings, ILogger<AccessService> log)
{
    private static readonly TimeSpan PrincipalTtl = TimeSpan.FromSeconds(60);
    private readonly ConcurrentDictionary<Guid, (PrincipalSet Set, DateTime At, long Epoch, long Gen)> _principals = new();
    private readonly ConcurrentDictionary<Guid, (AssignmentRow[] Rows, long Epoch)> _acls = new();
    private readonly ConcurrentDictionary<Guid, (SecurableRow Row, long Epoch)> _securables = new();
    private sealed record DynamicGroupCache(List<(Guid Id, JsonNode Rule)> Groups, long Epoch);
    private DynamicGroupCache? _dynamicGroups;
    private sealed record UnitPathCache(IReadOnlyDictionary<Guid, Guid[]> Paths, DateTime At, long Epoch);
    private UnitPathCache? _unitPaths;
    private long _principalEpoch, _securableEpoch, _aclEpoch;
    // invalidations of one person count up in that person's stripe (people share a stripe by hash, which only costs a
    // spare reload): bounded memory, and a count never goes back, so a captured value cannot come round again
    private readonly long[] _principalGens = new long[4096];

    // Every cached value carries the epoch (and a principal set its person's stripe count) read before the lookup, and a hit
    // must match the current one. Values are stored after the reading transaction commits (Db.AfterCommit), which can be
    // long after the read and after an invalidation: such a late store, or one that slips in between a store's check and
    // its write, is never served. An invalidation made inside the transaction that writes the change (before its commit,
    // e.g. Securables.Rename) counts again once that transaction committed: a read by someone else in between saw the
    // state before the change.
    public void InvalidateAcl()
    {
        DropAcls();
        db.AfterCommit(DropAcls);
    }

    public void InvalidateSecurables()
    {
        DropSecurables();
        db.AfterCommit(DropSecurables);
    }

    public void InvalidatePrincipals(Guid? userId = null)
    {
        DropPrincipals(userId);
        db.AfterCommit(() => DropPrincipals(userId));
    }

    private void DropAcls() { Interlocked.Increment(ref _aclEpoch); _acls.Clear(); }

    private void DropSecurables()
    {
        Interlocked.Increment(ref _securableEpoch);
        Interlocked.Increment(ref _aclEpoch);
        _securables.Clear();
        _acls.Clear();
    }

    private void DropPrincipals(Guid? userId)
    {
        if (userId is { } u)
        {
            Interlocked.Increment(ref _principalGens[Stripe(u)]);
            _principals.TryRemove(u, out _);
        }
        else { Interlocked.Increment(ref _principalEpoch); _principals.Clear(); _dynamicGroups = null; _unitPaths = null; }
    }

    private int Stripe(Guid userId) => (int)((uint)userId.GetHashCode() % (uint)_principalGens.Length);

    /// <summary>Every org unit's path (deleted ones too, as the SQL form sees them), cached for a minute.</summary>
    private async Task<IReadOnlyDictionary<Guid, Guid[]>> UnitPaths(Npgsql.NpgsqlConnection c, CancellationToken ct)
    {
        var epoch = Interlocked.Read(ref _principalEpoch);
        if (_unitPaths is { } hit && hit.Epoch == epoch && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(60)) return hit.Paths;
        var at = DateTime.UtcNow;
        var paths = (await c.QueryAsync<(Guid Id, Guid[] Path)>(new CommandDefinition("select id, path from iam.org_units", cancellationToken: ct)))
            .ToDictionary(x => x.Id, x => x.Path);
        db.AfterCommit(() => { if (Interlocked.Read(ref _principalEpoch) == epoch) _unitPaths = new UnitPathCache(paths, at, epoch); });
        return paths;
    }

    // ------------------------------------------------------------------ principals
    // The caches below keep only committed reads (Db.AfterCommit): inside a transaction the lookups run on its connection
    // (no second pooled connection while it holds one) and so see its own writes, which a rollback takes back.
    public async Task<PrincipalSet> Principals(Guid userId, CancellationToken ct = default)
    {
        var epoch = Interlocked.Read(ref _principalEpoch);
        var stripe = Stripe(userId);
        var gen = Interlocked.Read(ref _principalGens[stripe]);
        if (_principals.TryGetValue(userId, out var hit) && hit.Epoch == epoch && hit.Gen == gen && DateTime.UtcNow - hit.At < PrincipalTtl)
            return hit.Set;
        // the age counts from the read, not from the (later) commit that keeps it
        var at = DateTime.UtcNow;
        var set = await db.Use(c => LoadPrincipals(c, userId, ct), ct);
        db.AfterCommit(() =>
        {
            if (Interlocked.Read(ref _principalEpoch) == epoch && Interlocked.Read(ref _principalGens[stripe]) == gen)
                _principals[userId] = (set, at, epoch, gen);
        });
        return set;
    }

    private async Task<PrincipalSet> LoadPrincipals(Npgsql.NpgsqlConnection c, Guid userId, CancellationToken ct)
    {
        var u = await c.QueryFirstOrDefaultAsync<(string Username, string Status, bool IsSystemAdmin, Guid? OrgUnitId, JsonObject? Attributes, string? Title, string? DisplayName, DateTime? DeletedAt, string? EmployeeNo, Guid? ManagerId)>(
            new CommandDefinition("select username::text, status, is_system_admin, org_unit_id, attributes, title, display_name, deleted_at, employee_no, manager_id from iam.users where id = @userId", new { userId }, cancellationToken: ct));
        if (u.Username is null) return new PrincipalSet { UserId = userId, Active = false };
        var path = u.OrgUnitId is { } ou
            ? await c.QueryFirstOrDefaultAsync<Guid[]>(new CommandDefinition("select path from iam.org_units where id = @ou", new { ou }, cancellationToken: ct)) ?? []
            : [];
        var groups = (await c.QueryAsync<Guid>(new CommandDefinition("""
            with recursive g(id) as (
              select gm.group_id from iam.group_members gm join iam.groups gr on gr.id = gm.group_id and gr.deleted_at is null
              where gm.user_id = @userId and (gm.expires_at is null or gm.expires_at > now())
              union
              select gg.parent_id from iam.group_groups gg join g on gg.child_id = g.id)
            select id from g
            """, new { userId }, cancellationToken: ct))).ToHashSet();
        var roles = (await c.QueryAsync<(Guid RoleId, Guid? UnitId, Guid[]? Path)>(new CommandDefinition("""
            select ur.role_id, ur.org_unit_id, ou.path from iam.user_roles ur left join iam.org_units ou on ou.id = ur.org_unit_id
            where ur.user_id = @userId and (ur.valid_to is null or ur.valid_to > now())
            """, new { userId }, cancellationToken: ct))).Select(r => new PrincipalSet.RoleHolding(r.RoleId, r.UnitId, r.Path ?? [])).ToList();

        var attrs = u.Attributes ?? new JsonObject();
        var set = new PrincipalSet
        {
            UserId = userId,
            Username = u.Username,
            Title = u.Title,
            EmployeeNo = u.EmployeeNo,
            ManagerId = u.ManagerId,
            Active = u.Status == "active" && u.DeletedAt is null,
            IsSystemAdmin = u.IsSystemAdmin,
            OrgUnitId = u.OrgUnitId,
            OrgUnitPath = path,
            Groups = groups,
            StaticGroups = [.. groups],
            Roles = roles,
            Attributes = attrs,
            UnitPaths = await UnitPaths(c, ct),
        };
        // dynamic groups: rules over the person's attributes (user.attributes.*, user.orgUnitId, ...)
        var dynamicGroups = await DynamicGroups(c, ct);
        if (dynamicGroups.Count > 0)
        {
            var ctx = set.RuleContext();
            var dynamicHits = new List<Guid>();
            foreach (var (id, rule) in dynamicGroups)
                try { if (ConditionEvaluator.Evaluate(rule, _ => null, ctx)) dynamicHits.Add(id); }
                catch (Exception e) { log.LogWarning(e, "dynamic group {Group} rule failed", id); }
            if (dynamicHits.Count > 0)
            {
                // a dynamic group nested in other groups makes its members members of those parents too
                var parents = await c.QueryAsync<Guid>(new CommandDefinition("""
                    with recursive p(id) as (
                      select unnest(@ids::uuid[])
                      union
                      select gg.parent_id from iam.group_groups gg join p on gg.child_id = p.id
                      join iam.groups g on g.id = gg.parent_id and g.deleted_at is null)
                    select id from p
                    """, new { ids = dynamicHits.ToArray() }, cancellationToken: ct));
                foreach (var g in parents) groups.Add(g);
            }
        }
        return set;
    }

    // ------------------------------------------------------------------ securables and ACLs
    public async Task<SecurableRow?> Securable(Guid id, CancellationToken ct = default)
    {
        var epoch = Interlocked.Read(ref _securableEpoch);
        if (_securables.TryGetValue(id, out var hit) && hit.Epoch == epoch) return hit.Row;
        var s = await db.One<SecurableRow>("select id, type, parent_id, acl_id, inherits, workspace_id, owner_id, title, sensitivity from iam.securables where id = @id", new { id }, ct);
        if (s is { } row) db.AfterCommit(() => { if (Interlocked.Read(ref _securableEpoch) == epoch) _securables[id] = (row, epoch); });
        return s;
    }

    public async Task<AssignmentRow[]> Acl(Guid aclId, CancellationToken ct = default)
    {
        var epoch = Interlocked.Read(ref _aclEpoch);
        if (_acls.TryGetValue(aclId, out var hit) && hit.Epoch == epoch) return hit.Rows;
        var rows = (await db.Query<AssignmentRow>("""
            select ra.id, ra.securable_id, ra.principal_type, ra.principal_id, ra.scope_unit_id, ra.include_descendants,
                   ra.permission_level_id, ra.effect, ra.condition, ra.row_filter, ra.valid_from, ra.valid_to, pl.permissions
            from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
            where ra.securable_id = @aclId
            """, new { aclId }, ct)).ToArray();
        db.AfterCommit(() => { if (Interlocked.Read(ref _aclEpoch) == epoch) _acls[aclId] = (rows, epoch); });
        return rows;
    }

    /// <summary>
    /// Caches, in at most two statements, those of the securables and of their ACLs that are not cached yet — for a page
    /// that decides many securables at once (the header search over every form), whose first request after a permission
    /// change would otherwise read them one by one. Stored as <see cref="Securable"/> and <see cref="Acl"/> store them.
    /// </summary>
    public async Task Warm(IEnumerable<Guid> securableIds, CancellationToken ct = default)
    {
        var sEpoch = Interlocked.Read(ref _securableEpoch);
        var known = new List<SecurableRow>();
        var missing = new List<Guid>();
        foreach (var id in securableIds.Distinct())
            if (_securables.TryGetValue(id, out var hit) && hit.Epoch == sEpoch) known.Add(hit.Row);
            else missing.Add(id);
        if (missing.Count > 0)
        {
            var rows = (await db.Query<SecurableRow>(
                "select id, type, parent_id, acl_id, inherits, workspace_id, owner_id, title, sensitivity from iam.securables where id = any(@missing)",
                new { missing = missing.ToArray() }, ct)).ToList();
            db.AfterCommit(() =>
            {
                if (Interlocked.Read(ref _securableEpoch) != sEpoch) return;
                foreach (var r in rows) _securables[r.Id] = (r, sEpoch);
            });
            known.AddRange(rows);
        }
        var aEpoch = Interlocked.Read(ref _aclEpoch);
        var acls = known.Select(s => s.AclId).Distinct().Where(a => !(_acls.TryGetValue(a, out var hit) && hit.Epoch == aEpoch)).ToArray();
        if (acls.Length == 0) return;
        var assignments = (await db.Query<AssignmentRow>("""
            select ra.id, ra.securable_id, ra.principal_type, ra.principal_id, ra.scope_unit_id, ra.include_descendants,
                   ra.permission_level_id, ra.effect, ra.condition, ra.row_filter, ra.valid_from, ra.valid_to, pl.permissions
            from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
            where ra.securable_id = any(@acls)
            """, new { acls }, ct)).ToLookup(a => a.SecurableId);
        db.AfterCommit(() =>
        {
            if (Interlocked.Read(ref _aclEpoch) != aEpoch) return;
            foreach (var a in acls) _acls[a] = (assignments[a].ToArray(), aEpoch);
        });
    }

    public static bool PrincipalMatches(AssignmentRow a, PrincipalSet p) => a.PrincipalType switch
    {
        "everyone" => true,
        "user" => a.PrincipalId == p.UserId,
        "group" => a.PrincipalId is { } g && p.Groups.Contains(g),
        "org_unit" => a.PrincipalId is { } u && (p.OrgUnitId == u || (a.IncludeDescendants && p.OrgUnitPath.Contains(u))),
        "role" => a.PrincipalId is { } r && p.Roles.Any(h => h.RoleId == r && HoldingInScope(a, h)),
        _ => false,
    };

    /// <summary>
    /// A role holding counts for a role grant when the grant has no unit scope, or the holding is in the scope unit (or
    /// under it with «and sub-units»). A holding without a unit is the role with no unit: it counts only for grants
    /// without a unit scope, never for one scoped to a unit (least privilege; <c>PrincipalDirectory.UsersOf</c> agrees).
    /// </summary>
    public static bool HoldingInScope(AssignmentRow a, PrincipalSet.RoleHolding h) =>
        a.ScopeUnitId is not { } scope || h.UnitId == scope || (a.IncludeDescendants && h.UnitId is not null && h.UnitPath.Contains(scope));

    private static (bool Matched, string Why) Matches(AssignmentRow a, PrincipalSet p, ConditionContext ctx)
    {
        if (a.ValidFrom is { } f && f > ctx.NowUtc) return (false, "هنوز آغاز نشده");
        if (a.ValidTo is { } t && t <= ctx.NowUtc) return (false, "منقضی شده");
        if (!PrincipalMatches(a, p))
            return (false, a.PrincipalType == "role" && p.Roles.Any(h => h.RoleId == a.PrincipalId) ? "این سمت را در واحد این دسترسی ندارد" : "شامل این شخص نیست");
        if (a.Condition is not null && !ConditionEvaluator.Evaluate(a.Condition, _ => null, ctx)) return (false, "شرط برقرار نیست");
        return (true, "اعمال می‌شود");
    }

    private async Task<bool> SeparationOfDuties(CancellationToken ct) => (await settings.Get<SecuritySettings>(ct)).SeparationOfDuties;

    // ------------------------------------------------------------------ decisions
    public async Task<EffectiveExplanation> Explain(Guid userId, Guid securableId, string? ip = null, CancellationToken ct = default)
    {
        var p = await Principals(userId, ct);
        var s = await Securable(securableId, ct) ?? throw ApiException.NotFound();
        if (!p.Active) return new(Perm.None, Perm.None, Perm.None, false, s.AclId, []);
        var ctx = p.Context(ip);
        Perm allow = Perm.None, deny = Perm.None;
        var list = new List<(AssignmentRow, bool, string)>();
        foreach (var a in await Acl(s.AclId, ct))
        {
            var (m, why) = Matches(a, p, ctx);
            list.Add((a, m, why));
            if (!m) continue;
            if (a.Effect == "deny") deny |= (Perm)a.Permissions; else allow |= (Perm)a.Permissions;
        }
        var eff = allow & ~deny;
        if (p.IsSystemAdmin)
            eff = await SeparationOfDuties(ct) ? eff | Perms.AdminManagement : Perms.All;
        // global bits only count on the system root
        if (securableId != WellKnown.SystemSecurable) eff &= (Perm)Perms.ObjectMask;
        return new(eff, allow, deny, p.IsSystemAdmin, s.AclId, list);
    }

    public async Task<Perm> EffectiveFor(Guid userId, Guid securableId, string? ip = null, CancellationToken ct = default) =>
        (await Explain(userId, securableId, ip, ct)).Effective;

    public async Task<Perm> Effective(UserContext who, Guid securableId, CancellationToken ct = default)
    {
        if (who.IsSystem) return Perms.All;
        if (who.User is null) return Perm.None;
        return await EffectiveFor(who.User.Id, securableId, who.Ip, ct);
    }

    public async Task<bool> Has(UserContext who, Guid securableId, Perm required, CancellationToken ct = default) =>
        (await Effective(who, securableId, ct)).Has(required);

    public async Task Demand(UserContext who, Guid securableId, Perm required, CancellationToken ct = default, string? message = null)
    {
        who.Require();
        if (!await Has(who, securableId, required, ct)) throw Refusal(securableId, message);
    }

    /// <summary>
    /// The refusal of a right on a securable: 403 naming the securable in <c>extra.securableId</c>, so that the page showing
    /// it offers «درخواست دسترسی» for it (<c>/access/request?securable=</c>; the request page shows its title only to
    /// someone who may browse it). Global rights are refused on the system root, where global levels are requested.
    /// </summary>
    public static ApiException Refusal(Guid securableId, string? message = null) =>
        new(403, "forbidden", message ?? "دسترسی لازم برای این کار را ندارید.") { Extra = new { securableId } };

    public async Task<Perm> Global(UserContext who, CancellationToken ct = default)
    {
        if (who.IsSystem) return Perms.All;
        if (who.User is null) return Perm.None;
        return await EffectiveFor(who.User.Id, WellKnown.SystemSecurable, who.Ip, ct) & (Perm)Perms.GlobalMask;
    }

    public async Task DemandGlobal(UserContext who, Perm required, CancellationToken ct = default)
    {
        who.Require();
        if (!(await Global(who, ct)).Has(required)) throw Refusal(WellKnown.SystemSecurable);
    }

    /// <summary>
    /// The global rights a principal set can come to exercise, for privilege containment ("nobody resets, enables or
    /// edits an account that holds more than they do"): every allow on the system root that names the set — also through
    /// a dynamic group that takes the person in at some other moment (<see cref="GroupsByRuleAtOtherMoments"/>) — and has
    /// not expired, whatever the account's status, the assignment's condition or start date, and before denies. A
    /// disabled, conditional, future or office-hours administrator is protected like an active one.
    /// </summary>
    public async Task<Perm> PotentialGlobal(PrincipalSet p, CancellationToken ct = default)
    {
        if (p.IsSystemAdmin) return Perms.AllGlobal;
        var byRule = await GroupsByRuleAtOtherMoments(p, ct);
        var allow = Perm.None;
        foreach (var a in await RootAllows(ct))
            if (PrincipalMatches(a, p) || (a.PrincipalType == "group" && a.PrincipalId is { } g && byRule.Contains(g))) allow |= (Perm)a.Permissions;
        return allow & (Perm)Perms.GlobalMask;
    }

    /// <summary>
    /// Beyond <see cref="PrincipalSet.Groups"/>, the dynamic groups whose rule takes the person in at another moment
    /// (<see cref="RuleChange.MayHold"/>), with the groups they are nested in. The engine evaluates the rules each time it
    /// loads the person, so a rule that reads the time takes them in at times only: what the person may hold, or whether a
    /// change concerns them, counts it whenever it is asked.
    /// </summary>
    public async Task<HashSet<Guid>> GroupsByRuleAtOtherMoments(PrincipalSet p, CancellationToken ct = default)
    {
        var ctx = p.RuleContext();
        var hits = (await DynamicGroups(ct)).Where(d => !p.Groups.Contains(d.Id) && RuleChange.MayHold(d.Rule, ctx)).Select(d => d.Id).ToArray();
        return hits.Length > 0 ? await GroupsAndParents(hits, ct) : [];
    }

    /// <inheritdoc cref="PotentialGlobal(PrincipalSet, CancellationToken)"/>
    public async Task<Perm> PotentialGlobal(Guid userId, CancellationToken ct = default) => await PotentialGlobal(await Principals(userId, ct), ct);

    // ------------------------------------------------------------------ rights that memberships and profiles carry
    // Joining a group, a business role or an org unit, or a profile change that moves someone into a dynamic group or
    // satisfies a condition, gives rights as surely as a grant does, and leaving one escapes its denies. These measure
    // what such a change brings along or takes away, per securable, so administrators cannot hand out (or take away)
    // global rights they could not grant on the root directly, nor change their own rights anywhere beyond what they hold.

    /// <summary>What a change brings or takes on one securable (the ACL its assignments are on): allow and deny bits.</summary>
    public sealed record Carried(Guid SecurableId, Perm Allow, Perm Deny)
    {
        public Perm Bits => Allow | Deny;
    }

    /// <summary>The global part of <paramref name="carried"/>: what it brings or takes on the system root.</summary>
    public static Perm GlobalPart(IEnumerable<Carried> carried) =>
        carried.Where(c => c.SecurableId == WellKnown.SystemSecurable).Aggregate(Perm.None, (x, c) => x | c.Bits) & (Perm)Perms.GlobalMask;

    private static List<Carried> PerSecurable(IEnumerable<AssignmentRow> rows) =>
        [.. rows.GroupBy(a => a.SecurableId).Select(g => new Carried(g.Key,
            g.Where(a => a.Effect != "deny").Aggregate(Perm.None, (x, a) => x | (Perm)a.Permissions),
            g.Where(a => a.Effect == "deny").Aggregate(Perm.None, (x, a) => x | (Perm)a.Permissions)))];

    /// <summary>
    /// Unexpired assignments, allow and deny (conditions and start dates count as satisfied), that <paramref name="keep"/>
    /// selects: on the system root from the cached ACL, or <paramref name="everywhere"/> from the database, where
    /// <paramref name="coarseSql"/> (over <c>ra</c>, a superset of <paramref name="keep"/>) narrows the read.
    /// </summary>
    private async Task<List<AssignmentRow>> LiveAssignments(bool everywhere, string coarseSql, object args, Func<AssignmentRow, bool> keep, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        IEnumerable<AssignmentRow> rows;
        if (everywhere)
            rows = await db.Query<AssignmentRow>($"""
                select ra.id, ra.securable_id, ra.principal_type, ra.principal_id, ra.scope_unit_id, ra.include_descendants,
                       ra.permission_level_id, ra.effect, ra.condition, ra.row_filter, ra.valid_from, ra.valid_to, pl.permissions
                from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
                where (ra.valid_to is null or ra.valid_to > now()) and ({coarseSql})
                """, args, ct);
        else
        {
            var root = await Securable(WellKnown.SystemSecurable, ct) ?? throw ApiException.NotFound();
            rows = await Acl(root.AclId, ct);
        }
        return [.. rows.Where(a => (a.ValidTo is not { } to || to > now) && keep(a))];
    }

    /// <summary>Unexpired allow assignments on the system root (conditions and start dates count as satisfied).</summary>
    private async Task<List<AssignmentRow>> RootAllows(CancellationToken ct)
    {
        var root = await Securable(WellKnown.SystemSecurable, ct) ?? throw ApiException.NotFound();
        var now = DateTime.UtcNow;
        return [.. (await Acl(root.AclId, ct)).Where(a => a.Effect == "allow" && (a.ValidTo is not { } to || to > now))];
    }

    // the cached rules without borrowing a connection: the network policy's «administrators» rule asks on every request
    private Task<List<(Guid Id, JsonNode Rule)>> DynamicGroups(CancellationToken ct) =>
        _dynamicGroups is { } hit && hit.Epoch == Interlocked.Read(ref _principalEpoch) ? Task.FromResult(hit.Groups) : db.Use(c => DynamicGroups(c, ct), ct);

    /// <summary>The rules of the dynamic groups (cached until the next <see cref="InvalidatePrincipals"/> of everyone).</summary>
    private async Task<List<(Guid Id, JsonNode Rule)>> DynamicGroups(Npgsql.NpgsqlConnection c, CancellationToken ct)
    {
        var epoch = Interlocked.Read(ref _principalEpoch);
        if (_dynamicGroups is { } hit && hit.Epoch == epoch) return hit.Groups;
        var loaded = (await c.QueryAsync<(Guid Id, JsonNode Rule)>(new CommandDefinition(
            "select id, rule from iam.groups where kind = 'dynamic' and rule is not null and deleted_at is null", cancellationToken: ct))).ToList();
        db.AfterCommit(() => { if (Interlocked.Read(ref _principalEpoch) == epoch) _dynamicGroups = new DynamicGroupCache(loaded, epoch); });
        return loaded;
    }

    /// <summary>The groups and every (non-deleted) group they are nested in.</summary>
    public async Task<HashSet<Guid>> GroupsAndParents(Guid[] ids, CancellationToken ct = default) =>
        (await db.Query<Guid>("""
            with recursive up(id) as (
              select unnest(@ids::uuid[])
              union
              select gg.parent_id from iam.group_groups gg join up on gg.child_id = up.id
              join iam.groups g on g.id = gg.parent_id and g.deleted_at is null)
            select id from up
            """, new { ids }, ct)).ToHashSet();

    /// <summary>
    /// What the rules that read a person's groups, business roles or unit hand out or take away with
    /// <paramref name="change"/> (<see cref="RuleChange"/>): the assignments of the dynamic groups whose rule may answer
    /// differently, and of the groups they are nested in, and the assignments whose condition may — also through those
    /// dynamic groups, which conditions see. A dynamic group's rule sees no dynamic group: it sees
    /// <paramref name="seenByDynamicRules"/> of the change.
    /// </summary>
    private async Task<List<AssignmentRow>> ThroughRules(RuleChange change, RuleChange seenByDynamicRules, bool everywhere, CancellationToken ct)
    {
        var rules = (await DynamicGroups(ct)).Where(d => seenByDynamicRules.MayFlip(d.Rule)).Select(d => d.Id).ToArray();
        Guid[] flipped = rules.Length > 0 ? [.. await GroupsAndParents(rules, ct)] : [];
        var conditions = change.And(RuleChange.Groups(flipped));
        return await LiveAssignments(everywhere, "ra.condition is not null or (ra.principal_type = 'group' and ra.principal_id = any(@flipped))", new { flipped },
            a => (a.PrincipalType == "group" && a.PrincipalId is { } g && flipped.Contains(g)) || (a.Condition is not null && conditions.MayFlip(a.Condition)), ct);
    }

    /// <summary>
    /// What a group, business role or org unit brings to whoever joins it and takes from whoever leaves it: its allow
    /// and deny assignments, a group's also those of the groups it is nested in, a unit's also those of its parent units
    /// granted "with sub-units", and what the rules that read it hand out or take away (a dynamic group whose rule names
    /// it or a unit above it, a condition that does or names such a dynamic group: <see cref="ThroughRules"/>); on the
    /// system root only, or <paramref name="everywhere"/>. Conditions, start dates and role scopes are not narrowed down
    /// (the measure errs on the large side).
    /// </summary>
    public async Task<List<Carried>> CarriedBy(string principalType, Guid principalId, bool everywhere, CancellationToken ct = default)
    {
        switch (principalType)
        {
            case "group":
                var groups = (await GroupsAndParents([principalId], ct)).ToArray();
                var joined = RuleChange.Groups(groups);
                // the members of a dynamic group (and so of the groups it is nested in) are no members for the rules of
                // dynamic groups (LoadPrincipals)
                var ruled = await db.Scalar<bool>("select exists(select 1 from iam.groups where id = @principalId and kind = 'dynamic')", new { principalId }, ct);
                return PerSecurable([
                    .. await LiveAssignments(everywhere, "ra.principal_type = 'group' and ra.principal_id = any(@groups)", new { groups },
                        a => a.PrincipalType == "group" && a.PrincipalId is { } g && groups.Contains(g), ct),
                    .. await ThroughRules(joined, ruled ? RuleChange.None : joined, everywhere, ct)]);
            case "role":
                var role = RuleChange.Roles([principalId]);
                return PerSecurable([
                    .. await LiveAssignments(everywhere, "ra.principal_type = 'role' and ra.principal_id = @principalId", new { principalId },
                        a => a.PrincipalType == "role" && a.PrincipalId == principalId, ct),
                    .. await ThroughRules(role, role, everywhere, ct)]);
            case "org_unit":
                var path = await db.Scalar<Guid[]>("select path from iam.org_units where id = @principalId", new { principalId }, ct) ?? [principalId];
                return await CarriedByUnit(principalId, path, everywhere, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(principalType), principalType, null);
        }
    }

    /// <summary>
    /// What an org unit brings to whoever is placed in it (<see cref="CarriedBy"/>) with the units above it given by
    /// <paramref name="path"/> (ancestors from the root, the unit last): a unit as a change about to be committed leaves
    /// it, moved under other parents or not yet created, for which the stored path does not tell.
    /// </summary>
    public async Task<List<Carried>> CarriedByUnit(Guid unitId, Guid[] path, bool everywhere, CancellationToken ct = default)
    {
        var placed = RuleChange.Placement(unitId, path);
        return PerSecurable([
            .. await LiveAssignments(everywhere, "ra.principal_type = 'org_unit' and (ra.principal_id = @unitId or ra.principal_id = any(@path))",
                new { unitId, path },
                a => a.PrincipalType == "org_unit" && a.PrincipalId is { } u && (u == unitId || (a.IncludeDescendants && path.Contains(u))), ct),
            .. await ThroughRules(placed, placed, everywhere, ct)]);
    }

    /// <summary>Global rights a group, business role or org unit brings or takes (<see cref="CarriedBy"/> on the system root).</summary>
    public async Task<Perm> GlobalCarriedBy(string principalType, Guid principalId, CancellationToken ct = default) =>
        GlobalPart(await CarriedBy(principalType, principalId, everywhere: false, ct));

    /// <summary>
    /// What a subtree moved under (or away from) <paramref name="unitIds"/> gains (or loses): grants "with sub-units" in
    /// any of them — to the unit, or to a business role scoped to it for whoever holds the role in the subtree — and what
    /// the rules that read a unit's ancestors hand out or take away (<see cref="ThroughRules"/>).
    /// </summary>
    public async Task<List<Carried>> CarriedToSubUnits(IEnumerable<Guid> unitIds, bool everywhere, CancellationToken ct = default)
    {
        var units = unitIds.Distinct().ToArray();
        if (units.Length == 0) return [];
        var moved = RuleChange.Ancestors(units);
        return PerSecurable([
            .. await LiveAssignments(everywhere, """
                ra.include_descendants and ((ra.principal_type = 'org_unit' and ra.principal_id = any(@units))
                                            or (ra.principal_type = 'role' and ra.scope_unit_id = any(@units)))
                """, new { units },
                a => a.IncludeDescendants && ((a.PrincipalType == "org_unit" && a.PrincipalId is { } u && units.Contains(u))
                                              || (a.PrincipalType == "role" && a.ScopeUnitId is { } s && units.Contains(s))), ct),
            .. await ThroughRules(moved, moved, everywhere, ct)]);
    }

    /// <summary>Global rights a subtree moved under (or away from) any of <paramref name="unitIds"/> gains (or loses) (<see cref="CarriedToSubUnits"/> on the system root).</summary>
    public async Task<Perm> GlobalCarriedToSubUnits(IEnumerable<Guid> unitIds, CancellationToken ct = default) =>
        GlobalPart(await CarriedToSubUnits(unitIds, everywhere: false, ct));

    /// <summary>The person with another profile (unit, title, attributes, …) and the same memberships and roles.</summary>
    public async Task<PrincipalSet> WithProfile(PrincipalSet p, string username, string? title, string? employeeNo, Guid? managerId, Guid? orgUnitId,
        JsonObject? attributes, CancellationToken ct = default)
    {
        var path = orgUnitId == p.OrgUnitId ? p.OrgUnitPath
            : orgUnitId is { } ou ? await db.Scalar<Guid[]>("select path from iam.org_units where id = @ou", new { ou }, ct) ?? [] : [];
        return new PrincipalSet
        {
            UserId = p.UserId, Username = username, Title = title, EmployeeNo = employeeNo, ManagerId = managerId, Active = p.Active,
            IsSystemAdmin = p.IsSystemAdmin, OrgUnitId = orgUnitId, OrgUnitPath = path, Groups = p.Groups, StaticGroups = p.StaticGroups, Roles = p.Roles,
            Attributes = attributes ?? new JsonObject(), UnitPaths = p.UnitPaths,
        };
    }

    /// <summary>
    /// What starts or stops applying when a person's profile changes from <paramref name="before"/> to
    /// <paramref name="after"/> (see <see cref="WithProfile"/>): the assignments of dynamic groups whose rule may answer
    /// differently (with the groups they are nested in), and assignments whose unit match or condition may answer
    /// differently — a condition of the person's also when it may through those groups, which conditions see
    /// (<see cref="RuleChange"/>) —, allow and deny; on the system root only, or <paramref name="everywhere"/>. A rule
    /// answers differently when it does at any moment the engine evaluates it (<see cref="RuleChange.MayDiffer"/>): a
    /// dynamic group's as the person is loaded (no network address), a condition's on any request.
    /// </summary>
    public async Task<List<Carried>> ChangedByProfile(PrincipalSet before, PrincipalSet after, bool everywhere, CancellationToken ct = default)
    {
        ConditionContext rb = before.RuleContext(), ra = after.RuleContext();
        var flipped = (await DynamicGroups(ct)).Where(d => RuleChange.MayDiffer(d.Rule, rb, d.Rule, ra, RuleChange.Use.DynamicGroup)).Select(d => d.Id).ToArray();
        Guid[] groups = flipped.Length > 0 ? [.. await GroupsAndParents(flipped, ct)] : [];
        // both sides keep the person's groups as they are (WithProfile): the dynamic ones the change fills or empties are
        // measured as a change of groups
        var regrouped = RuleChange.Groups(groups);
        ConditionContext cb = before.Context(), ca = after.Context();
        JsonNode Applies(AssignmentRow a, PrincipalSet p) => PrincipalMatches(a, p) ? a.Condition ?? RuleChange.Always : RuleChange.Never;
        return PerSecurable(await LiveAssignments(everywhere,
            "ra.principal_type = 'org_unit' or ra.condition is not null or (ra.principal_type = 'group' and ra.principal_id = any(@groups))", new { groups },
            a => (a.PrincipalType == "group" && a.PrincipalId is { } g && groups.Contains(g))
                 || RuleChange.MayDiffer(Applies(a, before), cb, Applies(a, after), ca, RuleChange.Use.Condition)
                 || (a.Condition is not null && (PrincipalMatches(a, before) || PrincipalMatches(a, after)) && regrouped.MayFlip(a.Condition)), ct));
    }

    /// <summary>Global rights that start or stop applying with a profile change (<see cref="ChangedByProfile"/> on the system root).</summary>
    public async Task<Perm> GlobalChangedByProfile(PrincipalSet before, PrincipalSet after, CancellationToken ct = default) =>
        GlobalPart(await ChangedByProfile(before, after, everywhere: false, ct));

    /// <summary>Of <paramref name="ids"/>, those the person holds <paramref name="required"/> on (in memory, cached ACLs).</summary>
    public async Task<HashSet<Guid>> Filter(UserContext who, IEnumerable<Guid> ids, Perm required, CancellationToken ct = default)
    {
        var result = new HashSet<Guid>();
        foreach (var id in ids.Distinct())
            if (await Has(who, id, required, ct)) result.Add(id);
        return result;
    }

    /// <summary>
    /// Which items of a container the person may read with <paramref name="required"/>: All, or only rows matching one of
    /// the row filters of the assignments that grant it (SharePoint's "read items created by the user" generalised).
    /// Items with unique permissions are decided separately with <see cref="AclIdsWith"/>.
    /// </summary>
    public async Task<RowAccess> Rows(UserContext who, Guid containerSecurableId, Perm required, CancellationToken ct = default)
    {
        if (who.IsSystem) return new(true, true, [], null);
        if (who.User is null) return RowAccess.None;
        var p = await Principals(who.User.Id, ct);
        if (!p.Active) return RowAccess.None;
        var s = await Securable(containerSecurableId, ct);
        if (s is null) return RowAccess.None;
        if (p.IsSystemAdmin && !await SeparationOfDuties(ct)) return new(true, true, [], p);
        var ctx = p.Context(who.Ip);
        var acl = await Acl(s.AclId, ct);
        Perm deny = Perm.None;
        foreach (var a in acl)
            if (a.Effect == "deny" && Matches(a, p, ctx).Matched) deny |= (Perm)a.Permissions;
        if ((deny & required) != Perm.None) return new(false, false, [], p);
        var filters = new List<JsonNode>();
        foreach (var a in acl)
        {
            if (a.Effect != "allow" || !((Perm)a.Permissions).Has(required) || !Matches(a, p, ctx).Matched) continue;
            if (a.RowFilter is null || Condition.IsEmpty(a.RowFilter)) return new(true, true, [], p);
            filters.Add(a.RowFilter);
        }
        return new(filters.Count > 0, false, filters, p);
    }

    /// <summary>ACL roots (securables with unique permissions) on which the person holds <paramref name="required"/>.
    /// Used to list items that carry their own permissions.</summary>
    public async Task<HashSet<Guid>> AclIdsWith(UserContext who, Perm required, CancellationToken ct = default)
    {
        if (who.User is null) return [];
        var p = await Principals(who.User.Id, ct);
        if (!p.Active) return [];
        // a system administrator holds everything on every securable (Explain), so every ACL root counts — with
        // separation of duties only the management bits do, on top of what their assignments give
        var extra = Perm.None;
        if (p.IsSystemAdmin)
        {
            if (!await SeparationOfDuties(ct) || Perms.AdminManagement.Has(required))
                return (await db.Query<Guid>("select id from iam.securables where not inherits", ct: ct)).ToHashSet();
            extra = Perms.AdminManagement;
        }
        var ctx = p.Context(who.Ip);
        var rows = await db.Query<AssignmentRow>("""
            select ra.id, ra.securable_id, ra.principal_type, ra.principal_id, ra.scope_unit_id, ra.include_descendants,
                   ra.permission_level_id, ra.effect, ra.condition, ra.row_filter, ra.valid_from, ra.valid_to, pl.permissions
            from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
            where (pl.permissions & @bits) <> 0
              and (ra.principal_type = 'everyone'
                   or (ra.principal_type = 'user' and ra.principal_id = @u)
                   or (ra.principal_type = 'group' and ra.principal_id = any(@groups))
                   or (ra.principal_type = 'org_unit' and ra.principal_id = any(@units))
                   or (ra.principal_type = 'role' and ra.principal_id = any(@roles)))
            """, new { bits = (long)required, u = p.UserId, groups = p.Groups.ToArray(), units = p.OrgUnitPath, roles = p.Roles.Select(r => r.RoleId).ToArray() }, ct);
        var allow = new Dictionary<Guid, Perm>();
        var deny = new Dictionary<Guid, Perm>();
        foreach (var a in rows)
        {
            if (!Matches(a, p, ctx).Matched) continue;
            var d = a.Effect == "deny" ? deny : allow;
            d[a.SecurableId] = (d.TryGetValue(a.SecurableId, out var x) ? x : Perm.None) | (Perm)a.Permissions;
        }
        var result = new HashSet<Guid>();
        foreach (var (id, perms) in allow)
            if (((perms & ~(deny.TryGetValue(id, out var dd) ? dd : Perm.None)) | extra).Has(required)) result.Add(id);
        return result;
    }
}
