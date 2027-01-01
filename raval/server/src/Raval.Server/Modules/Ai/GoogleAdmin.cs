using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Modules.Ai.Providers;
using Raval.Modules.Ai.Scheduling;

namespace Raval.Modules.Ai;

/// <summary>What the connection page of Google AI Studio sends.</summary>
/// <param name="ApiKey">the key (empty or the mask: the stored one)</param>
/// <param name="Models">chat models in the order they are asked</param>
/// <param name="Large">a stronger model for the assistant's «دقیق» mode (none: the chat models answer there too)</param>
/// <param name="Embed">the model of the documents' semantic search (none: search by words only)</param>
public sealed record GoogleInput(string? ApiKey, List<string>? Models, string? Large, string? Embed, bool Enabled = true);

/// <summary>
/// The connection to Google AI Studio as one thing on the administration page: a key and a list of models, kept as a provider
/// like any other (<see cref="GoogleApi"/>). Saving it also allows services outside the organisation's network
/// (<see cref="AiSettings.AllowExternalProviders"/>), without which the provider would never be asked; personal identifiers
/// stay masked for it (<see cref="AiSettings.SensitiveData"/>).
/// </summary>
internal sealed class GoogleAdmin(ProviderStore store, ProviderRouter router, AiScheduler scheduler, AiSettingsCache current, SettingsService settings,
    AuditService audit, Db db, TimeProvider time)
{
    public const string ProviderName = "Google AI Studio";
    private const int LongestKey = 400;

    public static void Map(RouteGroupBuilder admin)
    {
        admin.MapGet("/google", async (GoogleAdmin google, CancellationToken ct) => Results.Ok(await google.View(ct)));
        admin.MapPut("/google", async (GoogleInput input, UserContext who, GoogleAdmin google, CancellationToken ct) =>
        {
            await google.Save(input, who, ct);
            return Results.Ok(await google.View(ct));
        });
        // asks Google with what is on the page, saved or not: each chat model once, the embedding model once
        admin.MapPost("/google/test", async (GoogleInput input, UserContext who, GoogleAdmin google, AuditService audit, CancellationToken ct) =>
        {
            var (config, stored) = await google.Config(input, ct);
            await audit.Write(who, "ai.provider_tested", "ai_provider", config.Id == Guid.Empty ? null : config.Id.ToString(), new { config.BaseUrl, storedKey = stored }, ct: ct);
            return Results.Ok(await google.Test(config, ct));
        });
    }

    private async Task<ProviderConfig?> Stored(CancellationToken ct) => (await store.List(ct)).FirstOrDefault(GoogleApi.Is);

    private async Task<object> View(CancellationToken ct)
    {
        var p = await Stored(ct);
        var s = current.Current;
        var now = time.GetUtcNow();
        return new
        {
            provider = p is null ? null : new
            {
                p.Id, p.Name, p.Enabled, apiKey = string.IsNullOrEmpty(p.ApiKey) ? null : SettingsService.Mask,
                models = ProviderRouter.ModelsOf(p, Runtime.ModelRoles.Chat), large = p.Models.ChatLarge, embed = p.Models.Embed, p.UpdatedAt,
            },
            aiEnabled = s.Enabled,
            allowed = s.AllowExternalProviders,
            masked = s.SensitiveData != "none",
            known = GoogleApi.Known,
            defaults = new { models = GoogleApi.DefaultChat, embed = GoogleApi.DefaultEmbed },
            maxModels = GoogleApi.MaxModels,
            resetAt = GoogleApi.NextReset(now).UtcDateTime,
            targets = p is null ? [] : router.Specs.Where(t => t.ProviderId == p.Id.ToString()).Select(t =>
            {
                var b = router.Breaker(t.Id);
                var rests = b.State == BreakerState.Open;
                return new
                {
                    t.Role, t.Model, state = rests ? b.RestMessage is null ? "failing" : "resting" : "ready",
                    until = rests ? now.UtcDateTime.AddSeconds(b.RetryInSeconds) : (DateTime?)null, lastError = rests ? b.LastError : null,
                };
            }).ToList(),
        };
    }

    /// <summary>The provider the page describes, with the stored key when it was left as it is (and whether it was).</summary>
    private async Task<(ProviderConfig Config, bool StoredKey)> Config(GoogleInput input, CancellationToken ct)
    {
        var stored = await Stored(ct);
        var body = Provider(input, stored);
        ProviderStore.Validate(body, stored);
        var key = ProviderStore.KeyFor(body, stored);
        var now = time.GetUtcNow().UtcDateTime;
        return (new ProviderConfig(stored?.Id ?? Guid.Empty, body.Name, ProviderStore.OpenAi, body.BaseUrl, key, body.Models!, true, body.Priority,
            body.MaxConcurrency, body.Options!, now, now), key == stored?.ApiKey);
    }

    private static ProviderInput Provider(GoogleInput input, ProviderConfig? stored)
    {
        var models = (input.Models ?? []).Select(m => GoogleApi.Name(m ?? "")).Where(m => m.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        var key = input.ApiKey?.Trim();
        var errors = new Dictionary<string, string[]>();
        if (key is null or "" or SettingsService.Mask)
        {
            key = null;
            if (string.IsNullOrEmpty(stored?.ApiKey)) errors["apiKey"] = ["کلید API را از Google AI Studio بگذارید."];
        }
        else if (key.Length > LongestKey || key.Any(c => c is <= ' ' or > '~')) errors["apiKey"] = ["این متن کلید API نیست؛ کلید فقط حرف‌های لاتین، رقم و نشانه دارد و فاصله ندارد. آن را دوباره از Google AI Studio کپی کنید."];
        if (models.Count == 0) errors["models"] = ["دست‌کم یک مدل گفتگو انتخاب کنید."];
        if (models.Count > GoogleApi.MaxModels) errors["models"] = [$"حداکثر {GoogleApi.MaxModels} مدل گفتگو می‌توان گذاشت."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        return new ProviderInput(
            string.IsNullOrWhiteSpace(stored?.Name) ? ProviderName : stored.Name, stored?.BaseUrl ?? GoogleApi.BaseUrl, key,
            new ProviderModels(models[0], input.Large, input.Embed), input.Enabled, stored?.Priority ?? 10, stored?.MaxConcurrency ?? 4,
            (stored?.Options ?? new()) with { External = true, Service = GoogleApi.Service, ChatFallbacks = models[1..] });
    }

    private async Task Save(GoogleInput input, UserContext who, CancellationToken ct)
    {
        var stored = await Stored(ct);
        var body = Provider(input, stored);
        var details = new { body.Name, body.BaseUrl, apiKey = body.ApiKey is null ? null : "(changed)", body.Models, body.Enabled, body.Options };
        await db.Tx(async (_, tx) =>
        {
            if (stored is null)
            {
                var id = await store.Create(body, who.Id, ct);
                await audit.Write(who, "ai.provider_created", "ai_provider", id.ToString(), details, tx: tx, ct: ct);
            }
            else
            {
                await store.Update(stored.Id, body, who.Id, ct);
                await audit.Write(who, "ai.provider_changed", "ai_provider", stored.Id.ToString(), details, tx: tx, ct: ct);
            }
            if (!input.Enabled) return;
            var saved = await settings.Update<AiSettings>(s =>
            {
                s.Enabled = true;
                s.AllowExternalProviders = true;
            }, who.Id, ct);
            if (saved.Version is not null)
                await audit.Write(who, "settings.changed", "settings", "ai", new { version = saved.Version, changes = saved.Changes }, tx: tx, ct: ct);
        }, ct);
        await current.Refresh(ct);
        await router.Reload(ct);
        foreach (var t in router.Specs.Where(t => t.ProviderId == stored?.Id.ToString())) router.Breaker(t.Id).Reset();
        scheduler.Pump();
    }

    /// <summary>
    /// Lists the key's models, then asks each configured one (at once: a page waits for the answer). A key Google does not take is
    /// told once, not once per model. <c>taken</c>: the key is worth keeping — a chat model answered, or would but for something that
    /// passes. Google lists its models for every key there is, also for one whose every question it refuses (a project still to be
    /// verified, no credit left): such a key must not take the place of one that works.
    /// </summary>
    private async Task<object> Test(ProviderConfig p, CancellationToken ct)
    {
        var client = router.ClientFor(p)!;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(ConnectionTest.Limit);
        var caps = new ProviderCaps();
        List<string> available = [];
        var account = await ConnectionTest.Run("models", null, async () =>
        {
            available = await client.Models(cts.Token);
            return null;
        }, ct);
        if (!account.Ok) return new { ok = false, taken = false, checks = new[] { account }, available };
        var checks = await Task.WhenAll(ConnectionTest.Of(p).Select(c => ConnectionTest.Run(c.Name, c.Model, () => ConnectionTest.Ask(client, c.Name, c.Model, caps, cts.Token), ct)));
        return new
        {
            ok = checks.All(c => c.Ok), taken = checks.Any(c => c.Name == Runtime.ModelRoles.Chat && (c.Ok || c.Passes)),
            checks = checks.Prepend(account), available = available.Where(IsChat).ToList(),
        };
    }

    /// <summary>A model that answers in text (the list also has those that make pictures, speech, vectors …).</summary>
    private static bool IsChat(string id) =>
        id.StartsWith("gemini-", StringComparison.Ordinal)
        && !new[] { "image", "tts", "live", "audio", "embedding", "transcribe", "translate", "robotics", "computer-use", "banana" }.Any(x => id.Contains(x, StringComparison.Ordinal));
}
