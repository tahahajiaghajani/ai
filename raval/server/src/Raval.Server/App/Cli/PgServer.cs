using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;

namespace Raval.App.Install;

/// <summary>The bundled PostgreSQL: version checks, initdb, configuration files, readiness, and the superuser's
/// part of the setup (the application's role, its database and the extensions only a superuser may create).</summary>
internal static partial class PgServer
{
    public static string Exe(string binDir, string name) => Path.Combine(binDir, OperatingSystem.IsWindows() ? name + ".exe" : name);

    [GeneratedRegex(@"\(PostgreSQL\)\s+(\d+)")]
    private static partial Regex VersionPattern();

    /// <summary>The major version of the PostgreSQL programs in <paramref name="binDir"/> (postgres --version).</summary>
    public static int BinariesMajor(string binDir, InstallLog log)
    {
        var r = Proc.Run(Exe(binDir, "postgres"), ["--version"], log, new ProcOptions { Timeout = TimeSpan.FromSeconds(60) });
        var m = VersionPattern().Match(r.Output);
        if (!m.Success) throw new SetupException($"unexpected output of postgres --version: {r.Output.Trim()}");
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    /// <summary>The major version of the cluster in <paramref name="dataDir"/> (PG_VERSION), or null when there is none.</summary>
    public static int? ClusterMajor(string dataDir)
    {
        var f = Path.Combine(dataDir, "PG_VERSION");
        if (!File.Exists(f)) return null;
        return int.TryParse(File.ReadAllText(f).Trim().Split('.')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>
    /// initdb: UTF8, SCRAM passwords, data checksums; the superuser's password through a file only the current account
    /// can read (never on a command line). Locale: ICU «fa-IR» as the default collation (Persian alphabetical order)
    /// and a real LC_CTYPE — with LC_CTYPE=C PostgreSQL 17's pg_trgm and full-text parser treat every Persian letter
    /// as a non-word character (show_trgm('سلام') is empty), so trigram search would find nothing in Persian. On
    /// Windows any locale works with UTF8 (PostgreSQL converts through UTF-16). Falls back without ICU, then to C.
    /// </summary>
    public static string InitCluster(string binDir, string dataDir, string superuser, string password, InstallLog log)
    {
        Directory.CreateDirectory(dataDir);
        var pwfile = Path.Combine(Path.GetTempPath(), "raval-initdb-" + Guid.NewGuid().ToString("N") + ".txt");
        File.WriteAllText(pwfile, password + "\n", new UTF8Encoding(false));
        try
        {
            string[] common = ["-D", dataDir, "-U", superuser, "--pwfile=" + pwfile, "-E", "UTF8", "--auth=scram-sha-256", "--data-checksums"];
            var attempts = LocaleAttempts(OperatingSystem.IsWindows());
            for (var i = 0; i < attempts.Count; i++)
            {
                var (label, args) = attempts[i];
                try
                {
                    Proc.Run(Exe(binDir, "initdb"), [.. common, .. args], log, new ProcOptions { Timeout = TimeSpan.FromMinutes(10) });
                    log.Info($"initdb locale: {label}");
                    if (i == attempts.Count - 1)
                        log.Warn("PostgreSQL uses LC_CTYPE=C: trigram (fuzzy) search will not match Persian words; full-text and vector search still work.");
                    return label;
                }
                catch (Exception e) when (i < attempts.Count - 1)
                {
                    log.Warn($"initdb with {label} failed ({e.Message.Split('\n')[0]}); trying the next locale setup");
                    // initdb removes what it created in an existing folder; make sure nothing is left for the next attempt
                    foreach (var entry in Directory.EnumerateFileSystemEntries(dataDir))
                    {
                        try { if (Directory.Exists(entry)) Directory.Delete(entry, true); else File.Delete(entry); } catch { }
                    }
                }
            }
            throw new InvalidOperationException("initdb failed");
        }
        finally
        {
            try { File.Delete(pwfile); } catch { /* removed by the system's temp cleanup */ }
        }
    }

    /// <summary>The locale setups tried in order (pure, tested).</summary>
    public static IReadOnlyList<(string Label, string[] Args)> LocaleAttempts(bool windows)
    {
        var ctype = windows ? "en-US" : "C.UTF-8";
        return
        [
            ($"ICU fa-IR collation, LC_CTYPE {ctype}", ["--locale=C", $"--lc-ctype={ctype}", "--locale-provider=icu", "--icu-locale=fa-IR"]),
            ($"libc C collation, LC_CTYPE {ctype}", ["--locale=C", $"--lc-ctype={ctype}"]),
            ("libc C (no Unicode character classes)", ["--locale=C"]),
        ];
    }

    /// <summary>raval-tuning.conf (rewritten), raval-local.conf (created once), the include lines of postgresql.conf and pg_hba.conf.</summary>
    public static void WriteConfig(string dataDir, PgTuneInput input, InstallLog log)
    {
        var settings = PgConfig.Tune(input);
        var utf8 = new UTF8Encoding(false);
        File.WriteAllText(Path.Combine(dataDir, PgConfig.TuningFile), PgConfig.RenderTuning(input, settings), utf8);
        var local = Path.Combine(dataDir, PgConfig.LocalFile);
        if (!File.Exists(local)) File.WriteAllText(local, PgConfig.LocalTemplate, utf8);
        var conf = Path.Combine(dataDir, "postgresql.conf");
        File.WriteAllText(conf, PgConfig.WithIncludes(File.Exists(conf) ? File.ReadAllText(conf) : ""), utf8);
        File.WriteAllText(Path.Combine(dataDir, "pg_hba.conf"), PgConfig.HbaConf(), utf8);
        string V(string k) => settings.First(s => s.Key == k).Value;
        log.Info($"PostgreSQL tuned for {input.RamMb} MB / {input.Cores} cores ({input.Tier}, AI {(input.AiEnabled ? "on" : "off")}): " +
                 $"shared_buffers {V("shared_buffers")}, effective_cache_size {V("effective_cache_size")}, work_mem {V("work_mem")}, " +
                 $"maintenance_work_mem {V("maintenance_work_mem")}, max_connections {V("max_connections")}, port {input.Port} on 127.0.0.1");
    }

    public static string ConnectionString(string host, int port, string database, string user, string? password, int timeoutSeconds = 10) =>
        new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Database = database,
            Username = user,
            Password = password,
            Timeout = timeoutSeconds,
            CommandTimeout = 300,
            Pooling = false,
            ApplicationName = "raval setup",
        }.ConnectionString;

    /// <summary>Waits until the server accepts this login (it may still be starting or recovering). A rejected password
    /// fails at once.</summary>
    public static async Task WaitReady(string connectionString, TimeSpan timeout, InstallLog log, Func<bool>? stillStarting = null)
    {
        var until = DateTime.UtcNow + timeout;
        var last = "";
        while (DateTime.UtcNow < until)
        {
            try
            {
                await using var c = new NpgsqlConnection(connectionString);
                await c.OpenAsync();
                await c.ExecuteScalarAsync<int>("select 1");
                return;
            }
            catch (PostgresException e) when (e.SqlState is "28P01" or "28000")
            {
                throw new SetupException($"PostgreSQL rejected the login of {new NpgsqlConnectionStringBuilder(connectionString).Username}: {e.MessageText}");
            }
            catch (Exception e) when (e is NpgsqlException or System.Net.Sockets.SocketException or TimeoutException or IOException)
            {
                last = e.Message;
            }
            if (stillStarting is not null && !stillStarting()) break;
            await Task.Delay(1000);
        }
        throw new SetupException($"PostgreSQL did not accept connections within {timeout.TotalSeconds:0} s: {last}");
    }

    private static string Ident(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";
    private static string Literal(string s) => "'" + s.Replace("'", "''") + "'";

    /// <summary>As the superuser: the application's login role (password from raval.json), its database (owned by it,
    /// UTF8) and the extensions. Idempotent: every setup and upgrade runs it before the migrations.</summary>
    public static async Task<Dictionary<string, string>> Bootstrap(RavalOptions cfg, string adminUser, string adminPassword, IReadOnlyList<string> extensions, InstallLog log)
    {
        var user = cfg.Db.Username;
        var db = cfg.Db.Database;
        await using (var c = new NpgsqlConnection(ConnectionString(cfg.Db.Host, cfg.Db.Port, "postgres", adminUser, adminPassword)))
        {
            await c.OpenAsync();
            if (!user.Equals(adminUser, StringComparison.Ordinal))
            {
                var roleExists = await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_roles where rolname = @r)", new { r = user });
                // the password is set from raval.json on every run (raval.json is the source of truth)
                await c.ExecuteAsync($"{(roleExists ? "alter" : "create")} role {Ident(user)} with login password {Literal(cfg.Db.Password ?? "")}");
                log.Info(roleExists ? $"role {user} updated" : $"role {user} created");
                try { await c.ExecuteAsync($"grant pg_read_all_stats to {Ident(user)}"); }
                catch (PostgresException e) { log.Warn($"pg_read_all_stats not granted to {user}: {e.MessageText}"); }
            }
            var dbExists = await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_database where datname = @d)", new { d = db });
            if (!dbExists)
            {
                await c.ExecuteAsync($"create database {Ident(db)} owner {Ident(user)} encoding 'UTF8' template template0");
                log.Info($"database {db} created (owner {user})");
            }
            else await c.ExecuteAsync($"alter database {Ident(db)} owner to {Ident(user)}");
        }
        NpgsqlConnection.ClearAllPools();
        var versions = new Dictionary<string, string>();
        await using (var c = new NpgsqlConnection(ConnectionString(cfg.Db.Host, cfg.Db.Port, db, adminUser, adminPassword)))
        {
            await c.OpenAsync();
            foreach (var ext in extensions)
            {
                try
                {
                    await c.ExecuteAsync($"create extension if not exists {Ident(ext)}");
                    // a newer bundled version (an upgrade of the installer) is applied to the database too
                    await c.ExecuteAsync($"alter extension {Ident(ext)} update");
                }
                catch (PostgresException e) when (ext == "pg_stat_statements")
                {
                    log.Warn($"extension {ext} is not available ({e.MessageText}): query statistics stay off");
                    continue;
                }
                catch (PostgresException e)
                {
                    throw new SetupException($"extension {ext} could not be created in {db}: {e.MessageText}" +
                        (ext == "vector" ? " (pgvector is missing from this PostgreSQL)" : ""));
                }
            }
            foreach (var (name, version) in await c.QueryAsync<(string, string)>("select extname::text, extversion::text from pg_extension order by 1"))
                versions[name] = version;
        }
        log.Info("extensions: " + string.Join(", ", versions.Select(kv => $"{kv.Key} {kv.Value}")));
        return versions;
    }

    /// <summary>For error messages: the last lines of the newest PostgreSQL log file (&lt;cluster&gt;\log) and of the
    /// database service's own log there (db-service.log: why the service stopped, what PostgreSQL wrote before its
    /// logging collector started).</summary>
    public static string? TailLog(string dataDir, int lines = 15)
    {
        var parts = new List<string>();
        foreach (var file in new[] { NewestServerLog(dataDir), Path.Combine(dataDir, "log", DbServicePlan.LogFile) })
        {
            if (file is null || !File.Exists(file)) continue;
            try { parts.Add($"{file}:{Environment.NewLine}{string.Join(Environment.NewLine, TailFile(file, lines))}"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* not readable by this account */ }
        }
        return parts.Count == 0 ? null : string.Join(Environment.NewLine, parts);
    }

    /// <summary>The newest log file PostgreSQL wrote in &lt;cluster&gt;\log (not the database service's own).</summary>
    public static string? NewestServerLog(string dataDir)
    {
        try
        {
            var dir = new DirectoryInfo(Path.Combine(dataDir, "log"));
            if (!dir.Exists) return null;
            return dir.GetFiles("*.log").Where(f => !f.Name.Equals(DbServicePlan.LogFile, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()?.FullName;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The last non-empty lines of a log file that may still be written to (only its last 64 KB are read).</summary>
    public static List<string> TailFile(string path, int lines)
    {
        const int window = 64 * 1024;
        using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var cut = s.Length > window;
        if (cut) s.Seek(-window, SeekOrigin.End);
        using var r = new StreamReader(s, Encoding.UTF8);
        var all = r.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (cut && all.Count > 0) all.RemoveAt(0); // the window starts inside a line
        return [.. all.Where(l => l.Trim().Length > 0).TakeLast(lines)];
    }
}
