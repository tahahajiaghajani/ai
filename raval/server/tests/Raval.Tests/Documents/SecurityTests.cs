using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Access;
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

    /// <summary>
    /// Rights that change a document decide on the document itself, a colleague's newer draft included, not on the
    /// published version the person reads. A clerk may add versions to, edit and delete only what they changed last
    /// (updatedBy isMe); a records officer may delete only what nobody changed for 30 days (updatedAt olderThanDays 30),
    /// one document at a time or with its folder. The administrator saves a draft of some of them today: those are no
    /// longer the clerk's last change, nor unchanged for 30 days.
    /// </summary>
    [DbFact]
    public async Task RowFilteredChangeRightsDecideOnTheDocumentItself()
    {
        var (admin, ws) = await Setup("chg");
        var lib = await Library(admin, ws, "chg-registry", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (clerkId, clerk) = await Person("chg_clerk");
        await Grant(admin, libSec, clerkId, Read);
        var own = (await admin.PostJson("/api/permission-levels", new { code = "chg_own", name = "ویرایش و حذف کارهای خود (آزمون)", permissions = new[] { "add", "edit", "delete" } }))["id"].G();
        await Grant(admin, libSec, clerkId, own, rowFilter: JsonNode.Parse("""{"field":"updatedBy","op":"isMe"}"""));
        var (officerId, officer) = await Person("chg_officer");
        await Grant(admin, libSec, officerId, Read);
        var stale = (await admin.PostJson("/api/permission-levels", new { code = "chg_stale", name = "حذف اسناد کهنه (آزمون)", permissions = new[] { "delete" } }))["id"].G();
        await Grant(admin, libSec, officerId, stale, rowFilter: JsonNode.Parse("""{"field":"updatedAt","op":"olderThanDays","value":30}"""));

        // the clerk's documents; the administrator's, 60 days old, two of them in folders
        var edited = (await Upload(clerk, lib, "الف.txt", TestFiles.Utf8("نسخهٔ کارمند"), query: "&publish=true"))["documentId"].G();
        var removed = (await Upload(clerk, lib, "ب.txt", TestFiles.Utf8("نسخهٔ کارمند"), query: "&publish=true"))["documentId"].G();
        var clerks = (await Upload(clerk, lib, "د.txt", TestFiles.Utf8("نسخهٔ کارمند"), query: "&publish=true"))["documentId"].G();
        var archived = (await Upload(admin, lib, "ج.txt", TestFiles.Utf8("نسخهٔ قدیمی"), query: "&publish=true"))["documentId"].G();
        var old = (await Upload(admin, lib, "ه.txt", TestFiles.Utf8("نسخهٔ قدیمی"), query: "&publish=true"))["documentId"].G();
        var changedFolder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "بایگانی ۱۴۰۰" }))["id"].G();
        var oldFolder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "بایگانی ۱۳۹۹" }))["id"].G();
        var inChanged = (await Upload(admin, lib, "و.txt", TestFiles.Utf8("نسخهٔ قدیمی"), changedFolder, query: "&publish=true"))["documentId"].G();
        var inOld = (await Upload(admin, lib, "ز.txt", TestFiles.Utf8("نسخهٔ قدیمی"), oldFolder, query: "&publish=true"))["documentId"].G();
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("""
                update docs.document_versions set created_at = now() - interval '60 days' where document_id = any(@aged);
                update docs.documents set created_at = now() - interval '60 days', updated_at = now() - interval '60 days' where id = any(@aged)
                """, new { aged = new[] { archived, old, inChanged, inOld } });
        // today the administrator saves a draft of two of the clerk's documents, of an old one and of the one in the first folder
        foreach (var (d, name) in new[] { (edited, "الف.txt"), (removed, "ب.txt"), (archived, "ج.txt"), (inChanged, "و.txt") })
            (await NewVersion(admin, d, name, TestFiles.Utf8("پیش‌نویس مدیر"))).EnsureSuccessStatusCode();
        await using (var c = await app.Database.Db.OpenAsync())
            Assert.Equal(4, await c.ExecuteScalarAsync<long>("""
                select count(*) from docs.documents d join iam.users u on u.id = d.updated_by
                where d.id = any(@ids) and u.username = 'chg_admin' and d.updated_at > now() - interval '1 hour' and d.status = 'draft'
                  and d.published_version_id <> d.current_version_id
                """, new { ids = new[] { edited, removed, archived, inChanged } }));

        async Task<int> Status(Task<HttpResponseMessage> call) => (int)(await call).StatusCode;
        // the clerk's own version is the one they read, the administrator's draft the one they would change
        Assert.Equal(403, await Status(NewVersion(clerk, edited, "الف.txt", TestFiles.Utf8("نسخهٔ تازهٔ کارمند"))));
        Assert.Equal(403, await Status(clerk.PutAsJsonAsync($"/api/documents/{edited}", new { title = "عنوان تازه" })));
        Assert.Equal(403, await Status(clerk.DeleteAsync($"/api/documents/{removed}")));
        Assert.DoesNotContain("edit", (await clerk.GetJson($"/api/documents/{edited}"))["permissions"]!.AsArray().Select(p => p.S()));
        // a version 60 days old is read, a document changed today would be deleted, alone or with its folder
        Assert.Equal(403, await Status(officer.DeleteAsync($"/api/documents/{archived}")));
        Assert.Equal(403, await Status(officer.DeleteAsync($"/api/libraries/{lib}/folders/{changedFolder}")));
        Assert.DoesNotContain("delete", (await officer.GetJson($"/api/documents/{archived}"))["permissions"]!.AsArray().Select(p => p.S()));

        // where the filters hold for the document itself the same rights pass
        Assert.Contains("edit", (await clerk.GetJson($"/api/documents/{clerks}"))["permissions"]!.AsArray().Select(p => p.S()));
        Assert.Equal(200, await Status(NewVersion(clerk, clerks, "د.txt", TestFiles.Utf8("نسخهٔ تازهٔ کارمند"))));
        Assert.Equal(200, await Status(officer.DeleteAsync($"/api/documents/{old}")));
        Assert.Equal(200, await Status(officer.DeleteAsync($"/api/libraries/{lib}/folders/{oldFolder}")));
    }

    /// <summary>An approver whose «تأیید محتوا» is limited by a row filter (files under 1000 bytes) decides on the pending
    /// version they would approve, not on the published version they read.</summary>
    [DbFact]
    public async Task RowFilteredApproverDecidesOnThePendingVersion()
    {
        var (admin, ws) = await Setup("rfa");
        var lib = await Library(admin, ws, "rfa-circulars", new { contentApproval = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (chiefId, chief) = await Person("rfa_chief");
        await Grant(admin, libSec, chiefId, Approve);
        var (smallId, small) = await Person("rfa_small");
        await Grant(admin, libSec, smallId, Read);
        var level = (await admin.PostJson("/api/permission-levels", new { code = "rfa_small", name = "تأیید اسناد کوچک (آزمون)", permissions = new[] { "approve" } }))["id"].G();
        await Grant(admin, libSec, smallId, level, rowFilter: JsonNode.Parse("""{"field":"size","op":"lt","value":1000}"""));

        var doc = (await Upload(admin, lib, "بخشنامه.txt", TestFiles.Utf8("کوتاه"), query: "&publish=true"))["documentId"].G();
        await chief.PostJson($"/api/documents/{doc}/approve", new { versionId = await CurrentVersion(admin, doc), comment = "تأیید" });
        (await NewVersion(admin, doc, "بخشنامه.txt", TestFiles.Utf8(new string('ب', 5_000)))).EnsureSuccessStatusCode();
        var pending = await admin.GetJson($"/api/documents/{doc}");
        Assert.Equal(("pending_approval", 10_000L), (pending["status"].S(), pending["size"]!.GetValue<long>()));
        // the approver reads the small published version; the version to approve is not small
        Assert.Equal(10, (await small.GetJson($"/api/documents/{doc}"))["size"]!.GetValue<long>());
        var r = await small.PostAsJsonAsync($"/api/documents/{doc}/approve", new { versionId = pending["currentVersionId"].G(), comment = "تأیید" });
        Assert.Equal(403, (int)r.StatusCode);
        Assert.Equal("pending_approval", (await admin.GetJson($"/api/documents/{doc}"))["status"].S());
    }

    /// <summary>A person decides only on a version they read (docs/spec/ACCESS.md). An approver whose «تأیید محتوا» is
    /// limited by a row filter (files under 1000 bytes) reads the pending versions the filter admits — the document page,
    /// the list and the file show them, so they approve what they opened — and only the published version of the others,
    /// on which they decide nothing.</summary>
    [DbFact]
    public async Task RowFilteredApproversDecideOnlyOnVersionsTheyRead()
    {
        var (admin, ws) = await Setup("rfr");
        var lib = await Library(admin, ws, "rfr-circulars", new { contentApproval = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (chiefId, chief) = await Person("rfr_chief");
        await Grant(admin, libSec, chiefId, Approve);
        var (smallId, small) = await Person("rfr_small");
        await Grant(admin, libSec, smallId, Read);
        var approveSmall = (await admin.PostJson("/api/permission-levels", new { code = "rfr_small", name = "تأیید بخشنامه‌های کوتاه (آزمون)", permissions = new[] { "approve" } }))["id"].G();
        await Grant(admin, libSec, smallId, approveSmall, rowFilter: JsonNode.Parse("""{"field":"size","op":"lt","value":1000}"""));

        var doc = (await Upload(admin, lib, "بخشنامه.txt", TestFiles.Utf8("کوتاه"), query: "&publish=true"))["documentId"].G();
        await chief.PostJson($"/api/documents/{doc}/approve", new { versionId = await CurrentVersion(admin, doc), comment = "تأیید" });
        async Task<int> Status(Task<HttpResponseMessage> call) => (int)(await call).StatusCode;
        async Task<Guid> Waiting(string text)
        {
            (await NewVersion(admin, doc, "بخشنامه.txt", TestFiles.Utf8(text))).EnsureSuccessStatusCode();
            var d = await admin.GetJson($"/api/documents/{doc}");
            Assert.Equal("pending_approval", d["status"].S());
            return d["currentVersionId"].G();
        }

        // a short new version waits: the approver reads it (the page, the list, the file) and approves what they opened
        var shortOne = await Waiting("متن تازهٔ بخشنامه");
        var page = await small.GetJson($"/api/documents/{doc}");
        var listed = (await small.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray().Single()!;
        var opens = await Status(small.GetAsync($"/api/documents/{doc}/preview?versionId={shortOne}"));
        var approves = await Status(small.PostAsJsonAsync($"/api/documents/{doc}/approve", new { versionId = shortOne, comment = "تأیید" }));
        Assert.Equal((200, 200), (opens, approves));
        Assert.Equal((shortOne, "pending_approval"), (page["visibleVersionId"].G(), page["status"].S()));
        Assert.Contains("approve", page["permissions"]!.AsArray().Select(p => p.S()));
        Assert.Equal("pending_approval", listed["status"].S());
        Assert.Equal("published", (await admin.GetJson($"/api/documents/{doc}"))["status"].S());

        // a long one waits: the approver reads the published version, cannot open the long one and decides nothing on it
        var longOne = await Waiting(new string('ب', 5_000));
        page = await small.GetJson($"/api/documents/{doc}");
        Assert.Equal((shortOne, "published"), (page["visibleVersionId"].G(), page["status"].S()));
        Assert.Equal(404, await Status(small.GetAsync($"/api/documents/{doc}/preview?versionId={longOne}")));
        Assert.Equal(403, await Status(small.PostAsJsonAsync($"/api/documents/{doc}/approve", new { versionId = longOne, comment = "تأیید" })));
        Assert.Equal(403, await Status(small.PostAsJsonAsync($"/api/documents/{doc}/reject", new { versionId = longOne, comment = "بلند است" })));
        Assert.Equal("pending_approval", (await admin.GetJson($"/api/documents/{doc}"))["status"].S());
    }

    /// <summary>Deleting old versions follows the same rule as approving: never a version the person cannot open. A
    /// rejected version is a draft only people who see drafts open; someone who may delete versions but reads only the
    /// published ones deletes only those.</summary>
    [DbFact]
    public async Task OldVersionsAreDeletedOnlyByPeopleWhoMayOpenThem()
    {
        var (admin, ws) = await Setup("ovd");
        var lib = await Library(admin, ws, "ovd-circulars", new { contentApproval = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (chiefId, chief) = await Person("ovd_chief");
        await Grant(admin, libSec, chiefId, Approve);
        var (cleanerId, cleaner) = await Person("ovd_cleaner");
        await Grant(admin, libSec, cleanerId, Read);
        var level = (await admin.PostJson("/api/permission-levels", new { code = "ovd_cleaner", name = "حذف نسخه‌های پیشین (آزمون)", permissions = new[] { "delete_versions" } }))["id"].G();
        await Grant(admin, libSec, cleanerId, level);

        // 1.0 and 2.0 approved, 3.0 rejected, 4.0 waiting
        var doc = (await Upload(admin, lib, "بخشنامه.txt", TestFiles.Utf8("متن نخست"), query: "&publish=true"))["documentId"].G();
        foreach (var (text, approve) in new[] { ("", true), ("متن دوم", true), ("متن سوم", false), ("متن چهارم", (bool?)null) })
        {
            if (text.Length > 0) (await NewVersion(admin, doc, "بخشنامه.txt", TestFiles.Utf8(text))).EnsureSuccessStatusCode();
            if (approve is { } a)
                await chief.PostJson($"/api/documents/{doc}/{(a ? "approve" : "reject")}", new { versionId = await CurrentVersion(admin, doc), comment = "بررسی شد" });
        }
        var all = (await admin.GetJson($"/api/documents/{doc}/versions")).AsArray().ToDictionary(v => v!["label"].S(), v => (v!["id"].G(), v["status"].S()));
        Assert.Equal(("rejected", "pending_approval"), (all["3.0"].Item2, all["4.0"].Item2));

        // the version history shows the published versions only; the rejected one cannot be deleted from outside it
        Assert.Equal(["2.0", "1.0"], (await cleaner.GetJson($"/api/documents/{doc}/versions")).AsArray().Select(v => v!["label"].S()));
        Assert.Equal(404, (int)(await cleaner.DeleteAsync($"/api/documents/{doc}/versions/{all["3.0"].Item1}")).StatusCode);
        Assert.Equal(200, (int)(await cleaner.DeleteAsync($"/api/documents/{doc}/versions/{all["1.0"].Item1}")).StatusCode);
        Assert.Equal(["4.0", "3.0", "2.0"], (await admin.GetJson($"/api/documents/{doc}/versions")).AsArray().Select(v => v!["label"].S()));
    }

    /// <summary>«مشاهدهٔ نسخه‌ها» and «حذف نسخه‌ها» given with a row filter: the rights codes of the document page (the
    /// versions tab, the delete buttons) offer them only on documents where the server allows them.</summary>
    [DbFact]
    public async Task RowFilteredVersionRightsAreOfferedOnlyWhereTheyHold()
    {
        var (admin, ws) = await Setup("rfv");
        var lib = await Library(admin, ws, "rfv-letters");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (archivistId, archivist) = await Person("rfv_archivist");
        await Grant(admin, libSec, archivistId, ViewOnly);
        var level = (await admin.PostJson("/api/permission-levels", new { code = "rfv_versions", name = "نسخه‌های نامه‌های عمومی (آزمون)", permissions = new[] { "versions", "delete_versions" } }))["id"].G();
        await Grant(admin, libSec, archivistId, level, rowFilter: JsonNode.Parse("""{"field":"name","op":"startsWith","value":"عمومی"}"""));

        // two letters with an old version each (1.0 under 2.0): the archivist's filter admits one of them
        var open = await UploadId(admin, lib, "عمومی-نامه.txt", "نامهٔ عمومی، نسخهٔ نخست");
        var closed = await UploadId(admin, lib, "محرمانه-نامه.txt", "نامهٔ محرمانه، نسخهٔ نخست");
        foreach (var (d, name) in new[] { (open, "عمومی-نامه.txt"), (closed, "محرمانه-نامه.txt") })
            (await NewVersion(admin, d, name, TestFiles.Utf8("نسخهٔ دوم"))).EnsureSuccessStatusCode();
        async Task<Guid> Old(Guid d) => (await admin.GetJson($"/api/documents/{d}/versions")).AsArray().Single(v => v!["label"].S() == "1.0")!["id"].G();
        async Task<string[]> Codes(Guid d) => (await archivist.GetJson($"/api/documents/{d}"))["permissions"]!.AsArray().Select(p => p.S()).ToArray();
        async Task<int> Status(Task<HttpResponseMessage> call) => (int)(await call).StatusCode;

        // where the filter does not hold the server refuses the history and the deletion, and the page offers neither
        Assert.Equal(403, await Status(archivist.GetAsync($"/api/documents/{closed}/versions")));
        Assert.Equal(403, await Status(archivist.DeleteAsync($"/api/documents/{closed}/versions/{await Old(closed)}")));
        var closedCodes = await Codes(closed);
        Assert.DoesNotContain("versions", closedCodes);
        Assert.DoesNotContain("delete_versions", closedCodes);

        // where it holds both are offered and allowed
        var openCodes = await Codes(open);
        Assert.Contains("versions", openCodes);
        Assert.Contains("delete_versions", openCodes);
        Assert.Equal(["2.0", "1.0"], (await archivist.GetJson($"/api/documents/{open}/versions")).AsArray().Select(v => v!["label"].S()));
        Assert.Equal(200, await Status(archivist.DeleteAsync($"/api/documents/{open}/versions/{await Old(open)}")));
    }

    /// <summary>«لغو قفل» of someone else's lock is offered on the document page as the server decides it: to an approver
    /// of the document or a manager of the library («طراحی فرم و فهرست» on the library), not to someone holding that
    /// right only on a folder with unique permissions.</summary>
    [DbFact]
    public async Task DiscardingALockIsOfferedAsTheServerDecides()
    {
        var (admin, ws) = await Setup("dlk");
        var lib = await Library(admin, ws, "dlk-files");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (keeperId, keeper) = await Person("dlk_keeper");
        var (managerId, manager) = await Person("dlk_manager");
        await Grant(admin, libSec, managerId, BuiltinLevels.Edit.Id);
        // the folder's own permissions: the keeper edits it («ویرایش» holds «طراحی فرم و فهرست»), the manager reads it
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "احکام کارگزینی" }))["id"].G();
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G();
        await BreakInheritance(admin, folderSec);
        await Grant(admin, folderSec, keeperId, BuiltinLevels.Edit.Id);
        await Grant(admin, folderSec, managerId, Read);
        var doc = await UploadId(admin, lib, "حکم.txt", "حکم کارگزینی", folder);
        await admin.PostJson($"/api/documents/{doc}/checkout", new { });
        async Task<string[]> Codes(HttpClient c) => (await c.GetJson($"/api/documents/{doc}"))["permissions"]!.AsArray().Select(p => p.S()).ToArray();

        // the folder's editor may not discard the administrator's lock, and the page does not offer it
        Assert.Equal(403, (int)(await keeper.PostAsync($"/api/documents/{doc}/discard-checkout", null)).StatusCode);
        var keeperCodes = await Codes(keeper);
        Assert.Contains("edit", keeperCodes);
        Assert.DoesNotContain("approve", keeperCodes);
        Assert.DoesNotContain("manage_lists", keeperCodes);
        // the library's manager may, and the page offers it
        Assert.Contains("manage_lists", await Codes(manager));
        (await manager.PostAsync($"/api/documents/{doc}/discard-checkout", null)).EnsureSuccessStatusCode();
        Assert.Null((await admin.GetJson($"/api/documents/{doc}"))["checkedOutBy"]);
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

    /// <summary>The library page's row menu offers per-document actions: each list row carries the rights codes of its own
    /// document, decided as the document page and the server decide them — a right limited by a row filter on the document
    /// itself (delete) or on the version the person reads (export) holds on some rows and not on others.</summary>
    [DbFact]
    public async Task EachListRowCarriesTheCodesOfItsDocument()
    {
        var (admin, ws) = await Setup("rlc");
        var lib = await Library(admin, ws, "rlc-letters", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (clerkId, clerk) = await Person("rlc_clerk");
        await Grant(admin, libSec, clerkId, Read);
        var delete = (await admin.PostJson("/api/permission-levels", new { code = "rlc_delete", name = "حذف نامه‌های عمومی (آزمون)", permissions = new[] { "delete" } }))["id"].G();
        await Grant(admin, libSec, clerkId, delete, rowFilter: JsonNode.Parse("""{"field":"name","op":"startsWith","value":"عمومی"}"""));
        var (readerId, reader) = await Person("rlc_reader");
        await Grant(admin, libSec, readerId, ViewOnly);
        var export = (await admin.PostJson("/api/permission-levels", new { code = "rlc_export", name = "دریافت فایل‌های کوچک (آزمون)", permissions = new[] { "export" } }))["id"].G();
        await Grant(admin, libSec, readerId, export, rowFilter: JsonNode.Parse("""{"field":"size","op":"lt","value":1000}"""));

        var open = await UploadId(admin, lib, "عمومی-نامه.txt", "نامهٔ عمومی", query: "&publish=true");
        var closed = await UploadId(admin, lib, "محرمانه-نامه.txt", "نامهٔ محرمانه", query: "&publish=true");
        // a large draft of the open letter: readers still read its small published version
        (await NewVersion(admin, open, "عمومی-نامه.txt", TestFiles.Utf8(new string('x', 10_000)))).EnsureSuccessStatusCode();

        async Task<Dictionary<Guid, string[]>> RowCodes(HttpClient c) =>
            (await c.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray()
                .ToDictionary(r => r!["id"].G(), r => r!["permissions"]!.AsArray().Select(p => p.S()).ToArray());
        async Task<string[]> PageCodes(HttpClient c, Guid d) => (await c.GetJson($"/api/documents/{d}"))["permissions"]!.AsArray().Select(p => p.S()).ToArray();
        async Task<int> Status(Task<HttpResponseMessage> call) => (int)(await call).StatusCode;

        var clerkRows = await RowCodes(clerk);
        Assert.Contains("delete", clerkRows[open]);
        Assert.DoesNotContain("delete", clerkRows[closed]);
        Assert.Equal(403, await Status(clerk.DeleteAsync($"/api/documents/{closed}")));
        var readerRows = await RowCodes(reader);
        Assert.Contains("export", readerRows[open]);
        Assert.Contains("export", readerRows[closed]);
        Assert.Equal(200, await Status(reader.GetAsync($"/api/documents/{open}/download")));
        // the row offers what the document page offers
        foreach (var (c, rows) in new[] { (clerk, clerkRows), (reader, readerRows) })
            foreach (var d in new[] { open, closed })
                Assert.Equal(await PageCodes(c, d), rows[d]);
    }

    /// <summary>The four-eyes rule (on by default): the author of the pending version holds «تأیید محتوا» and still does
    /// not decide on it. The document page and the list row say so (makerChecker) instead of offering «تأیید»/«رد» the
    /// server refuses; another approver is offered the decision and makes it.</summary>
    [DbFact]
    public async Task ThePendingVersionsAuthorIsNotOfferedTheDecision()
    {
        var (admin, ws) = await Setup("mck");
        var lib = await Library(admin, ws, "mck-circulars", new { contentApproval = true });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (authorId, author) = await Person("mck_author");
        var (checkerId, checker) = await Person("mck_checker");
        await Grant(admin, libSec, authorId, Approve);
        await Grant(admin, libSec, checkerId, Approve);
        var doc = (await Upload(author, lib, "بخشنامه.txt", TestFiles.Utf8("متن بخشنامه"), query: "&publish=true"))["documentId"].G();

        var page = await author.GetJson($"/api/documents/{doc}");
        Assert.Equal(("pending_approval", true), (page["status"].S(), page["seesCurrent"]!.GetValue<bool>()));
        // «تأیید محتوا» stays theirs (it also lets them discard someone else's lock), the decision on their own version not
        Assert.Contains("approve", page["permissions"]!.AsArray().Select(p => p.S()));
        var rule = page["makerChecker"].S();
        var row = (await author.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray().Single()!;
        Assert.Equal(rule, row["makerChecker"].S());
        foreach (var action in new[] { "approve", "reject" })
        {
            var refused = await author.PostAsJsonAsync($"/api/documents/{doc}/{action}", new { versionId = page["visibleVersionId"].G(), comment = "بررسی شد" });
            Assert.Equal(403, (int)refused.StatusCode);
            Assert.Equal(rule, JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["title"].S());
        }

        // another approver is offered it, and decides
        var other = await checker.GetJson($"/api/documents/{doc}");
        Assert.Null(other["makerChecker"]);
        Assert.Null((await checker.GetJson($"/api/documents?libraryId={lib}"))["items"]!.AsArray().Single()!["makerChecker"]);
        (await checker.PostAsJsonAsync($"/api/documents/{doc}/approve", new { versionId = other["visibleVersionId"].G(), comment = "تأیید" })).EnsureSuccessStatusCode();
        Assert.Equal("published", (await author.GetJson($"/api/documents/{doc}"))["status"].S());
    }
}
