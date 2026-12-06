using Raval.Core.Access;
using Raval.Core.Security;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The «admins» two-step policy demands a second factor of everyone who holds — or may come to hold — a right that
/// manages the system, its people or its security, or reads its audit log (<c>Administrators.Is</c>), however they hold
/// it: password and Windows sign-in, the account page, switching it off and API tokens alike.
/// </summary>
public class TwoStepPolicyTests(AdminApp app) : IClassFixture<AdminApp>
{
    private async Task<string> SignInStatus(string username) =>
        (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username, password = "Test-Pass-12345" })).Body.Str("status");

    private async Task Grant(string principalType, Guid principalId, BuiltinLevels.Level level)
    {
        await app.Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
            values (gen_random_uuid(), @root, @principalType, @principalId, @lvl)
            """, new { root = WellKnown.SystemSecurable, principalType, principalId, lvl = level.Id });
        app.Get<AccessService>().InvalidatePrincipals();
        app.Get<AccessService>().InvalidateSecurables();
    }

    [DbFact]
    public async Task TheAdministratorsPolicyCoversEveryPrivilegedRightHoweverItIsHeld()
    {
        await app.User("mp_sec", levels: [BuiltinLevels.SecurityAdmin]);
        await app.User("mp_help", levels: [BuiltinLevels.HelpDesk]);
        await app.User("mp_audit", levels: [BuiltinLevels.Auditor]);
        await app.User("mp_member", levels: [BuiltinLevels.Member]);
        var viaGroup = await app.User("mp_group");
        var group = Guid.CreateVersion7();
        await app.Db.Exec("insert into iam.groups (id, name) values (@group, 'mp operators')", new { group });
        await app.Db.Exec("insert into iam.group_members (group_id, user_id) values (@group, @viaGroup)", new { group, viaGroup });
        await Grant("group", group, BuiltinLevels.Operator);
        // a service account that manages security, and its token made in a session that checked no second factor
        var svc = await app.User("mp_svc", levels: [BuiltinLevels.SecurityAdmin]);
        await app.Db.Exec("update iam.users set is_service = true, password_hash = null where id = @svc", new { svc });
        await app.User("mp_sys", admin: true);
        var sys = await app.Login("mp_sys");
        var token = (await sys.PostJson("/api/admin/api-tokens", new { name = "mp", userId = svc, scopes = new[] { "admin" } })).Str("token");
        Assert.Equal(200, await app.TokenClient(token).Status(HttpMethod.Get, "/api/admin/emergency"));
        // enrolled, signed in with a code: the switch-off is offered while the policy does not demand it
        var secId = await app.User("mp_sec2", levels: [BuiltinLevels.SecurityAdmin]);
        var secret = await SignInKit.EnrolMfa(app, secId);
        var sec2 = app.CookieClient();
        Assert.Equal(200, await sec2.Status(HttpMethod.Post, "/api/auth/login", new { username = "mp_sec2", password = "Test-Pass-12345", mfaCode = Totp.Code(secret, DateTime.UtcNow) }));
        Assert.False((await sec2.GetJson("/api/auth/me"))["mfaRequired"]!.GetValue<bool>());
        // a directory account holding the help desk's level signs in with Windows
        await SignInKit.Directory(app);
        var windows = await SignInKit.DirectoryUser(app, "mp_windows");
        await Grant("user", windows, BuiltinLevels.HelpDesk);
        Assert.True((await SignInKit.Windows(app, "BANK\\mp_windows")).MfaPassed);

        await SignInKit.Security(app, s => s.MfaRequired = "admins");
        try
        {
            foreach (var admin in new[] { "mp_sec", "mp_help", "mp_audit", "mp_group" })
                Assert.True(await SignInStatus(admin) == "mfa_setup_required", admin);
            Assert.Equal("ok", await SignInStatus("mp_member"));
            Assert.False((await SignInKit.Windows(app, "BANK\\mp_windows")).MfaPassed);
            // the account page says so, and the switch-off is refused
            Assert.True((await sec2.GetJson("/api/auth/me"))["mfaRequired"]!.GetValue<bool>());
            var off = await sec2.Send(HttpMethod.Post, "/api/auth/mfa/disable", new { password = "Test-Pass-12345", code = Totp.Code(secret, DateTime.UtcNow.AddSeconds(30)) });
            Assert.Equal(400, off.Status);
            Assert.True(await app.Db.Scalar<bool>("select mfa_enabled from iam.users where id = @secId", new { secId }));
            // the service account's token made without a second factor is refused
            var refused = await app.TokenClient(token).Send(HttpMethod.Get, "/api/admin/emergency");
            Assert.Equal((403, "mfa_required"), (refused.Status, refused.Body.Str("code")));
        }
        finally { await SignInKit.Security(app, s => s.MfaRequired = "none"); }
    }
}
