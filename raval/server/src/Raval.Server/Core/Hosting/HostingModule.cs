using Raval.App;
using Raval.Core.Data;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Settings;

namespace Raval.Core.Hosting;

public sealed record ProbeCheck(string Key, string Status, string Message);

/// <summary>
/// Readiness (<c>/api/health/ready</c>) for load balancers and monitoring: PostgreSQL answers, the service is not
/// stopping and the data folder's disk is not full decide it (503 otherwise); the queue's lag is reported beside them
/// (a lane that does not move is a warning, never a reason to take the server out of service). The answer is reused
/// for 2 seconds.
/// </summary>
public sealed class ReadinessProbe(DatabaseProbe probe, Db db, RavalOptions options, SettingsService settings, IHostApplicationLifetime lifetime)
{
    private readonly Lock _sync = new();
    private (DateTime At, IReadOnlyList<ProbeCheck> Checks)? _last;

    public async Task<IReadOnlyList<ProbeCheck>> Check(CancellationToken ct)
    {
        lock (_sync)
            if (_last is { } l && DateTime.UtcNow - l.At < TimeSpan.FromSeconds(2) && !lifetime.ApplicationStopping.IsCancellationRequested) return l.Checks;
        var checks = new List<ProbeCheck>();
        if (lifetime.ApplicationStopping.IsCancellationRequested)
            checks.Add(new("service", HealthRules.Critical, "سرویس در حال توقف است."));
        var database = await probe.Check(ct);
        checks.Add(database.Up
            ? new("database", HealthRules.Ok, $"پایگاه داده در {PersianText.FormatNumber((decimal)database.LatencyMs, 1)} میلی‌ثانیه پاسخ داد.")
            : new("database", HealthRules.Critical, "پایگاه داده در دسترس نیست."));
        MonitoringSettings s;
        try { s = database.Up ? await settings.Get<MonitoringSettings>(ct) : new MonitoringSettings(); }
        catch (Exception e) when (DbErrors.Transient(e)) { s = new MonitoringSettings(); }
        if (HealthRules.Volume(options.DataDir) is { } v)
        {
            var status = HealthRules.Disk(v.Free, v.Total, s);
            checks.Add(new("disk", status, status == HealthRules.Ok ? "فضای دیسک داده‌ها کافی است."
                : $"فضای آزاد دیسک داده‌ها کم است ({PersianText.FormatNumber((decimal)Math.Round(v.Free / 1073741824.0, 1), 1)} گیگابایت)."));
        }
        if (database.Up)
        {
            try
            {
                var lanes = await db.Query<(string Lane, double Oldest)>("""
                    select lane, extract(epoch from now() - min(run_at))::float8
                    from core.jobs where status = 'queued' and run_at <= now() group by lane
                    """, ct: ct);
                var stuck = lanes.Where(l => HealthRules.QueueWait(l.Oldest, s) != HealthRules.Ok).OrderByDescending(l => l.Oldest).ToList();
                checks.Add(stuck.Count == 0
                    ? new("queue", HealthRules.Ok, "صف کارها پیش می‌رود.")
                    : new("queue", HealthRules.Warning, "این خط‌های صف پیش نمی‌روند: " + string.Join("، ",
                        stuck.Select(l => $"{l.Lane} ({PersianText.ToPersianDigits(((int)(l.Oldest / 60)).ToString())} دقیقه)"))));
            }
            catch (Exception e) when (DbErrors.Transient(e)) { checks.Add(new("queue", HealthRules.Warning, "وضعیت صف خوانده نشد.")); }
        }
        lock (_sync) _last = (DateTime.UtcNow, checks);
        return checks;
    }

    /// <summary>Ready unless a check that decides it is critical (the queue never decides it).</summary>
    public static bool Ready(IEnumerable<ProbeCheck> checks) => !checks.Any(c => c.Key != "queue" && c.Status == HealthRules.Critical);
}

/// <summary>
/// The probes monitoring systems (Zabbix, PRTG, SCOM, a load balancer) poll without signing in:
/// <list type="bullet">
/// <item><c>GET /api/health</c>: the process answers and PostgreSQL answers it — 200 <c>{ok: true, version, database: "up"}</c>,
/// or 503 with <c>database: "down"</c> while the database is down;</item>
/// <item><c>GET /api/health/ready</c>: whether the server can take traffic (<see cref="ReadinessProbe"/>), 200 or 503 with the
/// checks.</item>
/// </list>
/// Both are left on plain HTTP when HTTPS is on (no redirect) and are answered before any session check. The metrics
/// for Prometheus are <c>/api/admin/metrics</c> (signed in, «سلامت سامانه»).
/// </summary>
public sealed class HostingModule : IModule
{
    public int Order => 0;
    public string Name => "hosting";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddSingleton<DatabaseProbe>();
        services.AddSingleton<ReadinessProbe>();
        // the server-side limits of database statements follow the settings section «database» (Core/Data/DbLimits.cs)
        services.AddSingleton<DbLimitsRefresher>();
        services.AddHostedService(sp => sp.GetRequiredService<DbLimitsRefresher>());
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        api.MapGet("/health", async (DatabaseProbe probe, CancellationToken ct) =>
        {
            var r = await probe.Check(ct);
            return r.Up
                ? Results.Ok(new { ok = true, version = AppInfo.Version, database = "up", latencyMs = r.LatencyMs })
                : Results.Json(new { ok = false, version = AppInfo.Version, database = "down", title = "پایگاه داده در دسترس نیست." }, statusCode: 503);
        }).AllowAnonymous();

        api.MapGet("/health/ready", async (ReadinessProbe readiness, CancellationToken ct) =>
        {
            var checks = await readiness.Check(ct);
            var ready = ReadinessProbe.Ready(checks);
            return Results.Json(new { ready, status = HealthRules.Worst(checks.Select(c => c.Status)), version = AppInfo.Version, checks },
                statusCode: ready ? 200 : 503);
        }).AllowAnonymous();
    }
}
