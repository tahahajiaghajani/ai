using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Http;

namespace Raval.Core.Ai;

/// <summary>Scheduling class of an AI call. Strict priority between classes with aging; fair share between people inside one.</summary>
public enum AiPriority
{
    /// <summary>A person is waiting on screen (chat, ask documents, form assist).</summary>
    Interactive = 0,
    /// <summary>Started by a person but asynchronous (report narrative, process generation).</summary>
    Standard = 1,
    /// <summary>System work (document summaries, classification, insights).</summary>
    Background = 2,
    /// <summary>Re-indexing and other mass work: only off-peak or when idle.</summary>
    Bulk = 3,
}

public enum AiCapability { Chat, ChatLarge, Embed, Rerank }

public sealed record ChatMessage(string Role, string Content)
{
    public static ChatMessage System(string c) => new("system", c);
    public static ChatMessage User(string c) => new("user", c);
    public static ChatMessage Assistant(string c) => new("assistant", c);
}

public sealed class ChatRequest
{
    public List<ChatMessage> Messages { get; init; } = [];
    public double Temperature { get; init; } = 0.2;
    public int MaxTokens { get; init; } = 1024;
    /// <summary>JSON Schema the answer must follow (llama.cpp turns it into a grammar; OpenAI-compatible servers get response_format).</summary>
    public JsonNode? JsonSchema { get; init; }
    public AiCapability Capability { get; init; } = AiCapability.Chat;
    public List<string>? Stop { get; init; }
    /// <summary>Hard limit for the whole call including queueing (default from settings).</summary>
    public TimeSpan? Timeout { get; init; }
}

/// <summary>Who asks and why (fair share, quotas, usage accounting).</summary>
public sealed record AiCaller(Guid? UserId, string Feature, AiPriority Priority = AiPriority.Interactive);

public sealed record ChatResult(string Content, int TokensIn, int TokensOut, string Model, string Provider, TimeSpan QueueTime, TimeSpan Duration);

public sealed record AiQueueStatus(string State, int Position, int EstimatedWaitSeconds);

/// <summary>One streamed event: queue status while waiting, then text deltas, then the final result.</summary>
public sealed record AiDelta(string? Text = null, AiQueueStatus? Queue = null, ChatResult? Final = null);

public sealed record AiCapabilityStatus(AiCapability Capability, bool Available, string? Model, string? Provider, string State, string? Message);

public sealed record AiStatus(bool Enabled, IReadOnlyList<AiCapabilityStatus> Capabilities, int Queued, int Running, string Pressure);

/// <summary>
/// The only way modules talk to models. Implemented by the AI module (scheduler + providers + bundled llama.cpp
/// runtime); without it <see cref="NullAiGateway"/> answers "not available" so every feature degrades cleanly.
/// Calls wait in the AI scheduler's queue: <see cref="AiBusyException"/> when the queue is full,
/// <see cref="AiUnavailableException"/> when no model serves the capability.
/// </summary>
public interface IAiGateway
{
    bool IsAvailable(AiCapability capability);
    AiStatus Status();
    Task<ChatResult> Chat(ChatRequest request, AiCaller caller, CancellationToken ct = default);
    IAsyncEnumerable<AiDelta> ChatStream(ChatRequest request, AiCaller caller, CancellationToken ct = default);
    Task<float[][]> Embed(IReadOnlyList<string> texts, AiCaller caller, CancellationToken ct = default);
    /// <summary>Relevance score per document (higher is better). Without a reranker: throws AiUnavailableException.</summary>
    Task<double[]> Rerank(string query, IReadOnlyList<string> documents, AiCaller caller, CancellationToken ct = default);
    /// <summary>Name of the embedding model (chunks embedded by another model are re-embedded).</summary>
    string? EmbeddingModel { get; }
    int EmbeddingDimensions { get; }
}

public sealed class AiUnavailableException(string message = "هوش مصنوعی در دسترس نیست؛ مدیر سامانه باید مدل را راه‌اندازی کند.")
    : ApiException(503, "ai_unavailable", message)
{
    /// <summary>A model read the request all the same: it wrote nothing, its provider held the answer back, or the answer
    /// broke off. Whoever records what went to a model records this call too.</summary>
    public bool Reached { get; internal set; }
}

public sealed class AiBusyException : ApiException
{
    public int RetryAfterSeconds { get; }

    /// <summary>The call ran on a model until its deadline (it ran at least as long as it had waited): the model, not a
    /// busy queue, took the time. Work that retries (a process AI task) counts it as a failed attempt instead of "not now",
    /// so a prompt the model never finishes in time ends in an incident instead of being asked again for ever.</summary>
    public bool ModelTimedOut { get; init; }

    public AiBusyException(int retryAfterSeconds, string message = "صف هوش مصنوعی پر است؛ کمی بعد دوباره تلاش کنید.")
        : base(429, "ai_busy", message)
    {
        RetryAfterSeconds = Math.Max(1, retryAfterSeconds);
        // the error middleware turns extra.retryAfter into the Retry-After header for every caller
        Extra = new { retryAfter = RetryAfterSeconds };
    }
}

public sealed class NullAiGateway : IAiGateway
{
    public bool IsAvailable(AiCapability capability) => false;
    public AiStatus Status() => new(false, Enum.GetValues<AiCapability>().Select(c => new AiCapabilityStatus(c, false, null, null, "off", "پیکربندی نشده")).ToList(), 0, 0, "normal");
    public Task<ChatResult> Chat(ChatRequest request, AiCaller caller, CancellationToken ct = default) => throw new AiUnavailableException();
    public async IAsyncEnumerable<AiDelta> ChatStream(ChatRequest request, AiCaller caller, [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        throw new AiUnavailableException();
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }
    public Task<float[][]> Embed(IReadOnlyList<string> texts, AiCaller caller, CancellationToken ct = default) => throw new AiUnavailableException();
    public Task<double[]> Rerank(string query, IReadOnlyList<string> documents, AiCaller caller, CancellationToken ct = default) => throw new AiUnavailableException();
    public string? EmbeddingModel => null;
    public int EmbeddingDimensions => 0;
}

public static class AiGatewayExtensions
{
    /// <summary>Asks for JSON following <paramref name="schema"/> and parses it (one repair attempt on bad JSON).</summary>
    public static async Task<JsonNode> ChatJson(this IAiGateway ai, IEnumerable<ChatMessage> messages, JsonNode schema, AiCaller caller,
        int maxTokens = 2048, AiCapability capability = AiCapability.Chat, CancellationToken ct = default)
    {
        var req = new ChatRequest { Messages = [.. messages], JsonSchema = schema, MaxTokens = maxTokens, Temperature = 0.1, Capability = capability };
        var r = await ai.Chat(req, caller, ct);
        if (TryParse(r.Content) is { } ok) return ok;
        var retry = new ChatRequest
        {
            // (an empty turn is no turn: some services refuse a conversation that has one)
            Messages = string.IsNullOrWhiteSpace(r.Content) ? req.Messages
                : [.. req.Messages, ChatMessage.Assistant(r.Content), ChatMessage.User("پاسخ قبلی JSON معتبر نبود. فقط JSON معتبر مطابق ساختار خواسته‌شده بنویس.")],
            JsonSchema = schema, MaxTokens = maxTokens, Temperature = 0, Capability = capability,
        };
        var r2 = await ai.Chat(retry, caller, ct);
        return TryParse(r2.Content) ?? throw new ApiException(502, "ai_bad_output", "پاسخ مدل قابل استفاده نبود؛ دوباره تلاش کنید.");
    }

    public static JsonNode? TryParse(string text)
    {
        var s = text.Trim();
        if (s.StartsWith("```", StringComparison.Ordinal)) s = s.Trim('`').Trim();
        if (s.StartsWith("json", StringComparison.OrdinalIgnoreCase)) s = s[4..];
        var start = s.IndexOfAny(['{', '[']);
        var end = s.LastIndexOfAny(['}', ']']);
        if (start < 0 || end <= start) return null;
        try { return JsonNode.Parse(s[start..(end + 1)]); } catch (JsonException) { return null; }
    }

    public static T? Parse<T>(JsonNode node) => node.Deserialize<T>(Json.Options);
}
