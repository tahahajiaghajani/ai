using System.Globalization;
using System.Text;

namespace Raval.App.Install;

/// <summary>Why the database service stopped: it decides the exit code Windows' service recovery acts on.</summary>
internal enum DbServiceEnd
{
    /// <summary>A stop an administrator, setup or Windows' shutdown asked for.</summary>
    Requested,
    /// <summary>PostgreSQL's server process ended while it ran.</summary>
    PostgresEnded,
    /// <summary>PostgreSQL's server process ended before it accepted connections.</summary>
    StartFailed,
    /// <summary>The cluster or postgres.exe is not there (a volume that is not mounted yet).</summary>
    Missing,
}

/// <summary>How a stop of PostgreSQL goes on after the fast shutdown request.</summary>
internal enum StopStep { Wait, Immediate, Kill }

/// <summary>The lines of postmaster.pid that tell whether the server is ready (PostgreSQL's pidfile.h).</summary>
internal sealed record PidFile(int Pid, string DataDir, long StartTime, int Port, string Status);

/// <summary>A process and its program's full path (null when it cannot be read).</summary>
internal readonly record struct ProcessImage(int Pid, string? Image);

/// <summary>
/// The decisions of the database service that need no Windows, so they are tested anywhere. RavalDB is `raval.exe
/// db-service` (<see cref="DbServiceHost"/>): it runs PostgreSQL's server process (postmaster) in a job object that
/// ends every PostgreSQL process with it, ends leftovers of this installation before each start, and stops with an
/// error code when PostgreSQL ends on its own, so that Windows' recovery actions for RavalDB start it again.
/// </summary>
internal static class DbServicePlan
{
    /// <summary>The internal verb of raval.exe that runs as the service RavalDB.</summary>
    public const string Verb = "db-service";

    /// <summary>The service's own log in &lt;cluster&gt;\log, next to PostgreSQL's: what the service did, and what the
    /// server process wrote to stderr before its logging collector took over.</summary>
    public const string LogFile = "db-service.log";

    /// <summary>ERROR_PROCESS_ABORTED, "The process terminated unexpectedly." (System event 7024 shows this text).</summary>
    public const int ProcessAborted = 1067;

    /// <summary>ERROR_PATH_NOT_FOUND: the cluster folder or postgres.exe is missing.</summary>
    public const int PathNotFound = 3;

    /// <summary>PostgreSQL's fast shutdown (SIGINT: active sessions are ended, then a shutdown checkpoint).</summary>
    public const int SigInt = 2;
    /// <summary>PostgreSQL's immediate shutdown (SIGQUIT: no checkpoint, crash recovery at the next start).</summary>
    public const int SigQuit = 3;

    /// <summary>A stop asked of the service: the fast shutdown gets this long, then an immediate shutdown
    /// <see cref="ImmediateShutdownLimit"/>, then every process is ended (setup waits 3 minutes for the service).</summary>
    public static readonly TimeSpan FastShutdownLimit = TimeSpan.FromSeconds(150);
    public static readonly TimeSpan ImmediateShutdownLimit = TimeSpan.FromSeconds(10);
    /// <summary>Windows' shutdown gives a service about 20 s (its own stop request is not extendable).</summary>
    public static readonly TimeSpan SystemShutdownLimit = TimeSpan.FromSeconds(12);
    public static readonly TimeSpan SystemShutdownImmediateLimit = TimeSpan.FromSeconds(3);
    /// <summary>After the server process ended, PostgreSQL's last processes (the logging collector writes the final
    /// lines once the server process is gone) and the console host get this long to end by themselves before the job
    /// object ends them; within Windows' shutdown <see cref="SystemShutdownJobDrain"/>, which fits its 20 s.</summary>
    public static readonly TimeSpan JobDrain = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan SystemShutdownJobDrain = TimeSpan.FromSeconds(2);

    /// <summary>How long the installation commands wait for RavalDB to run: a start after a crash replays the
    /// write-ahead log first, which can take minutes on a large server.</summary>
    public static readonly TimeSpan StartWait = TimeSpan.FromMinutes(10);
    /// <summary>How long they wait for it to stop (more than the service's own fast + immediate shutdown).</summary>
    public static readonly TimeSpan StopWait = TimeSpan.FromMinutes(3);

    /// <summary>The exit code RavalDB reports when it stops: 0 only for a stop that was asked for; anything else is an
    /// error, so that Windows' recovery actions (restart after 5 s, 15 s, then every minute) apply.</summary>
    public static int ExitCode(DbServiceEnd end) => end switch
    {
        DbServiceEnd.Requested => 0,
        DbServiceEnd.Missing => PathNotFound,
        _ => ProcessAborted,
    };

    /// <summary>What it means that the server process ended: a stop that was asked for, a failed start, or a crash.</summary>
    public static DbServiceEnd WhenPostmasterEnded(bool stopRequested, bool wasReady) =>
        stopRequested ? DbServiceEnd.Requested : wasReady ? DbServiceEnd.PostgresEnded : DbServiceEnd.StartFailed;

    /// <summary>
    /// What an entry of the database service's log writes to its own file and to the Application event log.
    /// <paramref name="details"/> - PostgreSQL's last log lines, which can quote values of the data (a unique violation's
    /// "Key (...)=(...)", a NOT NULL or CHECK violation's "Failing row contains (...)") - go to db-service.log only, in
    /// the cluster's log folder that only the service account, Administrators and SYSTEM may read; the event log, which
    /// interactive users and Event Log Readers read and which is often forwarded to a central collector, gets the message
    /// and <paramref name="where"/> the details are.
    /// </summary>
    public static (string File, string Event) LogTexts(string message, string? details, string where) =>
        string.IsNullOrWhiteSpace(details)
            ? (message, message)
            : ($"{message}\n{details}", $"{message}\n(PostgreSQL's last log lines are not copied here, as they can quote data: they are in {where})");

    /// <summary>The wait hint reported while PostgreSQL starts: a minute more than it has taken so far, so a long crash
    /// recovery keeps a growing estimate (pg_ctl grows its hint as well; a fixed one makes service programs give up).</summary>
    public static TimeSpan StartWaitHint(TimeSpan elapsed) => TimeSpan.FromSeconds(60) + (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);

    /// <summary>The next step of a stop <paramref name="elapsed"/> after the fast shutdown request: an immediate shutdown
    /// once <paramref name="fastLimit"/> has passed, then ending every process after <paramref name="immediateLimit"/>.</summary>
    public static StopStep StopNext(TimeSpan elapsed, bool immediateSent, TimeSpan fastLimit, TimeSpan immediateLimit)
    {
        if (elapsed >= fastLimit + immediateLimit) return StopStep.Kill;
        if (elapsed >= fastLimit && !immediateSent) return StopStep.Immediate;
        return StopStep.Wait;
    }

    // ----- command lines ---------------------------------------------------------------------------------------------

    /// <summary>The service's command line (binPath): `"&lt;install&gt;\raval.exe" db-service --data-dir "&lt;data&gt;"`, and
    /// --pgdata when the cluster is not &lt;data&gt;\db (the service account cannot read raval.json, so the command line
    /// carries what it needs).</summary>
    public static string ServiceCommandLine(string ravalExe, string dataDir, string clusterDir)
    {
        var line = $"{Quote(ravalExe)} {Verb} --data-dir {Quote(dataDir)}";
        if (!SameWindowsPath(clusterDir, WindowsJoin(dataDir, "db"))) line += $" --pgdata {Quote(clusterDir)}";
        return line;
    }

    /// <summary>The server process's command line, as pg_ctl runservice starts it.</summary>
    public static string PostmasterCommandLine(string postgresExe, string clusterDir) => $"{Quote(postgresExe)} -D {Quote(clusterDir)}";

    /// <summary>A command line pg_ctl register wrote (`"…\pg_ctl.exe" runservice -N …`): an installation from before
    /// raval.exe ran the database service.</summary>
    public static bool IsPgCtlService(string? binPath) =>
        binPath is not null && binPath.Contains("pg_ctl", StringComparison.OrdinalIgnoreCase) && binPath.Contains(" runservice", StringComparison.OrdinalIgnoreCase);

    /// <summary>One argument for a Windows command line, always quoted (the rules of CommandLineToArgvW and the C
    /// runtime: backslashes are doubled only before a quote, including the closing one).</summary>
    public static string Quote(string arg)
    {
        var sb = new StringBuilder(arg.Length + 2).Append('"');
        var backslashes = 0;
        foreach (var c in arg)
        {
            if (c == '\\')
            {
                backslashes++;
                continue;
            }
            if (c == '"')
            {
                sb.Append('\\', backslashes * 2 + 1).Append('"');
                backslashes = 0;
                continue;
            }
            sb.Append('\\', backslashes).Append(c);
            backslashes = 0;
        }
        return sb.Append('\\', backslashes * 2).Append('"').ToString();
    }

    // ----- processes -------------------------------------------------------------------------------------------------

    /// <summary>A Windows path as QueryFullProcessImageName or a command line gives it, made comparable: no quotes, no
    /// \\?\ prefix, backslashes, no trailing separator.</summary>
    public static string NormalizeWindowsPath(string path)
    {
        var p = path.Trim().Trim('"').Replace('/', '\\');
        if (p.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) p = @"\\" + p[8..];
        else if (p.StartsWith(@"\\?\", StringComparison.Ordinal) || p.StartsWith(@"\??\", StringComparison.Ordinal)) p = p[4..];
        while (p.Length > 3 && p.EndsWith('\\')) p = p[..^1];
        return p;
    }

    /// <summary>Two Windows paths name the same file (case does not matter on Windows).</summary>
    public static bool SameWindowsPath(string? a, string? b) =>
        a is not null && b is not null && string.Equals(NormalizeWindowsPath(a), NormalizeWindowsPath(b), StringComparison.OrdinalIgnoreCase);

    public static string WindowsJoin(string folder, params string[] parts)
    {
        var p = NormalizeWindowsPath(folder);
        foreach (var part in parts) p = p.TrimEnd('\\') + "\\" + part.Trim('\\', '/');
        return p;
    }

    /// <summary>postgres.exe of THIS installation: the processes whose program is exactly <paramref name="postgresExe"/>
    /// (never another PostgreSQL installation, whatever it is called), except <paramref name="keep"/>.</summary>
    public static List<int> Leftovers(IEnumerable<ProcessImage> processes, string postgresExe, IReadOnlyCollection<int>? keep = null) =>
        processes.Where(p => SameWindowsPath(p.Image, postgresExe) && (keep is null || !keep.Contains(p.Pid))).Select(p => p.Pid).Distinct().ToList();

    // ----- readiness -------------------------------------------------------------------------------------------------

    /// <summary>postmaster.pid (PostgreSQL 10 and later): PID, data directory, start time (Unix seconds), port, socket
    /// directory, listen address, shared memory key, status; null when it is not complete enough yet.</summary>
    public static PidFile? ParsePidFile(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        if (lines.Length < 3 || !int.TryParse(lines[0].Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pid)) return null;
        if (!long.TryParse(lines[2].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var start)) return null;
        var port = lines.Length > 3 && int.TryParse(lines[3].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : 0;
        var status = lines.Length > 7 ? lines[7].Trim() : "";
        return new PidFile(pid, lines[1].Trim(), start, port, status);
    }

    /// <summary>The server process this service started (<paramref name="postmasterPid"/>, launched at
    /// <paramref name="launchedUnixSeconds"/>) accepts connections: postmaster.pid is its own (not one an earlier
    /// server left with a reused process ID) and says "ready" (or "standby", as pg_ctl accepts).</summary>
    public static bool Ready(PidFile? file, int postmasterPid, long launchedUnixSeconds) =>
        file is not null && file.Pid == postmasterPid && file.StartTime >= launchedUnixSeconds - 2 && file.Status is "ready" or "standby";
}
