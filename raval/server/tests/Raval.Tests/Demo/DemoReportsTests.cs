using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;
using Xunit.Abstractions;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Demo;

/// <summary>
/// The demo's dashboards (<see cref="DemoReports"/>, docs/DEMO_FA.md «داشبوردها») on a seeded TestApp, over HTTP as the people
/// themselves: each dashboard and every report on it runs for its owner and for a reader who reads its data — every widget
/// answers, with rows — and is listed in its workspace's «گزارش‌ها» tab; someone outside the readers neither finds nor runs
/// any of them; a reader outside the team sees only the rows their permissions give them; the leave requests by type are
/// the seeded records; the example alert told pmo.head in the app, without an e-mail; and the series that mean something wear
/// the colours of what they mean.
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

        // a value's colour is of a value the report groups by: the projects' statuses, the letters' case statuses
        var projects = await Saved(pmo, DemoReports.Pmo.ProjectsByStatus);
        Assert.Equal(new()
        {
            [DemoPmo.Projects.Proposed] = "neutral", [DemoPmo.Projects.Active] = "info", [DemoPmo.Projects.OnHold] = "warning", [DemoPmo.Projects.Closed] = "success",
        }, Tokens(projects["visual"]!["categoryColors"]));
        var statuses = ByGroup(await pmo.PostJson($"/api/reports/{await ReportId(DemoReports.Pmo.ProjectsByStatus)}/run", new { })).Keys;
        Assert.Contains(DemoPmo.Projects.Active, statuses);
        Assert.Subset(Tokens(projects["visual"]!["categoryColors"]).Keys.ToHashSet(), statuses.ToHashSet());

        var edms = await S.As(DemoReports.Edms.Owner);
        var letters = await Saved(edms, DemoReports.Edms.LettersByUnit);
        var caseColors = Tokens(letters["visual"]!["categoryColors"]);
        Assert.Equal(new() { ["active"] = "info", ["suspended"] = "warning", ["completed"] = "success", ["cancelled"] = "neutral", ["failed"] = "error" }, caseColors);
        var run = await edms.PostJson($"/api/reports/{await ReportId(DemoReports.Edms.LettersByUnit)}/run", new { });
        var drawn = run["result"]!["rows"]!.AsArray().Select(r => r!["d1"]?.ToString()).OfType<string>().ToHashSet();
        Assert.Contains("active", drawn);
        Assert.Subset(caseColors.Keys.ToHashSet(), drawn);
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
