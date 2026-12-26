using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;

namespace Raval.Modules.Identity;

/// <summary>
/// Access reports for security officers and auditors:
/// "everything a person/group/unit/role can access" (each ACL a grant applies to, the level, how it reaches the
/// principal and how many items inherit it) and the oversharing report (SharePoint Data Access Governance):
/// items open to everyone or very large groups, unique-permission counts per workspace, direct user grants,
/// orphaned and expired grants.
/// </summary>
public sealed class AccessReportService(Db db, AccessService access, PrincipalDirectory directory)
{
    private sealed class GrantRow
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
        public string LevelName { get; set; } = "";
        public string LevelCode { get; set; } = "";
        public string? PrincipalName { get; set; }
        public string SType { get; set; } = "";
        public string? STitle { get; set; }
        public Guid? WorkspaceId { get; set; }
        public string? WorkspaceName { get; set; }
        public string Sensitivity { get; set; } = "internal";
        public bool Inherits { get; set; }
    }

    private const string GrantSelect = """
        select ra.id, ra.securable_id, ra.principal_type, ra.principal_id, ra.scope_unit_id, ra.include_descendants, ra.permission_level_id,
               ra.effect, ra.condition, ra.row_filter, ra.valid_from, ra.valid_to, pl.permissions, pl.name as level_name, pl.code as level_code,
               coalesce(u.display_name, g.name, ou.name, r.name, 'همهٔ کاربران') as principal_name,
               s.type as s_type, s.title as s_title, s.workspace_id, w.name as workspace_name, s.sensitivity, s.inherits
        from iam.role_assignments ra
        join iam.permission_levels pl on pl.id = ra.permission_level_id
        join iam.securables s on s.id = ra.securable_id
        left join core.workspaces w on w.id = s.workspace_id
        left join iam.users u on ra.principal_type = 'user' and u.id = ra.principal_id
        left join iam.groups g on ra.principal_type = 'group' and g.id = ra.principal_id
        left join iam.org_units ou on ra.principal_type = 'org_unit' and ou.id = ra.principal_id
        left join iam.roles r on ra.principal_type = 'role' and r.id = ra.principal_id
        """;

    // ------------------------------------------------------------------------------------------ principal report
    /// <summary>
    /// The person or group a principal report is about, read after the permission check: the endpoints take both as
    /// optional so that someone without permission is refused (403) before anything they sent is read.
    /// </summary>
    public static (string Type, Guid Id) Subject(string? type, Guid? id) =>
        string.IsNullOrWhiteSpace(type) || id is not { } i || i == Guid.Empty
            ? throw ApiException.BadRequest("نوع و شناسهٔ گیرنده را بدهید.")
            : (type, i);

    public async Task<object> Principal(string type, Guid id, CancellationToken ct)
    {
        List<GrantRow> grants;
        string name;
        PrincipalSet? person = null;
        switch (type)
        {
            case "user":
            {
                person = await access.Principals(id, ct);
                name = await db.Scalar<string?>("select display_name from iam.users where id = @id", new { id }, ct) ?? throw ApiException.NotFound("کاربر پیدا نشد.");
                var rows = await db.Query<GrantRow>(GrantSelect + """
                     where ra.principal_type = 'everyone'
                        or (ra.principal_type = 'user' and ra.principal_id = @id)
                        or (ra.principal_type = 'group' and ra.principal_id = any(@groups))
                        or (ra.principal_type = 'org_unit' and ra.principal_id = any(@units))
                        or (ra.principal_type = 'role' and ra.principal_id = any(@roles))
                    """, new { id, groups = person.Groups.ToArray(), units = person.OrgUnitPath, roles = person.Roles.Select(r => r.RoleId).Distinct().ToArray() }, ct);
                grants = rows.Where(g => AccessService.PrincipalMatches(ToAssignment(g), person)).ToList();
                break;
            }
            case "group":
                name = await db.Scalar<string?>("select name from iam.groups where id = @id and deleted_at is null", new { id }, ct) ?? throw ApiException.NotFound("گروه پیدا نشد.");
                grants = (await db.Query<GrantRow>(GrantSelect + """
                     where ra.principal_type = 'group' and ra.principal_id in (
                       with recursive up(gid) as (select @id::uuid union select gg.parent_id from iam.group_groups gg join up on gg.child_id = up.gid)
                       select gid from up)
                    """, new { id }, ct)).ToList();
                break;
            case "org_unit":
            {
                var unit = await db.One<(string Name, Guid[] Path)>("select name, path from iam.org_units where id = @id and deleted_at is null", new { id }, ct);
                if (unit.Name is null) throw ApiException.NotFound("واحد پیدا نشد.");
                name = unit.Name;
                grants = (await db.Query<GrantRow>(GrantSelect + """
                     where ra.principal_type = 'org_unit' and (ra.principal_id = @id or (ra.include_descendants and ra.principal_id = any(@path)))
                    """, new { id, path = unit.Path }, ct)).ToList();
                break;
            }
            case "role":
                name = await db.Scalar<string?>("select name from iam.roles where id = @id", new { id }, ct) ?? throw ApiException.NotFound("سمت پیدا نشد.");
                grants = (await db.Query<GrantRow>(GrantSelect + " where ra.principal_type = 'role' and ra.principal_id = @id", new { id }, ct)).ToList();
                break;
            default:
                throw ApiException.BadRequest("نوع گیرنده باید user، group، org_unit یا role باشد.");
        }

        var roots = grants.Select(g => g.SecurableId).Distinct().ToArray();
        var inherited = (await db.Query<(Guid AclId, string Type, int Count)>("""
            select acl_id, type, count(*)::int from iam.securables where acl_id = any(@roots) and id <> acl_id group by acl_id, type
            """, new { roots }, ct)).GroupBy(x => x.AclId).ToDictionary(x => x.Key, x => x.ToDictionary(y => y.Type, y => y.Count));
        var now = DateTime.UtcNow;
        var items = new List<object>();
        foreach (var group in grants.GroupBy(g => g.SecurableId)
                     .OrderBy(g => g.First().WorkspaceName, ProcessCulture.PersianOrder).ThenBy(g => g.First().STitle, ProcessCulture.PersianOrder))
        {
            var s = group.First();
            string[]? effective = null;
            if (person is not null)
            {
                var e = await access.EffectiveFor(id, s.SecurableId, null, ct);
                effective = [.. Perms.Codes(e)];
            }
            var byType = inherited.GetValueOrDefault(s.SecurableId) ?? [];
            items.Add(new
            {
                securable = new { id = s.SecurableId, type = s.SType, title = s.STitle, s.WorkspaceId, s.WorkspaceName, s.Sensitivity },
                inheritedCount = byType.Values.Sum(),
                inheritedByType = byType,
                effective,
                grants = group.Select(g => new
                {
                    assignmentId = g.Id, level = g.LevelName, g.LevelCode, g.Effect,
                    via = new { type = g.PrincipalType, id = g.PrincipalId, name = g.PrincipalName },
                    condition = g.Condition is not null, rowFilter = g.RowFilter is not null, g.ValidFrom, g.ValidTo,
                    active = (g.ValidFrom is null || g.ValidFrom <= now) && (g.ValidTo is null || g.ValidTo > now),
                    permissions = Perms.Codes((Perm)g.Permissions),
                }),
            });
        }
        return new
        {
            principal = new { type, id, name },
            systemAdmin = person?.IsSystemAdmin ?? false,
            active = person?.Active,
            global = person is null ? null : Perms.Codes(await access.EffectiveFor(id, WellKnown.SystemSecurable, null, ct) & (Perm)Perms.GlobalMask),
            items,
        };
    }

    private static AssignmentRow ToAssignment(GrantRow g) => new()
    {
        Id = g.Id, SecurableId = g.SecurableId, PrincipalType = g.PrincipalType, PrincipalId = g.PrincipalId, ScopeUnitId = g.ScopeUnitId,
        IncludeDescendants = g.IncludeDescendants, PermissionLevelId = g.PermissionLevelId, Effect = g.Effect, Condition = g.Condition,
        RowFilter = g.RowFilter, ValidFrom = g.ValidFrom, ValidTo = g.ValidTo, Permissions = g.Permissions,
    };

    // ------------------------------------------------------------------------------------------ oversharing
    /// <summary>Rights that expose data: a grant to everyone (or a very large group) counts as oversharing only with one of
    /// them (the administration home counts the same).</summary>
    public const Perm Exposure = Perm.ViewItems | Perm.EditItems | Perm.DeleteItems | Perm.ExportData | Perm.ViewSensitive | Perm.ManagePermissions;

    public async Task<object> Oversharing(int largeGroup, int uniqueLimit, CancellationToken ct)
    {
        largeGroup = Math.Clamp(largeGroup, 1, 1_000_000);
        var activeUsers = await db.Scalar<long>("select count(*) from iam.users where deleted_at is null and status = 'active'", ct: ct);
        var all = (await db.Query<GrantRow>(GrantSelect + " where ra.effect = 'allow' and ra.securable_id <> @root", new { root = WellKnown.SystemSecurable }, ct)).ToList();
        var inheritedCounts = (await db.Query<(Guid AclId, int Count)>(
            "select acl_id, count(*)::int from iam.securables where id <> acl_id group by acl_id", ct: ct)).ToDictionary(x => x.AclId, x => x.Count);

        object Row(GrantRow g, int? people = null)
        {
            var p = (Perm)g.Permissions;
            var severity = g.Sensitivity is "confidential" or "secret" || (p & (Perm.EditItems | Perm.DeleteItems | Perm.ManagePermissions | Perm.ViewSensitive)) != Perm.None
                ? "high" : "medium";
            return new
            {
                assignmentId = g.Id, severity,
                securable = new { id = g.SecurableId, type = g.SType, title = g.STitle, g.WorkspaceId, g.WorkspaceName, g.Sensitivity },
                inheritedCount = inheritedCounts.GetValueOrDefault(g.SecurableId),
                principal = new { type = g.PrincipalType, id = g.PrincipalId, name = g.PrincipalName },
                people, level = g.LevelName, permissions = Perms.Codes(p), condition = g.Condition is not null, rowFilter = g.RowFilter is not null, g.ValidTo,
            };
        }

        var everyone = all.Where(g => g.PrincipalType == "everyone" && ((Perm)g.Permissions & Exposure) != Perm.None)
            .Select(g => Row(g, (int)activeUsers)).ToList();

        var large = new List<object>();
        var sizes = new Dictionary<(string, Guid), int>();
        foreach (var g in all.Where(g => g.PrincipalType is "group" or "org_unit" or "role" && g.PrincipalId is not null && ((Perm)g.Permissions & Exposure) != Perm.None))
        {
            var key = (g.PrincipalType + (g.IncludeDescendants ? "+" : "") + g.ScopeUnitId, g.PrincipalId!.Value);
            if (!sizes.TryGetValue(key, out var size))
                sizes[key] = size = (await directory.UsersOf(g.PrincipalType, g.PrincipalId, g.ScopeUnitId, g.IncludeDescendants, ct)).Count;
            if (size >= largeGroup || (activeUsers >= 20 && size >= activeUsers * 0.5)) large.Add(Row(g, size));
        }

        var unique = await db.Rows("""
            select s.workspace_id, w.name as workspace_name,
                   count(*) filter (where not s.inherits)::int as unique_acls, count(*)::int as securables,
                   count(*) filter (where not s.inherits and s.type not in ('workspace'))::int as unique_items
            from iam.securables s left join core.workspaces w on w.id = s.workspace_id
            where s.type <> 'system'
            group by s.workspace_id, w.name
            order by count(*) filter (where not s.inherits) desc
            """, ct: ct);
        foreach (var u in unique) u["overLimit"] = (u["uniqueItems"]?.GetValue<int>() ?? 0) > uniqueLimit;

        var direct = all.Where(g => g.PrincipalType == "user").OrderByDescending(g => g.WorkspaceName, ProcessCulture.PersianOrder).Take(500).Select(g => Row(g, 1)).ToList();
        var directByWorkspace = all.Where(g => g.PrincipalType == "user").GroupBy(g => (g.WorkspaceId, g.WorkspaceName))
            .Select(x => new { workspaceId = x.Key.WorkspaceId, workspaceName = x.Key.WorkspaceName, grants = x.Count(), securables = x.Select(y => y.SecurableId).Distinct().Count() })
            .OrderByDescending(x => x.grants).ToList();

        var orphaned = await db.Rows("""
            select ra.id as assignment_id, ra.securable_id, s.title as securable_title, s.type as securable_type, w.name as workspace_name,
                   ra.principal_type, ra.principal_id, coalesce(u.display_name, g.name, ou.name, r.name) as principal_name,
                   case when ra.principal_type = 'user' and u.id is null then 'missing'
                        when ra.principal_type = 'user' and u.deleted_at is not null then 'deleted'
                        when ra.principal_type = 'user' and u.status <> 'active' then 'disabled'
                        when ra.principal_type = 'group' and (g.id is null or g.deleted_at is not null) then 'deleted'
                        when ra.principal_type = 'org_unit' and (ou.id is null or ou.deleted_at is not null) then 'deleted'
                        when ra.principal_type = 'role' and r.id is null then 'deleted' end as problem,
                   pl.name as level
            from iam.role_assignments ra
            join iam.securables s on s.id = ra.securable_id
            join iam.permission_levels pl on pl.id = ra.permission_level_id
            left join core.workspaces w on w.id = s.workspace_id
            left join iam.users u on ra.principal_type = 'user' and u.id = ra.principal_id
            left join iam.groups g on ra.principal_type = 'group' and g.id = ra.principal_id
            left join iam.org_units ou on ra.principal_type = 'org_unit' and ou.id = ra.principal_id
            left join iam.roles r on ra.principal_type = 'role' and r.id = ra.principal_id
            where (ra.principal_type = 'user' and (u.id is null or u.deleted_at is not null or u.status <> 'active'))
               or (ra.principal_type = 'group' and (g.id is null or g.deleted_at is not null))
               or (ra.principal_type = 'org_unit' and (ou.id is null or ou.deleted_at is not null))
               or (ra.principal_type = 'role' and r.id is null)
            order by s.title limit 500
            """, ct: ct);
        var expired = await db.Rows("""
            select ra.id as assignment_id, ra.securable_id, s.title as securable_title, s.type as securable_type, ra.principal_type,
                   coalesce(u.display_name, g.name, ou.name, r.name, 'همهٔ کاربران') as principal_name, pl.name as level, ra.valid_to
            from iam.role_assignments ra
            join iam.securables s on s.id = ra.securable_id
            join iam.permission_levels pl on pl.id = ra.permission_level_id
            left join iam.users u on ra.principal_type = 'user' and u.id = ra.principal_id
            left join iam.groups g on ra.principal_type = 'group' and g.id = ra.principal_id
            left join iam.org_units ou on ra.principal_type = 'org_unit' and ou.id = ra.principal_id
            left join iam.roles r on ra.principal_type = 'role' and r.id = ra.principal_id
            where ra.valid_to is not null and ra.valid_to <= now()
            order by ra.valid_to desc limit 500
            """, ct: ct);

        return new
        {
            summary = new
            {
                activeUsers,
                everyone = everyone.Count,
                largeGroups = large.Count,
                directGrants = all.Count(g => g.PrincipalType == "user"),
                workspacesOverLimit = unique.Count(u => u["overLimit"]!.GetValue<bool>()),
                orphaned = orphaned.Count,
                expired = expired.Count,
                thresholds = new { largeGroup, uniqueLimit },
            },
            everyone,
            large,
            unique,
            directByWorkspace,
            direct,
            orphaned,
            expired,
        };
    }

    /// <summary>Securables with their own permissions in a workspace (or everywhere), with assignment counts.</summary>
    public Task<List<JsonObject>> Unique(Guid? workspaceId, CancellationToken ct) => db.Rows("""
        select s.id, s.type, s.title, s.parent_id, p.title as parent_title, s.workspace_id, w.name as workspace_name, s.sensitivity, s.created_at,
               (select count(*) from iam.role_assignments ra where ra.securable_id = s.id)::int as assignments,
               (select count(*) from iam.role_assignments ra where ra.securable_id = s.id and ra.principal_type = 'user')::int as user_grants,
               (select count(*) from iam.securables c where c.acl_id = s.id and c.id <> s.id)::int as inherited_by
        from iam.securables s
        left join iam.securables p on p.id = s.parent_id
        left join core.workspaces w on w.id = s.workspace_id
        where not s.inherits and s.type <> 'system' and (@workspaceId::uuid is null or s.workspace_id = @workspaceId)
        order by w.name nulls first, s.type, s.title
        limit 2000
        """, new { workspaceId }, ct);

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/access", "identity");
        g.MapGet("/principal", async (string? type, Guid? id, UserContext who, AccessService access, AccessReportService reports, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            var (t, i) = AccessReportService.Subject(type, id);
            return Results.Ok(await reports.Principal(t, i, ct));
        });
        g.MapGet("/oversharing", async (int? largeGroup, int? uniqueLimit, UserContext who, AccessService access, AccessReportService reports, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await reports.Oversharing(largeGroup ?? 100, uniqueLimit ?? 50, ct));
        });
        g.MapGet("/unique", async (Guid? workspaceId, UserContext who, AccessService access, AccessReportService reports, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await reports.Unique(workspaceId, ct));
        });
        g.MapGet("/workspaces", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            return Results.Ok(await db.Rows("select id, securable_id, key, name, archived_at from core.workspaces order by name", ct: ct));
        });
        // securables by title (pickers of access reviews and reports)
        g.MapGet("/securables", async (string? q, UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
            var term = "%" + Raval.Core.Persian.PersianText.Normalize(q ?? "") + "%";
            return Results.Ok(await db.Rows("""
                select s.id, s.type, s.title, s.inherits, s.acl_id, w.name as workspace_name
                from iam.securables s left join core.workspaces w on w.id = s.workspace_id
                where core.fa_normalize(coalesce(s.title, '') || ' ' || coalesce(w.name, '')) like @term
                order by (s.type = 'system') desc, (s.type = 'workspace') desc, w.name nulls first, s.title limit 50
                """, new { term }, ct));
        });
    }
}
