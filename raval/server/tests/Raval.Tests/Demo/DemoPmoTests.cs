using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Modules.Demo;
using Raval.Tests.Forms;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;
using static Raval.Tests.Demo.DemoScenario;
using Change = Raval.Modules.Demo.DemoPmo.Change;
using Charter = Raval.Modules.Demo.DemoPmo.Charter;
using Invoice = Raval.Modules.Demo.DemoPmo.Invoice;
using Risk = Raval.Modules.Demo.DemoPmo.Risk;

namespace Raval.Tests.Demo;

/// <summary>
/// The workspace «مدیریت پروژه» (docs/spec/DEMO.md §4.5, §4.7) on a seeded TestApp: every PMO process along its presentation
/// path as the people themselves, over HTTP — each step in exactly the expected person's kartable — with its rework or
/// reject path; the risk committee from a score of 12, the IT deputy for an invoice over two billion rials with its tax,
/// the change control board's three outcomes, the CEO for a charter over ten billion rials and the project it adds; the
/// projects' status workflow; the contractor's Sheba read whole by the finance team and masked to others; who may start
/// what; and the seeding (lint-clean, its sample cases where the presentation expects them).
/// </summary>
public sealed class DemoPmoTests(DemoFixture demo, ITestOutputHelper output) : IClassFixture<DemoFixture>
{
    private DemoScenario S => demo.Scenario;
    private Raval.Core.Data.Db Db => demo.App.Database.Db;

    /// <summary>What a person outside a securable gets: refused, or not even shown it.</summary>
    private static readonly HttpStatusCode[] Refused = [HttpStatusCode.Forbidden, HttpStatusCode.NotFound];

    private Task<Guid> FormId(string key) => Db.Scalar<Guid>("select id from forms.forms where key = @key and deleted_at is null", new { key });

    // ============================================================================================ the seeding
    [DbFact]
    public async Task EveryPmoFormAndProcessIsPublishedAndLintClean()
    {
        output.WriteLine($"seeded in {demo.SeedTime.TotalSeconds:0.0} s: {demo.Result}");
        Assert.Equal((DemoPmo.WorkspaceName, "indigo"), await Db.One<(string, string?)>(
            "select name, color from core.workspaces where key = @key", new { key = DemoPmo.WorkspaceKey }));
        var admin = await S.As(DemoSeeder.AdminUsername);
        foreach (var (key, kind) in new[]
                 {
                     (DemoPmo.ProjectsKey, "list"), (DemoPmo.ContractorsKey, "list"), (DemoPmo.RiskKey, "form"), (DemoPmo.InvoiceKey, "form"),
                     (DemoPmo.ChangeKey, "form"), (DemoPmo.CharterKey, "form"),
                 })
        {
            var f = await Db.One<(Guid Id, string Status, string Kind, string Schema)>("""
                select f.id, f.status, f.kind, v.schema::text from forms.forms f join forms.form_versions v on v.form_id = f.id and v.version = f.current_version
                join core.workspaces w on w.id = f.workspace_id where f.key = @key and w.key = @ws and f.deleted_at is null
                """, new { key, ws = DemoPmo.WorkspaceKey });
            Assert.Equal(("published", kind), (f.Status, f.Kind));
            var lint = await admin.PostJson("/api/forms/lint", new { schema = JsonNode.Parse(f.Schema), formId = f.Id });
            Assert.True(lint["issues"]!.AsArray().Count == 0, $"form «{key}»: {lint["issues"]!.ToJsonString()}");
            // the risk register holds what the spec lists for each of its five steps; the others keep to 8–16 fields
            var fields = JsonNode.Parse(f.Schema)!["components"]!.AsArray().Count;
            Assert.True(key == DemoPmo.RiskKey ? fields >= 17 : fields is >= 8 and <= 16, $"form «{key}» has {fields} fields");
        }
        foreach (var key in new[] { DemoPmo.RiskKey, DemoPmo.InvoiceKey, DemoPmo.ChangeKey, DemoPmo.CharterKey })
        {
            var p = await Db.One<(Guid Id, string Status, string Xml)>("""
                select p.id, p.status, v.bpmn_xml from bpm.processes p join bpm.process_versions v on v.process_id = p.id and v.version = p.current_version
                where p.key = @key and p.deleted_at is null
                """, new { key });
            Assert.Equal("published", p.Status);
            var lint = await admin.PostJson($"/api/processes/{p.Id}/lint", new { xml = p.Xml });
            var issues = lint["issues"]!.AsArray().Where(i => i!["severity"]!.GetValue<string>() is "error" or "warning").ToList();
            Assert.True(issues.Count == 0, $"process «{key}»: {string.Join(" | ", issues.Select(i => i!.ToJsonString()))}");
        }
    }

    [DbFact]
    public async Task TheListsHoldTheSeededProjectsAndContractors()
    {
        foreach (var p in DemoPmo.Projects.Seeded)
        {
            var row = await Project(p.Code) ?? throw new Xunit.Sdk.XunitException($"no project {p.Code}");
            Assert.Equal(p.Status, row.Data["status"]!.GetValue<string>());
            Assert.Equal(p.Name, row.Data["name"]!.GetValue<string>());
            Assert.Equal((await S.UserId(p.Manager)).ToString(), row.Data["projectManager"]!["id"]!.GetValue<string>());
            Assert.Equal((await S.UserId(p.Sponsor)).ToString(), row.Data["sponsor"]!["id"]!.GetValue<string>());
            Assert.Equal(p.Budget, row.Data["budget"]!.GetValue<double>());
            Assert.Equal(p.Progress, row.Data["progress"]!.GetValue<double>());
            Assert.Equal(p.EndIn - p.StartIn, row.Data["durationDays"]!.GetValue<double>());
            Assert.Null(row.Case);
        }
        Assert.Equal(DemoPmo.Projects.ByCode("PRJ-103").HoldReason, (await Project("PRJ-103"))!.Value.Data["holdReason"]!.GetValue<string>());
        // the held project was held by its own manager, the closed one closed by the PMO manager (the list's workflow)
        Assert.Equal("pm.hosseini", await Mover("PRJ-103", DemoPmo.Projects.OnHold));
        Assert.Equal("pmo.head", await Mover("PRJ-105", DemoPmo.Projects.Closed));
        // the charters' projects: proposed, linked to their case, with the manager the PMO named
        foreach (var (code, manager) in new[] { ("PRJ-106", "pm.mohammadi"), ("PRJ-107", "pm.hosseini") })
        {
            var row = await Project(code) ?? throw new Xunit.Sdk.XunitException($"no project {code}");
            Assert.Equal(DemoPmo.Projects.Proposed, row.Data["status"]!.GetValue<string>());
            Assert.Equal(0, row.Data["progress"]!.GetValue<double>());
            Assert.Equal((await S.UserId(manager)).ToString(), row.Data["projectManager"]!["id"]!.GetValue<string>());
            Assert.Equal(DemoPmo.CharterKey, await Db.Scalar<string>(
                "select p.key from bpm.instances i join bpm.processes p on p.id = i.process_id where i.id = @id", new { id = row.Case }));
        }
        Assert.Equal(16_000_000_000, (await Project("PRJ-107"))!.Value.Data["budget"]!.GetValue<double>());
        // the contractors, their Shebas whole for the PMO team
        var contractors = await (await S.As("pmo.head")).GetJson($"/api/forms/{await FormId(DemoPmo.ContractorsKey)}/records?pageSize=50");
        var items = contractors["items"]!.AsArray().Select(i => i!["data"]!).ToList();
        Assert.Equal(DemoPmo.Contractors.Seeded.Count, items.Count);
        foreach (var c in DemoPmo.Contractors.Seeded)
        {
            var d = items.Single(i => i["nationalId"]!.GetValue<string>() == c.NationalId);
            Assert.Equal((c.Name, c.Sheba, c.ContractNumber), (d["name"]!.GetValue<string>(), d["sheba"]!.GetValue<string>(), d["contractNumber"]!.GetValue<string>()));
        }
    }

    [DbFact]
    public async Task TheSampleCasesEndOrWaitAsThePresentationShows()
    {
        async Task<List<(string Initiator, string Status, string? End)>> First(string key, int n) =>
            [.. await Db.Query<(string, string, string?)>("""
                select u.username::text, i.status, i.end_reason from bpm.instances i join bpm.processes p on p.id = i.process_id
                join iam.users u on u.id = i.initiator_id where p.key = @key order by i.started_at, i.id limit @n
                """, new { key, n })];
        Assert.Equal([("dev.ghasemi", "completed", Risk.Closed), ("infra.head", "completed", Risk.Closed), ("infra.head", "completed", Risk.Closed),
                      ("dev.ghasemi", "completed", Risk.Closed), ("dev.head", "active", null)],
            await First(DemoPmo.RiskKey, 5));
        Assert.Equal(
            [("pm.hosseini", "completed", Invoice.Paid), ("pm.mohammadi", "completed", Invoice.Paid), ("pm.hosseini", "completed", DemoPmo.Rejected),
             ("pm.mohammadi", "active", null)],
            await First(DemoPmo.InvoiceKey, 4));
        Assert.Equal([("dev.ghasemi", "completed", Change.Applied), ("infra.head", "completed", Change.Applied), ("dev.ghasemi", "completed", Change.Deferred)],
            await First(DemoPmo.ChangeKey, 3));
        Assert.Equal([("dev.head", "completed", Charter.Started), ("infra.head", "completed", Charter.Started)], await First(DemoPmo.CharterKey, 2));

        // the risk scoring 16 waits in the risk committee's queue, the last invoice in the treasurer's kartable
        var risk = await FirstActive(DemoPmo.RiskKey, "dev.head");
        await S.ExpectQueue(risk, Risk.Committee, "it.deputy", "pmo.head", "fin.deputy", "legal.head");
        Assert.Equal((16.0, "بحرانی"), Score(await S.Variables(risk)));
        // the sample risks span the four levels, so «ریسک‌ها بر اساس دسته و سطح» draws each in its colour
        var levels = await Db.Query<string>("""
            select distinct r.data->>'level' from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.deleted_at is null and r.status <> 'draft'
            """, new { key = DemoPmo.RiskKey });
        Assert.Equal(new[] { "بحرانی", "بالا", "متوسط", "کم" }.Order(StringComparer.Ordinal), levels.Order(StringComparer.Ordinal));
        var invoice = await FirstActive(DemoPmo.InvoiceKey, "pm.mohammadi");
        await S.ExpectTask(invoice, Invoice.Payment, "fin.treasury");
        // the invoice corrected once: its amount, tax and total as the PMO accepted them
        var corrected = await Db.Scalar<string>("""
            select i.variables::text from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @key
            order by i.started_at, i.id limit 1
            """, new { key = DemoPmo.InvoiceKey }) ?? throw new Xunit.Sdk.XunitException("no invoice");
        var vars = JsonNode.Parse(corrected)!;
        Assert.Equal((1_100_000_000.0, 110_000_000.0, 1_210_000_000.0),
            (vars["amount"]!.GetValue<double>(), vars["vat"]!.GetValue<double>(), vars["total"]!.GetValue<double>()));
        // of the two sample charters, the CEO approved the one over ten billion rials, and only that one
        Assert.Equal([("infra.head", "ceo")], await Db.Query<(string, string)>("""
            with seeded as (
                select i.id, i.initiator_id from bpm.instances i join bpm.processes p on p.id = i.process_id
                where p.key = @key order by i.started_at, i.id limit 2)
            select u.username::text, b.username::text from seeded s join iam.users u on u.id = s.initiator_id
            join bpm.tasks t on t.instance_id = s.id and t.name = @step join iam.users b on b.id = t.completed_by
            """, new { key = DemoPmo.CharterKey, step = Charter.CeoApproval }));
        // the two closed sample risks carry their evidence
        Assert.Equal(2, await Db.Scalar<long>("""
            with seeded as (
                select i.status, i.variables from bpm.instances i join bpm.processes p on p.id = i.process_id
                where p.key = @key order by i.started_at, i.id limit 2)
            select count(*) from seeded where status = 'completed' and variables->'evidence'->>'id' is not null
            """, new { key = DemoPmo.RiskKey }));
    }

    // ============================================================================================ risk
    [DbFact]
    public async Task TheRiskScoreAndLevelAndTheInvoicesTaxAreCalculated()
    {
        var admin = await S.As(DemoSeeder.AdminUsername);
        var risk = await FormId(DemoPmo.RiskKey);
        foreach (var (probability, impact, score, level) in new[]
                 {
                     (1, 3, 3, "کم"), (2, 2, 4, "متوسط"), (1, 5, 5, "متوسط"), (2, 4, 8, "بالا"), (3, 4, 12, "بالا"), (3, 5, 15, "بحرانی"), (5, 5, 25, "بحرانی"),
                 })
        {
            var r = await admin.PostJson($"/api/forms/{risk}/validate", new { data = new { probability, impact }, status = "draft" });
            Assert.Equal((score, level), ((int)r["data"]!["score"]!.GetValue<double>(), r["data"]!["level"]!.GetValue<string>()));
        }
        Assert.Equal("ارزیابی‌نشده", (await admin.PostJson($"/api/forms/{risk}/validate", new { data = new { }, status = "draft" }))["data"]!["level"]!.GetValue<string>());
        // probability and impact are 1 to 5
        var invalid = await admin.PostJson($"/api/forms/{risk}/validate", new { data = new { probability = 6, impact = 0 } });
        Assert.False(invalid["valid"]!.GetValue<bool>());
        Assert.NotNull(invalid["errors"]!["probability"]);
        Assert.NotNull(invalid["errors"]!["impact"]);
        // an invoice: 10% VAT (rounded to the rial) and its total
        var tax = await admin.PostJson($"/api/forms/{await FormId(DemoPmo.InvoiceKey)}/validate", new { data = new { amount = 1_234_567 }, status = "draft" });
        Assert.Equal((123_457.0, 1_358_024.0), (tax["data"]!["vat"]!.GetValue<double>(), tax["data"]!["total"]!.GetValue<double>()));
    }

    [DbFact]
    public async Task ARiskBelowTwelveSkipsTheCommitteeAndItsClosingCanSendItBackToTheOwner()
    {
        var c = await S.Start("dev.ghasemi", DemoPmo.RiskKey, new
        {
            project = "PRJ-101", title = "کندی پاسخ سرویس استعلام شبا", category = "vendor",
            description = "سرویس استعلام شبای شرکت پرداخت در ساعات اوج تا ده ثانیه پاسخ نمی‌دهد.",
            causes = "ظرفیت ناکافی سرویس‌دهندهٔ بیرونی", consequences = "شکست انتقال وجه شرکای بانکداری باز",
            // the reporter does not assess: a score sent at the start is not taken
            probability = 5, impact = 5,
        });
        Assert.StartsWith("RK-", c.Number);
        // the risk register lists the case's record under the case's number, as every seeded risk (docs/DEMO_FA.md)
        var db = S.App.Database.Db;
        Assert.Equal(c.Number, await db.Scalar<string>("select r.number from bpm.instances i join forms.records r on r.id = i.record_id where i.id = @id", new { id = c.Id }));
        var (risks, apart) = await db.One<(long, long)>("""
            select count(*), count(*) filter (where r.number is distinct from i.number)
            from bpm.instances i join bpm.processes p on p.id = i.process_id join forms.records r on r.id = i.record_id
            where p.key = @key
            """, new { key = DemoPmo.RiskKey });
        Assert.True(risks > 1, $"{risks} risk cases with a record");
        Assert.Equal(0L, apart);
        Assert.Equal("ریسک: کندی پاسخ سرویس استعلام شبا", (await S.CasePage(c))["instance"]!["title"]!.GetValue<string>());
        // the project's manager comes with the project and assesses it
        var vars = await S.Variables(c);
        Assert.Equal((await S.UserId("pm.hosseini")).ToString(), vars["projectManager"]!["id"]!.GetValue<string>());
        Assert.Equal("پیاده‌سازی بانکداری باز", vars["project"]!["label"]!.GetValue<string>());
        Assert.Equal((0.0, "ارزیابی‌نشده"), Score(vars));
        var assess = await S.ExpectTask(c, Risk.Assessment, "pm.hosseini");
        var form = (await S.TaskPage("pm.hosseini", assess))["form"]!;
        Assert.All(Risk.AssessmentFields, f => Assert.Equal("required", form["fieldStates"]![f]!.GetValue<string>()));
        Assert.All(Risk.CommitteeFields.Concat(Risk.ExecutionFields).Concat(Risk.ClosingFields),
            f => Assert.Equal("hidden", form["fieldStates"]![f]!.GetValue<string>()));
        Names(await Refusal(await S.TryComplete("pm.hosseini", assess, data: new { probability = 2, impact = 5 })), "riskOwner", "strategy", "responseActions", "deadline");
        await S.Complete("pm.hosseini", assess, data: new
        {
            probability = 2, impact = 5, riskOwner = await S.UserValue("dev.head"), strategy = "transfer",
            responseActions = "قرارداد سطح خدمت با جریمه و سرویس‌دهندهٔ دوم برای استعلام", deadline = Day(10),
        });
        // 2 × 5 = 10: no committee; the owner acts
        Assert.Equal((10.0, "بالا"), Score(await S.Variables(c)));
        await S.ExpectNoTask(c, Risk.Committee);
        await S.Step(c, Risk.Actions, "dev.head", data: new { actionsTaken = "پیش‌نویس الحاقیهٔ سطح خدمت برای شرکت پرداخت فرستاده شد." });
        // whoever assessed it reviews it: a return to the owner needs its reason
        var close = await S.ExpectTask(c, Risk.Close, "pm.hosseini");
        Names(await Refusal(await S.TryComplete("pm.hosseini", close, "reject", new { monitoringNotes = "الحاقیه هنوز امضا نشده است." })), "comment");
        await S.Complete("pm.hosseini", close, "reject", new { monitoringNotes = "الحاقیه هنوز امضا نشده است." }, "تا امضای الحاقیه و راه‌اندازی سرویس دوم ادامه دهید.");
        await S.Step(c, Risk.Actions, "dev.head", data: new { actionsTaken = "الحاقیه امضا شد و سرویس استعلام دوم راه‌اندازی شد." });
        await S.Step(c, Risk.Close, "pm.hosseini", "approve", new { monitoringNotes = "زمان پاسخ استعلام یک هفته زیر یک ثانیه ماند.", closedOn = Day(0) });
        await S.ExpectEnd(c, Risk.Closed);
        // everyone who took part hears it is closed
        foreach (var person in new[] { "dev.ghasemi", "pm.hosseini", "dev.head" })
            await S.ExpectNotified(person, c, "بسته شد");
    }

    [DbFact]
    public async Task ARiskScoringTwelveOrMoreGoesToTheRiskCommittee()
    {
        var c = await S.Start("infra.head", DemoPmo.RiskKey, new
        {
            project = "PRJ-103", title = "نبود نسخهٔ پشتیبان آزموده از سامانهٔ کارت", category = "security",
            description = "نسخه‌های پشتیبان سامانهٔ کارت هرگز در مرکز دادهٔ تازه بازگردانی آزمایشی نشده‌اند.",
            causes = "نبود برنامهٔ آزمون بازیابی", consequences = "از دست رفتن داده‌های کارت در حادثهٔ مهاجرت",
        });
        await S.Step(c, Risk.Assessment, "pm.hosseini", data: new
        {
            probability = 3, impact = 4, riskOwner = await S.UserValue("infra.head"), strategy = "mitigate",
            responseActions = "آزمون بازگردانی کامل پیش از جابه‌جایی و نگهداری نسخهٔ دوم بیرون از سایت", deadline = Day(15),
        });
        // 3 × 4 = 12: the risk committee's members share it as a queue
        var committee = await S.ExpectQueue(c, Risk.Committee, "it.deputy", "pmo.head", "fin.deputy", "legal.head");
        var form = (await S.TaskPage("legal.head", committee))["form"]!;
        Assert.Equal(("required", "editable", "required"), (form["fieldStates"]!["committeeDecision"]!.GetValue<string>(),
            form["fieldStates"]!["committeeBudget"]!.GetValue<string>(), form["fieldStates"]!["committeeNote"]!.GetValue<string>()));
        Assert.Equal(12, form["data"]!["score"]!.GetValue<double>());
        Names(await Refusal(await S.TryComplete("legal.head", committee, data: new { committeeBudget = 500_000_000 })), "committeeDecision", "committeeNote");
        await S.Complete("legal.head", committee, data: new
        {
            committeeDecision = "revised", committeeBudget = 700_000_000, committeeNote = "آزمون بازگردانی هر فصل تکرار و نتیجه به کمیته گزارش شود.",
        });
        await S.ExpectNoTask(c, Risk.Committee);
        // the owner acts, with the evidence
        var report = await FormsKit.Upload(await S.As("infra.head"), "گزارش-بازگردانی.pdf",
            DemoFiles.Pdf("گزارش آزمون بازگردانی", "بازگردانی کامل در شش ساعت انجام شد."), DemoFiles.PdfType);
        await S.Step(c, Risk.Actions, "infra.head", data: new
        {
            actionsTaken = "آزمون بازگردانی کامل انجام شد و نسخهٔ دوم به سایت پشتیبان رفت.", evidence = new { id = report.ToString(), name = "گزارش-بازگردانی.pdf" },
        });
        await S.Step(c, Risk.Close, "pm.hosseini", "approve", new { monitoringNotes = "آزمون فصلی در برنامهٔ نگهداری ثبت شد.", closedOn = Day(0) });
        await S.ExpectEnd(c, Risk.Closed);
        var vars = await S.Variables(c);
        Assert.Equal(("revised", 700_000_000.0), (vars["committeeDecision"]!.GetValue<string>(), vars["committeeBudget"]!.GetValue<double>()));
        Assert.Equal(report.ToString(), vars["evidence"]!["id"]!.GetValue<string>());
    }

    [DbFact]
    public async Task OnlyTheItUnitsReportRisksAndChangesAndOnlyRunningProjectsAreOffered()
    {
        var risk = new
        {
            project = "PRJ-101", title = "ریسک آزمایشی", category = "technical", description = "شرح", causes = "علت", consequences = "پیامد",
        };
        var change = new { project = "PRJ-101", title = "تغییر آزمایشی", changeType = "time", description = "شرح", justification = "دلیل", urgency = "normal" };
        // outside the IT units nobody reports a risk or asks for a change — the CEO included
        foreach (var outsider in new[] { "hr.expert", "fin.acc", "legal.head", "sec.archive", "ceo" })
        {
            var startable = await S.Startable(outsider);
            Assert.DoesNotContain(DemoPmo.RiskKey, startable);
            Assert.DoesNotContain(DemoPmo.ChangeKey, startable);
            Assert.Contains(await S.TryStart(outsider, DemoPmo.RiskKey, risk), Refused);
            Assert.Contains(await S.TryStart(outsider, DemoPmo.ChangeKey, change), Refused);
        }
        // every IT unit does, its sub-units included
        foreach (var insider in new[] { "it.deputy", "pmo.head", "pm.mohammadi", "dev.ghasemi", "infra.head" })
        {
            var startable = await S.Startable(insider);
            Assert.Contains(DemoPmo.RiskKey, startable);
            Assert.Contains(DemoPmo.ChangeKey, startable);
        }
        // invoices are the project managers', charters the managers'
        Assert.Contains(DemoPmo.InvoiceKey, await S.Startable("pm.mohammadi"));
        Assert.DoesNotContain(DemoPmo.InvoiceKey, await S.Startable("dev.head"));
        Assert.DoesNotContain(DemoPmo.InvoiceKey, await S.Startable("fin.treasury"));
        Assert.Contains(DemoPmo.CharterKey, await S.Startable("dev.head"));
        Assert.Contains(DemoPmo.CharterKey, await S.Startable("hr.deputy"));
        Assert.DoesNotContain(DemoPmo.CharterKey, await S.Startable("dev.ghasemi"));
        Assert.Contains(await S.TryStart("dev.head", DemoPmo.InvoiceKey, new { invoiceNumber = "X-1" }), Refused);
        Assert.Contains(await S.TryStart("dev.ghasemi", DemoPmo.CharterKey, new { name = "پروژه" }), Refused);
        Assert.Empty((await S.Startable("hr.expert")).Intersect([DemoPmo.RiskKey, DemoPmo.InvoiceKey, DemoPmo.ChangeKey, DemoPmo.CharterKey]));
        // a closed project takes no risk nor change, a proposed one no invoice
        Names(await Refusal(await StartAnswer("dev.ghasemi", DemoPmo.RiskKey, risk with { project = "PRJ-105" })), "project");
        Names(await Refusal(await StartAnswer("dev.ghasemi", DemoPmo.ChangeKey, change with { project = "PRJ-105" })), "project");
        Names(await Refusal(await StartAnswer("pm.mohammadi", DemoPmo.InvoiceKey,
            await InvoiceData("pm.mohammadi", "PRJ-104", "سپهر", "SPH-1404-090", 100_000_000))), "project");
        // a case form's record is made only through its process
        foreach (var (person, key) in new[] { ("dev.ghasemi", DemoPmo.RiskKey), ("dev.ghasemi", DemoPmo.ChangeKey), ("dev.head", DemoPmo.CharterKey) })
        {
            var direct = await (await S.As(person)).PostAsJsonAsync($"/api/forms/{await FormId(key)}/records", new { data = new { title = "مستقیم" } });
            Assert.Equal(HttpStatusCode.Forbidden, direct.StatusCode);
        }
    }

    // ============================================================================================ invoice
    [DbFact]
    public async Task AnInvoiceUpToTwoBillionIsControlledCorrectedBookedAndPaidToTheContractorsSheba()
    {
        var arman = DemoPmo.Contractors.ByName("آرمان");
        var c = await S.Start("pm.hosseini", DemoPmo.InvoiceKey, await InvoiceData("pm.hosseini", "PRJ-101", "آرمان", "ARM-1404-140", 1_500_000_000));
        Assert.StartsWith("INV-", c.Number);
        Assert.Equal("صورتحساب ARM-1404-140 — " + arman.Name, (await S.CasePage(c))["instance"]!["title"]!.GetValue<string>());
        // the tax and the total are calculated, the Sheba comes from the contractor
        var vars = await S.Variables(c);
        Assert.Equal((150_000_000.0, 1_650_000_000.0), (vars["vat"]!.GetValue<double>(), vars["total"]!.GetValue<double>()));
        Assert.Equal(arman.Sheba, vars["sheba"]!.GetValue<string>());
        // the PMO asks for a correction, saying why
        var control = await S.ExpectTask(c, Invoice.PmoControl, "pmo.head");
        Names(await Refusal(await S.TryComplete("pmo.head", control, "revise")), "comment");
        await S.Complete("pmo.head", control, "revise", comment: "پیشرفت تأییدشده ۴۰ درصد است؛ مبلغ را بر همین پایه اصلاح کنید.");
        var fix = await S.ExpectTask(c, Invoice.Fix, "pm.hosseini");
        var fixForm = (await S.TaskPage("pm.hosseini", fix))["form"]!;
        Assert.Equal(("editable", "readonly", "hidden"), (fixForm["fieldStates"]!["amount"]!.GetValue<string>(),
            fixForm["fieldStates"]!["contractor"]!.GetValue<string>(), fixForm["fieldStates"]!["voucherNumber"]!.GetValue<string>()));
        await S.Complete("pm.hosseini", fix, data: new { amount = 1_400_000_000, acceptedProgress = 40 });
        await S.Step(c, Invoice.PmoControl, "pmo.head", "approve");
        // 1.54 billion rials with its tax: no deputy
        await S.ExpectNoTask(c, Invoice.DeputyApproval);
        var booking = await S.ExpectTask(c, Invoice.Accounting, "fin.acc");
        Names(await Refusal(await S.TryComplete("fin.acc", booking, data: new { accountCode = "520301" })), "voucherNumber");
        await S.Complete("fin.acc", booking, data: new { accountCode = "520301", voucherNumber = "1404-2400" });
        // the treasurer pays to the Sheba, which they read whole, not before the invoice's date
        var payment = await S.ExpectTask(c, Invoice.Payment, "fin.treasury");
        var payForm = (await S.TaskPage("fin.treasury", payment))["form"]!;
        Assert.Equal(arman.Sheba, payForm["data"]!["sheba"]!.GetValue<string>());
        Assert.Equal(1_540_000_000, payForm["data"]!["total"]!.GetValue<double>());
        Names(await Refusal(await S.TryComplete("fin.treasury", payment, data: new { paymentDate = Day(-30), trackingNumber = "PAYA-1404-800001" })), "paymentDate");
        await S.Complete("fin.treasury", payment, data: new { paymentDate = Day(0), trackingNumber = "PAYA-1404-800001" });
        await S.ExpectEnd(c, Invoice.Paid);
        await S.ExpectNotified("pm.hosseini", c, "پرداخت شد");
    }

    [DbFact]
    public async Task AnInvoiceOverTwoBillionWithItsTaxAlsoGoesToTheItDeputyWhoReadsTheShebaMasked()
    {
        var ofogh = DemoPmo.Contractors.ByName("افق");
        // 1.9 billion rials before the tax, 2.09 billion with it: over the line
        var c = await S.Start("pm.mohammadi", DemoPmo.InvoiceKey, await InvoiceData("pm.mohammadi", "PRJ-102", "افق", "OFQ-2300", 1_900_000_000));
        // the project office and the finance team read the Sheba whole, the IT deputy its last four digits (docs/DEMO_FA.md)
        string ShebaOn(JsonNode page) => page["form"]!["data"]!["sheba"]!.GetValue<string>();
        var control = await S.ExpectTask(c, Invoice.PmoControl, "pmo.head");
        Assert.Equal(ofogh.Sheba, ShebaOn(await S.TaskPage("pmo.head", control)));
        await S.Complete("pmo.head", control, "approve");
        var deputy = await S.ExpectTask(c, Invoice.DeputyApproval, "it.deputy");
        var form = (await S.TaskPage("it.deputy", deputy))["form"]!;
        Assert.Equal("••••" + ofogh.Sheba[^4..], form["data"]!["sheba"]!.GetValue<string>());
        Assert.Equal(2_090_000_000, form["data"]!["total"]!.GetValue<double>());
        await S.Complete("it.deputy", deputy, "approve");
        var booking = await S.ExpectTask(c, Invoice.Accounting, "fin.acc");
        Assert.Equal(ofogh.Sheba, ShebaOn(await S.TaskPage("fin.acc", booking)));
        await S.Complete("fin.acc", booking, data: new { accountCode = "520302", voucherNumber = "1404-2401" });
        // what the deputy read masked is kept whole
        var payment = await S.ExpectTask(c, Invoice.Payment, "fin.treasury");
        Assert.Equal(ofogh.Sheba, (await S.TaskPage("fin.treasury", payment))["form"]!["data"]!["sheba"]!.GetValue<string>());
        await S.Complete("fin.treasury", payment, data: new { paymentDate = Day(0), trackingNumber = "SATNA-1404-400002" });
        await S.ExpectEnd(c, Invoice.Paid);
        // the finance team follows the invoices, each Sheba whole; outside it and the PMO nobody reads them
        var list = await (await S.As("fin.deputy")).GetJson($"/api/forms/{await FormId(DemoPmo.InvoiceKey)}/records?pageSize=100");
        var shebas = list["items"]!.AsArray().Select(i => i!["data"]!["sheba"]?.GetValue<string>()).ToList();
        Assert.Contains(ofogh.Sheba, shebas);
        Assert.All(shebas, s => Assert.StartsWith("IR", s));
        Assert.Contains((await (await S.As("dev.ghasemi")).GetAsync($"/api/forms/{await FormId(DemoPmo.InvoiceKey)}/records")).StatusCode, Refused);
        Assert.Contains((await (await S.As("fin.treasury")).GetAsync($"/api/forms/{await FormId(DemoPmo.ContractorsKey)}/records")).StatusCode, Refused);
    }

    [DbFact]
    public async Task AnInvoiceTheItDeputyRejectsEndsRejectedWithItsReason()
    {
        var c = await S.Start("pm.hosseini", DemoPmo.InvoiceKey, await InvoiceData("pm.hosseini", "PRJ-103", "پارس", "PNT-0500", 2_500_000_000));
        await S.Step(c, Invoice.PmoControl, "pmo.head", "approve");
        var deputy = await S.ExpectTask(c, Invoice.DeputyApproval, "it.deputy");
        Names(await Refusal(await S.TryComplete("it.deputy", deputy, "reject")), "comment");
        await S.Complete("it.deputy", deputy, "reject", comment: "پروژه متوقف است؛ تا ازسرگیری آن پرداختی انجام نمی‌شود.");
        await S.ExpectEnd(c, DemoPmo.Rejected);
        await S.ExpectNoTask(c, Invoice.Accounting);
        await S.ExpectNotified("pm.hosseini", c, "تأیید نشد");
    }

    // ============================================================================================ change request
    [DbFact]
    public async Task AChangeTheBoardApprovesIsAnalysedThenAppliedToThePlan()
    {
        var c = await S.Start("dev.ghasemi", DemoPmo.ChangeKey, new
        {
            project = "PRJ-102", title = "پشتیبانی از کارت‌های مجازی", changeType = "scope",
            description = "صدور کارت مجازی برای همراه‌بانک به دامنهٔ نوسازی سامانهٔ کارت افزوده شود.",
            justification = "درخواست معاونت بانکداری خرد برای رقابت با بانک‌های دیگر", urgency = "urgent",
        });
        Assert.StartsWith("CR-", c.Number);
        Assert.Equal("تغییر: پشتیبانی از کارت‌های مجازی", (await S.CasePage(c))["instance"]!["title"]!.GetValue<string>());
        // the project's manager analyses its impact
        var analysis = await S.ExpectTask(c, Change.Analysis, "pm.mohammadi");
        var form = (await S.TaskPage("pm.mohammadi", analysis))["form"]!;
        Assert.Equal("required", form["fieldStates"]!["recommendation"]!.GetValue<string>());
        Assert.Equal("hidden", form["fieldStates"]!["ccbResolution"]!.GetValue<string>());
        Names(await Refusal(await S.TryComplete("pm.mohammadi", analysis, data: new { timeImpactDays = 15 })), "costImpact", "scopeImpact", "recommendation");
        await S.Complete("pm.mohammadi", analysis, data: new
        {
            timeImpactDays = 15, costImpact = 400_000_000, scopeImpact = "یک نوع کارت تازه با فرایند صدور آنی", changeRisks = "وابستگی به سرویس توکن‌سازی شاپرک",
            recommendation = "approve",
        });
        // the change control board's members share the decision
        var ccb = await S.ExpectQueue(c, Change.Ccb, "it.deputy", "pmo.head", "dev.head");
        await S.Complete("dev.head", ccb, "approve", new { ccbResolution = "با پانزده روز زمان و ۴۰۰ میلیون ریال بودجهٔ بیشتر تصویب شد." });
        // whoever analysed it updates the plan: the baseline must be updated
        var apply = await S.ExpectTask(c, Change.Apply, "pm.mohammadi");
        Names(await Refusal(await S.TryComplete("pm.mohammadi", apply, data: new { baselineUpdated = false })), "baselineUpdated");
        await S.Complete("pm.mohammadi", apply, data: new { baselineUpdated = true, newEndDate = Day(75) });
        await S.ExpectEnd(c, Change.Applied);
        await S.ExpectNotified("dev.ghasemi", c, "تصویب و در برنامهٔ پروژه اعمال شد");
    }

    [DbFact]
    public async Task AChangeTheBoardRejectsOrDefersEndsSoWithItsReason()
    {
        var rejected = await S.Start("infra.head", DemoPmo.ChangeKey, new
        {
            project = "PRJ-101", title = "حذف آزمون امنیتی فاز دوم", changeType = "time", description = "آزمون نفوذ فاز دوم حذف شود تا استقرار زودتر شود.",
            justification = "فشار زمانی شرکا", urgency = "critical",
        });
        await S.Step(rejected, Change.Analysis, "pm.hosseini", data: new
        {
            timeImpactDays = -10, costImpact = -150_000_000, scopeImpact = "آزمون نفوذ حذف می‌شود.", recommendation = "reject",
        });
        var ccb = await S.ExpectQueue(rejected, Change.Ccb, "it.deputy", "pmo.head", "dev.head");
        Names(await Refusal(await S.TryComplete("it.deputy", ccb, "reject")), "comment");
        await S.Complete("it.deputy", ccb, "reject", comment: "آزمون نفوذ پیش از هر استقرار الزام امنیتی بانک است.");
        await S.ExpectEnd(rejected, DemoPmo.Rejected);
        await S.ExpectNoTask(rejected, Change.Apply);
        await S.ExpectNotified("infra.head", rejected, "تصویب نشد");

        var deferred = await S.Start("dev.ghasemi", DemoPmo.ChangeKey, new
        {
            project = "PRJ-104", title = "امضای دیجیتال با گواهی ابری", changeType = "technical", description = "امضای دیجیتال مشتریان با گواهی ابری انجام شود.",
            justification = "حذف نیاز به توکن سخت‌افزاری", urgency = "normal",
        });
        await S.Step(deferred, Change.Analysis, "pm.mohammadi", data: new
        {
            timeImpactDays = 0, costImpact = 300_000_000, scopeImpact = "سامانهٔ امضای ابری افزوده می‌شود.", recommendation = "defer",
        });
        var board = await S.ExpectQueue(deferred, Change.Ccb, "it.deputy", "pmo.head", "dev.head");
        Names(await Refusal(await S.TryComplete("pmo.head", board, "defer")), "comment");
        await S.Complete("pmo.head", board, "defer", comment: "تا ابلاغ ضوابط امضای ابری تصمیم به تعویق می‌افتد.");
        await S.ExpectEnd(deferred, Change.Deferred);
        await S.ExpectNotified("dev.ghasemi", deferred, "به تعویق افتاد");
    }

    // ============================================================================================ project charter
    [DbFact]
    public async Task ACharterOverTenBillionGoesToTheCeoAndAddsItsProjectToTheList()
    {
        var c = await S.Start("hr.deputy", DemoPmo.CharterKey, await CharterData("سامانهٔ جامع سرمایهٔ انسانی", "PRJ-201", 12_000_000_000));
        Assert.StartsWith("PC-", c.Number);
        // the requesting unit is the initiator's
        Assert.Equal((await S.UnitValue("hr"))["id"]!.GetValue<string>(), (await S.Variables(c))["unit"]!["id"]!.GetValue<string>());
        var review = await S.ExpectTask(c, Charter.PmoReview, "pmo.head");
        Names(await Refusal(await S.TryComplete("pmo.head", review, "approve")), "priority", "pmoAssessment");
        await S.Complete("pmo.head", review, "approve", new { priority = "high", pmoAssessment = "پیش‌نیاز حذف سامانه‌های پراکندهٔ کارگزینی است." });
        await S.Step(c, Charter.DeputyApproval, "it.deputy", "approve");
        await S.Step(c, Charter.CeoApproval, "ceo", "approve");
        // the PMO names the project's manager
        var assign = await S.ExpectTask(c, Charter.AssignManager, "pmo.head");
        Names(await Refusal(await S.TryComplete("pmo.head", assign)), "projectManager");
        await S.Complete("pmo.head", assign, data: new { projectManager = await S.UserValue("pm.hosseini") });
        await S.ExpectEnd(c, Charter.Started);
        // the project joins «پروژه‌ها»: proposed, linked to its case, with the charter's values
        var project = await Project("PRJ-201") ?? throw new Xunit.Sdk.XunitException("the charter added no project");
        Assert.Equal(c.Id, project.Case);
        Assert.Equal((DemoPmo.Projects.Proposed, "سامانهٔ جامع سرمایهٔ انسانی", 12_000_000_000.0, 0.0),
            (project.Data["status"]!.GetValue<string>(), project.Data["name"]!.GetValue<string>(), project.Data["budget"]!.GetValue<double>(),
             project.Data["progress"]!.GetValue<double>()));
        Assert.Equal((await S.UserId("pm.hosseini")).ToString(), project.Data["projectManager"]!["id"]!.GetValue<string>());
        Assert.Equal((await S.UnitValue("hr"))["id"]!.GetValue<string>(), project.Data["unit"]!["id"]!.GetValue<string>());
        Assert.Equal(project.Id.ToString(), (await S.Variables(c))["projectRecordId"]!.GetValue<string>());
        // the chosen manager and the initiator are told
        await S.ExpectNotified("pm.hosseini", c, "PRJ-201");
        await S.ExpectNotified("hr.deputy", c, "PRJ-201");
        // the PMO manager starts it along the list's workflow
        var version = await Move("pmo.head", project.Id, project.Version, new { status = DemoPmo.Projects.Active });
        Assert.True(version > project.Version);
    }

    [DbFact]
    public async Task ACharterReturnedForCorrectionComesBackAndNeedsNoCeoUpToTenBillion()
    {
        var c = await S.Start("dev.head", DemoPmo.CharterKey, await CharterData("درگاه پرداخت قبوض شرکتی", "PRJ-202", 4_000_000_000));
        var review = await S.ExpectTask(c, Charter.PmoReview, "pmo.head");
        var assessment = new { priority = "low", pmoAssessment = "دامنه مبهم است." };
        Names(await Refusal(await S.TryComplete("pmo.head", review, "revise", assessment)), "comment");
        await S.Complete("pmo.head", review, "revise", assessment, "مشتریان هدف و شمار قبوض را در دامنه بنویسید.");
        // the initiator corrects it; the PMO's assessment stays as it was
        var fix = await S.ExpectTask(c, Charter.Fix, "dev.head");
        var form = (await S.TaskPage("dev.head", fix))["form"]!;
        Assert.Equal(("editable", "readonly", "hidden"), (form["fieldStates"]!["scope"]!.GetValue<string>(),
            form["fieldStates"]!["pmoAssessment"]!.GetValue<string>(), form["fieldStates"]!["projectManager"]!.GetValue<string>()));
        await S.Complete("dev.head", fix, data: new { scope = "پرداخت گروهی قبوض برای ۲۰۰ شرکت طرف قرارداد، تا ۵۰ هزار قبض در ماه" });
        await S.Step(c, Charter.PmoReview, "pmo.head", "approve", new { priority = "medium", pmoAssessment = "دامنه روشن شد." });
        await S.Step(c, Charter.DeputyApproval, "it.deputy", "approve");
        // four billion rials: no CEO
        await S.ExpectNoTask(c, Charter.CeoApproval);
        await S.Step(c, Charter.AssignManager, "pmo.head", data: new { projectManager = await S.UserValue("pm.mohammadi") });
        await S.ExpectEnd(c, Charter.Started);
        Assert.Equal("پرداخت گروهی قبوض برای ۲۰۰ شرکت طرف قرارداد، تا ۵۰ هزار قبض در ماه", (await S.Variables(c))["scope"]!.GetValue<string>());
        Assert.Equal(c.Id, (await Project("PRJ-202"))?.Case);
    }

    [DbFact]
    public async Task ACharterTheItDeputyRejectsEndsRejectedAndAddsNoProject()
    {
        var c = await S.Start("sec.head", DemoPmo.CharterKey, await CharterData("بایگانی الکترونیکی اسناد شعب", "PRJ-203", 3_000_000_000));
        await S.Step(c, Charter.PmoReview, "pmo.head", "approve", new { priority = "low", pmoAssessment = "با پروژهٔ مدیریت اسناد هم‌پوشانی دارد." });
        var deputy = await S.ExpectTask(c, Charter.DeputyApproval, "it.deputy");
        Names(await Refusal(await S.TryComplete("it.deputy", deputy, "reject")), "comment");
        await S.Complete("it.deputy", deputy, "reject", comment: "در پروژهٔ مدیریت اسناد و مکاتبات دیده شده است.");
        await S.ExpectEnd(c, DemoPmo.Rejected);
        await S.ExpectNoTask(c, Charter.AssignManager);
        Assert.Null(await Project("PRJ-203"));
        await S.ExpectNotified("sec.head", c, "تأیید نشد");
    }

    // ============================================================================================ the projects' workflow
    [DbFact]
    public async Task AProjectsStatusMovesOnlyAlongItsWorkflowByThoseAllowed()
    {
        var projects = await FormId(DemoPmo.ProjectsKey);
        var pmo = await S.As("pmo.head");
        var data = new JsonObject
        {
            ["name"] = "بازطراحی سامانهٔ خزانه", ["code"] = "PRJ-301", ["projectManager"] = await S.UserValue("pm.mohammadi"),
            ["sponsor"] = await S.UserValue("fin.deputy"), ["unit"] = await S.UnitValue("it-dev"), ["startDate"] = Day(10), ["endDate"] = Day(200),
            ["budget"] = 7_000_000_000, ["progress"] = 0,
        };
        // a new project starts proposed; its code is the PMO's pattern and unique
        var active = data.DeepClone().AsObject();
        active["status"] = DemoPmo.Projects.Active;
        Assert.Contains("پیشنهادی", Message(await Refusal(await pmo.PostAsJsonAsync($"/api/forms/{projects}/records", new { data = active })), "status"));
        var badCode = data.DeepClone().AsObject();
        badCode["code"] = "301";
        Assert.Equal("کد پروژه به شکل PRJ-101 است.", Message(await Refusal(await pmo.PostAsJsonAsync($"/api/forms/{projects}/records", new { data = badCode })), "code"));
        var created = await pmo.PostJson($"/api/forms/{projects}/records", new { data });
        var id = created["id"]!.GetValue<Guid>();
        var version = created["version"]!.GetValue<int>();
        Assert.Equal("پروژه‌ای با این کد ثبت شده است.", Message(await Refusal(await pmo.PostAsJsonAsync($"/api/forms/{projects}/records", new { data })), "code"));
        Assert.Equal(190, (await Project("PRJ-301"))!.Value.Data["durationDays"]!.GetValue<double>());

        // a project manager does not start a project; the PMO manager does
        Assert.Equal("انجام «شروع اجرا» برای شما مجاز نیست.",
            Message(await Refusal(await Patch("pm.mohammadi", id, version, new { status = DemoPmo.Projects.Active })), "status"));
        version = await Move("pmo.head", id, version, new { status = DemoPmo.Projects.Active });
        // its own manager holds it, giving the reason; another project manager may not
        Assert.Equal("انجام «توقف پروژه» برای شما مجاز نیست.",
            Message(await Refusal(await Patch("pm.hosseini", id, version, new { status = DemoPmo.Projects.OnHold, holdReason = "منابع آزاد نیست." })), "status"));
        Names(await Refusal(await Patch("pm.mohammadi", id, version, new { status = DemoPmo.Projects.OnHold })), "holdReason");
        version = await Move("pm.mohammadi", id, version, new { status = DemoPmo.Projects.OnHold, holdReason = "در انتظار تأمین بودجهٔ سال آینده" });
        // only the PMO manager resumes it
        Assert.Equal("انجام «ازسرگیری اجرا» برای شما مجاز نیست.",
            Message(await Refusal(await Patch("pm.mohammadi", id, version, new { status = DemoPmo.Projects.Active })), "status"));
        version = await Move("pmo.head", id, version, new { status = DemoPmo.Projects.Active });
        // and closes it at 100% only
        Assert.Equal("شرط «بستن پروژه» برای این رکورد برقرار نیست.",
            Message(await Refusal(await Patch("pmo.head", id, version, new { status = DemoPmo.Projects.Closed })), "status"));
        version = await Move("pm.mohammadi", id, version, new { progress = 100 });
        await Move("pmo.head", id, version, new { status = DemoPmo.Projects.Closed });
        Assert.Equal(DemoPmo.Projects.Closed, (await Project("PRJ-301"))!.Value.Data["status"]!.GetValue<string>());

        // the IT units and the managers read the portfolio and change nothing; nobody else sees it
        foreach (var reader in new[] { "dev.ghasemi", "fin.deputy" })
        {
            var list = await (await S.As(reader)).GetJson($"/api/forms/{projects}/records?pageSize=100");
            Assert.Contains(list["items"]!.AsArray(), i => i!["data"]!["code"]!.GetValue<string>() == "PRJ-301");
            var current = await Project("PRJ-301");
            Assert.Contains((await Patch(reader, id, current!.Value.Version, new { progress = 50 })).StatusCode, Refused);
        }
        Assert.Contains((await (await S.As("hr.expert")).GetAsync($"/api/forms/{projects}/records")).StatusCode, Refused);
    }

    // ============================================================================================ people and permissions
    [DbFact]
    public async Task ThePmoPeopleHaveTheirHintAndTheFinanceTeamsLevelReadsSensitiveData()
    {
        var hints = (await Db.Query<(string User, string? Hints)>("select username::text, (attributes->'demoHint')::text from iam.users where demo"))
            .ToDictionary(x => x.User, x => x.Hints);
        foreach (var person in DemoPmo.People)
            Assert.Contains(DemoPmo.HintName, JsonNode.Parse(hints[person] ?? "[]")!.AsArray().Select(x => x!.GetValue<string>()));
        // the custom level: read and sensitive data, nothing more; made by the administrator and audited
        var level = await Db.One<(Guid Id, long Permissions, string Scope, bool IsBuiltin)>(
            "select id, permissions, scope, is_builtin from iam.permission_levels where code = @code", new { code = DemoPmo.ReadSensitiveLevel });
        Assert.Equal(("object", false), (level.Scope, level.IsBuiltin));
        Assert.Equal(BuiltinLevels.ReadLevel.Perms | Perm.ViewSensitive, (Perm)level.Permissions);
        Assert.Equal("admin", await Db.Scalar<string>("""
            select u.username::text from core.audit_log a join iam.users u on u.id = a.actor_id
            where a.action = 'permissions.level_created' and a.object_id = @id
            """, new { id = level.Id.ToString() }));
        // held by the finance team on the invoice form, and on nothing else
        var financeTeam = DemoDirectory.Groups.Single(g => g.Key == "finance-team").Name;
        var invoiceForm = await Db.Scalar<Guid>("select securable_id from forms.forms where key = @key and deleted_at is null", new { key = DemoPmo.InvoiceKey });
        Assert.Equal([("group", financeTeam, invoiceForm)], await Db.Query<(string, string?, Guid)>("""
            select ra.principal_type, g.name, ra.securable_id from iam.role_assignments ra left join iam.groups g on g.id = ra.principal_id
            where ra.permission_level_id = @id
            """, new { id = level.Id }));
    }

    // ============================================================================================ helpers
    private static (double Score, string Level) Score(JsonObject vars) =>
        (vars["score"]!.GetValue<double>(), vars["level"]!.GetValue<string>());

    private async Task<ScenarioCase> FirstActive(string key, string initiator)
    {
        var c = await Db.One<(Guid Id, string Number)>("""
            select i.id, i.number from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @key and i.status = 'active'
            order by i.started_at, i.id limit 1
            """, new { key });
        return new ScenarioCase(c.Id, c.Number, key, initiator);
    }

    /// <summary>A project of «پروژه‌ها» by its code (null when there is none).</summary>
    private async Task<(Guid Id, int Version, JsonObject Data, Guid? Case)?> Project(string code)
    {
        var rows = (await Db.Query<(Guid Id, int Version, string Data, Guid? Case)>("""
            select r.id, r.version, r.data::text, r.process_instance_id from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.data->>'code' = @code and r.deleted_at is null
            """, new { key = DemoPmo.ProjectsKey, code })).ToList();
        return rows.Count switch
        {
            0 => null,
            1 => (rows[0].Id, rows[0].Version, JsonNode.Parse(rows[0].Data)!.AsObject(), rows[0].Case),
            _ => throw new Xunit.Sdk.XunitException($"{rows.Count} projects with the code {code}"),
        };
    }

    /// <summary>Who moved a project into <paramref name="status"/> (its record's history).</summary>
    private Task<string?> Mover(string code, string status) => Db.Scalar<string?>("""
        select u.username::text from forms.record_history h join forms.records r on r.id = h.record_id join forms.forms f on f.id = r.form_id
        join iam.users u on u.id = h.changed_by
        where f.key = @key and r.data->>'code' = @code and h.changes->'status'->>'to' = @status
        order by h.changed_at desc, h.id desc limit 1
        """, new { key = DemoPmo.ProjectsKey, code, status });

    /// <summary>A refusal of the values (422, problem+json): its errors, by field.</summary>
    private static async Task<JsonObject> Refusal(HttpResponseMessage r)
    {
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == HttpStatusCode.UnprocessableEntity, $"expected a refusal of the values (422), got {(int)r.StatusCode}: {body}");
        return JsonNode.Parse(body)!["errors"]?.AsObject() ?? [];
    }

    /// <summary>The refusal names each of these fields.</summary>
    private static void Names(JsonObject errors, params string[] fields) =>
        Assert.True(fields.All(errors.ContainsKey), $"the refusal should name {string.Join(", ", fields)}: {string.Join(", ", errors.Select(e => e.Key))}");

    /// <summary>The refusal's first message for a field.</summary>
    private static string Message(JsonObject errors, string field) =>
        errors[field] is JsonArray { Count: > 0 } list ? list[0]!.GetValue<string>()
            : throw new Xunit.Sdk.XunitException($"the refusal does not name «{field}»: {string.Join(", ", errors.Select(e => e.Key))}");

    /// <summary>POST /api/processes/{id}/start as a person, with the answer (for its refusal).</summary>
    private async Task<HttpResponseMessage> StartAnswer(string username, string processKey, object data) =>
        await (await S.As(username)).PostAsJsonAsync($"/api/processes/{await S.ProcessId(processKey)}/start", new { data });

    /// <summary>PATCH /api/forms/{projects}/records/{id}: a few values of a project, as a board changes them.</summary>
    private async Task<HttpResponseMessage> Patch(string username, Guid recordId, int version, object set) =>
        await (await S.As(username)).PatchAsJsonAsync($"/api/forms/{await FormId(DemoPmo.ProjectsKey)}/records/{recordId}", new { set, expectedVersion = version });

    /// <summary>A change that must succeed; returns the record's new version.</summary>
    private async Task<int> Move(string username, Guid recordId, int version, object set)
    {
        var r = await Patch(username, recordId, version, set);
        var body = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{username} could not change the project: {(int)r.StatusCode} {body}");
        return JsonNode.Parse(body)!["version"]!.GetValue<int>();
    }

    /// <summary>An invoice's start data with its file, uploaded by the project manager who starts it.</summary>
    private async Task<object> InvoiceData(string manager, string project, string contractor, string number, long amount)
    {
        var name = $"صورتحساب-{number}.pdf";
        var file = await FormsKit.Upload(await S.As(manager), name, DemoFiles.Pdf($"صورتحساب {number}", "شرح خدمات انجام‌شده در این دوره"), DemoFiles.PdfType);
        return new
        {
            project, contractor = DemoPmo.Contractors.ByName(contractor).NationalId, invoiceNumber = number, invoiceDate = Day(-10), period = "دورهٔ جاری",
            services = "خدمات انجام‌شده طبق صورت‌وضعیت تأییدشده", amount, acceptedProgress = 40, invoiceFile = new { id = file.ToString(), name },
        };
    }

    private async Task<object> CharterData(string name, string code, long budget) => new
    {
        name, code, sponsor = await S.UserValue("it.deputy"), goals = "کاهش زمان رسیدگی و هزینهٔ عملیات", scope = "طراحی، پیاده‌سازی و استقرار در ستاد و شعب",
        outOfScope = "تغییر ساختار سازمانی", deliverables = "سامانهٔ مستقر، مستندات و آموزش کاربران", budget, startDate = Day(30), endDate = Day(300),
        stakeholders = "واحدهای ستادی و شعب", initialRisks = "کمبود نیروی متخصص و تأخیر پیمانکار",
    };
}
