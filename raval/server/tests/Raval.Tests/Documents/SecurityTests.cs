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
}
