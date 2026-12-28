using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Forms.Services;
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

    /// <summary>A case whose number a record of its form has moves past the highest number of the form in that pattern —
    /// read under the form's lock, at every such start of a form two processes share: it is read from the index of the
    /// numbers' heads and sequences (one entry), not from every record of the form; a head that ends in a digit, which the
    /// index does not hold as a head, from the records, with the same answer.</summary>
    [DbFact]
    public async Task TheHighestNumberOfAPatternIsReadFromAnIndexNotFromEveryRecordOfTheForm()
    {
        var s = await Make("cnix", null);
        var head = $"{Year}-";
        // a busy form's records: in the pattern, in another one (a process numbered «CL-…»), in none
        await app.Database.Db.Exec("""
            insert into forms.records (id, form_id, form_version, number, data)
            select gen_random_uuid(), @form, 1, case g % 3 when 0 then @head || lpad(g::text, 6, '0') when 1 then 'CL-' || @head || lpad(g::text, 6, '0')
                                                         else 'R2' || lpad(g::text, 5, '0') end, '{}'::jsonb
            from generate_series(1, 30000) g;
            analyze forms.records;
            """, new { form = s.Form, head });
        object Args(string h) => new { form = s.Form, head = h, length = h.Length, from = h.Length + 1 };
        Assert.Equal(30000, await app.Database.Db.Scalar<long>(RecordStore.HighestSql(head), Args(head)));
        Assert.Equal(29998, await app.Database.Db.Scalar<long>(RecordStore.HighestSql("CL-" + head), Args("CL-" + head)));
        var plan = await app.Database.Db.Scalar<string>("explain (format json) " + RecordStore.HighestSql(head), Args(head));
        Assert.Contains("records_number_seq_idx", plan);
        Assert.DoesNotContain("Seq Scan", plan);
        Assert.Equal(29999, await app.Database.Db.Scalar<long>(RecordStore.HighestSql("R2"), Args("R2")));
        Assert.Equal(0, await app.Database.Db.Scalar<long?>(RecordStore.HighestSql("NONE-"), Args("NONE-")) ?? 0);
    }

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

    /// <summary>A form used on its own long before a process starts with it, numbered in the form's pattern: the first case
    /// does not walk the form's numbers one by one (nor give up and keep a number another record has) — it moves past the
    /// highest the form has and its record takes the same number.</summary>
    [DbFact]
    public async Task AFormWithManyRecordsBeforeItsFirstCaseGivesTheCaseANumberNoRecordHas()
    {
        var s = await Make("cn6", numbering: null);
        for (var i = 1; i <= 25; i++) Assert.Equal($"{Year}-{i:D5}", (await Direct(s, $"درخواست مستقیم {i}")).Number);
        var a = await Start(s, "پروندهٔ نخست");
        Assert.Equal($"{Year}-00026", a.Number);
        var record = await RecordOf(a.Id);
        Assert.Equal((a.Number, a.Number), (record.Number, record.Tracking));
        var b = await Start(s, "پروندهٔ دوم");
        Assert.Equal($"{Year}-00027", b.Number);
        Assert.Equal(b.Number, (await RecordOf(b.Id)).Number);
        // the form's own numbering goes on after them, and no number names two records
        Assert.Equal($"{Year}-00028", (await Direct(s, "پس از پرونده‌ها")).Number);
        var numbers = (await app.Database.Db.Query<string>("select number from forms.records where form_id = @form", new { form = s.Form })).ToList();
        Assert.Equal(28, numbers.Distinct().Count());
        // the search of the case's number finds its own record, not another
        var found = (await s.Admin.GetJson($"/api/search?q={Uri.EscapeDataString(a.Number)}"))["groups"]!.AsArray()
            .Single(g => g!["kind"]!.GetValue<string>() == "records")!["items"]!.AsArray();
        Assert.Equal(record.Id, Assert.Single(found)!["id"]!.GetValue<Guid>());
    }

    /// <summary>Two processes start with one form, both numbered in its pattern, one far ahead of the other: each case of
    /// either takes a number no record of the form has, and its record the same.</summary>
    [DbFact]
    public async Task TwoProcessesOnOneFormOneFarAheadNeverGiveACaseAnotherRecordsNumber()
    {
        var s = await Make("cn7", numbering: null);
        var adminId = await app.Database.Db.Scalar<Guid>("select id from iam.users where username = 'cn7_admin'");
        var ws = await app.Database.Db.Scalar<Guid>("select workspace_id from forms.forms where id = @form", new { form = s.Form });
        var other = (await s.Admin.PostJson("/api/processes", new { workspaceId = ws, key = "cn7other", name = "درخواست دیگر" }))["id"]!.GetValue<Guid>();
        await s.Admin.PutJson($"/api/processes/{other}/draft", new
        {
            xml = B.Doc($$"""
                {{B.Start("start", new { form = new { key = "cn7-request" } })}}
                {{B.User("review", new { assignment = B.ToUser(adminId) }, "بررسی")}}
                {{B.End()}}{{B.Flows("start", "review", "end")}}
                """),
        });
        await s.Admin.PostJson($"/api/processes/{other}/publish", new { note = "نسخهٔ نخست" });
        var second = s with { Process = other };

        var ahead = new List<(Guid Id, string Number)>();
        for (var i = 1; i <= 22; i++) ahead.Add(await Start(s, $"پروندهٔ پیشرو {i}"));
        Assert.Equal($"{Year}-00022", ahead[^1].Number);
        var behind = await Start(second, "نخستین پروندهٔ فرایند دیگر");
        Assert.Equal($"{Year}-00023", behind.Number);
        Assert.Equal(behind.Number, (await RecordOf(behind.Id)).Number);
        var next = await Start(s, "پروندهٔ پیشرو پس از آن");
        Assert.Equal($"{Year}-00024", next.Number);
        Assert.Equal(next.Number, (await RecordOf(next.Id)).Number);

        var cases = (await app.Database.Db.Query<(string Case, string Record)>("""
            select i.number, r.number from bpm.instances i join forms.records r on r.id = i.record_id where r.form_id = @form
            """, new { form = s.Form })).ToList();
        Assert.Equal(24, cases.Count);
        Assert.All(cases, c => Assert.Equal(c.Case, c.Record));
        Assert.Equal(24, cases.Select(c => c.Case).Distinct().Count());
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
