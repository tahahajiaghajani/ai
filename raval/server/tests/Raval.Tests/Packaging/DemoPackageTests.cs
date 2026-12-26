using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Security;
using Raval.Modules.Admin;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Packaging;

/// <summary>
/// <c>raval demo-package</c> (docs/spec/DEMO.md §6) on an installation as the installer leaves it: the demo is built on a
/// database and a folder of its own — the live database is not opened, and neither is left behind — into a package of
/// kind demo in &lt;data&gt;\demo, which the home page's «شروع سریع» offers. Restored as the next start restores it, it
/// carries no history of its making, its people sign in, and its cases wait where the guide says.
/// </summary>
public class DemoPackageTests
{
    private static readonly string Server = TestDb.ServerConnection;

    [DbFact]
    public async Task Builds_the_demo_on_a_database_of_its_own_and_restores_into_the_installation()
    {
        if (!await PackageCliTests.PgDumpFitsServer()) return; // DevSetupTests tells when the programs given do not fit the server
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_demo_" + id;
        var role = "raval_t_demoapp_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-demo-pkg-" + id);
        var su = new NpgsqlConnectionStringBuilder(Server);
        string[] pgBin = TestDb.PgBin is { } bin ? ["--pg-bin", bin] : [];
        var database = new NpgsqlConnectionStringBuilder(Server) { Database = dbName, Pooling = false }.ConnectionString;
        async Task<T> Scalar<T>(string sql, object? args = null)
        {
            await using var c = new NpgsqlConnection(database);
            return (await c.ExecuteScalarAsync<T>(sql, args))!;
        }
        async Task Exec(string sql, object? args = null)
        {
            await using var c = new NpgsqlConnection(database);
            await c.ExecuteAsync(sql, args);
        }
        // the temporary databases of this installation's runs: those made for its account, which nothing else on the server
        // uses, and the one its package names — what other runs on the server have going at the moment is theirs
        async Task<List<string>> DemoDatabases(string? reported = null)
        {
            await using var c = new NpgsqlConnection(Server);
            return [.. await c.QueryAsync<string>("""
                select d.datname from pg_database d join pg_roles r on r.oid = d.datdba
                where d.datname like 'raval\_demo\_%' and r.rolname = @role or d.datname = @reported
                """, new { role, reported })];
        }
        try
        {
            Assert.Equal(0, await Cli.Run("setup",
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ]));
            var options = RavalConfig.Load(dataDir);
            options.Db.PgBinDir = TestDb.PgBin;
            var keyId = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
            await Exec("insert into core.settings (key, value) values ('live_marker', '{}'::jsonb)");
            var audited = await Scalar<long>("select count(*) from core.audit_log");

            // the demo on a database of its own, into <data>/demo, never over another file
            Assert.Equal(0, await Cli.Run("demo-package", ["--data-dir", dataDir, .. pgBin]));
            var file = Path.Combine(dataDir, "demo", DemoPackageCommand.FileName);
            var m = BackupPackage.Inspect(file);
            Assert.Equal("demo", m.Kind);
            Assert.Equal(keyId, m.KeyId); // the installation's key: `raval restore` of the package here keeps it
            Assert.Equal("بانک نمونه", m.Organization);
            Assert.StartsWith("raval_demo_", m.Database);
            Assert.True(m.Counts.Users > 20, $"{m.Counts.Users} people");
            Assert.True(m.Counts.Workspaces >= 3 && m.Counts.Processes >= 10 && m.Counts.Cases > 0 && m.Counts.Documents > 0,
                System.Text.Json.JsonSerializer.Serialize(m.Counts));
            Assert.True(m.Blobs.Count > 0);
            Assert.Equal(0, m.Blobs.Missing);
            Assert.Equal(2, await Cli.Run("demo-package", ["--data-dir", dataDir, .. pgBin]));

            // the live database is as it was; the temporary database and folder are gone
            Assert.Equal(1, await Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
            Assert.Equal(0, await Scalar<long>("select count(*) from iam.users where username = 'dev.ghasemi'"));
            Assert.Equal(audited, await Scalar<long>("select count(*) from core.audit_log"));
            Assert.Empty(await DemoDatabases(m.Database));
            Assert.False(Directory.Exists(options.TempDir) && Directory.EnumerateDirectories(options.TempDir, "demo-package-*").Any());

            // restored as the next start restores it: the demo, without the history of its making
            var started = await Scalar<DateTime>("select now()");
            var outcome = await PackageCliTests.Stage(options, file, Guid.NewGuid(), keyId);
            Assert.True(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
            Assert.False(outcome["unreadableSecrets"]!.GetValue<bool>());
            NpgsqlConnection.ClearAllPools();
            // nor does it hold any stored secret: restored under another master key, it asks for none again
            await using (var c = new NpgsqlConnection(database))
            {
                await c.OpenAsync();
                Assert.Equal(0, (await Backups.ProbeSecrets(c, SecretProtector.NewKey()))!.Value.Samples);
            }
            Assert.Equal(0, await Scalar<long>("select count(*) from core.settings where key = 'live_marker'"));
            Assert.True(await Scalar<bool>("select (value ->> 'enabled')::boolean from core.settings where key = 'demo'"));
            Assert.Equal(0, await Scalar<long>("select count(*) from core.audit_log where at < @started", new { started }));
            Assert.Equal(0, await Scalar<long>("select count(*) from core.audit_checkpoints"));
            Assert.Equal(0, await Scalar<long>("select count(*) from iam.sessions"));
            Assert.Equal(0, await Scalar<long>("select count(*) from core.jobs where status <> 'queued' or dedupe_key like 'recurring:%'"));
            Assert.Equal(0, await Scalar<long>("select count(*) from core.health_alerts"));
            // no change of the seeding waits for its watchers' digest, which the first start would send as news of the moment
            Assert.Equal(0, await Scalar<long>("select count(*) from forms.watch_events"));
            // the documents were indexed before the package was written, and the people's notifications made
            Assert.Equal(0, await Scalar<long>("select count(*) from docs.document_versions where index_status <> 'indexed'"));
            Assert.True(await Scalar<long>("select count(*) from docs.chunks") > 0);
            Assert.True(await Scalar<long>("select count(*) from core.notifications n join iam.users u on u.id = n.user_id where u.username = 'dev.head'") > 0);

            // its people sign in, and the leave request waits in dev.head's kartable
            options.Ai.Runtime = "off";
            options.Security.WindowsAuth = false;
            options.Server.HttpPort = 0;
            options.Server.HttpsPort = 0;
            var app = ServerHost.Build([], options, null, b => b.WebHost.UseTestServer());
            await app.StartAsync();
            try
            {
                Assert.Equal(file, app.Services.GetRequiredService<ImportService>().FindDemo()?.File);
                var ghasemi = await Login(app, "dev.ghasemi", DemoSeeder.DefaultPassword);
                var me = await ghasemi.GetFromJsonAsync<JsonObject>("/api/auth/me");
                Assert.Equal("dev.ghasemi", me!["user"]!["username"]!.GetValue<string>());
                var waiting = await Scalar<Guid>("""
                    select t.id from bpm.tasks t join iam.users u on u.id = t.assignee_id
                    where u.username = 'dev.head' and t.status = 'open' and t.name = 'تأیید مدیر مستقیم'
                    order by t.created_at, t.id limit 1
                    """);
                Assert.NotEqual(Guid.Empty, waiting);
                var head = await Login(app, "dev.head", DemoSeeder.DefaultPassword);
                var kartable = await head.GetFromJsonAsync<JsonObject>("/api/kartable?folder=current&pageSize=100");
                Assert.Contains(kartable!["items"]!.AsArray(), x => x!["id"]!.GetValue<Guid>() == waiting);
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = new NpgsqlConnection(Server);
            await c.OpenAsync();
            // a temporary database a failed run left is this installation's account's: dropped before the account is
            foreach (var name in (await c.QueryAsync<string>("select datname from pg_database where datname = @dbName or starts_with(datname, @p)",
                         new { dbName, p = dbName + "__" })).Concat(await DemoDatabases()))
                await c.ExecuteAsync($"drop database if exists \"{name}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    /// <summary>An HTTP client of the test server signed in as the user (session cookie).</summary>
    private static async Task<HttpClient> Login(WebApplication app, string username, string password)
    {
        var jar = new System.Net.CookieContainer();
        var c = new HttpClient(new Cookies(jar) { InnerHandler = app.GetTestServer().CreateHandler() }) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        var r = await c.PostAsJsonAsync("/api/auth/login", new { username, password });
        Assert.True(r.IsSuccessStatusCode, $"{username}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        return c;
    }

    private sealed class Cookies(System.Net.CookieContainer jar) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = jar.GetCookieHeader(request.RequestUri!);
            if (!string.IsNullOrEmpty(header)) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var s in set) jar.SetCookies(request.RequestUri!, s);
            return response;
        }
    }
}
