using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Ai.Providers;

/// <summary>Model names a provider serves per capability (empty = not served by it).</summary>
public sealed record ProviderModels(string? Chat = null, string? ChatLarge = null, string? Embed = null, string? Rerank = null)
{
    public string? For(string role) => role switch
    {
        "chat" => Chat,
        "chatLarge" => ChatLarge,
        "embed" => Embed,
        "rerank" => Rerank,
        _ => null,
    };
}

/// <summary>Provider options (ai.providers.settings).</summary>
public sealed record ProviderOptions(
    /// <summary>Outside the bank's network (cloud): used only when allowed; personal identifiers are masked.</summary>
    bool External = false,
    /// <summary>Use the machine's HTTP proxy (never for the bundled runtime).</summary>
    bool UseProxy = false,
    /// <summary>Context window per call, when known (the gateway shortens longer prompts).</summary>
    int ContextTokens = 0,
    /// <summary>auto | on | off: structured output with response_format, or as instructions only.</summary>
    string JsonSchema = "auto");

public sealed record ProviderInput(
    string Name,
    string? BaseUrl,
    string? ApiKey,
    ProviderModels? Models,
    bool Enabled = true,
    int Priority = 10,
    int MaxConcurrency = 4,
    ProviderOptions? Options = null);

/// <summary>A provider as the router uses it (key decrypted).</summary>
public sealed record ProviderConfig(
    Guid Id, string Name, string Kind, string? BaseUrl, string? ApiKey, ProviderModels Models, bool Enabled,
    int Priority, int MaxConcurrency, ProviderOptions Options, DateTime CreatedAt, DateTime UpdatedAt)
{
    public bool IsManaged => Kind == ProviderStore.Managed;
}

/// <summary>ai.providers: the bundled runtime ("managed", one fixed row) and OpenAI-compatible servers ("openai") with
/// their API keys encrypted by <see cref="SecretProtector"/>.</summary>
internal sealed class ProviderStore(Db db, IServiceProvider services)
{
    public const string Managed = "managed";
    public const string OpenAi = "openai";
    public static readonly Guid ManagedId = new("00000000-0000-0000-0035-000000000001");

    private SecretProtector? Protector => services.GetService<SecretProtector>();

    private sealed class Row
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public string Kind { get; set; } = "";
        public string? BaseUrl { get; set; }
        public string? ApiKey { get; set; }
        public JsonNode? Models { get; set; }
        public bool Enabled { get; set; }
        public int Priority { get; set; }
        public int MaxConcurrency { get; set; }
        public JsonNode? Settings { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    public async Task<List<ProviderConfig>> List(CancellationToken ct = default)
    {
        var rows = await db.Query<Row>("""
            select id, name, kind, base_url, api_key, models, enabled, priority, max_concurrency, settings, created_at, updated_at
            from ai.providers order by priority, name
            """, ct: ct);
        return rows.Select(ToConfig).ToList();
    }

    public async Task<ProviderConfig?> Get(Guid id, CancellationToken ct = default)
    {
        var row = await db.One<Row>("""
            select id, name, kind, base_url, api_key, models, enabled, priority, max_concurrency, settings, created_at, updated_at
            from ai.providers where id = @id
            """, new { id }, ct);
        return row is null ? null : ToConfig(row);
    }

    private ProviderConfig ToConfig(Row r)
    {
        string? key = null;
        if (!string.IsNullOrEmpty(r.ApiKey))
        {
            if (r.ApiKey.StartsWith("v1:", StringComparison.Ordinal))
                try { key = Protector?.Unprotect(r.ApiKey); } catch { key = null; }
            else key = r.ApiKey;
        }
        ProviderModels models;
        ProviderOptions options;
        try { models = r.Models?.Deserialize<ProviderModels>(Json.Options) ?? new(); } catch { models = new(); }
        try { options = r.Settings?.Deserialize<ProviderOptions>(Json.Options) ?? new(); } catch { options = new(); }
        return new ProviderConfig(r.Id, r.Name, r.Kind, r.BaseUrl, key, models, r.Enabled, r.Priority, r.MaxConcurrency, options, r.CreatedAt, r.UpdatedAt);
    }

    /// <summary>Validates an input; <paramref name="current"/> is the stored provider on update.</summary>
    public static void Validate(ProviderInput input, ProviderConfig? current)
    {
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(input.Name) || input.Name.Length > 100) errors["name"] = ["نام لازم است (حداکثر ۱۰۰ نویسه)."];
        if (current?.IsManaged != true)
        {
            try { OpenAiClient.NormalizeRoot(input.BaseUrl ?? ""); }
            catch (ProviderException e) { errors["baseUrl"] = [e.Message]; }
            var m = input.Models ?? new();
            if (string.IsNullOrWhiteSpace(m.Chat) && string.IsNullOrWhiteSpace(m.ChatLarge) && string.IsNullOrWhiteSpace(m.Embed) && string.IsNullOrWhiteSpace(m.Rerank))
                errors["models"] = ["دست‌کم نام یک مدل (گفتگو، گفتگوی بزرگ، embedding یا rerank) لازم است."];
        }
        if (input.MaxConcurrency is < 1 or > 256) errors["maxConcurrency"] = ["هم‌زمانی باید بین ۱ و ۲۵۶ باشد."];
        if (input.Priority is < -1000 or > 1000) errors["priority"] = ["ترتیب باید بین ۱۰۰۰- و ۱۰۰۰ باشد."];
        if (input.Options is { ContextTokens: < 0 or > 10_000_000 }) errors["options.contextTokens"] = ["طول متن نامعتبر است."];
        if (input.Options is { } o && o.JsonSchema is not ("auto" or "on" or "off")) errors["options.jsonSchema"] = ["مقدار باید auto، on یا off باشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }

    /// <summary>A host outside private, loopback and single-label/intranet names counts as external.</summary>
    public static bool LooksExternal(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var u)) return false;
        var host = u.IdnHost;
        if (u.IsLoopback || !host.Contains('.')) return false;
        if (host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".lan", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".intranet", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".corp", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".bank", StringComparison.OrdinalIgnoreCase))
            return false;
        if (IPAddress.TryParse(host, out var ip))
        {
            var b = ip.MapToIPv4().GetAddressBytes();
            if (b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254)) return false;
            if (ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal) return false;
        }
        return true;
    }

    private string? Protect(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var p = Protector ?? throw ApiException.BadRequest("کلید اصلی رمزنگاری (security.masterKey) پیکربندی نشده است؛ کلید API ذخیره نمی‌شود.");
        return p.Protect(key.Trim());
    }

    public async Task<Guid> Create(ProviderInput input, Guid? by, CancellationToken ct = default)
    {
        Validate(input, null);
        var id = Guid.CreateVersion7();
        var options = input.Options ?? new ProviderOptions(External: LooksExternal(input.BaseUrl));
        await db.Exec("""
            insert into ai.providers (id, name, kind, base_url, api_key, models, enabled, priority, max_concurrency, settings, created_by, updated_by)
            values (@id, @name, @kind, @url, @key, @models, @enabled, @priority, @max, @settings, @by, @by)
            """, new
        {
            id, name = input.Name.Trim(), kind = OpenAi, url = input.BaseUrl!.Trim(), key = Protect(input.ApiKey),
            models = Jsonb.From(Clean(input.Models)), enabled = input.Enabled, priority = input.Priority, max = input.MaxConcurrency,
            settings = Jsonb.From(options), by,
        }, ct);
        return id;
    }

    public async Task Update(Guid id, ProviderInput input, Guid? by, CancellationToken ct = default)
    {
        var current = await Get(id, ct) ?? throw ApiException.NotFound("سرویس مدل پیدا نشد.");
        Validate(input, current);
        if (current.IsManaged)
        {
            // the bundled runtime: only name, order, switch and options; address and models come from the runtime
            await db.Exec("""
                update ai.providers set name = @name, enabled = @enabled, priority = @priority, settings = @settings, updated_at = now(), updated_by = @by
                where id = @id
                """, new { id, name = input.Name.Trim(), enabled = input.Enabled, priority = input.Priority, settings = Jsonb.From((input.Options ?? new()) with { External = false, UseProxy = false }), by }, ct);
            return;
        }
        // the key: masked value or empty keeps the stored key; "-" clears it
        var key = input.ApiKey switch
        {
            null or "" or SettingsService.Mask => (string?)null,
            "-" => "",
            _ => Protect(input.ApiKey),
        };
        await db.Exec("""
            update ai.providers set name = @name, base_url = @url, api_key = case when @key::text is null then api_key when @key = '' then null else @key end,
              models = @models, enabled = @enabled, priority = @priority, max_concurrency = @max, settings = @settings, updated_at = now(), updated_by = @by
            where id = @id
            """, new
        {
            id, name = input.Name.Trim(), url = input.BaseUrl!.Trim(), key, models = Jsonb.From(Clean(input.Models)), enabled = input.Enabled,
            priority = input.Priority, max = input.MaxConcurrency, settings = Jsonb.From(input.Options ?? new ProviderOptions(LooksExternal(input.BaseUrl))), by,
        }, ct);
    }

    public async Task Delete(Guid id, CancellationToken ct = default)
    {
        if (id == ManagedId) throw ApiException.BadRequest("موتور محلی حذف نمی‌شود؛ می‌توانید آن را غیرفعال کنید.");
        var n = await db.Exec("delete from ai.providers where id = @id", new { id }, ct);
        if (n == 0) throw ApiException.NotFound("سرویس مدل پیدا نشد.");
    }

    private static ProviderModels Clean(ProviderModels? m) => new(
        string.IsNullOrWhiteSpace(m?.Chat) ? null : m.Chat.Trim(),
        string.IsNullOrWhiteSpace(m?.ChatLarge) ? null : m.ChatLarge.Trim(),
        string.IsNullOrWhiteSpace(m?.Embed) ? null : m.Embed.Trim(),
        string.IsNullOrWhiteSpace(m?.Rerank) ? null : m.Rerank.Trim());

    /// <summary>Provider as the admin page sees it (key masked).</summary>
    public static object ForClient(ProviderConfig p) => new
    {
        p.Id, p.Name, p.Kind, p.BaseUrl, apiKey = string.IsNullOrEmpty(p.ApiKey) ? null : SettingsService.Mask, p.Models, p.Enabled,
        p.Priority, p.MaxConcurrency, options = p.Options, p.CreatedAt, p.UpdatedAt, managed = p.IsManaged,
    };
}
