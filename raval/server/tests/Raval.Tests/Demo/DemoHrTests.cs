using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Settings;
using Raval.Modules.Demo;
using Raval.Modules.Identity;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;
using static Raval.Tests.Demo.DemoScenario;

namespace Raval.Tests.Demo;

/// <summary>
/// The demo's organisation and settings (§4.2, §4.3) and the workspace «منابع انسانی» (§4.4, §4.7) on a seeded TestApp:
/// every HR process along its presentation path as the people themselves, over HTTP — each step in exactly the expected
/// person's kartable — and its reject path (and a recruitment's interview that hires nobody), a leave's branch for more
/// than three days, the clearance's four parallel branches, who may start what, and the seeding itself (lint-clean,
/// refused twice, quick).
/// </summary>
public sealed class DemoHrTests(DemoFixture demo, ITestOutputHelper output) : IClassFixture<DemoFixture>
{
    private DemoScenario S => demo.Scenario;
    private Raval.Core.Data.Db Db => demo.App.Database.Db;

    // ============================================================================================ the seeding
    [DbFact]
    public void TheDemoIsSeededInWellUnderAMinute()
    {
        output.WriteLine($"seeded in {demo.SeedTime.TotalSeconds:0.0} s: {demo.Result}");
        Assert.True(demo.SeedTime < TimeSpan.FromSeconds(60), $"seeding took {demo.SeedTime.TotalSeconds:0.0} s");
        Assert.True(demo.Result.Users >= DemoDirectory.People.Count, $"users: {demo.Result.Users}");
        Assert.True(demo.Result.Workspaces >= 1 && demo.Result.Forms >= 4 && demo.Result.Processes >= 3, $"{demo.Result}");
        Assert.True(demo.Result.Cases >= 8 && demo.Result.Records >= 5, $"{demo.Result}");
    }

    [DbFact]
    public async Task SeedingASecondTimeIsRefused()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DemoSeeder.Run(demo.App.Services, new DemoSeedOptions(), CancellationToken.None));
        Assert.Contains("demo accounts", e.Message);
        Assert.Equal(1, await Db.Scalar<long>("select count(*) from core.workspaces where key = @key", new { key = DemoHr.WorkspaceKey }));
    }

    [DbFact]
    public async Task ADatabaseWithAPersonOfTheDemosNameInOtherLettersIsRefused()
    {
        var app = new TestApp();
        await app.InitializeAsync();
        try
        {
            var name = DemoDirectory.People[1].Username.ToUpperInvariant();
            await app.CreateUser(name);
            var e = await Assert.ThrowsAsync<InvalidOperationException>(() => DemoSeeder.Run(app.Services, new DemoSeedOptions(), CancellationToken.None));
            Assert.Contains(name, e.Message);
            Assert.Equal(0, await app.Database.Db.Scalar<long>("select count(*) from iam.users where demo"));
        }
        finally { await app.DisposeAsync(); }
    }

    [DbFact]
    public async Task EveryDemoAccountSignsInWithTheDemoPasswordAndIsMarked()
    {
        var rows = (await Db.Query<(string Username, string Status, bool Demo, bool MustChange, string? Email, string? Mobile, string? Title, Guid? Unit, bool Admin)>("""
            select username::text, status, demo, must_change_password, email::text, mobile, title, org_unit_id, is_system_admin from iam.users where deleted_at is null
            """)).ToDictionary(r => r.Username);
        foreach (var p in DemoDirectory.People)
        {
            Assert.True(rows.TryGetValue(p.Username, out var u), $"no account {p.Username}");
            Assert.Equal(p.Former ? "disabled" : "active", u.Status);
            Assert.Equal(!p.Former, u.Demo);
            Assert.False(u.MustChange, p.Username);
            Assert.Equal($"{p.Username}@bank.example", u.Email);
            Assert.StartsWith("0912", u.Mobile);
            Assert.Equal(p.Title, u.Title);
            Assert.NotNull(u.Unit);
            Assert.Equal(p.Username == DemoSeeder.AdminUsername, u.Admin);
        }
        // every account signs in with the demo password, as itself
        foreach (var account in Accounts)
        {
            var me = await (await S.As(account)).GetJson("/api/auth/me");
            Assert.Equal(account, me["user"]!["username"]!.GetValue<string>());
        }
        // the administrator manages the system
        Assert.Equal(HttpStatusCode.OK, (await (await S.As(DemoSeeder.AdminUsername)).GetAsync("/api/admin/settings/demo")).StatusCode);
        // a former employee no longer signs in
        var refused = await demo.App.Client().PostAsJsonAsync("/api/auth/login", new { username = "ali.rezaei", password = DemoSeeder.DefaultPassword });
        Assert.False(refused.IsSuccessStatusCode);
    }

    [DbFact]
    public async Task TheOrganisationIsBuilt()
    {
        var units = (await Db.Query<(string? Code, string Name, string? Manager, string? Parent)>("""
            select u.code, u.name, m.username::text, p.code from iam.org_units u left join iam.users m on m.id = u.manager_id
            left join iam.org_units p on p.id = u.parent_id where u.deleted_at is null
            """)).ToList();
        var root = units.Single(u => u.Code == "ROOT");
        Assert.Equal(DemoDirectory.OrganisationName, root.Name);
        Assert.Equal("ceo", root.Manager);
        foreach (var d in DemoDirectory.Units)
        {
            var u = units.Single(x => x.Code == d.Key);
            Assert.Equal((d.Name, d.Manager, d.Parent == DemoDirectory.RootKey ? "ROOT" : d.Parent), (u.Name, u.Manager, u.Parent));
        }
        var holders = (await Db.Query<(string Role, string User, string Unit)>("""
            select r.code, u.username::text, o.code from iam.user_roles ur join iam.roles r on r.id = ur.role_id join iam.users u on u.id = ur.user_id
            join iam.org_units o on o.id = ur.org_unit_id
            """)).ToList();
        foreach (var r in DemoDirectory.Roles)
            Assert.Equal(r.Holders.Order(StringComparer.Ordinal), holders.Where(h => h.Role == r.Code).Select(h => h.User).Order(StringComparer.Ordinal));
        Assert.All(holders.Where(h => DemoDirectory.Roles.Any(r => r.Code == h.Role)), h => Assert.Equal(DemoDirectory.Person(h.User).Unit, h.Unit));
        var members = (await Db.Query<(string Group, string User)>("""
            select g.name, u.username::text from iam.group_members gm join iam.groups g on g.id = gm.group_id join iam.users u on u.id = gm.user_id
            """)).ToList();
        foreach (var g in DemoDirectory.Groups)
            Assert.Equal(g.Members.Distinct().Order(StringComparer.Ordinal), members.Where(m => m.Group == g.Name).Select(m => m.User).Order(StringComparer.Ordinal));
        // the quick sign-in's hints
        var hints = (await Db.Query<(string User, string? Hints)>("select username::text, (attributes->'demoHint')::text from iam.users where demo")).ToDictionary(x => x.User, x => x.Hints);
        foreach (var person in DemoHr.People)
            Assert.Contains(DemoHr.HintName, JsonNode.Parse(hints[person] ?? "[]")!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Null(hints[DemoSeeder.AdminUsername]);
    }

    [DbFact]
    public async Task TheSettingsAreTheDemos()
    {
        var settings = demo.App.Services.GetRequiredService<SettingsService>();
        var d = await settings.Get<DemoSettings>();
        Assert.True(d.Enabled);
        Assert.Equal(DemoSeeder.Notice, d.Notice);
        Assert.Equal(DemoDirectory.OrganisationName, (await settings.Get<GeneralSettings>()).OrgName);
        var s = await settings.Get<SecuritySettings>();
        Assert.Equal("none", s.MfaRequired);
        Assert.Equal(0, s.PasswordMaxAgeDays);
        Assert.Empty(s.IpAllowList);
        Assert.Empty(s.NetworkRules);
        Assert.True(s.SessionMaxHours >= 8 && s.SessionIdleMinutes >= 8 * 60, $"{s.SessionMaxHours} h / {s.SessionIdleMinutes} min");
        // a case moved on in the presentation is in the dashboard's next run: report results are kept for seconds only
        Assert.InRange((await settings.Get<ReportSettings>()).CacheSeconds, 0, DemoSeeder.ReportCacheSeconds);
        // saved as the administrator, each with its audit event and version
        var audited = (await Db.Query<string>("""
            select a.object_id from core.audit_log a join iam.users u on u.id = a.actor_id
            where a.action = 'settings.changed' and u.username = 'admin'
            """)).ToHashSet();
        Assert.Superset(new HashSet<string> { "demo", "general", "security", "reports" }, audited);
    }

    [DbFact]
    public async Task EveryHrFormAndProcessIsPublishedAndLintClean()
    {
        var admin = await S.As(DemoSeeder.AdminUsername);
        foreach (var key in new[] { DemoHr.LeaveKey, DemoHr.RecruitmentKey, DemoHr.ClearanceKey, DemoHr.TrainingKey })
        {
            var f = await Db.One<(Guid Id, string Status, string Schema)>("""
                select f.id, f.status, v.schema::text from forms.forms f join forms.form_versions v on v.form_id = f.id and v.version = f.current_version
                where f.key = @key and f.deleted_at is null
                """, new { key });
            Assert.Equal("published", f.Status);
            var lint = await admin.PostJson("/api/forms/lint", new { schema = JsonNode.Parse(f.Schema), formId = f.Id });
            Assert.True(lint["issues"]!.AsArray().Count == 0, $"form «{key}»: {lint["issues"]!.ToJsonString()}");
            var fields = JsonNode.Parse(f.Schema)!["components"]!.AsArray().Count;
            Assert.True(key == DemoHr.RecruitmentKey ? fields >= 16 : fields is >= 8 and <= 16, $"form «{key}» has {fields} fields");
        }
        foreach (var key in new[] { DemoHr.LeaveKey, DemoHr.RecruitmentKey, DemoHr.ClearanceKey })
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
    public async Task TheSampleCasesEndOrWaitAsThePresentationShows()
    {
        async Task<List<(string Initiator, string Status, string? End)>> First(string key, int n) =>
            [.. await Db.Query<(string, string, string?)>("""
                select u.username::text, i.status, i.end_reason from bpm.instances i join bpm.processes p on p.id = i.process_id
                join iam.users u on u.id = i.initiator_id where p.key = @key order by i.started_at, i.id limit @n
                """, new { key, n })];
        Assert.Equal(
            [("dev.ghasemi", "completed", DemoHr.Leave.Done), ("pm.hosseini", "completed", DemoHr.Leave.Done), ("pm.mohammadi", "completed", DemoHr.Leave.Done),
             ("sec.archive", "completed", DemoHr.Rejected), ("sec.archive", "completed", DemoHr.Leave.Done), ("dev.ghasemi", "active", null)],
            await First(DemoHr.LeaveKey, 6));
        // one recruitment hires, the other's interview finds nobody (so the funnel narrows at the contract)
        Assert.Equal([("dev.head", "completed", DemoHr.Recruitment.Hired), ("pmo.head", "completed", DemoHr.Recruitment.NotHired)],
            await First(DemoHr.RecruitmentKey, 2));
        Assert.Equal(
            [("hr.expert", "completed", DemoHr.Clearance.Done), ("hr.expert", "completed", DemoHr.Clearance.Done), ("hr.expert", "active", null)],
            await First(DemoHr.ClearanceKey, 3));
        // the waiting leave is in dev.head's kartable alone
        var waiting = await Db.One<(Guid Id, string Number)>("""
            select i.id, i.number from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @key and i.status = 'active'
            order by i.started_at, i.id limit 1
            """, new { key = DemoHr.LeaveKey });
        await S.ExpectTask(new ScenarioCase(waiting.Id, waiting.Number, DemoHr.LeaveKey, "dev.ghasemi"), DemoHr.Leave.ManagerApproval, "dev.head");
        // the clearance in progress is of an employee who heads no unit: her unit's manager took her work back, IT her laptop
        // and the archive her documents; the finance waits in accounting's kartable, the final approval after it
        var clearing = await Db.One<(Guid Id, string Number, string Employee)>("""
            select i.id, i.number, u.username::text from bpm.instances i join bpm.processes p on p.id = i.process_id
            join iam.users u on u.id = (i.variables->'employee'->>'id')::uuid where p.key = @key and i.status = 'active'
            order by i.started_at, i.id limit 1
            """, new { key = DemoHr.ClearanceKey });
        var person = DemoDirectory.Person(clearing.Employee);
        Assert.True(person.Former, $"{person.Username} is no former employee");
        Assert.DoesNotContain(DemoDirectory.Units, u => u.Manager == person.Username);
        var clearance = new ScenarioCase(clearing.Id, clearing.Number, DemoHr.ClearanceKey, "hr.expert");
        Assert.Equal(
            [(DemoHr.Clearance.Handover, DemoDirectory.Units.Single(u => u.Key == person.Unit).Manager), (DemoHr.Clearance.Equipment, "infra.head"),
             (DemoHr.Clearance.Documents, "sec.archive")],
            await Db.Query<(string, string)>("""
                select t.name, u.username::text from bpm.tasks t join iam.users u on u.id = t.completed_by
                where t.instance_id = @id and t.status = 'completed' order by t.completed_at, t.id
                """, new { id = clearing.Id }));
        await S.ExpectTask(clearance, DemoHr.Clearance.Finance, "fin.acc");
        await S.ExpectNoTask(clearance, DemoHr.Clearance.FinalApproval);
        // the recruitment that hired nobody ended at the interview, with no contract
        var notHired = await Db.Scalar<Guid>("""
            select i.id from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @key and i.end_reason = @end
            order by i.started_at, i.id limit 1
            """, new { key = DemoHr.RecruitmentKey, end = DemoHr.Recruitment.NotHired });
        Assert.Equal((DemoHr.Recruitment.Interview, 0L), await Db.One<(string, long)>("""
            select (select t.name from bpm.tasks t where t.instance_id = @id and t.status = 'completed' order by t.completed_at desc, t.id desc limit 1),
                   (select count(*) from bpm.tasks t where t.instance_id = @id and t.name = @contract)
            """, new { id = notHired, contract = DemoHr.Recruitment.Contract }));
        // the sick leave carries its certificate; the courses are listed
        Assert.True(await Db.Scalar<bool>("""
            select exists(select 1 from bpm.instances i join bpm.processes p on p.id = i.process_id
                          where p.key = @key and i.variables->'medicalCertificate'->>'id' is not null)
            """, new { key = DemoHr.LeaveKey }));
        Assert.Equal(5, await Db.Scalar<long>("""
            select count(*) from forms.records r join forms.forms f on f.id = r.form_id where f.key = @key and r.deleted_at is null
            """, new { key = DemoHr.TrainingKey }));
    }

    // ============================================================================================ leave
    [DbFact]
    public async Task ALeaveOfTwoDaysGoesToTheManagerThenToHr()
    {
        var c = await S.Start("pm.hosseini", DemoHr.LeaveKey, new
        {
            leaveType = "annual", fromDate = Day(3), toDate = Day(4), substitute = await S.UserValue("pm.mohammadi"), contactMobile = "09121000108",
        });
        Assert.StartsWith("LV-", c.Number);
        // the manager reviews the request; HR's fields are not shown to them
        var manager = await S.ExpectTask(c, DemoHr.Leave.ManagerApproval, "pmo.head");
        var form = (await S.TaskPage("pmo.head", manager))["form"]!;
        Assert.All(DemoHr.Leave.HrFields, f => Assert.Equal("hidden", form["fieldStates"]![f]!.GetValue<string>()));
        Assert.Equal("annual", form["data"]!["leaveType"]!.GetValue<string>());
        await S.Complete("pmo.head", manager, "approve");
        // HR's fields are its own: required at its step
        var register = await S.ExpectTask(c, DemoHr.Leave.Registration, "hr.expert");
        var hrForm = (await S.TaskPage("hr.expert", register))["form"]!;
        Assert.Equal("required", hrForm["fieldStates"]!["attendanceRegistered"]!.GetValue<string>());
        Assert.Equal("readonly", hrForm["fieldStates"]!["fromDate"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("hr.expert", register, data: new { hrNote = "ثبت شد" })).StatusCode);
        await S.Complete("hr.expert", register, data: new { attendanceRegistered = true, remainingBalance = 16, hrNote = "ثبت شد" });
        await S.ExpectEnd(c, DemoHr.Leave.Done);
        await S.ExpectNotified("pm.hosseini", c, "ثبت شد");
        var vars = await S.Variables(c);
        Assert.Equal(2, vars["days"]!.GetValue<double>());
        Assert.Equal("مرخصی ۲ روزه", (await S.CasePage(c))["instance"]!["title"]!.GetValue<string>());
    }

    [DbFact]
    public async Task ALeaveOfMoreThanThreeDaysAlsoGoesToTheDeputy()
    {
        var c = await S.Start("pm.mohammadi", DemoHr.LeaveKey, new { leaveType = "annual", fromDate = Day(10), toDate = Day(14), contactMobile = "09121000109" });
        await S.Step(c, DemoHr.Leave.ManagerApproval, "pmo.head", "approve");
        // the manager's manager (it-pmo's manager is pmo.head, it's is it.deputy)
        await S.Step(c, DemoHr.Leave.DeputyApproval, "it.deputy", "approve");
        await S.Step(c, DemoHr.Leave.Registration, "hr.expert", data: new { attendanceRegistered = true, remainingBalance = 9 });
        await S.ExpectEnd(c, DemoHr.Leave.Done);
        Assert.Equal(5, (await S.Variables(c))["days"]!.GetValue<double>());
    }

    [DbFact]
    public async Task ALeaveTheManagerRejectsEndsRejectedWithItsReason()
    {
        var c = await S.Start("sec.archive", DemoHr.LeaveKey, new { leaveType = "hourly", leaveDate = Day(1), fromTime = "09:00", toTime = "11:00" });
        var task = await S.ExpectTask(c, DemoHr.Leave.ManagerApproval, "sec.head");
        // a rejection gives its reason
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("sec.head", task, "reject")).StatusCode);
        await S.Complete("sec.head", task, "reject", comment: "در این ساعت جلسهٔ بازبینی اسناد برگزار می‌شود.");
        await S.ExpectEnd(c, DemoHr.Rejected);
        await S.ExpectNoTask(c, DemoHr.Leave.Registration);
        // the initiator is told
        await S.ExpectNotified("sec.archive", c, "تأیید نشد");
    }

    [DbFact]
    public async Task ASickLeaveNeedsTheDoctorsCertificateAndHoursMustBeInOrder()
    {
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            await S.TryStart("dev.ghasemi", DemoHr.LeaveKey, new { leaveType = "sick", fromDate = Day(-2), toDate = Day(-1) }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            await S.TryStart("dev.ghasemi", DemoHr.LeaveKey, new { leaveType = "hourly", leaveDate = Day(1), fromTime = "15:00", toTime = "10:00" }));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            await S.TryStart("dev.ghasemi", DemoHr.LeaveKey, new { leaveType = "annual", fromDate = Day(5), toDate = Day(3) }));
    }

    // ============================================================================================ recruitment
    [DbFact]
    public async Task ARecruitmentWithinTheLimitsNeedsNoCeo()
    {
        var c = await S.Start("dev.head", DemoHr.RecruitmentKey, new
        {
            jobTitle = "کارشناس آزمون نرم‌افزار", headcount = 1, contractType = "contract", reason = "replacement", minDegree = "bachelor",
            yearsExperience = 2, duties = "طراحی و اجرای آزمون‌های خودکار", proposedSalary = 400_000_000, neededBy = Day(40),
        });
        // the requesting unit defaults to the initiator's
        Assert.Equal((await S.UnitValue("it-dev"))["id"]!.GetValue<string>(), (await S.Variables(c))["requestingUnit"]!["id"]!.GetValue<string>());
        await S.Step(c, DemoHr.Recruitment.HrReview, "hr.expert", data: new { budgetLine = "yes", hrOpinion = "جایگزین نیروی مستعفی است." });
        await S.Step(c, DemoHr.Recruitment.DeputyApproval, "hr.deputy", "approve");
        await S.ExpectNoTask(c, DemoHr.Recruitment.CeoApproval);
        await S.Step(c, DemoHr.Recruitment.Screening, "hr.expert", data: new
        {
            candidates = new[] { new { fullName = "رامین سلطانی", degree = "bachelor", years = 3, score = 81 }, new { fullName = "الناز قربانی", degree = "master", years = 2, score = 77 } },
        });
        await S.Step(c, DemoHr.Recruitment.Interview, "dev.head", data: new { selectedCandidate = "رامین سلطانی", interviewScore = 84, recommendation = "hire" });
        await S.Step(c, DemoHr.Recruitment.Contract, "hr.expert", data: new { startDate = Day(20), contractNumber = "ق-۱۰۱" });
        await S.ExpectEnd(c, DemoHr.Recruitment.Hired);
    }

    [DbFact]
    public async Task ARecruitmentOfMoreThanTwoPeopleGoesToTheCeo()
    {
        var c = await S.Start("pmo.head", DemoHr.RecruitmentKey, new
        {
            jobTitle = "کارشناس تحلیل کسب‌وکار", headcount = 3, contractType = "project", reason = "expansion", minDegree = "master",
            duties = "تحلیل نیازمندی‌های پروژه‌های بانکداری دیجیتال", proposedSalary = 500_000_000, neededBy = Day(60),
        });
        await S.Step(c, DemoHr.Recruitment.HrReview, "hr.expert", data: new { budgetLine = "yes", hrOpinion = "در برنامهٔ توسعهٔ امسال پیش‌بینی شده است." });
        await S.Step(c, DemoHr.Recruitment.DeputyApproval, "hr.deputy", "approve");
        await S.Step(c, DemoHr.Recruitment.CeoApproval, "ceo", "approve");
        await S.Step(c, DemoHr.Recruitment.Screening, "hr.expert", data: new { candidates = new[] { new { fullName = "سپیده کاویانی", degree = "master", years = 4, score = 90 } } });
        await S.Step(c, DemoHr.Recruitment.Interview, "pmo.head", data: new { selectedCandidate = "سپیده کاویانی", interviewScore = 91, recommendation = "hire" });
        await S.Step(c, DemoHr.Recruitment.Contract, "hr.expert", data: new { startDate = Day(30), contractNumber = "ق-۱۰۲" });
        await S.ExpectEnd(c, DemoHr.Recruitment.Hired);
        await S.ExpectNotified("pmo.head", c, "صادر شد");
    }

    [DbFact]
    public async Task ARecruitmentTheDeputyRejectsEndsRejected()
    {
        var c = await S.Start("fin.acc", DemoHr.RecruitmentKey, new
        {
            jobTitle = "کارشناس حسابداری", headcount = 1, contractType = "permanent", reason = "replacement", minDegree = "bachelor",
            duties = "ثبت اسناد حسابداری و تهیهٔ صورت‌های مالی", proposedSalary = 350_000_000, neededBy = Day(30),
        });
        await S.Step(c, DemoHr.Recruitment.HrReview, "hr.expert", data: new { budgetLine = "no", hrOpinion = "ردیف بودجه ندارد." });
        await S.Step(c, DemoHr.Recruitment.DeputyApproval, "hr.deputy", "reject", comment: "تا بودجهٔ سال آینده صبر کنید.");
        await S.ExpectEnd(c, DemoHr.Rejected);
        await S.ExpectNotified("fin.acc", c, "تأیید نشد");
    }

    [DbFact]
    public async Task ARecruitmentWhoseInterviewFindsNobodyEndsWithoutHiring()
    {
        var c = await S.Start("infra.head", DemoHr.RecruitmentKey, new
        {
            jobTitle = "کارشناس امنیت شبکه", headcount = 1, contractType = "contract", reason = "expansion", minDegree = "bachelor",
            duties = "پایش رخدادهای امنیتی و سخت‌سازی تجهیزات شبکه", proposedSalary = 550_000_000, neededBy = Day(50),
        });
        await S.Step(c, DemoHr.Recruitment.HrReview, "hr.expert", data: new { budgetLine = "yes", hrOpinion = "موافق" });
        await S.Step(c, DemoHr.Recruitment.DeputyApproval, "hr.deputy", "approve");
        await S.Step(c, DemoHr.Recruitment.Screening, "hr.expert", data: new { candidates = new[] { new { fullName = "کامیار بهرامی", degree = "bachelor", years = 1, score = 58 } } });
        // the interview asks for its result
        var interview = await S.ExpectTask(c, DemoHr.Recruitment.Interview, "infra.head");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("infra.head", interview, data: new { selectedCandidate = "کامیار بهرامی" })).StatusCode);
        await S.Complete("infra.head", interview, data: new { selectedCandidate = "کامیار بهرامی", interviewScore = 52, recommendation = "reserve" });
        await S.ExpectNoTask(c, DemoHr.Recruitment.Contract);
        await S.ExpectEnd(c, DemoHr.Recruitment.NotHired);
        await S.ExpectNotified("infra.head", c);
    }

    // ============================================================================================ clearance
    [DbFact]
    public async Task AClearanceRunsItsFourBranchesAtOnceThenTheFinalApproval()
    {
        var c = await S.Start("hr.expert", DemoHr.ClearanceKey, new
        {
            employee = await S.UserValue("ali.rezaei"), personnelNumber = "0950", unit = await S.UnitValue("it-infra"), lastWorkingDay = Day(-1),
            reason = "transfer",
        });
        Assert.StartsWith("CL-", c.Number);
        // all four are open at once, each with its own person (the unit's manager and IT's are the same person here)
        var handover = await S.ExpectTask(c, DemoHr.Clearance.Handover, "infra.head");
        var equipment = await S.ExpectTask(c, DemoHr.Clearance.Equipment, "infra.head");
        var finance = await S.ExpectTask(c, DemoHr.Clearance.Finance, "fin.acc");
        var documents = await S.ExpectTask(c, DemoHr.Clearance.Documents, "sec.archive");
        // a branch's own fields are required
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await S.TryComplete("fin.acc", finance, data: new { loanBalance = 1_000_000 })).StatusCode);
        await S.Complete("fin.acc", finance, data: new { loanBalance = 20_000_000, advanceBalance = 5_000_000, financeSettled = true });
        Assert.Equal(25_000_000, (await S.Variables(c))["totalDebt"]!.GetValue<double>());
        await S.Complete("sec.archive", documents, data: new { documentsReturned = true });
        await S.Complete("infra.head", equipment, data: new { laptopReturned = true, accountsDisabled = true });
        // the join waits for the last branch
        await S.ExpectNoTask(c, DemoHr.Clearance.FinalApproval);
        await S.Complete("infra.head", handover, data: new { workHandedOver = true, handoverTo = await S.UserValue("infra.head") });
        await S.Step(c, DemoHr.Clearance.FinalApproval, "hr.head", "approve", new { certificateNumber = "ت-۹۹" });
        await S.ExpectEnd(c, DemoHr.Clearance.Done);
        Assert.Equal("تسویه‌حساب علی رضایی", (await S.CasePage(c))["instance"]!["title"]!.GetValue<string>());
        // everyone who took part hears that the certificate is out
        foreach (var person in new[] { "hr.expert", "infra.head", "fin.acc", "sec.archive", "hr.head" })
            await S.ExpectNotified(person, c, "صادر شد");
    }

    [DbFact]
    public async Task AClearanceTheFinalApprovalRejectsEndsRejected()
    {
        var c = await S.Start("hr.expert", DemoHr.ClearanceKey, new
        {
            employee = await S.UserValue("mina.sadri"), personnelNumber = "0951", unit = await S.UnitValue("fin-acc"), lastWorkingDay = Day(-3),
            reason = "contractEnd",
        });
        await S.Step(c, DemoHr.Clearance.Handover, "fin.acc", data: new { workHandedOver = true });
        await S.Step(c, DemoHr.Clearance.Equipment, "infra.head", data: new { laptopReturned = true, accountsDisabled = true });
        await S.Step(c, DemoHr.Clearance.Finance, "fin.acc", data: new { loanBalance = 0, advanceBalance = 0, financeSettled = true });
        await S.Step(c, DemoHr.Clearance.Documents, "sec.archive", data: new { documentsReturned = true });
        await S.Step(c, DemoHr.Clearance.FinalApproval, "hr.head", "reject", comment: "پروندهٔ پرسنلی هنوز کامل نیست.");
        await S.ExpectEnd(c, DemoHr.Rejected);
        await S.ExpectNotified("hr.expert", c, "تأیید نشد");
    }

    // ============================================================================================ who may start what
    [DbFact]
    public async Task EveryoneStartsALeaveOnlyManagersARecruitmentAndOnlyHrAClearance()
    {
        Assert.Contains(DemoHr.LeaveKey, await S.Startable("pm.hosseini"));
        Assert.DoesNotContain(DemoHr.RecruitmentKey, await S.Startable("pm.hosseini"));
        Assert.DoesNotContain(DemoHr.ClearanceKey, await S.Startable("pm.hosseini"));
        Assert.Contains(DemoHr.RecruitmentKey, await S.Startable("dev.head"));
        Assert.DoesNotContain(DemoHr.ClearanceKey, await S.Startable("dev.head"));
        Assert.Contains(DemoHr.ClearanceKey, await S.Startable("hr.expert"));

        var clearance = new { employee = await S.UserValue("mina.sadri"), personnelNumber = "0951", unit = await S.UnitValue("fin-acc"), lastWorkingDay = Day(-1), reason = "retirement" };
        Assert.Contains(await S.TryStart("pm.hosseini", DemoHr.ClearanceKey, clearance), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Contains(await S.TryStart("dev.head", DemoHr.ClearanceKey, clearance), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Contains(await S.TryStart("pm.hosseini", DemoHr.RecruitmentKey, new { jobTitle = "x" }), new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        // a leave's record is not made outside its process, and the course calendar is read by all but kept by HR
        var leaveForm = await Db.Scalar<Guid>("select id from forms.forms where key = @key", new { key = DemoHr.LeaveKey });
        var direct = await (await S.As("pm.hosseini")).PostAsJsonAsync($"/api/forms/{leaveForm}/records", new { data = new { leaveType = "annual" } });
        Assert.Equal(HttpStatusCode.Forbidden, direct.StatusCode);
        var courses = await Db.Scalar<Guid>("select id from forms.forms where key = @key", new { key = DemoHr.TrainingKey });
        var list = await (await S.As("pm.hosseini")).GetJson($"/api/forms/{courses}/records");
        Assert.Equal(5, list["total"]!.GetValue<int>());
        var add = await (await S.As("pm.hosseini")).PostAsJsonAsync($"/api/forms/{courses}/records", new { data = new { title = "دورهٔ تازه" } });
        Assert.Equal(HttpStatusCode.Forbidden, add.StatusCode);
    }

    // ============================================================================================ the building blocks
    /// <summary>What the other workspaces build with and HR does not use — a case variable's person, the doer of an earlier
    /// step, a unit's queue, custom outcomes with a rework loop, a connector by its config — publishes lint-clean and runs; a
    /// library of its own permissions takes a person's upload and refuses an outsider's.</summary>
    [DbFact]
    public async Task TheBuildingBlocksOfOtherWorkspacesPublishLintCleanAndRun()
    {
        var ct = CancellationToken.None;
        var ctx = new DemoContext(demo.App.Services, new DemoSeedOptions());
        await ctx.Refresh(ct);
        await ctx.CreateForm(DemoHr.WorkspaceKey, "demo-blocks", "فرم آزمایشی", (JsonObject)JsonNode.Parse("""
            {"components": [
              {"type": "text", "key": "subject", "label": "موضوع", "required": true},
              {"type": "user", "key": "reviewer", "label": "بررسی‌کننده", "required": true},
              {"type": "textarea", "key": "answer", "label": "پاسخ"}
            ], "settings": {"itemLevel": {"edit": "none"}}}
            """)!, ct: ct);
        var a = ctx.Assign;
        var revise = DemoBpmn.Outcomes(new("approve", "تأیید"), new("revise", "نیاز به اصلاح", "negative", RequireComment: true));
        var model = DemoBpmn.Model(
        [
            DemoBpmn.Start("start", "ثبت", "demo-blocks"),
            DemoBpmn.Task("review", "بررسی", a.Variable("reviewer"), "demo-blocks", outcomes: revise),
            DemoBpmn.Xor("reviewResult", "نتیجهٔ بررسی؟"),
            DemoBpmn.Task("fix", "اصلاح", a.Initiator(), "demo-blocks", defaultFieldState: "editable"),
            DemoBpmn.Task("queue", "پاسخ امور کارکنان", a.UnitQueue("hr-personnel"), "demo-blocks", fieldStates: DemoBpmn.States(("required", ["answer"]))),
            DemoBpmn.Approval("confirm", "تأیید پاسخ", a.SameAs("review"), "demo-blocks"),
            DemoBpmn.Xor("confirmResult", "تأیید شد؟"),
            DemoBpmn.Service("tell", "اطلاع", new JsonObject { ["type"] = "notification", ["to"] = new JsonArray("initiator"), ["title"] = "پاسخ {{subject}} آماده است" }),
            DemoBpmn.End("done", "پاسخ داده شد"),
            DemoBpmn.End("rejected", DemoHr.Rejected),
        ],
        [
            .. DemoBpmn.Chain("start", "review", "reviewResult"),
            DemoBpmn.Flow("reviewResult", "fix", "اصلاح", DemoBpmn.OutcomeIs("review", "revise")),
            DemoBpmn.Default("reviewResult", "queue", "تأیید"),
            DemoBpmn.Flow("fix", "review"),
            .. DemoBpmn.Chain("queue", "confirm", "confirmResult"),
            DemoBpmn.Flow("confirmResult", "tell", "تأیید", DemoBpmn.Approved("confirm")),
            DemoBpmn.Default("confirmResult", "rejected", "رد"),
            DemoBpmn.Flow("tell", "done"),
        ]);
        var published = await ctx.CreateProcess(DemoHr.WorkspaceKey, "demo-blocks", "فرایند آزمایشی", model, ct: ct);
        Assert.Empty(published.Warnings);

        var started = await ctx.StartCase("pm.hosseini", "demo-blocks", new JsonObject { ["subject"] = "گواهی اشتغال", ["reviewer"] = ctx.UserValue("dev.head") }, ct);
        var c = new ScenarioCase(started.Id, started.Number, "demo-blocks", "pm.hosseini");
        // the reviewer the form names, then the initiator to fix it, then the reviewer again
        await S.Step(c, "بررسی", "dev.head", "revise", comment: "موضوع را کامل بنویسید.");
        await S.Step(c, "اصلاح", "pm.hosseini", data: new { subject = "گواهی اشتغال به کار برای سفارت" });
        await S.Step(c, "بررسی", "dev.head", "approve");
        // a queue of the unit's people: either may answer
        await ctx.ExpectQueued(c.Id, "پاسخ امور کارکنان", ["hr.head", "hr.expert"], ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.ExpectQueued(c.Id, "پاسخ امور کارکنان", ["pm.hosseini"], ct));
        var queue = await S.ExpectQueue(c, "پاسخ امور کارکنان", "hr.head", "hr.expert");
        await S.Complete("hr.expert", queue, data: new { answer = "گواهی صادر شد." });
        // back to whoever reviewed
        await ctx.CompleteTask("dev.head", c.Id, "تأیید پاسخ", "approve", ct: ct);
        await ctx.ExpectEnded(c.Id, "پاسخ داده شد", ct);
        await S.ExpectNotified("pm.hosseini", c, "گواهی اشتغال به کار برای سفارت");
        // the DemoContext refuses a step that is not the person's, saying whose it is
        var other = await ctx.StartCase("pm.hosseini", "demo-blocks", new JsonObject { ["subject"] = "نمونه", ["reviewer"] = ctx.UserValue("dev.head") }, ct);
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.CompleteTask("pmo.head", other.Id, "بررسی", "approve", ct: ct));
        Assert.Contains("dev.head", e.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ctx.CompleteTask("dev.head", other.Id, "تأیید پاسخ", "approve", ct: ct));

        // a library of its own permissions (everyone reads, the HR team keeps it), a folder and a document
        var library = await ctx.CreateLibrary(DemoHr.WorkspaceKey, "hr-forms", "فرم‌های امور کارکنان", ct: ct);
        await ctx.BreakInheritance(library.SecurableId, ct: ct);
        await ctx.Grant(library.SecurableId, DemoPrincipal.Group("hr-team"), "full_control", ct: ct);
        await ctx.Grant(library.SecurableId, DemoPrincipal.Everyone, "read", ct: ct);
        var folder = await ctx.CreateFolder(library.Id, "مرخصی", ct: ct);
        var doc = await ctx.UploadDocument("hr.head", library.Id, folder, "آیین-نامه-مرخصی.pdf",
            DemoFiles.Pdf("آیین‌نامهٔ مرخصی", "مرخصی استحقاقی سالانه بیست‌وشش روز است."), DemoFiles.PdfType, title: "آیین‌نامهٔ مرخصی", ct: ct);
        Assert.Equal((library.Id, (Guid?)folder, "آیین‌نامهٔ مرخصی"), await Db.One<(Guid, Guid?, string)>(
            "select library_id, folder_id, title from docs.documents where id = @doc", new { doc }));
        // a person outside the team reads it but cannot add one
        Assert.Equal(HttpStatusCode.OK, (await (await S.As("pm.hosseini")).GetAsync($"/api/documents/{doc}")).StatusCode);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ctx.UploadDocument("pm.hosseini", library.Id, folder, "x.pdf", DemoFiles.Pdf("x"), DemoFiles.PdfType, ct: ct));
        Assert.Contains("«x.pdf» was not uploaded", refused.Message);
    }
}
