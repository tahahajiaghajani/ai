using System.IO.Compression;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Core.Storage;

namespace Raval.Modules.Documents;

/// <summary>
/// Uploads stream straight from the multipart body into the content store (no form buffering, no 128 MB form
/// limit; the storage settings' size limit and antivirus hook apply per file). Zip archives are unpacked entry by
/// entry with limits on entry count and total size, folder paths kept, hidden/system entries skipped.
/// </summary>
public static class Uploads
{
    static Uploads() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    public sealed record Received(Dictionary<string, string> Fields, List<BlobInfo> Files);

    public static async Task<Received> Read(HttpRequest req, BlobStore blobs, Guid? userId, CancellationToken ct)
    {
        if (!MediaTypeHeaderValue.TryParse(req.ContentType, out var mt) || !mt.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            throw ApiException.BadRequest("فایل ارسال نشده است.");
        var boundary = HeaderUtilities.RemoveQuotes(mt.Boundary).Value;
        if (string.IsNullOrEmpty(boundary)) throw ApiException.BadRequest("فایل ارسال نشده است.");
        var reader = new MultipartReader(boundary, req.Body) { BodyLengthLimit = null, HeadersLengthLimit = 16 * 1024 };
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var files = new List<BlobInfo>();
        MultipartSection? section;
        while ((section = await reader.ReadNextSectionAsync(ct)) is not null)
        {
            if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd)) continue;
            var fileName = cd.FileNameStar.HasValue ? cd.FileNameStar.Value : cd.FileName.HasValue ? HeaderUtilities.RemoveQuotes(cd.FileName).Value : null;
            if (!string.IsNullOrEmpty(fileName))
            {
                // the type comes from the extension, never from the client (a «.txt» that says text/javascript)
                files.Add(await blobs.Save(section.Body, fileName, null, userId, ct));
                continue;
            }
            var name = HeaderUtilities.RemoveQuotes(cd.Name).Value;
            if (string.IsNullOrEmpty(name)) continue;
            using var sr = new StreamReader(section.Body, Encoding.UTF8);
            var buffer = new char[64 * 1024];
            var n = await sr.ReadBlockAsync(buffer, ct);
            fields[name] = new string(buffer, 0, n);
        }
        return new Received(fields, files);
    }

    /// <summary>Entries of a zip as (blob, folder path) pairs; directories become folders even when empty.</summary>
    public static async Task<List<(BlobInfo Blob, string? Dir)>> Unzip(BlobInfo zip, BlobStore blobs, DocumentSettings s, Guid? userId, List<string> emptyDirs,
        CancellationToken ct)
    {
        var result = new List<(BlobInfo, string?)>();
        var path = blobs.PathOf(await blobs.Here(zip, ct));
        var encoding = await NameEncoding(path, ct);
        await using var fs = File.OpenRead(path);
        ZipArchive archive;
        try { archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: encoding); }
        catch (InvalidDataException) { throw ApiException.BadRequest("فایل فشرده معتبر نیست.", "bad_zip"); }
        using (archive)
        {
            if (archive.Entries.Count > s.MaxZipEntries) throw ApiException.BadRequest($"فایل فشرده بیش از {DocText.Fa(s.MaxZipEntries)} مورد دارد.", "zip_too_many");
            var limit = (long)s.MaxZipTotalMb * 1024 * 1024;
            if (archive.Entries.Sum(e => e.Length) > limit) throw ApiException.BadRequest($"حجم بازشدهٔ فایل فشرده بیش از {DocText.Fa(s.MaxZipTotalMb)} مگابایت است.", "zip_too_large");
            long total = 0;
            foreach (var entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var segments = entry.FullName.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
                if (segments.Count == 0 || segments.Any(x => x is "." or ".." || x.StartsWith('.') || x.Equals("__MACOSX", StringComparison.OrdinalIgnoreCase))) continue;
                var isDir = entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\');
                if (isDir)
                {
                    emptyDirs.Add(string.Join('/', segments));
                    continue;
                }
                var fileName = segments[^1];
                if (fileName.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) || fileName.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                if (entry.CompressedLength > 0 && entry.Length / Math.Max(1, entry.CompressedLength) > 1000 && entry.Length > 50L * 1024 * 1024)
                    throw ApiException.BadRequest($"«{fileName}» در فایل فشرده غیرعادی است و بارگذاری نشد.", "zip_bomb");
                await using var es = entry.Open();
                await using var limited = new LimitedStream(es, limit - total);
                var blob = await blobs.Save(limited, fileName, null, userId, ct);
                total += blob.Size;
                result.Add((blob, segments.Count > 1 ? string.Join('/', segments.Take(segments.Count - 1)) : null));
            }
        }
        return result;
    }

    /// <summary>Entry names are UTF-8 when the archiver says so; old Windows zips use the OEM code page (Persian: 720).</summary>
    private static async Task<Encoding> NameEncoding(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        using var probe = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false, entryNameEncoding: Encoding.UTF8);
        var broken = probe.Entries.Any(e => e.FullName.Contains('�'));
        await Task.CompletedTask;
        if (!broken) return Encoding.UTF8;
        try { return Encoding.GetEncoding(720); } catch { return Encoding.GetEncoding(1256); }
    }

    /// <summary>Stops reading after <c>max</c> bytes (a zip entry larger than it claimed).</summary>
    private sealed class LimitedStream(Stream inner, long max) : Stream
    {
        private long _read;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => Count(await inner.ReadAsync(buffer, ct));
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        private int Count(int n)
        {
            _read += n;
            if (_read > max) throw ApiException.BadRequest("حجم بازشدهٔ فایل فشرده بیش از حد مجاز است.", "zip_too_large");
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
