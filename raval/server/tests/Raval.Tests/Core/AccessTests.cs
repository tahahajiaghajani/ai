using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Http;
using Raval.Core.Data;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

public class AccessTests(TestApp app) : IClassFixture<TestApp>
{
    [DbFact]
    public async Task InheritanceDenyAndRowFilter()
    {
        var access = app.Services.GetRequiredService<AccessService>();
        var securables = app.Services.GetRequiredService<Securables>();
        var adminId = await app.CreateUser("acc_admin", admin: true);
        var userId = await app.CreateUser("acc_user");
        var admin = UserContext.For(new SessionUser(adminId, "acc_admin", "admin", null, true, true, false, "t"));
        var user = UserContext.For(new SessionUser(userId, "acc_user", "user", null, false, true, false, "t"));

        // a workspace securable under the root and a child (form) inheriting from it
        Guid ws = default, form = default;
        await app.Database.Db.Tx(async (c, tx) =>
        {
            ws = await securables.Create(tx, "workspace", null, "ws", adminId, null);
            form = await securables.Create(tx, "form", ws, "form", adminId, null);
        });
        access.InvalidateSecurables();
        Assert.False(await access.Has(user, form, Perm.ViewItems));

        var read = BuiltinLevels.ReadLevel.Id;
        await securables.AddAssignment(admin, ws, new AssignmentInput("user", userId, read));
        Assert.True(await access.Has(user, form, Perm.ViewItems)); // inherited

        // break on the form, deny there
        await securables.BreakInheritance(admin, form, copy: true);
        await securables.AddAssignment(admin, form, new AssignmentInput("everyone", null, BuiltinLevels.ViewOnly.Id, Effect: "deny"));
        Assert.False(await access.Has(user, form, Perm.ViewItems));
        Assert.True(await access.Has(user, ws, Perm.ViewItems));

        // restore → inherits again
        await securables.RestoreInheritance(admin, form);
        Assert.True(await access.Has(user, form, Perm.ViewItems));

        // row filter: only rows of the person's own city
        var ws2 = Guid.Empty;
        await app.Database.Db.Tx(async (c, tx) => ws2 = await securables.Create(tx, "workspace", null, "ws2", adminId, null));
        access.InvalidateSecurables();
        await securables.AddAssignment(admin, ws2, new AssignmentInput("user", userId, read, RowFilter: JsonNode.Parse("""{"field":"city","op":"eq","value":"تهران"}""")));
        var rows = await access.Rows(user, ws2, Perm.ViewItems);
        Assert.True(rows.Allowed);
        Assert.False(rows.All);
        Assert.Single(rows.Filters);

        var explain = await access.Explain(userId, ws2);
        Assert.Contains(explain.Assignments, a => a.Matched);
    }

    [DbFact]
    public async Task ApiLoginAndWorkspaces()
    {
        await app.CreateUser("api_admin", admin: true);
        var c = await app.Login("api_admin");
        var me = await c.GetJson("/api/auth/me");
        Assert.Contains("create_workspaces", me["permissions"]!.AsArray().Select(x => x!.GetValue<string>()));
        var created = await c.PostJson("/api/workspaces", new { key = "loans", name = "تسهیلات" });
        var list = await c.GetJson("/api/workspaces");
        Assert.Contains(list.AsArray(), w => w!["key"]!.GetValue<string>() == "loans");

        // CSRF guard: no header → 403
        var raw = app.Client();
        raw.DefaultRequestHeaders.Remove("X-Raval-Request");
        var r = await raw.PostAsync("/api/auth/logout", null);
        Assert.Equal(403, (int)r.StatusCode);
    }
}

public class AccessRulesTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public void DateOnlyValidityIsATehranDay()
    {
        var from = Securables.NormalizeValidity(new DateTime(2027, 1, 1), endOfDay: false)!.Value;
        var to = Securables.NormalizeValidity(new DateTime(2027, 1, 1), endOfDay: true)!.Value;
        Assert.Equal(new DateTime(2026, 12, 31, 20, 30, 0, DateTimeKind.Utc), from);           // 00:00 Tehran
        Assert.Equal(new DateTime(2027, 1, 1, 20, 29, 59, DateTimeKind.Utc), to);              // 23:59:59 Tehran
        var exact = new DateTime(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc);
        Assert.Equal(exact, Securables.NormalizeValidity(exact, endOfDay: true));             // instants are kept
    }

    [DbFact]
    public async Task SecurityAdminManagesGlobalGrantsWithoutEscalating()
    {
        var securables = app.Services.GetRequiredService<Securables>();
        var access = app.Services.GetRequiredService<AccessService>();
        var secId = await app.CreateUser("sec_admin");
        var otherId = await app.CreateUser("sec_target");
        var sysId = await app.CreateUser("sec_sys", admin: true);
        var sys = UserContext.For(new SessionUser(sysId, "sec_sys", "sys", null, true, true, false, "t"));
        await securables.AddAssignment(sys, WellKnown.SystemSecurable, new AssignmentInput("user", secId, BuiltinLevels.SecurityAdmin.Id));
        access.InvalidatePrincipals();
        var sec = UserContext.For(new SessionUser(secId, "sec_admin", "sec", null, false, true, false, "t"));

        // a security administrator may grant levels within their own rights on the root …
        await securables.AddAssignment(sec, WellKnown.SystemSecurable, new AssignmentInput("user", otherId, BuiltinLevels.HelpDesk.Id));
        // … but never a level carrying rights they do not hold (system administrator)
        var e = await Assert.ThrowsAsync<ApiException>(() => securables.AddAssignment(sec, WellKnown.SystemSecurable, new AssignmentInput("user", secId, BuiltinLevels.SystemAdmin.Id)));
        Assert.Equal(403, e.Status);
    }

    [DbFact]
    public async Task SecurityAdminCannotWidenALevelBeyondTheirOwnRights()
    {
        var securables = app.Services.GetRequiredService<Securables>();
        var access = app.Services.GetRequiredService<AccessService>();
        var secId = await app.CreateUser("lvl_sec");
        var sysId = await app.CreateUser("lvl_sys", admin: true);
        var sysCtx = UserContext.For(new SessionUser(sysId, "lvl_sys", "sys", null, true, true, false, "t"));
        await securables.AddAssignment(sysCtx, WellKnown.SystemSecurable, new AssignmentInput("user", secId, BuiltinLevels.SecurityAdmin.Id));
        access.InvalidatePrincipals();
        var sec = await app.Login("lvl_sec");
        var sys = await app.Login("lvl_sys");
        string[] everything = ["directory", "manage_system", "backups", "integrations", "manage_ai", "manage_queue", "retention", "create_workspaces"];

        // a global level within the security administrator's rights, assigned to themselves on the root …
        var level = (await sec.PostJson("/api/permission-levels", new { code = "lvl_dir", name = "پوشه", permissions = new[] { "directory" }, scope = "global" }))["id"]!.GetValue<string>();
        await sec.PostJson($"/api/securables/{WellKnown.SystemSecurable}/permissions", new { principalType = "user", principalId = secId, permissionLevelId = level });
        // … cannot then be widened to rights they do not hold
        var widened = await sec.PutAsJsonAsync($"/api/permission-levels/{level}", new { code = "lvl_dir", name = "پوشه", permissions = everything, scope = "global" });
        Assert.Equal(403, (int)widened.StatusCode);
        access.InvalidatePrincipals();
        Assert.False((await access.EffectiveFor(secId, WellKnown.SystemSecurable)).Has(Perm.ManageSystem));
        // nor created with them
        Assert.Equal(403, (int)(await sec.PostAsJsonAsync("/api/permission-levels", new { code = "lvl_all", name = "همه", permissions = everything, scope = "global" })).StatusCode);

        // an object level used on the root (everything inherits from it) is guarded the same way
        var rootObject = (await sys.PostJson("/api/permission-levels", new { code = "lvl_browse", name = "دیدن", permissions = new[] { "browse" } }))["id"]!.GetValue<string>();
        await sys.PostJson($"/api/securables/{WellKnown.SystemSecurable}/permissions", new { principalType = "everyone", permissionLevelId = rootObject });
        Assert.Equal(403, (int)(await sec.PutAsJsonAsync($"/api/permission-levels/{rootObject}", new { code = "lvl_browse", name = "دیدن", permissions = new[] { "browse", "view", "edit" } })).StatusCode);

        // an object level used elsewhere is the security administrator's to define; global codes are dropped from it
        var plain = (await sec.PostJson("/api/permission-levels", new { code = "lvl_review", name = "بازبینی", permissions = new[] { "browse", "view" } }))["id"]!.GetValue<string>();
        await sec.PutJson($"/api/permission-levels/{plain}", new { code = "lvl_review", name = "بازبینی", permissions = new[] { "browse", "view", "approve", "manage_system" } });
        Assert.Equal((long)(Perm.BrowseStructure | Perm.ViewItems | Perm.ApproveItems),
            await app.Database.Db.Scalar<long>("select permissions from iam.permission_levels where id = @plain::uuid", new { plain }));

        // a system administrator may widen any custom level; the audit row records both rights sets
        await sys.PutJson($"/api/permission-levels/{level}", new { code = "lvl_dir", name = "پوشه", permissions = new[] { "directory", "health" }, scope = "global" });
        var details = JsonNode.Parse((await app.Database.Db.Scalar<string>("select details::text from core.audit_log where action = 'permissions.level_changed' and object_id = @level order by id desc limit 1", new { level }))!)!;
        Assert.Equal(["directory"], details["from"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(["directory", "health"], details["to"]!.AsArray().Select(x => x!.GetValue<string>()).Order());
        Assert.Equal(400, (int)(await sys.PostAsJsonAsync("/api/permission-levels", new { code = "lvl_odd", name = "عجیب", permissions = new[] { "view" }, scope = "planet" })).StatusCode);
    }

    [DbFact]
    public async Task SharingIsForItemsOnly()
    {
        var securables = app.Services.GetRequiredService<Securables>();
        var access = app.Services.GetRequiredService<AccessService>();
        var sysId = await app.CreateUser("share_sys", admin: true);
        var editorId = await app.CreateUser("share_editor");
        var sys = UserContext.For(new SessionUser(sysId, "share_sys", "sys", null, true, true, false, "t"));
        var editor = UserContext.For(new SessionUser(editorId, "share_editor", "editor", null, false, true, false, "t"));
        Guid ws = default, library = default, form = default, record = default, document = default;
        await app.Database.Db.Tx(async (c, tx) =>
        {
            ws = await securables.Create(tx, "workspace", null, "share-ws", sysId, null);
            library = await securables.Create(tx, "library", ws, "share-lib", sysId, ws);
            form = await securables.Create(tx, "form", ws, "share-form", sysId, ws);
            record = await securables.Create(tx, "record", form, "share-record", sysId, ws);
            document = await securables.Create(tx, "document", library, "share-doc", sysId, ws);
        });
        access.InvalidateSecurables();
        // "edit" carries ShareItems but not ManagePermissions
        await securables.AddAssignment(sys, ws, new AssignmentInput("user", editorId, BuiltinLevels.Edit.Id));

        // containers: the workspace, a library, a form — sharing would hand out the whole container
        foreach (var container in new[] { ws, library, form })
        {
            var e = await Assert.ThrowsAsync<ApiException>(() => securables.AddAssignment(editor, container, new AssignmentInput("everyone", null, BuiltinLevels.ReadLevel.Id)));
            Assert.Equal(403, e.Status);
        }
        Assert.True((await access.Securable(library))!.Inherits);
        // items: a record and a document may be shared within the person's own rights (with a person: the default sharing
        // policy never opens an item to everyone, SharingTests)
        var friendId = await app.CreateUser("share_friend");
        await securables.AddAssignment(editor, record, new AssignmentInput("user", friendId, BuiltinLevels.ReadLevel.Id));
        await securables.AddAssignment(editor, document, new AssignmentInput("user", friendId, BuiltinLevels.ReadLevel.Id));
    }

    [DbFact]
    public async Task SystemAdministratorsSeeEveryItemWithUniquePermissions()
    {
        var securables = app.Services.GetRequiredService<Securables>();
        var access = app.Services.GetRequiredService<AccessService>();
        var adminId = await app.CreateUser("uacl_admin", admin: true);
        var ownerId = await app.CreateUser("uacl_owner");
        var admin = UserContext.For(new SessionUser(adminId, "uacl_admin", "admin", null, true, true, false, "t"));
        Guid ws = default, item = default;
        await app.Database.Db.Tx(async (c, tx) =>
        {
            ws = await securables.Create(tx, "workspace", null, "uacl-ws", adminId, null);
            item = await securables.Create(tx, "record", ws, "uacl-item", ownerId, ws);
        });
        access.InvalidateSecurables();
        // the item's own ACL names only its owner; the administrator is not mentioned (nor denied)
        await securables.BreakInheritance(admin, item, copy: false);
        await securables.AddAssignment(admin, item, new AssignmentInput("user", ownerId, BuiltinLevels.ReadLevel.Id));
        Assert.True(await access.Has(admin, item, Perm.ViewItems));
        Assert.Contains(item, await access.AclIdsWith(admin, Perm.ViewItems));
    }

    [DbFact]
    public async Task APersonsContextSeesTheirSubUnits()
    {
        var access = app.Services.GetRequiredService<AccessService>();
        Guid region = Guid.CreateVersion7(), branch = Guid.CreateVersion7();
        await app.Database.Db.Exec("""
            insert into iam.org_units (id, parent_id, name, kind) values (@region, '00000000-0000-0000-0003-000000000001', 'منطقهٔ آزمون', 'region');
            insert into iam.org_units (id, parent_id, name, kind) values (@branch, @region, 'شعبهٔ آزمون', 'branch');
            """, new { region, branch });
        access.InvalidatePrincipals();
        var userId = await app.CreateUser("tree_user", orgUnitId: region);
        var ctx = (await access.Principals(userId)).Context();
        var rule = JsonNode.Parse("""{"field":"unit","op":"inMyUnitTree"}""");
        Assert.True(ConditionEvaluator.Evaluate(rule, _ => JsonValue.Create(branch.ToString()), ctx));
        Assert.True(ConditionEvaluator.Evaluate(rule, _ => JsonValue.Create(region.ToString()), ctx));
        Assert.False(ConditionEvaluator.Evaluate(rule, _ => JsonValue.Create("00000000-0000-0000-0003-000000000001"), ctx));
    }

    [DbFact]
    public async Task ARoleGrantScopedToAUnitReachesOnlyTheHoldersThere()
    {
        var securables = app.Services.GetRequiredService<Securables>();
        var access = app.Services.GetRequiredService<AccessService>();
        var directory = app.Services.GetRequiredService<Raval.Modules.Identity.PrincipalDirectory>();
        var sysId = await app.CreateUser("rus_sys", admin: true);
        var sys = UserContext.For(new SessionUser(sysId, "rus_sys", "sys", null, true, true, false, "t"));
        Guid fars = Guid.CreateVersion7(), shiraz = Guid.CreateVersion7(), tehran = Guid.CreateVersion7(), role = Guid.CreateVersion7();
        await app.Database.Db.Exec("""
            insert into iam.org_units (id, parent_id, name, kind, path) values (@fars, '00000000-0000-0000-0003-000000000001', 'منطقهٔ فارس', 'region', array['00000000-0000-0000-0003-000000000001'::uuid, @fars]);
            insert into iam.org_units (id, parent_id, name, kind, path) values (@shiraz, @fars, 'شعبهٔ شیراز', 'branch', array['00000000-0000-0000-0003-000000000001'::uuid, @fars, @shiraz]);
            insert into iam.org_units (id, parent_id, name, kind, path) values (@tehran, '00000000-0000-0000-0003-000000000001', 'منطقهٔ تهران', 'region', array['00000000-0000-0000-0003-000000000001'::uuid, @tehran]);
            insert into iam.roles (id, code, name) values (@role, 'rus_branch_head', 'رئیس شعبه');
            """, new { fars, shiraz, tehran, role });
        // the same role held in a branch of Fars, in the Fars region itself, in another region and with no unit
        var inBranch = await app.CreateUser("rus_branch");
        var inRegion = await app.CreateUser("rus_region");
        var elsewhere = await app.CreateUser("rus_tehran");
        var noUnit = await app.CreateUser("rus_nounit");
        foreach (var (user, unit) in new (Guid, Guid?)[] { (inBranch, shiraz), (inRegion, fars), (elsewhere, tehran), (noUnit, null) })
            await app.Database.Db.Exec("insert into iam.user_roles (id, user_id, role_id, org_unit_id) values (gen_random_uuid(), @user, @role, @unit)", new { user, role, unit });
        access.InvalidatePrincipals();
        Guid tree = default, regionOnly = default, everywhere = default;
        await app.Database.Db.Tx(async (c, tx) =>
        {
            tree = await securables.Create(tx, "workspace", null, "rus-tree", sysId, null);
            regionOnly = await securables.Create(tx, "workspace", null, "rus-region", sysId, null);
            everywhere = await securables.Create(tx, "workspace", null, "rus-all", sysId, null);
        });
        access.InvalidateSecurables();
        await securables.AddAssignment(sys, tree, new AssignmentInput("role", role, BuiltinLevels.ReadLevel.Id, ScopeUnitId: fars, IncludeDescendants: true));
        await securables.AddAssignment(sys, regionOnly, new AssignmentInput("role", role, BuiltinLevels.ReadLevel.Id, ScopeUnitId: fars));
        await securables.AddAssignment(sys, everywhere, new AssignmentInput("role", role, BuiltinLevels.ReadLevel.Id));

        UserContext Ctx(Guid id) => UserContext.For(new SessionUser(id, id.ToString(), "u", null, false, true, false, "t"));
        async Task<Guid[]> Readers(Guid ws)
        {
            var r = new List<Guid>();
            foreach (var u in new[] { inBranch, inRegion, elsewhere, noUnit })
                if (await access.Has(Ctx(u), ws, Perm.ViewItems)) r.Add(u);
            return [.. r.Order()];
        }
        // «رئیس شعبه» of Fars and its branches: the holders in Fars and under it, never a holding without a unit
        Assert.Equal(new[] { inBranch, inRegion }.Order(), await Readers(tree));
        Assert.Equal(new[] { inRegion }, await Readers(regionOnly));
        // a grant without a unit reaches every holder, the one without a unit included
        Assert.Equal(new[] { inBranch, inRegion, elsewhere, noUnit }.Order(), await Readers(everywhere));

        // the other direction (who is behind the grant: reviews, reports, «who holds») agrees
        Assert.Equal(new[] { inBranch, inRegion }.Order(), (await directory.UsersOf("role", role, fars, true)).Order());
        Assert.Equal(new[] { inRegion }, (await directory.UsersOf("role", role, fars, false)).Order());
        Assert.Equal(new[] { inBranch, inRegion, elsewhere, noUnit }.Order(), (await directory.UsersOf("role", role, null, false)).Order());

        // «check permissions» says why the holding without a unit does not count
        var why = (await access.Explain(noUnit, tree)).Assignments.Single(a => a.Assignment.PrincipalType == "role");
        Assert.False(why.Matched);
        Assert.Equal("این سمت را در واحد این دسترسی ندارد", why.Why);
        Assert.Equal("شامل این شخص نیست", (await access.Explain(sysId, tree)).Assignments.Single(a => a.Assignment.PrincipalType == "role").Why);

        // the scope is recorded with the grant, and only a role takes one (in a unit that exists)
        Assert.Equal(fars.ToString(), await app.Database.Db.Scalar<string>(
            "select details->>'scopeUnitId' from core.audit_log where action = 'permissions.granted' and object_id = @tree and (details->>'includeDescendants')::boolean",
            new { tree = tree.ToString() }));
        var e = await Assert.ThrowsAsync<ApiException>(() => securables.AddAssignment(sys, everywhere, new AssignmentInput("user", inBranch, BuiltinLevels.ReadLevel.Id, ScopeUnitId: fars)));
        Assert.Equal(400, e.Status);
        e = await Assert.ThrowsAsync<ApiException>(() => securables.AddAssignment(sys, everywhere, new AssignmentInput("role", role, BuiltinLevels.ReadLevel.Id, ScopeUnitId: Guid.CreateVersion7())));
        Assert.Equal(400, e.Status);
        // «and sub-units» without a scope unit means nothing for a role: it is not kept
        var plain = await securables.AddAssignment(sys, everywhere, new AssignmentInput("role", role, BuiltinLevels.ContributeLevel.Id, IncludeDescendants: true));
        Assert.False(await app.Database.Db.Scalar<bool>("select include_descendants from iam.role_assignments where id = @plain", new { plain }));
    }

    [DbFact]
    public async Task DynamicGroupInsideAGroupGrantsThroughTheParent()
    {
        var securables = app.Services.GetRequiredService<Securables>();
        var access = app.Services.GetRequiredService<AccessService>();
        var userId = await app.CreateUser("dyn_member");
        var sysId = await app.CreateUser("dyn_sys", admin: true);
        Guid dyn = Guid.CreateVersion7(), parent = Guid.CreateVersion7(), ws = Guid.Empty;
        await app.Database.Db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("update iam.users set attributes = '{\"branch\":\"101\"}' where id = @userId", new { userId }));
            await c.ExecuteAsync(tx.Cmd("insert into iam.groups (id, name, kind, rule) values (@dyn, 'branch-101', 'dynamic', @rule::jsonb)",
                new { dyn, rule = """{"field":"user.attributes.branch","op":"eq","value":"101"}""" }));
            await c.ExecuteAsync(tx.Cmd("insert into iam.groups (id, name, kind) values (@parent, 'all-branches', 'local')", new { parent }));
            await c.ExecuteAsync(tx.Cmd("insert into iam.group_groups (parent_id, child_id) values (@parent, @dyn)", new { parent, dyn }));
            ws = await securables.Create(tx, "workspace", null, "dyn-ws", sysId, null);
        });
        access.InvalidatePrincipals();
        access.InvalidateSecurables();
        var sys = UserContext.For(new SessionUser(sysId, "dyn_sys", "sys", null, true, true, false, "t"));
        await securables.AddAssignment(sys, ws, new AssignmentInput("group", parent, BuiltinLevels.ReadLevel.Id));
        var user = UserContext.For(new SessionUser(userId, "dyn_member", "m", null, false, true, false, "t"));
        Assert.True(await access.Has(user, ws, Perm.ViewItems));
    }
}
