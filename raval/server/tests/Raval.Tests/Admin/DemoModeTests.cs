using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Raval.App;
using Raval.Core.Data;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// Demo mode (docs/spec/DEMO.md §3): while the «demo» section is on, the accounts the seeder marked are listed for anyone,
/// signed into with one click and switched between. The sign-in is the password sign-in without the password — the
/// network policy, the account's status and lock, closed local sign-in and two-step sign-in apply — and only a marked
/// local person's account opens: never a real account, a service account, an emergency or a directory account. The switch
/// is a session's (a token gets session_required), ends that session and opens the target's. Both are audited. With the
/// mode off the endpoints answer 404, and while it is on the health page warns.
/// </summary>
public class DemoModeTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly IPAddress Office = IPAddress.Parse("10.20.0.5");
    private static readonly IPAddress Outside = IPAddress.Parse("192.168.50.9");

    private Task Demo(bool on, string? notice = null) =>
        app.Get<SettingsService>().Update<DemoSettings>(s => { s.Enabled = on; s.Notice = notice; }, null);

    /// <summary>A demo account as the seeder marks one: active, local, with a title and workspace hints.</summary>
    private async Task<Guid> DemoUser(string username, string? displayName = null, string? title = null, Guid? unit = null, JsonNode? hint = null,
        bool admin = false)
    {
        var id = await app.User(username, admin: admin, orgUnitId: unit, displayName: displayName);
        var attrs = new JsonObject();
        if (hint is not null) attrs["demoHint"] = hint;
        await app.Db.Exec("update iam.users set demo = true, title = @title, attributes = attributes || @attrs where id = @id",
            new { id, title, attrs = new Jsonb(attrs) });
        return id;
    }

    /// <summary>A client whose requests come from <paramref name="from"/> (none: the console), with the session's cookie.</summary>
    private HttpClient From(IPAddress? from, string? session = null, bool csrf = true)
    {
        var c = new HttpClient(app.App.GetTestServer().CreateHandler(ctx => ctx.Connection.RemoteIpAddress = from)) { BaseAddress = new Uri("http://localhost") };
        if (csrf) c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        if (session is not null) c.DefaultRequestHeaders.Add("Cookie", $"{AppInfo.SessionCookie}={session}");
        return c;
    }

    private sealed record Answer(int Status, string Code, string? Session, JsonNode? Body);

    /// <summary>A POST from <paramref name="from"/>: the status, the error code, the session cookie it set and the body.</summary>
    private async Task<Answer> Post(string url, object body, IPAddress? from, string? session = null, bool csrf = true)
    {
        using var c = From(from, session, csrf);
        using var r = await c.PostAsJsonAsync(url, body);
        var prefix = AppInfo.SessionCookie + "=";
        var set = r.Headers.TryGetValues("Set-Cookie", out var cookies)
            ? cookies.Select(s => s.Split(';')[0]).Where(s => s.StartsWith(prefix, StringComparison.Ordinal)).Select(s => s[prefix.Length..]).FirstOrDefault()
            : null;
        var text = await r.Content.ReadAsStringAsync();
        var json = text.Length == 0 ? null : JsonNode.Parse(text);
        return new((int)r.StatusCode, r.IsSuccessStatusCode ? "" : json.Str("code"), string.IsNullOrEmpty(set) ? null : set, json);
    }

    private Task<Answer> SignIn(Guid userId, IPAddress? from) => Post("/api/auth/demo/signin", new { userId }, from);

    private async Task<string?> Me(string session, IPAddress? from)
    {
        using var c = From(from, session);
        var (status, body) = await c.Send(HttpMethod.Get, "/api/auth/me");
        return status == 200 ? body?["user"]?["username"]?.GetValue<string>() : null;
    }

    private Task<long> Audits(string action, Guid objectId) =>
        app.Db.Scalar<long>("select count(*) from core.audit_log where action = @action and object_id = @id", new { action, id = objectId.ToString() });

    [DbFact]
    public async Task OffTheEndpointsDoNotExist()
    {
        var id = await DemoUser("dm_off.a");
        var target = await DemoUser("dm_off.b");
        var from = IPAddress.Parse("10.20.1.1");
        await Demo(false);
        using (var anyone = From(from)) Assert.Equal(404, (await anyone.Send(HttpMethod.Get, "/api/auth/demo")).Status);
        var signIn = await SignIn(id, from);
        Assert.Equal((404, null), (signIn.Status, signIn.Session));
        // a session (a password sign-in of the same account) cannot switch either
        var password = await Post("/api/auth/login", new { username = "dm_off.a", password = "Test-Pass-12345" }, from);
        Assert.Equal(200, password.Status);
        Assert.Equal(404, (await Post("/api/auth/demo/switch", new { userId = target }, from, password.Session)).Status);
        Assert.Equal("dm_off.a", await Me(password.Session!, from));
        Assert.Equal(0, await Audits("auth.demo_signin", id));
        Assert.Equal(0, await Audits("auth.demo_switch", target));
    }

    [DbFact]
    public async Task TheListShowsOnlyActiveDemoAccounts()
    {
        var unit = Uuid7.New();
        var role = Uuid7.New();
        await app.Db.Exec("""
            insert into iam.org_units (id, name, kind, path) values (@unit, 'ادارهٔ امور کارکنان دمو', 'department', array[@unit]::uuid[]);
            insert into iam.roles (id, code, name) values (@role, 'dm_list_hr', 'کارشناس منابع انسانی دمو');
            """, new { unit, role });
        var head = await DemoUser("dm_list.head", "رضا کریمی دمو", "رئیس امور کارکنان", unit, new JsonArray("منابع انسانی", "اسناد"));
        var expert = await DemoUser("dm_list.expert", "زهرا موسوی دمو", "کارشناس امور کارکنان", unit, JsonValue.Create("منابع انسانی، مدیریت پروژه"));
        await app.Db.Exec("insert into iam.user_roles (id, user_id, role_id) values (gen_random_uuid(), @expert, @role)", new { expert, role });
        var admin = await DemoUser("dm_list.admin", "مدیر سامانهٔ دمو", admin: true);
        // never listed: a real account, and marked accounts that are no person's local account in service
        var real = await app.User("dm_list.real");
        var disabled = await DemoUser("dm_list.disabled");
        var deleted = await DemoUser("dm_list.deleted");
        var service = await DemoUser("dm_list.service");
        var emergency = await DemoUser("dm_list.emergency");
        var directory = await DemoUser("dm_list.directory");
        await app.Db.Exec("""
            update iam.users set status = 'disabled' where id = @disabled;
            update iam.users set deleted_at = now() where id = @deleted;
            update iam.users set is_service = true, password_hash = null where id = @service;
            update iam.users set emergency = true where id = @emergency;
            update iam.users set source = 'ldap', password_hash = null where id = @directory;
            """, new { disabled, deleted, service, emergency, directory });

        await Demo(true, "  نسخهٔ نمایشی — همهٔ نام‌ها ساختگی‌اند  ");
        try
        {
            using var anyone = From(IPAddress.Parse("10.20.2.1"));
            var (status, body) = await anyone.Send(HttpMethod.Get, "/api/auth/demo");
            Assert.Equal(200, status);
            Assert.Equal("نسخهٔ نمایشی — همهٔ نام‌ها ساختگی‌اند", body.Str("notice"));
            var accounts = body!["accounts"]!.AsArray().Select(a => a!).ToList();
            var ids = accounts.Select(a => Guid.Parse(a.Str("id"))).ToHashSet();
            Assert.Contains(head, ids);
            Assert.Contains(expert, ids);
            Assert.Contains(admin, ids);
            foreach (var never in new[] { real, disabled, deleted, service, emergency, directory }) Assert.DoesNotContain(never, ids);
            // nothing but marked accounts, whatever else the database holds
            Assert.True(await app.Db.Scalar<bool>("select bool_and(demo) from iam.users where id = any(@ids)", new { ids = ids.ToArray() }));

            var h = accounts.Single(a => a.Str("username") == "dm_list.head");
            Assert.Equal("رضا کریمی دمو", h.Str("displayName"));
            Assert.Equal("رئیس امور کارکنان", h.Str("title"));
            Assert.Equal("ادارهٔ امور کارکنان دمو", h.Str("unit"));
            Assert.Equal(["منابع انسانی", "اسناد"], h["hints"]!.AsArray().Select(x => x!.GetValue<string>()));
            Assert.Matches("^#[0-9a-f]{6}$", h.Str("color"));
            Assert.False(h["admin"]!.GetValue<bool>());
            var e = accounts.Single(a => a.Str("username") == "dm_list.expert");
            Assert.Equal(["منابع انسانی", "مدیریت پروژه"], e["hints"]!.AsArray().Select(x => x!.GetValue<string>()));
            Assert.Equal(["کارشناس منابع انسانی دمو"], e["roles"]!.AsArray().Select(x => x!.GetValue<string>()));
            var a0 = accounts.Single(a => a.Str("username") == "dm_list.admin");
            Assert.True(a0["admin"]!.GetValue<bool>());
            Assert.Empty(a0["hints"]!.AsArray());
            // a person's colour is the same in every installation (by user name)
            Assert.Equal(DemoMode.ColorOf("dm_list.head"), h.Str("color"));
            Assert.Equal(DemoMode.ColorOf("DM_LIST.HEAD"), h.Str("color"));
        }
        finally { await Demo(false); }
    }

    [DbFact]
    public async Task TheListFollowsTheOrgChart()
    {
        // a tree of its own: a root; two deputies under it, the one shown first named after the other (the display order
        // decides) and a third unit with the second's display order (the name decides); an office under the first deputy
        Guid root = Uuid7.New(), first = Uuid7.New(), office = Uuid7.New(), second = Uuid7.New(), third = Uuid7.New();
        await app.Db.Exec("""
            insert into iam.org_units (id, parent_id, name, kind, sort) values (@root, null, 'dm_ord بانک', 'organization', 0);
            insert into iam.org_units (id, parent_id, name, kind, sort) values (@first, @root, 'ی معاونت نخست', 'department', 0);
            insert into iam.org_units (id, parent_id, name, kind, sort) values (@second, @root, 'الف معاونت دوم', 'department', 1);
            insert into iam.org_units (id, parent_id, name, kind, sort) values (@third, @root, 'ب ادارهٔ سوم', 'department', 1);
            insert into iam.org_units (id, parent_id, name, kind, sort) values (@office, @first, 'ادارهٔ زیر معاونت نخست', 'department', 0);
            """, new { root, first, second, third, office });
        // names that sort otherwise: a manager after the others of the unit, the root's manager last of all
        var ceo = await DemoUser("dm_ord.ceo", "یاسر مدیرعامل دمو", unit: root);
        await DemoUser("dm_ord.admin", "آرمان مدیر سامانهٔ دمو", unit: root, admin: true);
        var deputy = await DemoUser("dm_ord.first", "مهسا معاون نخست دمو", unit: first);
        await DemoUser("dm_ord.expert", "الهه کارشناس دمو", unit: first);
        var head = await DemoUser("dm_ord.office", "بابک رئیس اداره دمو", unit: office);
        var other = await DemoUser("dm_ord.second", "پریا معاون دوم دمو", unit: second);
        await DemoUser("dm_ord.third", "تینا کارشناس سوم دمو", unit: third);
        await DemoUser("dm_ord.none", "آبتین بی‌واحد دمو");
        await app.Db.Exec("""
            update iam.org_units set manager_id = @ceo where id = @root;
            update iam.org_units set manager_id = @deputy where id = @first;
            update iam.org_units set manager_id = @head where id = @office;
            update iam.org_units set manager_id = @other where id = @second;
            """, new { root, first, office, second, ceo, deputy, head, other });

        await Demo(true);
        try
        {
            using var anyone = From(IPAddress.Parse("10.20.2.9"));
            var (status, body) = await anyone.Send(HttpMethod.Get, "/api/auth/demo");
            Assert.Equal(200, status);
            var order = body!["accounts"]!.AsArray().Select(a => a!.Str("username")).Where(u => u.StartsWith("dm_ord.", StringComparison.Ordinal));
            // the root's manager, the root's others; the first deputy's unit (its manager first), its office; the second;
            // the third; no unit last
            Assert.Equal(["dm_ord.ceo", "dm_ord.admin", "dm_ord.first", "dm_ord.expert", "dm_ord.office", "dm_ord.second", "dm_ord.third", "dm_ord.none"], order);
        }
        finally { await Demo(false); }
    }

    [DbFact]
    public async Task ADemoSignInOpensASessionAndIsAudited()
    {
        var id = await DemoUser("dm_in.a");
        var from = IPAddress.Parse("10.20.3.1");
        await Demo(true);
        try
        {
            var r = await SignIn(id, from);
            Assert.Equal(200, r.Status);
            Assert.Equal("ok", r.Body.Str("status"));
            Assert.NotNull(r.Session);
            Assert.Equal("dm_in.a", await Me(r.Session!, from));
            Assert.Equal(1, await Audits("auth.demo_signin", id));
            Assert.Equal(id, await app.Db.Scalar<Guid?>("select actor_id from core.audit_log where action = 'auth.demo_signin' and object_id = @id", new { id = id.ToString() }));
            // nothing was guessed: no failure counted, and the sign-in is the account's
            Assert.NotNull(await app.Db.Scalar<DateTime?>("select last_login_at from iam.users where id = @id", new { id }));

            // the CSRF header, as every state-changing request of a browser
            var forged = await Post("/api/auth/demo/signin", new { userId = id }, from, csrf: false);
            Assert.Equal((403, "csrf", null), (forged.Status, forged.Code, forged.Session));
            // no account named: told, not signed in
            var none = await Post("/api/auth/demo/signin", new { }, from);
            Assert.Equal((422, null), (none.Status, none.Session));
        }
        finally { await Demo(false); }
    }

    [DbFact]
    public async Task OnlyAnActiveDemoAccountIsSignedInto()
    {
        var real = await app.User("dm_who.real");
        var disabled = await DemoUser("dm_who.disabled");
        var deleted = await DemoUser("dm_who.deleted");
        var locked = await DemoUser("dm_who.locked");
        var service = await DemoUser("dm_who.service");
        var emergency = await DemoUser("dm_who.emergency");
        var directory = await DemoUser("dm_who.directory");
        await app.Db.Exec("""
            update iam.users set status = 'disabled' where id = @disabled;
            update iam.users set deleted_at = now() where id = @deleted;
            update iam.users set locked_until = now() + interval '10 minutes' where id = @locked;
            update iam.users set is_service = true, password_hash = null where id = @service;
            update iam.users set emergency = true where id = @emergency;
            update iam.users set source = 'ldap', password_hash = null where id = @directory;
            """, new { disabled, deleted, locked, service, emergency, directory });
        var from = IPAddress.Parse("10.20.4.1");
        await Demo(true);
        try
        {
            // a real account is never signed into without its password, nor a marked one that is not a person's local one
            foreach (var other in new[] { real, deleted, service, emergency, directory, Guid.NewGuid() })
            {
                var r = await SignIn(other, from);
                Assert.True(r is { Status: 404, Session: null }, $"{other}: {r.Status} {r.Code}");
            }
            var off = await SignIn(disabled, from);
            Assert.Equal((403, "inactive", null), (off.Status, off.Code, off.Session));
            Assert.Equal(1, await app.Db.Scalar<long>("""
                select count(*) from core.audit_log where action = 'auth.login_failed' and object_id = @id and details->>'reason' = 'disabled' and details->>'method' = 'demo'
                """, new { id = disabled.ToString() }));
            var shut = await SignIn(locked, from);
            Assert.Equal((423, "locked", null), (shut.Status, shut.Code, shut.Session));
            Assert.True(await app.Db.Scalar<bool>("select locked_until > now() from iam.users where id = @locked", new { locked }));
            Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from iam.sessions where user_id = any(@ids)",
                new { ids = new[] { real, disabled, deleted, locked, service, emergency, directory } }));
            Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from core.audit_log where action = 'auth.demo_signin' and object_id = any(@ids)",
                new { ids = new[] { real, disabled, deleted, locked, service, emergency, directory }.Select(x => x.ToString()).ToArray() }));

            // closed local sign-in closes it too (a system administrator excepted, as at the password's sign-in)
            var person = await DemoUser("dm_who.person");
            var admin = await DemoUser("dm_who.admin", admin: true);
            await SignInKit.Security(app, s => s.AllowLocalLogin = false);
            try
            {
                var closed = await SignIn(person, from);
                Assert.Equal((403, "local_disabled", null), (closed.Status, closed.Code, closed.Session));
                Assert.Equal(200, (await SignIn(admin, from)).Status);
            }
            finally { await SignInKit.Security(app, s => s.AllowLocalLogin = true); }
            Assert.Equal(200, (await SignIn(person, from)).Status);
        }
        finally { await Demo(false); }
    }

    [DbFact]
    public async Task TheNetworkPolicyAppliesToDemoSignInAndSwitch()
    {
        var named = await DemoUser("dm_net.named");
        var other = await DemoUser("dm_net.other");
        await Demo(true);
        try
        {
            // a rule that names the account: from the office only
            await SignInKit.Security(app, s => s.NetworkRules = [new NetworkRule { Name = "دفتر مرکزی", PrincipalType = "user", PrincipalId = named, Networks = ["10.20.0.0/16"] }]);
            try
            {
                var outside = await SignIn(named, Outside);
                Assert.Equal((403, "network_not_allowed", null), (outside.Status, outside.Code, outside.Session));
                Assert.Equal(1, await app.Db.Scalar<long>("""
                    select count(*) from core.audit_log where action = 'auth.login_failed' and object_id = @id and details->>'reason' = 'network'
                      and details->>'rule' = 'دفتر مرکزی' and details->>'method' = 'demo'
                    """, new { id = named.ToString() }));
                Assert.Equal(200, (await SignIn(named, Office)).Status);

                // a switch to the account from outside is refused alike, and the session it came from goes on
                var mine = await SignIn(other, Outside);
                Assert.Equal(200, mine.Status);
                var refused = await Post("/api/auth/demo/switch", new { userId = named }, Outside, mine.Session);
                Assert.Equal((403, "network_not_allowed", null), (refused.Status, refused.Code, refused.Session));
                Assert.Equal("dm_net.other", await Me(mine.Session!, Outside));
            }
            finally { await SignInKit.Security(app, s => s.NetworkRules = []); }

            // the allow list, before any account is looked up: from outside not even a missing one is told
            await SignInKit.Security(app, s => s.IpAllowList = ["10.20.0.0/16"]);
            try
            {
                foreach (var anyone in new[] { other, Guid.NewGuid() })
                {
                    var r = await SignIn(anyone, Outside);
                    Assert.Equal((403, "network_not_allowed", null), (r.Status, r.Code, r.Session));
                }
                Assert.Equal(200, (await SignIn(other, Office)).Status);
            }
            finally { await SignInKit.Security(app, s => s.IpAllowList = []); }
        }
        finally { await Demo(false); }
    }

    [DbFact]
    public async Task TwoStepSignInAppliesToDemoSignIn()
    {
        var plain = await DemoUser("dm_mfa.plain");
        var enrolled = await DemoUser("dm_mfa.enrolled");
        var secret = await SignInKit.EnrolMfa(app, enrolled);
        var from = IPAddress.Parse("10.20.5.1");
        await Demo(true);
        try
        {
            // enrolled: the session owes the code, as a Windows sign-in's, until /api/auth/mfa/verify
            var owes = await SignIn(enrolled, from);
            Assert.Equal((200, "mfa_verify_required"), (owes.Status, owes.Body.Str("status")));
            using (var c = From(from, owes.Session))
            {
                Assert.False((await c.GetJson("/api/auth/me"))["mfaPassed"]!.GetValue<bool>());
                Assert.Equal((403, "mfa_required"), await Workspaces(c));
                Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/verify", new { code = Totp.Code(secret, DateTime.UtcNow) }));
                Assert.Equal((200, ""), await Workspaces(c));
            }

            // the policy demands it of everyone: the unenrolled person's session reaches only the enrolment
            await SignInKit.Security(app, s => s.MfaRequired = "all");
            try
            {
                var setup = await SignIn(plain, from);
                Assert.Equal((200, "mfa_setup_required"), (setup.Status, setup.Body.Str("status")));
                using var c = From(from, setup.Session);
                Assert.Equal((403, "mfa_required"), await Workspaces(c));
                Assert.Equal(200, await c.Status(HttpMethod.Post, "/api/auth/mfa/setup"));
                Assert.Equal(1, await app.Db.Scalar<long>("""
                    select count(*) from core.audit_log where action = 'auth.demo_signin' and object_id = @id and details->>'mfaPending' = 'true'
                    """, new { id = plain.ToString() }));
            }
            finally { await SignInKit.Security(app, s => s.MfaRequired = "none"); }
            Assert.Equal("ok", (await SignIn(plain, from)).Body.Str("status"));
        }
        finally { await Demo(false); }
    }

    private static async Task<(int Status, string Code)> Workspaces(HttpClient c)
    {
        var (status, body) = await c.Send(HttpMethod.Get, "/api/workspaces");
        return (status, status == 200 ? "" : body.Str("code"));
    }

    [DbFact]
    public async Task ASwitchEndsTheSessionItComesFromAndIsAudited()
    {
        var a = await DemoUser("dm_sw.a");
        var b = await DemoUser("dm_sw.b");
        var real = await app.User("dm_sw.real");
        var from = IPAddress.Parse("10.20.6.1");
        await Demo(true);
        try
        {
            var first = await SignIn(a, from);
            Assert.Equal(200, first.Status);
            var switched = await Post("/api/auth/demo/switch", new { userId = b }, from, first.Session);
            Assert.Equal((200, "ok"), (switched.Status, switched.Body.Str("status")));
            Assert.NotNull(switched.Session);
            Assert.NotEqual(first.Session, switched.Session);
            Assert.Equal("dm_sw.b", await Me(switched.Session!, from));
            // the session it came from has ended
            Assert.Null(await Me(first.Session!, from));
            Assert.NotNull(await app.Db.Scalar<DateTime?>("select revoked_at from iam.sessions where id = @sid", new { sid = Tokens.Sha256(first.Session!) }));
            var audit = await app.Db.Row("""
                select actor_id::text as actor, details from core.audit_log where action = 'auth.demo_switch' and object_id = @id order by at desc, id desc limit 1
                """, new { id = b.ToString() });
            Assert.Equal(a.ToString(), audit.Str("actor"));
            Assert.Equal(a.ToString(), audit!["details"].Str("from"));
            Assert.Equal(b.ToString(), audit["details"].Str("to"));
            Assert.Equal("dm_sw.a", audit["details"].Str("fromUsername"));
            Assert.Equal("dm_sw.b", audit["details"].Str("toUsername"));

            // to the account in use: told, nothing ends
            var same = await Post("/api/auth/demo/switch", new { userId = b }, from, switched.Session);
            Assert.Equal((400, "same_account", null), (same.Status, same.Code, same.Session));
            // to an account that is not a demo account: refused, and the session goes on
            var toReal = await Post("/api/auth/demo/switch", new { userId = real }, from, switched.Session);
            Assert.Equal((404, null), (toReal.Status, toReal.Session));
            Assert.Equal("dm_sw.b", await Me(switched.Session!, from));
            Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from iam.sessions where user_id = @real", new { real }));
            // signed out, nobody switches
            Assert.Equal(401, (await Post("/api/auth/demo/switch", new { userId = a }, from)).Status);

            // any session may switch, as signing out and signing in with one click would
            var password = await Post("/api/auth/login", new { username = "dm_sw.real", password = "Test-Pass-12345" }, from);
            var fromReal = await Post("/api/auth/demo/switch", new { userId = a }, from, password.Session);
            Assert.Equal(200, fromReal.Status);
            Assert.Equal("dm_sw.a", await Me(fromReal.Session!, from));
            Assert.Null(await Me(password.Session!, from));
            Assert.Equal(1, await app.Db.Scalar<long>("select count(*) from core.audit_log where action = 'auth.demo_switch' and actor_id = @real",
                new { real }));
        }
        finally { await Demo(false); }
    }

    /// <summary>A token is no browser's session: it switches nobody and signs nobody in, whatever its scopes, while the
    /// list stays anyone's.</summary>
    [DbFact]
    public async Task AnApiTokenGetsSessionRequired()
    {
        var a = await DemoUser("dm_tok.a");
        var b = await DemoUser("dm_tok.b");
        var tokens = new List<string>();
        foreach (var scopes in new[] { Array.Empty<string>(), ["workspaces"], ApiScopes.Catalog.Select(c => c.Code).ToArray() })
        {
            var token = "rv_" + Tokens.New();
            await app.Db.Exec("""
                insert into iam.api_tokens (id, user_id, name, token_hash, scopes, expires_at)
                values (gen_random_uuid(), @a, 'integration', @hash, @scopes, now() + interval '1 day')
                """, new { a, hash = Tokens.Sha256(token), scopes });
            tokens.Add(token);
        }
        await Demo(true);
        try
        {
            foreach (var token in tokens)
            {
                var client = app.TokenClient(token, IPAddress.Parse("10.20.7.1"));
                var (switchStatus, switchBody) = await client.Send(HttpMethod.Post, "/api/auth/demo/switch", new { userId = b });
                Assert.Equal((403, "session_required"), (switchStatus, switchBody.Str("code")));
                var (signInStatus, signInBody) = await client.Send(HttpMethod.Post, "/api/auth/demo/signin", new { userId = b });
                Assert.Equal((403, "session_required"), (signInStatus, signInBody.Str("code")));
                Assert.Equal(200, await client.Status(HttpMethod.Get, "/api/auth/demo"));
            }
            Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from iam.sessions where user_id = any(@ids)", new { ids = new[] { a, b } }));
            Assert.Equal(0, await Audits("auth.demo_switch", b));
        }
        finally { await Demo(false); }
    }

    [DbFact]
    public async Task TheHealthPageWarnsWhileDemoModeIsOn()
    {
        await app.User("dm_health.admin", admin: true);
        await DemoUser("dm_health.a");
        var admin = await app.Login("dm_health.admin");
        async Task<JsonNode?> Check() =>
            (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray().FirstOrDefault(c => c!.Str("key") == "demo");
        await Demo(false);
        Assert.Null(await Check());
        await Demo(true);
        try
        {
            var check = await Check();
            Assert.Equal("warning", check.Str("status"));
            Assert.StartsWith("حالت نمایشی روشن است", check.Str("message"));

            // the users page tells demo accounts apart
            var users = (await admin.GetJson("/api/admin/users?q=dm_health"))["items"]!.AsArray();
            Assert.True(users.Single(u => u!.Str("username") == "dm_health.a")!["demo"]!.GetValue<bool>());
            Assert.False(users.Single(u => u!.Str("username") == "dm_health.admin")!["demo"]!.GetValue<bool>());
        }
        finally { await Demo(false); }
    }
}
