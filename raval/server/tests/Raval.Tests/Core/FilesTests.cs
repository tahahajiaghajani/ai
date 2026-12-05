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
            await settings.Set(new StorageSettings { AntivirusCommand = Scanner(noisy: true), AntivirusTimeoutSeconds = 30 }, null);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var clean = await Upload(c, "archive.txt", "many members", "text/plain");
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(25), $"scan took {sw.Elapsed}");
            Assert.Equal("clean", await app.Database.Db.Scalar<string>("select scan_status from core.blobs where id = @id", new { id = clean.Id }));

            // a scanner that does not answer in time: the upload is refused (not accepted unscanned) and nothing is left behind
            await settings.Set(new StorageSettings { AntivirusCommand = Scanner(noisy: false), AntivirusTimeoutSeconds = 2 }, null);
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
            await settings.Set(new StorageSettings(), null);
        }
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
