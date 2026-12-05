using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The probes monitoring tools poll without signing in: /api/health answers 503 «database down» while PostgreSQL does
/// not answer (it said ok before), and /api/health/ready takes the server out of service with it.
/// </summary>
public class HealthProbeTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>Nobody (not even this test's own role) can connect to the test database while it is off.</summary>
    private async Task Connectable(bool on)
    {
        await using var c = new NpgsqlConnection(TestDb.ServerConnection);
        await c.OpenAsync();
        await c.ExecuteAsync($"alter database {app.Database.Name} allow_connections {(on ? "true" : "false")}");
        if (!on)
            await c.ExecuteAsync("select pg_terminate_backend(pid) from pg_stat_activity where datname = @name and pid <> pg_backend_pid()",
                new { name = app.Database.Name });
    }

    /// <summary>The body of any answer (<see cref="HttpJson.Json"/> refuses one that is not a success).</summary>
    private static async Task<JsonNode> Body(HttpResponseMessage r) => JsonNode.Parse(await r.Content.ReadAsStringAsync())!;

    /// <summary>Polls until the answer has the status (a probe's result is reused for a few seconds).</summary>
    private static async Task<HttpResponseMessage> Until(HttpClient c, string url, HttpStatusCode status, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var r = await c.GetAsync(url);
            if (r.StatusCode == status || DateTime.UtcNow > until) return r;
            await Task.Delay(200);
        }
    }

    [DbFact]
    public async Task HealthAndReadinessSayTheDatabaseIsDownWhileItIsDown()
    {
        var c = app.Client();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/health")).StatusCode);

        await Connectable(false);
        try
        {
            var down = await Until(c, "/api/health", HttpStatusCode.ServiceUnavailable, 15);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
            var body = await Body(down);
            Assert.False(body["ok"]!.GetValue<bool>());
            Assert.Equal("down", body["database"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(body["version"]!.GetValue<string>()));

            var notReady = await Until(c, "/api/health/ready", HttpStatusCode.ServiceUnavailable, 10);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, notReady.StatusCode);
            var r = await Body(notReady);
            Assert.False(r["ready"]!.GetValue<bool>());
            Assert.Equal("critical", r["status"]!.GetValue<string>());
            Assert.Contains(r["checks"]!.AsArray(), x => x!["key"]!.GetValue<string>() == "database" && x["status"]!.GetValue<string>() == "critical");
        }
        finally { await Connectable(true); }

        var back = await Until(c, "/api/health", HttpStatusCode.OK, 15);
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        var up = await back.Json();
        Assert.True(up["ok"]!.GetValue<bool>());
        Assert.Equal("up", up["database"]!.GetValue<string>());
        var ready = await Until(c, "/api/health/ready", HttpStatusCode.OK, 10);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        var checks = (await ready.Json())["checks"]!.AsArray();
        Assert.Equal("ok", checks.Single(x => x!["key"]!.GetValue<string>() == "database")!["status"]!.GetValue<string>());
        Assert.Contains(checks, x => x!["key"]!.GetValue<string>() == "queue");
    }
}
