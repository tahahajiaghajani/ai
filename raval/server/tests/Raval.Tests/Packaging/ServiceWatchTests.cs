using Raval.App.Install;

namespace Raval.Tests.Packaging;

/// <summary>RavalDB is `pg_ctl runservice`, which reports "stopped" with exit code 0 when PostgreSQL ends, so Windows never
/// applies its restart actions: the Raval service supervises it and starts it again (setup grants Raval's service
/// account that right), retrying with a growing pause; only without that right does Raval end as failed so that
/// Windows' recovery for Raval starts RavalDB with it.</summary>
public class ServiceWatchTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 20, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Raval_starts_its_database_service_again_and_pauses_longer_after_each_failed_try()
    {
        var w = new ServiceWatch();
        Assert.Equal(ServiceWatch.Verdict.Watch, w.Next(false, stopping: false, T0));
        Assert.Equal(ServiceWatch.Verdict.Start, w.Next(true, stopping: false, T0)); // PostgreSQL ended: start at once

        // PostgreSQL's last processes still hold the port: the try fails, the next one waits 10 s, then 20, 40 ...
        w.Started(ServiceWatch.StartOutcome.Failed, T0);
        Assert.Equal(1, w.FailedStarts);
        Assert.Equal(ServiceWatch.Verdict.Watch, w.Next(true, stopping: false, T0.AddSeconds(9)));
        Assert.Equal(ServiceWatch.Verdict.Start, w.Next(true, stopping: false, T0.AddSeconds(10)));
        w.Started(ServiceWatch.StartOutcome.Failed, T0.AddSeconds(10));
        Assert.Equal(T0.AddSeconds(30), w.NotBefore);
        for (var i = 0; i < 10; i++) w.Started(ServiceWatch.StartOutcome.Failed, T0);
        Assert.Equal(T0 + ServiceWatch.MaxPause, w.NotBefore); // never more than two minutes between tries

        // it runs again: the count starts over
        w.Started(ServiceWatch.StartOutcome.Running, T0);
        Assert.Equal(0, w.FailedStarts);
        Assert.Equal(ServiceWatch.Verdict.Watch, w.Next(false, stopping: false, T0));
        Assert.Equal(ServiceWatch.Verdict.Start, w.Next(true, stopping: false, T0.AddSeconds(1)));
    }

    [Fact]
    public void Raval_ends_as_failed_only_when_it_may_not_start_its_database_service()
    {
        var w = new ServiceWatch();
        Assert.Equal(ServiceWatch.Verdict.Start, w.Next(true, stopping: false, T0));
        w.Started(ServiceWatch.StartOutcome.Denied, T0); // an installation whose setup did not grant the right
        Assert.Equal(ServiceWatch.Verdict.EndAsFailed, w.Next(true, stopping: false, T0.AddSeconds(10)));
    }

    [Fact]
    public void Nothing_is_done_while_Raval_stops_or_when_there_is_no_database_service()
    {
        var w = new ServiceWatch();
        Assert.Equal(ServiceWatch.Verdict.Watch, w.Next(true, stopping: true, T0)); // Windows shuts down, `raval service stop`
        Assert.Equal(ServiceWatch.Verdict.Done, w.Next(null, stopping: false, T0)); // an installation without services
    }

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
}
