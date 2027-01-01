using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.App.Web;
using Raval.Core.Data;
using Raval.Tests.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.WebHosting;

/// <summary>The first requests of a web edition: on an empty database, and on one that does not answer.</summary>
public class WebStartTests
{
    [DbFact]
    public async Task TheFirstRequestPreparesAnEmptyDatabaseAndTheCodeOfTheProjectMakesTheFirstAdministrator()
    {
        var name = "raval_t_" + Guid.NewGuid().ToString("N")[..12];
        var address = new NpgsqlConnectionStringBuilder(TestDb.ServerConnection) { Database = name }.ConnectionString;
        await using (var c = await PatientConnects.Open(TestDb.ServerConnection)) await c.ExecuteAsync($"create database {name}");
        try
        {
            await using var web = await Container.Start(WebApp.Variables(address));
            var browser = web.Client();
            // the pages are there at once; whoever asks the API waits for the migrations (on a slow machine they are told to
            // come back, as the browser does)
            var meta = await WhenReady(browser);
            Assert.Equal("web", meta["edition"]!.GetValue<string>());
            Assert.True(meta["firstRun"]!.GetValue<bool>());
            var db = web.Get<Db>();
            Assert.Equal("web", await db.Scalar<string>("select value from core.web_state where key = 'edition'"));
            Assert.Empty((await Migrator.PendingAsync(db.Source))!);

            object Admin(string? token) => new { token, username = "boss", displayName = "مدیر", password = "First-Admin-Pass-1", orgName = "بانک نمونه" };
            Assert.Equal(403, await browser.Status(HttpMethod.Post, "/api/setup/first-admin", Admin(null)));
            Assert.Equal(403, await browser.Status(HttpMethod.Post, "/api/setup/first-admin", Admin("another code")));
            Assert.Equal(200, await browser.Status(HttpMethod.Post, "/api/setup/first-admin", Admin(" " + WebApp.SetupToken + " ")));
            Assert.Equal("boss", (await browser.GetJson("/api/auth/me"))["user"]!["username"]!.GetValue<string>());
            // the address the links of emails and prints lead to is the one its owner opened it by
            var general = (await browser.GetJson("/api/admin/settings/general"))!;
            Assert.Contains("\"publicUrl\":\"http://localhost\"", general.ToJsonString());
            // the variable stays where it is: it opens nothing any more
            Assert.Equal(409, await browser.Status(HttpMethod.Post, "/api/setup/first-admin", Admin(WebApp.SetupToken)));
            Assert.False((await browser.GetJson("/api/meta"))["firstRun"]!.GetValue<bool>());

            // a later process finds nothing to do and does not seed again
            var seeded = await db.Scalar<DateTime>("select at from core.web_state where key = 'seed'");
            await using var next = await Container.Start(WebApp.Variables(address));
            await WhenReady(next.Client());
            Assert.Equal(seeded, await db.Scalar<DateTime>("select at from core.web_state where key = 'seed'"));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = await PatientConnects.Open(TestDb.ServerConnection);
            await c.ExecuteAsync($"drop database if exists {name} with (force)");
        }
    }

    private static async Task<System.Text.Json.Nodes.JsonNode> WhenReady(HttpClient c)
    {
        for (var tries = 0; ; tries++)
        {
            using var r = await c.GetAsync("/api/meta");
            if (r.StatusCode != HttpStatusCode.ServiceUnavailable || tries == 8) return await r.Json();
            Assert.Contains((await r.Content.ReadFromJsonAsync<System.Text.Json.Nodes.JsonNode>())!["code"]!.GetValue<string>(), new[] { "starting", "migrating" });
        }
    }

    [Fact]
    public async Task ADatabaseThatDoesNotAnswerIsSaidAndAskedAgainByALaterRequest()
    {
        using var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        await using var web = await Container.Start(WebApp.Variables($"Host=127.0.0.1;Port={port};Username=u;Password=the-password;Database=d"), warm: false);
        for (var i = 0; i < 2; i++) // (the second is answered from the first: a database that is down is not asked by everyone)
        {
            using var r = await web.Client().GetAsync("/api/meta");
            var text = await r.Content.ReadAsStringAsync();
            Assert.Equal((503, "5", "no-store"), ((int)r.StatusCode, r.Headers.RetryAfter?.ToString(), r.Headers.CacheControl?.ToString()));
            Assert.Contains("\"code\":\"db_unreachable\"", text);
            Assert.DoesNotContain("127.0.0.1", text);
            Assert.DoesNotContain("the-password", text);
        }
        Assert.False(web.Get<WebStart>().Ready);
    }

    public static TheoryData<Exception, string> Failures => new()
    {
        { Pg("28P01", "password authentication failed for user \"postgres\""), "db_auth" },
        { Pg("XX000", "Tenant or user not found"), "db_tenant" },
        { Pg("XX000", "Circuit breaker open: Failed to retrieve database credentials"), "db_circuit" },
        { Pg("53300", "sorry, too many clients already"), "db_busy" },
        { Pg("XX000", "MaxClientsInSessionMode: max clients reached"), "db_busy" },
        { Pg("3D000", "database \"app\" does not exist"), "db_name" },
        { Pg("25006", "cannot execute INSERT in a read-only transaction"), "db_readonly" },
        { new NpgsqlException("x", new SocketException((int)SocketError.HostNotFound)), "db_host" },
        { new NpgsqlException("x", new SocketException((int)SocketError.ConnectionRefused)), "db_unreachable" },
        { new NpgsqlException("x", new TimeoutException()), "db_unreachable" },
        { Pg("55P03", "canceling statement due to lock timeout"), "migrating" },
        { new InvalidOperationException("the host is db.secret.test"), "start_failed" },
    };

    private static PostgresException Pg(string state, string message) => new(message, "FATAL", "FATAL", state);

    [Theory]
    [MemberData(nameof(Failures))]
    public void AFailedStartIsToldByItsKindAndNeverInTheDatabasesWords(Exception e, string code)
    {
        foreach (var x in new[] { e, new InvalidOperationException("outer", e) })
        {
            var told = WebStart.Told(x, migrating: false);
            Assert.Equal(code, told.Code);
            Assert.DoesNotContain("postgres\"", told.Title);
            Assert.DoesNotContain("secret.test", told.Title);
        }
        if (code == "start_failed") Assert.Equal("migration_failed", WebStart.Told(e, migrating: true).Code);
    }
}
