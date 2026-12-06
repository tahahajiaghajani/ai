using Dapper;
using Npgsql;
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
/// (a lane that does not move is a warning, never a reason to take the server out of service). One check runs at a
/// time, its answer reused for 2 seconds, and what it reads from the database (the monitoring settings, the queue) it
/// reads on a connection of its own outside the pool (<see cref="DatabaseProbe.Connection"/>) within
/// <see cref="Budget"/>: a server whose pooled connections are all busy with requests is busy, not out of service, and
/// still answers before a load balancer gives up on the probe.
/// </summary>
public sealed class ReadinessProbe(DatabaseProbe probe, Db db, RavalOptions options, SettingsService settings, IHostApplicationLifetime lifetime)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(2);
    /// <summary>How long the reads of the database may take together (beside the probe of <see cref="DatabaseProbe"/>).</summary>
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(3);
    private readonly Lock _sync = new();
    private (DateTime At, IReadOnlyList<ProbeCheck> Checks)? _last;
    private Task<IReadOnlyList<ProbeCheck>>? _running;

    public async Task<IReadOnlyList<ProbeCheck>> Check(CancellationToken ct)
    {
        Task<IReadOnlyList<ProbeCheck>> running;
        lock (_sync)
            running = _last is { } l && DateTime.UtcNow - l.At < Fresh ? Task.FromResult(l.Checks) : _running ??= Run();
        var checks = await running.WaitAsync(ct);
        // looked at on every call: a server that is stopping says so at once
        return lifetime.ApplicationStopping.IsCancellationRequested
            ? [new ProbeCheck("service", HealthRules.Critical, "سرویس در حال توقف است."), .. checks]
            : checks;
    }

    /// <summary>The check every caller meanwhile waits for (none takes the caller's token: it is theirs together).</summary>
    private async Task<IReadOnlyList<ProbeCheck>> Run()
    {
        await Task.Yield();
        try
        {
            var checks = await Read();
            lock (_sync) _last = (DateTime.UtcNow, checks);
            return checks;
        }
        finally
        {
            lock (_sync) _running = null;
        }
    }

    private async Task<IReadOnlyList<ProbeCheck>> Read()
    {
        var checks = new List<ProbeCheck>();
        var database = await probe.Check();
        checks.Add(database.Up
            ? new("database", HealthRules.Ok, $"پایگاه داده در {PersianText.FormatNumber((decimal)database.LatencyMs, 1)} میلی‌ثانیه پاسخ داد.")
            : new("database", HealthRules.Critical, "پایگاه داده در دسترس نیست."));
        var s = new MonitoringSettings();
        ProbeCheck? queue = null;
        if (database.Up)
        {
            using var budget = new CancellationTokenSource(Budget);
            try
            {
                await using var c = probe.Connection();
                await c.OpenAsync(budget.Token);
                s = await Settings(c, budget.Token);
                var lanes = await c.QueryAsync<(string Lane, double Oldest)>(new CommandDefinition("""
                    select lane, extract(epoch from now() - min(run_at))::float8
                    from core.jobs where status = 'queued' and run_at <= now() group by lane
                    """, cancellationToken: budget.Token));
                var stuck = lanes.Where(l => HealthRules.QueueWait(l.Oldest, s) != HealthRules.Ok).OrderByDescending(l => l.Oldest).ToList();
                queue = stuck.Count == 0
                    ? new("queue", HealthRules.Ok, "صف کارها پیش می‌رود.")
                    : new("queue", HealthRules.Warning, "این خط‌های صف پیش نمی‌روند: " + string.Join("، ",
                        stuck.Select(l => $"{l.Lane} ({PersianText.ToPersianDigits(((int)(l.Oldest / 60)).ToString())} دقیقه)")));
            }
            catch (Exception e) when (DbErrors.Transient(e) || e is OperationCanceledException)
            {
                queue = new("queue", HealthRules.Warning, "وضعیت صف خوانده نشد.");
            }
        }
        if (HealthRules.Volume(options.DataDir) is { } v)
        {
            var status = HealthRules.Disk(v.Free, v.Total, s);
            checks.Add(new("disk", status, status == HealthRules.Ok ? "فضای دیسک داده‌ها کافی است."
                : $"فضای آزاد دیسک داده‌ها کم است ({PersianText.FormatNumber((decimal)Math.Round(v.Free / 1073741824.0, 1), 1)} گیگابایت)."));
        }
        if (queue is not null) checks.Add(queue);
        return checks;
    }

    /// <summary>The monitoring settings (the disk's and the queue's thresholds), their defaults when they cannot be read:
    /// read, when not cached, on the probe's connection (<see cref="Db.Within{T}"/> runs the settings' own read there,
    /// not on a pooled one) and cached once that read committed.</summary>
    private async Task<MonitoringSettings> Settings(NpgsqlConnection c, CancellationToken ct)
    {
        try
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            var committed = new AfterCommitWork();
            var s = await db.Within(tx, () => settings.Get<MonitoringSettings>(ct), committed);
            await tx.CommitAsync(ct);
            committed.Run();
            return s;
        }
        catch (Exception e) when (DbErrors.Transient(e)) { return new MonitoringSettings(); }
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
