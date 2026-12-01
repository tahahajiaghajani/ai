using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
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
