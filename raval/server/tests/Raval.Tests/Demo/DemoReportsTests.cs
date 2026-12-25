using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;

namespace Raval.Tests.Demo;

/// <summary>
/// The demo's dashboards (<see cref="DemoReports"/>, docs/DEMO_FA.md «داشبوردها») on a seeded TestApp, over HTTP as the people
/// themselves: each dashboard and every report on it runs for its owner and for a reader who reads its data — every widget
/// answers, with rows — and is listed in its workspace's «گزارش‌ها» tab; someone outside the readers neither finds nor runs
/// any of them; a reader outside the team sees only the rows their permissions give them; the leave requests by type are
/// the seeded records; and the example alert told pmo.head in the app, without an e-mail.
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

        // every invoice, its Sheba masked
        var invoices = await Db.Scalar<Guid>("select id from forms.forms where key = @key and deleted_at is null", new { key = DemoPmo.InvoiceKey });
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
        // ... a manager outside it (a reader of the dashboard) only their own requests, as the form's permissions give them
        foreach (var manager in new[] { "dev.head", "pmo.head" })
        {
            var own = ByGroup(await (await S.As(manager)).PostJson($"/api/reports/{report}/run", new { }));
            Assert.Equal(await LeaveTypes(manager), own);
            Assert.True(own.Values.Sum() < all.Values.Sum(), $"{manager} counts {own.Values.Sum()} of {all.Values.Sum()} leave requests");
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

    // ============================================================================================ helpers
    /// <summary>The leave requests per type of the seeded records — of one person's own, or all.</summary>
    private async Task<Dictionary<string, long>> LeaveTypes(string? ownedBy) =>
        (await Db.Query<(string Type, long Count)>("""
            select r.data->>'leaveType', count(*) from forms.records r join forms.forms f on f.id = r.form_id
            where f.key = @key and r.deleted_at is null and r.status <> 'draft'
              and (@owner::text is null or r.owner_id = (select id from iam.users where username = @owner))
            group by 1
            """, new { key = DemoHr.LeaveKey, owner = ownedBy })).ToDictionary(x => x.Type, x => x.Count);

    /// <summary>A one-grouping report's first measure by its groups' values.</summary>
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
