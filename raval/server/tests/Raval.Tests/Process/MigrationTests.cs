using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Auth;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>Moving running cases to another version keeps what they wait for: events behind gateways, joins, boundary messages.</summary>
public class MigrationTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private async Task<Guid> User(string prefix) => await app.CreateUser(prefix + "_" + Guid.NewGuid().ToString("N")[..6]);

    private async Task Publish(ProcessRow p, string xml) => await app.WithScope(async sp =>
    {
        await sp.GetRequiredService<ProcessDefinitions>().Publish(ProcessTestApp.Ctx(await app.AdminId()), p.Id, new PublishInput(xml, null), default);
        return true;
    });

    private async Task<MigrationResult> Migrate(Guid instanceId, int version, bool dryRun = false, Dictionary<string, string>? mapping = null) =>
        await app.Engine(async e => await e.Migrate(ProcessTestApp.Ctx(await app.AdminId()), instanceId, new MigrationInput(version, mapping, dryRun), default));

    [DbFact]
    public async Task ACaseWaitingAtAnEventGatewayStillHearsItsEvents()
    {
        var u = await User("mg_evgw");
        var name = "reply-" + Guid.NewGuid().ToString("N")[..6];
        string Xml(string extra) => B.Doc($$"""
            {{B.Start()}}{{B.EventGw("eg")}}{{B.MessageCatch("reply", "m_reply")}}{{B.Timer("expire", "P3D")}}
            {{B.User("handle", B.UserTask(u))}}{{extra}}{{B.End("timeoutEnd", "منقضی")}}{{B.End()}}
            {{B.Flows("start", "eg")}}{{B.Flow("eg", "reply")}}{{B.Flow("eg", "expire")}}{{B.Flows("reply", "handle", "end")}}{{B.Flows("expire", "timeoutEnd")}}
            """, defs: B.Message("m_reply", name));
        var p = await app.Deploy(Xml(""));
        var r = await app.Start(p, u, businessKey: "EG-1");
        var due = await app.Database.Db.Scalar<DateTime>("select due_at from bpm.timers where instance_id = @id and status = 'waiting'", new { id = r.InstanceId });
        await Publish(p, Xml(B.User("unused", B.UserTask(u))));
        Assert.True((await Migrate(r.InstanceId, 2)).Applied);
        // the timer keeps its due time, the message subscription survives
        Assert.Equal(due, await app.Database.Db.Scalar<DateTime>("select due_at from bpm.timers where instance_id = @id and status = 'waiting'", new { id = r.InstanceId }));
        var delivered = await app.Engine(e => e.CorrelateMessage(UserContext.System(), name, "EG-1", new JsonObject { ["answer"] = "بله" }, null, default));
        Assert.Equal("delivered", delivered.Status);
        Assert.NotNull(await app.OneTask(r.InstanceId, "handle"));
        Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from bpm.timers where instance_id = @id and status = 'waiting'", new { id = r.InstanceId }));
    }

    [DbFact]
    public async Task AJoinStillFiresWhenTheArrivedBranchGetsANewFlow()
    {
        var a = await User("mg_join_a");
        var b = await User("mg_join_b");
        var v1 = B.Doc($$"""
            {{B.Start()}}{{B.And("split")}}{{B.User("ta", B.UserTask(a))}}{{B.User("tb", B.UserTask(b))}}{{B.And("join")}}{{B.User("after", B.UserTask(a))}}{{B.End()}}
            {{B.Flows("start", "split")}}{{B.Flows("split", "ta", "join")}}{{B.Flows("split", "tb", "join")}}{{B.Flows("join", "after", "end")}}
            """);
        var p = await app.Deploy(v1);
        var r = await app.Start(p, a);
        await app.Complete(a, (await app.OneTask(r.InstanceId, "ta")).Id); // ta's token now waits at the join
        // version 2 puts a review before the join on ta's branch: the flow into the join gets a new id
        var v2 = B.Doc($$"""
            {{B.Start()}}{{B.And("split")}}{{B.User("ta", B.UserTask(a))}}{{B.User("review", B.UserTask(a))}}{{B.User("tb", B.UserTask(b))}}{{B.And("join")}}
            {{B.User("after", B.UserTask(a))}}{{B.End()}}
            {{B.Flows("start", "split")}}{{B.Flows("split", "ta", "review", "join")}}{{B.Flows("split", "tb", "join")}}{{B.Flows("join", "after", "end")}}
            """);
        await Publish(p, v2);
        var dry = await Migrate(r.InstanceId, 2, dryRun: true);
        Assert.True(dry.Ok, string.Join(" | ", dry.Errors));
        Assert.True((await Migrate(r.InstanceId, 2)).Applied);
        await app.Complete(b, (await app.OneTask(r.InstanceId, "tb")).Id);
        Assert.NotNull(await app.OneTask(r.InstanceId, "after")); // the join fired

        // a waiting branch that reaches no flow into the join in the target version: the plan says so instead of a stuck case
        var current = await app.WithScope(sp => sp.GetRequiredService<ProcessDefinitions>().Get(p.Id, default));
        var r2 = await app.Start(current, a); // version 2 now
        await app.Complete(a, (await app.OneTask(r2.InstanceId, "ta")).Id);
        await app.Complete(a, (await app.OneTask(r2.InstanceId, "review")).Id);
        var v3 = B.Doc($$"""
            {{B.Start()}}{{B.And("split")}}{{B.User("tb", B.UserTask(b))}}{{B.User("tc", B.UserTask(b))}}{{B.And("join")}}{{B.User("after", B.UserTask(a))}}{{B.End()}}
            {{B.Flows("start", "split")}}{{B.Flows("split", "tb", "join")}}{{B.Flows("split", "tc", "join")}}{{B.Flows("join", "after", "end")}}
            """);
        await Publish(p, v3);
        var bad = await Migrate(r2.InstanceId, 3, dryRun: true);
        Assert.False(bad.Ok);
        Assert.Contains(bad.Errors, e => e.Contains("دروازه"));
    }

    [DbFact]
    public async Task BoundaryMessagesAreReArmedWithTheirCorrelationKey()
    {
        var u = await User("mg_corr");
        var name = "cancelled-" + Guid.NewGuid().ToString("N")[..6];
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.User("work", B.UserTask(u))}}
            <bpmn:boundaryEvent id="cancel" attachedToRef="work" cancelActivity="true">{{B.Ext(new { correlationKey = "orderId" })}}<bpmn:messageEventDefinition messageRef="m_cancel"/></bpmn:boundaryEvent>
            {{B.End()}}{{B.End("cancelledEnd", "لغو سفارش")}}{{B.Flows("start", "work", "end")}}{{B.Flows("cancel", "cancelledEnd")}}
            """, defs: B.Message("m_cancel", name));
        var p = await app.Deploy(xml);
        var r = await app.Start(p, u, new { orderId = "O-7" }, businessKey: "CASE-77");
        await Publish(p, xml);
        Assert.True((await Migrate(r.InstanceId, 2)).Applied);
        var delivered = await app.Engine(e => e.CorrelateMessage(UserContext.System(), name, "O-7", null, null, default));
        Assert.Equal("delivered", delivered.Status);
        var i = await app.Instance(r.InstanceId);
        Assert.Equal("completed", i.Status);
        Assert.Equal("لغو سفارش", i.EndReason);
    }
}
