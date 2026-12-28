using Raval.App.Install;
using static Raval.App.Install.ServiceWatch;

namespace Raval.Tests.Packaging;

/// <summary>RavalDB (raval.exe db-service) stops with an error when PostgreSQL ends, and Windows' recovery actions start
/// it again after 5, 15, then 60 s. The Raval service's watch is a safety net: it starts RavalDB itself only when it
/// stays stopped longer than that, retrying with a growing pause (at most a minute); only without the start right does
/// Raval end as failed so that Windows' recovery for Raval starts RavalDB with it.</summary>
public class ServiceWatchTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Windows_recovery_gets_its_chance_before_Raval_starts_its_database_service()
    {
        var w = new ServiceWatch();
        Assert.Equal(Verdict.Watch, w.Next(Look.Running, stopping: false, T0));
        // PostgreSQL ended: RavalDB is stopped, and Windows restarts it after 5 s (15 s, 60 s on later failures)
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, T0));
        Assert.Equal(T0, w.StoppedSince);
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, T0.AddSeconds(60)));
        // Windows is at it: starting (a crash recovery may take long) and running reset the wait
        Assert.Equal(Verdict.Watch, w.Next(Look.Starting, stopping: false, T0.AddSeconds(70)));
        Assert.Null(w.StoppedSince);
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, T0.AddSeconds(80)));
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, T0.AddSeconds(80) + Grace - TimeSpan.FromSeconds(1)));
        // stopped longer than Windows' longest restart delay: Raval starts it
        Assert.True(Grace > TimeSpan.FromSeconds(60));
        Assert.Equal(Verdict.Start, w.Next(Look.Stopped, stopping: false, T0.AddSeconds(80) + Grace));
    }

    [Fact]
    public void Failed_tries_pause_longer_each_time_but_never_more_than_a_minute()
    {
        var w = new ServiceWatch();
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, T0));
        var t = T0 + Grace;
        Assert.Equal(Verdict.Start, w.Next(Look.Stopped, stopping: false, t));
        w.Started(StartOutcome.Failed, t);
        Assert.Equal(1, w.FailedStarts);
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, t.AddSeconds(9)));
        Assert.Equal(Verdict.Start, w.Next(Look.Stopped, stopping: false, t.AddSeconds(10)));
        w.Started(StartOutcome.Failed, t.AddSeconds(10));
        Assert.Equal(t.AddSeconds(30), w.NotBefore); // 20 s
        w.Started(StartOutcome.Failed, t.AddSeconds(30));
        Assert.Equal(t.AddSeconds(70), w.NotBefore); // 40 s
        for (var i = 0; i < 10; i++) w.Started(StartOutcome.Failed, t);
        Assert.Equal(t + MaxPause, w.NotBefore);
        Assert.Equal(TimeSpan.FromSeconds(60), MaxPause);

        // it runs again: the count starts over, and the next stop waits for Windows' recovery first
        w.Started(StartOutcome.Running, t);
        Assert.Equal(0, w.FailedStarts);
        Assert.Null(w.StoppedSince);
        Assert.Equal(Verdict.Watch, w.Next(Look.Running, stopping: false, t));
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, t.AddSeconds(1)));
    }

    /// <summary>
    /// The smoke test's crashes back to back (CI, 2026-12-25): Windows' recovery restarted RavalDB after 15 s, then 60 s,
    /// and each run lasted a few seconds — between two looks — so the looks saw it stopped from one crash on and, at the
    /// fourth, Raval started it a second after the crash, with Windows' 60 s restart still queued (and `raval service stop`
    /// about to hold it). RavalDB's newest event in the Application log is its latest sign of life: the grace counts from it.
    /// </summary>
    [Fact]
    public void A_run_between_two_looks_starts_the_grace_again_from_its_newest_event()
    {
        var w = new ServiceWatch();
        var log = new FakeLog();
        Assert.Equal(Verdict.Watch, Turn(w, Look.Running, T0, log));
        var stopped = T0.AddSeconds(10);
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, stopped, log)); // a crash; the runs after it fall between looks
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, stopped + Grace - TimeSpan.FromSeconds(1), log));
        Assert.Empty(log.Asked); // within the grace the looks decide alone
        var crash = stopped + Grace + TimeSpan.FromSeconds(1); // another crash, the moment before this look
        var look = crash.AddSeconds(1);
        log.Events.Add(crash);
        // by the looks alone: stopped longer than the grace
        var verdict = w.Next(Look.Stopped, stopping: false, look);
        Assert.Equal(Verdict.Start, verdict);
        // but RavalDB wrote its crash to the Application log a second ago: it ran after it was seen stopped
        Assert.Equal(Verdict.Restarted, w.Confirm(verdict, log.Newest, NotStopping, look));
        Assert.Equal(stopped, Assert.Single(log.Asked)); // read back to the stop the looks saw
        Assert.Equal(crash, w.StoppedSince);
        Assert.Equal(1, w.Restarts);
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, look.AddSeconds(10), log));
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, crash + Grace - TimeSpan.FromSeconds(1), log));
        // Windows' restart never came: the same event is no news, and the watch starts it
        Assert.Equal(Verdict.Start, Turn(w, Look.Stopped, crash + Grace, log));
        Assert.Equal(crash, log.Asked[^1]);
        Assert.Equal(crash, w.StoppedSince);
    }

    /// <summary>A try of the watch that ran nothing (StartService refused: RavalDB disabled, its account cannot log on)
    /// leaves no event: every later reading goes back to the end of the last try, not to the stop — what came before the
    /// try is no sign of life anyway, and on a server with a busy Application log each reading back to the stop would
    /// read up to <see cref="WinEventLog.MaxRead"/> events a minute for as long as RavalDB stays down.</summary>
    [Fact]
    public void After_a_try_the_Application_log_is_read_back_only_to_its_end()
    {
        var w = new ServiceWatch();
        var log = new FakeLog();
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, T0, log));
        var t = T0 + Grace;
        Assert.Equal(Verdict.Start, Turn(w, Look.Stopped, t, log));
        Assert.Equal(T0, log.Asked[^1]);
        w.Started(StartOutcome.Failed, t.AddSeconds(1));
        Assert.Equal(Verdict.Start, Turn(w, Look.Stopped, t.AddSeconds(11), log)); // after the first pause, 10 s
        Assert.Equal(t.AddSeconds(1), log.Asked[^1]);
        w.Started(StartOutcome.Failed, t.AddSeconds(12));
        Assert.Equal(Verdict.Start, Turn(w, Look.Stopped, t.AddSeconds(32), log)); // after 20 s
        Assert.Equal(t.AddSeconds(12), log.Asked[^1]);
        Assert.Equal(T0, w.StoppedSince); // the stop still counts from the look that saw it
        Assert.Equal(3, log.Asked.Count);
    }

    [Fact]
    public void Only_events_after_the_stop_and_after_the_watchs_own_try_are_signs_of_life()
    {
        var w = new ServiceWatch();
        Assert.False(w.SeenAlive(T0, T0)); // never seen stopped: nothing to move
        Assert.Null(w.StoppedSince);
        w.Next(Look.Stopped, stopping: false, T0);
        Assert.False(w.SeenAlive(T0.AddMilliseconds(-200), T0 + Grace)); // the crash it wrote just before it stopped
        Assert.False(w.SeenAlive(T0, T0 + Grace));
        Assert.Equal(T0, w.StoppedSince);
        // the watch's own try started RavalDB, which wrote events and ended again: they are that run's, not Windows'
        var t = T0 + Grace;
        Assert.Equal(Verdict.Start, w.Next(Look.Stopped, stopping: false, t));
        w.Started(StartOutcome.Failed, t.AddSeconds(6));
        Assert.False(w.SeenAlive(t.AddSeconds(5), t.AddSeconds(16)));
        Assert.Equal(Verdict.Start, w.Next(Look.Stopped, stopping: false, t.AddSeconds(16)));
        // an event after that try is another start's (Windows' recovery): the grace runs again from it
        Assert.True(w.SeenAlive(t.AddSeconds(20), t.AddSeconds(26)));
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, t.AddSeconds(36)));
        // a sign of life longer ago than the grace: stopped long enough since then, the watch starts it now
        var v = new ServiceWatch();
        v.Next(Look.Stopped, stopping: false, T0);
        Assert.False(v.SeenAlive(T0.AddSeconds(5), T0.AddSeconds(5) + Grace));
        Assert.Equal(T0.AddSeconds(5), v.StoppedSince);
        Assert.Equal(Verdict.Start, v.Next(Look.Stopped, stopping: false, T0.AddSeconds(5) + Grace));
        // an event dated after the look (the clock was set back): the stop is now at the latest
        var u = new ServiceWatch();
        u.Next(Look.Stopped, stopping: false, T0);
        Assert.True(u.SeenAlive(T0 + Grace + TimeSpan.FromSeconds(5), T0 + Grace));
        Assert.Equal(T0 + Grace, u.StoppedSince);
    }

    [Fact]
    public void Raval_that_may_not_start_its_database_service_does_not_end_while_Windows_restarts_it()
    {
        var w = new ServiceWatch();
        var log = new FakeLog();
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, T0, log));
        Assert.Equal(Verdict.Start, Turn(w, Look.Stopped, T0 + Grace, log));
        w.Started(StartOutcome.Denied, T0 + Grace);
        // Windows' recovery started RavalDB meanwhile, between two looks, and PostgreSQL ended again
        var crash = T0 + Grace + TimeSpan.FromSeconds(30);
        log.Events.Add(crash);
        var verdict = w.Next(Look.Stopped, stopping: false, crash.AddSeconds(1));
        Assert.Equal(Verdict.EndAsFailed, verdict);
        Assert.Equal(Verdict.Restarted, w.Confirm(verdict, log.Newest, NotStopping, crash.AddSeconds(1)));
        Assert.Equal(crash, w.StoppedSince);
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, crash.AddSeconds(11), log));
        Assert.Equal(Verdict.EndAsFailed, Turn(w, Look.Stopped, crash + Grace, log));
        Assert.Equal(crash, log.Asked[^1]);
    }

    /// <summary>`net stop Raval` or Windows' shutdown while the watch reads the Application log: whatever the reading
    /// gives, the watch neither starts RavalDB nor ends Raval as failed (Windows' recovery would answer a Raval that fails
    /// while it is asked to stop by starting it again).</summary>
    [Fact]
    public void A_stop_of_Raval_during_the_reading_starts_nothing_and_ends_nothing()
    {
        var w = new ServiceWatch();
        var stopping = false;
        DateTime? StopWhileReading(DateTime since)
        {
            stopping = true;
            return null;
        }
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: false, T0));
        var verdict = w.Next(Look.Stopped, stopping: false, T0 + Grace);
        Assert.Equal(Verdict.Start, verdict);
        Assert.Equal(Verdict.Watch, w.Confirm(verdict, StopWhileReading, () => stopping, T0 + Grace));
        // a Raval that may not start RavalDB does not end as failed either
        w.Started(StartOutcome.Denied, T0 + Grace);
        stopping = false;
        var later = T0 + Grace + TimeSpan.FromSeconds(10);
        verdict = w.Next(Look.Stopped, stopping: false, later);
        Assert.Equal(Verdict.EndAsFailed, verdict);
        Assert.Equal(Verdict.Watch, w.Confirm(verdict, StopWhileReading, () => stopping, later));
        // without a stop the verdict stands
        stopping = false;
        Assert.Equal(Verdict.EndAsFailed, w.Confirm(verdict, _ => null, () => stopping, later));
    }

    /// <summary>PostgreSQL does not come up again: Windows' recovery starts RavalDB every minute (from its third failure of
    /// the day on), and each run ends within seconds, between two looks. The watch never starts it — Windows is at it — but
    /// counts the restarts until a look sees RavalDB running: from the third in a row Raval's log says, as after three
    /// failed tries of its own, where to look (DatabaseServiceWatch).</summary>
    [Fact]
    public void Restarts_in_a_row_are_counted_until_the_database_service_runs()
    {
        var w = new ServiceWatch();
        var log = new FakeLog();
        var counted = new List<int>();
        for (var t = T0; t <= T0.AddMinutes(5); t = t.AddSeconds(10))
        {
            // Windows' recovery started it a few seconds after the look at the top of the minute; it ended before this one
            if (t > T0 && t.Second == 10) log.Events.Add(t.AddSeconds(-2));
            var verdict = Turn(w, Look.Stopped, t, log);
            Assert.True(verdict is Verdict.Watch or Verdict.Restarted, $"{verdict} at {t:O}");
            if (verdict == Verdict.Restarted) counted.Add(w.Restarts);
        }
        Assert.Equal(new[] { 1, 2, 3, 4 }, counted);
        Assert.Equal(0, w.FailedStarts);
        // only a look that sees it running ends the row (starting is no sign that PostgreSQL comes up)
        Assert.Equal(Verdict.Watch, Turn(w, Look.Starting, T0.AddMinutes(6), log));
        Assert.Equal(4, w.Restarts);
        Assert.Equal(Verdict.Watch, Turn(w, Look.Running, T0.AddMinutes(7), log));
        Assert.Equal(0, w.Restarts);
        // and so does a try of the watch that brought it back
        Assert.Equal(Verdict.Watch, Turn(w, Look.Stopped, T0.AddMinutes(8), log));
        log.Events.Add(T0.AddMinutes(8).AddSeconds(5));
        Assert.Equal(Verdict.Restarted, Turn(w, Look.Stopped, T0.AddMinutes(8) + Grace, log));
        Assert.Equal(1, w.Restarts);
        Assert.Equal(Verdict.Start, Turn(w, Look.Stopped, T0.AddMinutes(8).AddSeconds(5) + Grace, log));
        w.Started(StartOutcome.Running, T0.AddMinutes(10));
        Assert.Equal(0, w.Restarts);
    }

    /// <summary>System.Diagnostics.EventLog raises an OperationCanceledException of its own for ERROR_CANCELLED and
    /// RPC_S_CALL_CANCELED. While Raval runs that is a log that cannot be read — the looks decide — and not the end of the
    /// watch, which would stop Raval with exit code 0 (a background service that fails stops the host), so that Windows'
    /// recovery would not start it again. Only the reading that Raval's own stop cancelled ends the watch.</summary>
    [Fact]
    public void A_log_that_cannot_be_read_leaves_the_decision_to_the_looks_and_only_Ravals_stop_ends_the_watch()
    {
        Assert.True(Unreadable(new OperationCanceledException(), CancellationToken.None));
        Assert.True(Unreadable(new UnauthorizedAccessException(), CancellationToken.None));
        using var stop = new CancellationTokenSource();
        Assert.True(Unreadable(new OperationCanceledException(), stop.Token));
        stop.Cancel();
        Assert.False(Unreadable(new OperationCanceledException(), stop.Token)); // Raval stops: the reading it cancelled ends the watch
        Assert.False(Unreadable(new OperationCanceledException(stop.Token), stop.Token));
        // a read that failed otherwise is no answer either: Confirm then leaves the verdict to the stop
        Assert.True(Unreadable(new InvalidOperationException(), stop.Token));
    }

    /// <summary>On Windows: RavalDB's writer and the watch's reader agree (an event written as RavalDB writes its own is
    /// read back as the source's newest, in UTC); a source with nothing written after the time given has nothing; and
    /// Raval's stop cancels the reading.</summary>
    [WindowsFact]
    public void The_watch_reads_the_newest_event_RavalDB_wrote_to_the_Application_log()
    {
        if (!OperatingSystem.IsWindows()) return;
        var source = $"RavalTest-{Guid.NewGuid():N}";
        var before = DateTime.UtcNow.AddSeconds(-2);
        Assert.Null(WinEventLog.Newest(source, before.AddMinutes(-10)));
        // no cluster folder: no db-service.log, only the event (an unregistered source writes to the Application log)
        using (var log = DbServiceLog.Open(source, Path.Combine(Path.GetTempPath(), $"raval-no-cluster-{Guid.NewGuid():N}")))
            log.Info("a sign of life of a test, written the way RavalDB writes its own", eventLog: true);
        DateTime? seen = null;
        for (var i = 0; i < 50 && seen is null; i++)
        {
            seen = WinEventLog.Newest(source, before);
            if (seen is null) Thread.Sleep(200); // the event log service takes the event in shortly after
        }
        Assert.NotNull(seen);
        Assert.Equal(DateTimeKind.Utc, seen.Value.Kind);
        Assert.InRange(seen.Value, before, DateTime.UtcNow.AddSeconds(2));
        // nothing of it after its newest event, and nothing of a source that wrote none
        Assert.Null(WinEventLog.Newest(source, seen.Value));
        Assert.Null(WinEventLog.Newest($"RavalTest-{Guid.NewGuid():N}", before));
        // a token cancelled already runs the cancellation of the reading at once: it must end the reading, not throw itself
        using var stop = new CancellationTokenSource();
        stop.Cancel();
        OperationCanceledException? cancelled = null;
        try { WinEventLog.Newest(source, before.AddMinutes(-10), stop.Token); }
        catch (OperationCanceledException e) { cancelled = e; }
        Assert.NotNull(cancelled);
    }

    [Fact]
    public void A_cancelled_try_is_no_failure()
    {
        var w = new ServiceWatch();
        w.Next(Look.Stopped, stopping: false, T0);
        Assert.Equal(Verdict.Start, w.Next(Look.Stopped, stopping: false, T0 + Grace));
        w.Started(StartOutcome.Cancelled, T0 + Grace); // Raval stops (an upgrade, raval service stop, Windows' shutdown)
        Assert.Equal(0, w.FailedStarts);
        Assert.Equal(DateTime.MinValue, w.NotBefore);
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: true, T0 + Grace));
    }

    [Fact]
    public void Raval_ends_as_failed_only_when_it_may_not_start_its_database_service()
    {
        var w = new ServiceWatch();
        w.Next(Look.Stopped, stopping: false, T0);
        Assert.Equal(Verdict.Start, w.Next(Look.Stopped, stopping: false, T0 + Grace));
        w.Started(StartOutcome.Denied, T0 + Grace); // OpenService with the start right was denied: setup did not grant it
        Assert.Equal(Verdict.EndAsFailed, w.Next(Look.Stopped, stopping: false, T0 + Grace + TimeSpan.FromSeconds(10)));
        // a failed StartService (even "access denied", e.g. Windows cannot run the program) is only a failed try
        var v = new ServiceWatch();
        v.Next(Look.Stopped, stopping: false, T0);
        v.Next(Look.Stopped, stopping: false, T0 + Grace);
        v.Started(StartOutcome.Failed, T0 + Grace);
        Assert.NotEqual(Verdict.EndAsFailed, v.Next(Look.Stopped, stopping: false, T0 + Grace + TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Only_a_missing_service_ends_the_watch_and_unreadable_states_are_reported_now_and_then()
    {
        var w = new ServiceWatch();
        Assert.Equal(Verdict.Watch, w.Next(Look.Stopped, stopping: true, T0)); // Windows shuts down, `raval service stop`
        Assert.Equal(Verdict.Warn, w.Next(Look.Unknown, stopping: false, T0));
        Assert.Equal(Verdict.Watch, w.Next(Look.Unknown, stopping: false, T0.AddMinutes(5)));
        Assert.Equal(Verdict.Warn, w.Next(Look.Unknown, stopping: false, T0 + WarnEvery));
        Assert.Equal(Verdict.Watch, w.Next(Look.Running, stopping: false, T0 + WarnEvery));
        Assert.Equal(Verdict.Warn, w.Next(Look.Unknown, stopping: false, T0 + WarnEvery + TimeSpan.FromSeconds(10))); // a new problem
        Assert.Equal(Verdict.Done, w.Next(Look.Missing, stopping: false, T0)); // an installation without services
    }

    [Theory]
    [InlineData(1, 0, "Stopped")]
    [InlineData(2, 0, "Starting")]
    [InlineData(3, 0, "Stopping")]
    [InlineData(4, 0, "Running")]
    [InlineData(5, 0, "Starting")]
    [InlineData(6, 0, "Stopping")]
    [InlineData(7, 0, "Running")]
    [InlineData(null, 1060, "Missing")] // ERROR_SERVICE_DOES_NOT_EXIST: the only "no service"
    [InlineData(null, 5, "Unknown")] // access denied
    [InlineData(null, 1722, "Unknown")] // RPC server unavailable
    [InlineData(null, 1115, "Unknown")] // a shutdown in progress
    public void Service_states_and_query_errors(int? state, int error, string look) => Assert.Equal(Enum.Parse<Look>(look), Classify(state, error));

    [Fact]
    public void The_start_right_is_added_to_the_services_DACL_once()
    {
        const string sid = "S-1-5-80-1234-5678-9012-3456-7890";
        // the descriptor sc.exe sdshow prints for a new service: DACL then SACL
        const string sddl = "D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)" +
                            "S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)";
        var updated = ServiceSddl.WithStart(sddl, sid);
        Assert.Equal("D:(A;;CCLCSWRPWPDTLOCRRC;;;SY)(A;;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;BA)(A;;CCLCSWLOCRRC;;;IU)(A;;CCLCSWLOCRRC;;;SU)" +
                     $"(A;;{ServiceSddl.StartRights};;;{sid})S:(AU;FA;CCDCLCSWRPWPDTLOCRSDRCWDWO;;;WD)", updated);
        Assert.Null(ServiceSddl.WithStart(updated!, sid)); // the second setup changes nothing
        // no SACL; a protected DACL; the SID in another case
        Assert.Equal($"D:P(A;;CCLCSWLOCRRC;;;IU)(A;;{ServiceSddl.StartRights};;;{sid})", ServiceSddl.WithStart("D:P(A;;CCLCSWLOCRRC;;;IU)", sid));
        Assert.Null(ServiceSddl.WithStart($"D:(A;;RPLC;;;{sid.ToLowerInvariant()})", sid));
        // an entry for the SID without the start right does not count
        Assert.NotNull(ServiceSddl.WithStart($"D:(A;;LC;;;{sid})", sid));
        // the owner and group before the DACL are kept as they are
        Assert.StartsWith("O:SYG:SYD:", ServiceSddl.WithStart("O:SYG:SYD:(A;;LC;;;IU)", sid));
        Assert.Throws<FormatException>(() => ServiceSddl.WithStart("O:SYG:SY", sid));
    }

    /// <summary>One turn of DatabaseServiceWatch's loop: a look, then RavalDB's newest event when the verdict asks for it.</summary>
    private static Verdict Turn(ServiceWatch w, Look look, DateTime now, FakeLog log) =>
        w.Confirm(w.Next(look, stopping: false, now), log.Newest, NotStopping, now);

    private static bool NotStopping() => false;

    /// <summary>RavalDB's events in the Application log, as <see cref="WinEventLog.Newest"/> gives them; notes how far back
    /// each reading went.</summary>
    private sealed class FakeLog
    {
        public List<DateTime> Events { get; } = [];
        public List<DateTime> Asked { get; } = [];

        public DateTime? Newest(DateTime since)
        {
            Asked.Add(since);
            return Events.Where(e => e > since).Select(e => (DateTime?)e).Max();
        }
    }
}

/// <summary>A fact that runs on Windows only (it reads or writes what only Windows has).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only";
    }
}
