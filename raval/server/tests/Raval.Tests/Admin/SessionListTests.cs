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

    [DbFact]
    public async Task OnlyARequestItsApiTokenAuthenticatedSkipsTheCsrfHeader()
    {
        await app.User("sl_csrf");
        var c = await app.Login("sl_csrf");
        c.DefaultRequestHeaders.Remove("X-Raval-Request");
        // the reported way: the session cookie with a junk "Authorization: Bearer"
        using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/notifications/read-all"))
        {
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer not-a-token");
            var r = await c.SendAsync(req);
            Assert.Equal(403, (int)r.StatusCode);
            Assert.Equal("csrf", System.Text.Json.Nodes.JsonNode.Parse(await r.Content.ReadAsStringAsync()).Str("code"));
        }
        Assert.Equal(403, await c.Status(HttpMethod.Post, "/api/notifications/read-all"));
        // an unknown token without a session is still simply not signed in
        var anonymous = app.TokenClient("rv_unknown");
        Assert.Equal(401, await anonymous.Status(HttpMethod.Post, "/api/notifications/read-all"));
    }
}
