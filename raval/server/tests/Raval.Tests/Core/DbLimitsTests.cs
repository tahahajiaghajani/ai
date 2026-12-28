using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>Tells the database limits its statements run under.</summary>
public sealed class DbLimitsJob : IJobHandler
{
    public string Kind => "test.db_limits";
    public string Lane => Lanes.System;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var db = job.Services.GetRequiredService<Db>();
        return JobOutcome.Done(new JsonObject
        {
            ["statement"] = await db.Scalar<string>("show statement_timeout", ct: ct),
            ["lock"] = await db.Scalar<string>("show lock_timeout", ct: ct),
            ["inTransaction"] = await db.Tx(async (c, tx) => await c.ExecuteScalarAsync<string>(tx.Cmd("show statement_timeout", null, ct))),
        });
    }
}

/// <summary>
/// Every statement of the server runs under server-side limits: of its own time and of its wait for a lock, so one heavy
/// query or one long transaction cannot hold connections, or the requests queued behind its locks, for long.
/// </summary>
public class DbLimitsTests(TestApp app) : IClassFixture<TestApp>
{
    private Db Db => app.Services.GetRequiredService<Db>();

    private async Task<(string Statement, string Lock)> Limits() =>
        (await Db.Scalar<string>("show statement_timeout") ?? "", await Db.Scalar<string>("show lock_timeout") ?? "");

    [DbFact]
    public async Task EveryStatementOfTheServerHasATimeLimitAndALockLimit()
    {
        Assert.Equal(("30s", "5s"), await Limits());
        Assert.Equal("30s", await Db.Tx(async (c, tx) => await c.ExecuteScalarAsync<string>(tx.Cmd("show statement_timeout"))));
        Assert.Null(Db.CommandTimeout());
    }

    [DbFact]
    public async Task EachPathHasItsOwnLimitsAndAConnectionBackInThePoolForgetsThem()
    {
        using (DbLimits.For(DbPath.Export))
        {
            Assert.Equal(("5min", "30s"), await Limits());
            Assert.Equal("5min", await Db.Tx(async (c, tx) => await c.ExecuteScalarAsync<string>(tx.Cmd("show statement_timeout"))));
            // the client waits past the server's limit
            Assert.Equal(315, Db.CommandTimeout());
            Assert.Equal(315, await Db.Tx(async (c, tx) => await Task.FromResult(tx.Cmd("select 1").CommandTimeout)));
        }
        using (DbLimits.For(DbPath.Job)) Assert.Equal(("10min", "30s"), await Limits());
        using (DbLimits.For(DbPath.Maintenance))
        {
            Assert.Equal(("0", "0"), await Limits());
            Assert.Equal(0, Db.CommandTimeout());
        }
        Assert.Equal(DbPath.Request, DbLimits.Path);

        // the connection an export used goes back to the pool with the request's limits again
        var (pid, exported) = await Pid(DbPath.Export);
        Assert.Equal("5min", exported);
        var found = false;
        for (var i = 0; i < 200 && !found; i++)
        {
            var (again, limit) = await Pid(DbPath.Request);
            if (again != pid) continue;
            found = true;
            Assert.Equal("30s", limit);
        }
        Assert.True(found, "the pool never handed the export's connection out again");
    }

    private async Task<(int Pid, string Statement)> Pid(DbPath path)
    {
        using var scope = DbLimits.For(path);
        return await Db.Use(async c => (await c.ExecuteScalarAsync<int>("select pg_backend_pid()"), await c.ExecuteScalarAsync<string>("show statement_timeout") ?? ""));
    }

    [DbFact]
    public async Task AJobRunsUnderTheJobLimits()
    {
        app.Services.GetRequiredService<JobRegistry>().Add("test.db_limits", Lanes.System, typeof(DbLimitsJob));
        var queue = app.Services.GetRequiredService<JobQueue>();
        var id = await queue.Enqueue(Lanes.System, "test.db_limits", new { });
        var until = DateTime.UtcNow.AddSeconds(20);
        JobRow? job;
        while ((job = await queue.Get(id))!.Status is "queued" or "running" && DateTime.UtcNow < until) await Task.Delay(100);
        Assert.Equal("done", job!.Status);
        Assert.Equal("10min", job.Result!["statement"]!.GetValue<string>());
        Assert.Equal("30s", job.Result["lock"]!.GetValue<string>());
        Assert.Equal("10min", job.Result["inTransaction"]!.GetValue<string>());
    }

    [DbFact]
    public async Task ARequestWaitingForALockIsToldToTryAgainAfterItsLockLimit()
    {
        await app.CreateUser("dbl_admin", admin: true);
        var admin = await app.Login("dbl_admin");
        var form = await admin.GetJson("/api/admin/settings/monitoring");
        await app.Database.Db.Exec("insert into core.settings (key, value) values ('monitoring', '{}'::jsonb) on conflict (key) do nothing");

        // another transaction holds the section's row, as a long import holds a numbering counter
        await using var c = new NpgsqlConnection(app.Database.ConnectionString);
        await c.OpenAsync();
        await using (var tx = await c.BeginTransactionAsync())
        {
            await c.ExecuteAsync("select 1 from core.settings where key = 'monitoring' for update", transaction: tx);
            var sw = Stopwatch.StartNew();
            var r = await admin.PutAsJsonAsync("/api/admin/settings/monitoring", form);
            sw.Stop();
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.ServiceUnavailable, $"{(int)r.StatusCode} after {sw.Elapsed}: {body}");
            Assert.Equal("db_locked", JsonNode.Parse(body)!["code"]!.GetValue<string>());
            Assert.NotNull(r.Headers.RetryAfter);
            // the lock limit (5 s), not the client's own timeout of a minute
            Assert.InRange(sw.Elapsed.TotalSeconds, 4, 20);
            await tx.RollbackAsync();
        }
        // once the other transaction ended the same save goes through
        (await admin.PutAsJsonAsync("/api/admin/settings/monitoring", form)).EnsureSuccessStatusCode();
    }

    [DbFact]
    public async Task TheLimitsAreSetOnTheOperationsPageAndReachTheConnections()
    {
        await app.CreateUser("dbl_admin2", admin: true);
        var admin = await app.Login("dbl_admin2");
        await app.CreateUser("dbl_user");
        var user = await app.Login("dbl_user");
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync("/api/admin/settings/database", new { requestSeconds = 600 })).StatusCode);

        var form = (await admin.GetJson("/api/admin/settings/database")).AsObject();
        Assert.Equal((30, 5, 300, 600, 30), (form["requestSeconds"]!.GetValue<int>(), form["requestLockSeconds"]!.GetValue<int>(),
            form["exportSeconds"]!.GetValue<int>(), form["jobSeconds"]!.GetValue<int>(), form["backgroundLockSeconds"]!.GetValue<int>()));
        var refresher = app.Services.GetRequiredService<DbLimitsRefresher>();
        try
        {
            foreach (var (key, bad) in new[] { ("requestSeconds", 1), ("requestLockSeconds", 0), ("exportSeconds", 4000), ("jobSeconds", 10), ("backgroundLockSeconds", 601) })
            {
                var wrong = form.DeepClone().AsObject();
                wrong[key] = bad;
                var r = await admin.PutAsJsonAsync("/api/admin/settings/database", wrong);
                Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
                Assert.NotNull(JsonNode.Parse(await r.Content.ReadAsStringAsync())!["errors"]![key]);
            }

            form["requestSeconds"] = 45;
            form["exportSeconds"] = 120;
            await admin.PutJson("/api/admin/settings/database", form);
            // every server reads the section again within seconds; this one now
            await refresher.Refresh();
            Assert.Equal(("45s", "5s"), await Limits());
            using (DbLimits.For(DbPath.Export)) Assert.Equal(("2min", "30s"), await Limits());
            // a request's export follows the new limit too
            Assert.Equal(DbPath.Export, DbLimits.PathOf(new PathString("/api/forms/" + Guid.NewGuid() + "/export")));
        }
        finally
        {
            await admin.PutJson("/api/admin/settings/database", new JsonObject());
            await refresher.Refresh();
        }
        Assert.Equal(("30s", "5s"), await Limits());
    }

    [Fact]
    public void ExportsAndImportsAreKnownByTheirUrl()
    {
        foreach (var url in new[] { "/api/forms/1/export", "/api/forms/1/import/preview", "/api/admin/users/import/file", "/api/admin/audit/export",
                     "/api/reports/1/export", "/api/admin/holidays/import", "/api/reports/pdf", "/api/reports/1/pdf", "/api/dashboards/1/pdf",
                     "/api/forms/1/records/2/print" })
            Assert.Equal(DbPath.Export, DbLimits.PathOf(new PathString(url)));
        foreach (var url in new[] { "/api/forms/1/records", "/api/forms/exports-list", "/api/admin/audit", "/export", "/assets/import.js",
                     "/api/forms/1/print-templates", "/api/forms/1/records/2/prints", "/api/reports/1/printed", "/api/verify/x" })
            Assert.Equal(DbPath.Request, DbLimits.PathOf(new PathString(url)));
    }

    [Fact]
    public void ATimeOrLockLimitIsAPersian503ThatMayBeTriedAgain()
    {
        var statement = ErrorHandling.Map(new PostgresException("canceling statement due to statement timeout", "ERROR", "ERROR", "57014"));
        var locked = ErrorHandling.Map(new PostgresException("canceling statement due to lock timeout", "ERROR", "ERROR", "55P03"));
        Assert.Equal((503, "db_timeout"), (statement.Item1, statement.Item2));
        Assert.Equal((503, "db_locked"), (locked.Item1, locked.Item2));
        Assert.Contains("در دست کار دیگری", locked.Item3);
        Assert.True(DbErrors.Transient(new PostgresException("", "ERROR", "ERROR", "55P03")));
    }
}
