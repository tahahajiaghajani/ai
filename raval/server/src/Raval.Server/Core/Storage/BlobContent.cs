using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Data;

namespace Raval.Core.Storage;

/// <summary>
/// The content of the store's files in the database (core.blob_chunks), for a server whose disk does not last and is not
/// shared (the web edition: a container's): written with the blob's row in one transaction, fetched to the disk when a file
/// is read there for the first time, deleted with the content's last row. The disk is then only a cache, kept under
/// <see cref="Cached"/>.
/// </summary>
public sealed class BlobContent(Db db, RavalOptions options, ILogger<BlobContent> log)
{
    private const int Piece = 1024 * 1024;
    private const long Cached = 300L * 1024 * 1024;
    /// <summary>A file used within this time is not thrown out of the cache: whoever asked for it may not have opened it yet.</summary>
    private static readonly TimeSpan InUse = TimeSpan.FromMinutes(10);
    private long _written;

    /// <summary>Keeps a file's content, in the transaction that writes its row (under the content's lock); content kept
    /// before is not written again.</summary>
    public async Task Keep(NpgsqlTransaction tx, string sha256, string file, CancellationToken ct)
    {
        var c = tx.Connection!;
        if (await c.ExecuteScalarAsync<bool>(tx.Cmd("select exists(select 1 from core.blob_chunks where sha256 = @sha256)", new { sha256 }, ct))) return;
        await using var f = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[Piece];
        for (var n = 0; ; n++)
        {
            var read = await f.ReadAtLeastAsync(buffer, Piece, throwOnEndOfStream: false, ct);
            // an empty file has one empty piece: that it is kept can be told from that it is missing
            if (read == 0 && n > 0) break;
            await c.ExecuteAsync(tx.Cmd("insert into core.blob_chunks (sha256, n, data) values (@sha256, @n, @data)", new { sha256, n, data = buffer[..read] }, ct));
            if (read < Piece) break;
        }
        Trim(new FileInfo(file).Length);
    }

    /// <summary>Puts a file on the disk when it is not there; a content the database does not hold stays missing.</summary>
    public async Task Fetch(string sha256, string path, CancellationToken ct)
    {
        if (File.Exists(path))
        {
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (IOException) { /* thrown out a moment ago: fetched below */ }
            if (File.Exists(path)) return;
        }
        Directory.CreateDirectory(options.TempDir);
        var tmp = Path.Combine(options.TempDir, Guid.NewGuid().ToString("N") + ".fetch");
        try
        {
            long size = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var f = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                for (var n = 0; await db.Scalar<byte[]>("select data from core.blob_chunks where sha256 = @sha256 and n = @n", new { sha256, n }, ct) is { } data; n++)
                {
                    await f.WriteAsync(data, ct);
                    hash.AppendData(data);
                    size += data.Length;
                    if (data.Length < Piece) break;
                }
            if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), sha256, StringComparison.Ordinal))
            {
                log.LogWarning("the database does not hold the whole content {Sha256} ({Size} bytes)", sha256, size);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Move(tmp, path, overwrite: true);
            Trim(size);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { /* goes with the container */ }
        }
    }

    /// <summary>Deletes a content with its last row, in that row's transaction.</summary>
    public Task Drop(NpgsqlTransaction tx, string sha256, CancellationToken ct) =>
        tx.Connection!.ExecuteAsync(tx.Cmd("delete from core.blob_chunks where sha256 = @sha256", new { sha256 }, ct));

    /// <summary>After every so much written: the files used longest ago go, until the cache is half full.</summary>
    private void Trim(long added)
    {
        if (Interlocked.Add(ref _written, added) < Cached / 3) return;
        Interlocked.Exchange(ref _written, 0);
        try
        {
            var files = new DirectoryInfo(options.BlobsDir).EnumerateFiles("*", SearchOption.AllDirectories).OrderBy(f => f.LastWriteTimeUtc).ToList();
            var total = files.Sum(f => f.Length);
            if (total <= Cached) return;
            foreach (var f in files.TakeWhile(f => f.LastWriteTimeUtc < DateTime.UtcNow - InUse))
            {
                var size = f.Length;
                f.Delete();
                if ((total -= size) <= Cached / 2) return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.LogDebug(e, "the file cache was not trimmed"); }
    }
}
