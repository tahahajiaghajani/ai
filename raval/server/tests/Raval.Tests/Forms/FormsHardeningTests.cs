using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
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

    [DbFact]
    public async Task ValidateReturnsTheDataAsTheCallerMaySeeIt()
    {
        var admin = await Admin();
        var (teller, tellerId) = await User("val_teller");
        var ws = await FormsKit.Workspace(admin, "validate");
        var formId = await FormsKit.Form(admin, ws, "customers-v", $$$"""
            {"components":[
              {"type":"text","key":"name","label":"نام","required":true},
              {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4","unique":true},
              {"type":"textarea","key":"note","label":"یادداشت","access":{"hiddenFor":[{"type":"user","id":"{{{tellerId}}}","name":"t"}]}}
            ]}
            """);
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), tellerId, BuiltinLevels.ContributeLevel.Id);
        var rid = (await FormsKit.Create(admin, formId, new { name = "علی", nationalCode = "0499370899", note = "محرمانه" }))["id"]!.GetValue<string>();
        await using var c = await app.Database.Db.OpenAsync();
        var audits = await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log");

        // an editor without ViewSensitive gets the record back masked and trimmed, as on the record page
        var check = await teller.PostJson($"/api/forms/{formId}/validate", new { recordId = rid, data = new { } });
        Assert.True(check["valid"]!.GetValue<bool>());
        Assert.Equal("••••0899", check["data"]!["nationalCode"]!.GetValue<string>());
        Assert.Null(check["data"]!["note"]);
        Assert.Equal("علی", check["data"]!["name"]!.GetValue<string>());
        Assert.DoesNotContain("0499370899", check.ToJsonString());

        // a new record: nothing is numbered, written or audited
        var fresh = await teller.PostJson($"/api/forms/{formId}/validate", new { data = new { name = "رضا", nationalCode = "0012345679" } });
        Assert.True(fresh["valid"]!.GetValue<bool>());
        Assert.Equal("••••5679", fresh["data"]!["nationalCode"]!.GetValue<string>());
        var invalid = await teller.PostJson($"/api/forms/{formId}/validate", new { data = new { nationalCode = "123" } });
        Assert.False(invalid["valid"]!.GetValue<bool>());
        Assert.Equal("«نام» لازم است.", invalid["errors"]!["name"]![0]!.GetValue<string>());
        Assert.Equal(1, await c.ExecuteScalarAsync<long>("select count(*) from forms.records where form_id = @formId", new { formId }));
        Assert.Equal(audits, await c.ExecuteScalarAsync<long>("select count(*) from core.audit_log"));

        // a record the person cannot read is not found (no edit-permission message that reveals it)
        var (submitter, submitterId) = await User("val_submitter");
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), submitterId, BuiltinLevels.Submit.Id);
        Assert.Equal(404, await submitter.PostAsJsonAsync($"/api/forms/{formId}/validate", new { recordId = rid, data = new { } }).Status());
    }
}
