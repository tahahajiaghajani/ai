using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>Defects found by the review and end-to-end rounds: saving, masking and trimming of records.</summary>
public class FormsHardeningTests(TestApp app) : IClassFixture<TestApp>
{
    private async Task<HttpClient> Admin()
    {
        try { await app.CreateUser("hard_admin", admin: true); } catch (Npgsql.PostgresException) { /* created by an earlier test */ }
        return await app.Login("hard_admin");
    }

    /// <summary>A new signed-in person (names are unique per test).</summary>
    private async Task<(HttpClient Client, Guid Id)> User(string name)
    {
        var id = await app.CreateUser(name);
        return (await app.Login(name), id);
    }

    [DbFact]
    public async Task SavingTheFormsDetailsWithoutASchemaKeepsTheDraft()
    {
        var admin = await Admin();
        var ws = await FormsKit.Workspace(admin, "meta");
        var formId = await FormsKit.Form(admin, ws, "meta-form", """{"components":[{"type":"text","key":"a","label":"الف"}]}""", publish: false);
        var before = await admin.GetJson($"/api/forms/{formId}");

        // the designer's «ذخیرهٔ مشخصات» sends title, description and kind only
        var r = await admin.PutAsJsonAsync($"/api/forms/{formId}", new { title = "درخواست مرخصی", description = "شرح فرم", kind = "form" });
        Assert.Equal(200, (int)r.StatusCode);

        var after = await admin.GetJson($"/api/forms/{formId}");
        Assert.Equal("درخواست مرخصی", after["form"]!["title"]!.GetValue<string>());
        Assert.Equal("شرح فرم", after["form"]!["description"]!.GetValue<string>());
        Assert.Equal("form", after["form"]!["kind"]!.GetValue<string>());
        Assert.Equal(before["draftRev"]!.GetValue<int>(), after["draftRev"]!.GetValue<int>());
        Assert.True(JsonNode.DeepEquals(before["draftSchema"], after["draftSchema"]));
    }
}
