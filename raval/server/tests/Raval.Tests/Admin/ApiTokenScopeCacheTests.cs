using Raval.Core.Security;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The scope cache keeps a token's scopes for 30 seconds, and a revocation that overtakes a scope read can leave the old
/// scopes in it (the read stores after the revocation cleared the cache). That gives a revoked token nothing: scopes only
/// narrow a request, and authentication reads the token row on every request, so a revoked token signs nobody in
/// whatever the cache still holds. (Scopes are written only when a token is created: no change can narrow them later.)
/// </summary>
public class ApiTokenScopeCacheTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task ARevokedTokenSignsNobodyInWhateverScopesTheCacheStillHolds()
    {
        await app.User("tc_owner", admin: true);
        var owner = await app.Login("tc_owner");
        var svc = await app.User("tc.svc");
        await app.Db.Exec("update iam.users set is_service = true, password_hash = null where id = @svc", new { svc });
        var created = await owner.PostJson("/api/admin/api-tokens", new { name = "خواندنی", userId = svc, scopes = new[] { "read" } });
        var token = created.Str("token");
        var client = app.TokenClient(token);
        var cache = app.Get<ApiTokenScopeCache>();
        Assert.Equal(200, await client.Status(HttpMethod.Get, "/api/me/delegations"));
        Assert.Equal(["read"], (await cache.Scopes(Tokens.Sha256(token), default))!);

        // the state a revocation leaves when a scope read overtook it: revoked, the old scopes still cached
        await app.Db.Exec("update iam.api_tokens set revoked_at = now() where id = @id::uuid", new { id = created.Str("id") });
        Assert.Equal(["read"], (await cache.Scopes(Tokens.Sha256(token), default))!);

        // what the scopes allow is refused as not signed in, and what they do not allow is refused by them
        Assert.Equal(401, await client.Status(HttpMethod.Get, "/api/me/delegations"));
        Assert.Equal(401, await client.Status(HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(403, await client.Status(HttpMethod.Post, "/api/me/delegations", new { toUserId = Guid.NewGuid(), validTo = DateTime.UtcNow.AddDays(1) }));
    }
}
