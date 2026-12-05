using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>Security trimming of the documents module in the less common paths: item filters under unique
/// permissions, versions readers may open, approval of the reviewed version, recycle bin and upload messages.</summary>
public class SecurityTests(TestApp app) : IClassFixture<TestApp>
{
    private async Task<(HttpClient Admin, Guid Ws)> Setup(string key)
    {
        await app.CreateUser(key + "_admin", admin: true);
        var admin = await app.Login(key + "_admin");
        return (admin, await Workspace(admin, key));
    }

    private async Task<(Guid Id, HttpClient Client)> Person(string username)
    {
        var id = await app.CreateUser(username);
        return (id, await app.Login(username));
    }

    private static long Total(JsonNode list) => list["total"]!.GetValue<long>();

    [DbFact]
    public async Task RowFiltersStillApplyUnderUniquePermissions()
    {
        var (admin, ws) = await Setup("rfu");
        var lib = await Library(admin, ws, "files");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("rfu_reader");
        var (managerId, _) = await Person("rfu_manager");
        var (editorId, editor) = await Person("rfu_editor");
        // the reader may read only documents named «عمومی…»; the editor reads everything but edits only their own documents
        await Grant(admin, libSec, readerId, Read, rowFilter: JsonNode.Parse("""{"field":"name","op":"startsWith","value":"عمومی"}"""));
        await Grant(admin, libSec, editorId, Read);
        await Grant(admin, libSec, editorId, Contribute, rowFilter: JsonNode.Parse("""{"field":"createdBy","op":"isMe"}"""));

        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "وام‌های کلان" }))["id"].G();
        var open = await UploadId(admin, lib, "عمومی-بخشنامه.txt", "بخشنامهٔ عمومی وام‌های کلان برای همهٔ شعب", folder);
        var secret = await UploadId(admin, lib, "مصوبه-کمیته.txt", "مصوبهٔ محرمانهٔ کمیتهٔ اعتباری دربارهٔ وام‌های کلان", folder);
        var single = await UploadId(admin, lib, "صورت-جلسه.txt", "صورت‌جلسهٔ محرمانهٔ هیئت‌مدیره دربارهٔ وام‌های کلان");
        await WaitJobs(app);
        Assert.Equal(1, Total(await reader.GetJson($"/api/documents?libraryId={lib}&recursive=true")));
        Assert.Equal(403, (int)(await editor.PutAsJsonAsync($"/api/documents/{open}", new { title = "تغییر" })).StatusCode);

        // the credit committee is added to the folder and to one document: inheritance is broken with a copy of the
        // library's assignments, the reader's row filter included
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G();
        await Grant(admin, folderSec, managerId, Read);
        var docSec = (await admin.PostJson($"/api/documents/{single}/securable", new { }))["securableId"].G();
        await Grant(admin, docSec, managerId, Read);

        var list = await reader.GetJson($"/api/documents?libraryId={lib}&recursive=true");
        Assert.Equal(1, Total(list));
        Assert.Equal([open], list["items"]!.AsArray().Select(x => x!["id"].G()));
        Assert.Equal(200, (int)(await reader.GetAsync($"/api/documents/{open}")).StatusCode);
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{secret}")).StatusCode);
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{single}")).StatusCode);
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{secret}/content")).StatusCode);
        Assert.Equal([open], DocumentIds(await Search(reader, "وام‌های کلان")));
        var libs = (await reader.GetJson($"/api/libraries?workspaceId={ws}")).AsArray();
        Assert.Equal(1, libs.Single(l => l!["id"].G() == lib)!["documents"]!.GetValue<long>());
        Guid blob;
        await using (var c = await app.Database.Db.OpenAsync())
            blob = await c.ExecuteScalarAsync<Guid>("select blob_id from docs.document_versions where document_id = @secret", new { secret });
        Assert.Equal(403, (int)(await reader.GetAsync($"/api/files/{blob}")).StatusCode);
        // other rights keep their filters too: the editor still edits only their own documents in the folder
        Assert.Equal(3, Total(await editor.GetJson($"/api/documents?libraryId={lib}&recursive=true")));
        Assert.Equal(403, (int)(await editor.PutAsJsonAsync($"/api/documents/{open}", new { title = "تغییر" })).StatusCode);
        Assert.DoesNotContain("edit", (await editor.GetJson($"/api/documents/{secret}"))["permissions"]!.AsArray().Select(x => x.S()));
        var own = await UploadId(editor, lib, "یادداشت.txt", "یادداشت ویرایشگر", folder);
        await editor.PutJson($"/api/documents/{own}", new { title = "یادداشت من" });

        // the committee member's own (unfiltered) grant on the folder still works
        var manager = await app.Login("rfu_manager");
        Assert.Equal(200, (int)(await manager.GetAsync($"/api/documents/{secret}")).StatusCode);
        Assert.Equal(200, (int)(await manager.GetAsync($"/api/documents/{single}")).StatusCode);
    }

    [DbFact]
    public async Task ReadersNeverOpenDraftOrRejectedVersions()
    {
        var (admin, ws) = await Setup("drv");
        var lib = await Library(admin, ws, "policies", new { versioning = "major_minor", contentApproval = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (authorId, author) = await Person("drv_author");
        var (approverId, approver) = await Person("drv_approver");
        var (readerId, reader) = await Person("drv_reader");
        await Grant(admin, libSec, authorId, Contribute);
        await Grant(admin, libSec, approverId, Approve);
        await Grant(admin, libSec, readerId, Read);

        async Task<Guid> Current(Guid d) => (await author.GetJson($"/api/documents/{d}"))["currentVersionId"].G();
        async Task Publish(Guid d)
        {
            await author.PostJson($"/api/documents/{d}/submit", new { versionId = await Current(d) });
            await approver.PostJson($"/api/documents/{d}/approve", new { versionId = await Current(d), comment = "" });
        }

        // 0.1 holds a confidential table; 0.2 is what gets published as 1.0
        var doc = (await Upload(author, lib, "policy.txt", TestFiles.Utf8("پیش‌نویس با جدول محرمانهٔ حقوق مدیران"), fields: new() { ["comment"] = "جدول محرمانه" }))["documentId"].G();
        var draft = await Current(doc);
        (await NewVersion(author, doc, "policy.txt", TestFiles.Utf8("سیاست اعتباری نهایی"))).EnsureSuccessStatusCode();
        await Publish(doc);
        Assert.Equal("1.0", (await reader.GetJson($"/api/documents/{doc}"))["versionLabel"].S());

        // the current version is the published one: readers still get published versions only
        Assert.Equal(["1.0"], (await reader.GetJson($"/api/documents/{doc}/versions")).AsArray().Select(v => v!["label"].S()));
        foreach (var route in new[] { "preview", "content", "download" })
            Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{doc}/{route}?versionId={draft}")).StatusCode);

        // a rejected major version stays hidden once a later one is approved
        (await NewVersion(author, doc, "policy.txt", TestFiles.Utf8("نسخهٔ ردشده با سقف نادرست"))).EnsureSuccessStatusCode();
        await author.PostJson($"/api/documents/{doc}/submit", new { versionId = await Current(doc) });
        var rejected = await Current(doc);
        await approver.PostJson($"/api/documents/{doc}/reject", new { versionId = rejected, comment = "سقف نادرست است" });
        (await NewVersion(author, doc, "policy.txt", TestFiles.Utf8("سیاست اعتباری اصلاح‌شده"))).EnsureSuccessStatusCode();
        await Publish(doc);
        Assert.Equal(["3.0", "1.0"], (await reader.GetJson($"/api/documents/{doc}/versions")).AsArray().Select(v => v!["label"].S()));
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{doc}/content?versionId={rejected}")).StatusCode);
        // people who may edit or approve see every version
        Assert.Equal(["3.0", "2.0", "1.0", "0.1"], (await approver.GetJson($"/api/documents/{doc}/versions")).AsArray().Select(v => v!["label"].S()));
        Assert.Equal(200, (int)(await approver.GetAsync($"/api/documents/{doc}/content?versionId={draft}")).StatusCode);
    }

    [DbFact]
    public async Task ApprovalDecidesOnlyTheReviewedVersion()
    {
        var (admin, ws) = await Setup("rev");
        var lib = await Library(admin, ws, "circulars", new { versioning = "major", contentApproval = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (authorId, author) = await Person("rev_author");
        var (approverId, approver) = await Person("rev_approver");
        var (readerId, reader) = await Person("rev_reader");
        await Grant(admin, libSec, authorId, Contribute);
        await Grant(admin, libSec, approverId, Approve);
        await Grant(admin, libSec, readerId, Read);

        var doc = (await Upload(author, lib, "circular.txt", TestFiles.Utf8("بخشنامهٔ بررسی‌شده")))["documentId"].G();
        var reviewed = await CurrentVersion(approver, doc);
        // while the approver reads 1.0, a new major version (2.0, pending as well) replaces it
        (await NewVersion(author, doc, "circular.txt", TestFiles.Utf8("متن بررسی‌نشده"))).EnsureSuccessStatusCode();
        var late = await approver.PostAsJsonAsync($"/api/documents/{doc}/approve", new { versionId = reviewed, comment = "" });
        Assert.Equal(409, (int)late.StatusCode);
        Assert.Contains("version_changed", await late.Content.ReadAsStringAsync());
        Assert.Equal(409, (int)(await approver.PostAsJsonAsync($"/api/documents/{doc}/reject", new { versionId = reviewed, comment = "نادرست" })).StatusCode);
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{doc}")).StatusCode); // nothing was published
        Assert.Equal(422, (int)(await approver.PostAsJsonAsync($"/api/documents/{doc}/approve", new { comment = "" })).StatusCode); // which version?

        // submitting is tied to the version too
        var current = await CurrentVersion(approver, doc);
        await approver.PostJson($"/api/documents/{doc}/reject", new { versionId = current, comment = "جدول ناقص است" });
        Assert.Equal(409, (int)(await author.PostAsJsonAsync($"/api/documents/{doc}/submit", new { versionId = reviewed })).StatusCode);
        await author.PostJson($"/api/documents/{doc}/submit", new { versionId = current });
        await approver.PostJson($"/api/documents/{doc}/approve", new { versionId = current, comment = "" });
        Assert.Equal("2.0", (await reader.GetJson($"/api/documents/{doc}"))["versionLabel"].S());
    }

    /// <summary>Uploads one file with the part's Content-Type the client chooses.</summary>
    private static async Task<JsonNode> UploadAs(HttpClient c, Guid libraryId, string name, string text, string contentType)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(TestFiles.Utf8(text));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        form.Add(file, "file", name);
        return (await (await c.PostAsync($"/api/documents/upload?libraryId={libraryId}", form)).Json()).AsArray().Single()!;
    }

    [DbFact]
    public async Task DocumentFilesAreServedOnlyByPreviewAndDownload()
    {
        var (admin, ws) = await Setup("xss");
        var lib = await Library(admin, ws, "shared");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (contributorId, contributor) = await Person("xss_contributor");
        var (readerId, reader) = await Person("xss_reader");
        await Grant(admin, libSec, contributorId, Contribute);
        await Grant(admin, libSec, readerId, Read);

        // a contributor stores a page and a "text file" that claims to be a script (stored XSS through /api/files)
        var page = (await UploadAs(contributor, lib, "page.html", "<script src=\"/api/files/x\"></script>", "text/html"))["documentId"].G();
        var script = (await UploadAs(contributor, lib, "x.txt", "fetch('/api/securables')", "text/javascript"))["documentId"].G();
        Guid pageBlob, scriptBlob;
        string? scriptType;
        await using (var c = await app.Database.Db.OpenAsync())
        {
            pageBlob = await c.ExecuteScalarAsync<Guid>("select blob_id from docs.document_versions where document_id = @page", new { page });
            scriptBlob = await c.ExecuteScalarAsync<Guid>("select blob_id from docs.document_versions where document_id = @script", new { script });
            scriptType = await c.ExecuteScalarAsync<string>("select content_type from core.blobs where id = @scriptBlob", new { scriptBlob });
        }
        // /api/files shows files inline with their stored type: document files are not served there
        Assert.Equal(403, (int)(await reader.GetAsync($"/api/files/{pageBlob}")).StatusCode);
        Assert.Equal(403, (int)(await reader.GetAsync($"/api/files/{scriptBlob}")).StatusCode);
        // the type of a document's file comes from its extension, not from the uploader
        Assert.Equal("text/plain; charset=utf-8", scriptType);

        // the document's own routes: text in a sandbox, downloads as attachments of the extension's type
        var preview = await reader.GetAsync($"/api/documents/{page}/preview");
        Assert.Equal("text/plain", preview.Content.Headers.ContentType!.MediaType);
        Assert.Contains("sandbox", preview.Headers.GetValues("Content-Security-Policy").Single());
        var download = await reader.GetAsync($"/api/documents/{script}/download");
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("text/plain", download.Content.Headers.ContentType!.MediaType);
    }

    /// <summary>
    /// A person reads the whole library and may change (contribute) only documents created on or after ۱۴۰۴/۰۷/۰۱ — a row
    /// filter typed in the permission panel, whose «تاریخ ایجاد» is a plain text box. Deleting one document is decided in
    /// memory (DocAccess.Allows), lists in SQL: both read the Jalali day as the Tehran day.
    /// </summary>
    [DbFact]
    public async Task ARowFilterOnTheCreationDateWrittenInJalali()
    {
        var (admin, ws) = await Setup("rfd");
        var lib = await Library(admin, ws, "letters");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var old = await UploadId(admin, lib, "نامهٔ مرداد.txt", "نامهٔ مرداد ۱۴۰۴");
        var first = await UploadId(admin, lib, "نامهٔ اول مهر.txt", "نامهٔ اول مهر ۱۴۰۴");
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("update docs.documents set created_at = '2025-08-01T06:30:00Z' where id = @old", new { old });       // ۱۴۰۴/۰۵/۱۰
            await c.ExecuteAsync("update docs.documents set created_at = '2025-09-22T21:00:00Z' where id = @first", new { first });   // ۱۴۰۴/۰۷/۰۱ 00:30
        }
        var (clerkId, clerk) = await Person("rfd_clerk");
        await Grant(admin, libSec, clerkId, Read);
        await Grant(admin, libSec, clerkId, Contribute, rowFilter: JsonNode.Parse("""{"field":"createdAt","op":"gte","value":"۱۴۰۴/۰۷/۰۱"}"""));

        Assert.Equal(200, (int)(await clerk.GetAsync($"/api/documents/{old}")).StatusCode); // reads everything
        var deleteOld = (int)(await clerk.DeleteAsync($"/api/documents/{old}")).StatusCode;
        var deleted = await app.Database.Db.Scalar<bool>("select deleted_at is not null from docs.documents where id = @old", new { old });
        Assert.True(deleteOld == 403 && !deleted, $"deleting the 1404/05/10 document answered {deleteOld}; deleted: {deleted}");
        // created half an hour into ۱۴۰۴/۰۷/۰۱ in Tehran (still ۱۴۰۴/۰۶/۳۱ in UTC): within the grant
        Assert.Equal(200, (int)(await clerk.DeleteAsync($"/api/documents/{first}")).StatusCode);
    }
}
