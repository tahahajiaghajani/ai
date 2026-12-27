using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
    /// <summary>Nobody (not even this test's own role) can open a new connection to the test database while it is off;
    /// the connections it has end with it (a database that is down), or go on without <paramref name="ending"/> (one that
    /// only refuses new connections).</summary>
    private async Task Connectable(bool on, bool ending = true)
    {
        await using var c = new NpgsqlConnection(TestDb.ServerConnection);
        await c.OpenAsync();
        await c.ExecuteAsync($"alter database {app.Database.Name} allow_connections {(on ? "true" : "false")}");
        if (!on && ending)
            await c.ExecuteAsync("select pg_terminate_backend(pid) from pg_stat_activity where datname = @name and pid <> pg_backend_pid()",
                new { name = app.Database.Name });
    }

    /// <summary>A statement as the test server's superuser.</summary>
    private static async Task AsSuperuser(string sql, object? args = null)
    {
        await using var c = new NpgsqlConnection(TestDb.ServerConnection);
        await c.OpenAsync();
        await c.ExecuteAsync(sql, args);
    }

    /// <summary>The backends of the test app's database probe.</summary>
    private async Task<List<int>> ProbeBackends()
    {
        await using var c = new NpgsqlConnection(TestDb.ServerConnection);
        await c.OpenAsync();
        return (await c.QueryAsync<int>("select pid from pg_stat_activity where datname = @name and application_name = 'raval-probe'",
            new { name = app.Database.Name })).ToList();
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
        var readiness = new ReadinessProbe(probe, db, app.Options, settings, app.Services.GetRequiredService<IHostApplicationLifetime>(),
            NullLogger<ReadinessProbe>.Instance);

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

    /// <summary>
    /// A database that answers the connections it has but refuses new ones (connections switched off here; a changed
    /// password of the application's account or the connection limit reached do the same) refuses the server's pool too:
    /// the server cannot open the connections requests need. Readiness says so at once — its own new connection is
    /// refused: a check, never an error of the probe (it answered 500 on every poll) — and /api/health within a minute,
    /// though the probe's kept connection answers (it said up for as long as the refusal lasted); both see the database
    /// take new connections again within seconds.
    /// </summary>
    [DbFact]
    public async Task ADatabaseThatRefusesNewConnectionsIsDownThoughTheProbesKeptConnectionAnswers()
    {
        var c = app.Client();
        Assert.Equal(HttpStatusCode.OK, (await Until(c, "/api/health", HttpStatusCode.OK, 15)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Until(c, "/api/health/ready", HttpStatusCode.OK, 10)).StatusCode);

        await Connectable(false, ending: false);
        try
        {
            Assert.NotEmpty(await ProbeBackends()); // the probe's kept connection goes on
            var answers = new List<HttpStatusCode>();
            var until = DateTime.UtcNow.AddSeconds(15);
            HttpResponseMessage notReady;
            while (true)
            {
                notReady = await c.GetAsync("/api/health/ready");
                answers.Add(notReady.StatusCode);
                if (notReady.StatusCode != HttpStatusCode.OK || DateTime.UtcNow > until) break;
                await Task.Delay(200);
            }
            Assert.DoesNotContain(HttpStatusCode.InternalServerError, answers);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, notReady.StatusCode);
            var r = await Body(notReady);
            Assert.False(r["ready"]!.GetValue<bool>());
            var database = r["checks"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "database")!;
            Assert.Equal("critical", database["status"]!.GetValue<string>());
            // the SQLSTATE, not the server's message (which names the database) to anyone who asks
            Assert.Equal("پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد (کد 55000).", database["message"]!.GetValue<string>());

            var down = await Until(c, "/api/health", HttpStatusCode.ServiceUnavailable, 90);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
            var body = await Body(down);
            Assert.Equal("down", body["database"]!.GetValue<string>());
            Assert.Equal("پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد (کد 55000).", body["title"]!.GetValue<string>());
            Assert.NotEmpty(await ProbeBackends());
        }
        finally { await Connectable(true); }

        Assert.Equal(HttpStatusCode.OK, (await Until(c, "/api/health", HttpStatusCode.OK, 30)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Until(c, "/api/health/ready", HttpStatusCode.OK, 15)).StatusCode);
    }

    /// <summary>
    /// Readiness answers checks, never an error of its own: a new connection the database refuses — the connection
    /// limit of the application's account reached (53300, which it took for a busy database and so stayed ready), its
    /// login taken away (28000, which escaped as an error) — takes the server out of service, by its SQLSTATE; what else
    /// it cannot read (here the account has no right on Raval's tables: an error that escaped too) is a warning of the
    /// queue's, logged once.
    /// </summary>
    [DbFact]
    public async Task ReadinessTellsARefusedConnectionAndWhatItCannotReadAsChecks()
    {
        var role = "raval_t_ready_" + Guid.NewGuid().ToString("N")[..10];
        await AsSuperuser($"create role {role} login password 'Ready-Probe-123'");
        try
        {
            await using var db = new Db(new NpgsqlConnectionStringBuilder(app.Database.ConnectionString)
                { Username = role, Password = "Ready-Probe-123" }.ConnectionString);
            var settings = new SettingsService(db, new ServiceCollection().BuildServiceProvider());
            await using var probe = new DatabaseProbe(db, NullLogger<DatabaseProbe>.Instance);
            var log = new CapturedLog();
            using var logs = new LoggerFactory([log]);
            var readiness = new ReadinessProbe(probe, db, app.Options, settings, app.Services.GetRequiredService<IHostApplicationLifetime>(),
                logs.CreateLogger<ReadinessProbe>());
            async Task<IReadOnlyList<ProbeCheck>> Until(Func<IReadOnlyList<ProbeCheck>, bool> done)
            {
                var until = DateTime.UtcNow.AddSeconds(20);
                while (true)
                {
                    var checks = await readiness.Check(CancellationToken.None); // reused for 2 seconds
                    if (done(checks) || DateTime.UtcNow > until) return checks;
                    await Task.Delay(200);
                }
            }
            static string Status(IReadOnlyList<ProbeCheck> checks, string key) => checks.Single(x => x.Key == key).Status;

            // (the first connection of an account just made may take a loaded machine longer than the probe's 3 seconds — Windows
            // starts a process for each, and CI runs the other tests beside it —: the database is down for the probe until it answers)
            var first = await Until(x => Status(x, "database") == HealthRules.Ok);
            Assert.True(Status(first, "database") == HealthRules.Ok, first.Single(x => x.Key == "database").Message);
            Assert.Equal(HealthRules.Warning, Status(first, "queue"));
            Assert.True(ReadinessProbe.Ready(first));
            var second = await Until(x => !ReferenceEquals(x, first));
            Assert.Equal(HealthRules.Warning, Status(second, "queue"));
            Assert.Single(log.Warnings("the queue could not be read"), e => e.Contains("42501"));

            await AsSuperuser($"alter role {role} connection limit 1"); // the probe's kept connection is the one
            var limit = await Until(x => !ReadinessProbe.Ready(x));
            Assert.False(ReadinessProbe.Ready(limit));
            Assert.Equal("پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد (کد 53300).", limit.Single(x => x.Key == "database").Message);

            await AsSuperuser($"alter role {role} connection limit -1 nologin");
            var login = await Until(x => x.Single(c => c.Key == "database").Message.Contains("28000"));
            Assert.False(ReadinessProbe.Ready(login));
            Assert.Equal("پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد (کد 28000).", login.Single(x => x.Key == "database").Message);
            Assert.Contains(log.Warnings("refuses a new connection"), e => e.Contains("28000"));

            await AsSuperuser($"alter role {role} login");
            Assert.True(ReadinessProbe.Ready(await Until(ReadinessProbe.Ready)));
        }
        finally
        {
            await AsSuperuser("select pg_terminate_backend(pid) from pg_stat_activity where usename = @role", new { role });
            await AsSuperuser($"drop role if exists {role}");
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

    /// <summary>The probe's checks until one is <paramref name="done"/> (or <paramref name="seconds"/> pass): the last.</summary>
    private static async Task<DbProbeResult> Until(DatabaseProbe probe, Func<DbProbeResult, bool> done, int seconds)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            var r = await probe.Check();
            if (done(r) || DateTime.UtcNow > until) return r;
            await Task.Delay(100);
        }
    }

    private static async Task AsSuperuser(string sql, object? args = null)
    {
        await using var c = new NpgsqlConnection(TestDb.ServerConnection);
        await c.OpenAsync();
        await c.ExecuteAsync(sql, args);
    }

    /// <summary>
    /// The kept connection answers whatever happens to new ones, so the probe also opens a new connection beside it as
    /// the pool would: refused — the account's connection limit reached, its login taken away — the database is down
    /// for the server (its pool cannot grow) while the kept connection answers all along, and up again as soon as a new
    /// connection is taken. (Every second here; every 30 seconds in the server.)
    /// </summary>
    [DbFact]
    public async Task ADatabaseThatRefusesNewConnectionsIsDownThoughTheKeptConnectionAnswers()
    {
        await NoProbes();
        var role = "raval_t_probe_" + Guid.NewGuid().ToString("N")[..10];
        await AsSuperuser($"create role {role} login password 'Probe-Refused-123'");
        try
        {
            await using var pool = new Db(new NpgsqlConnectionStringBuilder(db.ConnectionString) { Username = role, Password = "Probe-Refused-123" }.ConnectionString);
            await using var probe = new DatabaseProbe(pool, NullLogger<DatabaseProbe>.Instance) { NewConnectionEvery = TimeSpan.FromSeconds(1) };
            var first = await probe.Check();
            Assert.True(first.Up, first.Error);
            var kept = Assert.Single(await ProbeBackends());

            await AsSuperuser($"alter role {role} connection limit 1");
            var limit = await Until(probe, r => !r.Up, 30);
            Assert.False(limit.Up, "the database was up while it refused every new connection (the connection limit of the account)");
            Assert.Contains("too many connections", limit.Error);
            Assert.Equal("پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد (کد 53300).", limit.Refusal);
            Assert.Equal(kept, Assert.Single(await ProbeBackends()));
            await AsSuperuser($"alter role {role} connection limit -1");
            var back = await Until(probe, r => r.Up, 30);
            Assert.True(back.Up, $"the database stayed down once it took new connections again: {back.Error}");

            await AsSuperuser($"alter role {role} nologin");
            var login = await Until(probe, r => !r.Up, 30);
            Assert.False(login.Up, "the database was up while it refused every new connection (the account's login taken away)");
            Assert.Equal("پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد (کد 28000).", login.Refusal);
            Assert.Equal(kept, Assert.Single(await ProbeBackends()));
            await AsSuperuser($"alter role {role} login");
            back = await Until(probe, r => r.Up, 30);
            Assert.True(back.Up, $"the database stayed down once it took new connections again: {back.Error}");
        }
        finally
        {
            await AsSuperuser("select pg_terminate_backend(pid) from pg_stat_activity where usename = @role", new { role });
            await AsSuperuser($"drop role if exists {role}");
        }
    }

    /// <summary>
    /// A new connection that only waits longer than the pool's time to connect — the database busy starting backends
    /// for a burst of new connections — is no refusal: the database stays up while the kept connection answers.
    /// </summary>
    [DbFact]
    public async Task ANewConnectionThatOnlyWaitsLongerThanThePoolsTimeIsNoRefusal()
    {
        await NoProbes();
        await using var slow = new SlowConnects(db.ConnectionString);
        await using var pool = new Db(new NpgsqlConnectionStringBuilder(slow.ConnectionString) { Timeout = 2 }.ConnectionString);
        await using var probe = new DatabaseProbe(pool, NullLogger<DatabaseProbe>.Instance) { NewConnectionEvery = TimeSpan.FromSeconds(1) };
        var first = await probe.Check();
        Assert.True(first.Up, first.Error);

        slow.Delay = TimeSpan.FromSeconds(10);
        // a second new connection beside the kept one is tried only once the first ran out of the pool's 2 seconds
        var until = DateTime.UtcNow.AddSeconds(60);
        while (slow.Accepted < 3)
        {
            var r = await probe.Check();
            Assert.True(r.Up, $"the database was called down while new connections were only slow: {r.Error}");
            Assert.True(DateTime.UtcNow < until, $"the probe tried {slow.Accepted - 1} new connections beside its kept one");
            await Task.Delay(100);
        }
        var next = await NextCheck(probe, await probe.Check());
        Assert.True(next.Up, $"the database was called down while new connections were only slow: {next.Error}");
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
