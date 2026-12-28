using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// An access review removes nothing its decider could not remove directly: on the system root only levels within their
/// own rights, never a deny that restricts them, and nobody decides on a line that covers themselves through a group.
/// </summary>
public class AccessReviewGuardTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    [DbFact]
    public async Task ARootReviewRemovesOnlyWhatItsDeciderCouldRemoveDirectly()
    {
        await app.User("rg_sys", admin: true);
        var sys = await app.Login("rg_sys");
        var secId = await app.User("rg_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var sec = await app.Login("rg_sec");
        var deskId = await app.User("rg_desk");
        var access = app.Get<AccessService>();
        async Task<string> Grant(string type, string? id, Guid level, string effect = "allow") =>
            (await sys.PostJson($"/api/securables/{Root}/permissions", new { principalType = type, principalId = id, permissionLevelId = level, effect })).Str("id");

        // a deny on the security administrator's own group, a group of system administrators, a directory grant they could give
        var noReset = Guid.Parse((await sys.PostJson("/api/permission-levels", new { code = "rg_no_reset", name = "منع بازنشانی (بازبینی)", permissions = new[] { "reset_passwords" }, scope = "global" })).Str("id"));
        var credit = (await sys.PostJson("/api/admin/groups", new { name = "کارشناسان اعتبارات (بازبینی)" })).Str("id");
        await sys.PostJson($"/api/admin/groups/{credit}/members", new { userIds = new[] { secId } });
        var deny = await Grant("group", credit, noReset, "deny");
        var seniors = (await sys.PostJson("/api/admin/groups", new { name = "مدیران ارشد (بازبینی)" })).Str("id");
        var seniorsGrant = await Grant("group", seniors, BuiltinLevels.SystemAdmin.Id);
        var deskGrant = await Grant("user", deskId.ToString(), BuiltinLevels.Member.Id);
        access.InvalidatePrincipals();
        Assert.False((await access.EffectiveFor(secId, Root)).Has(Perm.ResetPasswords));

        // the reported way: a review of the system root, the security administrator their own reviewer
        var id = (await sec.PostJson("/api/admin/access-reviews", new { securableId = Root, reviewerId = secId, defaultDecision = "keep", dueAt = DateTime.UtcNow.AddDays(7) })).Str("id");
        var lines = (await sec.GetJson($"/api/access-reviews/{id}"))["lines"]!.AsArray();
        string Line(string assignment) => lines.First(l => l!["assignmentId"]?.GetValue<string>() == assignment)!.Str("id");
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/access-reviews/{id}/items/{Line(deny)}", new { decision = "remove" }));
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/access-reviews/{id}/items/{Line(deny)}", new { decision = "keep" }));
        Assert.Equal(403, await sec.Status(HttpMethod.Put, $"/api/access-reviews/{id}/items/{Line(seniorsGrant)}", new { decision = "remove" }));
        Assert.Equal(200, await sec.Status(HttpMethod.Put, $"/api/access-reviews/{id}/items/{Line(deskGrant)}", new { decision = "remove" }));
        // «remove all» leaves alone what they could not remove directly
        await sec.PostJson($"/api/access-reviews/{id}/decide-all", new { decision = "remove" });
        var decided = (await sec.GetJson($"/api/access-reviews/{id}"))["lines"]!.AsArray();
        Assert.Null(decided.First(l => l!.Str("assignmentId") == deny)!["decision"]?.GetValue<string>());
        Assert.Null(decided.First(l => l!.Str("assignmentId") == seniorsGrant)!["decision"]?.GetValue<string>());
        var done = await sec.PostJson($"/api/access-reviews/{id}/complete", new { });
        Assert.True(done["removed"]!.GetValue<int>() >= 1);

        async Task<bool> Present(string assignment) => await app.Db.Scalar<bool>("select exists(select 1 from iam.role_assignments where id = @assignment::uuid)", new { assignment });
        Assert.True(await Present(deny));
        Assert.True(await Present(seniorsGrant));
        Assert.False(await Present(deskGrant));
        access.InvalidatePrincipals();
        Assert.False((await access.EffectiveFor(secId, Root)).Has(Perm.ResetPasswords));

        // a review that defaults to «remove» and applies itself when overdue removes only what its creator could remove
        var deskGrant2 = await Grant("user", deskId.ToString(), BuiltinLevels.Member.Id);
        var auto = (await sec.PostJson("/api/admin/access-reviews", new { securableId = Root, reviewerId = deskId, defaultDecision = "remove", autoApply = true, dueAt = DateTime.UtcNow.AddDays(1) })).Str("id");
        await app.Db.Exec("update iam.access_reviews set due_at = now() - interval '1 hour' where id = @auto::uuid", new { auto });
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AccessReviewService>().Housekeeping(default);
        Assert.Equal("completed", await app.Db.Scalar<string>("select status from iam.access_reviews where id = @auto::uuid", new { auto }));
        Assert.True(await Present(deny));
        Assert.True(await Present(seniorsGrant));
        Assert.False(await Present(deskGrant2));

        // the same review in a system administrator's hands applies every decision
        var full = (await sys.PostJson("/api/admin/access-reviews", new { securableId = Root, reviewerId = deskId, defaultDecision = "keep", dueAt = DateTime.UtcNow.AddDays(7) })).Str("id");
        var fullLines = (await sys.GetJson($"/api/access-reviews/{full}"))["lines"]!.AsArray();
        await sys.PutJson($"/api/access-reviews/{full}/items/{fullLines.First(l => l!.Str("assignmentId") == deny)!.Str("id")}", new { decision = "remove" });
        await sys.PostJson($"/api/access-reviews/{full}/complete", new { });
        Assert.False(await Present(deny));
    }
}
