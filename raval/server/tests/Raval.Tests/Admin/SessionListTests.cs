using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>Session lists and counts show only sessions that still work: one past the idle limit is gone, as sign-in
/// already treats it. The CSRF exemption belongs to requests an API token authenticated, not to any Bearer header.</summary>
public class SessionListTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task ASessionEndedByIdlingIsNeitherListedNorCounted()
    {
        await app.User("sl_admin", levels: [BuiltinLevels.SecurityAdmin]);
        var admin = await app.Login("sl_admin");
        var id = await app.User("sl_user");
        var idle = await app.Login("sl_user");
        var live = await app.Login("sl_user");
        // the first session idles three hours (the policy's limit is an hour)
        await app.Db.Exec("""
            update iam.sessions set last_seen_at = now() - interval '3 hours'
            where id = (select id from iam.sessions where user_id = @id order by created_at limit 1)
            """, new { id });

        Assert.Single((await live.GetJson("/api/auth/sessions")).AsArray());
        Assert.Equal(1, (await admin.GetJson($"/api/admin/sessions?userId={id}"))["total"]!.GetValue<int>());
        Assert.Equal(1, (await admin.GetJson($"/api/admin/users/{id}"))["activeSessions"]!.GetValue<int>());
    }
}
