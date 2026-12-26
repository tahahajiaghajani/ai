using System.Globalization;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Analytics;

/// <summary>
/// How long a task has taken by the working clock: its working time, and the time since the clock last ran — the clock
/// stands still outside office hours, on the weekend and on holidays, so a step done entirely then took no working time,
/// and the time it stood still tells when in that stretch it was done (zero in office hours; since the task was created
/// when the clock has not run since). Spans order by working time, then by the time standing still, as the instants they
/// reach do (<see cref="BusinessCalendar.At"/>); in office hours a span is its working time.
/// </summary>
public readonly record struct WorkSpan(TimeSpan Working, TimeSpan Still) : IComparable<WorkSpan>
{
    public double Hours => Working.TotalHours;
    public double StillHours => Still.TotalHours;

    /// <summary><paramref name="hours"/> working hours, then <paramref name="stillHours"/> hours of the clock standing still.</summary>
    public static WorkSpan FromHours(double hours, double stillHours = 0) => new(TimeSpan.FromHours(hours), TimeSpan.FromHours(stillHours));

    public int CompareTo(WorkSpan other)
    {
        var c = Working.CompareTo(other.Working);
        return c != 0 ? c : Still.CompareTo(other.Still);
    }
}

/// <summary>
/// Working time in Tehran: work days (0 = Saturday … 6 = Friday), daily hours and holidays (core.holidays). Durations of
/// tasks are compared in working minutes so a task opened on Wednesday afternoon is not "late" on Saturday morning.
/// </summary>
public sealed class BusinessCalendar
{
    public HashSet<int> WorkDays { get; }
    public TimeSpan Start { get; }
    public TimeSpan End { get; }
    public HashSet<DateOnly> Holidays { get; }
    public double MinutesPerDay => (End - Start).TotalMinutes;

    public BusinessCalendar(IEnumerable<int> workDays, TimeSpan start, TimeSpan end, IEnumerable<DateOnly>? holidays = null)
    {
        WorkDays = [.. workDays.Where(d => d is >= 0 and <= 6)];
        if (WorkDays.Count == 0) WorkDays = [0, 1, 2, 3, 4];
        if (end <= start) (start, end) = (new TimeSpan(7, 30, 0), new TimeSpan(15, 30, 0));
        Start = start;
        End = end;
        Holidays = [.. holidays ?? []];
    }

    public static BusinessCalendar Default { get; } = new([0, 1, 2, 3, 4], new TimeSpan(7, 30, 0), new TimeSpan(15, 30, 0));

    /// <param name="now">the instant the calendar serves (the engine's clock): holidays three years before it to two after</param>
    public static async Task<BusinessCalendar> Load(SettingsService settings, Db db, DateTime now, CancellationToken ct)
    {
        var s = await settings.Get<CalendarSettings>(ct);
        static TimeSpan Parse(string? v, TimeSpan fallback) =>
            TimeOnly.TryParse(PersianText.ToLatinDigits(v ?? ""), CultureInfo.InvariantCulture, out var t) ? t.ToTimeSpan() : fallback;
        var holidays = await db.Query<DateTime>(
            "select day::timestamp from core.holidays where day > @now - interval '3 years' and day < @now + interval '2 years'", new { now }, ct);
        return new BusinessCalendar(s.WorkDays, Parse(s.WorkStart, new TimeSpan(7, 30, 0)), Parse(s.WorkEnd, new TimeSpan(15, 30, 0)),
            holidays.Select(DateOnly.FromDateTime));
    }

    /// <summary>A working weekday that is no holiday.</summary>
    public bool IsWorkDay(DateTime localDate) => IsWorkWeekday(localDate) && !IsHoliday(localDate);

    /// <summary>One of the working weekdays, a holiday or not.</summary>
    public bool IsWorkWeekday(DateTime localDate) => WorkDays.Contains(((int)localDate.DayOfWeek + 1) % 7);

    public bool IsHoliday(DateTime localDate) => Holidays.Contains(DateOnly.FromDateTime(localDate));

    /// <summary>Working minutes between two instants (0 when <paramref name="toUtc"/> is not after <paramref name="fromUtc"/>).</summary>
    public double WorkingMinutes(DateTime fromUtc, DateTime toUtc) => WorkingTime(fromUtc, toUtc).TotalMinutes;

    /// <summary>Working time between two instants, to the tick (zero when <paramref name="toUtc"/> is not after
    /// <paramref name="fromUtc"/>): equal working times are equal, however the days split them.</summary>
    public TimeSpan WorkingTime(DateTime fromUtc, DateTime toUtc)
    {
        if (toUtc <= fromUtc) return TimeSpan.Zero;
        var a = Jalali.ToTehran(fromUtc);
        var b = Jalali.ToTehran(toUtc);
        var total = TimeSpan.Zero;
        var day = a.Date;
        for (var guard = 0; day <= b.Date && guard < 4000; day = day.AddDays(1), guard++)
        {
            if (!IsWorkDay(day)) continue;
            var ws = day + Start;
            var we = day + End;
            var s = a > ws ? a : ws;
            var e = b < we ? b : we;
            if (e > s) total += e - s;
        }
        return total;
    }

    /// <summary>
    /// The instant since which the working clock has stood still at <paramref name="toUtc"/>, for a task created at
    /// <paramref name="fromUtc"/>: the last instant before it that was working time — the end of the last office hours, or
    /// <paramref name="toUtc"/> itself in office hours — or <paramref name="fromUtc"/> when there was none since then. At the
    /// very start of office hours the clock has not run yet: it stands still since the end of the office hours before.
    /// </summary>
    public DateTime StillSince(DateTime fromUtc, DateTime toUtc)
    {
        if (toUtc <= fromUtc) return toUtc;
        var a = Jalali.ToTehran(fromUtc);
        var b = Jalali.ToTehran(toUtc);
        for (var (day, guard) = (b.Date, 0); day >= a.Date && guard < 4000; day = day.AddDays(-1), guard++)
        {
            if (!IsWorkDay(day)) continue;
            var ws = day + Start;
            var we = day + End;
            if (b <= ws) continue; // that day's office hours had not begun
            if (b < we) return toUtc; // in office hours: the clock runs
            return we <= a ? fromUtc : Jalali.FromTehran(we);
        }
        return fromUtc;
    }

    /// <summary>How long the time from <paramref name="fromUtc"/> to <paramref name="toUtc"/> is by the working clock (<see cref="WorkSpan"/>).</summary>
    public WorkSpan Span(DateTime fromUtc, DateTime toUtc) => toUtc <= fromUtc
        ? default
        : new(WorkingTime(fromUtc, toUtc), toUtc - StillSince(fromUtc, toUtc));

    /// <summary>
    /// The budget of a task created at <paramref name="fromUtc"/> and due at <paramref name="dueUtc"/>: the longest span it
    /// can take and still be done by then. That is the span of the due time, unless the clock runs at it (office hours, or
    /// their very first minute): then a span of that working time is done by the due time however long it stood still
    /// elsewhere, since here the clock does not stand still there.
    /// </summary>
    public WorkSpan Budget(DateTime fromUtc, DateTime dueUtc)
    {
        var span = Span(fromUtc, dueUtc);
        return dueUtc > fromUtc && AddWorking(dueUtc, TimeSpan.Zero) == dueUtc ? span with { Still = TimeSpan.MaxValue } : span;
    }

    /// <summary>
    /// The instant at which a task that has taken <paramref name="elapsed"/> at <paramref name="nowUtc"/> will have taken
    /// <paramref name="span"/>: the first instant the working clock shows the span's working time, then as long as the span
    /// stood still there — no longer than the clock does stand still there, until office hours resume. A span at least as
    /// long as <paramref name="elapsed"/> reaches an instant at or after <paramref name="nowUtc"/> (a shorter one reads as
    /// now), and spans reach instants in their order: the instant is after the due time exactly when the span is longer
    /// than the task's <see cref="Budget"/>, and at or after now exactly when it is at least <paramref name="elapsed"/>.
    /// </summary>
    public DateTime At(DateTime nowUtc, WorkSpan elapsed, WorkSpan span)
    {
        if (span.CompareTo(elapsed) < 0) span = elapsed;
        var reached = span.Working > elapsed.Working ? AddWorking(nowUtc, span.Working - elapsed.Working) : nowUtc - elapsed.Still;
        var resumes = AddWorking(reached, TimeSpan.Zero);
        return span.Still < resumes - reached ? reached + span.Still : resumes;
    }

    /// <summary>The instant <paramref name="minutes"/> working minutes after <paramref name="fromUtc"/> (<see cref="AddWorking"/>).</summary>
    public DateTime AddWorkingMinutes(DateTime fromUtc, double minutes) => AddWorking(fromUtc, TimeSpan.FromMinutes(Math.Max(0, minutes)));

    /// <summary>The instant <paramref name="working"/> working time after <paramref name="fromUtc"/>: the first one, or for none
    /// at all the last one — the next working minute when office hours are closed.</summary>
    public DateTime AddWorking(DateTime fromUtc, TimeSpan working)
    {
        var from = Jalali.ToTehran(fromUtc);
        var t = from;
        var left = working > TimeSpan.Zero ? working : TimeSpan.Zero;
        for (var guard = 0; guard < 4000; guard++)
        {
            var day = t.Date;
            if (IsWorkDay(day))
            {
                var ws = day + Start;
                var we = day + End;
                var s = t > ws ? t : ws;
                if (s < we)
                {
                    var available = we - s;
                    if (left <= available) return s + left == from ? fromUtc : Jalali.FromTehran(s + left);
                    left -= available;
                }
            }
            t = day.AddDays(1) + Start;
        }
        return fromUtc + left;
    }
}
