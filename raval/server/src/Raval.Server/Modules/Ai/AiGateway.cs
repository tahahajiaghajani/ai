using System.Runtime.CompilerServices;
using Raval.App;
using Raval.App.Web;
using Raval.Core.Ai;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Modules.Ai;

/// <summary>
/// The AI platform behind <see cref="IAiGateway"/>: checks the feature switch and the person's daily quota, applies
/// brownout under critical memory pressure (the normal model instead of the large one, a shorter context and
/// answer), queues the call in the <see cref="AiScheduler"/> with its fallback candidates, streams queue position,
/// text and the final result back, and records every call in ai.usage. Large embedding calls are split so other
/// people's calls interleave; the scheduler merges small ones into batches.
/// </summary>
internal sealed class AiGateway(
    AiScheduler scheduler,
    ProviderRouter router,
    AiSettingsCache settings,
    AiUsageRecorder usage,
    AiQuota quota,
    IAiResources resources,
    AiMetrics metrics,
    RavalOptions options,
    TimeProvider time) : IAiGateway
{
    /// <summary>How long a call may take, its wait in the queue included: as asked, but on the web edition no longer than the
    /// work around it may (<see cref="WebEdition.ModelLimit"/>).</summary>
    private TimeSpan Limit(TimeSpan asked) => options.Web.Enabled && asked > WebEdition.ModelLimit ? WebEdition.ModelLimit : asked;

    public bool IsAvailable(AiCapability capability)
    {
        if (!settings.Current.Enabled) return false;
        foreach (var c in router.Candidates(capability))
            if (scheduler.Target(c.Id) is { } t && t.Availability().State != TargetState.Unavailable) return true;
        return false;
    }

    public AiStatus Status()
    {
        var s = settings.Current;
        var caps = Enum.GetValues<AiCapability>().Select(c => CapabilityStatus(c, s)).ToList();
        return new AiStatus(s.Enabled, caps, scheduler.Waiting, scheduler.Running, resources.Pressure.ToString().ToLowerInvariant());
    }

    private AiCapabilityStatus CapabilityStatus(AiCapability c, AiSettings s)
    {
        if (!s.Enabled) return new(c, false, null, null, "off", "هوش مصنوعی در سامانه خاموش است.");
        var candidates = router.Candidates(c);
        if (candidates.Count == 0) return new(c, false, null, null, "off", "مدلی برای این کار تعریف نشده است.");
        string? firstMessage = null;
        foreach (var cand in candidates)
        {
            if (scheduler.Target(cand.Id) is not { } t) continue;
            var a = t.Availability();
            if (a.State == TargetState.Unavailable)
            {
                firstMessage ??= a.Message;
                continue;
            }
            var (state, message) = a.State switch
            {
                TargetState.Loading => ("loading", a.Message ?? "در حال بارگذاری مدل"),
                TargetState.Unloaded => ("idle", "با نخستین درخواست بارگذاری می‌شود."),
                _ => ("ready", (string?)null),
            };
            if (c == AiCapability.ChatLarge && t.Spec.Role == ModelRoles.Chat) message = "مدل بزرگ تعریف نشده یا در دسترس نیست؛ مدل گفتگو پاسخ می‌دهد.";
            return new(c, true, t.Spec.Model, t.Spec.ProviderName, state, message);
        }
        var first = scheduler.Target(candidates[0].Id);
        return new(c, false, first?.Spec.Model, first?.Spec.ProviderName, "unavailable", firstMessage ?? "سرویس مدل در دسترس نیست.");
    }

    public string? EmbeddingModel => router.EmbeddingModel;
    public int EmbeddingDimensions => router.EmbeddingDimensions;

    private static AiUnavailableException Disabled(AiSettings s) =>
        new(s.Enabled ? "این قابلیت هوش مصنوعی به دست مدیر سامانه غیرفعال شده است." : "هوش مصنوعی در سامانه خاموش است.");

    // ------------------------------------------------------------------------------------------------ chat

    public async Task<ChatResult> Chat(ChatRequest request, AiCaller caller, CancellationToken ct = default)
    {
        var item = await Submit(request, caller, visible: false, ct);
        try
        {
            ChatResult? final = null;
            await foreach (var d in item.Reader.ReadAllAsync(ct))
                if (d.Final is { } f) final = f;
            return final ?? throw new AiUnavailableException("پاسخ مدل ناقص بود.");
        }
        finally { if (!item.IsFinished) Abandon(item); }
    }

    public async IAsyncEnumerable<AiDelta> ChatStream(ChatRequest request, AiCaller caller, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var item = await Submit(request, caller, visible: true, ct);
        try
        {
            await foreach (var d in item.Reader.ReadAllAsync(ct)) yield return d;
        }
        finally { if (!item.IsFinished) Abandon(item); }
    }

    /// <summary>The caller stopped listening: drop the call from the queue or abort its model request.</summary>
    private static void Abandon(WorkItem item)
    {
        try { item.RunCts.Cancel(); } catch (ObjectDisposedException) { }
    }

    private static ChatRequest Validate(ChatRequest r)
    {
        if (r.Messages is not { Count: > 0 }) throw ApiException.BadRequest("پیامی برای مدل نیست.");
        if (r.Messages.Any(m => m.Role is not ("system" or "user" or "assistant") || m.Content is null))
            throw ApiException.BadRequest("نقش پیام باید system، user یا assistant باشد.");
        if (r.MaxTokens is >= 1 and <= 32_768 && r.Temperature is >= 0 and <= 2) return r;
        return new ChatRequest
        {
            Messages = r.Messages, JsonSchema = r.JsonSchema, Capability = r.Capability, Stop = r.Stop, Timeout = r.Timeout,
            MaxTokens = Math.Clamp(r.MaxTokens, 1, 32_768), Temperature = Math.Clamp(r.Temperature, 0, 2),
        };
    }

    /// <summary>Critical memory pressure: the normal model, a shorter context and a shorter answer (not for JSON,
    /// which must not be cut).</summary>
    private (ChatRequest, AiCapability) Brownout(ChatRequest r, AiSettings s)
    {
        var capability = r.Capability == AiCapability.ChatLarge && router.Candidates(AiCapability.Chat).Count > 0 ? AiCapability.Chat : r.Capability;
        var messages = ContextFitter.Fit(r.Messages, Math.Max(256, s.BrownoutContextTokens));
        var max = r.JsonSchema is null ? Math.Min(r.MaxTokens, Math.Max(32, s.BrownoutMaxTokens)) : r.MaxTokens;
        return (new ChatRequest
        {
            Messages = messages, JsonSchema = r.JsonSchema, Capability = capability, Stop = r.Stop, Timeout = r.Timeout,
            MaxTokens = max, Temperature = r.Temperature,
        }, capability);
    }

    private async Task<ChatWork> Submit(ChatRequest request, AiCaller caller, bool visible, CancellationToken ct)
    {
        request = Validate(request);
        var s = settings.Current;
        if (!s.FeatureEnabled(caller.Feature)) throw Disabled(s);
        await Admit(caller, s, Cap(request.Capability), ct);
        var capability = request.Capability;
        var brownout = false;
        if (resources.Pressure == Pressure.Critical)
        {
            (request, capability) = Brownout(request, s);
            brownout = true;
        }
        var candidates = router.Candidates(capability);
        if (candidates.Count == 0) throw Rejected(caller, Cap(capability), new AiUnavailableException("مدلی برای این کار تعریف نشده است؛ مدیر سامانه باید مدل را راه‌اندازی کند."));
        var cost = TokenEstimator.Estimate(request.Messages) + Math.Min(request.MaxTokens, 32_768);
        var item = new ChatWork(request, capability, caller, cost, Limit(request.Timeout ?? s.TimeoutFor(caller.Priority)), visible, ct)
        {
            OnStatus = static (w, st) => ((ChatWork)w).EmitQueue(st),
            OnFinished = Finished,
            Candidates = candidates,
            Brownout = brownout,
        };
        Enqueue(item);
        return item;
    }

    private async Task Admit(AiCaller caller, AiSettings s, string capability, CancellationToken ct)
    {
        try { await quota.Check(caller, s, ct); }
        catch (AiBusyException e) { throw Rejected(caller, capability, e); }
    }

    private void Enqueue(WorkItem item)
    {
        try { scheduler.Enqueue(item); }
        catch (Exception e) when (e is AiBusyException or AiUnavailableException)
        {
            item.RunCts.Dispose(); // never queued: release the link to the caller's token
            throw Rejected(item.Caller, Capability(item), e);
        }
    }

    private Exception Rejected(AiCaller caller, string capability, Exception e)
    {
        metrics.Rejected(caller);
        usage.Record(new UsageRow(time.GetUtcNow().UtcDateTime, caller.UserId, caller.Feature, null, null, Priority(caller.Priority), capability,
            0, null, null, null, null, e is AiBusyException ? "rejected" : "error", Trim(e.Message)));
        return e;
    }

    // ------------------------------------------------------------------------------------------------ embeddings, rerank

    /// <summary>The feature whose embeddings are of searches; every other one's are of documents.</summary>
    private const string SearchFeature = "docs.search";

    public async Task<float[][]> Embed(IReadOnlyList<string> texts, AiCaller caller, CancellationToken ct = default)
    {
        if (texts.Count == 0) return [];
        var s = settings.Current;
        if (!s.FeatureEnabled(caller.Feature)) throw Disabled(s);
        await Admit(caller, s, "embed", ct);
        var candidates = router.Candidates(AiCapability.Embed);
        if (candidates.Count == 0) throw Rejected(caller, "embed", new AiUnavailableException("مدل embedding تعریف نشده است."));
        var timeout = Limit(s.TimeoutFor(caller.Priority));
        var size = Math.Clamp(s.EmbedBatchSize, 1, 512);
        var items = new List<EmbedWork>();
        try
        {
            for (var i = 0; i < texts.Count; i += size)
            {
                var part = texts.Skip(i).Take(size).Select(t => string.IsNullOrEmpty(t) ? " " : t).ToList();
                var w = new EmbedWork(part, caller, part.Sum(TokenEstimator.Estimate), timeout, ct)
                {
                    OnFinished = Finished, Candidates = candidates, Query = caller.Feature == SearchFeature,
                };
                Enqueue(w);
                items.Add(w);
            }
            var results = await Task.WhenAll(items.Select(w => w.Result));
            return results.SelectMany(r => r).ToArray();
        }
        finally
        {
            foreach (var w in items.Where(w => !w.IsFinished)) Abandon(w);
        }
    }

    public async Task<double[]> Rerank(string query, IReadOnlyList<string> documents, AiCaller caller, CancellationToken ct = default)
    {
        if (documents.Count == 0) return [];
        var s = settings.Current;
        if (!s.FeatureEnabled(caller.Feature)) throw Disabled(s);
        await Admit(caller, s, "rerank", ct);
        var candidates = router.Candidates(AiCapability.Rerank);
        if (candidates.Count == 0) throw new AiUnavailableException("مدل rerank تعریف نشده است.");
        var cost = TokenEstimator.Estimate(query) * documents.Count + documents.Sum(TokenEstimator.Estimate);
        var w = new RerankWork(query, documents, caller, cost, Limit(s.TimeoutFor(caller.Priority)), ct) { OnFinished = Finished, Candidates = candidates };
        Enqueue(w);
        try { return await w.Result; }
        finally { if (!w.IsFinished) Abandon(w); }
    }

    // ------------------------------------------------------------------------------------------------ accounting

    private void Finished(WorkItem item)
    {
        // whatever the outcome: a stopped or timed-out answer used the model too (the executor counts what it consumed);
        // system work under a person's name (Background, Bulk) is recorded with their id but not charged to them.
        // The scheduler calls this in the step that ends the call, before anyone sees it ended; the row goes first, so
        // whoever sees the tokens charged finds the row queued for ai.usage too
        usage.Record(new UsageRow(
            (item.FinishedAt ?? time.GetUtcNow()).UtcDateTime, item.Caller.UserId, item.Caller.Feature, item.Provider, item.Model,
            Priority(item.Priority), Capability(item),
            (int)Math.Min(int.MaxValue, item.QueueTime.TotalMilliseconds),
            item.StartedAt is null ? null : (int)Math.Min(int.MaxValue, item.RunTime.TotalMilliseconds),
            item.TokensIn > 0 ? item.TokensIn : null, item.TokensOut > 0 ? item.TokensOut : null,
            item.FirstToken is { } ft ? (int)ft.TotalMilliseconds : null,
            item.Outcome switch
            {
                WorkOutcome.Ok => "ok",
                WorkOutcome.Cancelled => "cancelled",
                WorkOutcome.Timeout => "timeout",
                WorkOutcome.Rejected => "rejected",
                _ => "error",
            },
            Trim(item.Error)));
        if (AiQuota.Counts(item.Caller) && item.Caller.UserId is { } user) quota.Add(user, item.TokensIn + item.TokensOut);
    }

    private static string Priority(AiPriority p) => p.ToString().ToLowerInvariant();
    private static string Cap(AiCapability c) => c == AiCapability.ChatLarge ? "chatLarge" : c.ToString().ToLowerInvariant();

    private static string Capability(WorkItem item) => item switch
    {
        ChatWork c => Cap(c.Capability),
        EmbedWork => "embed",
        _ => "rerank",
    };

    private static string? Trim(string? s) => s is { Length: > 500 } ? s[..500] : s;
}
