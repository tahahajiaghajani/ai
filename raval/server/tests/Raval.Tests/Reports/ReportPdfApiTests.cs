using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Core.Storage;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;
using PdfReader = UglyToad.PdfPig.PdfDocument;

namespace Raval.Tests.Reports;

/// <summary>
/// Reports and dashboards as PDF through the API: the rows each person may see (their row security and masks), the period
/// and unit they chose, the right of «خروجی و چاپ» as for Excel, an audited export each time, and scheduled deliveries as PDF.
/// </summary>
public class ReportPdfApiTests(ReportsFixture fx) : IClassFixture<ReportsFixture>
{
    private ReportSeed S => fx.Seed;
    private Db Db => fx.App.Database.Db;

    private static string Fa(int n) => PersianText.FormatNumber(n);

    /// <summary>Fresh decisions: access caches and the short result cache emptied after direct SQL changes.</summary>
    private void Fresh()
    {
        var access = fx.App.Services.GetRequiredService<AccessService>();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        fx.App.Services.GetRequiredService<ReportCache>().Clear();
        fx.App.Services.GetRequiredService<Catalog>().Invalidate();
    }

    /// <summary>Someone who views the loans and their reports but may not take their data away («مشاهده بدون دریافت»).</summary>
    private async Task<HttpClient> ViewOnly(string username)
    {
        var id = await fx.App.CreateUser(username, orgUnitId: S.UnitTehran);
        await Db.Exec("""
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values
              (gen_random_uuid(), @ws, 'user', @id, @vo), (gen_random_uuid(), @form, 'user', @id, @vo)
            """, new { ws = S.WorkspaceSec, form = S.FormSec, id, vo = BuiltinLevels.ViewOnly.Id });
        Fresh();
        return await fx.Client(username);
    }

    /// <summary>The file of a PDF response.</summary>
    private static async Task<byte[]> Pdf(HttpResponseMessage response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        Assert.Equal(ReportPdf.ContentType, response.Content.Headers.ContentType!.MediaType);
        var name = response.Content.Headers.ContentDisposition!.FileNameStar ?? response.Content.Headers.ContentDisposition.FileName!;
        Assert.EndsWith(".pdf", name.Trim('"'), StringComparison.Ordinal);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        PdfText.IsPdf(bytes);
        return bytes;
    }

    private async Task<string> SavedReport(HttpClient c, string title, object spec) =>
        (await c.PostJson("/api/reports", new { workspaceId = S.Workspace, title, spec }))["id"]!.ToString();

    private static object ByBranch(string agg = "count", string? chart = "bar") =>
        new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg } }, chart };

    [DbFact]
    public async Task SavedReportPdfHasEachReadersRowsAndTotalsAndIsAnAuditedExport()
    {
        var analyst = await fx.Client("rpt_analyst");
        var id = await SavedReport(analyst, "وام‌ها بر اساس شعبه", ByBranch());
        var visible = S.Records.Where(x => !x.Shared).ToList();
        var tehran = visible.Count(x => x.Branch == "tehran");

        var before = DateTime.UtcNow;
        var bytes = await Pdf(await analyst.GetAsync($"/api/reports/{id}/pdf"));
        var after = DateTime.UtcNow;
        using (var pdf = PdfReader.Open(bytes))
        {
            var page = pdf.GetPage(1);
            Assert.Contains("وام‌ها بر اساس شعبه", page.Text);
            Assert.Contains("جمع کل" + Fa(visible.Count), PdfText.Lines(page, "جمع کل"));
            Assert.Contains("تهران" + Fa(tehran), PdfText.Lines(page, "تهران"));
            Assert.Contains("اصفهان" + Fa(visible.Count(x => x.Branch == "isfahan")), PdfText.Lines(page, "اصفهان"));
            // made today (Jalali, Persian digits), for this person; drawn as its bar chart, a bar per branch
            Assert.True(page.Text.Contains(Jalali.Format(before, persianDigits: true)) || page.Text.Contains(Jalali.Format(after, persianDigits: true)), page.Text);
            Assert.Contains("تهیه‌شده برای تحلیلگر", page.Text);
            Assert.Contains("صفحهٔ ۱ از ۱", page.Text);
            Assert.Equal(3, PdfText.Filled(page, "#257de0").Count);
        }
        // another chart, as the screen may show it
        Assert.Contains("تهران: " + Fa(tehran), PdfText.All(await Pdf(await analyst.GetAsync($"/api/reports/{id}/pdf?chart=donut"))));

        // the Tehran reader: their own rows only
        var reader = await fx.Client("rpt_tehran");
        var theirs = await Pdf(await reader.GetAsync($"/api/reports/{id}/pdf"));
        var text = PdfText.All(theirs);
        Assert.DoesNotContain("اصفهان", text);
        using (var pdf = PdfReader.Open(theirs))
            Assert.Contains("جمع کل" + Fa(tehran), PdfText.Lines(pdf.GetPage(1), "جمع کل"));
        Assert.Contains("تهیه‌شده برای خواننده تهران", text);

        // the right of «خروجی و چاپ», as for Excel; nobody does not even see the report
        var vo = await ViewOnly("rpt_pdf_viewonly");
        var refused = await vo.GetAsync($"/api/reports/{id}/pdf");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("خروجی و چاپ", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await (await fx.Client("rpt_nobody")).GetAsync($"/api/reports/{id}/pdf")).StatusCode);

        // every file an audited export, in its format
        var audited = (await Db.Query<(Guid Actor, string Format)>(
            "select actor_id, details->>'format' from core.audit_log where action = 'report.exported' and object_type = 'report' and object_id = @id order by id",
            new { id })).ToList();
        Assert.Equal([(S.Analyst, "pdf"), (S.Analyst, "pdf"), (S.TehranReader, "pdf")], audited);
    }

    [DbFact]
    public async Task QuestionPdfIsWhatTheViewerSeesMaskedAndAudited()
    {
        var analyst = await fx.Client("rpt_analyst");
        var spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "branch" } }, measures = new[] { new { agg = "sum", field = "amount" } }, chart = "bar" };
        // no title: the question as the server understood it
        var text = PdfText.All(await Pdf(await analyst.PostAsJsonAsync("/api/reports/pdf", new { spec })));
        Assert.Contains("مجموع مبلغ وام", text);
        Assert.Contains(PersianText.FormatNumber(S.Records.Where(x => !x.Shared).Sum(x => x.Amount)) + " ریال", text);
        Assert.Contains("پرسش من", PdfText.All(await Pdf(await analyst.PostAsJsonAsync("/api/reports/pdf", new { spec, title = "پرسش من" }))));

        // a sensitive field reads masked, as on the screen
        var masked = PdfText.All(await Pdf(await analyst.PostAsJsonAsync("/api/reports/pdf", new
        {
            spec = new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "number" }, new { field = "nationalCode" } }, limit = 20 },
            title = "کدهای ملی",
        })));
        Assert.Contains("••••", masked);
        foreach (var code in S.Records.Select(x => x.NationalCode))
        {
            Assert.DoesNotContain(code, masked);
            Assert.DoesNotContain(PersianText.ToPersianDigits(code), masked);
        }

        // no file for someone who may not take the data away
        var vo = await ViewOnly("rpt_pdf_viewonly2");
        Assert.Equal(HttpStatusCode.Forbidden, (await vo.PostAsJsonAsync("/api/reports/pdf", new { spec })).StatusCode);
        Assert.Equal(422, (int)(await analyst.PostAsJsonAsync("/api/reports/pdf", new { spec = new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "sum", field = "branch" } } } })).StatusCode);

        var audited = (await Db.Query<string>("""
            select details->>'title' from core.audit_log
            where action = 'report.exported' and object_type = 'dataset' and object_id = @ds and actor_id = @a and details->>'format' = 'pdf' order by id
            """, new { ds = ReportSeed.Dataset, a = S.Analyst })).ToList();
        Assert.Equal(3, audited.Count);
        Assert.Equal(["پرسش من", "کدهای ملی"], audited[1..]);
    }

    [DbFact]
    public async Task DashboardPdfHasThePeriodAndUnitTheViewerChoseAndItsTextBlocks()
    {
        var analyst = await fx.Client("rpt_analyst");
        var byBranch = await SavedReport(analyst, "وام‌ها به تفکیک شعبه", ByBranch());
        var count = await SavedReport(analyst, "شمار وام‌ها", new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } } });
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد شعبه‌ها", description = "نمای ماهانهٔ وام‌ها",
            layout = new object[]
            {
                new { type = "kpi", reportId = count, span = 8 },
                new { type = "text", title = "یادداشت", text = "این داشبورد هر هفته بازبینی می‌شود.", span = 8 },
                new { type = "report", reportId = byBranch, span = 12 },
            },
            filters = new object[] { new { type = "time", value = new { preset = "last_n", last = 30, unit = "day" } }, new { field = "@unit", op = "eq", label = "واحد" } },
        }))["id"]!.ToString();
        var thirty = Periods.Resolve(new TimeRangeSpec { Preset = "last_n", Last = 30, Unit = "day" }, DateTime.UtcNow)!;
        var stored = S.Records.Count(x => !x.Shared && x.CreatedAt >= thirty.From && x.CreatedAt < thirty.To);
        var isfahanAllTime = S.Records.Count(x => !x.Shared && x.Branch != "tehran");

        // the viewer picks «همهٔ زمان‌ها» and the Isfahan unit: the file holds what the dashboard shows
        var chosen = new { timeRange = new { preset = "all" }, filters = new[] { new { field = "@unit", op = "eq", value = S.UnitIsfahan.ToString() } } };
        using (var pdf = PdfReader.Open(await Pdf(await analyst.PostAsJsonAsync($"/api/dashboards/{d}/pdf", chosen))))
        {
            var pages = pdf.GetPages().ToList();
            var all = string.Join("\n", pages.Select(p => p.Text));
            Assert.Contains("داشبورد شعبه‌ها", all);
            Assert.Contains("نمای ماهانهٔ وام‌ها", all);
            Assert.Contains("یادداشت", all);
            Assert.Contains("این داشبورد هر هفته بازبینی می‌شود.", all);
            Assert.Contains("شمار وام‌ها", all);
            Assert.Contains("وام‌ها به تفکیک شعبه", all);
            Assert.Contains("جمع کل" + Fa(isfahanAllTime), pages.SelectMany(p => PdfText.Lines(p, "جمع کل")));
            Assert.DoesNotContain("تهران" + Fa(S.Records.Count(x => !x.Shared && x.Branch == "tehran")), all);
        }
        // nothing chosen: the stored 30 days, as the dashboard opens
        using (var pdf = PdfReader.Open(await Pdf(await analyst.GetAsync($"/api/dashboards/{d}/pdf"))))
        {
            var pages = pdf.GetPages().ToList();
            Assert.Contains("۳۰ روز", pages[0].Text);
            Assert.Contains("جمع کل" + Fa(stored), pages.SelectMany(p => PdfText.Lines(p, "جمع کل")));
        }

        var vo = await ViewOnly("rpt_pdf_viewonly3");
        Assert.Equal(HttpStatusCode.Forbidden, (await vo.GetAsync($"/api/dashboards/{d}/pdf")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await fx.Client("rpt_nobody")).GetAsync($"/api/dashboards/{d}/pdf")).StatusCode);

        var audited = (await Db.Query<string>(
            "select details::text from core.audit_log where action = 'dashboard.exported' and object_id = @d and details->>'format' = 'pdf' order by id", new { d })).ToList();
        Assert.Equal(2, audited.Count);
        Assert.DoesNotContain("last_n", audited[0]);
        Assert.Contains("last_n", audited[1]);
    }

    /// <summary>
    /// A widget that does not run for the one who takes the dashboard's PDF is in its place under its own title, as the page
    /// shows it: «دادهٔ این ابزارک برای شما در دسترس نیست» in the muted ink when they may not read its report or its data (the
    /// run still answers 404 for it), its error in the warning colour when its report is wrong; the report they may not read
    /// is never named, and the widgets they read are drawn as before. A schedule sends nothing to someone who may read nothing
    /// of a dashboard.
    /// </summary>
    [DbFact]
    public async Task ADashboardPdfSaysQuietlyWhereItsViewerMayNotReadAWidget()
    {
        var analyst = await fx.Client("rpt_analyst");
        var count = await SavedReport(analyst, "شمار وام‌های داشبورد", new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } } });
        var own = await SavedReport(analyst, "یادداشت‌های خصوصی تحلیلگر", ByBranch());
        var wrong = await SavedReport(analyst, "وام‌ها به تفکیک نوع", new { dataset = ReportSeed.Dataset, dimensions = new[] { new { field = "loanType" } }, measures = new[] { new { agg = "count" } } });
        // the analyst's own report, which nobody else reads; and one whose field is gone, wrong for everyone
        await Db.Exec("""
            update iam.securables set inherits = false, acl_id = id where id = (select securable_id from rpt.reports where id = @own);
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
              select gen_random_uuid(), securable_id, 'user', @analyst, @design from rpt.reports where id = @own;
            update rpt.reports set spec = jsonb_set(spec, '{dimensions,0,field}', '"gone"') where id = @wrong;
            """, new { own = Guid.Parse(own), wrong = Guid.Parse(wrong), analyst = S.Analyst, design = BuiltinLevels.Design.Id });
        // someone who reads the workspace's dashboards and reports, not the loans
        var boardOnly = await fx.App.CreateUser("rpt_pdf_board", orgUnitId: S.UnitTehran);
        await Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @ws, 'user', @id, @read)",
            new { ws = S.WorkspaceSec, id = boardOnly, read = BuiltinLevels.ReadLevel.Id });
        Fresh();
        var layout = new object[]
        {
            new { type = "kpi", reportId = count, title = "وام‌ها", span = 8 },
            new { type = "report", reportId = own, title = "بخش تحلیلگر", span = 8 },
            new { type = "report", reportId = wrong, title = "بخش نوع وام", span = 8 },
            new { type = "text", title = "یادداشت", text = "این داشبورد هر ماه بازبینی می‌شود.", span = 24 },
        };
        var d = (await analyst.PostJson("/api/dashboards", new { workspaceId = S.Workspace, title = "داشبورد خوانندگان", layout }))["id"]!.ToString();
        const string unavailable = "دادهٔ این ابزارک برای شما در دسترس نیست";
        const string error = "تعریف گزارش کامل یا درست نیست.";

        // the run keeps its answers: 404 for what they may not read, 422 for the wrong report
        var tehran = await fx.Client("rpt_tehran");
        var run = (await tehran.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]!.AsArray();
        Assert.Equal([200, 404, 422], run.Take(3).Select(w => w!["ok"]!.GetValue<bool>() ? 200 : w["status"]!.GetValue<int>()));
        Assert.Equal("گزارش پیدا نشد.", run[1]!["error"]!.ToString());

        // the Tehran reader: the loans of Tehran, the analyst's own report quietly, the wrong one as an error
        var bytes = await Pdf(await tehran.GetAsync($"/api/dashboards/{d}/pdf"));
        var all = PdfText.All(bytes);
        using (var pdf = PdfReader.Open(bytes))
        {
            var pages = pdf.GetPages().ToList();
            Assert.Contains(pages, p => p.Text.Contains("وام‌ها") && p.Text.Contains(Fa(S.Records.Count(x => x.Branch == "tehran" && !x.Shared))));
            var quiet = pages.Single(p => p.Text.Contains(unavailable));
            Assert.Equal(Ink2, ColourOf(quiet, unavailable));
            Assert.Equal(Warn, ColourOf(pages.Single(p => p.Text.Contains(error)), error));
        }
        Assert.Equal(1, Occurrences(all, unavailable));
        Assert.True(all.IndexOf("بخش تحلیلگر", StringComparison.Ordinal) < all.IndexOf(unavailable, StringComparison.Ordinal));
        Assert.True(all.IndexOf("بخش نوع وام", StringComparison.Ordinal) < all.IndexOf(error, StringComparison.Ordinal));
        Assert.DoesNotContain("یادداشت‌های خصوصی تحلیلگر", all);
        Assert.Contains("این داشبورد هر ماه بازبینی می‌شود.", all);

        // a reader of the dashboard alone: every widget quiet, the text block as ever
        var board = await fx.Client("rpt_pdf_board");
        all = PdfText.All(await Pdf(await board.GetAsync($"/api/dashboards/{d}/pdf")));
        Assert.Equal(3, Occurrences(all, unavailable));
        Assert.DoesNotContain(error, all);
        Assert.Contains("این داشبورد هر ماه بازبینی می‌شود.", all);

        // the analyst reads it all: his own report drawn, only the wrong one an error
        all = PdfText.All(await Pdf(await analyst.GetAsync($"/api/dashboards/{d}/pdf")));
        Assert.DoesNotContain(unavailable, all);
        Assert.Equal(1, Occurrences(all, error));
        Assert.Contains("جمع کل" + Fa(S.Records.Count(x => !x.Shared)), all.Replace("\n", ""));

        // a schedule: the dashboard's text block is something to send, a dashboard of widgets none of which they read is not
        var reports = (await analyst.PostJson("/api/dashboards", new { workspaceId = S.Workspace, title = "داشبورد بی‌یادداشت", layout = layout[..2] }))["id"]!.ToString();
        foreach (var (dashboard, sent) in new[] { (d, 1), (reports, 0) })
        {
            var sid = (await analyst.PostJson($"/api/dashboards/{dashboard}/schedules", new
            {
                schedule = new { every = "day", at = "07:30" }, recipients = new object[] { new { type = "user", id = boardOnly } }, format = "pdf",
            }))["id"]!.ToString();
            var outcome = await RunSchedule(sid);
            Assert.Equal((sent, 1 - sent), (outcome["sent"]!.GetValue<int>(), outcome["skipped"]!.GetValue<int>()));
        }
    }

    /// <summary>
    /// A widget broken for everyone is no refusal: its report deleted, the dashboard's run answers 410 <c>widget_broken</c> and
    /// its page and its PDF warn of it to whoever views the dashboard; its data's form deleted, they warn whoever may change the
    /// dashboard (and mend it), while to a reader the data stays as quiet as data they may not read. The quiet note stays for
    /// a report the viewer may not read.
    /// </summary>
    [DbFact]
    public async Task ADashboardWarnsOfABrokenWidgetAndKeepsQuietOnlyForWhatItsViewerMayNotRead()
    {
        var admin = await fx.Client("rpt_admin");
        var analyst = await fx.Client("rpt_analyst");
        var key = "broken_" + Guid.NewGuid().ToString("N")[..8];
        // a form of the loans' workspace, which the Tehran reader reads as the analyst does (no permissions of its own)
        var form = await Raval.Tests.Forms.FormsKit.Form(admin, S.Workspace, key, """{"components":[{"type":"number","key":"amount","label":"مبلغ"}]}""");
        await Raval.Tests.Forms.FormsKit.Create(admin, form, new { amount = 5 });
        Fresh();
        var count = await SavedReport(analyst, "شمار وام‌های داشبورد شکسته", new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } } });
        var deleted = await SavedReport(analyst, "گزارشی که حذف می‌شود", ByBranch());
        var ofForm = await SavedReport(analyst, "مبلغ فرم حذف‌شدنی", new { dataset = "form:" + key, measures = new[] { new { agg = "sum", field = "amount" } } });
        var own = await SavedReport(analyst, "یادداشت‌های خصوصی تحلیلگر شکسته", ByBranch());
        await Db.Exec("""
            update iam.securables set inherits = false, acl_id = id where id = (select securable_id from rpt.reports where id = @own);
            insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id)
              select gen_random_uuid(), securable_id, 'user', @analyst, @design from rpt.reports where id = @own;
            """, new { own = Guid.Parse(own), analyst = S.Analyst, design = BuiltinLevels.Design.Id });
        Fresh();
        var layout = new object[]
        {
            new { type = "kpi", reportId = count, title = "وام‌ها", span = 6 },
            new { type = "report", reportId = deleted, title = "بخش گزارش حذف‌شده", span = 6 },
            new { type = "report", reportId = ofForm, title = "بخش فرم حذف‌شده", span = 6 },
            new { type = "report", reportId = own, title = "بخش خصوصی", span = 6 },
        };
        var d = (await analyst.PostJson("/api/dashboards", new { workspaceId = S.Workspace, title = "داشبورد ابزارک‌های شکسته", layout }))["id"]!.ToString();
        Assert.Equal(HttpStatusCode.OK, (await analyst.DeleteAsync($"/api/reports/{deleted}")).StatusCode);
        Assert.True((await admin.DeleteAsync($"/api/forms/{form}")).IsSuccessStatusCode);
        Fresh();

        const string reportGone = "گزارش این ابزارک حذف شده است";
        const string dataGone = "دادهٔ گزارش این ابزارک دیگر نیست";
        const string unavailable = "دادهٔ این ابزارک برای شما در دسترس نیست";
        static string Answer(JsonNode w) => w["ok"]!.GetValue<bool>() ? "ok" : $"{w["status"]} {w["code"]}";

        // the analyst may change the dashboard: both broken widgets are warnings, in the run and in the PDF
        var run = (await analyst.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]!.AsArray();
        Assert.Equal(["ok", "410 widget_broken", "410 widget_broken", "ok"], run.Select(w => Answer(w!)));
        Assert.StartsWith(reportGone, run[1]!["error"]!.ToString());
        Assert.StartsWith(dataGone, run[2]!["error"]!.ToString());
        var bytes = await Pdf(await analyst.GetAsync($"/api/dashboards/{d}/pdf"));
        using (var pdf = PdfReader.Open(bytes))
        {
            var pages = pdf.GetPages().ToList();
            Assert.Equal(Warn, ColourOf(pages.Single(p => p.Text.Contains(reportGone)), reportGone));
            Assert.Equal(Warn, ColourOf(pages.Single(p => p.Text.Contains(dataGone)), dataGone));
        }
        Assert.DoesNotContain(unavailable, PdfText.All(bytes));

        // the Tehran reader: the deleted report a warning, the form gone as quiet as the analyst's own report
        var tehran = await fx.Client("rpt_tehran");
        run = (await tehran.PostJson($"/api/dashboards/{d}/run", new { }))["widgets"]!.AsArray();
        Assert.Equal(["ok", "410 widget_broken", "404 not_found", "404 not_found"], run.Select(w => Answer(w!)));
        var all = PdfText.All(await Pdf(await tehran.GetAsync($"/api/dashboards/{d}/pdf")));
        Assert.Equal(1, Occurrences(all, reportGone));
        Assert.Equal(2, Occurrences(all, unavailable));
        Assert.DoesNotContain(dataGone, all);
        Assert.True(all.IndexOf("بخش گزارش حذف‌شده", StringComparison.Ordinal) < all.IndexOf(reportGone, StringComparison.Ordinal));
    }

    private const string Ink2 = "#6b7280", Warn = "#b45309";

    private static int Occurrences(string text, string part) => (text.Length - text.Replace(part, "").Length) / part.Length;

    /// <summary>The colour (#rrggbb) <paramref name="text"/> is written in on the page.</summary>
    private static string ColourOf(UglyToad.PdfPig.Content.Page page, string text)
    {
        var letters = page.Letters;
        var starts = new int[letters.Count];
        var all = new System.Text.StringBuilder();
        for (var i = 0; i < letters.Count; i++)
        {
            starts[i] = all.Length;
            all.Append(letters[i].Value);
        }
        var at = all.ToString().IndexOf(text, StringComparison.Ordinal);
        Assert.True(at >= 0, $"«{text}» is not on the page");
        var (r, g, b) = letters[Array.FindLastIndex(starts, s => s <= at)].Color.ToRGBValues();
        return $"#{(int)Math.Round(r * 255):x2}{(int)Math.Round(g * 255):x2}{(int)Math.Round(b * 255):x2}";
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

    /// <summary>The text of a PDF without the minute it was made at.</summary>
    private static string Undated(byte[] pdf) =>
        System.Text.RegularExpressions.Regex.Replace(PdfText.All(pdf), "تهیه‌شده در [۰-۹/: ]+", "تهیه‌شده در …");

    [DbFact]
    public async Task AScheduledDashboardPdfIsTheOneItsRecipientTakesFromTheDashboard()
    {
        var analyst = await fx.Client("rpt_analyst");
        var byBranch = await SavedReport(analyst, "وام‌ها به تفکیک شعبهٔ هفتگی", ByBranch());
        var count = await SavedReport(analyst, "شمار وام‌های هفتگی", new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } }, chart = "table" });
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد هفتگی شعبه‌ها", description = "برای جلسهٔ هفتگی",
            layout = new object[]
            {
                new { type = "kpi", reportId = count, span = 8 },
                new { type = "text", title = "راهنما", text = "اعداد این داشبورد هر شب به‌روز می‌شود.", span = 8 },
                new { type = "report", reportId = byBranch, span = 12 },
            },
        }))["id"]!.ToString();
        var note = new { type = "text", title = "فقط یادداشت", text = "این داشبورد هنوز گزارشی ندارد.", span = 12 };
        var textOnly = (await analyst.PostJson("/api/dashboards", new { workspaceId = S.Workspace, title = "داشبورد یادداشت", layout = new object[] { note } }))["id"]!.ToString();

        foreach (var dashboard in new[] { d, textOnly })
        {
            var taken = await Pdf(await analyst.GetAsync($"/api/dashboards/{dashboard}/pdf"));
            var sid = (await analyst.PostJson($"/api/dashboards/{dashboard}/schedules", new
            {
                schedule = new { every = "day", at = "07:30" }, recipients = new object[] { new { type = "user", id = S.Analyst } }, format = "pdf",
            }))["id"]!.ToString();
            Assert.Equal(1, (await RunSchedule(sid))["sent"]!.GetValue<int>());
            var sent = (await analyst.GetJson("/api/notifications"))["items"]!.AsArray()
                .First(n => n!["kind"]!.ToString() == "report.scheduled" && n["data"]!["dashboardId"]?.ToString() == dashboard)!;
            var file = await analyst.GetAsync($"/api/files/{sent["data"]!["blobId"]}?download=true");
            Assert.Equal(HttpStatusCode.OK, file.StatusCode);
            // the same file: its description, text blocks in their places, the KPI widget as tiles, each report as its widget draws it
            Assert.Equal(Undated(taken), Undated(await file.Content.ReadAsByteArrayAsync()));
        }
        var all = Undated(await Pdf(await analyst.GetAsync($"/api/dashboards/{d}/pdf")));
        Assert.Contains("برای جلسهٔ هفتگی", all);
        Assert.Contains("اعداد این داشبورد هر شب به‌روز می‌شود.", all);
        // the delivery's audit counts the reports it carried, not the text blocks
        Assert.Equal("2", await Db.Scalar<string>(
            "select details->>'sheets' from core.audit_log where action = 'dashboard.exported' and object_id = @d and details->>'schedule' is not null", new { d }));

        // a report's too: drawn as its page draws it — a saved chart that cannot draw the result gives way to its spec's, not to
        // the advisor's choice
        var report = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها به تفکیک شعبهٔ روزانه", spec = ByBranch(), visual = new { type = "gauge" },
        }))["id"]!.ToString();
        var takenReport = await Pdf(await analyst.GetAsync($"/api/reports/{report}/pdf"));
        var rs = (await analyst.PostJson($"/api/reports/{report}/schedules", new
        {
            schedule = new { every = "day", at = "07:30" }, recipients = new object[] { new { type = "user", id = S.Analyst } }, format = "pdf",
        }))["id"]!.ToString();
        Assert.Equal(1, (await RunSchedule(rs))["sent"]!.GetValue<int>());
        var delivered = (await analyst.GetJson("/api/notifications"))["items"]!.AsArray()
            .First(n => n!["kind"]!.ToString() == "report.scheduled" && n["data"]!["reportId"]?.ToString() == report)!;
        var reportFile = await analyst.GetAsync($"/api/files/{delivered["data"]!["blobId"]}?download=true");
        Assert.Equal(HttpStatusCode.OK, reportFile.StatusCode);
        Assert.Equal(Undated(takenReport), Undated(await reportFile.Content.ReadAsByteArrayAsync()));
    }

    /// <summary>The colours a report's visual gives are its file's wherever it is taken: its own PDF (as saved, or as the screen
    /// shows it before it is saved), a question's, its dashboards' and a scheduled delivery's; a colour that is no token is
    /// refused.</summary>
    [DbFact]
    public async Task APdfDrawsTheColoursItsVisualGives()
    {
        const string error = "#dc3c3d", success = "#0aac23", blue = "#257de0";
        static int Bars(byte[] file, string hex)
        {
            using var pdf = PdfReader.Open(file);
            return pdf.GetPages().Sum(p => PdfText.Filled(p, hex).Count);
        }
        var analyst = await fx.Client("rpt_analyst");
        var id = (await analyst.PostJson("/api/reports", new
        {
            workspaceId = S.Workspace, title = "وام‌ها به رنگ هشدار", spec = ByBranch(), visual = new { type = "bar", colors = new { m0 = "error" } },
        }))["id"]!.ToString();

        // as saved: a bar per branch in error's colour, none in the palette's first
        var saved = await Pdf(await analyst.GetAsync($"/api/reports/{id}/pdf"));
        Assert.Equal(3, Bars(saved, error));
        Assert.Equal(0, Bars(saved, blue));
        // as the screen shows it, saved or not; a visual of no colours draws the defaults, none sent the saved ones
        Assert.Equal(3, Bars(await Pdf(await analyst.PostAsJsonAsync($"/api/reports/{id}/pdf", new { chart = "bar", visual = new { colors = new { m0 = "success" } } })), success));
        Assert.Equal(3, Bars(await Pdf(await analyst.PostAsJsonAsync($"/api/reports/{id}/pdf", new { chart = "bar", visual = new { type = "bar" } })), blue));
        Assert.Equal(3, Bars(await Pdf(await analyst.PostAsJsonAsync($"/api/reports/{id}/pdf", new { chart = "bar" })), error));
        var refused = await analyst.PostAsJsonAsync($"/api/reports/{id}/pdf", new { visual = new { colors = new { m0 = "#00ff00" } } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("رنگ سری‌های گزارش درست نیست.", await refused.Content.ReadAsStringAsync());

        // a question's file, in the colours of the visual on the screen (asked by the administrator: the analyst's questions
        // are counted elsewhere)
        var admin = await fx.Client("rpt_admin");
        var coloured = await Pdf(await admin.PostAsJsonAsync("/api/reports/pdf", new { spec = ByBranch(), title = "پرسش رنگی", visual = new { colors = new { m0 = "error" } } }));
        Assert.True(Bars(coloured, error) >= 3);
        Assert.Equal(0, Bars(coloured, blue));
        var plain = await Pdf(await admin.PostAsJsonAsync("/api/reports/pdf", new { spec = ByBranch(), title = "پرسش بی‌رنگ" }));
        Assert.Equal(Bars(coloured, error), Bars(plain, blue));
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await admin.PostAsJsonAsync("/api/reports/pdf", new { spec = ByBranch(), visual = new { categoryColors = new { tehran = "crimson" } } })).StatusCode);

        // a dashboard's widget and a scheduled delivery draw the report's colours
        var d = (await analyst.PostJson("/api/dashboards", new
        {
            workspaceId = S.Workspace, title = "داشبورد رنگ هشدار", layout = new object[] { new { type = "report", reportId = id, span = 12 } },
        }))["id"]!.ToString();
        Assert.Equal(3, Bars(await Pdf(await analyst.GetAsync($"/api/dashboards/{d}/pdf")), error));
        var sid = (await analyst.PostJson($"/api/reports/{id}/schedules", new
        {
            schedule = new { every = "day", at = "07:30" }, recipients = new object[] { new { type = "user", id = S.Analyst } }, format = "pdf",
        }))["id"]!.ToString();
        Assert.Equal(1, (await RunSchedule(sid))["sent"]!.GetValue<int>());
        var delivered = (await analyst.GetJson("/api/notifications"))["items"]!.AsArray()
            .First(n => n!["kind"]!.ToString() == "report.scheduled" && n["data"]!["reportId"]?.ToString() == id)!;
        var file = await analyst.GetAsync($"/api/files/{delivered["data"]!["blobId"]}?download=true");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(3, Bars(await file.Content.ReadAsByteArrayAsync(), error));
        var dsid = (await analyst.PostJson($"/api/dashboards/{d}/schedules", new
        {
            schedule = new { every = "day", at = "07:30" }, recipients = new object[] { new { type = "user", id = S.Analyst } }, format = "pdf",
        }))["id"]!.ToString();
        Assert.Equal(1, (await RunSchedule(dsid))["sent"]!.GetValue<int>());
        var dashboardDelivered = (await analyst.GetJson("/api/notifications"))["items"]!.AsArray()
            .First(n => n!["kind"]!.ToString() == "report.scheduled" && n["data"]!["dashboardId"]?.ToString() == d)!;
        var dashboardFile = await analyst.GetAsync($"/api/files/{dashboardDelivered["data"]!["blobId"]}?download=true");
        Assert.Equal(3, Bars(await dashboardFile.Content.ReadAsByteArrayAsync(), error));
    }

    [DbFact]
    public async Task SchedulesDeliverPdfFilesOfEachRecipientsRows()
    {
        var analyst = await fx.Client("rpt_analyst");
        var id = await SavedReport(analyst, "گزارش هفتگی وام", ByBranch());
        var when = new { every = "day", at = "07:30" };
        var recipients = new object[] { new { type = "user", id = S.TehranReader } };
        // a file is an Excel workbook or a PDF
        Assert.Equal(422, (int)(await analyst.PostAsJsonAsync($"/api/reports/{id}/schedules", new { schedule = when, recipients, format = "docx" })).StatusCode);
        var sid = (await analyst.PostJson($"/api/reports/{id}/schedules", new { schedule = when, recipients, format = "pdf" }))["id"]!.ToString();
        async Task<string> Format() => (await analyst.GetJson($"/api/reports/{id}/schedules")).AsArray().Single(s => s!["id"]!.ToString() == sid)!["format"]!.ToString();
        Assert.Equal("pdf", await Format());

        Assert.Equal(1, (await RunSchedule(sid))["sent"]!.GetValue<int>());
        var reader = await fx.Client("rpt_tehran");
        var note = (await reader.GetJson("/api/notifications"))["items"]!.AsArray()
            .First(n => n!["kind"]!.ToString() == "report.scheduled" && n["data"]!["reportId"]?.ToString() == id)!;
        Assert.EndsWith(".pdf", note["data"]!["fileName"]!.ToString(), StringComparison.Ordinal);
        var file = await reader.GetAsync($"/api/files/{note["data"]!["blobId"]}?download=true");
        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(ReportPdf.ContentType, file.Content.Headers.ContentType!.MediaType);
        var bytes = await file.Content.ReadAsByteArrayAsync();
        PdfText.IsPdf(bytes);
        using (var pdf = PdfReader.Open(bytes))
        {
            var page = pdf.GetPage(1);
            Assert.Contains("گزارش هفتگی وام", page.Text);
            Assert.Contains("تهیه‌شده برای خواننده تهران", page.Text);
            // run as the recipient: their own rows
            Assert.Contains("جمع کل" + Fa(S.Records.Count(x => x.Branch == "tehran" && !x.Shared)), PdfText.Lines(page, "جمع کل"));
            Assert.DoesNotContain("اصفهان", page.Text);
        }
        Assert.Equal(1, await Db.Scalar<long>(
            "select count(*) from core.audit_log where action = 'report.exported' and object_id = @id and actor_id = @u and details->>'format' = 'pdf'", new { id, u = S.TehranReader }));
        Assert.Equal(1, await Db.Scalar<long>(
            "select count(*) from core.audit_log where action = 'report.schedule_created' and object_id = @id and details->>'format' = 'pdf'", new { id }));

        // back to Excel
        await analyst.PutJson($"/api/reports/schedules/{sid}", new { schedule = when, recipients, format = "xlsx" });
        Assert.Equal("xlsx", await Format());
        Assert.Equal(1, (await RunSchedule(sid))["sent"]!.GetValue<int>());
        Assert.Equal(1, await Db.Scalar<long>(
            "select count(*) from core.audit_log where action = 'report.exported' and object_id = @id and actor_id = @u and details->>'format' = 'xlsx'", new { id, u = S.TehranReader }));
    }

    [DbFact]
    public async Task TheOrganisationsNameAndLogoHeadTheFile()
    {
        var settings = fx.App.Services.GetRequiredService<SettingsService>();
        var blobs = fx.App.Services.GetRequiredService<BlobStore>();
        var before = await settings.Get<GeneralSettings>();
        var (name, logo) = (before.OrgName, before.LogoBlobId);
        await using var png = new MemoryStream(Raval.Tests.Core.PdfTests.Png(40, 20, rgba: true));
        var saved = await blobs.Save(png, "logo.png", "image/png", S.Admin);
        await settings.Update<GeneralSettings>(g => { g.OrgName = "بانک آزمایشی"; g.LogoBlobId = saved.Id; }, null);
        try
        {
            var analyst = await fx.Client("rpt_analyst");
            var bytes = await Pdf(await analyst.PostAsJsonAsync("/api/reports/pdf", new { spec = new { dataset = ReportSeed.Dataset, measures = new[] { new { agg = "count" } } }, title = "شمار وام‌ها" }));
            using var pdf = PdfReader.Open(bytes);
            var page = pdf.GetPage(1);
            Assert.Contains("بانک آزمایشی", page.Text);
            Assert.Equal("بانک آزمایشی", pdf.Information.Author);
            Assert.Single(page.GetImages());
            // a single number: its tile, no table
            Assert.Contains(Fa(S.Records.Count(x => !x.Shared)), page.Text);
            Assert.DoesNotContain("جمع کل", page.Text);
        }
        finally
        {
            await settings.Update<GeneralSettings>(g => { g.OrgName = name; g.LogoBlobId = logo; }, null);
        }
    }
}
