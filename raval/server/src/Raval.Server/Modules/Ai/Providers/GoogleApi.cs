using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Ai;

namespace Raval.Modules.Ai.Providers;

/// <summary>A Gemini model the connection page offers: what it does (chat or embed), whether Google's free tier has it, and
/// one line for the administrator who picks.</summary>
public sealed record GoogleModel(string Id, string Use, bool Free, string Note);

/// <summary>
/// Google AI Studio (the Gemini API) as a provider. Chat goes through Google's OpenAI-compatible endpoint, embeddings through
/// its own (the compatible one does not say that it takes the size of the vectors). What sets it apart from other servers:
/// <list type="bullet">
/// <item>its paths have no <c>v1/</c>, and the sampling options are left out (Gemini ignores them from 3.5 on and says later
/// models may refuse them);</item>
/// <item>every model thinks before it answers and the thinking counts as output: little of it is asked for, and the answer's
/// limit gets room for it, or a short answer would be cut before its first word;</item>
/// <item>on the free tier each model has a quota of requests a day, so an administrator names several: one whose quota is used
/// up rests until Google counts anew (<see cref="NextReset"/>) and the next one answers;</item>
/// <item>its errors are told in Persian with what to do about them (<see cref="Explain"/>).</item>
/// </list>
/// From Google's pages as of January 2027: ai.google.dev/gemini-api/docs/openai, /thinking, /embeddings, /structured-output,
/// /rate-limits, /verification and aistudio.google.com/docs/api-errors.
/// </summary>
internal static class GoogleApi
{
    /// <summary>The mark of a Google provider in its options (<see cref="ProviderOptions.Service"/>).</summary>
    public const string Service = "google";
    public const string Host = "generativelanguage.googleapis.com";
    public const string BaseUrl = "https://" + Host + "/v1beta/openai/";

    /// <summary>Size of the vectors asked for. Fixed: a stored vector is found by its model's name, so the same name must not
    /// come in two sizes. 768 is the smallest Google recommends, and the database holds a vector for every passage.</summary>
    public const int Dimensions = 768;

    /// <summary>Output tokens added for the model's thinking.</summary>
    internal const int ThinkingRoom = 8192;

    /// <summary>Most texts of one embedding request.</summary>
    internal const int EmbedBatch = 100;

    /// <summary>Most models of one chain.</summary>
    public const int MaxModels = 8;

    public static readonly IReadOnlyList<GoogleModel> Known =
    [
        new("gemini-helium", "chat", true, "پیشنهاد اصلی: سریع و باکیفیت"),
        new("gemini-4-hydrogen", "chat", true, "نسل ۴، برای کارهای روزمره"),
        new("gemini-3.8-flash", "chat", true, "نسل پیش، با سهمیهٔ جدا"),
        new("gemini-3.6-flash", "chat", true, "نسل پیش، با سهمیهٔ جدا"),
        new("gemini-3.5-flash-lite", "chat", true, "سبک‌ترین و سریع‌ترین"),
        new("gemini-4-neon", "chat", false, "قوی؛ فقط با حساب پرداختی"),
        new("gemini-4-carbon", "chat", false, "قوی‌ترین؛ فقط با حساب پرداختی"),
        new("gemini-embedding-2", "embed", true, "جست‌وجوی معنایی اسناد"),
        new("gemini-embedding-001", "embed", true, "نسل پیش"),
    ];

    /// <summary>What a new connection starts with: free models only, each with a quota of its own.</summary>
    public static readonly IReadOnlyList<string> DefaultChat = ["gemini-helium", "gemini-4-hydrogen", "gemini-3.8-flash", "gemini-3.5-flash-lite"];
    public const string DefaultEmbed = "gemini-embedding-2";

    /// <summary>Is this Google's own address (however much of its path was typed)?</summary>
    public static bool IsHost(string? baseUrl) =>
        Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var u) && u.Host.Equals(Host, StringComparison.OrdinalIgnoreCase);

    public static bool Is(ProviderConfig p) => p.Options.Service == Service || IsHost(p.BaseUrl);

    /// <summary>The address the paths below are put after: Google's own always ends in <c>/v1beta/openai/</c>.</summary>
    public static Uri Root(Uri address) =>
        new UriBuilder(address)
        {
            Path = address.Host.Equals(Host, StringComparison.OrdinalIgnoreCase) ? "/v1beta/openai/" : address.AbsolutePath.TrimEnd('/') + "/",
            Query = "", Fragment = "",
        }.Uri;

    /// <summary>A model's name as requests name it: the list of models writes <c>models/…</c> before it.</summary>
    public static string Name(string model)
    {
        var name = model.Trim();
        return name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name[7..] : name;
    }

    // ------------------------------------------------------------------------------------------------ chat

    /// <param name="messages">the conversation, with the schema's instructions when it goes as text</param>
    /// <param name="effort">ask for little thinking (off for a model that does not know the option)</param>
    public static JsonObject ChatBody(ChatCall call, IReadOnlyList<ChatMessage> messages, bool schemaAsInstructions, bool effort)
    {
        var body = new JsonObject
        {
            ["model"] = Name(call.Model),
            ["messages"] = new JsonArray(Turns(messages).Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
            ["max_tokens"] = call.MaxTokens + ThinkingRoom,
            ["stream"] = true,
            ["stream_options"] = new JsonObject { ["include_usage"] = true },
        };
        if (effort) body["reasoning_effort"] = "low";
        if (call.Stop is { Count: > 0 } stop) body["stop"] = new JsonArray(stop.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray());
        if (call.JsonSchema is not null && !schemaAsInstructions)
            body["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = "result", ["schema"] = call.JsonSchema.DeepClone(), ["strict"] = true },
            };
        return body;
    }

    /// <summary>The conversation as Gemini keeps it: what the system says is one text beside the turns, and there is at least
    /// one turn of the person's.</summary>
    private static List<ChatMessage> Turns(IReadOnlyList<ChatMessage> messages)
    {
        var system = string.Join("\n\n", messages.Where(m => m.Role == "system").Select(m => m.Content));
        var turns = messages.Where(m => m.Role != "system").ToList();
        if (turns.Count == 0) return [ChatMessage.User(system)];
        if (system.Length > 0) turns.Insert(0, ChatMessage.System(system));
        return turns;
    }

    /// <summary>What a schema is remembered by once Google refused to compile it (too deep or too wide): its later calls send
    /// it as instructions at once, and other schemas still constrain their answers.</summary>
    public static string SchemaKey(JsonNode schema) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schema.ToJsonString())))[..32];

    /// <summary>Does a refusal speak of the thinking option?</summary>
    public static bool IsAboutThinking(string message) =>
        message.Contains("thinking", StringComparison.OrdinalIgnoreCase) || message.Contains("reasoning", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------------------------------------ embeddings

    /// <summary>One request per text: several texts in one become one vector with gemini-embedding-2.</summary>
    /// <param name="queries">which of the texts are searches, not documents (null: none)</param>
    public static JsonObject EmbedBody(string model, IReadOnlyList<string> texts, IReadOnlyList<bool>? queries, int from, int count)
    {
        var name = Name(model);
        var requests = new JsonArray();
        for (var i = from; i < from + count; i++)
        {
            var query = queries is not null && queries[i];
            var request = new JsonObject
            {
                ["model"] = "models/" + name,
                ["content"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = TakesTaskType(name) ? texts[i] : WithTask(texts[i], query) }) },
                ["output_dimensionality"] = Dimensions,
            };
            if (TakesTaskType(name)) request["taskType"] = query ? "RETRIEVAL_QUERY" : "RETRIEVAL_DOCUMENT";
            requests.Add(request);
        }
        return new JsonObject { ["requests"] = requests };
    }

    /// <summary>gemini-embedding-001 is told the task in a field of its own, gemini-embedding-2 in the text.</summary>
    private static bool TakesTaskType(string name) => name.EndsWith("-001", StringComparison.Ordinal);

    private static string WithTask(string text, bool query) => query ? "task: search result | query: " + text : "title: none | text: " + text;

    /// <summary>The vectors of an answer, each of length one (gemini-embedding-001 leaves shortened vectors as they are).</summary>
    public static List<float[]> Vectors(JsonNode? answer)
    {
        var vectors = new List<float[]>();
        if (answer?["embeddings"] is not JsonArray list) return vectors;
        foreach (var item in list)
        {
            if (item?["values"] is not JsonArray values) return [];
            var v = values.Select(x => x!.GetValue<float>()).ToArray();
            var norm = Math.Sqrt(v.Sum(x => (double)x * x));
            if (norm > 0 && Math.Abs(norm - 1) > 1e-3)
                for (var i = 0; i < v.Length; i++) v[i] = (float)(v[i] / norm);
            vectors.Add(v);
        }
        return vectors;
    }

    // ------------------------------------------------------------------------------------------------ the quota of a day

    /// <summary>When Google counts a day's requests anew: midnight on the Pacific coast of the United States — 11:30 in Tehran,
    /// 10:30 while summer time holds there (from the second Sunday of March to the first of November).</summary>
    public static DateTimeOffset NextReset(DateTimeOffset now)
    {
        var day = now.UtcDateTime.Date.AddDays(-1);
        while (true)
        {
            var midnight = new DateTimeOffset(day.AddHours(SummerTime(day) ? 7 : 8), TimeSpan.Zero);
            if (midnight > now) return midnight;
            day = day.AddDays(1);
        }
    }

    /// <summary>Does the day begin in summer time? The clocks change at two in the morning: the day they go forward begins in
    /// standard time, the day they go back in summer time.</summary>
    private static bool SummerTime(DateTime day)
    {
        static DateTime Sunday(int year, int month, int nth)
        {
            var first = new DateTime(year, month, 1);
            return first.AddDays((7 - (int)first.DayOfWeek) % 7 + 7 * (nth - 1));
        }
        return day > Sunday(day.Year, 3, 2) && day <= Sunday(day.Year, 11, 1);
    }

    // ------------------------------------------------------------------------------------------------ errors

    /// <summary>
    /// A refusal in Persian, with what the administrator can do about it. Google answers in two shapes: the older one
    /// (<c>{"error": {"code": 429, "status": "RESOURCE_EXHAUSTED", "message", "details": […]}}</c>, inside a list on the
    /// compatible endpoint) and one whose code is a word (<c>quota_exceeded</c>); both are read, and Google's own words are
    /// kept at the end for whatever is not known here.
    /// </summary>
    /// <param name="model">the model asked (null: a request about the account)</param>
    public static ProviderException Explain(int status, string body, string? model, TimeSpan? retryAfter = null)
    {
        var error = ErrorOf(body);
        var text = (error?["message"] is JsonValue m && m.TryGetValue<string>(out var said) ? said : null) ?? (error is null ? body : null) ?? "";
        var code = error?["code"] is JsonValue c && c.TryGetValue<string>(out var word) ? word : "";
        if (status is < 400 or > 599) status = Int(error?["code"]) is > 399 and < 600 and var s ? s : StatusOf(code);
        var reasons = Details(error).Select(d => d["reason"]?.ToString() ?? "").Append(code).ToList();
        bool Says(string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);
        bool Reason(string name) => reasons.Any(r => r.Contains(name, StringComparison.OrdinalIgnoreCase));
        var named = model is null ? "مدل" : $"مدل «{Name(model)}»";
        var words = text.Length > 300 ? text[..300] + "…" : text;
        var quote = words.Length == 0 ? "" : $" (پیام Google: {words})";

        ProviderException Of(ProviderErrorKind kind, string message, TimeSpan? wait = null, bool daily = false, bool notInPlan = false) =>
            new(kind, message, status) { RetryAfter = wait, Daily = daily, NotInPlan = notInPlan };

        // (the word of a generation its rules ended, where others say finish_reason: content_filter)
        if (Blocked.Contains(code)) return Of(ProviderErrorKind.Withheld, $"Google محتوای این متن را نپذیرفت ({code}).");
        if (Says("location is not supported") || Says("country, region, or territory"))
            return Of(ProviderErrorKind.Auth, "Google به درخواست‌های این کشور پاسخ نمی‌دهد. درخواست باید از کشوری فرستاده شود که Gemini در آن باز است (نسخهٔ وب: منطقهٔ fra1 در Vercel).");
        if (Reason("FREE_TIER_VERIFICATION_REQUIRED") || Says("must be verified"))
            return Of(ProviderErrorKind.Auth, $"Google می‌خواهد پروژهٔ این کلید را یک بار با گوشی تأیید کنید. این نشانی را باز کنید: {Link(text) ?? "https://aistudio.google.com/projects"}");
        if (Says("reported as leaked"))
            return Of(ProviderErrorKind.Auth, "Google این کلید را بسته است، چون جایی افشا شده بود. یک کلید تازه بسازید: https://aistudio.google.com/apikey");
        // (the compatible endpoint answers a wrong key with 400 and no reason: «Invalid Auth key.», «Please pass a valid API key»)
        if (Reason("API_KEY_INVALID") || Says("API key not valid") || Says("API key expired") || Says("valid API key") || Says("invalid auth key") || status == 401 || Reason("authentication"))
            return Of(ProviderErrorKind.Auth, "Google این کلید را نپذیرفت. کلید را کامل کپی کنید؛ کلیدی که تازه ساخته شده شاید تا یک دقیقه کار نکند. کلید تازه: https://aistudio.google.com/apikey" + quote);
        if (Reason("SERVICE_DISABLED") || Says("has not been used in project") || Says("API_KEY_SERVICE_BLOCKED") || Reason("API_KEY_SERVICE_BLOCKED"))
            return Of(ProviderErrorKind.Auth, "این کلید اجازهٔ کار با Gemini API را ندارد. کلید را در Google AI Studio بسازید، نه در Google Cloud: https://aistudio.google.com/apikey" + quote);
        if (status == 402 || Reason("payment_required"))
            return Of(ProviderErrorKind.Auth, "اعتبار پیش‌پرداخت حساب Google تمام شده است؛ آن را در https://aistudio.google.com/billing پر کنید یا کلید یک پروژهٔ رایگان را بگذارید.");
        if (Says("spending cap") || Says("spend cap"))
            return Of(ProviderErrorKind.Auth, "سقف هزینهٔ ماهانهٔ این پروژه در Google پر شده است؛ آن را در https://aistudio.google.com/spend بالا ببرید یا تا آغاز ماه بعد صبر کنید.");
        if (status == 403) return Of(ProviderErrorKind.Auth, "Google اجازهٔ این کار را به کلید نداد." + quote);
        if (status == 404)
            return Of(ProviderErrorKind.NotFound, model is null ? "نشانی سرویس Google درست نیست." + quote : $"{named} پیدا نشد یا برای این کلید باز نیست؛ نام آن را بررسی کنید.");
        if (status == 429)
        {
            if (Says("limit: 0")) return Of(ProviderErrorKind.RateLimited, $"{named} در پلن رایگان Google نیست؛ مدل دیگری انتخاب کنید یا برای پروژه صورت‌حساب بسازید.", daily: true, notInPlan: true);
            if (IsDaily(error, code, text)) return Of(ProviderErrorKind.RateLimited, $"سهمیهٔ امروز {named} در Google تمام شده است.", daily: true);
            return Of(ProviderErrorKind.RateLimited, $"درخواست‌های {named} از سقف هر دقیقهٔ Google بیشتر شد." + (Quotas(error).Any() || code.Length > 0 ? "" : quote), retryAfter ?? RetryDelay(error));
        }
        if (status >= 500) return Of(ProviderErrorKind.Server, $"{named} در سمت Google پاسخ نداد (HTTP {status})." + quote, retryAfter);
        return Of(OpenAiClient.IsContextError(text) ? ProviderErrorKind.ContextLength : ProviderErrorKind.BadRequest, $"Google درخواست را نپذیرفت (HTTP {status})." + quote);
    }

    /// <summary>The error object of an answer, however it is wrapped (an object, a list with one, the error itself).</summary>
    private static JsonObject? ErrorOf(string body)
    {
        JsonNode? n;
        try { n = JsonNode.Parse(body); } catch (JsonException) { return null; }
        if (n is JsonArray { Count: > 0 } list) n = list[0];
        if (n is not JsonObject o) return null;
        return o["error"] switch
        {
            JsonObject e => e,
            JsonArray { Count: > 0 } several when several[0] is JsonObject first => first,
            JsonValue v => new JsonObject { ["message"] = v.ToString() },
            _ => o.ContainsKey("message") ? o : null,
        };
    }

    private static IEnumerable<JsonObject> Details(JsonObject? error) => error?["details"] is JsonArray d ? d.OfType<JsonObject>() : [];

    /// <summary>A day's quota or a minute's? The violated quota's name says so (…PerDay…); the delay Google names beside it is a
    /// minute's in both cases.</summary>
    private static bool IsDaily(JsonObject? error, string code, string text)
    {
        if (code.Equals("quota_exceeded", StringComparison.OrdinalIgnoreCase)) return true;
        static bool Day(string s) => s.Contains("PerDay", StringComparison.OrdinalIgnoreCase) || s.Contains("per day", StringComparison.OrdinalIgnoreCase)
            || s.Contains("per_day", StringComparison.OrdinalIgnoreCase) || s.Contains("daily", StringComparison.OrdinalIgnoreCase);
        return Quotas(error).Any(Day) || Day(text);
    }

    /// <summary>The names of the quotas a refusal says were passed.</summary>
    private static IEnumerable<string> Quotas(JsonObject? error) =>
        Details(error).SelectMany(d => d["violations"] is JsonArray v ? v.OfType<JsonObject>() : []).Select(v => $"{v["quotaId"]} {v["quotaMetric"]}");

    /// <summary>Google's words for a generation its rules on content ended (aistudio.google.com/docs/api-errors).</summary>
    private static readonly HashSet<string> Blocked = new(StringComparer.OrdinalIgnoreCase)
        { "safety", "recitation", "language", "prohibited_content", "spii", "blocklist", "content_blocked" };

    /// <summary>RetryInfo's delay ("39s", "1.5s").</summary>
    private static TimeSpan? RetryDelay(JsonObject? error)
    {
        var delay = Details(error).Select(d => d["retryDelay"]?.ToString()).FirstOrDefault(d => d is { Length: > 1 });
        return delay is not null && double.TryParse(delay.TrimEnd('s'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)
            && s is > 0 and < 86_400 ? TimeSpan.FromSeconds(Math.Ceiling(s)) : null;
    }

    /// <summary>The HTTP status an error inside a stream stands for.</summary>
    private static int StatusOf(string code) => code.ToLowerInvariant() switch
    {
        "authentication" => 401,
        "payment_required" => 402,
        "permission_denied" => 403,
        "not_found" or "model_not_found" => 404,
        "rate_limit_exceeded" or "quota_exceeded" or "too_many_requests" => 429,
        "invalid_request" or "failed_precondition" or "parameter_unknown" or "out_of_range" => 400,
        "service_unavailable" => 503,
        "deadline_exceeded" => 504,
        _ => 500,
    };

    private static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;

    /// <summary>The address of the verification page for the key's own project, when Google's text has it.</summary>
    private static string? Link(string text)
    {
        var at = text.IndexOf("https://aistudio.google.com/verify", StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var end = text.IndexOfAny([' ', ',', '\n', '"', ')'], at);
        return (end < 0 ? text[at..] : text[at..end]).TrimEnd('.');
    }
}
