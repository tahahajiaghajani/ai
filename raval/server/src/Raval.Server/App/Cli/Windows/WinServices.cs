using System.ComponentModel;
using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Win32;

namespace Raval.App.Install;

/// <summary>A look at a service: its state, or why there is none (<see cref="Missing"/>: it does not exist).</summary>
internal readonly record struct ServiceLook(ServiceControllerStatus? Status, int Error, string? Reason, int ProcessId)
{
    /// <summary>ERROR_SERVICE_DOES_NOT_EXIST: the only error that means there is no such service.</summary>
    public bool Missing => Error == 1060;
}

/// <summary>What asking the service control manager to start a service gave.</summary>
internal enum StartRequest { Sent, AlreadyRunning, Missing, NoRight, Refused }

/// <summary>Windows services of an installation: created and configured with sc.exe (virtual account, start mode,
/// dependency, recovery), started and stopped through the service control manager.</summary>
[SupportedOSPlatform("windows")]
internal static class WinServices
{
    private static string Sc => Path.Combine(Environment.SystemDirectory, "sc.exe");

    /// <summary>The service's state through the service control manager, with the exact error when it cannot be read
    /// (ServiceController reports every failure as "no such service" and throws a bare Win32Exception for others).</summary>
    public static ServiceLook Look(string name)
    {
        using var scm = new SafeScHandle(Win32.OpenSCManagerW(null, null, Win32.SC_MANAGER_CONNECT));
        if (scm.IsInvalid) return Failed("the service control manager cannot be opened");
        using var service = new SafeScHandle(Win32.OpenServiceW(scm, name, Win32.SERVICE_QUERY_STATUS));
        if (service.IsInvalid) return Failed($"service {name} cannot be opened");
        if (!Win32.QueryServiceStatusEx(service, Win32.SC_STATUS_PROCESS_INFO, out var status, Marshal.SizeOf<Win32.SERVICE_STATUS_PROCESS>(), out _))
            return Failed($"the state of service {name} cannot be read");
        return new ServiceLook((ServiceControllerStatus)status.dwCurrentState, 0, null, status.dwProcessId);

        static ServiceLook Failed(string what)
        {
            var error = Marshal.GetLastPInvokeError();
            return new ServiceLook(null, error, $"{what}: {new Win32Exception(error).Message}", 0);
        }
    }

    public static bool Exists(string name) => !Look(name).Missing;

    /// <summary>The service's state, null when it does not exist or cannot be read.</summary>
    public static ServiceControllerStatus? Status(string name) => Look(name).Status;

    /// <summary>The account a service runs as (e.g. NT SERVICE\Raval).</summary>
    public static string? Account(string name) => ServiceValue(name, "ObjectName");

    /// <summary>The command line the service runs (binPath).</summary>
    public static string? BinPath(string name) => ServiceValue(name, "ImagePath");

    private static string? ServiceValue(string name, string value)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            return k?.GetValue(value) as string;
        }
        catch { return null; }
    }

    /// <summary>auto, delayed-auto, manual or disabled.</summary>
    public static string? StartMode(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            var mode = sc.StartType;
            if (mode != ServiceStartMode.Automatic) return mode.ToString().ToLowerInvariant();
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            return k?.GetValue("DelayedAutostart") is int d && d == 1 ? "delayed-auto" : "auto";
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception) { return null; }
    }

    /// <summary>
    /// Keeps Windows from starting the service until <see cref="Release"/> or setup configures it again: its start type
    /// becomes disabled, and the one it had is recorded in the service's Parameters key. A restart Windows' recovery has
    /// already queued then fails with ERROR_SERVICE_DISABLED (System event 7032) instead of running raval.exe and
    /// PostgreSQL from the program folder in the middle of an upgrade, a setup or maintenance: RavalDB stops with an error
    /// after every crash and every failed start, Windows starts it again 5 s, 15 s or 60 s later, and neither stopping it
    /// nor changing its recovery actions cancels that restart (starting Raval starts RavalDB too, so both are held).
    /// True when this call disabled the service; false when there is none or it is disabled already.
    /// </summary>
    public static bool Hold(string name, InstallLog log)
    {
        var current = StartMode(name);
        if (!ServiceStartPlan.Disable(current)) return false;
        try { SetHeldMode(name, ServiceStartPlan.Record(current, HeldMode(name))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.Warn($"the start type of {name} ({current}) could not be recorded ({e.Message}): `raval service start` gives it setup's");
        }
        var r = Proc.Run(Sc, ["config", name, "start=", ServiceStartPlan.Disabled], log, new ProcOptions { Quiet = true, Check = false });
        if (r.ExitCode != 0)
        {
            ClearHold(name, log);
            log.Warn($"service {name} could not be held (sc config start= disabled exited with code {r.ExitCode}: {r.Tail(3)}): a restart Windows' recovery has already planned may still start it");
            return false;
        }
        log.Info($"service {name} is held (start type disabled, was {current}): Windows starts it again only after `raval service start` or setup");
        return true;
    }

    /// <summary>Undoes <see cref="Hold"/>: a service that is still disabled gets the start type recorded then; with
    /// <paramref name="enable"/> (`raval service start`, which must be able to start it) a disabled one without a record
    /// gets setup's, <paramref name="setupMode"/>. A service someone gave another start type meanwhile keeps it.</summary>
    public static void Release(string name, string setupMode, InstallLog log, bool enable)
    {
        var current = StartMode(name);
        if (current is null) return;
        var recorded = HeldMode(name);
        if (ServiceStartPlan.OnRelease(current, recorded, setupMode, enable) is { } mode)
        {
            var r = Proc.Run(Sc, ["config", name, "start=", ServiceStartPlan.ScWord(mode)], log, new ProcOptions { Quiet = true, Check = false });
            if (r.ExitCode != 0)
            {
                log.Warn($"service {name} stays disabled: its start type could not be set to {mode} (sc config exited with code {r.ExitCode}: {r.Tail(3)})");
                return;
            }
            log.Info(ServiceStartPlan.Valid(recorded)
                ? $"service {name} is no longer held (start type {mode} again)"
                : $"service {name} was disabled: it gets setup's start type {mode}, so that it can start");
        }
        if (recorded is not null) ClearHold(name, log);
    }

    /// <summary>The start type <see cref="Hold"/> recorded, or null when the service is not held.</summary>
    public static string? HeldMode(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(ParametersKey(name));
            return k?.GetValue(HeldValue) as string;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return null; }
    }

    /// <summary>The hold's record lives with the service (its Parameters key goes when the service is deleted).</summary>
    private const string HeldValue = "StartTypeBeforeHold";

    private static string ParametersKey(string name) => $@"SYSTEM\CurrentControlSet\Services\{name}\Parameters";

    private static void SetHeldMode(string name, string? mode)
    {
        if (mode is null)
        {
            using var k = Registry.LocalMachine.OpenSubKey(ParametersKey(name), writable: true);
            k?.DeleteValue(HeldValue, throwOnMissingValue: false);
            return;
        }
        using var key = Registry.LocalMachine.CreateSubKey(ParametersKey(name), writable: true);
        key.SetValue(HeldValue, mode, RegistryValueKind.String);
    }

    private static void ClearHold(string name, InstallLog log)
    {
        try { SetHeldMode(name, null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            log.Warn($"the record of the start type {name} had before it was held could not be removed: {e.Message}");
        }
    }

    /// <summary>Whether this account may start the service (OpenService with SERVICE_START); null when that cannot be
    /// told (no such service, or the service control manager cannot be reached).</summary>
    public static bool? CanStart(string name)
    {
        using var scm = new SafeScHandle(Win32.OpenSCManagerW(null, null, Win32.SC_MANAGER_CONNECT));
        if (scm.IsInvalid) return null;
        using var service = new SafeScHandle(Win32.OpenServiceW(scm, name, Win32.SERVICE_START));
        if (!service.IsInvalid) return true;
        return Marshal.GetLastPInvokeError() == Win32.ERROR_ACCESS_DENIED ? false : null;
    }

    /// <summary>Asks the service control manager to start the service. Opening it with the start right and starting it
    /// are told apart: only a denied OpenService means this account was not granted the right
    /// (<see cref="StartRequest.NoRight"/>); StartService failing (even with "access denied", e.g. when Windows cannot
    /// run its program) is <see cref="StartRequest.Refused"/>.</summary>
    public static (StartRequest Result, string? Reason) RequestStart(string name)
    {
        using var scm = new SafeScHandle(Win32.OpenSCManagerW(null, null, Win32.SC_MANAGER_CONNECT));
        if (scm.IsInvalid) return (StartRequest.Refused, "the service control manager cannot be opened: " + LastError());
        using var service = new SafeScHandle(Win32.OpenServiceW(scm, name, Win32.SERVICE_START | Win32.SERVICE_QUERY_STATUS));
        if (service.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            var reason = new Win32Exception(error).Message;
            return error switch
            {
                Win32.ERROR_SERVICE_DOES_NOT_EXIST => (StartRequest.Missing, reason),
                Win32.ERROR_ACCESS_DENIED => (StartRequest.NoRight, reason),
                _ => (StartRequest.Refused, $"service {name} cannot be opened: {reason}"),
            };
        }
        if (Win32.StartServiceW(service, 0, IntPtr.Zero)) return (StartRequest.Sent, null);
        var startError = Marshal.GetLastPInvokeError();
        return startError == Win32.ERROR_SERVICE_ALREADY_RUNNING
            ? (StartRequest.AlreadyRunning, null)
            : (StartRequest.Refused, $"Windows did not start {name}: {new Win32Exception(startError).Message} (error {startError})");
    }

    private static string LastError() => new Win32Exception(Marshal.GetLastPInvokeError()).Message;

    /// <summary>Stops the service and waits for it; the callers hold it first (<see cref="Hold"/>). A service that is
    /// still starting cannot receive a stop (the service control manager refuses it while it is "start pending", and
    /// RavalDB stays there for a whole crash recovery): that start is waited for first, up to
    /// <paramref name="startPendingWait"/> (default 10 minutes), and the stop is sent as soon as the service runs. After
    /// <paramref name="timeout"/> the service's own process is ended (<see cref="EndProcess"/>); this never throws for a
    /// service that does not stop, so the caller still ends the installation's processes.</summary>
    public static void Stop(string name, InstallLog log, TimeSpan timeout, TimeSpan? startPendingWait = null)
    {
        var look = Look(name);
        if (look.Missing || look.Status is ServiceControllerStatus.Stopped) return;
        if (look.Status is null)
        {
            log.Warn($"service {name} is not stopped: {look.Reason}");
            return;
        }
        log.Info($"stopping service {name}");
        if (look.Status == ServiceControllerStatus.StartPending)
        {
            var limit = startPendingWait ?? TimeSpan.FromMinutes(10);
            log.Info($"{name} is still starting: waiting up to {limit.TotalMinutes:0} min until it runs (a starting service cannot be stopped)");
            var until = DateTime.UtcNow + limit;
            while (look.Status == ServiceControllerStatus.StartPending && DateTime.UtcNow < until)
            {
                Thread.Sleep(1000);
                look = Look(name);
            }
        }
        var deadline = DateTime.UtcNow + timeout;
        var asked = look.Status == ServiceControllerStatus.StopPending;
        int? refused = null;
        while (true)
        {
            if (look.Missing || look.Status == ServiceControllerStatus.Stopped)
            {
                log.Info($"service {name} stopped");
                return;
            }
            // a running (or paused) service takes the stop; one still starting gets it once it runs
            if (!asked && look.Status is ServiceControllerStatus.Running or ServiceControllerStatus.Paused)
            {
                if (RequestStop(name) is not { } error) asked = true;
                else if (refused != error)
                {
                    refused = error;
                    log.Warn($"{name} did not accept the stop request: {new Win32Exception(error).Message} (error {error})");
                }
            }
            if (DateTime.UtcNow >= deadline) break;
            Thread.Sleep(1000);
            look = Look(name);
        }
        EndProcess(name, log, timeout);
    }

    /// <summary>Sends the service (only it: the callers stop the services that depend on it first) the stop control;
    /// null when it took it or does not run, else the error.</summary>
    private static int? RequestStop(string name)
    {
        using var scm = new SafeScHandle(Win32.OpenSCManagerW(null, null, Win32.SC_MANAGER_CONNECT));
        if (scm.IsInvalid) return Marshal.GetLastPInvokeError();
        using var service = new SafeScHandle(Win32.OpenServiceW(scm, name, Win32.SERVICE_STOP));
        if (service.IsInvalid) return Marshal.GetLastPInvokeError();
        if (Win32.ControlService(service, Win32.SERVICE_CONTROL_STOP, out _)) return null;
        var error = Marshal.GetLastPInvokeError();
        return error == Win32.ERROR_SERVICE_NOT_ACTIVE ? null : error;
    }

    /// <summary>
    /// The last resort of a stop that did not finish within <paramref name="waited"/>: the service's own process is
    /// ended, and RavalDB's job object ends every PostgreSQL process with it (Raval's job ends its llama-server
    /// processes). That needs SeDebugPrivilege: a virtual account's processes grant administrators no access of their
    /// own. The process is opened first and ended only while the service control manager still names it as the
    /// service's (which keeps its own handle to it until it has recorded the end), so a process that took over the ID of
    /// one that ended is never hit. Windows counts this as a crash: held (<see cref="Hold"/>), the service is not started
    /// again by its recovery. A service that is still not stopped a minute later is logged, not thrown about.
    /// </summary>
    private static void EndProcess(string name, InstallLog log, TimeSpan waited)
    {
        var look = Look(name);
        var pid = look.ProcessId;
        log.Warn($"service {name} did not stop within {waited.TotalSeconds:0} s ({look.Status?.ToString() ?? look.Reason})" + (pid > 0 ? $": ending its process {pid}" : ""));
        if (pid > 0)
        {
            if (StartMode(name) != ServiceStartPlan.Disabled)
                log.Warn($"{name} is not held: Windows counts the end of its process as a crash and may start it again");
            var r = WinProcesses.WithDebugPrivilege(() => WinProcesses.End(pid, _ => Look(name) is { Status: { } now } after && now != ServiceControllerStatus.Stopped && after.ProcessId == pid
                ? null : $"it is no longer the process of service {name}", TimeSpan.FromSeconds(30), withCommandLine: false), log.Info);
            if (r.Outcome == ProcessEndOutcome.Failed) log.Warn($"the process of service {name} could not be ended ({r.Description}): {r.Reason}");
            else if (r.Outcome == ProcessEndOutcome.Ended) log.Info($"ended the process of service {name}: {r.Description}");
        }
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (true)
        {
            look = Look(name);
            if (look.Missing || look.Status == ServiceControllerStatus.Stopped)
            {
                log.Info($"service {name} stopped");
                return;
            }
            if (DateTime.UtcNow >= until) break;
            Thread.Sleep(1000);
        }
        log.Warn($"service {name} is still {look.Status?.ToString() ?? look.Reason}: going on without it stopped");
    }

    /// <summary>Starts the service and waits until it runs; a service that stops again fails with <paramref name="diagnose"/>'s text.</summary>
    public static void Start(string name, InstallLog log, TimeSpan timeout, Func<string?>? diagnose = null)
    {
        var look = Look(name);
        if (look.Status == ServiceControllerStatus.Running) return;
        log.Info($"starting service {name}");
        if (look.Status == ServiceControllerStatus.StopPending)
        {
            var until = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (look.Status == ServiceControllerStatus.StopPending && DateTime.UtcNow < until)
            {
                Thread.Sleep(1000);
                look = Look(name);
            }
        }
        if (look.Status != ServiceControllerStatus.StartPending)
        {
            var (result, reason) = RequestStart(name);
            if (result is StartRequest.Missing or StartRequest.NoRight or StartRequest.Refused)
                throw new SetupException($"service {name} could not be started: {reason}" + Suffix(diagnose));
        }
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < timeout)
        {
            Thread.Sleep(1000);
            look = Look(name);
            if (look.Status == ServiceControllerStatus.Running)
            {
                log.Info($"service {name} is running");
                return;
            }
            // a few seconds of grace: right after the request the state may still read "stopped"
            if (look.Status == ServiceControllerStatus.Stopped && DateTime.UtcNow - started > TimeSpan.FromSeconds(5)) break;
        }
        throw new SetupException($"service {name} did not start (state: {look.Status?.ToString() ?? look.Reason})" + Suffix(diagnose));
    }

    private static string Suffix(Func<string?>? diagnose)
    {
        try { return diagnose?.Invoke() is { Length: > 0 } d ? Environment.NewLine + d : ""; }
        catch { return ""; }
    }

    /// <summary>Creates the service, or updates an existing one in place (never deleted and recreated: a deletion
    /// stays pending while any program holds a handle to it) - also one pg_ctl register created. Its start type is
    /// setup's again, so a hold ends here.</summary>
    public static void CreateOrUpdate(string name, string binPath, string account, bool delayedStart, string? dependsOn, string displayName, string description, InstallLog log)
    {
        var exists = Exists(name);
        var args = new List<string> { exists ? "config" : "create", name, "binPath=", binPath, "start=", ServiceStartPlan.SetupMode(delayedStart), "obj=", account, "DisplayName=", displayName };
        if (dependsOn is not null) args.AddRange(["depend=", dependsOn]);
        Proc.Run(Sc, args, log);
        if (exists && HeldMode(name) is not null) ClearHold(name, log);
        Describe(name, displayName, description, log);
        SetRecovery(name, log);
    }

    private static void Describe(string name, string displayName, string description, InstallLog log)
    {
        Proc.Run(Sc, ["description", name, description], log, new ProcOptions { Quiet = true });
        // the virtual account's SID is the service SID: make its type explicit
        Proc.Run(Sc, ["sidtype", name, "unrestricted"], log, new ProcOptions { Quiet = true, Check = false });
    }

    /// <summary>Restart after 5 s, 15 s and 60 s (then every 60 s); the failure count resets after a day. failureflag 1
    /// applies them also when the service stops itself with an error code: RavalDB (raval.exe db-service) does that when
    /// PostgreSQL ends on its own, Raval when it ends as failed.</summary>
    public static void SetRecovery(string name, InstallLog log)
    {
        Proc.Run(Sc, ["failure", name, "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/60000"], log, new ProcOptions { Quiet = true });
        var flag = Proc.Run(Sc, ["failureflag", name, "1"], log, new ProcOptions { Quiet = true, Check = false });
        if (flag.ExitCode != 0)
            log.Warn($"the recovery actions of {name} apply only when its process crashes (sc failureflag exited with code {flag.ExitCode}: {flag.Tail(3)})");
    }

    /// <summary>Lets the account with service SID <paramref name="sid"/> query and start service <paramref name="name"/>:
    /// Raval (NT SERVICE\Raval) starts RavalDB itself should it stay stopped although Windows' recovery should have
    /// started it (<see cref="DatabaseServiceWatch"/>). Idempotent; a failure only warns (Raval then ends as failed
    /// instead, so that Windows restarts both).</summary>
    public static void AllowStart(string name, string sid, InstallLog log)
    {
        var shown = Proc.Run(Sc, ["sdshow", name], null, new ProcOptions { Check = false, Timeout = TimeSpan.FromSeconds(30) });
        // sc sdshow prints an empty line, then the descriptor ("D:(...)S:(...)", sometimes with an owner and group first)
        var sddl = shown.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => l.Contains("D:", StringComparison.Ordinal) && l.Contains('('));
        if (shown.ExitCode != 0 || sddl is null)
        {
            log.Warn($"the permissions of service {name} could not be read (sc sdshow, exit code {shown.ExitCode}): {name} is started again by Windows' recovery only");
            return;
        }
        if (ServiceSddl.WithStart(sddl, sid) is not { } updated) return; // already granted
        var set = Proc.Run(Sc, ["sdset", name, updated], log, new ProcOptions { Quiet = true, Check = false });
        if (set.ExitCode != 0)
        {
            log.Warn($"the permissions of service {name} could not be changed (sc sdset, exit code {set.ExitCode}: {set.Tail(3)}): {name} is started again by Windows' recovery only");
            return;
        }
        log.Info($"service {name} may be started by {sid} (the application service starts it should Windows' recovery not)");
    }

    public static void Delete(string name, InstallLog log, TimeSpan? stopTimeout = null)
    {
        if (!Exists(name)) return;
        Hold(name, log); // a restart Windows has queued must not start it while it is being removed
        Stop(name, log, stopTimeout ?? TimeSpan.FromSeconds(120));
        Proc.Run(Sc, ["delete", name], log, new ProcOptions { OkCodes = [0, 1060, 1072] });
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Exists(name) && DateTime.UtcNow < until) Thread.Sleep(500);
        if (Exists(name)) log.Warn($"service {name} is marked for deletion: it disappears once the Services console (or another program holding it) is closed, or after a restart");
        else log.Info($"service {name} removed");
    }
}

/// <summary>An event source of the Application log. RavalDB writes its text as event 0, so any message file whose event 0
/// is "%1" shows it: Windows' own (<see cref="SystemMessageFile"/>, the .NET Framework's, which every event ID maps to
/// "%1"), or else PostgreSQL's pgevent.dll. Not a file of the program folder when that can be avoided: whatever shows the
/// events (Event Viewer, a monitoring agent, Get-WinEvent) keeps the message file loaded, and an upgrade or an
/// uninstallation could then not replace or remove it.</summary>
[SupportedOSPlatform("windows")]
internal static class WinEventLog
{
    private const string Key = @"SYSTEM\CurrentControlSet\Services\EventLog\Application";

    /// <summary>The .NET Framework 4's generic message file, part of every supported Windows (written unexpanded).</summary>
    public const string SystemMessageFile = @"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\EventLogMessages.dll";

    /// <summary>The message file to register: <see cref="SystemMessageFile"/> when it is there, else the first of
    /// <paramref name="fallbacks"/> that exists (null: none).</summary>
    public static string? MessageFile(params string[] fallbacks) =>
        File.Exists(Environment.ExpandEnvironmentVariables(SystemMessageFile)) ? SystemMessageFile : fallbacks.FirstOrDefault(File.Exists);

    public static void Register(string source, string? messageFile, InstallLog log)
    {
        if (messageFile is null || !File.Exists(Environment.ExpandEnvironmentVariables(messageFile)))
        {
            log.Info($"no event message file (EventLogMessages.dll or pgevent.dll): events of {source} show with Windows' \"description cannot be found\" note");
            return;
        }
        try
        {
            using var k = Registry.LocalMachine.CreateSubKey($@"{Key}\{source}", writable: true);
            k.SetValue("EventMessageFile", messageFile, RegistryValueKind.ExpandString);
            k.SetValue("TypesSupported", 7, RegistryValueKind.DWord);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            log.Warn($"event log source {source} not registered ({e.Message}): its events show without their text formatting");
        }
    }

    /// <summary>When <paramref name="source"/> last wrote to the Application log after <paramref name="since"/> (UTC), or
    /// null when it has not; throws when the log cannot be read, and when <paramref name="ct"/> cancels the reading. The
    /// log is read from its newest event back to <see cref="Slack"/> before <paramref name="since"/> and no further (at most
    /// <see cref="MaxRead"/> events), so it costs the events written since about then, however long the log is kept. The
    /// log keeps its events in the order they arrived, not in the order of their times: another source's event dated
    /// before <paramref name="since"/> can arrive after this source's newer one (a manifest provider's events reach the
    /// log when their trace session flushes its buffers, and buffers of different processors may come out of order), so
    /// such an event does not end the reading. A source that reports its events one at a time, as RavalDB does
    /// (<see cref="DbServiceLog"/>), has them in their order: the call that reports one returns once it is stored, with
    /// the time it was made (MS-EVEN, ElfrReportEventW). So the first of its events read is its newest.</summary>
    public static DateTime? Newest(string source, DateTime since, CancellationToken ct = default)
    {
        var oldest = since > DateTime.MinValue + Slack ? since - Slack : DateTime.MinValue;
        using var reader = new EventLogReader(new EventLogQuery("Application", PathType.LogName) { ReverseDirection = true });
        // a log service that stops answering must hold neither the watch nor Raval's stop: ReadEvent() waits for ever (EvtNext
        // with INFINITE), so each read has a limit (ERROR_TIMEOUT throws), and a cancelled query ends the pending read with
        // ERROR_CANCELLED (an OperationCanceledException); a callback that threw would fail the cancellation, Raval's stop
        using var cancel = ct.Register(() =>
        {
            try { reader.CancelReading(); }
            catch (Exception) { /* the pending read ends at its limit */ }
        });
        for (var read = 0; read < MaxRead; read++)
        {
            ct.ThrowIfCancellationRequested();
            using var e = reader.ReadEvent(ReadTimeout);
            if (e is null) return null; // the log's oldest event was read
            if (e.TimeCreated?.ToUniversalTime() is not { } at) continue;
            if (string.Equals(e.ProviderName, source, StringComparison.OrdinalIgnoreCase)) return at > since ? at : null;
            if (at <= oldest) return null;
        }
        return null;
    }

    /// <summary>The most events <see cref="Newest"/> reads back.</summary>
    public const int MaxRead = 20_000;

    /// <summary>How far before the time it is given <see cref="Newest"/> reads on: far longer than an event takes to reach
    /// the log (a trace session flushes its buffers every second or few).</summary>
    public static readonly TimeSpan Slack = TimeSpan.FromMinutes(2);

    /// <summary>The longest <see cref="Newest"/> waits for the log service's next events.</summary>
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);

    public static void Remove(string source, InstallLog log)
    {
        try { Registry.LocalMachine.DeleteSubKeyTree($@"{Key}\{source}", throwOnMissingSubKey: false); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            log.Warn($"event log source {source} not removed: {e.Message}");
        }
    }
}

/// <summary>The start types of the installation's services around a hold (any operating system, so they are tested
/// anywhere): <see cref="WinServices.Hold"/> disables a service and records the start type it had,
/// <see cref="WinServices.Release"/> gives it back. Start types as <see cref="WinServices.StartMode"/> reads them: auto,
/// delayed-auto, manual, disabled.</summary>
internal static class ServiceStartPlan
{
    public const string Disabled = "disabled";

    /// <summary>The start type setup gives a service: RavalDB starts with Windows, Raval (which depends on it) delayed.</summary>
    public static string SetupMode(bool delayed) => delayed ? "delayed-auto" : "auto";

    /// <summary>A hold disables a service that exists and is not disabled yet.</summary>
    public static bool Disable(string? current) => current is not null && current != Disabled;

    /// <summary>The start type a hold records: the current one; a service that is disabled already keeps the record it
    /// has (a second `raval service stop` must not record "disabled").</summary>
    public static string? Record(string? current, string? recorded) => Disable(current) ? current : recorded;

    /// <summary>The start type a release sets, or null for none. Only a service that is still disabled gets one: the
    /// recorded type, or with <paramref name="enable"/> (`raval service start`, which must be able to start it) setup's
    /// <paramref name="setupMode"/>; a service someone gave another start type meanwhile keeps that.</summary>
    public static string? OnRelease(string? current, string? recorded, string setupMode, bool enable) =>
        current != Disabled ? null : Valid(recorded) ? recorded : enable ? setupMode : null;

    /// <summary>A start type a hold may record and a release may set.</summary>
    public static bool Valid(string? mode) => mode is "auto" or "delayed-auto" or "manual";

    /// <summary>sc.exe's word for a start type ("demand" for manual).</summary>
    public static string ScWord(string mode) => mode == "manual" ? "demand" : mode;
}

/// <summary>Security descriptors of services in SDDL (any operating system, so the edit is tested anywhere).</summary>
internal static class ServiceSddl
{
    /// <summary>Query config and status, enumerate dependents, start, interrogate, user-defined control, read control:
    /// enough to start a service and follow it, not to stop, reconfigure or delete it.</summary>
    public const string StartRights = "CCLCSWRPLOCRRC";

    /// <summary><paramref name="sddl"/> with an allow entry for <paramref name="sid"/> that includes starting the
    /// service, or null when it already has one. The entry goes at the end of the DACL (before a SACL "S:").</summary>
    public static string? WithStart(string sddl, string sid)
    {
        var dacl = sddl.IndexOf("D:", StringComparison.Ordinal);
        if (dacl < 0) throw new FormatException($"no DACL in \"{sddl}\"");
        var sacl = sddl.IndexOf(")S:", dacl, StringComparison.Ordinal);
        var end = sacl >= 0 ? sacl + 1 : sddl.Length;
        var entries = sddl[dacl..end];
        foreach (var ace in entries.Split('(', StringSplitOptions.RemoveEmptyEntries).Select(a => a.TrimEnd(')')))
        {
            var parts = ace.Split(';');
            if (parts.Length == 6 && parts[0] == "A" && string.Equals(parts[5], sid, StringComparison.OrdinalIgnoreCase) && parts[2].Contains("RP", StringComparison.Ordinal))
                return null;
        }
        return sddl.Insert(end, $"(A;;{StartRights};;;{sid})");
    }
}
