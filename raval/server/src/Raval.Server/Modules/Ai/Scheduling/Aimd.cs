namespace Raval.Modules.Ai.Scheduling;

/// <summary>Timing of one finished model call (for the adaptive limit and the metrics).</summary>
internal sealed record ExecSample(TimeSpan FirstToken, TimeSpan Total, int PromptTokens, int OutputTokens);

internal sealed record AimdPolicy(int TargetFirstTokenMs = 8000, double MinTokensPerSecond = 2, double Decrease = 0.75, int CooldownSeconds = 5);

/// <summary>
/// Adaptive concurrency below the configured slots (additive increase, multiplicative decrease). A call counts as
/// "slow" when its first token came later than the target and much later than the uncontended first-token time
/// for the same prompt size (learned from calls that ran alone), or when generation crawled below the minimum
/// speed. Slow calls while several ran together shrink the limit by a quarter (at most once per cooldown); healthy
/// calls while work is waiting grow it by one slot per round of calls.
/// <para>
/// A provider's own "overloaded" answer (HTTP 429) is not a latency sample: it says the calls running plus one are too
/// many. It cuts the limit to the calls still running (at least one) every time — the cooldown never swallows it — and
/// holds the limit there for the provider's Retry-After (at least the cooldown, up to a minute): no growth and no idle
/// reset meanwhile. When nothing else ran on the provider, even one call is too many: the target takes no call until
/// the Retry-After is over, and then one call probes it (the limit grows back from one as calls are answered). The
/// refusals of calls that were already on their way when an overload began are that one overload; a call sent after it
/// and refused again doubles the pauses (the provider's capacity really is lower: probe less often), and only a minute
/// without a 429 lets an idle target go back to its configured slots.
/// </para>
/// </summary>
internal sealed class AimdLimiter
{
    private readonly object _gate = new();
    private double _limit;
    private int _capacity;
    private DateTimeOffset _lastDecrease = DateTimeOffset.MinValue;
    private DateTimeOffset _holdUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _closedUntil = DateTimeOffset.MinValue;
    /// <summary>When the overload now going on began (its first 429): calls sent before it were refused together with it.</summary>
    private DateTimeOffset _overloadSince = DateTimeOffset.MinValue;
    /// <summary>Until when a new 429 counts as the provider still refusing (the streak goes on) and an idle target keeps its cut.</summary>
    private DateTimeOffset _overloadMemory = DateTimeOffset.MinValue;
    private int _overloadStreak;
    private double _msPerPromptToken;
    private bool _hasBaseline;

    /// <summary>Until when a provider's 429 keeps the limit where it cut it.</summary>
    public DateTimeOffset HeldUntil { get { lock (_gate) return _holdUntil; } }

    /// <summary>Until when no call may be sent at all: the provider refused one while nothing else ran on it.</summary>
    public DateTimeOffset ClosedUntil { get { lock (_gate) return _closedUntil; } }

    public AimdLimiter(int capacity)
    {
        _capacity = Math.Max(1, capacity);
        _limit = _capacity;
    }

    public int Capacity { get { lock (_gate) return _capacity; } }
    /// <summary>Calls allowed to run at once now (1 … capacity).</summary>
    public int Limit { get { lock (_gate) return Math.Clamp((int)Math.Floor(_limit + 1e-9), 1, _capacity); } }
    public double RawLimit { get { lock (_gate) return _limit; } }
    public double? BaselineMsPerPromptToken { get { lock (_gate) return _hasBaseline ? _msPerPromptToken : null; } }

    public void SetCapacity(int capacity)
    {
        lock (_gate)
        {
            capacity = Math.Max(1, capacity);
            if (capacity == _capacity) return;
            _limit = capacity > _capacity ? Math.Min(capacity, _limit + (capacity - _capacity)) : Math.Min(_limit, capacity);
            _capacity = capacity;
        }
    }

    /// <summary>Back to the configured slots (an idle target), unless a provider's 429 still holds the limit or came
    /// less than a minute ago (an idle target is no sign that the provider takes more again: calls probe it from one).</summary>
    public void Reset(DateTimeOffset now) { lock (_gate) if (now >= _holdUntil && now >= _overloadMemory) _limit = _capacity; }

    /// <returns>True when the limit changed.</returns>
    public bool OnSample(ExecSample s, int runningAtStart, bool workWaiting, DateTimeOffset now, AimdPolicy p)
    {
        lock (_gate)
        {
            var ttft = s.FirstToken.TotalMilliseconds;
            var prompt = Math.Max(1, s.PromptTokens);
            if (runningAtStart <= 1)
            {
                var perToken = ttft / prompt;
                _msPerPromptToken = _hasBaseline ? _msPerPromptToken * 0.8 + perToken * 0.2 : perToken;
                _hasBaseline = true;
            }
            var genMs = (s.Total - s.FirstToken).TotalMilliseconds;
            var speed = s.OutputTokens > 2 && genMs > 0 ? (s.OutputTokens - 1) * 1000.0 / genMs : double.NaN;
            var slowFirst = ttft > p.TargetFirstTokenMs && (!_hasBaseline || ttft > 3 * _msPerPromptToken * prompt + 500);
            var slowGen = !double.IsNaN(speed) && speed < p.MinTokensPerSecond;
            if (slowFirst || slowGen)
            {
                if (runningAtStart < 2 || now - _lastDecrease < TimeSpan.FromSeconds(p.CooldownSeconds)) return false;
                var before = _limit;
                _limit = Math.Max(1, Math.Floor(_limit * p.Decrease));
                _lastDecrease = now;
                return _limit != before;
            }
            if (workWaiting && _limit < _capacity && now >= _holdUntil)
            {
                _limit = Math.Min(_capacity, _limit + 1.0 / Math.Max(1, _limit));
                return true;
            }
            return false;
        }
    }

    /// <summary>A call answered on a target without latency samples: additive increase back towards the slots after
    /// "overloaded" answers cut the limit, while work is waiting (not while a provider's 429 holds it).</summary>
    public void OnSuccess(bool workWaiting, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (workWaiting && _limit < _capacity && now >= _holdUntil) _limit = Math.Min(_capacity, _limit + 1.0 / Math.Max(1, _limit));
        }
    }

    /// <summary>The provider itself said it is overloaded (HTTP 429) to a call sent at <paramref name="startedAt"/> (null:
    /// unknown, counted as sent after any earlier 429), while <paramref name="running"/> other calls ran on it: the limit
    /// drops to those (at least one) and stays there for the Retry-After; with none running the target takes no call at
    /// all until then.</summary>
    public void OnOverload(DateTimeOffset now, AimdPolicy p, int running = int.MaxValue, TimeSpan? retryAfter = null, DateTimeOffset? startedAt = null)
    {
        lock (_gate)
        {
            var pause = Math.Max(p.CooldownSeconds, retryAfter?.TotalSeconds ?? 0);
            // a call already on its way when this overload began is refused with it (a burst of 429s for the calls that ran
            // at the spike is one overload); one sent after it and refused again means the provider still takes less
            if (startedAt is not { } sent || sent > _overloadSince)
            {
                _overloadStreak = now < _overloadMemory ? _overloadStreak + 1 : 1;
                _overloadSince = now;
            }
            var memory = now + TimeSpan.FromSeconds(Math.Max(60, 4 * pause));
            if (memory > _overloadMemory) _overloadMemory = memory;
            if (now - _lastDecrease >= TimeSpan.FromSeconds(p.CooldownSeconds)) _limit = Math.Max(1, Math.Floor(_limit * p.Decrease));
            _limit = Math.Min(_limit, Math.Max(1, running));
            _lastDecrease = now;
            // repeated refusals probe less often: the hold doubles up to a minute
            var factor = Math.Pow(2, Math.Min(6, _overloadStreak - 1));
            var hold = now + TimeSpan.FromSeconds(Math.Min(60, pause * factor));
            if (hold > _holdUntil) _holdUntil = hold;
            // nothing else ran: the provider takes no call now, not even one — handing the freed slot to the next waiting call
            // would send the whole queue into the refusal one call after another. Closed for the provider's Retry-After (else
            // 1, 2, 4 … s, as the refused call waits itself), then one call probes it
            if (running <= 0)
            {
                var wait = retryAfter is { } asked && asked > TimeSpan.Zero ? asked.TotalSeconds : 1;
                var closed = now + TimeSpan.FromSeconds(Math.Min(60, wait * factor));
                if (closed > _closedUntil) _closedUntil = closed;
            }
        }
    }
}
