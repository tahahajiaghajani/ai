using System.Buffers.Binary;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Jint;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// tehran-cases.json: Tehran's clock (minutes ahead of UTC at every instant, IANA's Asia/Tehran in whole minutes up to the
/// abolition of daylight saving in 1401, +03:30 since) and the Jalali calendar (the 33-year arithmetic) as one data set,
/// which the server (<see cref="Jalali"/>), SQL (core.tehran_time, core.g2j …) and the browser (web/src/lib/jalali.test.ts)
/// all read.
/// </summary>
internal static class TehranCases
{
    private static readonly Lazy<JsonObject> File = new(() => JsonNode.Parse(System.IO.File.ReadAllText(Locate()))!.AsObject());

    private static string Locate([CallerFilePath] string source = "")
    {
        var beside = Path.Combine(Path.GetDirectoryName(source) ?? "", "tehran-cases.json");
        if (System.IO.File.Exists(beside)) return beside;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "Core", "tehran-cases.json");
            if (System.IO.File.Exists(Path.Combine(dir.FullName, "Raval.Tests.csproj")) && System.IO.File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("tehran-cases.json not found");
    }

    public static DateTime Utc(string iso) => DateTime.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal);
    public static DateTime Local(string iso) => DateTime.SpecifyKind(DateTime.Parse(iso, CultureInfo.InvariantCulture), DateTimeKind.Unspecified);

    private static readonly Lazy<int> Initial = new(() => File.Value["clock"]!["initialOffset"]!.GetValue<int>());
    public static int InitialOffset => Initial.Value;

    private static readonly Lazy<(DateTime At, int Offset)[]> TransitionList = new(() =>
        File.Value["clock"]!["transitions"]!.AsArray().Select(t => (Utc(t!["at"]!.GetValue<string>()), t["offset"]!.GetValue<int>())).ToArray());
    public static IReadOnlyList<(DateTime At, int Offset)> Transitions => TransitionList.Value;

    public static IReadOnlyList<(DateTime At, int Offset, DateTime Tehran)> Instants =>
        File.Value["instants"]!.AsArray().Select(t => (Utc(t!["at"]!.GetValue<string>()), t["offset"]!.GetValue<int>(), Local(t["tehran"]!.GetValue<string>()))).ToList();

    public static IReadOnlyList<(DateTime Tehran, DateTime At, string Kind)> Walls =>
        File.Value["walls"]!["cases"]!.AsArray().Select(t => (Local(t!["tehran"]!.GetValue<string>()), Utc(t["at"]!.GetValue<string>()), t["kind"]!.GetValue<string>())).ToList();

    public static (int Y, int M, int D) Jalali(string text)
    {
        var p = text.Split('/');
        return (int.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture), int.Parse(p[2], CultureInfo.InvariantCulture));
    }

    public static IReadOnlyList<((int Y, int M, int D) Jalali, DateTime Gregorian)> Dates =>
        File.Value["calendar"]!["dates"]!.AsArray().Select(t => (Jalali(t!["jalali"]!.GetValue<string>()), Local(t["gregorian"]!.GetValue<string>()))).ToList();

    public static IReadOnlyList<(int Y, int M, int D)> NoSuchDays =>
        File.Value["calendar"]!["noSuchDays"]!.AsArray().Select(t => Jalali(t!.GetValue<string>())).ToList();

    public static IReadOnlySet<int> LeapYears => File.Value["calendar"]!["leapYears"]!.AsArray().Select(t => t!.GetValue<int>()).ToHashSet();

    /// <summary>The Gregorian date of 1 Farvardin of each year 1200–1701.</summary>
    public static IReadOnlyDictionary<int, DateTime> FirstDays =>
        File.Value["calendar"]!["firstDays"]!.AsObject().ToDictionary(p => int.Parse(p.Key, CultureInfo.InvariantCulture), p => Local(p.Value!.GetValue<string>()));

/// <summary>The table's offset (minutes) at an instant.</summary>
    public static int OffsetAt(DateTime utc)
    {
        var o = InitialOffset;
        foreach (var (at, offset) in TransitionList.Value)
        {
            if (utc < at) break;
            o = offset;
        }
        return o;
    }

    /// <summary>
    /// The corrections IANA made to Tehran's past (tz NEWS), oldest first: inside [From, To) time zone data older than
    /// Release still gives Before. The table follows the current release (tehran-cases.gen.cjs). PostgreSQL reads the
    /// system's data on Linux but ships its own on Windows, frozen with its build, so a database there can lag behind
    /// (PostgreSQL 17.11's Windows build predates 2026d).
    /// </summary>
    public static readonly (string Release, DateTime From, DateTime To, int Before)[] IanaCorrections =
    [
        // "Iran switched from +04 to +0330 on 1978-11-10 at 24:00, not at year end."
        ("2025b", Utc("1978-11-10T20:00:00Z"), Utc("1978-12-31T20:00:00Z"), 240),
        // "Iran's 1979-05-26 spring forward was at 00:00, not 24:00."
        ("2026d", Utc("1979-05-25T20:30:00Z"), Utc("1979-05-26T20:30:00Z"), 210),
    ];

    /// <summary>
    /// Where another IANA Asia/Tehran (offsets in whole minutes at the given instants) differs from the table. Lacking
    /// names the corrections it predates: across the whole window of one it gives the offset before it. Wrong is every
    /// other difference, a window that has the old offset at only some of its instants included.
    /// </summary>
    public static (List<string> Wrong, List<string> Lacking) IanaDifferences(IReadOnlyList<(DateTime At, int Offset)> other)
    {
        var wrong = new List<string>();
        var lacking = new List<string>();
        foreach (var c in IanaCorrections)
        {
            var inside = other.Where(r => r.At >= c.From && r.At < c.To).ToList();
            var before = inside.Count(r => r.Offset == c.Before && OffsetAt(r.At) != c.Before);
            if (inside.Count > 0 && before == inside.Count) lacking.Add(c.Release);
            else if (before > 0) wrong.Add($"{c.Release}: {before} of the {inside.Count} instants from {c.From:O} to {c.To:O} have the offset before it");
        }
        foreach (var (at, offset) in other)
        {
            var table = OffsetAt(at);
            if (offset == table) continue;
            if (IanaCorrections.Any(c => lacking.Contains(c.Release) && at >= c.From && at < c.To && offset == c.Before)) continue;
            wrong.Add($"{at:O}: IANA {offset}, the table {table}");
        }
        return (wrong, lacking);
    }

    /// <summary>Every day of the Jalali years 1200–1700 (1200/01/01 … 1700/12/29 and 1700/12/30, a leap day) with its
    /// Gregorian date: 1 Farvardin of each year and the months' lengths (31 × 6, 30 × 5, then 29, or 30 in a leap year).</summary>
    public static IEnumerable<((int Y, int M, int D) Jalali, DateTime Gregorian)> EveryDay()
    {
        var first = FirstDays;
        var leap = LeapYears;
        for (var y = 1200; y <= 1700; y++)
        {
            var day = first[y];
            for (var m = 1; m <= 12; m++)
                for (int d = 1, length = m <= 6 ? 31 : m <= 11 ? 30 : leap.Contains(y) ? 30 : 29; d <= length; d++, day = day.AddDays(1))
                    yield return ((y, m, d), day);
            if (day != first[y + 1]) throw new InvalidOperationException($"tehran-cases.json: {y} does not end the day before {first[y + 1]:yyyy-MM-dd}");
        }
    }

    /// <summary>Instants every <paramref name="hours"/> hours from 1900 to 2041 and around every transition (± a minute, a
    /// second before), as the comparisons with other clocks read them.</summary>
    public static List<DateTime> Grid(int hours)
    {
        var list = new List<DateTime>();
        for (var t = new DateTime(1900, 1, 1, 0, 0, 0, DateTimeKind.Utc); t < new DateTime(2041, 1, 1, 0, 0, 0, DateTimeKind.Utc); t = t.AddHours(hours)) list.Add(t);
        foreach (var (at, _) in Transitions) list.AddRange([at.AddMinutes(-1), at.AddSeconds(-1), at, at.AddMinutes(1)]);
        list.Sort();
        return list;
    }
}

/// <summary>The server's clock and calendar (<see cref="Jalali"/>) read tehran-cases.json as SQL and the browser do.</summary>
public class TehranTimeTests
{
    private static string Show((int Y, int M, int D) j) => $"{j.Y:0000}/{j.M:00}/{j.D:00}";

    [Fact]
    public void TheClockGivesTheCasesInstantsTheirTehranTime()
    {
        var wrong = TehranCases.Instants.Where(x => Jalali.ToTehran(x.At) != x.Tehran)
            .Select(x => $"{x.At:O}: {Jalali.ToTehran(x.At):yyyy-MM-ddTHH:mm:ss}, the cases {x.Tehran:yyyy-MM-ddTHH:mm:ss}").ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Take(20)));
    }

    /// <summary>A time the clocks skipped reads with the offset before the change (a day whose midnight was skipped starts
    /// at the change, 01:00), a time they repeated with the offset after it.</summary>
    [Fact]
    public void WallClockTimesReadAsTheCasesSay()
    {
        var wrong = TehranCases.Walls.Where(x => Jalali.FromTehran(x.Tehran) != x.At)
            .Select(x => $"{x.Tehran:yyyy-MM-ddTHH:mm:ss} ({x.Kind}): {Jalali.FromTehran(x.Tehran):O}, the cases {x.At:O}").ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Take(20)));
        Assert.All(TehranCases.Walls, x => Assert.Equal(DateTimeKind.Utc, Jalali.FromTehran(x.Tehran).Kind));
    }

    [Fact]
    public void TheEmbeddedTableIsTheCases()
    {
        Assert.Equal(TehranClock.InitialOffset, TehranCases.InitialOffset);
        Assert.Equal(TehranCases.Transitions, TehranClock.Transitions);
        Assert.All(TehranClock.Transitions, t => Assert.Equal(DateTimeKind.Utc, t.At.Kind));
        Assert.Equal(TehranClock.CurrentOffset, TehranClock.Transitions[^1].Offset);
    }

    /// <summary>The TimeZoneInfo Jint's Date objects read (<see cref="Jalali.Tehran"/>) is the table: a minute, a second and a
    /// tick around every transition and every three hours from 1900 to 2040, in its offsets and its conversions.</summary>
    [Fact]
    public void TheTimeZoneOfTheTableIsTheTable()
    {
        var zone = Jalali.Tehran;
        Assert.Same(TehranClock.Zone, zone);
        var instants = TehranCases.Grid(3).Concat(TehranCases.Transitions.SelectMany(t => new[] { t.At.AddTicks(-1), t.At.AddTicks(1) }))
            .Append(DateTime.SpecifyKind(DateTime.MinValue.AddDays(1), DateTimeKind.Utc)).Append(new DateTime(9999, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var wrong = new List<string>();
        foreach (var u in instants)
        {
            var table = TehranCases.OffsetAt(u);
            var offset = zone.GetUtcOffset(u);
            var local = TimeZoneInfo.ConvertTimeFromUtc(u, zone);
            if (offset != TimeSpan.FromMinutes(table) || local != Jalali.ToTehran(u) || zone.GetUtcOffset(new DateTimeOffset(u)) != offset)
                wrong.Add($"{u:O}: {offset}, {local:yyyy-MM-ddTHH:mm:ss.fffffff}; the table {table} minutes");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} instants:\n" + string.Join("\n", wrong.Take(20)));
        Assert.False(zone.SupportsDaylightSavingTime && zone.IsDaylightSavingTime(new DateTime(2020, 7, 1, 0, 0, 0, DateTimeKind.Utc)));
    }

    /// <summary>Jint's Date objects (expressions and scripts) read the same clock: offsets, wall-clock parts and wall-clock
    /// times written as local dates.</summary>
    [Fact]
    public void JintReadsTheTable()
    {
        var engine = new Engine(o => o.LocalTimeZone(Jalali.Tehran));
        double Js(string script) => engine.Evaluate(script).AsNumber();
        var wrong = new List<string>();
        foreach (var (at, _) in TehranCases.Transitions)
            foreach (var u in new[] { at.AddMinutes(-1), at.AddSeconds(-1), at, at.AddMinutes(1) })
            {
                var ms = new DateTimeOffset(u).ToUnixTimeMilliseconds();
                var l = Jalali.ToTehran(u);
                var got = (Offset: -Js($"new Date({ms}).getTimezoneOffset()"), Hours: Js($"new Date({ms}).getHours()"), Date: Js($"new Date({ms}).getDate()"));
                if (got != (TehranCases.OffsetAt(u), l.Hour, l.Day)) wrong.Add($"{u:O}: {got}, the table {TehranCases.OffsetAt(u)} ({l:yyyy-MM-ddTHH:mm})");
            }
        foreach (var (tehran, at, kind) in TehranCases.Walls.Where(w => w.Tehran.Second == 0))
        {
            var ms = Js($"new Date({tehran.Year}, {tehran.Month - 1}, {tehran.Day}, {tehran.Hour}, {tehran.Minute}).getTime()");
            if (ms != new DateTimeOffset(at).ToUnixTimeMilliseconds())
                wrong.Add($"{tehran:yyyy-MM-ddTHH:mm} ({kind}): {DateTimeOffset.FromUnixTimeMilliseconds((long)ms):O}, the cases {at:O}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count}:\n" + string.Join("\n", wrong.Take(30)));
        // and the expression engine is wired to it
        var hours = new Raval.Core.Expressions.ExpressionEngine().Evaluate("new Date(Date.UTC(2023, 6, 1)).getHours()", new Dictionary<string, JsonNode?>());
        Assert.Equal("3", hours!.ToJsonString());
    }

    /// <summary>Jint's Temporal (expressions and scripts) reads the same clock through <see cref="TehranTimeZones"/>: Asia/Tehran
    /// (and Iran), and the default zone, give the table's offsets and transitions, the cases' instants their Tehran time, and
    /// the cases' wall-clock times their instants — Temporal's "later" disambiguation is the clock's rule (a skipped time with
    /// the offset before the change, a repeated one as the later instant).</summary>
    [Fact]
    public void TemporalReadsTheTable()
    {
        var zones = TehranTimeZones.Instance;
        static BigInteger Ns(DateTime utc) => new BigInteger(utc.Ticks - DateTime.UnixEpoch.Ticks) * 100;
        const long minute = 60_000_000_000;
        var wrong = TehranCases.Grid(3).Where(u => zones.GetOffsetNanosecondsFor("Asia/Tehran", Ns(u)) != TehranCases.OffsetAt(u) * minute)
            .Select(u => $"{u:O}: {zones.GetOffsetNanosecondsFor("Asia/Tehran", Ns(u)) / minute}, the table {TehranCases.OffsetAt(u)}").ToList();
        var transitions = TehranCases.Transitions;
        for (var i = 0; i < transitions.Count; i++)
        {
            var at = Ns(transitions[i].At);
            BigInteger? next = i + 1 < transitions.Count ? Ns(transitions[i + 1].At) : null, previous = i > 0 ? Ns(transitions[i - 1].At) : null;
            if (zones.GetNextTransition("Asia/Tehran", at - 1) != at || zones.GetNextTransition("Asia/Tehran", at) != next
                || zones.GetPreviousTransition("Asia/Tehran", at + 1) != at || zones.GetPreviousTransition("Asia/Tehran", at) != previous)
                wrong.Add($"the transition at {transitions[i].At:O}");
        }
        foreach (var (tehran, at, kind) in TehranCases.Walls)
        {
            var possible = zones.GetPossibleInstantsFor("Iran", tehran.Year, tehran.Month, tehran.Day, tehran.Hour, tehran.Minute, tehran.Second, 0, 0, 0);
            if (possible.Length != kind switch { "skipped" => 0, "repeated" => 2, _ => 1 } || kind != "skipped" && possible[^1] != Ns(at))
                wrong.Add($"{tehran:yyyy-MM-ddTHH:mm:ss} ({kind}): [{string.Join(", ", possible)}], the cases {Ns(at)}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count}:\n" + string.Join("\n", wrong.Take(20)));
        Assert.Equal("Asia/Tehran", zones.GetDefaultTimeZone());
        Assert.Equal("Asia/Tehran", zones.GetPrimaryTimeZoneIdentifier("iran"));
        Assert.Equal("Iran", zones.CanonicalizeTimeZone("IRAN"));

        var engine = new ExpressionEngine();
        var vars = new Dictionary<string, JsonNode?>
        {
            ["walls"] = new JsonArray(TehranCases.Walls.Select(w => (JsonNode?)w.Tehran.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)).ToArray()),
            ["instants"] = new JsonArray(TehranCases.Instants.Select(x => (JsonNode?)new DateTimeOffset(x.At).ToUnixTimeMilliseconds()).ToArray()),
        };
        var instants = engine.Evaluate("walls.map(w => Temporal.PlainDateTime.from(w).toZonedDateTime('Asia/Tehran', { disambiguation: 'later' }).epochMilliseconds)",
            vars, ExpressionEngine.Limits.Script)!.AsArray();
        var times = engine.Evaluate("instants.map(ms => Temporal.Instant.fromEpochMilliseconds(ms).toZonedDateTimeISO(Temporal.Now.timeZoneId()).toPlainDateTime().toString())",
            vars, ExpressionEngine.Limits.Script)!.AsArray();
        wrong = TehranCases.Walls.Select((w, i) => (w, ms: (long)instants[i]!.GetValue<double>()))
            .Where(x => x.ms != new DateTimeOffset(x.w.At).ToUnixTimeMilliseconds())
            .Select(x => $"{x.w.Tehran:yyyy-MM-ddTHH:mm:ss} ({x.w.Kind}): {DateTimeOffset.FromUnixTimeMilliseconds(x.ms):O}, the cases {x.w.At:O}")
            .Concat(TehranCases.Instants.Select((x, i) => (x, time: times[i]!.GetValue<string>()))
                .Where(x => x.time != x.x.Tehran.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture))
                .Select(x => $"{x.x.At:O}: {x.time}, the cases {x.x.Tehran:yyyy-MM-ddTHH:mm:ss}")).ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count}:\n" + string.Join("\n", wrong.Take(20)));
        Assert.Equal("Asia/Tehran", engine.Evaluate("Temporal.Now.timeZoneId()", vars)!.GetValue<string>());
    }

    /// <summary>A date or time written without a zone is Tehran's wall clock, one with a zone the instant it names — never
    /// read through the operating system's zone.</summary>
    [Fact]
    public void TextsAndValuesWithoutAZoneAreTehranTime()
    {
        Assert.True(Raval.Modules.Bpm.Calendar.TimerSpec.TryParseDate("2026-03-21 08:00+03:30", out var a));
        Assert.Equal(new DateTime(2026, 3, 21, 4, 30, 0, DateTimeKind.Utc), a);
        Assert.True(Raval.Modules.Bpm.Calendar.TimerSpec.TryParseDate("2026-03-21T08:00:00Z", out var b));
        Assert.Equal(new DateTime(2026, 3, 21, 8, 0, 0, DateTimeKind.Utc), b);
        Assert.True(Raval.Modules.Bpm.Calendar.TimerSpec.TryParseDate("1979-07-01 08:00", out var c));
        Assert.Equal(new DateTime(1979, 7, 1, 3, 30, 0, DateTimeKind.Utc), c); // +04:30 that summer
        Assert.Equal(new DateTime(2026, 3, 21, 4, 30, 0, DateTimeKind.Utc), TehranClock.Instant(new DateTime(2026, 3, 21, 8, 0, 0)));
        Assert.Equal(new DateTime(2026, 3, 21, 8, 0, 0, DateTimeKind.Utc), TehranClock.Instant(new DateTime(2026, 3, 21, 8, 0, 0, DateTimeKind.Utc)));
        var local = new DateTimeOffset(2026, 3, 21, 8, 0, 0, TimeSpan.FromHours(1)).LocalDateTime;
        Assert.Equal(new DateTime(2026, 3, 21, 7, 0, 0, DateTimeKind.Utc), TehranClock.Instant(local));
    }

    [Fact]
    public void TheClockIsTheTableAtEveryInstant()
    {
        var wrong = TehranCases.Grid(3).Where(u => (Jalali.ToTehran(u) - u).TotalMinutes != TehranCases.OffsetAt(u))
            .Select(u => $"{u:O}: {(Jalali.ToTehran(u) - u).TotalMinutes} minutes, the table {TehranCases.OffsetAt(u)}").ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} instants:\n" + string.Join("\n", wrong.Take(20)));
    }

    [Fact]
    public void TheCalendarReadsTheCasesDates()
    {
        foreach (var ((y, m, d), g) in TehranCases.Dates)
        {
            var start = Jalali.ToUtc(y, m, d);
            Assert.True(Jalali.ToTehran(start).Date == g, $"{Show((y, m, d))}: {Jalali.ToTehran(start):yyyy-MM-dd}, the cases {g:yyyy-MM-dd}");
            Assert.Equal((y, m, d), Jalali.Parts(Jalali.FromTehran(g.AddHours(12))));
            Assert.Equal(Show((y, m, d)), Jalali.Format(start));
            Assert.True(y > 1600 || Jalali.TryParse($"{y}/{m}/{d}", out var parsed) && parsed == start, Show((y, m, d)));
        }
        foreach (var (y, m, d) in TehranCases.NoSuchDays)
        {
            Assert.False(Jalali.TryParse(Show((y, m, d)), out _), Show((y, m, d)));
            Assert.Throws<ArgumentOutOfRangeException>(() => Jalali.ToUtc(y, m, d));
        }
    }

    [Fact]
    public void LeapYearsAndMonthLengthsAreTheCases()
    {
        var leap = TehranCases.LeapYears;
        var wrong = Enumerable.Range(1200, 501).Where(y => Jalali.IsLeap(y) != leap.Contains(y) || Jalali.DaysInMonth(y, 12) != (leap.Contains(y) ? 30 : 29))
            .Select(y => $"{y}: {(Jalali.IsLeap(y) ? "leap" : "common")}, Esfand {Jalali.DaysInMonth(y, 12)} days; the cases {(leap.Contains(y) ? "leap" : "common")}").ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.All(Enumerable.Range(1, 11), m => Assert.Equal(m <= 6 ? 31 : 30, Jalali.DaysInMonth(1403, m)));
    }

    /// <summary>The arithmetic holds together over every year a DateTime holds: day after day, each Gregorian day is the
    /// Jalali day after the one before, converts back to itself, and a year has 30 days in Esfand exactly when it is leap.</summary>
    [Fact]
    public void TheCalendarIsOneDayAfterAnotherFromYear1To9377()
    {
        var day = Jalali.ToGregorian(Jalali.MinYear, 1, 1);
        var (y, m, d) = (Jalali.MinYear, 1, 1);
        var last = Jalali.ToGregorian(Jalali.MaxYear, 12, Jalali.DaysInMonth(Jalali.MaxYear, 12));
        var days = 0;
        for (; day <= last; day = day.AddDays(1), days++)
        {
            var j = Jalali.ToJalali(day);
            if (j != (y, m, d)) Assert.Fail($"{day:yyyy-MM-dd}: {j}, after the day before {(y, m, d)}");
            if (Jalali.ToGregorian(y, m, d) != day) Assert.Fail($"{y}/{m}/{d}: {Jalali.ToGregorian(y, m, d):yyyy-MM-dd}, not {day:yyyy-MM-dd}");
            if (d < Jalali.DaysInMonth(y, m)) d++;
            else if (m < 12) (m, d) = (m + 1, 1);
            else (y, m, d) = (y + 1, 1, 1);
        }
        Assert.Equal((Jalali.MaxYear + 1, 1, 1), (y, m, d));
        Assert.Equal(Enumerable.Range(Jalali.MinYear, Jalali.MaxYear).Sum(x => Jalali.IsLeap(x) ? 366 : 365), days);
        Assert.Equal(new DateTime(622, 3, 21), Jalali.ToGregorian(1, 1, 1));
        Assert.Equal(Jalali.MaxYear + 1, Jalali.ToJalali(DateTime.MaxValue).Year);
        Assert.Throws<ArgumentOutOfRangeException>(() => Jalali.ToGregorian(0, 12, 29));
        Assert.Throws<ArgumentOutOfRangeException>(() => Jalali.ToGregorian(Jalali.MaxYear + 1, 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Jalali.DaysInMonth(1404, 13));
        Assert.Throws<ArgumentOutOfRangeException>(() => Jalali.IsLeap(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Jalali.ToUtc(1404, 1, 1, 24));
        Assert.False(Jalali.IsValid(1404, 0, 1));
        Assert.False(Jalali.IsValid(1404, 1, 0));
    }

    /// <summary>Whole months and years keep the wall-clock time and clamp the day to a shorter month.</summary>
    [Fact]
    public void MonthsAndYearsClampTheDay()
    {
        DateTime J(int y, int m, int d, int h = 0) => Jalali.ToGregorian(y, m, d).AddHours(h);
        Assert.Equal(J(1404, 7, 30, 9), Jalali.AddMonths(J(1404, 6, 31, 9), 1));
        Assert.Equal(J(1404, 12, 29), Jalali.AddMonths(J(1403, 12, 30), 12));
        Assert.Equal(J(1404, 12, 29), Jalali.AddYears(J(1403, 12, 30), 1));
        Assert.Equal(J(1408, 12, 30), Jalali.AddYears(J(1403, 12, 30), 5));
        Assert.Equal(J(1403, 12, 30, 23), Jalali.AddMonths(J(1404, 1, 31, 23), -1));
        Assert.Equal(J(1502, 12, 30), Jalali.AddMonths(J(1502, 11, 30), 1)); // .NET's PersianCalendar: 1502 has no 30 Esfand
        Assert.Equal(J(1503, 12, 29), Jalali.AddYears(J(1502, 12, 30), 1));
        var utc = DateTime.SpecifyKind(J(1404, 2, 31, 8), DateTimeKind.Utc);
        Assert.Equal(DateTimeKind.Utc, Jalali.AddMonths(utc, 1).Kind);
    }

    /// <summary>Every day 1200/01/01 … 1700/12/29 (and 1700/12/30) converts both ways as SQL and the browser convert it.</summary>
    [Fact]
    public void EveryDayFrom1200To1700ConvertsAsTheCasesSay()
    {
        var wrong = new List<string>();
        foreach (var (j, g) in TehranCases.EveryDay())
        {
            DateTime? day = null;
            try { day = Jalali.ToTehran(Jalali.ToUtc(j.Y, j.M, j.D)).Date; } catch (ArgumentOutOfRangeException) { }
            var back = Jalali.Parts(Jalali.FromTehran(g.AddHours(12)));
            if (day != g || back != j) wrong.Add($"{Show(j)} = {g:yyyy-MM-dd}: to Gregorian {(day is { } x ? x.ToString("yyyy-MM-dd") : "no such day")}, from Gregorian {Show(back)}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} days:\n" + string.Join("\n", wrong.Take(20)));
    }

    /// <summary>The comparison with PostgreSQL's Asia/Tehran forgives a database only the corrections it predates, each
    /// across its whole window and with the offset before it: older data with a correction undone at one instant, with
    /// another offset, or with any other difference is still wrong.</summary>
    [Fact]
    public void AnOlderIanaReleaseDiffersOnlyAcrossTheCorrectionsItLacks()
    {
        var grid = TehranCases.Grid(3);
        var c = TehranCases.IanaCorrections.Single(x => x.Release == "2026d");
        bool Inside(DateTime at) => at >= c.From && at < c.To;
        var inside = grid.Where(Inside).ToList();
        Assert.True(inside.Count > 2);
        List<(DateTime At, int Offset)> Data(Func<DateTime, int> offset) => grid.Select(at => (at, offset(at))).ToList();
        int Table(DateTime at) => TehranCases.OffsetAt(at);
        int Oldest(DateTime at) => TehranCases.IanaCorrections.Where(x => at >= x.From && at < x.To).Select(x => (int?)x.Before).FirstOrDefault() ?? Table(at);

        var (wrong, lacking) = TehranCases.IanaDifferences(Data(Table));
        Assert.Empty(wrong);
        Assert.Empty(lacking);

        (wrong, lacking) = TehranCases.IanaDifferences(Data(Oldest));
        Assert.Empty(wrong);
        Assert.Equal(new[] { "2025b", "2026d" }, lacking);

        (wrong, lacking) = TehranCases.IanaDifferences(Data(at => at == inside[1] ? c.Before : Table(at)));
        Assert.NotEmpty(wrong);
        Assert.Empty(lacking);

        (wrong, _) = TehranCases.IanaDifferences(Data(at => Inside(at) ? c.Before + 1 : Table(at)));
        Assert.NotEmpty(wrong);

        var elsewhere = new DateTime(2000, 6, 1, 0, 0, 0, DateTimeKind.Utc);
        (wrong, lacking) = TehranCases.IanaDifferences(Data(at => at == elsewhere ? Table(at) + 60 : Inside(at) ? c.Before : Table(at)));
        Assert.Equal(new[] { "2026d" }, lacking);
        Assert.Equal($"{elsewhere:O}: IANA {Table(elsewhere) + 60}, the table {Table(elsewhere)}", Assert.Single(wrong));
    }
}

/// <summary>SQL reads the same clock and calendar: tehran-cases.json, the server's own conversions and PostgreSQL's IANA
/// Asia/Tehran (which the test database has on every platform: PostgreSQL ships its own on Windows).</summary>
public class TehranTimeSqlTests(TestDb fx, Xunit.Abstractions.ITestOutputHelper output) : IClassFixture<TestDb>
{
    [DbFact]
    public async Task SqlGivesTheCasesInstantsTheirTehranTime()
    {
        var instants = TehranCases.Instants;
        await using var c = await fx.Db.OpenAsync();
        var got = (await c.QueryAsync<(DateTime At, DateTime Tehran)>(
            "select t, core.tehran_time(t) from unnest(@at::timestamptz[]) t", new { at = instants.Select(x => x.At).ToArray() })).ToList();
        var wrong = instants.Zip(got).Where(p => p.Second.Tehran != p.First.Tehran)
            .Select(p => $"{p.First.At:O}: {p.Second.Tehran:yyyy-MM-ddTHH:mm:ss}, the cases {p.First.Tehran:yyyy-MM-ddTHH:mm:ss}").ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Take(20)));
    }

    /// <summary>The embedded clock against PostgreSQL's own Asia/Tehran (IANA, offsets rounded to whole minutes) every three
    /// hours from 1900 to 2040 and a minute and a second around every transition: the table, the server's clock and SQL's.
    /// A database whose time zone data predates one of IANA's corrections to Tehran's past (<see cref="TehranCases.IanaCorrections"/>)
    /// may give the offset before it across that correction's whole window, and nowhere else.</summary>
    [DbFact]
    public async Task TheClockIsPostgresIanaTehranInWholeMinutes()
    {
        var grid = TehranCases.Grid(3);
        await using var c = await fx.Db.OpenAsync();
        var rows = (await c.QueryAsync<(DateTime At, int Iana, DateTime Sql)>("""
            select t, round(extract(epoch from (t at time zone 'Asia/Tehran') - (t at time zone 'UTC')) / 60)::int, core.tehran_time(t)
            from unnest(@at::timestamptz[]) t
            """, new { at = grid.ToArray() }, commandTimeout: 300)).ToList();
        Assert.Equal(grid.Count, rows.Count);
        var wrong = new List<string>();
        foreach (var (at, _, sql) in rows)
        {
            var table = TehranCases.OffsetAt(at);
            var server = (Jalali.ToTehran(at) - at).TotalMinutes;
            var inSql = (sql - DateTime.SpecifyKind(at, DateTimeKind.Unspecified)).TotalMinutes;
            if (server != table || inSql != table) wrong.Add($"{at:O}: the table {table}, the server {server}, SQL {inSql}");
        }
        var (iana, lacking) = TehranCases.IanaDifferences(rows.Select(r => (r.At, r.Iana)).ToList());
        wrong.AddRange(iana);
        if (lacking.Count > 0)
            output.WriteLine($"PostgreSQL's Asia/Tehran predates IANA's {string.Join(", ", lacking)}: the table follows the newer data there.");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {rows.Count} instants:\n" + string.Join("\n", wrong.Take(20)));
    }

    /// <summary>A Tehran wall-clock time reads in SQL (core.tehran_instant) as tehran-cases.json and the server read it: a
    /// time the clocks skipped with the offset before the change, one they repeated with the offset after it.</summary>
    [DbFact]
    public async Task SqlReadsWallClockTimesAsTheCasesSay()
    {
        var walls = TehranCases.Walls;
        await using var c = await fx.Db.OpenAsync();
        var got = (await c.QueryAsync<DateTime>("select core.tehran_instant(w) from unnest(@w::timestamp[]) with ordinality u(w, i) order by i",
            new { w = walls.Select(x => x.Tehran).ToArray() })).ToList();
        Assert.Equal(walls.Count, got.Count);
        var wrong = walls.Zip(got).Where(p => p.Second != p.First.At)
            .Select(p => $"{p.First.Tehran:yyyy-MM-ddTHH:mm:ss} ({p.First.Kind}): {p.Second:O}, the cases {p.First.At:O}").ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Take(20)));
    }

    /// <summary>Every Gregorian day of the Jalali years 1200–1700 converts in SQL (core.g2j, core.jalali_ymd, core.jalali_date
    /// at 09:00 UTC — between 12:26 and 14:00 in Tehran — and back with core.j2g) as tehran-cases.json and the server
    /// (<see cref="Jalali.Parts"/>) convert it; a day the calendar does not have is none in SQL either.</summary>
    [DbFact]
    public async Task SqlConvertsEveryDayFrom1200To1700AsTheServer()
    {
        var days = TehranCases.EveryDay().ToList();
        await using var c = await fx.Db.OpenAsync();
        var sql = (await c.QueryAsync<(DateTime Day, int Y, int M, int D, int Ymd, string Key)>("""
            select d, j.jy, j.jm, j.jd, core.jalali_ymd(d::date), core.jalali_date((d::date + time '09:00') at time zone 'UTC')
            from generate_series(@first::timestamp, @last::timestamp, interval '1 day') d,
                 core.g2j(extract(year from d)::int, extract(month from d)::int, extract(day from d)::int) j
            order by d
            """, new { first = days[0].Gregorian, last = days[^1].Gregorian }, commandTimeout: 300)).ToList();
        var back = (await c.QueryAsync<DateTime?>("select core.j2g(y, m, d) from unnest(@y::int[], @m::int[], @d::int[]) with ordinality u(y, m, d, i) order by i",
            new { y = days.Select(x => x.Jalali.Y).ToArray(), m = days.Select(x => x.Jalali.M).ToArray(), d = days.Select(x => x.Jalali.D).ToArray() },
            commandTimeout: 300)).ToList();
        Assert.Equal(days.Count, sql.Count);
        Assert.Equal(days.Count, back.Count);
        var wrong = new List<string>();
        for (var i = 0; i < days.Count; i++)
        {
            var (j, g) = days[i];
            var server = Jalali.Parts(Jalali.FromTehran(g.AddHours(12)));
            var key = $"{j.Y:0000}-{j.M:00}-{j.D:00}";
            if (sql[i].Day != g || (sql[i].Y, sql[i].M, sql[i].D) != j || sql[i].Ymd != j.Y * 10000 + j.M * 100 + j.D || sql[i].Key != key || back[i] != g || server != j)
                wrong.Add($"{g:yyyy-MM-dd}: the cases {key}, SQL {sql[i].Y}/{sql[i].M}/{sql[i].D} ({sql[i].Ymd}, {sql[i].Key}, back {back[i]:yyyy-MM-dd}), the server {server.Year}/{server.Month}/{server.Day}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} days:\n" + string.Join("\n", wrong.Take(20)));
        foreach (var (y, m, d) in TehranCases.NoSuchDays)
            Assert.Null(await c.QuerySingleAsync<DateTime?>("select core.j2g(@y, @m, @d)", new { y, m, d }));
    }

    /// <summary>Every bucket of reports (<see cref="Buckets.Sql"/>: day, week, month, quarter, year, hour, weekday, month of
    /// the year) gives in SQL the key the server's clock and calendar give (<see cref="Buckets.KeyOf"/>) every seven hours
    /// from 1900 to 2040 — every hour of the day on every day of the week — and around every transition.</summary>
    [DbFact]
    public async Task SqlBucketsAreTheServersAtEveryInstant()
    {
        static string Server(string bucket, DateTime at) => bucket switch
        {
            "hour" => Jalali.ToTehran(at).Hour.ToString(CultureInfo.InvariantCulture),
            "weekday" => Periods.WeekdayIndex(Jalali.ToTehran(at)).ToString(CultureInfo.InvariantCulture),
            "month_of_year" => Jalali.Parts(at).Month.ToString(CultureInfo.InvariantCulture),
            _ => Buckets.KeyOf(bucket, at),
        };
        var grid = TehranCases.Grid(7);
        await using var c = await fx.Db.OpenAsync();
        var got = (await c.QueryAsync<string>(
            $"select concat_ws('|', {string.Join(", ", Buckets.All.Select(b => Buckets.Sql(b, "t")))}) from unnest(@at::timestamptz[]) with ordinality u(t, i) order by i",
            new { at = grid.ToArray() }, commandTimeout: 300)).ToList();
        Assert.Equal(grid.Count, got.Count);
        var wrong = new List<string>();
        for (var i = 0; i < grid.Count; i++)
            if (string.Join("|", Buckets.All.Select(b => Server(b, grid[i]))) is var server && got[i] != server)
                wrong.Add($"{grid[i]:O}: SQL {got[i]}, the server {server}");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {grid.Count} instants ({string.Join("|", Buckets.All)}):\n" + string.Join("\n", wrong.Take(20)));
    }

    /// <summary>A form's date-only value (rpt.ts) is its day's Tehran midnight on the one clock, every day from 1900 to 2040
    /// as the server reads it (<see cref="TehranClock.FromTehran"/>): +03:26 before 1314, and a day whose midnight the clocks
    /// skipped (every first day of summer time) starts at the change.</summary>
    [DbFact]
    public async Task AFormsDateIsItsTehranMidnight()
    {
        var days = new List<DateTime>();
        for (var d = new DateTime(1900, 1, 1); d.Year < 2041; d = d.AddDays(1)) days.Add(d);
        await using var c = await fx.Db.OpenAsync();
        var got = (await c.QueryAsync<DateTime>("select rpt.ts(d) from unnest(@d::text[]) with ordinality u(d, i) order by i",
            new { d = days.Select(x => x.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray() }, commandTimeout: 300)).ToList();
        Assert.Equal(days.Count, got.Count);
        var wrong = days.Zip(got).Where(p => p.Second != TehranClock.FromTehran(p.First))
            .Select(p => $"{p.First:yyyy-MM-dd}: {p.Second:O}, the server {TehranClock.FromTehran(p.First):O}").ToList();
        Assert.True(wrong.Count == 0, $"{wrong.Count} days:\n" + string.Join("\n", wrong.Take(20)));
        Assert.Equal(new DateTime(1930, 6, 13, 20, 34, 0), got[days.IndexOf(new DateTime(1930, 6, 14))]);
        Assert.Equal(new DateTime(1978, 3, 24, 20, 0, 0), got[days.IndexOf(new DateTime(1978, 3, 25))]); // Tehran's 01:00
        Assert.Equal(new DateTime(2021, 3, 21, 20, 30, 0), got[days.IndexOf(new DateTime(2021, 3, 22))]);
    }

    /// <summary>Nothing in SQL reads a named zone any more. The clock, the calendar and the keys of reports are immutable for
    /// real, and the keys are inlined into the queries that call them — no function call a row but the calendar's
    /// arithmetic (core.jalali_ymd), which is what keeps buckets over millions of rows fast; at -infinity and infinity the
    /// clock keeps the instant and the keys are none (a report never fails on such a value).</summary>
    [DbFact]
    public async Task SqlReadsNoZoneAndItsClockIsImmutableAndInlined()
    {
        await using var c = await fx.Db.OpenAsync();
        var zones = (await c.QueryAsync<string>("""
            select p.oid::regprocedure::text from pg_proc p join pg_namespace n on n.oid = p.pronamespace
            where n.nspname not in ('pg_catalog', 'information_schema') and p.prosrc ~* 'asia/|''iran'''
            """)).ToList();
        Assert.True(zones.Count == 0, "functions that read a named zone: " + string.Join(", ", zones));

        var volatility = (await c.QueryAsync<(string Name, string Volatility)>("""
            select p.oid::regprocedure::text, p.provolatile::text from pg_proc p join pg_namespace n on n.oid = p.pronamespace
            where (n.nspname = 'core' and p.proname in ('tehran_offset', 'tehran_time', 'tehran_instant', 'jalali_ymd', 'jalali_day', 'j2g',
                                                        'g2j', 'jalali_parts', 'jalali_year', 'jalali_month', 'jalali_date', 'jalali_quarter'))
               or (n.nspname = 'rpt' and p.proname in ('jalali_week', 'weekday', 'hour', 'jalali_month_no'))
            """)).ToList();
        Assert.Equal(16, volatility.Count);
        Assert.All(volatility, f => Assert.True(f.Volatility == "i", f.Name + " is not immutable"));

        var plan = string.Join("\n", await c.QueryAsync<string>("""
            explain verbose
            select core.tehran_time(t), core.tehran_instant(w), core.jalali_date(t), core.jalali_month(t), core.jalali_year(t),
                   rpt.jalali_week(t), rpt.weekday(t), rpt.hour(t), rpt.jalali_month_no(t)
            from unnest(array[now()], array[localtimestamp]) u(t, w)
            """));
        foreach (var f in new[] { "tehran_offset", "tehran_time", "tehran_instant", "jalali_day", "jalali_date", "jalali_month", "jalali_year", "jalali_week", "weekday", "hour", "jalali_month_no" })
            Assert.False(plan.Contains(f + "("), $"{f} is not inlined:\n{plan}");
        Assert.Contains("jalali_ymd(", plan);
        Assert.Contains("width_bucket(", plan);

        var edges = await c.QuerySingleAsync<string?[]>("""
            select array[core.tehran_time('infinity')::text, core.tehran_time('-infinity')::text, core.tehran_instant('infinity')::text,
                         core.jalali_date('infinity'), rpt.jalali_week('-infinity'), core.jalali_month('-infinity'), core.jalali_quarter('infinity'),
                         core.jalali_year('infinity')::text, rpt.hour('infinity')::text, rpt.weekday('-infinity')::text, rpt.jalali_month_no('infinity')::text]
            """);
        Assert.Equal(new string?[] { "infinity", "-infinity", "infinity", null, null, null, null, null, null, null, null }, edges);
    }
}

/// <summary>Tests that read the operating system's zones, or change where it finds them: never in parallel with others.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SystemZones
{
    public const string Name = "system time zones";
}

[Collection(SystemZones.Name)]
public class TehranSystemZoneTests
{
    /// <summary>Where .NET's own Asia/Tehran is IANA's (Linux, macOS), it is the table: a minute and a second around every
    /// transition and every three hours from 1900 to 2040 (whole minutes: .NET reads +03:25:44 as +03:26 too).</summary>
    [Fact]
    public void DotNetsIanaTehranIsTheTable()
    {
        if (!TimeZoneInfo.TryFindSystemTimeZoneById("Asia/Tehran", out var zone) || !zone.HasIanaId || OperatingSystem.IsWindows()) return;
        var wrong = TehranCases.Grid(3).Where(u => zone.GetUtcOffset(u).TotalMinutes != TehranCases.OffsetAt(u))
            .Select(u => $"{u:O}: .NET {zone.GetUtcOffset(u)}, the table {TehranCases.OffsetAt(u)} minutes").ToList();
        Assert.True(wrong.Count == 0, string.Join("\n", wrong.Take(20)));
    }

    /// <summary>
    /// A server whose operating system keeps another Tehran — Windows' «Iran Standard Time» has none of Tehran's history
    /// before its first daylight-saving entry, and an air-gapped server not patched since 1401 still puts the clocks forward
    /// every summer — reads the same clock as everywhere else: Raval reads no zone data of the operating system. Simulated on
    /// Unix with such a zone in a zone directory of its own (TZDIR) and a fresh copy of the server's assembly, whose clock
    /// starts up there.
    /// </summary>
    [Fact]
    public void AnotherTehranOfTheOperatingSystemChangesNothing()
    {
        if (OperatingSystem.IsWindows()) return; // Windows reads its registry: there the real «Iran Standard Time» makes the point
        var dir = Directory.CreateTempSubdirectory("raval-tz-");
        var tzdir = Environment.GetEnvironmentVariable("TZDIR");
        AssemblyLoadContext? alc = null;
        try
        {
            Directory.CreateDirectory(Path.Combine(dir.FullName, "Asia"));
            System.IO.File.WriteAllBytes(Path.Combine(dir.FullName, "Asia", "Tehran"), WindowsLikeTehran());
            Environment.SetEnvironmentVariable("TZDIR", dir.FullName);
            TimeZoneInfo.ClearCachedData();
            // the simulation holds: the operating system's Tehran is now an hour ahead in the summer of 1402
            Assert.Equal(TimeSpan.FromMinutes(270), TimeZoneInfo.FindSystemTimeZoneById("Asia/Tehran").GetUtcOffset(new DateTime(2023, 7, 1, 0, 0, 0, DateTimeKind.Utc)));

            alc = new AssemblyLoadContext("windows-like-tehran", isCollectible: true);
            var jalali = alc.LoadFromAssemblyPath(typeof(Jalali).Assembly.Location).GetType(typeof(Jalali).FullName!)!;
            var toTehran = jalali.GetMethod(nameof(Jalali.ToTehran), [typeof(DateTime)])!;
            var fromTehran = jalali.GetMethod(nameof(Jalali.FromTehran), [typeof(DateTime)])!;
            var wrong = TehranCases.Instants.Where(x => (DateTime)toTehran.Invoke(null, [x.At])! != x.Tehran)
                .Select(x => $"{x.At:O}: {(DateTime)toTehran.Invoke(null, [x.At])!:yyyy-MM-ddTHH:mm:ss}, the cases {x.Tehran:yyyy-MM-ddTHH:mm:ss}")
                .Concat(TehranCases.Walls.Where(x => (DateTime)fromTehran.Invoke(null, [x.Tehran])! != x.At)
                    .Select(x => $"{x.Tehran:yyyy-MM-ddTHH:mm:ss}: {(DateTime)fromTehran.Invoke(null, [x.Tehran])!:O}, the cases {x.At:O}")).ToList();
            Assert.True(wrong.Count == 0, $"{wrong.Count} cases:\n" + string.Join("\n", wrong.Take(20)));

            // nor Jint's Temporal, whose own zones are the operating system's: Asia/Tehran and the default zone are the table
            var engine = new ExpressionEngine();
            var vars = new Dictionary<string, JsonNode?>();
            Assert.Equal("Asia/Tehran", engine.Evaluate("Temporal.Now.timeZoneId()", vars)!.GetValue<string>());
            Assert.Equal("+03:30", engine.Evaluate("Temporal.Instant.from('2023-07-01T00:00:00Z').toZonedDateTimeISO('Asia/Tehran').offset", vars)!.GetValue<string>());
            foreach (var (at, tehran) in new[] { ("1978-01-01T12:00:00Z", "1978-01-01T16:00:00+04:00"), ("1979-09-20T12:00:00Z", "1979-09-20T15:30:00+03:30") })
                Assert.Equal(tehran, engine.Evaluate($"Temporal.Instant.from('{at}').toZonedDateTimeISO(Temporal.Now.timeZoneId()).toString({{ timeZoneName: 'never' }})", vars)!.GetValue<string>());
        }
        finally
        {
            alc?.Unload();
            Environment.SetEnvironmentVariable("TZDIR", tzdir);
            TimeZoneInfo.ClearCachedData();
            dir.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Jint's Intl takes no zone provider: Intl.DateTimeFormat reads the operating system's zone (its default) and zone data,
    /// and a Persian locale's calendar is .NET's PersianCalendar. Expressions and scripts have no Intl, and the designers'
    /// check (SyntaxError, ScriptSyntaxError) refuses it and the toLocale…String calls given a locale or options; without
    /// them a Date's toLocale…String is Tehran's clock (the engine's zone) on any server.
    /// </summary>
    [Fact]
    public void IntlIsNotInExpressionsAndScripts()
    {
        var engine = new ExpressionEngine();
        var vars = new Dictionary<string, JsonNode?>();
        var tz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("TZ", "America/Los_Angeles");
                TimeZoneInfo.ClearCachedData();
            }
            Assert.Equal("undefined", engine.Evaluate("typeof Intl", vars)!.GetValue<string>());
            Assert.Throws<ExpressionException>(() => engine.Evaluate("new Intl.DateTimeFormat('en-US', { hour: '2-digit' }).format(new Date())", vars));
            Assert.Throws<ExpressionException>(() => engine.RunScript("return { zone: Intl.DateTimeFormat().resolvedOptions().timeZone };", new JsonObject()));
            Assert.Equal("8:15:00 AM", engine.Evaluate("new Date(Date.UTC(2026, 2, 21, 4, 45)).toLocaleTimeString()", vars)!.GetValue<string>());
            Assert.Equal("3/20/2026", engine.Evaluate("new Date(Date.UTC(2026, 2, 20, 20, 29)).toLocaleDateString()", vars)!.GetValue<string>());
        }
        finally
        {
            if (!OperatingSystem.IsWindows())
            {
                Environment.SetEnvironmentVariable("TZ", tz);
                TimeZoneInfo.ClearCachedData();
            }
        }
        foreach (var code in new[]
        {
            "new Intl.DateTimeFormat('fa-IR').format(new Date())", "Intl.DateTimeFormat().resolvedOptions().timeZone",
            "new Date().toLocaleString('en-US', { timeZone: 'Asia/Tehran' })", "new Date().toLocaleDateString('fa-IR')", "d.toLocaleTimeString([], { hour: '2-digit' })",
        })
        {
            Assert.Contains("Intl", engine.SyntaxError(code));
            Assert.Contains("Intl", engine.ScriptSyntaxError("var d = new Date();\nreturn { x: " + code + " };"));
        }
        foreach (var code in new[] { "jalali(now())", "vars.Intl", "({ Intl: 1 }).Intl", "new Date().toLocaleString()", "amount.toLocaleString" })
            Assert.Null(engine.SyntaxError(code));
        Assert.Null(engine.ScriptSyntaxError("var Intl = { n: 1 };\nreturn { n: Intl.n };"));
    }

    /// <summary>A server whose culture is fa-IR (Persian regional settings) — whose calendar is .NET's PersianCalendar, so that
    /// "yyyy-MM-dd" writes 1403-01-01 for 20 March 2024 — writes and reads the same days.</summary>
    [Fact]
    public void APersianCultureChangesNoDay()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fa-IR");
            Assert.IsType<PersianCalendar>(CultureInfo.CurrentCulture.Calendar); // the simulation holds
            var now = DateTime.UtcNow;
            var today = Jalali.ToTehran(now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var engine = new Raval.Core.Expressions.ExpressionEngine();
            var vars = new Dictionary<string, JsonNode?>();
            Assert.Equal(today, engine.Evaluate("today()", vars)!.GetValue<string>());
            Assert.Equal("2124-03-21", engine.Evaluate("addDays('2124-03-20', 1)", vars)!.GetValue<string>());
            Assert.Equal(today, new Raval.Core.Conditions.ConditionContext { UserId = Guid.NewGuid(), NowUtc = now }.Ref("env.today")!.GetValue<string>());
            Assert.Equal("1502/12/30 12:00", Jalali.Format(Jalali.ToUtc(1502, 12, 30, 12), withTime: true));
            Assert.True(Jalali.TryParse("1403/01/01", out var nowruz));
            Assert.Equal(new DateTime(2024, 3, 19, 20, 30, 0, DateTimeKind.Utc), nowruz);
        }
        finally
        {
            CultureInfo.CurrentCulture = culture;
        }
    }

    /// <summary>A TZif (version 1) Asia/Tehran as an unpatched Windows keeps it: +03:30, and +04:30 every summer of 1970–2037
    /// (from 1 Farvardin 24:00 to 30 Shahrivar 24:00, as the rule before 1401 had it) — no local mean time, no 1977–1978.</summary>
    private static byte[] WindowsLikeTehran()
    {
        var transitions = new List<(long At, byte Type)>();
        for (var y = 1970; y <= 2037; y++)
        {
            transitions.Add((new DateTimeOffset(y, 3, 21, 20, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds(), 1));
            transitions.Add((new DateTimeOffset(y, 9, 21, 19, 30, 0, TimeSpan.Zero).ToUnixTimeSeconds(), 0));
        }
        (int Offset, bool Dst, int Name)[] types = [(12600, false, 0), (16200, true, 6)];
        var names = Encoding.ASCII.GetBytes("+0330\0+0430\0");
        var file = new List<byte>();
        void Int(long v) { var b = new byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, checked((int)v)); file.AddRange(b); }
        file.AddRange(Encoding.ASCII.GetBytes("TZif"));
        file.Add(0); // version 1
        file.AddRange(new byte[15]);
        Int(0); Int(0); Int(0); Int(transitions.Count); Int(types.Length); Int(names.Length); // ut/local, std/wall, leap, times, types, chars
        foreach (var (at, _) in transitions) Int(at);
        foreach (var (_, type) in transitions) file.Add(type);
        foreach (var (offset, dst, name) in types) { Int(offset); file.Add(dst ? (byte)1 : (byte)0); file.Add((byte)name); }
        file.AddRange(names);
        return file.ToArray();
    }
}
