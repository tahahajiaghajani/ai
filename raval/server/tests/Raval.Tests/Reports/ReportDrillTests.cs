using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Reports;

/// <summary>
/// Drilling into a report («جزئیات»; Reports/Drill.cs, web drill.ts): a clicked group's details are the viewer's own report with the
/// group's values as conditions — the viewer's scope, row filters and masks as on any report of theirs —; the group's rows are
/// handed to the records or cases list in that list's own RQL, which shows them under its own row security; an org unit opens the
/// units under it (subtree totals) and keeps to its tree; analytics figures name the cases behind them.
/// </summary>
public class ReportDrillTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private static decimal N(JsonNode? n) => ReportEngine.Num(n) ?? 0;

    private void Fresh()
    {
        fx.App.Services.GetRequiredService<AccessService>().InvalidateSecurables();
        fx.App.Services.GetRequiredService<ReportCache>().Clear();
        fx.App.Services.GetRequiredService<Catalog>().Invalidate();
    }

    /// <summary>Last month in Tehran's Jalali calendar: a whole month of the seed's records behind it.</summary>
    private static object LastMonth()
    {
        var (y, m, _) = Jalali.Parts(DateTime.UtcNow);
        if (--m == 0) (y, m) = (y - 1, 12);
        return new { jalaliYear = y, jalaliMonth = m };
    }

    private static object Spec(string dataset, object? filters, object? timeRange, params object[] dimensions) =>
        new { dataset, dimensions, measures = new[] { new { agg = "count" } }, filters, timeRange };

    private static decimal Total(JsonNode output) => output["result"]!["rows"]!.AsArray().Sum(r => N(r!["m0"]));

    [DbFact]
    public async Task ADrillIntoAGroupIsTheViewersOwnRowsOfItAndTheRecordsListShowsTheSame()
    {
        Fresh();
        var reader = await fx.Client("rpt_tehran");
        var analyst = await fx.Client("rpt_analyst");
        var month = LastMonth();
        var tehran = new { field = "branch", op = "eq", value = "tehran" };
        var isfahan = new { field = "branch", op = "eq", value = "isfahan" };
        // the details of a branch's month by loan type: the reader (Tehran's rows only, by a row filter) and the analyst alike
        var readersTehran = await reader.PostJson("/api/reports/query", new { spec = Spec(ReportSeed.Dataset, tehran, month, new { field = "loanType" }) });
        var analystsTehran = await analyst.PostJson("/api/reports/query", new { spec = Spec(ReportSeed.Dataset, tehran, month, new { field = "loanType" }) });
        Assert.True(Total(readersTehran) > 0);
        Assert.Equal(Total(analystsTehran), Total(readersTehran));
        // a group the reader may not see (a drill sent by hand, or a link of someone else's) has nothing of theirs
        var readersIsfahan = await reader.PostJson("/api/reports/query", new { spec = Spec(ReportSeed.Dataset, isfahan, month, new { field = "loanType" }) });
        var analystsIsfahan = await analyst.PostJson("/api/reports/query", new { spec = Spec(ReportSeed.Dataset, isfahan, month, new { field = "loanType" }) });
        Assert.Equal(0, Total(readersIsfahan));
        Assert.True(Total(analystsIsfahan) > 0);

        // its rows: the form's records list with the same rows in RQL, under the forms module's own rule
        async Task<(string Path, string Rql)> Through(HttpClient c, object filters)
        {
            var t = await c.PostJson("/api/reports/drill-through", new { spec = Spec(ReportSeed.Dataset, filters, month, new { field = "branch" }) });
            Assert.Equal("records", t["target"]!.ToString());
            return (t["path"]!.ToString(), t["rql"]!.ToString());
        }
        async Task<long> Listed(HttpClient c, string rql) =>
            (await c.PostJson($"/api/forms/{S.Form}/records/query", new { rql, status = "submitted", pageSize = 100 }))["total"]!.GetValue<long>();

        var (path, readersRql) = await Through(reader, tehran);
        Assert.Equal($"/forms/{S.Form}/records", path);
        Assert.Contains("branch", readersRql);
        Assert.Contains("$createdAt", readersRql);
        Assert.Equal((long)Total(readersTehran), await Listed(reader, readersRql));
        var (_, analystsRql) = await Through(analyst, isfahan);
        Assert.Equal((long)Total(analystsIsfahan), await Listed(analyst, analystsRql));
        // the analyst's RQL in the reader's hands: the records list's own row security
        Assert.Equal(0, await Listed(reader, analystsRql));
    }

    [DbFact]
    public async Task TheRowsOfAGroupAreTheRowsItsMeasuresCount()
    {
        // «تعداد وام‌های تأییدشده به تفکیک شعبه»: Tehran's bar counts its approved loans only (the measure's own condition), and its
        // rows in the records list are those — not every loan of Tehran
        Fresh();
        var analyst = await fx.Client("rpt_analyst");
        var tehran = new { field = "branch", op = "eq", value = "tehran" };
        JsonNode Decided(string value) => new JsonObject { ["field"] = "decision", ["op"] = "eq", ["value"] = value };
        object Spec(params object[] measures) => new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures, filters = tehran };
        async Task<(List<decimal> Figures, long Listed)> Rows(object spec)
        {
            var figures = (await analyst.PostJson("/api/reports/query", new { spec }))["result"]!["rows"]!.AsArray().Single()!.AsObject()
                .Where(x => x.Key.StartsWith('m')).OrderBy(x => x.Key).Select(x => N(x.Value)).ToList();
            var t = await analyst.PostJson("/api/reports/drill-through", new { spec });
            Assert.Equal("records", t["target"]!.ToString());
            var listed = await analyst.PostJson($"/api/forms/{S.Form}/records/query", new { rql = t["rql"]!.ToString(), status = "submitted", pageSize = 1 });
            return (figures, listed["total"]!.GetValue<long>());
        }
        var all = (long)S.Records.Count(r => !r.Shared && r.Branch == "tehran");
        var approved = await Rows(Spec(new { agg = "count", filter = Decided("approved") }));
        Assert.True(approved.Figures[0] > 0 && approved.Figures[0] < all);
        Assert.Equal((long)approved.Figures[0], approved.Listed);
        // every measure of the same rows: those rows
        Assert.Equal((long)approved.Figures[0], (await Rows(Spec(new { agg = "count", filter = Decided("approved") }, new { agg = "sum", field = "amount", filter = Decided("approved") }))).Listed);
        // measures of different rows: the rows either counts (no pending loan)
        var either = await Rows(Spec(new { agg = "count", filter = Decided("approved") }, new { agg = "count", filter = Decided("rejected") }));
        Assert.Equal((long)(either.Figures[0] + either.Figures[1]), either.Listed);
        Assert.True(either.Listed < all);
        // a measure of every row beside it (a rate's denominator): every row of the group
        var rate = await Rows(Spec(new { agg = "count", filter = Decided("approved") }, new { agg = "count" }, new { agg = "formula", formula = "m0 / m1", format = "percent" }));
        Assert.Equal((all, all), ((long)rate.Figures[1], rate.Listed));
    }

    [DbFact]
    public async Task ADrillIntoCasesHandsTheCasesListTheSameRowsUnderItsOwnVisibility()
    {
        Fresh();
        var monitor = await fx.Client("rpt_monitor");
        var reader = await fx.Client("rpt_tehran");
        var spec = Spec("instances", new { all = new object[] { new { field = "process", op = "eq", value = S.Process }, new { field = "status", op = "eq", value = "completed" } } },
            new { preset = "last_12_months" }, new { field = "status" });
        var counted = Total(await monitor.PostJson("/api/reports/query", new { spec }));
        Assert.Equal(S.Instances.Count(i => i.Status == "completed"), counted);

        var t = await monitor.PostJson("/api/reports/drill-through", new { spec });
        Assert.Equal(("cases", "/cases"), (t["target"]!.ToString(), t["path"]!.ToString()));
        var rql = t["rql"]!.ToString();
        var listed = await monitor.GetJson($"/api/instances?rql={Uri.EscapeDataString(rql)}&pageSize=100");
        Assert.Equal((long)counted, listed["total"]!.GetValue<long>());
        Assert.All(listed["items"]!.AsArray(), i => Assert.Equal("completed", i!["status"]!.ToString()));
        // the cases list's own visibility: the reader neither monitors the process nor took part in its cases
        Assert.Equal(0, (await reader.GetJson($"/api/instances?rql={Uri.EscapeDataString(rql)}&pageSize=100"))["total"]!.GetValue<long>());
        // what the RQL may say is what the cases report may: a field it does not have is refused, not ignored
        var bad = await monitor.GetAsync($"/api/instances?rql={Uri.EscapeDataString("nope = 1")}");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [DbFact]
    public async Task AnOrgUnitOpensTheUnitsUnderItAndKeepsToItsTree()
    {
        Fresh();
        var analyst = await fx.Client("rpt_analyst");
        var root = Raval.Core.Seed.Seeder.RootOrgUnit;
        var visible = S.Records.Where(r => !r.Shared).ToList();
        // the units directly under the root, each with its tree's rows
        var top = await analyst.PostJson("/api/reports/query", new { spec = Spec(ReportSeed.Dataset, null, null, new { field = "orgUnit", under = root }) });
        var byUnit = top["result"]!["rows"]!.AsArray().ToDictionary(r => r!["d0"]!.ToString(), r => N(r!["m0"]));
        Assert.Equal(new Dictionary<string, decimal>
        {
            [S.UnitTehran.ToString()] = visible.Count(r => r.Branch == "tehran"),
            [S.UnitIsfahan.ToString()] = visible.Count(r => r.Branch != "tehran"),
        }, byUnit);
        // opened at a unit: only its tree (a unit without units under it is itself)
        var tehran = await analyst.PostJson("/api/reports/query", new { spec = Spec(ReportSeed.Dataset, null, null, new { field = "orgUnit", under = S.UnitTehran }) });
        Assert.Equal([S.UnitTehran.ToString()], tehran["result"]!["rows"]!.AsArray().Select(r => r!["d0"]!.ToString()));
        Assert.Equal(visible.Count(r => r.Branch == "tehran"), Total(tehran));
        // a list keeps to the tree, each row with its own unit
        var list = await analyst.PostJson("/api/reports/query", new
        {
            spec = new { dataset = ReportSeed.Dataset, dimensions = new object[] { new { field = "orgUnit", under = S.UnitTehran }, new { field = "branch" } }, measures = Array.Empty<object>() },
            pageSize = 500,
        });
        Assert.Equal(visible.Count(r => r.Branch == "tehran"), list["result"]!["total"]!.GetValue<long>());
        Assert.All(list["result"]!["rows"]!.AsArray(), r => Assert.Equal("tehran", r!["d1"]!.ToString()));
        // its rows are no condition a module's list reads: the report lists them itself
        var through = await analyst.PostJson("/api/reports/drill-through", new { spec = Spec(ReportSeed.Dataset, null, null, new { field = "orgUnit", under = S.UnitTehran }) });
        Assert.Equal("list", through["target"]!.ToString());

        async Task<string> Refused(object spec)
        {
            var r = await analyst.PostAsJsonAsync("/api/reports/query", new { spec });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            return await r.Content.ReadAsStringAsync();
        }
        Assert.Contains("زیرواحدها فقط برای گروه‌بندی بر اساس واحد سازمانی است", await Refused(Spec(ReportSeed.Dataset, null, null, new { field = "branch", under = root })));
        Assert.Contains("واحد سازمانی برای گشودن زیرواحدها درست نیست", await Refused(Spec(ReportSeed.Dataset, null, null, new { field = "orgUnit", under = "x" })));
    }

    /// <summary>A published form of the seed workspace (its own ACL: <paramref name="reader"/> reads it) with a unit field, and records
    /// at units (number, unit, its name).</summary>
    private async Task<Guid> UnitForm(string key, Guid reader, params (string Number, Guid Unit, string Name)[] records)
    {
        var db = fx.App.Database.Db;
        var form = Guid.CreateVersion7();
        var schema = JsonNode.Parse("""
            {"components":[{"type":"text","key":"name","label":"نام"},{"type":"orgUnit","key":"servUnit","label":"واحد خدمت"}]}
            """)!.AsObject();
        await db.Tx(async (c, tx) =>
        {
            var sec = await fx.App.Services.GetRequiredService<Securables>().Create(tx, "form", S.WorkspaceSec, key, S.Admin, S.Workspace);
            await c.ExecuteAsync(tx.Cmd("""
                update iam.securables set inherits = false, acl_id = id where id = @sec;
                insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @sec, 'user', @reader, @level);
                insert into forms.forms (id, workspace_id, securable_id, key, title, kind, status, current_version, draft_schema, settings)
                values (@form, @ws, @sec, @key, @key, 'form', 'published', 1, @schema, '{}'::jsonb);
                insert into forms.form_versions (form_id, version, schema) values (@form, 1, @schema);
                """, new { sec, reader, level = BuiltinLevels.ReadLevel.Id, form, ws = S.Workspace, key, schema = new Jsonb(schema) }));
            foreach (var (number, unit, name) in records)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into forms.records (id, form_id, form_version, number, data, status, owner_id, org_unit_id, created_by, created_at, updated_at)
                    values (gen_random_uuid(), @form, 1, @number, @data, 'submitted', @owner, @unit, @owner, now() - interval '3 days', now() - interval '3 days')
                    """, new
                {
                    form, number, owner = S.Manager, unit = S.UnitTehran,
                    data = new Jsonb(new JsonObject { ["name"] = number, ["servUnit"] = new JsonObject { ["id"] = unit.ToString(), ["name"] = name } }),
                }));
        });
        Fresh();
        return form;
    }

    [DbFact]
    public async Task TheOwnRowsOfAnOpenedUnitAreTheRowsAtTheUnitItself()
    {
        // a region with a branch under it, and records at both: opened at the region, the report has the branch's group (its tree) and
        // the region's own rows (at it, not under it). drill.ts says the own rows as a value equal to the region — no tree —, which the
        // records list reads: it shows as many rows as the group counts, not the region's whole tree
        var db = fx.App.Database.Db;
        var root = Raval.Core.Seed.Seeder.RootOrgUnit;
        Guid region = Guid.CreateVersion7(), branch = Guid.CreateVersion7();
        await db.Exec("""
            insert into iam.org_units (id, parent_id, name, code, kind, path) values
              (@region, @root, 'سرپرستی شمال', 'R-NORTH', 'region', array[@root, @region]::uuid[]),
              (@branch, @region, 'شعبه رشت', 'B-RASHT', 'branch', array[@root, @region, @branch]::uuid[])
            """, new { region, branch, root });
        var form = await UnitForm("rpt-own-rows", S.Analyst,
            ("OR-1", region, "سرپرستی شمال"), ("OR-2", region, "سرپرستی شمال"), ("OR-3", branch, "شعبه رشت"), ("OR-4", branch, "شعبه رشت"), ("OR-5", branch, "شعبه رشت"));
        var dataset = FormDatasets.KeyOf("rpt-own-rows");
        var analyst = await fx.Client("rpt_analyst");
        var opened = await analyst.PostJson("/api/reports/query", new { spec = Spec(dataset, null, null, new { field = "servUnit", under = region }) });
        Assert.Equal(new Dictionary<string, decimal> { [region.ToString()] = 2, [branch.ToString()] = 3 },
            opened["result"]!["rows"]!.AsArray().ToDictionary(r => r!["d0"]!.ToString(), r => N(r!["m0"])));

        // the own rows' details and rows: equal to the region
        var atRegion = new { field = "servUnit", op = "eq", value = region.ToString() };
        Assert.Equal(2, Total(await analyst.PostJson("/api/reports/query", new { spec = Spec(dataset, atRegion, null, new { field = "name" }) })));
        var through = await analyst.PostJson("/api/reports/drill-through", new { spec = Spec(dataset, atRegion, null, new { field = "servUnit" }) });
        Assert.Equal(("records", $"/forms/{form}/records"), (through["target"]!.ToString(), through["path"]!.ToString()));
        var listed = await analyst.PostJson($"/api/forms/{form}/records/query", new { rql = through["rql"]!.ToString(), status = "submitted", pageSize = 100 });
        Assert.Equal(["OR-1", "OR-2"], listed["items"]!.AsArray().Select(i => i!["number"]!.ToString()).Order());

        // the branch's group is its tree: the report lists it
        var tree = await analyst.PostJson("/api/reports/drill-through", new { spec = Spec(dataset, null, null, new { field = "servUnit", under = branch }) });
        Assert.Equal("list", tree["target"]!.ToString());
        var list = await analyst.PostJson("/api/reports/query", new
        {
            spec = new { dataset, dimensions = new object[] { new { field = "number" }, new { field = "servUnit", under = branch } }, measures = Array.Empty<object>() },
        });
        Assert.Equal(["OR-3", "OR-4", "OR-5"], list["result"]!["rows"]!.AsArray().Select(r => r!["d0"]!.ToString()).Order());
    }

    [DbFact]
    public async Task ADrillPathIsOfFieldsTheViewerMayGroupBy()
    {
        Fresh();
        var analyst = await fx.Client("rpt_analyst");
        async Task<HttpStatusCode> Run(string[] drill) =>
            (await analyst.PostAsJsonAsync("/api/reports/query", new
            {
                spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } }, drill },
            })).StatusCode;
        Assert.Equal(HttpStatusCode.OK, await Run(["loanType", "decision", "createdAt"]));
        // a field the analyst sees masked, one the dataset does not have, a path too long
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Run(["nationalCode"]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Run(["nope"]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, await Run(Enumerable.Repeat("loanType", QueryCompiler.MaxDrill + 1).ToArray()));

        // a saved report keeps its path: its run hands it back to the screen
        var saved = await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها با مسیر جزئیات",
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "count" } }, drill = new[] { "loanType" } },
        });
        var run = await analyst.PostJson($"/api/reports/{saved["id"]}/run", new { });
        Assert.Equal(["loanType"], run["spec"]!["drill"]!.AsArray().Select(x => x!.ToString()));
    }

    [DbFact]
    public async Task AnalyticsFiguresNameTheCasesBehindThem()
    {
        var monitor = await fx.Client("rpt_monitor");
        var m = await monitor.GetJson($"/api/analytics/processes/{S.Process}/mining?preset=last_12_months");
        var numbers = (await fx.App.Database.Db.Query<(Guid Id, string Number)>("select id, number from bpm.instances where process_id = @p", new { p = S.Process }))
            .ToDictionary(x => x.Id.ToString(), x => x.Number);
        // a path's latest cases (at most ten), with their numbers
        var top = m["variants"]![0]!;
        var approved = S.Instances.Where(i => i.Variant == "approve").OrderByDescending(i => i.Started).ToList();
        var examples = top["examples"]!.AsArray();
        Assert.Equal(approved.Take(10).Select(i => i.Id.ToString()), examples.Select(e => e!["id"]!.ToString()));
        Assert.All(examples, e => Assert.Equal(numbers[e!["id"]!.ToString()], e["number"]!.ToString()));
        // a step's slowest cases: cases that went through it
        var slowest = m["bottlenecks"]![0]!["slowest"]!.AsArray();
        Assert.InRange(slowest.Count, 1, 10);
        var throughApprove = S.Instances.Where(i => i.Variant is "approve" or "rework").Select(i => i.Id.ToString()).ToHashSet();
        Assert.All(slowest, s => Assert.Contains(s!["id"]!.ToString(), throughApprove));

        // an open task at risk names its case
        var open = S.Instances.First(i => i.Variant == "open").Id;
        var task = Guid.CreateVersion7();
        await fx.App.Database.Db.Exec("""
            insert into bpm.tasks (id, instance_id, process_id, node_id, name, assignee_id, status, created_at, due_at)
            values (@task, @open, @p, 'review', 'بررسی کارشناس', @clerk, 'open', now() - interval '1 hour', now() + interval '3 days')
            """, new { task, open, p = S.Process, clerk = S.Clerk2 });
        var risks = await monitor.GetJson($"/api/analytics/sla-risk/open?processId={S.Process}");
        var risk = risks.AsArray().First(r => r!["taskId"]!.ToString() == task.ToString())!;
        Assert.Equal((open.ToString(), numbers[open.ToString()]), (risk["instanceId"]!.ToString(), risk["instanceNumber"]!.ToString()));
    }
}
