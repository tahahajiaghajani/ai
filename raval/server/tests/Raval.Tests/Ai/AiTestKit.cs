using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Raval.App;
using Raval.Core.Ai;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Modules.Ai;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Ai;

/// <summary>
/// An in-process OpenAI-compatible model server (llama.cpp flavour too): streamed chat completions (SSE), JSON
/// schema, embeddings, rerank, models, health. Records every request; knobs make it slow, failing, overloaded or
/// blocked so the gateway's scheduling, fallback and cancellation can be observed.
/// </summary>
public sealed class FakeLlm
{
    public FakeLlm(string name) => Name = name;
    public string Name { get; }
    public ConcurrentQueue<JsonObject> ChatRequests { get; } = new();
    public ConcurrentQueue<JsonObject> EmbedRequests { get; } = new();
    public ConcurrentQueue<JsonObject> RerankRequests { get; } = new();
    public ConcurrentQueue<string> Authorization { get; } = new();
    /// <summary>Answer text for a chat request (default: "پاسخ <name>: " + the last user message).</summary>
    public Func<JsonObject, string>? Reply { get; set; }
    /// <summary>Fail the next N chat requests with <see cref="FailStatus"/>.</summary>
    public int FailChat;
    public HttpStatusCode FailStatus { get; set; } = HttpStatusCode.InternalServerError;
    /// <summary>Retry-After header of the failed chat requests (rate limiting).</summary>
    public TimeSpan? FailRetryAfter { get; set; }
    /// <summary>Error message of the failed chat requests.</summary>
    public string FailMessage { get; set; } = "boom";
    /// <summary>Answer 400 to response_format json_schema (an older server).</summary>
    public bool RejectResponseFormat { get; set; }
    /// <summary>Delay between streamed chunks.</summary>
    public TimeSpan ChunkDelay { get; set; }
    /// <summary>Chat requests wait for this before answering (null = no gate).</summary>
    public TaskCompletionSource? ChatGate { get; set; }
    /// <summary>Embedding requests wait for this before answering (null = no gate).</summary>
    public TaskCompletionSource? EmbedGate { get; set; }
    public int Dims { get; set; } = 8;
    public int Aborted;
    public int Completed;
    public int Running;
    public int MaxRunning;
    /// <summary>Chat and embedding requests the server holds right now (received, not yet answered in full), and the most at once.</summary>
    public int InFlight;
    public int MaxInFlight;
    /// <summary>/health answers 503 ("Loading model") this many times before 200.</summary>
    public int LoadingHealthChecks;
    public int HealthCalls;

    internal async Task<HttpResponseMessage> Handle(HttpRequestMessage req, CancellationToken ct)
    {
        Authorization.Enqueue(req.Headers.Authorization?.ToString() ?? "");
        var path = req.RequestUri!.AbsolutePath.TrimEnd('/');
        var body = req.Content is null ? null : JsonNode.Parse(await req.Content.ReadAsStringAsync(ct)) as JsonObject;
        switch (path)
        {
            case "/health":
                Interlocked.Increment(ref HealthCalls);
                if (Interlocked.Decrement(ref LoadingHealthChecks) >= 0)
                    return Json(HttpStatusCode.ServiceUnavailable, new { error = new { code = 503, message = "Loading model", type = "unavailable_error" } });
                return Json(HttpStatusCode.OK, new { status = "ok" });
            case "/v1/models":
                return Json(HttpStatusCode.OK, new { @object = "list", data = new[] { new { id = Name + "-chat" }, new { id = Name + "-embed" } } });
            case "/v1/chat/completions":
                return await Chat(body!, ct);
            case "/v1/embeddings":
                return await Embeddings(body!, ct);
            case "/v1/rerank":
            case "/rerank":
                RerankRequests.Enqueue(body!);
                var docs = body!["documents"]!.AsArray().Select(d => d!.GetValue<string>()).ToList();
                var query = body["query"]!.GetValue<string>();
                return Json(HttpStatusCode.OK, new
                {
                    results = docs.Select((d, i) => new { index = i, relevance_score = Overlap(query, d) }).OrderByDescending(r => r.relevance_score).ToArray(),
                });
            case "/tokenize":
                return Json(HttpStatusCode.OK, new { tokens = Enumerable.Range(0, (body?["content"]?.GetValue<string>() ?? "").Split(' ').Length).ToArray() });
            default:
                return Json(HttpStatusCode.NotFound, new { error = new { message = "not found: " + path } });
        }
    }

    private static double Overlap(string q, string d)
    {
        var a = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        return d.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(a.Contains) / (double)Math.Max(1, a.Count);
    }

    private void EnterFlight() => InterlockedMax(ref MaxInFlight, Interlocked.Increment(ref InFlight));
    private void LeaveFlight() => Interlocked.Decrement(ref InFlight);

    private async Task<HttpResponseMessage> Chat(JsonObject body, CancellationToken ct)
    {
        ChatRequests.Enqueue(body);
        EnterFlight();
        var streaming = false;
        try { var r = await ChatAnswer(body, ct, () => streaming = true); return r; }
        finally { if (!streaming) LeaveFlight(); }
    }

    private async Task<HttpResponseMessage> ChatAnswer(JsonObject body, CancellationToken ct, Action streaming)
    {
        if (Interlocked.Decrement(ref FailChat) >= 0)
        {
            var failed = Json(FailStatus, new { error = new { message = FailMessage, type = "server_error" } });
            if (FailRetryAfter is { } wait) failed.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(wait);
            return failed;
        }
        if (RejectResponseFormat && body.ContainsKey("response_format"))
            return Json(HttpStatusCode.BadRequest, new { error = new { message = "response_format json_schema is not supported", type = "invalid_request_error" } });
        if (ChatGate is { } gate) await gate.Task.WaitAsync(ct);
        var last = body["messages"]!.AsArray().LastOrDefault(m => m!["role"]!.GetValue<string>() == "user")?["content"]?.GetValue<string>() ?? "";
        var text = Reply?.Invoke(body) ?? $"پاسخ {Name}: {last}";
        var chunks = Split(text);
        var pipe = new Pipe();
        var running = Interlocked.Increment(ref Running);
        InterlockedMax(ref MaxRunning, running);
        streaming(); // the stream leaves the flight count when it ends
        _ = Task.Run(async () =>
        {
            var aborted = false;
            try
            {
                foreach (var c in chunks)
                {
                    if (ChunkDelay > TimeSpan.Zero) await Task.Delay(ChunkDelay);
                    var chunk = new { id = "c1", @object = "chat.completion.chunk", choices = new[] { new { index = 0, delta = new { content = c }, finish_reason = (string?)null } } };
                    if (!await Write(pipe.Writer, "data: " + JsonSerializer.Serialize(chunk) + "\n\n")) { aborted = true; return; }
                }
                var usage = new { id = "c1", choices = Array.Empty<object>(), usage = new { prompt_tokens = 12, completion_tokens = chunks.Count, total_tokens = 12 + chunks.Count } };
                if (!await Write(pipe.Writer, "data: " + JsonSerializer.Serialize(usage) + "\n\ndata: [DONE]\n\n")) { aborted = true; return; }
                Interlocked.Increment(ref Completed);
            }
            finally
            {
                if (aborted) Interlocked.Increment(ref Aborted);
                Interlocked.Decrement(ref Running);
                LeaveFlight();
                await pipe.Writer.CompleteAsync();
            }
        });
        var resp = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(pipe.Reader.AsStream()) };
        resp.Content.Headers.ContentType = new("text/event-stream");
        return resp;
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen) { }
    }

    private static async Task<bool> Write(PipeWriter w, string s)
    {
        var r = await w.WriteAsync(Encoding.UTF8.GetBytes(s));
        return !r.IsCompleted && !r.IsCanceled;
    }

    private static List<string> Split(string text)
    {
        var words = text.Split(' ');
        return words.Select((w, i) => i < words.Length - 1 ? w + " " : w).Where(w => w.Length > 0).ToList();
    }

    private async Task<HttpResponseMessage> Embeddings(JsonObject body, CancellationToken ct)
    {
        EmbedRequests.Enqueue(body);
        EnterFlight();
        try { return await EmbeddingAnswer(body, ct); }
        finally { LeaveFlight(); }
    }

    private async Task<HttpResponseMessage> EmbeddingAnswer(JsonObject body, CancellationToken ct)
    {
        if (EmbedGate is { } gate) await gate.Task.WaitAsync(ct);
        var inputs = body["input"]!.AsArray().Select(x => x!.GetValue<string>()).ToList();
        return Json(HttpStatusCode.OK, new
        {
            @object = "list",
            data = inputs.Select((t, i) => new { @object = "embedding", index = i, embedding = Vector(t, Dims) }).ToArray(),
            usage = new { prompt_tokens = inputs.Sum(t => t.Length / 3 + 1), total_tokens = inputs.Sum(t => t.Length / 3 + 1) },
        });
    }

    public static float[] Vector(string text, int dims)
    {
        var v = new float[dims];
        foreach (var ch in text) v[ch % dims] += 1;
        var n = MathF.Sqrt(v.Sum(x => x * x));
        return n == 0 ? v : v.Select(x => x / n).ToArray();
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

    public int ChatCount => ChatRequests.Count;
}

/// <summary>Routes requests to fake servers by host (and port): http://llm-a/v1 → the server named "llm-a",
/// http://127.0.0.1:18080 → the server registered for that port.</summary>
public sealed class FakeNetwork
{
    private readonly ConcurrentDictionary<string, FakeLlm> _servers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _others = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A server of another make at a host (<see cref="FakeGoogle"/>).</summary>
    internal void Route(string host, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) => _others[host] = handle;

    public FakeLlm Add(string host)
    {
        var s = new FakeLlm(host);
        _servers[host] = s;
        return s;
    }

    public void Map(string authority, FakeLlm server) => _servers[authority] = server;
    public FakeLlm? Get(string host) => _servers.GetValueOrDefault(host);

    internal Task<HttpResponseMessage> Send(HttpRequestMessage req, CancellationToken ct)
    {
        var uri = req.RequestUri!;
        if (_servers.TryGetValue(uri.Authority, out var s) || _servers.TryGetValue(uri.Host, out s)) return s.Handle(req, ct);
        if (_others.TryGetValue(uri.Host, out var other)) return other(req, ct);
        throw new HttpRequestException($"connection refused ({uri.Authority})", null, HttpStatusCode.ServiceUnavailable);
    }

    /// <summary>A handler for HttpClient (the factory may dispose it; the network lives on).</summary>
    public HttpMessageHandler Handler() => new Forwarder(this);

    private sealed class Forwarder(FakeNetwork net) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => net.Send(request, ct);
    }

    public IHttpClientFactory Factory() => new Clients(this);

    private sealed class Clients(FakeNetwork net) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(net.Handler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }
}

/// <summary>Memory pressure and bulk permission under test control.</summary>
public sealed class FakeResources : IAiResources
{
    private Pressure _pressure = Pressure.Normal;
    public Pressure Pressure
    {
        get => _pressure;
        set
        {
            var old = _pressure;
            _pressure = value;
            if (old != value) PressureChanged?.Invoke(old, value);
        }
    }
    public bool BulkMayRun { get; set; } = true;
    public int ActiveRequests { get; set; }
    /// <summary>The governor's last sample (may be older than the last process exit).</summary>
    public long AvailableRamMb { get; set; } = 12_000;
    /// <summary>What a reading taken now returns (default: the sample).</summary>
    public Func<long>? FreshRam { get; set; }
    public long ReadAvailableRamMb() => FreshRam?.Invoke() ?? AvailableRamMb;
    public Task Refresh(CancellationToken ct = default) => Task.CompletedTask;
    public event Action<Pressure, Pressure>? PressureChanged;
}

/// <summary>A clock tests move by hand (timers still run on real time).</summary>
public sealed class ManualTime : TimeProvider
{
    private DateTimeOffset _now = new(2026, 12, 1, 8, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>Started "llama-server" processes without a binary: each gets a fake server on its port.</summary>
public sealed class FakeProcessHost(FakeNetwork network) : ILlamaProcessHost
{
    public ConcurrentQueue<LaunchPlan> Started { get; } = new();
    public ConcurrentDictionary<int, FakeProcess> Processes { get; } = new();
    public int LoadingChecks { get; set; } = 2;
    private int _pid = 40_000;

    public IHostedProcess Start(LaunchPlan plan, string logPath)
    {
        Started.Enqueue(plan);
        var server = new FakeLlm($"llama-{plan.Role}") { LoadingHealthChecks = LoadingChecks };
        network.Map($"127.0.0.1:{plan.Port}", server);
        var p = new FakeProcess(Interlocked.Increment(ref _pid), plan, server);
        Processes[p.Id] = p;
        return p;
    }

    public FakeProcess? Current(string role) => Processes.Values.Where(p => p.Plan.Role == role && !p.HasExited).MaxBy(p => p.Id);
}

public sealed class FakeProcess(int id, LaunchPlan plan, FakeLlm server) : IHostedProcess
{
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int? _exitCode;
    private bool _disposed;
    public int Id { get; } = id;
    public LaunchPlan Plan { get; } = plan;
    public FakeLlm Server { get; } = server;
    public bool HasExited => _exit.Task.IsCompleted;
    /// <summary>Unknown once disposed, as with a real process.</summary>
    public int? ExitCode => _disposed ? null : _exitCode;
    public Task Exited => _exit.Task;
    public bool Killed { get; private set; }
    /// <summary>What it printed (a loader failure prints nothing).</summary>
    public IReadOnlyList<string> Output { get; set; } = ["error: simulated crash"];

    public void Kill()
    {
        Killed = true;
        _exitCode ??= -1;
        _exit.TrySetResult();
    }

    /// <summary>Simulates a crash.</summary>
    public void Crash(int code = 3)
    {
        _exitCode = code;
        _exit.TrySetResult();
    }

    public IReadOnlyList<string> Tail(int lines = 30) => Output;
    public void Dispose() => _disposed = true;
}

/// <summary>
/// The whole server with the real AI module (not the fake gateway): model servers on a fake network, memory
/// pressure under test control, no real llama.cpp processes. With <c>managed: true</c> the bundled runtime runs
/// against a fake "cpu" build and a synthetic GGUF model.
/// </summary>
public class AiTestApp : IAsyncLifetime
{
    public TestDb Database { get; } = new();
    public WebApplication App { get; private set; } = null!;
    public FakeNetwork Network { get; } = new();
    public FakeResources Resources { get; } = new();
    public FakeProcessHost Processes { get; }
    public RavalOptions Options { get; private set; } = null!;
    public IServiceProvider Services => App.Services;
    protected virtual bool Managed => false;

    public AiTestApp() => Processes = new FakeProcessHost(Network);

    public async Task InitializeAsync()
    {
        await Database.InitializeAsync();
        var cs = new NpgsqlConnectionStringBuilder(Database.ConnectionString);
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-ai-test-" + Database.Name);
        Directory.CreateDirectory(dataDir);
        Options = new RavalOptions
        {
            DataDir = dataDir,
            ConfigFile = Path.Combine(dataDir, "raval.json"),
            Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
            Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
            Server = { HttpPort = 0, HttpsPort = 0 },
            Ai = { Runtime = Managed ? "auto" : "off", LlamaDir = Path.Combine(dataDir, "llama"), BasePort = 28080 + Random.Shared.Next(0, 500) * 40 },
        };
        if (Managed)
        {
            // a "cpu build" (never executed: the fake process host starts nothing) and a small chat model
            Directory.CreateDirectory(Path.Combine(dataDir, "llama", "cpu"));
            await File.WriteAllTextAsync(Path.Combine(dataDir, "llama", "cpu", LlamaDevices.ExeName), "fake");
            Directory.CreateDirectory(Options.ModelsDir);
            GgufFiles.Write(Path.Combine(Options.ModelsDir, "qwen3-tiny-instruct-q4_k_m.gguf"), "qwen3", layers: 4, ctx: 8192, padding: 4096);
        }
        TestDb.ThroughPooler(Options);
        App = ServerHost.Build([], Options, s =>
        {
            s.AddHttpClient(AiHttp.Local).ConfigurePrimaryHttpMessageHandler(() => Network.Handler());
            s.AddHttpClient(AiHttp.Direct).ConfigurePrimaryHttpMessageHandler(() => Network.Handler());
            s.AddHttpClient(AiHttp.Proxied).ConfigurePrimaryHttpMessageHandler(() => Network.Handler());
            s.RemoveAll<IAiResources>();
            s.AddSingleton<IAiResources>(Resources);
            s.RemoveAll<ILlamaProcessHost>();
            s.AddSingleton<ILlamaProcessHost>(Processes);
        }, b => b.WebHost.UseTestServer());
        await App.StartPatiently();
        // the settings cache loads asynchronously: make sure defaults from the database are in place
        await Services.GetRequiredService<AiSettingsCache>().Refresh();
    }

    public Task DisposeAsync() => FixtureServer.End(App, Database, Options);

    public IAiGateway Ai => Services.GetRequiredService<IAiGateway>();

    /// <summary>Changes the AI settings (stored and applied at once).</summary>
    public async Task Settings(Action<AiSettings> change)
    {
        var settings = Services.GetRequiredService<Raval.Core.Settings.SettingsService>();
        var s = await settings.Get<AiSettings>();
        var copy = JsonSerializer.Deserialize<AiSettings>(JsonSerializer.Serialize(s, Raval.Core.Http.Json.Options), Raval.Core.Http.Json.Options)!;
        change(copy);
        await settings.Set(copy, null);
        await Services.GetRequiredService<AiSettingsCache>().Refresh();
    }

    /// <summary>Adds an OpenAI-compatible provider pointing at a fake server.</summary>
    public async Task<(Guid Id, FakeLlm Server)> Provider(string host, int priority = 10, string? chat = "chat-model", string? embed = null, string? rerank = null,
        string? chatLarge = null, int maxConcurrency = 4, bool external = false)
    {
        var server = Network.Get(host) ?? Network.Add(host);
        var store = Services.GetRequiredService<Raval.Modules.Ai.Providers.ProviderStore>();
        var id = await store.Create(new Raval.Modules.Ai.Providers.ProviderInput(host, $"http://{host}/v1", "sk-test-" + host,
            new Raval.Modules.Ai.Providers.ProviderModels(chat, chatLarge, embed, rerank), true, priority, maxConcurrency,
            new Raval.Modules.Ai.Providers.ProviderOptions(External: external)), null);
        await Services.GetRequiredService<Raval.Modules.Ai.Providers.ProviderRouter>().Reload();
        return (id, server);
    }

    public async Task<Guid> CreateUser(string username, bool admin = false)
    {
        var id = Guid.CreateVersion7();
        await using var c = await Database.Db.OpenAsync();
        await Dapper.SqlMapper.ExecuteAsync(c, """
            insert into iam.users (id, username, display_name, password_hash, is_system_admin, status)
            values (@id, @username, @username, @h, @admin, 'active')
            """, new { id, username, h = PasswordHasher.Hash("Test-Pass-12345"), admin });
        if (admin)
            await Dapper.SqlMapper.ExecuteAsync(c, "insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @lvl)",
                new { root = Raval.Core.Access.WellKnown.SystemSecurable, id, lvl = Raval.Core.Access.BuiltinLevels.SystemAdmin.Id });
        Services.GetRequiredService<Raval.Core.Access.AccessService>().InvalidatePrincipals();
        return id;
    }

    public async Task<HttpClient> Login(string username)
    {
        var handler = App.GetTestServer().CreateHandler();
        var cookies = new CookieJar { InnerHandler = handler };
        var c = new HttpClient(cookies) { BaseAddress = new Uri("http://localhost") };
        c.DefaultRequestHeaders.Add("X-Raval-Request", "1");
        var r = await c.PostAsync("/api/auth/login", new StringContent(JsonSerializer.Serialize(new { username, password = "Test-Pass-12345" }), Encoding.UTF8, "application/json"));
        if (!r.IsSuccessStatusCode) throw new HttpRequestException($"login failed {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        return c;
    }

    private sealed class CookieJar : DelegatingHandler
    {
        private readonly CookieContainer _jar = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var header = _jar.GetCookieHeader(request.RequestUri!);
            if (!string.IsNullOrEmpty(header)) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, ct);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
                foreach (var s in set) _jar.SetCookies(request.RequestUri!, s);
            return response;
        }
    }

    public async Task FlushUsage() => await Services.GetRequiredService<AiUsageRecorder>().Flush();
}

/// <summary>The same app with the bundled runtime on (fake build, synthetic model).</summary>
public sealed class ManagedAiTestApp : AiTestApp
{
    protected override bool Managed => true;
}

/// <summary>Synthetic GGUF files (header only, plus padding to look like weights).</summary>
public static class GgufFiles
{
    public static void Write(string path, string arch, int layers = 28, int ctx = 32768, int embedding = 2048, int heads = 16, int kvHeads = 8,
        long padding = 0, string? name = null, int? pooling = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var f = File.Create(path);
        var meta = new Dictionary<string, object>
        {
            ["general.architecture"] = arch,
            ["general.name"] = name ?? Path.GetFileNameWithoutExtension(path),
            ["general.license"] = "apache-2.0",
            [$"{arch}.block_count"] = layers,
            [$"{arch}.context_length"] = ctx,
            [$"{arch}.embedding_length"] = embedding,
            [$"{arch}.attention.head_count"] = heads,
            [$"{arch}.attention.head_count_kv"] = kvHeads,
            ["tokenizer.ggml.tokens"] = Enumerable.Range(0, 300).Select(i => "tok" + i).ToArray(),
            ["tokenizer.ggml.token_type"] = Enumerable.Range(0, 300).ToArray(),
            ["tokenizer.chat_template"] = "{% for m in messages %}{{ m.content }}{% endfor %}",
        };
        if (pooling is { } p) meta[$"{arch}.pooling_type"] = p;
        Gguf.WriteHeader(f, meta, tensorCount: 3);
        if (padding > 0) f.Write(new byte[padding]);
    }
}

/// <summary>Keeps a file from being deleted for a while, the way a model file can be on a server: held open without
/// FILE_SHARE_DELETE on Windows (the background SHA-256 does that), a read-only folder for a normal Unix user, the
/// immutable flag for root (who ignores folder permissions). Null when this machine offers none of these.</summary>
public static class Undeletable
{
    public static IDisposable? Hold(string path) =>
        OperatingSystem.IsWindows() ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : HoldOnUnix(path);

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static IDisposable? HoldOnUnix(string path)
    {
        var dir = Path.GetDirectoryName(path)!;
        var mode = File.GetUnixFileMode(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        if (!MayWrite(dir)) return new Undo(() => File.SetUnixFileMode(dir, mode));
        File.SetUnixFileMode(dir, mode);
        return Run("chattr", "+i", path) ? new Undo(() => Run("chattr", "-i", path)) : null;
    }

    private static bool MayWrite(string dir)
    {
        var probe = Path.Combine(dir, ".probe-" + Guid.NewGuid().ToString("N"));
        try
        {
            File.WriteAllText(probe, "");
            File.Delete(probe);
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static bool Run(string exe, params string[] args)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = System.Diagnostics.Process.Start(psi)!;
            p.WaitForExit(10_000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch { return false; }
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}

public static class Wait
{
    public static async Task Until(Func<bool> condition, int timeoutMs = 5000, string? what = null)
    {
        var until = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("condition not reached: " + (what ?? "?"));
            await Task.Delay(10);
        }
    }
}
