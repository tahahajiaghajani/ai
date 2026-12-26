using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// The files in the fields of a case's record are read by the people the process shows them to — on a task page through
/// the step's field states, on the start form by the initiator, on the case page by its monitors —, though none of them may
/// read the record through the form's permissions; nobody else, no file of a field a page hides or masks, none of a record
/// in the recycle bin. Every download is audited as any other.
/// </summary>
public class CaseFileAccessTests(TestApp app) : IClassFixture<TestApp>
{
    private sealed record CaseSetup(HttpClient Admin, Guid FormId, Guid ProcessId, Guid CaseId, Guid RecordId, Guid Review,
        Guid Doc, Guid Secret, Guid Note, Guid Scan);

    /// <summary>
    /// A request whose initiator «{tag}_ini», who may only start the process, filled in the start form with a document, a
    /// sensitive attachment, a note and a row of a grid with a scan. It waits at the review of «{tag}_rev», who holds no
    /// right on the form or the process: the step shows every field read-only but the note, which it hides.
    /// </summary>
    private async Task<CaseSetup> Case(string tag)
    {
        await app.CreateUser(tag + "_admin", admin: true);
        var admin = await app.Login(tag + "_admin");
        var initiatorId = await app.CreateUser(tag + "_ini");
        var reviewerId = await app.CreateUser(tag + "_rev");
        var ws = await FormsKit.Workspace(admin, tag);
        var formKey = tag + "-request";
        var formId = await FormsKit.Form(admin, ws, formKey, """
            {"components":[
              {"type":"text","key":"title","label":"عنوان","required":true},
              {"type":"file","key":"doc","label":"سند"},
              {"type":"file","key":"secret","label":"پیوست محرمانه","sensitive":true},
              {"type":"file","key":"note","label":"یادداشت آغازگر"},
              {"type":"grid","key":"items","label":"اقلام","components":[
                {"type":"text","key":"name","label":"نام"},
                {"type":"file","key":"scan","label":"اسکن"}
              ]}
            ]}
            """);
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key = tag + "proc", name = "درخواست با پیوست" }))["id"]!.GetValue<Guid>();
        await admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key = formKey } })}}
                {{B.User("review", new { assignment = B.ToUser(reviewerId), form = new { key = formKey }, defaultFieldState = "readonly", fieldStates = new { note = "hidden" } }, "بررسی")}}
                {{B.End()}}{{B.Flows("start", "review", "end")}}
                """),
        });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        await FormsKit.Grant(admin, await ProcessSecurable(processId), initiatorId, BuiltinLevels.Submit.Id);

        var initiator = await app.Login(tag + "_ini");
        async Task<(Guid Id, JsonObject Value)> Upload(string name)
        {
            var id = await FormsKit.Upload(initiator, name, Encoding.UTF8.GetBytes("متن " + name), "text/plain");
            return (id, new JsonObject { ["id"] = id.ToString(), ["name"] = name });
        }
        var doc = await Upload("سند.txt");
        var secret = await Upload("محرمانه.txt");
        var note = await Upload("یادداشت.txt");
        var scan = await Upload("اسکن.txt");
        var caseId = (await initiator.PostJson($"/api/processes/{processId}/start", new
        {
            data = new JsonObject
            {
                ["title"] = "درخواست " + tag, ["doc"] = doc.Value, ["secret"] = secret.Value, ["note"] = note.Value,
                ["items"] = new JsonArray(new JsonObject { ["name"] = "قلم نخست", ["scan"] = scan.Value }),
            },
        }))["instanceId"]!.GetValue<Guid>();
        var recordId = await app.Database.Db.Scalar<Guid>("select record_id from bpm.instances where id = @caseId", new { caseId });
        var review = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @caseId and node_id = 'review'", new { caseId });
        return new CaseSetup(admin, formId, processId, caseId, recordId, review, doc.Id, secret.Id, note.Id, scan.Id);
    }

    private Task<Guid> ProcessSecurable(Guid processId) =>
        app.Database.Db.Scalar<Guid>("select securable_id from bpm.processes where id = @processId", new { processId });

    private static Task<int> Download(HttpClient c, Guid blob) => c.GetAsync($"/api/files/{blob}").Status();

    /// <summary>The initiator's own uploads are theirs for a day (UploaderBlobAccess): a day later only the case serves them.</summary>
    private Task AgeUploads(CaseSetup s) =>
        app.Database.Db.Exec("update core.blobs set created_at = now() - interval '2 days' where id = any(@ids)",
            new { ids = new[] { s.Doc, s.Secret, s.Note, s.Scan } });

    [DbFact]
    public async Task TheAssigneeDownloadsTheFilesTheirStepShowsAndStillOnceTheyHaveDoneIt()
    {
        var s = await Case("cfa1");
        var reviewerId = await app.Database.Db.Scalar<Guid>("select id from iam.users where username = 'cfa1_rev'");
        var reviewer = await app.Login("cfa1_rev");
        // no right on the form: the form's own rule (FormBlobAccess) gives them nothing
        Assert.Equal(404, await reviewer.GetAsync($"/api/forms/{s.FormId}/records/{s.RecordId}").Status());

        var page = await reviewer.GetJson($"/api/tasks/{s.Review}");
        Assert.Equal(s.Doc.ToString(), page["form"]!["data"]!["doc"]!["id"]!.GetValue<string>());
        Assert.Equal(200, await Download(reviewer, s.Doc));
        // a cell of a grid (forms.record_files keys it «grid.column»)
        Assert.Equal("items.scan", await app.Database.Db.Scalar<string>("select field_key from forms.record_files where blob_id = @blob", new { blob = s.Scan }));
        Assert.Equal(200, await Download(reviewer, s.Scan));

        // saved, as any file is: the download is audited
        var saved = await reviewer.GetAsync($"/api/files/{s.Doc}?download=true");
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("متن سند.txt", await saved.Content.ReadAsStringAsync());
        Assert.True(await app.Database.Db.Scalar<bool>(
            "select exists(select 1 from core.audit_log where action = 'file.downloaded' and object_id = @blob and actor_id = @reviewerId)",
            new { blob = s.Doc.ToString(), reviewerId }));

        // done: the step's page stays open to whoever did it (a performer stays a participant of the case) and still shows
        // them the document they reviewed — they saw it, and may read it still
        await reviewer.PostJson($"/api/tasks/{s.Review}/complete", new { data = new { } });
        Assert.Equal("completed", await app.Database.Db.Scalar<string>("select status from bpm.instances where id = @id", new { id = s.CaseId }));
        Assert.Equal(s.Doc.ToString(), (await reviewer.GetJson($"/api/tasks/{s.Review}"))["form"]!["data"]!["doc"]!["id"]!.GetValue<string>());
        Assert.Equal(200, await Download(reviewer, s.Doc));
        Assert.Equal(200, await Download(reviewer, s.Scan));
        // what the step never showed it does not show once done either
        Assert.Equal(403, await Download(reviewer, s.Note));
    }

    [DbFact]
    public async Task AFileOfAFieldTheStepHidesIsNotServedToItsAssignee()
    {
        var s = await Case("cfa2");
        var reviewer = await app.Login("cfa2_rev");
        var data = (await reviewer.GetJson($"/api/tasks/{s.Review}"))["form"]!["data"]!.AsObject();
        Assert.False(data.ContainsKey("note"), "the step hides the note: " + data.ToJsonString());
        Assert.Equal(403, await Download(reviewer, s.Note));
        Assert.Equal(200, await Download(reviewer, s.Doc));
    }

    [DbFact]
    public async Task ASensitiveFileTheStepShowsMaskedIsServedOnlyWithViewSensitive()
    {
        var s = await Case("cfa3");
        var reviewerId = await app.Database.Db.Scalar<Guid>("select id from iam.users where username = 'cfa3_rev'");
        var reviewer = await app.Login("cfa3_rev");
        var masked = (await reviewer.GetJson($"/api/tasks/{s.Review}"))["form"]!["data"]!["secret"]!;
        Assert.IsAssignableFrom<JsonValue>(masked);
        Assert.DoesNotContain(s.Secret.ToString(), masked.ToJsonString());
        Assert.Equal(403, await Download(reviewer, s.Secret));

        // «دیدن داده‌های حساس» on the form, still without reading its records: the step shows the file, and serves it
        var level = (await s.Admin.PostJson("/api/permission-levels", new { code = "cfa3_sensitive", name = "دیدن داده‌های حساس (آزمون)", permissions = new[] { "browse", "sensitive" } }))["id"]!.GetValue<Guid>();
        await FormsKit.Grant(s.Admin, await FormsKit.SecurableOf(s.Admin, s.FormId), reviewerId, level);
        Assert.Equal(404, await reviewer.GetAsync($"/api/forms/{s.FormId}/records/{s.RecordId}").Status());
        Assert.Equal(s.Secret.ToString(), (await reviewer.GetJson($"/api/tasks/{s.Review}"))["form"]!["data"]!["secret"]!["id"]!.GetValue<string>());
        Assert.Equal(200, await Download(reviewer, s.Secret));
    }

    [DbFact]
    public async Task NobodyWithoutATaskOrARightOnTheCaseDownloadsItsFiles()
    {
        var s = await Case("cfa4");
        // one who may start the process (and so reads the cases they start), and one who may do nothing at all
        var starterId = await app.CreateUser("cfa4_starter");
        await FormsKit.Grant(s.Admin, await ProcessSecurable(s.ProcessId), starterId, BuiltinLevels.Submit.Id);
        await app.CreateUser("cfa4_nobody");
        foreach (var name in new[] { "cfa4_starter", "cfa4_nobody" })
        {
            var c = await app.Login(name);
            Assert.Equal(404, await c.GetAsync($"/api/instances/{s.CaseId}").Status());
            Assert.Equal(404, await c.GetAsync($"/api/tasks/{s.Review}").Status());
            foreach (var blob in new[] { s.Doc, s.Secret, s.Note, s.Scan })
                Assert.Equal(403, await Download(c, blob));
        }
    }

    [DbFact]
    public async Task TheInitiatorDownloadsTheFilesOfTheirStartFormAfterTheirUploadDay()
    {
        var s = await Case("cfa5");
        var initiator = await app.Login("cfa5_ini");
        await AgeUploads(s);
        // the note only their start form shows (the review hides it); the document every page shows
        Assert.Equal(200, await Download(initiator, s.Note));
        Assert.Equal(200, await Download(initiator, s.Doc));
        Assert.Equal(200, await Download(initiator, s.Scan));
        // the sensitive attachment is read masked by whoever does not hold «دیدن داده‌های حساس», the initiator too
        Assert.Equal(403, await Download(initiator, s.Secret));
        // the uploader's day is not what served them: another who uploaded nothing of it reads none of it
        var reviewer = await app.Login("cfa5_rev");
        Assert.Equal(403, await Download(reviewer, s.Note));
    }

    [DbFact]
    public async Task AMonitorDownloadsWhatTheCasePageAndItsTaskPagesShowThem()
    {
        var s = await Case("cfa6");
        var monitorId = await app.CreateUser("cfa6_mon");
        await FormsKit.Grant(s.Admin, await ProcessSecurable(s.ProcessId), monitorId, BuiltinLevels.Monitor.Id);
        var monitor = await app.Login("cfa6_mon");
        await AgeUploads(s);
        // the case page shows the monitor the variables, the note among them, though the review step hides it
        var variables = (await monitor.GetJson($"/api/instances/{s.CaseId}"))["variables"]!;
        Assert.Equal(s.Note.ToString(), variables["note"]!["id"]!.GetValue<string>());
        Assert.Equal(200, await Download(monitor, s.Note));
        Assert.Equal(200, await Download(monitor, s.Doc));
        Assert.Equal(200, await Download(monitor, s.Scan));
        // masked on both pages without «دیدن داده‌های حساس»
        Assert.DoesNotContain(s.Secret.ToString(), variables.ToJsonString());
        Assert.Equal(403, await Download(monitor, s.Secret));
    }

    [DbFact]
    public async Task ARecordInTheRecycleBinServesNoneOfItsFilesNorDoesOneOfAFormInIt()
    {
        var s = await Case("cfa7");
        var monitorId = await app.CreateUser("cfa7_mon");
        await FormsKit.Grant(s.Admin, await ProcessSecurable(s.ProcessId), monitorId, BuiltinLevels.Monitor.Id);
        var reviewer = await app.Login("cfa7_rev");
        var initiator = await app.Login("cfa7_ini");
        var monitor = await app.Login("cfa7_mon");
        await AgeUploads(s);
        Assert.Equal(200, await Download(reviewer, s.Doc));

        Assert.True((await s.Admin.DeleteAsync($"/api/forms/{s.FormId}/records/{s.RecordId}")).IsSuccessStatusCode);
        foreach (var c in new[] { reviewer, initiator, monitor })
            foreach (var blob in new[] { s.Doc, s.Note, s.Scan })
                Assert.Equal(403, await Download(c, blob));

        // restored, it serves them again
        Assert.True((await s.Admin.PostAsJsonAsync($"/api/forms/{s.FormId}/records/{s.RecordId}/restore", new { })).IsSuccessStatusCode);
        Assert.Equal(200, await Download(reviewer, s.Doc));
        Assert.Equal(200, await Download(initiator, s.Note));
        Assert.Equal(200, await Download(monitor, s.Note));

        // its form in the recycle bin takes its records there with it (the task page is no longer found), though the case
        // page still lists the variables
        Assert.True((await s.Admin.DeleteAsync($"/api/forms/{s.FormId}")).IsSuccessStatusCode);
        Assert.Equal(s.Note.ToString(), (await monitor.GetJson($"/api/instances/{s.CaseId}"))["variables"]!["note"]!["id"]!.GetValue<string>());
        foreach (var c in new[] { reviewer, initiator, monitor })
            foreach (var blob in new[] { s.Doc, s.Note, s.Scan })
                Assert.Equal(403, await Download(c, blob));
    }

    /// <summary>Forms A (a title and a sensitive file) and B (a comment); «{tag}_y» holds no right on either.</summary>
    private async Task<(HttpClient Admin, Guid Ws, Guid FormA, Guid FormB, Guid YId)> TwoForms(string tag)
    {
        await app.CreateUser(tag + "_admin", admin: true);
        var admin = await app.Login(tag + "_admin");
        var yId = await app.CreateUser(tag + "_y");
        var ws = await FormsKit.Workspace(admin, tag);
        var formA = await FormsKit.Form(admin, ws, tag + "-a", """
            {"components":[
              {"type":"text","key":"title","label":"عنوان"},
              {"type":"file","key":"secret","label":"پیوست محرمانه","sensitive":true}
            ]}
            """);
        var formB = await FormsKit.Form(admin, ws, tag + "-b", """{"components":[{"type":"text","key":"comment","label":"نظر"}]}""");
        return (admin, ws, formA, formB, yId);
    }

    /// <summary>
    /// Y's step of form B, of a case whose record is of form A: their page holds nothing of the case record (no file to
    /// serve them), and doing the step saves a record of form B of its own — never the case record, which form B could
    /// not save (the case would be stuck at the step) — and the case goes on.
    /// </summary>
    private async Task StepOfAnotherForm(Guid caseId, HttpClient y, Guid step, Guid formA, Guid formB, Guid secret)
    {
        var recordId = await app.Database.Db.Scalar<Guid>("select record_id from bpm.instances where id = @caseId", new { caseId });
        Assert.Equal(formA, await app.Database.Db.Scalar<Guid>("select form_id from forms.records where id = @recordId", new { recordId }));
        Assert.Equal(404, await y.GetAsync($"/api/forms/{formA}/records/{recordId}").Status());

        var page = (await y.GetJson($"/api/tasks/{step}"))["form"]!;
        Assert.DoesNotContain(secret.ToString(), page.ToJsonString());
        Assert.DoesNotContain("secret", page["data"]!.AsObject().Select(kv => kv.Key));
        Assert.Equal("task", page["mode"]!.GetValue<string>());
        Assert.Null(page["recordId"]);
        Assert.Equal(403, await Download(y, secret));

        var completed = await y.PostAsJsonAsync($"/api/tasks/{step}/complete", new { data = new { comment = "نظر من" } });
        Assert.True(completed.IsSuccessStatusCode, $"{(int)completed.StatusCode} {await completed.Content.ReadAsStringAsync()}");
        var own = await app.Database.Db.Scalar<Guid>("select record_id from bpm.tasks where id = @step", new { step });
        Assert.NotEqual(recordId, own);
        Assert.Equal(formB, await app.Database.Db.Scalar<Guid>("select form_id from forms.records where id = @own", new { own }));
        Assert.Equal("نظر من", await app.Database.Db.Scalar<string>("select data->>'comment' from forms.records where id = @own", new { own }));
        // the case record is as its own step left it, and still the case's
        Assert.Equal(recordId, await app.Database.Db.Scalar<Guid>("select record_id from bpm.instances where id = @caseId", new { caseId }));
        Assert.Equal(secret.ToString(), await app.Database.Db.Scalar<string>("select data->'secret'->>'id' from forms.records where id = @recordId", new { recordId }));
        // done, the page shows the step's own record, and still nothing of the case record
        var done = (await y.GetJson($"/api/tasks/{step}"))["form"]!;
        Assert.Equal(own.ToString(), done["recordId"]!.GetValue<string>());
        Assert.DoesNotContain(secret.ToString(), done.ToJsonString());
        Assert.Equal(403, await Download(y, secret));
    }

    [DbFact]
    public async Task AParallelStepOfAnotherFormNeitherReadsNorServesTheCaseRecordAndIsDone()
    {
        var (admin, ws, formA, formB, yId) = await TwoForms("cfa8");
        var initiatorId = await app.CreateUser("cfa8_ini");
        var xId = await app.CreateUser("cfa8_x");
        // no start form: both steps are made before the case has a record, the first to save one fixes its form
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key = "cfa8proc", name = "دو مرحلهٔ هم‌زمان" }))["id"]!.GetValue<Guid>();
        await admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start")}}{{B.And("split")}}
                {{B.User("a", new { assignment = B.ToUser(xId), form = new { key = "cfa8-a" } }, "ثبت مدارک")}}
                {{B.User("b", new { assignment = B.ToUser(yId), form = new { key = "cfa8-b" } }, "نظر")}}
                {{B.And("join")}}{{B.End()}}
                {{B.Flows("start", "split", "a", "join", "end")}}{{B.Flow("split", "b")}}{{B.Flow("b", "join")}}
                """),
        });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        await FormsKit.Grant(admin, await ProcessSecurable(processId), initiatorId, BuiltinLevels.Submit.Id);
        var initiator = await app.Login("cfa8_ini");
        var caseId = (await initiator.PostJson($"/api/processes/{processId}/start", new { data = new JsonObject() }))["instanceId"]!.GetValue<Guid>();
        var a = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @caseId and node_id = 'a'", new { caseId });
        var b = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @caseId and node_id = 'b'", new { caseId });
        Assert.Equal("case", await app.Database.Db.Scalar<string>("select config->>'formMode' from bpm.tasks where id = @b", new { b }));

        // x fills in the case record (form A) with a sensitive file
        var x = await app.Login("cfa8_x");
        var secret = await FormsKit.Upload(x, "محرمانه.txt", Encoding.UTF8.GetBytes("متن محرمانه"), "text/plain");
        await x.PostJson($"/api/tasks/{a}/complete", new
        {
            data = new JsonObject { ["title"] = "درخواست", ["secret"] = new JsonObject { ["id"] = secret.ToString(), ["name"] = "محرمانه.txt" } },
        });
        var y = await app.Login("cfa8_y");
        // the page of step a masks the file for y, as form A's rule does
        Assert.DoesNotContain(secret.ToString(), (await y.GetJson($"/api/tasks/{a}"))["form"]!.ToJsonString());
        await StepOfAnotherForm(caseId, y, b, formA, formB, secret);
        Assert.Equal("completed", await app.Database.Db.Scalar<string>("select status from bpm.instances where id = @caseId", new { caseId }));
    }

    [DbFact]
    public async Task AStepGivenTheCaseRecordOnAnotherFormKeepsARecordOfItsOwnAndIsDone()
    {
        var (admin, ws, formA, formB, yId) = await TwoForms("cfa9");
        var initiatorId = await app.CreateUser("cfa9_ini");
        // the designer's «رکورد پرونده» on form B, where the start form A filled in the case record
        var processId = (await admin.PostJson("/api/processes", new { workspaceId = ws, key = "cfa9proc", name = "نظر بر درخواست" }))["id"]!.GetValue<Guid>();
        await admin.PutJson($"/api/processes/{processId}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key = "cfa9-a" } })}}
                {{B.User("c", new { assignment = B.ToUser(yId), form = new { key = "cfa9-b", mode = "case" } }, "نظر")}}
                {{B.End()}}{{B.Flows("start", "c", "end")}}
                """),
        });
        await admin.PostJson($"/api/processes/{processId}/publish", new { note = "نسخهٔ نخست" });
        await FormsKit.Grant(admin, await ProcessSecurable(processId), initiatorId, BuiltinLevels.Submit.Id);
        var initiator = await app.Login("cfa9_ini");
        var secret = await FormsKit.Upload(initiator, "محرمانه.txt", Encoding.UTF8.GetBytes("متن محرمانه"), "text/plain");
        var caseId = (await initiator.PostJson($"/api/processes/{processId}/start", new
        {
            data = new JsonObject { ["title"] = "درخواست", ["secret"] = new JsonObject { ["id"] = secret.ToString(), ["name"] = "محرمانه.txt" } },
        }))["instanceId"]!.GetValue<Guid>();
        var c = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @caseId and node_id = 'c'", new { caseId });
        await StepOfAnotherForm(caseId, await app.Login("cfa9_y"), c, formA, formB, secret);
        Assert.Equal("completed", await app.Database.Db.Scalar<string>("select status from bpm.instances where id = @caseId", new { caseId }));
    }
}
