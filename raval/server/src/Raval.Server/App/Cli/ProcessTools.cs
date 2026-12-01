using System.Diagnostics;

namespace Raval.App.Install;

/// <summary>Processes started from the program folder (postgres, pg_ctl, llama-server, another raval.exe): they hold
/// files an upgrade replaces and ports setup checks.</summary>
internal static class ProcessTools
{
    /// <summary>Processes whose program is raval.exe of <paramref name="installDir"/> or lies in its pgsql or llama folder
    /// (never anything else, whatever folder the program was installed into). On Windows the program path comes from
    /// QueryFullProcessImageName, which also names a process that was created suspended and never ran (Process.MainModule
    /// reads the loaded modules, which such a process does not have yet).</summary>
    public static List<(int Pid, string Path)> FromInstallation(string installDir, InstallNames names)
    {
        IEnumerable<ProcessImage> all = OperatingSystem.IsWindows() ? WinProcesses.Images() : UnixImages();
        return Select(all, installDir, names, Environment.ProcessId, OperatingSystem.IsWindows());
    }

    /// <summary>Why the process <paramref name="pid"/> whose program is now <paramref name="image"/> is not one of the
    /// installation's (any more), or null when it is (pure, tested): checked through the handle that ends it, after
    /// Windows may have given the ID of a process that ended to another program.</summary>
    internal static string? NotOfInstallation(int pid, string? image, string installDir, InstallNames names, int self, bool windows) =>
        image is null ? "its program path cannot be read"
        : Select([new ProcessImage(pid, image)], installDir, names, self, windows).Count == 1 ? null
        : $"its ID now belongs to {image}";

    /// <summary>The installation's processes among <paramref name="processes"/> (pure, tested): raval.exe of the program
    /// folder, anything below its pgsql and llama folders; not <paramref name="self"/>.</summary>
    internal static List<(int Pid, string Path)> Select(IEnumerable<ProcessImage> processes, string installDir, InstallNames names, int self, bool windows)
    {
        var cmp = windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var sep = windows ? '\\' : '/';
        string Norm(string p) => windows ? DbServicePlan.NormalizeWindowsPath(p) : p.TrimEnd('/');
        var root = Norm(installDir);
        string[] prefixes = [root + sep + names.PgsqlFolder + sep, root + sep + names.LlamaFolder + sep];
        var exe = root + sep + (windows ? "raval.exe" : "raval");
        var list = new List<(int, string)>();
        foreach (var p in processes)
        {
            if (p.Pid == self || p.Image is null) continue;
            var path = Norm(p.Image);
            if (path.Equals(exe, cmp) || prefixes.Any(x => path.StartsWith(x, cmp))) list.Add((p.Pid, path));
        }
        return list;
    }

    private static List<ProcessImage> UnixImages()
    {
        var list = new List<ProcessImage>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                string? path = null;
                try { path = p.MainModule?.FileName; }
                catch { /* exited, or another account's process */ }
                list.Add(new ProcessImage(p.Id, path));
            }
        }
        return list;
    }

    /// <summary>Waits until no process of the installation runs; with <paramref name="kill"/> the ones left after
    /// <paramref name="wait"/> are ended. On Windows SeDebugPrivilege is enabled meanwhile: the processes of the services'
    /// virtual accounts (PostgreSQL under NT SERVICE\RavalDB) grant administrators no access of their own.</summary>
    public static void WaitForInstallation(string installDir, InstallNames names, TimeSpan wait, InstallLog log, bool kill)
    {
        if (OperatingSystem.IsWindows()) WinProcesses.WithDebugPrivilege(() => WaitAndEnd(installDir, names, wait, log, kill), log.Info);
        else WaitAndEnd(installDir, names, wait, log, kill);
    }

    private static bool WaitAndEnd(string installDir, InstallNames names, TimeSpan wait, InstallLog log, bool kill)
    {
        var until = DateTime.UtcNow + wait;
        var left = FromInstallation(installDir, names);
        while (left.Count > 0 && DateTime.UtcNow < until)
        {
            Thread.Sleep(500);
            left = FromInstallation(installDir, names);
        }
        if (left.Count == 0) return true;
        if (!kill)
        {
            log.Warn($"still running from {installDir}: {Describe(left)}");
            return false;
        }
        if (OperatingSystem.IsWindows()) EndOnWindows(left, installDir, names, log);
        else
        {
            log.Warn($"ending processes still running from {installDir}: {Describe(left)}");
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
        var still = FromInstallation(installDir, names);
        if (still.Count > 0) log.Warn($"still running from {installDir} after ending them: {Describe(still)}");
        return still.Count == 0;
    }

    /// <summary>Each process is opened once, its program path checked again through that handle, and ended through it:
    /// one that ended since it was found and whose ID Windows gave to another program is left alone (with
    /// SeDebugPrivilege, ending by a fresh lookup of the ID could hit any process).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static void EndOnWindows(List<(int Pid, string Path)> left, string installDir, InstallNames names, InstallLog log)
    {
        var self = Environment.ProcessId;
        var ended = new List<string>();
        foreach (var (pid, path) in left)
        {
            var r = WinProcesses.End(pid, h => NotOfInstallation(pid, WinProcesses.ImagePath(h), installDir, names, self, windows: true),
                TimeSpan.FromSeconds(10), withCommandLine: IsPostgres(path));
            switch (r.Outcome)
            {
                case ProcessEndOutcome.Ended:
                    ended.Add(r.Description);
                    break;
                case ProcessEndOutcome.NotIt:
                    log.Info($"process {pid} ({Path.GetFileName(path)}) has ended meanwhile: {r.Reason}, left alone");
                    break;
                case ProcessEndOutcome.Failed:
                    log.Warn($"{r.Description} could not be ended: {r.Reason}");
                    break;
            }
        }
        if (ended.Count > 0) log.Warn($"ended {ended.Count} process(es) still running from {installDir}: {string.Join("; ", ended)}");
    }

    /// <summary>Command lines are logged for PostgreSQL only: another raval.exe's may carry a password (raval setup
    /// --db-password) that this run's log does not know to mask.</summary>
    private static bool IsPostgres(string path) => Path.GetFileName(path).Equals("postgres.exe", StringComparison.OrdinalIgnoreCase);

    private static string Describe(List<(int Pid, string Path)> list) =>
        OperatingSystem.IsWindows()
            ? string.Join("; ", list.Select(p => WinProcesses.Describe(p.Pid, withCommandLine: IsPostgres(p.Path))))
            : string.Join(", ", list.Select(p => $"{Path.GetFileName(p.Path)} ({p.Pid})"));
}
