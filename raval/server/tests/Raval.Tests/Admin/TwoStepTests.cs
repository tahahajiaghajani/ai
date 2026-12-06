using System.Text.Json.Nodes;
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
        // the account page offers the switch-off only where the policy does not demand two-step sign-in
        Assert.False((await c.GetJson("/api/auth/me"))["mfaRequired"]!.GetValue<bool>());
        var code = Totp.Code(secret, DateTime.UtcNow.AddSeconds(30));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { code }));
        Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { password = "wrong-pass-1", code }));
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { password = "Local-Pass-123", code }));
        Assert.False(await app.Db.Scalar<bool>("select mfa_enabled from iam.users where id = @id", new { id }));
    }

    /// <summary>The live hub hears no more than the API: a session that still owes two-step sign-in (its code or its
    /// enrolment) or a new password, and an API token whose owner owes two-step sign-in it does not carry, are refused
    /// there as on /api.</summary>
    [DbFact]
    public async Task WhatOwesASecondStepGetsNoLiveUpdates()
    {
        static async Task<(int Status, string Code)> Negotiate(HttpClient c)
        {
            using var r = await c.PostAsync("/hubs/live/negotiate?negotiateVersion=1", null);
            var text = await r.Content.ReadAsStringAsync();
            return ((int)r.StatusCode, r.IsSuccessStatusCode || text.Length == 0 ? "" : JsonNode.Parse(text).Str("code"));
        }

        // a session that must change its password first
        var renew = await app.User("ts_hub_pw");
        await app.Db.Exec("update iam.users set must_change_password = true where id = @renew", new { renew });
        Assert.Equal((403, "password_change_required"), await Negotiate(await app.Login("ts_hub_pw")));

        // a service account's token, made in a session that checked no second factor
        var svc = await app.User("ts_hub_svc");
        await app.Db.Exec("update iam.users set is_service = true, password_hash = null where id = @svc", new { svc });
        await app.User("ts_hub_sys", admin: true);
        var sys = await app.Login("ts_hub_sys");
        var token = (await sys.PostJson("/api/admin/api-tokens", new { name = "ts-hub", userId = svc, scopes = new[] { "processes", "live" } })).Str("token");
        Assert.Equal((200, ""), await Negotiate(app.TokenClient(token)));

        await app.User("ts_hub", password: "Hub-Pass-123");
        await SignInKit.Security(app, s => s.MfaRequired = "all");
        try
        {
            // the policy demands two-step sign-in of everyone: the token is refused, and a session owes the enrolment until it is done
            Assert.Equal("mfa_required", (await app.TokenClient(token).Send(HttpMethod.Get, "/api/tasks")).Body.Str("code"));
            Assert.Equal((403, "mfa_required"), await Negotiate(app.TokenClient(token)));
            var c = app.CookieClient();
            Assert.Equal("mfa_setup_required", (await c.Send(HttpMethod.Post, "/api/auth/login", new { username = "ts_hub", password = "Hub-Pass-123" })).Body.Str("status"));
            Assert.Equal(403, await c.Status(HttpMethod.Get, "/api/notifications"));
            Assert.Equal((403, "mfa_required"), await Negotiate(c));
            var secret = (await c.PostJson("/api/auth/mfa/setup", new { })).Str("secret");
            Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/enable", new { code = Totp.Code(secret, DateTime.UtcNow) }));
            Assert.Equal((200, ""), await Negotiate(c));
        }
        finally { await SignInKit.Security(app, s => s.MfaRequired = "none"); }
    }
}

/// <summary>A code of the authenticator app is accepted once (RFC 6238 §5.2): an observed or phished code opens no second
/// session. Its own fixture keeps the sign-ins under the per-address rate limit.</summary>
public class TotpReplayTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task ACodeSignsInOnce()
    {
        var id = await app.User("tr_once", password: "Once-Pass-123");
        var secret = await SignInKit.EnrolMfa(app, id);
        async Task<int> Login(string code) =>
            (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "tr_once", password = "Once-Pass-123", mfaCode = code })).Status;
        var code = Totp.Code(secret, DateTime.UtcNow);
        Assert.Equal(200, await Login(code));
        // the reported way: the same code again, from another client
        Assert.Equal(401, await Login(code));
        // nor an older code of the window once a newer one was used
        Assert.Equal(401, await Login(Totp.Code(secret, DateTime.UtcNow.AddSeconds(-30))));
        // the next code is a new one
        Assert.Equal(200, await Login(Totp.Code(secret, DateTime.UtcNow.AddSeconds(30))));
    }

    [DbFact]
    public async Task TheCodeThatFinishedEnrolmentDoesNotSignInAgain()
    {
        await app.User("tr_enrol", password: "Enrol-Pass-123");
        var c = await app.Login("tr_enrol", "Enrol-Pass-123");
        var secret = (await c.PostJson("/api/auth/mfa/setup", new { })).Str("secret");
        var code = Totp.Code(secret, DateTime.UtcNow);
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/enable", new { code }));
        var again = await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "tr_enrol", password = "Enrol-Pass-123", mfaCode = code });
        Assert.Equal(401, again.Status);
    }
}
