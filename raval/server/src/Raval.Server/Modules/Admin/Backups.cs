using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>
/// Backups: a custom-format dump of the database (pg_dump -Fc from raval.json db.pgBinDir, else pg_dump on PATH,
/// password through PGPASSWORD) plus an add-only mirror of the content-addressed file store, a manifest per dump,
/// retention of old dumps (BackupSettings.KeepDays, the newest good one always stays) and a status row per run.
/// Restore is the installer's `raval restore &lt;file&gt;` (it stops the service). A dump holds the stored secrets
/// encrypted and never the master key: the manifest and the row name the key (<see cref="MasterKeyEscrow.KeyIdOf"/>),
/// and on other hardware the restore needs that key's escrow (<see cref="KeyEscrowService"/>).
/// The folder is raval.json's (<see cref="FolderOf"/>), and a row of <c>core.backups</c> stands for no more than its file's
/// name in it (<see cref="FileOf"/>): the rows are the database's, which a restored package wrote.
/// </summary>
public sealed partial class BackupService(Db db, RavalOptions options, SettingsService settings, AuditService audit, PrincipalDirectory directory,
    IServiceScopeFactory scopes, ILogger<BackupService> log)
{
    /// <summary>
    /// The backups folder, in full: raval.json's paths.backups (<see cref="RavalOptions.BackupsDir"/>; by default «backups» in
    /// the data folder, a folder given relative read from the server's working folder as the dumps and exports are written
    /// there). Machine configuration, never a setting of the database: a folder the database named would have the service
    /// write, list and delete files wherever a restored package (or the application's own account) chose, and touch a
    /// network share with the service's Windows credentials. A network share belongs in raval.json. A folder an earlier
    /// version kept in the backup settings is no longer used (<see cref="BackupFolderConfig"/>).
    /// </summary>
    public static string FolderOf(RavalOptions o) => Path.GetFullPath(o.BackupsDir);

    /// <inheritdoc cref="FolderOf"/>
    public string Folder() => FolderOf(options);

    /// <summary>
    /// The file a row of <c>core.backups</c> stands for, in <paramref name="folder"/> (<see cref="Folder"/>), or null: its
    /// name must be one a nightly dump (<see cref="DumpName"/>) or an export (<see cref="ExportService.FileName"/>) is written
    /// as — a name alone, so no folder, drive, share, device, stream, short name or climb out — and the folder is the one
    /// this server writes to, never the one the row names. The row is the database's, which a restored package wrote: it
    /// may only point at a dump or an export of this server's backups folder.
    /// </summary>
    public static string? FileOf(string folder, string? fileName) =>
        fileName is not null && (DumpName().IsMatch(fileName) || ExportService.IsExportName(fileName)) ? Path.Combine(folder, fileName) : null;

    /// <summary>The name of a nightly or manual dump: raval-&lt;jalali date&gt;-&lt;Tehran time&gt;.dump (<see cref="Run"/>).</summary>
    [System.Text.RegularExpressions.GeneratedRegex(@"\Araval-[0-9]{8}-[0-9]{6}\.dump\z")]
    private static partial System.Text.RegularExpressions.Regex DumpName();

    public static string PgDumpPath(RavalOptions o) =>
        string.IsNullOrWhiteSpace(o.Db.PgBinDir) ? "pg_dump" : Path.Combine(o.Db.PgBinDir!, OperatingSystem.IsWindows() ? "pg_dump.exe" : "pg_dump");

    public async Task<JsonObject> Run(string kind, Guid? by, Guid? jobId, CancellationToken ct)
    {
        var s = await settings.Get<BackupSettings>(ct);
        var folder = Folder();
        Directory.CreateDirectory(folder);
        var id = Uuid7.New();
        var local = Jalali.ToTehran(DateTime.UtcNow);
        var (jy, jm, jd) = Jalali.Parts(DateTime.UtcNow);
        var name = $"raval-{jy:0000}{jm:00}{jd:00}-{local:HHmmss}.dump";
        var path = Path.Combine(folder, name);
        var partial = path + ".partial";
        var keyId = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
        await db.Exec("""
            insert into core.backups (id, kind, status, file_name, directory, created_by, job_id, key_id)
            values (@id, @kind, 'running', @name, @folder, @by, @jobId, @keyId)
            """, new { id, kind, name, folder, by, jobId, keyId }, ct);
        var sw = Stopwatch.StartNew();
        // the dump once it has its name: a run that fails after it takes it (and its manifest) away with it
        var named = false;
        long size;
        int copied;
        // the room left on the folder's disk, watched while the run writes: the check before it is an estimate. Watched once
        // the check passed, so a disk already short is refused with the check's reason (nothing written, the folder an
        // earlier version kept), never as a run stopped while writing
        RoomWatch? watch = null;
        try
        {
            TableData tables;
            // the room and the tables' sizes read a lock of each table (pg_table_size), as the dump does: without the job's
            // lock timeout they wait as the dump would for a VACUUM FULL or an ALTER TABLE, not fail the backup it would make
            using (DbLimits.For(DbPath.Maintenance))
            {
                await EnsureRoom(folder, ct);
                // the tables' data as the dump begins, which the next one's room is scaled by (DumpEstimate)
                tables = await db.Use(c => Tables(c, ct), ct);
            }
            watch = Watch(folder, "پشتیبان و رونوشت پیوست‌ها", ct);
            await Dump(partial, watch.Token);
            watch.Check();
            File.Move(partial, path, overwrite: true);
            named = true;
            size = new FileInfo(path).Length;
            (copied, var bytes, var total) = MirrorBlobs(Path.Combine(folder, "blobs"), watch, watch.Token);
            watch.Check();
            watch.Dispose();
            var manifest = new JsonObject
            {
                ["app"] = AppInfo.NameEn, ["version"] = AppInfo.Version, ["database"] = options.Db.Database, ["file"] = name, ["size"] = size,
                ["createdAt"] = DateTime.UtcNow.ToString("O"), ["jalali"] = Jalali.Format(DateTime.UtcNow, true), ["blobs"] = total, ["kind"] = kind,
                // the master key its stored secrets need: `raval restore` compares it with the server's and with an escrow's
                ["keyId"] = keyId,
                ["restore"] = $"raval restore \"{path}\"",
            };
            await File.WriteAllTextAsync(Path.ChangeExtension(path, ".json"), manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), ct);
            await db.Exec("""
                update core.backups set status = 'ok', finished_at = now(), size_bytes = @size, blobs_copied = @copied, blobs_bytes = @bytes, duration_ms = @ms where id = @id;
                """ + MeasuredSql, new
            {
                id, size, copied, bytes, ms = (int)sw.ElapsedMilliseconds, measure = Uuid7.New(), source = kind, dump = size, tables = tables.Total,
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Discard(partial, named ? path : null);
            // stopped because the disk filled up meanwhile (RoomWatch): said as such, whatever the cancellation said
            var reason = watch is { RanOut: true } ? watch.Message : e.Message;
            var error = reason.Length > 2000 ? reason[^2000..] : reason;
            await db.Exec("update core.backups set status = 'failed', finished_at = now(), error = @error, duration_ms = @ms where id = @id",
                new { id, error, ms = (int)sw.ElapsedMilliseconds }, CancellationToken.None);
            await audit.Log(UserContext.System(), "backup.failed", "backup", id.ToString(), new { error, kind }, ct: CancellationToken.None);
            await Alert(error, CancellationToken.None);
            throw new BackupFailedException(error, e);
        }
        catch (OperationCanceledException)
        {
            Discard(partial, named ? path : null);
            await db.Exec("update core.backups set status = 'failed', finished_at = now(), error = 'لغو شد.' where id = @id", new { id }, CancellationToken.None);
            throw;
        }
        finally
        {
            watch?.Dispose();
        }
        // the backup is made and recorded: what follows (retention, the sweep, the audit row) never fails it (Housekeep)
        var ms = sw.ElapsedMilliseconds;
        var removed = await Housekeep(s, folder, id, ct);
        await Completed("backup.completed", id, new { name, size, copied, kind, by, removed });
        return new JsonObject { ["id"] = id.ToString(), ["file"] = name, ["size"] = size, ["blobsCopied"] = copied, ["removed"] = removed, ["ms"] = ms };
    }

    /// <summary>
    /// What follows a backup or an export once it is made and its row says so: retention (<see cref="Prune"/>, which never
    /// takes the last earlier good one with it) and the sweep of what crashes left. Nothing of it fails the run: the run's
    /// file is whole and recorded, and taking it away because an old file or a folder could not be looked at (a folder
    /// locked to administrators, a share's snapshots, a volume's system folder) would leave the server without a backup
    /// once its days pass — so whatever goes wrong is logged and the next run tries again.
    /// </summary>
    internal async Task<int> Housekeep(BackupSettings s, string folder, Guid current, CancellationToken ct)
    {
        try { return await Prune(s, folder, ct, current); }
        catch (Exception e)
        {
            log.LogWarning(e, "the retention of the backups folder {Folder} did not finish; the backup it follows is kept", folder);
            return 0;
        }
    }

    /// <summary>The audit row of a backup or an export made: written whatever became of the run's token, and logged rather
    /// than thrown when it cannot be (the file is made and its row says so).</summary>
    internal async Task Completed(string action, Guid id, object details)
    {
        try { await audit.Log(UserContext.System(), action, "backup", id.ToString(), details, ct: CancellationToken.None); }
        catch (Exception e) { log.LogWarning(e, "the audit row {Action} of backup {Id} was not written", action, id); }
    }

    /// <summary>What a failed run wrote: its partial dump, and its dump and manifest once named — a failed row stands for no
    /// file, and the retention removes only successful ones.</summary>
    private void Discard(string partial, string? named)
    {
        try { if (File.Exists(partial)) File.Delete(partial); } catch (Exception e) { log.LogWarning(e, "could not remove {File}", partial); }
        try { DeleteFile(named); } catch (Exception e) { log.LogWarning(e, "could not remove the dump {File} of a failed backup", named); }
    }

    private async Task Dump(string file, CancellationToken ct)
    {
        var o = options.Db;
        var (host, port) = o.SessionAddress();
        var psi = new ProcessStartInfo(PgDumpPath(options))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
        };
        foreach (var a in new[] { "--format=custom", "--compress=6", "--no-password", "--host", host, "--port", port.ToString(CultureInfo.InvariantCulture), "--username", o.Username,
                     "--dbname", o.Database, "--file", file })
            psi.ArgumentList.Add(a);
        psi.Environment["PGPASSWORD"] = o.Password ?? "";
        psi.Environment["PGCONNECT_TIMEOUT"] = "15";
        psi.Environment["PGAPPNAME"] = "raval-backup";
        Process process;
        try { process = Process.Start(psi) ?? throw new InvalidOperationException("pg_dump اجرا نشد."); }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException($"pg_dump پیدا نشد ({psi.FileName}); مسیر db.pgBinDir را در raval.json تنظیم کنید.", e);
        }
        using (process)
        {
            var stderr = process.StandardError.ReadToEndAsync(ct);
            _ = process.StandardOutput.ReadToEndAsync(ct);
            try { await process.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                // gone before the run takes its partial dump away: Windows keeps a dying program's files open, and refuses
                // to delete them meanwhile
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(TimeSpan.FromSeconds(10));
                }
                catch { }
                throw;
            }
            var err = (await stderr).Trim();
            if (process.ExitCode != 0) throw new InvalidOperationException($"pg_dump با کد {process.ExitCode} پایان یافت: {err}");
            if (!File.Exists(file) || new FileInfo(file).Length == 0) throw new InvalidOperationException("فایل پشتیبان ساخته نشد.");
        }
    }

    /// <summary>What a backup leaves free on its folder's disk at least: under 2 GB the health page calls a disk critical, and
    /// the backups folder is in the data folder unless raval.json says otherwise — on the disk of the attachments, and often
    /// of the database.</summary>
    internal const long MinFreeLeft = 2L << 30;

    /// <summary>The free and total bytes of the disk a folder is on, or null (<see cref="HealthRules.Volume"/>).</summary>
    internal Func<string, (long Free, long Total)?> VolumeOf { get; set; } = HealthRules.Volume;

    /// <summary>
    /// Refuses, before anything is written, a backup that would leave less than <see cref="MinFreeLeft"/> free on its folder's
    /// disk: the dump (<see cref="DumpEstimate"/>) and the attachment files the mirror lacks. An install upgraded from a
    /// version that kept its backups folder in the settings (on another disk, often) writes them in raval.json's folder — the
    /// data folder's by default — and its first backup copies every attachment there; the refusal names the folder no longer
    /// used. A disk whose room cannot be read is not checked.
    /// </summary>
    private async Task EnsureRoom(string folder, CancellationToken ct)
    {
        if (VolumeOf(folder) is not { } volume) return;
        var dump = await db.Use(c => DumpEstimate(c, ct), ct);
        var needed = dump + Store(Path.Combine(folder, "blobs"), ct).Where(f => f.Lacking).Sum(f => f.Length);
        await Refuse(folder, volume, needed, "پشتیبان و رونوشت پیوست‌ها", ct);
    }

    /// <summary>
    /// Refuses, before anything is written, a full export (<see cref="ExportService"/>) that would leave less than
    /// <see cref="MinFreeLeft"/> free on the backups folder's disk (<see cref="ExportNeeds"/>). A disk whose room cannot be
    /// read is not checked.
    /// </summary>
    internal async Task EnsureExportRoom(string folder, CancellationToken ct)
    {
        if (VolumeOf(folder) is not { } volume) return;
        await Refuse(folder, volume, await db.Use(c => ExportNeeds(c, ct), ct), "خروجی کامل (پایگاه داده و همهٔ فایل‌های پیوست)", ct);
    }

    /// <summary>
    /// The size the next dump of the database is taken as. The newest dump written — a nightly or manual backup's, a full
    /// export's, `raval backup`'s, `raval export`'s or the one `raval setup` takes before an upgrade (<c>core.dump_sizes</c>,
    /// migration 0510) — scaled by how much the tables' data has grown since it was taken (<see cref="Scaled"/>, never less
    /// than it): a size measured in the first week of an installation whose nightly backups were then switched off is not
    /// the size of a dump two years later. Before any — an install upgraded from a version without the measures, a restore
    /// of a database from before them — the newest good nightly or manual backup of the last
    /// <see cref="RecentBackupDays"/> days (its dump, as its row says), and only without one <see cref="FirstDump"/>: two or
    /// three times what pg_dump writes, it refused on a disk the backups of the nights before fitted, and a refused backup
    /// measures nothing. An estimate either way: the run watches its disk as it writes (<see cref="RoomWatch"/>). Reads a
    /// database of any version (<c>raval setup</c> asks before it migrates one).
    /// </summary>
    internal static async Task<long> DumpEstimate(NpgsqlConnection c, CancellationToken ct) => (await NextDump(c, ct)).Bytes;

    /// <summary>The next dump's size as <see cref="DumpEstimate"/> takes it, and whether a dump written stands for it
    /// (<see cref="DumpSize.Measured"/>: the newest measure, or a good backup of the last <see cref="RecentBackupDays"/> days)
    /// or only the tables' data (<see cref="FirstDump"/>, two or three times what pg_dump writes).</summary>
    internal static async Task<DumpSize> NextDump(NpgsqlConnection c, CancellationToken ct)
    {
        var now = await Tables(c, ct);
        var (measures, rows) = await c.QuerySingleAsync<(bool, bool)>(new CommandDefinition(
            "select to_regclass('core.dump_sizes') is not null, to_regclass('core.backups') is not null", cancellationToken: ct));
        if (measures)
        {
            var last = await c.QueryFirstOrDefaultAsync<(long Dump, long Tables)>(new CommandDefinition(
                "select dump_bytes, table_bytes from core.dump_sizes order by measured_at desc, id desc limit 1", cancellationToken: ct));
            if (last.Dump > 0) return new(Scaled(last.Dump, last.Tables, now.Total), true);
        }
        if (rows && await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
                select size_bytes from core.backups
                where kind in ('scheduled', 'manual') and status = 'ok' and size_bytes > 0
                  and finished_at > now() - make_interval(days => @days)
                order by finished_at desc, id desc limit 1
                """, new { days = RecentBackupDays }, cancellationToken: ct)) is { } recent)
            return new(recent, true);
        return new(FirstDump(now), false);
    }

    /// <summary>The next dump's size (<see cref="NextDump"/>): <paramref name="Measured"/> when a dump written stands for it,
    /// not only the tables' data.</summary>
    internal readonly record struct DumpSize(long Bytes, bool Measured);

    /// <summary>How old a backup may be to stand for the dump when none was measured (<see cref="DumpEstimate"/>): a week,
    /// in which the tables hardly grow, while the nightly backups write one a night.</summary>
    internal const int RecentBackupDays = 7;

    /// <summary>A dump of <paramref name="dump"/> bytes taken when the tables held <paramref name="then"/> bytes, as large as
    /// it would be with <paramref name="now"/>: in proportion, never smaller (nor past what the room's sums can hold).</summary>
    internal static long Scaled(long dump, long then, long now)
    {
        if (then <= 0 || now <= then) return dump;
        var scaled = Math.Ceiling((decimal)dump * now / then);
        return scaled >= long.MaxValue / 4 ? long.MaxValue / 4 : (long)scaled;
    }

    /// <summary>The dump of a database no dump was measured of: a third of the tables' data — pg_dump compresses Raval's rows
    /// (JSON, Persian text, numbers, hashes) to a fifth or a quarter of the pages they take — and the tables of embeddings
    /// whole, which hardly compress.</summary>
    internal static long FirstDump(TableData tables) => tables.Data / 3 + tables.Embeddings;

    /// <summary>The data of the database's tables (their pages without indexes, TOAST included: pg_table_size), apart for the
    /// tables with embeddings (a vector column).</summary>
    internal readonly record struct TableData(long Data, long Embeddings)
    {
        public long Total => Data + Embeddings;
    }

    /// <inheritdoc cref="TableData"/>
    internal static async Task<TableData> Tables(NpgsqlConnection c, CancellationToken ct)
    {
        var (data, embeddings) = await c.QuerySingleAsync<(long, long)>(new CommandDefinition("""
            select coalesce(sum(s.bytes) filter (where not s.embeddings), 0)::bigint, coalesce(sum(s.bytes) filter (where s.embeddings), 0)::bigint
            from (
              select pg_table_size(c.oid) as bytes,
                     exists (select 1 from pg_attribute a join pg_type t on t.oid = a.atttypid
                             where a.attrelid = c.oid and a.attnum > 0 and not a.attisdropped and t.typname in ('vector', 'halfvec', 'sparsevec')) as embeddings
              from pg_class c join pg_namespace n on n.oid = c.relnamespace
              where c.relkind in ('r', 'm') and n.nspname <> 'information_schema' and n.nspname not like 'pg\_%'
            ) s
            """, cancellationToken: ct));
        return new(data, embeddings);
    }

    /// <summary>
    /// Records a dump written (<c>@measure</c> a new id, <c>@source</c> what wrote it, <c>@dump</c> its bytes, <c>@tables</c>
    /// the tables' data as it began: <see cref="Tables"/>), keeping the newest ten: what <see cref="DumpEstimate"/> scales.
    /// </summary>
    internal const string MeasuredSql = """
        insert into core.dump_sizes (id, source, dump_bytes, table_bytes) values (@measure, @source, @dump, @tables);
        delete from core.dump_sizes where id not in (select id from core.dump_sizes order by measured_at desc, id desc limit 10);
        """;

    /// <summary>The watch of the room a run leaves on the disk of <paramref name="folder"/> while it writes
    /// (<see cref="RoomWatch"/>, measured as <see cref="VolumeOf"/>), and what the run fails with when it runs out.</summary>
    internal RoomWatch Watch(string folder, string what, CancellationToken ct) => new(folder, VolumeOf,
        $"فضای آزاد دیسک پوشهٔ پشتیبان ({folder}) هنگام نوشتن {what} به کمتر از {PersianText.ToPersianDigits((MinFreeLeft >> 30).ToString(System.Globalization.CultureInfo.InvariantCulture))} گیگابایت رسید؛ "
        + "روال آن را متوقف کرد و آنچه نوشته بود پاک کرد. پوشهٔ paths.backups در raval.json را روی دیسکی با فضای کافی بگذارید و سرویس را دوباره راه‌اندازی کنید، "
        + "یا روی این دیسک جا باز کنید.", ct);

    /// <summary>What a full export takes on its disk: the package — the dump (<see cref="DumpEstimate"/>) and every attachment
    /// file the database names — and, while it is written, the dump beside it once more.</summary>
    internal static async Task<long> ExportNeeds(NpgsqlConnection c, CancellationToken ct)
    {
        var dump = await DumpEstimate(c, ct);
        var blobs = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            select coalesce(sum(size), 0)::bigint from (select max(size) as size from core.blobs where storage_path is not null group by storage_path) x
            """, cancellationToken: ct));
        return 2 * dump + blobs;
    }

    /// <summary>
    /// The refusal of `raval export` or `raval backup` (the command line's English) when <paramref name="needed"/> bytes would
    /// leave less than <see cref="MinFreeLeft"/> free on the disk of <paramref name="folder"/> — the volume it is on, as
    /// <paramref name="measure"/> reads it (<see cref="Volumes"/>, as the Operations page measures it) — or null; a disk whose
    /// room cannot be read is not checked.
    /// </summary>
    internal static string? RoomRefusal(string folder, Func<string, (long Free, long Total)?> measure, long needed, string what, string? advice = null)
    {
        if (measure(folder) is not { } volume) return null;
        if (volume.Free - needed >= MinFreeLeft) return null;
        static string Gb(long bytes) => (Math.Max(0, bytes) / 1073741824.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
        return $"not enough room on the disk of {folder}: " +
               (needed > 0 ? $"{what} takes about {Gb(needed)} GB and {Gb(volume.Free)} GB are free; " : $"{Gb(volume.Free)} GB are free before {what} is written; ") +
               $"Raval leaves at least {Gb(MinFreeLeft)} GB free on that disk (the database and the attachments are often on it). Nothing was written. " +
               (advice ?? "Give --out on a disk with room, free some room, or give --force to pass over this estimate (the disk is still watched while it is " +
                   $"written, and the run stopped before less than {Gb(MinFreeLeft)} GB is left).");
    }

    /// <summary>Throws, naming the folder and what to do, when <paramref name="needed"/> bytes would leave less than
    /// <see cref="MinFreeLeft"/> free.</summary>
    private async Task Refuse(string folder, (long Free, long Total) volume, long needed, string what, CancellationToken ct)
    {
        if (volume.Free - needed >= MinFreeLeft) return;
        static string Gb(long bytes) =>
            PersianText.ToPersianDigits((Math.Max(0, bytes) / 1073741824.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture));
        var earlier = await BackupFolderConfig.Earlier(db, ct);
        throw new InvalidOperationException(
            $"فضای دیسک پوشهٔ پشتیبان ({folder}) کافی نیست: {what} حدود {Gb(needed)} گیگابایت می‌گیرد و {Gb(volume.Free)} گیگابایت آزاد است "
            + $"و روال کمتر از {Gb(MinFreeLeft)} گیگابایت آزاد روی آن دیسک باقی نمی‌گذارد؛ چیزی نوشته نشد. "
            + (earlier is not null && !BackupFolderConfig.Same(earlier, folder)
                ? $"پوشهٔ «{earlier}» که در تنظیمات نسخهٔ پیشین مانده دیگر به کار نمی‌رود: اگر پشتیبان‌ها باید آن‌جا باشند، آن را در paths.backups در raval.json بنویسید و سرویس را دوباره راه‌اندازی کنید."
                : "پوشهٔ paths.backups در raval.json را روی دیسکی با فضای کافی بگذارید و سرویس را دوباره راه‌اندازی کنید، یا روی این دیسک جا باز کنید."));
    }

    /// <summary>The attachment store's files with where the mirror keeps each, and whether it lacks it (content-addressed: a
    /// file never changes once written, so one of the same length is the same).</summary>
    private IEnumerable<(string From, string To, long Length, bool Lacking)> Store(string target, CancellationToken ct)
    {
        var source = options.BlobsDir;
        if (!Directory.Exists(source)) yield break;
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var dest = Path.Combine(target, Path.GetRelativePath(source, file));
            var length = new FileInfo(file).Length;
            yield return (file, dest, length, !(File.Exists(dest) && new FileInfo(dest).Length == length));
        }
    }

    /// <summary>Copies files the mirror does not have yet, each once the watch of the disk (<see cref="RoomWatch.Reserve"/>)
    /// let it: a copy runs at the speed of the page cache, faster than the watch's rounds.</summary>
    private (int Copied, long Bytes, int Total) MirrorBlobs(string target, RoomWatch watch, CancellationToken ct)
    {
        int copied = 0, total = 0;
        long bytes = 0;
        foreach (var (from, dest, length, lacking) in Store(target, ct))
        {
            total++;
            if (!lacking) continue;
            watch.Reserve(length);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            try
            {
                File.Copy(from, dest + ".partial", overwrite: true);
                File.Move(dest + ".partial", dest, overwrite: true);
            }
            catch
            {
                try { File.Delete(dest + ".partial"); } catch (Exception e) { log.LogWarning(e, "could not remove {File}", dest + ".partial"); }
                throw;
            }
            copied++;
            bytes += length;
        }
        return (copied, bytes, total);
    }

    /// <summary>Removes dumps and full exports (<see cref="ExportService"/>) older than KeepDays; the newest successful dump
    /// and the newest export always stay (each kind its own: an export never pushes out the last dump, nor a dump the
    /// last export). Of dumps, the newest other than <paramref name="current"/>, the backup that prunes: until another
    /// backup succeeds, the last earlier good dump stays beside the one just written. Not of exports: a package holds the
    /// whole database and every attachment, so an export past its days goes once a newer one is made — two of them would
    /// leave the next export no room. Then the partial files crashes left go (<see cref="SweepStrays"/>).</summary>
    internal async Task<int> Prune(BackupSettings s, string folder, CancellationToken ct, Guid? current = null)
    {
        if (s.KeepDays <= 0) return 0;
        var newest = (await db.Query<Guid>("""
            select distinct on (kind = 'export') id from core.backups where status = 'ok' and (kind = 'export' or id is distinct from @current)
            order by kind = 'export', started_at desc, id desc
            """, new { current }, ct)).ToArray();
        var old = (await db.Query<(Guid Id, string? FileName)>("""
            select id, file_name from core.backups
            where status = 'ok' and started_at < now() - make_interval(days => @days) and id <> all(@newest) and id is distinct from @current
            """, new { days = s.KeepDays, newest, current }, ct)).ToList();
        var removed = 0;
        foreach (var b in old)
        {
            try
            {
                // the row's file in this server's folder, and nothing else (FileOf): a row that names another file is
                // marked deleted with no file touched
                DeleteFile(FileOf(folder, b.FileName));
                await db.Exec("update core.backups set status = 'deleted' where id = @id", new { id = b.Id }, ct);
                removed++;
            }
            catch (Exception e) { log.LogWarning(e, "could not remove old backup {File}", b.FileName); }
        }
        SweepStrays(folder);
        return removed;
    }

    /// <summary>
    /// What a crash left a day ago or more, of what this server writes in its backups folder: in the folder itself the
    /// partial dumps and exports and an export's dump written beside its package, by the names it writes them under
    /// (<see cref="Stray"/>), and partial copies of the mirror's files (<c>blobs/**</c>, the mirror being the server's
    /// alone). Nothing else is touched — not another program's or an administrator's <c>*.partial</c> in the folder (a
    /// disk's root or a share other systems write to), not a <c>raval backup</c> folder an administrator keeps there
    /// (locked to administrators), the upgrades' or the audit archive's folders, nor a link or junction to elsewhere — and
    /// a folder that cannot be read is passed over: the sweep never throws.
    /// </summary>
    private void SweepStrays(string folder)
    {
        var cutoff = DateTime.UtcNow.AddDays(-1);
        Sweep(folder, "*", recurse: false, Stray);
        var mirror = Path.Combine(folder, "blobs");
        if (Directory.Exists(mirror)) Sweep(mirror, "*.partial", recurse: true, _ => true);

        void Sweep(string root, string pattern, bool recurse, Func<string, bool> ours)
        {
            // links and junctions are not followed (they lead out of the folder), and a folder the service may not list
            // is skipped instead of ending the sweep
            var options = new EnumerationOptions { RecurseSubdirectories = recurse, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            try
            {
                foreach (var stray in Directory.EnumerateFiles(root, pattern, options))
                    try { if (ours(Path.GetFileName(stray)) && File.GetLastWriteTimeUtc(stray) < cutoff) File.Delete(stray); }
                    catch (Exception e) { log.LogDebug(e, "could not remove the partial file {File}", stray); }
            }
            catch (Exception e) { log.LogWarning(e, "could not look through {Folder} for partial files", root); }
        }
    }

    /// <summary>A name the server writes a file under in its backups folder until the file is whole: a dump's
    /// (<c>raval-&lt;date&gt;-&lt;time&gt;.dump.partial</c>), an export's package
    /// (<c>raval-export-&lt;date&gt;-&lt;time&gt;.ravbak.partial</c>) and the dump written beside it
    /// (<c>.raval-export-&lt;date&gt;-&lt;time&gt;.ravbak.&lt;32 hex digits&gt;.dump</c>, <see cref="BackupPackage.Write"/>).</summary>
    internal static bool Stray(string name) => StrayName().IsMatch(name);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"\A(?:raval-[0-9]{8}-[0-9]{6}\.dump\.partial|raval-export-[0-9]{8}-[0-9]{6}\.ravbak\.partial|\.raval-export-[0-9]{8}-[0-9]{6}\.ravbak\.[0-9a-f]{32}\.dump)\z")]
    private static partial System.Text.RegularExpressions.Regex StrayName();

    private async Task Alert(string error, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
            var people = await directory.GlobalHolders(Perm.ManageBackups, 20, ct);
            await db.Tx(async (c, tx) =>
            {
                foreach (var u in people)
                    await notifier.Add(tx, Notice.Of(u, "backup.failed", "پشتیبان‌گیری ناموفق بود", error.Length > 300 ? error[..300] : error, "/admin/ops?tab=backup"), ct);
            }, ct);
            await notifier.Flush();
        }
        catch (Exception e) { log.LogWarning(e, "backup alert failed"); }
    }

    /// <summary>A dump or an export (<see cref="FileOf"/>) and the manifest beside it.</summary>
    private static void DeleteFile(string? file)
    {
        if (file is null) return;
        if (File.Exists(file)) File.Delete(file);
        var manifest = Path.ChangeExtension(file, ".json");
        if (File.Exists(manifest)) File.Delete(manifest);
    }

    public async Task Delete(UserContext who, Guid id, CancellationToken ct)
    {
        var b = await db.One<(Guid Id, string? FileName, string Status)>("select id, file_name, status from core.backups where id = @id", new { id }, ct);
        if (b.Id == Guid.Empty) throw ApiException.NotFound();
        if (b.Status == "running") throw ApiException.Conflict("این پشتیبان در حال ساخت است.");
        DeleteFile(FileOf(Folder(), b.FileName));
        await db.Exec("update core.backups set status = 'deleted' where id = @id", new { id }, ct);
        await audit.Log(who, "backup.deleted", "backup", id.ToString(), new { b.FileName }, ct: ct);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/backups", "admin");
        g.MapGet("/", async (UserContext who, AccessService access, Db db, BackupService backups, RavalOptions options, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageBackups, Perm.ViewSystemHealth);
            var folder = backups.Folder();
            var items = await db.Rows("""
                select b.id, b.kind, b.status, b.started_at, b.finished_at, b.file_name, b.directory, b.size_bytes, b.blobs_copied, b.blobs_bytes, b.duration_ms,
                       b.error, u.display_name as created_by_name
                from core.backups b left join iam.users u on u.id = b.created_by order by b.started_at desc, b.id desc limit 200
                """, ct: ct);
            foreach (var i in items)
                i["exists"] = FileOf(folder, i["fileName"]?.GetValue<string>()) is { } f && File.Exists(f);
            long? free = null;
            try { Directory.CreateDirectory(folder); free = Volumes.Measure(folder).Free; } catch { }
            // the key the backups need on other hardware, and whether it has an escrow
            var keyId = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
            var keyEscrowed = keyId is not null && await db.Scalar<bool>("select exists(select 1 from core.key_escrows where key_id = @keyId)", new { keyId }, ct);
            // the folder an earlier version kept in the backup settings, no longer used (shown until the section is saved)
            var earlierFolder = await BackupFolderConfig.Earlier(db, ct);
            return Results.Ok(new { folder, earlierFolder, machine = Environment.MachineName, freeBytes = free, pgDump = PgDumpPath(options), keyId, keyEscrowed, items });
        });
        g.MapPost("/run", async (UserContext who, AccessService access, JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageBackups, ct);
            var job = await queue.Enqueue(Lanes.System, BackupJob.KindName, new { manual = true, by = who.Id },
                new EnqueueOptions(Priority: 10, OwnerId: who.Id, DedupeKey: "backup-manual", MaxAttempts: 1), ct: ct);
            await audit.Log(who, "backup.requested", "backup", job.ToString(), ct: ct);
            return Results.Ok(new { jobId = job });
        });
        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, AccessService access, BackupService backups, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageBackups, ct);
            await backups.Delete(who, id, ct);
            return Results.Ok(new { ok = true });
        });
    }
}

public sealed class BackupFailedException(string message, Exception inner) : Exception(message, inner);

/// <summary>Nightly at BackupSettings.At (Tehran time) and on demand ("back up now").</summary>
public sealed class BackupJob(BackupService backups, SettingsService settings, Db db) : IJobHandler
{
    public const string KindName = "admin.backup";
    public string Kind => KindName;
    public string Lane => Lanes.System;
    /// <summary>A large database and the first copy of the files to a network share take hours.</summary>
    public TimeSpan? TimeLimit => TimeSpan.FromHours(12);
    /// <summary>Who asked and what was written: the operator's own data.</summary>
    public IReadOnlyCollection<string> ShownFields => [JobData.All];

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var manual = job.Get("manual", false);
        if (!manual)
        {
            var s = await settings.Get<BackupSettings>(ct);
            if (!s.Enabled) return JobOutcome.Done(new JsonObject { ["skipped"] = "disabled" });
            // a fresh installation (no accounts yet) has nothing to protect; the next night backs it up
            if (!await db.Scalar<bool>("select exists(select 1 from iam.users where deleted_at is null)", ct: ct))
                return JobOutcome.Done(new JsonObject { ["skipped"] = "empty" });
            // the scheduler catches up a missed night; a recent good backup is enough
            if (await db.Scalar<bool>("select exists(select 1 from core.backups where status = 'ok' and started_at > now() - interval '20 hours')", ct: ct))
                return JobOutcome.Done(new JsonObject { ["skipped"] = "recent" });
        }
        try
        {
            return JobOutcome.Done(await backups.Run(manual ? "manual" : "scheduled", job.Get<Guid?>("by", null), job.Id, ct));
        }
        catch (BackupFailedException e) { return manual ? JobOutcome.Fail(e.Message) : JobOutcome.Retry(e.Message, TimeSpan.FromMinutes(15)); }
    }
}
