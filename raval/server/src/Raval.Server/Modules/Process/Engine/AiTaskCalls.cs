using System.Collections.Concurrent;

namespace Raval.Modules.Bpm.Engine;

/// <summary>
/// The AI task calls this server is waiting for — in the AI queue or on a model — one per job. After an engine
/// transaction that leaves one without its task (the case cancelled, suspended or ended; the token gone on through an
/// interrupting boundary event or a migration; another job queued for it), the call is aborted: it gives its place in the
/// AI queue and the model's time back instead of producing an answer nobody applies.
/// </summary>
public sealed class AiTaskCalls
{
    private readonly ConcurrentDictionary<Guid, Call> _calls = new();

    /// <summary>One call, registered before its case is read: a change committed from then on is seen.</summary>
    public sealed class Call : IDisposable
    {
        private readonly AiTaskCalls _owner;
        private readonly CancellationTokenSource _cts;

        internal Call(AiTaskCalls owner, Guid jobId, Guid instanceId, Guid tokenId, CancellationToken ct)
        {
            _owner = owner;
            JobId = jobId;
            InstanceId = instanceId;
            TokenId = tokenId;
            _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        }

        public Guid JobId { get; }
        public Guid InstanceId { get; }
        public Guid TokenId { get; }
        /// <summary>The task the call is for (known once the case is read).</summary>
        public string? NodeId { get; set; }
        /// <summary>Cancelled with the job, or when the case no longer waits for this call.</summary>
        public CancellationToken Token => _cts.Token;
        /// <summary>The case no longer waits for this call.</summary>
        public bool Aborted { get; private set; }

        internal void Abort()
        {
            Aborted = true;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        public void Dispose()
        {
            _owner._calls.TryRemove(new KeyValuePair<Guid, Call>(JobId, this));
            _cts.Dispose();
        }
    }

    public Call Begin(Guid jobId, Guid instanceId, Guid tokenId, CancellationToken ct)
    {
        var call = new Call(this, jobId, instanceId, tokenId, ct);
        _calls[jobId] = call;
        return call;
    }

    /// <summary>After an engine transaction committed: aborts the calls of the cases it loaded whose task no longer waits for them.</summary>
    internal void Check(IReadOnlyCollection<InstanceState> instances)
    {
        if (_calls.IsEmpty) return;
        foreach (var call in _calls.Values)
            foreach (var inst in instances)
            {
                if (inst.Row.Id != call.InstanceId) continue;
                if (!Waits(inst, call)) call.Abort();
                break;
            }
    }

    private static bool Waits(InstanceState inst, Call call) =>
        inst.Row.Status == "active" && inst.Tokens.TryGetValue(call.TokenId, out var t) && t.Live && t.WaitKind == "service"
        && (call.NodeId is null || t.NodeId == call.NodeId)
        && (t.Data?[EngineRun.ServiceJobKey].G() is not { } owner || owner == call.JobId);
}
