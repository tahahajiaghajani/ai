using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Seed;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

public class GroupsOrgTests(AdminApp app) : IClassFixture<AdminApp>
{
    private async Task<Guid> Workspace(Guid owner, string title)
    {
        var securables = app.Get<Securables>();
        var id = Guid.Empty;
        await app.Db.Tx(async (c, tx) => id = await securables.Create(tx, "workspace", null, title, owner, null));
        await app.Db.Exec("update iam.securables set inherits = false, acl_id = id where id = @id", new { id });
        app.Get<AccessService>().InvalidateSecurables();
        return id;
    }

    [DbFact]
    public async Task GroupsNestedDynamicExpiryAndAccessEffects()
    {
        var adminId = await app.User("g_admin", admin: true);
        var admin = await app.Login("g_admin");
        var adminCtx = app.Ctx(adminId, "g_admin", admin: true);
        var access = app.Get<AccessService>();
        var securables = app.Get<Securables>();
        var aliId = await app.User("g_ali");
        var saraId = await app.User("g_sara");
        var ali = app.Ctx(aliId, "g_ali");
        var sara = app.Ctx(saraId, "g_sara");
        var ws = await Workspace(adminId, "اعتبارات");

        var parent = (await admin.PostJson("/api/admin/groups", new { name = "کارکنان اعتبارات" }))["id"]!.GetValue<string>();
        var child = (await admin.PostJson("/api/admin/groups", new { name = "کارشناسان شعبه" }))["id"]!.GetValue<string>();
        await securables.AddAssignment(adminCtx, ws, new AssignmentInput("group", Guid.Parse(parent), BuiltinLevels.ReadLevel.Id));

        // a member of the child group reads through the parent (nested), as soon as the membership changes
        Assert.False(await access.Has(ali, ws, Perm.ViewItems));
        await admin.PostJson($"/api/admin/groups/{child}/members", new { userIds = new[] { aliId } });
        await admin.PostJson($"/api/admin/groups/{parent}/children", new { groupId = child });
        Assert.True(await access.Has(ali, ws, Perm.ViewItems));

        // cycles are refused
        var cycle = await admin.Send(HttpMethod.Post, $"/api/admin/groups/{child}/children", new { groupId = parent });
        Assert.Equal(400, cycle.Status);

        // removing the nesting removes the access
        await admin.DeleteJson($"/api/admin/groups/{parent}/children/{child}");
        Assert.False(await access.Has(ali, ws, Perm.ViewItems));

        // an expired membership does not count
        await admin.PostJson($"/api/admin/groups/{parent}/members", new { userIds = new[] { saraId }, expiresAt = DateTime.UtcNow.AddDays(3) });
        Assert.True(await access.Has(sara, ws, Perm.ViewItems));
        await app.Db.Exec("update iam.group_members set expires_at = now() - interval '1 minute' where user_id = @saraId", new { saraId });
        access.InvalidatePrincipals(saraId);
        Assert.False(await access.Has(sara, ws, Perm.ViewItems));
        var members = await admin.GetJson($"/api/admin/groups/{parent}/members");
        Assert.True(members["items"]![0]!["expired"]!.GetValue<bool>());

        // dynamic group: everyone whose attribute matches, previewed before saving
        await admin.PutJson($"/api/admin/users/{aliId}/attributes", new { attributes = new { branch_code = "101" } });
        var rule = JsonNode.Parse("""{"all":[{"field":"user.attributes.branch_code","op":"eq","value":"101"}]}""");
        var preview = await admin.PostJson("/api/admin/groups/preview-rule", new { rule });
        Assert.Equal(1, preview["count"]!.GetValue<int>());
        var empty = await admin.Send(HttpMethod.Post, "/api/admin/groups", new { name = "خالی", kind = "dynamic", rule = new { } });
        Assert.Equal(422, empty.Status);
        var dyn = (await admin.PostJson("/api/admin/groups", new { name = "شعبه ۱۰۱", kind = "dynamic", rule }))["id"]!.GetValue<string>();
        var ws2 = await Workspace(adminId, "شعبه ۱۰۱");
        await securables.AddAssignment(adminCtx, ws2, new AssignmentInput("group", Guid.Parse(dyn), BuiltinLevels.ContributeLevel.Id));
        Assert.True(await access.Has(ali, ws2, Perm.AddItems));
        Assert.False(await access.Has(sara, ws2, Perm.AddItems));
        // the attribute changes → membership follows immediately
        await admin.PutJson($"/api/admin/users/{saraId}/attributes", new { attributes = new { branch_code = "101" } });
        Assert.True(await access.Has(sara, ws2, Perm.AddItems));
        // dynamic groups take no manual members and do not nest
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{dyn}/members", new { userIds = new[] { aliId } }));
        Assert.Equal(400, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{parent}/children", new { groupId = dyn }));
        var dynMembers = await admin.GetJson($"/api/admin/groups/{dyn}/members");
        Assert.Equal(2, dynMembers["total"]!.GetValue<int>());

        // directory groups are read-only here
        var ldapGroup = Guid.CreateVersion7();
        await app.Db.Exec("insert into iam.groups (id, name, kind, external_id) values (@ldapGroup, 'Domain Users', 'ldap', 'x-1')", new { ldapGroup });
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{ldapGroup}/members", new { userIds = new[] { aliId } }));

        // owners manage the members of their group without "manage groups"
        await admin.PutJson($"/api/admin/groups/{child}/owners", new { userIds = new[] { saraId } });
        var owner = await app.Login("g_sara");
        Assert.Equal(200, await owner.Status(HttpMethod.Post, $"/api/admin/groups/{child}/members", new { userIds = new[] { saraId } }));
        Assert.Equal(403, await owner.Status(HttpMethod.Post, $"/api/admin/groups/{parent}/members", new { userIds = new[] { saraId } }));
        Assert.Equal(403, await owner.Status(HttpMethod.Get, "/api/admin/groups"));
        var owned = await owner.GetJson("/api/admin/groups?owned=true");
        Assert.Equal(1, owned["total"]!.GetValue<int>());

        // deleting a group removes its grants
        await admin.DeleteJson($"/api/admin/groups/{dyn}");
        Assert.False(await access.Has(ali, ws2, Perm.AddItems));
        Assert.Equal(0, await app.Db.Scalar<int>("select count(*)::int from iam.role_assignments where principal_id = @dyn::uuid", new { dyn }));
    }

    [DbFact]
    public async Task OrgTreeMovesRolesAndSeparationOfDuties()
    {
        var adminId = await app.User("o_admin", admin: true);
        var admin = await app.Login("o_admin");
        var adminCtx = app.Ctx(adminId, "o_admin", admin: true);
        var access = app.Get<AccessService>();
        var securables = app.Get<Securables>();
        var root = Seeder.RootOrgUnit;

        var tehran = (await admin.PostJson("/api/admin/org/units", new { parentId = root, name = "مدیریت استان تهران", code = "R-THR", kind = "region" }))["id"]!.GetValue<string>();
        var fars = (await admin.PostJson("/api/admin/org/units", new { parentId = root, name = "مدیریت استان فارس", code = "R-FRS", kind = "region" }))["id"]!.GetValue<string>();
        var branch = (await admin.PostJson("/api/admin/org/units", new { parentId = tehran, name = "شعبه ونک", code = "B-101", kind = "branch" }))["id"]!.GetValue<string>();
        var team = (await admin.PostJson("/api/admin/org/units", new { parentId = branch, name = "باجه", kind = "team" }))["id"]!.GetValue<string>();
        Assert.Equal(409, await admin.Status(HttpMethod.Post, "/api/admin/org/units", new { parentId = root, name = "تکراری", code = "B-101" }));
        Assert.Equal(422, await admin.Status(HttpMethod.Post, "/api/admin/org/units", new { parentId = root, name = "x", kind = "planet" }));

        async Task<Guid[]> PathOf(string id) => await app.Db.Scalar<Guid[]>("select path from iam.org_units where id = @id::uuid", new { id }) ?? [];
        Assert.Equal(new[] { root, Guid.Parse(tehran), Guid.Parse(branch), Guid.Parse(team) }, await PathOf(team));

        // a person in the team reads what is granted to the Tehran region "with sub-units"
        var userId = await app.User("o_teller", orgUnitId: Guid.Parse(team));
        var teller = app.Ctx(userId, "o_teller");
        var ws = await Workspace(adminId, "منطقه تهران");
        await securables.AddAssignment(adminCtx, ws, new AssignmentInput("org_unit", Guid.Parse(tehran), BuiltinLevels.ReadLevel.Id, IncludeDescendants: true));
        Assert.True(await access.Has(teller, ws, Perm.ViewItems));

        // moving the branch (with its team) to Fars re-points the whole subtree and the access follows at once
        await admin.PostJson($"/api/admin/org/units/{branch}/move", new { parentId = fars });
        Assert.Equal(new[] { root, Guid.Parse(fars), Guid.Parse(branch), Guid.Parse(team) }, await PathOf(team));
        Assert.False(await access.Has(teller, ws, Perm.ViewItems));

        // a unit cannot move under its own subtree
        Assert.Equal(400, await admin.Status(HttpMethod.Post, $"/api/admin/org/units/{fars}/move", new { parentId = team }));
        // a unit in use is not deleted
        Assert.Equal(409, await admin.Status(HttpMethod.Delete, $"/api/admin/org/units/{team}"));
        var tree = await admin.GetJson("/api/admin/org/units");
        Assert.Equal(1, tree.AsArray().First(u => u!.Str("id") == team)!["users"]!.GetValue<int>());

        // business roles held per unit; a role grant scoped to a unit
        var managerRole = (await admin.PostJson("/api/admin/org/roles", new { code = "branch_manager", name = "رئیس شعبه" }))["id"]!.GetValue<string>();
        var ws2 = await Workspace(adminId, "تأیید تسهیلات");
        await securables.AddAssignment(adminCtx, ws2, new AssignmentInput("role", Guid.Parse(managerRole), BuiltinLevels.Approve.Id, ScopeUnitId: Guid.Parse(fars), IncludeDescendants: true));
        var holder = await admin.PostJson("/api/admin/org/holders", new { userId, roleId = managerRole, orgUnitId = branch, validTo = DateTime.UtcNow.AddDays(30) });
        Assert.True(await access.Has(teller, ws2, Perm.ApproveItems));
        await admin.DeleteJson($"/api/admin/org/holders/{holder["id"]}");
        Assert.False(await access.Has(teller, ws2, Perm.ApproveItems));

        // static separation of duties: payment entry and payment approval never together
        var entry = (await admin.PostJson("/api/admin/org/roles", new { code = "payment_entry", name = "ثبت پرداخت" }))["id"]!.GetValue<string>();
        var approve = (await admin.PostJson("/api/admin/groups", new { name = "تأییدکنندگان پرداخت" }))["id"]!.GetValue<string>();
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید پرداخت", leftType = "role", leftId = entry, rightType = "group", rightId = approve, enforcement = "block" });
        await admin.PostJson("/api/admin/org/holders", new { userId, roleId = entry });
        var blocked = await admin.Send(HttpMethod.Post, $"/api/admin/groups/{approve}/members", new { userIds = new[] { userId } });
        Assert.Equal(409, blocked.Status);
        Assert.Equal("sod_conflict", blocked.Body.Str("code"));
        // a violation that predates the rule shows in the report
        await app.Db.Exec("insert into iam.group_members (group_id, user_id) values (@approve::uuid, @userId)", new { approve, userId });
        var violations = await admin.GetJson("/api/admin/sod/violations");
        Assert.Single(violations.AsArray());

        // the unit tree after deleting an empty unit
        var empty = (await admin.PostJson("/api/admin/org/units", new { parentId = root, name = "واحد موقت" }))["id"]!.GetValue<string>();
        await admin.DeleteJson($"/api/admin/org/units/{empty}");
        Assert.DoesNotContain((await admin.GetJson("/api/admin/org/units")).AsArray(), u => u!.Str("id") == empty);
    }

    [DbFact]
    public async Task MembershipsCannotGrantRightsTheActorDoesNotHold()
    {
        await app.User("gg_sys", admin: true);
        var sys = await app.Login("gg_sys");
        var secId = await app.User("gg_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("gg_sec");
        var otherId = await app.User("gg_other");
        var access = app.Get<AccessService>();
        var root = WellKnown.SystemSecurable;
        async Task GrantRoot(string type, string id, Guid level, bool descendants = false) =>
            await sys.PostJson($"/api/securables/{root}/permissions", new { principalType = type, principalId = id, permissionLevelId = level, includeDescendants = descendants });

        // principals that carry rights on the system root the security administrator does not hold
        var admins = (await sys.PostJson("/api/admin/groups", new { name = "مدیران سامانهٔ آزمایشی" })).Str("id");
        await GrantRoot("group", admins, BuiltinLevels.SystemAdmin.Id);
        var adminsChild = (await sys.PostJson("/api/admin/groups", new { name = "زیرگروه مدیران" })).Str("id");
        await sys.PostJson($"/api/admin/groups/{admins}/children", new { groupId = adminsChild });
        var operatorRole = (await sys.PostJson("/api/admin/org/roles", new { code = "gg_operator", name = "راهبر" })).Str("id");
        await GrantRoot("role", operatorRole, BuiltinLevels.Operator.Id);
        var aiUnit = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "واحد هوش مصنوعی", kind = "department" })).Str("id");
        await GrantRoot("org_unit", aiUnit, BuiltinLevels.AiAdmin.Id, descendants: true);
        var ops = (await sys.PostJson("/api/admin/groups", new { name = "راهبران پویا", kind = "dynamic", rule = JsonNode.Parse("""{"field":"user.attributes.ops","op":"eq","value":"yes"}""") })).Str("id");
        await GrantRoot("group", ops, BuiltinLevels.Operator.Id);
        var team = (await sys.PostJson("/api/admin/groups", new { name = "تیم امنیت" })).Str("id");
        await sys.PostJson($"/api/admin/groups/{team}/members", new { userIds = new[] { secId } });
        var looseUnit = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "واحد سرگردان", kind = "team" })).Str("id");

        // none of the side doors works for the security administrator, for themselves or for others
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{admins}/members", new { userIds = new[] { secId } }));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{adminsChild}/members", new { userIds = new[] { otherId } }));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{admins}/children", new { groupId = team }));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, "/api/admin/org/holders", new { userId = secId, roleId = operatorRole }));
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}", new { username = "gg_sec", displayName = "gg_sec", orgUnitId = aiUnit }));
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{otherId}", new { username = "gg_other", displayName = "gg_other", orgUnitId = aiUnit }));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, "/api/admin/users", new { username = "gg_new", displayName = "تازه", orgUnitId = aiUnit }));
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { ops = "yes" } }));
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{ops}", new { name = "راهبران پویا", rule = JsonNode.Parse("""{"field":"user.username","op":"eq","value":"gg_sec"}""") }));
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{looseUnit}/move", new { parentId = aiUnit }));
        access.InvalidatePrincipals();
        var mine = await access.EffectiveFor(secId, root);
        Assert.False(mine.Has(Perm.ManageSystem) || mine.Has(Perm.ManageQueue) || mine.Has(Perm.ManageAi));

        // what the security administrator holds themselves stays theirs to hand out
        var desk = (await sys.PostJson("/api/admin/groups", new { name = "پشتیبانان" })).Str("id");
        await GrantRoot("group", desk, BuiltinLevels.HelpDesk.Id);
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{desk}/members", new { userIds = new[] { otherId } }));
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/users/{otherId}", new { username = "gg_other", displayName = "gg_other", orgUnitId = looseUnit }));
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/users/{otherId}/attributes", new { attributes = new { branch_code = "7" } }));
        // and a system administrator may do all of it
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/admin/groups/{admins}/members", new { userIds = new[] { otherId } }));
        Assert.Equal(200, await sys.Status(HttpMethod.Post, $"/api/admin/org/units/{looseUnit}/move", new { parentId = aiUnit }));
    }

    [DbFact]
    public async Task SeparationOfDutiesCoversNestingAndRenewals()
    {
        await app.User("sd_admin", admin: true);
        var admin = await app.Login("sd_admin");
        var aliId = await app.User("sd_ali");
        var entry = (await admin.PostJson("/api/admin/groups", new { name = "ثبت پرداخت (آزمون)" })).Str("id");
        var approve = (await admin.PostJson("/api/admin/groups", new { name = "تأیید پرداخت (آزمون)" })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = "ثبت و تأیید", leftType = "group", leftId = entry, rightType = "group", rightId = approve, enforcement = "block" });
        var team = (await admin.PostJson("/api/admin/groups", new { name = "تیم پرداخت (آزمون)" })).Str("id");
        await admin.PostJson($"/api/admin/groups/{entry}/members", new { userIds = new[] { aliId } });
        await admin.PostJson($"/api/admin/groups/{team}/members", new { userIds = new[] { aliId } });

        // the direct way is blocked, and so is nesting a group Ali is in
        Assert.Equal(409, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{approve}/members", new { userIds = new[] { aliId } }));
        var nested = await admin.Send(HttpMethod.Post, $"/api/admin/groups/{approve}/children", new { groupId = team });
        Assert.Equal(409, nested.Status);
        Assert.Equal("sod_conflict", nested.Body.Str("code"));
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_groups where parent_id = @approve::uuid)", new { approve }));

        // an expired membership renewed after the other side was given
        await app.Db.Exec("update iam.group_members set expires_at = now() - interval '1 minute' where group_id = @entry::uuid and user_id = @aliId", new { entry, aliId });
        app.Get<AccessService>().InvalidatePrincipals(aliId);
        await admin.PostJson($"/api/admin/groups/{approve}/members", new { userIds = new[] { aliId } });
        Assert.Equal(409, await admin.Status(HttpMethod.Put, $"/api/admin/groups/{entry}/members/{aliId}", new { expiresAt = (DateTime?)null }));

        // the same for a business role holding
        var pay = (await admin.PostJson("/api/admin/org/roles", new { code = "sd_pay", name = "ثبت‌کنندهٔ پرداخت" })).Str("id");
        var check = (await admin.PostJson("/api/admin/org/roles", new { code = "sd_check", name = "تأییدکنندهٔ پرداخت" })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = "دو سمت پرداخت", leftType = "role", leftId = pay, rightType = "role", rightId = check, enforcement = "block" });
        var holding = (await admin.PostJson("/api/admin/org/holders", new { userId = aliId, roleId = pay, validTo = DateTime.UtcNow.AddDays(10) })).Str("id");
        await app.Db.Exec("update iam.user_roles set valid_to = now() - interval '1 minute' where id = @holding::uuid", new { holding });
        await admin.PostJson("/api/admin/org/holders", new { userId = aliId, roleId = check });
        Assert.Equal(409, await admin.Status(HttpMethod.Put, $"/api/admin/org/holders/{holding}", new { validTo = (DateTime?)null }));
        Assert.True(await app.Db.Scalar<bool>("select valid_to < now() from iam.user_roles where id = @holding::uuid", new { holding }));
    }

    [DbFact]
    public async Task EditingAUnitWithoutAttributesKeepsThem()
    {
        await app.User("oe_admin", admin: true);
        var admin = await app.Login("oe_admin");
        var managerId = await app.User("oe_manager");
        var unit = (await admin.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "شعبهٔ مرکزی", code = "B-OE1", kind = "branch", attributes = new { branch_code = "900" } }))["id"]!.GetValue<string>();

        // the org chart's editor sends no attributes: the edit is saved and the stored attributes stay
        await admin.PutJson($"/api/admin/org/units/{unit}", new { parentId = Seeder.RootOrgUnit, name = "شعبهٔ مرکزی تهران", code = "B-OE1", kind = "branch", managerId, sort = 0, description = (string?)null });
        var saved = (await admin.GetJson("/api/admin/org/units")).AsArray().First(u => u!.Str("id") == unit)!;
        Assert.Equal("شعبهٔ مرکزی تهران", saved.Str("name"));
        Assert.Equal(managerId.ToString(), saved.Str("managerId"));
        Assert.Equal("900", saved["attributes"]!["branch_code"]!.GetValue<string>());

        // sent attributes replace the stored ones
        await admin.PutJson($"/api/admin/org/units/{unit}", new { name = "شعبهٔ مرکزی تهران", kind = "branch", managerId, attributes = new { branch_code = "901" } });
        saved = (await admin.GetJson("/api/admin/org/units")).AsArray().First(u => u!.Str("id") == unit)!;
        Assert.Equal("901", saved["attributes"]!["branch_code"]!.GetValue<string>());
    }
}
