using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

/// <summary>Behaviour of the mock model server (changeable at run time through POST /mock/config).</summary>
public sealed class MockConfig
{
    public string ChatModel { get; set; } = "mock-chat";
    public string EmbedModel { get; set; } = "mock-embed";
    /// <summary>Chat requests served at once; more are answered 429 with Retry-After.</summary>
    public int ChatCapacity { get; set; } = 2;
    /// <summary>Embedding requests served at once; more are answered 429.</summary>
    public int EmbedCapacity { get; set; } = 2;
    /// <summary>One pool for chat and embeddings together (a single GPU server hosting both models).</summary>
    public bool SharedCapacity { get; set; }
    public double TokensPerSecond { get; set; } = 25;
    public int AnswerTokens { get; set; } = 120;
    public int FirstTokenMs { get; set; } = 300;
    public double PrefillMsPerToken { get; set; } = 0.5;
    public int RetryAfterSeconds { get; set; } = 4;
    public int EmbedDims { get; set; } = 384;
    public int EmbedBaseMs { get; set; } = 40;
    public double EmbedMsPerText { get; set; } = 3;
}

/// <summary>
/// An OpenAI-compatible model server for load tests without a GPU: /v1/models, /v1/chat/completions (SSE streaming at
/// a fixed tokens-per-second, or one JSON answer; JSON-schema answers are synthesised from the schema), /v1/embeddings
/// (deterministic vectors). A fixed concurrency capacity per pool: a request over it is answered 429 with Retry-After.
/// It records the highest concurrency it saw, the 429s it sent, requests that came back before their Retry-After
/// (same body), streams the client abandoned and the max_tokens it was asked for.
/// </summary>
public sealed class MockLlm
{
    private readonly MockConfig _cfg;
    private int _chatInFlight, _embedInFlight;
    private int _maxChat, _maxEmbed, _maxTotal;
    private long _chatRequests, _embedRequests, _chatOk, _embedOk, _refused429Chat, _refused429Embed, _aborted, _earlyRetries, _retriesSeen;
    private long _embedTexts, _jsonAnswers, _streamed, _nonStreamed;
    private readonly ConcurrentDictionary<string, (DateTime At, int RetryAfter)> _refused = new();
    private Histogram _maxTokens = new(), _promptTokens = new(), _retryGapS = new(), _chatServiceMs = new();
    private readonly ConcurrentQueue<string> _timeline = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly ConcurrentDictionary<int, int> _concurrencyHist = new();

    public MockLlm(MockConfig cfg) => _cfg = cfg;

    public static async Task<int> RunStandalone(Options o)
    {
        var cfg = new MockConfig
        {
            ChatCapacity = o.Int("chat-capacity", 2),
            EmbedCapacity = o.Int("embed-capacity", 2),
            SharedCapacity = o.Flag("shared-capacity"),
            TokensPerSecond = o.Double("tps", 25),
            AnswerTokens = o.Int("answer-tokens", 120),
            FirstTokenMs = o.Int("first-token-ms", 300),
            RetryAfterSeconds = o.Int("retry-after", 4),
            EmbedDims = o.Int("dims", 384),
        };
        var port = o.Int("port", 18555);
        var mock = new MockLlm(cfg);
        await using var app = mock.Build(port);
        await app.StartAsync();
        Console.WriteLine($"mock LLM on http://127.0.0.1:{port}/v1 — chat capacity {cfg.ChatCapacity}, embed capacity {cfg.EmbedCapacity}" +
                          $"{(cfg.SharedCapacity ? " (shared)" : "")}, {cfg.TokensPerSecond} tok/s, {cfg.AnswerTokens} tokens per answer");
        var done = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
        await done.Task;
        await app.StopAsync();
        return 0;
    }

    public WebApplication Build(int port)
    {
        var b = WebApplication.CreateSlimBuilder();
        b.Logging.ClearProviders();
        b.WebHost.UseKestrel(k =>
        {
            k.ListenLocalhost(port);
            k.Limits.MaxConcurrentConnections = 10_000;
        });
        var app = b.Build();
        app.MapGet("/v1/models", () => Results.Json(new
        {
            @object = "list",
            data = new[] { new { id = _cfg.ChatModel, @object = "model", owned_by = "mock" }, new { id = _cfg.EmbedModel, @object = "model", owned_by = "mock" } },
        }));
        app.MapPost("/v1/chat/completions", (Delegate)Chat);
        app.MapPost("/v1/embeddings", (Delegate)Embeddings);
        app.MapGet("/mock/stats", () => Results.Json(Stats()));
        app.MapPost("/mock/config", async (HttpContext ctx) =>
        {
            var patch = await JsonNode.ParseAsync(ctx.Request.Body);
            if (patch?["chatCapacity"] is { } cc) _cfg.ChatCapacity = cc.GetValue<int>();
            if (patch?["embedCapacity"] is { } ec) _cfg.EmbedCapacity = ec.GetValue<int>();
            if (patch?["sharedCapacity"] is { } sc) _cfg.SharedCapacity = sc.GetValue<bool>();
            if (patch?["tokensPerSecond"] is { } tps) _cfg.TokensPerSecond = tps.GetValue<double>();
            if (patch?["answerTokens"] is { } at) _cfg.AnswerTokens = at.GetValue<int>();
            if (patch?["retryAfterSeconds"] is { } ra) _cfg.RetryAfterSeconds = ra.GetValue<int>();
            Event($"config {patch?.ToJsonString()}");
            return Results.Json(_cfg);
        });
        app.MapPost("/mock/reset", () =>
        {
            Reset();
            return Results.Json(Stats());
        });
        return app;
    }

    private void Reset()
    {
        _maxChat = _maxEmbed = _maxTotal = 0;
        _chatRequests = _embedRequests = _chatOk = _embedOk = _refused429Chat = _refused429Embed = _aborted = _earlyRetries = _retriesSeen = 0;
        _embedTexts = _jsonAnswers = _streamed = _nonStreamed = 0;
        _refused.Clear();
        _concurrencyHist.Clear();
        while (_timeline.TryDequeue(out _)) { }
        _maxTokens = new();
        _promptTokens = new();
        _retryGapS = new();
        _chatServiceMs = new();
    }

    private void Event(string s)
    {
        if (_timeline.Count < 400) _timeline.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} {s}");
    }

    private JsonObject Stats() => new()
    {
        ["config"] = JsonSerializer.SerializeToNode(_cfg),
        ["chatInFlight"] = Volatile.Read(ref _chatInFlight),
        ["embedInFlight"] = Volatile.Read(ref _embedInFlight),
        ["maxChatConcurrency"] = _maxChat,
        ["maxEmbedConcurrency"] = _maxEmbed,
        ["maxTotalConcurrency"] = _maxTotal,
        ["chatRequests"] = Interlocked.Read(ref _chatRequests),
        ["chatOk"] = Interlocked.Read(ref _chatOk),
        ["chat429"] = Interlocked.Read(ref _refused429Chat),
        ["embedRequests"] = Interlocked.Read(ref _embedRequests),
        ["embedOk"] = Interlocked.Read(ref _embedOk),
        ["embed429"] = Interlocked.Read(ref _refused429Embed),
        ["embedTexts"] = Interlocked.Read(ref _embedTexts),
        ["streamsAbortedByClient"] = Interlocked.Read(ref _aborted),
        ["retriesOfRefusedBody"] = Interlocked.Read(ref _retriesSeen),
        ["retriesBeforeRetryAfter"] = Interlocked.Read(ref _earlyRetries),
        ["retryGapSeconds"] = HistJson(_retryGapS),
        ["maxTokensAsked"] = HistJson(_maxTokens),
        ["promptTokens"] = HistJson(_promptTokens),
        ["chatServiceMs"] = HistJson(_chatServiceMs),
        ["jsonAnswers"] = Interlocked.Read(ref _jsonAnswers),
        ["streamed"] = Interlocked.Read(ref _streamed),
        ["nonStreamed"] = Interlocked.Read(ref _nonStreamed),
        ["chatConcurrencyAtStart"] = new JsonObject(_concurrencyHist.OrderBy(k => k.Key).Select(k => KeyValuePair.Create(k.Key.ToString(), (JsonNode?)k.Value))),
        ["events"] = new JsonArray(_timeline.TakeLast(60).Select(s => (JsonNode?)s).ToArray()),
    };

    private static JsonObject HistJson(Histogram h) => new()
    {
        ["n"] = h.Count, ["mean"] = Math.Round(h.Mean, 2), ["p50"] = Math.Round(h.Pct(50), 2), ["p95"] = Math.Round(h.Pct(95), 2),
        ["min"] = Math.Round(h.Min, 2), ["max"] = Math.Round(h.Max, 2),
    };

    private static void Max(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    /// <summary>Takes a slot of the pool or refuses (the caller answers 429).</summary>
    private bool TryEnter(bool chat)
    {
        if (chat)
        {
            var n = Interlocked.Increment(ref _chatInFlight);
            var total = n + Volatile.Read(ref _embedInFlight);
            var cap = _cfg.SharedCapacity ? total > _cfg.ChatCapacity : n > _cfg.ChatCapacity;
            if (cap)
            {
                Interlocked.Decrement(ref _chatInFlight);
                return false;
            }
            Max(ref _maxChat, n);
            Max(ref _maxTotal, total);
            _concurrencyHist.AddOrUpdate(n, 1, (_, v) => v + 1);
            return true;
        }
        else
        {
            var n = Interlocked.Increment(ref _embedInFlight);
            var total = n + Volatile.Read(ref _chatInFlight);
            var cap = _cfg.SharedCapacity ? total > _cfg.ChatCapacity : n > _cfg.EmbedCapacity;
            if (cap)
            {
                Interlocked.Decrement(ref _embedInFlight);
                return false;
            }
            Max(ref _maxEmbed, n);
            Max(ref _maxTotal, total);
            return true;
        }
    }

    private static string Key(string body) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body)))[..24];

    private void SeenBody(string key)
    {
        if (!_refused.TryRemove(key, out var r)) return;
        Interlocked.Increment(ref _retriesSeen);
        var gap = (DateTime.UtcNow - r.At).TotalSeconds;
        _retryGapS.Add(gap);
        if (gap < r.RetryAfter - 0.25)
        {
            Interlocked.Increment(ref _earlyRetries);
            Event($"early retry after {gap:0.00}s (asked {r.RetryAfter}s)");
        }
    }

    private IResult Refuse(string key, bool chat)
    {
        if (chat) Interlocked.Increment(ref _refused429Chat);
        else Interlocked.Increment(ref _refused429Embed);
        _refused[key] = (DateTime.UtcNow, _cfg.RetryAfterSeconds);
        return new RetryAfterResult(_cfg.RetryAfterSeconds);
    }

    private sealed class RetryAfterResult(int seconds) : IResult
    {
        public async Task ExecuteAsync(HttpContext ctx)
        {
            ctx.Response.StatusCode = 429;
            ctx.Response.Headers.RetryAfter = seconds.ToString();
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("""{"error":{"message":"server is at capacity, retry later","type":"rate_limit_exceeded","code":"rate_limit"}}""");
        }
    }

    private static int EstimateTokens(string s) => Math.Max(1, s.Length / 3);

    private async Task<IResult> Chat(HttpContext ctx)
    {
        Interlocked.Increment(ref _chatRequests);
        string raw;
        using (var r = new StreamReader(ctx.Request.Body, Encoding.UTF8)) raw = await r.ReadToEndAsync();
        JsonNode? body;
        try { body = JsonNode.Parse(raw); } catch (JsonException) { return Results.BadRequest(new { error = new { message = "bad json" } }); }
        var messages = body?["messages"]?.AsArray() ?? [];
        var promptText = string.Concat(messages.Select(m => m?["content"]?.ToString() ?? ""));
        var key = Key(messages.ToJsonString());
        SeenBody(key);
        if (!TryEnter(chat: true)) return Refuse(key, chat: true);
        var started = Stopwatch.GetTimestamp();
        try
        {
            var promptTokens = EstimateTokens(promptText);
            _promptTokens.Add(promptTokens);
            var maxTokens = body?["max_tokens"]?.GetValue<int>() ?? 1024;
            _maxTokens.Add(maxTokens);
            var stream = body?["stream"]?.GetValue<bool>() ?? false;
            var usage = body?["stream_options"]?["include_usage"]?.GetValue<bool>() ?? false;
            var schema = body?["response_format"]?["json_schema"]?["schema"] ?? body?["json_schema"];
            var text = schema is not null ? SchemaFaker.Make(schema).ToJsonString() : Answer(Math.Min(maxTokens, _cfg.AnswerTokens), key);
            if (schema is not null) Interlocked.Increment(ref _jsonAnswers);
            var tokens = Tokenize(text);
            var ct = ctx.RequestAborted;
            var prefill = TimeSpan.FromMilliseconds(_cfg.FirstTokenMs + promptTokens * _cfg.PrefillMsPerToken);
            var id = "chatcmpl-" + Guid.NewGuid().ToString("N")[..12];
            var created = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                if (!stream)
                {
                    Interlocked.Increment(ref _nonStreamed);
                    await Task.Delay(prefill + TimeSpan.FromSeconds(tokens.Count / Math.Max(1, _cfg.TokensPerSecond)), ct);
                    Interlocked.Increment(ref _chatOk);
                    return Results.Json(new
                    {
                        id, @object = "chat.completion", created, model = _cfg.ChatModel,
                        choices = new[] { new { index = 0, message = new { role = "assistant", content = text }, finish_reason = "stop" } },
                        usage = new { prompt_tokens = promptTokens, completion_tokens = tokens.Count, total_tokens = promptTokens + tokens.Count },
                    });
                }
                Interlocked.Increment(ref _streamed);
                var res = ctx.Response;
                res.StatusCode = 200;
                res.ContentType = "text/event-stream";
                res.Headers.CacheControl = "no-cache";
                await res.StartAsync(ct);
                await Task.Delay(prefill, ct);
                async Task Send(object payload)
                {
                    await res.WriteAsync("data: " + JsonSerializer.Serialize(payload) + "\n\n", ct);
                    await res.Body.FlushAsync(ct);
                }
                await Send(new { id, @object = "chat.completion.chunk", created, model = _cfg.ChatModel, choices = new[] { new { index = 0, delta = new { role = "assistant", content = "" }, finish_reason = (string?)null } } });
                // tokens in groups every 100 ms at the configured speed
                var perTick = Math.Max(1, (int)Math.Round(_cfg.TokensPerSecond / 10));
                for (var i = 0; i < tokens.Count; i += perTick)
                {
                    var piece = string.Concat(tokens.Skip(i).Take(perTick));
                    await Send(new { id, @object = "chat.completion.chunk", created, model = _cfg.ChatModel, choices = new[] { new { index = 0, delta = new { content = piece }, finish_reason = (string?)null } } });
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(perTick, tokens.Count - i) / Math.Max(0.1, _cfg.TokensPerSecond)), ct);
                }
                await Send(new { id, @object = "chat.completion.chunk", created, model = _cfg.ChatModel, choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } } });
                if (usage)
                    await Send(new { id, @object = "chat.completion.chunk", created, model = _cfg.ChatModel, choices = Array.Empty<object>(),
                        usage = new { prompt_tokens = promptTokens, completion_tokens = tokens.Count, total_tokens = promptTokens + tokens.Count } });
                await res.WriteAsync("data: [DONE]\n\n", ct);
                await res.Body.FlushAsync(ct);
                Interlocked.Increment(ref _chatOk);
                return Results.Empty;
            }
            catch (Exception e) when (e is OperationCanceledException or IOException)
            {
                Interlocked.Increment(ref _aborted);
                return Results.Empty;
            }
        }
        finally
        {
            _chatServiceMs.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            Interlocked.Decrement(ref _chatInFlight);
        }
    }

    private static List<string> Tokenize(string text)
    {
        // a "token" is a word with its trailing space (close enough for pacing)
        var parts = new List<string>();
        var start = 0;
        for (var i = 0; i < text.Length; i++)
            if (text[i] == ' ' || i == text.Length - 1)
            {
                parts.Add(text[start..(i + 1)]);
                start = i + 1;
            }
        if (parts.Count == 0) parts.Add(text);
        return parts;
    }

    private static string Answer(int tokens, string key)
    {
        var r = new Random(key.GetHashCode());
        return "پاسخ آزمایشی: " + Persian.Words(r, Math.Max(1, tokens - 2));
    }

    private async Task<IResult> Embeddings(HttpContext ctx)
    {
        Interlocked.Increment(ref _embedRequests);
        string raw;
        using (var r = new StreamReader(ctx.Request.Body, Encoding.UTF8)) raw = await r.ReadToEndAsync();
        JsonNode? body;
        try { body = JsonNode.Parse(raw); } catch (JsonException) { return Results.BadRequest(new { error = new { message = "bad json" } }); }
        var input = body?["input"];
        var texts = input is JsonArray a ? a.Select(x => x?.ToString() ?? "").ToList() : [input?.ToString() ?? ""];
        var key = Key(raw);
        SeenBody(key);
        if (!TryEnter(chat: false)) return Refuse(key, chat: false);
        try
        {
            Interlocked.Add(ref _embedTexts, texts.Count);
            await Task.Delay(TimeSpan.FromMilliseconds(_cfg.EmbedBaseMs + _cfg.EmbedMsPerText * texts.Count), ctx.RequestAborted);
            var data = texts.Select((t, i) => new { @object = "embedding", index = i, embedding = Vector(t, _cfg.EmbedDims) }).ToArray();
            var tokens = texts.Sum(EstimateTokens);
            Interlocked.Increment(ref _embedOk);
            return Results.Json(new { @object = "list", model = _cfg.EmbedModel, data, usage = new { prompt_tokens = tokens, total_tokens = tokens } });
        }
        catch (OperationCanceledException)
        {
            Interlocked.Increment(ref _aborted);
            return Results.Empty;
        }
        finally { Interlocked.Decrement(ref _embedInFlight); }
    }

    /// <summary>A deterministic unit vector: texts sharing words get similar vectors (bag of hashed words).</summary>
    private static float[] Vector(string text, int dims)
    {
        var v = new float[dims];
        foreach (var w in text.Split([' ', '\n', '.', '،', '؟', '?'], StringSplitOptions.RemoveEmptyEntries))
        {
            var h = (uint)StringComparer.Ordinal.GetHashCode(w);
            v[h % (uint)dims] += 1;
            v[(h / 7) % (uint)dims] += 0.5f;
        }
        var norm = Math.Sqrt(v.Sum(x => x * x));
        if (norm == 0) { v[0] = 1; norm = 1; }
        for (var i = 0; i < dims; i++) v[i] = (float)(v[i] / norm);
        return v;
    }
}

/// <summary>A minimal instance of a JSON Schema (required properties, first enum value, Persian strings).</summary>
public static class SchemaFaker
{
    public static JsonNode Make(JsonNode schema, int depth = 0)
    {
        if (depth > 6) return JsonValue.Create("")!;
        if (schema["enum"] is JsonArray e && e.Count > 0) return e[0]!.DeepClone();
        if (schema["const"] is { } c) return c.DeepClone();
        var type = schema["type"] is JsonArray ta ? ta.FirstOrDefault(t => t?.ToString() != "null")?.ToString() : schema["type"]?.ToString();
        if (type is null && schema["properties"] is not null) type = "object";
        if (type is null && schema["anyOf"] is JsonArray any && any.Count > 0) return Make(any[0]!, depth + 1);
        if (type is null && schema["oneOf"] is JsonArray one && one.Count > 0) return Make(one[0]!, depth + 1);
        switch (type)
        {
            case "object":
                var o = new JsonObject();
                if (schema["properties"] is JsonObject props)
                    foreach (var (k, v) in props)
                        if (v is not null) o[k] = Make(v, depth + 1);
                return o;
            case "array":
                var arr = new JsonArray();
                var min = schema["minItems"]?.GetValue<int>() ?? 1;
                if (schema["items"] is JsonObject item)
                    for (var i = 0; i < Math.Max(1, min); i++) arr.Add(Make(item, depth + 1));
                return arr;
            case "integer": return JsonValue.Create(schema["minimum"]?.GetValue<double>() is { } mi ? (long)mi : 1)!;
            case "number": return JsonValue.Create(schema["minimum"]?.GetValue<double>() ?? 1.0)!;
            case "boolean": return JsonValue.Create(true)!;
            default: return JsonValue.Create("متن آزمایشی پاسخ مدل")!;
        }
    }
}
