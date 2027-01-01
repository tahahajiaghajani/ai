using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Ai;

namespace Raval.Modules.Ai.Providers;

/// <summary>llama.cpp's llama-server (structured output through its native "json_schema" field, /health, /tokenize,
/// /rerank), Google AI Studio (<see cref="GoogleApi"/>) or any other OpenAI-compatible server (response_format, falling back
/// to JSON instructions).</summary>
public enum ProviderFlavor { LlamaCpp, OpenAi, Google }

public enum ProviderErrorKind { Transport, Timeout, Auth, NotFound, BadRequest, ContextLength, Withheld, RateLimited, Server, Protocol }

/// <summary>A failed provider call. <see cref="IsProviderFault"/> errors count against the circuit breaker and fall
/// back to the next provider; bad requests do not (another provider would refuse them too).</summary>
public sealed class ProviderException(ProviderErrorKind kind, string message, int? status = null, Exception? inner = null)
    : Exception(message, inner)
{
    public ProviderErrorKind Kind { get; } = kind;
    public int? Status { get; } = status;
    /// <summary>When the provider asked to be called again (Retry-After of a 429 or 503).</summary>
    public TimeSpan? RetryAfter { get; init; }
    /// <summary>A rate limit of the day: the model takes no more calls until the provider counts anew.</summary>
    public bool Daily { get; init; }
    /// <summary>The account's plan does not have the model: waiting does not help.</summary>
    public bool NotInPlan { get; init; }
    public bool IsProviderFault => Kind is not (ProviderErrorKind.BadRequest or ProviderErrorKind.ContextLength or ProviderErrorKind.Withheld or ProviderErrorKind.RateLimited);
    /// <summary>Would the same call be answered later, with nothing changed (a used-up quota, a busy or silent server)?</summary>
    public bool Passes => !NotInPlan && Kind is ProviderErrorKind.RateLimited or ProviderErrorKind.Server or ProviderErrorKind.Timeout or ProviderErrorKind.Transport;
}

internal sealed record ChatCall(string Model, IReadOnlyList<ChatMessage> Messages, double Temperature, int MaxTokens, JsonNode? JsonSchema, IReadOnlyList<string>? Stop);

internal abstract record StreamEvent;
/// <summary>Text of the answer; <see cref="Reasoning"/> = the model's hidden reasoning channel (not shown).</summary>
internal sealed record TextEvent(string Text, bool Reasoning = false) : StreamEvent;
internal sealed record UsageEvent(int PromptTokens, int CompletionTokens) : StreamEvent;
/// <summary>The model has begun to answer: the first piece of its answer came, perhaps without a word yet, and was no error.</summary>
internal sealed record BegunEvent : StreamEvent;

public enum HealthState { Ready, Loading, Down }

public sealed record HealthResult(HealthState State, string? Message = null);

/// <summary>What a provider turned out to support (learned at run time, shared by its targets).</summary>
internal sealed class ProviderCaps
{
    private volatile bool _refused;
    /// <summary>What single models and schemas were refused for (Google: see <see cref="GoogleApi"/>), by name and by key.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _without = new(StringComparer.Ordinal);

    /// <summary>The provider's setting: auto (response_format, instructions after a refusal) | on (always
    /// response_format) | off (always instructions).</summary>
    public volatile string Mode = "auto";
    /// <summary>Rerank path that answered (llama.cpp: /v1/rerank or /rerank; others /v1/rerank or /rerank).</summary>
    public volatile string? RerankPath;

    /// <summary>Send the schema as instructions instead of response_format.</summary>
    public bool UseInstructions => Mode == "off" || (Mode != "on" && _refused);
    /// <summary>May a refused response_format be retried with instructions?</summary>
    public bool MayFallBack => Mode == "auto";
    public void Refused() => _refused = true;

    /// <summary>Schemas kept at most: a caller that makes a schema per call must not fill the memory.</summary>
    private const int MostRefusals = 500;

    /// <summary>Was this schema (its key) or option of a model refused before?</summary>
    public bool Without(string what) => _without.ContainsKey(what);
    public void GoWithout(string what)
    {
        if (_without.Count < MostRefusals) _without[what] = true;
    }
}

/// <summary>
/// HTTP client of the OpenAI-compatible protocol: /v1/chat/completions (always streamed: first-token timing, early
/// cancellation, usage from the last chunk), /v1/embeddings, rerank, /v1/models, plus llama.cpp's /health and
/// /tokenize. The base URL may end in /v1 or not. Errors become <see cref="ProviderException"/>.
/// </summary>
internal sealed class OpenAiClient
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly Func<HttpClient> _http;
    private readonly string? _apiKey;

    public OpenAiClient(Func<HttpClient> http, string baseUrl, string? apiKey, ProviderFlavor flavor)
    {
        _http = http;
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        Flavor = flavor;
        Root = flavor == ProviderFlavor.Google ? GoogleApi.Root(Address(baseUrl)) : NormalizeRoot(baseUrl);
    }

    public Uri Root { get; }
    public ProviderFlavor Flavor { get; }

    private static Uri Address(string? baseUrl)
    {
        var s = (baseUrl ?? "").Trim();
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || (u.Scheme != Uri.UriSchemeHttp && u.Scheme != Uri.UriSchemeHttps))
            throw new ProviderException(ProviderErrorKind.BadRequest, "نشانی سرویس باید با http:// یا https:// شروع شود.");
        return u;
    }

    public static Uri NormalizeRoot(string baseUrl)
    {
        var u = Address(baseUrl);
        var path = u.AbsolutePath.TrimEnd('/');
        if (path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) path = path[..^3];
        var b = new UriBuilder(u) { Path = path + "/", Query = "", Fragment = "" };
        return b.Uri;
    }

    private Uri Url(string path) => new(Root, path.TrimStart('/'));

    /// <summary>The path of an OpenAI call: everywhere under <c>v1/</c> but at Google, whose root ends in <c>openai/</c>.</summary>
    private string Path(string path) => Flavor == ProviderFlavor.Google ? path : "v1/" + path;

    private HttpRequestMessage Request(HttpMethod method, string path, object? body = null)
    {
        var req = new HttpRequestMessage(method, Url(path));
        if (_apiKey is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
        if (body is not null)
            req.Content = new StringContent(body is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(body, Web), Encoding.UTF8, "application/json");
        return req;
    }

    /// <param name="firstByteTimeout">Longest wait for the response (its headers; the whole body with
    /// <see cref="HttpCompletionOption.ResponseContentRead"/>): a provider that accepts the request and sends nothing is a
    /// provider fault (<see cref="ProviderErrorKind.Timeout"/>) instead of holding the call until its deadline.</param>
    private async Task<HttpResponseMessage> Send(HttpRequestMessage req, HttpCompletionOption option, CancellationToken ct, TimeSpan? firstByteTimeout = null)
    {
        using var limit = firstByteTimeout is { } t && t > TimeSpan.Zero ? CancellationTokenSource.CreateLinkedTokenSource(ct) : null;
        limit?.CancelAfter(firstByteTimeout!.Value);
        try { return await _http().SendAsync(req, option, limit?.Token ?? ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException e) { throw new ProviderException(ProviderErrorKind.Timeout, "سرویس مدل در زمان مقرر پاسخ نداد.", null, e); }
        catch (HttpRequestException e) { throw new ProviderException(ProviderErrorKind.Transport, $"اتصال به سرویس مدل برقرار نشد ({e.Message}).", null, e); }
    }

    /// <param name="model">the model the call was for (Google's messages name it)</param>
    private async Task<ProviderException> Error(HttpResponseMessage resp, CancellationToken ct, string? model = null)
    {
        string body;
        try { body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch { body = ""; }
        if (Flavor == ProviderFlavor.Google) return GoogleApi.Explain((int)resp.StatusCode, body, model, RetryAfter(resp));
        var message = ExtractMessage(body) ?? resp.ReasonPhrase ?? "";
        if (message.Length > 400) message = message[..400];
        var status = (int)resp.StatusCode;
        var kind = resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => ProviderErrorKind.Auth,
            HttpStatusCode.NotFound => ProviderErrorKind.NotFound,
            HttpStatusCode.TooManyRequests => ProviderErrorKind.RateLimited,
            HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestEntityTooLarge =>
                IsContextError(message) ? ProviderErrorKind.ContextLength : ProviderErrorKind.BadRequest,
            _ when status >= 500 => ProviderErrorKind.Server,
            _ => ProviderErrorKind.Protocol,
        };
        return new ProviderException(kind, $"HTTP {status}: {message}", status) { RetryAfter = RetryAfter(resp) };
    }

    /// <summary>Retry-After as seconds or as a date (RFC 9110), when the provider sent one.</summary>
    private static TimeSpan? RetryAfter(HttpResponseMessage resp)
    {
        if (resp.Headers.RetryAfter is not { } h) return null;
        var wait = h.Delta ?? (h.Date is { } at ? at - DateTimeOffset.UtcNow : null);
        return wait is { } w ? (w < TimeSpan.Zero ? TimeSpan.Zero : w) : null;
    }

    /// <summary>Does a refusal say the request is too long (llama.cpp, vLLM, OpenAI, TGI's "inputs tokens +
    /// max_new_tokens must be &lt;= …", "prompt is too long", "too many tokens")?</summary>
    internal static bool IsContextError(string message)
    {
        bool Has(string s) => message.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("context") && (Has("exceed") || Has("length") || Has("too long") || Has("too large") || Has("window") || Has("overflow"))) return true;
        return Has("max_new_tokens") || Has("too many tokens") || Has("token limit")
            || (Has("prompt") || Has("input")) && (Has("too long") || Has("too large"));
    }

    private static string? ExtractMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            var n = JsonNode.Parse(body);
            if (n is JsonArray { Count: > 0 } list) n = list[0];
            return n?["error"] switch
            {
                JsonObject o => o["message"]?.GetValue<string>(),
                JsonValue v => v.ToString(),
                _ => n?["message"]?.GetValue<string>() ?? n?["detail"]?.ToString(),
            } ?? body;
        }
        catch { return body; }
    }

    // ------------------------------------------------------------------------------------------------ chat

    /// <param name="effort">Google: ask for little thinking</param>
    internal JsonObject ChatBody(ChatCall call, bool schemaAsInstructions, bool effort = true)
    {
        var messages = call.Messages.ToList();
        if (call.JsonSchema is not null && schemaAsInstructions)
            messages.Add(ChatMessage.System("پاسخ را فقط و فقط به صورت یک JSON معتبر مطابق این ساختار (JSON Schema) بنویس، بدون هیچ توضیح یا متن دیگری:\n"
                + call.JsonSchema.ToJsonString()));
        if (Flavor == ProviderFlavor.Google) return GoogleApi.ChatBody(call, messages, schemaAsInstructions, effort);
        var body = new JsonObject
        {
            ["model"] = call.Model,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            ["temperature"] = call.Temperature,
            ["max_tokens"] = call.MaxTokens,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (call.Stop is { Count: > 0 } stop) body["stop"] = new JsonArray(stop.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
        if (call.JsonSchema is not null && !schemaAsInstructions)
        {
            if (Flavor == ProviderFlavor.LlamaCpp) body["json_schema"] = call.JsonSchema.DeepClone();
            else body["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "result", ["schema"] = call.JsonSchema.DeepClone(), ["strict"] = true },
            };
        }
        return body;
    }

    /// <summary>Streams one chat completion. With a JSON schema a server that refuses response_format is asked again
    /// with the schema as instructions (remembered in <paramref name="caps"/>). <paramref name="stallTimeout"/> bounds
    /// the silence between lines of the answer, <paramref name="firstByteTimeout"/> the wait for the response headers
    /// (null: no limit — llama.cpp sends them only after reading the whole prompt).</summary>
    public async IAsyncEnumerable<StreamEvent> ChatStream(ChatCall call, ProviderCaps caps, TimeSpan stallTimeout, [EnumeratorCancellation] CancellationToken ct,
        TimeSpan? firstByteTimeout = null)
    {
        var resp = await OpenChat(call, caps, ct, firstByteTimeout).ConfigureAwait(false);
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var mediaType = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                // a server that ignored "stream": one JSON completion
                var whole = await ReadAll(resp, ct).ConfigureAwait(false);
                ThrowGoogleError(whole, call.Model);
                foreach (var e in ParseCompletion(whole)) yield return e;
                yield break;
            }
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var data = new StringBuilder();
            var begun = false;
            while (true)
            {
                var line = await ReadLine(reader, stall, stallTimeout, ct).ConfigureAwait(false);
                if (line is null) break;
                if (line.Length == 0)
                {
                    if (data.Length == 0) continue;
                    var payload = data.ToString();
                    data.Clear();
                    if (payload == "[DONE]") yield break;
                    ThrowGoogleError(payload, call.Model);
                    foreach (var e in ParseChunk(payload)) yield return e;
                    if (!begun) yield return new BegunEvent();
                    begun = true;
                    continue;
                }
                if (line.StartsWith(':')) continue;
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    if (data.Length > 0) data.Append('\n');
                    data.Append(line.AsSpan(5).TrimStart());
                }
            }
            if (data.Length > 0 && data.ToString() != "[DONE]")
            {
                ThrowGoogleError(data.ToString(), call.Model);
                foreach (var e in ParseChunk(data.ToString())) yield return e;
            }
        }
        finally { resp.Dispose(); }
    }

    /// <summary>An error Google sends inside an answer that began well (a quota, an overloaded model) means what the same one
    /// means as an answer of its own.</summary>
    private void ThrowGoogleError(string payload, string model)
    {
        if (Flavor == ProviderFlavor.Google && payload.Contains("\"error\"", StringComparison.Ordinal) && HasError(payload)) throw GoogleApi.Explain(0, payload, model);
    }

    private static bool HasError(string payload)
    {
        try
        {
            var n = JsonNode.Parse(payload);
            if (n is JsonArray { Count: > 0 } list) n = list[0];
            return n is JsonObject o && o["error"] is not null;
        }
        catch (JsonException) { return false; }
    }

    /// <summary>Google: a model that does not know the thinking option is asked without it, a schema Google cannot compile (too
    /// deep, too many branches) goes as instructions; both are remembered once an answer came — of that model, of that schema.</summary>
    private async Task<HttpResponseMessage> OpenGoogleChat(ChatCall call, ProviderCaps caps, CancellationToken ct, TimeSpan? firstByteTimeout)
    {
        var schema = call.JsonSchema is null ? null : "schema:" + GoogleApi.SchemaKey(call.JsonSchema);
        var thinking = "thinking:" + call.Model;
        var (refusedSchema, refusedThinking) = (false, false);
        while (true)
        {
            var instructions = schema is not null && (refusedSchema || caps.UseInstructions || caps.Without(schema));
            var effort = !refusedThinking && !caps.Without(thinking);
            var resp = await Send(Request(HttpMethod.Post, Path("chat/completions"), ChatBody(call, instructions, effort)),
                HttpCompletionOption.ResponseHeadersRead, ct, firstByteTimeout).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                if (refusedSchema) caps.GoWithout(schema!);
                if (refusedThinking) caps.GoWithout(thinking);
                return resp;
            }
            var err = await Error(resp, ct, call.Model).ConfigureAwait(false);
            resp.Dispose();
            if (err.Kind != ProviderErrorKind.BadRequest) throw err;
            if (effort && GoogleApi.IsAboutThinking(err.Message)) refusedThinking = true;
            else if (schema is not null && !instructions && caps.MayFallBack) refusedSchema = true;
            else throw err;
        }
    }

    private async Task<HttpResponseMessage> OpenChat(ChatCall call, ProviderCaps caps, CancellationToken ct, TimeSpan? firstByteTimeout)
    {
        if (Flavor == ProviderFlavor.Google) return await OpenGoogleChat(call, caps, ct, firstByteTimeout).ConfigureAwait(false);
        var instructions = call.JsonSchema is not null && Flavor == ProviderFlavor.OpenAi && caps.UseInstructions;
        var resp = await Send(Request(HttpMethod.Post, Path("chat/completions"), ChatBody(call, instructions)), HttpCompletionOption.ResponseHeadersRead, ct, firstByteTimeout).ConfigureAwait(false);
        if (resp.IsSuccessStatusCode) return resp;
        var err = await Error(resp, ct).ConfigureAwait(false);
        resp.Dispose();
        if (call.JsonSchema is not null && !instructions && Flavor == ProviderFlavor.OpenAi && err.Kind == ProviderErrorKind.BadRequest && caps.MayFallBack)
        {
            // maybe the server does not know response_format json_schema (older vLLM/TGI/Ollama builds): ask with
            // instructions, and remember it only when that is answered — a request refused both ways was refused for
            // another reason, and must not turn off schema-constrained output for every later call
            resp = await Send(Request(HttpMethod.Post, Path("chat/completions"), ChatBody(call, true)), HttpCompletionOption.ResponseHeadersRead, ct, firstByteTimeout).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                caps.Refused();
                return resp;
            }
            err = await Error(resp, ct).ConfigureAwait(false);
            resp.Dispose();
        }
        throw err;
    }

    private static async Task<string?> ReadLine(StreamReader reader, CancellationTokenSource stall, TimeSpan stallTimeout, CancellationToken ct)
    {
        stall.CancelAfter(stallTimeout > TimeSpan.Zero ? stallTimeout : TimeSpan.FromMinutes(5));
        try { return await reader.ReadLineAsync(stall.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (OperationCanceledException e) { throw new ProviderException(ProviderErrorKind.Timeout, "سرویس مدل در میانهٔ پاسخ متوقف شد.", null, e); }
        catch (Exception e) when (e is IOException or HttpRequestException or ObjectDisposedException)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            throw new ProviderException(ProviderErrorKind.Transport, "ارتباط با سرویس مدل قطع شد.", null, e);
        }
    }

    private static async Task<string> ReadAll(HttpResponseMessage resp, CancellationToken ct)
    {
        try { return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { throw new ProviderException(ProviderErrorKind.Transport, "ارتباط با سرویس مدل قطع شد.", null, e); }
    }

    internal static IEnumerable<StreamEvent> ParseChunk(string json)
    {
        JsonNode? n;
        try { n = JsonNode.Parse(json); }
        catch (JsonException e) { throw new ProviderException(ProviderErrorKind.Protocol, "پاسخ نامعتبر از سرویس مدل.", null, e); }
        if (n is JsonArray { Count: > 0 } list) n = list[0];
        if (n is null) yield break;
        if (n["error"] is { } error)
        {
            var msg = error is JsonObject o ? o["message"]?.ToString() ?? error.ToJsonString() : error.ToString();
            throw new ProviderException(IsContextError(msg) ? ProviderErrorKind.ContextLength : ProviderErrorKind.Server, msg);
        }
        if (n["choices"] is JsonArray { Count: > 0 } choices && choices[0] is JsonObject c)
        {
            var delta = c["delta"] as JsonObject ?? c["message"] as JsonObject;
            if (delta?["reasoning_content"] is JsonValue rv && rv.TryGetValue<string>(out var r) && r.Length > 0) yield return new TextEvent(r, Reasoning: true);
            if (delta?["content"] is JsonValue cv && cv.TryGetValue<string>(out var t) && t.Length > 0) yield return new TextEvent(t);
            else if (c["text"] is JsonValue tv && tv.TryGetValue<string>(out var t2) && t2.Length > 0) yield return new TextEvent(t2);
            RefuseWithheld(c);
        }
        if (n["usage"] is JsonObject u)
        {
            var pin = Int(u["prompt_tokens"]);
            var pout = Int(u["completion_tokens"]);
            if (pin > 0 || pout > 0) yield return new UsageEvent(pin, pout);
        }
        else if (n["timings"] is JsonObject tm && (Int(tm["prompt_n"]) > 0 || Int(tm["predicted_n"]) > 0))
            yield return new UsageEvent(Int(tm["prompt_n"]), Int(tm["predicted_n"]));
    }

    internal static IEnumerable<StreamEvent> ParseCompletion(string json)
    {
        JsonNode? n;
        try { n = JsonNode.Parse(json); }
        catch (JsonException e) { throw new ProviderException(ProviderErrorKind.Protocol, "پاسخ نامعتبر از سرویس مدل.", null, e); }
        var list = new List<StreamEvent>();
        if (n?["choices"] is JsonArray { Count: > 0 } choices && choices[0]?["message"] is JsonObject m)
        {
            if (m["reasoning_content"] is JsonValue rv && rv.TryGetValue<string>(out var r) && r.Length > 0) list.Add(new TextEvent(r, true));
            if (m["content"] is JsonValue cv && cv.TryGetValue<string>(out var t)) list.Add(new TextEvent(t));
            RefuseWithheld(choices[0]!);
        }
        if (n?["usage"] is JsonObject u) list.Add(new UsageEvent(Int(u["prompt_tokens"]), Int(u["completion_tokens"])));
        return list;
    }

    /// <summary>An answer the provider's rules on content ended (<c>finish_reason</c>: <c>content_filter</c>, at Google with its own
    /// reason after it) is no answer, however much of it came.</summary>
    private static void RefuseWithheld(JsonNode choice)
    {
        if (choice["finish_reason"] is JsonValue v && v.TryGetValue<string>(out var reason) && reason.StartsWith("content_filter", StringComparison.OrdinalIgnoreCase))
            throw new ProviderException(ProviderErrorKind.Withheld, $"سرویس مدل محتوای این متن را نپذیرفت ({reason}).");
    }

    private static int Int(JsonNode? n)
    {
        if (n is not JsonValue v) return 0;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<long>(out var l)) return (int)Math.Min(int.MaxValue, l);
        if (v.TryGetValue<double>(out var d)) return (int)d;
        return 0;
    }

    // ------------------------------------------------------------------------------------------------ embeddings, rerank

    /// <param name="timeout">Longest wait for the whole response (null: none); expiry is a provider fault.</param>
    /// <param name="queries">Google: which of the texts are searches, not documents (null: none).</param>
    public async Task<(float[][] Vectors, int Tokens)> Embed(string model, IReadOnlyList<string> inputs, CancellationToken ct, TimeSpan? timeout = null,
        IReadOnlyList<bool>? queries = null)
    {
        if (Flavor == ProviderFlavor.Google) return await EmbedAtGoogle(model, inputs, queries, ct, timeout).ConfigureAwait(false);
        var body = new JsonObject
        {
            ["model"] = model,
            ["input"] = new JsonArray(inputs.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            ["encoding_format"] = "float",
        };
        using var resp = await Send(Request(HttpMethod.Post, Path("embeddings"), body), HttpCompletionOption.ResponseContentRead, ct, timeout).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw await Error(resp, ct).ConfigureAwait(false);
        var n = Parse(await ReadAll(resp, ct).ConfigureAwait(false));
        if (n?["data"] is not JsonArray data || data.Count != inputs.Count)
            throw new ProviderException(ProviderErrorKind.Protocol, "تعداد بردارهای پاسخ با ورودی برابر نیست.");
        var vectors = new float[inputs.Count][];
        for (var i = 0; i < data.Count; i++)
        {
            var item = data[i] as JsonObject ?? throw new ProviderException(ProviderErrorKind.Protocol, "پاسخ نامعتبر از سرویس embedding.");
            var index = item["index"] is JsonValue iv && iv.TryGetValue<int>(out var ix) ? ix : i;
            if (index < 0 || index >= vectors.Length || item["embedding"] is not JsonArray e)
                throw new ProviderException(ProviderErrorKind.Protocol, "پاسخ نامعتبر از سرویس embedding.");
            // llama.cpp with pooling "none" returns one vector per token: take the first (pooled models return one)
            var arr = e.Count > 0 && e[0] is JsonArray inner ? inner : e;
            vectors[index] = arr.Select(x => x!.GetValue<float>()).ToArray();
        }
        if (vectors.Any(v => v is null || v.Length == 0)) throw new ProviderException(ProviderErrorKind.Protocol, "بردار خالی از سرویس embedding.");
        var tokens = n["usage"] is JsonObject u ? Int(u["prompt_tokens"]) : 0;
        return (vectors, tokens);
    }

    private async Task<(float[][] Vectors, int Tokens)> EmbedAtGoogle(string model, IReadOnlyList<string> inputs, IReadOnlyList<bool>? queries,
        CancellationToken ct, TimeSpan? timeout)
    {
        var vectors = new List<float[]>(inputs.Count);
        var tokens = 0;
        for (var from = 0; from < inputs.Count; from += GoogleApi.EmbedBatch)
        {
            var count = Math.Min(GoogleApi.EmbedBatch, inputs.Count - from);
            // Google's own endpoint lies beside the compatible one and takes the key in a header of its own
            var req = Request(HttpMethod.Post, $"../models/{Uri.EscapeDataString(GoogleApi.Name(model))}:batchEmbedContents", GoogleApi.EmbedBody(model, inputs, queries, from, count));
            req.Headers.Authorization = null;
            if (_apiKey is not null) req.Headers.TryAddWithoutValidation("x-goog-api-key", _apiKey);
            using var resp = await Send(req, HttpCompletionOption.ResponseContentRead, ct, timeout).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw await Error(resp, ct, model).ConfigureAwait(false);
            var answer = Parse(await ReadAll(resp, ct).ConfigureAwait(false));
            var part = GoogleApi.Vectors(answer);
            if (part.Count != count) throw new ProviderException(ProviderErrorKind.Protocol, "تعداد بردارهای پاسخ با ورودی برابر نیست.");
            if (part.Any(v => v.Length != GoogleApi.Dimensions)) throw new ProviderException(ProviderErrorKind.Protocol, $"Google بردارهایی با اندازهٔ دیگر برگرداند (باید {GoogleApi.Dimensions} بعدی باشند).");
            vectors.AddRange(part);
            if (answer?["usageMetadata"] is JsonObject u) tokens += Int(u["promptTokenCount"]);
        }
        return ([.. vectors], tokens);
    }

    /// <param name="timeout">Longest wait for each response (null: none); expiry is a provider fault.</param>
    public async Task<double[]> Rerank(string model, string query, IReadOnlyList<string> documents, ProviderCaps caps, CancellationToken ct, TimeSpan? timeout = null)
    {
        var body = new JsonObject
        {
            ["model"] = model,
            ["query"] = query,
            ["documents"] = new JsonArray(documents.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray()),
            ["top_n"] = documents.Count,
        };
        string[] paths = caps.RerankPath is { } known ? [known] : ["v1/rerank", "rerank", "v1/reranking"];
        ProviderException? last = null;
        foreach (var path in paths)
        {
            using var resp = await Send(Request(HttpMethod.Post, path, body.DeepClone()), HttpCompletionOption.ResponseContentRead, ct, timeout).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound && caps.RerankPath is null)
            {
                last = await Error(resp, ct).ConfigureAwait(false);
                continue;
            }
            if (!resp.IsSuccessStatusCode) throw await Error(resp, ct).ConfigureAwait(false);
            caps.RerankPath = path;
            var n = Parse(await ReadAll(resp, ct).ConfigureAwait(false));
            var results = n?["results"] as JsonArray ?? n?["data"] as JsonArray
                ?? throw new ProviderException(ProviderErrorKind.Protocol, "پاسخ نامعتبر از سرویس rerank.");
            var scores = Enumerable.Repeat(double.NegativeInfinity, documents.Count).ToArray();
            foreach (var r in results.OfType<JsonObject>())
            {
                var index = r["index"] is JsonValue iv && iv.TryGetValue<int>(out var ix) ? ix : -1;
                var score = r["relevance_score"] ?? r["score"];
                if (index >= 0 && index < scores.Length && score is JsonValue sv && sv.TryGetValue<double>(out var s)) scores[index] = s;
            }
            return scores;
        }
        throw last ?? new ProviderException(ProviderErrorKind.NotFound, "سرویس rerank پیدا نشد.");
    }

    private static JsonNode? Parse(string json)
    {
        try { return JsonNode.Parse(json); }
        catch (JsonException e) { throw new ProviderException(ProviderErrorKind.Protocol, "پاسخ نامعتبر از سرویس مدل.", null, e); }
    }

    // ------------------------------------------------------------------------------------------------ discovery

    public async Task<List<string>> Models(CancellationToken ct)
    {
        using var resp = await Send(Request(HttpMethod.Get, Path("models")), HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) throw await Error(resp, ct).ConfigureAwait(false);
        var n = Parse(await ReadAll(resp, ct).ConfigureAwait(false));
        var ids = new List<string>();
        if (n?["data"] is JsonArray data)
            foreach (var m in data.OfType<JsonObject>())
                if (m["id"]?.ToString() is { Length: > 0 } id) ids.Add(Flavor == ProviderFlavor.Google ? GoogleApi.Name(id) : id);
        return ids;
    }

    /// <summary>llama.cpp: 200 ready, 503 while the model loads.</summary>
    public async Task<HealthResult> Health(CancellationToken ct)
    {
        try
        {
            using var resp = await Send(Request(HttpMethod.Get, "health"), HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode) return new HealthResult(HealthState.Ready);
            var msg = ExtractMessage(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return resp.StatusCode == HttpStatusCode.ServiceUnavailable ? new HealthResult(HealthState.Loading, msg) : new HealthResult(HealthState.Down, msg);
        }
        catch (ProviderException e) { return new HealthResult(HealthState.Down, e.Message); }
    }

    /// <summary>llama.cpp's exact token count (null when the server has no /tokenize).</summary>
    public async Task<int?> Tokenize(string text, CancellationToken ct)
    {
        using var resp = await Send(Request(HttpMethod.Post, "tokenize", new JsonObject { ["content"] = text }), HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return Parse(await ReadAll(resp, ct).ConfigureAwait(false))?["tokens"] is JsonArray a ? a.Count : null;
    }
}
