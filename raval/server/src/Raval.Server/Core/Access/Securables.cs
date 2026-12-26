using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;

namespace Raval.Core.Access;

public sealed record AssignmentInput(
    string PrincipalType,
    Guid? PrincipalId,
    Guid PermissionLevelId,
    string Effect = "allow",
    Guid? ScopeUnitId = null,
    bool IncludeDescendants = false,
    JsonNode? Condition = null,
    JsonNode? RowFilter = null,
    DateTime? ValidFrom = null,
    DateTime? ValidTo = null,
    string? Reason = null,
    bool BreakInheritance = true);

public sealed record PrincipalRef(string Type, Guid? Id, string Name, string? Detail);

public sealed record AssignmentView(
    Guid Id, PrincipalRef Principal, Guid LevelId, string LevelCode, string LevelName, string Effect, Guid? ScopeUnitId, string? ScopeUnitName,
    bool IncludeDescendants, JsonNode? Condition, JsonNode? RowFilter, DateTime? ValidFrom, DateTime? ValidTo,
    Guid? GrantedBy, string? GrantedByName, DateTime GrantedAt, string? Reason, bool Shared = false);

/// <summary>
/// Creates securables and manages their ACLs (inheritance, assignments). Every change is audited; a change that can give
/// someone rights (a grant, the removal of a deny, inheritance restored) runs through the <see cref="IAclChangeGuard"/>
/// (separation of duties between permission levels), and every change of an ACL is first put to the modules' rules about
/// who may make it now (<see cref="IAclChangeRule"/>).
/// </summary>
public sealed class Securables(Db db, AccessService access, AuditService audit, IEnumerable<ISharingPolicy> sharing, IEnumerable<IAclChangeGuard> guards,
    IEnumerable<IAclChangeRule> rules)
{
    private readonly IAclChangeGuard? _guard = guards.SingleOrDefault();
    private readonly IReadOnlyList<IAclChangeRule> _rules = [.. rules];

    /// <summary>The refusal a module's rule gives the person for changing the permissions of <paramref name="target"/> now
    /// (<see cref="IAclChangeRule"/>: a person an open step of a case is about, for that case), or null. The system's own
    /// changes are never refused.</summary>
    public async Task<ApiException?> ChangeRefusal(UserContext who, SecurableRow target, CancellationToken ct = default)
    {
        if (who.IsSystem) return null;
        foreach (var rule in _rules)
            if (await rule.Refusal(who, target, ct) is { } refusal) return refusal;
        return null;
    }

    private async Task DemandChange(UserContext who, SecurableRow target, CancellationToken ct)
    {
        if (await ChangeRefusal(who, target, ct) is { } refusal) throw refusal;
    }

    private async Task DemandChange(UserContext who, Guid securableId, CancellationToken ct)
    {
        if (_rules.Count > 0) await DemandChange(who, await access.Securable(securableId, ct) ?? throw ApiException.NotFound(), ct);
    }

    /// <summary>A change of the ACL <paramref name="securableId"/> reads, in one transaction, through the guard.</summary>
    private Task AclTx(UserContext who, Guid securableId, string change, Func<NpgsqlConnection, NpgsqlTransaction, Task> write, CancellationToken ct) =>
        _guard is { } guard ? guard.Run(who, [securableId], change, write, ct) : db.Tx(write, ct);

    /// <summary>
    /// A change that puts securables under another parent (a document or folder moved, or restored where its folder no
    /// longer is), in one transaction through the guard: each one that inherits, and what inherits under it, then reads
    /// the new parent's ACL, and what has an ACL of its own is held under the new parent's ancestors. <paramref name="moved"/>
    /// are the securables whose parent changes (and those under them), <paramref name="parents"/> the ones they go under;
    /// <paramref name="write"/> makes the change. With nothing moved (an item without permissions of its own only takes
    /// its new folder's scope) it is a plain transaction.
    /// </summary>
    public Task Reparenting(UserContext who, IReadOnlyCollection<Guid> moved, IReadOnlyCollection<Guid> parents, string change,
        Func<NpgsqlConnection, NpgsqlTransaction, Task> write, CancellationToken ct) =>
        _guard is { } guard && moved.Count > 0 ? guard.Run(who, [.. moved.Concat(parents).Distinct()], change, write, ct) : db.Tx(write, ct);

    /// <summary>Creates a securable inheriting from <paramref name="parentId"/> (default: the system root).</summary>
    public async Task<Guid> Create(NpgsqlTransaction tx, string type, Guid? parentId, string? title, Guid? ownerId, Guid? workspaceId, Guid? id = null, CancellationToken ct = default)
    {
        var parent = parentId ?? WellKnown.SystemSecurable;
        var c = tx.Connection!;
        var aclId = await c.ExecuteScalarAsync<Guid?>(tx.Cmd("select acl_id from iam.securables where id = @parent", new { parent }, ct))
            ?? throw new InvalidOperationException($"parent securable {parent} not found");
        var newId = id ?? Uuid7.New();
        await c.ExecuteAsync(tx.Cmd("""
            insert into iam.securables (id, type, parent_id, acl_id, inherits, workspace_id, owner_id, title)
            values (@newId, @type, @parent, @aclId, true, @workspaceId, @ownerId, @title)
            """, new { newId, type, parent, aclId, workspaceId, ownerId, title }, ct));
        return newId;
    }

    public async Task Rename(NpgsqlTransaction tx, Guid id, string title, CancellationToken ct = default)
    {
        await tx.Connection!.ExecuteAsync(tx.Cmd("update iam.securables set title = @title where id = @id", new { id, title }, ct));
        access.InvalidateSecurables();
    }

    /// <summary>Gives the securable its own ACL. With <paramref name="copy"/> the inherited assignments are copied (SharePoint's default).</summary>
    public async Task BreakInheritance(UserContext who, Guid id, bool copy, CancellationToken ct = default)
    {
        await access.Demand(who, id, Perm.ManagePermissions, ct);
        await DemandChange(who, id, ct);
        await db.Tx(async (c, tx) => await BreakInTx(who, tx, id, copy, ct), ct);
        access.InvalidateSecurables();
    }

    private async Task BreakInTx(UserContext who, NpgsqlTransaction tx, Guid id, bool copy, CancellationToken ct)
    {
        var c = tx.Connection!;
        var s = await c.QueryFirstOrDefaultAsync<SecurableRow>(tx.Cmd("select * from iam.securables where id = @id for update", new { id }, ct))
            ?? throw ApiException.NotFound();
        if (!s.Inherits) return;
        if (copy)
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, scope_unit_id, include_descendants,
                  permission_level_id, effect, condition, row_filter, valid_from, valid_to, granted_by, granted_at, reason, shared)
                select gen_random_uuid(), @id, principal_type, principal_id, scope_unit_id, include_descendants,
                  permission_level_id, effect, condition, row_filter, valid_from, valid_to, granted_by, granted_at, reason, shared
                from iam.role_assignments where securable_id = @acl
                """, new { id, acl = s.AclId }, ct));
        await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false where id = @id", new { id }, ct));
        await RepointSubtree(tx, id, id, ct);
        await audit.Write(who, "permissions.inheritance_broken", s.Type, id.ToString(), new { copy, title = s.Title }, s.WorkspaceId, tx, ct);
    }

    public async Task RestoreInheritance(UserContext who, Guid id, CancellationToken ct = default)
    {
        await access.Demand(who, id, Perm.ManagePermissions, ct);
        if (id == WellKnown.SystemSecurable) throw ApiException.BadRequest("ریشهٔ سامانه وراثت ندارد.");
        await DemandChange(who, id, ct);
        await AclTx(who, id, "permissions.inheritance_restored", async (c, tx) =>
        {
            var s = await c.QueryFirstOrDefaultAsync<SecurableRow>(tx.Cmd("select * from iam.securables where id = @id for update", new { id }, ct))
                ?? throw ApiException.NotFound();
            if (s.Inherits) return;
            var parentAcl = await c.ExecuteScalarAsync<Guid>(tx.Cmd("select acl_id from iam.securables where id = @p", new { p = s.ParentId }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.role_assignments where securable_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = true where id = @id", new { id }, ct));
            await RepointSubtree(tx, id, parentAcl, ct);
            await audit.Write(who, "permissions.inheritance_restored", s.Type, id.ToString(), new { title = s.Title }, s.WorkspaceId, tx, ct);
        }, ct);
        access.InvalidateSecurables();
    }

    /// <summary>Sets acl_id of the securable and of every descendant that still inherits.</summary>
    private static Task RepointSubtree(NpgsqlTransaction tx, Guid root, Guid aclId, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(tx.Cmd("""
            with recursive sub(id) as (
              select @root::uuid
              union all
              select s.id from iam.securables s join sub on s.parent_id = sub.id where s.inherits)
            update iam.securables set acl_id = @aclId where id in (select id from sub)
            """, new { root, aclId }, ct));

    /// <summary>
    /// Who may change the ACL of a securable: ManagePermissions on it — on the system root also ManageSecurity
    /// (the security administrator manages global grants). On the root nobody but a system administrator may grant
    /// or revoke a level carrying rights they do not hold themselves (no self-escalation to system administrator).
    /// </summary>
    public static bool CanManageAcl(Perm mine, Guid securableId) =>
        mine.Has(Perm.ManagePermissions) || (securableId == WellKnown.SystemSecurable && mine.Has(Perm.ManageSecurity));

    private static void GuardRootLevel(UserContext who, Guid securableId, Perm mine, Perm levelPerms)
    {
        if (securableId != WellKnown.SystemSecurable || who.IsSystem || who.User?.IsSystemAdmin == true) return;
        if ((levelPerms & ~mine) != Perm.None)
            throw ApiException.Forbidden("سطحی با دسترسی‌هایی بیش از دسترسی خودتان را نمی‌توانید بدهید یا بگیرید.");
    }

    /// <summary>A date without time ("2027-01-01") is a Tehran calendar day: valid from its start, valid to its end.</summary>
    public static DateTime? NormalizeValidity(DateTime? value, bool endOfDay)
    {
        if (value is not { } v) return null;
        if (v.Kind != DateTimeKind.Unspecified) return v.ToUniversalTime();
        if (v.TimeOfDay != TimeSpan.Zero) return Persian.Jalali.FromTehran(v);
        return endOfDay ? Persian.Jalali.FromTehran(v.Date.AddDays(1)).AddSeconds(-1) : Persian.Jalali.FromTehran(v.Date);
    }

    /// <summary>Securable types that are items (one record, document, folder or case): what "share" may open up.
    /// Containers (workspace, form, library, process, report, …) need ManagePermissions.</summary>
    public static readonly IReadOnlySet<string> ItemTypes = new HashSet<string> { "record", "document", "folder", "instance" };

    public async Task<Guid> AddAssignment(UserContext who, Guid securableId, AssignmentInput input, CancellationToken ct = default)
    {
        who.Require();
        var target = await access.Securable(securableId, ct) ?? throw ApiException.NotFound();
        var mine = await access.Effective(who, securableId, ct);
        var level = await db.One<(Guid Id, long Permissions, string Scope, string Code)>(
            "select id, permissions, scope, code from iam.permission_levels where id = @id", new { id = input.PermissionLevelId }, ct);
        if (level.Id == Guid.Empty) throw ApiException.BadRequest("سطح دسترسی پیدا نشد.");
        var levelPerms = (Perm)level.Permissions;
        var share = !CanManageAcl(mine, securableId);
        if (share)
        {
            // sharing: only allow, only levels within the person's own rights, only on items, under the sharing policy,
            // and nothing for the sharer beyond what they hold for good (GuardSelfShare)
            if (!mine.Has(Perm.ShareItems) || input.Effect != "allow" || (levelPerms & ~mine) != Perm.None || !ItemTypes.Contains(target.Type))
                throw ApiException.Forbidden("برای این اشتراک‌گذاری دسترسی کافی ندارید.");
            if (await SharingRefusal(who, target, ct) is { } why) throw ApiException.Forbidden(why);
        }
        await DemandChange(who, target, ct);
        GuardRootLevel(who, securableId, mine, levelPerms);
        input = input with { ValidFrom = NormalizeValidity(input.ValidFrom, endOfDay: false), ValidTo = NormalizeValidity(input.ValidTo, endOfDay: true) };
        if (share)
            foreach (var policy in sharing)
                input = await policy.Check(who, target, input, ct);
        if (input.ValidFrom is { } vf && input.ValidTo is { } vt && vt <= vf) throw ApiException.BadRequest("پایان اعتبار باید بعد از آغاز آن باشد.");
        if (input.ValidTo is { } end && end <= DateTime.UtcNow) throw ApiException.BadRequest("پایان اعتبار گذشته است؛ این دسترسی هرگز برقرار نمی‌شد.");
        if (level.Scope == "global" && securableId != WellKnown.SystemSecurable)
            throw ApiException.BadRequest("سطح‌های سامانه‌ای فقط روی ریشهٔ سامانه داده می‌شوند.");
        if (input.Effect is not ("allow" or "deny")) throw ApiException.BadRequest("نوع دسترسی باید «اجازه» یا «منع» باشد.");
        if (input.PrincipalType != "everyone" && input.PrincipalId is null) throw ApiException.BadRequest("گیرندهٔ دسترسی مشخص نیست.");
        // a unit scope narrows a business role to its holders in that unit (and, with «and sub-units», under it);
        // «and sub-units» means the subtree of the org unit for an org unit, of the scope unit for a role, nothing else
        if (input.ScopeUnitId is { } scope)
        {
            if (input.PrincipalType != "role") throw ApiException.BadRequest("محدودهٔ واحد فقط برای سمت معنا دارد.");
            if (!await db.Scalar<bool>("select exists(select 1 from iam.org_units where id = @scope and deleted_at is null)", new { scope }, ct))
                throw ApiException.BadRequest("واحد سازمانی محدوده پیدا نشد.");
        }
        if (input.IncludeDescendants && !(input.PrincipalType == "org_unit" || (input.PrincipalType == "role" && input.ScopeUnitId is not null)))
            input = input with { IncludeDescendants = false };
        foreach (var cond in new[] { input.Condition, input.RowFilter })
            if (Condition.Validate(cond) is { Count: > 0 } errs) throw ApiException.BadRequest(string.Join(" ", errs));
        if (share) await GuardSelfShare(who, target, input, levelPerms, ct);

        var id = Uuid7.New();
        await AclTx(who, securableId, share ? "permissions.shared" : "permissions.granted", async (c, tx) =>
        {
            var s = await c.QueryFirstOrDefaultAsync<SecurableRow>(tx.Cmd("select * from iam.securables where id = @securableId for update", new { securableId }, ct))
                ?? throw ApiException.NotFound();
            if (s.Inherits)
            {
                if (!input.BreakInheritance) throw ApiException.Conflict("این مورد دسترسی‌ها را از والد به ارث می‌برد؛ ابتدا وراثت را قطع کنید.", "inherits");
                await BreakInTx(who, tx, securableId, copy: true, ct);
            }
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, scope_unit_id, include_descendants,
                  permission_level_id, effect, condition, row_filter, valid_from, valid_to, granted_by, reason, shared)
                values (@id, @securableId, @pt, @pid, @scope, @desc, @level, @effect, @cond, @rf, @vf, @vt, @by, @reason, @share)
                """, new
            {
                id, securableId, pt = input.PrincipalType, pid = input.PrincipalId, scope = input.ScopeUnitId, desc = input.IncludeDescendants,
                level = input.PermissionLevelId, effect = input.Effect, cond = new Jsonb(input.Condition), rf = new Jsonb(input.RowFilter),
                vf = input.ValidFrom, vt = input.ValidTo, by = who.User!.Id, reason = input.Reason, share,
            }, ct));
            await audit.Write(who, share ? "permissions.shared" : "permissions.granted", s.Type, securableId.ToString(),
                new { assignment = id, input.PrincipalType, input.PrincipalId, input.ScopeUnitId, input.IncludeDescendants, level = level.Code, input.Effect, input.ValidTo, input.Reason, title = s.Title }, s.WorkspaceId, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    public async Task RemoveAssignment(UserContext who, Guid securableId, Guid assignmentId, CancellationToken ct = default)
    {
        who.Require();
        var mine = await access.Effective(who, securableId, ct);
        var row = await db.One<(Guid Id, long Permissions, Guid? GrantedBy, bool Shared)>("""
            select ra.id, pl.permissions, ra.granted_by, ra.shared from iam.role_assignments ra join iam.permission_levels pl on pl.id = ra.permission_level_id
            where ra.id = @assignmentId and ra.securable_id = @securableId
            """, new { assignmentId, securableId }, ct);
        // whoever shared an item takes back what they shared, also once they no longer hold «share» there
        var unshare = !CanManageAcl(mine, securableId);
        if (unshare && (row.Id == Guid.Empty || !row.Shared || row.GrantedBy != who.User?.Id)) throw ApiException.Forbidden();
        await DemandChange(who, securableId, ct);
        GuardRootLevel(who, securableId, mine, (Perm)row.Permissions);
        // taking a deny back gives what it withheld
        await AclTx(who, securableId, unshare ? "permissions.share_revoked" : "permissions.revoked", async (c, tx) =>
        {
            var s = await c.QueryFirstOrDefaultAsync<SecurableRow>(tx.Cmd("select * from iam.securables where id = @securableId", new { securableId }, ct))
                ?? throw ApiException.NotFound();
            var gone = await c.QueryFirstOrDefaultAsync<(string PrincipalType, Guid? PrincipalId, string Level, string Effect)?>(tx.Cmd("""
                delete from iam.role_assignments ra using iam.permission_levels pl
                where ra.id = @assignmentId and ra.securable_id = @securableId and pl.id = ra.permission_level_id
                returning ra.principal_type, ra.principal_id, pl.code, ra.effect
                """, new { assignmentId, securableId }, ct)) ?? throw ApiException.NotFound();
            await audit.Write(who, unshare ? "permissions.share_revoked" : "permissions.revoked", s.Type, securableId.ToString(),
                new { assignment = assignmentId, gone.PrincipalType, gone.PrincipalId, level = gone.Level, gone.Effect, title = s.Title }, s.WorkspaceId, tx, ct);
        }, ct);
        access.InvalidateSecurables();
    }

    // ------------------------------------------------------------------ sharing and classification

    /// <summary>
    /// A share reaching the sharer gives them nothing beyond what they hold for good. Their own rights may end (the
    /// grant, or the membership or business role it reaches them through) or hold under a condition (the grant's
    /// condition or row filter, a dynamic group's rule); the share carries none of that, so it would keep the level
    /// theirs past its end or outside its condition. A share naming themselves is refused; one naming everyone, a unit
    /// they are in, a business role they hold or a group they are (or by a dynamic rule may come to be) in may carry
    /// only rights the item's ACL gives them for good: unconditional, started allows without an end, naming them,
    /// everyone, their unit, or a group or business role they hold without an end — not by a dynamic group's rule.
    /// </summary>
    private async Task GuardSelfShare(UserContext who, SecurableRow target, AssignmentInput input, Perm levelPerms, CancellationToken ct)
    {
        var me = who.User!.Id;
        if (input.PrincipalType == "user")
        {
            if (input.PrincipalId == me) throw ApiException.Forbidden("مورد را نمی‌توانید با خودتان به اشتراک بگذارید.");
            return;
        }
        var p = await access.Principals(me, ct);
        var named = new AssignmentRow
        {
            PrincipalType = input.PrincipalType, PrincipalId = input.PrincipalId, ScopeUnitId = input.ScopeUnitId, IncludeDescendants = input.IncludeDescendants,
        };
        if (!AccessService.PrincipalMatches(named, p)
            && !(input.PrincipalType == "group" && input.PrincipalId is { } group && (await access.GroupsByRuleAtOtherMoments(p, ct)).Contains(group)))
            return;
        var groups = (await db.Query<Guid>("""
            with recursive g(id) as (
              select gm.group_id from iam.group_members gm join iam.groups gr on gr.id = gm.group_id and gr.deleted_at is null
              where gm.user_id = @me and gm.expires_at is null
              union
              select gg.parent_id from iam.group_groups gg join g on gg.child_id = g.id)
            select id from g
            """, new { me }, ct)).ToHashSet();
        var roles = (await db.Query<(Guid RoleId, Guid? UnitId, Guid[]? Path)>("""
            select ur.role_id, ur.org_unit_id, ou.path from iam.user_roles ur left join iam.org_units ou on ou.id = ur.org_unit_id
            where ur.user_id = @me and ur.valid_to is null
            """, new { me }, ct)).Select(r => new PrincipalSet.RoleHolding(r.RoleId, r.UnitId, r.Path ?? [])).ToList();
        var lasting = new PrincipalSet { UserId = me, OrgUnitId = p.OrgUnitId, OrgUnitPath = p.OrgUnitPath, Groups = groups, StaticGroups = groups, Roles = roles };
        var now = DateTime.UtcNow;
        var forGood = Perm.None;
        foreach (var a in await access.Acl(target.AclId, ct))
            if (a.Effect == "allow" && Condition.IsEmpty(a.Condition) && Condition.IsEmpty(a.RowFilter) && a.ValidTo is null
                && (a.ValidFrom is not { } from || from <= now) && AccessService.PrincipalMatches(a, lasting))
                forGood |= (Perm)a.Permissions;
        if ((levelPerms & ~forGood) != Perm.None)
            throw ApiException.Forbidden("این گیرنده خودتان را هم در بر می‌گیرد و دسترسی شما به این سطح پایان یا شرطی دارد؛ " +
                                         "اشتراک نمی‌تواند آن را برای خودتان ماندگار کند. با دیگران جداگانه به اشتراک بگذارید.");
    }

    /// <summary>Why the person may not share the item under the sharing policy, or null.</summary>
    public async Task<string?> SharingRefusal(UserContext who, SecurableRow item, CancellationToken ct = default)
    {
        foreach (var policy in sharing)
            if (await policy.Refusal(who, item, ct) is { } why) return why;
        return null;
    }

    /// <summary>The rules the share form offers (<see cref="SharingRules.Open"/> without a policy).</summary>
    public async Task<SharingRules> ShareRules(CancellationToken ct = default) =>
        sharing.FirstOrDefault() is { } policy ? await policy.Rules(ct) : SharingRules.Open;

    public sealed record ShareLevel(Guid Id, string Code, string Name);

    /// <summary>The object levels someone holding <paramref name="mine"/> may share: those within their own rights.</summary>
    public async Task<List<ShareLevel>> ShareLevels(Perm mine, CancellationToken ct = default) =>
        (await db.Query<(Guid Id, string Code, string Name, long Permissions)>(
            "select id, code, name, permissions from iam.permission_levels where scope = 'object' order by sort, name", ct: ct))
        .Where(l => l.Permissions != 0 && ((Perm)l.Permissions & ~mine) == Perm.None)
        .Select(l => new ShareLevel(l.Id, l.Code, l.Name)).ToList();

    public sealed record ShareView(Guid Id, Guid SecurableId, string Type, string? Title, PrincipalRef Principal, string LevelName,
        DateTime? ValidTo, DateTime GrantedAt);

    /// <summary>The shares the person made, newest first. An item they may no longer read shows no title.</summary>
    public async Task<List<ShareView>> SharesBy(UserContext who, CancellationToken ct = default)
    {
        var rows = await db.Query<ShareRow>("""
            select ra.id, ra.securable_id, s.type, s.title, ra.principal_type, ra.principal_id, pl.name as level_name, ra.valid_to, ra.granted_at,
                   coalesce(u.display_name, g.name, ou.name, r.name, 'همه') as principal_name
            from iam.role_assignments ra
            join iam.securables s on s.id = ra.securable_id
            join iam.permission_levels pl on pl.id = ra.permission_level_id
            left join iam.users u on ra.principal_type = 'user' and u.id = ra.principal_id
            left join iam.groups g on ra.principal_type = 'group' and g.id = ra.principal_id
            left join iam.org_units ou on ra.principal_type = 'org_unit' and ou.id = ra.principal_id
            left join iam.roles r on ra.principal_type = 'role' and r.id = ra.principal_id
            where ra.shared and ra.granted_by = @me
            order by ra.granted_at desc, ra.id desc
            limit 500
            """, new { me = who.Id }, ct);
        var list = new List<ShareView>();
        foreach (var r in rows)
            list.Add(new ShareView(r.Id, r.SecurableId, r.Type, await access.Has(who, r.SecurableId, Perm.ViewItems, ct) ? r.Title : null,
                new PrincipalRef(r.PrincipalType, r.PrincipalId, r.PrincipalName, null), r.LevelName, r.ValidTo, r.GrantedAt));
        return list;
    }

    private sealed class ShareRow
    {
        public Guid Id { get; set; }
        public Guid SecurableId { get; set; }
        public string Type { get; set; } = "";
        public string? Title { get; set; }
        public string PrincipalType { get; set; } = "";
        public Guid? PrincipalId { get; set; }
        public string PrincipalName { get; set; } = "";
        public string LevelName { get; set; } = "";
        public DateTime? ValidTo { get; set; }
        public DateTime GrantedAt { get; set; }
    }

    /// <summary>Sets the classification of a securable (whoever manages its permissions); its items carry at least it.</summary>
    public async Task SetSensitivity(UserContext who, Guid securableId, string sensitivity, CancellationToken ct = default)
    {
        who.Require();
        if (!Sensitivity.Levels.Contains(sensitivity)) throw ApiException.BadRequest("طبقه‌بندی باید عمومی، داخلی، محرمانه یا سری باشد.");
        if (securableId == WellKnown.SystemSecurable) throw ApiException.BadRequest("ریشهٔ سامانه طبقه‌بندی ندارد.");
        if (!CanManageAcl(await access.Effective(who, securableId, ct), securableId))
            throw ApiException.Forbidden("طبقه‌بندی را مدیر دسترسی‌های این مورد تعیین می‌کند.");
        await DemandChange(who, securableId, ct);
        await db.Tx(async (c, tx) =>
        {
            var s = await c.QueryFirstOrDefaultAsync<SecurableRow>(tx.Cmd("select * from iam.securables where id = @securableId for update", new { securableId }, ct))
                ?? throw ApiException.NotFound();
            if (s.Sensitivity == sensitivity) return;
            await c.ExecuteAsync(tx.Cmd("update iam.securables set sensitivity = @sensitivity where id = @securableId", new { securableId, sensitivity }, ct));
            await audit.Write(who, "permissions.sensitivity_changed", s.Type, securableId.ToString(),
                new { before = s.Sensitivity, after = sensitivity, title = s.Title }, s.WorkspaceId, tx, ct);
        }, ct);
        access.InvalidateSecurables();
    }

    public async Task<List<AssignmentView>> List(Guid aclId, CancellationToken ct = default) =>
        (await db.Query<AssignmentViewRow>("""
            select ra.id, ra.principal_type, ra.principal_id, ra.permission_level_id as level_id, pl.code as level_code, pl.name as level_name,
                   ra.effect, ra.scope_unit_id, su.name as scope_unit_name, ra.include_descendants, ra.condition, ra.row_filter,
                   ra.valid_from, ra.valid_to, ra.granted_by, gb.display_name as granted_by_name, ra.granted_at, ra.reason, ra.shared,
                   coalesce(u.display_name, g.name, ou.name, r.name, 'همه') as principal_name,
                   coalesce(u.username::text, g.kind, ou.kind, r.code) as principal_detail
            from iam.role_assignments ra
            join iam.permission_levels pl on pl.id = ra.permission_level_id
            left join iam.users u on ra.principal_type = 'user' and u.id = ra.principal_id
            left join iam.groups g on ra.principal_type = 'group' and g.id = ra.principal_id
            left join iam.org_units ou on ra.principal_type = 'org_unit' and ou.id = ra.principal_id
            left join iam.roles r on ra.principal_type = 'role' and r.id = ra.principal_id
            left join iam.org_units su on su.id = ra.scope_unit_id
            left join iam.users gb on gb.id = ra.granted_by
            where ra.securable_id = @aclId
            order by ra.effect desc, pl.sort, principal_name
            """, new { aclId }, ct))
        .Select(r => new AssignmentView(r.Id, new PrincipalRef(r.PrincipalType, r.PrincipalId, r.PrincipalName, r.PrincipalDetail),
            r.LevelId, r.LevelCode, r.LevelName, r.Effect, r.ScopeUnitId, r.ScopeUnitName, r.IncludeDescendants, r.Condition, r.RowFilter,
            r.ValidFrom, r.ValidTo, r.GrantedBy, r.GrantedByName, r.GrantedAt, r.Reason, r.Shared)).ToList();

    private sealed class AssignmentViewRow
    {
        public Guid Id { get; set; }
        public string PrincipalType { get; set; } = "";
        public Guid? PrincipalId { get; set; }
        public string PrincipalName { get; set; } = "";
        public string? PrincipalDetail { get; set; }
        public Guid LevelId { get; set; }
        public string LevelCode { get; set; } = "";
        public string LevelName { get; set; } = "";
        public string Effect { get; set; } = "";
        public Guid? ScopeUnitId { get; set; }
        public string? ScopeUnitName { get; set; }
        public bool IncludeDescendants { get; set; }
        public JsonNode? Condition { get; set; }
        public JsonNode? RowFilter { get; set; }
        public DateTime? ValidFrom { get; set; }
        public DateTime? ValidTo { get; set; }
        public Guid? GrantedBy { get; set; }
        public string? GrantedByName { get; set; }
        public DateTime GrantedAt { get; set; }
        public string? Reason { get; set; }
        public bool Shared { get; set; }
    }
}
