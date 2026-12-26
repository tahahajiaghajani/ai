using Raval.Core.Ai;

namespace Raval.Modules.Ai.Scheduling;

public sealed record ClassMetrics(AiPriority Priority, double WaitP50Ms, double WaitP95Ms, long Completed, long Rejected);

public sealed record MetricsSnapshot(
    double WaitP50Ms,
    double WaitP95Ms,
    double TokensPerSecond,
    double GenerationTokensPerSecond,
    long CompletedLastHour,
    long ErrorsLastHour,
    long TimeoutsLastHour,
    long CancelledLastHour,
    long RejectedLastHour,
    long TokensLastHour,
    long TotalCompleted,
    long TotalRejected,
    IReadOnlyList<ClassMetrics> Classes);

/// <summary>
/// Live numbers for the admin page: queue waits (p50/p95 over 15 minutes, per class), throughput (output tokens
/// per second over the last minute), generation speed and outcome counts over the last hour. In memory only —
/// the durable record is ai.usage.
/// </summary>
internal sealed class AiMetrics(TimeProvider time)
{
    private readonly object _gate = new();
    private readonly Queue<(DateTimeOffset At, int Class, double Ms)> _waits = new();
    private readonly Queue<(DateTimeOffset At, int Class, WorkOutcome Outcome, int Tokens, double Speed)> _done = new();
    private long _totalCompleted;
    private long _totalRejected;

    public void Waited(int cls, TimeSpan wait)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            _waits.Enqueue((now, cls, wait.TotalMilliseconds));
            Trim(now);
        }
    }

    public void Finished(WorkItem item)
    {
        var now = time.GetUtcNow();
        double speed = 0;
        if (item is { Kind: WorkKind.Chat, Outcome: WorkOutcome.Ok, TokensOut: > 2, FirstToken: { } ft })
        {
            var gen = item.RunTime - ft;
            if (gen.TotalSeconds > 0.05) speed = (item.TokensOut - 1) / gen.TotalSeconds;
        }
        lock (_gate)
        {
            _done.Enqueue((now, item.Class, item.Outcome, item.TokensIn + item.TokensOut, speed));
            if (item.Outcome == WorkOutcome.Rejected) _totalRejected++;
            else if (item.Outcome == WorkOutcome.Ok) _totalCompleted++;
            Trim(now);
        }
    }

    public void Rejected(AiCaller caller)
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            _done.Enqueue((now, Math.Clamp((int)caller.Priority, 0, 3), WorkOutcome.Rejected, 0, 0));
            _totalRejected++;
            Trim(now);
        }
    }

    private void Trim(DateTimeOffset now)
    {
        while (_waits.Count > 0 && (now - _waits.Peek().At > TimeSpan.FromMinutes(15) || _waits.Count > 20_000)) _waits.Dequeue();
        while (_done.Count > 0 && (now - _done.Peek().At > TimeSpan.FromHours(1) || _done.Count > 50_000)) _done.Dequeue();
    }

    public MetricsSnapshot Snapshot()
    {
        var now = time.GetUtcNow();
        lock (_gate)
        {
            Trim(now);
            var waits = _waits.ToArray();
            var done = _done.ToArray();
            var lastMinute = done.Where(d => now - d.At <= TimeSpan.FromMinutes(1)).ToArray();
            var speeds = done.Where(d => d.Speed > 0 && now - d.At <= TimeSpan.FromMinutes(15)).Select(d => d.Speed).ToArray();
            var classes = Enumerable.Range(0, 4).Select(c =>
            {
                var w = waits.Where(x => x.Class == c).Select(x => x.Ms).ToArray();
                return new ClassMetrics((AiPriority)c, Percentile(w, 0.5), Percentile(w, 0.95),
                    done.LongCount(d => d.Class == c && d.Outcome == WorkOutcome.Ok), done.LongCount(d => d.Class == c && d.Outcome == WorkOutcome.Rejected));
            }).ToList();
            var all = waits.Select(x => x.Ms).ToArray();
            return new MetricsSnapshot(
                Percentile(all, 0.5), Percentile(all, 0.95),
                Math.Round(lastMinute.Sum(d => (double)d.Tokens) / 60.0, 1),
                speeds.Length == 0 ? 0 : Math.Round(speeds.Average(), 1),
                done.LongCount(d => d.Outcome == WorkOutcome.Ok),
                done.LongCount(d => d.Outcome == WorkOutcome.Error),
                done.LongCount(d => d.Outcome == WorkOutcome.Timeout),
                done.LongCount(d => d.Outcome == WorkOutcome.Cancelled),
                done.LongCount(d => d.Outcome == WorkOutcome.Rejected),
                done.Sum(d => (long)d.Tokens),
                _totalCompleted, _totalRejected, classes);
        }
    }

    internal static double Percentile(double[] values, double p)
    {
        if (values.Length == 0) return 0;
        var sorted = values.OrderBy(v => v).ToArray();
        var rank = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        return Math.Round(sorted[lo] + (sorted[hi] - sorted[lo]) * (rank - lo), 1);
    }
}
