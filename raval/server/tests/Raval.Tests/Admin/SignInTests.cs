using System.Net.Http.Json;
using Dapper;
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
        return await AuthModule.WindowsSignIn(name, ClientAddress.Direct(ip is null ? null : System.Net.IPAddress.Parse(ip)), "test", scope.ServiceProvider, default);
    }

    public static HttpClient WithSession(AdminApp app, string token)
    {
        var c = app.Client();
        c.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={token}");
        return c;
    }

    /// <summary>Changes the security section as stored — a copy, never the instance <see cref="SettingsService.Get{T}"/>
    /// shares (a test that keeps the section it read before restores it, not the change).</summary>
    public static Task Security(AdminApp app, Action<SecuritySettings> change) => app.Get<SettingsService>().Update(change, null);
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

/// <summary>A user name is the same in any case, as Windows and the directory have it (the column is citext, and every lookup
/// by a name compares it so): a phone writes the first letter of what is typed large.</summary>
public class UsernameCaseTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task ANameIsTheSameInAnyCase()
    {
        var local = await app.User("case.local", admin: true);
        var me = await (await app.Login("Case.Local")).GetJson("/api/auth/me");
        Assert.Equal((local.ToString(), "case.local"), (me["user"].Str("id"), me["user"].Str("username")));

        // a taken name is named as taken, and not only refused by the index
        var admin = await app.Login("case.local");
        var (status, body) = await admin.Send(HttpMethod.Post, "/api/admin/users", new { username = "CASE.local", displayName = "همنام" });
        Assert.Equal((409, "duplicate_username"), (status, body.Str("code")));

        // accounts of the directory, where a sign-in makes none that is not there yet
        await SignInKit.Directory(app);
        app.Ldap.AddUser("case.domain", "Case Domain", "Case-Pass-1");
        var domain = await SignInKit.DirectoryUser(app, "case.domain");
        me = await (await app.Login("Case.Domain", "Case-Pass-1")).GetJson("/api/auth/me");
        Assert.Equal(domain.ToString(), me["user"].Str("id"));
        Assert.Equal(domain, await app.Get<DirectoryService>().ResolveWindowsUser("BANK\\CASE.DOMAIN", default));

        RavalConfig.Save(app.Options);
        Assert.Equal(0, await Cli.ResetAdmin(["Case.Local", "--data-dir", app.Options.DataDir]));
        Assert.True(await app.Db.Scalar<bool>("select must_change_password from iam.users where id = @local", new { local }));
    }
}

public class IpAllowListTests(AdminApp app) : IClassFixture<AdminApp>
{
    [Theory]
    [InlineData("192.168.10.1/24", "192.168.10.77", true)]   // host bits set: the /24 it names
    [InlineData("192.168.10.0/24", "192.168.10.77", true)]
    [InlineData("192.168.10.1/24", "192.168.11.1", false)]
    [InlineData("10.0.0.5", "10.0.0.5", true)]
    [InlineData("10.0.0.5", "10.0.0.6", false)]
    [InlineData("10.20.30.40/8", "10.99.1.1", true)]
    [InlineData("2001:db8::1/64", "2001:db8::abcd", true)]
    [InlineData("2001:db8::1/64", "2001:db9::1", false)]
    [InlineData("192.168.10.0/24", "::ffff:192.168.10.9", true)]
    [InlineData("۱۰.۰.۰.۵", "10.0.0.5", true)]                // Persian digits
    [InlineData(" 10.0.0.0/8 ", "10.200.0.1", true)]
    [InlineData("010.000.000.005", "10.0.0.5", true)]          // leading zeros are decimal, never octal
    [InlineData("10.1/16", "10.0.0.1", false)]                 // no network: IPAddress.Parse read it as 10.0.0.1
    [InlineData("10.0.0.0/8", "127.0.0.1", false)]             // loopback from a proxy (forwarded) is no console
    public void EntriesMatchTheNetworksTheyName(string entry, string ip, bool allowed) =>
        Assert.Equal(allowed, NetworkPolicy.ListAllows(new SecuritySettings { IpAllowList = [entry] }, new ClientAddress(System.Net.IPAddress.Parse(ip), false)));

    [Theory]
    [InlineData("10.1.2.3", "10.1.2.3")]
    [InlineData("۱۹۲.۱۶۸.۱.۲", "192.168.1.2")]
    [InlineData("::ffff:10.1.2.3", "10.1.2.3")]
    [InlineData("::FFFF:a01:203", "10.1.2.3")]
    [InlineData("2001:DB8::1", "2001:db8::1")]
    [InlineData("1:2:3:4:5:6:1.2.3.4", "1:2:3:4:5:6:102:304")]
    [InlineData("::", "::")]
    [InlineData("10.1", null)]
    [InlineData("0x0a.1.2.3", null)]
    [InlineData("256.1.1.1", null)]
    [InlineData("1.2.3.4.5", null)]
    [InlineData("fe80::1%4", null)]
    [InlineData("1::2::3", null)]
    [InlineData("1:2:3:4:5:6:7:8:9", null)]
    [InlineData("1:2:3:4:5:6:7::8", null)]
    [InlineData("12345::1", null)]
    [InlineData("1.2.3.4::1", null)]
    [InlineData("10.1.2.3/8", null)]
    [InlineData("", null)]
    public void AddressesAreReadByOneGrammar(string text, string? address) =>
        Assert.Equal(address, Networks.Address(text)?.ToString());

    [Theory]
    [InlineData("10.0.0.0/8", "10.0.0.0/8")]
    [InlineData("192.168.10.77/24", "192.168.10.0/24")]
    [InlineData("10.1.2.3", "10.1.2.3/32")]
    [InlineData("2001:db8::1/32", "2001:db8::/32")]
    [InlineData("::ffff:10.0.0.0/8", "10.0.0.0/8")]
    [InlineData("::ffff:10.0.0.0/104", null)]
    [InlineData("10.0.0.0/33", null)]
    [InlineData("10.0.0.0/", null)]
    [InlineData("10.0.0.0/ 8", null)]
    [InlineData("10.0.0.0/0008", null)]
    [InlineData("branch subnet", null)]
    public void NetworksAreReadByOneGrammar(string entry, string? network) =>
        Assert.Equal(network, Networks.TryParse(entry, out var n) ? n.ToString() : null);

    [DbFact]
    public async Task UnreadableEntriesAreRefusedWhenSaved()
    {
        await app.User("ip_admin", admin: true);
        var admin = await app.Login("ip_admin");
        var current = await admin.GetJson("/api/admin/settings/security");
        current["ipAllowList"] = new System.Text.Json.Nodes.JsonArray("10.1.0.0/16", "branch subnet", "10.2.0.0/33");
        var refused = await admin.Send(HttpMethod.Put, "/api/admin/settings/security", current);
        Assert.Equal(422, refused.Status);
        Assert.Contains("branch subnet", refused.Body!["errors"]!["ipAllowList"]![0]!.GetValue<string>());
        Assert.Empty((await app.Get<SettingsService>().Get<SecuritySettings>()).IpAllowList);
        current["ipAllowList"] = new System.Text.Json.Nodes.JsonArray("10.1.0.1/16", "10.9.9.9");
        Assert.Equal(200, (await admin.Send(HttpMethod.Put, "/api/admin/settings/security", current)).Status);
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

    private Task<(int Counted, int Listed)> Guesses(Guid id) => app.Db.One<(int, int)>("""
        select failed_logins, (select count(*)::int from core.audit_log where action in ('auth.login_failed', 'auth.check_failed') and object_id = u.id::text)
        from iam.users u where id = @id
        """, new { id });

    /// <summary>Whoever hangs up once their guess was looked at, before they are told, is counted and listed all the same: a wrong
    /// one would cost nothing otherwise.</summary>
    [DbFact]
    public async Task AGuessCountsThoughItsSenderHasLeft()
    {
        var id = await app.User("lk_left", password: "Right-Pass-123");
        var inside = await app.Login("lk_left", "Right-Pass-123");
        var guesses = new (HttpClient Client, string Path, object Body)[]
        {
            (app.CookieClient(), "/api/auth/login", new { username = "lk_left", password = "wrong-pass" }),
            (inside, "/api/auth/change-password", new { current = "wrong-pass", @new = "Other-Pass-456" }),
        };
        for (var n = 0; n < guesses.Length; n++)
        {
            // someone else is writing to the account: the guess has been looked at and waits to be counted
            await using var other = await app.Db.OpenAsync();
            await using var tx = await other.BeginTransactionAsync();
            await other.ExecuteAsync("select 1 from iam.users where id = @id for update", new { id }, tx);
            using var left = new CancellationTokenSource();
            var asked = guesses[n].Client.PostAsJsonAsync(guesses[n].Path, guesses[n].Body, left.Token);
            Assert.True(await app.Eventually(() => app.Db.Scalar<bool>("""
                select exists (select 1 from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock' and query like '%failed_logins%')
                """)), "the guess waits to be counted");
            await left.CancelAsync();
            await tx.RollbackAsync();
            try { using var r = await asked; }
            catch (OperationCanceledException) { } // (the test server tells the sender once it is done with the request)
            Assert.Equal((n + 1, n + 1), await Guesses(id));
        }
    }

    [DbFact]
    public async Task AGuessTheDirectoryRefusedCountsThoughItsSenderHasLeft()
    {
        await SignInKit.Directory(app);
        app.Ldap.AddUser("lk_domain", "lk_domain", "Right-Pass-123");
        var id = await SignInKit.DirectoryUser(app, "lk_domain");
        CancellationTokenSource? left = null;
        app.Ldap.Binding = user =>
        {
            if (!user.Contains("lk_domain")) return;
            // the sender leaves while the directory looks at it
            left!.Cancel();
        };
        try
        {
            for (var n = 1; n <= 5; n++)
            {
                using (left = new CancellationTokenSource())
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                        app.CookieClient().PostAsJsonAsync("/api/auth/login", new { username = "lk_domain", password = $"wrong-{n}" }, left.Token));
                Assert.Equal((n % 5, n), await Guesses(id)); // (the fifth locks the account, and the count starts anew)
            }
        }
        finally { app.Ldap.Binding = null; }
        Assert.Equal(423, await Login("lk_domain", "Right-Pass-123"));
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
