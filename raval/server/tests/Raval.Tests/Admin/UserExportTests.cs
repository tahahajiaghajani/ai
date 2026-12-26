using System.Text;
using System.Text.Json.Nodes;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The users export as the Users page asks for it, and its way back through the importer.</summary>
public class UserExportTests(AdminApp app) : IClassFixture<AdminApp>
{
    [DbFact]
    public async Task AnEmptyFilterExportsEveryone()
    {
        await app.User("ux_admin", admin: true);
        var admin = await app.Login("ux_admin");
        await app.User("ux_one");
        await app.User("ux_two");
        // the reported way: the page always sent status= (and q=) even with no filter
        var csv = await admin.GetStringAsync("/api/admin/users/export?format=csv&q=&status=");
        Assert.Contains("ux_one", csv);
        // RFC 4180 line ends whichever system the server runs on
        Assert.EndsWith("\r\n", csv);
        Assert.DoesNotMatch("(?<!\r)\n", csv);
        Assert.Contains("ux_two", csv);
        var listed = await admin.GetJson("/api/admin/users?q=&status=&source=");
        Assert.Contains(listed["items"]!.AsArray(), u => u!.Str("username") == "ux_one");
    }

    private async Task<JsonNode> Import(HttpClient admin, string fileName, byte[] content)
    {
        using var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(content), "file", fileName);
        var preview = await (await admin.PostAsync("/api/admin/users/import/preview?mode=upsert", form)).Json();
        Assert.Equal(0, preview["summary"]!["errors"]!.GetValue<int>());
        var rows = preview["rows"]!.AsArray().Select(r => r!["data"]).ToList();
        return await admin.PostJson("/api/admin/users/import", new { rows, mode = "upsert", generatePasswords = false, source = "local" });
    }

    [DbFact]
    public async Task ExportThenImportKeepsAttributeTypes()
    {
        await app.User("ux_rt_admin", admin: true);
        var admin = await app.Login("ux_rt_admin");
        var id = await app.User("ux_nouri");
        var before = JsonNode.Parse("""{"grade":5,"regions":["تهران","فارس"],"remote":true,"branch_code":"0012"}""")!.AsObject();
        await admin.PutJson($"/api/admin/users/{id}/attributes", new { attributes = before });
        async Task<JsonObject> Stored() => (await app.Db.Scalar<JsonObject>("select attributes from iam.users where id = @id", new { id }))!;

        // the export reads as people write: a list as «تهران، فارس», no escaped Unicode
        var csv = await admin.GetStringAsync("/api/admin/users/export?format=csv&q=ux_nouri");
        Assert.Contains("تهران، فارس", csv);
        Assert.DoesNotContain("\\u", csv);

        // the reported way: the unchanged file back in «create and update» mode
        await Import(admin, "same.csv", Encoding.UTF8.GetBytes(csv));
        Assert.True(JsonNode.DeepEquals(before, await Stored()), (await Stored()).ToJsonString());

        // an edited cell keeps the stored type (Persian digits included)
        var edited = "نام کاربری,ویژگی:grade,ویژگی:regions,ویژگی:remote\nux_nouri,۶,\"تهران، اصفهان\",false\n";
        await Import(admin, "edited.csv", Encoding.UTF8.GetBytes(edited));
        var after = await Stored();
        Assert.Equal(6m, after["grade"]!.GetValue<decimal>());
        Assert.Equal(["تهران", "اصفهان"], after["regions"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.False(after["remote"]!.GetValue<bool>());
        Assert.Equal("0012", after["branch_code"]!.GetValue<string>());
    }
}
