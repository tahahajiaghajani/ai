using System.Numerics;
using Jint.Native.Temporal;
using Raval.Core.Persian;

namespace Raval.Core.Expressions;

/// <summary>
/// Temporal's time zones in Jint (expressions and scripts): Asia/Tehran — also by its old name Iran — and the default zone
/// (<c>Temporal.Now</c>) are <see cref="TehranClock"/>'s embedded table, as Jint's Date objects (<see cref="Jalali.Tehran"/>),
/// never the operating system's zone data, which Jint's own provider reads; other zones stay Jint's.
/// </summary>
public sealed class TehranTimeZones(ITimeZoneProvider other) : ITimeZoneProvider
{
    public const string Tehran = "Asia/Tehran";

    public static readonly TehranTimeZones Instance = new(DefaultTimeZoneProvider.Instance);

    private const long NanosecondsPerMinute = 60_000_000_000;
    private static readonly BigInteger[] At =
        TehranClock.Transitions.Select(t => new BigInteger(t.At.Ticks - DateTime.UnixEpoch.Ticks) * 100).ToArray();
    private static readonly int[] Offsets = TehranClock.Transitions.Select(t => t.Offset).ToArray();
    private static readonly int[] EveryOffset = Offsets.Append(TehranClock.InitialOffset).Distinct().ToArray();

    private readonly Lazy<IReadOnlyCollection<string>> _available = new(() =>
        other.GetAvailableTimeZones() is var all && all.Contains(Tehran) ? all : [.. all, Tehran]);

    private static bool IsTehran(string id) =>
        id.Equals(Tehran, StringComparison.OrdinalIgnoreCase) || id.Equals("Iran", StringComparison.OrdinalIgnoreCase);

    /// <summary>Minutes Tehran is ahead of UTC at an instant (nanoseconds since the epoch): the table's.</summary>
    public static int OffsetMinutes(BigInteger epochNanoseconds)
    {
        var i = Array.BinarySearch(At, epochNanoseconds);
        if (i < 0) i = ~i - 1; // the last transition before the instant
        return i < 0 ? TehranClock.InitialOffset : Offsets[i];
    }

    public long GetOffsetNanosecondsFor(string timeZoneId, BigInteger epochNanoseconds) => IsTehran(timeZoneId)
        ? OffsetMinutes(epochNanoseconds) * NanosecondsPerMinute
        : other.GetOffsetNanosecondsFor(timeZoneId, epochNanoseconds);

    /// <summary>Every instant whose Tehran wall clock reads the given time, earliest first: none for a time the clocks
    /// skipped, two for one they repeated (Temporal's disambiguation chooses between them).</summary>
    public BigInteger[] GetPossibleInstantsFor(string timeZoneId, int year, int month, int day, int hour, int minute, int second,
        int millisecond, int microsecond, int nanosecond)
    {
        if (!IsTehran(timeZoneId))
            return other.GetPossibleInstantsFor(timeZoneId, year, month, day, hour, minute, second, millisecond, microsecond, nanosecond);
        var wall = ((BigInteger)DaysFromCivil(year, month, day) * 86_400 + hour * 3_600L + minute * 60L + second) * 1_000_000_000
            + millisecond * 1_000_000L + microsecond * 1_000L + nanosecond;
        return EveryOffset.Select(o => (Offset: o, At: wall - o * NanosecondsPerMinute))
            .Where(x => OffsetMinutes(x.At) == x.Offset).Select(x => x.At).Order().ToArray();
    }

    public BigInteger? GetNextTransition(string timeZoneId, BigInteger epochNanoseconds)
    {
        if (!IsTehran(timeZoneId)) return other.GetNextTransition(timeZoneId, epochNanoseconds);
        var i = Array.BinarySearch(At, epochNanoseconds);
        i = i < 0 ? ~i : i + 1; // the first transition after the instant
        return i < At.Length ? At[i] : null;
    }

    public BigInteger? GetPreviousTransition(string timeZoneId, BigInteger epochNanoseconds)
    {
        if (!IsTehran(timeZoneId)) return other.GetPreviousTransition(timeZoneId, epochNanoseconds);
        var i = Array.BinarySearch(At, epochNanoseconds);
        i = i < 0 ? ~i - 1 : i - 1; // the last transition before the instant
        return i >= 0 ? At[i] : null;
    }

    public bool IsValidTimeZone(string timeZoneId) => IsTehran(timeZoneId) || other.IsValidTimeZone(timeZoneId);

    public string? CanonicalizeTimeZone(string timeZoneId) => IsTehran(timeZoneId)
        ? timeZoneId.Equals("Iran", StringComparison.OrdinalIgnoreCase) ? "Iran" : Tehran
        : other.CanonicalizeTimeZone(timeZoneId);

    public IReadOnlyCollection<string> GetAvailableTimeZones() => _available.Value;

    public string GetDefaultTimeZone() => Tehran;

    public string? GetPrimaryTimeZoneIdentifier(string timeZoneId) =>
        IsTehran(timeZoneId) ? Tehran : other.GetPrimaryTimeZoneIdentifier(timeZoneId);

    /// <summary>Days since 1970-01-01 of a proleptic Gregorian date, for every year Temporal holds.</summary>
    private static long DaysFromCivil(long year, int month, int day)
    {
        year -= month <= 2 ? 1 : 0;
        var era = (year >= 0 ? year : year - 399) / 400;
        var yearOfEra = year - era * 400;
        var dayOfYear = (153 * (month > 2 ? month - 3 : month + 9) + 2) / 5 + day - 1;
        return era * 146_097 + yearOfEra * 365 + yearOfEra / 4 - yearOfEra / 100 + dayOfYear - 719_468;
    }
}
