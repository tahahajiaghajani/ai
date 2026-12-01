using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>Helpers for sign-in tests: directory accounts, MFA enrolment and clients carrying a given session.</summary>
internal static class SignInKit
{
    public static async Task Directory(AdminApp app, bool sso = true) =>
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword, BaseDn = "DC=bank,DC=local",
            Domain = "BANK", UpnSuffix = "bank.local", CreateUsersOnLogin = false, SsoEnabled = sso,
        }, null);

    public static async Task<Guid> DirectoryUser(AdminApp app, string username, bool admin = false)
    {
        var id = await app.User(username, admin: admin);
        await app.Db.Exec("update iam.users set source = 'ldap', password_hash = null where id = @id", new { id });
        return id;
    }

    /// <summary>Enrols the person in two-step sign-in and returns the authenticator secret.</summary>
    public static async Task<string> EnrolMfa(AdminApp app, Guid userId)
    {
        var secret = Totp.NewSecret();
        await app.Db.Exec("update iam.users set mfa_enabled = true, mfa_secret = @s where id = @userId", new { userId, s = app.Get<SecretProtector>().Protect(secret) });
        return secret;
    }

    public static async Task<(string Token, bool MfaPassed)> Windows(AdminApp app, string name, string? ip = "10.9.9.7")
    {
        using var scope = app.Services.CreateScope();
        return await AuthModule.WindowsSignIn(name, ip, "test", scope.ServiceProvider, default);
    }

    public static HttpClient WithSession(AdminApp app, string token)
    {
        var c = app.Client();
        c.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={token}");
        return c;
    }

    public static async Task Security(AdminApp app, Action<SecuritySettings> change)
    {
        var settings = app.Get<SettingsService>();
        var s = await settings.Get<SecuritySettings>();
        change(s);
        await settings.Set(s, null);
    }
}

public class WindowsSignOnTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task WindowsSignOnFollowsTheSignInPolicy()
    {
        await SignInKit.Directory(app);
        var plainId = await SignInKit.DirectoryUser(app, "w.plain");
        var enrolledId = await SignInKit.DirectoryUser(app, "w.enrolled");
        await SignInKit.DirectoryUser(app, "w.admin", admin: true);
        var secret = await SignInKit.EnrolMfa(app, enrolledId);

        // nothing owed: a full session
        Assert.True((await SignInKit.Windows(app, "BANK\\w.plain")).MfaPassed);

        // enrolled: the session owes the code, like a password sign-in, until /api/auth/mfa/verify
        var (token, passed) = await SignInKit.Windows(app, "BANK\\w.enrolled");
        Assert.False(passed);
        var c = SignInKit.WithSession(app, token);
        Assert.False((await c.GetJson("/api/auth/me"))["mfaPassed"]!.GetValue<bool>());
        var blocked = await c.Send(HttpMethod.Get, "/api/workspaces");
        Assert.Equal(403, blocked.Status);
        Assert.Equal("mfa_required", blocked.Body.Str("code"));
        await c.PostJson("/api/auth/mfa/verify", new { code = Totp.Code(secret, DateTime.UtcNow) });
        Assert.Equal(200, await c.Status(HttpMethod.Get, "/api/workspaces"));

        // a policy that demands two-step sign-in sends the unenrolled administrator to the setup
        await SignInKit.Security(app, s => s.MfaRequired = "admins");
        Assert.False((await SignInKit.Windows(app, "BANK\\w.admin")).MfaPassed);
        Assert.True((await SignInKit.Windows(app, "BANK\\w.plain")).MfaPassed);
        await SignInKit.Security(app, s => s.MfaRequired = "none");

        // the network allow list applies to Windows sign-in too
        await SignInKit.Security(app, s => s.IpAllowList = ["10.9.9.0/24"]);
        var outside = await Assert.ThrowsAsync<ApiException>(() => SignInKit.Windows(app, "BANK\\w.plain", ip: "10.1.1.5"));
        Assert.Equal(403, outside.Status);
        Assert.True((await SignInKit.Windows(app, "BANK\\w.plain", ip: "10.9.9.20")).MfaPassed);
        await SignInKit.Security(app, s => s.IpAllowList = []);

        // a locked account stays locked (and is not unlocked by the sign-in)
        await app.Db.Exec("update iam.users set locked_until = now() + interval '10 minutes' where id = @plainId", new { plainId });
        var sessions = await app.Db.Scalar<long>("select count(*) from iam.sessions where user_id = @plainId", new { plainId });
        var locked = await Assert.ThrowsAsync<ApiException>(() => SignInKit.Windows(app, "BANK\\w.plain"));
        Assert.Equal(423, locked.Status);
        Assert.Equal(sessions, await app.Db.Scalar<long>("select count(*) from iam.sessions where user_id = @plainId", new { plainId }));
        Assert.True(await app.Db.Scalar<bool>("select locked_until > now() from iam.users where id = @plainId", new { plainId }));
    }
}

public class LockoutTests(AdminApp app) : IClassFixture<AdminApp>
{
    private async Task<int> Login(string username, string password) =>
        (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username, password })).Status;

    [DbFact]
    public async Task AnExpiredLockStartsAFreshCount()
    {
        var id = await app.User("lk_user", password: "Right-Pass-123");
        for (var i = 0; i < 5; i++) Assert.Equal(401, await Login("lk_user", "wrong-pass"));
        Assert.Equal(423, await Login("lk_user", "Right-Pass-123"));

        // the lock runs out: one more typo is one failure, not a new lock
        await app.Db.Exec("update iam.users set locked_until = now() - interval '1 second' where id = @id", new { id });
        Assert.Equal(401, await Login("lk_user", "wrong-pass"));
        Assert.Equal(1, await app.Db.Scalar<int>("select failed_logins from iam.users where id = @id", new { id }));
        Assert.Equal(200, await Login("lk_user", "Right-Pass-123"));
    }

    [DbFact]
    public async Task WrongTwoStepCodesLockTheAccount()
    {
        await SignInKit.Directory(app);
        var id = await SignInKit.DirectoryUser(app, "lk_mfa");
        var secret = await SignInKit.EnrolMfa(app, id);
        var (token, _) = await SignInKit.Windows(app, "BANK\\lk_mfa");
        var c = SignInKit.WithSession(app, token);
        var wrong = Totp.Code(secret, DateTime.UtcNow.AddMinutes(30));
        for (var i = 0; i < 5; i++) Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/verify", new { code = wrong }));
        // guessing stops at the lockout threshold: even the right code is refused while locked
        Assert.Equal(423, await c.Status(HttpMethod.Post, "/api/auth/mfa/verify", new { code = Totp.Code(secret, DateTime.UtcNow) }));
        Assert.Equal(403, await c.Status(HttpMethod.Get, "/api/workspaces"));
    }
}
