using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;

namespace Raval.LoadTest;

/// <summary>One sample of the server and its database during a run.</summary>
public sealed record MonitorSample(
    double T, double Load1, long RssMb, int Threads, double CpuPct,
    string? Pressure, double? MemLoadPct, long? GcHeapMb, int? ActiveRequests, string? ThrottledLanes, string? PausedJobs,
    int? AiWaiting, int? AiRunning, string? AiByClass,
    int PgConns, int PgActive, int PgLockWaits, int PgIdleInTx, double PgLongestTxS,
    int JobsQueued, int JobsRunning, int JobsDueQueued, double OldestDueAgeS, int ExpiredLeases, string JobsByLane);

/// <summary>
/// Samples every two seconds while a scenario runs: load average, the server process (RSS, threads, CPU), the
/// resource governor and AI scheduler (admin API), connections and lock waits of the test database, and the job
/// queue (core.jobs backlog, oldest due job, expired leases).
/// </summary>
public sealed class ServerMonitor(Options o, RavalClient? admin, Metrics m)
{
    public List<MonitorSample> Samples { get; } = [];
    public long DeadlocksAtStart { get; private set; }
    public long DeadlocksAtEnd { get; private set; }
    public long RollbacksAtStart { get; private set; }
    public long RollbacksAtEnd { get; private set; }
    public long CommitsAtStart { get; private set; }
    public long CommitsAtEnd { get; private set; }
    private readonly DateTime _start = DateTime.UtcNow;
    private (double Ticks, DateTime At)? _lastCpu;
    private string DbName => new NpgsqlConnectionStringBuilder(o.DbConnection).Database ?? "raval_load2";

    public async Task Run(CancellationToken stop)
    {
        await using var pg = new NpgsqlConnection(o.DbConnection);
        try { await pg.OpenAsync(stop); } catch (Exception e) { m.Note("monitor: no database connection: " + e.Message); }
        (DeadlocksAtStart, RollbacksAtStart, CommitsAtStart) = await DbStats(pg);
        while (!stop.IsCancellationRequested)
        {
            try { Samples.Add(await Sample(pg, stop)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { m.Note("monitor sample failed: " + e.Message); }
            try { await Task.Delay(2000, stop); } catch (OperationCanceledException) { break; }
        }
        (DeadlocksAtEnd, RollbacksAtEnd, CommitsAtEnd) = await DbStats(pg);
    }

    private async Task<(long, long, long)> DbStats(NpgsqlConnection pg)
    {
        try
        {
            await using var cmd = new NpgsqlCommand("select deadlocks, xact_rollback, xact_commit from pg_stat_database where datname = @d", pg);
            cmd.Parameters.AddWithValue("d", DbName);
            await using var r = await cmd.ExecuteReaderAsync();
            if (await r.ReadAsync()) return (r.GetInt64(0), r.GetInt64(1), r.GetInt64(2));
        }
        catch { }
        return (0, 0, 0);
    }

    public static double LoadAverage()
    {
        try { return double.Parse(File.ReadAllText("/proc/loadavg").Split(' ')[0], CultureInfo.InvariantCulture); }
        catch { return -1; }
    }

    private (long RssMb, int Threads, double CpuPct) Process()
    {
        if (o.ServerPid is not { } pid) return (0, 0, 0);
        try
        {
            long rss = 0;
            var threads = 0;
            foreach (var l in File.ReadLines($"/proc/{pid}/status"))
            {
                if (l.StartsWith("VmRSS:")) rss = long.Parse(l.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1]) / 1024;
                else if (l.StartsWith("Threads:")) threads = int.Parse(l.Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries)[1]);
            }
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
            var ticks = double.Parse(fields[11], CultureInfo.InvariantCulture) + double.Parse(fields[12], CultureInfo.InvariantCulture);
            var now = DateTime.UtcNow;
            double cpu = 0;
            if (_lastCpu is { } last && now > last.At)
                cpu = (ticks - last.Ticks) / 100.0 / (now - last.At).TotalSeconds * 100.0; // 100 ticks per second; % of one core
            _lastCpu = (ticks, now);
            return (rss, threads, Math.Round(cpu, 0));
        }
        catch { return (0, 0, 0); }
    }

    private async Task<MonitorSample> Sample(NpgsqlConnection pg, CancellationToken ct)
    {
        var t = Math.Round((DateTime.UtcNow - _start).TotalSeconds, 1);
        var (rss, threads, cpu) = Process();
        string? pressure = null, throttled = null, aiByClass = null, paused = null;
        double? memLoad = null;
        long? gcHeap = null;
        int? active = null, aiWaiting = null, aiRunning = null;
        if (admin is not null)
        {
            var res = await admin.Send("monitor.resources", HttpMethod.Get, "/api/admin/resources", null, ct, record: false);
            if (res.Json is JsonObject r)
            {
                pressure = r["snapshot"]?["pressure"]?.ToString();
                memLoad = r["snapshot"]?["memoryLoadPercent"]?.GetValue<double>();
                gcHeap = r["snapshot"]?["gcHeapMb"]?.GetValue<long>();
                active = r["snapshot"]?["activeRequests"]?.GetValue<int>();
                var lanes = r["lanes"]?.AsArray() ?? [];
                throttled = string.Join(",", lanes.Where(l => l?["throttled"]?.GetValue<bool>() == true).Select(l => l!["lane"]!.ToString()));
                paused = string.Join(",", lanes.Select(l => $"{l!["lane"]}:{l["running"]}/{l["concurrency"]}"));
            }
            var ai = await admin.Send("monitor.ai", HttpMethod.Get, "/api/ai/admin/queue", null, ct, record: false);
            if (ai.Json is JsonObject q)
            {
                var snap = q["snapshot"] ?? q;
                aiWaiting = RavalClient.Int(snap["waiting"]);
                aiRunning = RavalClient.Int(snap["running"]);
                var wbc = snap["waitingByClass"]?.AsArray();
                var rbc = snap["runningByClass"]?.AsArray();
                if (wbc is not null && rbc is not null) aiByClass = $"w[{string.Join(",", wbc)}] r[{string.Join(",", rbc)}]";
            }
        }
        int conns = 0, act = 0, locks = 0, idleTx = 0, queued = 0, running = 0, due = 0, expired = 0;
        double longestTx = 0, oldestDue = 0;
        var byLane = new StringBuilder();
        if (pg.State == System.Data.ConnectionState.Open)
        {
            await using (var cmd = new NpgsqlCommand("""
                select count(*)::int, count(*) filter (where state = 'active')::int, count(*) filter (where wait_event_type = 'Lock')::int,
                       count(*) filter (where state like 'idle in transaction%')::int,
                       coalesce(max(extract(epoch from now() - xact_start)) filter (where state <> 'idle'), 0)::float8
                from pg_stat_activity where datname = @d and pid <> pg_backend_pid()
                """, pg))
            {
                cmd.Parameters.AddWithValue("d", DbName);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                if (await r.ReadAsync(ct)) { conns = r.GetInt32(0); act = r.GetInt32(1); locks = r.GetInt32(2); idleTx = r.GetInt32(3); longestTx = Math.Round(r.GetDouble(4), 1); }
            }
            await using (var cmd = new NpgsqlCommand("""
                select lane, count(*) filter (where status = 'queued')::int, count(*) filter (where status = 'running')::int,
                       count(*) filter (where status = 'queued' and run_at <= now())::int,
                       coalesce(max(extract(epoch from now() - run_at)) filter (where status = 'queued' and run_at <= now()), 0)::float8,
                       count(*) filter (where status = 'running' and locked_until < now())::int
                from core.jobs where status in ('queued', 'running') group by lane order by lane
                """, pg))
            {
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct))
                {
                    var lane = r.GetString(0);
                    queued += r.GetInt32(1);
                    running += r.GetInt32(2);
                    due += r.GetInt32(3);
                    oldestDue = Math.Max(oldestDue, r.GetDouble(4));
                    expired += r.GetInt32(5);
                    byLane.Append($"{lane}:{r.GetInt32(1)}q/{r.GetInt32(2)}r ");
                }
            }
        }
        return new MonitorSample(t, LoadAverage(), rss, threads, cpu, pressure, memLoad, gcHeap, active, throttled, paused, aiWaiting, aiRunning, aiByClass,
            conns, act, locks, idleTx, longestTx, queued, running, due, Math.Round(oldestDue, 1), expired, byLane.ToString().Trim());
    }

    public string Summary()
    {
        if (Samples.Count == 0) return "  (no monitor samples)\n";
        var sb = new StringBuilder();
        sb.AppendLine($"  load average 1m: min {Samples.Min(s => s.Load1):0.00} avg {Samples.Average(s => s.Load1):0.00} max {Samples.Max(s => s.Load1):0.00}");
        sb.AppendLine($"  server RSS MB: start {Samples[0].RssMb} max {Samples.Max(s => s.RssMb)} end {Samples[^1].RssMb}; threads max {Samples.Max(s => s.Threads)}; CPU % of one core avg {Samples.Average(s => s.CpuPct):0} max {Samples.Max(s => s.CpuPct):0}");
        sb.AppendLine($"  GC heap MB: max {Samples.Max(s => s.GcHeapMb ?? 0)} end {Samples[^1].GcHeapMb}; active API requests max {Samples.Max(s => s.ActiveRequests ?? 0)}");
        var pressures = Samples.GroupBy(s => s.Pressure ?? "?").Select(g => $"{g.Key}×{g.Count()}");
        sb.AppendLine($"  governor pressure samples: {string.Join(" ", pressures)}; memory load % max {Samples.Max(s => s.MemLoadPct ?? 0):0.0}; throttled lanes seen: {string.Join(" | ", Samples.Select(s => s.ThrottledLanes).Where(x => !string.IsNullOrEmpty(x)).Distinct())}");
        sb.AppendLine($"  AI scheduler waiting max {Samples.Max(s => s.AiWaiting ?? 0)} running max {Samples.Max(s => s.AiRunning ?? 0)}");
        sb.AppendLine($"  database: connections max {Samples.Max(s => s.PgConns)} active max {Samples.Max(s => s.PgActive)} lock-waiting max {Samples.Max(s => s.PgLockWaits)} (samples with waits: {Samples.Count(s => s.PgLockWaits > 0)}) idle-in-tx max {Samples.Max(s => s.PgIdleInTx)} longest tx {Samples.Max(s => s.PgLongestTxS):0.0}s");
        sb.AppendLine($"  database: deadlocks +{DeadlocksAtEnd - DeadlocksAtStart}, rollbacks +{RollbacksAtEnd - RollbacksAtStart}, commits +{CommitsAtEnd - CommitsAtStart}");
        sb.AppendLine($"  jobs: queued max {Samples.Max(s => s.JobsQueued)} end {Samples[^1].JobsQueued}; due-and-waiting max {Samples.Max(s => s.JobsDueQueued)}; oldest due job max {Samples.Max(s => s.OldestDueAgeS):0.0}s; expired leases max {Samples.Max(s => s.ExpiredLeases)}");
        return sb.ToString();
    }

    public string Table()
    {
        var sb = new StringBuilder();
        sb.AppendLine("    t(s)  load  rssMB thr cpu% pressure mem% heapMB act | aiW aiR byClass              | pgC pgA lockW idleTx | jobsQ jobsR due oldest(s) expired | lanes");
        foreach (var s in Samples.Where((_, i) => i % 3 == 0 || i == Samples.Count - 1))
            sb.AppendLine($"  {s.T,6:0} {s.Load1,5:0.0} {s.RssMb,6} {s.Threads,3} {s.CpuPct,4:0} {s.Pressure,-8} {s.MemLoadPct,4:0} {s.GcHeapMb,6} {s.ActiveRequests,3} | {s.AiWaiting,3} {s.AiRunning,3} {s.AiByClass,-20} | {s.PgConns,3} {s.PgActive,3} {s.PgLockWaits,5} {s.PgIdleInTx,6} | {s.JobsQueued,5} {s.JobsRunning,5} {s.JobsDueQueued,3} {s.OldestDueAgeS,9:0.0} {s.ExpiredLeases,7} | {s.JobsByLane}");
        return sb.ToString();
    }

    public JsonObject ToJson() => new()
    {
        ["samples"] = Samples.Count,
        ["load1Max"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.Load1),
        ["load1Avg"] = Samples.Count == 0 ? 0 : Math.Round(Samples.Average(s => s.Load1), 2),
        ["rssStartMb"] = Samples.FirstOrDefault()?.RssMb, ["rssMaxMb"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.RssMb), ["rssEndMb"] = Samples.LastOrDefault()?.RssMb,
        ["cpuAvgPct"] = Samples.Count == 0 ? 0 : Math.Round(Samples.Average(s => s.CpuPct)),
        ["pressures"] = string.Join(" ", Samples.GroupBy(s => s.Pressure ?? "?").Select(g => $"{g.Key}x{g.Count()}")),
        ["aiWaitingMax"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.AiWaiting ?? 0),
        ["pgConnsMax"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.PgConns),
        ["pgLockWaitsMax"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.PgLockWaits),
        ["deadlocks"] = DeadlocksAtEnd - DeadlocksAtStart,
        ["rollbacks"] = RollbacksAtEnd - RollbacksAtStart,
        ["jobsQueuedMax"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.JobsQueued),
        ["jobsQueuedEnd"] = Samples.LastOrDefault()?.JobsQueued,
        ["oldestDueMaxS"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.OldestDueAgeS),
        ["expiredLeasesMax"] = Samples.Count == 0 ? 0 : Samples.Max(s => s.ExpiredLeases),
    };
}

/// <summary>Lines of the Raval and PostgreSQL logs written during a run.</summary>
public static class LogScan
{
    public static string Raval(string? path, DateTime from, DateTime to)
    {
        if (path is null) return "  (no --server-log)\n";
        var files = Directory.Exists(path) ? Directory.GetFiles(path, "raval-*.log") : File.Exists(path) ? [path] : [];
        var levels = new Dictionary<string, int>();
        var messages = new Dictionary<string, int>();
        var pool = 0;
        foreach (var f in files)
        {
            using var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new StreamReader(fs);
            string? line;
            while ((line = r.ReadLine()) is not null)
            {
                if (line.Contains("The connection pool has been exhausted", StringComparison.Ordinal) && InWindow(line, from, to)) pool++;
                if (line.Length < 30 || line[4] != '-' || !InWindow(line, from, to)) continue;
                var lvl = line.Substring(24, 5);
                if (lvl is not ("[WRN]" or "[ERR]" or "[FTL]")) continue;
                levels[lvl] = levels.GetValueOrDefault(lvl) + 1;
                var msg = line[30..];
                msg = System.Text.RegularExpressions.Regex.Replace(msg, @"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f-]{27,}|\d+", "#");
                if (msg.Length > 160) msg = msg[..160];
                messages[msg] = messages.GetValueOrDefault(msg) + 1;
            }
        }
        var sb = new StringBuilder();
        sb.AppendLine($"  raval log: {string.Join(" ", levels.Select(l => $"{l.Key}×{l.Value}"))} pool-exhausted lines: {pool}");
        foreach (var (k, v) in messages.OrderByDescending(x => x.Value).Take(12)) sb.AppendLine($"    {v,5}× {k}");
        return sb.ToString();
    }

    private static bool InWindow(string line, DateTime from, DateTime to)
    {
        if (line.Length < 23) return false;
        if (!DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
            return false;
        return at >= from && at <= to;
    }

    /// <summary>PostgreSQL log lines in the window: deadlocks, lock waits (log_lock_waits is on for the test database only),
    /// slow statements (log_min_duration_statement), errors mentioning the test schemas.</summary>
    public static string Postgres(string? path, DateTime from, DateTime to, string? db = null)
    {
        if (path is null || !File.Exists(path)) return "  (no --pg-log)\n";
        int deadlocks = 0, waits = 0, acquired = 0, slow = 0, errors = 0;
        var samples = new List<string>();
        var kinds = new Dictionary<string, int>();
        var mark = db is null ? null : "@" + db + " ";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > 50_000_000) fs.Seek(-50_000_000, SeekOrigin.End);
        using var r = new StreamReader(fs);
        string? line;
        var inWindow = false;
        while ((line = r.ReadLine()) is not null)
        {
            if (line.Length > 23 && char.IsDigit(line[0]) && DateTime.TryParseExact(line[..23], "yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at))
                inWindow = at >= from && at <= to;
            if (!inWindow) continue;
            if (line.Contains("deadlock detected")) { deadlocks++; if (samples.Count < 8) samples.Add(line); }
            else if (line.Contains("still waiting for")) { waits++; if (samples.Count < 8) samples.Add(line); }
            else if (line.Contains("acquired ") && line.Contains(" after ")) acquired++;
            else if (line.Contains("duration:")) { slow++; if (samples.Count < 8) samples.Add(line.Length > 300 ? line[..300] : line); }
            else if (line.Contains("ERROR:") && (mark is null ? line.Contains("raval") : line.Contains(mark)))
            {
                errors++;
                var msg = line[(line.IndexOf("ERROR:", StringComparison.Ordinal) + 6)..].Trim();
                msg = System.Text.RegularExpressions.Regex.Replace(msg, @"\d+", "#");
                if (msg.Length > 120) msg = msg[..120];
                kinds[msg] = kinds.GetValueOrDefault(msg) + 1;
            }
        }
        var sb = new StringBuilder();
        sb.AppendLine($"  postgres log: deadlock lines {deadlocks}, lock waits >1s {waits} (acquired later {acquired}), slow statements >2s {slow}, errors in the test database {errors}");
        foreach (var (k, v) in kinds.OrderByDescending(k => k.Value).Take(6)) sb.AppendLine($"    {v,5}× ERROR: {k}");
        foreach (var s in samples) sb.AppendLine("    " + s);
        return sb.ToString();
    }
}
