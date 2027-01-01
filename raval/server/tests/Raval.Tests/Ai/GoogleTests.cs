using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Ai;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Scheduling;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Ai;

/// <summary>Google AI Studio as a provider: what is sent to it, how its refusals are told, and when its day begins anew.</summary>
public class GoogleApiTests
{
    private readonly FakeGoogle _google = new();

    private OpenAiClient Client(string? key = null, string url = GoogleApi.BaseUrl)
    {
        var net = new FakeNetwork();
        net.Route(FakeGoogle.Host, _google.Handle);
        return new(() => new HttpClient(net.Handler(), disposeHandler: true), url, key ?? _google.Key, ProviderFlavor.Google);
    }

    private static readonly JsonObject Schema = (JsonObject)JsonNode.Parse("""{"type": "object", "properties": {"a": {"type": "string"}}, "required": ["a"]}""")!;

    private static async Task<string> Chat(OpenAiClient client, ProviderCaps? caps = null, string model = "gemini-helium", JsonObject? schema = null)
    {
        var text = "";
        var call = new ChatCall(model, [ChatMessage.System("قاعدهٔ یک"), ChatMessage.System("قاعدهٔ دو"), ChatMessage.User("سلام")], 0.2, 100, schema, null);
        await foreach (var e in client.ChatStream(call, caps ?? new ProviderCaps(), TimeSpan.FromSeconds(5), CancellationToken.None))
            if (e is TextEvent t) text += t.Text;
        return text;
    }

    [Theory]
    [InlineData("https://generativelanguage.googleapis.com/v1beta/openai/")]
    [InlineData("https://generativelanguage.googleapis.com")] // as much of it as was typed
    [InlineData("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions")]
    public async Task ChatGoesToTheCompatibleEndpointWithRoomForTheThinking(string url)
    {
        Assert.Equal("پاسخ gemini-helium", await Chat(Client(url: url), model: "models/gemini-helium"));
        var body = Assert.Single(_google.Chats);
        Assert.Equal("gemini-helium", body["model"]!.GetValue<string>());
        Assert.Equal(100 + GoogleApi.ThinkingRoom, body["max_tokens"]!.GetValue<int>());
        Assert.Equal("low", body["reasoning_effort"]!.GetValue<string>());
        Assert.False(body.ContainsKey("temperature"));
        // what the system says is one text before the person's
        Assert.Equal(["system:قاعدهٔ یک\n\nقاعدهٔ دو", "user:سلام"], body["messages"]!.AsArray().Select(m => $"{m!["role"]}:{m["content"]}"));
    }

    [Fact]
    public async Task ASchemaGoogleCannotCompileGoesAsInstructionsAndOnlyThatOne()
    {
        var deep = (JsonObject)JsonNode.Parse("""{"type": "object", "properties": {"deep": {"type": "string"}}}""")!;
        _google.TooDeep = s => s["properties"]!.AsObject().ContainsKey("deep");
        var (client, caps) = (Client(), new ProviderCaps());
        await Chat(client, caps, schema: deep);
        Assert.Equal([true, false], _google.Chats.Select(c => c.ContainsKey("response_format")));
        Assert.Contains("deep", _google.Chats.Last()["messages"]![0]!["content"]!.GetValue<string>());
        _google.Chats.Clear();
        await Chat(client, caps, schema: deep);
        await Chat(client, caps, schema: Schema);
        Assert.Equal([false, true], _google.Chats.Select(c => c.ContainsKey("response_format")));
    }

    [Fact]
    public async Task AModelThatDoesNotKnowTheThinkingOptionIsAskedWithoutIt()
    {
        _google.WithoutThinking.Add("gemini-3.5-flash-lite");
        var (client, caps) = (Client(), new ProviderCaps());
        await Chat(client, caps, "gemini-3.5-flash-lite", Schema);
        await Chat(client, caps, "gemini-3.5-flash-lite");
        await Chat(client, caps);
        Assert.Equal([true, false, false, true], _google.Chats.Select(c => c.ContainsKey("reasoning_effort")));
        Assert.True(_google.Chats.ElementAt(1).ContainsKey("response_format")); // the schema was not what it refused
    }

    [Fact]
    public async Task AnErrorInsideAStreamMeansWhatItMeansOutsideOne()
    {
        _google.StreamErrors["gemini-helium"] = """{"code": "quota_exceeded", "message": "Daily quota exceeded."}""";
        var daily = await Assert.ThrowsAsync<ProviderException>(() => Chat(Client()));
        Assert.Equal((ProviderErrorKind.RateLimited, true), (daily.Kind, daily.Daily));
        _google.StreamErrors["gemini-helium"] = """{"code": 503, "message": "The model is overloaded.", "status": "UNAVAILABLE"}""";
        var busy = await Assert.ThrowsAsync<ProviderException>(() => Chat(Client()));
        Assert.Equal((ProviderErrorKind.Server, false), (busy.Kind, busy.Daily));
        Assert.Contains("The model is overloaded.", busy.Message);
    }

    [Theory] // (Google writes its own reason after the word)
    [InlineData("content_filter")]
    [InlineData("content_filter: PROHIBITED_CONTENT")]
    public async Task AnAnswerItsRulesEndedIsNoAnswer(string ending)
    {
        _google.Endings["gemini-helium"] = ending;
        var e = await Assert.ThrowsAsync<ProviderException>(() => Chat(Client()));
        Assert.Equal((ProviderErrorKind.Withheld, false), (e.Kind, e.IsProviderFault));
        _google.Endings["gemini-helium"] = "length"; // cut at its limit: still an answer
        Assert.Equal("پاسخ gemini-helium", await Chat(Client()));
    }

    [Fact]
    public async Task EachTextGetsAVectorOfItsOwnInBatchesOfAHundred()
    {
        var texts = Enumerable.Range(0, 250).Select(i => $"بند {i}").ToList();
        var (vectors, tokens) = await Client().Embed("gemini-embedding-2", texts, CancellationToken.None, queries: [.. texts.Select((_, i) => i == 249)]);
        Assert.Equal([100, 100, 50], _google.Embeds.Select(e => e.Body["requests"]!.AsArray().Count));
        Assert.Equal((250, 1000), (vectors.Length, tokens));
        Assert.All(vectors, v => Assert.Equal(GoogleApi.Dimensions, v.Length));
        Assert.All(vectors, v => Assert.Equal(1, v.Sum(x => (double)x * x), 3)); // of length one, whatever came
        string Sent(int batch, int i) => _google.Embeds.ElementAt(batch).Body["requests"]![i]!["content"]!["parts"]![0]!["text"]!.GetValue<string>();
        Assert.Equal("title: none | text: بند 0", Sent(0, 0));
        Assert.Equal("task: search result | query: بند 249", Sent(2, 49));
        // the older model is told the task in a field of its own
        _google.Embeds.Clear();
        await Client().Embed("gemini-embedding-001", ["پرسش", "سند"], CancellationToken.None, queries: [true, false]);
        var requests = _google.Embeds.Single().Body["requests"]!.AsArray();
        Assert.Equal(["RETRIEVAL_QUERY:پرسش", "RETRIEVAL_DOCUMENT:سند"], requests.Select(r => $"{r!["taskType"]}:{r["content"]!["parts"]![0]!["text"]}"));
    }

    [Fact]
    public async Task TheListOfModelsIsReadWithoutTheirPrefix() =>
        Assert.Equal(_google.Models, await Client().Models(CancellationToken.None));

    public static TheoryData<int, string, ProviderErrorKind, bool, string> Refusals => new()
    {
        { 400, """{"error": {"code": 400, "message": "API key not valid. Please pass a valid API key.", "status": "INVALID_ARGUMENT", "details": [{"reason": "API_KEY_INVALID"}]}}""", ProviderErrorKind.Auth, false, "این کلید را نپذیرفت" },
        { 401, """[{"error": {"code": 401, "message": "Request had invalid authentication credentials.", "status": "UNAUTHENTICATED"}}]""", ProviderErrorKind.Auth, false, "تا یک دقیقه" },
        { 400, "[{\"error\": " + FakeGoogle.WrongKey + "}]", ProviderErrorKind.Auth, false, "این کلید را نپذیرفت" },
        { 400, """[{"error": {"code": 400, "message": "Please pass a valid API key", "status": "INVALID_ARGUMENT"}}]""", ProviderErrorKind.Auth, false, "این کلید را نپذیرفت" },
        { 403, """{"error": {"code": 403, "message": "Your API key was reported as leaked. Please use another API key.", "status": "PERMISSION_DENIED"}}""", ProviderErrorKind.Auth, false, "افشا شده" },
        { 403, """{"error": {"code": 403, "message": "Project 123456789012 must be verified before it can use the Gemini API Free tier. Verify the project at https://aistudio.google.com/verify?project=123456789012, or set up billing at https://aistudio.google.com/billing.", "details": [{"reason": "FREE_TIER_VERIFICATION_REQUIRED"}]}}""", ProviderErrorKind.Auth, false, "باز کنید: https://aistudio.google.com/verify?project=123456789012" },
        { 400, """{"error": {"code": 400, "message": "User location is not supported for the API use.", "status": "FAILED_PRECONDITION"}}""", ProviderErrorKind.Auth, false, "fra1" },
        { 403, """{"error": {"code": 403, "message": "Generative Language API has not been used in project 1 before or it is disabled.", "details": [{"reason": "SERVICE_DISABLED"}]}}""", ProviderErrorKind.Auth, false, "Google AI Studio" },
        { 402, """{"error": {"code": "payment_required", "message": "Prepaid credits are depleted."}}""", ProviderErrorKind.Auth, false, "billing" },
        { 429, """{"error": {"code": 429, "message": "Your project has exceeded its monthly spending cap. Please go to AI Studio to manage your project spend cap.", "status": "RESOURCE_EXHAUSTED"}}""", ProviderErrorKind.Auth, false, "سقف هزینهٔ ماهانهٔ این پروژه" },
        { 404, """[{"error": {"code": 404, "message": "models/gemini-x is not found", "status": "NOT_FOUND"}}]""", ProviderErrorKind.NotFound, false, "«gemini-x»" },
        { 429, "[{\"error\": " + FakeGoogle.Daily("gemini-x") + "}]", ProviderErrorKind.RateLimited, true, "سهمیهٔ امروز مدل «gemini-x»" },
        { 429, "{\"error\": " + FakeGoogle.Minute("gemini-x") + "}", ProviderErrorKind.RateLimited, false, "هر دقیقهٔ" },
        { 429, """{"error": {"code": "quota_exceeded", "message": "Daily limit reached."}}""", ProviderErrorKind.RateLimited, true, "سهمیهٔ امروز" },
        { 429, """{"error": {"code": 429, "message": "Quota exceeded for metric: free_tier_requests, limit: 0, model: gemini-x", "status": "RESOURCE_EXHAUSTED"}}""", ProviderErrorKind.RateLimited, true, "پلن رایگان Google نیست" },
        { 429, """{"error": {"code": 429, "message": "Resource has been exhausted.", "status": "RESOURCE_EXHAUSTED"}}""", ProviderErrorKind.RateLimited, false, "Resource has been exhausted." },
        { 400, """{"error": {"code": "prohibited_content", "message": "Prohibited content guidelines blocked the request."}}""", ProviderErrorKind.Withheld, false, "محتوای این متن را نپذیرفت" },
        { 503, """{"error": {"code": 503, "message": "The model is overloaded.", "status": "UNAVAILABLE"}}""", ProviderErrorKind.Server, false, "The model is overloaded." },
        { 400, """{"error": {"code": 400, "message": "The input token count (2000000) exceeds the maximum number of tokens allowed.", "status": "INVALID_ARGUMENT"}}""", ProviderErrorKind.BadRequest, false, "HTTP 400" },
        { 502, "<html>bad gateway</html>", ProviderErrorKind.Server, false, "HTTP 502" },
    };

    [Theory, MemberData(nameof(Refusals))]
    public void EveryRefusalIsToldInPersianWithWhatToDo(int status, string body, ProviderErrorKind kind, bool daily, string says)
    {
        var e = GoogleApi.Explain(status, body, "gemini-x");
        Assert.Equal((kind, daily, status), (e.Kind, e.Daily, e.Status));
        Assert.Contains(says, e.Message);
        Assert.Equal(body.Contains("PerMinute") ? TimeSpan.FromSeconds(17) : null, e.RetryAfter);
    }

    [Theory] // midnight on the Pacific coast; the clocks there go forward on 2027-03-14 and back on 2027-11-07
    [InlineData("2027-01-01T07:59:59Z", "2027-01-01T08:00:00Z")]
    [InlineData("2027-01-01T08:00:00Z", "2027-01-02T08:00:00Z")]
    [InlineData("2027-03-14T07:30:00Z", "2027-03-14T08:00:00Z")]
    [InlineData("2027-03-14T08:00:00Z", "2027-03-15T07:00:00Z")]
    [InlineData("2027-07-01T06:59:00Z", "2027-07-01T07:00:00Z")]
    [InlineData("2027-11-07T06:30:00Z", "2027-11-07T07:00:00Z")]
    [InlineData("2027-11-07T07:00:00Z", "2027-11-08T08:00:00Z")]
    [InlineData("2027-12-31T23:00:00Z", "2028-01-01T08:00:00Z")]
    public void TheDayBeginsAtMidnightOnThePacificCoast(string now, string reset) =>
        Assert.Equal(DateTimeOffset.Parse(reset, CultureInfo.InvariantCulture), GoogleApi.NextReset(DateTimeOffset.Parse(now, CultureInfo.InvariantCulture)));

    [Fact]
    public void AKnownModelIsNamedOnceAndTheDefaultsAreFree()
    {
        Assert.Equal(GoogleApi.Known.Count, GoogleApi.Known.Select(m => m.Id).Distinct().Count());
        Assert.All(GoogleApi.DefaultChat.Append(GoogleApi.DefaultEmbed), id => Assert.True(GoogleApi.Known.Single(m => m.Id == id).Free, id));
        Assert.True(GoogleApi.DefaultChat.Count <= GoogleApi.MaxModels);
    }
}

/// <summary>The connection to Google AI Studio on the administration page, against a server that answers as Google does.</summary>
public class GoogleConnectionTests(AiTestApp app) : IClassFixture<AiTestApp>
{
    private static readonly string[] Chain = ["gemini-helium", "gemini-4-hydrogen", "gemini-3.5-flash-lite"];

    private async Task<(FakeGoogle Google, HttpClient Admin)> Start(bool save = true)
    {
        await app.Database.Db.Exec("delete from ai.providers where kind <> 'managed'");
        await app.Settings(s => { s.AllowExternalProviders = false; s.Enabled = true; });
        await Router.Reload();
        var google = new FakeGoogle();
        app.Network.Route(FakeGoogle.Host, google.Handle);
        var name = "g_" + Guid.NewGuid().ToString("N")[..8];
        await app.CreateUser(name, admin: true);
        var admin = await app.Login(name);
        if (save) await admin.PutJson("/api/ai/admin/google", new { apiKey = google.Key, models = Chain, embed = "gemini-embedding-2" });
        return (google, admin);
    }

    private ProviderRouter Router => app.Services.GetRequiredService<ProviderRouter>();

    private async Task<string> Ask(string text = "سلام", AiCapability capability = AiCapability.Chat) =>
        (await app.Ai.Chat(new ChatRequest { Messages = [ChatMessage.User(text)], Capability = capability, MaxTokens = 50 }, new AiCaller(Guid.CreateVersion7(), "assistant"))).Content;

    /// <summary>The same question, its answer watched as it is written.</summary>
    private async Task<string> Watch()
    {
        var text = new StringBuilder();
        await foreach (var d in app.Ai.ChatStream(new ChatRequest { Messages = [ChatMessage.User("سلام")], MaxTokens = 50 }, new AiCaller(Guid.CreateVersion7(), "assistant"))) text.Append(d.Text);
        return text.ToString();
    }

    private static string State(JsonNode view, string model) => view["targets"]!.AsArray().Single(t => t!["model"]!.GetValue<string>() == model)!["state"]!.GetValue<string>();

    [DbFact]
    public async Task SavingTheKeyConnectsGoogleAndNothingElseIsNeeded()
    {
        var (google, admin) = await Start(save: false);
        var empty = await admin.GetJson("/api/ai/admin/google");
        Assert.Null(empty["provider"]);
        Assert.Equal(GoogleApi.DefaultChat, empty["defaults"]!["models"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.False(empty["allowed"]!.GetValue<bool>());

        // without a key, with one that is none, without a model: refused, each at its field
        async Task Refused(string field, object body)
        {
            var r = await admin.PutAsJsonAsync("/api/ai/admin/google", body);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
            Assert.NotNull(JsonNode.Parse(await r.Content.ReadAsStringAsync())!["errors"]![field]);
        }
        await Refused("apiKey", new { models = Chain });
        await Refused("apiKey", new { apiKey = "کلید من", models = Chain });
        await Refused("models", new { apiKey = google.Key, models = Array.Empty<string>() });

        var view = await admin.PutJson("/api/ai/admin/google", new { apiKey = " " + google.Key + " ", models = new[] { "models/gemini-helium", "gemini-4-hydrogen", "gemini-helium" }, embed = "gemini-embedding-2" });
        Assert.Equal("••••••••", view["provider"]!["apiKey"]!.GetValue<string>());
        Assert.Equal(["gemini-helium", "gemini-4-hydrogen"], view["provider"]!["models"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.True(view["allowed"]!.GetValue<bool>());
        Assert.DoesNotContain(google.Key, view.ToJsonString());
        Assert.DoesNotContain(google.Key, await app.Database.Db.Scalar<string>("select api_key from ai.providers where settings->>'service' = 'google'") ?? "");
        Assert.Equal(1, await app.Database.Db.Scalar<int>("select count(*)::int from ai.providers where settings->>'service' = 'google'"));
        Assert.Equal(2, await app.Database.Db.Scalar<int>("select count(*)::int from core.audit_log where action in ('ai.provider_created', 'settings.changed') and actor_name like 'g\\_%' and at > now() - interval '1 minute' and details::text not like '%AQ.%' and actor_id = (select created_by from ai.providers where settings->>'service' = 'google')"));

        Assert.Equal("پاسخ gemini-helium", await Ask());
        Assert.Equal(GoogleApi.Dimensions, app.Ai.EmbeddingDimensions);

        // saved again without the key: the stored one stays, and there is still one connection
        await admin.PutJson("/api/ai/admin/google", new { apiKey = "••••••••", models = Chain, large = "gemini-4-neon", embed = "gemini-embedding-2" });
        Assert.Equal(1, await app.Database.Db.Scalar<int>("select count(*)::int from ai.providers where settings->>'service' = 'google'"));
        Assert.Equal("پاسخ gemini-4-neon", await Ask(capability: AiCapability.ChatLarge));
    }

    [DbFact]
    public async Task OnlyWhoManagesAiReachesTheConnection()
    {
        await Start(save: false);
        await app.CreateUser("g_plain_" + Guid.NewGuid().ToString("N")[..6]);
        var name = await app.Database.Db.Scalar<string>("select username::text from iam.users where username like 'g\\_plain%' order by created_at desc limit 1");
        var user = await app.Login(name!);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/ai/admin/google")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync("/api/ai/admin/google", new { models = Chain })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync("/api/ai/admin/google/test", new { models = Chain })).StatusCode);
    }

    [DbFact]
    public async Task AModelWhoseQuotaOfTheDayIsUsedUpRestsAndTheNextOneAnswers()
    {
        var (google, admin) = await Start();
        google.Refusals["gemini-helium"] = (429, FakeGoogle.Daily("gemini-helium"));
        Assert.Equal("پاسخ gemini-4-hydrogen", await Ask());
        Assert.Equal("پاسخ gemini-4-hydrogen", await Ask());
        Assert.Equal(["gemini-helium", "gemini-4-hydrogen", "gemini-4-hydrogen"], google.Asked); // not asked again today
        var view = await admin.GetJson("/api/ai/admin/google");
        Assert.Equal(("resting", "ready"), (State(view, "gemini-helium"), State(view, "gemini-4-hydrogen")));
        var until = view["targets"]!.AsArray().Single(t => t!["model"]!.GetValue<string>() == "gemini-helium")!["until"]!.GetValue<DateTime>();
        Assert.InRange((until - view["resetAt"]!.GetValue<DateTime>()).TotalSeconds, -5, 5);

        // all of them: the person is told when it answers again, and nothing is asked of Google
        google.Refusals["gemini-4-hydrogen"] = (429, FakeGoogle.Daily("gemini-4-hydrogen"));
        google.Refusals["gemini-3.5-flash-lite"] = (429, FakeGoogle.Daily("gemini-3.5-flash-lite"));
        var used = await Assert.ThrowsAsync<AiUnavailableException>(() => Ask());
        Assert.Contains("سهمیهٔ امروز", used.Message);
        Assert.Contains("به وقت تهران", used.Message);
        var asked = google.Asked.Length;
        Assert.Contains("سهمیهٔ امروز", (await Assert.ThrowsAsync<AiUnavailableException>(() => Ask())).Message);
        Assert.Equal(asked, google.Asked.Length);

        // the key of another project has quotas of its own: saving it asks the models again
        google.Refusals.Clear();
        google.Key = "AQ.another-project";
        await admin.PutJson("/api/ai/admin/google", new { apiKey = google.Key, models = Chain, embed = "gemini-embedding-2" });
        Assert.Equal("پاسخ gemini-helium", await Ask());
    }

    [DbFact]
    public async Task AModelRefusedForAMinuteHandsItsCallToTheNext()
    {
        var (google, admin) = await Start();
        google.Refusals["gemini-helium"] = (429, FakeGoogle.Minute("gemini-helium"));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("پاسخ gemini-4-hydrogen", await Ask());
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), clock.Elapsed.ToString()); // not the 17 seconds Google named
        var rests = (await admin.GetJson("/api/ai/admin/google"))["targets"]!.AsArray().Single(t => t!["model"]!.GetValue<string>() == "gemini-helium")!;
        Assert.Equal("resting", rests["state"]!.GetValue<string>());
        Assert.InRange((rests["until"]!.GetValue<DateTime>() - DateTime.UtcNow).TotalSeconds, 0, 18);
    }

    [DbFact]
    public async Task TheStrongModelRefusedForAMinuteHandsItsCallToTheChatModels()
    {
        var (google, admin) = await Start();
        await admin.PutJson("/api/ai/admin/google", new { models = Chain, large = "gemini-4-neon", embed = "gemini-embedding-2" });
        google.Refusals["gemini-4-neon"] = (429, FakeGoogle.Minute("gemini-4-neon"));
        Assert.Equal("پاسخ gemini-helium", await Ask(capability: AiCapability.ChatLarge).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["gemini-4-neon", "gemini-helium"], google.Asked);
    }

    [DbFact]
    public async Task ASearchDoesNotWaitOutAMinutesQuota()
    {
        var (google, _) = await Start();
        google.Refusals["gemini-embedding-2"] = (429, FakeGoogle.Minute("gemini-embedding-2"));
        var person = Guid.CreateVersion7();
        Task<float[][]> Search() => app.Ai.Embed(["شرایط وام"], new AiCaller(person, "docs.search", AiPriority.Interactive)).WaitAsync(TimeSpan.FromSeconds(10));
        // the one Google refuses, and the next, while the model still rests: each is told at once, and the document waits
        await Assert.ThrowsAsync<AiBusyException>(Search);
        using var gone = new CancellationTokenSource();
        var document = app.Ai.Embed(["متن سند"], new AiCaller(person, "docs.embed", AiPriority.Background), gone.Token);
        await Assert.ThrowsAsync<AiBusyException>(Search);
        Assert.Single(google.Embeds);
        Assert.False(document.IsCompleted);
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => document);
    }

    [DbFact]
    public async Task AnAnswerWithoutWordsIsNoAnswerAndTheNextModelIsAsked()
    {
        var (google, _) = await Start();
        google.Reply = body => body["model"]!.GetValue<string>() == "gemini-helium" ? "" : "پاسخ";
        Assert.Equal("پاسخ", await Ask());
        Assert.Equal(["gemini-helium", "gemini-4-hydrogen"], google.Asked);

        // none of them has a word to say: whoever watches is told, not shown an empty answer; who reads the whole answer gets
        // it as it is (a job asks again later, a prompt may ask for nothing)
        google.Chats.Clear();
        google.Reply = _ => "";
        var told = await Assert.ThrowsAsync<AiUnavailableException>(Watch);
        Assert.Contains("پاسخی ننوشت", told.Message);
        Assert.True(told.Reached); // the models did read the text
        Assert.Equal(Chain, google.Asked);
        Assert.Equal("", await Ask());

        // the first has nothing to say and the others do not answer: that nothing is still the answer, and was read by a model
        foreach (var m in Chain[1..]) google.Refusals[m] = (500, """{"code": 500, "message": "boom", "status": "INTERNAL"}""");
        Assert.Equal("", await Ask());
        Assert.True((await Assert.ThrowsAsync<AiUnavailableException>(Watch)).Reached);
        google.Refusals["gemini-helium"] = (500, """{"code": 500, "message": "boom", "status": "INTERNAL"}""");
        Assert.False((await Assert.ThrowsAsync<AiUnavailableException>(Watch)).Reached);
        google.Refusals.Clear();

        // what its rules refuse is asked of no other model, and the model stays in use for everyone else
        google.Chats.Clear();
        google.Reply = _ => "آغاز پاسخ";
        google.Endings["gemini-helium"] = "content_filter";
        for (var i = 0; i < 4; i++)
        {
            var refused = await Assert.ThrowsAsync<AiUnavailableException>(() => Ask());
            Assert.Contains("محتوای آن را نپذیرفت", refused.Message);
            Assert.True(refused.Reached);
        }
        Assert.Equal(["gemini-helium", "gemini-helium", "gemini-helium", "gemini-helium"], google.Asked);
        google.Endings.Clear();
        Assert.Equal("آغاز پاسخ", await Ask());
        Assert.Equal("gemini-helium", google.Asked.Last());
    }

    [DbFact]
    public async Task AnEmptyAnswerIsNotLostWhenTheNextModelRefusesTheRequest()
    {
        var (google, _) = await Start();
        google.Reply = body => body["model"]!.GetValue<string>() == Chain[0] ? "" : "پاسخ";
        google.Refusals[Chain[1]] = (400, """{"code": 400, "message": "The request is invalid.", "status": "INVALID_ARGUMENT"}""");
        var person = Guid.CreateVersion7();
        var request = new ChatRequest { Messages = [ChatMessage.User("سلام")], MaxTokens = 50 };
        Assert.Equal(("", Chain[0]), await app.Ai.Chat(request, new AiCaller(person, "assistant")) is var r ? (r.Content, r.Model) : default);
        Assert.Equal([Chain[0], Chain[1]], google.Asked);
        // the use is that of the model whose answer it is
        await app.FlushUsage();
        Assert.Equal((Chain[0], "ok"), await app.Database.Db.One<(string, string)>("select model, status from ai.usage where user_id = @person", new { person }));

        // where JSON is asked for an empty text is none: the next model's refusal is told, and nothing asked a second time (it would
        // be refused again)
        google.Chats.Clear();
        var schema = JsonNode.Parse("""{"type": "object", "properties": {"a": {"type": "string"}}}""")!;
        var refused = await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.ChatJson([ChatMessage.User("سلام")], schema, new AiCaller(person, "assistant")));
        Assert.Contains("نپذیرفت", refused.Message);
        Assert.DoesNotContain(Chain[0], google.Asked.Skip(1));
        // one that merely fails has refused nothing: the first is asked once more, as where there is no other, and has an answer now
        google.Chats.Clear();
        foreach (var m in Chain[1..]) google.Refusals[m] = (500, """{"code": 500, "message": "boom", "status": "INTERNAL"}""");
        google.Reply = body => body["model"]!.GetValue<string>() == Chain[0] && google.Asked.Count(m => m == Chain[0]) > 1 ? """{"a": "ب"}""" : "";
        Assert.Equal("ب", (await app.Ai.ChatJson([ChatMessage.User("سلام")], schema, new AiCaller(person, "assistant")))["a"]!.ToString());

        // and what the rules of the next refuse is told to whoever can change the text
        google.Refusals.Clear();
        google.Reply = body => body["model"]!.GetValue<string>() == Chain[0] ? "" : "پاسخ";
        google.Endings[Chain[1]] = "content_filter";
        Assert.Contains("محتوای آن را نپذیرفت", (await Assert.ThrowsAsync<AiUnavailableException>(() => Ask())).Message);
    }

    [DbFact]
    public async Task AModelThatBeganToAnswerHasReadTheText()
    {
        var (google, _) = await Start();
        foreach (var m in Chain) google.BreaksOff.Add(m);
        Assert.True((await Assert.ThrowsAsync<AiUnavailableException>(Watch)).Reached);
        Assert.Equal(Chain, google.Asked);
        // an error in place of an answer is none, though it too comes with a 200
        google.BreaksOff.Clear();
        foreach (var m in Chain) google.StreamErrors[m] = """{"code": 503, "message": "The model is overloaded.", "status": "UNAVAILABLE"}""";
        Assert.False((await Assert.ThrowsAsync<AiUnavailableException>(Watch)).Reached);
    }

    [DbFact]
    public async Task AKeyIsWorthKeepingOnlyWhenAModelAnswersWithIt()
    {
        var (google, admin) = await Start();
        async Task<(bool Ok, bool Taken)> Test()
        {
            var t = await admin.PostJson("/api/ai/admin/google/test", new { models = Chain, embed = "gemini-embedding-2" });
            return (t["ok"]!.GetValue<bool>(), t["taken"]!.GetValue<bool>());
        }
        Assert.Equal((true, true), await Test());
        // Google lists its models for the key, and refuses it to every one of them
        foreach (var m in Chain) google.Refusals[m] = (403, """{"code": 403, "message": "Project 1 must be verified before it can use the Gemini API Free tier.", "status": "PERMISSION_DENIED"}""");
        Assert.Equal((false, false), await Test());
        // not in the plan of the key's project: no model of the list will ever answer
        foreach (var m in Chain) google.Refusals[m] = (429, $$"""{"code": 429, "message": "Quota exceeded, limit: 0, model: {{m}}", "status": "RESOURCE_EXHAUSTED"}""");
        Assert.Equal((false, false), await Test());
        // used up for today: the key is good, and tomorrow they answer
        foreach (var m in Chain) google.Refusals[m] = (429, FakeGoogle.Daily(m));
        Assert.Equal((false, true), await Test());
        // one that answers is enough
        google.Refusals.Remove("gemini-4-hydrogen", out _);
        Assert.Equal((false, true), await Test());
        // an empty answer is none
        google.Refusals.Clear();
        google.Reply = _ => "";
        Assert.Equal((false, false), await Test());
    }

    [DbFact]
    public async Task AWrongKeyIsToldAndTheOtherModelsAreNotAskedInVain()
    {
        var (google, admin) = await Start();
        google.Key = "AQ.changed-at-google";
        var e = await Assert.ThrowsAnyAsync<Exception>(() => Ask());
        Assert.DoesNotContain("AQ.", e.Message);
        // the page's own test says what is wrong, once
        var test = await admin.PostJson("/api/ai/admin/google/test", new { models = Chain, embed = "gemini-embedding-2" });
        Assert.False(test["ok"]!.GetValue<bool>());
        var check = Assert.Single(test["checks"]!.AsArray())!;
        Assert.Equal("models", check["name"]!.GetValue<string>());
        Assert.Contains("این کلید را نپذیرفت", check["detail"]!.GetValue<string>());
    }

    [DbFact]
    public async Task TheTestAsksEveryModelWithTheKeyOnThePage()
    {
        var (google, admin) = await Start(save: false);
        google.Refusals["gemini-4-neon"] = (429, """{"code": 429, "message": "Quota exceeded, limit: 0, model: gemini-4-neon", "status": "RESOURCE_EXHAUSTED"}""");
        var test = await admin.PostJson("/api/ai/admin/google/test", new { apiKey = google.Key, models = new[] { "gemini-helium", "gemini-nothing" }, large = "gemini-4-neon", embed = "gemini-embedding-2" });
        Assert.False(test["ok"]!.GetValue<bool>());
        var checks = test["checks"]!.AsArray().Select(c => (Name: c!["name"]!.GetValue<string>(), Model: c["model"]?.GetValue<string>(), Ok: c["ok"]!.GetValue<bool>(), Detail: c["detail"]?.GetValue<string>())).ToList();
        Assert.Equal([("models", null, true), ("chat", "gemini-helium", true), ("chat", "gemini-nothing", false), ("chatLarge", "gemini-4-neon", false), ("embed", "gemini-embedding-2", true)],
            checks.Select(c => (c.Name, c.Model, c.Ok)));
        Assert.Contains("«gemini-nothing»", checks[2].Detail);
        Assert.Contains("پلن رایگان", checks[3].Detail);
        Assert.Contains("768", checks[4].Detail);
        // those that answer in text, for the page's list
        Assert.DoesNotContain("gemini-3.1-flash-image", test["available"]!.AsArray().Select(m => m!.GetValue<string>()));
        Assert.Contains("gemini-helium", test["available"]!.AsArray().Select(m => m!.GetValue<string>()));
        // nothing was saved
        Assert.Null((await admin.GetJson("/api/ai/admin/google"))["provider"]);
    }

    [DbFact]
    public async Task ASearchAndADocumentAreEmbeddedAsWhatTheyAre()
    {
        var (google, _) = await Start();
        var person = Guid.CreateVersion7();
        var search = app.Ai.Embed(["شرایط وام"], new AiCaller(person, "docs.search"));
        var document = app.Ai.Embed(["شرایط وام"], new AiCaller(person, "docs.embed"));
        await Task.WhenAll(search, document);
        var sent = google.Embeds.SelectMany(e => e.Body["requests"]!.AsArray()).Select(r => r!["content"]!["parts"]![0]!["text"]!.GetValue<string>()).Order(StringComparer.Ordinal);
        Assert.Equal(["task: search result | query: شرایط وام", "title: none | text: شرایط وام"], sent);
        Assert.NotEqual((await search)[0], (await document)[0]);
    }
}
