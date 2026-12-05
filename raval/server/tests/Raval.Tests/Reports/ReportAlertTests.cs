using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>The rule of a data alert on results made by hand: what holds, for what, and how it is told.</summary>
public class AlertRuleTests
{
    private static ResultColumn Measure(string format = "integer", string label = "تعداد درخواست") =>
        new() { Key = "m0", Label = label, Role = "measure", Type = "number", Agg = "count", Format = format };

    private static QueryResult Total(double value, double? change = null, string format = "integer", PeriodInfo? compare = null)
    {
        var row = new JsonObject { ["m0"] = value, ["m0Prev"] = change is null ? null : value / (1 + change.Value), ["m0Change"] = change };
        return new QueryResult { Columns = [Measure(format)], Rows = [row], Totals = (JsonObject)row.DeepClone(), ComparePeriod = compare };
    }

    private static QueryResult ByBranch(params (string Key, string Label, double Value, bool Other)[] rows) => new()
    {
        Columns = [new ResultColumn { Key = "d0", Label = "شعبه", Role = "dimension", Type = "select", Field = "branch" }, Measure()],
        Rows = [.. rows.Select(r => new JsonObject { ["d0"] = r.Key, ["d0Label"] = r.Label, ["m0"] = r.Value, ["isOther"] = r.Other ? true : null })],
        Totals = new JsonObject { ["m0"] = rows.Sum(r => r.Value) },
    };

    private static JsonObject When(string op, double value, string on = "total") => new() { ["measure"] = "m0", ["op"] = op, ["value"] = value, ["on"] = on };

    [Theory]
    [InlineData("gt", 20, true)]
    [InlineData("gt", 23, false)]
    [InlineData("gte", 23, true)]
    [InlineData("lt", 25, true)]
    [InlineData("lte", 22, false)]
    public void ThresholdsAreOfTheTotal(string op, double value, bool holds)
    {
        var outcome = AlertRule.Evaluate(When(op, value), Total(23));
        Assert.Null(outcome.Problem);
        Assert.Equal(holds, outcome.Holds);
        Assert.Equal(23, outcome.Value);
        Assert.Equal(holds ? 1 : 0, outcome.Matches.Count);
    }

    [Fact]
    public void ChangesAreAgainstTheComparedPeriod()
    {
        var down = Total(65, -0.35);
        Assert.True(AlertRule.Evaluate(When("fall", 0.3), down).Holds);
        Assert.False(AlertRule.Evaluate(When("fall", 0.4), down).Holds);
        Assert.False(AlertRule.Evaluate(When("rise", 0.3), down).Holds);
        Assert.True(AlertRule.Evaluate(When("rise", 0.1), Total(110, 0.1)).Holds);
        // no previous value (none, or zero): no change to cross
        Assert.False(AlertRule.Evaluate(When("rise", 0.01), Total(5)).Holds);
        Assert.False(AlertRule.Evaluate(When("fall", 0.01), Total(5)).Holds);
    }

    [Fact]
    public void EachRowIsEveryGroupButTheRest()
    {
        var r = ByBranch(("tehran", "تهران", 23, false), ("isfahan", "اصفهان", 25, false), ("mashhad", "مشهد", 4, false), ("", "سایر", 40, true));
        var outcome = AlertRule.Evaluate(When("gt", 22, "any"), r);
        Assert.True(outcome.Holds);
        Assert.Equal(["تهران", "اصفهان"], outcome.Matches.Select(m => m.Label));
        Assert.Equal(92, outcome.Value); // the total, kept as what the person last saw
        Assert.Equal("تعداد درخواست — تهران: ۲۳، اصفهان: ۲۵", AlertRule.Message(When("gt", 22, "any"), r, outcome));
        // the total alone is something else
        Assert.False(AlertRule.Evaluate(When("lt", 50), r).Holds);
    }

    [Fact]
    public void TextsSayTheValuesInTheMeasuresUnits()
    {
        var m = Measure();
        Assert.Equal("تعداد درخواست بیشتر از ۲۰", AlertRule.Describe(When("gt", 20), m));
        Assert.Equal("تعداد درخواست ۲۰ یا کمتر (در هر ردیف)", AlertRule.Describe(When("lte", 20, "any"), m));
        Assert.Equal("تعداد درخواست دست‌کم ۳۰٪ کاهش نسبت به دورهٔ قبل", AlertRule.Describe(When("fall", 0.3), m));
        Assert.Equal("تعداد درخواست دست‌کم ۵٪ افزایش نسبت به سال قبل", AlertRule.Describe(When("rise", 0.05), m, "previous_year"));
        Assert.Equal("مبلغ بیشتر از ۱۲٫۵ میلیارد ریال", AlertRule.Describe(When("gt", 12.5e9), Measure("currency", "مبلغ")));
        Assert.Equal("درصد تأیید ۹۵٪ یا بیشتر", AlertRule.Describe(When("gte", 0.95), Measure("percent", "درصد تأیید")));

        var fall = When("fall", 0.3);
        var down = Total(65, -0.35, compare: new PeriodInfo(DateTime.UtcNow.AddMonths(-1), DateTime.UtcNow, "ماه قبل"));
        Assert.Equal("تعداد درخواست: ۶۵ (۳۵٪ کاهش) در مقایسه با ماه قبل", AlertRule.Message(fall, down, AlertRule.Evaluate(fall, down)));
        Assert.Equal("روزی یک بار", AlertRule.Every(1440));
        Assert.Equal("هر ۴ ساعت", AlertRule.Every(240));
    }

    [Fact]
    public void ReportsThatCannotBeCheckedAreRefused()
    {
        var now = DateTime.UtcNow;
        var count = new QuerySpec { Dataset = "form:loan", Measures = [new MeasureSpec { Agg = "count" }] };
        Assert.Equal("measure", AlertRule.Problem(count, new JsonObject { ["measure"] = "m1", ["op"] = "gt", ["value"] = 1 }, now)?.Field);
        // a change needs a period to compare with
        Assert.Equal("op", AlertRule.Problem(count, When("rise", 0.2), now)?.Field);
        var thisMonth = count.Clone();
        thisMonth.TimeRange = new TimeRangeSpec { Preset = "this_month" };
        Assert.Null(AlertRule.Problem(thisMonth, When("rise", 0.2), now));
        // «each row» is of categories, not of a trend nor of a report without groupings
        Assert.Equal("on", AlertRule.Problem(count, When("gt", 1, "any"), now)?.Field);
        var trend = count.Clone();
        trend.Dimensions = [new DimensionSpec { Field = "createdAt", Bucket = "jalali_month" }];
        Assert.Equal("on", AlertRule.Problem(trend, When("gt", 1, "any"), now)?.Field);
        var byBranch = count.Clone();
        byBranch.Dimensions = [new DimensionSpec { Field = "branch" }];
        Assert.Null(AlertRule.Problem(byBranch, When("gt", 1, "any"), now));

        var e = Assert.Throws<ApiException>(() => AlertRule.Check(count, new AlertInput(null, "m0", "between", null, "middle", null, 7, 1, null), now));
        Assert.Equal(422, e.Status);
        Assert.Equal(["cooldownMinutes", "everyMinutes", "on", "op", "value"], e.Errors!.Keys.Order());
        Assert.Throws<ApiException>(() => AlertRule.Check(thisMonth, new AlertInput(null, "m0", "fall", 0, null, null, null, null, null), now));
        var (condition, every, cooldown) = AlertRule.Check(thisMonth, new AlertInput(null, "m0", "fall", 0.3, null, null, null, null, null), now);
        Assert.Equal("total", condition.Str("on"));
        Assert.Equal((60, 1440), (every, cooldown));
        // a change is compared with the previous period unless the report compares with the previous year
        Assert.Equal("previous_period", AlertRule.SpecFor(thisMonth, condition).Compare);
        var lastYear = thisMonth.Clone();
        lastYear.Compare = "previous_year";
        Assert.Equal("previous_year", AlertRule.SpecFor(lastYear, condition).Compare);
        Assert.Null(AlertRule.SpecFor(count, When("gt", 1)).Compare);
    }
}

/// <summary>Data alerts end to end: who may set them, the check as each recipient, the cooldown, a report's edits and an
/// archived workspace.</summary>
public class ReportAlertTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private Raval.Core.Data.Db Db => fx.App.Database.Db;

    private async Task<string> Report(HttpClient c, string title, object spec) =>
        (await c.PostJson("/api/reports", new { workspaceId = S.Workspace, title, spec }))["id"]!.ToString();

    private static object Count(object? timeRange = null, object[]? dimensions = null) => new
    {
        dataset = ReportSeed.Dataset, dimensions = dimensions ?? [], measures = new[] { new { agg = "count" } }, timeRange,
    };

    private async Task<JsonObject> Check(string alertId)
    {
        using var scope = fx.App.Services.CreateScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<AlertCheckJob>().Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = AlertCheckJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject { ["alertId"] = alertId },
            Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
        }, CancellationToken.None);
        return outcome.Result!.AsObject();
    }

    private async Task<List<(string Title, string Body, string Data)>> Told(Guid user, string alertId) =>
        (await Db.Query<(string, string, string)>("""
            select title, body, data::text from core.notifications where user_id = @user and kind = 'report.alert' and data->>'alertId' = @alertId order by created_at
            """, new { user, alertId })).ToList();

    private Task<double?> Seen(string alertId, Guid user) =>
        Db.Scalar<double?>("select last_value from rpt.alert_states where alert_id = @a::uuid and user_id = @user", new { a = alertId, user });

    [DbFact]
    public async Task AlertsAreCheckedAsEachRecipientAndToldOncePerCooldown()
    {
        var analyst = await fx.Client("rpt_analyst");
        var all = S.Records.Count(x => !x.Shared);
        var tehran = S.Records.Count(x => !x.Shared && x.Branch == "tehran");
        Assert.InRange(tehran, 1, all - 1);
        var report = await Report(analyst, "تعداد درخواست‌های وام", Count());
        // above what the Tehran reader can see: it holds for the analyst (every branch) and not for them (their branch)
        var id = (await analyst.PostJson($"/api/reports/{report}/alerts", new
        {
            title = "درخواست‌های زیاد", measure = "m0", op = "gt", value = tehran, cooldownMinutes = 60,
            recipients = new object[]
            {
                new { type = "user", id = S.Analyst, name = "تحلیلگر" }, new { type = "user", id = S.TehranReader, name = "خواننده تهران" },
                new { type = "user", id = S.Nobody, name = "بدون دسترسی" },
            },
        }))["id"]!.ToString();

        var first = await Check(id);
        var told = await Told(S.Analyst, id);
        var one = Assert.Single(told);
        Assert.Equal("هشدار گزارش: درخواست‌های زیاد", one.Title);
        Assert.Contains($": {Fmt.Value(all, "integer", null)}", one.Body);
        Assert.Contains($"شرط: تعداد درخواست وام بیشتر از {Fmt.Value(tehran, "integer", null)}", one.Body);
        Assert.Contains(report, one.Data);
        // each saw their own number; nobody without the report is checked at all
        Assert.Equal(all, await Seen(id, S.Analyst));
        Assert.Equal(tehran, await Seen(id, S.TehranReader));
        Assert.Null(await Seen(id, S.Nobody));
        Assert.Empty(await Told(S.TehranReader, id));
        Assert.Empty(await Told(S.Nobody, id));
        Assert.Equal(1, first["refused"]!.GetValue<int>());
        Assert.Equal(1, first["holding"]!.GetValue<int>());

        // within the cooldown it is not told again; once it is over, it is
        await Check(id);
        Assert.Single(await Told(S.Analyst, id));
        await Db.Exec("update rpt.alert_states set last_fired_at = last_fired_at - interval '61 minutes' where alert_id = @a::uuid", new { a = id });
        await Check(id);
        Assert.Equal(2, (await Told(S.Analyst, id)).Count);
        Assert.Empty(await Told(S.TehranReader, id));
        Assert.Equal(2L, await Db.Scalar<long>("""
            select count(*) from core.audit_log where action = 'report.alert_sent' and object_id = @report and actor_id = @analyst
            """, new { report, analyst = S.Analyst }));

        var listed = (await analyst.GetJson($"/api/reports/{report}/alerts")).AsArray().Single()!;
        Assert.Equal("fired", listed["lastStatus"]!.ToString());
        Assert.Contains("۱", listed["lastError"]!.ToString()); // one recipient may not open the report
        Assert.True(listed["firing"]!.GetValue<bool>());
        Assert.Equal("هر ساعت", listed["every"]!.ToString());

        // the reports tick queues a due check whose job went missing
        await Db.Exec("delete from core.jobs where kind = 'reports.alert.check' and payload->>'alertId' = @id", new { id });
        await Db.Exec("update rpt.alerts set next_check_at = now() - interval '1 minute' where id = @id::uuid", new { id });
        using (var scope = fx.App.Services.CreateScope())
        {
            var tick = await scope.ServiceProvider.GetRequiredService<ScheduleTickJob>().Handle(new JobContext
            {
                Id = Guid.NewGuid(), Kind = ScheduleTickJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject(), Attempt = 1, MaxAttempts = 3,
                Services = scope.ServiceProvider,
            }, CancellationToken.None);
            Assert.True(tick.Result!["alerts"]!.GetValue<int>() >= 1);
        }
        Assert.True(await Db.Scalar<bool>("select exists (select 1 from core.jobs where kind = 'reports.alert.check' and payload->>'alertId' = @id)", new { id }));
    }

    [DbFact]
    public async Task ChangesAreComparedWithThePreviousPeriodAsTheRecipientSeesIt()
    {
        var analyst = await fx.Client("rpt_analyst");
        // the seed has a record every 47 hours over almost a year: the last 200 days hold about a third more than the 200 before
        var report = await Report(analyst, "درخواست‌های ۲۰۰ روز", Count(new { preset = "last_n", last = 200, unit = "day" }));
        object Alert(string op, double value) => new { measure = "m0", op, value, recipients = new[] { new { type = "user", id = S.Analyst } } };
        var rise = (await analyst.PostJson($"/api/reports/{report}/alerts", Alert("rise", 0.2)))["id"]!.ToString();
        var fall = (await analyst.PostJson($"/api/reports/{report}/alerts", Alert("fall", 0.2)))["id"]!.ToString();
        await Check(rise);
        await Check(fall);
        var told = Assert.Single(await Told(S.Analyst, rise));
        Assert.Contains("افزایش)", told.Body);
        Assert.Contains("در مقایسه با", told.Body);
        Assert.Contains("شرط: تعداد درخواست وام دست‌کم ۲۰٪ افزایش نسبت به دورهٔ قبل", told.Body);
        Assert.Empty(await Told(S.Analyst, fall));

        // a change needs a report with a period
        var plain = await Report(analyst, "همهٔ درخواست‌ها", Count());
        var refused = await analyst.PostAsJsonAsync($"/api/reports/{plain}/alerts", Alert("fall", 0.3));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("بازهٔ زمانی", await refused.Content.ReadAsStringAsync());

        // each row of a report by branch: the branches past the line
        var byBranch = await Report(analyst, "درخواست‌ها به تفکیک شعبه", Count(dimensions: [new { field = "branch" }]));
        var tehran = S.Records.Count(x => !x.Shared && x.Branch == "tehran");
        var rows = (await analyst.PostJson($"/api/reports/{byBranch}/alerts", new
        {
            measure = "m0", op = "gte", value = tehran, on = "any", recipients = new[] { new { type = "user", id = S.Analyst } },
        }))["id"]!.ToString();
        await Check(rows);
        var each = Assert.Single(await Told(S.Analyst, rows));
        Assert.Contains($"تهران: {Fmt.Value(tehran, "integer", null)}", each.Body);
        Assert.DoesNotContain("مشهد", each.Body);
    }

    [DbFact]
    public async Task PeopleSetAlertsForThemselvesAndManagersForOthers()
    {
        var analyst = await fx.Client("rpt_analyst");
        var reader = await fx.Client("rpt_tehran");
        var nobody = await fx.Client("rpt_nobody");
        var report = await Report(analyst, "گزارش برای هشدار شخصی", Count());
        var managed = (await analyst.PostJson($"/api/reports/{report}/alerts", new { measure = "m0", op = "gt", value = 1_000_000 }))["id"]!.ToString();

        // the Tehran reader opens the report: they may set one for themself (nobody named = themself)
        var own = (await reader.PostJson($"/api/reports/{report}/alerts", new { measure = "m0", op = "lt", value = 5 }))["id"]!.ToString();
        var mine = (await reader.GetJson($"/api/reports/{report}/alerts")).AsArray();
        var listed = Assert.Single(mine)!;
        Assert.Equal(own, listed["id"]!.ToString());
        Assert.True(listed["mine"]!.GetValue<bool>());
        Assert.Equal(S.TehranReader.ToString(), listed["recipients"]![0]!["id"]!.ToString());
        // whoever manages the report sees every alert on it
        Assert.Equal(2, (await analyst.GetJson($"/api/reports/{report}/alerts")).AsArray().Count);

        // telling others needs «مدیریت گزارش»: the refusal names the report, so the page offers «درخواست دسترسی»
        var others = await reader.PostAsJsonAsync($"/api/reports/{report}/alerts", new
        {
            measure = "m0", op = "lt", value = 5, recipients = new object[] { new { type = "user", id = S.TehranReader }, new { type = "group", id = Guid.NewGuid() } },
        });
        Assert.Equal(HttpStatusCode.Forbidden, others.StatusCode);
        Assert.Contains("securableId", await others.Content.ReadAsStringAsync());
        // nor do they change or check someone else's alert (it is not theirs to see)
        Assert.Equal(HttpStatusCode.NotFound, (await reader.PutAsJsonAsync($"/api/reports/alerts/{managed}", new { measure = "m0", op = "gt", value = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.DeleteAsync($"/api/reports/alerts/{managed}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await reader.PostAsJsonAsync($"/api/reports/alerts/{managed}/check", new { })).StatusCode);
        // without the report, nothing of it
        Assert.Equal(HttpStatusCode.NotFound, (await nobody.GetAsync($"/api/reports/{report}/alerts")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await nobody.PostAsJsonAsync($"/api/reports/{report}/alerts", new { measure = "m0", op = "gt", value = 1 })).StatusCode);

        // their own they change, turn off and delete; every change is audited
        await reader.PutJson($"/api/reports/alerts/{own}", new { measure = "m0", op = "lt", value = 3, enabled = false });
        var off = (await reader.GetJson($"/api/reports/{report}/alerts")).AsArray().Single()!;
        Assert.False(off["enabled"]!.GetValue<bool>());
        Assert.Null(off["nextCheckAt"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await reader.PostAsJsonAsync($"/api/reports/alerts/{own}/check", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.DeleteAsync($"/api/reports/alerts/{own}")).StatusCode);
        var actions = (await Db.Query<string>("select action from core.audit_log where object_id = @report and action like 'report.alert%' order by id", new { report })).ToList();
        Assert.Equal(["report.alert_created", "report.alert_created", "report.alert_updated", "report.alert_deleted"], actions);
    }

    [DbFact]
    public async Task AlertsFollowTheirMeasuresWhenTheReportChanges()
    {
        var analyst = await fx.Client("rpt_analyst");
        var spec = new { dataset = ReportSeed.Dataset, measures = new object[] { new { agg = "count" }, new { agg = "sum", field = "amount" } } };
        var report = await Report(analyst, "تعداد و مبلغ", spec);
        var onSum = (await analyst.PostJson($"/api/reports/{report}/alerts", new { measure = "m1", op = "gt", value = 1 }))["id"]!.ToString();
        var onCount = (await analyst.PostJson($"/api/reports/{report}/alerts", new { measure = "m0", op = "gt", value = 1 }))["id"]!.ToString();
        Task<(string Condition, bool Enabled, string? Error)> State(string id) =>
            Db.One<(string, bool, string?)>("select condition::text, enabled, last_error from rpt.alerts where id = @id::uuid", new { id });

        // the amount moves to the first column: its alert follows it; the count's goes, and its alert stops with the reason
        await analyst.PutJson($"/api/reports/{report}", new
        {
            title = "مبلغ", spec = new { dataset = ReportSeed.Dataset, measures = new object[] { new { agg = "sum", field = "amount" } } },
        });
        var sum = await State(onSum);
        Assert.Equal("m0", JsonNode.Parse(sum.Condition)!["measure"]!.ToString());
        Assert.True(sum.Enabled);
        var count = await State(onCount);
        Assert.False(count.Enabled);
        Assert.Equal("سنجهٔ این هشدار از گزارش برداشته شد.", count.Error);

        // a measure of dates is no number to watch
        var dates = await Report(analyst, "آخرین درخواست", new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "max", field = "createdAt" } } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await analyst.PostAsJsonAsync($"/api/reports/{dates}/alerts", new { measure = "m0", op = "gt", value = 1 })).StatusCode);

        // a deleted report's alerts stop
        Assert.Equal(HttpStatusCode.OK, (await analyst.DeleteAsync($"/api/reports/{report}")).StatusCode);
        Assert.False((await State(onSum)).Enabled);
    }

    [DbFact]
    public async Task AnArchivedWorkspaceFreezesItsAlerts()
    {
        var analyst = await fx.Client("rpt_analyst");
        var report = await Report(analyst, "گزارش فضای بایگانی", Count());
        var id = (await analyst.PostJson($"/api/reports/{report}/alerts", new { measure = "m0", op = "gt", value = 1 }))["id"]!.ToString();
        await Db.Exec("update core.workspaces set archived_at = now() where id = @ws", new { ws = S.Workspace });
        try
        {
            var refused = await analyst.PostAsJsonAsync($"/api/reports/{report}/alerts", new { measure = "m0", op = "gt", value = 2 });
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("workspace_archived", await refused.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Conflict, (await analyst.PutAsJsonAsync($"/api/reports/alerts/{id}", new { measure = "m0", op = "gt", value = 3 })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await analyst.DeleteAsync($"/api/reports/alerts/{id}")).StatusCode);
            var before = (await Told(S.Analyst, id)).Count;
            var checkedNow = await Check(id);
            Assert.Equal("skipped", checkedNow["status"]!.ToString());
            Assert.Equal(before, (await Told(S.Analyst, id)).Count);
            Assert.Contains("بایگانی", await Db.Scalar<string>("select last_error from rpt.alerts where id = @id::uuid", new { id }));
        }
        finally
        {
            await Db.Exec("update core.workspaces set archived_at = null where id = @ws", new { ws = S.Workspace });
        }
    }
}
