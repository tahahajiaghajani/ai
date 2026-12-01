using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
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
