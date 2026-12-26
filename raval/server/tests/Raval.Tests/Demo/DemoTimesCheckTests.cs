using System.Globalization;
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
/// The check of the sample cases' times (docs/spec/DEMO.md §4.7, <see cref="DemoTimes"/>) does not depend on the hour or the day
/// the package is built at: a step that waits is held to the build that would lay it out nearest its goal or deadline
/// (<see cref="DemoTimeStretch"/>) — the latest that takes the same day, the one after the longest break between working days
/// for a deadline in calendar time, one at the start of a working day for what came in hours before (in calendar time, after
/// the longest nights its working time back reaches over) — with the time the seeding itself takes (<see cref="DemoTimes.Seeding"/>), so a layout that is fine at the hour of this build but would show
/// the step at its goal or deadline at another is refused now, naming the case, the step and the builds it would be at hand
/// for, and the same layout with a deadline long enough for every build is taken; a step that still waits since a day of the
/// sample history is refused however far off its deadline. One small process per layout on a fresh server, laid out as the demo
/// lays its waiting cases, with the engine's clock pinned to a working Sunday of next year's Mehr (no official holiday within
/// weeks of it) or a day of that week.
/// </summary>
public sealed class DemoTimesCheckTests(DemoTimesCheckTests.Server server) : IClassFixture<DemoTimesCheckTests.Server>
{
    /// <summary>The server, its administrator and a process per layout: a start, one step for whoever started the case — its
    /// deadline in working time, or in calendar time (24/7) as the loan's return — and an end.</summary>
    public sealed class Server : IAsyncLifetime
    {
        public TestApp App { get; } = new();

        private static readonly (string Key, string Due, bool Business)[] Processes =
        [
            ("day", "P2D", true), ("longer", "P3D", true), ("ago", "P2D", true), ("history", "P2D", true), ("historylong", "P20D", true),
            ("seedingday", "P2D", true), ("seedingnight", "P2D", true), ("slowday", "P2D", true), ("slownight", "P2D", true),
            ("loanweek", "P7D", false), ("loan", "P14D", false), ("agoday", "P1D", false), ("agoweeks", "P14D", false),
            ("laterdays", "P13D", false), ("laterweeks", "P14D", false), ("nowhour", "PT1H", false), ("nowhours", "PT2H", false),
        ];

        public async Task InitializeAsync()
        {
            await App.InitializeAsync();
            await App.CreateUser(DemoSeeder.AdminUsername, admin: true, displayName: "مدیر سامانه");
            var ctx = new DemoContext(App.Services, new DemoSeedOptions());
            await ctx.Refresh(CancellationToken.None);
            await ctx.CreateWorkspace("times", "آزمون زمان‌ها");
            foreach (var (key, due, business) in Processes)
            {
                var wait = Task("wait", Step, ctx.Assign.Initiator(), due: due);
                wait.Config!["due"] = new JsonObject { ["duration"] = due, ["businessTime"] = business };
                await ctx.CreateProcess("times", key, "فرایند " + key, Model([Start("start", "شروع"), wait, End("end", "پایان")], Chain("start", "wait", "end")));
            }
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

    /// <summary>
    /// Lays one case of <paramref name="process"/> out with <paramref name="lay"/> in a build begun at <paramref name="built"/>
    /// (the engine's clock pinned there) and gives the sample cases their times when <paramref name="seeding"/> has passed on
    /// that clock — the seeding's own time —: what the check refused (null when it took them) and the step's goal then. The step
    /// is withdrawn afterwards, so the next layout is checked alone.
    /// </summary>
    private async Task<(string? Refused, DateTime Goal)> Lay(DateTime built, string process, Func<DemoContext, Task> lay, TimeSpan seeding = default)
    {
        var clock = server.App.Services.GetRequiredService<ProcessClock>();
        clock.Frozen = built;
        var ctx = new DemoContext(server.App.Services, new DemoSeedOptions());
        await ctx.Refresh(CancellationToken.None);
        await ctx.StartClock(CancellationToken.None);
        await lay(ctx);
        var c = await ctx.StartCase(DemoSeeder.AdminUsername, process, new JsonObject());
        await ctx.ExpectWaiting(c.Id, Step, DemoSeeder.AdminUsername);
        await ctx.Present(CancellationToken.None);
        clock.Frozen = built + seeding;
        string? refused = null;
        try { await DemoTimes.Apply(ctx, CancellationToken.None); }
        catch (InvalidOperationException e) { refused = e.Message; }
        var db = server.App.Database.Db;
        var goal = await db.Scalar<DateTime>("select warn_at from bpm.tasks where instance_id = @id", new { id = c.Id });
        await db.Exec("update bpm.tasks set status = 'cancelled' where instance_id = @id", new { id = c.Id });
        return (refused, goal);
    }

    /// <summary>The check of every build refused the step — some build would show it at hand, within the hour of its end, which
    /// comes <paramref name="seeding"/> (the seeding's allowance, or its own time when longer) after its start —, naming the case
    /// (by the number of the year it began in) and what is at hand for which builds.</summary>
    private static void RefusedForSomeBuild(string? refused, DateTime built, string when, string seeding = "0:15")
    {
        Assert.NotNull(refused);
        Assert.Matches($@"open with its goal or deadline at hand for some build \(within 1:00 of its end, at most {Regex.Escape(seeding)} after it begins\): "
            + $@"{Jalali.Parts(built).Year}-\d+ «{Step}» \({Regex.Escape(when)}\)", refused);
    }

    /// <summary><see cref="RefusedForSomeBuild"/>, while the check of this build's own moment took the step: only another
    /// build would show it at hand.</summary>
    private static void RefusedForAnotherBuild(string? refused, DateTime built, string when)
    {
        RefusedForSomeBuild(refused, built, when);
        Assert.DoesNotContain("open with its goal or deadline at hand:", refused);
    }

    [DbFact]
    public async Task AStepThatAnotherHourOfTheBuildWouldShowAtHandIsRefusedAtEveryHour()
    {
        // built on Sunday at 9: the step came in on Saturday, the last working day whose hours had ended, at 8:30, and two working
        // days put its goal (80 %) at 13:18 on Sunday — four hours after this build, but within the hour of the end of one begun
        // from 12:03 (the hour and the seeding's quarter before it) until the end of Sunday's hours, which takes the same Saturday
        var built = Sunday(0, 9);
        var (refused, _) = await Lay(built, "day", ctx => ctx.OnLastWorkingDay("08:30"));
        RefusedForAnotherBuild(refused, built,
            $"its goal {Clock(Sunday(0, 13, 18))} is at hand for a build begun from {Clock(Sunday(0, 12, 3))} until {Clock(Sunday(0, 15, 30))}, Tehran");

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
        // after the start of one at the start of a working day, which lays the step out as far back
        var built = Sunday(0, 23);
        var (refused, _) = await Lay(built, "ago", ctx => ctx.Ago("P1DT4H30M"));
        RefusedForAnotherBuild(refused, built,
            "its goal 0:18 of working time after the build's working moment is at hand for a build begun at 07:30 of a working day, Tehran");
    }

    /// <summary>
    /// The builds of a layout differ in the hour they begin at, and each takes its time to seed, from its start — the moment
    /// the layout counts from — to the check of its own end: a goal that lies an hour and a few minutes after the start of the
    /// nearest build is within the hour of that build's end once the seeding takes those minutes. The check of every build
    /// allows for that time (a quarter of an hour, or the seeding's own time when longer), so it refuses such a layout at
    /// every hour; it once took it at night and left the build at 10:00 to the check of its own moment alone.
    /// </summary>
    [DbFact]
    public async Task AGoalTheSeedingsOwnTimeBringsWithinTheHourIsRefusedAtEveryHour()
    {
        // the step came in 11 h 43 min of working time before the build's working moment and its goal is 12 h 48 min after it:
        // 1 h 05 min after the build's working moment. Seeded in ten minutes at 10:00, the build ends at 10:10 and the goal is
        // at 11:05; seeded at 23:00, the goal is at 8:35 the next morning — and the next morning's 7:30 build sees it as close
        foreach (var (built, process) in new[] { (Sunday(0, 10), "seedingday"), (Sunday(0, 23), "seedingnight") })
        {
            var (refused, _) = await Lay(built, process, ctx => ctx.Ago("P1DT3H43M"), seeding: TimeSpan.FromMinutes(10));
            RefusedForSomeBuild(refused, built,
                "its goal 1:05 of working time after the build's working moment is at hand for a build begun at 07:30 of a working day, Tehran");
        }

        // a seeding slower than the allowance is allowed its own time: 1 h 18 min is a quarter of an hour past the hour, but not
        // the 20 minutes this seeding takes
        foreach (var (built, process) in new[] { (Sunday(0, 10), "slowday"), (Sunday(0, 23), "slownight") })
        {
            var (refused, _) = await Lay(built, process, ctx => ctx.Ago("P1DT3H30M"), seeding: TimeSpan.FromMinutes(20));
            RefusedForSomeBuild(refused, built,
                "its goal 1:18 of working time after the build's working moment is at hand for a build begun at 07:30 of a working day, Tehran", seeding: "0:20");
        }
    }

    [DbFact]
    public async Task AStepOfTheHistoryThatStillWaitsIsRefusedWhateverItsDeadline()
    {
        // built on Sunday at 9, the history's last working day is the Wednesday before: every build until the history moves on —
        // a week later, or weeks while an official holiday keeps it where it is — lays a step that came in then out the same, so
        // two working days (its goal at 10:48 on Sunday) are at hand for this week's builds, and twenty for those of a history
        // that Nowruz keeps in place; the check does not follow the history from build to build, and refuses both
        var built = Sunday(0, 9);
        foreach (var process in new[] { "history", "historylong" })
        {
            var (refused, _) = await Lay(built, process, ctx => ctx.At(-1, "14:00"));
            Assert.NotNull(refused);
            Assert.Matches($@"waiting since a day of the sample history \(DemoContext\.At\), which builds keep a week or weeks as the holidays fall: "
                + $@"{Jalali.Parts(built).Year}-\d+ «{Step}»; a step that waits comes in on DemoContext\.OnLastWorkingDay or Ago", refused);
            Assert.DoesNotContain("at hand", refused);
        }
    }

    /// <summary>The working day before the longest break between working days of the demo's calendar — ten days at Nowruz in a
    /// year whose last day, 29 Esfand, is a Saturday: Wednesday 26 Esfand to Saturday 7 Farvardin —, the first from the year
    /// before <paramref name="built"/>'s.</summary>
    private static DateTime BeforeTheLongestBreak(DateTime built)
    {
        for (var year = Jalali.Parts(built).Year - 1; ; year++)
            if (!Jalali.IsLeap(year) && Jalali.ToGregorian(year, 12, 29).DayOfWeek == DayOfWeek.Saturday) return Jalali.ToGregorian(year, 12, 26);
    }

    /// <summary>
    /// A deadline in calendar time (24/7) lies as far after its step whatever day the step took: a document lent for seven days
    /// from 13:10 of the last working day has its goal (80 %) five days and 14 h 24 min later. Built on a Sunday of Mehr, that
    /// is Thursday night, days after every build that takes the same Saturday; built after the ten days of Nowruz, the step
    /// came in on the Wednesday before them and its goal was past before the first working day after them. The check holds it
    /// to that build, so it refuses the week's loan in Mehr; the demo's two weeks hold even then.
    /// </summary>
    [DbFact]
    public async Task ACalendarTimeDeadlineOfTheLastWorkingDayIsHeldToTheLongestBreak()
    {
        var built = Sunday(0, 10);
        var before = BeforeTheLongestBreak(built);
        var (refused, _) = await Lay(built, "loanweek", ctx => ctx.OnLastWorkingDay("13:10"));
        var goal = Jalali.FromTehran(before + new TimeSpan(13, 10, 0)) + TimeSpan.FromDays(5.6);
        RefusedForAnotherBuild(refused, built,
            $"in calendar time, laid out by a build that takes {before.ToString("ddd yyyy-MM-dd", CultureInfo.InvariantCulture)}, the working day before the longest break "
            + $"between working days, its goal {Clock(goal)} is at hand for a build begun from {Clock(goal - TimeSpan.FromMinutes(75))} "
            + $"until {Clock(Jalali.FromTehran(before.AddDays(10) + new TimeSpan(15, 30, 0)))}, Tehran");

        // two weeks: the goal eleven days and 4 h 48 min after the step, a day past the end of the first working day after Nowruz
        var (held, heldGoal) = await Lay(built, "loan", ctx => ctx.OnLastWorkingDay("13:10"));
        Assert.Null(held);
        Assert.Equal(Clock(Sunday(-1, 13, 10) + TimeSpan.FromDays(11.2)), Clock(heldGoal));
    }

    /// <summary>
    /// A deadline in calendar time of a step that came in some working time before the build's working moment lies as far
    /// from it whatever the hour, but the build lays the step out further back across a night, a weekend or Nowruz: a day's
    /// deadline of a step that came in two working hours before a build at 10:00 lies hours ahead of it, and before a build
    /// at the start of the first working day after Nowruz. Refused; two weeks hold.
    /// </summary>
    [DbFact]
    public async Task ACalendarTimeDeadlineOfAgoIsHeldToTheLongestNightsItReachesOver()
    {
        var built = Sunday(0, 10);
        var after = BeforeTheLongestBreak(built).AddDays(10);
        var (refused, _) = await Lay(built, "agoday", ctx => ctx.Ago("PT2H"));
        RefusedForAnotherBuild(refused, built,
            $"its goal 19:12 after it came in, in calendar time, is at hand for a build begun at {Clock(Jalali.FromTehran(after + new TimeSpan(7, 30, 0)))}, Tehran, "
            + "which lays it out 9 d 18:00 before");

        var (held, goal) = await Lay(built, "agoweeks", ctx => ctx.Ago("PT2H"));
        Assert.Null(held);
        Assert.Equal(Clock(Sunday(0, 8) + TimeSpan.FromDays(11.2)), Clock(goal));
    }

    /// <summary>
    /// Later counts working time forward, so its time may end a working day's hours where Ago's, counting back, begins the
    /// next day's, a night later. A step a whole working day before the build's working moment — Ago a day and two hours,
    /// then Later two hours on: Saturday at 10:00 for a build on Sunday at 10:00 — lies, for a build at the start of the first
    /// working day after Nowruz, at the end of the Tuesday before it: across that night and Nowruz's, 10 d 16 h before, one
    /// night more than the day of working time reaches over. Thirteen days (the goal 10 d 9 h 36 min on) had passed then;
    /// two weeks hold.
    /// </summary>
    [DbFact]
    public async Task ACalendarTimeDeadlineAfterLaterIsHeldToTheNightItsEndOfHoursAdds()
    {
        static async Task DayBack(DemoContext ctx)
        {
            await ctx.Ago("P1DT2H");
            await ctx.Later("PT2H");
        }

        var built = Sunday(0, 10);
        var after = BeforeTheLongestBreak(built).AddDays(10);
        var (refused, _) = await Lay(built, "laterdays", DayBack);
        RefusedForAnotherBuild(refused, built,
            $"its goal 10 d 09:36 after it came in, in calendar time, is at hand for a build begun at {Clock(Jalali.FromTehran(after + new TimeSpan(7, 30, 0)))}, "
            + "Tehran, which lays it out 10 d 16:00 before");

        var (held, goal) = await Lay(built, "laterweeks", DayBack);
        Assert.Null(held);
        Assert.Equal(Clock(Sunday(-1, 10) + TimeSpan.FromDays(11.2)), Clock(goal));
    }

    /// <summary>
    /// A step written on the seeding's own clock came in during its build, whatever its hour: a deadline in calendar time lies
    /// as far after it at every hour, so two hours (the goal at 1 h 36 min) hold for a build at 15:00, half an hour before the
    /// end of the working day, and one hour (the goal at 48 minutes) holds for none.
    /// </summary>
    [DbFact]
    public async Task AStepOfTheSeedingsOwnClockIsHeldToTheTimeAfterItCameIn()
    {
        static async Task OnItsOwnClock(DemoContext ctx)
        {
            await ctx.Ago("PT1H");
            await ctx.Present(CancellationToken.None);
        }

        var late = Sunday(3, 15);
        var (held, goal) = await Lay(late, "nowhours", OnItsOwnClock);
        Assert.Null(held);
        Assert.Equal(Clock(late + TimeSpan.FromMinutes(96)), Clock(goal));

        var built = Sunday(0, 10);
        var (refused, _) = await Lay(built, "nowhour", OnItsOwnClock);
        RefusedForSomeBuild(refused, built, "its goal 0:48 after it came in, in calendar time, is at hand for the build it came in");
    }
}
