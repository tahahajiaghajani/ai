using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The directory section hands out memberships and decides who signs in as which directory account: an administrator
/// who is not a system administrator saves it only within their own global rights.
/// </summary>
public class DirectorySettingsGuardTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    private async Task<JsonObject> Form(HttpClient c) => (await c.GetJson("/api/admin/settings/directory")).AsObject();

    private static JsonArray Mapping(string directoryGroup, string groupId) =>
        [new JsonObject { ["directoryGroup"] = directoryGroup, ["groupId"] = groupId }];

    [DbFact]
    public async Task MappingsAndTheConnectionStayWithinTheEditorsRights()
    {
        // nothing the directory vouches for yet (the other test of this class may have left directory groups)
        await app.Db.Exec("update iam.groups set deleted_at = now() where kind = 'ldap'");
        await app.User("dg_sys", admin: true);
        var sys = await app.Login("dg_sys");
        await app.User("dg_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("dg_sec");
        async Task Grant(string type, string id, Guid level) =>
            await sys.PostJson($"/api/securables/{Root}/permissions", new { principalType = type, principalId = id, permissionLevelId = level });

        // «مدیران ارشد» holds system administration; «پشتیبانان» only what the security administrator holds too
        var seniors = (await sys.PostJson("/api/admin/groups", new { name = "مدیران ارشد (دایرکتوری)" })).Str("id");
        await Grant("group", seniors, BuiltinLevels.SystemAdmin.Id);
        var desk = (await sys.PostJson("/api/admin/groups", new { name = "پشتیبانان (دایرکتوری)" })).Str("id");
        await Grant("group", desk, BuiltinLevels.HelpDesk.Id);

        // the reported way: «Domain Users ← مدیران ارشد», saved together with the server
        var form = await Form(sys);
        form["groupMappings"] = new JsonArray();
        form["unitMappings"] = new JsonArray();
        form["defaultUnitId"] = null;
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(sec);
        form["enabled"] = true;
        form["host"] = "dc1.bank.local";
        form["bindDn"] = app.Ldap.ServiceDn;
        form["bindPassword"] = app.Ldap.ServicePassword;
        form["baseDn"] = "DC=bank,DC=local";
        form["groupMappings"] = Mapping("Domain Users", seniors);
        var refused = await sec.Send(HttpMethod.Put, "/api/admin/settings/directory", form);
        Assert.Equal(403, refused.Status);
        Assert.Empty((await app.Get<SettingsService>().Get<DirectorySettings>()).GroupMappings);

        // within their own rights the same form saves
        form["groupMappings"] = Mapping("Domain Users", desk);
        Assert.Equal(200, (await sec.Send(HttpMethod.Put, "/api/admin/settings/directory", form)).Status);

        // a department that lands people in a unit with rights they do not hold, and the default unit
        var aiUnit = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "واحد هوش (دایرکتوری)" })).Str("id");
        await Grant("org_unit", aiUnit, BuiltinLevels.AiAdmin.Id);
        var plainUnit = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "واحد ساده (دایرکتوری)" })).Str("id");
        form = await Form(sec);
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "هوش", ["orgUnitId"] = aiUnit } };
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(sec);
        form["defaultUnitId"] = aiUnit;
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form["defaultUnitId"] = plainUnit;
        Assert.Equal(200, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // a mapping must point at a local group and units must exist
        var dynamicGroup = (await sys.PostJson("/api/admin/groups", new { name = "پویای دایرکتوری", kind = "dynamic", rule = JsonNode.Parse("""{"field":"user.title","op":"eq","value":"x"}""") })).Str("id");
        form = await Form(sec);
        form["groupMappings"] = Mapping("Loan Officers", dynamicGroup);
        Assert.Equal(422, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(sec);
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "نیست", ["orgUnitId"] = Guid.NewGuid() } };
        Assert.Equal(422, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // a system administrator maps the privileged group; the security administrator can neither remove that
        // mapping nor point it elsewhere, but still saves the rest of the form
        form = await Form(sys);
        form["groupMappings"] = new JsonArray
        {
            new JsonObject { ["directoryGroup"] = "Domain Users", ["groupId"] = desk },
            new JsonObject { ["directoryGroup"] = "Raval Admins", ["groupId"] = seniors },
        };
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(sec);
        form["groupMappings"] = Mapping("Domain Users", desk);
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(sec);
        form["syncIntervalMinutes"] = 120;
        Assert.Equal(200, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal(2, (await app.Get<SettingsService>().Get<DirectorySettings>()).GroupMappings.Count);

        // the server now vouches for a group with system rights: who it is (host, account, filters) is the system
        // administrator's call, otherwise a server of one's own signs anybody into «Raval Admins»
        form = await Form(sec);
        form["host"] = "rogue.example.local";
        var rogue = await sec.Send(HttpMethod.Put, "/api/admin/settings/directory", form);
        Assert.Equal(403, rogue.Status);
        form = await Form(sec);
        form["userFilter"] = "(objectClass=*)";
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal("dc1.bank.local", (await app.Get<SettingsService>().Get<DirectorySettings>()).Host);
        form = await Form(sys);
        form["host"] = "dc2.bank.local";
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
    }

    [DbFact]
    public async Task AServerThatVouchesForPrivilegedAccountsIsTheSystemAdministratorsCall()
    {
        await app.User("dv_sys", admin: true);
        var sys = await app.Login("dv_sys");
        await app.User("dv_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("dv_sec");
        var form = await Form(sys);
        form["enabled"] = true;
        form["host"] = "dc1.bank.local";
        form["groupMappings"] = new JsonArray();
        form["unitMappings"] = new JsonArray();
        form["defaultUnitId"] = null;
        form["mapDepartments"] = false; // with it, a department name can land an account in any unit
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // nothing the directory vouches for holds more than the security administrator: theirs to configure
        await app.Db.Exec("update iam.groups set deleted_at = now() where kind = 'ldap'");
        form = await Form(sec);
        form["host"] = "dc3.bank.local";
        Assert.Equal(200, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // a directory account holding the AI administrator level: signing in as it is a matter of the server asked
        var aiId = await app.User("dv_ai", levels: [BuiltinLevels.AiAdmin]);
        await app.Db.Exec("update iam.users set source = 'ldap', password_hash = null where id = @aiId", new { aiId });
        form = await Form(sec);
        form["host"] = "dc4.bank.local";
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal("dc3.bank.local", (await app.Get<SettingsService>().Get<DirectorySettings>()).Host);

        // an imported directory group carrying rights counts the same (the server decides its members)
        await app.Db.Exec("update iam.users set deleted_at = now() where id = @aiId", new { aiId });
        var imported = Guid.CreateVersion7();
        await app.Db.Exec("insert into iam.groups (id, name, kind, directory_dn, external_id) values (@imported, 'Raval Operators', 'ldap', 'CN=Raval Operators,OU=Groups,DC=bank,DC=local', @ext)",
            new { imported, ext = Guid.NewGuid().ToString() });
        await sys.PostJson($"/api/securables/{Root}/permissions", new { principalType = "group", principalId = imported, permissionLevelId = BuiltinLevels.Operator.Id });
        app.Get<AccessService>().InvalidatePrincipals();
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
    }
}
