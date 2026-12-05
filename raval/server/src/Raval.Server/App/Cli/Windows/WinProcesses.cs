using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Raval.App.Install;

/// <summary>What <see cref="WinProcesses.End"/> did with a process.</summary>
internal enum ProcessEndOutcome
{
    /// <summary>It was ended (or ended by itself in that moment).</summary>
    Ended,
    /// <summary>It had ended before it could be opened: nothing was done.</summary>
    Gone,
    /// <summary>Its ID names a process that is not the one meant (the check said why): it was left alone.</summary>
    NotIt,
    /// <summary>It could not be opened or ended.</summary>
    Failed,
}

/// <summary>The outcome, the process as described for the logs, and the reason for <see cref="ProcessEndOutcome.NotIt"/>
/// and <see cref="ProcessEndOutcome.Failed"/>.</summary>
internal readonly record struct ProcessEnd(ProcessEndOutcome Outcome, string Description, string? Reason);

/// <summary>
/// Processes by the full path of their program (QueryFullProcessImageName with PROCESS_QUERY_LIMITED_INFORMATION). Unlike
/// Process.MainModule this also sees a process that was created suspended and never ran (it has no loaded modules
/// yet): exactly the PostgreSQL child that outlives its killed server process and keeps the cluster's shared memory and
/// port. A process found that way is ended only through a handle that checks it again (<see cref="End"/>), never by a
/// fresh lookup of its ID.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WinProcesses
{
    /// <summary>Every process whose program path can be read; <paramref name="name"/> narrows the list to one program
    /// name (e.g. "postgres") before any process is opened.</summary>
    public static List<ProcessImage> Images(string? name = null)
    {
        var list = new List<ProcessImage>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id is 0 or 4) continue; // the idle and System processes
                if (name is not null && !string.Equals(p.ProcessName, name, StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new ProcessImage(p.Id, ImagePath(p.Id)));
            }
        }
        return list;
    }

    public static SafeProcessHandle? Open(int pid, uint access)
    {
        var h = new SafeProcessHandle(Win32.OpenProcess(access, false, pid), ownsHandle: true);
        if (!h.IsInvalid) return h;
        h.Dispose();
        return null;
    }

    /// <summary>The full path of the process's program, or null (exited, or not readable by this account).</summary>
    public static string? ImagePath(int pid)
    {
        using var h = Open(pid, Win32.PROCESS_QUERY_LIMITED_INFORMATION);
        return h is null ? null : ImagePath(h);
    }

    public static string? ImagePath(SafeProcessHandle h)
    {
        var buffer = new char[1024];
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = buffer.Length;
            if (Win32.QueryFullProcessImageNameW(h, 0, buffer, ref size)) return new string(buffer, 0, size);
            if (Marshal.GetLastPInvokeError() != 122) return null; // ERROR_INSUFFICIENT_BUFFER: a longer path
            buffer = new char[buffer.Length * 4];
        }
        return null;
    }

    /// <summary>"postgres.exe 1396 (parent 1764 gone, started 20:49:01, threads Wait/Suspended): "…" --forkchild=…" for
    /// the logs: enough to tell a never-resumed child from a running one. The command line only when
    /// <paramref name="withCommandLine"/> (another program's may carry a password).</summary>
    public static string Describe(int pid, bool withCommandLine = true)
    {
        using var h = Open(pid, Win32.PROCESS_QUERY_LIMITED_INFORMATION);
        return h is null ? $"process {pid} (not readable: {new Win32Exception(Marshal.GetLastPInvokeError()).Message})" : Describe(h, pid, withCommandLine);
    }

    /// <summary><see cref="Describe(int, bool)"/> through a handle that is open already (with at least
    /// PROCESS_QUERY_LIMITED_INFORMATION).</summary>
    public static string Describe(SafeProcessHandle h, int pid, bool withCommandLine = true)
    {
        try
        {
            var image = ImagePath(h);
            var name = image is null ? $"process {pid}" : $"{Path.GetFileName(image)} {pid}";
            var details = new List<string>();
            if (ParentId(h) is { } parent) details.Add($"parent {parent} {(Alive(parent) ? "running" : "gone")}");
            if (Win32.GetProcessTimes(h, out var created, out _, out _, out _))
                details.Add("started " + DateTime.FromFileTime(created).ToString("HH:mm:ss", CultureInfo.InvariantCulture));
            if (ThreadStates(pid) is { Length: > 0 } threads) details.Add("threads " + threads);
            var cmd = withCommandLine ? CommandLine(h) : null;
            return $"{name} ({string.Join(", ", details)})" + (cmd is null ? "" : ": " + cmd);
        }
        catch (Exception e) { return $"process {pid} ({e.Message})"; }
    }

    private static bool Alive(int pid)
    {
        using var h = Open(pid, Win32.SYNCHRONIZE);
        return h is not null && Win32.WaitForSingleObject(h, 0) != Win32.WAIT_OBJECT_0;
    }

    /// <summary>False once the process has ended: Windows refuses an ID that no process holds any more
    /// (ERROR_INVALID_PARAMETER), and the handle of one that ended while someone still holds it is signalled. A process
    /// that cannot be opened for another reason counts as running.</summary>
    public static bool StillRunning(int pid)
    {
        var raw = Win32.OpenProcess(Win32.SYNCHRONIZE, false, pid);
        if (raw == IntPtr.Zero) return Marshal.GetLastPInvokeError() != Win32.ERROR_INVALID_PARAMETER;
        using var h = new SafeProcessHandle(raw, ownsHandle: true);
        return Win32.WaitForSingleObject(h, 0) != Win32.WAIT_OBJECT_0;
    }

    /// <summary>The process that created it (it may have ended, and Windows may have given its ID to another one).</summary>
    public static int? ParentId(SafeProcessHandle h)
    {
        var size = Marshal.SizeOf<Win32.PROCESS_BASIC_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (Win32.NtQueryInformationProcess(h, Win32.ProcessBasicInformation, buffer, size, out _) != 0) return null;
            return (int)Marshal.PtrToStructure<Win32.PROCESS_BASIC_INFORMATION>(buffer).InheritedFromUniqueProcessId;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>The process's command line (Windows 8.1 and later; readable for suspended processes too).</summary>
    public static string? CommandLine(SafeProcessHandle h)
    {
        var size = 4096;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = Win32.NtQueryInformationProcess(h, Win32.ProcessCommandLineInformation, buffer, size, out var needed);
                if (status == 0)
                {
                    // a UNICODE_STRING (length in bytes, maximum, buffer pointer) followed by the text it points to
                    var length = (ushort)Marshal.ReadInt16(buffer);
                    var text = Marshal.ReadIntPtr(buffer, IntPtr.Size);
                    return length == 0 || text == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text, length / 2);
                }
                if (needed <= size) return null;
                size = needed;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        return null;
    }

    /// <summary>"Wait/Suspended, Running": the state of each thread (a process that never ran has only suspended ones).</summary>
    public static string ThreadStates(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return string.Join(", ", p.Threads.Cast<ProcessThread>().Select(t =>
            {
                try { return t.ThreadState == System.Diagnostics.ThreadState.Wait ? $"Wait/{t.WaitReason}" : t.ThreadState.ToString(); }
                catch (InvalidOperationException) { return t.ThreadState.ToString(); }
            }));
        }
        catch { return ""; }
    }

    /// <summary>
    /// Ends process <paramref name="pid"/> (any state, also never resumed) only when <paramref name="check"/> confirms
    /// through the handle this opens once (query, terminate, wait) that it is the process meant - its program path, or
    /// the process ID the service control manager names - and waits up to <paramref name="wait"/> on that handle. An
    /// open handle keeps Windows from giving the ID to another process, so what was checked is what is ended: a process
    /// that ended after it was chosen and whose ID went to a new, unrelated one (with SeDebugPrivilege nearly any) is
    /// never hit. <paramref name="check"/> returns null to confirm, else why the process is not the one meant.
    /// </summary>
    public static ProcessEnd End(int pid, Func<SafeProcessHandle, string?> check, TimeSpan wait, bool withCommandLine = true, uint exitCode = 1)
    {
        using var h = Open(pid, Win32.PROCESS_QUERY_LIMITED_INFORMATION | Win32.PROCESS_TERMINATE | Win32.SYNCHRONIZE);
        if (h is null)
        {
            var error = Marshal.GetLastPInvokeError();
            return error == Win32.ERROR_INVALID_PARAMETER // no such process: it has ended already
                ? new ProcessEnd(ProcessEndOutcome.Gone, $"process {pid}", null)
                : new ProcessEnd(ProcessEndOutcome.Failed, $"process {pid}", new Win32Exception(error).Message);
        }
        if (Win32.WaitForSingleObject(h, 0) == Win32.WAIT_OBJECT_0) return new ProcessEnd(ProcessEndOutcome.Gone, $"process {pid}", null);
        var other = check(h);
        // another program's command line may carry a password: only the process meant is described with it
        var description = Describe(h, pid, withCommandLine && other is null);
        if (other is not null) return new ProcessEnd(ProcessEndOutcome.NotIt, description, other);
        if (!Win32.TerminateProcess(h, exitCode))
        {
            var error = Marshal.GetLastPInvokeError();
            return Win32.WaitForSingleObject(h, 0) == Win32.WAIT_OBJECT_0 // ended meanwhile
                ? new ProcessEnd(ProcessEndOutcome.Ended, description, null)
                : new ProcessEnd(ProcessEndOutcome.Failed, description, new Win32Exception(error).Message);
        }
        Win32.WaitForSingleObject(h, (uint)Math.Clamp(wait.TotalMilliseconds, 0, int.MaxValue));
        return new ProcessEnd(ProcessEndOutcome.Ended, description, null);
    }

    /// <summary>Runs <paramref name="action"/> with SeDebugPrivilege enabled when this (elevated) account has it: the
    /// processes of a service's virtual account (NT SERVICE\RavalDB) grant administrators no access of their own.</summary>
    public static T WithDebugPrivilege<T>(Func<T> action, Action<string>? warn = null)
    {
        var enabled = false;
        try
        {
            Process.EnterDebugMode();
            enabled = true;
        }
        catch (Exception e) { warn?.Invoke($"SeDebugPrivilege is not available ({e.Message}): processes of the services' accounts may be out of reach"); }
        try { return action(); }
        finally
        {
            if (enabled)
            {
                try { Process.LeaveDebugMode(); } catch { /* the privilege stays enabled for this short-lived command */ }
            }
        }
    }
}
