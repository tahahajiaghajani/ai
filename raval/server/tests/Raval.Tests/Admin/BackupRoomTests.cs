using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The room a backup or a full export needs when no earlier one says how large the database's dump is — backups switched
/// off (a bank that backs PostgreSQL up with its own tools), none succeeded yet, their rows gone with a restore. Its own
/// database (a class of its own): the test decides which backups are good.
/// </summary>
public class BackupRoomTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>
    /// Before, the dump counted as nothing then, and the first «خروجی کامل» was let through with room for the attachments
    /// alone: the package and the dump beside it filled the disk. The dump is now taken as the data of the database's tables
    /// (without their indexes) — more than a compressed dump of it — so an export or a backup that only the attachments fit
    /// is refused, and one with room is made, no larger than counted.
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
        await db.Exec("update core.backups set status = 'deleted' where status = 'ok'");
        var blobs = await db.Scalar<long>("""
            select coalesce(sum(size), 0)::bigint from (select max(size) as size from core.blobs where storage_path is not null group by storage_path) x
            """);
        var estimate = await db.Use(c => BackupService.DumpEstimate(c, exports: true, ct), ct);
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

            // with room, the export is made, no larger than counted
            var needed = await db.Use(c => BackupService.ExportNeeds(c, ct), ct);
            Assert.True(needed >= 2 * estimate + blobs, $"{needed} < 2 × {estimate} + {blobs}"); // the refusals wrote rows since
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + needed, 100L << 30);
            var made = await exports.Run(null, null, ct);
            Assert.True(made["size"]!.GetValue<long>() <= needed, $"{made["size"]} > {needed}");
        }
        finally
        {
            backups.VolumeOf = HealthRules.Volume;
        }
    }
}
