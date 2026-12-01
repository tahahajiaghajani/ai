using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Raval.App;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Modules.Ai.Runtime;

/// <summary>off: no model for the role (or runtime off) · stopped: an administrator stopped it · unloaded: idle,
/// loads on the next call · loading · ready · backoff: crashed, restart pending · failed: needs an administrator.</summary>
public enum RoleState { Off, Stopped, Unloaded, Loading, Ready, Backoff, Failed }

/// <summary>What the router needs to send calls to a role's process.</summary>
public sealed record RoleView(string Role, RoleState State, ModelEntry? Model, int Port, string? ApiKey, int Parallel, int ContextPerSlot, string? Message);

public sealed record RuntimeRoleSnapshot(
    string Role, string State, string? Message, string? Model, string? ModelTitle, string? Backend, int? Port, int? Pid,
    int? GpuLayers, bool FullOffload, int? Threads, int? Parallel, int? ContextPerSlot, DateTimeOffset? StartedAt, DateTimeOffset? ReadyAt,
    DateTimeOffset? LastUsedAt, int InFlight, int Restarts, double? LoadSeconds, long? EstimatedRamMb, long? EstimatedVramMb,
    IReadOnlyList<string> Warnings, string? CommandLine, IReadOnlyList<string> RecentOutput);

public sealed record RuntimeSnapshot(bool Enabled, string LlamaDir, IReadOnlyList<LlamaBuild> Builds, IReadOnlyList<RuntimeRoleSnapshot> Roles);

/// <summary>
/// Supervises the bundled llama.cpp runtime: one llama-server per role (chat, large chat, embeddings, reranker)
/// on 127.0.0.1:BasePort+n with a fresh API key, launched with <see cref="LaunchPlanner"/>. Health checks every
/// 10 s, restart with exponential backoff after a crash, lazy load on the first call (callers see "loading"),
/// idle unload (always, or only under memory pressure; at once under critical pressure), the models'
/// processes end with the service (Windows Job Object; PID files clean up leftovers after a crash).
/// </summary>
internal sealed class LlamaRuntime : BackgroundService
{
    internal sealed class Role(string name)
    {
        public string Name { get; } = name;
        public readonly SemaphoreSlim Lock = new(1, 1);
        public volatile RoleState State = RoleState.Off;
        public string? Message;
        public ModelEntry? Model;
        public LaunchPlan? Plan;
        public IHostedProcess? Process;
        public int Port;
        public string? ApiKey;
        public DateTimeOffset? StartedAt;
        public DateTimeOffset? ReadyAt;
        public DateTimeOffset? NextRestartAt;
        public DateTimeOffset LastUsed;
        public DateTimeOffset LastHealth;
        public int InFlight;
        public int Failures;
        public int Restarts;
        public int HealthFailures;
        public TimeSpan? LoadTime;
        public long Generation;
        public IReadOnlyList<string> LastOutput = [];
    }

    private readonly RavalOptions _options;
    private readonly HardwareProfile _profile;
    private readonly ModelRegistry _registry;
    private readonly AiSettingsCache _settings;
    private readonly IAiResources _resources;
    private readonly ILlamaProcessHost _host;
    private readonly Func<HttpClient> _http;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Role[] _roles = ModelRoles.All.Select(r => new Role(r)).ToArray();
    private volatile IReadOnlyList<LlamaBuild> _builds = [];
    private CancellationToken _stopping;
    private bool _started;

    public LlamaRuntime(RavalOptions options, HardwareProfile profile, ModelRegistry registry, AiSettingsCache settings, IAiResources resources,
        ILlamaProcessHost host, IHttpClientFactory http, TimeProvider time, ILogger<LlamaRuntime> log)
    {
        _options = options;
        _profile = profile;
        _registry = registry;
        _settings = settings;
        _resources = resources;
        _host = host;
        _http = () => http.CreateClient(AiHttp.Local);
        _time = time;
        _log = log;
        foreach (var r in _roles) r.Message = Enabled ? "هنوز راه‌اندازی نشده است." : "موتور محلی خاموش است (raval.json: ai.runtime = off).";
    }

    public bool Enabled => !string.Equals(_options.Ai.Runtime, "off", StringComparison.OrdinalIgnoreCase);
    public string LlamaDir => string.IsNullOrWhiteSpace(_options.Ai.LlamaDir) ? Path.Combine(AppContext.BaseDirectory, "llama") : _options.Ai.LlamaDir!;
    public IReadOnlyList<LlamaBuild> Builds => _builds;
    public event Action? Changed;

    private Role R(string role) => _roles[Math.Max(0, ModelRoles.Index(role))];
    private string LogPath(string role) => Path.Combine(_options.LogsDir, $"llama-{role}.log");
    private string PidPath(string role) => Path.Combine(_options.DataDir, "run", $"llama-{role}.pid");

    private void Raise()
    {
        try { Changed?.Invoke(); } catch (Exception e) { _log.LogWarning(e, "runtime change listener failed"); }
    }

    // ------------------------------------------------------------------------------------------------ views

    public RoleView View(string role)
    {
        var r = R(role);
        var model = r.Model ?? (Enabled ? _registry.Active(role) : null);
        return new RoleView(role, r.State, model, r.Port, r.ApiKey, r.Plan?.Parallel ?? PlannedParallel(role), r.Plan?.ContextPerSlot ?? 0, r.Message);
    }

    /// <summary>Slots a role will get (before its process runs).</summary>
    public int PlannedParallel(string role)
    {
        var s = _settings.Current;
        var slots = Math.Max(1, s.Slots > 0 ? s.Slots : _profile.AiSlots);
        return role switch
        {
            ModelRoles.Chat => slots,
            ModelRoles.ChatLarge => Math.Max(1, slots / 2),
            _ => Math.Clamp(_profile.AiSlots / 2, 1, 4),
        };
    }

    // runs under the scheduler's lock: only fields of the role, never the registry
    private static int LoadEstimate(Role r) => LaunchPlanner.EstimateLoadSeconds(r.Model, r.LoadTime);

    public TargetAvailability Availability(string role)
    {
        var r = R(role);
        var now = _time.GetUtcNow();
        return r.State switch
        {
            RoleState.Ready => TargetAvailability.Ready,
            RoleState.Loading => TargetAvailability.Loading(Math.Max(1, LoadEstimate(r) - (int)(now - (r.StartedAt ?? now)).TotalSeconds), "در حال بارگذاری مدل"),
            RoleState.Backoff => TargetAvailability.Loading(Math.Max(1, (int)((r.NextRestartAt ?? now) - now).TotalSeconds) + LoadEstimate(r), "در حال راه‌اندازی دوبارهٔ مدل"),
            RoleState.Unloaded => TargetAvailability.Unloaded(LoadEstimate(r)),
            RoleState.Stopped => TargetAvailability.Unavailable("موتور محلی به دست مدیر سامانه متوقف شده است."),
            _ => TargetAvailability.Unavailable(r.Message ?? "مدل محلی در دسترس نیست."),
        };
    }

    /// <summary>Executor bookkeeping: a call started / ended on a role (idle unload never cuts a running call).</summary>
    public void Begin(string role)
    {
        var r = R(role);
        Interlocked.Increment(ref r.InFlight);
        r.LastUsed = _time.GetUtcNow();
    }

    public void End(string role)
    {
        var r = R(role);
        Interlocked.Decrement(ref r.InFlight);
        r.LastUsed = _time.GetUtcNow();
    }

    // ------------------------------------------------------------------------------------------------ lifecycle

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        _stopping = stop;
        if (!Enabled)
        {
            foreach (var r in _roles) r.State = RoleState.Off;
            Raise();
            return;
        }
        _started = true;
        CleanupOrphans();
        await RefreshDevices(stop);
        _registry.Changed += OnModelsChanged;
        _resources.PressureChanged += OnPressure;
        try
        {
            await _registry.RegisterUnlisted(stop);
            _registry.HashPending();
        }
        catch (Exception e) { _log.LogWarning(e, "scanning the models folder failed"); }
        await Reconcile();
        if (_settings.Current.PreloadChat) EnsureStarted(ModelRoles.Chat);
        while (!stop.IsCancellationRequested)
        {
            try { await Supervise(); }
            catch (Exception e) { _log.LogWarning(e, "AI runtime supervision failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(2), _time, stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        await base.StopAsync(ct);
        foreach (var r in _roles)
        {
            r.Generation++;
            KillProcess(r);
            if (r.State is RoleState.Ready or RoleState.Loading or RoleState.Backoff) r.State = RoleState.Unloaded;
        }
        if (_host is IDisposable d) d.Dispose();
    }

    /// <summary>Probes the installed builds for devices (llama-server --list-devices).</summary>
    /// <remarks>Cancelled (by the caller or because the service stops), it throws and the builds stay as they were: an
    /// unanswered probe is not a GPU without devices.</remarks>
    public async Task RefreshDevices(CancellationToken ct = default)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping);
        var found = LlamaDevices.Discover(LlamaDir);
        var probed = new List<LlamaBuild>();
        foreach (var b in found) probed.Add(await LlamaDevices.Probe(b, stop.Token));
        TakeProbe(probed);
        if (probed.Count == 0) _log.LogInformation("llama.cpp runtime not installed under {Dir}", LlamaDir);
        else _log.LogInformation("llama.cpp builds: {Builds}", string.Join(", ", probed.Select(b => $"{b.Backend} ({b.Devices.Count} devices)")));
    }

    /// <summary>Uses a probe's builds. The free memory it lists leaves out what our running models hold (a re-detect
    /// while they run): their plans' video memory is noted with the builds so the planner does not count it twice.</summary>
    internal void TakeProbe(IReadOnlyList<LlamaBuild> probed)
    {
        var held = _roles.Where(r => r.State is RoleState.Ready or RoleState.Loading).Sum(r => r.Plan is { Ok: true } p ? p.EstimatedVramMb : 0);
        _builds = probed.Select(b => b with { ModelsVramMb = b.Devices.Count > 0 ? held : 0 }).ToList();
    }

    /// <summary>Tests: use these builds without probing.</summary>
    internal void SetBuilds(IReadOnlyList<LlamaBuild> builds) => _builds = builds;

    private void OnModelsChanged() => _ = Task.Run(async () =>
    {
        try { await Reconcile(); } catch (Exception e) { _log.LogWarning(e, "model change handling failed"); }
    });

    private void OnPressure(Pressure from, Pressure to)
    {
        if (to > from) _ = Task.Run(async () =>
        {
            try { await Supervise(); } catch (Exception e) { _log.LogDebug(e, "pressure supervision failed"); }
        });
    }

    /// <summary>Roles follow the registry: no model → off; a new active model → restart; a model appeared → lazy.</summary>
    internal async Task Reconcile()
    {
        foreach (var r in _roles)
        {
            await r.Lock.WaitAsync();
            var start = false;
            try
            {
                var active = _registry.Active(r.Name);
                if (active is null)
                {
                    if (r.State != RoleState.Off)
                    {
                        r.Generation++;
                        KillProcess(r);
                        r.State = RoleState.Off;
                        r.Model = null;
                        r.Plan = null;
                        r.Message = NoModel();
                        Raise();
                    }
                    else if (r.Message != NoModel())
                    {
                        r.Message = NoModel();
                        Raise();
                    }
                    continue;
                }
                var changed = r.Model is { } current && (current.Name != active.Name || current.File != active.File || current.Sha256 != active.Sha256 && current.Sha256 is not null && active.Sha256 is not null);
                if (r.State == RoleState.Off)
                {
                    r.Model = active;
                    r.State = RoleState.Unloaded;
                    r.Message = null;
                    Raise();
                }
                else if (changed && r.State is RoleState.Ready or RoleState.Loading or RoleState.Backoff)
                {
                    r.Generation++;
                    KillProcess(r);
                    r.Model = active;
                    r.State = RoleState.Unloaded;
                    start = true;
                }
                else if (changed || r.Model is null)
                {
                    r.Model = active;
                    if (r.State == RoleState.Failed) { r.State = RoleState.Unloaded; r.Failures = 0; r.Message = null; }
                    Raise();
                }
            }
            finally { r.Lock.Release(); }
            if (start) await Start(r.Name, manual: false);
        }
    }

    /// <summary>Why a role has no model (an unreadable models.json says so on the status page).</summary>
    private string NoModel() => _registry.ManifestError ?? "مدلی برای این نقش فعال نیست.";

    /// <summary>Lazy load: a call waits for this role.</summary>
    public void EnsureStarted(string role)
    {
        if (!Enabled || !_started) return;
        var r = R(role);
        if (r.State != RoleState.Unloaded) return;
        _ = Task.Run(async () =>
        {
            try { await Start(role, manual: false); }
            catch (Exception e) { _log.LogWarning(e, "lazy start of {Role} failed", role); }
        });
    }

    /// <summary>Administrator: start (or lazy start) a role, or all roles that have a model.</summary>
    public async Task Start(string? role, bool manual = true)
    {
        if (!Enabled) throw ApiException.BadRequest("موتور محلی در raval.json خاموش است (ai.runtime = off).");
        foreach (var r in Pick(role))
        {
            await r.Lock.WaitAsync();
            try
            {
                if (manual) r.Failures = 0;
                if (r.State is RoleState.Ready or RoleState.Loading) continue;
                if (!manual && r.State is RoleState.Stopped or RoleState.Failed or RoleState.Backoff) continue;
                await StartProcess(r);
            }
            finally { r.Lock.Release(); }
        }
    }

    public async Task Stop(string? role)
    {
        foreach (var r in Pick(role))
        {
            await r.Lock.WaitAsync();
            try
            {
                r.Generation++;
                KillProcess(r);
                if (r.State != RoleState.Off)
                {
                    r.State = RoleState.Stopped;
                    r.Message = "به دست مدیر سامانه متوقف شد.";
                }
            }
            finally { r.Lock.Release(); }
            Raise();
        }
    }

    /// <summary>Ends a role's process so its model file can be deleted — not an administrator's stop: the role goes on
    /// with its next model (lazily, or at once through <see cref="EnsureStarted"/>). True when it was serving or loading.</summary>
    public async Task<bool> Release(string role)
    {
        if (!ModelRoles.Valid(role)) throw ApiException.BadRequest("نقش نامعتبر است.");
        var r = R(role);
        bool wasRunning;
        await r.Lock.WaitAsync();
        try
        {
            wasRunning = r.State is RoleState.Ready or RoleState.Loading;
            r.Generation++;
            KillProcess(r);
            if (r.State is RoleState.Ready or RoleState.Loading or RoleState.Backoff)
            {
                r.State = RoleState.Unloaded;
                r.Message = null;
            }
        }
        finally { r.Lock.Release(); }
        Raise();
        return wasRunning;
    }

    public async Task Restart(string? role)
    {
        foreach (var r in Pick(role))
        {
            await r.Lock.WaitAsync();
            try
            {
                r.Generation++;
                KillProcess(r);
                r.Failures = 0;
                if (r.State != RoleState.Off) r.State = RoleState.Unloaded;
                if (_registry.Active(r.Name) is not null) await StartProcess(r);
            }
            finally { r.Lock.Release(); }
        }
    }

    private IEnumerable<Role> Pick(string? role)
    {
        if (role is null) return _roles.Where(r => r.State != RoleState.Off || _registry.Active(r.Name) is not null);
        if (!ModelRoles.Valid(role)) throw ApiException.BadRequest("نقش نامعتبر است.");
        return [R(role)];
    }

    /// <summary>Starts the role's process (caller holds the role lock).</summary>
    private async Task StartProcess(Role r)
    {
        var model = _registry.Active(r.Name);
        if (model is null)
        {
            r.State = RoleState.Off;
            r.Message = NoModel();
            Raise();
            return;
        }
        var s = _settings.Current;
        var others = _roles.Where(o => o != r && o.State is RoleState.Ready or RoleState.Loading).Sum(o => o.Plan?.EstimatedVramMb ?? 0);
        var port = FindPort(ModelRoles.Index(r.Name));
        // free memory read now: a restart or model switch kills the old process just before this, and the resource
        // governor's last sample (every 2 s) would still count that process's weights and KV cache as used
        var plan = LaunchPlanner.Plan(new PlanInput(r.Name, model, _registry.PathOf(model), _profile, _builds,
            new RuntimeOverrides(s.Backend, s.GpuLayers, s.Slots, s.ContextPerSlot, s.Threads, s.ExtraArgs), port, Tokens.New(),
            Math.Max(256, _resources.ReadAvailableRamMb()), others));
        r.Model = model;
        r.Plan = plan;
        if (!plan.Ok)
        {
            r.State = RoleState.Failed;
            r.Message = plan.Error;
            _log.LogWarning("AI runtime {Role}: {Error}", r.Name, plan.Error);
            Raise();
            return;
        }
        KillOrphan(r.Name);
        IHostedProcess process;
        try { process = _host.Start(plan, LogPath(r.Name)); }
        catch (Exception e)
        {
            r.State = RoleState.Failed;
            r.Message = "اجرای llama-server ممکن نشد: " + e.Message;
            _log.LogError(e, "AI runtime {Role} could not start", r.Name);
            Raise();
            return;
        }
        WritePid(r.Name, process.Id, plan.Executable);
        var gen = ++r.Generation;
        r.Process = process;
        r.Port = port;
        r.ApiKey = plan.Args[plan.Args.ToList().IndexOf("--api-key") + 1];
        r.StartedAt = _time.GetUtcNow();
        r.ReadyAt = null;
        r.State = RoleState.Loading;
        r.Message = "در حال بارگذاری مدل";
        r.HealthFailures = 0;
        _log.LogInformation("AI runtime {Role}: starting {Model} ({Backend}, ngl {Ngl}, {Parallel} slots × {Ctx} tokens, {Threads} threads) on port {Port}",
            r.Name, model.Name, plan.Backend, plan.FullOffload ? "all" : plan.GpuLayers.ToString(), plan.Parallel, plan.ContextPerSlot, plan.Threads, port);
        Raise();
        _ = WatchExit(r, process, gen);
        _ = WaitReady(r, process, gen);
        await Task.CompletedTask;
    }

    private OpenAiClient Client(Role r) => new(_http, $"http://127.0.0.1:{r.Port}", r.ApiKey, ProviderFlavor.LlamaCpp);

    private async Task WaitReady(Role r, IHostedProcess process, long gen)
    {
        var client = Client(r);
        var started = _time.GetUtcNow();
        var limit = TimeSpan.FromSeconds(Math.Max(30, _settings.Current.LoadTimeoutSeconds));
        while (!_stopping.IsCancellationRequested && r.Generation == gen && r.State == RoleState.Loading)
        {
            if (process.HasExited) return;
            HealthResult h;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping))
            {
                cts.CancelAfter(TimeSpan.FromSeconds(5));
                try { h = await client.Health(cts.Token); }
                catch (OperationCanceledException) { h = new HealthResult(HealthState.Down, "timeout"); }
            }
            if (h.State == HealthState.Ready)
            {
                await r.Lock.WaitAsync();
                try
                {
                    if (r.Generation != gen || r.State != RoleState.Loading) return;
                    var now = _time.GetUtcNow();
                    r.State = RoleState.Ready;
                    r.ReadyAt = now;
                    r.LoadTime = now - started;
                    r.LastUsed = now;
                    r.LastHealth = now;
                    r.Failures = 0;
                    r.Message = null;
                }
                finally { r.Lock.Release(); }
                _log.LogInformation("AI runtime {Role} ready in {Seconds:0.0}s", r.Name, (_time.GetUtcNow() - started).TotalSeconds);
                Raise();
                return;
            }
            if (_time.GetUtcNow() - started > limit)
            {
                await r.Lock.WaitAsync();
                try
                {
                    if (r.Generation != gen) return;
                    r.Generation++;
                    KillProcess(r);
                    Backoff(r, "بارگذاری مدل بیش از حد طول کشید.");
                }
                finally { r.Lock.Release(); }
                Raise();
                return;
            }
            try { await Task.Delay(TimeSpan.FromMilliseconds(500), _time, _stopping); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task WatchExit(Role r, IHostedProcess process, long gen)
    {
        try { await process.Exited; } catch { }
        await r.Lock.WaitAsync();
        try
        {
            if (r.Generation != gen) return; // stopped or replaced on purpose
            r.LastOutput = process.Tail(20);
            var code = process.ExitCode; // before KillProcess disposes the process (then it is unknown)
            KillProcess(r);
            var reason = r.LastOutput.LastOrDefault(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)) ?? ExitCodeText(code);
            _log.LogWarning("AI runtime {Role} exited unexpectedly: {Reason}", r.Name, reason);
            Backoff(r, "llama-server بسته شد: " + reason);
        }
        finally { r.Lock.Release(); }
        Raise();
    }

    /// <summary>"exit code 3"; Windows status codes also in hex (0xC0000135: a DLL such as CUDA's or Visual C++'s is missing).</summary>
    internal static string ExitCodeText(int? code) => code switch
    {
        null => "کد خروج نامعلوم",
        < 0 => $"کد خروج {code} (0x{code.Value:X8})",
        _ => $"کد خروج {code}",
    };

    /// <summary>Restart later: 1, 2, 4 … 300 seconds; after 8 failures in a row an administrator must act.</summary>
    private void Backoff(Role r, string reason)
    {
        r.Failures++;
        r.Restarts++;
        if (r.Failures >= 8)
        {
            r.State = RoleState.Failed;
            r.Message = reason + " (پس از چند تلاش متوقف شد؛ گزارش llama را ببینید.)";
            return;
        }
        r.State = RoleState.Backoff;
        r.NextRestartAt = _time.GetUtcNow() + TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, r.Failures - 1)));
        r.Message = reason;
    }

    /// <summary>Health checks, restarts after backoff and idle unload.</summary>
    internal async Task Supervise()
    {
        var s = _settings.Current;
        var pressure = _resources.Pressure;
        foreach (var r in _roles)
        {
            var now = _time.GetUtcNow();
            switch (r.State)
            {
                case RoleState.Backoff when now >= r.NextRestartAt:
                    await r.Lock.WaitAsync();
                    try { if (r.State == RoleState.Backoff) await StartProcess(r); }
                    finally { r.Lock.Release(); }
                    break;
                case RoleState.Ready:
                {
                    var idle = now - r.LastUsed;
                    var unload = Volatile.Read(ref r.InFlight) <= 0 && (
                        (pressure == Pressure.Critical && idle >= TimeSpan.FromSeconds(30))
                        || (s.IdleUnloadMinutes > 0 && idle >= TimeSpan.FromMinutes(s.IdleUnloadMinutes) && (!s.UnloadIdleOnlyUnderPressure || pressure >= Pressure.High)));
                    if (unload)
                    {
                        await r.Lock.WaitAsync();
                        try
                        {
                            if (r.State != RoleState.Ready || Volatile.Read(ref r.InFlight) > 0) break;
                            r.Generation++;
                            KillProcess(r);
                            r.State = RoleState.Unloaded;
                            r.Message = pressure >= Pressure.High ? "برای آزاد شدن حافظه از حافظه خارج شد." : "به دلیل بی‌کاری از حافظه خارج شد.";
                            _log.LogInformation("AI runtime {Role} unloaded (idle {Minutes:0} min, pressure {Pressure})", r.Name, idle.TotalMinutes, pressure);
                        }
                        finally { r.Lock.Release(); }
                        Raise();
                        break;
                    }
                    if (now - r.LastHealth < TimeSpan.FromSeconds(10)) break;
                    r.LastHealth = now;
                    var gen = r.Generation;
                    HealthResult h;
                    using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                    {
                        try { h = await Client(r).Health(cts.Token); }
                        catch (OperationCanceledException) { h = new HealthResult(HealthState.Down, "timeout"); }
                    }
                    if (h.State != HealthState.Down) { r.HealthFailures = 0; break; }
                    // a busy model can be slow to answer /health: three misses in a row before a restart
                    if (++r.HealthFailures < 3 || Volatile.Read(ref r.InFlight) > 0 && r.HealthFailures < 6) break;
                    await r.Lock.WaitAsync();
                    try
                    {
                        if (r.Generation != gen || r.State != RoleState.Ready) break;
                        _log.LogWarning("AI runtime {Role} does not answer health checks; restarting", r.Name);
                        r.Generation++;
                        KillProcess(r);
                        Backoff(r, "مدل به بررسی سلامت پاسخ نداد.");
                    }
                    finally { r.Lock.Release(); }
                    Raise();
                    break;
                }
            }
        }
    }

    private void KillProcess(Role r)
    {
        var p = r.Process;
        r.Process = null;
        if (p is null) return;
        try
        {
            p.Kill();
            p.Exited.Wait(TimeSpan.FromSeconds(5));
        }
        catch { /* gone */ }
        finally
        {
            try { p.Dispose(); } catch { }
            try { File.Delete(PidPath(r.Name)); } catch { }
        }
    }

    // ------------------------------------------------------------------------------------------------ ports, pid files

    private int FindPort(int roleIndex)
    {
        for (var k = 0; k < 20; k++)
        {
            var port = _options.Ai.BasePort + k * 10 + roleIndex;
            if (PortFree(port)) return port;
        }
        throw new InvalidOperationException("no free port for llama-server");
    }

    private static bool PortFree(int port)
    {
        try
        {
            var l = new TcpListener(IPAddress.Loopback, port);
            l.Start();
            l.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    private void WritePid(string role, int pid, string exe)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PidPath(role))!);
            File.WriteAllText(PidPath(role), $"{pid}\n{exe}");
        }
        catch (Exception e) { _log.LogDebug(e, "pid file not written"); }
    }

    private void KillOrphan(string role)
    {
        var path = PidPath(role);
        if (!File.Exists(path)) return;
        try
        {
            var lines = File.ReadAllLines(path);
            if (lines.Length > 0 && int.TryParse(lines[0], out var pid))
            {
                using var p = System.Diagnostics.Process.GetProcessById(pid);
                if (!p.HasExited && p.ProcessName.Contains("llama-server", StringComparison.OrdinalIgnoreCase))
                {
                    _log.LogWarning("killing leftover llama-server {Pid} of role {Role}", pid, role);
                    p.Kill(true);
                }
            }
        }
        catch { /* no such process */ }
        try { File.Delete(path); } catch { }
    }

    private void CleanupOrphans()
    {
        foreach (var role in ModelRoles.All) KillOrphan(role);
    }

    // ------------------------------------------------------------------------------------------------ admin view

    public RuntimeSnapshot Snapshot() => new(Enabled, LlamaDir, _builds, _roles.Select(r =>
    {
        var p = r.Plan;
        var process = r.Process;
        IReadOnlyList<string> output = process?.Tail(15) ?? r.LastOutput;
        return new RuntimeRoleSnapshot(r.Name, r.State.ToString().ToLowerInvariant(), r.Message, r.Model?.Name, r.Model?.Title, p?.Backend,
            r.State is RoleState.Ready or RoleState.Loading ? r.Port : null, process?.Id, p?.GpuLayers, p?.FullOffload ?? false, p?.Threads,
            p?.Parallel ?? PlannedParallel(r.Name), p?.ContextPerSlot, r.StartedAt, r.ReadyAt, r.State == RoleState.Ready ? r.LastUsed : null,
            Math.Max(0, Volatile.Read(ref r.InFlight)), r.Restarts, r.LoadTime?.TotalSeconds is { } ls ? Math.Round(ls, 1) : null,
            p?.EstimatedRamMb, p?.EstimatedVramMb, p?.Warnings ?? [], p is { Ok: true } ? p.Display() : null, output);
    }).ToList());

    public IReadOnlyList<string> Log(string role, int lines)
    {
        if (!ModelRoles.Valid(role)) throw ApiException.BadRequest("نقش نامعتبر است.");
        return RollingLog.ReadTail(LogPath(role), Math.Clamp(lines, 1, 2000));
    }
}
