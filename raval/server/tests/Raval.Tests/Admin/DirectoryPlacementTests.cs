using System.Text;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The department is the directory's: the sign-in records it and places the account by it, and the guards of the
/// directory settings and the org chart measure a directory administrator by it. Nobody rewrites it through the users
/// import (the user form never could), so those guards measure where the directory will really put them.
/// </summary>
public class DirectoryDepartmentTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task TheImportDoesNotRewriteTheDepartmentTheGuardsPlacePeopleBy()
    {
        await app.User("rd_sys", admin: true);
        var sys = await app.Login("rd_sys");
        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key = "rd-loans", name = "اعتبارات (بازبینی)" })).Str("id"));
        var wsSecurable = await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        var power = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "ستاد اعتبارات (بازبینی)" })).Str("id");
        await sys.PostJson($"/api/securables/{wsSecurable}/permissions",
            new { principalType = "org_unit", principalId = power, permissionLevelId = BuiltinLevels.FullControl.Id, effect = "allow" });

        app.Ldap.AddUser("rd.sec", "Reza Security", "Sec-Pass-1", department: "اعتبارات");
        app.Ldap.AddUser("rd.clerk", "Clerk", "Clerk-Pass-1", department: "صندوق");
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword,
            BaseDn = "DC=bank,DC=local", Domain = "BANK", MapDepartments = true, CreateUsersOnLogin = true,
        }, null);
        var sec = await app.Login("BANK\\rd.sec", "Sec-Pass-1");
        await app.Login("BANK\\rd.clerk", "Clerk-Pass-1");
        var secId = await app.Db.Scalar<Guid>("select id from iam.users where username = 'rd.sec'");
        async Task<string?> Department(string username) =>
            await app.Db.Scalar<string?>("select attributes->>'department' from iam.users where username = @username", new { username });
        Assert.Equal("اعتبارات", await Department("rd.sec"));
        // the directory account holds the security administrator level (no business rights)
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @secId, @lvl)",
            new { root = WellKnown.SystemSecurable, secId, lvl = BuiltinLevels.SecurityAdmin.Id });
        app.Get<AccessService>().InvalidatePrincipals();
        app.Get<AccessService>().InvalidateSecurables();
        Assert.False(await app.Get<AccessService>().Has(app.Ctx(secId), wsSecurable, Perm.ViewItems));

        var form = (await sec.GetJson("/api/admin/settings/directory")).AsObject();
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "اعتبارات", ["orgUnitId"] = power } };
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));

        // the reported way: their own row through the users import with a decoy department (the other attributes change)
        using var file = new MultipartFormDataContent();
        file.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("نام کاربری,ویژگی:department,ویژگی:desk\nrd.sec,decoy,12\nrd.clerk,decoy,7\n")), "file", "users.csv");
        var preview = await (await sec.PostAsync("/api/admin/users/import/preview?mode=upsert", file)).Json();
        Assert.All(preview["rows"]!.AsArray(), r => Assert.Contains(r!["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("department")));
        var commit = await sec.Send(HttpMethod.Post, "/api/admin/users/import", new
        {
            rows = new[]
            {
                new { row = 2, username = "rd.sec", attributes = new JsonObject { ["department"] = "decoy", ["desk"] = "12" } },
                new { row = 3, username = "rd.clerk", attributes = new JsonObject { ["department"] = "decoy", ["desk"] = "7" } },
            },
            mode = "upsert", source = "ldap",
        });
        Assert.Equal(200, commit.Status);
        Assert.Equal(2, commit.Body!["updated"]!.GetValue<int>());
        Assert.Equal("12", await app.Db.Scalar<string>("select attributes->>'desk' from iam.users where id = @secId", new { secId }));
        Assert.Equal("اعتبارات", await Department("rd.sec"));
        Assert.Equal("صندوق", await Department("rd.clerk"));

        // so the same mapping is still refused, and the next sign-in gives them nothing
        Assert.Equal(403, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));
        await app.Login("BANK\\rd.sec", "Sec-Pass-1");
        app.Get<AccessService>().InvalidatePrincipals();
        Assert.False(await app.Get<AccessService>().Has(app.Ctx(secId), wsSecurable, Perm.ManagePermissions));
    }
}

/// <summary>
/// With departments matched to units, the org chart decides where the directory places people: at the next sign-in a
/// directory account lands in its department's mapped unit, else in the shallowest unit with the department's name or
/// code (the oldest of equally deep ones), else in the default unit. A change of a unit's name, code, place or
/// existence that moves a department is an implicit mapping change: the people of that department gain or lose only
/// global rights the administrator holds, and an administrator whose own account comes from the directory gains or
/// loses nothing beyond what they hold, measured where the directory will place them (not only in today's unit).
/// </summary>
public class OrgChartPlacementTests(AdminApp app) : IClassFixture<AdminApp>
{
    private const string Password = "Dir-Pass-1";

    /// <summary>A system administrator, the directory with departments matched to units (no mappings), and a workspace's securable.</summary>
    private async Task<(HttpClient Sys, Guid WsSecurable)> Directory(string key)
    {
        await app.User(key + ".sys", admin: true);
        var sys = await app.Login(key + ".sys");
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword,
            BaseDn = "DC=bank,DC=local", Domain = "BANK", MapDepartments = true, CreateUsersOnLogin = true,
        }, null);
        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key, name = "فضای " + key })).Str("id"));
        return (sys, await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws }));
    }

    private static async Task<Guid> Unit(HttpClient sys, Guid parent, string name) =>
        Guid.Parse((await sys.PostJson("/api/admin/org/units", new { parentId = parent, name, kind = "department" })).Str("id"));

    private static Task Grant(HttpClient sys, Guid securable, string type, Guid principal, Guid level, string effect = "allow", bool descendants = false) =>
        sys.PostJson($"/api/securables/{securable}/permissions",
            new { principalType = type, principalId = principal, permissionLevelId = level, effect, includeDescendants = descendants });

    private Task<Guid?> UnitOf(Guid id) => app.Db.Scalar<Guid?>("select org_unit_id from iam.users where id = @id", new { id });

    /// <summary>A directory account (signed in once, so placed by its department) with the security administrator level.</summary>
    private async Task<(HttpClient Client, Guid Id)> DirectoryAdmin(string sam, string department)
    {
        app.Ldap.AddUser(sam, "Admin " + sam, Password, department: department);
        var client = await app.Login("BANK\\" + sam, Password);
        var id = await app.Db.Scalar<Guid>("select id from iam.users where username = @sam", new { sam });
        await app.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
            new { root = WellKnown.SystemSecurable, id, lvl = BuiltinLevels.SecurityAdmin.Id });
        app.Get<AccessService>().InvalidatePrincipals();
        app.Get<AccessService>().InvalidateSecurables();
        return (client, id);
    }

    /// <summary>A directory sign-in (as the sign-in page makes it, without its per-address rate limit): the account is placed anew.</summary>
    private async Task SignIn(string sam)
    {
        Assert.NotNull(await app.Get<DirectoryService>().Authenticate(sam, Password, default));
        app.Get<AccessService>().InvalidatePrincipals();
    }

    /// <summary>Signs the account in again (the directory places it anew): its unit and rights on the securable then.</summary>
    private async Task<(Guid? Unit, Perm Rights)> AfterNextSignIn(string sam, Guid id, Guid securable)
    {
        await SignIn(sam);
        return (await UnitOf(id), await app.Get<AccessService>().Effective(app.Ctx(id), securable));
    }

    [DbFact]
    public async Task RenamingTheirUnitAwayDoesNotHandThemTheNextUnitOfThatName()
    {
        var (sys, ws) = await Directory("op-rename");
        var own = await Unit(sys, Seeder.RootOrgUnit, "بازرسی");                   // depth 2: where they are
        var branch = await Unit(sys, Seeder.RootOrgUnit, "شعبهٔ مرکزی (چارت)");
        var other = await Unit(sys, branch, "بازرسی");                               // depth 3, full control of a workspace
        await Grant(sys, ws, "org_unit", other, BuiltinLevels.FullControl.Id);
        var (sec, secId) = await DirectoryAdmin("op.rename", "بازرسی");
        Assert.Equal(own, await UnitOf(secId));

        // the reported way: their unit renamed away, the next sign-in places them in the next unit with that name
        var refused = await sec.Send(HttpMethod.Put, $"/api/admin/org/units/{own}", new { name = "بازرسی (قدیم)", kind = "department" });
        Assert.Equal(403, refused.Status);
        Assert.Contains("بازرسی", refused.Body.Str("title"));
        var (unit, rights) = await AfterNextSignIn("op.rename", secId, ws);
        Assert.Equal(own, unit);
        Assert.False(rights.Has(Perm.ManagePermissions), rights.ToString());

        // renaming the other unit leaves them where they are: theirs to do
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/org/units/{other}", new { name = "بازرسی شعبه", kind = "department" }));
        Assert.Equal(own, (await AfterNextSignIn("op.rename", secId, ws)).Unit);
    }

    [DbFact]
    public async Task ANewShallowerUnitOfTheirNameDoesNotTakeThemOutOfADeny()
    {
        var (sys, ws) = await Directory("op-create");
        var region = await Unit(sys, Seeder.RootOrgUnit, "منطقهٔ یک (چارت)");
        var own = await Unit(sys, region, "حسابرسی");                                // depth 3: where they are
        var noExport = Guid.Parse((await sys.PostJson("/api/permission-levels",
            new { code = "op_no_export", name = "منع خروجی (چارت)", permissions = new[] { "export" } })).Str("id"));
        await Grant(sys, ws, "org_unit", own, noExport, effect: "deny");
        var (sec, secId) = await DirectoryAdmin("op.create", "حسابرسی");
        await Grant(sys, ws, "user", secId, BuiltinLevels.ReadLevel.Id);
        app.Get<AccessService>().InvalidateSecurables();
        Assert.Equal(own, await UnitOf(secId));
        Assert.False(await app.Get<AccessService>().Has(app.Ctx(secId), ws, Perm.ExportData));

        // the reported way: a shallower unit with their department's name takes them out of the deny at the next sign-in
        Assert.Equal(403, await sec.Status(HttpMethod.Post, "/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "حسابرسی", kind = "department" }));
        var (unit, rights) = await AfterNextSignIn("op.create", secId, ws);
        Assert.Equal(own, unit);
        Assert.False(rights.Has(Perm.ExportData), rights.ToString());

        // one as deep as theirs (and newer) leaves them where they are
        Assert.Equal(200, await sec.Status(HttpMethod.Post, "/api/admin/org/units", new { parentId = region, name = "حسابرسی", kind = "team" }));
        Assert.Equal(own, (await AfterNextSignIn("op.create", secId, ws)).Unit);
    }

    [DbFact]
    public async Task MovingAUnitOfTheirNameUpDoesNotHandItToThem()
    {
        var (sys, ws) = await Directory("op-move");
        var a = await Unit(sys, Seeder.RootOrgUnit, "حوزهٔ الف (چارت)");
        var own = await Unit(sys, a, "خزانه‌داری");                                   // depth 3: where they are
        var b = await Unit(sys, Seeder.RootOrgUnit, "حوزهٔ ب (چارت)");
        var c = await Unit(sys, b, "حوزهٔ ج (چارت)");
        var vault = await Unit(sys, c, "خزانه‌داری");                                  // depth 4, full control of a workspace
        await Grant(sys, ws, "org_unit", vault, BuiltinLevels.FullControl.Id);
        var (sec, secId) = await DirectoryAdmin("op.move", "خزانه‌داری");
        Assert.Equal(own, await UnitOf(secId));

        // the reported way: moved up, the other unit of their department's name becomes the shallowest one
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{vault}/move", new { parentId = Seeder.RootOrgUnit }));
        var (unit, rights) = await AfterNextSignIn("op.move", secId, ws);
        Assert.Equal(own, unit);
        Assert.False(rights.Has(Perm.ManagePermissions), rights.ToString());

        // as deep as theirs (and newer) it leaves them where they are
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{vault}/move", new { parentId = b }));
        Assert.Equal(own, (await AfterNextSignIn("op.move", secId, ws)).Unit);
    }

    [DbFact]
    public async Task RenamingAUnitAfterSomeonesDepartmentHandsThemNoGlobalRightsTheAdministratorLacks()
    {
        var (sys, _) = await Directory("op-global");
        // a unit whose people run the queue and the backups (the operator level, on the system root)
        var ops = await Unit(sys, Seeder.RootOrgUnit, "راهبری فنی (چارت)");
        await Grant(sys, WellKnown.SystemSecurable, "org_unit", ops, BuiltinLevels.Operator.Id);
        var plain = await Unit(sys, Seeder.RootOrgUnit, "انبار (چارت)");
        // a local security administrator: manages the org chart, holds neither ManageQueue nor ManageBackups
        await app.User("op_lsec", levels: [BuiltinLevels.SecurityAdmin]);
        var lsec = await app.Login("op_lsec");
        // a directory clerk of the cash desk (no unit of that name yet)
        app.Ldap.AddUser("op.clerk", "Clerk", Password, department: "صندوق");
        await SignIn("op.clerk");
        var clerkId = await app.Db.Scalar<Guid>("select id from iam.users where username = 'op.clerk'");
        async Task<Perm> ClerkGlobalAfterNextSignIn()
        {
            await SignIn("op.clerk");
            return await app.Get<AccessService>().Global(app.Ctx(clerkId));
        }

        // the reported way: the unit renamed after the clerk's department, the next sign-in hands the clerk its global rights
        var refused = await lsec.Send(HttpMethod.Put, $"/api/admin/org/units/{ops}", new { name = "صندوق", kind = "department" });
        Assert.Equal(403, refused.Status);
        Assert.Contains("دایرکتوری کاربران ادارهٔ", refused.Body.Str("title"));
        Assert.False((await ClerkGlobalAfterNextSignIn()).Has(Perm.ManageBackups));

        // a unit without global rights may take the name: the clerk's business rights are the org chart's to decide
        Assert.Equal(200, await lsec.Status(HttpMethod.Put, $"/api/admin/org/units/{plain}", new { name = "صندوق", kind = "department" }));
        Assert.False((await ClerkGlobalAfterNextSignIn()).Has(Perm.ManageBackups));
        Assert.Equal(plain, await UnitOf(clerkId));
        // and a system administrator may hand out what they hold (the older unit of that name wins)
        Assert.Equal(200, await sys.Status(HttpMethod.Put, $"/api/admin/org/units/{ops}", new { name = "صندوق", kind = "department" }));
        Assert.True((await ClerkGlobalAfterNextSignIn()).Has(Perm.ManageBackups));
        Assert.Equal(ops, await UnitOf(clerkId));
    }

    [DbFact]
    public async Task AUnitTheyMappedIsTheirOwnBeforeTheirNextSignIn()
    {
        var (sys, ws) = await Directory("op-mapped");
        var head = await Unit(sys, Seeder.RootOrgUnit, "معاونت اعتبارات (چارت)");
        await Grant(sys, ws, "org_unit", head, BuiltinLevels.FullControl.Id, descendants: true);
        var desk = await Unit(sys, Seeder.RootOrgUnit, "میز پشتیبانی (چارت)");
        var (sec, secId) = await DirectoryAdmin("op.mapped", "پشتیبانی فنی");

        var form = (await sec.GetJson("/api/admin/settings/directory")).AsObject();
        form["unitMappings"] = new JsonArray { new JsonObject { ["department"] = "پشتیبانی فنی", ["orgUnitId"] = desk.ToString() } };
        Assert.Equal(200, await sec.Status(HttpMethod.Put, "/api/admin/settings/directory", form));     // the desk carries nothing: allowed

        // the reported way: not in the desk until the next sign-in, which then hands them what the new parent grants
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{desk}/move", new { parentId = head }));
        var (unit, rights) = await AfterNextSignIn("op.mapped", secId, ws);
        Assert.Equal(desk, unit);
        Assert.False(rights.Has(Perm.ManagePermissions), rights.ToString());
        // a system administrator may
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/admin/org/units/{desk}/move", new { parentId = head }));
    }
}
