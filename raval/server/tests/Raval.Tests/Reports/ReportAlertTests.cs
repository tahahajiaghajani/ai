using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MimeKit;
using Raval.Core.Access;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Settings;
using Raval.Modules.Reports;
using FakeSmtpServer = Raval.Tests.Admin.FakeSmtpServer;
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

    /// <summary>A result of one measure of that aggregation whose total is <paramref name="value"/> (null: the database's sum or
    /// average of no records) against <paramref name="previous"/>, as the engine leaves it.</summary>
    private static QueryResult Of(string agg, double? value, double? previous)
    {
        var m = new ResultColumn { Key = "m0", Label = agg == "sum" ? "مجموع مبلغ" : "میانگین مبلغ", Role = "measure", Type = "number", Agg = agg, Format = "currency" };
        var row = new JsonObject
        {
            ["m0"] = value, ["m0Prev"] = previous,
            ["m0Change"] = value is { } v && previous is { } p && p != 0 ? Math.Round((v - p) / Math.Abs(p), 4) : null,
        };
        return new QueryResult { Columns = [m], Rows = [row], Totals = (JsonObject)row.DeepClone() };
    }

    [Fact]
    public void ACountOrASumOfNothingIsZero()
    {
        // the database's sum of no records is NULL, not 0: for an alert it is 0, as a count is — a fall to nothing is −100%
        var none = Of("sum", null, 1_750_000_000);
        var fall = AlertRule.Evaluate(When("fall", 0.3), none);
        Assert.True(fall.Holds);
        Assert.Equal(0, fall.Value);
        var told = Assert.Single(fall.Matches);
        Assert.Equal((0d, 1_750_000_000d, -1d), (told.Value, told.Previous!.Value, told.Change!.Value));
        Assert.True(AlertRule.Evaluate(When("lt", 1), none).Holds);
        Assert.True(AlertRule.Evaluate(When("lte", 0), none).Holds);
        Assert.False(AlertRule.Evaluate(When("gt", 0), none).Holds);
        Assert.False(AlertRule.Evaluate(When("rise", 0.1), none).Holds);
        Assert.Null(AlertRule.Evaluate(When("lt", 1), none).Problem);
        // nothing before nor now: no change to cross, and zero is below one
        Assert.False(AlertRule.Evaluate(When("fall", 0.3), Of("sum", null, null)).Holds);
        Assert.True(AlertRule.Evaluate(When("lt", 1), Of("sum", null, null)).Holds);
        // an average of no records is no number at all: nothing holds, and the outcome says there was nothing to weigh
        var blank = AlertRule.Evaluate(When("lt", 1), Of("avg", null, 2_000_000));
        Assert.False(blank.Holds);
        Assert.True(blank.Blank);
        Assert.Null(blank.Value);
        Assert.False(AlertRule.Evaluate(When("fall", 0.3), Of("avg", null, 2_000_000)).Holds);
        Assert.False(AlertRule.Evaluate(When("lt", 1), none).Blank);
    }

    [Fact]
    public void EachRowIsAlsoAGroupThatHadRecordsBeforeAndHasNoneNow()
    {
        // the report lists the groups it has; the compared period had Mashhad too, which has nothing now
        var r = ByBranch(("tehran", "تهران", 23, false), ("isfahan", "اصفهان", 25, false));
        r.Rows[0]["m0Prev"] = 20;
        r.Rows[0]["m0Change"] = 0.15;
        r.Rows[1]["m0Prev"] = 50;
        r.Rows[1]["m0Change"] = -0.5;
        r.Gone.Add(new JsonObject { ["d0"] = "mashhad", ["d0Label"] = "مشهد", ["m0"] = 0, ["m0Prev"] = 30, ["m0Change"] = -1 });
        var fall = When("fall", 0.3, "any");
        var outcome = AlertRule.Evaluate(fall, r);
        Assert.Equal(["اصفهان", "مشهد"], outcome.Matches.Select(m => m.Label));
        Assert.Equal("تعداد درخواست — اصفهان: ۲۵ (۵۰٪ کاهش)، مشهد: ۰ (۱۰۰٪ کاهش)", AlertRule.Message(fall, r, outcome));
        // below a value, too: nothing is below one
        Assert.Equal(["مشهد"], AlertRule.Evaluate(When("lt", 1, "any"), r).Matches.Select(m => m.Label));
        // the total is the report's own
        Assert.Equal(48, outcome.Value);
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
        // to someone who may not take the report's data away: that it holds, without its numbers
        Assert.Equal("شرط «تعداد درخواست بیشتر از ۲۰» برقرار شد؛ عدد را در گزارش ببینید.", AlertRule.Plain(When("gt", 20), m));
        Assert.Equal("شرط «تعداد درخواست دست‌کم ۵٪ افزایش نسبت به سال قبل (در هر ردیف)» برقرار شد؛ عددها را در گزارش ببینید.",
            AlertRule.Plain(When("rise", 0.05, "any"), m, "previous_year"));

        var fall = When("fall", 0.3);
        var down = Total(65, -0.35, compare: new PeriodInfo(DateTime.UtcNow.AddMonths(-1), DateTime.UtcNow, "ماه قبل"));
        Assert.Equal("تعداد درخواست: ۶۵ (۳۵٪ کاهش) در مقایسه با ماه قبل", AlertRule.Message(fall, down, AlertRule.Evaluate(fall, down)));
        Assert.Equal("روزی یک بار", AlertRule.Every(1440));
        Assert.Equal("هر ۴ ساعت", AlertRule.Every(240));
    }

    /// <summary>alert-cases.json: a condition reads the same in the alert sent and on the report's page (web Alerts.test.tsx),
    /// a change against the previous year on a report compared with it.</summary>
    [Fact]
    public void ConditionsReadAsThePageSaysThem()
    {
        var cases = Cases();
        foreach (var c in cases["describe"]!.AsArray().Select(x => x!.AsObject()))
        {
            var m = cases["measures"]![c["measure"]!.ToString()]!;
            var column = new ResultColumn
            {
                Key = m["key"]!.ToString(), Label = m["label"]!.ToString(), Role = "measure", Type = "number", Agg = m["agg"]!.ToString(), Format = m["format"]!.ToString(),
                Unit = m["unit"]?.ToString(),
            };
            var condition = new JsonObject { ["measure"] = column.Key, ["op"] = c["op"]!.ToString(), ["value"] = c["value"]!.GetValue<double>(), ["on"] = c["on"]?.ToString() ?? "total" };
            Assert.Equal((c["text"]!.ToString(), c), (AlertRule.Describe(condition, column, c["compare"]?.ToString()), c));
        }
    }

    private static JsonObject Cases([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "alert-cases.json")))!.AsObject();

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

    /// <param name="dueAt">the time of a scheduled check (the alert's next_check_at); none for a check now</param>
    private async Task<JsonObject> Check(string alertId, DateTime? dueAt = null)
    {
        using var scope = fx.App.Services.CreateScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<AlertCheckJob>().Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = AlertCheckJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject { ["alertId"] = alertId, ["dueAt"] = dueAt },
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

    /// <summary>
    /// A count or a sum that falls to nothing falls by 100%, and nothing is below any positive line: a sum's alerts fire as a
    /// count's do — on each row too, for the groups the compared period had and this one has not (no rows of the report). An
    /// average of nothing is no number: its alert tells nobody, and says why instead of staying silent.
    /// </summary>
    [DbFact]
    public async Task AMeasureThatFallsToNothingIsAlerted()
    {
        var analyst = await fx.Client("rpt_analyst");
        // a period with no records yet; the period before it has some
        var from = DateTime.UtcNow.AddDays(1);
        var timeRange = new { from = from.ToString("o"), to = from.AddDays(30).ToString("o") };
        Task<string> Make(string title, object measure, object[]? dimensions = null) =>
            Report(analyst, title, new { dataset = ReportSeed.Dataset, dimensions = dimensions ?? [], measures = new[] { measure }, timeRange });
        var count = await Make("تعداد درخواست دورهٔ آینده", new { agg = "count" });
        var sum = await Make("مبلغ درخواست دورهٔ آینده", new { agg = "sum", field = "amount" });
        var avg = await Make("میانگین مبلغ دورهٔ آینده", new { agg = "avg", field = "amount" });
        var byBranch = await Make("مبلغ شعبه‌ها در دورهٔ آینده", new { agg = "sum", field = "amount" }, [new { field = "branch" }]);
        async Task<string> Alert(string report, string op, double value, string on = "total") => (await analyst.PostJson($"/api/reports/{report}/alerts",
            new { measure = "m0", op, value, on, recipients = new[] { new { type = "user", id = S.Analyst } } }))["id"]!.ToString();
        var countFall = await Alert(count, "fall", 0.3);
        var sumFall = await Alert(sum, "fall", 0.3);
        var sumBelow = await Alert(sum, "lt", 1);
        var eachFall = await Alert(byBranch, "fall", 0.3, "any");
        var avgBelow = await Alert(avg, "lt", 1);
        foreach (var id in new[] { countFall, sumFall, sumBelow, eachFall })
            Assert.Equal(1, (await Check(id))["holding"]!.GetValue<int>());

        var zero = Fmt.Value(0, "currency", null);
        Assert.Contains("(۱۰۰٪ کاهش)", Assert.Single(await Told(S.Analyst, countFall)).Body);
        Assert.Contains($"مجموع مبلغ وام: {zero} (۱۰۰٪ کاهش)", Assert.Single(await Told(S.Analyst, sumFall)).Body);
        Assert.Contains($"مجموع مبلغ وام: {zero}", Assert.Single(await Told(S.Analyst, sumBelow)).Body);
        // each branch had loans in the period before and has none now
        var each = Assert.Single(await Told(S.Analyst, eachFall)).Body;
        foreach (var branch in new[] { "تهران", "اصفهان", "مشهد" }) Assert.Contains($"{branch}: {zero} (۱۰۰٪ کاهش)", each);
        // (no rows of the report itself: it lists the groups it has)
        var spec = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Dimensions = [new DimensionSpec { Field = "branch" }], Measures = [new MeasureSpec { Agg = "sum", Field = "amount" }],
            Compare = "previous_period", TimeRange = new TimeRangeSpec { From = timeRange.from, To = timeRange.to },
        };
        var result = await fx.Run(S.Analyst, spec);
        Assert.Empty(result.Rows);
        Assert.Equal(["اصفهان", "تهران", "مشهد"], result.Gone.Select(g => g["d0Label"]!.ToString()).Order());
        Assert.All(result.Gone, g => Assert.Equal(-1, ReportEngine.Num(g["m0Change"])));

        // an average of nothing is no number to weigh: nobody is told, and the alert says why
        var blank = await Check(avgBelow);
        Assert.Equal(0, blank["holding"]!.GetValue<int>());
        Assert.Equal(1, blank["blank"]!.GetValue<int>());
        Assert.Empty(await Told(S.Analyst, avgBelow));
        Assert.Contains("مقداری نداشت", await Db.Scalar<string>("select last_error from rpt.alerts where id = @id::uuid", new { id = avgBelow }));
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

    /// <summary>
    /// Nobody's alerts take another's room: a person keeps at most <see cref="AlertRule.MaxPerPerson"/> alerts on a report (on or
    /// off), so a reader who fills theirs, even with alerts that are off, locks out nobody else. What is checked is bounded too —
    /// the alerts on of one report (everyone's) and of one person (on every report) —, an alert that is off takes no room in
    /// those, and turning one on is counted as setting it. Each refusal names the limit it hit.
    /// </summary>
    [DbFact]
    public async Task NobodysAlertsTakeAnothersRoom()
    {
        var analyst = await fx.Client("rpt_analyst");
        var reader = await fx.Client("rpt_tehran");
        object On(int value) => new { measure = "m0", op = "gt", value };
        object Off(int value) => new { measure = "m0", op = "gt", value, enabled = false };
        static async Task<string> Refusal(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            var problem = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
            return $"{problem["code"]}: {problem["title"]}";
        }
        var reports = new List<string>();
        async Task<string> NewReport(string title)
        {
            reports.Add(await Report(analyst, title, Count()));
            return reports[^1];
        }
        // alerts already there, on: of people who have left (nobody's) or of someone
        Task Fill(string report, int n, Guid? by) => Db.Exec("""
            insert into rpt.alerts (id, report_id, condition, recipients, enabled, created_by)
            select gen_random_uuid(), @report::uuid, '{"measure":"m0","op":"gt","value":1,"on":"total"}'::jsonb, '[]'::jsonb, true, @by
            from generate_series(1, @n)
            """, new { report, n, by });

        try
        {
            // a reader fills their own room on a report, with alerts that are off ...
            var report = await NewReport("گزارش پرهشدار");
            for (var i = 0; i < AlertRule.MaxPerPerson; i++)
                Assert.Equal(HttpStatusCode.OK, (await reader.PostAsJsonAsync($"/api/reports/{report}/alerts", Off(i))).StatusCode);
            Assert.Equal($"too_many_alerts: هر نفر روی هر گزارش حداکثر {Periods.Fa(AlertRule.MaxPerPerson)} هشدار (فعال یا خاموش) دارد؛ یکی از هشدارهای خود را حذف کنید.",
                await Refusal(await reader.PostAsJsonAsync($"/api/reports/{report}/alerts", Off(99))));
            // ... and nobody else's: the manager still sets one
            Assert.Equal(HttpStatusCode.OK, (await analyst.PostAsJsonAsync($"/api/reports/{report}/alerts", On(1))).StatusCode);

            // the alerts on of one report, everyone's together, are bounded; one that is off takes no room, and turning it on does
            var busy = await NewReport("گزارش پرکار");
            await Fill(busy, AlertRule.MaxOnPerReport, by: null);
            var full = $"report_alerts_full: هر گزارش حداکثر {Periods.Fa(AlertRule.MaxOnPerReport)} هشدار فعال دارد و این گزارش به این حد رسیده است؛ " +
                "هشدار را خاموش ذخیره کنید یا مدیر گزارش هشدارهای بی‌استفاده را حذف کند.";
            Assert.Equal(full, await Refusal(await reader.PostAsJsonAsync($"/api/reports/{busy}/alerts", On(1))));
            var waiting = (await reader.PostJson($"/api/reports/{busy}/alerts", Off(1)))["id"]!.ToString();
            Assert.Equal(full, await Refusal(await reader.PutAsJsonAsync($"/api/reports/alerts/{waiting}", On(1))));
            // the manager deletes one of them: room again
            var stale = await Db.Scalar<Guid>("select id from rpt.alerts where report_id = @busy::uuid and created_by is null limit 1", new { busy });
            Assert.Equal(HttpStatusCode.OK, (await analyst.DeleteAsync($"/api/reports/alerts/{stale}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await reader.PutAsJsonAsync($"/api/reports/alerts/{waiting}", On(1))).StatusCode);

            // so are one person's alerts on, on every report together: whoever turns one on, it counts as its creator's
            var on = await Db.Scalar<int>("select count(*)::int from rpt.alerts where created_by = @me and enabled", new { me = S.TehranReader });
            await Fill(await NewReport("گزارش هشدارهای خواننده"), AlertRule.MaxOnPerPerson - on, by: S.TehranReader);
            var another = await NewReport("گزارش دیگر");
            Assert.Equal($"too_many_enabled_alerts: هر نفر روی همهٔ گزارش‌ها روی‌هم حداکثر {Periods.Fa(AlertRule.MaxOnPerPerson)} هشدار فعال دارد؛ " +
                "یکی از هشدارهای فعال خود را خاموش یا حذف کنید.", await Refusal(await reader.PostAsJsonAsync($"/api/reports/{another}/alerts", On(1))));
            var later = (await reader.PostJson($"/api/reports/{another}/alerts", Off(1)))["id"]!.ToString();
            Assert.Equal($"too_many_enabled_alerts: سازندهٔ این هشدار {Periods.Fa(AlertRule.MaxOnPerPerson)} هشدار فعال دارد، حداکثر هر نفر روی همهٔ گزارش‌ها؛ " +
                "این هشدار را خاموش ذخیره کنید.", await Refusal(await analyst.PutAsJsonAsync($"/api/reports/alerts/{later}", On(1))));
            Assert.False(await Db.Scalar<bool>("select enabled from rpt.alerts where id = @later::uuid", new { later }));
        }
        finally
        {
            await Db.Exec("delete from rpt.alerts where report_id = any(@reports::uuid[])", new { reports = reports.ToArray() });
        }
    }

    /// <summary>
    /// A manager may add people to anyone's alert on the report, and its creator, who may not name others, still changes it: an
    /// edit that names nobody (the page shows them no recipients) keeps whom the alert goes to; they may keep those the manager
    /// added (as the manager named them) or leave them out, but add nobody.
    /// </summary>
    [DbFact]
    public async Task AReadersEditKeepsWhomAManagerAddedToTheirAlert()
    {
        var analyst = await fx.Client("rpt_analyst");
        var reader = await fx.Client("rpt_tehran");
        var report = await Report(analyst, "هشدار خواننده با گیرندهٔ مدیر", Count());
        var id = (await reader.PostJson($"/api/reports/{report}/alerts", new { measure = "m0", op = "gt", value = 1 }))["id"]!.ToString();
        var self = new { type = "user", id = S.TehranReader.ToString(), name = "خواننده تهران" };
        var manager = new { type = "user", id = S.Analyst.ToString(), name = "تحلیل‌گر گزارش" };
        async Task<string> Stored() => string.Join(" | ", JsonNode.Parse(await Db.Scalar<string>("select recipients::text from rpt.alerts where id = @id::uuid", new { id }) ?? "[]")!
            .AsArray().Select(x => $"{x!["id"]} {x["name"]}"));
        await analyst.PutJson($"/api/reports/alerts/{id}", new { measure = "m0", op = "gt", value = 1, recipients = new[] { self, manager } });
        var both = $"{S.TehranReader} خواننده تهران | {S.Analyst} تحلیل‌گر گزارش";
        Assert.Equal(both, await Stored());

        // the reader's own page sends no recipients: their change keeps whom it goes to
        await reader.PutJson($"/api/reports/alerts/{id}", new { measure = "m0", op = "gt", value = 2, everyMinutes = 60, cooldownMinutes = 1440, enabled = false });
        Assert.Equal(both, await Stored());
        Assert.Equal(2, await Db.Scalar<double>("select (condition->>'value')::float8 from rpt.alerts where id = @id::uuid", new { id }));
        // naming those it goes to is no naming of others (the manager's entries stay as the manager named them) ...
        var renamed = new { type = "user", id = S.Analyst.ToString(), name = "کس دیگر" };
        Assert.Equal(HttpStatusCode.OK, (await reader.PutAsJsonAsync($"/api/reports/alerts/{id}", new { measure = "m0", op = "gt", value = 3, recipients = new[] { self, renamed } })).StatusCode);
        Assert.Equal(both, await Stored());
        // ... adding someone is, and needs «مدیریت گزارش»
        var more = await reader.PutAsJsonAsync($"/api/reports/alerts/{id}", new
        {
            measure = "m0", op = "gt", value = 3, recipients = new object[] { self, manager, new { type = "group", id = Guid.NewGuid().ToString(), name = "گروه" } },
        });
        Assert.Equal(HttpStatusCode.Forbidden, more.StatusCode);
        Assert.Contains("securableId", await more.Content.ReadAsStringAsync());
        Assert.Equal(both, await Stored());
        // leaving one out is theirs to do, as deleting the alert is
        Assert.Equal(HttpStatusCode.OK, (await reader.PutAsJsonAsync($"/api/reports/alerts/{id}", new { measure = "m0", op = "gt", value = 3, recipients = new[] { self } })).StatusCode);
        Assert.Equal($"{S.TehranReader} خواننده تهران", await Stored());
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

    /// <summary>
    /// A check that read its alert before the report changed and finishes after the change (which holds the report's alerts
    /// until it is saved) keeps none of its outcome and tells nobody under it: the alert it checked is no more. What the change wrote stays — the alert
    /// whose measure went is off with the reason —, and the alert whose measure moved is checked on: its scheduled check still
    /// queues the next. (A check queued when an alert is made, run by the server's worker while the report is saved, is how
    /// <see cref="AlertsFollowTheirMeasuresWhenTheReportChanges"/> found the reason overwritten.)
    /// </summary>
    [DbFact]
    public async Task ACheckThatRanWhileItsReportChangedKeepsNothingOfTheAlertItChecked()
    {
        var ct = CancellationToken.None;
        var analyst = await fx.Client("rpt_analyst");
        var report = Guid.Parse(await Report(analyst, "تعداد و مبلغ در حین بررسی", new
        {
            dataset = ReportSeed.Dataset, measures = new object[] { new { agg = "count" }, new { agg = "sum", field = "amount" } },
        }));
        // made off, so that no check of theirs is queued, and turned on with a time past the next hour's (the reports tick queues
        // none): the only checks are the two run here
        async Task<Guid> Off(string measure) => Guid.Parse((await analyst.PostJson($"/api/reports/{report}/alerts",
            new { measure, op = "gt", value = 1, enabled = false }))["id"]!.ToString());
        var onCount = await Off("m0");
        var onSum = await Off("m1");
        var ids = new[] { onCount, onSum };
        await Db.Exec("update rpt.alerts set enabled = true, next_check_at = now() + interval '2 hours' where id = any(@ids)", new { ids });
        var due = (await Db.Query<(Guid Id, DateTime At)>("select id, next_check_at from rpt.alerts where id = any(@ids)", new { ids }))
            .ToDictionary(x => x.Id, x => x.At);

        // the report's change as its save makes it (ReportStore.Update), held open while both checks run
        var from = (await fx.App.Services.GetRequiredService<ReportStore>().Report(report, ct))!.Query;
        var to = ReportsFixture.Spec(ReportSeed.Dataset, agg: "sum", field: "amount");
        await using (var c = await Db.OpenAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            var change = await c.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: tx);
            await AlertStore.Realign(c, tx, report, from, to, ct);
            var checks = Task.WhenAll(Check(onCount.ToString(), due[onCount]), Check(onSum.ToString(), due[onSum]));
            // both have read their alert and wait for the change
            for (var waited = 0; await Db.Scalar<long>("select count(*) from pg_stat_activity where @change = any(pg_blocking_pids(pid))", new { change }, ct) < 2; waited++)
            {
                Assert.True(waited < 600 && !checks.IsCompleted, "the checks do not wait for the report's change");
                await Task.Delay(50, ct);
            }
            await tx.CommitAsync(ct);
            var outcomes = await checks;
            // the change came first: neither tells under the alert it read, nor claims anything of it
            Assert.All(outcomes, o => Assert.Equal((0, "changed"), (o["told"]!.GetValue<int>(), o["skipped"]!.ToString())));
        }
        Assert.Empty(await Told(S.Analyst, onCount.ToString()));
        Assert.Empty(await Told(S.Analyst, onSum.ToString()));
        Assert.Null(await Seen(onSum.ToString(), S.Analyst));

        Task<(string Condition, bool Enabled, DateTime? Next, DateTime? Checked, string? Status, string? Error)> State(Guid id) =>
            Db.One<(string, bool, DateTime?, DateTime?, string?, string?)>(
                "select condition::text, enabled, next_check_at, last_checked_at, last_status, last_error from rpt.alerts where id = @id", new { id }, ct);
        Task<bool> Queued(Guid id) => Db.Scalar<bool>("""
            select exists (select 1 from core.jobs where kind = 'reports.alert.check' and status = 'queued' and payload->>'alertId' = @id)
            """, new { id = id.ToString() }, ct);

        // the count went: off with the reason, and nothing more of it is checked
        var count = await State(onCount);
        Assert.Equal((false, null, null, "skipped", "سنجهٔ این هشدار از گزارش برداشته شد."), (count.Enabled, count.Next, count.Checked, count.Status, count.Error));
        Assert.False(await Queued(onCount));
        // the amount moved to the first column: what was found for the second is not its, and its next check is queued
        var sum = await State(onSum);
        Assert.Equal("m0", JsonNode.Parse(sum.Condition)!["measure"]!.ToString());
        Assert.Equal((true, null, null, null), (sum.Enabled, sum.Checked, sum.Status, sum.Error));
        Assert.NotNull(sum.Next);
        Assert.NotEqual(due[onSum], sum.Next);
        Assert.True(await Queued(onSum));
    }

    /// <summary>
    /// A check that read its alert before an edit gave it another condition, and reaches a recipient after the edit was
    /// saved (which wiped whom the old condition had told), tells nobody under the old one and records nothing of it: the
    /// edited alert's first check tells as soon as its own condition holds, not a cooldown later.
    /// </summary>
    [DbFact]
    public async Task ACheckThatReadAnAlertBeforeItsEditTellsNothingUnderTheOldCondition()
    {
        var ct = CancellationToken.None;
        var analyst = await fx.Client("rpt_analyst");
        var all = S.Records.Count(x => !x.Shared);
        var report = await Report(analyst, "تعداد درخواست‌ها هنگام ویرایش هشدار", Count());
        var id = (await analyst.PostJson($"/api/reports/{report}/alerts", new
        {
            measure = "m0", op = "gt", value = 1, cooldownMinutes = 60, enabled = false,
            recipients = new[] { new { type = "user", id = S.Analyst } },
        }))["id"]!.ToString();
        await Db.Exec("update rpt.alerts set enabled = true, next_check_at = now() + interval '2 hours' where id = @id::uuid", new { id });
        Assert.Equal(1, (await Check(id))["told"]!.GetValue<int>());

        // the edit as its save makes it (AlertStore.Update: another condition, whom the old one told wiped), held open while
        // a check that read the alert before it runs
        var condition = new JsonObject { ["measure"] = "m0", ["op"] = "gt", ["value"] = all - 1, ["on"] = "total" };
        await using (var c = await Db.OpenAsync(ct))
        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            var edit = await c.ExecuteScalarAsync<int>("select pg_backend_pid()", transaction: tx);
            await c.ExecuteAsync("update rpt.alerts set condition = @condition::jsonb, updated_at = now() where id = @id::uuid",
                new { id, condition = condition.ToJsonString() }, tx);
            await c.ExecuteAsync("delete from rpt.alert_states where alert_id = @id::uuid", new { id }, tx);
            var check = Check(id);
            for (var waited = 0; await Db.Scalar<long>("select count(*) from pg_stat_activity where @edit = any(pg_blocking_pids(pid))", new { edit }, ct) < 1; waited++)
            {
                Assert.True(waited < 600 && !check.IsCompleted, "the check does not wait for the alert's edit");
                await Task.Delay(50, ct);
            }
            await tx.CommitAsync(ct);
            var stale = await check;
            Assert.Equal((0, "changed"), (stale["told"]!.GetValue<int>(), stale["skipped"]!.ToString()));
        }
        Assert.Single(await Told(S.Analyst, id));
        Assert.Null(await Seen(id, S.Analyst));

        // the edited alert's own first check: it holds, and it tells now
        Assert.Equal(1, (await Check(id))["told"]!.GetValue<int>());
        var told = await Told(S.Analyst, id);
        Assert.Equal(2, told.Count);
        Assert.Contains($"بیشتر از {Fmt.Value(all - 1, "integer", null)}", told[1].Body);
    }

    /// <summary>A person with the report on screen only: «فقط مشاهده» on the workspace and the form, or (the second) «خواندن» on the
    /// workspace and «فقط مشاهده» on the form, whose data then may not leave the screen.</summary>
    private async Task<Guid> ViewOnly(string username, string email, bool exportOnTheReport)
    {
        var id = await fx.App.CreateUser(username, orgUnitId: S.UnitTehran, displayName: username);
        await Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
            values (gen_random_uuid(), @ws, 'user', @u, @wsLevel), (gen_random_uuid(), @form, 'user', @u, @viewOnly)
            """, new
        {
            ws = S.WorkspaceSec, form = S.FormSec, u = id, viewOnly = BuiltinLevels.ViewOnly.Id,
            wsLevel = exportOnTheReport ? BuiltinLevels.ReadLevel.Id : BuiltinLevels.ViewOnly.Id,
        });
        await Db.Exec("update iam.users set email = @email where id = @id", new { id, email });
        var access = fx.App.Services.GetRequiredService<AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        return id;
    }

    /// <summary>
    /// «خروجی و چاپ» is the one rule for every way a report's data leaves the screen: an alert tells its numbers only to whoever
    /// may take the report's data away (export on the report and on its data, as its Excel file and a scheduled delivery). A
    /// person who may only see it on screen is told that the condition holds — to read the numbers in the report —, in the
    /// notification, its data and the email alike.
    /// </summary>
    [DbFact]
    public async Task AlertsTellTheirNumbersOnlyToWhoeverMayTakeTheReportsDataAway()
    {
        var viewer = await ViewOnly("rpt_alert_viewonly", "viewonly@bank.local", exportOnTheReport: false);
        var reader = await ViewOnly("rpt_alert_formview", "formview@bank.local", exportOnTheReport: true);
        await using var smtp = new FakeSmtpServer();
        var settings = fx.App.Services.GetRequiredService<SettingsService>();
        await settings.Set(new NotificationSettings
        {
            EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = smtp.Port, SmtpSsl = false, FromAddress = "raval@bank.local",
        }, null);
        try
        {
            var analyst = await fx.Client("rpt_analyst");
            var report = await Report(analyst, "درخواست‌ها به تفکیک شعبه برای هشدار", Count(dimensions: [new { field = "branch" }]));
            var me = await fx.Client("rpt_alert_viewonly");
            // they read the report on screen, but its data does not leave it
            Assert.Equal(HttpStatusCode.OK, (await me.PostAsJsonAsync($"/api/reports/{report}/run", new { })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await me.GetAsync($"/api/reports/{report}/export")).StatusCode);

            // their alert for themself: «each branch, 1 or more»
            var created = await me.PostAsJsonAsync($"/api/reports/{report}/alerts", new { measure = "m0", op = "gte", value = 1, on = "any", cooldownMinutes = 15 });
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var own = (await created.Content.ReadFromJsonAsync<JsonObject>())!["id"]!.ToString();
            // and the analyst's, to the three of them
            var shared = (await analyst.PostJson($"/api/reports/{report}/alerts", new
            {
                measure = "m0", op = "gte", value = 1, on = "any",
                recipients = new object[] { new { type = "user", id = S.Analyst }, new { type = "user", id = viewer }, new { type = "user", id = reader } },
            }))["id"]!.ToString();
            await Check(own);
            var check = await Check(shared);

            const string plain = "شرط «تعداد درخواست وام ۱ یا بیشتر (در هر ردیف)» برقرار شد؛ عددها را در گزارش ببینید.";
            var tehran = $"تهران: {Fmt.Value(S.Records.Count(x => !x.Shared && x.Branch == "tehran"), "integer", null)}";
            foreach (var (user, alert) in new[] { (viewer, own), (viewer, shared), (reader, shared) })
            {
                var told = Assert.Single(await Told(user, alert));
                Assert.Equal(plain, told.Body);
                // nothing of the numbers in what the notification carries for the delivery's templates either
                var data = JsonNode.Parse(told.Data)!.AsObject();
                Assert.Null(data["value"]);
                Assert.Null(data["matches"]);
                Assert.False(data["numbers"]!.GetValue<bool>());
            }
            // whoever may take the data away is told the numbers
            Assert.Contains(tehran, Assert.Single(await Told(S.Analyst, shared)).Body);
            Assert.Equal(2, check["plain"]!.GetValue<int>());
            Assert.Contains("بدون عدد", await Db.Scalar<string>("select last_error from rpt.alerts where id = @id::uuid", new { id = shared }));

            // their emails say the same: that it holds, not the numbers
            var mails = new List<MimeMessage>();
            for (var i = 0; i < 300 && mails.Count < 3; i++)
            {
                while (smtp.Messages.TryDequeue(out var m))
                    if (m.To.Any(t => t is "viewonly@bank.local" or "formview@bank.local")) mails.Add(MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(m.Data))));
                if (mails.Count < 3) await Task.Delay(100);
            }
            Assert.Equal(3, mails.Count);
            foreach (var mail in mails)
            {
                Assert.Contains(plain, mail.TextBody);
                Assert.DoesNotContain("تهران", mail.TextBody);
            }
        }
        finally
        {
            await settings.Set(new NotificationSettings(), null);
        }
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
