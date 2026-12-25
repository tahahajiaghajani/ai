using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Modules.Analytics;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Demo;
using Raval.Modules.Documents;
using Raval.Modules.Forms.Services;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Demo;

/// <summary>
/// The demo's dashboards (<see cref="DemoReports"/>, docs/DEMO_FA.md «داشبوردها») on a seeded TestApp, over HTTP as the people
/// themselves: each dashboard and every report on it runs for its owner and for a reader who reads its data — every widget
/// answers, with rows — and is listed in its workspace's «گزارش‌ها» tab; someone outside the readers neither finds nor runs
/// any of them; a reader outside the team sees only the rows their permissions give them; the leave requests by type are
/// the seeded records; the recruitment funnel never widens and no chart draws an empty series; the example alert told
/// pmo.head in the app, without an e-mail; no report hangs on the day the package is built or shown; the series that
/// mean something wear the colours of what they mean; and the day's insights show each head the bottleneck of a process.
/// </summary>
public sealed class DemoReportsTests(DemoFixture demo, ITestOutputHelper output) : IClassFixture<DemoFixture>
{
    private DemoScenario S => demo.Scenario;
    private Raval.Core.Data.Db Db => demo.App.Database.Db;

    private static readonly HttpStatusCode[] Refused = [HttpStatusCode.Forbidden, HttpStatusCode.NotFound];

    /// <summary>A dashboard of the demo: its workspace, owner, a reader who reads all its data, and the reports on it.</summary>
    private sealed record Board(string Workspace, string Title, string Owner, string Reader, IReadOnlyList<string> Reports);

    private static readonly Board[] Boards =
    [
        new(DemoHr.WorkspaceKey, DemoReports.Hr.Dashboard, DemoReports.Hr.Owner, "hr.deputy", DemoReports.Hr.Reports),
        new(DemoPmo.WorkspaceKey, DemoReports.Pmo.Dashboard, DemoReports.Pmo.Owner, "pm.mohammadi", DemoReports.Pmo.Reports),
        // the portfolio infographic is of the projects list, which the CEO reads whole
        new(DemoPmo.WorkspaceKey, DemoReports.Pmo.Infographic, DemoReports.Pmo.Owner, "ceo", [DemoReports.Pmo.ProjectsByStatus]),
        new(DemoEdms.WorkspaceKey, DemoReports.Edms.Dashboard, DemoReports.Edms.Owner, "sec.archive", DemoReports.Edms.Reports),
    ];

    // ============================================================================================ owner and reader
    [DbFact]
    public async Task EveryDashboardAndReportRunsForItsOwnerAndAReaderWithData()
    {
        foreach (var board in Boards)
        {
            var id = await DashboardId(board.Title);
            foreach (var person in new[] { board.Owner, board.Reader })
            {
                var client = await S.As(person);
                var run = await client.PostJson($"/api/dashboards/{id}/run", new { });
                var widgets = run["widgets"]!.AsArray();
                Assert.True(widgets.Count >= board.Reports.Count, $"«{board.Title}» has {widgets.Count} widgets");
                foreach (var w in widgets)
                {
                    Assert.True(w!["ok"]?.GetValue<bool>() == true, $"{person}, «{board.Title}»: {w.ToJsonString()}");
                    var rows = w["output"]!["result"]!["rows"]!.AsArray();
                    output.WriteLine($"{person} «{board.Title}» «{w["report"]!["title"]}»: {rows.ToJsonString()}");
                    Assert.True(rows.Count > 0, $"{person}, «{board.Title}», «{w["report"]!["title"]}» shows no rows");
                }
                foreach (var title in board.Reports)
                {
                    var report = await client.PostJson($"/api/reports/{await ReportId(title)}/run", new { });
                    Assert.True(report["result"]!["rows"]!.AsArray().Count > 0, $"{person}, «{title}» shows no rows");
                }
            }
        }
    }

    [DbFact]
    public async Task EachIsListedInItsWorkspaceForItsOwnerAndReaders()
    {
        foreach (var board in Boards)
        {
            var workspace = await WorkspaceId(board.Workspace);
            foreach (var person in new[] { board.Owner, board.Reader })
            {
                var client = await S.As(person);
                Assert.Contains(board.Title, Titles(await client.GetJson($"/api/dashboards?workspaceId={workspace}")));
                var reports = Titles(await client.GetJson($"/api/reports?workspaceId={workspace}"));
                foreach (var title in board.Reports) Assert.Contains(title, reports);
            }
        }
        // the owner manages each (and its permissions), a reader only reads it
        var leave = await ReportId(DemoReports.Hr.LeaveByType);
        Assert.Contains("manage_reports", Codes((await (await S.As(DemoReports.Hr.Owner)).GetJson($"/api/reports/{leave}"))["permissions"]));
        var read = Codes((await (await S.As("hr.deputy")).GetJson($"/api/reports/{leave}"))["permissions"]);
        Assert.Contains("reports", read);
        Assert.DoesNotContain("manage_reports", read);
    }

    // ============================================================================================ above the PMO
    /// <summary>
    /// Those above the project office — the IT deputy and the CEO, readers of its dashboard — read its risks and invoices and
    /// monitor its cases: the dashboard reads for them as for the PMO head, every widget with his rows (none of them «منبع
    /// دادهٔ گزارش پیدا نشد.», nor a case's status masked), while the contractor's Sheba stays masked for them to its last
    /// four digits, as for everyone outside the PMO and finance.
    /// </summary>
    [DbFact]
    public async Task ThePmoDashboardReadsForThoseAboveThePmoAsForItsHead()
    {
        var id = await DashboardId(DemoReports.Pmo.Dashboard);
        async Task<Dictionary<string, (string Title, string Rows)>> Widgets(string person)
        {
            // as the widgets read the data now (a run's result is otherwise kept a minute)
            demo.App.Services.GetRequiredService<Raval.Modules.Reports.ReportCache>().Clear();
            var run = await (await S.As(person)).PostJson($"/api/dashboards/{id}/run", new { });
            return run["widgets"]!.AsArray().ToDictionary(w => w!["id"]!.GetValue<string>(), w => w!["ok"]?.GetValue<bool>() == true
                ? (w["report"]!["title"]!.GetValue<string>(), w["output"]!["result"]!["rows"]!.ToJsonString())
                : ("?", "not run: " + w.ToJsonString()));
        }
        var head = await Widgets(DemoReports.Pmo.Owner);
        Assert.Equal(DemoReports.Pmo.Reports.Count, head.Count);
        foreach (var person in DemoPmo.Overseers)
        {
            var theirs = await Widgets(person);
            foreach (var (widget, (title, rows)) in head)
            {
                Assert.DoesNotContain("not run", rows);
                var their = theirs.GetValueOrDefault(widget).Rows;
                output.WriteLine($"{person} «{title}»: {their}");
                Assert.True(their == rows, $"{person} reads «{title}» as {their}; the PMO head as {rows}");
            }
        }

        // every invoice, its Sheba masked — in the list they open from «فضاهای کاری» ← «مدیریت پروژه» ← «فرم‌ها و فهرست‌ها»
        var invoices = await Db.Scalar<Guid>("select id from forms.forms where key = @key and deleted_at is null", new { key = DemoPmo.InvoiceKey });
        var risks = await Db.Scalar<Guid>("select id from forms.forms where key = @key and deleted_at is null", new { key = DemoPmo.RiskKey });
        var workspace = await Db.Scalar<Guid>("select id from core.workspaces where key = @key", new { key = DemoPmo.WorkspaceKey });
        foreach (var person in DemoPmo.Overseers)
        {
            var client = await S.As(person);
            var spaces = (await client.GetJson("/api/workspaces")).AsArray().Select(w => w!["id"]!.GetValue<Guid>());
            Assert.Contains(workspace, spaces);
            var tab = (await client.GetJson($"/api/forms?workspaceId={workspace}")).AsArray().Select(f => f!["id"]!.GetValue<Guid>()).ToList();
            Assert.Contains(invoices, tab);
            Assert.Contains(risks, tab);
        }
        var count = await Db.Scalar<long>("select count(*) from forms.records where form_id = @invoices and deleted_at is null and status <> 'draft'", new { invoices });
        Assert.True(count > 0);
        foreach (var person in DemoPmo.Overseers)
        {
            var list = await (await S.As(person)).GetJson($"/api/forms/{invoices}/records?pageSize=100");
            var shebas = list["items"]!.AsArray().Select(i => i!["data"]!["sheba"]!.GetValue<string>()).ToList();
            Assert.Equal(count, shebas.Count);
            Assert.All(shebas, s => Assert.Matches("^••••[0-9]{4}$", s));
        }
    }

    // ============================================================================================ outside the readers
    [DbFact]
    public async Task SomeoneOutsideTheReadersIsRefused()
    {
        // dev.ghasemi is in no team and no manager; hr.expert outside the project office and the secretariat; pm.hosseini
        // outside HR — each of them can open the workspace's forms, not these
        var outsiders = new Dictionary<string, string[]>
        {
            [DemoReports.Hr.Dashboard] = ["dev.ghasemi", "pm.hosseini"],
            [DemoReports.Pmo.Dashboard] = ["dev.ghasemi", "hr.expert"],
            [DemoReports.Pmo.Infographic] = ["dev.ghasemi", "hr.expert"],
            [DemoReports.Edms.Dashboard] = ["dev.ghasemi", "hr.expert"],
        };
        foreach (var board in Boards)
        {
            var id = await DashboardId(board.Title);
            var workspace = await WorkspaceId(board.Workspace);
            foreach (var person in outsiders[board.Title])
            {
                var client = await S.As(person);
                Assert.Contains((await client.GetAsync($"/api/dashboards/{id}")).StatusCode, Refused);
                Assert.Contains((await client.PostAsync($"/api/dashboards/{id}/run", JsonContent())).StatusCode, Refused);
                Assert.DoesNotContain(board.Title, Titles(await client.GetJson("/api/dashboards")));
                Assert.DoesNotContain(board.Title, Titles(await client.GetJson($"/api/dashboards?workspaceId={workspace}")));
                var listed = Titles(await client.GetJson($"/api/reports?workspaceId={workspace}"));
                foreach (var title in board.Reports)
                {
                    var report = await ReportId(title);
                    Assert.DoesNotContain(title, listed);
                    Assert.Contains((await client.GetAsync($"/api/reports/{report}")).StatusCode, Refused);
                    Assert.Contains((await client.PostAsync($"/api/reports/{report}/run", JsonContent())).StatusCode, Refused);
                }
            }
        }
    }

    // ============================================================================================ the numbers
    [DbFact]
    public async Task LeaveRequestsByTypeAreTheSeededRecords()
    {
        var report = await ReportId(DemoReports.Hr.LeaveByType);
        // the whole form for HR (its owner and a reader of its team) ...
        var all = await LeaveTypes(null);
        Assert.True(all.Count >= 2, $"seeded leave requests: {string.Join(", ", all)}");
        foreach (var person in new[] { DemoReports.Hr.Owner, "hr.deputy" })
            Assert.Equal(all, ByGroup(await (await S.As(person)).PostJson($"/api/reports/{report}/run", new { })));
        // ... a unit's manager outside it (a reader of the dashboard) the requests of his unit and the units under it, as the
        // form's permissions give the managers: his people's besides his own, not the other units'
        foreach (var manager in new[] { "dev.head", "pmo.head", "sec.head" })
        {
            var unit = ByGroup(await (await S.As(manager)).PostJson($"/api/reports/{report}/run", new { }));
            Assert.Equal(await LeaveTypes(null, unitOf: manager), unit);
            Assert.True(unit.Values.Sum() > (await LeaveTypes(manager)).Values.Sum(), $"{manager} counts {unit.Values.Sum()} leave requests, his own only");
            Assert.True(unit.Values.Sum() < all.Values.Sum(), $"{manager} counts {unit.Values.Sum()} of {all.Values.Sum()} leave requests");
        }
        // ... through a read narrowed by a row filter that shows no sensitive value unmasked (the level «خواندن»)
        var form = await Db.Scalar<Guid>("select securable_id from forms.forms where key = @key and deleted_at is null", new { key = DemoHr.LeaveKey });
        using (var scope = demo.App.Services.CreateScope())
        {
            var access = scope.ServiceProvider.GetRequiredService<AccessService>();
            foreach (var manager in new[] { "dev.head", "pmo.head", "sec.head" })
            {
                var who = Raval.Tests.Reports.ReportSeed.Who(await S.UserId(manager), manager);
                Assert.False((await access.Effective(who, form)).Has(Perm.ViewSensitive), $"{manager} reads the leave form's sensitive values");
                Assert.False((await access.Rows(who, form, Perm.ViewItems)).All, $"{manager} reads every leave request");
            }
        }

        // the dashboard's tiles: every request, and the ones registered in attendance
        var dashboard = await (await S.As(DemoReports.Hr.Owner)).PostJson($"/api/dashboards/{await DashboardId(DemoReports.Hr.Dashboard)}/run", new { });
        var tiles = dashboard["widgets"]!.AsArray().Single(w => w!["report"]!["title"]!.GetValue<string>() == DemoReports.Hr.LeaveAtAGlance)!;
        var row = tiles["output"]!["result"]!["rows"]!.AsArray().Single()!;
        Assert.Equal(all.Values.Sum(), Number(row["m0"]));
        Assert.Equal(await Db.Scalar<long>("""
            select count(*) from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.deleted_at is null and r.status <> 'draft' and (r.data->>'attendanceRegistered')::boolean
            """, new { key = DemoHr.LeaveKey }), Number(row["m1"]));
    }

    /// <summary>
    /// The HR dashboard counts the leave each of its readers may read (docs/DEMO_FA.md): all of it for HR's head, the requests
    /// of his unit and the units under it for a unit's manager — dev.head his developers', sec.head her archivist's —, so a
    /// manager's tiles read his people's requests, their days and the registered ones, not «۰» and «—»; the charts of leave by
    /// type and by unit count the same, and every widget runs for each of them.
    /// </summary>
    [DbFact]
    public async Task TheHrDashboardCountsTheLeaveEachReaderMayRead()
    {
        var dashboard = await DashboardId(DemoReports.Hr.Dashboard);
        foreach (var (person, unitOf) in new[] { (DemoReports.Hr.Owner, (string?)null), ("dev.head", "dev.head"), ("sec.head", "sec.head") })
        {
            var widgets = (await (await S.As(person)).PostJson($"/api/dashboards/{dashboard}/run", new { }))["widgets"]!.AsArray();
            foreach (var w in widgets) Assert.True(w!["ok"]?.GetValue<bool>() == true, $"{person}: {w.ToJsonString()}");
            JsonArray Rows(string title) => widgets.Single(w => w!["report"]!["title"]!.GetValue<string>() == title)!["output"]!["result"]!["rows"]!.AsArray();

            var tiles = Rows(DemoReports.Hr.LeaveAtAGlance).Single()!;
            output.WriteLine($"{person}: {tiles.ToJsonString()}");
            var (count, registered, avgDays, registeredDays) = await LeaveAtAGlance(unitOf);
            Assert.True(count > 0 && avgDays is not null, $"{person} reads {count} leave requests, of days {avgDays}");
            Assert.Equal(count, Number(tiles["m0"]));
            Assert.Equal(registered, Number(tiles["m1"]));
            Assert.Equal(avgDays.Value, tiles["m2"]!.GetValue<double>(), 6);
            Assert.Equal(registeredDays, tiles["m3"]?.GetValue<double>() ?? 0, 6);
            Assert.Equal(await LeaveTypes(null, unitOf: unitOf), Rows(DemoReports.Hr.LeaveByType).ToDictionary(r => r!["d0"]!.ToString(), r => Number(r!["m0"])));
            Assert.Equal(await LeaveUnits(unitOf), Rows(DemoReports.Hr.LeaveByUnit).ToDictionary(r => r!["d0"]!.ToString(), r => Number(r!["m0"])));
        }
    }

    /// <summary>The recruitment funnel never widens: its stages are the steps every request goes through, in their order, and
    /// none counts more requests than the one before it (the CEO's approval, which only some requests need, is no stage).</summary>
    [DbFact]
    public async Task TheRecruitmentFunnelNeverWidens()
    {
        var run = await (await S.As(DemoReports.Hr.Owner)).PostJson($"/api/reports/{await ReportId(DemoReports.Hr.Recruitment)}/run", new { });
        var counts = ByGroup(run);
        var stages = Codes(run["result"]!["stages"]);
        output.WriteLine(string.Join(" → ", stages.Select(s => $"{s} {counts.GetValueOrDefault(s)}")));
        Assert.Equal(DemoReports.Hr.RecruitmentStages, stages);
        Assert.DoesNotContain(DemoHr.Recruitment.CeoApproval, counts.Keys);
        for (var i = 1; i < stages.Count; i++)
            Assert.True(counts[stages[i]] <= counts[stages[i - 1]], $"«{stages[i]}» counts {counts[stages[i]]}, «{stages[i - 1]}» before it {counts[stages[i - 1]]}");
        Assert.Equal(await Db.Scalar<long>("""
            select count(*) from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @key
            """, new { key = DemoHr.RecruitmentKey }), counts[DemoHr.Recruitment.HrReview]);
        // ... and it narrows: an interview that hires nobody ends the request before the contract
        Assert.True(counts.GetValueOrDefault(DemoHr.Recruitment.Contract) < counts[DemoHr.Recruitment.Interview],
            $"«{DemoHr.Recruitment.Contract}» counts {counts.GetValueOrDefault(DemoHr.Recruitment.Contract)}, as many as «{DemoHr.Recruitment.Interview}»");
    }

    /// <summary>
    /// The tiles of work in progress count the samples that wait (docs/DEMO_FA.md «داشبوردها»): the HR dashboard's clearances
    /// «در جریان» the clearance whose finance is still open, beside the ended ones, and the documents dashboard's
    /// «امانت‌های بازنگشته» the file handed over and not yet back, beside the returned ones and all the requests.
    /// </summary>
    [DbFact]
    public async Task TheTilesOfWorkInProgressCountTheWaitingSamples()
    {
        JsonNode Tiles(JsonNode run, string title) =>
            run["widgets"]!.AsArray().Single(w => w!["report"]!["title"]!.GetValue<string>() == title)!["output"]!["result"]!["rows"]!.AsArray().Single()!;
        var hr = await (await S.As(DemoReports.Hr.Owner)).PostJson($"/api/dashboards/{await DashboardId(DemoReports.Hr.Dashboard)}/run", new { });
        var clearances = Tiles(hr, DemoReports.Hr.Clearances);
        var (active, completed) = await Db.One<(long, long)>("""
            select count(*) filter (where i.status = 'active'), count(*) filter (where i.status = 'completed')
            from bpm.instances i join bpm.processes p on p.id = i.process_id where p.key = @key
            """, new { key = DemoHr.ClearanceKey });
        Assert.True(active > 0 && completed > 0, $"clearances: {active} in progress, {completed} ended");
        Assert.Equal((active, completed), (Number(clearances["m0"]), Number(clearances["m1"])));

        var edms = await (await S.As(DemoReports.Edms.Owner)).PostJson($"/api/dashboards/{await DashboardId(DemoReports.Edms.Dashboard)}/run", new { });
        var loans = Tiles(edms, DemoReports.Edms.Loans);
        var (unreturned, returned, all) = await Db.One<(long, long, long)>("""
            select count(*) filter (where coalesce(r.data->>'handedOverOn', '') <> '' and coalesce(r.data->>'returnedOn', '') = ''),
                   count(*) filter (where coalesce(r.data->>'returnedOn', '') <> ''), count(*)
            from forms.records r join forms.forms f on f.id = r.form_id where f.key = @key and r.deleted_at is null and r.status <> 'draft'
            """, new { key = DemoEdms.LoanKey });
        Assert.True(unreturned > 0 && returned > 0, $"loans: {unreturned} out, {returned} back, of {all}");
        Assert.Equal((unreturned, returned, all), (Number(loans["m0"]), Number(loans["m1"]), Number(loans["m2"])));
    }

    /// <summary>
    /// «بینش‌های تازه» on the home (docs/DEMO_FA.md): the daily insights, made from the seeded history, show HR's team the
    /// bottleneck of the leave requests, the secretariat that of the incoming letters and the project office's head that of
    /// the risks — the administrator all three — each among the six the home's card lists; someone who monitors no process
    /// reads none.
    /// </summary>
    [DbFact]
    public async Task TheDailyInsightsShowEachHeadTheBottleneckOfAProcess()
    {
        using (var scope = demo.App.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<InsightsJob>().Handle(new JobContext
            {
                Id = Guid.NewGuid(), Kind = InsightsJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject { ["force"] = true }, Attempt = 1, MaxAttempts = 3,
                Services = scope.ServiceProvider,
            }, CancellationToken.None);
        async Task<List<JsonNode>> Home(string person)
        {
            var list = (await (await S.As(person)).GetJson("/api/analytics/insights?limit=6")).AsArray().Select(i => i!).ToList();
            output.WriteLine($"{person}: {string.Join(" | ", list.Select(i => $"{i["kind"]}: {i["title"]}"))}");
            return list;
        }
        foreach (var (person, process) in new[]
        {
            ("hr.head", DemoHr.Leave.Name), ("hr.expert", DemoHr.Leave.Name), ("sec.head", DemoEdms.Letter.Name), ("sec.archive", DemoEdms.Letter.Name),
            ("pmo.head", DemoPmo.Risk.Name),
        })
            Assert.Contains(await Home(person), i => i["kind"]!.GetValue<string>() == "bottleneck" && i["title"]!.GetValue<string>().Contains($"«{process}»"));
        var admin = await Home(DemoSeeder.AdminUsername);
        foreach (var process in new[] { DemoHr.Leave.Name, DemoEdms.Letter.Name, DemoPmo.Risk.Name })
            Assert.Contains(admin, i => i["kind"]!.GetValue<string>() == "bottleneck" && i["title"]!.GetValue<string>().Contains($"«{process}»"));
        Assert.Empty(await Home("dev.ghasemi"));
    }

    /// <summary>No series of the HR dashboard's charts is drawn empty: the daily leave requests by month have a series for each
    /// type there is, and only those.</summary>
    [DbFact]
    public async Task TheLeaveByMonthHasASeriesForEachTypeThereIs()
    {
        var run = await (await S.As(DemoReports.Hr.Owner)).PostJson($"/api/reports/{await ReportId(DemoReports.Hr.LeaveByMonth)}/run", new { });
        var empty = EmptySeries(run["result"]!);
        Assert.True(empty.Count == 0, $"«{DemoReports.Hr.LeaveByMonth}» draws empty series: {string.Join("، ", empty)}");
        var types = await Db.Query<string>("""
            select distinct r.data->>'leaveType' from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.deleted_at is null and r.status <> 'draft' and r.data->>'leaveType' <> 'hourly'
            """, new { key = DemoHr.LeaveKey });
        Assert.Equal(types.Order(), run["result"]!["rows"]!.AsArray().Select(r => r!["d1"]!.ToString()).Distinct().Order());
    }

    [DbFact]
    public async Task TheExampleAlertToldThePmoHeadInTheAppWithoutAnEmail()
    {
        Assert.Equal(1, await Db.Scalar<long>("""
            select count(*) from rpt.alerts a join rpt.reports r on r.id = a.report_id join iam.users u on u.id = a.created_by
            where a.title = @title and r.title = @report and u.username = @owner and a.enabled
            """, new { title = DemoReports.Pmo.Alert, report = DemoReports.Pmo.OpenRisks, owner = DemoReports.Pmo.Owner }));
        var told = await Eventually(() => Db.Scalar<Guid?>("""
            select n.id from core.notifications n join iam.users u on u.id = n.user_id
            where u.username = @owner and n.kind = 'report.alert' and n.title = @title
            """, new { owner = DemoReports.Pmo.Owner, title = "هشدار گزارش: " + DemoReports.Pmo.Alert }), "the alert's notification");
        // the demo has no mail server: its delivery sends nothing
        var delivered = await Eventually(() => Db.Scalar<string?>("""
            select result->>'email' from core.jobs where kind = 'notify.deliver' and payload->>'notificationId' = @id and status = 'done'
            """, new { id = told.ToString() }), "the notification's delivery");
        Assert.Equal("off", delivered);
        // nobody else is told, nor twice: the alert goes to the one who made it, checked once a day
        Assert.Equal(1, await Db.Scalar<long>("select count(*) from core.notifications where kind = 'report.alert' and title = @title",
            new { title = "هشدار گزارش: " + DemoReports.Pmo.Alert }));
    }

    /// <summary>
    /// «ریسک‌های باز» (and its alert, on the critical ones) counts a risk while its case runs: a critical risk counts from its
    /// start, stays counted when its closing review sends it back with a closing date written, and is no longer counted once
    /// the review closes it — without a closing date, which the close step does not require.
    /// </summary>
    [DbFact]
    public async Task ARiskIsOpenWhileItsCaseRunsWhateverItsClosingDate()
    {
        var report = await ReportId(DemoReports.Pmo.OpenRisks);
        async Task<(long Critical, long Open)> Counts()
        {
            // as the report reads the records now (a run's result is otherwise kept a minute)
            demo.App.Services.GetRequiredService<Raval.Modules.Reports.ReportCache>().Clear();
            var row = (await (await S.As(DemoReports.Pmo.Owner)).PostJson($"/api/reports/{report}/run", new { }))["result"]!["rows"]!.AsArray().Single()!;
            return (Number(row["m0"]), Number(row["m1"]));
        }
        var before = await Counts();
        Assert.True(before.Critical > 0, $"seeded critical open risks: {before}");
        var c = await S.Start("infra.head", DemoPmo.RiskKey, new
        {
            project = "PRJ-103", title = "قطع هم‌زمان هر دو مسیر شبکهٔ مرکز داده", category = "technical",
            description = "هر دو مسیر ارتباطی مرکز داده از یک کانال کابل می‌گذرند.", causes = "طراحی قدیمی کانال کابل",
            consequences = "قطع همهٔ سامانه‌های شعب",
        });
        Assert.Equal((before.Critical, before.Open + 1), await Counts());
        await S.Step(c, DemoPmo.Risk.Assessment, "pm.hosseini", data: new
        {
            probability = 4, impact = 4, riskOwner = await S.UserValue("infra.head"), strategy = "mitigate",
            responseActions = "مسیر دوم از کانال جداگانه کشیده شود.", deadline = DemoScenario.Day(20),
        });
        // 4 × 4 = 16: critical
        Assert.Equal((before.Critical + 1, before.Open + 1), await Counts());
        await S.Complete("legal.head", await S.ExpectQueue(c, DemoPmo.Risk.Committee, "it.deputy", "pmo.head", "fin.deputy", "legal.head"),
            data: new { committeeDecision = "approved", committeeNote = "مسیر دوم تصویب شد." });
        await S.Step(c, DemoPmo.Risk.Actions, "infra.head", data: new { actionsTaken = "مسیر دوم از کانال شمالی کشیده شد." });
        await S.Step(c, DemoPmo.Risk.Close, "pm.hosseini", "reject", new { monitoringNotes = "آزمون قطع مسیر انجام نشده است.", closedOn = DemoScenario.Day(0) },
            "آزمون قطع مسیر اول را انجام دهید.");
        Assert.Equal((before.Critical + 1, before.Open + 1), await Counts());
        await S.Step(c, DemoPmo.Risk.Actions, "infra.head", data: new { actionsTaken = "آزمون قطع مسیر اول بی‌وقفه گذشت." });
        // the review that closes it clears the date the earlier one wrote: closed without a closing date
        await S.Step(c, DemoPmo.Risk.Close, "pm.hosseini", "approve", new { monitoringNotes = "دو هفته پایش شد.", closedOn = (string?)null });
        await S.ExpectEnd(c, DemoPmo.Risk.Closed);
        Assert.Null(await Db.Scalar<string?>("""
            select r.data->>'closedOn' from forms.records r join bpm.instances i on i.record_id = r.id where i.number = @number
            """, new { number = c.Number }));
        Assert.Equal(before, await Counts());
    }

    // ============================================================================================ the day it is built and shown
    /// <summary>
    /// No tile, chart or alert of the demo hangs on the day the package is built or shown: seeded on 2 Farvardin by the
    /// engine's clock (its approved invoices are then dated in Esfand, the year before) and shown that day and half a year
    /// later, every report — the alert's too — draws what it draws with its period left out, and the approved invoices' tile
    /// counts every invoice whose voucher is registered.
    /// </summary>
    [DbFact]
    public async Task NoReportHangsOnTheDayThePackageIsBuiltOrShown()
    {
        var app = new TestApp();
        await app.InitializeAsync();
        try
        {
            // 2 Farvardin of the coming year, 10:00 in Tehran: ahead of the machine's clock, so nothing the engine plans
            // (a step's deadline) comes due while the demo is built
            var year = Jalali.Parts(DateTime.UtcNow).Year + 1;
            var built = Jalali.FromTehran(Jalali.ToGregorian(year, 1, 2).AddHours(10));
            var sp = app.Services;
            sp.GetRequiredService<ProcessClock>().Frozen = built;
            await DemoSeeder.Run(sp, new DemoSeedOptions(), CancellationToken.None);
            var db = app.Database.Db;

            var approved = (await db.Query<string>("""
                select r.data->>'invoiceDate' from forms.records r join forms.forms f on f.id = r.form_id
                where f.key = @key and r.deleted_at is null and r.status <> 'draft' and coalesce(r.data->>'voucherNumber', '') <> ''
                """, new { key = DemoPmo.InvoiceKey })).ToList();
            Assert.Contains(approved, date => Jalali.ToJalali(DateTime.Parse(date, System.Globalization.CultureInfo.InvariantCulture)).Year < year);

            var reports = await db.Query<(Guid Id, string Title, string Spec, Guid Owner)>(
                "select id, title, spec::text, created_by from rpt.reports where deleted_at is null order by title, id");
            Assert.Equal(DemoReports.Hr.Reports.Concat(DemoReports.Pmo.Reports).Concat(DemoReports.Edms.Reports).Order(StringComparer.Ordinal),
                reports.Select(r => r.Title).Order(StringComparer.Ordinal));
            var alerted = await db.Query<Guid>("select report_id from rpt.alerts");
            Assert.NotEmpty(alerted);
            Assert.All(alerted, id => Assert.Contains(id, reports.Select(r => r.Id)));

            var engine = sp.GetRequiredService<ReportEngine>();
            foreach (var shown in new[] { built, built.AddDays(183) })
                foreach (var (_, title, text, owner) in reports)
                {
                    var spec = QuerySpec.From(JsonNode.Parse(text))!;
                    var whole = spec.Clone();
                    whole.TimeRange = null;
                    var person = await db.Query<(string Username, string DisplayName, Guid? OrgUnitId, bool IsSystemAdmin)>(
                        "select username::text, display_name, org_unit_id, is_system_admin from iam.users where id = @owner", new { owner });
                    var (username, name, unit, admin) = person.Single();
                    ScopeContext Shown() => new(UserContext.For(new SessionUser(owner, username, name, unit, admin, true, false, "test")),
                        sp.GetRequiredService<AccessService>(), db)
                    {
                        Documents = sp.GetRequiredService<DocAccess>(), Records = sp.GetRequiredService<RecordSecurity>(), NowUtc = shown,
                    };
                    var result = await engine.Run(Shown(), spec);
                    var drawn = Drawn(result);
                    var all = Drawn(await engine.Run(Shown(), whole));
                    output.WriteLine($"{Jalali.Format(shown)} «{title}»: {drawn.Count} of {all.Count} rows drawn");
                    Assert.True(all.SequenceEqual(drawn), $"«{title}» shown on {Jalali.Format(shown)} draws {drawn.Count} of its {all.Count} rows: "
                        + string.Join(" | ", all.Except(drawn)));
                    if (title == DemoReports.Pmo.ApprovedInvoices)
                        Assert.Equal(approved.Count, (long)(ReportEngine.Num(result.Rows.Single()["m1"]) ?? 0));
                }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    // ============================================================================================ colours
    /// <summary>
    /// The series and values that mean something wear the colour of what they mean: the risks' levels (critical an error, high a
    /// warning, the calmer two calm), the contractors' invoices (paid done, under way calm, rejected an error), the projects by
    /// their status, the letters by their case's and the documents published — each colour given to a measure that says so and
    /// to a value the report groups by; the risks' file draws the levels in them, not in the palette's slots.
    /// </summary>
    [DbFact]
    public async Task TheSeriesThatMeanSomethingWearTheColoursOfWhatTheyMean()
    {
        var pmo = await S.As(DemoReports.Pmo.Owner);
        async Task<JsonNode> Saved(HttpClient client, string title) => await client.GetJson($"/api/reports/{await ReportId(title)}");
        static List<string> Labels(JsonNode report) => [.. report["spec"]!["measures"]!.AsArray().Select(m => m!["label"]!.GetValue<string>())];
        static Dictionary<string, string> Tokens(JsonNode? map) =>
            map?.AsObject().ToDictionary(x => x.Key, x => x.Value!.GetValue<string>()) ?? [];

        var risks = await Saved(pmo, DemoReports.Pmo.RisksByCategory);
        Assert.Equal(["بحرانی", "بالا", "متوسط", "کم"], Labels(risks));
        Assert.Equal(new() { ["m0"] = "error", ["m1"] = "warning", ["m2"] = "info", ["m3"] = "neutral" }, Tokens(risks["visual"]!["colors"]));
        var invoices = await Saved(pmo, DemoReports.Pmo.InvoicesByContractor);
        Assert.Equal(["پرداخت‌شده", "در جریان", "ردشده"], Labels(invoices));
        Assert.Equal(new() { ["m0"] = "success", ["m1"] = "info", ["m2"] = "error" }, Tokens(invoices["visual"]!["colors"]));

        // a value's colour is of a value the report groups by: the projects' statuses, the letters' case statuses; a run gives
        // those of the values it draws
        var projectColors = await StoredValueColors(DemoReports.Pmo.ProjectsByStatus);
        Assert.Equal(new()
        {
            [DemoPmo.Projects.Proposed] = "neutral", [DemoPmo.Projects.Active] = "info", [DemoPmo.Projects.OnHold] = "warning", [DemoPmo.Projects.Closed] = "success",
        }, projectColors);
        var projects = await pmo.PostJson($"/api/reports/{await ReportId(DemoReports.Pmo.ProjectsByStatus)}/run", new { });
        var statuses = ByGroup(projects).Keys;
        Assert.Contains(DemoPmo.Projects.Active, statuses);
        Assert.Subset(projectColors.Keys.ToHashSet(), statuses.ToHashSet());
        Assert.Equal(statuses.Order(), Tokens(projects["extra"]!["visual"]!["categoryColors"]).Keys.Order());

        var edms = await S.As(DemoReports.Edms.Owner);
        var caseColors = await StoredValueColors(DemoReports.Edms.LettersByUnit);
        Assert.Equal(new() { ["active"] = "info", ["suspended"] = "warning", ["completed"] = "success", ["cancelled"] = "neutral", ["failed"] = "error" }, caseColors);
        var run = await edms.PostJson($"/api/reports/{await ReportId(DemoReports.Edms.LettersByUnit)}/run", new { });
        var drawn = run["result"]!["rows"]!.AsArray().Select(r => r!["d1"]?.ToString()).OfType<string>().ToHashSet();
        Assert.Contains("active", drawn);
        Assert.Subset(caseColors.Keys.ToHashSet(), drawn);
        Assert.Equal(drawn.Order(), Tokens(run["extra"]!["visual"]!["categoryColors"]).Keys.Order());
        var approvals = await Saved(edms, DemoReports.Edms.ApprovalsByType);
        Assert.Equal("منتشرشده", Labels(approvals)[1]);
        Assert.Equal(new() { ["m1"] = "success" }, Tokens(approvals["visual"]!["colors"]));

        // the dashboard's widget carries them, and the risks' file draws the levels in them, none in the palette's first slots
        var dashboard = await pmo.PostJson($"/api/dashboards/{await DashboardId(DemoReports.Pmo.Dashboard)}/run", new { });
        var widget = dashboard["widgets"]!.AsArray().First(w => w!["report"]?["title"]?.GetValue<string>() == DemoReports.Pmo.RisksByCategory)!;
        Assert.Equal("error", widget["report"]!["visual"]!["colors"]!["m0"]!.GetValue<string>());
        var file = await pmo.GetAsync($"/api/reports/{await ReportId(DemoReports.Pmo.RisksByCategory)}/pdf");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        using var pdf = PdfReader.Open(await file.Content.ReadAsByteArrayAsync());
        int Filled(string hex) => pdf.GetPages().Sum(page => PdfText.Filled(page, hex).Count);
        foreach (var token in new[] { "#dc3c3d", "#fbb315", "#1b64be", "#8c8c8c" }) Assert.True(Filled(token) > 0, $"no fill of {token}");
        foreach (var slot in new[] { "#257de0", "#f47230", "#00b894", "#f2a600" }) Assert.Equal(0, Filled(slot));
    }

    /// <summary>
    /// The HR dashboard's two charts of the types of leave give each type the same colour — chosen for the type, not the slot
    /// each chart happens to give it (the donut's third slot, the stacked chart's second: «استعلاجی» green beside orange).
    /// </summary>
    [DbFact]
    public async Task EachTypeOfLeaveWearsOneColourOnTheHrDashboard()
    {
        var hr = await S.As(DemoReports.Hr.Owner);
        var byType = await StoredValueColors(DemoReports.Hr.LeaveByType);
        Assert.Equal(byType, await StoredValueColors(DemoReports.Hr.LeaveByMonth));
        Assert.Equal(byType.Count, byType.Values.Distinct().Count());

        // every type the two charts draw has its colour
        var drawn = ByGroup(await hr.PostJson($"/api/reports/{await ReportId(DemoReports.Hr.LeaveByType)}/run", new { })).Keys.ToHashSet();
        var byMonth = await hr.PostJson($"/api/reports/{await ReportId(DemoReports.Hr.LeaveByMonth)}/run", new { });
        drawn.UnionWith(byMonth["result"]!["rows"]!.AsArray().Select(r => r!["d1"]?.ToString()).OfType<string>());
        Assert.True(drawn.Count >= 3, $"leave types drawn: {string.Join(", ", drawn)}");
        Assert.Subset(byType.Keys.ToHashSet(), drawn);
    }

    // ============================================================================================ helpers
    /// <summary>The leave requests by type: all, those <paramref name="ownedBy"/> owns, or those made in the unit of
    /// <paramref name="unitOf"/> and the units under it.</summary>
    private async Task<Dictionary<string, long>> LeaveTypes(string? ownedBy, string? unitOf = null) =>
        (await Db.Query<(string Type, long Count)>($"""
            select r.data->>'leaveType', count(*) from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.deleted_at is null and r.status <> 'draft'
              and (@owner::text is null or r.owner_id = (select id from iam.users where username = @owner)) and {InUnitOf}
            group by 1
            """, new { key = DemoHr.LeaveKey, owner = ownedBy, unitOf })).ToDictionary(x => x.Type, x => x.Count);

    /// <summary>The leave requests by the unit they were made in (its id), of <paramref name="unitOf"/>'s unit and the units
    /// under it, or all.</summary>
    private async Task<Dictionary<string, long>> LeaveUnits(string? unitOf) =>
        (await Db.Query<(string Unit, long Count)>($"""
            select r.org_unit_id::text, count(*) from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.deleted_at is null and r.status <> 'draft' and {InUnitOf}
            group by 1
            """, new { key = DemoHr.LeaveKey, unitOf })).ToDictionary(x => x.Unit, x => x.Count);

    /// <summary>The HR dashboard's leave tiles as the database has them: the requests, those registered in attendance, the
    /// average days of a daily leave and the registered days — all, or of <paramref name="unitOf"/>'s unit and those under it.</summary>
    private async Task<(long Count, long Registered, double? AvgDays, double RegisteredDays)> LeaveAtAGlance(string? unitOf) =>
        await Db.One<(long, long, double?, double)>($"""
            select count(*), count(*) filter (where (r.data->>'attendanceRegistered')::boolean),
                   (avg((r.data->>'days')::numeric) filter (where r.data->>'leaveType' <> 'hourly'))::float8,
                   coalesce(sum((r.data->>'days')::numeric) filter (where (r.data->>'attendanceRegistered')::boolean), 0)::float8
            from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.deleted_at is null and r.status <> 'draft' and {InUnitOf}
            """, new { key = DemoHr.LeaveKey, unitOf });

    /// <summary>A record made in the unit of the person @unitOf or a unit under it (any record when it is null).</summary>
    private const string InUnitOf = """
        (@unitOf::text is null or exists (select 1 from iam.org_units ou where ou.id = r.org_unit_id
           and (select org_unit_id from iam.users where username = @unitOf) = any(ou.path)))
        """;

    /// <summary>A one-grouping report's first measure by its groups' values.</summary>
    /// <summary>The rows a chart of the result draws (those with a value), each as its JSON, in one order.</summary>
    private static List<string> Drawn(QueryResult result) =>
    [
        .. result.Rows.Where(row => result.Measures.Any(m => (ReportEngine.Num(row[m.Key]) ?? 0) != 0))
            .Select(row => row.ToJsonString()).Order(StringComparer.Ordinal),
    ];

    /// <summary>The series a chart of the result would draw with nothing in them: with two groupings each value of the second
    /// (one measure), with one each measure.</summary>
    private static List<string> EmptySeries(JsonNode result)
    {
        var columns = result["columns"]!.AsArray();
        var dims = columns.Where(c => c!["role"]!.ToString() == "dimension").Select(c => c!["key"]!.ToString()).ToList();
        var measures = columns.Where(c => c!["role"]!.ToString() == "measure").ToList();
        var rows = result["rows"]!.AsArray();
        if (dims.Count >= 2)
            return [.. rows.GroupBy(r => r![dims[1] + "Label"]?.ToString() ?? r![dims[1]]?.ToString() ?? "")
                .Where(g => g.Sum(r => Number(r![measures[0]!["key"]!.ToString()])) == 0).Select(g => g.Key)];
        return [.. measures.Where(m => rows.All(r => Number(r![m!["key"]!.ToString()]) == 0)).Select(m => m!["label"]!.ToString())];
    }

    private static Dictionary<string, long> ByGroup(JsonNode run) =>
        run["result"]!["rows"]!.AsArray().ToDictionary(r => r!["d0"]!.ToString(), r => Number(r!["m0"]));

    private static long Number(JsonNode? n) => n is null ? 0 : (long)Math.Round(n.GetValue<double>());

    private static List<string> Titles(JsonNode list) => [.. list.AsArray().Select(x => x!["title"]!.GetValue<string>())];

    private static List<string> Codes(JsonNode? list) => [.. (list?.AsArray() ?? []).Select(x => x!.GetValue<string>())];

    private static StringContent JsonContent() => new("{}", System.Text.Encoding.UTF8, "application/json");

    private async Task<Guid> DashboardId(string title) =>
        await Db.Scalar<Guid?>("select id from rpt.dashboards where title = @title and deleted_at is null", new { title })
        ?? throw new Xunit.Sdk.XunitException($"no dashboard «{title}»");

    /// <summary>The colours a saved report gives values, as saved: a viewer gets with a run those of the values their result
    /// shows them (Visuals.ForResult), and a report's description none.</summary>
    private async Task<Dictionary<string, string>> StoredValueColors(string title) =>
        JsonNode.Parse(await Db.Scalar<string>("select coalesce(visual->'categoryColors', '{}')::text from rpt.reports where id = @id", new { id = await ReportId(title) }) ?? "{}")!
            .AsObject().ToDictionary(x => x.Key, x => x.Value!.GetValue<string>());

    private async Task<Guid> ReportId(string title) =>
        await Db.Scalar<Guid?>("select id from rpt.reports where title = @title and deleted_at is null", new { title })
        ?? throw new Xunit.Sdk.XunitException($"no report «{title}»");

    private async Task<Guid> WorkspaceId(string key) =>
        await Db.Scalar<Guid?>("select id from core.workspaces where key = @key", new { key })
        ?? throw new Xunit.Sdk.XunitException($"no workspace «{key}»");

    /// <summary>Waits (a minute at most) for a background job's effect.</summary>
    private static async Task<T> Eventually<T>(Func<Task<T?>> read, string what) where T : class
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (await read() is { } value) return value;
            if (watch.Elapsed > TimeSpan.FromMinutes(1)) throw new Xunit.Sdk.XunitException($"{what} did not come within a minute");
            await Task.Delay(200);
        }
    }

    private static async Task<T> Eventually<T>(Func<Task<T?>> read, string what) where T : struct
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (await read() is { } value) return value;
            if (watch.Elapsed > TimeSpan.FromMinutes(1)) throw new Xunit.Sdk.XunitException($"{what} did not come within a minute");
            await Task.Delay(200);
        }
    }
}
