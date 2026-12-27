using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Calendar;

namespace Raval.Tests.Bpm;

public class CalendarTests
{
    // Saturday..Wednesday 07:30–15:30 (the default)
    private static CalendarSnapshot Cal(params DateOnly[] holidays) => CalendarSnapshot.From(new CalendarSettings(), holidays);

    /// <summary>A Tehran wall-clock time in the week starting Wednesday 2026-11-04 (Wednesday … next Tuesday), as UTC.</summary>
    private static DateTime At(DayOfWeek day, int hour, int minute = 0)
    {
        var d = new DateTime(2026, 11, 4);
        while (d.DayOfWeek != day) d = d.AddDays(1);
        return Jalali.FromTehran(d.AddHours(hour).AddMinutes(minute));
    }

    private static DateTime Local(DateTime utc) => Jalali.ToTehran(utc);

    [Fact]
    public void DaysCountWorkingDaysOnly()
    {
        var cal = Cal();
        var wed = At(DayOfWeek.Wednesday, 10);
        var due = Local(cal.Add(wed, IsoDuration.Parse("P1D"), business: true));
        Assert.Equal(DayOfWeek.Saturday, due.DayOfWeek); // Thursday and Friday are off
        Assert.Equal(10, due.Hour);
        // calendar time ignores the work week
        Assert.Equal(DayOfWeek.Thursday, Local(cal.Add(wed, IsoDuration.Parse("P1D"), business: false)).DayOfWeek);
    }

    [Fact]
    public void MonthsAndYearsAreJalali()
    {
        var cal = Cal();
        // Monday 31 Farvardin 1405, 10:00: one Jalali month later is 31 Ordibehesht (a Thursday), not 30 Ordibehesht (20 May)
        var start = Jalali.ToUtc(1405, 1, 31, 10);
        Assert.Equal(Jalali.ToUtc(1405, 2, 31, 10), cal.Add(start, IsoDuration.Parse("P1M"), business: false));
        // in working time the clock then starts at the next working moment: Saturday 2 Khordad 07:30
        Assert.Equal(Jalali.ToUtc(1405, 3, 2, 7, 30), cal.Add(start, IsoDuration.Parse("P1M"), business: true));
        // 30 Azar + P1M = 30 Dey (not 1 Bahman); 31 Shahrivar + P1M = 30 Mehr (the day is clamped to the month)
        Assert.Equal(Jalali.ToUtc(1405, 10, 30, 9), cal.Add(Jalali.ToUtc(1405, 9, 30, 9), IsoDuration.Parse("P1M"), business: false));
        Assert.Equal(Jalali.ToUtc(1405, 7, 30, 9), cal.Add(Jalali.ToUtc(1405, 6, 31, 9), IsoDuration.Parse("P1M"), business: false));
        // a Jalali year
        Assert.Equal(Jalali.ToUtc(1406, 1, 31, 10), cal.Add(start, IsoDuration.Parse("P1Y"), business: false));
    }

    [Fact]
    public void HoursCountWorkingHoursAcrossTheWeekend()
    {
        var cal = Cal();
        var due = Local(cal.Add(At(DayOfWeek.Wednesday, 14), IsoDuration.Parse("PT4H"), business: true));
        // 1.5 h on Wednesday (until 15:30) + 2.5 h from Saturday 07:30
        Assert.Equal(DayOfWeek.Saturday, due.DayOfWeek);
        Assert.Equal(new TimeSpan(10, 0, 0), due.TimeOfDay);
        Assert.Equal(TimeSpan.FromHours(4), cal.Between(At(DayOfWeek.Wednesday, 14), At(DayOfWeek.Saturday, 10)));
    }

    [Fact]
    public void HolidaysAreSkippedAndTheClockStartsAtTheNextWorkingMoment()
    {
        var saturday = DateOnly.FromDateTime(Local(At(DayOfWeek.Saturday, 0)));
        var cal = Cal(saturday);
        var due = Local(cal.Add(At(DayOfWeek.Wednesday, 10), IsoDuration.Parse("P1D"), business: true));
        Assert.Equal(DayOfWeek.Sunday, due.DayOfWeek);
        // Thursday morning (off) + 1h → Sunday 08:30 because Saturday is a holiday
        var fromThursday = Local(cal.Add(At(DayOfWeek.Thursday, 9), IsoDuration.Parse("PT1H"), business: true));
        Assert.Equal(DayOfWeek.Sunday, fromThursday.DayOfWeek);
        Assert.Equal(new TimeSpan(8, 30, 0), fromThursday.TimeOfDay);
        Assert.False(cal.IsWorkingTime(At(DayOfWeek.Friday, 10)));
        Assert.True(cal.IsWorkingTime(At(DayOfWeek.Sunday, 10)));
        // a paused SLA resumes with what was left of it
        Assert.Equal(At(DayOfWeek.Sunday, 9, 30), cal.AddWorking(At(DayOfWeek.Wednesday, 15, 30), TimeSpan.FromHours(2)));
    }

    [Fact]
    public void Iso8601DurationsDatesAndCycles()
    {
        Assert.True(IsoDuration.TryParse("P1DT2H", out var d));
        Assert.Equal(1, d.Days);
        Assert.Equal(2, d.Hours);
        Assert.True(IsoDuration.TryParse("PT30M", out _));
        Assert.True(IsoDuration.TryParse("P۲D", out var fa)); // Persian digits
        Assert.Equal(2, fa.Days);
        Assert.False(IsoDuration.TryParse("P", out _));
        Assert.False(IsoDuration.TryParse("1D", out _));
        Assert.False(IsoDuration.TryParse("PT", out _));
        // more than a million days is no length of time but a slip, whatever its unit; the longest that is one can be compared
        foreach (var beyond in new[] { "P99999999999D", "P20000000D", "P3000000Y", "P2147483647M", "PT99999999999999999999H", "PT" + new string('9', 400) + "S" }) Assert.False(IsoDuration.TryParse(beyond, out _), beyond);
        Assert.True(IsoDuration.TryParse("P1000000D", out var longest));
        Assert.Equal(1_000_000, longest.Approximate.TotalDays);
        Assert.True(TimerSpec.TryParseDate("2026-03-21T08:00:00Z", out var utc));
        Assert.Equal(new DateTime(2026, 3, 21, 8, 0, 0, DateTimeKind.Utc), utc);
        Assert.True(TimerSpec.TryParseDate("1405/01/01 08:00", out var j));
        Assert.Equal((1405, 1, 1), Jalali.Parts(j));
        Assert.True(CycleSpec.TryParse("R3/PT1H", out var c));
        Assert.Equal(3, c!.Repeats);
        Assert.Equal("R2/PT1H", c.Next());
        Assert.Null(new CycleSpec(1, null, IsoDuration.Parse("PT1H")).Next());
        Assert.Null(TimerSpec.Validate("cycle", "R/P1D"));
        Assert.NotNull(TimerSpec.Validate("duration", "tomorrow"));
        Assert.Null(TimerSpec.Validate("date", "${followUp}"));
    }

    [Fact]
    public void JalaliCronFindsTheNextOccurrence()
    {
        // 08:00 on the 1st of every Jalali month
        var cron = JalaliCron.Parse("0 8 1 * *");
        var from = Jalali.ToUtc(1405, 9, 10, 12, 0);
        var next = cron.Next(from)!.Value;
        Assert.Equal((1405, 10, 1), Jalali.Parts(next));
        Assert.Equal(8, Jalali.ToTehran(next).Hour);
        // every Saturday (weekday 0) at 07:45
        var sat = JalaliCron.Parse("45 7 * * 0").Next(from)!.Value;
        Assert.Equal(DayOfWeek.Saturday, Jalali.ToTehran(sat).DayOfWeek);
        Assert.False(JalaliCron.TryParse("0 25 * * *", out _, out var err));
        Assert.NotNull(err);
    }
}
