using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Demo;
using Raval.Tests.Infrastructure;
using static Raval.Modules.Demo.DemoBpmn;

namespace Raval.Tests.Demo;

/// <summary>
/// The check of the sample cases' times (docs/spec/DEMO.md §4.7, <see cref="DemoTimes"/>) does not depend on the hour the
/// package is built at: a step that waits is held to the latest build that would give the stretch it came in the same time
/// (<see cref="DemoTimeStretch"/>), so a layout that is fine at the hour of this build but would show the step at its goal or
/// deadline at another is refused now — naming the case, the step and the hours of the build it would be at hand for — and
/// the same layout with a deadline long enough for every hour is taken. One small process per layout on a fresh server, laid
/// out as the demo lays its waiting cases, with the engine's clock pinned to a working Sunday of next year's Mehr (no
/// official holiday within weeks of it).
/// </summary>
public sealed class DemoTimesCheckTests(DemoTimesCheckTests.Server server) : IClassFixture<DemoTimesCheckTests.Server>
{
    /// <summary>The server, its administrator and a process per layout: a start, one step for whoever started the case
    /// (two or three working days) and an end.</summary>
    public sealed class Server : IAsyncLifetime
    {
        public TestApp App { get; } = new();

        public async Task InitializeAsync()
        {
            await App.InitializeAsync();
            await App.CreateUser(DemoSeeder.AdminUsername, admin: true, displayName: "مدیر سامانه");
            var ctx = new DemoContext(App.Services, new DemoSeedOptions());
            await ctx.Refresh(CancellationToken.None);
            await ctx.CreateWorkspace("times", "آزمون زمان‌ها");
            foreach (var (key, due) in new[] { ("day", "P2D"), ("longer", "P3D"), ("ago", "P2D"), ("history", "P2D") })
                await ctx.CreateProcess("times", key, "فرایند " + key,
                    Model([Start("start", "شروع"), Task("wait", Step, ctx.Assign.Initiator(), due: due), End("end", "پایان")], Chain("start", "wait", "end")));
        }

        public Task DisposeAsync() => App.DisposeAsync();
    }

    private const string Step = "کار منتظر";

    /// <summary><paramref name="hour"/>:<paramref name="minute"/> Tehran (as UTC) <paramref name="days"/> days after a working
    /// Sunday of next year's Mehr.</summary>
    private static DateTime Sunday(int days, int hour, int minute = 0)
    {
        var day = Jalali.ToGregorian(Jalali.Parts(DateTime.UtcNow).Year + 1, 7, 1);
        while (day.DayOfWeek != DayOfWeek.Sunday) day = day.AddDays(1);
        return Jalali.FromTehran(day.AddDays(days) + new TimeSpan(hour, minute, 0));
    }

    private static string Clock(DateTime utc) => TehranClock.Format(utc, "ddd yyyy-MM-dd HH:mm");

    /// <summary>Lays one case of <paramref name="process"/> out with <paramref name="lay"/> in a build at <paramref name="built"/>
    /// (the engine's clock pinned there) and gives the sample cases their times: what the check refused (null when it took
    /// them) and the step's goal then. The step is withdrawn afterwards, so the next layout is checked alone.</summary>
    private async Task<(string? Refused, DateTime Goal)> Lay(DateTime built, string process, Func<DemoContext, Task> lay)
    {
        server.App.Services.GetRequiredService<ProcessClock>().Frozen = built;
        var ctx = new DemoContext(server.App.Services, new DemoSeedOptions());
        await ctx.Refresh(CancellationToken.None);
        await ctx.StartClock(CancellationToken.None);
        await lay(ctx);
        var c = await ctx.StartCase(DemoSeeder.AdminUsername, process, new JsonObject());
        await ctx.ExpectWaiting(c.Id, Step, DemoSeeder.AdminUsername);
        await ctx.Present(CancellationToken.None);
        string? refused = null;
        try { await DemoTimes.Apply(ctx, CancellationToken.None); }
        catch (InvalidOperationException e) { refused = e.Message; }
        var db = server.App.Database.Db;
        var goal = await db.Scalar<DateTime>("select warn_at from bpm.tasks where instance_id = @id", new { id = c.Id });
        await db.Exec("update bpm.tasks set status = 'cancelled' where instance_id = @id", new { id = c.Id });
        return (refused, goal);
    }

    /// <summary>The check refused the step for a build at another hour (not this one), naming the case (by the number of the
    /// year it began in) and what is at hand when.</summary>
    private static void RefusedAtAnotherHour(string? refused, DateTime built, string when)
    {
        Assert.NotNull(refused);
        Assert.DoesNotContain("open with its goal or deadline at hand:", refused);
        Assert.Matches($@"open with its goal or deadline at hand at some hour of the build: {Jalali.Parts(built).Year}-\d+ «{Step}» \({Regex.Escape(when)}\)", refused);
    }

    [DbFact]
    public async Task AStepThatAnotherHourOfTheBuildWouldShowAtHandIsRefusedAtEveryHour()
    {
        // built on Sunday at 9: the step came in on Saturday, the last working day whose hours had ended, at 8:30, and two working
        // days put its goal (80 %) at 13:18 on Sunday — four hours after this build, but within the hour of one from 12:18 until
        // the end of Sunday's hours, which takes the same Saturday
        var built = Sunday(0, 9);
        var (refused, _) = await Lay(built, "day", ctx => ctx.OnLastWorkingDay("08:30"));
        RefusedAtAnotherHour(refused, built,
            $"its goal {Clock(Sunday(0, 13, 18))} is at hand for a build from {Clock(Sunday(0, 12, 18))} until {Clock(Sunday(0, 15, 30))}, Tehran");

        // three working days put it at 11:42 on Monday, past the end of Sunday's hours: taken
        var (held, goal) = await Lay(built, "longer", ctx => ctx.OnLastWorkingDay("08:30"));
        Assert.Null(held);
        Assert.Equal(Clock(Sunday(1, 11, 42)), Clock(goal));
    }

    [DbFact]
    public async Task AStepThatCameInWorkingHoursBeforeTheBuildIsHeldToItsWorkingTimeAfterIt()
    {
        // built on Sunday night: the step came in a working day and four and a half hours before the end of Sunday's hours, at
        // 11:00 on Saturday, so its goal, 12.8 working hours on, falls at 7:48 on Monday — hours after this build, but 18 minutes
        // after one at the start of a working day, which lays the step out as far back
        var built = Sunday(0, 23);
        var (refused, _) = await Lay(built, "ago", ctx => ctx.Ago("P1DT4H30M"));
        RefusedAtAnotherHour(refused, built,
            "its goal 0:18 of working time after the build's working moment is at hand for a build at 07:30 of a working day, Tehran");
    }

    [DbFact]
    public async Task AStepOfTheHistoryIsHeldToTheLastBuildWithTheSameHistory()
    {
        // built on Sunday at 9, the history's last working day is the Wednesday before: a step that came in then at 14:00, with
        // two working days, has its goal at 10:48 on Sunday — after this build, but every build until Thursday, when the next
        // weekend begins, lays the history out the same
        var built = Sunday(0, 9);
        var (refused, _) = await Lay(built, "history", ctx => ctx.At(-1, "14:00"));
        RefusedAtAnotherHour(refused, built,
            $"its goal {Clock(Sunday(0, 10, 48))} is at hand for a build from {Clock(Sunday(0, 9, 48))} until {Clock(Sunday(4, 0))}, Tehran");
    }
}
