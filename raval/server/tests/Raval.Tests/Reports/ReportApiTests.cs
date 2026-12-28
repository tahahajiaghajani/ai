using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using ClosedXML.Excel;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Ai;
using Raval.Core.Jobs;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

public class ReportApiTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private static decimal N(JsonNode? n) => ReportEngine.Num(n) ?? 0;

    /// <summary>The same JSON value (jsonb keeps no key order).</summary>
    private static void Same(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), actual), $"expected {expected}, got {actual?.ToJsonString()}");

    [DbFact]
    public async Task CatalogueIsTrimmedAndMasked()
    {
        var analyst = await fx.Client("rpt_analyst");
        var cat = await analyst.GetJson("/api/reports/catalog");
        var datasets = cat["datasets"]!.AsArray();
        var loan = datasets.First(d => d!["key"]!.ToString() == ReportSeed.Dataset)!;
        var nc = loan["fields"]!.AsArray().First(f => f!["key"]!.ToString() == "nationalCode")!;
        Assert.True(nc["masked"]!.GetValue<bool>());
        Assert.Equal(["count"], nc["aggs"]!.AsArray().Select(x => x!.ToString()));
        Assert.DoesNotContain(loan["fields"]!.AsArray(), f => f!["key"]!.ToString() == "attachment"); // files are not reportable
        Assert.DoesNotContain(datasets, d => d!["key"]!.ToString() is "audit" or "aiUsage");
        Assert.NotEmpty(cat["examples"]!.AsArray());

        var nobody = await fx.Client("rpt_nobody");
        var none = (await nobody.GetJson("/api/reports/catalog"))["datasets"]!.AsArray();
        Assert.DoesNotContain(none, d => d!["key"]!.ToString() == ReportSeed.Dataset);
        var r = await nobody.PostAsJsonAsync("/api/reports/query", new { spec = new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } } } });
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);

        var values = await analyst.GetJson($"/api/reports/values?dataset={ReportSeed.Dataset}&field=branch");
        Assert.Contains(values.AsArray(), v => v!["label"]!.ToString() == "اصفهان");
    }

    /// <summary>A form published, renamed or deleted is the catalogue's at once, though the catalogue keeps what it read for
    /// half a minute: the demo makes its reports seconds after publishing their forms, and a designer reports on a form just
    /// published.</summary>
    [DbFact]
    public async Task AFormPublishedRenamedOrDeletedIsTheCataloguesAtOnce()
    {
        var admin = await fx.Client("rpt_admin");
        async Task<JsonNode?> Dataset(string key) =>
            (await admin.GetJson("/api/reports/catalog"))["datasets"]!.AsArray().SingleOrDefault(d => d!["key"]!.ToString() == "form:" + key);
        var key = "catalogued_" + Guid.NewGuid().ToString("N")[..8];
        Assert.Null(await Dataset(key)); // the catalogue is read, and kept, before the form exists
        var ws = await Raval.Tests.Forms.FormsKit.Workspace(admin, "catalogued_" + Guid.NewGuid().ToString("N")[..6]);
        var form = await Raval.Tests.Forms.FormsKit.Form(admin, ws, key, """
            {"components":[{"type":"text","key":"customer","label":"مشتری"},{"type":"number","key":"amount","label":"مبلغ"}]}
            """);
        await Raval.Tests.Forms.FormsKit.Create(admin, form, new { customer = "رضایی", amount = 120 });

        var published = await Dataset(key);
        Assert.NotNull(published);
        Assert.Equal("فرم " + key, published!["label"]!.ToString());
        var summed = await admin.PostJson("/api/reports/query", new { spec = new { dataset = "form:" + key, measures = new object[] { new { agg = "sum", field = "amount" } } } });
        Assert.Equal(120, N(summed["result"]!["totals"]!["m0"]));

        await admin.PutJson($"/api/forms/{form}", new { title = "فرم بازنامیده" });
        Assert.Equal("فرم بازنامیده", (await Dataset(key))?["label"]?.ToString());

        Assert.True((await admin.DeleteAsync($"/api/forms/{form}")).IsSuccessStatusCode);
        Assert.Null(await Dataset(key));
        var gone = await admin.PostAsJsonAsync("/api/reports/query", new { spec = new { dataset = "form:" + key, measures = new[] { new { agg = "count" } } } });
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [DbFact]
    public async Task QueryReturnsRowsChartAndNarrative()
    {
        var c = await fx.Client("rpt_analyst");
        var res = await c.PostJson("/api/reports/query", new
        {
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "sum", field = "amount" } } },
        });
        Assert.Equal(3, res["result"]!["rows"]!.AsArray().Count);
        // the record shared item-level with someone else is not the analyst's to see
        Assert.Equal(S.Records.Where(x => !x.Shared).Sum(x => x.Amount), N(res["result"]!["totals"]!["m0"]));
        Assert.Equal("donut", res["chart"]!["type"]!.ToString());
        Assert.Contains("تهران", res["narrative"]!["text"]!.ToString());
        Assert.Contains("مجموع مبلغ وام", res["understood"]!.ToString());
        var bad = await c.PostAsJsonAsync("/api/reports/query", new { spec = new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "sum", field = "branch" } } } });
        Assert.Equal(422, (int)bad.StatusCode);
    }

    [DbFact]
    public async Task NaturalLanguageWithRulesAndWithTheModel()
    {
        var c = await fx.Client("rpt_analyst");
        fx.App.Ai.Available = false;
        try
        {
            var a = await c.PostJson("/api/reports/nl", new { question = "مجموع مبلغ وام‌ها به تفکیک شعبه" });
            Assert.True(a["ok"]!.GetValue<bool>());
            Assert.Equal("rules", a["source"]!.ToString());
            Assert.Equal(S.Records.Where(x => !x.Shared).Sum(x => x.Amount), N(a["result"]!["totals"]!["m0"]));
            Assert.Contains(a["notes"]!.AsArray(), n => n!.ToString().Contains("قاعده‌محور"));
            var unknown = await c.PostJson("/api/reports/nl", new { question = "هوای فردا چطور است" });
            Assert.False(unknown["ok"]!.GetValue<bool>());
            Assert.NotEmpty(unknown["suggestions"]!.AsArray());
        }
        finally { fx.App.Ai.Available = true; }

        ChatRequest? seen = null;
        fx.App.Ai.Responder = req =>
        {
            seen = req;
            return req.JsonSchema is null ? "" : """
                {"dataset":"form:loan","measures":[{"agg":"count","field":"none"}],"dimensions":[{"field":"loanType","bucket":"none"}],
                 "filters":[{"field":"decision","op":"eq","value":"تأیید شده"}],"timePreset":"none","sort":"desc","limit":10,"chart":"pie","compare":"none"}
                """;
        };
        try
        {
            var ai = await c.PostJson("/api/reports/nl", new { question = "سهم انواع وام‌های تأییدشده" });
            Assert.Equal("ai", ai["source"]!.ToString());
            Assert.Equal("pie", ai["spec"]!["chart"]!.ToString());
            Assert.Equal("approved", ai["spec"]!["filters"]!["all"]![0]!["value"]!.ToString()); // label mapped to the option value
            Assert.Equal(S.Records.Count(x => x.Status == "approved" && !x.Shared), (int)N(ai["result"]!["totals"]!["m0"]));
            var schema = seen!.JsonSchema!.ToJsonString();
            Assert.Contains("form:loan", schema);
            Assert.DoesNotContain("nationalCode", schema);
            Assert.DoesNotContain("nationalCode", string.Join("\n", seen.Messages.Select(m => m.Content)));
            Assert.DoesNotContain('\r', string.Join("\n", seen.Messages.Select(m => m.Content))); // the same lines from the Windows service
            Assert.DoesNotContain("audit", seen.JsonSchema!["properties"]!["dataset"]!["enum"]!.AsArray().Select(x => x!.ToString()));

            // unusable model output → the rule parser answers
            fx.App.Ai.Responder = _ => "not json at all";
            var fallback = await c.PostJson("/api/reports/nl", new { question = "تعداد وام‌ها به تفکیک شعبه" });
            Assert.Equal("rules", fallback["source"]!.ToString());
            Assert.Equal("branch", fallback["spec"]!["dimensions"]![0]!["field"]!.ToString());
        }
        finally { fx.App.Ai.Responder = null; }

        var recent = await c.GetJson("/api/reports/questions");
        Assert.Contains(recent.AsArray(), q => q!["question"]!.ToString() == "مجموع مبلغ وام‌ها به تفکیک شعبه");
    }

    [DbFact]
    public async Task QuestionsNameTheirOtherDatasetAndAConfidentialMeasureIsRefused()
    {
        var c = await fx.Client("rpt_analyst");
        fx.App.Ai.Available = false;
        try
        {
            // «درخواست‌ها» is the form «درخواست وام»; process cases fit too, so the answer says so and is less sure
            var a = await c.PostJson("/api/reports/nl", new { question = "تعداد درخواست‌ها به تفکیک ماه" });
            Assert.True(a["ok"]!.GetValue<bool>());
            Assert.Equal(ReportSeed.Dataset, a["spec"]!["dataset"]!.ToString());
            Assert.Equal(S.Records.Count(x => !x.Shared), (int)N(a["result"]!["totals"]!["m0"]));
            Assert.True(a["confidence"]!.GetValue<double>() <= NlService.MaxConfidenceWhenAmbiguous);
            Assert.Contains(a["notes"]!.AsArray(), n => n!.ToString().Contains("«پرونده‌های فرایند»"));
            var chosen = await c.PostJson("/api/reports/nl", new { question = "تعداد درخواست‌ها به تفکیک ماه", dataset = "instances" });
            Assert.Equal("instances", chosen["spec"]!["dataset"]!.ToString());
            Assert.DoesNotContain(chosen["notes"]!.AsArray(), n => n!.ToString().Contains("جور است"));
        }
        finally { fx.App.Ai.Available = true; }

        // the analyst may not see national codes: asking for one is refused, with no other measure and no model call
        var calls = 0;
        fx.App.Ai.Responder = _ => { calls++; return "{}"; };
        try
        {
            var refused = await c.PostJson("/api/reports/nl", new { question = "بیشترین کد ملی متقاضیان وام" });
            Assert.False(refused["ok"]!.GetValue<bool>());
            Assert.Contains("«کد ملی» محرمانه است", refused["error"]!.ToString());
            Assert.Null(refused["spec"]);
            Assert.Equal(0, calls);
        }
        finally { fx.App.Ai.Responder = null; }
    }

    [DbFact]
    public async Task RqlTextIsKeptWithAReportAndParsedForWhoeverRunsIt()
    {
        var analyst = await fx.Client("rpt_analyst");
        const string rql = "«نوع وام» = «مسکن» AND «مبلغ وام» >= 100000000";
        var spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } }, rql };
        int Expected(Func<SeedRecord, bool> who) => S.Records.Count(x => !x.Shared && x.LoanType == "home" && x.Amount >= 100_000_000 && who(x));

        // the builder's run: narrowed, and the text comes back as written (not merged into the filters)
        var adHoc = await analyst.PostJson("/api/reports/query", new { spec });
        Assert.Equal(Expected(_ => true), (int)N(adHoc["result"]!["totals"]!["m0"]));
        Assert.Equal(rql, adHoc["spec"]!["rql"]!.ToString());
        Assert.Null(adHoc["spec"]!["filters"]);
        Assert.Contains("جستجو: " + rql, adHoc["understood"]!.ToString());

        // saved with the report, and run by the Tehran reader within their own rows (RQL narrows, never widens)
        var id = (await analyst.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "وام‌های مسکن بالای ۱۰۰ میلیون", spec }))["id"]!.ToString();
        Assert.Equal(rql, (await analyst.GetJson($"/api/reports/{id}"))["spec"]!["rql"]!.ToString());
        var reader = await fx.Client("rpt_tehran");
        var run = await reader.PostJson($"/api/reports/{id}/run", new { });
        Assert.Equal(Expected(x => x.Branch == "tehran"), (int)N(run["result"]!["totals"]!["m0"]));
        using (var wb = new XLWorkbook(await (await analyst.GetAsync($"/api/reports/{id}/export")).Content.ReadAsStreamAsync()))
            Assert.Contains(wb.Worksheets.First().RowsUsed(), r => r.Cell(1).GetString() == "جمع کل" && r.Cell(2).GetString() == Expected(_ => true).ToString());

        // a wrong text is not saved
        var bad = await analyst.PostAsJsonAsync("/api/reports", new
        {
            workspaceId = S.Workspace, title = "x", spec = new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } }, rql = "مبلع > 5" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.NotNull(JsonNode.Parse(await bad.Content.ReadAsStringAsync())!["errors"]!["rql"]);
    }

    [DbFact]
    public async Task SavedReportsAreSecurablesUnderTheWorkspace()
    {
        var analyst = await fx.Client("rpt_analyst");
        var created = await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها به تفکیک شعبه",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
            visual = new { type = "bar" },
        });
        var id = created["id"]!.ToString();

        // the Tehran reader inherits «view reports» from the workspace and sees only their rows
        var reader = await fx.Client("rpt_tehran");
        Assert.Contains((await reader.GetJson("/api/reports")).AsArray(), r => r!["id"]!.ToString() == id);
        var run = await reader.PostJson($"/api/reports/{id}/run", new { });
        Assert.Equal(["tehran"], run["result"]!["rows"]!.AsArray().Select(r => r!["d0"]!.ToString()));
        Assert.Equal(S.Records.Count(x => x.Branch == "tehran" && !x.Shared), (int)N(run["result"]!["totals"]!["m0"]));
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync($"/api/reports/{id}", new { title = "x" })).StatusCode);

        // run-time filters (dashboards): a time range and a condition
        var filtered = await analyst.PostJson($"/api/reports/{id}/run", new
        {
            timeRange = new { preset = "last_n", last = 60, unit = "day" },
            filters = new[] { new { field = "loanType", op = "eq", value = "home" } },
        });
        var p = Periods.Resolve(new TimeRangeSpec { Preset = "last_n", Last = 60, Unit = "day" }, DateTime.UtcNow)!;
        Assert.Equal(S.Records.Count(x => x.LoanType == "home" && !x.Shared && x.CreatedAt >= p.From && x.CreatedAt < p.To), (int)N(filtered["result"]!["totals"]!["m0"]));

        var nobody = await fx.Client("rpt_nobody");
        Assert.Equal(HttpStatusCode.NotFound, (await nobody.GetAsync($"/api/reports/{id}")).StatusCode);
        Assert.DoesNotContain((await nobody.GetJson("/api/reports")).AsArray(), r => r!["id"]!.ToString() == id);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync("/api/reports", new { workspaceId = S.Workspace, title = "x", spec = new { dataset = "instances", measures = new[] { new { agg = "count" } } } })).StatusCode);

        await analyst.PutJson($"/api/reports/{id}", new { title = "وام‌ها بر اساس شعبه", spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } } });
        Assert.Equal("وام‌ها بر اساس شعبه", (await analyst.GetJson($"/api/reports/{id}"))["title"]!.ToString());

        // Excel: right-to-left, Persian headers, numbers as numbers, total row
        var xlsx = await analyst.GetAsync($"/api/reports/{id}/export");
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        Assert.Equal(ExcelExport.ContentType, xlsx.Content.Headers.ContentType!.MediaType);
        using (var wb = new XLWorkbook(await xlsx.Content.ReadAsStreamAsync()))
        {
            var ws = wb.Worksheets.First();
            Assert.True(ws.RightToLeft);
            Assert.Equal("وام‌ها بر اساس شعبه", ws.Cell(1, 1).GetString());
            Assert.Equal("شعبه", ws.Cell(4, 1).GetString());
            var rows = ws.RowsUsed().Select(r => (r.Cell(1).GetString(), r.Cell(2).GetString())).ToList();
            Assert.Contains(("جمع کل", "179"), rows);
            Assert.Contains(rows, r => r.Item1 == "تهران" && r.Item2 == "89");
        }
        var audit = await fx.App.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = 'report.exported' and object_id = @id", new { id });
        Assert.Equal(1, audit);

        Assert.Equal(HttpStatusCode.OK, (await analyst.DeleteAsync($"/api/reports/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await analyst.GetAsync($"/api/reports/{id}")).StatusCode);
    }

    [DbFact]
    public async Task APivotsExcelFileKeepsItsLayoutWithTheDatabasesTotals()
    {
        // branch and loan type down, the decision across; the count and the average amount — of the top six rows (of ten)
        var admin = await fx.Client("rpt_admin");
        var spec = new
        {
            dataset = ReportSeed.Dataset,
            dimensions = new[] { new { field = "branch" }, new { field = "loanType" }, new { field = "decision" } },
            measures = new object[] { new { agg = "count" }, new { agg = "avg", field = "amount" } },
            limit = 6,
        };
        var id = (await admin.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "وام‌ها به تفکیک شعبه، نوع و نتیجه", spec, visual = new { type = "pivot" } }))["id"]!.ToString();
        var run = (await admin.PostJson($"/api/reports/{id}/run", new { }))["result"]!;
        Assert.True(run["truncated"]!.GetValue<bool>());
        var rows = run["rows"]!.AsArray().OfType<JsonObject>().ToList();
        var totals = run["pivot"]!["totals"]!.AsArray().OfType<JsonObject>().ToList();
        string[] labels = [.. run["columns"]!.AsArray().Where(c => c!["role"]!.ToString() == "measure").Select(c => c!["label"]!.ToString())];
        JsonObject? Total(string by, params string[] values) =>
            totals.SingleOrDefault(t => string.Join(",", t["by"]!.AsArray().Select(x => x!.ToString())) == by && by.Split(',').Select((k, i) => t[k]!.ToString() == values[i]).All(same => same));
        var decisions = rows.DistinctBy(x => x["d2"]!.ToString()).Select(x => (Key: x["d2"]!.ToString(), Label: x["d2Label"]!.ToString())).ToList();

        using var wb = new XLWorkbook(await (await admin.GetAsync($"/api/reports/{id}/export")).Content.ReadAsStreamAsync());
        var ws = wb.Worksheets.First();
        // two header rows: the groupings down, each decision over its count and average, then «جمع»
        Assert.Equal(("شعبه", "نوع وام"), (ws.Cell(4, 1).GetString(), ws.Cell(4, 2).GetString()));
        Assert.Equal([.. decisions.Select(d => d.Label), "جمع"], Enumerable.Range(0, decisions.Count + 1).Select(k => ws.Cell(4, 3 + 2 * k).GetString()));
        Assert.Equal([.. Enumerable.Repeat(labels, decisions.Count + 1).SelectMany(x => x)], Enumerable.Range(3, 2 * decisions.Count + 2).Select(c => ws.Cell(5, c).GetString()));
        void Values(int at, Func<string, JsonObject?> cell, JsonNode total)
        {
            for (var k = 0; k <= decisions.Count; k++)
            {
                var source = k < decisions.Count ? cell(decisions[k].Key) : total;
                for (var j = 0; j < 2; j++)
                {
                    var c = ws.Cell(at, 3 + 2 * k + j);
                    if (source is null) Assert.True(c.IsEmpty(), $"{c.Address} should be empty");
                    else Assert.Equal((double)N(source[$"m{j}"]), c.GetDouble(), 4);
                }
            }
        }

        // each branch: its subtotal row, its loan types under it (folded in the outline); the cells the rows' own
        var at = 6;
        foreach (var branch in rows.DistinctBy(x => x["d0"]!.ToString()))
        {
            var b = branch["d0"]!.ToString();
            Assert.Equal(branch["d0Label"]!.ToString(), ws.Cell(at, 1).GetString());
            Assert.True(ws.Cell(at, 1).Style.Font.Bold);
            Values(at, d => Total("d0,d2", b, d), Total("d0", b)!);
            at++;
            foreach (var type in rows.Where(x => x["d0"]!.ToString() == b).DistinctBy(x => x["d1"]!.ToString()))
            {
                var t = type["d1"]!.ToString();
                Assert.Equal(type["d1Label"]!.ToString(), ws.Cell(at, 2).GetString());
                Assert.Equal(1, ws.Row(at).OutlineLevel);
                Values(at, d => rows.SingleOrDefault(x => x["d0"]!.ToString() == b && x["d1"]!.ToString() == t && x["d2"]!.ToString() == d), Total("d0,d1", b, t)!);
                at++;
            }
        }
        // «جمع کل»: per decision over every record, and the grand total — not the six rows'
        Assert.Equal("جمع کل", ws.Cell(at, 1).GetString());
        Values(at, d => Total("d2", d), run["totals"]!);
        Assert.Equal(S.Records.Count, ws.Cell(at, 3 + 2 * decisions.Count).GetDouble());
        Assert.Equal((double)S.Records.Average(x => x.Amount), ws.Cell(at, 4 + 2 * decisions.Count).GetDouble(), 2);
        Assert.Contains("جمع‌ها همهٔ داده‌ها را می‌شمارند", ws.Cell(at + 1, 1).GetString());

        // drawn as a table, the same report's file lists its rows
        await admin.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها", spec, visual = new { type = "table" } });
        using var flat = new XLWorkbook(await (await admin.GetAsync($"/api/reports/{id}/export")).Content.ReadAsStreamAsync());
        Assert.Equal(["شعبه", "نوع وام", "نتیجه بررسی", .. labels], Enumerable.Range(1, 5).Select(c => flat.Worksheets.First().Cell(4, c).GetString()));
        // and its run has no subtotals, until the screen draws it as a pivot and asks for them
        Assert.Null((await admin.PostJson($"/api/reports/{id}/run", new { }))["result"]!["pivot"]);
        var pivoted = (await admin.PostJson($"/api/reports/{id}/run", new { chart = "pivot" }))["result"]!["pivot"]!;
        Assert.True(pivoted["complete"]!.GetValue<bool>());
        Assert.Equal(totals.Count, pivoted["totals"]!.AsArray().Count);
    }

    [DbFact]
    public async Task AReportsGoalsAndCellRulesAreKeptAndChecked()
    {
        var analyst = await fx.Client("rpt_analyst");
        var spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new object[] { new { agg = "count" }, new { agg = "sum", field = "amount" } } };
        var visual = JsonNode.Parse("""
            {"type":"bar","showTable":true,"colour":"red","measure":"m0",
             "goals":{"m0":{"target":80,"critical":40,"min":0,"max":120,"note":"dropped",
                            "rules":[{"op":"lt","value":40,"color":"critical"},{"op":"gte","value":80,"color":"good"}]},
                      "m1":{"better":"lower","target":2.5e9,"critical":4e9},
                      "m9":{"target":1},"d0":{"target":1},"m2":"x"}}
            """)!;
        var id = (await analyst.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "وام‌ها در برابر هدف", spec, visual }))["id"]!.ToString();
        var kept = """
            {"type":"bar","measure":"m0","showTable":true,"goals":{"m0":{"target":80,"critical":40,"min":0,"max":120,"rules":[{"op":"lt","value":40,"color":"critical"},{"op":"gte","value":80,"color":"good"}]},"m1":{"better":"lower","target":2500000000,"critical":4000000000}}}
            """.Trim();
        Same(kept, (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
        // every run carries it: the report page, its dashboards' widgets
        Same(kept, (await analyst.PostJson($"/api/reports/{id}/run", new { }))["extra"]!["visual"]);

        // a goal that contradicts itself is refused, and the saved one stays
        async Task<HttpResponseMessage> Put(object v) => await analyst.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها در برابر هدف", visual = v });
        foreach (var (bad, message) in new (string, string)[]
                 {
                     ("""{"goals":{"m0":{"target":40,"critical":80}}}""", "مرز قرمز باید پایین‌تر از هدف باشد."),
                     ("""{"goals":{"m0":{"better":"lower","target":80,"critical":40}}}""", "وقتی کمتر بهتر است، مرز قرمز باید بالاتر از هدف باشد."),
                     ("""{"goals":{"m0":{"min":10,"max":10}}}""", "ابتدای دامنهٔ عقربه باید کمتر از انتهای آن باشد."),
                     ("""{"goals":{"m0":{"target":"زیاد"}}}""", "هدف، مرز قرمز و دامنهٔ عقربه باید عدد باشند."),
                     ("""{"goals":{"m0":{"rules":[{"op":"between","value":1,"color":"good"}]}}}""", "هر قاعدهٔ رنگ"),
                 })
        {
            var refused = await Put(JsonNode.Parse(bad)!);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            Assert.Contains(message, await refused.Content.ReadAsStringAsync());
        }
        Same(kept, (await analyst.GetJson($"/api/reports/{id}"))["visual"]);

        // a change without a visual keeps it; one with a visual replaces it
        Assert.Equal(HttpStatusCode.OK, (await analyst.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها و هدف" })).StatusCode);
        Same(kept, (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
        Assert.Equal(HttpStatusCode.OK, (await Put(new { type = "gauge", goals = new { m0 = new { target = 150 } } })).StatusCode);
        Same("""{"type":"gauge","goals":{"m0":{"target":150}}}""", (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
    }

    [DbFact]
    public async Task AReportsSeriesKeepTheirMarksAndAxes()
    {
        // the loans' amount and number by branch: the amount as bars on the main axis, the number a line on the second
        var analyst = await fx.Client("rpt_analyst");
        var spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new object[] { new { agg = "sum", field = "amount" }, new { agg = "count" } } };
        var visual = JsonNode.Parse("""
            {"type":"bar","series":{"m0":{"type":"bar","axis":"right","colour":"red"},"m1":{"type":"line","axis":"left"},
                                    "m2":{"hidden":true,"type":"pie","axis":"top"},"m3":{"hidden":"yes"},"m9":{"type":"line"},"d0":{"axis":"left"},"m4":"line"}}
            """)!;
        var id = (await analyst.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "مبلغ و تعداد وام‌ها", spec, visual }))["id"]!.ToString();
        var kept = """{"type":"bar","series":{"m0":{"type":"bar","axis":"right"},"m1":{"type":"line","axis":"left"},"m2":{"hidden":true}}}""";
        Same(kept, (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
        // every run carries it: the report page, its dashboards' widgets
        Same(kept, (await analyst.PostJson($"/api/reports/{id}/run", new { }))["extra"]!["visual"]);

        // changing how it is drawn is changing the report: refused to its readers, audited for its editors
        var reader = await fx.Client("rpt_tehran");
        var swapped = new { type = "line", series = new { m0 = new { type = "line", axis = "left" }, m1 = new { type = "bar", axis = "right" } } };
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync($"/api/reports/{id}", new { title = "مبلغ و تعداد وام‌ها", visual = swapped })).StatusCode);
        Same(kept, (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
        Assert.Equal(HttpStatusCode.OK, (await analyst.PutAsJsonAsync($"/api/reports/{id}", new { title = "مبلغ و تعداد وام‌ها", visual = swapped })).StatusCode);
        Same("""{"type":"line","series":{"m0":{"type":"line","axis":"left"},"m1":{"type":"bar","axis":"right"}}}""", (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
        Assert.Equal(1, await fx.App.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = 'report.updated' and object_id = @id", new { id }));
    }

    /// <summary>A report's visual as saved (its values' colours included, which only a run gives a viewer, of their own result).</summary>
    private async Task<JsonNode?> StoredVisual(string id) =>
        JsonNode.Parse(await fx.App.Database.Db.Scalar<string>("select visual::text from rpt.reports where id = @id", new { id = Guid.Parse(id) }) ?? "null");

    /// <summary>The colours a report's visual gives its series (per measure) and its values (per grouping's value) are tokens of
    /// the chart palette: kept as sent, carried by every run and by its dashboards' widgets (a value's with that value drawn),
    /// refused in Persian when they are none — a typed colour too.</summary>
    [DbFact]
    public async Task AReportsColoursAreTokensKeptAndChecked()
    {
        var analyst = await fx.Client("rpt_analyst");
        var spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new object[] { new { agg = "count" }, new { agg = "sum", field = "amount" } } };
        var visual = JsonNode.Parse("""
            {"type":"stacked","colors":{"m0":"error","m1":"warning","m9":"info","d0":"blue","m2":null},
             "categoryColors":{"tehran":"success","isfahan":null,"":"neutral"}}
            """)!;
        var id = (await analyst.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "وام‌ها به رنگ وضعیت", spec, visual }))["id"]!.ToString();
        var kept = """{"type":"stacked","colors":{"m0":"error","m1":"warning"},"categoryColors":{"tehran":"success","":"neutral"}}""";
        Same(kept, await StoredVisual(id));
        // every loan has its branch: no row draws the empty value, so its colour stays with the report
        var drawn = """{"type":"stacked","colors":{"m0":"error","m1":"warning"},"categoryColors":{"tehran":"success"}}""";
        Same("""{"type":"stacked","colors":{"m0":"error","m1":"warning"}}""", (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
        Same(drawn, (await analyst.PostJson($"/api/reports/{id}/run", new { }))["extra"]!["visual"]);
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد رنگ وضعیت", layout = new object[] { new { id = "w1", type = "report", reportId = id, span = 12 } },
        }))["id"]!.ToString();
        var widget = (await analyst.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]!.AsArray().Single(w => w!["id"]!.ToString() == "w1")!;
        Same(drawn, widget["report"]!["visual"]);

        // a colour that is no token of the palette is refused, and the saved ones stay
        foreach (var (bad, key, message) in new (string, string, string)[]
                 {
                     ("""{"colors":{"m0":"#ff0000"}}""", "visual.colors.m0", "رنگ «#ff0000» از رنگ‌های نمودار نیست"),
                     ("""{"categoryColors":{"tehran":"crimson"}}""", "visual.categoryColors.tehran", "رنگ «crimson» از رنگ‌های نمودار نیست"),
                     ("""{"colors":{"m1":7}}""", "visual.colors.m1", "رنگ باید یکی از رنگ‌های نمودار باشد."),
                 })
        {
            var refused = await analyst.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها به رنگ وضعیت", visual = JsonNode.Parse(bad) });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
            var problem = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;
            Assert.Equal("رنگ سری‌های گزارش درست نیست.", problem["title"]!.ToString());
            Assert.Contains(message, problem["errors"]![key]![0]!.ToString());
        }
        var refusedNew = await analyst.PostAsJsonAsync("/api/reports", new { workspaceId = S.Workspace, title = "رنگ نادرست", spec, visual = JsonNode.Parse("""{"colors":{"m0":"rgb(0,0,0)"}}""") });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refusedNew.StatusCode);
        Same(kept, await StoredVisual(id));

        // the measures reordered: each keeps its colour, the values theirs
        Assert.Equal(HttpStatusCode.OK, (await analyst.PutAsJsonAsync($"/api/reports/{id}", new
        {
            title = "وام‌ها به رنگ وضعیت",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new object[] { new { agg = "sum", field = "amount" }, new { agg = "count" } } },
        })).StatusCode);
        Same("""{"type":"stacked","colors":{"m1":"error","m0":"warning"},"categoryColors":{"tehran":"success","":"neutral"}}""", await StoredVisual(id));
    }

    /// <summary>
    /// A value's colour is keyed by the value itself: each viewer gets with their run only the colours of the values their
    /// own result shows them — none of the rows a filter keeps from them, of a sensitive field they see masked, or of a report
    /// whose data they cannot read —; a report's or a dashboard's description gives none (a dashboard's leaves out the reports
    /// whose data its viewer cannot read); and an editor who saves the colours they were shown keeps those they were not.
    /// </summary>
    [DbFact]
    public async Task AValuesColourGoesOnlyToWhoeverIsShownTheValue()
    {
        var analyst = await fx.Client("rpt_analyst");
        var tehran = await fx.Client("rpt_tehran");
        var code = S.Records.First(r => r.Branch == "isfahan").NationalCode;
        var colours = JsonNode.Parse($$"""{"tehran":"success","isfahan":"error","mashhad":"warning","{{code}}":"neutral"}""")!;
        var byBranch = await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها به رنگ شعبه",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
            visual = new JsonObject { ["type"] = "bar", ["colors"] = new JsonObject { ["m0"] = "info" }, ["categoryColors"] = colours.DeepClone() },
        });
        var id = byBranch["id"]!.ToString();
        var byCode = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها به رنگ کد ملی",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "nationalCode" } }, measures = new[] { new { agg = "count" } } },
            visual = new JsonObject { ["type"] = "pie", ["categoryColors"] = colours.DeepClone() },
        }))["id"]!.ToString();
        static string Keys(JsonNode? visual) =>
            visual?["categoryColors"] is JsonObject colours ? string.Join(",", colours.Select(x => x.Key).Order(StringComparer.Ordinal)) : "";

        // the analyst reads every branch; the Tehran reader the rows of Tehran; the national code is masked for both
        Assert.Equal("isfahan,mashhad,tehran", Keys((await analyst.PostJson($"/api/reports/{id}/run", new { }))["extra"]!["visual"]));
        var theirs = await tehran.PostJson($"/api/reports/{id}/run", new { });
        Assert.Equal(["tehran"], theirs["result"]!["rows"]!.AsArray().Select(r => r!["d0"]!.ToString()));
        Assert.Equal("tehran", Keys(theirs["extra"]!["visual"]));
        Assert.Equal("info", theirs["extra"]!["visual"]!["colors"]!["m0"]!.ToString());
        Assert.Equal("", Keys((await tehran.PostJson($"/api/reports/{byCode}/run", new { }))["extra"]!["visual"]));
        Assert.Equal("", Keys((await analyst.PostJson($"/api/reports/{byCode}/run", new { }))["extra"]!["visual"]));
        foreach (var report in new[] { id, byCode })
        {
            Assert.Equal("", Keys((await tehran.GetJson($"/api/reports/{report}"))["visual"]));
            Assert.Equal("", Keys((await analyst.GetJson($"/api/reports/{report}"))["visual"]));
        }

        // a dashboard: its run gives each widget the colours of its own result; its description none, and to someone who reads
        // the workspace's dashboards and reports but not the loans, no report of the loans at all
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد رنگ شعبه‌ها",
            layout = new object[] { new { id = "w1", type = "report", reportId = id, span = 12 }, new { id = "w2", type = "report", reportId = byCode, span = 12 } },
        }))["id"]!.ToString();
        var widgets = (await tehran.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]!.AsArray();
        Assert.Equal("tehran", Keys(widgets.Single(w => w!["id"]!.ToString() == "w1")!["report"]!["visual"]));
        Assert.Equal("", Keys(widgets.Single(w => w!["id"]!.ToString() == "w2")!["report"]!["visual"]));
        var described = (await tehran.GetJson($"/api/dashboards/{d}"))["reports"]!.AsArray();
        Assert.Equal(2, described.Count);
        Assert.All(described, r => Assert.Equal("", Keys(r!["visual"])));
        var boardOnly = await fx.App.CreateUser("rpt_colours_board", orgUnitId: S.UnitTehran);
        await fx.App.Database.Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @ws, 'user', @id, @read)",
            new { ws = S.WorkspaceSec, id = boardOnly, read = Raval.Core.Access.BuiltinLevels.ReadLevel.Id });
        var access = fx.App.Services.GetRequiredService<Raval.Core.Access.AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        var board = await fx.Client("rpt_colours_board");
        var dashboard = await board.GetJson($"/api/dashboards/{d}");
        Assert.Equal(d, dashboard["id"]!.ToString());
        Assert.Empty(dashboard["reports"]!.AsArray());
        Assert.Null((await board.GetJson($"/api/reports/{id}"))["visual"]!["categoryColors"]);
        var refused = (await board.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]!.AsArray();
        Assert.All(refused, w => { Assert.False(w!["ok"]!.GetValue<bool>()); Assert.Null(w["report"]); });

        // the Tehran reader, the report's editor now, takes Tehran's colour back to its default and gives the chart another type:
        // the colours of the branches they are not shown stay with the report, as does the national code's
        await fx.App.Database.Db.Exec("""
            update iam.securables set inherits = false, acl_id = id where id = (select securable_id from rpt.reports where id = @id);
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
              select gen_random_uuid(), securable_id, 'user', @tehran, @design from rpt.reports where id = @id;
            """, new { id = Guid.Parse(id), tehran = S.TehranReader, design = Raval.Core.Access.BuiltinLevels.Design.Id });
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        var shown = (await tehran.PostJson($"/api/reports/{id}/run", new { }))["extra"]!["visual"]!.AsObject();
        shown["type"] = "hbar";
        shown["categoryColors"] = new JsonObject { ["tehran"] = null };
        Assert.Equal(HttpStatusCode.OK, (await tehran.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها به رنگ شعبه", visual = shown })).StatusCode);
        Same($$$"""{"type":"hbar","colors":{"m0":"info"},"categoryColors":{"isfahan":"error","mashhad":"warning","{{{code}}}":"neutral"}}""", await StoredVisual(id));
        // a colour they give a value they are shown is saved as given; one they send without a value's leaves the others as they are
        shown["categoryColors"] = new JsonObject { ["tehran"] = "info" };
        Assert.Equal(HttpStatusCode.OK, (await tehran.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها به رنگ شعبه", visual = shown })).StatusCode);
        shown.Remove("categoryColors");
        Assert.Equal(HttpStatusCode.OK, (await tehran.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها به رنگ شعبه", visual = shown })).StatusCode);
        Same($$$"""{"type":"hbar","colors":{"m0":"info"},"categoryColors":{"tehran":"info","isfahan":"error","mashhad":"warning","{{{code}}}":"neutral"}}""", await StoredVisual(id));
        Assert.Equal("tehran", Keys((await tehran.PostJson($"/api/reports/{id}/run", new { }))["extra"]!["visual"]));
    }

    /// <summary>
    /// A form is reportable the moment it is published, though someone read the catalogue a moment before (the report
    /// builder as it opens, the daily insights at start): publishing makes the catalogue forget its forms instead of keeping
    /// them for its 30 seconds — the demo's reports are made on forms it has just published.
    /// </summary>
    [DbFact]
    public async Task AFormIsReportableTheMomentItIsPublished()
    {
        var admin = await fx.Client("rpt_admin");
        static IEnumerable<string> Keys(JsonNode catalog) => catalog["datasets"]!.AsArray().Select(d => d!["key"]!.ToString());
        var ws = await Raval.Tests.Forms.FormsKit.Workspace(admin, "rpt_fresh");
        Assert.DoesNotContain("form:rpt_fresh_form", Keys(await admin.GetJson("/api/reports/catalog")));
        await Raval.Tests.Forms.FormsKit.Form(admin, ws, "rpt_fresh_form", """
            {"components":[{"type":"text","key":"customer","label":"مشتری"},{"type":"number","key":"amount","label":"مبلغ"}]}
            """);

        Assert.Contains("form:rpt_fresh_form", Keys(await admin.GetJson("/api/reports/catalog")));
        var run = await admin.PostAsJsonAsync("/api/reports/query", new { spec = new { dataset = "form:rpt_fresh_form", measures = new[] { new { agg = "count" } } } });
        Assert.Equal(HttpStatusCode.OK, run.StatusCode);
        var saved = await admin.PostAsJsonAsync("/api/reports", new
        {
            workspaceId = ws, title = "فرم تازه", spec = new { dataset = "form:rpt_fresh_form", measures = new[] { new { agg = "sum", field = "amount" } } },
        });
        Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
    }

    [DbFact]
    public async Task AReportsGoalsAndSeriesFollowTheirMeasuresWhenItsSpecChanges()
    {
        // the number of loans (at least 80, red under 40) and their amount (lower is better: 2.5e9, red over 4e9) by branch
        var analyst = await fx.Client("rpt_analyst");
        object Spec(params object[] measures) => new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures };
        object count = new { agg = "count" }, amount = new { agg = "sum", field = "amount" };
        var visual = JsonNode.Parse("""
            {"type":"bar","measure":"m1",
             "goals":{"m0":{"target":80,"critical":40},"m1":{"better":"lower","target":2.5e9,"critical":4e9}},
             "series":{"m0":{"type":"line","axis":"left"},"m1":{"type":"bar"}}}
            """)!;
        var id = (await analyst.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "وام‌ها و هدف‌هایشان", spec = Spec(count, amount), visual }))["id"]!.ToString();
        async Task<JsonNode> Saved(object spec)
        {
            Assert.Equal(HttpStatusCode.OK, (await analyst.PutAsJsonAsync($"/api/reports/{id}", new { title = "وام‌ها و هدف‌هایشان", spec })).StatusCode);
            return (await analyst.GetJson($"/api/reports/{id}"))["visual"]!;
        }

        // the measures swapped: each goal and series stays with its measure
        Same("""
            {"type":"bar","measure":"m0",
             "goals":{"m1":{"target":80,"critical":40},"m0":{"better":"lower","target":2500000000,"critical":4000000000}},
             "series":{"m1":{"type":"line","axis":"left"},"m0":{"type":"bar"}}}
            """, await Saved(Spec(amount, count)));
        // the number dropped: its goal goes with it, never onto the amount that now holds its column
        var amountOnly = """{"type":"bar","measure":"m0","goals":{"m0":{"better":"lower","target":2500000000,"critical":4000000000}},"series":{"m0":{"type":"bar"}}}""";
        Same(amountOnly, await Saved(Spec(amount)));
        var run = await analyst.PostJson($"/api/reports/{id}/run", new { });
        Assert.Equal("sum", run["result"]!["columns"]!.AsArray().Single(c => c!["key"]!.ToString() == "m0")!["agg"]!.ToString());
        Same(amountOnly, run["extra"]!["visual"]);
        // added back, the number has no goal until one is set; a visual sent with a spec is that spec's, as it is
        Same(amountOnly, await Saved(Spec(amount, count)));
        Assert.Equal(HttpStatusCode.OK, (await analyst.PutAsJsonAsync($"/api/reports/{id}",
            new { title = "وام‌ها و هدف‌هایشان", spec = Spec(count, amount), visual = new { type = "kpi", goals = new { m0 = new { target = 90 } } } })).StatusCode);
        Same("""{"type":"kpi","goals":{"m0":{"target":90}}}""", (await analyst.GetJson($"/api/reports/{id}"))["visual"]);
    }

    [DbFact]
    public async Task DashboardsRunWidgetsWithGlobalFilters()
    {
        var analyst = await fx.Client("rpt_analyst");
        var r1 = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "روند ثبت وام",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "createdAt", bucket = "jalali_month" } }, measures = new[] { new { agg = "count" } } },
        }))["id"]!.ToString();
        var r2 = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "پرونده‌ها",
            spec = new { dataset = "instances", measures = new[] { new { agg = "count" } } },
        }))["id"]!.ToString();
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد وام", kind = "infographic",
            layout = new object[] { new { type = "report", reportId = r1, span = 16 }, new { type = "kpi", reportId = r2, span = 8 }, new { type = "text", text = "یادداشت", span = 24 } },
            filters = new object[] { new { type = "time", value = new { preset = "last_n", last = 3, unit = "month" } }, new { field = "@unit", op = "eq", label = "واحد" } },
            settings = new { theme = "teal" },
        }))["id"]!.ToString();
        var dash = await analyst.GetJson($"/api/dashboards/{d}");
        Assert.Equal("infographic", dash["kind"]!.ToString());
        Assert.Equal(3, dash["layout"]!.AsArray().Count);

        var run = await analyst.PostJson($"/api/dashboards/{d}/run", new { });
        var widgets = run["widgets"]!.AsArray();
        var trend = widgets[0]!;
        Assert.True(trend["ok"]!.GetValue<bool>());
        Assert.Equal(3, trend["output"]!["result"]!["rows"]!.AsArray().Count); // three months
        // a unit filter chosen by the viewer narrows the widgets that have a unit field
        var narrowed = await analyst.PostJson($"/api/dashboards/{d}/run", new { filters = new[] { new { field = "@unit", op = "eq", value = S.UnitIsfahan.ToString() } } });
        var p = Periods.Resolve(new TimeRangeSpec { Preset = "last_n", Last = 3, Unit = "month" }, DateTime.UtcNow)!;
        var isfahan = S.Records.Count(x => x.Branch != "tehran" && !x.Shared && x.CreatedAt >= p.From && x.CreatedAt < p.To);
        Assert.Equal(isfahan, (int)N(narrowed["widgets"]![0]!["output"]!["result"]!["totals"]!["m0"]));

        var export = await analyst.GetAsync($"/api/dashboards/{d}/export");
        using var wb = new XLWorkbook(await export.Content.ReadAsStreamAsync());
        Assert.Equal(2, wb.Worksheets.Count);

        // the Tehran reader cannot see process cases: that widget is empty for them, the dashboard still works
        var reader = await fx.Client("rpt_tehran");
        var forReader = await reader.PostJson($"/api/dashboards/{d}/run", new { });
        Assert.True(forReader["widgets"]![1]!["ok"]!.GetValue<bool>());
        Assert.Equal(0, N(forReader["widgets"]![1]!["output"]!["result"]!["rows"]![0]!["m0"]));
    }

    [DbFact]
    public async Task AllTimeOnADashboardLeavesEachReportItsOwnRange()
    {
        var analyst = await fx.Client("rpt_analyst");
        var own = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌های ۶۰ روز اخیر",
            spec = new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } }, timeRange = new { preset = "last_n", last = 60, unit = "day" } },
        }))["id"]!.ToString();
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد امسال",
            layout = new object[] { new { type = "kpi", reportId = own, span = 8 } },
            filters = new object[] { new { type = "time", value = new { preset = "this_year" } }, new { field = "@unit", op = "eq", label = "واحد" } },
        }))["id"]!.ToString();
        int In(TimeRangeSpec tr)
        {
            var p = Periods.Resolve(tr, DateTime.UtcNow)!;
            return S.Records.Count(x => !x.Shared && x.CreatedAt >= p.From && x.CreatedAt < p.To);
        }
        static int Count(JsonNode run) => (int)N(run["widgets"]![0]!["output"]!["result"]!["totals"]!["m0"]);
        var thisYear = In(new TimeRangeSpec { Preset = "this_year" });
        var sixtyDays = In(new TimeRangeSpec { Preset = "last_n", Last = 60, Unit = "day" });
        Assert.NotEqual(thisYear, sixtyDays);

        // nothing chosen: the stored «امسال»
        var stored = await analyst.PostJson($"/api/dashboards/{d}/run", new { });
        Assert.Equal(thisYear, Count(stored));
        Assert.Equal("this_year", stored["timeRange"]!["preset"]!.ToString());
        // «همهٔ زمان‌ها»: no dashboard range, the report's own 60 days
        var all = await analyst.PostJson($"/api/dashboards/{d}/run", new { timeRange = new { preset = "all" } });
        Assert.Equal(sixtyDays, Count(all));
        Assert.Null(all["timeRange"]);
        Assert.Contains("۶۰ روز", all["widgets"]![0]!["output"]!["result"]!["period"]!["label"]!.ToString());
        // another choice replaces the stored one
        var lastMonth = await analyst.PostJson($"/api/dashboards/{d}/run", new { timeRange = new { preset = "last_month" } });
        Assert.Equal(In(new TimeRangeSpec { Preset = "last_month" }), Count(lastMonth));
    }

    [DbFact]
    public async Task DashboardExcelHasThePeriodAndUnitTheViewerSees()
    {
        var analyst = await fx.Client("rpt_analyst");
        var byBranch = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها به تفکیک شعبه",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
        }))["id"]!.ToString();
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد شعبه‌ها",
            layout = new object[] { new { type = "report", reportId = byBranch, span = 12 } },
            filters = new object[] { new { type = "time", value = new { preset = "last_n", last = 30, unit = "day" } }, new { field = "@unit", op = "eq", label = "واحد" } },
        }))["id"]!.ToString();
        static decimal Total(XLWorkbook wb) =>
            decimal.Parse(wb.Worksheets.First().RowsUsed().Single(r => r.Cell(1).GetString() == "جمع کل").Cell(2).GetString(), System.Globalization.CultureInfo.InvariantCulture);
        async Task<decimal> Exported(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(ExcelExport.ContentType, response.Content.Headers.ContentType!.MediaType);
            using var wb = new XLWorkbook(await response.Content.ReadAsStreamAsync());
            return Total(wb);
        }
        // the stored 30 days hold about 15 of the seed's records (one every 47 hours), Isfahan alone 90 of them
        var thirtyDays = Periods.Resolve(new TimeRangeSpec { Preset = "last_n", Last = 30, Unit = "day" }, DateTime.UtcNow)!;
        var stored = S.Records.Count(x => !x.Shared && x.CreatedAt >= thirtyDays.From && x.CreatedAt < thirtyDays.To);
        var isfahanAllTime = S.Records.Count(x => !x.Shared && x.Branch != "tehran");
        Assert.InRange(stored, 1, isfahanAllTime / 2);

        // the viewer picks «همهٔ زمان‌ها» and the Isfahan unit: the dashboard shows that, and its Excel file holds the same
        var chosen = new { timeRange = new { preset = "all" }, filters = new[] { new { field = "@unit", op = "eq", value = S.UnitIsfahan.ToString() } } };
        var run = await analyst.PostJson($"/api/dashboards/{d}/run", chosen);
        Assert.Equal(isfahanAllTime, N(run["widgets"]![0]!["output"]!["result"]!["totals"]!["m0"]));
        Assert.Equal(isfahanAllTime, await Exported(await analyst.PostAsJsonAsync($"/api/dashboards/{d}/export", chosen)));
        // nothing chosen: the stored period, as the dashboard opens
        Assert.Equal(stored, await Exported(await analyst.PostAsJsonAsync($"/api/dashboards/{d}/export", new { })));
        Assert.Equal(stored, await Exported(await analyst.GetAsync($"/api/dashboards/{d}/export")));
        // every file is an audited export, with the period it was made for
        var audited = (await fx.App.Database.Db.Query<string>(
            "select details::text from core.audit_log where action = 'dashboard.exported' and object_id = @d order by id", new { d })).ToList();
        Assert.Equal(3, audited.Count);
        Assert.DoesNotContain("last_n", audited[0]);
        Assert.Contains("last_n", audited[1]);
    }

    private async Task<JsonNode> RunSchedule(string sid)
    {
        using var scope = fx.App.Services.CreateScope();
        var job = scope.ServiceProvider.GetRequiredService<ScheduleRunJob>();
        var outcome = await job.Handle(new JobContext
        {
            Id = Guid.NewGuid(), Kind = ScheduleRunJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject { ["scheduleId"] = sid },
            Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
        }, CancellationToken.None);
        return outcome.Result!;
    }

    [DbFact]
    public async Task DeliveredWorkbooksDescribeTheirReportsLikeTheExport()
    {
        var analyst = await fx.Client("rpt_analyst");
        var id = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "مجموع وام مسکن به تفکیک شعبه",
            spec = new
            {
                dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "sum", field = "amount" } },
                filters = new { all = new[] { new { field = "loanType", op = "eq", value = "home" } } }, timeRange = new { preset = "this_year" },
            },
        }))["id"]!.ToString();
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد وام مسکن",
            layout = new object[] { new { type = "report", reportId = id, span = 12 } },
            filters = new object[] { new { type = "time", value = new { preset = "last_n", last = 90, unit = "day" } } },
        }))["id"]!.ToString();
        object Daily(string? title = null) => new { schedule = new { every = "day", at = "07:00" }, recipients = new object[] { new { type = "user", id = S.Analyst } }, title };
        var reportSchedule = (await analyst.PostJson($"/api/reports/{id}/schedules", Daily()))["id"]!.ToString();
        var dashboardSchedule = (await analyst.PostJson($"/api/dashboards/{d}/schedules", Daily()))["id"]!.ToString();
        Assert.Equal(1, (await RunSchedule(reportSchedule))["sent"]!.GetValue<int>());
        Assert.Equal(1, (await RunSchedule(dashboardSchedule))["sent"]!.GetValue<int>());

        // the second line of a sheet: dataset, description, then «تهیه‌شده در …» (its minute may differ)
        static string Described(XLWorkbook wb) => wb.Worksheets.First().Cell(2, 1).GetString().Split(" · تهیه‌شده")[0];
        async Task<string> Delivered(string key, string owner)
        {
            var note = (await analyst.GetJson("/api/notifications"))["items"]!.AsArray()
                .First(n => n!["kind"]!.ToString() == "report.scheduled" && n["data"]![key]?.ToString() == owner)!;
            var file = await analyst.GetAsync($"/api/files/{note["data"]!["blobId"]}?download=true");
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            using var wb = new XLWorkbook(await file.Content.ReadAsStreamAsync());
            return Described(wb);
        }
        async Task<string> Exported(string path)
        {
            using var wb = new XLWorkbook(await (await analyst.GetAsync(path)).Content.ReadAsStreamAsync());
            return Described(wb);
        }

        var report = await Delivered("reportId", id);
        Assert.Contains("نوع وام: مسکن", report);
        Assert.Contains("امسال", report);
        Assert.Equal(await Exported($"/api/reports/{id}/export"), report);
        var dashboard = await Delivered("dashboardId", d);
        Assert.Contains("نوع وام: مسکن", dashboard);
        Assert.Contains("۹۰ روز", dashboard); // the dashboard's range, as it applied it
        Assert.Equal(await Exported($"/api/dashboards/{d}/export"), dashboard);
    }

    [DbFact]
    public async Task ScheduledReportsArriveAsNotificationsWithTheirFile()
    {
        var analyst = await fx.Client("rpt_analyst");
        var id = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "گزارش روزانهٔ وام",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } } },
        }))["id"]!.ToString();
        var sid = (await analyst.PostJson($"/api/reports/{id}/schedules", new
        {
            schedule = new { every = "week", at = "08:00", weekday = 0 },
            recipients = new object[] { new { type = "user", id = S.TehranReader }, new { type = "user", id = S.Nobody } },
        }))["id"]!.ToString();
        var list = await analyst.GetJson($"/api/reports/{id}/schedules");
        Assert.Equal("هر هفته شنبه ساعت ۰۸:۰۰", list[0]!["when"]!.ToString());
        Assert.True(await fx.App.Database.Db.Scalar<bool>("select exists(select 1 from core.jobs where kind = 'reports.schedule.run' and payload->>'scheduleId' = @sid and status = 'queued')", new { sid }));

        using (var scope = fx.App.Services.CreateScope())
        {
            var job = scope.ServiceProvider.GetRequiredService<ScheduleRunJob>();
            var outcome = await job.Handle(new JobContext
            {
                Id = Guid.NewGuid(), Kind = ScheduleRunJob.KindName, Lane = Lanes.Reports, Payload = new JsonObject { ["scheduleId"] = sid },
                Attempt = 1, MaxAttempts = 3, Services = scope.ServiceProvider,
            }, CancellationToken.None);
            Assert.Equal(1, outcome.Result!["sent"]!.GetValue<int>());
            Assert.Equal(1, outcome.Result!["skipped"]!.GetValue<int>());
        }
        var reader = await fx.Client("rpt_tehran");
        var notes = await reader.GetJson("/api/notifications");
        var note = notes["items"]!.AsArray().First(n => n!["kind"]!.ToString() == "report.scheduled")!;
        var blobId = note["data"]!["blobId"]!.ToString();
        var file = await reader.GetAsync($"/api/files/{blobId}?download=true");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        using (var wb = new XLWorkbook(await file.Content.ReadAsStreamAsync()))
            Assert.Contains(wb.Worksheets.First().RowsUsed(), r => r.Cell(1).GetString() == "جمع کل" && r.Cell(2).GetString() == (S.Records.Count(x => x.Branch == "tehran" && !x.Shared)).ToString());
        var nobody = await fx.Client("rpt_nobody");
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.GetAsync($"/api/files/{blobId}")).StatusCode);
        Assert.DoesNotContain((await nobody.GetJson("/api/notifications"))["items"]!.AsArray(), n => n!["kind"]!.ToString() == "report.scheduled");
        var row = await fx.App.Database.Db.Row("select last_status, next_run_at from rpt.schedules where id = @sid::uuid", new { sid });
        Assert.Equal("ok", row!["lastStatus"]!.ToString());
    }

    private static IEnumerable<string> Numbers(JsonNode? result) => result!["rows"]!.AsArray().Select(r => r!["d0"]!.ToString());

    [DbFact]
    public async Task ASavedListIsReadAPageAtATimeAndExportedAndDeliveredWhole()
    {
        var analyst = await fx.Client("rpt_analyst");
        var spec = new
        {
            dataset = ReportSeed.Dataset, sort = new[] { new { by = "number", dir = "asc" } },
            dimensions = new[] { new { field = "number" }, new { field = "branch" }, new { field = "amount" }, new { field = "requestDate" } },
        };
        var id = (await analyst.PostJson("/api/reports", new { workspaceId = S.Workspace, title = "فهرست وام‌ها", spec, visual = new { type = "table" } }))["id"]!.ToString();
        var numbered = S.Records.Select((r, i) => (Record: r, Number: $"L-{i:D4}")).ToList();
        var analysts = numbered.Where(x => !x.Record.Shared).Select(x => x.Number).ToList();
        var tehran = numbered.Where(x => !x.Record.Shared && x.Record.Branch == "tehran").Select(x => x.Number).ToList();

        // on screen: a page (the first fifty rows unless it asks otherwise) and how many rows the list has
        var first = (await analyst.PostJson($"/api/reports/{id}/run", new { }))["result"]!;
        Assert.Equal((179L, 0, ListPage.DefaultSize), (first["total"]!.GetValue<long>(), first["offset"]!.GetValue<int>(), first["pageSize"]!.GetValue<int>()));
        Assert.Equal(analysts.Take(50), Numbers(first));
        Assert.Equal(analysts.Skip(150), Numbers((await analyst.PostJson($"/api/reports/{id}/run", new { offset = 150, pageSize = 50 }))["result"]));
        // a dashboard's run-time filter narrows it; the reader of the Tehran rows lists only theirs
        var filtered = (await analyst.PostJson($"/api/reports/{id}/run", new { filters = new[] { new { field = "branch", op = "eq", value = "tehran" } }, pageSize = 10 }))["result"]!;
        Assert.Equal(tehran.Count, filtered["total"]!.GetValue<long>());
        Assert.Equal(tehran.Take(10), Numbers(filtered));
        var reader = await fx.Client("rpt_tehran");
        var theirs = (await reader.PostJson($"/api/reports/{id}/run", new { offset = 80, pageSize = 50 }))["result"]!;
        Assert.Equal(tehran.Count, theirs["total"]!.GetValue<long>());
        Assert.Equal(tehran.Skip(80), Numbers(theirs));

        // its Excel file has every row: amounts as numbers, dates as Jalali text
        using (var wb = new XLWorkbook(await (await analyst.GetAsync($"/api/reports/{id}/export")).Content.ReadAsStreamAsync()))
        {
            var rows = wb.Worksheets.First().RowsUsed().Where(r => r.Cell(1).GetString().StartsWith("L-", StringComparison.Ordinal)).ToList();
            Assert.Equal(analysts, rows.Select(r => r.Cell(1).GetString()));
            Assert.Equal((XLDataType.Number, (double)S.Records[0].Amount), (rows[0].Cell(3).DataType, rows[0].Cell(3).GetDouble()));
            Assert.Equal(XLDataType.Text, rows[0].Cell(4).DataType);
            Assert.Matches("^[۰-۹]{4}/[۰-۹]{2}/[۰-۹]{2}$", rows[0].Cell(4).GetString());
        }
        // a delivery too, each recipient's own rows
        var sid = (await analyst.PostJson($"/api/reports/{id}/schedules", new
        {
            schedule = new { every = "day", at = "07:00" }, recipients = new object[] { new { type = "user", id = S.TehranReader } },
        }))["id"]!.ToString();
        Assert.Equal(1, (await RunSchedule(sid))["sent"]!.GetValue<int>());
        var note = (await reader.GetJson("/api/notifications"))["items"]!.AsArray()
            .First(n => n!["kind"]!.ToString() == "report.scheduled" && n["data"]!["reportId"]?.ToString() == id)!;
        using (var wb = new XLWorkbook(await (await reader.GetAsync($"/api/files/{note["data"]!["blobId"]}?download=true")).Content.ReadAsStreamAsync()))
            Assert.Equal(tehran, wb.Worksheets.First().RowsUsed().Select(r => r.Cell(1).GetString()).Where(n => n.StartsWith("L-", StringComparison.Ordinal)));

        // a dashboard's widget shows its first rows and how many there are
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "فهرست وام‌ها", layout = new object[] { new { type = "report", reportId = id, span = 12 } },
        }))["id"]!.ToString();
        var widget = (await analyst.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]![0]!["output"]!["result"]!;
        Assert.Equal(179, widget["total"]!.GetValue<long>());
        Assert.Equal(analysts.Take(ReportsModule.WidgetRows), Numbers(widget));
    }

    [DbFact]
    public async Task TheModelsListIsTheRowsWithItsColumns()
    {
        var c = await fx.Client("rpt_analyst");
        ChatRequest? seen = null;
        fx.App.Ai.Responder = req =>
        {
            seen = req;
            return req.JsonSchema is null ? "" : """
                {"dataset":"form:loan","list":true,"columns":["number","branch","amount","nationalCode"],"measures":[],"dimensions":[],
                 "filters":[{"field":"loanType","op":"eq","value":"مسکن"}],"timePreset":"none","sort":"desc","sortField":"amount","limit":0,"chart":"auto","compare":"none"}
                """;
        };
        try
        {
            var a = await c.PostJson("/api/reports/nl", new { question = "ریز وام‌های مسکن به ترتیب مبلغ" });
            Assert.Equal("ai", a["source"]!.ToString());
            Assert.Contains("list", seen!.JsonSchema!["properties"]!.AsObject().Select(p => p.Key));
            // no measure; the columns it named that the person may use (the confidential national code is no column of it)
            Assert.Empty(a["spec"]!["measures"]!.AsArray());
            Assert.Equal(["number", "branch", "amount"], a["spec"]!["dimensions"]!.AsArray().Select(x => x!["field"]!.ToString()));
            Assert.Equal(("amount", "desc"), (a["spec"]!["sort"]![0]!["by"]!.ToString(), a["spec"]!["sort"]![0]!["dir"]!.ToString()));
            var homes = S.Records.Where(x => !x.Shared && x.LoanType == "home").ToList();
            Assert.Equal((long)homes.Count, a["result"]!["total"]!.GetValue<long>());
            Assert.Equal(ListPage.DefaultSize, a["result"]!["rows"]!.AsArray().Count);
            Assert.Equal(homes.Max(x => x.Amount), N(a["result"]!["rows"]![0]!["d2"]));
            // the narrative counts the rows of every page, not those of the first
            Assert.StartsWith(Raval.Core.Persian.PersianText.ToPersianDigits(homes.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)) + " ردیف",
                a["narrative"]!["text"]!.ToString());
        }
        finally { fx.App.Ai.Responder = null; }
    }
}
