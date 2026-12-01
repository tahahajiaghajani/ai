using System.Diagnostics;

namespace Raval.App.Install;

/// <summary>Processes started from the program folder (postgres, pg_ctl, llama-server, another raval.exe): they hold
/// files an upgrade replaces and ports setup checks.</summary>
internal static class ProcessTools
{
    /// <summary>Processes whose program is raval.exe of <paramref name="installDir"/> or lies in its pgsql or llama folder
    /// (never anything else, whatever folder the program was installed into).</summary>
    public static List<(int Pid, string Path)> FromInstallation(string installDir, InstallNames names)
    {
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var root = installDir.TrimEnd(Path.DirectorySeparatorChar);
        string[] prefixes =
        [
            Path.Combine(root, names.PgsqlFolder) + Path.DirectorySeparatorChar,
            Path.Combine(root, names.LlamaFolder) + Path.DirectorySeparatorChar,
        ];
        var exe = Path.Combine(root, OperatingSystem.IsWindows() ? "raval.exe" : "raval");
        var self = Environment.ProcessId;
        var list = new List<(int, string)>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id == self) continue;
                try
                {
                    var path = p.MainModule?.FileName;
                    if (path is not null && (path.Equals(exe, cmp) || prefixes.Any(x => path.StartsWith(x, cmp))))
                        list.Add((p.Id, path));
                }
                catch { /* exited, or a protected process this account cannot inspect */ }
            }
        }
        return list;
    }

    /// <summary>Waits until no process of the installation runs; with <paramref name="kill"/> the ones left after
    /// <paramref name="wait"/> are ended.</summary>
    public static void WaitForInstallation(string installDir, InstallNames names, TimeSpan wait, InstallLog log, bool kill)
    {
        var until = DateTime.UtcNow + wait;
        var left = FromInstallation(installDir, names);
        while (left.Count > 0 && DateTime.UtcNow < until)
        {
            Thread.Sleep(500);
            left = FromInstallation(installDir, names);
        }
        if (left.Count == 0) return;
        var list = string.Join(", ", left.Select(p => $"{Path.GetFileName(p.Path)} ({p.Pid})"));
        if (!kill)
        {
            log.Warn($"still running from {installDir}: {list}");
            return;
        }
        log.Warn($"ending processes still running from {installDir}: {list}");
        foreach (var (pid, _) in left)
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(entireProcessTree: true);
                p.WaitForExit(10_000);
            }
            catch { /* exited meanwhile */ }
        }
    }
}
