using System.Globalization;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Calendar;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Demo;

/// <summary>A stretch of the seeding: what the server wrote from <see cref="From"/> (the database's clock) until the next stretch
/// began happened at <see cref="Simulated"/> — null: at the moment it was written (<see cref="DemoTimes"/>). What a build at
/// another hour or on another day makes of that time, to which <see cref="DemoTimes"/> holds a step that still waits since
/// then: <see cref="Latest"/>, of <see cref="DemoContext.OnLastWorkingDay"/>, the moment up to which (not included) a build
/// takes the same day — the end of the hours of the working day after it; or <see cref="Anchor"/>, of
/// <see cref="DemoContext.Ago"/>, the working moment it counted back from (the build, or the end of the last working day),
/// which a build at any hour lays the stretch as much working time before. <see cref="DemoContext.At"/> gives neither: its
/// day holds until the sample history moves on, a week or weeks later as the holidays fall, and the check refuses a step
/// that waits since then. <see cref="DemoContext.Later"/> keeps those of the stretch it follows, and says it laid the stretch
/// out (<see cref="Later"/>): counted forward, its time may be the end of a working day's hours, where Ago, counting back,
/// takes the same working moment at the start of the next day's, a night later.</summary>
internal sealed record DemoTimeStretch(DateTime From, DateTime? Simulated, DateTime? Latest = null, DateTime? Anchor = null, bool Later = false);

/// <summary>
/// The demo's clock (docs/spec/DEMO.md §4.7). The sample cases are driven through the engine in a few seconds, as the people
/// themselves; <see cref="At"/>, <see cref="OnLastWorkingDay"/>, <see cref="Ago"/> and <see cref="Later"/> say when each step
/// happened instead — days and weeks before the package was built, on the organisation's working days and hours (the
/// «تقویم کاری» settings and core.holidays: Saturday to Wednesday, Tehran time) — and every row the step writes (the case and
/// its tasks, history, comments, notifications, the record and its history, the files and documents uploaded with it)
/// carries that time once all cases are seeded (<see cref="DemoTimes.Apply"/>). A step comes after its case's previous step
/// and takes its time alone; a case starts after the previous case of its process and a list's records follow each other,
/// so numbers follow time. Without a call to either (tests that drive cases themselves) everything keeps the moment it was
/// written.
/// <para>What the process analysis and the dashboards measure of the sample cases is the same whatever day and hour the
/// package is built (docs/DEMO_FA.md quotes it): the history <see cref="At"/> lays out ends on the last working day before a
/// weekend (<see cref="HistoryEnd"/>), so its days fall on the same weekdays and as many calendar days apart, in weeks no
/// official holiday falls in; a waiting case whose earlier steps are measured takes them on one working day
/// (<see cref="OnLastWorkingDay"/>), as many hours apart; and a case waiting at its first step comes in a few working hours
/// before the build (<see cref="Ago"/>), which nothing measures.</para>
/// <para>Nor may a step that still waits come within <see cref="DemoTimes.Ahead"/> of its goal or deadline whatever the day
/// and hour of the build: each stretch knows what a build at another hour or on another day makes of its time
/// (<see cref="DemoTimeStretch"/>), and <see cref="DemoTimes"/> holds every open step to the worst such build, with the time
/// the seeding itself takes (<see cref="DemoTimes.Seeding"/>), so a layout that some build would show at hand fails whenever
/// the demo is seeded. That is exact for a step that came in <see cref="OnLastWorkingDay"/> or <see cref="Ago"/>, or
/// <see cref="Later"/> after either, with a deadline in working time or in calendar time (24/7) — one in calendar time is
/// held to the longest break between working days that the weekly days off, the calendar's holidays and the fixed holidays
/// of every year make; a break lunar holidays would lengthen is not followed: only an administrator adds them, and no demo
/// build has them —, and a step that still waits since an <see cref="At"/> is refused if it has a goal or a deadline,
/// however far off (<see cref="DemoTimes.Check"/> says what is checked).</para>
/// </summary>
public sealed partial class DemoContext
{
    private readonly List<DemoTimeStretch> _stretches = [];
    private readonly Dictionary<Guid, DateTime> _caseTimes = [];
    private readonly Dictionary<string, DateTime> _processStarts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTime> _formTimes = new(StringComparer.Ordinal);
    private CalendarSnapshot? _calendar;
    private DateTime? _simulated;
    private string? _stepTaken;
    private bool _holdsClock;
    private DateTime? _frozenBefore;

    internal IReadOnlyList<DemoTimeStretch> TimeStretches => _stretches;

    /// <summary>When what is seeded now happened (UTC; null: now).</summary>
    public DateTime? SimulatedNow => _simulated;

    /// <summary>The day (Tehran) of what is seeded now: of the last <see cref="At"/> or <see cref="Ago"/>, else today.</summary>
    public DateOnly StepDate => _simulated is { } at ? DateOnly.FromDateTime(Jalali.ToTehran(at)) : Today;

    /// <summary>A date <paramref name="days"/> calendar days from <see cref="StepDate"/>, as a form's date value (yyyy-MM-dd): what a
    /// step records about itself (paid on, published on, closed on …).</summary>
    public string StepDay(int days = 0) => Iso(StepDate.AddDays(days));

    /// <summary>The <paramref name="workingDays"/>-th working day after <see cref="StepDate"/> (before it when negative; the day
    /// itself for 0) as a form's date value: a letter's date, a reply's deadline.</summary>
    public string StepWorkingDay(int workingDays) => Iso(StepWorkingDate(workingDays));

    /// <summary><see cref="StepWorkingDay"/> as a date (a paper printed with it).</summary>
    public DateOnly StepWorkingDate(int workingDays) => WorkingDayFrom(StepDate, workingDays);

    /// <summary>The <paramref name="workingDay"/>-th working day before <see cref="HistoryEnd"/> (-1 the last one), the day
    /// <see cref="At"/> takes.</summary>
    public DateOnly WorkingDate(int workingDay) =>
        workingDay < 0 ? WorkingDayFrom(HistoryEnd, workingDay) : throw new ArgumentOutOfRangeException(nameof(workingDay), "demo: a working day of the sample history (-1, -2 …)");

    /// <summary>How many weeks before <see cref="HistoryEnd"/> the sample cases' steps lie in, kept clear of official holidays
    /// (the deepest, <c>At(-18, …)</c>, is three weeks and a half back).</summary>
    public const int CaseWeeks = 4;

    /// <summary>
    /// The day the sample history counts its working days back from (<see cref="At"/>, <see cref="WorkingDate"/>; the day after
    /// its last): the first day of the last weekend that began by the build — today when it begins today — so the history ends
    /// on the last working day of the last whole working week, and its days fall on the same weekdays, as many calendar days
    /// apart, whatever day of the week the package is built. Whole weeks earlier while an official holiday on a working weekday
    /// falls in the <see cref="CaseWeeks"/> weeks before it, so no case runs across one and the cases keep their durations
    /// (a year without such weeks: the last weekend). Today itself when the calendar has no weekend (every day a working day,
    /// or round the clock).
    /// </summary>
    public DateOnly HistoryEnd => _historyEnd ??= HistoryEndOf(Today);

    private DateOnly? _historyEnd;

    /// <summary><see cref="HistoryEnd"/> of a package built on <paramref name="today"/>.</summary>
    private DateOnly HistoryEndOf(DateOnly today)
    {
        var cal = Calendar;
        if (cal.Continuous) return today;
        bool Works(DateOnly d) => cal.WorkDays[CalendarSnapshot.JalaliWeekday(d.ToDateTime(TimeOnly.MinValue))];
        var weekend = today;
        var found = false;
        for (var d = today; d > today.AddDays(-7) && !found; d = d.AddDays(-1))
            if (!Works(d) && Works(d.AddDays(-1))) (weekend, found) = (d, true);
        if (!found) return today;
        for (var end = weekend; end > weekend.AddDays(-7 * 53); end = end.AddDays(-7))
        {
            var from = end.AddDays(-7 * CaseWeeks);
            if (!cal.Holidays.Any(h => h >= from && h < end && Works(h))) return end;
        }
        return weekend;
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Reads the organisation's working calendar for <see cref="At"/>, <see cref="Ago"/> and the dates above (the seeder
    /// does before the sample cases; <see cref="At"/> and <see cref="Ago"/> do when it has not).</summary>
    internal async Task StartClock(CancellationToken ct) => _calendar ??= await Service<BusinessCalendar>().Snapshot(ct);

    private CalendarSnapshot Calendar => _calendar ?? throw new InvalidOperationException("demo: the clock has not started (At or Ago first)");

    /// <summary>
    /// What follows happened at <paramref name="clock"/> (Tehran, "HH:mm", within working hours) on the
    /// <paramref name="workingDay"/>-th working day of the sample history (-1 its last day, the last working day before the
    /// last weekend; -5 a week before …: <see cref="WorkingDate"/>) — until the next call: the case step, its tasks and
    /// notifications, the record and the files uploaded with it. A case's steps lie within <see cref="CaseWeeks"/> weeks of
    /// <see cref="HistoryEnd"/>.
    /// <para>For what is done: every build until the history moves on — a week later, or weeks while an official holiday keeps
    /// it where it is — takes the same day, and <see cref="DemoTimes"/> refuses a step that still waits since then with
    /// a goal or a deadline, however far off; one that waits comes in <see cref="OnLastWorkingDay"/> or <see cref="Ago"/>.</para>
    /// </summary>
    public async Task At(int workingDay, string clock, CancellationToken ct = default)
    {
        await StartClock(ct);
        var time = WorkingClock(clock);
        var day = WorkingDate(workingDay);
        await Begin(Jalali.FromTehran(day.ToDateTime(TimeOnly.FromTimeSpan(time))), ct: ct);
    }

    /// <summary>
    /// What follows happened at <paramref name="clock"/> (Tehran, "HH:mm", within working hours) on the last working day whose
    /// hours had ended when the package was built: the working day before the build's, or the build's own day when it is
    /// built after hours. For a case still waiting whose earlier steps the process analysis measures: taken on one working
    /// day, they lie as many hours apart whatever day and hour the package is built.
    /// <para>The same day is taken until the end of the next working day's hours, so a step that waits since
    /// <paramref name="clock"/> sees a build that late: its goal (80 % of its deadline unless it has its own) and its deadline
    /// must lie more working time ahead than the rest of that day's hours and one whole working day — (15:30 − clock) and
    /// eight hours with the demo's calendar —, or a package built in the hour before they pass, and the time its seeding takes,
    /// would show it at hand (<see cref="DemoTimes.Ahead"/>, <see cref="DemoTimes.Seeding"/>): the seeding refuses such a
    /// layout whatever the hour it runs at (<see cref="DemoTimeStretch.Latest"/>). Two working days (16 hours, the goal at
    /// 12.8) hold for a step that came in after 10:42; one that waits since earlier in the morning needs three (the goal at
    /// 19.2). A deadline in calendar time (24/7) lies as many days and hours after the step whatever day it took, so the
    /// build that takes the day before the longest break between working days sees it nearest: it must lie at least that
    /// break and (15:30 − clock) after the step, and the hour and the seeding's time besides — ten days with the demo's
    /// calendar, from the last working day before Nowruz to the first after it in a year whose last day, 29 Esfand, is a
    /// Saturday.</para>
    /// </summary>
    public async Task OnLastWorkingDay(string clock, CancellationToken ct = default)
    {
        await StartClock(ct);
        var time = WorkingClock(clock);
        var cal = Calendar;
        var local = Jalali.ToTehran(BuiltAt);
        var day = DateOnly.FromDateTime(local);
        if (cal.Continuous || !cal.IsWorkingDay(local) || local.TimeOfDay < cal.End) day = WorkingDayFrom(day, -1);
        // a build takes this day until the end of the next working day's hours (round the clock: until that day ends)
        var next = WorkingDayFrom(day, 1);
        var latest = cal.Continuous ? next.AddDays(1).ToDateTime(TimeOnly.MinValue) : next.ToDateTime(TimeOnly.FromTimeSpan(cal.End));
        await Begin(Jalali.FromTehran(day.ToDateTime(TimeOnly.FromTimeSpan(time))), latest: Jalali.FromTehran(latest), ct: ct);
    }

    private TimeSpan WorkingClock(string clock)
    {
        if (!TimeSpan.TryParseExact(clock, @"hh\:mm", CultureInfo.InvariantCulture, out var time))
            throw new ArgumentException($"demo: «{clock}» is not a clock time (HH:mm)", nameof(clock));
        var cal = Calendar;
        if (!cal.Continuous && (time < cal.Start || time >= cal.End))
            throw new InvalidOperationException($"demo: {clock} is outside the working hours ({cal.Start:hh\\:mm}–{cal.End:hh\\:mm})");
        return time;
    }

    /// <summary>
    /// What follows happened <paramref name="workingTime"/> of working time ago ("PT2H", "P1DT3H": a working day is the same
    /// clock time on the working day before) — counted from the build (<see cref="BuiltAt"/>) in working hours, else from the
    /// end of the last working day.
    /// For the cases waiting at their first step: it came in a few hours ago, well within its deadline whenever the package
    /// is built — what it waits for lies as much working time after the build's working moment (now, or the end of the last
    /// working day) at every hour, which must be <see cref="DemoTimes.Ahead"/> and the seeding's time
    /// (<see cref="DemoTimes.Seeding"/>) or more (<see cref="DemoTimeStretch.Anchor"/>). A deadline in calendar time (24/7)
    /// lies as far from the step whatever the hour, so it must lie that much past the most calendar time
    /// <paramref name="workingTime"/> spans before a build: across the longest nights between working days it reaches back
    /// over — at the start of the first working day after Nowruz, the step came in more than nine days before.
    /// Steps of one case taken this way lie more or fewer calendar hours apart as nights and weekends fall between
    /// them, by the day and hour of the build: a case with steps the process analysis measures takes them
    /// <see cref="OnLastWorkingDay"/>.
    /// </summary>
    public async Task Ago(string workingTime, CancellationToken ct = default)
    {
        await StartClock(ct);
        if (!IsoDuration.TryParse(workingTime, out var d) || d.Years != 0 || d.Months != 0 || d.Hours + d.Minutes == 0)
            throw new ArgumentException($"demo: «{workingTime}» is not working days and hours (PT2H, P1DT3H)", nameof(workingTime));
        var cal = Calendar;
        var local = Jalali.ToTehran(BuiltAt);
        var anchor = BuiltAt;
        if (!cal.Continuous)
        {
            // from the last working moment: now within working hours, else the end of the last working day
            if (!cal.IsWorkingDay(local) || local.TimeOfDay < cal.Start) local = PreviousWorkingDay(local) + cal.End;
            else if (local.TimeOfDay >= cal.End) local = local.Date + cal.End;
            anchor = Jalali.FromTehran(local);
            for (var i = 0; i < d.Weeks * cal.WorkDays.Count(x => x) + d.Days; i++) local = PreviousWorkingDay(local) + local.TimeOfDay;
            var rest = TimeSpan.FromHours(d.Hours) + TimeSpan.FromMinutes(d.Minutes) + TimeSpan.FromSeconds(d.Seconds);
            for (var guard = 0; rest > TimeSpan.Zero && guard < 10_000; guard++)
            {
                var available = local - (local.Date + cal.Start);
                if (rest <= available) { local -= rest; rest = TimeSpan.Zero; }
                else { rest -= available; local = PreviousWorkingDay(local) + cal.End; }
            }
        }
        else local -= d.Approximate;
        await Begin(Jalali.FromTehran(local), anchor: anchor, ct: ct);
    }

    /// <summary>What follows happened <paramref name="workingTime"/> of working time after the last <see cref="At"/>,
    /// <see cref="Ago"/> or <see cref="Later"/> ("PT15M", "P1DT2H": a working day is the same clock time on the next working
    /// day): one record after another.</summary>
    public async Task Later(string workingTime, CancellationToken ct = default)
    {
        if (_simulated is not { } from) throw new InvalidOperationException("demo: Later follows At or Ago");
        if (!IsoDuration.TryParse(workingTime, out var d) || d.Years != 0 || d.Months != 0 || d.IsZero)
            throw new ArgumentException($"demo: «{workingTime}» is not working days and hours (PT15M, P1DT2H)", nameof(workingTime));
        // as long as the time it follows: the same build gives both theirs
        var after = _stretches[^1];
        await Begin(Calendar.Add(from, d, business: true), after.Latest, after.Anchor, later: true, ct: ct);
    }

    /// <summary>Back to the real clock: what follows keeps the moment it is written (the seeder, after each workspace's cases).</summary>
    internal async Task Present(CancellationToken ct)
    {
        if (_simulated is not null) await Begin(null, ct: ct);
        ReleaseClock();
    }

    /// <summary>Hands the engine's clock back (also when seeding failed half-way).</summary>
    internal void ReleaseClock()
    {
        if (!_holdsClock) return;
        Service<ProcessClock>().Frozen = _frozenBefore;
        _holdsClock = false;
    }

    private async Task Begin(DateTime? simulated, DateTime? latest = null, DateTime? anchor = null, bool later = false, CancellationToken ct = default)
    {
        if (simulated is { } s && s >= BuiltAt)
            throw new InvalidOperationException($"demo: {Describe(s)} is not in the past; sample cases happen before the package is built");
        var mark = DateTime.SpecifyKind(await Service<Db>().Scalar<DateTime>("select clock_timestamp()", ct: ct), DateTimeKind.Utc);
        // PostgreSQL keeps microseconds: two stretches never begin at the same moment
        if (_stretches.Count > 0 && mark <= _stretches[^1].From) mark = _stretches[^1].From.AddTicks(10);
        _stretches.Add(new DemoTimeStretch(mark, simulated, latest, anchor, later));
        _simulated = simulated;
        _stepTaken = null;
        // the engine's runs of a simulated stretch take the database's moment, so what the engine and SQL's now() write falls
        // into the same stretch however the server's clock and the database's differ
        if (simulated is null) return;
        var clock = Service<ProcessClock>();
        if (!_holdsClock)
        {
            _frozenBefore = clock.Frozen;
            _holdsClock = true;
        }
        clock.Frozen = mark;
    }

    /// <summary>A case step (start or task) under a simulated time: it takes that time alone, after the case's previous step;
    /// a case starts after the previous case of its process.</summary>
    private async Task Stepping(string what, Guid? caseId, string? processKey, CancellationToken ct)
    {
        if (_simulated is not { } now) return;
        if (_stepTaken is { } other)
            throw new InvalidOperationException($"demo: {what} has no time of its own ({other} took {Describe(now)}): At or Ago before it");
        if (caseId is { } id && _caseTimes.TryGetValue(id, out var last) && now <= last)
            throw new InvalidOperationException($"demo: {what} at {Describe(now)} is not after the previous step of case {await NumberOf(id, ct)} ({Describe(last)})");
        if (processKey is not null && _processStarts.TryGetValue(processKey, out var previous) && now < previous)
            throw new InvalidOperationException($"demo: {what} at {Describe(now)} starts before the previous case of «{processKey}» ({Describe(previous)}); "
                + "the cases of a process start in the order they are seeded, as their numbers do");
        if (DateOnly.FromDateTime(Jalali.ToTehran(now)) < HistoryEnd.AddDays(-7 * CaseWeeks))
            throw new InvalidOperationException($"demo: {what} at {Describe(now)} is more than {CaseWeeks} weeks before the end of the sample history "
                + $"({Iso(HistoryEnd)}): the weeks kept clear of official holidays (DemoContext.CaseWeeks)");
        _stepTaken = what;
    }

    private void Stepped(Guid caseId, string? processKey)
    {
        if (_simulated is not { } now) return;
        _caseTimes[caseId] = now;
        if (processKey is not null) _processStarts[processKey] = now;
    }

    /// <summary>A list's records follow each other in time, as their numbers do.</summary>
    private void Recording(string formKey)
    {
        if (_simulated is not { } now) return;
        if (_formTimes.TryGetValue(formKey, out var last) && now < last)
            throw new InvalidOperationException($"demo: a record of «{formKey}» at {Describe(now)} comes before the previous one ({Describe(last)})");
        _formTimes[formKey] = now;
    }

    private DateTime PreviousWorkingDay(DateTime local) => WorkingDayFrom(DateOnly.FromDateTime(local), -1).ToDateTime(TimeOnly.MinValue);

    private DateOnly WorkingDayFrom(DateOnly day, int workingDays)
    {
        var step = Math.Sign(workingDays);
        for (int left = Math.Abs(workingDays), guard = 0; left > 0 && guard < 3700; guard++)
        {
            day = day.AddDays(step);
            if (Calendar.Continuous || Calendar.IsWorkingDay(day.ToDateTime(TimeOnly.MinValue))) left--;
        }
        return day;
    }

    internal static string Describe(DateTime utc) => Jalali.ToTehran(utc).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
