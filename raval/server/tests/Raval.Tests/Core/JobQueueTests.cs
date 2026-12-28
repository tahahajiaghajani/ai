using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Jobs;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

public sealed class EchoJob : IJobHandler
{
    public static int Runs;
    public string Kind => "test.echo";
    public string Lane => Lanes.System;
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        Interlocked.Increment(ref Runs);
        if (job.Get("fail", false) && job.Attempt < 2) return Task.FromResult(JobOutcome.Retry("first attempt fails", TimeSpan.Zero));
        return Task.FromResult(JobOutcome.Done(new JsonObject { ["echo"] = job.Get("text", "") }));
    }
}

public class JobQueueTests(TestApp app) : IClassFixture<TestApp>
{
    [DbFact]
    public async Task RunsRetriesAndDedupes()
    {
        var registry = app.Services.GetRequiredService<JobRegistry>();
        registry.Add("test.echo", Lanes.System, typeof(EchoJob));
        var queue = app.Services.GetRequiredService<JobQueue>();
        var a = await queue.Enqueue(Lanes.System, "test.echo", new { text = "سلام" });
        var b = await queue.Enqueue(Lanes.System, "test.echo", new { text = "x", fail = true });
        var d1 = await queue.Enqueue(Lanes.System, "test.echo", new { text = "d" }, new EnqueueOptions(DedupeKey: "same", RunAt: DateTime.UtcNow.AddHours(1)));
        var d2 = await queue.Enqueue(Lanes.System, "test.echo", new { text = "d" }, new EnqueueOptions(DedupeKey: "same", RunAt: DateTime.UtcNow.AddHours(1)));
        Assert.Equal(d1, d2);
        for (var i = 0; i < 100; i++)
        {
            var ja = await queue.Get(a);
            var jb = await queue.Get(b);
            if (ja!.Status == "done" && jb!.Status == "done") break;
            await Task.Delay(100);
        }
        Assert.Equal("done", (await queue.Get(a))!.Status);
        Assert.Equal("سلام", (await queue.Get(a))!.Result!["echo"]!.GetValue<string>());
        Assert.Equal("done", (await queue.Get(b))!.Status);
    }
}
