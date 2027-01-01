using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Raval.App;
using Raval.Core.Ai;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Settings;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Runtime;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Modules.Ai;

/// <summary>Named HTTP clients of the AI module: no proxy (bundled runtime and in-house servers) and the
/// machine's proxy (providers marked "use proxy"). No client timeout: deadlines come from the scheduler.</summary>
public static class AiHttp
{
    /// <summary>The bundled runtime, which the server starts on 127.0.0.1 itself (never a host the database names).</summary>
    public const string Local = "raval-ai";
    /// <summary>A provider the settings name, called directly: guarded by OutboundGuard.</summary>
    public const string Direct = "raval-ai-direct";
    /// <summary>A provider the settings name, called through the machine's proxy: guarded by OutboundGuard.</summary>
    public const string Proxied = "raval-ai-proxy";
}

public sealed record ChatInputMessage(string Role, string Content);

public sealed record ChatInput(List<ChatInputMessage> Messages, string? Capability = null, double? Temperature = null, int? MaxTokens = null);

/// <summary>
/// The AI platform (docs/spec/MODULES.md §3): providers (bundled llama.cpp runtime and OpenAI-compatible servers),
/// the scheduler, usage and quotas, the general assistant and the administration API. Registers
/// <see cref="IAiGateway"/>, which replaces the core's NullAiGateway.
/// </summary>
public sealed class AiModule : IModule
{
    public int Order => 60;
    public string Name => "ai";

    public void ConfigureServices(IServiceCollection services, RavalOptions options)
    {
        services.AddHttpClient(AiHttp.Local, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 256,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
            });
        services.TryAddSingleton(_ => new Raval.Core.Security.OutboundGuard(options));
        services.AddHttpClient(AiHttp.Direct, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                UseProxy = false,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                MaxConnectionsPerServer = 256,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectCallback = sp.GetRequiredService<Raval.Core.Security.OutboundGuard>().ConnectCallback,
            });
        services.AddHttpClient(AiHttp.Proxied, c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(sp => new SocketsHttpHandler
            {
                UseProxy = true,
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                ConnectCallback = sp.GetRequiredService<Raval.Core.Security.OutboundGuard>().ConnectCallback,
            });

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<AiSettingsCache>();
        services.AddSingleton<IAiResources, GovernorResources>();
        services.AddSingleton(sp => new ModelRegistry(options, sp.GetRequiredService<ILogger<ModelRegistry>>(), sp.GetRequiredService<HardwareProfile>().ModelTier));
        services.AddSingleton<ILlamaProcessHost, LlamaProcessHost>();
        services.AddSingleton<LlamaRuntime>();
        services.AddHostedService(sp => sp.GetRequiredService<LlamaRuntime>());
        services.AddSingleton<ProviderStore>();
        services.AddSingleton<GoogleAdmin>();
        services.AddSingleton(sp => new ProviderRouter(sp.GetRequiredService<ProviderStore>(), sp.GetRequiredService<LlamaRuntime>(), sp.GetRequiredService<AiSettingsCache>(),
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<Raval.Core.Data.Db>(), sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<ProviderRouter>>())
        {
            WaitsForProbe = options.Web.Enabled,
        });
        services.AddSingleton<AiMetrics>();
        services.AddSingleton<AiExecutor>();
        services.AddSingleton(sp =>
        {
            var scheduler = new AiScheduler(sp.GetRequiredService<AiExecutor>(), sp.GetRequiredService<IAiResources>(), sp.GetRequiredService<AiMetrics>(),
                sp.GetRequiredService<TimeProvider>(), sp.GetRequiredService<ILogger<AiScheduler>>());
            Wire(scheduler, sp.GetRequiredService<ProviderRouter>(), sp.GetRequiredService<AiSettingsCache>());
            return scheduler;
        });
        services.AddSingleton<AiUsageRecorder>();
        services.AddHostedService(sp => sp.GetRequiredService<AiUsageRecorder>());
        services.AddSingleton<AiQuota>();
        services.AddSingleton<AiPrompts>();
        services.AddSingleton<IAiGateway, AiGateway>();
        services.AddHostedService<AiBackground>();
        if (options.Web.Enabled)
        {
            services.AddSingleton<Raval.App.Web.IWebCache, AiWebCache>();
            services.AddSingleton<Raval.App.Web.IWebFlush>(sp => sp.GetRequiredService<AiUsageRecorder>());
        }
    }

    /// <summary>Router targets and settings flow into the scheduler as they change. The scheduler reads each change under
    /// its lock as it applies it, so of changes handed over at the same time the newest stays; listening starts before
    /// the first hand-over, so a change made meanwhile is not missed.</summary>
    internal static void Wire(AiScheduler scheduler, ProviderRouter router, AiSettingsCache settings)
    {
        settings.Changed += () => scheduler.SetPolicy(() => SchedulerPolicy.From(settings.Current));
        router.Changed += () => scheduler.SetTargets(() => router.Specs);
        scheduler.SetPolicy(() => SchedulerPolicy.From(settings.Current));
        scheduler.SetTargets(() => router.Specs);
    }

    public void MapEndpoints(IEndpointRouteBuilder api)
    {
        var g = api.Group("/ai", "ai");

        // what the person's screens need: is AI on, which capabilities answer, how much of today's quota is left
        g.MapGet("/status", async (UserContext who, IAiGateway ai, AiSettingsCache settings, AiQuota quota, CancellationToken ct) =>
        {
            var s = settings.Current;
            var status = ai.Status();
            long? used = null;
            try { used = await quota.Used(who.Id, ct); } catch (Exception) when (!ct.IsCancellationRequested) { }
            return Results.Ok(new
            {
                status.Enabled, status.Capabilities, status.Queued, status.Running, status.Pressure,
                features = AiSettings.KnownFeatures.ToDictionary(f => f.Key, f => s.FeatureEnabled(f.Key)),
                quota = new { daily = s.DailyTokenQuota, used },
                assistant = new { enabled = s.FeatureEnabled("assistant") && ai.IsAvailable(AiCapability.Chat), maxTokens = s.AssistantMaxTokens, maxInputChars = s.AssistantMaxInputChars },
            });
        });

        // the general assistant: streamed answer (SSE) with queue position while waiting
        g.MapPost("/chat", async (HttpContext http, ChatInput input, UserContext who, IAiGateway ai, AiSettingsCache settings, AiPrompts prompts,
            SettingsService settingsService, CancellationToken ct) =>
        {
            var user = who.Require();
            var s = settings.Current;
            var messages = ValidateChat(input, s);
            var org = (await settingsService.Get<GeneralSettings>(ct)).OrgName;
            var now = DateTime.UtcNow;
            var system = await prompts.Render(AiPrompts.Assistant.Key, new Dictionary<string, string?>
            {
                ["org"] = org,
                ["today"] = $"{Jalali.WeekDayNames[(int)Jalali.ToTehran(now).DayOfWeek]} {Jalali.Format(now, persianDigits: true)}",
                ["user"] = user.DisplayName,
            }, ct: ct);
            var request = new ChatRequest
            {
                Messages = [ChatMessage.System(system), .. messages],
                Temperature = Math.Clamp(input.Temperature ?? 0.3, 0, 1.5),
                MaxTokens = Math.Clamp(input.MaxTokens ?? s.AssistantMaxTokens, 16, Math.Max(16, s.AssistantMaxTokens)),
                Capability = input.Capability == "chatLarge" ? AiCapability.ChatLarge : AiCapability.Chat,
            };
            await AiSse.Write(http, ai.ChatStream(request, new AiCaller(user.Id, "assistant", AiPriority.Interactive), ct), ct);
            return Results.Empty;
        });

        AiAdminEndpoints.Map(g);
    }

    internal static List<ChatMessage> ValidateChat(ChatInput input, AiSettings s)
    {
        if (input.Messages is not { Count: > 0 }) throw ApiException.BadRequest("پیامی نوشته نشده است.");
        if (input.Messages.Count > 80) throw ApiException.BadRequest("گفتگو بیش از حد طولانی است؛ گفتگوی تازه‌ای شروع کنید.");
        if (input.Messages.Any(m => m.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(m.Content)))
            throw ApiException.BadRequest("پیام‌ها باید از کاربر یا دستیار و غیرخالی باشند.");
        if (input.Messages[^1].Role != "user") throw ApiException.BadRequest("آخرین پیام باید پرسش کاربر باشد.");
        var messages = input.Messages.Select(m => new ChatMessage(m.Role, m.Content.Trim())).ToList();
        // the oldest turns go first when the conversation is longer than allowed
        while (messages.Sum(m => m.Content.Length) > Math.Max(500, s.AssistantMaxInputChars) && messages.Count > 1) messages.RemoveAt(0);
        if (messages[0].Content.Length > Math.Max(500, s.AssistantMaxInputChars))
            throw ApiException.BadRequest("متن پرسش بیش از حد طولانی است.");
        if (messages[0].Role == "assistant") messages.RemoveAt(0);
        return messages;
    }
}

/// <summary>The AI settings and the providers in the web edition: read before the first request is answered, and again when
/// another process changed them (<see cref="AiBackground"/> looks every few seconds, but only while the process runs).</summary>
internal sealed class AiWebCache(AiSettingsCache settings, ProviderRouter router) : Raval.App.Web.IWebCache
{
    public async Task Refresh(string? kind, CancellationToken ct)
    {
        if (kind is null or "settings") await settings.Refresh(ct);
        if (kind is null or "settings" or "ai") await router.Reload(ct);
    }
}

/// <summary>Every second: settings, memory pressure, provider changes (every 10 s) and the scheduler's tick.</summary>
internal sealed class AiBackground(AiSettingsCache settings, IAiResources resources, ProviderRouter router, AiScheduler scheduler, ILogger<AiBackground> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var n = 0;
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await settings.Refresh(stop);
                await resources.Refresh(stop);
                if (n++ % 10 == 0) await router.Reload(stop);
                scheduler.Tick();
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogDebug(e, "AI background tick failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(1), stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    public override async Task StopAsync(CancellationToken ct)
    {
        scheduler.Dispose();
        await base.StopAsync(ct);
    }
}
