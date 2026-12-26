namespace Raval.Modules.Ai.Providers;

public enum BreakerState { Closed, Open, HalfOpen }

/// <summary>
/// Per target: after <see cref="FailureThreshold"/> provider failures in a row the circuit opens and calls go to the
/// next provider (or fail fast) instead of waiting for timeouts; after a cool-down (15 s, doubling up to 5 minutes
/// on repeated opens) one trial call is let through (half-open) and its result closes or re-opens the circuit.
/// </summary>
internal sealed class CircuitBreaker(TimeProvider time)
{
    private readonly object _gate = new();
    private BreakerState _state = BreakerState.Closed;
    private int _failures;
    private int _opens;
    private DateTimeOffset _openUntil;

    public int FailureThreshold { get; init; } = 3;
    public TimeSpan BaseOpen { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan MaxOpen { get; init; } = TimeSpan.FromMinutes(5);
    public string? LastError { get; private set; }
    public DateTimeOffset? LastFailureAt { get; private set; }

    public BreakerState State
    {
        get
        {
            lock (_gate)
            {
                if (_state == BreakerState.Open && time.GetUtcNow() >= _openUntil) _state = BreakerState.HalfOpen;
                return _state;
            }
        }
    }

    public int RetryInSeconds
    {
        get { lock (_gate) return _state == BreakerState.Open ? Math.Max(0, (int)Math.Ceiling((_openUntil - time.GetUtcNow()).TotalSeconds)) : 0; }
    }

    public void Success()
    {
        lock (_gate)
        {
            _state = BreakerState.Closed;
            _failures = 0;
            _opens = 0;
        }
    }

    public void Failure(string? error = null)
    {
        lock (_gate)
        {
            LastError = error;
            LastFailureAt = time.GetUtcNow();
            if (_state == BreakerState.Open && time.GetUtcNow() >= _openUntil) _state = BreakerState.HalfOpen;
            if (_state == BreakerState.HalfOpen || ++_failures >= FailureThreshold) Trip();
        }
    }

    private void Trip()
    {
        _opens++;
        var seconds = Math.Min(MaxOpen.TotalSeconds, BaseOpen.TotalSeconds * Math.Pow(2, Math.Min(10, _opens - 1)));
        _openUntil = time.GetUtcNow() + TimeSpan.FromSeconds(seconds);
        _state = BreakerState.Open;
        _failures = 0;
    }

    public void Reset() => Success();
}
