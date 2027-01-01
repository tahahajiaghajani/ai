using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Three steps, each kept with its row: the second breaks once after it was written, or waits for the test.</summary>
public sealed class SteppedJob(Db db) : IJobHandler
{
    /// <summary>Of each run: its job, its attempt and the steps done before it.</summary>
    public static readonly ConcurrentQueue<(Guid Job, int Attempt, int Done)> Runs = new();
    /// <summary>What the second step of a job named here waits for, deaf to its token.</summary>
    public static readonly ConcurrentDictionary<string, TaskCompletionSource> Held = new();
    public static readonly ConcurrentQueue<string> Refused = new();

    public string Kind => "test.steps";
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var (name, done) = (job.Get("name", ""), job.Get("done", 0));
        Runs.Enqueue((job.Id, job.Attempt, done));
        for (var step = done + 1; step <= 3; step++)
            await db.Tx(async (c, tx) =>
            {
                await c.ExecuteAsync(tx.Cmd("insert into core.test_steps (job, step) values (@job, @step)", new { job = job.Id, step }));
                if (step == 2 && Held.TryGetValue(name, out var gate)) await gate.Task;
                try { await job.Keep(tx, new JsonObject { ["done"] = step }); }
                catch (InvalidOperationException)
                {
                    Refused.Enqueue(name);
                    throw;
                }
                if (step == 2 && job.Get("breaks", false) && job.Attempt == 1) throw new IOException("the connection is gone");
            });
        return JobOutcome.Done(new JsonObject { ["steps"] = job.Get("done", 0) });
    }
}

/// <summary>What a job keeps of its way (<see cref="JobContext.Keep"/>) is written with the step it is about, and the next run
/// starts from there.</summary>
public class JobStateTests(TestApp app) : IClassFixture<TestApp>, IAsyncLifetime
{
    private JobQueue Queue => app.Services.GetRequiredService<JobQueue>();
    private Db Db => app.Database.Db;

    public async Task InitializeAsync()
    {
        app.Services.GetRequiredService<JobRegistry>().Add("test.steps", Lanes.System, typeof(SteppedJob));
        await Db.Exec("create table if not exists core.test_steps (job uuid not null, step int not null)");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<JobRow> Until(Guid id, Func<JobRow, bool> done)
    {
        for (var i = 0; i < 200 && !done((await Queue.Get(id))!); i++) await Task.Delay(50);
        return (await Queue.Get(id))!;
    }

    private async Task<List<int>> Steps(Guid job) => (await Db.Query<int>("select step from core.test_steps where job = @job order by step", new { job })).ToList();

    [DbFact]
    public async Task TheNextAttemptGoesOnAfterTheLastStepThatWasKept()
    {
        var id = await Queue.Enqueue(Lanes.System, "test.steps", new { name = "breaks", breaks = true });
        // the second step broke after it was written: it is undone with what was kept of it
        var broken = await Until(id, j => j.Attempts == 1 && j.Status == "queued" && j.LastError is not null);
        Assert.Equal((1, true), (broken.Payload!["done"]!.GetValue<int>(), broken.Payload["breaks"]!.GetValue<bool>()));
        Assert.Equal([1], await Steps(id));
        await Db.Exec("update core.jobs set run_at = now() where id = @id", new { id });
        var job = await Until(id, j => j.Status == "done");
        Assert.Equal(("done", 3), (job.Status, job.Result!["steps"]!.GetValue<int>()));
        Assert.Equal([1, 2, 3], await Steps(id));
        Assert.Equal([(1, 0), (2, 1)], SteppedJob.Runs.Where(r => r.Job == id).Select(r => (r.Attempt, r.Done)));
    }

    [DbFact]
    public async Task ARunWhoseJobIsNoLongerItsOwnKeepsNothing()
    {
        var gate = SteppedJob.Held["cancelled"] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = await Queue.Enqueue(Lanes.System, "test.steps", new { name = "cancelled" });
        try
        {
            for (var i = 0; i < 200 && (await Steps(id)).Count == 0; i++) await Task.Delay(50);
            Assert.Equal([1], await Steps(id));
            await Queue.Cancel(id);
        }
        finally { gate.TrySetResult(); }
        for (var i = 0; i < 200 && !SteppedJob.Refused.Contains("cancelled"); i++) await Task.Delay(50);
        Assert.Contains("cancelled", SteppedJob.Refused);
        var job = await Until(id, j => j.Status == "cancelled");
        Assert.Equal(("cancelled", 1), (job.Status, job.Payload!["done"]!.GetValue<int>()));
        Assert.Equal([1], await Steps(id));
    }
}
