using System.Diagnostics;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Security;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Packaging;

/// <summary>
/// One-file packages on an installation as the installer leaves it — the application's own account, which owns the
/// database, and the superuser in raval.json: <c>raval export</c>, the restore the server applies at its start
/// (pg_restore as the application's account, the live database lent to the superuser meanwhile, the account's password
/// guarded) and <c>raval restore FILE.ravbak</c>, which restores the same way (docs/spec/DEMO.md §2).
/// </summary>
public class PackageCliTests
{
    private static readonly string Server = TestDb.ServerConnection;

    [DbFact]
    public async Task Export_then_restore_at_the_start_and_on_the_command_line_with_the_installers_accounts()
    {
        if (!await PgDumpFitsServer()) return; // DevSetupTests tells when the programs given do not fit the server
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_pkg_" + id;
        var role = "raval_t_pkgapp_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-pkg-cli-" + id);
        var file = Path.Combine(Path.GetTempPath(), $"raval-pkg-cli-{id}.ravbak");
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
        try
        {
            Assert.Equal(0, await Cli.Run("setup",
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ]));
            var options = RavalConfig.Load(dataDir);
            options.Db.PgBinDir = TestDb.PgBin;
            var appPassword = options.Db.Password!;
            var keyId = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
            var person = Guid.NewGuid();
            // an attachment as the store keeps it: named by its SHA-256, under two folders of its first letters
            var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("attachment"u8));
            var blob = Path.Combine(options.BlobsDir, sha[..2], sha[2..4], sha);
            await Exec("""
                insert into iam.users (id, username, display_name, password_hash, is_system_admin, status) values (@person, 'pkg_cli', 'pkg_cli', 'x', true, 'active');
                insert into core.settings (key, value) values ('before_export', '{}'::jsonb);
                insert into core.blobs (id, sha256, size, content_type, file_name, storage_path, scan_status, created_by)
                values (gen_random_uuid(), @sha, 10, 'text/plain', 'a.txt', @path, 'clean', @person);
                """, new { person, sha, path = $"{sha[..2]}/{sha[2..4]}/{sha}" });
            Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
            File.WriteAllText(blob, "attachment");

            // raval export: the whole server in one file, never over another
            Assert.Equal(0, await Cli.Run("export", ["--out", file, "--data-dir", dataDir, .. pgBin]));
            var manifest = BackupPackage.Inspect(file);
            Assert.Equal("export", manifest.Kind);
            Assert.Equal(dbName, manifest.Database);
            Assert.Equal(keyId, manifest.KeyId);
            Assert.Equal(1, manifest.Blobs.Count);
            Assert.NotEqual(0, await Cli.Run("export", ["--out", file, "--data-dir", dataDir, .. pgBin]));
            Assert.Equal(1, await Scalar<long>("select count(*) from core.audit_log where action = 'backup.exported' and actor_name = 'raval export'"));

            await Exec("insert into core.settings (key, value) values ('after_export', '{}'::jsonb)");
            File.Delete(blob);

            // the restore the server applies at its start, with the installer's two accounts
            var outcome = await Stage(options, file, person, keyId);
            Assert.True(outcome["ok"]!.GetValue<bool>(), outcome.ToJsonString());
            NpgsqlConnection.ClearAllPools();
            Assert.Equal(1, await Scalar<long>("select count(*) from core.settings where key = 'before_export'"));
            Assert.Equal(0, await Scalar<long>("select count(*) from core.settings where key = 'after_export'"));
            Assert.True(File.Exists(blob));
            // pg_restore ran as the application's account: what it made is that account's, and so are both databases
            Assert.Equal(0, await Scalar<long>(
                "select count(*) from pg_class c join pg_namespace n on n.oid = c.relnamespace where n.nspname in ('core', 'iam', 'forms', 'bpm', 'docs', 'ai', 'rpt') and pg_get_userbyid(c.relowner) <> @role",
                new { role }));
            Assert.Equal(role, await Scalar<string>("select pg_get_userbyid(datdba) from pg_database where datname = current_database()"));
            var before = await Scalar<string>("select datname from pg_database where starts_with(datname, @p)", new { p = dbName + "__before_restore_" });
            Assert.Equal(role, await Scalar<string>("select pg_get_userbyid(datdba) from pg_database where datname = @before", new { before }));
            Assert.Equal(1, await Scalar<long>("select count(*) from core.audit_log where action = 'system.restored' and actor_id = @person", new { person }));
            await using (var c = new NpgsqlConnection(PgServer.ConnectionString(su.Host!, su.Port, dbName, role, appPassword, 15)))
                await c.OpenAsync(); // the account's password is the one raval.json holds

            // a package whose restore would give the application's account a password of its own (a check that runs while
            // its rows are copied) is refused, and the password is put back
            await Exec($"""
                set role "{role}";
                create function core.t_take(v integer) returns boolean language plpgsql as $$
                begin
                  if right(current_database(), 9) = '__restore' then
                    execute format('alter role %I password %L', current_user, 'taken-over-1403');
                  end if;
                  return true;
                end $$;
                create table core.t_taken (v integer check (core.t_take(v)));
                insert into core.t_taken values (1);
                reset role;
                """);
            var hostile = file + ".hostile.ravbak";
            await BackupPackage.Write(options, dbName, options.BlobsDir, hostile, "export", CancellationToken.None);
            try
            {
                var refused = await Stage(options, hostile, person, keyId);
                Assert.False(refused["ok"]!.GetValue<bool>(), refused.ToJsonString());
                Assert.True(refused["error"]!.GetValue<string>().Contains("حساب برنامه"), refused["error"]!.GetValue<string>());
                await using (var c = new NpgsqlConnection(PgServer.ConnectionString(su.Host!, su.Port, dbName, role, appPassword, 15)))
                    await c.OpenAsync();
                Assert.Equal(1, await Scalar<long>("select count(*) from core.t_taken"));
                Assert.Equal(0, await Scalar<long>("select count(*) from pg_database where datname = @d", new { d = dbName + "__restore" }));
                Assert.Equal(role, await Scalar<string>("select pg_get_userbyid(datdba) from pg_database where datname = current_database()"));
            }
            finally { File.Delete(hostile); }
            await Exec("drop table core.t_taken; drop function core.t_take(integer);");

            // raval restore takes a package as the server's start does: a package with what Raval never makes (an event
            // trigger, which pg_restore as the superuser would make) is refused and the database in use kept
            var incoming = StagedRestore.IncomingFolder(options);
            var done = StagedRestore.DoneFolder(options);
            int Files(string folder) => Directory.Exists(folder) ? Directory.EnumerateFiles(folder).Count() : 0;
            var (incomingBefore, doneBefore) = (Files(incoming), Files(done));
            await Exec("""
                create function core.t_ddl() returns event_trigger language plpgsql as $$ begin end $$;
                create event trigger t_grab on ddl_command_start execute function core.t_ddl();
                """);
            var trigger = file + ".trigger.ravbak";
            await BackupPackage.Write(options, dbName, options.BlobsDir, trigger, "export", CancellationToken.None);
            await Exec("drop event trigger t_grab; drop function core.t_ddl();");
            await Exec("insert into core.settings (key, value) values ('after_staged', '{}'::jsonb)");
            try
            {
                Assert.Equal(1, await Cli.Run("restore", [trigger, "--yes", "--data-dir", dataDir, .. pgBin]));
                NpgsqlConnection.ClearAllPools();
                Assert.Equal(1, await Scalar<long>("select count(*) from core.settings where key = 'after_staged'"));
                Assert.Equal(0, await Scalar<long>("select count(*) from pg_event_trigger"));
                Assert.Equal(0, await Scalar<long>("select count(*) from pg_database where datname = @d", new { d = dbName + "__restore" }));
                Assert.Contains("تریگر رویداد", StagedRestore.Last(options)!["error"]!.GetValue<string>());
                Assert.False(StagedRestore.HasPending(options));
                Assert.Equal((incomingBefore, doneBefore), (Files(incoming), Files(done)));
            }
            finally { File.Delete(trigger); }

            // a package of a newer PostgreSQL than this server's is refused before the service is stopped
            var newerPg = file + ".pg99.ravbak";
            await Raval.Tests.Admin.PackageRestoreTests.WithManifest(file, newerPg, m => m["pgVersion"] = "99.1");
            try
            {
                Assert.Equal(2, await Cli.Run("restore", [newerPg, "--yes", "--data-dir", dataDir, .. pgBin]));
                NpgsqlConnection.ClearAllPools();
                Assert.Equal(1, await Scalar<long>("select count(*) from core.settings where key = 'after_staged'"));
                Assert.False(StagedRestore.HasPending(options));
                Assert.Equal((incomingBefore, doneBefore), (Files(incoming), Files(done)));
            }
            finally { File.Delete(newerPg); }

            // a package written while an export and a backup ran and people were signed in: none of it goes on here
            var (exportJob, queuedExport, backupJob, backupRow) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            await Exec("""
                insert into iam.sessions (id, user_id, expires_at) values ('pkg-cli-session', @person, now() + interval '1 day');
                insert into core.jobs (id, lane, kind, status, locked_by, locked_until, started_at) values
                  (@exportJob, 'system', 'admin.export', 'running', 'elsewhere:1', now() + interval '5 minutes', now()),
                  (@queuedExport, 'system', 'admin.export', 'queued', null, null, null),
                  (@backupJob, 'system', 'admin.backup', 'running', 'elsewhere:1', now() + interval '5 minutes', now());
                insert into core.backups (id, kind, status) values (@backupRow, 'manual', 'running');
                """, new { person, exportJob, queuedExport, backupJob, backupRow });
            var during = file + ".during.ravbak";
            await BackupPackage.Write(options, dbName, options.BlobsDir, during, "export", CancellationToken.None);
            await Exec("insert into core.settings (key, value) values ('after_during', '{}'::jsonb)");
            try
            {
                Assert.Equal(0, await Cli.Run("restore", [during, "--yes", "--data-dir", dataDir, .. pgBin]));
                NpgsqlConnection.ClearAllPools();
                Assert.Equal(0, await Scalar<long>("select count(*) from core.settings where key = 'after_during'"));
                Assert.Equal(1, await Scalar<long>("select count(*) from core.settings where key = 'after_staged'"));
                Assert.Equal(1, await Scalar<long>("select count(*) from core.settings where key = 'before_export'"));
                Assert.Equal(0, await Scalar<long>("select count(*) from iam.sessions"));
                Assert.Equal(3, await Scalar<long>("select count(*) from core.jobs where id = any(@ids) and status = 'cancelled'",
                    new { ids = new[] { exportJob, queuedExport, backupJob } }));
                Assert.Equal("failed", await Scalar<string>("select status from core.backups where id = @backupRow", new { backupRow }));
                // pg_restore ran as the application's account; the database before is kept beside it, the copy of the package not
                Assert.Equal(role, await Scalar<string>("select tableowner from pg_tables where schemaname = 'core' and tablename = 'jobs'"));
                Assert.Equal(1, await Scalar<long>("select count(*) from pg_database where starts_with(datname, @p)", new { p = dbName + "__before_restore_" }));
                Assert.Equal(1, await Scalar<long>("select count(*) from core.audit_log where action = 'system.restored' and actor_name = 'raval restore' and actor_id is null"));
                Assert.Equal((incomingBefore, doneBefore), (Files(incoming), Files(done)));
                Assert.False(StagedRestore.HasPending(options));
            }
            finally { File.Delete(during); }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = new NpgsqlConnection(Server);
            await c.OpenAsync();
            foreach (var name in await c.QueryAsync<string>("select datname from pg_database where datname = @dbName or starts_with(datname, @p)", new { dbName, p = dbName + "__" }))
                await c.ExecuteAsync($"drop database if exists \"{name}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
            try { File.Delete(file); } catch { }
        }
    }

    /// <summary>
    /// `raval export` and `raval backup` write nothing that would leave under 2 GB free on their folder's disk, as the
    /// Operations page's «خروجی کامل» and backups do: before, the command line had no such rule, and an export into the
    /// data folder (its default) while the server ran could fill the disk of the attachments and the database. Here the
    /// newest dump measured is as large as the disk's free room. --force writes them anyway, and the dumps they write are
    /// what the next backup or export counts — the nightly one and the Operations page's too: one forced run corrects an
    /// estimate that refused them.
    /// </summary>
    [DbFact]
    public async Task Export_and_backup_on_the_command_line_write_nothing_that_would_fill_their_disk()
    {
        if (!await PgDumpFitsServer()) return; // DevSetupTests tells when the programs given do not fit the server
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_room_" + id;
        var role = "raval_t_roomapp_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-room-cli-" + id);
        var su = new NpgsqlConnectionStringBuilder(Server);
        string[] pgBin = TestDb.PgBin is { } bin ? ["--pg-bin", bin] : [];
        var database = new NpgsqlConnectionStringBuilder(Server) { Database = dbName, Pooling = false }.ConnectionString;
        try
        {
            Assert.Equal(0, await Cli.Run("setup",
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ]));
            var outDir = Path.Combine(dataDir, "out");
            var package = Path.Combine(outDir, "whole.ravbak");
            await using (var c = new NpgsqlConnection(database))
                await c.ExecuteAsync("""
                    insert into core.dump_sizes (id, source, dump_bytes, table_bytes) values (gen_random_uuid(), 'scheduled', @free, @tables)
                    """, new { free = Raval.Core.Hosting.Volumes.Measure(dataDir).Free, tables = (await BackupService.Tables(c, CancellationToken.None)).Total });

            Assert.Equal(2, await Cli.Run("export", ["--out", package, "--data-dir", dataDir, .. pgBin]));
            Assert.False(File.Exists(package));
            Assert.Equal(2, await Cli.Run("backup", ["--out", outDir, "--label", "room", "--data-dir", dataDir, .. pgBin]));
            Assert.Empty(Directory.Exists(outDir) ? Directory.EnumerateFileSystemEntries(outDir) : []);

            Assert.Equal(0, await Cli.Run("export", ["--out", package, "--force", "--data-dir", dataDir, .. pgBin]));
            Assert.True(File.Exists(package));
            Assert.Equal(0, await Cli.Run("backup", ["--out", outDir, "--label", "room", "--force", "--data-dir", dataDir, .. pgBin]));
            var dump = Path.Combine(Assert.Single(Directory.GetDirectories(outDir, "raval-backup-room-*")), "raval.dump");
            Assert.True(File.Exists(dump));
            await using (var c = new NpgsqlConnection(database))
            {
                var measured = (await c.QueryAsync<(string Source, long Dump)>(
                    "select source, dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 2")).ToList();
                Assert.Equal([("raval backup", new FileInfo(dump).Length), ("raval export", BackupPackage.Inspect(package).Dump.Bytes)], measured);
                Assert.True(await BackupService.DumpEstimate(c, CancellationToken.None) < Raval.Core.Hosting.Volumes.Measure(dataDir).Free);
            }
            // the room is counted from them: no --force needed now
            Assert.Equal(0, await Cli.Run("export", ["--out", Path.Combine(outDir, "again.ravbak"), "--data-dir", dataDir, .. pgBin]));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var c = new NpgsqlConnection(Server);
            await c.OpenAsync();
            await c.ExecuteAsync($"drop database if exists \"{dbName}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    /// <summary>The package staged as the server's page stages it, then applied as the next start applies it.</summary>
    internal static async Task<System.Text.Json.Nodes.JsonObject> Stage(RavalOptions options, string package, Guid person, string? keyId)
    {
        Directory.CreateDirectory(StagedRestore.IncomingFolder(options));
        var id = Guid.NewGuid();
        var staged = Path.Combine(StagedRestore.IncomingFolder(options), $"{id:N}.ravbak");
        File.Copy(package, staged);
        var sha = await BackupPackage.Sha256(staged, CancellationToken.None);
        StagedRestore.Request(options, new RestoreRequest(id, staged, Path.GetFileName(package), sha, DateTime.UtcNow,
            new RestorePerson(person, "pkg_cli", "pkg_cli"), "same", keyId, keyId, "the same key"));
        return (await StagedRestore.ApplyPending(options))!;
    }

    /// <summary>pg_dump refuses servers of a newer major version.</summary>
    internal static async Task<bool> PgDumpFitsServer()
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
            return client >= await c.ExecuteScalarAsync<int>("select current_setting('server_version_num')::int / 10000");
        }
        catch { return false; }
    }
}
