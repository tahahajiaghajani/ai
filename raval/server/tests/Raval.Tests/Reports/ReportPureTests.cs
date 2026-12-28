using System.Text.Json.Nodes;
using Raval.Core.Persian;
using Raval.Modules.Reports;

namespace Raval.Tests.Reports;

/// <summary>Jalali periods and buckets, the Persian question parser, chart advice, narratives and schedules (no database).</summary>
public class ReportPureTests
{
    // 1405/09/10 (Tuesday) 15:30 Tehran
    private static readonly DateTime Now = Jalali.ToUtc(1405, 9, 10, 15, 30);

    public static readonly DatasetDef Loan = FormDatasets.Build(new FormRow
    {
        Id = Guid.NewGuid(), Key = "loan", Title = "درخواست وام", Status = "published", WorkspaceId = Guid.NewGuid(), SecurableId = Guid.NewGuid(),
        CurrentVersion = 1, Schema = ReportSeed.Schema, Settings = new JsonObject(),
    }, null);

    private static readonly Scope Full = new() { ViewSensitive = true };
    private static readonly List<(DatasetDef Dataset, Scope Scope)> Catalog = [.. SystemDatasets.All.Select(d => (d, Full)), (Loan, Full)];

    private static readonly Dictionary<string, IReadOnlyList<OptionDef>> Values = new()
    {
        ["assigneeUnit"] = [new("u-teh", "شعبه ونک"), new("u-isf", "شعبه اصفهان")],
        ["orgUnit"] = [new("u-teh", "شعبه ونک"), new("u-isf", "شعبه اصفهان")],
        ["assignee"] = [new("user-1", "علی رضایی"), new("user-2", "مریم احمدی")],
    };

    private static NlParse Parse(string q)
    {
        var c = NlParser.ChooseDataset(q, Catalog);
        Assert.True(c is not null, $"no dataset for «{q}»");
        var p = NlParser.Parse(q, c!.Value.Dataset, c.Value.Scope, Values, Now);
        Assert.NotNull(p.Spec);
        return p;
    }

    private static List<JsonObject> Leaves(QuerySpec s) => (s.Filters?["all"] as JsonArray ?? []).OfType<JsonObject>().ToList();
    private static JsonObject? Filter(QuerySpec s, string field) => Leaves(s).FirstOrDefault(f => f.Str("field") == field);

    // ------------------------------------------------------------------------------------------ periods & buckets
    [Fact]
    public void JalaliPeriods()
    {
        var month = Periods.Resolve(new TimeRangeSpec { Preset = "this_month" }, Now)!;
        Assert.Equal(Jalali.ToUtc(1405, 9, 1), month.From);
        Assert.Equal(Jalali.ToUtc(1405, 10, 1), month.To);
        Assert.Equal("ماه جاری (آذر ۱۴۰۵)", month.Label);
        var prev = Periods.Previous(month, "previous_period");
        Assert.Equal((Jalali.ToUtc(1405, 8, 1), Jalali.ToUtc(1405, 9, 1)), (prev.From, prev.To));
        Assert.Equal("آبان ۱۴۰۵", prev.Label);
        var lastYear = Periods.Previous(month, "previous_year");
        Assert.Equal((Jalali.ToUtc(1404, 9, 1), Jalali.ToUtc(1404, 10, 1)), (lastYear.From, lastYear.To));

        var year = Periods.Resolve(new TimeRangeSpec { Preset = "this_year" }, Now)!;
        Assert.Equal((Jalali.ToUtc(1405, 1, 1), Jalali.ToUtc(1406, 1, 1)), (year.From, year.To));
        Assert.Equal("سال ۱۴۰۴", Periods.Previous(year, "previous_period").Label);
        var quarter = Periods.Resolve(new TimeRangeSpec { Preset = "this_quarter" }, Now)!;
        Assert.Equal((Jalali.ToUtc(1405, 7, 1), Jalali.ToUtc(1405, 10, 1)), (quarter.From, quarter.To));
        Assert.Contains("پاییز ۱۴۰۵", quarter.Label);
        var lastQuarter = Periods.Resolve(new TimeRangeSpec { Preset = "last_quarter" }, Now)!;
        Assert.Equal(Jalali.ToUtc(1405, 4, 1), lastQuarter.From);

        // weeks start on Saturday: 1405/09/10 is a Tuesday, its week began on 1405/09/07
        var week = Periods.Resolve(new TimeRangeSpec { Preset = "this_week" }, Now)!;
        Assert.Equal(Jalali.ToUtc(1405, 9, 7), week.From);
        Assert.Equal(Jalali.ToUtc(1405, 9, 14), week.To);
        var days = Periods.Resolve(new TimeRangeSpec { Preset = "last_n", Last = 30, Unit = "day" }, Now)!;
        Assert.Equal(Jalali.ToUtc(1405, 9, 11), days.To);
        Assert.Equal(30, (days.To - days.From).TotalDays, 3);
        var months = Periods.Resolve(new TimeRangeSpec { Last = 6, Unit = "month" }, Now)!;
        Assert.Equal((Jalali.ToUtc(1405, 4, 1), Jalali.ToUtc(1405, 10, 1)), (months.From, months.To));
        var spring = Periods.Resolve(new TimeRangeSpec { JalaliYear = 1405, JalaliQuarter = 1 }, Now)!;
        Assert.Equal("بهار ۱۴۰۵", spring.Label);
        var custom = Periods.Resolve(new TimeRangeSpec { Preset = "custom", From = "۱۴۰۵/۰۱/۰۱", To = "1405/03/31" }, Now)!;
        Assert.Equal((Jalali.ToUtc(1405, 1, 1), Jalali.ToUtc(1405, 4, 1)), (custom.From, custom.To));
        Assert.Equal("بهار ۱۴۰۵", custom.Label);
        var iso = Periods.Resolve(new TimeRangeSpec { From = "2026-03-21", To = "2026-03-21" }, Now)!;
        Assert.Equal(Jalali.ToUtc(1405, 1, 1), iso.From);
        Assert.Null(Periods.Resolve(new TimeRangeSpec { Preset = "all" }, Now));
    }

    [Fact]
    public void BucketKeysLabelsAndSequences()
    {
        var t = Jalali.ToUtc(1405, 9, 10, 10, 0);
        Assert.Equal("1405-09-10", Buckets.KeyOf("day", t));
        Assert.Equal("1405-09-07", Buckets.KeyOf("week", t));
        Assert.Equal("1405-09", Buckets.KeyOf("jalali_month", t));
        Assert.Equal("1405-Q3", Buckets.KeyOf("jalali_quarter", t));
        Assert.Equal("آذر ۱۴۰۵", Buckets.KeyLabel("jalali_month", "1405-09"));
        Assert.Equal("زمستان ۱۴۰۴", Buckets.KeyLabel("jalali_quarter", "1404-Q4"));
        Assert.Equal("۱۴۰۵/۰۹/۱۰", Buckets.KeyLabel("day", "1405-09-10"));
        Assert.Equal("شنبه", Buckets.KeyLabel("weekday", 0));
        Assert.Equal("جمعه", Buckets.KeyLabel("weekday", 6));
        Assert.Equal("ساعت ۹", Buckets.KeyLabel("hour", 9));
        Assert.Equal("مهر", Buckets.KeyLabel("month_of_year", 7));
        var seq = Buckets.Sequence("jalali_month", Jalali.ToUtc(1404, 11, 15), Jalali.ToUtc(1405, 2, 1));
        Assert.Equal(["1404-11", "1404-12", "1405-01"], seq);
        Assert.Equal(7, Buckets.Sequence("day", Jalali.ToUtc(1405, 9, 7), Jalali.ToUtc(1405, 9, 14)).Count);
        Assert.Equal(Jalali.ToUtc(1405, 9, 7), Buckets.StartOf("week", "1405-09-07"));
    }

    // ------------------------------------------------------------------------------------------ Persian parser
    [Fact]
    public void ParserDatasetsMeasuresAndGroupings()
    {
        var p = Parse("تعداد پرونده‌ها به تفکیک وضعیت");
        Assert.Equal("instances", p.Spec!.Dataset);
        Assert.Equal("count", p.Spec.Measures.Single().Agg);
        Assert.Equal("status", p.Spec.Dimensions.Single().Field);
        Assert.True(p.Confidence >= 0.8, $"confidence {p.Confidence}");

        p = Parse("میانگین مدت انجام کارها به تفکیک مرحله در سه ماه اخیر");
        Assert.Equal("tasks", p.Spec!.Dataset);
        Assert.Equal(("avg", "durationHours"), (p.Spec.Measures[0].Agg, p.Spec.Measures[0].Field));
        Assert.Equal("step", p.Spec.Dimensions.Single().Field);
        Assert.Equal(("last_n", 3, "month"), (p.Spec.TimeRange!.Preset, p.Spec.TimeRange.Last, p.Spec.TimeRange.Unit));

        p = Parse("مجموع مبلغ وام‌های تأیید شده به تفکیک شعبه در سال ۱۴۰۴");
        Assert.Equal(ReportSeed.Dataset, p.Spec!.Dataset);
        Assert.Equal(("sum", "amount"), (p.Spec.Measures[0].Agg, p.Spec.Measures[0].Field));
        Assert.Equal("branch", p.Spec.Dimensions.Single().Field);
        Assert.Equal("approved", Filter(p.Spec, "decision")!["value"]!.ToString());
        Assert.Equal(1404, p.Spec.TimeRange!.JalaliYear);

        p = Parse("توزیع وام‌ها بر اساس نتیجه بررسی");
        Assert.Equal("decision", p.Spec!.Dimensions.Single().Field);

        p = Parse("تعداد اسناد به تفکیک کتابخانه");
        Assert.Equal(("documents", "library"), (p.Spec!.Dataset, p.Spec.Dimensions.Single().Field));

        p = Parse("تعداد کاربران فعال به تفکیک واحد");
        Assert.Equal(("users", "orgUnit"), (p.Spec!.Dataset, p.Spec.Dimensions.Single().Field));
        Assert.Equal("active", Filter(p.Spec, "status")!["value"]!.ToString());

        p = Parse("تعداد وام‌ها به تفکیک نوع وام و شعبه به صورت انباشته");
        Assert.Equal(["loanType", "branch"], p.Spec!.Dimensions.Select(d => d.Field));
        Assert.Equal("stacked", p.Spec.Chart);
        Assert.Empty(p.Unknown);

        p = Parse("بیشترین مبلغ وام");
        Assert.Equal(("max", "amount"), (p.Spec!.Measures[0].Agg, p.Spec.Measures[0].Field));
        Assert.Empty(p.Spec.Dimensions);

        p = Parse("میانگین مبلغ وام در هر شعبه به صورت ستونی");
        Assert.Equal(("avg", "amount", "branch", "bar"), (p.Spec!.Measures[0].Agg, p.Spec.Measures[0].Field, p.Spec.Dimensions.Single().Field, p.Spec.Chart));
    }

    [Fact]
    public void ParserTimeBucketsAndRanges()
    {
        var p = Parse("روند ماهانه پرونده‌های امسال");
        Assert.Equal(("startedAt", "jalali_month"), (p.Spec!.Dimensions[0].Field, p.Spec.Dimensions[0].Bucket));
        Assert.Equal("this_year", p.Spec.TimeRange!.Preset);

        p = Parse("روند روزانه ثبت وام در ۳۰ روز اخیر");
        Assert.Equal(ReportSeed.Dataset, p.Spec!.Dataset);
        Assert.Equal("day", p.Spec.Dimensions[0].Bucket);
        Assert.Equal((30, "day"), (p.Spec.TimeRange!.Last, p.Spec.TimeRange.Unit));

        p = Parse("از ۱۴۰۵/۰۱/۰۱ تا ۱۴۰۵/۰۳/۳۱ تعداد وام‌ها به تفکیک ماه");
        Assert.Equal("jalali_month", p.Spec!.Dimensions[0].Bucket);
        var period = Periods.Resolve(p.Spec.TimeRange, Now)!;
        Assert.Equal((Jalali.ToUtc(1405, 1, 1), Jalali.ToUtc(1405, 4, 1)), (period.From, period.To));

        p = Parse("تعداد وام ها به تفکیک روزهای هفته");
        Assert.Equal("weekday", p.Spec!.Dimensions[0].Bucket);

        p = Parse("کارهای ایجادشده در خرداد");
        Assert.Equal((1405, 3), (p.Spec!.TimeRange!.JalaliYear, p.Spec.TimeRange.JalaliMonth));
        p = Parse("پرونده‌های زمستان");
        Assert.Equal((1404, 4), (p.Spec!.TimeRange!.JalaliYear, p.Spec.TimeRange.JalaliQuarter));
        p = Parse("تعداد کارهای ماه گذشته به صورت هفتگی");
        Assert.Equal(("last_month", "week"), (p.Spec!.TimeRange!.Preset, p.Spec.Dimensions[0].Bucket));

        p = Parse("مقایسه تعداد پرونده‌های این ماه با ماه قبل");
        Assert.Equal(("this_month", "previous_period"), (p.Spec!.TimeRange!.Preset, p.Spec.Compare));
        p = Parse("تعداد پرونده‌ها نسبت به سال قبل");
        Assert.Equal("previous_year", p.Spec!.Compare);
        Assert.NotNull(p.Spec.TimeRange);
    }

    [Fact]
    public void ParserFiltersRankingAndChartWords()
    {
        var p = Parse("۱۰ همکار با بیشترین کار باز");
        Assert.Equal("tasks", p.Spec!.Dataset);
        Assert.Equal("assignee", p.Spec.Dimensions.Single().Field);
        Assert.Equal("open", Filter(p.Spec, "status")!["value"]!.ToString());
        Assert.Equal((10, "desc"), (p.Spec.Limit, p.Spec.Sort.Single().Dir));

        p = Parse("۵ شعبه برتر از نظر مبلغ وام");
        Assert.Equal(("sum", "amount", "branch"), (p.Spec!.Measures[0].Agg, p.Spec.Measures[0].Field, p.Spec.Dimensions.Single().Field));
        Assert.Equal(5, p.Spec.Limit);

        p = Parse("کارهای معوق من");
        Assert.Equal("true", Filter(p.Spec!, "overdue")!["value"]!.ToJsonString());
        Assert.Equal("isMe", Filter(p.Spec!, "assignee")!.Str("op"));

        p = Parse("درصد کارهای معوق");
        Assert.Equal(("avg", "overdue"), (p.Spec!.Measures.Single().Agg, p.Spec.Measures.Single().Field));
        Assert.Null(Filter(p.Spec, "overdue"));
        p = Parse("درصد کارهای انجام شده به موقع");
        Assert.Equal(("avg", "slaMet"), (p.Spec!.Measures.Single().Agg, p.Spec.Measures.Single().Field));

        p = Parse("وام‌های بیشتر از ۱۰۰ میلیون تومان");
        var amount = Filter(p.Spec!, "amount")!;
        Assert.Equal("gt", amount.Str("op"));
        Assert.Equal(1_000_000_000m, (decimal)amount["value"]!.GetValue<decimal>());
        p = Parse("وام‌های بین ۵۰ تا ۱۰۰ میلیون ریال");
        Assert.Equal("between", Filter(p.Spec!, "amount")!.Str("op"));

        p = Parse("تعداد درخواست‌های وام شعبه تهران در ماه گذشته");
        Assert.Equal(ReportSeed.Dataset, p.Spec!.Dataset);
        Assert.Equal("tehran", Filter(p.Spec, "branch")!["value"]!.ToString());
        Assert.Equal("last_month", p.Spec.TimeRange!.Preset);
        p = Parse("وام‌های غیر از تهران");
        Assert.Equal("ne", Filter(p.Spec!, "branch")!.Str("op"));

        p = Parse("کارهای باز بیش از ۳ روز");
        Assert.Equal(("olderThanDays", "3"), (Filter(p.Spec!, "createdAt")!.Str("op"), Filter(p.Spec!, "createdAt")!["value"]!.ToJsonString()));
        p = Parse("کارهایی که مدت انجام آنها بیش از ۲ روز بوده");
        Assert.Equal(48m, Filter(p.Spec!, "durationHours")!["value"]!.GetValue<decimal>());

        p = Parse("پرونده‌های واحد من که لغو شده‌اند");
        Assert.Equal("inMyUnit", Filter(p.Spec!, "orgUnit")!.Str("op"));
        Assert.Equal("cancelled", Filter(p.Spec!, "status")!["value"]!.ToString());

        p = Parse("چه کسی بیشترین کار را انجام داده");
        Assert.Equal(("tasks", "assignee", "desc"), (p.Spec!.Dataset, p.Spec.Dimensions.Single().Field, p.Spec.Sort.Single().Dir));

        p = Parse("کارهای شعبه ونک");
        Assert.Equal("u-teh", Filter(p.Spec!, "assigneeUnit")!["value"]!.ToString());
        p = Parse("کارهای علی رضایی");
        Assert.Equal("user-1", Filter(p.Spec!, "assignee")!["value"]!.ToString());

        p = Parse("نمودار دایره‌ای وام‌ها بر اساس نوع وام");
        Assert.Equal(("pie", "loanType"), (p.Spec!.Chart, p.Spec.Dimensions.Single().Field));
        foreach (var (q, chart) in new[] { ("روند ماهانه پرونده‌ها به صورت خطی", "line"), ("نقشه حرارتی کارها بر اساس روز هفته و ساعت", "heatmap"),
                     ("نمودار قیفی وضعیت پرونده‌ها", "funnel"), ("جدول محوری وام‌ها", "pivot"), ("نمودار راداری وام‌ها", "radar"),
                     ("نمودار حبابی وام‌ها به تفکیک شعبه", "bubble") })
            Assert.Equal(chart, Parse(q).Spec!.Chart);
        Assert.Null(NlParser.ChooseDataset("هوای فردا چطور است", Catalog));
    }

    [Fact]
    public void RequestsAreTheFormNamedForThemNotProcessCases()
    {
        // «درخواست» is only a synonym of process cases, while «درخواست وام» is named for it: the form answers, the cases stay a candidate
        const string q = "تعداد درخواست‌ها به تفکیک ماه";
        var ranked = NlParser.RankDatasets(q, Catalog);
        Assert.Equal(ReportSeed.Dataset, ranked[0].Dataset.Key);
        Assert.Equal(["instances"], NlParser.Alternatives(ranked).Select(m => m.Dataset.Key));
        var p = Parse(q);
        Assert.Equal(ReportSeed.Dataset, p.Spec!.Dataset);
        Assert.Equal(("createdAt", "jalali_month"), (p.Spec.Dimensions.Single().Field, p.Spec.Dimensions.Single().Bucket));

        // what only cases have still picks them, without a doubt
        foreach (var cases in new[] { "تعداد درخواست‌های در جریان", "میانگین مدت رسیدگی درخواست‌ها", "تعداد پرونده‌ها به تفکیک وضعیت" })
        {
            var r = NlParser.RankDatasets(cases, Catalog);
            Assert.Equal("instances", r[0].Dataset.Key);
            Assert.Empty(NlParser.Alternatives(r));
        }
        Assert.Empty(NlParser.Alternatives(NlParser.RankDatasets("تعداد درخواست‌های وام شعبه تهران در ماه گذشته", Catalog)));
        // without such a form «درخواست» still means cases
        Assert.Equal("instances", NlParser.ChooseDataset(q, [.. SystemDatasets.All.Select(d => (d, Full))])!.Value.Dataset.Key);
    }

    [Fact]
    public void ANamedFormReadsItsCasesWordsThatNeverChooseIt()
    {
        // «در جریان» and «مرحلهٔ جاری پرونده» are words of the loan request's case: once the form is named they are its case columns
        // (above, the same words without its name still choose the cases)
        var p = Parse("تعداد درخواست‌های وام در جریان به تفکیک مرحله جاری پرونده");
        Assert.Equal(ReportSeed.Dataset, p.Spec!.Dataset);
        Assert.Equal("active", Filter(p.Spec, "caseStatus")?["value"]?.ToString());
        Assert.Equal("caseStep", p.Spec.Dimensions.Single().Field);
        Assert.True(Loan.Fields.Where(f => f.Key.StartsWith("case", StringComparison.Ordinal)).All(f => f.Related));
        Assert.DoesNotContain(Loan.Fields, f => f.Related && !f.Key.StartsWith("case", StringComparison.Ordinal));
    }

    private static readonly DatasetDef LoanWithIncome = FormDatasets.Build(new FormRow
    {
        Id = Guid.NewGuid(), Key = "loan2", Title = "درخواست وام", Status = "published", WorkspaceId = Guid.NewGuid(), SecurableId = Guid.NewGuid(),
        CurrentVersion = 1, Settings = new JsonObject(), Schema = JsonNode.Parse("""
            {"components":[
              {"type":"currency","key":"amount","label":"مبلغ"},
              {"type":"currency","key":"income","label":"درآمد ماهانه","sensitive":true},
              {"type":"select","key":"loanType","label":"نوع وام","options":[{"value":"home","label":"مسکن"},{"value":"car","label":"خودرو"}]}
            ]}
            """)!.AsObject(),
    }, null);

    [Fact]
    public void AConfidentialFieldIsNamedAsSuchNeverReplacedByAnother()
    {
        var masked = new Scope { ViewSensitive = false };
        foreach (var q in new[] { "مجموع درآمد ماهانه به تفکیک نوع وام", "میانگین درآمد ماهانه درخواست وام" })
        {
            var p = NlParser.Parse(q, LoanWithIncome, masked, null, Now);
            Assert.Null(p.Spec);
            Assert.Contains("«درآمد ماهانه» محرمانه است", p.Refusal);
        }
        // mentioned besides what is asked, it is left out with a note (and «ماهانه» of its name is no monthly grouping)
        var counted = NlParser.Parse("تعداد وام‌ها به تفکیک نوع وام و درآمد ماهانه", LoanWithIncome, masked, null, Now);
        Assert.Equal(["loanType"], counted.Spec!.Dimensions.Select(d => d.Field));
        Assert.Contains(counted.Notes, n => n.Contains("«درآمد ماهانه» محرمانه است"));

        // whoever may see it gets it
        var full = NlParser.Parse("مجموع درآمد ماهانه به تفکیک نوع وام", LoanWithIncome, Full, null, Now);
        Assert.Equal(("sum", "income"), (full.Spec!.Measures.Single().Agg, full.Spec.Measures.Single().Field));
        Assert.Equal(["loanType"], full.Spec.Dimensions.Select(d => d.Field));
        Assert.Null(full.Refusal);

        // a measure the parser does not know is not replaced silently, and unknown words keep the person's spelling
        var unknown = NlParser.Parse("مجموع سودآوری درخواست‌های وام", LoanWithIncome, Full, null, Now);
        Assert.Equal(("sum", "amount"), (unknown.Spec!.Measures.Single().Agg, unknown.Spec.Measures.Single().Field));
        Assert.Equal(["«سودآوری» شناخته نشد؛ مجموع «مبلغ» آمده است."], unknown.Notes);
        Assert.Equal(["سودآوری"], unknown.Unknown);
        var counted2 = NlParser.Parse("مجموع سودآوری به تفکیک نوع وام", LoanWithIncome, Full, null, Now);
        Assert.Equal(["«سودآوری» شناخته نشد؛ تعداد درخواست وام آمده است."], counted2.Notes);
        // a named measure after an unknown word needs no note
        Assert.Empty(NlParser.Parse("مجموع خالص مبلغ به تفکیک نوع وام", LoanWithIncome, Full, null, Now).Notes);
    }

    [Fact]
    public void NumberWordsAndDescriptions()
    {
        var p = Parse("وام‌های بالای دو میلیون و پانصد هزار ریال");
        Assert.Equal(2_500_000m, Filter(p.Spec!, "amount")!["value"]!.GetValue<decimal>());
        p = Parse("ده تای اول شعبه‌ها از نظر تعداد وام");
        Assert.Equal(10, p.Spec!.Limit);
        var text = NlService.Describe(Loan, Parse("مجموع مبلغ وام‌های تأیید شده به تفکیک شعبه در سال ۱۴۰۴").Spec!);
        Assert.Contains("مجموع مبلغ وام", text);
        Assert.Contains("به تفکیک شعبه", text);
        Assert.Contains("سال ۱۴۰۴", text);
        Assert.Contains("نتیجه بررسی: تأیید شده", text);
    }

    [Fact]
    public void AListIsTheRowsTheQuestionAsksFor()
    {
        // «فهرست …»: the rows themselves — what names each, the fields the question names and their date —, filtered as it says
        var p = Parse("فهرست وام‌های بالای ۱۰۰ میلیون تومان با شعبه");
        Assert.True(p.Spec!.IsList);
        Assert.Equal(ReportSeed.Dataset, p.Spec.Dataset);
        Assert.Equal(["number", "branch", "amount", "createdAt"], p.Spec.Dimensions.Select(d => d.Field));
        Assert.Equal(("gt", 1_000_000_000m), (Filter(p.Spec, "amount")!.Str("op"), Filter(p.Spec, "amount")!["value"]!.GetValue<decimal>()));
        Assert.Equal(("table", (int?)null), (p.Spec.Chart, p.Spec.Limit));
        Assert.StartsWith("فهرست درخواست وام با ستون‌های شماره و شعبه", NlService.Describe(Loan, p.Spec));

        // ordered by the largest of a field, as many as asked
        foreach (var q in new[] { "لیست ۱۰ وام اول با بیشترین مبلغ وام", "فهرست ۱۰ وام با بیشترین مبلغ وام" })
        {
            p = Parse(q);
            Assert.True(p.Spec!.IsList);
            Assert.Equal(("amount", "desc", (int?)10), (p.Spec.Sort.Single().By, p.Spec.Sort.Single().Dir, p.Spec.Limit));
            Assert.Equal(["number", "amount", "createdAt"], p.Spec.Dimensions.Select(d => d.Field));
        }

        // no field named: the dataset's own columns
        p = Parse("فهرست کارهای معوق من");
        Assert.True(p.Spec!.IsList);
        Assert.Equal("tasks", p.Spec.Dataset);
        Assert.Equal(Raval.Modules.Reports.Catalog.ListFields(SystemDatasets.All.Single(d => d.Key == "tasks")), p.Spec.Dimensions.Select(d => d.Field));
        Assert.Equal("true", Filter(p.Spec, "overdue")!["value"]!.ToJsonString());
        Assert.Equal("isMe", Filter(p.Spec, "assignee")!.Str("op"));

        // a figure or a grouping asked for: a table of those, not the rows
        p = Parse("فهرست تعداد وام‌ها به تفکیک شعبه");
        Assert.False(p.Spec!.IsList);
        Assert.Equal(("count", "branch", "table"), (p.Spec.Measures.Single().Agg, p.Spec.Dimensions.Single().Field, p.Spec.Chart));
        p = Parse("لیست ۵ شعبه برتر از نظر مبلغ وام");
        Assert.False(p.Spec!.IsList);
        Assert.Equal(("sum", "amount", "branch", (int?)5), (p.Spec.Measures.Single().Agg, p.Spec.Measures.Single().Field, p.Spec.Dimensions.Single().Field, p.Spec.Limit));
        p = Parse("جدول وام‌ها بر اساس نوع وام");
        Assert.False(p.Spec!.IsList);
        Assert.Equal(("loanType", "table"), (p.Spec.Dimensions.Single().Field, p.Spec.Chart));
    }

    // ------------------------------------------------------------------------------------------ charts & narratives
    private static QueryResult Result(string? bucket, (string Key, string Label, double Value)[] rows, string agg = "count", string? format = "integer", double? total = null,
        bool truncated = false)
    {
        var cols = new List<ResultColumn>();
        if (bucket != "none") cols.Add(new ResultColumn { Key = "d0", Label = "گروه", Role = "dimension", Bucket = bucket });
        cols.Add(new ResultColumn { Key = "m0", Label = "تعداد درخواست", Role = "measure", Agg = agg, Format = format, Type = "number" });
        var r = new QueryResult
        {
            Dataset = "x", DatasetLabel = "درخواست‌ها", Noun = "درخواست", Columns = cols,
            Rows = rows.Select(x => new JsonObject { ["d0"] = x.Key, ["d0Label"] = x.Label, ["m0"] = x.Value }).ToList(),
            AsOf = Now, Truncated = truncated,
        };
        r.Totals = new JsonObject { ["m0"] = total ?? rows.Sum(x => x.Value) };
        return r;
    }

    [Fact]
    public void ChartAdvice()
    {
        var spec = new QuerySpec { Dataset = "x", Measures = [new()] };
        Assert.Equal("kpi", ChartAdvisor.Recommend(spec, Result("none", [("", "", 5)])).Type);
        var cats = Result(null, [("a", "الف", 10), ("b", "ب", 5), ("c", "ج", 3)]);
        Assert.Equal("donut", ChartAdvisor.Recommend(spec, cats).Type);
        var many = Result(null, Enumerable.Range(0, 10).Select(i => ($"k{i}", $"گروه {i}", (double)i)).ToArray());
        Assert.Equal("bar", ChartAdvisor.Recommend(spec, many).Type);
        var days = Result("day", Enumerable.Range(0, 90).Select(i => ($"d{i}", $"روز {i}", (double)i)).ToArray());
        Assert.Equal("calendar", ChartAdvisor.Recommend(spec, days).Type);
        var months = Result("jalali_month", Enumerable.Range(1, 12).Select(i => ($"1405-{i:00}", $"ماه {i}", (double)i)).ToArray());
        Assert.Equal("bar", ChartAdvisor.Recommend(spec, months).Type);
        Assert.Equal("line", ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Chart = "line" }, months).Type);
        Assert.Contains("line", ChartAdvisor.Recommend(spec, months).Alternatives);
        // a requested chart that cannot show the data is ignored
        Assert.NotEqual("heatmap", ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Chart = "heatmap" }, cats).Type);

        // three measures of many branches: two on the axes, the third as the bubble's size
        var three = Points(20, "number", "number", "number");
        var bubble = ChartAdvisor.Recommend(spec, three);
        Assert.Equal(("bubble", "رابطهٔ سه سنجه"), (bubble.Type, bubble.Reason));
        Assert.Contains("scatter", bubble.Alternatives);
        Assert.Equal("حبابی", ChartAdvisor.Name("bubble"));
        // a few of them compare as profiles, but a bubble chart asked for is drawn, also of more measures (the first three)
        var few = Points(6, "number", "number", "number");
        Assert.Equal("radar", ChartAdvisor.Recommend(spec, few).Type);
        Assert.Contains("bubble", ChartAdvisor.Recommend(spec, few).Alternatives);
        Assert.Equal("bubble", ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Chart = "bubble" }, few).Type);
        Assert.True(ChartAdvisor.Fits("bubble", spec, Points(1, "number", "number", "number", "number")));
        // two measures, or a date as the third (the latest date of a branch is no axis of a point), make no bubbles
        Assert.False(ChartAdvisor.Fits("bubble", spec, Points(20, "number", "number")));
        var dated = Points(20, "number", "number", "date");
        Assert.False(ChartAdvisor.Fits("bubble", spec, dated));
        Assert.True(ChartAdvisor.Fits("scatter", spec, dated));
        Assert.NotEqual("bubble", ChartAdvisor.Recommend(spec, dated).Type);
        Assert.False(ChartAdvisor.Fits("scatter", spec, Points(20, "number", "date")));
        var radarless = Points(6, "number", "number", "date");
        Assert.NotEqual("radar", ChartAdvisor.Recommend(spec, radarless).Type);
        Assert.False(ChartAdvisor.Fits("radar", spec, radarless));
        // nor do two groupings
        three.Columns.Insert(1, new ResultColumn { Key = "d1", Label = "نوع وام", Role = "dimension" });
        Assert.False(ChartAdvisor.Fits("bubble", spec, three));
        Assert.NotEqual("bubble", ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Chart = "bubble" }, three).Type);
    }

    /// <summary>One measure column of each type per branch (a sum, or a date's latest).</summary>
    private static QueryResult Points(int branches, params string[] types)
    {
        var cols = new List<ResultColumn> { new() { Key = "d0", Label = "شعبه", Role = "dimension" } };
        cols.AddRange(types.Select((t, j) => new ResultColumn
        {
            Key = $"m{j}", Label = $"سنجه {j}", Role = "measure", Agg = t == "date" ? "max" : "sum", Format = t == "date" ? "date" : "currency", Type = t,
        }));
        return new QueryResult
        {
            Dataset = "x", DatasetLabel = "وام‌ها", Noun = "وام", Columns = cols, AsOf = Now,
            Rows = [.. Enumerable.Range(0, branches).Select(i =>
            {
                var row = new JsonObject { ["d0"] = $"b{i}", ["d0Label"] = $"شعبه {i}" };
                for (var j = 0; j < types.Length; j++) row[$"m{j}"] = types[j] == "date" ? "1405-01-01" : (i + 1) * 10 + j;
                return row;
            })],
        };
    }

    [Fact]
    public void TheTopGroupsOfARankingAreNotDrawnAsSharesOfTheWhole()
    {
        // «۲ شعبهٔ برتر از نظر مجموع مبلغ» of three branches: the two rows are not the whole, so a donut's percentages would be wrong
        var spec = new QuerySpec
        {
            Dataset = "x", Measures = [new() { Agg = "sum", Field = "amount" }], Dimensions = [new() { Field = "branch" }],
            Sort = [new SortSpec { By = "m0", Dir = "desc" }], Limit = 2,
        };
        var top = Result(null, [("vanak", "شعبه ونک", 24_900_000_000), ("central", "شعبه مرکزی", 19_200_000_000)], "sum", "currency", 60_864_000_000, truncated: true);
        var choice = ChartAdvisor.Recommend(spec, top);
        Assert.Contains(choice.Type, new[] { "bar", "hbar" });
        Assert.DoesNotContain("سهم", choice.Reason);
        // asked for by name it is still drawn, and with a «سایر» row the slices are shares of the whole again
        Assert.Equal("donut", ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Chart = "donut", Limit = 2 }, top).Type);
        top.Rows.Add(new JsonObject { ["d0"] = null, ["d0Label"] = "سایر", ["m0"] = 16_764_000_000, ["isOther"] = true });
        Assert.Equal("donut", ChartAdvisor.Recommend(spec, top).Type);
        // every group shown: shares as before
        Assert.Equal("donut", ChartAdvisor.Recommend(spec, Result(null, [("a", "الف", 10), ("b", "ب", 5)])).Type);
    }

    [Fact]
    public void RepeatedSheetTitlesGetPersianNumbers()
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Assert.Equal(["میانگین مبلغ", "میانگین مبلغ ۲", "میانگین مبلغ ۳"],
            new[] { "میانگین مبلغ", "میانگین مبلغ", "میانگین مبلغ" }.Select(t => ExcelExport.SheetName(t, used)));
        var sheet = new ExportSheet("روند ماهانه", Result(null, [("a", "الف", 10)]), null, null);
        using var wb = new ClosedXML.Excel.XLWorkbook(new MemoryStream(ExcelExport.Workbook([sheet, sheet])));
        Assert.Equal(["روند ماهانه", "روند ماهانه ۲"], wb.Worksheets.Select(w => w.Name));
    }

    [Fact]
    public void NarrativesStateTheNumbersOfTheData()
    {
        var cats = Result(null, [("teh", "تهران", 450), ("isf", "اصفهان", 300), ("msh", "مشهد", 150), ("tbz", "تبریز", 60), ("shz", "شیراز", 40)]);
        var facts = Narrative.Facts(cats, new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "branch" }] });
        Assert.Contains(facts, f => f.Kind == "total" && f.Text.Contains("۱٬۰۰۰"));
        Assert.Contains(facts, f => f.Kind == "max" && f.Text.Contains("«تهران»") && f.Text.Contains("۴۵٪"));
        Assert.Contains(facts, f => f.Kind == "min" && f.Text.Contains("«شیراز»"));
        Assert.Contains(facts, f => f.Kind == "concentration" && f.Text.Contains("۹۰٪"));

        var growth = Result("jalali_month", Enumerable.Range(1, 8).Select(i => ($"1405-{i:00}", Buckets.KeyLabel("jalali_month", $"1405-{i:00}"), 100.0 + i * 20)).ToArray());
        var gf = Narrative.Facts(growth, new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "t", Bucket = "jalali_month" }] });
        Assert.Contains(gf, f => f.Kind == "trend" && f.Text.Contains("افزایشی"));
        Assert.Contains(gf, f => f.Kind == "change" && f.Text.Contains("از ۱۲۰ در فروردین ۱۴۰۵") && f.Text.Contains("۲۶۰"));

        // polished text is accepted only with the facts' numbers
        Assert.True(Narrative.Verify("بیشترین درخواست‌ها از تهران بوده (۴۵٪ از ۱٬۰۰۰ مورد).", facts));
        Assert.False(Narrative.Verify("تهران ۵۲٪ درخواست‌ها را دارد.", facts));
        Assert.False(Narrative.Verify("حدود ۱۲۰۰ درخواست ثبت شد.", facts));
    }

    [Fact]
    public void NarrativesLeaveOutPartialPeriodsAndReadRankingsAsCategories()
    {
        var spec = new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "t", Bucket = "jalali_month" }] };
        // rows in any order; Azar 1405 (the current month, Now = 10 Azar) is not over
        (string, string, double)[] months = [.. new[] { 3, 4, 5, 6, 7, 8, 9 }.Reverse().Select(i => ($"1405-{i:00}", Buckets.KeyLabel("jalali_month", $"1405-{i:00}"), i == 9 ? 12.0 : 100.0 + i * 10))];
        var facts = Narrative.Facts(Result("jalali_month", months), spec);
        Assert.Contains(facts, f => f.Kind == "partial" && f.Text.StartsWith("آذر ۱۴۰۵ هنوز تمام نشده است (۱۲ تا امروز)", StringComparison.Ordinal));
        Assert.Contains(facts, f => f.Kind == "change" && f.Text.Contains("از ۱۳۰ در خرداد ۱۴۰۵") && f.Text.Contains("۱۸۰ در آبان ۱۴۰۵"));
        Assert.Contains(facts, f => f.Kind == "trend" && f.Text.Contains("افزایشی"));
        Assert.DoesNotContain(facts, f => f.Text.Contains("کاهش"));

        // «the 3 busiest days»: a time dimension sorted by the measure is a ranking, not a trend
        var ranked = new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "t", Bucket = "day" }], Sort = [new SortSpec { By = "m0", Dir = "desc" }], Limit = 3 };
        var days = Result("day", [("1405-08-20", "۲۰ آبان ۱۴۰۵", 30), ("1405-08-03", "۳ آبان ۱۴۰۵", 25), ("1405-08-11", "۱۱ آبان ۱۴۰۵", 21)]);
        var rf = Narrative.Facts(days, ranked);
        Assert.Contains(rf, f => f.Kind == "max" && f.Text.Contains("«۲۰ آبان ۱۴۰۵»"));
        Assert.DoesNotContain(rf, f => f.Kind is "trend" or "change" or "last");
    }

    [Fact]
    public void RulesAreFittedToListFields()
    {
        var tags = SystemDatasets.All.Single(d => d.Key == "documents").Field("tags")!;
        var status = SystemDatasets.All.Single(d => d.Key == "documents").Field("status")!;
        var plain = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        string Fit(FieldDef f, string rule) => QueryCompiler.FitToField(f, JsonNode.Parse(rule)!.AsObject())?.ToJsonString(plain) ?? "null";
        Assert.Equal("""{"field":"tags","op":"contains","value":"قرارداد"}""", Fit(tags, """{"field":"tags","op":"eq","value":"قرارداد"}"""));
        Assert.Equal("""{"field":"tags","op":"ncontains","value":"x"}""", Fit(tags, """{"field":"tags","op":"ne","value":"x"}"""));
        Assert.Equal("""{"field":"tags","op":"empty","value":null}""", Fit(tags, """{"field":"tags","op":"eq","value":""}"""));
        Assert.Equal("""{"field":"tags","op":"contains","ref":"user.id"}""", Fit(tags, """{"field":"tags","op":"eq","ref":"user.id"}"""));
        Assert.Equal("""{"all":[{"field":"tags","op":"ncontains","value":"a"},{"field":"tags","op":"ncontains","value":"b"}]}""",
            Fit(tags, """{"field":"tags","op":"nin","value":["a","b"]}"""));
        Assert.Equal("null", Fit(tags, """{"field":"tags","op":"gt","value":"a"}"""));
        Assert.Equal("null", Fit(status, """{"field":"status","op":"withinLastDays","value":3}"""));
        Assert.Equal("""{"field":"status","op":"eq","value":"published"}""", Fit(status, """{"field":"status","op":"eq","value":"published"}"""));
        Assert.NotNull(QueryCompiler.OperatorError(tags, "in"));
        Assert.Null(QueryCompiler.OperatorError(tags, "contains"));
    }

    [Fact]
    public void NarrativesNeverAverageAveragesOrReadEmptyMonthsAsZero()
    {
        // average duration by month and unit: a month's value is not the mean of its units' means (1 case of 100h, 99 of 1h)
        var cols = new List<ResultColumn>
        {
            new() { Key = "d0", Label = "ماه", Role = "dimension", Bucket = "jalali_month" },
            new() { Key = "d1", Label = "واحد", Role = "dimension" },
            new() { Key = "m0", Label = "میانگین مدت پرونده", Role = "measure", Agg = "avg", Format = "hours", Type = "number" },
        };
        JsonObject Row(int month, string unit, double? hours) => new()
        {
            ["d0"] = $"1405-{month:00}", ["d0Label"] = Buckets.KeyLabel("jalali_month", $"1405-{month:00}"), ["d1"] = unit, ["d1Label"] = unit, ["m0"] = hours,
        };
        var byUnit = new QueryResult
        {
            Dataset = "instances", DatasetLabel = "پرونده‌ها", Noun = "پرونده", Columns = cols, AsOf = Now,
            Rows = [Row(1, "الف", 100), Row(1, "ب", 1), Row(1, "ج", null), Row(2, "الف", 2), Row(2, "ب", 4), Row(3, "الف", 3), Row(3, "ب", 5)],
            Totals = new JsonObject { ["m0"] = 2.1 },
        };
        var spec = new QuerySpec
        {
            Dataset = "instances", Measures = [new() { Agg = "avg", Field = "durationHours" }],
            Dimensions = [new() { Field = "startedAt", Bucket = "jalali_month" }, new() { Field = "orgUnit" }],
        };
        var facts = Narrative.Facts(byUnit, spec);
        Assert.DoesNotContain(facts, f => f.Kind is "change" or "trend" or "last" or "partial");
        Assert.DoesNotContain(facts, f => f.Text.Contains("۳۳٫۷") || f.Text.Contains("۳٫۷ ساعت")); // (100 + 1 + 0) / 3, (2 + 4 + 3 + 5) / 4 …
        Assert.Contains(facts, f => f.Kind == "max" && f.Text.Contains("«فروردین ۱۴۰۵ / الف»") && f.Text.Contains("۴٫۲ روز"));
        Assert.Contains(facts, f => f.Kind == "total" && f.Text.Contains("۲٫۱ ساعت"));

        // one dimension: a month without cases has no average, not an average of zero
        var monthly = Result("jalali_month", [("1405-01", "فروردین ۱۴۰۵", 10), ("1405-02", "اردیبهشت ۱۴۰۵", 12), ("1405-03", "خرداد ۱۴۰۵", 14)], "avg", "hours", 12);
        monthly.Rows.Add(new JsonObject { ["d0"] = "1405-04", ["d0Label"] = "تیر ۱۴۰۵", ["m0"] = null });
        var mf = Narrative.Facts(monthly, new QuerySpec { Dataset = "x", Measures = [new() { Agg = "avg", Field = "durationHours" }], Dimensions = [new() { Field = "t", Bucket = "jalali_month" }] });
        Assert.Contains(mf, f => f.Kind == "change" && f.Text.Contains("خرداد ۱۴۰۵") && f.Text.Contains("افزایش"));
        Assert.DoesNotContain(mf, f => f.Text.Contains("کاهش") || f.Text.Contains("تیر"));
    }

    /// <summary>A polished text keeps the facts' numbers as they are — written in words or digits, with their magnitude, with
    /// the value (branch, month, period) and the measure they are of, and with their direction.</summary>
    [Fact]
    public void VerifiedNumbersKeepTheirWordsLabelsAndDirections()
    {
        var branch = new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "branch" }] };
        var facts = Narrative.Facts(Result(null, [("teh", "تهران", 450), ("isf", "اصفهان", 300), ("msh", "مشهد", 150), ("tbz", "تبریز", 60), ("shz", "شیراز", 40)]), branch);
        bool Ok(string text) => Narrative.Verify(text, facts);

        // numbers written as words are read
        Assert.True(Ok("چهارصد و پنجاه درخواست از تهران بوده است."));
        Assert.False(Ok("پانصد درخواست از تهران بوده است."));
        Assert.False(Ok("تهران تقریباً دو برابر اصفهان درخواست دارد."));
        Assert.False(Ok("تهران دوبرابر اصفهان درخواست دارد."));
        Assert.False(Ok("نیمی از درخواست‌ها از تهران است."));
        Assert.False(Ok("چهار شعبه بیشتر درخواست‌ها را دارند."));
        Assert.False(Ok("تهران ۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹۹ درخواست دارد."));
        // a magnitude word changes the number
        Assert.False(Ok("تهران ۴۵۰ هزار درخواست دارد."));
        // a true number tied to another branch
        Assert.True(Ok("بیشترین درخواست در تهران با ۴۵۰ و کمترین در شیراز با ۴۰ است."));
        Assert.False(Ok("بیشترین درخواست در شیراز با ۴۵۰ و کمترین در تهران با ۴۰ است."));
        Assert.False(Ok("شیراز با ۴۵٪ بیشترین سهم را دارد."));
        Assert.False(Ok("اصفهان با ۴۵۰ درخواست در صدر است.")); // a branch no fact names is a branch still
        Assert.True(Ok("اصفهان پس از تهران با ۴۵۰ درخواست دوم است."));
        Assert.False(Ok("شیراز، با ۴۵٪ از کل، بیشترین سهم را دارد."));
        Assert.True(Ok("تهران، با ۴۵٪ از کل، بیشترین سهم را دارد."));
        Assert.True(Ok("تهران با ٪۴۵ بیشترین سهم را دارد."));
        Assert.True(Ok("تهران ۴۵٪ از کل ۱٬۰۰۰ درخواست را دارد."));
        Assert.True(Ok("تهران در صدر است و سه مورد اول ۹۰٪ کل را دارند."));
        // branches have no direction to tell
        Assert.False(Ok("درخواست‌های تهران افزایش یافته است."));
        // the report's period may be named, in digits or words, and is no branch's number
        var cats = Result(null, [("teh", "تهران", 450), ("isf", "اصفهان", 300), ("msh", "مشهد", 150), ("tbz", "تبریز", 60), ("shz", "شیراز", 40)]);
        var recent = Narrative.Facts(new QueryResult
        {
            Dataset = cats.Dataset, DatasetLabel = cats.DatasetLabel, Noun = cats.Noun, Columns = cats.Columns, Rows = cats.Rows, Totals = cats.Totals,
            AsOf = Now, Period = new PeriodInfo(Now.AddDays(-30), Now, "۳۰ روز اخیر"),
        }, branch);
        Assert.True(Narrative.Verify("در ۳۰ روز اخیر تهران با ۴۵۰ درخواست در صدر است.", recent));
        Assert.True(Narrative.Verify("تهران در سی روز اخیر ۴۵۰ درخواست داشته است.", recent));
        Assert.False(Narrative.Verify("تهران در ۳۰ روز اخیر ۴۰ درخواست داشته است.", recent));

        // amounts: the same amount in other words, not another magnitude or currency
        var amounts = Narrative.Facts(Result(null, [("teh", "تهران", 12_500_000_000), ("isf", "اصفهان", 3_200_000_000), ("msh", "مشهد", 900_000_000)], "sum", "currency"), branch);
        Assert.Contains(amounts, f => f.Kind == "max" && f.Text.Contains("۱۲٫۵ میلیارد ریال"));
        Assert.True(Narrative.Verify("تهران با ۱۲٫۵ میلیارد ریال در صدر است.", amounts));
        Assert.True(Narrative.Verify("تهران با ۱۲۵۰۰ میلیون ریال در صدر است.", amounts));
        Assert.False(Narrative.Verify("تهران با ۱۲٫۵ میلیون ریال در صدر است.", amounts));
        Assert.False(Narrative.Verify("تهران با ۱۲٫۵ هزار میلیارد ریال در صدر است.", amounts));
        Assert.False(Narrative.Verify("تهران با ۱۲٫۵ میلیارد تومان در صدر است.", amounts));
        Assert.False(Narrative.Verify("مشهد با ۱۲٫۵ میلیارد ریال در صدر است.", amounts));

        // a series: months and directions
        var growth = Result("jalali_month", Enumerable.Range(1, 8).Select(i => ($"1405-{i:00}", Buckets.KeyLabel("jalali_month", $"1405-{i:00}"), 100.0 + i * 20)).ToArray());
        var gf = Narrative.Facts(growth, new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "t", Bucket = "jalali_month" }] });
        Assert.Contains(gf, f => f.Kind == "last" && f.Text.Contains("۸٫۳٪ افزایش"));
        Assert.True(Narrative.Verify("درخواست‌ها از ۱۲۰ در فروردین به ۲۶۰ در آبان رسیده‌اند (۱۱۷٪ افزایش) و روند افزایشی است.", gf));
        Assert.True(Narrative.Verify("آبان نسبت به مهر ۸٫۳٪ رشد داشته و بیشترین مقدار در آبان (۲۶۰) بوده است.", gf));
        Assert.False(Narrative.Verify("درخواست‌ها از ۱۲۰ در فروردین به ۲۶۰ در آبان رسیده‌اند (۱۱۷٪ کاهش).", gf));
        Assert.False(Narrative.Verify("آبان نسبت به مهر ۸٫۳٪ افت داشته است.", gf));
        Assert.False(Narrative.Verify("روند درخواست‌ها کاهشی است.", gf));
        Assert.False(Narrative.Verify("درخواست‌ها از ۲۶۰ در فروردین به ۱۲۰ در آبان رسیده‌اند.", gf));
        Assert.False(Narrative.Verify("بیشترین مقدار در فروردین (۲۶۰) بوده است.", gf));
        Assert.False(Narrative.Verify("تیر با ۲۶۰ درخواست بیشترین مقدار را داشته است.", gf));
        // a low month in a rising series is no fall
        Assert.True(Narrative.Verify("فروردین با ۱۲۰ درخواست پایین‌ترین ماه بوده است.", gf));
        // without a clear trend none may be told, and an unusual month keeps its side
        double[] flat = [100, 102, 98, 101, 99, 100, 300, 101];
        var of = Narrative.Facts(Result("jalali_month", flat.Select((v, i) => ($"1405-{i + 1:00}", Buckets.KeyLabel("jalali_month", $"1405-{i + 1:00}"), v)).ToArray()),
            new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "t", Bucket = "jalali_month" }] });
        Assert.Contains(of, f => f.Kind == "anomaly" && f.Text.Contains("مهر ۱۴۰۵"));
        Assert.False(Narrative.Verify("روند درخواست‌ها افزایشی است.", of));
        Assert.True(Narrative.Verify("مهر با ۳۰۰ درخواست به‌طور غیرعادی بالا بوده است.", of));
        Assert.False(Narrative.Verify("مهر با ۳۰۰ درخواست به‌طور غیرعادی پایین بوده است.", of));
        Assert.False(Narrative.Verify("تیر با ۳۰۰ درخواست به‌طور غیرعادی بالا بوده است.", of));

        // two measures: a number of one is not the other's
        var two = new QueryResult
        {
            Dataset = "x", DatasetLabel = "درخواست‌ها", Noun = "درخواست", AsOf = Now,
            Columns = [new ResultColumn { Key = "m0", Label = "تعداد درخواست", Role = "measure", Agg = "count", Format = "integer", Type = "number" },
                       new ResultColumn { Key = "m1", Label = "میانگین مبلغ", Role = "measure", Agg = "avg", Format = "currency", Type = "number" }],
            Rows = [new JsonObject { ["m0"] = 450, ["m1"] = 120_000_000 }],
        };
        var tf = Narrative.Facts(two, new QuerySpec { Dataset = "x", Measures = [new(), new() { Agg = "avg", Field = "amount" }] });
        Assert.True(Narrative.Verify("تعداد درخواست‌ها ۴۵۰ و میانگین مبلغ ۱۲۰ میلیون ریال است.", tf));
        Assert.False(Narrative.Verify("میانگین مبلغ ۴۵۰ ریال و تعداد درخواست‌ها ۱۲۰ میلیون است.", tf));
    }

    private static readonly QuerySpec ByBranch = new() { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "branch" }] };

    /// <summary>Tehran 450 (45% of 1,000, the most), Isfahan 300, Mashhad 150, Tabriz 60, Shiraz 40 (the least).</summary>
    private static List<Fact> BranchFacts(PeriodInfo? period = null)
    {
        var r = Result(null, [("teh", "تهران", 450), ("isf", "اصفهان", 300), ("msh", "مشهد", 150), ("tbz", "تبریز", 60), ("shz", "شیراز", 40)]);
        return Narrative.Facts(period is null ? r : new QueryResult
        {
            Dataset = r.Dataset, DatasetLabel = r.DatasetLabel, Noun = r.Noun, Columns = r.Columns, Rows = r.Rows, Totals = r.Totals, AsOf = Now, Period = period,
        }, ByBranch);
    }

    /// <summary>Farvardin to Aban 1405, month by month.</summary>
    private static List<Fact> MonthlyFacts(Func<int, double> value) =>
        Narrative.Facts(Result("jalali_month", Enumerable.Range(1, 8).Select(i => ($"1405-{i:00}", Buckets.KeyLabel("jalali_month", $"1405-{i:00}"), value(i))).ToArray()),
            new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "t", Bucket = "jalali_month" }] });

    /// <summary>A direction is read however it is written — a comparative with a number or against an earlier time, «کم/زیاد
    /// شده», «کاسته شده», «بالا رفته», denied («کاهش نداشته») — and measured from the later month it is the other way round;
    /// a share is no rise, and a superlative keeps the highest and the lowest.</summary>
    [Fact]
    public void VerifiedDirectionsReadComparativesChangeVerbsAndDenials()
    {
        var rise = MonthlyFacts(i => 100.0 + i * 20);
        var fall = MonthlyFacts(i => 300.0 - i * 20);
        Assert.Contains(rise, f => f.Kind == "last" && f.Text.Contains("۸٫۳٪ افزایش"));
        Assert.Contains(fall, f => f.Kind == "last" && f.Text.Contains("۱۲٫۵٪ کاهش"));
        // comparatives: from Mehr to Aban the change, from Aban to Mehr the other way round
        Assert.False(Narrative.Verify("آبان نسبت به مهر ۸٫۳٪ کمتر بوده است.", rise));
        Assert.True(Narrative.Verify("آبان نسبت به مهر ۸٫۳٪ بیشتر بوده است.", rise));
        Assert.False(Narrative.Verify("آبان از مهر کمتر بوده است.", rise));
        Assert.False(Narrative.Verify("آبان، نسبت به مهر، ۸٫۳٪ کمتر بوده است.", rise));
        Assert.True(Narrative.Verify("مهر نسبت به آبان کمتر بوده است.", rise));
        Assert.False(Narrative.Verify("مهر نسبت به آبان ۸٫۳٪ بیشتر بوده است.", rise));
        Assert.True(Narrative.Verify("آبان نسبت به مهر ۱۲٫۵٪ کمتر بوده است.", fall));
        // verbs of change
        Assert.False(Narrative.Verify("آبان نسبت به مهر ۸٫۳٪ کاسته شده است.", rise));
        Assert.False(Narrative.Verify("درخواست‌ها از فروردین تا آبان ۱۱۷٪ کم شده‌اند.", rise));
        Assert.True(Narrative.Verify("درخواست‌ها از فروردین تا آبان ۱۱۷٪ زیاد شده‌اند.", rise));
        Assert.False(Narrative.Verify("درخواست‌ها از آبان تا فروردین ۱۱۷٪ افزایش یافته‌اند.", rise));
        Assert.False(Narrative.Verify("آبان نسبت به مهر ۱۲٫۵٪ بالا رفته است.", fall));
        Assert.True(Narrative.Verify("آبان نسبت به مهر ۱۲٫۵٪ پایین آمده است.", fall));
        Assert.False(Narrative.Verify("درخواست‌ها رو به فزونی است.", fall));
        // a denied direction is not one the facts state
        Assert.False(Narrative.Verify("آبان نسبت به مهر ۱۲٫۵٪ کاهش نداشته است.", fall));
        Assert.False(Narrative.Verify("درخواست‌ها در آبان نسبت به مهر ۱۲٫۵٪ کمتر نشده‌اند.", fall));
        Assert.True(Narrative.Verify("درخواست‌ها افزایش نداشته‌اند و روند کاهشی است.", fall));
        var flat = Narrative.Facts(Result("jalali_month", new[] { 100.0, 102, 98, 101, 99, 100, 300, 101 }
            .Select((v, i) => ($"1405-{i + 1:00}", Buckets.KeyLabel("jalali_month", $"1405-{i + 1:00}"), v)).ToArray()),
            new QuerySpec { Dataset = "x", Measures = [new()], Dimensions = [new() { Field = "t", Bucket = "jalali_month" }] });
        Assert.True(Narrative.Verify("روند مشخص افزایشی یا کاهشی دیده نمی‌شود.", flat));
        Assert.True(Narrative.Verify("روند نه افزایشی است و نه کاهشی.", flat));
        // a share is no rise: branches have no change to tell, against the others they keep their level
        var branches = BranchFacts();
        Assert.False(Narrative.Verify("تهران ۴۵٪ بیشتر از قبل درخواست داشته است.", branches));
        Assert.False(Narrative.Verify("تهران ۴۵٪ بیشتر درخواست داشته است.", branches));
        Assert.True(Narrative.Verify("تهران با ۴۵٪ بیشتر از بقیه درخواست دارد.", branches));
        Assert.True(Narrative.Verify("اصفهان از تهران کمتر درخواست دارد.", branches));
        Assert.False(Narrative.Verify("تهران با ۴۵۰ درخواست کمتر از اصفهان دارد.", branches));
        // superlatives
        Assert.False(Narrative.Verify("شیراز با ۴۰ درخواست بیشترین درخواست را دارد.", branches));
        Assert.True(Narrative.Verify("شیراز با ۴۰ درخواست کمترین درخواست را دارد.", branches));
        Assert.False(Narrative.Verify("آبان با ۲۶۰ درخواست پایین‌ترین ماه بوده است.", rise));
    }

    /// <summary>A number is its label's wherever the label is: in another clause («شیراز، با ۴۵۰ …») or in the next sentence
    /// («… ۴۵۰ است. این مقدار مربوط به شیراز است.»).</summary>
    [Fact]
    public void VerifiedNumbersStayWithTheirLabelAcrossClausesAndSentences()
    {
        var branches = BranchFacts();
        Assert.False(Narrative.Verify("شیراز، با ۴۵۰ درخواست، بیشترین درخواست را دارد.", branches));
        Assert.True(Narrative.Verify("تهران، با ۴۵۰ درخواست، بیشترین درخواست را دارد.", branches));
        Assert.False(Narrative.Verify("بیشترین تعداد درخواست ۴۵۰ است. این مقدار مربوط به شیراز است.", branches));
        Assert.True(Narrative.Verify("بیشترین تعداد درخواست ۴۵۰ است. این مقدار مربوط به تهران است.", branches));
        Assert.True(Narrative.Verify("تهران در صدر است. بیشترین تعداد درخواست ۴۵۰ است.", branches));
        // a sentence that states its own numbers lends its labels to no other
        Assert.True(Narrative.Verify("شیراز با ۴۰ درخواست کمترین را دارد. بیشترین تعداد درخواست ۴۵۰ است.", branches));
        var rise = MonthlyFacts(i => 100.0 + i * 20);
        Assert.False(Narrative.Verify("بیشترین مقدار ۲۶۰ بوده است. این مقدار در فروردین ثبت شده است.", rise));
        Assert.True(Narrative.Verify("بیشترین مقدار ۲۶۰ بوده است. این مقدار در آبان ثبت شده است.", rise));
    }

    /// <summary>The report's period may be named with its numbers, which are no counts («۳۰ روز اخیر» has no 30 requests), and
    /// a year of the labels is a year only where it is dated («آبان ۱۴۰۵», «در سال ۱۴۰۵»).</summary>
    [Fact]
    public void ThePeriodsNumbersAndTheLabelsYearsAreNoCounts()
    {
        var recent = BranchFacts(new PeriodInfo(Now.AddDays(-30), Now, "۳۰ روز اخیر"));
        Assert.False(Narrative.Verify("تهران ۳۰ درخواست داشته است.", recent));
        Assert.False(Narrative.Verify("در ۳۰ روز اخیر، ۳۰ درخواست از تهران بوده است.", recent));
        Assert.True(Narrative.Verify("در ۳۰ روز گذشته تهران با ۴۵۰ درخواست در صدر است.", recent));
        var thisYear = BranchFacts(new PeriodInfo(Jalali.ToUtc(1405, 1, 1), Now, "امسال (۱۴۰۵)"));
        Assert.False(Narrative.Verify("تهران ۱۴۰۵ درخواست داشته است.", thisYear));
        Assert.True(Narrative.Verify("امسال (۱۴۰۵) تهران با ۴۵۰ درخواست در صدر است.", thisYear));
        Assert.True(Narrative.Verify("در سال ۱۴۰۵ تهران با ۴۵۰ درخواست در صدر است.", thisYear));
        var rise = MonthlyFacts(i => 100.0 + i * 20);
        Assert.False(Narrative.Verify("در این دوره ۱۴۰۵ درخواست ثبت شده است.", rise));
        Assert.False(Narrative.Verify("در ۱۴۰۵ مورد درخواست ثبت شده است.", rise));
        Assert.True(Narrative.Verify("در آبان ۱۴۰۵ بیشترین مقدار (۲۶۰) ثبت شده است.", rise));
        Assert.True(Narrative.Verify("در ۱۴۰۵ روند افزایشی بوده است.", rise));
    }

    /// <summary>A vague magnitude («هزاران», «صدها», «ده‌ها», «چند صد») is a number no fact states, and «به ترتیب» ties the
    /// listed names to the listed numbers in their order.</summary>
    [Fact]
    public void VagueMagnitudesAndRespectiveListsAreChecked()
    {
        var branches = BranchFacts();
        foreach (var vague in new[] { "هزاران", "صدها", "ده‌ها", "چند صد", "صدها هزار" })
            Assert.False(Narrative.Verify($"تهران {vague} درخواست داشته است.", branches), vague);
        Assert.True(Narrative.Verify("تهران و شیراز به ترتیب ۴۵۰ و ۴۰ درخواست داشته‌اند.", branches));
        Assert.False(Narrative.Verify("شیراز و تهران به ترتیب ۴۵۰ و ۴۰ درخواست داشته‌اند.", branches));
        var two = new QueryResult
        {
            Dataset = "x", DatasetLabel = "درخواست‌ها", Noun = "درخواست", AsOf = Now,
            Columns = [new ResultColumn { Key = "m0", Label = "تعداد درخواست", Role = "measure", Agg = "count", Format = "integer", Type = "number" },
                       new ResultColumn { Key = "m1", Label = "میانگین مبلغ", Role = "measure", Agg = "avg", Format = "currency", Type = "number" }],
            Rows = [new JsonObject { ["m0"] = 450, ["m1"] = 120_000_000 }],
        };
        var tf = Narrative.Facts(two, new QuerySpec { Dataset = "x", Measures = [new(), new() { Agg = "avg", Field = "amount" }] });
        Assert.False(Narrative.Verify("میانگین مبلغ و تعداد درخواست به ترتیب ۴۵۰ و ۱۲۰ میلیون است.", tf));
        Assert.True(Narrative.Verify("تعداد درخواست و میانگین مبلغ به ترتیب ۴۵۰ و ۱۲۰ میلیون ریال است.", tf));
        Assert.False(Narrative.Verify("۴۵۰ و ۱۲۰ میلیون به ترتیب میانگین مبلغ و تعداد درخواست است.", tf));
        Assert.False(Narrative.Verify("میلیون‌ها ریال وام با میانگین مبلغ ۱۲۰ میلیون ریال داده شده است.", tf));
    }

    /// <summary>A recommendation is advice: a change word there is a goal, but it keeps the insights' numbers, their process,
    /// step or day, and their directions as a narrative does.</summary>
    [Fact]
    public void RecommendationsKeepTheInsightsNumbers()
    {
        List<Fact> insights =
        [
            new("bottleneck", "گلوگاه «تأیید وام»: مرحلهٔ «بررسی اسناد»: ۴۵٪ از زمان پرونده‌ها در ۶۰ روز اخیر صرف «بررسی اسناد» شده است (میانگین ۳٫۲ روز برای هر بار)."),
            new("sla_risk", "۱۲ کار «تأیید وام» در خطر نقض موعد: ۵ کار از موعد گذشته و ۷ کار با احتمال زیاد از موعد می‌گذرد."),
            new("anomaly", "کاهش غیرعادی پرونده‌های تازه در «تأیید وام»: پرونده‌های تازه در ۱۴۰۵/۰۸/۱۰: ۳ در برابر میانهٔ ۲۰ در روزهای مشابه."),
        ];
        bool Ok(string title, string body) => Narrative.Verify(title + "\n" + body, insights, advice: true);
        Assert.True(Ok("کاهش زمان «بررسی اسناد»", "برای کاهش ۴۵٪ زمانی که صرف «بررسی اسناد» می‌شود، یک کارشناس دیگر به این مرحله اضافه کنید."));
        Assert.True(Ok("رسیدگی به کارهای معوق", "۵ کار از موعد گذشته را امروز بین همکاران پخش کنید."));
        Assert.True(Ok("بررسی افت ۱۰ آبان", "علت کاهش پرونده‌های تازه در ۱۰ آبان (۳ در برابر ۲۰) را بررسی کنید."));
        // invented numbers, in words, as ratios or fractions
        Assert.False(Ok("کاهش زمان «بررسی اسناد»", "زمان این مرحله را به نصف برسانید."));
        Assert.False(Ok("تقویت نیرو", "نیروی «بررسی اسناد» را دو برابر کنید."));
        Assert.False(Ok("رسیدگی", "پانزده کار معوق را بررسی کنید."));
        // a true number given to another step, and a direction turned
        Assert.False(Ok("رسیدگی به «بررسی اسناد»", "۵ کار از موعد گذشتهٔ «بررسی اسناد» را پخش کنید."));
        Assert.False(Ok("بررسی جهش پرونده‌ها", "علت افزایش پرونده‌های تازه در ۱۰ آبان (۳ در برابر ۲۰) را بررسی کنید."));
    }

    [Fact]
    public async Task PolishFallsBackWhenTheModelInventsNumbers()
    {
        var cats = Result(null, [("teh", "تهران", 450), ("isf", "اصفهان", 300), ("msh", "مشهد", 250)]);
        var facts = Narrative.Facts(cats, new QuerySpec { Dataset = "x", Measures = [new()] });
        var ai = new Infrastructure.FakeAiGateway { Responder = _ => "تهران با ۴۷٪ در صدر است." };
        var bad = await Narrative.Polish(ai, new Raval.Core.Ai.AiCaller(null, "t"), "عنوان", facts, CancellationToken.None);
        Assert.False(bad.Polished);
        Assert.Equal(Narrative.Text(facts), bad.Text);
        ai.Responder = _ => "در مجموع ۱٬۰۰۰ درخواست ثبت شده و تهران با ۴۵٪ بیشترین سهم را دارد.";
        var good = await Narrative.Polish(ai, new Raval.Core.Ai.AiCaller(null, "t"), "عنوان", facts, CancellationToken.None);
        Assert.True(good.Polished);
        ai.Available = false;
        Assert.False((await Narrative.Polish(ai, new Raval.Core.Ai.AiCaller(null, "t"), "عنوان", facts, CancellationToken.None)).Polished);
    }

    [Fact]
    public void SchedulesAreJalaliFriendly()
    {
        var weekly = JsonNode.Parse("""{"every":"week","at":"08:00","weekday":0}""")!.AsObject();
        Assert.Equal(Jalali.ToUtc(1405, 9, 14, 8, 0), ScheduleCalc.Next(weekly, Now)); // next Saturday
        Assert.Equal("هر هفته شنبه ساعت ۰۸:۰۰", ScheduleCalc.Describe(weekly));
        var daily = JsonNode.Parse("""{"every":"day","at":"07:30"}""")!.AsObject();
        Assert.Equal(Jalali.ToUtc(1405, 9, 11, 7, 30), ScheduleCalc.Next(daily, Now));
        var monthly = JsonNode.Parse("""{"every":"month","at":"09:00","jalaliDay":31}""")!.AsObject();
        // Azar has 30 days: the 31st is clamped to the month's last day
        Assert.Equal(Jalali.ToUtc(1405, 9, 30, 9, 0), ScheduleCalc.Next(monthly, Now));
        Assert.Throws<Raval.Core.Http.ApiException>(() => ScheduleCalc.Next(JsonNode.Parse("""{"every":"hourly"}""")!.AsObject(), Now));
    }

    /// <summary>A report's goals, series and chosen measure are kept per measure column (m0 …): when its measures change they
    /// follow their measure — its aggregation of its field, whatever its label — and go with it, never staying on the column
    /// for the measure that comes to hold it.</summary>
    [Fact]
    public void AVisualFollowsItsMeasuresWhenTheyChange()
    {
        static QuerySpec Of(string dataset, params (string Agg, string? Field, string? Label)[] measures) => new()
        {
            Dataset = dataset, Dimensions = [new() { Field = "branch" }],
            Measures = [.. measures.Select(m => new MeasureSpec { Agg = m.Agg, Field = m.Field, Label = m.Label })],
        };
        static void Same(string expected, JsonNode actual) =>
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"expected {expected}, got {actual.ToJsonString()}");

        var visual = JsonNode.Parse("""
            {"type":"bar","stacked":true,"measure":"m1","showTable":true,
             "goals":{"m0":{"target":80,"critical":40},"m1":{"better":"lower","target":2.5e9},"m2":{"target":1}},
             "series":{"m0":{"type":"line","axis":"left"},"m1":{"type":"bar"}}}
            """)!.AsObject();
        var countAndSum = Of("form:loan", ("count", null, null), ("sum", "amount", null));

        // reordered (and relabelled): each keeps its own; a key no measure had (m2) is gone
        Same("""
            {"type":"bar","stacked":true,"measure":"m0","showTable":true,
             "goals":{"m1":{"target":80,"critical":40},"m0":{"better":"lower","target":2.5e9}},
             "series":{"m1":{"type":"line","axis":"left"},"m0":{"type":"bar"}}}
            """, Visuals.Realign(visual, countAndSum, Of("form:loan", ("sum", "amount", "مبلغ کل"), ("count", null, null))));
        // the count removed: its goal and series go with it, the sum's move to m0
        Same("""{"type":"bar","stacked":true,"measure":"m0","showTable":true,"goals":{"m0":{"better":"lower","target":2.5e9}},"series":{"m0":{"type":"bar"}}}""",
            Visuals.Realign(visual, countAndSum, Of("form:loan", ("sum", "amount", null))));
        // the sum's field or aggregation changed: another measure, which takes none of its settings
        Same("""{"type":"bar","stacked":true,"showTable":true,"goals":{"m0":{"target":80,"critical":40}},"series":{"m0":{"type":"line","axis":"left"}}}""",
            Visuals.Realign(visual, countAndSum, Of("form:loan", ("count", null, null), ("avg", "amount", null))));
        // equal measures pair in order; another dataset's measures are other measures
        Assert.Equal(new Dictionary<string, string> { ["m0"] = "m1", ["m1"] = "m2" },
            Visuals.Moves(Of("form:loan", ("count", null, null), ("count", null, null)), Of("form:loan", ("sum", "amount", null), ("count", null, null), ("count", null, null))));
        Same("""{"type":"bar","stacked":true,"showTable":true}""", Visuals.Realign(visual, countAndSum, Of("form:other", ("count", null, null), ("sum", "amount", null))));
        // the same measures keep everything they had
        Assert.Equal(new Dictionary<string, string> { ["m0"] = "m0", ["m1"] = "m1" }, Visuals.Moves(countAndSum, countAndSum));
    }

    // ------------------------------------------------------------------------------------------ calculated measures
    [Fact]
    public void FormulasAreParsedIntoATreeNeverIntoSqlText()
    {
        var f = Formula.Parse("(m0 - m1) * 100 / m2");
        Assert.Equal(new FormulaBinary('/', new FormulaBinary('*', new FormulaBinary('-', new FormulaRef(0), new FormulaRef(1)), new FormulaNumber(100)), new FormulaRef(2)), f);
        Assert.Equal([0, 1, 2], Formula.Refs(f));
        Assert.Equal("(m0 - m1) * 100 / m2", Formula.Text(f));
        // Persian digits and signs, as people type them; the text for people with them
        var fa = Formula.Parse("m1 ÷ m0 × ۱۰۰ − ۲٫۵");
        Assert.Equal(new FormulaBinary('-', new FormulaBinary('*', new FormulaBinary('/', new FormulaRef(1), new FormulaRef(0)), new FormulaNumber(100)), new FormulaNumber(2.5m)), fa);
        Assert.Equal("«الف» ÷ «ب» × ۱۰۰ - ۲٫۵", Formula.Text(fa, i => i == 0 ? "«ب»" : "«الف»", pretty: true));
        Assert.Equal("-m0 + 1.5", Formula.Text(Formula.Parse(" - m0 + 1.5 ")));
        Assert.Equal("m0 - (m1 - m2)", Formula.Text(Formula.Parse("m0 - (m1 - m2)")));
        Assert.Equal("m0 - m1 - m2", Formula.Text(Formula.Parse("(m0 - m1) - m2")));
        Assert.Equal("m1 / m2", Formula.Text(Formula.Renumber(Formula.Parse("m0 / m1"), i => i + 1)));
        // numbers are decimals: written with every digit and never an exponent, as web formula.ts writes them (formula.test.ts)
        Assert.Equal("m0 * 0.0000001 + 1000000000000000000000 - 12345678901234567891",
            Formula.Text(Formula.Parse("m0 * 0.0000001 + 1000000000000000000000 - 12345678901234567891")));
        Assert.Equal("m0 * 12.50 + 0.5 - 7 + 0.00", Formula.Text(Formula.Parse("m0 * 0012.50 + .5 - 7. + ۰٫۰۰")));
        Assert.Equal("m0 * 79228162514264337593543950335", Formula.Text(Formula.Parse("m0 * 79228162514264337593543950335")));
        Assert.Equal("عدد «79,228,162,514,264,337,593,543,950,336» در فرمول درست نیست.",
            Assert.Throws<FormulaException>(() => Formula.Parse("m0 * 79,228,162,514,264,337,593,543,950,336")).Message);

        // what is not arithmetic over measures is refused with a Persian message — nothing of it reaches SQL
        foreach (var text in new[] { "", "   ", "m0 +", "m0 m1", "(m0", "m0)", "m0); drop table forms.records; --", "sum(m0)", "m0 % 2", "m0 ^ 2", "'m0'",
                     "m123", "mx", "m", "1e5", "m0 || 1", "m0;", "x1", new string('1', 201), string.Concat(Enumerable.Repeat("(", 30)) + "m0" + new string(')', 30),
                     string.Join(" + ", Enumerable.Repeat("m0", 40)) })
        {
            var e = Assert.Throws<FormulaException>(() => Formula.Parse(text));
            Assert.Matches("[؀-ۿ]", e.Message);
        }

        // SQL: the measures' own expressions, numbers as parameters, a division by zero no value
        var ps = new SqlParams("t");
        var sql = Formula.Sql(Formula.Parse("m0 / (m1 - 12345.5)"), i => $"agg{i}", ps);
        Assert.Equal("(((agg0)::numeric) / nullif((((agg1)::numeric) - (@t0)::numeric), 0))", sql);
        Assert.Equal(12345.5m, ps.Values["t0"]);
        Assert.DoesNotContain("12345", sql);

        // in memory as the database computes it: no value of a division by zero or of a measure without one
        Assert.Null(Formula.Eval(Formula.Parse("m0 / m1"), i => i == 0 ? 5 : 0));
        Assert.Null(Formula.Eval(Formula.Parse("m0 + 1"), _ => null));
        Assert.Equal(-2.5m, Formula.Eval(Formula.Parse("-(m0 + m1) / 2"), i => i == 0 ? 2 : 3));
        Assert.Null(Formula.Eval(Formula.Parse("m0 * m0 * m0"), _ => decimal.MaxValue));
    }

    [Fact]
    public void CalculatedMeasuresAreCheckedAgainstTheDataset()
    {
        static List<string> Errors(QuerySpec spec, Scope? scope = null) => QueryCompiler.Errors(Loan, spec, scope ?? Full, 5000);
        static QuerySpec By(params MeasureSpec[] measures) => new() { Dataset = Loan.Key, Dimensions = [new() { Field = "branch" }], Measures = [.. measures] };
        MeasureSpec count = new() { Agg = "count" }, sum = new() { Agg = "sum", Field = "amount" };
        static MeasureSpec F(string text, string? format = null) => new() { Agg = Aggregations.Formula, Formula = text, Format = format };

        Assert.Empty(Errors(By(count, sum, F("m1 / m0", "currency"), new MeasureSpec { Agg = "count", Window = "percent_of_total" })));
        // a formula reads other measures (not itself, none missing, no share or running total, no date) and nothing of its own
        Assert.Single(Errors(By(count, F("m1 * 2"))), e => e.Contains("خودش"));
        Assert.Single(Errors(By(count, F("m5"))), e => e.Contains("m5"));
        Assert.Single(Errors(By(new MeasureSpec { Agg = "count", Window = "percent_of_total" }, F("m0 * 100"))), e => e.Contains("سهم"));
        Assert.Single(Errors(By(new MeasureSpec { Agg = "max", Field = "createdAt" }, F("m0 + 1"))), e => e.Contains("تاریخ"));
        Assert.Single(Errors(By(F("m1 + 1"), F("m0 + 1"))), e => e.Contains("به خودش می‌رسد"));
        Assert.NotEmpty(Errors(By(count, new MeasureSpec { Agg = Aggregations.Formula, Formula = "m0", Field = "amount" })));
        Assert.NotEmpty(Errors(By(count, F("m0", "hours"))));
        Assert.NotEmpty(Errors(By(count, F("m0 +"))));
        Assert.NotEmpty(Errors(By(new MeasureSpec { Agg = "count", Formula = "m0" })));
        // a share or a running total: of a count or a sum, by a grouping; a running total along a continuous time grouping
        Assert.NotEmpty(Errors(By(new MeasureSpec { Agg = "avg", Field = "amount", Window = "percent_of_total" })));
        Assert.NotEmpty(Errors(By(new MeasureSpec { Agg = "count", Window = "moving_average" })));
        Assert.NotEmpty(Errors(By(new MeasureSpec { Agg = "count", Window = "cumulative" })));
        Assert.NotEmpty(Errors(new QuerySpec { Dataset = Loan.Key, Measures = [new() { Agg = "count", Window = "percent_of_total" }] }));
        Assert.Empty(Errors(new QuerySpec
        {
            Dataset = Loan.Key, Dimensions = [new() { Field = "createdAt", Bucket = "jalali_month" }, new() { Field = "branch" }],
            Measures = [new() { Agg = "sum", Field = "amount", Window = "cumulative" }],
        }));
        Assert.NotEmpty(Errors(new QuerySpec
        {
            Dataset = Loan.Key, Dimensions = [new() { Field = "createdAt", Bucket = "weekday" }], Measures = [new() { Agg = "count", Window = "cumulative" }],
        }));
        // a measure's condition: the report's filter rules — known fields, operators that fit them, no masked one
        Assert.Empty(Errors(By(new MeasureSpec { Agg = "count", Filter = JsonNode.Parse("""{"all":[{"field":"decision","op":"eq","value":"approved"},{"field":"vip","op":"eq","value":true}]}""") })));
        Assert.Single(Errors(By(new MeasureSpec { Agg = "count", Filter = JsonNode.Parse("""{"field":"salary","op":"gt","value":1}""") })), e => e.StartsWith("شرط سنجهٔ m0", StringComparison.Ordinal));
        Assert.NotEmpty(Errors(By(new MeasureSpec { Agg = "count", Filter = JsonNode.Parse("""{"field":"amount","op":"withinLastDays","value":3}""") })));
        var masked = new Scope { ViewSensitive = false };
        var byCode = By(new MeasureSpec { Agg = "count", Filter = JsonNode.Parse("""{"field":"nationalCode","op":"eq","value":"0012345678"}""") });
        Assert.NotEmpty(Errors(byCode, masked));
        Assert.Empty(Errors(byCode));
        Assert.True(QueryCompiler.BySensitive(Loan, byCode, new Scope { ViewSensitive = true, SensitiveRows = "true", SensitiveKeys = new HashSet<string> { "nationalCode" } }, null));
        // a condition on the measures: by a grouping, of its measures' keys, comparisons only
        var having = By(count, sum);
        having.Having = JsonNode.Parse("""{"all":[{"field":"m0","op":"gte","value":10},{"field":"m1","op":"between","value":[1,2]}]}""");
        Assert.Empty(Errors(having));
        having.Having = JsonNode.Parse("""{"field":"m0","op":"contains","value":"1"}""");
        Assert.NotEmpty(Errors(having));
        having.Having = JsonNode.Parse("""{"field":"amount","op":"gt","value":1}""");
        Assert.NotEmpty(Errors(having));
        having.Having = JsonNode.Parse("""{"field":"m2","op":"gt","value":1}""");
        Assert.NotEmpty(Errors(having));
        Assert.NotEmpty(Errors(new QuerySpec { Dataset = Loan.Key, Measures = [count], Having = JsonNode.Parse("""{"field":"m0","op":"gt","value":1}""") }));
        Assert.Equal((0, 1, (int?)null, (int?)null), (QueryCompiler.MeasureIndex(having, "m0")!.Value, QueryCompiler.MeasureIndex(having, "m1")!.Value,
            QueryCompiler.MeasureIndex(having, "m01"), QueryCompiler.MeasureIndex(having, "m2")));

        // labels say what each measure is
        var labelled = By(new MeasureSpec { Agg = "count", Filter = JsonNode.Parse("""{"field":"decision","op":"eq","value":"approved"}""") }, count, F("m0 / m1", "percent"),
            new() { Agg = "sum", Field = "amount", Window = "percent_of_total" });
        string Label(int j) => QueryCompiler.MeasureLabel(Loan, Loan.Field(labelled.Measures[j].Field), labelled.Measures[j], spec: labelled);
        Assert.EndsWith("(نتیجه بررسی: تأیید شده)", Label(0));
        Assert.Equal($"«{Label(0)}» ÷ «{Label(1)}»", Label(2));
        Assert.Equal("مجموع مبلغ وام (سهم از کل)", Label(3));
        Assert.StartsWith("«تعداد", NlService.Describe(Loan, labelled), StringComparison.Ordinal);
        Assert.DoesNotContain(" و تعداد", NlService.Describe(Loan, labelled)); // the measures a formula reads are its columns, not the question
    }

    [Fact]
    public void RatesSharesAndRunningTotalsInQuestions()
    {
        // «نرخ/درصد X»: the rows that meet X over every row — a formula over two counts, the condition the first count's own
        var p = Parse("نرخ تأیید وام‌ها به تفکیک شعبه");
        Assert.Equal(ReportSeed.Dataset, p.Spec!.Dataset);
        Assert.Equal("branch", p.Spec.Dimensions.Single().Field);
        Assert.Equal((Aggregations.Formula, "m1 / m2", "percent"), (p.Spec.Measures[0].Agg, p.Spec.Measures[0].Formula, p.Spec.Measures[0].Format));
        Assert.Equal("approved", ((JsonObject)p.Spec.Measures[1].Filter!["all"]![0]!)["value"]!.ToString());
        Assert.True(Raval.Core.Conditions.Condition.IsEmpty(p.Spec.Measures[2].Filter));
        Assert.Null(Filter(p.Spec, "decision")); // what is rated is not a filter of the report
        Assert.Equal("نرخ «تأیید شده»", p.Spec.Measures[0].Label);
        Assert.Empty(QueryCompiler.Errors(Loan, p.Spec, Full, 5000));

        p = Parse("درصد وام‌های رد شده به تفکیک نوع وام در سال ۱۴۰۴");
        Assert.Equal(("loanType", "rejected", 1404), (p.Spec!.Dimensions.Single().Field, ((JsonObject)p.Spec.Measures[1].Filter!["all"]![0]!)["value"]!.ToString(), p.Spec.TimeRange!.JalaliYear));
        Assert.Equal("درصد «رد شده»", p.Spec.Measures[0].Label);
        // the other conditions stay the report's: the rate of approvals among home loans
        p = Parse("نرخ تأیید وام‌های مسکن");
        Assert.Equal("home", Filter(p.Spec!, "loanType")!["value"]!.ToString());
        Assert.Equal("approved", ((JsonObject)p.Spec!.Measures[1].Filter!["all"]![0]!)["value"]!.ToString());
        // of a yes/no field its rate, by a grouping too
        p = Parse("درصد کارهای معوق به تفکیک مرحله");
        Assert.Equal(("avg", "overdue", "step"), (p.Spec!.Measures.Single().Agg, p.Spec.Measures.Single().Field, p.Spec.Dimensions.Single().Field));
        p = Parse("درصد وام‌های مشتری ویژه به تفکیک شعبه");
        Assert.Equal(("avg", "vip"), (p.Spec!.Measures.Single().Agg, p.Spec.Measures.Single().Field));

        // «سهم/درصد … به تفکیک …» with nothing to rate: each group's share of the total
        p = Parse("سهم هر شعبه از وام‌ها");
        Assert.Equal(("branch", "count", "percent_of_total"), (p.Spec!.Dimensions.Single().Field, p.Spec.Measures.Single().Agg, p.Spec.Measures.Single().Window));
        p = Parse("سهم هر نوع وام از مجموع مبلغ وام");
        Assert.Equal(("loanType", "sum", "amount", "percent_of_total"),
            (p.Spec!.Dimensions.Single().Field, p.Spec.Measures.Single().Agg, p.Spec.Measures.Single().Field, p.Spec.Measures.Single().Window));
        // «توزیع» stays the counts of each group
        p = Parse("توزیع وام‌ها بر اساس نتیجه بررسی");
        Assert.Equal(("decision", null), (p.Spec!.Dimensions.Single().Field, p.Spec.Measures.Single().Window));

        // «تجمعی»: a running total along time, by month unless the question names a bucket
        p = Parse("تعداد تجمعی وام‌ها");
        Assert.Equal(("createdAt", "jalali_month"), (p.Spec!.Dimensions.Single().Field, p.Spec.Dimensions.Single().Bucket));
        Assert.Equal(("cumulative", "line"), (p.Spec.Measures.Single().Window, p.Spec.Chart));
        p = Parse("مجموع مبلغ وام‌ها به صورت تجمعی هفتگی به تفکیک شعبه");
        Assert.Equal(["week", null], p.Spec!.Dimensions.Select(d => d.Bucket));
        Assert.Equal(("sum", "cumulative"), (p.Spec.Measures.Single().Agg, p.Spec.Measures.Single().Window));
        Assert.Empty(QueryCompiler.Errors(Loan, p.Spec, Full, 5000));
        // a stacked chart is «انباشته», not a running total
        p = Parse("تعداد وام‌ها به تفکیک نوع وام و شعبه به صورت انباشته");
        Assert.Equal(("stacked", null), (p.Spec!.Chart, p.Spec.Measures.Single().Window));
    }

    [Fact]
    public void AVisualFollowsCalculatedMeasuresWhenTheyChange()
    {
        static MeasureSpec C(string? filter = null, string? window = null) =>
            new() { Agg = "count", Filter = filter is null ? null : JsonNode.Parse(filter), Window = window };
        static MeasureSpec F(string text) => new() { Agg = Aggregations.Formula, Formula = text, Format = "percent" };
        static QuerySpec Of(params MeasureSpec[] m) => new() { Dataset = "form:loan", Dimensions = [new() { Field = "branch" }], Measures = [.. m] };
        const string approved = """{"field":"decision","op":"eq","value":"approved"}""";
        var from = Of(C(approved), C(), F("m0 / m1"), C(window: "percent_of_total"));
        // reordered: the rate follows its counts wherever they are
        Assert.Equal(new Dictionary<string, string> { ["m0"] = "m2", ["m1"] = "m0", ["m2"] = "m1", ["m3"] = "m3" },
            Visuals.Moves(from, Of(C(), F("m2 / m0"), C(approved), C(window: "percent_of_total"))));
        // a count of another condition, a share no more, a formula of other arithmetic: other measures
        Assert.Equal(new Dictionary<string, string> { ["m1"] = "m1" },
            Visuals.Moves(from, Of(C("""{"field":"decision","op":"eq","value":"rejected"}"""), C(), F("m0 / m1"), C())));
        Assert.Equal(new Dictionary<string, string> { ["m0"] = "m0", ["m1"] = "m1", ["m3"] = "m3" },
            Visuals.Moves(from, Of(C(approved), C(), F("m1 / m0"), C(window: "percent_of_total"))));
        // the count a formula reads removed: the formula goes too
        Assert.Equal(new Dictionary<string, string> { ["m0"] = "m0", ["m3"] = "m2" },
            Visuals.Moves(from, Of(C(approved), F("m0 / m0"), C(window: "percent_of_total"))));
    }

    [Fact]
    public void AdviceAndNarrativesOfSharesAndRates()
    {
        // shares add up to the whole: a donut, and the narrative states no total of a share
        var share = Result(null, [("a", "الف", 0.5), ("b", "ب", 0.3), ("c", "ج", 0.2)], format: "percent", total: 1);
        share.Columns[1] = new ResultColumn { Key = "m0", Label = "تعداد درخواست (سهم از کل)", Role = "measure", Agg = "count", Window = "percent_of_total", Format = "percent", Type = "number" };
        var byGroup = new QuerySpec { Dataset = "x", Dimensions = [new() { Field = "g" }], Measures = [new() { Agg = "count", Window = "percent_of_total" }] };
        Assert.Equal("donut", ChartAdvisor.Recommend(byGroup, share).Type);
        var facts = Narrative.Facts(share, byGroup);
        Assert.DoesNotContain(facts, f => f.Kind == "total");
        Assert.Contains(facts, f => f.Kind == "max" && f.Text.Contains("۵۰٪") && !f.Text.Contains("٪ از کل"));

        // a rate and its counts of a few branches: bars, not a radar of three axes; never a donut or stacked
        var rate = Points(5, "number", "number", "number");
        rate.Columns[1] = new ResultColumn { Key = "m0", Label = "نرخ «تأیید شده»", Role = "measure", Agg = Aggregations.Formula, Format = "percent", Type = "number" };
        Assert.Equal("bar", ChartAdvisor.Recommend(new QuerySpec { Dataset = "x", Measures = [new()] }, rate).Type);
        rate.Totals = new JsonObject { ["m0"] = 0.45, ["m1"] = 100, ["m2"] = 220 };
        var rateFacts = Narrative.Facts(rate, byGroup);
        Assert.Contains(rateFacts, f => f.Kind == "total" && f.Text.StartsWith("نرخ «تأیید شده» در کل", StringComparison.Ordinal));
    }
}
