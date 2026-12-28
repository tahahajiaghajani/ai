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
        // a fallback controller is asked as the directory too, and so is a server reached without protection
        form = await Form(sec);
        form["fallbackHosts"] = new JsonArray("rogue.example.local");
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(sec);
        form["security"] = "none";
        form["port"] = 389;
        form["allowInsecureConnection"] = true;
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

/// <summary>
/// An administrator whose own account comes from the directory is among the people its mappings concern: like a
/// membership, unit or profile change of their own, a mapping they add or remove (group, department, default unit) may
/// bring or take nothing on any securable beyond what they already hold there — business rights included — and who the
/// directory is (which decides their own account's groups, unit and profile) is not theirs to change. For local
/// administrators only global rights count, as before.
/// </summary>
public class DirectoryMappingSelfTests(AdminApp app) : IClassFixture<AdminApp>
{
    private async Task<JsonObject> Form(HttpClient c) => (await c.GetJson("/api/admin/settings/directory")).AsObject();

    private static JsonObject Mapping(string directoryGroup, string groupId) => new() { ["directoryGroup"] = directoryGroup, ["groupId"] = groupId };

    [DbFact]
    public async Task ADirectoryAdministratorMapsNothingThatGivesThemselvesBusinessRights()
    {
        await app.User("ds_sys", admin: true);
        var sys = await app.Login("ds_sys");
        var dirSecId = await app.User("ds_dir_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var dirSec = await app.Login("ds_dir_sec");
        // their account is a directory account of the credit department (signed in already; directory accounts keep no
        // local password, and the department is the one their last sign-in recorded)
        await app.Db.Exec("""update iam.users set source = 'ldap', password_hash = null, external_id = @ext, attributes = '{"department":"اعتبارات"}' where id = @dirSecId""",
            new { dirSecId, ext = Guid.NewGuid().ToString() });
        await app.User("ds_local_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var localSec = await app.Login("ds_local_sec");

        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key = "ds-loans", name = "اعتبارات (دایرکتوری)" })).Str("id"));
        var wsSecurable = await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        async Task Grant(string type, string id, Guid level, string effect = "allow") =>
            await sys.PostJson($"/api/securables/{wsSecurable}/permissions", new { principalType = type, principalId = id, permissionLevelId = level, effect });
        var managers = (await sys.PostJson("/api/admin/groups", new { name = "مدیران اعتبارات (دایرکتوری)" })).Str("id");
        await Grant("group", managers, BuiltinLevels.FullControl.Id);
        var staff = (await sys.PostJson("/api/admin/groups", new { name = "کارکنان (دایرکتوری)" })).Str("id");
        var credit = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "ادارهٔ اعتبارات (دایرکتوری)" })).Str("id");
        await Grant("org_unit", credit, BuiltinLevels.Design.Id);
        var plain = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "ادارهٔ عمومی (دایرکتوری)" })).Str("id");

        var form = await Form(sys);
        form["enabled"] = true;
        form["host"] = "dc1.bank.local";
        form["bindDn"] = app.Ldap.ServiceDn;
        form["bindPassword"] = app.Ldap.ServicePassword;
        form["baseDn"] = "DC=bank,DC=local";
        form["mapDepartments"] = true;
        form["groupMappings"] = new JsonArray();
        form["unitMappings"] = new JsonArray();
        form["defaultUnitId"] = null;
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // the reported way: a directory group mapped onto a group with full control of a workspace, which the sync
        // then hands to the administrator's own account
        form = await Form(dirSec);
        form["groupMappings"] = new JsonArray { Mapping("Loan Officers", managers) };
        var refused = await dirSec.Send(HttpMethod.Put, "/api/admin/settings/directory", form);
        Assert.Equal(403, refused.Status);
        Assert.Contains("اعتبارات (دایرکتوری)", refused.Body.Str("title"));
        Assert.Empty((await app.Get<SettingsService>().Get<DirectorySettings>()).GroupMappings);
        // a group that carries nothing they lack is theirs to map
        form["groupMappings"] = new JsonArray { Mapping("Loan Officers", staff) };
        Assert.Equal(200, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // their department places them in a unit: not one with rights they lack, by a mapping or as the default unit
        form = await Form(dirSec);
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "اعتبارات", ["orgUnitId"] = credit } };
        Assert.Equal(403, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        // other departments are other people's (only global rights count for them)
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "خزانه", ["orgUnitId"] = credit } };
        Assert.Equal(200, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(dirSec);
        form["defaultUnitId"] = credit; // their department maps to nothing: the default unit is theirs
        Assert.Equal(403, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form["defaultUnitId"] = plain;
        Assert.Equal(200, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        // without its mapping a department lands in the unit with its name
        var named = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "اعتبارات" })).Str("id");
        await Grant("org_unit", named, BuiltinLevels.Design.Id);
        form = await Form(sys);
        form["unitMappings"]!.AsArray().Add(new JsonObject { ["department"] = "اعتبارات", ["orgUnitId"] = plain });
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(dirSec);
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "خزانه", ["orgUnitId"] = credit } };
        Assert.Equal(403, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // nor do they remove a mapping that keeps a deny on them
        await Grant("user", dirSecId.ToString(), BuiltinLevels.ReadLevel.Id);
        var noExportGroup = (await sys.PostJson("/api/admin/groups", new { name = "بدون خروجی (دایرکتوری)" })).Str("id");
        var noExport = (await sys.PostJson("/api/permission-levels", new { code = "ds_no_export", name = "منع خروجی (دایرکتوری)", permissions = new[] { "export" } })).Str("id");
        await Grant("group", noExportGroup, Guid.Parse(noExport), effect: "deny");
        form = await Form(sys);
        form["groupMappings"] = new JsonArray { Mapping("Loan Officers", staff), Mapping("Domain Users", noExportGroup) };
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        // the sync made them a member, as it makes everyone in «Domain Users»
        await app.Db.Exec("insert into iam.group_members (group_id, user_id, source) values (@g::uuid, @dirSecId, 'ldap')", new { g = noExportGroup, dirSecId });
        app.Get<AccessService>().InvalidatePrincipals();
        form = await Form(dirSec);
        form["groupMappings"] = new JsonArray { Mapping("Loan Officers", staff) };
        Assert.Equal(403, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal(2, (await app.Get<SettingsService>().Get<DirectorySettings>()).GroupMappings.Count);

        // who the directory is decides their own account's groups, unit and profile: not theirs to change
        form = await Form(dirSec);
        form["host"] = "dc2.bank.local";
        Assert.Equal(403, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(dirSec);
        form["attributes"]!["department"] = "physicalDeliveryOfficeName";
        Assert.Equal(403, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        // the rest of the section stays theirs
        form = await Form(dirSec);
        form["syncIntervalMinutes"] = 90;
        Assert.Equal(200, await dirSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // a local security administrator manages other people's memberships: only global rights count for them
        form = await Form(localSec);
        form["groupMappings"]!.AsArray().Add(Mapping("Loan Managers", managers));
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "اعتبارات", ["orgUnitId"] = credit } };
        Assert.Equal(200, await localSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form = await Form(localSec);
        form["host"] = "dc2.bank.local";
        Assert.Equal(200, await localSec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal("dc2.bank.local", (await app.Get<SettingsService>().Get<DirectorySettings>()).Host);
    }

    [DbFact]
    public async Task UnitNamesThatTheDirectoryMatchesCountAsTheirOwnUnit()
    {
        await app.User("dn_sys", admin: true);
        var sys = await app.Login("dn_sys");
        var orgAdminId = await app.User("dn_org", levels: [BuiltinLevels.SecurityAdmin]);
        var orgAdmin = await app.Login("dn_org");
        // a directory account of the security department (as the last sign-in recorded it)
        await app.Db.Exec("""update iam.users set source = 'ldap', password_hash = null, external_id = @ext, attributes = '{"department":"حراست"}' where id = @orgAdminId""",
            new { orgAdminId, ext = Guid.NewGuid().ToString() });
        var form = await Form(sys);
        form["enabled"] = true;
        form["host"] = "dc1.bank.local";
        form["mapDepartments"] = true; // a department lands in the unit with the same name or code
        form["unitMappings"] = new JsonArray();
        form["defaultUnitId"] = null;
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key = "dn-treasury", name = "خزانه (دایرکتوری)" })).Str("id"));
        var wsSecurable = await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        var vault = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "خزانه‌داری (دایرکتوری)", kind = "department" })).Str("id");
        await sys.PostJson($"/api/securables/{wsSecurable}/permissions", new { principalType = "org_unit", principalId = vault, permissionLevelId = BuiltinLevels.FullControl.Id, includeDescendants = true });

        // renaming a unit with full control after their own department puts them in it at the next sign-in
        Assert.Equal(403, await orgAdmin.Status(HttpMethod.Put, $"/api/admin/org/units/{vault}", new { name = "حراست", kind = "department" }));
        Assert.Equal(200, await orgAdmin.Status(HttpMethod.Put, $"/api/admin/org/units/{vault}", new { name = "خزانه‌داری مرکزی (دایرکتوری)", kind = "department" }));
        // so does a new unit of that name under it (it holds what its parent grants "with sub-units")
        Assert.Equal(403, await orgAdmin.Status(HttpMethod.Post, "/api/admin/org/units", new { parentId = vault, name = "حراست", kind = "team" }));
        Assert.Equal(200, await orgAdmin.Status(HttpMethod.Post, "/api/admin/org/units", new { parentId = vault, name = "صندوق", kind = "team" }));
        Assert.Equal(200, await orgAdmin.Status(HttpMethod.Post, "/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "حراست", kind = "department" }));

        // while departments are not matched by name they would be once someone switches it on
        form = await Form(sys);
        form["mapDepartments"] = false;
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal(403, await orgAdmin.Status(HttpMethod.Put, $"/api/admin/org/units/{vault}", new { name = "حراست", kind = "department" }));
        // a department with a mapping goes where the mapping says: names decide nothing for it
        form = await Form(sys);
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "حراست", ["orgUnitId"] = Seeder.RootOrgUnit } };
        Assert.Equal(200, await sys.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        Assert.Equal(200, await orgAdmin.Status(HttpMethod.Put, $"/api/admin/org/units/{vault}", new { name = "حراست", kind = "department" }));
    }
}

/// <summary>
/// A directory administrator becomes a member of a group that a mapping fills, and lands in the unit their department
/// is placed in, only at their next sign-in or sync. The mapping guard measures a target when the mapping is saved; until
/// the next sign-in the group page counts such groups (and those they are nested in) as the administrator's own too,
/// so nesting a mapped group under one with rights they lack, or a dynamic rule the next sign-in would satisfy, brings
/// them nothing. For local administrators only today's memberships count, as before.
/// </summary>
public class DirectoryPendingMembershipTests(AdminApp app) : IClassFixture<AdminApp>
{
    private const string Password = "Dir-Pass-1";

    [DbFact]
    public async Task WhatTheyMappedIsTheirOwnBeforeTheirNextSignIn()
    {
        await app.User("pm_sys", admin: true);
        var sys = await app.Login("pm_sys");
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword,
            BaseDn = "DC=bank,DC=local", Domain = "BANK", MapDepartments = true, CreateUsersOnLogin = true,
        }, null);
        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key = "pm-loans", name = "اعتبارات (نگاشت)" })).Str("id"));
        var wsSecurable = await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        async Task FullControl(string type, string id) =>
            await sys.PostJson($"/api/securables/{wsSecurable}/permissions", new { principalType = type, principalId = id, permissionLevelId = BuiltinLevels.FullControl.Id });
        var managers = (await sys.PostJson("/api/admin/groups", new { name = "مدیران اعتبارات (نگاشت)" })).Str("id");
        await FullControl("group", managers);
        var staff = (await sys.PostJson("/api/admin/groups", new { name = "کارکنان (نگاشت)" })).Str("id");
        var tellers = (await sys.PostJson("/api/admin/groups", new { name = "تحویلداران (نگاشت)" })).Str("id");
        var nobody = JsonNode.Parse("""{"field":"user.username","op":"eq","value":"nobody"}""");
        var dynamic = (await sys.PostJson("/api/admin/groups", new { name = "پویای اعتبارات (نگاشت)", kind = "dynamic", rule = nobody })).Str("id");
        await FullControl("group", dynamic);
        var desk = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "میز امنیت (نگاشت)" })).Str("id");

        // a directory account in «Domain Users», signed in once, with the security administrator level
        var domainUsers = app.Ldap.AddGroup("Domain Users");
        app.Ldap.AddUser("pm.sec", "Admin pm.sec", Password, department: "حراست", memberOf: domainUsers.Dn);
        var sec = await app.Login("BANK\\pm.sec", Password);
        var secId = await app.Db.Scalar<Guid>("select id from iam.users where username = 'pm.sec'");
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @secId, @lvl)",
            new { root = WellKnown.SystemSecurable, secId, lvl = BuiltinLevels.SecurityAdmin.Id });
        var access = app.Get<AccessService>();
        access.InvalidatePrincipals();
        access.InvalidateSecurables();

        // the mapping guard: not the group with full control, but an empty one and an empty unit for their department
        var form = (await sec.GetJson("/api/admin/settings/directory")).AsObject();
        form["groupMappings"] = new JsonArray { new JsonObject { ["directoryGroup"] = "Domain Users", ["groupId"] = managers } };
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        form["groupMappings"] = new JsonArray { new JsonObject { ["directoryGroup"] = "Domain Users", ["groupId"] = staff } };
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "حراست", ["orgUnitId"] = desk } };
        Assert.Equal(200, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // the reported way: «staff» nested under the group with full control before the next sign-in makes them a member
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{managers}/children", new { groupId = staff }));
        // nor a dynamic rule their next sign-in satisfies: a member of «staff», or in the unit their department lands in
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{dynamic}",
            new { name = "پویای اعتبارات (نگاشت)", rule = JsonNode.Parse($$"""{"field":"user.groups","op":"contains","value":"{{staff}}"}""") }));
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{dynamic}",
            new { name = "پویای اعتبارات (نگاشت)", rule = JsonNode.Parse($$"""{"field":"user.orgUnitId","op":"eq","value":"{{desk}}"}""") }));

        // the next sign-in: a member of «staff», in the desk, and still nothing on the workspace
        Assert.NotNull(await app.Get<DirectoryService>().Authenticate("pm.sec", Password, default));
        access.InvalidatePrincipals();
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members where group_id = @staff::uuid and user_id = @secId)", new { staff, secId }));
        Assert.Equal(Guid.Parse(desk), await app.Db.Scalar<Guid?>("select org_unit_id from iam.users where id = @secId", new { secId }));
        Assert.False((await access.Effective(app.Ctx(secId), wsSecurable)).Has(Perm.ManagePermissions));

        // a group the directory does not fill for them is other people's: only global rights count
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{managers}/children", new { groupId = tellers }));
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{dynamic}",
            new { name = "پویای اعتبارات (نگاشت)", rule = JsonNode.Parse($$"""{"field":"user.groups","op":"contains","value":"{{tellers}}"}""") }));
        // a local security administrator manages other people's memberships as before
        await app.User("pm_lsec", levels: [BuiltinLevels.SecurityAdmin]);
        var lsec = await app.Login("pm_lsec");
        Assert.Equal(200, await lsec.Status(HttpMethod.Post, $"/api/admin/groups/{managers}/children", new { groupId = staff }));
        access.InvalidatePrincipals();
        Assert.True((await access.Effective(app.Ctx(secId), wsSecurable)).Has(Perm.ManagePermissions));
    }
}
