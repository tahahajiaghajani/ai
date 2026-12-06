using System.Collections.Concurrent;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

[SettingsSection("identity", Perm.ManageSecurity)]
public sealed class IdentitySettings : IValidatedSettings
{
    /// <summary>Lifetime of a new API token when none is given.</summary>
    public int ApiTokenDefaultDays { get; set; } = 90;
    /// <summary>Longest lifetime an API token may have (0 = tokens without expiry are allowed).</summary>
    public int ApiTokenMaxDays { get; set; } = 365;
    /// <summary>People may ask for access to items (SharePoint "request access").</summary>
    public bool AccessRequestsEnabled { get; set; } = true;
    /// <summary>
    /// A request goes first to the requester's manager (their own manager, else the manager of their unit or of the
    /// nearest unit above), then to the people who manage the item's permissions. Without a manager it goes straight on.
    /// </summary>
    public bool AccessRequestsManagerFirst { get; set; }
    /// <summary>An open request nobody decided expires this many days after it was made or the manager confirmed it (0 = never).</summary>
    public int AccessRequestExpiryDays { get; set; } = 30;

    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (AccessRequestExpiryDays is < 0 or > 3650) errors["accessRequestExpiryDays"] = ["مهلت درخواست باید بین ۰ (بی‌پایان) و ۳۶۵۰ روز باشد."];
        return errors;
    }
}

public sealed record ApiTokenInput(string? Name, Guid? UserId, List<string>? Scopes, DateTime? ExpiresAt, string? Description);

/// <summary>Scopes narrow what an API token may call (on top of its owner's permissions).</summary>
public static class ApiScopes
{
    public sealed record Scope(string Code, string Name, string Description, string[] Prefixes);

    public static readonly IReadOnlyList<Scope> Catalog =
    [
        new("read", "فقط خواندن", "فقط درخواست‌های خواندنی (GET)؛ با دامنه‌های دیگر ترکیب می‌شود", []),
        new("forms", "فرم‌ها و فهرست‌ها", "رکوردها، فرم‌ها و نماها", ["/api/forms"]),
        new("processes", "فرایندها و کارتابل", "شروع فرایند، کارها، پرونده‌ها و جدول‌های تصمیم", ["/api/processes", "/api/tasks", "/api/instances", "/api/decisions"]),
        new("documents", "اسناد", "کتابخانه‌ها، اسناد و پرسش از اسناد", ["/api/libraries", "/api/documents", "/api/rag"]),
        new("reports", "گزارش‌ها", "گزارش، داشبورد و تحلیل", ["/api/reports", "/api/dashboards", "/api/analytics"]),
        new("ai", "هوش مصنوعی", "گفتگو با دستیار", ["/api/ai"]),
        new("files", "فایل‌ها", "بارگذاری و دریافت فایل", ["/api/files"]),
        new("workspaces", "فضاهای کاری و دسترسی‌ها", "فضاهای کاری و دسترسی موارد", ["/api/workspaces", "/api/securables", "/api/permission-levels"]),
        new("identity", "کاربران، گروه‌ها و چارت", "همگام‌سازی از سامانهٔ منابع انسانی", ["/api/admin/users", "/api/admin/groups", "/api/admin/org", "/api/directory"]),
        new("admin", "مدیریت سامانه", "همهٔ نشانی‌های مدیریتی", ["/api/admin"]),
    ];

    private static readonly string[] Always = ["/api/auth/me", "/api/meta", "/api/health"];

    public static bool Known(string code) => Catalog.Any(c => c.Code == code);

    /// <summary>No scopes = everything the owner may do; "read" = safe methods only; area scopes = only those URL prefixes.</summary>
    public static bool Allows(IReadOnlyCollection<string> scopes, string method, PathString path)
    {
        if (scopes.Count == 0) return true;
        if (Always.Any(a => path.StartsWithSegments(a))) return true;
        if (scopes.Contains("read") && !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))) return false;
        var areas = scopes.Where(s => s != "read").ToHashSet();
        if (areas.Count == 0) return true;
        return Catalog.Where(c => areas.Contains(c.Code)).Any(c => c.Prefixes.Any(p => path.StartsWithSegments(p)));
    }
}

/// <summary>Scopes of live tokens by hash (30-second cache; revocation clears it).</summary>
public sealed class ApiTokenScopeCache(Db db)
{
    private readonly ConcurrentDictionary<string, (string[]? Scopes, DateTime At)> _cache = new();

    public async Task<string[]?> Scopes(string hash, CancellationToken ct)
    {
        if (_cache.TryGetValue(hash, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromSeconds(30)) return hit.Scopes;
        var scopes = await db.Scalar<string[]?>("select scopes from iam.api_tokens where token_hash = @hash and revoked_at is null", new { hash }, ct);
        if (_cache.Count > 10_000) _cache.Clear();
        _cache[hash] = (scopes, DateTime.UtcNow);
        return scopes;
    }

    public void Invalidate() => _cache.Clear();
}

/// <summary>Refuses API-token requests outside the token's scopes before anything else runs.</summary>
public sealed class ApiTokenScopeMiddleware(RequestDelegate next)
{
    public async Task Invoke(HttpContext ctx, ApiTokenScopeCache cache)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer rv_", StringComparison.Ordinal) && ctx.Request.Path.StartsWithSegments("/api"))
        {
            string[]? scopes;
            try { scopes = await cache.Scopes(Tokens.Sha256(auth[7..]), ctx.RequestAborted); }
            catch (OperationCanceledException) { return; }
            catch (Exception)
            {
                ctx.Response.StatusCode = 503;
                ctx.Response.ContentType = "application/problem+json";
                await ctx.Response.WriteAsJsonAsync(new { status = 503, code = "db_unavailable", title = "پایگاه داده در دسترس نیست؛ کمی بعد دوباره تلاش کنید." });
                return;
            }
            if (scopes is not null && !ApiScopes.Allows(scopes, ctx.Request.Method, ctx.Request.Path))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.ContentType = "application/problem+json";
                await ctx.Response.WriteAsJsonAsync(new { status = 403, code = "token_scope", title = "دامنهٔ این توکن API اجازهٔ این درخواست را نمی‌دهد." });
                return;
            }
        }
        await next(ctx);
    }
}

internal sealed class ApiTokenScopeStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseMiddleware<ApiTokenScopeMiddleware>();
        next(app);
    };
}

/// <summary>
/// API tokens for integrations ("Authorization: Bearer rv_…"): shown once, only the SHA-256 is stored, scoped,
/// with an expiry, revocable. A token acts as its owner; tokens for someone else are only made for service accounts.
/// </summary>
public sealed class ApiTokenService(Db db, AccessService access, AuditService audit, SettingsService settings, ApiTokenScopeCache cache)
{
    public async Task<(Guid Id, string Token)> Create(UserContext who, ApiTokenInput input, CancellationToken ct)
    {
        var me = who.Require();
        var target = input.UserId ?? me.Id;
        var errors = new Dictionary<string, string[]>();
        var name = IdentityText.Trim(input.Name);
        if (name is null) errors["name"] = ["نام توکن لازم است."];
        var scopes = (input.Scopes ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();
        if (scopes.FirstOrDefault(s => !ApiScopes.Known(s)) is { } bad) errors["scopes"] = [$"دامنهٔ «{bad}» شناخته نیست."];
        var s = await settings.Get<IdentitySettings>(ct);
        var expires = Dates.Utc(input.ExpiresAt, endOfDay: true) ?? (s.ApiTokenDefaultDays > 0 ? DateTime.UtcNow.AddDays(s.ApiTokenDefaultDays) : null);
        if (expires is { } e && e <= DateTime.UtcNow) errors["expiresAt"] = ["تاریخ انقضا گذشته است."];
        if (s.ApiTokenMaxDays > 0 && (expires is null || expires > DateTime.UtcNow.AddDays(s.ApiTokenMaxDays + 1)))
            errors["expiresAt"] = [$"عمر توکن حداکثر {Core.Persian.PersianText.ToPersianDigits(s.ApiTokenMaxDays.ToString())} روز است."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        var owner = await db.One<(Guid Id, bool IsService, string Status)>("select id, is_service, status from iam.users where id = @target and deleted_at is null", new { target }, ct);
        if (owner.Id == Guid.Empty) throw ApiException.BadRequest("کاربر پیدا نشد.");
        if (owner.Status != "active") throw ApiException.BadRequest("حساب غیرفعال است.");
        if (target != me.Id)
        {
            if (!owner.IsService) throw ApiException.Forbidden("توکن برای دیگران فقط روی حساب‌های سرویس ساخته می‌شود.");
            await access.DemandGlobal(who, Perm.ManageUsers, ct);
            await access.DemandContains(who, target, ct);
        }
        var token = "rv_" + Tokens.New();
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, created_by, description)
                values (@id, @target, @name, @hash, @scopes, @expires, @by, @d)
                """, new { id, target, name, hash = Tokens.Sha256(token), scopes = scopes.ToArray(), expires, by = me.Id, d = IdentityText.Trim(input.Description) }, ct));
            await audit.Log(who, "api_token.created", "api_token", id.ToString(), new { name, user = target, scopes, expires }, tx: tx, ct: ct);
        }, ct);
        return (id, token);
    }

    public Task<List<System.Text.Json.Nodes.JsonObject>> List(Guid? userId, CancellationToken ct) => db.Rows("""
        select t.id, t.name, t.description, t.user_id, u.display_name as user_name, u.username::text as username, u.is_service, t.scopes,
               t.expires_at, t.last_used_at, t.created_at, t.revoked_at, cb.display_name as created_by_name,
               case when t.revoked_at is not null then 'revoked' when t.expires_at is not null and t.expires_at <= now() then 'expired' else 'active' end as state
        from iam.api_tokens t join iam.users u on u.id = t.user_id left join iam.users cb on cb.id = t.created_by
        where (@userId::uuid is null or t.user_id = @userId)
        order by t.revoked_at nulls first, t.created_at desc, t.id desc
        limit 1000
        """, new { userId }, ct);

    public async Task Revoke(UserContext who, Guid id, bool admin, CancellationToken ct)
    {
        var owner = await db.Scalar<Guid?>("select user_id from iam.api_tokens where id = @id", new { id }, ct) ?? throw ApiException.NotFound();
        if (!admin && owner != who.Id) throw ApiException.Forbidden();
        await db.Exec("update iam.api_tokens set revoked_at = now() where id = @id and revoked_at is null", new { id }, ct);
        cache.Invalidate();
        await audit.Log(who, "api_token.revoked", "api_token", id.ToString(), new { user = owner }, ct: ct);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var adm = api.Group("/admin/api-tokens", "identity");
        adm.MapGet("/scopes", () => Results.Ok(ApiScopes.Catalog.Select(c => new { c.Code, c.Name, c.Description, c.Prefixes })));
        adm.MapGet("/", async (Guid? userId, UserContext who, AccessService access, ApiTokenService svc, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageIntegrations, Perm.ManageSecurity);
            return Results.Ok(await svc.List(userId, ct));
        });
        adm.MapPost("/", async (ApiTokenInput input, UserContext who, AccessService access, ApiTokenService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageIntegrations, ct);
            var (id, token) = await svc.Create(who, input, ct);
            return Results.Ok(new { id, token });
        });
        adm.MapDelete("/{id:guid}", async (Guid id, UserContext who, AccessService access, ApiTokenService svc, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageIntegrations, Perm.ManageSecurity);
            await svc.Revoke(who, id, admin: true, ct);
            return Results.Ok(new { ok = true });
        });

        var me = api.Group("/me/api-tokens", "identity");
        me.MapGet("/", async (UserContext who, ApiTokenService svc, CancellationToken ct) => Results.Ok(await svc.List(who.Require().Id, ct)));
        me.MapPost("/", async (ApiTokenInput input, UserContext who, AccessService access, ApiTokenService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageIntegrations, ct);
            var (id, token) = await svc.Create(who, input with { UserId = null }, ct);
            return Results.Ok(new { id, token });
        });
        me.MapDelete("/{id:guid}", async (Guid id, UserContext who, ApiTokenService svc, CancellationToken ct) =>
        {
            await svc.Revoke(who, id, admin: false, ct);
            return Results.Ok(new { ok = true });
        });
    }
}

/// <summary>Signed-in sessions of everyone (list, revoke).</summary>
public static class SessionAdmin
{
    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/sessions", "identity");
        g.MapGet("/", async (Guid? userId, string? q, int? page, int? pageSize, UserContext who, AccessService access, Db db, SettingsService settings, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ManageUsers);
            var p = new PageQuery(page ?? 1, pageSize ?? 50);
            var term = string.IsNullOrWhiteSpace(q) ? null : "%" + Core.Persian.PersianText.Normalize(q) + "%";
            // sessions that still work (an idle one is refused at its next request already)
            const string where = """
                where s.revoked_at is null and s.expires_at > now() and s.last_seen_at > now() - make_interval(mins => @idle)
                  and (@userId::uuid is null or s.user_id = @userId)
                  and (@term::text is null or core.fa_normalize(u.display_name || ' ' || u.username::text || ' ' || coalesce(s.ip, '')) like @term)
                """;
            var args = new { userId, term, p.SafeSize, p.Offset, sid = who.User?.SessionId, idle = (await settings.Get<SecuritySettings>(ct)).SessionIdleMinutes };
            var items = await db.Rows($"""
                select s.id, s.user_id, u.display_name, u.username::text as username, s.created_at, s.last_seen_at, s.expires_at, s.ip, s.user_agent,
                       s.mfa_passed, (s.id = @sid) as current, u.is_system_admin
                from iam.sessions s join iam.users u on u.id = s.user_id
                {where} order by s.last_seen_at desc, s.created_at desc, s.id desc limit @SafeSize offset @Offset
                """, args, ct);
            var total = await db.Scalar<long>($"select count(*) from iam.sessions s join iam.users u on u.id = s.user_id {where}", args, ct);
            return Results.Ok(new Paged<System.Text.Json.Nodes.JsonObject>(items, total, p.SafePage, p.SafeSize));
        });
        g.MapDelete("/{id}", async (string id, UserContext who, AccessService access, Db db, SessionStore sessions, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSecurity, Perm.ManageUsers);
            var owner = await db.Scalar<Guid?>("select user_id from iam.sessions where id = @id", new { id }, ct) ?? throw ApiException.NotFound();
            // signing someone out is an action on their account: not on one with more global rights than the actor's
            await access.DemandContains(who, owner, ct);
            await sessions.Revoke(id, ct);
            await audit.Log(who, "session.revoked", "user", owner.ToString(), new { session = id[..Math.Min(12, id.Length)] }, ct: ct);
            return Results.Ok(new { ok = true });
        });
    }
}
