using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Realtime;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

public sealed record AccessRequestInput(Guid SecurableId, Guid PermissionLevelId, string? Reason, DateTime? ValidTo);
/// <param name="GrantOn">item (default: the requested securable, inheritance is broken with a copy) | acl (where its permissions are defined)</param>
public sealed record AccessDecisionInput(string? Note, Guid? PermissionLevelId, DateTime? ValidTo, string? GrantOn);

/// <summary>
/// Access requests (SharePoint "request access"): a person asks for a permission level on a securable; the people
/// who manage its permissions are notified and approve (an assignment is created, optionally for a limited time or a
/// lower level) or reject. Nobody approves their own request (four eyes); everything is audited.
/// </summary>
public sealed class AccessRequestService(Db db, AccessService access, Securables securables, AuditService audit, Notifier notifier, PrincipalDirectory directory, SettingsService settings)
{
    private sealed class RequestRow
    {
        public Guid Id { get; set; }
        public Guid SecurableId { get; set; }
        public Guid RequesterId { get; set; }
        public Guid PermissionLevelId { get; set; }
        public string? Reason { get; set; }
        public string Status { get; set; } = "";
        public DateTime? ValidTo { get; set; }
    }

    private async Task<RequestRow> Load(Guid id, CancellationToken ct) =>
        await db.One<RequestRow>("select id, securable_id, requester_id, permission_level_id, reason, status, valid_to from iam.access_requests where id = @id", new { id }, ct)
        ?? throw ApiException.NotFound("درخواست پیدا نشد.");

    /// <summary>
    /// Whether the person can grant a level on the securable, as the permissions panel decides it: they manage its
    /// permissions (on the system root «manage security» does) and, on the root, the level is within their own rights
    /// (system administrators any). The request lists, the approver notifications and the decisions all ask this.
    /// </summary>
    private async Task<bool> CanDecide(UserContext who, Guid securableId, long levelPermissions, CancellationToken ct)
    {
        var mine = await access.Effective(who, securableId, ct);
        if (!Securables.CanManageAcl(mine, securableId)) return false;
        return securableId != WellKnown.SystemSecurable || who.User?.IsSystemAdmin == true || ((Perm)levelPermissions & ~mine) == Perm.None;
    }

    private Task<long> LevelPermissions(Guid levelId, CancellationToken ct) =>
        db.Scalar<long>("select permissions from iam.permission_levels where id = @levelId", new { levelId }, ct);

    private async Task<UserContext?> ContextOf(Guid userId, CancellationToken ct)
    {
        var u = await db.One<(Guid Id, string Username, string DisplayName, Guid? OrgUnitId, bool IsSystemAdmin)>("""
            select id, username::text, display_name, org_unit_id, is_system_admin from iam.users where id = @userId and deleted_at is null and status = 'active'
            """, new { userId }, ct);
        return u.Id == Guid.Empty ? null : UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, ""));
    }

    /// <summary>What the request page shows for a securable: its title (only when the person may see it), their current rights, requestable levels.</summary>
    public async Task<object> Target(UserContext who, Guid securableId, CancellationToken ct)
    {
        var s = await access.Securable(securableId, ct) ?? throw ApiException.NotFound("مورد پیدا نشد.");
        var mine = await access.Effective(who, securableId, ct);
        var levels = await db.Rows("""
            select id, code, name, description, scope from iam.permission_levels where scope = @scope order by sort, name
            """, new { scope = securableId == WellKnown.SystemSecurable ? "global" : "object" }, ct);
        var pending = await db.Rows("""
            select r.id, r.permission_level_id, pl.name as level_name, r.created_at from iam.access_requests r
            join iam.permission_levels pl on pl.id = r.permission_level_id
            where r.securable_id = @securableId and r.requester_id = @u and r.status = 'pending'
            """, new { securableId, u = who.Id }, ct);
        return new
        {
            securable = new { s.Id, s.Type, title = mine.Has(Perm.BrowseStructure) || securableId == WellKnown.SystemSecurable ? s.Title : null },
            mine = Perms.Codes(securableId == WellKnown.SystemSecurable ? await access.Global(who, ct) : mine),
            levels,
            pending,
        };
    }

    public async Task<Guid> Create(UserContext who, AccessRequestInput input, CancellationToken ct)
    {
        var me = who.Require();
        if (!(await settings.Get<IdentitySettings>(ct)).AccessRequestsEnabled)
            throw ApiException.BadRequest("درخواست دسترسی در این سامانه خاموش است؛ با مدیر دسترسی‌ها تماس بگیرید.", "requests_disabled");
        var s = await access.Securable(input.SecurableId, ct) ?? throw ApiException.NotFound("مورد پیدا نشد.");
        var level = await db.One<(Guid Id, string Name, long Permissions, string Scope)>(
            "select id, name, permissions, scope from iam.permission_levels where id = @id", new { id = input.PermissionLevelId }, ct);
        if (level.Id == Guid.Empty) throw ApiException.BadRequest("سطح دسترسی پیدا نشد.");
        if (level.Scope == "global" && s.Id != WellKnown.SystemSecurable) throw ApiException.BadRequest("سطح‌های سامانه‌ای فقط روی ریشهٔ سامانه درخواست می‌شوند.");
        if (string.IsNullOrWhiteSpace(input.Reason)) throw ApiException.Validation(new Dictionary<string, string[]> { ["reason"] = ["دلیل درخواست را بنویسید."] });
        var validTo = Dates.Utc(input.ValidTo, endOfDay: true);
        if (validTo is { } v && v <= DateTime.UtcNow) throw ApiException.BadRequest("تاریخ پایان گذشته است.");
        var current = s.Id == WellKnown.SystemSecurable ? await access.Global(who, ct) : await access.Effective(who, s.Id, ct);
        if (current.Has((Perm)level.Permissions)) throw ApiException.Conflict("این دسترسی را هم‌اکنون دارید.", "already_granted");
        if (await db.Scalar<bool>("""
                select exists(select 1 from iam.access_requests where securable_id = @sid and requester_id = @u and permission_level_id = @l and status = 'pending')
                """, new { sid = s.Id, u = me.Id, l = level.Id }, ct))
            throw ApiException.Conflict("درخواست مشابهی در انتظار تصمیم است.", "duplicate");

        // the people who can decide it: the securable's permission managers (on the system root the security
        // administrators whose own rights cover the level); else the system administrators
        var approvers = new List<Guid>();
        foreach (var u in s.Id == WellKnown.SystemSecurable
                     ? (await directory.UsersWith(s.Id, Perm.ManageSecurity, 50, ct)).Union(await directory.UsersWith(s.Id, Perm.ManagePermissions, 50, ct))
                     : await directory.UsersWith(s.Id, Perm.ManagePermissions, 50, ct))
            if (u != me.Id && await ContextOf(u, ct) is { } ctx && await CanDecide(ctx, s.Id, level.Permissions, ct)) approvers.Add(u);
        if (approvers.Count == 0)
            approvers = (await db.Query<Guid>("select id from iam.users where is_system_admin and deleted_at is null and status = 'active' and id <> @me order by created_at limit 20",
                new { me = me.Id }, ct)).ToList();

        var id = Guid.CreateVersion7();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.access_requests (id, securable_id, requester_id, permission_level_id, reason, valid_to)
                values (@id, @sid, @u, @l, @reason, @validTo)
                """, new { id, sid = s.Id, u = me.Id, l = level.Id, reason = input.Reason.Trim(), validTo }, ct));
            await audit.Log(who, "access_request.created", s.Type, s.Id.ToString(), new { request = id, level = level.Name, input.Reason, validTo, approvers = approvers.Count }, s.WorkspaceId, tx, ct);
            foreach (var a in approvers)
                await notifier.Add(tx, Notice.Of(a, "access.request", "درخواست دسترسی تازه",
                    $"{who.DisplayName} برای «{s.Title ?? "یک مورد"}» سطح «{level.Name}» را درخواست کرده است: {input.Reason.Trim()}",
                    "/my-access?tab=approvals", new { request = id }), ct);
        }, ct);
        return id;
    }

    private const string Select = """
        select r.id, r.securable_id, s.type as securable_type, s.title as securable_title, s.workspace_id, w.name as workspace_name,
               r.requester_id, u.display_name as requester_name, u.username::text as requester_username, ou.name as requester_unit,
               r.permission_level_id, pl.name as level_name, r.reason, r.valid_to, r.status, r.created_at,
               r.decided_by, d.display_name as decided_by_name, r.decided_at, r.decision_note, r.assignment_id, gl.name as granted_level_name
        from iam.access_requests r
        join iam.securables s on s.id = r.securable_id
        left join core.workspaces w on w.id = s.workspace_id
        join iam.users u on u.id = r.requester_id
        left join iam.org_units ou on ou.id = u.org_unit_id
        join iam.permission_levels pl on pl.id = r.permission_level_id
        left join iam.permission_levels gl on gl.id = r.granted_level_id
        left join iam.users d on d.id = r.decided_by
        """;

    public async Task<List<JsonObject>> Mine(UserContext who, CancellationToken ct)
    {
        var rows = await db.Rows(Select + " where r.requester_id = @u order by r.created_at desc limit 200", new { u = who.Id }, ct);
        // security trimming: the title of something the person cannot browse stays hidden
        foreach (var r in rows)
        {
            var sid = Guid.Parse(r["securableId"]!.GetValue<string>());
            if (sid != WellKnown.SystemSecurable && !await access.Has(who, sid, Perm.BrowseStructure, ct))
            {
                r["securableTitle"] = null;
                r["workspaceName"] = null;
            }
        }
        return rows;
    }

    public async Task<List<JsonObject>> Approvals(UserContext who, CancellationToken ct)
    {
        var rows = await db.Rows(Select + " where r.status = 'pending' and r.requester_id <> @u order by r.created_at limit 500", new { u = who.Id }, ct);
        var levels = (await db.Query<(Guid Id, long Permissions)>("select id, permissions from iam.permission_levels", ct: ct)).ToDictionary(x => x.Id, x => x.Permissions);
        var result = new List<JsonObject>();
        foreach (var r in rows)
            if (await CanDecide(who, Guid.Parse(r["securableId"]!.GetValue<string>()), levels.GetValueOrDefault(Guid.Parse(r["permissionLevelId"]!.GetValue<string>())), ct))
                result.Add(r);
        return result;
    }

    public Task<List<JsonObject>> All(string? status, CancellationToken ct) =>
        db.Rows(Select + " where (@status::text is null or r.status = @status) order by r.created_at desc limit 1000", new { status }, ct);

    public async Task<Guid> Approve(UserContext who, Guid id, AccessDecisionInput input, CancellationToken ct)
    {
        var me = who.Require();
        var r = await Load(id, ct);
        if (r.Status != "pending") throw ApiException.Conflict("دربارهٔ این درخواست قبلاً تصمیم گرفته شده است.", "decided");
        if (r.RequesterId == me.Id) throw ApiException.Forbidden("درخواست خودتان را نمی‌توانید تأیید کنید.");
        var level = input.PermissionLevelId ?? r.PermissionLevelId;
        if (!await CanDecide(who, r.SecurableId, await LevelPermissions(level, ct), ct))
            throw ApiException.Forbidden("برای تصمیم دربارهٔ این درخواست باید مدیر دسترسی‌های این مورد باشید (و این سطح در حد دسترسی خودتان باشد).");
        var s = await access.Securable(r.SecurableId, ct) ?? throw ApiException.NotFound();
        var target = input.GrantOn == "acl" ? s.AclId : s.Id;
        var validTo = input.ValidTo is not null ? Dates.Utc(input.ValidTo, endOfDay: true) : r.ValidTo;
        var assignment = await securables.AddAssignment(who, target, new AssignmentInput("user", r.RequesterId, level, ValidTo: validTo,
            Reason: $"درخواست دسترسی: {r.Reason}"), ct);
        var updated = false;
        await db.Tx(async (c, tx) =>
        {
            updated = await c.ExecuteAsync(tx.Cmd("""
                update iam.access_requests set status = 'approved', decided_by = @me, decided_at = now(), decision_note = @note,
                  assignment_id = @assignment, granted_level_id = @level, valid_to = @validTo
                where id = @id and status = 'pending'
                """, new { id, me = me.Id, note = IdentityText.Trim(input.Note), assignment, level, validTo }, ct)) == 1;
            if (!updated) return;
            await audit.Log(who, "access_request.approved", s.Type, s.Id.ToString(), new { request = id, assignment, level, validTo, grantedOn = target, input.Note }, s.WorkspaceId, tx, ct);
            await notifier.Add(tx, Notice.Of(r.RequesterId, "access.request_decided", "درخواست دسترسی شما تأیید شد",
                $"دسترسی شما به «{s.Title ?? "مورد درخواست‌شده"}» داده شد.{(input.Note is { Length: > 0 } n ? " " + n : "")}", "/my-access?tab=requests", new { request = id }), ct);
        }, ct);
        if (!updated)
        {
            // someone decided meanwhile: take the assignment back
            await securables.RemoveAssignment(who, target, assignment, ct);
            throw ApiException.Conflict("دربارهٔ این درخواست هم‌زمان تصمیم گرفته شد.", "decided");
        }
        return assignment;
    }

    public async Task Reject(UserContext who, Guid id, string? note, CancellationToken ct)
    {
        var me = who.Require();
        var r = await Load(id, ct);
        if (r.Status != "pending") throw ApiException.Conflict("دربارهٔ این درخواست قبلاً تصمیم گرفته شده است.", "decided");
        if (!await CanDecide(who, r.SecurableId, await LevelPermissions(r.PermissionLevelId, ct), ct))
            throw ApiException.Forbidden("برای تصمیم دربارهٔ این درخواست باید مدیر دسترسی‌های این مورد باشید (و این سطح در حد دسترسی خودتان باشد).");
        var s = await access.Securable(r.SecurableId, ct) ?? throw ApiException.NotFound();
        await db.Tx(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(tx.Cmd("update iam.access_requests set status = 'rejected', decided_by = @me, decided_at = now(), decision_note = @note where id = @id and status = 'pending'",
                new { id, me = me.Id, note = IdentityText.Trim(note) }, ct));
            if (n == 0) throw ApiException.Conflict("دربارهٔ این درخواست هم‌زمان تصمیم گرفته شد.", "decided");
            await audit.Log(who, "access_request.rejected", s.Type, s.Id.ToString(), new { request = id, note }, s.WorkspaceId, tx, ct);
            await notifier.Add(tx, Notice.Of(r.RequesterId, "access.request_decided", "درخواست دسترسی شما رد شد",
                note is { Length: > 0 } ? $"دلیل: {note}" : null, "/my-access?tab=requests", new { request = id }), ct);
        }, ct);
    }

    public async Task Cancel(UserContext who, Guid id, CancellationToken ct)
    {
        var r = await Load(id, ct);
        if (r.RequesterId != who.Id) throw ApiException.Forbidden();
        var n = await db.Exec("update iam.access_requests set status = 'cancelled', decided_at = now() where id = @id and status = 'pending'", new { id }, ct);
        if (n == 0) throw ApiException.Conflict("این درخواست دیگر در انتظار نیست.", "decided");
        await audit.Log(who, "access_request.cancelled", "access_request", id.ToString(), ct: ct);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/access-requests", "identity");
        g.MapGet("/target/{securableId:guid}", async (Guid securableId, UserContext who, AccessRequestService svc, CancellationToken ct) =>
            Results.Ok(await svc.Target(who, securableId, ct)));
        g.MapPost("/", async (AccessRequestInput input, UserContext who, AccessRequestService svc, CancellationToken ct) =>
            Results.Ok(new { id = await svc.Create(who, input, ct) }));
        g.MapGet("/", async (string? box, string? status, UserContext who, AccessService access, AccessRequestService svc, CancellationToken ct) =>
        {
            who.Require();
            switch (box ?? "mine")
            {
                case "mine": return Results.Ok(await svc.Mine(who, ct));
                case "approvals": return Results.Ok(await svc.Approvals(who, ct));
                case "all":
                    await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ViewAuditLog);
                    return Results.Ok(await svc.All(status, ct));
                default: throw ApiException.BadRequest("box باید mine، approvals یا all باشد.");
            }
        });
        g.MapPost("/{id:guid}/approve", async (Guid id, AccessDecisionInput? input, UserContext who, AccessRequestService svc, CancellationToken ct) =>
            Results.Ok(new { assignmentId = await svc.Approve(who, id, input ?? new AccessDecisionInput(null, null, null, null), ct) }));
        g.MapPost("/{id:guid}/reject", async (Guid id, AccessDecisionInput? input, UserContext who, AccessRequestService svc, CancellationToken ct) =>
        {
            await svc.Reject(who, id, input?.Note, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/{id:guid}/cancel", async (Guid id, UserContext who, AccessRequestService svc, CancellationToken ct) =>
        {
            await svc.Cancel(who, id, ct);
            return Results.Ok(new { ok = true });
        });
    }
}
