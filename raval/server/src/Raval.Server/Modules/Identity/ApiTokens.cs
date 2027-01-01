using System.Collections.Concurrent;
using Dapper;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

[SettingsSection("identity", Perm.ManageSecurity)]
public sealed class IdentitySettings : IValidatedSettings
{
    /// <summary>The longest any API token lives (days): every token expires, and the security policy may only shorten it.</summary>
    public const int TokenDaysLimit = 365;

    /// <summary>A token lifetime of no day (or less), longer than the limit, or a default longer than the longest a token
    /// may live are refused: every new token would be refused, live without end or be created already expired.</summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        SettingsRules.Range(errors, "apiTokenDefaultDays", ApiTokenDefaultDays, 1, TokenDaysLimit, "عمر پیش‌فرض توکن API", "روز");
        SettingsRules.Range(errors, "apiTokenMaxDays", ApiTokenMaxDays, 1, TokenDaysLimit, "بیشترین عمر توکن API", "روز");
        if (!errors.ContainsKey("apiTokenMaxDays") && !errors.ContainsKey("apiTokenDefaultDays") && ApiTokenDefaultDays > ApiTokenMaxDays)
            SettingsRules.Add(errors, "apiTokenDefaultDays", "عمر پیش‌فرض توکن نمی‌تواند از بیشترین عمر توکن بیشتر باشد.");
        SettingsRules.Range(errors, "apiTokenExpiryWarningDays", ApiTokenExpiryWarningDays, 0, 30, "هشدار پیش از پایان عمر توکن", "روز");
        if (AccessRequestExpiryDays is < 0 or > 3650) errors["accessRequestExpiryDays"] = ["مهلت درخواست باید بین ۰ (بی‌پایان) و ۳۶۵۰ روز باشد."];
        return errors;
    }

    /// <summary>Lifetime of a new API token when none is given.</summary>
    public int ApiTokenDefaultDays { get; set; } = 90;
    /// <summary>Longest lifetime an API token may have (1 to <see cref="TokenDaysLimit"/>).</summary>
    public int ApiTokenMaxDays { get; set; } = 365;
    /// <summary>Days before a token expires that whoever looks after it is told (0 = no notice).</summary>
    public int ApiTokenExpiryWarningDays { get; set; } = 7;
    /// <summary>People may ask for access to items (SharePoint "request access").</summary>
    public bool AccessRequestsEnabled { get; set; } = true;
    /// <summary>
    /// A request goes first to the requester's manager (their own manager, else the manager of their unit or of the
    /// nearest unit above), then to the people who manage the item's permissions. Without a manager it goes straight on.
    /// </summary>
    public bool AccessRequestsManagerFirst { get; set; }
    /// <summary>An open request nobody decided expires this many days after it was made or the manager confirmed it (0 = never).</summary>
    public int AccessRequestExpiryDays { get; set; } = 30;

    /// <summary>The cap in force: a value stored before tokens had to expire (0 meant none) or beyond the limit reads as
    /// the limit.</summary>
    public int MaxDaysInForce() => ApiTokenMaxDays is >= 1 and <= TokenDaysLimit ? ApiTokenMaxDays : TokenDaysLimit;

    public int DefaultDaysInForce() => Math.Clamp(ApiTokenDefaultDays, 1, MaxDaysInForce());
}

/// <param name="AllowedNetworks">Addresses or CIDR ranges the token may be used from (empty: wherever the security policy
/// allows), on top of the policy's allow list.</param>
public sealed record ApiTokenInput(string? Name, Guid? UserId, List<string>? Scopes, DateTime? ExpiresAt, string? Description,
    List<string>? AllowedNetworks = null);

/// <summary>Scopes narrow what an API token may call (on top of its owner's permissions).</summary>
public static class ApiScopes
{
    public sealed record Scope(string Code, string Name, string Description, string[] Prefixes);

    public static readonly IReadOnlyList<Scope> Catalog =
    [
        new("read", "فقط خواندن", "فقط درخواست‌های خواندنی (GET)؛ با دامنه‌های دیگر ترکیب می‌شود", []),
        new("forms", "فرم‌ها و فهرست‌ها", "رکوردها، فرم‌ها و نماها", ["/api/forms"]),
        new("processes", "فرایندها و کارتابل", "شروع فرایند، کارها، پرونده‌ها و جدول‌های تصمیم", ["/api/processes", "/api/tasks", "/api/instances", "/api/decisions", "/api/kartable", "/api/incidents"]),
        new("documents", "اسناد", "کتابخانه‌ها، اسناد و پرسش از اسناد", ["/api/libraries", "/api/documents", "/api/rag"]),
        new("reports", "گزارش‌ها", "گزارش، داشبورد و تحلیل", ["/api/reports", "/api/dashboards", "/api/analytics"]),
        new("ai", "هوش مصنوعی", "گفتگو با دستیار", ["/api/ai"]),
        new("files", "فایل‌ها", "بارگذاری و دریافت فایل", ["/api/files", "/api/uploads"]),
        new("workspaces", "فضاهای کاری و دسترسی‌ها", "فضاهای کاری و دسترسی موارد", ["/api/workspaces", "/api/securables", "/api/permission-levels"]),
        new("identity", "کاربران، گروه‌ها و چارت", "همگام‌سازی از سامانهٔ منابع انسانی", ["/api/admin/users", "/api/admin/groups", "/api/admin/org", "/api/directory"]),
        // /api/admin/backups stays in this scope on purpose: its whole-server export and restore from a file refuse every
        // token in the endpoint itself (session_required, Modules/Admin/Exports.cs PackageRights), whatever its scopes
        new("admin", "مدیریت سامانه", "همهٔ نشانی‌های مدیریتی", ["/api/admin"]),
        new("live", "رویدادهای زنده", "خبر لحظه‌ای تغییرهای کارتابل، اعلان‌ها و اسناد صاحب توکن", [LiveHub.Path, "/api/live"]),
    ];

    // demo mode (DemoMode) is in no scope on purpose and open to every token: its list is anyone's (anonymous), and its
    // sign-in and switch are a browser's — each refuses a token itself with session_required, a clearer answer than
    // token_scope
    private static readonly string[] Always = ["/api/auth/me", "/api/meta", "/api/health", "/api/auth/demo"];

    public static bool Known(string code) => Catalog.Any(c => c.Code == code);

    /// <summary>"read" = safe methods only; area scopes = only those URL prefixes; no scope = nothing but the token's own
    /// state (tokens need explicit scopes: one made before they did is never read as everything its owner may do). The live
    /// hub only pushes (a client calls nothing there): "read" lets its negotiation, a POST, through.</summary>
    public static bool Allows(IReadOnlyCollection<string> scopes, string method, PathString path)
    {
        if (Always.Any(a => path.StartsWithSegments(a))) return true;
        if (scopes.Count == 0) return false;
        if (scopes.Contains("read") && !path.StartsWithSegments(LiveHub.Path)
            && !(HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method))) return false;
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

/// <summary>Refuses API-token requests outside the token's scopes before anything else runs: the API's, and the live hub's
/// (which pushes what the API would show).</summary>
public sealed class ApiTokenScopeMiddleware(RequestDelegate next)
{
    public async Task Invoke(HttpContext ctx, ApiTokenScopeCache cache)
    {
        var auth = ctx.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer rv_", StringComparison.Ordinal)
            && (ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/hubs")))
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
                await ctx.Response.WriteAsJsonAsync(new
                {
                    status = 403, code = "token_scope",
                    title = scopes.Length == 0
                        ? "این توکن API دامنه‌ای ندارد و جز وضعیت خودش به چیزی دسترسی ندارد؛ توکن تازه‌ای با دامنه‌های لازم بسازید."
                        : "دامنهٔ این توکن API اجازهٔ این درخواست را نمی‌دهد.",
                });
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
/// API tokens for integrations ("Authorization: Bearer rv_…"): shown once, only the SHA-256 is stored, with explicit
/// scopes, an expiry within the policy's cap, optionally the networks they may be used from, revocable and rotatable.
/// A token acts as its owner: a service account (a personal token only for someone without any privileged right), and
/// only a session makes it or gives it a new key — never another token. A token carries two-step sign-in only when the
/// session that made it checked a second factor (<see cref="SessionStore.ValidateApiToken"/>).
/// </summary>
public sealed class ApiTokenService(Db db, AccessService access, AuditService audit, SettingsService settings, ApiTokenScopeCache cache,
    LiveConnections live)
{
    private const int MaxNetworks = 50;

    private sealed record Checked(string Name, string[] Scopes, string[] Networks, DateTime Expires, string? Description);

    /// <summary>What a new token would be, or 422: a name, at least one known scope, readable networks, and an expiry in
    /// the future within the cap (no date: the default lifetime).</summary>
    private static Checked Check(ApiTokenInput input, IdentitySettings s)
    {
        var errors = new Dictionary<string, string[]>();
        var name = IdentityText.Trim(input.Name);
        if (name is null) errors["name"] = ["نام توکن لازم است."];
        var scopes = (input.Scopes ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct().ToArray();
        if (scopes.Length == 0) errors["scopes"] = ["دست‌کم یک دامنه برای توکن انتخاب کنید."];
        else if (scopes.FirstOrDefault(x => !ApiScopes.Known(x)) is { } bad) errors["scopes"] = [$"دامنهٔ «{bad}» شناخته نیست."];
        var networks = new List<string>();
        var unreadable = new List<string>();
        foreach (var entry in (input.AllowedNetworks ?? []).Select(x => x?.Trim() ?? "").Where(x => x.Length > 0).Distinct())
            if (Networks.TryParse(entry, out var net)) networks.Add(net.ToString());
            else unreadable.Add(entry);
        if (unreadable.Count > 0) errors["allowedNetworks"] = [$"این نشانی‌ها IP یا CIDR خوانا نیستند: {string.Join("، ", unreadable)}"];
        else if (networks.Distinct().Count() > MaxNetworks)
            errors["allowedNetworks"] = [$"یک توکن حداکثر {PersianText.ToPersianDigits(MaxNetworks.ToString())} نشانی مجاز دارد."];
        var now = DateTime.UtcNow;
        var max = s.MaxDaysInForce();
        var expires = Dates.Utc(input.ExpiresAt, endOfDay: true) ?? now.AddDays(s.DefaultDaysInForce());
        if (expires <= now) errors["expiresAt"] = ["تاریخ انقضا گذشته است."];
        // a date picked in the browser ends at the end of its (Tehran) day: one day more than the cap is still the cap
        else if (expires > now.AddDays(max + 1)) errors["expiresAt"] = [$"عمر توکن حداکثر {PersianText.ToPersianDigits(max.ToString())} روز است."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        return new Checked(name!, scopes, [.. networks.Distinct()], expires, IdentityText.Trim(input.Description));
    }

    /// <summary>
    /// Whose token it may be: a service account's, for someone who manages users and holds at least the account's global
    /// rights; the caller's own only while they hold — and may come to hold — no privileged right
    /// (<see cref="Administrators.Is"/>). A person's token would be a credential of their rights for up to a year apart from
    /// their sign-in, and making one takes «manage integrations», itself such a right: tokens are service accounts'.
    /// </summary>
    private async Task DemandOwner(UserContext who, Guid target, CancellationToken ct)
    {
        var owner = await db.One<(Guid Id, bool IsService, string Status, bool Emergency)>(
            "select id, is_service, status, emergency from iam.users where id = @target and deleted_at is null", new { target }, ct);
        if (owner.Id == Guid.Empty) throw ApiException.BadRequest("کاربر پیدا نشد.");
        if (owner.Status != "active") throw ApiException.BadRequest("حساب غیرفعال است.");
        // break-glass access is its short, alerted sessions only (EmergencyAccess): a token would outlive them
        if (owner.Emergency) throw ApiException.BadRequest("حساب اضطراری توکن API ندارد؛ دسترسی اضطراری فقط با نشست کوتاه خود آن است.", "emergency_account");
        if (target == who.Require().Id)
        {
            if (await Administrators.Is(access, await access.Principals(target, ct), ct))
                throw new ApiException(403, "service_account_required",
                    "توکن API شخصی برای کسی که دسترسی مدیریتی دارد ساخته یا تازه نمی‌شود؛ برای یکپارچه‌سازی یک «حساب سرویس» با دسترسی‌های لازم بسازید و توکن را برای آن بگیرید.");
            return;
        }
        if (!owner.IsService) throw ApiException.Forbidden("توکن برای دیگران فقط روی حساب‌های سرویس ساخته می‌شود.");
        await access.DemandGlobal(who, Perm.ManageUsers, ct);
        await access.DemandContains(who, target, ct);
    }

    /// <summary>Tokens are made and given new keys in a session only: a token that could make or renew one — itself
    /// included — would never expire.</summary>
    private static SessionUser DemandSession(UserContext who)
    {
        var me = who.Require();
        if (me.IsApiToken)
            throw new ApiException(403, "session_required", "توکن API فقط در نشست ورود ساخته یا تازه می‌شود؛ هیچ توکنی توکن نمی‌سازد و خود را تازه نمی‌کند.");
        return me;
    }

    /// <summary>Two-step sign-in a token made now carries: checked in the very session making it (another token never).</summary>
    private static bool CarriesMfa(UserContext who) => who.User is { IsApiToken: false, MfaVerified: true };

    private static Task Insert(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction tx, Guid id, Guid target, Checked t, string token, bool mfa, Guid by, CancellationToken ct) =>
        c.ExecuteAsync(tx.Cmd("""
            insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, created_by, description, allowed_networks, mfa_verified)
            values (@id, @target, @Name, @hash, @Scopes, @Expires, @by, @Description, @Networks, @mfa)
            """, new { id, target, t.Name, hash = Tokens.Sha256(token), t.Scopes, t.Expires, by, t.Description, t.Networks, mfa }, ct));

    public async Task<(Guid Id, string Token)> Create(UserContext who, ApiTokenInput input, CancellationToken ct)
    {
        var me = DemandSession(who);
        var target = input.UserId ?? me.Id;
        await DemandOwner(who, target, ct);
        var t = Check(input, await settings.Get<IdentitySettings>(ct));
        var token = "rv_" + Tokens.New();
        var id = Uuid7.New();
        var mfa = CarriesMfa(who);
        await db.Tx(async (c, tx) =>
        {
            await Insert(c, tx, id, target, t, token, mfa, me.Id, ct);
            await audit.Log(who, "api_token.created", "api_token", id.ToString(),
                new { t.Name, user = target, t.Scopes, expires = t.Expires, networks = t.Networks, mfa }, tx: tx, ct: ct);
        }, ct);
        return (id, token);
    }

    /// <summary>
    /// A new secret for a token: a new token with the same owner, name, scopes and networks and the same lifetime again
    /// (within today's cap) replaces it, and the old one stops working at once. Its two-step sign-in is the rotating
    /// session's, as for a new token; a token without scopes cannot be rotated (it is made anew).
    /// </summary>
    public async Task<(Guid Id, string Token)> Rotate(UserContext who, Guid id, bool admin, CancellationToken ct)
    {
        var me = DemandSession(who);
        var old = await db.One<OldToken>("""
            select user_id, name, description, scopes, allowed_networks, created_at, expires_at, revoked_at from iam.api_tokens where id = @id
            """, new { id }, ct) ?? throw ApiException.NotFound();
        if (!admin && old.UserId != me.Id) throw ApiException.Forbidden();
        await DemandOwner(who, old.UserId, ct);
        if (old.RevokedAt is not null) throw ApiException.Conflict("این توکن باطل شده است؛ توکن تازه‌ای بسازید.", "token_revoked");
        var s = await settings.Get<IdentitySettings>(ct);
        var days = Math.Clamp((int)Math.Ceiling((old.ExpiresAt - old.CreatedAt).TotalDays), 1, s.MaxDaysInForce());
        var t = Check(new ApiTokenInput(old.Name, old.UserId, [.. old.Scopes ?? []], DateTime.UtcNow.AddDays(days), old.Description,
            [.. old.AllowedNetworks ?? []]), s);
        var token = "rv_" + Tokens.New();
        var newId = Uuid7.New();
        var mfa = CarriesMfa(who);
        await db.Tx(async (c, tx) =>
        {
            if (await c.ExecuteAsync(tx.Cmd("update iam.api_tokens set revoked_at = now(), replaced_by = @newId where id = @id and revoked_at is null",
                    new { id, newId }, ct)) == 0)
                throw ApiException.Conflict("این توکن باطل شده است؛ توکن تازه‌ای بسازید.", "token_revoked");
            await Insert(c, tx, newId, old.UserId, t, token, mfa, me.Id, ct);
            await audit.Log(who, "api_token.rotated", "api_token", newId.ToString(),
                new { replaced = id, t.Name, user = old.UserId, t.Scopes, expires = t.Expires, networks = t.Networks, mfa }, tx: tx, ct: ct);
        }, ct);
        cache.Invalidate();
        live.TokenChanged(id);
        return (newId, token);
    }

    private sealed class OldToken
    {
        public Guid UserId { get; set; }
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string[]? Scopes { get; set; }
        public string[]? AllowedNetworks { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime? RevokedAt { get; set; }
    }

    public Task<List<System.Text.Json.Nodes.JsonObject>> List(Guid? userId, CancellationToken ct) => db.Rows("""
        select t.id, t.name, t.description, t.user_id, u.display_name as user_name, u.username::text as username, u.is_service, t.scopes,
               t.allowed_networks, t.mfa_verified, t.expires_at, t.last_used_at, t.created_at, t.revoked_at, t.replaced_by,
               cb.display_name as created_by_name,
               case when t.revoked_at is not null then 'revoked' when t.expires_at <= now() then 'expired' else 'active' end as state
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
        live.TokenChanged(id);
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
        adm.MapPost("/{id:guid}/rotate", async (Guid id, UserContext who, AccessService access, ApiTokenService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageIntegrations, ct);
            var (newId, token) = await svc.Rotate(who, id, admin: true, ct);
            return Results.Ok(new { id = newId, token });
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
        me.MapPost("/{id:guid}/rotate", async (Guid id, UserContext who, AccessService access, ApiTokenService svc, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageIntegrations, ct);
            var (newId, token) = await svc.Rotate(who, id, admin: false, ct);
            return Results.Ok(new { id = newId, token });
        });
    }
}

/// <summary>
/// Every morning (Tehran time) whoever looks after a token that expires within the warning days
/// (<see cref="IdentitySettings.ApiTokenExpiryWarningDays"/>) is told so once: for a service account's token the person who
/// made it (or rotated it last), pointed at the page where it is rotated; for a personal token made before tokens became
/// service accounts' (it is not renewed: <see cref="ApiTokenService"/>) its owner, told to move its systems to one.
/// </summary>
public sealed class ApiTokenExpiryJob(Db db, SettingsService settings, Notifier notifier) : IJobHandler
{
    public const string KindName = "identity.api_token_expiry";
    public const string NoticeKind = "security.api_token_expiry";
    public string Kind => KindName;
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var s = await settings.Get<IdentitySettings>(ct);
        if (s.ApiTokenExpiryWarningDays <= 0) return JobOutcome.Done(new System.Text.Json.Nodes.JsonObject { ["skipped"] = "off" });
        var told = 0;
        await db.Tx(async (c, tx) =>
        {
            var due = (await c.QueryAsync<(string Name, DateTime ExpiresAt, bool IsService, string Owner, Guid? Recipient)>(tx.Cmd("""
                update iam.api_tokens t set expiry_noticed_at = now()
                from iam.users u
                where u.id = t.user_id and u.status = 'active' and u.deleted_at is null
                  and t.revoked_at is null and t.expiry_noticed_at is null
                  and t.expires_at > now() and t.expires_at <= now() + make_interval(days => @warn)
                returning t.name, t.expires_at, u.is_service, u.display_name,
                          case when u.is_service then (select r.id from iam.users r where r.id = t.created_by and r.status = 'active' and r.deleted_at is null)
                               else u.id end
                """, new { warn = s.ApiTokenExpiryWarningDays }, ct))).ToList();
            foreach (var t in due.Where(t => t.Recipient is not null))
            {
                var when = Jalali.Format(t.ExpiresAt, true, true);
                var body = t.IsService
                    ? $"توکن «{t.Name}» (حساب سرویس «{t.Owner}») {when} منقضی می‌شود؛ پیش از آن کلید تازه بگیرید تا سامانه‌هایی که از آن استفاده می‌کنند قطع نشوند."
                    : $"توکن شخصی «{t.Name}» {when} منقضی می‌شود و توکن شخصی دیگر تازه نمی‌شود؛ پیش از آن برای سامانه‌هایی که از آن استفاده می‌کنند " +
                      "توکنی روی یک حساب سرویس بگیرید (امنیت و ورود ← توکن‌های API) تا قطع نشوند.";
                await notifier.Add(tx, new NotificationInput(t.Recipient!.Value, NoticeKind, $"توکن API «{t.Name}» به‌زودی منقضی می‌شود", body,
                    t.IsService ? "/admin/security?tab=tokens" : "/my-access?tab=tokens"), ct);
                told++;
            }
        }, ct);
        await notifier.Flush();
        return JobOutcome.Done(new System.Text.Json.Nodes.JsonObject { ["notified"] = told });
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
