using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Ai;
using Raval.Core.Jobs;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// A process AI task waits for a model: in the AI queue behind people at the assistant, and not at all under memory
/// pressure (background work is not admitted). That wait must never hold a worker of the engine lane, where timers,
/// SLA warnings, escalations, continuations and automations run.
/// </summary>
public class AiTaskLaneTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private async Task<Guid> User(string p) => await app.CreateUser(p + "_" + Guid.NewGuid().ToString("N")[..6]);

    private static string AiProcess(Guid u, int retries = 3) => B.Doc($$"""
        {{B.Start()}}{{B.Service("ask", new { connector = new { type = "ai", prompt = "خلاصهٔ پرونده", resultVariable = "summary", retries } })}}
        {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "ask", "next", "end")}}
        """);

    [DbFact]
    public async Task AnAiServiceTaskIsQueuedInTheAiLane()
    {
        var u = await User("ailane");
        var p = await app.Deploy(AiProcess(u));
        var r = await app.Start(p, u);
        var job = await app.Database.Db.One<(string Lane, string Kind)>(
            "select lane, kind from core.jobs where payload->>'instanceId' = @id and status = 'queued'", new { id = r.InstanceId.ToString() });
        Assert.Equal(Lanes.Ai, job.Lane);
        await app.RunJobs();
        Assert.NotNull(await app.OneTask(r.InstanceId, "next"));
    }

    [DbFact]
    public async Task ABusyModelPutsTheCaseBackWithoutUsingUpItsAttempts()
    {
        var u = await User("aibusy");
        var p = await app.Deploy(AiProcess(u, retries: 1));
        app.Ai.Responder = _ => throw new AiBusyException(45, "صف هوش مصنوعی پر است؛ کمی بعد دوباره تلاش کنید.");
        try
        {
            var r = await app.Start(p, u);
            await app.RunJobs();
            // busy is not a failure: no incident, the attempt is given back and the job comes again after Retry-After
            Assert.Empty(await app.Incidents(r.InstanceId));
            var job = await app.Database.Db.One<(int Attempts, DateTime RunAt)>(
                "select attempts, run_at from core.jobs where payload->>'instanceId' = @id and status = 'queued'", new { id = r.InstanceId.ToString() });
            Assert.Equal(0, job.Attempts);
            Assert.True(job.RunAt >= app.Clock.UtcNow.AddSeconds(40), $"run again at {job.RunAt:O}");
            app.Ai.Responder = _ => "پرونده کامل است.";
            await app.RunJobs(TimeSpan.FromMinutes(1));
            Assert.NotNull(await app.OneTask(r.InstanceId, "next"));
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task SuspendingAndResumingACaseWhoseAiTaskWaitsForTheModelAsksItOnce()
    {
        var u = await User("airesume");
        var p = await app.Deploy(AiProcess(u, retries: 3));
        var admin = ProcessTestApp.Ctx(await app.AdminId());
        var asked = 0;
        app.Ai.Responder = _ => throw new AiBusyException(45, "صف هوش مصنوعی پر است؛ کمی بعد دوباره تلاش کنید.");
        try
        {
            var r = await app.Start(p, u);
            await app.RunJobs(); // busy: the task's job comes back in 45 s
            await app.Engine(e => e.Suspend(admin, r.InstanceId, "بررسی", default));
            await app.Engine(e => e.Resume(admin, r.InstanceId, default));
            app.Ai.Responder = _ =>
            {
                // two AI-lane workers: while the model answers one job, a second job of the task (if any) runs too
                if (Interlocked.Increment(ref asked) == 1) Task.Run(() => app.RunJobs()).GetAwaiter().GetResult();
                return "پرونده کامل است.";
            };
            await app.RunJobs(TimeSpan.FromMinutes(1));
            Assert.NotNull(await app.OneTask(r.InstanceId, "next"));
            Assert.Equal(1, asked);
            // the job deferred before the suspension was withdrawn; the one Resume queued asked the model
            var jobs = await app.Database.Db.Query<string>(
                "select status from core.jobs where payload->>'instanceId' = @id and kind = 'bpm.service.ai' order by created_at, id", new { id = r.InstanceId.ToString() });
            Assert.Equal(["cancelled", "done"], jobs);
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task OnlyTheJobAnAiTaskWaitsForCallsTheModel()
    {
        var u = await User("aiowner");
        var p = await app.Deploy(AiProcess(u));
        var asked = 0;
        app.Ai.Responder = _ =>
        {
            // two AI-lane workers: while the model answers one job, the other runs too
            if (Interlocked.Increment(ref asked) == 1) Task.Run(() => app.RunJobs()).GetAwaiter().GetResult();
            return "پاسخ";
        };
        try
        {
            var r = await app.Start(p, u);
            // a second job for the same wait (one queued before the case was resumed, a job copied by hand …)
            await app.Database.Db.Exec("""
                insert into core.jobs (id, lane, kind, payload, priority, run_at, max_attempts)
                select gen_random_uuid(), lane, kind, payload, priority, run_at - interval '1 second', max_attempts from core.jobs
                where payload->>'instanceId' = @id and kind = 'bpm.service.ai'
                """, new { id = r.InstanceId.ToString() });
            await app.RunJobs();
            Assert.Equal(1, asked);
            Assert.NotNull(await app.OneTask(r.InstanceId, "next"));
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task AModelThatWorksOnTheTaskUntilItsDeadlineUsesUpItsAttempts()
    {
        var u = await User("aideadline");
        var p = await app.Deploy(AiProcess(u, retries: 2));
        var asked = 0;
        // what the AI scheduler throws when the model worked on the call until its deadline (a long prompt on a CPU model,
        // a model looping to its token limit): not "busy", a failed attempt
        app.Ai.Responder = _ =>
        {
            Interlocked.Increment(ref asked);
            throw new AiBusyException(30, "پاسخ مدل بیش از حد طول کشید؛ کمی بعد دوباره تلاش کنید.") { ModelTimedOut = true };
        };
        try
        {
            var r = await app.Start(p, u);
            for (var i = 0; i < 6; i++) await app.RunJobs(TimeSpan.FromMinutes(31));
            // retried once, then an incident: not asked again every 30 s for ever with the case waiting silently
            Assert.Equal(2, asked);
            var incident = Assert.Single(await app.Incidents(r.InstanceId));
            Assert.Equal("ask", incident.Node);
            Assert.Contains("بیش از حد طول کشید", incident.Error);
        }
        finally { app.Ai.Responder = null; }
    }

    [DbFact]
    public async Task UnderMemoryPressureAnAiTaskWaitsWithoutHoldingAWorker()
    {
        var u = await User("aipressure");
        var p = await app.Deploy(AiProcess(u, retries: 1));
        var asked = 0;
        app.Ai.Responder = _ => { Interlocked.Increment(ref asked); return "پاسخ"; };
        app.Ai.Pressure = "high";
        try
        {
            var r = await app.Start(p, u);
            await app.RunJobs();
            Assert.Equal(0, asked); // background work is not admitted now: the model is not even asked
            Assert.Empty(await app.Incidents(r.InstanceId));
            app.Ai.Pressure = "normal";
            await app.RunJobs(TimeSpan.FromMinutes(2));
            Assert.Equal(1, asked);
            Assert.NotNull(await app.OneTask(r.InstanceId, "next"));
        }
        finally
        {
            app.Ai.Responder = null;
            app.Ai.Pressure = "normal";
        }
    }
}

/// <summary>The real job worker: AI tasks waiting for a model leave the engine lane's workers to timers.</summary>
public class AiTaskWorkerTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    [DbFact]
    public async Task ABusyModelGivesBackOnlyItsOwnAttemptSoAFlappingTaskStillBecomesAnIncident()
    {
        // the real worker runs the AI lane
        var settings = app.Services.GetRequiredService<SettingsService>();
        var q = await settings.Get<QueueSettings>();
        q.PausedLanes = ["engine"];
        await settings.Set(q, null);
        var worker = app.Services.GetRequiredService<JobWorker>();
        var u = await app.CreateUser("aiflap_" + Guid.NewGuid().ToString("N")[..6]);
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.Service("ask", new { connector = new { type = "ai", prompt = "خلاصه", resultVariable = "summary", retries = 2, onUnavailable = "wait" } })}}
            {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "ask", "next", "end")}}
            """));
        async Task<(int Attempts, string Status, double RunsIn)> Job(Guid id) =>
            await app.Database.Db.One<(int, string, double)>("""
                select attempts, status, extract(epoch from run_at - now())::float8 from core.jobs
                where payload->>'instanceId' = @id and kind = 'bpm.service.ai'
                """, new { id = id.ToString() });
        async Task RunNow(Guid id)
        {
            await app.Database.Db.Exec("update core.jobs set run_at = now() where payload->>'instanceId' = @id and kind = 'bpm.service.ai' and status = 'queued'",
                new { id = id.ToString() });
            worker.Wake(Lanes.Ai);
        }
        try
        {
            // the model is down (its provider's circuit is open): with onUnavailable "wait" a try is a failed attempt, retried in 5 min
            app.Ai.Available = false;
            var r = await app.Start(p, u);
            worker.Wake(Lanes.Ai);
            await Raval.Tests.Ai.Wait.Until(() => Job(r.InstanceId).Result is { Status: "queued", RunsIn: > 120 }, 20_000, "a failed attempt");
            Assert.Equal(1, (await Job(r.InstanceId)).Attempts);
            // it is back but busy: "not now" gives back the attempt of that run, not the failure before it
            app.Ai.Available = true;
            app.Ai.Responder = _ => throw new AiBusyException(45, "صف هوش مصنوعی پر است؛ کمی بعد دوباره تلاش کنید.");
            await RunNow(r.InstanceId);
            await Raval.Tests.Ai.Wait.Until(() => Job(r.InstanceId).Result is { Status: "queued", RunsIn: > 10 and < 60 }, 20_000, "deferred");
            Assert.Equal(1, (await Job(r.InstanceId)).Attempts);
            // down again: the second failure is the last of retries = 2, and the case gets an incident
            app.Ai.Responder = null;
            app.Ai.Available = false;
            await RunNow(r.InstanceId);
            await Raval.Tests.Ai.Wait.Until(() => app.Incidents(r.InstanceId).Result.Count > 0, 20_000, "an incident after two failed attempts");
        }
        finally
        {
            app.Ai.Available = true;
            app.Ai.Responder = null;
            q.PausedLanes = ["engine", "ai"];
            await settings.Set(q, null);
        }
    }

    [DbFact]
    public async Task TimersFireWhileAiTasksWaitForTheModel()
    {
        // the real worker runs this fixture's jobs, with two engine workers (the laptop sizing of the load test)
        var settings = app.Services.GetRequiredService<SettingsService>();
        var q = await settings.Get<QueueSettings>();
        q.PausedLanes = [];
        q.LaneConcurrency = new Dictionary<string, int>(q.LaneConcurrency) { ["engine"] = 2 };
        await settings.Set(q, null);
        var u = await app.CreateUser("aiwait_" + Guid.NewGuid().ToString("N")[..6]);
        var gate = new TaskCompletionSource();
        var waiting = 0;
        app.Ai.Responder = _ =>
        {
            Interlocked.Increment(ref waiting);
            gate.Task.Wait(TimeSpan.FromSeconds(30)); // the model does not answer (queue full, memory pressure, a slow model)
            return "پاسخ";
        };
        try
        {
            var ai = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.Service("ask", new { connector = new { type = "ai", prompt = "خلاصه", resultVariable = "summary" } })}}
                {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "ask", "next", "end")}}
                """));
            var timer = await app.Deploy(B.Doc($$"""
                {{B.Start()}}{{B.Timer("wait", "PT1S")}}{{B.User("after", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "wait", "after", "end")}}
                """));
            var a1 = await app.Start(ai, u);
            var a2 = await app.Start(ai, u);
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Engine);
            app.Services.GetRequiredService<JobWorker>().Wake(Lanes.Ai);
            await Raval.Tests.Ai.Wait.Until(() => Volatile.Read(ref waiting) >= 1, 15_000, "an AI task asks the model");
            var t = await app.Start(timer, u);
            var started = DateTime.UtcNow;
            await Raval.Tests.Ai.Wait.Until(() => app.OpenTasks(t.InstanceId).Result.Any(x => x.NodeId == "after"), 15_000, "the 1-second timer fired");
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(12));
            Assert.Empty(await app.OpenTasks(a1.InstanceId));
            Assert.Empty(await app.OpenTasks(a2.InstanceId));
        }
        finally
        {
            gate.TrySetResult();
            app.Ai.Responder = null;
            q.PausedLanes = ["engine"];
            await settings.Set(q, null);
        }
    }
}
