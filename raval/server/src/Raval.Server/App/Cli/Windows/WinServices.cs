using System.ComponentModel;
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

    public static int Pid(string name) => Look(name).ProcessId;

    /// <summary>Stops the service and waits for it. A service that is still starting cannot receive a stop (the service
    /// control manager refuses it while it is "start pending", and RavalDB stays there for a whole crash recovery):
    /// that start is waited for first, up to <paramref name="startPendingWait"/> (default 10 minutes). After
    /// <paramref name="timeout"/> the service's process tree is ended.</summary>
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
            if (look.Status is null or ServiceControllerStatus.Stopped)
            {
                log.Info($"service {name} stopped");
                return;
            }
        }
        using var sc = new ServiceController(name);
        try { if (look.Status != ServiceControllerStatus.StopPending) sc.Stop(); }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception)
        {
            log.Warn($"{name} did not accept the stop request: {e.InnerException?.Message ?? e.Message}");
        }
        try { sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout); }
        catch (System.ServiceProcess.TimeoutException)
        {
            var pid = Pid(name);
            log.Warn($"service {name} did not stop within {timeout.TotalSeconds:0} s" + (pid > 0 ? $": ending its process {pid}" : ""));
            if (pid > 0)
            {
                try { System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { /* exited meanwhile */ }
            }
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        }
        log.Info($"service {name} stopped");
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
    /// stays pending while any program holds a handle to it) - also one pg_ctl register created.</summary>
    public static void CreateOrUpdate(string name, string binPath, string account, bool delayedStart, string? dependsOn, string displayName, string description, InstallLog log)
    {
        var exists = Exists(name);
        var args = new List<string> { exists ? "config" : "create", name, "binPath=", binPath, "start=", delayedStart ? "delayed-auto" : "auto", "obj=", account, "DisplayName=", displayName };
        if (dependsOn is not null) args.AddRange(["depend=", dependsOn]);
        Proc.Run(Sc, args, log);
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
        Stop(name, log, stopTimeout ?? TimeSpan.FromSeconds(120));
        Proc.Run(Sc, ["delete", name], log, new ProcOptions { OkCodes = [0, 1060, 1072] });
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Exists(name) && DateTime.UtcNow < until) Thread.Sleep(500);
        if (Exists(name)) log.Warn($"service {name} is marked for deletion: it disappears once the Services console (or another program holding it) is closed, or after a restart");
        else log.Info($"service {name} removed");
    }
}

/// <summary>An event source of the Application log: RavalDB's events show their text through PostgreSQL's message file
/// (pgevent.dll: event 0 is "%1"), so they need no message DLL of their own.</summary>
[SupportedOSPlatform("windows")]
internal static class WinEventLog
{
    private const string Key = @"SYSTEM\CurrentControlSet\Services\EventLog\Application";

    public static void Register(string source, string? messageFile, InstallLog log)
    {
        if (messageFile is null || !File.Exists(messageFile))
        {
            log.Info($"no PostgreSQL message file (pgevent.dll): events of {source} show with Windows' \"description cannot be found\" note");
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

    public static void Remove(string source, InstallLog log)
    {
        try { Registry.LocalMachine.DeleteSubKeyTree($@"{Key}\{source}", throwOnMissingSubKey: false); }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            log.Warn($"event log source {source} not removed: {e.Message}");
        }
    }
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
