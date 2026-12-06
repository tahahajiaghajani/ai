using Dapper;
using Npgsql;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// An account taken out of service has no live session, whichever way it left: the user page, the users import, the
/// directory (a sign-in that finds the account disabled there, a sync that finds it disabled or gone) or a statement
/// from outside the server. Its sessions stop at once (the validation cache does not keep them) and stay ended: enabling
/// the account again does not bring them back.
/// </summary>
public class SessionEndTests(AdminApp app) : IClassFixture<AdminApp>
{
    private Task<long> Unrevoked(Guid userId) =>
        app.Db.Scalar<long>("select count(*) from iam.sessions where user_id = @userId and revoked_at is null", new { userId });

    private async Task ConfigureDirectory() => await app.Get<SettingsService>().Set(new DirectorySettings
    {
        Enabled = true, Host = "dc1.bank.local", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword, BaseDn = "DC=bank,DC=local",
        UserBaseDn = "OU=Staff,DC=bank,DC=local", UserFilter = "(&(objectCategory=person)(objectClass=user))", Domain = "BANK", UpnSuffix = "bank.local",
        MapDepartments = false, CreateUsersOnLogin = true, SyncEnabled = false, DisableMissingUsers = true,
    }, null);

    [DbFact]
    public async Task AnAccountTheUsersImportDisablesIsSignedOut()
    {
        await app.User("se_sys", admin: true);
        var sys = await app.Login("se_sys");
        var id = await app.User("se_imported");
        var client = await app.Login("se_imported");
        Assert.Equal(200, await client.Status(HttpMethod.Get, "/api/auth/me")); // validated, and cached

        var result = await sys.PostJson("/api/admin/users/import", new
        {
            rows = new[] { new { row = 1, username = "se_imported", status = "غیرفعال" } }, mode = "upsert", source = "local",
        });
        Assert.Equal(1, result["updated"]!.GetValue<int>());
        Assert.Equal(401, await client.Status(HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(0, await Unrevoked(id));

        // enabled again: the account signs in anew, the old session stays ended
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/admin/users/{id}/enable", new { }));
        Assert.Equal(401, await client.Status(HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(200, await (await app.Login("se_imported")).Status(HttpMethod.Get, "/api/auth/me"));
    }

    [DbFact]
    public async Task AnAccountTheDirectoryDisablesIsSignedOut()
    {
        var ldap = app.Ldap;
        await ConfigureDirectory();
        ldap.AddUser("se.stay", "Stays Here", "Stay-Pass-1");
        var leaver = ldap.AddUser("se.leave", "Leaves Soon", "Leave-Pass-1");
        var off = ldap.AddUser("se.off", "Turned Off", "Off-Pass-1");
        var atSignIn = ldap.AddUser("se.signin", "Off At Sign In", "Signin-Pass-1");
        var clients = new Dictionary<string, HttpClient>
        {
            ["se.leave"] = await app.Login("se.leave", "Leave-Pass-1"),
            ["se.off"] = await app.Login("se.off", "Off-Pass-1"),
            ["se.signin"] = await app.Login("se.signin", "Signin-Pass-1"),
        };
        var ids = new Dictionary<string, Guid>();
        foreach (var (name, client) in clients)
        {
            ids[name] = await app.Db.Scalar<Guid>("select id from iam.users where username = @name", new { name });
            Assert.Equal(200, await client.Status(HttpMethod.Get, "/api/auth/me")); // validated, and cached
        }

        // the sync: one account is gone from the directory, one is disabled there
        ldap.Entries.TryRemove(leaver.Dn, out _);
        ldap.SetAttribute(off.Dn, "userAccountControl", "514");
        await app.Get<DirectoryService>().Sync("test", null, default);
        foreach (var name in new[] { "se.leave", "se.off" })
        {
            Assert.Equal("disabled", await app.Db.Scalar<string>("select status from iam.users where id = @id", new { id = ids[name] }));
            Assert.Equal(401, await clients[name].Status(HttpMethod.Get, "/api/auth/me"));
            Assert.Equal(0, await Unrevoked(ids[name]));
        }

        // a sign-in that finds the account disabled in the directory (which still lets it bind)
        ldap.SetAttribute(atSignIn.Dn, "userAccountControl", "514");
        ldap.BindDisabledAccounts = true;
        try { Assert.Equal(401, (await app.CookieClient().Send(HttpMethod.Post, "/api/auth/login", new { username = "se.signin", password = "Signin-Pass-1" })).Status); }
        finally { ldap.BindDisabledAccounts = false; }
        Assert.Equal("disabled", await app.Db.Scalar<string>("select status from iam.users where id = @id", new { id = ids["se.signin"] }));
        Assert.Equal(401, await clients["se.signin"].Status(HttpMethod.Get, "/api/auth/me"));
        Assert.Equal(0, await Unrevoked(ids["se.signin"]));
    }

    /// <summary>Whatever writes the account (here a statement from outside the server), out of service means no session.</summary>
    [DbFact]
    public async Task AnAccountOutOfServiceKeepsNoSessionWhateverWroteIt()
    {
        var disabledId = await app.User("se_sql_disabled");
        var deletedId = await app.User("se_sql_deleted");
        await app.Login("se_sql_disabled");
        await app.Login("se_sql_disabled");
        await app.Login("se_sql_deleted");
        await app.Db.Exec("update iam.users set status = 'disabled' where id = @disabledId", new { disabledId });
        await app.Db.Exec("update iam.users set deleted_at = now() where id = @deletedId", new { deletedId });
        Assert.Equal(0, await Unrevoked(disabledId));
        Assert.Equal(0, await Unrevoked(deletedId));
        await app.Db.Exec("update iam.users set status = 'active' where id = @disabledId", new { disabledId });
        Assert.Equal(0, await Unrevoked(disabledId));
    }

    /// <summary>
    /// A sign-in that checked the account while it was active, and a disable that commits before the sign-in writes its
    /// session: the session is refused (otherwise it would be written after the disable ended the account's sessions, and
    /// would live again once the account is enabled). The disable holds the account's row; the sign-in waits for it.
    /// </summary>
    [DbFact]
    public async Task ASignInThatADisableOvertookGetsNoSession()
    {
        var id = await app.User("se_race");
        await using var c = new NpgsqlConnection(app.Database.ConnectionString);
        await c.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("update iam.users set status = 'disabled' where id = @id", new { id }, tx);

        var signIn = Task.Run(async () =>
        {
            try
            {
                await app.Get<SessionStore>().Create(id, true, null, null);
                return 200;
            }
            catch (ApiException e) { return e.Status; }
        });
        // the sign-in waits for the account's row (the barrier: its statement is seen waiting for that lock)
        Assert.True(await app.Eventually(async () => signIn.IsCompleted || await app.Db.Scalar<bool>("""
            select exists(select 1 from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'
                          and query like '%last_login_at%')
            """)));
        await tx.CommitAsync();

        Assert.Equal(401, await signIn);
        Assert.Equal(0, await Unrevoked(id));
    }
}
