using System.Text;
using Raval.Core.Ai;
using Raval.Core.Persian;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Modules.Ai;

/// <summary>
/// Runs what the scheduler dispatched: chat completions streamed into the caller's channel (reasoning hidden,
/// first-token time measured, usage taken from the server or estimated), merged embedding batches (identical texts
/// sent once, results split back per caller) and rerank calls. Provider faults trip the target's circuit breaker
/// and ask the scheduler for the next provider — unless a person already saw part of the answer.
/// </summary>
internal sealed class AiExecutor(ProviderRouter router, LlamaRuntime runtime, AiSettingsCache settings, TimeProvider time, ILogger<AiExecutor> log) : IWorkExecutor
{
    public async Task<ExecResult> Execute(SchedTarget target, IReadOnlyList<WorkItem> batch, CancellationToken ct)
    {
        var conn = router.Connection(target.Id);
        if (conn is null) return ExecResult.Fallback(new AiUnavailableException("سرویس مدل در دسترس نیست."));
        if (conn.Managed) runtime.Begin(conn.Role);
        try
        {
            return batch[0] switch
            {
                ChatWork chat => await Chat(conn, chat, ct),
                EmbedWork => await Embed(conn, batch.Cast<EmbedWork>().ToList(), ct),
                RerankWork rerank => await Rerank(conn, rerank, ct),
                _ => ExecResult.Failed(new InvalidOperationException("unknown work")),
            };
        }
        finally
        {
            if (conn.Managed) runtime.End(conn.Role);
        }
    }

    private bool Redact(TargetConnection conn) =>
        settings.Current.SensitiveData switch
        {
            "redact_all" => true,
            "none" => false,
            _ => conn.External,
        };

    /// <summary>A model that sends nothing for this long is treated as failed (breaker and fallback to the next provider).</summary>
    private TimeSpan Stall => TimeSpan.FromSeconds(Math.Max(10, settings.Current.StallTimeoutSeconds));

    /// <summary>How long a provider may take before its first byte: the stall timeout for other servers; none for the
    /// bundled runtime, whose llama.cpp answers only after reading the whole prompt (minutes on a CPU) and whose
    /// process the runtime supervises.</summary>
    private TimeSpan? FirstByte(TargetConnection conn) => conn.Managed ? null : Stall;

    private ExecResult OnError(ProviderException e, TargetConnection conn, IReadOnlyList<WorkItem> batch, bool visibleTextSent)
    {
        if (e.IsProviderFault) conn.Breaker.Failure(e.Message);
        log.LogWarning("AI provider {Provider} ({Target}) failed: {Kind} {Message}", conn.ProviderName, conn.TargetId, e.Kind, e.Message);
        foreach (var item in batch) item.Error = e.Message;
        if (e.Kind == ProviderErrorKind.ContextLength)
            return ExecResult.Failed(new AiUnavailableException("متن درخواست برای حافظهٔ متنی مدل بیش از حد طولانی است؛ آن را کوتاه‌تر کنید."));
        if (e.Kind == ProviderErrorKind.BadRequest)
            return ExecResult.Failed(new AiUnavailableException("مدل این درخواست را نپذیرفت."));
        if (e.Kind == ProviderErrorKind.Withheld)
            // what the provider's rules refuse of one model they refuse of the next: the person changes the text
            return ExecResult.Failed(new AiUnavailableException(visibleTextSent
                ? $"سرویس «{conn.ProviderName}» پاسخ را در میانه قطع کرد، چون محتوای آن را نپذیرفت."
                : $"سرویس «{conn.ProviderName}» به این متن پاسخ نداد، چون محتوای آن را نپذیرفت. متن را عوض کنید.") { Reached = true });
        if (visibleTextSent)
            return ExecResult.Failed(new AiUnavailableException("ارتباط با مدل در میانهٔ پاسخ قطع شد؛ دوباره تلاش کنید."));
        if (e.Daily)
        {
            // the model's calls of today are used up: it rests until the provider counts anew, and the next model of the chain
            // (or the next provider) takes the call
            var until = GoogleApi.NextReset(time.GetUtcNow());
            var message = $"سهمیهٔ امروز سرویس «{conn.ProviderName}» تمام شده است؛ از ساعت {TehranClock.Format(until.UtcDateTime, "HH:mm")} به وقت تهران دوباره پاسخ می‌دهد.";
            conn.Breaker.Rest(until, message, e.Message);
            return ExecResult.Fallback(new AiUnavailableException(message));
        }
        if (e.Kind == ProviderErrorKind.RateLimited && conn.Chain && Another(batch[0], conn.TargetId))
        {
            // refused for a minute, with another model of the chain at hand: the call goes there instead of waiting here
            conn.Breaker.Rest(e.RetryAfter is { } pause ? time.GetUtcNow() + pause : null, $"سرویس «{conn.ProviderName}» اکنون شلوغ است؛ کمی بعد دوباره تلاش کنید.", e.Message);
            return ExecResult.Fallback(new AiBusyException(30, AiScheduler.Overloaded));
        }
        if (e.Kind == ProviderErrorKind.RateLimited)
        {
            // the provider's own Retry-After (the scheduler waits that long before the next attempt; the caller hears it
            // when the attempts run out)
            var wait = e.RetryAfter is { } ra ? (int)Math.Clamp(Math.Ceiling(ra.TotalSeconds), 1, 600) : 10;
            return ExecResult.Retry(new AiBusyException(wait, AiScheduler.Overloaded), e.RetryAfter);
        }
        return ExecResult.Fallback(new AiUnavailableException("سرویس مدل پاسخ نداد؛ کمی بعد دوباره تلاش کنید."));
    }

    /// <summary>Is there another target this call may still go to?</summary>
    private bool Another(WorkItem item, string targetId) =>
        item.Candidates.Any(c => c.Id != targetId && !item.Tried.Contains(c.Id) && router.Spec(c.Id) is { } spec && spec.Availability().State != TargetState.Unavailable);

    // ------------------------------------------------------------------------------------------------ chat

    private async Task<ExecResult> Chat(TargetConnection conn, ChatWork item, CancellationToken ct)
    {
        item.Provider = conn.ProviderName;
        item.Model = conn.Model;
        var request = item.Request;
        var messages = Redact(conn) ? Redactor.Redact(request.Messages) : request.Messages.ToList();
        var maxTokens = Math.Max(16, request.MaxTokens);
        if (conn.ContextTokens > 0)
        {
            // keep prompt + answer inside the slot's context: shorter answer first, then a shorter prompt
            var room = conn.ContextTokens - 32;
            var prompt = TokenEstimator.Estimate(messages);
            if (prompt + maxTokens > room)
            {
                maxTokens = Math.Max(Math.Min(maxTokens, 256), room - prompt);
                if (prompt + maxTokens > room) messages = ContextFitter.Fit(messages, Math.Max(64, room - maxTokens));
            }
        }
        var call = new ChatCall(conn.Model, messages, request.Temperature, maxTokens, request.JsonSchema, request.Stop);
        var started = time.GetTimestamp();
        TimeSpan? first = null;
        var think = new ThinkFilter();
        var text = new StringBuilder();
        var generated = new StringBuilder(); // everything the model wrote, hidden reasoning included
        int tokensIn = 0, tokensOut = 0;
        var answered = false;
        var completed = false;
        try
        {
            await foreach (var ev in conn.Client.ChatStream(call, conn.Caps, Stall, ct, FirstByte(conn)))
            {
                answered = true;
                switch (ev)
                {
                    case TextEvent t:
                        first ??= time.GetElapsedTime(started);
                        generated.Append(t.Text);
                        if (t.Reasoning) break;
                        var visible = think.Push(t.Text);
                        if (visible.Length == 0) break;
                        text.Append(visible);
                        item.EmitText(visible);
                        break;
                    case UsageEvent u:
                        tokensIn = u.PromptTokens;
                        tokensOut = u.CompletionTokens;
                        break;
                }
            }
            var rest = think.Flush();
            if (rest.Length > 0)
            {
                text.Append(rest);
                item.EmitText(rest);
            }
            completed = true;
        }
        catch (ProviderException e) when (!ct.IsCancellationRequested)
        {
            return OnError(e, conn, [item], item.Visible && item.EmittedText);
        }
        finally
        {
            // a call that ends early still used the model (quota and ai.usage): the prompt once the provider worked on
            // it — it answered, or the caller or the deadline gave up waiting — and what it wrote until then
            if (!completed && (answered || ct.IsCancellationRequested))
            {
                item.TokensIn += tokensIn > 0 ? tokensIn : TokenEstimator.Estimate(messages);
                item.TokensOut += tokensOut > 0 ? tokensOut : TokenEstimator.Estimate(generated.ToString());
            }
        }
        conn.Breaker.Success();
        var total = time.GetElapsedTime(started);
        var content = text.ToString();
        // nobody watched this answer arrive: reasoning whose opening tag the chat template put in the prompt
        // ("…</think>answer", servers without a reasoning parser) is cut from the whole text, so it never reaches a stored
        // summary or the JSON parser (a stream shows text as it comes; its filter cannot take it back)
        if (!item.Visible) content = ThinkFilter.Strip(content);
        var promptTokens = tokensIn > 0 ? tokensIn : TokenEstimator.Estimate(messages);
        var answerTokens = tokensOut > 0 ? tokensOut : TokenEstimator.Estimate(generated.ToString());
        // attempts on other providers before this one count too (they also used a model)
        item.TokensIn += promptTokens;
        item.TokensOut += answerTokens;
        item.FirstToken = first ?? total;
        var queue = (item.StartedAt ?? time.GetUtcNow()) - item.EnqueuedAt;
        var result = new ChatResult(content, promptTokens, answerTokens, conn.Model, conn.ProviderName, queue, total);
        if (string.IsNullOrWhiteSpace(content))
        {
            // the model said nothing (its thinking took all its room, or the provider held the answer back without saying so).
            // Another model may have a word. Without one, whoever watches is told; who reads the whole answer gets it as it is
            // and knows what it is worth: a prompt may ask for nothing, a job asks again later, JSON is asked for once more (but
            // not after another model has failed: no JSON is an empty text, and the second round would find the same)
            if (!item.Visible && request.JsonSchema is null) item.SetResult(result);
            var nothing = new AiUnavailableException("مدل پاسخی ننوشت؛ دوباره تلاش کنید یا متن را کوتاه‌تر کنید.");
            if (Another(item, conn.TargetId)) return ExecResult.Fallback(nothing);
            if (item.Visible) return ExecResult.Failed(nothing);
        }
        item.SetResult(result);
        return ExecResult.Ok(new ExecSample(item.FirstToken.Value, total, promptTokens, answerTokens));
    }

    // ------------------------------------------------------------------------------------------------ embeddings

    private async Task<ExecResult> Embed(TargetConnection conn, List<EmbedWork> batch, CancellationToken ct)
    {
        var redact = Redact(conn);
        var limit = conn.ContextTokens > 0 ? conn.ContextTokens - 8 : 0;
        // one request for the whole batch; a text several callers sent goes once (Google embeds a search otherwise than a
        // document, so there the two are two texts)
        var tells = conn.Client.Flavor == ProviderFlavor.Google;
        var unique = new List<string>();
        var queries = new List<bool>();
        var index = new Dictionary<(string Text, bool Query), int>();
        foreach (var item in batch)
            foreach (var text in item.Texts)
                if (index.TryAdd((text, tells && item.Query), unique.Count))
                {
                    unique.Add(Prepare(text, redact, limit));
                    queries.Add(tells && item.Query);
                }
        var started = time.GetTimestamp();
        float[][] vectors;
        int tokens;
        try { (vectors, tokens) = await conn.Client.Embed(conn.Model, unique, ct, FirstByte(conn), queries); }
        catch (ProviderException e) when (!ct.IsCancellationRequested) { return OnError(e, conn, batch, false); }
        conn.Breaker.Success();
        var dims = vectors[0].Length;
        if (vectors.Any(v => v.Length != dims))
            return ExecResult.Fallback(new AiUnavailableException("اندازهٔ بردارهای سرویس embedding یکسان نیست."));
        await router.LearnDims(conn.Model, dims);
        var total = time.GetElapsedTime(started);
        var perToken = tokens > 0 ? tokens / (double)Math.Max(1, unique.Sum(TokenEstimator.Estimate)) : 1;
        foreach (var item in batch)
        {
            item.Provider = conn.ProviderName;
            item.Model = conn.Model;
            item.TokensIn = (int)Math.Ceiling(item.Texts.Sum(TokenEstimator.Estimate) * perToken);
            item.FirstToken = total;
            item.SetResult(item.Texts.Select(t => vectors[index[(t, tells && item.Query)]]).ToArray());
        }
        return ExecResult.Ok(new ExecSample(total, total, Math.Max(tokens, 1), 0));
    }

    /// <summary>Masks identifiers for external providers and cuts a text longer than the model's input window.</summary>
    private static string Prepare(string text, bool redact, int limitTokens)
    {
        var s = redact ? Redactor.Redact(text) : text;
        if (limitTokens <= 0) return s;
        var estimate = TokenEstimator.Estimate(s);
        if (estimate <= limitTokens) return s;
        return s[..Math.Max(1, (int)(s.Length * (limitTokens / (double)estimate) * 0.95))];
    }

    // ------------------------------------------------------------------------------------------------ rerank

    private async Task<ExecResult> Rerank(TargetConnection conn, RerankWork item, CancellationToken ct)
    {
        var redact = Redact(conn);
        var limit = conn.ContextTokens > 0 ? conn.ContextTokens - 8 : 0;
        var query = Prepare(item.Query, redact, limit / 4);
        var docs = item.Documents.Select(d => Prepare(d, redact, limit > 0 ? Math.Max(32, limit - TokenEstimator.Estimate(query) - 8) : 0)).ToList();
        var started = time.GetTimestamp();
        double[] scores;
        try { scores = await conn.Client.Rerank(conn.Model, query, docs, conn.Caps, ct, FirstByte(conn)); }
        catch (ProviderException e) when (!ct.IsCancellationRequested) { return OnError(e, conn, [item], false); }
        conn.Breaker.Success();
        var total = time.GetElapsedTime(started);
        item.Provider = conn.ProviderName;
        item.Model = conn.Model;
        item.TokensIn = TokenEstimator.Estimate(query) * docs.Count + docs.Sum(TokenEstimator.Estimate);
        item.FirstToken = total;
        item.SetResult(scores);
        return ExecResult.Ok(new ExecSample(total, total, item.TokensIn, 0));
    }
}
