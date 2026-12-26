namespace Raval.Modules.Admin;

/// <summary>
/// Watches the room left on the disk of a folder while a backup or a full export writes there, and stops the run once it
/// falls under <see cref="BackupService.MinFreeLeft"/>. The check before the run is an estimate
/// (<see cref="BackupService.DumpEstimate"/>: the newest dump scaled by the tables' growth, or a part of the tables' data),
/// and a dump larger than it — embeddings that hardly compress, a database whose shape changed, another program writing
/// to the disk meanwhile — must not fill the disk the database and the attachments are often on. The run's work takes
/// <see cref="Token"/>, cancelled when the room runs out (pg_dump is killed, a copy stops between files), asks
/// <see cref="Reserve"/> before each write of its own whose size it knows — a copied file, a package's entry, written at the
/// speed of the page cache, quicker than any round — and calls <see cref="Check"/> at the end of each write; the run then
/// fails with <see cref="Message"/> and takes away what it wrote. A disk whose room cannot be read is not watched.
/// </summary>
internal sealed class RoomWatch : IDisposable
{
    private readonly string folder;
    private readonly Func<string, (long Free, long Total)?> measure;
    private readonly CancellationTokenSource work;
    private readonly CancellationTokenSource life = new();
    private readonly Task rounds;
    private int ranOut;
    private int disposed;
    // Reserve's count: the free bytes it last read (null: the disk cannot be read), when, and what the run said it would
    // write since
    private readonly Lock gate = new();
    private long? known;
    private long measuredAt;
    private long since;

    /// <summary>What a write takes beyond its bytes (<see cref="Reserve"/>): its last cluster, an entry's headers.</summary>
    internal const long PerWrite = 64 << 10;

    /// <summary><see cref="Reserve"/> reads the disk again once the run said it wrote this much since it last did.</summary>
    internal const long ReadEvery = 256L << 20;

    /// <summary>… or once this long passed: other programs write to the disk too.</summary>
    internal static readonly TimeSpan ReadAfter = TimeSpan.FromSeconds(1);

    /// <param name="folder">the folder written to</param>
    /// <param name="measure">its disk's free and total bytes, or null when they cannot be read</param>
    /// <param name="message">what the run fails with once the room ran out</param>
    /// <param name="ct">the run's own token, which <see cref="Token"/> follows</param>
    public RoomWatch(string folder, Func<string, (long Free, long Total)?> measure, string message, CancellationToken ct)
    {
        this.folder = folder;
        this.measure = measure;
        Message = message;
        work = CancellationTokenSource.CreateLinkedTokenSource(ct);
        rounds = Task.Run(Rounds);
    }

    /// <summary>What the run fails with once the room ran out.</summary>
    public string Message { get; }

    /// <summary>The token of the run's writes: cancelled with the run's own, and when the room runs out.</summary>
    public CancellationToken Token => work.Token;

    /// <summary>Whether the room ran out: the run then fails with <see cref="Message"/>, whatever the cancellation said.</summary>
    public bool RanOut => Volatile.Read(ref ranOut) == 1;

    /// <summary>Measures now — at the end of a write — and throws <see cref="Message"/> once the room ran out.</summary>
    public void Check()
    {
        if (RanOut || Headroom() < 0) throw new InvalidOperationException(Message);
    }

    /// <summary>
    /// Before a write of <paramref name="bytes"/> the run makes itself — a file it copies, an entry of a package — stops the
    /// run, before a byte of it is written, when the room it would leave falls under the floor, and throws
    /// <see cref="Message"/>. A copy writes at the speed of the page cache, faster than the rounds can see it, and a large one
    /// takes its whole size at once. Between reads of the disk (<see cref="ReadEvery"/>, <see cref="ReadAfter"/>) it counts
    /// down what the run said it wrote; a stop is decided on a fresh read only.
    /// </summary>
    public void Reserve(long bytes)
    {
        if (RanOut) throw new InvalidOperationException(Message);
        var need = Math.Max(0, bytes) + PerWrite;
        lock (gate)
        {
            if (measuredAt == 0 || since >= ReadEvery || System.Diagnostics.Stopwatch.GetElapsedTime(measuredAt) >= ReadAfter
                || known is { } counted && counted - since - need < BackupService.MinFreeLeft)
            {
                known = Room()?.Free;
                measuredAt = System.Diagnostics.Stopwatch.GetTimestamp();
                since = 0;
            }
            if (known is { } free && free - since - need < BackupService.MinFreeLeft)
            {
                Stop();
                throw new InvalidOperationException(Message);
            }
            since += need;
        }
    }

    /// <summary>How long until the next round: the time the room left above the floor lasts at twice the speed the disk was
    /// seen to fill since the last round (<paramref name="bytesPerSecond"/>), and never at less than a gigabyte a second (a
    /// fast disk); five seconds at most and a fifth of a second at least. The run's own copies are asked before they begin
    /// (<see cref="Reserve"/>): the rounds are for pg_dump and for other programs writing to the disk.</summary>
    internal static TimeSpan Interval(long headroom, double bytesPerSecond = 0)
    {
        var perMillisecond = Math.Max(1 << 20, 2 * bytesPerSecond / 1000);
        return TimeSpan.FromMilliseconds(Math.Clamp(headroom / perMillisecond, 200, 5000));
    }

    private async Task Rounds()
    {
        try
        {
            long? last = null;
            var lastAt = System.Diagnostics.Stopwatch.GetTimestamp();
            while (!life.IsCancellationRequested)
            {
                var headroom = Headroom();
                if (headroom < 0) return;
                var now = System.Diagnostics.Stopwatch.GetTimestamp();
                var seconds = System.Diagnostics.Stopwatch.GetElapsedTime(lastAt, now).TotalSeconds;
                var speed = last is { } before && headroom is { } after && before > after && seconds > 0 ? (before - after) / seconds : 0;
                (last, lastAt) = (headroom, now);
                await Task.Delay(Interval(headroom ?? long.MaxValue, speed), life.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The free bytes above the floor, or null when the disk's room cannot be read; under the floor the writes are
    /// stopped.</summary>
    private long? Headroom()
    {
        if (Room() is not { } r) return null;
        var headroom = r.Free - BackupService.MinFreeLeft;
        if (headroom < 0) Stop();
        return headroom;
    }

    /// <summary>The disk's free and total bytes, or null: a disk that cannot be measured is not watched, as the check before
    /// the run does not check it.</summary>
    private (long Free, long Total)? Room()
    {
        try { return measure(folder); }
        catch (Exception) { return null; }
    }

    /// <summary>The room ran out: the run's writes are stopped (<see cref="Token"/>).</summary>
    private void Stop()
    {
        if (Interlocked.Exchange(ref ranOut, 1) == 0)
            try { work.Cancel(); }
            catch (ObjectDisposedException) { }
    }

    /// <summary>Ends the rounds (the writes are done); <see cref="RanOut"/> still answers.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1) return;
        life.Cancel();
        try { rounds.Wait(TimeSpan.FromSeconds(10)); }
        catch (AggregateException) { }
        life.Dispose();
        work.Dispose();
    }
}
