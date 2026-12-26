using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>The queue console: lanes are paused and resumed only through their own (audited) actions.</summary>
public class QueueAdminTests(TestApp app) : IClassFixture<TestApp>
{
    private static string[] Paused(JsonNode settings) => settings["pausedLanes"]!.AsArray().Select(l => l!.GetValue<string>()).Order().ToArray();

    private static async Task<bool> LanePaused(HttpClient c, string lane) =>
        (await c.GetJson("/api/admin/queue/stats"))["lanes"]!.AsArray().Single(l => l!["lane"]!.GetValue<string>() == lane)!["paused"]!.GetValue<bool>();

    /// <summary>The tests of this class share one server: each starts with every lane running.</summary>
    private static async Task ResumeAll(HttpClient c)
    {
        foreach (var lane in Paused(await c.GetJson("/api/admin/settings/queue")))
            (await c.PostAsync($"/api/admin/queue/lanes/{lane}/resume", null)).EnsureSuccessStatusCode();
        Assert.Empty(Paused(await c.GetJson("/api/admin/settings/queue")));
    }

    [DbFact]
    public async Task SavingTheQueueSettingsKeepsThePausedLanes()
    {
        var adminId = await app.CreateUser("queue_admin", admin: true);
        var admin = await app.Login("queue_admin");
        await ResumeAll(admin);

        // the settings tab was opened before the lane was paused: its copy of the section still lists no paused lane
        var form = (await admin.GetJson("/api/admin/settings/queue")).AsObject();
        Assert.Empty(Paused(form));
        (await admin.PostAsync("/api/admin/queue/lanes/ingest/pause", null)).EnsureSuccessStatusCode();
        Assert.True(await LanePaused(admin, "ingest"));

        // only an unrelated value changes in the form; the stale list goes back with it
        form["idleCpuPercent"] = 50;
        var saved = await admin.PutJson("/api/admin/settings/queue", form);
        Assert.Equal(["ingest"], Paused(saved));
        Assert.Equal(50, saved["idleCpuPercent"]!.GetValue<int>());
        Assert.True(await LanePaused(admin, "ingest"));
        var stored = await admin.GetJson("/api/admin/settings/queue");
        Assert.Equal(["ingest"], Paused(stored));
        Assert.Equal(50, stored["idleCpuPercent"]!.GetValue<int>());

        // nor does a form pause a lane: that is the lane's own action, which the audit log records
        form["pausedLanes"] = new JsonArray("ai");
        Assert.Equal(["ingest"], Paused(await admin.PutJson("/api/admin/settings/queue", form)));
        Assert.False(await LanePaused(admin, "ai"));

        (await admin.PostAsync("/api/admin/queue/lanes/ingest/resume", null)).EnsureSuccessStatusCode();
        Assert.Empty(Paused(await admin.GetJson("/api/admin/settings/queue")));
        Assert.False(await LanePaused(admin, "ingest"));
        // the newest entries of this administrator (ResumeAll may have resumed lanes before)
        var audit = (await admin.GetJson($"/api/admin/audit?action=queue.&actorId={adminId}"))["items"]!.AsArray()
            .Select(a => (a!["action"]!.GetValue<string>(), a["objectId"]!.GetValue<string>())).Take(2).ToList();
        Assert.Equal([("queue.resume", "ingest"), ("queue.pause", "ingest")], audit);
    }

    [DbFact]
    public async Task TheTimeLimitsOfLanesAndKindsAreListedAndChecked()
    {
        await app.CreateUser("queue_limits", admin: true);
        var admin = await app.Login("queue_limits");
        await app.CreateUser("queue_limits_user");
        var user = await app.Login("queue_limits_user");
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/queue/limits")).StatusCode);

        static JsonNode Lane(JsonNode limits, string lane) => limits["lanes"]!.AsArray().Single(l => l!["lane"]!.GetValue<string>() == lane)!;
        static JsonNode Kind(JsonNode limits, string kind) => limits["kinds"]!.AsArray().Single(k => k!["kind"]!.GetValue<string>() == kind)!;
        var limits = await admin.GetJson("/api/admin/queue/limits");
        Assert.Equal(10, Lane(limits, "engine")["defaultMinutes"]!.GetValue<double>());
        Assert.Null(Lane(limits, "engine")["minutes"]);
        // a backup takes hours: its handler says so
        var backup = Kind(limits, "admin.backup");
        Assert.Equal(("system", 720.0, 720.0, "handler"), (backup["lane"]!.GetValue<string>(), backup["handlerMinutes"]!.GetValue<double>(),
            backup["minutes"]!.GetValue<double>(), backup["source"]!.GetValue<string>()));
        var deliver = Kind(limits, "notify.deliver");
        Assert.Equal((10.0, "default"), (deliver["minutes"]!.GetValue<double>(), deliver["source"]!.GetValue<string>()));

        var form = (await admin.GetJson("/api/admin/settings/queue")).AsObject();
        try
        {
            form["timeLimitMinutes"] = new JsonObject { ["notify"] = 3, ["admin.backup"] = 1440 };
            await admin.PutJson("/api/admin/settings/queue", form);
            limits = await admin.GetJson("/api/admin/queue/limits");
            Assert.Equal(3, Lane(limits, "notify")["minutes"]!.GetValue<int>());
            Assert.Equal((3.0, "lane"), (Kind(limits, "notify.deliver")["minutes"]!.GetValue<double>(), Kind(limits, "notify.deliver")["source"]!.GetValue<string>()));
            Assert.Equal((1440.0, "kind"), (Kind(limits, "admin.backup")["minutes"]!.GetValue<double>(), Kind(limits, "admin.backup")["source"]!.GetValue<string>()));

            // a run of no time, or of more than a week, is refused with the keys at fault
            foreach (var bad in new[] { 0, 10081 })
            {
                form["timeLimitMinutes"] = new JsonObject { ["reports"] = bad };
                var r = await admin.PutAsJsonAsync("/api/admin/settings/queue", form);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
                var errors = JsonNode.Parse(await r.Content.ReadAsStringAsync())!["errors"]!["timeLimitMinutes"]!.AsArray();
                Assert.Contains("reports", errors.Single()!.GetValue<string>());
            }
            Assert.Equal(3, (await admin.GetJson("/api/admin/settings/queue"))["timeLimitMinutes"]!["notify"]!.GetValue<int>());
        }
        finally
        {
            form["timeLimitMinutes"] = new JsonObject();
            await admin.PutJson("/api/admin/settings/queue", form);
        }
    }

    [DbFact]
    public async Task LanesPausedAtTheSameTimeAreAllPaused()
    {
        await app.CreateUser("queue_admin2", admin: true);
        var admin = await app.Login("queue_admin2");
        await ResumeAll(admin);
        string[] lanes = ["ai", "ingest", "notify", "reports", "system"];
        for (var round = 0; round < 5; round++)
        {
            var answers = await Task.WhenAll(lanes.Select(l => admin.PostAsync($"/api/admin/queue/lanes/{l}/pause", null)));
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
            Assert.Equal(lanes.Order().ToArray(), Paused(await admin.GetJson("/api/admin/settings/queue")));
            answers = await Task.WhenAll(lanes.Select(l => admin.PostAsync($"/api/admin/queue/lanes/{l}/resume", null)));
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
            Assert.Empty(Paused(await admin.GetJson("/api/admin/settings/queue")));
        }
    }
}
