using Raval.Core.Ai;
using Raval.Core.Resources;

namespace Raval.Modules.Ai.Scheduling;

/// <summary>Runs a dispatched batch on a target (one call for chat/rerank, one or more merged calls for embeddings). It
/// streams text and stores each call's result (<c>SetResult</c>); it never ends what a caller waits for: the scheduler
/// does, once it ended and counted the call.</summary>
internal interface IWorkExecutor
{
    Task<ExecResult> Execute(SchedTarget target, IReadOnlyList<WorkItem> batch, CancellationToken ct);
}

internal enum ExecStatus { Ok, Fallback, Retry, Failed, Cancelled }

/// <summary>Ok: results stored (the scheduler delivers them when it ends the calls). Fallback: the provider failed — try
/// the next one. Retry: the provider is overloaded — queue again on the same target after a pause. Failed: a final error
/// for the caller. Cancelled: the batch token fired.</summary>
internal sealed record ExecResult(ExecStatus Status, Exception? Error = null, ExecSample? Sample = null)
{
    /// <summary>Retry: the pause the provider asked for (its Retry-After), when it named one.</summary>
    public TimeSpan? RetryAfter { get; init; }

    public static ExecResult Ok(ExecSample? sample = null) => new(ExecStatus.Ok, null, sample);
    public static ExecResult Fallback(Exception error) => new(ExecStatus.Fallback, error);
    public static ExecResult Retry(Exception error, TimeSpan? retryAfter = null) => new(ExecStatus.Retry, error) { RetryAfter = retryAfter };
    public static ExecResult Failed(Exception error) => new(ExecStatus.Failed, error);
    public static readonly ExecResult Cancelled = new(ExecStatus.Cancelled);
}

internal sealed record SchedulerPolicy
{
    public int ReservedInteractiveSlots { get; init; } = 1;
    public int PerUserConcurrency { get; init; } = 2;
    /// <summary>Calls of one system feature running at once (0 = no limit; classes and admission still apply).</summary>
    public int SystemConcurrency { get; init; }
    public int MaxQueue { get; init; } = 200;
    public int MaxQueuePerUser { get; init; } = 20;
    public int MaxInteractiveWaitSeconds { get; init; } = 120;
    public int AgingSeconds { get; init; } = 60;
    /// <summary>Token credit per deficit round-robin turn.</summary>
    public long Quantum { get; init; } = 2048;
    public int EmbedBatchSize { get; init; } = 32;
    public bool Adaptive { get; init; } = true;
    public AimdPolicy Aimd { get; init; } = new();
    public int MaxAttempts { get; init; } = 6;

    /// <summary>Once bulk work was admitted it keeps running this long (our own inference keeps the CPU busy, so
    /// the "idle machine" test would otherwise stop it after every call).</summary>
    public static readonly TimeSpan BulkLatch = TimeSpan.FromSeconds(60);

    public static SchedulerPolicy From(AiSettings s) => new()
    {
        ReservedInteractiveSlots = Math.Max(0, s.ReservedInteractiveSlots),
        PerUserConcurrency = Math.Max(1, s.PerUserConcurrency),
        MaxQueue = Math.Max(1, s.MaxQueue),
        MaxQueuePerUser = Math.Max(1, s.MaxQueuePerUser),
        MaxInteractiveWaitSeconds = Math.Max(0, s.MaxInteractiveWaitSeconds),
        AgingSeconds = Math.Max(1, s.AgingSeconds),
        EmbedBatchSize = Math.Clamp(s.EmbedBatchSize, 1, 512),
        Adaptive = s.AdaptiveConcurrency,
        Aimd = new AimdPolicy(Math.Max(100, s.TargetFirstTokenMs), Math.Max(0, s.MinTokensPerSecond)),
    };
}

public sealed record TargetSnapshot(
    string Id, string ProviderId, string Provider, string Role, string? Model, string State, string? Message,
    int Capacity, int Limit, int Reserved, int Running, int[] RunningByClass, int[] Waiting,
    double AvgServiceSeconds, long Completed, long Failed, bool External, int Group);

public sealed record ItemSnapshot(
    long Id, string Target, string State, AiPriority Priority, string Feature, Guid? UserId, WorkKind Kind,
    double WaitSeconds, double? RunSeconds, int Position, int Eta, string? QueueState, int Attempts);

public sealed record SchedulerSnapshot(
    Pressure Pressure, bool BulkAllowed, int Waiting, int Running, int[] WaitingByClass, int[] RunningByClass,
    IReadOnlyList<TargetSnapshot> Targets, IReadOnlyList<ItemSnapshot> Items);

/// <summary>
/// The AI scheduler. Every call waits in the queue of its target (a provider's model with its own slots) and is
/// dispatched when a slot is free:
/// <list type="bullet">
/// <item>priority classes Interactive &gt; Standard &gt; Background &gt; Bulk with aging — each class adds
/// <c>AgingSeconds</c> to its virtual start time, so a long wait eventually outranks a fresh call of a higher class;</item>
/// <item>deficit round-robin fair share between people inside a class (token-weighted), a per-person running limit;</item>
/// <item>slots reserved for Interactive (at least one when the model has two or more);</item>
/// <item>admission from memory pressure (High: Background waits; Critical: only Interactive; Bulk only when the
/// governor allows bulk work), an adaptive concurrency limit (AIMD) below the configured slots;</item>
/// <item>a bounded queue per model (busy with a jittered Retry-After) with fair admission when full — the newest call of
/// a lower class, or of whoever holds clearly more places and recent answers than the newcomer, makes room — deadlines,
/// cancellation that removes a waiting call or aborts a running one, fallback to the next provider, merged embedding
/// batches, and queue position/ETA pushed to waiters.</item>
/// </list>
/// All state is guarded by one lock; executors run outside it.
/// </summary>
internal sealed class AiScheduler : IDisposable
{
    private readonly object _gate = new();
    private readonly List<SchedTarget> _targets = [];
    private readonly Dictionary<string, SchedTarget> _byId = new(StringComparer.Ordinal);
    /// <summary>Targets removed (provider deleted or disabled, model gone) while calls still ran on them: those calls run
    /// and count until they end, and a target that comes back meanwhile is the same one, its slots still taken by them.</summary>
    private readonly Dictionary<string, SchedTarget> _retired = new(StringComparer.Ordinal);
    /// <summary>Running calls of each flow (person or system feature), per priority class.</summary>
    private readonly Dictionary<string, int[]> _runningByFlow = new(StringComparer.Ordinal);
    /// <summary>Waiting calls a person asked for (<see cref="WorkItem.Personal"/>): their queue limit.</summary>
    private readonly Dictionary<string, int> _waitingByFlow = new(StringComparer.Ordinal);
    private readonly Dictionary<long, WorkItem> _items = new();
    private readonly IWorkExecutor _executor;
    private readonly IAiResources _resources;
    private readonly AiMetrics _metrics;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private SchedulerPolicy _policy = new();
    private DateTimeOffset _bulkLatchUntil = DateTimeOffset.MinValue;
    private int _waiting;
    private long _seq;
    private bool _disposed;

    public AiScheduler(IWorkExecutor executor, IAiResources resources, AiMetrics metrics, TimeProvider time, ILogger<AiScheduler> log)
    {
        _executor = executor;
        _resources = resources;
        _metrics = metrics;
        _time = time;
        _log = log;
    }

    public SchedulerPolicy Policy
    {
        get { lock (_gate) return _policy; }
        set { lock (_gate) _policy = value; }
    }

    /// <summary>Applies the policy <paramref name="latest"/> computes, under the scheduler's lock: of changes handed over at
    /// the same time the newest one stays (one computed before another was applied never replaces it).</summary>
    public void SetPolicy(Func<SchedulerPolicy> latest)
    {
        lock (_gate) _policy = latest();
    }

    public int Waiting { get { lock (_gate) return _waiting; } }
    /// <summary>Calls running (one per batch), also on targets removed while they ran: a call counts until it ends.</summary>
    public int Running { get { lock (_gate) return RunningNow(); } }

    private int RunningNow() => _targets.Sum(t => t.Running) + _retired.Values.Sum(t => t.Running);

    /// <summary>Calls of a person running right now, and the calls they asked for waiting (system work under their name is not counted).</summary>
    public (int Running, int Waiting) FlowCounts(string flow)
    {
        lock (_gate) return (_runningByFlow.TryGetValue(flow, out var r) ? r.Sum() : 0, _waitingByFlow.GetValueOrDefault(flow));
    }

    public SchedTarget? Target(string id)
    {
        lock (_gate) return _byId.GetValueOrDefault(id);
    }

    public IReadOnlyList<SchedTarget> Targets()
    {
        lock (_gate) return [.. _targets];
    }

    // ------------------------------------------------------------------------------------------------ targets

    /// <summary>Adds, updates and removes targets; calls waiting on a removed target move to their next candidate.</summary>
    public void SetTargets(IEnumerable<TargetSpec> specs) => SetTargets(() => specs);

    /// <summary>
    /// Adds, updates and removes targets to match the list <paramref name="latest"/> gives, read under the scheduler's lock:
    /// of changes handed over at the same time the newest list stays (one read before another was applied never replaces
    /// it). Calls waiting on a removed target move to their next candidate; calls running on it run on and count as running
    /// until they end, and if the target comes back meanwhile it is the same target, its slots still taken by them.
    /// </summary>
    public void SetTargets(Func<IEnumerable<TargetSpec>> latest)
    {
        var finished = new List<WorkItem>();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var wanted = latest().GroupBy(s => s.Id).Select(g => g.Last()).ToDictionary(s => s.Id, StringComparer.Ordinal);
            foreach (var spec in wanted.Values)
            {
                if (_byId.TryGetValue(spec.Id, out var t)) t.Update(spec);
                else
                {
                    if (_retired.Remove(spec.Id, out t)) t.Update(spec);
                    else t = new SchedTarget(spec);
                    _byId[spec.Id] = t;
                    _targets.Add(t);
                }
            }
            foreach (var t in _targets.Where(t => !wanted.ContainsKey(t.Id)).ToList())
            {
                t.Removed = true;
                _targets.Remove(t);
                _byId.Remove(t.Id);
                if (t.Running > 0) _retired[t.Id] = t;
                Drain(t, now, finished, "سرویس مدل حذف یا غیرفعال شد.");
            }
            _targets.Sort((a, b) => a.Spec.Group != b.Spec.Group ? a.Spec.Group.CompareTo(b.Spec.Group) : string.CompareOrdinal(a.Id, b.Id));
        }
        Notify(finished);
        Pump();
    }

    // ------------------------------------------------------------------------------------------------ enqueue

    /// <summary>Queues a call. Throws <see cref="AiUnavailableException"/> when no candidate can serve it and
    /// <see cref="AiBusyException"/> when the queue is full or an interactive call would wait too long.</summary>
    public void Enqueue(WorkItem item)
    {
        item.CallerToken.ThrowIfCancellationRequested();
        var wakes = new List<Action>(2);
        var evicted = new List<WorkItem>(1);
        Exception? refused = null;
        lock (_gate)
        {
            if (_disposed) throw new AiUnavailableException("سرویس هوش مصنوعی در حال توقف است.");
            var p = _policy;
            var now = _time.GetUtcNow();
            var (target, unavailable) = Choose(item);
            if (target is null) throw new AiUnavailableException(unavailable ?? "مدلی برای این کار در دسترس نیست؛ مدیر سامانه باید مدل را راه‌اندازی کند.");
            if (item.Personal && _waitingByFlow.GetValueOrDefault(item.Flow) >= p.MaxQueuePerUser)
                throw Busy(target, item, "درخواست‌های شما در صف هوش مصنوعی زیاد است؛ کمی بعد دوباره تلاش کنید.");
            if (!InTime(item, target, now))
                // the provider pauses for longer than the call waits: another takes it now, or its caller goes its other way
                target = Choose(item, t => InTime(item, t, now)).Target ?? throw Busy(target, item, Overloaded);
            // the preferred model starts loading now, also when this call goes to another model or is refused below:
            // nothing else wakes a model no call waits for, so a slow loader would otherwise never load
            if (target.Availability().State == TargetState.Unloaded && target.Spec.Wake is { } wakePreferred) wakes.Add(wakePreferred);
            // every model has its own queue (MaxQueue each): people waiting for the chat model never fill the room of an
            // idle embedding model; a full preferred model hands the call to a candidate with room
            if (target.Waiting >= p.MaxQueue && Choose(item, t => t.Waiting < p.MaxQueue && InTime(item, t, now)).Target is { } roomier) target = roomier;
            if (item.Priority == AiPriority.Interactive && p.MaxInteractiveWaitSeconds > 0)
            {
                var eta = EstimateIfAdded(target, item);
                if (eta > p.MaxInteractiveWaitSeconds)
                {
                    // a later candidate that answers in time (the normal chat model while the large one loads)
                    var quicker = Choose(item, t => t.Waiting < p.MaxQueue && InTime(item, t, now) && EstimateIfAdded(t, item) <= p.MaxInteractiveWaitSeconds).Target;
                    if (quicker is null) refused = Busy(target, item, "هوش مصنوعی اکنون بسیار شلوغ است؛ چند دقیقهٔ دیگر دوباره تلاش کنید.", eta);
                    else target = quicker;
                }
            }
            if (refused is null && target.Waiting >= p.MaxQueue)
            {
                // a full queue is not first come, first served: the newest call of whoever holds clearly more than the
                // newcomer (places waiting plus calls served lately) makes room — so people refused before, or arriving
                // late, are not locked out by those who resubmit at once or run several calls in parallel
                if (Victim(target, item, now) is { } victim)
                    Finish(victim, WorkOutcome.Rejected, Busy(target, victim, "صف هوش مصنوعی پر است؛ برای نوبت دیگران کمی بعد دوباره تلاش کنید."), now, evicted);
                else refused = Busy(target, item, "صف هوش مصنوعی پر است؛ کمی بعد دوباره تلاش کنید.");
            }
            if (refused is null)
            {
                item.EnqueuedAt = item.WaitingSince = now;
                item.DeadlineAt = item.Timeout > TimeSpan.Zero && item.Timeout != System.Threading.Timeout.InfiniteTimeSpan ? now + item.Timeout : DateTimeOffset.MaxValue;
                item.Target = target;
                item.State = WorkState.Waiting;
                AddWaiting(target, item, front: false);
                _items[item.Id] = item;
                if (target.Availability().State == TargetState.Unloaded && target.Spec.Wake is { } wakeTarget && !wakes.Contains(wakeTarget)) wakes.Add(wakeTarget);
            }
        }
        foreach (var w in wakes)
            try { w(); } catch (Exception e) { _log.LogWarning(e, "AI target wake-up failed"); }
        Notify(evicted);
        if (refused is not null) throw refused;
        // outside the lock: the callback may run at once when the token is already cancelled
        item.CancelRegistration = item.Token.Register(static s => { var (sch, it) = ((AiScheduler, WorkItem))s!; sch.OnCancelled(it); }, (this, item));
        if (item.Timeout > TimeSpan.Zero && item.Timeout != System.Threading.Timeout.InfiniteTimeSpan)
            item.Deadline = _time.CreateTimer(static s =>
            {
                var it = (WorkItem)s!;
                it.TimedOut = true;
                try { it.RunCts.Cancel(); } catch (ObjectDisposedException) { }
            }, item, item.Timeout, System.Threading.Timeout.InfiniteTimeSpan);
        Pump();
    }

    private AiBusyException Busy(SchedTarget target, WorkItem item, string message, int? eta = null)
    {
        var wait = eta ?? EstimateIfAdded(target, item);
        var retry = Math.Clamp(wait, 3, 600);
        // people refused together should not all come back in the same second (never sooner than the estimate)
        retry = Math.Min(600, retry + (int)Math.Round(retry * 0.3 * Random.Shared.NextDouble()));
        return new AiBusyException(retry, message) { Extra = new { retryAfter = retry, eta = wait } };
    }

    /// <summary>Calls each flow started lately on each target, halving every <see cref="ServedHalfLife"/>: who was served
    /// recently. The calls a person asked for and the system work under their name count apart (<see cref="Asked"/>).</summary>
    private readonly Dictionary<(string Target, string Flow, bool Asked), (double Value, DateTimeOffset At)> _served = new();
    private DateTimeOffset _servedPruned = DateTimeOffset.MinValue;
    internal static readonly TimeSpan ServedHalfLife = TimeSpan.FromMinutes(2);
    /// <summary>How much more a flow must hold than a newcomer's to give up its newest waiting call for it.</summary>
    internal const double FairShareMargin = 1.5;

    /// <summary>Classes of the calls a person asks for (Interactive, Standard); Background and Bulk are system work, also
    /// when it runs under a person's name (their uploads' embeddings and summaries, their cases' AI tasks).</summary>
    private static bool Asked(int cls) => cls <= (int)AiPriority.Standard;

    private double Served((string Target, string Flow, bool Asked) key, DateTimeOffset now) =>
        _served.TryGetValue(key, out var s) ? s.Value * Math.Pow(0.5, Math.Max(0, (now - s.At).TotalSeconds) / ServedHalfLife.TotalSeconds) : 0;

    /// <summary>What a flow holds of a target, among calls of the kind of class <paramref name="cls"/> (asked for, or system
    /// work): its calls of that kind waiting there plus those it was served there lately. A person's uploads being embedded,
    /// their documents summarised, their cases' AI tasks and their calls of other models never cost them their place.</summary>
    private double Holding(SchedTarget t, string flow, int cls, DateTimeOffset now)
    {
        var asked = Asked(cls);
        var waiting = 0;
        for (var c = 0; c < t.Queues.Length; c++)
            if (Asked(c) == asked) waiting += t.Queues[c].CountOf(flow);
        return waiting + Served((t.Id, flow, asked), now);
    }

    /// <summary>
    /// The call that makes room in a full queue for <paramref name="item"/>: the newest call of a lower class when there
    /// is one (system and asynchronous work give way to people waiting on screen), else the newest call of the flow of the
    /// same class that holds clearly more of this model than the newcomer's — at least two more places waiting or calls
    /// served lately (longest-queue drop, so a client that resubmits at once or runs several calls cannot keep the queue to
    /// itself, and people refused earlier get in ahead of those served again and again). Null: the newcomer is refused.
    /// <para>
    /// Aging still holds: of a lower class that may run now, the call that has waited longest is never dropped (aging brings
    /// it to the front, so the class keeps moving under a queue that stays full), nor is a call aging has already put ahead
    /// of the newcomer (it is served first anyway). A class held back by memory pressure or off-peak rules gives way.
    /// </para>
    /// </summary>
    private WorkItem? Victim(SchedTarget t, WorkItem item, DateTimeOffset now)
    {
        var pressure = _resources.Pressure;
        var bulk = _resources.BulkMayRun;
        // the newcomer's place in line: a class waits AgingSeconds more per class below Interactive (NextClass)
        var place = now + Aging(item.Class);
        for (var c = 3; c > item.Class; c--)
        {
            var q = t.Queues[c];
            if (q.Count == 0) continue;
            var moving = Admits(c, pressure, bulk, now);
            var head = moving ? q.Oldest() : null;
            WorkItem? lower = null;
            var most = double.MinValue;
            foreach (var f in q.Flows)
            {
                if (f.Items.Last?.Value is not { } newest || ReferenceEquals(newest, head)) continue;
                if (moving && newest.EnqueuedAt + Aging(c) <= place) continue;
                var h = Holding(t, f.Key, c, now);
                if (lower is null || h > most)
                {
                    most = h;
                    lower = newest;
                }
            }
            if (lower is not null) return lower;
        }
        ClassQueue.FlowQueue? victim = null;
        var threshold = Holding(t, item.Flow, item.Class, now) + FairShareMargin;
        foreach (var f in t.Queues[item.Class].Flows)
        {
            if (f.Key == item.Flow) continue;
            var h = Holding(t, f.Key, item.Class, now);
            if (h < threshold) continue;
            threshold = h;
            victim = f;
        }
        return victim?.Items.Last?.Value;
    }

    /// <summary>The usable candidate with the least load inside the most preferred provider group (that has a
    /// candidate <paramref name="accept"/> takes, when given).</summary>
    private (SchedTarget? Target, string? Unavailable) Choose(WorkItem item, Func<SchedTarget, bool>? accept = null)
    {
        SchedTarget? best = null;
        var bestGroup = int.MaxValue;
        double bestLoad = double.MaxValue;
        string? unavailable = null;
        var now = _time.GetUtcNow();
        foreach (var (id, group) in item.Candidates)
        {
            if (item.Tried.Contains(id) || !_byId.TryGetValue(id, out var t) || t.Removed) continue;
            if (best is not null && group > bestGroup) break;
            var a = t.Availability();
            if (a.State == TargetState.Unavailable)
            {
                unavailable ??= a.Message;
                continue;
            }
            if (accept is not null && !accept(t)) continue;
            var limit = Math.Max(1, t.Limiter.Limit);
            var load = (t.Waiting + t.Running) / (double)limit + (a.State == TargetState.Ready ? 0 : 1 + a.EtaSeconds / t.ServiceEstimate(item.Kind));
            // a target its provider closed after a 429 is like one still loading: another of the group takes the call
            if (t.Limiter.ClosedUntil > now) load += 1 + (t.Limiter.ClosedUntil - now).TotalSeconds / t.ServiceEstimate(item.Kind);
            if (best is null || load < bestLoad)
            {
                best = t;
                bestGroup = group;
                bestLoad = load;
            }
        }
        return (best, unavailable);
    }

    private void AddWaiting(SchedTarget t, WorkItem item, bool front)
    {
        t.Queues[item.Class].Add(item, front);
        _waiting++;
        if (item.Personal) _waitingByFlow[item.Flow] = _waitingByFlow.GetValueOrDefault(item.Flow) + 1;
    }

    private void RemoveWaiting(SchedTarget t, WorkItem item)
    {
        if (!t.Queues[item.Class].Remove(item)) return;
        TookWaiting(item);
    }

    private void TookWaiting(WorkItem item)
    {
        _waiting--;
        if (item.Personal) Dec(_waitingByFlow, item.Flow);
    }

    private static void Dec(Dictionary<string, int> d, string key)
    {
        var n = d.GetValueOrDefault(key) - 1;
        if (n <= 0) d.Remove(key); else d[key] = n;
    }

    // ------------------------------------------------------------------------------------------------ dispatch

    /// <summary>Dispatches every call that may start now and refreshes the queue position of the others.</summary>
    public void Pump()
    {
        var start = new List<(SchedTarget Target, List<WorkItem> Batch, int RunningAtStart)>();
        var wakes = new List<Action>();
        lock (_gate)
        {
            if (_disposed) return;
            var now = _time.GetUtcNow();
            var pressure = _resources.Pressure;
            var bulk = _resources.BulkMayRun;
            var ready = new List<(SchedTarget Target, int Limit)>();
            foreach (var t in _targets)
            {
                if (t.Waiting == 0) continue;
                var a = t.Availability();
                if (a.State == TargetState.Unloaded && t.Spec.Wake is { } w) wakes.Add(w);
                if (a.State != TargetState.Ready) continue;
                // the provider refused a call while nothing else ran on it: no call until its pause is over (then one probes)
                if (t.Limiter.ClosedUntil > now) continue;
                ready.Add((t, a.Probe ? Math.Min(1, t.Limiter.Limit) : t.Limiter.Limit));
            }
            // one call at a time, to the target whose next call has waited longest (aged by class): the models of one
            // provider sharing its concurrent requests take turns in arrival order, not the first-listed model every time.
            // Embeddings and rerank answer in milliseconds where a chat answer takes seconds: they count as having waited
            // one aging step longer, so a search's query embedding takes the next free slot instead of waiting for a
            // provider's whole chat queue (shortest job first, within the same class and the one below it)
            while (true)
            {
                SchedTarget? t = null;
                var limit = 0;
                var earliest = DateTimeOffset.MaxValue;
                foreach (var (candidate, candidateLimit) in ready)
                {
                    if (candidate.Running >= candidateLimit || !ProviderHasRoom(candidate.Spec)) continue;
                    var (cls, key) = NextClass(candidate, candidateLimit, now, pressure, bulk, null, rider: false);
                    if (cls >= 0 && candidate.Spec.Kind != WorkKind.Chat) key -= TimeSpan.FromSeconds(_policy.AgingSeconds);
                    if (cls < 0 || key >= earliest) continue;
                    t = candidate;
                    limit = candidateLimit;
                    earliest = key;
                }
                if (t is null) break;
                var leader = Pick(t, limit, now, pressure, bulk, null, rider: false);
                if (leader is null) break;
                var batch = new List<WorkItem> { leader };
                if (leader is EmbedWork first && t.Spec.BatchSize > 1)
                {
                    var texts = first.Texts.Count;
                    var max = Math.Min(t.Spec.BatchSize, _policy.EmbedBatchSize);
                    while (texts < max)
                    {
                        var room = max - texts;
                        var rider = Pick(t, limit, now, pressure, bulk,
                            i => i is EmbedWork e && e.Texts.Count <= room && (leader.Class > 1 || i.Class <= 1), rider: true);
                        if (rider is null) break;
                        batch.Add(rider);
                        texts += ((EmbedWork)rider).Texts.Count;
                    }
                }
                MarkRunning(t, batch, now, bulk);
                start.Add((t, batch, t.Running));
            }
            PushStatuses(now, pressure, bulk);
        }
        foreach (var w in wakes.Distinct())
            try { w(); } catch (Exception e) { _log.LogWarning(e, "AI target wake-up failed"); }
        foreach (var (t, batch, running) in start)
            _ = Task.Run(() => RunBatch(t, batch, running));
    }

    /// <summary>How much later than its enqueue time a call of this class is due to be served (priority with aging).</summary>
    private TimeSpan Aging(int cls) => TimeSpan.FromSeconds((double)cls * _policy.AgingSeconds);

    private bool Admits(int cls, Pressure pressure, bool bulk, DateTimeOffset now) =>
        cls == (int)AiPriority.Bulk
            ? pressure == Pressure.Normal && (bulk || now < _bulkLatchUntil)
            : Admission.Allows((AiPriority)cls, pressure, bulk);

    /// <summary>May the flow start one more call of class <paramref name="cls"/>? Only its running calls of that class
    /// or a higher one count: a person's own background work (document summaries under their name) never holds up
    /// what they wait for on screen, while their interactive calls do leave less room for their background work.</summary>
    private bool FlowEligible(string flow, int cls)
    {
        var running = 0;
        if (_runningByFlow.TryGetValue(flow, out var byClass))
            for (var c = 0; c <= cls; c++) running += byClass[c];
        if (flow.StartsWith("s:", StringComparison.Ordinal)) return _policy.SystemConcurrency <= 0 || running < _policy.SystemConcurrency;
        return running < _policy.PerUserConcurrency;
    }

    private void FlowStarted(WorkItem item)
    {
        if (!_runningByFlow.TryGetValue(item.Flow, out var byClass)) _runningByFlow[item.Flow] = byClass = new int[4];
        byClass[item.Class]++;
    }

    private void FlowEnded(WorkItem item)
    {
        if (!_runningByFlow.TryGetValue(item.Flow, out var byClass)) return;
        byClass[item.Class] = Math.Max(0, byClass[item.Class] - 1);
        if (byClass.All(n => n == 0)) _runningByFlow.Remove(item.Flow);
    }

    internal int Reserved(int limit) => limit >= 2 ? Math.Min(_policy.ReservedInteractiveSlots, limit - 1) : 0;

    /// <summary>Calls running on each provider that limits its concurrent requests over all its models (total, interactive).</summary>
    private readonly Dictionary<string, (int Total, int Interactive)> _providerRunning = new(StringComparer.Ordinal);

    private bool ProviderHasRoom(TargetSpec s) =>
        s.ProviderCapacity <= 0 || _providerRunning.GetValueOrDefault(s.ProviderId).Total < s.ProviderCapacity;

    /// <summary>Work that is not interactive keeps the provider's reserved slots free too (one GPU server shared by the
    /// chat and the embedding model: re-indexing never takes the slot a person at the assistant needs).</summary>
    private bool ProviderAdmitsNonInteractive(TargetSpec s)
    {
        if (s.ProviderCapacity <= 0) return true;
        var (total, interactive) = _providerRunning.GetValueOrDefault(s.ProviderId);
        return total - interactive < s.ProviderCapacity - Reserved(s.ProviderCapacity);
    }

    private void ProviderStarted(TargetSpec s, int cls, int delta)
    {
        if (s.ProviderCapacity <= 0 && !_providerRunning.ContainsKey(s.ProviderId)) return;
        var (total, interactive) = _providerRunning.GetValueOrDefault(s.ProviderId);
        total = Math.Max(0, total + delta);
        interactive = Math.Max(0, interactive + (cls == 0 ? delta : 0));
        if (total == 0) _providerRunning.Remove(s.ProviderId);
        else _providerRunning[s.ProviderId] = (total, interactive);
    }

    /// <summary>The class a free slot would serve next: the one whose oldest eligible call has the earliest aged start
    /// time (ties go to the higher class); -1 when none may start now.</summary>
    private (int Class, DateTimeOffset Key) NextClass(SchedTarget t, int limit, DateTimeOffset now, Pressure pressure, bool bulk, Func<WorkItem, bool>? filter, bool rider)
    {
        var nonInteractiveOk = rider || (t.Running - t.RunningByClass[0] < limit - Reserved(limit) && ProviderAdmitsNonInteractive(t.Spec));
        var due = Due(now, filter);
        var bestClass = -1;
        var bestKey = DateTimeOffset.MaxValue;
        for (var c = 0; c < 4; c++)
        {
            var q = t.Queues[c];
            if (q.Count == 0 || !Admits(c, pressure, bulk, now)) continue;
            if (c > 0 && !nonInteractiveOk) continue;
            var cls = c;
            var oldest = q.OldestEligible(f => FlowEligible(f, cls), due);
            if (oldest is null) continue;
            var key = oldest.Value + Aging(c);
            if (key < bestKey)
            {
                bestClass = c;
                bestKey = key;
            }
        }
        return (bestClass, bestKey);
    }

    /// <summary>A call pausing after an "overloaded" answer is not due yet.</summary>
    private static Func<WorkItem, bool> Due(DateTimeOffset now, Func<WorkItem, bool>? filter) =>
        filter is null ? i => i.NotBefore <= now : i => i.NotBefore <= now && filter(i);

    /// <summary>The next call for a free slot: the class of <see cref="NextClass"/>, then deficit round-robin between
    /// people inside that class.</summary>
    private WorkItem? Pick(SchedTarget t, int limit, DateTimeOffset now, Pressure pressure, bool bulk, Func<WorkItem, bool>? filter, bool rider)
    {
        var (bestClass, _) = NextClass(t, limit, now, pressure, bulk, filter, rider);
        return bestClass < 0 ? null : t.Queues[bestClass].Pick(f => FlowEligible(f, bestClass), _policy.Quantum, Due(now, filter));
    }

    private void MarkRunning(SchedTarget t, List<WorkItem> batch, DateTimeOffset now, bool bulk)
    {
        t.Running++;
        t.RunningByClass[batch[0].Class]++;
        ProviderStarted(t.Spec, batch[0].Class, +1);
        foreach (var item in batch)
        {
            TookWaiting(item);
            FlowStarted(item);
            item.State = WorkState.Running;
            item.Merged = batch.Count > 1;
            item.StartedAt = now;
            item.StartSeq = ++_seq;
            item.Attempts++;
            if (item.Attempts == 1)
            {
                var key = (t.Id, item.Flow, Asked(item.Class));
                _served[key] = (Served(key, now) + 1, now);
            }
            _metrics.Waited(item.Class, now - item.WaitingSince);
            if (item.Priority == AiPriority.Bulk && (bulk || (now < _bulkLatchUntil && _resources.ActiveRequests <= 2)))
                _bulkLatchUntil = now + SchedulerPolicy.BulkLatch;
            item.Push(new AiQueueStatus("running", 0, 0));
        }
    }

    private async Task RunBatch(SchedTarget t, List<WorkItem> batch, int runningAtStart)
    {
        var token = new BatchToken(batch);
        ExecResult r;
        try { r = await _executor.Execute(t, batch, token.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.Token.IsCancellationRequested) { r = ExecResult.Cancelled; }
        catch (Exception e)
        {
            _log.LogWarning(e, "AI executor failed on {Target}", t.Id);
            r = ExecResult.Failed(e);
        }
        finally { token.Dispose(); }
        Completed(t, batch, r, runningAtStart);
    }

    /// <summary>One token for a batch: cancelled only when every merged call was cancelled.</summary>
    private sealed class BatchToken : IDisposable
    {
        private readonly CancellationTokenSource? _cts;
        private readonly List<CancellationTokenRegistration> _regs = [];
        private int _remaining;

        public BatchToken(List<WorkItem> batch)
        {
            if (batch.Count == 1)
            {
                Token = batch[0].Token;
                return;
            }
            _cts = new CancellationTokenSource();
            _remaining = batch.Count;
            Token = _cts.Token;
            foreach (var i in batch)
                _regs.Add(i.Token.Register(() =>
                {
                    if (Interlocked.Decrement(ref _remaining) == 0)
                        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
                }));
        }

        public CancellationToken Token { get; }

        public void Dispose()
        {
            foreach (var r in _regs) r.Unregister();
            _cts?.Dispose();
        }
    }

    private void Completed(SchedTarget t, List<WorkItem> batch, ExecResult r, int runningAtStart)
    {
        var finished = new List<WorkItem>();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            t.Running = Math.Max(0, t.Running - 1);
            t.RunningByClass[batch[0].Class] = Math.Max(0, t.RunningByClass[batch[0].Class] - 1);
            ProviderStarted(t.Spec, batch[0].Class, -1);
            // the last call of a removed target ended (it is counted below, in this same step)
            if (t.Removed && t.Running == 0 && _retired.TryGetValue(t.Id, out var retired) && ReferenceEquals(retired, t)) _retired.Remove(t.Id);
            // calls that left a merged batch early (cancelled, timed out) were settled then: the late result is dropped
            foreach (var item in batch) if (!item.IsFinished) FlowEnded(item);
            switch (r.Status)
            {
                case ExecStatus.Ok:
                    t.Completed++;
                    if (batch[0].StartedAt is { } s0) t.ObserveService((now - s0).TotalSeconds);
                    if (r.Sample is { } sample && t.Spec.Adaptive && _policy.Adaptive)
                        t.Limiter.OnSample(sample, runningAtStart, t.Waiting > 0, now, _policy.Aimd);
                    // no latency-based limit here (embeddings, rerank, adaptive concurrency switched off), but "overloaded"
                    // answers still cut it: answered calls grow it back while work waits (idle, the tick resets it)
                    else t.Limiter.OnSuccess(t.Waiting > 0, now);
                    foreach (var item in batch)
                    {
                        if (item.HasResult) Finish(item, WorkOutcome.Ok, null, now, finished);
                        else if (item.Token.IsCancellationRequested) FinishCancelled(item, now, finished);
                        else Finish(item, WorkOutcome.Error, new AiUnavailableException("پاسخ مدل ناقص بود."), now, finished);
                    }
                    break;
                case ExecStatus.Retry:
                    // what still runs is all the provider takes now: no call goes into the slot it just refused (and with
                    // nothing running, none at all until its pause is over)
                    t.Limiter.OnOverload(now, _policy.Aimd, t.Running, r.RetryAfter, batch[0].StartedAt);
                    foreach (var item in batch) Requeue(item, t, now, finished, r.Error, r.RetryAfter);
                    Hurried(t, now, finished, r.Error);
                    break;
                case ExecStatus.Fallback:
                    t.Failed++;
                    foreach (var item in batch) Requeue(item, null, now, finished, r.Error);
                    break;
                case ExecStatus.Failed:
                    t.Failed++;
                    foreach (var item in batch)
                        if (item.Token.IsCancellationRequested) FinishCancelled(item, now, finished);
                        // (refused for what it asks: JSON would be asked for once more, and be refused again)
                        else if (AsksJson(item)) Finish(item, WorkOutcome.Error, AsCallerError(r.Error), now, finished);
                        else GiveUp(item, r.Error, now, finished);
                    break;
                default:
                    foreach (var item in batch) FinishCancelled(item, now, finished);
                    break;
            }
        }
        Notify(finished);
        Pump();
    }

    /// <summary>Back into a queue: the same target after a pause (provider overloaded) or the next candidate (provider failed).</summary>
    private void Requeue(WorkItem item, SchedTarget? same, DateTimeOffset now, List<WorkItem> finished, Exception? error, TimeSpan? retryAfter = null)
    {
        if (item.IsFinished) return;
        if (item.Token.IsCancellationRequested)
        {
            FinishCancelled(item, now, finished);
            return;
        }
        // an "overloaded" answer is a pause, not a failed attempt (the call's deadline ends a long one): only real
        // failures use up MaxAttempts, and the overloads have a high bound of their own
        var failures = item.Attempts - item.Overloads - (same is not null ? 1 : 0);
        if (failures >= _policy.MaxAttempts || item.Overloads >= MaxOverloads)
        {
            GiveUp(item, error, now, finished);
            return;
        }
        SchedTarget? next = null;
        var pause = TimeSpan.Zero;
        if (same is not null && !same.Removed && same.Availability().State != TargetState.Unavailable)
        {
            next = same;
            pause = OverloadPause(item.Overloads + 1, retryAfter);
            // a target closed after the provider's 429 takes no call before it opens again
            if (same.Limiter.ClosedUntil - now > pause) pause = same.Limiter.ClosedUntil - now;
            // the provider would take it again only after the call's deadline: the caller hears it now, not at the deadline
            if (now + pause >= item.DeadlineAt)
            {
                GiveUp(item, error, now, finished);
                return;
            }
        }
        else
        {
            if (item.Target is { } failed) item.Tried.Add(failed.Id);
            next = Choose(item, t => InTime(item, t, now)).Target;
        }
        if (next is null)
        {
            GiveUp(item, error, now, finished);
            return;
        }
        item.Target = next;
        item.State = WorkState.Waiting;
        // the attempt's run time is not queue time: the call counts as having entered the queue that much later
        if (item.StartedAt is { } ran) item.EnqueuedAt += now - ran;
        item.WaitingSince = now;
        item.StartedAt = null;
        // an overloaded provider is asked again after a pause (its Retry-After, else 1, 2, 4 … 30 s), not at once: the
        // freed slot would otherwise send the call straight back and spend every attempt within milliseconds
        if (ReferenceEquals(next, same)) item.Overloads++;
        item.NotBefore = ReferenceEquals(next, same) ? now + pause : DateTimeOffset.MinValue;
        AddWaiting(next, item, front: true);
    }

    /// <summary>Of the calls waiting for a target its provider paused, those that do not wait so long (<see cref="WorkItem.Patience"/>):
    /// each goes to another candidate, or ends with the provider's answer.</summary>
    private void Hurried(SchedTarget t, DateTimeOffset now, List<WorkItem> finished, Exception? error)
    {
        bool TooLong(WorkItem i) => i.Patience is { } p && (i.NotBefore > t.Limiter.ClosedUntil ? i.NotBefore : t.Limiter.ClosedUntil) - now > p;
        foreach (var item in t.Queues.SelectMany(q => q.Items).Where(TooLong).ToList())
        {
            RemoveWaiting(t, item);
            item.Tried.Add(t.Id);
            if (Choose(item, other => InTime(item, other, now)).Target is not { } next)
            {
                GiveUp(item, error, now, finished);
                continue;
            }
            item.Target = next;
            item.NotBefore = DateTimeOffset.MinValue;
            AddWaiting(next, item, front: true);
        }
    }

    /// <summary>Does the target take calls before this one goes its other way (<see cref="WorkItem.Patience"/>)? Its provider may
    /// have paused it for longer.</summary>
    private static bool InTime(WorkItem item, SchedTarget t, DateTimeOffset now) =>
        item.Patience is not { } patience || t.Limiter.ClosedUntil - now <= patience;

    /// <summary>JSON is asked for: an empty text is none, and only a reason to ask once more (<see cref="AiGateway"/> does, while
    /// there is time and nobody has refused what it asks).</summary>
    private static bool AsksJson(WorkItem item) => item is ChatWork { Request.JsonSchema: not null };

    /// <summary>No target is left that would take the call, or no time: it ends with the last error, or with the answer an earlier
    /// attempt kept in case no other model has a better one (<see cref="WorkItem.HasResult"/>: a model that wrote nothing). A
    /// provider that refused the text itself is told all the same: the person can change it.</summary>
    private void GiveUp(WorkItem item, Exception? error, DateTimeOffset now, List<WorkItem> finished)
    {
        if (!item.HasResult || error is AiUnavailableException { Reached: true })
        {
            Finish(item, WorkOutcome.Error, AsCallerError(error), now, finished);
            return;
        }
        // (the use counted is that of the model whose answer it is, not of the one that failed after it)
        if (item is ChatWork { Kept: { } kept }) (item.Provider, item.Model) = (kept.Provider, kept.Model);
        Finish(item, WorkOutcome.Ok, null, now, finished);
    }

    /// <summary>What a caller hears of a provider that takes no call for a while.</summary>
    internal const string Overloaded = "سرویس مدل اکنون شلوغ است؛ کمی بعد دوباره تلاش کنید.";

    /// <summary>"Overloaded" answers one call may get before it ends with the provider's error (its deadline usually ends it first).</summary>
    internal const int MaxOverloads = 30;

    internal static TimeSpan OverloadPause(int overloads, TimeSpan? retryAfter) =>
        retryAfter is { } asked && asked > TimeSpan.Zero
            ? TimeSpan.FromSeconds(Math.Min(TimeSpan.FromHours(1).TotalSeconds, asked.TotalSeconds))
            : TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Max(0, overloads - 1))));

    private static Exception AsCallerError(Exception? error) => error switch
    {
        Core.Http.ApiException a => a,
        OperationCanceledException o => o,
        null => new AiUnavailableException("هیچ‌یک از سرویس‌های مدل پاسخ نداد؛ کمی بعد دوباره تلاش کنید."),
        _ => new AiUnavailableException("سرویس مدل پاسخ نداد؛ کمی بعد دوباره تلاش کنید."),
    };

    private void Finish(WorkItem item, WorkOutcome outcome, Exception? error, DateTimeOffset now, List<WorkItem> finished)
    {
        if (item.State == WorkState.Finished) return;
        if (item.State == WorkState.Waiting && item.Target is { } t) RemoveWaiting(t, item);
        item.State = WorkState.Finished;
        item.Outcome = outcome;
        item.FinishedAt = now;
        item.Error = error?.Message;
        _items.Remove(item.Id);
        item.Deadline?.Dispose();
        item.CancelRegistration.Unregister();
        // counted in the step that ends the call, inside the lock (its ai.usage row, the person's quota): whoever sees it
        // ended — its slot or its place in the queue free, its answer or error at the caller — sees it counted
        try { item.OnFinished?.Invoke(item); } catch (Exception e) { _log.LogWarning(e, "AI usage callback failed"); }
        if (outcome == WorkOutcome.Ok) item.Deliver();
        else if (error is not null)
        {
            // tokens were counted: a model read the request, whatever came of it
            if (error is AiUnavailableException gone && item.TokensIn > 0) gone.Reached = true;
            item.SetFailed(error);
        }
        finished.Add(item);
    }

    private void FinishCancelled(WorkItem item, DateTimeOffset now, List<WorkItem> finished)
    {
        if (item.TimedOut)
        {
            if (item.HasResult && !AsksJson(item))
            {
                GiveUp(item, null, now, finished);
                return;
            }
            // the model took the call's time when the deadline came while it ran, after at least as long a run as the wait
            // before it; a call still waiting (also after an attempt the provider refused), or one that waited most of its
            // time and had just started, was not served in time: a busy queue
            var ran = item.StartedAt is { } started && now - started >= started - item.EnqueuedAt;
            Finish(item, WorkOutcome.Timeout, new AiBusyException(30, ran
                ? "پاسخ مدل بیش از حد طول کشید؛ کمی بعد دوباره تلاش کنید."
                : "زمان انتظار در صف هوش مصنوعی تمام شد؛ کمی بعد دوباره تلاش کنید.") { ModelTimedOut = ran, Extra = new { retryAfter = 30, reason = "timeout" } }, now, finished);
        }
        else if (item.AdminCancelled) Finish(item, WorkOutcome.Error, new AiUnavailableException("مدیر سامانه این درخواست را لغو کرد."), now, finished);
        else if (item.ShuttingDown) Finish(item, WorkOutcome.Error, new AiUnavailableException("سرویس هوش مصنوعی در حال توقف است."), now, finished);
        else Finish(item, WorkOutcome.Cancelled, new OperationCanceledException("درخواست لغو شد.", item.CallerToken), now, finished);
    }

    private void OnCancelled(WorkItem item)
    {
        var finished = new List<WorkItem>();
        lock (_gate)
        {
            if (item.State is WorkState.Waiting or WorkState.New) FinishCancelled(item, _time.GetUtcNow(), finished);
            // a call merged into an embedding batch with others ends now: the provider call goes on for them (it is
            // cancelled only once every member was), and this caller's deadline or leaving must not wait for theirs.
            // A call running alone ends through its executor (the token aborts the HTTP request).
            else if (item is { State: WorkState.Running, Merged: true })
            {
                FlowEnded(item);
                FinishCancelled(item, _time.GetUtcNow(), finished);
            }
        }
        if (finished.Count == 0) return;
        Notify(finished);
        Pump();
    }

    /// <summary>Administrator: cancel a waiting or running call.</summary>
    public bool Cancel(long id)
    {
        WorkItem? item;
        lock (_gate) item = _items.GetValueOrDefault(id);
        if (item is null) return false;
        item.AdminCancelled = true;
        try { item.RunCts.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    /// <summary>After the lock, for calls that ended (counted and answered when they ended): the live metrics, and letting
    /// go of the caller's token — disposing waits for a cancellation callback running now, which takes the lock.</summary>
    private void Notify(List<WorkItem> finished)
    {
        foreach (var item in finished)
        {
            _metrics.Finished(item);
            item.RunCts.Dispose();
        }
    }

    /// <summary>Every second: drain targets that became unavailable, wake lazily loaded models, recover the
    /// adaptive limit of idle targets, refresh positions and ETAs.</summary>
    public void Tick()
    {
        var finished = new List<WorkItem>();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (now - _servedPruned > TimeSpan.FromSeconds(30))
            {
                _servedPruned = now;
                foreach (var key in _served.Keys.Where(k => Served(k, now) < 0.01).ToList()) _served.Remove(key);
            }
            foreach (var t in _targets)
            {
                if (t.Running == 0 && t.Limiter.Limit < t.Limiter.Capacity) t.Limiter.Reset(now);
                if (t.Waiting == 0) continue;
                var a = t.Availability();
                if (a.State == TargetState.Unavailable) Drain(t, now, finished, a.Message);
            }
        }
        Notify(finished);
        Pump();
    }

    private void Drain(SchedTarget t, DateTimeOffset now, List<WorkItem> finished, string? message)
    {
        foreach (var q in t.Queues)
            foreach (var item in q.Items.ToList())
            {
                RemoveWaiting(t, item);
                item.Tried.Add(t.Id);
                var next = item.Token.IsCancellationRequested ? null : Choose(item, other => InTime(item, other, now)).Target;
                if (next is null)
                {
                    if (item.Token.IsCancellationRequested) FinishCancelled(item, now, finished);
                    else GiveUp(item, new AiUnavailableException(message ?? "سرویس مدل در دسترس نیست."), now, finished);
                    continue;
                }
                item.Target = next;
                item.NotBefore = DateTimeOffset.MinValue; // a pause asked by the old provider does not apply to the next
                AddWaiting(next, item, front: true);
            }
    }

    // ------------------------------------------------------------------------------------------------ positions

    private void PushStatuses(DateTimeOffset now, Pressure pressure, bool bulk)
    {
        Dictionary<SchedTarget, DateTimeOffset[]>? lines = null;
        foreach (var t in _targets)
        {
            if (t.Waiting == 0) continue;
            var a = t.Availability();
            if (t.Spec.ProviderCapacity > 0) lines ??= Lines(now, pressure, bulk);
            foreach (var q in t.Queues)
                foreach (var item in q.Items)
                    item.Push(Status(t, a, item, now, pressure, bulk, lines));
        }
    }

    private AiQueueStatus Status(SchedTarget t, TargetAvailability a, WorkItem item, DateTimeOffset now, Pressure pressure, bool bulk,
        Dictionary<SchedTarget, DateTimeOffset[]>? lines = null)
    {
        var ahead = 0;
        for (var c = 0; c < item.Class; c++) ahead += t.Queues[c].Count;
        ahead += t.Queues[item.Class].EstimateAhead(item);
        var position = ahead + 1;
        var eta = Eta(t, position, item, now, AheadOnProvider(t, DispatchKey(t, item.Class, item.EnqueuedAt), now, pressure, bulk, lines));
        if (item.NotBefore > now) eta = Math.Max(eta, (int)Math.Ceiling((item.NotBefore - now).TotalSeconds));
        if (!Admits(item.Class, pressure, bulk, now)) return new AiQueueStatus("paused", position, eta);
        if (a.State is TargetState.Loading or TargetState.Unloaded) return new AiQueueStatus("loading", position, eta + Math.Max(1, a.EtaSeconds));
        return new AiQueueStatus("queued", position, eta);
    }

    /// <summary>When a free slot of the provider would take a call of this class enqueued at <paramref name="enqueued"/>
    /// on target <paramref name="t"/>, as Pump compares the next calls of a provider's models: aged by class, and an aging
    /// step earlier for embeddings and rerank (short jobs first).</summary>
    private DateTimeOffset DispatchKey(SchedTarget t, int cls, DateTimeOffset enqueued) =>
        enqueued + Aging(cls) - (t.Spec.Kind != WorkKind.Chat ? Aging(1) : TimeSpan.Zero);

    /// <summary>The dispatch keys (sorted) of the calls each target of a shared provider may run now, for the statuses of one push.</summary>
    private Dictionary<SchedTarget, DateTimeOffset[]> Lines(DateTimeOffset now, Pressure pressure, bool bulk)
    {
        var lines = new Dictionary<SchedTarget, DateTimeOffset[]>();
        foreach (var u in _targets)
        {
            if (u.Spec.ProviderCapacity <= 0 || u.Waiting == 0) continue;
            var keys = new List<DateTimeOffset>(u.Waiting);
            for (var c = 0; c < u.Queues.Length; c++)
                if (Admits(c, pressure, bulk, now))
                    foreach (var w in u.Queues[c].Items) keys.Add(DispatchKey(u, c, w.EnqueuedAt));
            keys.Sort();
            lines[u] = [.. keys];
        }
        return lines;
    }

    /// <summary>
    /// The calls of the provider's other models that its free slots serve before a call of <paramref name="t"/> with
    /// dispatch key <paramref name="key"/> (one server hosting the chat and the large or the embedding model shares its
    /// concurrent requests: Pump gives the next free one to the call that has waited longest, whichever model it is for),
    /// with their estimated service time and the slots those models use.
    /// </summary>
    private ProviderLine AheadOnProvider(SchedTarget t, DateTimeOffset key, DateTimeOffset now, Pressure pressure, bool bulk,
        Dictionary<SchedTarget, DateTimeOffset[]>? lines)
    {
        if (t.Spec.ProviderCapacity <= 0) return default;
        var line = default(ProviderLine);
        foreach (var u in _targets)
        {
            if (ReferenceEquals(u, t) || u.Spec.ProviderId != t.Spec.ProviderId || u.Waiting == 0) continue;
            int n;
            if (lines is not null) n = lines.TryGetValue(u, out var keys) ? CountBefore(keys, key) : 0;
            else
            {
                n = 0;
                for (var c = 0; c < u.Queues.Length; c++)
                    if (Admits(c, pressure, bulk, now))
                        foreach (var w in u.Queues[c].Items)
                            if (DispatchKey(u, c, w.EnqueuedAt) < key) n++;
            }
            if (n == 0) continue;
            line = new ProviderLine(line.Calls + n, line.Seconds + n * u.ServiceEstimate(u.Spec.Kind), line.Slots + Math.Max(1, u.Limiter.Limit));
        }
        return line;
    }

    private readonly record struct ProviderLine(int Calls, double Seconds, int Slots);

    private static int CountBefore(DateTimeOffset[] sorted, DateTimeOffset key)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi)
        {
            var mid = (lo + hi) >> 1;
            if (sorted[mid] < key) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>Seconds until the call at <paramref name="position"/> starts: none while a slot it may take is free —
    /// not the reserved ones for work that is not interactive, none while its person runs as many calls as allowed, none
    /// while the provider's shared slots are all taken by its other models — else whole waves of calls, counting the calls
    /// of the provider's other models served before it; a target the provider closed after a 429 takes nothing before its
    /// pause is over.</summary>
    private int Eta(SchedTarget t, int position, WorkItem item, DateTimeOffset now, ProviderLine others = default)
    {
        var limit = Math.Max(1, t.Limiter.Limit);
        var free = Math.Max(0, limit - t.Running);
        if (item.Class > 0) free = Math.Min(free, Math.Max(0, limit - Reserved(limit) - (t.Running - t.RunningByClass[0])));
        var slots = limit;
        if (t.Spec.ProviderCapacity is var cap and > 0)
        {
            var (total, interactive) = _providerRunning.GetValueOrDefault(t.Spec.ProviderId);
            var room = Math.Max(0, cap - total);
            if (item.Class > 0) room = Math.Min(room, Math.Max(0, cap - Reserved(cap) - (total - interactive)));
            free = Math.Min(free, room);
            slots = Math.Min(cap, limit + others.Slots);
        }
        if (!FlowEligible(item.Flow, item.Class)) free = 0;
        var closed = t.Limiter.ClosedUntil > now ? (int)Math.Ceiling((t.Limiter.ClosedUntil - now).TotalSeconds) : 0;
        if (closed > 0) free = 0;
        var line = position + others.Calls;
        if (line <= free) return 0;
        var waves = Math.Ceiling((line - free) / (double)Math.Max(1, slots));
        // a line of calls of several models: their average service time
        var each = (position * t.ServiceEstimate(item.Kind) + others.Seconds) / line;
        return closed + (int)Math.Ceiling(waves * each);
    }

    /// <summary>Estimated seconds until a new call of this class would start (it joins the end of its flow).</summary>
    private int EstimateIfAdded(SchedTarget t, WorkItem item)
    {
        var ahead = 0;
        for (var c = 0; c < item.Class; c++) ahead += t.Queues[c].Count;
        var q = t.Queues[item.Class];
        var k = q.Flows.FirstOrDefault(f => f.Key == item.Flow)?.Items.Count ?? 0;
        ahead += k;
        foreach (var f in q.Flows)
            if (f.Key != item.Flow) ahead += Math.Min(f.Items.Count, k + 1);
        var a = t.Availability();
        var now = _time.GetUtcNow();
        var others = AheadOnProvider(t, DispatchKey(t, item.Class, now), now, _resources.Pressure, _resources.BulkMayRun, null);
        var eta = Eta(t, ahead + 1, item, now, others);
        return a.State == TargetState.Ready ? eta : eta + Math.Max(1, a.EtaSeconds);
    }

    // ------------------------------------------------------------------------------------------------ snapshot

    public SchedulerSnapshot Snapshot()
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            var pressure = _resources.Pressure;
            var bulk = _resources.BulkMayRun;
            var targets = new List<TargetSnapshot>();
            var items = new List<ItemSnapshot>();
            var waitingByClass = new int[4];
            var runningByClass = new int[4];
            var lines = Lines(now, pressure, bulk);
            foreach (var t in _targets)
            {
                var a = t.Availability();
                var limit = t.Limiter.Limit;
                targets.Add(new TargetSnapshot(t.Id, t.Spec.ProviderId, t.Spec.ProviderName, t.Spec.Role, t.Spec.Model,
                    a.State.ToString().ToLowerInvariant(), a.Message, t.Limiter.Capacity, limit, Reserved(limit), t.Running,
                    [.. t.RunningByClass], [.. t.Queues.Select(q => q.Count)], Math.Round(t.AvgServiceSeconds, 2), t.Completed, t.Failed,
                    t.Spec.External, t.Spec.Group));
                for (var c = 0; c < 4; c++)
                {
                    waitingByClass[c] += t.Queues[c].Count;
                    runningByClass[c] += t.RunningByClass[c];
                }
                foreach (var q in t.Queues)
                    foreach (var item in q.Items)
                    {
                        var s = Status(t, a, item, now, pressure, bulk, lines);
                        items.Add(new ItemSnapshot(item.Id, t.Id, "waiting", item.Priority, item.Caller.Feature, item.Caller.UserId, item.Kind,
                            Math.Round((now - item.EnqueuedAt).TotalSeconds, 1), null, s.Position, s.EstimatedWaitSeconds, s.State, item.Attempts));
                    }
            }
            // calls still running on removed targets count until they end (their targets are no longer listed)
            foreach (var t in _retired.Values)
                for (var c = 0; c < 4; c++) runningByClass[c] += t.RunningByClass[c];
            foreach (var item in _items.Values.Where(i => i.State == WorkState.Running))
                items.Add(new ItemSnapshot(item.Id, item.Target?.Id ?? "", "running", item.Priority, item.Caller.Feature, item.Caller.UserId, item.Kind,
                    Math.Round(item.QueueTime.TotalSeconds, 1), Math.Round((now - (item.StartedAt ?? now)).TotalSeconds, 1), 0, 0, "running", item.Attempts));
            var bulkAllowed = pressure == Pressure.Normal && (bulk || now < _bulkLatchUntil);
            return new SchedulerSnapshot(pressure, bulkAllowed, _waiting, RunningNow(), waitingByClass, runningByClass,
                targets, items.OrderBy(i => i.State == "running" ? 0 : 1).ThenBy(i => i.Position).ThenBy(i => i.Id).ToList());
        }
    }

    // ------------------------------------------------------------------------------------------------ shutdown

    public void Dispose()
    {
        var finished = new List<WorkItem>();
        List<WorkItem> running;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            var now = _time.GetUtcNow();
            foreach (var t in _targets)
                foreach (var q in t.Queues)
                    foreach (var item in q.Items.ToList())
                    {
                        item.ShuttingDown = true;
                        Finish(item, WorkOutcome.Error, new AiUnavailableException("سرویس هوش مصنوعی در حال توقف است."), now, finished);
                    }
            running = _items.Values.Where(i => i.State == WorkState.Running).ToList();
        }
        Notify(finished);
        foreach (var item in running)
        {
            item.ShuttingDown = true;
            try { item.RunCts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
