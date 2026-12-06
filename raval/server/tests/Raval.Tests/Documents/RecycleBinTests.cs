using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>The recycle bin under security trimming: what it lists, who may purge a folder tree, where restored
/// items go, and uploads racing a folder delete.</summary>
public class RecycleBinTests(TestApp app) : IClassFixture<TestApp>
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

    private static object Items(string type, Guid id) => new { items = new[] { new { type, id } } };

    private async Task<bool> Exists(Guid documentId, bool live = false)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.ExecuteScalarAsync<bool>($"select exists(select 1 from docs.documents where id = @documentId{(live ? " and deleted_at is null" : "")})", new { documentId });
    }

    [DbFact]
    public async Task RecycleBinShowsOnlyFoldersThePersonMaySee()
    {
        var (admin, ws) = await Setup("bin");
        var lib = await Library(admin, ws, "treasury");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (userId, user) = await Person("bin_user");
        await Grant(admin, libSec, userId, Approve); // «تأیید» includes deleting

        // «محرمانه» is closed to the user; a sub-folder of it is deleted first, then the folder itself
        var secret = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "محرمانه" }))["id"].G();
        await BreakInheritance(admin, (await admin.PostJson($"/api/libraries/{lib}/folders/{secret}/securable", new { }))["securableId"].G());
        var vault = (await admin.PostJson($"/api/libraries/{lib}/folders", new { parentId = secret, name = "سوابق گاوصندوق ۱۴۰۴" }))["id"].G();
        await UploadId(admin, lib, "دستورالعمل خزانه.txt", "دستورالعمل محرمانهٔ خزانه", secret);
        (await admin.DeleteAsync($"/api/libraries/{lib}/folders/{vault}")).EnsureSuccessStatusCode();
        (await admin.DeleteAsync($"/api/libraries/{lib}/folders/{secret}")).EnsureSuccessStatusCode();
        // a shared folder holding one document the user may read and one they may not
        var letters = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "مکاتبات" }))["id"].G();
        await UploadId(admin, lib, "نامه.txt", "نامهٔ عادی", letters);
        var hidden = await UploadId(admin, lib, "نامهٔ محرمانه.txt", "نامهٔ محرمانه", letters);
        await BreakInheritance(admin, (await admin.PostJson($"/api/documents/{hidden}/securable", new { }))["securableId"].G());
        (await admin.DeleteAsync($"/api/libraries/{lib}/folders/{letters}")).EnsureSuccessStatusCode();

        var bin = (await user.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray();
        Assert.DoesNotContain(bin, x => x!["id"].G() == secret || x["id"].G() == vault);
        Assert.Equal(1, bin.Single(x => x!["id"].G() == letters)!["documents"]!.GetValue<long>());
        var all = (await admin.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray();
        Assert.Contains(all, x => x!["id"].G() == secret);
        Assert.Contains(all, x => x!["id"].G() == vault);
        Assert.Equal(2, all.Single(x => x!["id"].G() == letters)!["documents"]!.GetValue<long>());
        // what is not listed cannot be restored or purged by id either
        Assert.Equal(404, (int)(await user.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/restore", Items("folder", secret))).StatusCode);
        Assert.Equal(404, (int)(await user.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/purge", Items("folder", vault))).StatusCode);
    }

    [DbFact]
    public async Task PurgingAFolderNeedsRightsOverEverythingInIt()
    {
        var (admin, ws) = await Setup("prg");
        var lib = await Library(admin, ws, "office");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (userId, user) = await Person("prg_user");
        await Grant(admin, libSec, userId, Contribute); // may delete in the library

        var office = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "اداری" }))["id"].G();
        var secret = (await admin.PostJson($"/api/libraries/{lib}/folders", new { parentId = office, name = "محرمانه" }))["id"].G();
        await BreakInheritance(admin, (await admin.PostJson($"/api/libraries/{lib}/folders/{secret}/securable", new { }))["securableId"].G());
        var inside = await UploadId(admin, lib, "حقوق.txt", "جدول حقوق مدیران", secret);
        await UploadId(admin, lib, "بخشنامه.txt", "بخشنامهٔ اداری", office);
        (await admin.DeleteAsync($"/api/libraries/{lib}/folders/{office}")).EnsureSuccessStatusCode();

        // deleting the folder would have needed rights inside «محرمانه»; purging it for good needs them as well
        Assert.Equal(403, (int)(await user.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/purge", Items("folder", office))).StatusCode);
        // a folder inside a deleted tree is no recycle-bin entry of its own
        Assert.Equal(404, (int)(await admin.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/purge", Items("folder", secret))).StatusCode);
        Assert.Equal(404, (int)(await admin.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/restore", Items("folder", secret))).StatusCode);
        Assert.True(await Exists(inside));
        // emptied from the library's bin, the tree waits in the workspace's bin; deleting it there for good needs the same
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/purge", Items("folder", office));
        Assert.True(await Exists(inside));
        Assert.Equal(403, (int)(await user.PostAsJsonAsync("/api/libraries/recycle-bin/purge", Items("folder", office))).StatusCode);
        await admin.PostJson("/api/libraries/recycle-bin/purge", Items("folder", office));
        Assert.False(await Exists(inside));

        // a row filter on «حذف» keeps the other documents out of a folder delete
        var (editorId, editor) = await Person("prg_editor");
        await Grant(admin, libSec, editorId, Read);
        await Grant(admin, libSec, editorId, Contribute, rowFilter: JsonNode.Parse("""{"field":"createdBy","op":"isMe"}"""));
        var shared = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "مشترک" }))["id"].G();
        await UploadId(editor, lib, "یادداشت من.txt", "یادداشت ویرایشگر", shared);
        var others = await UploadId(admin, lib, "گزارش مدیر.txt", "گزارش مدیر", shared);
        Assert.Equal(403, (int)(await editor.DeleteAsync($"/api/libraries/{lib}/folders/{shared}")).StatusCode);
        Assert.True(await Exists(others, live: true));
    }

    [DbFact]
    public async Task RestoringIntoTheLibraryRootNeverChangesWhoReads()
    {
        var (admin, ws) = await Setup("rst");
        var lib = await Library(admin, ws, "staff");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (hrId, hr) = await Person("rst_hr");
        var (staffId, staff) = await Person("rst_staff");
        await Grant(admin, libSec, staffId, Read);
        var salaries = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "حقوق" }))["id"].G();
        var salariesSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{salaries}/securable", new { }))["securableId"].G();
        await BreakInheritance(admin, salariesSec);
        await Grant(admin, salariesSec, hrId, Contribute);

        // HR deletes a file of «حقوق», later the whole folder: the file is its own recycle-bin entry
        var salary = await UploadId(hr, lib, "salary-1405.txt", "جدول حقوق ۱۴۰۵", salaries);
        (await hr.DeleteAsync($"/api/documents/{salary}")).EnsureSuccessStatusCode();
        var payslips = (await hr.PostJson($"/api/libraries/{lib}/folders", new { parentId = salaries, name = "فیش‌ها" }))["id"].G();
        (await hr.DeleteAsync($"/api/libraries/{lib}/folders/{payslips}")).EnsureSuccessStatusCode();
        (await hr.DeleteAsync($"/api/libraries/{lib}/folders/{salaries}")).EnsureSuccessStatusCode();

        // at the library root every employee would read it: refused until its folder is back
        var refused = await hr.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/restore", Items("document", salary));
        Assert.Equal(409, (int)refused.StatusCode);
        Assert.Contains("folder_deleted", await refused.Content.ReadAsStringAsync());
        Assert.Equal(409, (int)(await hr.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/restore", Items("folder", payslips))).StatusCode);
        Assert.False(await Exists(salary, live: true));
        await hr.PostJson($"/api/libraries/{lib}/recycle-bin/restore", Items("folder", salaries));
        await hr.PostJson($"/api/libraries/{lib}/recycle-bin/restore", Items("document", salary));
        Assert.Equal(salaries, (await hr.GetJson($"/api/documents/{salary}"))["folderId"].G());
        Assert.Equal(404, (int)(await staff.GetAsync($"/api/documents/{salary}")).StatusCode);

        // a folder with the library's permissions: the root is the same audience, the document goes there
        var plain = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "اطلاعیه‌ها" }))["id"].G();
        var notice = await UploadId(admin, lib, "اطلاعیه.txt", "اطلاعیهٔ عمومی", plain);
        (await admin.DeleteAsync($"/api/documents/{notice}")).EnsureSuccessStatusCode();
        (await admin.DeleteAsync($"/api/libraries/{lib}/folders/{plain}")).EnsureSuccessStatusCode();
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/restore", Items("document", notice));
        Assert.Null((await admin.GetJson($"/api/documents/{notice}"))["folderId"]);
        Assert.Equal(200, (int)(await staff.GetAsync($"/api/documents/{notice}")).StatusCode);
    }

    /// <summary>
    /// A document deleted with its folder is restored and emptied with the folder, in both stages of the bin, never by
    /// its own id (it is no entry of its own): so it never comes back live marked as emptied, and deleted again after
    /// its folder came back it is in the library's bin, where its people restore it.
    /// </summary>
    [DbFact]
    public async Task ADocumentDeletedWithItsFolderGoesWhereItsFolderGoes()
    {
        var (admin, ws) = await Setup("batch");
        var lib = await Library(admin, ws, "letters");
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "مکاتبات" }))["id"].G();
        var doc = await UploadId(admin, lib, "نامه.txt", "متن نامهٔ اداری ۷۷۸۸", folder);
        (await admin.DeleteAsync($"/api/libraries/{lib}/folders/{folder}")).EnsureSuccessStatusCode();
        async Task<int> Status(string url, object body) => (int)(await admin.PostAsJsonAsync(url, body)).StatusCode;
        async Task<string> State()
        {
            await using var c = await app.Database.Db.OpenAsync();
            return await c.ExecuteScalarAsync<string>("""
                select concat_ws(',', case when deleted_at is null then 'live' else 'deleted' end, case when purged_at is not null then 'emptied' end)
                from docs.documents where id = @doc
                """, new { doc }) ?? "";
        }

        Assert.Equal(404, await Status($"/api/libraries/{lib}/recycle-bin/purge", Items("document", doc)));
        Assert.Equal(404, await Status($"/api/libraries/{lib}/recycle-bin/restore", Items("document", doc)));
        Assert.Equal("deleted", await State());
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/purge", Items("folder", folder));
        Assert.Equal("deleted,emptied", await State());
        Assert.Equal(404, await Status("/api/libraries/recycle-bin/restore", Items("document", doc)));
        Assert.Equal(404, await Status("/api/libraries/recycle-bin/purge", Items("document", doc)));
        Assert.Equal("deleted,emptied", await State());
        await admin.PostJson("/api/libraries/recycle-bin/restore", Items("folder", folder));
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/restore", Items("folder", folder));
        Assert.Equal("live", await State());

        (await admin.DeleteAsync($"/api/documents/{doc}")).EnsureSuccessStatusCode();
        Assert.Contains((await admin.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray(), e => e!["id"].G() == doc);
        await admin.PostJson($"/api/libraries/{lib}/recycle-bin/restore", Items("document", doc));
        Assert.Equal(folder, (await admin.GetJson($"/api/documents/{doc}"))["folderId"].G());
    }

    private async Task<Guid> UserIdOf(string username)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return await c.ExecuteScalarAsync<Guid>("select id from iam.users where username = @username", new { username });
    }

    [DbFact]
    public async Task AnUploadRacingAFolderDeleteNeverStaysLiveInIt()
    {
        var (admin, ws) = await Setup("race");
        var lib = await Library(admin, ws, "inbox");
        var adminId = await UserIdOf("race_admin");
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "ورودی" }))["id"].G();

        // someone's delete of the folder is under way (its row updated, not committed yet) while a file is uploaded into it
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await using var tx = await c.BeginTransactionAsync();
            await c.ExecuteAsync("update docs.folders set deleted_at = now(), deleted_by = @adminId, delete_batch = gen_random_uuid() where id = @folder",
                new { adminId, folder }, tx);
            var upload = Upload(admin, lib, "نامه.txt", TestFiles.Utf8("نامهٔ دیرهنگام"), folder);
            await Task.Delay(800);
            Assert.False(upload.IsCompleted); // the upload waits for the delete to finish
            await tx.CommitAsync();
            var item = await upload;
            Assert.Equal("error", item["outcome"].S());
            Assert.Equal(0, await c.ExecuteScalarAsync<long>("select count(*) from docs.documents where folder_id = @folder and deleted_at is null", new { folder }));
        }

        // a deleted tree that still holds a live document (left by such a race earlier) is not purged with it
        var other = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "بایگانی" }))["id"].G();
        var survivor = await UploadId(admin, lib, "سند زنده.txt", "سندی که حذف نشده است", other);
        await using (var c = await app.Database.Db.OpenAsync())
            await c.ExecuteAsync("update docs.folders set deleted_at = now(), deleted_by = @adminId, delete_batch = gen_random_uuid() where id = @other", new { adminId, other });
        var purge = await admin.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/purge", Items("folder", other));
        Assert.Equal(409, (int)purge.StatusCode);
        Assert.True(await Exists(survivor, live: true));
    }
}
