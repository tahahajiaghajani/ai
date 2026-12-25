using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Settings;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// The backups folder is raval.json's (paths.backups), never a setting of the database, and a row of core.backups — the
/// database's, which a restored package wrote — stands for no more than a dump's or an export's name in that folder: the
/// list, the download, the deletion and the retention reach no other file, folder, share or device, whatever the row says.
/// </summary>
public class BackupFolderTests(TestApp app) : IClassFixture<TestApp>
{
    private const string Dump = "raval-14040101-120000.dump";
    private const string Export = "raval-export-14040101-120000.ravbak";

    /// <summary>
    /// What a row's name may be, as path logic (the same on every platform, so the Windows forms are checked here on Linux
    /// too): a dump's or an export's name alone. A share, a device path, a reserved device name, a trailing dot or space
    /// (which Windows strips, reaching another file), an alternate data stream, a short 8.3 name, another case, a climb, a
    /// rooted path or a separator of either kind is not a name the server writes and stands for no file.
    /// </summary>
    [Fact]
    public void A_row_stands_for_a_dump_or_an_export_name_in_the_folder_and_nothing_else()
    {
        var folder = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "raval-backups-names"));
        Assert.Equal(Path.Combine(folder, Dump), BackupService.FileOf(folder, Dump));
        Assert.Equal(Path.Combine(folder, Export), BackupService.FileOf(folder, Export));
        Assert.True(ExportService.IsExportName(ExportService.FileName(DateTime.UtcNow)));
        string?[] refused =
        [
            null, "", " ", ".", "..", "raval.json", "secret.txt", "blobs",
            @"\\nas\share\" + Dump, "//nas/share/" + Dump, @"\\nas\share", @"\\?\C:\Raval\backups\" + Dump, @"\\?\UNC\nas\share\" + Dump,
            @"\\.\C:\" + Dump, @"\\.\pipe\raval", @"\??\C:\" + Dump,
            "CON", "NUL", "COM1", "LPT1", "AUX", "PRN", "CON.dump", "NUL.ravbak", "COM1.dump",
            Dump + ".", Dump + " ", Dump + ". ", " " + Dump, Export + ".", Export + "...",
            Dump + ":secret", Dump + "::$DATA", Export + ":Zone.Identifier", "C:" + Dump,
            "RAVAL-~1.DUM", "RAVAL-~1.RAV", "RAVAL-~1",
            Dump.ToUpperInvariant(), Export.ToUpperInvariant(), "raval-14040101-120000.Dump",
            "../" + Dump, @"..\" + Dump, "sub/" + Dump, @"sub\" + Dump, "./" + Dump, @".\" + Dump, "blobs/" + Dump,
            "/" + Dump, @"\" + Dump, @"C:\" + Dump, "C:/" + Dump, "/etc/passwd", @"C:\Windows\win.ini", Path.Combine(folder, Dump),
            "raval-۱۴۰۴۰۱۰۱-۱۲۰۰۰۰.dump", "raval-14040101-120000.dump\0", "raval-14040101-120000.dump\n", "raval-1404010-120000.dump",
            "raval-14040101-120000.ravbak", "raval-export-14040101-120000.dump", "raval-export-14040101-120000.ravbak.json",
        ];
        foreach (var name in refused)
        {
            Assert.Null(BackupService.FileOf(folder, name));
            Assert.False(ExportService.IsExportName(name), name);
            Assert.Null(ExportService.Served(folder, name, 0));
        }
    }

    /// <summary>
    /// Rows pointing at files outside the backups folder — in another folder named by the row, by a name that climbs or is
    /// rooted — are listed as missing, and their deletion and the retention delete nothing there: before, a row's folder
    /// and name were joined as the row said, so a restored package could have the server delete (or, with a share, reach
    /// with its Windows credentials) any file its account may. A row of the folder's own dump is still listed, deleted and
    /// pruned.
    /// </summary>
    [DbFact]
    public async Task No_row_lists_deletes_or_prunes_a_file_outside_the_backups_folder()
    {
        await app.CreateUser("bkf_admin", admin: true);
        var admin = await app.Login("bkf_admin");
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        // what the rows aim at: a dump-named file (with its manifest) and a file of the data folder, outside the backups folder
        var elsewhere = Path.Combine(app.Options.DataDir, "elsewhere");
        Directory.CreateDirectory(elsewhere);
        var victims = new[] { Path.Combine(elsewhere, Dump), Path.Combine(elsewhere, Path.ChangeExtension(Dump, ".json")), Path.Combine(app.Options.DataDir, "victim.txt") };
        foreach (var v in victims) File.WriteAllText(v, "not the backups folder's");
        var ownDump = Path.Combine(folder, "raval-14040102-120000.dump");
        File.WriteAllText(ownDump, "the folder's own dump");
        File.WriteAllText(Path.ChangeExtension(ownDump, ".json"), "{}");
        Guid Row() => Guid.NewGuid();
        var (byFolder, byClimb, byRooted, own, newest) = (Row(), Row(), Row(), Row(), Row());
        try
        {
            // and the newest successful dump, which retention always keeps: without it one of the rows past their days would
            // be the newest (the test does not lean on a backup another test of the class made before it)
            await db.Exec("""
                insert into core.backups (id, kind, status, file_name, directory, started_at, finished_at) values
                  (@newest, 'scheduled', 'ok', 'raval-14040103-120000.dump', null, now(), now()),
                  (@byFolder, 'scheduled', 'ok', @dump, @elsewhere, now() - interval '400 days', now() - interval '400 days'),
                  (@byClimb, 'scheduled', 'ok', '../victim.txt', @folder, now() - interval '400 days', now() - interval '400 days'),
                  (@byRooted, 'manual', 'ok', @rooted, null, now() - interval '400 days', now() - interval '400 days'),
                  (@own, 'scheduled', 'ok', 'raval-14040102-120000.dump', @unc, now() - interval '400 days', now() - interval '400 days')
                """, new { newest, byFolder, byClimb, byRooted, own, dump = Dump, elsewhere, folder, rooted = victims[2], unc = @"\\attacker\share" });

            // the list: only the folder's own dump exists, whatever folder its row names
            var list = await admin.GetJson("/api/admin/backups");
            Assert.Equal(folder, list["folder"]!.GetValue<string>());
            var items = list["items"]!.AsArray().ToDictionary(i => Guid.Parse(i!["id"]!.GetValue<string>()), i => i!["exists"]!.GetValue<bool>());
            Assert.False(items[byFolder]);
            Assert.False(items[byClimb]);
            Assert.False(items[byRooted]);
            Assert.True(items[own]);

            // deletion: the row is marked, no file outside the folder goes
            foreach (var id in new[] { byFolder, byClimb, byRooted })
            {
                var r = await admin.DeleteAsync($"/api/admin/backups/{id}");
                Assert.Equal(200, (int)r.StatusCode);
            }
            Assert.All(victims, v => Assert.True(File.Exists(v), v));
            await db.Exec("update core.backups set status = 'ok' where id = any(@ids)", new { ids = new[] { byFolder, byClimb, byRooted } });

            // retention: the rows past their days go, the files outside the folder stay, the folder's own dump goes
            var removed = await backups.Prune(new BackupSettings { KeepDays = 30 }, folder, CancellationToken.None);
            Assert.True(removed >= 4, $"{removed} rows pruned");
            Assert.All(victims, v => Assert.True(File.Exists(v), v));
            Assert.False(File.Exists(ownDump));
            Assert.False(File.Exists(Path.ChangeExtension(ownDump, ".json")));
            Assert.Equal(4, await db.Scalar<long>("select count(*) from core.backups where id = any(@ids) and status = 'deleted'",
                new { ids = new[] { byFolder, byClimb, byRooted, own } }));
        }
        finally
        {
            await db.Exec("delete from core.backups where id = any(@ids)", new { ids = new[] { byFolder, byClimb, byRooted, own, newest } });
            foreach (var v in victims) File.Delete(v);
        }
    }

    /// <summary>
    /// A backup folder an earlier version kept in the backup settings — in either spelling of the key — is never used: the
    /// dump is written in raval.json's folder and the other one is not even created; the Operations page and the health check
    /// name it until the section is saved, which drops it.
    /// </summary>
    [DbFact]
    public async Task A_backup_folder_the_database_names_is_never_used_and_is_named_until_the_section_is_saved()
    {
        // pg_dump of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job, where none is on the PATH)
        app.Options.Db.PgBinDir = TestDb.PgBin;
        await app.CreateUser("bkf_ops", admin: true);
        var admin = await app.Login("bkf_ops");
        var db = app.Database.Db;
        var settings = app.Services.GetRequiredService<SettingsService>();
        var backups = app.Services.GetRequiredService<BackupService>();
        var earlier = Path.Combine(Path.GetTempPath(), $"raval-earlier-backups-{Guid.NewGuid():N}");
        try
        {
            foreach (var key in new[] { "Path", "path" })
            {
                await db.Exec("insert into core.settings (key, value) values ('backup', jsonb_build_object(@key, @earlier, 'keepDays', 14)) " +
                              "on conflict (key) do update set value = excluded.value", new { key, earlier });
                settings.Invalidate();
                var shown = await admin.GetJson("/api/admin/backups");
                Assert.Equal(backups.Folder(), shown["folder"]!.GetValue<string>());
                Assert.Equal(earlier, shown["earlierFolder"]!.GetValue<string>());
                var health = await admin.GetJson("/api/admin/health");
                var check = health["checks"]!.AsArray().Single(x => x!["key"]!.GetValue<string>() == "backup_folder")!;
                Assert.Equal("warning", check["status"]!.GetValue<string>());
                Assert.Contains(earlier, check["message"]!.GetValue<string>());
            }

            // a backup goes to raval.json's folder; the folder the database names is not touched
            var result = await backups.Run("manual", null, null, CancellationToken.None);
            var file = result["file"]?.GetValue<string>() ?? throw new InvalidOperationException(result.ToJsonString());
            Assert.True(File.Exists(Path.Combine(backups.Folder(), file)));
            Assert.False(Directory.Exists(earlier));

            // saving the section drops the earlier folder: nothing left to name
            await settings.Update<BackupSettings>(s => s.KeepDays = 15, null);
            var after = await admin.GetJson("/api/admin/backups");
            Assert.Null(after["earlierFolder"]);
            Assert.Null(await BackupFolderConfig.Earlier(db, CancellationToken.None));
            var healthAfter = await admin.GetJson("/api/admin/health");
            Assert.DoesNotContain(healthAfter["checks"]!.AsArray(), x => x!["key"]!.GetValue<string>() == "backup_folder");
        }
        finally
        {
            await settings.Set(new BackupSettings(), null);
            if (Directory.Exists(earlier)) Directory.Delete(earlier, true);
        }
    }

    /// <summary>
    /// A backup that would leave less than 2 GB free on its folder's disk — the dump (as large as the last one) and the
    /// attachment files its mirror lacks — writes nothing and fails, and whoever manages backups is told why, with the folder an
    /// earlier version kept in the settings named as no longer used: an install upgraded from a version whose backups went to
    /// another disk would otherwise copy every attachment to the data folder's disk, whatever room was left there. With room,
    /// the same backup is made and its mirror has the file.
    /// </summary>
    [DbFact]
    public async Task A_backup_that_would_leave_its_disk_nearly_full_writes_nothing_and_says_why()
    {
        var ct = CancellationToken.None;
        // pg_dump of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job, where none is on the PATH)
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var manager = await app.CreateUser("bkf_room", admin: true);
        var db = app.Database.Db;
        var settings = app.Services.GetRequiredService<SettingsService>();
        var backups = app.Services.GetRequiredService<BackupService>();
        var folder = backups.Folder();
        var earlier = Path.Combine(Path.GetTempPath(), $"raval-earlier-backups-{Guid.NewGuid():N}");
        // an attachment the mirror lacks, 3 MB
        var blob = Path.Combine(app.Options.BlobsDir, "fe", $"{Guid.NewGuid():N}");
        var mirrored = Path.Combine(folder, "blobs", Path.GetRelativePath(app.Options.BlobsDir, blob));
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        File.WriteAllBytes(blob, new byte[3 << 20]);
        try
        {
            await db.Exec("insert into core.settings (key, value) values ('backup', jsonb_build_object('path', @earlier, 'keepDays', 14)) " +
                          "on conflict (key) do update set value = excluded.value", new { earlier });
            settings.Invalidate();
            var lastDump = await db.Scalar<long?>("""
                select size_bytes from core.backups where status = 'ok' and kind in ('manual', 'scheduled') and size_bytes is not null
                order by started_at desc, id desc limit 1
                """) ?? 0;
            Directory.CreateDirectory(folder);
            var before = Directory.GetFiles(folder).Order().ToArray();

            // a byte short of the dump, the copy and the 2 GB left
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + lastDump + (3 << 20) - 1, 100L << 30);
            var refused = await Assert.ThrowsAsync<BackupFailedException>(() => backups.Run("manual", null, null, ct));
            foreach (var said in new[] { folder, earlier, "paths.backups", "raval.json", "کافی نیست", "چیزی نوشته نشد" })
                Assert.Contains(said, refused.Message);
            Assert.Equal(before, Directory.GetFiles(folder).Order().ToArray());
            Assert.False(File.Exists(mirrored));
            var row = await db.One<(string Status, string? Error)>("select status, error from core.backups order by started_at desc, id desc limit 1");
            Assert.Equal("failed", row.Status);
            Assert.Contains(earlier, row.Error);
            var told = await db.Query<string>("select body from core.notifications where user_id = @manager and kind = 'backup.failed'", new { manager });
            Assert.Contains(told, body => body.Contains(folder) && body.Contains("کافی نیست"));

            // with room, the backup is made and its mirror has the file
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + lastDump + (3L << 30), 100L << 30);
            var made = await backups.Run("manual", null, null, ct);
            Assert.True(File.Exists(Path.Combine(folder, made["file"]!.GetValue<string>())));
            Assert.True(File.Exists(mirrored));
        }
        finally
        {
            backups.VolumeOf = Raval.Core.Hosting.HealthRules.Volume;
            await settings.Set(new BackupSettings(), null);
            File.Delete(blob);
            if (File.Exists(mirrored)) File.Delete(mirrored);
        }
    }

    /// <summary>
    /// A full export that would leave less than 2 GB free on the backups folder's disk — the package (the dump, as large as
    /// the newest, and every attachment the database names) and the dump written beside it while it is made — writes
    /// nothing and fails, and the person who asked for it is told why; with room it is made.
    /// </summary>
    [DbFact]
    public async Task A_full_export_that_would_leave_its_disk_nearly_full_writes_nothing_and_says_why()
    {
        var ct = CancellationToken.None;
        // pg_dump of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job, where none is on the PATH)
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var person = await app.CreateUser("bkf_export_room", admin: true);
        var db = app.Database.Db;
        var backups = app.Services.GetRequiredService<BackupService>();
        var exports = app.Services.GetRequiredService<ExportService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        // an attachment of 2 MB the database names
        var stored = await app.Services.GetRequiredService<Raval.Core.Storage.BlobStore>()
            .Save(new MemoryStream(new byte[2 << 20]), "attachment.bin", "application/octet-stream", person, ct);
        try
        {
            var dump = await db.Scalar<long?>("""
                select size from (
                  select size_bytes as size, started_at, id from core.backups where status = 'ok' and kind in ('manual', 'scheduled') and size_bytes is not null
                  union all
                  select greatest(size_bytes - coalesce(blobs_bytes, 0), 0), started_at, id from core.backups where status = 'ok' and kind = 'export' and size_bytes is not null
                ) x order by started_at desc, id desc limit 1
                """) ?? 0;
            var blobs = await db.Scalar<long>("select coalesce(sum(size), 0)::bigint from (select max(size) as size from core.blobs where storage_path is not null group by storage_path) x");
            Assert.True(blobs >= 2 << 20);
            var needed = 2 * dump + blobs;
            var before = Directory.GetFiles(folder).Order().ToArray();

            // a byte short of the package, the dump beside it and the 2 GB left
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + needed - 1, 100L << 30);
            var refused = await Assert.ThrowsAsync<BackupFailedException>(() => exports.Run(person, null, ct));
            foreach (var said in new[] { folder, "خروجی کامل", "paths.backups", "raval.json", "کافی نیست", "چیزی نوشته نشد" })
                Assert.Contains(said, refused.Message);
            Assert.Equal(before, Directory.GetFiles(folder).Order().ToArray());
            var row = await db.One<(string Kind, string Status, string? Error)>("select kind, status, error from core.backups order by started_at desc, id desc limit 1");
            Assert.Equal(("export", "failed"), (row.Kind, row.Status));
            Assert.Contains("کافی نیست", row.Error);
            var told = await db.Query<(string Title, string Body)>("select title, body from core.notifications where user_id = @person and kind = 'backup.export'", new { person });
            Assert.Contains(told, n => n.Title == "خروجی کامل ساخته نشد" && n.Body.Contains("کافی نیست"));

            // with room, the export is made
            backups.VolumeOf = _ => (BackupService.MinFreeLeft + needed + (1L << 30), 100L << 30);
            var made = await exports.Run(person, null, ct);
            Assert.True(File.Exists(Path.Combine(folder, made["file"]!.GetValue<string>())));
        }
        finally
        {
            backups.VolumeOf = Raval.Core.Hosting.HealthRules.Volume;
        }
    }

    /// <summary>
    /// A backup that fails once its dump has its name — here the copy of an attachment into the mirror — takes away what it
    /// wrote: no dump or manifest stays for a failed row (the retention removes only successful ones), nor the attachment's
    /// partial copy; and a partial copy a crash left in the mirror's folders a day ago or more goes with the next backup.
    /// </summary>
    [DbFact]
    public async Task A_backup_that_fails_after_its_dump_leaves_no_file_behind()
    {
        var ct = CancellationToken.None;
        // pg_dump of the test server's version (RAVAL_TEST_PG_BIN on CI's Windows job, where none is on the PATH)
        app.Options.Db.PgBinDir = TestDb.PgBin;
        var backups = app.Services.GetRequiredService<BackupService>();
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        // an attachment whose place in the mirror is taken by a folder: its copy cannot be put there
        var blob = Path.Combine(app.Options.BlobsDir, "fd", $"{Guid.NewGuid():N}");
        var mirrored = Path.Combine(folder, "blobs", Path.GetRelativePath(app.Options.BlobsDir, blob));
        Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
        File.WriteAllBytes(blob, new byte[4096]);
        Directory.CreateDirectory(mirrored);
        // a partial copy a crash left two days ago, deep in the mirror
        var stray = Path.Combine(folder, "blobs", "fd", $"{Guid.NewGuid():N}.partial");
        File.WriteAllBytes(stray, new byte[16]);
        File.SetLastWriteTimeUtc(stray, DateTime.UtcNow.AddDays(-2));
        try
        {
            var before = Directory.GetFiles(folder).Order().ToArray();
            await Assert.ThrowsAsync<BackupFailedException>(() => backups.Run("manual", null, null, ct));
            Assert.Equal(before, Directory.GetFiles(folder).Order().ToArray());
            Assert.False(File.Exists(mirrored + ".partial"));
            Assert.Equal("failed", await app.Database.Db.Scalar<string>("select status from core.backups where kind = 'manual' order by started_at desc, id desc limit 1"));

            Directory.Delete(mirrored);
            var made = await backups.Run("manual", null, null, ct);
            Assert.True(File.Exists(Path.Combine(folder, made["file"]!.GetValue<string>())));
            Assert.True(File.Exists(mirrored));
            Assert.False(File.Exists(stray));
        }
        finally
        {
            File.Delete(blob);
            if (Directory.Exists(mirrored)) Directory.Delete(mirrored);
            if (File.Exists(mirrored)) File.Delete(mirrored);
            if (File.Exists(stray)) File.Delete(stray);
        }
    }
}
