namespace Raval.Modules.Ai.Providers;

public enum BreakerState { Closed, Open, HalfOpen }

/// <summary>
/// Per target: after <see cref="FailureThreshold"/> provider failures in a row the circuit opens and calls go to the
/// next provider (or fail fast) instead of waiting for timeouts; after a cool-down (15 s, doubling up to 5 minutes
/// on repeated opens) one trial call is let through (half-open) and its result closes or re-opens the circuit. A target
/// whose provider is well but takes no more of its calls for now (a model's quota) rests instead (<see cref="Rest"/>).
/// </summary>
internal sealed class CircuitBreaker(TimeProvider time)
{
    private readonly object _gate = new();
    private BreakerState _state = BreakerState.Closed;
    private int _failures;
    private int _opens;
    private int _rests;
    private DateTimeOffset _openUntil;

    public int FailureThreshold { get; init; } = 3;
    public TimeSpan BaseOpen { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan MaxOpen { get; init; } = TimeSpan.FromMinutes(5);
    public string? LastError { get; private set; }
    public DateTimeOffset? LastFailureAt { get; private set; }
    /// <summary>Why the target rests, for the people who ask for it (null: it does not, or it failed).</summary>
    public string? RestMessage { get; private set; }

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
            _rests = 0;
            RestMessage = null;
        }
    }

    /// <summary>
    /// The provider takes no more calls for this target for now (the quota of its day or minute is used up): none is sent
    /// before <paramref name="until"/>, or, when the provider did not say, before a pause that doubles each time in a row
    /// (30 seconds to half an hour). Not a failure: nothing counts toward the threshold.
    /// </summary>
    public void Rest(DateTimeOffset? until, string message, string? error = null)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var end = until ?? now + TimeSpan.FromSeconds(Math.Min(1800, 30 * Math.Pow(2, Math.Min(10, _rests))));
            _rests++;
            LastError = error ?? message;
            LastFailureAt = now;
            // of two answers to calls made at once the longer rest holds (the day's quota after a minute's)
            if (_state == BreakerState.Open && _openUntil > end) return;
            _openUntil = end;
            _state = BreakerState.Open;
            _failures = 0;
            RestMessage = message;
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
        RestMessage = null;
    }

    public void Reset() => Success();
}
