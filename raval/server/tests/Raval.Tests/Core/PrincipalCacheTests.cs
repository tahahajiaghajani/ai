using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// The principal cache keeps what a transaction read only once it commits (Db.AfterCommit), which can be long after the
/// read. An invalidation of the person in between (an administrator removed a membership) must win over that late
/// store: access decisions never run on the set from before the change ("Cached 60 s, InvalidatePrincipals on
/// membership changes", docs/spec/ACCESS.md). The same for the other access caches.
/// </summary>
public class PrincipalCacheTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>Securables.Rename invalidates inside the transaction that renames, before its commit: another request
    /// reading the securable in between sees (and caches) the old title, so the commit invalidates again.</summary>
    [DbFact]
    public async Task AnInvalidationInsideTheWritingTransactionCountsAgainAtItsCommit()
    {
        await app.CreateUser("pc_renamer", admin: true);
        var admin = await app.Login("pc_renamer");
        var ws = await FormsKit.Workspace(admin, "pcrename");
        var sid = await app.Database.Db.Scalar<Guid>("select securable_id from core.workspaces where id = @ws", new { ws });
        var db = app.Services.GetRequiredService<Db>();
        var access = app.Services.GetRequiredService<AccessService>();
        var securables = app.Services.GetRequiredService<Securables>();
        var before = (await access.Securable(sid))!.Title;
        await db.Tx(async (_, tx) =>
        {
            await securables.Rename(tx, sid, "نام تازه");
            // another request reads the securable meanwhile: the committed title, which its cache keeps
            Task<SecurableRow?> other;
            using (ExecutionContext.SuppressFlow()) other = Task.Run(() => access.Securable(sid));
            Assert.Equal(before, (await other)!.Title);
        });
        Assert.Equal("نام تازه", (await access.Securable(sid))!.Title);
    }

    private async Task<(HttpClient Admin, Guid UserId, Guid Group)> Member(string name)
    {
        await app.CreateUser(name + "_admin", admin: true);
        var userId = await app.CreateUser(name);
        var admin = await app.Login(name + "_admin");
        var group = Guid.Parse((await admin.PostJson("/api/admin/groups", new { name = "گروه " + name, kind = "local" }))["id"]!.GetValue<string>());
        (await admin.PostAsJsonAsync($"/api/admin/groups/{group}/members", new { userIds = new[] { userId } })).EnsureSuccessStatusCode();
        return (admin, userId, group);
    }

    [DbFact]
    public async Task AMembershipRemovedWhileATransactionHadReadThePrincipalsIsGoneAfterItCommits()
    {
        var (admin, userId, group) = await Member("pc_member");
        var db = app.Services.GetRequiredService<Db>();
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidatePrincipals(userId);

        await db.Tx(async (_, _) =>
        {
            // a transaction that reads the person's principal set (a case start, a task claim, a rule run): a cache miss,
            // read on the transaction's connection, kept after its commit
            Assert.Contains(group, (await access.Principals(userId)).Groups);
            // meanwhile an administrator removes the person from the group: committed, InvalidatePrincipals(userId) called
            (await admin.DeleteAsync($"/api/admin/groups/{group}/members/{userId}")).EnsureSuccessStatusCode();
            Assert.Equal(0L, await app.Database.Db.Scalar<long>("select count(*) from iam.group_members where group_id = @group and user_id = @userId", new { group, userId }));
        });

        // the removal committed and invalidated the set before this read
        Assert.DoesNotContain(group, (await access.Principals(userId)).Groups);
    }

    /// <summary>Control: the same read and removal outside a transaction (the read is cached at once, the removal's
    /// invalidation drops it) leave nothing stale.</summary>
    [DbFact]
    public async Task ControlTheSameSequenceOutsideATransactionLeavesNothingStale()
    {
        var (admin, userId, group) = await Member("pc_member2");
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidatePrincipals(userId);
        Assert.Contains(group, (await access.Principals(userId)).Groups);
        (await admin.DeleteAsync($"/api/admin/groups/{group}/members/{userId}")).EnsureSuccessStatusCode();
        Assert.DoesNotContain(group, (await access.Principals(userId)).Groups);
    }

    /// <summary>A store that comes after an invalidation of another person keeps its value: invalidations are per person.</summary>
    [DbFact]
    public async Task AReadInsideATransactionIsCachedWhenNoInvalidationOfThePersonCameInBetween()
    {
        var (_, userId, group) = await Member("pc_member3");
        var other = await app.CreateUser("pc_other3");
        var db = app.Services.GetRequiredService<Db>();
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidatePrincipals(userId);
        PrincipalSet? read = null;
        await db.Tx(async (_, _) =>
        {
            read = await access.Principals(userId);
            access.InvalidatePrincipals(other);
        });
        Assert.Contains(group, read!.Groups);
        // the same instance: kept by the commit, served from the cache
        Assert.Same(read, await access.Principals(userId));
    }
}
