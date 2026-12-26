using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Settings;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

public class FilesTests(TestApp app) : IClassFixture<TestApp>
{
    private static async Task<(Guid Id, string Type)> Upload(HttpClient c, string name, string text, string claimedType)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = MediaTypeHeaderValue.Parse(claimedType);
        content.Add(file, "file", name);
        var r = await (await c.PostAsync("/api/files", content)).Json();
        return (Guid.Parse(r[0]!["id"]!.GetValue<string>()), r[0]!["contentType"]!.GetValue<string>());
    }

    private static string Csp(HttpResponseMessage r) => string.Join(";", r.Headers.TryGetValues("Content-Security-Policy", out var v) ? v : []);

    [DbFact]
    public async Task UploadsNeverRenderAsPagesOfTheSite()
    {
        await app.CreateUser("files_user");
        var c = await app.Login("files_user");
        var script = await Upload(c, "p.mjs", "fetch('/api/me')", "text/javascript");
        var page = await Upload(c, "page.html", $"<script src=\"/api/files/{script.Id}\"></script>", "text/html");
        var svg = await Upload(c, "logo.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"><script>alert(1)</script></svg>", "image/svg+xml");
        var fakeImage = await Upload(c, "photo.png", "<html><script>alert(1)</script></html>", "text/html");
        var pdf = await Upload(c, "letter.pdf", "%PDF-1.4 test", "application/pdf");

        // the stored type follows the extension, not what the uploader claimed
        Assert.Equal("application/octet-stream", script.Type);
        Assert.Equal("image/png", fakeImage.Type);

        // pages, SVG and scripts are attachments in a sandbox; a script is never served with a script type
        foreach (var id in new[] { script.Id, page.Id, svg.Id })
        {
            using var r = await c.GetAsync($"/api/files/{id}");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("attachment", r.Content.Headers.ContentDisposition?.DispositionType);
            Assert.Contains("sandbox", Csp(r));
        }
        using (var r = await c.GetAsync($"/api/files/{script.Id}"))
            Assert.Equal("application/octet-stream", r.Content.Headers.ContentType!.MediaType);

        // raster images show inline with their own type, sandboxed, whatever the upload claimed
        using (var r = await c.GetAsync($"/api/files/{fakeImage.Id}"))
        {
            Assert.Null(r.Content.Headers.ContentDisposition);
            Assert.Equal("image/png", r.Content.Headers.ContentType!.MediaType);
            Assert.Contains("sandbox", Csp(r));
        }

        // PDF opens inline (the browser's viewer); download=true still downloads
        using (var r = await c.GetAsync($"/api/files/{pdf.Id}"))
        {
            Assert.Null(r.Content.Headers.ContentDisposition);
            Assert.Equal("application/pdf", r.Content.Headers.ContentType!.MediaType);
        }
        using (var r = await c.GetAsync($"/api/files/{pdf.Id}?download=true"))
            Assert.Equal("attachment", r.Content.Headers.ContentDisposition?.DispositionType);
    }

    /// <summary>A stand-in antivirus command: <paramref name="noisy"/> prints far more than a pipe holds, otherwise it hangs.</summary>
    private string Scanner(bool noisy)
    {
        var dir = Path.Combine(app.Options.DataDir, "scanners");
        Directory.CreateDirectory(dir);
        if (OperatingSystem.IsWindows())
        {
            var path = Path.Combine(dir, noisy ? "noisy.cmd" : "hung.cmd");
            File.WriteAllText(path, noisy
                ? "@echo off\r\nfor /L %%i in (1,1,6000) do @echo scanning-member-%%i-of-a-large-archive-.................................\r\nexit /b 0\r\n"
                : "@echo off\r\nping -n 60 127.0.0.1 >nul\r\nexit /b 0\r\n");
            return $"\"{path}\" {{file}}";
        }
        var sh = Path.Combine(dir, noisy ? "noisy.sh" : "hung.sh");
        File.WriteAllText(sh, noisy
            ? "#!/bin/sh\nyes scanning-member-of-a-large-archive................................. | head -n 6000\nexit 0\n"
            : "#!/bin/sh\nsleep 60\nexit 0\n");
        File.SetUnixFileMode(sh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return $"{sh} {{file}}";
    }

    [DbFact]
    public async Task TheAntivirusHookNeitherHangsNorWavesFilesThrough()
    {
        await app.CreateUser("av_user");
        var c = await app.Login("av_user");
        var settings = app.Services.GetRequiredService<SettingsService>();
        try
        {
            // a scanner that reports a lot (one line per archive member) finishes and its verdict counts
            app.Options.Storage.AntivirusCommand = Scanner(noisy: true);
            await settings.Set(new StorageSettings { AntivirusTimeoutSeconds = 30 }, null);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var clean = await Upload(c, "archive.txt", "many members", "text/plain");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(25), $"scan took {sw.Elapsed}");
            Assert.Equal("clean", await app.Database.Db.Scalar<string>("select scan_status from core.blobs where id = @id", new { id = clean.Id }));

            // a scanner that does not answer in time: the upload is refused (not accepted unscanned) and nothing is left behind
            app.Options.Storage.AntivirusCommand = Scanner(noisy: false);
            await settings.Set(new StorageSettings { AntivirusTimeoutSeconds = 2 }, null);
            using var content = new MultipartFormDataContent();
            content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("payload")), "file", "late.txt");
            sw.Restart();
            var r = await c.PostAsync("/api/files", content);
            Assert.Equal(503, (int)r.StatusCode);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"refusal took {sw.Elapsed}");
            Assert.False(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.blobs where file_name = 'late.txt')"));
            Assert.True(await Eventually(() => !Directory.EnumerateFiles(app.Options.TempDir, "*.upload").Any()));
        }
        finally
        {
            app.Options.Storage.AntivirusCommand = null;
            await settings.Set(new StorageSettings(), null);
        }
    }

    /// <summary>
    /// The program the service runs on every upload is raval.json's (machine configuration), never one the database
    /// names: the database is what a restored package and the application's own account write, and an antivirus command
    /// stored there would run anything as the service's account. A command an earlier version stored in the settings is
    /// not run; the Operations page and the health check tell the administrators it is there until the section is saved.
    /// </summary>
    [DbFact]
    public async Task TheAntivirusCommandComesFromRavalJsonNeverFromTheDatabase()
    {
        await app.CreateUser("av_db_user");
        await app.CreateUser("av_db_admin", admin: true);
        var c = await app.Login("av_db_user");
        var admin = await app.Login("av_db_admin");
        var settings = app.Services.GetRequiredService<SettingsService>();
        var marker = Path.Combine(app.Options.DataDir, "scanners", "ran-from-the-database");
        Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
        var command = OperatingSystem.IsWindows()
            ? $"cmd.exe /c echo ran > \"{marker}\" & rem {{file}}"
            : $"/bin/sh -c \"touch '{marker}'\" {{file}}";
        try
        {
            // what an earlier version (or a package) left in the storage settings, in either spelling of the key
            foreach (var key in new[] { "antivirusCommand", "AntivirusCommand" })
            {
                await app.Database.Db.Exec("insert into core.settings (key, value) values ('storage', jsonb_build_object(@key, @command)) " +
                                           "on conflict (key) do update set value = excluded.value", new { key, command });
                settings.Invalidate();
                var file = await Upload(c, $"note-{key}.txt", "hello", "text/plain");
                Assert.Equal("skipped", await app.Database.Db.Scalar<string>("select scan_status from core.blobs where id = @id", new { id = file.Id }));
                Assert.False(File.Exists(marker), "a command stored in the database ran");
            }

            // the administrators are told it is no longer run
            var shown = await (await admin.GetAsync("/api/admin/antivirus")).Json();
            Assert.Null(shown["command"]);
            Assert.Equal(command, shown["earlier"]!.GetValue<string>());
            var health = await (await admin.GetAsync("/api/admin/health")).Json();
            Assert.Contains(health["checks"]!.AsArray(), x => x!["key"]!.GetValue<string>() == "antivirus" && x["status"]!.GetValue<string>() == "warning");
            Assert.Equal(403, (int)(await c.GetAsync("/api/admin/antivirus")).StatusCode);

            // raval.json's command runs; saving the section leaves the earlier one behind
            app.Options.Storage.AntivirusCommand = Scanner(noisy: true);
            var scanned = await Upload(c, "scanned.txt", "hello", "text/plain");
            Assert.Equal("clean", await app.Database.Db.Scalar<string>("select scan_status from core.blobs where id = @id", new { id = scanned.Id }));
            await settings.Update<StorageSettings>(s => s.MaxUploadMb = 50, null);
            shown = await (await admin.GetAsync("/api/admin/antivirus")).Json();
            Assert.Null(shown["earlier"]);
            Assert.Equal(app.Options.Storage.AntivirusCommand, shown["command"]!.GetValue<string>());
            health = await (await admin.GetAsync("/api/admin/health")).Json();
            Assert.DoesNotContain(health["checks"]!.AsArray(), x => x!["key"]!.GetValue<string>() == "antivirus");
        }
        finally
        {
            app.Options.Storage.AntivirusCommand = null;
            await settings.Set(new StorageSettings(), null);
        }
    }

    /// <summary>
    /// A file row names its content in the store, never a path: a storage path that is rooted, climbs out of the store or
    /// names another content's file — what a restored package or the database's account could write — serves nothing
    /// (404, whoever may read the row) and its collection deletes no file but the store's. Its own path serves it, written
    /// with either separator (Windows writes «\»).
    /// </summary>
    [DbFact]
    public async Task AFileRowNeverNamesAFileOutsideTheStore()
    {
        await app.CreateUser("path_user");
        var c = await app.Login("path_user");
        var secret = Path.Combine(app.Options.DataDir, "secret-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(secret, "TOP-SECRET");
        var file = await Upload(c, "mine.txt", "my own text", "text/plain");
        var other = await Upload(c, "other.txt", "another text", "text/plain");
        async Task<string> StoragePathOf(Guid id) => (await app.Database.Db.Scalar<string>("select storage_path from core.blobs where id = @id", new { id }))!;
        var own = await StoragePathOf(file.Id);
        foreach (var path in new[] { secret, Path.GetRelativePath(app.Options.BlobsDir, secret), await StoragePathOf(other.Id), "../../" + own })
        {
            await app.Database.Db.Exec("update core.blobs set storage_path = @path where id = @id", new { path, id = file.Id });
            using var r = await c.GetAsync($"/api/files/{file.Id}");
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{path}: {(int)r.StatusCode} {body}");
            Assert.DoesNotContain("TOP-SECRET", body);
            Assert.DoesNotContain("another text", body);
        }
        foreach (var path in new[] { own.Replace('\\', '/'), own.Replace('/', '\\') })
        {
            await app.Database.Db.Exec("update core.blobs set storage_path = @path where id = @id", new { path, id = file.Id });
            using var r = await c.GetAsync($"/api/files/{file.Id}");
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("my own text", await r.Content.ReadAsStringAsync());
        }

        // collecting a row that names a file outside the store deletes the row, not the file
        var doomed = await Upload(c, "doomed.txt", "doomed text", "text/plain");
        await app.Database.Db.Exec("update core.blobs set storage_path = @secret where id = @id", new { secret, id = doomed.Id });
        await app.Services.GetRequiredService<Raval.Core.Storage.BlobStore>().Collect([doomed.Id]);
        Assert.False(await app.Database.Db.Scalar<bool>("select exists(select 1 from core.blobs where id = @id)", new { id = doomed.Id }));
        Assert.Equal("TOP-SECRET", File.ReadAllText(secret));
    }

    /// <summary>
    /// A file row's storage path in the Windows forms a restored package could write — a share, a device or extended-length
    /// path, a reserved device name, a trailing dot or space (which Windows strips, reaching another file), an alternate data
    /// stream, a short 8.3 name, another case, mixed separators, a climb, a drive — names no file of the store: only the
    /// store's own path of the row's content does, with either separator. Path logic, the same on every platform.
    /// </summary>
    [Fact]
    public void AStoragePathInAnyWindowsFormNamesNoFileButTheStoresOwn()
    {
        var blobs = app.Services.GetRequiredService<Raval.Core.Storage.BlobStore>();
        var sha = new string('a', 60) + "0f9e";
        var own = Raval.Core.Storage.BlobStore.StorePath(sha)!;
        Assert.Equal($"aa/aa/{sha}", own);
        string Of(string path) => blobs.PathOf(new Raval.Core.Storage.BlobInfo { Id = Guid.NewGuid(), Sha256 = sha, StoragePath = path });
        Assert.Equal(Path.GetFullPath(Path.Combine(app.Options.BlobsDir, "aa", "aa", sha)), Of(own));
        Assert.Equal(Of(own), Of(own.Replace('/', '\\')));
        var w = own.Replace('/', '\\');
        string[] refused =
        [
            "", sha, "aa/" + sha, $"\\\\nas\\share\\{w}", $"//nas/share/{own}", $"\\\\?\\C:\\blobs\\{w}", $"\\\\?\\UNC\\nas\\share\\{w}",
            $"\\\\.\\C:\\{w}", @"\\.\pipe\raval", "CON", "NUL", "COM1", $"aa/aa/CON", $"aa/aa/{sha}.", $"aa/aa/{sha} ", $"aa/aa/{sha}::$DATA",
            $"aa/aa/{sha}:hidden", "AA/AA/" + sha, own.ToUpperInvariant(), "aa/aa/AAAAAA~1", $"aa\\aa/{sha}/", $"aa//aa/{sha}", $"./aa/aa/{sha}",
            $"aa/aa/../aa/{sha}", $"../blobs/{own}", $"/{own}", $"\\{w}", $"C:{w}", $"C:\\{w}", Path.Combine(app.Options.BlobsDir, own),
        ];
        foreach (var path in refused)
            Assert.Throws<Raval.Core.Storage.BlobFileMissingException>(() => Of(path));
        // a content that is no SHA-256 in lower-case hex has no store path at all
        foreach (var bad in new[] { sha.ToUpperInvariant(), sha[..63], sha + "0", "../" + sha[3..], new string('g', 64), "۰" + sha[1..] })
            Assert.Null(Raval.Core.Storage.BlobStore.StorePath(bad));
    }

    /// <summary>
    /// A symbolic link (or, on Windows, a junction) inside the store — the file itself, or one of its two folders — is not the
    /// row's content: following it would serve a file elsewhere on the server (or reach a share with the service's Windows
    /// credentials). Such a file answers 404 and its target is left as it was; the content put back serves again.
    /// </summary>
    [DbFact]
    public async Task ALinkInsideTheStoreServesNothing()
    {
        await app.CreateUser("link_user");
        var c = await app.Login("link_user");
        var outside = Path.Combine(app.Options.DataDir, "outside-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        var secret = Path.Combine(outside, "secret.txt");
        File.WriteAllText(secret, "TOP-SECRET");
        var file = await Upload(c, "linked.txt", "linked own text", "text/plain");
        var rel = (await app.Database.Db.Scalar<string>("select storage_path from core.blobs where id = @id", new { id = file.Id }))!.Replace('\\', '/');
        var full = Path.Combine(app.Options.BlobsDir, rel.Replace('/', Path.DirectorySeparatorChar));
        var folder = Path.GetDirectoryName(full)!;
        var aside = folder + ".aside";
        var kept = full + ".kept";
        File.Move(full, kept);
        async Task NotServed(string what)
        {
            using var r = await c.GetAsync($"/api/files/{file.Id}?download=true");
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{what}: {(int)r.StatusCode} {body}");
            Assert.DoesNotContain("TOP-SECRET", body);
        }
        try
        {
            // the file a link to another file
            Links.ToFile(full, secret);
            await NotServed("a file link");
            File.Delete(full);

            // its folder a link to another folder that holds a file of its name
            Directory.Move(folder, aside);
            File.Copy(secret, Path.Combine(outside, Path.GetFileName(full)));
            Links.ToFolder(folder, outside);
            await NotServed("a folder link");
            Directory.Delete(folder);
            Directory.Move(aside, folder);
            Assert.Equal("TOP-SECRET", File.ReadAllText(secret));
        }
        finally
        {
            if (new FileInfo(full).LinkTarget is not null) File.Delete(full);
            if (new DirectoryInfo(folder).LinkTarget is not null) Directory.Delete(folder);
            if (Directory.Exists(aside) && !Directory.Exists(folder)) Directory.Move(aside, folder);
            if (File.Exists(kept) && !File.Exists(full)) File.Move(kept, full);
        }
        using var back = await c.GetAsync($"/api/files/{file.Id}");
        Assert.Equal(HttpStatusCode.OK, back.StatusCode);
        Assert.Equal("linked own text", await back.Content.ReadAsStringAsync());
        Directory.Delete(outside, true);
    }

    private static async Task<bool> Eventually(Func<bool> check)
    {
        for (var i = 0; i < 50; i++)
        {
            if (check()) return true;
            await Task.Delay(100);
        }
        return check();
    }
}

public class BlobNameTests
{
    [Theory]
    [InlineData(@"C:\Users\clerk\Desktop\گزارش.pdf", "گزارش.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("a:b?.pdf", "a_b_.pdf")] // Windows' Path.GetFileName dropped "a:", Linux kept ':' and '?'
    [InlineData("نامه «فوری»|نسخه*2 <نهایی>.docx", "نامه «فوری»_نسخه_2 _نهایی_.docx")]
    [InlineData("tab\tname\".txt", "tab_name_.txt")]
    [InlineData("", "file")]
    [InlineData("folder/", "file")]
    // Windows drops a name's trailing dots and spaces when it saves the file: «setup.exe.» is setup.exe
    [InlineData("setup.exe.", "setup.exe")]
    [InlineData("setup.exe ", "setup.exe")]
    [InlineData("setup.exe . .", "setup.exe")]
    [InlineData("نامهٔ نهایی.pdf..", "نامهٔ نهایی.pdf")]
    [InlineData(". .", "file")]
    public void Stored_names_are_the_same_on_every_system(string uploaded, string stored) =>
        Assert.Equal(stored, Raval.Core.Storage.BlobStore.SafeName(uploaded));
}
