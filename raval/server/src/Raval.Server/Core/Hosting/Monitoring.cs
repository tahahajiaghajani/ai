using System.Diagnostics;
using Npgsql;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Core.Hosting;

/// <summary>
/// Monitoring: when the health checks, the readiness probe and the alerts call something a problem, and how the alerts
/// reach administrators (in the app, and by email through the notification template «system.alert»).
/// </summary>
[SettingsSection("monitoring", Perm.ManageSystem)]
public sealed class MonitoringSettings : IValidatedSettings
{
    /// <summary>Alerts are raised (every minute) and sent to the administrators who can act on them.</summary>
    public bool AlertsEnabled { get; set; } = true;
    /// <summary>Alerts also go out by email (as the person's notification preferences allow); off = only in the app.</summary>
    public bool AlertEmail { get; set; } = true;
    /// <summary>A problem that lasts is told again after this many hours.</summary>
    public int RepeatHours { get; set; } = 12;
    /// <summary>A lane whose oldest due job has waited this long is stuck (twice as long: critical).</summary>
    public int QueueStuckMinutes { get; set; } = 30;
    /// <summary>Memory pressure (background lanes paused) that lasts this long is an alert.</summary>
    public int MemoryPressureMinutes { get; set; } = 10;
    /// <summary>AI switched on but unavailable this long is an alert (models load for a few minutes after a start).</summary>
    public int AiDownMinutes { get; set; } = 10;
    /// <summary>The HTTPS certificate is a warning this many days before it expires (critical a week before).</summary>
    public int CertificateWarnDays { get; set; } = 30;
    /// <summary>Free disk below this share (percent) or this size (GB) is a warning; below half the share or 2 GB critical.</summary>
    public int DiskWarnPercent { get; set; } = 10;
    public int DiskWarnGb { get; set; } = 10;

    public Dictionary<string, string[]> Validate()
    {
        var e = new Dictionary<string, string[]>();
        void Range(string key, int value, int min, int max)
        {
            if (value < min || value > max)
                e[key] = [$"مقدار باید بین {PersianText.ToPersianDigits(min.ToString())} و {PersianText.ToPersianDigits(max.ToString())} باشد."];
        }
        Range("repeatHours", RepeatHours, 1, 168);
        Range("queueStuckMinutes", QueueStuckMinutes, 5, 1440);
        Range("memoryPressureMinutes", MemoryPressureMinutes, 1, 1440);
        Range("aiDownMinutes", AiDownMinutes, 1, 1440);
        Range("certificateWarnDays", CertificateWarnDays, 7, 365);
        Range("diskWarnPercent", DiskWarnPercent, 2, 50);
        Range("diskWarnGb", DiskWarnGb, 2, 10_000);
        return e;
    }
}

/// <summary>The thresholds the health page, the readiness probe, the metrics and the alerts share.</summary>
public static class HealthRules
{
    public const string Ok = "ok", Warning = "warning", Critical = "critical";

    public static int Rank(string status) => status switch { Critical => 2, Warning => 1, _ => 0 };

    public static string Worst(IEnumerable<string> statuses) => statuses.MaxBy(Rank) ?? Ok;

    /// <summary>Free disk: critical under 2 GB or half the warning share, warning under the settings' size or share.</summary>
    public static string Disk(long freeBytes, long totalBytes, MonitoringSettings s)
    {
        var freeGb = freeBytes / 1073741824.0;
        var pct = totalBytes > 0 ? 100.0 * freeBytes / totalBytes : 100;
        return freeGb < 2 || pct < s.DiskWarnPercent / 2.0 ? Critical : freeGb < s.DiskWarnGb || pct < s.DiskWarnPercent ? Warning : Ok;
    }

    /// <summary>The oldest due job of a lane has waited this long: stuck after the settings' minutes, critical after twice.</summary>
    public static string QueueWait(double oldestSeconds, MonitoringSettings s) =>
        oldestSeconds >= 2 * 60.0 * s.QueueStuckMinutes ? Critical : oldestSeconds >= 60.0 * s.QueueStuckMinutes ? Warning : Ok;

    /// <summary>The HTTPS certificate: critical when expired or within a week, warning within the settings' days.</summary>
    public static string Certificate(double daysLeft, MonitoringSettings s) =>
        daysLeft < 7 ? Critical : daysLeft < s.CertificateWarnDays ? Warning : Ok;

    /// <summary>The web edition's database near the size of Supabase's free plan or past it (500 MB for all the projects of an
    /// organisation together, attachments included: past it the organisation is restricted, some days after a notice). One
    /// larger than a free project's whole disk of 2 GB is on a paid plan.</summary>
    public static string FreePlan(long databaseBytes) => databaseBytes is > 400L * 1048576 and < 2048L * 1048576 ? Warning : Ok;

    /// <summary>Free and total bytes of the volume a folder is on (it is created when missing), or null: the folder's own
    /// volume, not its path's root (<see cref="Volumes"/>).</summary>
    public static (long Free, long Total)? Volume(string folder)
    {
        try
        {
            Directory.CreateDirectory(folder);
            return Volumes.Measure(folder);
        }
        catch { return null; }
    }
}

/// <summary>A check of <see cref="DatabaseProbe"/>.</summary>
/// <param name="Error">Why the database is down, as the log says it (the server's own message).</param>
/// <param name="Refusal">Set when the database refused a new connection: what the anonymous probes say of it (its
/// SQLSTATE, never the server's message, which names the account or the database).</param>
public sealed record DbProbeResult(bool Up, double LatencyMs, string? Error, DateTime CheckedAt, string? Refusal = null);

/// <summary>
/// Is PostgreSQL up? A connection of its own (outside the pool, so a pool busy with people's requests is not taken for
/// a database that is down, and the probe takes no connection from them) runs <c>select 1</c> within 3 seconds. The
/// connection is kept from one check to the next: a database busy starting backends for a burst of new connections — a
/// sign-in storm at the start of the day grows the pool, and on Windows each backend is a process of its own — still
/// answers the probe at once, where a new connection of the probe's would wait behind theirs and the database would be
/// called down for being busy; nor does every check start a backend. A kept connection that no longer works (the
/// database restarted, its backend was ended) is replaced by a new one within the same time before the database is
/// called down. What a kept connection cannot tell is whether the database still takes new ones — the pool opens them
/// for requests, and a changed password of the application's account, connections switched off or the connection
/// limit reached refuse every one —, so beside it a check opens a new connection as the pool does (within the pool's
/// time to connect, closed at once) in the background every <see cref="NewConnectionEvery"/>, every 5 seconds while
/// the database refuses them: a refusal is the database down until a new connection is taken again, while one that
/// only waits longer than its time is a busy database, still up. A result is reused for 5 seconds (1 second while the
/// database is down, so its return is seen at once); a probe asked meanwhile joins the one running, and once there is
/// an earlier result it waits for a new one only 50 ms: a probe answers at once even when the machine is busy, at worst
/// with the result of a few seconds ago.
/// </summary>
public sealed class DatabaseProbe : IAsyncDisposable
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan FreshWhileDown = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan Patience = TimeSpan.FromMilliseconds(50);
    /// <summary>How soon a new connection is tried again while the database refuses them, so that their return is seen.</summary>
    private static readonly TimeSpan NewConnectionWhileRefused = TimeSpan.FromSeconds(5);
    private readonly string _connectionString;
    private readonly string _newConnectionString;
    private readonly ILogger<DatabaseProbe> _log;
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _stop = new();
    private DbProbeResult? _last;
    private Task<DbProbeResult>? _running;
    /// <summary>The connection kept from the last check that worked: taken by the one check running (<see cref="Ask"/>),
    /// given back when it answered.</summary>
    private NpgsqlConnection? _kept;
    /// <summary>The new connection tried beside the kept one (<see cref="TryNew"/>) while it is tried, when a new
    /// connection was last opened or tried, and the database's refusal of the last one tried (null: it was taken, or it
    /// only did not answer in time).</summary>
    private Task? _trying;
    private DateTime _triedAt;
    private Refused? _refused;
    private bool _disposed;

    public DatabaseProbe(Db db, ILogger<DatabaseProbe> log)
    {
        _connectionString = new NpgsqlConnectionStringBuilder(db.ConnectionString)
        {
            Pooling = false, Timeout = 3, CommandTimeout = 3, ApplicationName = "raval-probe",
        }.ConnectionString;
        // a new connection as the pool opens one: within the pool's time to connect (15 seconds for the server's)
        var pool = new NpgsqlConnectionStringBuilder(db.ConnectionString);
        _newConnectionString = new NpgsqlConnectionStringBuilder(db.ConnectionString)
        {
            Pooling = false, Timeout = pool.Timeout > 0 ? pool.Timeout : 15, CommandTimeout = 3, ApplicationName = "raval-probe",
        }.ConnectionString;
        _log = log;
    }

    /// <summary>How often a check also opens a new connection beside the kept one (tests make it shorter).</summary>
    internal TimeSpan NewConnectionEvery { get; init; } = TimeSpan.FromSeconds(30);

    public DbProbeResult? Last => _last;

    /// <summary>A connection of the probes' own, outside the pool (3 seconds to connect and for each statement): what a
    /// probe reads never waits behind requests for a pooled connection. The caller opens and disposes it.</summary>
    public NpgsqlConnection Connection() => new(_connectionString);

    /// <summary>What the anonymous probes say of a new connection the database refused (<see cref="DbErrors.ConnectionRefused"/>):
    /// its SQLSTATE, not the server's message, which names the account or the database (the log has it).</summary>
    public static string RefusalText(Exception e) => e is PostgresException p
        ? $"پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد (کد {p.SqlState})."
        : "پایگاه داده اتصال تازهٔ سرور را نمی‌پذیرد.";

    public async Task<DbProbeResult> Check(CancellationToken ct = default)
    {
        Task<DbProbeResult> running;
        DbProbeResult? last;
        lock (_sync)
        {
            last = _last;
            if (last is not null && DateTime.UtcNow - last.CheckedAt < (last.Up ? Fresh : FreshWhileDown)) return last;
            running = _running ??= Run();
        }
        if (last is null) return await running.WaitAsync(ct);
        var first = await Task.WhenAny(running, Task.Delay(Patience, ct));
        return first == running ? await running : last;
    }

    private async Task<DbProbeResult> Run()
    {
        await Task.Yield();
        var sw = Stopwatch.StartNew();
        DbProbeResult result;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await Ask(timeout.Token);
            Refused? refused;
            lock (_sync)
            {
                refused = _refused;
                // the database answers: does it still take new connections? (in the background, within the pool's time)
                if (_trying is null && !_disposed &&
                    DateTime.UtcNow - _triedAt >= (refused is null ? NewConnectionEvery : Min(NewConnectionEvery, NewConnectionWhileRefused)))
                    _trying = TryNew();
            }
            result = refused is { } r
                ? new DbProbeResult(false, Math.Round(sw.Elapsed.TotalMilliseconds, 1), r.Error, DateTime.UtcNow, r.Text)
                : new DbProbeResult(true, Math.Round(sw.Elapsed.TotalMilliseconds, 1), null, DateTime.UtcNow);
        }
        catch (NewConnectionRefused e)
        {
            result = new DbProbeResult(false, Math.Round(sw.Elapsed.TotalMilliseconds, 1), e.Refused.Error, DateTime.UtcNow, e.Refused.Text);
        }
        catch (Exception e)
        {
            var error = e is OperationCanceledException ? "no answer within 3 seconds" : e.Message;
            result = new DbProbeResult(false, Math.Round(sw.Elapsed.TotalMilliseconds, 1), error, DateTime.UtcNow);
        }
        lock (_sync)
        {
            if ((_last is { } before && before.Up != result.Up) || (_last is null && !result.Up))
            {
                if (result.Up) _log.LogInformation("database probe: PostgreSQL answers again");
                else if (result.Refusal is not null) _log.LogWarning("database probe: PostgreSQL refuses new connections: {Error}", result.Error);
                else _log.LogWarning("database probe: PostgreSQL does not answer: {Error}", result.Error);
            }
            _last = result;
            _running = null;
        }
        return result;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary><c>select 1</c> on the kept connection, or on a new one when none is kept or the kept one no longer
    /// answers (within what is left of the time); the connection that answered is kept for the next check.</summary>
    private async Task Ask(CancellationToken ct)
    {
        NpgsqlConnection? kept;
        lock (_sync) (kept, _kept) = (_kept, null);
        if (kept is not null)
        {
            try
            {
                await Select1(kept, ct);
                await Keep(kept);
                return;
            }
            catch
            {
                // its backend was ended or the database restarted (or it ran out of time: then so does the new one)
                await kept.DisposeAsync();
            }
        }
        var c = new NpgsqlConnection(_connectionString);
        try
        {
            try
            {
                await c.OpenAsync(ct);
            }
            catch (Exception e) when (DbErrors.ConnectionRefused(e))
            {
                throw new NewConnectionRefused(new Refused(e.Message, RefusalText(e)), e);
            }
            await Select1(c, ct);
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }
        lock (_sync)
        {
            _triedAt = DateTime.UtcNow;
            _refused = null;
        }
        await Keep(c);
    }

    /// <summary>
    /// A new connection as the pool opens one, closed at once: whether the database still takes new connections, which
    /// the kept one cannot tell. Refused, the database is down until one is taken again; one that only does not answer
    /// within the pool's time (the database busy starting backends for a burst of new connections) is no refusal.
    /// </summary>
    private async Task TryNew()
    {
        await Task.Yield();
        Refused? refused = null;
        try
        {
            await using var c = new NpgsqlConnection(_newConnectionString);
            await c.OpenAsync(_stop.Token);
        }
        catch (Exception e) when (DbErrors.ConnectionRefused(e))
        {
            refused = new Refused(e.Message, RefusalText(e));
        }
        catch
        {
            // no answer within the pool's time, or the probe ends: not a refusal
        }
        lock (_sync)
        {
            if (!_disposed)
            {
                _refused = refused;
                _triedAt = DateTime.UtcNow;
            }
            _trying = null;
        }
    }

    private static async Task Select1(NpgsqlConnection c, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand("select 1", c);
        await cmd.ExecuteScalarAsync(ct);
    }

    private async ValueTask Keep(NpgsqlConnection c)
    {
        lock (_sync)
        {
            if (!_disposed)
            {
                _kept = c;
                return;
            }
        }
        await c.DisposeAsync();
    }

    /// <summary>The kept connection is closed with the server (the probe is a singleton of its services), and a new
    /// connection being tried is given up.</summary>
    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection? kept;
        Task? trying;
        lock (_sync)
        {
            _disposed = true;
            (kept, _kept) = (_kept, null);
            trying = _trying;
        }
        await _stop.CancelAsync();
        if (trying is not null) await trying;
        if (kept is not null) await kept.DisposeAsync();
    }

    /// <summary>A refusal of a new connection: the server's message (for the log), and what the anonymous probes say
    /// (<see cref="RefusalText"/>).</summary>
    private sealed record Refused(string Error, string Text);

    private sealed class NewConnectionRefused(Refused refused, Exception inner) : Exception(refused.Error, inner)
    {
        public Refused Refused { get; } = refused;
    }
}
