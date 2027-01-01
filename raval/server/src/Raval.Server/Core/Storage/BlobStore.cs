using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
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

/// <summary>Files that are exports of what a module keeps (a record's print): every read of one, whether the browser shows
/// it or saves it, is audited as what it is (an inline read of any other file is not, a download is <c>file.downloaded</c>).
/// Asked after an <see cref="IBlobAccess"/> allowed the read.</summary>
public interface IBlobReadAudit
{
    /// <summary>Audits the read when the blob is one of the module's files and returns true; false for any other file.</summary>
    Task<bool> Audit(UserContext who, Guid blobId, bool inline, CancellationToken ct);
}

/// <summary>
/// Content-addressed files on disk (data\blobs\ab\cd\abcd…): identical content is stored once. Uploads stream to a
/// temp file while hashing, are checked against the size limit and blocked extensions, optionally scanned by the
/// bank's antivirus command line (raval.json's, <see cref="StorageOptions.AntivirusCommand"/>: never one the database
/// names), then moved into place. The stored type comes from the file's extension (<see cref="Mime"/>), never from the
/// uploader, so a file cannot pose as a page or a script of this site.
/// </summary>
/// <param name="content">Keeps the files' content in the database as well (the web edition, whose disk does not last:
/// <see cref="BlobContent"/>); null on a server of one's own.</param>
public sealed class BlobStore(Db db, RavalOptions options, SettingsService settings, ILogger<BlobStore> log, BlobContent? content = null)
{
    /// <param name="contentType">What the sender claimed; not trusted (the stored type follows the extension).</param>
    public async Task<BlobInfo> Save(Stream stream, string fileName, string? contentType, Guid? userId, CancellationToken ct = default)
    {
        var s = await settings.Get<StorageSettings>(ct);
        fileName = SafeName(fileName);
        var ext = Extension(fileName);
        if (Blocked(s, ext)) throw ApiException.BadRequest($"بارگذاری فایل‌های «{ext}» مجاز نیست.", "blocked_type");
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
                while ((n = await stream.ReadAsync(buffer, ct)) > 0)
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
            var info = new BlobInfo
            {
                Id = Uuid7.New(), Sha256 = sha, Size = size, ContentType = Mime(ext),
                FileName = fileName, StoragePath = rel, ScanStatus = scan, CreatedBy = userId, CreatedAt = DateTime.UtcNow,
            };
            // the file is put in place and its row written under the content's lock, which Collect takes as well: a file
            // collected meanwhile is never left missing behind a new row
            await db.Tx(async (c, tx) =>
            {
                await LockContent(tx, sha, ct);
                if (!File.Exists(final))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                    File.Move(tmp, final);
                }
                await c.ExecuteAsync(tx.Cmd("""
                    insert into core.blobs (id, sha256, size, content_type, file_name, storage_path, scan_status, created_by)
                    values (@Id, @Sha256, @Size, @ContentType, @FileName, @StoragePath, @ScanStatus, @CreatedBy)
                    """, info, ct));
                if (content is not null) await content.Keep(tx, sha, final, ct);
            }, ct);
            return info;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    /// <summary>Whether the settings block an extension (lower case, with the dot): the list as an administrator wrote it,
    /// in any case, with or without the dot.</summary>
    private static bool Blocked(StorageSettings s, string ext) =>
        ext.Length > 0 && s.BlockedExtensions.Any(b => string.Equals("." + b.Trim().TrimStart('.'), ext, StringComparison.OrdinalIgnoreCase));

    /// <summary>A file's type as Windows sees it when the file is saved (lower case, with the dot): the extension of its
    /// name without trailing dots and spaces, which Windows drops — «setup.exe.» and «setup.exe » are saved as setup.exe.
    /// Names are stored so (<see cref="SafeName"/>); a name stored with them before is read the same way.</summary>
    public static string Extension(string fileName) => Path.GetExtension(fileName.TrimEnd('.', ' ')).ToLowerInvariant();

    /// <summary>
    /// The files a person uploaded (<see cref="Save"/>) that they now attach somewhere (a record, a comment): each one must
    /// be theirs and still pass the checks of an upload under today's settings — a type blocked or a size limit lowered
    /// since it was uploaded, or a file the antivirus has since found infected, is refused. All or none: the first file
    /// refused throws (400, naming it), so nothing is attached with it.
    /// </summary>
    public async Task<List<BlobInfo>> Attachable(IReadOnlyCollection<Guid> ids, Guid userId, CancellationToken ct = default)
    {
        if (ids.Count == 0) return [];
        var s = await settings.Get<StorageSettings>(ct);
        var mine = (await db.Query<BlobInfo>("select * from core.blobs where id = any(@ids) and created_by = @userId", new { ids = ids.ToArray(), userId }, ct))
            .ToDictionary(b => b.Id);
        var max = (long)s.MaxUploadMb * 1024 * 1024;
        var list = new List<BlobInfo>();
        foreach (var id in ids.Distinct())
        {
            if (!mine.TryGetValue(id, out var b)) throw ApiException.BadRequest("فایل پیدا نشد؛ دوباره بارگذاری کنید.", "file_missing");
            var ext = Extension(b.FileName);
            if (Blocked(s, ext)) throw ApiException.BadRequest($"پیوست فایل‌های «{ext}» مجاز نیست: «{b.FileName}».", "blocked_type");
            if (b.Size > max)
                throw ApiException.BadRequest($"حجم «{b.FileName}» بیش از {PersianText.ToPersianDigits(s.MaxUploadMb.ToString(CultureInfo.InvariantCulture))} مگابایت است.", "too_large");
            if (b.ScanStatus == "infected") throw ApiException.BadRequest($"ضدویروس «{b.FileName}» را آلوده تشخیص داده است.", "infected");
            list.Add(b);
        }
        return list;
    }

    /// <summary>
    /// Deletes these blobs once nothing refers to them any more — called after the rows that used them were deleted for
    /// good (purged documents, removed versions). A blob a row still points at (a document version, a form's file, a
    /// process attachment: their foreign keys refuse the delete) stays; the file on disk goes with the last blob of its
    /// content. Returns how many files were removed.
    /// </summary>
    public async Task<int> Collect(IEnumerable<Guid> blobIds, CancellationToken ct = default)
    {
        var removed = 0;
        foreach (var id in blobIds.Distinct())
        {
            string? file = null, aside = null;
            try
            {
                await db.Tx(async (c, tx) =>
                {
                    var sha = await c.ExecuteScalarAsync<string?>(tx.Cmd("select sha256 from core.blobs where id = @id", new { id }, ct));
                    if (sha is null) return;
                    await LockContent(tx, sha, ct);
                    var b = await c.QueryFirstOrDefaultAsync<BlobInfo>(tx.Cmd("delete from core.blobs where id = @id returning *", new { id }, ct));
                    if (b is null || await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from core.blobs where sha256 = @sha)", new { sha }, ct))) return;
                    if (content is not null) await content.Drop(tx, sha, ct);
                    // a row that names no file of the store (BlobStore.PathOf) goes without touching any file
                    file = FileOf(b);
                    if (file is null || !File.Exists(file)) return;
                    // set aside while the lock is held (an upload of the same content waits for it), deleted after the commit
                    aside = file + ".collected-" + Guid.NewGuid().ToString("N");
                    File.Move(file, aside);
                }, ct);
            }
            catch (Exception e) when (aside is not null)
            {
                // the row stays (the transaction failed after the file was set aside): the file goes back
                try { if (File.Exists(file)) File.Delete(aside); else File.Move(aside, file!); }
                catch (IOException io) { log.LogWarning(io, "could not put back the collected file {File}", file); }
                log.LogWarning(e, "collecting blob {Id} failed", id);
                continue;
            }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                continue; // still in use
            }
            catch (IOException e)
            {
                // the file is open elsewhere (Windows): the blob stays, nothing is lost
                log.LogWarning(e, "could not collect blob {Id}", id);
                continue;
            }
            if (aside is null) continue;
            try
            {
                File.Delete(aside);
                removed++;
            }
            catch (IOException e) { log.LogWarning(e, "could not delete the collected file {File}", aside); }
        }
        return removed;
    }

    /// <summary>One lock per content (transaction-scoped): saving a file and collecting it never interleave.</summary>
    private static Task LockContent(NpgsqlTransaction tx, string sha256, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(hashtextextended('core.blobs:' || @sha256, 0))", new { sha256 }, ct));

    public Task<BlobInfo?> Get(Guid id, CancellationToken ct = default) =>
        db.One<BlobInfo>("select * from core.blobs where id = @id", new { id }, ct);

    /// <summary>
    /// The file of a blob, always inside the store: its storage path must be the one the store writes for its content
    /// (<c>ab/cd/abcd…</c> of its own SHA-256, either separator: <see cref="StorePath"/>). A row naming any other path — a
    /// rooted one, one that climbs out with <c>..</c>, another content's file — names no file: such a row, made up by a
    /// restored package or written by the database's account, must not have a file elsewhere on the server (raval.json,
    /// the system's files) served, read or collected as an attachment. Nor is a symbolic link or a junction in the store —
    /// the file or either of its two folders — its content: followed, it would read a file elsewhere, or reach a share with
    /// the service's Windows credentials. Each reads as a missing file (<see cref="BlobFileMissingException"/>; the API
    /// answers 404).
    /// </summary>
    public string PathOf(BlobInfo b) =>
        FileOf(b) ?? throw new BlobFileMissingException($"blob {b.Id} names a path outside the attachment store ({b.StoragePath})");

    /// <summary>The file of a blob inside the store (<see cref="PathOf"/>), or null when its row names no file of it.</summary>
    private string? FileOf(BlobInfo b)
    {
        if (StorePath(b.Sha256 ?? "") is not { } rel || (b.StoragePath ?? "").Replace('\\', '/') != rel) return null;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.BlobsDir)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) && !Linked(full, root) ? full : null;
    }

    /// <summary>Whether the file of a store path, or one of the folders between it and the store's root, is a symbolic link or
    /// a junction (read from the entry itself, never followed); one that cannot be read counts as one.</summary>
    internal static bool Linked(string full, string root)
    {
        try
        {
            if (new FileInfo(full).LinkTarget is not null) return true;
            for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length >= root.Length; dir = Path.GetDirectoryName(dir))
                if (new DirectoryInfo(dir).LinkTarget is not null) return true;
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Where the store keeps a content (<c>ab/cd/abcd…</c>, '/' separated), or null for what is not a SHA-256 in
    /// lower-case hex.</summary>
    public static string? StorePath(string sha256) =>
        sha256.Length == 64 && sha256.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f') ? $"{sha256[..2]}/{sha256[2..4]}/{sha256}" : null;

    /// <summary>Makes sure a blob's file is on this server's disk before <see cref="Open"/> or <see cref="PathOf"/> reads it:
    /// fetched from the database where the disk is only a cache (<see cref="BlobContent"/>), nothing to do elsewhere.
    /// Returns the blob, so it stands where the blob does.</summary>
    public async Task<BlobInfo> Here(BlobInfo b, CancellationToken ct = default)
    {
        if (content is not null && FileOf(b) is { } file) await content.Fetch(b.Sha256, file, ct);
        return b;
    }

    public Stream Open(BlobInfo b)
    {
        var path = PathOf(b);
        try { return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw Missing(b); }
    }

    public async Task<byte[]> ReadAll(Guid id, CancellationToken ct = default)
    {
        var b = await Here(await Get(id, ct) ?? throw ApiException.NotFound("فایل پیدا نشد."), ct);
        var path = PathOf(b);
        try { return await File.ReadAllBytesAsync(path, ct); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { throw Missing(b); }
    }

    private static BlobFileMissingException Missing(BlobInfo b) => new($"the file of blob {b.Id} is not in the attachment store");

    /// <summary>
    /// Runs the bank's antivirus command on the uploaded file: exit code 0 is clean, anything else rejects the file.
    /// The command is this machine's (raval.json, <see cref="StorageOptions.AntivirusCommand"/>), never the database's:
    /// what a restored package or the application's account writes there must not choose a program the service runs.
    /// Its output is read while it runs (a scanner that fills the pipe would otherwise block forever), a scanner that
    /// overruns the timeout is killed with its child processes, and a scan that fails or times out refuses the upload:
    /// nothing is accepted unscanned.
    /// </summary>
    private async Task<string> Scan(StorageSettings s, string file, CancellationToken ct)
    {
        var command = options.Storage.AntivirusCommand;
        if (string.IsNullOrWhiteSpace(command)) return "skipped";
        Process? p = null;
        try
        {
            var cmd = command.Replace("{file}", "\"" + file + "\"");
            var (exe, args) = SplitCommand(cmd);
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            p = Process.Start(psi) ?? throw new InvalidOperationException($"antivirus command did not start: {exe}");
            var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(s.AntivirusTimeoutSeconds, 1, 3600)));
            await p.WaitForExitAsync(cts.Token);
            var output = (await stdout + await stderr).Trim();
            if (p.ExitCode == 0) return "clean";
            log.LogWarning("antivirus rejected {File} (exit code {Code}): {Output}", Path.GetFileName(file), p.ExitCode, output.Length > 2000 ? output[..2000] : output);
            return "infected";
        }
        catch (Exception e)
        {
            try
            {
                // killed and waited for, so the scanner lets go of the temp file before it is deleted
                if (p is { HasExited: false }) { p.Kill(entireProcessTree: true); p.WaitForExit(TimeSpan.FromSeconds(10)); }
            }
            catch { /* already gone */ }
            if (ct.IsCancellationRequested) throw;
            log.LogWarning(e, "antivirus scan failed or timed out; upload refused");
            throw ApiException.Unavailable("بررسی ضدویروس انجام نشد و فایل پذیرفته نشد؛ کمی بعد دوباره تلاش کنید یا با پشتیبانی تماس بگیرید.", "scan_failed");
        }
        finally { p?.Dispose(); }
    }

    /// <summary>The program of a command line and its arguments (a quoted program may hold spaces).</summary>
    internal static (string, string) SplitCommand(string cmd)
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

    /// <summary>The name a file is stored and downloaded under: its last path segment, without the characters no Windows
    /// file name may hold, nor the trailing dots and spaces Windows drops when it saves the file (so the type checked is
    /// the type saved: «setup.exe.» is setup.exe). Fixed rather than the OS's: Path.GetInvalidFileNameChars is only '/'
    /// and NUL on Linux, and Path.GetFileName drops a leading "x:" on Windows; the people downloading are on Windows
    /// either way.</summary>
    public static string SafeName(string name)
    {
        name = name.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        foreach (var c in NotInFileNames) name = name.Replace(c, '_');
        name = name.TrimEnd('.', ' ');
        if (name.Length > 200) name = name[..150].TrimEnd('.', ' ') + Path.GetExtension(name);
        return string.IsNullOrWhiteSpace(name) ? "file" : name;
    }

    private static readonly char[] NotInFileNames = ['"', '<', '>', '|', ':', '*', '?', .. Enumerable.Range(0, 32).Select(i => (char)i)];

    /// <summary>The type of a file by its extension (lower case, with the dot); unknown extensions, scripts and
    /// style sheets are application/octet-stream, which browsers never run.</summary>
    public static string Mime(string ext) => ext switch
    {
        ".pdf" => "application/pdf",
        ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".doc" => "application/msword",
        ".xls" => "application/vnd.ms-excel",
        ".ppt" => "application/vnd.ms-powerpoint",
        ".rtf" => "application/rtf",
        ".odt" => "application/vnd.oasis.opendocument.text",
        ".ods" => "application/vnd.oasis.opendocument.spreadsheet",
        ".txt" or ".log" => "text/plain; charset=utf-8",
        ".md" => "text/markdown; charset=utf-8",
        ".csv" => "text/csv; charset=utf-8",
        ".html" or ".htm" => "text/html; charset=utf-8",
        ".json" => "application/json",
        ".xml" => "application/xml",
        ".png" => "image/png",
        ".jpg" or ".jpeg" or ".jfif" => "image/jpeg",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".tif" or ".tiff" => "image/tiff",
        ".heic" => "image/heic",
        ".svg" => "image/svg+xml",
        ".mp3" => "audio/mpeg",
        ".wav" => "audio/wav",
        ".mp4" => "video/mp4",
        ".zip" => "application/zip",
        ".7z" => "application/x-7z-compressed",
        ".rar" => "application/vnd.rar",
        ".eml" => "message/rfc822",
        ".msg" => "application/vnd.ms-outlook",
        ".bpmn" => "application/xml",
        _ => "application/octet-stream",
    };

    /// <summary>
    /// How <c>GET /api/files/{id}</c> sends a file: raster images, PDF and plain text may open in the browser; every
    /// other type (HTML, SVG, XML, scripts, office files, …) is an attachment, so an upload never renders as a page
    /// of this origin. The type is derived from the name again because older rows kept the uploader's claim.
    /// </summary>
    public static (string ContentType, bool Inline) Serving(string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return (Mime(ext), ext is ".png" or ".jpg" or ".jpeg" or ".jfif" or ".gif" or ".webp" or ".bmp" or ".pdf" or ".txt" or ".log");
    }

    /// <summary>Policy for served uploads other than PDF (the browser's PDF viewer does not run sandboxed): no
    /// scripts, plugins, forms or same-origin access even when a browser shows the file.</summary>
    public const string SandboxPolicy = "default-src 'none'; img-src 'self' data:; style-src 'unsafe-inline'; frame-ancestors 'none'; sandbox";
}

/// <summary>A blob's file is not in the store, or its row names a path outside it (<see cref="BlobStore.PathOf"/>): a
/// missing file to every reader of the file (the API answers 404).</summary>
public sealed class BlobFileMissingException(string message) : FileNotFoundException(message);

public sealed class UploaderBlobAccess(Db db) : IBlobAccess
{
    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct) =>
        who.User is { } u && await db.Scalar<bool>(
            "select exists(select 1 from core.blobs where id = @blobId and created_by = @uid and created_at > now() - interval '1 day')",
            new { blobId, uid = u.Id }, ct);
}
