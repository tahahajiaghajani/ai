using System.Globalization;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Analytics;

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

    public bool IsWorkDay(DateTime localDate) =>
        WorkDays.Contains(((int)localDate.DayOfWeek + 1) % 7) && !Holidays.Contains(DateOnly.FromDateTime(localDate));

    /// <summary>Working minutes between two instants (0 when <paramref name="toUtc"/> is not after <paramref name="fromUtc"/>).</summary>
    public double WorkingMinutes(DateTime fromUtc, DateTime toUtc)
    {
        if (toUtc <= fromUtc) return 0;
        var a = Jalali.ToTehran(fromUtc);
        var b = Jalali.ToTehran(toUtc);
        double total = 0;
        var day = a.Date;
        for (var guard = 0; day <= b.Date && guard < 4000; day = day.AddDays(1), guard++)
        {
            if (!IsWorkDay(day)) continue;
            var ws = day + Start;
            var we = day + End;
            var s = a > ws ? a : ws;
            var e = b < we ? b : we;
            if (e > s) total += (e - s).TotalMinutes;
        }
        return total;
    }

    /// <summary>The instant <paramref name="minutes"/> working minutes after <paramref name="fromUtc"/>.</summary>
    public DateTime AddWorkingMinutes(DateTime fromUtc, double minutes)
    {
        var t = Jalali.ToTehran(fromUtc);
        var left = Math.Max(0, minutes);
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
                    var available = (we - s).TotalMinutes;
                    if (left <= available) return Jalali.FromTehran(s.AddMinutes(left));
                    left -= available;
                }
            }
            t = day.AddDays(1) + Start;
        }
        return fromUtc.AddMinutes(minutes);
    }
}
