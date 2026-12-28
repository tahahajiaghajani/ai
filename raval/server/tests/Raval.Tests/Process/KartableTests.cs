using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

public class KartableTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string Uniq(string p) => p + "_" + Guid.NewGuid().ToString("N")[..6];

    private Task<T> Q<T>(Func<ProcessQueries, Task<T>> f) => app.WithScope(sp => f(sp.GetRequiredService<ProcessQueries>()));

    public static JsonNode J(object o) => System.Text.Json.JsonSerializer.SerializeToNode(o, Json.Options)!;

    private static string TwoSteps(Guid a, Guid b, object? extraB = null) => B.Doc($$"""
        {{B.Start()}}{{B.User("s1", B.UserTask(a))}}{{B.User("s2", B.UserTask(b, extraB))}}{{B.End()}}{{B.Flows("start", "s1", "s2", "end")}}
        """);

    [DbFact]
    public async Task ForwardWithMarginNoteAndCc()
    {
        var a = await app.CreateUser(Uniq("fw_a"));
        var b = await app.CreateUser(Uniq("fw_b"));
        var c = await app.CreateUser(Uniq("fw_c"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s1", B.UserTask(a))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}"""));
        var r = await app.Start(p, a);
        var t = await app.OneTask(r.InstanceId);
        await app.Engine(e => e.Forward(ProcessTestApp.Ctx(a), t.Id, new ForwardInput(b, "user", "لطفاً با دقت بررسی شود"), default));
        Assert.Equal(b, (await app.OneTask(r.InstanceId)).AssigneeId);
        Assert.Equal("لطفاً با دقت بررسی شود", await app.Database.Db.Scalar<string>("select note from bpm.task_actions where task_id = @id and action = 'forward'", new { id = t.Id }));
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @b and kind = 'task.forwarded')", new { b }));
        // the forwarder follows the case; a can no longer act
        var follow = (Paged<JsonObject>)await Q(q => q.Kartable(ProcessTestApp.Ctx(a), new KartableQuery("followup", null, null, null, null, null), default));
        Assert.Contains(follow.Items, i => i["instanceId"]!.GetValue<Guid>() == r.InstanceId);
        await Assert.ThrowsAsync<ApiException>(() => app.Complete(a, t.Id));
        await app.Engine(e => e.Cc(ProcessTestApp.Ctx(b), t.Id, new CcInput([c], "برای اطلاع"), default));
        var counts = J(await Q(q => q.Counts(ProcessTestApp.Ctx(c), default)));
        Assert.Equal(1, counts["counts"]!["cc"]!.GetValue<long>());
        // CC makes c a participant: the case is visible to c
        var detail = await Q(q => q.TaskDetail(ProcessTestApp.Ctx(c), t.Id, default));
        Assert.NotNull(detail);
        await app.Complete(b, t.Id);
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
    }

    [DbFact]
    public async Task ABusyGroupQueueReachesEachMemberAsAFewPushesNamingWhatChanged()
    {
        // a branch's approvers share a group queue; new cases arrive in it one after another
        var members = new List<Guid>();
        for (var i = 0; i < 5; i++) members.Add(await app.CreateUser(Uniq("lv_member")));
        var group = await app.CreateGroup(Uniq("lv_branch"), [.. members]);
        var starter = await app.CreateUser(Uniq("lv_starter"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("review", new { assignment = B.ToGroup(group) })}}{{B.End()}}{{B.Flows("start", "review", "end")}}"""));
        var before = members.Select(m => app.Live.Count(m, "kartable.changed")).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var cases = new List<Guid>();
        for (var i = 0; i < 10; i++) cases.Add((await app.Start(p, starter)).InstanceId);
        var burst = watch.Elapsed;
        // every member hears of it at once, then at most once per window while it lasts — not once per case
        await Task.Delay(TimeSpan.FromSeconds(LiveEvents.KartableWindow.TotalSeconds * 2));
        var most = 2 + (int)Math.Ceiling(burst / LiveEvents.KartableWindow);
        for (var k = 0; k < members.Count; k++)
        {
            var pushes = app.Live.Count(members[k], "kartable.changed") - before[k];
            Assert.True(pushes >= 1 && pushes <= Math.Min(most, 9), $"member {k}: {pushes} pushes for 10 new cases in {burst.TotalMilliseconds:0} ms");
            // together the pushes name every new case and task, so open pages refresh only what changed
            var data = app.Live.Data(members[k], "kartable.changed").TakeLast(pushes).ToList();
            var instances = data.SelectMany(d => d?["instances"]?.AsArray() ?? []).Select(x => x!.GetValue<Guid>()).ToHashSet();
            Assert.Superset(instances, cases.ToHashSet());
            Assert.True(data.Sum(d => d?["tasks"]?.AsArray().Count ?? 0) >= 10);
        }
    }

    [DbFact]
    public async Task CommentsAndFilesRefreshTheOpenPagesOfTheCase()
    {
        var holder = await app.CreateUser(Uniq("lv_holder"));
        var init = await app.CreateUser(Uniq("lv_init"));
        var watcher = await app.CreateUser(Uniq("lv_cc"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s1", B.UserTask(holder))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}"""));
        var r = await app.Start(p, init);
        var t = await app.OneTask(r.InstanceId);
        await app.Engine(e => e.Cc(Ctx(holder), t.Id, new CcInput([watcher], null), default));
        var before = (holder: app.Live.Count(holder, "kartable.changed"), watcher: app.Live.Count(watcher, "kartable.changed"));
        await app.Engine(e => e.Comment(Ctx(init), r.InstanceId, null, "فیش حقوقی را هم پیوست کردم.", default));
        // pushes to one person are coalesced: the comment's comes at once or at the end of the window
        await Raval.Tests.Ai.Wait.Until(() => app.Live.Count(holder, "kartable.changed") > before.holder, 5000,
            "the assignee's open task page refreshes");
        await Raval.Tests.Ai.Wait.Until(() => app.Live.Count(watcher, "kartable.changed") > before.watcher, 5000,
            "so does the case page of everyone in the case");
    }

    [DbFact]
    public async Task APushNamesToEachPersonOnlyTheCasesAndTasksThatConcernThem()
    {
        // the credit department's own process, called by a branch's loan process: one engine run (the officer finishes
        // «prepare») moves the loan case on and opens the credit case with a task in the department's queue
        var applicant = await app.CreateUser(Uniq("pp_app"));
        var officer = await app.CreateUser(Uniq("pp_off"));
        var credit1 = await app.CreateUser(Uniq("pp_cr1"));
        var credit2 = await app.CreateUser(Uniq("pp_cr2"));
        var creditDept = await app.CreateGroup(Uniq("pp_credit"), credit1, credit2);
        var childKey = "pp_child_" + Guid.NewGuid().ToString("N")[..6];
        await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("assess", new { assignment = B.ToGroup(creditDept) })}}{{B.End()}}{{B.Flows("start", "assess", "end")}}"""), childKey);
        var loan = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("prepare", B.UserTask(officer))}}{{B.Call("credit", childKey, new { inputs = "none" })}}{{B.User("decide", B.UserTask(officer))}}{{B.End()}}
            {{B.Flows("start", "prepare", "credit", "decide", "end")}}
            """));
        var r = await app.Start(loan, applicant, new { amount = 5_000_000_000 });
        var prepare = await app.OneTask(r.InstanceId, "prepare");
        await Task.Delay(LiveEvents.KartableWindow * 2); // nobody has a window open: the pushes go out at once
        var before = new[] { officer, credit1, credit2 }.ToDictionary(u => u, u => app.Live.Count(u, "kartable.changed"));
        await app.Complete(officer, prepare.Id);
        var assess = await app.OneTask(r.InstanceId, "assess");
        var child = assess.InstanceId;
        Assert.NotEqual(r.InstanceId, child);
        foreach (var u in before.Keys)
            await Raval.Tests.Ai.Wait.Until(() => app.Live.Count(u, "kartable.changed") > before[u], 5000, "every affected person is pushed");
        (HashSet<Guid> Instances, HashSet<Guid> Tasks) Named(Guid u)
        {
            var pushed = app.Live.Data(u, "kartable.changed").Skip(before[u]).ToList();
            Assert.All(pushed, d => Assert.False(d?["all"]?.GetValue<bool>() ?? false));
            return (pushed.SelectMany(d => d?["instances"]?.AsArray() ?? []).Select(x => x!.GetValue<Guid>()).ToHashSet(),
                pushed.SelectMany(d => d?["tasks"]?.AsArray() ?? []).Select(x => x!.GetValue<Guid>()).ToHashSet());
        }
        // the credit officers may not open the loan case: they hear of the credit case and its task only
        foreach (var credit in new[] { credit1, credit2 })
        {
            var (instances, tasks) = Named(credit);
            Assert.Equal([child], instances);
            Assert.Equal([assess.Id], tasks);
        }
        Assert.False(await app.WithScope(async sp =>
        {
            try { await sp.GetRequiredService<ProcessQueries>().Instance(Ctx(credit1), r.InstanceId, default); return true; }
            catch (ApiException e) when (e.Status == 404) { return false; }
        }));
        // the officer hears of their own step and case (their open pages refresh), not of the credit department's
        var mine = Named(officer);
        Assert.Contains(r.InstanceId, mine.Instances);
        Assert.Contains(prepare.Id, mine.Tasks);
        Assert.DoesNotContain(child, mine.Instances);
        Assert.DoesNotContain(assess.Id, mine.Tasks);
    }

    [DbFact]
    public async Task MembersOfARuleBasedCandidateGroupHearOfItsTasksAndOfAColleaguesClaim()
    {
        // a dynamic group: no rows in iam.group_members, a rule over the person's attributes decides who is in it; a static
        // group may hold it as a member group
        var team = Uniq("dyn_team");
        var member1 = await app.CreateUser(Uniq("dyn_m1"));
        var member2 = await app.CreateUser(Uniq("dyn_m2"));
        var outsider = await app.CreateUser(Uniq("dyn_out"));
        var starter = await app.CreateUser(Uniq("dyn_start"));
        await app.Database.Db.Exec("update iam.users set attributes = jsonb_build_object('team', @team::text) where id = any(@ids)",
            new { team, ids = new[] { member1, member2 } });
        var dyn = Guid.CreateVersion7();
        await app.Database.Db.Exec("insert into iam.groups (id, name, kind, rule) values (@dyn, @n, 'dynamic', @rule::jsonb)",
            new { dyn, n = Uniq("dyn_group"), rule = $$"""{"field":"user.attributes.team","op":"eq","value":"{{team}}"}""" });
        var outer = await app.CreateGroup(Uniq("dyn_outer"));
        await app.Database.Db.Exec("insert into iam.group_groups (parent_id, child_id) values (@outer, @dyn)", new { outer, dyn });
        app.Services.GetRequiredService<Raval.Core.Access.AccessService>().InvalidatePrincipals();
        foreach (var queue in new[] { dyn, outer })
        {
            var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("review", new { assignment = B.ToGroup(queue) })}}{{B.End()}}{{B.Flows("start", "review", "end")}}"""));
            await Task.Delay(LiveEvents.KartableWindow * 2);
            var before = new[] { member1, member2, outsider }.ToDictionary(u => u, u => app.Live.Count(u, "kartable.changed"));
            var r = await app.Start(p, starter);
            var task = await app.OneTask(r.InstanceId, "review");
            foreach (var m in new[] { member1, member2 })
            {
                // the task is in the member's group queue, and the member hears of it at once
                var items = (Paged<JsonObject>)await Q(q => q.Kartable(Ctx(m), new KartableQuery("group", null, null, null, null, null), default));
                Assert.Contains(items.Items, i => i["id"]?.GetValue<Guid>() == task.Id);
                await Raval.Tests.Ai.Wait.Until(() => app.Live.Count(m, "kartable.changed") > before[m], 5000, "a member hears of the new task in their queue");
                Assert.Contains(app.Live.Data(m, "kartable.changed").Skip(before[m]), d => d?["tasks"]?.AsArray().Any(x => x!.GetValue<Guid>() == task.Id) == true);
            }
            Assert.Equal(before[outsider], app.Live.Count(outsider, "kartable.changed"));
            // a colleague claims it: it leaves the other member's queue, and they hear of it
            await Task.Delay(LiveEvents.KartableWindow * 2);
            var beforeClaim = app.Live.Count(member2, "kartable.changed");
            await app.Engine(e => e.Claim(Ctx(member1), task.Id, default));
            await Raval.Tests.Ai.Wait.Until(() => app.Live.Count(member2, "kartable.changed") > beforeClaim, 5000, "the colleague hears of the claim");
            Assert.Contains(app.Live.Data(member2, "kartable.changed").Skip(beforeClaim), d => d?["tasks"]?.AsArray().Any(x => x!.GetValue<Guid>() == task.Id) == true);
            Assert.Equal(before[outsider], app.Live.Count(outsider, "kartable.changed"));
        }
    }

    [DbFact]
    public async Task ACancelledGroupTaskLeavesTheQueueOfEveryMember()
    {
        var members = new[] { await app.CreateUser(Uniq("cx_m1")), await app.CreateUser(Uniq("cx_m2")) };
        var group = await app.CreateGroup(Uniq("cx_group"), members);
        var starter = await app.CreateUser(Uniq("cx_start"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("review", new { assignment = B.ToGroup(group) })}}{{B.End()}}{{B.Flows("start", "review", "end")}}"""));
        var r = await app.Start(p, starter);
        var task = await app.OneTask(r.InstanceId, "review");
        await Task.Delay(LiveEvents.KartableWindow * 2);
        var before = members.ToDictionary(m => m, m => app.Live.Count(m, "kartable.changed"));
        // the case is cancelled while the task waits in the queue: nobody has claimed it
        var admin = await app.AdminId();
        await app.Engine(e => e.Cancel(Ctx(admin), r.InstanceId, null, default));
        foreach (var m in members)
        {
            await Raval.Tests.Ai.Wait.Until(() => app.Live.Count(m, "kartable.changed") > before[m], 5000, "a member's queue drops the cancelled task");
            Assert.Contains(app.Live.Data(m, "kartable.changed").Skip(before[m]), d => d?["tasks"]?.AsArray().Any(x => x!.GetValue<Guid>() == task.Id) == true);
        }
    }

    [DbFact]
    public async Task AssigneeSuggestionsLeaveOutTheHolder()
    {
        var holder = await app.CreateUser(Uniq("sg_holder"));
        var other = await app.CreateUser(Uniq("sg_other"));
        var init = await app.CreateUser(Uniq("sg_init"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("approve", new { assignment = new { rule = "variable", variable = "who" } })}}{{B.End()}}{{B.Flows("start", "approve", "end")}}
            """));
        // both did this step before
        foreach (var u in new[] { holder, other })
        {
            var past = await app.Start(p, init, new { who = u.ToString() });
            await app.Complete(u, (await app.OneTask(past.InstanceId)).Id);
        }
        var r = await app.Start(p, init, new { who = holder.ToString() });
        var t = await app.OneTask(r.InstanceId);
        var items = J(await app.WithScope<object>(async sp => await sp.GetRequiredService<ProcessAi>().SuggestAssignees(Ctx(holder), t.Id, default)))["items"]!.AsArray();
        var ids = items.Select(x => x!["userId"]!.GetValue<Guid>()).ToList();
        Assert.DoesNotContain(holder, ids); // forwarding to oneself is refused anyway
        Assert.Contains(other, ids);
    }

    [DbFact]
    public async Task CcOnlyFromOpenTasks()
    {
        var a = await app.CreateUser(Uniq("cco_a"));
        var b = await app.CreateUser(Uniq("cco_b"));
        var x = await app.CreateUser(Uniq("cco_x"));
        var p = await app.Deploy(TwoSteps(a, b));
        var r = await app.Start(p, a);
        var s1 = await app.OneTask(r.InstanceId, "s1");
        await app.Complete(a, s1.Id);
        // a former assignee cannot hand the case to someone else through a task that is done
        var e1 = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Cc(Ctx(a), s1.Id, new CcInput([x], null), default)));
        Assert.Equal(409, e1.Status);
        var s2 = await app.OneTask(r.InstanceId, "s2");
        await app.Complete(b, s2.Id);
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
        var e2 = await Assert.ThrowsAsync<ApiException>(() => app.Engine(e => e.Cc(Ctx(b), s2.Id, new CcInput([x], null), default)));
        Assert.Equal(409, e2.Status);
        Assert.False(await app.Database.Db.Scalar<bool>("select exists(select 1 from bpm.participants where instance_id = @id and user_id = @x)", new { id = r.InstanceId, x }));
        await Assert.ThrowsAsync<ApiException>(() => Q(q => q.TaskDetail(Ctx(x), s2.Id, default)));
    }

    [DbFact]
    public async Task ReturnToPreviousStepAndToInitiator()
    {
        var a = await app.CreateUser(Uniq("rt_a"));
        var b = await app.CreateUser(Uniq("rt_b"));
        var init = await app.CreateUser(Uniq("rt_i"));
        var p = await app.Deploy(TwoSteps(a, b));
        var r = await app.Start(p, init);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "s1")).Id);
        var s2 = await app.OneTask(r.InstanceId, "s2");
        await app.Engine(e => e.Return(ProcessTestApp.Ctx(b), s2.Id, new ReturnInput("previous", "مبلغ وام اشتباه است"), default));
        Assert.Equal("returned", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @id", new { id = s2.Id }));
        var back = await app.OneTask(r.InstanceId, "s1");
        Assert.Equal(a, back.AssigneeId);
        Assert.Equal("مبلغ وام اشتباه است", back.ReturnInfo!["reason"]!.GetValue<string>());
        await app.Complete(a, back.Id);
        var again = await app.OneTask(r.InstanceId, "s2");
        Assert.Equal(b, again.AssigneeId);

        // back to the initiator: a rework task; resubmitting returns to the same person and step
        await app.Engine(e => e.Return(ProcessTestApp.Ctx(b), again.Id, new ReturnInput("initiator", "مدرک شناسایی پیوست نشده"), default));
        var rework = Assert.Single(await app.OpenTasks(r.InstanceId));
        Assert.Equal("rework", rework.Kind);
        Assert.Equal(init, rework.AssigneeId);
        await app.Complete(init, rework.Id, "resubmit", new { note = "پیوست شد" });
        var resumed = await app.OneTask(r.InstanceId, "s2");
        Assert.Equal(b, resumed.AssigneeId);
        // withdraw ends the case
        await app.Engine(e => e.Return(ProcessTestApp.Ctx(b), resumed.Id, new ReturnInput("initiator", "دوباره ناقص"), default));
        var rework2 = Assert.Single(await app.OpenTasks(r.InstanceId));
        await app.Complete(init, rework2.Id, "withdraw");
        Assert.Equal("cancelled", (await app.Instance(r.InstanceId)).Status);
        // a timeline exists for the case page, with the initiator's corrections in it
        var timeline = await Q(q => q.Timeline(r.InstanceId, default));
        Assert.Contains(timeline, x => x["action"]?.GetValue<string>() == "return");
        var resubmitted = Assert.Single(timeline, x => x["taskId"]?.GetValue<Guid>() == rework.Id);
        Assert.Equal("resubmit", resubmitted["outcome"]!.GetValue<string>());
        Assert.Equal("activity", resubmitted["type"]!.GetValue<string>());
        Assert.NotNull(resubmitted["actorName"]);
        var i1 = timeline.FindIndex(x => x["taskId"]?.GetValue<Guid>() == rework.Id);
        var i2 = timeline.FindIndex(x => x["type"]!.GetValue<string>() == "activity" && x["taskId"]?.GetValue<Guid>() == resumed.Id);
        Assert.True(i1 < i2, "the resubmission comes before the step it sent the case back to");
        Assert.Equal("withdraw", Assert.Single(timeline, x => x["taskId"]?.GetValue<Guid>() == rework2.Id)["outcome"]!.GetValue<string>());

        // the labels of outcomes come with their keys (the step's own outcomes, and the engine's: returned, cancelled …)
        Assert.Equal("ارسال دوباره", resubmitted["outcomeLabel"]!.GetValue<string>());
        Assert.Contains(timeline, x => x["outcome"]?.GetValue<string>() == "done" && x["outcomeLabel"]?.GetValue<string>() == "انجام شد");
        Assert.Contains(timeline, x => x["outcome"]?.GetValue<string>() == "returned" && x["outcomeLabel"]?.GetValue<string>() == "برگشت‌خورده");
        var detail = J(await Q(q => q.InstanceDetail(Ctx(init), r.InstanceId, default)));
        Assert.Contains(detail["tasks"]!.AsArray(), x => x!["outcome"]?.GetValue<string>() == "resubmit" && x["outcomeLabel"]?.GetValue<string>() == "ارسال دوباره");
        var done = (Paged<JsonObject>)await Q(q => q.Kartable(Ctx(a), new KartableQuery("done", null, null, null, null, null), default));
        Assert.Contains(done.Items, x => x["outcome"]?.GetValue<string>() == "done" && x["outcomeLabel"]?.GetValue<string>() == "انجام شد");
        Assert.Equal("انجام شد", J(await Q(q => q.TaskDetail(Ctx(a), back.Id, default)))["task"]!["outcomeLabel"]!.GetValue<string>());
    }

    [DbFact]
    public async Task ReturnToPreviousNeverStrandsATokenAtAParallelJoin()
    {
        var a = await app.CreateUser(Uniq("rj_a"));
        var b = await app.CreateUser(Uniq("rj_b"));
        var c = await app.CreateUser(Uniq("rj_c"));
        var d = await app.CreateUser(Uniq("rj_d"));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("A", B.UserTask(a))}}{{B.And("split")}}{{B.User("B", B.UserTask(b))}}{{B.User("C", B.UserTask(c))}}{{B.And("join")}}
            {{B.User("D", B.UserTask(d))}}{{B.End()}}
            {{B.Flows("start", "A", "split")}}{{B.Flows("split", "B", "join")}}{{B.Flows("split", "C", "join")}}{{B.Flows("join", "D", "end")}}
            """));
        var r = await app.Start(p, a);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "A")).Id);
        await app.Complete(b, (await app.OneTask(r.InstanceId, "B")).Id);
        await app.Complete(c, (await app.OneTask(r.InstanceId, "C")).Id);
        var dTask = await app.OneTask(r.InstanceId, "D");
        // the previous step (C) is inside a branch that has joined: redone, it would wait at the join forever
        Assert.False(J(await Q(q => q.TaskDetail(Ctx(d), dTask.Id, default)))["actions"]!["returnPrevious"]!.GetValue<bool>());
        var e = await Assert.ThrowsAsync<ApiException>(() => app.Engine(x => x.Return(Ctx(d), dTask.Id, new ReturnInput("previous", "دوباره بررسی شود"), default)));
        Assert.Equal(409, e.Status);
        Assert.Equal("open", (await app.OneTask(r.InstanceId, "D")).Status);

        // before the split is fine: the split starts both branches again and the join gets both
        var q = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("A", B.UserTask(a))}}{{B.And("split")}}{{B.Script("s1", "vars.x = 1;")}}{{B.Script("s2", "vars.y = 2;")}}{{B.And("join")}}
            {{B.User("D", B.UserTask(d))}}{{B.End()}}
            {{B.Flows("start", "A", "split")}}{{B.Flows("split", "s1", "join")}}{{B.Flows("split", "s2", "join")}}{{B.Flows("join", "D", "end")}}
            """));
        var r2 = await app.Start(q, a);
        await app.Complete(a, (await app.OneTask(r2.InstanceId, "A")).Id);
        var d2 = await app.OneTask(r2.InstanceId, "D");
        Assert.True(J(await Q(q => q.TaskDetail(Ctx(d), d2.Id, default)))["actions"]!["returnPrevious"]!.GetValue<bool>());
        await app.Engine(x => x.Return(Ctx(d), d2.Id, new ReturnInput("previous", "مبلغ اشتباه است"), default));
        await app.Complete(a, (await app.OneTask(r2.InstanceId, "A")).Id);
        Assert.NotNull(await app.OneTask(r2.InstanceId, "D"));
    }

    [DbFact]
    public async Task ReworkKeepsTheInitiatorsFieldStates()
    {
        var credit = await app.CreateUser(Uniq("rw_credit"));
        var head = await app.CreateUser(Uniq("rw_head"));
        var init = await app.CreateUser(Uniq("rw_init"));
        var formKey = Uniq("rwform");
        app.Forms.AddForm(formKey, ("amount", "مبلغ", "number", true, false), ("approvedLimit", "سقف مصوب", "number", false, false),
            ("riskGrade", "درجهٔ ریسک", "text", false, false), ("channel", "کانال", "hidden", false, false));
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start("start", new { form = new { key = formKey }, fieldStates = new { approvedLimit = "readonly", riskGrade = "readonly" } })}}
            {{B.User("credit", B.UserTask(credit, new { form = new { key = formKey }, defaultFieldState = "readonly", fieldStates = new { approvedLimit = "editable", riskGrade = "editable" } }))}}
            {{B.User("head", B.UserTask(head, new { form = new { key = formKey }, defaultFieldState = "readonly", approval = true }))}}
            {{B.End()}}{{B.Flows("start", "credit", "head", "end")}}
            """));
        var r = await app.Start(p, init, new { amount = 1000, channel = "branch" });
        await app.Complete(credit, (await app.OneTask(r.InstanceId, "credit")).Id, data: new { approvedLimit = 500, riskGrade = "B" });
        var h = await app.OneTask(r.InstanceId, "head");
        await app.Engine(e => e.Return(Ctx(head), h.Id, new ReturnInput("initiator", "فیش حقوقی را پیوست کنید"), default));
        var rework = Assert.Single(await app.OpenTasks(r.InstanceId));
        Assert.Equal("readonly", rework.FieldStates!["approvedLimit"]!.GetValue<string>());
        var page = J(await Q(q => q.TaskDetail(Ctx(init), rework.Id, default)));
        Assert.Equal("readonly", page["form"]!["fieldStates"]!["riskGrade"]!.GetValue<string>());

        // the initiator corrects what she entered, nothing the credit step decided, and no hidden field
        await app.Complete(init, rework.Id, "resubmit", new { amount = 2000, approvedLimit = 5_000_000_000, riskGrade = "A", channel = "forged" });
        var record = app.Forms.Saves.Last().Data;
        Assert.Equal(2000, record["amount"]!.GetValue<long>());
        Assert.Equal(500, record["approvedLimit"]!.GetValue<long>());
        Assert.Equal("B", record["riskGrade"]!.GetValue<string>());
        Assert.Null(record["channel"]); // hidden fields are never written by people (the forms module trusts what the engine saves)
        Assert.Equal(head, (await app.OneTask(r.InstanceId, "head")).AssigneeId);
    }

    private static Raval.Core.Auth.UserContext Ctx(Guid id) => ProcessTestApp.Ctx(id);

    [DbFact]
    public async Task TaskFormDataIsMaskedAndTrimmedForTheReader()
    {
        var branch = await app.CreateUser(Uniq("rd_branch"));
        var init = await app.CreateUser(Uniq("rd_init"));
        var colleague = await app.CreateUser(Uniq("rd_cc"));
        var auditor = await app.CreateUser(Uniq("rd_aud"));
        var formKey = Uniq("rdform");
        app.Forms.AddForm(formKey, ("amount", "مبلغ", "number", false, false), ("nationalCode", "کد ملی", "text", false, true), ("riskScore", "امتیاز ریسک", "text", false, false));
        app.Forms.ViewsSensitive = who => who.IsSystem || who.User?.Id == auditor;
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start("start", new { form = new { key = formKey } })}}
                {{B.User("branch", B.UserTask(branch, new { form = new { key = formKey }, fieldStates = new { riskScore = "hidden" } }))}}
                {{B.End()}}{{B.Flows("start", "branch", "end")}}
                """));
            var r = await app.Start(p, init, new { amount = 100, nationalCode = "0012345679", riskScore = "high" });
            var t = await app.OneTask(r.InstanceId, "branch");
            await app.Engine(e => e.Cc(Ctx(branch), t.Id, new CcInput([colleague, auditor], null), default));
            foreach (var reader in new[] { branch, colleague })
            {
                var data = J(await Q(q => q.TaskDetail(Ctx(reader), t.Id, default)))["form"]!["data"]!;
                Assert.Equal("••••5679", data["nationalCode"]!.GetValue<string>()); // as on the record page without ViewSensitive
                Assert.Null(data["riskScore"]); // hidden in this step: not sent at all
                Assert.Equal(100, data["amount"]!.GetValue<long>());
            }
            Assert.Equal("0012345679", J(await Q(q => q.TaskDetail(Ctx(auditor), t.Id, default)))["form"]!["data"]!["nationalCode"]!.GetValue<string>());
            // the holder sends the page back as shown: the masked value does not overwrite the real one
            await app.Complete(branch, t.Id, data: new { amount = 150, nationalCode = "••••5679" });
            var record = app.Forms.Saves.Last().Data;
            Assert.Equal("0012345679", record["nationalCode"]!.GetValue<string>());
            Assert.Equal(150, record["amount"]!.GetValue<long>());
            Assert.Equal("high", record["riskScore"]!.GetValue<string>());
        }
        finally { app.Forms.ViewsSensitive = who => who.IsSystem; }
    }

    [DbFact]
    public async Task WithdrawingInsideACalledProcessEndsTheWholeCase()
    {
        var approver = await app.CreateUser(Uniq("wd_appr"));
        var init = await app.CreateUser(Uniq("wd_init"));
        var childKey = Uniq("wdchild").ToLowerInvariant();
        await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("approve", B.UserTask(approver))}}{{B.End()}}{{B.Flows("start", "approve", "end")}}"""), childKey);
        var parent = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.Call("call", childKey)}}{{B.User("after", B.UserTask(approver))}}{{B.End()}}{{B.Flows("start", "call", "after", "end")}}
            """));
        var r = await app.Start(parent, init);
        var t = await app.OneTask(r.InstanceId, "approve");
        Assert.NotEqual(r.InstanceId, t.InstanceId);
        await app.Engine(e => e.Return(Ctx(approver), t.Id, new ReturnInput("initiator", "مدارک ناقص است"), default));
        var rework = Assert.Single(await app.OpenTasks(r.InstanceId));
        Assert.Equal(init, rework.AssigneeId);
        await app.Complete(init, rework.Id, "withdraw");
        Assert.Equal("cancelled", (await app.Instance(t.InstanceId)).Status);
        Assert.Equal("cancelled", (await app.Instance(r.InstanceId)).Status); // not active at the call activity forever
        Assert.Empty(await app.OpenTasks(r.InstanceId));
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.tokens where instance_id = @id and status in ('active', 'waiting')", new { id = r.InstanceId }));
    }

    [DbFact]
    public async Task BusinessTimeDueDatesAndAwaitingInformationPausesTheSla()
    {
        var a = await app.CreateUser(Uniq("sla_a"));
        var init = await app.CreateUser(Uniq("sla_i"));
        // "now" = Wednesday 10:00 Tehran of a week without holidays, frozen: the arithmetic below is exact to the second
        app.FreezeAt(new DateTime(2026, 11, 4, 10, 0, 0));
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new { due = new { duration = "P1D", businessTime = true, warnBefore = "PT2H" } }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            var due = Jalali.ToTehran(t.DueAt!.Value);
            Assert.Equal(DayOfWeek.Saturday, due.DayOfWeek); // Thursday and Friday are not working days
            Assert.Equal((10, 0), (due.Hour, due.Minute));
            var warn = Jalali.ToTehran(t.WarnAt!.Value);
            Assert.Equal((8, 0), (warn.Hour, warn.Minute));

            // one working hour later the assignee asks the initiator for information: the clock stops
            await app.RunJobs(TimeSpan.FromHours(1));
            await app.Engine(e => e.RequestInfo(ProcessTestApp.Ctx(a), t.Id, new InfoInput("initiator", "لطفاً فیش حقوقی را بفرستید"), default));
            var paused = await app.Database.Db.One<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where id = @id", new { id = t.Id });
            Assert.NotNull(paused);
            Assert.Equal("waiting", paused.Status);
            Assert.Equal(7 * 3600, paused.SlaRemainingSeconds); // 8 working hours minus the one used
            Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from core.jobs where status = 'queued' and dedupe_key like @k", new { k = $"bpm:sla:{t.Id}:%" }));
            await Assert.ThrowsAsync<ApiException>(() => app.Complete(a, t.Id));
            var info = (await app.OpenTasks(r.InstanceId)).Single(x => x.Kind == "info");
            Assert.Equal(init, info.AssigneeId);
            // the answer comes three calendar days later (Saturday 09:00 → resumes with 7 h left)
            app.FreezeAt(new DateTime(2026, 11, 7, 9, 0, 0));
            await app.Complete(init, info.Id, "answer", comment: "فیش پیوست شد");
            var resumed = await app.Database.Db.One<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where id = @id", new { id = t.Id });
            Assert.NotNull(resumed);
            Assert.Equal("open", resumed.Status);
            var newDue = Jalali.ToTehran(resumed.DueAt!.Value);
            Assert.Equal(DayOfWeek.Sunday, newDue.DayOfWeek); // 6.5 h on Saturday, the last half hour on Sunday
            Assert.Equal((8, 0, 0), (newDue.Hour, newDue.Minute, newDue.Second));
            Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from bpm.comments where task_id = @id and body like '%فیش پیوست شد%')", new { id = t.Id }));
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task SlaBreachRemindersAndEscalation()
    {
        var unit = await app.CreateUnit("واحد تشدید");
        var boss = await app.CreateUser(Uniq("esc_boss"), orgUnitId: unit);
        var a = await app.CreateUser(Uniq("esc_a"), orgUnitId: unit, managerId: boss);
        var init = await app.CreateUser(Uniq("esc_i"));
        app.Clock.Frozen = DateTime.UtcNow;
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}
                {{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "PT2H", businessTime = false },
                    reminders = new[] { new { after = "PT30M", businessTime = false, repeat = "PT30M", times = 2 } },
                    escalation = new { after = "PT3H", businessTime = false, action = "reassign" },
                }))}}
                {{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            await app.RunJobs(TimeSpan.FromMinutes(31));
            await app.RunJobs(TimeSpan.FromMinutes(31));
            Assert.Equal(2, await app.Database.Db.Scalar<long>("select count(*) from core.notifications where user_id = @a and kind = 'task.reminder'", new { a }));
            await app.RunJobs(TimeSpan.FromMinutes(70));
            Assert.Equal("breached", await app.Database.Db.Scalar<string>("select sla_status from bpm.tasks where id = @id", new { id = t.Id }));
            Assert.Equal("breached", (await app.Instance(r.InstanceId)).SlaStatus);
            Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.notifications where user_id = @a and kind = 'task.overdue')", new { a }));
            await app.RunJobs(TimeSpan.FromHours(1));
            var escalated = await app.OneTask(r.InstanceId);
            Assert.Equal(boss, escalated.AssigneeId);
            Assert.Equal(1, escalated.EscalationLevel);
            Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from bpm.task_actions where task_id = @id and action = 'escalate')", new { id = t.Id }));
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task AQueuedTasksDeadlineNoticesReachItsQueue()
    {
        // an approval waiting in a group's queue: its at-risk, overdue and reminder notices are for the members who may pick
        // it up — not for nobody, and not for the initiator, a member maker-checker keeps from it
        var m1 = await app.CreateUser(Uniq("slq_m1"));
        var m2 = await app.CreateUser(Uniq("slq_m2"));
        var maker = await app.CreateUser(Uniq("slq_maker"));
        var g = await app.CreateGroup(Uniq("slq_g"), m1, m2, maker);
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", new { assignment = B.ToGroup(g), approval = true, due = new { duration = "PT4H", businessTime = false },
                    reminders = new[] { new { after = "PT1H", businessTime = false } } })}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            async Task<List<string>> Told(Guid u, Guid taskId) => [.. await app.Database.Db.Query<string>("""
                select kind from core.notifications where user_id = @u and link = @l and kind in ('task.at_risk', 'task.overdue', 'task.reminder') order by kind
                """, new { u, l = $"/tasks/{taskId}" })];
            var r = await app.Start(p, maker);
            var t = await app.OneTask(r.InstanceId);
            Assert.Null(t.AssigneeId);
            await app.RunJobs(TimeSpan.FromHours(5));
            Assert.Equal("breached", (await app.OneTask(r.InstanceId)).SlaStatus);
            foreach (var m in new[] { m1, m2 }) Assert.Equal(["task.at_risk", "task.overdue", "task.reminder"], await Told(m, t.Id));
            Assert.Empty(await Told(maker, t.Id));

            // once a member picked it up, it is theirs: only they hear of it
            var r2 = await app.Start(p, maker);
            var t2 = await app.OneTask(r2.InstanceId);
            await app.Engine(e => e.Claim(Ctx(m1), t2.Id, default));
            await app.RunJobs(TimeSpan.FromHours(5));
            Assert.Equal(["task.at_risk", "task.overdue", "task.reminder"], await Told(m1, t2.Id));
            Assert.Empty(await Told(m2, t2.Id));
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task AnEscalationThatNamesNobodyReachesTheManagerOfTheQueueATaskWaitsIn()
    {
        // nobody has taken the task from the group's queue: with «queueManager», «the holder's manager» is the manager its people share, not the
        // manager of whoever started the case, who has nothing to do with their being late; people of different managers have no one manager, and
        // the initiator's hears, as for a level without it
        var (theirs, starters) = (await app.CreateUser(Uniq("qm_boss")), await app.CreateUser(Uniq("qm_iboss")));
        async Task<Guid> Under(Guid manager) => await app.CreateUser(Uniq("qm_u"), managerId: manager);
        var init = await Under(starters);
        var one = await app.CreateGroup(Uniq("qm_g"), await Under(theirs), await Under(theirs), await Under(starters));
        var mixed = await app.CreateGroup(Uniq("qm_m"), await Under(theirs), await Under(starters), await Under(await app.CreateUser(Uniq("qm_other"))));
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            async Task<List<Guid>> Reached(Guid group, bool queueManager = true)
            {
                var p = await app.Deploy(B.Doc($$"""
                    {{B.Start()}}{{B.User("s1", new { assignment = B.ToGroup(group), due = new { duration = "PT2H", businessTime = false }, escalations = new[] { new { on = "deadline", action = "notify", queueManager } } })}}
                    {{B.End()}}{{B.Flows("start", "s1", "end")}}
                    """));
                var t = await app.OneTask((await app.Start(p, init)).InstanceId);
                await app.RunJobs(TimeSpan.FromHours(3));
                return [.. await app.Database.Db.Query<Guid>("select user_id from core.notifications where kind = 'task.escalated' and link = @l", new { l = $"/tasks/{t.Id}" })];
            }
            Assert.Equal([theirs], await Reached(one));
            Assert.Equal([starters], await Reached(mixed));
            Assert.Equal([starters], await Reached(one, queueManager: false));
        }
        finally { app.Clock.Reset(); }
    }

    /// <summary>
    /// «queueManager» is decided over the whole queue: the manager more than half of its active people share, however many
    /// they are and in whatever order they are named — not the manager of most of the first twenty; with no such manager,
    /// the initiator's. «11b 14a»: eleven people under b, then fourteen under a; «-»: people who have left since the step
    /// was queued.
    /// </summary>
    [Raval.Tests.Core.DbTheory]
    [InlineData("11b 14a", "a")]
    [InlineData("14a 11b", "a")]
    [InlineData("10b 11a", "a")]
    [InlineData("9b 11a 2b", "initiator's")]
    [InlineData("3b 4a-", "b")]
    public async Task AnEscalationReachesTheManagerMoreThanHalfOfTheWholeQueueShare(string queue, string reached)
    {
        var (a, b, starters) = (await app.CreateUser(Uniq("qw_a")), await app.CreateUser(Uniq("qw_b")), await app.CreateUser(Uniq("qw_iboss")));
        var init = await app.CreateUser(Uniq("qw_i"), managerId: starters);
        var (members, gone) = (new List<Guid>(), new List<Guid>());
        foreach (var part in queue.Split(' '))
        {
            var left = part.EndsWith('-');
            var (count, manager) = (int.Parse(part.TrimEnd('-')[..^1]), part.TrimEnd('-')[^1] == 'a' ? a : b);
            for (var i = 0; i < count; i++)
            {
                members.Add(await app.CreateUser(Uniq("qw_u"), managerId: manager));
                if (left) gone.Add(members[^1]);
            }
        }
        app.Clock.Frozen = new DateTime(2026, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", new { assignment = B.ToUsers([.. members]), due = new { duration = "PT2H", businessTime = false },
                    escalations = new[] { new { on = "deadline", action = "reassign", queueManager = true } } })}}
                {{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var t = await app.OneTask((await app.Start(p, init)).InstanceId);
            Assert.Null(t.AssigneeId);
            await app.Database.Db.Exec("update iam.users set status = 'disabled' where id = any(@gone)", new { gone = gone.ToArray() });
            await app.RunJobs(TimeSpan.FromHours(3));
            Assert.Equal(reached switch { "a" => a, "b" => b, _ => starters }, (await app.OneTask(t.InstanceId)).AssigneeId);
        }
        finally
        {
            app.Clock.Reset();
            await app.Database.Db.Exec("update iam.users set status = 'active' where id = any(@gone)", new { gone = gone.ToArray() });
        }
    }

    /// <summary>
    /// A queue of listed people and a group: everyone in it counts, whichever part of the queue they are in and in whatever
    /// order the database reads a group's people — eleven listed under b and a group of fourteen under a reach a, as do
    /// fourteen listed under a and a group of eleven under b, and a group alone of both, its people made in either order.
    /// </summary>
    [DbFact]
    public async Task AnEscalationReachesTheManagerMostOfTheQueueShareWhicheverPartOfItTheyAreIn()
    {
        var (a, b) = (await app.CreateUser(Uniq("qo_a")), await app.CreateUser(Uniq("qo_b")));
        var init = await app.CreateUser(Uniq("qo_i"), managerId: await app.CreateUser(Uniq("qo_iboss")));
        app.Clock.Frozen = new DateTime(2026, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            async Task<List<Guid>> People(Guid manager, int count)
            {
                var people = new List<Guid>();
                for (var i = 0; i < count; i++) people.Add(await app.CreateUser(Uniq("qo_u"), managerId: manager));
                return people;
            }
            async Task<Guid?> Reached(List<Guid> listed, params List<Guid>[] groups)
            {
                var principals = listed.Select(u => new { type = "user", id = u }).ToList();
                foreach (var members in groups) principals.Add(new { type = "group", id = await app.CreateGroup(Uniq("qo_g"), [.. members]) });
                var p = await app.Deploy(B.Doc($$"""
                    {{B.Start()}}{{B.User("s1", new { assignment = new { rule = "candidates", principals }, due = new { duration = "PT2H", businessTime = false },
                        escalations = new[] { new { on = "deadline", action = "reassign", queueManager = true } } })}}
                    {{B.End()}}{{B.Flows("start", "s1", "end")}}
                    """));
                var t = await app.OneTask((await app.Start(p, init)).InstanceId);
                await app.RunJobs(TimeSpan.FromHours(3));
                return (await app.OneTask(t.InstanceId)).AssigneeId;
            }
            Assert.Equal(a, await Reached(await People(b, 11), await People(a, 14)));
            Assert.Equal(a, await Reached(await People(a, 14), await People(b, 11)));
            var bFirst = (await People(b, 11)).Concat(await People(a, 14)).ToList();
            Assert.Equal(a, await Reached([], bFirst));
            var aFirst = (await People(a, 14)).Concat(await People(b, 11)).ToList();
            Assert.Equal(a, await Reached([], aFirst));
        }
        finally { app.Clock.Reset(); }
    }

    /// <summary>
    /// An approval waiting in the queue of people the initiator manages: the queue's manager is the initiator, whom
    /// maker-checker keeps from it — the level goes on to the manager above them, who may take it, and says so, instead of
    /// only telling the initiator; a level that notifies tells that manager. With nobody above the initiator, they are only
    /// told, and their out-of-office deputy is not handed the step in their place.
    /// </summary>
    [DbFact]
    public async Task AnEscalationOfAnApprovalQueuedUnderTheInitiatorReachesSomeoneWhoMayTakeIt()
    {
        var top = await app.CreateUser(Uniq("mc_top"));
        var init = await app.CreateUser(Uniq("mc_i"), managerId: top);
        var alone = await app.CreateUser(Uniq("mc_alone"));
        app.Clock.Frozen = new DateTime(2026, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            async Task<(Guid Task, Guid? Assignee, List<Guid> Told, string? Note)> Late(Guid starter, string action)
            {
                var g = await app.CreateGroup(Uniq("mc_g"), await app.CreateUser(Uniq("mc_u"), managerId: starter), await app.CreateUser(Uniq("mc_u"), managerId: starter),
                    await app.CreateUser(Uniq("mc_u"), managerId: starter));
                var p = await app.Deploy(B.Doc($$"""
                    {{B.Start()}}{{B.User("s1", new { assignment = B.ToGroup(g), approval = true, due = new { duration = "PT2H", businessTime = false },
                        escalations = new[] { new { on = "deadline", action, queueManager = true } } })}}
                    {{B.End()}}{{B.Flows("start", "s1", "end")}}
                    """));
                var t = await app.OneTask((await app.Start(p, starter)).InstanceId);
                await app.RunJobs(TimeSpan.FromHours(3));
                return (t.Id, (await app.OneTask(t.InstanceId)).AssigneeId,
                    [.. await app.Database.Db.Query<Guid>("select user_id from core.notifications where kind = 'task.escalated' and link = @l", new { l = $"/tasks/{t.Id}" })],
                    await app.Database.Db.Scalar<string?>("select note from bpm.task_actions where task_id = @id and action = 'escalate'", new { id = t.Id }));
            }
            var handed = await Late(init, "reassign");
            Assert.Equal(top, handed.Assignee);
            Assert.Equal([top], handed.Told);
            Assert.Contains("چهار چشم", handed.Note);
            Assert.Contains("مدیر بالاتر", handed.Note);
            var told = await Late(init, "notify");
            Assert.Null(told.Assignee);
            Assert.Equal([top], told.Told);
            // nobody above the initiator: they are only told — not their deputy, who would act for them on the step
            await app.Delegate(alone, await app.CreateUser(Uniq("mc_dep")));
            var only = await Late(alone, "reassign");
            Assert.Null(only.Assignee);
            Assert.Equal([alone], only.Told);
            Assert.Contains("فقط اعلان شد", only.Note);
        }
        finally { app.Clock.Reset(); }
    }

    /// <summary>
    /// The same for a level without «queueManager»: an approval held by someone the initiator manages escalates to the
    /// holder's manager — the initiator, whom maker-checker keeps from it — and goes on to the manager above them.
    /// </summary>
    [DbFact]
    public async Task AnApprovalsEscalationPassesOverTheInitiatorForTheManagerAboveThem()
    {
        var top = await app.CreateUser(Uniq("mh_top"));
        var init = await app.CreateUser(Uniq("mh_i"), managerId: top);
        var holder = await app.CreateUser(Uniq("mh_h"), managerId: init);
        app.Clock.Frozen = new DateTime(2026, 11, 2, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", new { assignment = B.ToUser(holder), approval = true, due = new { duration = "PT2H", businessTime = false },
                    escalations = new[] { new { on = "deadline", action = "reassign" } } })}}
                {{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var t = await app.OneTask((await app.Start(p, init)).InstanceId);
            Assert.Equal(holder, t.AssigneeId);
            await app.RunJobs(TimeSpan.FromHours(3));
            Assert.Equal(top, (await app.OneTask(t.InstanceId)).AssigneeId);
            Assert.Equal([top], await app.Database.Db.Query<Guid>("select user_id from core.notifications where kind = 'task.escalated' and link = @l", new { l = $"/tasks/{t.Id}" }));
            Assert.Contains("چهار چشم", await app.Database.Db.Scalar<string>("select note from bpm.task_actions where task_id = @id and action = 'escalate'", new { id = t.Id }));
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task AnEscalationToARoleReachesEveryHolderAndHandsTheTaskToTheirQueue()
    {
        // two people hold «رئیس شعبه» in the branch: an escalation to the role is for both of them, not for nobody
        var branch = await app.CreateUnit("شعبهٔ تشدید", kind: "branch");
        var role = await app.CreateRole(Uniq("esc_head"), "رئیس شعبه");
        var h1 = await app.CreateUser(Uniq("esc_h1"), orgUnitId: branch);
        var h2 = await app.CreateUser(Uniq("esc_h2"), orgUnitId: branch);
        await app.GiveRole(h1, role, branch);
        await app.GiveRole(h2, role, branch);
        var a = await app.CreateUser(Uniq("esc_ra"), orgUnitId: branch);
        var init = await app.CreateUser(Uniq("esc_ri"));
        var heads = new { rule = "roleInUnit", roleId = role, unitFrom = "fixed", unitId = branch };
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "PT2H", businessTime = false },
                    escalations = new object[]
                    {
                        new { label = "سطح ۱: رؤسای شعبه", after = "PT1H", businessTime = false, action = "notify", to = heads },
                        new { label = "سطح ۲: صف رؤسای شعبه", after = "PT3H", businessTime = false, action = "reassign", to = heads },
                    },
                }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            Task<bool> Escalated(Guid u) => app.Database.Db.Scalar<bool>(
                "select exists(select 1 from core.notifications where user_id = @u and kind = 'task.escalated' and link = @l)", new { u, l = $"/tasks/{t.Id}" });

            await app.RunJobs(TimeSpan.FromMinutes(61));
            Assert.True(await Escalated(h1));
            Assert.True(await Escalated(h2));
            Assert.Equal(a, (await app.OneTask(r.InstanceId)).AssigneeId); // a notification leaves the task where it is

            // an hour past the deadline the task leaves its assignee for the holders' shared queue
            await app.RunJobs(TimeSpan.FromHours(2));
            var queued = await app.OneTask(r.InstanceId);
            Assert.Null(queued.AssigneeId);
            Assert.Contains($"{role}:{branch}", queued.CandidateRoleKeys);
            Assert.Equal(2, queued.EscalationLevel);
            var inQueue = (Paged<JsonObject>)await Q(q => q.Kartable(Ctx(h2), new KartableQuery("group", null, null, null, null, null), default));
            Assert.Contains(inQueue.Items, i => i["id"]!.GetValue<Guid>() == t.Id);
            Assert.True(await app.Database.Db.Scalar<bool>(
                "select exists(select 1 from core.notifications where user_id = @a and kind = 'task.escalated' and link = @l)", new { a, l = $"/tasks/{t.Id}" }) is false);
            await app.Complete(h1, t.Id);
            Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);

            // each level is in the case history and the audit log under its label, with whom it went to
            var history = (await app.Database.Db.Query<(string Label, string Action, string Targets)>("""
                select data->>'label', data->>'action', data->>'targetName' from bpm.task_actions where task_id = @id and action = 'escalate' order by created_at
                """, new { id = t.Id })).ToList();
            Assert.Equal(["سطح ۱: رؤسای شعبه", "سطح ۲: صف رؤسای شعبه"], history.Select(h => h.Label));
            Assert.Equal(["notify", "reassign"], history.Select(h => h.Action));
            Assert.All(history, h => Assert.Contains("رئیس شعبه", h.Targets));
            var audited = (await app.Database.Db.Query<string>(
                "select details->>'label' from core.audit_log where action = 'process.task_escalated' and object_id = @id order by id", new { id = t.Id.ToString() })).ToList();
            Assert.Equal(["سطح ۱: رؤسای شعبه", "سطح ۲: صف رؤسای شعبه"], audited);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task WhomANotifyEscalationTellsCanOpenTheTaskItLinksTo()
    {
        // the branch head an escalation tells holds no task of the case and no right on the process: the notice's link
        // must still open (the task, read-only, and its case) — a notice never points at something its reader cannot see
        var branch = await app.CreateUnit("شعبهٔ اعلان", kind: "branch");
        var role = await app.CreateRole(Uniq("esc_nh"), "رئیس شعبهٔ اعلان");
        var head = await app.CreateUser(Uniq("esc_nh1"), orgUnitId: branch);
        await app.GiveRole(head, role, branch);
        var a = await app.CreateUser(Uniq("esc_na"), orgUnitId: branch);
        var init = await app.CreateUser(Uniq("esc_ni"));
        var outsider = await app.CreateUser(Uniq("esc_no"), orgUnitId: branch);
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "PT2H", businessTime = false },
                    escalations = new object[] { new { label = "سطح ۱", after = "PT1H", businessTime = false, action = "notify",
                        to = new { rule = "roleInUnit", roleId = role, unitFrom = "fixed", unitId = branch } } },
                }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => Q(q => q.TaskDetail(Ctx(head), t.Id, default)))).Status);

            await app.RunJobs(TimeSpan.FromMinutes(61));
            Assert.True(await app.Database.Db.Scalar<bool>(
                "select exists(select 1 from core.notifications where user_id = @head and kind = 'task.escalated' and link = @l)", new { head, l = $"/tasks/{t.Id}" }));
            var page = J(await Q(q => q.TaskDetail(Ctx(head), t.Id, default)));
            Assert.False(page["canAct"]!.GetValue<bool>()); // told about it, not given it
            Assert.Equal(a, (await app.OneTask(r.InstanceId)).AssigneeId);
            Assert.Equal(r.InstanceId, J(await Q(q => q.InstanceDetail(Ctx(head), r.InstanceId, default)))["instance"]!["id"]!.GetValue<Guid>());
            // nobody the escalation did not tell is let in
            Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => Q(q => q.TaskDetail(Ctx(outsider), t.Id, default)))).Status);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task DueDatesComeFromAnExpressionOrADecisionTableInWorkingTime()
    {
        var a = await app.CreateUser(Uniq("dx_a"));
        var init = await app.CreateUser(Uniq("dx_i"));
        var key = Uniq("sla");
        await app.WithScope(async sp =>
        {
            await sp.GetRequiredService<ProcessDefinitions>().CreateDecision(Ctx(await app.AdminId()), new DecisionInput(Raval.Core.Seed.Seeder.DefaultWorkspaceId, key,
                "مهلت بررسی به تفکیک محصول", null, new Raval.Modules.Bpm.Dmn.DecisionDefinition
                {
                    HitPolicy = "FIRST",
                    Inputs = [new() { Id = "product", Expression = "product", Type = "string" }],
                    Outputs = [new() { Id = "deadline", Name = "deadline" }, new() { Id = "goal", Name = "goal" }],
                    Rules = [new() { Inputs = ["\"مسکن\""], Outputs = ["\"P5D\"", "\"P3D\""] }, new() { Inputs = ["-"], Outputs = ["\"PT4H\"", "\"PT2H\""] }],
                }.ToJson(), null), default);
            return true;
        });
        app.FreezeAt(new DateTime(2026, 11, 4, 10, 0, 0)); // Wednesday 10:00; working days Saturday to Wednesday, 07:30 to 15:30
        try
        {
            static DateTime T(int day, int hour) => Jalali.FromTehran(new DateTime(2026, 11, day, hour, 0, 0));
            var byExpression = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new { due = new { expression = "sla", duration = "P1D", goal = "P1D" } }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """), settings: new { due = new { expression = "promisedAt", businessTime = false } });
            async Task<TaskRow> Started(object data) => await app.OneTask((await app.Start(byExpression, init, data)).InstanceId);
            var three = await Started(new { sla = "P3D" });
            Assert.Equal(T(9, 10), three.DueAt); // three working days: Saturday, Sunday, Monday
            Assert.Equal(T(7, 10), three.WarnAt); // the goal: one working day
            Assert.Equal(T(8, 10), (await Started(new { sla = 2 })).DueAt); // a number of working days
            Assert.Equal(T(11, 12), (await Started(new { sla = "۱۴۰۵/۰۸/۲۰ ۱۲:۰۰" })).DueAt); // a Jalali date on Tehran's clock
            Assert.Equal(T(8, 9), (await Started(new { sla = "2026-11-08T09:00:00" })).DueAt);
            var fallback = await Started(new { other = 1 });
            Assert.Equal(T(7, 10), fallback.DueAt); // nothing → the fixed duration
            Assert.Equal(T(7, 10), fallback.WarnAt); // and the goal is never after the deadline
            // the case's deadline: the date promised to the customer on the start form, in calendar time
            var promised = await app.Start(byExpression, init, new { sla = "P1D", promisedAt = "2026-11-20T12:00:00" });
            Assert.Equal(T(20, 12), (await app.Instance(promised.InstanceId)).DueAt);
            Assert.Null((await app.Instance((await app.Start(byExpression, init, new { sla = "P1D" })).InstanceId)).DueAt);
            // a value that is no deadline: the step stops with an incident naming it, a person's start is refused with the reason
            var bad = await app.Start(byExpression, init, new { sla = "به‌زودی" });
            Assert.Contains(await app.Incidents(bad.InstanceId), i => i.Error.Contains("به‌زودی"));
            var refused = await Assert.ThrowsAsync<ApiException>(() => app.Start(byExpression, init, new { sla = "P1D", promisedAt = "فردا" }));
            Assert.Equal(422, refused.Status);
            Assert.Contains("فردا", refused.Message);

            // a decision table by product gives the deadline and the goal
            var byTable = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new { due = new { decisionKey = key } }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var mortgage = await app.OneTask((await app.Start(byTable, init, new { product = "مسکن" })).InstanceId);
            Assert.Equal((T(11, 10), T(9, 10)), (mortgage.DueAt, mortgage.WarnAt));
            var car = await app.OneTask((await app.Start(byTable, init, new { product = "خودرو" })).InstanceId);
            Assert.Equal((T(4, 14), T(4, 12)), (car.DueAt, car.WarnAt));

            // the process settings take the same definition of the case's deadline, checked before they are saved
            Task Settings(object due) => app.WithScope(async sp =>
            {
                await sp.GetRequiredService<ProcessDefinitions>().Update(Ctx(await app.AdminId()), byTable.Id, new ProcessInput(null, byTable.Key, byTable.Name, null, null, null,
                    (JsonObject)J(new { due })), default);
                return true;
            });
            var invalid = await Assert.ThrowsAsync<ApiException>(() => Settings(new { expression = "amount >", businessTime = true }));
            Assert.Equal(422, invalid.Status);
            Assert.Contains("settings.due", invalid.Errors!.Keys);
            await Assert.ThrowsAsync<ApiException>(() => Settings(new { decisionKey = "no-such-table" }));
            await Settings(new { decisionKey = key, businessTime = true });
            var saved = await app.WithScope(sp => sp.GetRequiredService<ProcessDefinitions>().Get(byTable.Id, default));
            var byCaseTable = await app.Start(saved, init, new { product = "مسکن" });
            Assert.Equal(T(11, 10), (await app.Instance(byCaseTable.InstanceId)).DueAt);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task GoalDeadlineAndPastDeadlineLevelsEscalateInTurnAndAreRecorded()
    {
        var regionHead = await app.CreateUser(Uniq("lv_rh"));
        var region = await app.CreateUnit("منطقهٔ سطح‌ها", kind: "region", manager: regionHead);
        var branch = await app.CreateUnit("شعبهٔ سطح‌ها", region, "branch");
        var boss = await app.CreateUser(Uniq("lv_boss"), orgUnitId: branch);
        var a = await app.CreateUser(Uniq("lv_a"), orgUnitId: branch, managerId: boss);
        var init = await app.CreateUser(Uniq("lv_i"), orgUnitId: branch);
        var regionManager = new { rule = "unitManager", unitFrom = "initiator", unitKind = "region" };
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "PT4H", goal = "PT2H", businessTime = false },
                    escalations = new object[]
                    {
                        new { on = "goal", action = "notify" },
                        new { on = "deadline", label = "مهلت: رئیس منطقه", action = "notify", to = regionManager },
                        new { on = "pastDeadline", after = "PT1H", repeat = "PT1H", times = 2, businessTime = false, label = "پس از مهلت: رئیس منطقه", action = "reassign", to = regionManager },
                    },
                }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            var created = app.Clock.UtcNow;
            Task<long> Notified(Guid u) => app.Database.Db.Scalar<long>(
                "select count(*) from core.notifications where user_id = @u and kind = 'task.escalated' and link = @l", new { u, l = $"/tasks/{t.Id}" });

            // the goal: at risk, and the first level reaches the assignee's manager
            await app.RunJobs(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(1));
            Assert.Equal("at_risk", (await app.OneTask(r.InstanceId)).SlaStatus);
            Assert.Equal(1, await Notified(boss));
            // the assignee waits an hour for information: the deadline and the levels tied to it move by that hour
            await app.Engine(e => e.RequestInfo(Ctx(a), t.Id, new InfoInput("initiator", "مدارک کجاست؟"), default));
            await app.RunJobs(TimeSpan.FromHours(1));
            await app.Complete(init, (await app.OpenTasks(r.InstanceId)).Single(x => x.Kind == "info").Id, "answer", comment: "پیوست شد");
            Assert.Equal(created + TimeSpan.FromHours(5), (await app.OneTask(r.InstanceId, "s1")).DueAt);
            await app.RunJobs(TimeSpan.FromHours(1)); // the old deadline: nothing yet
            Assert.Equal(0, await Notified(regionHead));
            // the deadline: breached, the second level notifies the head of the initiator's region
            await app.RunJobs(TimeSpan.FromHours(1));
            Assert.Equal("breached", (await app.OneTask(r.InstanceId, "s1")).SlaStatus);
            Assert.Equal(1, await Notified(regionHead));
            Assert.Equal(a, (await app.OneTask(r.InstanceId, "s1")).AssigneeId);
            // an hour past it the third level hands the task over; its second round an hour later only reminds
            await app.RunJobs(TimeSpan.FromHours(1));
            Assert.Equal(regionHead, (await app.OneTask(r.InstanceId, "s1")).AssigneeId);
            await app.RunJobs(TimeSpan.FromHours(1));
            await app.RunJobs(TimeSpan.FromHours(3)); // two rounds in all
            var final = await app.OneTask(r.InstanceId, "s1");
            Assert.Equal(regionHead, final.AssigneeId);
            Assert.Equal(3, final.EscalationLevel);
            Assert.Equal(3, await Notified(regionHead));

            // the case history shows each level under its label, the audit log has them too
            var levels = (await app.Database.Db.Query<string>("""
                select case when action = 'escalate' then concat_ws('/', data->>'label', data->>'round', data->>'action') else action end
                from bpm.task_actions where task_id = @id and action in ('sla_goal', 'sla_deadline', 'escalate') order by id
                """, new { id = t.Id })).ToList();
            Assert.Equal(["sla_goal", "سطح ۱/1/notify", "sla_deadline", "مهلت: رئیس منطقه/1/notify", "پس از مهلت: رئیس منطقه/1/reassign", "پس از مهلت: رئیس منطقه/2/notify"], levels);
            var timeline = await Q(q => q.Timeline(r.InstanceId, default));
            Assert.Contains(timeline, x => x["action"]?.GetValue<string>() == "escalate" && x["data"]?["label"]?.GetValue<string>() == "مهلت: رئیس منطقه");
            var audited = (await app.Database.Db.Query<string>("""
                select action from core.audit_log where object_id = @id and action in ('process.task_goal_passed', 'process.task_deadline_passed', 'process.task_escalated') order by id
                """, new { id = t.Id.ToString() })).ToList();
            Assert.Equal(["process.task_goal_passed", "process.task_escalated", "process.task_deadline_passed", "process.task_escalated", "process.task_escalated", "process.task_escalated"], audited);
        }
        finally { app.Clock.Reset(); }
    }

    /// <summary>
    /// A level tied to the goal or the deadline is due at the same moment as the goal's or the deadline's own job, and engine
    /// workers take the jobs due at one moment at once (the case lock lets either in first): whichever job runs first, the
    /// goal or the deadline is recorded before its level — once, with one notice — in the case history, its timeline and
    /// the audit log.
    /// </summary>
    [DbFact]
    public async Task TheGoalAndTheDeadlineComeBeforeTheirLevelsWhicheverJobRunsFirst()
    {
        var boss = await app.CreateUser(Uniq("gl_boss"));
        var a = await app.CreateUser(Uniq("gl_a"), managerId: boss);
        var init = await app.CreateUser(Uniq("gl_i"));
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "PT4H", goal = "PT2H", businessTime = false },
                    escalations = new object[]
                    {
                        new { on = "goal", label = "هدف: مدیر", action = "notify" },
                        new { on = "deadline", label = "مهلت: مدیر", action = "notify" },
                    },
                }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            // the levels' jobs are taken before the goal's and the deadline's own
            await app.Database.Db.Exec("update core.jobs set run_at = run_at - interval '1 second' where dedupe_key like @k and status = 'queued'",
                new { k = $"bpm:sla:{t.Id}:esc%" });
            await app.RunJobs(TimeSpan.FromHours(2));
            Assert.Equal("at_risk", (await app.OneTask(r.InstanceId)).SlaStatus);
            await app.RunJobs(TimeSpan.FromHours(2));
            Assert.Equal("breached", (await app.OneTask(r.InstanceId)).SlaStatus);

            var levels = (await app.Database.Db.Query<string>("""
                select case when action = 'escalate' then concat_ws('/', data->>'label', data->>'round', data->>'action') else action end
                from bpm.task_actions where task_id = @id and action in ('sla_goal', 'sla_deadline', 'escalate') order by id
                """, new { id = t.Id })).ToList();
            Assert.Equal(["sla_goal", "هدف: مدیر/1/notify", "sla_deadline", "مهلت: مدیر/1/notify"], levels);
            // one run writes its entries at one time: the timeline keeps the actions of one moment in the order they were written
            var timeline = (await Q(q => q.Timeline(r.InstanceId, default)))
                .Where(x => x["type"]?.GetValue<string>() == "action" && x["action"]?.GetValue<string>() is "sla_goal" or "sla_deadline" or "escalate")
                .Select(x => x["action"]!.GetValue<string>() == "escalate" ? x["data"]!["label"]!.GetValue<string>() : x["action"]!.GetValue<string>())
                .ToList();
            Assert.Equal(["sla_goal", "هدف: مدیر", "sla_deadline", "مهلت: مدیر"], timeline);
            var audited = (await app.Database.Db.Query<string>("""
                select action from core.audit_log where object_id = @id and action in ('process.task_goal_passed', 'process.task_deadline_passed', 'process.task_escalated') order by id
                """, new { id = t.Id.ToString() })).ToList();
            Assert.Equal(["process.task_goal_passed", "process.task_escalated", "process.task_deadline_passed", "process.task_escalated"], audited);
            var notices = (await app.Database.Db.Query<string>("""
                select kind from core.notifications where user_id = @a and link = @l and kind in ('task.at_risk', 'task.overdue') order by created_at, id
                """, new { a, l = $"/tasks/{t.Id}" })).ToList();
            Assert.Equal(["task.at_risk", "task.overdue"], notices);
            Assert.Equal(2, await app.Database.Db.Scalar<long>(
                "select count(*) from core.notifications where user_id = @boss and kind = 'task.escalated' and link = @l", new { boss, l = $"/tasks/{t.Id}" }));
        }
        finally { app.Clock.Reset(); }
    }

    /// <summary>
    /// A goal as late as the deadline (a decision table may give one; it is never later) has its job due at the same moment
    /// as the deadline's, for a step and for the case alike: whichever runs first, the goal passes before the deadline —
    /// both recorded, in turn, each with its notice.
    /// </summary>
    [DbFact]
    public async Task AGoalAsLateAsTheDeadlinePassesFirstWhicheverJobRunsFirst()
    {
        var a = await app.CreateUser(Uniq("gd_a"));
        var init = await app.CreateUser(Uniq("gd_i"));
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var due = new { duration = "PT4H", goal = "PT4H", businessTime = false };
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new { due }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """), settings: new { due });
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            var inst = await app.Instance(r.InstanceId);
            Assert.Equal(t.DueAt, t.WarnAt);
            Assert.Equal(inst.DueAt, inst.WarnAt);
            // the deadlines' jobs are taken before the goals'
            Assert.Equal(2, await app.Database.Db.Exec("update core.jobs set run_at = run_at - interval '1 second' where dedupe_key in (@step, @whole) and status = 'queued'",
                new { step = $"bpm:sla:{t.Id}:due", whole = $"bpm:isla:{r.InstanceId}:due" }));
            await app.RunJobs(TimeSpan.FromHours(4));
            Assert.Equal("breached", (await app.OneTask(r.InstanceId)).SlaStatus);
            Assert.Equal("breached", (await app.Instance(r.InstanceId)).SlaStatus);

            var passed = (await app.Database.Db.Query<(Guid? Task, string Action)>("""
                select task_id, action from bpm.task_actions where instance_id = @id and action in ('sla_goal', 'sla_deadline') order by id
                """, new { id = r.InstanceId })).ToList();
            Assert.Equal(["sla_goal", "sla_deadline"], passed.Where(x => x.Task == t.Id).Select(x => x.Action));
            Assert.Equal(["sla_goal", "sla_deadline"], passed.Where(x => x.Task is null).Select(x => x.Action));
            var audited = (await app.Database.Db.Query<string>("""
                select action from core.audit_log where object_id in (@task, @inst)
                  and action in ('process.task_goal_passed', 'process.task_deadline_passed', 'process.instance_goal_passed', 'process.instance_deadline_passed')
                order by id
                """, new { task = t.Id.ToString(), inst = r.InstanceId.ToString() })).ToList();
            Assert.Equal(["process.task_goal_passed", "process.task_deadline_passed"], audited.Where(x => x.StartsWith("process.task_")));
            Assert.Equal(["process.instance_goal_passed", "process.instance_deadline_passed"], audited.Where(x => x.StartsWith("process.instance_")));
            var notices = (await app.Database.Db.Query<string>("""
                select kind from core.notifications where user_id = @a and link = @l and kind in ('task.at_risk', 'task.overdue') order by created_at, id
                """, new { a, l = $"/tasks/{t.Id}" })).ToList();
            Assert.Equal(["task.at_risk", "task.overdue"], notices);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task AnInformationPauseShiftsEscalationsInsteadOfRepeatingThem()
    {
        var unit = await app.CreateUnit("واحد مکث");
        var top = await app.CreateUser(Uniq("pz_top"), orgUnitId: unit);
        var boss = await app.CreateUser(Uniq("pz_boss"), orgUnitId: unit, managerId: top);
        var a = await app.CreateUser(Uniq("pz_a"), orgUnitId: unit, managerId: boss);
        var init = await app.CreateUser(Uniq("pz_i"));
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "P3D", businessTime = false },
                    escalation = new { after = "P1D", businessTime = false, action = "reassign" },
                }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            var created = app.Clock.UtcNow;
            await app.RunJobs(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1)); // day 1: escalated to a's manager
            Assert.Equal(boss, (await app.OneTask(r.InstanceId, "s1")).AssigneeId);
            await app.RunJobs(TimeSpan.FromDays(1)); // day 2: the manager asks the initiator for information
            await app.Engine(e => e.RequestInfo(Ctx(boss), t.Id, new InfoInput("initiator", "قرارداد کجاست؟"), default));
            await app.RunJobs(TimeSpan.FromDays(1)); // day 3: answered
            var info = (await app.OpenTasks(r.InstanceId)).Single(x => x.Kind == "info");
            await app.Complete(init, info.Id, "answer", comment: "پیوست شد");
            await app.RunJobs(TimeSpan.FromMinutes(1));
            var after = await app.OneTask(r.InstanceId, "s1");
            Assert.Equal(boss, after.AssigneeId); // not escalated again to the manager's manager
            Assert.Equal(1, after.EscalationLevel);
            Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from bpm.task_actions where task_id = @id and action = 'escalate'", new { id = t.Id }));
            // calendar time: the clock stood still for exactly the day the answer took, so the due date moved by a day
            Assert.Equal(created + TimeSpan.FromDays(4), after.DueAt);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task TheInformationPauseKeepsACalendarTimeSlaInCalendarTime()
    {
        var a = await app.CreateUser(Uniq("pc_a"));
        var init = await app.CreateUser(Uniq("pc_i"));
        app.FreezeAt(new DateTime(2026, 11, 4, 14, 0, 0)); // Wednesday 14:00, work ends 15:30
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new { due = new { duration = "PT4H", businessTime = false } }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """));
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            Assert.Equal(Jalali.FromTehran(new DateTime(2026, 11, 4, 18, 0, 0)), t.DueAt);
            app.FreezeAt(new DateTime(2026, 11, 4, 14, 30, 0));
            await app.Engine(e => e.RequestInfo(Ctx(a), t.Id, new InfoInput("initiator", "?"), default));
            var paused = await app.Database.Db.One<TaskRow>($"select {TaskRow.Columns} from bpm.tasks where id = @id", new { id = t.Id });
            Assert.Equal(3 * 3600 + 1800, paused!.SlaRemainingSeconds); // calendar time, not the one working hour left on Wednesday
            app.FreezeAt(new DateTime(2026, 11, 4, 14, 40, 0));
            await app.Complete(init, (await app.OpenTasks(r.InstanceId)).Single(x => x.Kind == "info").Id, "answer", comment: "بفرمایید");
            Assert.Equal(Jalali.FromTehran(new DateTime(2026, 11, 4, 18, 10, 0)), (await app.OneTask(r.InstanceId, "s1")).DueAt);
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task SuspendAndResumeFireWhatCameDueOnceAndKeepTheCaseSla()
    {
        var a = await app.CreateUser(Uniq("sr_a"));
        var init = await app.CreateUser(Uniq("sr_i"));
        var admin = Ctx(await app.AdminId());
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s1", B.UserTask(a, new
                {
                    due = new { duration = "PT1H", businessTime = false },
                    reminders = new[] { new { after = "PT30M", businessTime = false } },
                }))}}{{B.End()}}{{B.Flows("start", "s1", "end")}}
                """), settings: new { due = new { duration = "PT2H", businessTime = false } });
            var r = await app.Start(p, init);
            var t = await app.OneTask(r.InstanceId);
            Task<long> Reminders() => app.Database.Db.Scalar<long>("select count(*) from bpm.task_actions where task_id = @id and action = 'remind'", new { id = t.Id });
            await app.RunJobs(TimeSpan.FromMinutes(31));
            Assert.Equal(1, await Reminders());
            await app.Engine(e => e.Suspend(admin, r.InstanceId, "بررسی", default));
            await app.RunJobs(TimeSpan.FromHours(3)); // nothing happens while suspended
            Assert.Equal("on_track", (await app.Instance(r.InstanceId)).SlaStatus);
            await app.Engine(e => e.Resume(admin, r.InstanceId, default));
            await app.RunJobs(TimeSpan.FromMinutes(1));
            Assert.Equal(1, await Reminders()); // the reminder that had fired is not sent again
            Assert.Equal("breached", await app.Database.Db.Scalar<string>("select sla_status from bpm.tasks where id = @id", new { id = t.Id }));
            Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from core.notifications where user_id = @a and kind = 'task.overdue' and link = @l",
                new { a, l = $"/tasks/{t.Id}" }));
            Assert.Equal("breached", (await app.Instance(r.InstanceId)).SlaStatus); // the case's own due date passed during the suspension
        }
        finally { app.Clock.Reset(); }
    }

    [DbFact]
    public async Task CaseNumbersCarryTheJalaliYear()
    {
        app.Clock.Offset = TimeSpan.Zero;
        var u = await app.CreateUser(Uniq("num"));
        var p = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""),
            settings: new { numbering = new { prefix = "LN", digits = 4 }, titleTemplate = "وام {{customer}}" });
        var r1 = await app.Start(p, u, new { customer = "رضا" });
        var r2 = await app.Start(p, u, new { customer = "سارا" });
        var jy = Jalali.Parts(DateTime.UtcNow).Year;
        Assert.Equal($"LN-{jy}-0001", r1.Number);
        Assert.Equal($"LN-{jy}-0002", r2.Number);
        Assert.Equal("وام سارا", (await app.Instance(r2.InstanceId)).Title);

        // in Persian text the number is isolated left-to-right, or «1405-00001» would read «00001-1405»
        await app.Complete(u, (await app.OneTask(r1.InstanceId)).Id);
        var title = await app.Database.Db.Scalar<string>("select title from core.notifications where user_id = @u and kind = 'process.completed' and link = @l",
            new { u, l = $"/instances/{r1.InstanceId}" });
        Assert.Equal($"پروندهٔ ⁦{r1.Number}⁩ به پایان رسید", title);
        // a number copied from such a text still finds the case
        var found = await Q(q => q.Instances(Ctx(u), new InstanceQuery(null, null, $"⁦{r1.Number}⁩", null, null, null, null, null), default));
        Assert.Equal(r1.InstanceId, Assert.Single(found.Items)["id"]!.GetValue<Guid>());
    }

    [DbFact]
    public async Task KartableFoldersAndDrafts()
    {
        var a = await app.CreateUser(Uniq("kf_a"));
        var b = await app.CreateUser(Uniq("kf_b"));
        var p = await app.Deploy(TwoSteps(a, b));
        var r = await app.Start(p, a);
        var s1 = await app.OneTask(r.InstanceId, "s1");
        Assert.Equal(s1.Id, r.TaskId);
        await app.Engine(e => e.SaveDraft(ProcessTestApp.Ctx(a), s1.Id, new JsonObject { ["x"] = 1 }, default));
        var c = J(await Q(q => q.Counts(ProcessTestApp.Ctx(a), default)))["counts"]!;
        Assert.Equal(1, c["current"]!.GetValue<long>());
        Assert.Equal(1, c["drafts"]!.GetValue<long>());
        Assert.Equal(1, c["followup"]!.GetValue<long>()); // a started it
        await app.Complete(a, s1.Id);
        var done = (Paged<JsonObject>)await Q(q => q.Kartable(ProcessTestApp.Ctx(a), new KartableQuery("done", null, null, null, null, null), default));
        Assert.Single(done.Items);
        var current = (Paged<JsonObject>)await Q(q => q.Kartable(ProcessTestApp.Ctx(b), new KartableQuery("current", null, "s2", null, null, null), default));
        var item = Assert.Single(current.Items);
        Assert.Equal(r.Number, item["number"]!.GetValue<string>());
        Assert.Equal(p.Name, item["processName"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------------------------------ lists read page by page

    /// <summary>The ids a list shows read whole, and read <paramref name="size"/> at a time (pages 1, 2, … as many as the
    /// whole list fills): a list whose order is defined gives the same ids in the same order both ways.</summary>
    private static async Task<(List<Guid> Whole, List<Guid> Paged)> PageByPage(Func<int, int, Task<Paged<JsonObject>>> read, string key = "id", int size = 3)
    {
        static List<Guid> Ids(Paged<JsonObject> page, string key) => [.. page.Items.Select(x => x[key]!.GetValue<Guid>())];
        var whole = Ids(await read(1, 500), key);
        var paged = new List<Guid>();
        for (var n = 1; (n - 1) * size < whole.Count; n++) paged.AddRange(Ids(await read(n, size), key));
        return (whole, paged);
    }

    private Task<Paged<JsonObject>> Folder(Guid who, string folder, int page, int size) =>
        Q(async q => (Paged<JsonObject>)await q.Kartable(Ctx(who), new KartableQuery(folder, null, null, null, null, null, page, size), default));

    private Task<List<Guid>> TaskIds(Guid instanceId) =>
        app.Database.Db.Query<Guid>("select id from bpm.tasks where instance_id = @instanceId order by id", new { instanceId }).ContinueWith(t => t.Result.ToList());

    /// <summary>
    /// A parallel multi-instance step makes all its tasks in one engine run, so their priority, deadline and time are one.
    /// Read page by page, a folder showed one of them twice and never showed others: PostgreSQL sorts an early page and a
    /// late one differently, and nothing decided among equals. Every folder shows each task once, in its order also among
    /// equals — the order they were made, newest first (the group queue oldest first); the copies («رونوشت»), drafts and
    /// work done at one moment (the clock stands still here) alike.
    /// </summary>
    [DbFact]
    public async Task EveryFolderReadPageByPageShowsEachTaskOnceInItsOrder()
    {
        var a = await app.CreateUser(Uniq("pg_a"));
        var c = await app.CreateUser(Uniq("pg_c"));
        var m = await app.CreateUser(Uniq("pg_m"));
        var g = await app.CreateGroup(Uniq("pg_g"), m);
        var init = await app.CreateUser(Uniq("pg_i"));
        app.Clock.Frozen = new DateTime(2026, 11, 1, 6, 0, 0, DateTimeKind.Utc);
        try
        {
            var own = await app.Start(await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("s", B.UserTask(a), null, B.Mi(false, "20"))}}{{B.End()}}{{B.Flows("start", "s", "end")}}
                """)), init);
            var queued = await app.Start(await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.User("q", new { assignment = B.ToGroup(g) }, null, B.Mi(false, "20"))}}{{B.End()}}{{B.Flows("start", "q", "end")}}
                """)), init);
            var mine = await TaskIds(own.InstanceId);
            var queue = await TaskIds(queued.InstanceId);
            Assert.Equal(20, mine.Count);
            Assert.Equal(20, queue.Count);
            Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(distinct created_at) from bpm.tasks where instance_id = @id", new { id = own.InstanceId }));
            var newestFirst = Enumerable.Reverse(mine).ToList();

            var (whole, paged) = await PageByPage((n, size) => Folder(a, "current", n, size));
            Assert.Equal(newestFirst, whole);
            Assert.Equal(newestFirst, paged);
            (whole, paged) = await PageByPage((n, size) => Folder(m, "group", n, size));
            Assert.Equal(queue, whole);
            Assert.Equal(queue, paged);

            // a copy of each task to c, and a draft of each
            foreach (var t in mine)
            {
                await app.Engine(e => e.Cc(Ctx(a), t, new CcInput([c], null), default));
                await app.Engine(e => e.SaveDraft(Ctx(a), t, new JsonObject { ["x"] = 1 }, default));
            }
            var copies = (await app.Database.Db.Query<Guid>("select id from bpm.task_cc where user_id = @c order by id desc", new { c })).ToList();
            Assert.Equal(20, copies.Count);
            (whole, paged) = await PageByPage((n, size) => Folder(c, "cc", n, size));
            Assert.Equal(copies, whole);
            Assert.Equal(copies, paged);
            (whole, paged) = await PageByPage((n, size) => Folder(a, "drafts", n, size));
            Assert.Equal(newestFirst, whole);
            Assert.Equal(newestFirst, paged);

            // all of them done at one moment
            foreach (var t in mine) await app.Complete(a, t);
            Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(distinct completed_at) from bpm.tasks where instance_id = @id", new { id = own.InstanceId }));
            (whole, paged) = await PageByPage((n, size) => Folder(a, "done", n, size));
            Assert.Equal(newestFirst, whole);
            Assert.Equal(newestFirst, paged);
        }
        finally { app.Clock.Reset(); }
    }

    /// <summary>
    /// A multi-instance call activity starts all its cases in the engine run that reaches it — the case that calls them is
    /// started in that run too — so their start time is one. Read page by page, the cases list showed one of them twice and
    /// never showed others. The cases list and the follow-up folder show each case once, newest first by the order they
    /// were made.
    /// </summary>
    [DbFact]
    public async Task CaseListsReadPageByPageShowEachCaseOnceInTheirOrder()
    {
        var a = await app.CreateUser(Uniq("pc_a"));
        var init = await app.CreateUser(Uniq("pc_i"));
        var child = await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("s", B.UserTask(a))}}{{B.End()}}{{B.Flows("start", "s", "end")}}"""));
        var parent = await app.Deploy(B.Doc($$"""
            {{B.Start()}}<bpmn:callActivity id="call" calledElement="{{child.Key}}">{{B.Mi(false, "20")}}</bpmn:callActivity>{{B.End()}}{{B.Flows("start", "call", "end")}}
            """));
        var r = await app.Start(parent, init);
        var cases = (await app.Database.Db.Query<Guid>("select id from bpm.instances where root_instance_id = @id order by id desc", new { id = r.InstanceId })).ToList();
        Assert.Equal(21, cases.Count);
        Assert.Equal(r.InstanceId, cases[^1]); // made first
        Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(distinct started_at) from bpm.instances where root_instance_id = @id", new { id = r.InstanceId }));
        var called = cases.SkipLast(1).ToList();

        Task<Paged<JsonObject>> List(Guid who, int page, int size) =>
            Q(q => q.Instances(Ctx(who), new InstanceQuery(null, null, null, null, null, null, null, null, page, size), default));
        // the person working in the called cases sees those; the initiator sees them and the case that called them
        var (whole, paged) = await PageByPage((n, size) => List(a, n, size));
        Assert.Equal(called, whole);
        Assert.Equal(called, paged);
        (whole, paged) = await PageByPage((n, size) => List(init, n, size));
        Assert.Equal(cases, whole);
        Assert.Equal(cases, paged);
        (whole, paged) = await PageByPage((n, size) => Folder(init, "followup", n, size), "instanceId");
        Assert.Equal(cases, whole);
        Assert.Equal(cases, paged);
    }

    // ------------------------------------------------------------------------------------------ one moment in the case history

    /// <summary>
    /// One engine run writes its entries at one time, in the order they happen: what the person wrote, what they did, then
    /// the steps it led to. The case history shows them in that order — they were grouped by kind instead (steps, then
    /// actions, then comments), so a return showed the step it led to before the return, and the return before its reason;
    /// an answer showed as answered before its text.
    /// </summary>
    [DbFact]
    public async Task TheTimelineShowsOneMomentInTheOrderItHappened()
    {
        var a = await app.CreateUser(Uniq("om_a"));
        var b = await app.CreateUser(Uniq("om_b"));
        var init = await app.CreateUser(Uniq("om_i"));
        var p = await app.Deploy(TwoSteps(a, b));
        var r = await app.Start(p, init);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "s1")).Id);
        var s2 = await app.OneTask(r.InstanceId, "s2");
        await app.Engine(e => e.RequestInfo(Ctx(b), s2.Id, new InfoInput("initiator", "کدام شعبه؟"), default));
        var info = (await app.OpenTasks(r.InstanceId)).Single(x => x.Kind == "info");
        await app.Complete(init, info.Id, "answer", comment: "شعبهٔ مرکزی");
        await app.Engine(e => e.Return(Ctx(b), s2.Id, new ReturnInput("previous", "مبلغ اشتباه است"), default));
        var back = await app.OneTask(r.InstanceId, "s1");

        var timeline = await Q(q => q.Timeline(r.InstanceId, default));
        DateTime At(JsonObject x) => x["at"]!.GetValue<DateTime>();
        string What(JsonObject x) => x["type"]!.GetValue<string>() switch
        {
            "comment" => "comment:" + x["note"]!.GetValue<string>(),
            "action" => "action:" + x["action"]!.GetValue<string>(),
            _ => "step:" + x["nodeId"]!.GetValue<string>(),
        };
        List<string> Moment(string action) =>
            [.. timeline.Where(x => At(x) == At(timeline.Single(y => y["action"]?.GetValue<string>() == action))).Select(What)];
        Assert.Equal(["comment:پاسخ درخواست اطلاعات: شعبهٔ مرکزی", "action:answer_info"], Moment("answer_info"));
        Assert.Equal(["comment:برگشت: مبلغ اشتباه است", "action:return", "step:s1"], Moment("return"));
        Assert.Equal(back.Id, timeline.Last()["taskId"]!.GetValue<Guid>());
    }
}
