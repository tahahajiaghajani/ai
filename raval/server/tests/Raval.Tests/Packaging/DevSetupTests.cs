using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Packaging;

/// <summary>`raval setup --dev` end to end against the test PostgreSQL: role, database and extensions created as the
/// superuser, migrations and seed, first-run link; a second run changes nothing; status and (when this machine's
/// pg_dump fits the server) backup and restore.</summary>
public class DevSetupTests
{
    private static readonly string Server = TestDb.ServerConnection;

    [DbFact]
    public async Task Setup_twice_then_status_backup_restore()
    {
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_setup_" + id;
        var role = "raval_t_app_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-setup-" + id);
        var su = new NpgsqlConnectionStringBuilder(Server);
        try
        {
            string[] args =
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ];
            Assert.Equal(0, await Cli.Run("setup", args));
            var config = RavalConfig.Load(dataDir);
            Assert.Equal(dbName, config.Db.Database);
            Assert.Equal(role, config.Db.Username);
            Assert.Equal(32, config.Db.Password!.Length);
            Assert.Equal(0, config.Server.HttpsPort); // development: HTTP only unless asked
            Assert.InRange(config.Server.HttpPort, 5080, 5099);
            var url = File.ReadAllText(Path.Combine(dataDir, "setup-url.txt")).Trim();
            Assert.StartsWith($"http://raval.test.local:{config.Server.HttpPort}/?token=", url);
            Assert.EndsWith(config.Security.SetupToken!, url);
            Assert.True(File.Exists(Path.Combine(dataDir, ".raval-data")));
            Assert.Contains("[STEP] ==> seed data", File.ReadAllText(Path.Combine(dataDir, "logs", "setup.log")));
            Assert.DoesNotContain(config.Db.Password, File.ReadAllText(Path.Combine(dataDir, "logs", "setup.log")));

            await using (var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server) { Database = dbName }.ConnectionString))
            {
                await c.OpenAsync();
                Assert.True(await c.ExecuteScalarAsync<long>("select count(*) from core.migrations") >= 4);
                Assert.Equal(role, await c.ExecuteScalarAsync<string>("select pg_get_userbyid(datdba) from pg_database where datname = current_database()"));
                var extensions = (await c.QueryAsync<string>("select extname from pg_extension")).ToList();
                Assert.Contains("vector", extensions);
                Assert.Contains("citext", extensions);
                Assert.Equal(0, await c.ExecuteScalarAsync<long>(
                    "select count(*) from pg_tables where schemaname in ('core','iam','forms','bpm','docs','ai','rpt') and tableowner <> @role", new { role }));
            }

            // a second run is an upgrade in place: same secrets, same ports, same first-run token
            var before = File.ReadAllText(config.ConfigFile);
            Assert.Equal(0, await Cli.Run("setup", ["--dev", "--data-dir", dataDir]));
            var again = RavalConfig.Load(dataDir);
            Assert.Equal(config.Security.MasterKey, again.Security.MasterKey);
            Assert.Equal(config.Db.Password, again.Db.Password);
            Assert.Equal(config.Server.HttpPort, again.Server.HttpPort);
            Assert.Equal(config.Security.SetupToken, again.Security.SetupToken);
            Assert.Equal(JsonNode.Parse(before)!.ToJsonString(), JsonNode.Parse(File.ReadAllText(config.ConfigFile))!.ToJsonString());

            // status: the database answers, the server is not running here
            Assert.Equal(1, await Cli.Run("status", ["--data-dir", dataDir, "--json"]));

            // the programs of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job), else those on the PATH
            string[] pgBin = TestDb.PgBin is { } bin ? ["--pg-bin", bin] : [];
            var fits = await PgDumpFitsServer();
            Assert.True(fits || TestDb.PgBinGiven is null, $"pg_dump of RAVAL_TEST_PG_BIN ({TestDb.PgBinGiven}) does not answer or is older than the test server");
            if (fits)
            {
                Directory.CreateDirectory(Path.Combine(dataDir, "blobs", "ab"));
                File.WriteAllText(Path.Combine(dataDir, "blobs", "ab", "abc"), "attachment");
                Assert.Equal(0, await Cli.Run("backup", ["--data-dir", dataDir, .. pgBin]));
                var backup = Directory.GetDirectories(Path.Combine(dataDir, "backups"), "raval-backup-*").Single();
                Assert.True(File.Exists(Path.Combine(backup, "raval.dump")));
                Assert.True(File.Exists(Path.Combine(backup, "blobs", "ab", "abc")));
                Assert.Equal(config.Security.MasterKey, RavalConfig.Load(backup).Security.MasterKey);

                await using (var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server) { Database = dbName }.ConnectionString))
                    await c.ExecuteAsync("insert into core.settings (key, value) values ('after_backup', '{}'::jsonb)");
                File.Delete(Path.Combine(dataDir, "blobs", "ab", "abc"));
                Assert.Equal(0, await Cli.Run("restore", [backup, "--yes", "--data-dir", dataDir, .. pgBin]));
                NpgsqlConnection.ClearAllPools();
                await using (var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(Server) { Database = dbName }.ConnectionString))
                {
                    Assert.Equal(0, await c.ExecuteScalarAsync<long>("select count(*) from core.settings where key = 'after_backup'"));
                    Assert.Equal(role, await c.ExecuteScalarAsync<string>("select tableowner from pg_tables where schemaname = 'core' and tablename = 'jobs'"));
                }
                Assert.True(File.Exists(Path.Combine(dataDir, "blobs", "ab", "abc")));
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = new NpgsqlConnection(Server);
            await c.OpenAsync();
            await c.ExecuteAsync($"drop database if exists {dbName} with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    /// <summary>pg_dump refuses servers of a newer major version: the backup part needs a client at least as new.</summary>
    private static async Task<bool> PgDumpFitsServer()
    {
        try
        {
            var pgDump = TestDb.PgBin is { } bin ? PgServer.Exe(bin, "pg_dump") : "pg_dump";
            var psi = new ProcessStartInfo(pgDump, "--version") { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            var client = int.Parse(System.Text.RegularExpressions.Regex.Match(output, @"\) (\d+)").Groups[1].Value);
            await using var c = new NpgsqlConnection(Server);
            await c.OpenAsync();
            var server = await c.ExecuteScalarAsync<int>("select current_setting('server_version_num')::int / 10000");
            return client >= server;
        }
        catch { return false; }
    }
}
