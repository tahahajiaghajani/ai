using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Raval.App;
using Raval.Core.Http;
using Raval.Modules.Admin;

namespace Raval.Tests.Admin;

/// <summary>
/// The package file itself (docs/spec/DEMO.md §2.1), without a database: a package is read only through its own layout
/// — manifest.json, database.dump and blobs/ab/cd/&lt;sha256&gt; — so a name that would land elsewhere (zip slip), an entry
/// that inflates past its limits (zip bomb), an attachment whose content is not its name or a dump that is not the one
/// its manifest describes refuses the whole file before anything is written outside its own folder.
/// </summary>
public class PackageFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "raval-package-" + Guid.NewGuid().ToString("N")[..12]);

    public PackageFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    private static PackageManifest Manifest(byte[] dump, int blobs = 0, long blobBytes = 0, string? version = null, string kind = "export") =>
        new(1, "raval", kind, version ?? AppInfo.Version, DateTime.UtcNow, "1403/10/04", "abcd1234abcd1234", "raval", "16.4",
            new PackageDump("database.dump", dump.Length, Sha(dump)), new PackageBlobs(blobs, blobBytes),
            new PackageCounts(3, 1, 2, 1, 0, 5, 0), "سازمان آزمایشی");

    /// <summary>A zip with the given entries (name → bytes), each stored or compressed.</summary>
    private string Zip(string name, IEnumerable<(string Name, byte[] Bytes)> entries, CompressionLevel level = CompressionLevel.NoCompression)
    {
        var file = Path.Combine(_dir, name);
        using var fs = File.Create(file);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);
        foreach (var (n, b) in entries)
        {
            var e = zip.CreateEntry(n, level);
            using var s = e.Open();
            s.Write(b);
        }
        return file;
    }

    private static byte[] ManifestBytes(PackageManifest m) => JsonSerializer.SerializeToUtf8Bytes(m, Json.Options);

    private static (string Rel, byte[] Bytes) Blob(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var sha = Sha(bytes);
        return ($"{sha[..2]}/{sha[2..4]}/{sha}", bytes);
    }

    private static void Refused(Action read, string? code = "bad_package")
    {
        var e = Assert.Throws<ApiException>(read);
        Assert.Equal(400, e.Status);
        if (code is not null) Assert.Equal(code, e.Code);
        Assert.Matches("[\u0600-\u06FF]", e.Message); // said in Persian
    }

    [Fact]
    public async Task A_package_is_read_checked_and_unpacked_under_its_own_folder()
    {
        var dump = Encoding.ASCII.GetBytes("PGDMP-not-really-but-hashed");
        var blob = Blob("پیوست آزمایشی");
        var file = Zip("ok.ravbak", [("manifest.json", ManifestBytes(Manifest(dump, 1, blob.Bytes.Length))), ("database.dump", dump), ("blobs/" + blob.Rel, blob.Bytes)]);

        var m = BackupPackage.Inspect(file);
        Assert.Equal("export", m.Kind);
        Assert.Equal("سازمان آزمایشی", m.Organization);
        Assert.Equal(5, m.Counts.Records);
        Assert.Equal(m.Dump.Sha256, (await BackupPackage.Verify(file, CancellationToken.None)).Dump.Sha256);

        var work = Path.Combine(_dir, "work");
        await BackupPackage.Extract(file, work, CancellationToken.None);
        Assert.Equal(dump, File.ReadAllBytes(Path.Combine(work, "database.dump")));
        Assert.Equal(blob.Bytes, File.ReadAllBytes(Path.Combine(work, "blobs", blob.Rel.Replace('/', Path.DirectorySeparatorChar))));
        Assert.Equal(2, Directory.GetFiles(work, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("../../tmp/evil.txt")]
    [InlineData("/etc/evil")]
    [InlineData("C:\\Windows\\evil.dll")]
    [InlineData("blobs/../../evil.txt")]
    [InlineData("blobs/ab/cd/../../../../evil.txt")]
    [InlineData("blobs/ab/cd/ABCDEF0000000000000000000000000000000000000000000000000000000000")]
    [InlineData("blobs/ab/cd/abcd")]
    [InlineData("blobs/")]
    [InlineData("raval.json")]
    public async Task A_name_outside_the_layout_refuses_the_package(string name)
    {
        var dump = Encoding.ASCII.GetBytes("dump");
        var file = Zip("slip.ravbak", [("manifest.json", ManifestBytes(Manifest(dump))), ("database.dump", dump), (name, Encoding.ASCII.GetBytes("x"))]);
        Refused(() => BackupPackage.Inspect(file));
        var work = Path.Combine(_dir, "deep", "work");
        await Assert.ThrowsAsync<ApiException>(() => BackupPackage.Extract(file, work, CancellationToken.None));
        // nothing was written, inside the work folder or beside it
        Assert.False(Directory.Exists(work) && Directory.EnumerateFileSystemEntries(work).Any());
        Assert.False(File.Exists(Path.Combine(_dir, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(_dir, "deep", "evil.txt")));
    }

    [Fact]
    public async Task An_attachment_whose_content_is_not_its_name_is_refused()
    {
        var dump = Encoding.ASCII.GetBytes("dump");
        var real = Blob("اصلی");
        var forged = Encoding.UTF8.GetBytes("جعلی!");
        var file = Zip("forged.ravbak", [("manifest.json", ManifestBytes(Manifest(dump, 1, forged.Length))), ("database.dump", dump), ("blobs/" + real.Rel, forged)]);
        BackupPackage.Inspect(file); // the layout is right
        var e = await Assert.ThrowsAsync<ApiException>(() => BackupPackage.Extract(file, Path.Combine(_dir, "w"), CancellationToken.None));
        Assert.Equal("bad_package", e.Code);
    }

    [Fact]
    public async Task A_dump_that_is_not_the_one_its_manifest_describes_is_refused()
    {
        var dump = Encoding.ASCII.GetBytes("the real dump");
        var other = Encoding.ASCII.GetBytes("another dump!");
        var file = Zip("swapped.ravbak", [("manifest.json", ManifestBytes(Manifest(dump))), ("database.dump", other)]);
        await Assert.ThrowsAsync<ApiException>(() => BackupPackage.Verify(file, CancellationToken.None));
        await Assert.ThrowsAsync<ApiException>(() => BackupPackage.Extract(file, Path.Combine(_dir, "w"), CancellationToken.None));
        // a manifest that names another size refuses at once
        var shorter = Zip("short.ravbak", [("manifest.json", ManifestBytes(Manifest(Encoding.ASCII.GetBytes("x")))), ("database.dump", dump)]);
        Refused(() => BackupPackage.Inspect(shorter));
    }

    [Fact]
    public void Zip_bombs_are_refused_before_anything_is_inflated()
    {
        // an entry that claims far more than its compressed bytes (zeros compress over a thousand times)
        var dump = Encoding.ASCII.GetBytes("dump");
        var zeros = new byte[8 << 20];
        var sha = Sha(zeros);
        var bomb = Zip("bomb.ravbak", [("manifest.json", ManifestBytes(Manifest(dump, 1, zeros.Length))), ("database.dump", dump), ($"blobs/{sha[..2]}/{sha[2..4]}/{sha}", zeros)],
            CompressionLevel.SmallestSize);
        Refused(() => BackupPackage.Inspect(bomb));

        // too many entries, and more bytes unpacked than allowed (limits of the test's size)
        var blobs = Enumerable.Range(0, 3).Select(i => Blob("فایل " + i)).ToList();
        var many = Zip("many.ravbak", [("manifest.json", ManifestBytes(Manifest(dump, 3, blobs.Sum(b => (long)b.Bytes.Length)))), ("database.dump", dump),
            .. blobs.Select(b => ("blobs/" + b.Rel, b.Bytes))]);
        BackupPackage.Inspect(many);
        using (var zip = ZipFile.OpenRead(many))
        {
            Refused(() => BackupPackage.Check(zip, new FileInfo(many).Length, maxEntries: 4));
            Refused(() => BackupPackage.Check(zip, new FileInfo(many).Length, maxTotalBytes: 100));
        }

        // a manifest larger than any of ours
        var huge = Zip("manifest.ravbak", [("manifest.json", new byte[(1 << 20) + 10]), ("database.dump", dump)]);
        Refused(() => BackupPackage.Inspect(huge));
    }

    private static void RefusedForCount(Action read)
    {
        var e = Assert.Throws<ApiException>(read);
        Assert.Equal("bad_package", e.Code);
        Assert.Contains("شمار فایل‌های درون آن از اندازه بیرون است", e.Message);
    }

    private static int EndRecord(byte[] zip)
    {
        for (var i = zip.Length - 22; i >= 0; i--)
            if (BinaryPrimitives.ReadUInt32LittleEndian(zip.AsSpan(i)) == 0x06054b50) return i;
        throw new InvalidOperationException("no end record");
    }

    [Fact]
    public void A_package_declaring_more_entries_than_it_can_hold_is_refused_from_its_end_record()
    {
        var dump = Encoding.ASCII.GetBytes("dump");
        var blob = Blob("پیوست");
        var file = Zip("small.ravbak", [("manifest.json", ManifestBytes(Manifest(dump, 1, blob.Bytes.Length))), ("database.dump", dump), ("blobs/" + blob.Rel, blob.Bytes)]);
        using (var fs = File.OpenRead(file)) Assert.Equal(3, BackupPackage.DeclaredEntries(fs));
        BackupPackage.Inspect(file);
        var bytes = File.ReadAllBytes(file);
        var end = EndRecord(bytes);

        // the end record rewritten to declare 60 000 entries, more than a file of a kilobyte holds: refused for the
        // count, not after .NET has read the central directory looking for them
        var lying = (byte[])bytes.Clone();
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(end + 8), 60_000);
        BinaryPrimitives.WriteUInt16LittleEndian(lying.AsSpan(end + 10), 60_000);
        var sixty = Path.Combine(_dir, "sixty.ravbak");
        File.WriteAllBytes(sixty, lying);
        RefusedForCount(() => BackupPackage.Inspect(sixty));

        // a Zip64 end record (and its locator) declaring six billion entries, the old record saturated to point at it
        var record = new byte[56];
        BinaryPrimitives.WriteUInt32LittleEndian(record, 0x06064b50);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(4), 44);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(12), 45);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(14), 45);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(24), 6_000_000_000);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(32), 6_000_000_000);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(40), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(end + 12)));
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(48), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(end + 16)));
        var locator = new byte[20];
        BinaryPrimitives.WriteUInt32LittleEndian(locator, 0x07064b50);
        BinaryPrimitives.WriteUInt64LittleEndian(locator.AsSpan(8), (ulong)end);
        BinaryPrimitives.WriteUInt32LittleEndian(locator.AsSpan(16), 1);
        var saturated = bytes[end..];
        BinaryPrimitives.WriteUInt16LittleEndian(saturated.AsSpan(8), ushort.MaxValue);
        BinaryPrimitives.WriteUInt16LittleEndian(saturated.AsSpan(10), ushort.MaxValue);
        var billions = Path.Combine(_dir, "billions.ravbak");
        File.WriteAllBytes(billions, [.. bytes[..end], .. record, .. locator, .. saturated]);
        using (var fs = File.OpenRead(billions)) Assert.Equal(6_000_000_000, BackupPackage.DeclaredEntries(fs));
        RefusedForCount(() => BackupPackage.Inspect(billions));

        // a locator pointing at no Zip64 record is not a zip, as .NET reads it
        BinaryPrimitives.WriteUInt64LittleEndian(locator.AsSpan(8), 3);
        var astray = Path.Combine(_dir, "astray.ravbak");
        File.WriteAllBytes(astray, [.. bytes[..end], .. record, .. locator, .. saturated]);
        using (var fs = File.OpenRead(astray)) Assert.Null(BackupPackage.DeclaredEntries(fs));
        Refused(() => BackupPackage.Inspect(astray));
    }

    [Fact]
    public void A_package_of_more_entries_than_the_old_end_record_holds_is_counted_from_its_Zip64_record()
    {
        // .NET writes a Zip64 end record past 65 535 entries: the count is read from it, and one entry fewer allowed
        // refuses the file having read its last kilobytes only — not the central directory, most of the file
        const int n = 65_600;
        var dump = Encoding.ASCII.GetBytes("dump");
        var file = Path.Combine(_dir, "large.ravbak");
        var digest = new byte[32];
        var random = new Random(7);
        using (var fs = File.Create(file))
        using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
        {
            using (var m = zip.CreateEntry("manifest.json").Open()) m.Write(ManifestBytes(Manifest(dump, n, 0)));
            using (var d = zip.CreateEntry("database.dump", CompressionLevel.NoCompression).Open()) d.Write(dump);
            var names = new HashSet<string>();
            while (names.Count < n)
            {
                random.NextBytes(digest);
                var hex = Convert.ToHexStringLower(digest);
                if (names.Add(hex)) zip.CreateEntry($"blobs/{hex[..2]}/{hex[2..4]}/{hex}", CompressionLevel.NoCompression);
            }
        }
        using (var fs = File.OpenRead(file)) Assert.Equal(n + 2, BackupPackage.DeclaredEntries(fs));
        Assert.Equal(n, BackupPackage.Inspect(file).Blobs.Count);

        using (var counted = new ReadCounter(File.OpenRead(file)))
        {
            RefusedForCount(() => BackupPackage.OpenZip(counted, maxEntries: n + 1).Dispose());
            Assert.True(counted.BytesRead < 70_000, $"{counted.BytesRead} bytes of {counted.Length} read");
        }
        using (var counted = new ReadCounter(File.OpenRead(file)))
        using (var zip = BackupPackage.OpenZip(counted, maxEntries: n + 2))
            Assert.Equal(n + 2, zip.Entries.Count);
    }

    /// <summary>A file read through, the bytes read counted.</summary>
    private sealed class ReadCounter(Stream inner) : Stream
    {
        public long BytesRead { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Counted(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Counted(inner.Read(buffer));
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int Counted(int n)
        {
            BytesRead += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }

    [Fact]
    public void What_is_not_a_package_says_so_in_Persian()
    {
        var text = Path.Combine(_dir, "text.ravbak");
        File.WriteAllText(text, "not a zip at all");
        Refused(() => BackupPackage.Inspect(text));
        var dump = Encoding.ASCII.GetBytes("dump");
        Refused(() => BackupPackage.Inspect(Zip("nomanifest.ravbak", [("database.dump", dump)])));
        Refused(() => BackupPackage.Inspect(Zip("nodump.ravbak", [("manifest.json", ManifestBytes(Manifest(dump)))])));
        Refused(() => BackupPackage.Inspect(Zip("kind.ravbak", [("manifest.json", ManifestBytes(Manifest(dump, kind: "other"))), ("database.dump", dump)])));
        Refused(() => BackupPackage.Inspect(Zip("app.ravbak", [("manifest.json", ManifestBytes(Manifest(dump) with { App = "other" })), ("database.dump", dump)])));
        Refused(() => BackupPackage.Inspect(Zip("format.ravbak", [("manifest.json", ManifestBytes(Manifest(dump) with { Format = 2 })), ("database.dump", dump)])), "package_format");
    }

    [Fact]
    public void A_newer_version_is_told_apart_from_this_one_and_older_ones()
    {
        Assert.True(StagedRestore.Newer("99.0.0"));
        Assert.True(StagedRestore.Newer("1.2.0", "1.1.9"));
        Assert.True(StagedRestore.Newer("1.10.0+abc", "1.9.0"));
        Assert.False(StagedRestore.Newer(AppInfo.Version));
        Assert.False(StagedRestore.Newer("0.0.1"));
        Assert.False(StagedRestore.Newer("1.1.0-beta", "1.1.0"));
        Assert.False(StagedRestore.Newer("not a version"));
    }

    [Fact]
    public void The_entry_list_keeps_Ravals_objects_and_refuses_what_Raval_never_makes()
    {
        string[] lines =
        [
            "245; 2615 16388 SCHEMA - core raval",
            "246; 0 0 COMMENT - SCHEMA core raval",
            "247; 2615 2200 SCHEMA - public pg_database_owner",
            "248; 0 0 COMMENT - SCHEMA public pg_database_owner",
            "2; 3079 16390 EXTENSION - citext ",
            "3; 0 0 COMMENT - EXTENSION citext ",
            "300; 1259 16400 TABLE core settings raval",
            "301; 0 16400 TABLE DATA core settings raval",
            "302; 1255 16500 FUNCTION core tehran_time(timestamp with time zone) raval",
            "303; 2606 16600 CONSTRAINT core settings settings_pkey raval",
            "304; 0 0 ACL - SCHEMA core raval",
        ];
        var schemas = new HashSet<string> { "core", "iam" };
        var (keep, problems) = RestoreToc.Filter(lines.Select(l => RestoreToc.Parse(l)!), schemas);
        Assert.Empty(problems);
        Assert.Equal(new[] { 245, 246, 300, 301, 302, 303 }, keep.Select(e => e.Id));

        string[] refused =
        [
            "400; 3466 16700 EVENT TRIGGER - grab_ddl raval",
            "401; 2328 16701 FOREIGN DATA WRAPPER - fdw raval",
            "402; 1417 16702 SERVER - elsewhere raval",
            "403; 1418 16703 USER MAPPING - USER MAPPING raval SERVER elsewhere raval",
            "404; 1259 16704 FOREIGN TABLE core remote raval",
            "405; 6104 16705 PUBLICATION - pub raval",
            "406; 2612 16706 PROCEDURAL LANGUAGE - plperlu raval",
            "407; 1255 16707 FUNCTION evil f() raval",
            "408; 2615 16708 SCHEMA - evil raval",
            "409; 1259 16709 TABLE public sneaky raval",
            "410; 2618 16710 RULE core settings r raval",
            "411; 2605 16711 CAST - CAST (text AS core.x) raval",
        ];
        var (kept, found) = RestoreToc.Filter(refused.Select(l => RestoreToc.Parse(l)!), schemas);
        Assert.Empty(kept);
        Assert.Equal(refused.Length, found.Count);
        Assert.Contains(found, p => p.Contains("event trigger"));
        Assert.Contains(found, p => p.Contains("foreign server"));
        Assert.Contains(found, p => p.Contains("procedural language"));
    }

    [Fact]
    public void A_functions_language_is_read_from_the_script_pg_restore_writes()
    {
        var sql = """
            --
            -- Name: f(integer); Type: FUNCTION; Schema: core; Owner: raval
            --

            CREATE FUNCTION core.f(x integer) RETURNS integer
                LANGUAGE plpgsql IMMUTABLE
                AS $$ begin return x; end $$;

            --
            -- Name: g(); Type: FUNCTION; Schema: core; Owner: raval
            --

            CREATE FUNCTION core.g() RETURNS integer
                LANGUAGE internal
                AS $$int4inc$$;

            --
            -- Name: p(); Type: PROCEDURE; Schema: core; Owner: raval
            --

            CREATE PROCEDURE core.p()
                LANGUAGE "plperlu"
                AS $$ system("id") $$;
            """;
        var langs = RestoreToc.Languages(sql);
        Assert.Equal(new List<(string, string)> { ("core.f(integer)", "plpgsql"), ("core.g()", "internal"), ("core.p()", "plperlu") }, langs);
    }
}
