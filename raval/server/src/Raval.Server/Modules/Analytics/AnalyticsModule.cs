using System.Text.Json.Nodes;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Api;
using Raval.Modules.Reports;

namespace Raval.Modules.Analytics;

/// <summary>
/// Analytics on the platform's real data (no model needed): process mining, forecasts with intervals, SLA-breach
/// risk (also the tag on the process module's kartable and task page, <see cref="ITaskRisks"/>, and the notice to a holder
/// and their manager the first time a task turns high-risk, <see cref="SlaRiskAlertJob"/>), workload and assignment
/// suggestions, anomalies and the daily insights.
/// </summary>
public sealed class AnalyticsModule : IModule
{
    public int Order => 75;
    public string Name => "analytics";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddScoped<AnalyticsService>();
        services.AddScoped<InsightStore>();
        services.AddScoped<ITaskRisks, AnalyticsTaskRisks>();
        services.AddJobHandler<SlaRiskAlertJob>();
        services.AddRecurringJob(SlaRiskAlertJob.KindName, Lanes.Reports, TimeSpan.FromMinutes(15));
        services.AddJobHandler<InsightsJob>();
        services.AddDailyJob(InsightsJob.KindName, Lanes.Reports, async sp =>
        {
            var s = await sp.GetRequiredService<SettingsService>().Get<ReportSettings>();
            return s.InsightsEnabled ? s.InsightsAt : null;
        }, priority: -1);
    }

    private static Period PeriodOf(string? preset, string? from, string? to, DateTime now, string fallback = "last_90_days") =>
        Periods.Resolve(new TimeRangeSpec { Preset = from is null && to is null ? preset ?? fallback : "custom", From = from, To = to }, now)
        ?? Periods.Resolve(new TimeRangeSpec { Preset = fallback }, now)!;

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.Group("/analytics", "analytics");

        g.MapGet("/processes", async (UserContext who, ReportEngine engine, AnalyticsService analytics, CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            return Results.Ok((await analytics.Processes(sc, ct)).Select(p => new { p.Id, p.Key, p.Name, p.CurrentVersion }));
        });

        g.MapGet("/processes/{id:guid}/mining", async (Guid id, string? preset, string? from, string? to, UserContext who, ReportEngine engine,
            AnalyticsService analytics, CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            var p = await analytics.ProcessFor(sc, id, ct);
            var period = PeriodOf(preset, from, to, sc.NowUtc);
            var (m, truncated, versions) = await analytics.Mine(sc, id, period, ct);
            var people = await engine.Names(FieldType.User, m.PeopleHandovers.SelectMany(h => new[] { h.From, h.To }).Select(x => x.ToString()), ct);
            var units = await engine.Names(FieldType.Unit, m.UnitHandovers.SelectMany(h => new[] { h.From, h.To })
                .Concat(m.SlowUnits.Select(s => s.Unit)).Select(x => x.ToString()), ct);
            string N(Dictionary<string, string> map, Guid gid) => map.GetValueOrDefault(gid.ToString().ToLowerInvariant(), "—");
            return Results.Ok(new
            {
                process = new { p.Id, p.Name, p.Key }, period = PeriodInfo.Of(period), truncated, versions,
                m.Summary, m.Nodes, m.Edges, m.Variants, m.Rework, m.Bottlenecks, m.Conformance,
                slowUnits = m.SlowUnits.Select(s => new { s.Activity, s.ActivityName, s.Unit, unitName = N(units, s.Unit), s.Count, s.MeanHours, s.Ratio }),
                peopleHandovers = m.PeopleHandovers.Select(h => new { h.From, h.To, fromName = N(people, h.From), toName = N(people, h.To), h.Count }),
                unitHandovers = m.UnitHandovers.Select(h => new { h.From, h.To, fromName = N(units, h.From), toName = N(units, h.To), h.Count }),
            });
        });

        g.MapGet("/forecast", async (string? metric, string? grain, Guid? processId, int? horizon, UserContext who, ReportEngine engine, AnalyticsService analytics,
            CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            if (processId is { } pid) await analytics.ProcessFor(sc, pid, ct);
            return Results.Ok(await analytics.Forecast(sc, metric ?? "cases", grain ?? "day", processId, horizon, ct));
        });

        g.MapGet("/sla-risk", async (string? taskIds, UserContext who, ReportEngine engine, AnalyticsService analytics, CancellationToken ct) =>
        {
            var ids = (taskIds ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => Guid.TryParse(x, out var gid) ? gid : Guid.Empty).Where(x => x != Guid.Empty).Distinct().ToList();
            if (ids.Count > 500) throw ApiException.BadRequest("حداکثر ۵۰۰ کار در هر درخواست.");
            return Results.Ok(await analytics.SlaRisk(engine.Context(who), ids, ct));
        });

        g.MapGet("/sla-risk/open", async (Guid? processId, int? limit, UserContext who, ReportEngine engine, AnalyticsService analytics, CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            if (processId is { } pid) await analytics.ProcessFor(sc, pid, ct);
            return Results.Ok(await analytics.OpenRisks(sc, processId, limit ?? 100, ct));
        });

        g.MapGet("/workload", async (Guid? processId, UserContext who, ReportEngine engine, AnalyticsService analytics, CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            if (processId is { } pid) await analytics.ProcessFor(sc, pid, ct);
            return Results.Ok(await analytics.Workload(sc, processId, ct));
        });

        g.MapGet("/assign-suggestions", async (Guid taskId, UserContext who, ReportEngine engine, AnalyticsService analytics, CancellationToken ct) =>
            Results.Ok(await analytics.Suggestions(engine.Context(who), taskId, ct)));

        g.MapGet("/anomalies", async (Guid? processId, int? days, UserContext who, ReportEngine engine, AnalyticsService analytics, CancellationToken ct) =>
        {
            var sc = engine.Context(who);
            if (processId is { } pid) await analytics.ProcessFor(sc, pid, ct);
            return Results.Ok((await analytics.Anomalies(sc, processId, days ?? 30, ct)).Select(AnalyticsService.Describe));
        });

        g.MapGet("/insights", async (int? limit, Guid? processId, string? kind, UserContext who, InsightStore store, CancellationToken ct) =>
            Results.Ok(await store.Read(who, Math.Clamp(limit ?? 20, 1, 200), processId, kind, ct)));

        g.MapPost("/insights/{id:guid}/dismiss", async (Guid id, UserContext who, InsightStore store, CancellationToken ct) =>
        {
            await store.Dismiss(who, id, ct);
            return Results.Ok(new { ok = true });
        });

        g.MapPost("/insights/run", async (UserContext who, AccessService access, JobQueue queue, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            var id = await queue.Enqueue(Lanes.Reports, InsightsJob.KindName, new JsonObject { ["force"] = true }, new EnqueueOptions(DedupeKey: "insights-now"), ct: ct);
            return Results.Ok(new { jobId = id });
        });
    }
}
