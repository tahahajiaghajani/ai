using System.Net;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// API tokens held to the sign-in policy, as people are: explicit scopes and a lifetime within the policy's cap, the
/// network allow list and the token's own networks on every request, two-step sign-in only when the session that made
/// the token checked a second factor (and the policy lets tokens carry it), rotation, and a notice before one expires.
/// </summary>
public class ApiTokenPolicyTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly IPAddress Office = IPAddress.Parse("10.20.0.5");
    private static readonly IPAddress Branch = IPAddress.Parse("10.30.1.7");
    private static readonly IPAddress Outside = IPAddress.Parse("192.168.50.9");

    private Task<bool> CarriesMfa(string id) => app.Db.Scalar<bool>("select mfa_verified from iam.api_tokens where id = @id::uuid", new { id });

    [DbFact]
    public async Task ATokenNeedsScopesAndALifetimeWithinThePolicysCap()
    {
        await app.User("tp_scopes", admin: true);
        var c = await app.Login("tp_scopes");

        var unscoped = await c.Send(HttpMethod.Post, "/api/me/api-tokens", new { name = "همه‌چیز" });
        Assert.Equal(422, unscoped.Status);
        Assert.NotNull(unscoped.Body?["errors"]?["scopes"]);

        // no date: the default lifetime; past the cap: refused
        var made = await c.PostJson("/api/me/api-tokens", new { name = "گزارش‌ها", scopes = new[] { "reports" } });
        var lifetime = await app.Db.Scalar<double>("select extract(epoch from expires_at - created_at) / 86400 from iam.api_tokens where id = @id::uuid", new { id = made.Str("id") });
        Assert.InRange(lifetime, 89.9, 90.1);
        Assert.Equal(422, await c.Status(HttpMethod.Post, "/api/me/api-tokens", new { name = "دراز", scopes = new[] { "reports" }, expiresAt = DateTime.UtcNow.AddDays(400) }));

        // the cap is a security setting: every token expires, within a year
        async Task<int> Save(int defaultDays, int maxDays) => (await c.Send(HttpMethod.Put, "/api/admin/settings/identity",
            new { accessRequestsEnabled = true, apiTokenDefaultDays = defaultDays, apiTokenMaxDays = maxDays, apiTokenExpiryWarningDays = 7 })).Status;
        Assert.Equal(422, await Save(90, 0));
        Assert.Equal(422, await Save(90, 400));
        Assert.Equal(422, await Save(90, 30));
        Assert.Equal(200, await Save(30, 30));
        try
        {
            Assert.Equal(422, await c.Status(HttpMethod.Post, "/api/me/api-tokens", new { name = "دوماهه", scopes = new[] { "reports" }, expiresAt = DateTime.UtcNow.AddDays(60) }));
            Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/me/api-tokens", new { name = "یک‌ماهه", scopes = new[] { "reports" }, expiresAt = DateTime.UtcNow.AddDays(29) }));
        }
        finally { Assert.Equal(200, await Save(90, 365)); }

        // a token made before scopes were required reaches nothing but its own state, and says why
        var ownerId = await app.Db.Scalar<Guid>("select id from iam.users where username = 'tp_scopes'");
        var old = "rv_" + Tokens.New();
        await app.Db.Exec("insert into iam.api_tokens (id, user_id, name, token_hash, expires_at) values (gen_random_uuid(), @ownerId, 'قدیمی', @hash, now() + interval '1 day')",
            new { ownerId, hash = Tokens.Sha256(old) });
        var refused = await app.TokenClient(old).Send(HttpMethod.Get, "/api/workspaces");
        Assert.Equal(403, refused.Status);
        Assert.Equal("token_scope", refused.Body.Str("code"));
        Assert.Contains("دامنه‌ای ندارد", refused.Body.Str("title"));
        Assert.Equal("tp_scopes", (await app.TokenClient(old).GetJson("/api/auth/me"))["user"].Str("username"));
    }

    [DbFact]
    public async Task ATokenIsUsedOnlyFromWhereThePolicyAndItsOwnNetworksAllow()
    {
        await app.User("tp_net", admin: true);
        var c = await app.Login("tp_net");
        var anywhere = (await c.PostJson("/api/me/api-tokens", new { name = "همه‌جا", scopes = new[] { "workspaces" } })).Str("token");
        var made = await c.PostJson("/api/me/api-tokens", new { name = "شعبه", scopes = new[] { "workspaces" }, allowedNetworks = new[] { "10.30.1.0/24", " 10.30.2.9 " } });
        var branch = made.Str("token");
        Assert.Equal(["10.30.1.0/24", "10.30.2.9/32"], (await app.Db.Scalar<string[]>("select allowed_networks from iam.api_tokens where id = @id::uuid", new { id = made.Str("id") }))!);
        var unreadable = await c.Send(HttpMethod.Post, "/api/me/api-tokens", new { name = "x", scopes = new[] { "workspaces" }, allowedNetworks = new[] { "10.30.1.0/33" } });
        Assert.Equal(422, unreadable.Status);
        Assert.NotNull(unreadable.Body?["errors"]?["allowedNetworks"]);

        // the token's own networks: nowhere else, not even the server itself
        Assert.Equal(200, await app.TokenClient(branch, Branch).Status(HttpMethod.Get, "/api/workspaces"));
        var elsewhere = await app.TokenClient(branch, Office).Send(HttpMethod.Get, "/api/workspaces");
        Assert.Equal(403, elsewhere.Status);
        Assert.Equal("network_not_allowed", elsewhere.Body.Str("code"));
        Assert.Equal(403, await app.TokenClient(branch, IPAddress.Loopback).Status(HttpMethod.Get, "/api/workspaces"));
        Assert.Equal(403, await app.TokenClient(branch).Status(HttpMethod.Get, "/api/workspaces")); // no address known

        // the policy's allow list holds for every request of a token (which never signs in), and both lists apply
        await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);
        try
        {
            Assert.Equal(200, await app.TokenClient(anywhere, Office).Status(HttpMethod.Get, "/api/workspaces"));
            Assert.Equal(403, await app.TokenClient(anywhere, Outside).Status(HttpMethod.Get, "/api/workspaces"));
            Assert.Equal(403, await app.TokenClient(branch, Branch).Status(HttpMethod.Get, "/api/workspaces"));
            // signing in from the refused address is not what a token is told to do: it is told why
            Assert.Equal("network_not_allowed", (await app.TokenClient(anywhere, Outside).Send(HttpMethod.Get, "/api/auth/me")).Body.Str("code"));
        }
        finally { await SignInKit.Security(app, s => s.IpAllowList = []); }
        Assert.Equal(200, await app.TokenClient(anywhere, Outside).Status(HttpMethod.Get, "/api/workspaces"));
    }

    [DbFact]
    public async Task ATokenCarriesTwoStepSignInOnlyFromASessionThatCheckedIt()
    {
        var id = await app.User("tp_mfa", admin: true);
        var plain = await app.Login("tp_mfa");
        var before = await plain.PostJson("/api/me/api-tokens", new { name = "بی‌دومرحله", scopes = new[] { "workspaces" } });
        Assert.False(await CarriesMfa(before.Str("id")));
        Assert.Equal(200, await app.TokenClient(before.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));

        await SignInKit.Security(app, s => s.MfaRequired = "all");
        try
        {
            // the policy now demands it of the owner: the token made without it reaches only its own state
            var refused = await app.TokenClient(before.Str("token")).Send(HttpMethod.Get, "/api/workspaces");
            Assert.Equal(403, refused.Status);
            Assert.Equal("mfa_required", refused.Body.Str("code"));
            Assert.False((await app.TokenClient(before.Str("token")).GetJson("/api/auth/me"))["mfaPassed"]!.GetValue<bool>());

            // signed in with a code: a token made in that session carries it
            var secret = await SignInKit.EnrolMfa(app, id);
            var verified = app.CookieClient();
            Assert.Equal(200, (await verified.Send(HttpMethod.Post, "/api/auth/login",
                new { username = "tp_mfa", password = "Test-Pass-12345", mfaCode = Totp.Code(secret, DateTime.UtcNow) })).Status);
            var after = await verified.PostJson("/api/me/api-tokens", new { name = "با دومرحله", scopes = new[] { "workspaces", "admin" } });
            Assert.True(await CarriesMfa(after.Str("id")));
            Assert.Equal(200, await app.TokenClient(after.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));

            // a service account's token: from the verified session it carries it, through another token never
            var svc = (await verified.PostJson("/api/admin/users", new { username = "tp.svc", displayName = "سامانهٔ نمونه", isService = true })).Str("id");
            var fromSession = await verified.PostJson("/api/admin/api-tokens", new { name = "از نشست", userId = svc, scopes = new[] { "workspaces" } });
            var fromToken = await app.TokenClient(after.Str("token")).PostJson("/api/admin/api-tokens", new { name = "از توکن", userId = svc, scopes = new[] { "workspaces" } });
            Assert.True(await CarriesMfa(fromSession.Str("id")));
            Assert.False(await CarriesMfa(fromToken.Str("id")));
            Assert.Equal(200, await app.TokenClient(fromSession.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));
            Assert.Equal(403, await app.TokenClient(fromToken.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));

            // the policy can refuse tokens in place of two-step sign-in altogether
            await SignInKit.Security(app, s => s.ApiTokensCarryMfa = false);
            Assert.Equal(403, await app.TokenClient(after.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));
            Assert.Equal(403, await app.TokenClient(fromSession.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));
        }
        finally { await SignInKit.Security(app, s => { s.MfaRequired = "none"; s.ApiTokensCarryMfa = true; }); }
        Assert.Equal(200, await app.TokenClient(before.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));
    }

    [DbFact]
    public async Task ATokenIsRotatedAndItsKeeperToldBeforeItExpires()
    {
        var ownerId = await app.User("tp_rotate", admin: true);
        var c = await app.Login("tp_rotate");
        var made = await c.PostJson("/api/me/api-tokens", new
        {
            name = "همگام‌سازی", scopes = new[] { "workspaces", "read" }, allowedNetworks = new[] { "10.30.1.0/24" }, expiresAt = DateTime.UtcNow.AddDays(30),
        });
        var rotated = await c.PostJson($"/api/me/api-tokens/{made.Str("id")}/rotate", new { });
        Assert.NotEqual(made.Str("token"), rotated.Str("token"));
        Assert.Equal(401, await app.TokenClient(made.Str("token"), Branch).Status(HttpMethod.Get, "/api/workspaces"));
        Assert.Equal(200, await app.TokenClient(rotated.Str("token"), Branch).Status(HttpMethod.Get, "/api/workspaces"));
        var copy = await app.Db.One<(string Name, string[] Scopes, string[] AllowedNetworks, double Days)>("""
            select name, scopes, allowed_networks, extract(epoch from expires_at - created_at) / 86400 from iam.api_tokens where id = @id::uuid
            """, new { id = rotated.Str("id") });
        Assert.Equal("همگام‌سازی", copy.Name);
        Assert.Equal(["workspaces", "read"], copy.Scopes);
        Assert.Equal(["10.30.1.0/24"], copy.AllowedNetworks);
        Assert.InRange(copy.Days, 29.9, 31.1);
        Assert.Equal(Guid.Parse(rotated.Str("id")), await app.Db.Scalar<Guid>("select replaced_by from iam.api_tokens where id = @id::uuid", new { id = made.Str("id") }));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'api_token.rotated' and object_id = @id)", new { id = rotated.Str("id") }));
        // a revoked token is made anew; someone else's is not theirs to rotate
        Assert.Equal(409, await c.Status(HttpMethod.Post, $"/api/me/api-tokens/{made.Str("id")}/rotate"));
        await app.User("tp_other", admin: true);
        Assert.Equal(403, await (await app.Login("tp_other")).Status(HttpMethod.Post, $"/api/me/api-tokens/{rotated.Str("id")}/rotate"));

        // within the warning days: the owner, and for a service account's token whoever made it, are told once
        var svc = (await c.PostJson("/api/admin/users", new { username = "tp.rotate.svc", displayName = "سامانهٔ گزارش", isService = true })).Str("id");
        var svcToken = await c.PostJson("/api/admin/api-tokens", new { name = "گزارش شبانه", userId = svc, scopes = new[] { "reports" } });
        var later = await c.PostJson("/api/me/api-tokens", new { name = "دیرتر", scopes = new[] { "reports" } });
        await app.Db.Exec("update iam.api_tokens set expires_at = now() + interval '3 days' where id = any(@ids::uuid[])",
            new { ids = new[] { rotated.Str("id"), svcToken.Str("id") } });
        async Task Run() =>
            Assert.Equal("done", (await app.WaitJob(await app.Get<JobQueue>().Enqueue(Lanes.System, ApiTokenExpiryJob.KindName, new { }))).Status);
        async Task<List<string>> Notices() => [.. await app.Db.Query<string>(
            "select link from core.notifications where user_id = @ownerId and kind = 'security.api_token_expiry' order by link", new { ownerId })];
        await Run();
        Assert.Equal(["/admin/security?tab=tokens", "/my-access?tab=tokens"], await Notices());
        await Run();
        Assert.Equal(2, (await Notices()).Count);
        Assert.Null(await app.Db.Scalar<DateTime?>("select expiry_noticed_at from iam.api_tokens where id = @id::uuid", new { id = later.Str("id") }));
    }

    /// <summary>Every token expires within the cap — also one made while a token's lifetime had no cap, with a date years
    /// ahead (0521 gave a lifetime only to the tokens without one). The upgrade brings it within the cap in force, from
    /// now (its owner is told before it ends, as of any token); tokens within it, and ended ones, stay as they are.</summary>
    [DbFact]
    public async Task ATokenMadeBeforeTheCapWithADateYearsAheadIsBroughtWithinIt()
    {
        var ownerId = await app.User("tp_legacy");
        async Task<(string Token, Guid Id)> Made(string name, string expires, string revoked = "null")
        {
            var (token, id) = ("rv_" + Tokens.New(), Guid.CreateVersion7());
            await app.Db.Exec($"""
                insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, revoked_at, created_by, created_at)
                values (@id, @ownerId, @name, @hash, array['workspaces'], {expires}, {revoked}, @ownerId, now() - interval '400 days')
                """, new { id, ownerId, name, hash = Tokens.Sha256(token) });
            return (token, id);
        }
        Task<double> DaysLeft(Guid id) => app.Db.Scalar<double>("select extract(epoch from expires_at - now()) / 86400 from iam.api_tokens where id = @id", new { id });
        var upgrade = Migrator.Embedded().Single(m => m.Name == "0524_identity_api_token_cap.sql");

        var far = await Made("ده‌ساله", "now() + interval '3650 days'");
        var near = await Made("یک‌ماهه", "now() + interval '30 days'");
        var ended = await Made("باطل‌شده", "now() + interval '3650 days'", "now() - interval '1 day'");
        Assert.Equal(200, await app.TokenClient(far.Token).Status(HttpMethod.Get, "/api/workspaces"));
        await app.Db.Exec(upgrade.Sql);
        Assert.InRange(await DaysLeft(far.Id), 364.9, 365.1);
        Assert.InRange(await DaysLeft(near.Id), 29.9, 30.1);
        Assert.True(await DaysLeft(ended.Id) > 3600);
        Assert.Equal(200, await app.TokenClient(far.Token).Status(HttpMethod.Get, "/api/workspaces"));

        // a shorter cap in force is the cap; and run once more, nothing is left to change
        var settings = app.Get<SettingsService>();
        await settings.Update<IdentitySettings>(s => { s.ApiTokenMaxDays = 20; s.ApiTokenDefaultDays = 20; }, null);
        try
        {
            await app.Db.Exec(upgrade.Sql);
            Assert.InRange(await DaysLeft(far.Id), 19.9, 20.1);
            Assert.InRange(await DaysLeft(near.Id), 19.9, 20.1);
            await app.Db.Exec("update iam.api_tokens set expires_at = expires_at - interval '1 day' where id = @id", new { id = far.Id });
            await app.Db.Exec(upgrade.Sql);
            Assert.InRange(await DaysLeft(far.Id), 18.9, 19.1);
        }
        finally { await settings.Update<IdentitySettings>(s => { s.ApiTokenMaxDays = 365; s.ApiTokenDefaultDays = 90; }, null); }
    }
}
