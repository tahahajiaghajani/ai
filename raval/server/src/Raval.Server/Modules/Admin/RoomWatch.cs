namespace Raval.Modules.Admin;

/// <summary>
/// Watches the room left on the disk of a folder while a backup or a full export writes there, and stops the run once it
/// falls under <see cref="BackupService.MinFreeLeft"/>. The check before the run is an estimate
/// (<see cref="BackupService.DumpEstimate"/>: the newest dump scaled by the tables' growth, or a part of the tables' data),
/// and a dump larger than it — embeddings that hardly compress, a database whose shape changed, another program writing
/// to the disk meanwhile — must not fill the disk the database and the attachments are often on. The run's work takes
/// <see cref="Token"/>, cancelled when the room runs out (pg_dump is killed, a copy stops between files), and calls
/// <see cref="Check"/> at the end of each write, so a write quicker than the rounds is caught too; the run then fails with
/// <see cref="Message"/> and takes away what it wrote. A disk whose room cannot be read is not watched.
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

    /// <summary>How long until the next round: the room left above the floor at a gigabyte a second (a fast disk), five
    /// seconds at most and a fifth of a second at least.</summary>
    internal static TimeSpan Interval(long headroom) => TimeSpan.FromMilliseconds(Math.Clamp(headroom >> 20, 200, 5000));

    private async Task Rounds()
    {
        try
        {
            while (!life.IsCancellationRequested)
            {
                var headroom = Headroom();
                if (headroom < 0) return;
                await Task.Delay(Interval(headroom ?? long.MaxValue), life.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>The free bytes above the floor, or null when the disk's room cannot be read; under the floor the writes are
    /// stopped.</summary>
    private long? Headroom()
    {
        (long Free, long Total)? room;
        // a disk that cannot be measured is not watched, as the check before the run does not check it
        try { room = measure(folder); }
        catch (Exception) { room = null; }
        if (room is not { } r) return null;
        var headroom = r.Free - BackupService.MinFreeLeft;
        if (headroom < 0 && Interlocked.Exchange(ref ranOut, 1) == 0)
            try { work.Cancel(); }
            catch (ObjectDisposedException) { }
        return headroom;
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
