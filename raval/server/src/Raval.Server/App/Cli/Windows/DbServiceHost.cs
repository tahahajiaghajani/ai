using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using Microsoft.Extensions.Hosting.WindowsServices;
using Raval.Core.Persian;

namespace Raval.App.Install;

/// <summary>`raval db-service --data-dir DIR [--pgdata DIR]`: the Windows service RavalDB (registered by raval setup).
/// Handled before any web host is built: it loads nothing of the server.</summary>
internal static class DbServiceCommand
{
    public const string Usage = """
        raval db-service --data-dir DIR [--pgdata DIR]
          Internal: what the Windows service RavalDB runs (raval setup registers it). It runs PostgreSQL in a job object,
          ends leftover postgres.exe processes of this installation before each start, and stops with an error when
          PostgreSQL ends on its own, so that Windows' service recovery starts it again. Use `raval service` instead.
        """;

    public static int Run(string[] args)
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine($"raval {DbServicePlan.Verb} is the Windows service of the bundled PostgreSQL; here PostgreSQL runs on its own.");
            return 2;
        }
        return RunService(args);
    }

    [SupportedOSPlatform("windows")]
    private static int RunService(string[] args)
    {
        var names = InstallNames.Current;
        string dataDir, cluster;
        try
        {
            var given = Cli.Option(args, "--data-dir");
            if (string.IsNullOrWhiteSpace(given)) throw new UsageException("--data-dir is missing");
            dataDir = InstallPaths.Normalize(given);
            cluster = Cli.Option(args, "--pgdata") is { Length: > 0 } c ? InstallPaths.Normalize(c) : Path.Combine(dataDir, "db");
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine("error: " + e.Message);
            Console.Error.WriteLine(Usage);
            return 2;
        }
        if (!WindowsServiceHelpers.IsWindowsService())
        {
            Console.Error.WriteLine($"raval {DbServicePlan.Verb} runs as the Windows service {names.DbService}: use `raval service start` (or restart).");
            return 2;
        }
        var postgres = PgServer.Exe(Path.Combine(InstallPaths.Normalize(AppContext.BaseDirectory), names.PgsqlFolder, "bin"), "postgres");
        using var log = DbServiceLog.Open(names.DbService, cluster);
        var service = new DbServiceHost(names.DbService, postgres, cluster, log);
        try
        {
            ServiceBase.Run(service);
        }
        catch (Exception e)
        {
            // a failed start: OnStart logged why and reported the exit code to the service control manager
            log.Info($"{names.DbService} ends ({e.GetType().Name})");
            return service.ExitCode != 0 ? service.ExitCode : 1;
        }
        return service.ExitCode;
    }
}

/// <summary>Raised for a start the service cannot make (the exit code tells Windows' recovery what happened);
/// <see cref="Details"/> (PostgreSQL's last log lines) go to db-service.log only.</summary>
internal sealed class DbServiceException(DbServiceEnd end, string message, string? details = null) : Exception(message)
{
    public DbServiceEnd End { get; } = end;
    public string? Details { get; } = details;
}

/// <summary>
/// RavalDB: PostgreSQL's server process under this service, in a job object that ends every PostgreSQL process with it.
/// <list type="bullet">
/// <item>Before each start, postgres.exe processes of this installation (by program path) that are still there are
/// ended: after a crash they keep the cluster's shared memory and port, and no new server could start.</item>
/// <item>The start waits until postmaster.pid says the server accepts connections, asking the service control manager
/// for more time as long as it takes (a crash recovery may take minutes), then reports Running.</item>
/// <item>When the server process ends without a stop request, the job ends whatever is left (also a child created
/// suspended in that moment), the reason and PostgreSQL's last log lines are logged, and the service stops with exit
/// code 1067, so that the recovery actions setup configures (restart after 5 s, 15 s, then every minute) apply.</item>
/// <item>A stop asks for a fast shutdown, escalates to an immediate one and finally ends the job.</item>
/// </list>
/// The service's log is &lt;cluster&gt;\log\db-service.log (with what PostgreSQL wrote before its logging collector
/// started); errors and warnings also go to the Application event log (source RavalDB), without PostgreSQL's log lines.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DbServiceHost : ServiceBase
{
    private readonly string _postgresExe;
    private readonly string _cluster;
    private readonly DbServiceLog _log;
    private readonly ManualResetEvent _stopRequested = new(false);
    private readonly Lock _gate = new();
    private PgJob? _job;
    private Postmaster? _pm;
    private DateTime _readyUtc;
    private bool _ended;

    public DbServiceHost(string serviceName, string postgresExe, string cluster, DbServiceLog log)
    {
        ServiceName = serviceName;
        CanStop = true;
        CanShutdown = true;
        CanPauseAndContinue = false;
        AutoLog = false; // our own log says more, and the event source needs no .NET registration
        _postgresExe = postgresExe;
        _cluster = cluster;
        _log = log;
    }

    protected override void OnStart(string[] args)
    {
        try
        {
            StartPostgres();
        }
        catch (Exception e)
        {
            var end = e is DbServiceException d ? d.End : DbServiceEnd.StartFailed;
            ExitCode = DbServicePlan.ExitCode(end);
            _log.Error($"{ServiceName} did not start: {(e is DbServiceException or InvalidOperationException ? e.Message : e.ToString())}" +
                       $"{Environment.NewLine}{ServiceName} stops with exit code {ExitCode}, so that Windows' service recovery tries again.",
                (e as DbServiceException)?.Details);
            lock (_gate)
            {
                _ended = true;
                CloseJob(DbServicePlan.JobDrain);
            }
            throw;
        }
    }

    private void StartPostgres()
    {
        var clock = Stopwatch.StartNew();
        Extend(DbServicePlan.StartWaitHint(TimeSpan.Zero));
        _log.Info($"{ServiceName} (raval {AppInfo.Version}) starts PostgreSQL: {_postgresExe} -D {_cluster}");
        if (_log.Problem is { } problem) _log.Warn(problem);
        if (!File.Exists(_postgresExe))
            throw new DbServiceException(DbServiceEnd.Missing, $"{_postgresExe} does not exist: repair the installation (run its installer again)");
        if (!File.Exists(Path.Combine(_cluster, "PG_VERSION")))
            throw new DbServiceException(DbServiceEnd.Missing, $"{_cluster} holds no PostgreSQL cluster (PG_VERSION is missing): a volume that is not there yet, or a moved data folder (run raval setup)");

        EndLeftovers();
        Extend(DbServicePlan.StartWaitHint(clock.Elapsed));
        _job = PgJob.Create();
        _pm = PgLauncher.Start(_postgresExe, _cluster, _log.File, _job, m => _log.Warn(m));
        _log.Info($"PostgreSQL's server process {_pm.Pid} runs in {ServiceName}'s job object (every PostgreSQL process ends with the service)");

        var pidFile = Path.Combine(_cluster, "postmaster.pid");
        var launched = new DateTimeOffset(_pm.LaunchedUtc).ToUnixTimeSeconds();
        var nextHint = TimeSpan.Zero;
        var nextNote = TimeSpan.FromSeconds(30);
        while (true)
        {
            if (_pm.Exited.WaitOne(250))
                throw new DbServiceException(DbServiceEnd.StartFailed,
                    $"PostgreSQL's server process {_pm.Pid} ended while starting (exit code {Code(_pm.ExitCode)}). {EndRest()}", Tail());
            if (DbServicePlan.Ready(DbServicePlan.ParsePidFile(ReadShared(pidFile)), _pm.Pid, launched)) break;
            if (clock.Elapsed >= nextHint)
            {
                // no fixed limit: a crash recovery replays the write-ahead log for as long as it needs
                Extend(DbServicePlan.StartWaitHint(clock.Elapsed));
                nextHint = clock.Elapsed + TimeSpan.FromSeconds(2);
            }
            if (clock.Elapsed >= nextNote)
            {
                _log.Info($"PostgreSQL is still starting after {clock.Elapsed.TotalSeconds:0} s (after a crash it replays the write-ahead log first): {LastServerLogLine()}");
                nextNote += TimeSpan.FromSeconds(30);
            }
        }
        _readyUtc = DateTime.UtcNow;
        _log.Info($"PostgreSQL accepts connections (server process {_pm.Pid}, started in {clock.Elapsed.TotalSeconds:0.0} s)", eventLog: true);
        new Thread(Watch) { IsBackground = true, Name = "PostgreSQL watch" }.Start();
    }

    /// <summary>Waits for the server process to end or for a stop request.</summary>
    private void Watch()
    {
        try
        {
            if (WaitHandle.WaitAny([_pm!.Exited, _stopRequested]) != 0 || _stopRequested.WaitOne(0)) return;
            PostmasterEnded();
        }
        catch (Exception e)
        {
            _log.Error($"the watch of PostgreSQL failed: {e}");
            ExitCode = DbServicePlan.ProcessAborted;
            // ending this process ends the job too, and Windows' recovery starts the service again
            Environment.Exit(DbServicePlan.ProcessAborted);
        }
    }

    private void PostmasterEnded()
    {
        var pm = _pm!;
        string rest;
        lock (_gate)
        {
            if (_stopRequested.WaitOne(0)) return; // a stop that was asked for handles it
            _ended = true;
            rest = EndRest();
        }
        var code = pm.ExitCode;
        var ran = DateTime.UtcNow - _readyUtc;
        var end = DbServicePlan.WhenPostmasterEnded(stopRequested: false, wasReady: true);
        _log.Error($"PostgreSQL's server process {pm.Pid} ended unexpectedly (exit code {Code(code)}) after running {Duration(ran)}. {rest}" +
                   $"{Environment.NewLine}{ServiceName} stops with exit code {DbServicePlan.ExitCode(end)}, so that Windows' service recovery starts it again (after 5 s, 15 s, then every minute).",
            Tail());
        // ServiceBase reports Running only after OnStart returned: a stop before that would be overwritten
        WaitUntilReportedRunning();
        ExitCode = DbServicePlan.ExitCode(end);
        Stop();
    }

    protected override void OnStop()
    {
        lock (_gate)
        {
            _stopRequested.Set();
            if (!_ended)
            {
                ExitCode = 0;
                StopPostgres(DbServicePlan.FastShutdownLimit, DbServicePlan.ImmediateShutdownLimit, extend: true);
            }
            Extend(DbServicePlan.JobDrain + TimeSpan.FromSeconds(15)); // the drain, then up to 10 s for the job's end
            CloseJob(DbServicePlan.JobDrain);
        }
        if (ExitCode == 0) _log.Info($"{ServiceName} stopped", eventLog: true);
        else _log.Info($"{ServiceName} stopped with exit code {ExitCode}");
    }

    /// <summary>Windows shuts down: the service has about 20 s and cannot ask for more.</summary>
    protected override void OnShutdown()
    {
        lock (_gate)
        {
            _stopRequested.Set();
            if (!_ended)
            {
                ExitCode = 0;
                StopPostgres(DbServicePlan.SystemShutdownLimit, DbServicePlan.SystemShutdownImmediateLimit, extend: false);
            }
            CloseJob(DbServicePlan.SystemShutdownJobDrain);
        }
        _log.Info($"{ServiceName} stopped for Windows' shutdown");
    }

    private void StopPostgres(TimeSpan fastLimit, TimeSpan immediateLimit, bool extend)
    {
        var pm = _pm;
        if (pm is null || pm.HasExited) return;
        var clock = Stopwatch.StartNew();
        _log.Info($"stopping PostgreSQL: fast shutdown of server process {pm.Pid} (sessions end, then a checkpoint)");
        if (PgSignal.Send(pm.Pid, DbServicePlan.SigInt) is { } failed && !pm.HasExited)
        {
            _log.Warn($"the fast shutdown request did not reach PostgreSQL ({failed}): its processes are ended, the next start recovers from the write-ahead log");
            EndJob();
            return;
        }
        var immediate = false;
        while (!pm.Exited.WaitOne(1000))
        {
            if (extend) Extend(TimeSpan.FromSeconds(15));
            switch (DbServicePlan.StopNext(clock.Elapsed, immediate, fastLimit, immediateLimit))
            {
                case StopStep.Immediate:
                    immediate = true;
                    _log.Warn($"PostgreSQL did not finish its fast shutdown within {fastLimit.TotalSeconds:0} s: immediate shutdown (the next start recovers from the write-ahead log)");
                    if (PgSignal.Send(pm.Pid, DbServicePlan.SigQuit) is { } e) _log.Warn($"the immediate shutdown request did not reach PostgreSQL ({e})");
                    break;
                case StopStep.Kill:
                    _log.Warn($"PostgreSQL did not end within {(fastLimit + immediateLimit).TotalSeconds:0} s: its processes are ended, the next start recovers from the write-ahead log");
                    EndJob();
                    return;
            }
        }
        _log.Info($"PostgreSQL stopped ({(immediate ? "immediate" : "fast")} shutdown in {clock.Elapsed.TotalSeconds:0.0} s, exit code {Code(pm.ExitCode)})");
    }

    /// <summary>After the server process ended: its children notice and end by themselves within moments; one it created
    /// suspended right then (or one that hangs) never does, so after a short grace the job ends what is left.</summary>
    private string EndRest()
    {
        if (_job is null) return "";
        if (_pm is { InJob: false })
        {
            Thread.Sleep(2000);
            EndLeftovers("after its server process ended");
            return "PostgreSQL ran outside the job object: what was left of it was ended by program path.";
        }
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (_job.Active() > 0 && DateTime.UtcNow < until) Thread.Sleep(100);
        var left = Report(_job.ProcessIds());
        if (left.Count == 0) return "Every PostgreSQL process had ended.";
        var done = _job.Terminate(TimeSpan.FromSeconds(10));
        return $"{left.Count} process(es) still ran and {(done ? "were" : "are being")} ended with the job: {string.Join("; ", left)}.";
    }

    /// <summary>Ends every process in the job at once (the next start recovers from the write-ahead log).</summary>
    private void EndJob()
    {
        if (_job is null) return;
        if (_pm is { InJob: false })
        {
            EndLeftovers("to stop it");
            return;
        }
        var left = Report(_job.ProcessIds());
        _job.Terminate(TimeSpan.FromSeconds(10));
        if (left.Count > 0) _log.Warn($"ended with the job: {string.Join("; ", left)}");
    }

    /// <summary>Closing the job ends whatever is still in it. After a clean shutdown PostgreSQL's last processes (the
    /// logging collector writes the final lines when the server process is gone) and the console host end within
    /// moments: they get <paramref name="drain"/> before anything is ended, and only what still runs then is reported.</summary>
    private void CloseJob(TimeSpan drain)
    {
        if (_job is null) return;
        var until = DateTime.UtcNow + drain;
        while (_job.Active() > 0 && DateTime.UtcNow < until) Thread.Sleep(100);
        var left = Report(_job.ProcessIds());
        if (left.Count > 0)
        {
            _log.Warn($"{left.Count} process(es) were still in PostgreSQL's job and are ended with it: {string.Join("; ", left)}");
            _job.Terminate(TimeSpan.FromSeconds(10));
        }
        _job.Dispose();
        _job = null;
    }

    /// <summary>The processes of the job that still run, described for the log (the console host Windows gives PostgreSQL
    /// is left out, and so is a process that ended between the job's list and its description).</summary>
    private static List<string> Report(List<int> pids) =>
        [.. pids.Where(WinProcesses.StillRunning).Select(pid => WinProcesses.Describe(pid))
            .Where(d => !d.StartsWith("conhost.exe ", StringComparison.OrdinalIgnoreCase))];

    /// <summary>Ends postgres.exe processes of this installation that are still there (never another installation's:
    /// the program path must be this installation's pgsql\bin\postgres.exe, read again through the handle that ends the
    /// process, so an ID Windows gave to another program in between is never hit).</summary>
    private void EndLeftovers(string when = "before the start")
    {
        var leftovers = DbServicePlan.Leftovers(WinProcesses.Images("postgres"), _postgresExe);
        if (leftovers.Count == 0) return;
        var ended = new List<string>();
        var failed = new List<string>();
        foreach (var pid in leftovers)
        {
            Extend(DbServicePlan.StartWaitHint(TimeSpan.FromSeconds(30)));
            var r = WinProcesses.End(pid, h => WinProcesses.ImagePath(h) is { } image && DbServicePlan.SameWindowsPath(image, _postgresExe) ? null : "it is no longer this installation's postgres.exe",
                TimeSpan.FromSeconds(10));
            if (r.Outcome == ProcessEndOutcome.Ended) ended.Add(r.Description);
            else if (r.Outcome == ProcessEndOutcome.Failed) failed.Add($"{r.Description}: {r.Reason}");
        }
        if (ended.Count > 0)
            _log.Warn($"ended {ended.Count} postgres.exe process(es) of this installation {when} (left over, they keep the cluster's shared memory and port, so no server could start): {string.Join("; ", ended)}");
        if (failed.Count > 0)
            _log.Error($"{failed.Count} postgres.exe process(es) of this installation could not be ended and may keep PostgreSQL from starting (end them in Task Manager or restart Windows): {string.Join("; ", failed)}");
    }

    /// <summary>The service control manager shows Running only once ServiceBase reported it after OnStart.</summary>
    private void WaitUntilReportedRunning()
    {
        for (var i = 0; i < 150; i++)
        {
            if (WinServices.Look(ServiceName).Status is not ServiceControllerStatus.StartPending) return;
            Thread.Sleep(200);
        }
    }

    private void Extend(TimeSpan time)
    {
        try { RequestAdditionalTime(time); }
        catch (InvalidOperationException) { /* not in a pending state */ }
    }

    /// <summary>PostgreSQL's last log lines, for db-service.log only (<see cref="DbServicePlan.LogTexts"/>: they can quote
    /// values of the data, so they never go to the event log).</summary>
    private string? Tail()
    {
        var file = PgServer.NewestServerLog(_cluster);
        if (file is null) return null;
        try { return $"Last lines of {file}:{Environment.NewLine}{string.Join(Environment.NewLine, PgServer.TailFile(file, 15))}"; }
        catch (Exception e) { return $"{file} cannot be read: {e.Message}"; }
    }

    private string LastServerLogLine()
    {
        try { return PgServer.NewestServerLog(_cluster) is { } f ? PgServer.TailFile(f, 1).LastOrDefault() ?? "(its log is empty)" : "(no log yet)"; }
        catch (Exception e) { return $"(its log cannot be read: {e.Message})"; }
    }

    private static string? ReadShared(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(s);
            return r.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string Code(uint? code) => code is null ? "unknown" : code > 0xFFFF ? $"0x{code:X8}" : code.Value.ToString(CultureInfo.InvariantCulture);

    private static string Duration(TimeSpan t) => t.TotalHours >= 1 ? $"{t.TotalHours:0.0} h" : t.TotalMinutes >= 1 ? $"{t.TotalMinutes:0} min" : $"{t.TotalSeconds:0} s";

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _pm?.Dispose();
            _job?.Dispose();
            _stopRequested.Dispose();
        }
        base.Dispose(disposing);
    }
}

/// <summary>
/// The database service's log: &lt;cluster&gt;\log\db-service.log, opened for appending only, so PostgreSQL's stderr
/// (the same file, inherited) and these lines never overwrite each other; warnings and errors also go to the
/// Application event log under the source RavalDB (setup registers it with PostgreSQL's message file, which shows the
/// text as is), without their details: PostgreSQL's log lines can quote data, and the event log is read more widely
/// than the cluster's folder (<see cref="DbServicePlan.LogTexts"/>).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DbServiceLog : IDisposable
{
    private const long MaxBytes = 16L * 1024 * 1024;
    private readonly Lock _gate = new();
    private readonly SafeKernelHandle? _file;
    /// <summary>Where the details of an entry are, for the event log: this file, or without it the cluster's log folder.</summary>
    private readonly string _where;
    private IntPtr _events;

    private DbServiceLog(SafeKernelHandle? file, IntPtr events, string? problem, string where)
    {
        _file = file;
        _events = events;
        Problem = problem;
        _where = where;
    }

    /// <summary>The log file for PostgreSQL's stderr (null: there is none, PostgreSQL then writes to the event log).</summary>
    public SafeKernelHandle? File => _file;

    /// <summary>Why there is no log file.</summary>
    public string? Problem { get; }

    public static DbServiceLog Open(string source, string cluster)
    {
        var events = Win32.RegisterEventSourceW(null, source);
        var folder = Path.Combine(cluster, "log");
        if (!Directory.Exists(cluster)) return new DbServiceLog(null, events, $"{cluster} does not exist: no {DbServicePlan.LogFile} is written", folder);
        var path = Path.Combine(folder, DbServicePlan.LogFile);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxBytes) System.IO.File.Move(path, path + ".old", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* appended to as it is */ }
        var noInherit = new Win32.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<Win32.SECURITY_ATTRIBUTES>() };
        var file = new SafeKernelHandle(Win32.CreateFileW(path, Win32.FILE_APPEND_DATA | Win32.SYNCHRONIZE,
            Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE | Win32.FILE_SHARE_DELETE, ref noInherit, Win32.OPEN_ALWAYS, Win32.FILE_ATTRIBUTE_NORMAL, IntPtr.Zero));
        if (!file.IsInvalid) return new DbServiceLog(file, events, null, path);
        var error = new System.ComponentModel.Win32Exception().Message;
        file.Dispose();
        return new DbServiceLog(null, events, $"{path} cannot be written ({error}): PostgreSQL's early messages go to the event log", folder);
    }

    public void Info(string message, bool eventLog = false) => Write("INFO", message, null, eventLog ? Win32.EVENTLOG_INFORMATION_TYPE : null);
    public void Warn(string message) => Write("WARN", message, null, Win32.EVENTLOG_WARNING_TYPE);

    /// <summary>An error; <paramref name="details"/> (PostgreSQL's last log lines) are written to this file only.</summary>
    public void Error(string message, string? details = null) => Write("ERROR", message, details, Win32.EVENTLOG_ERROR_TYPE);

    private void Write(string level, string message, string? details, ushort? eventType)
    {
        var (fileText, eventText) = DbServicePlan.LogTexts(message, details, _where);
        lock (_gate)
        {
            if (_file is { IsInvalid: false, IsClosed: false })
            {
                var bytes = Encoding.UTF8.GetBytes($"{TehranClock.Format(DateTime.UtcNow, "yyyy-MM-dd HH:mm:ss.fff")} [{level}] {fileText.ReplaceLineEndings("\r\n")}\r\n");
                Win32.WriteFile(_file, bytes, bytes.Length, out _, IntPtr.Zero);
            }
            if (eventType is { } type && _events != IntPtr.Zero)
            {
                var text = eventText.ReplaceLineEndings("\r\n");
                Win32.ReportEventW(_events, type, 0, 0, IntPtr.Zero, 1, 0, [text.Length > 30000 ? text[..30000] : text], IntPtr.Zero);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _file?.Dispose();
            if (_events != IntPtr.Zero) Win32.DeregisterEventSource(_events);
            _events = IntPtr.Zero;
        }
    }
}
