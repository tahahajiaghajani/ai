using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Auth;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

public class EngineTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private async Task<Guid> User(string prefix) => await app.CreateUser(prefix + "_" + Guid.NewGuid().ToString("N")[..6]);

    [DbFact]
    public async Task ExclusiveGatewayFollowsConditionsAndDefault()
    {
        var u = await User("xor");
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Xor("gw", "f_gw_small")}}
            {{B.User("big", B.UserTask(u))}}
            {{B.User("small", B.UserTask(u))}}
            {{B.End()}}
            {{B.Flows("start", "gw")}}
            {{B.Flow("gw", "big", "amount > 1000000")}}
            {{B.Flow("gw", "small", id: "f_gw_small")}}
            {{B.Flows("big", "end")}}
            {{B.Flows("small", "end")}}
            """);
        var p = await app.Deploy(xml);
        var big = await app.Start(p, u, new { amount = 5_000_000 });
        Assert.Equal("big", (await app.OneTask(big.InstanceId)).NodeId);
        var small = await app.Start(p, u, new { amount = 10 });
        var task = await app.OneTask(small.InstanceId);
        Assert.Equal("small", task.NodeId);
        Assert.Equal(task.Id, small.TaskId); // the starter's own first task is returned for navigation
        await app.Complete(u, task.Id);
        var inst = await app.Instance(small.InstanceId);
        Assert.Equal("completed", inst.Status);
        Assert.Equal("done", inst.Variables["outcome"]!.GetValue<string>());
        Assert.Equal(["start", "gw", "small", "end"], await app.Trail(small.InstanceId));
    }

    [DbFact]
    public async Task ParallelSplitAndJoinWaitForEveryBranch()
    {
        var a = await User("par_a");
        var b = await User("par_b");
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.And("split")}}{{B.User("ta", B.UserTask(a))}}{{B.User("tb", B.UserTask(b))}}{{B.And("join")}}{{B.User("after", B.UserTask(a))}}{{B.End()}}
            {{B.Flows("start", "split")}}{{B.Flows("split", "ta", "join")}}{{B.Flows("split", "tb", "join")}}{{B.Flows("join", "after", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, a);
        Assert.Equal(2, (await app.OpenTasks(r.InstanceId)).Count);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "ta")).Id);
        Assert.DoesNotContain(await app.OpenTasks(r.InstanceId), t => t.NodeId == "after");
        await app.Complete(b, (await app.OneTask(r.InstanceId, "tb")).Id);
        var after = await app.OneTask(r.InstanceId, "after");
        await app.Complete(a, after.Id);
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
        Assert.Equal(1, (await app.Trail(r.InstanceId)).Count(n => n == "after"));
    }

    [DbFact]
    public async Task InclusiveJoinWaitsOnlyForTheBranchesTaken()
    {
        var u = await User("or");
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.Or("split", "f_split_c")}}
            {{B.User("a", B.UserTask(u))}}{{B.User("b", B.UserTask(u))}}{{B.User("c", B.UserTask(u))}}
            {{B.Or("join")}}{{B.User("after", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "split")}}
            {{B.Flow("split", "a", "needA")}}{{B.Flow("split", "b", "needB")}}{{B.Flow("split", "c", id: "f_split_c")}}
            {{B.Flows("a", "join")}}{{B.Flows("b", "join")}}{{B.Flows("c", "join")}}{{B.Flows("join", "after", "end")}}
            """);
        var p = await app.Deploy(xml);
        // two of three branches
        var r = await app.Start(p, u, new { needA = true, needB = true });
        Assert.Equal(["a", "b"], (await app.OpenTasks(r.InstanceId)).Select(t => t.NodeId).OrderBy(x => x));
        await app.Complete(u, (await app.OneTask(r.InstanceId, "a")).Id);
        Assert.DoesNotContain(await app.OpenTasks(r.InstanceId), t => t.NodeId == "after");
        await app.Complete(u, (await app.OneTask(r.InstanceId, "b")).Id);
        Assert.NotNull(await app.OneTask(r.InstanceId, "after"));
        // none true → the default branch alone; the join does not wait for a and b
        var r2 = await app.Start(p, u, new { needA = false, needB = false });
        await app.Complete(u, (await app.OneTask(r2.InstanceId, "c")).Id);
        Assert.NotNull(await app.OneTask(r2.InstanceId, "after"));
    }

    [DbFact]
    public async Task EventBasedGatewayTakesTheFirstEventAndWithdrawsTheOthers()
    {
        var u = await User("evgw");
        var defs = B.Message("m_reply", "customer-reply");
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.EventGw("eg")}}{{B.MessageCatch("reply", "m_reply")}}{{B.Timer("expire", "P7D")}}
            {{B.User("handle", B.UserTask(u))}}{{B.End("timeoutEnd", "منقضی")}}{{B.End()}}
            {{B.Flows("start", "eg")}}{{B.Flow("eg", "reply")}}{{B.Flow("eg", "expire")}}{{B.Flows("reply", "handle", "end")}}{{B.Flows("expire", "timeoutEnd")}}
            """, defs: defs);
        var p = await app.Deploy(xml);
        var r1 = await app.Start(p, u, businessKey: "CASE-1");
        var r2 = await app.Start(p, u, businessKey: "CASE-2");
        // message for case 1 arrives (correlated by business key)
        var delivered = await app.Engine(e => e.CorrelateMessage(UserContext.System(), "customer-reply", "CASE-1", new JsonObject { ["answer"] = "بله" }, null, default));
        Assert.Equal("delivered", delivered.Status);
        Assert.Equal(r1.InstanceId, delivered.InstanceId);
        Assert.NotNull(await app.OneTask(r1.InstanceId, "handle"));
        Assert.Equal("بله", (await app.Instance(r1.InstanceId)).Variables["answer"]!.GetValue<string>());
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.timers where instance_id = @id and status = 'waiting'", new { id = r1.InstanceId }));
        // case 2: seven days later the timer wins (7 days of calendar time)
        await app.RunJobs(TimeSpan.FromDays(8));
        var i2 = await app.Instance(r2.InstanceId);
        Assert.Equal("completed", i2.Status);
        Assert.Equal("منقضی", i2.EndReason);
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.subscriptions where instance_id = @id", new { id = r2.InstanceId }));
    }

    [DbFact]
    public async Task TimersBoundaryInterruptingAndNonInterrupting()
    {
        var u = await User("timer");
        var boss = await User("boss");
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Timer("wait", "PT2H")}}
            {{B.User("work", B.UserTask(u))}}
            {{B.BoundaryCycle("remind", "work", "R2/PT1H")}}
            {{B.BoundaryTimer("expire", "work", "P1D")}}
            {{B.Service("notifyBoss", new { connector = new { type = "notification", to = new[] { new { type = "user", id = boss } }, title = "یادآوری {{caseNumber}}" } })}}
            {{B.User("escalated", B.UserTask(boss))}}
            {{B.End()}}{{B.End("remindEnd")}}
            {{B.Flows("start", "wait", "work", "end")}}
            {{B.Flows("remind", "notifyBoss", "remindEnd")}}
            {{B.Flows("expire", "escalated", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u);
        Assert.Empty(await app.OpenTasks(r.InstanceId));
        await app.RunJobs(TimeSpan.FromHours(2.1));
        var work = await app.OneTask(r.InstanceId, "work");
        // non-interrupting cycle fires twice, the task stays
        await app.RunJobs(TimeSpan.FromHours(1.05));
        await app.RunJobs(TimeSpan.FromHours(1.05));
        await app.RunJobs(TimeSpan.FromHours(1.05));
        Assert.Equal(2, (await app.Trail(r.InstanceId)).Count(n => n == "notifyBoss"));
        Assert.Equal(2, await app.Database.Db.Scalar<long>("select count(*) from core.notifications where user_id = @boss and kind = 'process.notification'", new { boss }));
        Assert.Equal("open", (await app.OneTask(r.InstanceId, "work")).Status);
        // interrupting timer after a day: the task is cancelled, escalation path
        await app.RunJobs(TimeSpan.FromDays(1));
        Assert.Equal("cancelled", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @id", new { id = work.Id }));
        var esc = await app.OneTask(r.InstanceId, "escalated");
        Assert.Equal(boss, esc.AssigneeId);
        await app.Complete(boss, esc.Id);
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
        Assert.Equal(0, await app.QueuedEngineJobs("bpm.timer"));
    }

    [DbFact]
    public async Task ErrorEndEventInsideSubProcessIsCaughtByItsBoundary()
    {
        var u = await User("err");
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Sub("sub", B.Start("s") + B.Xor("check", "f_check_ok") + B.ErrorEnd("fail", "E_REJECT") + B.User("inside", B.UserTask(u)) + B.End("e")
                + B.Flows("s", "check") + B.Flow("check", "fail", "score < 50") + B.Flow("check", "inside", id: "f_check_ok") + B.Flows("inside", "e"))}}
            {{B.BoundaryError("caught", "sub", "Err_Reject")}}
            {{B.User("fix", B.UserTask(u))}}
            {{B.User("next", B.UserTask(u))}}
            {{B.End()}}
            {{B.Flows("start", "sub", "next", "end")}}
            {{B.Flows("caught", "fix", "end")}}
            """, defs: B.Error("Err_Reject", "E_REJECT"));
        var p = await app.Deploy(xml);
        var bad = await app.Start(p, u, new { score = 10 });
        var fix = await app.OneTask(bad.InstanceId, "fix");
        Assert.Equal("E_REJECT", (await app.Instance(bad.InstanceId)).Variables["errorCode"]!.GetValue<string>());
        await app.Complete(u, fix.Id);
        Assert.Equal("completed", (await app.Instance(bad.InstanceId)).Status);
        // the happy path goes through the sub-process task and leaves it
        var good = await app.Start(p, u, new { score = 90 });
        await app.Complete(u, (await app.OneTask(good.InstanceId, "inside")).Id);
        Assert.NotNull(await app.OneTask(good.InstanceId, "next"));
    }

    [DbFact]
    public async Task CallActivityWithVersionBindingAndMappings()
    {
        var u = await User("call");
        var childKey = "child_" + Guid.NewGuid().ToString("N")[..6];
        var childV1 = B.Doc($$"""{{B.Start()}}{{B.Script("calc", "vars.result = vars.amount * 2;")}}{{B.User("approve", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "calc", "approve", "end")}}""");
        var child = await app.Deploy(childV1, childKey);
        var childV2 = B.Doc($$"""{{B.Start()}}{{B.Script("calc", "vars.result = vars.amount * 3;")}}{{B.End()}}{{B.Flows("start", "calc", "end")}}""");
        await app.WithScope(async sp =>
        {
            var defs = sp.GetRequiredService<Raval.Modules.Bpm.Api.ProcessDefinitions>();
            await defs.Publish(ProcessTestApp.Ctx(await app.AdminId()), child.Id, new Raval.Modules.Bpm.Api.PublishInput(childV2, "v2"), default);
            return true;
        });
        var parent = B.Doc($$"""
            {{B.Start()}}
            {{B.Call("fixedCall", childKey, new { binding = "fixed", version = 1, inputs = new[] { new { source = "amount", target = "amount" } }, outputs = new[] { new { source = "result", target = "fixedResult" } } })}}
            {{B.Call("latestCall", childKey, new { inputs = new[] { new { source = "amount", target = "amount" } }, outputs = new[] { new { source = "result", target = "latestResult" } } })}}
            {{B.End()}}
            {{B.Flows("start", "fixedCall", "latestCall", "end")}}
            """);
        var p = await app.Deploy(parent);
        var r = await app.Start(p, u, new { amount = 10, secret = "x" });
        // version 1 waits for a person inside the called process
        var inner = await app.OneTask(r.InstanceId, "approve");
        Assert.NotEqual(r.InstanceId, inner.InstanceId);
        var childInst = await app.Instance(inner.InstanceId);
        Assert.Equal(r.InstanceId, childInst.ParentInstanceId);
        Assert.Equal(r.InstanceId, childInst.RootInstanceId);
        Assert.False(childInst.Variables.ContainsKey("secret")); // only mapped inputs
        await app.Complete(u, inner.Id);
        var done = await app.Instance(r.InstanceId);
        Assert.Equal("completed", done.Status);
        Assert.Equal(20, done.Variables["fixedResult"]!.GetValue<int>());
        Assert.Equal(30, done.Variables["latestResult"]!.GetValue<int>()); // latest = version 2
    }

    [DbFact]
    public async Task CallActivityOutputsReadPathsAndAFailingMappingKeepsTheChildRetryable()
    {
        var u = await User("callout");
        var childKey = "cout_" + Guid.NewGuid().ToString("N")[..6];
        await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.Script("calc", "vars.score = 7;")}}{{B.End()}}{{B.Flows("start", "calc", "end")}}"""), childKey);
        // a dotted path to a variable the child never set reads as empty, like the inputs do
        var paths = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.Call("call", childKey, new { outputs = new[] { new { source = "decision.approved", target = "approved" }, new { source = "score", target = "score" } } })}}
            {{B.User("after", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "call", "after", "end")}}
            """));
        var r1 = await app.Start(paths, u);
        Assert.NotNull(await app.OneTask(r1.InstanceId, "after"));
        Assert.Equal(7, (await app.Instance(r1.InstanceId)).Variables["score"]!.GetValue<int>());

        // an expression that fails: the child stays open with an incident (not completed with the parent waiting forever)
        var failing = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.Call("call", childKey, new { outputs = new[] { new { source = "bonus + score", target = "total" } } })}}
            {{B.User("after", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "call", "after", "end")}}
            """));
        var r2 = await app.Start(failing, u);
        var child = await app.Database.Db.Scalar<Guid>("select id from bpm.instances where parent_instance_id = @id", new { id = r2.InstanceId });
        Assert.Equal("active", (await app.Instance(child)).Status);
        Assert.Single(await app.Incidents(child));
        Assert.Contains("call", (await app.Instance(r2.InstanceId)).CurrentNodes);
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        await app.Engine(e => e.SetVariables(admin, child, new JsonObject { ["bonus"] = 3 }, null, default));
        Assert.Equal(1, await app.Engine(e => e.RetryIncidents(admin, child, null, default)));
        Assert.Equal("completed", (await app.Instance(child)).Status);
        Assert.NotNull(await app.OneTask(r2.InstanceId, "after"));
        Assert.Equal(10, (await app.Instance(r2.InstanceId)).Variables["total"]!.GetValue<int>());
    }

    [DbFact]
    public async Task AUserTaskWhoseBoundaryCannotBeArmedIsNotLeftBehind()
    {
        var u = await User("arm");
        var name = "cust-cancel-" + Guid.NewGuid().ToString("N")[..6];
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.User("approve", B.UserTask(u), "تأیید")}}
            <bpmn:boundaryEvent id="cancel" attachedToRef="approve" cancelActivity="true">{{B.Ext(new { correlationKey = "customerId" })}}<bpmn:messageEventDefinition messageRef="m_c"/></bpmn:boundaryEvent>
            {{B.End()}}{{B.End("cancelled", "انصراف مشتری")}}{{B.Flows("start", "approve", "end")}}{{B.Flows("cancel", "cancelled")}}
            """, defs: B.Message("m_c", name)));
        var r = await app.Start(p, u); // customerId is not set: the boundary cannot subscribe
        Assert.Single(await app.Incidents(r.InstanceId));
        Assert.Empty(await app.OpenTasks(r.InstanceId)); // no task the approver could complete without moving the case
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        await app.Engine(e => e.SetVariables(admin, r.InstanceId, new JsonObject { ["customerId"] = "C-42" }, null, default));
        Assert.Equal(1, await app.Engine(e => e.RetryIncidents(admin, r.InstanceId, null, default)));
        Assert.Single(await app.OpenTasks(r.InstanceId));
        var delivered = await app.Engine(e => e.CorrelateMessage(UserContext.System(), name, "C-42", null, null, default));
        Assert.Equal("delivered", delivered.Status); // the boundary is armed after the retry
        Assert.Equal("انصراف مشتری", (await app.Instance(r.InstanceId)).EndReason);
    }

    [DbFact]
    public async Task ATimerStartRunTwiceStartsOneCase()
    {
        var u = await User("tstart");
        var p = await app.Deploy(B.Doc($$"""
            <bpmn:startEvent id="start"><bpmn:timerEventDefinition><bpmn:timeCycle>R3/PT1H</bpmn:timeCycle></bpmn:timerEventDefinition></bpmn:startEvent>
            {{B.User("report", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "report", "end")}}
            """));
        var pid = p.Id.ToString();
        Task<long> Cases() => app.Database.Db.Scalar<long>("select count(*) from bpm.instances where process_id = @id", new { id = p.Id });
        Task<long> Queued() => app.Database.Db.Scalar<long>("select count(*) from core.jobs where kind = 'bpm.timer.start' and status = 'queued' and payload->>'processId' = @pid", new { pid });
        Assert.Equal(1, await Queued());
        await app.RunJobs(TimeSpan.FromMinutes(61));
        Assert.Equal(1, await Cases());
        Assert.Equal(1, await Queued()); // the next occurrence
        // the job's finish was lost (a restart): it is queued again and runs a second time
        var job = await app.Database.Db.Scalar<Guid>("select id from core.jobs where kind = 'bpm.timer.start' and status = 'done' and payload->>'processId' = @pid", new { pid });
        await app.Database.Db.Exec("update core.jobs set status = 'queued', finished_at = null where id = @job", new { job });
        await app.RunJobs(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await Cases()); // the occurrence that already has its case starts no second one
        Assert.Equal(1, await Queued()); // nor a second chain of occurrences
    }

    // a case deadline whose expression cannot be read for the case (no «loan» when a timer or an event starts it)
    private static readonly object UnreadableCaseDeadline = new { due = new { expression = "loan.amount > 5000000000 ? 'P2D' : 'P5D'", duration = "P5D", businessTime = false } };

    private Task<List<InstanceRow>> CasesOf(ProcessRow p) =>
        app.Database.Db.Query<InstanceRow>($"select {InstanceRow.Columns} from bpm.instances where process_id = @id order by started_at", new { id = p.Id }).ContinueWith(t => t.Result.ToList());

    /// <summary>The case's own open incident (one no token raised): its error and kind.</summary>
    private async Task<(string Error, string? Kind)> CaseIncident(Guid instanceId) => Assert.Single(await app.Database.Db.Query<(string, string?)>(
        "select error, kind from bpm.incidents where instance_id = @instanceId and token_id is null and resolved_at is null", new { instanceId }));

    [DbFact]
    public async Task AnEventStartWhoseCaseDeadlineCannotBeReadStillStartsItsCase()
    {
        // nobody is there to be refused when a timer or a message starts a case: an unreadable case deadline (a person's start
        // is refused with it) starts the case on the fixed duration with an incident — the timer's cycle goes on and the
        // message is not lost
        var u = await User("evd");
        var timer = await app.Deploy(B.Doc($$"""
            <bpmn:startEvent id="start"><bpmn:timerEventDefinition><bpmn:timeCycle>R3/PT1H</bpmn:timeCycle></bpmn:timerEventDefinition></bpmn:startEvent>
            {{B.User("report", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "report", "end")}}
            """), settings: UnreadableCaseDeadline);
        await app.RunJobs(TimeSpan.FromMinutes(61));
        var first = Assert.Single(await CasesOf(timer));
        Assert.Equal(first.StartedAt.AddDays(5), first.DueAt); // the fixed duration
        var (error, kind) = await CaseIncident(first.Id);
        Assert.Equal("sla", kind);
        Assert.Contains("مهلت پرونده", error);
        Assert.Contains("مهلت ثابت", error);
        Assert.Single(await app.OpenTasks(first.Id)); // the case runs on
        await app.RunJobs(TimeSpan.FromMinutes(61));
        Assert.Equal(2, (await CasesOf(timer)).Count); // and the cycle too
        // an operator who has read the incident closes it (there is nothing to retry)
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        Assert.Equal(0, await app.Engine(e => e.RetryIncidents(admin, first.Id, null, default)));
        Assert.Empty(await app.Incidents(first.Id));

        // a message a process throws starts a case of a process whose deadline cannot be read for it
        var name = "evd-msg-" + Guid.NewGuid().ToString("N")[..6];
        var receiver = await app.Deploy(B.Doc($$"""
            <bpmn:startEvent id="start"><bpmn:messageEventDefinition messageRef="m_x"/></bpmn:startEvent>{{B.User("intake", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "intake", "end")}}
            """, defs: B.Message("m_x", name)), settings: UnreadableCaseDeadline);
        var sender = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.MessageThrow("send", "m_x")}}{{B.End()}}{{B.Flows("start", "send", "end")}}
            """, defs: B.Message("m_x", name)));
        await app.Start(sender, u);
        await app.RunJobs();
        var received = Assert.Single(await CasesOf(receiver));
        Assert.Equal("sla", (await CaseIncident(received.Id)).Kind);
        Assert.Equal("done", await app.Database.Db.Scalar<string>("select status from core.jobs where kind = 'bpm.message' and payload->>'name' = @name", new { name }));
    }

    [DbFact]
    public async Task ASignalStartsEachOfItsProcessesOnceWhenAnotherCannotStart()
    {
        var u = await User("evs");
        var name = "evs-signal-" + Guid.NewGuid().ToString("N")[..6];
        string Receiver(string config = "") => B.Doc($$"""
            <bpmn:startEvent id="start">{{config}}<bpmn:signalEventDefinition signalRef="s_x"/></bpmn:startEvent>{{B.User("work", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "work", "end")}}
            """, defs: B.Signal("s_x", name));
        var plain = await app.Deploy(Receiver());
        var unreadable = await app.Deploy(Receiver(), settings: UnreadableCaseDeadline);
        // a start form the signal cannot fill (a required field it does not carry): this process cannot start at all
        var form = app.Forms.AddForm("evs_" + Guid.NewGuid().ToString("N")[..6], ("amount", "مبلغ", "number", true, false));
        var refusing = await app.Deploy(Receiver(B.Ext(new { form = new { key = form.Key } })));
        var thrower = await app.Deploy(B.Doc($$"""
            {{B.Start()}}<bpmn:intermediateThrowEvent id="send"><bpmn:signalEventDefinition signalRef="s_x"/></bpmn:intermediateThrowEvent>{{B.End()}}
            {{B.Flows("start", "send", "end")}}
            """, defs: B.Signal("s_x", name)));
        await app.Start(thrower, u);
        Task<(string Status, int Attempts, string Payload)> Job() => app.Database.Db.One<(string, int, string)>(
            "select status, attempts, payload::text from core.jobs where kind = 'bpm.signal' and payload->>'name' = @name", new { name });

        // the first run starts the two that can start (the unreadable deadline on its fixed duration, with an incident)
        await app.RunJobs();
        Assert.Single(await CasesOf(plain));
        var withIncident = Assert.Single(await CasesOf(unreadable));
        Assert.Equal("sla", (await CaseIncident(withIncident.Id)).Kind);
        Assert.Empty(await CasesOf(refusing));
        var job = await Job();
        Assert.Equal(("queued", 1), (job.Status, job.Attempts)); // retried for the one that could not start
        var started = JsonNode.Parse(job.Payload)!["started"]!.AsArray().Select(x => x!.GetValue<string>()).Order().ToList();
        Assert.Equal(new[] { plain.Id.ToString(), unreadable.Id.ToString() }.Order().ToList(), started);

        // its retries start none of the others again, and give up on the one that cannot start
        await app.RunJobs(TimeSpan.FromSeconds(11));
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.RunJobs(TimeSpan.FromSeconds(11)));
        Assert.Equal(("dead", 3), ((await Job()).Status, (await Job()).Attempts));
        Assert.Single(await CasesOf(plain));
        Assert.Single(await CasesOf(unreadable));
        Assert.Empty(await CasesOf(refusing));
    }

    [DbFact]
    public async Task RetryingACancelledCallStartsTheCalledProcessAgain()
    {
        var u = await User("recall");
        var childKey = "rc_" + Guid.NewGuid().ToString("N")[..6];
        await app.Deploy(B.Doc($$"""{{B.Start()}}{{B.User("approve", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "approve", "end")}}"""), childKey);
        var parent = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.Call("call", childKey)}}{{B.User("after", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "call", "after", "end")}}
            """));
        var r = await app.Start(parent, u);
        var first = await app.OneTask(r.InstanceId, "approve");
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        await app.Engine(e => e.Cancel(admin, first.InstanceId, "اشتباهی", default));
        Assert.Single(await app.Incidents(r.InstanceId)); // the caller learns about it
        Assert.Equal(1, await app.Engine(e => e.RetryIncidents(admin, r.InstanceId, null, default)));
        Assert.Equal(0, await app.QueuedEngineJobs("bpm.service")); // not treated as a service task
        var again = await app.OneTask(r.InstanceId, "approve");
        Assert.NotEqual(first.InstanceId, again.InstanceId);
        await app.Complete(u, again.Id);
        Assert.NotNull(await app.OneTask(r.InstanceId, "after"));
    }

    [DbFact]
    public async Task ParallelMultiInstanceCompletesWithTwoOfThreeApprovals()
    {
        var a = await User("mi_a");
        var b = await User("mi_b");
        var c = await User("mi_c");
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("vote", new { assignment = new { rule = "variable", variable = "member" }, approval = true,
                multiInstance = new { collection = "committee", elementVariable = "member", outputCollection = "votes" } },
                "رأی عضو کمیته", B.Mi(false, null, "outcomes.approve >= 2"))}}
            {{B.Xor("decided", "f_decided_rejected")}}
            {{B.End("approved")}}{{B.End("rejected")}}
            {{B.Flows("start", "vote", "decided")}}
            {{B.Flow("decided", "approved", "votes.filter(v => v.outcome == 'approve').length >= 2")}}
            {{B.Flow("decided", "rejected", id: "f_decided_rejected")}}
            """);
        var p = await app.Deploy(xml);
        var initiator = await User("mi_init");
        var r = await app.Start(p, initiator, new { committee = new[] { a.ToString(), b.ToString(), c.ToString() } });
        var tasks = await app.OpenTasks(r.InstanceId);
        Assert.Equal(3, tasks.Count);
        Assert.Equal(new[] { a, b, c }.OrderBy(x => x), tasks.Select(t => t.AssigneeId!.Value).OrderBy(x => x));
        await app.Complete(a, tasks.Single(t => t.AssigneeId == a).Id, "approve");
        await app.Complete(c, tasks.Single(t => t.AssigneeId == c).Id, "reject", comment: "ضمانت کافی نیست");
        Assert.Single(await app.OpenTasks(r.InstanceId));
        await app.Complete(b, tasks.Single(t => t.AssigneeId == b).Id, "approve");
        var inst = await app.Instance(r.InstanceId);
        Assert.Equal("completed", inst.Status);
        Assert.Equal(3, inst.Variables["votes"]!.AsArray().Count);
        Assert.Contains("approved", await app.Trail(r.InstanceId));

        // 2 of 3 reached early: the third vote is withdrawn
        var r2 = await app.Start(p, initiator, new { committee = new[] { a.ToString(), b.ToString(), c.ToString() } });
        var t2 = await app.OpenTasks(r2.InstanceId);
        await app.Complete(a, t2.Single(t => t.AssigneeId == a).Id, "approve");
        await app.Complete(b, t2.Single(t => t.AssigneeId == b).Id, "approve");
        Assert.Empty(await app.OpenTasks(r2.InstanceId));
        Assert.Equal("cancelled", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @id", new { id = t2.Single(t => t.AssigneeId == c).Id }));
        Assert.Equal("completed", (await app.Instance(r2.InstanceId)).Status);
    }

    [DbFact]
    public async Task AFailingCompletionConditionCountsTheChildOnceWhenRetried()
    {
        var a = await User("mic_a");
        var b = await User("mic_b");
        var c = await User("mic_c");
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("vote", new { assignment = new { rule = "variable", variable = "member" }, approval = true,
                multiInstance = new { collection = "committee", elementVariable = "member", outputCollection = "votes" } },
                "رأی", B.Mi(false, null, "nrOfCompletedInstances >= requiredApprovals"))}}
            {{B.End()}}{{B.Flows("start", "vote", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, await User("mic_init"), new { committee = new[] { a.ToString(), b.ToString(), c.ToString() } });
        var tasks = await app.OpenTasks(r.InstanceId);
        // requiredApprovals is not set: the condition fails and the vote waits as an incident
        await app.Complete(a, tasks.Single(t => t.AssigneeId == a).Id, "approve");
        Assert.Single(await app.Incidents(r.InstanceId));
        Task<JsonObject> Loop() => app.Database.Db.Scalar<string>("select loop::text from bpm.tokens where instance_id = @id and node_id = 'vote' and loop->>'child' is null",
            new { id = r.InstanceId }).ContinueWith(x => JsonNode.Parse(x.Result ?? "{}")!.AsObject());
        Assert.Equal(0, (await Loop())["completed"]!.GetValue<int>()); // nothing counted while the step failed
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        await app.Engine(e => e.SetVariables(admin, r.InstanceId, new JsonObject { ["requiredApprovals"] = 3 }, null, default));
        Assert.Equal(1, await app.Engine(e => e.RetryIncidents(admin, r.InstanceId, null, default)));
        var loop = await Loop();
        Assert.Equal(1, loop["completed"]!.GetValue<int>());
        Assert.Equal(1, loop["outcomes"]!["approve"]!.GetValue<int>());
        Assert.Single(loop["results"]!.AsArray());
        // 3 of 3 needs three real approvals: after the second, the third is still open
        await app.Complete(b, tasks.Single(t => t.AssigneeId == b).Id, "approve");
        Assert.Equal(c, Assert.Single(await app.OpenTasks(r.InstanceId)).AssigneeId);
        await app.Complete(c, tasks.Single(t => t.AssigneeId == c).Id, "approve");
        var inst = await app.Instance(r.InstanceId);
        Assert.Equal("completed", inst.Status);
        Assert.Equal(3, inst.Variables["votes"]!.AsArray().Select(v => v!["index"]!.GetValue<int>()).Distinct().Count());
    }

    // ------------------------------------------------------------------------------------------ committees
    private static object CommitteeStep(Guid[] members, object committee) => new
    {
        assignment = new { rule = "variable", variable = "member" }, approval = true,
        multiInstance = new { collection = System.Text.Json.JsonSerializer.Serialize(members.Select(m => m.ToString())), elementVariable = "member", outputCollection = "votes" },
        committee,
    };

    private static string CommitteeProcess(object step) => B.Doc($$"""
        {{B.Start()}}
        {{B.User("committee", step, "کمیتهٔ اعتباری", B.Mi(false))}}
        {{B.Xor("decided", "f_rejected")}}
        {{B.End("approved")}}{{B.End("rejected")}}
        {{B.Flows("start", "committee", "decided")}}
        {{B.Flow("decided", "approved", "outcome == 'approve'")}}
        {{B.Flow("decided", "rejected", id: "f_rejected")}}
        """);

    /// <summary>The case's one set of minutes, read as a person who may see the case reads it.</summary>
    private Task<JsonObject> Minutes(Guid who, Guid instanceId) => app.WithScope(async sp =>
    {
        var queries = sp.GetRequiredService<ProcessQueries>();
        var detail = KartableTests.J(await queries.InstanceDetail(ProcessTestApp.Ctx(who), instanceId, default));
        var id = Guid.Parse(Assert.Single(detail["minutes"]!.AsArray())!["id"]!.GetValue<string>());
        return await queries.Minutes(ProcessTestApp.Ctx(who), instanceId, id, default);
    });

    [DbFact]
    public async Task ACommitteeOfThreeApprovesWithTwoVotesOnlyWhenTheChairIsAmongThem()
    {
        var a = await User("cm_a");
        var b = await User("cm_b");
        var chair = await User("cm_chair");
        var init = await User("cm_init");
        var p = await app.Deploy(CommitteeProcess(CommitteeStep([a, b, chair], new { chair = chair.ToString(), quorum = 2, chairMustApprove = true })));

        // two members approve: nothing is decided while the chair has not voted
        var r = await app.Start(p, init);
        var tasks = await app.OpenTasks(r.InstanceId);
        Assert.Equal(3, tasks.Count);
        Guid TaskOf(Guid u) => tasks.Single(t => t.AssigneeId == u).Id;
        await app.Complete(a, TaskOf(a), "approve", comment: "سابقهٔ بازپرداخت مشتری خوب است");
        await app.Complete(b, TaskOf(b), "approve");
        Assert.Equal(chair, Assert.Single(await app.OpenTasks(r.InstanceId)).AssigneeId);
        await app.Complete(chair, TaskOf(chair), "approve", comment: "با وثیقهٔ ملکی");
        var inst = await app.Instance(r.InstanceId);
        Assert.Equal("completed", inst.Status);
        Assert.Contains("approved", await app.Trail(r.InstanceId));
        Assert.Equal("approve", inst.Variables["outcome"]!.GetValue<string>());
        Assert.True(inst.Variables["tasks"]!["committee"]!["approved"]!.GetValue<bool>());

        // the minutes: every member with their vote and comment, the chair marked, the rule and the decision
        var minutes = await Minutes(init, r.InstanceId);
        Assert.True(minutes["approved"]!.GetValue<bool>());
        Assert.Equal("کمیتهٔ اعتباری", minutes["title"]!.GetValue<string>());
        Assert.Contains("با موافقت رئیس کمیته", minutes["reason"]!.GetValue<string>());
        Assert.Equal(2, minutes["rules"]!["needed"]!.GetValue<int>());
        var votes = minutes["votes"]!.AsArray().Select(v => v!.AsObject()).ToList();
        Assert.Equal([false, false, true], votes.Select(v => v["chair"]!.GetValue<bool>()));
        Assert.All(votes, v => Assert.Equal("تأیید", v["outcomeLabel"]!.GetValue<string>()));
        Assert.Equal(["سابقهٔ بازپرداخت مشتری خوب است", null, "با وثیقهٔ ملکی"], votes.Select(v => v["comment"]?.GetValue<string>()));
        Assert.StartsWith("cm_chair", votes[2]["memberName"]!.GetValue<string>());
        Assert.Equal(votes[2]["memberName"]!.GetValue<string>(), minutes["rules"]!["chairName"]!.GetValue<string>());
        Assert.Equal(minutes["instance"]!["number"]!.GetValue<string>(), inst.Number);
        // they are the case's: someone who may not see the case cannot read them either
        var outsider = await User("cm_out");
        var refused = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => app.WithScope(sp => sp.GetRequiredService<ProcessQueries>()
            .Minutes(ProcessTestApp.Ctx(outsider), r.InstanceId, Guid.Parse(minutes["id"]!.GetValue<string>()), default)));
        Assert.Equal(404, refused.Status);

        // the chair and one member approve: decided at once, the other member's vote is withdrawn and left blank
        var r2 = await app.Start(p, init);
        tasks = await app.OpenTasks(r2.InstanceId);
        await app.Complete(chair, TaskOf(chair), "approve");
        Assert.Equal(2, (await app.OpenTasks(r2.InstanceId)).Count);
        await app.Complete(b, TaskOf(b), "approve");
        Assert.Empty(await app.OpenTasks(r2.InstanceId));
        Assert.Equal("cancelled", await app.Database.Db.Scalar<string>("select status from bpm.tasks where id = @id", new { id = TaskOf(a) }));
        Assert.Contains("approved", await app.Trail(r2.InstanceId));
        Assert.Equal([null, "approve", "approve"], (await Minutes(init, r2.InstanceId))["votes"]!.AsArray().Select(v => v!["outcome"]?.GetValue<string>()));

        // two approvals, then the chair says no: rejected
        var r3 = await app.Start(p, init);
        tasks = await app.OpenTasks(r3.InstanceId);
        await app.Complete(a, TaskOf(a), "approve");
        await app.Complete(b, TaskOf(b), "approve");
        await app.Complete(chair, TaskOf(chair), "reject", comment: "وثیقه کافی نیست");
        Assert.Contains("rejected", await app.Trail(r3.InstanceId));
        Assert.Equal("reject", (await app.Instance(r3.InstanceId)).Variables["outcome"]!.GetValue<string>());
        var lost = await Minutes(init, r3.InstanceId);
        Assert.False(lost["approved"]!.GetValue<bool>());
        Assert.Equal("رئیس کمیته موافقت نکرد.", lost["reason"]!.GetValue<string>());
    }

    [DbFact]
    public async Task TheChairsVetoRejectsAtOnceWhileAMembersRejectionIsOneVote()
    {
        var a = await User("veto_a");
        var b = await User("veto_b");
        var chair = await User("veto_chair");
        var init = await User("veto_init");
        var p = await app.Deploy(CommitteeProcess(CommitteeStep([a, b, chair], new { chair = chair.ToString(), quorum = 2, vetoOutcome = "reject" })));

        // the chair rejects first: the vote ends with a rejection and the members' tasks are withdrawn
        var r = await app.Start(p, init);
        var tasks = await app.OpenTasks(r.InstanceId);
        Guid TaskOf(Guid u) => tasks.Single(t => t.AssigneeId == u).Id;
        await app.Complete(chair, TaskOf(chair), "reject", comment: "خارج از سیاست اعتباری بانک");
        Assert.Empty(await app.OpenTasks(r.InstanceId));
        Assert.Contains("rejected", await app.Trail(r.InstanceId));
        Assert.Equal("reject", (await app.Instance(r.InstanceId)).Variables["outcome"]!.GetValue<string>());
        var minutes = await Minutes(init, r.InstanceId);
        Assert.False(minutes["approved"]!.GetValue<bool>());
        Assert.Equal("رئیس کمیته وتو کرد.", minutes["reason"]!.GetValue<string>());
        Assert.Equal([null, null, "reject"], minutes["votes"]!.AsArray().Select(v => v!["outcome"]?.GetValue<string>()));
        Assert.Equal("خارج از سیاست اعتباری بانک", minutes["votes"]![2]!["comment"]!.GetValue<string>());
        Assert.Equal("رد", minutes["rules"]!["vetoLabel"]!.GetValue<string>());
        // recorded in the case's history and in the audit
        var action = await app.Database.Db.One<(string Note, string Label, string Minutes)>(
            "select note, data->>'outcomeLabel', data->>'minutesId' from bpm.task_actions where instance_id = @id and action = 'committee_decision'", new { id = r.InstanceId });
        Assert.Equal(("رئیس کمیته وتو کرد.", "رد", minutes["id"]!.GetValue<string>()), action);
        var audit = await app.Database.Db.Scalar<string>(
            "select details::text from core.audit_log where action = 'process.committee_decided' and object_id = @id", new { id = r.InstanceId.ToString() });
        var details = JsonNode.Parse(audit!)!;
        Assert.False(details["approved"]!.GetValue<bool>());
        Assert.Equal(1, details["votes"]!.GetValue<int>());

        // a member's rejection is one vote among the others: two approvals still carry it
        var r2 = await app.Start(p, init);
        tasks = await app.OpenTasks(r2.InstanceId);
        await app.Complete(a, TaskOf(a), "reject", comment: "نسبت بدهی به درآمد بالاست");
        Assert.Equal(2, (await app.OpenTasks(r2.InstanceId)).Count);
        await app.Complete(b, TaskOf(b), "approve");
        await app.Complete(chair, TaskOf(chair), "approve");
        Assert.Contains("approved", await app.Trail(r2.InstanceId));
        Assert.True((await Minutes(init, r2.InstanceId))["approved"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task ACommitteeWhoseMembersAreAssignedByTheirPlaceRecognisesItsChair()
    {
        // no element variable: each member's task is assigned by its place in the list (committee[loopCounter]); a vote's
        // member is still the list's item at that place, so the chair's approval is the chair's
        var a = await User("cpl_a");
        var b = await User("cpl_b");
        var chair = await User("cpl_chair");
        var init = await User("cpl_init");
        var p = await app.Deploy(CommitteeProcess(new
        {
            assignment = new { rule = "expression", expression = "committee[loopCounter]" }, approval = true,
            multiInstance = new { collection = "committee", outputCollection = "votes" },
            committee = new { chair = "chairId", chairMustApprove = true, quorum = 2 },
        }));
        var r = await app.Start(p, init, new { committee = new[] { a.ToString(), b.ToString(), chair.ToString() }, chairId = chair.ToString() });
        var tasks = await app.OpenTasks(r.InstanceId);
        Assert.Equal(new[] { a, b, chair }.OrderBy(x => x), tasks.Select(t => t.AssigneeId!.Value).OrderBy(x => x));
        await app.Complete(a, tasks.Single(t => t.AssigneeId == a).Id, "approve");
        await app.Complete(chair, tasks.Single(t => t.AssigneeId == chair).Id, "approve");
        // two approvals with the chair's: decided, the third member's vote withdrawn
        Assert.Empty(await app.OpenTasks(r.InstanceId));
        Assert.Contains("approved", await app.Trail(r.InstanceId));
        var minutes = await Minutes(init, r.InstanceId);
        Assert.True(minutes["approved"]!.GetValue<bool>(), minutes["reason"]?.GetValue<string>());
        Assert.Contains("با موافقت رئیس کمیته", minutes["reason"]!.GetValue<string>());
        // the votes the step hands on name their members
        Assert.Equal([a.ToString(), chair.ToString()], (await app.Instance(r.InstanceId)).Variables["votes"]!.AsArray().Select(v => v!["item"]?.GetValue<string>()));

        // all three approve, the chair last: carried, not «the vote ended before the chair's vote»
        var r2 = await app.Start(p, init, new { committee = new[] { a.ToString(), b.ToString(), chair.ToString() }, chairId = chair.ToString() });
        tasks = await app.OpenTasks(r2.InstanceId);
        await app.Complete(a, tasks.Single(t => t.AssigneeId == a).Id, "approve");
        await app.Complete(b, tasks.Single(t => t.AssigneeId == b).Id, "approve");
        Assert.Single(await app.OpenTasks(r2.InstanceId)); // two approvals without the chair's decide nothing
        await app.Complete(chair, tasks.Single(t => t.AssigneeId == chair).Id, "approve");
        var all = await Minutes(init, r2.InstanceId);
        Assert.True(all["approved"]!.GetValue<bool>(), all["reason"]?.GetValue<string>());
        Assert.Equal([false, false, true], all["votes"]!.AsArray().Select(v => v!["chair"]!.GetValue<bool>()));
    }

    [DbFact]
    public async Task OnePersonHasOneVoteInACommitteeEvenAsAnAbsentMembersDeputy()
    {
        // the chair is away and their out-of-office deputy sits on the committee: «two of three with the chair» must not be
        // decided by two people, one of them voting twice
        var a = await User("one_a");
        var b = await User("one_b");
        var chair = await User("one_chair");
        var init = await User("one_init");
        await app.Delegate(chair, a);
        var p = await app.Deploy(CommitteeProcess(CommitteeStep([a, b, chair], new { chair = chair.ToString(), quorum = 2, chairMustApprove = true })));
        var r = await app.Start(p, init);
        var tasks = await app.OpenTasks(r.InstanceId);
        // the chair's vote is not routed to the deputy, who has a vote of their own: it stays with the chair, noted
        Assert.Equal(new[] { a, b, chair }.OrderBy(x => x), tasks.Select(t => t.AssigneeId!.Value).OrderBy(x => x));
        var chairs = tasks.Single(t => t.AssigneeId == chair);
        Assert.Null(chairs.DelegatedFrom);
        Assert.Contains("خود در این کمیته رأی دارد", chairs.Config!["note"]!.GetValue<string>());
        Guid TaskOf(Guid u) => tasks.Single(t => t.AssigneeId == u).Id;

        // the deputy still acts for the chair, but the task page offers them nothing and the vote is refused — and audited
        var page = KartableTests.J(await app.WithScope(sp => sp.GetRequiredService<ProcessQueries>().TaskDetail(ProcessTestApp.Ctx(a), chairs.Id, default)));
        Assert.False(page["canAct"]!.GetValue<bool>());
        Assert.Contains("هر نفر یک رأی", page["makerChecker"]!.GetValue<string>());
        var refused = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => app.Complete(a, chairs.Id, "approve"));
        Assert.Equal((403, ProcessEngine.CommitteeVoteRefused), (refused.Status, refused.Code));
        Assert.Equal(1, await app.Database.Db.Scalar<long>(
            "select count(*) from core.audit_log where action = 'process.committee_vote_refused' and object_id = @id", new { id = chairs.Id.ToString() }));
        Assert.Equal(3, (await app.OpenTasks(r.InstanceId)).Count);
        // nor is a member's vote handed to another member
        var handed = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => app.Engine(e => e.Forward(ProcessTestApp.Ctx(b), TaskOf(b), new ForwardInput(a, "user", null), default)));
        Assert.Equal(ProcessEngine.CommitteeVoteRefused, handed.Code);

        // the two members approve: the chair's approval is still needed, and the deputy, having voted, cannot give it
        await app.Complete(a, TaskOf(a), "approve");
        await app.Complete(b, TaskOf(b), "approve");
        Assert.Equal(chairs.Id, Assert.Single(await app.OpenTasks(r.InstanceId)).Id);
        var again = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => app.Complete(a, chairs.Id, "approve"));
        Assert.Equal(ProcessEngine.CommitteeVoteRefused, again.Code);
        await app.Complete(chair, chairs.Id, "approve");
        Assert.Contains("approved", await app.Trail(r.InstanceId));
        var votes = (await Minutes(init, r.InstanceId))["votes"]!.AsArray();
        Assert.All(votes, v => Assert.True(v!["counted"]!.GetValue<bool>()));
        Assert.All(votes, v => Assert.Null(v!["byName"]));
    }

    [DbFact]
    public async Task ACommitteeThatWouldGiveOnePersonTwoVotesStops()
    {
        var a = await User("twice_a");
        var b = await User("twice_b");
        var init = await User("twice_init");
        var p = await app.Deploy(CommitteeProcess(new
        {
            assignment = new { rule = "variable", variable = "member" }, approval = true,
            multiInstance = new { collection = "committee", elementVariable = "member", outputCollection = "votes" },
            committee = new { quorum = 2 },
        }));
        // a member listed twice: the step stops with an incident naming them, before any vote goes out
        var r = await app.Start(p, init, new { committee = new[] { a.ToString(), b.ToString(), a.ToString() } });
        Assert.Empty(await app.OpenTasks(r.InstanceId));
        var (node, error) = Assert.Single(await app.Incidents(r.InstanceId));
        Assert.Equal("committee", node);
        Assert.Contains("دو بار", error);

        // the initiator sits on the committee: maker-checker sends their vote to their manager, who sits on it too — that
        // vote stops instead of becoming the manager's second
        var manager = await User("twice_mgr");
        var maker = await app.CreateUser("twice_maker_" + Guid.NewGuid().ToString("N")[..6], managerId: manager);
        var r2 = await app.Start(p, maker, new { committee = new[] { maker.ToString(), manager.ToString(), b.ToString() } });
        Assert.Equal(new[] { manager, b }.OrderBy(x => x), (await app.OpenTasks(r2.InstanceId)).Select(t => t.AssigneeId!.Value).OrderBy(x => x));
        var stopped = Assert.Single(await app.Incidents(r2.InstanceId));
        Assert.Contains("رأی دیگری دارد", stopped.Error);
    }

    [Fact]
    public void ACommitteeCountsPeopleNotTasks()
    {
        var rule = CommitteeRule.Of(new JsonObject { ["quorum"] = 2 })!;
        var one = Guid.NewGuid();
        JsonObject Vote(int i, Guid by, string outcome = "approve") => new() { ["index"] = i, ["item"] = $"m{i}", ["outcome"] = outcome, ["by"] = by.ToString() };
        // one person's two approvals are one: undecided while the third member may still vote, lost when the vote ended
        Assert.False(Committee.Decide(rule, 3, [Vote(0, one), Vote(1, one)], null, final: false).Decided);
        var lost = Committee.Decide(rule, 3, [Vote(0, one), Vote(1, one), Vote(2, Guid.NewGuid(), "reject")], null, final: true);
        Assert.Equal((true, false), (lost.Decided, lost.Approved));
        Assert.Equal(2, Committee.Counted([Vote(0, one), Vote(1, one), Vote(2, Guid.NewGuid())]).Count);
        // two people: carried
        Assert.True(Committee.Decide(rule, 3, [Vote(0, one), Vote(1, Guid.NewGuid())], null, final: false).Approved);
        // a refusal: a second vote, or another member's place
        var loop = new JsonObject { ["results"] = new JsonArray(Vote(0, one)) };
        Guid?[] people = [one, Guid.NewGuid(), Guid.NewGuid()];
        Assert.NotNull(Committee.Refusal(loop, 1, one, people));
        Assert.NotNull(Committee.Refusal(new JsonObject(), 2, people[1]!.Value, people));
        Assert.Null(Committee.Refusal(loop, 2, people[2]!.Value, people));
        Assert.Null(Committee.Refusal(loop, 2, Guid.NewGuid(), people));
    }

    [DbFact]
    public async Task TheCompletionConditionSeesWhoVotedWhat()
    {
        var a = await User("ccw_a");
        var b = await User("ccw_b");
        var chair = await User("ccw_chair");
        var init = await User("ccw_init");
        // «۲ از ۳ و موافقت رئیس», and the chair's no ends the vote, written as the condition itself
        const string condition = "(result.item == chairId && result.outcome == 'reject') || "
            + "(results.filter(r => r.outcome == 'approve').length >= 2 && results.some(r => r.item == chairId && r.outcome == 'approve'))";
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("vote", new { assignment = new { rule = "variable", variable = "member" }, approval = true,
                multiInstance = new { collection = "committee", elementVariable = "member", outputCollection = "votes" } }, "رأی", B.Mi(false, null, condition))}}
            {{B.End()}}{{B.Flows("start", "vote", "end")}}
            """);
        var p = await app.Deploy(xml);
        object Data() => new { committee = new[] { a.ToString(), b.ToString(), chair.ToString() }, chairId = chair.ToString() };

        var r = await app.Start(p, init, Data());
        var tasks = await app.OpenTasks(r.InstanceId);
        Guid TaskOf(Guid u) => tasks.Single(t => t.AssigneeId == u).Id;
        await app.Complete(a, TaskOf(a), "approve");
        await app.Complete(b, TaskOf(b), "approve");
        Assert.Equal(chair, Assert.Single(await app.OpenTasks(r.InstanceId)).AssigneeId); // two approvals, but not the chair's
        await app.Complete(chair, TaskOf(chair), "approve");
        var inst = await app.Instance(r.InstanceId);
        Assert.Equal("completed", inst.Status);
        Assert.Equal(new[] { a, b, chair }.Select(x => x.ToString()), inst.Variables["votes"]!.AsArray().Select(v => v!["by"]!.GetValue<string>()));

        // the chair says no first: the condition reads this vote and ends the vote
        var r2 = await app.Start(p, init, Data());
        tasks = await app.OpenTasks(r2.InstanceId);
        await app.Complete(chair, TaskOf(chair), "reject", comment: "خارج از سیاست اعتباری");
        Assert.Empty(await app.OpenTasks(r2.InstanceId));
        Assert.Equal("completed", (await app.Instance(r2.InstanceId)).Status);
    }

    [DbFact]
    public async Task SequentialMultiInstanceRunsOneAfterAnother()
    {
        var u = await User("seq");
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.User("step", new { assignment = B.ToUser(u) }, null, B.Mi(true, "3"))}}
            {{B.End()}}{{B.Flows("start", "step", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u);
        for (var i = 0; i < 3; i++)
        {
            var t = await app.OneTask(r.InstanceId, "step");
            await app.Complete(u, t.Id);
        }
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);
        Assert.Equal(3, (await app.Trail(r.InstanceId)).Count(n => n == "step"));
    }

    [DbFact]
    public async Task ScriptAndBusinessRuleTasks()
    {
        var u = await User("rule");
        var admin = await app.AdminId();
        await app.WithScope(async sp =>
        {
            var defs = sp.GetRequiredService<Raval.Modules.Bpm.Api.ProcessDefinitions>();
            await defs.CreateDecision(ProcessTestApp.Ctx(admin), new Raval.Modules.Bpm.Api.DecisionInput(Raval.Core.Seed.Seeder.DefaultWorkspaceId, "authority-" + u.ToString("N")[..6],
                "ماتریس سقف اختیارات", null, DmnTests.AuthorityMatrix().ToJson(), null), default);
            return true;
        });
        var key = "authority-" + u.ToString("N")[..6];
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Script("prepare", "vars.amount = vars.requested + vars.fee; return { prepared: true };")}}
            {{B.Rule("authority", new { decisionKey = key, resultVariable = "level" })}}
            {{B.User("check", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "prepare", "authority", "check", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u, new { requested = 2_000_000_000, fee = 10_000_000, product = "خودرو" });
        var vars = (await app.Instance(r.InstanceId)).Variables;
        Assert.Equal(2_010_000_000, vars["amount"]!.GetValue<long>());
        Assert.True(vars["prepared"]!.GetValue<bool>());
        Assert.Equal("region", vars["level"]!.GetValue<string>());
    }

    [DbFact]
    public async Task SpreadOutputsSetsTheOutputColumnOfASingleOutputTable()
    {
        var u = await User("spread");
        var key = "spread-" + u.ToString("N")[..6];
        await app.WithScope(async sp =>
        {
            await sp.GetRequiredService<Raval.Modules.Bpm.Api.ProcessDefinitions>().CreateDecision(ProcessTestApp.Ctx(await app.AdminId()),
                new Raval.Modules.Bpm.Api.DecisionInput(Raval.Core.Seed.Seeder.DefaultWorkspaceId, key, "ماتریس اختیارات تسهیلات", null, DmnTests.AuthorityMatrix().ToJson(), null), default);
            return true;
        });
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}
            {{B.Rule("authority", new { decisionKey = key, resultVariable = "approval", spreadOutputs = true })}}
            {{B.Service("again", new { connector = new { type = "dmn", decisionKey = key, resultVariable = "approval2", spreadOutputs = true } })}}
            {{B.User("check", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "authority", "again", "check", "end")}}
            """));
        var r = await app.Start(p, u, new { amount = 600_000_000, product = "خودرو" });
        var vars = (await app.Instance(r.InstanceId)).Variables;
        Assert.Equal("region", vars["approval"]!.GetValue<string>());
        Assert.Equal("region", vars["approval2"]!.GetValue<string>());
        Assert.Equal("region", vars["level"]!.GetValue<string>()); // the output column, so gateways can test level
    }

    [DbFact]
    public async Task FailingStepBecomesAnIncidentAndRetryContinues()
    {
        var u = await User("inc");
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.User("first", B.UserTask(u))}}{{B.Script("risky", "if (!vars.ready) throw new Error('not ready'); vars.done = true;")}}
            {{B.User("second", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "first", "risky", "second", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u, new { ready = false });
        // the person's action succeeds; the failing script waits as an incident
        await app.Complete(u, (await app.OneTask(r.InstanceId, "first")).Id);
        var incidents = await app.Incidents(r.InstanceId);
        Assert.Single(incidents);
        Assert.Equal("risky", incidents[0].Node);
        Assert.Contains("not ready", incidents[0].Error);
        var admin = await app.AdminId();
        await app.Engine(e => e.SetVariables(ProcessTestApp.Ctx(admin), r.InstanceId, new JsonObject { ["ready"] = true }, null, default));
        Assert.Equal(1, await app.Engine(e => e.RetryIncidents(ProcessTestApp.Ctx(admin), r.InstanceId, null, default)));
        Assert.Empty(await app.Incidents(r.InstanceId));
        Assert.NotNull(await app.OneTask(r.InstanceId, "second"));
        Assert.True((await app.Instance(r.InstanceId)).Variables["done"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task MessagesSignalsAndMessageStart()
    {
        var u = await User("msg");
        var waitKey = "waiter_" + Guid.NewGuid().ToString("N")[..6];
        var waiter = B.Doc($$"""
            {{B.Start()}}{{B.Receive("waitDocs", "m_docs")}}{{B.SignalCatch("waitClose", "s_close")}}{{B.End()}}
            {{B.Flows("start", "waitDocs", "waitClose", "end")}}
            """, defs: B.Message("m_docs", "docs-received") + B.Signal("s_close", "day-closed"));
        var pw = await app.Deploy(waiter, waitKey);
        var r = await app.Start(pw, u, businessKey: "LN-9");
        // a sender process throws the message (through a job) with the same business key
        var sender = B.Doc($$"""
            {{B.Start()}}{{B.MessageThrow("send", "m_docs", new { variables = new[] { "docCount" } })}}{{B.End()}}{{B.Flows("start", "send", "end")}}
            """, defs: B.Message("m_docs", "docs-received"));
        var ps = await app.Deploy(sender);
        await app.Start(ps, u, new { docCount = 3 }, businessKey: "LN-9");
        await app.RunJobs();
        var i = await app.Instance(r.InstanceId);
        Assert.Equal(3, i.Variables["docCount"]!.GetValue<int>());
        Assert.Contains("waitClose", i.CurrentNodes);
        // signal broadcast reaches every waiting case
        Assert.Equal(1, await app.Engine(e => e.BroadcastSignal(UserContext.System(), "day-closed", null, default)));
        Assert.Equal("completed", (await app.Instance(r.InstanceId)).Status);

        // message start event
        var startKey = "msgstart_" + Guid.NewGuid().ToString("N")[..6];
        var starter = B.Doc($$"""
            <bpmn:startEvent id="start"><bpmn:messageEventDefinition messageRef="m_new"/></bpmn:startEvent>{{B.User("intake", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "intake", "end")}}
            """, defs: B.Message("m_new", "new-application-" + startKey));
        await app.Deploy(starter, startKey);
        var started = await app.Engine(e => e.CorrelateMessage(UserContext.System(), "new-application-" + startKey, null, new JsonObject { ["channel"] = "web" }, "APP-1", default));
        Assert.Equal("started", started.Status);
        var si = await app.Instance(started.InstanceId!.Value);
        Assert.Equal("APP-1", si.BusinessKey);
        Assert.Equal("web", si.Variables["channel"]!.GetValue<string>());
    }

    [DbFact]
    public async Task AsyncContinuationAndTerminateEnd()
    {
        var u = await User("async");
        var xml = B.Doc($$"""
            {{B.Start()}}
            <bpmn:scriptTask id="later" scriptFormat="javascript" camunda:asyncBefore="true"><bpmn:script>vars.ran = true;</bpmn:script></bpmn:scriptTask>
            {{B.And("split")}}{{B.User("left", B.UserTask(u))}}{{B.User("right", B.UserTask(u))}}{{B.TerminateEnd("stop")}}{{B.End()}}
            {{B.Flows("start", "later", "split")}}{{B.Flows("split", "left", "stop")}}{{B.Flows("split", "right", "end")}}
            """);
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u);
        Assert.Empty(await app.OpenTasks(r.InstanceId));
        Assert.Equal(1, await app.QueuedEngineJobs("bpm.async"));
        await app.RunJobs();
        Assert.True((await app.Instance(r.InstanceId)).Variables["ran"]!.GetValue<bool>());
        Assert.Equal(2, (await app.OpenTasks(r.InstanceId)).Count);
        await app.Complete(u, (await app.OneTask(r.InstanceId, "left")).Id);
        var i = await app.Instance(r.InstanceId);
        Assert.Equal("completed", i.Status); // terminate ends the other branch
        Assert.Empty(await app.OpenTasks(r.InstanceId));
    }

    [DbFact]
    public async Task HttpConnectorMapsResponsesAndErrors()
    {
        var u = await User("http");
        app.Http.Responder = (req, body) => req.RequestUri!.AbsolutePath switch
        {
            "/customers/0012345678" => FakeHttp.Json(200, """{"name":"مریم احمدی","risk":"low"}"""),
            "/customers/404" => FakeHttp.Json(404, """{"error":"not found"}"""),
            _ => FakeHttp.Json(500, "{}"),
        };
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Service("lookup", new { connector = new { type = "http", method = "POST", url = "https://esb.bank/customers/{{nationalCode}}",
                headers = new Dictionary<string, string> { ["X-Branch"] = "{{branch}}" }, body = "{\"id\": {{nationalCode}}, \"amount\": {{amount}}}",
                mappings = new[] { new { target = "customerName", expression = "response.body.name" } }, retries = 2 } })}}
            {{B.BoundaryError("notFound", "lookup", "Err404")}}
            {{B.User("review", B.UserTask(u))}}{{B.User("manual", B.UserTask(u))}}{{B.End()}}
            {{B.Flows("start", "lookup", "review", "end")}}{{B.Flows("notFound", "manual", "end")}}
            """, defs: B.Error("Err404", "HTTP_404"));
        var p = await app.Deploy(xml);
        var ok = await app.Start(p, u, new { nationalCode = "0012345678", amount = 1000, branch = "تهران" });
        await app.RunJobs();
        Assert.Equal("مریم احمدی", (await app.Instance(ok.InstanceId)).Variables["customerName"]!.GetValue<string>());
        Assert.NotNull(await app.OneTask(ok.InstanceId, "review"));
        var req = app.Http.Requests.Single(x => x.Url.EndsWith("0012345678"));
        Assert.Equal("POST", req.Method);
        Assert.Equal("""{"id": "0012345678", "amount": 1000}""", req.Body);
        Assert.Equal("تهران", req.Headers["X-Branch"]);
        // 404 is caught by the boundary catching HTTP_404
        var nf = await app.Start(p, u, new { nationalCode = "404", amount = 1 });
        await app.RunJobs();
        Assert.NotNull(await app.OneTask(nf.InstanceId, "manual"));
        // 500 is retried, then becomes an incident
        var broken = await app.Start(p, u, new { nationalCode = "999", amount = 1 });
        await app.RunJobs();
        Assert.Empty(await app.Incidents(broken.InstanceId));
        await app.RunJobs(TimeSpan.FromMinutes(1));
        Assert.Single(await app.Incidents(broken.InstanceId));
    }

    [DbFact]
    public async Task AnUnexpectedConnectorFailureBecomesARetryableIncident()
    {
        var u = await User("svcerr");
        app.Ai.Responder = _ => throw new InvalidOperationException("model server crashed");
        try
        {
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.Service("ask", new { connector = new { type = "ai", prompt = "خلاصهٔ پرونده", resultVariable = "summary", retries = 1 } })}}
                {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "ask", "next", "end")}}
                """));
            var r = await app.Start(p, u);
            await app.RunJobs(); // not a dead job: an incident the monitor can retry
            var incident = Assert.Single(await app.Incidents(r.InstanceId));
            Assert.Equal("ask", incident.Node);
            app.Ai.Responder = _ => "پرونده کامل است.";
            var admin = ProcessTestApp.Ctx(await app.AdminId());
            Assert.Equal(1, await app.Engine(e => e.RetryIncidents(admin, r.InstanceId, null, default)));
            await app.RunJobs();
            Assert.NotNull(await app.OneTask(r.InstanceId, "next"));
            Assert.Equal("پرونده کامل است.", (await app.Instance(r.InstanceId)).Variables["summary"]!.GetValue<string>());
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task SoapConnectorUsesXPathMappings()
    {
        var u = await User("soap");
        app.Http.Responder = (req, body) => req.RequestUri!.Host == "soap.bank"
            ? FakeHttp.Xml(200, """
                <s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><r:InquiryResponse xmlns:r="http://bank/inq">
                  <r:Status>OK</r:Status><r:Balance>1500</r:Balance></r:InquiryResponse></s:Body></s:Envelope>
                """)
            : FakeHttp.Json(500, "{}");
        var envelope = """<soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/"><soapenv:Body><Inquiry><Account>{{account}}</Account></Inquiry></soapenv:Body></soapenv:Envelope>""";
        var xml = B.Doc($$"""
            {{B.Start()}}
            {{B.Service("inquiry", new { connector = new { type = "soap", url = "https://soap.bank/inq", soapAction = "Inquiry", envelope,
                namespaces = new Dictionary<string, string> { ["r"] = "http://bank/inq" },
                mappings = new[] { new { target = "status", xpath = "string(//r:Status)" }, new { target = "balance", xpath = "number(//r:Balance)" } } } })}}
            {{B.BoundaryError("fault", "inquiry", "ErrSoap")}}
            {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.End("faultEnd")}}
            {{B.Flows("start", "inquiry", "next", "end")}}{{B.Flows("fault", "faultEnd")}}
            """, defs: B.Error("ErrSoap", "SOAP_FAULT"));
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u, new { account = "<1&2>" });
        await app.RunJobs();
        var vars = (await app.Instance(r.InstanceId)).Variables;
        Assert.Equal("OK", vars["status"]!.GetValue<string>());
        Assert.Equal(1500, vars["balance"]!.GetValue<long>());
        var sent = app.Http.Requests.Last(x => x.Url.Contains("soap.bank"));
        Assert.Contains("&lt;1&amp;2&gt;", sent.Body); // values are XML-escaped in the envelope
        Assert.Equal("\"Inquiry\"", sent.Headers["SOAPAction"]);
    }

    [DbFact]
    public async Task CancelSuspendResumeAndMigrate()
    {
        var u = await User("admin_ops");
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        var v1 = B.Doc($$"""{{B.Start()}}{{B.User("old", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "old", "end")}}""");
        var p = await app.Deploy(v1);
        var r = await app.Start(p, u);
        var task = await app.OneTask(r.InstanceId, "old");
        await app.Engine(e => e.Suspend(admin, r.InstanceId, "بررسی", default));
        var ex = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => app.Complete(u, task.Id));
        Assert.Equal("suspended", ex.Code);
        await app.Engine(e => e.Resume(admin, r.InstanceId, default));

        // version 2 renames the step; the case moves with a node mapping
        var v2 = B.Doc($$"""{{B.Start()}}{{B.User("renamed", B.UserTask(u))}}{{B.User("extra", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "renamed", "extra", "end")}}""");
        await app.WithScope(async sp =>
        {
            await sp.GetRequiredService<Raval.Modules.Bpm.Api.ProcessDefinitions>().Publish(admin, p.Id, new Raval.Modules.Bpm.Api.PublishInput(v2, null), default);
            return true;
        });
        var dry = await app.Engine(e => e.Migrate(admin, r.InstanceId, new MigrationInput(2, null, true), default));
        Assert.False(dry.Ok);
        var plan = await app.Engine(e => e.Migrate(admin, r.InstanceId, new MigrationInput(2, new Dictionary<string, string> { ["old"] = "renamed" }, false), default));
        Assert.True(plan.Applied);
        var moved = await app.OneTask(r.InstanceId, "renamed");
        Assert.Equal(task.Id, moved.Id);
        await app.Complete(u, moved.Id);
        Assert.NotNull(await app.OneTask(r.InstanceId, "extra")); // continues on version 2

        var r2 = await app.Start(p, u);
        await app.Engine(e => e.Cancel(admin, r2.InstanceId, "درخواست تکراری", default));
        var cancelled = await app.Instance(r2.InstanceId);
        Assert.Equal("cancelled", cancelled.Status);
        Assert.Empty(await app.OpenTasks(r2.InstanceId));
        Assert.True(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.audit_log where action = 'process.instance_cancelled' and object_id = @id)", new { id = r2.InstanceId.ToString() }));
    }
}
