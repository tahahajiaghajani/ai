using Raval.Core.Security;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>A session that still owes the two-step code only finishes that step; switching two-step sign-in off takes
/// a finished session, the password of a local account and a current code.</summary>
public class TwoStepTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task ASessionThatOwesTheCodeOnlyFinishesTheSecondStep()
    {
        await SignInKit.Directory(app);
        var id = await SignInKit.DirectoryUser(app, "ts_pending");
        var secret = await SignInKit.EnrolMfa(app, id);
        var (token, passed) = await SignInKit.Windows(app, "BANK\\ts_pending");
        Assert.False(passed);
        var c = SignInKit.WithSession(app, token);
        Assert.Equal(403, await c.Status(HttpMethod.Get, "/api/notifications"));

        // the reported way: switching two-step sign-in off with nothing at all (a directory account has no password)
        Assert.Equal(403, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { current = "", @new = "" }));
        Assert.True(await app.Db.Scalar<bool>("select mfa_enabled from iam.users where id = @id", new { id }));
        // «enable» is not a second «verify» without a lockout: an enrolled person is told so, whatever the code
        var wrong = Totp.Code(secret, DateTime.UtcNow.AddMinutes(30));
        for (var i = 0; i < 6; i++) Assert.Equal(409, await c.Status(HttpMethod.Post, "/api/auth/mfa/enable", new { code = wrong }));
        Assert.Equal(409, await c.Status(HttpMethod.Post, "/api/auth/mfa/setup"));
        // nor does the rest of /api/auth answer before the code: other sessions, the password
        Assert.Equal(403, await c.Status(HttpMethod.Get, "/api/auth/sessions"));
        Assert.Equal(403, await c.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "x", @new = "y" }));
        Assert.Equal(200, await c.Status(HttpMethod.Get, "/api/auth/me"));

        // the code finishes the sign-in; switching off then needs a current code
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/verify", new { code = Totp.Code(secret, DateTime.UtcNow) }));
        Assert.Equal(200, await c.Status(HttpMethod.Get, "/api/notifications"));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { }));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { code = wrong }));
        Assert.True(await app.Db.Scalar<bool>("select mfa_enabled from iam.users where id = @id", new { id }));
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { code = Totp.Code(secret, DateTime.UtcNow.AddSeconds(30)) }));
        Assert.False(await app.Db.Scalar<bool>("select mfa_enabled from iam.users where id = @id", new { id }));
    }

    [DbFact]
    public async Task ALocalAccountSwitchesTwoStepOffWithItsPasswordAndACode()
    {
        var id = await app.User("ts_local", password: "Local-Pass-123");
        var secret = await SignInKit.EnrolMfa(app, id);
        var c = app.CookieClient();
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/login", new { username = "ts_local", password = "Local-Pass-123", mfaCode = Totp.Code(secret, DateTime.UtcNow) }));
        var code = Totp.Code(secret, DateTime.UtcNow.AddSeconds(30));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { code }));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { password = "wrong-pass-1", code }));
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { password = "Local-Pass-123", code }));
        Assert.False(await app.Db.Scalar<bool>("select mfa_enabled from iam.users where id = @id", new { id }));
    }
}
