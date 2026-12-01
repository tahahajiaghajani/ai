using System.Diagnostics;
using System.Security.Cryptography;
using Dapper;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Core.Storage;

public sealed class BlobInfo
{
    public Guid Id { get; set; }
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";
    public string FileName { get; set; } = "";
    public string StoragePath { get; set; } = "";
    public string ScanStatus { get; set; } = "clean";
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>Decides whether a person may download a blob. Modules register one for the places they keep files
/// (form records, document versions, ...). Any "true" allows; the uploader may read an unattached blob for a day.</summary>
public interface IBlobAccess
{
    Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct);
}

/// <summary>
/// Content-addressed files on disk (data\blobs\ab\cd\abcd…): identical content is stored once. Uploads stream to a
/// temp file while hashing, are checked against the size limit and blocked extensions, optionally scanned by the
/// bank's antivirus command line, then moved into place.
/// </summary>
public sealed class BlobStore(Db db, RavalOptions options, SettingsService settings, ILogger<BlobStore> log)
{
    public async Task<BlobInfo> Save(Stream content, string fileName, string? contentType, Guid? userId, CancellationToken ct = default)
    {
        var s = await settings.Get<StorageSettings>(ct);
        fileName = SafeName(fileName);
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (s.BlockedExtensions.Contains(ext)) throw ApiException.BadRequest($"بارگذاری فایل‌های «{ext}» مجاز نیست.", "blocked_type");
        Directory.CreateDirectory(options.TempDir);
        var tmp = Path.Combine(options.TempDir, Guid.NewGuid().ToString("N") + ".upload");
        var max = (long)s.MaxUploadMb * 1024 * 1024;
        string sha;
        long size = 0;
        try
        {
            await using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
            using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await content.ReadAsync(buffer, ct)) > 0)
                {
                    size += n;
                    if (size > max) throw ApiException.BadRequest($"حجم فایل بیش از {s.MaxUploadMb} مگابایت است.", "too_large");
                    hasher.AppendData(buffer, 0, n);
                    await f.WriteAsync(buffer.AsMemory(0, n), ct);
                }
                sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
            }
            var scan = await Scan(s, tmp, ct);
            if (scan == "infected") throw ApiException.BadRequest("ضدویروس این فایل را آلوده تشخیص داد.", "infected");
            var rel = Path.Combine(sha[..2], sha[2..4], sha);
            var final = Path.Combine(options.BlobsDir, rel);
            if (!File.Exists(final))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                File.Move(tmp, final);
            }
            var info = new BlobInfo
            {
                Id = Guid.CreateVersion7(), Sha256 = sha, Size = size, ContentType = string.IsNullOrWhiteSpace(contentType) ? Mime(ext) : contentType!,
                FileName = fileName, StoragePath = rel, ScanStatus = scan, CreatedBy = userId, CreatedAt = DateTime.UtcNow,
            };
            await db.Exec("""
                insert into core.blobs (id, sha256, size, content_type, file_name, storage_path, scan_status, created_by)
                values (@Id, @Sha256, @Size, @ContentType, @FileName, @StoragePath, @ScanStatus, @CreatedBy)
                """, info, ct);
            return info;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public Task<BlobInfo?> Get(Guid id, CancellationToken ct = default) =>
        db.One<BlobInfo>("select * from core.blobs where id = @id", new { id }, ct);

    public string PathOf(BlobInfo b) => Path.Combine(options.BlobsDir, b.StoragePath);

    public Stream Open(BlobInfo b) => new FileStream(PathOf(b), FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);

    public async Task<byte[]> ReadAll(Guid id, CancellationToken ct = default)
    {
        var b = await Get(id, ct) ?? throw ApiException.NotFound("فایل پیدا نشد.");
        return await File.ReadAllBytesAsync(PathOf(b), ct);
    }

    private async Task<string> Scan(StorageSettings s, string file, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.AntivirusCommand)) return "skipped";
        try
        {
            var cmd = s.AntivirusCommand.Replace("{file}", "\"" + file + "\"");
            var (exe, args) = SplitCommand(cmd);
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi)!;
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromMinutes(2));
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0 ? "clean" : "infected";
        }
        catch (Exception e)
        {
            log.LogWarning(e, "antivirus scan failed; file accepted as 'pending'");
            return "pending";
        }
    }

    private static (string, string) SplitCommand(string cmd)
    {
        cmd = cmd.Trim();
        if (cmd.StartsWith('"'))
        {
            var end = cmd.IndexOf('"', 1);
            return (cmd[1..end], cmd[(end + 1)..].Trim());
        }
        var sp = cmd.IndexOf(' ');
        return sp < 0 ? (cmd, "") : (cmd[..sp], cmd[(sp + 1)..]);
    }

    public static string SafeName(string name)
    {
        name = Path.GetFileName(name.Replace('\\', '/'));
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (name.Length > 200) name = name[..150] + Path.GetExtension(name);
        return string.IsNullOrWhiteSpace(name) ? "file" : name;
    }

    public static string Mime(string ext) => ext switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".doc" => "application/msword",
        ".xls" => "application/vnd.ms-excel",
        ".txt" => "text/plain; charset=utf-8",
        ".md" => "text/markdown; charset=utf-8",
        ".csv" => "text/csv; charset=utf-8",
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".svg" => "image/svg+xml",
        ".zip" => "application/zip",
        ".bpmn" => "application/xml",
        _ => "application/octet-stream",
    };
}

public sealed class UploaderBlobAccess(Db db) : IBlobAccess
{
    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct) =>
        who.User is { } u && await db.Scalar<bool>(
            "select exists(select 1 from core.blobs where id = @blobId and created_by = @uid and created_at > now() - interval '1 day')",
            new { blobId, uid = u.Id }, ct);
}
