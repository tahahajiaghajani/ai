using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Tests.Bpm;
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

    /// <summary>A task bound to an older version of the form shows its data as the record page shows a record of that
    /// version: a field a later version hides from the person (or makes sensitive) is left out (or masked) there too.</summary>
    [DbFact]
    public async Task WhatALaterVersionHidesOrMasksIsHiddenOrMaskedInDataOfAnOlderVersion()
    {
        await app.CreateUser("rdv_admin", admin: true);
        var userId = await app.CreateUser("rdv_user");
        var admin = await app.Login("rdv_admin");
        var ws = await FormsKit.Workspace(admin, "readerv");
        string Schema(string later) => $$"""
            {"components":[
              {"type":"text","key":"customer","label":"مشتری"},
              {"type":"text","key":"account","label":"حساب"{{(later.Length > 0 ? ""","sensitive":true,"mask":"last4" """ : "")}}},
              {"type":"textarea","key":"note","label":"یادداشت داخلی"{{later}}}
            ]}
            """;
        var formId = await FormsKit.Form(admin, ws, "reader_versions", Schema(""));
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = JsonNode.Parse(Schema($$""","access":{"hiddenFor":[{"type":"user","id":"{{userId}}","name":"u"}]}""")), rev });
        await admin.PostJson($"/api/forms/{formId}/publish", new { note = "نسخهٔ دوم" });
        var records = app.Services.GetRequiredService<IFormRecords>();
        var data = JsonNode.Parse("""{"customer":"شرکت الف","account":"0101234567895678","note":"محرمانه"}""")!.AsObject();
        var user = UserContext.For(new SessionUser(userId, "u", "u", null, false, true, false, "t"));

        var forUser = await records.ForReader(user, formId, 1, null, data);
        Assert.Equal("شرکت الف", forUser["customer"]!.GetValue<string>());
        Assert.Equal("••••5678", forUser["account"]!.GetValue<string>());
        Assert.False(forUser.ContainsKey("note"), "a field version 2 hides from the person is shown in data of version 1: " + forUser.ToJsonString());
    }

    private static string CaseSchema(string noteAccess, bool accountSensitive) => $$"""
        {"components":[
          {"type":"text","key":"customer","label":"مشتری","required":true},
          {"type":"text","key":"account","label":"حساب","sensitive":{{(accountSensitive ? "true" : "false")}},"mask":"last4"},
          {"type":"textarea","key":"note","label":"یادداشت داخلی"{{noteAccess}}}
        ]}
        """;

    private static string HiddenFor(Guid userId) => $$""","access":{"hiddenFor":[{"type":"user","id":"{{userId}}","name":"u"}]}""";

    private static async Task Republish(HttpClient admin, Guid formId, string schema)
    {
        var rev = (await admin.GetJson($"/api/forms/{formId}"))["draftRev"]!.GetValue<int>();
        await admin.PutJson($"/api/forms/{formId}", new { schema = JsonNode.Parse(schema), rev });
        await admin.PostJson($"/api/forms/{formId}/publish", new { note = "نسخهٔ تازه" });
    }

    /// <summary>A record is read by the version it was saved under, whatever version the caller's step is bound to: what
    /// that version hides from the person or masks stays hidden or masked although a later version (the step's and the
    /// current one) lifted it — exactly as on the record page.</summary>
    [DbFact]
    public async Task ARecordIsReadByItsOwnVersionNotTheStepsVersion()
    {
        await app.CreateUser("rdo_admin", admin: true);
        var userId = await app.CreateUser("rdo_user");
        var admin = await app.Login("rdo_admin");
        var ws = await FormsKit.Workspace(admin, "readero");
        var formId = await FormsKit.Form(admin, ws, "reader_own", CaseSchema(HiddenFor(userId), accountSensitive: true));
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, formId), userId, BuiltinLevels.ReadLevel.Id);
        var recordId = Guid.Parse((await FormsKit.Create(admin, formId, new { customer = "شرکت الف", account = "0101234567895678", note = "محرمانه" }))["id"]!.GetValue<string>());
        await Republish(admin, formId, CaseSchema("", accountSensitive: false));
        var records = app.Services.GetRequiredService<IFormRecords>();
        var data = (await records.GetRecordData(recordId))!;
        var user = UserContext.For(new SessionUser(userId, "u", "u", null, false, true, false, "t"));

        var page = (await (await app.Login("rdo_user")).GetJson($"/api/forms/{formId}/records/{recordId}"))["record"]!["data"]!;
        Assert.Null(page["note"]);
        Assert.Equal("••••5678", page["account"]!.GetValue<string>());
        var forStep = await records.ForReader(user, formId, 2, recordId, data);
        Assert.False(forStep.ContainsKey("note"), "the record's version hides the note, yet data read for a step of version 2 shows it: " + forStep.ToJsonString());
        Assert.Equal("••••5678", forStep["account"]!.GetValue<string>());
        Assert.Equal("شرکت الف", forStep["customer"]!.GetValue<string>());
        // without a record, data of a version is read by that version (and the current one): version 2 lifted both
        var unsaved = await records.ForReader(user, formId, 2, null, data);
        Assert.Equal("محرمانه", unsaved["note"]!.GetValue<string>());
        Assert.Equal("0101234567895678", unsaved["account"]!.GetValue<string>());
    }

    /// <summary>A case record keeps the version it was created under; a later step of the case is bound to the version
    /// current when the step was created. The step's page shows the case record as the record's own page does, and what
    /// comes back unchanged from that view (a masked value) does not overwrite the record.</summary>
    [DbFact]
    public async Task ALaterStepOfACaseShowsTheCaseRecordAsItsOwnVersionDoes()
    {
        await app.CreateUser("rtv_admin", admin: true);
        var reviewerId = await app.CreateUser("rtv_reviewer", displayName: "کارشناس بررسی");
        var admin = await app.Login("rtv_admin");
        var db = app.Database.Db;
        var adminId = await db.Scalar<Guid>("select id from iam.users where username = 'rtv_admin'");
        var ws = await FormsKit.Workspace(admin, "rtv");
        const string formKey = "rtv-case";
        var form = await FormsKit.Form(admin, ws, formKey, CaseSchema(HiddenFor(reviewerId), accountSensitive: true));
        await FormsKit.Grant(admin, await FormsKit.SecurableOf(admin, form), reviewerId, BuiltinLevels.ReadLevel.Id);
        var key = "rtv" + Guid.NewGuid().ToString("N")[..6];
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key, name = "پرونده" }))["id"]!.GetValue<Guid>();
        var xml = B.Doc($$"""
            {{B.Start("start", new { form = new { key = formKey } })}}
            {{B.User("prepare", new { assignment = B.ToUser(adminId), form = new { key = formKey } }, "آماده‌سازی")}}
            {{B.User("review", new { assignment = B.ToUser(reviewerId), form = new { key = formKey } }, "بررسی")}}
            {{B.End()}}{{B.Flows("start", "prepare", "review", "end")}}
            """);
        await admin.PutJson($"/api/processes/{processId}/draft", new { xml });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        // the case record is created under version 1, which hides the note from the reviewer and masks the account
        var started = await admin.PostJson($"/api/processes/{processId}/start", new { data = new { customer = "پرونده", account = "0101234567895678", note = "محرمانه" } });
        var instanceId = started["instanceId"]!.GetValue<Guid>();
        var recordId = await db.Scalar<Guid>("select id from forms.records where process_instance_id = @instanceId", new { instanceId });

        // version 2 lifts both (for records saved under it); the next step is created now, bound to version 2
        await Republish(admin, form, CaseSchema("", accountSensitive: false));
        var prepare = await db.Scalar<Guid>("select id from bpm.tasks where instance_id = @instanceId and node_id = 'prepare'", new { instanceId });
        await admin.PostJson($"/api/tasks/{prepare}/complete", new { data = new { customer = "پرونده" } });
        var review = await db.Scalar<Guid>("select id from bpm.tasks where instance_id = @instanceId and node_id = 'review'", new { instanceId });
        Assert.Equal(1, await db.Scalar<int>("select form_version from forms.records where id = @recordId", new { recordId }));
        Assert.Equal(2, await db.Scalar<int>("select form_version from bpm.tasks where id = @review", new { review }));

        var reviewer = await app.Login("rtv_reviewer");
        var page = await reviewer.GetJson($"/api/forms/{form}/records/{recordId}");
        Assert.Null(page["record"]!["data"]!["note"]);
        Assert.Equal("••••5678", page["record"]!["data"]!["account"]!.GetValue<string>());
        var shown = (await reviewer.GetJson($"/api/tasks/{review}"))["form"]!["data"]!.AsObject();
        Assert.False(shown.ContainsKey("note"), "the step's page shows the note the record page hides: " + shown.ToJsonString());
        Assert.Equal("••••5678", shown["account"]!.GetValue<string>());

        // the reviewer sends back what they saw: the masked account stands for the real one, the note they did not see stays
        await reviewer.PostJson($"/api/tasks/{review}/complete", new { data = shown });
        var saved = (await app.Services.GetRequiredService<IFormRecords>().GetRecordData(recordId))!;
        Assert.Equal("0101234567895678", saved["account"]!.GetValue<string>());
        Assert.Equal("محرمانه", saved["note"]!.GetValue<string>());
    }
}
