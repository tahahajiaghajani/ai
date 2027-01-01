using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raval.Core.Ai;
using Raval.Core.Jobs;
using Raval.Core.Seed;
using Raval.Modules.Ai.Scheduling;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Bpm;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Ai;

/// <summary>
/// Process AI tasks against the real AI gateway, scheduler and job worker (a fake model server): what happens to the
/// call a task is waiting for when the service stops or the case goes on without it.
/// </summary>
public class AiTaskRealGatewayTests
{
    private static readonly object Ask = new { connector = new { type = "ai", prompt = "خلاصهٔ پرونده", resultVariable = "summary", retries = 3 } };

    /// <summary>Deploys {start → AI task "ask" → user task "next" → end} (and what <paramref name="more"/> adds, with
    /// «{clerk}» for the clerk's id) and starts a case; returns it and the administrator who designed the process.</summary>
    private static async Task<(Guid Instance, Guid Admin)> StartCase(AiTestApp app, string more = "")
    {
        var admin = await app.CreateUser("admin_" + Guid.NewGuid().ToString("N")[..6], admin: true);
        var clerk = await app.CreateUser("clerk_" + Guid.NewGuid().ToString("N")[..6]);
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.Service("ask", Ask)}}{{B.User("next", B.UserTask(clerk))}}{{B.End()}}{{B.Flows("start", "ask", "next", "end")}}
            {{more.Replace("{clerk}", clerk.ToString())}}
            """);
        ProcessRow p;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var defs = scope.ServiceProvider.GetRequiredService<ProcessDefinitions>();
            var who = ProcessTestApp.Ctx(admin, "designer");
            var id = await defs.Create(who, new ProcessInput(Seeder.DefaultWorkspaceId, "p" + Guid.NewGuid().ToString("N")[..10], "فرایند", null, null, null, null), default);
            await defs.Publish(who, id, new PublishInput(xml, "test"), default);
            p = await defs.Get(id, default);
        }
        await using (var scope = app.Services.CreateAsyncScope())
            return ((await scope.ServiceProvider.GetRequiredService<ProcessEngine>().Start(ProcessTestApp.Ctx(clerk), p, new StartInput([]), default)).InstanceId, admin);
    }

    private static string? JobStatus(AiTestApp app, Guid instance) =>
        app.Database.Db.Scalar<string?>("select status from core.jobs where payload->>'instanceId' = @id and kind = 'bpm.service.ai' order by created_at desc limit 1",
            new { id = instance.ToString() }).Result;

    /// <summary>A model server that takes one request at a time, busy with a person's question until the test lets it answer.</summary>
    private static async Task<(FakeLlm Server, Task<ChatResult> Person)> BusyModel(AiTestApp app, string host)
    {
        var (_, server) = await app.Provider(host, maxConcurrency: 1);
        server.ChatGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var person = app.Ai.Chat(new ChatRequest { Messages = [ChatMessage.User("پرسش")] }, new AiCaller(Guid.CreateVersion7(), "assistant"));
        await Wait.Until(() => server.ChatCount >= 1, 10_000, "the person's question runs");
        return (server, person);
    }

    [DbFact]
    public async Task StoppingTheServiceGivesAnAiTaskWaitingForTheModelBack()
    {
        var app = new AiTestApp();
        await app.InitializeAsync();
        FakeLlm? server = null;
        try
        {
            (_, server) = await app.Provider("llm-restart");
            server.ChatGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // the model works on it
            var (instance, _) = await StartCase(app);
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Ai);
            await Wait.Until(() => server.ChatCount >= 1, 30_000, "the AI task's call reaches the model");

            // the Windows service is stopped (an update, an upgrade, a restart) the way the host stops: the application
            // stopping first, then the hosted services in reverse order of registration — the AI module's long before the
            // job worker's (AiBackground disposes the scheduler, the bundled runtime then kills its llama-server processes,
            // up to 5 s each), the job worker registered first and stopping last
            app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
            app.Services.GetRequiredService<AiScheduler>().Dispose();
            await Task.Delay(2000);
            await app.App.StopAsync();

            // the case still waits at the AI task, which runs again after the restart: no step skipped «without an answer»
            var vars = await app.Database.Db.Scalar<string>("select variables::text from bpm.instances where id = @instance", new { instance });
            Assert.DoesNotContain("unavailable", vars);
            Assert.Empty(await app.Database.Db.Query<string>("select node_id from bpm.tasks where instance_id = @instance and status = 'open'", new { instance }));
            var job = await app.Database.Db.One<(string Status, int Attempts)>(
                "select status, attempts from core.jobs where payload->>'instanceId' = @id and kind = 'bpm.service.ai'", new { id = instance.ToString() });
            Assert.Equal(("queued", 0), job);
        }
        finally
        {
            server?.ChatGate?.TrySetResult();
            await app.DisposeAsync();
        }
    }

    [DbFact]
    public async Task AnAiTaskWhoseModelWritesNothingHasNothingForItsAnswer()
    {
        var app = new AiTestApp();
        await app.InitializeAsync();
        try
        {
            // «write the defects; if there are none, write nothing»: an answer, not a model that is not there
            var (_, server) = await app.Provider("llm-nothing");
            server.Reply = _ => "";
            var (instance, _) = await StartCase(app);
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Ai);
            await Wait.Until(() => JobStatus(app, instance) == "done", 30_000, "the AI task's job ends");
            var vars = System.Text.Json.Nodes.JsonNode.Parse((await app.Database.Db.Scalar<string>("select variables::text from bpm.instances where id = @instance", new { instance }))!)!;
            Assert.Equal(("", "ok"), (vars["summary"]?.GetValue<string>(), vars["summaryStatus"]?.GetValue<string>()));
            Assert.Equal(1, server.ChatCount);
        }
        finally { await app.DisposeAsync(); }
    }

    [DbFact]
    public async Task CancellingACaseTakesItsAiTaskOutOfTheAiQueue()
    {
        var app = new AiTestApp();
        await app.InitializeAsync();
        FakeLlm? server = null;
        try
        {
            (server, var person) = await BusyModel(app, "llm-cancel");
            var (instance, admin) = await StartCase(app);
            var scheduler = app.Services.GetRequiredService<AiScheduler>();
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Ai);
            await Wait.Until(() => scheduler.Waiting >= 1, 30_000, "the AI task waits in the AI queue");

            // the case is cancelled while its AI task waits for the model: the call leaves the AI queue at once …
            await using (var scope = app.Services.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<ProcessEngine>().Cancel(ProcessTestApp.Ctx(admin), instance, "اشتباه ثبت شد", default);
            await Wait.Until(() => scheduler.Waiting == 0, 5_000, "the cancelled case's call leaves the AI queue");
            await Wait.Until(() => JobStatus(app, instance) == "done", 5_000, "the AI task's job ends");
            // … so the slot the person's answer frees goes to nobody: the model is not asked for the cancelled case
            server.ChatGate!.TrySetResult();
            await person;
            await Task.Delay(500);
            Assert.Equal(1, server.ChatCount);
        }
        finally
        {
            server?.ChatGate?.TrySetResult();
            await app.DisposeAsync();
        }
    }

    [DbFact]
    public async Task ATimerThatTakesTheCaseOnFromItsAiTaskTakesTheCallOutOfTheAiQueue()
    {
        var app = new AiTestApp();
        await app.InitializeAsync();
        FakeLlm? server = null;
        try
        {
            (server, var person) = await BusyModel(app, "llm-timer");
            // the AI task may take two seconds at most: an interrupting timer hands the case to a person instead
            var (instance, _) = await StartCase(app, $$"""
                {{B.BoundaryTimer("slow", "ask", "PT2S")}}{{B.User("byHand", new { assignment = new { rule = "user", principals = new[] { new { type = "user", id = "{clerk}" } } } })}}
                {{B.End("end2")}}{{B.Flows("slow", "byHand", "end2")}}
                """);
            var scheduler = app.Services.GetRequiredService<AiScheduler>();
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Ai);
            await Wait.Until(() => scheduler.Waiting >= 1, 30_000, "the AI task waits in the AI queue");
            await Wait.Until(() => app.Database.Db.Scalar<long>("select count(*) from bpm.tasks where instance_id = @instance and node_id = 'byHand' and status = 'open'",
                new { instance }).Result == 1, 20_000, "the timer took the case on");
            await Wait.Until(() => scheduler.Waiting == 0, 5_000, "the call the case no longer waits for leaves the AI queue");
            server.ChatGate!.TrySetResult();
            await person;
            await Task.Delay(500);
            Assert.Equal(1, server.ChatCount);
        }
        finally
        {
            server?.ChatGate?.TrySetResult();
            await app.DisposeAsync();
        }
    }
}
