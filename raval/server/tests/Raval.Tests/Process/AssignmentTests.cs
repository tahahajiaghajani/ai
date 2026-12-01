using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

public class AssignmentTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];

    private static string OneStep(object taskConfig, string id = "step") =>
        B.Doc($$"""{{B.Start()}}{{B.User(id, taskConfig)}}{{B.End()}}{{B.Flows("start", id, "end")}}""");

    private Task<object> Kartable(Guid user, string folder = "current") =>
        app.WithScope<object>(async sp => await sp.GetRequiredService<ProcessQueries>().Kartable(ProcessTestApp.Ctx(user), new KartableQuery(folder, null, null, null, null, null), default));

    private static long Total(object paged) => KartableTests.J(paged)["total"]!.GetValue<long>();

    [DbFact]
    public async Task GroupQueueClaimAndUnclaim()
    {
        var a = await app.CreateUser(Uniq("grp_a"));
        var b = await app.CreateUser(Uniq("grp_b"));
        var outsider = await app.CreateUser(Uniq("grp_x"));
        var g = await app.CreateGroup(Uniq("کارشناسان"), a, b);
        var p = await app.Deploy(OneStep(new { assignment = B.ToGroup(g) }));
        var r = await app.Start(p, outsider);
        var t = await app.OneTask(r.InstanceId);
        Assert.Null(t.AssigneeId);
        Assert.Equal(1, Total(await Kartable(a)));
        Assert.Equal(1, Total(await Kartable(b, "group")));
        Assert.Equal(0, Total(await Kartable(outsider)));
        await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Claim(ProcessTestApp.Ctx(outsider), t.Id, default)));
        await app.Engine(e => e.Claim(ProcessTestApp.Ctx(a), t.Id, default));
        var claimedByOther = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Claim(ProcessTestApp.Ctx(b), t.Id, default)));
        Assert.Equal("claimed", claimedByOther.Code);
        Assert.Equal(0, Total(await Kartable(b)));
        await app.Engine(e => e.Unclaim(ProcessTestApp.Ctx(a), t.Id, default));
        Assert.Equal(1, Total(await Kartable(b)));
        // completing a claimable task claims it on the way
        await app.Complete(b, t.Id);
        Assert.Equal(b, await app.Database.Db.Scalar<Guid>("select completed_by from bpm.tasks where id = @id", new { id = t.Id }));
    }

    [DbFact]
    public async Task RoleInTheInitiatorsBranch()
    {
        var branch = await app.CreateUnit("شعبهٔ ونک", kind: "branch");
        var dept = await app.CreateUnit("اعتبارات", branch, "department");
        var head = await app.CreateUser(Uniq("head"), orgUnitId: branch);
        var clerk = await app.CreateUser(Uniq("clerk"), orgUnitId: dept);
        var role = await app.CreateRole(Uniq("branch_head"), "رئیس شعبه");
        await app.GiveRole(head, role, branch);
        var p = await app.Deploy(OneStep(new { assignment = new { rule = "initiatorRole", roleId = role, unitKind = "branch" } }));
        var r = await app.Start(p, clerk);
        Assert.Equal(head, (await app.OneTask(r.InstanceId)).AssigneeId);
        // two holders: the task becomes claimable by the role in that branch
        var deputy = await app.CreateUser(Uniq("deputy"), orgUnitId: branch);
        await app.GiveRole(deputy, role, branch);
        var r2 = await app.Start(p, clerk);
        var t2 = await app.OneTask(r2.InstanceId);
        Assert.Null(t2.AssigneeId);
        Assert.Equal([$"{role}:{branch}"], t2.CandidateRoleKeys);
        Assert.Equal(1, Total(await Kartable(deputy)));
        Assert.Equal(0, Total(await Kartable(clerk)));
        // nobody holds it: incident, not a lost case
        var otherBranch = await app.CreateUnit("شعبهٔ دیگر", kind: "branch");
        var otherClerk = await app.CreateUser(Uniq("clerk2"), orgUnitId: otherBranch);
        var r3 = await app.Start(p, otherClerk);
        var incident = Assert.Single(await app.Incidents(r3.InstanceId));
        Assert.Contains("رئیس شعبه", incident.Error);
    }

    [DbFact]
    public async Task ManagersAndManagerChain()
    {
        var unit = await app.CreateUnit("واحد");
        var m2 = await app.CreateUser(Uniq("m2"), orgUnitId: unit);
        var m1 = await app.CreateUser(Uniq("m1"), orgUnitId: unit, managerId: m2);
        var emp = await app.CreateUser(Uniq("emp"), orgUnitId: unit, managerId: m1);
        var direct = await app.Deploy(OneStep(new { assignment = new { rule = "initiatorManager" } }));
        Assert.Equal(m1, (await app.OneTask((await app.Start(direct, emp)).InstanceId)).AssigneeId);
        var chain = await app.Deploy(OneStep(new { assignment = new { rule = "managerChain", levels = 2 } }));
        Assert.Equal(m2, (await app.OneTask((await app.Start(chain, emp)).InstanceId)).AssigneeId);
        // without a manager on the user, the unit's manager
        var unitHead = await app.CreateUser(Uniq("unithead"));
        var unit2 = await app.CreateUnit("واحد ۲", manager: unitHead);
        var loner = await app.CreateUser(Uniq("loner"), orgUnitId: unit2);
        Assert.Equal(unitHead, (await app.OneTask((await app.Start(direct, loner)).InstanceId)).AssigneeId);
    }

    [DbFact]
    public async Task RoundRobinLeastLoadedSameAsAndExpression()
    {
        var a = await app.CreateUser(Uniq("rr_a"));
        var b = await app.CreateUser(Uniq("rr_b"));
        var g = await app.CreateGroup(Uniq("rr"), a, b);
        var starter = await app.CreateUser(Uniq("rr_s"));
        var rr = await app.Deploy(OneStep(new { assignment = new { rule = "roundRobin", principals = new[] { new { type = "group", id = g } } } }));
        var who = new List<Guid>();
        for (var i = 0; i < 4; i++) who.Add((await app.OneTask((await app.Start(rr, starter)).InstanceId)).AssigneeId!.Value);
        Assert.Equal(2, who.Distinct().Count());
        Assert.NotEqual(who[0], who[1]);
        Assert.Equal(who[0], who[2]);

        // a has more open tasks now? make b busier, then least-loaded picks a
        var busy = await app.Deploy(OneStep(new { assignment = B.ToUser(b) }));
        for (var i = 0; i < 3; i++) await app.Start(busy, starter);
        var ll = await app.Deploy(OneStep(new { assignment = new { rule = "leastLoaded", principals = new[] { new { type = "group", id = g } } } }));
        Assert.Equal(a, (await app.OneTask((await app.Start(ll, starter)).InstanceId)).AssigneeId);

        // same as step X, and an expression returning a username
        var c = await app.CreateUser(Uniq("expr_c"));
        var username = await app.Database.Db.Scalar<string>("select username::text from iam.users where id = @c", new { c });
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.User("first", new { assignment = new { rule = "expression", expression = "chosen" } })}}
            {{B.User("second", new { assignment = new { rule = "sameAs", nodeId = "first" } })}}{{B.End()}}
            {{B.Flows("start", "first", "second", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, starter, new { chosen = username });
        var first = await app.OneTask(r.InstanceId, "first");
        Assert.Equal(c, first.AssigneeId);
        await app.Complete(c, first.Id);
        Assert.Equal(c, (await app.OneTask(r.InstanceId, "second")).AssigneeId);
    }

    [DbFact]
    public async Task DelegationIsHonouredAndRecordedOnBehalf()
    {
        var owner = await app.CreateUser(Uniq("owner"));
        var deputy = await app.CreateUser(Uniq("deputy"));
        var starter = await app.CreateUser(Uniq("starter"));
        await app.Delegate(owner, deputy);
        var p = await app.Deploy(OneStep(new { assignment = B.ToUser(owner) }));
        var r = await app.Start(p, starter);
        var t = await app.OneTask(r.InstanceId);
        Assert.Equal(deputy, t.AssigneeId);
        Assert.Equal(owner, t.DelegatedFrom);
        await app.Complete(deputy, t.Id);
        var done = await app.Database.Db.One<(Guid By, Guid? Behalf)>("select completed_by, on_behalf_of from bpm.tasks where id = @id", new { id = t.Id });
        Assert.Equal(deputy, done.By);
        Assert.Equal(owner, done.Behalf);

        // candidate work of a delegator: the deputy sees and completes it on behalf
        var g = await app.CreateGroup(Uniq("audit"), owner);
        var q = await app.Deploy(OneStep(new { assignment = B.ToGroup(g) }));
        var r2 = await app.Start(q, starter);
        var t2 = await app.OneTask(r2.InstanceId);
        Assert.Equal(1, Total(await Kartable(deputy)));
        await app.Complete(deputy, t2.Id);
        Assert.Equal(owner, await app.Database.Db.Scalar<Guid?>("select on_behalf_of from bpm.tasks where id = @id", new { id = t2.Id }));
        Assert.True(await app.Database.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'process.task_completed' and object_id = @id and details->>'onBehalfOf' = @owner)
            """, new { id = t2.Id.ToString(), owner = owner.ToString() }));
    }

    [DbFact]
    public async Task MakerCheckerBlocksTheInitiatorAndExclusivePerformers()
    {
        var unit = await app.CreateUnit("واحد چهار چشم");
        var manager = await app.CreateUser(Uniq("mc_mgr"), orgUnitId: unit);
        var maker = await app.CreateUser(Uniq("mc_maker"), orgUnitId: unit, managerId: manager);
        var checker = await app.CreateUser(Uniq("mc_checker"));
        var preparer = await app.CreateUser(Uniq("mc_prep"));
        var g = await app.CreateGroup(Uniq("mc"), maker, checker);
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("prepare", new { assignment = B.ToUsers(preparer, checker), exclusive = true })}}
            {{B.User("approve", new { assignment = B.ToGroup(g), approval = true })}}
            {{B.End()}}{{B.Flows("start", "prepare", "approve", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, maker);
        var prep = await app.OneTask(r.InstanceId, "prepare");
        await app.Complete(checker, prep.Id); // checker prepared it: an exclusive step
        var approve = await app.OneTask(r.InstanceId, "approve");
        var e1 = await Assert.ThrowsAsync<ApiException>(() => app.Complete(maker, approve.Id, "approve"));
        Assert.Equal("maker_checker", e1.Code);
        var e2 = await Assert.ThrowsAsync<ApiException>(() => app.Complete(checker, approve.Id, "approve"));
        Assert.Equal("maker_checker", e2.Code);
        // excluded people do not even see it in their queue
        Assert.Equal(0, Total(await Kartable(maker)));
        Assert.Contains(maker, approve.ExcludedUsers);

        // an approval given to the initiator moves to the initiator's manager
        var self = await app.Deploy(OneStep(new { assignment = new { rule = "initiator" }, approval = true }));
        var r2 = await app.Start(self, maker);
        var t2 = await app.OneTask(r2.InstanceId);
        Assert.Equal(manager, t2.AssigneeId);
        Assert.Contains("چهار چشم", t2.Config!["note"]!.GetValue<string>());
        // reject requires a comment
        var noComment = await Assert.ThrowsAsync<ApiException>(() => app.Complete(manager, t2.Id, "reject"));
        Assert.Equal("validation", noComment.Code);
        await app.Complete(manager, t2.Id, "reject", comment: "مدارک ناقص است");
        Assert.Equal("reject", (await app.Instance(r2.InstanceId)).Variables["outcome"]!.GetValue<string>());
    }

    [DbFact]
    public async Task MakerCheckerExcludedPeopleCannotRouteOrHandleTheApproval()
    {
        var unit = await app.CreateUnit("واحد چهار چشم ۲");
        var manager = await app.CreateUser(Uniq("mcr_mgr"), orgUnitId: unit);
        var maker = await app.CreateUser(Uniq("mcr_maker"), orgUnitId: unit, managerId: manager);
        var checker = await app.CreateUser(Uniq("mcr_checker"));
        var friend = await app.CreateUser(Uniq("mcr_friend"));
        var g = await app.CreateGroup(Uniq("mcr"), maker, checker);
        var p = await app.Deploy(OneStep(new { assignment = B.ToGroup(g), approval = true }, "approve"));
        var r = await app.Start(p, maker);
        var t = await app.OneTask(r.InstanceId, "approve");
        var maker_ = ProcessTestApp.Ctx(maker);

        async Task Blocked(Func<ProcessEngine, Task> action)
        {
            var e = await Assert.ThrowsAsync<ApiException>(() => app.Engine(action));
            Assert.Equal("maker_checker", e.Code);
        }
        // the initiator is a candidate through the group but may not pick the checker of her own case, nor handle the step
        await Blocked(e => e.Forward(maker_, t.Id, new ForwardInput(friend, "user", null), default));
        await Blocked(e => e.Forward(maker_, t.Id, new ForwardInput(g, "group", null), default));
        await Blocked(e => e.DelegateTask(maker_, t.Id, new ForwardInput(friend, "user", null), default));
        await Blocked(e => e.Cc(maker_, t.Id, new CcInput([friend], null), default));
        await Blocked(e => e.Return(maker_, t.Id, new ReturnInput("initiator", "خودم اصلاح می‌کنم"), default));
        await Blocked(e => e.RequestInfo(maker_, t.Id, new InfoInput(checker.ToString(), "?"), default));
        await Blocked(e => e.SaveDraft(maker_, t.Id, new JsonObject { ["x"] = 1 }, default));
        await Blocked(e => e.Claim(maker_, t.Id, default));
        var untouched = await app.OneTask(r.InstanceId, "approve");
        Assert.Null(untouched.AssigneeId);
        Assert.Equal(t.CandidateGroups, untouched.CandidateGroups);
        // the task page offers her nothing but comments and files
        var detail = KartableTests.J(await app.WithScope<object>(async sp => await sp.GetRequiredService<ProcessQueries>().TaskDetail(maker_, t.Id, default)));
        Assert.False(detail["canAct"]!.GetValue<bool>());
        Assert.NotNull(detail["makerChecker"]);
        foreach (var a in new[] { "complete", "claim", "forward", "cc", "delegate", "returnPrevious", "returnInitiator", "requestInfo", "saveDraft" })
            Assert.False(detail["actions"]![a]!.GetValue<bool>(), a);
        Assert.True(detail["actions"]!["comment"]!.GetValue<bool>());
        // the checker still can
        await app.Engine(e => e.Forward(ProcessTestApp.Ctx(checker), t.Id, new ForwardInput(friend, "user", null), default));
        await app.Complete(friend, t.Id, "approve");

        // as her manager's substitute, the initiator does not get his approval of her own case either
        await app.Delegate(manager, maker);
        var mine = await app.Deploy(OneStep(new { assignment = new { rule = "initiatorManager" }, approval = true }, "approve"));
        var r2 = await app.Start(mine, maker);
        var t2 = await app.OneTask(r2.InstanceId, "approve");
        Assert.Equal(manager, t2.AssigneeId); // not delegated to an excluded person
        await Blocked(e => e.Forward(maker_, t2.Id, new ForwardInput(friend, "user", null), default));
        await Blocked(e => e.Return(maker_, t2.Id, new ReturnInput("initiator", "x"), default));
        var e2 = await Assert.ThrowsAsync<ApiException>(() => app.Complete(maker, t2.Id, "approve"));
        Assert.Equal("maker_checker", e2.Code);
        Assert.Equal(manager, (await app.OneTask(r2.InstanceId, "approve")).AssigneeId);
        Assert.Equal(0, Total(await Kartable(maker))); // not listed for her as his substitute
        Assert.Equal(1, Total(await Kartable(manager)));
    }
}
