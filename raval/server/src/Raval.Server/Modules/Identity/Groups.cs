using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;

namespace Raval.Modules.Identity;

public sealed record GroupInput(string? Name, string? Description, string? Kind, JsonNode? Rule, List<Guid>? Owners);
public sealed record MembersInput(List<Guid>? UserIds, DateTime? ExpiresAt);
public sealed record MemberUpdateInput(DateTime? ExpiresAt);
public sealed record ChildGroupInput(Guid GroupId);
public sealed record RuleInput(JsonNode? Rule);
public sealed record OwnersInput(List<Guid>? UserIds);

/// <summary>
/// Groups: local (members by hand, optional expiry), dynamic (a membership rule over user.* evaluated by the access
/// engine) and directory groups (kind ldap, kept by the directory sync and read-only here). Groups nest without
/// cycles (a child's members are members of the parent). Owners manage the members of their local group.
/// </summary>
public sealed class GroupService(Db db, AccessService access, AuditService audit, PrincipalDirectory directory, SodService sod, SettingsService settings)
{
    private sealed class GroupRow
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string Kind { get; set; } = "local";
        public JsonNode? Rule { get; set; }
    }

    private async Task<GroupRow> Load(Guid id, CancellationToken ct) =>
        await db.One<GroupRow>("select id, name, description, kind, rule from iam.groups where id = @id and deleted_at is null", new { id }, ct)
        ?? throw ApiException.NotFound("گروه پیدا نشد.");

    /// <summary>Global "manage groups", or ownership of this group for membership changes.</summary>
    public async Task DemandManage(UserContext who, Guid groupId, bool ownersAllowed, CancellationToken ct)
    {
        var me = who.Require();
        if ((await access.Global(who, ct)).Has(Perm.ManageGroups)) return;
        if (ownersAllowed && await db.Scalar<bool>("select exists(select 1 from iam.group_owners where group_id = @groupId and user_id = @u)", new { groupId, u = me.Id }, ct))
            return;
        throw ApiException.Forbidden();
    }

    /// <summary>
    /// What the next sign-in or sync may change for an administrator whose own account comes from the directory (the
    /// directory, not Raval, says which directory groups and department they have): the local groups the group
    /// mappings fill, with every group those are nested in, and the unit their department lands in (as if departments
    /// were matched: switching that on is not theirs to do) with its path. Null for anyone else.
    /// </summary>
    private sealed record Pending(HashSet<Guid> Groups, Guid? UnitId, Guid[] UnitPath);

    private async Task<Pending?> PendingFor(UserContext who, CancellationToken ct)
    {
        if (who.User is not { IsSystemAdmin: false } me) return null;
        var a = await db.One<(bool Ldap, string? Department, Guid? OrgUnitId)>(
            "select source = 'ldap', attributes->>'department', org_unit_id from iam.users where id = @id and deleted_at is null", new { id = me.Id }, ct);
        if (!a.Ldap) return null;
        var s = await settings.Get<DirectorySettings>(ct);
        var targets = s.GroupMappings.Where(m => !string.IsNullOrWhiteSpace(m.DirectoryGroup)).Select(m => m.GroupId).Distinct().ToArray();
        var groups = targets.Length == 0 ? [] : await access.GroupsAndParents(targets, ct);
        var unit = await DirectoryService.Placement(s, a.Department, d => db.Scalar<Guid?>(DirectoryService.UnitNamedSql, new { department = d }, ct), mapDepartments: true)
                   ?? a.OrgUnitId;
        var path = unit is { } u ? await db.Scalar<Guid[]>("select path from iam.org_units where id = @u", new { u }, ct) ?? [u] : [];
        return new Pending(groups, unit, path);
    }

    /// <summary>
    /// Whether a change of what the group carries concerns the acting administrator: they are in it today (directly,
    /// nested or by a dynamic rule), or the directory may put them in it at their next sign-in (<see cref="PendingFor"/>).
    /// </summary>
    private async Task<bool> ConcernsActor(UserContext who, Guid groupId, CancellationToken ct) =>
        await access.ActorIn(who, "group", groupId, ct) || (await PendingFor(who, ct))?.Groups.Contains(groupId) == true;

    /// <summary>
    /// Whether a dynamic group's new rule takes the acting person in or out: as they are today, or as the directory may
    /// make them at their next sign-in (<see cref="PendingFor"/>: in the groups mappings fill, in the unit their
    /// department lands in) — at any moment, and as the engine reads a dynamic rule: without a network address and
    /// without the dynamic groups (<see cref="PrincipalSet.RuleContext"/>), not as this request would.
    /// </summary>
    private async Task<bool> RuleFlipsForActor(UserContext who, JsonNode? before, JsonNode? after, CancellationToken ct)
    {
        if (who.User is not { } me) return false;
        var p = await access.Principals(me.Id, ct);
        // a dynamic group without a rule has no members (AccessService reads only rules that exist)
        bool Flips(ConditionContext c) => RuleChange.MayDiffer(before ?? RuleChange.Never, c, after ?? RuleChange.Never, c, RuleChange.Use.DynamicGroup);
        if (Flips(p.RuleContext())) return true;
        if (await PendingFor(who, ct) is not { } next) return false;
        return Flips(new PrincipalSet
        {
            UserId = p.UserId, Username = p.Username, Title = p.Title, EmployeeNo = p.EmployeeNo, ManagerId = p.ManagerId, Active = p.Active,
            IsSystemAdmin = p.IsSystemAdmin, OrgUnitId = next.UnitId, OrgUnitPath = next.UnitPath, Groups = [.. p.Groups, .. next.Groups],
            StaticGroups = [.. p.StaticGroups ?? p.Groups, .. next.Groups], Roles = p.Roles, Attributes = p.Attributes, UnitPaths = p.UnitPaths,
        }.RuleContext());
    }

    public static List<string> ValidateRule(JsonNode? rule)
    {
        if (rule is null || Condition.IsEmpty(rule)) return ["قاعدهٔ عضویت گروه پویا خالی است."];
        var errors = Condition.Validate(rule, f => f.StartsWith("user.", StringComparison.Ordinal) || f.StartsWith("env.", StringComparison.Ordinal));
        return errors;
    }

    // ------------------------------------------------------------------------------------------ queries
    public async Task<Paged<JsonObject>> List(string? q, string? kind, int page, int pageSize, Guid? ownedBy, CancellationToken ct)
    {
        var p = new PageQuery(page, pageSize);
        var term = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q.Trim()) + "%";
        const string where = """
            where g.deleted_at is null and (@term::text is null or core.fa_normalize(g.name || ' ' || coalesce(g.description, '')) like @term)
              and (@kind::text is null or g.kind = @kind)
              and (@ownedBy::uuid is null or exists(select 1 from iam.group_owners o where o.group_id = g.id and o.user_id = @ownedBy))
            """;
        var args = new { term, kind, ownedBy, p.SafeSize, p.Offset };
        var items = await db.Rows($"""
            select g.id, g.name, g.description, g.kind, g.rule, g.external_id, g.created_at, g.last_synced_at,
                   (select count(*) from iam.group_members gm where gm.group_id = g.id and (gm.expires_at is null or gm.expires_at > now()))::int as direct_members,
                   (select count(*) from iam.group_groups gg where gg.parent_id = g.id)::int as child_groups,
                   (select count(*) from iam.group_groups gg where gg.child_id = g.id)::int as parent_groups,
                   (select count(*) from iam.role_assignments ra where ra.principal_type = 'group' and ra.principal_id = g.id)::int as grants,
                   (select string_agg(u.display_name, '، ' order by u.display_name) from iam.group_owners o join iam.users u on u.id = o.user_id where o.group_id = g.id) as owners
            from iam.groups g
            {where}
            order by g.name
            limit @SafeSize offset @Offset
            """, args, ct);
        var total = await db.Scalar<long>($"select count(*) from iam.groups g {where}", args, ct);
        return new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize);
    }

    public async Task<JsonObject> Get(Guid id, CancellationToken ct)
    {
        var g = await db.Row("""
            select g.id, g.name, g.description, g.kind, g.rule, g.external_id, g.directory_dn, g.created_at, g.updated_at, g.last_synced_at,
                   (select count(*) from iam.group_members gm where gm.group_id = g.id and (gm.expires_at is null or gm.expires_at > now()))::int as direct_members
            from iam.groups g where g.id = @id and g.deleted_at is null
            """, new { id }, ct) ?? throw ApiException.NotFound("گروه پیدا نشد.");
        g["owners"] = new JsonArray([.. (await db.Rows("""
            select u.id, u.username::text as username, u.display_name from iam.group_owners o join iam.users u on u.id = o.user_id
            where o.group_id = @id order by u.display_name
            """, new { id }, ct)).Cast<JsonNode>()]);
        g["children"] = new JsonArray([.. (await db.Rows("""
            select c.id, c.name, c.kind from iam.group_groups gg join iam.groups c on c.id = gg.child_id and c.deleted_at is null
            where gg.parent_id = @id order by c.name
            """, new { id }, ct)).Cast<JsonNode>()]);
        g["parents"] = new JsonArray([.. (await db.Rows("""
            select p.id, p.name, p.kind from iam.group_groups gg join iam.groups p on p.id = gg.parent_id and p.deleted_at is null
            where gg.child_id = @id order by p.name
            """, new { id }, ct)).Cast<JsonNode>()]);
        g["effectiveMembers"] = (await directory.GroupMembers(id, ct)).Count;
        return g;
    }

    public async Task<Paged<JsonObject>> Members(Guid id, bool effective, string? q, int page, int pageSize, CancellationToken ct)
    {
        var grp = await Load(id, ct);
        var p = new PageQuery(page, pageSize);
        var term = string.IsNullOrWhiteSpace(q) ? null : "%" + PersianText.Normalize(q.Trim()) + "%";
        if (effective || grp.Kind == "dynamic")
        {
            var ids = (await directory.GroupMembers(id, ct)).ToArray();
            var args = new { ids, term, p.SafeSize, p.Offset, id };
            const string where = "where u.id = any(@ids) and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text) like @term)";
            var items = await db.Rows($"""
                select u.id as user_id, u.username::text as username, u.display_name, u.title, ou.name as org_unit_name,
                       gm.expires_at, gm.source, gm.added_at, (gm.user_id is not null) as direct
                from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
                left join iam.group_members gm on gm.group_id = @id and gm.user_id = u.id
                {where} order by u.display_name, u.username limit @SafeSize offset @Offset
                """, args, ct);
            var total = await db.Scalar<long>($"select count(*) from iam.users u {where}", args, ct);
            return new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize);
        }
        var a = new { id, term, p.SafeSize, p.Offset };
        const string w = "where gm.group_id = @id and u.deleted_at is null and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text) like @term)";
        var list = await db.Rows($"""
            select gm.user_id, u.username::text as username, u.display_name, u.title, ou.name as org_unit_name, u.status,
                   gm.expires_at, coalesce(gm.expires_at <= now(), false) as expired, gm.source, gm.added_at, ab.display_name as added_by_name, true as direct
            from iam.group_members gm join iam.users u on u.id = gm.user_id
            left join iam.org_units ou on ou.id = u.org_unit_id left join iam.users ab on ab.id = gm.added_by
            {w} order by u.display_name, u.username limit @SafeSize offset @Offset
            """, a, ct);
        var count = await db.Scalar<long>($"select count(*) from iam.group_members gm join iam.users u on u.id = gm.user_id {w}", a, ct);
        return new Paged<JsonObject>(list, count, p.SafePage, p.SafeSize);
    }

    public async Task<object> PreviewRule(JsonNode? rule, CancellationToken ct)
    {
        var errors = ValidateRule(rule);
        if (errors.Count > 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["rule"] = [.. errors] });
        var ids = await directory.MatchRule(rule!, ct);
        var sample = await db.Rows("""
            select u.id, u.username::text as username, u.display_name, u.title, ou.name as org_unit_name
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
            where u.id = any(@ids) order by u.display_name limit 100
            """, new { ids = ids.ToArray() }, ct);
        return new { count = ids.Count, sample };
    }

    // ------------------------------------------------------------------------------------------ changes
    private static Dictionary<string, string[]> ValidateInput(GroupInput i, string kind)
    {
        var errors = new Dictionary<string, string[]>();
        var name = PersianText.Clean(i.Name);
        if (name.Length == 0) errors["name"] = ["نام گروه لازم است."];
        else if (name.Length > 200) errors["name"] = ["نام گروه بیش از حد بلند است."];
        if (kind == "dynamic" && ValidateRule(i.Rule) is { Count: > 0 } re) errors["rule"] = [.. re];
        return errors;
    }

    private async Task CheckName(string name, Guid? self, CancellationToken ct)
    {
        if (await db.Scalar<bool>("select exists(select 1 from iam.groups where name = @name and deleted_at is null and id is distinct from @self)", new { name, self }, ct))
            throw ApiException.Conflict($"گروهی با نام «{name}» وجود دارد.", "duplicate_name");
    }

    public async Task<Guid> Create(UserContext who, GroupInput input, CancellationToken ct)
    {
        var kind = input.Kind ?? "local";
        if (kind is not ("local" or "dynamic")) throw ApiException.BadRequest("گروه‌های Active Directory با همگام‌سازی ساخته می‌شوند.");
        var errors = ValidateInput(input, kind);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        var name = PersianText.Clean(input.Name);
        await CheckName(name, null, ct);
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.groups (id, name, description, kind, rule, created_by, updated_at) values (@id, @name, @d, @kind, @rule, @by, now())
                """, new { id, name, d = IdentityText.Trim(input.Description), kind, rule = new Jsonb(kind == "dynamic" ? input.Rule : null), by = who.User?.Id }, ct));
            foreach (var o in (input.Owners ?? []).Distinct())
                await c.ExecuteAsync(tx.Cmd("insert into iam.group_owners (group_id, user_id) select @id, @o where exists(select 1 from iam.users where id = @o and deleted_at is null) on conflict do nothing", new { id, o }, ct));
            await audit.Log(who, "group.created", "group", id.ToString(), new { name, kind, rule = input.Rule, owners = input.Owners }, tx: tx, ct: ct);
        }, ct);
        if (kind == "dynamic") access.InvalidatePrincipals();
        return id;
    }

    public async Task Update(UserContext who, Guid id, GroupInput input, CancellationToken ct)
    {
        var g = await Load(id, ct);
        if (g.Kind == "ldap")
        {
            // directory groups: only the description and owners are local
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("update iam.groups set description = @d, updated_at = now() where id = @id", new { id, d = IdentityText.Trim(input.Description) }, ct));
                if (input.Owners is not null) await ReplaceOwners(c, tx, id, input.Owners, ct);
                await audit.Log(who, "group.updated", "group", id.ToString(), new { description = input.Description, owners = input.Owners }, tx: tx, ct: ct);
            }, ct);
            return;
        }
        var errors = ValidateInput(input, g.Kind);
        if (errors.Count > 0) throw ApiException.Validation(errors);
        var name = PersianText.Clean(input.Name);
        await CheckName(name, id, ct);
        // a new rule changes who is in the group, and so who holds what the group carries (the actor too, when the
        // rule answers differently for them, today or after their next directory sign-in)
        var ruleChanged = g.Kind == "dynamic" && !JsonNode.DeepEquals(g.Rule, input.Rule);
        if (ruleChanged)
            await access.DemandGrantable(who, "group", id, ct, self: await RuleFlipsForActor(who, g.Rule, input.Rule, ct));
        await sod.Guard(who, "group.updated", async (c, tx, check) =>
        {
            // separation of duties: whoever the new rule takes in now holds the group (and what it is given)
            if (ruleChanged) await check.BeforeGroups([id], ct);
            await c.ExecuteAsync(tx.Cmd("update iam.groups set name = @name, description = @d, rule = @rule, updated_at = now() where id = @id",
                new { id, name, d = IdentityText.Trim(input.Description), rule = new Jsonb(g.Kind == "dynamic" ? input.Rule : null) }, ct));
            if (input.Owners is not null) await ReplaceOwners(c, tx, id, input.Owners, ct);
            await audit.Log(who, "group.updated", "group", id.ToString(), new
            {
                name = name != g.Name ? new { from = g.Name, to = name } : null,
                rule = g.Kind == "dynamic" && !JsonNode.DeepEquals(g.Rule, input.Rule) ? new { from = g.Rule, to = input.Rule } : null,
                owners = input.Owners,
            }, tx: tx, ct: ct);
        }, ct);
        if (g.Kind == "dynamic") access.InvalidatePrincipals();
        access.InvalidateSecurables();
    }

    private static async Task ReplaceOwners(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction tx, Guid id, List<Guid> owners, CancellationToken ct)
    {
        await c.ExecuteAsync(tx.Cmd("delete from iam.group_owners where group_id = @id and user_id <> all(@owners)", new { id, owners = owners.ToArray() }, ct));
        foreach (var o in owners.Distinct())
            await c.ExecuteAsync(tx.Cmd("insert into iam.group_owners (group_id, user_id) select @id, @o where exists(select 1 from iam.users where id = @o and deleted_at is null) on conflict do nothing", new { id, o }, ct));
    }

    public async Task SetOwners(UserContext who, Guid id, List<Guid> owners, CancellationToken ct)
    {
        _ = await Load(id, ct);
        await db.Tx(async (c, tx) =>
        {
            await ReplaceOwners(c, tx, id, owners, ct);
            await audit.Log(who, "group.owners_changed", "group", id.ToString(), new { owners }, tx: tx, ct: ct);
        }, ct);
    }

    /// <summary>The people of a group and of the groups nested in it, enabled or not (unexpired memberships).</summary>
    private static async Task<Guid[]> PeopleUnder(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction tx, Guid groupId, CancellationToken ct) =>
    [
        .. await c.QueryAsync<Guid>(tx.Cmd("""
            with recursive sub(id) as (select @groupId::uuid union select gg.child_id from iam.group_groups gg join sub on gg.parent_id = sub.id)
            select distinct gm.user_id from iam.group_members gm join sub on sub.id = gm.group_id
            where gm.expires_at is null or gm.expires_at > now()
            """, new { groupId }, ct)),
    ];

    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        var g = await Load(id, ct);
        await access.DemandGrantable(who, "group", id, ct, self: await ConcernsActor(who, id, ct));
        await sod.Guard(who, "group.deleted", async (c, tx, check) =>
        {
            // separation of duties: its people lose the group, the groups above it and what they are given; a deny among
            // that withheld a level, and a dynamic group may read their groups (a dynamic group's people: anyone its rule takes in)
            if (g.Kind == "dynamic") await check.BeforeGroups([id], ct);
            else await check.Before(await PeopleUnder(c, tx, id, ct), ct);
            var grants = await c.ExecuteAsync(tx.Cmd("delete from iam.role_assignments where principal_type = 'group' and principal_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.group_groups where parent_id = @id or child_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.group_owners where group_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("delete from iam.sod_rules where (left_type = 'group' and left_id = @id) or (right_type = 'group' and right_id = @id)", new { id }, ct));
            var members = await c.ExecuteAsync(tx.Cmd("delete from iam.group_members where group_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update iam.groups set deleted_at = now() where id = @id", new { id }, ct));
            await audit.Log(who, "group.deleted", "group", id.ToString(), new { g.Name, g.Kind, grants, members }, tx: tx, ct: ct);
        }, ct);
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
    }

    public async Task AddMembers(UserContext who, Guid id, List<Guid> userIds, DateTime? expiresAt, CancellationToken ct)
    {
        var g = await Load(id, ct);
        if (g.Kind != "local") throw ApiException.Conflict(g.Kind == "dynamic" ? "اعضای گروه پویا با قاعدهٔ آن تعیین می‌شوند." : "اعضای گروه Active Directory از دامنه همگام می‌شوند.", "read_only");
        var expires = Dates.Utc(expiresAt, endOfDay: true);
        if (expires is { } e && e <= DateTime.UtcNow) throw ApiException.BadRequest("تاریخ پایان عضویت گذشته است.");
        var ids = userIds.Distinct().ToArray();
        if (ids.Length == 0) throw ApiException.BadRequest("کاربری انتخاب نشده است.");
        await access.DemandGrantable(who, "group", id, ct, self: who.User is { } me && ids.Contains(me.Id));
        await sod.Guard(who, "group.members_added", async (c, tx, check) =>
        {
            var found = (await c.QueryAsync<Guid>(tx.Cmd("select id from iam.users where id = any(@ids) and deleted_at is null", new { ids }, ct))).ToHashSet();
            if (found.Count != ids.Length) throw ApiException.BadRequest("بعضی از کاربران پیدا نشدند.");
            // separation of duties: adding someone again renews their membership, which counts as gaining it
            await check.Before(ids, ct, SodWithout.Membership(id));
            foreach (var u in ids)
            {
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.group_members (group_id, user_id, expires_at, added_by, source) values (@id, @u, @expires, @by, 'manual')
                    on conflict (group_id, user_id) do update set expires_at = excluded.expires_at, added_by = excluded.added_by
                    """, new { id, u, expires, by = who.User?.Id }, ct));
            }
            await audit.Log(who, "group.members_added", "group", id.ToString(), new { group = g.Name, users = ids, expiresAt = expires }, tx: tx, ct: ct);
        }, ct);
        foreach (var u in ids) access.InvalidatePrincipals(u);
    }

    public async Task UpdateMember(UserContext who, Guid id, Guid userId, DateTime? expiresAt, CancellationToken ct)
    {
        var g = await Load(id, ct);
        if (g.Kind != "local") throw ApiException.Conflict("اعضای این گروه فقط‌خواندنی است.", "read_only");
        var expires = Dates.Utc(expiresAt, endOfDay: true);
        await access.DemandGrantable(who, "group", id, ct, self: userId == who.User?.Id);
        await sod.Guard(who, "group.member_changed", async (c, tx, check) =>
        {
            // renewing or extending a membership is holding the group again: the same separation-of-duties check as adding;
            // ending it is held as removing it is
            await check.Before([userId], ct, expires is { } end && end <= DateTime.UtcNow ? null : SodWithout.Membership(id));
            var n = await c.ExecuteAsync(tx.Cmd("update iam.group_members set expires_at = @expires where group_id = @id and user_id = @userId", new { id, userId, expires }, ct));
            if (n == 0) throw ApiException.NotFound("این کاربر عضو گروه نیست.");
            await audit.Log(who, "group.member_changed", "group", id.ToString(), new { user = userId, expiresAt = expires }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(userId);
    }

    public async Task RemoveMember(UserContext who, Guid id, Guid userId, CancellationToken ct)
    {
        var g = await Load(id, ct);
        if (g.Kind != "local") throw ApiException.Conflict("اعضای این گروه فقط‌خواندنی است.", "read_only");
        await access.DemandGrantable(who, "group", id, ct, self: userId == who.User?.Id);
        await sod.Guard(who, "group.member_removed", async (c, tx, check) =>
        {
            // separation of duties: leaving a group gives what a deny on it (or on a group above it) withheld, and a
            // dynamic group may read the person's groups
            await check.Before([userId], ct);
            var n = await c.ExecuteAsync(tx.Cmd("delete from iam.group_members where group_id = @id and user_id = @userId", new { id, userId }, ct));
            if (n == 0) throw ApiException.NotFound("این کاربر عضو گروه نیست.");
            await audit.Log(who, "group.member_removed", "group", id.ToString(), new { group = g.Name, user = userId }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals(userId);
    }

    public async Task AddChild(UserContext who, Guid parentId, Guid childId, CancellationToken ct)
    {
        var parent = await Load(parentId, ct);
        var child = await Load(childId, ct);
        if (parentId == childId) throw ApiException.BadRequest("گروه نمی‌تواند عضو خودش باشد.");
        if (parent.Kind != "local") throw ApiException.Conflict("فقط گروه محلی گروه زیرمجموعه می‌پذیرد.", "read_only");
        if (child.Kind == "dynamic") throw ApiException.BadRequest("گروه پویا عضو گروه دیگر نمی‌شود؛ قاعدهٔ آن را در گروه پویای والد بنویسید.");
        // every member of the child becomes a member of the parent and of the groups above it (the actor too when
        // they are, or the directory may make them, one of the child's people)
        await access.DemandGrantable(who, "group", parentId, ct, self: await ConcernsActor(who, childId, ct));
        await sod.Guard(who, "group.child_added", async (c, tx, check) =>
        {
            // cycle: the parent must not already be inside the child's subtree
            var cycle = await c.ExecuteScalarAsync<bool>(tx.Cmd("""
                with recursive d(id) as (select @childId::uuid union select gg.child_id from iam.group_groups gg join d on gg.parent_id = d.id)
                select exists(select 1 from d where id = @parentId)
                """, new { childId, parentId }, ct));
            if (cycle) throw ApiException.BadRequest($"«{parent.Name}» خودش زیرمجموعهٔ «{child.Name}» است؛ این کار حلقه می‌سازد.");
            // separation of duties: each of the child's people (enabled or not) now also holds the parent and the groups above it
            await check.Before(await PeopleUnder(c, tx, childId, ct), ct);
            await c.ExecuteAsync(tx.Cmd("insert into iam.group_groups (parent_id, child_id) values (@parentId, @childId) on conflict do nothing", new { parentId, childId }, ct));
            await audit.Log(who, "group.child_added", "group", parentId.ToString(), new { parent = parent.Name, child = child.Name, childId }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals();
    }

    public async Task RemoveChild(UserContext who, Guid parentId, Guid childId, CancellationToken ct)
    {
        var parent = await Load(parentId, ct);
        if (parent.Kind == "ldap") throw ApiException.Conflict("ساختار گروه‌های Active Directory از دامنه همگام می‌شود.", "read_only");
        await access.DemandGrantable(who, "group", parentId, ct, self: await ConcernsActor(who, childId, ct));
        await sod.Guard(who, "group.child_removed", async (c, tx, check) =>
        {
            // separation of duties: the child's people leave the parent and the groups above it, and what a deny there withheld comes back
            await check.Before(await PeopleUnder(c, tx, childId, ct), ct);
            var n = await c.ExecuteAsync(tx.Cmd("delete from iam.group_groups where parent_id = @parentId and child_id = @childId", new { parentId, childId }, ct));
            if (n == 0) throw ApiException.NotFound();
            await audit.Log(who, "group.child_removed", "group", parentId.ToString(), new { parent = parent.Name, childId }, tx: tx, ct: ct);
        }, ct);
        access.InvalidatePrincipals();
    }

    // ------------------------------------------------------------------------------------------ endpoints
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/groups", "identity");
        g.MapGet("/", async (string? q, string? kind, int? page, int? pageSize, bool? owned, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            var me = who.Require();
            var manage = (await access.Global(who, ct)).Has(Perm.ManageGroups);
            if (!manage && owned != true) throw ApiException.Forbidden();
            return Results.Ok(await groups.List(q, kind, page ?? 1, pageSize ?? 50, manage && owned != true ? null : me.Id, ct));
        });
        g.MapGet("/{id:guid}", async (Guid id, UserContext who, GroupService groups, CancellationToken ct) =>
        {
            await groups.DemandManage(who, id, ownersAllowed: true, ct);
            return Results.Ok(await groups.Get(id, ct));
        });
        g.MapPost("/", async (GroupInput input, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageGroups, ct);
            return Results.Ok(new { id = await groups.Create(who, input, ct) });
        });
        g.MapPut("/{id:guid}", async (Guid id, GroupInput input, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageGroups, ct);
            await groups.Update(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageGroups, ct);
            await groups.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPut("/{id:guid}/owners", async (Guid id, OwnersInput input, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageGroups, ct);
            await groups.SetOwners(who, id, input.UserIds ?? [], ct);
            return Results.Ok(new { ok = true });
        });
        g.MapGet("/{id:guid}/members", async (Guid id, bool? effective, string? q, int? page, int? pageSize, UserContext who, GroupService groups, CancellationToken ct) =>
        {
            await groups.DemandManage(who, id, ownersAllowed: true, ct);
            return Results.Ok(await groups.Members(id, effective == true, q, page ?? 1, pageSize ?? 50, ct));
        });
        g.MapPost("/{id:guid}/members", async (Guid id, MembersInput input, UserContext who, GroupService groups, CancellationToken ct) =>
        {
            await groups.DemandManage(who, id, ownersAllowed: true, ct);
            await groups.AddMembers(who, id, input.UserIds ?? [], input.ExpiresAt, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPut("/{id:guid}/members/{userId:guid}", async (Guid id, Guid userId, MemberUpdateInput input, UserContext who, GroupService groups, CancellationToken ct) =>
        {
            await groups.DemandManage(who, id, ownersAllowed: true, ct);
            await groups.UpdateMember(who, id, userId, input.ExpiresAt, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/{id:guid}/members/{userId:guid}", async (Guid id, Guid userId, UserContext who, GroupService groups, CancellationToken ct) =>
        {
            await groups.DemandManage(who, id, ownersAllowed: true, ct);
            await groups.RemoveMember(who, id, userId, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/children", async (Guid id, ChildGroupInput input, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageGroups, ct);
            await groups.AddChild(who, id, input.GroupId, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/{id:guid}/children/{childId:guid}", async (Guid id, Guid childId, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageGroups, ct);
            await groups.RemoveChild(who, id, childId, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/preview-rule", async (RuleInput input, UserContext who, AccessService access, GroupService groups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageGroups, ct);
            return Results.Ok(await groups.PreviewRule(input.Rule, ct));
        });
    }
}
