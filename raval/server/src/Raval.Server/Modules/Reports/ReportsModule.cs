using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Forms;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Pdf;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Core.Storage;

namespace Raval.Modules.Reports;

/// <summary>A spec to run; <c>Rql</c> optionally narrows it (AND-ed with the filters, its ORDER BY becomes the sort). A list is read a
/// page at a time: from row <c>Offset</c>, <c>PageSize</c> rows (<see cref="ListPage"/>).</summary>
public sealed record QueryRequest(JsonNode? Spec, string? Rql = null, int? Offset = null, int? PageSize = null);
public sealed record NlRequest(string? Question, string? Dataset, bool? Ai);
public sealed record NarrativeRequest(JsonNode? Spec, string? Title, bool? Polish);
/// <summary>A result to take away; its PDF draws the colours the visual on the screen gives (<c>Visual</c>: its
/// <c>colors</c> and <c>categoryColors</c>).</summary>
public sealed record ExportRequest(JsonNode? Spec, string? Title, JsonNode? Visual = null);
/// <summary>A saved report's PDF as the screen draws it: its chart, and the colours of the visual on the screen (saved or
/// not; none: its saved ones).</summary>
public sealed record ReportPdfRequest(string? Chart, JsonNode? Visual = null);
/// <summary>The rows behind a report (a drilled group's): the spec whose filters, RQL and period they meet.</summary>
public sealed record DrillRequest(JsonNode? Spec);
/// <summary>A print (the browser's print or PDF) or an image (PNG) of what the person sees: an ad-hoc result (<c>Spec</c>), a saved
/// report, a dashboard or one of its widgets (<c>WidgetId</c>).</summary>
public sealed record PrintRequest(string? Format, JsonNode? Spec = null, string? Title = null, string? WidgetId = null);

/// <summary>
/// Smart report builder («گزارش‌ساز هوشمند»): semantic catalogue, spec queries, Persian questions, narratives,
/// Excel export, saved reports, dashboards/infographics and scheduled deliveries.
/// </summary>
public sealed class ReportsModule : IModule
{
    public int Order => 70;
    public string Name => "reports";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<Catalog>();
        services.AddSingleton<IFormChanges>(sp => sp.GetRequiredService<Catalog>());
        services.AddSingleton<ReportCache>();
        services.AddSingleton<ReportEngine>();
        services.AddScoped<NlService>();
        services.AddScoped<DrillService>();
        services.AddScoped<ReportStore>();
        services.AddScoped<AlertStore>();
        services.AddScoped<IBlobAccess, ReportBlobAccess>();
        services.AddJobHandler<ScheduleRunJob>();
        services.AddJobHandler<AlertCheckJob>();
        services.AddJobHandler<ScheduleTickJob>();
        services.AddRecurringJob(ScheduleTickJob.KindName, Lanes.Reports, TimeSpan.FromMinutes(15));
    }

    /// <summary>What the web shows for a result: the (normalised) spec, how it reads, rows, chart and narrative, and whether it may
    /// leave the screen (<paramref name="canExport"/>: Excel, print and image, by the rule of the Excel file it would be).</summary>
    public static object Present(DatasetDef ds, QuerySpec spec, QueryResult result, bool canExport, NarrativeResult? narrative = null, object? extra = null)
    {
        var facts = narrative?.Facts ?? Narrative.Facts(result, spec);
        return new
        {
            spec, understood = NlService.Describe(ds, spec), result, chart = ChartAdvisor.Recommend(spec, result),
            narrative = narrative ?? new NarrativeResult(facts, Narrative.Text(facts), false, null), extra, canExport,
        };
    }

    /// <summary>The kind of a print or image: «print» (the browser's print or PDF) or «png».</summary>
    private static string OutputFormat(string? format) =>
        format is "print" or "png" ? format : throw ApiException.BadRequest("نوع خروجی (چاپ یا تصویر) شناخته نیست.", "bad_format");

    /// <summary>Whether a spec reads a field that is sensitive on some rows — its own flag, or (forms) an older version's, whose
    /// records keep it sensitive (<see cref="Scope.Secret"/>) — in a dimension, a measure, a condition choosing rows (a filter, a
    /// measure's own, <see cref="QueryCompiler.ConditionFields"/>) or its time range (a filter on its field): nothing of such a
    /// report goes to a model.</summary>
    private static bool UsesSensitive(DatasetDef ds, QuerySpec spec, Scope scope)
    {
        bool Secret(string? key) => ds.Field(key) is { } f && scope.Secret(f);
        return spec.Dimensions.Any(d => Secret(d.Field)) || spec.Measures.Any(m => Secret(m.Field)) || QueryCompiler.ConditionFields(spec).Any(Secret)
            || spec.TimeRange is { } range && Secret(range.Field ?? ds.DefaultTime);
    }

    private static QuerySpec Spec(JsonNode? n)
    {
        try { return QuerySpec.From(n) ?? throw ApiException.BadRequest("تعریف گزارش لازم است.", "no_spec"); }
        catch (JsonException) { throw ApiException.BadRequest("قالب تعریف گزارش درست نیست.", "bad_spec"); }
    }

    private static string FileName(string title) => BlobStore.SafeName($"{title} {Jalali.Format(DateTime.UtcNow).Replace('/', '-')}.xlsx");

    /// <summary>Rows of a list a dashboard widget shows (its report's page lists the rest).</summary>
    public const int WidgetRows = 10;

    /// <summary>The page of a list a screen reads (none for any other result).</summary>
    private static ListPage? Page(QuerySpec spec, int? offset, int? size) => spec.IsList ? ListPage.Of(offset, size) : null;

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.Group("/reports", "reports");

        g.MapGet("/catalog", async (UserContext who, ReportEngine engine, Catalog catalog, CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            var visible = await catalog.Visible(sc, ct);
            return Results.Ok(new
            {
                datasets = visible.Select(v => Catalog.Describe(v.Dataset, v.Scope)),
                examples = NlService.Examples(visible.Select(v => v.Dataset).ToList()),
                aggregations = Aggregations.All.Select(a => new { key = a, label = Aggregations.Name(a) }),
                buckets = Buckets.All.Select(b => new { key = b, label = Buckets.Name(b) }),
                charts = ChartAdvisor.Types.Select(c => new { key = c, label = ChartAdvisor.Name(c) }),
            });
        });

        g.MapGet("/values", async (string dataset, string field, string? q, UserContext who, ReportEngine engine, CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            var (ds, scope) = await engine.Resolve(sc, dataset, ct);
            var f = ds.Field(field) ?? throw ApiException.NotFound("فیلد پیدا نشد.");
            var term = PersianText.Normalize(q ?? "");
            if (QueryCompiler.Masked(f, scope) || !f.Filterable || f.IsTime || f.IsNumeric) return Results.Ok(Array.Empty<object>());
            if (f.Options is { Count: > 0 } && f.Type != FieldType.Multi)
                return Results.Ok(f.Options.Where(o => term.Length == 0 || PersianText.Normalize(o.Label).Contains(term)).Select(o => new { o.Value, o.Label }));
            var spec = new QuerySpec { Dataset = ds.Key, Dimensions = [new DimensionSpec { Field = f.Key }], Measures = [new MeasureSpec { Agg = "count" }], Limit = 300 };
            var r = await engine.Run(sc, spec, ct);
            // a field withheld from some rows (a form's case columns) shows them its mask: no value to pick
            var withheld = r.Columns.Count > 0 && r.Columns[0].Withheld;
            return Results.Ok(r.Rows.Where(x => x["d0"] is not null && !(withheld && ReportEngine.IsMask(x["d0"]!.ToString())))
                .Select(x => new { value = x["d0"]!.ToString(), label = x["d0Label"]?.ToString(), count = x["m0"]?.GetValue<long>() })
                .Where(x => term.Length == 0 || PersianText.Normalize(x.label).Contains(term)).Take(100));
        });

        g.MapPost("/query", async (QueryRequest req, UserContext who, ReportEngine engine, CancellationToken ct) =>
        {
            var spec = Spec(req.Spec);
            var sc = engine.Context(who);
            var (ds, scope) = await engine.Resolve(sc, spec.Dataset, ct);
            if (!string.IsNullOrWhiteSpace(req.Rql)) spec = await RqlFilter.Apply(spec, ds, scope, req.Rql, sc, ct);
            var result = await engine.Run(sc, spec, ct, page: Page(spec, req.Offset, req.PageSize));
            return Results.Ok(Present(ds, spec, result, scope.CanExport));
        }).RequireRateLimiting(HeavyWork.Reports);

        // where a report's rows (a clicked group's) are listed: the form's records list or the cases list with the same rows said in
        // its RQL — that list's own row security —, else the report's own list
        g.MapPost("/drill-through", async (DrillRequest req, UserContext who, DrillService drill, CancellationToken ct) =>
            Results.Ok(await drill.Through(who, Spec(req.Spec), ct)));

        g.MapPost("/nl", async (NlRequest req, UserContext who, ReportEngine engine, NlService nl, CancellationToken ct) =>
            Results.Ok(await nl.Ask(engine.Context(who), req.Question, req.Dataset, req.Ai ?? true, ct))).RequireRateLimiting(HeavyWork.Reports);

        g.MapPost("/narrative", async (NarrativeRequest req, UserContext who, ReportEngine engine, IAiGateway ai, SettingsService settings, CancellationToken ct) =>
        {
            var spec = Spec(req.Spec);
            var sc = engine.Context(who);
            var (ds, scope) = await engine.Resolve(sc, spec.Dataset, ct);
            // facts only: drawn as nothing (no pivot's subtotals); of a list, how many rows it has
            var result = await engine.Run(sc, spec, ct, chart: "table", page: spec.IsList ? new ListPage(0, 1) : null);
            var facts = Narrative.Facts(result, spec);
            var s = await settings.Get<ReportSettings>(ct);
            if (req.Polish == false || !s.AiNarrative || !ai.IsAvailable(AiCapability.Chat))
                return Results.Ok(new NarrativeResult(facts, Narrative.Text(facts), false, req.Polish == false ? null : "بازنویسی با هوش مصنوعی در دسترس نیست."));
            // the RQL text's conditions count too (on a sensitive field, nothing of the report goes to the model)
            if (UsesSensitive(ds, await ReportEngine.WithRql(sc, spec, ds, scope, ct), scope))
                return Results.Ok(new NarrativeResult(facts, Narrative.Text(facts), false, "گزارش فیلد محرمانه دارد؛ متن با هوش مصنوعی بازنویسی نشد."));
            // rows a model may not be given (documents of a library whose AI is not open to the person): the facts go to the
            // model only when the rows a model may read give the same facts, so nothing of those rows reaches it
            if (ds.AiScoped && !Narrative.Same(Narrative.Facts(await engine.Run(engine.AiContext(sc), spec, ct, chart: "table"), spec), facts))
                return Results.Ok(new NarrativeResult(facts, Narrative.Text(facts), false,
                    "گزارش اسنادی از کتابخانه‌هایی دارد که هوش مصنوعی آن‌ها برای شما باز نیست؛ متن با هوش مصنوعی بازنویسی نشد."));
            return Results.Ok(await Narrative.Polish(ai, new AiCaller(who.User?.Id, "reports.narrative", AiPriority.Standard), req.Title ?? NlService.Describe(ds, spec), facts, ct));
        }).RequireRateLimiting(HeavyWork.Reports);

        g.MapPost("/export", async (ExportRequest req, UserContext who, ReportEngine engine, AuditService audit, CancellationToken ct) =>
        {
            var spec = Spec(req.Spec);
            var sc = engine.Context(who);
            var (ds, scope) = await engine.Resolve(sc, spec.Dataset, ct);
            if (!scope.CanExport) throw ApiException.Forbidden(ReportStore.NoExport);
            // the file is drawn as the spec's chart: a pivot's layout, else a table
            var result = await engine.Run(sc, spec, ct, chart: spec.Chart ?? "table");
            var title = string.IsNullOrWhiteSpace(req.Title) ? NlService.Describe(ds, spec) : PersianText.Clean(req.Title);
            var bytes = ExcelExport.Workbook([new ExportSheet(title, result, NlService.Describe(ds, spec), Narrative.Text(Narrative.Facts(result, spec)), spec.Chart)], who.DisplayName);
            await audit.Write(who, "report.exported", "dataset", ds.Key, new { title, rows = result.Rows.Count, spec = spec.ToJson() }, ds.WorkspaceId, ct: ct);
            return Results.File(bytes, ExcelExport.ContentType, FileName(title));
        }).RequireRateLimiting(HeavyWork.Files);

        // the same file as PDF, made on the server (ReportPdf): its chart, rows and summary; the Excel file's right and audit
        g.MapPost("/pdf", async (ExportRequest req, UserContext who, ReportEngine engine, AuditService audit, SettingsService settings, BlobStore blobs,
            CancellationToken ct) =>
        {
            var spec = Spec(req.Spec);
            var sc = engine.Context(who);
            var (ds, scope) = await engine.Resolve(sc, spec.Dataset, ct);
            if (!scope.CanExport) throw ApiException.Forbidden(ReportStore.NoExport);
            var result = await engine.Run(sc, spec, ct, chart: spec.Chart ?? "table");
            var title = string.IsNullOrWhiteSpace(req.Title) ? NlService.Describe(ds, spec) : PersianText.Clean(req.Title);
            var sheet = new ExportSheet(title, result, NlService.Describe(ds, spec), Narrative.Text(Narrative.Facts(result, spec)), ChartAdvisor.Drawn(spec.Chart, spec, result),
                Visuals.ColorsOf(req.Visual));
            var bytes = ReportPdf.Document(new ReportPdfHeader(title, await PdfBrand.Load(settings, blobs, ct), who.DisplayName), [sheet]);
            await audit.Write(who, "report.exported", "dataset", ds.Key, new { format = "pdf", title, rows = result.Rows.Count, spec = spec.ToJson() }, ds.WorkspaceId, ct: ct);
            return Results.File(bytes, ReportPdf.ContentType, ReportPdf.FileName(title));
        }).RequireRateLimiting(HeavyWork.Files);

        // prints and images: the browser prints a report or saves its image only once the server has allowed it — by the rule of its
        // Excel file — and audited it
        g.MapPost("/printed", async (PrintRequest req, UserContext who, ReportEngine engine, AuditService audit, CancellationToken ct) =>
        {
            var format = OutputFormat(req.Format);
            var spec = Spec(req.Spec);
            var sc = engine.Context(who);
            var (ds, scope) = await engine.Resolve(sc, spec.Dataset, ct);
            if (!scope.CanExport) throw ApiException.Forbidden(ReportStore.NoExport);
            QueryCompiler.Validate(ds, await ReportEngine.WithRql(sc, spec, ds, scope, ct), scope, int.MaxValue);
            var title = string.IsNullOrWhiteSpace(req.Title) ? NlService.Describe(ds, spec) : PersianText.Clean(req.Title);
            if (title.Length > 200) title = title[..200];
            await audit.Write(who, "report.printed", "dataset", ds.Key, new { format, title, spec = spec.ToJson() }, ds.WorkspaceId, ct: ct);
            return Results.Ok(new { ok = true });
        });

        g.MapGet("/questions", async (UserContext who, Db db, CancellationToken ct) =>
            Results.Ok(await db.Rows("""
                select question, max(dataset) as dataset, max(created_at) as created_at from rpt.questions
                where user_id = @u and source <> 'failed' group by question order by max(created_at) desc limit 12
                """, new { u = who.Id }, ct)));

        // ---- saved reports
        g.MapGet("/", async (Guid? workspaceId, string? q, UserContext who, ReportStore store, CancellationToken ct) =>
            Results.Ok(await store.ListReports(who, workspaceId, q, ct)));

        g.MapPost("/", async (ReportInput input, UserContext who, ReportStore store, CancellationToken ct) =>
            Results.Ok(new { id = await store.CreateReport(who, input, ct) }));

        g.MapGet("/{id:guid}", async (Guid id, UserContext who, ReportStore store, ReportEngine engine, Catalog catalog, CancellationToken ct) =>
        {
            var (r, p) = await store.ReportFor(who, id, Perm.ViewReports, ct);
            var ds = await catalog.Get(r.Query.Dataset, ct);
            return Results.Ok(new
            {
                // the values' colours come with a run, as the viewer's result has them (Visuals.ForResult)
                r.Id, r.WorkspaceId, r.SecurableId, r.Title, r.Description, spec = r.Spec, visual = Visuals.WithoutValueColors(r.Visual), r.Source, r.Prompt,
                r.CreatedAt, r.UpdatedAt,
                datasetLabel = ds?.Label, understood = ds is null ? null : NlService.Describe(ds, r.Query), permissions = Perms.Codes(p),
            });
        });

        g.MapPut("/{id:guid}", async (Guid id, ReportInput input, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.UpdateReport(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapDelete("/{id:guid}", async (Guid id, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.DeleteReport(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/{id:guid}/run", async (Guid id, RunInput? input, UserContext who, ReportStore store, ReportEngine engine, CancellationToken ct) =>
        {
            var (r, p) = await store.ReportFor(who, id, Perm.ViewReports, ct);
            var sc = engine.Context(who);
            var (ds, scope) = await engine.Resolve(sc, r.Query.Dataset, ct);
            var warnings = new List<string>();
            var spec = ReportStore.Apply(r.Query, ds, input?.TimeRange, input?.Filters, warnings);
            // drawn as saved, or as the screen draws it (`chart`: a pivot's subtotals for a report switched to one); a list's page
            var result = await engine.Run(sc, spec, ct, chart: input?.Chart ?? r.Chart, page: Page(spec, input?.Offset, input?.PageSize));
            result.Warnings.AddRange(warnings);
            return Results.Ok(Present(ds, spec, result, ReportStore.MayExport(p, scope), extra: new { r.Id, r.Title, visual = Visuals.ForResult(r.Visual, result) }));
        }).RequireRateLimiting(HeavyWork.Reports);

        // ?chart=: as it is drawn on the screen (a pivot keeps its layout), else as it was saved
        g.MapGet("/{id:guid}/export", async (Guid id, string? chart, UserContext who, ReportStore store, ReportEngine engine, AuditService audit, CancellationToken ct) =>
        {
            var (r, sc, ds) = await store.ReportForExport(who, id, ct);
            var drawn = chart is not null && ChartAdvisor.Types.Contains(chart) ? chart : r.Chart;
            var result = await engine.Run(sc, r.Query, ct, chart: drawn ?? "table");
            var bytes = ExcelExport.Workbook([new ExportSheet(r.Title, result, NlService.Describe(ds, r.Query), Narrative.Text(Narrative.Facts(result, r.Query)), drawn)], who.DisplayName);
            await audit.Write(who, "report.exported", "report", id.ToString(), new { r.Title, rows = result.Rows.Count }, r.WorkspaceId, ct: ct);
            return Results.File(bytes, ExcelExport.ContentType, FileName(r.Title));
        }).RequireRateLimiting(HeavyWork.Files);

        // ?chart= (or the body's chart and visual): as it is drawn on the screen, its colours too, else as it was saved
        async Task<IResult> ReportPdfFile(Guid id, string? chart, JsonNode? visual, UserContext who, ReportStore store, ReportEngine engine, AuditService audit,
            SettingsService settings, BlobStore blobs, CancellationToken ct)
        {
            var colors = visual is null ? null : Visuals.ColorsOf(visual);
            var (r, sc, ds) = await store.ReportForExport(who, id, ct);
            var wanted = chart is not null && ChartAdvisor.Types.Contains(chart) ? chart : r.Chart;
            var result = await engine.Run(sc, r.Query, ct, chart: wanted ?? "table");
            var sheet = new ExportSheet(r.Title, result, NlService.Describe(ds, r.Query), Narrative.Text(Narrative.Facts(result, r.Query)), ChartAdvisor.Drawn(wanted, r.Query, result),
                colors ?? ChartColors.Of(r.Visual));
            var bytes = ReportPdf.Document(new ReportPdfHeader(r.Title, await PdfBrand.Load(settings, blobs, ct), who.DisplayName), [sheet]);
            await audit.Write(who, "report.exported", "report", id.ToString(), new { format = "pdf", r.Title, rows = result.Rows.Count }, r.WorkspaceId, ct: ct);
            return Results.File(bytes, ReportPdf.ContentType, ReportPdf.FileName(r.Title));
        }
        g.MapGet("/{id:guid}/pdf", (Guid id, string? chart, UserContext who, ReportStore store, ReportEngine engine, AuditService audit, SettingsService settings,
            BlobStore blobs, CancellationToken ct) => ReportPdfFile(id, chart, null, who, store, engine, audit, settings, blobs, ct)).RequireRateLimiting(HeavyWork.Files);
        g.MapPost("/{id:guid}/pdf", (Guid id, ReportPdfRequest? req, UserContext who, ReportStore store, ReportEngine engine, AuditService audit, SettingsService settings,
            BlobStore blobs, CancellationToken ct) => ReportPdfFile(id, req?.Chart, req?.Visual, who, store, engine, audit, settings, blobs, ct)).RequireRateLimiting(HeavyWork.Files);

        g.MapPost("/{id:guid}/printed", async (Guid id, PrintRequest req, UserContext who, ReportStore store, AuditService audit, CancellationToken ct) =>
        {
            var format = OutputFormat(req.Format);
            var (r, _, _) = await store.ReportForExport(who, id, ct);
            await audit.Write(who, "report.printed", "report", id.ToString(), new { format, r.Title }, r.WorkspaceId, ct: ct);
            return Results.Ok(new { ok = true });
        });

        // ---- schedules
        g.MapGet("/{id:guid}/schedules", async (Guid id, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.ReportFor(who, id, Perm.ManageReports, ct);
            return Results.Ok((await store.Schedules(id, null, ct)).Select(DescribeSchedule));
        });
        g.MapPost("/{id:guid}/schedules", async (Guid id, ScheduleInput input, UserContext who, ReportStore store, CancellationToken ct) =>
            Results.Ok(new { id = await store.CreateSchedule(who, id, null, input, ct) }));
        g.MapPut("/schedules/{sid:guid}", async (Guid sid, ScheduleInput input, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.UpdateSchedule(who, sid, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/schedules/{sid:guid}", async (Guid sid, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.DeleteSchedule(who, sid, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/schedules/{sid:guid}/run", async (Guid sid, UserContext who, ReportStore store, AuditService audit, CancellationToken ct) =>
        {
            var s = await store.ScheduleFor(who, sid, ct);
            await store.EnqueueRun(s.Id, DateTime.UtcNow, null, ct, now: true, person: who.Id);
            await audit.Write(who, "report.schedule_run", "schedule", sid.ToString(), ct: ct);
            return Results.Ok(new { ok = true });
        });

        // ---- data alerts: a measure crossing a value or changing sharply, checked as each recipient
        g.MapGet("/{id:guid}/alerts", async (Guid id, UserContext who, AlertStore alerts, CancellationToken ct) =>
            Results.Ok(await alerts.List(who, id, ct)));
        g.MapPost("/{id:guid}/alerts", async (Guid id, AlertInput input, UserContext who, AlertStore alerts, CancellationToken ct) =>
            Results.Ok(new { id = await alerts.Create(who, id, input, ct) }));
        g.MapPut("/alerts/{aid:guid}", async (Guid aid, AlertInput input, UserContext who, AlertStore alerts, CancellationToken ct) =>
        {
            await alerts.Update(who, aid, input, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapDelete("/alerts/{aid:guid}", async (Guid aid, UserContext who, AlertStore alerts, CancellationToken ct) =>
        {
            await alerts.Delete(who, aid, ct);
            return Results.Ok(new { ok = true });
        });
        g.MapPost("/alerts/{aid:guid}/check", async (Guid aid, UserContext who, AlertStore alerts, CancellationToken ct) =>
        {
            await alerts.CheckNow(who, aid, ct);
            return Results.Ok(new { ok = true });
        });

        // ---- dashboards
        var d = api.Group("/dashboards", "dashboards");
        d.MapGet("/", async (Guid? workspaceId, UserContext who, ReportStore store, CancellationToken ct) =>
            Results.Ok(await store.ListDashboards(who, workspaceId, ct)));
        d.MapPost("/", async (DashboardInput input, UserContext who, ReportStore store, CancellationToken ct) =>
            Results.Ok(new { id = await store.CreateDashboard(who, input, ct) }));
        d.MapGet("/{id:guid}", async (Guid id, UserContext who, ReportStore store, ReportEngine engine, AccessService access, CancellationToken ct) =>
        {
            var (dash, p) = await store.DashboardFor(who, id, Perm.ViewReports, ct);
            var reports = new List<object>();
            var sc = engine.Context(who);
            foreach (var w in dash.Layout.OfType<JsonObject>())
                if (Guid.TryParse(w.Str("reportId"), out var rid) && await store.Report(rid, ct) is { } r)
                {
                    var rp = await access.Effective(who, r.SecurableId, ct);
                    if (!rp.Has(Perm.ViewReports)) continue;
                    // a report whose data the viewer cannot read is not described to them; the values' colours come with a run
                    try { await engine.Resolve(sc, r.Query.Dataset, ct); }
                    catch (ApiException) { continue; }
                    reports.Add(new { r.Id, r.Title, visual = Visuals.WithoutValueColors(r.Visual), dataset = r.Query.Dataset });
                }
            return Results.Ok(new
            {
                dash.Id, dash.WorkspaceId, dash.SecurableId, dash.Title, dash.Description, dash.Kind, layout = dash.Layout, filters = dash.Filters, settings = dash.Settings,
                dash.UpdatedAt, reports, permissions = Perms.Codes(p),
            });
        });
        d.MapPut("/{id:guid}", async (Guid id, DashboardInput input, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.UpdateDashboard(who, id, input, ct);
            return Results.Ok(new { ok = true });
        });
        d.MapDelete("/{id:guid}", async (Guid id, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.DeleteDashboard(who, id, ct);
            return Results.Ok(new { ok = true });
        });
        d.MapPost("/{id:guid}/run", async (Guid id, RunInput? input, UserContext who, ReportStore store, ReportEngine engine, CancellationToken ct) =>
        {
            var (dash, dp) = await store.DashboardFor(who, id, Perm.ViewReports, ct);
            var sc = engine.Context(who);
            var (time, filters) = Globals(dash, input);
            var widgets = new List<object>();
            var mayChange = dp.Has(Perm.ManageReports);
            foreach (var w in dash.Layout.OfType<JsonObject>())
            {
                var wid = w.Str("id");
                if (w.Str("type") == "text") { widgets.Add(new { id = wid, ok = true }); continue; }
                if (!Guid.TryParse(w.Str("reportId"), out var rid)) continue;
                try
                {
                    // a report or data the viewer may not read is refused (403, 404); a widget broken for everyone is 410
                    var (r, ds, scope) = await store.WidgetData(who, sc, rid, mayChange, ct);
                    var warnings = new List<string>();
                    var spec = ReportStore.Apply(r.Query, ds, time, filters, warnings);
                    // drawn as the widget draws it: its own chart, else its report's (a KPI widget as tiles, an infographic's
                    // numbers as theirs: its groups and their total); a list's first rows
                    var result = await engine.Run(sc, spec, ct, chart: w.Str("type") == "kpi" || Infographic.Is(w.Str("type")) ? "kpi" : w.Str("chart") ?? r.Chart,
                        page: spec.IsList ? new ListPage(0, WidgetRows) : null);
                    result.Warnings.AddRange(warnings);
                    // exactly when the dashboard's Excel file holds this widget's sheet
                    var output = Present(ds, spec, result, ReportStore.MayExport(dp, scope));
                    widgets.Add(new { id = wid, ok = true, report = new { r.Id, r.Title, visual = Visuals.ForResult(r.Visual, result) }, output });
                }
                catch (ApiException e) { widgets.Add(new { id = wid, ok = false, error = e.Message, status = e.Status, code = e.Code }); }
            }
            return Results.Ok(new { id, widgets, timeRange = time, canExport = dp.Has(Perm.ExportData) });
        }).RequireRateLimiting(HeavyWork.Reports);
        // the Excel file of a dashboard as the viewer sees it: the same run-time period and unit as /run (POST), or the stored
        // filters as the dashboard opens (GET)
        async Task<IResult> ExportDashboard(Guid id, RunInput? input, UserContext who, ReportStore store, AuditService audit, CancellationToken ct)
        {
            var dash = await store.DashboardForExport(who, id, ct);
            var (time, filters) = Globals(dash, input);
            var (sheets, _) = await store.DashboardSheets(who, dash, input, pdf: false, ct);
            var bytes = ExcelExport.Workbook(sheets, who.DisplayName);
            await audit.Write(who, "dashboard.exported", "dashboard", id.ToString(), new { dash.Title, sheets = sheets.Count, timeRange = time, filters }, dash.WorkspaceId, ct: ct);
            return Results.File(bytes, ExcelExport.ContentType, FileName(dash.Title));
        }
        d.MapGet("/{id:guid}/export", (Guid id, UserContext who, ReportStore store, AuditService audit, CancellationToken ct) =>
            ExportDashboard(id, null, who, store, audit, ct)).RequireRateLimiting(HeavyWork.Files);
        d.MapPost("/{id:guid}/export", (Guid id, RunInput? input, UserContext who, ReportStore store, AuditService audit, CancellationToken ct) =>
            ExportDashboard(id, input, who, store, audit, ct)).RequireRateLimiting(HeavyWork.Files);

        // the dashboard as PDF, as the viewer sees it: the same period and unit and the same widgets as its Excel file (each drawn
        // as on the screen), with its text blocks in their places
        async Task<IResult> DashboardPdf(Guid id, RunInput? input, UserContext who, ReportStore store, AuditService audit, SettingsService settings, BlobStore blobs,
            CancellationToken ct)
        {
            var dash = await store.DashboardForExport(who, id, ct);
            var (time, filters) = Globals(dash, input);
            var (sheets, reports) = await store.DashboardSheets(who, dash, input, pdf: true, ct);
            var bytes = ReportPdf.Document(new ReportPdfHeader(dash.Title, await PdfBrand.Load(settings, blobs, ct), who.DisplayName, dash.Description), sheets);
            await audit.Write(who, "dashboard.exported", "dashboard", id.ToString(), new { format = "pdf", dash.Title, sheets = reports, timeRange = time, filters },
                dash.WorkspaceId, ct: ct);
            return Results.File(bytes, ReportPdf.ContentType, ReportPdf.FileName(dash.Title));
        }
        d.MapGet("/{id:guid}/pdf", (Guid id, UserContext who, ReportStore store, AuditService audit, SettingsService settings, BlobStore blobs, CancellationToken ct) =>
            DashboardPdf(id, null, who, store, audit, settings, blobs, ct)).RequireRateLimiting(HeavyWork.Files);
        d.MapPost("/{id:guid}/pdf", (Guid id, RunInput? input, UserContext who, ReportStore store, AuditService audit, SettingsService settings, BlobStore blobs,
            CancellationToken ct) => DashboardPdf(id, input, who, store, audit, settings, blobs, ct)).RequireRateLimiting(HeavyWork.Files);
        d.MapPost("/{id:guid}/printed", async (Guid id, PrintRequest req, UserContext who, ReportStore store, ReportEngine engine, AuditService audit,
            CancellationToken ct) =>
        {
            var format = OutputFormat(req.Format);
            var dash = await store.DashboardForExport(who, id, ct);
            // one widget's image: a sheet of the dashboard's Excel file (its report readable, its data exportable)
            if (req.WidgetId is { } wid) await store.ExportableWidget(who, engine.Context(who), dash, wid, ct);
            await audit.Write(who, "dashboard.printed", "dashboard", id.ToString(), new { format, dash.Title, widget = req.WidgetId }, dash.WorkspaceId, ct: ct);
            return Results.Ok(new { ok = true });
        });
        d.MapGet("/{id:guid}/schedules", async (Guid id, UserContext who, ReportStore store, CancellationToken ct) =>
        {
            await store.DashboardFor(who, id, Perm.ManageReports, ct);
            return Results.Ok((await store.Schedules(null, id, ct)).Select(DescribeSchedule));
        });
        d.MapPost("/{id:guid}/schedules", async (Guid id, ScheduleInput input, UserContext who, ReportStore store, CancellationToken ct) =>
            Results.Ok(new { id = await store.CreateSchedule(who, null, id, input, ct) }));
    }

    private static object DescribeSchedule(ScheduleRow s)
    {
        string when;
        try { when = ScheduleCalc.Describe(s.Schedule); } catch (ApiException) { when = "نامعتبر"; }
        return new { s.Id, s.ReportId, s.DashboardId, s.Schedule, s.Recipients, s.Format, s.Attach, s.Enabled, s.LastRunAt, s.NextRunAt, s.Title, s.LastStatus, s.LastError, when };
    }

    private static (TimeRangeSpec? Time, JsonArray Filters) Globals(DashboardRow dash, RunInput? input) => ReportStore.DashboardFilters(dash, input);
}
