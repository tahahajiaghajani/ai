using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

public class DocumentApiTests(TestApp app) : IClassFixture<TestApp>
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
    public async Task LibrariesFoldersUploadsAndRecycleBin()
    {
        var (admin, ws) = await Setup("lib1");
        var lib = await Library(admin, ws, "circulars", new
        {
            versioning = "major",
            columns = new object[]
            {
                new { key = "branch", label = "شعبه", type = "select", options = new[] { new { value = "thr", label = "تهران" }, new { value = "shz", label = "شیراز" } } },
                new { key = "amount", label = "مبلغ", type = "currency" },
            },
        });
        Assert.Contains((await admin.GetJson($"/api/libraries?workspaceId={ws}")).AsArray(), l => l!["id"].G() == lib);
        var badColumn = await admin.PostAsJsonAsync("/api/libraries", new { workspaceId = ws, key = "bad-cols", name = "x", settings = new { columns = new[] { new { key = "name", label = "نام", type = "text" } } } });
        Assert.Equal(422, (int)badColumn.StatusCode);

        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "بخشنامه‌ها" }))["id"].G();
        var sub = (await admin.PostJson($"/api/libraries/{lib}/folders", new { parentId = folder, name = "۱۴۰۵" }))["id"].G();
        Assert.Equal(409, (int)(await admin.PostAsJsonAsync($"/api/libraries/{lib}/folders", new { parentId = folder, name = "۱۴۰۵" })).StatusCode);

        var item = await Upload(admin, lib, "بخشنامه-ارزی.txt", TestFiles.Utf8("ماده ۱- خرید ارز مسافرتی فقط در شعب ارزی مجاز است."), sub,
            fields: new() { ["metadata"] = """{"branch":"thr","amount":"۱۲۰۰۰۰۰"}""", ["tags"] = "ارزی، مهم" });
        Assert.Equal("created", item["outcome"].S());
        Assert.Equal("1.0", item["version"].S());
        Assert.Equal("published", item["status"].S());
        var docId = item["documentId"].G();

        Assert.Equal("error", (await Upload(admin, lib, "بخشنامه-ارزی.txt", TestFiles.Utf8("x"), sub))["outcome"].S());
        var replaced = await Upload(admin, lib, "بخشنامه-ارزی.txt", TestFiles.Utf8("ماده ۱- متن جدید دربارهٔ حوالهٔ ارزی."), sub, "&replace=true");
        Assert.Equal("versioned", replaced["outcome"].S());
        Assert.Equal("2.0", replaced["version"].S());

        Assert.Equal(422, (int)(await admin.PutAsJsonAsync($"/api/documents/{docId}", new { metadata = new { branch = "isf" } })).StatusCode);
        await admin.PutJson($"/api/documents/{docId}", new { title = "بخشنامهٔ ارزی", metadata = new { branch = "shz", amount = 500 }, tags = new[] { "ارزی" } });
        var d = await admin.GetJson($"/api/documents/{docId}");
        Assert.Equal("shz", d["metadata"]!["branch"].S());
        Assert.Equal(500m, d["metadata"]!["amount"]!.GetValue<decimal>());
        Assert.Equal("2.0", d["versionLabel"].S());
        Assert.Equal(2, d["folderPath"]!.AsArray().Count);
        Assert.Contains("edit", d["permissions"]!.AsArray().Select(x => x.S()));

        Assert.Single((await admin.GetJson($"/api/documents?libraryId={lib}&folderId={sub}"))["items"]!.AsArray());
        Assert.Empty((await admin.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray());
        Assert.Equal(1, Total(await admin.GetJson($"/api/documents?libraryId={lib}&folderId={folder}&recursive=true")));
        var thr = Uri.EscapeDataString("""{"field":"branch","op":"eq","value":"thr"}""");
        var shz = Uri.EscapeDataString("""{"field":"branch","op":"eq","value":"shz"}""");
        Assert.Equal(0, Total(await admin.GetJson($"/api/documents?libraryId={lib}&recursive=true&filter={thr}")));
        Assert.Equal(1, Total(await admin.GetJson($"/api/documents?libraryId={lib}&recursive=true&filter={shz}")));
        Assert.Equal(1, Total(await admin.GetJson($"/api/documents?libraryId={lib}&recursive=true&tags={Uri.EscapeDataString("ارزی")}")));

        await WaitJobs(app);
        Assert.Equal(1, Total(await admin.GetJson($"/api/documents?libraryId={lib}&recursive=true&q={Uri.EscapeDataString("حواله")}")));
        Assert.Equal(0, Total(await admin.GetJson($"/api/documents?libraryId={lib}&recursive=true&q={Uri.EscapeDataString("مسافرتی")}"))); // old version's text

        await admin.PostJson($"/api/documents/{docId}/move", new { folderId = (Guid?)null });
        Assert.Single((await admin.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray());

        // recycle bin: a document, then a folder tree with its content
        (await admin.DeleteAsync($"/api/documents/{docId}")).EnsureSuccessStatusCode();
        Assert.Empty((await admin.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray());
        Assert.Equal(404, (int)(await admin.GetAsync($"/api/documents/{docId}")).StatusCode);
        Assert.Contains((await admin.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray(), x => x!["id"].G() == docId);
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/restore", new { items = new[] { new { type = "document", id = docId } } });
        Assert.Single((await admin.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray());

        var inner = await UploadId(admin, lib, "گزارش.txt", "گزارش داخلی پوشه", sub);
        (await admin.DeleteAsync($"/api/libraries/{lib}/folders/{folder}")).EnsureSuccessStatusCode();
        Assert.Empty((await admin.GetJson($"/api/libraries/{lib}/folders")).AsArray());
        Assert.Equal(404, (int)(await admin.GetAsync($"/api/documents/{inner}")).StatusCode);
        var bin = (await admin.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray();
        Assert.Contains(bin, x => x!["type"].S() == "folder" && x["id"].G() == folder);
        Assert.DoesNotContain(bin, x => x!["id"].G() == inner); // inside the deleted folder: one entry
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/restore", new { items = new[] { new { type = "folder", id = folder } } });
        Assert.Equal(2, (await admin.GetJson($"/api/libraries/{lib}/folders")).AsArray().Count);
        Assert.Equal(200, (int)(await admin.GetAsync($"/api/documents/{inner}")).StatusCode);

        (await admin.DeleteAsync($"/api/documents/{inner}")).EnsureSuccessStatusCode();
        // emptied from the library's bin into the workspace's, then deleted there for good
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/purge", new { items = new[] { new { type = "document", id = inner } } });
        await admin.PostJson("/api/libraries/recycle-bin/purge", new { items = new[] { new { type = "document", id = inner } } });
        await using var c = await app.Database.Db.OpenAsync();
        Assert.False(await c.ExecuteScalarAsync<bool>("select exists(select 1 from docs.documents where id = @inner)", new { inner }));
        Assert.True(await c.ExecuteScalarAsync<bool>("select exists(select 1 from core.audit_log where action = 'documents.purged' and object_id = @id)", new { id = inner.ToString() }));
    }

    [DbFact]
    public async Task VersionsCheckOutAndContentApproval()
    {
        var (admin, ws) = await Setup("appr");
        var lib = await Library(admin, ws, "policies", new { versioning = "major_minor", contentApproval = true, requireCheckout = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (authorId, author) = await Person("appr_author");
        var (_, approver) = await Person("appr_approver");
        var (_, reader) = await Person("appr_reader");
        await Grant(admin, libSec, authorId, Contribute);
        await Grant(admin, libSec, (await app.CreateUser("appr_dummy")), Read); // more than one assignment on the ACL
        await Grant(admin, libSec, await UserId("appr_approver"), Approve);
        await Grant(admin, libSec, await UserId("appr_reader"), Read);

        var up = await Upload(author, lib, "policy.txt", TestFiles.Utf8("پیش‌نویس سیاست اعتباری"));
        Assert.Equal("0.1", up["version"].S());
        Assert.Equal("draft", up["status"].S());
        var doc = up["documentId"].G();

        // drafts: hidden from readers, visible to approvers and the author
        Assert.Empty((await reader.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray());
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{doc}")).StatusCode);
        Assert.Single((await approver.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray());

        // check-out is required; a locked document refuses others
        Assert.Equal(409, (int)(await NewVersion(author, doc, "policy.txt", TestFiles.Utf8("x"))).StatusCode);
        await author.PostJson($"/api/documents/{doc}/checkout", new { });
        Assert.Equal(409, (int)(await NewVersion(approver, doc, "policy.txt", TestFiles.Utf8("x"))).StatusCode);
        var checkin = await NewVersion(author, doc, "policy.txt", TestFiles.Utf8("سیاست اعتباری: سقف وام مسکن دو میلیارد ریال است."), "checkin", new() { ["comment"] = "اصلاح سقف" });
        Assert.True(checkin.IsSuccessStatusCode, await checkin.Content.ReadAsStringAsync());
        var d = await author.GetJson($"/api/documents/{doc}");
        Assert.Equal("0.2", d["versionLabel"].S());
        Assert.Null(d["checkedOutBy"]);

        // publish → 1.0 waiting for approval
        await author.PostJson($"/api/documents/{doc}/submit", new { versionId = await CurrentVersion(author, doc), comment = "لطفاً بررسی شود" });
        d = await author.GetJson($"/api/documents/{doc}");
        Assert.Equal("pending_approval", d["status"].S());
        Assert.Equal("1.0", d["versionLabel"].S());
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{doc}")).StatusCode);
        Assert.Equal(403, (int)(await author.PostAsJsonAsync($"/api/documents/{doc}/approve", new { versionId = await CurrentVersion(author, doc), comment = "" })).StatusCode);

        await approver.PostJson($"/api/documents/{doc}/approve", new { versionId = await CurrentVersion(approver, doc), comment = "تأیید شد" });
        var r = await reader.GetJson($"/api/documents/{doc}");
        Assert.Equal("1.0", r["versionLabel"].S());
        Assert.Equal("published", r["status"].S());
        await using (var c = await app.Database.Db.OpenAsync())
            Assert.True(await c.ExecuteScalarAsync<bool>("select exists(select 1 from core.notifications where user_id = @authorId and kind = 'documents.approval')", new { authorId }));

        // a new draft: readers keep seeing 1.0 (label, versions, content)
        await author.PostJson($"/api/documents/{doc}/checkout", new { });
        (await NewVersion(author, doc, "policy.txt", TestFiles.Utf8("پیش‌نویس تازه: سقف سه میلیارد ریال"), "checkin")).EnsureSuccessStatusCode();
        Assert.Equal("1.1", (await author.GetJson($"/api/documents/{doc}"))["versionLabel"].S());
        Assert.Equal("1.0", (await reader.GetJson($"/api/documents/{doc}"))["versionLabel"].S());
        Assert.Equal("1.0", (await reader.GetJson($"/api/documents?libraryId={lib}"))["items"]![0]!["versionLabel"].S());
        var preview = await reader.GetAsync($"/api/documents/{doc}/preview");
        Assert.Contains("دو میلیارد", await preview.Content.ReadAsStringAsync());
        Assert.Equal("SAMEORIGIN", preview.Headers.GetValues("X-Frame-Options").Single());
        var readerVersions = (await reader.GetJson($"/api/documents/{doc}/versions")).AsArray();
        Assert.Equal(["1.0"], readerVersions.Select(v => v!["label"].S()));
        var allVersions = (await approver.GetJson($"/api/documents/{doc}/versions")).AsArray();
        Assert.Equal(["1.1", "1.0", "0.1"], allVersions.Select(v => v!["label"].S()));
        var draftId = allVersions[0]!["id"].G();
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{doc}/preview?versionId={draftId}")).StatusCode);

        // reject (with a reason), restore an old version, delete a version
        await author.PostJson($"/api/documents/{doc}/submit", new { versionId = await CurrentVersion(author, doc) });
        Assert.Equal(422, (int)(await approver.PostAsJsonAsync($"/api/documents/{doc}/reject", new { versionId = await CurrentVersion(approver, doc), comment = "" })).StatusCode);
        await approver.PostJson($"/api/documents/{doc}/reject", new { versionId = await CurrentVersion(approver, doc), comment = "سقف با مصوبه نمی‌خواند" });
        Assert.Equal("rejected", (await author.GetJson($"/api/documents/{doc}"))["status"].S());
        Assert.Equal("1.0", (await reader.GetJson($"/api/documents/{doc}"))["versionLabel"].S());
        var v01 = allVersions[2]!["id"].G();
        Assert.Equal(409, (int)(await author.PostAsync($"/api/documents/{doc}/versions/{v01}/restore", null)).StatusCode); // not checked out
        await author.PostJson($"/api/documents/{doc}/checkout", new { });
        var restored = await author.PostJson($"/api/documents/{doc}/versions/{v01}/restore", new { });
        Assert.Equal("2.1", restored["label"].S());
        Assert.Equal(403, (int)(await author.DeleteAsync($"/api/documents/{doc}/versions/{v01}")).StatusCode);
        (await admin.DeleteAsync($"/api/documents/{doc}/versions/{v01}")).EnsureSuccessStatusCode();
        Assert.Equal(400, (int)(await admin.DeleteAsync($"/api/documents/{doc}/versions/{(await admin.GetJson($"/api/documents/{doc}"))["publishedVersionId"].G()}")).StatusCode);

        // discard the lock: not by the reader, by an approver
        Assert.Equal(403, (int)(await reader.PostAsync($"/api/documents/{doc}/discard-checkout", null)).StatusCode);
        await approver.PostJson($"/api/documents/{doc}/discard-checkout", new { });
        Assert.Null((await author.GetJson($"/api/documents/{doc}"))["checkedOutBy"]);

        // maker-checker: an approver cannot approve their own version
        var own = await Upload(approver, lib, "own.txt", TestFiles.Utf8("متن"), query: "&publish=true");
        Assert.Equal("pending_approval", own["status"].S());
        var denied = await approver.PostAsJsonAsync($"/api/documents/{own["documentId"].G()}/approve", new { versionId = await CurrentVersion(approver, own["documentId"].G()), comment = "" });
        Assert.Equal(403, (int)denied.StatusCode);
        Assert.Contains("چهار چشم", await denied.Content.ReadAsStringAsync());
    }

    private async Task<Guid> UserId(string username)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.ExecuteScalarAsync<Guid>("select id from iam.users where username = @username", new { username });
    }

    [DbFact]
    public async Task PreviewDownloadAndFileAccessFollowPermissions()
    {
        var (admin, ws) = await Setup("prev");
        var lib = await Library(admin, ws, "forms");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (viewerId, viewer) = await Person("prev_viewer");
        var (readerId, reader) = await Person("prev_reader");
        var (_, outsider) = await Person("prev_outsider");
        await Grant(admin, libSec, viewerId, ViewOnly);
        await Grant(admin, libSec, readerId, Read);

        var pdf = TestFiles.Pdf(TestFiles.RtlPage("دستورالعمل افتتاح حساب جاری", "ارائهٔ کارت ملی الزامی است"));
        var doc = (await Upload(admin, lib, "دستورالعمل.pdf", pdf))["documentId"].G();

        var p = await reader.GetAsync($"/api/documents/{doc}/preview");
        Assert.Equal(200, (int)p.StatusCode);
        Assert.Equal("application/pdf", p.Content.Headers.ContentType!.MediaType);
        Assert.Equal("SAMEORIGIN", p.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("frame-ancestors 'self'", p.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal("inline", p.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("pdf", (await reader.GetJson($"/api/documents/{doc}"))["preview"].S());
        // «فقط مشاهده» (no «خروجی و چاپ»): the original file is neither downloaded nor shown (the browser's viewer saves
        // and prints it); the page shows the extracted text instead
        Assert.Equal(403, (int)(await viewer.GetAsync($"/api/documents/{doc}/preview")).StatusCode);
        Assert.Equal(403, (int)(await viewer.GetAsync($"/api/documents/{doc}/download")).StatusCode);
        var viewerDoc = await viewer.GetJson($"/api/documents/{doc}");
        Assert.Equal("content", viewerDoc["preview"].S());
        Assert.True(viewerDoc["previewRestricted"]!.GetValue<bool>());
        Assert.Equal(404, (int)(await outsider.GetAsync($"/api/documents/{doc}/preview")).StatusCode);
        // showing the original file is audited like a download (the viewer's follow-up range requests are not)
        var range = new HttpRequestMessage(HttpMethod.Get, $"/api/documents/{doc}/preview");
        range.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 200);
        Assert.Equal(206, (int)(await reader.SendAsync(range)).StatusCode);
        await using (var c = await app.Database.Db.OpenAsync())
            Assert.Equal(1, await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = 'documents.previewed' and object_id = @id and actor_id = @readerId",
                new { id = doc.ToString(), readerId }));

        var dl = await reader.GetAsync($"/api/documents/{doc}/download");
        Assert.Equal(200, (int)dl.StatusCode);
        Assert.Equal("attachment", dl.Content.HttpContentHeaders().ContentDisposition!.DispositionType);
        Assert.Equal(pdf, await dl.Content.ReadAsByteArrayAsync());

        Guid blob;
        await using (var c = await app.Database.Db.OpenAsync())
        {
            Assert.True(await c.ExecuteScalarAsync<bool>("select exists(select 1 from core.audit_log where action = 'documents.downloaded' and object_id = @id and actor_id = @readerId)",
                new { id = doc.ToString(), readerId }));
            blob = await c.ExecuteScalarAsync<Guid>("select blob_id from docs.document_versions where document_id = @doc", new { doc });
        }
        // document files are served by preview and download only (/api/files shows files inline, unaudited)
        Assert.Equal(403, (int)(await reader.GetAsync($"/api/files/{blob}")).StatusCode);
        Assert.Equal(403, (int)(await viewer.GetAsync($"/api/files/{blob}")).StatusCode);
        Assert.Equal(403, (int)(await outsider.GetAsync($"/api/files/{blob}")).StatusCode);

        await WaitJobs(app);
        var content = await viewer.GetJson($"/api/documents/{doc}/content");
        Assert.Equal("indexed", content["indexStatus"].S());
        Assert.Contains("ارائهٔ کارت ملی الزامی است".Replace("ٔ", ""), string.Join(" ", content["chunks"]!.AsArray().Select(x => x!["content"].S())));
        Assert.Equal(1, content["chunks"]![0]!["page"]!.GetValue<int>());
        // a text file is shown as text (what «content» shows too), so viewing it needs no export right
        var txt = await UploadId(admin, lib, "یادداشت.txt", "یادداشت داخلی برای کارکنان شعبه");
        Assert.Equal("text", (await viewer.GetJson($"/api/documents/{txt}"))["preview"].S());
        Assert.Contains("یادداشت داخلی", await (await viewer.GetAsync($"/api/documents/{txt}/preview")).Content.ReadAsStringAsync());

        // an image is stored and previewable but skipped by indexing (OCR later)
        var img = (await Upload(admin, lib, "scan.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]))["documentId"].G();
        await WaitJobs(app);
        var imgDoc = await admin.GetJson($"/api/documents/{img}");
        Assert.Equal("skipped", imgDoc["indexStatus"].S());
        Assert.Equal("image", imgDoc["preview"].S());
    }

    [DbFact]
    public async Task ZipUploadKeepsFolders()
    {
        var (admin, ws) = await Setup("zip");
        var lib = await Library(admin, ws, "archive");
        var zip = TestFiles.Zip(
            ("الف/ب/نامه.txt", TestFiles.Utf8("نامهٔ شمارهٔ یک")),
            ("الف/گزارش.md", TestFiles.Utf8("# گزارش\n\nمتن گزارش")),
            ("__MACOSX/._x", [1, 2]),
            (".hidden", [1]),
            ("خالی/", []));
        var res = await UploadRaw(admin, lib, "بسته.zip", zip, path: "upload-zip");
        var items = (await res.Json()).AsArray();
        Assert.Equal(2, items.Count(i => i!["outcome"].S() == "created"));
        var folders = (await admin.GetJson($"/api/libraries/{lib}/folders")).AsArray();
        var alef = folders.Single(f => f!["name"].S() == "الف")!;
        var be = folders.Single(f => f!["name"].S() == "ب")!;
        Assert.Equal(alef["id"].G(), be["parentId"].G());
        var inBe = await admin.GetJson($"/api/documents?libraryId={lib}&folderId={be["id"].G()}");
        Assert.Equal("نامه.txt", inBe["items"]![0]!["name"].S());
        Assert.Equal(2, Total(await admin.GetJson($"/api/documents?libraryId={lib}&recursive=true")));
    }

    [DbFact]
    public async Task UniquePermissionsOnFoldersAndDocuments()
    {
        var (admin, ws) = await Setup("uniq");
        var lib = await Library(admin, ws, "hr");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("uniq_reader");
        var (managerId, manager) = await Person("uniq_manager");
        await Grant(admin, libSec, readerId, Read);

        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "محرمانه" }))["id"].G();
        var pub = await UploadId(admin, lib, "عمومی.txt", "اطلاعیهٔ عمومی کارکنان");
        var secret = await UploadId(admin, lib, "حقوق.txt", "جدول حقوق مدیران", folder);
        Assert.Equal(2, Total(await reader.GetJson($"/api/documents?libraryId={lib}&recursive=true")));

        // the folder gets unique permissions without the library's grants
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G();
        await BreakInheritance(admin, folderSec);
        Assert.Equal(1, Total(await reader.GetJson($"/api/documents?libraryId={lib}&recursive=true")));
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{secret}")).StatusCode);
        Assert.DoesNotContain((await reader.GetJson($"/api/libraries/{lib}/folders")).AsArray(), f => f!["id"].G() == folder);

        // a manager with rights only on that folder sees just its document (and the folder on the way)
        await Grant(admin, folderSec, managerId, Read);
        Assert.Equal(200, (int)(await manager.GetAsync($"/api/documents/{secret}")).StatusCode);
        Assert.Equal(404, (int)(await manager.GetAsync($"/api/documents/{pub}")).StatusCode);
        Assert.Contains((await manager.GetJson($"/api/libraries/{lib}/folders")).AsArray(), f => f!["id"].G() == folder && f["unique"]!.GetValue<bool>());
        Assert.Equal(1, Total(await manager.GetJson($"/api/documents?libraryId={lib}&recursive=true")));

        // a document deny for the reader
        var docSec = (await admin.PostJson($"/api/documents/{pub}/securable", new { }))["securableId"].G();
        await Grant(admin, docSec, readerId, ViewOnly, effect: "deny");
        Assert.Equal(404, (int)(await reader.GetAsync($"/api/documents/{pub}")).StatusCode);
        Assert.Equal(0, Total(await reader.GetJson($"/api/documents?libraryId={lib}&recursive=true")));

        // moving the secret document out of the folder gives it the library's permissions again
        await admin.PostJson($"/api/documents/{secret}/move", new { folderId = (Guid?)null });
        Assert.Equal(200, (int)(await reader.GetAsync($"/api/documents/{secret}")).StatusCode);
    }

    private async Task<long> Audited(string action, Guid document, Guid actor)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log where action = @action and object_id = @id and actor_id = @actor",
            new { action, id = document.ToString(), actor });
    }

    /// <summary>
    /// Every request that takes bytes of the original file is a read, whatever range it asks for: one that goes straight
    /// to the bytes after the first (all of a PDF but its «%») or asks for several ranges (served whole) is audited too,
    /// and the viewer's further range requests within ten minutes are the same read.
    /// </summary>
    [DbFact]
    public async Task EveryRangeOfTheFileShownIsAudited()
    {
        var (admin, ws) = await Setup("prange");
        var lib = await Library(admin, ws, "plans");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("prange_reader");
        var (otherId, other) = await Person("prange_other");
        await Grant(admin, libSec, readerId, Read);
        await Grant(admin, libSec, otherId, Read);
        var pdf = TestFiles.Pdf(TestFiles.RtlPage("طرح محرمانهٔ ادغام", "متن کامل قرارداد"));
        var doc = (await Upload(admin, lib, "طرح.pdf", pdf))["documentId"].G();
        Task<HttpResponseMessage> Ranges(HttpClient c, params (long From, long? To)[] ranges)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"/api/documents/{doc}/preview") { Headers = { Range = new System.Net.Http.Headers.RangeHeaderValue() } };
            foreach (var (from, to) in ranges) request.Headers.Range!.Ranges.Add(new System.Net.Http.Headers.RangeItemHeaderValue(from, to));
            return c.SendAsync(request);
        }

        var rest = await Ranges(reader, (1, null));
        Assert.Equal(206, (int)rest.StatusCode);
        Assert.Equal(pdf[1..], await rest.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, await Audited("documents.previewed", doc, readerId));
        Assert.Equal(206, (int)(await Ranges(reader, (0, 1023))).StatusCode);
        Assert.Equal(206, (int)(await Ranges(reader, (2048, null))).StatusCode);
        Assert.Equal(1, await Audited("documents.previewed", doc, readerId));

        var whole = await Ranges(other, (10, 19), (0, 9));
        Assert.True(whole.IsSuccessStatusCode);
        Assert.NotEmpty(await whole.Content.ReadAsByteArrayAsync());
        Assert.Equal(1, await Audited("documents.previewed", doc, otherId));
    }

    /// <summary>
    /// Reading a document's extracted text (what the page shows for Office files and to readers without «خروجی و چاپ»)
    /// is audited like showing its file: once per person, version and ten minutes, so a page's reloads and the PDF
    /// viewer's requests are one read, not a row each.
    /// </summary>
    [DbFact]
    public async Task ReadingADocumentIsAuditedOncePerPersonVersionAndTenMinutes()
    {
        var (admin, ws) = await Setup("viewed");
        var lib = await Library(admin, ws, "rules");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (viewerId, viewer) = await Person("viewed_viewer");
        var (readerId, reader) = await Person("viewed_reader");
        var (outsiderId, outsider) = await Person("viewed_outsider");
        await Grant(admin, libSec, viewerId, ViewOnly);
        await Grant(admin, libSec, readerId, Read);
        var doc = await UploadId(admin, lib, "بخشنامه.txt", "متن کامل بخشنامهٔ افتتاح حساب برای کارکنان شعب");
        await WaitJobs(app);

        Assert.Equal(200, (int)(await viewer.GetAsync($"/api/documents/{doc}/content")).StatusCode);
        Assert.Equal(1, await Audited("documents.viewed", doc, viewerId));
        await using (var c = await app.Database.Db.OpenAsync())
        {
            var details = JsonNode.Parse(await c.ExecuteScalarAsync<string>(
                "select details::text from core.audit_log where action = 'documents.viewed' and object_id = @id", new { id = doc.ToString() }) ?? "null")!;
            Assert.Equal(await CurrentVersion(admin, doc), details["versionId"].G());
            Assert.Equal("1.0", details["version"].S());
        }
        // reloads within ten minutes are the same read
        await viewer.GetAsync($"/api/documents/{doc}/content");
        await viewer.GetAsync($"/api/documents/{doc}/content");
        Assert.Equal(1, await Audited("documents.viewed", doc, viewerId));
        // another person's read is theirs; a refused one records nothing
        await reader.GetAsync($"/api/documents/{doc}/content");
        Assert.Equal(1, await Audited("documents.viewed", doc, readerId));
        Assert.Equal(404, (int)(await outsider.GetAsync($"/api/documents/{doc}/content")).StatusCode);
        Assert.Equal(0, await Audited("documents.viewed", doc, outsiderId));

        // a new version is another read
        Assert.True((await NewVersion(admin, doc, "بخشنامه.txt", TestFiles.Utf8("متن اصلاح‌شدهٔ بخشنامهٔ افتتاح حساب"))).IsSuccessStatusCode);
        await WaitJobs(app);
        await viewer.GetAsync($"/api/documents/{doc}/content");
        Assert.Equal(2, await Audited("documents.viewed", doc, viewerId));
        // and so is the same read ten minutes later (the audit log is append-only: the earlier reads are set back with its
        // guard off, as only the database's owner could)
        await app.Database.Db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_log disable trigger audit_log_guard"));
            await c.ExecuteAsync(tx.Cmd("update core.audit_log set at = at - interval '11 minutes' where action = 'documents.viewed' and actor_id = @viewerId", new { viewerId }));
            await c.ExecuteAsync(tx.Cmd("alter table core.audit_log enable trigger audit_log_guard"));
        });
        await viewer.GetAsync($"/api/documents/{doc}/content");
        Assert.Equal(3, await Audited("documents.viewed", doc, viewerId));

        // the text file shown as text: one row for the page's reloads too
        await reader.GetAsync($"/api/documents/{doc}/preview");
        await reader.GetAsync($"/api/documents/{doc}/preview");
        Assert.Equal(1, await Audited("documents.previewed", doc, readerId));
    }

    /// <summary>
    /// A document's activity — who read it, took its file, changed it or its permissions, and when — is shown to those
    /// who may audit it: «مشاهدهٔ ممیزی مورد» on the document (full control, or a level that has it) or the audit log's
    /// readers who can see the document. Changed columns are named, never their values.
    /// </summary>
    [DbFact]
    public async Task TheActivityOfADocumentIsForThoseWhoMayAuditIt()
    {
        var (admin, ws) = await Setup("act");
        var lib = await Library(admin, ws, "contracts", new { columns = new object[] { new { key = "party", label = "طرف قرارداد", type = "text" } } });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("act_reader");
        var (ownerId, owner) = await Person("act_owner");
        var (checkerId, checker) = await Person("act_checker");
        var (auditorId, auditor) = await Person("act_auditor");
        var (_, outsider) = await Person("act_outsider");
        await Grant(admin, libSec, readerId, Read);
        await Grant(admin, libSec, ownerId, Full);
        var level = (await admin.PostJson("/api/permission-levels", new { code = "act_audit", name = "ممیزی اسناد (آزمون)", permissions = new[] { "browse", "view", "audit" } }))["id"].G();
        await Grant(admin, libSec, checkerId, level);
        await Grant(admin, libSec, auditorId, Read);
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @auditorId, @lvl)",
                new { root = Raval.Core.Access.WellKnown.SystemSecurable, auditorId, lvl = Raval.Core.Access.BuiltinLevels.Auditor.Id });
        app.Services.GetRequiredService<Raval.Core.Access.AccessService>().InvalidatePrincipals();

        var doc = (await Upload(admin, lib, "قرارداد پشتیبانی.txt", TestFiles.Utf8("قرارداد پشتیبانی سامانهٔ بانکداری متمرکز"),
            fields: new() { ["metadata"] = """{"party":"شرکت البرز"}""" }))["documentId"].G();
        await WaitJobs(app);
        await reader.GetAsync($"/api/documents/{doc}/content");
        Assert.Equal(200, (int)(await reader.GetAsync($"/api/documents/{doc}/download")).StatusCode);
        await admin.PutJson($"/api/documents/{doc}", new { metadata = new { party = "شرکت دماوند" } });
        var docSec = (await admin.PostJson($"/api/documents/{doc}/securable", new { }))["securableId"].G();
        var (otherId, _) = await Person("act_other");
        await Grant(admin, docSec, otherId, Read);

        // readers do not see who else read it; others do not learn it exists
        Assert.Equal(403, (int)(await reader.GetAsync($"/api/documents/{doc}/activity")).StatusCode);
        Assert.Equal(404, (int)(await outsider.GetAsync($"/api/documents/{doc}/activity")).StatusCode);
        Assert.DoesNotContain("audit", (await reader.GetJson($"/api/documents/{doc}"))["permissions"]!.AsArray().Select(p => p.S()));
        Assert.Contains("audit", (await owner.GetJson($"/api/documents/{doc}"))["permissions"]!.AsArray().Select(p => p.S()));

        var activity = await owner.GetJson($"/api/documents/{doc}/activity");
        var items = activity["items"]!.AsArray();
        var actions = items.Select(i => i!["action"].S()).ToList();
        foreach (var a in new[] { "documents.uploaded", "documents.viewed", "documents.downloaded", "documents.updated", "documents.securable", "permissions.granted" })
            Assert.Contains(a, actions);
        Assert.Equal(readerId, items.Single(i => i!["action"].S() == "documents.viewed")!["actorId"].G());
        Assert.Equal("1.0", items.Single(i => i!["action"].S() == "documents.downloaded")!["version"].S());
        Assert.Equal(["طرف قرارداد"], items.Single(i => i!["action"].S() == "documents.updated")!["changed"]!.AsArray().Select(x => x.S()));
        // newest first; no values, addresses or browsers
        Assert.Equal(items.Select(i => i!["at"]!.GetValue<DateTime>()).OrderByDescending(x => x), items.Select(i => i!["at"]!.GetValue<DateTime>()));
        var json = activity.ToJsonString(Web);
        Assert.DoesNotContain("شرکت البرز", json);
        Assert.DoesNotContain("شرکت دماوند", json);
        Assert.DoesNotContain("userAgent", json);
        Assert.DoesNotContain("\"ip\"", json);

        // a level with «مشاهدهٔ ممیزی مورد», and the audit log's readers who see the document
        Assert.Equal(actions.Count, (await checker.GetJson($"/api/documents/{doc}/activity"))["items"]!.AsArray().Count);
        Assert.Equal(actions.Count, (await auditor.GetJson($"/api/documents/{doc}/activity"))["items"]!.AsArray().Count);
        // pages
        var page = await owner.GetJson($"/api/documents/{doc}/activity?page=2&pageSize=2");
        Assert.Equal(actions.Count, page["total"]!.GetValue<long>());
        Assert.Equal(items.Skip(2).Take(2).Select(i => i!["id"]!.GetValue<long>()), page["items"]!.AsArray().Select(i => i!["id"]!.GetValue<long>()));
    }
}

internal static class ContentExtensions
{
    public static System.Net.Http.Headers.HttpContentHeaders HttpContentHeaders(this HttpContent c) => c.Headers;
}
