using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Raval.Core.Persian;

namespace Raval.Modules.Ai.Runtime;

/// <summary>A started llama-server process.</summary>
public interface IHostedProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    int? ExitCode { get; }
    /// <summary>Completes when the process ends.</summary>
    Task Exited { get; }
    void Kill();
    /// <summary>The last lines it printed (for the admin page when it fails).</summary>
    IReadOnlyList<string> Tail(int lines = 30);
}

/// <summary>Starts llama-server processes (tests replace it so no real binary runs).</summary>
public interface ILlamaProcessHost
{
    IHostedProcess Start(LaunchPlan plan, string logPath);
}

/// <summary>
/// Real processes: output appended to &lt;data&gt;/logs/llama-&lt;role&gt;.log (rolled at 20 MB), and on Windows every
/// child is put into a Job Object with JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE, so the operating system ends the models
/// when the Raval service ends — even when it crashes.
/// </summary>
public sealed class LlamaProcessHost : ILlamaProcessHost, IDisposable
{
    private readonly Lazy<JobObject?> _job = new(() => OperatingSystem.IsWindows() ? JobObject.TryCreate() : null);

    public IHostedProcess Start(LaunchPlan plan, string logPath)
    {
        var psi = new ProcessStartInfo(plan.Executable)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(plan.Executable)!,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in plan.Args) psi.ArgumentList.Add(a);
        var log = new RollingLog(logPath);
        log.Write($"==== {TehranClock.Format(DateTime.UtcNow)} start {plan.Display()}");
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        var hosted = new HostedProcess(p, log);
        if (!p.Start()) throw new InvalidOperationException("llama-server did not start");
        try { _job.Value?.Assign(p); } catch (Exception e) { log.Write("job object: " + e.Message); }
        try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { /* keep the web server responsive under load */ }
        hosted.BeginReading();
        return hosted;
    }

    public void Dispose()
    {
        if (_job.IsValueCreated) _job.Value?.Dispose();
    }

    private sealed class HostedProcess : IHostedProcess
    {
        private readonly Process _p;
        private readonly RollingLog _log;
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Queue<string> _tail = new();

        public HostedProcess(Process p, RollingLog log)
        {
            _p = p;
            _log = log;
            p.Exited += (_, _) =>
            {
                try { _log.Write($"==== {TehranClock.Format(DateTime.UtcNow)} exited with code {p.ExitCode}"); } catch { }
                _exited.TrySetResult();
            };
        }

        public void BeginReading()
        {
            Id = _p.Id;
            _p.OutputDataReceived += (_, e) => Line(e.Data);
            _p.ErrorDataReceived += (_, e) => Line(e.Data);
            _p.BeginOutputReadLine();
            _p.BeginErrorReadLine();
            if (_p.HasExited) _exited.TrySetResult();
        }

        private void Line(string? line)
        {
            if (line is null) return;
            lock (_tail)
            {
                _tail.Enqueue(line);
                while (_tail.Count > 200) _tail.Dequeue();
            }
            _log.Write(line);
        }

        public int Id { get; private set; }
        public bool HasExited { get { try { return _p.HasExited; } catch { return true; } } }
        public int? ExitCode { get { try { return _p.HasExited ? _p.ExitCode : null; } catch { return null; } } }
        public Task Exited => _exited.Task;

        public void Kill()
        {
            try { if (!_p.HasExited) _p.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }

        public IReadOnlyList<string> Tail(int lines = 30)
        {
            lock (_tail) return _tail.Skip(Math.Max(0, _tail.Count - lines)).ToList();
        }

        public void Dispose()
        {
            Kill();
            _p.Dispose();
            _log.Dispose();
        }
    }
}

/// <summary>Appends lines to a log file and rolls it to ".1" past 20 MB.</summary>
internal sealed class RollingLog(string path) : IDisposable
{
    private const long MaxBytes = 20L * 1024 * 1024;
    private readonly object _gate = new();
    private StreamWriter? _w;

    public void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                if (_w is null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    _w = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
                }
                _w.WriteLine(line);
                if (_w.BaseStream.Length > MaxBytes)
                {
                    _w.Dispose();
                    _w = null;
                    File.Move(path, path + ".1", overwrite: true);
                }
            }
            catch { /* logging never stops the model */ }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _w?.Dispose();
            _w = null;
        }
    }

    /// <summary>Last lines of a log file (admin page).</summary>
    public static IReadOnlyList<string> ReadTail(string path, int lines)
    {
        if (!File.Exists(path)) return [];
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var take = Math.Min(f.Length, 256 * 1024);
        f.Seek(-take, SeekOrigin.End);
        using var r = new StreamReader(f, Encoding.UTF8);
        var all = r.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (take < f.Length && all.Count > 0) all.RemoveAt(0); // first line is partial
        return all.Skip(Math.Max(0, all.Count - lines)).ToList();
    }
}

/// <summary>Windows Job Object that kills its processes when the last handle closes (the service ends).</summary>
internal sealed class JobObject : IDisposable
{
    private const int JobObjectExtendedLimitInformation = 9;
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private IntPtr _handle;

    private JobObject(IntPtr handle) => _handle = handle;

    public static JobObject? TryCreate()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var h = CreateJobObjectW(IntPtr.Zero, null);
        if (h == IntPtr.Zero) return null;
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE },
        };
        var size = Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        var ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(info, ptr, false);
            if (!SetInformationJobObject(h, JobObjectExtendedLimitInformation, ptr, (uint)size))
            {
                CloseHandle(h);
                return null;
            }
        }
        finally { Marshal.FreeHGlobal(ptr); }
        return new JobObject(h);
    }

    public void Assign(Process p)
    {
        if (_handle == IntPtr.Zero) return;
        if (!AssignProcessToJobObject(_handle, p.Handle))
            throw new InvalidOperationException($"AssignProcessToJobObject failed ({Marshal.GetLastWin32Error()})");
    }

    public void Dispose()
    {
        if (_handle == IntPtr.Zero) return;
        CloseHandle(_handle);
        _handle = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(IntPtr hJob, int infoClass, IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(IntPtr hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
