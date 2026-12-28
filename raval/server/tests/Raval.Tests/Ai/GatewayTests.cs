using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Raval.Core.Ai;
using Raval.Core.Resources;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Ai;

/// <summary>The real gateway against fake OpenAI-compatible servers: streaming, structured output, embedding
/// batches, fallback and circuit breaker, cancellation, quotas, redaction, brownout and usage rows.</summary>
public class GatewayTests(AiTestApp app) : IClassFixture<AiTestApp>
{
    private static readonly Guid Person = new("00000000-0000-0000-0000-00000000a001");

    private async Task Reset()
    {
        await app.Database.Db.Exec("delete from ai.providers where kind <> 'managed'");
        await app.Services.GetRequiredService<ProviderRouter>().Reload();
        var settings = app.Services.GetRequiredService<Raval.Core.Settings.SettingsService>();
        await settings.Set(new AiSettings(), null);
        await app.Services.GetRequiredService<AiSettingsCache>().Refresh();
        app.Services.GetRequiredService<AiQuota>().Reset();
        app.Resources.Pressure = Pressure.Normal;
    }

    private static ChatRequest Ask(string text, AiCapability capability = AiCapability.Chat, int maxTokens = 256) =>
        new() { Messages = [ChatMessage.System("دستیار"), ChatMessage.User(text)], Capability = capability, MaxTokens = maxTokens };

    [DbFact]
    public async Task StreamsQueueStatusTextAndFinal()
    {
        await Reset();
        var (_, server) = await app.Provider("llm-stream");
        var deltas = new List<AiDelta>();
        await foreach (var d in app.Ai.ChatStream(Ask("سلام دنیا"), new AiCaller(Person, "assistant"))) deltas.Add(d);
        Assert.Contains(deltas, d => d.Queue is { State: "running" });
        var text = string.Concat(deltas.Where(d => d.Text is not null).Select(d => d.Text));
        Assert.Equal("پاسخ llm-stream: سلام دنیا", text);
        Assert.True(deltas.Count(d => d.Text is not null) >= 3); // really streamed, chunk by chunk
        var final = deltas.Last().Final!;
        Assert.Equal(text, final.Content);
        Assert.Equal(12, final.TokensIn);
        Assert.Equal(4, final.TokensOut);
        Assert.Equal("chat-model", final.Model);
        Assert.Equal("llm-stream", final.Provider);
        var request = Assert.Single(server.ChatRequests);
        Assert.True(request["stream"]!.GetValue<bool>());
        Assert.Equal(256, request["max_tokens"]!.GetValue<int>());
        Assert.Contains("Bearer sk-test-llm-stream", server.Authorization);

        // non-streaming Chat returns the same final result
        var r = await app.Ai.Chat(Ask("دوباره"), new AiCaller(Person, "assistant"));
        Assert.Equal("پاسخ llm-stream: دوباره", r.Content);
        Assert.True(app.Ai.IsAvailable(AiCapability.Chat));
    }

    [DbFact]
    public async Task StructuredOutputWithSchemaAndInstructionFallback()
    {
        await Reset();
        var schema = JsonNode.Parse("""{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}""")!;
        var (_, modern) = await app.Provider("llm-json");
        modern.Reply = _ => """{"title":"فرم مرخصی"}""";
        var json = await app.Ai.ChatJson([ChatMessage.User("یک فرم بساز")], schema, new AiCaller(Person, "forms.generate"));
        Assert.Equal("فرم مرخصی", json["title"]!.GetValue<string>());
        var sent = Assert.Single(modern.ChatRequests);
        Assert.Equal("json_schema", sent["response_format"]!["type"]!.GetValue<string>());
        Assert.Equal(schema.ToJsonString(), sent["response_format"]!["json_schema"]!["schema"]!.ToJsonString());

        await Reset();
        var (_, old) = await app.Provider("llm-old");
        old.RejectResponseFormat = true;
        old.Reply = _ => "```json\n{\"title\":\"فرم وام\"}\n```";
        json = await app.Ai.ChatJson([ChatMessage.User("یک فرم بساز")], schema, new AiCaller(Person, "forms.generate"));
        Assert.Equal("فرم وام", json["title"]!.GetValue<string>());
        var requests = old.ChatRequests.ToList();
        Assert.Equal(2, requests.Count);
        Assert.NotNull(requests[0]["response_format"]);
        Assert.Null(requests[1]["response_format"]);
        Assert.Contains("JSON Schema", requests[1]["messages"]!.AsArray().Last()!["content"]!.GetValue<string>());
        // learned: the next call goes straight with instructions
        await app.Ai.ChatJson([ChatMessage.User("یکی دیگر")], schema, new AiCaller(Person, "forms.generate"));
        Assert.Equal(3, old.ChatRequests.Count);
        Assert.Null(old.ChatRequests.Last()["response_format"]);

        // a provider set to "instructions only" never receives response_format
        await Reset();
        var plain = app.Network.Add("llm-plain");
        plain.Reply = _ => """{"title":"فرم ساده"}""";
        await app.Services.GetRequiredService<ProviderStore>().Create(new ProviderInput("llm-plain", "http://llm-plain/v1", null, new ProviderModels(Chat: "chat-model"),
            Options: new ProviderOptions(JsonSchema: "off")), null);
        await app.Services.GetRequiredService<ProviderRouter>().Reload();
        json = await app.Ai.ChatJson([ChatMessage.User("یک فرم بساز")], schema, new AiCaller(Person, "forms.generate"));
        Assert.Equal("فرم ساده", json["title"]!.GetValue<string>());
        var only = Assert.Single(plain.ChatRequests);
        Assert.Null(only["response_format"]);
        Assert.Null(only["json_schema"]);
    }

    [DbFact]
    public async Task ARefusedJsonCallDoesNotTurnOffStructuredOutput()
    {
        await Reset();
        var schema = JsonNode.Parse("""{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}""")!;
        var (_, tgi) = await app.Provider("llm-tgi");
        tgi.Reply = _ => """{"title":"فرم"}""";

        // TGI's length error is "too long", not "the server does not know response_format"
        tgi.FailStatus = System.Net.HttpStatusCode.UnprocessableEntity;
        tgi.FailMessage = "Input validation error: `inputs` tokens + `max_new_tokens` must be <= 4096. Given: 4000 `inputs` tokens and 500 `max_new_tokens`";
        tgi.FailChat = 1;
        var tooLong = await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.ChatJson([ChatMessage.User("فرم بلند")], schema, new AiCaller(Person, "forms.generate")));
        Assert.Contains("طولانی", tooLong.Message);
        Assert.Single(tgi.ChatRequests); // not asked again with instructions

        // a request the server refuses for another reason: asked again with instructions, refused again — that was not
        // about response_format, so the next call still uses it
        tgi.FailStatus = System.Net.HttpStatusCode.BadRequest;
        tgi.FailMessage = "temperature must be between 0 and 1";
        tgi.FailChat = 2;
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.ChatJson([ChatMessage.User("فرم")], schema, new AiCaller(Person, "forms.generate")));
        var json = await app.Ai.ChatJson([ChatMessage.User("فرم")], schema, new AiCaller(Person, "forms.generate"));
        Assert.Equal("فرم", json["title"]!.GetValue<string>());
        Assert.NotNull(tgi.ChatRequests.Last()["response_format"]);

        // a real refusal of response_format is learned — until the provider is edited (e.g. its server was upgraded)
        tgi.RejectResponseFormat = true;
        await app.Ai.ChatJson([ChatMessage.User("فرم")], schema, new AiCaller(Person, "forms.generate"));
        await app.Ai.ChatJson([ChatMessage.User("فرم")], schema, new AiCaller(Person, "forms.generate"));
        Assert.Null(tgi.ChatRequests.Last()["response_format"]);
        tgi.RejectResponseFormat = false;
        var store = app.Services.GetRequiredService<ProviderStore>();
        var p = (await store.List()).Single(x => x.Name == "llm-tgi");
        await store.Update(p.Id, new ProviderInput(p.Name, p.BaseUrl, null, p.Models, p.Enabled, p.Priority, p.MaxConcurrency, p.Options), null);
        await app.Services.GetRequiredService<ProviderRouter>().Reload();
        await app.Ai.ChatJson([ChatMessage.User("فرم")], schema, new AiCaller(Person, "forms.generate"));
        Assert.NotNull(tgi.ChatRequests.Last()["response_format"]);
    }

    [DbFact]
    public async Task ReasoningOpenedByTheTemplateNeverReachesAStoredAnswer()
    {
        await Reset();
        var (_, thinking) = await app.Provider("llm-thinking");
        // vLLM without a reasoning parser serving a model whose template opens <think> in the prompt
        thinking.Reply = _ => "The user wants a short summary. Let me check the facts first.\n</think>\n\nخلاصهٔ پرونده";
        var summary = await app.Ai.Chat(Ask("خلاصه"), new AiCaller(Person, "process.case_summary"));
        Assert.Equal("خلاصهٔ پرونده", summary.Content);

        thinking.Reply = _ => "I must answer with JSON only.</think>\n{\"title\":\"فرم وام\"}";
        var schema = JsonNode.Parse("""{"type":"object","properties":{"title":{"type":"string"}},"required":["title"]}""")!;
        var json = await app.Ai.ChatJson([ChatMessage.User("فرم")], schema, new AiCaller(Person, "forms.generate"));
        Assert.Equal("فرم وام", json["title"]!.GetValue<string>());
    }

    [DbFact]
    public async Task EmbeddingsOfSeveralCallersGoInOneRequest()
    {
        await Reset();
        var (_, server) = await app.Provider("llm-embed", chat: null, embed: "embed-model", maxConcurrency: 1);
        Assert.Equal("embed-model", app.Ai.EmbeddingModel);
        // the router asks for the vector size of a new embedding model on its own (one request, outside the queue)
        await Wait.Until(() => app.Ai.EmbeddingDimensions == 8, what: "embedding size known");
        var before = server.EmbedRequests.Count;
        server.EmbedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var system = new AiCaller(null, "docs.embed", AiPriority.Background);
        var first = app.Ai.Embed(["الف", "ب"], system);
        await Wait.Until(() => server.EmbedRequests.Count == before + 1, what: "first batch sent");
        var calls = new[]
        {
            app.Ai.Embed(["پ", "ت"], system),
            app.Ai.Embed(["ت", "ث"], new AiCaller(Person, "docs.embed", AiPriority.Background)),
            app.Ai.Embed(["ج"], system),
        };
        await Task.Delay(200);
        Assert.Equal(before + 1, server.EmbedRequests.Count); // the others wait for the slot
        server.EmbedGate.SetResult();
        var results = await Task.WhenAll(calls);
        await first;
        var second = server.EmbedRequests.Skip(before + 1).ToList();
        Assert.Single(second);
        var inputs = second[0]["input"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        Assert.Equal(4, inputs.Count); // merged, the shared text once
        Assert.True(inputs.ToHashSet().SetEquals(["پ", "ت", "ث", "ج"]));
        Assert.All(results.SelectMany(r => r), v => Assert.Equal(8, v.Length));
        Assert.Equal(FakeLlm.Vector("ت", 8), results[0][1]);
        Assert.Equal(results[0][1], results[1][0]);
        Assert.Equal(8, app.Ai.EmbeddingDimensions);
    }

    [DbFact]
    public async Task EmbeddingSizeOfAProviderModelIsLearnedBeforeAnyoneEmbeds()
    {
        await Reset();
        var server = app.Network.Get("llm-dims") ?? app.Network.Add("llm-dims");
        server.Dims = 12;
        await app.Provider("llm-dims", chat: null, embed: "dims-model");
        Assert.Equal("dims-model", app.Ai.EmbeddingModel);
        // documents embed (and RAG embeds the question) only once the size is known: it must not wait for a first call
        await Wait.Until(() => app.Ai.EmbeddingDimensions == 12, what: "embedding size learned");
        await Wait.Until(() => app.Database.Db.Scalar<int?>("select dims from ai.model_dims where model = 'dims-model'").Result == 12, what: "size stored");
    }

    [DbFact]
    public async Task FailingProviderFallsBackAndItsCircuitOpens()
    {
        await Reset();
        var (_, bad) = await app.Provider("llm-bad", priority: 0);
        var (_, good) = await app.Provider("llm-good", priority: 10);
        bad.FailChat = 1000;
        for (var i = 0; i < 6; i++)
        {
            var r = await app.Ai.Chat(Ask("سؤال " + i), new AiCaller(Person, "assistant"));
            Assert.Equal("llm-good", r.Provider);
        }
        // three failures opened the circuit: later calls went straight to the second provider
        Assert.Equal(3, bad.ChatCount);
        Assert.Equal(6, good.ChatCount);
        var router = app.Services.GetRequiredService<ProviderRouter>();
        var badTarget = router.Specs.Single(t => t.ProviderName == "llm-bad");
        Assert.Equal(BreakerState.Open, router.Breaker(badTarget.Id).State);
        var status = app.Ai.Status().Capabilities.Single(c => c.Capability == AiCapability.Chat);
        Assert.True(status.Available);
        Assert.Equal("llm-good", status.Provider);
    }

    [DbFact]
    public async Task AProviderThatNeverAnswersFallsBackAfterTheStallTimeout()
    {
        await Reset();
        var (_, silent) = await app.Provider("llm-silent", priority: 0);
        var (_, good) = await app.Provider("llm-awake", priority: 10);
        await app.Settings(s => { s.StallTimeoutSeconds = 10; s.InteractiveTimeoutSeconds = 40; });
        silent.ChatGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); // takes the request, sends nothing
        try
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var r = await app.Ai.Chat(Ask("سلام"), new AiCaller(Person, "assistant"));
            Assert.Equal("llm-awake", r.Provider);
            Assert.InRange(watch.Elapsed.TotalSeconds, 9, 35); // after the stall timeout, not at the call's deadline
            var router = app.Services.GetRequiredService<ProviderRouter>();
            Assert.NotNull(router.Breaker(router.Specs.Single(t => t.ProviderName == "llm-silent").Id).LastFailureAt);
        }
        finally { silent.ChatGate.TrySetResult(); }
    }

    [DbFact]
    public async Task ARateLimitedProviderTellsTheCallerWhenToTryAgain()
    {
        await Reset();
        var (_, limited) = await app.Provider("llm-limited");
        await app.Settings(s => s.InteractiveTimeoutSeconds = 20);
        limited.FailChat = 1000;
        limited.FailStatus = System.Net.HttpStatusCode.TooManyRequests;
        limited.FailRetryAfter = TimeSpan.FromSeconds(2);
        var e = await Assert.ThrowsAsync<AiBusyException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "assistant")));
        Assert.Equal(2, e.RetryAfterSeconds); // the provider's Retry-After, not a guess
        // asked again after 2 s, then less and less often while it refuses (2, 4, 8 … s): not every 2 s until the deadline
        Assert.InRange(limited.ChatCount, 2, 5);
        // rate limiting is not a fault: the circuit stays closed
        var router = app.Services.GetRequiredService<ProviderRouter>();
        Assert.Equal(BreakerState.Closed, router.Breaker(router.Specs.Single(t => t.ProviderName == "llm-limited").Id).State);
    }

    [DbFact]
    public async Task OnlyProviderDownMeansUnavailable()
    {
        await Reset();
        var (_, bad) = await app.Provider("llm-down");
        bad.FailChat = 1000;
        for (var i = 0; i < 3; i++)
            await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "assistant")));
        // the circuit is open: fail fast, without another request to the provider
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "assistant")));
        Assert.Equal(3, bad.ChatCount);
        Assert.False(app.Ai.IsAvailable(AiCapability.Chat));
    }

    [DbFact]
    public async Task LeavingTheStreamAbortsTheModelRequest()
    {
        await Reset();
        var (_, slow) = await app.Provider("llm-slow");
        slow.ChunkDelay = TimeSpan.FromMilliseconds(100);
        slow.Reply = _ => string.Join(' ', Enumerable.Range(1, 40).Select(i => "واژه" + i));
        using var cts = new CancellationTokenSource();
        var texts = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var d in app.Ai.ChatStream(Ask("طولانی"), new AiCaller(Person, "assistant"), cts.Token))
                if (d.Text is not null && ++texts == 2) cts.Cancel();
        });
        await Wait.Until(() => Volatile.Read(ref slow.Aborted) == 1, what: "model request aborted");
        Assert.Equal(0, slow.Completed);
        await Wait.Until(() => app.Services.GetRequiredService<Raval.Modules.Ai.Scheduling.AiScheduler>().Running == 0, what: "slot released");
        await app.FlushUsage();
        var status = await app.Database.Db.Scalar<string>("select status from ai.usage where provider = 'llm-slow' order by id desc limit 1");
        Assert.Equal("cancelled", status);
    }

    [DbFact]
    public async Task StoppedAndTimedOutAnswersCountAgainstTheQuota()
    {
        await Reset();
        var (_, slow) = await app.Provider("llm-stop");
        slow.ChunkDelay = TimeSpan.FromMilliseconds(60);
        slow.Reply = _ => string.Join(' ', Enumerable.Range(1, 60).Select(i => "واژه" + i));
        var quota = app.Services.GetRequiredService<AiQuota>();

        // the person reads part of the answer and presses «توقف»
        var stopper = Guid.CreateVersion7();
        using (var cts = new CancellationTokenSource())
        {
            var texts = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var d in app.Ai.ChatStream(Ask("طولانی"), new AiCaller(stopper, "assistant"), cts.Token))
                    if (d.Text is not null && ++texts == 3) cts.Cancel();
            });
        }
        await Wait.Until(() => quota.Used(stopper).Result > 0, what: "stopped answer charged");

        // the deadline ends the answer
        var waiter = Guid.CreateVersion7();
        var request = Ask("طولانی");
        await Assert.ThrowsAsync<AiBusyException>(() => app.Ai.Chat(new ChatRequest
        {
            Messages = request.Messages, MaxTokens = request.MaxTokens, Timeout = TimeSpan.FromMilliseconds(500),
        }, new AiCaller(waiter, "assistant")));
        await Wait.Until(() => quota.Used(waiter).Result > 0, what: "timed-out answer charged");

        await app.FlushUsage();
        var rows = (await app.Database.Db.Query<(string Status, int? TokensIn, int? TokensOut)>(
            "select status, tokens_in, tokens_out from ai.usage where user_id = any(@ids) order by status", new { ids = new[] { stopper, waiter } })).ToList();
        Assert.Equal(["cancelled", "timeout"], rows.Select(r => r.Status));
        Assert.All(rows, r => Assert.True(r.TokensIn > 0 && r.TokensOut >= 3, $"{r.Status}: {r.TokensIn}/{r.TokensOut}"));
    }

    [DbFact]
    public async Task DailyQuotaRefusesFurtherCalls()
    {
        await Reset();
        await app.Provider("llm-quota");
        await app.Settings(s => s.DailyTokenQuota = 15);
        var user = Guid.CreateVersion7();
        await app.Ai.Chat(Ask("یک دو سه چهار"), new AiCaller(user, "assistant"));
        var quota = app.Services.GetRequiredService<AiQuota>();
        // the answer reaches the caller only once its tokens are charged: the very next call is refused
        Assert.True(await quota.Used(user) >= 15);
        var e = await Assert.ThrowsAsync<AiBusyException>(() => app.Ai.Chat(Ask("باز هم"), new AiCaller(user, "assistant")));
        Assert.True(e.RetryAfterSeconds >= 60);
        Assert.Contains("quota", System.Text.Json.JsonSerializer.Serialize(e.Extra));
        // system work is never limited by a person's quota
        await app.Ai.Chat(Ask("کار سامانه"), new AiCaller(null, "docs.summary", AiPriority.Background));
    }

    [DbFact]
    public async Task ASummaryAPersonAsksForIsChargedToTheirQuota()
    {
        await Reset();
        var (_, server) = await app.Provider("llm-sumquota");
        await app.Settings(s => s.DailyTokenQuota = 15);
        var name = "sq_" + Guid.NewGuid().ToString("N")[..6];
        var person = await app.CreateUser(name, admin: true);
        var c = await app.Login(name);
        var ws = await Raval.Tests.Documents.DocsApi.Workspace(c, "sq" + Guid.NewGuid().ToString("N")[..6]);
        var lib = await Raval.Tests.Documents.DocsApi.Library(c, ws, "l" + Guid.NewGuid().ToString("N")[..6], new { aiEnabled = true });
        var doc = await Raval.Tests.Documents.DocsApi.UploadId(c, lib, "متن.txt", "مادهٔ ۱ - سقف وام مسکن کارکنان دو میلیارد ریال است و بازپرداخت آن شصت ماه است.");
        // the documents jobs that may run now have run (one waiting for later does not count)
        async Task Settled()
        {
            for (var i = 0; i < 300; i++)
            {
                if (await app.Database.Db.Scalar<long>("select count(*) from core.jobs where kind like 'docs.%' and (status = 'running' or status = 'queued' and run_at <= now())") == 0) return;
                await Task.Delay(100);
            }
            throw new TimeoutException("documents jobs");
        }
        await Settled();
        var quota = app.Services.GetRequiredService<AiQuota>();
        // «خلاصه بساز» is the person's own call: the model makes the summary and it is charged to them
        var before = server.ChatCount;
        (await c.PostAsync($"/api/documents/{doc}/summarize", JsonContent(new { }))).EnsureSuccessStatusCode();
        await Settled();
        Assert.Equal(before + 1, server.ChatCount);
        await Wait.Until(() => quota.Used(person).Result > 0, what: "the summary is charged");
        // their quota used up (by the summary itself or a question), asking for summaries again does not reach the model
        // (the summary waits for the next day)
        try { await app.Ai.Chat(Ask("یک دو سه چهار پنج شش هفت"), new AiCaller(person, "assistant")); }
        catch (AiBusyException) { }
        await Wait.Until(() => quota.Used(person).Result >= 15, what: "the quota is used up");
        var asked = server.ChatCount;
        for (var i = 0; i < 3; i++)
        {
            (await c.PostAsync($"/api/documents/{doc}/summarize", JsonContent(new { }))).EnsureSuccessStatusCode();
            await Settled();
        }
        Assert.Equal(asked, server.ChatCount);
    }

    private static StringContent JsonContent(object body) =>
        new(System.Text.Json.JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    [DbFact]
    public async Task AProvidersConcurrentRequestsCoverAllItsModels()
    {
        await Reset();
        // one OpenAI-compatible server (Ollama, vLLM, a gateway) hosts the chat and the embedding model: "2 concurrent requests"
        var (_, server) = await app.Provider("llm-shared", embed: "embed-model", maxConcurrency: 2);
        await app.Settings(s => { s.EmbedBatchSize = 1; s.PerUserConcurrency = 10; });
        // the router may ask a new embedding model once for its vector size (outside the queue): let that pass first
        for (var quiet = 0; quiet < 3;)
        {
            await Task.Delay(100);
            quiet = Volatile.Read(ref server.InFlight) == 0 ? quiet + 1 : 0;
        }
        Volatile.Write(ref server.MaxInFlight, 0);
        server.ChatGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.EmbedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var calls = new List<Task>();
            for (var i = 0; i < 4; i++)
            {
                calls.Add(app.Ai.Chat(Ask("پرسش " + i), new AiCaller(Guid.CreateVersion7(), "assistant")));
                calls.Add(app.Ai.Embed(["متن " + i], new AiCaller(Guid.CreateVersion7(), "docs.search")));
            }
            await Wait.Until(() => Volatile.Read(ref server.InFlight) >= 2, what: "two requests at the server");
            await Task.Delay(300);
            Assert.Equal(2, Volatile.Read(ref server.MaxInFlight));
            server.ChatGate.TrySetResult();
            server.EmbedGate.TrySetResult();
            await Task.WhenAll(calls);
            Assert.Equal(2, server.MaxInFlight);
        }
        finally
        {
            server.ChatGate.TrySetResult();
            server.EmbedGate.TrySetResult();
            server.ChatGate = null;
            server.EmbedGate = null;
        }
    }

    [DbFact]
    public async Task BackgroundWorkUnderAPersonsNameIsNotChargedToTheirQuota()
    {
        await Reset();
        await app.Provider("llm-sysquota", embed: "embed-model");
        await app.Settings(s => s.DailyTokenQuota = 15);
        var user = Guid.CreateVersion7();
        var quota = app.Services.GetRequiredService<AiQuota>();
        // what runs for their uploads and the cases they started: summaries, embeddings, process AI tasks
        async Task SystemWork(string text)
        {
            await app.Ai.Chat(Ask("خلاصهٔ " + text), new AiCaller(user, "docs.summary", AiPriority.Background));
            await app.Ai.Embed(["متن " + text], new AiCaller(user, "docs.embed", AiPriority.Background));
            await app.Ai.Embed(["بخش " + text], new AiCaller(user, "docs.embed", AiPriority.Bulk));
            await app.Ai.Chat(Ask("بررسی " + text), new AiCaller(user, "process.ai_task", AiPriority.Background));
        }
        await SystemWork("سند نخست");
        Assert.Equal(0, await quota.Used(user));
        // their own question is theirs
        await app.Ai.Chat(Ask("یک دو سه چهار"), new AiCaller(user, "assistant"));
        await Wait.Until(() => quota.Used(user).Result >= 15, what: "tokens counted");
        var mine = await quota.Used(user);
        await Assert.ThrowsAsync<AiBusyException>(() => app.Ai.Chat(Ask("باز هم"), new AiCaller(user, "assistant")));
        // with their quota used up their documents are still indexed and summarised, their cases still get AI tasks done
        await SystemWork("سند دوم");
        Assert.Equal(mine, await quota.Used(user));
        // a restarted server reads the day's total from ai.usage: the rows of system work (kept under their name for
        // reports) do not count either
        await app.FlushUsage();
        quota.Reset();
        Assert.Equal(mine, await quota.Used(user));
        Assert.True(await app.Database.Db.Scalar<long>("select count(*) from ai.usage where user_id = @user and priority in ('background', 'bulk') and status = 'ok'", new { user }) >= 8);
    }

    [DbFact]
    public async Task RerankScoresDocuments()
    {
        await Reset();
        Assert.False(app.Ai.IsAvailable(AiCapability.Rerank));
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Rerank("q", ["a"], new AiCaller(Person, "docs.ask")));
        await app.Provider("llm-rerank", chat: null, rerank: "rerank-model");
        var scores = await app.Ai.Rerank("وام مسکن", ["ساعت کاری شعبه", "شرایط وام مسکن"], new AiCaller(Person, "docs.ask"));
        Assert.Equal(2, scores.Length);
        Assert.True(scores[1] > scores[0]);
    }

    [DbFact]
    public async Task ExternalProvidersNeedPermissionAndGetMaskedText()
    {
        await Reset();
        var (_, cloud) = await app.Provider("api.cloud-llm.example", external: true);
        Assert.False(app.Ai.IsAvailable(AiCapability.Chat));
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "assistant")));
        await app.Settings(s => s.AllowExternalProviders = true);
        await app.Services.GetRequiredService<ProviderRouter>().Reload();
        await app.Ai.Chat(Ask("کد ملی 0012345679 و کارت 6037-9912-3456-7893 و شبا IR160120020000009520866001 و ایمیل a.b@bank.ir، مبلغ 1500000 ریال"),
            new AiCaller(Person, "assistant"));
        var content = cloud.ChatRequests.Last()["messages"]!.AsArray().Last()!["content"]!.GetValue<string>();
        Assert.DoesNotContain("0012345679", content);
        Assert.DoesNotContain("6037-9912-3456-7893", content);
        Assert.DoesNotContain("IR160120020000009520866001", content);
        Assert.DoesNotContain("a.b@bank.ir", content);
        Assert.Contains("1500000", content); // ordinary numbers stay
        Assert.Equal(4, content.Split(Redactor.Mask).Length - 1);
    }

    [DbFact]
    public async Task CriticalPressureBrownsOutToTheSmallerModel()
    {
        await Reset();
        var (_, server) = await app.Provider("llm-brown", chat: "small-model", chatLarge: "large-model");
        await app.Ai.Chat(Ask("عادی", AiCapability.ChatLarge, 2000), new AiCaller(Person, "assistant"));
        Assert.Equal("large-model", server.ChatRequests.Last()["model"]!.GetValue<string>());
        app.Resources.Pressure = Pressure.Critical;
        await app.Ai.Chat(Ask("بحرانی", AiCapability.ChatLarge, 2000), new AiCaller(Person, "assistant"));
        var sent = server.ChatRequests.Last();
        Assert.Equal("small-model", sent["model"]!.GetValue<string>());
        Assert.Equal(512, sent["max_tokens"]!.GetValue<int>());
        // background work waits under critical pressure
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => app.Ai.Chat(Ask("پس‌زمینه"), new AiCaller(null, "docs.summary", AiPriority.Background), cts.Token));
        app.Resources.Pressure = Pressure.Normal;
    }

    [DbFact]
    public async Task FullQueueRefusesWithRetryAfter()
    {
        await Reset();
        var (_, server) = await app.Provider("llm-busy", maxConcurrency: 1);
        await app.Settings(s => { s.MaxQueue = 1; s.MaxInteractiveWaitSeconds = 0; s.ReservedInteractiveSlots = 0; });
        server.ChatGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var one = app.Ai.Chat(Ask("۱"), new AiCaller(Guid.CreateVersion7(), "assistant"));
        await Wait.Until(() => server.ChatCount == 1, what: "first call running");
        var two = app.Ai.Chat(Ask("۲"), new AiCaller(Guid.CreateVersion7(), "assistant"));
        await Wait.Until(() => app.Services.GetRequiredService<Raval.Modules.Ai.Scheduling.AiScheduler>().Waiting == 1, what: "second waiting");
        var e = await Assert.ThrowsAsync<AiBusyException>(() => app.Ai.Chat(Ask("۳"), new AiCaller(Guid.CreateVersion7(), "assistant")));
        Assert.InRange(e.RetryAfterSeconds, 3, 600);
        server.ChatGate.SetResult();
        Assert.Equal("پاسخ llm-busy: ۱", (await one).Content);
        Assert.Equal("پاسخ llm-busy: ۲", (await two).Content);
    }

    [DbFact]
    public async Task DisabledFeatureAndStatus()
    {
        await Reset();
        await app.Provider("llm-status", embed: "embed-model");
        var caps = app.Ai.Status().Capabilities.ToDictionary(c => c.Capability);
        Assert.True(caps[AiCapability.Chat].Available);
        Assert.Equal("ready", caps[AiCapability.Chat].State);
        Assert.True(caps[AiCapability.ChatLarge].Available); // answered by the normal chat model
        Assert.True(caps[AiCapability.Embed].Available);
        Assert.False(caps[AiCapability.Rerank].Available);
        await app.Settings(s => s.Features["forms"] = false);
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "forms.generate")));
        await app.Ai.Chat(Ask("x"), new AiCaller(Person, "assistant"));
        await app.Settings(s => s.Enabled = false);
        Assert.False(app.Ai.IsAvailable(AiCapability.Chat));
        Assert.False(app.Ai.Status().Enabled);
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "assistant")));
    }

    [DbFact]
    public async Task FeatureSwitchesStopTheCallsTheyName()
    {
        await Reset();
        await app.Provider("llm-switch");
        // what an administrator saves from the settings page
        await app.Settings(s =>
        {
            foreach (var (key, _) in AiSettings.KnownFeatures) s.Features[key] = !key.StartsWith("process.", StringComparison.Ordinal);
        });
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "process.ai_task", AiPriority.Background)));
        await Assert.ThrowsAsync<AiUnavailableException>(() => app.Ai.Chat(Ask("x"), new AiCaller(Person, "process.case_summary")));
        await app.Ai.Chat(Ask("x"), new AiCaller(Person, "assistant"));
    }

    [DbFact]
    public async Task UsageRowsAreWritten()
    {
        await Reset();
        await app.Provider("llm-usage", embed: "embed-model");
        var user = Guid.CreateVersion7();
        await app.Ai.Chat(Ask("حساب"), new AiCaller(user, "assistant"));
        await app.Ai.Embed(["متن"], new AiCaller(user, "docs.embed", AiPriority.Background));
        // a call is counted before its answer reaches the caller, and a flush writes every row recorded before it
        await app.FlushUsage();
        var rows = (await app.Database.Db.Query<(string Feature, string Status, string Capability, string Priority, string Provider, int? TokensIn, int? TokensOut, int? QueueMs, int? DurationMs)>(
            "select feature, status, capability, priority, provider, tokens_in, tokens_out, queue_ms, duration_ms from ai.usage where user_id = @user order by id", new { user })).ToList();
        var chat = rows.Single(r => r.Capability == "chat");
        Assert.Equal(("assistant", "ok", "interactive", "llm-usage", 12), (chat.Feature, chat.Status, chat.Priority, chat.Provider, chat.TokensIn ?? 0));
        Assert.True(chat.DurationMs >= 0 && chat.QueueMs >= 0);
        var embed = rows.Single(r => r.Capability == "embed");
        Assert.Equal(("docs.embed", "ok", "background"), (embed.Feature, embed.Status, embed.Priority));
    }

    [DbFact]
    public async Task AFlushWaitsForTheRowsTheBackgroundWriterIsWriting()
    {
        await app.FlushUsage(); // nothing of earlier calls on its way
        var user = Guid.CreateVersion7();
        var recorder = app.Services.GetRequiredService<AiUsageRecorder>();
        await using var c = await app.Database.Db.OpenAsync();
        await using var hold = await c.BeginTransactionAsync();
        await c.ExecuteAsync("lock table ai.usage in share mode", transaction: hold); // inserts into ai.usage wait
        recorder.Record(new UsageRow(DateTime.UtcNow, user, "assistant", "llm-flush", "chat-model", "interactive", "chat", 0, 5, 12, 4, 5, "ok", null));
        // the background writer took the row from the queue and waits to insert it
        await Wait.Until(() => app.Database.Db.Scalar<bool>("""
            select exists (select 1 from pg_locks where database = (select oid from pg_database where datname = current_database())
                                                    and relation = 'ai.usage'::regclass and not granted)
            """).Result, what: "the background insert waits");
        // the queue is empty, but the row is not written yet: a flush asked now returns only once it is
        var flush = app.FlushUsage();
        Assert.False(flush.IsCompleted);
        await hold.RollbackAsync();
        await flush;
        Assert.Equal(1, await app.Database.Db.Scalar<long>("select count(*) from ai.usage where user_id = @user", new { user }));
    }

    /// <summary>A provider deleted while it answers: its call runs on and counts as running until it ends (the scheduler's
    /// totals still hold it), so whoever waits for nothing to be running finds the call's ai.usage row.</summary>
    [DbFact]
    public async Task ACallWhoseProviderIsDeletedCountsAsRunningUntilItEnds()
    {
        await Reset();
        var (id, slow) = await app.Provider("llm-deleted");
        slow.ChunkDelay = TimeSpan.FromMilliseconds(100);
        slow.Reply = _ => string.Join(' ', Enumerable.Range(1, 200).Select(i => "واژه" + i));
        var router = app.Services.GetRequiredService<ProviderRouter>();
        var scheduler = app.Services.GetRequiredService<AiScheduler>();
        var user = Guid.CreateVersion7();
        using var cts = new CancellationTokenSource();
        var stream = app.Ai.ChatStream(Ask("طولانی"), new AiCaller(user, "assistant"), cts.Token).GetAsyncEnumerator();
        try
        {
            var texts = 0;
            while (texts < 2)
            {
                Assert.True(await stream.MoveNextAsync(), "the answer ended early");
                if (stream.Current.Text is not null) texts++;
            }

            // the administrator deletes the provider while its answer streams
            await app.Services.GetRequiredService<ProviderStore>().Delete(id);
            await router.Reload();
            Assert.DoesNotContain(scheduler.Targets(), t => t.Spec.ProviderName == "llm-deleted");
            Assert.Equal(0, Volatile.Read(ref slow.Aborted)); // the model still answers
            var snapshot = scheduler.Snapshot();
            Assert.Equal("running", Assert.Single(snapshot.Items, i => i.UserId == user).State);
            // every interactive call running is counted (a chat call is one request), this one too
            Assert.Equal(snapshot.Items.Count(i => i.State == "running" && i.Priority == AiPriority.Interactive),
                snapshot.RunningByClass[(int)AiPriority.Interactive]);
            Assert.True(scheduler.Running >= 1, $"running: {scheduler.Running}");

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { while (await stream.MoveNextAsync()) { } });
        }
        finally { await stream.DisposeAsync(); }
        await Wait.Until(() => Volatile.Read(ref slow.Aborted) == 1, what: "model request aborted");
        await Wait.Until(() => scheduler.Running == 0, what: "slot released");
        await app.FlushUsage();
        Assert.Equal("cancelled", await app.Database.Db.Scalar<string>("select status from ai.usage where user_id = @user", new { user }));
    }

    /// <summary>Provider reloads run side by side (the periodic one every ten seconds, one after an administrator's change)
    /// and may end in any order: a list read before a change never replaces one read after it, in the router or in the
    /// scheduler's targets (a provider just disabled is not used again, one just added not hidden).</summary>
    [DbFact]
    public async Task AReloadThatReadBeforeAChangeDoesNotUndoIt()
    {
        var reads = new ConcurrentQueue<TaskCompletionSource<List<ProviderConfig>>>();
        Task<List<ProviderConfig>> Read(CancellationToken _)
        {
            var read = new TaskCompletionSource<List<ProviderConfig>>(TaskCreationOptions.RunContinuationsAsynchronously);
            reads.Enqueue(read);
            return read.Task;
        }
        TaskCompletionSource<List<ProviderConfig>> NextRead()
        {
            Assert.True(reads.TryDequeue(out var read));
            return read;
        }
        static ProviderConfig Server(Guid id, string name, bool enabled, DateTime updated) =>
            new(id, name, ProviderStore.OpenAi, $"http://{name}/v1", null, new ProviderModels(Chat: "chat-model"), enabled, 10, 2, new ProviderOptions(), updated, updated);

        // a router of its own whose reads the test ends (the bundled runtime is off here; this one is never started)
        var settings = new AiSettingsCache(_ => Task.FromResult(new AiSettings()));
        var http = app.Services.GetRequiredService<IHttpClientFactory>();
        var runtime = new LlamaRuntime(app.Options, app.Services.GetRequiredService<HardwareProfile>(), app.Services.GetRequiredService<ModelRegistry>(),
            settings, app.Resources, app.Processes, http, TimeProvider.System, NullLogger<LlamaRuntime>.Instance);
        var router = new ProviderRouter(Read, runtime, settings, http, app.Database.Db, TimeProvider.System, NullLogger<ProviderRouter>.Instance);
        using var scheduler = new AiScheduler(new GateExecutor(), new FakeResources(), new AiMetrics(TimeProvider.System), TimeProvider.System,
            NullLogger<AiScheduler>.Instance);
        AiModule.Wire(scheduler, router, settings);
        string[] Used() => [.. router.Specs.Select(t => t.ProviderName)];
        string[] Scheduled() => [.. scheduler.Targets().Select(t => t.Spec.ProviderName)];

        var (oldId, newId, at) = (Guid.CreateVersion7(), Guid.CreateVersion7(), DateTime.UtcNow);
        List<ProviderConfig> beforeChange = [Server(oldId, "llm-old", enabled: true, at)];
        List<ProviderConfig> afterChange = [Server(oldId, "llm-old", enabled: false, at.AddSeconds(1)), Server(newId, "llm-new", enabled: true, at.AddSeconds(1))];
        // later still: the first one enabled again, the second deleted
        List<ProviderConfig> laterChange = [Server(oldId, "llm-old", enabled: true, at.AddSeconds(2))];

        // the periodic reload reads the providers; then an administrator disables one, adds another and reloads
        var periodic = router.Reload();
        var periodicRead = NextRead();
        var change = router.Reload();
        NextRead().SetResult(afterChange);
        await change;
        Assert.Equal(["llm-new"], Used());
        Assert.Equal(["llm-new"], Scheduled());

        // the periodic reload ends last, with what it read before the change: not used, here or in the scheduler
        periodicRead.SetResult(beforeChange);
        await periodic;
        Assert.Equal(["llm-new"], Used());
        Assert.Equal(["llm-new"], Scheduled());
        Assert.Same(afterChange, router.Providers);

        // reloads that end in the order they were asked for: each is used, the later one last
        var first = router.Reload();
        var firstRead = NextRead();
        var second = router.Reload();
        var secondRead = NextRead();
        firstRead.SetResult(afterChange);
        await first;
        Assert.Equal(["llm-new"], Scheduled());
        secondRead.SetResult(laterChange);
        await second;
        Assert.Same(laterChange, router.Providers);
        Assert.Equal(["llm-old"], Used());
        Assert.Equal(["llm-old"], Scheduled());
    }

    /// <summary>Embedding calls merged into one provider request each end answered: every one is recorded 'ok' in ai.usage,
    /// none as abandoned (a caller gets its vectors only once the scheduler ended and counted its call).</summary>
    [DbFact]
    public async Task EmbeddingCallsMergedIntoOneRequestAreEachRecordedAsAnswered()
    {
        await Reset();
        var (_, server) = await app.Provider("llm-merged", chat: null, embed: "merged-model", maxConcurrency: 1);
        // the router asks a new embedding model for its vector size first (one request, outside the queue)
        await Wait.Until(() => app.Ai.EmbeddingDimensions == 8, what: "embedding size known");
        var scheduler = app.Services.GetRequiredService<AiScheduler>();
        var users = Enumerable.Range(0, 4).Select(_ => Guid.CreateVersion7()).ToArray();
        var before = server.EmbedRequests.Count;
        server.EmbedGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var first = app.Ai.Embed(["الف"], new AiCaller(users[0], "docs.embed", AiPriority.Background));
            await Wait.Until(() => server.EmbedRequests.Count == before + 1, what: "first request sent");
            var merged = users[1..].Select((u, i) => app.Ai.Embed(["متن " + i], new AiCaller(u, "docs.embed", AiPriority.Background))).ToArray();
            await Wait.Until(() => scheduler.Snapshot().Items.Count(i => i.State == "waiting" && i.UserId is { } u && users.Contains(u)) == 3,
                what: "three calls waiting for the slot");
            server.EmbedGate.SetResult();
            Assert.Equal(8, Assert.Single(await first).Length);
            Assert.All(await Task.WhenAll(merged), r => Assert.Equal(8, Assert.Single(r).Length));
            Assert.Single(server.EmbedRequests.Skip(before + 1)); // the three went in one request
        }
        finally
        {
            server.EmbedGate.TrySetResult();
            server.EmbedGate = null;
        }
        await app.FlushUsage();
        var statuses = await app.Database.Db.Query<string>("select status from ai.usage where user_id = any(@users)", new { users });
        Assert.Equal(["ok", "ok", "ok", "ok"], statuses);
    }

    /// <summary>The executor runs a call and stores its result; only the scheduler hands the result to the caller, when it
    /// ends and counts the call. Once the executor is done, the caller of a chat, of each call of a merged embedding batch
    /// and of a rerank still waits (a chat's text streams as it comes).</summary>
    [DbFact]
    public async Task TheExecutorStoresResultsOnlyTheSchedulerHandsThemOver()
    {
        await Reset();
        var (id, _) = await app.Provider("llm-contract", embed: "contract-embed", rerank: "contract-rerank");
        var router = app.Services.GetRequiredService<ProviderRouter>();
        var executor = app.Services.GetRequiredService<AiExecutor>();
        SchedTarget Target(string role) => new(router.Spec($"{id:N}:{role}") ?? throw new InvalidOperationException("no target " + role));
        var timeout = TimeSpan.FromMinutes(1);

        var chat = new ChatWork(Ask("سلام"), AiCapability.Chat, new AiCaller(Guid.CreateVersion7(), "assistant"), 100, timeout, visible: true, default);
        Assert.Equal(ExecStatus.Ok, (await executor.Execute(Target("chat"), [chat], default)).Status);
        Assert.True(chat.HasResult);
        var streamed = new List<AiDelta>();
        while (chat.Reader.TryRead(out var d)) streamed.Add(d);
        Assert.Contains(streamed, d => d.Text is not null);
        Assert.DoesNotContain(streamed, d => d.Final is not null);
        Assert.False(chat.Reader.Completion.IsCompleted);
        chat.Deliver();
        Assert.True(chat.Reader.TryRead(out var final));
        Assert.Equal("پاسخ llm-contract: سلام", final.Final?.Content);
        await chat.Reader.Completion;

        var indexing = new AiCaller(null, "docs.embed", AiPriority.Background);
        EmbedWork[] batch = [new(["الف"], indexing, 10, timeout, default), new(["ب", "پ"], indexing, 20, timeout, default)];
        Assert.Equal(ExecStatus.Ok, (await executor.Execute(Target("embed"), batch, default)).Status);
        Assert.All(batch, w => Assert.True(w.HasResult && !w.Result.IsCompleted));
        foreach (var w in batch) w.Deliver();
        Assert.Equal([1, 2], (await Task.WhenAll(batch.Select(w => w.Result))).Select(r => r.Length));

        var rerank = new RerankWork("وام مسکن", ["ساعت کاری شعبه", "شرایط وام مسکن"], new AiCaller(Person, "docs.ask"), 10, timeout, default);
        Assert.Equal(ExecStatus.Ok, (await executor.Execute(Target("rerank"), [rerank], default)).Status);
        Assert.True(rerank.HasResult && !rerank.Result.IsCompleted);
        rerank.Deliver();
        Assert.Equal(2, (await rerank.Result).Length);
    }
}
