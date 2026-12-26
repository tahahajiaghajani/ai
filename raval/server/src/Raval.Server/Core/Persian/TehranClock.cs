using System.Globalization;

namespace Raval.Core.Persian;

/// <summary>
/// Tehran's clock, embedded: the minutes Tehran is ahead of UTC at every instant. IANA's Asia/Tehran in whole minutes —
/// the local mean time (+03:25:44) reads +03:26 until June 1935 (1314), daylight saving as Iran kept it until it abolished it
/// in 1401 (2022), +03:30 since. The same table is SQL's core.tehran_offset (Migrations/0008_tehran_clock_table.sql) and the
/// web's tehranOffset (web/src/lib/jalali.ts); tests/Raval.Tests/Core/tehran-cases.json holds it for the tests of all three,
/// which also compare it with PostgreSQL's and .NET's IANA zone. Nothing reads the time zones of the operating system or the
/// browser: Windows' «Iran Standard Time» has no history before its first daylight-saving entry, and a server or browser
/// not updated since 1401 still puts the clocks forward every summer.
/// </summary>
public static class TehranClock
{
    /// <summary>Minutes ahead of UTC before the first transition: the local mean time, +03:25:44 read as +03:26.</summary>
    public const int InitialOffset = 206;

    /// <summary>Minutes ahead of UTC since the last transition (30 Shahrivar 1401 24:00): +03:30 for good.</summary>
    public const int CurrentOffset = 210;

    /// <summary>Each change of Tehran's clock: from its instant (UTC) on, Tehran is that many minutes ahead of UTC.</summary>
    public static readonly IReadOnlyList<(DateTime At, int Offset)> Transitions = new (string At, int Offset)[]
    {
        ("1935-06-12T20:34:16Z", 210), ("1977-03-21T19:30:00Z", 270), ("1977-10-20T19:30:00Z", 240),
        ("1978-03-24T20:00:00Z", 300), ("1978-08-04T20:00:00Z", 240), ("1978-11-10T20:00:00Z", 210),
        ("1979-05-25T20:30:00Z", 270), ("1979-09-18T19:30:00Z", 210), ("1980-03-20T20:30:00Z", 270),
        ("1980-09-22T19:30:00Z", 210), ("1991-05-02T20:30:00Z", 270), ("1991-09-21T19:30:00Z", 210),
        ("1992-03-21T20:30:00Z", 270), ("1992-09-21T19:30:00Z", 210), ("1993-03-21T20:30:00Z", 270),
        ("1993-09-21T19:30:00Z", 210), ("1994-03-21T20:30:00Z", 270), ("1994-09-21T19:30:00Z", 210),
        ("1995-03-21T20:30:00Z", 270), ("1995-09-21T19:30:00Z", 210), ("1996-03-20T20:30:00Z", 270),
        ("1996-09-20T19:30:00Z", 210), ("1997-03-21T20:30:00Z", 270), ("1997-09-21T19:30:00Z", 210),
        ("1998-03-21T20:30:00Z", 270), ("1998-09-21T19:30:00Z", 210), ("1999-03-21T20:30:00Z", 270),
        ("1999-09-21T19:30:00Z", 210), ("2000-03-20T20:30:00Z", 270), ("2000-09-20T19:30:00Z", 210),
        ("2001-03-21T20:30:00Z", 270), ("2001-09-21T19:30:00Z", 210), ("2002-03-21T20:30:00Z", 270),
        ("2002-09-21T19:30:00Z", 210), ("2003-03-21T20:30:00Z", 270), ("2003-09-21T19:30:00Z", 210),
        ("2004-03-20T20:30:00Z", 270), ("2004-09-20T19:30:00Z", 210), ("2005-03-21T20:30:00Z", 270),
        ("2005-09-21T19:30:00Z", 210), ("2008-03-20T20:30:00Z", 270), ("2008-09-20T19:30:00Z", 210),
        ("2009-03-21T20:30:00Z", 270), ("2009-09-21T19:30:00Z", 210), ("2010-03-21T20:30:00Z", 270),
        ("2010-09-21T19:30:00Z", 210), ("2011-03-21T20:30:00Z", 270), ("2011-09-21T19:30:00Z", 210),
        ("2012-03-20T20:30:00Z", 270), ("2012-09-20T19:30:00Z", 210), ("2013-03-21T20:30:00Z", 270),
        ("2013-09-21T19:30:00Z", 210), ("2014-03-21T20:30:00Z", 270), ("2014-09-21T19:30:00Z", 210),
        ("2015-03-21T20:30:00Z", 270), ("2015-09-21T19:30:00Z", 210), ("2016-03-20T20:30:00Z", 270),
        ("2016-09-20T19:30:00Z", 210), ("2017-03-21T20:30:00Z", 270), ("2017-09-21T19:30:00Z", 210),
        ("2018-03-21T20:30:00Z", 270), ("2018-09-21T19:30:00Z", 210), ("2019-03-21T20:30:00Z", 270),
        ("2019-09-21T19:30:00Z", 210), ("2020-03-20T20:30:00Z", 270), ("2020-09-20T19:30:00Z", 210),
        ("2021-03-21T20:30:00Z", 270), ("2021-09-21T19:30:00Z", 210), ("2022-03-21T20:30:00Z", 270),
        ("2022-09-21T19:30:00Z", 210),
    }.Select(t => (DateTime.ParseExact(t.At, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal), t.Offset)).ToArray();

    private static readonly long[] Ticks = Transitions.Select(t => t.At.Ticks).ToArray();
    private static readonly int[] Offsets = Transitions.Select(t => t.Offset).ToArray();

    /// <summary>Minutes Tehran is ahead of UTC at an instant (its kind is not looked at).</summary>
    public static int OffsetMinutes(DateTime utc) => OffsetAt(utc.Ticks);

    private static int OffsetAt(long ticks)
    {
        var i = Array.BinarySearch(Ticks, ticks);
        if (i < 0) i = ~i - 1; // the last transition before the instant
        return i < 0 ? InitialOffset : Offsets[i];
    }

    /// <summary>Tehran's wall-clock time (kind Unspecified) of an instant, whatever its kind; clamped to the range of
    /// <see cref="DateTime"/>.</summary>
    public static DateTime ToTehran(DateTime utc) =>
        new(Clamp(utc.Ticks + OffsetAt(utc.Ticks) * TimeSpan.TicksPerMinute), DateTimeKind.Unspecified);

    /// <summary>
    /// The instant (kind Utc) of a Tehran wall-clock time, whatever its kind: with the offset at the instant the wall time
    /// gives with the offset at the wall time read as UTC. A time the clocks skipped reads with the offset before the change
    /// (a day whose midnight was skipped starts at the change, 01:00), a time they repeated with the offset after it (the
    /// later of the two instants). SQL's core.tehran_instant and the web's fromTehran read wall times the same way.
    /// </summary>
    public static DateTime FromTehran(DateTime local) =>
        new(Clamp(local.Ticks - WallOffsetMinutes(local) * TimeSpan.TicksPerMinute), DateTimeKind.Utc);

    /// <summary>The minutes <see cref="FromTehran"/> takes from a wall-clock time (whatever its kind): the offset at the
    /// instant the wall time gives with the offset at the wall time read as UTC — for callers that keep the instant's range
    /// themselves instead of clamping it.</summary>
    public static int WallOffsetMinutes(DateTime local)
    {
        var wall = local.Ticks;
        return OffsetAt(Clamp(wall - OffsetAt(wall) * TimeSpan.TicksPerMinute));
    }

    private static long Clamp(long ticks) => Math.Clamp(ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);

    /// <summary>
    /// The instant (kind Utc) a date or time written as text names, read with the invariant culture and never through the
    /// operating system's zone: with "Z" or an offset the instant it names; without one Tehran's wall clock
    /// (<see cref="FromTehran"/>), a date alone its Tehran midnight. SQL's core.try_timestamptz and the web's parseInstant
    /// (lib/jalali) read ISO text the same way (tests/Raval.Tests/Core/date-text-cases.json). False for text that is no date
    /// of the invariant culture (Jalali text is <see cref="Jalali.TryParse"/>'s) and for a time without a date (08:15), which
    /// .NET would put on the machine's today.
    /// </summary>
    public static bool TryParseInstant(string? text, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        // RoundtripKind leaves a time without a zone as it is (Unspecified); "Z" makes it Utc, an offset Local — the machine's
        // zone, which the offset is read again without
        if (!DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.NoCurrentDateDefault, out var parsed)
            || parsed.Date == DateTime.MinValue.Date) return false;
        if (parsed.Kind == DateTimeKind.Unspecified)
        {
            utc = FromTehran(parsed);
            return true;
        }
        if (!DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var named)) return false;
        utc = named.UtcDateTime;
        return true;
    }

    /// <summary>The instant (kind Utc) a <see cref="DateTime"/> names, without the operating system's zone: kind Utc as it
    /// is, Unspecified (a date or time given without a zone) as Tehran's wall clock, Local (what .NET makes of a text with an
    /// offset) back to the instant it came from.</summary>
    public static DateTime Instant(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => FromTehran(value),
    };

    /// <summary>
    /// Tehran's wall clock at an instant (read as <see cref="Instant"/> does) as text for logs and messages: on this clock,
    /// never the machine's zone, and through the invariant culture — Gregorian with Latin digits, where a fa-IR process
    /// culture would write the year of .NET's PersianCalendar (1405-09-14 for 2026-12-05).
    /// </summary>
    public static string Format(DateTime instant, string format = "yyyy-MM-dd HH:mm:ss") =>
        ToTehran(Instant(instant)).ToString(format, CultureInfo.InvariantCulture);

    /// <summary>
    /// The table as a <see cref="TimeZoneInfo"/>, for what needs one (Jint's Date objects): +03:30 with an adjustment rule
    /// for every period of another offset, from its transition to the tick before the next (rules in UTC compare instants
    /// exactly). tests/Core/TehranTimeTests.cs proves it is the table around every transition and every three hours.
    /// </summary>
    public static readonly TimeZoneInfo Zone = BuildZone();

    private static TimeZoneInfo BuildZone()
    {
        // a daylight period of no length and no delta: the rules only move the base offset
        var never = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0), 1, 1);
        var neverEnds = TimeZoneInfo.TransitionTime.CreateFixedDateRule(new DateTime(1, 1, 1, 0, 0, 0, 1), 1, 1);
        var rules = new List<TimeZoneInfo.AdjustmentRule>();
        for (var i = -1; i < Transitions.Count; i++)
        {
            var offset = i < 0 ? InitialOffset : Transitions[i].Offset;
            if (offset == CurrentOffset) continue;
            var start = i < 0 ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc) : Transitions[i].At;
            var end = i + 1 < Transitions.Count ? Transitions[i + 1].At.AddTicks(-1) : DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);
            rules.Add(TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(start, end, TimeSpan.Zero, never, neverEnds,
                TimeSpan.FromMinutes(offset - CurrentOffset)));
        }
        return TimeZoneInfo.CreateCustomTimeZone("Asia/Tehran", TimeSpan.FromMinutes(CurrentOffset), "(UTC+03:30) Tehran",
            "Iran Standard Time", "Iran Daylight Time", rules.ToArray());
    }
}
