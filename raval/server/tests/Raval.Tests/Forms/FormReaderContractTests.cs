using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Forms;

/// <summary>IFormRecords.ForReader: what another module (the process task page) may show a person of a form's data.</summary>
public class FormReaderContractTests(TestApp app) : IClassFixture<TestApp>
{
    [DbFact]
    public async Task ReaderDataIsMaskedAndTrimmedLikeTheRecordPage()
    {
        await app.CreateUser("rdr_admin", admin: true);
        var userId = await app.CreateUser("rdr_user");
        var admin = await app.Login("rdr_admin");
        var ws = await FormsKit.Workspace(admin, "reader");
        var formId = await FormsKit.Form(admin, ws, "reader_form", $$$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری"},
              {"type":"nationalCode","key":"nationalCode","label":"کد ملی","sensitive":true,"mask":"last4"},
              {"type":"text","key":"pin","label":"رمز","sensitive":true,"mask":"all"},
              {"type":"textarea","key":"note","label":"یادداشت داخلی","access":{"hiddenFor":[{"type":"user","id":"{{{userId}}}","name":"u"}]}}
            ]}
            """);
        var records = app.Services.GetRequiredService<IFormRecords>();
        var db = app.Services.GetRequiredService<Db>();
        var adminId = await db.Scalar<Guid>("select id from iam.users where username = 'rdr_admin'");
        var data = JsonNode.Parse("""{"customer":"شرکت الف","nationalCode":"0499370899","pin":"1234","note":"محرمانه"}""")!.AsObject();
        UserContext Ctx(Guid id, bool admin) => UserContext.For(new SessionUser(id, "u", "u", null, admin, true, false, "t"));

        var forUser = await records.ForReader(Ctx(userId, false), formId, 1, null, data);
        Assert.Equal("شرکت الف", forUser["customer"]!.GetValue<string>());
        Assert.Equal("••••0899", forUser["nationalCode"]!.GetValue<string>());
        Assert.Equal("••••••", forUser["pin"]!.GetValue<string>());
        Assert.False(forUser.ContainsKey("note"));
        Assert.Equal("0499370899", data["nationalCode"]!.GetValue<string>()); // the input is not changed

        var forAdmin = await records.ForReader(Ctx(adminId, true), formId, 1, null, data);
        Assert.Equal("0499370899", forAdmin["nationalCode"]!.GetValue<string>());
        Assert.Equal("محرمانه", forAdmin["note"]!.GetValue<string>());
        Assert.Equal("1234", (await records.ForReader(UserContext.System(), formId, null, null, data))["pin"]!.GetValue<string>());
    }
}
