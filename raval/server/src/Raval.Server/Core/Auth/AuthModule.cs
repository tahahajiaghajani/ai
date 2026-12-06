using Dapper;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

public sealed record LoginRequest(string? Username, string? Password, string? MfaCode);
public sealed record ChangePasswordRequest(string? Current, string? New);
public sealed record MfaCodeRequest(string? Code);
/// <param name="Password">The account's password (local accounts); <paramref name="Current"/> is its older name.</param>
/// <param name="Code">A current code of the authenticator app.</param>
public sealed record MfaDisableRequest(string? Password, string? Current, string? Code);
public sealed record FirstAdminRequest(string? Token, string? Username, string? DisplayName, string? Password, string? OrgName);

public sealed class AuthModule : IModule
{
    public int Order => 0;
    public string Name => "auth";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<SessionListener>();
        services.AddHostedService(sp => sp.GetRequiredService<SessionListener>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/auth").WithTags("auth");

        g.MapPost("/login", Login).AllowAnonymous().RequireRateLimiting("login");
        g.MapPost("/logout", async (HttpContext http, UserContext who, SessionStore sessions) =>
        {
            if (who.User is { } u && !u.SessionId.StartsWith("api:", StringComparison.Ordinal)) await sessions.Revoke(u.SessionId);
            http.Response.Cookies.Delete(AppInfo.SessionCookie);
            return Results.Ok(new { ok = true });
        }).AllowAnonymous();
        g.MapGet("/me", Me).RequireAuthorization();
        g.MapPost("/change-password", ChangePassword).RequireAuthorization().RequireRateLimiting("login");
        g.MapPost("/mfa/setup", MfaSetup).RequireAuthorization();
        g.MapPost("/mfa/enable", MfaEnable).RequireAuthorization().RequireRateLimiting("login");
        g.MapPost("/mfa/verify", MfaVerify).RequireAuthorization().RequireRateLimiting("mfa");
        g.MapPost("/mfa/disable", MfaDisable).RequireAuthorization().RequireRateLimiting("login");
        // sessions that still work: not revoked, not expired, not idle past the policy (as SessionStore.Validate decides)
        g.MapGet("/sessions", async (UserContext who, Db db, SettingsService settings, CancellationToken ct) =>
            Results.Ok(await db.Rows("""
                select id, created_at, last_seen_at, ip, user_agent, (id = @sid) as current
                from iam.sessions where user_id = @uid and revoked_at is null and expires_at > now()
                  and last_seen_at > now() - make_interval(mins => @idle)
                order by last_seen_at desc, created_at desc, id desc
                """, new { uid = who.Id, sid = who.Require().SessionId, idle = (await settings.Get<SecuritySettings>(ct)).SessionIdleMinutes }, ct))).RequireAuthorization();
        g.MapDelete("/sessions/{id}", async (string id, UserContext who, Db db, SessionStore sessions) =>
        {
            var owns = await db.Scalar<bool>("select exists(select 1 from iam.sessions where id = @id and user_id = @uid)", new { id, uid = who.Id });
            if (!owns) throw ApiException.NotFound();
            await sessions.Revoke(id);
            return Results.Ok(new { ok = true });
        }).RequireAuthorization();
        if (api.ServiceProvider.GetRequiredService<RavalOptions>().Security.WindowsAuth)
            g.MapGet("/sso", Sso).RequireAuthorization(p => p.AddAuthenticationSchemes(NegotiateDefaults.AuthenticationScheme).RequireAuthenticatedUser());

        api.MapGet("/meta", Meta).AllowAnonymous();
        api.MapGet("/health", () => Results.Ok(new { ok = true, version = AppInfo.Version })).AllowAnonymous();
        api.MapPost("/setup/first-admin", FirstAdmin).AllowAnonymous().RequireRateLimiting("login");
    }

    private static CookieOptions CookieFor(HttpContext http) => new()
    {
        HttpOnly = true,
        Secure = http.Request.IsHttps,
        SameSite = SameSiteMode.Strict,
        Path = "/",
        IsEssential = true,
    };

    private static async Task<IResult> Login(LoginRequest req, HttpContext http, Db db, SessionStore sessions, SettingsService settings,
        AuditService audit, UserContext who, IServiceProvider sp, CancellationToken ct)
    {
        var s = await settings.Get<SecuritySettings>(ct);
        var ip = http.Connection.RemoteIpAddress?.ToString();
        if (!PasswordPolicy.IpAllowed(s, ip)) throw ApiException.Forbidden("ورود از این نشانی شبکه مجاز نیست.");
        var username = (req.Username ?? "").Trim();
        if (username.Contains('\\')) username = username[(username.IndexOf('\\') + 1)..];
        if (username.Length == 0 || string.IsNullOrEmpty(req.Password)) throw ApiException.BadRequest("نام کاربری و گذرواژه را وارد کنید.");

        var u = await db.One<LoginRow>("""
            select id, username::text as username, password_hash, source, status, locked_until, mfa_enabled, mfa_secret, is_system_admin, failed_logins
            from iam.users where username = @username and deleted_at is null
            """, new { username }, ct);

        // the generic answer hides which part was wrong; once the password was accepted (the first step said so by asking
        // for the code) a wrong code is called one, so people do not retype a right password
        async Task<IResult> Fail(string reason, Guid? uid, string message = "نام کاربری یا گذرواژه درست نیست.")
        {
            if (uid is { } id && await CountFailure(db, s, id, ct))
                await audit.Write(who, "auth.locked", "user", id.ToString(), new { username, ip }, ct: ct);
            await audit.Write(who, "auth.login_failed", "user", uid?.ToString(), new { username, reason, ip }, ct: ct);
            await Task.Delay(Random.Shared.Next(200, 600), ct);
            throw ApiException.Unauthorized(message);
        }

        if (u is not null && u.LockedUntil > DateTime.UtcNow) throw Locked();
        if (u is not null && u.Status != "active") return await Fail("disabled", u.Id);

        Guid? userId = null;
        if (u is { Source: "local" })
        {
            if (!s.AllowLocalLogin && !u.IsSystemAdmin) return await Fail("local_disabled", u.Id);
            if (!await PasswordHasher.VerifyAsync(req.Password, u.PasswordHash, ct)) return await Fail("bad_password", u.Id);
            userId = u.Id;
        }
        else if (sp.GetService<IDirectoryAuthenticator>() is { } dir && await dir.Enabled(ct))
        {
            userId = await dir.Authenticate(username, req.Password, ct);
            if (userId is null) return await Fail("directory_rejected", u?.Id);
            u = await db.One<LoginRow>("select id, username::text as username, password_hash, source, status, locked_until, mfa_enabled, mfa_secret, is_system_admin, failed_logins from iam.users where id = @userId", new { userId }, ct);
            if (u is null || u.Status != "active") return await Fail("disabled", userId);
        }
        else return await Fail("unknown_user", u?.Id);

        // multi-factor: required when enrolled; when the policy demands it and the person is not enrolled,
        // the session is created with mfa_passed = false and only the MFA setup endpoints answer
        var mustHaveMfa = s.MfaRequired == "all" || (s.MfaRequired == "admins" && u!.IsSystemAdmin);
        var mfaPassed = !u!.MfaEnabled && !mustHaveMfa;
        if (u.MfaEnabled)
        {
            if (string.IsNullOrWhiteSpace(req.MfaCode)) return Results.Ok(new { status = "mfa_code_required" });
            if (!await AcceptCode(db, sp.GetRequiredService<SecretProtector>(), u.Id, u.MfaSecret!, req.MfaCode, ct))
                return await Fail("bad_mfa_code", u.Id, "کد ورود دومرحله‌ای درست نیست.");
            mfaPassed = true;
        }
        // the policy's password age (local accounts; Active Directory keeps its own): an older password must be changed
        // before anything else, as after an administrator's reset (coalesce: accounts that never recorded the change)
        if (s.PasswordMaxAgeDays > 0 && u.Source == "local" && await db.Exec("""
                update iam.users set must_change_password = true
                where id = @id and not must_change_password and coalesce(password_changed_at, created_at) < now() - make_interval(days => @days)
                """, new { id = u.Id, days = s.PasswordMaxAgeDays }, ct) == 1)
            await audit.Write(new UserContext { Ip = ip, User = new SessionUser(u.Id, u.Username, u.Username, null, u.IsSystemAdmin, mfaPassed, true, "") },
                "auth.password_expired", "user", u.Id.ToString(), new { maxAgeDays = s.PasswordMaxAgeDays }, ct: ct);
        var token = await sessions.Create(userId!.Value, mfaPassed, ip, http.Request.Headers.UserAgent.ToString(), ct);
        http.Response.Cookies.Append(AppInfo.SessionCookie, token, CookieFor(http));
        await audit.Write(new UserContext { Ip = ip, User = new SessionUser(u.Id, u.Username, u.Username, null, u.IsSystemAdmin, true, false, "") },
            "auth.login", "user", u.Id.ToString(), new { method = u.Source }, ct: ct);
        return Results.Ok(new { status = mfaPassed ? "ok" : "mfa_setup_required" });
    }

    private static ApiException Locked() => new(423, "locked", "حساب به دلیل تلاش‌های ناموفق موقتاً قفل شده است؛ کمی بعد دوباره تلاش کنید.");

    /// <summary>
    /// Checks a two-step code and takes its time step, once: a code that was already used (or an older one of the
    /// window) is refused, whichever client sends it again (RFC 6238 §5.2). Atomic across parallel requests.
    /// </summary>
    private static async Task<bool> AcceptCode(Db db, SecretProtector protector, Guid userId, string storedSecret, string? code, CancellationToken ct) =>
        Totp.MatchStep(protector.Unprotect(storedSecret), code, DateTime.UtcNow) is { } step
        && await db.Exec("update iam.users set mfa_last_step = @step where id = @userId and (mfa_last_step is null or mfa_last_step < @step)",
            new { userId, step }, ct) == 1;

    /// <summary>
    /// Counts a failed sign-in step (password or two-step code). At the threshold the account locks for the policy's
    /// minutes and the count starts over, so once the lock ends one typo does not lock it again. True when it locked.
    /// </summary>
    private static async Task<bool> CountFailure(Db db, SecuritySettings s, Guid id, CancellationToken ct)
    {
        var n = await db.Scalar<int>("update iam.users set failed_logins = failed_logins + 1 where id = @id returning failed_logins", new { id }, ct);
        if (s.LockoutThreshold <= 0 || n < s.LockoutThreshold) return false;
        await db.Exec("update iam.users set locked_until = now() + make_interval(mins => @m), failed_logins = 0 where id = @id", new { id, m = s.LockoutMinutes }, ct);
        return true;
    }

    private static async Task<IResult> Me(UserContext who, Db db, AccessService access, SettingsService settings, CancellationToken ct)
    {
        var u = who.Require();
        var row = await db.Row("""
            select u.id, u.username::text as username, u.display_name, u.email::text as email, u.mobile, u.title, u.org_unit_id, ou.name as org_unit_name,
                   u.is_system_admin, u.mfa_enabled, u.must_change_password, u.preferences, u.source, u.last_login_at
            from iam.users u left join iam.org_units ou on ou.id = u.org_unit_id where u.id = @id
            """, new { id = u.Id }, ct);
        var global = await access.Global(who, ct);
        var general = await settings.Get<GeneralSettings>(ct);
        var security = await settings.Get<SecuritySettings>(ct);
        return Results.Ok(new
        {
            user = row,
            mfaPassed = u.MfaPassed,
            // the policy demands two-step sign-in of this person: the account page offers no switch-off
            mfaRequired = security.MfaRequired == "all" || (security.MfaRequired == "admins" && u.IsSystemAdmin),
            permissions = Perms.Codes(global),
            org = new { name = general.OrgName },
            app = new { name = AppInfo.Name, nameEn = AppInfo.NameEn, version = AppInfo.Version },
        });
    }

    private static async Task<IResult> ChangePassword(ChangePasswordRequest req, UserContext who, Db db, SettingsService settings,
        SessionStore sessions, AuditService audit, CancellationToken ct)
    {
        var u = who.Require();
        var row = await db.One<(string? Hash, string Source, DateTime? LockedUntil)>("select password_hash, source, locked_until from iam.users where id = @id", new { id = u.Id }, ct);
        if (row.Source != "local") throw ApiException.BadRequest("گذرواژهٔ حساب‌های دامنه در Active Directory تغییر می‌کند.");
        if (string.IsNullOrEmpty(req.Current)) throw ApiException.Validation(new Dictionary<string, string[]> { ["current"] = ["گذرواژهٔ فعلی را وارد کنید."] });
        if (string.IsNullOrEmpty(req.New)) throw ApiException.Validation(new Dictionary<string, string[]> { ["new"] = ["گذرواژهٔ جدید را وارد کنید."] });
        // a locked account checks no password, as sign-in and the two-step endpoints: the lock ends the account's sessions,
        // but an API token (not a session) would otherwise keep guessing through it and change the password while it lasts
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        // a wrong current password counts like a failed sign-in: whoever holds a stolen session cannot find the password
        if (!await PasswordHasher.VerifyAsync(req.Current, row.Hash, ct))
        {
            await FailedCheck(who, "bad_password", db, settings, sessions, audit, ct);
            throw ApiException.BadRequest("گذرواژهٔ فعلی درست نیست.", "bad_password");
        }
        var s = await settings.Get<SecuritySettings>(ct);
        var errors = PasswordPolicy.Check(req.New, s, u.Username);
        if (req.New == req.Current) errors.Add("گذرواژهٔ جدید باید با قبلی فرق داشته باشد.");
        if (errors.Count > 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["new"] = [.. errors] });
        var newHash = await PasswordHasher.HashAsync(req.New, ct);
        await db.Exec("update iam.users set password_hash = @h, password_changed_at = now(), must_change_password = false, failed_logins = 0, updated_at = now() where id = @id",
            new { id = u.Id, h = newHash }, ct);
        await sessions.RevokeAll(u.Id, u.SessionId, ct);
        sessions.Forget(u.Id);
        await audit.Write(who, "auth.password_changed", "user", u.Id.ToString(), ct: ct);
        return Results.Ok(new { ok = true });
    }

    private static ApiException AlreadyEnrolled() => ApiException.Conflict("ورود دومرحله‌ای از پیش فعال است؛ برای ورود، کد برنامهٔ احراز هویت را وارد کنید.", "mfa_enabled");

    /// <summary>
    /// A wrong password or code checked inside a session counts like a failed sign-in and is audited; at the lockout
    /// threshold the account locks and every session of it ends, so a stolen session cannot keep guessing.
    /// </summary>
    private static async Task FailedCheck(UserContext who, string reason, Db db, SettingsService settings, SessionStore sessions, AuditService audit, CancellationToken ct)
    {
        var u = who.Require();
        var locked = await CountFailure(db, await settings.Get<SecuritySettings>(ct), u.Id, ct);
        await audit.Write(who, "auth.check_failed", "user", u.Id.ToString(), new { reason, ip = who.Ip }, ct: ct);
        if (!locked) return;
        await audit.Write(who, "auth.locked", "user", u.Id.ToString(), new { username = u.Username, ip = who.Ip }, ct: ct);
        await sessions.RevokeAll(u.Id, ct: ct);
        throw Locked();
    }

    /// <summary>
    /// Proves again, inside a session, that the account's owner is at the keyboard — for an act bound to the person, as a
    /// signature on a kartable step: the current code of the authenticator app when they enrolled two-step sign-in (taken
    /// once, as at sign-in), else the password (a local account's here, a directory account's through the directory).
    /// Wrong answers count toward the lockout as every check inside a session does (<see cref="FailedCheck"/>); call it
    /// outside a business transaction, or the count would roll back with it. Returns how it was proved: "code" or "password".
    /// </summary>
    internal static async Task<string> Reauthenticate(UserContext who, string? password, string? code, IServiceProvider sp, CancellationToken ct)
    {
        var u = who.Require();
        var db = sp.GetRequiredService<Db>();
        var settings = sp.GetRequiredService<SettingsService>();
        var sessions = sp.GetRequiredService<SessionStore>();
        var audit = sp.GetRequiredService<AuditService>();
        var row = await db.One<(string? Hash, string Source, string? Secret, bool Enabled, DateTime? LockedUntil, string Username, string Status)>("""
            select password_hash, source, mfa_secret, mfa_enabled, locked_until, username::text, status from iam.users where id = @id and deleted_at is null
            """, new { id = u.Id }, ct);
        if (row.Username is null || row.Status != "active") throw ApiException.Forbidden("حساب کاربری شما فعال نیست.");
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        string method;
        if (row.Enabled && row.Secret is not null)
        {
            if (string.IsNullOrWhiteSpace(code)) throw ApiException.BadRequest("کد شش‌رقمی برنامهٔ احراز هویت را وارد کنید.", "code_required");
            if (!await AcceptCode(db, sp.GetRequiredService<SecretProtector>(), u.Id, row.Secret, code, ct))
            {
                await FailedCheck(who, "bad_mfa_code", db, settings, sessions, audit, ct);
                throw ApiException.BadRequest("کد درست نیست.", "bad_code");
            }
            method = "code";
        }
        else
        {
            if (string.IsNullOrEmpty(password)) throw ApiException.BadRequest("گذرواژهٔ حساب را وارد کنید.", "password_required");
            bool ok;
            if (row.Source == "local") ok = await PasswordHasher.VerifyAsync(password, row.Hash, ct);
            else if (sp.GetService<IDirectoryAuthenticator>() is { } dir && await dir.Enabled(ct)) ok = await dir.Authenticate(row.Username, password, ct) == u.Id;
            else throw ApiException.BadRequest("گذرواژهٔ این حساب در اینجا بررسی‌شدنی نیست؛ برای امضا، ورود دومرحله‌ای را فعال کنید.", "no_password");
            if (!ok)
            {
                await FailedCheck(who, "bad_password", db, settings, sessions, audit, ct);
                throw ApiException.BadRequest("گذرواژه درست نیست.", "bad_password");
            }
            method = "password";
        }
        await db.Exec("update iam.users set failed_logins = 0 where id = @id", new { id = u.Id }, ct);
        return method;
    }

    /// <summary>What <see cref="Reauthenticate"/> will ask a person for: "code", "password", or null when neither can be checked.</summary>
    internal static async Task<string?> ReauthenticateWith(Guid userId, IServiceProvider sp, CancellationToken ct)
    {
        var row = await sp.GetRequiredService<Db>().One<(bool Enabled, string? Secret, string Source)>(
            "select mfa_enabled, mfa_secret, source from iam.users where id = @userId", new { userId }, ct);
        if (row.Source is null) return null;
        if (row.Enabled && row.Secret is not null) return "code";
        if (row.Source == "local") return "password";
        return sp.GetService<IDirectoryAuthenticator>() is { } dir && await dir.Enabled(ct) ? "password" : null;
    }

    private static async Task<IResult> MfaSetup(UserContext who, Db db, SecretProtector protector, SettingsService settings, CancellationToken ct)
    {
        var u = who.Require();
        // an enrolled person's secret is never replaced (nor shown) by a session, finished or not
        if (await db.Scalar<bool>("select mfa_enabled from iam.users where id = @id", new { id = u.Id }, ct)) throw AlreadyEnrolled();
        var secret = Totp.NewSecret();
        await db.Exec("update iam.users set mfa_secret = @s, mfa_last_step = null where id = @id and not mfa_enabled", new { id = u.Id, s = protector.Protect(secret) }, ct);
        var org = (await settings.Get<GeneralSettings>(ct)).OrgNameEn ?? AppInfo.NameEn;
        return Results.Ok(new { secret, uri = Totp.ProvisioningUri(secret, u.Username, $"{AppInfo.NameEn} ({org})") });
    }

    /// <summary>Enrolment only (an enrolled person proves the code through /mfa/verify, whose wrong codes lock the account).</summary>
    private static async Task<IResult> MfaEnable(MfaCodeRequest req, UserContext who, Db db, SecretProtector protector, SessionStore sessions, SettingsService settings,
        AuditService audit, CancellationToken ct)
    {
        var u = who.Require();
        var row = await db.One<(string? Secret, bool Enabled, DateTime? LockedUntil)>("select mfa_secret, mfa_enabled, locked_until from iam.users where id = @id", new { id = u.Id }, ct);
        if (row.Enabled) throw AlreadyEnrolled();
        if (row.Secret is null) throw ApiException.BadRequest("ابتدا کد QR را دریافت کنید.");
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        if (!await AcceptCode(db, protector, u.Id, row.Secret, req.Code, ct))
        {
            await FailedCheck(who, "bad_mfa_code", db, settings, sessions, audit, ct);
            throw ApiException.BadRequest("کد درست نیست.", "bad_code");
        }
        await db.Exec("update iam.users set mfa_enabled = true, failed_logins = 0 where id = @id and not mfa_enabled", new { id = u.Id }, ct);
        await sessions.MarkMfaPassed(u.SessionId, ct);
        await audit.Write(who, "auth.mfa_enabled", "user", u.Id.ToString(), ct: ct);
        return Results.Ok(new { ok = true });
    }

    /// <summary>The code a session still owes (Windows sign-in of an enrolled person). Wrong codes count like wrong
    /// passwords, so the code cannot be guessed past the lockout threshold.</summary>
    private static async Task<IResult> MfaVerify(MfaCodeRequest req, UserContext who, Db db, SecretProtector protector, SessionStore sessions,
        SettingsService settings, AuditService audit, CancellationToken ct)
    {
        var u = who.Require();
        var row = await db.One<(string? Secret, DateTime? LockedUntil)>("select mfa_secret, locked_until from iam.users where id = @id and mfa_enabled", new { id = u.Id }, ct);
        if (row.Secret is null) throw ApiException.BadRequest("ورود دومرحله‌ای فعال نیست.");
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        if (!await AcceptCode(db, protector, u.Id, row.Secret, req.Code, ct))
        {
            var s = await settings.Get<SecuritySettings>(ct);
            if (await CountFailure(db, s, u.Id, ct)) await audit.Write(who, "auth.locked", "user", u.Id.ToString(), new { username = u.Username, ip = who.Ip }, ct: ct);
            await audit.Write(who, "auth.login_failed", "user", u.Id.ToString(), new { username = u.Username, reason = "bad_mfa_code", ip = who.Ip }, ct: ct);
            throw ApiException.BadRequest("کد درست نیست.", "bad_code");
        }
        await db.Exec("update iam.users set failed_logins = 0 where id = @id", new { id = u.Id }, ct);
        await sessions.MarkMfaPassed(u.SessionId, ct);
        return Results.Ok(new { ok = true });
    }

    /// <summary>
    /// Switching two-step sign-in off: only from a session that passed it, with a current code, and for a local account
    /// its password as well (a directory account has none here). Wrong answers count toward the lockout.
    /// </summary>
    private static async Task<IResult> MfaDisable(MfaDisableRequest req, UserContext who, Db db, SettingsService settings, SecretProtector protector,
        SessionStore sessions, AuditService audit, CancellationToken ct)
    {
        var u = who.Require();
        if (!u.MfaPassed) throw ApiException.Forbidden("ابتدا ورود دومرحله‌ای را کامل کنید.");
        var s = await settings.Get<SecuritySettings>(ct);
        if (s.MfaRequired == "all" || (s.MfaRequired == "admins" && u.IsSystemAdmin)) throw ApiException.BadRequest("سیاست امنیتی ورود دومرحله‌ای را الزامی کرده است.");
        var row = await db.One<(string? Hash, string Source, string? Secret, bool Enabled, DateTime? LockedUntil)>(
            "select password_hash, source, mfa_secret, mfa_enabled, locked_until from iam.users where id = @id", new { id = u.Id }, ct);
        if (!row.Enabled || row.Secret is null) throw ApiException.BadRequest("ورود دومرحله‌ای فعال نیست.");
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        if (row.Source == "local")
        {
            var password = req.Password ?? req.Current;
            if (string.IsNullOrEmpty(password)) throw ApiException.BadRequest("گذرواژهٔ حساب را وارد کنید.", "password_required");
            if (!await PasswordHasher.VerifyAsync(password, row.Hash, ct))
            {
                await FailedCheck(who, "bad_password", db, settings, sessions, audit, ct);
                throw ApiException.BadRequest("گذرواژه درست نیست.", "bad_password");
            }
        }
        if (string.IsNullOrWhiteSpace(req.Code)) throw ApiException.BadRequest("کد شش‌رقمی برنامهٔ احراز هویت را وارد کنید.", "code_required");
        if (!await AcceptCode(db, protector, u.Id, row.Secret, req.Code, ct))
        {
            await FailedCheck(who, "bad_mfa_code", db, settings, sessions, audit, ct);
            throw ApiException.BadRequest("کد درست نیست.", "bad_code");
        }
        await db.Exec("update iam.users set mfa_enabled = false, mfa_secret = null, mfa_last_step = null, failed_logins = 0 where id = @id", new { id = u.Id }, ct);
        await audit.Write(who, "auth.mfa_disabled", "user", u.Id.ToString(), ct: ct);
        return Results.Ok(new { ok = true });
    }

    /// <summary>Windows single sign-on: the browser authenticates with Kerberos/NTLM here once, then gets a normal session.</summary>
    private static async Task<IResult> Sso(HttpContext http, IServiceProvider sp, CancellationToken ct)
    {
        var (token, _) = await WindowsSignIn(http.User.Identity?.Name, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString(), sp, ct);
        http.Response.Cookies.Append(AppInfo.SessionCookie, token, CookieFor(http));
        return Results.Redirect("/");
    }

    /// <summary>
    /// The session a Windows identity gets, under the same rules as a password sign-in: the network allow list, the
    /// account lock, and two-step sign-in (an enrolled person still enters the code through /api/auth/mfa/verify; a
    /// policy without enrolment leaves only the setup endpoints open). Kerberos/NTLM replaces the password only.
    /// </summary>
    internal static async Task<(string Token, bool MfaPassed)> WindowsSignIn(string? windowsName, string? ip, string? userAgent, IServiceProvider sp, CancellationToken ct)
    {
        var dir = sp.GetService<IDirectoryAuthenticator>();
        if (windowsName is null || dir is null || !await dir.Enabled(ct)) throw ApiException.Unauthorized("ورود یکپارچهٔ ویندوز فعال نیست.");
        var s = await sp.GetRequiredService<SettingsService>().Get<SecuritySettings>(ct);
        if (!PasswordPolicy.IpAllowed(s, ip)) throw ApiException.Forbidden("ورود از این نشانی شبکه مجاز نیست.");
        var userId = await dir.ResolveWindowsUser(windowsName, ct) ?? throw ApiException.Forbidden("این حساب ویندوز در سامانه تعریف نشده است.");
        var u = await sp.GetRequiredService<Db>().One<LoginRow>(
            "select id, username::text as username, source, status, locked_until, mfa_enabled, is_system_admin, failed_logins from iam.users where id = @userId and deleted_at is null",
            new { userId }, ct);
        if (u is null || u.Status != "active") throw ApiException.Forbidden("این حساب ویندوز در سامانه فعال نیست.");
        if (u.LockedUntil > DateTime.UtcNow) throw Locked();
        var mustHaveMfa = s.MfaRequired == "all" || (s.MfaRequired == "admins" && u.IsSystemAdmin);
        var mfaPassed = !u.MfaEnabled && !mustHaveMfa;
        var token = await sp.GetRequiredService<SessionStore>().Create(u.Id, mfaPassed, ip, userAgent, ct);
        await sp.GetRequiredService<AuditService>().Write(new UserContext { Ip = ip, User = new SessionUser(u.Id, u.Username, u.Username, null, u.IsSystemAdmin, mfaPassed, false, "") },
            "auth.login", "user", u.Id.ToString(), new { method = "windows", name = windowsName, mfaPending = !mfaPassed }, ct: ct);
        return (token, mfaPassed);
    }

    private static async Task<IResult> Meta(Db db, SettingsService settings, RavalOptions options, IServiceProvider sp, CancellationToken ct)
    {
        var general = await settings.Get<GeneralSettings>(ct);
        var firstRun = !await db.Scalar<bool>("select exists(select 1 from iam.users where deleted_at is null)", ct: ct);
        var dir = sp.GetService<IDirectoryAuthenticator>();
        return Results.Ok(new
        {
            app = new { name = AppInfo.Name, nameEn = AppInfo.NameEn, tagline = AppInfo.Tagline, version = AppInfo.Version },
            org = new { name = general.OrgName, loginMessage = general.LoginMessage, logoBlobId = general.LogoBlobId },
            firstRun,
            directory = dir is not null && await dir.Enabled(ct),
            sso = dir is not null && options.Security.WindowsAuth && await dir.Enabled(ct) && await dir.SsoEnabled(ct),
        });
    }

    private static async Task<IResult> FirstAdmin(FirstAdminRequest req, Db db, RavalOptions options, SettingsService settings, AuditService audit,
        SessionStore sessions, HttpContext http, CancellationToken ct)
    {
        if (await db.Scalar<bool>("select exists(select 1 from iam.users where deleted_at is null)", ct: ct))
            throw ApiException.Conflict("راه‌اندازی نخست قبلاً انجام شده است.", "already_done");
        var expected = options.Security.SetupToken;
        var local = http.Connection.RemoteIpAddress is { } ip && System.Net.IPAddress.IsLoopback(ip);
        if (string.IsNullOrEmpty(expected) ? !local : !string.Equals(expected, req.Token, StringComparison.Ordinal))
            throw ApiException.Forbidden("کد راه‌اندازی درست نیست (در فایل setup-url.txt پوشهٔ داده‌ها).");
        var s = await settings.Get<SecuritySettings>(ct);
        var errors = PasswordPolicy.Check(req.Password, s, req.Username);
        if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.DisplayName)) errors.Add("نام کاربری و نام نمایشی لازم است.");
        if (errors.Count > 0 || req.Username is null || req.DisplayName is null || req.Password is null)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["password"] = [.. errors] });
        var id = Uuid7.New();
        var hash = await PasswordHasher.HashAsync(req.Password, ct);
        await db.Tx(async (c, tx) =>
        {
            // submissions arriving together: one at a time, and only the first finds the database without people
            await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtext('raval.setup.first_admin'))", null, ct));
            if (await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from iam.users where deleted_at is null)", null, ct)))
                throw ApiException.Conflict("راه‌اندازی نخست قبلاً انجام شده است.", "already_done");
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.users (id, username, display_name, password_hash, password_changed_at, is_system_admin, status)
                values (@id, @u, @d, @h, now(), true, 'active')
                """, new { id, u = req.Username.Trim(), d = req.DisplayName.Trim(), h = hash }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, granted_by, reason)
                values (gen_random_uuid(), @root, 'user', @id, @lvl, @id, 'first administrator')
                """, new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.SystemAdmin.Id }, ct));
        }, ct);
        if (!string.IsNullOrWhiteSpace(req.OrgName))
        {
            var g = await settings.Get<GeneralSettings>(ct);
            g.OrgName = req.OrgName.Trim();
            await settings.Set(g, id, ct);
        }
        if (!string.IsNullOrEmpty(options.Security.SetupToken))
        {
            options.Security.SetupToken = null;
            try { RavalConfig.Save(options); } catch { /* read-only config: token stays but first run is over */ }
        }
        try { File.Delete(Path.Combine(options.DataDir, "setup-url.txt")); } catch { /* best effort: setup removes it on its next run */ }
        await audit.Write(new UserContext { Ip = http.Connection.RemoteIpAddress?.ToString() }, "setup.first_admin", "user", id.ToString(), new { req.Username }, ct: ct);
        var token = await sessions.Create(id, true, http.Connection.RemoteIpAddress?.ToString(), http.Request.Headers.UserAgent.ToString(), ct);
        http.Response.Cookies.Append(AppInfo.SessionCookie, token, CookieFor(http));
        return Results.Ok(new { ok = true });
    }

    private sealed class LoginRow
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string? PasswordHash { get; set; }
        public string Source { get; set; } = "local";
        public string Status { get; set; } = "active";
        public DateTime? LockedUntil { get; set; }
        public bool MfaEnabled { get; set; }
        public string? MfaSecret { get; set; }
        public bool IsSystemAdmin { get; set; }
        public int FailedLogins { get; set; }
    }
}
