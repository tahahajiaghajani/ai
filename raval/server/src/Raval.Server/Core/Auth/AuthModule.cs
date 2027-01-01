using System.Diagnostics;
using Dapper;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Mvc;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <param name="MfaCode">A current code of the authenticator app, or one of the person's recovery codes.</param>
public sealed record LoginRequest(string? Username, string? Password, string? MfaCode);
public sealed record ChangePasswordRequest(string? Current, string? New);
/// <param name="Code">A current code of the authenticator app (or, where a second factor is proven, a recovery code).</param>
public sealed record MfaCodeRequest(string? Code);
/// <param name="Password">The account's password (local accounts); <paramref name="Current"/> is its older name.</param>
/// <param name="Code">A current code of the authenticator app, or one of the person's recovery codes.</param>
public sealed record MfaDisableRequest(string? Password, string? Current, string? Code);
/// <param name="Code">A current code of the new authenticator app.</param>
/// <param name="Proof">A current code of the old app, or one of the person's recovery codes.</param>
/// <param name="Password">The account's password (local accounts).</param>
public sealed record MfaReplaceRequest(string? Code, string? Proof, string? Password);
public sealed record FirstAdminRequest(string? Token, string? Username, string? DisplayName, string? Password, string? OrgName);

public sealed class AuthModule : IModule
{
    public int Order => 0;
    public string Name => "auth";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<NetworkPolicy>();
        services.AddSingleton<ProxyWatch>();
        services.AddHostedService(sp => sp.GetRequiredService<ProxyWatch>());
        services.AddSingleton<BreakGlassAnnouncer>();
        services.AddSingleton<SessionListener>();
        services.AddHostedService(sp => sp.GetRequiredService<SessionListener>());
        services.AddScoped<ISettingsSaveGuard, SecuritySettingsGuard>();
        services.AddJobHandler<PasswordExpiryJob>();
        services.AddDailyJob(PasswordExpiryJob.KindName, Lanes.System, _ => Task.FromResult<string?>("06:40"));
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/auth").WithTags("auth");

        g.MapPost("/login", Login).AllowAnonymous().RequireRateLimiting("login").WithMetadata(FromStrangers);
        g.MapPost("/logout", async (HttpContext http, UserContext who, SessionStore sessions) =>
        {
            // the session the cookie names ends wherever the sign-out comes from: from an address the network policy
            // refuses, the request signs nobody in, yet the cookie still opens the session where the policy lets it in
            if (who.User is { IsApiToken: false } u) await sessions.Revoke(u.SessionId);
            else if (http.Request.Cookies.TryGetValue(AppInfo.SessionCookie, out var cookie) && !string.IsNullOrEmpty(cookie))
                await sessions.Revoke(Tokens.Sha256(cookie));
            http.Response.Cookies.Delete(AppInfo.SessionCookie);
            return Results.Ok(new { ok = true });
        }).AllowAnonymous();
        g.MapGet("/me", Me).RequireAuthorization();
        g.MapPost("/change-password", ChangePassword).RequireAuthorization().RequireRateLimiting("login");
        g.MapPost("/mfa/setup", MfaSetup).RequireAuthorization();
        g.MapPost("/mfa/enable", MfaEnable).RequireAuthorization().RequireRateLimiting("login");
        g.MapPost("/mfa/verify", MfaVerify).RequireAuthorization().RequireRateLimiting("mfa");
        g.MapPost("/mfa/disable", MfaDisable).RequireAuthorization().RequireRateLimiting("login");
        g.MapGet("/mfa/recovery-codes", async (UserContext who, Db db, CancellationToken ct) =>
        {
            var (remaining, total, createdAt) = await RecoveryCodes.Status(db, who.Require().Id, ct);
            return Results.Ok(new { remaining, total, createdAt });
        }).RequireAuthorization();
        g.MapPost("/mfa/recovery-codes", NewRecoveryCodes).RequireAuthorization().RequireRateLimiting("login");
        g.MapPost("/mfa/replace/start", MfaReplaceStart).RequireAuthorization();
        g.MapPost("/mfa/replace", MfaReplace).RequireAuthorization().RequireRateLimiting("login");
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

        EmergencyAccess.Map(api);
        api.MapGet("/meta", Meta).AllowAnonymous();
        api.MapPost("/setup/first-admin", FirstAdmin).AllowAnonymous().RequireRateLimiting("login").WithMetadata(FromStrangers);
    }

    /// <summary>A name, a password and a code are all that is read from someone not yet signed in: never a body as large as
    /// the uploads may be.</summary>
    internal static readonly RequestSizeLimitAttribute FromStrangers = new(64 * 1024);

    /// <summary>No account's name is longer, a directory's included.</summary>
    private const int LongestName = 256;

    /// <summary>The session cookie of every sign-in (password, Windows, first run, demo mode).</summary>
    internal static CookieOptions CookieFor(HttpContext http) => new()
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
        var started = Stopwatch.GetTimestamp();
        var s = await settings.Get<SecuritySettings>(ct);
        var client = ClientAddress.Of(http);
        var ip = client.Address?.ToString();
        var username = (req.Username ?? "").Trim();
        if (username.Contains('\\')) username = username[(username.IndexOf('\\') + 1)..];
        // refused before anything of it is kept: a failed sign-in is audited with its name, and the audit log takes no deletion
        if (username.Length > LongestName) throw ApiException.BadRequest("نام کاربری بیش از اندازه بلند است.", "name_too_long");
        // what a refused try leaves behind is written although its sender has left (CountFailure)
        var always = CancellationToken.None;
        // the web edition's sign-in page is open to the Internet: of a network's tries only so many are listed one by one
        var web = sp.GetRequiredService<RavalOptions>().Web.Enabled;
        async Task<bool> Listed()
        {
            if (!web) return true;
            var tries = await SignInLock.FromHere(db, s, ip, always);
            if (tries == SignInLock.Listed) await audit.Write(who, "auth.login_flood", "network", ip, new { ip, tries, minutes = s.LockoutMinutes }, ct: always);
            return tries < SignInLock.Listed;
        }
        // a refused try is written down and answered as late as any other, also when the database takes no writes
        async Task Refused(Func<Task> note)
        {
            try { await note(); }
            finally { await RefusalPause(started, ct); }
        }
        // the network policy before any password is tried: from where the allow list or a rule naming the account does
        // not allow, neither a guess is checked nor a failure counted (an outsider cannot lock an administrator out)
        async Task<ApiException> NetworkRefused(Guid? uid, NetworkRefusal refusal)
        {
            await Refused(async () =>
            {
                if (await Listed()) await audit.Write(who, "auth.login_failed", "user", uid?.ToString(), new { username, reason = "network", rule = refusal.Rule?.Name, ip }, ct: always);
            });
            return NetworkNotAllowed();
        }
        // (the parameter is text: compared as citext, or «Admin», as a phone writes it, would be nobody's name)
        var u = username.Length == 0 ? null : await db.One<LoginRow>($"{LoginRow.Select} where username = @username::citext and deleted_at is null", new { username }, ct);
        // an emergency account signs in wherever the policy shuts everyone else out (EmergencyAccess): every sign-in of it
        // is alerted, and its session is short. From there it gets past the policy with its password only: anything else is
        // answered exactly as for any other name (the same refusal, in the same time) and counts nothing toward the lockout,
        // so an outsider can neither pick it out of all the names nor keep it locked; its guesses are audited and, once they
        // reach the lockout threshold, told to the security officers
        var emergency = u is { Emergency: true, Source: "local" };
        SignInLock.Try? tried = null;
        bool? right = null; // (null: no password was looked at so far)
        async Task<bool> Right(string? hash)
        {
            try { return (right = await PasswordHasher.VerifyAsync(req.Password!, hash ?? PasswordHasher.Nobody, ct)).Value; }
            catch when (tried is not null)
            {
                await SignInLock.Back(db, username, ip, tried);
                throw;
            }
        }
        async Task PastThePolicy(Guid? uid, NetworkRefusal refusal)
        {
            if (!emergency || string.IsNullOrEmpty(req.Password)) throw await NetworkRefused(uid, refusal);
            if (await Right(u!.PasswordHash)) return;
            await Refused(async () => await EmergencyAccess.GuessedFromOutside(sp, who, u.Id, u.Username, ip, refusal, s, await Listed(), always));
            throw NetworkNotAllowed();
        }
        if (!NetworkPolicy.ListAllows(s, client)) await PastThePolicy(null, new NetworkRefusal(null));
        if (username.Length == 0 || string.IsNullOrEmpty(req.Password)) throw ApiException.BadRequest("نام کاربری و گذرواژه را وارد کنید.");

        var network = sp.GetRequiredService<NetworkPolicy>();
        if (u is not null && right is null && await network.Refusal(s, u.Id, client, ct) is { } refused) await PastThePolicy(u.Id, refused);

        // the generic answer hides which part was wrong; once the password was accepted (the first step said so by asking
        // for the code) a wrong code is called one, so people do not retype a right password; and it takes as long for a name
        // without a password to look at (one nobody has, a disabled account). In the web edition wrong passwords lock the name
        // where they come from (SignInLock), a wrong code the account as everywhere
        async Task<IResult> Fail(string reason, Guid? uid, string message = "نام کاربری یا گذرواژه درست نیست.", bool passwordRight = false)
        {
            if (right is null && !passwordRight) await Right(null);
            var byNetwork = passwordRight ? null : tried;
            await Refused(async () =>
            {
                if (uid is { } id && (byNetwork?.Locks ?? await CountFailure(db, s, id)))
                {
                    await audit.Write(who, "auth.locked", "user", id.ToString(), new { username, ip }, ct: always);
                    // the break-glass account locked: someone is guessing it, and it is shut until the lock ends
                    if (emergency && byNetwork is not null) await EmergencyAccess.Guessed(sp, id, username, ip, s, always);
                    else if (emergency)
                        await EmergencyAccess.Alert(sp, new SecurityAlert($"حساب اضطراری «{username}» قفل شد",
                            $"پس از {PersianText.ToPersianDigits(s.LockoutThreshold.ToString())} تلاش ناموفق (آخرین از نشانی {ip ?? "کنسول سرور"}) حساب اضطراری «{username}» " +
                            $"برای {PersianText.ToPersianDigits(s.LockoutMinutes.ToString())} دقیقه قفل شد. اگر کسی از شما با آن کار نمی‌کرد، کسی گذرواژه‌اش را حدس می‌زند."), always);
                }
                if (await Listed()) await audit.Write(who, "auth.login_failed", "user", uid?.ToString(), new { username, reason, ip }, ct: always);
            });
            throw byNetwork is { Everywhere: true } ? SignInLock.Closed() : ApiException.Unauthorized(message);
        }

        if (web)
        {
            if (u?.LockedUntil > DateTime.UtcNow)
            {
                // (by wrong codes: answered as late as a name that is locked for all, which nobody need have)
                await RefusalPause(started, ct);
                throw SignInLock.Closed();
            }
            tried = await SignInLock.Take(db, s, username, ip, emergency, ct);
            if (!tried.Taken)
            {
                // (an emergency account is still looked at then, which takes its time)
                if (tried.Everywhere) await RefusalPause(started, ct);
                throw SignInLock.Closed();
            }
        }
        if (u is not null && u.LockedUntil > DateTime.UtcNow) throw Locked();
        if (u is not null && u.Status != "active") return await Fail("disabled", u.Id);

        Guid? userId = null;
        if (u is { Source: "local" })
        {
            if (!s.AllowLocalLogin && !u.IsSystemAdmin && !emergency) return await Fail("local_disabled", u.Id);
            if (right is null && !await Right(u.PasswordHash)) return await Fail("bad_password", u.Id);
            userId = u.Id;
        }
        else if (sp.GetService<IDirectoryAuthenticator>() is { } dir && await dir.Enabled(ct))
        {
            userId = await dir.Authenticate(username, req.Password, ct);
            right = userId is not null; // (looked at, by the directory: a wrong one is counted at once)
            if (userId is null) return await Fail("directory_rejected", u?.Id);
            u = await db.One<LoginRow>($"{LoginRow.Select} where id = @userId", new { userId }, ct);
            if (u is null || u.Status != "active") return await Fail("disabled", userId);
            // an account the directory just made, or whose groups and department it just brought: the rules that name it now
            if (await network.Refusal(s, u.Id, client, ct) is { } now) throw await NetworkRefused(u.Id, now);
        }
        else return await Fail("unknown_user", u?.Id);
        if (tried is not null)
        {
            // (from here on the sign-in is finished though its sender may have left: half done it would give the network its tries
            // back and leave neither a session nor a line in the audit log, and whoever hangs up after each guess would see by the
            // next one's answer, and nobody else, that a right one was among them)
            ct = always;
            await SignInLock.Passed(db, username, ip, tried);
        }

        // multi-factor: required when enrolled; when the policy demands it and the person is not enrolled,
        // the session is created with mfa_passed = false and only the MFA setup endpoints answer
        var mustHaveMfa = await MfaPolicy.Demands(s, sp.GetRequiredService<AccessService>(), u!.Id, ct);
        var mfaPassed = !u!.MfaEnabled && !mustHaveMfa;
        SecondFactor? proof = null;
        if (u.MfaEnabled)
        {
            if (string.IsNullOrWhiteSpace(req.MfaCode)) return Results.Ok(new { status = "mfa_code_required" });
            proof = await ProveSecondFactor(db, sp.GetRequiredService<SecretProtector>(), u.Id, u.MfaSecret!, req.MfaCode, ip, ct);
            if (proof is null) return await Fail(WrongCodeReason(req.MfaCode), u.Id, "کد ورود دومرحله‌ای درست نیست.", passwordRight: true);
            mfaPassed = true;
        }
        // the policy's password age (local accounts; Active Directory keeps its own): an older password must be changed
        // before anything else, as after an administrator's reset (coalesce: accounts that never recorded the change). A
        // sealed emergency password is never typed until the day it is needed: it does not age
        if (s.PasswordMaxAgeDays > 0 && u.Source == "local" && !emergency && await db.Exec("""
                update iam.users set must_change_password = true
                where id = @id and not must_change_password and coalesce(password_changed_at, created_at) < now() - make_interval(days => @days)
                """, new { id = u.Id, days = s.PasswordMaxAgeDays }, ct) == 1)
            await audit.Write(new UserContext { Ip = ip, User = new SessionUser(u.Id, u.Username, u.Username, null, u.IsSystemAdmin, mfaPassed, true, "") },
                "auth.password_expired", "user", u.Id.ToString(), new { maxAgeDays = s.PasswordMaxAgeDays }, ct: ct);
        var token = await sessions.Create(userId!.Value, mfaPassed, ip, http.Request.Headers.UserAgent.ToString(), ct, mfaVerified: u.MfaEnabled);
        http.Response.Cookies.Append(AppInfo.SessionCookie, token, CookieFor(http));
        var signedIn = new UserContext { Ip = ip, Client = client, UserAgent = http.Request.Headers.UserAgent.ToString(),
            User = new SessionUser(u.Id, u.Username, u.Username, null, u.IsSystemAdmin, true, false, "", Emergency: emergency) };
        await audit.Write(signedIn, "auth.login", "user", u.Id.ToString(), new { method = u.Source }, ct: ct);
        if (emergency) await EmergencyAccess.SignedIn(sp, signedIn, ct);
        if (proof is { Recovery: true }) await RecoveryCodeUsed(sp, signedIn, u.Id, proof.Remaining, "login", ct);
        return Results.Ok(new { status = mfaPassed ? "ok" : "mfa_setup_required", recoveryCodesLeft = proof?.Left });
    }

    internal static ApiException Locked() => new(423, "locked", "حساب به دلیل تلاش‌های ناموفق موقتاً قفل شده است؛ کمی بعد دوباره تلاش کنید.");

    internal static ApiException NetworkNotAllowed() => new(403, "network_not_allowed", "ورود از این نشانی شبکه مجاز نیست.");

    /// <summary>A refused sign-in is answered a random 300–800 ms after it arrived, whatever was looked at before (a password, the
    /// directory, an emergency account's password from outside): the time of the answer tells no name from another.</summary>
    internal static async Task RefusalPause(long started, CancellationToken ct)
    {
        var wait = TimeSpan.FromMilliseconds(Random.Shared.Next(300, 800)) - Stopwatch.GetElapsedTime(started);
        if (wait > TimeSpan.Zero) await Task.Delay(wait, ct);
    }

    /// <summary>
    /// Checks a two-step code and takes its time step, once: a code that was already used (or an older one of the
    /// window) is refused, whichever client sends it again (RFC 6238 §5.2). Atomic across parallel requests.
    /// </summary>
    private static async Task<bool> AcceptCode(Db db, SecretProtector protector, Guid userId, string storedSecret, string? code, CancellationToken ct) =>
        Totp.MatchStep(protector.Unprotect(storedSecret), code, DateTime.UtcNow) is { } step
        && await db.Exec("update iam.users set mfa_last_step = @step where id = @userId and (mfa_last_step is null or mfa_last_step < @step)",
            new { userId, step }, ct) == 1;

    /// <summary>What proved the second factor: a code of the authenticator app, or a recovery code (and how many are left).</summary>
    private sealed record SecondFactor(bool Recovery, int Remaining)
    {
        public string Kind => Recovery ? "recovery_code" : "app_code";
        /// <summary>Recovery codes left after this one (null: the app's code was used).</summary>
        public int? Left => Recovery ? Remaining : null;
    }

    /// <summary>
    /// The second factor: a current code of the authenticator app (each time step once, <see cref="AcceptCode"/>) or one
    /// of the person's unused recovery codes, which this uses up (<see cref="RecoveryCodes"/>). Null when it is neither.
    /// </summary>
    private static async Task<SecondFactor?> ProveSecondFactor(Db db, SecretProtector protector, Guid userId, string storedSecret, string? code, string? ip, CancellationToken ct)
    {
        if (RecoveryCodes.Normalize(code) is { } recovery)
            return await RecoveryCodes.Use(db, userId, recovery, ip, ct) is { } left ? new SecondFactor(true, left) : null;
        return await AcceptCode(db, protector, userId, storedSecret, code, ct) ? new SecondFactor(false, 0) : null;
    }

    private static string WrongCodeReason(string? code) => RecoveryCodes.Normalize(code) is null ? "bad_mfa_code" : "bad_recovery_code";

    /// <summary>The person hears, in the app and by email («security.two_step», mandatory), of what was done with their
    /// second factor: a recovery code or a new app they did not use does not pass unseen.</summary>
    private static async Task TellOwner(IServiceProvider sp, Guid userId, string title, string body, CancellationToken ct) =>
        await sp.GetRequiredService<Notifier>().Send(new NotificationInput(userId, RecoveryCodes.NoticeKind, title, body, "/me"), ct);

    private static async Task RecoveryCodeUsed(IServiceProvider sp, UserContext who, Guid userId, int remaining, string step, CancellationToken ct)
    {
        await sp.GetRequiredService<AuditService>().Write(who, "auth.mfa_recovery_code_used", "user", userId.ToString(), new { step, remaining, ip = who.Ip }, ct: ct);
        await TellOwner(sp, userId, "یک کد بازیابی حساب شما به کار رفت",
            $"برای ورود دومرحله‌ای حساب شما از نشانی {who.Ip ?? "نامعلوم"} یک کد بازیابی به کار رفت؛ " +
            (remaining > 0 ? $"{PersianText.ToPersianDigits(remaining.ToString())} کد دیگر مانده است. " : "دیگر کدی نمانده است. ") +
            "اگر این کار شما نبود، بی‌درنگ به واحد امنیت خبر دهید؛ اگر بود، در «حساب من» برنامهٔ احراز هویت را جایگزین کنید و کدهای تازه بسازید.", ct);
    }

    /// <summary>The person's own session, past two-step sign-in: their second factor is managed nowhere else (not with an
    /// API token, nor from a session that still owes the code).</summary>
    private static SessionUser OwnFinishedSession(UserContext who)
    {
        var u = who.Require();
        if (u.IsApiToken) throw ApiException.Forbidden("این کار فقط در نشست خود شخص انجام می‌شود.");
        if (!u.MfaPassed) throw ApiException.Forbidden("ابتدا ورود دومرحله‌ای را کامل کنید.");
        return u;
    }

    /// <summary>
    /// Counts a failed sign-in step (password or two-step code). At the threshold the account locks for the policy's
    /// minutes and the count starts over, so once the lock ends one typo does not lock it again. True when it locked.
    /// (Like all that a refused try leaves behind it takes no token of the request's: whoever hangs up once their guess was
    /// looked at, before they are told, is counted all the same.)
    /// </summary>
    private static async Task<bool> CountFailure(Db db, SecuritySettings s, Guid id)
    {
        var n = await db.Scalar<int>("update iam.users set failed_logins = failed_logins + 1 where id = @id returning failed_logins", new { id });
        if (s.LockoutThreshold <= 0 || n < s.LockoutThreshold) return false;
        await db.Exec("update iam.users set locked_until = now() + make_interval(mins => @m), failed_logins = 0 where id = @id", new { id, m = s.LockoutMinutes });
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
        // within the policy's warning days: when the password of a local account expires (the account page says so)
        DateTime? passwordExpiresAt = null;
        if (security.PasswordMaxAgeDays > 0 && security.PasswordExpiryWarningDays > 0
            && await db.Scalar<DateTime?>("""
                select coalesce(password_changed_at, created_at) from iam.users
                where id = @id and source = 'local' and not is_service and not emergency and password_hash is not null
                """, new { id = u.Id }, ct) is { } setAt
            && PasswordPolicy.ExpiresAt(security, setAt) is { } expires && expires <= DateTime.UtcNow.AddDays(security.PasswordExpiryWarningDays))
            passwordExpiresAt = expires;
        return Results.Ok(new
        {
            user = row,
            mfaPassed = u.MfaPassed,
            // the policy demands two-step sign-in of this person: the account page offers no switch-off
            mfaRequired = await MfaPolicy.Demands(security, access, u.Id, ct),
            passwordExpiresAt,
            permissions = Perms.Codes(global),
            org = new { name = general.OrgName },
            app = new { name = AppInfo.Name, nameEn = AppInfo.NameEn, version = AppInfo.Version },
        });
    }

    private static async Task<IResult> ChangePassword(ChangePasswordRequest req, UserContext who, Db db, SettingsService settings,
        SessionStore sessions, AuditService audit, CancellationToken ct)
    {
        var u = who.Require();
        var row = await db.One<(string? Hash, string Source, DateTime? LockedUntil, bool MustChange, DateTime? ChangedAt)>(
            "select password_hash, source, locked_until, must_change_password, password_changed_at from iam.users where id = @id", new { id = u.Id }, ct);
        if (row.Source != "local") throw ApiException.BadRequest("گذرواژهٔ حساب‌های دامنه در Active Directory تغییر می‌کند.");
        if (string.IsNullOrEmpty(req.Current)) throw ApiException.Validation(new Dictionary<string, string[]> { ["current"] = ["گذرواژهٔ فعلی را وارد کنید."] });
        if (string.IsNullOrEmpty(req.New)) throw ApiException.Validation(new Dictionary<string, string[]> { ["new"] = ["گذرواژهٔ جدید را وارد کنید."] });
        // a locked account checks no password, as sign-in and the two-step endpoints: the lock ends the account's sessions,
        // but an API token (not a session) would otherwise keep guessing through it and change the password while it lasts
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        var s = await settings.Get<SecuritySettings>(ct);
        // the minimum age keeps the history from being cycled through in one sitting; a password that must be changed
        // (a reset, an expired one) is never held back
        if (s.PasswordMinAgeDays > 0 && !row.MustChange && row.ChangedAt is { } changed && changed.AddDays(s.PasswordMinAgeDays) > DateTime.UtcNow)
            throw ApiException.BadRequest($"گذرواژه را تا {Jalali.Format(changed.AddDays(s.PasswordMinAgeDays), true, true)} نمی‌توان دوباره تغییر داد " +
                                          $"(کمترین عمر گذرواژه {PersianText.ToPersianDigits(s.PasswordMinAgeDays.ToString())} روز است).", "password_min_age");
        // a wrong current password counts like a failed sign-in: whoever holds a stolen session cannot find the password
        if (!await PasswordHasher.VerifyAsync(req.Current, row.Hash, ct))
        {
            await FailedCheck(who, "bad_password", db, settings, sessions, audit);
            throw ApiException.BadRequest("گذرواژهٔ فعلی درست نیست.", "bad_password");
        }
        var errors = PasswordPolicy.Check(req.New, s, u.Username);
        if (req.New == req.Current) errors.Add(PasswordHistory.Message(0));
        else if (errors.Count == 0 && await PasswordHistory.Reused(db, u.Id, req.New, s.PasswordHistoryCount, ct))
            errors.Add(PasswordHistory.Message(s.PasswordHistoryCount));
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
    private static async Task FailedCheck(UserContext who, string reason, Db db, SettingsService settings, SessionStore sessions, AuditService audit)
    {
        var u = who.Require();
        var locked = await CountFailure(db, await settings.Get<SecuritySettings>(), u.Id);
        await audit.Write(who, "auth.check_failed", "user", u.Id.ToString(), new { reason, ip = who.Ip });
        if (!locked) return;
        await audit.Write(who, "auth.locked", "user", u.Id.ToString(), new { username = u.Username, ip = who.Ip });
        await sessions.RevokeAll(u.Id);
        throw Locked();
    }

    /// <summary>
    /// Proves again, inside a session, that the account's owner is at the keyboard — for an act bound to the person, as a
    /// signature on a kartable step: their second factor when they enrolled two-step sign-in, as at sign-in (the current
    /// code of the authenticator app, taken once, or one of their recovery codes, used up and the person told of it), else
    /// the password (a local account's here, a directory account's through the directory). Never with an API token: it is
    /// not the person at the keyboard, and its wrong answers would lock them out. Wrong answers count toward the lockout as
    /// every check inside a session does (<see cref="FailedCheck"/>); call it outside a business transaction, or the count
    /// would roll back with it. Returns how it was proved: "code", "recovery_code" or "password".
    /// </summary>
    internal static async Task<string> Reauthenticate(UserContext who, string? password, string? code, IServiceProvider sp, CancellationToken ct)
    {
        var u = who.Require();
        if (u.IsApiToken) throw new ApiException(403, "session_required", "امضا فقط در نشست خود شخص انجام می‌شود؛ توکن API امضا نمی‌کند.");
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
            if (string.IsNullOrWhiteSpace(code)) throw ApiException.BadRequest("کد شش‌رقمی برنامهٔ احراز هویت یا یک کد بازیابی را وارد کنید.", "code_required");
            var proof = await ProveSecondFactor(db, sp.GetRequiredService<SecretProtector>(), u.Id, row.Secret, code, who.Ip, ct);
            if (proof is null)
            {
                await FailedCheck(who, WrongCodeReason(code), db, settings, sessions, audit);
                throw ApiException.BadRequest("کد درست نیست.", "bad_code");
            }
            if (proof.Recovery) await RecoveryCodeUsed(sp, who, u.Id, proof.Remaining, "sign", ct);
            method = proof.Recovery ? "recovery_code" : "code";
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
                await FailedCheck(who, "bad_password", db, settings, sessions, audit);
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

    /// <summary>Enrolment only (an enrolled person proves the code through /mfa/verify, whose wrong codes lock the account).
    /// It makes the person's first recovery codes, which the answer carries to be shown once.</summary>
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
            await FailedCheck(who, "bad_mfa_code", db, settings, sessions, audit);
            throw ApiException.BadRequest("کد درست نیست.", "bad_code");
        }
        string[] recoveryCodes = [];
        await db.Tx(async (c, tx) =>
        {
            if (await c.ExecuteAsync(tx.Cmd("update iam.users set mfa_enabled = true, failed_logins = 0 where id = @id and not mfa_enabled", new { id = u.Id }, ct)) == 1)
                recoveryCodes = await RecoveryCodes.Replace(c, tx, u.Id, ct);
        }, ct);
        await sessions.MarkMfaPassed(u.SessionId, ct);
        await audit.Write(who, "auth.mfa_enabled", "user", u.Id.ToString(), new { recoveryCodes = recoveryCodes.Length }, ct: ct);
        return Results.Ok(new { ok = true, recoveryCodes });
    }

    /// <summary>The code a session still owes (Windows sign-in of an enrolled person): a code of the app or a recovery code.
    /// Wrong codes count like wrong passwords, so the code cannot be guessed past the lockout threshold.</summary>
    private static async Task<IResult> MfaVerify(MfaCodeRequest req, UserContext who, Db db, SecretProtector protector, SessionStore sessions,
        SettingsService settings, AuditService audit, IServiceProvider sp, CancellationToken ct)
    {
        var u = who.Require();
        var row = await db.One<(string? Secret, DateTime? LockedUntil)>("select mfa_secret, locked_until from iam.users where id = @id and mfa_enabled", new { id = u.Id }, ct);
        if (row.Secret is null) throw ApiException.BadRequest("ورود دومرحله‌ای فعال نیست.");
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        var proof = await ProveSecondFactor(db, protector, u.Id, row.Secret, req.Code, who.Ip, ct);
        if (proof is null)
        {
            var s = await settings.Get<SecuritySettings>();
            if (await CountFailure(db, s, u.Id)) await audit.Write(who, "auth.locked", "user", u.Id.ToString(), new { username = u.Username, ip = who.Ip });
            await audit.Write(who, "auth.login_failed", "user", u.Id.ToString(), new { username = u.Username, reason = WrongCodeReason(req.Code), ip = who.Ip });
            throw ApiException.BadRequest("کد درست نیست.", "bad_code");
        }
        await db.Exec("update iam.users set failed_logins = 0 where id = @id", new { id = u.Id }, ct);
        await sessions.MarkMfaPassed(u.SessionId, ct);
        if (proof.Recovery) await RecoveryCodeUsed(sp, who, u.Id, proof.Remaining, "verify", ct);
        return Results.Ok(new { ok = true, recoveryCodesLeft = proof.Left });
    }

    /// <summary>
    /// A new set of recovery codes in place of the old one, shown once: from the person's own session past two-step
    /// sign-in, with a current code of the app or one of the old recovery codes. Wrong codes count toward the lockout.
    /// </summary>
    private static async Task<IResult> NewRecoveryCodes(MfaCodeRequest req, UserContext who, Db db, SecretProtector protector, SessionStore sessions,
        SettingsService settings, AuditService audit, IServiceProvider sp, CancellationToken ct)
    {
        var u = OwnFinishedSession(who);
        var row = await db.One<(string? Secret, DateTime? LockedUntil)>("select mfa_secret, locked_until from iam.users where id = @id and mfa_enabled", new { id = u.Id }, ct);
        if (row.Secret is null) throw ApiException.BadRequest("ورود دومرحله‌ای فعال نیست.", "mfa_not_enabled");
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        if (string.IsNullOrWhiteSpace(req.Code)) throw ApiException.BadRequest("کد شش‌رقمی برنامهٔ احراز هویت یا یک کد بازیابی را وارد کنید.", "code_required");
        var proof = await ProveSecondFactor(db, protector, u.Id, row.Secret, req.Code, who.Ip, ct);
        if (proof is null)
        {
            await FailedCheck(who, WrongCodeReason(req.Code), db, settings, sessions, audit);
            throw ApiException.BadRequest("کد درست نیست.", "bad_code");
        }
        string[] codes = [];
        await db.Tx(async (c, tx) => codes = await RecoveryCodes.Replace(c, tx, u.Id, ct), ct);
        await audit.Write(who, "auth.mfa_recovery_codes_created", "user", u.Id.ToString(), new { count = codes.Length, proof = proof.Kind }, ct: ct);
        await TellOwner(sp, u.Id, "کدهای بازیابی تازه برای حساب شما ساخته شد",
            "کدهای بازیابی پیشین ورود دومرحله‌ای حساب شما دیگر کار نمی‌کنند. اگر این کار شما نبود، بی‌درنگ به واحد امنیت خبر دهید.", ct);
        return Results.Ok(new { codes });
    }

    /// <summary>A new authenticator app for an enrolled person (a lost or changed phone): its secret waits beside the
    /// current one, which keeps working, until <see cref="MfaReplace"/> proves both.</summary>
    private static async Task<IResult> MfaReplaceStart(UserContext who, Db db, SecretProtector protector, SettingsService settings, CancellationToken ct)
    {
        var u = OwnFinishedSession(who);
        var secret = Totp.NewSecret();
        if (await db.Exec("update iam.users set mfa_pending_secret = @s where id = @id and mfa_enabled", new { id = u.Id, s = protector.Protect(secret) }, ct) == 0)
            throw ApiException.BadRequest("ورود دومرحله‌ای فعال نیست.", "mfa_not_enabled");
        var org = (await settings.Get<GeneralSettings>(ct)).OrgNameEn ?? AppInfo.NameEn;
        return Results.Ok(new { secret, uri = Totp.ProvisioningUri(secret, u.Username, $"{AppInfo.NameEn} ({org})") });
    }

    /// <summary>
    /// Replaces the authenticator app: from the person's own session past two-step sign-in, with a code of the new app,
    /// a code of the old app or one recovery code, and for a local account the password, as switching it off asks — a
    /// stolen session cannot bind an app of its own. The person's other sessions end. Wrong answers count toward the
    /// lockout; a wrong code of the new app uses up no recovery code.
    /// </summary>
    private static async Task<IResult> MfaReplace(MfaReplaceRequest req, UserContext who, Db db, SecretProtector protector, SessionStore sessions,
        SettingsService settings, AuditService audit, IServiceProvider sp, CancellationToken ct)
    {
        var u = OwnFinishedSession(who);
        var row = await db.One<(string? Hash, string Source, string? Secret, string? Pending, bool Enabled, DateTime? LockedUntil)>(
            "select password_hash, source, mfa_secret, mfa_pending_secret, mfa_enabled, locked_until from iam.users where id = @id", new { id = u.Id }, ct);
        if (!row.Enabled || row.Secret is null) throw ApiException.BadRequest("ورود دومرحله‌ای فعال نیست.", "mfa_not_enabled");
        if (row.Pending is null) throw ApiException.BadRequest("ابتدا کد QR برنامهٔ تازه را دریافت کنید.", "replace_not_started");
        if (row.LockedUntil > DateTime.UtcNow) throw Locked();
        if (row.Source == "local")
        {
            if (string.IsNullOrEmpty(req.Password)) throw ApiException.BadRequest("گذرواژهٔ حساب را وارد کنید.", "password_required");
            if (!await PasswordHasher.VerifyAsync(req.Password, row.Hash, ct))
            {
                await FailedCheck(who, "bad_password", db, settings, sessions, audit);
                throw ApiException.BadRequest("گذرواژه درست نیست.", "bad_password");
            }
        }
        if (string.IsNullOrWhiteSpace(req.Code)) throw ApiException.BadRequest("کد شش‌رقمی برنامهٔ تازه را وارد کنید.", "code_required");
        if (string.IsNullOrWhiteSpace(req.Proof)) throw ApiException.BadRequest("کد برنامهٔ پیشین یا یک کد بازیابی را وارد کنید.", "proof_required");
        if (Totp.MatchStep(protector.Unprotect(row.Pending), req.Code, DateTime.UtcNow) is not { } step)
        {
            await FailedCheck(who, "bad_new_mfa_code", db, settings, sessions, audit);
            throw ApiException.BadRequest("کد برنامهٔ تازه درست نیست.", "bad_code");
        }
        var proof = await ProveSecondFactor(db, protector, u.Id, row.Secret, req.Proof, who.Ip, ct);
        if (proof is null)
        {
            await FailedCheck(who, WrongCodeReason(req.Proof), db, settings, sessions, audit);
            throw ApiException.BadRequest("کد برنامهٔ پیشین یا کد بازیابی درست نیست.", "bad_proof");
        }
        // the new app's code just used is not accepted again
        if (await db.Exec("""
                update iam.users set mfa_secret = mfa_pending_secret, mfa_pending_secret = null, mfa_last_step = @step, failed_logins = 0
                where id = @id and mfa_enabled and mfa_pending_secret = @pending
                """, new { id = u.Id, step, pending = row.Pending }, ct) == 0)
            throw ApiException.Conflict("برنامهٔ تازه در این میان عوض شد؛ دوباره کد QR را دریافت کنید.", "replace_changed");
        await sessions.RevokeAll(u.Id, u.SessionId, ct);
        await audit.Write(who, "auth.mfa_replaced", "user", u.Id.ToString(), new { proof = proof.Kind, recoveryCodesLeft = proof.Left }, ct: ct);
        await TellOwner(sp, u.Id, "برنامهٔ احراز هویت حساب شما عوض شد",
            $"از نشانی {who.Ip ?? "نامعلوم"} برنامهٔ احراز هویت تازه‌ای برای ورود دومرحله‌ای حساب شما ثبت شد و برنامهٔ پیشین دیگر کار نمی‌کند؛ " +
            "نشست‌های دیگر حساب پایان یافت. اگر این کار شما نبود، بی‌درنگ به واحد امنیت خبر دهید.", ct);
        return Results.Ok(new { ok = true });
    }

    /// <summary>
    /// Switching two-step sign-in off: only from a session that passed it, with a current code or a recovery code, and
    /// for a local account its password as well (a directory account has none here). Wrong answers count toward the
    /// lockout. The recovery codes go with it (0523's trigger).
    /// </summary>
    private static async Task<IResult> MfaDisable(MfaDisableRequest req, UserContext who, Db db, SettingsService settings, SecretProtector protector,
        SessionStore sessions, AuditService audit, AccessService access, CancellationToken ct)
    {
        var u = who.Require();
        if (!u.MfaPassed) throw ApiException.Forbidden("ابتدا ورود دومرحله‌ای را کامل کنید.");
        var s = await settings.Get<SecuritySettings>(ct);
        if (await MfaPolicy.Demands(s, access, u.Id, ct)) throw ApiException.BadRequest("سیاست امنیتی ورود دومرحله‌ای را الزامی کرده است.", "mfa_required_by_policy");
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
                await FailedCheck(who, "bad_password", db, settings, sessions, audit);
                throw ApiException.BadRequest("گذرواژه درست نیست.", "bad_password");
            }
        }
        if (string.IsNullOrWhiteSpace(req.Code)) throw ApiException.BadRequest("کد شش‌رقمی برنامهٔ احراز هویت یا یک کد بازیابی را وارد کنید.", "code_required");
        var proof = await ProveSecondFactor(db, protector, u.Id, row.Secret, req.Code, who.Ip, ct);
        if (proof is null)
        {
            await FailedCheck(who, WrongCodeReason(req.Code), db, settings, sessions, audit);
            throw ApiException.BadRequest("کد درست نیست.", "bad_code");
        }
        await db.Exec("update iam.users set mfa_enabled = false, mfa_secret = null, mfa_last_step = null, failed_logins = 0 where id = @id", new { id = u.Id }, ct);
        await audit.Write(who, "auth.mfa_disabled", "user", u.Id.ToString(), new { proof = proof.Kind }, ct: ct);
        return Results.Ok(new { ok = true });
    }

    /// <summary>Windows single sign-on: the browser authenticates with Kerberos/NTLM here once, then gets a normal session.</summary>
    private static async Task<IResult> Sso(HttpContext http, IServiceProvider sp, CancellationToken ct)
    {
        var (token, _) = await WindowsSignIn(http.User.Identity?.Name, ClientAddress.Of(http), http.Request.Headers.UserAgent.ToString(), sp, ct);
        http.Response.Cookies.Append(AppInfo.SessionCookie, token, CookieFor(http));
        return Results.Redirect("/");
    }

    /// <summary>
    /// The session a Windows identity gets, under the same rules as a password sign-in: the network policy (the allow list
    /// and the rules that name the account), the account lock, and two-step sign-in (an enrolled person still enters the
    /// code through /api/auth/mfa/verify; a policy without enrolment leaves only the setup endpoints open). Kerberos/NTLM
    /// replaces the password only.
    /// </summary>
    internal static async Task<(string Token, bool MfaPassed)> WindowsSignIn(string? windowsName, ClientAddress client, string? userAgent, IServiceProvider sp, CancellationToken ct)
    {
        var dir = sp.GetService<IDirectoryAuthenticator>();
        if (windowsName is null || dir is null || !await dir.Enabled(ct)) throw ApiException.Unauthorized("ورود یکپارچهٔ ویندوز فعال نیست.");
        var s = await sp.GetRequiredService<SettingsService>().Get<SecuritySettings>(ct);
        var ip = client.Address?.ToString();
        async Task<ApiException> NetworkRefused(Guid? uid, string username, NetworkRefusal refusal)
        {
            await sp.GetRequiredService<AuditService>().Write(new UserContext { Ip = ip }, "auth.login_failed", "user", uid?.ToString(),
                new { username, reason = "network", rule = refusal.Rule?.Name, ip, method = "windows" }, ct: ct);
            return new ApiException(403, "network_not_allowed", "ورود از این نشانی شبکه مجاز نیست.");
        }
        if (!NetworkPolicy.ListAllows(s, client)) throw await NetworkRefused(null, windowsName, new NetworkRefusal(null));
        var userId = await dir.ResolveWindowsUser(windowsName, ct) ?? throw ApiException.Forbidden("این حساب ویندوز در سامانه تعریف نشده است.");
        var u = await sp.GetRequiredService<Db>().One<LoginRow>(
            "select id, username::text as username, source, status, locked_until, mfa_enabled, is_system_admin, failed_logins from iam.users where id = @userId and deleted_at is null",
            new { userId }, ct);
        if (u is null || u.Status != "active") throw ApiException.Forbidden("این حساب ویندوز در سامانه فعال نیست.");
        if (await sp.GetRequiredService<NetworkPolicy>().Refusal(s, u.Id, client, ct) is { } refused) throw await NetworkRefused(u.Id, u.Username, refused);
        if (u.LockedUntil > DateTime.UtcNow) throw Locked();
        var mustHaveMfa = await MfaPolicy.Demands(s, sp.GetRequiredService<AccessService>(), u.Id, ct);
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
            // the web edition has no machine to administer, no hub, and takes large uploads in parts (docs/spec/WEB.md)
            edition = options.Web.Enabled ? "web" : "server",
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
        // the server's own console: a loopback connection no proxy forwarded (behind a reverse proxy on this machine every
        // request is a loopback one, which would open the first run to anyone the proxy serves)
        var local = ClientAddress.Of(http) is { Console: true, Address: not null };
        if (string.IsNullOrEmpty(expected) ? !local : !Tokens.Same(expected, options.Web.Enabled ? req.Token?.Trim() : req.Token))
            throw ApiException.Forbidden(!options.Web.Enabled ? "کد راه‌اندازی درست نیست (در فایل setup-url.txt پوشهٔ داده‌ها)."
                : string.IsNullOrEmpty(expected) ? "متغیر SETUP_TOKEN در Vercel گذاشته نشده است (دست‌کم ۱۲ نویسه)؛ آن را بگذارید و دوباره منتشر کنید (Redeploy)."
                : "کد راه‌اندازی درست نیست: همان مقداری را بنویسید که در Vercel برای SETUP_TOKEN گذاشته‌اید.");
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
        // the web edition is not told its own address by anything: it is the one its owner opened it by, and who sends this is
        // the owner (they had the project's code). Emails and the QR of prints lead there; the general settings' page changes it
        var site = options.Web.Enabled && http.Request.Host.HasValue ? $"{http.Request.Scheme}://{http.Request.Host}" : null;
        // on a copy: the instance Get hands out is the one every request shares
        if (!string.IsNullOrWhiteSpace(req.OrgName) || site is not null)
            await settings.Update<GeneralSettings>(g =>
            {
                if (!string.IsNullOrWhiteSpace(req.OrgName)) g.OrgName = req.OrgName.Trim();
                if (site is not null && string.IsNullOrWhiteSpace(g.PublicUrl)) g.PublicUrl = site;
            }, id, ct);
        if (!string.IsNullOrEmpty(options.Security.SetupToken) && !options.Web.Enabled)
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
        public const string Select = """
            select id, username::text as username, password_hash, source, status, locked_until, mfa_enabled, mfa_secret, is_system_admin,
                   failed_logins, emergency
            from iam.users
            """;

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
        public bool Emergency { get; set; }
    }
}
