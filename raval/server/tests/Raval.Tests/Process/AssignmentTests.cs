using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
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

    private async Task SetCode(Guid unit, string code) => await app.Database.Db.Exec("update iam.org_units set code = @code where id = @unit", new { unit, code });

    private async Task<Guid> Skill(string name)
    {
        var id = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.skills (id, code, name) values (@id, @code, @name)", new { id, code = Uniq("sk"), name });
        return id;
    }

    private async Task HasSkill(Guid user, Guid skill, int level) =>
        await app.Database.Db.Exec("insert into iam.user_skills (user_id, skill_id, level) values (@user, @skill, @level)", new { user, skill, level = (short)level });

    private async Task Profile(Guid user, int? capacity = null, short[]? days = null, string? start = null, string? end = null) =>
        await app.Database.Db.Exec("""
            insert into iam.work_profiles (user_id, capacity, work_days, work_start, work_end) values (@user, @capacity, @days, @start, @end)
            on conflict (user_id) do update set capacity = excluded.capacity, work_days = excluded.work_days, work_start = excluded.work_start, work_end = excluded.work_end
            """, new { user, capacity, days, start, end });

    [DbFact]
    public async Task RoleInAUnitFromAVariableAFixedUnitOrWithItsSubUnits()
    {
        var region = await app.CreateUnit("منطقهٔ شمال", kind: "region");
        var branch = await app.CreateUnit("شعبهٔ تجریش", region, "branch");
        var code = Uniq("B");
        await SetCode(branch, code);
        var dept = await app.CreateUnit("اعتبارات تجریش", branch, "department");
        var head = await app.CreateUser(Uniq("tj_head"), orgUnitId: branch);
        var expert = await app.CreateUser(Uniq("tj_exp"), orgUnitId: dept);
        var starter = await app.CreateUser(Uniq("tj_start")); // a head-office clerk in no unit
        var chief = await app.CreateRole(Uniq("chief"), "رئیس شعبه");
        var analyst = await app.CreateRole(Uniq("analyst"), "تحلیلگر اعتبار");
        await app.GiveRole(head, chief, branch);
        await app.GiveRole(expert, analyst, dept);

        // the branch chosen on the form (its code) routes to its head, wherever the initiator works
        var byCode = await app.Deploy(OneStep(new { assignment = new { rule = "roleInUnit", roleId = chief, unitFrom = "variable", unitVariable = "branch.code" } }));
        Assert.Equal(head, (await app.OneTask((await app.Start(byCode, starter, new { branch = new { code } })).InstanceId)).AssigneeId);
        // a department chosen on the form (its id): the nearest branch at or above it
        var nearest = await app.Deploy(OneStep(new { assignment = new { rule = "roleInUnit", roleId = chief, unitFrom = "variable", unitVariable = "unit", unitKind = "branch" } }));
        Assert.Equal(head, (await app.OneTask((await app.Start(nearest, starter, new { unit = dept.ToString() })).InstanceId)).AssigneeId);
        // an expression naming the unit by its name
        var byName = await app.Deploy(OneStep(new { assignment = new { rule = "roleInUnit", roleId = chief, unitFrom = "expression", unitExpression = "'شعبهٔ ' + city" } }));
        Assert.Equal(head, (await app.OneTask((await app.Start(byName, starter, new { city = "تجریش" })).InstanceId)).AssigneeId);

        // the analyst sits in a department of the branch: found with sub-units, not without (an incident naming the role)
        var withSub = await app.Deploy(OneStep(new { assignment = new { rule = "roleInUnit", roleId = analyst, unitFrom = "fixed", unitId = branch, includeSubUnits = true } }));
        Assert.Equal(expert, (await app.OneTask((await app.Start(withSub, starter)).InstanceId)).AssigneeId);
        var without = await app.Deploy(OneStep(new { assignment = new { rule = "roleInUnit", roleId = analyst, unitFrom = "fixed", unitId = branch } }));
        var none = await app.Start(without, starter);
        Assert.Contains("تحلیلگر اعتبار", Assert.Single(await app.Incidents(none.InstanceId)).Error);

        // two analysts in two departments: a queue of the role in both, seen by each holder and nobody else
        var dept2 = await app.CreateUnit("ارزی تجریش", branch, "department");
        var expert2 = await app.CreateUser(Uniq("tj_exp2"), orgUnitId: dept2);
        await app.GiveRole(expert2, analyst, dept2);
        var queue = await app.OneTask((await app.Start(withSub, starter)).InstanceId);
        Assert.Null(queue.AssigneeId);
        Assert.Equal(new[] { $"{analyst}:{dept}", $"{analyst}:{dept2}" }.Order(), queue.CandidateRoleKeys.Order());
        Assert.Equal(1, Total(await Kartable(expert2)));
        var teller = await app.CreateUser(Uniq("tj_teller"), orgUnitId: dept2);
        Assert.Equal(0, Total(await Kartable(teller)));
        // pick = leastLoaded: the one with less work gets it (expert already has the earlier one)
        var least = await app.Deploy(OneStep(new { assignment = new { rule = "roleInUnit", roleId = analyst, unitFrom = "fixed", unitId = branch, includeSubUnits = true, pick = "leastLoaded" } }));
        Assert.Equal(expert2, (await app.OneTask((await app.Start(least, starter)).InstanceId)).AssigneeId);

        // a unit the form names that does not exist: an incident that says which
        var missing = await app.Start(byCode, starter, new { branch = new { code = "NOPE-1" } });
        Assert.Contains("NOPE-1", Assert.Single(await app.Incidents(missing.InstanceId)).Error);
    }

    [DbFact]
    public async Task UnitManagerOfTheInitiatorsBranchOrAUnitChosenOnTheForm()
    {
        var branchHead = await app.CreateUser(Uniq("um_head"));
        var branch = await app.CreateUnit("شعبهٔ ونک ۲", kind: "branch", manager: branchHead);
        var dept = await app.CreateUnit("خدمات ونک", branch, "department");
        var clerk = await app.CreateUser(Uniq("um_clerk"), orgUnitId: dept);
        var starter = await app.CreateUser(Uniq("um_starter"));

        var branchOfInitiator = await app.Deploy(OneStep(new { assignment = new { rule = "unitManager", unitFrom = "initiator", unitKind = "branch" } }));
        Assert.Equal(branchHead, (await app.OneTask((await app.Start(branchOfInitiator, clerk)).InstanceId)).AssigneeId);
        // the initiator's own unit has no manager: an incident naming the unit (no silent climb to someone else)
        var own = await app.Deploy(OneStep(new { assignment = new { rule = "unitManager", unitFrom = "initiator" } }));
        Assert.Contains("خدمات ونک", Assert.Single(await app.Incidents((await app.Start(own, clerk)).InstanceId)).Error);
        // a unit chosen on the form (a picker's object), and the older fixed {unitId}
        var chosen = await app.Deploy(OneStep(new { assignment = new { rule = "unitManager", unitFrom = "variable", unitVariable = "target" } }));
        Assert.Equal(branchHead, (await app.OneTask((await app.Start(chosen, starter, new { target = new { type = "org_unit", id = branch } })).InstanceId)).AssigneeId);
        var older = await app.Deploy(OneStep(new { assignment = new { rule = "unitManager", unitId = branch } }));
        Assert.Equal(branchHead, (await app.OneTask((await app.Start(older, starter)).InstanceId)).AssigneeId);
    }

    /// <summary>A unit without a unit above it (the root has none either, and is shared by every test).</summary>
    private async Task<Guid> TopUnit(string name, Guid manager)
    {
        var id = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.org_units (id, parent_id, name, kind, manager_id, path) values (@id, null, @name, 'department', @manager, @path)",
            new { id, name, manager, path = new[] { id } });
        return id;
    }

    private static object Person(Guid id) => new { type = "user", id };
    private static object Unit(Guid id) => new { type = "org_unit", id };

    [DbFact]
    public async Task AUnitHeadWhoIsThePersonTheStepIsAboutPassesItToTheHeadAbove()
    {
        var deputy = await app.CreateUser(Uniq("ss_deputy"));
        var division = await app.CreateUnit("معاونت منابع انسانی", manager: deputy);
        var head = await app.CreateUser(Uniq("ss_head"), displayName: "سارا نوری");
        var training = await app.CreateUnit("آموزش و توسعه", division, manager: head);
        await app.Database.Db.Exec("update iam.users set org_unit_id = @training where id = @head", new { training, head });
        var clerk = await app.CreateUser(Uniq("ss_clerk"), orgUnitId: training);
        var expert = await app.CreateUser(Uniq("ss_expert"));
        var rule = new { rule = "unitManager", unitFrom = "variable", unitVariable = "unit", skipSubject = true, subjectVariable = "employee" };
        var p = await app.Deploy(OneStep(new { assignment = rule }));

        // the clearance of the unit's head: not to herself but to the head of the unit above, with a note saying why
        var own = await app.OneTask((await app.Start(p, expert, new { employee = Person(head), unit = Unit(training) })).InstanceId);
        Assert.Equal(deputy, own.AssigneeId);
        Assert.Equal(AssignmentResolver.AboveSubjectNote, own.Config!["note"]!.GetValue<string>());
        // anyone else of the unit: to its head, as before
        var other = await app.OneTask((await app.Start(p, expert, new { employee = Person(clerk), unit = Unit(training) })).InstanceId);
        Assert.Equal(head, other.AssigneeId);
        Assert.Null(other.Config!["note"]);
        // the person named by username or id, as a variable may hold them
        var username = await app.Database.Db.Scalar<string>("select username::text from iam.users where id = @head", new { head });
        Assert.Equal(deputy, (await app.OneTask((await app.Start(p, expert, new { employee = username, unit = Unit(training) })).InstanceId)).AssigneeId);
        Assert.Equal(deputy, (await app.OneTask((await app.Start(p, expert, new { employee = head.ToString(), unit = Unit(training) })).InstanceId)).AssigneeId);

        // the option off: the head gets her own clearance (what the option is for)
        var off = await app.Deploy(OneStep(new { assignment = new { rule = "unitManager", unitFrom = "variable", unitVariable = "unit" } }));
        Assert.Equal(head, (await app.OneTask((await app.Start(off, expert, new { employee = Person(head), unit = Unit(training) })).InstanceId)).AssigneeId);
        // an empty person variable names nobody: the unit's head, as the rule finds them
        Assert.Equal(head, (await app.OneTask((await app.Start(p, expert, new { unit = Unit(training) })).InstanceId)).AssigneeId);
        Assert.Equal(head, (await app.OneTask((await app.Start(p, expert, new { employee = "", unit = Unit(training) })).InstanceId)).AssigneeId);

        // the same person heading the unit above too: climbing on to the next head who is someone else, past a unit without a head
        var board = await app.CreateUser(Uniq("ss_board"));
        var top = await app.CreateUnit("هیئت مدیره", manager: board);
        var empty = await app.CreateUnit("واحد بی‌رئیس", top);
        var middle = await app.CreateUnit("معاونت", empty, manager: head);
        var team = await app.CreateUnit("گروه", middle, manager: head);
        Assert.Equal(board, (await app.OneTask((await app.Start(p, expert, new { employee = Person(head), unit = Unit(team) })).InstanceId)).AssigneeId);

        // nobody above (a unit with no unit above it): an assignment incident naming the unit and the person
        var alone = await TopUnit("واحد مستقل", head);
        var none = await app.Start(p, expert, new { employee = Person(head), unit = Unit(alone) });
        var incident = Assert.Single(await app.Incidents(none.InstanceId));
        Assert.Contains("واحد مستقل", incident.Error);
        Assert.Contains("سارا نوری", incident.Error);
        Assert.Empty(await app.OpenTasks(none.InstanceId));
    }

    [DbFact]
    public async Task TheUnitHeadOfTheInitiatorsOwnUnitSkipsTheInitiatorWithoutAVariable()
    {
        var boss = await app.CreateUser(Uniq("si_boss"));
        var branch = await app.CreateUnit("شعبهٔ مرکزی", manager: boss);
        var head = await app.CreateUser(Uniq("si_head"));
        var dept = await app.CreateUnit("اعتبارات مرکزی", branch, manager: head);
        await app.Database.Db.Exec("update iam.users set org_unit_id = @dept where id = @head", new { dept, head });
        var clerk = await app.CreateUser(Uniq("si_clerk"), orgUnitId: dept);
        // no person variable: the step is about the initiator
        var p = await app.Deploy(OneStep(new { assignment = new { rule = "unitManager", unitFrom = "initiator", skipSubject = true } }));
        Assert.Equal(boss, (await app.OneTask((await app.Start(p, head)).InstanceId)).AssigneeId);
        Assert.Equal(head, (await app.OneTask((await app.Start(p, clerk)).InstanceId)).AssigneeId);
    }

    [DbFact]
    public async Task ManagerRulesOfPeopleSkipThePersonTheStepIsAbout()
    {
        var director = await app.CreateUser(Uniq("sp_director"));
        var unit = await app.CreateUnit("ادارهٔ حقوق", manager: director);
        var boss = await app.CreateUser(Uniq("sp_boss"), orgUnitId: unit, displayName: "رئیس حقوق");
        var staff = await app.CreateUser(Uniq("sp_staff"), orgUnitId: unit, managerId: boss);
        var expert = await app.CreateUser(Uniq("sp_expert"), orgUnitId: unit, managerId: boss);
        var data = new { employee = Person(boss) };

        // the initiator's manager is the employee the case is about: the manager above them
        var initiatorManager = await app.Deploy(OneStep(new { assignment = new { rule = "initiatorManager", skipSubject = true, subjectVariable = "employee" } }));
        var up = await app.OneTask((await app.Start(initiatorManager, expert, data)).InstanceId);
        Assert.Equal(director, up.AssigneeId);
        Assert.Equal(AssignmentResolver.AboveSubjectNote, up.Config!["note"]!.GetValue<string>());
        Assert.Equal(boss, (await app.OneTask((await app.Start(initiatorManager, expert, new { employee = Person(staff) })).InstanceId)).AssigneeId);
        // the option off, and an empty variable: the initiator's manager as before
        var off = await app.Deploy(OneStep(new { assignment = new { rule = "initiatorManager" } }));
        Assert.Equal(boss, (await app.OneTask((await app.Start(off, expert, data)).InstanceId)).AssigneeId);
        Assert.Equal(boss, (await app.OneTask((await app.Start(initiatorManager, expert)).InstanceId)).AssigneeId);

        // the manager of a person a variable names
        var personManager = await app.Deploy(OneStep(new { assignment = new { rule = "personManager", variable = "applicant" } }));
        Assert.Equal(boss, (await app.OneTask((await app.Start(personManager, director, new { applicant = Person(staff) })).InstanceId)).AssigneeId);
        Assert.Equal(director, (await app.OneTask((await app.Start(personManager, expert, new { applicant = Person(boss) })).InstanceId)).AssigneeId);
        // … that is the person the step is about (the case's initiator): the manager above
        var aboutInitiator = await app.Deploy(OneStep(new { assignment = new { rule = "personManager", variable = "applicant", skipSubject = true } }));
        Assert.Equal(director, (await app.OneTask((await app.Start(aboutInitiator, boss, new { applicant = Person(staff) })).InstanceId)).AssigneeId);
        Assert.Equal(boss, (await app.OneTask((await app.Start(aboutInitiator, expert, new { applicant = Person(staff) })).InstanceId)).AssigneeId);
        // a variable naming nobody, or a person without a manager: an incident that says which
        var nobody = await app.Start(personManager, expert);
        Assert.Contains("applicant", Assert.Single(await app.Incidents(nobody.InstanceId)).Error);
        var top = await app.CreateUser(Uniq("sp_top"));
        var unmanaged = await app.Start(personManager, expert, new { applicant = Person(top) });
        Assert.Contains("مدیری تعریف نشده", Assert.Single(await app.Incidents(unmanaged.InstanceId)).Error);

        // the manager of the previous performer, and the chain of managers
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.User("prepare", new { assignment = new { rule = "variable", variable = "preparer" } })}}
            {{B.User("check", new { assignment = new { rule = "previousAssigneeManager", skipSubject = true, subjectVariable = "employee" } })}}{{B.End()}}
            {{B.Flows("start", "prepare", "check", "end")}}
            """);
        var previous = await app.Deploy(xml);
        var r = await app.Start(previous, director, new { employee = Person(boss), preparer = Person(expert) });
        await app.Complete(expert, (await app.OneTask(r.InstanceId, "prepare")).Id);
        Assert.Equal(director, (await app.OneTask(r.InstanceId, "check")).AssigneeId);
        var chain = await app.Deploy(OneStep(new { assignment = new { rule = "managerChain", levels = 1, skipSubject = true, subjectVariable = "employee" } }));
        Assert.Equal(director, (await app.OneTask((await app.Start(chain, staff, data)).InstanceId)).AssigneeId);

        // nobody above the person: an incident naming them
        var lonely = await app.CreateUser(Uniq("sp_lonely"), displayName: "مدیر تنها");
        var worker = await app.CreateUser(Uniq("sp_worker"), managerId: lonely);
        var stuck = await app.Start(initiatorManager, worker, new { employee = Person(lonely) });
        Assert.Contains("مدیر تنها", Assert.Single(await app.Incidents(stuck.InstanceId)).Error);
    }

    [DbFact]
    public async Task APersonTheStepIsAboutGetsItNeitherAsADeputyNorByTheFourEyesRule()
    {
        var director = await app.CreateUser(Uniq("sd_director"));
        var unit = await app.CreateUnit("ادارهٔ پشتیبانی", manager: director);
        var boss = await app.CreateUser(Uniq("sd_boss"), orgUnitId: unit);
        var staff = await app.CreateUser(Uniq("sd_staff"), orgUnitId: unit, managerId: boss);
        // the manager is away and their deputy is the person the step is about: it stays with the manager
        await app.Delegate(boss, staff);
        var p = await app.Deploy(OneStep(new { assignment = new { rule = "personManager", variable = "employee", skipSubject = true, subjectVariable = "employee" } }));
        var t = await app.OneTask((await app.Start(p, director, new { employee = Person(staff) })).InstanceId);
        Assert.Equal(boss, t.AssigneeId);
        Assert.Null(t.DelegatedFrom);
        Assert.Equal([staff], t.Subjects);
        // … nor does the deputy act on it for the manager: it is not in their kartable, and their completing it is refused
        Assert.Equal(0, Total(await Kartable(staff)));
        Assert.Equal(1, Total(await Kartable(boss)));
        var refused = await Assert.ThrowsAsync<ApiException>(() => app.Complete(staff, t.Id));
        Assert.Equal(403, refused.Status);
        Assert.Equal("open", (await app.OneTask(t.InstanceId)).Status);
        await app.Complete(boss, t.Id);
        // without the option the deputy acts for the manager, as for any step
        var off = await app.Deploy(OneStep(new { assignment = new { rule = "personManager", variable = "employee" } }));
        Assert.Equal(staff, (await app.OneTask((await app.Start(off, director, new { employee = Person(staff) })).InstanceId)).AssigneeId);

        // an approval the rule gives the initiator moves up by the four-eyes rule — past the person it is about
        var initiator = await app.CreateUser(Uniq("sd_initiator"), orgUnitId: unit, managerId: boss);
        var applicant = await app.CreateUser(Uniq("sd_applicant"), managerId: initiator);
        var approval = await app.Deploy(OneStep(new
        {
            assignment = new { rule = "personManager", variable = "applicant", skipSubject = true, subjectVariable = "employee" }, approval = true,
        }));
        var a = await app.OneTask((await app.Start(approval, initiator, new { applicant = Person(applicant), employee = Person(boss) })).InstanceId);
        Assert.Equal(director, a.AssigneeId);
        Assert.Contains("چهار چشم", a.Config!["note"]!.GetValue<string>());
        // … and to the manager one level up when that is not the person it is about
        Assert.Equal(boss, (await app.OneTask((await app.Start(approval, initiator, new { applicant = Person(applicant), employee = Person(staff) })).InstanceId)).AssigneeId);
    }

    [DbFact]
    public async Task AStepAboutAPersonIsHandedToThemByNoOneAndToNoDeputyThroughThem()
    {
        var director = await app.CreateUser(Uniq("sh_director"));
        var unit = await app.CreateUnit("ادارهٔ تدارکات", manager: director);
        var boss = await app.CreateUser(Uniq("sh_boss"), orgUnitId: unit, managerId: director);
        var staff = await app.CreateUser(Uniq("sh_staff"), orgUnitId: unit, managerId: boss, displayName: "کارمند مورد بررسی");
        var colleague = await app.CreateUser(Uniq("sh_colleague"), orgUnitId: unit, managerId: boss);
        var friend = await app.CreateUser(Uniq("sh_friend"));
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        var boss_ = ProcessTestApp.Ctx(boss);
        var rule = new { rule = "personManager", variable = "employee", skipSubject = true, subjectVariable = "employee" };
        var data = new { employee = Person(staff) };
        var p = await app.Deploy(OneStep(new { assignment = rule }));

        async Task Refused(Func<ProcessEngine, Task> action)
        {
            var e = await Assert.ThrowsAsync<ApiException>(() => app.Engine(action));
            Assert.Equal(ProcessEngine.SubjectRefused, e.Code);
            Assert.Contains("کارمند مورد بررسی", e.Message);
        }
        // the holder forwards it, or delegates it, to the person it is about no more than a case manager reassigns it to them
        var t = await app.OneTask((await app.Start(p, director, data)).InstanceId);
        Assert.Equal(boss, t.AssigneeId);
        await Refused(e => e.Forward(boss_, t.Id, new ForwardInput(staff, "user", null), default));
        await Refused(e => e.DelegateTask(boss_, t.Id, new ForwardInput(staff, "user", null), default));
        await Refused(e => e.Reassign(admin, t.Id, new ReassignInput(staff, null, null, null), default));
        Assert.Equal(boss, (await app.OneTask(t.InstanceId)).AssigneeId);
        // sent to a group they are in, it is everyone's in the group but theirs: not listed, not counted, not claimed
        var g = await app.CreateGroup(Uniq("sh_g"), staff, colleague);
        await app.Engine(e => e.Forward(boss_, t.Id, new ForwardInput(g, "group", null), default));
        Assert.Equal(0, Total(await Kartable(staff, "group")));
        Assert.Equal(0, Total(await Kartable(staff)));
        var counts = KartableTests.J(await app.WithScope<object>(async sp => await sp.GetRequiredService<ProcessQueries>().Counts(ProcessTestApp.Ctx(staff), default)));
        Assert.Equal(0, counts["counts"]!["group"]!.GetValue<long>());
        Assert.Empty(counts["queues"]!.AsArray());
        Assert.Equal(1, Total(await Kartable(colleague, "group")));
        // nor are they suggested to the others as someone to forward it to
        var suggested = KartableTests.J(await app.WithScope<object>(async sp =>
            await sp.GetRequiredService<ProcessAi>().SuggestAssignees(ProcessTestApp.Ctx(colleague), t.Id, default)))["items"]!.AsArray();
        Assert.DoesNotContain(staff, suggested.Select(x => x!["userId"]!.GetValue<Guid>()));
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Claim(ProcessTestApp.Ctx(staff), t.Id, default)))).Status);
        await app.Engine(e => e.Claim(ProcessTestApp.Ctx(colleague), t.Id, default));
        await app.Complete(colleague, t.Id);

        // the manager is away and so is their deputy, the person the step is about: the chain of deputies stops before them
        await app.Delegate(boss, staff);
        await app.Delegate(staff, friend);
        var chained = await app.OneTask((await app.Start(p, director, data)).InstanceId);
        Assert.Equal(boss, chained.AssigneeId);
        Assert.Null(chained.DelegatedFrom);
        Assert.Equal(0, Total(await Kartable(friend)));
        await app.Complete(boss, chained.Id);

        // a step the case goes back to keeps the people it is about: the deputy acts on it no more than the first time
        var twoSteps = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("check", new { assignment = rule })}}{{B.User("approve", B.UserTask(director))}}{{B.End()}}
            {{B.Flows("start", "check", "approve", "end")}}
            """));
        var r = await app.Start(twoSteps, director, data);
        await app.Complete(boss, (await app.OneTask(r.InstanceId, "check")).Id);
        var approve = await app.OneTask(r.InstanceId, "approve");
        await app.Engine(e => e.Return(ProcessTestApp.Ctx(director), approve.Id, new ReturnInput("previous", "مدارک کامل نیست"), default));
        var back = await app.OneTask(r.InstanceId, "check");
        Assert.Equal(boss, back.AssigneeId);
        Assert.Equal([staff], back.Subjects);
        Assert.Equal(0, Total(await Kartable(staff)));
        Assert.Equal(403, (await Assert.ThrowsAsync<ApiException>(() => app.Complete(staff, back.Id))).Status);
        await app.Complete(boss, back.Id);
        // … and when the case now says it is about the person who did it there, the step's rule finds whom it goes to
        var r2 = await app.Start(twoSteps, director, data);
        await app.Complete(boss, (await app.OneTask(r2.InstanceId, "check")).Id);
        await app.Engine(e => e.SetVariables(admin, r2.InstanceId, new JsonObject { ["employee"] = new JsonObject { ["type"] = "user", ["id"] = boss.ToString() } }, null, default));
        var approve2 = await app.OneTask(r2.InstanceId, "approve");
        await app.Engine(e => e.Return(ProcessTestApp.Ctx(director), approve2.Id, new ReturnInput("previous", "بازبینی دوباره"), default));
        var again = await app.OneTask(r2.InstanceId, "check");
        Assert.Equal(director, again.AssigneeId);
        Assert.Equal([boss], again.Subjects);

        // escalated to the holder's manager, who is away with the person the step is about as their deputy: to the manager;
        // a level naming that person themself neither hands it to them nor tells them; one sending it to a queue they are
        // in tells the others, and so do the step's reminders there
        await app.Delegate(director, staff);
        app.Clock.Frozen = DateTime.UtcNow;
        try
        {
            var escalating = await app.Deploy(OneStep(new
            {
                assignment = rule,
                due = new { duration = "PT2H", businessTime = false },
                reminders = new[] { new { after = "PT4H30M", businessTime = false } },
                escalations = new object[]
                {
                    new { on = "deadline", action = "reassign" },
                    new { on = "pastDeadline", after = "PT1H", businessTime = false, action = "reassign", to = B.ToUser(staff) },
                    new { on = "pastDeadline", after = "PT2H", businessTime = false, action = "reassign", to = B.ToGroup(g) },
                },
            }));
            var e1 = await app.OneTask((await app.Start(escalating, friend, data)).InstanceId);
            Assert.Equal(boss, e1.AssigneeId);
            Task<long> Told(Guid u, string kind) => app.Database.Db.Scalar<long>(
                "select count(*) from core.notifications where user_id = @u and kind = @kind and link = @link", new { u, kind, link = $"/tasks/{e1.Id}" });
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            var escalated = await app.OneTask(e1.InstanceId);
            Assert.Equal(director, escalated.AssigneeId);
            Assert.Null(escalated.DelegatedFrom);
            await app.RunJobs(TimeSpan.FromHours(1));
            Assert.Equal(director, (await app.OneTask(e1.InstanceId)).AssigneeId);
            Assert.Contains("کارمند مورد بررسی", await app.Database.Db.Scalar<string>(
                "select note from bpm.task_actions where task_id = @id and action = 'escalate' order by id desc limit 1", new { id = e1.Id }));
            await app.RunJobs(TimeSpan.FromHours(1));
            Assert.Null((await app.OneTask(e1.InstanceId)).AssigneeId);
            Assert.Equal(1, await Told(colleague, "task.escalated"));
            await app.RunJobs(TimeSpan.FromMinutes(30));
            Assert.Equal(1, await Told(colleague, "task.reminder"));
            Assert.Equal(0, await Told(staff, "task.escalated"));
            Assert.Equal(0, await Told(staff, "task.reminder"));
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task AnEscalationToTheHoldersManagerWhoIsThePersonTheStepIsAboutGoesToTheManagerAboveThemNeverToThemOrTheirDeputy()
    {
        var director = await app.CreateUser(Uniq("se_director"));
        var unit = await app.CreateUnit("ادارهٔ امور اداری", manager: director);
        var boss = await app.CreateUser(Uniq("se_boss"), orgUnitId: unit, managerId: director);
        var staff = await app.CreateUser(Uniq("se_staff"), orgUnitId: unit, managerId: boss, displayName: "کارمند مورد بررسی");
        // people who report to the person the step is about, and that person's own out-of-office deputy
        var report = await app.CreateUser(Uniq("se_report"), orgUnitId: unit, managerId: staff);
        var clerk = await app.CreateUser(Uniq("se_clerk"), orgUnitId: unit, managerId: staff);
        var colleague = await app.CreateUser(Uniq("se_colleague"), orgUnitId: unit, managerId: boss);
        var deputy = await app.CreateUser(Uniq("se_deputy"));
        await app.Delegate(staff, deputy);
        var g = await app.CreateGroup(Uniq("se_g"), colleague);
        var rule = new { rule = "personManager", variable = "employee", skipSubject = true, subjectVariable = "employee" };
        var data = new { employee = Person(staff) };
        var boss_ = ProcessTestApp.Ctx(boss);
        Task<long> Told(Guid u, Guid task) => app.Database.Db.Scalar<long>(
            "select count(*) from core.notifications where user_id = @u and kind = 'task.escalated' and link = @link", new { u, link = $"/tasks/{task}" });
        Task<long> InCase(Guid u, Guid instance) => app.Database.Db.Scalar<long>(
            "select count(*) from bpm.participants where instance_id = @instance and user_id = @u", new { u, instance });
        Task<string?> Note(Guid task) => app.Database.Db.Scalar<string?>(
            "select note from bpm.task_actions where task_id = @task and action = 'escalate' order by created_at desc, id desc limit 1", new { task });
        const string Above = "تشدید به مدیر بالاتر از او رسید";

        app.Clock.Frozen = DateTime.UtcNow;
        try
        {
            // forwarded to someone who reports to the person it is about: the default level (the holder's manager) names that
            // person — it passes them over for the manager above them, never their deputy for them, and the history says why
            var reassign = await app.Deploy(OneStep(new
            {
                assignment = rule,
                due = new { duration = "PT2H", businessTime = false },
                escalations = new object[] { new { on = "deadline", action = "reassign" } },
            }));
            var t = await app.OneTask((await app.Start(reassign, director, data)).InstanceId);
            Assert.Equal(boss, t.AssigneeId);
            await app.Engine(e => e.Forward(boss_, t.Id, new ForwardInput(report, "user", null), default));
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            var after = await app.OneTask(t.InstanceId);
            Assert.Equal(boss, after.AssigneeId);
            Assert.Null(after.DelegatedFrom);
            Assert.Equal(1, await Told(boss, t.Id));
            Assert.Equal(0, await Told(staff, t.Id));
            Assert.Equal(0, await Told(deputy, t.Id));
            Assert.Equal(0, await InCase(deputy, t.InstanceId));
            Assert.Equal(0, Total(await Kartable(deputy)));
            Assert.Equal($"این مرحله دربارهٔ «کارمند مورد بررسی» است؛ {Above}.", await Note(t.Id));
            Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.incidents where instance_id = @id", new { id = t.InstanceId }));
            await app.Complete(boss, t.Id);
            Assert.Null(await app.Database.Db.Scalar<Guid?>("select on_behalf_of from bpm.tasks where id = @id", new { id = t.Id }));

            // waiting in a queue, the default level names the manager of the initiator — the person it is about: the manager
            // above them is told (notify), then handed it (reassign); their deputy neither
            var queued = await app.Deploy(OneStep(new
            {
                assignment = rule,
                due = new { duration = "PT2H", businessTime = false },
                escalations = new object[]
                {
                    new { on = "deadline", action = "notify" },
                    new { on = "pastDeadline", after = "PT1H", businessTime = false, action = "reassign" },
                },
            }));
            var q = await app.OneTask((await app.Start(queued, clerk, data)).InstanceId);
            Assert.Equal(boss, q.AssigneeId);
            await app.Engine(e => e.Forward(boss_, q.Id, new ForwardInput(g, "group", null), default));
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            Assert.Equal(1, await Told(boss, q.Id));
            Assert.Null((await app.OneTask(q.InstanceId)).AssigneeId);
            Assert.Equal(0, await Told(deputy, q.Id));
            Assert.Equal(0, await Told(staff, q.Id));
            Assert.Equal(0, await InCase(deputy, q.InstanceId));
            Assert.Contains(Above, await Note(q.Id));
            await app.RunJobs(TimeSpan.FromHours(1));
            var still = await app.OneTask(q.InstanceId);
            Assert.Equal(boss, still.AssigneeId);
            Assert.Null(still.DelegatedFrom);
            Assert.Equal(0, await Told(deputy, q.Id));
            Assert.Equal(0, await InCase(deputy, q.InstanceId));
            Assert.Contains("کارمند مورد بررسی", await Note(q.Id));

            // the holder's manager away with a deputy who is someone else, and not the person it is about: to the deputy, as before
            var other = await app.CreateUser(Uniq("se_other"), orgUnitId: unit, managerId: boss);
            var o = await app.OneTask((await app.Start(reassign, director, new { employee = Person(other) })).InstanceId);
            Assert.Equal(boss, o.AssigneeId);
            await app.Engine(e => e.Forward(boss_, o.Id, new ForwardInput(report, "user", null), default));
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            var handed = await app.OneTask(o.InstanceId);
            Assert.Equal(deputy, handed.AssigneeId);
            Assert.Equal(staff, handed.DelegatedFrom);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task AnEscalationWithNobodyAboveThePersonTheStepIsAboutReachesNobodyAndIsAnIncidentOfTheCase()
    {
        // the person the step is about heads nobody's chain above them; a unit's head holds the step about them
        var top = await app.CreateUser(Uniq("sn_top"), displayName: "مدیر بی‌مدیر");
        var report = await app.CreateUser(Uniq("sn_report"), managerId: top);
        var head = await app.CreateUser(Uniq("sn_head"));
        var unit = await app.CreateUnit("ادارهٔ بازرسی", manager: head);
        var monitor = await app.CreateUser(Uniq("sn_monitor"));
        var p = await app.Deploy(OneStep(new
        {
            assignment = new { rule = "unitManager", unitId = unit, skipSubject = true, subjectVariable = "employee" },
            due = new { duration = "PT2H", businessTime = false },
            escalations = new object[]
            {
                new { on = "deadline", action = "reassign" },
                new { on = "pastDeadline", after = "PT1H", businessTime = false, action = "notify" },
            },
        }));
        await app.Grant(p.SecurableId, "user", monitor, BuiltinLevels.Monitor.Id);
        Task<string?> Note(Guid task) => app.Database.Db.Scalar<string?>(
            "select note from bpm.task_actions where task_id = @task and action = 'escalate' order by created_at desc, id desc limit 1", new { task });

        app.Clock.Frozen = DateTime.UtcNow;
        try
        {
            var t = await app.OneTask((await app.Start(p, head, new { employee = Person(top) })).InstanceId);
            Assert.Equal(head, t.AssigneeId);
            Assert.Equal([top], t.Subjects);
            await app.Engine(e => e.Forward(ProcessTestApp.Ctx(head), t.Id, new ForwardInput(report, "user", null), default));
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));

            // handed to nobody, told to nobody; the history says why, and the case has an incident at the step its monitors hear of
            Assert.Equal(report, (await app.OneTask(t.InstanceId)).AssigneeId);
            const string Why = "این مرحله دربارهٔ «مدیر بی‌مدیر» است و بالاتر از او مدیری نیست؛ تشدید به کسی نرسید.";
            Assert.Equal(Why, await Note(t.Id));
            Assert.Equal(0, await app.Database.Db.Scalar<long>(
                "select count(*) from core.notifications where kind = 'task.escalated' and link = @link", new { link = $"/tasks/{t.Id}" }));
            var incident = await app.Database.Db.One<(string Kind, string? NodeId, Guid? TokenId, string Error)>(
                "select kind, node_id, token_id, error from bpm.incidents where instance_id = @id and resolved_at is null", new { id = t.InstanceId });
            Assert.Equal(("assignment", "step", (Guid?)null, Why), incident);
            Assert.Equal(1, await app.Database.Db.Scalar<long>(
                "select count(*) from core.notifications where user_id = @monitor and kind = 'process.incident'", new { monitor }));

            // the next level reaches nobody either: the history says so again, the open incident stays the one
            await app.RunJobs(TimeSpan.FromHours(1));
            Assert.Equal(2, await app.Database.Db.Scalar<long>(
                "select count(*) from bpm.task_actions where task_id = @id and action = 'escalate' and note = @why", new { id = t.Id, why = Why }));
            Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from bpm.incidents where instance_id = @id", new { id = t.InstanceId }));
            // a retry marks it resolved: the step goes on as it was
            var admin = ProcessTestApp.Ctx(await app.AdminId());
            Assert.Equal(0, await app.Engine(e => e.RetryIncidents(admin, t.InstanceId, null, default)));
            Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.incidents where instance_id = @id and resolved_at is null", new { id = t.InstanceId }));
            await app.Complete(report, t.Id);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task AnEscalationsIncidentIsOverWithItsStepAndNoIncidentOutlivesItsCase()
    {
        // as above: the escalation of a step about a person with nobody above them reaches nobody and is an incident of the case
        var top = await app.CreateUser(Uniq("se_top"), displayName: "مدیر بی‌مدیر");
        var report = await app.CreateUser(Uniq("se_report"), managerId: top);
        var head = await app.CreateUser(Uniq("se_head"));
        var unit = await app.CreateUnit("ادارهٔ بازرسی", manager: head);
        var closer = await app.CreateUser(Uniq("se_closer"));
        var step = new
        {
            assignment = new { rule = "unitManager", unitId = unit, skipSubject = true, subjectVariable = "employee" },
            due = new { duration = "PT2H", businessTime = false },
            escalations = new object[] { new { on = "deadline", action = "reassign" } },
        };
        // a step left past three hours is cancelled by its boundary timer, and the case goes on
        string Xml(string id) => B.Doc($$"""
            {{B.Start()}}{{B.User(id, step)}}{{B.BoundaryTimer("late", id, "PT3H")}}{{B.User("close", B.UserTask(closer))}}{{B.End()}}
            {{B.Flows("start", id, "close", "end")}}{{B.Flow("late", "close")}}
            """);
        var p = await app.Deploy(Xml("step"));
        Task<long> Unresolved(Guid instance) => app.Database.Db.Scalar<long>(
            "select count(*) from bpm.incidents where instance_id = @instance and resolved_at is null", new { instance });
        // an incident raised without a token (an event's start without its own deadline raises one), or kept from before
        Task Raise(Guid instance) => app.Database.Db.Exec("""
            insert into bpm.incidents (id, instance_id, token_id, node_id, error, details, kind)
            values (gen_random_uuid(), @instance, null, null, 'مهلت پرونده خوانده نشد؛ پرونده بدون مهلت آغاز شد.', '{"phase":"start"}'::jsonb, 'sla')
            """, new { instance });
        var admin = ProcessTestApp.Ctx(await app.AdminId());

        app.Clock.Frozen = DateTime.UtcNow;
        try
        {
            var t = await app.OneTask((await app.Start(p, head, new { employee = Person(top) })).InstanceId, "step");
            await app.Engine(e => e.Forward(ProcessTestApp.Ctx(head), t.Id, new ForwardInput(report, "user", null), default));
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            Assert.Equal(1, await Unresolved(t.InstanceId));

            // the holder does the step: the incident it raised is over with it, while the case goes on — the case page marks no
            // step and the open incidents list it no more
            await app.Complete(report, t.Id);
            Assert.Equal("active", (await app.Instance(t.InstanceId)).Status);
            Assert.Equal(0, await Unresolved(t.InstanceId));
            Assert.Equal(1, await app.Database.Db.Scalar<long>(
                "select count(*) from bpm.incidents where instance_id = @id and kind = 'assignment' and resolved_at is not null and resolved_by is null", new { id = t.InstanceId }));

            // a case's incident that stops no token ends with the case: a completed case keeps none unresolved
            await Raise(t.InstanceId);
            await app.Complete(closer, (await app.OneTask(t.InstanceId, "close")).Id);
            Assert.Equal("completed", (await app.Instance(t.InstanceId)).Status);
            Assert.Equal(0, await Unresolved(t.InstanceId));

            // one a closed case kept from before: a retry marks it resolved (nothing of the case runs again); with nothing left
            // to resolve, a closed case is refused as before
            await Raise(t.InstanceId);
            Assert.Equal(0, await app.Engine(e => e.RetryIncidents(admin, t.InstanceId, null, default)));
            Assert.Equal(0, await Unresolved(t.InstanceId));
            var refused = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.RetryIncidents(admin, t.InstanceId, null, default)));
            Assert.Equal(409, refused.Status);

            // a case moved to a version whose step has another id: the step's incident goes with it
            var again = await app.OneTask((await app.Start(p, head, new { employee = Person(top) })).InstanceId, "step");
            await app.Engine(e => e.Forward(ProcessTestApp.Ctx(head), again.Id, new ForwardInput(report, "user", null), default));
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            Assert.Equal(1, await Unresolved(again.InstanceId));
            await app.WithScope(async sp =>
            {
                await sp.GetRequiredService<ProcessDefinitions>().Publish(admin, p.Id, new PublishInput(Xml("check"), null), default);
                return true;
            });
            Assert.True((await app.Engine(e => e.Migrate(admin, again.InstanceId, new MigrationInput(2, new() { ["step"] = "check" }, false), default))).Applied);
            Assert.Equal("check", await app.Database.Db.Scalar<string>(
                "select node_id from bpm.incidents where instance_id = @id and resolved_at is null", new { id = again.InstanceId }));

            // a step cancelled while its case goes on (its boundary timer, armed again by the move) ends its incident too
            await app.RunJobs(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(1));
            Assert.Equal("cancelled", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @id", new { id = again.Id }));
            Assert.Equal("active", (await app.Instance(again.InstanceId)).Status);
            Assert.Equal(0, await Unresolved(again.InstanceId));
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task APersonAStepIsAboutManagesNeitherTheStepNorItsCaseWhileItIsOpen()
    {
        var director = await app.CreateUser(Uniq("sm_director"));
        var unit = await app.CreateUnit("ادارهٔ آموزش", manager: director);
        var boss = await app.CreateUser(Uniq("sm_boss"), orgUnitId: unit, managerId: director);
        var staffName = Uniq("sm_staff");
        var staff = await app.CreateUser(staffName, orgUnitId: unit, managerId: boss, displayName: "کارمند مورد بررسی");
        var colleague = await app.CreateUser(Uniq("sm_colleague"), orgUnitId: unit, managerId: boss);
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        var staff_ = ProcessTestApp.Ctx(staff);
        var rule = new { rule = "personManager", variable = "employee", skipSubject = true, subjectVariable = "employee" };
        // the step about the person, then one that is not about anyone: the person manages the process's cases (a team's full control)
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("handover", new { assignment = rule })}}{{B.User("settle", B.UserTask(director))}}{{B.End()}}
            {{B.Flows("start", "handover", "settle", "end")}}
            """));
        await app.Grant(p.SecurableId, "user", staff, BuiltinLevels.FullControl.Id);
        var r = await app.Start(p, colleague, new { employee = Person(staff) });
        var t = await app.OneTask(r.InstanceId, "handover");
        Assert.Equal(boss, t.AssigneeId);
        Assert.Equal([staff], t.Subjects);

        async Task Refused(Func<ProcessEngine, Task> action)
        {
            var e = await Assert.ThrowsAsync<ApiException>(() => app.Engine(action));
            Assert.Equal(403, e.Status);
            Assert.Equal(ProcessEngine.SubjectRefused, e.Code);
        }
        // as a manager of the case they neither reassign, forward nor copy the step about them
        await Refused(e => e.Reassign(staff_, t.Id, new ReassignInput(colleague, null, null, null), default));
        var g = await app.CreateGroup(Uniq("sm_g"), colleague);
        await Refused(e => e.Reassign(staff_, t.Id, new ReassignInput(null, [g], null, null), default));
        await Refused(e => e.Forward(staff_, t.Id, new ForwardInput(colleague, "user", null), default));
        await Refused(e => e.Cc(staff_, t.Id, new CcInput([colleague], null), default));
        var still = await app.OneTask(r.InstanceId, "handover");
        Assert.Equal(boss, still.AssigneeId);
        Assert.Equal(0L, await app.Database.Db.Scalar<long>("select count(*) from bpm.task_cc where task_id = @id", new { id = t.Id }));
        // … nor does the task page offer it: they see the step, and the case, but manage neither
        var detail = KartableTests.J(await app.WithScope<object>(async sp => await sp.GetRequiredService<ProcessQueries>().TaskDetail(staff_, t.Id, default)));
        var actions = detail["actions"]!;
        Assert.False(actions["forward"]!.GetValue<bool>());
        Assert.False(actions["cc"]!.GetValue<bool>());
        Assert.False(actions["reassign"]!.GetValue<bool>());
        Assert.False(actions["complete"]!.GetValue<bool>());
        var rights = await app.WithScope(async sp => (await sp.GetRequiredService<ProcessQueries>().Instance(staff_, r.InstanceId, default)).Rights);
        Assert.True(rights.Monitor);
        Assert.False(rights.Manage);
        Assert.True(rights.Subject);

        // the case's own actions are refused to them, with why, in the browser's path
        using var http = await app.Login(staffName);
        foreach (var (method, url, body) in new (string, string, object?)[]
        {
            ("POST", $"/api/instances/{r.InstanceId}/cancel", new { reason = "انصراف" }),
            ("POST", $"/api/instances/{r.InstanceId}/suspend", new { reason = "توقف" }),
            ("PUT", $"/api/instances/{r.InstanceId}/variables", new { set = new { employee = Person(colleague) } }),
            ("POST", $"/api/instances/{r.InstanceId}/migrate", new { targetVersion = 1, dryRun = true }),
            ("POST", $"/api/tasks/{t.Id}/reassign", new { userId = colleague }),
        })
        {
            var res = await http.SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = JsonContent.Create(body) });
            var text = await res.Content.ReadAsStringAsync();
            Assert.True(res.StatusCode == System.Net.HttpStatusCode.Forbidden, $"{method} {url}: {(int)res.StatusCode} {text}");
            Assert.Contains(ProcessEngine.SubjectRefused, text);
        }
        Assert.Equal("active", (await app.Instance(r.InstanceId)).Status);
        Assert.Equal(boss, (await app.OneTask(r.InstanceId, "handover")).AssigneeId);

        // another manager of the case may, and once the step is done the person manages the case again
        await app.Engine(e => e.Reassign(admin, t.Id, new ReassignInput(colleague, null, null, null), default));
        Assert.Equal(colleague, (await app.OneTask(r.InstanceId, "handover")).AssigneeId);
        await app.Complete(colleague, t.Id);
        var settle = await app.OneTask(r.InstanceId, "settle");
        Assert.True((await app.WithScope(async sp => (await sp.GetRequiredService<ProcessQueries>().Instance(staff_, r.InstanceId, default)).Rights)).Manage);
        await app.Engine(e => e.Reassign(staff_, settle.Id, new ReassignInput(boss, null, null, null), default));
        Assert.Equal(boss, (await app.OneTask(r.InstanceId, "settle")).AssigneeId);
    }

    [DbFact]
    public async Task VariablesAndExpressionsNameGroupsUnitsAndRoles()
    {
        var a = await app.CreateUser(Uniq("fv_a"));
        var b = await app.CreateUser(Uniq("fv_b"));
        var groupName = Uniq("کمیتهٔ اعتبار");
        var g = await app.CreateGroup(groupName, a, b);
        var legal = await app.CreateUnit("حقوقی");
        var unitCode = Uniq("L");
        await SetCode(legal, unitCode);
        var contracts = await app.CreateUnit("حقوقی - قراردادها", legal);
        var lawyer = await app.CreateUser(Uniq("fv_law"), orgUnitId: contracts);
        var roleCode = Uniq("approver");
        var role = await app.CreateRole(roleCode, "تصویب‌کننده");
        var holder = await app.CreateUser(Uniq("fv_holder"), orgUnitId: legal);
        await app.GiveRole(holder, role, legal);
        var starter = await app.CreateUser(Uniq("fv_s"));
        var byVar = await app.Deploy(OneStep(new { assignment = new { rule = "variable", variable = "to" } }));

        var toGroup = await app.OneTask((await app.Start(byVar, starter, new { to = "group:" + groupName })).InstanceId);
        Assert.Null(toGroup.AssigneeId);
        Assert.Equal([g], toGroup.CandidateGroups);
        Assert.Equal(1, Total(await Kartable(b, "group")));

        var withSub = await app.Deploy(OneStep(new { assignment = new { rule = "expression", expression = "'unit:' + code", includeSubUnits = true } }));
        var toUnit = await app.OneTask((await app.Start(withSub, starter, new { code = unitCode })).InstanceId);
        Assert.Equal(new[] { legal, contracts }.Order(), toUnit.CandidateUnits.Order());
        Assert.Equal(1, Total(await Kartable(lawyer)));

        var toRole = await app.OneTask((await app.Start(byVar, starter, new { to = $"role:{roleCode}@{unitCode}" })).InstanceId);
        Assert.Equal([$"{role}:{legal}"], toRole.CandidateRoleKeys);
        Assert.Equal(2, Total(await Kartable(holder))); // this one, and the unit's queue above (the holder works in the unit)

        // a list of a picker's object and a bare id (a group's)
        var mixed = await app.OneTask((await app.Start(byVar, starter, new { to = new object[] { new { type = "user", id = a }, g.ToString() } })).InstanceId);
        Assert.Equal([a], mixed.CandidateUsers);
        Assert.Equal([g], mixed.CandidateGroups);

        var nothing = await app.Start(byVar, starter, new { to = "group:" + Uniq("هیچ") });
        Assert.Single(await app.Incidents(nothing.InstanceId));
    }

    [DbFact]
    public async Task UnitsWithTheirSubUnitsOnRequest()
    {
        var office = await app.CreateUnit("ادارهٔ اعتبارات");
        var team = await app.CreateUnit("کارشناسی اعتبارات", office);
        var member = await app.CreateUser(Uniq("su_m"), orgUnitId: team);
        var starter = await app.CreateUser(Uniq("su_s"));
        object Rule(string rule, bool sub) => new { rule, principals = new[] { new { type = "org_unit", id = office } }, includeSubUnits = sub };

        var queue = await app.OneTask((await app.Start(await app.Deploy(OneStep(new { assignment = Rule("candidates", true) })), starter)).InstanceId);
        Assert.Equal(new[] { office, team }.Order(), queue.CandidateUnits.Order());
        Assert.Equal(1, Total(await Kartable(member)));
        var only = await app.OneTask((await app.Start(await app.Deploy(OneStep(new { assignment = Rule("candidates", false) })), starter)).InstanceId);
        Assert.Equal([office], only.CandidateUnits);

        Assert.Equal(member, (await app.OneTask((await app.Start(await app.Deploy(OneStep(new { assignment = Rule("leastLoaded", true) })), starter)).InstanceId)).AssigneeId);
        var empty = await app.Start(await app.Deploy(OneStep(new { assignment = Rule("leastLoaded", false) })), starter);
        Assert.Contains("کاربر فعالی نیست", Assert.Single(await app.Incidents(empty.InstanceId)).Error);
    }

    [DbFact]
    public async Task SkillRuleRoutesToTheLeastLoadedQualifiedPerson()
    {
        var credit = await Skill("تحلیل اعتبار");
        var english = await Skill("زبان انگلیسی");
        var junior = await app.CreateUser(Uniq("sk_jr"));
        var senior = await app.CreateUser(Uniq("sk_sr"));
        var linguist = await app.CreateUser(Uniq("sk_ln"));
        var starter = await app.CreateUser(Uniq("sk_s"));
        await HasSkill(junior, credit, 2);
        await HasSkill(senior, credit, 4);
        await HasSkill(senior, english, 3);
        await HasSkill(linguist, english, 5);
        object Rule(object[] skills, string? pick = null) => new { assignment = new { rule = "skill", skills, pick } };

        // level 3 or more: only the senior
        var expert = await app.Deploy(OneStep(Rule([new { skillId = credit, minLevel = 3 }])));
        Assert.Equal(senior, (await app.OneTask((await app.Start(expert, starter)).InstanceId)).AssigneeId);
        // any level: both qualify, the senior has a task now, so the junior
        var any = await app.Deploy(OneStep(Rule([new { skillId = credit, minLevel = 1 }])));
        Assert.Equal(junior, (await app.OneTask((await app.Start(any, starter)).InstanceId)).AssigneeId);
        // equal load: the stronger skill breaks the tie
        Assert.Equal(senior, (await app.OneTask((await app.Start(any, starter)).InstanceId)).AssigneeId);
        // both skills: only the senior
        var both = await app.Deploy(OneStep(Rule([new { skillId = credit, minLevel = 1 }, new { skillId = english, minLevel = 3 }])));
        Assert.Equal(senior, (await app.OneTask((await app.Start(both, starter)).InstanceId)).AssigneeId);
        // as a queue of the qualified people
        var queue = await app.OneTask((await app.Start(await app.Deploy(OneStep(Rule([new { skillId = credit, minLevel = 1 }], "queue"))), starter)).InstanceId);
        Assert.Null(queue.AssigneeId);
        Assert.Equal(new[] { junior, senior }.Order(), queue.CandidateUsers.Order());
        // within a pool: the linguist is the only one in the group with English
        var g = await app.CreateGroup(Uniq("مترجمان"), linguist, junior);
        var pooled = await app.Deploy(OneStep(new { assignment = new { rule = "skill", skills = new[] { new { skillId = english, minLevel = 1 } }, principals = new[] { new { type = "group", id = g } } } }));
        Assert.Equal(linguist, (await app.OneTask((await app.Start(pooled, starter)).InstanceId)).AssigneeId);
        // nobody that strong: an incident naming the skill
        var master = await app.Start(await app.Deploy(OneStep(Rule([new { skillId = credit, minLevel = 5 }]))), starter);
        Assert.Contains("تحلیل اعتبار", Assert.Single(await app.Incidents(master.InstanceId)).Error);
        // a skill removed from the catalogue: an incident, not whoever is left
        await app.Database.Db.Exec("update iam.skills set deleted_at = now() where id = @english", new { english });
        var gone = await app.Start(both, starter);
        Assert.Single(await app.Incidents(gone.InstanceId));
    }

    [DbFact]
    public async Task LeastLoadedWeighsPriorityAndDueAndSkipsPeopleAwayOffDutyOrAtCapacity()
    {
        // Tuesday 10:00 in Tehran: working time in the organisation's calendar
        app.FreezeAt(new DateTime(2026, 1, 6, 10, 0, 0));
        try
        {
            var a = await app.CreateUser(Uniq("ll_a"));
            var b = await app.CreateUser(Uniq("ll_b"));
            var c = await app.CreateUser(Uniq("ll_c"));
            var deputy = await app.CreateUser(Uniq("ll_dep"));
            var starter = await app.CreateUser(Uniq("ll_s"));
            var g = await app.CreateGroup(Uniq("ll"), a, b, c);
            // a: one urgent task (weight 2); b: two low-priority tasks (½ each); c: one task due within the day (1½)
            await app.Start(await app.Deploy(OneStep(new { assignment = B.ToUser(a), priority = 4 })), starter);
            var low = await app.Deploy(OneStep(new { assignment = B.ToUser(b), priority = -2 }));
            await app.Start(low, starter);
            await app.Start(low, starter);
            await app.Start(await app.Deploy(OneStep(new { assignment = B.ToUser(c), due = new { duration = "PT2H", businessTime = false } })), starter);
            var ll = await app.Deploy(OneStep(new { assignment = new { rule = "leastLoaded", principals = new[] { new { type = "group", id = g } } } }));
            async Task<Guid> Next() => (await app.OneTask((await app.Start(ll, starter)).InstanceId)).AssigneeId!.Value;

            Assert.Equal(b, await Next()); // lightest by weight (1), though the most tasks; b: 2
            Assert.Equal(c, await Next()); // 1½ against 2 and 2; c: 2½
            // a is away (an out-of-office delegation): b, though a has fewer tasks at the same weight
            await app.Delegate(a, deputy);
            Assert.Equal(b, await Next()); // b: 3
            // c works on Fridays only: off duty now, so b again
            await Profile(c, days: [6]);
            Assert.Equal(b, await Next()); // b: 4
            // c on duty again but at capacity (two open tasks): b
            await Profile(c, capacity: 2);
            Assert.Equal(b, await Next()); // b: 5
            // b's shift is in the evening: off duty; c is at capacity, but a filter that leaves nobody is not applied
            await Profile(b, start: "16:00", end: "23:30");
            Assert.Equal(c, await Next());
            // a night shift past midnight counts on the day it started: on duty at 02:00 on Wednesday, not on Thursday
            var calendar = await app.Services.GetRequiredService<Raval.Modules.Bpm.Calendar.BusinessCalendar>().Snapshot();
            Assert.True(AssignmentResolver.OnDuty(Raval.Core.Persian.Jalali.FromTehran(new DateTime(2026, 1, 7, 2, 0, 0)), [3], "22:00", "06:00", calendar));
            Assert.False(AssignmentResolver.OnDuty(Raval.Core.Persian.Jalali.FromTehran(new DateTime(2026, 1, 8, 2, 0, 0)), [3], "22:00", "06:00", calendar));
        }
        finally { app.Clock.Reset(); }
    }
}
