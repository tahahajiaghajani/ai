using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;

namespace Raval.Modules.Workspaces;

public sealed record WorkspaceInput(string Key, string Name, string? Description, string? Icon, string? Color);

public sealed class WorkspaceRow
{
    public Guid Id { get; set; }
    public Guid SecurableId { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Icon { get; set; }
    public string? Color { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ArchivedAt { get; set; }
}

/// <summary>Workspaces ("فضای کاری", like SharePoint sites): the containers of forms, processes, libraries and
/// reports, and the top of their permission inheritance.</summary>
public sealed class WorkspacesModule : IModule
{
    public int Order => 20;
    public string Name => "workspaces";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.Group("/workspaces", "workspaces");

        g.MapGet("/", async (bool? archived, UserContext who, Db db, AccessService access, CancellationToken ct) =>
        {
            var all = (await db.Query<WorkspaceRow>("select * from core.workspaces where (@archived is true) = (archived_at is not null) order by name",
                new { archived }, ct)).ToList();
            var result = new List<object>();
            foreach (var w in all)
            {
                var p = await access.Effective(who, w.SecurableId, ct);
                if (p.Has(Perm.BrowseStructure)) result.Add(new { w.Id, w.SecurableId, w.Key, w.Name, w.Description, w.Icon, w.Color, w.CreatedAt, permissions = Perms.Codes(p) });
            }
            return Results.Ok(result);
        });

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, Db db, AccessService access, CancellationToken ct) =>
        {
            var w = await db.One<WorkspaceRow>("select * from core.workspaces where id = @id", new { id }, ct) ?? throw ApiException.NotFound();
            var p = await access.Effective(who, w.SecurableId, ct);
            if (!p.Has(Perm.BrowseStructure)) throw ApiException.NotFound();
            return Results.Ok(new { w.Id, w.SecurableId, w.Key, w.Name, w.Description, w.Icon, w.Color, w.CreatedAt, w.ArchivedAt, permissions = Perms.Codes(p) });
        });

        g.MapPost("/", async (WorkspaceInput input, UserContext who, Db db, AccessService access, Securables securables, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.CreateWorkspaces, ct);
            Validate(input);
            var id = Guid.CreateVersion7();
            await db.Tx(async (c, tx) =>
            {
                var sid = await securables.Create(tx, "workspace", WellKnown.SystemSecurable, input.Name, who.Id, id, ct: ct);
                await c.ExecuteAsync(tx.Cmd("""
                    insert into core.workspaces (id, securable_id, key, name, description, icon, color, created_by)
                    values (@id, @sid, @Key, @Name, @Description, @Icon, @Color, @by)
                    """, new { id, sid, input.Key, input.Name, input.Description, input.Icon, input.Color, by = who.Id }, ct));
                // the new workspace gets its own ACL (nothing inherited from the system root, whose grants are global): the creator gets full control
                await c.ExecuteAsync(tx.Cmd("update iam.securables set inherits = false, acl_id = @sid where id = @sid", new { sid }, ct));
                await c.ExecuteAsync(tx.Cmd("""
                    insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, granted_by, reason)
                    values (gen_random_uuid(), @sid, 'user', @uid, @lvl, @uid, 'سازندهٔ فضای کاری')
                    """, new { sid, uid = who.Id, lvl = BuiltinLevels.FullControl.Id }, ct));
                await audit.Write(who, "workspace.created", "workspace", id.ToString(), input, id, tx, ct);
            }, ct);
            access.InvalidateSecurables();
            return Results.Ok(new { id });
        });

        g.MapPut("/{id:guid}", async (Guid id, WorkspaceInput input, UserContext who, Db db, AccessService access, Securables securables, AuditService audit, CancellationToken ct) =>
        {
            var w = await db.One<WorkspaceRow>("select * from core.workspaces where id = @id", new { id }, ct) ?? throw ApiException.NotFound();
            await access.Demand(who, w.SecurableId, Perm.ManageWorkspace, ct);
            Validate(input);
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("update core.workspaces set key = @Key, name = @Name, description = @Description, icon = @Icon, color = @Color where id = @id",
                    new { id, input.Key, input.Name, input.Description, input.Icon, input.Color }, ct));
                await securables.Rename(tx, w.SecurableId, input.Name, ct);
                await audit.Write(who, "workspace.updated", "workspace", id.ToString(), input, id, tx, ct);
            }, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/archive", async (Guid id, bool? restore, UserContext who, Db db, AccessService access, AuditService audit, CancellationToken ct) =>
        {
            var w = await db.One<WorkspaceRow>("select * from core.workspaces where id = @id", new { id }, ct) ?? throw ApiException.NotFound();
            await access.Demand(who, w.SecurableId, Perm.ManageWorkspace, ct);
            await db.Exec("update core.workspaces set archived_at = case when @restore then null else now() end where id = @id", new { id, restore = restore == true }, ct);
            await audit.Write(who, restore == true ? "workspace.restored" : "workspace.archived", "workspace", id.ToString(), workspaceId: id, ct: ct);
            return Results.Ok(new { ok = true });
        });
    }

    private static void Validate(WorkspaceInput i)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(i.Name)) errors["name"] = ["نام لازم است."];
        if (string.IsNullOrWhiteSpace(i.Key) || !System.Text.RegularExpressions.Regex.IsMatch(i.Key, "^[a-z][a-z0-9_-]{1,40}$"))
            errors["key"] = ["کلید باید با حرف لاتین کوچک شروع شود و فقط حرف، عدد، - و _ داشته باشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }
}
