using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

public class AccessWorkflowTests(AdminApp app) : IClassFixture<AdminApp>
{
    private async Task<Guid> Workspace(Guid owner, string title, string type = "workspace", Guid? parent = null)
    {
        var securables = app.Get<Securables>();
        var id = Guid.Empty;
        await app.Db.Tx(async (c, tx) => id = await securables.Create(tx, type, parent, title, owner, null));
        // a workspace starts with its own empty ACL (as the workspaces module creates them); children inherit
        if (parent is null) await app.Db.Exec("update iam.securables set inherits = false, acl_id = id where id = @id", new { id });
        app.Get<AccessService>().InvalidateSecurables();
        return id;
    }

    [DbFact]
    public async Task DelegationsSelfServiceAndAdmin()
    {
        await app.User("d_admin", levels: [BuiltinLevels.HelpDesk]);
        var bossId = await app.User("d_boss", displayName: "رئیس");
        var deputyId = await app.User("d_deputy", displayName: "معاون");
        var otherId = await app.User("d_other");
        var boss = await app.Login("d_boss");

        var from = DateTime.UtcNow.AddHours(-1);
        var to = DateTime.UtcNow.AddDays(10);
        Assert.Equal(422, await boss.Status(HttpMethod.Post, "/api/me/delegations", new { toUserId = bossId, validFrom = from, validTo = to }));
        Assert.Equal(422, await boss.Status(HttpMethod.Post, "/api/me/delegations", new { toUserId = deputyId, validFrom = to, validTo = from }));
        var d = await boss.PostJson("/api/me/delegations", new { toUserId = deputyId, validFrom = from, validTo = to, reason = "مرخصی" });
        // one delegate per time and scope
        Assert.Equal(409, await boss.Status(HttpMethod.Post, "/api/me/delegations", new { toUserId = otherId, validFrom = DateTime.UtcNow.AddDays(1), validTo = DateTime.UtcNow.AddDays(2) }));
        var mine = await boss.GetJson("/api/me/delegations");
        Assert.Equal("active", mine[0]!.Str("state"));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @deputyId and kind = 'delegation.created')", new { deputyId }));

        // the delegate cannot revoke someone else's delegation; the owner can
        var deputy = await app.Login("d_deputy");
        Assert.Equal(403, await deputy.Status(HttpMethod.Delete, $"/api/me/delegations/{d["id"]}"));
        await boss.DeleteJson($"/api/me/delegations/{d["id"]}");
        Assert.Equal("revoked", (await boss.GetJson("/api/me/delegations"))[0]!.Str("state"));

        // administrators delegate on behalf of someone (audited), plain users cannot use the admin endpoint
        var admin = await app.Login("d_admin");
        Assert.Equal(403, await admin.Status(HttpMethod.Post, "/api/admin/delegations", new { fromUserId = bossId, toUserId = otherId, validTo = to }));
        await app.User("d_hr", levels: [BuiltinLevels.SystemAdmin]);
        var hr = await app.Login("d_hr");
        await hr.PostJson("/api/admin/delegations", new { fromUserId = bossId, toUserId = otherId, validTo = to, scope = new { all = true } });
        var all = await hr.GetJson($"/api/admin/delegations?userId={bossId}&active=true");
        Assert.Single(all.AsArray());
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'delegation.created' and (details->>'onBehalf')::boolean)"));
    }

    [DbFact]
    public async Task AccessRequestEndToEnd()
    {
        var ownerId = await app.User("r_owner", displayName: "مالک فضا");
        var requesterId = await app.User("r_requester", displayName: "درخواست‌کننده");
        var adminId = await app.User("r_admin", admin: true);
        var access = app.Get<AccessService>();
        var securables = app.Get<Securables>();
        var ws = await Workspace(adminId, "فضای حقوقی");
        var form = await Workspace(adminId, "قراردادها", "form", ws);
        await securables.AddAssignment(app.Ctx(adminId, "r_admin", true), ws, new AssignmentInput("user", ownerId, BuiltinLevels.FullControl.Id));
        var requester = await app.Login("r_requester");
        var owner = await app.Login("r_owner");

        // the request page hides the title of something the person cannot see
        var target = await requester.GetJson($"/api/access-requests/target/{form}");
        Assert.Null(target["securable"]!["title"]);
        Assert.Contains(target["levels"]!.AsArray(), l => l!.Str("code") == "read");

        Assert.Equal(422, await requester.Status(HttpMethod.Post, "/api/access-requests", new { securableId = form, permissionLevelId = BuiltinLevels.ReadLevel.Id }));
        var req = await requester.PostJson("/api/access-requests", new { securableId = form, permissionLevelId = BuiltinLevels.ReadLevel.Id, reason = "بررسی قرارداد شعبه" });
        Assert.Equal(409, await requester.Status(HttpMethod.Post, "/api/access-requests", new { securableId = form, permissionLevelId = BuiltinLevels.ReadLevel.Id, reason = "دوباره" }));

        // the people who manage the item's permissions are notified and see it in their approvals box
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @ownerId and kind = 'access.request')", new { ownerId }));
        var approvals = await owner.GetJson("/api/access-requests?box=approvals");
        Assert.Single(approvals.AsArray());
        Assert.Empty((await requester.GetJson("/api/access-requests?box=approvals")).AsArray());
        Assert.Null((await requester.GetJson("/api/access-requests?box=mine"))[0]!["securableTitle"]);

        // nobody approves their own request; someone without permission management cannot decide
        Assert.Equal(403, await requester.Status(HttpMethod.Post, $"/api/access-requests/{req["id"]}/approve", new { }));
        var stranger = await app.Login("r_admin");
        await app.Db.Exec("update iam.users set is_system_admin = false where id = @adminId", new { adminId });
        await app.Db.Exec("delete from iam.role_assignments where principal_id = @adminId", new { adminId });
        access.InvalidatePrincipals();
        access.InvalidateSecurables();

        // approve for 30 days: the assignment exists on the form (inheritance broken with a copy) and works
        var approved = await owner.PostJson($"/api/access-requests/{req["id"]}/approve", new { note = "تا پایان بررسی", validTo = DateTime.UtcNow.AddDays(30) });
        var requesterCtx = app.Ctx(requesterId, "r_requester");
        Assert.True(await access.Has(requesterCtx, form, Perm.ViewItems));
        Assert.False(await access.Has(requesterCtx, ws, Perm.ViewItems));
        var assignment = await app.Db.One<(Guid SecurableId, DateTime? ValidTo)>("select securable_id, valid_to from iam.role_assignments where id = @id::uuid", new { id = approved.Str("assignmentId") });
        Assert.Equal(form, assignment.SecurableId);
        Assert.NotNull(assignment.ValidTo);
        var mine = await requester.GetJson("/api/access-requests?box=mine");
        Assert.Equal("approved", mine[0]!.Str("status"));
        Assert.Equal("قراردادها", mine[0]!.Str("securableTitle")); // visible now
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @requesterId and kind = 'access.request_decided')", new { requesterId }));
        Assert.Equal(409, await owner.Status(HttpMethod.Post, $"/api/access-requests/{req["id"]}/reject", new { note = "دیر" }));

        // reject path and cancel path
        var req2 = await requester.PostJson("/api/access-requests", new { securableId = form, permissionLevelId = BuiltinLevels.ContributeLevel.Id, reason = "ویرایش" });
        Assert.Equal(403, await stranger.Status(HttpMethod.Post, $"/api/access-requests/{req2["id"]}/reject", new { }));
        await owner.PostJson($"/api/access-requests/{req2["id"]}/reject", new { note = "لازم نیست" });
        var req3 = await requester.PostJson("/api/access-requests", new { securableId = form, permissionLevelId = BuiltinLevels.ContributeLevel.Id, reason = "ویرایش دوباره" });
        await requester.PostJson($"/api/access-requests/{req3["id"]}/cancel", new { });
        var statuses = (await requester.GetJson("/api/access-requests?box=mine")).AsArray().Select(r => r!.Str("status")).ToList();
        Assert.Contains("rejected", statuses);
        Assert.Contains("cancelled", statuses);
        Assert.False(await access.Has(requesterCtx, form, Perm.EditItems));
    }

    [DbFact]
    public async Task AccessReviewsApplyDecisions()
    {
        var secId = await app.User("v_sec", levels: [BuiltinLevels.SecurityAdmin]);
        var reviewerId = await app.User("v_reviewer");
        var keepId = await app.User("v_keep");
        var dropId = await app.User("v_drop");
        var adminId = await app.User("v_admin", admin: true);
        var adminCtx = app.Ctx(adminId, "v_admin", true);
        var access = app.Get<AccessService>();
        var securables = app.Get<Securables>();
        var ws = await Workspace(adminId, "خزانه");
        await securables.AddAssignment(adminCtx, ws, new AssignmentInput("user", keepId, BuiltinLevels.ReadLevel.Id));
        await securables.AddAssignment(adminCtx, ws, new AssignmentInput("user", dropId, BuiltinLevels.ContributeLevel.Id));
        await securables.AddAssignment(adminCtx, ws, new AssignmentInput("user", reviewerId, BuiltinLevels.ReadLevel.Id));
        var sec = await app.Login("v_sec");
        var reviewer = await app.Login("v_reviewer");

        Assert.Equal(403, await reviewer.Status(HttpMethod.Post, "/api/admin/access-reviews", new { securableId = ws, reviewerId }));
        var review = await sec.PostJson("/api/admin/access-reviews", new { securableId = ws, reviewerId, dueAt = DateTime.UtcNow.AddDays(7) });
        var id = review.Str("id");
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @reviewerId and kind = 'access.review')", new { reviewerId }));
        var mine = await reviewer.GetJson("/api/access-reviews");
        Assert.Single(mine.AsArray());
        var detail = await reviewer.GetJson($"/api/access-reviews/{id}");
        var lines = detail["lines"]!.AsArray();
        Assert.Equal(3, lines.Count);
        string Line(Guid user) => lines.First(l => l!["principalId"]?.GetValue<string>() == user.ToString())!.Str("id");

        // nobody certifies their own access; the rest is decided by the reviewer
        Assert.Equal(403, await reviewer.Status(HttpMethod.Put, $"/api/access-reviews/{id}/items/{Line(reviewerId)}", new { decision = "keep" }));
        await reviewer.PutJson($"/api/access-reviews/{id}/items/{Line(keepId)}", new { decision = "keep" });
        await reviewer.PutJson($"/api/access-reviews/{id}/items/{Line(dropId)}", new { decision = "remove", note = "انتقال یافته" });
        // one line still undecided and no default decision → cannot complete
        Assert.Equal(409, await reviewer.Status(HttpMethod.Post, $"/api/access-reviews/{id}/complete"));
        await sec.PutJson($"/api/access-reviews/{id}/items/{Line(reviewerId)}", new { decision = "keep" });
        var done = await reviewer.PostJson($"/api/access-reviews/{id}/complete", new { });
        Assert.Equal(1, done["removed"]!.GetValue<int>());
        Assert.False(await access.Has(app.Ctx(dropId), ws, Perm.ViewItems));
        Assert.True(await access.Has(app.Ctx(keepId), ws, Perm.ViewItems));
        Assert.Equal(409, await reviewer.Status(HttpMethod.Put, $"/api/access-reviews/{id}/items/{Line(keepId)}", new { decision = "remove" }));

        // group membership review with auto-apply and a default decision when overdue
        var group = (await sec.PostJson("/api/admin/groups", new { name = "دسترسی سوئیفت" }))["id"]!.GetValue<string>();
        await sec.PostJson($"/api/admin/groups/{group}/members", new { userIds = new[] { keepId, dropId } });
        var gr = await sec.PostJson("/api/admin/access-reviews", new { kind = "group", groupId = group, reviewerId, defaultDecision = "remove", autoApply = true, dueAt = DateTime.UtcNow.AddDays(1) });
        var grId = gr.Str("id");
        var gLines = (await reviewer.GetJson($"/api/access-reviews/{grId}"))["lines"]!.AsArray();
        await reviewer.PutJson($"/api/access-reviews/{grId}/items/{gLines.First(l => l!["principalId"]!.GetValue<string>() == keepId.ToString())!.Str("id")}", new { decision = "keep" });
        await app.Db.Exec("update iam.access_reviews set due_at = now() - interval '1 hour' where id = @grId::uuid", new { grId });
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<Raval.Modules.Identity.AccessReviewService>().Housekeeping(default);
        Assert.Equal("completed", await app.Db.Scalar<string>("select status from iam.access_reviews where id = @grId::uuid", new { grId }));
        var left = (await app.Db.Query<Guid>("select user_id from iam.group_members where group_id = @group::uuid", new { group })).ToList();
        Assert.Equal([keepId], left);
    }

    [DbFact]
    public async Task AccessReportsAndOversharing()
    {
        var adminId = await app.User("x_admin", admin: true);
        var adminCtx = app.Ctx(adminId, "x_admin", true);
        var auditorId = await app.User("x_auditor", levels: [BuiltinLevels.Auditor]);
        var userId = await app.User("x_user");
        var securables = app.Get<Securables>();
        var ws = await Workspace(adminId, "عمومی شعب");
        var form = await Workspace(adminId, "فرم مرخصی", "form", ws);
        var doc = await Workspace(adminId, "سند محرمانه", "document", ws);
        await app.Db.Exec("update iam.securables set sensitivity = 'confidential' where id = @doc", new { doc });
        var group = Guid.CreateVersion7();
        await app.Db.Exec("insert into iam.groups (id, name) values (@group, 'کارمندان')", new { group });
        await app.Db.Exec("insert into iam.group_members (group_id, user_id) values (@group, @userId)", new { group, userId });
        app.Get<AccessService>().InvalidatePrincipals();
        await securables.AddAssignment(adminCtx, ws, new AssignmentInput("group", group, BuiltinLevels.ReadLevel.Id));
        await securables.AddAssignment(adminCtx, form, new AssignmentInput("user", userId, BuiltinLevels.ContributeLevel.Id));
        await securables.AddAssignment(adminCtx, doc, new AssignmentInput("everyone", null, BuiltinLevels.ReadLevel.Id));
        // a grant to a person who has since been disabled
        var goneId = await app.User("x_gone");
        await securables.AddAssignment(adminCtx, ws, new AssignmentInput("user", goneId, BuiltinLevels.ReadLevel.Id));
        await app.Db.Exec("update iam.users set status = 'disabled' where id = @goneId", new { goneId });

        var auditor = await app.Login("x_auditor");
        var report = await auditor.GetJson($"/api/admin/access/principal?type=user&id={userId}");
        var items = report["items"]!.AsArray();
        var wsItem = items.First(i => i!["securable"]!.Str("id") == ws.ToString())!;
        Assert.Equal("group", wsItem["grants"]![0]!["via"]!.Str("type"));
        Assert.True(wsItem["inheritedCount"]!.GetValue<int>() >= 0);
        var formItem = items.First(i => i!["securable"]!.Str("id") == form.ToString())!;
        Assert.Contains(formItem["effective"]!.AsArray(), c => c!.GetValue<string>() == "add");
        Assert.Contains(items, i => i!["securable"]!.Str("id") == doc.ToString()); // through "everyone"

        var groupReport = await auditor.GetJson($"/api/admin/access/principal?type=group&id={group}");
        Assert.Contains(groupReport["items"]!.AsArray(), i => i!["securable"]!.Str("id") == ws.ToString());

        var over = await auditor.GetJson("/api/admin/access/oversharing?largeGroup=1");
        Assert.Contains(over["everyone"]!.AsArray(), e => e!["securable"]!.Str("id") == doc.ToString() && e!.Str("severity") == "high");
        Assert.Contains(over["direct"]!.AsArray(), e => e!["securable"]!.Str("id") == form.ToString());
        Assert.Contains(over["large"]!.AsArray(), e => e!["principal"]!.Str("id") == group.ToString());
        Assert.Contains(over["orphaned"]!.AsArray(), e => e!.Str("principalId") == goneId.ToString() && e!.Str("problem") == "disabled");
        Assert.True(over["summary"]!["everyone"]!.GetValue<int>() >= 1);
        var unique = await auditor.GetJson("/api/admin/access/unique");
        Assert.Contains(unique.AsArray(), u => u!.Str("id") == form.ToString());

        Assert.Equal(403, await (await app.Login("x_user")).Status(HttpMethod.Get, "/api/admin/access/oversharing"));
    }

    [DbFact]
    public async Task AccessReportsSortPersianNamesInPersianOrder()
    {
        // the lists the reports sort in memory follow Persian alphabetical order, the order of the database's ICU fa-IR
        // collation, whatever culture raval.exe runs with: the invariant one (Unicode's root order) puts «ه» before «و»
        var adminId = await app.User("po_admin", admin: true);
        var admin = await app.Login("po_admin");
        string[] persian = ["گلناز", "وحید", "هادی", "یاسر"];
        string[] created = ["یاسر", "هادی", "گلناز", "وحید"];
        for (var i = 0; i < created.Length; i++) await admin.PostJson("/api/workspaces", new { key = $"po-{i}", name = created[i] });
        List<string> Ours(JsonNode list) =>
            [.. list.AsArray().Select(x => x!["securable"]!.Str("workspaceName")).OfType<string>().Where(persian.Contains)];

        var report = await admin.GetJson($"/api/admin/access/principal?type=user&id={adminId}");
        Assert.Equal(persian, Ours(report["items"]!));
        var over = await admin.GetJson("/api/admin/access/oversharing");
        Assert.Equal(persian.Reverse(), Ours(over["direct"]!)); // the direct grants kept: the last 500 by workspace name
    }
}
