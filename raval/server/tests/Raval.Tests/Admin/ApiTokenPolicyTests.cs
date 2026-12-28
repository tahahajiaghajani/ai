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
        var svc = await ServiceAccount("tp.scopes.svc");

        var unscoped = await c.Send(HttpMethod.Post, "/api/admin/api-tokens", new { name = "همه‌چیز", userId = svc });
        Assert.Equal(422, unscoped.Status);
        Assert.NotNull(unscoped.Body?["errors"]?["scopes"]);

        // no date: the default lifetime; past the cap: refused
        var made = await c.PostJson("/api/admin/api-tokens", new { name = "گزارش‌ها", userId = svc, scopes = new[] { "reports" } });
        var lifetime = await app.Db.Scalar<double>("select extract(epoch from expires_at - created_at) / 86400 from iam.api_tokens where id = @id::uuid", new { id = made.Str("id") });
        Assert.InRange(lifetime, 89.9, 90.1);
        Assert.Equal(422, await c.Status(HttpMethod.Post, "/api/admin/api-tokens", new { name = "دراز", userId = svc, scopes = new[] { "reports" }, expiresAt = DateTime.UtcNow.AddDays(400) }));

        // the cap is a security setting: every token expires, within a year
        async Task<int> Save(int defaultDays, int maxDays) => (await c.Send(HttpMethod.Put, "/api/admin/settings/identity",
            new { accessRequestsEnabled = true, apiTokenDefaultDays = defaultDays, apiTokenMaxDays = maxDays, apiTokenExpiryWarningDays = 7 })).Status;
        Assert.Equal(422, await Save(90, 0));
        Assert.Equal(422, await Save(90, 400));
        Assert.Equal(422, await Save(90, 30));
        Assert.Equal(200, await Save(30, 30));
        try
        {
            Assert.Equal(422, await c.Status(HttpMethod.Post, "/api/admin/api-tokens", new { name = "دوماهه", userId = svc, scopes = new[] { "reports" }, expiresAt = DateTime.UtcNow.AddDays(60) }));
            Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/admin/api-tokens", new { name = "یک‌ماهه", userId = svc, scopes = new[] { "reports" }, expiresAt = DateTime.UtcNow.AddDays(29) }));
        }
        finally { Assert.Equal(200, await Save(90, 365)); }

        // a token made before scopes were required reaches nothing but its own state, and says why
        var old = "rv_" + Tokens.New();
        await app.Db.Exec("insert into iam.api_tokens (id, user_id, name, token_hash, expires_at) values (gen_random_uuid(), @svc, 'قدیمی', @hash, now() + interval '1 day')",
            new { svc, hash = Tokens.Sha256(old) });
        var refused = await app.TokenClient(old).Send(HttpMethod.Get, "/api/workspaces");
        Assert.Equal(403, refused.Status);
        Assert.Equal("token_scope", refused.Body.Str("code"));
        Assert.Contains("دامنه‌ای ندارد", refused.Body.Str("title"));
        Assert.Equal("tp.scopes.svc", (await app.TokenClient(old).GetJson("/api/auth/me"))["user"].Str("username"));
    }

    [DbFact]
    public async Task ATokenIsUsedOnlyFromWhereThePolicyAndItsOwnNetworksAllow()
    {
        await app.User("tp_net", admin: true);
        var c = await app.Login("tp_net");
        var svc = await ServiceAccount("tp.net.svc");
        var anywhere = (await c.PostJson("/api/admin/api-tokens", new { name = "همه‌جا", userId = svc, scopes = new[] { "workspaces" } })).Str("token");
        var made = await c.PostJson("/api/admin/api-tokens", new { name = "شعبه", userId = svc, scopes = new[] { "workspaces" }, allowedNetworks = new[] { "10.30.1.0/24", " 10.30.2.9 " } });
        var branch = made.Str("token");
        Assert.Equal(["10.30.1.0/24", "10.30.2.9/32"], (await app.Db.Scalar<string[]>("select allowed_networks from iam.api_tokens where id = @id::uuid", new { id = made.Str("id") }))!);
        var unreadable = await c.Send(HttpMethod.Post, "/api/admin/api-tokens", new { name = "x", userId = svc, scopes = new[] { "workspaces" }, allowedNetworks = new[] { "10.30.1.0/33" } });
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
        // a service account that manages integrations: what its token could make, if a token made tokens
        var svc = await ServiceAccount("tp.mfa.svc", admin: true);
        var before = await plain.PostJson("/api/admin/api-tokens", new { name = "بی‌دومرحله", userId = svc, scopes = new[] { "workspaces" } });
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
            var after = await verified.PostJson("/api/admin/api-tokens", new { name = "با دومرحله", userId = svc, scopes = new[] { "workspaces", "admin" } });
            Assert.True(await CarriesMfa(after.Str("id")));
            Assert.Equal(200, await app.TokenClient(after.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));

            // a token passes it on to no other: it makes none
            var fromToken = await app.TokenClient(after.Str("token")).Send(HttpMethod.Post, "/api/admin/api-tokens", new { name = "از توکن", userId = svc, scopes = new[] { "workspaces" } });
            Assert.Equal((403, "session_required"), (fromToken.Status, fromToken.Body.Str("code")));

            // the policy can refuse tokens in place of two-step sign-in altogether
            await SignInKit.Security(app, s => s.ApiTokensCarryMfa = false);
            Assert.Equal(403, await app.TokenClient(after.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));
        }
        finally { await SignInKit.Security(app, s => { s.MfaRequired = "none"; s.ApiTokensCarryMfa = true; }); }
        Assert.Equal(200, await app.TokenClient(before.Str("token")).Status(HttpMethod.Get, "/api/workspaces"));
    }

    [DbFact]
    public async Task ATokenIsRotatedAndItsKeeperToldBeforeItExpires()
    {
        var ownerId = await app.User("tp_rotate", admin: true);
        var c = await app.Login("tp_rotate");
        var svc = await ServiceAccount("tp.rotate.svc");
        var made = await c.PostJson("/api/admin/api-tokens", new
        {
            name = "همگام‌سازی", userId = svc, scopes = new[] { "workspaces", "read" }, allowedNetworks = new[] { "10.30.1.0/24" }, expiresAt = DateTime.UtcNow.AddDays(30),
        });
        var rotated = await c.PostJson($"/api/admin/api-tokens/{made.Str("id")}/rotate", new { });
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
        // a revoked token is made anew; another's is not one's own to rotate
        Assert.Equal(409, await c.Status(HttpMethod.Post, $"/api/admin/api-tokens/{made.Str("id")}/rotate"));
        await app.User("tp_other", admin: true);
        Assert.Equal(403, await (await app.Login("tp_other")).Status(HttpMethod.Post, $"/api/me/api-tokens/{rotated.Str("id")}/rotate"));

        // within the warning days whoever looks after a token is told, once: for a service account's token whoever made it
        // (or rotated it last), for a personal token made before they ended its owner — told it is not renewed
        var personal = Guid.CreateVersion7();
        await app.Db.Exec("""
            insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, created_by)
            values (@personal, @ownerId, 'شخصی', @hash, array['reports'], now() + interval '3 days', @ownerId)
            """, new { personal, ownerId, hash = Tokens.Sha256("rv_" + Tokens.New()) });
        var later = await c.PostJson("/api/admin/api-tokens", new { name = "دیرتر", userId = svc, scopes = new[] { "reports" } });
        await app.Db.Exec("update iam.api_tokens set expires_at = now() + interval '3 days' where id = @id::uuid", new { id = rotated.Str("id") });
        async Task Run() =>
            Assert.Equal("done", (await app.WaitJob(await app.Get<JobQueue>().Enqueue(Lanes.System, ApiTokenExpiryJob.KindName, new { }))).Status);
        async Task<List<(string Link, string Body)>> Notices() => [.. await app.Db.Query<(string, string)>(
            "select link, body from core.notifications where user_id = @ownerId and kind = 'security.api_token_expiry' order by link", new { ownerId })];
        await Run();
        var notices = await Notices();
        Assert.Equal(["/admin/security?tab=tokens", "/my-access?tab=tokens"], notices.Select(n => n.Link));
        Assert.Contains("کلید تازه بگیرید", notices[0].Body);
        Assert.Contains("حساب سرویس", notices[1].Body);
        Assert.DoesNotContain("کلید تازه بگیرید", notices[1].Body);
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

    /// <summary>An API token is a service account's, made in a session. A person who holds — or may come to hold — a
    /// privileged right (<c>Administrators.Is</c>: everyone who may make a token, as that takes «manage integrations»)
    /// gets no personal token, and a token makes no token and renews none, itself included: a stolen one ends with its
    /// lifetime. A personal token made before works until it ends (and can be revoked), but is not renewed.</summary>
    [DbFact]
    public async Task TokensAreMadeInASessionAndOnlyForServiceAccounts()
    {
        var self = await app.User("tp_self", admin: true);
        var c = await app.Login("tp_self");
        async Task<(int, string)> Answer(HttpClient client, string url, object? body = null)
        {
            var (status, json) = await client.Send(HttpMethod.Post, url, body ?? new { });
            return (status, json.Str("code"));
        }

        // a personal token of an administrator, whichever way it is asked for
        Assert.Equal((403, "service_account_required"), await Answer(c, "/api/me/api-tokens", new { name = "خودم", scopes = new[] { "admin" } }));
        Assert.Equal((403, "service_account_required"), await Answer(c, "/api/admin/api-tokens", new { name = "خودم", scopes = new[] { "admin" } }));
        Assert.Equal((403, "service_account_required"), await Answer(c, "/api/admin/api-tokens", new { name = "خودم", userId = self, scopes = new[] { "admin" } }));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.api_tokens where user_id = @self", new { self }));

        // a service account's, with the administrators' scope, made in the session
        var svc = await ServiceAccount("tp.self.svc", admin: true);
        var made = await c.PostJson("/api/admin/api-tokens", new { name = "مدیریت", userId = svc, scopes = new[] { "admin" } });
        var token = app.TokenClient(made.Str("token"));
        Assert.Equal(200, await token.Status(HttpMethod.Get, "/api/admin/settings/security"));
        // the token makes none, and renews neither itself nor another
        Assert.Equal((403, "session_required"), await Answer(token, "/api/admin/api-tokens", new { name = "بعدی", userId = svc, scopes = new[] { "admin" } }));
        Assert.Equal((403, "session_required"), await Answer(token, $"/api/admin/api-tokens/{made.Str("id")}/rotate"));
        // (and no scope reaches a write under /api/me)
        Assert.Equal(403, (await Answer(token, $"/api/me/api-tokens/{made.Str("id")}/rotate")).Item1);
        Assert.Equal(403, (await Answer(token, "/api/me/api-tokens", new { name = "بعدی", scopes = new[] { "admin" } })).Item1);
        Assert.Equal(1, await app.Db.Scalar<int>("select count(*)::int from iam.api_tokens where user_id = @svc", new { svc }));
        Assert.Null(await app.Db.Scalar<DateTime?>("select revoked_at from iam.api_tokens where id = @id::uuid", new { id = made.Str("id") }));
        // the session gives it a new key
        var rotated = await c.PostJson($"/api/admin/api-tokens/{made.Str("id")}/rotate", new { });
        Assert.Equal(200, await app.TokenClient(rotated.Str("token")).Status(HttpMethod.Get, "/api/admin/settings/security"));

        // a personal token made before: it works until it ends, is revoked by its owner, and is not renewed
        var old = "rv_" + Tokens.New();
        var oldId = Guid.CreateVersion7();
        await app.Db.Exec("""
            insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at, created_by)
            values (@oldId, @self, 'شخصی', @hash, array['reports'], now() + interval '30 days', @self)
            """, new { oldId, self, hash = Tokens.Sha256(old) });
        Assert.Equal(200, await app.TokenClient(old).Status(HttpMethod.Get, "/api/reports"));
        Assert.Equal((403, "service_account_required"), await Answer(c, $"/api/me/api-tokens/{oldId}/rotate"));
        Assert.Equal((403, "service_account_required"), await Answer(c, $"/api/admin/api-tokens/{oldId}/rotate"));
        Assert.Equal(200, await c.Status(HttpMethod.Delete, $"/api/me/api-tokens/{oldId}"));
        Assert.Equal(401, await app.TokenClient(old).Status(HttpMethod.Get, "/api/reports"));
    }

    /// <summary>A service account (no password, never signs in), optionally with every global right.</summary>
    private async Task<Guid> ServiceAccount(string username, bool admin = false)
    {
        var id = await app.User(username, admin: admin);
        await app.Db.Exec("update iam.users set is_service = true, password_hash = null where id = @id", new { id });
        return id;
    }
}
