using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Raval.Tests.Ai;

/// <summary>
/// The Gemini API as Google documents it (January 2027): the OpenAI-compatible chat under <c>/v1beta/openai/</c> — streamed,
/// its errors inside a list —, the list of models with <c>models/</c> before each name, and Google's own batch embeddings.
/// It refuses what Google refuses: another path, the key in the wrong header, an option a model does not know.
/// </summary>
public sealed class FakeGoogle
{
    public const string Host = "generativelanguage.googleapis.com";
    public string Key { get; set; } = "AQ.test-key-of-the-project";
    /// <summary>Answers a model gives instead of its own: status and the error object's JSON.</summary>
    public ConcurrentDictionary<string, (int Status, string Error)> Refusals { get; } = new();
    /// <summary>Errors a model sends inside a stream that began with 200.</summary>
    public ConcurrentDictionary<string, string> StreamErrors { get; } = new();
    /// <summary>Models whose answer breaks off after its first piece, which has no word yet.</summary>
    public HashSet<string> BreaksOff { get; } = [];
    /// <summary>Models that do not know reasoning_effort.</summary>
    public HashSet<string> WithoutThinking { get; } = [];
    /// <summary>Schemas it cannot compile.</summary>
    public Func<JsonObject, bool> TooDeep { get; set; } = _ => false;
    public Func<JsonObject, string> Reply { get; set; } = body => "پاسخ " + body["model"];
    /// <summary>Why a model ends its answer, when it does not simply finish (finish_reason).</summary>
    public ConcurrentDictionary<string, string> Endings { get; } = new();
    public List<string> Models { get; } = ["gemini-helium", "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite", "gemini-4-neon", "gemini-embedding-2", "gemini-3.1-flash-image"];
    public ConcurrentQueue<JsonObject> Chats { get; } = new();
    public ConcurrentQueue<(string Model, JsonObject Body)> Embeds { get; } = new();
    public string[] Asked => [.. Chats.Select(c => c["model"]!.GetValue<string>())];

    /// <summary>A day's quota used up, as Google says it on the free tier (the delay beside it is a minute's).</summary>
    public static string Daily(string model) => $$"""
        {"code": 429, "message": "You exceeded your current quota, please check your plan and billing details. * Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, limit: 20, model: {{model}}\nPlease retry in 39.5s.",
         "status": "RESOURCE_EXHAUSTED", "details": [
          {"@type": "type.googleapis.com/google.rpc.Help", "links": [{"description": "Learn more", "url": "https://ai.google.dev/gemini-api/docs/rate-limits"}]},
          {"@type": "type.googleapis.com/google.rpc.QuotaFailure", "violations": [{"quotaMetric": "generativelanguage.googleapis.com/generate_content_free_tier_requests", "quotaId": "GenerateRequestsPerDayPerProjectPerModel-FreeTier", "quotaDimensions": {"location": "global", "model": "{{model}}"}, "quotaValue": "20"}]},
          {"@type": "type.googleapis.com/google.rpc.RetryInfo", "retryDelay": "39s"}]}
        """;

    public static string Minute(string model) => $$"""
        {"code": 429, "message": "You exceeded your current quota. * Quota exceeded for metric: generativelanguage.googleapis.com/generate_content_free_tier_requests, limit: 10, model: {{model}}", "status": "RESOURCE_EXHAUSTED", "details": [
          {"@type": "type.googleapis.com/google.rpc.QuotaFailure", "violations": [{"quotaMetric": "generativelanguage.googleapis.com/generate_content_free_tier_requests", "quotaId": "GenerateRequestsPerMinutePerProjectPerModel-FreeTier", "quotaValue": "10"}]},
          {"@type": "type.googleapis.com/google.rpc.RetryInfo", "retryDelay": "17s"}]}
        """;

    internal async Task<HttpResponseMessage> Handle(HttpRequestMessage req, CancellationToken ct)
    {
        var path = req.RequestUri!.AbsolutePath;
        var body = req.Content is null ? null : JsonNode.Parse(await req.Content.ReadAsStringAsync(ct)) as JsonObject;
        if (path.StartsWith("/v1beta/openai/", StringComparison.Ordinal))
        {
            if (req.Headers.Authorization?.ToString() != "Bearer " + Key) return Error(400, WrongKey, list: !path.EndsWith("/models", StringComparison.Ordinal));
            return path["/v1beta/openai/".Length..] switch
            {
                "models" => Json(200, new { @object = "list", data = Models.Select(m => new { id = "models/" + m, @object = "model" }).ToArray() }),
                "chat/completions" => Chat(body!),
                _ => Error(404, """{"code": 404, "message": "Requested entity was not found.", "status": "NOT_FOUND"}""", list: true),
            };
        }
        const string models = "/v1beta/models/", embed = ":batchEmbedContents";
        if (!path.StartsWith(models, StringComparison.Ordinal) || !path.EndsWith(embed, StringComparison.Ordinal))
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("<html>404</html>", Encoding.UTF8, "text/html") };
        if (!req.Headers.TryGetValues("x-goog-api-key", out var key) || key.Single() != Key) return Error(401, WrongKeyOfItsOwn, list: false);
        var model = path[models.Length..^embed.Length];
        Embeds.Enqueue((model, body!));
        if (Refusals.TryGetValue(model, out var refused)) return Error(refused.Status, refused.Error, list: false);
        var requests = body!["requests"]!.AsArray();
        if (requests.Count > 100) return Error(400, """{"code": 400, "message": "at most 100 requests can be in one batch", "status": "INVALID_ARGUMENT"}""", list: false);
        return Json(200, new
        {
            embeddings = requests.Select(r => new { values = FakeLlm.Vector(r!["content"]!["parts"]![0]!["text"]!.GetValue<string>(), r["output_dimensionality"]!.GetValue<int>()).Select(x => x * 3) }).ToArray(),
            usageMetadata = new { promptTokenCount = requests.Count * 4 },
        });
    }

    /// <summary>What Google answers to a key (AQ.…) that is not one: the compatible endpoint, and its own (read from the real
    /// service, January 2027; the keys of old, AIza…, are refused with the two other texts of <c>GoogleTests.Refusals</c>).</summary>
    public const string WrongKey = """{"code": 400, "message": "Invalid Auth key.", "status": "INVALID_ARGUMENT"}""";
    private const string WrongKeyOfItsOwn = """
        {"code": 401, "message": "API key not valid. Please pass a valid API key.", "status": "UNAUTHENTICATED", "details": [{"@type": "type.googleapis.com/google.rpc.ErrorInfo", "reason": "ACCESS_TOKEN_TYPE_UNSUPPORTED", "metadata": {"service": "generativelanguage.googleapis.com"}}]}
        """;

    private HttpResponseMessage Chat(JsonObject body)
    {
        Chats.Enqueue(body);
        var model = body["model"]!.GetValue<string>();
        if (Refusals.TryGetValue(model, out var refused)) return Error(refused.Status, refused.Error, list: true);
        if (!Models.Contains(model)) return Error(404, $$"""{"code": 404, "message": "models/{{model}} is not found for API version v1main", "status": "NOT_FOUND"}""", list: true);
        if (body.ContainsKey("temperature")) return Error(400, """{"code": 400, "message": "temperature is not supported", "status": "INVALID_ARGUMENT"}""", list: true);
        if (WithoutThinking.Contains(model) && body.ContainsKey("reasoning_effort"))
            return Error(400, """{"code": 400, "message": "Thinking level is not supported for this model.", "status": "INVALID_ARGUMENT"}""", list: true);
        if (body["response_format"] is JsonObject format && TooDeep(format["json_schema"]!["schema"]!.AsObject()))
            return Error(400, """{"code": 400, "message": "The specified schema produces a constraint that has too many states for serving.", "status": "INVALID_ARGUMENT"}""", list: true);
        if (body["messages"]!.AsArray().Last()!["role"]!.GetValue<string>() == "assistant")
            return Error(400, """{"code": 400, "message": "Please ensure that the last turn is a user turn.", "status": "INVALID_ARGUMENT"}""", list: true);
        var events = new List<object> { new { choices = new[] { new { index = 0, delta = new { role = "assistant", content = Reply(body) } } } } };
        if (StreamErrors.TryGetValue(model, out var inside)) events = [JsonNode.Parse("[{\"error\": " + inside + "}]")!];
        else events.Add(new { choices = new[] { new { index = 0, delta = new { }, finish_reason = Endings.GetValueOrDefault(model, "stop") } } });
        events.Add(new { choices = Array.Empty<object>(), usage = new { prompt_tokens = 9, completion_tokens = 5, total_tokens = 400 } });
        if (BreaksOff.Contains(model)) events = [new { choices = new[] { new { index = 0, delta = new { role = "assistant" } } } }];
        var text = string.Concat(events.Select(e => "data: " + (e is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(e)) + "\n\n"));
        if (!BreaksOff.Contains(model))
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text + "data: [DONE]\n\n", Encoding.UTF8, "text/event-stream") };
        var broken = new StreamContent(new Broken(Encoding.UTF8.GetBytes(text)));
        broken.Headers.ContentType = new("text/event-stream");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = broken };
    }

    /// <summary>A connection that gives these bytes and is then lost.</summary>
    private sealed class Broken(byte[] bytes) : MemoryStream(bytes)
    {
        // (the other ways of reading it come down to this one)
        public override int Read(byte[] buffer, int offset, int count) =>
            base.Read(buffer, offset, count) is > 0 and var n ? n : throw new IOException("the connection was lost");
    }

    /// <param name="list">the compatible endpoint puts its errors in a list</param>
    private static HttpResponseMessage Error(int status, string error, bool list) =>
        new((HttpStatusCode)status) { Content = new StringContent(list ? $"[{{\"error\": {error}}}]" : $"{{\"error\": {error}}}", Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Json(int status, object body) =>
        new((HttpStatusCode)status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
}
