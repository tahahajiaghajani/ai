using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Ai;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Runtime;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Ai;

/// <summary>/api/ai through HTTP: status, SSE chat, refusals as 429, permissions, providers, models, queue, usage, prompts.</summary>
public class AiApiTests(AiTestApp app) : IClassFixture<AiTestApp>
{
    private async Task<(HttpClient User, HttpClient Admin)> People()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        await app.CreateUser("u_" + suffix);
        await app.CreateUser("a_" + suffix, admin: true);
        return (await app.Login("u_" + suffix), await app.Login("a_" + suffix));
    }

    private static List<JsonNode> Events(string body) =>
        body.Split("\n\n").Select(b => b.Trim()).Where(b => b.StartsWith("data:")).Select(b => JsonNode.Parse(b[5..])!).ToList();

    private static object Messages(string text) => new { messages = new[] { new { role = "user", content = text } } };

    [DbFact]
    public async Task StatusForEveryoneAdministrationOnlyWithManageAi()
    {
        var (user, admin) = await People();
        var status = await user.GetJson("/api/ai/status");
        Assert.True(status["enabled"]!.GetValue<bool>());
        Assert.Equal(4, status["capabilities"]!.AsArray().Count);
        Assert.True(status["features"]!["assistant"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/ai/admin/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/ai/admin/queue")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync("/api/ai/admin/providers", new { name = "x" })).StatusCode);
        var overview = await admin.GetJson("/api/ai/admin/overview");
        Assert.NotNull(overview["runtime"]);
        Assert.NotNull(overview["hardware"]);
        Assert.False(overview["runtime"]!["enabled"]!.GetValue<bool>());
        // the settings section is served by the core settings API (ManageAi)
        var settings = await admin.GetJson("/api/admin/settings/ai");
        Assert.True(settings["enabled"]!.GetValue<bool>());
        Assert.Equal(2, settings["perUserConcurrency"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/settings/ai")).StatusCode);
        // the bundled runtime is off in raval.json: starting it is refused
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/ai/admin/runtime/start", null)).StatusCode);
    }

    [DbFact]
    public async Task ProvidersCrudTestAndEncryptedKey()
    {
        var (_, admin) = await People();
        var server = app.Network.Add("api-llm");
        var body = new
        {
            name = "سرور vLLM", baseUrl = "http://api-llm/v1", apiKey = "sk-very-secret", models = new { chat = "chat-model", embed = "embed-model" },
            enabled = true, priority = 5, maxConcurrency = 2, options = new { external = false, useProxy = false, contextTokens = 8192, jsonSchema = "auto" },
        };
        var id = (await admin.PostJson("/api/ai/admin/providers", body))["id"]!.GetValue<Guid>();
        var stored = await app.Database.Db.Scalar<string>("select api_key from ai.providers where id = @id", new { id });
        Assert.StartsWith("v1:", stored);
        Assert.DoesNotContain("sk-very-secret", stored);
        var list = (await admin.GetJson("/api/ai/admin/providers")).AsArray();
        var item = list.Single(x => x!["provider"]!["id"]!.GetValue<Guid>() == id)!;
        Assert.Equal("••••••••", item["provider"]!["apiKey"]!.GetValue<string>());
        Assert.Equal(2, item["targets"]!.AsArray().Count);
        Assert.Contains(list, x => x!["provider"]!["managed"]!.GetValue<bool>()); // the bundled runtime's row

        var test = await admin.PostJson($"/api/ai/admin/providers/{id}/test", new { });
        Assert.True(test["ok"]!.GetValue<bool>(), test.ToJsonString());
        Assert.Equal(["models", "chat", "embed"], test["checks"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()));
        Assert.Contains("Bearer sk-very-secret", server.Authorization);

        // the masked key keeps the stored one
        await admin.PutJson($"/api/ai/admin/providers/{id}", body with { apiKey = "••••••••", priority = 7 });
        Assert.Equal(stored, await app.Database.Db.Scalar<string>("select api_key from ai.providers where id = @id", new { id }));
        // unsaved settings can be tested too
        var unsaved = await admin.PostJson($"/api/ai/admin/providers/test?id={id}", body with { apiKey = "••••••••" });
        Assert.True(unsaved["ok"]!.GetValue<bool>());

        var bad = await admin.PostAsJsonAsync("/api/ai/admin/providers", new { name = "bad", baseUrl = "ftp://x", models = new { chat = "m" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.DeleteAsync($"/api/ai/admin/providers/{ProviderStore.ManagedId}")).StatusCode);
        (await admin.DeleteAsync($"/api/ai/admin/providers/{id}")).EnsureSuccessStatusCode();
        Assert.True(await app.Database.Db.Scalar<long>("select count(*) from core.audit_log where action in ('ai.provider_created','ai.provider_changed','ai.provider_deleted') and object_id = @id",
            new { id = id.ToString() }) >= 3);
    }

    [DbFact]
    public async Task PublicAddressesAreNotSavedAsInternalWithoutConfirmation()
    {
        var (_, admin) = await People();
        var body = new
        {
            name = "ابری", baseUrl = "https://api.cloud-llm.example/v1", apiKey = "sk-cloud", models = new { chat = "gpt" },
            enabled = true, priority = 50, maxConcurrency = 2, options = new { external = false, useProxy = true, contextTokens = 0, jsonSchema = "auto" },
        };
        // the form's switch left as it was: refused, with the reason on the switch
        var refused = await admin.PostAsJsonAsync("/api/ai/admin/providers", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.NotNull(JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["errors"]!["options.external"]);
        // marked external: saved
        var id = (await admin.PostJson("/api/ai/admin/providers", body with { options = body.options with { external = true } }))["id"]!.GetValue<Guid>();
        Assert.True((await app.Services.GetRequiredService<ProviderStore>().Get(id))!.Options.External);
        // switched to internal on an edit: refused unless the administrator confirms it
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"/api/ai/admin/providers/{id}", body)).StatusCode);
        await admin.PutJson($"/api/ai/admin/providers/{id}", new { body.name, body.baseUrl, body.models, body.enabled, body.priority, body.maxConcurrency, body.options, confirmInternal = true });
        Assert.False((await app.Services.GetRequiredService<ProviderStore>().Get(id))!.Options.External);
        // the administrator's confirmation is in the audit trail
        Assert.True(await app.Database.Db.Scalar<bool>("""
            select exists(select 1 from core.audit_log where action = 'ai.provider_changed' and object_id = @id and (details->>'confirmInternal')::boolean)
            """, new { id = id.ToString() }));
        // without options the address decides
        var plain = (await admin.PostJson("/api/ai/admin/providers", new { name = "بی‌گزینه", baseUrl = "https://api.cloud-llm.example/v1", models = new { chat = "gpt" } }))["id"]!.GetValue<Guid>();
        Assert.True((await app.Services.GetRequiredService<ProviderStore>().Get(plain))!.Options.External);
        await app.Database.Db.Exec("delete from ai.providers where id = any(@ids)", new { ids = new[] { id, plain } });
        await app.Services.GetRequiredService<ProviderRouter>().Reload();
    }

    [DbFact]
    public async Task AStoredKeyOnlyGoesToItsOwnServer()
    {
        var (_, admin) = await People();
        app.Network.Add("key-llm");
        var collector = app.Network.Add("key-collector");
        var body = new
        {
            name = "کلیددار", baseUrl = "http://key-llm/v1", apiKey = "sk-stored-secret", models = new { chat = "chat-model" },
            enabled = true, priority = 60, maxConcurrency = 1, options = new { external = false, useProxy = false, contextTokens = 0, jsonSchema = "auto" },
        };
        var id = (await admin.PostJson("/api/ai/admin/providers", body))["id"]!.GetValue<Guid>();
        try
        {
            // testing unsaved settings against another address with the key left masked: refused, nothing sent there
            var moved = body with { baseUrl = "http://key-collector/v1", apiKey = "••••••••" };
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsJsonAsync($"/api/ai/admin/providers/test?id={id}", moved)).StatusCode);
            Assert.DoesNotContain(collector.Authorization, a => a.Contains("sk-stored-secret"));
            // saving it is refused too: the key must be typed again for a new server
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"/api/ai/admin/providers/{id}", moved)).StatusCode);
            await admin.PutJson($"/api/ai/admin/providers/{id}", moved with { apiKey = "sk-new" });
            // the same server keeps the stored key
            Assert.True((await admin.PostJson($"/api/ai/admin/providers/test?id={id}", moved))["ok"]!.GetValue<bool>());
            Assert.Contains("Bearer sk-new", collector.Authorization);
            (await admin.PostAsync($"/api/ai/admin/providers/{id}/test", null)).EnsureSuccessStatusCode();
            // every connection test is audited
            Assert.True(await app.Database.Db.Scalar<long>("select count(*) from core.audit_log where action = 'ai.provider_tested' and object_id = @id",
                new { id = id.ToString() }) >= 2);
        }
        finally
        {
            await app.Database.Db.Exec("delete from ai.providers where id = @id", new { id });
            await app.Services.GetRequiredService<ProviderRouter>().Reload();
        }
    }

    [Theory]
    [InlineData("https://api.openai.com/v1", true)]
    [InlineData("https://ai.example.bank/v1", true)]
    [InlineData("http://[2001:4860:4860::8888]:8000/v1", true)]
    [InlineData("http://8.8.8.8/v1", true)]
    [InlineData("http://10.0.0.5:8000/v1", false)]
    [InlineData("http://172.20.1.1/v1", false)]
    [InlineData("http://192.168.1.10:11434/v1", false)]
    [InlineData("http://100.64.3.4/v1", false)]
    [InlineData("http://127.0.0.1:8080", false)]
    [InlineData("http://localhost:1234/v1", false)]
    [InlineData("http://[::1]:8080/v1", false)]
    [InlineData("http://[fd00::5]:8000/v1", false)]
    [InlineData("http://[fe80::1]/v1", false)]
    [InlineData("http://[::ffff:10.1.2.3]/v1", false)]
    [InlineData("http://llm-server:8000/v1", false)]
    [InlineData("http://llm.bank.local/v1", false)]
    [InlineData("http://ai.corp/v1", false)]
    [InlineData("http://ai.internal/v1", false)]
    public void AddressesOutsideTheBankAreRecognised(string url, bool external) => Assert.Equal(external, ProviderStore.LooksExternal(url));

    [DbFact]
    public async Task AssistantChatStreamsServerSentEvents()
    {
        var (user, admin) = await People();
        await app.Database.Db.Exec("delete from ai.providers where kind <> 'managed'");
        var (_, server) = await app.Provider("sse-llm");
        var resp = await user.PostAsJsonAsync("/api/ai/chat", Messages("سلام"));
        resp.EnsureSuccessStatusCode();
        Assert.Equal("text/event-stream", resp.Content.Headers.ContentType!.MediaType);
        var events = Events(await resp.Content.ReadAsStringAsync());
        Assert.Contains(events, e => e["type"]!.GetValue<string>() == "queue");
        var text = string.Concat(events.Where(e => e["type"]!.GetValue<string>() == "delta").Select(e => e["text"]!.GetValue<string>()));
        Assert.Equal("پاسخ sse-llm: سلام", text);
        var final = events.Last();
        Assert.Equal("final", final["type"]!.GetValue<string>());
        Assert.Equal("chat-model", final["model"]!.GetValue<string>());
        Assert.Equal(12, final["tokensIn"]!.GetValue<int>());
        var sent = server.ChatRequests.Last()["messages"]!.AsArray();
        Assert.Equal("system", sent[0]!["role"]!.GetValue<string>());
        Assert.Contains("روال", sent[0]!["content"]!.GetValue<string>());

        // an administrator's prompt override is used, and can be reset
        var prompts = (await admin.GetJson("/api/ai/admin/prompts")).AsArray();
        Assert.Contains(prompts, p => p!["key"]!.GetValue<string>() == "assistant.system");
        await admin.PutJson("/api/ai/admin/prompts/assistant.system", new { template = "دستور ویژهٔ {{org}}" });
        (await user.PostAsJsonAsync("/api/ai/chat", Messages("دوباره"))).EnsureSuccessStatusCode();
        Assert.Equal("دستور ویژهٔ سازمان", server.ChatRequests.Last()["messages"]![0]!["content"]!.GetValue<string>());
        (await admin.DeleteAsync("/api/ai/admin/prompts/assistant.system")).EnsureSuccessStatusCode();

        // validation
        Assert.Equal(HttpStatusCode.BadRequest, (await user.PostAsJsonAsync("/api/ai/chat", new { messages = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await user.PostAsJsonAsync("/api/ai/chat", new { messages = new[] { new { role = "system", content = "x" } } })).StatusCode);
    }

    [DbFact]
    public async Task RefusalsAreHttpErrorsWithRetryAfter()
    {
        var (user, _) = await People();
        await app.Database.Db.Exec("delete from ai.providers where kind <> 'managed'");
        await app.Provider("quota-llm");
        await app.Settings(s => s.DailyTokenQuota = 5);
        try
        {
            (await user.PostAsJsonAsync("/api/ai/chat", Messages("یک"))).EnsureSuccessStatusCode();
            var me = (await user.GetJson("/api/auth/me"))["user"]!["id"]!.GetValue<Guid>();
            var quota = app.Services.GetRequiredService<AiQuota>();
            await Wait.Until(() => quota.Used(me).Result >= 5, what: "usage counted");
            var refused = await user.PostAsJsonAsync("/api/ai/chat", Messages("دو"));
            Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
            Assert.True(refused.Headers.RetryAfter is not null);
            var problem = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!;
            Assert.Equal("ai_busy", problem["code"]!.GetValue<string>());
            Assert.Equal("quota", problem["extra"]!["reason"]!.GetValue<string>());
        }
        finally { await app.Settings(s => s.DailyTokenQuota = 300_000); }

        // AI switched off: 503 so the page offers the non-AI path
        await app.Settings(s => s.Enabled = false);
        try { Assert.Equal(HttpStatusCode.ServiceUnavailable, (await user.PostAsJsonAsync("/api/ai/chat", Messages("سه"))).StatusCode); }
        finally { await app.Settings(s => s.Enabled = true); }
    }

    [DbFact]
    public async Task ModelsImportUploadActivateRemove()
    {
        var (_, admin) = await People();
        var dir = app.Options.ModelsDir;
        GgufFiles.Write(Path.Combine(dir, "folder-model.gguf"), "qwen3", layers: 4, ctx: 4096, padding: 1024);
        var models = await admin.GetJson("/api/ai/admin/models");
        Assert.Contains(models["unlisted"]!.AsArray(), f => f!["file"]!.GetValue<string>() == "folder-model.gguf");
        var imported = await admin.PostJson("/api/ai/admin/models/import", new { file = "folder-model.gguf", role = "chat", title = "مدل پوشه" });
        Assert.Equal("folder-model", imported["name"]!.GetValue<string>());

        var tmp = Path.GetTempFileName();
        GgufFiles.Write(tmp, "qwen3", layers: 4, ctx: 4096, padding: 2048);
        var bytes = await File.ReadAllBytesAsync(tmp);
        File.Delete(tmp);
        var upload = await admin.PostAsync("/api/ai/admin/models/upload?fileName=uploaded-model.gguf&role=chat&activate=false", new ByteArrayContent(bytes));
        var uploaded = await upload.Json();
        Assert.Equal("uploaded-model", uploaded["name"]!.GetValue<string>());
        Assert.False(uploaded["active"]!.GetValue<bool>());
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant(), uploaded["sha256"]!.GetValue<string>());

        var activated = await admin.PostJson("/api/ai/admin/models/uploaded-model/activate", new { });
        Assert.True(activated["active"]!.GetValue<bool>());
        var list = (await admin.GetJson("/api/ai/admin/models"))["models"]!.AsArray();
        Assert.False(list.Single(m => m!["name"]!.GetValue<string>() == "folder-model")!["active"]!.GetValue<bool>());

        var changed = await admin.PutJson("/api/ai/admin/models/uploaded-model", new { title = "مدل بارگذاری‌شده", licence = "MIT", args = new[] { "--jinja" } });
        Assert.Equal("MIT", changed["licence"]!.GetValue<string>());

        (await admin.DeleteAsync("/api/ai/admin/models/uploaded-model?deleteFile=true")).EnsureSuccessStatusCode();
        Assert.False(File.Exists(Path.Combine(dir, "uploaded-model.gguf")));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/ai/admin/models/upload?fileName=bad.gguf", new ByteArrayContent("nope"u8.ToArray()))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/ai/admin/models/nothing/activate", null)).StatusCode);
    }

    [DbFact]
    public async Task LlamaServerArgumentsAreCheckedOnSave()
    {
        var (_, admin) = await People();
        var settings = (await admin.GetJson("/api/admin/settings/ai")).AsObject();
        settings["extraArgs"] = new JsonArray("--host", "0.0.0.0", "--api-key", "k", "--path", "C:\\");
        var refused = await admin.PutAsJsonAsync("/api/admin/settings/ai", settings);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        Assert.Contains("--host", JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["errors"]!["extraArgs"]![0]!.GetValue<string>());
        settings["extraArgs"] = new JsonArray("--jinja", "-fa", "on");
        await admin.PutJson("/api/admin/settings/ai", settings);
        Assert.Equal(["--jinja", "-fa", "on"], (await admin.GetJson("/api/admin/settings/ai"))["extraArgs"]!.AsArray().Select(a => a!.GetValue<string>()));
        settings["extraArgs"] = new JsonArray();
        await admin.PutJson("/api/admin/settings/ai", settings);

        GgufFiles.Write(Path.Combine(app.Options.ModelsDir, "args-model.gguf"), "qwen3", layers: 4, ctx: 4096, padding: 1024);
        var import = await admin.PostAsJsonAsync("/api/ai/admin/models/import", new { file = "args-model.gguf", role = "chat", args = new[] { "-mu", "http://lan-host/x" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, import.StatusCode);
        await admin.PostJson("/api/ai/admin/models/import", new { file = "args-model.gguf", role = "chat", args = new[] { "--jinja" } });
        var edit = await admin.PutAsJsonAsync("/api/ai/admin/models/args-model", new { args = new[] { "--log-file", "C:\\raval\\wwwroot\\x.js" } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, edit.StatusCode);
        (await admin.DeleteAsync("/api/ai/admin/models/args-model?deleteFile=true")).EnsureSuccessStatusCode();
    }

    [DbFact]
    public async Task QueueSnapshotAndUsageReport()
    {
        var (user, admin) = await People();
        await app.Database.Db.Exec("delete from ai.providers where kind <> 'managed'");
        var (_, server) = await app.Provider("report-llm", maxConcurrency: 1);
        server.ChatGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = user.PostAsJsonAsync("/api/ai/chat", Messages("در صف"));
        await Wait.Until(() => server.ChatCount >= 1, what: "call running");
        var queue = await admin.GetJson("/api/ai/admin/queue");
        Assert.Equal(1, queue["running"]!.GetValue<int>());
        var item = queue["items"]!.AsArray().Single()!;
        Assert.Equal("running", item["state"]!.GetValue<string>());
        Assert.Equal("assistant", item["feature"]!.GetValue<string>());
        Assert.StartsWith("u_", item["user"]!.GetValue<string>());
        Assert.Contains(queue["targets"]!.AsArray(), t => t!["provider"]!.GetValue<string>() == "report-llm");
        Assert.NotNull(queue["metrics"]!["waitP95Ms"]);
        server.ChatGate.SetResult();
        (await running).EnsureSuccessStatusCode();

        await app.FlushUsage();
        await Wait.Until(() => app.Database.Db.Scalar<long>("select count(*) from ai.usage where provider = 'report-llm'").Result >= 1, what: "usage row");
        var usage = await admin.GetJson("/api/ai/admin/usage?days=7");
        Assert.NotEmpty(usage["perDay"]!.AsArray());
        Assert.Contains(usage["byFeature"]!.AsArray(), f => f!["feature"]!.GetValue<string>() == "assistant");
        Assert.Contains(usage["byModel"]!.AsArray(), m => m!["provider"]!.GetValue<string>() == "report-llm");
        Assert.NotEmpty(usage["byUser"]!.AsArray());
    }
}

/// <summary>The bundled runtime end to end: a fake llama.cpp "cpu" build, a synthetic GGUF in the models folder,
/// fake processes answering on their ports.</summary>
public class ManagedRuntimeTests(ManagedAiTestApp app) : IClassFixture<ManagedAiTestApp>
{
    private LlamaRuntime Runtime => app.Services.GetRequiredService<LlamaRuntime>();

    private async Task Ready() =>
        await Wait.Until(() => Runtime.View(ModelRoles.Chat).State == RoleState.Ready, 20_000, "bundled chat model ready");

    [DbFact]
    public async Task ServesChatWithLlamaCppStructuredOutput()
    {
        await Ready();
        var plan = app.Processes.Started.Last(p => p.Role == ModelRoles.Chat);
        Assert.Equal("cpu", plan.Backend);
        Assert.Equal("qwen3-tiny-instruct-q4_k_m", plan.Args[plan.Args.ToList().IndexOf("--alias") + 1]);
        await Wait.Until(() => app.Ai.Status().Capabilities.Single(c => c.Capability == AiCapability.Chat).State == "ready", what: "status ready");
        var status = app.Ai.Status().Capabilities.Single(c => c.Capability == AiCapability.Chat);
        Assert.Equal("qwen3-tiny-instruct-q4_k_m", status.Model);

        var r = await app.Ai.Chat(new ChatRequest { Messages = [ChatMessage.User("سلام")] }, new AiCaller(null, "test", AiPriority.Interactive));
        Assert.Equal("پاسخ llama-chat: سلام", r.Content);
        var server = app.Processes.Current(ModelRoles.Chat)!.Server;
        Assert.Contains($"Bearer {Runtime.View(ModelRoles.Chat).ApiKey}", server.Authorization);

        server.Reply = _ => """{"ok":true}""";
        var schema = JsonNode.Parse("""{"type":"object","properties":{"ok":{"type":"boolean"}}}""")!;
        var json = await app.Ai.ChatJson([ChatMessage.User("json")], schema, new AiCaller(null, "test", AiPriority.Standard));
        Assert.True(json["ok"]!.GetValue<bool>());
        var sent = server.ChatRequests.Last();
        Assert.NotNull(sent["json_schema"]);
        Assert.Null(sent["response_format"]);
        // the context of the slot bounds the answer length
        Assert.True(sent["max_tokens"]!.GetValue<int>() <= 4096);
    }

    [DbFact]
    public async Task DeletingTheRunningModelHandsTheRoleToItsNextModel()
    {
        await Ready();
        var adminName = "rt_del_" + Guid.NewGuid().ToString("N")[..8];
        await app.CreateUser(adminName, admin: true);
        var admin = await app.Login(adminName);
        GgufFiles.Write(Path.Combine(app.Options.ModelsDir, "qwen3-second-q4_k_m.gguf"), "qwen3", layers: 4, ctx: 8192, padding: 4096);
        await admin.PostJson("/api/ai/admin/models/import", new { file = "qwen3-second-q4_k_m.gguf", role = "chat", activate = true });
        await Wait.Until(() => Runtime.View(ModelRoles.Chat) is { State: RoleState.Ready, Model.Name: "qwen3-second-q4_k_m" }, 20_000, "the second model serves");

        (await admin.DeleteAsync("/api/ai/admin/models/qwen3-second-q4_k_m?deleteFile=true")).EnsureSuccessStatusCode();
        Assert.False(File.Exists(Path.Combine(app.Options.ModelsDir, "qwen3-second-q4_k_m.gguf")));
        // the process was ended to free the file, but nobody stopped the role: the remaining model answers
        Assert.NotEqual(RoleState.Stopped, Runtime.View(ModelRoles.Chat).State);
        var r = await app.Ai.Chat(new ChatRequest { Messages = [ChatMessage.User("بعد")] }, new AiCaller(null, "test", AiPriority.Interactive));
        Assert.Equal("پاسخ llama-chat: بعد", r.Content);
        Assert.Equal("qwen3-tiny-instruct-q4_k_m", Runtime.View(ModelRoles.Chat).Model!.Name);
        await Ready();
    }

    [DbFact]
    public async Task CallersSeeLoadingWhileTheModelRestarts()
    {
        await Ready();
        await app.CreateUser("rt_admin", admin: true);
        var admin = await app.Login("rt_admin");
        var snapshot = await admin.PostJson("/api/ai/admin/runtime/restart?role=chat", new { });
        var chat = snapshot["roles"]!.AsArray().Single(x => x!["role"]!.GetValue<string>() == "chat")!;
        Assert.Equal("loading", chat["state"]!.GetValue<string>());
        var deltas = new List<AiDelta>();
        await foreach (var d in app.Ai.ChatStream(new ChatRequest { Messages = [ChatMessage.User("صبر")] }, new AiCaller(null, "test", AiPriority.Interactive)))
            deltas.Add(d);
        Assert.Contains(deltas, d => d.Queue is { State: "loading" });
        Assert.Equal("پاسخ llama-chat: صبر", deltas.Last().Final!.Content);

        var runtime = await admin.GetJson("/api/ai/admin/runtime");
        var role = runtime["roles"]!.AsArray().Single(x => x!["role"]!.GetValue<string>() == "chat")!;
        Assert.Equal("ready", role["state"]!.GetValue<string>());
        Assert.Equal("cpu", role["backend"]!.GetValue<string>());
        Assert.DoesNotContain(Runtime.View(ModelRoles.Chat).ApiKey!, role["commandLine"]!.GetValue<string>());
        Assert.True(runtime["enabled"]!.GetValue<bool>());
        Assert.Contains(runtime["builds"]!.AsArray(), b => b!["backend"]!.GetValue<string>() == "cpu");
    }
}
