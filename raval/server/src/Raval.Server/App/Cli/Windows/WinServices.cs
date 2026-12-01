using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Raval.App.Install;

/// <summary>Windows services of an installation: created and configured with sc.exe (virtual account, start mode,
/// dependency, recovery), started and stopped through the service control manager.</summary>
[SupportedOSPlatform("windows")]
internal static partial class WinServices
{
    private static string Sc => Path.Combine(Environment.SystemDirectory, "sc.exe");

    public static bool Exists(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            _ = sc.Status;
            return true;
        }
        catch (InvalidOperationException) { return false; }
    }

    public static ServiceControllerStatus? Status(string name)
    {
        try
        {
            using var sc = new ServiceController(name);
            return sc.Status;
        }
        catch (InvalidOperationException) { return null; }
    }

    /// <summary>The account a service runs as (e.g. NT SERVICE\Raval).</summary>
    public static string? Account(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{name}");
            return k?.GetValue("ObjectName") as string;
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
        catch (InvalidOperationException) { return null; }
    }

    [GeneratedRegex(@"^\s*PID\s*:\s*(\d+)", RegexOptions.Multiline)]
    private static partial Regex PidLine();

    public static int Pid(string name)
    {
        var r = Proc.Run(Sc, ["queryex", name], null, new ProcOptions { Check = false, Timeout = TimeSpan.FromSeconds(30) });
        var m = PidLine().Match(r.Output);
        return m.Success ? int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
    }

    public static void Stop(string name, InstallLog log, TimeSpan timeout)
    {
        using var sc = new ServiceController(name);
        try
        {
            sc.Refresh();
            if (sc.Status == ServiceControllerStatus.Stopped) return;
        }
        catch (InvalidOperationException) { return; }
        log.Info($"stopping service {name}");
        try { if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop(); }
        catch (InvalidOperationException e) { log.Warn($"{name} did not accept the stop request: {e.Message}"); }
        try { sc.WaitForStatus(ServiceControllerStatus.Stopped, timeout); }
        catch (System.ServiceProcess.TimeoutException)
        {
            var pid = Pid(name);
            log.Warn($"service {name} did not stop within {timeout.TotalSeconds:0} s" + (pid > 0 ? $": ending its process {pid}" : ""));
            if (pid > 0)
            {
                try { Process.GetProcessById(pid).Kill(entireProcessTree: true); } catch { /* exited meanwhile */ }
            }
            sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
        }
        log.Info($"service {name} stopped");
    }

    /// <summary>Starts the service and waits until it runs; a service that stops again fails with <paramref name="diagnose"/>'s text.</summary>
    public static void Start(string name, InstallLog log, TimeSpan timeout, Func<string?>? diagnose = null)
    {
        using var sc = new ServiceController(name);
        sc.Refresh();
        if (sc.Status == ServiceControllerStatus.Running) return;
        log.Info($"starting service {name}");
        try
        {
            if (sc.Status == ServiceControllerStatus.StopPending) sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(60));
            if (sc.Status != ServiceControllerStatus.StartPending) sc.Start();
        }
        catch (InvalidOperationException e)
        {
            var reason = e.InnerException?.Message ?? e.Message;
            throw new SetupException($"service {name} could not be started: {reason}" + Suffix(diagnose));
        }
        var started = DateTime.UtcNow;
        while (DateTime.UtcNow - started < timeout)
        {
            Thread.Sleep(1000);
            sc.Refresh();
            if (sc.Status == ServiceControllerStatus.Running)
            {
                log.Info($"service {name} is running");
                return;
            }
            // a few seconds of grace: right after the request the state may still read "stopped"
            if (sc.Status == ServiceControllerStatus.Stopped && DateTime.UtcNow - started > TimeSpan.FromSeconds(5)) break;
        }
        throw new SetupException($"service {name} did not start (state: {sc.Status})" + Suffix(diagnose));
    }

    private static string Suffix(Func<string?>? diagnose)
    {
        try { return diagnose?.Invoke() is { Length: > 0 } d ? Environment.NewLine + d : ""; }
        catch { return ""; }
    }

    /// <summary>Creates the service, or updates an existing one in place (never deleted and recreated: a deletion
    /// stays pending while any program holds a handle to it).</summary>
    public static void CreateOrUpdate(string name, string binPath, string account, bool delayedStart, string? dependsOn, string displayName, string description, InstallLog log)
    {
        var exists = Exists(name);
        var args = new List<string> { exists ? "config" : "create", name, "binPath=", binPath, "start=", delayedStart ? "delayed-auto" : "auto", "obj=", account, "DisplayName=", displayName };
        if (dependsOn is not null) args.AddRange(["depend=", dependsOn]);
        Proc.Run(Sc, args, log);
        Describe(name, displayName, description, log);
        SetRecovery(name, log);
    }

    /// <summary>A service registered by another tool (pg_ctl register): account, start mode, names and recovery; with
    /// <paramref name="binPath"/> its command line too (an upgrade into another program folder).</summary>
    public static void Configure(string name, string? binPath, string account, string displayName, string description, InstallLog log)
    {
        var args = new List<string> { "config", name, "start=", "auto", "obj=", account, "DisplayName=", displayName };
        if (binPath is not null) args.AddRange(["binPath=", binPath]);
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

    /// <summary>Restart after 5 s, 15 s and 60 s; the failure count resets after a day; also when the service stops with an
    /// error code. RavalDB's pg_ctl reports exit code 0 even when PostgreSQL ends, so its actions only cover pg_ctl itself
    /// crashing: Raval's <see cref="DatabaseServiceWatch"/> ends Raval as failed instead, and Raval's restart starts RavalDB.</summary>
    public static void SetRecovery(string name, InstallLog log)
    {
        Proc.Run(Sc, ["failure", name, "reset=", "86400", "actions=", "restart/5000/restart/15000/restart/60000"], log, new ProcOptions { Quiet = true });
        Proc.Run(Sc, ["failureflag", name, "1"], log, new ProcOptions { Quiet = true, Check = false });
    }

    /// <summary>Lets the account with service SID <paramref name="sid"/> query and start service <paramref name="name"/>:
    /// Raval (NT SERVICE\Raval) starts RavalDB again when PostgreSQL ends, because pg_ctl then reports exit code 0 and
    /// Windows' own recovery never applies (<see cref="DatabaseServiceWatch"/>). Idempotent.</summary>
    public static void AllowStart(string name, string sid, InstallLog log)
    {
        var shown = Proc.Run(Sc, ["sdshow", name], null, new ProcOptions { Check = false, Timeout = TimeSpan.FromSeconds(30) });
        // sc sdshow prints an empty line, then the descriptor ("D:(...)S:(...)", sometimes with an owner and group first)
        var sddl = shown.Output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(l => l.Contains("D:", StringComparison.Ordinal) && l.Contains('('));
        if (shown.ExitCode != 0 || sddl is null)
        {
            log.Warn($"the permissions of service {name} could not be read (sc sdshow, exit code {shown.ExitCode}): {name} is started again by Windows' recovery for the dependent service only");
            return;
        }
        if (ServiceSddl.WithStart(sddl, sid) is not { } updated) return; // already granted
        Proc.Run(Sc, ["sdset", name, updated], log, new ProcOptions { Quiet = true });
        log.Info($"service {name} may be started by {sid} (the application service restarts it when PostgreSQL ends)");
    }

    public static void Delete(string name, InstallLog log)
    {
        if (!Exists(name)) return;
        Stop(name, log, TimeSpan.FromSeconds(120));
        Proc.Run(Sc, ["delete", name], log, new ProcOptions { OkCodes = [0, 1060, 1072] });
        var until = DateTime.UtcNow.AddSeconds(30);
        while (Exists(name) && DateTime.UtcNow < until) Thread.Sleep(500);
        if (Exists(name)) log.Warn($"service {name} is marked for deletion: it disappears once the Services console (or another program holding it) is closed, or after a restart");
        else log.Info($"service {name} removed");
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
