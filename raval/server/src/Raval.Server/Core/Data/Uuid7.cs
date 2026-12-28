namespace Raval.Core.Data;

/// <summary>
/// Ids of new rows: UUID version 7 (RFC 9562) — the Unix time in milliseconds first — that keep the order in which this
/// process made them. <see cref="Guid.CreateVersion7()"/> leaves everything after the millisecond random, so two ids
/// made in one millisecond sort either way, and what is read back "order by id" or "order by created_at, id" came back
/// in an order left to chance: jobs queued together for the same moment (a task's deadline and the escalation tied to
/// it) ran in either order, and the entries one engine run writes into a case's history, or the notifications of one
/// transaction (all of them at one time), were listed in either order. Here the 12 bits after the millisecond count the
/// ids made in it (RFC 9562 §6.2, method 1); past 4096 in one millisecond, or when the clock steps back, an id takes
/// the next millisecond, so they only ever grow. The other 62 bits stay random. Use it for every id the server makes
/// (never <see cref="Guid.CreateVersion7()"/>, which <c>Uuid7Tests</c> refuses in the server's code).
/// </summary>
public static class Uuid7
{
    // the millisecond and the count of the last id made: (unix ms << 12) | count
    private static long _last;

    /// <summary>A new id, greater (as PostgreSQL and <see cref="Guid.CompareTo(Guid)"/> order them) than every id this
    /// process made before it.</summary>
    public static Guid New()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long last, next;
        do
        {
            last = Volatile.Read(ref _last);
            next = Next(last, now);
        }
        while (Interlocked.CompareExchange(ref _last, next, last) != last);
        Span<byte> b = stackalloc byte[16];
        Guid.NewGuid().TryWriteBytes(b, bigEndian: true, out _); // the random bits (version and variant are set below)
        var ms = next >> 12;
        for (var i = 0; i < 6; i++) b[i] = (byte)(ms >> (40 - 8 * i));
        b[6] = (byte)(0x70 | (int)((next >> 8) & 0x0F)); // version 7, then the count's high 4 bits
        b[7] = (byte)next;                              // the count's low 8 bits
        b[8] = (byte)(0x80 | (b[8] & 0x3F));             // variant 10
        return new Guid(b, bigEndian: true);
    }

    /// <summary>The millisecond and count of the id after <paramref name="last"/> at the time <paramref name="unixMs"/>: the
    /// first of that millisecond when the clock has moved past the last one, else the next count (a full count carries
    /// into the next millisecond).</summary>
    internal static long Next(long last, long unixMs) => Math.Max(unixMs << 12, last + 1);

    /// <summary>The millisecond (Unix time) an id was made in.</summary>
    public static long UnixMs(Guid id)
    {
        Span<byte> b = stackalloc byte[16];
        id.TryWriteBytes(b, bigEndian: true, out _);
        long ms = 0;
        for (var i = 0; i < 6; i++) ms = ms << 8 | b[i];
        return ms;
    }
}
