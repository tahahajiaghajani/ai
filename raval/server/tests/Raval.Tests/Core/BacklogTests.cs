using System.Net;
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

    /// <summary>Jobs that wait in the queue for a day (no worker takes them).</summary>
    private Task Queued(string lane, Guid? owner, int count) => app.Database.Db.Exec("""
        insert into core.jobs (id, lane, kind, owner_id, run_at)
        select gen_random_uuid(), @lane, 'test.backlog', @owner, now() + interval '1 day' from generate_series(1, @count)
        """, new { lane, owner, count });

    private async Task Caps(int perOwner, int perLane, Func<Task> body)
    {
        await Settings.Update<QueueSettings>(q => { q.MaxQueuedPerOwner = perOwner; q.MaxQueuedPerLane = perLane; }, null);
        try { await body(); }
        finally
        {
            await Settings.Update<QueueSettings>(q => { q.MaxQueuedPerOwner = 0; q.MaxQueuedPerLane = 0; }, null);
            await app.Database.Db.Exec("delete from core.jobs where kind = 'test.backlog'");
        }
    }

    private Task<Guid> Ask(string lane, Guid owner) =>
        Queue.Enqueue(lane, "test.backlog", new { }, new EnqueueOptions(RunAt: Later, OwnerId: owner, Admit: true));

    [DbFact]
    public Task WorkAPersonAsksForStopsAtTheirCapWhileTheSystemsGoesOn() => Caps(10, 1000, async () =>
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
    public Task AFullLaneRefusesWhatPeopleAskForButNotTheSystemsWork() => Caps(10, 20, async () =>
    {
        await Queued(Lanes.Ai, null, 20);
        var refused = await Assert.ThrowsAsync<QueueFullException>(() => Ask(Lanes.Ai, Guid.NewGuid()));
        Assert.Contains("صف «هوش مصنوعی» پر است", refused.Message);
        await Queue.Enqueue(Lanes.Ai, "test.backlog", new { }, new EnqueueOptions(RunAt: Later));
    });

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
            await Caps(10, 1000, async () =>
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
        // a plain read stays out of both
        Assert.Null(Line("GET", "/api/forms/{id:guid}/import/template"));

        // sized by the hardware profile: a laptop serves two files at once and lets eight wait; report runs keep two thirds of the pool free
        var laptop = HardwareProfile.From(new HardwareInfo("test", "h", 8, 4, true, false, 16_384, 12_000, 100_000, []), new RavalOptions { Resources = { Profile = "laptop" } });
        var large = HardwareProfile.From(new HardwareInfo("test", "h", 32, 16, true, false, 65_536, 50_000, 100_000, []), new RavalOptions { Resources = { Profile = "large" } });
        Assert.Equal((2, 8), (HeavyWork.FilesLine(laptop).PermitLimit, HeavyWork.FilesLine(laptop).QueueLimit));
        Assert.Equal((6, 24), (HeavyWork.FilesLine(large).PermitLimit, HeavyWork.FilesLine(large).QueueLimit));
        Assert.Equal(laptop.DbPoolSize / 3, HeavyWork.ReportsLine(laptop).PermitLimit);
        Assert.Contains("کار سنگین", HeavyWork.Refusal(HeavyWork.Files, 30));
        Assert.Contains("۳۰ ثانیهٔ دیگر", HeavyWork.Refusal(HeavyWork.Reports, 30));
        Assert.Equal("۴ دقیقهٔ دیگر", Backlog.Wait(200));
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
