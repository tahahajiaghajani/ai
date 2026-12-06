using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Raval.App.Install;

/// <summary>
/// A job object that holds every PostgreSQL process of the database service: its children inherit it (PostgreSQL never
/// breaks away), also one created suspended and never resumed, and closing it (or ending this service process in any
/// way) ends them all (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE). pg_ctl's own job lacks that limit, which let a child outlive
/// a killed server process and keep the cluster's shared memory and port.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class PgJob : IDisposable
{
    private readonly SafeKernelHandle _job;

    private PgJob(SafeKernelHandle job) => _job = job;

    public static PgJob Create()
    {
        var job = new SafeKernelHandle(Win32.CreateJobObjectW(IntPtr.Zero, null));
        if (job.IsInvalid)
        {
            var e = new Win32Exception();
            job.Dispose();
            throw new InvalidOperationException($"no job object for PostgreSQL: {e.Message}");
        }
        var limits = new Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION();
        // as pg_ctl: a crashing process ends at once instead of waiting for an error report
        limits.BasicLimitInformation.LimitFlags = Win32.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | Win32.JOB_OBJECT_LIMIT_DIE_ON_UNHANDLED_EXCEPTION;
        if (!Win32.SetInformationJobObject(job, Win32.JobObjectExtendedLimitInformation, ref limits, Marshal.SizeOf<Win32.JOBOBJECT_EXTENDED_LIMIT_INFORMATION>()))
        {
            var e = new Win32Exception();
            job.Dispose();
            throw new InvalidOperationException($"the job object for PostgreSQL cannot end its processes with it: {e.Message}");
        }
        return new PgJob(job);
    }

    public void Assign(SafeHandle process)
    {
        if (!Win32.AssignProcessToJobObject(_job, process)) throw new Win32Exception();
    }

    /// <summary>Processes in the job that have not ended.</summary>
    public int Active()
    {
        var size = Marshal.SizeOf<Win32.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!Win32.QueryInformationJobObject(_job, Win32.JobObjectBasicAccountingInformation, buffer, size, out _)) return -1;
            return (int)Marshal.PtrToStructure<Win32.JOBOBJECT_BASIC_ACCOUNTING_INFORMATION>(buffer).ActiveProcesses;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>The IDs of the processes in the job.</summary>
    public List<int> ProcessIds()
    {
        const int max = 4096;
        var size = 8 + max * IntPtr.Size;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!Win32.QueryInformationJobObject(_job, Win32.JobObjectBasicProcessIdList, buffer, size, out _)) return [];
            // JOBOBJECT_BASIC_PROCESS_ID_LIST: assigned count, count in the list, then ULONG_PTR process IDs
            var count = Math.Min(Marshal.ReadInt32(buffer, 4), max);
            var list = new List<int>(count);
            for (var i = 0; i < count; i++) list.Add((int)Marshal.ReadIntPtr(buffer, 8 + i * IntPtr.Size));
            return list;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>Ends every process in the job (suspended ones too) and waits up to <paramref name="wait"/> until none is left.</summary>
    public bool Terminate(TimeSpan wait)
    {
        if (!Win32.TerminateJobObject(_job, 1)) return false;
        var until = DateTime.UtcNow + wait;
        while (Active() > 0 && DateTime.UtcNow < until) Thread.Sleep(100);
        return Active() <= 0;
    }

    /// <summary>Closing the job ends whatever is still in it.</summary>
    public void Dispose() => _job.Dispose();
}

/// <summary>PostgreSQL's server process as the database service started it.</summary>
[SupportedOSPlatform("windows")]
internal sealed class Postmaster(int pid, SafeProcessHandle handle, DateTime launchedUtc, bool inJob) : IDisposable
{
    public int Pid { get; } = pid;
    public SafeProcessHandle Handle { get; } = handle;
    public DateTime LaunchedUtc { get; } = launchedUtc;
    /// <summary>It (and so every process it starts) is in the service's job object.</summary>
    public bool InJob { get; } = inJob;
    public WaitHandle Exited { get; } = new ProcessExitWaitHandle(handle);

    public bool HasExited => Win32.WaitForSingleObject(Handle, 0) == Win32.WAIT_OBJECT_0;

    /// <summary>The server process's exit code, null while it runs.</summary>
    public uint? ExitCode => HasExited && Win32.GetExitCodeProcess(Handle, out var code) ? code : null;

    public void Dispose()
    {
        Exited.Dispose();
        Handle.Dispose();
    }
}

/// <summary>Starts PostgreSQL's server process the way pg_ctl runservice does (a restricted token, created suspended,
/// put in the job before it runs a single instruction), with stderr going to the service's log file.</summary>
[SupportedOSPlatform("windows")]
internal static class PgLauncher
{
    public static Postmaster Start(string postgresExe, string clusterDir, SafeHandle? logFile, PgJob job, Action<string> warn)
    {
        var commandLine = new StringBuilder(DbServicePlan.PostmasterCommandLine(postgresExe, clusterDir));
        using var token = RestrictedToken.Create(warn);
        var self = Win32.GetCurrentProcess();
        var inherit = new Win32.SECURITY_ATTRIBUTES { nLength = Marshal.SizeOf<Win32.SECURITY_ATTRIBUTES>(), bInheritHandle = 1 };
        using var input = new SafeKernelHandle(Win32.CreateFileW("NUL", Win32.GENERIC_READ, Win32.FILE_SHARE_READ | Win32.FILE_SHARE_WRITE, ref inherit,
            Win32.OPEN_EXISTING, 0, IntPtr.Zero));
        if (input.IsInvalid) throw new InvalidOperationException($"NUL cannot be opened: {new Win32Exception().Message}");
        // an inheritable copy of the log file for stdout and stderr: until its logging collector runs, PostgreSQL writes
        // there (a valid stderr also tells it not to write those lines to the event log). Without a log file, an invalid
        // stderr as pg_ctl passes makes PostgreSQL write them to the Application event log.
        SafeKernelHandle? output = null;
        if (logFile is not null)
        {
            if (!Win32.DuplicateHandle(self, logFile, self, out var outputCopy, 0, true, Win32.DUPLICATE_SAME_ACCESS)) throw new Win32Exception();
            output = new SafeKernelHandle(outputCopy);
        }
        var stdout = output?.DangerousGetHandle() ?? new IntPtr(-1);

        var listSize = IntPtr.Zero;
        Win32.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref listSize);
        var list = Marshal.AllocHGlobal(listSize);
        var handles = Marshal.AllocHGlobal(2 * IntPtr.Size);
        var initialized = false;
        try
        {
            if (!Win32.InitializeProcThreadAttributeList(list, 1, 0, ref listSize)) throw new Win32Exception();
            initialized = true;
            // only these handles are inherited, whatever else this process holds
            Marshal.WriteIntPtr(handles, 0, input.DangerousGetHandle());
            if (output is not null) Marshal.WriteIntPtr(handles, IntPtr.Size, output.DangerousGetHandle());
            if (!Win32.UpdateProcThreadAttribute(list, 0, Win32.PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles, (output is null ? 1 : 2) * IntPtr.Size, IntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            var si = new Win32.STARTUPINFOEX { lpAttributeList = list };
            si.StartupInfo.cb = Marshal.SizeOf<Win32.STARTUPINFOEX>();
            si.StartupInfo.dwFlags = Win32.STARTF_USESTDHANDLES;
            si.StartupInfo.hStdInput = input.DangerousGetHandle();
            si.StartupInfo.hStdOutput = stdout;
            si.StartupInfo.hStdError = stdout;
            var launched = DateTime.UtcNow;
            if (!Win32.CreateProcessAsUserW(token, postgresExe, commandLine, IntPtr.Zero, IntPtr.Zero, true,
                    Win32.CREATE_SUSPENDED | Win32.CREATE_NO_WINDOW | Win32.EXTENDED_STARTUPINFO_PRESENT, IntPtr.Zero, clusterDir, ref si, out var pi))
            {
                var error = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException($"{postgresExe} could not be started: {new Win32Exception(error).Message} (error {error})");
            }
            var process = new SafeProcessHandle(pi.hProcess, ownsHandle: true);
            var inJob = true;
            try
            {
                try { job.Assign(process); }
                catch (Win32Exception e)
                {
                    // better a database without the job than none: what is left of it after a crash is then ended by
                    // program path (before the next start, and when the server process ends)
                    inJob = false;
                    warn($"PostgreSQL's server process could not be put in the service's job object ({e.Message}): it runs without it, and what is " +
                         "left of PostgreSQL after it ends is found by program path instead");
                }
                if (Win32.ResumeThread(pi.hThread) == uint.MaxValue)
                {
                    var e = new Win32Exception();
                    Win32.TerminateProcess(process, 1);
                    throw new InvalidOperationException($"PostgreSQL's server process could not be resumed: {e.Message}");
                }
            }
            catch
            {
                process.Dispose();
                throw;
            }
            finally { Win32.CloseHandle(pi.hThread); }
            return new Postmaster(pi.dwProcessId, process, launched, inJob);
        }
        finally
        {
            if (initialized) Win32.DeleteProcThreadAttributeList(list);
            Marshal.FreeHGlobal(list);
            Marshal.FreeHGlobal(handles);
            output?.Dispose(); // the child has its own copy
        }
    }
}

/// <summary>
/// The token PostgreSQL runs with, as pg_ctl makes it (CreateRestrictedProcess): this service's token with
/// Administrators and Power Users deny-only, every privilege removed except SeLockMemoryPrivilege (huge pages) and
/// SeChangeNotifyPrivilege, and the account itself added to the default DACL so the objects PostgreSQL creates stay
/// usable by it. Without it, a compromised PostgreSQL would keep the service's SeImpersonatePrivilege.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class RestrictedToken
{
    public static SafeAccessTokenHandle Create(Action<string> warn)
    {
        if (!Win32.OpenProcessToken(Win32.GetCurrentProcess(), Win32.TOKEN_ALL_ACCESS, out var own)) throw new Win32Exception();
        using var token = new SafeAccessTokenHandle(own);
        var pins = new List<GCHandle>();
        try
        {
            var drop = new[] { WellKnownSidType.BuiltinAdministratorsSid, WellKnownSidType.BuiltinPowerUsersSid }.Select(t =>
            {
                var sid = new SecurityIdentifier(t, null);
                var bytes = new byte[sid.BinaryLength];
                sid.GetBinaryForm(bytes, 0);
                var pin = GCHandle.Alloc(bytes, GCHandleType.Pinned);
                pins.Add(pin);
                return new Win32.SID_AND_ATTRIBUTES { Sid = pin.AddrOfPinnedObject() };
            }).ToArray();
            var remove = PrivilegesToRemove(token);
            if (!Win32.CreateRestrictedToken(token, 0, drop.Length, drop, remove.Length, remove.Length == 0 ? null : remove, 0, IntPtr.Zero, out var restricted))
                throw new Win32Exception();
            var result = new SafeAccessTokenHandle(restricted);
            try { AddUserToDefaultDacl(result); }
            catch (Exception e) { warn($"the account could not be added to the default DACL of PostgreSQL's token ({e.Message}); PostgreSQL starts without it, as pg_ctl does then"); }
            return result;
        }
        finally
        {
            foreach (var pin in pins) pin.Free();
        }
    }

    private static Win32.LUID_AND_ATTRIBUTES[] PrivilegesToRemove(SafeAccessTokenHandle token)
    {
        var keep = new List<Win32.LUID>();
        foreach (var name in new[] { "SeLockMemoryPrivilege", "SeChangeNotifyPrivilege" })
            if (Win32.LookupPrivilegeValueW(null, name, out var luid)) keep.Add(luid);
        var buffer = Information(token, Win32.TokenPrivileges);
        try
        {
            // TOKEN_PRIVILEGES: a count, then LUID_AND_ATTRIBUTES entries (12 bytes each, 4-byte aligned)
            var count = Marshal.ReadInt32(buffer);
            var size = Marshal.SizeOf<Win32.LUID_AND_ATTRIBUTES>();
            var list = new List<Win32.LUID_AND_ATTRIBUTES>();
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<Win32.LUID_AND_ATTRIBUTES>(buffer + 4 + i * size);
                if (!keep.Any(k => k.LowPart == entry.Luid.LowPart && k.HighPart == entry.Luid.HighPart)) list.Add(entry);
            }
            return [.. list];
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void AddUserToDefaultDacl(SafeAccessTokenHandle token)
    {
        var buffer = Information(token, Win32.TokenDefaultDacl);
        try
        {
            // TOKEN_DEFAULT_DACL: a pointer to the ACL (inside the same buffer)
            var aclPointer = Marshal.ReadIntPtr(buffer);
            RawAcl acl;
            if (aclPointer == IntPtr.Zero) acl = new RawAcl(GenericAcl.AclRevision, 1);
            else
            {
                var size = (ushort)Marshal.ReadInt16(aclPointer, 2); // ACL header: revision, padding, AclSize, AceCount, padding
                var bytes = new byte[size];
                Marshal.Copy(aclPointer, bytes, 0, size);
                acl = new RawAcl(bytes, 0);
            }
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new InvalidOperationException("the service account has no SID");
            const int genericAll = 0x10000000;
            acl.InsertAce(acl.Count, new CommonAce(AceFlags.ObjectInherit, AceQualifier.AccessAllowed, genericAll, user, false, null));
            var binary = new byte[acl.BinaryLength];
            acl.GetBinaryForm(binary, 0);
            var pin = GCHandle.Alloc(binary, GCHandleType.Pinned);
            var info = Marshal.AllocHGlobal(IntPtr.Size);
            try
            {
                Marshal.WriteIntPtr(info, pin.AddrOfPinnedObject());
                if (!Win32.SetTokenInformation(token, Win32.TokenDefaultDacl, info, IntPtr.Size)) throw new Win32Exception();
            }
            finally
            {
                Marshal.FreeHGlobal(info);
                pin.Free();
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>GetTokenInformation into a buffer the caller frees.</summary>
    private static IntPtr Information(SafeAccessTokenHandle token, int infoClass)
    {
        Win32.GetTokenInformation(token, infoClass, IntPtr.Zero, 0, out var needed);
        if (needed <= 0) throw new Win32Exception();
        var buffer = Marshal.AllocHGlobal(needed);
        if (Win32.GetTokenInformation(token, infoClass, buffer, needed, out _)) return buffer;
        var e = new Win32Exception();
        Marshal.FreeHGlobal(buffer);
        throw e;
    }
}

/// <summary>PostgreSQL's signals on Windows: one byte through the process's pipe \\.\pipe\pgsignal_&lt;pid&gt;, answered
/// with the same byte (src/port/kill.c, which pg_ctl stop uses).</summary>
[SupportedOSPlatform("windows")]
internal static class PgSignal
{
    /// <summary>Null when the signal arrived (or the process is already ending), else the reason.</summary>
    public static string? Send(int pid, int signal)
    {
        string? reason = null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) Thread.Sleep(500);
            var reply = new byte[1];
            if (Win32.CallNamedPipeW($@"\\.\pipe\pgsignal_{pid}", [(byte)signal], 1, reply, 1, out var read, 1000))
            {
                if (read == 1 && reply[0] == signal) return null;
                reason = "the server process gave an unexpected answer";
                continue;
            }
            var error = Marshal.GetLastPInvokeError();
            // the pipe of a process that is exiting: as POSIX treats a zombie, the signal counts as delivered
            if (error is Win32.ERROR_BROKEN_PIPE or Win32.ERROR_BAD_PIPE) return null;
            reason = error == Win32.ERROR_FILE_NOT_FOUND ? "the server process has no signal pipe (it ended, or does not listen yet)" : new Win32Exception(error).Message;
        }
        return reason;
    }
}
