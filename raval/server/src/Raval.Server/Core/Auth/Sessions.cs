using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Dapper;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Raval.App;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <summary>Whom an API token signs in as, and the networks it may be used from (empty: wherever the policy allows).</summary>
public sealed record ApiTokenUser(SessionUser User, string[] Networks);

/// <summary>
/// Server-side sessions:the cookie holds a random token, the database its SHA-256 (iam.sessions), so sessions
/// can be listed and revoked. Idle and absolute timeouts come from the security settings. Validations are cached
/// for 20 seconds; last_seen_at is written at most once a minute. A revocation or a change of what a session carries
/// wins over a validation that read the session before it, however late that validation would keep what it read.
/// Changes written outside this process reach the cache through <see cref="SessionListener"/>.
/// </summary>
public sealed class SessionStore(Db db, SettingsService settings)
{
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(20);
    private sealed record Entry(SessionUser User, DateTime CachedAt, DateTime LastSeenWrite, long SessionGen, long UserGen, long Epoch);
    private readonly ConcurrentDictionary<string, Entry> _cache = new();

    // Changes count up in striped generations (by hash: bounded memory, and a count never goes back, so a captured value
    // cannot come round again; sharing a stripe only costs a spare reload): a session's (Revoke, MarkMfaPassed) and a
    // person's (RevokeAll, Forget: every session of theirs). A cached validation carries the counts of its session and
    // person and is served only while both are unchanged. The session's count is read before the database read; the
    // person is known only after it, so _userChanges, which every change of a person bumps before their stripe, keeps a
    // validation from storing what such a change overtook: either it reads the person's count after the bump (and then
    // sees _userChanges moved) or before it (and then carries a count that no longer matches). A change bumps before and
    // after its write, and again once the transaction it runs in commits (until then others still read the old row).
    private readonly long[] _sessionGens = new long[4096];
    private readonly long[] _userGens = new long[4096];
    private long _userChanges;
    // every change at once (ForgetAll): read before the database read, like a session's count
    private long _epoch;

    /// <summary>Tests: awaited by a validation of this flow once it has read the session, before it decides what to keep
    /// (a barrier for races with revocations).</summary>
    internal static readonly AsyncLocal<Func<Task>?> AfterRead = new();

    private static int Stripe(string sessionId, long[] gens) => (int)((uint)sessionId.GetHashCode() % (uint)gens.Length);
    private static int Stripe(Guid userId, long[] gens) => (int)((uint)userId.GetHashCode() % (uint)gens.Length);

    private void BumpSession(string sessionId)
    {
        Interlocked.Increment(ref _sessionGens[Stripe(sessionId, _sessionGens)]);
        _cache.TryRemove(sessionId, out _);
    }

    private void BumpUser(Guid userId)
    {
        Interlocked.Increment(ref _userChanges);
        Interlocked.Increment(ref _userGens[Stripe(userId, _userGens)]);
        foreach (var k in _cache.Where(x => x.Value.User.Id == userId).Select(x => x.Key).ToList()) _cache.TryRemove(k, out _);
    }

    /// <summary>What was read of the session before now is not served, nor what was read before the commit of the
    /// transaction this runs in (outside one, that is now).</summary>
    private void SessionChanged(string sessionId)
    {
        BumpSession(sessionId);
        db.AfterCommit(() => BumpSession(sessionId));
    }

    /// <summary>As <see cref="SessionChanged"/>, for every session of the person.</summary>
    private void UserChanged(Guid userId)
    {
        BumpUser(userId);
        db.AfterCommit(() => BumpUser(userId));
    }

    /// <param name="mfaVerified">A second factor was checked for this sign-in (not merely none owed).</param>
    public async Task<string> Create(Guid userId, bool mfaPassed, string? ip, string? userAgent, CancellationToken ct = default, bool mfaVerified = false)
    {
        var s = await settings.Get<SecuritySettings>(ct);
        var token = Tokens.New();
        var id = Tokens.Sha256(token);
        await db.Tx(async (c, tx) =>
        {
            // the account's row first, and only while it is in service: a disable or delete that commits before this is
            // seen (the update waits for the row and checks it again), one after it waits for this sign-in and then ends
            // its session too (iam.users_end_sessions, which takes the account's row before its sessions, as here)
            if (await c.ExecuteAsync(tx.Cmd("""
                    update iam.users set last_login_at = now(), failed_logins = 0, locked_until = null
                    where id = @userId and status = 'active' and deleted_at is null
                    """, new { userId }, ct)) == 0)
                throw ApiException.Unauthorized("حساب کاربری فعال نیست.");
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.sessions (id, user_id, expires_at, ip, user_agent, mfa_passed, mfa_verified)
                values (@id, @userId, now() + make_interval(hours => @hours), @ip, @ua, @mfaPassed, @mfaVerified)
                """, new { id, userId, hours = s.SessionMaxHours, ip, ua = userAgent is { Length: > 300 } u ? u[..300] : userAgent, mfaPassed,
                    mfaVerified = mfaPassed && mfaVerified }, ct));
            // keep at most N sessions per person: the oldest go first, cached or not
            var ended = await c.QueryAsync<string>(tx.Cmd("""
                update iam.sessions set revoked_at = now()
                where id in (select id from iam.sessions where user_id = @userId and revoked_at is null
                             order by last_seen_at desc offset @max)
                returning id
                """, new { userId, max = Math.Max(1, s.MaxSessionsPerUser) }, ct));
            foreach (var e in ended) SessionChanged(e);
        }, ct);
        return token;
    }

    public async Task<SessionUser?> Validate(string token, CancellationToken ct = default)
    {
        var id = Tokens.Sha256(token);
        var now = DateTime.UtcNow;
        var sessionStripe = Stripe(id, _sessionGens);
        var epoch = Interlocked.Read(ref _epoch);
        var sessionGen = Interlocked.Read(ref _sessionGens[sessionStripe]);
        var hit = _cache.TryGetValue(id, out var cached) ? cached : null;
        if (hit is not null && hit.Epoch == epoch && hit.SessionGen == sessionGen && hit.UserGen == Interlocked.Read(ref _userGens[Stripe(hit.User.Id, _userGens)])
            && now - hit.CachedAt < CacheFor)
            return hit.User;
        var userChanges = Interlocked.Read(ref _userChanges);
        var s = await settings.Get<SecuritySettings>(ct);
        var row = await db.One<SessionRow>("""
            select s.id, s.user_id, s.expires_at, s.last_seen_at, s.mfa_passed, s.mfa_verified, s.revoked_at,
                   u.username::text as username, u.display_name, u.org_unit_id, u.is_system_admin, u.status, u.deleted_at, u.must_change_password
            from iam.sessions s join iam.users u on u.id = s.user_id
            where s.id = @id
            """, new { id }, ct);
        if (AfterRead.Value is { } hold) await hold();
        if (row is null || row.RevokedAt is not null || row.ExpiresAt <= now || row.Status != "active" || row.DeletedAt is not null
            || row.LastSeenAt.AddMinutes(s.SessionIdleMinutes) <= now)
        {
            _cache.TryRemove(id, out _);
            return null;
        }
        var user = new SessionUser(row.UserId, row.Username, row.DisplayName, row.OrgUnitId, row.IsSystemAdmin, row.MfaPassed, row.MustChangePassword, id, row.MfaVerified);
        var lastWrite = hit?.LastSeenWrite ?? default;
        if (now - lastWrite > TimeSpan.FromMinutes(1))
        {
            await db.Exec("update iam.sessions set last_seen_at = now() where id = @id", new { id }, ct);
            lastWrite = now;
        }
        // kept only when no change of the session or of its person came after the read (the age counts from the read);
        // the person's count is read before that check (see _userChanges)
        var userGen = Interlocked.Read(ref _userGens[Stripe(user.Id, _userGens)]);
        if (Interlocked.Read(ref _userChanges) == userChanges && Interlocked.Read(ref _sessionGens[sessionStripe]) == sessionGen
            && Interlocked.Read(ref _epoch) == epoch)
            _cache[id] = new Entry(user, now, lastWrite, sessionGen, userGen, epoch);
        return user;
    }

    public async Task Revoke(string sessionId, CancellationToken ct = default)
    {
        SessionChanged(sessionId);
        await db.Exec("update iam.sessions set revoked_at = now() where id = @sessionId and revoked_at is null", new { sessionId }, ct);
        SessionChanged(sessionId);
    }

    public async Task RevokeAll(Guid userId, string? exceptSessionId = null, CancellationToken ct = default)
    {
        UserChanged(userId);
        await db.Exec("update iam.sessions set revoked_at = now() where user_id = @userId and revoked_at is null and id is distinct from @exceptSessionId",
            new { userId, exceptSessionId }, ct);
        UserChanged(userId);
    }

    /// <summary>A second factor was checked in the session (verification or enrolment): it owes nothing more, and an API
    /// token made in it may carry two-step sign-in.</summary>
    public async Task MarkMfaPassed(string sessionId, CancellationToken ct = default)
    {
        SessionChanged(sessionId);
        await db.Exec("update iam.sessions set mfa_passed = true, mfa_verified = true where id = @sessionId", new { sessionId }, ct);
        SessionChanged(sessionId);
    }

    /// <summary>The person's account changed (administrator flag, name, status): their sessions' cached validations are
    /// not served again, nor what a validation read before the change and keeps later. Call it once the change is
    /// written (inside its transaction it counts again at the commit).</summary>
    public void Forget(Guid userId) => UserChanged(userId);

    /// <summary>The session changed (revoked, two-step sign-in passed) outside this store: as <see cref="Revoke"/> does
    /// for its own change.</summary>
    public void ForgetSession(string sessionId) => SessionChanged(sessionId);

    /// <summary>Nothing cached before now is served, nor what a validation read before now and keeps later: for changes
    /// that may have been missed (the session listener, once it listens again).</summary>
    public void ForgetAll()
    {
        Interlocked.Increment(ref _epoch);
        _cache.Clear();
    }

    /// <summary>
    /// API tokens: "Authorization: Bearer rv_…" for integrations (within their scopes and the owner's permissions), read
    /// on every request. Two-step sign-in: when the policy demands it of the owner, the token counts as having passed it
    /// only if it was made in a session that checked a second factor and the policy lets tokens carry it
    /// (<see cref="SecuritySettings.ApiTokensCarryMfa"/>); otherwise the request guard refuses it ("mfa_required"), as
    /// it refuses a session that still owes the code. The networks are the token's own (checked by the handler).
    /// </summary>
    public async Task<ApiTokenUser?> ValidateApiToken(string token, CancellationToken ct = default)
    {
        var hash = Tokens.Sha256(token);
        var s = await settings.Get<SecuritySettings>(ct);
        var row = await db.One<TokenRow>("""
            select t.id, t.user_id, t.expires_at, t.revoked_at, t.allowed_networks, t.mfa_verified,
                   u.username::text as username, u.display_name, u.org_unit_id, u.is_system_admin, u.status, u.deleted_at
            from iam.api_tokens t join iam.users u on u.id = t.user_id
            where t.token_hash = @hash
            """, new { hash }, ct);
        if (row is null || row.RevokedAt is not null || row.ExpiresAt <= DateTime.UtcNow || row.Status != "active" || row.DeletedAt is not null) return null;
        _ = db.Exec("update iam.api_tokens set last_used_at = now() where token_hash = @hash and (last_used_at is null or last_used_at < now() - interval '5 minutes')", new { hash });
        var passed = !MfaPolicy.Demands(s, row.IsSystemAdmin) || (row.MfaVerified && s.ApiTokensCarryMfa);
        return new ApiTokenUser(new SessionUser(row.UserId, row.Username, row.DisplayName, row.OrgUnitId, row.IsSystemAdmin, passed, false, "api:" + row.Id),
            row.AllowedNetworks ?? []);
    }

    private sealed class TokenRow
    {
        public Guid Id { get; set; }
        public Guid UserId { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime? RevokedAt { get; set; }
        public string[]? AllowedNetworks { get; set; }
        public bool MfaVerified { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public Guid? OrgUnitId { get; set; }
        public bool IsSystemAdmin { get; set; }
        public string Status { get; set; } = "";
        public DateTime? DeletedAt { get; set; }
    }

    private sealed class SessionRow
    {
        public string Id { get; set; } = "";
        public Guid UserId { get; set; }
        public DateTime ExpiresAt { get; set; }
        public DateTime LastSeenAt { get; set; }
        public bool MfaPassed { get; set; }
        public bool MfaVerified { get; set; }
        public DateTime? RevokedAt { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public Guid? OrgUnitId { get; set; }
        public bool IsSystemAdmin { get; set; }
        public string Status { get; set; } = "";
        public DateTime? DeletedAt { get; set; }
        public bool MustChangePassword { get; set; }
    }
}

public sealed class SessionAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SessionStore sessions,
    SettingsService settings,
    UserContext who) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "RavalSession";
    private const string RefusedKey = "raval.auth.refused";
    private sealed record Refusal(string Code, string Title);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var ip = Context.Connection.RemoteIpAddress;
        who.Ip = ip?.ToString();
        who.UserAgent = Request.Headers.UserAgent.ToString();
        SessionUser? user = null;
        var auth = Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer rv_", StringComparison.Ordinal))
        {
            if (await sessions.ValidateApiToken(auth[7..], Context.RequestAborted) is { } token)
            {
                // every request of a token comes from where the policy's allow list (as at sign-in) and the token's own
                // networks allow: anywhere else it signs nobody in, and the answer says why (403, not a sign-in prompt)
                if (!PasswordPolicy.IpAllowed(await settings.Get<SecuritySettings>(Context.RequestAborted), who.Ip) || !PasswordPolicy.InNetworks(token.Networks, ip))
                {
                    Logger.LogWarning("API token {Token} of {User} refused from {Ip}: outside the networks allowed", token.User.SessionId, token.User.Username, who.Ip);
                    return Refuse("network_not_allowed", "استفاده از این توکن API از این نشانی شبکه مجاز نیست.");
                }
                user = token.User;
            }
        }
        else if (Request.Cookies.TryGetValue(AppInfo.SessionCookie, out var token) && !string.IsNullOrEmpty(token))
            user = await sessions.Validate(token, Context.RequestAborted);
        if (user is null) return AuthenticateResult.NoResult();
        who.User = user;
        var identity = new ClaimsIdentity([new Claim("sub", user.Id.ToString()), new Claim(ClaimTypes.Name, user.Username), new Claim("sid", user.SessionId)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    /// <summary>A credential that is valid but may not be used for this request: nobody is signed in, and an endpoint that
    /// needs someone answers 403 with the reason (anonymous ones, such as sign-in, still answer).</summary>
    private AuthenticateResult Refuse(string code, string title)
    {
        Context.Items[RefusedKey] = new Refusal(code, title);
        return AuthenticateResult.Fail(title);
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        if (Context.Items.TryGetValue(RefusedKey, out var item) && item is Refusal refused)
        {
            Response.StatusCode = 403;
            Response.ContentType = "application/problem+json";
            await Response.WriteAsJsonAsync(new { status = 403, code = refused.Code, title = refused.Title }, Json.Options);
            return;
        }
        Response.StatusCode = 401;
        Response.ContentType = "application/problem+json";
        await Response.WriteAsJsonAsync(new { status = 401, code = "unauthorized", title = "ابتدا وارد شوید." }, Json.Options);
    }

    protected override async Task HandleForbiddenAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = 403;
        Response.ContentType = "application/problem+json";
        await Response.WriteAsJsonAsync(new { status = 403, code = "forbidden", title = "دسترسی لازم برای این کار را ندارید." }, Json.Options);
    }
}

/// <summary>
/// Request guards for /api: state-changing requests authenticated by cookie must carry the X-Raval-Request
/// header (a cross-site page cannot add it without a CORS preflight, which is never allowed), and a session
/// that still owes the two-step code (or its enrolment) or a password change reaches only that step, its own
/// state and sign-out: not the other auth endpoints (switching two-step sign-in off, sessions, the password).
/// </summary>
public sealed class RequestGuardMiddleware(RequestDelegate next)
{
    private static readonly string[] Always = ["/api/auth/me", "/api/auth/logout", "/api/auth/login", "/api/auth/sso", "/api/meta", "/api/health", "/api/setup"];
    private static readonly string[] MfaStep = ["/api/auth/mfa/verify", "/api/auth/mfa/setup", "/api/auth/mfa/enable"];
    private static readonly string[] PasswordStep = ["/api/auth/change-password"];

    private static bool Under(PathString path, string[] prefixes) => prefixes.Any(p => path.StartsWithSegments(p));

    public async Task Invoke(HttpContext ctx, UserContext who)
    {
        var path = ctx.Request.Path;
        if (path.StartsWithSegments("/api"))
        {
            var safe = HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method) || HttpMethods.IsOptions(ctx.Request.Method);
            // exempt: a request its API token authenticated (no cookie involved), or one carrying a token that
            // authenticated nobody (it is refused as not signed in). A cookie session needs the header whatever
            // Authorization says: the handler falls back to the cookie for a value that is not an API token.
            var bearer = who.User is { } signedIn
                ? signedIn.IsApiToken
                : ctx.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.Ordinal);
            if (!safe && !bearer && !ctx.Request.Headers.ContainsKey(AppInfo.CsrfHeader))
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsJsonAsync(new { status = 403, code = "csrf", title = "درخواست نامعتبر است؛ صفحه را دوباره بارگذاری کنید." });
                return;
            }
            if (who.User is { } u && !Under(path, Always))
            {
                // an API token takes no two-step step: one that does not carry two-step sign-in the policy demands of its
                // owner reaches nothing but its own state
                if (!u.MfaPassed && u.IsApiToken)
                {
                    ctx.Response.StatusCode = 403;
                    await ctx.Response.WriteAsJsonAsync(new
                    {
                        status = 403, code = "mfa_required",
                        title = "ورود دومرحله‌ای برای صاحب این توکن الزامی است و توکن آن را همراه ندارد؛ پس از ورود دومرحله‌ای توکن تازه‌ای بسازید.",
                    });
                    return;
                }
                if (!u.MfaPassed && !Under(path, MfaStep))
                {
                    ctx.Response.StatusCode = 403;
                    await ctx.Response.WriteAsJsonAsync(new { status = 403, code = "mfa_required", title = "ابتدا ورود دومرحله‌ای را کامل کنید." });
                    return;
                }
                if (u.MfaPassed && u.MustChangePassword && !Under(path, PasswordStep))
                {
                    ctx.Response.StatusCode = 403;
                    await ctx.Response.WriteAsJsonAsync(new { status = 403, code = "password_change_required", title = "ابتدا گذرواژه را تغییر دهید." });
                    return;
                }
            }
        }
        await next(ctx);
    }
}

/// <summary>Login against the bank's directory (LDAP/Active Directory). Implemented by the identity module.</summary>
public interface IDirectoryAuthenticator
{
    Task<bool> Enabled(CancellationToken ct);
    /// <summary>Binds as the person; on success the user row is created or refreshed and its id returned.</summary>
    Task<Guid?> Authenticate(string username, string password, CancellationToken ct);
    /// <summary>Maps a Windows (Kerberos/NTLM) identity "DOMAIN\user" to a user id, creating it from the directory if needed.</summary>
    Task<Guid?> ResolveWindowsUser(string windowsName, CancellationToken ct);

    /// <summary>Whether Windows single sign-on is offered on the login page (the directory's own SSO switch).</summary>
    Task<bool> SsoEnabled(CancellationToken ct) => Enabled(ct);
}

public static class PasswordPolicy
{
    /// <summary>What is wrong with a new password under the policy (empty: nothing): length, character classes, the
    /// user name, and the common and banned passwords (<see cref="BannedPasswords"/>). Reuse of earlier passwords needs
    /// the account's history: <see cref="PasswordHistory"/>.</summary>
    public static List<string> Check(string? password, SecuritySettings s, string? username = null)
    {
        password ??= ""; // a missing field is a too-short password, not a server error
        var errors = new List<string>();
        if (password.Length < s.PasswordMinLength) errors.Add($"گذرواژه باید دست‌کم {Persian.PersianText.ToPersianDigits(s.PasswordMinLength.ToString())} نویسه باشد.");
        if (s.PasswordRequireDigit && !password.Any(char.IsDigit)) errors.Add("گذرواژه باید عدد داشته باشد.");
        if (s.PasswordRequireUpper && !password.Any(char.IsUpper)) errors.Add("گذرواژه باید حرف بزرگ لاتین داشته باشد.");
        if (s.PasswordRequireLower && !password.Any(char.IsLower)) errors.Add("گذرواژه باید حرف کوچک لاتین داشته باشد.");
        if (s.PasswordRequireSymbol && password.All(char.IsLetterOrDigit)) errors.Add("گذرواژه باید نماد (مثل ! یا #) داشته باشد.");
        if (username is not null && password.Contains(username, StringComparison.OrdinalIgnoreCase)) errors.Add("گذرواژه نباید نام کاربری را داشته باشد.");
        if (password.Length > 0 && BannedPasswords.Why(password, s.PasswordBannedWords) is { } banned) errors.Add(banned);
        return errors;
    }

    /// <summary>When the password of a local account set at <paramref name="changedAt"/> expires under the policy (null:
    /// passwords do not expire).</summary>
    public static DateTime? ExpiresAt(SecuritySettings s, DateTime changedAt) =>
        s.PasswordMaxAgeDays > 0 ? changedAt.AddDays(s.PasswordMaxAgeDays) : null;

    public static bool IpAllowed(SecuritySettings s, string? ip)
    {
        if (s.IpAllowList.Count == 0 || ip is null) return true;
        if (!IPAddress.TryParse(ip, out var addr)) return false;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        if (IPAddress.IsLoopback(addr)) return true;
        foreach (var entry in s.IpAllowList)
            if (TryParseNetwork(entry, out var net) && net.Contains(addr)) return true;
        return false;
    }

    /// <summary>Whether the address is in one of the networks: none listed allows every address; an unknown address, or a
    /// loopback one that is not listed, is in none of them (unlike the policy's allow list, nothing is exempt).</summary>
    public static bool InNetworks(IReadOnlyCollection<string> networks, IPAddress? ip)
    {
        if (networks.Count == 0) return true;
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        foreach (var entry in networks)
            if (TryParseNetwork(entry, out var net) && net.Contains(ip)) return true;
        return false;
    }

    /// <summary>
    /// An allow-list entry: a single address or address/prefix. Bits after the prefix are cleared
    /// ("192.168.10.1/24" is 192.168.10.0/24) instead of making the entry unreadable, whatever the runtime's
    /// IPNetwork.Parse does with them.
    /// </summary>
    public static bool TryParseNetwork(string? entry, out IPNetwork network)
    {
        network = default;
        var s = entry?.Trim() ?? "";
        var slash = s.IndexOf('/');
        if (!IPAddress.TryParse(slash < 0 ? s : s[..slash], out var addr)) return false;
        if (addr.IsIPv4MappedToIPv6) addr = addr.MapToIPv4();
        var bits = addr.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork ? 32 : 128;
        var prefix = bits;
        if (slash >= 0 && (!int.TryParse(s[(slash + 1)..], System.Globalization.NumberStyles.None, null, out prefix) || prefix > bits)) return false;
        var bytes = addr.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(0xFF << (8 - Math.Clamp(prefix - i * 8, 0, 8)));
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }
}
