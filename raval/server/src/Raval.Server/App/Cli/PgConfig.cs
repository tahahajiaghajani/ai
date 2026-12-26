using System.Globalization;
using System.Text;

namespace Raval.App.Install;

/// <summary>The machine as the PostgreSQL tuning sees it (from HardwareInfo / HardwareProfile and raval.json).</summary>
/// <param name="RamMb">physical memory</param>
/// <param name="Cores">logical processors</param>
/// <param name="Tier">HardwareProfile.Tier (laptop, small, medium, large, xlarge)</param>
/// <param name="PoolSize">the application's connection pool (HardwareProfile.DbPoolSize or db.maxPoolSize)</param>
/// <param name="AiEnabled">the local AI runtime shares the machine (models take memory)</param>
/// <param name="Windows">Windows specifics (no posix_fadvise, no huge pages without a privilege, no Unix socket)</param>
/// <param name="Port">the TCP port on 127.0.0.1</param>
internal sealed record PgTuneInput(long RamMb, int Cores, string Tier, int PoolSize, bool AiEnabled, bool Windows, int Port);

/// <summary>
/// postgresql.conf of the bundled PostgreSQL: raval-tuning.conf (computed here, rewritten by every setup) and
/// raval-local.conf (the administrator's own settings, created once and never rewritten) are included at the end of
/// postgresql.conf, so they win over initdb's defaults. pg_hba.conf accepts SCRAM passwords from this machine only.
/// </summary>
internal static class PgConfig
{
    public const string TuningFile = "raval-tuning.conf";
    public const string LocalFile = "raval-local.conf";
    private const string Mark = "# Raval: computed settings and the administrator's own (written by `raval setup`)";
    public static readonly string[] Includes = ["include_if_exists = 'raval-tuning.conf'", "include_if_exists = 'raval-local.conf'"];

    private const long Gb = 1024;

    /// <summary>The application's pool plus room for backups, the command-line tools, monitoring and administrators.</summary>
    public static int MaxConnections(int poolSize) => Math.Max(50, poolSize + 30);

    public static IReadOnlyList<KeyValuePair<string, string>> Tune(PgTuneInput i)
    {
        var ram = Math.Max(1024, i.RamMb);
        var cores = Math.Clamp(i.Cores, 1, 512);
        var laptop = i.Tier == "laptop";
        // the database shares the machine with the application and, when on, the local models
        var sharedShare = i.AiEnabled ? (laptop ? 0.10 : 0.15) : (laptop ? 0.15 : 0.25);
        var cacheShare = i.AiEnabled ? 0.45 : 0.65;
        var dbShare = (long)(ram * (i.AiEnabled ? 0.5 : 0.75));
        var sharedBuffers = Math.Clamp((long)(ram * sharedShare), 128, 16 * Gb);
        var effectiveCache = Math.Max(sharedBuffers * 2, (long)(ram * cacheShare));
        var maxConnections = MaxConnections(i.PoolSize);
        // a sort or hash may take work_mem per node; a few per busy query keep the worst case inside the share
        var workMem = Math.Clamp((dbShare - sharedBuffers) / (maxConnections * 3L), 4, 64);
        var maintenance = Math.Clamp(ram / 16, 128, 2 * Gb);
        var maxWal = i.Tier switch { "laptop" => "1GB", "small" => "2GB", "medium" => "4GB", "large" => "8GB", _ => "16GB" };

        var s = new List<KeyValuePair<string, string>>();
        void Set(string key, string value) => s.Add(new(key, value));
        void Str(string key, string value) => Set(key, "'" + value.Replace("'", "''") + "'");

        // connections: this machine only, SCRAM passwords
        Str("listen_addresses", "127.0.0.1");
        Set("port", I(i.Port));
        Set("max_connections", I(maxConnections));
        Set("superuser_reserved_connections", "3");
        Str("password_encryption", "scram-sha-256");
        // TCP on 127.0.0.1 only: no Unix-domain socket (its default folder may not be writable by the service account)
        if (i.Windows) Str("unix_socket_directories", "");
        // memory
        Set("shared_buffers", MemUnit(sharedBuffers));
        Set("effective_cache_size", MemUnit(effectiveCache));
        Set("work_mem", MemUnit(workMem));
        Set("maintenance_work_mem", MemUnit(maintenance));
        Set("autovacuum_work_mem", MemUnit(Math.Min(maintenance, 512)));
        // Windows needs the "Lock pages in memory" privilege for huge pages
        Set("huge_pages", i.Windows ? "off" : "try");
        // each module's migration runs in one transaction and creates many tables and indexes
        Set("max_locks_per_transaction", "128");
        // write-ahead log and checkpoints
        Set("wal_buffers", ram >= 8 * Gb ? "32MB" : "16MB");
        Set("min_wal_size", laptop ? "256MB" : "1GB");
        Set("max_wal_size", maxWal);
        Set("checkpoint_timeout", "15min");
        Set("checkpoint_completion_target", "0.9");
        Set("wal_compression", "on");
        // banking data: a committed transaction is on disk
        Set("synchronous_commit", "on");
        // planner and disk (SSD or SAN assumed; Windows has no posix_fadvise and refuses non-zero values)
        Set("random_page_cost", "1.1");
        Set("effective_io_concurrency", i.Windows ? "0" : "200");
        Set("maintenance_io_concurrency", i.Windows ? "0" : "100");
        Set("default_statistics_target", "200");
        // short OLTP statements: compiling them costs more than it saves
        Set("jit", "off");
        // parallelism (vector index builds and reports use it)
        Set("max_worker_processes", I(Math.Max(8, cores)));
        Set("max_parallel_workers", I(Math.Max(2, cores / 2)));
        Set("max_parallel_workers_per_gather", laptop || cores < 8 ? "1" : "2");
        Set("max_parallel_maintenance_workers", I(Math.Clamp(cores / 4, 1, 4)));
        // autovacuum for busy tables (the job queue, the audit log, process tokens)
        Set("autovacuum_max_workers", cores >= 8 ? "4" : "3");
        Set("autovacuum_naptime", "30s");
        Set("autovacuum_vacuum_scale_factor", "0.05");
        Set("autovacuum_vacuum_insert_scale_factor", "0.05");
        Set("autovacuum_analyze_scale_factor", "0.02");
        Set("autovacuum_vacuum_cost_limit", "2000");
        // a transaction left open by mistake never holds locks for long
        Str("idle_in_transaction_session_timeout", "10min");
        Str("timezone", "UTC");
        Str("lc_messages", "C");
        // statistics and slow statements (the admin's health page reads pg_stat_statements)
        Str("shared_preload_libraries", "pg_stat_statements");
        Set("pg_stat_statements.max", "5000");
        Set("pg_stat_statements.track", "top");
        Set("track_io_timing", "on");
        Set("logging_collector", "on");
        Str("log_directory", "log");
        Str("log_filename", "postgresql-%a.log");
        Set("log_rotation_age", "1d");
        Set("log_rotation_size", "0");
        Set("log_truncate_on_rotation", "on");
        Str("log_line_prefix", "%m [%p] %q%u@%d ");
        Set("log_min_duration_statement", "1000");
        Set("log_checkpoints", "on");
        Set("log_lock_waits", "on");
        Set("log_temp_files", "10240");
        Str("log_autovacuum_min_duration", "10s");
        // statements are logged without their values: people's data never lands in the PostgreSQL log
        Set("log_parameter_max_length", "0");
        Set("log_parameter_max_length_on_error", "0");
        return s;
    }

    /// <summary>PostgreSQL memory units: GB when the value is whole gigabytes, else MB.</summary>
    public static string MemUnit(long mb)
    {
        var m = Math.Max(1, mb);
        return m >= Gb && m % Gb == 0 ? I(m / Gb) + "GB" : I(m) + "MB";
    }

    public static string RenderTuning(PgTuneInput input, IReadOnlyList<KeyValuePair<string, string>> settings, DateTime? generatedUtc = null)
    {
        var sb = new StringBuilder();
        sb.Append("# Generated by `raval setup` - do not edit: it is rewritten on every setup and upgrade.\n");
        sb.Append("# Your own settings go into raval-local.conf (included after this file and never rewritten).\n");
        sb.Append(CultureInfo.InvariantCulture, $"# machine: {input.RamMb} MB RAM, {input.Cores} logical processors, profile {input.Tier}, AI {(input.AiEnabled ? "on" : "off")}, application pool {input.PoolSize}\n");
        sb.Append(CultureInfo.InvariantCulture, $"# generated: {(generatedUtc ?? DateTime.UtcNow):yyyy-MM-dd HH:mm:ss} UTC\n\n");
        var width = settings.Max(kv => kv.Key.Length);
        foreach (var (k, v) in settings) sb.Append(k.PadRight(width)).Append(" = ").Append(v).Append('\n');
        return sb.ToString();
    }

    public const string LocalTemplate =
        "# Your own PostgreSQL settings for Raval: kept on upgrades and applied after raval-tuning.conf.\n" +
        "# Example: work_mem = 128MB\n";

    /// <summary>postgresql.conf with the two include lines present exactly once, at the end (they win over initdb's values).</summary>
    public static string WithIncludes(string conf)
    {
        var lines = conf.Replace("\r\n", "\n").Split('\n').Where(l => !Includes.Contains(l.Trim()) && l.Trim() != Mark).ToList();
        while (lines.Count > 0 && lines[^1].Trim().Length == 0) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines.Concat(["", Mark, .. Includes, ""]));
    }

    /// <summary>pg_hba.conf: connections from this machine only, SCRAM passwords, nothing else.</summary>
    public static string HbaConf() => string.Join('\n',
        "# Raval: PostgreSQL accepts connections from this machine only, with SCRAM passwords.",
        "# Rewritten by `raval setup`.",
        "# TYPE  DATABASE  USER  ADDRESS        METHOD",
        "local   all       all                  scram-sha-256",
        "host    all       all   127.0.0.1/32   scram-sha-256",
        "host    all       all   ::1/128        scram-sha-256",
        "");

    private static string I(long v) => v.ToString(CultureInfo.InvariantCulture);
}
