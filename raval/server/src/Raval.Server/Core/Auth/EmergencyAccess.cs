using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <summary>An alert to the people who answer for security (<see cref="ISecurityAlerts"/>).</summary>
public sealed record SecurityAlert(string Title, string Body, string Link = EmergencyAccess.Page)
{
    /// <summary>The notification kind: its template is mandatory, by email and SMS too (migration 0522).</summary>
    public const string Kind = "security.emergency_access";
}

/// <summary>
/// Tells the people who answer for security — holders of manage_security and of audit_log, else the system
/// administrators; never an emergency account — in the app and by email and SMS. Implemented by the identity module,
/// which knows who holds which rights; <see cref="EmergencyAccess.Alert"/> writes the server log's line first.
/// </summary>
public interface ISecurityAlerts
{
    Task Raise(SecurityAlert alert, CancellationToken ct = default);
}

public sealed record EmergencyAccountInput(Guid? UserId);

/// <summary>
/// Break-glass access. An emergency account is a local account kept for the day the directory, the address allow list
/// or a network rule shuts everyone else out: it signs in regardless of them and of local sign-in being closed, and its
/// sessions are exempt from the network policy (<see cref="SessionUser.Emergency"/>); every sign-in of it is audited
/// (auth.emergency_login), written to the server log with <see cref="AlertEvent"/> (the line a log collector forwards
/// to the SIEM) and alerted to the security officers and auditors; its sessions last
/// <see cref="SecuritySettings.EmergencySessionMinutes"/>; it has no API tokens; its password does not age. The password
/// is made by the server and shown once, to be printed and sealed: any other way of setting it breaks the seal
/// (migration 0522), and the page says so. Only system administrators, in a session, designate, seal and release emergency
/// accounts, and each of these is alerted too. Two-step sign-in applies; the lockout counts only what comes from where the
/// policy lets people in — from where it refuses everyone else the account gets past with its password only, a wrong one is
/// answered as any other name and counts nothing (<see cref="GuessedFromOutside"/>), so an outsider neither finds nor locks
/// it. The command line's emergency verbs are announced the same way by <see cref="BreakGlassAnnouncer"/>.
/// </summary>
public static class EmergencyAccess
{
    public const string Page = "/admin/security?tab=emergency";

    /// <summary>The server log's event for every security alert (a fixed id a log collector can match).</summary>
    public static readonly EventId AlertEvent = new(7100, "SecurityAlert");

    /// <summary>
    /// A password to seal: groups of five letters and digits that are not confused on paper, joined by dashes (a symbol),
    /// at least 29 characters and longer than the policy's minimum, and passing the policy.
    /// </summary>
    public static string NewPassword(SecuritySettings s, string? username = null)
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var groups = Math.Max(5, s.PasswordMinLength / 6 + 2);
        while (true)
        {
            var password = string.Join("-", Enumerable.Range(0, groups).Select(_ =>
                new string(Enumerable.Range(0, 5).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray())));
            if (password.Any(char.IsUpper) && password.Any(char.IsLower) && password.Any(char.IsDigit) && PasswordPolicy.Check(password, s, username).Count == 0)
                return password;
        }
    }

    /// <summary>How long an emergency session lasts under the policy, in minutes.</summary>
    public static int SessionMinutes(SecuritySettings s) => Math.Min(s.EmergencySessionMinutes, s.SessionMaxHours * 60);

    /// <summary>The network policy does not hold this credential to where it is: an emergency account's session (never a
    /// token), as its sign-in was not — on every request (<see cref="SessionAuthHandler"/>), and so a policy it saves that
    /// leaves its own address out shuts it out of nothing (<see cref="SecuritySettingsGuard"/>).</summary>
    public static bool Exempt(SessionUser user) => user is { Emergency: true, IsApiToken: false };

    /// <summary>The server log's line, then the people. Never throws at the sign-in or command that raised it (a
    /// notification that cannot be written is logged): false when the people could not be told.</summary>
    public static async Task<bool> Alert(IServiceProvider sp, SecurityAlert alert, CancellationToken ct = default)
    {
        // the event id is in the text too: the log file's lines carry the source and message only
        var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Raval.Security");
        log.LogWarning(AlertEvent, "SECURITY ALERT {AlertId} {Kind}: {Title} — {Body}", AlertEvent.Id, SecurityAlert.Kind, alert.Title, alert.Body);
        try
        {
            if (sp.GetService<ISecurityAlerts>() is { } alerts) await alerts.Raise(alert, ct);
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError(e, "the security alert «{Title}» could not be delivered", alert.Title);
            return false;
        }
    }

    /// <summary>An emergency account signed in (its session is made): recorded, audited and alerted.</summary>
    public static async Task SignedIn(IServiceProvider sp, UserContext signedIn, CancellationToken ct)
    {
        var u = signedIn.Require();
        var s = await sp.GetRequiredService<SettingsService>().Get<SecuritySettings>(ct);
        var minutes = SessionMinutes(s);
        var sealedAt = await sp.GetRequiredService<Db>().Scalar<DateTime?>(
            "update iam.users set emergency_used_at = now() where id = @id returning emergency_sealed_at", new { id = u.Id }, ct);
        await sp.GetRequiredService<AuditService>().Write(signedIn, "auth.emergency_login", "user", u.Id.ToString(),
            new { ip = signedIn.Ip, minutes, sealedPassword = sealedAt is not null }, ct: ct);
        var from = signedIn.Ip is { } ip ? $"از نشانی {ip}" : "از کنسول سرور";
        await Alert(sp, new SecurityAlert($"ورود با حساب اضطراری «{u.Username}»",
            $"حساب اضطراری «{u.Username}» {from} در {Jalali.Format(DateTime.UtcNow, true, true)} وارد شد؛ این نشست {Fa(minutes)} دقیقه باز می‌ماند. " +
            "اگر این ورود برنامه‌ریزی‌شده نبود، بی‌درنگ بررسی کنید؛ پس از کار، گذرواژهٔ آن را دوباره مهر و موم کنید."), ct);
    }

    private static string Fa(long n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>When each emergency account's guesses from outside were last told (once per lockout window and server).</summary>
    private static readonly ConcurrentDictionary<Guid, DateTime> GuessesTold = new();

    /// <summary>
    /// A wrong password for an emergency account from where the network policy refuses it (<paramref name="refusal"/>):
    /// audited as a guess of it but not counted toward the lockout — from there it is answered as any other name, and an
    /// outsider who could lock it would keep it shut the day it is needed (the sealed password is too long to guess, and
    /// sign-ins per address are limited). Once the guesses of the lockout's minutes reach its threshold, the security
    /// officers are told, once per window.
    /// </summary>
    /// <param name="listed">the audit log lists this try (the web edition's, only the first of a network: there the guesses are
    /// counted apart, for all its processes together)</param>
    public static async Task GuessedFromOutside(IServiceProvider sp, UserContext who, Guid userId, string username, string? ip, NetworkRefusal refusal,
        SecuritySettings s, bool listed, CancellationToken ct)
    {
        if (listed)
            await sp.GetRequiredService<AuditService>().Write(who, "auth.login_failed", "user", userId.ToString(),
                new { username, reason = "bad_password", outside = true, rule = refusal.Rule?.Name, ip }, ct: ct);
        var (minutes, enough, db) = (Math.Max(1, s.LockoutMinutes), Math.Max(1, s.LockoutThreshold), sp.GetRequiredService<Db>());
        int guesses;
        if (sp.GetRequiredService<RavalOptions>().Web.Enabled)
        {
            if ((guesses = await SignInLock.FromOutside(db, s, username, ct)) != enough) return;
        }
        else
        {
            guesses = await db.Scalar<int>("""
                select count(*)::int from core.audit_log
                where object_type = 'user' and object_id = @id and action = 'auth.login_failed' and details->>'outside' = 'true'
                  and at > now() - make_interval(mins => @minutes)
                """, new { id = userId.ToString(), minutes }, ct);
            if (guesses < enough || !FirstIn(GuessesTold, userId, TimeSpan.FromMinutes(minutes))) return;
        }
        await Alert(sp, new SecurityAlert($"حساب اضطراری «{username}» از بیرون شبکه‌های مجاز حدس زده می‌شود",
            $"در {Fa(minutes)} دقیقهٔ گذشته {Fa(guesses)} گذرواژهٔ نادرست برای حساب اضطراری «{username}» از نشانی‌هایی رسید که سیاست شبکه راه نمی‌دهد " +
            $"(آخرین از {ip ?? "نشانی نامعلوم"}). از آنجا به این تلاش‌ها مانند هر نام دیگری پاسخ داده می‌شود و حساب قفل نمی‌شود تا روزی که لازم است بسته نماند؛ " +
            "اگر کسی از شما با آن کار نمی‌کرد، کسی گذرواژه‌اش را حدس می‌زند: آن نشانی‌ها را بررسی کنید."), ct);
    }

    /// <summary>The web edition: wrong passwords have closed an emergency account to the network they came from
    /// (<see cref="SignInLock"/>; it stays open from every other). The security officers are told once per lockout window and
    /// server, from however many networks it is guessed.</summary>
    public static async Task Guessed(IServiceProvider sp, Guid userId, string username, string? ip, SecuritySettings s, CancellationToken ct)
    {
        if (!FirstIn(GuessesTold, userId, TimeSpan.FromMinutes(Math.Max(1, s.LockoutMinutes)))) return;
        await Alert(sp, new SecurityAlert($"گذرواژهٔ حساب اضطراری «{username}» حدس زده می‌شود",
            $"پس از {Fa(s.LockoutThreshold)} تلاش ناموفق از نشانی {ip ?? "نامعلوم"}، ورود با حساب اضطراری «{username}» از آن شبکه برای {Fa(s.LockoutMinutes)} دقیقه " +
            "بسته شد؛ از شبکه‌های دیگر باز است. اگر کسی از شما با آن کار نمی‌کرد، کسی گذرواژه‌اش را حدس می‌زند."), ct);
    }

    /// <summary>True for the first caller in <paramref name="window"/> for <paramref name="key"/> (atomic).</summary>
    private static bool FirstIn(ConcurrentDictionary<Guid, DateTime> told, Guid key, TimeSpan window)
    {
        var now = DateTime.UtcNow;
        while (true)
        {
            if (!told.TryGetValue(key, out var at)) { if (told.TryAdd(key, now)) return true; }
            else if (now - at < window) return false;
            else if (told.TryUpdate(key, now, at)) return true;
        }
    }

    /// <summary>Designating, sealing and releasing: a system administrator in a session (an API token never gets a sealed
    /// password, whatever its scopes).</summary>
    private static SessionUser DemandSystemAdmin(UserContext who)
    {
        var u = who.Require();
        if (!u.IsSystemAdmin || u.IsApiToken) throw ApiException.Forbidden("فقط مدیر سامانه، در نشست خودش، حساب اضطراری را تعیین، مهر و موم یا آزاد می‌کند.");
        return u;
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/emergency", "auth");

        g.MapGet("/", async (UserContext who, AccessService access, Db db, SettingsService settings, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSecurity, ct);
            var s = await settings.Get<SecuritySettings>(ct);
            // a sealed password that signed in since is no longer a secret: the page asks for a new seal
            var items = await db.Rows($"""
                select u.id, u.username::text as username, u.display_name, u.is_system_admin, u.status, {SignInLock.Account} as locked,
                       u.mfa_enabled, u.emergency_sealed_at as sealed_at, b.display_name as sealed_by_name, u.emergency_used_at as used_at,
                       coalesce(u.emergency_used_at > u.emergency_sealed_at, false) as used_since_sealed, u.last_login_at,
                       (select count(*) from iam.sessions x where x.user_id = u.id and x.revoked_at is null and x.expires_at > now())::int as open_sessions
                from iam.users u left join iam.users b on b.id = u.emergency_sealed_by
                where u.emergency and u.deleted_at is null
                order by u.username
                """, ct: ct);
            return Results.Ok(new { items, canManage = who.User is { IsSystemAdmin: true, IsApiToken: false }, sessionMinutes = SessionMinutes(s) });
        });

        // an account becomes an emergency account: a local person's account (one the directory does not hold), in service;
        // its sessions and API tokens end (its next session is a short one, and it has no tokens)
        g.MapPost("/", async (EmergencyAccountInput input, UserContext who, Db db, SessionStore sessions, AuditService audit, IServiceProvider sp,
            CancellationToken ct) =>
        {
            var me = DemandSystemAdmin(who);
            var id = input.UserId ?? throw ApiException.Validation(new Dictionary<string, string[]> { ["userId"] = ["حساب را انتخاب کنید."] });
            var target = await db.One<(Guid Id, string Username, string Source, bool IsService, string Status, bool Emergency)>(
                "select id, username::text, source, is_service, status, emergency from iam.users where id = @id and deleted_at is null", new { id }, ct);
            if (target.Id == Guid.Empty) throw ApiException.NotFound("کاربر پیدا نشد.");
            if (target.Source != "local")
                throw ApiException.BadRequest("حساب اضطراری باید حساب محلی باشد: حساب دامنه روزی که Active Directory در دسترس نیست کار نمی‌کند.", "not_local");
            if (target.IsService) throw ApiException.BadRequest("حساب سرویس حساب اضطراری نمی‌شود.", "service_account");
            if (target.Status != "active") throw ApiException.BadRequest("حساب غیرفعال است.", "inactive");
            if (target.Emergency) return Results.Ok(new { ok = true, tokensRevoked = 0 });
            var tokens = 0;
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("update iam.users set emergency = true, updated_at = now() where id = @id", new { id }, ct));
                await c.ExecuteAsync(tx.Cmd("update iam.sessions set revoked_at = now() where user_id = @id and revoked_at is null", new { id }, ct));
                tokens = await c.ExecuteAsync(tx.Cmd("update iam.api_tokens set revoked_at = now() where user_id = @id and revoked_at is null", new { id }, ct));
                await audit.Write(who, "user.emergency_designated", "user", id.ToString(), new { target.Username, tokensRevoked = tokens }, tx: tx, ct: ct);
            }, ct);
            sessions.Forget(id);
            await Alert(sp, new SecurityAlert($"حساب اضطراری تازه: «{target.Username}»",
                $"{me.DisplayName} حساب «{target.Username}» را حساب اضطراری کرد: این حساب از هر نشانی و حتی با ورود محلی بسته وارد می‌شود. " +
                "تا گذرواژه‌اش مهر و موم نشده، کسی که آن را می‌داند همین دسترسی را دارد."), ct);
            return Results.Ok(new { ok = true, tokensRevoked = tokens });
        });

        // a new password, shown once, to print and seal: the account's sessions end, its lock and failed attempts are cleared
        g.MapPost("/{id:guid}/seal", async (Guid id, UserContext who, Db db, SettingsService settings, SessionStore sessions, AuditService audit,
            IServiceProvider sp, CancellationToken ct) =>
        {
            var me = DemandSystemAdmin(who);
            var target = await db.One<(Guid Id, string Username, bool Emergency)>(
                "select id, username::text, emergency from iam.users where id = @id and deleted_at is null", new { id }, ct);
            if (target.Id == Guid.Empty || !target.Emergency) throw ApiException.NotFound("حساب اضطراری پیدا نشد.");
            var password = NewPassword(await settings.Get<SecuritySettings>(ct), target.Username);
            var hash = await PasswordHasher.HashAsync(password, ct);
            DateTime? sealedAt = null;
            await db.Tx(async (c, tx) =>
            {
                sealedAt = await c.ExecuteScalarAsync<DateTime?>(tx.Cmd("""
                    update iam.users set password_hash = @hash, password_changed_at = now(), must_change_password = false, failed_logins = 0,
                           locked_until = null, emergency_sealed_at = now(), emergency_sealed_by = @by, updated_at = now()
                    where id = @id and emergency and deleted_at is null
                    returning emergency_sealed_at
                    """, new { id, hash, by = me.Id }, ct));
                if (sealedAt is null) throw ApiException.NotFound("حساب اضطراری پیدا نشد.");
                await c.ExecuteAsync(tx.Cmd("update iam.sessions set revoked_at = now() where user_id = @id and revoked_at is null", new { id }, ct));
                await audit.Write(who, "user.emergency_sealed", "user", id.ToString(), new { target.Username }, tx: tx, ct: ct);
            }, ct);
            sessions.Forget(id);
            await Alert(sp, new SecurityAlert($"گذرواژهٔ حساب اضطراری «{target.Username}» دوباره مهر و موم شد",
                $"{me.DisplayName} برای حساب اضطراری «{target.Username}» گذرواژهٔ تازه ساخت؛ گذرواژهٔ پیشین دیگر کار نمی‌کند."), ct);
            return Results.Ok(new { password, sealedAt });
        });

        // an emergency account no more: its sessions end (they were exempt from the network policy) and the seal goes
        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, Db db, SessionStore sessions, AuditService audit, IServiceProvider sp,
            CancellationToken ct) =>
        {
            var me = DemandSystemAdmin(who);
            string? username = null;
            await db.Tx(async (c, tx) =>
            {
                username = await c.ExecuteScalarAsync<string?>(tx.Cmd("""
                    update iam.users set emergency = false, updated_at = now() where id = @id and emergency and deleted_at is null returning username::text
                    """, new { id }, ct));
                if (username is null) throw ApiException.NotFound("حساب اضطراری پیدا نشد.");
                await c.ExecuteAsync(tx.Cmd("update iam.sessions set revoked_at = now() where user_id = @id and revoked_at is null", new { id }, ct));
                await audit.Write(who, "user.emergency_released", "user", id.ToString(), new { username }, tx: tx, ct: ct);
            }, ct);
            sessions.Forget(id);
            await Alert(sp, new SecurityAlert($"حساب «{username}» دیگر حساب اضطراری نیست",
                $"{me.DisplayName} حساب «{username}» را از حساب‌های اضطراری برداشت؛ از این پس سیاست شبکه و ورود محلی دربارهٔ آن هم اعمال می‌شود."), ct);
            return Results.Ok(new { ok = true });
        });
    }
}

/// <summary>
/// Announces what the command line's emergency verbs did («raval reset-admin», «raval reset-security»): each writes a
/// row of iam.break_glass_events in its own process (migration 0522) and announces it on the session channel
/// (<see cref="Payload"/>). The session listener calls <see cref="Announce"/> each time it listens — at the server's
/// start, so a command run while the server was stopped is announced at the next start — and when it hears the payload.
/// Each event is claimed once, whichever server claims it first, and alerted (<see cref="EmergencyAccess.Alert"/>); one
/// whose people could not be told is claimed again next time.
/// </summary>
public sealed class BreakGlassAnnouncer(Db db, IServiceProvider sp, ILogger<BreakGlassAnnouncer> log)
{
    /// <summary>What a command sends on <see cref="SessionListener.Channel"/> after writing its event.</summary>
    public const string Payload = "b:";

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>The events announced now.</summary>
    public async Task<int> Announce(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var events = (await db.Query<EventRow>("""
                update iam.break_glass_events set announced_at = now()
                where id in (select id from iam.break_glass_events where announced_at is null order by at, id limit 100 for update skip locked)
                returning id, at, kind, username, machine, os_user, details
                """, ct: ct)).OrderBy(e => e.At).ToList();
            foreach (var e in events)
                if (!await EmergencyAccess.Alert(sp, Describe(e), ct))
                    await db.Exec("update iam.break_glass_events set announced_at = null where id = @Id", new { e.Id }, ct);
            return events.Count;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "the command line's emergency actions could not be announced");
            return 0;
        }
        finally { _gate.Release(); }
    }

    private static SecurityAlert Describe(EventRow e)
    {
        var where = $"{Jalali.Format(e.At, true, true)} روی سرور {e.Machine ?? "؟"} (کاربر ویندوز {e.OsUser ?? "؟"})";
        return e.Kind switch
        {
            "reset_admin" => new SecurityAlert($"فرمان اضطراری سرور: گذرواژهٔ «{e.Username}» بازنشانی شد",
                $"{where} با «raval reset-admin» گذرواژهٔ «{e.Username}» بازنشانی شد، قفلش باز شد، ورود دومرحله‌ای‌اش خاموش شد و نشست‌هایش پایان یافت" +
                (e.Details?["madeLocal"]?.GetValue<bool>() == true ? "؛ این حساب دامنه به درخواست صریح به حساب محلی تبدیل شد" : "") +
                ". اگر این کار برنامه‌ریزی‌شده نبود، بی‌درنگ بررسی کنید.", "/admin/audit"),
            "reset_security" => new SecurityAlert("فرمان اضطراری سرور: سیاست امنیتی به پیش‌فرض برگشت",
                $"{where} با «raval reset-security» سیاست امنیتی (نشانی‌های مجاز، قاعده‌های شبکه، ورود دومرحله‌ای و …) به پیش‌فرض برگشت؛ " +
                (e.Details?["changed"] is JsonArray { Count: > 0 } changed
                    ? $"تنظیم‌های برگشته: {string.Join("، ", changed.Select(x => x?.GetValue<string>()))}؛ مقدارهای پیشین در رویدادنگار (settings.reset_cli) آمده است. "
                    : "سیاست از پیش همان پیش‌فرض بود. ") +
                "اگر این کار برنامه‌ریزی‌شده نبود، بی‌درنگ بررسی کنید.", "/admin/security"),
            // the web edition's (migration 0620): run in the database's SQL editor, as the database's own account
            "reset_admin_sql" => new SecurityAlert($"بازنشانی اضطراری: گذرواژهٔ «{e.Username}» از پایگاه داده بازنشانی شد",
                $"{Jalali.Format(e.At, true, true)} در پایگاه داده (با حساب {e.OsUser ?? "؟"}) گذرواژهٔ «{e.Username}» با iam.reset_admin بازنشانی شد، قفلش باز شد، " +
                "ورود دومرحله‌ای‌اش خاموش شد و نشست‌هایش پایان یافت. اگر این کار برنامه‌ریزی‌شده نبود، بی‌درنگ بررسی کنید.", "/admin/audit"),
            "reset_security_sql" => new SecurityAlert("بازنشانی اضطراری: سیاست امنیتی به پیش‌فرض برگشت",
                $"{Jalali.Format(e.At, true, true)} در پایگاه داده (با حساب {e.OsUser ?? "؟"}) سیاست امنیتی (نشانی‌های مجاز، قاعده‌های شبکه، ورود دومرحله‌ای و …) " +
                "با iam.reset_security به پیش‌فرض برگشت؛ مقدارهای پیشین در رویدادنگار (settings.reset_cli) آمده است. اگر این کار برنامه‌ریزی‌شده نبود، بی‌درنگ بررسی کنید.", "/admin/security"),
            _ => new SecurityAlert("فرمان اضطراری سرور", $"{where}: {e.Kind}", "/admin/audit"),
        };
    }

    private sealed class EventRow
    {
        public Guid Id { get; set; }
        public DateTime At { get; set; }
        public string Kind { get; set; } = "";
        public string? Username { get; set; }
        public string? Machine { get; set; }
        public string? OsUser { get; set; }
        public JsonObject? Details { get; set; }
    }
}
