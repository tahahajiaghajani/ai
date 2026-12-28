using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Core.Seed;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

public class ApiTokenTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task TokensAreScopedExpiringAndRevocable()
    {
        // a custom global level with only the integrations permission
        var level = Guid.CreateVersion7();
        await app.Db.Exec("insert into iam.permission_levels (id, code, name, permissions, scope, sort) values (@level, 'integrator', 'یکپارچه‌ساز', @p, 'global', 900)",
            new { level, p = (long)(Perm.ManageIntegrations | Perm.ViewDirectory) });
        var devId = await app.User("t_dev");
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @devId, @level)",
            new { root = WellKnown.SystemSecurable, devId, level });
        app.Get<AccessService>().InvalidateSecurables();
        await app.User("t_plain");
        var dev = await app.Login("t_dev");
        var plain = await app.Login("t_plain");

        // no personal tokens: none for whoever lacks «integrations», and none for whoever holds it (a privileged right)
        Assert.Equal(403, await plain.Status(HttpMethod.Post, "/api/me/api-tokens", new { name = "x" }));
        var personal = await dev.Send(HttpMethod.Post, "/api/me/api-tokens", new { name = "x", scopes = new[] { "read" } });
        Assert.Equal((403, "service_account_required"), (personal.Status, personal.Body.Str("code")));

        // a service account's, made by someone who manages users
        await app.User("t_admin", admin: true);
        var admin = await app.Login("t_admin");
        var svc = await admin.PostJson("/api/admin/users", new { username = "svc.hr", displayName = "سامانهٔ منابع انسانی", isService = true });
        Assert.Null(svc["temporaryPassword"]);
        var svcId = svc.Str("id");
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/api-tokens", new { name = "x", userId = svcId, scopes = new[] { "everything" } }));
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/api-tokens", new { name = "x", userId = svcId, expiresAt = DateTime.UtcNow.AddYears(3) }));

        // read-only token: shown once, only its hash is stored
        var created = await admin.PostJson("/api/admin/api-tokens", new { name = "گزارش‌گیر", userId = svcId, scopes = new[] { "read" }, expiresAt = DateTime.UtcNow.AddDays(30) });
        var token = created.Str("token");
        Assert.StartsWith("rv_", token);
        Assert.Equal(Tokens.Sha256(token), await app.Db.Scalar<string>("select token_hash from iam.api_tokens where id = @id::uuid", new { id = created.Str("id") }));
        Assert.Empty(await app.Db.Query<string>("select name from iam.api_tokens where token_hash = @token", new { token }));
        var reader = app.TokenClient(token);
        var me = await reader.GetJson("/api/auth/me");
        Assert.Equal("svc.hr", me["user"].Str("username"));
        Assert.Equal(200, await reader.Status(HttpMethod.Get, "/api/me/delegations"));
        var write = await reader.Send(HttpMethod.Post, "/api/me/delegations", new { toUserId = Guid.NewGuid(), validTo = DateTime.UtcNow.AddDays(1) });
        Assert.Equal(403, write.Status);
        Assert.Equal("token_scope", write.Body.Str("code"));

        // area scope: only the workspaces API
        var ws = await admin.PostJson("/api/admin/api-tokens", new { name = "فضاها", userId = svcId, scopes = new[] { "workspaces" } });
        var wsClient = app.TokenClient(ws.Str("token"));
        Assert.Equal(200, await wsClient.Status(HttpMethod.Get, "/api/workspaces"));
        Assert.Equal(403, await wsClient.Status(HttpMethod.Get, "/api/me/delegations"));
        Assert.Equal(403, await wsClient.Status(HttpMethod.Get, "/api/kartable/counts"));
        // the processes scope covers the kartable and the incidents list (their own checks still apply)
        var proc = app.TokenClient((await admin.PostJson("/api/admin/api-tokens", new { name = "کارتابل", userId = svcId, scopes = new[] { "processes" } })).Str("token"));
        Assert.Equal(200, await proc.Status(HttpMethod.Get, "/api/kartable/counts"));
        Assert.NotEqual("token_scope", (await proc.Send(HttpMethod.Get, "/api/incidents")).Body.Str("code"));
        Assert.Equal(403, await proc.Status(HttpMethod.Get, "/api/workspaces"));
        // … but not its owner's delegate: named and recalled in the person's own session only, never by an integration
        Assert.Equal(200, await proc.Status(HttpMethod.Get, "/api/kartable/delegations"));
        var standIn = await app.User("t_standin");
        var named = await proc.Send(HttpMethod.Post, "/api/kartable/delegations", new { toUserId = standIn, validTo = DateTime.UtcNow.AddDays(3) });
        Assert.Equal((403, "session_required"), (named.Status, named.Body.Str("code")));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.delegations where from_user = @svcId::uuid", new { svcId }));
        var byAdmin = await admin.PostJson("/api/admin/delegations", new { fromUserId = svcId, toUserId = standIn, validTo = DateTime.UtcNow.AddDays(3) });
        var recalled = await proc.Send(HttpMethod.Delete, $"/api/kartable/delegations/{byAdmin.Str("id")}");
        Assert.Equal((403, "session_required"), (recalled.Status, recalled.Body.Str("code")));
        Assert.Null(await app.Db.Scalar<DateTime?>("select revoked_at from iam.delegations where id = @id::uuid", new { id = byAdmin.Str("id") }));

        // revocation and expiry take effect at once
        await admin.DeleteJson($"/api/admin/api-tokens/{created.Str("id")}");
        Assert.Equal(401, await reader.Status(HttpMethod.Get, "/api/auth/me"));
        await app.Db.Exec("update iam.api_tokens set expires_at = now() - interval '1 minute' where id = @id::uuid", new { id = ws.Str("id") });
        Assert.Equal(401, await wsClient.Status(HttpMethod.Get, "/api/workspaces"));
        Assert.Equal(401, await app.TokenClient("rv_not-a-token").Status(HttpMethod.Get, "/api/auth/me"));

        // tokens for someone else: only service accounts, and only with "manage users"
        var plainId = await app.Db.Scalar<Guid>("select id from iam.users where username = 't_plain'");
        Assert.Equal(403, await admin.Status(HttpMethod.Post, "/api/admin/api-tokens", new { name = "x", userId = plainId, scopes = new[] { "read" } }));
        Assert.Equal(403, await dev.Status(HttpMethod.Post, "/api/admin/api-tokens", new { name = "x", userId = svcId, scopes = new[] { "read" } }));
        var svcToken = await admin.PostJson("/api/admin/api-tokens", new { name = "همگام‌سازی", userId = svcId, scopes = new[] { "identity" } });
        var hr = app.TokenClient(svcToken.Str("token"));
        Assert.Equal("svc.hr", (await hr.GetJson("/api/auth/me"))["user"].Str("username"));
        // a service account never signs in interactively
        Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "svc.hr", password = "anything-at-all" })).Status);
        var list = await admin.GetJson("/api/admin/api-tokens");
        Assert.Equal(4, list.AsArray().Count);
        Assert.Contains(list.AsArray(), t => t!.Str("state") == "revoked");
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'api_token.created') and not exists(select 1 from core.audit_log where position('rv_' in coalesce(details::text, '')) > 0)"));
    }

    [DbFact]
    public async Task SessionsListedAndRevoked()
    {
        await app.User("s_admin", levels: [BuiltinLevels.SecurityAdmin]);
        var victimId = await app.User("s_victim");
        var admin = await app.Login("s_admin");
        var victim = await app.Login("s_victim");
        var sessions = await admin.GetJson($"/api/admin/sessions?userId={victimId}");
        Assert.Equal(1, sessions["total"]!.GetValue<int>());
        await admin.DeleteJson($"/api/admin/sessions/{sessions["items"]![0].Str("id")}");
        Assert.Equal(401, await victim.Status(HttpMethod.Get, "/api/auth/me"));
        victim = await app.Login("s_victim");
        await admin.PostJson($"/api/admin/users/{victimId}/revoke-sessions", new { });
        Assert.Equal(401, await victim.Status(HttpMethod.Get, "/api/auth/me"));
    }
}

public class DirectoryTests(AdminApp app) : IClassFixture<AdminApp>
{
    private async Task<(HttpClient Admin, Guid Group, Guid Unit)> Configure(bool sso = false)
    {
        await app.Db.Exec("delete from iam.users where username = 'dir_admin'");
        await app.User("dir_admin", admin: true);
        var admin = await app.Login("dir_admin");
        var group = Guid.Parse((await admin.PostJson("/api/admin/groups", new { name = "کارشناسان اعتبارات " + Guid.NewGuid().ToString("N")[..4] })).Str("id"));
        var unit = Guid.Parse((await admin.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "اداره اعتبارات " + Guid.NewGuid().ToString("N")[..4] })).Str("id"));
        // saved through the settings service (core's PUT /api/admin/settings/{key} currently fails on its audit call)
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", Port = 636, Security = "ldaps", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword,
            BaseDn = "DC=bank,DC=local", UserBaseDn = "OU=Staff,DC=bank,DC=local", GroupBaseDn = "OU=Groups,DC=bank,DC=local",
            UserFilter = "(&(objectCategory=person)(objectClass=user))", GroupFilter = "(objectClass=group)", Domain = "BANK", UpnSuffix = "bank.local",
            ImportGroups = true, GroupMappings = [new DirectoryGroupMapping { DirectoryGroup = "Loan Officers", GroupId = group }],
            MapDepartments = true, UnitMappings = [new DirectoryUnitMapping { Department = "اعتبارات", OrgUnitId = unit }],
            CreateUsersOnLogin = true, SyncEnabled = false, DisableMissingUsers = true, SsoEnabled = sso,
        }, null);
        return (admin, group, unit);
    }

    [DbFact]
    public async Task SignInCreatesAndMapsDirectoryUsers()
    {
        var ldap = app.Ldap;
        var loans = ldap.AddGroup("Loan Officers");
        var boss = ldap.AddUser("m.boss", "Mina Boss", "Boss-Pass-1", department: "اعتبارات", title: "رئیس اداره");
        ldap.AddUser("ali", "علی کاظمی", "Ali-Pass-1", department: "اعتبارات", title: "کارشناس", mail: "ali@bank.local", manager: boss.Dn, employeeId: "4455",
            memberOf: [loans.Dn]);
        ldap.AddUser("off", "غیرفعال", "Off-Pass-1", disabled: true);
        var (admin, group, unit) = await Configure();

        // the secret never goes back to the browser
        var settings = await admin.GetJson("/api/admin/settings/directory");
        Assert.Equal("••••••••", settings.Str("bindPassword"));

        // connection test with the form as it is (masked secret = the stored one)
        var test = await admin.PostJson("/api/admin/directory/test", new { settings, username = "ali" });
        Assert.True(test["ok"]!.GetValue<bool>(), test.ToJsonString());
        Assert.Equal("ali", test["person"].Str("username"));

        // first sign-in creates the account from the directory
        var meta = await app.Client().GetJson("/api/meta");
        Assert.True(meta["directory"]!.GetValue<bool>());
        var ali = await app.Login("BANK\\ali", "Ali-Pass-1");
        var me = await ali.GetJson("/api/auth/me");
        Assert.Equal("ldap", me["user"].Str("source"));
        Assert.Equal(unit.ToString(), me["user"].Str("orgUnitId"));
        var row = await app.Db.One<(string Title, string EmployeeNo, string Email, string DirectoryDn, Guid? ManagerId)>(
            "select title, employee_no, email::text, directory_dn, manager_id from iam.users where username = 'ali'");
        Assert.Equal("کارشناس", row.Title);
        Assert.Equal("4455", row.EmployeeNo);
        Assert.Null(row.ManagerId); // the manager signs in later or comes with the sync
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members gm join iam.users u on u.id = gm.user_id where u.username = 'ali' and gm.group_id = @group and gm.source = 'ldap')", new { group }));

        // wrong and empty passwords, disabled accounts, an unreachable server
        Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "ali", password = "nope" })).Status);
        Assert.Equal(400, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "ali", password = "" })).Status);
        Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "off", password = "Off-Pass-1" })).Status);
        Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "ghost", password = "x" })).Status);
        ldap.Down = true;
        Assert.Equal(503, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "m.boss", password = "Boss-Pass-1" })).Status);
        ldap.Down = false;

        // leaving the mapped group in the directory removes the membership at the next sign-in
        ldap.SetAttribute(ldap.Entries.Keys.First(k => k.StartsWith("CN=علی")), "memberOf");
        await app.Login("ali", "Ali-Pass-1");
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members gm join iam.users u on u.id = gm.user_id where u.username = 'ali' and gm.group_id = @group)", new { group }));

        // a local account is never taken over by a directory account of the same name
        await app.User("ghost2");
        ldap.AddUser("ghost2", "Ghost", "Ghost-Pass-1");
        Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "ghost2", password = "Ghost-Pass-1" })).Status);
    }

    [DbFact]
    public async Task ScheduledSyncAndWindowsSignOn()
    {
        var ldap = app.Ldap;
        var head = ldap.AddUser("s.head", "Sara Head", "Head-Pass-1", ou: "OU=Staff,DC=bank,DC=local", department: "اعتبارات");
        var u1 = ldap.AddUser("s.one", "User One", "One-Pass-1", department: "ناشناخته", manager: head.Dn);
        var u2 = ldap.AddUser("s.two", "User Two", "Two-Pass-1", manager: head.Dn);
        var inner = ldap.AddGroup("Tellers", members: [u1.Dn]);
        ldap.AddGroup("Branch Staff", members: [u2.Dn, inner.Dn]);
        ldap.AddGroup("Loan Officers", members: [u2.Dn]);
        var (admin, group, unit) = await Configure(sso: true);

        var job = await admin.PostJson("/api/admin/directory/sync", new { });
        var done = await app.WaitJob(Guid.Parse(job.Str("jobId")));
        Assert.Equal("done", done.Status);
        var run = await admin.GetJson("/api/admin/directory/status");
        Assert.Equal("ok", run["lastRun"].Str("status"));
        Assert.True(run["users"]!.GetValue<int>() >= 3);

        var users = (await app.Db.Query<(string Username, Guid? ManagerId, Guid? OrgUnitId, string Status)>(
            "select username::text, manager_id, org_unit_id, status from iam.users where source = 'ldap'")).ToDictionary(x => x.Username);
        var headId = await app.Db.Scalar<Guid>("select id from iam.users where username = 's.head'");
        Assert.Equal(headId, users["s.one"].ManagerId);
        Assert.Equal(unit, users["s.head"].OrgUnitId);

        // imported directory groups are read-only and keep the nesting
        var staff = await app.Db.Scalar<Guid>("select id from iam.groups where name = 'Branch Staff' and kind = 'ldap'");
        var tellers = await app.Db.Scalar<Guid>("select id from iam.groups where name = 'Tellers' and kind = 'ldap'");
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_groups where parent_id = @staff and child_id = @tellers)", new { staff, tellers }));
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{staff}/members", new { userIds = new[] { headId } }));
        var oneId = await app.Db.Scalar<Guid>("select id from iam.users where username = 's.one'");
        var principals = await app.Get<AccessService>().Principals(oneId);
        Assert.Contains(staff, principals.Groups);
        // mapped local group got the directory group's members
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members gm join iam.users u on u.id = gm.user_id where u.username = 's.two' and gm.group_id = @group)", new { group }));

        // someone removed from the directory is disabled at the next sync
        ldap.Entries.TryRemove(u2.Dn, out _);
        var job2 = await admin.PostJson("/api/admin/directory/sync", new { });
        Assert.Equal("done", (await app.WaitJob(Guid.Parse(job2.Str("jobId")))).Status);
        Assert.Equal("disabled", await app.Db.Scalar<string>("select status from iam.users where username = 's.two'"));
        // a broken filter that finds nobody disables nobody
        ldap.Entries.TryRemove(u1.Dn, out _);
        ldap.Entries.TryRemove(head.Dn, out _);
        foreach (var k in ldap.Entries.Keys.Where(k => k.Contains("OU=Staff")).ToList()) ldap.Entries.TryRemove(k, out _);
        var job3 = await admin.PostJson("/api/admin/directory/sync", new { });
        Assert.Equal("done", (await app.WaitJob(Guid.Parse(job3.Str("jobId")))).Status);
        Assert.Equal("active", await app.Db.Scalar<string>("select status from iam.users where username = 's.head'"));

        // Windows single sign-on resolves DOMAIN\user to the directory account
        var dir = app.Get<DirectoryService>();
        Assert.Equal(headId, await dir.ResolveWindowsUser("BANK\\s.head", default));
        Assert.Equal(headId, await dir.ResolveWindowsUser("s.head@bank.local", default));
        Assert.Null(await dir.ResolveWindowsUser("OTHER\\s.head", default));
        Assert.Null(await dir.ResolveWindowsUser("BANK\\dir_admin", default)); // local account, never by Windows identity
    }
}

public class DirectoryIdentityTests(AdminApp app) : IClassFixture<AdminApp>
{
    private async Task<Guid> Configure(string? domain = "BANK", string? upn = "bank.local", string? baseDn = "DC=bank,DC=local")
    {
        var vaultGroup = await app.Db.Scalar<Guid?>("select id from iam.groups where name = 'نگهبانان خزانه'");
        if (vaultGroup is null)
        {
            vaultGroup = Guid.CreateVersion7();
            await app.Db.Exec("insert into iam.groups (id, name, kind) values (@vaultGroup, 'نگهبانان خزانه', 'local')", new { vaultGroup });
        }
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword, BaseDn = baseDn,
            UserBaseDn = "OU=Staff,DC=bank,DC=local", Domain = domain, UpnSuffix = upn, MapDepartments = false, CreateUsersOnLogin = true,
            SyncEnabled = false, DisableMissingUsers = true, SsoEnabled = true,
            GroupMappings = [new DirectoryGroupMapping { DirectoryGroup = "Vault Keepers", GroupId = vaultGroup.Value }],
        }, null);
        return vaultGroup.Value;
    }

    private Task<bool> Audited(string action, Guid objectId, string? userId = null) => app.Db.Scalar<bool>("""
        select exists(select 1 from core.audit_log where action = @action and object_id = @oid
                      and (@userId::text is null or details::text like '%' || @userId || '%'))
        """, new { action, oid = objectId.ToString(), userId });

    [DbFact]
    public async Task AReusedAccountNameIsNotHandedToSomeoneElse()
    {
        var ldap = app.Ldap;
        var vault = await Configure();
        var keepers = ldap.AddGroup("Vault Keepers");
        var former = ldap.AddUser("a.ahmadi", "Ali Ahmadi", "Old-Pass-1", memberOf: [keepers.Dn]);
        await app.Login("a.ahmadi", "Old-Pass-1");
        var account = await app.Db.One<(Guid Id, string ExternalId)>("select id, external_id from iam.users where username = 'a.ahmadi'");
        // the directory-managed membership is audited like a manual one, in both directions
        Assert.True(await Audited("group.members_added", vault, account.Id.ToString()));
        ldap.SetAttribute(former.Dn, "memberOf");
        await app.Login("a.ahmadi", "Old-Pass-1");
        Assert.True(await Audited("group.member_removed", vault, account.Id.ToString()));

        // Ali leaves; the same sAMAccountName goes to a different person (a new directory object)
        ldap.Entries.TryRemove(former.Dn, out _);
        ldap.AddUser("a.ahmadi", "Amir Ahmadi", "New-Pass-1");
        Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "a.ahmadi", password = "New-Pass-1" })).Status);
        Assert.Null(await app.Get<DirectoryService>().ResolveWindowsUser("BANK\\a.ahmadi", default));
        var stats = await app.Get<DirectoryService>().Sync("test", null, default);
        Assert.Contains(stats["problems"]!.AsArray(), p => p!.GetValue<string>().Contains("a.ahmadi"));
        Assert.Equal(account.ExternalId, await app.Db.Scalar<string>("select external_id from iam.users where id = @id", new { id = account.Id }));
        Assert.Equal("disabled", await app.Db.Scalar<string>("select status from iam.users where id = @id", new { id = account.Id }));
    }

    [DbFact]
    public async Task AnAccountDisabledInTheDirectoryIsDisabledAndAudited()
    {
        var ldap = app.Ldap;
        await Configure();
        var e = ldap.AddUser("d.off", "Dara Off", "Off-Pass-1");
        await app.Login("d.off", "Off-Pass-1");
        var id = await app.Db.Scalar<Guid>("select id from iam.users where username = 'd.off'");
        ldap.SetAttribute(e.Dn, "userAccountControl", "514");
        ldap.BindDisabledAccounts = true;
        try { Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "d.off", password = "Off-Pass-1" })).Status); }
        finally { ldap.BindDisabledAccounts = false; }
        Assert.Equal("disabled", await app.Db.Scalar<string>("select status from iam.users where id = @id", new { id }));
        Assert.True(await Audited("user.disabled", id));
    }

    [DbFact]
    public async Task WindowsNamesFromUnknownDomainsAreRefused()
    {
        var ldap = app.Ldap;
        ldap.AddUser("k.karimi", "Kian Karimi", "Kk-Pass-1");
        // no NetBIOS domain or UPN suffix: the base DN's domain is the only one accepted
        await Configure(domain: null, upn: null);
        var dir = app.Get<DirectoryService>();
        var id = await dir.ResolveWindowsUser("BANK\\k.karimi", default);
        Assert.NotNull(id);
        Assert.Equal(id, await dir.ResolveWindowsUser("k.karimi@bank.local", default));
        Assert.Null(await dir.ResolveWindowsUser("SUB\\k.karimi", default));
        Assert.Null(await dir.ResolveWindowsUser("k.karimi@sub.bank.local", default));
        // nothing to recognise at all: refused rather than mapped by the bare name
        await Configure(domain: null, upn: null, baseDn: null);
        Assert.Null(await dir.ResolveWindowsUser("BANK\\k.karimi", default));
    }
}
