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
}
