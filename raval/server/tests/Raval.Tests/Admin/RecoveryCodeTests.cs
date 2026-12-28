using System.Net;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Recovery codes for two-step sign-in: made at enrolment and on request (with the second factor), shown once and kept
/// only hashed, each used once — at sign-in, for a session that owes the code, to switch two-step sign-in off — and,
/// with the password, enough to replace a lost authenticator app without the help desk. Each test signs in from its own
/// addresses (the per-address sign-in limit).
/// </summary>
public class RecoveryCodeTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static IPAddress From(int n) => IPAddress.Parse($"10.77.0.{n}");

    private async Task<(int Status, JsonNode? Body)> SignIn(string username, string code, int from) =>
        await app.CookieClient(From(from)).Send(HttpMethod.Post, "/api/auth/login", new { username, password = "Test-Pass-12345", mfaCode = code });

    private static string[] Codes(JsonNode? node) => [.. node!.AsArray().Select(x => x!.GetValue<string>())];

    /// <summary>Enrols through the API: the authenticator secret, the signed-in client and the recovery codes shown.</summary>
    private async Task<(string Secret, HttpClient Client, string[] Codes)> Enrol(string username, int from)
    {
        var c = await app.Login(username, from: From(from));
        var secret = (await c.PostJson("/api/auth/mfa/setup", new { })).Str("secret");
        var enabled = await c.PostJson("/api/auth/mfa/enable", new { code = Totp.Code(secret, DateTime.UtcNow) });
        return (secret, c, Codes(enabled["recoveryCodes"]));
    }

    private async Task<int> Left(Guid id) =>
        await app.Db.Scalar<int>("select count(*)::int from iam.mfa_recovery_codes where user_id = @id and used_at is null", new { id });

    private async Task<int> Audited(Guid id, string action) =>
        await app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = @action and object_id = @oid", new { action, oid = id.ToString() });

    private async Task<bool> Told(Guid id, string title) =>
        await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @id and kind = 'security.two_step' and title like @title)",
            new { id, title = $"%{title}%" });

    [DbFact]
    public async Task EnrolmentShowsTenCodesOnceAndKeepsOnlyTheirHashes()
    {
        var id = await app.User("rc_enrol");
        var (_, c, codes) = await Enrol("rc_enrol", 1);
        Assert.Equal(10, codes.Distinct().Count());
        Assert.All(codes, x => Assert.Matches("^[A-HJ-NP-Z2-9]{5}-[A-HJ-NP-Z2-9]{5}-[A-HJ-NP-Z2-9]{5}$", x));
        // only salted hashes are kept: no stored value, nor the audit log, holds a code in any form
        var stored = (await app.Db.Query<string>("select code_hash from iam.mfa_recovery_codes where user_id = @id", new { id })).ToList();
        Assert.Equal(10, stored.Count);
        Assert.DoesNotContain(stored, h => codes.Any(x => h.Contains(x) || h.Contains(x.Replace("-", ""))));
        var audit = string.Join("\n", await app.Db.Query<string>("select details::text from core.audit_log where object_id = @oid", new { oid = id.ToString() }));
        Assert.Contains("\"recoveryCodes\": 10", audit.Replace("\"recoveryCodes\":10", "\"recoveryCodes\": 10"));
        Assert.DoesNotContain(codes, code => audit.Contains(code) || audit.Contains(code.Replace("-", "")));
        // the account page says how many are left, never which
        var status = await c.GetJson("/api/auth/mfa/recovery-codes");
        Assert.Equal((10, 10), (status["remaining"]!.GetValue<int>(), status["total"]!.GetValue<int>()));
        Assert.DoesNotContain(codes[0], status.ToJsonString());
    }

    [DbFact]
    public async Task ARecoveryCodeSignsInOnceAndTheOwnerIsTold()
    {
        var id = await app.User("rc_login");
        var (_, _, codes) = await Enrol("rc_login", 2);
        // typed as people type it: lower case, spaces for dashes, Persian digits
        var first = await SignIn("rc_login", PersianText.ToPersianDigits(codes[0].ToLowerInvariant().Replace('-', ' ')), 2);
        Assert.Equal((200, "ok"), (first.Status, first.Body.Str("status")));
        Assert.Equal(9, first.Body!["recoveryCodesLeft"]!.GetValue<int>());
        // used up: sent again from anywhere it is a wrong code, counted toward the lockout
        Assert.Equal(401, (await SignIn("rc_login", codes[0], 3)).Status);
        Assert.Equal(1, await app.Db.Scalar<int>("select failed_logins from iam.users where id = @id", new { id }));
        Assert.Equal(1, await Audited(id, "auth.mfa_recovery_code_used"));
        Assert.True(await Told(id, "کد بازیابی"));
        // two clients with the same code at once: one session
        var together = await Task.WhenAll(SignIn("rc_login", codes[1], 4), SignIn("rc_login", codes[1], 5));
        Assert.Equal(1, together.Count(r => r.Status == 200));
        Assert.Equal(8, await Left(id));
    }

    [DbFact]
    public async Task NewCodesTakeTheSecondFactorAndVoidTheOldOnes()
    {
        var id = await app.User("rc_new");
        var (secret, c, old) = await Enrol("rc_new", 6);
        Assert.Equal((400, "code_required"), Short(await c.Send(HttpMethod.Post, "/api/auth/mfa/recovery-codes", new { })));
        Assert.Equal((400, "bad_code"), Short(await c.Send(HttpMethod.Post, "/api/auth/mfa/recovery-codes", new { code = "AAAAA-AAAAA-AAAAA" })));
        Assert.Equal(1, await app.Db.Scalar<int>("select failed_logins from iam.users where id = @id", new { id }));
        var fresh = Codes((await c.PostJson("/api/auth/mfa/recovery-codes", new { code = Totp.Code(secret, DateTime.UtcNow.AddSeconds(30)) }))["codes"]);
        Assert.Equal(10, fresh.Length);
        Assert.Empty(fresh.Intersect(old));
        Assert.Equal(1, await Audited(id, "auth.mfa_recovery_codes_created"));
        Assert.True(await Told(id, "کدهای بازیابی تازه"));
        Assert.Equal(401, (await SignIn("rc_new", old[2], 6)).Status);
        var c2 = app.CookieClient(From(7));
        Assert.Equal(200, await c2.Status(HttpMethod.Post, "/api/auth/login", new { username = "rc_new", password = "Test-Pass-12345", mfaCode = fresh[0] }));
        // a recovery code makes new ones too: whoever holds one can sign in anyway
        Assert.Equal(200, await c2.Status(HttpMethod.Post, "/api/auth/mfa/recovery-codes", new { code = fresh[1] }));
    }

    private static (int, string) Short((int Status, JsonNode? Body) r) => (r.Status, r.Body.Str("code"));

    [DbFact]
    public async Task ALostAppIsReplacedWithoutTheHelpDesk()
    {
        var id = await app.User("rc_lost", levels: [BuiltinLevels.SecurityAdmin]);
        var (oldSecret, otherDevice, codes) = await Enrol("rc_lost", 8);
        await SignInKit.Security(app, s => s.MfaRequired = "admins");
        try
        {
            // the phone is gone: a recovery code signs in
            var c = app.CookieClient(From(9));
            Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/login", new { username = "rc_lost", password = "Test-Pass-12345", mfaCode = codes[0] }));
            // the policy keeps two-step sign-in on: the app is replaced, not switched off (and the code is not used up)
            Assert.Equal(400, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { password = "Test-Pass-12345", code = codes[1] }));
            Assert.Equal(9, await Left(id));
            Assert.Equal((400, "replace_not_started"), Short(await c.Send(HttpMethod.Post, "/api/auth/mfa/replace", new { password = "Test-Pass-12345", code = "123456", proof = codes[1] })));
            var newSecret = (await c.PostJson("/api/auth/mfa/replace/start", new { })).Str("secret");
            Assert.NotEqual(oldSecret, newSecret);
            var now = DateTime.UtcNow;
            // a stolen session without the password binds no app of its own
            Assert.Equal((400, "bad_password"), Short(await c.Send(HttpMethod.Post, "/api/auth/mfa/replace", new { password = "Not-The-Pass-1", code = Totp.Code(newSecret, now), proof = codes[1] })));
            // a wrong code of the new app uses up no recovery code
            Assert.Equal((400, "bad_code"), Short(await c.Send(HttpMethod.Post, "/api/auth/mfa/replace", new { password = "Test-Pass-12345", code = Totp.Code(newSecret, now.AddMinutes(10)), proof = codes[1] })));
            Assert.Equal(9, await Left(id));
            Assert.Equal((400, "bad_proof"), Short(await c.Send(HttpMethod.Post, "/api/auth/mfa/replace", new { password = "Test-Pass-12345", code = Totp.Code(newSecret, now), proof = codes[0] })));
            Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/replace", new { password = "Test-Pass-12345", code = Totp.Code(newSecret, now), proof = codes[1] }));
            Assert.Equal(8, await Left(id));
            Assert.Equal(1, await Audited(id, "auth.mfa_replaced"));
            Assert.True(await Told(id, "برنامهٔ احراز هویت"));
            // the person's other sessions end, this one goes on
            Assert.Equal(401, await otherDevice.Status(HttpMethod.Get, "/api/auth/me"));
            Assert.Equal(200, await c.Status(HttpMethod.Get, "/api/auth/me"));
            // the old app signs in no more; the new one does, but not with the code that proved it
            Assert.Equal(401, (await SignIn("rc_lost", Totp.Code(oldSecret, now.AddSeconds(30)), 10)).Status);
            Assert.Equal(401, (await SignIn("rc_lost", Totp.Code(newSecret, now), 11)).Status);
            Assert.Equal(200, (await SignIn("rc_lost", Totp.Code(newSecret, now.AddSeconds(30)), 12)).Status);
        }
        finally { await SignInKit.Security(app, s => s.MfaRequired = "none"); }
    }

    [DbFact]
    public async Task AWindowsSessionOwingTheCodeFinishesWithARecoveryCode()
    {
        await SignInKit.Directory(app);
        await SignInKit.DirectoryUser(app, "rc_windows");
        var (enrolling, _) = await SignInKit.Windows(app, "BANK\\rc_windows");
        var e = SignInKit.WithSession(app, enrolling);
        var secret = (await e.PostJson("/api/auth/mfa/setup", new { })).Str("secret");
        var codes = Codes((await e.PostJson("/api/auth/mfa/enable", new { code = Totp.Code(secret, DateTime.UtcNow) }))["recoveryCodes"]);

        var (token, passed) = await SignInKit.Windows(app, "BANK\\rc_windows");
        Assert.False(passed);
        var c = SignInKit.WithSession(app, token);
        // codes are made or the app replaced only past the second step
        Assert.Equal(403, await c.Status(HttpMethod.Post, "/api/auth/mfa/recovery-codes", new { code = codes[0] }));
        Assert.Equal(403, await c.Status(HttpMethod.Post, "/api/auth/mfa/replace/start"));
        var verified = await c.Send(HttpMethod.Post, "/api/auth/mfa/verify", new { code = codes[0] });
        Assert.Equal((200, 9), (verified.Status, verified.Body!["recoveryCodesLeft"]!.GetValue<int>()));
        Assert.True((await c.GetJson("/api/auth/me"))["mfaPassed"]!.GetValue<bool>());
        // a directory account has no password here: the old factor alone proves the replacement
        var newSecret = (await c.PostJson("/api/auth/mfa/replace/start", new { })).Str("secret");
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/replace", new { code = Totp.Code(newSecret, DateTime.UtcNow), proof = codes[1] }));
    }

    [DbFact]
    public async Task SwitchingTwoStepOffOrAResetLeavesNoCodes()
    {
        var id = await app.User("rc_off");
        var (_, c, codes) = await Enrol("rc_off", 13);
        // a recovery code switches it off as well (with the password), and the codes go with it
        Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/disable", new { password = "Test-Pass-12345", code = codes[0] }));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.mfa_recovery_codes where user_id = @id", new { id }));
        // the help desk's reset too, and an app waiting to replace the old one with it
        var (_, again, _) = await Enrol("rc_off", 14);
        await again.PostJson("/api/auth/mfa/replace/start", new { });
        await app.User("rc_desk", levels: [BuiltinLevels.HelpDesk]);
        var desk = await app.Login("rc_desk", from: From(15));
        Assert.Equal(200, await desk.Status(HttpMethod.Post, $"/api/admin/users/{id}/reset-mfa"));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.mfa_recovery_codes where user_id = @id", new { id }));
        Assert.Null(await app.Db.Scalar<string?>("select mfa_pending_secret from iam.users where id = @id", new { id }));
    }
}
