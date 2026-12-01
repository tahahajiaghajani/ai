using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Bpm.Calendar;

/// <summary>
/// Working time of the organisation in Tehran time: work days and hours from <see cref="CalendarSettings"/> and the
/// holidays of core.holidays. Pure arithmetic over a snapshot, so due dates are testable without a database.
/// With business time a duration's days are working days (same clock time on the N-th next working day) and its
/// hours/minutes are working hours; the clock starts at the next working moment.
/// </summary>
public sealed class CalendarSnapshot
{
    /// <summary>Index 0 = Saturday … 6 = Friday.</summary>
    public required bool[] WorkDays { get; init; }
    public required TimeSpan Start { get; init; }
    public required TimeSpan End { get; init; }
    public required HashSet<DateOnly> Holidays { get; init; }

    /// <summary>A calendar without working hours (every moment counts) — used when settings are unusable.</summary>
    public bool Continuous => End <= Start || !WorkDays.Any(x => x);
    private TimeSpan DayLength => End - Start;

    public static int JalaliWeekday(DateTime local) => ((int)local.DayOfWeek + 1) % 7;

    public static CalendarSnapshot From(CalendarSettings s, IEnumerable<DateOnly> holidays)
    {
        var days = new bool[7];
        foreach (var d in s.WorkDays) if (d is >= 0 and <= 6) days[d] = true;
        return new CalendarSnapshot
        {
            WorkDays = days,
            Start = TimeSpan.TryParse(s.WorkStart, out var a) ? a : new TimeSpan(7, 30, 0),
            End = TimeSpan.TryParse(s.WorkEnd, out var b) ? b : new TimeSpan(15, 30, 0),
            Holidays = [.. holidays],
        };
    }

    public bool IsWorkingDay(DateTime local) => WorkDays[JalaliWeekday(local)] && !Holidays.Contains(DateOnly.FromDateTime(local));

    public bool IsWorkingTime(DateTime utc)
    {
        if (Continuous) return true;
        var l = Jalali.ToTehran(utc);
        return IsWorkingDay(l) && l.TimeOfDay >= Start && l.TimeOfDay < End;
    }

    /// <summary>The next working moment at or after a Tehran local time.</summary>
    private DateTime Normalize(DateTime local)
    {
        for (var i = 0; i < 3700; i++)
        {
            if (IsWorkingDay(local))
            {
                if (local.TimeOfDay < Start) return local.Date + Start;
                if (local.TimeOfDay < End) return local;
            }
            local = local.Date.AddDays(1) + Start;
            if (IsWorkingDay(local)) return local;
        }
        return local;
    }

    private DateTime NextWorkingDay(DateTime local)
    {
        var d = local;
        for (var i = 0; i < 3700; i++)
        {
            d = d.AddDays(1);
            if (IsWorkingDay(d)) return d;
        }
        return d;
    }

    private static readonly System.Globalization.PersianCalendar Persian = new();

    /// <summary>Years and months of the Jalali calendar (dates, case numbers and cron are Jalali): 31 Farvardin + P1M is 31
    /// Ordibehesht, and a day the target month does not have is clamped to its last day (31 Shahrivar + P1M = 30 Mehr).</summary>
    private static DateTime AddJalali(DateTime local, int years, int months)
    {
        if (years != 0) local = Persian.AddYears(local, years);
        if (months != 0) local = Persian.AddMonths(local, months);
        return local;
    }

    /// <summary>Adds a duration to an instant; <paramref name="business"/> counts working time only.</summary>
    public DateTime Add(DateTime utc, IsoDuration d, bool business)
    {
        var local = Jalali.ToTehran(utc);
        if (!business || Continuous)
        {
            local = AddJalali(local, d.Years, d.Months).AddDays(d.Weeks * 7 + d.Days).AddHours(d.Hours).AddMinutes(d.Minutes).AddSeconds(d.Seconds);
            return Jalali.FromTehran(local);
        }
        local = AddJalali(local, d.Years, d.Months);
        local = Normalize(local);
        var workDaysPerWeek = WorkDays.Count(x => x);
        var days = d.Weeks * workDaysPerWeek + d.Days;
        for (var i = 0; i < days; i++) local = NextWorkingDay(local);
        var remaining = TimeSpan.FromHours(d.Hours) + TimeSpan.FromMinutes(d.Minutes) + TimeSpan.FromSeconds(d.Seconds);
        for (var guard = 0; remaining > TimeSpan.Zero && guard < 100_000; guard++)
        {
            local = Normalize(local);
            var available = local.Date + End - local;
            if (remaining <= available) { local += remaining; remaining = TimeSpan.Zero; }
            else
            {
                remaining -= available;
                local = local.Date.AddDays(1) + Start;
            }
        }
        return Jalali.FromTehran(local);
    }

    /// <summary>Adds an amount of working time (used to resume a paused SLA with what was left of it).</summary>
    public DateTime AddWorking(DateTime utc, TimeSpan working) => Add(utc, IsoDuration.FromTimeSpan(working), business: true);

    /// <summary>Working time between two instants (zero when <paramref name="toUtc"/> is earlier).</summary>
    public TimeSpan Between(DateTime fromUtc, DateTime toUtc)
    {
        if (toUtc <= fromUtc) return TimeSpan.Zero;
        if (Continuous) return toUtc - fromUtc;
        var a = Jalali.ToTehran(fromUtc);
        var b = Jalali.ToTehran(toUtc);
        var total = TimeSpan.Zero;
        var day = a.Date;
        for (var i = 0; day <= b.Date && i < 3700; i++, day = day.AddDays(1))
        {
            if (!IsWorkingDay(day)) continue;
            var ws = day + Start;
            var we = day + End;
            var s = a > ws ? a : ws;
            var e = b < we ? b : we;
            if (e > s) total += e - s;
        }
        return total;
    }
}

/// <summary>Loads the calendar snapshot (settings + holidays), cached for a minute.</summary>
public sealed class BusinessCalendar(Db db, SettingsService settings)
{
    private CalendarSnapshot? _snapshot;
    private DateTime _loadedAt;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public async Task<CalendarSnapshot> Snapshot(CancellationToken ct = default)
    {
        if (_snapshot is { } s && DateTime.UtcNow - _loadedAt < TimeSpan.FromMinutes(1)) return s;
        await _lock.WaitAsync(ct);
        try
        {
            if (_snapshot is { } s2 && DateTime.UtcNow - _loadedAt < TimeSpan.FromMinutes(1)) return s2;
            var cfg = await settings.Get<CalendarSettings>(ct);
            var days = await db.Query<DateTime>("select day::timestamp from core.holidays", ct: ct);
            _snapshot = CalendarSnapshot.From(cfg, days.Select(DateOnly.FromDateTime));
            _loadedAt = DateTime.UtcNow;
            return _snapshot;
        }
        finally { _lock.Release(); }
    }

    public void Invalidate() => _snapshot = null;
}
