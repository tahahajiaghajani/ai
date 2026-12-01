using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Tests.Infrastructure;
using static Raval.Tests.Documents.DocsApi;

namespace Raval.Tests.Documents;

/// <summary>What the documents API tells people about things they cannot read: names behind upload errors, stored
/// answers after access is revoked, draft details, folder securables and the workspace of a shared library.</summary>
public class DisclosureTests(TestApp app) : IClassFixture<TestApp>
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

    private static async Task<Guid> ClosedFolder(HttpClient admin, Guid lib, string name)
    {
        var folder = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name }))["id"].G();
        await BreakInheritance(admin, (await admin.PostJson($"/api/libraries/{lib}/folders/{folder}/securable", new { }))["securableId"].G());
        return folder;
    }

    [DbFact]
    public async Task UploadErrorsTellNothingAboutClosedFolders()
    {
        var (admin, ws) = await Setup("zipo");
        var lib = await Library(admin, ws, "archive");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (userId, user) = await Person("zipo_user");
        await Grant(admin, libSec, userId, Contribute);
        var secret = await ClosedFolder(admin, lib, "محرمانه");
        await UploadId(admin, lib, "دستورالعمل خزانه.txt", "دستورالعمل محرمانهٔ خزانه", secret);

        var zip = TestFiles.Zip(
            ("محرمانه/دستورالعمل خزانه.txt", TestFiles.Utf8("حدس")),
            ("محرمانه/حدس.txt", TestFiles.Utf8("حدس")),
            ("پوشه آزمون/نمونه.txt", TestFiles.Utf8("نمونه")));
        foreach (var query in new[] { "", "&replace=true" })
        {
            var items = (await (await UploadRaw(user, lib, "probe.zip", zip, path: "upload-zip", query: query)).Json()).AsArray();
            JsonNode Item(string name) => items.Single(i => i!["name"].S() == name)!;
            // an existing name and a made-up one get the same answer inside a folder the user may not add to
            Assert.Equal("error", Item("دستورالعمل خزانه.txt")["outcome"].S());
            Assert.Equal(Item("حدس.txt")["error"].S(), Item("دستورالعمل خزانه.txt")["error"].S());
            Assert.Contains(Item("نمونه.txt")["outcome"].S(), new[] { "created", "versioned" });
        }
    }

    [DbFact]
    public async Task ReadersGetTheFileDetailsOfTheVersionTheyRead()
    {
        var (admin, ws) = await Setup("meta");
        var lib = await Library(admin, ws, "forms", new { versioning = "major_minor" });
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("meta_reader");
        await Grant(admin, libSec, readerId, Read);
        var published = TestFiles.Utf8("نسخهٔ منتشرشده");
        var doc = (await Upload(admin, lib, "فرم.txt", published, query: "&publish=true"))["documentId"].G();
        (await NewVersion(admin, doc, "فرم.txt", TestFiles.Utf8("پیش‌نویس تازه با متنی بلندتر از نسخهٔ منتشرشده"))).EnsureSuccessStatusCode();

        var d = await reader.GetJson($"/api/documents/{doc}");
        Assert.Equal("1.0", d["versionLabel"].S());
        Assert.Equal(published.Length, d["size"]!.GetValue<long>());
        Assert.Equal(d["version"]!["createdAt"]!.ToJsonString(), d["updatedAt"]!.ToJsonString());
        var row = (await reader.GetJson($"/api/documents?libraryId={lib}"))["items"]![0]!;
        Assert.Equal(published.Length, row["size"]!.GetValue<long>());
        Assert.Equal(d["updatedAt"]!.ToJsonString(), row["updatedAt"]!.ToJsonString());
        Assert.Null(row["visibleSize"]);
        Assert.Equal(published.Length, (await reader.GetJson($"/api/libraries/{lib}"))["stats"]!["size"]!.GetValue<long>());
        // the editor sees the draft's
        Assert.NotEqual(published.Length, (await admin.GetJson($"/api/documents/{doc}"))["size"]!.GetValue<long>());
    }

    [DbFact]
    public async Task FolderSecurablesOnlyForThoseWhoMayShareTheFolder()
    {
        var (admin, ws) = await Setup("fsec");
        var lib = await Library(admin, ws, "files");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("fsec_reader");
        await Grant(admin, libSec, readerId, Read);
        var secret = await ClosedFolder(admin, lib, "محرمانه");
        var open = (await admin.PostJson($"/api/libraries/{lib}/folders", new { name = "عمومی" }))["id"].G();
        var openSec = (await admin.PostJson($"/api/libraries/{lib}/folders/{open}/securable", new { }))["securableId"].G();

        Assert.Equal(404, (int)(await reader.PostAsJsonAsync($"/api/libraries/{lib}/folders/{secret}/securable", new { })).StatusCode);
        Assert.Equal(403, (int)(await reader.PostAsJsonAsync($"/api/libraries/{lib}/folders/{open}/securable", new { })).StatusCode);
        Assert.Equal(openSec, (await admin.PostJson($"/api/libraries/{lib}/folders/{open}/securable", new { }))["securableId"].G());
    }

    [DbFact]
    public async Task ALibrarySharedOnItsOwnNamesNoWorkspaceThePersonCannotOpen()
    {
        var (admin, ws) = await Setup("shr");
        var lib = await Library(admin, ws, "rules");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (userId, user) = await Person("shr_user");
        await Grant(admin, libSec, userId, Read);

        Assert.Equal(404, (int)(await user.GetAsync($"/api/workspaces/{ws}")).StatusCode);
        Assert.Null((await user.GetJson($"/api/libraries/{lib}"))["workspace"]);
        // the list of every library the person may open (the «اسناد» page) has it, without the workspace
        var mine = (await user.GetJson("/api/libraries")).AsArray().Single(x => x!["id"].G() == lib)!;
        Assert.Null(mine["workspace"]);
        Assert.Equal(ws, (await admin.GetJson($"/api/libraries/{lib}"))["workspace"]!["id"].G());
        Assert.Equal(ws, (await admin.GetJson("/api/libraries")).AsArray().Single(x => x!["id"].G() == lib)!["workspace"]!["id"].G());
    }

    [DbFact]
    public async Task StoredAnswersDropWhatThePersonCanNoLongerRead()
    {
        var (admin, ws) = await Setup("conv");
        var lib = await Library(admin, ws, "circulars");
        var libSec = (await admin.GetJson($"/api/libraries/{lib}"))["securableId"].G();
        var (readerId, reader) = await Person("conv_reader");
        await Grant(admin, libSec, readerId, Read);
        var secret = await ClosedFolder(admin, lib, "محرمانه");
        var rates = await UploadId(admin, lib, "بخشنامه نرخ سود.txt", "ماده ۱ - نرخ سود سپرده کوتاه مدت عادی پنج درصد در سال است.");
        await UploadId(admin, lib, "اطلاعیه سپرده.txt", "نرخ سود سپرده بلندمدت یک ساله بیست درصد است و ماهانه پرداخت می‌شود.");
        await WaitJobs(app);

        // without a model the answer is the passages' excerpts (search mode), then a model answers a second question
        app.Ai.Available = false;
        JsonNode first;
        try { first = Final(await Sse(reader, "/api/rag/ask", new { question = "نرخ سود سپرده کوتاه مدت عادی چند درصد است؟", workspaceId = ws })); }
        finally { app.Ai.Available = true; }
        Assert.Equal("search", first["mode"].S());
        var conv = first["conversationId"].G();
        app.Ai.Responder = _ => "نرخ سود سپرده کوتاه مدت عادی پنج درصد است [1].";
        Assert.Equal("ai", Final(await Sse(reader, "/api/rag/ask", new { question = "سود سپرده کوتاه مدت عادی چقدر است؟", conversationId = conv }))["mode"].S());
        app.Ai.Responder = null;
        var before = (await reader.GetJson($"/api/rag/conversations/{conv}"))["messages"]!.AsArray();
        Assert.Contains("پنج درصد", before[1]!["content"].S());
        Assert.Contains("پنج درصد", before[3]!["content"].S());

        // the circular moves into a folder the reader cannot open
        await admin.PostJson($"/api/documents/{rates}/move", new { folderId = secret });
        var after = (await reader.GetJson($"/api/rag/conversations/{conv}"))["messages"]!.AsArray();
        var search = after[1]!;
        Assert.True(search["hiddenCitations"]!.GetValue<int>() >= 1);
        Assert.DoesNotContain("پنج درصد", search["content"].S());
        Assert.DoesNotContain("بخشنامه نرخ سود", search["content"].S());
        Assert.All(search["citations"]!.AsArray(), c => Assert.NotEqual(rates, c!["documentId"].G()));
        var answer = after[3]!;
        Assert.DoesNotContain("پنج درصد", answer["content"].S());
        Assert.True(answer["contentHidden"]!.GetValue<bool>());
        Assert.Null(answer["passages"]);
        Assert.Contains("پنج درصد", (await admin.GetJson($"/api/documents/{rates}/content"))["chunks"]![0]!["content"].S());

        // a follow-up does not hand the hidden text back to the model either
        var n = app.Ai.Requests.Count;
        app.Ai.Responder = _ => "نرخ سپرده بلندمدت بیست درصد است [1].";
        Final(await Sse(reader, "/api/rag/ask", new { question = "و سود سپرده بلندمدت یک ساله؟", conversationId = conv }));
        app.Ai.Responder = null;
        Assert.True(app.Ai.Requests.Count > n);
        Assert.All(app.Ai.Requests.Skip(n), r => Assert.DoesNotContain(r.Messages, m => m.Content.Contains("پنج درصد")));
    }
}
