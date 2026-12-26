using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Raval.Core.Ai;
using Raval.Core.Http;

namespace Raval.Modules.Ai;

/// <summary>
/// Writes an AI stream as server-sent events in the shape the web app's <c>streamSse</c> and <c>AiStreamView</c>
/// read: <c>{type:"queue",state,position,eta}</c>, <c>{type:"delta",text}</c>,
/// <c>{type:"final",model,provider,tokensIn,tokensOut,queueMs,durationMs,…}</c>, <c>{type:"error",status,code,title,retryAfter}</c>.
/// Refusals before the first event (busy, quota, unavailable) stay normal HTTP errors (429 with Retry-After, 503),
/// so callers can show the non-AI path; a comment line every 15 s keeps proxies from closing a waiting stream.
/// Other modules use it for their own streamed answers (e.g. RAG) and may add fields to the final event.
/// </summary>
public static class AiSse
{
    public static async Task Write(HttpContext http, IAsyncEnumerable<AiDelta> deltas, CancellationToken ct, Func<ChatResult, object?>? finalExtra = null)
    {
        await using var e = deltas.GetAsyncEnumerator(ct);
        // admission: exceptions here become problem+json (the response has not started)
        var has = await e.MoveNextAsync();
        var res = http.Response;
        res.StatusCode = StatusCodes.Status200OK;
        res.ContentType = "text/event-stream; charset=utf-8";
        res.Headers.CacheControl = "no-cache, no-transform";
        res.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        await res.StartAsync(ct);
        var gate = new SemaphoreSlim(1, 1);
        async Task Send(string chunk)
        {
            await gate.WaitAsync(ct);
            try
            {
                await res.WriteAsync(chunk, ct);
                await res.Body.FlushAsync(ct);
            }
            finally { gate.Release(); }
        }
        Task Event(object payload) => Send("data: " + JsonSerializer.Serialize(payload, Json.Options) + "\n\n");

        using var stopPing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var ping = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
            try { while (await timer.WaitForNextTickAsync(stopPing.Token)) await Send(": ping\n\n"); }
            catch (OperationCanceledException) { }
            catch (Exception) { /* client gone */ }
        });
        try
        {
            while (has)
            {
                var d = e.Current;
                if (d.Queue is { } q) await Event(new { type = "queue", state = q.State, position = q.Position, eta = q.EstimatedWaitSeconds });
                if (d.Text is { Length: > 0 } t) await Event(new { type = "delta", text = t });
                if (d.Final is { } f)
                    await Event(new
                    {
                        type = "final", model = f.Model, provider = f.Provider, tokensIn = f.TokensIn, tokensOut = f.TokensOut,
                        queueMs = (int)f.QueueTime.TotalMilliseconds, durationMs = (int)f.Duration.TotalMilliseconds,
                        extra = finalExtra?.Invoke(f),
                    });
                has = await e.MoveNextAsync();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the person left: the call was cancelled */ }
        catch (Exception ex)
        {
            var (status, code, title, _, extra) = ErrorHandling.Map(ex);
            int? retryAfter = ex is AiBusyException busy ? busy.RetryAfterSeconds : null;
            try { await Event(new { type = "error", status, code, title, retryAfter, extra }); }
            catch { /* client gone */ }
        }
        finally
        {
            stopPing.Cancel();
            try { await ping; } catch { }
        }
    }
}
