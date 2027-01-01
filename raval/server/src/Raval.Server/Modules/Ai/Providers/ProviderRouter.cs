using System.Collections.Concurrent;
using Raval.Core.Ai;
using Raval.Core.Data;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Modules.Ai.Providers;

/// <summary>Where a target's calls go right now.</summary>
internal sealed record TargetConnection(
    string TargetId, Guid ProviderId, string ProviderName, bool Managed, string Role, string Model, OpenAiClient Client,
    bool External, int ContextTokens, ProviderCaps Caps, CircuitBreaker Breaker)
{
    /// <summary>The provider has other models for the same work: one that is refused for a minute hands its calls to the next
    /// instead of holding them.</summary>
    public bool Chain { get; init; }
}

/// <summary>
/// Turns the providers (ai.providers) and the bundled runtime's roles into scheduler targets — one per provider and
/// model role, and one for each model of a provider's chain (<see cref="ProviderOptions.ChatFallbacks"/>) — and answers
/// which targets may serve a capability, in fallback order: the providers' order, a chain's order inside its provider, the
/// large chat model before the normal one for ChatLarge, and for embeddings only targets running the same model
/// as the primary (vectors of different models are not comparable). Each target has a circuit breaker.
/// </summary>
internal sealed class ProviderRouter
{
    private sealed record State(IReadOnlyList<TargetSpec> Specs, IReadOnlyDictionary<string, TargetSpec> ById, string? EmbeddingModel)
    {
        public static readonly State Empty = new([], new Dictionary<string, TargetSpec>(), null);
    }

    private readonly Func<CancellationToken, Task<List<ProviderConfig>>> _read;
    private readonly LlamaRuntime _runtime;
    private readonly AiSettingsCache _settings;
    private readonly Db _db;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Func<HttpClient> _local;
    private readonly Func<HttpClient> _direct;
    private readonly Func<HttpClient> _proxied;
    private readonly ConcurrentDictionary<string, CircuitBreaker> _breakers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Guid, ProviderCaps> _caps = new();
    /// <summary>The provider version (updated_at) its learned capabilities belong to.</summary>
    private readonly ConcurrentDictionary<Guid, DateTime> _capsOf = new();
    private readonly ConcurrentDictionary<string, int> _dims = new(StringComparer.Ordinal);
    /// <summary>Embedding models whose size is being asked for, and when a failed question may be asked again.</summary>
    private readonly ConcurrentDictionary<string, DateTimeOffset> _dimsProbe = new(StringComparer.Ordinal);
    private readonly object _rebuild = new();
    private volatile IReadOnlyList<ProviderConfig> _providers = [];
    private volatile State _state = State.Empty;
    /// <summary>Reloads asked for so far (each takes the next number before it reads), and the number of the reload whose
    /// providers the router uses (under <see cref="_rebuild"/>).</summary>
    private long _reloads;
    private long _reloaded;

    public ProviderRouter(ProviderStore store, LlamaRuntime runtime, AiSettingsCache settings, IHttpClientFactory http, Db db, TimeProvider time, ILogger<ProviderRouter> log)
        : this(store.List, runtime, settings, http, db, time, log) { }

    /// <summary>A router that reads the providers with <paramref name="read"/> (tests decide when a read returns).</summary>
    internal ProviderRouter(Func<CancellationToken, Task<List<ProviderConfig>>> read, LlamaRuntime runtime, AiSettingsCache settings, IHttpClientFactory http,
        Db db, TimeProvider time, ILogger<ProviderRouter> log)
    {
        _read = read;
        _runtime = runtime;
        _settings = settings;
        _db = db;
        _time = time;
        _log = log;
        _local = () => http.CreateClient(AiHttp.Local);
        _direct = () => http.CreateClient(AiHttp.Direct);
        _proxied = () => http.CreateClient(AiHttp.Proxied);
        _runtime.Changed += Rebuild;
        _settings.Changed += Rebuild;
    }

    public event Action? Changed;
    public IReadOnlyList<ProviderConfig> Providers => _providers;
    public IReadOnlyList<TargetSpec> Specs => _state.Specs;

    /// <summary>
    /// Reads the providers and learned embedding sizes from the database, then rebuilds the targets. Reloads run side by
    /// side (the periodic one every ten seconds, an administrator's change, tests) and may end in any order: what a reload
    /// read is used only if no reload asked for after it was applied first, so a list read before a change never replaces
    /// one read after it (a provider just deleted or disabled is not used again, one just added not hidden). When a reload
    /// returns, the router and the scheduler use what it read, or a list read after it.
    /// </summary>
    public async Task Reload(CancellationToken ct = default)
    {
        var reload = Interlocked.Increment(ref _reloads);
        var providers = await _read(ct);
        var dims = new List<(string Model, int Dims)>();
        try { dims.AddRange(await _db.Query<(string, int)>("select model, dims from ai.model_dims", ct: ct)); }
        catch (Exception e) { _log.LogDebug(e, "ai.model_dims not readable"); }
        lock (_rebuild)
        {
            // a reload asked for later was applied first: what this one read is older and stays unused (the rebuild below
            // still runs, so the newer list is in use when this reload returns)
            if (reload > _reloaded)
            {
                _reloaded = reload;
                // an edited provider (another server, another model, another JSON setting) learns its capabilities afresh
                foreach (var p in providers)
                {
                    if (_capsOf.TryGetValue(p.Id, out var seen) && seen != p.UpdatedAt)
                    {
                        _caps.TryRemove(p.Id, out _);
                        // and its models are asked again: a new key has quotas of its own (every server hears of the change)
                        foreach (var (id, breaker) in _breakers)
                            if (id.StartsWith(p.Id.ToString("N") + ":", StringComparison.Ordinal)) breaker.Reset();
                    }
                    _capsOf[p.Id] = p.UpdatedAt;
                }
                foreach (var (model, size) in dims) _dims[model] = size;
                _providers = providers;
            }
        }
        Rebuild();
    }

    public CircuitBreaker Breaker(string targetId) => _breakers.GetOrAdd(targetId, _ => new CircuitBreaker(_time));
    private ProviderCaps Caps(Guid provider) => _caps.GetOrAdd(provider, _ => new ProviderCaps());

    private static WorkKind KindOf(string role) => role switch
    {
        ModelRoles.Embed => WorkKind.Embed,
        ModelRoles.Rerank => WorkKind.Rerank,
        _ => WorkKind.Chat,
    };

    private static TargetAvailability FromBreaker(CircuitBreaker b, string provider) => b.State switch
    {
        BreakerState.Open => TargetAvailability.Unavailable(b.RestMessage ?? $"سرویس «{provider}» موقتاً قطع است؛ {b.RetryInSeconds} ثانیهٔ دیگر دوباره امتحان می‌شود."),
        BreakerState.HalfOpen => new TargetAvailability(TargetState.Ready, Probe: true),
        _ => TargetAvailability.Ready,
    };

    public void Rebuild()
    {
        lock (_rebuild)
        {
            var s = _settings.Current;
            var specs = new List<TargetSpec>();
            foreach (var p in _providers.Where(p => p.Enabled).OrderBy(p => p.Priority).ThenBy(p => p.Name, StringComparer.Ordinal))
            {
                if (p.IsManaged)
                {
                    if (!_runtime.Enabled) continue;
                    foreach (var role in ModelRoles.All)
                    {
                        var view = _runtime.View(role);
                        if (view.Model is null) continue;
                        var id = "managed:" + role;
                        var breaker = Breaker(id);
                        var name = p.Name;
                        specs.Add(new TargetSpec(id, p.Id.ToString(), p.Name, role, KindOf(role), view.Model.Name, view.Parallel, GroupOf(p, 0),
                            role == ModelRoles.Embed ? Math.Max(1, s.EmbedBatchSize) : 1, role is ModelRoles.Chat or ModelRoles.ChatLarge, false)
                        {
                            Availability = () =>
                            {
                                var a = _runtime.Availability(role);
                                return a.State == TargetState.Ready ? FromBreaker(breaker, name) : a;
                            },
                            Wake = () => _runtime.EnsureStarted(role),
                        });
                    }
                    continue;
                }
                if (p.Options.External && !s.AllowExternalProviders) continue;
                if (string.IsNullOrWhiteSpace(p.BaseUrl)) continue;
                foreach (var role in ModelRoles.All)
                {
                    var models = ModelsOf(p, role);
                    for (var place = 0; place < models.Count; place++)
                    {
                        var id = TargetId(p, role, models[place]);
                        var breaker = Breaker(id);
                        var name = p.Name;
                        // "concurrent requests" is the server's: one GPU box hosting the chat and the embedding model takes that
                        // many in all, not that many per model (ProviderCapacity is shared by the provider's targets)
                        specs.Add(new TargetSpec(id, p.Id.ToString(), p.Name, role, KindOf(role), models[place], Math.Max(1, p.MaxConcurrency), GroupOf(p, place),
                            role == ModelRoles.Embed ? Math.Max(1, s.EmbedBatchSize) : 1, role is ModelRoles.Chat or ModelRoles.ChatLarge, p.Options.External)
                        {
                            Availability = () => FromBreaker(breaker, name),
                            ProviderCapacity = Math.Max(1, p.MaxConcurrency),
                        });
                        // Google is asked for vectors of one size, so it is known before the first answer
                        if (role == ModelRoles.Embed && GoogleApi.Is(p)) _dims[models[place]] = GoogleApi.Dimensions;
                    }
                }
            }
            var embedModel = specs.FirstOrDefault(t => t.Role == ModelRoles.Embed)?.Model;
            _state = new State(specs, specs.ToDictionary(t => t.Id, StringComparer.Ordinal), embedModel);
        }
        try { Changed?.Invoke(); } catch (Exception e) { _log.LogWarning(e, "router change listener failed"); }
        ProbeEmbeddingDimensions();
    }

    /// <summary>The models of a provider for a role, the first asked first.</summary>
    internal static IReadOnlyList<string> ModelsOf(ProviderConfig p, string role)
    {
        if (p.Models.For(role) is not { } first || string.IsNullOrWhiteSpace(first)) return [];
        return role == ModelRoles.Chat && p.Options.ChatFallbacks is { Count: > 0 } rest
            ? [first, .. rest.Where(m => !string.IsNullOrWhiteSpace(m) && m != first).Distinct(StringComparer.Ordinal)] : [first];
    }

    /// <summary>A target's name. Google's carry the model: a quota used up is that model's, wherever it stands in the chain.</summary>
    internal static string TargetId(ProviderConfig p, string role, string model) =>
        GoogleApi.Is(p) || model != p.Models.For(role) ? $"{p.Id:N}:{role}:{model}" : $"{p.Id:N}:{role}";

    /// <summary>The place of a model in the order calls are offered: by the provider's, then by the chain's.</summary>
    private static int GroupOf(ProviderConfig p, int place) => p.Priority * GroupsPerProvider + place;
    private const int GroupsPerProvider = 100;

    /// <summary>Targets that may serve <paramref name="capability"/>, in fallback order (group ascending).</summary>
    public IReadOnlyList<Candidate> Candidates(AiCapability capability)
    {
        var st = _state;
        IEnumerable<Candidate> Of(string role, int offset = 0) =>
            st.Specs.Where(t => t.Role == role).Select(t => new Candidate(t.Id, t.Group + offset));
        return capability switch
        {
            AiCapability.Chat => Of(ModelRoles.Chat).ToList(),
            AiCapability.ChatLarge => Of(ModelRoles.ChatLarge).Concat(Of(ModelRoles.Chat, 1_000_000)).ToList(),
            AiCapability.Embed => st.EmbeddingModel is null ? [] : st.Specs.Where(t => t.Role == ModelRoles.Embed && t.Model == st.EmbeddingModel)
                .Select(t => new Candidate(t.Id, t.Group)).ToList(),
            AiCapability.Rerank => Of(ModelRoles.Rerank).ToList(),
            _ => [],
        };
    }

    public TargetSpec? Spec(string targetId) => _state.ById.GetValueOrDefault(targetId);

    /// <summary>Address, key and limits of a target at the moment of a call (the runtime's port changes on restart).</summary>
    public TargetConnection? Connection(string targetId)
    {
        var spec = Spec(targetId);
        if (spec is null || !Guid.TryParse(spec.ProviderId, out var providerId)) return null;
        var p = _providers.FirstOrDefault(x => x.Id == providerId);
        if (p is null) return null;
        if (p.IsManaged)
        {
            var view = _runtime.View(spec.Role);
            if (view.State != RoleState.Ready || view.Model is null || view.Port == 0) return null;
            return new TargetConnection(targetId, p.Id, p.Name, true, spec.Role, view.Model.Name,
                new OpenAiClient(_local, $"http://127.0.0.1:{view.Port}", view.ApiKey, ProviderFlavor.LlamaCpp),
                false, view.ContextPerSlot, Caps(p.Id), Breaker(targetId));
        }
        if (spec.Model is not { } model || ClientFor(p) is not { } client) return null;
        var caps = Caps(p.Id);
        caps.Mode = p.Options.JsonSchema is "on" or "off" ? p.Options.JsonSchema : "auto";
        return new TargetConnection(targetId, p.Id, p.Name, false, spec.Role, model, client, p.Options.External, p.Options.ContextTokens, caps, Breaker(targetId))
        {
            // (behind Google's strong model stand its chat models, each with a quota of its own)
            Chain = spec.Role == ModelRoles.Chat && p.Options.ChatFallbacks is { Count: > 0 } || spec.Role == ModelRoles.ChatLarge && GoogleApi.Is(p),
        };
    }

    /// <summary>A client for a provider's own server (null: its address is no address). The connection test calls it outside
    /// the scheduler.</summary>
    public OpenAiClient? ClientFor(ProviderConfig p)
    {
        if (p.IsManaged) return null;
        try { return new OpenAiClient(p.Options.UseProxy ? _proxied : _direct, p.BaseUrl ?? "", p.ApiKey, GoogleApi.Is(p) ? ProviderFlavor.Google : ProviderFlavor.OpenAi); }
        catch (ProviderException) { return null; }
    }

    public ProviderCaps CapsFor(Guid provider) => Caps(provider);

    // ------------------------------------------------------------------------------------------------ embeddings

    /// <summary>The model whose vectors are stored (documents re-embed when it changes). Health does not change it.</summary>
    public string? EmbeddingModel => _state.EmbeddingModel;

    public int EmbeddingDimensions
    {
        get
        {
            var model = _state.EmbeddingModel;
            if (model is null) return 0;
            if (_dims.TryGetValue(model, out var d)) return d;
            var managed = _runtime.View(ModelRoles.Embed).Model;
            return managed?.Name == model && managed.Dims is > 0 ? managed.Dims.Value : 0;
        }
    }

    /// <summary>
    /// The vector size of a provider's embedding model is not in any metadata (the bundled runtime reads it from the
    /// GGUF file), and consumers embed only once it is known — so it is asked for right away with a one-text request
    /// instead of waiting for a first call that would never come. A failed question is asked again after a minute
    /// (the router reloads every ten seconds).
    /// </summary>
    private void ProbeEmbeddingDimensions()
    {
        if (StartProbe() is { } probe) _probe = probe;
    }

    /// <summary>The question on its way, or the last one (null: none was needed).</summary>
    private volatile Task? _probe;

    /// <summary>
    /// Waits (<see cref="Patience"/> at most) until the size of the embedding model's vectors is known. For the web edition,
    /// whose process the host pauses once the request that saved a provider is answered: a question still on its way then
    /// would be lost. Elsewhere nothing waits.
    /// </summary>
    public async Task EmbeddingSizeLearned(CancellationToken ct)
    {
        if (!WaitsForProbe || _probe is not { IsCompleted: false } probe) return;
        try { await probe.WaitAsync(Patience, ct); } catch (TimeoutException) { }
    }

    internal bool WaitsForProbe { get; init; }
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private Task? StartProbe()
    {
        var st = _state;
        if (st.EmbeddingModel is not { } model || EmbeddingDimensions > 0) return null;
        var now = _time.GetUtcNow();
        if (_dimsProbe.TryGetValue(model, out var after) && now < after) return null;
        TargetConnection? conn = null;
        foreach (var spec in st.Specs.Where(t => t.Role == ModelRoles.Embed && t.Model == model))
            if (Connection(spec.Id) is { Managed: false } c)
            {
                conn = c;
                break;
            }
        if (conn is null) return null;
        // a question in flight blocks others until it ends (then: known, or retried after a minute)
        _dimsProbe[model] = now + TimeSpan.FromMinutes(10);
        return Task.Run(async () =>
        {
            var retry = _time.GetUtcNow() + TimeSpan.FromMinutes(1);
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                var (vectors, _) = await conn.Client.Embed(conn.Model, ["اندازهٔ بردار"], cts.Token);
                if (vectors.Length > 0) await LearnDims(model, vectors[0].Length);
            }
            catch (Exception e) { _log.LogInformation("embedding size of {Model} on {Provider} not learned yet: {Error}", model, conn.ProviderName, e.Message); }
            finally { _dimsProbe[model] = retry; }
        });
    }

    /// <summary>Remembers the size of a model's vectors (first answer, or a size change after a model swap).</summary>
    /// <returns>its keeping in the database (once per size: a failure there is logged, never thrown)</returns>
    public Task LearnDims(string model, int dims)
    {
        if (dims <= 0 || _dims.TryGetValue(model, out var known) && known == dims) return Task.CompletedTask;
        _dims[model] = dims;
        return Task.Run(async () =>
        {
            try
            {
                await _db.Exec("""
                    insert into ai.model_dims (model, dims, updated_at) values (@model, @dims, now())
                    on conflict (model) do update set dims = excluded.dims, updated_at = now()
                    """, new { model, dims });
            }
            catch (Exception e) { _log.LogDebug(e, "embedding size not stored"); }
        });
    }
}
