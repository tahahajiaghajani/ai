using System.Globalization;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;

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
                if (p.Has(Perm.BrowseStructure)) result.Add(new { w.Id, w.SecurableId, w.Key, w.Name, w.Description, w.Icon, w.Color, w.CreatedAt, w.ArchivedAt, permissions = Perms.Codes(p) });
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
            Results.Ok(new { id = await Create(who, input, db, access, securables, audit, ct) }));

        // settings («تنظیمات» on the workspace page): name, description, icon and colour. The key stays what the workspace
        // was made with (others name it by its key); sent, it must be that one.
        g.MapPut("/{id:guid}", async (Guid id, WorkspaceInput input, UserContext who, Db db, AccessService access, Securables securables, AuditService audit, CancellationToken ct) =>
        {
            var w = await db.One<WorkspaceRow>("select * from core.workspaces where id = @id", new { id }, ct) ?? throw ApiException.NotFound();
            await access.Demand(who, w.SecurableId, Perm.ManageWorkspace, ct);
            if (!string.IsNullOrWhiteSpace(input.Key) && input.Key != w.Key)
                throw ApiException.Validation(new Dictionary<string, string[]> { ["key"] = ["کلید فضای کاری پس از ساخت آن تغییر نمی‌کند."] });
            input = input with { Key = w.Key };
            Validate(input);
            var clean = input with { Name = input.Name.Trim(), Description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim() };
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("update core.workspaces set name = @Name, description = @Description, icon = @Icon, color = @Color where id = @id",
                    new { id, clean.Name, clean.Description, clean.Icon, clean.Color }, ct));
                await securables.Rename(tx, w.SecurableId, clean.Name, ct);
                await audit.Write(who, "workspace.updated", "workspace", id.ToString(), clean, id, tx, ct);
            }, ct);
            return Results.Ok(new { ok = true });
        });

        // archive (frozen: WorkspaceGuard) or restore. Refused while cases of the workspace's processes, or of other
        // workspaces' processes that work with its forms, run (RunningCases): they would be left with steps nobody may
        // complete. Asking for the state the workspace is in changes nothing.
        g.MapPost("/{id:guid}/archive", async (Guid id, bool? restore, UserContext who, Db db, AccessService access, AuditService audit, CancellationToken ct) =>
        {
            var w = await db.One<WorkspaceRow>("select * from core.workspaces where id = @id", new { id }, ct) ?? throw ApiException.NotFound();
            await access.Demand(who, w.SecurableId, Perm.ManageWorkspace, ct);
            var back = restore == true;
            DateTime? archivedAt = null;
            await db.Tx(async (c, tx) =>
            {
                // the row's update lock: writes in flight (they key-share lock it) end first, writes after this see the archive
                var was = await c.QueryFirstAsync<DateTime?>(tx.Cmd("select archived_at from core.workspaces where id = @id for update", new { id }, ct));
                if (back == (was is null)) { archivedAt = was; return; }
                if (!back)
                {
                    var (own, others) = await c.QueryFirstAsync<(long, long)>(tx.Cmd(RunningCases, new { id }, ct));
                    if (own > 0)
                        throw ApiException.Conflict($"در فرایندهای این فضای کاری {Fa(own)} پروندهٔ در جریان هست؛ نخست آن‌ها را به پایان برسانید یا لغو کنید، سپس فضای کاری را بایگانی کنید.", "in_use");
                    if (others > 0)
                        throw ApiException.Conflict($"{Fa(others)} پروندهٔ در جریان از فرایندهای فضاهای کاری دیگر با فرم‌های این فضای کاری کار می‌کند؛ نخست آن‌ها را به پایان برسانید یا لغو کنید، سپس فضای کاری را بایگانی کنید.", "in_use");
                }
                archivedAt = await c.ExecuteScalarAsync<DateTime?>(tx.Cmd("update core.workspaces set archived_at = case when @back then null else now() end where id = @id returning archived_at",
                    new { id, back }, ct));
                await audit.Write(who, back ? "workspace.restored" : "workspace.archived", "workspace", id.ToString(),
                    new { w.Key, w.Name, archivedAt = back ? was : archivedAt }, id, tx, ct);
            }, ct);
            return Results.Ok(new { ok = true, archivedAt });
        });
    }

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    /// <summary>
    /// The active and suspended cases an archive would leave with steps nobody may complete: those of the workspace's own
    /// processes, and those of other workspaces' processes that work with its forms (a form's key is unique across
    /// workspaces) — their version shows one at a start or a step or saves records in one (a «formRecord» task), their
    /// case record is in one, or an open step shows one. The same forms <c>ProcessEngine.RulesOf</c> reads a case through.
    /// </summary>
    private const string RunningCases = """
        with keys as (
          select key from forms.forms where workspace_id = @id and deleted_at is null
        ), versions as (
          select v.id from bpm.process_versions v
          where v.id in (select version_id from bpm.instances where status in ('active', 'suspended'))
            and exists (
              select 1 from jsonb_each(case when jsonb_typeof(v.model->'nodes') = 'object' then v.model->'nodes' else '{}'::jsonb end) n(node_id, node)
              where node #>> '{config,form,key}' in (select key from keys)
                 or (node #>> '{config,connector,type}' = 'formRecord' and node #>> '{config,connector,formKey}' in (select key from keys)))
        )
        select count(*) filter (where p.workspace_id = @id), count(*) filter (where p.workspace_id <> @id)
        from bpm.instances i join bpm.processes p on p.id = i.process_id
        where i.status in ('active', 'suspended')
          and (p.workspace_id = @id
               or i.version_id in (select id from versions)
               or i.case_form_key in (select key from keys)
               or exists (select 1 from bpm.tasks t join forms.forms f on f.id = t.form_id
                          where t.instance_id = i.id and t.status in ('open', 'waiting') and f.workspace_id = @id))
        """;

    /// <summary>Creates a workspace as <paramref name="who"/> (what POST /api/workspaces does; the demo seeder calls it too):
    /// demands «ساخت فضای کاری», gives the workspace its own ACL with full control for the creator, audits
    /// <c>workspace.created</c>. Returns the workspace id.</summary>
    public static async Task<Guid> Create(UserContext who, WorkspaceInput input, Db db, AccessService access, Securables securables, AuditService audit,
        CancellationToken ct)
    {
        await access.DemandGlobal(who, Perm.CreateWorkspaces, ct);
        Validate(input);
        var id = Uuid7.New();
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
        return id;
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
