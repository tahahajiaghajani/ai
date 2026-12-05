using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
    /// <summary>Deploys {start → AI task "ask" → user task "next" → end} and starts a case.</summary>
    private static async Task<Guid> StartCase(AiTestApp app, object? connector = null)
    {
        var admin = await app.CreateUser("admin_" + Guid.NewGuid().ToString("N")[..6], admin: true);
        var clerk = await app.CreateUser("clerk_" + Guid.NewGuid().ToString("N")[..6]);
        var xml = B.Doc($$"""
            {{B.Start()}}{{B.Service("ask", new { connector = connector ?? new { type = "ai", prompt = "خلاصهٔ پرونده", resultVariable = "summary", retries = 3 } })}}
            {{B.User("next", B.UserTask(clerk))}}{{B.End()}}{{B.Flows("start", "ask", "next", "end")}}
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
            return (await scope.ServiceProvider.GetRequiredService<ProcessEngine>().Start(ProcessTestApp.Ctx(clerk), p, new StartInput([]), default)).InstanceId;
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
            var instance = await StartCase(app);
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
}
