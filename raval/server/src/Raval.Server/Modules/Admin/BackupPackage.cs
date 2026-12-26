using System.Buffers.Binary;
using System.Data;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Http;
using Raval.Core.Persian;

namespace Raval.Modules.Admin;

/// <summary>What a package says of itself (<c>manifest.json</c>, <see cref="BackupPackage"/>).</summary>
/// <param name="KeyId">The master key its stored secrets were written with (<see cref="MasterKeyEscrow.KeyIdOf"/>, never the key).</param>
/// <param name="Organization">The organization's name in the general settings, if any.</param>
public sealed record PackageManifest(
    int Format,
    string App,
    string Kind,
    string Version,
    DateTime CreatedAt,
    string Jalali,
    string? KeyId,
    string Database,
    string? PgVersion,
    PackageDump Dump,
    PackageBlobs Blobs,
    PackageCounts Counts,
    string? Organization);

/// <summary>The database dump inside a package (pg_dump -Fc of the whole database).</summary>
public sealed record PackageDump(string File, long Bytes, string Sha256);

/// <summary>The attachment files inside a package; <paramref name="Missing"/> files the database names but the store lacked.</summary>
public sealed record PackageBlobs(int Count, long Bytes, int Missing = 0);

/// <summary>How much the package holds, for the person who restores it.</summary>
public sealed record PackageCounts(long Users, long Workspaces, long Forms, long Processes, long Cases, long Records, long Documents);

/// <summary>
/// The one file a whole Raval travels in (<c>.ravbak</c>): a zip with <c>manifest.json</c>, <c>database.dump</c> (pg_dump
/// -Fc of the whole database, taken online in one snapshot) and <c>blobs/&lt;the store's relative paths&gt;</c> (every
/// attachment file the database refers to, names are hex digests). The dump and the files are stored as they are (no
/// second compression). This class is the one place that reads and writes packages: the export job and <c>raval
/// export</c> write them, the import and <c>raval restore</c> read them.
/// <para>
/// Reading never trusts the file: only the three kinds of names above are accepted (nothing that climbs out of a folder,
/// is rooted or repeats), the number of entries and their declared and actual sizes are bounded (a zip bomb stops at the
/// first byte past what its entry declared), and the dump and every attachment are checked against their SHA-256. The
/// number of entries is read from the zip's end record before its central directory (<see cref="DeclaredEntries"/>):
/// .NET keeps every entry of the central directory in memory (about half a kilobyte each), so a file declaring more than
/// the limit, or more than its own length can hold, is refused before one is read.
/// </para>
/// </summary>
public static class BackupPackage
{
    public const string Extension = ".ravbak";
    public const int FormatVersion = 1;
    public const string AppName = "raval";
    public const string ManifestEntry = "manifest.json";
    public const string DumpEntry = "database.dump";
    public const string BlobsPrefix = "blobs/";
    public static readonly IReadOnlyList<string> Kinds = ["export", "demo", "backup"];

    /// <summary>Entries a package may have (the dump, the manifest and the attachment files).</summary>
    internal const long MaxEntries = 5_000_000;
    /// <summary>The fewest bytes an entry of a package takes in its file: a local header (30) and a central directory
    /// record (46), each with the shortest name a package has (13, «manifest.json»), and no data.</summary>
    internal const int MinEntryBytes = 30 + 46 + 2 * 13;
    /// <summary>The most a package may unpack to (bytes), whatever its size.</summary>
    internal const long MaxTotalBytes = 4L << 40;
    /// <summary>A larger manifest is not one of ours.</summary>
    internal const int MaxManifestBytes = 1 << 20;
    /// <summary>Uncompressed bytes per compressed byte an entry may claim (the dump and the files are stored, the
    /// manifest is text): anything beyond is a zip bomb.</summary>
    internal const int MaxRatio = 200;

    private static readonly JsonSerializerOptions ManifestJson = new(Json.Options) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static ApiException Damaged(string why) => ApiException.BadRequest($"این فایل بستهٔ پشتیبان روال نیست یا آسیب دیده است: {why}", "bad_package");

    // ------------------------------------------------------------------ write

    /// <summary>
    /// Writes the package of <paramref name="database"/> and the attachment files under <paramref name="blobsDir"/> to
    /// <paramref name="outFile"/> (whole or not at all: a <c>.partial</c> beside it is renamed at the end). The dump, the
    /// counts and the list of files come from one snapshot of the database (pg_dump --snapshot), so they agree with each
    /// other while the server keeps working. pg_dump is db.pgBinDir's, else the one on PATH; it signs in as the application.
    /// </summary>
    /// <param name="reserve">asked for the bytes of each entry before it is written — the dump's, each file's — by the watch
    /// of the disk the package is written to (<see cref="RoomWatch.Reserve"/>): entries are stored, not compressed, and
    /// written faster than its rounds</param>
    public static async Task<PackageManifest> Write(RavalOptions options, string database, string blobsDir, string outFile, string kind, CancellationToken ct,
        Action<long>? reserve = null)
    {
        if (!Kinds.Contains(kind)) throw new ArgumentException($"unknown package kind '{kind}'", nameof(kind));
        var target = Path.GetFullPath(outFile);
        var dir = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(dir);
        var tempDump = Path.Combine(dir, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.dump");
        var partial = target + ".partial";
        try
        {
            var cs = PgServer.ConnectionString(options.Db.Host, options.Db.Port, database, options.Db.Username, options.Db.Password ?? "", 15);
            PackageCounts counts;
            List<(string Path, long Size)> files;
            string? organization, pgVersion;
            await using (var c = new NpgsqlConnection(cs))
            {
                await c.OpenAsync(ct);
                await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
                var snapshot = await c.ExecuteScalarAsync<string>(new CommandDefinition("select pg_export_snapshot()", transaction: tx, cancellationToken: ct));
                pgVersion = await c.ExecuteScalarAsync<string>(new CommandDefinition("show server_version", transaction: tx, cancellationToken: ct));
                // the dump runs in the snapshot while this transaction holds it open and reads the same rows
                var dump = PgTools.Run(PgTools.Path(options, "pg_dump"),
                    ["--format=custom", "--compress=6", "--no-password", "--host", options.Db.Host, "--port", options.Db.Port.ToString(CultureInfo.InvariantCulture),
                     "--username", options.Db.Username, "--dbname", database, "--snapshot", snapshot!, "--file", tempDump],
                    options.Db.Password, "raval-export", ct);
                try
                {
                    counts = await c.QuerySingleAsync<PackageCounts>(new CommandDefinition("""
                        select (select count(*) from iam.users where deleted_at is null) as users,
                               (select count(*) from core.workspaces where archived_at is null) as workspaces,
                               (select count(*) from forms.forms where deleted_at is null) as forms,
                               (select count(*) from bpm.processes where deleted_at is null) as processes,
                               (select count(*) from bpm.instances) as cases,
                               (select count(*) from forms.records where deleted_at is null) as records,
                               (select count(*) from docs.documents where deleted_at is null) as documents
                        """, transaction: tx, cancellationToken: ct));
                    organization = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "select nullif(trim(value ->> 'orgName'), '') from core.settings where key = 'general'", transaction: tx, cancellationToken: ct));
                    files = (await c.QueryAsync<(string Path, long Size)>(new CommandDefinition(
                        "select storage_path, max(size) from core.blobs where storage_path is not null group by storage_path order by storage_path",
                        transaction: tx, cancellationToken: ct))).ToList();
                }
                finally
                {
                    // the dump's end is awaited whatever happened here: its snapshot is this transaction's
                    await dump;
                }
                await tx.CommitAsync(ct);
            }

            var dumpInfo = new FileInfo(tempDump);
            if (!dumpInfo.Exists || dumpInfo.Length == 0) throw new InvalidOperationException("pg_dump فایلی ننوشت.");
            var sha = await Sha256(tempDump, ct);
            // the files the database names; one the store lacks is counted, not fatal (the restore says so)
            var present = new List<(string Rel, string Full, long Bytes)>();
            var missing = 0;
            foreach (var (path, _) in files)
            {
                var rel = path.Replace('\\', '/');
                var full = System.IO.Path.Combine(blobsDir, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
                if (!IsBlobPath(rel) || !File.Exists(full)) { missing++; continue; }
                present.Add((rel, full, new FileInfo(full).Length));
            }
            var now = DateTime.UtcNow;
            var manifest = new PackageManifest(FormatVersion, AppName, kind, AppInfo.Version, now, Raval.Core.Persian.Jalali.Format(now, true),
                MasterKeyEscrow.KeyIdOf(options.Security.MasterKey), database, pgVersion,
                new PackageDump(DumpEntry, dumpInfo.Length, sha), new PackageBlobs(present.Count, present.Sum(p => p.Bytes), missing), counts, organization);

            await using (var fs = new FileStream(partial, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false, Encoding.UTF8))
            {
                var m = zip.CreateEntry(ManifestEntry, CompressionLevel.Optimal);
                await using (var s = m.Open()) await JsonSerializer.SerializeAsync(s, manifest, ManifestJson, ct);
                reserve?.Invoke(dumpInfo.Length);
                var d = zip.CreateEntry(DumpEntry, CompressionLevel.NoCompression);
                await using (var s = d.Open())
                await using (var src = File.OpenRead(tempDump))
                    await src.CopyToAsync(s, 1 << 20, ct);
                foreach (var (rel, full, bytes) in present)
                {
                    ct.ThrowIfCancellationRequested();
                    reserve?.Invoke(bytes);
                    var e = zip.CreateEntry(BlobsPrefix + rel, CompressionLevel.NoCompression);
                    await using var s = e.Open();
                    await using var src = File.OpenRead(full);
                    await src.CopyToAsync(s, 1 << 20, ct);
                }
            }
            File.Move(partial, target, overwrite: true);
            return manifest;
        }
        finally
        {
            TryDelete(tempDump);
            TryDelete(partial);
        }
    }

    // ------------------------------------------------------------------ read

    /// <summary>The manifest of a package, after its structure is checked (names, sizes, the manifest's own figures
    /// against the entries). Refuses a file that is not a package or is damaged with a Persian 400.</summary>
    public static PackageManifest Inspect(string file) => Open(file, (zip, length) => Check(zip, length).Manifest);

    /// <summary>Reads the whole dump of a checked package and compares it with its SHA-256 (no copy is written): the
    /// upload's check that the file arrived whole.</summary>
    public static async Task<PackageManifest> Verify(string file, CancellationToken ct)
    {
        using var fs = OpenFile(file);
        using var zip = OpenZip(fs);
        var layout = Check(zip, fs.Length);
        await using var s = layout.Dump.Open();
        var sha = await BoundedCopy(s, Stream.Null, layout.Dump.Length, "پایگاه داده", ct);
        if (sha != layout.Manifest.Dump.Sha256) throw Damaged("نسخهٔ پایگاه داده با چکیدهٔ خود نمی‌خواند.");
        return layout.Manifest;
    }

    /// <summary>
    /// Unpacks a package into <paramref name="workDir"/>: <c>database.dump</c> and <c>blobs/…</c>, each checked against its
    /// SHA-256 while it is written (an attachment's name is its digest). Only the checked names are written, under the
    /// folder. Returns the manifest.
    /// </summary>
    public static async Task<PackageManifest> Extract(string file, string workDir, CancellationToken ct)
    {
        using var fs = OpenFile(file);
        using var zip = OpenZip(fs);
        var layout = Check(zip, fs.Length);
        Directory.CreateDirectory(workDir);
        var dumpPath = System.IO.Path.Combine(workDir, DumpEntry);
        string sha;
        await using (var s = layout.Dump.Open())
        await using (var o = new FileStream(dumpPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            sha = await BoundedCopy(s, o, layout.Dump.Length, "پایگاه داده", ct);
        if (sha != layout.Manifest.Dump.Sha256) throw Damaged("نسخهٔ پایگاه داده با چکیدهٔ خود نمی‌خواند.");
        var blobs = System.IO.Path.Combine(workDir, "blobs");
        foreach (var (rel, entry) in layout.Blobs)
        {
            ct.ThrowIfCancellationRequested();
            var dest = System.IO.Path.Combine(blobs, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dest)!);
            string digest;
            await using (var s = entry.Open())
            await using (var o = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
                digest = await BoundedCopy(s, o, entry.Length, "پیوست", ct);
            if (digest != rel[(rel.LastIndexOf('/') + 1)..]) throw Damaged($"فایل پیوست {rel[(rel.LastIndexOf('/') + 1)..][..12]}… با نام خود نمی‌خواند.");
        }
        return layout.Manifest;
    }

    /// <summary>A store path as packages carry it: <c>ab/cd/abcd…</c> (64 lower-case hex digits, the folders their first
    /// two pairs).</summary>
    public static bool IsBlobPath(string rel)
    {
        if (rel.Length != 2 + 1 + 2 + 1 + 64 || rel[2] != '/' || rel[5] != '/') return false;
        var name = rel[6..];
        if (!name.All(IsLowerHex)) return false;
        return rel[0] == name[0] && rel[1] == name[1] && rel[3] == name[2] && rel[4] == name[3];
    }

    private static bool IsLowerHex(char ch) => ch is >= '0' and <= '9' or >= 'a' and <= 'f';

    /// <summary>The checked parts of an opened package.</summary>
    internal sealed record Layout(PackageManifest Manifest, ZipArchiveEntry Dump, IReadOnlyList<(string Rel, ZipArchiveEntry Entry)> Blobs);

    private static T Open<T>(string file, Func<ZipArchive, long, T> read)
    {
        using var fs = OpenFile(file);
        using var zip = OpenZip(fs);
        return read(zip, fs.Length);
    }

    private static FileStream OpenFile(string file)
    {
        try { return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw ApiException.BadRequest("فایل بسته خوانده نشد.", "package_unreadable");
        }
    }

    /// <summary>The zip of a package, its declared number of entries checked first (<see cref="DeclaredEntries"/>): at most
    /// <paramref name="maxEntries"/>, and no more than a file of its length can hold.</summary>
    internal static ZipArchive OpenZip(Stream s, long maxEntries = MaxEntries)
    {
        long? declared;
        try { declared = DeclaredEntries(s); }
        catch (EndOfStreamException) { declared = null; }
        if (declared is null) throw Damaged("فایل zip نیست.");
        if (declared > Math.Min(maxEntries, s.Length / MinEntryBytes)) throw Damaged("شمار فایل‌های درون آن از اندازه بیرون است.");
        s.Position = 0;
        try { return new ZipArchive(s, ZipArchiveMode.Read, leaveOpen: true, Encoding.UTF8); }
        catch (InvalidDataException) { throw Damaged("فایل zip نیست."); }
    }

    /// <summary>
    /// The number of entries a zip declares, read from the end of the file as .NET reads it — the end of central directory
    /// record (the last one within a comment's reach of the end), and the Zip64 record its locator points to when the
    /// record's count, disk or offset is saturated — without reading the central directory, which .NET reads whole into
    /// memory, as many entries as this says, the first time the entries are asked for. Null when the file has no end
    /// record (or a Zip64 locator pointing at none), which .NET refuses as well.
    /// </summary>
    internal static long? DeclaredEntries(Stream s)
    {
        const int EndSize = 22, LocatorSize = 20, Zip64Size = 56;
        var length = s.Length;
        if (length < EndSize) return null;
        var window = (int)Math.Min(length, EndSize + ushort.MaxValue);
        var tail = new byte[window];
        s.Position = length - window;
        s.ReadExactly(tail);
        var at = -1;
        for (var i = window - EndSize; i >= 0 && at < 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i)) == 0x06054b50) at = i;
        if (at < 0) return null;
        var end = tail.AsSpan(at, EndSize);
        long entries = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        var saturated = BinaryPrimitives.ReadUInt16LittleEndian(end[4..]) == ushort.MaxValue || entries == ushort.MaxValue
                        || BinaryPrimitives.ReadUInt32LittleEndian(end[16..]) == uint.MaxValue;
        var endAt = length - window + at;
        if (!saturated || endAt < LocatorSize) return entries;
        Span<byte> locator = stackalloc byte[LocatorSize];
        s.Position = endAt - LocatorSize;
        s.ReadExactly(locator);
        // without the locator .NET keeps the end record's own figures
        if (BinaryPrimitives.ReadUInt32LittleEndian(locator) != 0x07064b50) return entries;
        var offset = BinaryPrimitives.ReadUInt64LittleEndian(locator[8..]);
        if (offset > (ulong)(length - Zip64Size)) return null;
        Span<byte> record = stackalloc byte[Zip64Size];
        s.Position = (long)offset;
        s.ReadExactly(record);
        if (BinaryPrimitives.ReadUInt32LittleEndian(record) != 0x06064b50) return null;
        var total = BinaryPrimitives.ReadUInt64LittleEndian(record[32..]);
        return total > long.MaxValue ? long.MaxValue : (long)total;
    }

    /// <summary>Every entry's name, size and ratio, then the manifest and what it says against the entries.</summary>
    internal static Layout Check(ZipArchive zip, long fileLength, long maxEntries = MaxEntries, long maxTotalBytes = MaxTotalBytes)
    {
        IReadOnlyCollection<ZipArchiveEntry> entries;
        try { entries = zip.Entries; }
        catch (InvalidDataException) { throw Damaged("فهرست درون فایل خوانده نشد."); }
        if (entries.Count > maxEntries) throw Damaged("شمار فایل‌های درون آن از اندازه بیرون است.");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        ZipArchiveEntry? manifestEntry = null, dump = null;
        var blobs = new List<(string, ZipArchiveEntry)>();
        long total = 0;
        foreach (var e in entries)
        {
            var name = e.FullName;
            if (!seen.Add(name)) throw Damaged("نامی در آن تکرار شده است.");
            if (name == ManifestEntry) manifestEntry = e;
            else if (name == DumpEntry) dump = e;
            else if (name.StartsWith(BlobsPrefix, StringComparison.Ordinal) && IsBlobPath(name[BlobsPrefix.Length..])) blobs.Add((name[BlobsPrefix.Length..], e));
            else throw Damaged($"نام «{Shown(name)}» در بسته پذیرفته نیست.");
            long length, compressed;
            try { (length, compressed) = (e.Length, e.CompressedLength); }
            catch (InvalidDataException) { throw Damaged("اندازهٔ فایلی درون آن خوانده نشد."); }
            if (length < 0 || compressed < 0) throw Damaged("اندازهٔ فایلی درون آن درست نیست.");
            if (length > 1 << 20 && length / Math.Max(compressed, 1) > MaxRatio) throw Damaged("فایلی درون آن بیش از اندازه فشرده شده است.");
            total += length;
            if (total > maxTotalBytes || total > Math.Max(fileLength, 1) * (long)MaxRatio) throw Damaged("حجم بازشدهٔ آن از اندازه بیرون است.");
        }
        if (manifestEntry is null) throw Damaged("manifest.json ندارد.");
        if (dump is null) throw Damaged("نسخهٔ پایگاه داده (database.dump) ندارد.");
        if (manifestEntry.Length > MaxManifestBytes) throw Damaged("manifest.json بیش از اندازه بزرگ است.");
        PackageManifest? m;
        try
        {
            using var s = manifestEntry.Open();
            using var buffer = new MemoryStream();
            BoundedCopySync(s, buffer, manifestEntry.Length);
            m = JsonSerializer.Deserialize<PackageManifest>(buffer.ToArray(), Json.Options);
        }
        catch (JsonException) { throw Damaged("manifest.json خوانده نشد."); }
        catch (InvalidDataException) { throw Damaged("manifest.json خوانده نشد."); }
        if (m is null || m.App != AppName || m.Dump is null || m.Blobs is null || m.Counts is null || string.IsNullOrWhiteSpace(m.Version))
            throw Damaged("manifest.json از روال نیست.");
        if (m.Format != FormatVersion) throw ApiException.BadRequest($"قالب این بسته ({m.Format}) را این نسخهٔ روال نمی‌شناسد.", "package_format");
        if (!Kinds.Contains(m.Kind)) throw Damaged($"نوع «{Shown(m.Kind)}» شناخته نیست.");
        if (m.Dump.File != DumpEntry || m.Dump.Bytes != dump.Length || m.Dump.Sha256 is not { Length: 64 } || !m.Dump.Sha256.All(IsLowerHex))
            throw Damaged("نسخهٔ پایگاه داده با manifest.json نمی‌خواند.");
        if (m.Blobs.Count != blobs.Count || m.Blobs.Bytes != blobs.Sum(b => b.Item2.Length))
            throw Damaged("فایل‌های پیوست با manifest.json نمی‌خوانند.");
        return new Layout(m, dump, blobs);
    }

    private static string Shown(string? s) => s is null ? "" : s.Length > 60 ? s[..60] + "…" : s;

    /// <summary>Copies at most <paramref name="declared"/> bytes (one more is a lie about the size: refused) and returns
    /// the SHA-256 of what was copied.</summary>
    private static async Task<string> BoundedCopy(Stream from, Stream to, long declared, string what, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1 << 16];
        long copied = 0;
        try
        {
            int n;
            while ((n = await from.ReadAsync(buffer, ct)) > 0)
            {
                copied += n;
                if (copied > declared) throw Damaged($"{what} از اندازه‌ای که اعلام کرده بزرگ‌تر است.");
                hash.AppendData(buffer, 0, n);
                await to.WriteAsync(buffer.AsMemory(0, n), ct);
            }
        }
        catch (InvalidDataException) { throw Damaged($"{what} خوانده نشد."); }
        if (copied != declared) throw Damaged($"{what} کوتاه‌تر از اندازهٔ اعلام‌شده است.");
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void BoundedCopySync(Stream from, Stream to, long declared)
    {
        var buffer = new byte[1 << 14];
        long copied = 0;
        int n;
        while ((n = from.Read(buffer)) > 0)
        {
            copied += n;
            if (copied > declared || copied > MaxManifestBytes) throw Damaged("manifest.json از اندازه‌ای که اعلام کرده بزرگ‌تر است.");
            to.Write(buffer, 0, n);
        }
    }

    internal static async Task<string> Sha256(string file, CancellationToken ct)
    {
        await using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(s, ct));
    }

    internal static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>The PostgreSQL programs the server runs itself (pg_dump, pg_restore): db.pgBinDir of raval.json, else PATH.</summary>
internal static class PgTools
{
    public static string Path(RavalOptions o, string name) =>
        string.IsNullOrWhiteSpace(o.Db.PgBinDir) ? name : System.IO.Path.Combine(o.Db.PgBinDir!, OperatingSystem.IsWindows() ? name + ".exe" : name);

    /// <summary>Runs a program (no shell) with the password in PGPASSWORD; throws its last lines of error output when it
    /// fails, and kills it when <paramref name="ct"/> is cancelled. Returns its standard output.</summary>
    public static async Task<string> Run(string file, IEnumerable<string> args, string? password, string appName, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["PGPASSWORD"] = password ?? "";
        psi.Environment["PGCONNECT_TIMEOUT"] = "15";
        psi.Environment["PGAPPNAME"] = appName;
        psi.Environment["PGCLIENTENCODING"] = "UTF8";
        Process process;
        try { process = Process.Start(psi) ?? throw new InvalidOperationException($"{System.IO.Path.GetFileName(file)} اجرا نشد."); }
        catch (System.ComponentModel.Win32Exception e)
        {
            throw new InvalidOperationException($"{System.IO.Path.GetFileName(file)} پیدا نشد ({file}); مسیر db.pgBinDir را در raval.json تنظیم کنید.", e);
        }
        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            try { await process.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                // gone before the caller takes its files away: Windows keeps a dying program's files open, and refuses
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
            var output = await stdout;
            if (process.ExitCode != 0)
            {
                var tail = string.Join('\n', err.Split('\n').Where(l => l.Trim().Length > 0).TakeLast(8));
                throw new InvalidOperationException($"{System.IO.Path.GetFileNameWithoutExtension(file)} با کد {process.ExitCode} پایان یافت: {tail}");
            }
            return output;
        }
    }
}

/// <summary>
/// The PostgreSQL a package or a backup needs: a dump is read only by a pg_restore of its own major version or a newer one
/// (pg_dump writes an archive format the older pg_restore does not know: «unsupported version (1.16) in file header»), and
/// is loaded into a server of that version or newer. A package names the PostgreSQL that wrote it
/// (<see cref="PackageManifest.PgVersion"/>), which is compared with this server's and its pg_restore's when it is
/// uploaded or put among the uploads, when its restore is applied and by <c>raval restore</c> — before anything is
/// stopped or replaced; a backup's dump names none, and pg_restore's refusal of it is said in Persian.
/// </summary>
internal static partial class PgVersions
{
    /// <summary>The major version a version text names («17.11 (Debian 17.11-1.pgdg120+1)» → 17, «pg_restore (PostgreSQL)
    /// 16.9» → 16), or null.</summary>
    public static int? Major(string? text) =>
        text is not null && Number().Match(text) is { Success: true } m && int.TryParse(m.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>The major version of the PostgreSQL server of raval.json's database (server_version_num), or null when it
    /// cannot be asked.</summary>
    public static async Task<int?> Server(RavalOptions o, CancellationToken ct)
    {
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password ?? "", 10));
            await c.OpenAsync(ct);
            var num = await c.ExecuteScalarAsync<string>(new CommandDefinition("show server_version_num", cancellationToken: ct));
            return int.TryParse(num, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n / 10000 : null;
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException) { return null; }
    }

    /// <summary>The major version of the pg_restore this server runs (db.pgBinDir's, else the one on PATH), or null.</summary>
    public static async Task<int?> Restore(RavalOptions o, CancellationToken ct)
    {
        try { return Major(await PgTools.Run(PgTools.Path(o, "pg_restore"), ["--version"], null, "raval-restore", ct)); }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The Persian refusal of a package written by a PostgreSQL newer than this server's
    /// (<paramref name="server"/>) or its pg_restore's (<paramref name="restore"/>), or null when they can restore it (or
    /// it names no version, or neither could be asked).</summary>
    public static string? Refusal(string? packageVersion, int? server, int? restore)
    {
        if (Major(packageVersion) is not { } need) return null;
        static string Fa(int v) => PersianText.ToPersianDigits(v.ToString(CultureInfo.InvariantCulture));
        if (server is { } s && s < need)
            return $"این بسته با PostgreSQL {Fa(need)} ساخته شده و پایگاه دادهٔ این سرور PostgreSQL {Fa(s)} است؛ "
                + $"ابتدا PostgreSQL {Fa(need)} یا تازه‌تر را نصب کنید (بسته‌ای فقط روی PostgreSQL هم‌نسخهٔ خود یا تازه‌تر بازگردانده می‌شود). چیزی جایگزین نشد.";
        if (restore is { } r && r < need)
            return $"این بسته با PostgreSQL {Fa(need)} ساخته شده و pg_restore این سرور از PostgreSQL {Fa(r)} است؛ "
                + $"ابزارهای PostgreSQL {Fa(need)} یا تازه‌تر را نصب کنید و پوشهٔ آن‌ها را در db.pgBinDir در raval.json بنویسید. چیزی جایگزین نشد.";
        return null;
    }

    /// <summary>pg_restore's refusal of a dump whose archive format is newer than it reads, said in Persian (with the
    /// version of the pg_restore that refused, when known); null for any other error.</summary>
    public static string? Unreadable(string error, int? restore)
    {
        if (!error.Contains("unsupported version", StringComparison.OrdinalIgnoreCase) || !error.Contains("file header", StringComparison.OrdinalIgnoreCase))
            return null;
        var which = restore is { } r ? $" (PostgreSQL {PersianText.ToPersianDigits(r.ToString(CultureInfo.InvariantCulture))})" : "";
        return $"نسخهٔ پایگاه دادهٔ این فایل را PostgreSQL تازه‌تری از pg_restore این سرور{which} نوشته است و pg_restore آن را نمی‌خواند؛ "
            + "PostgreSQL هم‌نسخهٔ آن یا تازه‌تر را نصب کنید (و پوشهٔ ابزارهایش را در db.pgBinDir در raval.json بنویسید). چیزی جایگزین نشد.";
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"\d+")]
    private static partial System.Text.RegularExpressions.Regex Number();
}
