using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Settings;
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

    /// <summary>
    /// A server whose pooled connections are all held by requests (a burst, a slow report) is busy, not out of service:
    /// readiness still answers at once — a load balancer gives up on a probe after a few seconds and would take the server
    /// out for being busy — and reads the queue and its settings (not cached: just saved) without waiting for the pool,
    /// however many probes ask at once. The server here has a pool of two of its own, so that the test holds two
    /// connections and not the test app's whole pool.
    /// </summary>
    [DbFact]
    public async Task ReadinessAnswersAtOnceWhileRequestsHoldEveryPooledConnection()
    {
        await using var db = new Db(new NpgsqlConnectionStringBuilder(app.Database.ConnectionString) { MaxPoolSize = 2, Timeout = 15 }.ConnectionString);
        var settings = new SettingsService(db, new ServiceCollection().BuildServiceProvider());
        await settings.Update<MonitoringSettings>(s => s.QueueStuckMinutes = 30, null);
        await using var probe = new DatabaseProbe(db, NullLogger<DatabaseProbe>.Instance);
        var readiness = new ReadinessProbe(probe, db, app.Options, settings, app.Services.GetRequiredService<IHostApplicationLifetime>());

        await using (var first = await db.OpenAsync())
        await using (var second = await db.OpenAsync())
        {
            var sw = Stopwatch.StartNew();
            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => readiness.Check(CancellationToken.None)));
            sw.Stop();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"readiness answered after {sw.Elapsed.TotalSeconds:0.0} s while the pool was busy");
            foreach (var checks in answers)
            {
                Assert.True(ReadinessProbe.Ready(checks));
                Assert.Equal(HealthRules.Ok, checks.Single(c => c.Key == "database").Status);
                // the queue was read, not given up on ("وضعیت صف خوانده نشد")
                Assert.Equal(HealthRules.Ok, checks.Single(c => c.Key == "queue").Status);
            }
        }
    }
}

/// <summary>
/// The probe's own connection, kept from one check to the next (<see cref="DatabaseProbe"/>). On a database without a
/// server beside it, so that the backend named «raval-probe» there is the probe's of the test.
/// </summary>
public class DatabaseProbeTests(TestDb db) : IClassFixture<TestDb>
{
    /// <summary>The backends of the probes connected to the test database.</summary>
    private async Task<List<int>> ProbeBackends()
    {
        await using var c = new NpgsqlConnection(TestDb.ServerConnection);
        await c.OpenAsync();
        return (await c.QueryAsync<int>("select pid from pg_stat_activity where datname = @name and application_name = 'raval-probe'",
            new { name = db.Name })).ToList();
    }

    /// <summary>Waits until no probe is connected to the test database (a backend leaves a moment after its client).</summary>
    private async Task NoProbes()
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while ((await ProbeBackends()).Count > 0)
        {
            Assert.True(DateTime.UtcNow < until, "the backend of a probe that is gone did not end");
            await Task.Delay(100);
        }
    }

    /// <summary>The probe's next check after <paramref name="after"/> (a result is reused for 5 seconds).</summary>
    private static async Task<DbProbeResult> NextCheck(DatabaseProbe probe, DbProbeResult after)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        while (true)
        {
            var r = await probe.Check();
            if (r.CheckedAt > after.CheckedAt) return r;
            Assert.True(DateTime.UtcNow < until, "the probe did not check the database again");
            await Task.Delay(100);
        }
    }

    /// <summary>
    /// A sign-in storm at the start of the day grows the pool, and on Windows each new backend is a process of its own: a
    /// new connection may wait seconds behind theirs while the database answers the connections it has at once. The probe
    /// asks on the connection it kept, so the database is up for it — a new connection of the probe's own would run out of
    /// its 3 seconds, and /api/health would answer 503 «database down» for a server that is busy.
    /// </summary>
    [DbFact]
    public async Task TheDatabaseIsUpWhileNewConnectionsWaitLongerThanTheProbe()
    {
        await NoProbes();
        await using var slow = new SlowConnects(db.ConnectionString);
        await using var pool = new Db(slow.ConnectionString);
        await using var probe = new DatabaseProbe(pool, NullLogger<DatabaseProbe>.Instance);
        var first = await probe.Check();
        Assert.True(first.Up, first.Error);

        slow.Delay = TimeSpan.FromSeconds(10);
        var next = await NextCheck(probe, first);
        Assert.True(next.Up, $"the database was called down while only new connections were slow: {next.Error}");
        Assert.Single(await ProbeBackends());
    }

    /// <summary>A kept connection that no longer works (its backend ended, as a restart of the database ends them all) is
    /// replaced within the probe's time: the database is down only when a new connection does not answer either.</summary>
    [DbFact]
    public async Task AKeptConnectionWhoseBackendEndedIsReplacedBeforeTheDatabaseIsCalledDown()
    {
        await NoProbes();
        await using var probe = new DatabaseProbe(db.Db, NullLogger<DatabaseProbe>.Instance);
        var first = await probe.Check();
        Assert.True(first.Up, first.Error);
        var before = Assert.Single(await ProbeBackends());
        await using (var c = new NpgsqlConnection(TestDb.ServerConnection))
        {
            await c.OpenAsync();
            Assert.True(await c.ExecuteScalarAsync<bool>("select pg_terminate_backend(@before)", new { before }));
        }

        var next = await NextCheck(probe, first);
        Assert.True(next.Up, $"the database was called down when only the probe's kept connection was gone: {next.Error}");
        var after = Assert.Single(await ProbeBackends());
        Assert.NotEqual(before, after);
    }

    /// <summary>The kept connection ends with the probe: the server's services dispose it as the server stops.</summary>
    [DbFact]
    public async Task TheKeptConnectionEndsWithTheProbe()
    {
        await NoProbes();
        var probe = new DatabaseProbe(db.Db, NullLogger<DatabaseProbe>.Instance);
        var first = await probe.Check();
        Assert.True(first.Up, first.Error);
        Assert.Single(await ProbeBackends());
        await probe.DisposeAsync();
        await NoProbes();
    }
}
