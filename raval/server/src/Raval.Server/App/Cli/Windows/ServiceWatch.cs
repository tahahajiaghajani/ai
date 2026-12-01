using System.ComponentModel;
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
/// crash recovery, a killed process), so Windows never applies RavalDB's own restart actions. Raval supervises it:
/// when RavalDB is stopped while Raval runs, Raval starts it again (setup lets Raval's service account start RavalDB,
/// <see cref="WinServices.AllowStart"/>), retrying with a growing pause while PostgreSQL's last processes still hold
/// the port or the shared memory. Raval keeps running meanwhile (its pages answer that the database is unavailable,
/// its connection pool reconnects by itself). Only an installation whose setup did not grant that right falls back
/// to ending Raval as failed, so that Windows' recovery for Raval starts RavalDB with it. A stop asked of the services
/// stops Raval first (RavalDB is its dependency), so this never fights an administrator.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DatabaseServiceWatch(IHostApplicationLifetime lifetime, ILogger<DatabaseServiceWatch> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(6); // pg_ctl waits up to 300 s for PostgreSQL

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var names = InstallNames.Current;
        var watch = new ServiceWatch();
        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(ct))
        {
            var status = WinServices.Status(names.DbService);
            var stopping = ct.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested;
            switch (watch.Next(status is null ? null : status == ServiceControllerStatus.Stopped, stopping, DateTime.UtcNow))
            {
                case ServiceWatch.Verdict.Done:
                    return;
                case ServiceWatch.Verdict.Watch:
                    continue;
                case ServiceWatch.Verdict.Start:
                    if (watch.FailedStarts == 0)
                        log.LogError("The database service {DbService} stopped while {AppService} runs (PostgreSQL ended; its last lines are in the cluster's " +
                                     "log folder or the Application event log, source PostgreSQL): {AppService} starts it again.",
                            names.DbService, names.AppService, names.AppService);
                    var result = await Task.Run(() => TryStart(names.DbService, ct), ct);
                    watch.Started(result.Outcome, DateTime.UtcNow);
                    if (result.Outcome == ServiceWatch.StartOutcome.Running) log.LogWarning("{DbService} runs again.", names.DbService);
                    else if (result.Outcome == ServiceWatch.StartOutcome.Failed)
                    {
                        log.LogError("{DbService} could not be started ({Reason}); the next try is in {Seconds} s.",
                            names.DbService, result.Reason, (int)(watch.NotBefore - DateTime.UtcNow).TotalSeconds);
                        if (watch.FailedStarts == 3)
                            log.LogCritical("{DbService} has not started for {Tries} tries. PostgreSQL's reason is in the Application event log (source " +
                                            "PostgreSQL). \"pre-existing shared memory block is still in use\" means old postgres.exe processes of this " +
                                            "installation still run (account NT SERVICE\\{DbService}): end them in Task Manager or restart Windows. {AppService} keeps trying.",
                                names.DbService, watch.FailedStarts, names.DbService, names.AppService);
                    }
                    continue;
                case ServiceWatch.Verdict.EndAsFailed:
                    log.LogCritical("The database service {DbService} stopped while {AppService} runs, and {AppService} may not start it (run raval setup " +
                                    "again to grant that): {AppService} ends as failed, so that Windows restarts it together with {DbService}.",
                        names.DbService, names.AppService, names.AppService, names.AppService, names.DbService);
                    await Serilog.Log.CloseAndFlushAsync();
                    // no clean stop: that reports exit code 0 and Windows would not restart anything (the Application event
                    // log records this reason)
                    Environment.FailFast($"{names.DbService} (PostgreSQL) stopped while {names.AppService} was running: {names.AppService} ends so that Windows' service recovery restarts both.");
                    return;
            }
        }
    }

    /// <summary>Asks the service control manager to start the database service and waits until it runs or stops again.</summary>
    private static (ServiceWatch.StartOutcome Outcome, string? Reason) TryStart(string name, CancellationToken ct)
    {
        try
        {
            using var sc = new ServiceController(name);
            sc.Refresh();
            if (sc.Status == ServiceControllerStatus.Stopped) sc.Start();
            var started = DateTime.UtcNow;
            while (DateTime.UtcNow - started < StartTimeout && !ct.IsCancellationRequested)
            {
                Thread.Sleep(1000);
                sc.Refresh();
                if (sc.Status == ServiceControllerStatus.Running) return (ServiceWatch.StartOutcome.Running, null);
                // right after the request the state may still read "stopped"; later it means PostgreSQL ended again
                if (sc.Status == ServiceControllerStatus.Stopped && DateTime.UtcNow - started > TimeSpan.FromSeconds(5))
                    return (ServiceWatch.StartOutcome.Failed, "PostgreSQL ended while starting");
            }
            return (ServiceWatch.StartOutcome.Failed, $"still {sc.Status} after {(int)StartTimeout.TotalSeconds} s");
        }
        catch (InvalidOperationException e) when (e.InnerException is Win32Exception { NativeErrorCode: 5 })
        {
            return (ServiceWatch.StartOutcome.Denied, e.InnerException.Message); // ERROR_ACCESS_DENIED: setup did not grant the right
        }
        catch (InvalidOperationException e)
        {
            return (ServiceWatch.StartOutcome.Failed, e.InnerException?.Message ?? e.Message);
        }
    }
}

/// <summary>The decisions of <see cref="DatabaseServiceWatch"/> (any operating system, so they are tested anywhere).</summary>
internal sealed class ServiceWatch
{
    public enum Verdict { Watch, Start, EndAsFailed, Done }
    public enum StartOutcome { Running, Failed, Denied }

    /// <summary>The longest pause between two tries.</summary>
    public static readonly TimeSpan MaxPause = TimeSpan.FromMinutes(2);

    /// <summary>Tries in a row that did not bring the database service back.</summary>
    public int FailedStarts { get; private set; }
    /// <summary>No new try before this time (UTC).</summary>
    public DateTime NotBefore { get; private set; } = DateTime.MinValue;
    private bool _denied;

    /// <summary>One look at the database service (<paramref name="serviceStopped"/>; null: there is no such service).</summary>
    public Verdict Next(bool? serviceStopped, bool stopping, DateTime now)
    {
        if (serviceStopped is null) return Verdict.Done;
        if (stopping) return Verdict.Watch;
        if (serviceStopped == false)
        {
            FailedStarts = 0;
            NotBefore = DateTime.MinValue;
            return Verdict.Watch;
        }
        if (_denied) return Verdict.EndAsFailed;
        return now < NotBefore ? Verdict.Watch : Verdict.Start;
    }

    /// <summary>What a try gave: a failed one pauses 10 s, then 20, 40, 80 s and at most <see cref="MaxPause"/>.</summary>
    public void Started(StartOutcome outcome, DateTime now)
    {
        switch (outcome)
        {
            case StartOutcome.Running:
                FailedStarts = 0;
                NotBefore = DateTime.MinValue;
                break;
            case StartOutcome.Denied:
                _denied = true;
                break;
            default:
                FailedStarts++;
                var pause = TimeSpan.FromSeconds(10 * Math.Pow(2, Math.Min(FailedStarts - 1, 10)));
                NotBefore = now + (pause < MaxPause ? pause : MaxPause);
                break;
        }
    }
}
