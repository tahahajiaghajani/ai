using System.Threading.Channels;
using Raval.Core.Ai;

namespace Raval.Modules.Ai.Scheduling;

public enum WorkKind { Chat, Embed, Rerank }

/// <summary>A target a call may run on. Calls go to the least loaded usable target of the lowest group; the next
/// group is the fallback (e.g. the large model first, then the normal chat model).</summary>
public readonly record struct Candidate(string Id, int Group);

public enum WorkState { New, Waiting, Running, Finished }

/// <summary>How a call ended (ai.usage.status).</summary>
public enum WorkOutcome { None, Ok, Error, Rejected, Cancelled, Timeout }

/// <summary>
/// One AI call in the scheduler. The gateway creates it, the scheduler queues and dispatches it to a target
/// (one provider's model with its own slots), the executor runs it and stores the result, and the scheduler ends it:
/// counts it, then hands the caller the result or the error (nothing else can end what the caller waits for).
/// </summary>
internal abstract class WorkItem
{
    private static long _ids;

    protected WorkItem(AiCaller caller, long cost, TimeSpan timeout, CancellationToken callerToken)
    {
        Caller = caller;
        Cost = Math.Max(1, cost);
        Timeout = timeout;
        CallerToken = callerToken;
        Flow = caller.UserId is { } u ? "u:" + u.ToString("N") : "s:" + caller.Feature;
        RunCts = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        Token = RunCts.Token;
    }

    public long Id { get; } = Interlocked.Increment(ref _ids);
    public abstract WorkKind Kind { get; }
    public AiCaller Caller { get; }
    public AiPriority Priority => Caller.Priority;
    public int Class => Math.Clamp((int)Caller.Priority, 0, 3);
    /// <summary>Fair-share key: one flow per person; system work (no person) per feature.</summary>
    public string Flow { get; }
    public bool IsSystem => Caller.UserId is null;
    /// <summary>A call the person asked for (Interactive, Standard): counts against their queue limit. Background and
    /// Bulk work under their name (their documents' embeddings and summaries, their cases' AI tasks) is system work.</summary>
    public bool Personal => !IsSystem && Caller.Priority <= AiPriority.Standard;
    /// <summary>Estimated tokens: the deficit round-robin charges this, so heavy calls get fewer turns.</summary>
    public long Cost { get; }
    public TimeSpan Timeout { get; }
    public CancellationToken CallerToken { get; }

    /// <summary>Targets in the router's order (fallback goes down this list, group by group).</summary>
    public IReadOnlyList<Candidate> Candidates { get; set; } = [];
    /// <summary>Targets that failed this call (fallback skips them).</summary>
    internal HashSet<string> Tried { get; } = new(StringComparer.Ordinal);
    public SchedTarget? Target { get; internal set; }

    public WorkState State { get; internal set; }
    public WorkOutcome Outcome { get; internal set; }
    public string? Error { get; internal set; }
    /// <summary>When the call entered the queue, moved later by the time it ran on providers that failed or were
    /// overloaded: queue time (ai.usage.queue_ms, ChatResult.QueueTime) and aging count waiting only.</summary>
    public DateTimeOffset EnqueuedAt { get; internal set; }
    /// <summary>Start of the current wait (the metrics take one wait sample per wait).</summary>
    internal DateTimeOffset WaitingSince { get; set; }
    public DateTimeOffset? StartedAt { get; internal set; }
    public DateTimeOffset? FinishedAt { get; internal set; }
    /// <summary>Dispatch order (tests and the live view).</summary>
    public long StartSeq { get; internal set; }
    public int Attempts { get; internal set; }
    /// <summary>A provider that answered "overloaded" (HTTP 429) is sent the call again only from this time on.</summary>
    internal DateTimeOffset NotBefore { get; set; }
    /// <summary>When the call's timeout ends it (MaxValue: no timeout).</summary>
    internal DateTimeOffset DeadlineAt { get; set; } = DateTimeOffset.MaxValue;
    /// <summary>Longest pause of a provider (after its 429) the call waits out (null: as long as its deadline allows). A call
    /// whose caller has another way hears of a longer one at once.</summary>
    internal virtual TimeSpan? Patience => null;
    /// <summary>"Overloaded" answers so far (each one doubles the pause).</summary>
    internal int Overloads { get; set; }
    /// <summary>Runs in a merged embedding batch with other calls (it can end before the batch does).</summary>
    internal bool Merged { get; set; }

    // ---- set by the executor
    public string? Provider { get; set; }
    public string? Model { get; set; }
    public int TokensIn { get; set; }
    public int TokensOut { get; set; }
    public TimeSpan? FirstToken { get; set; }

    // ---- cancellation: caller, deadline, administrator or shutdown
    internal CancellationTokenSource RunCts { get; }
    /// <summary>Cancelled by the caller, the deadline, an administrator or shutdown (stays readable after the call ends).</summary>
    public CancellationToken Token { get; }
    internal ITimer? Deadline { get; set; }
    internal volatile bool TimedOut;
    internal volatile bool AdminCancelled;
    internal volatile bool ShuttingDown;
    internal CancellationTokenRegistration CancelRegistration { get; set; }

    // ---- notifications
    /// <summary>Queue position/ETA changes. Called under the scheduler's lock: must not block or call the scheduler.</summary>
    public Action<WorkItem, AiQueueStatus>? OnStatus { get; init; }
    internal AiQueueStatus? LastStatus { get; set; }
    /// <summary>The call ended (ai.usage, quota). Called under the scheduler's lock in the step that ends the call, before
    /// its slot or queue place is free and before its caller gets the answer or the error: must not block or call the scheduler.</summary>
    public Action<WorkItem>? OnFinished { get; init; }

    public bool IsFinished => State == WorkState.Finished;
    public TimeSpan QueueTime => (StartedAt ?? FinishedAt ?? EnqueuedAt) - EnqueuedAt;
    public TimeSpan RunTime => StartedAt is { } s ? (FinishedAt ?? s) - s : TimeSpan.Zero;

    /// <summary>Delivers a failure to the waiting caller.</summary>
    internal abstract void SetFailed(Exception error);
    /// <summary>True once the executor stored a result (its <c>SetResult</c>); the scheduler delivers it when it ends the call.</summary>
    internal abstract bool HasResult { get; }
    /// <summary>Hands the stored result to the waiting caller (the scheduler, once the call is counted).</summary>
    internal abstract void Deliver();

    internal void Push(AiQueueStatus status)
    {
        if (LastStatus == status) return;
        LastStatus = status;
        try { OnStatus?.Invoke(this, status); } catch { /* a slow or gone listener never breaks the scheduler */ }
    }
}

internal sealed class ChatWork : WorkItem
{
    public ChatWork(ChatRequest request, AiCapability capability, AiCaller caller, long cost, TimeSpan timeout, bool visible, CancellationToken ct)
        : base(caller, cost, timeout, ct)
    {
        Request = request;
        Capability = capability;
        Visible = visible;
    }

    public override WorkKind Kind => WorkKind.Chat;
    public ChatRequest Request { get; set; }
    public AiCapability Capability { get; }
    /// <summary>A stream consumer sees the text as it comes: after the first visible text no fallback is possible.</summary>
    public bool Visible { get; }
    public bool EmittedText { get; private set; }
    public bool Brownout { get; set; }
    private readonly Channel<AiDelta> _channel = System.Threading.Channels.Channel.CreateUnbounded<AiDelta>(new UnboundedChannelOptions { SingleReader = true });
    private volatile ChatResult? _result;

    /// <summary>What the caller reads: queue positions and text as they come, then the final result or the error. Only the
    /// scheduler ends it, once it ended and counted the call (an executor emits text and stores its result).</summary>
    public ChannelReader<AiDelta> Reader => _channel.Reader;

    internal override bool HasResult => _result is not null;
    /// <summary>The stored answer: an attempt's own, or one that wrote nothing, kept while another model is asked.</summary>
    internal ChatResult? Kept => _result;

    public void EmitText(string text)
    {
        if (text.Length == 0) return;
        EmittedText = true;
        _channel.Writer.TryWrite(new AiDelta(Text: text));
    }

    /// <summary>Tells the caller where the call stands in the queue (the gateway's <see cref="WorkItem.OnStatus"/>).</summary>
    public void EmitQueue(AiQueueStatus status) => _channel.Writer.TryWrite(new AiDelta(Queue: status));

    /// <summary>The executor's final result: the caller gets it once the scheduler ended and counted the call.</summary>
    public void SetResult(ChatResult result) => _result = result;

    internal override void Deliver()
    {
        if (_result is not { } result) return;
        _channel.Writer.TryWrite(new AiDelta(Final: result));
        _channel.Writer.TryComplete();
    }

    internal override void SetFailed(Exception error) => _channel.Writer.TryComplete(error);
}

internal sealed class EmbedWork(IReadOnlyList<string> texts, AiCaller caller, long cost, TimeSpan timeout, CancellationToken ct)
    : WorkItem(caller, cost, timeout, ct)
{
    public override WorkKind Kind => WorkKind.Embed;
    public IReadOnlyList<string> Texts { get; } = texts;
    /// <summary>The texts are what someone searches for, not documents: some models embed the two differently.</summary>
    public bool Query { get; init; }
    /// <summary>A search goes on with its words when there is no vector for it (<c>Retriever</c>): a person looking at an empty
    /// page does not wait until a quota is counted anew. Documents wait.</summary>
    internal override TimeSpan? Patience => Query ? SearchPatience : null;
    internal static readonly TimeSpan SearchPatience = TimeSpan.FromSeconds(3);
    private readonly TaskCompletionSource<float[][]> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>What the caller awaits: the vectors once the call is counted, or its failure. Only the scheduler completes
    /// it, when it ends the call (an executor stores the vectors with <see cref="SetResult"/>).</summary>
    public Task<float[][]> Result => _result.Task;
    private volatile float[][]? _vectors;
    /// <summary>The executor's vectors for this call (delivered when the scheduler ends the call).</summary>
    public void SetResult(float[][] vectors) => _vectors = vectors;
    internal override bool HasResult => _vectors is not null;
    internal override void Deliver()
    {
        if (_vectors is { } vectors) _result.TrySetResult(vectors);
    }
    internal override void SetFailed(Exception error) => _result.TrySetException(error);
}

internal sealed class RerankWork(string query, IReadOnlyList<string> documents, AiCaller caller, long cost, TimeSpan timeout, CancellationToken ct)
    : WorkItem(caller, cost, timeout, ct)
{
    public override WorkKind Kind => WorkKind.Rerank;
    public string Query { get; } = query;
    public IReadOnlyList<string> Documents { get; } = documents;
    private readonly TaskCompletionSource<double[]> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>What the caller awaits: the scores once the call is counted, or its failure. Only the scheduler completes
    /// it, when it ends the call (an executor stores the scores with <see cref="SetResult"/>).</summary>
    public Task<double[]> Result => _result.Task;
    private volatile double[]? _scores;
    /// <summary>The executor's scores (delivered when the scheduler ends the call).</summary>
    public void SetResult(double[] scores) => _scores = scores;
    internal override bool HasResult => _scores is not null;
    internal override void Deliver()
    {
        if (_scores is { } scores) _result.TrySetResult(scores);
    }
    internal override void SetFailed(Exception error) => _result.TrySetException(error);
}

public enum TargetState { Ready, Loading, Unloaded, Unavailable }

/// <summary>Whether a target can take work now. <see cref="Probe"/>: a half-open circuit lets one trial call through.</summary>
public readonly record struct TargetAvailability(TargetState State, string? Message = null, int EtaSeconds = 0, bool Probe = false)
{
    public static readonly TargetAvailability Ready = new(TargetState.Ready);
    public static TargetAvailability Loading(int eta, string? message = null) => new(TargetState.Loading, message, eta);
    public static TargetAvailability Unloaded(int eta) => new(TargetState.Unloaded, null, eta);
    public static TargetAvailability Unavailable(string message) => new(TargetState.Unavailable, message);
}

/// <summary>Configuration of a target as the router sees it (rebuilt on every refresh).</summary>
internal sealed record TargetSpec(
    string Id,
    string ProviderId,
    string ProviderName,
    string Role,
    WorkKind Kind,
    string? Model,
    int Capacity,
    int Group,
    int BatchSize = 1,
    bool Adaptive = false,
    bool External = false)
{
    /// <summary>Calls the provider takes at once over all its targets (one server hosting the chat and the embedding
    /// model shares its GPU); 0 = no limit beyond each target's own slots (the bundled runtime runs a process per model).</summary>
    public int ProviderCapacity { get; init; }
    public Func<TargetAvailability> Availability { get; init; } = () => TargetAvailability.Ready;
    /// <summary>Asks a lazily loaded model to start (called while work waits for an unloaded target).</summary>
    public Action? Wake { get; init; }
}

/// <summary>
/// A provider's model with its own parallel slots: the managed runtime's chat process, or one capability of an
/// OpenAI-compatible server. Owns four priority-class queues and an adaptive concurrency limit.
/// </summary>
internal sealed class SchedTarget
{
    public SchedTarget(TargetSpec spec)
    {
        Spec = spec;
        Limiter = new AimdLimiter(spec.Capacity);
    }

    public TargetSpec Spec { get; private set; }
    public string Id => Spec.Id;
    public AimdLimiter Limiter { get; }
    internal readonly ClassQueue[] Queues = [new(), new(), new(), new()];
    internal int Running;
    internal readonly int[] RunningByClass = new int[4];
    internal double AvgServiceSeconds;
    internal bool HasServiceEstimate;
    internal bool Removed;
    internal long Completed;
    internal long Failed;

    public int Waiting => Queues[0].Count + Queues[1].Count + Queues[2].Count + Queues[3].Count;

    internal void Update(TargetSpec spec)
    {
        Spec = spec;
        Limiter.SetCapacity(spec.Capacity);
        Removed = false;
    }

    internal TargetAvailability Availability()
    {
        try { return Spec.Availability(); }
        catch (Exception e) { return TargetAvailability.Unavailable(e.Message); }
    }

    internal double ServiceEstimate(WorkKind kind) =>
        HasServiceEstimate ? Math.Max(0.2, AvgServiceSeconds) : kind == WorkKind.Chat ? 12 : 2;

    internal void ObserveService(double seconds)
    {
        AvgServiceSeconds = HasServiceEstimate ? AvgServiceSeconds * 0.8 + seconds * 0.2 : seconds;
        HasServiceEstimate = true;
    }
}

/// <summary>
/// One priority class of one target: a deficit round-robin over flows (people), each flow a FIFO of its calls.
/// A flow earns <c>quantum × weight</c> token credits per turn and sends calls while its credit covers their
/// estimated cost — so heavy prompts take more turns and nobody starves behind another person's backlog.
/// </summary>
internal sealed class ClassQueue
{
    internal sealed class FlowQueue(string key)
    {
        public string Key { get; } = key;
        public readonly LinkedList<WorkItem> Items = new();
        public long Deficit;
        public bool Credited;
    }

    private readonly Dictionary<string, FlowQueue> _flows = new();
    private readonly List<FlowQueue> _ring = [];
    private int _cursor;

    public int Count { get; private set; }
    public IEnumerable<WorkItem> Items => _ring.SelectMany(f => f.Items);
    internal IReadOnlyList<FlowQueue> Flows => _ring;
    /// <summary>Calls of one flow waiting in this class.</summary>
    public int CountOf(string flow) => _flows.TryGetValue(flow, out var f) ? f.Items.Count : 0;

    public void Add(WorkItem item, bool front = false)
    {
        if (!_flows.TryGetValue(item.Flow, out var f))
        {
            f = new FlowQueue(item.Flow);
            _flows[item.Flow] = f;
            // a new flow joins just before the cursor: it waits one full round at most
            _ring.Insert(Math.Min(_cursor, _ring.Count), f);
            if (_ring.Count > 1) _cursor++;
        }
        if (front) f.Items.AddFirst(item); else f.Items.AddLast(item);
        Count++;
    }

    public bool Remove(WorkItem item)
    {
        if (!_flows.TryGetValue(item.Flow, out var f) || !f.Items.Remove(item)) return false;
        Count--;
        if (f.Items.Count == 0) DropFlow(f);
        return true;
    }

    private void DropFlow(FlowQueue f)
    {
        var idx = _ring.IndexOf(f);
        _ring.RemoveAt(idx);
        _flows.Remove(f.Key);
        if (idx < _cursor) _cursor--;
        if (_cursor >= _ring.Count) _cursor = 0;
        f.Deficit = 0;
        f.Credited = false;
    }

    /// <summary>The call of this class that has waited longest (aging brings it to the front first).</summary>
    public WorkItem? Oldest()
    {
        WorkItem? oldest = null;
        foreach (var f in _ring)
            foreach (var i in f.Items)
                if (oldest is null || i.EnqueuedAt < oldest.EnqueuedAt) oldest = i;
        return oldest;
    }

    /// <summary>Enqueue time of the oldest call a dispatch could take now.</summary>
    public DateTimeOffset? OldestEligible(Func<string, bool> flowEligible, Func<WorkItem, bool>? filter)
    {
        DateTimeOffset? best = null;
        foreach (var f in _ring)
        {
            if (!flowEligible(f.Key)) continue;
            foreach (var i in f.Items)
            {
                if (filter is not null && !filter(i)) continue;
                if (best is null || i.EnqueuedAt < best) best = i.EnqueuedAt;
                break;
            }
        }
        return best;
    }

    /// <summary>Deficit round-robin: the next call of the next flow whose credit covers it.</summary>
    public WorkItem? Pick(Func<string, bool> flowEligible, long quantum, Func<WorkItem, bool>? filter = null)
    {
        if (Count == 0 || _ring.Count == 0) return null;
        quantum = Math.Max(1, quantum);
        var skipped = 0;
        // every visit adds credit, so the loop ends after at most maxCost/quantum rounds
        for (var guard = 0; guard < _ring.Count * 256; guard++)
        {
            if (_cursor >= _ring.Count) _cursor = 0;
            var f = _ring[_cursor];
            var head = filter is null ? f.Items.First?.Value : f.Items.FirstOrDefault(filter);
            if (head is null || !flowEligible(f.Key))
            {
                f.Credited = false;
                _cursor++;
                if (++skipped >= _ring.Count) return null;
                continue;
            }
            skipped = 0;
            if (!f.Credited)
            {
                f.Deficit += quantum;
                f.Credited = true;
            }
            if (head.Cost <= f.Deficit)
            {
                f.Items.Remove(head);
                Count--;
                f.Deficit -= head.Cost;
                if (f.Items.Count == 0) DropFlow(f);
                return head;
            }
            f.Credited = false;
            _cursor++;
        }
        return null;
    }

    /// <summary>Calls dispatched before <paramref name="item"/> if every flow sent one call per round.</summary>
    public int EstimateAhead(WorkItem item)
    {
        if (!_flows.TryGetValue(item.Flow, out var mine)) return 0;
        var k = 0;
        foreach (var i in mine.Items)
        {
            if (ReferenceEquals(i, item)) break;
            k++;
        }
        var ahead = k;
        var start = _cursor < _ring.Count ? _cursor : 0;
        var myPos = (_ring.IndexOf(mine) - start + _ring.Count) % Math.Max(1, _ring.Count);
        for (var n = 0; n < _ring.Count; n++)
        {
            var f = _ring[(start + n) % _ring.Count];
            if (ReferenceEquals(f, mine)) continue;
            ahead += Math.Min(f.Items.Count, k);
            if (n < myPos && f.Items.Count > k) ahead++;
        }
        return ahead;
    }
}
