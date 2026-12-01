using Raval.Core.Security;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The security policy's password rules as people meet them at sign-in and on the change page.</summary>
public class PasswordPolicyTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task AnExpiredPasswordMustBeChangedAtSignIn()
    {
        await SignInKit.Security(app, s => s.PasswordMaxAgeDays = 30);
        try
        {
            var id = await app.User("pp_old", password: "Old-Pass-1234");
            await app.Db.Exec("update iam.users set password_changed_at = now() - interval '120 days' where id = @id", new { id });
            var fresh = await app.User("pp_fresh", password: "Fresh-Pass-1234");
            await app.Db.Exec("update iam.users set password_changed_at = now() - interval '5 days' where id = @fresh", new { fresh });

            // the reported way: a password older than the policy allows signs straight into the app
            var c = await app.Login("pp_old", "Old-Pass-1234");
            Assert.True((await c.GetJson("/api/auth/me"))["user"]!["mustChangePassword"]!.GetValue<bool>());
            Assert.Equal(403, await c.Status(HttpMethod.Get, "/api/notifications"));
            Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'auth.password_expired' and object_id = @id)", new { id = id.ToString() }));
            var f = await app.Login("pp_fresh", "Fresh-Pass-1234");
            Assert.False((await f.GetJson("/api/auth/me"))["user"]!["mustChangePassword"]!.GetValue<bool>());

            // a new password ends the demand
            Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/change-password", new { current = "Old-Pass-1234", @new = "Brand-New-Pass-99" }));
            Assert.Equal(200, await c.Status(HttpMethod.Get, "/api/notifications"));
        }
        finally { await SignInKit.Security(app, s => s.PasswordMaxAgeDays = 0); }
    }

    [DbFact]
    public async Task AWrongTwoStepCodeIsCalledOneAndStillCounts()
    {
        var id = await app.User("pp_code", password: "Code-Pass-1234");
        var secret = await SignInKit.EnrolMfa(app, id);
        var wrong = Totp.Code(secret, DateTime.UtcNow.AddMinutes(30));
        var r = await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "pp_code", password = "Code-Pass-1234", mfaCode = wrong });
        Assert.Equal(401, r.Status);
        Assert.Equal("کد ورود دومرحله‌ای درست نیست.", r.Body.Str("title"));
        Assert.Equal(1, await app.Db.Scalar<int>("select failed_logins from iam.users where id = @id", new { id }));
        // a wrong password is still the generic answer
        var p = await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "pp_code", password = "Wrong-Pass-1234", mfaCode = wrong });
        Assert.Equal("نام کاربری یا گذرواژه درست نیست.", p.Body.Str("title"));
    }

    [DbFact]
    public async Task ThePolicyMessageWritesItsNumberInPersianDigits()
    {
        await app.User("pp_digits", password: "Digits-Pass-1234");
        var c = await app.Login("pp_digits", "Digits-Pass-1234");
        var r = await c.Send(HttpMethod.Post, "/api/auth/change-password", new { current = "Digits-Pass-1234", @new = "short1" });
        Assert.Equal(422, r.Status);
        Assert.Contains("گذرواژه باید دست‌کم ۱۰ نویسه باشد.", r.Body!["errors"]!["new"]!.AsArray().Select(x => x!.GetValue<string>()));
    }
}
