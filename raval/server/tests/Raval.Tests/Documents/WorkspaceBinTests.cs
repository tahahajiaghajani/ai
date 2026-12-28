using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Modules.Documents;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>
/// The workspace's recycle bin, the second stage (SharePoint style): a library is deleted only by the workspace's
/// administrators («مدیریت فضای کاری») who type its name, and waits there with what a library's own bin emptied, for
/// them to restore or delete for good; deleting for good removes the rows, the securables and the files on disk that
/// nothing else uses, and the daily job does the same once the retention period is over.
/// </summary>
public class WorkspaceBinTests(TestApp app) : IClassFixture<TestApp>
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

    private static string Bin(Guid ws) => $"/api/libraries/recycle-bin?workspaceId={ws}";

    private async Task<T> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await app.Database.Db.OpenAsync();
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    }

    /// <summary>The file on disk of the current version of a document.</summary>
    private async Task<string> FileOf(Guid documentId) =>
        Path.Combine(app.Options.BlobsDir, await Scalar<string>("""
            select b.storage_path from docs.documents d join docs.document_versions v on v.id = d.current_version_id join core.blobs b on b.id = v.blob_id
            where d.id = @documentId
            """, new { documentId }));

    private static Task<HttpResponseMessage> DeleteLibrary(HttpClient c, Guid lib, string? confirm) =>
        c.DeleteAsync($"/api/libraries/{lib}" + (confirm is null ? "" : "?confirm=" + Uri.EscapeDataString(confirm)));

    [DbFact]
    public async Task ALibraryIsDeletedByTheWorkspacesAdministratorsAndWaitsInItsBin()
    {
        var (admin, ws) = await Setup("wbin1");
        var lib = await Library(admin, ws, "archive");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (editorId, editor) = await Person("wbin1_editor");
        await Grant(admin, libSec, editorId, Edit); // «ویرایش» designs the library's lists, never deletes the library
        var doc = await UploadId(admin, lib, "نامهٔ بایگانی.txt", "متن نامهٔ بایگانی‌شده");

        Assert.Equal(403, (int)(await DeleteLibrary(editor, lib, "کتابخانهٔ archive")).StatusCode);
        Assert.Equal(422, (int)(await DeleteLibrary(admin, lib, null)).StatusCode);
        Assert.Equal(422, (int)(await DeleteLibrary(admin, lib, "کتابخانهٔ دیگر")).StatusCode);
        // the name as typed on a keyboard with the Arabic «ك»/«ي» is the same name
        (await DeleteLibrary(admin, lib, "  كتابخانهٔ archive ")).EnsureSuccessStatusCode();
        Assert.Equal(404, (int)(await admin.GetAsync($"/api/libraries/{lib}")).StatusCode);
        Assert.Equal(404, (int)(await admin.GetAsync($"/api/documents/{doc}")).StatusCode);

        var bin = (await admin.GetJson(Bin(ws))).AsArray();
        var entry = bin.Single(x => x!["id"].G() == lib)!;
        Assert.Equal("library", entry["type"].S());
        Assert.Equal("کتابخانهٔ archive", entry["name"].S());
        Assert.Equal(1, entry["documents"]!.GetValue<long>());
        Assert.Equal("wbin1_admin", entry["deletedByName"].S());
        // only those who may delete it see it there, and restore it
        Assert.Empty((await editor.GetJson(Bin(ws))).AsArray());
        Assert.Equal(403, (int)(await editor.PostAsJsonAsync("/api/libraries/recycle-bin/restore", Items("library", lib))).StatusCode);

        // its key was taken meanwhile: it comes back under a free one
        var other = await Library(admin, ws, "archive");
        await admin.PostJson("/api/libraries/recycle-bin/restore", Items("library", lib));
        var back = await admin.GetJson($"/api/libraries/{lib}");
        Assert.Equal("archive-2", back["key"].S());
        Assert.Equal("نامهٔ بایگانی.txt", (await admin.GetJson($"/api/documents/{doc}"))["name"].S());
        Assert.Equal("archive", (await admin.GetJson($"/api/libraries/{other}"))["key"].S());
        Assert.DoesNotContain((await admin.GetJson(Bin(ws))).AsArray(), x => x!["id"].G() == lib);
        Assert.Equal(2, await Scalar<long>("select count(*) from core.audit_log where object_id = @lib and action in ('documents.library_deleted', 'documents.library_restored')",
            new { lib = lib.ToString() }));
    }

    [DbFact]
    public async Task PurgingALibraryRemovesItsDocumentsSecurablesAndTheFilesNothingElseUses()
    {
        var (admin, ws) = await Setup("wbin2");
        var lib = await Library(admin, ws, "old");
        var keep = await Library(admin, ws, "kept");
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "محرمانه" }))["id"].G();
        var folderSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G();
        var own = await UploadId(admin, lib, "گزارش یکتا.txt", "متنی که فقط در این کتابخانه هست ۹۸۷۶", folder);
        var ownSec = (await admin.PostJson($"/api/documents/{own}/securable", new { }))["securableId"].G();
        var shared = await UploadId(admin, lib, "بخشنامه.txt", "متن مشترک دو کتابخانه");
        var copy = await UploadId(admin, keep, "بخشنامه.txt", "متن مشترک دو کتابخانه");
        await WaitJobs(app);
        var ownFile = await FileOf(own);
        var sharedFile = await FileOf(shared);
        Assert.Equal(sharedFile, await FileOf(copy));
        Assert.True(File.Exists(ownFile));
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();

        (await DeleteLibrary(admin, lib, "کتابخانهٔ old")).EnsureSuccessStatusCode();
        await admin.PostJson("/api/libraries/recycle-bin/purge", Items("library", lib));
        // while its purge runs it can no longer be restored
        await WaitJobs(app);
        Assert.Equal(0, await Scalar<long>("select count(*) from docs.libraries where id = @lib", new { lib }));
        Assert.Equal(0, await Scalar<long>("select count(*) from docs.documents where library_id = @lib", new { lib }));
        Assert.Equal(0, await Scalar<long>("select count(*) from docs.chunks c join docs.documents d on d.id = c.document_id where d.library_id = @lib", new { lib }));
        Assert.Equal(0, await Scalar<long>("select count(*) from iam.securables where id = any(@ids)", new { ids = new[] { libSec, folderSec, ownSec } }));
        Assert.False(File.Exists(ownFile));
        // the same content in another library keeps its file
        Assert.True(File.Exists(sharedFile));
        Assert.Equal("متن مشترک دو کتابخانه", await (await admin.GetAsync($"/api/documents/{copy}/download")).Content.ReadAsStringAsync());
        Assert.DoesNotContain((await admin.GetJson(Bin(ws))).AsArray(), x => x!["id"].G() == lib);
        Assert.Equal(1, await Scalar<long>("select count(*) from core.audit_log where object_id = @lib and action = 'documents.library_purged'", new { lib = lib.ToString() }));
        Assert.Equal(404, (int)(await admin.PostAsJsonAsync("/api/libraries/recycle-bin/restore", Items("library", lib))).StatusCode);
    }

    [DbFact]
    public async Task WhatALibrarysBinEmptiesWaitsForTheAdministrators()
    {
        var (admin, ws) = await Setup("wbin3");
        var lib = await Library(admin, ws, "letters");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (userId, user) = await Person("wbin3_user");
        await Grant(admin, libSec, userId, Contribute);
        var doc = await UploadId(user, lib, "پیش‌نویس نامه.txt", "متن پیش‌نویس نامهٔ ۴۴۵۵");
        var folder = (await user.PostJson($"/api/libraries/{lib}/folders", new { name = "قدیمی" }))["id"].G();
        var inside = await UploadId(user, lib, "قدیمی.txt", "سند قدیمی ۷۷۸۸", folder);
        await WaitJobs(app);
        var file = await FileOf(doc);
        (await user.DeleteAsync($"/api/documents/{doc}")).EnsureSuccessStatusCode();
        (await user.DeleteAsync($"/api/libraries/{lib}/folders/{folder}")).EnsureSuccessStatusCode();

        // emptied from the library's bin: gone from it, kept for the workspace's administrators
        await user.PostJson($"/api/libraries/{lib}/recycle-bin/purge", new { items = new[] { new { type = "document", id = doc }, new { type = "folder", id = folder } } });
        Assert.Empty((await user.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray());
        Assert.Empty((await admin.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray());
        Assert.Empty((await user.GetJson(Bin(ws))).AsArray());
        var second = (await admin.GetJson(Bin(ws))).AsArray();
        var entry = second.Single(x => x!["id"].G() == doc)!;
        Assert.Equal("document", entry["type"].S());
        Assert.Equal(lib, entry["library"]!["id"].G());
        Assert.Equal("wbin3_user", entry["purgedByName"].S());
        Assert.Equal(1, second.Single(x => x!["id"].G() == folder)!["documents"]!.GetValue<long>());
        Assert.True(File.Exists(file));
        // the library's own bin does not take them back by id
        Assert.Equal(404, (int)(await user.PostAsJsonAsync($"/api/libraries/{lib}/recycle-bin/restore", Items("document", doc))).StatusCode);

        // restored by an administrator: back in the library's bin, where its people restore it as before
        await admin.PostJson("/api/libraries/recycle-bin/restore", new { items = new[] { new { type = "document", id = doc }, new { type = "folder", id = folder } } });
        Assert.Equal(2, (await user.GetJson($"/api/libraries/{lib}/recycle-bin")).AsArray().Count);
        await user.PostJson($"/api/libraries/{lib}/recycle-bin/restore", Items("folder", folder));
        Assert.Equal("قدیمی.txt", (await user.GetJson($"/api/documents/{inside}"))["name"].S());

        // deleted for good from the second stage: the row and the file are gone
        await user.PostJson($"/api/libraries/{lib}/recycle-bin/purge", Items("document", doc));
        Assert.Equal(403, (int)(await user.PostAsJsonAsync("/api/libraries/recycle-bin/purge", Items("document", doc))).StatusCode);
        await admin.PostJson("/api/libraries/recycle-bin/purge", Items("document", doc));
        Assert.Equal(0, await Scalar<long>("select count(*) from docs.documents where id = @doc", new { doc }));
        Assert.False(File.Exists(file));
        Assert.Empty((await admin.GetJson(Bin(ws))).AsArray());
    }

    [DbFact]
    public async Task TheDailyJobEmptiesBothStagesAndOldLibraries()
    {
        var (admin, ws) = await Setup("wbin4");
        var lib = await Library(admin, ws, "expired");
        var live = await Library(admin, ws, "live");
        var old = await UploadId(admin, live, "قدیمی.txt", "سندی که ماه‌ها در سطل مانده ۱۲۱۲");
        var recent = await UploadId(admin, live, "تازه.txt", "سندی که تازه حذف شده ۳۴۳۴");
        await UploadId(admin, lib, "سند کتابخانهٔ حذف‌شده.txt", "متن کتابخانهٔ حذف‌شده ۵۶۵۶");
        await WaitJobs(app);
        var oldFile = await FileOf(old);
        (await admin.DeleteAsync($"/api/documents/{old}")).EnsureSuccessStatusCode();
        (await admin.DeleteAsync($"/api/documents/{recent}")).EnsureSuccessStatusCode();
        await admin.PostJson($"/api/libraries/{live}/recycle-bin/purge", Items("document", old));
        (await DeleteLibrary(admin, lib, "کتابخانهٔ expired")).EnsureSuccessStatusCode();
        await using (var c = await app.Database.Db.OpenAsync())
        {
            await c.ExecuteAsync("update docs.documents set deleted_at = now() - interval '100 days' where id = @old", new { old });
            await c.ExecuteAsync("update docs.libraries set deleted_at = now() - interval '100 days' where id = @lib", new { lib });
        }

        await app.Services.GetRequiredService<JobQueue>().Enqueue(Lanes.System, RecyclePurgeJob.KindName, new { });
        await WaitJobs(app);
        Assert.Equal(0, await Scalar<long>("select count(*) from docs.documents where id = @old", new { old }));
        Assert.False(File.Exists(oldFile));
        Assert.Equal(1, await Scalar<long>("select count(*) from docs.documents where id = @recent", new { recent }));
        Assert.Equal(0, await Scalar<long>("select count(*) from docs.libraries where id = @lib", new { lib }));
    }

    /// <summary>
    /// A library deleted before the upgrade (only deleted_at was set, nothing ever purged it) waits a whole retention period
    /// in the workspace's bin from the upgrade on: the first daily run after it keeps it, and its administrators restore it.
    /// One deleted since by a person is purged as before.
    /// </summary>
    [DbFact]
    public async Task ALibraryDeletedBeforeTheUpgradeWaitsAWholeRetentionPeriod()
    {
        var (admin, ws) = await Setup("wbin6");
        var legacy = await Library(admin, ws, "legacy");
        var doc = await UploadId(admin, legacy, "قرارداد ۱۳۹۸.txt", "قرارداد وام مسکن شعبهٔ مرکزی ۹۸۹۸");
        var recent = await Library(admin, ws, "recent");
        await UploadId(admin, recent, "یادداشت.txt", "یادداشت کتابخانهٔ تازه حذف‌شده ۸۹۸۹");
        await WaitJobs(app);
        (await DeleteLibrary(admin, recent, "کتابخانهٔ recent")).EnsureSuccessStatusCode();
        var migration = Migrator.Embedded().Single(m => m.Name.StartsWith("0311_", StringComparison.Ordinal)).Sql;
        await using (var c = await app.Database.Db.OpenAsync())
        {
            // what the earlier DeleteLibrary left, 200 days ago: deleted_at only (no deleted_by, no purge requested)
            await c.ExecuteAsync("update docs.libraries set deleted_at = now() - interval '200 days' where id = @legacy", new { legacy });
            await c.ExecuteAsync("update docs.libraries set deleted_at = now() - interval '200 days' where id = @recent", new { recent });
            // the upgrade: the migration that gives such libraries their time in the bin
            await c.ExecuteAsync(migration);
        }

        // the first daily run after the upgrade (at 03:20, or within seconds of a start after it)
        await app.Services.GetRequiredService<JobQueue>().Enqueue(Lanes.System, RecyclePurgeJob.KindName, new { });
        await WaitJobs(app);
        Assert.Equal(1, await Scalar<long>("select count(*) from docs.documents where id = @doc", new { doc }));
        Assert.Equal(1, await Scalar<long>("select count(*) from docs.libraries where id = @legacy", new { legacy }));
        Assert.Equal(0, await Scalar<long>("select count(*) from docs.libraries where id = @recent", new { recent }));
        // its time in the bin runs from the upgrade; a second run of the migration changes nothing
        Assert.True(await Scalar<bool>("select deleted_at > now() - interval '5 minutes' from docs.libraries where id = @legacy", new { legacy }));
        var since = await Scalar<DateTime>("select deleted_at from docs.libraries where id = @legacy", new { legacy });
        await using (var c = await app.Database.Db.OpenAsync()) await c.ExecuteAsync(migration);
        Assert.Equal(since, await Scalar<DateTime>("select deleted_at from docs.libraries where id = @legacy", new { legacy }));
        var entry = (await admin.GetJson(Bin(ws))).AsArray().Single(x => x!["id"].G() == legacy)!;
        Assert.False(entry["purging"]!.GetValue<bool>());
        (await admin.PostAsJsonAsync("/api/libraries/recycle-bin/restore", Items("library", legacy))).EnsureSuccessStatusCode();
        Assert.Equal("قرارداد ۱۳۹۸.txt", (await admin.GetJson($"/api/documents/{doc}"))["name"].S());
    }

    [DbFact]
    public async Task AVersionRemovedForGoodTakesItsFileUnlessSomethingStillUsesIt()
    {
        var (admin, ws) = await Setup("wbin5");
        var lib = await Library(admin, ws, "limited", new { versioning = "major", maxVersions = 2 });
        var doc = await UploadId(admin, lib, "بخشنامه.txt", "بخشنامهٔ وام: نسخهٔ یکم ۷۱۷۱");
        var first = await FileOf(doc);
        var firstBlob = await Scalar<Guid>("select v.blob_id from docs.documents d join docs.document_versions v on v.id = d.current_version_id where d.id = @doc", new { doc });
        // another document with the same content: another blob of the same file on disk
        var twin = await UploadId(admin, lib, "رونوشت.txt", "بخشنامهٔ وام: نسخهٔ یکم ۷۱۷۱");
        Assert.Equal(first, await FileOf(twin));
        (await NewVersion(admin, doc, "بخشنامه.txt", TestFiles.Utf8("بخشنامهٔ وام: نسخهٔ دوم ۷۲۷۲"))).EnsureSuccessStatusCode();
        var second = await FileOf(doc);
        (await NewVersion(admin, doc, "بخشنامه.txt", TestFiles.Utf8("بخشنامهٔ وام: نسخهٔ سوم ۷۳۷۳"))).EnsureSuccessStatusCode();

        // the library keeps two versions: 1.0 went, its blob with it, the file stays for the other document
        var versions = (await admin.GetJson($"/api/documents/{doc}/versions")).AsArray();
        Assert.Equal(["3.0", "2.0"], versions.Select(v => v!["label"].S()));
        Assert.Equal(0, await Scalar<long>("select count(*) from core.blobs where id = @firstBlob", new { firstBlob }));
        Assert.True(File.Exists(first));

        // an old version deleted by hand takes its file, which nothing else uses
        (await admin.DeleteAsync($"/api/documents/{doc}/versions/{versions[1]!["id"].G()}")).EnsureSuccessStatusCode();
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(await FileOf(doc)));
    }
}
