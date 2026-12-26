using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Raval.App.Install;

internal sealed record ProcResult(int ExitCode, IReadOnlyList<string> Lines)
{
    public string Output => string.Join('\n', Lines);
    public string Tail(int count = 15) => string.Join('\n', Lines.Where(l => l.Trim().Length > 0).TakeLast(count));
}

internal sealed class ProcOptions
{
    public IDictionary<string, string?>? Env { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(10);
    /// <summary>Log the program's output only when it fails.</summary>
    public bool Quiet { get; init; }
    public int[] OkCodes { get; init; } = [0];
    /// <summary>Throw a <see cref="SetupException"/> when the exit code is not one of <see cref="OkCodes"/>.</summary>
    public bool Check { get; init; } = true;
    public string? WorkingDirectory { get; init; }
    /// <summary>The program leaves a child running that inherited its output (pg_ctl start): do not wait for the
    /// output to end, only for the program to exit.</summary>
    public bool DetachedChildren { get; init; }
    /// <summary>Kills the program and its children when cancelled (a watch of the disk that ran out of room): the run then
    /// throws <see cref="OperationCanceledException"/>.</summary>
    public CancellationToken Cancel { get; init; }
}

/// <summary>Runs a program with an argument list (no shell, no quoting by hand), logs its command line (secrets
/// masked) and its output, and fails with the output's tail when it exits with an unexpected code.</summary>
internal static class Proc
{
    private static readonly Lazy<Encoding> OutputEncoding = new(() =>
    {
        if (!OperatingSystem.IsWindows()) return new UTF8Encoding(false);
        try
        {
            // console programs (sc.exe, icacls, netsh) write in the system's OEM code page (720 on a Persian Windows), not
            // in the process culture's: raval.exe runs with the invariant culture (ProcessCulture), whose is always 437
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding((int)Win32.GetOEMCP());
        }
        catch { return Encoding.Default; }
    });

    public static string Display(IEnumerable<string> args) =>
        string.Join(' ', args.Select(a => a.Length == 0 || a.Any(char.IsWhiteSpace) || a.Contains('"') ? "\"" + a.Replace("\"", "\\\"") + "\"" : a));

    public static ProcResult Run(string file, IEnumerable<string> args, InstallLog? log, ProcOptions? options = null)
    {
        options ??= new ProcOptions();
        var argList = args.ToList();
        var name = Path.GetFileName(file);
        log?.Info($"run: {name} {Display(argList)}");
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = OutputEncoding.Value,
            StandardErrorEncoding = OutputEncoding.Value,
        };
        foreach (var a in argList) psi.ArgumentList.Add(a);
        if (options.WorkingDirectory is not null) psi.WorkingDirectory = options.WorkingDirectory;
        if (options.Env is not null)
            foreach (var (k, v) in options.Env)
            {
                if (v is null) psi.Environment.Remove(k);
                else psi.Environment[k] = v;
            }

        var lines = new List<string>();
        var gate = new Lock();
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (gate) lines.Add(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (gate) lines.Add(e.Data); };
        try { p.Start(); }
        catch (Exception e) { throw new SetupException($"{name} could not be started: {e.Message}"); }
        p.StandardInput.Close();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using (options.Cancel.Register(() =>
               {
                   try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
               }))
        {
            if (!p.WaitForExit(options.Timeout))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* already gone */ }
                throw new SetupException($"{name} did not finish within {options.Timeout.TotalSeconds:0} s");
            }
            if (options.DetachedChildren) Thread.Sleep(500); // the output that is there; the child keeps the pipe open
            else p.WaitForExit(); // the asynchronous output readers finish
        }
        options.Cancel.ThrowIfCancellationRequested();
        List<string> copy;
        lock (gate) copy = [.. lines];
        var ok = options.OkCodes.Contains(p.ExitCode);
        if (log is not null && (!options.Quiet || !ok))
            foreach (var l in copy)
                if (l.Trim().Length > 0) log.Detail(l);
        var result = new ProcResult(p.ExitCode, copy);
        if (!ok && options.Check)
        {
            var tail = result.Tail(8);
            if (log is not null) tail = log.Mask(tail);
            throw new SetupException($"{name} exited with code {p.ExitCode}" + (tail.Length > 0 ? ": " + tail : ""));
        }
        return result;
    }
}
