using System.Net;
using System.Net.Http.Headers;
using System.Text;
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
}
