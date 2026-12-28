using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Data;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Packaging;

/// <summary>
/// While `raval setup` has not finished an upgrade (setup-pending.txt in the data folder), nothing but `raval setup`
/// migrates the database: before, a setup that failed — the installer had replaced raval.exe already — left the services
/// held and wrote in setup-error.txt that `raval service start` starts them "as they are", while the new version's server
/// applied its migrations at its start, without the safety backup setup takes before them.
/// </summary>
public class SetupPendingTests
{
    private static readonly string Server = TestDb.ServerConnection;

    [DbFact]
    public async Task Until_setup_finishes_an_upgrade_neither_the_server_nor_raval_migrate_migrates_the_database()
    {
        if (!await PackageCliTests.PgDumpFitsServer()) return; // DevSetupTests tells when the programs given do not fit the server
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_pending_" + id;
        var role = "raval_t_pendingapp_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-pending-cli-" + id);
        var su = new NpgsqlConnectionStringBuilder(Server);
        var database = new NpgsqlConnectionStringBuilder(Server) { Database = dbName, Pooling = false }.ConnectionString;
        async Task<long> Applied(string name)
        {
            await using var c = await PatientConnects.Open(database);
            return await c.ExecuteScalarAsync<long>("select count(*) from core.migrations where name = @name", new { name });
        }
        WebApplication Host()
        {
            var options = RavalConfig.Load(dataDir);
            options.Ai.Runtime = "off";
            options.Security.WindowsAuth = false;
            options.Server.HttpPort = 0;
            options.Server.HttpsPort = 0;
            return ServerHost.Build([], options, null, b => b.WebHost.UseTestServer());
        }
        var mark = Path.Combine(dataDir, SetupPending.FileName);
        try
        {
            Assert.Equal(0, await Cli.Run("setup",
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ]));
            Assert.False(File.Exists(mark));
            var config = RavalConfig.Load(dataDir);
            if (TestDb.PgBin is { } bin) { config.Db.PgBinDir = bin; RavalConfig.Save(config); }

            // an upgrade (the newest migration not applied yet) whose setup fails before it migrates
            string newest;
            await using (var c = await PatientConnects.Open(database))
            {
                newest = await c.ExecuteScalarAsync<string>("select max(name) from core.migrations") ?? "";
                await c.ExecuteAsync("delete from core.migrations where name = @newest", new { newest });
            }
            Assert.Equal(1, await Cli.Run("setup", ["--dev", "--data-dir", dataDir, "--admin-user", su.Username!, "--admin-password", "not-the-password"]));

            // the server of this version does not start with the migration pending, nor applies it; nor does `raval migrate`
            var app = Host();
            try
            {
                // the pool's first connections, made before the start (they migrate nothing): what refuses the start is
                // the mark, never a slow first connect
                await PatientConnects.Warm(app.Services.GetRequiredService<Db>(), 2);
                var refused = await Assert.ThrowsAnyAsync<Exception>(() => app.StartAsync());
                Assert.Contains("`raval setup` has not finished the upgrade of this installation", refused.Message);
            }
            finally { await app.DisposeAsync(); }
            Assert.Equal(0, await Applied(newest));
            Assert.Equal(2, await Program.Main(["migrate", "--data-dir", dataDir]));
            Assert.Equal(0, await Applied(newest));
            Assert.True(File.Exists(mark));
            var error = File.ReadAllText(Path.Combine(dataDir, "logs", "setup-error.txt"));
            Assert.Contains("The database was not migrated by this setup", error);
            Assert.Contains(SetupPending.FileName, error);

            // `raval setup` takes its safety backup, migrates and takes the mark away: the server starts
            Assert.Equal(0, await Cli.Run("setup", ["--dev", "--data-dir", dataDir, "--admin-user", su.Username!, "--admin-password", su.Password!]));
            Assert.False(File.Exists(mark));
            Assert.Equal(1, await Applied(newest));
            Assert.Single(Directory.GetDirectories(config.BackupsDir, "pre-upgrade-*"));
            app = Host();
            try
            {
                await app.StartPatiently();
                await app.StopAsync();
            }
            finally { await app.DisposeAsync(); }

            // a setup that fails with nothing to migrate (the version the database has) holds nothing back
            Assert.Equal(1, await Cli.Run("setup", ["--dev", "--data-dir", dataDir, "--admin-user", su.Username!, "--admin-password", "not-the-password"]));
            Assert.True(File.Exists(mark));
            Assert.Equal(0, await Program.Main(["migrate", "--data-dir", dataDir]));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = await PatientConnects.Open(Server);
            await c.ExecuteAsync($"drop database if exists \"{dbName}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }
}
