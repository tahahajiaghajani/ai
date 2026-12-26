using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Jobs;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Core;

/// <summary>
/// Backpressure: work a person asks for (an upload, an AI request) stops at their backlog cap and at the lane's, with a
/// Persian 429 that says when to try again; the system's own work is never refused. Heavy requests wait in server-wide
/// lines sized by the hardware profile.
/// </summary>
public class BacklogTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly DateTime Later = DateTime.UtcNow.AddDays(1);
    private JobQueue Queue => app.Services.GetRequiredService<JobQueue>();
    private SettingsService Settings => app.Services.GetRequiredService<SettingsService>();

    /// <summary>Jobs due now that wait in their lane (<see cref="Caps"/> pauses it: no worker takes them).</summary>
    private Task Queued(string lane, Guid? owner, int count, int priority = 0, string runAt = "now()") => app.Database.Db.Exec($"""
        insert into core.jobs (id, lane, kind, owner_id, priority, run_at)
        select gen_random_uuid(), @lane, 'test.backlog', @owner, @priority, {runAt} from generate_series(1, @count)
        """, new { lane, owner, count, priority });

    /// <summary>Runs <paramref name="body"/> under the caps with <paramref name="lane"/> paused, then clears what it queued.</summary>
    private async Task Caps(string lane, int perOwner, int perLane, Func<Task> body)
    {
        await Settings.Update<QueueSettings>(q => { q.MaxQueuedPerOwner = perOwner; q.MaxQueuedPerLane = perLane; q.PausedLanes.Add(lane); }, null);
        try { await body(); }
        finally
        {
            await Settings.Update<QueueSettings>(q => { q.MaxQueuedPerOwner = 0; q.MaxQueuedPerLane = 0; q.PausedLanes.Remove(lane); }, null);
            await app.Database.Db.Exec("delete from core.jobs where kind = 'test.backlog'");
        }
    }

    private Task<Guid> Ask(string lane, Guid owner) =>
        Queue.Enqueue(lane, "test.backlog", new { }, new EnqueueOptions(RunAt: Later, OwnerId: owner, Admit: true));

    [DbFact]
    public Task WorkAPersonAsksForStopsAtTheirCapWhileTheSystemsGoesOn() => Caps(Lanes.Reports, 10, 1000, async () =>
    {
        Guid greedy = Guid.NewGuid(), other = Guid.NewGuid();
        await Queued(Lanes.Reports, greedy, 10);

        var refused = await Assert.ThrowsAsync<QueueFullException>(() => Ask(Lanes.Reports, greedy));
        Assert.Equal((429, "queue_full"), (refused.Status, refused.Code));
        Assert.Contains("۱۰ کار شما در صف «گزارش‌ها» در انتظار است", refused.Message);
        Assert.InRange(refused.RetryAfterSeconds, 15, 600);
        // the system's own work and the steps that follow a job are never refused, and others still have room
        await Queue.Enqueue(Lanes.Reports, "test.backlog", new { }, new EnqueueOptions(RunAt: Later, OwnerId: greedy));
        await Ask(Lanes.Reports, other);
        Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from core.jobs where kind = 'test.backlog' and owner_id = @other", new { other }));
    });

    [DbFact]
    public Task AFullLaneRefusesWhatPeopleAskForButNotTheSystemsWork() => Caps(Lanes.Ai, 10, 20, async () =>
    {
        await Queued(Lanes.Ai, null, 20);
        var refused = await Assert.ThrowsAsync<QueueFullException>(() => Ask(Lanes.Ai, Guid.NewGuid()));
        Assert.Contains("صف «هوش مصنوعی» پر است", refused.Message);
        await Queue.Enqueue(Lanes.Ai, "test.backlog", new { }, new EnqueueOptions(RunAt: Later));
    });

    [DbFact]
    public Task BulkWorkAndTheRestAreCountedApart() => Caps(Lanes.Notify, 10, 20, async () =>
    {
        Guid owner = Guid.NewGuid(), other = Guid.NewGuid();
        // the lane's bulk work is at its cap, and the owner's own bulk work at theirs (it runs off-peak)
        await Queued(Lanes.Notify, owner, 10, priority: -10);
        await Queued(Lanes.Notify, null, 10, priority: -5);
        var bulk = await Assert.ThrowsAsync<QueueFullException>(() =>
            Queue.Enqueue(Lanes.Notify, "test.backlog", new { }, new EnqueueOptions(Priority: -10, RunAt: Later, OwnerId: owner, Admit: true)));
        Assert.Contains("۱۰ کار انبوه شما در صف «اعلان‌ها» در انتظار است", bulk.Message);
        var lane = await Assert.ThrowsAsync<QueueFullException>(() =>
            Queue.Enqueue(Lanes.Notify, "test.backlog", new { }, new EnqueueOptions(Priority: -10, RunAt: Later, OwnerId: other, Admit: true)));
        Assert.Contains("کارهای انبوه صف «اعلان‌ها» به سقف خود رسیده‌اند", lane.Message);
        // what people ask for now is not kept out by it, the owner's own included
        await Ask(Lanes.Notify, owner);
        await Ask(Lanes.Notify, other);
    });

    [DbFact]
    public Task WorkNotDueYetFillsNoLane() => Caps(Lanes.Engine, 10, 20, async () =>
    {
        Guid owner = Guid.NewGuid();
        // a month of process timers and SLA steps (the system's, priority 10), and work of the owner's deferred for an hour
        await Queued(Lanes.Engine, null, 50, priority: 10, runAt: "now() + interval '30 days'");
        await Queued(Lanes.Engine, owner, 15, runAt: "now() + interval '1 hour'");
        await using var c = await app.Database.Db.OpenAsync();
        var backlog = app.Services.GetRequiredService<Backlog>();
        // an automation run of the owner has room (Automation/Services/RunQueue.cs waits on the same question)
        Assert.Equal((10L, (BacklogFull?)null), await backlog.Room(c, null, Lanes.Engine, owner, 10, CancellationToken.None));
        await Ask(Lanes.Engine, owner);
        // due work counts: the owner's ten due jobs fill their place
        await Queued(Lanes.Engine, owner, 10);
        var (fits, full) = await backlog.Room(c, null, Lanes.Engine, owner, 1, CancellationToken.None);
        Assert.Equal((0L, "owner"), (fits, full?.Reason));
    });

    [DbFact]
    public async Task ALibrarysReindexIsFedWithinTheBulkCapsAndKeepsNoOneElseOut()
    {
        await app.CreateUser("bk_lib_admin", admin: true);
        var admin = await app.Login("bk_lib_admin");
        await app.CreateUser("bk_uploader", admin: true);
        var other = await app.Login("bk_uploader");
        var lib = await Library(admin, await Workspace(admin, "bkr"), "bkr-lib");
        for (var i = 0; i < 12; i++) await UploadId(admin, lib, $"f{i}.txt", $"متن شمارهٔ {i} برای آزمون");
        await WaitJobs(app);
        // the lane's counts of the uploads are a few seconds old at most: read again
        await Task.Delay(5500);
        await Caps(Lanes.Ingest, 10, 10, async () =>
        {
            var r = await admin.PostJson($"/api/libraries/{lib}/reindex", new { });
            Assert.Equal(12, r["queued"]!.GetValue<int>());
            var feeder = await app.Database.Db.One<JobRow>("select id, kind, owner_id, payload, status from core.jobs where kind = 'docs.reindex' and status = 'queued'");
            Assert.NotNull(feeder);
            // the same library's reindex asked again is the one already queued
            await admin.PostJson($"/api/libraries/{lib}/reindex", new { });
            Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from core.jobs where kind = 'docs.reindex' and status = 'queued'"));

            // its runs (the lane is paused: run here) queue the versions no faster than the bulk backlog has room for
            var outcomes = new List<JobOutcome>();
            var payload = (System.Text.Json.Nodes.JsonObject)feeder!.Payload!;
            for (var run = 0; run < 3; run++)
            {
                await using var scope = app.Services.CreateAsyncScope();
                var job = scope.ServiceProvider.GetRequiredService<Raval.Modules.Documents.LibraryReindexJob>();
                var outcome = await job.Handle(new JobContext
                {
                    Id = feeder.Id, Kind = feeder.Kind, Lane = Lanes.Ingest, Payload = payload, Attempt = 1, MaxAttempts = 5,
                    OwnerId = feeder.OwnerId, Services = scope.ServiceProvider,
                }, CancellationToken.None);
                outcomes.Add(outcome);
                if (outcome.Payload is { } next) payload = next;
            }
            async Task<long> Bulk() => await app.Database.Db.Scalar<long>("select count(*) from core.jobs where kind = 'docs.ingest' and status = 'queued' and priority < 0");
            Assert.Equal(10, await Bulk());
            Assert.Equal(JobOutcomeKind.Continue, outcomes[0].Kind);
            // full: it waits for room without counting an attempt
            Assert.All(outcomes.Skip(1), o => Assert.True(o.Kind == JobOutcomeKind.Continue && o.GivesBackAttempt));

            // another person's upload, and the owner's own, are not kept out by the bulk work
            var up = await UploadRaw(other, lib, "other.txt", "متن دیگری"u8.ToArray());
            Assert.Equal(HttpStatusCode.OK, up.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await UploadRaw(admin, lib, "mine.txt", "متن خودم"u8.ToArray())).StatusCode);

            // room again (the bulk work ran, and the lane's count is read again after a few seconds): the rest of the
            // library is queued — what its own upload queued already is not queued twice — and the feeding ends
            await app.Database.Db.Exec("update core.jobs set status = 'done', finished_at = now() where kind = 'docs.ingest' and status = 'queued' and priority < 0");
            await Task.Delay(5500);
            await using (var scope = app.Services.CreateAsyncScope())
            {
                var last = await scope.ServiceProvider.GetRequiredService<Raval.Modules.Documents.LibraryReindexJob>().Handle(new JobContext
                {
                    Id = feeder.Id, Kind = feeder.Kind, Lane = Lanes.Ingest, Payload = payload, Attempt = 1, MaxAttempts = 5,
                    OwnerId = feeder.OwnerId, Services = scope.ServiceProvider,
                }, CancellationToken.None);
                Assert.Equal((JobOutcomeKind.Done, 12L), (last.Kind, last.Result!["queued"]!.GetValue<long>()));
            }
            Assert.Equal(2, await Bulk());
        });
        await app.Database.Db.Exec("update core.jobs set status = 'cancelled', finished_at = now() where lane = 'ingest' and status = 'queued'");
    }

    /// <summary>Summaries switched on for a library that already holds documents: one feeder, which queues their summaries
    /// no faster than the AI lane's bulk backlog has room for, keeps no one's own request out, and stops once they are
    /// switched off again.</summary>
    [DbFact]
    public async Task SwitchingSummariesOnFeedsTheLibrarysDocumentsWithinTheBulkCaps()
    {
        await app.CreateUser("bk_sum_admin", admin: true);
        var admin = await app.Login("bk_sum_admin");
        var lib = await Library(admin, await Workspace(admin, "bks"), "bks-lib", new { aiEnabled = true });
        var docs = new List<Guid>();
        for (var i = 0; i < 12; i++) docs.Add(await UploadId(admin, lib, $"s{i}.txt", $"متن شمارهٔ {i} برای خلاصه"));
        await WaitJobs(app);
        var ids = docs.Select(d => d.ToString()).ToArray();
        async Task<long> Summaries() => await app.Database.Db.Scalar<long>(
            "select count(*) from core.jobs where kind = 'docs.summarize' and status = 'queued' and priority < 0 and payload->>'documentId' = any(@ids)", new { ids });
        async Task Switch(bool on)
        {
            var settings = (await admin.GetJson($"/api/libraries/{lib}"))["settings"]!.AsObject();
            settings["autoSummary"] = on;
            (await admin.PutAsJsonAsync($"/api/libraries/{lib}", new { settings })).EnsureSuccessStatusCode();
        }

        async Task<JobOutcome> Run(JobRow feeder, System.Text.Json.Nodes.JsonObject payload)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<Raval.Modules.Documents.LibrarySummaryJob>().Handle(new JobContext
            {
                Id = feeder.Id, Kind = feeder.Kind, Lane = Lanes.Ai, Payload = payload, Attempt = 1, MaxAttempts = 5,
                OwnerId = feeder.OwnerId, Services = scope.ServiceProvider,
            }, CancellationToken.None);
        }

        await Task.Delay(5500);
        await Caps(Lanes.Ai, 10, 10, async () =>
        {
            // the setting queues one feeder, not a job for every document
            await Switch(true);
            Assert.Equal(0, await Summaries());
            var feeder = await app.Database.Db.One<JobRow>("select id, kind, owner_id, payload, status from core.jobs where kind = 'docs.summarize-library' and status = 'queued'");
            Assert.NotNull(feeder);

            // its runs (the lane is paused: run here) queue the summaries no faster than the bulk backlog has room for
            var payload = (System.Text.Json.Nodes.JsonObject)feeder!.Payload!;
            var outcomes = new List<JobOutcome>();
            for (var run = 0; run < 3; run++)
            {
                var outcome = await Run(feeder, payload);
                outcomes.Add(outcome);
                if (outcome.Payload is { } next) payload = next;
            }
            Assert.Equal(10, await Summaries());
            Assert.Equal(JobOutcomeKind.Continue, outcomes[0].Kind);
            Assert.All(outcomes.Skip(1), o => Assert.True(o.Kind == JobOutcomeKind.Continue && o.GivesBackAttempt));
            // a summary the owner asks for of a document the feeder has not reached is not kept out by the bulk work
            var waiting = await app.Database.Db.Scalar<Guid>("""
                select d.id from docs.documents d where d.library_id = @lib and d.deleted_at is null
                  and not exists (select 1 from core.jobs j where j.dedupe_key = 'docs.summarize:' || d.id) order by d.id limit 1
                """, new { lib });
            Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync($"/api/documents/{waiting}/summarize", new { })).StatusCode);
            await app.Database.Db.Exec("update core.jobs set status = 'cancelled', finished_at = now() where dedupe_key = 'docs.summarize:' || @waiting", new { waiting = waiting.ToString() });

            // room again: the rest of the library is queued and the feeding ends
            await app.Database.Db.Exec("update core.jobs set status = 'done', finished_at = now() where kind = 'docs.summarize' and status = 'queued' and priority < 0");
            await Task.Delay(5500);
            var last = await Run(feeder, payload);
            Assert.Equal((JobOutcomeKind.Done, 12L), (last.Kind, last.Result!["queued"]!.GetValue<long>()));
            Assert.Equal(2, await Summaries());

            // switched off again before the last of it was queued: the feeder stops
            await Switch(false);
            var stopped = await Run(feeder, (System.Text.Json.Nodes.JsonObject)feeder.Payload!);
            Assert.Equal(JobOutcomeKind.Done, stopped.Kind);
            Assert.True(stopped.Result!["stopped"]!.GetValue<bool>());
            Assert.Equal(2, await Summaries());
        });
        await app.Database.Db.Exec("update core.jobs set status = 'cancelled', finished_at = now() where lane = 'ai' and status = 'queued'");
    }

    [DbFact]
    public async Task AnUploadPastTheCapIsRefusedWithWhenToTryAgainAndABatchStopsAtIt()
    {
        var uid = await app.CreateUser("bk_admin", admin: true);
        var admin = await app.Login("bk_admin");
        var lib = await Library(admin, await Workspace(admin, "bk"), "bk-lib");
        // no ingest worker takes the uploads while the counts are read
        (await admin.PostAsync("/api/admin/queue/lanes/ingest/pause", null)).EnsureSuccessStatusCode();
        try
        {
            await Caps(Lanes.Ingest, 10, 1000, async () =>
            {
                await Queued(Lanes.Ingest, uid, 10);
                var one = await UploadRaw(admin, lib, "a.txt", "متن یک"u8.ToArray());
                Assert.Equal(HttpStatusCode.TooManyRequests, one.StatusCode);
                Assert.True(int.TryParse(one.Headers.RetryAfter?.ToString(), out var wait) && wait is >= 15 and <= 600, $"Retry-After {one.Headers.RetryAfter}");
                var body = System.Text.Json.Nodes.JsonNode.Parse(await one.Content.ReadAsStringAsync())!;
                Assert.Equal("queue_full", body["code"]!.GetValue<string>());
                Assert.Contains("صف «نمایه‌سازی اسناد»", body["title"]!.GetValue<string>());

                // one place left: the first file of a batch is taken, the rest are not even tried
                await app.Database.Db.Exec("delete from core.jobs where id = (select id from core.jobs where kind = 'test.backlog' and owner_id = @uid limit 1)", new { uid });
                using var form = new MultipartFormDataContent();
                foreach (var name in new[] { "b.txt", "c.txt", "d.txt" })
                    form.Add(new ByteArrayContent("متن"u8.ToArray()), "file", name);
                var batch = await admin.PostAsync($"/api/documents/upload?libraryId={lib}", form);
                Assert.Equal(HttpStatusCode.OK, batch.StatusCode);
                var items = (await batch.Json()).AsArray();
                Assert.NotEqual("error", items[0]!["outcome"]!.GetValue<string>());
                Assert.All(items.Skip(1), i =>
                {
                    Assert.Equal("error", i!["outcome"]!.GetValue<string>());
                    Assert.Contains("در انتظار است", i["error"]!.GetValue<string>());
                });
                Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from docs.documents where library_id = @lib", new { lib }));
            });
        }
        finally { await admin.PostAsync("/api/admin/queue/lanes/ingest/resume", null); }
    }

    [DbFact]
    public void HeavyRequestsWaitInServerWideLines()
    {
        var endpoints = app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        string? Line(string method, string route) => endpoints
            .Single(e => e.RoutePattern.RawText == route && e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Contains(method) == true)
            .Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName;

        foreach (var (method, route) in new[]
        {
            ("GET", "/api/forms/{id:guid}/export"), ("POST", "/api/forms/{id:guid}/import/preview"), ("POST", "/api/forms/{id:guid}/import"),
            ("POST", "/api/reports/export"), ("GET", "/api/reports/{id:guid}/export"), ("GET", "/api/dashboards/{id:guid}/export"),
            ("POST", "/api/dashboards/{id:guid}/export"), ("GET", "/api/admin/audit/export"), ("GET", "/api/admin/users/export"),
            ("POST", "/api/admin/users/import/file"),
        })
            Assert.True(Line(method, route) == HeavyWork.Files, $"{method} {route} is not in the line of heavy files");
        foreach (var (method, route) in new[]
        {
            ("POST", "/api/reports/query"), ("POST", "/api/reports/nl"), ("POST", "/api/reports/{id:guid}/run"), ("POST", "/api/dashboards/{id:guid}/run"),
        })
            Assert.True(Line(method, route) == HeavyWork.Reports, $"{method} {route} is not in the line of report runs");
        // a draft made from a description takes the line of drafts in its handler (DraftLine), not for the whole request: a model's answer,
        // minutes of it, takes none of the processors the line is for (docs/spec/COMPOSER.md §9)
        foreach (var route in new[] { "/api/forms/ai/generate", "/api/processes/ai/generate" })
            Assert.True(Line("POST", route) is null, $"POST {route} holds a line while a model answers");
        // a plain read stays out of both
        Assert.Null(Line("GET", "/api/forms/{id:guid}/import/template"));

        // sized by the hardware profile: a laptop serves two files at once and lets eight wait; report runs keep two thirds of the pool free
        var laptop = HardwareProfile.From(new HardwareInfo("test", "h", 8, 4, true, false, 16_384, 12_000, 100_000, []), new RavalOptions { Resources = { Profile = "laptop" } });
        var large = HardwareProfile.From(new HardwareInfo("test", "h", 32, 16, true, false, 65_536, 50_000, 100_000, []), new RavalOptions { Resources = { Profile = "large" } });
        Assert.Equal((2, 8), (HeavyWork.FilesLine(laptop).PermitLimit, HeavyWork.FilesLine(laptop).QueueLimit));
        Assert.Equal((6, 24), (HeavyWork.FilesLine(large).PermitLimit, HeavyWork.FilesLine(large).QueueLimit));
        Assert.Equal(laptop.DbPoolSize / 3, HeavyWork.ReportsLine(laptop).PermitLimit);
        Assert.Equal((2, 8), (HeavyWork.DraftsLine(laptop).PermitLimit, HeavyWork.DraftsLine(laptop).QueueLimit));
        Assert.Equal((6, 24), (HeavyWork.DraftsLine(large).PermitLimit, HeavyWork.DraftsLine(large).QueueLimit));
        Assert.False(HeavyWork.IsLine(HeavyWork.Drafts));
        Assert.Contains("پیش‌نویس", HeavyWork.Refusal(HeavyWork.Drafts, 30));
        Assert.Contains("کار سنگین", HeavyWork.Refusal(HeavyWork.Files, 30));
        Assert.Contains("۳۰ ثانیهٔ دیگر", HeavyWork.Refusal(HeavyWork.Reports, 30));
        Assert.Equal("۴ دقیقهٔ دیگر", Backlog.Wait(200));
    }

    /// <summary>
    /// The line of drafts: a person has two in hand at most, the server works on the profile's number at once and lets four times as many
    /// wait, and a draft waiting for a model gives its place to the next one, then waits its turn again — never refused once let in.
    /// </summary>
    [Fact]
    public async Task DraftsTakeAPlaceOnlyForTheirOwnWorkAndAPersonHasTwoInHand()
    {
        var laptop = HardwareProfile.From(new HardwareInfo("test", "h", 8, 4, true, false, 16_384, 12_000, 100_000, []), new RavalOptions { Resources = { Profile = "laptop" } });
        using var line = new DraftLine(laptop);
        static Raval.Core.Auth.UserContext Person() => Raval.Core.Auth.UserContext.For(new Raval.Core.Auth.SessionUser(Guid.NewGuid(), "p", "p", null, false, true, false, "test"));
        static async Task Busy(Task<DraftTurn> entering, string title)
        {
            var e = await Assert.ThrowsAsync<Raval.Core.Http.ApiException>(() => entering);
            Assert.Equal((429, "busy", title), (e.Status, e.Code, e.Message));
        }
        var wait = TimeSpan.FromSeconds(30);
        var (a, b) = (Person(), Person());
        var a1 = await line.Enter(a);
        var a2 = await line.Enter(a);
        await Busy(line.Enter(a), DraftLine.Yours);
        // both places are taken: the next person waits for one
        var b1 = line.Enter(b);
        Assert.False(b1.IsCompleted);
        // a draft waiting for a model gives its place to them
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = a1.Outside(() => answer.Task);
        var b1Turn = await b1.WaitAsync(wait);
        // the waiting room is four times the places: past it a new draft is refused
        var room = Enumerable.Range(0, HeavyWork.DraftsLine(laptop).QueueLimit).Select(_ => line.Enter(Person())).ToList();
        Assert.DoesNotContain(room, r => r.IsCompleted);
        await Busy(line.Enter(Person()), HeavyWork.Refusal(HeavyWork.Drafts, HeavyWork.RetryAfterSeconds));
        // but one back from a model is not: it waits its turn behind them
        answer.SetResult(7);
        await Task.Delay(100);
        Assert.False(model.IsCompleted);
        b1Turn.Dispose();
        a2.Dispose();
        foreach (var r in room) (await r.WaitAsync(wait)).Dispose();
        Assert.Equal(7, await model.WaitAsync(wait));
        a1.Dispose();
        // and once a person's drafts are made, their hands are free
        (await line.Enter(a)).Dispose();
    }

    [Fact]
    public void TheCapsAreTheProfilesUnlessSetWithinBounds()
    {
        Assert.Empty(new QueueSettings().Validate());
        Assert.Empty(new QueueSettings { MaxQueuedPerOwner = 50, MaxQueuedPerLane = 500 }.Validate());
        Assert.Contains("maxQueuedPerOwner", new QueueSettings { MaxQueuedPerOwner = 5 }.Validate().Keys);
        Assert.Contains("maxQueuedPerLane", new QueueSettings { MaxQueuedPerLane = 2_000_000 }.Validate().Keys);
        Assert.Contains("maxQueuedPerOwner", new QueueSettings { MaxQueuedPerOwner = 600, MaxQueuedPerLane = 500 }.Validate().Keys);
    }
}
