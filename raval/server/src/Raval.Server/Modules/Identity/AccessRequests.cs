using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

public sealed record AccessRequestInput(Guid SecurableId, Guid PermissionLevelId, string? Reason, DateTime? ValidTo);
/// <param name="GrantOn">item (default: the requested securable, inheritance is broken with a copy) | acl (where its permissions are defined)</param>
public sealed record AccessDecisionInput(string? Note, Guid? PermissionLevelId, DateTime? ValidTo, string? GrantOn);

/// <summary>
/// Access requests (SharePoint "request access"): a person asks for a permission level on a securable — from the page
/// that refused them (every refusal names its securable, <see cref="AccessService.Refusal"/>), an item's menu or their
/// own requests; the people who manage its permissions are notified and approve (an assignment is created, optionally
/// for a limited time or a lower level) or reject. With <see cref="IdentitySettings.AccessRequestsManagerFirst"/> the
/// requester's manager confirms first (status <c>manager</c>, then <c>pending</c>). A request nobody decided expires
/// after <see cref="IdentitySettings.AccessRequestExpiryDays"/> (status <c>expired</c>). Nobody approves their own
/// request (four eyes); everything is audited.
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
        public Guid? ManagerId { get; set; }
        /// <summary>Open and past its expiry (<see cref="Fresh"/> decides it in SQL, the same way everywhere).</summary>
        public bool Stale { get; set; }
    }

    /// <summary>The open requests (waiting for the requester's manager or for the item's managers).</summary>
    private const string Open = "('manager', 'pending')";

    /// <summary>
    /// An open request is fresh while its expiry has not passed: <c>@days</c> days after it was made, or after the
    /// requester's manager confirmed it (0 days: never stale). Lists, decisions and the housekeeping use this one rule.
    /// </summary>
    private const string Fresh = "(@days <= 0 or coalesce(r.endorsed_at, r.created_at) >= now() - make_interval(days => @days))";

    private async Task<int> ExpiryDays(CancellationToken ct) => Math.Max(0, (await settings.Get<IdentitySettings>(ct)).AccessRequestExpiryDays);

    private async Task<RequestRow> Load(Guid id, CancellationToken ct) =>
        await db.One<RequestRow>($"""
            select r.id, r.securable_id, r.requester_id, r.permission_level_id, r.reason, r.status, r.valid_to, r.manager_id,
                   (r.status in {Open} and not {Fresh}) as stale
            from iam.access_requests r where r.id = @id
            """, new { id, days = await ExpiryDays(ct) }, ct)
        ?? throw ApiException.NotFound("درخواست پیدا نشد.");

    /// <summary>A decision on a request nobody decided in time: the request expires now (as the housekeeping would) and the decision is refused.</summary>
    private async Task RefuseStale(RequestRow r, CancellationToken ct)
    {
        if (!r.Stale) return;
        await Expire(ct, r.Id);
        throw ApiException.Conflict("این درخواست در مهلتش بی‌پاسخ ماند و منقضی شد؛ درخواست‌کننده در صورت نیاز دوباره درخواست می‌دهد.", "expired");
    }

    /// <summary>
    /// The requester's manager, as process routing finds a person's manager (<c>AssignmentResolver.ManagerOf</c>): their
    /// own manager (<c>users.manager_id</c>) while active, else the active manager of their unit or of the nearest unit
    /// above that has one — never the requester themselves.
    /// </summary>
    private Task<Guid?> ManagerOf(Guid userId, CancellationToken ct) => db.Scalar<Guid?>("""
        with recursive up as (
          select ou.id, ou.parent_id, ou.manager_id, 0 as depth
          from iam.users u join iam.org_units ou on ou.id = u.org_unit_id where u.id = @userId
          union all
          select p.id, p.parent_id, p.manager_id, up.depth + 1 from iam.org_units p join up on p.id = up.parent_id where up.depth < 20)
        select coalesce(
          (select m.id from iam.users u join iam.users m on m.id = u.manager_id
           where u.id = @userId and m.id <> @userId and m.status = 'active' and m.deleted_at is null),
          (select m.id from up join iam.users m on m.id = up.manager_id
           where m.id <> @userId and m.status = 'active' and m.deleted_at is null order by up.depth limit 1))
        """, new { userId }, ct);

    /// <summary>
    /// The people who decide a request on the item: the securable's permission managers (on the system root the
    /// security administrators whose own rights cover the level) who may decide it (<see cref="CanDecide"/>); else the
    /// system administrators. Never the requester.
    /// </summary>
    private async Task<List<Guid>> Approvers(SecurableRow s, long levelPermissions, Guid requesterId, CancellationToken ct)
    {
        var approvers = new List<Guid>();
        foreach (var u in s.Id == WellKnown.SystemSecurable
                     ? (await directory.UsersWith(s.Id, Perm.ManageSecurity, 50, ct)).Union(await directory.UsersWith(s.Id, Perm.ManagePermissions, 50, ct))
                     : await directory.UsersWith(s.Id, Perm.ManagePermissions, 50, ct))
            if (u != requesterId && await ContextOf(u, ct) is { } ctx && await CanDecide(ctx, s.Id, levelPermissions, ct)) approvers.Add(u);
        if (approvers.Count == 0)
            approvers = (await db.Query<Guid>("select id from iam.users where is_system_admin and deleted_at is null and status = 'active' and id <> @requesterId order by created_at, id limit 20",
                new { requesterId }, ct)).ToList();
        return approvers;
    }

    private async Task NotifyApprovers(NpgsqlTransaction tx, IEnumerable<Guid> approvers, Guid requestId, string requesterName, SecurableRow s, string levelName,
        string reason, string? endorsedBy, CancellationToken ct)
    {
        foreach (var a in approvers)
            await notifier.Add(tx, Notice.Of(a, "access.request", "درخواست دسترسی تازه",
                $"{requesterName} برای «{s.Title ?? "یک مورد"}» سطح «{levelName}» را درخواست کرده است{(endorsedBy is null ? "" : $" (با تأیید مدیرش، {endorsedBy})")}: {reason}",
                "/my-access?tab=approvals", new { request = requestId }), ct);
    }

    /// <summary>The item as someone else may read about it: its title only when they may browse it (the system root always).</summary>
    private async Task<string?> TitleFor(UserContext who, SecurableRow s, CancellationToken ct) =>
        s.Id == WellKnown.SystemSecurable || await access.Has(who, s.Id, Perm.BrowseStructure, ct) ? s.Title : null;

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
        var pending = await db.Rows($"""
            select r.id, r.permission_level_id, pl.name as level_name, r.status, r.created_at from iam.access_requests r
            join iam.permission_levels pl on pl.id = r.permission_level_id
            where r.securable_id = @securableId and r.requester_id = @u and r.status in {Open} and {Fresh}
            """, new { securableId, u = who.Id, days = await ExpiryDays(ct) }, ct);
        var rules = await settings.Get<IdentitySettings>(ct);
        var manager = rules.AccessRequestsManagerFirst && who.User is { } me && await ManagerOf(me.Id, ct) is { } m
            ? await db.One<(Guid Id, string Name)>("select id, display_name from iam.users where id = @m", new { m }, ct)
            : default;
        return new
        {
            securable = new { s.Id, s.Type, title = mine.Has(Perm.BrowseStructure) || securableId == WellKnown.SystemSecurable ? s.Title : null },
            mine = Perms.Codes(securableId == WellKnown.SystemSecurable ? await access.Global(who, ct) : mine),
            levels,
            pending,
            // requests are taken at all; who confirms first (manager-first policy); how long a request waits
            enabled = rules.AccessRequestsEnabled,
            manager = manager.Id == Guid.Empty ? null : new { id = manager.Id, name = manager.Name },
            expiryDays = Math.Max(0, rules.AccessRequestExpiryDays),
        };
    }

    public async Task<Guid> Create(UserContext who, AccessRequestInput input, CancellationToken ct)
    {
        var me = who.Require();
        var rules = await settings.Get<IdentitySettings>(ct);
        if (!rules.AccessRequestsEnabled)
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
        if (await db.Scalar<bool>($"""
                select exists(select 1 from iam.access_requests r where r.securable_id = @sid and r.requester_id = @u and r.permission_level_id = @l
                              and r.status in {Open} and {Fresh})
                """, new { sid = s.Id, u = me.Id, l = level.Id, days = await ExpiryDays(ct) }, ct))
            throw ApiException.Conflict("درخواست مشابهی در انتظار تصمیم است.", "duplicate");
        var reason = input.Reason.Trim();

        // manager first (policy): the requester's manager confirms before the item's managers are asked
        var manager = rules.AccessRequestsManagerFirst ? await ManagerOf(me.Id, ct) : null;
        var managerCtx = manager is { } mid ? await ContextOf(mid, ct) : null;
        if (managerCtx is null) manager = null;
        var approvers = manager is null ? await Approvers(s, level.Permissions, me.Id, ct) : [];
        var titleForManager = managerCtx is null ? null : await TitleFor(managerCtx, s, ct);

        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.access_requests (id, securable_id, requester_id, permission_level_id, reason, valid_to, status, manager_id)
                values (@id, @sid, @u, @l, @reason, @validTo, @status, @manager)
                """, new { id, sid = s.Id, u = me.Id, l = level.Id, reason, validTo, status = manager is null ? "pending" : "manager", manager }, ct));
            await audit.Log(who, "access_request.created", s.Type, s.Id.ToString(), new
            {
                request = id, level = level.Name, input.Reason, validTo, step = manager is null ? "owners" : "manager", manager, approvers = approvers.Count,
            }, s.WorkspaceId, tx, ct);
            if (manager is { } m)
                // the manager may not read the item: its title only when they may browse it
                await notifier.Add(tx, Notice.Of(m, "access.request", "درخواست دسترسی برای تأیید شما",
                    $"{who.DisplayName} برای «{titleForManager ?? "موردی که به آن دسترسی ندارید"}» سطح «{level.Name}» را درخواست کرده است و نخست تأیید شما لازم است: {reason}",
                    "/my-access?tab=approvals", new { request = id }), ct);
            else await NotifyApprovers(tx, approvers, id, who.DisplayName, s, level.Name, reason, null, ct);
        }, ct);
        return id;
    }

    private const string Select = """
        select r.id, r.securable_id, s.type as securable_type, s.title as securable_title, s.workspace_id, w.name as workspace_name,
               r.requester_id, u.display_name as requester_name, u.username::text as requester_username, ou.name as requester_unit,
               r.permission_level_id, pl.name as level_name, r.reason, r.valid_to, r.status, r.created_at,
               r.decided_by, d.display_name as decided_by_name, r.decided_at, r.decision_note, r.assignment_id, gl.name as granted_level_name,
               r.manager_id, mg.display_name as manager_name, r.endorsed_by, e.display_name as endorsed_by_name, r.endorsed_at, r.endorse_note,
               case when r.status in ('manager', 'pending') and @days > 0
                    then coalesce(r.endorsed_at, r.created_at) + make_interval(days => @days) end as expires_at
        from iam.access_requests r
        join iam.securables s on s.id = r.securable_id
        left join core.workspaces w on w.id = s.workspace_id
        join iam.users u on u.id = r.requester_id
        left join iam.org_units ou on ou.id = u.org_unit_id
        join iam.permission_levels pl on pl.id = r.permission_level_id
        left join iam.permission_levels gl on gl.id = r.granted_level_id
        left join iam.users d on d.id = r.decided_by
        left join iam.users mg on mg.id = r.manager_id
        left join iam.users e on e.id = r.endorsed_by
        """;

    public async Task<List<JsonObject>> Mine(UserContext who, CancellationToken ct)
    {
        var rows = await db.Rows(Select + " where r.requester_id = @u order by r.created_at desc, r.id desc limit 200", new { u = who.Id, days = await ExpiryDays(ct) }, ct);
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

    /// <summary>
    /// What waits for the person's decision: requests of the people they manage waiting for their confirmation
    /// (<c>step = manager</c>; the item's title only when they may browse it) and requests on items whose permissions
    /// they manage (<c>step = owners</c>). Requests past their expiry are not offered.
    /// </summary>
    public async Task<List<JsonObject>> Approvals(UserContext who, CancellationToken ct)
    {
        var days = await ExpiryDays(ct);
        var result = new List<JsonObject>();
        foreach (var r in await db.Rows(Select + $" where r.status = 'manager' and r.manager_id = @u and r.requester_id <> @u and {Fresh} order by r.created_at, r.id limit 500",
                     new { u = who.Id, days }, ct))
        {
            var s = await access.Securable(Guid.Parse(r["securableId"]!.GetValue<string>()), ct);
            if (s is null || await TitleFor(who, s, ct) is null)
            {
                r["securableTitle"] = null;
                r["workspaceName"] = null;
            }
            r["step"] = "manager";
            result.Add(r);
        }
        var rows = await db.Rows(Select + $" where r.status = 'pending' and r.requester_id <> @u and {Fresh} order by r.created_at, r.id limit 500", new { u = who.Id, days }, ct);
        var levels = (await db.Query<(Guid Id, long Permissions)>("select id, permissions from iam.permission_levels", ct: ct)).ToDictionary(x => x.Id, x => x.Permissions);
        foreach (var r in rows)
            if (await CanDecide(who, Guid.Parse(r["securableId"]!.GetValue<string>()), levels.GetValueOrDefault(Guid.Parse(r["permissionLevelId"]!.GetValue<string>())), ct))
            {
                r["step"] = "owners";
                result.Add(r);
            }
        return result;
    }

    public async Task<List<JsonObject>> All(string? status, CancellationToken ct) =>
        await db.Rows(Select + " where (@status::text is null or r.status = @status) order by r.created_at desc, r.id desc limit 1000", new { status, days = await ExpiryDays(ct) }, ct);

    /// <summary>
    /// Approves a request: at the manager's step the requester's manager confirms it (it goes on to the item's managers,
    /// no assignment yet: null); at the item's step a permission manager grants it (the assignment).
    /// </summary>
    public async Task<Guid?> Approve(UserContext who, Guid id, AccessDecisionInput input, CancellationToken ct)
    {
        var me = who.Require();
        var r = await Load(id, ct);
        if (r.Status is not ("manager" or "pending")) throw ApiException.Conflict("دربارهٔ این درخواست قبلاً تصمیم گرفته شده است.", "decided");
        if (r.RequesterId == me.Id) throw ApiException.Forbidden("درخواست خودتان را نمی‌توانید تأیید کنید.");
        if (r.Status == "manager")
        {
            await DemandManager(who, r, ct);
            await RefuseStale(r, ct);
            await Endorse(who, r, input.Note, ct);
            return null;
        }
        var level = input.PermissionLevelId ?? r.PermissionLevelId;
        if (!await CanDecide(who, r.SecurableId, await LevelPermissions(level, ct), ct))
            throw ApiException.Forbidden("برای تصمیم دربارهٔ این درخواست باید مدیر دسترسی‌های این مورد باشید (و این سطح در حد دسترسی خودتان باشد).");
        await RefuseStale(r, ct);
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
        if (r.Status is not ("manager" or "pending")) throw ApiException.Conflict("دربارهٔ این درخواست قبلاً تصمیم گرفته شده است.", "decided");
        if (r.Status == "manager") await DemandManager(who, r, ct);
        else if (!await CanDecide(who, r.SecurableId, await LevelPermissions(r.PermissionLevelId, ct), ct))
            throw ApiException.Forbidden("برای تصمیم دربارهٔ این درخواست باید مدیر دسترسی‌های این مورد باشید (و این سطح در حد دسترسی خودتان باشد).");
        await RefuseStale(r, ct);
        var s = await access.Securable(r.SecurableId, ct) ?? throw ApiException.NotFound();
        await db.Tx(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(tx.Cmd("update iam.access_requests set status = 'rejected', decided_by = @me, decided_at = now(), decision_note = @note where id = @id and status = @status",
                new { id, me = me.Id, note = IdentityText.Trim(note), status = r.Status }, ct));
            if (n == 0) throw ApiException.Conflict("دربارهٔ این درخواست هم‌زمان تصمیم گرفته شد.", "decided");
            await audit.Log(who, "access_request.rejected", s.Type, s.Id.ToString(), new { request = id, note, step = r.Status == "manager" ? "manager" : "owners" }, s.WorkspaceId, tx, ct);
            await notifier.Add(tx, Notice.Of(r.RequesterId, "access.request_decided", "درخواست دسترسی شما رد شد",
                note is { Length: > 0 } ? $"دلیل: {note}" : null, "/my-access?tab=requests", new { request = id }), ct);
        }, ct);
    }

    public async Task Cancel(UserContext who, Guid id, CancellationToken ct)
    {
        var r = await Load(id, ct);
        if (r.RequesterId != who.Id) throw ApiException.Forbidden();
        var n = await db.Exec($"update iam.access_requests set status = 'cancelled', decided_at = now() where id = @id and status in {Open}", new { id }, ct);
        if (n == 0) throw ApiException.Conflict("این درخواست دیگر در انتظار نیست.", "decided");
        await audit.Log(who, "access_request.cancelled", "access_request", id.ToString(), ct: ct);
    }

    /// <summary>
    /// Only the requester's manager decides at the manager's step: an item's permission manager is told to wait for them
    /// (409), anyone else is refused.
    /// </summary>
    private async Task DemandManager(UserContext who, RequestRow r, CancellationToken ct)
    {
        if (r.ManagerId == who.Id) return;
        if (await CanDecide(who, r.SecurableId, await LevelPermissions(r.PermissionLevelId, ct), ct))
            throw ApiException.Conflict("این درخواست نخست باید به تأیید مدیر درخواست‌کننده برسد.", "awaiting_manager");
        throw ApiException.Forbidden("این درخواست در انتظار تأیید مدیر درخواست‌کننده است.");
    }

    /// <summary>The manager confirms: the request goes on to the people who decide it on the item, who are notified now.</summary>
    private async Task Endorse(UserContext who, RequestRow r, string? note, CancellationToken ct)
    {
        var me = who.Require();
        var s = await access.Securable(r.SecurableId, ct) ?? throw ApiException.NotFound();
        var level = await db.One<(string Name, long Permissions)>("select name, permissions from iam.permission_levels where id = @id", new { id = r.PermissionLevelId }, ct);
        var approvers = await Approvers(s, level.Permissions, r.RequesterId, ct);
        var requester = await db.Scalar<string>("select display_name from iam.users where id = @id", new { id = r.RequesterId }, ct);
        await db.Tx(async (c, tx) =>
        {
            var n = await c.ExecuteAsync(tx.Cmd("""
                update iam.access_requests set status = 'pending', endorsed_by = @me, endorsed_at = now(), endorse_note = @note
                where id = @id and status = 'manager'
                """, new { id = r.Id, me = me.Id, note = IdentityText.Trim(note) }, ct));
            if (n == 0) throw ApiException.Conflict("دربارهٔ این درخواست هم‌زمان تصمیم گرفته شد.", "decided");
            await audit.Log(who, "access_request.endorsed", s.Type, s.Id.ToString(), new { request = r.Id, note, approvers = approvers.Count }, s.WorkspaceId, tx, ct);
            await NotifyApprovers(tx, approvers, r.Id, requester ?? "یک همکار", s, level.Name, r.Reason ?? "", who.DisplayName, ct);
        }, ct);
    }

    /// <summary>
    /// Expires the open requests nobody decided within <see cref="IdentitySettings.AccessRequestExpiryDays"/> (all of
    /// them, from the daily housekeeping, or <paramref name="only"/> one when a late decision finds it stale): each is
    /// audited and its requester told, who may ask again.
    /// </summary>
    public async Task<int> Expire(CancellationToken ct, Guid? only = null)
    {
        var days = await ExpiryDays(ct);
        if (days == 0) return 0;
        var expired = 0;
        await db.Tx(async (c, tx) =>
        {
            var rows = (await c.QueryAsync<(Guid Id, Guid SecurableId, Guid RequesterId, string LevelName, string Type, Guid? WorkspaceId)>(tx.Cmd($"""
                update iam.access_requests r set status = 'expired', decided_at = now()
                from iam.permission_levels pl, iam.securables s
                where pl.id = r.permission_level_id and s.id = r.securable_id
                  and r.status in {Open} and not {Fresh} and (@only::uuid is null or r.id = @only)
                returning r.id, r.securable_id, r.requester_id, pl.name, s.type, s.workspace_id
                """, new { days, only }, ct))).ToList();
            foreach (var r in rows)
            {
                await audit.Log(UserContext.System(), "access_request.expired", r.Type, r.SecurableId.ToString(), new { request = r.Id, days }, r.WorkspaceId, tx, ct);
                await notifier.Add(tx, Notice.Of(r.RequesterId, "access.request_decided", "درخواست دسترسی شما منقضی شد",
                    $"درخواست سطح «{r.LevelName}» در {PersianText.ToPersianDigits(days.ToString())} روز بی‌پاسخ ماند؛ اگر هنوز لازم است دوباره درخواست دهید.",
                    "/my-access?tab=requests", new { request = r.Id }), ct);
            }
            expired = rows.Count;
        }, ct);
        return expired;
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
