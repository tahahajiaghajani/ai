using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Modules.Identity;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// «درخواست دسترسی» where access is refused, the optional first step at the requester's manager, and the expiry of
/// requests nobody decided.
/// </summary>
public class AccessRequestStepsTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly Guid Root = WellKnown.SystemSecurable;

    private async Task<Guid> Workspace(Guid owner, string title)
    {
        var securables = app.Get<Securables>();
        var id = Guid.Empty;
        await app.Db.Tx(async (c, tx) => id = await securables.Create(tx, "workspace", null, title, owner, null));
        await app.Db.Exec("update iam.securables set inherits = false, acl_id = id where id = @id", new { id });
        app.Get<AccessService>().InvalidateSecurables();
        return id;
    }

    private static object Identity(bool managerFirst = false, int expiryDays = 30) => new
    {
        apiTokenDefaultDays = 90, apiTokenMaxDays = 365, accessRequestsEnabled = true,
        accessRequestsManagerFirst = managerFirst, accessRequestExpiryDays = expiryDays,
    };

    private Task<bool> Notified(Guid user, string request, string kind = "access.request") => app.Db.Scalar<bool>(
        "select exists(select 1 from core.notifications where user_id = @user and kind = @kind and data->>'request' = @request)", new { user, request, kind });

    private Task<string?> Status(string request) => app.Db.Scalar<string>("select status from iam.access_requests where id = @request::uuid", new { request });

    [DbFact]
    public async Task RefusalsNameWhatToRequestAccessTo()
    {
        var adminId = await app.User("rq_admin", admin: true);
        await app.User("rq_plain");
        var plain = await app.Login("rq_plain");
        var ws = await Workspace(adminId, "فضای اعتبارات");

        // a right on an item: the answer names the securable it was refused on
        var (status, body) = await plain.Send(HttpMethod.Post, $"/api/securables/{ws}/inheritance", new { action = "break", copy = true });
        Assert.Equal(403, status);
        Assert.Equal(ws.ToString(), body!["extra"].Str("securableId"));
        var refusal = await Assert.ThrowsAsync<ApiException>(() => app.Get<AccessService>().Demand(app.Ctx(Guid.CreateVersion7(), "nobody"), ws, Perm.ViewItems));
        Assert.Equal(ws, (Guid)refusal.Extra!.GetType().GetProperty("securableId")!.GetValue(refusal.Extra)!);

        // a global right: the system root, where global levels are requested
        (status, body) = await plain.Send(HttpMethod.Get, "/api/access-requests?box=all");
        Assert.Equal(403, status);
        Assert.Equal(Root.ToString(), body!["extra"].Str("securableId"));

        // the request page opened with it says whether requests are taken and who confirms first
        var target = await plain.GetJson($"/api/access-requests/target/{ws}");
        Assert.True(target["enabled"]!.GetValue<bool>());
        Assert.Null(target["manager"]);
        Assert.Null(target["securable"]!["title"]);
    }

    [DbFact]
    public async Task TheRequestersManagerConfirmsFirstWhenThePolicySaysSo()
    {
        var adminId = await app.User("ms_admin", admin: true, displayName: "مدیر سامانه");
        var ownerId = await app.User("ms_owner", displayName: "مالک فضا");
        var bossId = await app.User("ms_boss", displayName: "رئیس اداره");
        var reqId = await app.User("ms_req", displayName: "کارشناس");
        await app.User("ms_other");
        await app.Db.Exec("update iam.users set manager_id = @bossId where id = @reqId", new { bossId, reqId });
        var ws = await Workspace(adminId, "فضای خزانه");
        var securables = app.Get<Securables>();
        var access = app.Get<AccessService>();
        await securables.AddAssignment(app.Ctx(adminId, "ms_admin", true), ws, new AssignmentInput("user", ownerId, BuiltinLevels.FullControl.Id));
        var admin = await app.Login("ms_admin");
        var owner = await app.Login("ms_owner");
        var boss = await app.Login("ms_boss");
        var requester = await app.Login("ms_req");
        await admin.PutJson("/api/admin/settings/identity", Identity(managerFirst: true));
        try
        {
            var target = await requester.GetJson($"/api/access-requests/target/{ws}");
            Assert.Equal("رئیس اداره", target["manager"].Str("name"));

            var id = (await requester.PostJson("/api/access-requests", new { securableId = ws, permissionLevelId = BuiltinLevels.ReadLevel.Id, reason = "گزارش ماهانه" })).Str("id");
            Assert.Equal("manager", await Status(id));
            // the manager is asked first, the item's managers not yet
            Assert.True(await Notified(bossId, id));
            Assert.False(await Notified(ownerId, id));
            Assert.DoesNotContain((await owner.GetJson("/api/access-requests?box=approvals")).AsArray(), r => r.Str("id") == id);
            var mine = (await boss.GetJson("/api/access-requests?box=approvals")).AsArray().Single(r => r.Str("id") == id);
            Assert.Equal("manager", mine.Str("step"));
            // nor does the manager read the title of an item they may not browse
            Assert.Null(mine!["securableTitle"]);
            Assert.DoesNotContain("فضای خزانه", await app.Db.Scalar<string>("select body from core.notifications where user_id = @bossId and data->>'request' = @id", new { bossId, id }));
            // a second request for the same is a duplicate while the first waits for the manager
            Assert.Equal(409, await requester.Status(HttpMethod.Post, "/api/access-requests", new { securableId = ws, permissionLevelId = BuiltinLevels.ReadLevel.Id, reason = "دوباره" }));

            // the item's manager waits for the requester's manager; nobody else confirms in their place
            var (status, body) = await owner.Send(HttpMethod.Post, $"/api/access-requests/{id}/approve", new { });
            Assert.Equal(409, status);
            Assert.Equal("awaiting_manager", body.Str("code"));
            Assert.Equal(403, await (await app.Login("ms_other")).Status(HttpMethod.Post, $"/api/access-requests/{id}/approve", new { }));
            Assert.Equal(403, await requester.Status(HttpMethod.Post, $"/api/access-requests/{id}/approve", new { }));

            // the manager confirms: the item's managers are asked now and decide as before
            var endorsed = await boss.PostJson($"/api/access-requests/{id}/approve", new { note = "لازم است" });
            Assert.Null(endorsed["assignmentId"]);
            Assert.Equal("pending", await Status(id));
            Assert.True(await Notified(ownerId, id));
            Assert.Contains((await owner.GetJson("/api/access-requests?box=approvals")).AsArray(), r => r.Str("id") == id && r.Str("step") == "owners");
            Assert.DoesNotContain((await boss.GetJson("/api/access-requests?box=approvals")).AsArray(), r => r.Str("id") == id);
            Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'access_request.endorsed' and details->>'request' = @id)", new { id }));
            await owner.PostJson($"/api/access-requests/{id}/approve", new { });
            access.InvalidatePrincipals();
            Assert.True(await access.Has(app.Ctx(reqId, "ms_req"), ws, Perm.ViewItems));
            var row = (await requester.GetJson("/api/access-requests?box=mine")).AsArray().Single(r => r.Str("id") == id);
            Assert.Equal("approved", row.Str("status"));
            Assert.Equal("رئیس اداره", row.Str("endorsedByName"));

            // the manager may also turn a request down
            var second = (await requester.PostJson("/api/access-requests", new { securableId = ws, permissionLevelId = BuiltinLevels.ContributeLevel.Id, reason = "ویرایش" })).Str("id");
            await boss.PostJson($"/api/access-requests/{second}/reject", new { note = "به آن نیاز ندارید" });
            Assert.Equal("rejected", await Status(second));
            Assert.True(await Notified(reqId, second, "access.request_decided"));
            Assert.False(await Notified(ownerId, second));

            // without a manager the request goes straight to the item's managers
            await app.Db.Exec("update iam.users set manager_id = null where id = @reqId", new { reqId });
            var third = (await requester.PostJson("/api/access-requests", new { securableId = ws, permissionLevelId = BuiltinLevels.ContributeLevel.Id, reason = "ویرایش گزارش" })).Str("id");
            Assert.Equal("pending", await Status(third));
            Assert.True(await Notified(ownerId, third));
        }
        finally
        {
            await admin.PutJson("/api/admin/settings/identity", Identity());
        }
    }

    [DbFact]
    public async Task RequestsNobodyDecidedExpire()
    {
        var adminId = await app.User("ex_admin", admin: true);
        var ownerId = await app.User("ex_owner");
        var reqId = await app.User("ex_req");
        var ws = await Workspace(adminId, "فضای حسابرسی");
        await app.Get<Securables>().AddAssignment(app.Ctx(adminId, "ex_admin", true), ws, new AssignmentInput("user", ownerId, BuiltinLevels.FullControl.Id));
        var admin = await app.Login("ex_admin");
        var owner = await app.Login("ex_owner");
        var requester = await app.Login("ex_req");
        Assert.Equal(422, await admin.Status(HttpMethod.Put, "/api/admin/settings/identity", Identity(expiryDays: -1)));
        await admin.PutJson("/api/admin/settings/identity", Identity(expiryDays: 7));
        try
        {
            async Task<string> Request(string reason, int daysAgo)
            {
                var id = (await requester.PostJson("/api/access-requests", new { securableId = ws, permissionLevelId = BuiltinLevels.ReadLevel.Id, reason })).Str("id");
                await app.Db.Exec("update iam.access_requests set created_at = now() - make_interval(days => @daysAgo) where id = @id::uuid", new { id, daysAgo });
                return id;
            }

            // a request older than the expiry is no longer offered nor decided: deciding it expires it
            var stale = await Request("بررسی پرونده", 8);
            var mine = (await requester.GetJson("/api/access-requests?box=mine")).AsArray().Single(r => r.Str("id") == stale);
            Assert.NotNull(mine!["expiresAt"]);
            Assert.DoesNotContain((await owner.GetJson("/api/access-requests?box=approvals")).AsArray(), r => r.Str("id") == stale);
            var (status, body) = await owner.Send(HttpMethod.Post, $"/api/access-requests/{stale}/approve", new { });
            Assert.Equal(409, status);
            Assert.Equal("expired", body.Str("code"));
            Assert.Equal("expired", await Status(stale));
            Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from iam.role_assignments where securable_id = @ws and principal_id = @reqId)", new { ws, reqId }));

            // the daily housekeeping expires the others, tells the requester and audits it; a fresh request stays
            var old = await Request("گزارش سالانه", 10);
            var fresh = (await requester.PostJson("/api/access-requests", new { securableId = ws, permissionLevelId = BuiltinLevels.ContributeLevel.Id, reason = "ویرایش" })).Str("id");
            using (var scope = app.Services.CreateScope())
                Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<AccessRequestService>().Expire(default));
            Assert.Equal("expired", await Status(old));
            Assert.Equal("pending", await Status(fresh));
            Assert.True(await Notified(reqId, old, "access.request_decided"));
            Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'access_request.expired' and details->>'request' = @old)", new { old }));
            // an expired request can be asked again
            Assert.Equal(200, await requester.Status(HttpMethod.Post, "/api/access-requests", new { securableId = ws, permissionLevelId = BuiltinLevels.ReadLevel.Id, reason = "دوباره لازم است" }));

            // 0 days: requests wait until someone decides
            await admin.PutJson("/api/admin/settings/identity", Identity(expiryDays: 0));
            await app.Db.Exec("update iam.access_requests set created_at = now() - interval '400 days' where id = @fresh::uuid", new { fresh });
            using (var scope = app.Services.CreateScope())
                Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<AccessRequestService>().Expire(default));
            Assert.Equal(200, await owner.Status(HttpMethod.Post, $"/api/access-requests/{fresh}/approve", new { }));
        }
        finally
        {
            await admin.PutJson("/api/admin/settings/identity", Identity());
        }
    }
}
