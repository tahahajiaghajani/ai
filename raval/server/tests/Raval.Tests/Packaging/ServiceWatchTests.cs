using Raval.App.Install;

namespace Raval.Tests.Packaging;

/// <summary>RavalDB is `pg_ctl runservice`, which reports "stopped" with exit code 0 when PostgreSQL ends, so Windows never
/// applies its restart actions: the Raval service watches it and ends as failed, and Windows' recovery for Raval starts
/// RavalDB again with it.</summary>
public class ServiceWatchTests
{
    [Fact]
    public void Raval_ends_as_failed_only_when_its_database_service_stays_stopped()
    {
        var w = ServiceWatch.Next(0, false, stopping: false);
        Assert.Equal((0, ServiceWatch.Verdict.Watch), w);
        w = ServiceWatch.Next(w.Stopped, true, stopping: false);
        Assert.Equal((1, ServiceWatch.Verdict.Watch), w); // one look: it may be starting again already
        Assert.Equal((2, ServiceWatch.Verdict.EndAsFailed), ServiceWatch.Next(w.Stopped, true, stopping: false));
        // back before the second look
        Assert.Equal((0, ServiceWatch.Verdict.Watch), ServiceWatch.Next(1, false, stopping: false));
        // Raval itself is stopping (Windows shuts down, `raval service stop`): nothing to do
        Assert.Equal(ServiceWatch.Verdict.Watch, ServiceWatch.Next(5, true, stopping: true).Verdict);
        // no database service (an installation without services): the watch ends
        Assert.Equal(ServiceWatch.Verdict.Done, ServiceWatch.Next(0, null, stopping: false).Verdict);
    }
}
