using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Core.Settings;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// What follows a backup or a full export once it is made — the retention of old ones and the sweep of the partial files
/// crashes left — never fails it, never takes the last earlier good backup with it, and keeps to the files the server
/// writes in its backups folder. Its own database (a class of its own): no other test's backup is the newest earlier one.
/// </summary>
public class BackupHousekeepingTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly TimeSpan TwoDays = TimeSpan.FromDays(2);

    /// <summary>
    /// A folder in the backups folder the service may not list — the one `raval backup --label …` makes there without --out
    /// and locks to administrators, or a folder of the mirror — does not fail the nightly backup or a full export that follow:
    /// before, the sweep of partial files went through the whole folder, threw at the first folder it could not list, and the
    /// run took its finished dump (or package) away with it and failed, night after night, until the retention had taken the
    /// last good backup too. And the run that prunes keeps the last earlier good backup beside its own, however old.
    /// </summary>
    [DbFact]
    public async Task A_backup_and_an_export_survive_a_folder_they_cannot_list_and_the_last_earlier_good_backup_stays()
    {
        // pg_dump of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job, where none is on the PATH)
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var settings = app.Services.GetRequiredService<SettingsService>();
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        await settings.Update<BackupSettings>(s => s.KeepDays = 14, null);
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        // the last good backup is three weeks old (the nights since failed), and nothing else is good
        await db.Exec("update core.backups set status = 'deleted' where status = 'ok'");
        var earlier = Uuid7.New();
        var earlierFile = Path.Combine(folder, "raval-14040901-020000.dump");
        File.WriteAllText(earlierFile, "the last good dump");
        await db.Exec("""
            insert into core.backups (id, kind, status, file_name, started_at, finished_at, size_bytes)
            values (@earlier, 'scheduled', 'ok', 'raval-14040901-020000.dump', now() - interval '20 days', now() - interval '20 days', 18)
            """, new { earlier });
        var stamp = Guid.NewGuid().ToString("N")[..8];
        var manual = Path.Combine(folder, $"raval-backup-before-change-{stamp}");
        var inMirror = Path.Combine(folder, "blobs", $"locked-{stamp}");
        Directory.CreateDirectory(Path.Combine(manual, "keys"));
        Directory.CreateDirectory(inMirror);
        Unlistable.Lock(manual);
        Unlistable.Lock(inMirror);
        try
        {
            var made = await backups.Run("scheduled", null, null, ct);
            var dump = made["file"]?.GetValue<string>() ?? throw new InvalidOperationException(made.ToJsonString());
            Assert.True(File.Exists(Path.Combine(folder, dump)), dump);
            Assert.True(File.Exists(Path.Combine(folder, Path.ChangeExtension(dump, ".json"))));
            Assert.Equal("ok", await Status(Guid.Parse(made["id"]!.GetValue<string>())));
            // the last earlier good one stays beside the dump just made, past its days
            Assert.Equal("ok", await Status(earlier));
            Assert.True(File.Exists(earlierFile));

            var exported = await exports.Run(null, null, ct);
            var package = exported["file"]?.GetValue<string>() ?? throw new InvalidOperationException(exported.ToJsonString());
            Assert.True(File.Exists(Path.Combine(folder, package)), package);
            Assert.Equal("ok", await Status(Guid.Parse(exported["id"]!.GetValue<string>())));
            // with a newer good dump, the three-week-old one goes
            Assert.Equal("deleted", await Status(earlier));
            Assert.False(File.Exists(earlierFile));
        }
        finally
        {
            Unlistable.Unlock(manual);
            Unlistable.Unlock(inMirror);
            Directory.Delete(manual, true);
            Directory.Delete(inMirror, true);
            if (File.Exists(earlierFile)) File.Delete(earlierFile);
            await settings.Set(new BackupSettings(), null);
        }
    }

    /// <summary>
    /// The sweep takes the partial files this server writes and a crash left a day ago or more — a dump's or an export's in
    /// the folder itself, an export's dump beside its package, by the names the server writes them under, and a mirror
    /// copy's anywhere in blobs/ — and nothing else: not another program's or an administrator's <c>*.partial</c> in the
    /// folder (it may be a disk's root or a share other systems write their backups to), not the files of a `raval backup`
    /// or an upgrade's folder, nor what a link or junction in the folder leads to (another disk, a share, another tool's
    /// unfinished transfers), nor a partial file of the server's younger than a day.
    /// </summary>
    [DbFact]
    public async Task The_sweep_takes_only_the_partial_files_the_server_writes_in_its_folder()
    {
        var backups = app.Services.GetRequiredService<BackupService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        var stamp = Guid.NewGuid().ToString("N")[..8];
        var elsewhere = Path.Combine(Path.GetTempPath(), $"raval-elsewhere-{stamp}");
        Directory.CreateDirectory(elsewhere);
        var link = Path.Combine(folder, $"archive-{stamp}");
        var linkInMirror = Path.Combine(folder, "blobs", $"archive-{stamp}");
        Directory.CreateDirectory(Path.GetDirectoryName(linkInMirror)!);
        Links.ToFolder(link, elsewhere);
        Links.ToFolder(linkInMirror, elsewhere);
        string Old(string path)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "partial");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow - TwoDays);
            return path;
        }
        var gone = new[]
        {
            Old(Path.Combine(folder, "raval-14050101-020000.dump.partial")),
            Old(Path.Combine(folder, "raval-export-14050101-020000.ravbak.partial")),
            Old(Path.Combine(folder, $".raval-export-14050101-020000.ravbak.{Guid.NewGuid():N}.dump")),
            Old(Path.Combine(folder, "blobs", $"s{stamp}", "ab", $"{stamp}.partial")),
        };
        var kept = new[]
        {
            // an administrator's copy and other tools' unfinished transfers in the folder itself
            Old(Path.Combine(folder, $"quarterly-copy-for-audit-{stamp}.zip.partial")),
            Old(Path.Combine(folder, $"core-banking-{stamp}.bak.{stamp}.partial")),
            Old(Path.Combine(folder, $"raval-14050101-020000-{stamp}.dump.partial")),
            Old(Path.Combine(folder, $".raval-export-14050101-020000.ravbak.{stamp}.dump")),
            Old(Path.Combine(folder, $"raval-backup-before-change-{stamp}", "database.dump.partial")),
            Old(Path.Combine(folder, $"pre-upgrade-{stamp}", "raval.dump.partial")),
            Old(Path.Combine(elsewhere, "transfer.partial")),
        };
        var fresh = Path.Combine(folder, "raval-14050102-030000.dump.partial");
        File.WriteAllText(fresh, "partial");
        try
        {
            await backups.Prune(new BackupSettings { KeepDays = 14 }, folder, CancellationToken.None);
            Assert.All(gone, f => Assert.False(File.Exists(f), f));
            Assert.All(kept, f => Assert.True(File.Exists(f), f));
            Assert.True(File.Exists(fresh));
        }
        finally
        {
            Directory.Delete(link);
            Directory.Delete(linkInMirror);
            foreach (var dir in new[] { $"raval-backup-before-change-{stamp}", $"pre-upgrade-{stamp}", Path.Combine("blobs", $"s{stamp}") })
                if (Directory.Exists(Path.Combine(folder, dir))) Directory.Delete(Path.Combine(folder, dir), true);
            Directory.Delete(elsewhere, true);
            foreach (var f in gone.Concat(kept).Append(fresh)) if (File.Exists(f)) File.Delete(f);
        }
    }

    /// <summary>
    /// A package holds the whole database and every attachment: the export made keeps no earlier one beside it past its
    /// days — before, the previous export stayed however old, two full packages on the backups disk until the next export,
    /// whose room rule then found no room beside both, month after month. A backup still keeps the last earlier good dump
    /// beside its own (a dump is small next to a package).
    /// </summary>
    [DbFact]
    public async Task An_export_past_its_days_goes_once_a_newer_one_is_made_and_a_backup_keeps_the_last_earlier_dump()
    {
        var ct = CancellationToken.None;
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        var s = new BackupSettings { Enabled = false, KeepDays = 14 };
        await db.Exec("update core.backups set status = 'deleted' where status = 'ok'");
        async Task<(Guid Id, string File)> Made(string kind, string name, int daysAgo)
        {
            var id = Uuid7.New();
            var file = Path.Combine(folder, name);
            File.WriteAllText(file, kind);
            await db.Exec("""
                insert into core.backups (id, kind, status, file_name, started_at, finished_at, size_bytes)
                values (@id, @kind, 'ok', @name, now() - make_interval(days => @daysAgo), now() - make_interval(days => @daysAgo), 6)
                """, new { id, kind, name, daysAgo });
            return (id, file);
        }
        var lastMonth = await Made("export", "raval-export-14040801-020000.ravbak", 30);
        var thisMonth = await Made("export", "raval-export-14040901-020000.ravbak", 0);
        try
        {
            // the new export's housekeeping: last month's package goes
            await backups.Housekeep(s, folder, thisMonth.Id, ct);
            Assert.Equal("deleted", await Status(lastMonth.Id));
            Assert.False(File.Exists(lastMonth.File));
            Assert.Equal("ok", await Status(thisMonth.Id));
            Assert.True(File.Exists(thisMonth.File));

            // a backup's housekeeping keeps the last earlier good dump beside its own, however old
            var earlier = await Made("scheduled", "raval-14040801-020000.dump", 30);
            var tonight = await Made("scheduled", "raval-14040901-020000.dump", 0);
            await backups.Housekeep(s, folder, tonight.Id, ct);
            Assert.Equal("ok", await Status(earlier.Id));
            Assert.True(File.Exists(earlier.File));
            // and the newest export with it
            Assert.Equal("ok", await Status(thisMonth.Id));
            foreach (var f in new[] { earlier.File, tonight.File }) File.Delete(f);
        }
        finally
        {
            foreach (var f in new[] { lastMonth.File, thisMonth.File }) if (File.Exists(f)) File.Delete(f);
            await db.Exec("update core.backups set status = 'deleted' where status = 'ok' and size_bytes = 6");
        }
    }

    private async Task<string?> Status(Guid id) => await app.Database.Db.Scalar<string>("select status from core.backups where id = @id", new { id });
}
