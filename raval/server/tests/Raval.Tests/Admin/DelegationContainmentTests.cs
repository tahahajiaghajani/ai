using Raval.Core.Access;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// An administrator who manages users records delegations for other people, but none that brings someone else's tasks
/// and approvals to themselves — directly, or through the delegate's own delegations as far as the engine follows them.
/// The delegator makes such a delegation; only a system administrator, who holds every right already, is exempt (not
/// with separation of duties). Refused attempts are audited.
/// </summary>
public class DelegationContainmentTests(AdminApp app) : IClassFixture<AdminApp>
{
    private static readonly DateTime Until = DateTime.UtcNow.AddDays(10);

    private static async Task<int> Delegate(HttpClient c, Guid from, Guid to) =>
        (await c.Send(HttpMethod.Post, "/api/admin/delegations", new { fromUserId = from, toUserId = to, validTo = Until, scope = new { all = true }, reason = "مرخصی" })).Status;

    private static async Task<int> Mine(HttpClient c, Guid to) =>
        await c.Status(HttpMethod.Post, "/api/me/delegations", new { toUserId = to, validTo = Until });

    private Task<long> Live(Guid from, Guid to) =>
        app.Db.Scalar<long>("select count(*) from iam.delegations where from_user = @from and to_user = @to and revoked_at is null", new { from, to });

    [DbFact]
    public async Task AnAdministratorDoesNotMakeThemselvesSomeonesDelegate()
    {
        var hrId = await app.User("dl_hr", levels: [BuiltinLevels.SecurityAdmin]);
        var hr = await app.Login("dl_hr");
        var bossId = await app.User("dl_boss", displayName: "رئیس اعتبارات");
        var deputyId = await app.User("dl_deputy");

        // the reported way: a person's tasks and approvals to oneself
        Assert.Equal(403, await Delegate(hr, bossId, hrId));
        Assert.Equal(0, await Live(bossId, hrId));
        Assert.True(await app.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'delegation.refused' and actor_id = @hrId
                          and details->>'reason' = 'delegate_is_actor' and details->>'from' = @boss)
            """, new { hrId, boss = bossId.ToString() }));
        // to someone else, as before
        Assert.Equal(200, await Delegate(hr, bossId, deputyId));

        // the delegator decides: a person may name the administrator themselves
        var otherId = await app.User("dl_other");
        Assert.Equal(200, await Mine(await app.Login("dl_other"), hrId));
        // … which does not let the administrator route anyone else's work through that person (the engine follows a
        // delegate's own delegations up to three hops)
        var cfoId = await app.User("dl_cfo");
        Assert.Equal(403, await Delegate(hr, cfoId, otherId));
        var relayId = await app.User("dl_relay");
        Assert.Equal(200, await Mine(await app.Login("dl_relay"), otherId));           // relay → other → hr
        Assert.Equal(403, await Delegate(hr, cfoId, relayId));                          // cfo → relay → other → hr: three hops
        var farId = await app.User("dl_far");
        Assert.Equal(200, await Mine(await app.Login("dl_far"), relayId));             // far → relay → other → hr
        Assert.Equal(200, await Delegate(hr, cfoId, farId));                            // cfo → far → relay → other: hr is a fourth hop
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'delegation.refused' and details->>'reason' = 'chain_reaches_actor')"));

        // a revoked link no longer leads to the administrator
        var link = await app.Db.Scalar<Guid>("select id from iam.delegations where from_user = @otherId and to_user = @hrId", new { otherId, hrId });
        Assert.Equal(200, await (await app.Login("dl_other")).Status(HttpMethod.Delete, $"/api/me/delegations/{link}"));
        var treasurerId = await app.User("dl_treasurer");
        Assert.Equal(200, await Delegate(hr, treasurerId, otherId));
        Assert.Equal(0, await app.Db.Scalar<long>("select count(*) from iam.delegations where to_user = @hrId and revoked_at is null and created_by = @hrId", new { hrId }));
    }

    [DbFact]
    public async Task OnlyASystemAdministratorWhoHoldsEverythingIsExempt()
    {
        var sysId = await app.User("dx_sys", admin: true);
        var sys = await app.Login("dx_sys");
        var clerkId = await app.User("dx_clerk", displayName: "کارمند شعبه");

        // a system administrator could already do the work: allowed, audited as their own, the delegator told
        Assert.Equal(200, await Delegate(sys, clerkId, sysId));
        Assert.True(await app.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'delegation.created' and actor_id = @sysId and (details->>'toActor')::boolean)
            """, new { sysId }));
        Assert.True(await app.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @clerkId and kind = 'delegation.created')", new { clerkId }));

        // with separation of duties business data is kept from them: no delegation brings it either
        var settings = app.Get<SettingsService>();
        await settings.Update<SecuritySettings>(s => s.SeparationOfDuties = true, null);
        try
        {
            var tellerId = await app.User("dx_teller");
            Assert.Equal(403, await Delegate(sys, tellerId, sysId));
            Assert.Equal(0, await Live(tellerId, sysId));
        }
        finally { await settings.Update<SecuritySettings>(s => s.SeparationOfDuties = false, null); }

        // the system administrator level (every global right, no business rights) is no exemption
        var opsId = await app.User("dx_ops", levels: [BuiltinLevels.SystemAdmin]);
        var ops = await app.Login("dx_ops");
        var analystId = await app.User("dx_analyst");
        Assert.Equal(403, await Delegate(ops, analystId, opsId));
        Assert.Equal(200, await Delegate(ops, analystId, clerkId));
        Assert.Equal(clerkId.ToString(), Assert.Single((await sys.GetJson($"/api/admin/delegations?userId={analystId}&active=true")).AsArray())!.Str("toUser"));
    }
}
