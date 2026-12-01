using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Seed;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// An administrator who is not a system administrator manages other people's memberships, roles and units, but gives
/// themselves nothing they do not hold already: neither business rights on a workspace (through a group, role, unit,
/// profile or by widening a permission level in use there) nor an escape from a deny.
/// </summary>
public class SelfServiceContainmentTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    [DbFact]
    public async Task ASecurityAdministratorGivesThemselvesNoBusinessRights()
    {
        await app.User("ss_sys", admin: true, levels: [BuiltinLevels.WorkspaceCreator]);
        var sys = await app.Login("ss_sys");
        var secId = await app.User("ss_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("ss_sec");
        var otherId = await app.User("ss_other");
        var access = app.Get<AccessService>();
        var ws = Guid.Parse((await sys.PostJson("/api/workspaces", new { key = "ss-loans", name = "اعتبارات (آزمون)" })).Str("id"));
        var wsSecurable = await app.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        async Task GrantOn(Guid securable, string type, string id, Guid level, bool descendants = false, string effect = "allow") =>
            await sys.PostJson($"/api/securables/{securable}/permissions", new { principalType = type, principalId = id, permissionLevelId = level, includeDescendants = descendants, effect });
        async Task<Perm> Mine() { access.InvalidatePrincipals(); return await access.EffectiveFor(secId, wsSecurable); }

        // V1: a group with full control of the workspace
        var managers = (await sys.PostJson("/api/admin/groups", new { name = "مدیران اعتبارات (آزمون)" })).Str("id");
        await GrantOn(wsSecurable, "group", managers, BuiltinLevels.FullControl.Id);
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{managers}/members", new { userIds = new[] { secId } }));
        Assert.Equal(200, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{managers}/members", new { userIds = new[] { otherId } }));
        // … nor by nesting a group they are in, or by a dynamic rule that takes them in
        var team = (await sys.PostJson("/api/admin/groups", new { name = "تیم امنیت (آزمون)" })).Str("id");
        await sys.PostJson($"/api/admin/groups/{team}/members", new { userIds = new[] { secId } });
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/groups/{managers}/children", new { groupId = team }));
        var dyn = (await sys.PostJson("/api/admin/groups", new { name = "پویای اعتبارات (آزمون)", kind = "dynamic", rule = JsonNode.Parse("""{"field":"user.username","op":"eq","value":"ss_other"}""") })).Str("id");
        await GrantOn(wsSecurable, "group", dyn, BuiltinLevels.FullControl.Id);
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{dyn}", new { name = "پویای اعتبارات (آزمون)", rule = JsonNode.Parse("""{"field":"user.username","op":"in","value":["ss_other","ss_sec"]}""") }));
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/groups/{dyn}", new { name = "پویای اعتبارات (آزمون)", rule = JsonNode.Parse("""{"field":"user.username","op":"eq","value":"ss_none"}""") }));

        // V2: widening a level they hold there through a group (and anyone else holds there)
        var opsLevel = (await sys.PostJson("/api/permission-levels", new { code = "ss_ops", name = "مدیر عملیات شعبه (آزمون)", permissions = new[] { "browse", "view" } })).Str("id");
        var branch = (await sys.PostJson("/api/admin/groups", new { name = "عملیات شعبه (آزمون)" })).Str("id");
        await sys.PostJson($"/api/admin/groups/{branch}/members", new { userIds = new[] { secId } });
        await GrantOn(wsSecurable, "group", branch, Guid.Parse(opsLevel));
        var widened = await sec.PutAsJsonAsync($"/api/permission-levels/{opsLevel}", new { code = "ss_ops", name = "مدیر عملیات شعبه (آزمون)", permissions = new[] { "browse", "view", "manage_permissions", "sensitive", "delete" } });
        Assert.Equal(403, (int)widened.StatusCode);
        Assert.Equal((long)(Perm.BrowseStructure | Perm.ViewItems), await app.Db.Scalar<long>("select permissions from iam.permission_levels where id = @opsLevel::uuid", new { opsLevel }));
        // the workspace's own permission managers may, as may a system administrator
        Assert.Equal(200, await sys.Status(HttpMethod.Put, $"/api/permission-levels/{opsLevel}", new { code = "ss_ops", name = "مدیر عملیات شعبه (آزمون)", permissions = new[] { "browse", "view", "comment" } }));

        // V3: a business role with design rights there
        var chief = (await sys.PostJson("/api/admin/org/roles", new { code = "ss_chief", name = "رئیس شعبه (آزمون)" })).Str("id");
        await GrantOn(wsSecurable, "role", chief, BuiltinLevels.Design.Id);
        Assert.Equal(403, await sec.Status(HttpMethod.Post, "/api/admin/org/holders", new { userId = secId, roleId = chief }));
        Assert.Equal(200, await sec.Status(HttpMethod.Post, "/api/admin/org/holders", new { userId = otherId, roleId = chief }));

        // V4: a unit with full control (sub-units included), by a profile edit or by moving their own unit under it
        var fars = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "منطقهٔ فارس (آزمون)", kind = "region" })).Str("id");
        await GrantOn(wsSecurable, "org_unit", fars, BuiltinLevels.FullControl.Id, descendants: true);
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}", new { username = "ss_sec", displayName = "ss_sec", orgUnitId = fars }));
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/users/{otherId}", new { username = "ss_other", displayName = "ss_other", orgUnitId = fars }));
        var desk = (await sys.PostJson("/api/admin/org/units", new { parentId = Seeder.RootOrgUnit, name = "میز امنیت (آزمون)", kind = "team" })).Str("id");
        await sys.PutJson($"/api/admin/users/{secId}", new { username = "ss_sec", displayName = "ss_sec", orgUnitId = desk });
        Assert.Equal(403, await sec.Status(HttpMethod.Post, $"/api/admin/org/units/{desk}/move", new { parentId = fars }));
        // and attributes that take them into a dynamic group with rights
        var graded = (await sys.PostJson("/api/admin/groups", new { name = "درجه‌دار (آزمون)", kind = "dynamic", rule = JsonNode.Parse("""{"field":"user.attributes.grade","op":"gte","value":5}""") })).Str("id");
        await GrantOn(wsSecurable, "group", graded, BuiltinLevels.ReadLevel.Id);
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { grade = 7 } }));
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/admin/users/{secId}/attributes", new { attributes = new { branch_code = "12" } }));

        // after all of it the security administrator still holds only what the groups they were put in by others give
        Assert.Equal(Perm.BrowseStructure | Perm.ViewItems | Perm.Comment, await Mine());

        // a deny cannot be escaped by leaving the group it names
        var noReset = (await sys.PostJson("/api/permission-levels", new { code = "ss_no_reset", name = "منع بازنشانی (آزمون)", permissions = new[] { "reset_passwords" }, scope = "global" })).Str("id");
        var credit = (await sys.PostJson("/api/admin/groups", new { name = "کارشناسان اعتبارات (آزمون)" })).Str("id");
        await sys.PostJson($"/api/admin/groups/{credit}/members", new { userIds = new[] { secId } });
        await GrantOn(Root, "group", credit, Guid.Parse(noReset), effect: "deny");
        Assert.Equal(403, await sec.Status(HttpMethod.Delete, $"/api/admin/groups/{credit}/members/{secId}"));
        Assert.Equal(403, await sec.Status(HttpMethod.Delete, $"/api/admin/groups/{credit}"));
        access.InvalidatePrincipals();
        Assert.False((await access.EffectiveFor(secId, Root)).Has(Perm.ResetPasswords));
        Assert.Equal(200, await sys.Status(HttpMethod.Delete, $"/api/admin/groups/{credit}/members/{secId}"));
    }
}
