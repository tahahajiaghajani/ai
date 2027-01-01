using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Pdf;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Core.Settings;
using Raval.Core.Storage;

namespace Raval.Modules.Reports;

public sealed class ReportRow
{
    public Guid Id { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid SecurableId { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public JsonObject Spec { get; set; } = new();
    public JsonObject Visual { get; set; } = new();
    public string Source { get; set; } = "manual";
    public string? Prompt { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public QuerySpec Query => QuerySpec.From(Spec) ?? new QuerySpec();
    /// <summary>How it is drawn: the saved visual's chart type, else its spec's.</summary>
    public string? Chart => Visual.Str("type") ?? Query.Chart;
}

public sealed class DashboardRow
{
    public Guid Id { get; set; }
    public Guid? WorkspaceId { get; set; }
    public Guid SecurableId { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string Kind { get; set; } = "dashboard";
    public JsonArray Layout { get; set; } = [];
    public JsonArray Filters { get; set; } = [];
    public JsonObject Settings { get; set; } = new();
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public sealed class ScheduleRow
{
    public Guid Id { get; set; }
    public Guid? ReportId { get; set; }
    public Guid? DashboardId { get; set; }
    public JsonObject Schedule { get; set; } = new();
    public JsonArray Recipients { get; set; } = [];
    public string Format { get; set; } = "xlsx";
    /// <summary>The file goes with the email (as the administrator's policy allows); else the email links to it.</summary>
    public bool Attach { get; set; }
    public bool Enabled { get; set; }
    public DateTime? LastRunAt { get; set; }
    public DateTime? NextRunAt { get; set; }
    public string? Title { get; set; }
    public string? LastStatus { get; set; }
    public string? LastError { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed record ReportInput(Guid? WorkspaceId, string? Title, string? Description, JsonNode? Spec, JsonNode? Visual, string? Source, string? Prompt);
public sealed record DashboardInput(Guid? WorkspaceId, string? Title, string? Description, string? Kind, JsonNode? Layout, JsonNode? Filters, JsonNode? Settings);
/// <param name="Attach">the file goes with the email (as the administrator's policy allows); missing = off</param>
public sealed record ScheduleInput(JsonNode? Schedule, JsonNode? Recipients, string? Format, bool? Enabled, string? Title, bool? Attach = null);
/// <summary>Run-time overrides (dashboard global filters): a time range and extra conditions. On a dashboard, a missing time
/// range means the stored one and preset <c>all</c> means none (each widget's own report's range).
/// <c>Chart</c>: the chart a saved report is drawn as on screen when it is not its own (a pivot's subtotals come with a result
/// drawn as one). <c>Offset</c> and <c>PageSize</c>: the page of a list report the screen reads (<see cref="ListPage"/>).</summary>
public sealed record RunInput(TimeRangeSpec? TimeRange, JsonNode? Filters, bool? Narrative, string? Chart = null, int? Offset = null, int? PageSize = null);

/// <summary>
/// Schedules «هر روز ساعت ۷:۳۰», «هر هفته شنبه ساعت ۸», «هر ماه روز ۱ ساعت ۹» (Jalali day of month, clamped to
/// the month's length) in Tehran time.
/// </summary>
public static class ScheduleCalc
{
    public static (string Every, TimeOnly At, int Weekday, int JalaliDay) Read(JsonObject s)
    {
        var every = s.Str("every") ?? "day";
        if (every is not ("day" or "week" or "month")) throw ApiException.BadRequest("دورهٔ ارسال باید روزانه، هفتگی یا ماهانه باشد.");
        if (!TimeOnly.TryParse(PersianText.ToLatinDigits(s.Str("at") ?? "07:30"), CultureInfo.InvariantCulture, out var at))
            throw ApiException.BadRequest("ساعت ارسال درست نیست (مثلاً ۰۷:۳۰).");
        var weekday = s["weekday"] is JsonValue w && w.TryGetValue<int>(out var wd) ? wd : 0;
        var day = s["jalaliDay"] is JsonValue d && d.TryGetValue<int>(out var jd) ? jd : 1;
        if (weekday is < 0 or > 6) throw ApiException.BadRequest("روز هفته درست نیست.");
        if (day is < 1 or > 31) throw ApiException.BadRequest("روز ماه باید بین ۱ و ۳۱ باشد.");
        return (every, at, weekday, day);
    }

    public static DateTime Next(JsonObject s, DateTime afterUtc)
    {
        var (every, at, weekday, day) = Read(s);
        var local = Jalali.ToTehran(afterUtc);
        for (var k = 0; k < 400; k++)
        {
            var date = local.Date.AddDays(k);
            var candidate = date + at.ToTimeSpan();
            if (candidate <= local) continue;
            var utc = Jalali.FromTehran(candidate);
            var ok = every switch
            {
                "week" => Periods.WeekdayIndex(date) == weekday,
                "month" => Jalali.Parts(utc) is var (y, m, dd) && dd == Math.Min(day, Jalali.DaysInMonth(y, m)),
                _ => true,
            };
            if (ok) return utc;
        }
        return afterUtc.AddDays(1);
    }

    public static string Describe(JsonObject s)
    {
        var (every, at, weekday, day) = Read(s);
        var time = PersianText.ToPersianDigits(at.ToString("HH:mm", CultureInfo.InvariantCulture));
        return every switch
        {
            "week" => $"هر هفته {Buckets.WeekDays[weekday]} ساعت {time}",
            "month" => $"هر ماه روز {Periods.Fa(day)} ساعت {time}",
            _ => $"هر روز ساعت {time}",
        };
    }
}

/// <summary>
/// Saved reports and dashboards: securables under their workspace (ManageReports to create/edit, ViewReports to
/// open), audited changes, and their delivery schedules.
/// </summary>
public sealed class ReportStore(Db db, AccessService access, Securables securables, AuditService audit, ReportEngine engine, JobQueue queue, Catalog catalog)
{
    private const string ReportCols = "id, workspace_id, securable_id, title, description, spec, visual, source, prompt, created_by, created_at, updated_at";
    private const string DashboardCols = "id, workspace_id, securable_id, title, description, kind, layout, filters, settings, created_by, created_at, updated_at";

    public Task<ReportRow?> Report(Guid id, CancellationToken ct) =>
        db.One<ReportRow>($"select {ReportCols} from rpt.reports where id = @id and deleted_at is null", new { id }, ct);

    public Task<DashboardRow?> Dashboard(Guid id, CancellationToken ct) =>
        db.One<DashboardRow>($"select {DashboardCols} from rpt.dashboards where id = @id and deleted_at is null", new { id }, ct);

    /// <summary>The report if the person may open it (404 otherwise, so ids do not leak existence).</summary>
    public async Task<(ReportRow Report, Perm Perm)> ReportFor(UserContext who, Guid id, Perm required, CancellationToken ct) =>
        await Checked(who, await Report(id, ct) ?? throw ApiException.NotFound("گزارش پیدا نشد."), required, ct);

    private async Task<(ReportRow Report, Perm Perm)> Checked(UserContext who, ReportRow r, Perm required, CancellationToken ct)
    {
        var p = await access.Effective(who, r.SecurableId, ct);
        if (!p.Has(Perm.ViewReports) && !p.Has(Perm.ManageReports)) throw ApiException.NotFound("گزارش پیدا نشد.");
        if (!p.Has(required)) throw AccessService.Refusal(r.SecurableId);
        return (r, p);
    }

    /// <summary>The code of a dashboard widget broken for everyone (<see cref="WidgetData"/>).</summary>
    public const string WidgetBroken = "widget_broken";

    /// <summary>
    /// A dashboard widget's report and its data as the person finds them — the dashboard's run, its PDF, its Excel file and the
    /// files a schedule sends alike. A report they may not read, or whose data they may not read, is not found (404, or 403 for
    /// a report they may manage but not read: the quiet «دادهٔ این ابزارک برای شما در دسترس نیست», security trimming). A widget
    /// broken for everyone says so instead (410 <see cref="WidgetBroken"/>, a warning on its page and in its files): its report
    /// deleted, or — to whoever may change the dashboard (<paramref name="mayChange"/>), who can mend it — its data's form
    /// deleted, taken out of publication or not built. To anyone else data that is gone stays as unreadable as data they may
    /// not read: which forms exist is not theirs to learn.
    /// </summary>
    public async Task<(ReportRow Report, DatasetDef Dataset, Scope Scope)> WidgetData(UserContext who, ScopeContext sc, Guid reportId, bool mayChange,
        CancellationToken ct)
    {
        var (r, _) = await Checked(who, await Report(reportId, ct)
            ?? throw ApiException.Gone("گزارش این ابزارک حذف شده است؛ گزارش دیگری برایش برگزینید یا آن را از داشبورد بردارید.", WidgetBroken), Perm.ViewReports, ct);
        try
        {
            var (ds, scope) = await engine.Resolve(sc, r.Query.Dataset, ct);
            return (r, ds, scope);
        }
        catch (ApiException e) when (e.Status == 404 && mayChange)
        {
            if (await catalog.Get(r.Query.Dataset, ct) is null)
                throw ApiException.Gone("دادهٔ گزارش این ابزارک دیگر نیست: فرم آن حذف یا از انتشار خارج شده یا ساخته نشده است.", WidgetBroken);
            throw;
        }
    }

    public async Task<(DashboardRow Dashboard, Perm Perm)> DashboardFor(UserContext who, Guid id, Perm required, CancellationToken ct)
    {
        var d = await Dashboard(id, ct) ?? throw ApiException.NotFound("داشبورد پیدا نشد.");
        var p = await access.Effective(who, d.SecurableId, ct);
        if (!p.Has(Perm.ViewReports) && !p.Has(Perm.ManageReports)) throw ApiException.NotFound("داشبورد پیدا نشد.");
        if (!p.Has(required)) throw AccessService.Refusal(d.SecurableId);
        return (d, p);
    }

    // ------------------------------------------------------------------------------------------ exports, prints and images
    // One rule for everything that takes a report's data off the screen — the Excel file, a scheduled delivery, the browser's
    // print or PDF and a chart's image: «خروجی و چاپ» (ExportData) on the report or dashboard and on the data under it.

    public const string NoExport = "دسترسی «خروجی و چاپ» برای این داده‌ها لازم است.";

    /// <summary>Whether a result may leave the screen: export on the report (or the dashboard it sits on) and on its data.</summary>
    public static bool MayExport(Perm report, Scope data) => report.Has(Perm.ExportData) && data.CanExport;

    /// <summary>A saved report the person may export (its Excel file, print or image): 404 as for opening it, 403 without the right.</summary>
    public async Task<(ReportRow Report, ScopeContext Context, DatasetDef Dataset)> ReportForExport(UserContext who, Guid id, CancellationToken ct)
    {
        var (r, p) = await ReportFor(who, id, Perm.None, ct);
        if (!p.Has(Perm.ExportData)) throw ApiException.Forbidden(NoExport);
        var sc = engine.Context(who);
        var (ds, scope) = await engine.Resolve(sc, r.Query.Dataset, ct);
        if (!scope.CanExport) throw ApiException.Forbidden(NoExport);
        return (r, sc, ds);
    }

    /// <summary>A dashboard the person may export (as a workbook, a print or an image).</summary>
    public async Task<DashboardRow> DashboardForExport(UserContext who, Guid id, CancellationToken ct)
    {
        var (d, p) = await DashboardFor(who, id, Perm.None, ct);
        if (!p.Has(Perm.ExportData)) throw ApiException.Forbidden(NoExport);
        return d;
    }

    /// <summary>
    /// What one person takes away of a dashboard (whose export they may make), the same whether they take it themselves or a
    /// schedule sends it: each report widget whose report they read and whose data they may export, run with the dashboard's
    /// period and filters (with the run's choice, <paramref name="input"/>) and described as its own export describes it.
    /// For its PDF also the text blocks in their places, each widget drawn as the dashboard draws it — its own chart, else its
    /// report's, a KPI widget as tiles, in the colours its report's visual gives —, and in the place of a widget that does not
    /// run for them what its page shows there (<see cref="ReportPdf.NotRunSheet"/>: quietly, when they may not read its report
    /// or its data; a warning when it is broken, <see cref="WidgetData"/>). <c>Reports</c> counts the widgets' sheets (a text
    /// block is none, nor a widget that did not run).
    /// </summary>
    public async Task<(List<ExportSheet> Sheets, int Reports)> DashboardSheets(UserContext who, DashboardRow dash, RunInput? input, bool pdf, CancellationToken ct)
    {
        var sc = engine.Context(who);
        var (time, filters) = DashboardFilters(dash, input);
        var sheets = new List<ExportSheet>();
        var reports = 0;
        var mayChange = (await access.Effective(who, dash.SecurableId, ct)).Has(Perm.ManageReports);
        foreach (var w in dash.Layout.OfType<JsonObject>())
        {
            if (w.Str("type") == "text")
            {
                if (pdf && !string.IsNullOrWhiteSpace(w.Str("text"))) sheets.Add(ReportPdf.TextSheet(w.Str("title"), w.Str("text")!));
                continue;
            }
            if (!Guid.TryParse(w.Str("reportId"), out var rid)) continue;
            try
            {
                // as the dashboard's run finds it: one the person may not read is not found, one deleted is broken
                var (r, ds, scope) = await WidgetData(who, sc, rid, mayChange, ct);
                if (!scope.CanExport) continue;
                var spec = Apply(r.Query, ds, time, filters, []);
                // a KPI or an infographic's number is a tile in a PDF, as on the screen
                var wanted = pdf && (w.Str("type") == "kpi" || Infographic.Is(w.Str("type"))) ? "kpi" : w.Str("chart") ?? r.Chart;
                var result = await engine.Run(sc, spec, ct, chart: wanted ?? "table");
                // an infographic's number says its sentence, with the numbers of the one who takes the file
                sheets.Add(new ExportSheet(w.Str("title") ?? r.Title, result, NlService.Describe(ds, spec),
                    Infographic.Sentence(w, result) ?? Narrative.Text(Narrative.Facts(result, spec)), pdf ? ChartAdvisor.Drawn(wanted, spec, result) : wanted,
                    ChartColors.Of(r.Visual)));
                reports++;
            }
            // a widget that does not run for this person is no sheet of the Excel file; its place in a PDF says why, as its page does
            catch (ApiException e) { if (pdf) sheets.Add(ReportPdf.NotRunSheet(w.Str("title"), e)); }
        }
        return (sheets, reports);
    }

    /// <summary>One widget of a dashboard the person may export, taken out on its own (its image): it must be one of the
    /// dashboard's sheets in its Excel file — a report widget whose report the person reads and whose data they may export.</summary>
    public async Task ExportableWidget(UserContext who, ScopeContext sc, DashboardRow dash, string widgetId, CancellationToken ct)
    {
        var w = dash.Layout.OfType<JsonObject>().FirstOrDefault(x => x.Str("id") == widgetId);
        if (w is null || !Guid.TryParse(w.Str("reportId"), out var rid)) throw ApiException.NotFound("این بخش در داشبورد پیدا نشد.");
        var r = await Report(rid, ct) ?? throw ApiException.NotFound("گزارش این بخش پیدا نشد.");
        if (!(await access.Effective(who, r.SecurableId, ct)).Has(Perm.ViewReports)) throw ApiException.Forbidden(NoExport);
        var (_, scope) = await engine.Resolve(sc, r.Query.Dataset, ct);
        if (!scope.CanExport) throw ApiException.Forbidden(NoExport);
    }

    private async Task<(Guid Id, Guid SecurableId)> Workspace(UserContext who, Guid? workspaceId, CancellationToken ct)
    {
        if (workspaceId is null) throw ApiException.Validation(new Dictionary<string, string[]> { ["workspaceId"] = ["فضای کاری را انتخاب کنید."] });
        var ws = await db.One<(Guid Id, Guid SecurableId)>("select id, securable_id from core.workspaces where id = @id and archived_at is null", new { id = workspaceId }, ct);
        if (ws.Id == Guid.Empty) throw ApiException.NotFound("فضای کاری پیدا نشد.");
        await access.Demand(who, ws.SecurableId, Perm.ManageReports, ct, "برای ساخت گزارش در این فضای کاری دسترسی «ساخت گزارش» لازم است.");
        return ws;
    }

    private static string Title(string? t, string field = "title")
    {
        var title = PersianText.Clean(t);
        if (title.Length is 0 or > 200) throw ApiException.Validation(new Dictionary<string, string[]> { [field] = ["عنوان لازم است (حداکثر ۲۰۰ نویسه)."] });
        return title;
    }

    /// <summary>The spec must compile for its author (dataset visible, fields valid, its RQL text right); the RQL text is
    /// kept as written and parsed again on every run.</summary>
    private async Task<QuerySpec> CheckSpec(UserContext who, JsonNode? specNode, CancellationToken ct)
    {
        var spec = QuerySpec.From(specNode) ?? throw ApiException.Validation(new Dictionary<string, string[]> { ["spec"] = ["تعریف گزارش لازم است."] });
        if (spec.Rql is { } rql) spec.Rql = string.IsNullOrWhiteSpace(rql) ? null : rql.Trim();
        var sc = engine.Context(who);
        var (ds, scope) = await engine.Resolve(sc, spec.Dataset, ct);
        QueryCompiler.Validate(ds, await ReportEngine.WithRql(sc, spec, ds, scope, ct), scope, int.MaxValue);
        return spec;
    }

    // ------------------------------------------------------------------------------------------ reports
    public async Task<Guid> CreateReport(UserContext who, ReportInput input, CancellationToken ct)
    {
        var title = Title(input.Title);
        var ws = await Workspace(who, input.WorkspaceId, ct);
        var spec = await CheckSpec(who, input.Spec, ct);
        var visual = Visuals.Clean(input.Visual);
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            var sid = await securables.Create(tx, "report", ws.SecurableId, title, who.Id, ws.Id, ct: ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into rpt.reports (id, workspace_id, securable_id, title, description, spec, visual, source, prompt, created_by)
                values (@id, @ws, @sid, @title, @desc, @spec, @visual, @source, @prompt, @by)
                """, new
            {
                id, ws = ws.Id, sid, title, desc = input.Description, spec = new Jsonb(spec.ToJson()), visual = new Jsonb(visual),
                source = input.Source is "ai" or "rules" ? input.Source : "manual", prompt = input.Prompt, by = who.Id,
            }, ct));
            await audit.Write(who, "report.created", "report", id.ToString(), new { title, dataset = spec.Dataset }, ws.Id, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    public async Task UpdateReport(UserContext who, Guid id, ReportInput input, CancellationToken ct)
    {
        var (r, _) = await ReportFor(who, id, Perm.ManageReports, ct);
        var title = Title(input.Title);
        var spec = input.Spec is null ? r.Query : await CheckSpec(who, input.Spec, ct);
        // a visual sent is of the spec it is saved with (the values' colours its editor was not shown kept); the saved one,
        // kept, follows its measures to their columns
        var visual = input.Visual is not null ? Visuals.Clean(Visuals.KeepUnseenValueColors(input.Visual, r.Visual))
            : input.Spec is null ? r.Visual : Visuals.Realign(r.Visual, r.Query, spec);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                update rpt.reports set title = @title, description = @desc, spec = @spec, visual = @visual, updated_at = now() where id = @id
                """, new { id, title, desc = input.Description, spec = new Jsonb(spec.ToJson()), visual = new Jsonb(visual) }, ct));
            if (title != r.Title) await securables.Rename(tx, r.SecurableId, title, ct);
            // its data alerts follow their measures (or stop, with the reason, when the new spec cannot check them)
            if (input.Spec is not null) await AlertStore.Realign(c, tx, id, r.Query, spec, ct);
            await audit.Write(who, "report.updated", "report", id.ToString(), new { title, dataset = spec.Dataset }, r.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task DeleteReport(UserContext who, Guid id, CancellationToken ct)
    {
        var (r, _) = await ReportFor(who, id, Perm.ManageReports, ct);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("update rpt.reports set deleted_at = now() where id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update rpt.schedules set enabled = false where report_id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update rpt.alerts set enabled = false, next_check_at = null where report_id = @id", new { id }, ct));
            await audit.Write(who, "report.deleted", "report", id.ToString(), new { r.Title }, r.WorkspaceId, tx, ct);
        }, ct);
    }

    /// <summary>Reports the person may open (optionally of one workspace), newest first.</summary>
    public async Task<List<object>> ListReports(UserContext who, Guid? workspaceId, string? q, CancellationToken ct)
    {
        var rows = await db.Query<ReportListRow>("""
            select r.id, r.workspace_id, w.name as workspace_name, r.securable_id, r.title, r.description, r.spec->>'dataset' as dataset,
                   coalesce(r.visual->>'type', r.spec->>'chart') as chart, r.source, r.updated_at, u.display_name as created_by_name
            from rpt.reports r left join core.workspaces w on w.id = r.workspace_id left join iam.users u on u.id = r.created_by
            where r.deleted_at is null and (@ws::uuid is null or r.workspace_id = @ws)
              and (@q::text is null or core.fa_normalize(r.title || ' ' || coalesce(r.description, '')) like '%' || core.fa_normalize(@q) || '%')
            order by r.updated_at desc, r.id desc limit 500
            """, new { ws = workspaceId, q = string.IsNullOrWhiteSpace(q) ? null : q }, ct);
        var result = new List<object>();
        foreach (var r in rows)
        {
            var p = await access.Effective(who, r.SecurableId, ct);
            if (!p.Has(Perm.ViewReports) && !p.Has(Perm.ManageReports)) continue;
            result.Add(new { r.Id, r.WorkspaceId, r.WorkspaceName, r.SecurableId, r.Title, r.Description, r.Dataset, r.Chart, r.Source, r.UpdatedAt, r.CreatedByName, permissions = Perms.Codes(p) });
        }
        return result;
    }

    private sealed class ReportListRow
    {
        public Guid Id { get; set; }
        public Guid? WorkspaceId { get; set; }
        public string? WorkspaceName { get; set; }
        public Guid SecurableId { get; set; }
        public string Title { get; set; } = "";
        public string? Description { get; set; }
        public string? Dataset { get; set; }
        public string? Chart { get; set; }
        public string Source { get; set; } = "";
        public DateTime UpdatedAt { get; set; }
        public string? CreatedByName { get; set; }
    }

    // ------------------------------------------------------------------------------------------ dashboards
    private static JsonArray Widgets(JsonNode? layout)
    {
        var src = layout as JsonArray ?? (layout as JsonObject)?["widgets"] as JsonArray ?? [];
        var list = new JsonArray();
        foreach (var w in src.OfType<JsonObject>().Take(60))
        {
            var type = w.Str("type") ?? "report";
            if (type is not ("report" or "text" or "kpi" or "narrative") && !Infographic.Is(type)) continue;
            var span = w["span"] is JsonValue sv && sv.TryGetValue<int>(out var s) ? Math.Clamp(s, 3, 24) : 12;
            var o = new JsonObject
            {
                ["id"] = w.Str("id") ?? Guid.NewGuid().ToString("N")[..8], ["type"] = type, ["span"] = span,
                ["title"] = w.Str("title") is { } t ? PersianText.Clean(t) : null,
                ["height"] = w["height"] is JsonValue hv && hv.TryGetValue<int>(out var h) ? Math.Clamp(h, 120, 900) : null,
                ["chart"] = w.Str("chart"),
            };
            if (type is "report" or "kpi" or "narrative" || Infographic.Is(type))
            {
                if (!Guid.TryParse(w.Str("reportId"), out var rid)) continue;
                o["reportId"] = rid.ToString();
            }
            if (type == "text") o["text"] = (w.Str("text") ?? "") is var text && text.Length > 4000 ? text[..4000] : w.Str("text");
            // an infographic's numbers: what of its report each reads (a callout whose text types a number is refused)
            if (Infographic.Is(type)) Infographic.Clean(w, o, type);
            list.Add(o);
        }
        return list;
    }

    private static JsonArray GlobalFilters(JsonNode? filters) =>
        new((filters as JsonArray ?? []).OfType<JsonObject>().Take(10).Select(f => (JsonNode?)f.DeepClone()).ToArray());

    public async Task<Guid> CreateDashboard(UserContext who, DashboardInput input, CancellationToken ct)
    {
        var title = Title(input.Title);
        var kind = input.Kind == "infographic" ? "infographic" : "dashboard";
        var layout = Widgets(input.Layout);
        var settings = Infographic.Settings(input.Settings as JsonObject);
        // its numbers come from its reports: what is typed on it holds none of its own
        Infographic.CheckTyped(kind == "infographic", title, input.Description, settings, layout);
        var ws = await Workspace(who, input.WorkspaceId, ct);
        var id = Uuid7.New();
        await db.Tx(async (c, tx) =>
        {
            var sid = await securables.Create(tx, "dashboard", ws.SecurableId, title, who.Id, ws.Id, ct: ct);
            await c.ExecuteAsync(tx.Cmd("""
                insert into rpt.dashboards (id, workspace_id, securable_id, title, description, kind, layout, filters, settings, created_by)
                values (@id, @ws, @sid, @title, @desc, @kind, @layout, @filters, @settings, @by)
                """, new
            {
                id, ws = ws.Id, sid, title, desc = input.Description, kind,
                layout = new Jsonb(layout), filters = new Jsonb(GlobalFilters(input.Filters)), settings = new Jsonb(settings), by = who.Id,
            }, ct));
            await audit.Write(who, "dashboard.created", "dashboard", id.ToString(), new { title }, ws.Id, tx, ct);
        }, ct);
        access.InvalidateSecurables();
        return id;
    }

    public async Task UpdateDashboard(UserContext who, Guid id, DashboardInput input, CancellationToken ct)
    {
        var (d, _) = await DashboardFor(who, id, Perm.ManageReports, ct);
        var title = Title(input.Title);
        var kind = input.Kind == "infographic" ? "infographic" : input.Kind == "dashboard" ? "dashboard" : d.Kind;
        var layout = input.Layout is null ? d.Layout : Widgets(input.Layout);
        var settings = input.Settings is JsonObject sent ? Infographic.Settings(sent) : d.Settings;
        // as it will be (a page turned into an infographic: what it already has too)
        Infographic.CheckTyped(kind == "infographic", title, input.Description, settings, layout);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                update rpt.dashboards set title = @title, description = @desc, kind = @kind, layout = @layout, filters = @filters, settings = @settings, updated_at = now()
                where id = @id
                """, new
            {
                id, title, desc = input.Description, kind,
                layout = new Jsonb(layout), filters = new Jsonb(input.Filters is null ? d.Filters : GlobalFilters(input.Filters)),
                settings = new Jsonb(settings),
            }, ct));
            if (title != d.Title) await securables.Rename(tx, d.SecurableId, title, ct);
            await audit.Write(who, "dashboard.updated", "dashboard", id.ToString(), new { title }, d.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task DeleteDashboard(UserContext who, Guid id, CancellationToken ct)
    {
        var (d, _) = await DashboardFor(who, id, Perm.ManageReports, ct);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("update rpt.dashboards set deleted_at = now() where id = @id", new { id }, ct));
            await c.ExecuteAsync(tx.Cmd("update rpt.schedules set enabled = false where dashboard_id = @id", new { id }, ct));
            await audit.Write(who, "dashboard.deleted", "dashboard", id.ToString(), new { d.Title }, d.WorkspaceId, tx, ct);
        }, ct);
    }

    public async Task<List<object>> ListDashboards(UserContext who, Guid? workspaceId, CancellationToken ct)
    {
        var rows = await db.Query<DashboardRow>($"""
            select {DashboardCols} from rpt.dashboards where deleted_at is null and (@ws::uuid is null or workspace_id = @ws) order by updated_at desc, id desc limit 500
            """, new { ws = workspaceId }, ct);
        var result = new List<object>();
        foreach (var d in rows)
        {
            var p = await access.Effective(who, d.SecurableId, ct);
            if (!p.Has(Perm.ViewReports) && !p.Has(Perm.ManageReports)) continue;
            result.Add(new { d.Id, d.WorkspaceId, d.SecurableId, d.Title, d.Description, d.Kind, widgets = d.Layout.Count, d.UpdatedAt, permissions = Perms.Codes(p) });
        }
        return result;
    }

    // ------------------------------------------------------------------------------------------ run with global filters
    /// <summary>
    /// A dashboard's filters with the viewer's run-time choices on top (same field → the viewer's value). The viewer's time
    /// range replaces the stored one; «همهٔ زمان‌ها» (preset <c>all</c>, or a range with nothing in it) is no dashboard range
    /// at all, so every widget keeps its own report's range. Without a run-time range the stored one applies.
    /// </summary>
    public static (TimeRangeSpec? Time, JsonArray Filters) DashboardFilters(DashboardRow dash, RunInput? input)
    {
        var time = input?.TimeRange ?? dash.Filters.OfType<JsonObject>().FirstOrDefault(f => f.Str("type") == "time")?["value"]?.Deserialize<TimeRangeSpec>(Json.Options);
        if (time is not null && (time.Preset == "all" || (time.Preset is null && time.Last is null && time.From is null && time.To is null && time.JalaliYear is null)))
            time = null;
        var byField = new Dictionary<string, JsonObject>();
        foreach (var f in dash.Filters.OfType<JsonObject>().Where(f => f.Str("field") is not null)) byField[f.Str("field")!] = (JsonObject)f.DeepClone();
        foreach (var f in (input?.Filters as JsonArray ?? []).OfType<JsonObject>().Where(f => f.Str("field") is not null)) byField[f.Str("field")!] = (JsonObject)f.DeepClone();
        return (time, new JsonArray(byField.Values.Select(v => (JsonNode)v).ToArray()));
    }

    /// <summary>A spec with dashboard/run-time filters applied: the time range replaces the report's, conditions are ANDed
    /// on fields the dataset has (@unit, @person and @process name the dataset's unit/person/process field).</summary>
    public static QuerySpec Apply(QuerySpec spec, DatasetDef ds, TimeRangeSpec? time, JsonNode? filters, List<string> warnings)
    {
        var s = spec.Clone();
        if (time is not null && (time.Preset is not null || time.Last is not null || time.From is not null || time.To is not null || time.JalaliYear is not null))
        {
            var field = s.TimeRange?.Field ?? ds.DefaultTime;
            if (ds.Field(field)?.IsTime == true)
                s.TimeRange = new TimeRangeSpec
                {
                    Field = field == ds.DefaultTime ? null : field, Preset = time.Preset, Last = time.Last, Unit = time.Unit, From = time.From, To = time.To,
                    JalaliYear = time.JalaliYear, JalaliMonth = time.JalaliMonth, JalaliQuarter = time.JalaliQuarter,
                };
            if (Periods.Resolve(s.TimeRange, DateTime.UtcNow) is null) s.Compare = null;
        }
        var extra = new JsonArray();
        foreach (var f in Leaves(filters))
        {
            var key = f.Str("field");
            key = key switch { "@unit" => ds.UnitField, "@person" => ds.MeField, "@process" => ds.Field("process") is null ? null : "process", _ => key };
            if (key is null || ds.Field(key) is not { Filterable: true } field) { warnings.Add($"فیلتر «{f.Str("label") ?? f.Str("field")}» روی «{ds.Label}» اعمال نشد."); continue; }
            var copy = (JsonObject)f.DeepClone();
            copy["field"] = key;
            copy.Remove("label");
            if (copy["value"] is null && copy.Str("op") is "eq" or "in") continue; // empty global filter = no filter
            // a dashboard's «برابر» on a list field reads «شامل»; an operator the field cannot take is not applied
            if (QueryCompiler.FitToField(field, copy) is not { } fitted) { warnings.Add($"فیلتر «{f.Str("label") ?? f.Str("field")}» روی «{ds.Label}» اعمال نشد."); continue; }
            extra.Add(fitted);
        }
        if (extra.Count > 0)
        {
            if (s.Filters is not null) extra.Add(s.Filters.DeepClone());
            s.Filters = new JsonObject { ["all"] = extra };
        }
        return s;
    }

    private static IEnumerable<JsonObject> Leaves(JsonNode? c)
    {
        switch (c)
        {
            case JsonArray a:
                foreach (var x in a) foreach (var l in Leaves(x)) yield return l;
                break;
            case JsonObject o when o["all"] is JsonArray all:
                foreach (var x in all) foreach (var l in Leaves(x)) yield return l;
                break;
            case JsonObject o when o.ContainsKey("field"):
                yield return o;
                break;
        }
    }

    // ------------------------------------------------------------------------------------------ schedules
    public async Task<List<ScheduleRow>> Schedules(Guid? reportId, Guid? dashboardId, CancellationToken ct) =>
        (await db.Query<ScheduleRow>("""
            select id, report_id, dashboard_id, schedule, recipients, format, attach, enabled, last_run_at, next_run_at, title, last_status, last_error, created_by, created_at
            from rpt.schedules where (report_id = @r or dashboard_id = @d) order by created_at, id
            """, new { r = reportId, d = dashboardId }, ct)).ToList();

    public Task<ScheduleRow?> Schedule(Guid id, CancellationToken ct) =>
        db.One<ScheduleRow>("""
            select id, report_id, dashboard_id, schedule, recipients, format, attach, enabled, last_run_at, next_run_at, title, last_status, last_error, created_by, created_at
            from rpt.schedules where id = @id
            """, new { id }, ct);

    private static (JsonObject Schedule, JsonArray Recipients) CheckSchedule(ScheduleInput input)
    {
        var schedule = input.Schedule as JsonObject ?? throw ApiException.BadRequest("زمان‌بندی لازم است.");
        ScheduleCalc.Read(schedule);
        var recipients = ReportRecipients.Check(input.Recipients);
        if (recipients.Count == 0) throw ApiException.Validation(new Dictionary<string, string[]> { ["recipients"] = ["دست‌کم یک گیرنده لازم است."] });
        return (schedule, recipients);
    }

    /// <summary>The file a delivery sends: an Excel workbook (the default) or a PDF (ReportPdf).</summary>
    public static string ScheduleFormat(string? format) => format switch
    {
        null or "" or "xlsx" => "xlsx",
        "pdf" => "pdf",
        _ => throw ApiException.Validation(new Dictionary<string, string[]> { ["format"] = ["قالب فایل ارسالی اکسل یا PDF است."] }),
    };

    public async Task<Guid> CreateSchedule(UserContext who, Guid? reportId, Guid? dashboardId, ScheduleInput input, CancellationToken ct)
    {
        Guid? ws;
        if (reportId is { } rid) ws = (await ReportFor(who, rid, Perm.ManageReports, ct)).Report.WorkspaceId;
        else ws = (await DashboardFor(who, dashboardId!.Value, Perm.ManageReports, ct)).Dashboard.WorkspaceId;
        var (schedule, recipients) = CheckSchedule(input);
        var format = ScheduleFormat(input.Format);
        var id = Uuid7.New();
        var next = ScheduleCalc.Next(schedule, DateTime.UtcNow);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into rpt.schedules (id, report_id, dashboard_id, schedule, recipients, format, enabled, next_run_at, title, created_by, attach)
                values (@id, @rid, @did, @schedule, @recipients, @format, @enabled, @next, @title, @by, @attach)
                """, new { id, rid = reportId, did = dashboardId, schedule = new Jsonb(schedule), recipients = new Jsonb(recipients), format, enabled = input.Enabled ?? true, next, title = input.Title, by = who.Id, attach = input.Attach ?? false }, ct));
            if (input.Enabled ?? true) await EnqueueRun(id, next, tx, ct);
            await audit.Write(who, "report.schedule_created", reportId is null ? "dashboard" : "report", (reportId ?? dashboardId).ToString(),
                new { schedule = id, when = ScheduleCalc.Describe(schedule), recipients = recipients.Count, format, attach = input.Attach ?? false }, ws, tx, ct);
        }, ct);
        return id;
    }

    public async Task<ScheduleRow> ScheduleFor(UserContext who, Guid id, CancellationToken ct)
    {
        var s = await Schedule(id, ct) ?? throw ApiException.NotFound("زمان‌بندی پیدا نشد.");
        if (s.ReportId is { } rid) await ReportFor(who, rid, Perm.ManageReports, ct);
        else if (s.DashboardId is { } did) await DashboardFor(who, did, Perm.ManageReports, ct);
        return s;
    }

    public async Task UpdateSchedule(UserContext who, Guid id, ScheduleInput input, CancellationToken ct)
    {
        await ScheduleFor(who, id, ct);
        var (schedule, recipients) = CheckSchedule(input);
        var format = ScheduleFormat(input.Format);
        var next = ScheduleCalc.Next(schedule, DateTime.UtcNow);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                update rpt.schedules set schedule = @schedule, recipients = @recipients, format = @format, enabled = @enabled, next_run_at = @next, title = @title, attach = @attach where id = @id
                """, new { id, schedule = new Jsonb(schedule), recipients = new Jsonb(recipients), format, enabled = input.Enabled ?? true, next, title = input.Title, attach = input.Attach ?? false }, ct));
            if (input.Enabled ?? true) await EnqueueRun(id, next, tx, ct);
            await audit.Write(who, "report.schedule_updated", "schedule", id.ToString(), new { when = ScheduleCalc.Describe(schedule), enabled = input.Enabled ?? true, format, attach = input.Attach ?? false }, null, tx, ct);
        }, ct);
    }

    public async Task DeleteSchedule(UserContext who, Guid id, CancellationToken ct)
    {
        await ScheduleFor(who, id, ct);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("delete from rpt.schedules where id = @id", new { id }, ct));
            await audit.Write(who, "report.schedule_deleted", "schedule", id.ToString(), null, null, tx, ct);
        }, ct);
    }

    /// <summary>A schedule's run: at its time, or now for the <paramref name="person"/> who asks for it (admitted against the
    /// backlog caps: 429 queue_full past them).</summary>
    public Task EnqueueRun(Guid scheduleId, DateTime runAt, NpgsqlTransaction? tx, CancellationToken ct, bool now = false, Guid? person = null) =>
        queue.Enqueue(Lanes.Reports, ScheduleRunJob.KindName, new { scheduleId, runAt = now ? (DateTime?)null : runAt },
            new EnqueueOptions(RunAt: now ? null : runAt, OwnerId: person, Admit: person is not null,
                DedupeKey: now ? $"rpt-schedule:{scheduleId}:now" : RunKey(scheduleId, runAt), MaxAttempts: 3), tx, ct);

    private static string RunKey(Guid scheduleId, DateTime runAt) => $"rpt-schedule:{scheduleId}:{runAt.Ticks.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>Whether the schedule's time is the one of a run (or as good as: a time read back from a payload).</summary>
    internal static bool SameTime(DateTime? next, DateTime runAt) => next is { } at && Math.Abs((at - runAt).TotalSeconds) <= 60;

    internal const string GivenUp = "ساخت یا ارسال این گزارش پس از چند بار تلاش ناتمام ماند؛ علت در «صف کارها» آمده است.";

    /// <summary>A delivery is over: the schedule says how it went and, if its time is still this run's (<paramref name="runAt"/>),
    /// goes on to its next one. It has another when somebody saved it meanwhile, or when this run is the retry of one that was
    /// given up; and a run someone asked for (no time of its own) moves nothing.</summary>
    internal Task Ended(Guid scheduleId, DateTime? runAt, string status, string? error, CancellationToken ct) => db.Tx(async (c, tx) =>
    {
        var s = await c.QueryFirstOrDefaultAsync<ScheduleRow>(tx.Cmd("select id, schedule, enabled, next_run_at from rpt.schedules where id = @scheduleId for update", new { scheduleId }, ct));
        if (s is null) return;
        var moves = runAt is { } at && (s.NextRunAt is null || SameTime(s.NextRunAt, at));
        // (the time of a run cancelled before it came is not the next one again)
        var after = moves && runAt > DateTime.UtcNow ? runAt.Value : DateTime.UtcNow;
        var next = moves || s.NextRunAt is null ? ScheduleCalc.Next(s.Schedule, after) : s.NextRunAt.Value;
        await c.ExecuteAsync(tx.Cmd("update rpt.schedules set last_run_at = now(), last_status = @status, last_error = @error, next_run_at = @next where id = @scheduleId",
            new { scheduleId, status, error, next }, ct));
        if (moves && s.Enabled) await EnqueueRun(scheduleId, next, tx, ct);
    }, ct);

    /// <summary>Whether the run of this time was given up without a word to its schedule: cancelled in the queue, or dead because
    /// the server ended under each of its attempts (one that fails for good says so itself). The schedule then goes on to its next
    /// time: queued anew, the run would begin again with its first recipient, against whoever cancelled it. Retried in the
    /// queue, it still goes on from where it was.</summary>
    internal async Task<bool> PassedOver(Guid scheduleId, DateTime runAt, CancellationToken ct)
    {
        var (job, status) = await db.One<(Guid, string?)>("""
            select id, status from core.jobs where kind = @kind and dedupe_key = @key order by created_at desc, id desc limit 1
            """, new { kind = ScheduleRunJob.KindName, key = RunKey(scheduleId, runAt) }, ct);
        if (status is not ("cancelled" or "dead" or "failed")) return false;
        await db.Exec("update core.jobs set payload = payload || @begun where id = @job", new { job, begun = new Jsonb(new JsonObject { [ScheduleRunJob.Begun] = true }) }, ct);
        await Ended(scheduleId, runAt, status == "cancelled" ? "skipped" : "failed", status == "cancelled" ? "این نوبت در «صف کارها» لغو شد." : GivenUp, ct);
        return true;
    }
}

/// <summary>Downloads of files delivered by scheduled reports: the person they were sent to may read them.</summary>
public sealed class ReportBlobAccess(Db db) : IBlobAccess
{
    public async Task<bool> CanRead(UserContext who, Guid blobId, CancellationToken ct) =>
        who.User is { } u && await db.Scalar<bool>("""
            select exists (select 1 from core.notifications n where n.user_id = @uid and n.kind = 'report.scheduled' and n.data->>'blobId' = @blob)
            """, new { uid = u.Id, blob = blobId.ToString() }, ct);
}

/// <summary>
/// Runs one scheduled delivery (lane reports): for every recipient (users, members of groups and units) the report
/// or dashboard runs <b>as that person</b> — their own row security —, becomes an Excel file and arrives as a
/// notification: in-app, and by email through the notify lane (<c>NotificationDeliverJob</c>) with the totals and the
/// deterministic narrative of their own result (<see cref="Narrative.Summary"/>), a link to the file and — when the schedule
/// chose it and the administrator's policy allows (link only, or attachments up to a size) — the file attached. A delivered
/// file is an export: recipients need the same rights as for «خروجی اکسل» (export on the report or dashboard and on each
/// sheet's data), and every delivery is audited as one. Then the next run is queued. Recipients are served in the order of
/// their ids over as many runs as it takes (<see cref="Turn"/>), and the last one served is kept with what they got
/// (<see cref="JobContext.Keep"/>): a run that fails, is cut by its time limit or ends with the server sends nobody the
/// file again, nor does a retry of the job. Once begun (<see cref="Begun"/>) a delivery goes on to its last recipient though
/// the schedule has another time by then: somebody saved it, or it went on without this one.
/// </summary>
public sealed class ScheduleRunJob(Db db, ReportStore store, ReportEngine engine, AccessService access, BlobStore blobs,
    Notifier notifier, AuditService audit, SettingsService settings, ILogger<ScheduleRunJob> log) : IJobHandler
{
    public const string KindName = "reports.schedule.run";
    public string Kind => KindName;
    public string Lane => Lanes.Reports;

    /// <summary>In the payload: the delivery has begun.</summary>
    internal const string Begun = "begun";

    /// <summary>The interactive export's rule on a saved report or dashboard (ReportFor/DashboardFor with ExportData).</summary>
    private static bool MayExport(Perm p) => (p.Has(Perm.ViewReports) || p.Has(Perm.ManageReports)) && p.Has(Perm.ExportData);

    /// <summary>How long a run begins further recipients' files (a run has a limit, and the lane others who wait).</summary>
    internal TimeSpan Turn { get; set; } = TimeSpan.FromMinutes(1);

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var id = job.Get<Guid>("scheduleId");
        var runAt = job.Get<DateTime?>("runAt");
        var s = await store.Schedule(id, ct);
        if (s is null) return JobOutcome.Done(new JsonObject { ["skipped"] = "deleted" });
        var begun = job.Get(Begun, false);
        // the run of a time the schedule no longer has is superseded by another run
        if (runAt is { } at && (!s.Enabled || !begun && !ReportStore.SameTime(s.NextRunAt, at))) return JobOutcome.Done(new JsonObject { ["skipped"] = "stale" });
        try
        {
            if (runAt is not null && !begun) await db.Tx((_, tx) => job.Keep(tx, new JsonObject { [Begun] = true }), ct);
            return await Deliver(job, s, runAt, ct);
        }
        catch (Exception e) when (job.LastAttempt && (e is not OperationCanceledException || job.OutOfTime))
        {
            // given up: the schedule says so and goes on to its next time (left due, it would be queued anew every quarter of
            // an hour); the job is recorded as dead with the error, and its retry serves whoever is left
            await store.Ended(id, runAt, "failed", ReportStore.GivenUp, CancellationToken.None);
            throw;
        }
        finally { await notifier.Flush(); } // whoever was served sees it at once, also when the run failed after them
    }

    private async Task<JobOutcome> Deliver(JobContext job, ScheduleRow s, DateTime? runAt, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var title = s.Title;
        string link;
        Guid? workspaceId;
        // the schedule's file: an Excel workbook, or the same sheets as a PDF — the file each recipient would take themselves
        var pdf = s.Format == "pdf";
        Func<UserContext, Task<Delivered?>> build;
        if (s.ReportId is { } rid)
        {
            var report = await store.Report(rid, ct);
            if (report is null) return await Finish(s, "skipped", "گزارش حذف شده است.", runAt, ct);
            title ??= report.Title;
            link = $"/reports/{rid}";
            workspaceId = report.WorkspaceId;
            build = async who =>
            {
                if (!MayExport(await access.Effective(who, report.SecurableId, ct))) return null;
                var sc = engine.Context(who);
                var (ds, scope) = await engine.Resolve(sc, report.Query.Dataset, ct);
                if (!scope.CanExport) return null;
                var result = await engine.Run(sc, report.Query, ct, chart: report.Chart ?? "table");
                var facts = Narrative.Facts(result, report.Query);
                // described like the interactive export: what is measured, the period and the filters
                var sheet = new ExportSheet(report.Title, result, NlService.Describe(ds, report.Query), Narrative.Text(facts),
                    pdf ? ChartAdvisor.Drawn(report.Chart, report.Query, result) : report.Chart, ChartColors.Of(report.Visual));
                return new Delivered([sheet], report.Title, null, 1);
            };
        }
        else if (s.DashboardId is { } did)
        {
            var dash = await store.Dashboard(did, ct);
            if (dash is null) return await Finish(s, "skipped", "داشبورد حذف شده است.", runAt, ct);
            title ??= dash.Title;
            link = $"/dashboards/{did}";
            workspaceId = dash.WorkspaceId;
            build = async who =>
            {
                if (!MayExport(await access.Effective(who, dash.SecurableId, ct))) return null;
                // as its own export or PDF makes it for them: the dashboard's filters, its text blocks and KPI tiles in a PDF
                var (sheets, reports) = await store.DashboardSheets(who, dash, null, pdf, ct);
                // nothing for them in it (no text block, nothing they may read): nothing sent
                return sheets.All(x => x.Chart is ReportPdf.UnavailableChart or ReportPdf.FailedChart) ? null
                    : new Delivered(sheets, dash.Title, dash.Description, reports);
            };
        }
        else return JobOutcome.Done();

        var users = await ReportRecipients.Expand(db, s.Recipients, ct);
        // where the run before this one stopped, and what was done until then
        var after = job.Get<Guid?>("after");
        var sent = job.Get("sent", 0);
        var skipped = job.Get("skipped", 0);
        var here = 0;
        PdfBrand? brand = null;
        foreach (var u in users)
        {
            if (after is { } last && u.Id.CompareTo(last) <= 0) continue;
            if (here++ > 0 && clock.Elapsed > Turn)
            {
                (job.Payload["after"], job.Payload["sent"], job.Payload["skipped"]) = (after, sent, skipped);
                return JobOutcome.Continue(TimeSpan.Zero, job.Payload);
            }
            var who = UserContext.For(new SessionUser(u.Id, u.Username, u.DisplayName, u.OrgUnitId, u.IsSystemAdmin, true, false, "schedule"));
            try
            {
                var built = await build(who);
                if (built is null)
                {
                    skipped++;
                    after = u.Id;
                    continue;
                }
                var bytes = pdf
                    ? ReportPdf.Document(new ReportPdfHeader(built.Name, brand ??= await PdfBrand.Load(settings, blobs, ct), u.DisplayName, built.Subtitle), built.Sheets)
                    : ExcelExport.Workbook(built.Sheets, u.DisplayName);
                var (jy, jm, jd) = Jalali.Parts(DateTime.UtcNow);
                var fileName = $"{built.Name} {jy:0000}-{jm:00}-{jd:00}.{(pdf ? "pdf" : "xlsx")}";
                await using var stream = new MemoryStream(bytes);
                var blob = await blobs.Save(stream, fileName, pdf ? ReportPdf.ContentType : ExcelExport.ContentType, u.Id, ct);
                var rows = built.Sheets.Sum(x => x.Result.Rows.Count);
                await db.Tx(async (_, tx) =>
                {
                    // the email says what each result holds (a dashboard's text blocks and widgets that did not run are in its PDF, not results)
                    await notifier.Add(tx, new NotificationInput(u.Id, "report.scheduled", $"گزارش زمان‌بندی‌شده: {title}",
                        $"{PersianText.ToPersianDigits(rows.ToString(CultureInfo.InvariantCulture))} ردیف · {ScheduleCalc.Describe(s.Schedule)}",
                        $"{link}?file={blob.Id}",
                        new
                        {
                            blobId = blob.Id, fileName, reportId = s.ReportId, dashboardId = s.DashboardId, attachments = new[] { new { blobId = blob.Id, name = fileName } },
                            attachToEmail = s.Attach, summary = Narrative.Summary(built.Sheets.Where(ReportPdf.IsResult)),
                        }), ct);
                    // the recipient received the data as a file: the same audit as their own export
                    await audit.Write(who, s.ReportId is not null ? "report.exported" : "dashboard.exported", s.ReportId is not null ? "report" : "dashboard",
                        (s.ReportId ?? s.DashboardId).ToString(), new { title, rows, sheets = built.Reports, schedule = s.Id, file = blob.Id, format = pdf ? "pdf" : "xlsx" }, workspaceId, tx, ct);
                    await job.Keep(tx, new JsonObject { ["after"] = u.Id, ["sent"] = sent + 1, ["skipped"] = skipped });
                }, ct);
                sent++;
                after = u.Id;
            }
            catch (ApiException e)
            {
                skipped++;
                after = u.Id;
                log.LogInformation("scheduled report {Schedule} skipped for {User}: {Message}", s.Id, u.Id, e.Message);
            }
        }
        return await Finish(s, sent > 0 || users.Count == 0 ? "ok" : "failed",
            sent == 0 && users.Count > 0 ? "هیچ گیرنده‌ای دسترسی مشاهده و «خروجی و چاپ» این گزارش را نداشت."
            : skipped > 0 ? $"{Periods.Fa(skipped)} گیرنده دسترسی مشاهده یا «خروجی و چاپ» این گزارش را نداشت." : null, runAt, ct,
            new JsonObject { ["sent"] = sent, ["skipped"] = skipped });
    }

    private async Task<JobOutcome> Finish(ScheduleRow s, string status, string? error, DateTime? runAt, CancellationToken ct, JsonObject? result = null)
    {
        await store.Ended(s.Id, runAt, status, error, ct);
        return JobOutcome.Done(result ?? new JsonObject { ["status"] = status });
    }

    /// <summary>One recipient's file: its sheets (a dashboard's text blocks among them in a PDF), its name and subtitle, and how
    /// many reports it holds (what the audit counts, as the interactive export's).</summary>
    private sealed record Delivered(List<ExportSheet> Sheets, string Name, string? Subtitle, int Reports);
}

/// <summary>Whom a scheduled delivery or a data alert goes to: people, the members of groups (and of the groups nested in them)
/// and of units — active accounts only.</summary>
public static class ReportRecipients
{
    public const int MaxEntries = 200;
    public const int MaxPeople = 500;

    public sealed record Recipient(Guid Id, string Username, string DisplayName, Guid? OrgUnitId, bool IsSystemAdmin);

    /// <summary>The recipients as entered: users, groups and units by id (with the name shown), at most 200; anything else is dropped.</summary>
    public static JsonArray Check(JsonNode? input)
    {
        var recipients = new JsonArray();
        foreach (var r in (input as JsonArray ?? []).OfType<JsonObject>().Take(MaxEntries))
        {
            var type = r.Str("type");
            if (type is not ("user" or "group" or "org_unit") || !Guid.TryParse(r.Str("id"), out var rid)) continue;
            recipients.Add(new JsonObject { ["type"] = type, ["id"] = rid.ToString(), ["name"] = r.Str("name") });
        }
        return recipients;
    }

    /// <summary>The people they name, at most 500.</summary>
    public static async Task<List<Recipient>> Expand(Db db, JsonArray recipients, CancellationToken ct)
    {
        Guid[] Ids(string type) => recipients.OfType<JsonObject>().Where(r => r.Str("type") == type)
            .Select(r => Guid.TryParse(r.Str("id"), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToArray();
        return (await db.Query<Recipient>("""
            with recursive g(id) as (select unnest(@groups::uuid[]) union select gg.child_id from iam.group_groups gg join g on gg.parent_id = g.id)
            select u.id, u.username::text as username, u.display_name, u.org_unit_id, u.is_system_admin from iam.users u
            where u.deleted_at is null and u.status = 'active'
              and (u.id = any(@users) or u.org_unit_id = any(@units)
                   or u.id in (select gm.user_id from iam.group_members gm where gm.group_id in (select id from g) and (gm.expires_at is null or gm.expires_at > now())))
            order by u.id
            limit @max
            """, new { users = Ids("user"), groups = Ids("group"), units = Ids("org_unit"), max = MaxPeople }, ct)).ToList();
    }
}

/// <summary>Safety net (every 15 minutes): schedules and due data alerts whose job went missing are queued again; a schedule whose
/// run was given up goes on to its next time (<see cref="ReportStore.PassedOver"/>) — however far off that time was: looked at only
/// when it comes, a run cancelled weeks before would be gone from the queue's history, and be queued again.</summary>
public sealed class ScheduleTickJob(Db db, ReportStore store, AlertStore alerts) : IJobHandler
{
    public const string KindName = "reports.schedules.tick";
    public string Kind => KindName;
    public string Lane => Lanes.Reports;

    public async Task<JobOutcome> Handle(JobContext job, CancellationToken ct)
    {
        var due = await db.Query<(Guid Id, DateTime NextRunAt)>("""
            select s.id, s.next_run_at from rpt.schedules s
            where s.enabled and s.next_run_at is not null
              -- (the run of this time, as ReportStore.SameTime tells it: one left of a time the schedule had before delivers nothing)
              and not exists (select 1 from core.jobs j where j.kind = 'reports.schedule.run' and j.status in ('queued', 'running') and j.payload->>'scheduleId' = s.id::text
                                and abs(extract(epoch from core.try_timestamptz(j.payload->>'runAt') - s.next_run_at)) <= 60)
            order by s.next_run_at, s.id
            limit 200
            """, ct: ct);
        var n = 0;
        foreach (var (id, next) in due)
        {
            if (await store.PassedOver(id, next, ct)) continue;
            await store.EnqueueRun(id, next, null, ct);
            n++;
        }
        var checks = await db.Query<(Guid Id, DateTime NextCheckAt)>("""
            select a.id, a.next_check_at from rpt.alerts a
            where a.enabled and a.next_check_at is not null and a.next_check_at < now() + interval '1 hour'
              and not exists (select 1 from core.jobs j where j.kind = 'reports.alert.check' and j.status in ('queued', 'running') and j.payload->>'alertId' = a.id::text)
            order by a.next_check_at, a.id
            limit 200
            """, ct: ct);
        var m = 0;
        foreach (var (id, next) in checks) { await alerts.Enqueue(id, next, null, ct); m++; }
        return JobOutcome.Done(new JsonObject { ["queued"] = n, ["alerts"] = m });
    }
}
