using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.HttpResults;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>
/// Who may take the whole server away in one file or put one in its place: a system administrator who manages the
/// backups, in a session of their own. Never an API token (<c>session_required</c>): a package holds everything, and a
/// restore replaces every account and right.
/// </summary>
internal static class PackageRights
{
    public static async Task<SessionUser> Demand(UserContext who, AccessService access, CancellationToken ct)
    {
        var u = who.Require();
        if (u.IsApiToken)
            throw new ApiException(403, "session_required", "خروجی کامل و بازگردانی از فایل فقط در نشست خود شخص انجام می‌شود؛ توکن API این کار را نمی‌کند.");
        await access.DemandGlobal(who, Perm.ManageBackups, ct);
        if (!u.IsSystemAdmin) throw ApiException.Forbidden("خروجی کامل و بازگردانی از فایل فقط از مدیر سامانه برمی‌آید.");
        return u;
    }
}

/// <summary>
/// «خروجی کامل» of the Operations page: the whole server in one package (<see cref="BackupPackage"/>, kind <c>export</c>),
/// written by the job <c>admin.export</c> into the backups folder as <c>raval-export-&lt;jalali&gt;-&lt;time&gt;.ravbak</c>
/// with a row of kind <c>export</c> in <c>core.backups</c>; the person who asked is told when it is ready and downloads it
/// from its row (<c>GET /api/admin/backups/{id}/download</c>, audited <c>backup.downloaded</c>). Old exports go as old
/// dumps do (<see cref="BackupService.Prune"/>), the newest always stays — the one before it goes with it once past its
/// days.
/// </summary>
public sealed partial class ExportService(Db db, RavalOptions options, SettingsService settings, AuditService audit, BackupService backups,
    IServiceScopeFactory scopes, ILogger<ExportService> log)
{
    public const string Kind = "export";

    public static string FileName(DateTime utc)
    {
        var (y, m, d) = Jalali.Parts(utc);
        return $"raval-export-{y:0000}{m:00}{d:00}-{Jalali.ToTehran(utc):HHmmss}{BackupPackage.Extension}";
    }

    public async Task<JsonObject> Run(Guid? by, Guid? jobId, CancellationToken ct)
    {
        var s = await settings.Get<BackupSettings>(ct);
        var folder = backups.Folder();
        Directory.CreateDirectory(folder);
        var id = Uuid7.New();
        var name = FileName(DateTime.UtcNow);
        var path = Path.Combine(folder, name);
        var keyId = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
        await db.Exec("""
            insert into core.backups (id, kind, status, file_name, directory, created_by, job_id, key_id)
            values (@id, 'export', 'running', @name, @folder, @by, @jobId, @keyId)
            """, new { id, name, folder, by, jobId, keyId }, ct);
        var sw = Stopwatch.StartNew();
        // the package once written: a run that fails after it takes it away with it (a failed row stands for no file)
        var written = false;
        long size;
        PackageManifest manifest;
        // the room left on the folder's disk, watched while the package and the dump beside it are written — once the check
        // before it passed, so a disk already short is refused with the check's reason, never as a run stopped while writing
        RoomWatch? watch = null;
        try
        {
            BackupService.TableData tables;
            // read without the job's lock timeout, as the dump waits for a table another transaction locks (BackupService.Run)
            using (DbLimits.For(DbPath.Maintenance))
            {
                await backups.EnsureExportRoom(folder, ct);
                // the tables' data as the dump begins, which the next one's room is scaled by (BackupService.DumpEstimate)
                tables = await db.Use(c => BackupService.Tables(c, ct), ct);
            }
            watch = backups.Watch(folder, "خروجی کامل", ct);
            manifest = await BackupPackage.Write(options, options.Db.Database, options.BlobsDir, path, Kind, watch.Token, watch.Reserve);
            written = true;
            watch.Check();
            watch.Dispose();
            size = new FileInfo(path).Length;
            await db.Exec("""
                update core.backups set status = 'ok', finished_at = now(), size_bytes = @size, blobs_copied = @count, blobs_bytes = @bytes, duration_ms = @ms
                where id = @id;
                """ + BackupService.MeasuredSql, new
            {
                id, size, count = manifest.Blobs.Count, bytes = manifest.Blobs.Bytes, ms = (int)sw.ElapsedMilliseconds,
                measure = Uuid7.New(), source = Kind, dump = manifest.Dump.Bytes, tables = tables.Total,
            }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            if (written) Discard(path);
            // stopped because the disk filled up meanwhile (RoomWatch): said as such, whatever the cancellation said
            var reason = watch is { RanOut: true } ? watch.Message : e.Message;
            var error = reason.Length > 2000 ? reason[^2000..] : reason;
            await db.Exec("update core.backups set status = 'failed', finished_at = now(), error = @error, duration_ms = @ms where id = @id",
                new { id, error, ms = (int)sw.ElapsedMilliseconds }, CancellationToken.None);
            await audit.Log(UserContext.System(), "backup.export_failed", "backup", id.ToString(), new { error, by }, ct: CancellationToken.None);
            if (by is { } asker) await Tell(asker, "خروجی کامل ساخته نشد", error.Length > 300 ? error[..300] : error, CancellationToken.None);
            throw new BackupFailedException(error, e);
        }
        catch (OperationCanceledException)
        {
            if (written) Discard(path);
            await db.Exec("update core.backups set status = 'failed', finished_at = now(), error = 'لغو شد.' where id = @id", new { id }, CancellationToken.None);
            throw;
        }
        finally
        {
            watch?.Dispose();
        }
        // the package is made and recorded: what follows (retention, the sweep, the audit row) never fails it (BackupService.Housekeep)
        var ms = sw.ElapsedMilliseconds;
        var removed = await backups.Housekeep(s, folder, id, ct);
        await backups.Completed("backup.exported", id, new { name, size, blobs = manifest.Blobs.Count, missing = manifest.Blobs.Missing, by, keyId, removed });
        if (by is { } person)
            await Tell(person, "خروجی کامل آماده است", $"فایل {name} ({Size(size)}) آماده است؛ آن را از برگهٔ پشتیبان‌گیری دریافت کنید.", CancellationToken.None);
        return new JsonObject
        {
            ["id"] = id.ToString(), ["file"] = name, ["size"] = size, ["blobs"] = manifest.Blobs.Count, ["missing"] = manifest.Blobs.Missing,
            ["removed"] = removed, ["ms"] = ms,
        };
    }

    private void Discard(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch (Exception e) { log.LogWarning(e, "could not remove the package {File} of a failed export", file); }
    }

    private static string Size(long bytes) => PersianText.ToPersianDigits(bytes >= 1L << 30
        ? (bytes / 1073741824.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " گیگابایت"
        : Math.Max(1, bytes >> 20).ToString(System.Globalization.CultureInfo.InvariantCulture) + " مگابایت");

    private async Task Tell(Guid person, string title, string body, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var notifier = scope.ServiceProvider.GetRequiredService<Notifier>();
            await notifier.Send(Notice.Of(person, "backup.export", title, body, "/admin/ops?tab=backup"), ct);
        }
        catch (Exception e) { log.LogWarning(e, "the export notice was not sent"); }
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/backups", "admin");
        g.MapPost("/export", async (UserContext who, AccessService access, JobQueue queue, AuditService audit, CancellationToken ct) =>
        {
            var u = await PackageRights.Demand(who, access, ct);
            var job = await queue.Enqueue(Lanes.System, ExportJob.KindName, new { by = u.Id },
                new EnqueueOptions(Priority: 10, OwnerId: u.Id, DedupeKey: "backup-export", MaxAttempts: 1, Admit: true), ct: ct);
            await audit.Log(who, "backup.export_requested", "backup", job.ToString(), ct: ct);
            return Results.Ok(new { jobId = job });
        });
        g.MapGet("/{id:guid}/download", async Task<PhysicalFileHttpResult> (Guid id, HttpContext http, UserContext who, AccessService access, Db db,
            AuditService audit, BackupService backups, CancellationToken ct) =>
        {
            var u = await PackageRights.Demand(who, access, ct);
            var b = await db.One<(Guid Id, string Kind, string Status, string? FileName, long? SizeBytes)>(
                "select id, kind, status, file_name, size_bytes from core.backups where id = @id", new { id }, ct);
            if (b.Id == Guid.Empty || b.Kind != Kind) throw ApiException.NotFound("این خروجی پیدا نشد.");
            if (b.Status != "ok") throw ApiException.Conflict("این خروجی آماده نیست.");
            // the row is the database's, which a restored package wrote: only an export file this server could have written
            // (its name), in this server's backups folder (never the folder the row names), of the size the row recorded is
            // served — never another file of the server, nor another export whose name and size the row only guessed
            if (Served(backups.Folder(), b.FileName, b.SizeBytes) is not { } path) throw ApiException.NotFound("فایل این خروجی دیگر در سرور نیست.");
            var size = new FileInfo(path).Length;
            var name = Path.GetFileName(path);
            // decided by what is sent, once the range, If-Range and the preconditions have been applied to the response
            http.Response.OnStarting(() => AuditDownload(http, u, who, audit, db, id, name, size));
            return TypedResults.PhysicalFile(path, "application/octet-stream", name, enableRangeProcessing: true);
        }).RequireRateLimiting(HeavyWork.Files);
    }

    /// <summary>The file of an export row to serve, or null: a name <see cref="FileName"/> writes (nothing but the name), in
    /// <paramref name="folder"/> — this server's backups folder (<see cref="BackupService.Folder"/>, in full also for a data
    /// folder given relative, <c>dev-init --data-dir ./data</c>), never a folder the row names — there now with the size the
    /// row recorded when it was written (<see cref="BackupService.FileOf"/>).</summary>
    internal static string? Served(string folder, string? fileName, long? size)
    {
        if (size is null || !IsExportName(fileName) || BackupService.FileOf(folder, fileName) is not { } path) return null;
        var file = new FileInfo(path);
        return file.Exists && file.Length == size ? path : null;
    }

    /// <summary>A name <see cref="FileName"/> writes: raval-export-&lt;jalali date&gt;-&lt;Tehran time&gt;.ravbak, nothing else.</summary>
    public static bool IsExportName([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? fileName) => fileName is not null && ExportName().IsMatch(fileName);

    [System.Text.RegularExpressions.GeneratedRegex(@"\Araval-export-[0-9]{8}-[0-9]{6}\.ravbak\z")]
    private static partial System.Text.RegularExpressions.Regex ExportName();

    /// <summary>How long a part after the first byte counts as the rest of a download already audited.</summary>
    internal static readonly TimeSpan ResumeWindow = TimeSpan.FromDays(1);

    /// <summary>
    /// A download is audited from the response it gets, never from the Range header asked (a suffix range, several ranges
    /// or an If-Range that does not hold send the whole file): the whole file or a part from its first byte always; a part
    /// after it only when this person has no download of the file from this address within <see cref="ResumeWindow"/> —
    /// then it is the rest of a download resumed, not a way around the audit; nothing for a response that sends none of
    /// the file (304, 412, 416).
    /// </summary>
    private static async Task AuditDownload(HttpContext http, SessionUser u, UserContext who, AuditService audit, Db db, Guid id, string fileName, long size)
    {
        var response = http.Response;
        string? range = null;
        if (response.StatusCode == StatusCodes.Status206PartialContent)
        {
            range = response.Headers.ContentRange.ToString();
            if (response.GetTypedHeaders().ContentRange is { From: > 0 } && await db.Scalar<bool>("""
                    select exists(select 1 from core.audit_log
                                  where object_type = 'backup' and object_id = @oid and action = 'backup.downloaded' and actor_id = @actor
                                    and ip is not distinct from @ip and at > now() - @window)
                    """, new { oid = id.ToString(), actor = u.Id, ip = who.Ip, window = ResumeWindow }, CancellationToken.None))
                return;
        }
        else if (response.StatusCode != StatusCodes.Status200OK) return;
        var asked = http.Request.Headers.Range.ToString();
        await audit.Log(who, "backup.downloaded", "backup", id.ToString(),
            new { fileName, size, range, asked = asked.Length == 0 ? null : asked.Length > 200 ? asked[..200] : asked }, ct: CancellationToken.None);
    }
}

/// <summary>«خروجی کامل» (<see cref="ExportService"/>); one at a time (dedupe key), never retried (a failure is told).</summary>
public sealed class ExportJob(ExportService exports) : IJobHandler
{
    public const string KindName = "admin.export";
    public string Kind => KindName;
    public string Lane => Lanes.System;
    /// <summary>A large database and its files take hours.</summary>
    public TimeSpan? TimeLimit => TimeSpan.FromHours(12);
    /// <summary>Who asked and what was written: the operator's own data.</summary>
    public IReadOnlyCollection<string> ShownFields => [JobData.All];

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        try { return JobOutcome.Done(await exports.Run(job.Get<Guid?>("by", null), job.Id, ct)); }
        catch (BackupFailedException e) { return JobOutcome.Fail(e.Message); }
    }
}
