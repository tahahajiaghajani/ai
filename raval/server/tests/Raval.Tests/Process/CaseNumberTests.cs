using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// A case's record carries its case's number: the record its start form makes (or the first save of its case form at a
/// step) takes the case's number, so that people see one number for the case and its record wherever the record is
/// listed, shown, searched or printed. The form's own numbering stays the form's — records saved outside a process keep
/// its sequence, a draft takes a number when it is submitted — and no two records of a form ever share a number: a case
/// whose number a record of its form already has moves on to its next, and the form's own numbering goes on past the
/// numbers its cases took.
/// </summary>
public class CaseNumberTests(TestApp app) : IClassFixture<TestApp>
{
    private static int Year => Jalali.Parts(DateTime.UtcNow).Year;

    private const string Schema = """
        {"components":[
          {"type":"text","key":"title","label":"عنوان","required":true},
          {"type":"autonumber","key":"trackingNo","label":"شمارهٔ پیگیری"}
        ],
        "settings":{"titleTemplate":"{{title}} ({{$number}})","allowDraft":true}}
        """;

    private sealed record Setup(HttpClient Admin, Guid Form, Guid Process);

    /// <summary>A form and a process whose case form it is (its start form, or with <paramref name="atAStep"/> the form of
    /// its first step), numbered with <paramref name="numbering"/> (none: the default, the form's own pattern).</summary>
    private async Task<Setup> Make(string tag, object? numbering, bool atAStep = false, string schema = Schema)
    {
        await app.CreateUser(tag + "_admin", admin: true);
        var admin = await app.Login(tag + "_admin");
        var adminId = await app.Database.Db.Scalar<Guid>("select id from iam.users where username = @u", new { u = tag + "_admin" });
        var ws = await FormsKit.Workspace(admin, tag);
        var form = await FormsKit.Form(admin, ws, tag + "-request", schema);
        var process = (await admin.PostJson("/api/processes", new { workspaceId = ws, key = tag + "proc", name = "درخواست " + tag }))["id"]!.GetValue<Guid>();
        var formRef = new { key = tag + "-request" };
        var body = atAStep
            ? $$"""
                {{B.Start()}}
                {{B.User("fill", new { assignment = B.ToUser(adminId), form = formRef }, "ثبت درخواست")}}
                {{B.User("review", new { assignment = B.ToUser(adminId) }, "بررسی")}}
                {{B.End()}}{{B.Flows("start", "fill", "review", "end")}}
                """
            : $$"""
                {{B.Start("start", new { form = formRef })}}
                {{B.User("review", new { assignment = B.ToUser(adminId) }, "بررسی")}}
                {{B.End()}}{{B.Flows("start", "review", "end")}}
                """;
        await admin.PutJson($"/api/processes/{process}/draft", new { xml = B.Doc(body, numbering is null ? null : new { numbering }) });
        await admin.PostJson($"/api/processes/{process}/publish", new { note = "نسخهٔ نخست" });
        return new Setup(admin, form, process);
    }

    private static async Task<(Guid Id, string Number)> Start(Setup s, string title)
    {
        var started = await s.Admin.PostJson($"/api/processes/{s.Process}/start", new { data = new { title } });
        return (started["instanceId"]!.GetValue<Guid>(), started["number"]!.GetValue<string>());
    }

    /// <summary>A record saved in the form itself, outside any process.</summary>
    private static async Task<(Guid Id, string? Number)> Direct(Setup s, string title, string? status = null)
    {
        var saved = await s.Admin.PostJson($"/api/forms/{s.Form}/records", new { data = new { title }, status });
        return (saved["id"]!.GetValue<Guid>(), saved["number"]?.GetValue<string>());
    }

    private Task<(Guid Id, string? Number, string? Tracking, string? Title)> RecordOf(Guid caseId) =>
        app.Database.Db.One<(Guid, string?, string?, string?)>("""
            select r.id, r.number, r.data->>'trackingNo', r.title from bpm.instances i join forms.records r on r.id = i.record_id where i.id = @caseId
            """, new { caseId })!;

    [DbFact]
    public async Task ACasesRecordTakesItsCasesNumberAndTheFormKeepsItsOwnSequence()
    {
        var s = await Make("cn1", new { prefix = "CN", digits = 4 });
        var first = await Direct(s, "پیش از پرونده‌ها");
        Assert.Equal($"{Year}-00001", first.Number);

        var a = await Start(s, "پروندهٔ نخست");
        var b = await Start(s, "پروندهٔ دوم");
        Assert.Equal(($"CN-{Year}-0001", $"CN-{Year}-0002"), (a.Number, b.Number));
        // the record of each case: its number, its autonumber field and its title are the case's
        var record = await RecordOf(b.Id);
        Assert.Equal((b.Number, b.Number, $"پروندهٔ دوم ({b.Number})"), (record.Number, record.Tracking, record.Title));
        Assert.Equal(a.Number, (await RecordOf(a.Id)).Number);

        // the form's own numbering goes on where it was: the cases took none of its numbers
        Assert.Equal($"{Year}-00002", (await Direct(s, "پس از پرونده‌ها")).Number);
        var draft = await Direct(s, "پیش‌نویس", "draft");
        Assert.Null(draft.Number);
        var submitted = await s.Admin.PutJson($"/api/forms/{s.Form}/records/{draft.Id}", new { data = new { title = "پیش‌نویس" }, status = "submitted" });
        Assert.Equal($"{Year}-00003", submitted["number"]!.GetValue<string>());

        // the number people see: the records list, the record page and the header search name the case's record by the case's number
        var listed = (await s.Admin.PostJson($"/api/forms/{s.Form}/records/query", new { }))["items"]!.AsArray();
        Assert.Contains(listed, r => r!["id"]!.GetValue<Guid>() == record.Id && r["number"]!.GetValue<string>() == b.Number);
        Assert.Equal(b.Number, (await s.Admin.GetJson($"/api/forms/{s.Form}/records/{record.Id}"))["record"]!["number"]!.GetValue<string>());
        var found = (await s.Admin.GetJson($"/api/search?q={Uri.EscapeDataString(b.Number)}"))["groups"]!.AsArray()
            .Single(g => g!["kind"]!.GetValue<string>() == "records")!["items"]!.AsArray();
        Assert.Equal(b.Number, Assert.Single(found)!["number"]!.GetValue<string>());
    }

    /// <summary>A process numbered in the form's own pattern (no prefix, five digits: «1405-00001» for both): a case whose
    /// number a record of the form already has moves on to its next, and the form's own numbering goes on past the numbers
    /// its cases took — each case and its record still share one number, and no two records of the form share any.</summary>
    [DbFact]
    public async Task NoTwoRecordsOfAFormShareANumberWhenItsCasesAreNumberedInItsPattern()
    {
        var s = await Make("cn2", numbering: null);
        Assert.Equal($"{Year}-00001", (await Direct(s, "نخست، بیرون از فرایند")).Number);
        var a = await Start(s, "پروندهٔ نخست");
        Assert.Equal($"{Year}-00002", a.Number);
        Assert.Equal(a.Number, (await RecordOf(a.Id)).Number);
        Assert.Equal($"{Year}-00003", (await Direct(s, "دوم، بیرون از فرایند")).Number);
        var b = await Start(s, "پروندهٔ دوم");
        Assert.Equal($"{Year}-00004", b.Number);
        Assert.Equal(b.Number, (await RecordOf(b.Id)).Number);
        var numbers = (await app.Database.Db.Query<string>("select number from forms.records where form_id = @form", new { form = s.Form })).ToList();
        Assert.Equal(4, numbers.Distinct().Count());
    }

    /// <summary>A form that numbers none of its records still names the record of a case by its case's number.</summary>
    [DbFact]
    public async Task AFormThatNumbersNothingStillNamesACasesRecordByItsCase()
    {
        var s = await Make("cn5", new { prefix = "NN", digits = 3 }, schema: Schema.Replace("\"allowDraft\":true", "\"allowDraft\":true,\"numbering\":{\"enabled\":false}"));
        var a = await Start(s, "پرونده");
        Assert.Equal($"NN-{Year}-001", a.Number);
        Assert.Equal(a.Number, (await RecordOf(a.Id)).Number);
        Assert.Null((await Direct(s, "بیرون از فرایند")).Number);
    }

    /// <summary>Cases started and records saved in the form at the same moment, the cases numbered in the form's pattern: each
    /// save waits for the form's numbers, so none fails on a number another took and none shares one.</summary>
    [DbFact]
    public async Task CasesAndRecordsSavedAtOnceNeverShareANumber()
    {
        var s = await Make("cn4", numbering: null);
        var starts = Enumerable.Range(1, 6).Select(i => Start(s, $"پروندهٔ {i}")).ToList();
        var directs = Enumerable.Range(1, 6).Select(i => Direct(s, $"رکورد {i}")).ToList();
        await Task.WhenAll(starts.Cast<Task>().Concat(directs));
        foreach (var (id, number) in starts.Select(t => t.Result)) Assert.Equal(number, (await RecordOf(id)).Number);
        var numbers = (await app.Database.Db.Query<string>("select number from forms.records where form_id = @form", new { form = s.Form })).ToList();
        Assert.Equal(12, numbers.Count);
        Assert.Equal(12, numbers.Distinct().Count());
    }

    /// <summary>The case's record made at its first step, not at its start: it takes the case's number too — unless the
    /// form has a record with it already, and then the form's own (a case already started keeps its number).</summary>
    [DbFact]
    public async Task ACasesRecordMadeAtAStepTakesTheCasesNumber()
    {
        var s = await Make("cn3", new { prefix = "ST", digits = 3 }, atAStep: true);
        async Task<(Guid Case, string Number, string? Record)> Filled(string title)
        {
            var (id, number) = await Start(s, title);
            var fill = await app.Database.Db.Scalar<Guid>("select id from bpm.tasks where instance_id = @id and node_id = 'fill'", new { id });
            await s.Admin.PostJson($"/api/tasks/{fill}/complete", new { data = new { title } });
            return (id, number, (await RecordOf(id)).Number);
        }
        var a = await Filled("در مرحلهٔ نخست");
        Assert.Equal($"ST-{Year}-001", a.Number);
        Assert.Equal(a.Number, a.Record);

        // a record of the form with the next case's number (a statement run by hand, an import of another installation's records)
        await app.Database.Db.Exec("update forms.records set number = @n where id = (select record_id from bpm.instances where id = @id)",
            new { n = $"ST-{Year}-002", id = a.Case });
        var b = await Filled("شماره‌اش گرفته شده");
        Assert.Equal($"ST-{Year}-002", b.Number);
        Assert.Equal($"{Year}-00001", b.Record);
    }
}
