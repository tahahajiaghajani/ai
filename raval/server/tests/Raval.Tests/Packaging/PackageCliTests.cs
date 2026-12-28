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
            await using var c = await PatientConnects.Open(database);
            return (await c.ExecuteScalarAsync<T>(sql, args))!;
        }
        async Task Exec(string sql, object? args = null)
        {
            await using var c = await PatientConnects.Open(database);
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
            // the account's password is the one raval.json holds (a wrong one fails at once; only a slow connect is tried again)
            await using (await PatientConnects.Open(PgServer.ConnectionString(su.Host!, su.Port, dbName, role, appPassword, 15))) { }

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
                await using (await PatientConnects.Open(PgServer.ConnectionString(su.Host!, su.Port, dbName, role, appPassword, 15))) { }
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
            await using var c = await PatientConnects.Open(Server);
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
    /// newest dump measured is as large as the disk's free room. --force passes over that estimate (the disk, here with
    /// room, still watched), and the dumps they write are what the next backup or export counts — the nightly one and the
    /// Operations page's too: one forced run corrects an estimate that refused them.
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
            await using (var c = await PatientConnects.Open(database))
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
            await using (var c = await PatientConnects.Open(database))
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
            await using var c = await PatientConnects.Open(Server);
            await c.ExecuteAsync($"drop database if exists \"{dbName}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    /// <summary>
    /// `raval backup --force` and `raval export --force` pass over the estimate of the room, never over the watch of the
    /// disk: before, a forced backup — the documented remedy for an estimate that refused the nightly one — wrote a whole
    /// dump and a copy of every attachment file into the backups folder with nothing measuring the disk, the disk the
    /// nightly backup had just been refused on, and a forced export wrote unwatched as well. They now stop, removing what
    /// they wrote, before the disk falls under 2 GB (the files a backup copies asked before each is begun); and
    /// `raval backup --force --no-blobs`, the dump alone, records its size where the room holds it. The disk of the
    /// folder written to is one the test makes: its free room is what is left once the runs' files are counted.
    /// </summary>
    [DbFact]
    public async Task A_forced_backup_or_export_on_the_command_line_stops_before_its_disk_falls_under_2_GB()
    {
        if (!await PgDumpFitsServer()) return; // DevSetupTests tells when the programs given do not fit the server
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_force_" + id;
        var role = "raval_t_forceapp_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-force-cli-" + id);
        var su = new NpgsqlConnectionStringBuilder(Server);
        string[] pgBin = TestDb.PgBin is { } bin ? ["--pg-bin", bin] : [];
        var database = new NpgsqlConnectionStringBuilder(Server) { Database = dbName, Pooling = false }.ConnectionString;
        var real = Backups.VolumeOf;
        try
        {
            Assert.Equal(0, await Cli.Run("setup",
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ]));
            // eight attachment files of 4 MB in the store
            var store = Path.Combine(RavalConfig.Load(dataDir).BlobsDir, "ab", "cd");
            Directory.CreateDirectory(store);
            var random = new Random(7);
            for (var i = 0; i < 8; i++)
            {
                var content = new byte[4 << 20];
                random.NextBytes(content);
                File.WriteAllBytes(Path.Combine(store, $"{i:x2}{Guid.NewGuid():N}"), content);
            }
            // the dump measured where the disk has room
            Assert.Equal(0, await Cli.Run("backup", ["--out", Path.Combine(dataDir, "measure"), "--no-blobs", "--data-dir", dataDir, .. pgBin]));
            async Task<long> Measured()
            {
                await using var c = await PatientConnects.Open(database);
                return await c.ExecuteScalarAsync<long>("select dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 1");
            }
            var dump = await Measured();

            var outDir = Path.Combine(dataDir, "out");
            Directory.CreateDirectory(outDir);
            long Bytes() => Directory.EnumerateFiles(outDir, "*", SearchOption.AllDirectories).Sum(f =>
            {
                try { return new FileInfo(f).Length; }
                catch (IOException) { return 0; }
            });
            long start = 0, lowest = long.MaxValue;
            var gate = new object();
            Backups.VolumeOf = folder =>
            {
                if (!Path.GetFullPath(folder).StartsWith(outDir, StringComparison.OrdinalIgnoreCase)) return real(folder);
                var free = Interlocked.Read(ref start) - Bytes();
                lock (gate) lowest = Math.Min(lowest, free);
                return (free, 100L << 30);
            };

            // room for the dump and half the attachments above the floor: the dump is written, half the files copied, and
            // the backup stopped before the next would take the disk under it — its folder taken away
            Interlocked.Exchange(ref start, BackupService.MinFreeLeft + dump + (17 << 20));
            Assert.Equal(1, await Cli.Run("backup", ["--out", outDir, "--force", "--data-dir", dataDir, .. pgBin]));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outDir));
            Assert.True(lowest >= BackupService.MinFreeLeft, $"the disk fell to {BackupService.MinFreeLeft - lowest} bytes under the floor");

            // room for half the dump: the package is stopped and removed
            Interlocked.Exchange(ref start, BackupService.MinFreeLeft + dump / 2);
            Assert.Equal(1, await Cli.Run("export", ["--out", Path.Combine(outDir, "whole.ravbak"), "--force", "--data-dir", dataDir, .. pgBin]));
            Assert.Empty(Directory.EnumerateFileSystemEntries(outDir));

            // the dump alone, where the room holds it: written, and what the next estimate counts
            Interlocked.Exchange(ref start, BackupService.MinFreeLeft + dump + (4 << 20));
            Assert.Equal(0, await Cli.Run("backup", ["--out", outDir, "--force", "--no-blobs", "--data-dir", dataDir, .. pgBin]));
            var written = Path.Combine(Assert.Single(Directory.GetDirectories(outDir, "raval-backup-*")), "raval.dump");
            Assert.Equal(new FileInfo(written).Length, await Measured());
        }
        finally
        {
            Backups.VolumeOf = real;
            NpgsqlConnection.ClearAllPools();
            await using var c = await PatientConnects.Open(Server);
            await c.ExecuteAsync($"drop database if exists \"{dbName}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    /// <summary>
    /// Two `raval backup` runs of the same second with the same --out and label (scheduled tasks of the same minute), and
    /// two `raval export` runs of the same --out, never take each other's work away nor write into it: before, a backup
    /// named its folder before the estimate of the room (minutes at a bank: it walks the attachment store), asked only
    /// whether it existed then and took it as its own afterwards — a run that failed later took the other's finished backup
    /// away with it, one that succeeded wrote into it and both printed the same folder — and an export asked whether its
    /// file existed before the estimate and took it away when it failed. A backup now names its folder once the estimate is
    /// done and claims it (a file made as new in it, the folder holding nothing else), an export claims its file the same
    /// way, and a folder or file that is another run's is left as it is: the run writes nothing, exit code 2. The other run
    /// here finishes while this one measures its disk (of this second or of one around it, whenever this one names its
    /// folder).
    /// </summary>
    [DbFact]
    public async Task Backups_and_exports_of_the_same_second_leave_each_others_work_as_it_is()
    {
        if (!await PgDumpFitsServer()) return; // DevSetupTests tells when the programs given do not fit the server
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_same_" + id;
        var role = "raval_t_sameapp_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-same-cli-" + id);
        var su = new NpgsqlConnectionStringBuilder(Server);
        string[] pgBin = TestDb.PgBin is { } bin ? ["--pg-bin", bin] : [];
        var real = Backups.VolumeOf;
        try
        {
            Assert.Equal(0, await Cli.Run("setup",
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ]));
            var outDir = Path.Combine(dataDir, "out");
            Directory.CreateDirectory(outDir);
            var package = Path.Combine(outDir, "whole.ravbak");
            var others = new HashSet<string>();
            var export = false;
            var measures = 0;
            long room = 0;
            Backups.VolumeOf = folder =>
            {
                if (!Path.GetFullPath(folder).StartsWith(outDir, StringComparison.OrdinalIgnoreCase)) return real(folder);
                // after the estimate: the room the test gives the run's writes
                if (Interlocked.Increment(ref measures) > 1) return (Interlocked.Read(ref room), 100L << 30);
                // the estimate: meanwhile the other run finishes its package, or its backup
                if (export) File.WriteAllText(package, "the other run's package");
                else
                    for (var s = -20; s <= 10; s++)
                    {
                        var other = Path.Combine(outDir, $"raval-backup-same-{Raval.Core.Persian.TehranClock.Format(DateTime.UtcNow.AddSeconds(s), "yyyyMMdd-HHmmss")}");
                        Directory.CreateDirectory(other);
                        File.WriteAllText(Path.Combine(other, "raval.dump"), "the other run's dump");
                        File.WriteAllText(Path.Combine(other, Backups.ManifestFile), "{}");
                        lock (others) others.Add(other);
                    }
                return (100L << 30, 200L << 30);
            };
            void Intact()
            {
                foreach (var other in others)
                {
                    Assert.True(Directory.Exists(other), $"the other run's backup {other} was taken away");
                    Assert.Equal("the other run's dump", File.ReadAllText(Path.Combine(other, "raval.dump")));
                    Assert.Equal([Backups.ManifestFile, "raval.dump"], Directory.EnumerateFileSystemEntries(other).Select(Path.GetFileName).Order());
                }
                // and nothing of this run's left beside them
                Assert.Equal(others.Order(), Directory.GetDirectories(outDir).Order());
            }

            // a run whose disk runs out once it writes: it failed, and took the other's backup away with its own folder
            (measures, room) = (0, BackupService.MinFreeLeft - 1);
            var code = await Cli.Run("backup", ["--out", outDir, "--label", "same", "--data-dir", dataDir, .. pgBin]);
            Intact();
            Assert.Equal(2, code);

            // a run with room: it succeeded, writing its backup into the other's folder
            (measures, room) = (0, 100L << 30);
            code = await Cli.Run("backup", ["--out", outDir, "--label", "same", "--data-dir", dataDir, .. pgBin]);
            Intact();
            Assert.Equal(2, code);

            // an export of the same --out whose disk runs out: it failed, and took the other's package away
            (export, measures, room) = (true, 0, BackupService.MinFreeLeft - 1);
            code = await Cli.Run("export", ["--out", package, "--data-dir", dataDir, .. pgBin]);
            Assert.True(File.Exists(package), "the other run's package was taken away");
            Assert.Equal("the other run's package", File.ReadAllText(package));
            Assert.False(File.Exists(package + ".partial"));
            Assert.Equal(2, code);

            // a backup with nobody else's work in its way is written as before, its folder whole
            (export, measures, room) = (false, 2, 100L << 30);
            Assert.Equal(0, await Cli.Run("backup", ["--out", outDir, "--label", "alone", "--no-blobs", "--data-dir", dataDir, .. pgBin]));
            var alone = Assert.Single(Directory.GetDirectories(outDir, "raval-backup-alone-*"));
            Assert.True(File.Exists(Path.Combine(alone, Backups.ManifestFile)));
            Assert.False(File.Exists(Path.Combine(alone, Backups.UnfinishedFile)));
        }
        finally
        {
            Backups.VolumeOf = real;
            NpgsqlConnection.ClearAllPools();
            await using var c = await PatientConnects.Open(Server);
            await c.ExecuteAsync($"drop database if exists \"{dbName}\" with (force)");
            await c.ExecuteAsync($"drop role if exists {role}");
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    /// <summary>Of runs that claim one folder at once (<see cref="Backups.Claim"/>) one gets it; a folder that holds a whole
    /// backup is nobody's, and a claim that does not get a folder leaves nothing in it.</summary>
    [Fact]
    public void Of_runs_that_claim_one_backup_folder_at_once_one_gets_it()
    {
        var root = Path.Combine(Path.GetTempPath(), "raval-claim-" + Guid.NewGuid().ToString("N")[..10]);
        try
        {
            for (var i = 0; i < 40; i++)
            {
                var folder = Path.Combine(root, $"raval-backup-{i}");
                var got = 0;
                Parallel.For(0, 4, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
                {
                    if (Backups.Claim(folder, "test")) Interlocked.Increment(ref got);
                });
                Assert.Equal(1, got);
                Assert.Equal([Backups.UnfinishedFile], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
                Assert.False(Backups.Claim(folder, "test"));
                // the run writes its backup and finishes it: a whole backup, which no later run claims nor changes
                File.WriteAllText(Path.Combine(folder, Backups.ManifestFile), "{}");
                Backups.Finished(folder);
                Assert.False(Backups.Claim(folder, "test"));
                Assert.Equal([Backups.ManifestFile], Directory.EnumerateFileSystemEntries(folder).Select(Path.GetFileName));
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// The safety backup `raval setup` takes before it migrates keeps the backups' room rule: before, it wrote a whole dump
    /// into the backups folder without a look at the room, nothing watching the disk, and left its folder behind when it
    /// failed. It is now refused before it is written when a measured size says it would leave under 2 GB on the folder's
    /// disk, stopped when the disk runs out while it is written, and takes its folder away either way (a development setup
    /// goes on without it, as before; an installation's stops before migrating anything); the dump it writes is recorded
    /// for the next backup's estimate once the migrations made the table. A database no dump was measured of (an upgrade
    /// from a version before the measures, its nightly backups off) is refused before it is written only on a disk under
    /// 2 GB already: the guess from its tables' data (a third of it) is two or three times the dump, and refused the upgrade
    /// — the installer's exit code 10, its services held — on a disk the dump fitted. The disk of the backups folder is one
    /// the test makes: its free room is what is left once the files written there are counted.
    /// </summary>
    [DbFact]
    public async Task The_safety_backup_before_an_upgrade_keeps_2_GB_free_and_leaves_nothing_when_it_fails()
    {
        if (!await PgDumpFitsServer()) return; // DevSetupTests tells when the programs given do not fit the server
        var id = Guid.NewGuid().ToString("N")[..10];
        var dbName = "raval_t_safety_" + id;
        var role = "raval_t_safetyapp_" + id;
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-safety-cli-" + id);
        var su = new NpgsqlConnectionStringBuilder(Server);
        var database = new NpgsqlConnectionStringBuilder(Server) { Database = dbName, Pooling = false }.ConnectionString;
        var real = Backups.VolumeOf;
        try
        {
            Assert.Equal(0, await Cli.Run("setup",
            [
                "--dev", "--data-dir", dataDir, "--db-host", su.Host!, "--db-port", su.Port.ToString(), "--db-name", dbName, "--db-user", role,
                "--admin-user", su.Username!, "--admin-password", su.Password!, "--host", "raval.test.local",
            ]));
            var config = RavalConfig.Load(dataDir);
            if (TestDb.PgBin is { } bin) { config.Db.PgBinDir = bin; RavalConfig.Save(config); }
            var folder = config.BackupsDir;
            Directory.CreateDirectory(folder);
            var setupLog = Path.Combine(dataDir, "logs", "setup.log");
            // an upgrade: the newest migration not applied yet (each is idempotent)
            async Task<string> Upgrade()
            {
                await using (var c = await PatientConnects.Open(database))
                    await c.ExecuteAsync("delete from core.migrations where name = (select max(name) from core.migrations)");
                var logged = File.Exists(setupLog) ? File.ReadAllText(setupLog).Length : 0;
                Assert.Equal(0, await Cli.Run("setup", ["--dev", "--data-dir", dataDir]));
                await using (var c = await PatientConnects.Open(database))
                    Assert.Equal(Raval.Core.Data.Migrator.Embedded().Count(), await c.ExecuteScalarAsync<long>("select count(*) from core.migrations"));
                return File.ReadAllText(setupLog)[logged..];
            }
            string[] Safety() => Directory.GetDirectories(folder, "pre-upgrade-*");
            long Bytes() => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f =>
            {
                try { return new FileInfo(f).Length; }
                catch (IOException) { return 0; }
            });
            long start = 0;
            Backups.VolumeOf = path => Path.GetFullPath(path).StartsWith(folder, StringComparison.OrdinalIgnoreCase)
                ? (Interlocked.Read(ref start) - Bytes(), 100L << 30)
                : real(path);

            // nothing measured, a disk under the floor already: refused, nothing written
            Interlocked.Exchange(ref start, BackupService.MinFreeLeft - 1);
            var under = await Upgrade();
            Assert.Contains("no safety backup (not enough room on the disk of", under);
            Assert.Contains("GB are free before the safety backup of the database is written", under);
            Assert.Empty(Safety());

            // nothing measured, and rows that pg_dump compresses far below the third of their pages the guess takes: a disk the
            // dump fits and the guess does not — before, refused; written now, its disk watched
            await using (var c = await PatientConnects.Open(database))
            {
                await c.ExecuteAsync("create table core.zz_safety_rows as select repeat('x', 1000) as t from generate_series(1, 60000)");
                var guess = await BackupService.NextDump(c, CancellationToken.None);
                Assert.False(guess.Measured);
                Assert.True(guess.Bytes > 16 << 20, $"the guess is {guess.Bytes} bytes");
            }
            Interlocked.Exchange(ref start, BackupService.MinFreeLeft + (16 << 20));
            var guessed = await Upgrade();
            Assert.DoesNotContain("no safety backup", guessed);
            var first = Assert.Single(Safety());
            Assert.Contains("no dump of this database was measured yet", guessed);
            await using (var c = await PatientConnects.Open(database))
                Assert.Equal(("pre-upgrade", new FileInfo(Path.Combine(first, "raval.dump")).Length), await c.QuerySingleAsync<(string, long)>(
                    "select source, dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 1"));
            Directory.Delete(first, true);

            // a disk the measured dump does not fit: refused, nothing written
            Interlocked.Exchange(ref start, BackupService.MinFreeLeft + 1024);
            var refused = await Upgrade();
            Assert.Contains("no safety backup (not enough room on the disk of", refused);
            Assert.Contains("the safety backup of the database takes about", refused);
            Assert.Empty(Safety());

            // a dump larger than its estimate on a disk 64 KB above the floor: stopped while it is written, its folder taken away
            await using (var c = await PatientConnects.Open(database))
                await c.ExecuteAsync("insert into core.dump_sizes (id, source, dump_bytes, table_bytes) values (gen_random_uuid(), 'manual', 1024, @tables)",
                    new { tables = (await BackupService.Tables(c, CancellationToken.None)).Total });
            Interlocked.Exchange(ref start, BackupService.MinFreeLeft + (64 << 10));
            var stopped = await Upgrade();
            Assert.Contains("no safety backup (the free room on the disk of", stopped);
            Assert.Empty(Safety());

            // with room: written, and recorded for the next backup's estimate once migrated
            Interlocked.Exchange(ref start, 100L << 30);
            await Upgrade();
            var dump = Path.Combine(Assert.Single(Safety()), "raval.dump");
            await using (var c = await PatientConnects.Open(database))
                Assert.Equal(("pre-upgrade", new FileInfo(dump).Length), await c.QuerySingleAsync<(string, long)>(
                    "select source, dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 1"));
        }
        finally
        {
            Backups.VolumeOf = real;
            NpgsqlConnection.ClearAllPools();
            await using var c = await PatientConnects.Open(Server);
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

    /// <summary>pg_dump refuses servers of a newer major version. A pg_dump that does not run or say its version does not
    /// fit; the server's version is asked as setup asks the server (<see cref="PatientConnects"/>), and a server that does
    /// not answer fails the test rather than passing it untested.</summary>
    internal static async Task<bool> PgDumpFitsServer()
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
        return client >= await c.ExecuteScalarAsync<int>("select current_setting('server_version_num')::int / 10000");
    }
}
