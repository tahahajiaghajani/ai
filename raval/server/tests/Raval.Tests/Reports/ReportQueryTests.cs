using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>A test app with the report seed, shared by the tests of one class.</summary>
public sealed class ReportsFixture : IAsyncLifetime
{
    public TestApp App { get; } = new();
    public ReportSeed Seed { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await App.InitializeAsync();
        Seed = await ReportSeed.Create(App);
    }

    public Task DisposeAsync() => App.DisposeAsync();

    public ReportEngine Engine => App.Services.GetRequiredService<ReportEngine>();

    /// <param name="chart">the chart it is drawn as (a pivot's subtotals come with a result drawn as one)</param>
    /// <param name="page">the page of a list to read</param>
    public Task<QueryResult> Run(Guid user, QuerySpec spec, string? chart = null, ListPage? page = null) =>
        Engine.Run(Engine.Context(ReportSeed.Who(user)), spec, chart: chart, page: page);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<HttpClient>> _clients = new();

    /// <summary>A signed-in client per person, shared by the class's tests (sign-ins are rate limited).</summary>
    public Task<HttpClient> Client(string username) => _clients.GetOrAdd(username, u => App.Login(u));

    public static QuerySpec Spec(string dataset, string? dim = null, string agg = "count", string? field = null, string? bucket = null) => new()
    {
        Dataset = dataset,
        Dimensions = dim is null ? [] : [new DimensionSpec { Field = dim, Bucket = bucket }],
        Measures = [new MeasureSpec { Agg = agg, Field = field }],
    };
}

public class ReportQueryTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private static decimal N(JsonNode? n) => ReportEngine.Num(n) ?? 0;
    private static Dictionary<string, decimal> ByKey(QueryResult r, string m = "m0") =>
        r.Rows.Where(x => x["isOther"] is null).ToDictionary(x => x["d0"]?.ToString() ?? "", x => N(x[m]));

    /// <summary>The groupings a pivot's total is by ("d0,d2").</summary>
    internal static string By(JsonObject total) => string.Join(",", total["by"]!.AsArray().Select(x => x!.ToString()));

    /// <summary>A pivot's subtotals are the queries grouped by their groupings alone — every measure and label, and nothing of
    /// the groupings they total over —, one per set and value (of a cut result, per value it lists), and its grand total is the
    /// ungrouped query's.</summary>
    internal static async Task SubtotalsAreTheQueriesByTheirGroupings(ReportsFixture fx, Guid who, QuerySpec spec, QueryResult r)
    {
        var n = spec.Dimensions.Count;
        Assert.Equal([.. Enumerable.Range(0, n - 1).Select(i => $"d{i}")], r.Pivot!.Rows);
        Assert.Equal($"d{n - 1}", r.Pivot.Column);
        var sets = ReportEngine.PivotSets(n);
        foreach (var set in sets)
        {
            var alone = await fx.Run(who, new QuerySpec
            {
                Dataset = spec.Dataset, Dimensions = [.. set.Select(i => spec.Dimensions[i])], Measures = spec.Measures, Filters = spec.Filters,
                TimeRange = spec.TimeRange, Limit = 5000,
            });
            if (set.Length == 0)
            {
                foreach (var m in r.Measures) Assert.Equal(N(alone.Rows[0][m.Key]), N(r.Totals![m.Key]));
                Assert.Null(r.Totals!["by"]);
                continue;
            }
            var by = string.Join(",", set.Select(i => $"d{i}"));
            var totals = r.Pivot.Totals.Where(t => By(t) == by).ToList();
            // the query by the set alone names its groupings d0, d1 …; the pivot's totals keep the pivot's keys
            bool Of(JsonObject x, JsonObject row) => set.Select((i, k) => JsonNode.DeepEquals(x[$"d{i}"], row[$"d{k}"])).All(same => same);
            var groups = alone.Rows.Where(row => !r.Truncated || r.Rows.Any(x => Of(x, row))).ToList();
            Assert.Equal(groups.Count, totals.Count);
            foreach (var row in groups)
            {
                var t = Assert.Single(totals, x => Of(x, row));
                foreach (var m in r.Measures) Assert.Equal(N(row[m.Key]), N(t[m.Key]));
                for (var k = 0; k < set.Length; k++) Assert.Equal(row[$"d{k}Label"]!.ToString(), t[$"d{set[k]}Label"]!.ToString());
                foreach (var i in Enumerable.Range(0, n).Except(set)) Assert.False(t.ContainsKey($"d{i}") || t.ContainsKey($"d{i}Label"), $"d{i} in a total over it");
            }
        }
        Assert.Equal(sets.Count - 1, r.Pivot.Totals.Select(By).Distinct().Count());
    }

    [DbFact]
    public async Task PivotSubtotalsAreExactForEveryAggregateAndACutList()
    {
        // count, sum, average and median of the amount — by branch and loan type, and by decision too — of the top three rows only:
        // a pivot's subtotals and grand total are the database's over every record, not a sum of the rows listed
        List<MeasureSpec> measures = [new() { Agg = "count" }, new() { Agg = "sum", Field = "amount" }, new() { Agg = "avg", Field = "amount" }, new() { Agg = "median", Field = "amount" }];
        foreach (var fields in new[] { new[] { "branch", "loanType" }, new[] { "branch", "loanType", "decision" } })
        {
            var spec = new QuerySpec
            {
                Dataset = ReportSeed.Dataset, Chart = "pivot", Dimensions = [.. fields.Select(f => new DimensionSpec { Field = f })], Measures = measures, Limit = 3,
            };
            var r = await fx.Run(S.Admin, spec);
            Assert.True(r.Truncated);
            Assert.Equal(3, r.Rows.Count);
            await SubtotalsAreTheQueriesByTheirGroupings(fx, S.Admin, spec, r);
            // the branches listed: every record of each, not only its rows listed
            foreach (var g in S.Records.GroupBy(x => x.Branch).Where(g => r.Rows.Any(x => x["d0"]!.ToString() == g.Key)))
            {
                var t = r.Pivot!.Totals.Single(x => By(x) == "d0" && x["d0"]!.ToString() == g.Key);
                Assert.Equal(g.Count(), N(t["m0"]));
                Assert.Equal(g.Sum(x => x.Amount), N(t["m1"]));
                Assert.Equal(Math.Round(g.Average(x => x.Amount), 4), Math.Round(N(t["m2"]), 4));
                Assert.Equal(new[] { "تهران", "اصفهان", "مشهد" }[Array.IndexOf(["tehran", "isfahan", "mashhad"], g.Key)], t["d0Label"]!.ToString());
            }
            Assert.Equal(S.Records.Count, N(r.Totals!["m0"]));
            Assert.Equal(S.Records.Sum(x => x.Amount), N(r.Totals["m1"]));
        }
        // a single grouping and a listing have none
        Assert.Null((await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, "branch"), "pivot")).Pivot);
        Assert.Null((await fx.Run(S.Admin, new QuerySpec { Dataset = ReportSeed.Dataset, Dimensions = [new() { Field = "number" }, new() { Field = "branch" }], Limit = 5 }, "pivot")).Pivot);
    }

    [DbFact]
    public async Task PivotSubtotalsAreOnlyOfAResultDrawnAsOneAndOfTheGroupsItLists()
    {
        // the five largest of a grouping with a value per record (its number) by branch, drawn as bars: no subtotals — it shows
        // none —, its grand total over every record from the one query that gives it
        var spec = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Chart = "bar", Limit = 5,
            Dimensions = [new() { Field = "number" }, new() { Field = "branch" }], Measures = [new() { Agg = "count" }, new() { Agg = "avg", Field = "amount" }],
        };
        var bar = await fx.Run(S.Admin, spec);
        Assert.True(bar.Truncated);
        Assert.Equal(5, bar.Rows.Count);
        Assert.Null(bar.Pivot);
        Assert.Equal(S.Records.Count, N(bar.Totals!["m0"]));
        Assert.Equal(Math.Round(S.Records.Average(x => x.Amount), 4), Math.Round(N(bar.Totals["m1"]), 4));
        Assert.False(bar.Totals.ContainsKey("d0") || bar.Totals.ContainsKey("d1"));

        // drawn as a pivot (switched to one on screen): the subtotals of the five numbers and the branches it lists, none of the
        // other 175 records' numbers, each over every record of its group
        var pivot = await fx.Run(S.Admin, spec, "pivot");
        Assert.True(pivot.Pivot!.Complete);
        Assert.Equal(5, pivot.Pivot.Totals.Count(x => By(x) == "d0"));
        var branches = pivot.Rows.Select(x => x["d1"]!.ToString()).Distinct().ToList();
        Assert.Equal(branches.Order(), pivot.Pivot.Totals.Where(x => By(x) == "d1").Select(x => x["d1"]!.ToString()).Order());
        foreach (var b in branches)
            Assert.Equal(S.Records.Count(x => x.Branch == b), N(pivot.Pivot.Totals.Single(x => By(x) == "d1" && x["d1"]!.ToString() == b)["m0"]));
        Assert.Equal(S.Records.Count, N(pivot.Totals!["m0"]));
        await SubtotalsAreTheQueriesByTheirGroupings(fx, S.Admin, spec, pivot);

        // with no chart asked for, the advisor's: three groupings are a pivot, unless a chart that draws them is asked for; a chart
        // that cannot draw them is no chart
        var three = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Dimensions = [new() { Field = "branch" }, new() { Field = "loanType" }, new() { Field = "decision" }], Measures = [new() { Agg = "count" }],
        };
        Assert.NotNull((await fx.Run(S.Admin, three)).Pivot);
        Assert.Null((await fx.Run(S.Admin, three, "table")).Pivot);
        Assert.NotNull((await fx.Run(S.Admin, three, "pie")).Pivot);
    }

    [DbFact]
    public async Task APivotsMonthsWithoutRecordsHaveTheirZeroTotals()
    {
        // Mashhad's loans of the lowest amount over twelve months: four records, the other months listed as zero rows — each with
        // its total too (zero; an average none), as the months with records have the database's: the month across, its column
        // total («—» on screen and blank in Excel before), and down, its row total
        var filters = JsonNode.Parse("""{"all":[{"field":"branch","op":"eq","value":"mashhad"},{"field":"amount","op":"eq","value":50000000}]}""");
        DimensionSpec month = new() { Field = "createdAt", Bucket = "jalali_month" }, branch = new() { Field = "branch" };
        foreach (var (dims, t) in new[] { (new[] { branch, month }, "d1"), (new[] { month, branch }, "d0") })
        {
            var spec = new QuerySpec
            {
                Dataset = ReportSeed.Dataset, Chart = "pivot", Dimensions = [.. dims], Filters = filters,
                Measures = [new() { Agg = "count" }, new() { Agg = "sum", Field = "amount" }, new() { Agg = "avg", Field = "amount" }],
                TimeRange = new TimeRangeSpec { Preset = "last_n", Last = 12, Unit = "month" },
            };
            var r = await fx.Run(S.Admin, spec);
            Assert.False(r.Truncated);
            Assert.True(r.Pivot!.Complete);
            var records = S.Records.Where(x => x.Branch == "mashhad" && x.Amount == 50_000_000m && x.CreatedAt >= r.Period!.From && x.CreatedAt < r.Period.To).ToList();
            List<SeedRecord> Of(string m) => [.. records.Where(x => Buckets.KeyOf("jalali_month", x.CreatedAt) == m)];
            var months = r.Rows.Select(x => x[t]!.ToString()).Distinct().ToList();
            Assert.Contains(months, m => Of(m).Count == 0);
            Assert.Contains(months, m => Of(m).Count > 0);
            foreach (var m in months)
            {
                var total = Assert.Single(r.Pivot.Totals, x => By(x) == t && x[t]!.ToString() == m);
                Assert.Equal(Of(m).Count, N(total["m0"]));
                Assert.Equal(Of(m).Sum(x => x.Amount), N(total["m1"]));
                if (Of(m).Count == 0) Assert.Null(total["m2"]);
                Assert.Equal(Buckets.KeyLabel("jalali_month", m), total[t + "Label"]!.ToString());
            }
            Assert.Equal(months.Count, r.Pivot.Totals.Count(x => By(x) == t));
            Assert.Equal(records.Count, N(r.Totals!["m0"]));

            // the Excel file's: a month's count where it is totalled (the «جمع کل» row of its column, or its row's «جمع»)
            using var wb = new ClosedXML.Excel.XLWorkbook(new MemoryStream(ExcelExport.Workbook([new ExportSheet("وام‌های مشهد", r, null, null, "pivot")])));
            var ws = wb.Worksheets.First();
            var used = ws.LastRowUsed()!.RowNumber();
            var width = ws.LastColumnUsed()!.ColumnNumber();
            int Row(string label) => Enumerable.Range(1, used).Single(i => ws.Cell(i, 1).GetString() == label);
            int Column(string label) => Enumerable.Range(1, width).Single(c => ws.Cell(4, c).GetString() == label);
            foreach (var m in months)
            {
                var label = Buckets.KeyLabel("jalali_month", m);
                var cell = t == "d1" ? ws.Cell(Row("جمع کل"), Column(label)) : ws.Cell(Row(label), Column("جمع"));
                Assert.False(cell.IsEmpty(), $"{label}'s total is blank");
                Assert.Equal(Of(m).Count, cell.GetDouble());
            }
        }
    }

    [DbFact]
    public async Task ReportRqlNamesTheRecordColumnsAsTheRecordsListDoes()
    {
        var admin = await fx.Client("rpt_admin");
        var spec = new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } } };
        async Task<int> Count(string rql) => (int)N((await admin.PostJson("/api/reports/query", new { spec, rql }))["result"]!["totals"]!["m0"]);
        var byClerk = S.Records.Count(x => x.CreatedBy == S.Clerk1);

        // the records list's text works on the form's dataset: $createdBy, $number, $status, $title, $updatedBy, $createdAt
        Assert.Equal(byClerk, await Count("$createdBy = «علی رضایی»"));
        Assert.Equal(1, await Count("$number = «L-0005»"));
        Assert.Equal(S.Records.Count, await Count("$status = «ثبت‌شده» AND $title IS EMPTY AND $updatedBy IS EMPTY"));
        Assert.Equal(byClerk, await Count("ثبت‌کننده = «علی رضایی»")); // the label names the same column
        var monthly = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "createdAt", bucket = "jalali_month" } }, measures = new[] { new { agg = "count" } } };
        var sorted = await admin.PostJson("/api/reports/query", new { spec = monthly, rql = "$createdBy = «علی رضایی» ORDER BY $createdAt DESC" });
        Assert.Equal("createdAt", sorted["spec"]!["sort"]![0]!["by"]!.ToString());
        Assert.DoesNotContain("$", sorted["spec"]!["filters"]!.ToJsonString());

        // the input is told the same names
        var keys = (await admin.GetJson($"/api/query/rql/fields?datasetKey={ReportSeed.Dataset}")).AsArray().Select(f => f!["key"]!.ToString()).ToList();
        Assert.Contains("$createdBy", keys);
        Assert.Contains("$createdAt", keys);
        Assert.DoesNotContain("createdBy", keys);
        Assert.Contains("amount", keys);
    }

    [DbFact]
    public async Task CountsAndSumsMatchTheRecords()
    {
        var r = await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, "branch"));
        var expected = S.Records.GroupBy(x => x.Branch).ToDictionary(g => g.Key, g => (decimal)g.Count());
        Assert.Equal(expected, ByKey(r));
        Assert.Equal(180, N(r.Totals!["m0"]));
        Assert.Equal("تهران", r.Rows.First(x => x["d0"]!.ToString() == "tehran")["d0Label"]!.ToString());

        // amounts typed with Persian digits and separators are read as numbers too
        var sum = await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, "loanType", "sum", "amount"));
        var expectedSum = S.Records.GroupBy(x => x.LoanType).ToDictionary(g => g.Key, g => g.Sum(x => x.Amount));
        Assert.Equal(expectedSum, ByKey(sum));
        Assert.Equal(S.Records.Sum(x => x.Amount), N(sum.Totals!["m0"]));

        var avg = await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, null, "avg", "amount"));
        Assert.Equal(Math.Round(S.Records.Average(x => x.Amount), 2), Math.Round(N(avg.Rows[0]["m0"]), 2));

        var median = await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, null, "median", "amount"));
        var sorted = S.Records.Select(x => (double)x.Amount).OrderBy(x => x).ToList();
        Assert.Equal((sorted[89] + sorted[90]) / 2, (double)N(median.Rows[0]["m0"]), 3);

        // yes/no fields: count of «yes» and the rate
        var vip = await fx.Run(S.Admin, new QuerySpec { Dataset = ReportSeed.Dataset, Measures = [new() { Agg = "count", Field = "vip" }, new() { Agg = "avg", Field = "vip" }] });
        Assert.Equal(S.Records.Count(x => x.Vip), N(vip.Rows[0]["m0"]));
        Assert.Equal((double)S.Records.Count(x => x.Vip) / S.Records.Count, (double)N(vip.Rows[0]["m1"]), 4);
        Assert.Equal("percent", vip.Columns[1].Format);
    }

    [DbFact]
    public async Task JalaliMonthBucketsAreTehranMonthsWithGapsFilled()
    {
        var spec = ReportsFixture.Spec(ReportSeed.Dataset, "createdAt", bucket: "jalali_month");
        spec.TimeRange = new TimeRangeSpec { Preset = "last_n", Last = 12, Unit = "month" };
        var r = await fx.Run(S.Admin, spec);
        var period = Periods.Resolve(spec.TimeRange, DateTime.UtcNow)!;
        var expected = S.Records.Where(x => x.CreatedAt >= period.From && x.CreatedAt < period.To)
            .GroupBy(x => { var (y, m, _) = Jalali.Parts(x.CreatedAt); return $"{y:0000}-{m:00}"; })
            .ToDictionary(g => g.Key, g => (decimal)g.Count());
        var got = ByKey(r);
        Assert.Equal(12, got.Count); // every month of the period, empty ones as zero
        foreach (var (k, v) in got) Assert.Equal(expected.GetValueOrDefault(k), v);
        var (cy, cm, _) = Jalali.Parts(DateTime.UtcNow);
        var last = r.Rows[^1];
        Assert.Equal($"{cy:0000}-{cm:00}", last["d0"]!.ToString());
        Assert.Equal($"{Jalali.MonthNames[cm - 1]} {PersianText.ToPersianDigits(cy.ToString())}", last["d0Label"]!.ToString());

        // weekdays (0 = Saturday) and days match the in-memory Jalali calendar
        var wd = await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, "createdAt", bucket: "weekday"));
        var expectedWd = S.Records.GroupBy(x => ((int)Jalali.ToTehran(x.CreatedAt).DayOfWeek + 1) % 7).ToDictionary(g => g.Key.ToString(), g => (decimal)g.Count());
        Assert.Equal(expectedWd, ByKey(wd));
        var day = await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, "requestDate", bucket: "day"));
        var expectedDay = S.Records.GroupBy(x => { var (y, m, d) = Jalali.Parts(x.CreatedAt); return $"{y:0000}-{m:00}-{d:00}"; }).ToDictionary(g => g.Key, g => (decimal)g.Count());
        Assert.All(expectedDay, kv => Assert.Equal(kv.Value, ByKey(day).GetValueOrDefault(kv.Key)));
    }

    /// <summary>
    /// Until June 1935 (1314) Tehran's clock is its mean time, +03:25:44, which the calendar, formatJalali and the server's
    /// .NET clock read as +03:26 (core.tehran_time, the day, month, quarter and year buckets). The hour, weekday and week
    /// buckets read the same clock: an instant within those 16 seconds of a full hour or of Saturday's midnight falls in the
    /// hour, on the day and in the week the records list shows it in — a date-only value stays on its own day.
    /// </summary>
    [DbFact]
    public async Task HourWeekdayAndWeekBucketsReadTheCalendarsClock()
    {
        var db = fx.App.Database.Db;
        static DateTime U(int y, int mo, int d, int h, int mi, int s) => new(y, mo, d, h, mi, s, DateTimeKind.Utc);
        var saturday = U(1930, 6, 13, 20, 34, 10);
        Assert.Equal(new DateTime(1930, 6, 14, 0, 0, 10), Jalali.ToTehran(saturday)); // PostgreSQL's own: Friday 23:59:54
        var wrong = new List<string>();
        foreach (var at in new[]
        {
            saturday, U(1930, 6, 13, 20, 33, 59), U(1930, 6, 15, 21, 34, 5), U(1930, 6, 15, 21, 33, 50),
            U(2021, 6, 16, 19, 29, 59), U(2021, 6, 16, 19, 30, 0), U(2025, 12, 5, 20, 29, 59), U(2025, 12, 5, 20, 30, 0),
        })
        {
            var sql = await db.One<(int Hour, int Weekday, string Week, string Day)>(
                "select rpt.hour(@at), rpt.weekday(@at), rpt.jalali_week(@at), core.jalali_date(@at)", new { at });
            var local = Jalali.ToTehran(at);
            var calendar = (local.Hour, Periods.WeekdayIndex(local), Buckets.KeyOf("week", at), Buckets.KeyOf("day", at));
            if (sql != calendar) wrong.Add($"{at:O}: SQL {sql}, the calendar {calendar}");
        }

        // a report over a record registered at that instant, its request date the same Saturday (a date-only value)
        var record = S.Records[0];
        var (createdAt, requestDate) = await db.One<(DateTime, string?)>("select created_at, data->>'requestDate' from forms.records where id = @id", new { id = record.Id });
        await db.Exec("update forms.records set created_at = @saturday, data = jsonb_set(data, '{requestDate}', '\"1930-06-14\"') where id = @id", new { saturday, id = record.Id });
        try
        {
            async Task<string> Bucket(string field, string bucket)
            {
                var spec = ReportsFixture.Spec(ReportSeed.Dataset, field, bucket: bucket);
                spec.Filters = JsonNode.Parse("""{"field":"number","op":"eq","value":"L-0000"}""");
                return string.Join(",", (await fx.Run(S.Admin, spec)).Rows.Where(x => N(x["m0"]) > 0).Select(x => x["d0"]!.ToString()));
            }
            foreach (var (field, bucket, expected) in new[]
            {
                ("createdAt", "hour", "0"), ("createdAt", "weekday", "0"), ("createdAt", "week", "1309-03-24"), ("createdAt", "day", "1309-03-24"),
                ("requestDate", "weekday", "0"), ("requestDate", "week", "1309-03-24"), ("requestDate", "day", "1309-03-24"),
            })
                if (await Bucket(field, bucket) is var got && got != expected) wrong.Add($"report of {field} by {bucket}: {got}, the calendar {expected}");
        }
        finally
        {
            await db.Exec("""
                update forms.records set created_at = @createdAt,
                  data = case when @requestDate::text is null then data - 'requestDate' else jsonb_set(data, '{requestDate}', to_jsonb(@requestDate::text)) end
                where id = @id
                """, new { createdAt, requestDate, id = record.Id });
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [DbFact]
    public async Task RowSecurityTrimsEveryNumber()
    {
        var spec = ReportsFixture.Spec(ReportSeed.Dataset, "branch", "sum", "amount");
        // row filter branch = tehran (the shared record has its own ACL and is not theirs)
        var tehran = await fx.Run(S.TehranReader, spec);
        var expected = S.Records.Where(x => x.Branch == "tehran" && !x.Shared).ToList();
        Assert.Equal(["tehran"], ByKey(tehran).Keys.ToArray());
        Assert.Equal(expected.Sum(x => x.Amount), N(tehran.Totals!["m0"]));

        // the outsider reads exactly the one record shared with them item-level
        var outsider = await fx.Run(S.Outsider, ReportsFixture.Spec(ReportSeed.Dataset));
        Assert.Equal(1, N(outsider.Rows[0]["m0"]));

        // people who may only submit see their own submissions
        var mine = await fx.Run(S.Submitter, ReportsFixture.Spec(ReportSeed.Dataset));
        Assert.Equal(S.Records.Count(x => x.CreatedBy == S.Submitter), N(mine.Rows[0]["m0"]));

        // no access at all: the dataset does not exist for them
        var e = await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Nobody, ReportsFixture.Spec(ReportSeed.Dataset)));
        Assert.Equal(404, e.Status);
        var catalog = fx.App.Services.GetRequiredService<Catalog>();
        var visible = await catalog.Visible(fx.Engine.Context(ReportSeed.Who(S.Nobody)));
        Assert.DoesNotContain(visible, v => v.Dataset.Key == ReportSeed.Dataset);
        Assert.DoesNotContain(visible, v => v.Dataset.Key is "audit" or "aiUsage");
        var adminVisible = await catalog.Visible(fx.Engine.Context(ReportSeed.Who(S.Admin)));
        Assert.Contains(adminVisible, v => v.Dataset.Key == "audit");

        // processes: monitors see every case, participants only theirs
        var all = await fx.Run(S.Monitor, ReportsFixture.Spec("instances"));
        Assert.Equal(48, N(all.Rows[0]["m0"]));
        var clerk2 = await fx.Run(S.Clerk2, ReportsFixture.Spec("instances"));
        Assert.Equal(S.Instances.Count(i => i.Variant is "reject" or "deviate" or "open"), N(clerk2.Rows[0]["m0"]));
        // a candidate of a step someone else already took is not part of the case (the open step is Clerk2's)
        var clerk1 = await fx.Run(S.Clerk1, ReportsFixture.Spec("instances"));
        Assert.Equal(S.Instances.Count(i => i.Initiator == S.Clerk1 || i.Variant is "approve" or "rework"), N(clerk1.Rows[0]["m0"]));
        var reader = await fx.Run(S.TehranReader, ReportsFixture.Spec("tasks"));
        Assert.Equal(0, N(reader.Rows[0]["m0"]));
    }

    [DbFact]
    public async Task SensitiveFieldsAreMaskedAndProtected()
    {
        var spec = new QuerySpec { Dataset = ReportSeed.Dataset, Dimensions = [new() { Field = "number" }, new() { Field = "nationalCode" }], Limit = 5 };
        var masked = await fx.Run(S.Analyst, spec);
        Assert.All(masked.Rows, r => Assert.StartsWith("••••", r["d1"]!.ToString()));
        Assert.True(masked.Columns[1].Masked);
        var raw = await fx.Run(S.Admin, spec);
        Assert.All(raw.Rows, r => Assert.Matches("^00\\d{8}$", r["d1"]!.ToString()));

        // grouping by the masked value never reveals more than the mask; filters and value aggregations are refused
        var bad = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Measures = [new() { Agg = "count" }],
            Filters = JsonNode.Parse("""{"field":"nationalCode","op":"startsWith","value":"0000"}"""),
        };
        var e = await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Analyst, bad));
        Assert.Equal(422, e.Status);
        var distinct = new QuerySpec { Dataset = ReportSeed.Dataset, Measures = [new() { Agg = "count_distinct", Field = "nationalCode" }] };
        Assert.Equal(422, (await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Analyst, distinct))).Status);
        Assert.Equal(180, N((await fx.Run(S.Admin, distinct)).Rows[0]["m0"]));
    }

    [DbFact]
    public async Task InjectionAttemptsNeverReachSql()
    {
        // identifiers come only from the catalogue
        foreach (var field in new[] { "amount'); drop table forms.records; --", "data->>'amount'", "r.created_by", "1;select 1" })
        {
            var e = await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset, field)));
            Assert.Equal(422, e.Status);
        }
        var bucket = ReportsFixture.Spec(ReportSeed.Dataset, "createdAt", bucket: "day); drop table x; --");
        Assert.Equal(422, (await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Admin, bucket))).Status);
        var sort = ReportsFixture.Spec(ReportSeed.Dataset, "branch");
        sort.Sort = [new SortSpec { By = "1; drop table forms.records", Dir = "desc" }];
        Assert.Equal(422, (await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Admin, sort))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Admin, ReportsFixture.Spec("forms.records r; --")))).Status);

        // values are parameters: they match nothing instead of running
        var value = ReportsFixture.Spec(ReportSeed.Dataset);
        value.Filters = JsonNode.Parse("""{"any":[{"field":"branch","op":"eq","value":"x'); delete from forms.records; --"},{"field":"applicantName","op":"contains","value":"' or 1=1 --"}]}""");
        var r = await fx.Run(S.Admin, value);
        Assert.Equal(0, N(r.Rows[0]["m0"]));
        Assert.Equal(180, N((await fx.Run(S.Admin, ReportsFixture.Spec(ReportSeed.Dataset))).Rows[0]["m0"]));

        // the compiled SQL never contains the value text
        var (ds, scope) = await fx.Engine.Resolve(fx.Engine.Context(ReportSeed.Who(S.Admin)), ReportSeed.Dataset);
        var q = QueryCompiler.Compile(ds, value, scope, new Raval.Core.Conditions.ConditionContext(), null, 1000);
        Assert.DoesNotContain("delete from forms.records", q.Sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1=1", q.Sql);
        Assert.Contains(q.Params.Values.Values, v => v is string sv && sv.Contains("delete from forms.records"));
    }

    [DbFact]
    public async Task TimeRangesCompareAndOthers()
    {
        var now = DateTime.UtcNow;
        var spec = ReportsFixture.Spec(ReportSeed.Dataset);
        spec.TimeRange = new TimeRangeSpec { Preset = "last_30_days" };
        spec.Compare = "previous_period";
        var r = await fx.Run(S.Admin, spec);
        var p = Periods.Resolve(spec.TimeRange, now)!;
        // the current period is not over: it is compared with the same elapsed part of the previous one
        var prev = r.ComparePeriod!;
        Assert.Equal(Periods.Previous(p, "previous_period").From, prev.From);
        Assert.True(Math.Abs((prev.To - now.AddDays(-30)).TotalMinutes) < 2, $"previous period ends {prev.To:O}");
        Assert.EndsWith("تا روز مشابه", prev.Label);
        var cur = S.Records.Count(x => x.CreatedAt >= p.From && x.CreatedAt < p.To);
        var before = S.Records.Count(x => x.CreatedAt >= prev.From && x.CreatedAt < prev.To);
        Assert.Equal(cur, N(r.Rows[0]["m0"]));
        Assert.Equal(before, N(r.Rows[0]["m0Prev"]));

        // Jalali custom range with Persian digits
        var custom = ReportsFixture.Spec(ReportSeed.Dataset);
        var from = Jalali.Parts(now.AddDays(-100));
        var to = Jalali.Parts(now.AddDays(-50));
        custom.TimeRange = new TimeRangeSpec { Preset = "custom", From = PersianText.ToPersianDigits($"{from.Year}/{from.Month:00}/{from.Day:00}"), To = $"{to.Year}/{to.Month:00}/{to.Day:00}" };
        var cp = Periods.Resolve(custom.TimeRange, now)!;
        Assert.Equal(S.Records.Count(x => x.CreatedAt >= cp.From && x.CreatedAt < cp.To), N((await fx.Run(S.Admin, custom)).Rows[0]["m0"]));

        // top 2 branches + «سایر» with the rest
        var top = ReportsFixture.Spec(ReportSeed.Dataset, "branch");
        top.Limit = 2;
        top.Others = true;
        var t = await fx.Run(S.Admin, top);
        Assert.True(t.Truncated);
        Assert.Equal(3, t.Rows.Count);
        Assert.Equal("سایر", t.Rows[^1]["d0Label"]!.ToString());
        Assert.Equal(180, t.Rows.Sum(x => N(x["m0"])));

        // comparison by category: previous year aligned on the same branches
        var byBranch = ReportsFixture.Spec(ReportSeed.Dataset, "branch");
        byBranch.TimeRange = new TimeRangeSpec { Preset = "last_n", Last = 3, Unit = "month" };
        byBranch.Compare = "previous_period";
        var bb = await fx.Run(S.Admin, byBranch);
        var bp = bb.ComparePeriod!;
        foreach (var row in bb.Rows)
            Assert.Equal(S.Records.Count(x => x.Branch == row["d0"]!.ToString() && x.CreatedAt >= bp.From && x.CreatedAt < bp.To), N(row["m0Prev"]));
    }

    [DbFact]
    public async Task AGroupingsStagesKeepTheirOrderWhateverTheRowsOrder()
    {
        // a select's stages are its options in their order, however the rows are sorted
        var branches = await fx.Run(S.Analyst, new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Dimensions = [new() { Field = "branch" }], Measures = [new() { Agg = "count" }], Sort = [new() { By = "m0", Dir = "asc" }],
        });
        Assert.Equal(["mashhad", "isfahan", "tehran"], branches.Rows.Select(r => r["d0"]!.ToString()));
        Assert.Equal(["tehran", "isfahan", "mashhad"], branches.Stages);

        // process steps by when they come in their cases: «بررسی کارشناس» (56, done twice in a rework) is listed before «شروع» (48)
        // but comes after it; the end comes last
        var steps = await fx.Run(S.Monitor, new QuerySpec { Dataset = "activity", Dimensions = [new() { Field = "node" }], Measures = [new() { Agg = "count" }] });
        Assert.Equal("بررسی کارشناس", steps.Rows[0]["d0"]!.ToString());
        Assert.Equal(["شروع", "بررسی کارشناس"], steps.Stages!.Take(2));
        Assert.Equal("پایان", steps.Stages![^1]);
        Assert.Equal(steps.Rows.Select(r => r["d0"]!.ToString()).Order(), steps.Stages!.Order());
        Assert.True(steps.Stages!.IndexOf("تأیید رئیس") > steps.Stages.IndexOf("بررسی کارشناس"));
        var tasks = await fx.Run(S.Monitor, new QuerySpec { Dataset = "tasks", Dimensions = [new() { Field = "step" }], Measures = [new() { Agg = "count" }] });
        Assert.Equal("بررسی کارشناس", tasks.Stages![0]);

        // no stages for a grouping without them (people), by a time bucket, or by two groupings
        Assert.Null((await fx.Run(S.Monitor, new QuerySpec { Dataset = "tasks", Dimensions = [new() { Field = "assignee" }], Measures = [new() { Agg = "count" }] })).Stages);
        Assert.Null((await fx.Run(S.Analyst, ReportsFixture.Spec(ReportSeed.Dataset, "createdAt", bucket: "jalali_month"))).Stages);
        Assert.Null((await fx.Run(S.Monitor, new QuerySpec
        {
            Dataset = "activity", Dimensions = [new() { Field = "node" }, new() { Field = "actor" }], Measures = [new() { Agg = "count" }],
        })).Stages);

        // a funnel draws every stage: two to ten of them, never the top groups of a cut list
        var funnel = new QuerySpec { Dataset = "activity", Dimensions = [new() { Field = "node" }], Measures = [new() { Agg = "count" }], Chart = "funnel" };
        Assert.Equal("funnel", ChartAdvisor.Recommend(funnel, steps).Type);
        funnel.Limit = 3;
        var cut = await fx.Run(S.Monitor, funnel);
        Assert.True(cut.Truncated);
        Assert.False(ChartAdvisor.Fits("funnel", funnel, cut));
        var instead = ChartAdvisor.Recommend(funnel, cut);
        Assert.NotEqual("funnel", instead.Type);
        Assert.StartsWith("نمودار قیفی برای این نتیجه مناسب نیست", instead.Reason);
    }

    [DbFact]
    public async Task ProcessDatasetsMeasureDurationsAndCache()
    {
        var spec = new QuerySpec { Dataset = "instances", Dimensions = [new() { Field = "status" }], Measures = [new() { Agg = "count" }, new() { Agg = "avg", Field = "durationHours" }] };
        var r = await fx.Run(S.Monitor, spec);
        var completed = r.Rows.First(x => x["d0"]!.ToString() == "completed");
        Assert.Equal(S.Instances.Count(i => i.Status == "completed"), N(completed["m0"]));
        Assert.Equal("پایان‌یافته", completed["d0Label"]!.ToString());
        Assert.True(N(completed["m1"]) > 0);
        Assert.False(r.Cached);
        var again = await fx.Run(S.Monitor, spec);
        Assert.True(again.Cached);

        var tasks = new QuerySpec { Dataset = "tasks", Dimensions = [new() { Field = "assignee" }], Measures = [new() { Agg = "count" }], Filters = JsonNode.Parse("""{"field":"status","op":"eq","value":"open"}""") };
        var open = await fx.Run(S.Monitor, tasks);
        Assert.Single(open.Rows);
        Assert.Equal("مریم احمدی", open.Rows[0]["d0Label"]!.ToString());
        Assert.Equal(S.Instances.Count(i => i.Variant == "open"), N(open.Rows[0]["m0"]));

        // «my tasks»: isMe on the assignee
        var mine = new QuerySpec { Dataset = "tasks", Measures = [new() { Agg = "count" }], Filters = JsonNode.Parse("""{"field":"assignee","op":"isMe"}""") };
        var clerk1Tasks = await fx.Run(S.Clerk1, mine);
        Assert.Equal(S.Instances.Sum(i => i.Variant switch { "approve" => 1, "rework" => 2, _ => 0 }), N(clerk1Tasks.Rows[0]["m0"]));

        // listing rows (no measures)
        var list = await fx.Run(S.Monitor, new QuerySpec { Dataset = "instances", Dimensions = [new() { Field = "number" }, new() { Field = "startedAt" }], Limit = 3 });
        Assert.Equal(3, list.Rows.Count);
        Assert.True(list.Truncated);
    }

    [DbFact]
    public async Task FiltersTakeOnlyOperatorsThatFitTheField()
    {
        QuerySpec Filtered(string dataset, string filter) => new() { Dataset = dataset, Measures = [new() { Agg = "count" }], Filters = JsonNode.Parse(filter) };
        // documents' tags are a list: «برابر»، «یکی از» or comparisons cannot apply to it (they were a database error, 503)
        foreach (var filter in new[]
                 {
                     """{"field":"tags","op":"eq","value":"قرارداد"}""", """{"field":"tags","op":"in","value":["قرارداد","بخشنامه"]}""",
                     """{"field":"tags","op":"gt","value":"الف"}""", """{"any":[{"field":"status","op":"eq","value":"published"},{"field":"tags","op":"ne","value":"x"}]}""",
                 })
        {
            var e = await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Admin, Filtered("documents", filter)));
            Assert.Equal(422, e.Status);
            Assert.Contains("چندمقداری", string.Join(" ", e.Errors!.Values.SelectMany(x => x)));
        }
        // «in the last n days» is for dates only
        Assert.Equal(422, (await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Admin, Filtered(ReportSeed.Dataset, """{"field":"branch","op":"withinLastDays","value":7}""")))).Status);
        // the operators of lists work
        foreach (var filter in new[] { """{"field":"tags","op":"contains","value":"قرارداد"}""", """{"field":"tags","op":"notEmpty"}""" })
            Assert.Equal(0, N((await fx.Run(S.Admin, Filtered("documents", filter))).Rows[0]["m0"]));

        // the model's «tags = …» is read as «contains»; a question never fails with a database error
        fx.App.Ai.Responder = req => req.JsonSchema is null ? "" : """
            {"dataset":"documents","measures":[{"agg":"count","field":"none"}],"dimensions":[],
             "filters":[{"field":"tags","op":"eq","value":"قرارداد"},{"field":"tags","op":"in","value":["بخشنامه","آیین‌نامه"]}],"timePreset":"none","sort":"none","chart":"auto","compare":"none"}
            """;
        try
        {
            var admin = await fx.Client("rpt_admin");
            var answer = await admin.PostJson("/api/reports/nl", new { question = "تعداد اسناد با برچسب قرارداد" });
            Assert.True(answer["ok"]!.GetValue<bool>());
            Assert.Equal("ai", answer["source"]!.ToString());
            var filters = answer["spec"]!["filters"]!["all"]!.AsArray();
            Assert.Equal("contains", filters[0]!["op"]!.ToString());
            Assert.Equal(["contains", "contains"], filters[1]!["any"]!.AsArray().Select(x => x!["op"]!.ToString()));
        }
        finally { fx.App.Ai.Responder = null; }
    }

    private string Number(SeedRecord r) => $"L-{S.Records.IndexOf(r):D4}";

    [DbFact]
    public async Task AListReadsItsRowsAPageAtATimeWithTheirTotal()
    {
        // the analyst's home loans with more columns than a report groups by, the largest first
        string[] columns = ["number", "applicantName", "branch", "amount", "loanType", "decision", "installments", "requestDate", "vip", "createdAt"];
        var spec = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Dimensions = [.. columns.Select(c => new DimensionSpec { Field = c })],
            Filters = JsonNode.Parse("""{"field":"loanType","op":"eq","value":"home"}"""),
            Sort = [new() { By = "amount", Dir = "desc" }, new() { By = "number", Dir = "asc" }],
        };
        var expected = S.Records.Where(x => !x.Shared && x.LoanType == "home").OrderByDescending(x => x.Amount).ThenBy(Number, StringComparer.Ordinal).ToList();
        Assert.Equal(60, expected.Count);

        var pages = new List<QueryResult>();
        for (var offset = 0; offset < 85; offset += 25) pages.Add(await fx.Run(S.Analyst, spec, page: new ListPage(offset, 25)));
        Assert.Equal([25, 25, 10, 0], pages.Select(p => p.Rows.Count));
        Assert.All(pages, p => Assert.Equal(((long?)60, (int?)25), (p.Total, p.PageSize)));
        Assert.Equal([0, 25, 50, 75], pages.Select(p => p.Offset ?? -1));
        // the pages are the list in its order, each row once
        Assert.Equal(expected.Select(Number), pages.SelectMany(p => p.Rows).Select(r => r["d0"]!.ToString()));

        // its values as anywhere else: numbers, option labels, «بله/خیر», Jalali dates (with the time where it has one)
        var top = expected[0];
        var first = pages[0].Rows[0];
        Assert.Equal(("number", top.Amount), (pages[0].Columns[3].Type, N(first["d3"])));
        Assert.Equal(top.Branch switch { "tehran" => "تهران", "isfahan" => "اصفهان", _ => "مشهد" }, first["d2Label"]!.ToString());
        Assert.Equal(("مسکن", top.Vip ? "بله" : "خیر"), (first["d4Label"]!.ToString(), first["d8Label"]!.ToString()));
        Assert.Equal(Jalali.Format(Jalali.FromTehran(Jalali.ToTehran(top.CreatedAt).Date), persianDigits: true), first["d7Label"]!.ToString());
        Assert.Equal(Jalali.Format(top.CreatedAt, withTime: true, persianDigits: true), first["d9Label"]!.ToString());

        // read whole (an Excel file, a delivery): every row, as many as its limit
        var whole = await fx.Run(S.Analyst, spec);
        Assert.Equal((60, (long?)60, (int?)null, false), (whole.Rows.Count, whole.Total, whole.Offset, whole.Truncated));
        spec.Limit = 30;
        var limited = await fx.Run(S.Analyst, spec);
        Assert.Equal((30, (long?)30, true), (limited.Rows.Count, limited.Total, limited.Truncated));
        Assert.Equal(expected.Take(30).Select(Number), limited.Rows.Select(r => r["d0"]!.ToString()));
        // a page reads no row past the limit
        var last = await fx.Run(S.Analyst, spec, page: new ListPage(25, 25));
        Assert.Equal((5, (long?)30), (last.Rows.Count, last.Total));
        Assert.Equal(expected.Skip(25).Take(5).Select(Number), last.Rows.Select(r => r["d0"]!.ToString()));
        var beyond = await fx.Run(S.Analyst, spec, page: new ListPage(50, 25));
        Assert.Equal((0, (long?)30), (beyond.Rows.Count, beyond.Total));

        // up to twenty columns; no comparison with the previous period (it compares figures)
        var wide = new QuerySpec { Dataset = ReportSeed.Dataset, Dimensions = [.. Enumerable.Repeat("branch", 20).Select(f => new DimensionSpec { Field = f })] };
        Assert.Equal(20, (await fx.Run(S.Analyst, wide, page: new ListPage(0, 5))).Columns.Count);
        wide.Dimensions.Add(new DimensionSpec { Field = "amount" });
        Assert.Equal(422, (await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Analyst, wide))).Status);
        var compared = new QuerySpec
        {
            Dataset = ReportSeed.Dataset, Dimensions = [new() { Field = "number" }], Compare = "previous_period", TimeRange = new TimeRangeSpec { Preset = "this_year" },
        };
        Assert.Equal(422, (await Assert.ThrowsAsync<ApiException>(() => fx.Run(S.Analyst, compared))).Status);
        // a report of figures is never read a page at a time: the page is ignored
        var grouped = await fx.Run(S.Analyst, ReportsFixture.Spec(ReportSeed.Dataset, "branch"), page: new ListPage(1, 1));
        Assert.Equal((3, (long?)null), (grouped.Rows.Count, grouped.Total));
    }
}
