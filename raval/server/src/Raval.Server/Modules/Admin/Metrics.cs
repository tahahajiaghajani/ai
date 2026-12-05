using System.Diagnostics;
using System.Security.Cryptography.X509Certificates;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Jobs;
using Raval.Core.Modules;
using Raval.Core.Resources;
using Raval.Core.Settings;

namespace Raval.Modules.Admin;

/// <summary>
/// Metrics for Prometheus (and Zabbix, PRTG or Grafana Agent reading its format) at <c>GET /api/admin/metrics</c>:
/// signed in with «سلامت سامانه» — in practice an API token of a service account (<c>Authorization: Bearer rv_…</c>,
/// scope «admin» and «read»). Gauges are this server's view (database up and latency, queue per lane, resources,
/// disks, AI, last backup, certificate, open alerts); the <c>_total</c> counters count since this process started.
/// Computed at most every 10 seconds, whatever the scrape interval.
/// </summary>
public sealed class MetricsService(
    Db db,
    DatabaseProbe probe,
    RavalOptions options,
    SettingsService settings,
    IAiGateway ai,
    ResourceGovernor governor,
    JobWorker worker,
    HardwareProfile profile,
    IServiceProvider services)
{
    private static readonly TimeSpan Reuse = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime At, string Text)? _last;

    public async Task<string> Text(CancellationToken ct)
    {
        if (_last is { } hit && DateTime.UtcNow - hit.At < Reuse) return hit.Text;
        await _gate.WaitAsync(ct);
        try
        {
            if (_last is { } again && DateTime.UtcNow - again.At < Reuse) return again.Text;
            var text = await Render(ct);
            _last = (DateTime.UtcNow, text);
            return text;
        }
        finally { _gate.Release(); }
    }

    private static double Unix(DateTime utc) => (utc - DateTime.UnixEpoch).TotalSeconds;

    private async Task<string> Render(CancellationToken ct)
    {
        var w = new PrometheusWriter();
        using var process = Process.GetCurrentProcess();
        w.Gauge("raval_info", "Version, machine and hardware tier of this server (always 1).", 1,
            ("version", AppInfo.Version), ("machine", Environment.MachineName), ("tier", profile.Tier));
        w.Gauge("raval_process_start_time_seconds", "When this server process started (Unix time).", Unix(process.StartTime.ToUniversalTime()));

        var database = await probe.Check(ct);
        w.Gauge("raval_database_up", "PostgreSQL answers this server (1) or not (0).", database.Up ? 1 : 0);
        w.Gauge("raval_database_latency_seconds", "Time of the last database probe (connect and select 1).", database.LatencyMs / 1000.0);

        IReadOnlyList<LaneState> states = [];
        if (database.Up)
        {
            try
            {
                var lanes = (await db.Query<(string Lane, long Queued, long Due, long Running, double? Oldest)>("""
                    select lane,
                           count(*) filter (where status = 'queued'),
                           count(*) filter (where status = 'queued' and run_at <= now()),
                           count(*) filter (where status = 'running'),
                           extract(epoch from now() - min(run_at) filter (where status = 'queued' and run_at <= now() and priority >= 0))::float8
                    from core.jobs where status in ('queued', 'running') group by lane
                    """, ct: ct)).ToDictionary(x => x.Lane);
                foreach (var lane in Lanes.All.Concat(lanes.Keys).Distinct())
                {
                    var l = lanes.GetValueOrDefault(lane);
                    w.Gauge("raval_jobs", "Jobs in the queue by lane and status.", l.Queued, ("lane", lane), ("status", "queued"));
                    w.Gauge("raval_jobs", "Jobs in the queue by lane and status.", l.Running, ("lane", lane), ("status", "running"));
                    w.Gauge("raval_jobs_due", "Queued jobs whose time has come, by lane.", l.Due, ("lane", lane));
                    w.Gauge("raval_jobs_oldest_due_seconds", "How long the oldest due job of the lane has waited (bulk work aside).", l.Oldest ?? 0, ("lane", lane));
                }
                var size = await db.One<(long Bytes, long Connections)>("""
                    select pg_database_size(current_database()), (select count(*) from pg_stat_activity where datname = current_database())
                    """, ct: ct);
                w.Gauge("raval_database_size_bytes", "Size of the Raval database.", size.Bytes);
                w.Gauge("raval_database_connections", "Connections to the Raval database (all servers and tools).", size.Connections);
                var backup = await db.Scalar<DateTime?>("select max(finished_at) from core.backups where status = 'ok'", ct: ct);
                if (backup is { } at) w.Gauge("raval_backup_last_success_timestamp_seconds", "When the last successful backup finished (Unix time).", Unix(at));
                var open = (await db.Query<(string Severity, long Count)>("select severity, count(*) from core.health_alerts where severity <> 'ok' group by severity", ct: ct))
                    .ToDictionary(x => x.Severity, x => x.Count);
                foreach (var severity in new[] { HealthRules.Warning, HealthRules.Critical })
                    w.Gauge("raval_alerts_open", "Health alerts open now, by severity.", open.GetValueOrDefault(severity), ("severity", severity));
            }
            catch (Exception e) when (DbErrors.Transient(e)) { /* the database went away meanwhile: raval_database_up says so next time */ }
            try { states = worker.States(); } catch (Exception e) when (DbErrors.Transient(e)) { }
        }

        foreach (var s in states)
        {
            w.Gauge("raval_lane_workers", "Workers of the lane on this server.", s.Concurrency, ("lane", s.Lane));
            w.Gauge("raval_lane_running", "Jobs of the lane running on this server.", s.Running, ("lane", s.Lane));
            w.Gauge("raval_lane_paused", "The lane is paused by an administrator (1).", s.Paused ? 1 : 0, ("lane", s.Lane));
            w.Gauge("raval_lane_throttled", "The lane waits for resources on this server (1).", s.Throttled ? 1 : 0, ("lane", s.Lane));
            w.Counter("raval_jobs_finished_total", "Jobs this server finished since it started, by lane and outcome.", s.Completed, ("lane", s.Lane), ("outcome", "done"));
            w.Counter("raval_jobs_finished_total", "Jobs this server finished since it started, by lane and outcome.", s.Failed, ("lane", s.Lane), ("outcome", "failed"));
        }

        var r = governor.Current;
        w.Gauge("raval_cpu_usage_percent", "CPU use of the machine.", r.CpuPercent);
        w.Gauge("raval_memory_load_percent", "Memory in use on the machine.", r.MemoryLoadPercent);
        w.Gauge("raval_memory_available_bytes", "Memory available on the machine.", r.AvailableRamMb * 1048576.0);
        w.Gauge("raval_memory_pressure", "Memory pressure: 0 normal, 1 high (bulk lanes wait), 2 critical (background lanes wait).", (int)r.Pressure);
        w.Gauge("raval_http_requests_in_progress", "Requests this server is answering now.", r.ActiveRequests);
        w.Gauge("raval_process_resident_memory_bytes", "Working set of the server process.", process.WorkingSet64);
        w.Counter("raval_process_cpu_seconds_total", "CPU time of the server process.", process.TotalProcessorTime.TotalSeconds);
        w.Gauge("raval_dotnet_gc_heap_bytes", "Managed heap of the server process.", GC.GetTotalMemory(false));
        w.Gauge("raval_dotnet_threadpool_threads", "Thread-pool threads.", ThreadPool.ThreadCount);
        w.Gauge("raval_dotnet_threadpool_queue_length", "Work items waiting for a thread-pool thread.", ThreadPool.PendingWorkItemCount);

        var backupSettings = database.Up ? await SafeBackup(ct) : null;
        var folders = new List<(string Name, string Path)> { ("data", options.DataDir) };
        folders.Add(("backups", string.IsNullOrWhiteSpace(backupSettings?.Path) ? options.BackupsDir : backupSettings!.Path!));
        foreach (var (name, path) in folders)
            if (HealthRules.Volume(path) is { } v)
            {
                w.Gauge("raval_disk_free_bytes", "Free space of the volume a folder is on.", v.Free, ("folder", name));
                w.Gauge("raval_disk_size_bytes", "Size of the volume a folder is on.", v.Total, ("folder", name));
            }

        var st = ai.Status();
        w.Gauge("raval_ai_enabled", "AI is switched on (1).", st.Enabled ? 1 : 0);
        foreach (var c in st.Capabilities)
            w.Gauge("raval_ai_available", "An AI capability has a model that answers (1).", c.Available ? 1 : 0, ("capability", c.Capability.ToString().ToLowerInvariant()));
        w.Gauge("raval_ai_requests_queued", "AI requests waiting on this server.", st.Queued);
        w.Gauge("raval_ai_requests_running", "AI requests running on this server.", st.Running);

        if (options.Server.HttpsPort > 0)
        {
            try
            {
                if (services.GetKeyedService<X509Certificate2>(ServerHost.CertificateKey) is { } cert)
                    w.Gauge("raval_certificate_expiry_timestamp_seconds", "When the HTTPS certificate this server serves expires (Unix time).", Unix(cert.NotAfter.ToUniversalTime()));
            }
            catch { /* an unreadable certificate: the health page says why */ }
        }
        return w.ToString();
    }

    private async Task<BackupSettings?> SafeBackup(CancellationToken ct)
    {
        try { return await settings.Get<BackupSettings>(ct); } catch (Exception e) when (DbErrors.Transient(e)) { return null; }
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        api.Group("/admin", "admin").MapGet("/metrics", async (UserContext who, AccessService access, MetricsService metrics, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ViewSystemHealth, ct);
            return Results.Text(await metrics.Text(ct), PrometheusWriter.ContentType);
        });
    }
}
