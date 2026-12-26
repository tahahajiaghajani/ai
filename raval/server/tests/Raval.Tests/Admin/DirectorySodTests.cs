using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Jobs;
using Raval.Core.Seed;
using Raval.Core.Settings;
using Raval.Modules.Identity;
using Raval.Modules.Identity.Directory;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The directory's scheduled sync is held to the separation-of-duties rules and never refused: a profile it changes (a
/// department a dynamic group reads) and a membership of a mapped group it adds are let through, each rule they break
/// audited «sod.violation_found» in the sync's own transaction, naming the change, and recorded as a finding that the
/// watch tells the security officers once. Its own fixture: the directory is switched on for the whole database.
/// </summary>
public class DirectorySodTests(AdminApp app) : IClassFixture<AdminApp>
{
    private Task<string?> Change(Guid user, string rule) => app.Db.Scalar<string?>("""
        select details->>'change' from core.audit_log where action = 'sod.violation_found' and object_id = @id and details->>'name' = @rule order by id desc limit 1
        """, new { id = user.ToString(), rule });

    [DbFact]
    public async Task TheSyncReportsWhatItBreaksAndIsNeverRefused()
    {
        await app.User("ds_admin", admin: true);
        var admin = await app.Login("ds_admin");
        var officerId = await app.User("ds_officer", levels: [BuiltinLevels.SecurityAdmin]);
        // entering and approving payments are kept apart, and so are entering and the treasury (a dynamic group by department)
        var enter = (await admin.PostJson("/api/admin/groups", new { name = "ثبت پرداخت (دامنه)" })).Str("id");
        var approve = (await admin.PostJson("/api/admin/groups", new { name = "تأیید پرداخت (دامنه)" })).Str("id");
        const string apart = "ثبت و تأیید پرداخت (دامنه)", treasuryRule = "ثبت و خزانه (دامنه)";
        await admin.PostJson("/api/admin/sod/rules", new { name = apart, leftType = "group", leftId = enter, rightType = "group", rightId = approve, enforcement = "block" });
        var treasury = (await admin.PostJson("/api/admin/groups", new
        {
            name = "کارکنان خزانه (دامنه)", kind = "dynamic",
            rule = JsonNode.Parse("""{"field":"user.attributes.department","op":"eq","value":"خزانه"}"""),
        })).Str("id");
        await admin.PostJson("/api/admin/sod/rules", new { name = treasuryRule, leftType = "group", leftId = enter, rightType = "group", rightId = treasury, enforcement = "block" });

        const string approversDn = "CN=DS Payment Approvers,OU=Groups,DC=bank,DC=local";
        var clerk = app.Ldap.AddUser("ds.clerk", "DS Clerk", "Clerk-Pass-1", department: "صندوق");
        app.Ldap.AddGroup("DS Payment Approvers");
        await app.Get<SettingsService>().Set(new DirectorySettings
        {
            Enabled = true, Host = "dc1.bank.local", BindDn = app.Ldap.ServiceDn, BindPassword = app.Ldap.ServicePassword,
            BaseDn = "DC=bank,DC=local", Domain = "BANK",
            GroupMappings = [new DirectoryGroupMapping { DirectoryGroup = approversDn, GroupId = Guid.Parse(approve) }],
        }, null);
        var directory = app.Get<DirectoryService>();
        await directory.Sync("manual", null, default);
        var clerkId = await app.Db.Scalar<Guid>("select id from iam.users where username = 'ds.clerk'");
        Assert.Equal(200, await admin.Status(HttpMethod.Post, $"/api/admin/groups/{enter}/members", new { userIds = new[] { clerkId } }));

        // the directory moves the clerk to the treasury and makes them an approver: let through, both reported by the
        // change that made them
        app.Ldap.SetAttribute(clerk.Dn, "department", "خزانه");
        app.Ldap.AddGroup("DS Payment Approvers", "OU=Groups,DC=bank,DC=local", clerk.Dn);
        await directory.Sync("manual", null, default);
        Assert.Equal("خزانه", await app.Db.Scalar<string?>("select attributes->>'department' from iam.users where id = @clerkId", new { clerkId }));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from iam.group_members where group_id = @approve::uuid and user_id = @clerkId and source = 'ldap')",
            new { approve, clerkId }));
        Assert.Equal("directory.user_synced", await Change(clerkId, treasuryRule));
        Assert.Equal("directory.group_members_synced", await Change(clerkId, apart));
        Assert.Equal(2, await app.Db.Scalar<int>("select count(*)::int from iam.sod_findings where user_id = @clerkId and resolved_at is null and notified_at is null",
            new { clerkId }));
        Assert.False(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'sod.blocked' and object_id = @id)", new { id = clerkId.ToString() }));

        // the watch tells the security officers, without finding them again
        var notices = await app.Db.Scalar<int>("select count(*)::int from core.notifications where user_id = @officerId and kind = 'sod.violation'", new { officerId });
        var job = await app.Get<JobQueue>().Enqueue(Lanes.System, SodWatchJob.KindName, new { });
        Assert.Equal("done", (await app.WaitJob(job)).Status);
        Assert.Equal(notices + 1, await app.Db.Scalar<int>("select count(*)::int from core.notifications where user_id = @officerId and kind = 'sod.violation'", new { officerId }));
        Assert.Equal(2, await app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'sod.violation_found' and object_id = @id", new { id = clerkId.ToString() }));

        // a sync that changes nothing checks nothing and reports nothing again
        await directory.Sync("manual", null, default);
        Assert.Equal(2, await app.Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'sod.violation_found' and object_id = @id", new { id = clerkId.ToString() }));
    }
}
