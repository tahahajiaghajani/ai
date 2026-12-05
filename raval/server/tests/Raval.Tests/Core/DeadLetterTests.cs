using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Works until its run is stopped, and says when it was.</summary>
public sealed class AbortableJob : IJobHandler
{
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> StoppedRuns = new();
    public static TaskCompletionSource Stopped(Guid id) => StoppedRuns.GetOrAdd(id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));

    public string Kind => "test.abortable";
    public string Lane => Lanes.Engine;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException)
        {
            Stopped(job.Id).TrySetResult();
            throw;
        }
        return JobOutcome.Done();
    }
}

/// <summary>A call that gives up on its own (an HttpClient timeout is a TaskCanceledException): no one cancelled the job.</summary>
public sealed class TimingOutJob : IJobHandler
{
    public string Kind => "test.http_timeout";
    public string Lane => Lanes.Engine;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        await Task.Yield();
        throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");
    }
}

/// <summary>Cancelling a job, and the jobs that failed or ran out of attempts (the dead-letter view of the queue).</summary>
public class DeadLetterTests(TestApp app) : IClassFixture<TestApp>
{
    private JobQueue Queue => app.Services.GetRequiredService<JobQueue>();
    private JobRegistry Registry => app.Services.GetRequiredService<JobRegistry>();
    private Db Db => app.Database.Db;

    private async Task<JobRow> Until(Guid id, Func<JobRow, bool> done, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var j = (await Queue.Get(id))!;
            if (done(j) || DateTime.UtcNow > until) return j;
            await Task.Delay(50);
        }
    }

    [DbFact]
    public async Task ARunningJobAnAdministratorCancelsEndsCancelled()
    {
        Registry.Add("test.abortable", Lanes.Engine, typeof(AbortableJob));
        await app.CreateUser("cancel_admin", admin: true);
        var admin = await app.Login("cancel_admin");
        var id = await Queue.Enqueue(Lanes.Engine, "test.abortable", new { }, new EnqueueOptions(MaxAttempts: 3));
        Assert.Equal("running", (await Until(id, j => j.Status == "running", 10)).Status);

        (await admin.PostAsync($"/api/admin/queue/jobs/{id}/cancel", null)).EnsureSuccessStatusCode();
        await AbortableJob.Stopped(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        var job = await Until(id, j => j.Status != "running");
        // what the worker records once the handler has stopped does not turn the cancel into a failure
        await Task.Delay(500);
        job = (await Queue.Get(id))!;
        Assert.Equal("cancelled", job.Status);
        Assert.Null(job.LastError);
        Assert.NotNull(job.FinishedAt);
        Assert.Equal(1, job.Attempts);
    }

    [DbFact]
    public async Task ARunStopsWhenItsJobIsCancelledOnAnotherServer()
    {
        Registry.Add("test.abortable", Lanes.Engine, typeof(AbortableJob));
        var id = await Queue.Enqueue(Lanes.Engine, "test.abortable", new { });
        Assert.Equal("running", (await Until(id, j => j.Status == "running", 10)).Status);

        // the request reached another server: only the database and its notice tell this one
        Assert.Equal(1, await Queue.Cancel(id));
        await AbortableJob.Stopped(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(500);
        Assert.Equal("cancelled", (await Queue.Get(id))!.Status);
    }

    [DbFact]
    public async Task AHandlerThatGivesUpOnItsOwnIsRetriedAndThenDead()
    {
        Registry.Add("test.http_timeout", Lanes.Engine, typeof(TimingOutJob));
        var id = await Queue.Enqueue(Lanes.Engine, "test.http_timeout", new { }, new EnqueueOptions(MaxAttempts: 2));

        var first = await Until(id, j => j.Attempts >= 1 && j.Status != "running");
        Assert.Equal("queued", first.Status);
        Assert.Contains("HttpClient.Timeout", first.LastError);

        await Db.Exec("update core.jobs set run_at = now() where id = @id", new { id });
        var last = await Until(id, j => j.Status is "dead" or "failed" or "done" or "cancelled");
        Assert.Equal("dead", last.Status);
        Assert.Equal(2, last.Attempts);
        Assert.Contains("HttpClient.Timeout", last.LastError);
    }

    [DbFact]
    public async Task ARunWhoseJobIsNoLongerItsWorkersStopsAtItsHeartbeat()
    {
        Registry.Add("test.abortable", Lanes.Engine, typeof(AbortableJob));
        var worker = app.Services.GetRequiredService<JobWorker>();
        var id = await Queue.Enqueue(Lanes.Engine, "test.abortable", new { });
        Assert.Equal("running", (await Until(id, j => j.Status == "running", 10)).Status);
        Assert.True(await worker.Renew(id));

        // the reaper took the job back while this server could not reach the database, and another server runs it now
        await Db.Exec("update core.jobs set locked_by = 'other-server:1', locked_until = now() + interval '5 minutes' where id = @id", new { id });
        Assert.False(await worker.Renew(id));
        await AbortableJob.Stopped(id).Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(500);
        // what the stopped run would record is not written over the other server's run
        Assert.Equal(("running", "other-server:1"), await Db.One<(string, string)>("select status, locked_by from core.jobs where id = @id", new { id }));
        await Db.Exec("update core.jobs set status = 'cancelled', finished_at = now(), locked_by = null, locked_until = null where id = @id", new { id });
    }

    /// <summary>A job that failed or ran out of attempts, finished <paramref name="minutesAgo"/> minutes ago, in a lane no
    /// worker serves (nothing runs it again by itself).</summary>
    private async Task<Guid> Dead(string kind, string status, string? error, int minutesAgo, string? dedupe = null, object? payload = null)
    {
        var id = Guid.CreateVersion7();
        await Db.Exec("""
            insert into core.jobs (id, lane, kind, payload, status, attempts, max_attempts, dedupe_key, last_error, created_at, started_at, finished_at)
            values (@id, 'archive', @kind, @payload, @status, 5, 5, @dedupe, @error, now() - interval '2 hours', now() - interval '2 hours',
                    now() - make_interval(mins => @minutesAgo))
            """, new { id, kind, payload = new Jsonb(JsonSerializer.SerializeToNode(payload ?? new { })), status, dedupe, error, minutesAgo });
        return id;
    }

    [DbFact]
    public async Task FailedAndDeadJobsAreGroupedByKindAndErrorWithCounts()
    {
        await app.CreateUser("dlq_viewer", admin: true);
        var admin = await app.Login("dlq_viewer");
        await app.CreateUser("dlq_bystander");
        var bystander = await app.Login("dlq_bystander");
        // three deliveries that died the same way (the message ids and the numbers differ), one another way, one failed for good
        await Dead("dlq.mail", "dead", $"SMTP 451 for message {Guid.NewGuid()}: try again in 30 s", 30);
        await Dead("dlq.mail", "dead", $"SMTP 451 for message {Guid.NewGuid()}: try again in 45 s", 20);
        await Dead("dlq.mail", "dead", $"SMTP 451 for message {Guid.NewGuid()}: try again in 15 s", 10);
        await Dead("dlq.mail", "dead", "Connection refused (smtp.bank.local:25)", 5);
        await Dead("dlq.mail", "failed", "نشانی ایمیل گیرندهٔ ۱۲ درست نیست.", 1);
        await Dead("dlq.other", "dead", "another kind", 1);

        var view = await admin.GetJson("/api/admin/queue/dead-letters?lane=archive&kind=dlq.mail");
        Assert.Equal((1, 4), (view["failed"]!.GetValue<int>(), view["dead"]!.GetValue<int>()));
        var groups = view["groups"]!.AsArray().Select(g => (
            Status: g!["status"]!.GetValue<string>(), Error: g["error"]!.GetValue<string>(), Count: g["count"]!.GetValue<int>(),
            Sample: g["sampleError"]!.GetValue<string>())).ToList();
        // newest failure first
        Assert.Equal([
            ("failed", "نشانی ایمیل گیرندهٔ # درست نیست.", 1, "نشانی ایمیل گیرندهٔ ۱۲ درست نیست."),
            ("dead", "Connection refused (smtp.bank.local:#)", 1, "Connection refused (smtp.bank.local:25)"),
        ], groups.Take(2));
        var smtp = groups[2];
        Assert.Equal(("dead", "SMTP # for message …: try again in # s", 3), (smtp.Status, smtp.Error, smtp.Count));
        Assert.EndsWith("try again in 15 s", smtp.Sample);
        Assert.Equal(3, groups.Count);

        // the jobs of a group, and the whole view without a filter
        var jobs = await admin.GetJson($"/api/admin/queue/dead-letters/jobs?lane=archive&kind=dlq.mail&status=dead&error={Uri.EscapeDataString(smtp.Error)}");
        Assert.Equal(3, jobs["total"]!.GetValue<int>());
        Assert.All(jobs["items"]!.AsArray(), j => Assert.StartsWith("SMTP 451", j!["lastError"]!.GetValue<string>()));
        Assert.Contains((await admin.GetJson("/api/admin/queue/dead-letters"))["groups"]!.AsArray(), g => g!["kind"]!.GetValue<string>() == "dlq.other");

        // only failed and dead jobs are dead letters; only the queue's operators see them
        var wrong = await admin.GetAsync("/api/admin/queue/dead-letters?status=done");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Contains("failed", (await wrong.Content.ReadAsStringAsync()));
        Assert.Equal(HttpStatusCode.Forbidden, (await bystander.GetAsync("/api/admin/queue/dead-letters")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bystander.GetAsync("/api/admin/queue/dead-letters/jobs")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bystander.PostAsJsonAsync("/api/admin/queue/dead-letters/retry", new { kind = "dlq.mail" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await bystander.PostAsJsonAsync("/api/admin/queue/dead-letters/discard", new { kind = "dlq.mail" })).StatusCode);
        Assert.Equal(4, await Db.Scalar<long>("select count(*) from core.jobs where kind = 'dlq.mail' and status = 'dead'"));
    }

    [DbFact]
    public async Task RetryAndDiscardByFilterAreAuditedAndQueueOneJobPerDedupeKey()
    {
        var adminId = await app.CreateUser("dlq_operator", admin: true);
        var admin = await app.Login("dlq_operator");
        var nightly1 = await Dead("dlq.sync", "dead", "LDAP server down", 50, dedupe: "dlq.sync:nightly");
        var nightly2 = await Dead("dlq.sync", "dead", "LDAP server down", 40, dedupe: "dlq.sync:nightly");
        var manual = await Dead("dlq.sync", "dead", "LDAP server down", 30);
        var failed = await Dead("dlq.sync", "failed", "LDAP server down", 20);
        var export = await Dead("dlq.export", "dead", "disk full", 10);
        async Task<string> Status(Guid id) => (await Queue.Get(id))!.Status;

        var retried = await admin.PostJson("/api/admin/queue/dead-letters/retry", new { lane = "archive", kind = "dlq.sync", status = "dead", error = "LDAP server down" });
        Assert.Equal((3, 2, 1), (retried["matched"]!.GetValue<int>(), retried["retried"]!.GetValue<int>(), retried["skipped"]!.GetValue<int>()));
        // of two jobs with one dedupe key the newer runs again, with all its attempts; the older waits for it
        var again = (await Queue.Get(nightly2))!;
        Assert.Equal(("queued", 0), (again.Status, again.Attempts));
        Assert.Null(again.LastError);
        Assert.Null(again.FinishedAt);
        Assert.Equal(["dead", "queued", "failed", "dead"], [await Status(nightly1), await Status(manual), await Status(failed), await Status(export)]);
        // nor does a single retry queue the same work twice
        var twice = await admin.PostAsync($"/api/admin/queue/jobs/{nightly1}/retry", null);
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Contains("هم‌اکنون", await twice.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/admin/queue/jobs/{manual}/retry", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"/api/admin/queue/jobs/{Guid.NewGuid()}/retry", null)).StatusCode);

        // discard by filter (what is left of the kind) and by id; the error stays to be read
        var gone = await admin.PostJson("/api/admin/queue/dead-letters/discard", new { kind = "dlq.sync" });
        Assert.Equal(2, gone["discarded"]!.GetValue<int>());
        Assert.Equal(["cancelled", "queued", "cancelled"], [await Status(nightly1), await Status(manual), await Status(failed)]);
        Assert.Equal("LDAP server down", (await Queue.Get(failed))!.LastError);
        Assert.Equal(1, (await admin.PostJson("/api/admin/queue/dead-letters/discard", new { ids = new[] { export } }))["discarded"]!.GetValue<int>());
        Assert.Equal("cancelled", await Status(export));
        // a discarded job can still be run again until the retention removes it
        (await admin.PostAsync($"/api/admin/queue/jobs/{failed}/retry", null)).EnsureSuccessStatusCode();
        Assert.Equal("queued", await Status(failed));

        var audit = (await admin.GetJson($"/api/admin/audit?action=queue.&actorId={adminId}"))["items"]!.AsArray()
            .Select(a => (Action: a!["action"]!.GetValue<string>(), Details: a["details"])).ToList();
        Assert.Equal(["queue.retry", "queue.bulk_discard", "queue.bulk_discard", "queue.bulk_retry"], audit.Select(a => a.Action));
        var bulk = audit[3].Details!;
        Assert.Equal(("dlq.sync", "dead", 3, 2), (bulk["filter"]!["kind"]!.GetValue<string>(), bulk["filter"]!["status"]!.GetValue<string>(),
            bulk["counts"]!["matched"]!.GetValue<int>(), bulk["counts"]!["retried"]!.GetValue<int>()));
        Assert.Equal(2, audit[2].Details!["counts"]!["discarded"]!.GetValue<int>());
        Assert.Equal(1, audit[1].Details!["filter"]!["ids"]!.GetValue<int>());
    }

    [DbFact]
    public async Task AJobsDataIsShownWithItsSecretsHiddenAndWhoLookedIsAudited()
    {
        var adminId = await app.CreateUser("dlq_reader", admin: true);
        var admin = await app.Login("dlq_reader");
        await app.CreateUser("dlq_curious");
        var curious = await app.Login("dlq_curious");
        var id = await Dead("dlq.webhook", "dead", "HTTP 401", 5, payload: new
        {
            url = "https://hooks.bank.local/in",
            password = "P@ssw0rd!",
            apiKey = "sk-live-1234567890",
            tokenId = "0198a0b1",
            recipient = new { name = "علی رضایی", mobile = "09120000000" },
            headers = new object[] { new { name = "X-Api-Key", value = "abc123secret" }, new { name = "Accept", value = "application/json" } },
            connection = "Host=db;Username=raval;Password=hunter2;Database=raval",
            callback = "https://user:s3cret@callback.bank.local/x",
        });

        var job = await admin.GetJson($"/api/admin/queue/jobs/{id}");
        var p = job["payload"]!;
        Assert.Equal(("dlq.webhook", "dead", "HTTP 401"), (job["kind"]!.GetValue<string>(), job["status"]!.GetValue<string>(), job["lastError"]!.GetValue<string>()));
        Assert.Equal(SecretMask.Hidden, p["password"]!.GetValue<string>());
        Assert.Equal(SecretMask.Hidden, p["apiKey"]!.GetValue<string>());
        Assert.Equal(SecretMask.Hidden, p["headers"]![0]!["value"]!.GetValue<string>());
        Assert.Equal("application/json", p["headers"]![1]!["value"]!.GetValue<string>());
        Assert.Equal("Host=db;Username=raval;Password=••••••;Database=raval", p["connection"]!.GetValue<string>());
        Assert.Equal("https://user:••••••@callback.bank.local/x", p["callback"]!.GetValue<string>());
        // what is not a secret is shown as it is
        Assert.Equal("0198a0b1", p["tokenId"]!.GetValue<string>());
        Assert.Equal("علی رضایی", p["recipient"]!["name"]!.GetValue<string>());
        foreach (var secret in new[] { "P@ssw0rd!", "sk-live", "abc123secret", "hunter2", "s3cret" })
            Assert.DoesNotContain(secret, job.ToJsonString());
        // the job keeps its data
        Assert.Equal("P@ssw0rd!", await Db.Scalar<string>("select payload->>'password' from core.jobs where id = @id", new { id }));

        var looked = (await admin.GetJson($"/api/admin/audit?action=queue.job_viewed&actorId={adminId}"))["items"]!.AsArray();
        Assert.Equal(id.ToString(), Assert.Single(looked)!["objectId"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.Forbidden, (await curious.GetAsync($"/api/admin/queue/jobs/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/admin/queue/jobs/{Guid.NewGuid()}")).StatusCode);
    }
}

/// <summary>Which names and texts hold a secret (pure).</summary>
public class SecretMaskTests
{
    [Theory]
    [InlineData("password", true)]
    [InlineData("smtpPassword", true)]
    [InlineData("client_secret", true)]
    [InlineData("X-Api-Key", true)]
    [InlineData("APIKey", true)]
    [InlineData("accessToken", true)]
    [InlineData("Authorization", true)]
    [InlineData("credentials", true)]
    [InlineData("privateKey", true)]
    [InlineData("pin", true)]
    [InlineData("connectionString", true)]
    [InlineData("رمز_عبور", true)]
    [InlineData("گذرواژه", true)]
    [InlineData("tokenId", false)]
    [InlineData("passwordPolicy", false)]
    [InlineData("maxTokens", false)]
    [InlineData("pinned", false)]
    [InlineData("dedupeKey", false)]
    [InlineData("secretRef", false)]
    [InlineData("name", false)]
    [InlineData("رمزپیگیری", false)]
    public void ANameIsASecretsByItsLastWords(string name, bool secret) => Assert.Equal(secret, SecretMask.IsSecretName(name));

    [Theory]
    [InlineData("Host=db;Username=raval;Password=hunter2;Database=raval", "Host=db;Username=raval;Password=••••••;Database=raval")]
    [InlineData("https://user:s3cret@host.bank.local/x", "https://user:••••••@host.bank.local/x")]
    [InlineData("Authorization: Bearer abc.def", "Authorization: ••••••")]
    [InlineData("sent with Bearer abcdefghijklmnopqrstuvwxyz", "sent with Bearer ••••••")]
    [InlineData("token eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2ln", "token ••••••")]
    [InlineData("{\"user\":\"ali\",\"password\":\"x\\\"y\"}", "{\"user\":\"ali\",\"password\":\"••••••\"}")]
    [InlineData("the bearer of this letter", "the bearer of this letter")]
    [InlineData("no secret here, only 12345 and a URL https://bank.local/a", "no secret here, only 12345 and a URL https://bank.local/a")]
    public void SecretsInTextAreHidden(string text, string expected) => Assert.Equal(expected, SecretMask.MaskText(text));

    [Fact]
    public void ASecretsWholeValueIsHiddenWhateverItIs()
    {
        var masked = SecretMask.Mask(JsonNode.Parse("""{"credentials":{"user":"a","pass":"b"},"pin":1234,"password":null,"items":[{"secret":"x"}]}"""))!;
        Assert.Equal("""{"credentials":"••••••","pin":"••••••","password":null,"items":[{"secret":"••••••"}]}""",
            masked.ToJsonString(new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
    }
}
