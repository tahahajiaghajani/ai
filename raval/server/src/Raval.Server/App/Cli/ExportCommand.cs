using Npgsql;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Modules.Admin;

namespace Raval.App.Install;

/// <summary>`raval export`: the whole server in one package (<see cref="BackupPackage"/>), as «خروجی کامل» of the
/// Operations page writes it, while the server runs.</summary>
internal static class ExportCommand
{
    public const string Usage = """
        raval export [--out FILE] [--force] [--data-dir DIR] [--pg-bin DIR]
          Writes the whole server into one package (default <data>\backups\raval-export-<date>-<time>.ravbak): the
          database (pg_dump, one consistent snapshot; the server keeps running), the attachment files and a manifest.
          It holds all the data: keep it as safe as the server. It holds no master key: elsewhere `raval restore
          FILE.ravbak --key-file` (or «بازگردانی از فایل» on the Operations page, with the key's escrow) reads its
          stored secrets. Like the Operations page's «خروجی کامل», it writes nothing when it would leave under 2 GB free
          on its folder's disk (the database twice — in the package and beside it while it is written — and every
          attachment file), and stops, removing what it wrote, if the disk falls under 2 GB while it writes, unless
          --force. The size of its dump is recorded for the next backup's or export's estimate.
        """;

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return 1; }
        if (Cli.Option(args, "--pg-bin") is { Length: > 0 } bin) o.Db.PgBinDir = InstallPaths.Normalize(bin);
        var outFile = Cli.Option(args, "--out") is { Length: > 0 } f ? InstallPaths.Normalize(f) : Path.Combine(o.BackupsDir, ExportService.FileName(DateTime.UtcNow));
        if (!outFile.EndsWith(BackupPackage.Extension, StringComparison.OrdinalIgnoreCase)) outFile += BackupPackage.Extension;
        if (File.Exists(outFile)) { Console.Error.WriteLine($"error: {outFile} exists"); return 2; }
        using var log = Backups.OpenLog(dataDir, "export", $"raval export {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
        RoomWatch? watch = null;
        try
        {
            log.Step($"export into {outFile}");
            var folder = Path.GetDirectoryName(outFile)!;
            Directory.CreateDirectory(folder);
            var force = Cli.Flag(args, "--force");
            if (!force && await Room(o, folder, log) is { } refused)
            {
                log.Error(refused);
                return 2;
            }
            var tables = await Backups.Tables(o, log);
            // the room left is watched while the package is written, as the Operations page's export does (unless --force)
            if (!force)
                watch = new RoomWatch(folder, Measure,
                    $"the free room on the disk of {folder} fell under {BackupService.MinFreeLeft >> 30} GB while the package was written: the export was stopped and " +
                    "what it wrote removed. Give --out on a disk with room, free some room, or give --force to write it anyway.", CancellationToken.None);
            var m = await BackupPackage.Write(o, o.Db.Database, o.BlobsDir, outFile, ExportService.Kind, watch?.Token ?? CancellationToken.None, watch is null ? null : watch.Reserve);
            watch?.Check();
            watch?.Dispose();
            await Backups.Measured(o, "raval export", m.Dump.Bytes, tables, log);
            var size = new FileInfo(outFile).Length;
            log.Info($"{m.Counts.Users} people, {m.Counts.Forms} forms, {m.Counts.Processes} processes, {m.Counts.Records} records, " +
                     $"{m.Counts.Documents} documents; {m.Blobs.Count} attachment files ({ModelFiles.FormatSize(m.Blobs.Bytes)})" +
                     (m.Blobs.Missing > 0 ? $", {m.Blobs.Missing} missing from the store" : ""));
            await Audit(o, outFile, size, m, log);
            log.Step($"package written: {outFile} ({ModelFiles.FormatSize(size)})");
            if (m.KeyId is { } keyId)
                log.Info($"the package holds no master key: on other hardware its restore needs the escrow of master key {keyId} (raval key export)");
            Console.WriteLine(outFile);
            return 0;
        }
        catch (Exception e)
        {
            log.Error("EXPORT FAILED: " + (watch?.RanOut == true ? watch.Message : e is SetupException or InvalidOperationException ? e.Message : e.ToString()));
            BackupPackage.TryDelete(outFile);
            return 1;
        }
        finally
        {
            watch?.Dispose();
        }
    }

    /// <summary>The disk's room as <see cref="BackupService.RoomRefusal"/> measures it, or null when it cannot be read.</summary>
    private static (long Free, long Total)? Measure(string folder)
    {
        try { return Volumes.Measure(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Why the package would not fit on its folder's disk (<see cref="BackupService.RoomRefusal"/>, measured as the
    /// page's export measures it: <see cref="BackupService.ExportNeeds"/>), or null; a database that cannot be asked is not
    /// checked (pg_dump then says why it cannot reach it).</summary>
    private static async Task<string?> Room(RavalOptions o, string folder, InstallLog log)
    {
        long needed;
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password ?? ""));
            await c.OpenAsync();
            needed = await BackupService.ExportNeeds(c, CancellationToken.None);
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            log.Warn($"the room the package needs was not checked: {e.Message}");
            return null;
        }
        return BackupService.RoomRefusal(folder, needed, "the package (the database twice and every attachment file)");
    }

    /// <summary>Taking everything away is audited as the page's export is (the sealer chains the row).</summary>
    private static async Task Audit(RavalOptions o, string file, long size, PackageManifest m, InstallLog log)
    {
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password ?? ""));
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                insert into core.audit_log (actor_name, action, object_type, object_id, details)
                values ('raval export', 'backup.exported', 'backup', @id, @details::jsonb)
                """, c);
            cmd.Parameters.AddWithValue("id", Uuid7.New().ToString());
            cmd.Parameters.AddWithValue("details", System.Text.Json.JsonSerializer.Serialize(new
            {
                file, size, blobs = m.Blobs.Count, missing = m.Blobs.Missing, keyId = m.KeyId, machine = Environment.MachineName, cli = true,
            }, Json.Options));
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException) { log.Warn($"the export was not audited: {e.Message}"); }
    }
}
