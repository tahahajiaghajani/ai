using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.App.Web;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Jobs;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Waits for its cancellation, which comes only from its time limit.</summary>
public sealed class HangingJob : IJobHandler
{
    public string Kind => "test.hang";
    public string Lane => Lanes.System;
    public TimeSpan? TimeLimit => TimeSpan.FromSeconds(1);

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return JobOutcome.Done();
    }
}

/// <summary>A call that never looks at the token (a hung connector, an LDAP bind without a timeout).</summary>
public sealed class DeafJob : IJobHandler
{
    public static readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public static int Finished;
    public string Kind => "test.deaf";
    public string Lane => Lanes.Reports;
    public TimeSpan? TimeLimit => TimeSpan.FromSeconds(1);

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        await Release.Task;
        Interlocked.Increment(ref Finished);
        return JobOutcome.Done();
    }
}

/// <summary>Never looks at its token: each run waits until the test lets that run (by its number) go.</summary>
public sealed class DeafRunsJob : IJobHandler
{
    private static int _runs;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, TaskCompletionSource> Gates = new();
    public static TaskCompletionSource Gate(int run) => Gates.GetOrAdd(run, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    public string Kind => "test.deaf_runs";
    public string Lane => Lanes.Engine;
    public TimeSpan? TimeLimit => TimeSpan.FromSeconds(1);

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        await Gate(Interlocked.Increment(ref _runs)).Task;
        return JobOutcome.Done();
    }
}

public sealed class QuickReportJob : IJobHandler
{
    public string Kind => "test.quick";
    public string Lane => Lanes.Reports;
    public Task<JobOutcome> Handle(JobContext job, CancellationToken ct) => Task.FromResult(JobOutcome.Done(new JsonObject { ["ok"] = true }));
}

/// <summary>Every job runs under a time limit: a hung job is cancelled and retried, and one that ignores its cancellation
/// gives its worker back.</summary>
public class JobTimeLimitTests(TestApp app) : IClassFixture<TestApp>
{
    private JobQueue Queue => app.Services.GetRequiredService<JobQueue>();
    private Db Db => app.Database.Db;

    private async Task<JobRow> Until(Guid id, Func<JobRow, bool> done, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var j = (await Queue.Get(id))!;
            if (done(j) || DateTime.UtcNow > until) return j;
            await Task.Delay(100);
        }
    }

    [DbFact]
    public async Task AHungJobIsCancelledAtItsTimeLimitAndRetriedUntilItsAttemptsRunOut()
    {
        app.Services.GetRequiredService<JobRegistry>().Add("test.hang", Lanes.System, typeof(HangingJob));
        var id = await Queue.Enqueue(Lanes.System, "test.hang", new { }, new EnqueueOptions(MaxAttempts: 2));

        var first = await Until(id, j => j.Status != "running" && j.Attempts >= 1 && j.LastError is not null);
        Assert.Equal("queued", first.Status);
        Assert.Equal(1, first.Attempts);
        Assert.Contains("مهلت اجرا", first.LastError);

        await Db.Exec("update core.jobs set run_at = now() where id = @id", new { id });
        var last = await Until(id, j => j.Status is "dead" or "failed" or "done");
        Assert.Equal("dead", last.Status);
        Assert.Equal(2, last.Attempts);
        Assert.Contains("مهلت اجرا", last.LastError);
    }

    [DbFact]
    public async Task AJobThatIgnoresItsCancellationGivesItsWorkerBack()
    {
        var registry = app.Services.GetRequiredService<JobRegistry>();
        registry.Add("test.deaf", Lanes.Reports, typeof(DeafJob));
        registry.Add("test.quick", Lanes.Reports, typeof(QuickReportJob));
        var settings = app.Services.GetRequiredService<SettingsService>();
        var q = await settings.Get<QueueSettings>();
        q.LaneConcurrency[Lanes.Reports] = 1;
        await settings.Set(q, null);
        try
        {
            var deaf = await Queue.Enqueue(Lanes.Reports, "test.deaf", new { }, new EnqueueOptions(MaxAttempts: 1));
            await Until(deaf, j => j.Status == "running", 10);
            var quick = await Queue.Enqueue(Lanes.Reports, "test.quick", new { });

            // the one worker of the lane is given back once the limit and its grace have passed
            var given = await Until(deaf, j => j.Status != "running");
            Assert.Equal("dead", given.Status);
            Assert.Contains("پاسخ نداد", given.LastError);
            Assert.Equal("done", (await Until(quick, j => j.Status == "done")).Status);

            // the handler still runs somewhere in the process: the health page says so until it ends
            var worker = app.Services.GetRequiredService<JobWorker>();
            Assert.Contains(worker.Abandoned(), a => a.Id == deaf && a.Kind == "test.deaf");
            DeafJob.Release.TrySetResult();
            for (var i = 0; i < 50 && worker.Abandoned().Count > 0; i++) await Task.Delay(100);
            Assert.Empty(worker.Abandoned());
            // what it did after it was given up is not recorded over the outcome
            Assert.Equal(1, DeafJob.Finished);
            Assert.Equal("dead", (await Queue.Get(deaf))!.Status);
        }
        finally
        {
            DeafJob.Release.TrySetResult();
            q.LaneConcurrency.Remove(Lanes.Reports);
            await settings.Set(q, null);
        }
    }

    [DbFact]
    public async Task EveryHandlerGivenUpIsListedUntilItReturnsTwoRunsOfOneJobToo()
    {
        app.Services.GetRequiredService<JobRegistry>().Add(new DeafRunsJob());
        var worker = app.Services.GetRequiredService<JobWorker>();
        var id = await Queue.Enqueue(Lanes.Engine, "test.deaf_runs", new { }, new EnqueueOptions(MaxAttempts: 3));
        int Listed() => worker.Abandoned().Count(a => a.Id == id);
        try
        {
            // it hangs and is given up, runs again and hangs again: two handlers of one job still run in this process
            Assert.Equal(("queued", 1), await Until(id, j => j.Attempts == 1 && j.Status == "queued").ContinueWith(t => (t.Result.Status, t.Result.Attempts)));
            await Db.Exec("update core.jobs set run_at = now() where id = @id", new { id });
            Assert.Equal(("queued", 2), await Until(id, j => j.Attempts == 2 && j.Status == "queued").ContinueWith(t => (t.Result.Status, t.Result.Attempts)));
            Assert.Equal(2, Listed());

            // the first returns at last: the second is still listed, and the health alert about them stays
            DeafRunsJob.Gate(1).TrySetResult();
            for (var i = 0; i < 50 && Listed() > 1; i++) await Task.Delay(100);
            Assert.Equal(1, Listed());
            Assert.Equal(HealthRules.Warning, AlertRules.Abandoned(worker.Abandoned(), Environment.MachineName).Severity);

            DeafRunsJob.Gate(2).TrySetResult();
            for (var i = 0; i < 50 && Listed() > 0; i++) await Task.Delay(100);
            Assert.Equal(0, Listed());
        }
        finally
        {
            await Queue.Cancel(id);
            for (var n = 1; n <= 3; n++) DeafRunsJob.Gate(n).TrySetResult();
        }
    }

    [DbFact]
    public async Task TheHealthPageWarnsAboutARunPastItsLimitOnAnyServer()
    {
        await app.CreateUser("limits_admin", admin: true);
        var admin = await app.Login("limits_admin");
        async Task<JsonNode> Check() => (await admin.GetJson("/api/admin/health"))["checks"]!.AsArray()
            .Single(c => c!["key"]!.GetValue<string>() == "job_limits")!;
        var id = Guid.CreateVersion7();
        // a process step another server started three hours ago and still holds: its lease is renewed, so the reaper
        // leaves it, and the first attempt started long before this run
        await Db.Exec("""
            insert into core.jobs (id, lane, kind, status, attempts, created_at, started_at, run_started_at, locked_by, locked_until)
            values (@id, 'engine', 'test.overrun', 'running', 2, now() - interval '1 day', now() - interval '1 day', now() - interval '3 hours',
                    'other-server:1', now() + interval '5 minutes')
            """, new { id });
        try
        {
            var check = await Check();
            Assert.Equal("warning", check["status"]!.GetValue<string>());
            Assert.Contains("test.overrun", check["message"]!.GetValue<string>());
            Assert.Contains("۱۸۰ دقیقه، مهلت ۱۰ دقیقه", check["message"]!.GetValue<string>());
            var overrun = check["data"]!["overrun"]!.AsArray().Single(o => o!["id"]!.GetValue<Guid>() == id)!;
            Assert.Equal("other-server:1", overrun["lockedBy"]!.GetValue<string>());
            Assert.Equal(10, overrun["limitMinutes"]!.GetValue<double>());

            // within its limit (the queue settings give the engine lane four hours) it is not reported
            var settings = app.Services.GetRequiredService<SettingsService>();
            await settings.Update<QueueSettings>(q => q.TimeLimitMinutes[Lanes.Engine] = 240, null);
            try { Assert.DoesNotContain("test.overrun", (await Check())["message"]!.GetValue<string>()); }
            finally { await settings.Update<QueueSettings>(q => q.TimeLimitMinutes.Remove(Lanes.Engine), null); }
        }
        finally { await Db.Exec("delete from core.jobs where id = @id", new { id }); }
        Assert.DoesNotContain("test.overrun", (await Check())["message"]!.GetValue<string>());
    }
}

/// <summary>What a pass over the queue hears while it takes up work (the web edition's: <see cref="JobWorker.Intake"/>).</summary>
public class JobIntakeTests
{
    [Fact]
    public void WhoeverAsksIsHeardUntilThePassHasFoundNothingMore()
    {
        var pass = new JobWorker.Intake(TimeSpan.FromMinutes(1), wanted: true);
        Assert.Equal((true, true), pass.Look());
        Assert.Equal((true, false), pass.Look()); // (the rounds are wanted once)
        Assert.False(pass.Asked.IsCompleted);

        Assert.True(pass.Ask(false));
        Assert.True(pass.Asked.IsCompleted);
        Assert.False(pass.Done()); // asked since its last look
        Assert.Equal((true, false), pass.Look());
        Assert.False(pass.Asked.IsCompleted);
        Assert.True(pass.Ask(true));
        Assert.True(pass.Ask(false));
        Assert.Equal((true, true), pass.Look());

        Assert.True(pass.Done());
        Assert.False(pass.Ask(true)); // whoever asks now makes a pass of their own
        Assert.Equal((false, false), pass.Look());
    }

    [Fact]
    public async Task ItHearsNobodyOnceItTakesUpNothing()
    {
        var pass = new JobWorker.Intake(TimeSpan.FromMilliseconds(50), wanted: false);
        Assert.True(pass.Ask(false));
        await Task.Delay(80);
        Assert.False(pass.Ask(false));
        Assert.False(pass.Look().Open);
        Assert.True(pass.Done());

        var broken = new JobWorker.Intake(TimeSpan.FromMinutes(1), wanted: false);
        broken.End();
        Assert.False(broken.Ask(true));
    }
}

/// <summary>Where the limit of a run comes from, and how it is told.</summary>
public class JobLimitsTests
{
    [Fact]
    public void AKindsSettingWinsThenItsHandlerThenItsLaneThenTheLaneDefault()
    {
        var q = new QueueSettings();
        Assert.Equal((TimeSpan.FromMinutes(10), "default"), JobLimits.For("process.step", Lanes.Engine, null, q));
        Assert.Equal((TimeSpan.FromMinutes(120), "default"), JobLimits.For("admin.cleanup", Lanes.System, null, q));
        Assert.Equal((JobLimits.OtherLanes, "default"), JobLimits.For("archive.move", "archive", null, q));
        Assert.Equal((TimeSpan.FromHours(12), "handler"), JobLimits.For("admin.backup", Lanes.System, TimeSpan.FromHours(12), q));

        q.TimeLimitMinutes[Lanes.System] = 30;
        Assert.Equal((TimeSpan.FromMinutes(30), "lane"), JobLimits.For("admin.cleanup", Lanes.System, null, q));
        // a handler that knows it takes hours is not cut short by its lane's setting
        Assert.Equal((TimeSpan.FromHours(12), "handler"), JobLimits.For("admin.backup", Lanes.System, TimeSpan.FromHours(12), q));
        // only by its own
        q.TimeLimitMinutes["admin.backup"] = 24 * 60;
        Assert.Equal((TimeSpan.FromHours(24), "kind"), JobLimits.For("admin.backup", Lanes.System, TimeSpan.FromHours(12), q));
    }

    [Fact]
    public void NoRunOfTheWebEditionIsLongerThanARequestAllows()
    {
        var q = new QueueSettings();
        q.TimeLimitMinutes[Lanes.Reports] = 1;
        q.TimeLimitMinutes["docs.ingest"] = 600;
        var most = WebEdition.RunLimit;
        // whatever a lane, a handler or the settings allow
        Assert.Equal((most, "edition"), JobLimits.For("process.step", Lanes.Engine, null, q, most));
        Assert.Equal((most, "edition"), JobLimits.For("admin.cleanup", Lanes.System, TimeSpan.FromHours(12), q, most));
        Assert.Equal((most, "edition"), JobLimits.For("docs.ingest", Lanes.Ingest, null, q, most));
        // a shorter one holds
        Assert.Equal((TimeSpan.FromMinutes(1), "lane"), JobLimits.For("report.render", Lanes.Reports, null, q, most));
        Assert.Equal((TimeSpan.FromSeconds(5), "handler"), JobLimits.For("test.quick", Lanes.Reports, TimeSpan.FromSeconds(5), q, most));

        // a server of one's own knows no such limit
        Assert.Null(JobLimits.Longest(new RavalOptions()));
        Assert.Equal(most, JobLimits.Longest(new RavalOptions { Web = { Enabled = true } }));
        // a call to a model ends before the run that makes it, and the last run a pass takes up, with its grace, before the pass does
        Assert.True(WebEdition.ModelLimit < most);
        Assert.True(WebEdition.Claiming + most + JobLimits.Grace(most) < WebEdition.WorkLimit);
        Assert.True(WebEdition.WorkLimit < WebEdition.RequestLimit);
    }

    [Fact]
    public void TheGraceIsATenthOfTheLimitBetweenTwoSecondsAndAMinute()
    {
        Assert.Equal(TimeSpan.FromSeconds(2), JobLimits.Grace(TimeSpan.FromSeconds(1)));
        Assert.Equal(TimeSpan.FromSeconds(30), JobLimits.Grace(TimeSpan.FromMinutes(5)));
        Assert.Equal(TimeSpan.FromMinutes(1), JobLimits.Grace(TimeSpan.FromHours(12)));
    }

    [Theory]
    [InlineData(5, "۵ ثانیه")]
    [InlineData(600, "۱۰ دقیقه")]
    [InlineData(5400, "۹۰ دقیقه")]
    [InlineData(7200, "۲ ساعت")]
    [InlineData(43200, "۱۲ ساعت")]
    public void LimitsAreToldInPersian(int seconds, string text) => Assert.Equal(text, JobLimits.Describe(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void TheQueueSettingsTakeLimitsFromAMinuteToAWeek()
    {
        var q = new QueueSettings();
        q.TimeLimitMinutes[Lanes.Ai] = 1;
        q.TimeLimitMinutes["admin.backup"] = JobLimits.MaxMinutes;
        Assert.Empty(q.Validate());
        q.TimeLimitMinutes[Lanes.Reports] = 0;
        q.TimeLimitMinutes["admin.retention"] = JobLimits.MaxMinutes + 1;
        var errors = q.Validate()["timeLimitMinutes"].Single();
        Assert.Contains("reports", errors);
        Assert.Contains("admin.retention", errors);
        Assert.DoesNotContain("admin.backup", errors);
    }
}
