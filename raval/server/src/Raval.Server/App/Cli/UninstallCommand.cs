using System.ServiceProcess;
using Raval.Core.Persian;

namespace Raval.App.Install;

/// <summary>`raval uninstall [--purge]`: removes the services, the firewall rule and the machine integration; the data
/// folder (database, attachments, backups, configuration) is kept unless --purge.</summary>
internal static class UninstallCommand
{
    public const string Usage = """
        raval uninstall [--purge [--yes]] [--data-dir DIR] [--install-dir DIR] [--log FILE]
          Stops and removes the services (Raval, RavalDB), the firewall rule, the PATH entry and the Start menu shortcut.
          The data folder is kept (install again to continue with it) unless --purge, which deletes it.
          The log goes to <data>\logs\uninstall.log, with --purge (or without that folder) to %TEMP%\raval-uninstall.log,
          or to --log FILE.
        """;

    /// <summary>The log file of this run: --log, else &lt;data&gt;\logs\uninstall.log while that folder stays, else the
    /// temporary folder (--purge deletes the data folder).</summary>
    internal static string LogFile(string[] args, string dataDir, bool purge, string tempDir)
    {
        if (Cli.Option(args, "--log") is { } given && given.Trim().Length > 0) return Path.GetFullPath(given.Trim().Trim('"'));
        var logs = Path.Combine(dataDir, "logs");
        return !purge && Directory.Exists(logs) ? Path.Combine(logs, "uninstall.log") : Path.Combine(tempDir, "raval-uninstall.log");
    }

    public static Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return Task.FromResult(0); }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var purge = Cli.Flag(args, "--purge");
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine($"""
                On Windows `raval uninstall` stops and removes the services {names.AppService} and {names.DbService}, the firewall rule
                "{names.FirewallRule}", the PATH entry and the Start menu shortcut{(purge ? $", and deletes the data folder {dataDir}" : "")}.
                Here (development) there is nothing to unregister: stop `raval serve` and delete {dataDir} yourself if you want.
                """);
            return Task.FromResult(0);
        }
        if (!WinMachine.IsElevated()) { Console.Error.WriteLine("error: run `raval uninstall` from an elevated prompt"); return Task.FromResult(1); }
        if (purge && !Cli.Flag(args, "--yes"))
        {
            if (Console.IsInputRedirected) { Console.Error.WriteLine("error: --purge deletes the database and every file of Raval: add --yes to confirm"); return Task.FromResult(2); }
            Console.Write($"Delete {dataDir} with the database, attachments, backups and keys? Type YES to continue: ");
            if (Console.ReadLine()?.Trim() != "YES") { Console.WriteLine("cancelled"); return Task.FromResult(2); }
        }
        using var log = new InstallLog();
        log.Open(LogFile(args, dataDir, purge, Path.GetTempPath()), $"raval uninstall {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}{(purge ? " --purge" : "")}");
        try
        {
            var installDir = InstallPaths.Normalize(Cli.Option(args, "--install-dir") ?? WinMachine.RegistryValue(names, "InstallDir") ?? AppContext.BaseDirectory);
            log.Step($"uninstall {names.Product}: program {installDir}, data {dataDir}");
            // both held before either is stopped: a restart Windows' recovery has queued must not start one meanwhile
            WinServices.Hold(names.AppService, log);
            WinServices.Hold(names.DbService, log);
            WinServices.Delete(names.AppService, log);
            WinServices.Delete(names.DbService, log, DbServicePlan.StopWait);
            WinEventLog.Remove(names.DbService, log);
            // a no-service installation: PostgreSQL started with pg_ctl
            var o = RavalConfig.Load(dataDir);
            if (o.Db.PgBinDir is { } bin && o.Db.PgDataDir is { } pgData && File.Exists(Path.Combine(pgData, "postmaster.pid")) && File.Exists(PgServer.Exe(bin, "pg_ctl")))
                Proc.Run(PgServer.Exe(bin, "pg_ctl"), ["stop", "-D", pgData, "-m", "fast", "-w", "-t", "120"], log, new ProcOptions { Check = false });
            // what is left of PostgreSQL (also a child that never ran) and llama.cpp, found by the path of its program
            ProcessTools.WaitForInstallation(installDir, names, TimeSpan.FromSeconds(20), log, kill: true);
            WinFirewall.Remove(names.FirewallRule, log);
            try
            {
                if (WinMachine.ChangeMachinePath(installDir, add: false)) log.Info($"{installDir} removed from the machine PATH");
                if (WinMachine.MachineEnvironment("RAVAL_DATA_DIR") is { } env && InstallPaths.Normalize(env).Equals(dataDir, StringComparison.OrdinalIgnoreCase))
                    WinMachine.SetMachineEnvironment("RAVAL_DATA_DIR", null);
            }
            catch (Exception e) { log.Warn($"machine PATH / RAVAL_DATA_DIR not cleaned: {e.Message}"); }
            var shortcut = Path.Combine(WinMachine.StartMenuPrograms(), names.StartMenuShortcut);
            if (File.Exists(shortcut)) File.Delete(shortcut);
            if (purge)
            {
                var problem = InstallPaths.DataDirProblem(dataDir, InstallPaths.SystemFolders(), Directory.Exists(dataDir), InstallPaths.IsEmptyDir(dataDir), InstallPaths.IsOurs(dataDir, names));
                if (Directory.Exists(dataDir) && (problem is not null || !InstallPaths.IsOurs(dataDir, names)))
                    throw new SetupException($"{dataDir} was NOT deleted: it does not look like Raval's data folder ({problem ?? "no raval.json or .raval-data marker"})");
                log.Step($"deleting {dataDir}");
                DeleteTree(dataDir, log);
                WinMachine.DeleteRegistry(names);
                log.Info("data folder deleted");
            }
            else
            {
                // the data folder stays where it is: a later installation finds it through the registry
                WinMachine.WriteRegistry(names, new Dictionary<string, string> { ["DataDir"] = dataDir });
                log.Info($"data kept in {dataDir} (database, attachments, backups, configuration); `raval uninstall --purge` or deleting the folder removes it");
            }
            log.Step("uninstall finished");
            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            log.Error("UNINSTALL FAILED: " + (e is SetupException ? e.Message : e.ToString()));
            return Task.FromResult(1);
        }
    }

    private static void DeleteTree(string dir, InstallLog log)
    {
        for (var attempt = 1; attempt <= 5 && Directory.Exists(dir); attempt++)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(dir, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                if (attempt == 5) throw new SetupException($"{dir} could not be deleted completely ({e.Message}): delete what is left by hand");
                log.Info($"files still in use, retrying ({e.Message})");
                Thread.Sleep(2000 * attempt);
            }
        }
    }
}

/// <summary>`raval service start|stop|restart`: the installation's services in the right order (the database first),
/// or PostgreSQL through pg_ctl for an installation without services. The installer stops them with it before an upgrade.</summary>
internal static class ServiceCommand
{
    public const string Usage = """
        raval service start|stop|restart [--data-dir DIR]
          Windows services: RavalDB then Raval (stop: the reverse, and processes left over from the program folder,
          PostgreSQL's included, are ended). stop also holds them: they stay stopped, after a restart of Windows too,
          until `raval service start` or setup (their start type is disabled meanwhile), so that a restart Windows'
          service recovery had already planned cannot start them in the middle of maintenance or an upgrade.
          Without services (setup --no-service): PostgreSQL with pg_ctl; the application is `raval serve`.
        """;

    public static Task<int> Run(string[] args)
    {
        var action = args.FirstOrDefault(a => !a.StartsWith('-'))?.ToLowerInvariant();
        if (action is not ("start" or "stop" or "restart")) { Console.Error.WriteLine(Usage); return Task.FromResult(2); }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        using var log = new InstallLog();
        try
        {
            if (OperatingSystem.IsWindows() && !WinMachine.IsElevated()) throw new SetupException("run `raval service` from an elevated prompt");
            var o = RavalConfig.Load(dataDir);
            if (OperatingSystem.IsWindows() && WinServices.Exists(names.DbService))
            {
                var installDir = InstallPaths.Normalize(WinMachine.RegistryValue(names, "InstallDir") ?? AppContext.BaseDirectory);
                if (action is "stop" or "restart")
                {
                    // held before they are stopped: a restart Windows' recovery has already queued (RavalDB stops with an
                    // error after a crash or a failed start) would start them again, also while an upgrade, whose
                    // installer stops them with this command, replaces their files
                    WinServices.Hold(names.AppService, log);
                    WinServices.Hold(names.DbService, log);
                    WinServices.Stop(names.AppService, log, TimeSpan.FromMinutes(2));
                    WinServices.Stop(names.DbService, log, DbServicePlan.StopWait);
                    // PostgreSQL processes left from a crash (also one that never ran) keep the cluster's shared memory
                    // and port: found by the path of their program and ended
                    ProcessTools.WaitForInstallation(installDir, names, TimeSpan.FromSeconds(30), log, kill: true);
                }
                if (action is "start" or "restart")
                {
                    WinServices.Release(names.DbService, ServiceStartPlan.SetupMode(delayed: false), log, enable: true);
                    if (WinServices.Exists(names.AppService)) WinServices.Release(names.AppService, ServiceStartPlan.SetupMode(delayed: true), log, enable: true);
                    WinServices.Start(names.DbService, log, DbServicePlan.StartWait, () => o.Db.PgDataDir is { } cluster ? PgServer.TailLog(cluster) : null);
                    if (WinServices.Exists(names.AppService)) WinServices.Start(names.AppService, log, TimeSpan.FromMinutes(3));
                }
                else log.Info($"{names.AppService} and {names.DbService} stay stopped, after a restart of Windows too, until `raval service start` (or setup)");
                return Task.FromResult(0);
            }
            if (o.Db.PgBinDir is not { } bin || o.Db.PgDataDir is not { } pgData || !File.Exists(PgServer.Exe(bin, "pg_ctl")))
                throw new SetupException("no services and no bundled PostgreSQL in raval.json (db.pgBinDir, db.pgDataDir): nothing to start or stop here");
            var pgCtl = PgServer.Exe(bin, "pg_ctl");
            if (action is "stop" or "restart")
                Proc.Run(pgCtl, ["stop", "-D", pgData, "-m", "fast", "-w", "-t", "120"], log, new ProcOptions { Check = false });
            if (action is "start" or "restart")
            {
                Proc.Run(pgCtl, ["start", "-D", pgData, "-l", Path.Combine(o.LogsDir, "postgresql.log"), "-w", "-t", "300"], log,
                    new ProcOptions { DetachedChildren = true, Timeout = TimeSpan.FromMinutes(6) });
                log.Info($"PostgreSQL is running; start the application with: raval serve --data-dir \"{dataDir}\"");
            }
            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            log.Error(e is SetupException ? e.Message : e.ToString());
            return Task.FromResult(1);
        }
    }
}
