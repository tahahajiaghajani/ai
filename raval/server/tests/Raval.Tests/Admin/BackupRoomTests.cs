using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Settings;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The room a backup or a full export needs: the dump is taken as the newest one written, scaled by how much the tables
/// have grown since, or — before any — as a part of the tables' data; and while the run writes, the disk is watched, so a
/// dump larger than its estimate never takes the disk under 2 GB. Its own database (a class of its own): the test decides
/// which dumps were measured.
/// </summary>
public class BackupRoomTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>
    /// Before, the dump counted as nothing when no backup said how large it was, and the first «خروجی کامل» was let through
    /// with room for the attachments alone: the package and the dump beside it filled the disk. The dump is counted from the
    /// tables' data then, so an export or a backup that only the attachments fit is refused; one with room is made, and the
    /// dump it wrote is what the next one counts.
    /// </summary>
    [DbFact]
    public async Task A_first_export_or_backup_counts_the_database_when_no_earlier_one_says_how_large_it_is()
    {
        // pg_dump of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job, where none is on the PATH)
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        await db.Exec("update core.backups set status = 'deleted' where status = 'ok'; delete from core.dump_sizes");
        var blobs = await db.Scalar<long>("""
            select coalesce(sum(size), 0)::bigint from (select max(size) as size from core.blobs where storage_path is not null group by storage_path) x
            """);
        var estimate = await db.Use(c => BackupService.DumpEstimate(c, ct), ct);
        // a third of the tables' data (the live worker's own rows may add a page meanwhile)
        Close(BackupService.FirstDump(await db.Use(c => BackupService.Tables(c, ct), ct)), estimate);
        Assert.True(estimate > 0, $"the database counted as {estimate} bytes");
        try
        {
            // room for the attachments (and the 2 GB left), not for the database: nothing is written
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + blobs + 1, 100L << 30);
            var before = Directory.GetFiles(folder).Order().ToArray();
            var export = await Assert.ThrowsAsync<BackupFailedException>(() => exports.Run(null, null, ct));
            Assert.Contains("کافی نیست", export.Message);
            var backup = await Assert.ThrowsAsync<BackupFailedException>(() => backups.Run("manual", null, null, ct));
            Assert.Contains("کافی نیست", backup.Message);
            Assert.Equal(before, Directory.GetFiles(folder).Order().ToArray());

            // with room, the export is made, and its dump is what the next one counts
            var needed = await db.Use(c => BackupService.ExportNeeds(c, ct), ct);
            Assert.True(needed >= 2 * estimate + blobs, $"{needed} < 2 × {estimate} + {blobs}"); // the refusals wrote rows since
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + needed + (1L << 30), 100L << 30);
            var made = await exports.Run(null, null, ct);
            var dump = BackupPackage.Inspect(Path.Combine(folder, made["file"]!.GetValue<string>())).Dump.Bytes;
            Assert.Equal(dump, await db.Scalar<long>("select dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 1"));
            Assert.True(await db.Use(c => BackupService.DumpEstimate(c, ct), ct) >= dump);
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
        }
    }

    /// <summary>
    /// A bank whose nightly backups ran in its first week and were then switched off (it backs PostgreSQL up with its own
    /// tools): before, the dump of that week counted for good — the retention always keeps the newest dump — and an export
    /// two years later was let through with room for a dump the size it had then, and filled the disk. The dump is now
    /// scaled by how much the tables have grown since it was measured.
    /// </summary>
    [DbFact]
    public async Task A_dump_measured_when_the_database_was_smaller_counts_as_large_as_the_database_has_grown()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        var tables = (await db.Use(c => BackupService.Tables(c, ct), ct)).Total;
        // 400 days ago: a good backup of 1 MB, when the tables held a tenth of what they hold now
        await db.Exec("""
            update core.backups set status = 'deleted' where status = 'ok';
            delete from core.dump_sizes;
            insert into core.backups (id, kind, status, file_name, started_at, finished_at, size_bytes)
            values (@old, 'scheduled', 'ok', 'raval-14040101-020000.dump', now() - interval '400 days', now() - interval '400 days', 1048576);
            insert into core.dump_sizes (id, measured_at, source, dump_bytes, table_bytes)
            values (@measure, now() - interval '400 days', 'scheduled', 1048576, @then);
            """, new { old = Uuid7.New(), measure = Uuid7.New(), then = tables / 10 });
        var estimate = await db.Use(c => BackupService.DumpEstimate(c, ct), ct);
        Assert.True(estimate >= 10L * 1048576 * 99 / 100, $"the dump of 1 MB measured at a tenth of the tables counts as {estimate} bytes");
        Close(BackupService.Scaled(1048576, tables / 10, (await db.Use(c => BackupService.Tables(c, ct), ct)).Total), estimate);
        try
        {
            // room for the dump of then twice, the attachments and the 2 GB left: refused, nothing written
            var blobs = await db.Scalar<long>("""
                select coalesce(sum(size), 0)::bigint from (select max(size) as size from core.blobs where storage_path is not null group by storage_path) x
                """);
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + 2 * 1048576 + blobs + (1 << 20), 100L << 30);
            var before = Directory.GetFiles(folder).Order().ToArray();
            var refused = await Assert.ThrowsAsync<BackupFailedException>(() => exports.Run(null, null, ct));
            Assert.Contains("کافی نیست", refused.Message);
            Assert.Equal(before, Directory.GetFiles(folder).Order().ToArray());
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
            await db.Exec("delete from core.dump_sizes");
        }
    }

    /// <summary>
    /// Before any dump was measured, the database counted as its tables' data, four to five times what pg_dump writes of a
    /// bank's records and audit rows: a first export or backup that fitted with room to spare was refused, the page saying it
    /// needed several times the room. It now counts as a third of the tables' data (embeddings whole), close to the dump.
    /// </summary>
    [DbFact]
    public async Task A_first_dump_is_counted_close_to_what_pg_dump_writes_of_a_banks_records()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var schema = $"zz_room_{Guid.NewGuid():N}"[..20];
        // records shaped like a bank's forms (Persian names, national codes, IBANs, amounts, Jalali dates, a description and
        // their search text) and audit rows with their hash chain
        await db.Exec($"""
            update core.backups set status = 'deleted' where status = 'ok';
            delete from core.dump_sizes;
            create schema {schema};
            select setseed(0.42);
            create table {schema}.records (id uuid primary key, form_id uuid not null, number text, data jsonb not null, search tsvector,
              created_at timestamptz not null, created_by uuid);
            insert into {schema}.records
            select gen_random_uuid(), '0190a0b0-0000-7000-8000-000000000001', '1405-' || lpad(i::text, 6, '0'),
              jsonb_build_object(
                'name', w.first[1 + (random() * 19)::int] || ' ' || w.last[1 + (random() * 19)::int],
                'nationalCode', lpad((random() * 9999999999)::bigint::text, 10, '0'),
                'iban', 'IR' || lpad((random() * 999999999999)::bigint::text, 12, '0') || lpad((random() * 999999999999)::bigint::text, 12, '0'),
                'amount', (random() * 5000000000)::bigint,
                'date', '1405/' || lpad((1 + (random() * 11)::int)::text, 2, '0') || '/' || lpad((1 + (random() * 28)::int)::text, 2, '0'),
                'branch', w.branch[1 + (random() * 7)::int],
                'description', (select string_agg(w.word[1 + (random() * 39 + 0 * k)::int], ' ') from generate_series(1, 6 + (random() * 14)::int) k where k > 0 * i)
                               || ' ' || (random() * 100000)::int),
              null, now() - make_interval(mins => i), ('00000000-0000-7000-8000-' || lpad((i % 50)::text, 12, '0'))::uuid
            from generate_series(1, 20000) i, (select
              array['علی','محمد','زهرا','فاطمه','حسین','مریم','رضا','سارا','مهدی','نرگس','امیر','لیلا','حمید','سمیه','جواد','پریسا','سعید','الهام','مجید','شیما'] as first,
              array['احمدی','محمدی','حسینی','رضایی','کریمی','موسوی','جعفری','صادقی','نوری','طاهری','قاسمی','رحیمی','کاظمی','عباسی','یوسفی','اکبری','سلطانی','نجفی','باقری','شریفی'] as last,
              array['شعبهٔ مرکزی','شعبهٔ ونک','شعبهٔ تجریش','شعبهٔ انقلاب','شعبهٔ آزادی','شعبهٔ پونک','شعبهٔ نارمک','شعبهٔ صادقیه'] as branch,
              array['درخواست','تسهیلات','خرید','کالا','مشتری','ضمانت','سفته','چک','بررسی','کارشناس','اعتبار','ارجاع','مدارک','تکمیل','پرونده',
                    'قرارداد','اقساط','سررسید','وثیقه','ملکی','حقوق','گواهی','کسر','بازپرداخت','مبلغ','ریال','تأیید','رد','کمیته','شعبه',
                    'مدیر','معاون','ثبت','سامانه','استعلام','ثنا','سپام','بانک','حساب','جاری'] as word) w;
            update {schema}.records set search = to_tsvector('simple', data::text);
            create table {schema}.audit (id bigint primary key, at timestamptz not null, actor uuid, action text not null, object_type text,
              object_id text, details jsonb, ip inet, hash text, prev_hash text);
            insert into {schema}.audit
            select i, now() - make_interval(secs => i), ('00000000-0000-7000-8000-' || lpad((i % 50)::text, 12, '0'))::uuid,
              (array['record.created','record.updated','task.completed','file.downloaded','auth.signed_in'])[1 + i % 5], 'record',
              gen_random_uuid()::text,
              jsonb_build_object('form', 'درخواست تسهیلات', 'changes', jsonb_build_object('amount', jsonb_build_object(
                'from', (random() * 5000000000)::bigint, 'to', (random() * 5000000000)::bigint))),
              ('10.' || (random() * 255)::int || '.' || (random() * 255)::int || '.' || (random() * 255)::int)::inet,
              encode(sha256(('row' || i)::bytea), 'hex'), encode(sha256(('row' || (i - 1))::bytea), 'hex')
            from generate_series(1, 60000) i;
            analyze {schema}.records;
            analyze {schema}.audit;
            """);
        try
        {
            var tables = await db.Use(c => BackupService.Tables(c, ct), ct);
            var estimate = await db.Use(c => BackupService.DumpEstimate(c, ct), ct);
            Close(BackupService.FirstDump(tables), estimate);
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + (100L << 30), 200L << 30);
            var made = await backups.Run("manual", null, null, ct);
            var dump = made["size"]!.GetValue<long>();
            var said = $"tables {tables.Total:N0} bytes, counted {estimate:N0}, the dump {dump:N0}";
            // the tables' data alone was four to five times the dump; the estimate is close to it
            Assert.True(tables.Total > 3 * dump, said);
            Assert.True(estimate <= 2.5 * dump && estimate >= dump / 2, said);
            // and the dump written is what the next one counts
            Assert.Equal(dump, await db.Scalar<long>("select dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 1"));
            Close(tables.Total, await db.Scalar<long>("select table_bytes from core.dump_sizes order by measured_at desc, id desc limit 1"));
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
            await db.Exec($"drop schema if exists {schema} cascade; delete from core.dump_sizes");
        }
    }

    /// <summary>
    /// The room before a run is an estimate, and a dump can outgrow it (embeddings that hardly compress, a database whose
    /// shape changed, another program writing to the disk meanwhile): the run watches its disk while it writes, and one
    /// that would take it under 2 GB is stopped, fails saying so, and leaves nothing behind — a backup and a full export
    /// alike. Here the newest measure says the dump is a kilobyte, and the disk has 64 KB above the floor.
    /// </summary>
    [DbFact]
    public async Task A_run_that_outgrows_its_estimate_is_stopped_before_the_disk_falls_under_2_GB_and_leaves_nothing()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        var tables = (await db.Use(c => BackupService.Tables(c, ct), ct)).Total;
        await db.Exec("""
            delete from core.dump_sizes;
            insert into core.dump_sizes (id, source, dump_bytes, table_bytes) values (@measure, 'manual', 1024, @tables);
            """, new { measure = Uuid7.New(), tables });
        var before = Directory.GetFiles(folder).Order().ToArray();
        // the disk: 64 KB above the floor, less what the runs wrote into the folder
        long Written() => Directory.GetFiles(folder).Except(before).Sum(f =>
        {
            try { return new FileInfo(f).Length; }
            catch (IOException) { return 0; }
        });
        backups.VolumeOf = _ => (BackupService.MinFreeLeft + (64 << 10) - Written(), 100L << 30);
        try
        {
            var backup = await Assert.ThrowsAsync<BackupFailedException>(() => backups.Run("manual", null, null, ct));
            var export = await Assert.ThrowsAsync<BackupFailedException>(() => exports.Run(null, null, ct));
            foreach (var (refusal, what) in new[] { (backup, "پشتیبان"), (export, "خروجی کامل") })
                foreach (var said in new[] { folder, what, "به کمتر از ۲ گیگابایت رسید", "متوقف کرد", "paths.backups" })
                    Assert.Contains(said, refusal.Message);
            Assert.Equal(before, Directory.GetFiles(folder).Order().ToArray());
            var rows = await db.Query<(string Kind, string Status, string? Error)>(
                "select kind, status, error from core.backups order by started_at desc, id desc limit 2");
            Assert.All(rows, r => Assert.Equal("failed", r.Status));
            Assert.All(rows, r => Assert.Contains("متوقف کرد", r.Error));
            // nothing measured by a run that did not finish
            Assert.Equal(1024, await db.Scalar<long>("select dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 1"));
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
            await db.Exec("delete from core.dump_sizes");
        }
    }

    /// <summary>
    /// A copy quicker than the watch's rounds — the attachments' mirror, a package's entries, written at the speed of the
    /// page cache — is stopped before it would take the disk under 2 GB, not found out once the phase ended. Before, the
    /// watch measured as often as a gigabyte a second could take the room left (every fifth of a second at best) and at the
    /// end of each phase: a run whose dump outgrew its estimate, or with another program writing to the disk, copied all
    /// the attachments under the floor before it was stopped. Here another program takes half the attachments' room once
    /// the check has passed: the backup and the export write what fits and stop, the disk never under the floor.
    /// </summary>
    [DbFact]
    public async Task A_copy_quicker_than_the_rounds_is_stopped_before_it_takes_the_disk_under_the_floor()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        var store = app.Services.GetRequiredService<Raval.Core.Storage.BlobStore>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        var person = await app.CreateUser("bkr_fast", admin: true);
        var saved = new List<string>();
        long Bytes() => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f =>
        {
            try { return new FileInfo(f).Length; }
            catch (IOException) { return 0; }
        });
        try
        {
            // a backup with room: the mirror has the attachments there are, and the dump is measured
            backups.VolumeOf = _ => (100L << 30, 200L << 30);
            await backups.Run("manual", null, null, ct);
            // eight attachments of 4 MB the mirror lacks and the database names
            var random = new Random(42);
            for (var i = 0; i < 8; i++)
            {
                var content = new byte[4 << 20];
                random.NextBytes(content);
                saved.Add((await store.Save(new MemoryStream(content), $"scan-{i}.bin", "application/octet-stream", person, ct)).StoragePath!);
            }
            const long Attachments = 32L << 20;
            foreach (var (run, needed) in new (Func<Task<System.Text.Json.Nodes.JsonObject>>, long)[]
                     {
                         (() => backups.Run("manual", null, null, ct), await db.Use(c => BackupService.DumpEstimate(c, ct), ct) + Attachments),
                         (() => exports.Run(null, null, ct), await db.Use(c => BackupService.ExportNeeds(c, ct), ct)),
                     })
            {
                // room for the run and a megabyte above the floor, of which another program takes half the attachments' once
                // the check has passed: the dump fits, half the attachments do not
                var start = BackupService.MinFreeLeft + needed + (1 << 20);
                var used = Bytes();
                var lowest = long.MaxValue;
                var calls = 0;
                backups.VolumeOf = _ =>
                {
                    var free = Interlocked.Increment(ref calls) == 1 ? start : start - Attachments / 2 - (Bytes() - used);
                    lock (saved) lowest = Math.Min(lowest, free);
                    return (free, 100L << 30);
                };
                var stopped = await Assert.ThrowsAsync<BackupFailedException>(run);
                Assert.Contains("متوقف کرد", stopped.Message);
                Assert.True(lowest >= BackupService.MinFreeLeft, $"the disk fell to {BackupService.MinFreeLeft - lowest} bytes under the floor");
            }
            // the backup copied what fitted before it stopped
            var mirrored = saved.Count(p => File.Exists(Path.Combine(folder, "blobs", p.Replace('/', Path.DirectorySeparatorChar))));
            Assert.InRange(mirrored, 1, 7);
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
            // the other tests of the class count the attachments there are
            await db.Exec("delete from core.blobs where storage_path = any(@saved)", new { saved = saved.ToArray() });
            foreach (var file in saved.Select(p => p.Replace('/', Path.DirectorySeparatorChar))
                         .SelectMany(p => new[] { Path.Combine(app.Options.BlobsDir, p), Path.Combine(folder, "blobs", p) }))
                if (File.Exists(file)) File.Delete(file);
        }
    }

    /// <summary>
    /// An install upgraded from a version before the measures (migration 0510) has none: its first nightly backup took the
    /// dump as a third of the tables' data — two or three times what its backups of the nights before wrote — and was
    /// refused on a disk they fitted; refused, it measured nothing, and so every night after. The newest good backup of the
    /// last week now stands for the dump until one is measured; an older one, an export's package or a failed run does not.
    /// </summary>
    [DbFact]
    public async Task After_an_upgrade_the_newest_backup_of_the_week_stands_for_the_dump_until_one_is_measured()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        Task<long> Estimate() => db.Use(c => BackupService.DumpEstimate(c, ct), ct);
        long Lacking() => !Directory.Exists(app.Options.BlobsDir) ? 0 : Directory.EnumerateFiles(app.Options.BlobsDir, "*", SearchOption.AllDirectories)
            .Select(f => (Length: new FileInfo(f).Length, Mirror: Path.Combine(folder, "blobs", Path.GetRelativePath(app.Options.BlobsDir, f))))
            .Where(f => !(File.Exists(f.Mirror) && new FileInfo(f.Mirror).Length == f.Length)).Sum(f => f.Length);
        // as an upgrade leaves it: the backups of the nights before, no measure
        await db.Exec("update core.backups set status = 'deleted' where status = 'ok'; delete from core.dump_sizes");
        var first = BackupService.FirstDump(await db.Use(c => BackupService.Tables(c, ct), ct));
        var lastNight = first / 2;
        Assert.True(lastNight > 0, $"the tables' data counts as a dump of {first} bytes");
        await db.Exec("""
            insert into core.backups (id, kind, status, file_name, started_at, finished_at, size_bytes) values
              (@old, 'scheduled', 'ok', 'raval-14040101-020000.dump', now() - interval '8 days', now() - interval '8 days', @lastNight)
            """, new { old = Uuid7.New(), lastNight });
        // a backup older than a week says nothing of the dump now
        Close(first, await Estimate());
        await db.Exec("""
            insert into core.backups (id, kind, status, file_name, started_at, finished_at, size_bytes) values
              (@night, 'scheduled', 'ok', 'raval-14040108-020000.dump', now() - interval '1 day', now() - interval '1 day', @lastNight),
              (@export, 'export', 'ok', 'raval-export-14040108-100000.ravbak', now() - interval '2 hours', now() - interval '2 hours', @package),
              (@failed, 'manual', 'failed', 'raval-14040108-110000.dump', now() - interval '1 hour', now() - interval '1 hour', @package)
            """, new { night = Uuid7.New(), export = Uuid7.New(), failed = Uuid7.New(), lastNight, package = 5 * first });
        Assert.Equal(lastNight, await Estimate());
        try
        {
            // room for last night's dump, the files the mirror lacks and the 2 GB left, not for a third of the tables' data:
            // the nightly backup is made, and the dump it measured is what the next one counts
            var lacking = Lacking();
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + lastNight + lacking + (first - lastNight) / 2, 100L << 30);
            var made = await backups.Run("scheduled", null, null, ct);
            var dump = made["size"]!.GetValue<long>();
            Assert.Equal(dump, await db.Scalar<long>("select dump_bytes from core.dump_sizes order by measured_at desc, id desc limit 1"));
            Assert.True(await Estimate() >= dump);
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
            await db.Exec("delete from core.dump_sizes");
        }
    }

    /// <summary>
    /// A disk already under 2 GB when a backup or an export starts is refused by the check before the run, with its reason:
    /// what the run takes, what is free, that nothing was written, and the folder an earlier version kept in the settings.
    /// Before, the watch of the run's writes was made first, found the disk short at once, and its message took the
    /// refusal's place — saying the run had been stopped while writing and had removed what it wrote, of a run that wrote
    /// nothing, without the folder no longer used.
    /// </summary>
    [DbFact]
    public async Task A_disk_short_of_room_before_the_run_is_refused_with_the_reason_of_the_check()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var settings = app.Services.GetRequiredService<SettingsService>();
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        var earlier = Path.Combine(Path.GetTempPath(), $"raval-earlier-backups-{Guid.NewGuid():N}");
        var before = Directory.GetFiles(folder).Order().ToArray();
        try
        {
            await db.Exec("insert into core.settings (key, value) values ('backup', jsonb_build_object('path', @earlier, 'keepDays', 14)) " +
                          "on conflict (key) do update set value = excluded.value", new { earlier });
            settings.Invalidate();
            backups.VolumeOf = _ => (BackupService.MinFreeLeft - (1 << 20), 100L << 30);
            var backup = await Assert.ThrowsAsync<BackupFailedException>(() => backups.Run("manual", null, null, ct));
            var export = await Assert.ThrowsAsync<BackupFailedException>(() => exports.Run(null, null, ct));
            foreach (var said in new[] { folder, "کافی نیست", "چیزی نوشته نشد", earlier })
                Assert.Contains(said, backup.Message);
            foreach (var said in new[] { folder, "خروجی کامل", "کافی نیست", "چیزی نوشته نشد" })
                Assert.Contains(said, export.Message);
            foreach (var refusal in new[] { backup, export })
                Assert.DoesNotContain("متوقف کرد", refusal.Message);
            var rows = await db.Query<string?>("select error from core.backups order by started_at desc, id desc limit 2");
            Assert.All(rows, error => Assert.Contains("چیزی نوشته نشد", error));
            Assert.Equal(before, Directory.GetFiles(folder).Order().ToArray());
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
            await settings.Set(new BackupSettings(), null);
        }
    }

    /// <summary>
    /// The room a backup and a full export take is read from the tables' sizes, which take a lock of each table
    /// (pg_table_size) as the dump does: while a VACUUM FULL, an ALTER TABLE or a LOCK TABLE holds one, the check waits as
    /// the dump would. Before, it ran under the jobs' lock timeout (30 s by default, a second here) and failed the backup
    /// (55P03) the dump itself would have made once the lock was let go.
    /// </summary>
    [DbFact]
    public async Task The_check_of_the_room_waits_for_a_locked_table_as_the_dump_does()
    {
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var settings = app.Services.GetRequiredService<SettingsService>();
        var refresher = app.Services.GetRequiredService<DbLimitsRefresher>();
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        await db.Exec("create table if not exists public.bkr_locked (id int)");
        try
        {
            await settings.Set(new DatabaseSettings { BackgroundLockSeconds = 1 }, null);
            await refresher.Refresh();
            backups.VolumeOf = _ => (100L << 30, 200L << 30);
            foreach (var run in new Func<Task<System.Text.Json.Nodes.JsonObject>>[] { () => backups.Run("manual", null, null, ct), () => exports.Run(null, null, ct) })
            {
                await using var holder = new NpgsqlConnection(app.Database.ConnectionString);
                await holder.OpenAsync();
                await using var tx = await holder.BeginTransactionAsync();
                await holder.ExecuteAsync("lock table public.bkr_locked in access exclusive mode", transaction: tx);
                // run as the job queue runs it
                var made = Task.Run(async () =>
                {
                    using var path = DbLimits.For(DbPath.Job);
                    return await run();
                });
                // the lock is let go once the run waited for it three times the jobs' lock timeout
                var until = DateTime.UtcNow.AddMinutes(2);
                while (!made.IsCompleted && await db.Scalar<long>("""
                    select count(*) from pg_locks where relation = to_regclass('public.bkr_locked') and not granted
                      and database = (select oid from pg_database where datname = current_database())
                    """) == 0 && DateTime.UtcNow < until)
                    await Task.Delay(50);
                await Task.WhenAny(made, Task.Delay(3000));
                Assert.False(made.IsCompleted, made.IsFaulted ? made.Exception!.InnerException!.Message : "the run did not wait for the lock");
                await tx.RollbackAsync();
                var file = (await made)["file"]!.GetValue<string>();
                Assert.True(File.Exists(Path.Combine(backups.Folder(), file)));
            }
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
            await settings.Set(new DatabaseSettings(), null);
            await refresher.Refresh();
            await db.Exec("drop table if exists public.bkr_locked");
        }
    }

    /// <summary>Two reads of the tables' sizes a moment apart: the live worker's own rows may have added a page between them.</summary>
    private static void Close(long expected, long actual) =>
        Assert.True(Math.Abs(expected - actual) <= Math.Max(256 << 10, expected / 20), $"{actual} is not close to {expected}");
}

/// <summary>The watch of a run's disk (<see cref="RoomWatch"/>) on its own: no database, no files.</summary>
public class RoomWatchTests
{
    /// <summary>
    /// A write in progress is stopped within its round once the disk's room falls under the floor, the watch says why, and
    /// a check at a write's end throws its message; the rounds come more often as the room above the floor shrinks.
    /// </summary>
    [Fact]
    public async Task A_write_is_stopped_within_its_round_once_the_room_falls_under_the_floor()
    {
        var calls = 0;
        using var watch = new RoomWatch("folder", _ => Interlocked.Increment(ref calls) < 3
            ? (BackupService.MinFreeLeft + (10 << 20), 100L << 30)
            : (BackupService.MinFreeLeft - 1, 100L << 30), "فضا تمام شد", CancellationToken.None);
        var watch1 = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Delay(TimeSpan.FromSeconds(30), watch.Token));
        Assert.True(watch1.Elapsed < TimeSpan.FromSeconds(10), watch1.Elapsed.ToString());
        Assert.True(watch.RanOut);
        Assert.Equal("فضا تمام شد", Assert.Throws<InvalidOperationException>(watch.Check).Message);

        Assert.Equal(TimeSpan.FromMilliseconds(200), RoomWatch.Interval(10 << 20));
        Assert.Equal(TimeSpan.FromMilliseconds(1024), RoomWatch.Interval(1L << 30));
        Assert.Equal(TimeSpan.FromSeconds(5), RoomWatch.Interval(100L << 30));
        // a disk seen to fill faster than a gigabyte a second is watched as often as twice that speed could take the room left
        Assert.Equal(TimeSpan.FromMilliseconds(1024), RoomWatch.Interval(1L << 30, 1 << 20));
        Assert.Equal(TimeSpan.FromMilliseconds(500), RoomWatch.Interval(4L << 30, 4.0 * (1L << 30)));
        Assert.Equal(TimeSpan.FromMilliseconds(200), RoomWatch.Interval(4L << 30, 64.0 * (1L << 30)));
    }

    /// <summary>
    /// A write the run makes itself — a copied file, a package's entry, at the speed of the page cache — is asked before it
    /// begins: one the room holds goes ahead, one that would take the disk under the floor stops the run before a byte of it
    /// is written. Between reads of the disk the watch counts down what the run said it wrote and decides a stop on a fresh
    /// read only, so writes that took less than they said (a compressed folder) go on.
    /// </summary>
    [Fact]
    public void A_write_that_would_take_the_disk_under_the_floor_is_stopped_before_it_begins()
    {
        long written = 0;
        using var watch = new RoomWatch("folder", _ => (BackupService.MinFreeLeft + (10L << 20) - Interlocked.Read(ref written), 100L << 30),
            "فضا تمام شد", CancellationToken.None);
        watch.Reserve(4 << 20);
        Interlocked.Add(ref written, 4 << 20);
        watch.Reserve(4 << 20);
        Interlocked.Add(ref written, 4 << 20);
        Assert.Equal("فضا تمام شد", Assert.Throws<InvalidOperationException>(() => watch.Reserve(4 << 20)).Message);
        Assert.True(watch.RanOut);
        Assert.True(watch.Token.IsCancellationRequested);
        Assert.Throws<InvalidOperationException>(watch.Check);
        Assert.Throws<InvalidOperationException>(() => watch.Reserve(1));

        // the count says the room is gone, the disk says it is not: the writes go on
        using var compressed = new RoomWatch("folder", _ => (BackupService.MinFreeLeft + (10L << 20), 100L << 30), "x", CancellationToken.None);
        for (var i = 0; i < 6; i++) compressed.Reserve(4 << 20);
        Assert.False(compressed.RanOut);
        compressed.Check();
    }

    /// <summary>A disk whose room cannot be read is not watched, as the check before the run does not check it.</summary>
    [Fact]
    public async Task A_disk_whose_room_cannot_be_read_is_not_watched()
    {
        using var unreadable = new RoomWatch("folder", _ => throw new IOException("no such device"), "x", CancellationToken.None);
        using var unknown = new RoomWatch("folder", _ => null, "x", CancellationToken.None);
        await Task.Delay(500);
        foreach (var watch in new[] { unreadable, unknown })
        {
            watch.Check();
            watch.Reserve(1L << 40);
            Assert.False(watch.RanOut);
            Assert.False(watch.Token.IsCancellationRequested);
        }
    }
}
