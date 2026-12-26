using Raval.Core.Auth;
using Raval.Core.Jobs;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The security policy's password rules as people meet them at sign-in and on the change page.</summary>
public class PasswordPolicyTests(AdminApp app) : IClassFixture<AdminApp>
{
    /// <summary>The passwords guessed first, whatever their length and character classes.</summary>
    [Theory]
    [InlineData("Bank@1234567")]        // a common word with digits and symbols around it
    [InlineData("P@ssw0rd2024")]        // letters swapped for look-alike digits and symbols
    [InlineData("Password123!")]
    [InlineData("Qwerty!2024")]         // a keyboard row
    [InlineData("1q2w3e4r5t6y")]        // a keyboard zigzag
    [InlineData("12345678901")]         // only a run of digits
    [InlineData("a1234567890")]         // a letter in front of one
    [InlineData("Aaaaaaaaaa1")]         // one letter repeated
    [InlineData("abcabcabc12")]
    [InlineData("Tehran1403!")]         // a city and a year
    [InlineData("Mohammad@1370")]       // a common name and a birth year
    [InlineData("fhk;12345678")]        // «بانک» typed with the Latin layout
    [InlineData("vlcuf,v1403")]         // «رمزعبور» typed with the Latin layout
    [InlineData("ضصثقفغ12345")]         // «qwerty» typed with the Persian layout
    [InlineData("رمزعبور۱۴۰۳")]         // in Persian, with Persian digits
    public void CommonPasswordsAreRefused(string password) =>
        Assert.NotNull(BannedPasswords.Why(password));

    [Theory]
    [InlineData("Test-Pass-12345")]
    [InlineData("Brand-New-Pass-99")]
    [InlineData("Er#58204715")]
    [InlineData("Kh8#mQz!pL2v")]
    [InlineData("Correct-Horse-Battery-7")]
    [InlineData("گلدان‌آبی۴۸۲۷")]
    public void OrdinaryPasswordsPass(string password) => Assert.Null(BannedPasswords.Why(password));

    /// <summary>Words the organisation bans (its name, its brands) anywhere in a password, in any case, with look-alike
    /// digits, and in either keyboard layout.</summary>
    [Theory]
    [InlineData("M3llat#2024x", true)]
    [InlineData("ilovemellatbank9", true)]
    [InlineData("Lgj#Strong-99", true)]      // «ملت» typed with the Latin layout
    [InlineData("بانک‌ملت-۱۲۳۴", true)]
    [InlineData("Kh8#mQz!pL2v", false)]
    public void WordsTheOrganisationBansAreRefusedAnywhere(string password, bool refused)
    {
        var why = BannedPasswords.Why(password, ["mellat", "ملت"]);
        Assert.Equal(refused, why is not null);
        if (refused) Assert.True(why!.Contains("mellat") || why.Contains("ملت"), why);
    }

    [Fact]
    public void TheLowerCaseRuleAndTheNewSettingsAreChecked()
    {
        var s = new SecuritySettings { PasswordRequireLower = true };
        Assert.Contains("گذرواژه باید حرف کوچک لاتین داشته باشد.", PasswordPolicy.Check("SHOUTING-PASS-73", s));
        Assert.DoesNotContain("گذرواژه باید حرف کوچک لاتین داشته باشد.", PasswordPolicy.Check("Quiet-Pass-73", s));
        Assert.Contains(PasswordPolicy.Check("Bank@1234567", s), e => e.Contains("رایج"));

        // a minimum age as long as the maximum: the password expires before it may be changed
        Assert.Contains("passwordMinAgeDays", new SecuritySettings { PasswordMaxAgeDays = 10, PasswordMinAgeDays = 10 }.Validate().Keys);
        Assert.Contains("passwordHistoryCount", new SecuritySettings { PasswordHistoryCount = 25 }.Validate().Keys);
        Assert.Contains("passwordExpiryWarningDays", new SecuritySettings { PasswordExpiryWarningDays = -1 }.Validate().Keys);
        Assert.Contains("passwordBannedWords", new SecuritySettings { PasswordBannedWords = ["ab"] }.Validate().Keys);
        Assert.Empty(new SecuritySettings { PasswordMaxAgeDays = 90, PasswordMinAgeDays = 1, PasswordBannedWords = ["mellat"] }.Validate());
    }

    private static Task<(int Status, System.Text.Json.Nodes.JsonNode? Body)> Change(HttpClient c, string current, string @new) =>
        c.Send(HttpMethod.Post, "/api/auth/change-password", new { current, @new });

    /// <summary>
    /// A new password repeats neither the current one nor the policy's number of earlier ones — after a change of one's
    /// own, and when an administrator picks a password for someone (each earlier password is kept whoever changed it).
    /// </summary>
    [DbFact]
    public async Task ANewPasswordMayNotRepeatAnEarlierOne()
    {
        await SignInKit.Security(app, s => s.PasswordHistoryCount = 2);
        try
        {
            var id = await app.User("ph_user", password: "Hist-One-Pass-1");
            var c = await app.Login("ph_user", "Hist-One-Pass-1");
            Assert.Equal(200, (await Change(c, "Hist-One-Pass-1", "Hist-Two-Pass-2")).Status);
            Assert.Equal(200, (await Change(c, "Hist-Two-Pass-2", "Hist-Three-Pass-3")).Status);

            // the reported way: the first password back after a change or two
            var back = await Change(c, "Hist-Three-Pass-3", "Hist-One-Pass-1");
            Assert.Equal(422, back.Status);
            Assert.Contains("۲", back.Body!["errors"]!["new"]![0]!.GetValue<string>());
            Assert.Equal(422, (await Change(c, "Hist-Three-Pass-3", "Hist-Two-Pass-2")).Status);
            Assert.Equal(422, (await Change(c, "Hist-Three-Pass-3", "Hist-Three-Pass-3")).Status);
            Assert.Equal(2, await app.Db.Scalar<int>("select count(*) from iam.password_history where user_id = @id", new { id }));

            // an administrator cannot hand back an earlier password either; a fresh one is fine
            await app.User("ph_admin", admin: true);
            var admin = await app.Login("ph_admin");
            Assert.Equal(422, await admin.Status(HttpMethod.Post, $"/api/admin/users/{id}/reset-password", new { password = "Hist-Two-Pass-2" }));
            Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/users/{id}/reset-password", new { password = "Hist-Four-Pass-4" }));

            // a shorter history lets the oldest one back
            await SignInKit.Security(app, s => s.PasswordHistoryCount = 1);
            c = await app.Login("ph_user", "Hist-Four-Pass-4");
            Assert.Equal(422, (await Change(c, "Hist-Four-Pass-4", "Hist-Three-Pass-3")).Status);
            Assert.Equal(200, (await Change(c, "Hist-Four-Pass-4", "Hist-Two-Pass-2")).Status);
        }
        finally { await SignInKit.Security(app, s => s.PasswordHistoryCount = 5); }
    }

    /// <summary>The minimum age holds back a change of one's own password, never a password one must change.</summary>
    [DbFact]
    public async Task APasswordChangedTooRecentlyWaitsForTheMinimumAge()
    {
        await SignInKit.Security(app, s => s.PasswordMinAgeDays = 2);
        try
        {
            var id = await app.User("pa_user", password: "Age-One-Pass-1");
            await app.Db.Exec("update iam.users set password_changed_at = now() - interval '3 days' where id = @id", new { id });
            var c = await app.Login("pa_user", "Age-One-Pass-1");
            Assert.Equal(200, (await Change(c, "Age-One-Pass-1", "Age-Two-Pass-2")).Status);

            var early = await Change(c, "Age-Two-Pass-2", "Age-Three-Pass-3");
            Assert.Equal(400, early.Status);
            Assert.Equal("password_min_age", early.Body.Str("code"));

            // a password that must be changed (an administrator's reset, an expired one) is not held back
            await app.Db.Exec("update iam.users set must_change_password = true where id = @id", new { id });
            c = await app.Login("pa_user", "Age-Two-Pass-2");
            Assert.Equal(200, (await Change(c, "Age-Two-Pass-2", "Age-Three-Pass-3")).Status);
        }
        finally { await SignInKit.Security(app, s => s.PasswordMinAgeDays = 0); }
    }

    /// <summary>
    /// With a maximum age, people whose password expires within the warning days are told once per password (a
    /// notification, delivered as their preferences say) and their account page shows when; others are not.
    /// </summary>
    [DbFact]
    public async Task PeopleAreToldBeforeTheirPasswordExpires()
    {
        await SignInKit.Security(app, s => { s.PasswordMaxAgeDays = 30; s.PasswordExpiryWarningDays = 14; });
        try
        {
            var soon = await app.User("pe_soon", password: "Soon-Pass-1234");
            await app.Db.Exec("update iam.users set password_changed_at = now() - interval '20 days' where id = @soon", new { soon });
            var later = await app.User("pe_later", password: "Later-Pass-1234");
            await app.Db.Exec("update iam.users set password_changed_at = now() - interval '5 days' where id = @later", new { later });

            var me = await (await app.Login("pe_soon", "Soon-Pass-1234")).GetJson("/api/auth/me");
            var expires = me["passwordExpiresAt"]!.GetValue<DateTime>();
            Assert.InRange((expires - DateTime.UtcNow).TotalDays, 9.9, 10.1);
            Assert.Null((await (await app.Login("pe_later", "Later-Pass-1234")).GetJson("/api/auth/me"))["passwordExpiresAt"]);

            async Task<int> Notices(Guid id) =>
                await app.Db.Scalar<int>("select count(*) from core.notifications where user_id = @id and kind = 'security.password_expiry'", new { id });
            async Task Run() =>
                Assert.Equal("done", (await app.WaitJob(await app.Get<JobQueue>().Enqueue(Lanes.System, PasswordExpiryJob.KindName, new { }))).Status);
            await Run();
            Assert.Equal((1, 0), (await Notices(soon), await Notices(later)));
            await Run();
            Assert.Equal(1, await Notices(soon)); // once per password

            // a later password (set after that notice) is told again when its own end comes near
            await app.Db.Exec("""
                update iam.users set password_expiry_noticed_at = now() - interval '25 days', password_changed_at = now() - interval '18 days'
                where id = @soon
                """, new { soon });
            await Run();
            Assert.Equal(2, await Notices(soon));
        }
        finally { await SignInKit.Security(app, s => { s.PasswordMaxAgeDays = 0; s.PasswordExpiryWarningDays = 14; }); }
    }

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
