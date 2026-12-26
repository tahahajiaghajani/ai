using System.Runtime.Versioning;
using System.ServiceProcess;
using Microsoft.Extensions.Hosting.WindowsServices;
using Raval.Core.Modules;
using Raval.Core.Persian;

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
/// A safety net for RavalDB. RavalDB (raval.exe db-service) stops with an error code when PostgreSQL ends on its own,
/// and Windows' recovery actions start it again after 5 s, 15 s, then every minute; Raval keeps running meanwhile (its
/// pages answer that the database is unavailable, its connection pool reconnects by itself). Only when RavalDB stays
/// stopped longer than that (an installation whose RavalDB is still pg_ctl, which reports a clean stop, or recovery
/// actions someone removed) does Raval start it itself (setup lets Raval's service account start RavalDB,
/// <see cref="WinServices.AllowStart"/>), retrying with a growing pause. Without that right Raval ends as failed, so
/// that Windows' recovery for Raval starts RavalDB with it. A stop asked of the services stops Raval first (RavalDB is
/// its dependency), so this never fights an administrator. How long RavalDB has been stopped is told by the looks (every
/// 10 s) and by RavalDB's newest event in the Application log: a run between two looks — PostgreSQL ending again within
/// seconds of Windows' restart, as crashes back to back do — leaves the looks seeing it stopped throughout, and would
/// otherwise have Raval start it while Windows' restart is still queued (<see cref="ServiceWatch.Confirm"/>).
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class DatabaseServiceWatch(IHostApplicationLifetime lifetime, ILogger<DatabaseServiceWatch> log) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(10);
    /// <summary>RavalDB has no start limit of its own (a crash recovery takes what it takes).</summary>
    private static readonly TimeSpan StartTimeout = TimeSpan.FromMinutes(30);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var names = InstallNames.Current;
        var watch = new ServiceWatch();
        if (WinServices.CanStart(names.DbService) == false)
            log.LogWarning("{AppService} may not start {DbService} (raval setup grants that): should {DbService} stay stopped although Windows' service " +
                           "recovery should start it, {AppService} ends as failed so that Windows starts both.",
                names.AppService, names.DbService, names.DbService, names.AppService);
        using var timer = new PeriodicTimer(Every);
        while (await timer.WaitForNextTickAsync(ct))
        {
            var look = WinServices.Look(names.DbService);
            var verdict = watch.Next(ServiceWatch.Classify((int?)look.Status, look.Error), Stopping(), DateTime.UtcNow);
            // the looks saw RavalDB stopped long enough, but it may have run between two of them (Windows' recovery
            // restarted it and PostgreSQL ended again within one interval): its newest event in the Application log tells
            DateTime? newest = null;
            verdict = watch.Confirm(verdict, since => newest = NewestEvent(names, since, ct), Stopping, DateTime.UtcNow);
            switch (verdict)
            {
                case ServiceWatch.Verdict.Done:
                    log.LogInformation("{DbService} does not exist: {AppService} no longer watches it.", names.DbService, names.AppService);
                    return;
                case ServiceWatch.Verdict.Warn:
                    log.LogWarning("The state of {DbService} cannot be read ({Reason}); {AppService} keeps looking.", names.DbService, look.Reason, names.AppService);
                    continue;
                case ServiceWatch.Verdict.Watch:
                    continue;
                case ServiceWatch.Verdict.Restarted:
                    // started by Windows' recovery (or by someone) and stopped again: not Raval's to start yet, but each is a
                    // failure of RavalDB, and from the third in a row Raval's log says where to look, as after three failed
                    // tries of its own
                    log.LogWarning("{DbService} was started again after {AppService} saw it stopped, and has stopped again (its newest event in the " +
                                   "Application log is from {Time}): {AppService} starts it only if it stays stopped {Grace} s from then.",
                        names.DbService, names.AppService, TehranClock.Format(newest!.Value, "HH:mm:ss"), names.AppService,
                        (int)ServiceWatch.Grace.TotalSeconds);
                    if (watch.Restarts == 3)
                        log.LogCritical("{DbService} has stopped again {Times} times in a row after being started: why is in the cluster's log folder " +
                                        "(db-service.log and PostgreSQL's own log) and the Application event log (source {DbService}). {AppService} keeps watching it.",
                            names.DbService, watch.Restarts, names.DbService, names.AppService);
                    continue;
                case ServiceWatch.Verdict.Start:
                    if (watch.FailedStarts == 0)
                        log.LogError("{DbService} has been stopped for {Seconds} s and Windows' service recovery did not start it: {AppService} starts it " +
                                     "(PostgreSQL's last lines are in the cluster's log folder, db-service.log there says why it stopped).",
                            names.DbService, (int)(DateTime.UtcNow - watch.StoppedSince!.Value).TotalSeconds, names.AppService);
                    var (outcome, reason) = await TryStart(names.DbService, ct);
                    watch.Started(outcome, DateTime.UtcNow);
                    switch (outcome)
                    {
                        case ServiceWatch.StartOutcome.Running:
                            log.LogWarning("{DbService} runs again.", names.DbService);
                            break;
                        case ServiceWatch.StartOutcome.Failed:
                            log.LogError("{DbService} could not be started ({Reason}); the next try is in {Seconds} s.",
                                names.DbService, reason, (int)(watch.NotBefore - DateTime.UtcNow).TotalSeconds);
                            if (watch.FailedStarts == 3)
                                log.LogCritical("{DbService} has not started for {Tries} tries: why is in the cluster's log folder (db-service.log and " +
                                                "PostgreSQL's own log) and the Application event log (source {DbService}). {AppService} keeps trying.",
                                    names.DbService, watch.FailedStarts, names.DbService, names.AppService);
                            break;
                        case ServiceWatch.StartOutcome.Denied:
                            log.LogWarning("{AppService} may not start {DbService} ({Reason}).", names.AppService, names.DbService, reason);
                            break;
                    }
                    continue;
                case ServiceWatch.Verdict.EndAsFailed:
                    log.LogCritical("The database service {DbService} stays stopped while {AppService} runs, and {AppService} may not start it (run raval setup " +
                                    "again to grant that): {AppService} ends as failed, so that Windows restarts it together with {DbService}.",
                        names.DbService, names.AppService, names.AppService, names.AppService, names.DbService);
                    await Serilog.Log.CloseAndFlushAsync();
                    // no clean stop: that reports exit code 0 and Windows would not restart anything (the Application event
                    // log records this reason)
                    Environment.FailFast($"{names.DbService} (PostgreSQL) stayed stopped while {names.AppService} was running: {names.AppService} ends so that Windows' service recovery restarts both.");
                    return;
            }
        }

        bool Stopping() => ct.IsCancellationRequested || lifetime.ApplicationStopping.IsCancellationRequested;
    }

    /// <summary>When the database service last wrote to the Application log after <paramref name="since"/> (UTC), or null
    /// when it has not or the log cannot be read: the looks alone decide then (said once). Raval's stop cancels the
    /// reading, and only that cancellation goes through (<see cref="ServiceWatch.Unreadable"/>).</summary>
    private DateTime? NewestEvent(InstallNames names, DateTime since, CancellationToken ct)
    {
        try
        {
            return WinEventLog.Newest(names.DbService, since, ct);
        }
        catch (Exception e) when (ServiceWatch.Unreadable(e, ct))
        {
            if (!_eventLogUnread)
                log.LogWarning("The Application event log cannot be read ({Reason}): {AppService} cannot tell whether {DbService} ran between two of its looks, " +
                               "and may start it before Windows' service recovery does.", e.Message, names.AppService, names.DbService);
            _eventLogUnread = true;
            return null;
        }
    }

    private bool _eventLogUnread;

    /// <summary>Asks the service control manager to start the database service and waits until it runs or stops again.
    /// Start is only asked of a stopped service: one that is stopping is waited for, one that starts (Windows' recovery
    /// may be at it) only followed.</summary>
    private static async Task<(ServiceWatch.StartOutcome Outcome, string? Reason)> TryStart(string name, CancellationToken ct)
    {
        try
        {
            var look = WinServices.Look(name);
            var settle = DateTime.UtcNow + TimeSpan.FromSeconds(60);
            while (look.Status == ServiceControllerStatus.StopPending && DateTime.UtcNow < settle)
            {
                await Task.Delay(1000, ct);
                look = WinServices.Look(name);
            }
            if (look.Status == ServiceControllerStatus.Running) return (ServiceWatch.StartOutcome.Running, null);
            if (look.Status == ServiceControllerStatus.Stopped)
            {
                ct.ThrowIfCancellationRequested(); // Raval stops: nothing is started
                var (result, reason) = WinServices.RequestStart(name);
                switch (result)
                {
                    case StartRequest.NoRight: return (ServiceWatch.StartOutcome.Denied, reason);
                    case StartRequest.Missing: return (ServiceWatch.StartOutcome.Failed, $"{name} no longer exists");
                    case StartRequest.Refused: return (ServiceWatch.StartOutcome.Failed, reason);
                }
            }
            else if (look.Status != ServiceControllerStatus.StartPending)
                return (ServiceWatch.StartOutcome.Failed, look.Status is null ? look.Reason : $"{name} is {look.Status}");
            var started = DateTime.UtcNow;
            while (DateTime.UtcNow - started < StartTimeout)
            {
                await Task.Delay(1000, ct);
                look = WinServices.Look(name);
                if (look.Status == ServiceControllerStatus.Running) return (ServiceWatch.StartOutcome.Running, null);
                // right after the request the state may still read "stopped"; later it means PostgreSQL ended again
                if (look.Status == ServiceControllerStatus.Stopped && DateTime.UtcNow - started > TimeSpan.FromSeconds(5))
                    return (ServiceWatch.StartOutcome.Failed, "PostgreSQL ended while starting");
            }
            return (ServiceWatch.StartOutcome.Failed, $"still {look.Status?.ToString() ?? look.Reason} after {StartTimeout.TotalMinutes:0} min");
        }
        catch (OperationCanceledException)
        {
            return (ServiceWatch.StartOutcome.Cancelled, null); // Raval stops: no try, no failure
        }
    }
}

/// <summary>The decisions of <see cref="DatabaseServiceWatch"/> (any operating system, so they are tested anywhere).</summary>
internal sealed class ServiceWatch
{
    public enum Look { Running, Starting, Stopping, Stopped, Missing, Unknown }
    public enum Verdict { Watch, Start, EndAsFailed, Done, Warn, Restarted }
    public enum StartOutcome { Running, Failed, Denied, Cancelled }

    /// <summary>How long RavalDB must stay stopped before Raval starts it itself: longer than Windows' longest restart
    /// delay for it (60 s), so Raval never races the service control manager.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(75);
    /// <summary>The longest pause between two tries.</summary>
    public static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(60);
    /// <summary>A state that cannot be read is reported at most this often.</summary>
    public static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(10);

    /// <summary>Tries in a row that did not bring the database service back.</summary>
    public int FailedStarts { get; private set; }
    /// <summary>Times in a row the database service was found started again (by Windows' recovery, or by someone) after
    /// the looks saw it stopped, and stopped again before a look saw it running (<see cref="Verdict.Restarted"/>).</summary>
    public int Restarts { get; private set; }
    /// <summary>No new try before this time (UTC).</summary>
    public DateTime NotBefore { get; private set; } = DateTime.MinValue;
    /// <summary>Since when the database service counts as stopped (UTC): the look that first saw it stopped, or its newest
    /// event in the Application log after that (<see cref="SeenAlive"/>); null while the looks see it otherwise.</summary>
    public DateTime? StoppedSince { get; private set; }
    private bool _denied;
    private DateTime? _lastWarning;
    /// <summary>The end of the watch's own last try (UTC): the database service's events until then belong to the run
    /// that try started, not to a run of Windows' recovery.</summary>
    private DateTime _triedAt = DateTime.MinValue;

    /// <summary>A service state as the service control manager gives it (1 stopped, 2 start pending, 3 stop pending,
    /// 4 running, 5 continue pending, 6 pause pending, 7 paused), or the error of the query: only
    /// ERROR_SERVICE_DOES_NOT_EXIST (1060) means there is no service.</summary>
    public static Look Classify(int? state, int error) => state switch
    {
        1 => Look.Stopped,
        2 or 5 => Look.Starting,
        3 or 6 => Look.Stopping,
        4 or 7 => Look.Running,
        null when error == 1060 => Look.Missing,
        _ => Look.Unknown,
    };

    /// <summary>One look at the database service.</summary>
    public Verdict Next(Look look, bool stopping, DateTime now)
    {
        if (look == Look.Missing) return Verdict.Done;
        if (look == Look.Unknown)
        {
            if (_lastWarning is { } last && now - last < WarnEvery) return Verdict.Watch;
            _lastWarning = now;
            return Verdict.Warn;
        }
        _lastWarning = null;
        if (stopping) return Verdict.Watch;
        if (look != Look.Stopped)
        {
            // running, or Windows' recovery (or someone) is starting or stopping it
            StoppedSince = null;
            if (look == Look.Running)
            {
                FailedStarts = 0;
                Restarts = 0;
                NotBefore = DateTime.MinValue;
            }
            return Verdict.Watch;
        }
        StoppedSince ??= now;
        if (now - StoppedSince.Value < Grace) return Verdict.Watch;
        if (_denied) return Verdict.EndAsFailed;
        return now < NotBefore ? Verdict.Watch : Verdict.Start;
    }

    /// <summary>
    /// A verdict of <see cref="Next"/> once the database service's newest sign of life is read: a start, or an end as
    /// failed, only stands when it has not run since the looks saw it stopped (<see cref="SeenAlive"/>), else the verdict
    /// is <see cref="Verdict.Restarted"/> and the grace runs again from its newest event. <paramref name="newestEvent"/>
    /// gives its newest event in the Application log after a time (null: none, or the log cannot be read — the looks
    /// decide then); it is asked from the stop the looks saw or, when later, the end of the watch's own last try (what
    /// came before either is no sign of life, so the log is never read further back than that again). The reading takes a
    /// while: a stop of Raval that began meanwhile (<paramref name="stopping"/>, asked after it) leaves both undone.
    /// </summary>
    public Verdict Confirm(Verdict verdict, Func<DateTime, DateTime?> newestEvent, Func<bool> stopping, DateTime now)
    {
        if (verdict is not (Verdict.Start or Verdict.EndAsFailed) || StoppedSince is not { } since) return verdict;
        var newest = newestEvent(since > _triedAt ? since : _triedAt);
        if (stopping()) return Verdict.Watch;
        if (newest is not { } at || !SeenAlive(at, now)) return verdict;
        Restarts++;
        return Verdict.Restarted;
    }

    /// <summary>Whether a reading of the Application log that failed with <paramref name="e"/> leaves the decision to the
    /// looks: every failure does but the cancellation of Raval's own stop (<paramref name="ct"/>), which ends the watch.
    /// System.Diagnostics.EventLog raises an OperationCanceledException of its own for any reading that ends with
    /// ERROR_CANCELLED or RPC_S_CALL_CANCELED, whoever cancelled it; ending the watch for that while Raval runs would stop
    /// Raval cleanly (the host stops when a background service fails), with exit code 0, which Windows' recovery does not
    /// restart.</summary>
    public static bool Unreadable(Exception e, CancellationToken ct) => e is not OperationCanceledException || !ct.IsCancellationRequested;

    /// <summary>
    /// The database service's newest sign of life (UTC): its newest event in the Application log, which it writes whenever
    /// it starts, crashes or stops. A run between two looks — Windows' recovery restarted it and PostgreSQL ended again
    /// within one interval, as crashes back to back do — leaves every look seeing it stopped, so by the looks alone the
    /// stop dates from before that run, and the watch would start it while Windows' restart is still queued. An event
    /// after the stop the looks saw (and after the watch's own last try, whose run writes events too) moves the stop to
    /// it; true when the service is then within <see cref="Grace"/> again: no start, nor an end as failed, yet.
    /// </summary>
    public bool SeenAlive(DateTime at, DateTime now)
    {
        if (StoppedSince is not { } since || at <= since || at <= _triedAt) return false;
        StoppedSince = at < now ? at : now;
        return now - StoppedSince.Value < Grace;
    }

    /// <summary>What a try gave: a failed one pauses 10 s, then 20, 40 s and at most <see cref="MaxPause"/>; a cancelled
    /// one (Raval stops) changes nothing.</summary>
    public void Started(StartOutcome outcome, DateTime now)
    {
        switch (outcome)
        {
            case StartOutcome.Cancelled:
                break;
            case StartOutcome.Running:
                FailedStarts = 0;
                Restarts = 0;
                NotBefore = DateTime.MinValue;
                StoppedSince = null;
                _triedAt = now;
                break;
            case StartOutcome.Denied:
                _denied = true;
                break;
            default:
                FailedStarts++;
                var pause = TimeSpan.FromSeconds(10 * Math.Pow(2, Math.Min(FailedStarts - 1, 10)));
                NotBefore = now + (pause < MaxPause ? pause : MaxPause);
                _triedAt = now;
                break;
        }
    }
}
