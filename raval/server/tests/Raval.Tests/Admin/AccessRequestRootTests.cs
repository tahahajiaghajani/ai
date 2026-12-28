using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>Requests for global levels on the system root go to the people who can grant them there, and those people can
/// see and decide them (security administrators within their own rights, system administrators any).</summary>
public class AccessRequestRootTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    [DbFact]
    public async Task SecurityAdministratorsDecideTheRootRequestsTheyAreAskedAbout()
    {
        var sysId = await app.User("aq_sys", admin: true);
        var sys = await app.Login("aq_sys");
        var secId = await app.User("aq_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("aq_sec");
        var reqId = await app.User("aq_req");
        var requester = await app.Login("aq_req");
        var access = app.Get<AccessService>();
        async Task<bool> Notified(Guid user, string request) => await app.Db.Scalar<bool>(
            "select exists(select 1 from core.notifications where user_id = @user and kind = 'access.request' and data->>'request' = @request)", new { user, request });
        async Task<bool> Listed(HttpClient c, string request) =>
            (await c.GetJson("/api/access-requests?box=approvals")).AsArray().Any(r => r!.Str("id") == request);

        // the reported way: «پشتیبان کاربران» on the root, within the security administrator's own rights
        var deskBody = await requester.PostJson("/api/access-requests", new { securableId = Root, permissionLevelId = BuiltinLevels.HelpDesk.Id, reason = "پشتیبانی شعبه" });
        var desk = deskBody.Str("id");
        Assert.True(desk.Length > 0, deskBody.ToJsonString());
        Assert.True(await Notified(secId, desk));
        Assert.True(await Listed(sec, desk));
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/access-requests/{desk}/approve", new { }));
        access.InvalidatePrincipals();
        Assert.True((await access.EffectiveFor(reqId, Root)).Has(Perm.ResetPasswords));

        // a level beyond the security administrator's rights goes to a system administrator only
        var all = (await requester.PostJson("/api/access-requests", new { securableId = Root, permissionLevelId = BuiltinLevels.SystemAdmin.Id, reason = "همه چیز" })).Str("id");
        Assert.False(await Notified(secId, all));
        Assert.True(await Notified(sysId, all));
        Assert.False(await Listed(sec, all));
        Assert.True(await Listed(sys, all));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/access-requests/{all}/approve", new { }));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/access-requests/{all}/reject", new { note = "نیاز نیست" }));
    }
}
