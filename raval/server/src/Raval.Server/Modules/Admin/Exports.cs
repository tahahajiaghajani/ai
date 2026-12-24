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
/// dumps do (<see cref="BackupService.Prune"/>), the newest always stays.
/// </summary>
public sealed class ExportService(Db db, RavalOptions options, SettingsService settings, AuditService audit, BackupService backups,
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
        var folder = backups.Folder(s);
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
        try
        {
            var manifest = await BackupPackage.Write(options, options.Db.Database, options.BlobsDir, path, Kind, ct);
            var size = new FileInfo(path).Length;
            await db.Exec("""
                update core.backups set status = 'ok', finished_at = now(), size_bytes = @size, blobs_copied = @count, blobs_bytes = @bytes, duration_ms = @ms
                where id = @id
                """, new { id, size, count = manifest.Blobs.Count, bytes = manifest.Blobs.Bytes, ms = (int)sw.ElapsedMilliseconds }, ct);
            var removed = await backups.Prune(s, folder, ct);
            await audit.Log(UserContext.System(), "backup.exported", "backup", id.ToString(),
                new { name, size, blobs = manifest.Blobs.Count, missing = manifest.Blobs.Missing, by, keyId, removed }, ct: ct);
            if (by is { } person)
                await Tell(person, "خروجی کامل آماده است", $"فایل {name} ({Size(size)}) آماده است؛ آن را از برگهٔ پشتیبان‌گیری دریافت کنید.", CancellationToken.None);
            return new JsonObject
            {
                ["id"] = id.ToString(), ["file"] = name, ["size"] = size, ["blobs"] = manifest.Blobs.Count, ["missing"] = manifest.Blobs.Missing,
                ["removed"] = removed, ["ms"] = sw.ElapsedMilliseconds,
            };
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var error = e.Message.Length > 2000 ? e.Message[^2000..] : e.Message;
            await db.Exec("update core.backups set status = 'failed', finished_at = now(), error = @error, duration_ms = @ms where id = @id",
                new { id, error, ms = (int)sw.ElapsedMilliseconds }, CancellationToken.None);
            await audit.Log(UserContext.System(), "backup.export_failed", "backup", id.ToString(), new { error, by }, ct: CancellationToken.None);
            if (by is { } person) await Tell(person, "خروجی کامل ساخته نشد", error.Length > 300 ? error[..300] : error, CancellationToken.None);
            throw new BackupFailedException(error, e);
        }
        catch (OperationCanceledException)
        {
            await db.Exec("update core.backups set status = 'failed', finished_at = now(), error = 'لغو شد.' where id = @id", new { id }, CancellationToken.None);
            throw;
        }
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
        g.MapGet("/{id:guid}/download", async Task<Results<PhysicalFileHttpResult, NotFound>> (Guid id, HttpContext http, UserContext who, AccessService access, Db db,
            AuditService audit, CancellationToken ct) =>
        {
            await PackageRights.Demand(who, access, ct);
            var b = await db.One<(Guid Id, string Kind, string Status, string? Directory, string? FileName)>(
                "select id, kind, status, directory, file_name from core.backups where id = @id", new { id }, ct);
            if (b.Id == Guid.Empty || b.Kind != Kind) throw ApiException.NotFound("این خروجی پیدا نشد.");
            if (b.Status != "ok") throw ApiException.Conflict("این خروجی آماده نیست.");
            var path = Path.Combine(b.Directory ?? "", b.FileName ?? "");
            if (b.FileName is null || !File.Exists(path)) throw ApiException.NotFound("فایل این خروجی دیگر در سرور نیست.");
            // a download resumed from the middle (a range after the start) is the same download
            var range = http.Request.Headers.Range.ToString();
            if (range.Length == 0 || range.StartsWith("bytes=0-", StringComparison.Ordinal))
                await audit.Log(who, "backup.downloaded", "backup", id.ToString(), new { b.FileName, size = new FileInfo(path).Length }, ct: ct);
            return TypedResults.PhysicalFile(path, "application/octet-stream", b.FileName, enableRangeProcessing: true);
        }).RequireRateLimiting(HeavyWork.Files);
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
