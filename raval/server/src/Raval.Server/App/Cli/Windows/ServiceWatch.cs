using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;
using Raval.Core.Modules;

namespace Raval.App.Install;

/// <summary>The installation's part of the running server: <see cref="DatabaseServiceWatch"/> when Raval runs as a
/// Windows service.</summary>
public sealed class InstallationModule : IModule
{
    public string Name => "installation";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService()) services.AddHostedService<DatabaseServiceWatch>();
    }
}

/// <summary>
/// RavalDB is `pg_ctl runservice`, which reports "stopped" with exit code 0 whenever PostgreSQL ends (a crash, a failed
/// crash recovery, a killed process), so Windows never applies RavalDB's restart actions, and the installation stayed
/// down while Raval ran against no database. Raval watches RavalDB instead: when it stays stopped while Raval runs,
/// Raval ends as failed - Windows' recovery restarts Raval after 5 s, and starting Raval starts RavalDB first (its
/// dependency). A stop asked of the services stops Raval first, so this never fights an administrator.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DatabaseServiceWatch(IHostApplicationLifetime lifetime, ILogger<DatabaseServiceWatch> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var names = InstallNames.Current;
        var stopped = 0;
        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(ct))
        {
            var status = WinServices.Status(names.DbService);
            (stopped, var verdict) = ServiceWatch.Next(stopped, status is null ? null : status == ServiceControllerStatus.Stopped,
                ct.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested);
            if (verdict == ServiceWatch.Verdict.Done) return;
            if (verdict == ServiceWatch.Verdict.Watch) continue;
            log.LogCritical("The database service {DbService} stopped while {AppService} runs (PostgreSQL ended; its last lines are in the cluster's log folder): " +
                            "{AppService} ends as failed, so that Windows restarts it together with {DbService}.", names.DbService, names.AppService, names.AppService, names.DbService);
            await Serilog.Log.CloseAndFlushAsync();
            // no clean stop: that reports exit code 0 and Windows would not restart anything (the Application event log
            // records this reason)
            Environment.FailFast($"{names.DbService} (PostgreSQL) stopped while {names.AppService} was running: {names.AppService} ends so that Windows' service recovery restarts both.");
        }
    }
}

/// <summary>The decision of <see cref="DatabaseServiceWatch"/> (any operating system, so it is tested anywhere).</summary>
internal static class ServiceWatch
{
    public enum Verdict { Watch, EndAsFailed, Done }

    /// <summary>One look at the database service: <paramref name="stopped"/> counts the looks in a row that found it
    /// stopped (<paramref name="serviceStopped"/>; null: there is no such service); two (20 to 40 s) end Raval as
    /// failed, unless Raval is stopping itself.</summary>
    public static (int Stopped, Verdict Verdict) Next(int stopped, bool? serviceStopped, bool stopping)
    {
        if (serviceStopped is null) return (0, Verdict.Done);
        if (stopping || serviceStopped == false) return (0, Verdict.Watch);
        return stopped + 1 >= 2 ? (stopped + 1, Verdict.EndAsFailed) : (stopped + 1, Verdict.Watch);
    }
}
