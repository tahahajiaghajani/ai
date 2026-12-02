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
