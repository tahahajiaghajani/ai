using Raval.App.Install;

namespace Raval.Tests.Packaging;

/// <summary>
/// A stop of the services for maintenance, an upgrade, a setup or an uninstallation first holds them: their start type
/// becomes disabled (the one before is recorded), so that a restart Windows' recovery queued after RavalDB stopped with
/// an error (a crash, a failed start) fails instead of starting raval.exe and PostgreSQL in the middle of it. Setup gives
/// them its start types again, `raval service start` and a failed setup give the recorded ones back.
/// </summary>
public class ServiceHoldTests
{
    [Fact]
    public void A_hold_records_the_start_type_a_service_had_and_never_disabled()
    {
        Assert.True(ServiceStartPlan.Disable("auto"));
        Assert.True(ServiceStartPlan.Disable("delayed-auto"));
        Assert.True(ServiceStartPlan.Disable("manual"));
        Assert.False(ServiceStartPlan.Disable("disabled")); // held already, or disabled by an administrator
        Assert.False(ServiceStartPlan.Disable(null)); // no such service

        Assert.Equal("delayed-auto", ServiceStartPlan.Record("delayed-auto", null));
        Assert.Equal("manual", ServiceStartPlan.Record("manual", "auto")); // the start type now wins over an old record
        // a second `raval service stop` (or setup after the installer's stop) keeps the first record
        Assert.Equal("auto", ServiceStartPlan.Record("disabled", "auto"));
        Assert.Null(ServiceStartPlan.Record("disabled", null));
    }

    [Fact]
    public void A_release_gives_a_still_disabled_service_its_recorded_start_type()
    {
        Assert.Equal("auto", ServiceStartPlan.OnRelease("disabled", "auto", "auto", enable: false));
        Assert.Equal("delayed-auto", ServiceStartPlan.OnRelease("disabled", "delayed-auto", "delayed-auto", enable: true));
        Assert.Equal("manual", ServiceStartPlan.OnRelease("disabled", "manual", "auto", enable: true)); // an administrator's choice is kept
        // someone gave it a start type meanwhile (setup, services.msc): that one stays, only the record goes
        Assert.Null(ServiceStartPlan.OnRelease("auto", "manual", "auto", enable: true));
        Assert.Null(ServiceStartPlan.OnRelease(null, "auto", "auto", enable: true));
    }

    [Fact]
    public void Only_raval_service_start_enables_a_service_that_was_disabled_without_a_hold()
    {
        // `raval service start` must be able to start it: setup's start type
        Assert.Equal("auto", ServiceStartPlan.OnRelease("disabled", null, ServiceStartPlan.SetupMode(delayed: false), enable: true));
        Assert.Equal("delayed-auto", ServiceStartPlan.OnRelease("disabled", null, ServiceStartPlan.SetupMode(delayed: true), enable: true));
        // a failed setup only undoes its own hold
        Assert.Null(ServiceStartPlan.OnRelease("disabled", null, "auto", enable: false));
        // a record that is no start type to give back (edited by hand) counts as none
        Assert.Null(ServiceStartPlan.OnRelease("disabled", "disabled", "auto", enable: false));
        Assert.Equal("auto", ServiceStartPlan.OnRelease("disabled", "boot", "auto", enable: true));
    }

    [Fact]
    public void Start_types_are_written_the_way_sc_exe_takes_them()
    {
        Assert.Equal("auto", ServiceStartPlan.SetupMode(delayed: false)); // RavalDB
        Assert.Equal("delayed-auto", ServiceStartPlan.SetupMode(delayed: true)); // Raval, which depends on it
        Assert.Equal("demand", ServiceStartPlan.ScWord("manual"));
        Assert.Equal("delayed-auto", ServiceStartPlan.ScWord("delayed-auto"));
        Assert.Equal("disabled", ServiceStartPlan.ScWord(ServiceStartPlan.Disabled));
    }
}
