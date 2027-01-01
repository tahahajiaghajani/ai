using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Core.Storage;

namespace Raval.Core;

public sealed record PermissionLevelInput(string Code, string Name, string? Description, List<string> Permissions, string Scope = "object");
public sealed record InheritanceRequest(string Action, bool Copy = true);
public sealed record SensitivityInput(string? Sensitivity);

/// <summary>Endpoints of the platform core: permissions of any securable, permission levels, directory pickers,
/// files, notifications, settings, queue, resources and audit.</summary>
public sealed class CoreModule : IModule
{
    public int Order => 1;
    public string Name => "core";

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        MapAccess(api);
        MapDirectory(api);
        MapFiles(api);
        MapNotifications(api);
        MapAdmin(api);
    }

    // ------------------------------------------------------------------------------------------ access
    private static void MapAccess(IEndpointRouteBuilder api)
    {
        var g = api.Group("/securables", "access");

        g.MapGet("/{id:guid}/permissions", async (Guid id, UserContext who, AccessService access, Securables securables, Db db, CancellationToken ct) =>
        {
            var mine = await access.Effective(who, id, ct);
            var s = await access.Securable(id, ct) ?? throw ApiException.NotFound();
            // a module's rule may keep the person from changing these permissions now (a person an open step of a case is
            // about, for that case: IAclChangeRule): they manage and share nothing here, and the page says why
            var ruled = Securables.CanManageAcl(mine, id) || mine.Has(Perm.ShareItems) ? await securables.ChangeRefusal(who, s, ct) : null;
            var canManage = ruled is null && Securables.CanManageAcl(mine, id);
            // a holder of «share» on an item (SharePoint «Share»): shares within their own rights under the sharing
            // policy, and sees and takes back the shares they made there (the item's own ACL), nothing else of the ACL
            var sharer = ruled is null && !canManage && mine.Has(Perm.ShareItems) && Securables.ItemTypes.Contains(s.Type);
            if (!mine.Has(Perm.BrowseStructure) && !canManage && !sharer) throw ruled ?? ApiException.Forbidden();
            var refusal = sharer ? await securables.SharingRefusal(who, s, ct) : ruled?.Message;
            return Results.Ok(new
            {
                securable = new { s.Id, s.Type, s.Title, s.Inherits, s.AclId, s.ParentId, s.Sensitivity },
                // the classification the item carries: the highest of its own and its containers'
                effectiveSensitivity = await Sensitivity.Effective(db, id, ct),
                inheritedFrom = s.Inherits ? await access.Securable(s.AclId, ct) is { } src ? new { src.Id, src.Type, src.Title } : null : null,
                canManage,
                canShare = sharer && refusal is null,
                shareRefusal = refusal,
                mine = Perms.Codes(mine),
                assignments = canManage ? await securables.List(s.AclId, ct)
                    : sharer && s.AclId == s.Id ? (await securables.List(s.AclId, ct)).Where(a => a.Shared && a.GrantedBy == who.Id).ToList()
                    : [],
                shareLevels = sharer && refusal is null ? await securables.ShareLevels(mine, ct) : [],
                sharing = sharer && refusal is null ? await securables.ShareRules(ct) : null,
            });
        });

        // classification (public, internal, confidential, secret): the sharing policy may keep items of a class unshared
        g.MapPut("/{id:guid}/sensitivity", async (Guid id, SensitivityInput input, UserContext who, Securables securables, CancellationToken ct) =>
        {
            await securables.SetSensitivity(who, id, input.Sensitivity ?? "", ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/permissions", async (Guid id, AssignmentInput input, UserContext who, Securables securables, CancellationToken ct) =>
            Results.Ok(new { id = await securables.AddAssignment(who, id, input, ct) }));

        g.MapDelete("/{id:guid}/permissions/{assignmentId:guid}", async (Guid id, Guid assignmentId, UserContext who, Securables securables, CancellationToken ct) =>
        {
            await securables.RemoveAssignment(who, id, assignmentId, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/inheritance", async (Guid id, InheritanceRequest req, UserContext who, Securables securables, CancellationToken ct) =>
        {
            if (req.Action == "break") await securables.BreakInheritance(who, id, req.Copy, ct);
            else if (req.Action == "restore") await securables.RestoreInheritance(who, id, ct);
            else throw ApiException.BadRequest("action باید break یا restore باشد.");
            return Results.Ok(new { ok = true });
        });

        // "Check permissions": what a person can do here and why
        g.MapGet("/{id:guid}/effective", async (Guid id, Guid? userId, UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            var target = userId ?? who.Id;
            if (target != who.Id && !Securables.CanManageAcl(await access.Effective(who, id, ct), id))
                await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var e = await access.Explain(target, id, who.Ip, ct);
            var levels = (await db.Query<(Guid Id, string Name)>("select id, name from iam.permission_levels", ct: ct)).ToDictionary(x => x.Id, x => x.Name);
            return Results.Ok(new
            {
                effective = Perms.Codes(e.Effective),
                allowed = Perms.Codes(e.Allowed),
                denied = Perms.Codes(e.Denied),
                systemAdmin = e.SystemAdmin,
                assignments = e.Assignments.Select(a => new
                {
                    a.Assignment.Id, a.Assignment.PrincipalType, a.Assignment.PrincipalId, a.Assignment.Effect,
                    level = levels.GetValueOrDefault(a.Assignment.PermissionLevelId), matched = a.Matched, why = a.Why,
                }),
            });
        });

        var pl = api.Group("/permission-levels", "access");
        pl.MapGet("/", async (Db db, CancellationToken ct) =>
            Results.Ok((await db.Query<LevelRow>("select id, code, name, description, permissions, is_builtin, scope, sort from iam.permission_levels order by sort, name", ct: ct))
                .Select(l => new { l.Id, l.Code, l.Name, l.Description, l.IsBuiltin, l.Scope, permissions = Perms.Codes((Perm)l.Permissions) })));
        pl.MapGet("/catalog", () => Results.Ok(Perms.Catalog.Select(c => new
        {
            c.Code, c.Name, c.Group, c.Description, scope = ((long)c.Perm & Perms.GlobalMask) != 0 ? "global" : "object",
        })));
        pl.MapPost("/", async (PermissionLevelInput input, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var perms = LevelPerms(input.Permissions, input.Scope);
            // a global level can only be used on the system root: nobody defines one beyond their own rights there
            if (input.Scope == "global") await GuardLevelRights(who, access, perms, ct);
            var id = Uuid7.New();
            await db.Exec("insert into iam.permission_levels (id, code, name, description, permissions, scope, sort) values (@id, @Code, @Name, @Description, @p, @Scope, 500)",
                new { id, input.Code, input.Name, input.Description, p = (long)perms, input.Scope }, ct);
            await audit.Write(who, "permissions.level_created", "permission_level", id.ToString(), new { input.Code, input.Name, input.Scope, permissions = Perms.Codes(perms) }, ct: ct);
            return Results.Ok(new { id });
        });
        pl.MapPut("/{id:guid}", async (Guid id, PermissionLevelInput input, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var cur = await db.One<LevelRow>("select id, code, name, description, permissions, is_builtin, scope, sort from iam.permission_levels where id = @id", new { id }, ct)
                ?? throw ApiException.NotFound("سطح دسترسی پیدا نشد.");
            if (cur.IsBuiltin) throw ApiException.BadRequest("سطح‌های پیش‌ساخته تغییر نمی‌کنند؛ یک سطح جدید بسازید.");
            var perms = LevelPerms(input.Permissions, cur.Scope);
            // editing a level changes every assignment of it at once: where it counts on the system root (global
            // levels, object levels assigned there) the same rule as granting or revoking it there applies
            var onRoot = cur.Scope == "global" || await db.Scalar<bool>(
                "select exists(select 1 from iam.role_assignments where permission_level_id = @id and securable_id = @root)", new { id, root = WellKnown.SystemSecurable }, ct);
            if (onRoot) await GuardLevelRights(who, access, perms | (Perm)cur.Permissions, ct);
            // … and on every other securable it is assigned on, the rule of granting or revoking there: only whoever manages
            // that securable's permissions changes what the level gives on it (a security administrator holds no business rights)
            if (perms != (Perm)cur.Permissions && !(who.IsSystem || who.User?.IsSystemAdmin == true))
                foreach (var sid in await db.Query<Guid>("select distinct securable_id from iam.role_assignments where permission_level_id = @id and securable_id <> @root",
                             new { id, root = WellKnown.SystemSecurable }, ct))
                    if (!Securables.CanManageAcl(await access.Effective(who, sid, ct), sid))
                        throw ApiException.Forbidden($"این سطح روی «{(await access.Securable(sid, ct))?.Title ?? "موردی"}» به کار رفته است و مدیریت دسترسی‌های آن با شما نیست؛ " +
                                                     "تغییرش با مدیر دسترسی‌های همان مورد یا مدیر سامانه است.");
            await db.Exec("update iam.permission_levels set name = @Name, description = @Description, permissions = @p where id = @id and not is_builtin",
                new { id, input.Name, input.Description, p = (long)perms }, ct);
            access.InvalidateAcl();
            await audit.Write(who, "permissions.level_changed", "permission_level", id.ToString(),
                new { cur.Code, input.Name, from = Perms.Codes((Perm)cur.Permissions), to = Perms.Codes(perms) }, ct: ct);
            return Results.Ok(new { ok = true });
        });
        pl.MapDelete("/{id:guid}", async (Guid id, UserContext who, AccessService access, Db db, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var n = await db.Exec("delete from iam.permission_levels where id = @id and not is_builtin", new { id }, ct);
            if (n == 0) throw ApiException.BadRequest("سطح‌های پیش‌ساخته حذف نمی‌شوند.");
            await audit.Write(who, "permissions.level_deleted", "permission_level", id.ToString(), ct: ct);
            return Results.Ok(new { ok = true });
        });
    }

    /// <summary>The bits of a level: object levels carry only object permissions, global levels only global ones.</summary>
    private static Perm LevelPerms(IEnumerable<string>? codes, string scope)
    {
        var perms = Perms.FromCodes(codes ?? []);
        return scope switch
        {
            "object" => perms & (Perm)Perms.ObjectMask,
            "global" => perms & (Perm)Perms.GlobalMask,
            _ => throw ApiException.BadRequest("نوع سطح باید «روی موارد» (object) یا «سامانه‌ای» (global) باشد."),
        };
    }

    /// <summary>Like granting on the system root (<see cref="Securables"/>): only a system administrator defines rights
    /// there that they do not hold themselves.</summary>
    private static async Task GuardLevelRights(UserContext who, AccessService access, Perm levelPerms, CancellationToken ct)
    {
        if (who.IsSystem || who.User?.IsSystemAdmin == true) return;
        var mine = await access.Effective(who, WellKnown.SystemSecurable, ct);
        if ((levelPerms & ~mine) != Perm.None)
            throw ApiException.Forbidden("سطحی با دسترسی‌هایی بیش از دسترسی خودتان را نمی‌توانید تعریف کنید.");
    }

    private sealed class LevelRow
    {
        public Guid Id { get; set; }
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public long Permissions { get; set; }
        public bool IsBuiltin { get; set; }
        public string Scope { get; set; } = "";
        public int Sort { get; set; }
    }

    // ------------------------------------------------------------------------------------------ directory pickers
    private static void MapDirectory(IEndpointRouteBuilder api)
    {
        var g = api.Group("/directory", "directory");
        g.MapGet("/search", async (string? q, string? types, int? limit, UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewDirectory, ct);
            var want = (types ?? "user,group,org_unit,role").Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            var term = "%" + PersianText.Normalize(q ?? "") + "%";
            var n = Math.Clamp(limit ?? 20, 1, 100);
            var results = new List<PrincipalRef>();
            if (want.Contains("user"))
                results.AddRange(await db.Query<PrincipalRef>("""
                    select 'user' as type, u.id, u.display_name as name, concat_ws(' · ', u.username::text, u.title, ou.name) as detail
                    from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id
                    where u.deleted_at is null and u.status = 'active'
                      and core.fa_normalize(u.display_name || ' ' || u.username::text || ' ' || coalesce(u.employee_no, '')) like @term
                    order by u.display_name limit @n
                    """, new { term, n }, ct));
            if (want.Contains("group"))
                results.AddRange(await db.Query<PrincipalRef>("select 'group' as type, id, name, description as detail from iam.groups where deleted_at is null and core.fa_normalize(name) like @term order by name limit @n", new { term, n }, ct));
            if (want.Contains("org_unit"))
                results.AddRange(await db.Query<PrincipalRef>("select 'org_unit' as type, id, name, code as detail from iam.org_units where deleted_at is null and core.fa_normalize(name || ' ' || coalesce(code, '')) like @term order by name limit @n", new { term, n }, ct));
            if (want.Contains("role"))
                results.AddRange(await db.Query<PrincipalRef>("select 'role' as type, id, name, code as detail from iam.roles where core.fa_normalize(name || ' ' || code) like @term order by name limit @n", new { term, n }, ct));
            if (want.Contains("everyone") && "همه".Contains(q ?? "")) results.Insert(0, new PrincipalRef("everyone", null, "همهٔ کاربران", null));
            return Results.Ok(results);
        });

        g.MapGet("/org-tree", async (UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewDirectory, ct);
            return Results.Ok(await db.Rows("select id, parent_id, name, code, kind, manager_id, sort from iam.org_units where deleted_at is null order by sort, name", ct: ct));
        });
    }

    // ------------------------------------------------------------------------------------------ files
    private static void MapFiles(IEndpointRouteBuilder api)
    {
        var g = api.Group("/files", "files");
        g.MapPost("/", async (HttpRequest req, UserContext who, BlobStore blobs, CancellationToken ct) =>
        {
            if (!req.HasFormContentType) throw ApiException.BadRequest("فایل ارسال نشده است.");
            var form = await req.ReadFormAsync(ct);
            var list = new List<object>();
            foreach (var f in form.Files)
            {
                await using var s = f.OpenReadStream();
                var b = await blobs.Save(s, f.FileName, f.ContentType, who.Id, ct);
                list.Add(new { b.Id, name = b.FileName, b.Size, b.ContentType, b.ScanStatus });
            }
            return Results.Ok(list);
        }).DisableAntiforgery();

        g.MapGet("/{id:guid}", async (Guid id, bool? download, HttpContext http, UserContext who, BlobStore blobs, IEnumerable<IBlobAccess> checks,
            IEnumerable<IBlobReadAudit> exports, AuditService audit, CancellationToken ct) =>
        {
            var b = await blobs.Get(id, ct) ?? throw ApiException.NotFound("فایل پیدا نشد.");
            var ok = false;
            foreach (var c in checks) if (await c.CanRead(who, id, ct)) { ok = true; break; }
            if (!ok) throw ApiException.Forbidden("دسترسی به این فایل را ندارید.");
            // uploads are other people's content: only images, PDF and text open in the browser, everything else is
            // an attachment, and nothing served here runs scripts with this site's origin
            var (type, inlineType) = BlobStore.Serving(b.FileName);
            var inline = inlineType && download != true;
            if (type != "application/pdf") http.Response.Headers.ContentSecurityPolicy = BlobStore.SandboxPolicy;
            // an export (a record's print) is audited as what it is, shown or saved; any other file when it is saved
            var audited = false;
            foreach (var e in exports) if (await e.Audit(who, id, inline, ct)) { audited = true; break; }
            if (!inline && !audited) await audit.Write(who, "file.downloaded", "blob", id.ToString(), new { b.FileName }, ct: ct);
            return Results.File(blobs.Open(await blobs.Here(b, ct)), type, inline ? null : b.FileName, enableRangeProcessing: true);
        });
    }

    // ------------------------------------------------------------------------------------------ notifications
    private static void MapNotifications(IEndpointRouteBuilder api)
    {
        var g = api.Group("/notifications", "notifications");
        g.MapGet("/", async (bool? unread, int? limit, UserContext who, Db db, CancellationToken ct) =>
            Results.Ok(new
            {
                items = await db.Rows("""
                    select id, kind, title, body, link, data, created_at, read_at from core.notifications
                    where user_id = @uid and (@unread is not true or read_at is null) order by created_at desc, id desc limit @n
                    """, new { uid = who.Id, unread, n = Math.Clamp(limit ?? 30, 1, 200) }, ct),
                unread = await db.Scalar<long>("select count(*) from core.notifications where user_id = @uid and read_at is null", new { uid = who.Id }, ct),
            }));
        g.MapPost("/{id:guid}/read", async (Guid id, UserContext who, Db db, CancellationToken ct) =>
        {
            await db.Exec("update core.notifications set read_at = now() where id = @id and user_id = @uid and read_at is null", new { id, uid = who.Id }, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/read-all", async (UserContext who, Db db, CancellationToken ct) =>
        {
            await db.Exec("update core.notifications set read_at = now() where user_id = @uid and read_at is null", new { uid = who.Id }, ct);
            return Results.Ok(new { ok = true });
        });
    }

    /// <summary>
    /// Saves a section from the browser (or restores a version) and audits it in the same transaction — «settings.changed»
    /// or «settings.restored» with the version recorded and the field-by-field changes (a secret only as changed).
    /// </summary>
    private static async Task SaveSettings(UserContext who, string key, Type type, JsonNode body, Guid? restoredFrom, SettingsService settings,
        AuditService audit, Db db, CancellationToken ct) =>
        await db.Tx(async (_, tx) =>
        {
            var saved = await settings.SetFromClient(type, body, who.Id, ct, restoredFrom);
            await audit.Write(who, restoredFrom is null ? "settings.changed" : "settings.restored", "settings", key,
                new { version = saved.Version, restoredFrom, changes = saved.Changes }, tx: tx, ct: ct);
        }, ct);

    // ------------------------------------------------------------------------------------------ administration
    private static void MapAdmin(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin", "admin");

        g.MapGet("/settings", async (UserContext who, AccessService access, CancellationToken ct) =>
        {
            var global = await access.Global(who, ct);
            return Results.Ok(SettingsService.Sections()
                .Select(t => (Type: t, Attr: (SettingsSectionAttribute)Attribute.GetCustomAttribute(t, typeof(SettingsSectionAttribute))!))
                .Where(x => global.Has(x.Attr.Manage))
                .Select(x => new { key = x.Attr.Key, permission = Perms.Codes(x.Attr.Manage).FirstOrDefault() }));
        });
        g.MapGet("/settings/{key}", async (string key, UserContext who, AccessService access, SettingsService settings, CancellationToken ct) =>
        {
            var (type, attr) = Section(key);
            await access.DemandGlobal(who, attr.Manage, ct);
            return Results.Ok(await settings.GetForClient(type, ct));
        });
        g.MapPut("/settings/{key}", async (string key, JsonNode body, UserContext who, AccessService access, SettingsService settings, AuditService audit,
            IEnumerable<Security.ISettingsSaveGuard> guards, Db db, CancellationToken ct) =>
        {
            var (type, attr) = Section(key);
            await access.DemandGlobal(who, attr.Manage, ct);
            // sections whose values hand out rights check them against what the administrator holds
            foreach (var guard in guards) await guard.Check(who, type, body, ct);
            await SaveSettings(who, key, type, body, null, settings, audit, db, ct);
            access.InvalidateAcl();
            return Results.Ok(await settings.GetForClient(type, ct));
        });
        // the versions of a section: compared with the section as it is now and restored (secrets are never kept)
        g.MapGet("/settings/{key}/history", async (string key, UserContext who, AccessService access, SettingsService settings, CancellationToken ct) =>
        {
            var (type, attr) = Section(key);
            await access.DemandGlobal(who, attr.Manage, ct);
            return Results.Ok(await settings.History(type, ct));
        });
        g.MapGet("/settings/{key}/history/{id:guid}", async (string key, Guid id, UserContext who, AccessService access, SettingsService settings, CancellationToken ct) =>
        {
            var (type, attr) = Section(key);
            await access.DemandGlobal(who, attr.Manage, ct);
            return Results.Ok(await settings.Compare(type, id, ct));
        });
        g.MapPost("/settings/{key}/history/{id:guid}/restore", async (string key, Guid id, UserContext who, AccessService access, SettingsService settings,
            AuditService audit, IEnumerable<Security.ISettingsSaveGuard> guards, Db db, CancellationToken ct) =>
        {
            var (type, attr) = Section(key);
            await access.DemandGlobal(who, attr.Manage, ct);
            // a restore is a save: the same guards and validation decide it
            var body = await settings.RestoreBody(type, id, ct);
            foreach (var guard in guards) await guard.Check(who, type, body, ct);
            await SaveSettings(who, key, type, body, id, settings, audit, db, ct);
            access.InvalidateAcl();
            return Results.Ok(await settings.GetForClient(type, ct));
        });

        // ---- resources and queue
        g.MapGet("/resources", async (UserContext who, AccessService access, ResourceGovernor governor, HardwareProfile profile, JobWorker worker, IAiGateway ai, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewSystemHealth, ct);
            return Results.Ok(new
            {
                snapshot = governor.Current,
                cpuAverage = Math.Round(governor.CpuAverage, 1),
                profile = new { profile.Tier, profile.DbPoolSize, profile.LaneConcurrency, profile.AiSlots, profile.AiContext, profile.AiThreads, profile.ModelTier },
                hardware = profile.Hardware,
                lanes = worker.States(),
                ai = ai.Status(),
            });
        });
        g.MapGet("/queue/stats", async (UserContext who, AccessService access, Db db, JobWorker worker, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            var counts = await db.Rows("""
                select lane, status, count(*)::int as count,
                       extract(epoch from now() - min(run_at) filter (where status = 'queued' and run_at <= now()))::int as oldest_due_seconds
                from core.jobs where status in ('queued','running','failed','dead') or finished_at > now() - interval '1 hour'
                group by lane, status order by lane, status
                """, ct: ct);
            var hour = await db.Rows("""
                select lane, count(*) filter (where status = 'done')::int as done, count(*) filter (where status in ('failed','dead'))::int as failed,
                       round(avg(extract(epoch from finished_at - started_at) * 1000) filter (where status = 'done'))::int as avg_ms
                from core.jobs where finished_at > now() - interval '1 hour' group by lane
                """, ct: ct);
            return Results.Ok(new { counts, lastHour = hour, lanes = worker.States() });
        });
        // the time limit of one run per lane and per kind (Core/Jobs/JobLimits.cs), for the queue page's settings
        g.MapGet("/queue/limits", async (UserContext who, AccessService access, SettingsService settings, JobRegistry registry, HardwareProfile profile,
            RavalOptions options, Backlog backlog, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            var q = await settings.Get<QueueSettings>(ct);
            var longest = JobLimits.Longest(options);
            var (perOwner, perLane) = await backlog.Caps(ct);
            return Results.Ok(new
            {
                // the caps of work people ask for (Core/Jobs/Backlog.cs): in force, and the hardware profile's
                backlog = new { perOwner, perLane, defaultPerOwner = profile.BacklogPerOwner, defaultPerLane = profile.BacklogPerLane },
                lanes = Lanes.All.Select(l => new
                {
                    lane = l,
                    defaultMinutes = JobLimits.LaneDefault(l).TotalMinutes,
                    minutes = q.TimeLimitMinutes.TryGetValue(l, out var m) && m > 0 ? m : (int?)null,
                }),
                // the longest run whatever these say (the web edition's: its work runs inside requests)
                longestMinutes = longest?.TotalMinutes,
                kinds = registry.Limits.OrderBy(k => k.Lane).ThenBy(k => k.Kind).Select(k =>
                {
                    var (limit, source) = JobLimits.For(k.Kind, k.Lane, k.TimeLimit, q, longest);
                    return new { kind = k.Kind, lane = k.Lane, handlerMinutes = k.TimeLimit?.TotalMinutes, minutes = limit.TotalMinutes, source };
                }),
            });
        });
        g.MapGet("/queue/jobs", async (string? lane, string? status, string? kind, int? page, int? pageSize, UserContext who, AccessService access, Db db, JobRegistry registry, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            var p = new PageQuery(page ?? 1, pageSize ?? 50);
            var where = "where (@lane::text is null or lane = @lane) and (@status::text is null or status = @status) and (@kind::text is null or kind = @kind)";
            var args = new { lane, status, kind, p.SafeSize, p.Offset };
            var items = (await db.Query<JobRow>($"select id, lane, kind, status, priority, run_at, attempts, max_attempts, owner_id, dedupe_key, last_error, created_at, started_at, run_started_at, finished_at, progress from core.jobs {where} order by created_at desc, id desc limit @SafeSize offset @Offset", args, ct)).ToList();
            foreach (var j in items)
            {
                j.Progress = registry.Shown(j.Kind, j.Progress);
                j.LastError = JobData.Error(j.LastError);
            }
            var total = await db.Scalar<long>($"select count(*) from core.jobs {where}", args, ct);
            return Results.Ok(new Paged<JobRow>(items, total, p.SafePage, p.SafeSize));
        });
        g.MapPost("/queue/jobs/{id:guid}/retry", async (Guid id, UserContext who, AccessService access, JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            if (await queue.Retry(id, ct) == 0)
            {
                var job = await queue.Get(id, ct) ?? throw ApiException.NotFound("کار پیدا نشد.");
                throw ApiException.Conflict(job.Status is "failed" or "dead" or "cancelled"
                    ? "همین کار هم‌اکنون دوباره در صف یا در حال اجراست."
                    : "فقط کار ناموفق، متوقف یا لغوشده دوباره اجرا می‌شود.");
            }
            await audit.Write(who, "queue.retry", "job", id.ToString(), ct: ct);
            return Results.Ok(new { ok = true });
        });
        // a running job stops wherever it runs and stays cancelled (JobQueue.Cancel)
        g.MapPost("/queue/jobs/{id:guid}/cancel", async (Guid id, UserContext who, AccessService access, JobQueue queue, JobWorker worker, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            if (await queue.Cancel(id, ct) == 0)
                throw await queue.Get(id, ct) is null ? ApiException.NotFound("کار پیدا نشد.") : ApiException.Conflict("این کار دیگر در صف یا در حال اجرا نیست.");
            worker.Abort(id);
            await audit.Write(who, "queue.cancel", "job", id.ToString(), ct: ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/queue/lanes/{lane}/{action}", async (string lane, string action, UserContext who, AccessService access, SettingsService settings, JobWorker worker,
            AuditService audit, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageQueue, ct);
            if (!Lanes.All.Contains(lane)) throw ApiException.NotFound();
            if (action is not ("pause" or "resume")) throw ApiException.BadRequest("action باید pause یا resume باشد.");
            // the «queue» settings section changes here too: the version and its changes go into the same audit event
            await db.Tx(async (_, tx) =>
            {
                var saved = await settings.Update<QueueSettings>(q =>
                {
                    q.PausedLanes.Remove(lane);
                    if (action == "pause") q.PausedLanes.Add(lane);
                }, who.Id, ct);
                await audit.Write(who, "queue." + action, "lane", lane, new { section = "queue", version = saved.Version, changes = saved.Changes }, tx: tx, ct: ct);
            }, ct);
            worker.Wake(lane);
            return Results.Ok(new { ok = true });
        });

        // ---- audit log
        g.MapGet("/audit", async (string? action, Guid? actorId, string? objectType, string? objectId, DateTime? from, DateTime? to, int? page, int? pageSize,
            UserContext who, AccessService access, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            var p = new PageQuery(page ?? 1, pageSize ?? 50);
            var where = """
                where (@action::text is null or action like @action || '%') and (@actorId::uuid is null or actor_id = @actorId)
                  and (@objectType::text is null or object_type = @objectType) and (@objectId::text is null or object_id = @objectId)
                  and (@from::timestamptz is null or at >= @from) and (@to::timestamptz is null or at < @to)
                """;
            // a day or time without a zone is Tehran's (never the database session's zone)
            var args = new
            {
                action, actorId, objectType, objectId, from = from is { } f ? TehranClock.Instant(f) : (DateTime?)null,
                to = to is { } t ? TehranClock.Instant(t) : (DateTime?)null, p.SafeSize, p.Offset,
            };
            var items = (await db.Rows($"select id, seq, at, actor_id, actor_name, action, object_type, object_id, ip, details from core.audit_log {where} order by id desc limit @SafeSize offset @Offset", args, ct)).ToList();
            var total = await db.Scalar<long>($"select count(*) from core.audit_log {where}", args, ct);
            return Results.Ok(new Paged<JsonObject>(items, total, p.SafePage, p.SafeSize));
        });
        g.MapPost("/audit/verify", async (UserContext who, AccessService access, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewAuditLog, ct);
            var r = await audit.Verify(ct);
            await audit.Write(who, "audit.verified", null, null, r, ct: ct);
            return Results.Ok(r);
        });
    }

    private static (Type, SettingsSectionAttribute) Section(string key)
    {
        foreach (var t in SettingsService.Sections())
        {
            var a = (SettingsSectionAttribute)Attribute.GetCustomAttribute(t, typeof(SettingsSectionAttribute))!;
            if (a.Key == key) return (t, a);
        }
        throw ApiException.NotFound("بخش تنظیمات پیدا نشد.");
    }
}
