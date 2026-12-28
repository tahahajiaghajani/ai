using System.Diagnostics;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Security;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Packaging;

/// <summary>`raval setup --dev` end to end against the test PostgreSQL: role, database and extensions created as the
/// superuser, migrations and seed, first-run link; a second run changes nothing; status and (when this machine's
/// pg_dump fits the server) backup without the master key, its escrow (`raval key`) and restore on the same server
/// and on a fresh installation (new hardware).</summary>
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
        var newDataDir = Path.Combine(Path.GetTempPath(), "raval-setup-new-" + id);
        var escrowFile = Path.Combine(Path.GetTempPath(), $"raval-key-{id}.json");
        var passphraseFile = Path.Combine(Path.GetTempPath(), $"raval-key-{id}.pass");
        var wrongPassphraseFile = Path.Combine(Path.GetTempPath(), $"raval-key-{id}.wrong");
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

            await using (var c = await PatientConnects.Open(new NpgsqlConnectionStringBuilder(Server) { Database = dbName }.ConnectionString))
            {
                Assert.True(await c.ExecuteScalarAsync<long>("select count(*) from core.migrations") >= 4);
                Assert.Equal(role, await c.ExecuteScalarAsync<string>("select pg_get_userbyid(datdba) from pg_database where datname = current_database()"));
                var extensions = (await c.QueryAsync<string>("select extname from pg_extension")).ToList();
                Assert.Contains("vector", extensions);
                Assert.Contains("citext", extensions);
                Assert.Equal(0, await c.ExecuteScalarAsync<long>(
                    "select count(*) from pg_tables where schemaname in ('core','iam','forms','bpm','docs','ai','rpt') and tableowner <> @role", new { role }));
                await PublicIsTheSuperusers(c, role);
            }

            // hosts on this machine the settings name (a relay, a model server) that raval.json does not open: told by the
            // upgrade with the entries that would open them, never written into raval.json
            await using (var c = await PatientConnects.Open(new NpgsqlConnectionStringBuilder(Server) { Database = dbName }.ConnectionString))
                await c.ExecuteAsync("""
                    insert into core.settings (key, value) values ('notifications', '{"emailEnabled": true, "smtpHost": "127.0.0.1", "smtpPort": 25}')
                    on conflict (key) do update set value = excluded.value;
                    insert into ai.providers (id, name, kind, base_url, enabled) values (gen_random_uuid(), 'Ollama', 'openai', 'http://[::1]:11434/v1', true);
                    """);

            // a second run is an upgrade in place: same secrets, same ports, same first-run token
            var before = File.ReadAllText(config.ConfigFile);
            Assert.Equal(0, await Cli.Run("setup", ["--dev", "--data-dir", dataDir]));
            var upgradeLog = File.ReadAllText(Path.Combine(dataDir, "logs", "setup.log"));
            Assert.Contains("email (SMTP) at 127.0.0.1:25 is this server", upgradeLog);
            Assert.Contains("add \"127.0.0.1:25\" to \"outbound\"", upgradeLog);
            Assert.Contains("AI server \"Ollama\" at [::1]:11434", upgradeLog);
            Assert.Contains("add \"[::1]:11434\"", upgradeLog);
            var again = RavalConfig.Load(dataDir);
            Assert.Equal(config.Security.MasterKey, again.Security.MasterKey);
            Assert.Equal(config.Db.Password, again.Db.Password);
            Assert.Equal(config.Server.HttpPort, again.Server.HttpPort);
            Assert.Equal(config.Security.SetupToken, again.Security.SetupToken);
            Assert.Equal(JsonNode.Parse(before)!.ToJsonString(), JsonNode.Parse(File.ReadAllText(config.ConfigFile))!.ToJsonString());
            await using (var c = await PatientConnects.Open(new NpgsqlConnectionStringBuilder(Server) { Database = dbName }.ConnectionString))
                await PublicIsTheSuperusers(c, role);

            // status: the database answers, the server is not running here
            Assert.Equal(1, await Cli.Run("status", ["--data-dir", dataDir, "--json"]));

            // the programs of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job), else those on the PATH
            string[] pgBin = TestDb.PgBin is { } bin ? ["--pg-bin", bin] : [];
            var fits = await PgDumpFitsServer();
            Assert.True(fits || TestDb.PgBinGiven is null, $"pg_dump of RAVAL_TEST_PG_BIN ({TestDb.PgBinGiven}) does not answer or is older than the test server");
            if (fits)
            {
                var database = new NpgsqlConnectionStringBuilder(Server) { Database = dbName }.ConnectionString;
                async Task<long> Count(string sql)
                {
                    await using var c = await PatientConnects.Open(database);
                    return await c.ExecuteScalarAsync<long>(sql);
                }
                // an attachment as the store keeps it (named by its content), and a file of the store's folder that is none
                var attachment = "attachment"u8.ToArray();
                var sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(attachment)).ToLowerInvariant();
                var blob = Path.Combine("blobs", sha[..2], sha[2..4], sha);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dataDir, blob))!);
                File.WriteAllBytes(Path.Combine(dataDir, blob), attachment);
                Directory.CreateDirectory(Path.Combine(dataDir, "blobs", "ab"));
                File.WriteAllText(Path.Combine(dataDir, "blobs", "ab", "abc"), "not an attachment");
                // a secret stored in the database, encrypted with this installation's master key (as a mail password is)
                await using (var c = await PatientConnects.Open(database))
                    await c.ExecuteAsync("insert into core.settings (key, value) values ('test_secret', jsonb_build_object('password', @secret::text))",
                        new { secret = new SecretProtector(config).Protect("smtp-s3cret") });
                Assert.Equal(0, await Cli.Run("backup", ["--data-dir", dataDir, .. pgBin]));
                var backup = Directory.GetDirectories(Path.Combine(dataDir, "backups"), "raval-backup-*").Single();
                Assert.True(File.Exists(Path.Combine(backup, "raval.dump")));
                Assert.True(File.Exists(Path.Combine(backup, blob)));
                Assert.True(File.Exists(Path.Combine(backup, "blobs", "ab", "abc")));
                // the backup holds none of raval.json's secrets (the master key's escrow is kept apart), and names the key
                var copy = RavalConfig.Load(backup);
                Assert.Null(copy.Security.MasterKey);
                Assert.Null(copy.Db.Password);
                Assert.Null(copy.Db.AdminPassword);
                Assert.Equal(dbName, copy.Db.Database);
                foreach (var file in Directory.GetFiles(backup, "*", SearchOption.AllDirectories).Where(f => !f.EndsWith(".dump", StringComparison.Ordinal)))
                {
                    Assert.DoesNotContain(config.Security.MasterKey!, File.ReadAllText(file));
                    Assert.DoesNotContain(config.Db.Password!, File.ReadAllText(file));
                }
                var keyId = MasterKeyEscrow.KeyIdOf(config.Security.MasterKey)!;
                Assert.Equal(keyId, JsonNode.Parse(File.ReadAllText(Path.Combine(backup, "manifest.json")))!["keyId"]!.GetValue<string>());

                // the escrow, taken on the command line and recorded in the database
                File.WriteAllText(passphraseFile, "a long passphrase 1403\n");
                File.WriteAllText(wrongPassphraseFile, "a long passphrase 1404\n");
                Assert.Equal(0, await Cli.Run("key", ["export", "--out", escrowFile, "--passphrase-file", passphraseFile, "--note", "vault 2", "--data-dir", dataDir]));
                Assert.Equal(config.Security.MasterKey, MasterKeyEscrow.Open(File.ReadAllText(escrowFile), "a long passphrase 1403").MasterKey);
                Assert.Equal(1, await Count($"select count(*) from core.key_escrows where key_id = '{keyId}' and source = 'cli' and note = 'vault 2'"));
                Assert.Equal(1, await Count($"select count(*) from core.audit_log where action = 'system.key_exported' and object_id = '{keyId}'"));
                Assert.NotEqual(0, await Cli.Run("key", ["export", "--out", escrowFile, "--passphrase-file", passphraseFile, "--data-dir", dataDir])); // never overwritten
                Assert.Equal(0, await Cli.Run("key", ["verify", escrowFile, "--passphrase-file", passphraseFile, "--data-dir", dataDir]));
                Assert.Equal(1, await Count($"select count(*) from core.key_escrows where key_id = '{keyId}' and verified_at is not null"));
                Assert.Equal(1, await Cli.Run("key", ["verify", escrowFile, "--passphrase-file", wrongPassphraseFile, "--data-dir", dataDir]));

                // the same server: its own key, no key file needed
                await using (var c = await PatientConnects.Open(database))
                    await c.ExecuteAsync("insert into core.settings (key, value) values ('after_backup', '{}'::jsonb)");
                File.Delete(Path.Combine(dataDir, blob));
                File.Delete(Path.Combine(dataDir, "blobs", "ab", "abc"));
                Assert.Equal(0, await Cli.Run("restore", [backup, "--yes", "--data-dir", dataDir, .. pgBin]));
                NpgsqlConnection.ClearAllPools();
                Assert.Equal(0, await Count("select count(*) from core.settings where key = 'after_backup'"));
                await using (var c = await PatientConnects.Open(database))
                {
                    Assert.Equal(role, await c.ExecuteScalarAsync<string>("select tableowner from pg_tables where schemaname = 'core' and tablename = 'jobs'"));
                    // restored as the application's account into a database of its own, public as setup leaves it, the
                    // database before kept beside it
                    await PublicIsTheSuperusers(c, role);
                    Assert.Equal(1, await c.ExecuteScalarAsync<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = dbName + "__before_restore_" }));
                    Assert.Equal(1, await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = 'system.restored' and actor_name = 'raval restore'"));
                }
                Assert.True(File.Exists(Path.Combine(dataDir, blob)));
                // a restore takes only the files named by their content (StagedRestore.CopyBlobs)
                Assert.False(File.Exists(Path.Combine(dataDir, "blobs", "ab", "abc")));
                Assert.Equal(config.Security.MasterKey, RavalConfig.Load(dataDir).Security.MasterKey);
                Assert.Contains($"stored secrets open with the master key {keyId}", File.ReadAllText(Path.Combine(dataDir, "logs", "restore.log")));

                // new hardware: a fresh installation has a master key of its own and restores the backup only with the escrow
                string[] newArgs = [.. args];
                newArgs[Array.IndexOf(newArgs, dataDir)] = newDataDir;
                Assert.Equal(0, await Cli.Run("setup", newArgs));
                var fresh = RavalConfig.Load(newDataDir);
                Assert.NotEqual(config.Security.MasterKey, fresh.Security.MasterKey);
                await using (var c = await PatientConnects.Open(database))
                    await c.ExecuteAsync("insert into core.settings (key, value) values ('before_restore', '{}'::jsonb)");
                Assert.Equal(2, await Cli.Run("restore", [backup, "--yes", "--data-dir", newDataDir, .. pgBin]));
                Assert.Equal(1, await Count("select count(*) from core.settings where key = 'before_restore'")); // refused before anything was replaced
                Assert.Equal(2, await Cli.Run("restore", [backup, "--yes", "--key-file", escrowFile, "--passphrase-file", wrongPassphraseFile, "--data-dir", newDataDir, .. pgBin]));
                Assert.Equal(1, await Count("select count(*) from core.settings where key = 'before_restore'"));

                // --keep-key restores anyway; the stored secrets then stay unreadable, and the restore says so
                Assert.Equal(0, await Cli.Run("restore", [backup, "--yes", "--keep-key", "--data-dir", newDataDir, .. pgBin]));
                NpgsqlConnection.ClearAllPools();
                Assert.Equal(fresh.Security.MasterKey, RavalConfig.Load(newDataDir).Security.MasterKey);
                Assert.Contains("stored secrets do not open with the master key", File.ReadAllText(Path.Combine(newDataDir, "logs", "restore.log")));

                Assert.Equal(0, await Cli.Run("restore", [backup, "--yes", "--key-file", escrowFile, "--passphrase-file", passphraseFile, "--data-dir", newDataDir, .. pgBin]));
                NpgsqlConnection.ClearAllPools();
                var adopted = RavalConfig.Load(newDataDir);
                Assert.Equal(config.Security.MasterKey, adopted.Security.MasterKey);
                Assert.True(File.Exists(Path.Combine(newDataDir, "raval.json.before-restore")));
                Assert.Equal(su.Password, ConfigMerge.Reveal(adopted, adopted.Db.AdminPassword)); // re-encrypted with the adopted key
                await using (var c = await PatientConnects.Open(database))
                    Assert.Equal("smtp-s3cret", new SecretProtector(adopted).Unprotect(
                        (await c.ExecuteScalarAsync<string>("select value->>'password' from core.settings where key = 'test_secret'"))!));
                Assert.Equal(0, await Count("select count(*) from core.settings where key = 'before_restore'"));
                // the escrow the restore opened is recorded as tested (the restored database knew nothing of it)
                Assert.Equal(1, await Count($"select count(*) from core.key_escrows where key_id = '{keyId}' and verified_at is not null"));
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = await PatientConnects.Open(Server);
            // the restores keep the database they replaced beside it (<db>__before_restore_<time>)
            foreach (var name in await c.QueryAsync<string>("select datname from pg_database where datname = @n or starts_with(datname, @p)", new { n = dbName, p = dbName + "__" }))
                await c.ExecuteAsync($"drop database if exists \"{name}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            foreach (var dir in new[] { dataDir, newDataDir })
                try { Directory.Delete(dir, true); } catch { }
            foreach (var file in new[] { escrowFile, passphraseFile, wrongPassphraseFile })
                try { File.Delete(file); } catch { }
        }
    }

    /// <summary>As setup leaves the application's database when it has the superuser (and a restore leaves it): schema public,
    /// where the extensions are, is the superuser's, and the application's account creates nothing in it.</summary>
    private static async Task PublicIsTheSuperusers(NpgsqlConnection c, string role)
    {
        Assert.Equal(new NpgsqlConnectionStringBuilder(Server).Username,
            await c.ExecuteScalarAsync<string>("select pg_get_userbyid(nspowner) from pg_namespace where nspname = 'public'"));
        Assert.False(await c.ExecuteScalarAsync<bool>("select has_schema_privilege(@role::name, 'public', 'CREATE')", new { role }));
        Assert.False(await c.ExecuteScalarAsync<bool>("select has_schema_privilege('public', 'public', 'CREATE')"));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("""
            select count(*) from pg_extension e join pg_namespace n on n.oid = e.extnamespace where e.extname <> 'plpgsql' and n.nspname <> 'public'
            """));
    }

    /// <summary>pg_dump refuses servers of a newer major version: the backup part needs a client at least as new. A pg_dump
    /// that does not run or say its version does not fit; the server's version is asked patiently, and a server that does
    /// not answer fails the test rather than leaving its backup part out.</summary>
    private static async Task<bool> PgDumpFitsServer()
    {
        int client;
        try
        {
            var pgDump = TestDb.PgBin is { } bin ? PgServer.Exe(bin, "pg_dump") : "pg_dump";
            var psi = new ProcessStartInfo(pgDump, "--version") { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            var output = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            client = int.Parse(System.Text.RegularExpressions.Regex.Match(output, @"\) (\d+)").Groups[1].Value);
        }
        catch { return false; }
        await using var c = await PatientConnects.Open(Server);
        var server = await c.ExecuteScalarAsync<int>("select current_setting('server_version_num')::int / 10000");
        return client >= server;
    }
}
