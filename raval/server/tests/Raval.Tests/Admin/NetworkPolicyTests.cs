using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity;
using Raval.Tests.Core;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The security policy's networks hold on every request, not only at sign-in: the allow list, and the network rules
/// that narrow it for a person, the members of a group, the holders of a business role, the people of a unit (and of the
/// units below it) or every administrator, apply to sessions and API tokens alike. Sign-in is refused before any password
/// is tried; the server's own console stays open, but a reverse proxy on the same machine is not the console; and a save
/// that would shut out the administrator saving it, or that names someone who does not exist, is refused.
/// </summary>
public class NetworkPolicyTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly IPAddress Office = IPAddress.Parse("10.20.0.5");
    private static readonly IPAddress Branch = IPAddress.Parse("10.30.1.7");
    private static readonly IPAddress Outside = IPAddress.Parse("192.168.50.9");
    private const string Password = "Test-Pass-12345";

    /// <summary>A client whose requests come from <paramref name="from"/> (none: the in-process host, as the console),
    /// carrying <paramref name="session"/> and the X-Forwarded-For a proxy would add.</summary>
    private HttpClient From(IPAddress? from, string? session = null, string? forwardedFor = null)
    {
        var c = new HttpClient(app.App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = from)) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        if (session is not null) c.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={session}");
        if (forwardedFor is not null) c.DefaultRequestHeaders.Add("X-Forwarded-For", forwardedFor);
        return c;
    }

    /// <summary>A password sign-in from <paramref name="from"/>: the status, the error code and the session it opened.</summary>
    private async Task<(int Status, string Code, string? Session)> SignIn(string username, IPAddress? from, string password = Password)
    {
        using var c = From(from);
        using var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password });
        var prefix = AppInfo.SessionCookie + "=";
        var session = r.Headers.TryGetValues("Set-Cookie", out var set)
            ? set.Select(s => s.Split(';')[0]).Where(s => s.StartsWith(prefix, StringComparison.Ordinal)).Select(s => s[prefix.Length..]).FirstOrDefault()
            : null;
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, r.IsSuccessStatusCode || text.Length == 0 ? "" : JsonNode.Parse(text).Str("code"), session);
    }

    private static async Task<(int Status, string Code)> Workspaces(HttpClient c)
    {
        var (status, body) = await c.Send(HttpMethod.Get, "/api/workspaces");
        return (status, status == 200 ? "" : body.Str("code"));
    }

    [DbFact]
    public async Task ASessionIsCheckedAgainstTheAllowListOnEveryRequest()
    {
        await app.User("np_session");
        var (status, _, session) = await SignIn("np_session", Office);
        Assert.Equal(200, status);
        await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);
        try
        {
            using var office = From(Office, session);
            Assert.Equal((200, ""), await Workspaces(office));
            // the same session carried elsewhere (a copied cookie, a laptop taken home) signs nobody in there, and says why
            using var outside = From(Outside, session);
            Assert.Equal((403, "network_not_allowed"), await Workspaces(outside));
            Assert.Equal("network_not_allowed", (await outside.Send(HttpMethod.Get, "/api/auth/me")).Body.Str("code"));
            // anonymous endpoints still answer; the session is not ended: back at the office it works
            Assert.Equal(200, (await outside.Send(HttpMethod.Get, "/api/meta")).Status);
            Assert.Equal((200, ""), await Workspaces(office));
            // an IPv4 client that a dual-stack listener reports IPv4-mapped is that IPv4 address
            using var mapped = From(IPAddress.Parse("::ffff:10.20.3.4"), session);
            Assert.Equal((200, ""), await Workspaces(mapped));

            // the console: the in-process host, and a loopback connection that no proxy forwarded
            using var host = From(null, session);
            using var console4 = From(IPAddress.Loopback, session);
            using var console6 = From(IPAddress.IPv6Loopback, session);
            Assert.Equal((200, ""), await Workspaces(host));
            Assert.Equal((200, ""), await Workspaces(console4));
            Assert.Equal((200, ""), await Workspaces(console6));
            // a reverse proxy on this machine that server.trustedProxies does not name: its requests are not the console's,
            // whatever client they name — the policy sees the proxy's loopback address, which the list does not allow
            using var proxied = From(IPAddress.Loopback, session, forwardedFor: "10.20.0.5");
            Assert.Equal((403, "network_not_allowed"), await Workspaces(proxied));
            using var realIp = From(IPAddress.Loopback, session);
            realIp.DefaultRequestHeaders.Add("X-Real-IP", "10.20.0.5");
            Assert.Equal((403, "network_not_allowed"), await Workspaces(realIp));
        }
        finally { await SignInKit.Security(app, s => s.IpAllowList = []); }
        using var anywhere = From(Outside, session);
        Assert.Equal((200, ""), await Workspaces(anywhere));
    }

    /// <summary>Signing out ends the session wherever it comes from: from an address the policy refuses the request signs
    /// nobody in, yet the cookie it carries still opens the session where the policy lets it in.</summary>
    [DbFact]
    public async Task SigningOutFromWhereThePolicyRefusesStillEndsTheSession()
    {
        await app.User("np_out");
        var (status, _, session) = await SignIn("np_out", Office);
        Assert.Equal(200, status);
        await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);
        try
        {
            using var outside = From(Outside, session);
            Assert.Equal((403, "network_not_allowed"), await Workspaces(outside));
            Assert.Equal(200, (await outside.Send(HttpMethod.Post, "/api/auth/logout")).Status);
            Assert.NotNull(await app.Db.Scalar<DateTime?>("select revoked_at from iam.sessions where id = @id", new { id = Tokens.Sha256(session!) }));
            using var office = From(Office, session);
            Assert.Equal(401, (await office.Send(HttpMethod.Get, "/api/auth/me")).Status);
            // a cookie that names no session: signed out all the same
            using var made = From(Outside, "not-a-session");
            Assert.Equal(200, (await made.Send(HttpMethod.Post, "/api/auth/logout")).Status);
        }
        finally { await SignInKit.Security(app, s => s.IpAllowList = []); }
    }

    [DbFact]
    public async Task RulesNarrowWhereThePeopleTheyNameWork()
    {
        Guid group = Guid.CreateVersion7(), role = Guid.CreateVersion7(), region = Guid.CreateVersion7(), westBranch = Guid.CreateVersion7();
        await app.Db.Exec("""
            insert into iam.groups (id, name) values (@group, 'کارکنان شعب');
            insert into iam.roles (id, code, name) values (@role, 'np_teller', 'تحویلدار');
            insert into iam.org_units (id, parent_id, name, kind) values (@region, '00000000-0000-0000-0003-000000000001', 'منطقهٔ غرب', 'region');
            insert into iam.org_units (id, parent_id, name, kind) values (@westBranch, @region, 'شعبهٔ غرب', 'branch');
            """, new { group, role, region, westBranch });
        var staff = await app.User("np_staff");
        var teller = await app.User("np_teller");
        var westerner = await app.User("np_west", orgUnitId: westBranch);
        var named = await app.User("np_named");
        var staffAdmin = await app.User("np_staff_admin", levels: [BuiltinLevels.SecurityAdmin]);
        var helpDesk = await app.User("np_help_desk", levels: [BuiltinLevels.HelpDesk]);
        var creator = await app.User("np_creator", levels: [BuiltinLevels.WorkspaceCreator]);
        var later = await app.User("np_later");
        var sysAdmin = await app.User("np_sys", admin: true);
        await app.Db.Exec("""
            insert into iam.group_members (group_id, user_id) values (@group, @staff), (@group, @staffAdmin);
            insert into iam.user_roles (id, user_id, role_id, org_unit_id) values (gen_random_uuid(), @teller, @role, null);
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id, valid_from)
            values (gen_random_uuid(), @root, 'user', @later, @auditor, now() + interval '7 days');
            """, new { group, staff, staffAdmin, teller, role, later, root = WellKnown.SystemSecurable, auditor = BuiltinLevels.Auditor.Id });
        var access = app.Get<AccessService>();
        access.InvalidatePrincipals();
        access.InvalidateSecurables();

        var s = new SecuritySettings
        {
            NetworkRules =
            [
                new NetworkRule { Name = "شعب", PrincipalType = "group", PrincipalId = group, Networks = ["10.30.0.0/16", "10.20.0.0/16"] },
                new NetworkRule { Name = "تحویلداران", PrincipalType = "role", PrincipalId = role, Networks = ["10.40.0.0/16"] },
                new NetworkRule { Name = "غرب", PrincipalType = "org_unit", PrincipalId = region, Networks = ["10.50.0.0/16"] },
                new NetworkRule { Name = "یک نفر", PrincipalType = "user", PrincipalId = named, Networks = ["۱۰.۶۰.۰.۵"] },
                new NetworkRule { Name = "مدیران", PrincipalType = "admins", Networks = ["10.20.0.0/16"] },
            ],
        };
        var policy = app.Get<NetworkPolicy>();
        async Task<string?> RefusedBy(Guid userId, string ip) =>
            await policy.Refusal(s, userId, ClientAddress.Direct(IPAddress.Parse(ip))) is { } refusal ? refusal.Rule?.Name ?? "the allow list" : null;

        // a group's members, two rules naming one person (they narrow), a role's holders, a unit and the units below it, a person
        Assert.Null(await RefusedBy(staff, "10.30.1.7"));
        Assert.Null(await RefusedBy(staff, "10.20.0.5"));
        Assert.Equal("شعب", await RefusedBy(staff, "192.168.50.9"));
        Assert.Equal("مدیران", await RefusedBy(staffAdmin, "10.30.1.7"));
        Assert.Null(await RefusedBy(staffAdmin, "10.20.0.5"));
        Assert.Null(await RefusedBy(teller, "10.40.0.9"));
        Assert.Equal("تحویلداران", await RefusedBy(teller, "10.30.1.7"));
        Assert.Null(await RefusedBy(westerner, "10.50.0.9"));
        Assert.Equal("غرب", await RefusedBy(westerner, "10.20.0.5"));
        Assert.Null(await RefusedBy(named, "10.60.0.5"));
        Assert.Equal("یک نفر", await RefusedBy(named, "10.60.0.6"));
        // every administrator: help desk and security levels, a system administrator, and someone whose right starts next
        // week; creating workspaces makes nobody one, and nobody else is named
        Assert.Equal("مدیران", await RefusedBy(helpDesk, "10.30.1.7"));
        Assert.Null(await RefusedBy(helpDesk, "10.20.0.5"));
        Assert.Equal("مدیران", await RefusedBy(sysAdmin, "192.168.50.9"));
        Assert.Equal("مدیران", await RefusedBy(later, "10.30.1.7"));
        Assert.Null(await RefusedBy(creator, "192.168.50.9"));
        // the console is let in; an address nobody knows is in no rule's networks
        Assert.Null(await policy.Refusal(s, sysAdmin, ClientAddress.Direct(IPAddress.Loopback)));
        Assert.Null(await policy.Refusal(s, sysAdmin, ClientAddress.Direct(null)));
        Assert.Equal("مدیران", (await policy.Refusal(s, sysAdmin, new ClientAddress(null, false)))?.Rule?.Name);
        Assert.Null(await policy.Refusal(s, creator, new ClientAddress(null, false)));
        // the allow list comes first
        s.IpAllowList = ["10.30.0.0/16"];
        Assert.Equal("the allow list", await RefusedBy(teller, "10.40.0.9"));
        s.IpAllowList = [];

        // in force: sign-in, every request of the session, and the person's API tokens
        await SignInKit.Security(app, x => x.NetworkRules = s.NetworkRules);
        try
        {
            var fromOutside = await SignIn("np_staff", Outside);
            Assert.Equal((403, "network_not_allowed"), (fromOutside.Status, fromOutside.Code));
            var (status, _, session) = await SignIn("np_staff", Branch);
            Assert.Equal(200, status);
            using var atBranch = From(Branch, session);
            using var outside = From(Outside, session);
            Assert.Equal((200, ""), await Workspaces(atBranch));
            Assert.Equal((403, "network_not_allowed"), await Workspaces(outside));

            var token = "rv_" + Tokens.New();
            await app.Db.Exec("""
                insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at)
                values (gen_random_uuid(), @staff, 'گزارش شعبه', @hash, array['workspaces'], now() + interval '1 day')
                """, new { staff, hash = Tokens.Sha256(token) });
            Assert.Equal(200, await app.TokenClient(token, Branch).Status(HttpMethod.Get, "/api/workspaces"));
            var refused = await app.TokenClient(token, Outside).Send(HttpMethod.Get, "/api/workspaces");
            Assert.Equal(403, refused.Status);
            Assert.Equal("network_not_allowed", refused.Body.Str("code"));

            // joining the group later: the next request already follows its rule
            var (_, _, creatorSession) = await SignIn("np_creator", Outside);
            using var creatorOutside = From(Outside, creatorSession);
            Assert.Equal((200, ""), await Workspaces(creatorOutside));
            await app.Db.Exec("insert into iam.group_members (group_id, user_id) values (@group, @creator)", new { group, creator });
            access.InvalidatePrincipals();
            Assert.Equal((403, "network_not_allowed"), await Workspaces(creatorOutside));
        }
        finally { await SignInKit.Security(app, x => x.NetworkRules = []); }
    }

    [DbFact]
    public async Task SignInIsRefusedBeforeAnyPasswordIsTried()
    {
        var id = await app.User("np_guarded");
        await SignInKit.Security(app, s => s.NetworkRules = [new NetworkRule { Name = "دفتر مرکزی", PrincipalType = "user", PrincipalId = id, Networks = ["10.20.0.0/16"] }]);
        try
        {
            // from outside the rule's networks no guess is checked and no failure counted: an outsider cannot lock the account
            for (var i = 0; i < 6; i++)
            {
                var (status, code, _) = await SignIn("np_guarded", Outside, "wrong-pass");
                Assert.Equal((403, "network_not_allowed"), (status, code));
            }
            Assert.Equal(0, await app.Db.Scalar<int>("select failed_logins from iam.users where id = @id", new { id }));
            Assert.Equal(403, (await SignIn("np_guarded", Outside)).Status);
            Assert.Equal(200, (await SignIn("np_guarded", Office)).Status);
            Assert.Equal(7, await app.Db.Scalar<int>("""
                select count(*) from core.audit_log
                where action = 'auth.login_failed' and object_id = @uid and details->>'reason' = 'network' and details->>'rule' = 'دفتر مرکزی'
                """, new { uid = id.ToString() }));
        }
        finally { await SignInKit.Security(app, s => s.NetworkRules = []); }

        // the allow list is asked before anyone is looked up: a name nobody has gets the same answer, and it is audited
        await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);
        try
        {
            Assert.Equal(403, (await SignIn("np_nobody", Outside)).Status);
            Assert.True(await app.Db.Scalar<bool>("""
                select exists(select 1 from core.audit_log
                              where action = 'auth.login_failed' and details->>'username' = 'np_nobody' and details->>'reason' = 'network' and details->>'rule' is null)
                """));
            // the server's own console signs in
            Assert.Equal(200, (await SignIn("np_guarded", null)).Status);
            Assert.Equal(200, (await SignIn("np_guarded", IPAddress.Loopback)).Status);
        }
        finally { await SignInKit.Security(app, s => s.IpAllowList = []); }
    }

    [DbFact]
    public async Task ASaveThatWouldShutOutItsAuthorOrNamesNobodyIsRefused()
    {
        await app.User("np_saver", levels: [BuiltinLevels.SecurityAdmin]);
        var (_, _, session) = await SignIn("np_saver", Office);
        using var admin = From(Office, session);
        var current = await admin.GetJson("/api/admin/settings/security");
        async Task<(int Status, string Errors)> Save(string rules)
        {
            current["networkRules"] = JsonNode.Parse(rules);
            var (status, body) = await admin.Send(HttpMethod.Put, "/api/admin/settings/security", current);
            return (status, string.Join(" | ", body?["errors"]?["networkRules"]?.AsArray().Select(e => e!.GetValue<string>()) ?? []));
        }

        var missing = await Save($$"""[{"name": "شعب", "principalType": "group", "principalId": "{{Guid.CreateVersion7()}}", "networks": ["10.30.0.0/16"]}]""");
        Assert.Equal(422, missing.Status);
        Assert.Contains("«شعب»: گروه این قاعده پیدا نشد", missing.Errors);

        var lockout = await Save("""[{"name": "مدیران از شعبه", "principalType": "admins", "networks": ["10.30.0.0/16"]}]""");
        Assert.Equal(422, lockout.Status);
        Assert.Contains("قاعدهٔ «مدیران از شعبه» شما را هم دربر می‌گیرد", lockout.Errors);
        Assert.Contains("10.20.0.5", lockout.Errors);

        var unreadable = await Save("""[{"name": "", "principalType": "everyone", "networks": []}, {"name": "x", "principalType": "group", "networks": ["10.1/16"]}]""");
        Assert.Equal(422, unreadable.Status);
        Assert.Contains("قاعدهٔ ۱: نام قاعده لازم است", unreadable.Errors);
        Assert.Contains("معلوم نیست قاعده دربارهٔ چه کسانی است", unreadable.Errors);
        Assert.Contains("قاعدهٔ بی‌شبکه کسی را راه نمی‌دهد", unreadable.Errors);
        Assert.Contains("«x»: کاربر، گروه، سمت یا واحد قاعده را انتخاب کنید", unreadable.Errors);
        Assert.Contains("«10.1/16» نشانی یا بازهٔ شبکهٔ معتبری نیست", unreadable.Errors);
        Assert.Empty((await app.Get<SettingsService>().Get<SecuritySettings>()).NetworkRules);

        var saved = await Save("""[{"name": "مدیران از دفتر", "principalType": "admins", "networks": ["10.20.0.0/16", " ۱۰.۳۰.۰.۰/۱۶ "]}]""");
        Assert.Equal(200, saved.Status);
        var rule = Assert.Single((await app.Get<SettingsService>().Get<SecuritySettings>()).NetworkRules);
        Assert.Equal(("مدیران از دفتر", "admins"), (rule.Name, rule.PrincipalType));
        Assert.Equal((200, ""), await Workspaces(admin));
        using var atBranch = From(Branch, session);
        Assert.Equal((200, ""), await Workspaces(atBranch));
        using var outside = From(Outside, session);
        Assert.Equal((403, "network_not_allowed"), await Workspaces(outside));
        Assert.Equal(200, (await Save("[]")).Status);
    }
}

/// <summary>Behind configured proxies (server.trustedProxies) the network policy checks the client they name, never the
/// proxy's own address nor an address a client wrote into the header itself.</summary>
public class NetworkPolicyBehindAProxyTests(ProxiedApp app) : IClassFixture<ProxiedApp>
{
    private static async Task<(int Status, string Code)> Workspaces(HttpClient c, string cookie)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/workspaces");
        req.Headers.Add("Cookie", cookie);
        using var r = await c.SendAsync(req);
        var text = await r.Content.ReadAsStringAsync();
        return ((int)r.StatusCode, r.IsSuccessStatusCode || text.Length == 0 ? "" : JsonNode.Parse(text).Str("code"));
    }

    [DbFact]
    public async Task TheClientAConfiguredProxyNamesIsWhatThePolicyChecks()
    {
        var settings = app.Services.GetRequiredService<SettingsService>();
        var s = await settings.Get<SecuritySettings>();
        s.IpAllowList = ["10.60.0.0/16"];
        await settings.Set(s, null);
        try
        {
            // client 10.60.0.7 -> load balancer 10.98.0.5 -> reverse proxy 10.99.0.1 -> Raval
            using var viaProxy = app.From("10.99.0.1", "10.60.0.7, 10.98.0.5");
            using var r = await viaProxy.PostAsJsonAsync("/api/auth/login", new { username = app.Users[69], password = ProxiedApp.Password });
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            var cookie = string.Join("; ", r.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0]));
            Assert.Equal((200, ""), await Workspaces(viaProxy, cookie));
            // the same session from a client outside the list, through the same proxies
            using var outsider = app.From("10.99.0.1", "10.70.0.1, 10.98.0.5");
            Assert.Equal((403, "network_not_allowed"), await Workspaces(outsider, cookie));
            // the proxy's own address names no client, and a peer that is no configured proxy cannot name one
            using var proxyItself = app.From("10.99.0.1");
            Assert.Equal((403, "network_not_allowed"), await Workspaces(proxyItself, cookie));
            using var spoofer = app.From("10.41.0.1", "10.60.0.7");
            Assert.Equal((403, "network_not_allowed"), await Workspaces(spoofer, cookie));
            // a client in the list reaching the server directly
            using var direct = app.From("10.60.0.8");
            Assert.Equal((200, ""), await Workspaces(direct, cookie));
            // a person the proxies forward from an address outside the list is refused at sign-in, before the password
            using var outsiderSignIn = await outsider.PostAsJsonAsync("/api/auth/login", new { username = app.Users[68], password = "wrong" });
            Assert.Equal(HttpStatusCode.Forbidden, outsiderSignIn.StatusCode);
        }
        finally
        {
            s.IpAllowList = [];
            await settings.Set(s, null);
        }
    }
}
