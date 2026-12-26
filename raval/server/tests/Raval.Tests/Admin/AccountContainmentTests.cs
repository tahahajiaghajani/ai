using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>Privilege containment covers every account-security action: nobody ends the sessions of, or unlocks, an
/// account that holds global rights they do not hold (as for reset password, reset two-step, disable and delete).</summary>
public class AccountContainmentTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task SessionsAndLocksOfAMorePrivilegedAccountAreNotOthersToTouch()
    {
        var adminId = await app.User("ac_admin", admin: true);
        var admin = await app.Login("ac_admin");
        await app.User("ac_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("ac_sec");
        await app.User("ac_desk", levels: [BuiltinLevels.HelpDesk]);
        var desk = await app.Login("ac_desk");
        var plainId = await app.User("ac_plain");

        // the reported ways: «بستن نشست‌ها» on the system administrator, and «بستن» on one of their sessions
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/users/{adminId}/revoke-sessions"));
        var sid = (await sec.GetJson($"/api/admin/sessions?userId={adminId}"))["items"]![0].Str("id");
        Assert.Equal(403, await sec.Status(HttpMethod.Delete, $"/api/admin/sessions/{sid}"));
        Assert.Equal(200, await admin.Status(HttpMethod.Get, "/api/auth/me"));

        // a help-desk operator clears no system administrator's lock between password guesses
        await app.Db.Exec("update iam.users set locked_until = now() + interval '10 minutes' where id = @adminId", new { adminId });
        Assert.Equal(403, await desk.Status(HttpMethod.Post, $"/api/admin/users/{adminId}/unlock"));
        Assert.True(await app.Db.Scalar<bool>("select locked_until > now() from iam.users where id = @adminId", new { adminId }));

        // on an account within their rights the same actions work
        await app.Db.Exec("update iam.users set locked_until = now() + interval '10 minutes' where id = @plainId", new { plainId });
        Assert.Equal(200, await desk.Status(HttpMethod.Post, $"/api/admin/users/{plainId}/unlock"));
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/users/{plainId}/revoke-sessions"));
        Assert.Equal(200, await admin.Status(HttpMethod.Delete, $"/api/admin/sessions/{(await admin.GetJson($"/api/admin/sessions?userId={adminId}"))["items"]![0].Str("id")}"));
    }
}
