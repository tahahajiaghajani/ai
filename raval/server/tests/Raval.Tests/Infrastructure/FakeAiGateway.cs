using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Raval.Core.Ai;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// Deterministic AI for tests. Chat answers come from <see cref="Responder"/> (default: echoes the last user
/// message, or "{}" when a JSON schema is requested); embeddings are hashed bag-of-words vectors (64 dims), so
/// texts sharing words are close.
/// </summary>
public sealed class FakeAiGateway : IAiGateway
{
    public Func<ChatRequest, string>? Responder { get; set; }
    public List<ChatRequest> Requests { get; } = [];
    public bool Available { get; set; } = true;

    public bool IsAvailable(AiCapability capability) => Available && capability != AiCapability.Rerank;
    public AiStatus Status() => new(Available, [], 0, 0, "normal");

    public Task<ChatResult> Chat(ChatRequest request, AiCaller caller, CancellationToken ct = default)
    {
        if (!Available) throw new AiUnavailableException();
        lock (Requests) Requests.Add(request);
        var text = Responder?.Invoke(request) ?? (request.JsonSchema is not null ? "{}" : request.Messages.LastOrDefault(m => m.Role == "user")?.Content ?? "");
        return Task.FromResult(new ChatResult(text, 10, text.Length / 4, "fake", "fake", TimeSpan.Zero, TimeSpan.FromMilliseconds(1)));
    }

    public async IAsyncEnumerable<AiDelta> ChatStream(ChatRequest request, AiCaller caller, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var r = await Chat(request, caller, ct);
        yield return new AiDelta(Queue: new AiQueueStatus("running", 0, 0));
        foreach (var part in r.Content.Split(' ')) yield return new AiDelta(Text: part + " ");
        yield return new AiDelta(Final: r);
    }

    public Task<float[][]> Embed(IReadOnlyList<string> texts, AiCaller caller, CancellationToken ct = default)
    {
        if (!Available) throw new AiUnavailableException();
        return Task.FromResult(texts.Select(Vector).ToArray());
    }

    public Task<double[]> Rerank(string query, IReadOnlyList<string> documents, AiCaller caller, CancellationToken ct = default) =>
        throw new AiUnavailableException();

    public string? EmbeddingModel => "fake-embed";
    public int EmbeddingDimensions => 64;

    public static float[] Vector(string text)
    {
        var v = new float[64];
        foreach (var w in Raval.Core.Persian.PersianText.Normalize(text).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            v[(int)((uint)w.GetHashCode(StringComparison.Ordinal) % 64)] += 1;
        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }
}
