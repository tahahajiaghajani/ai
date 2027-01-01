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
    string JsonSchema = "auto",
    /// <summary>A service that needs more than the OpenAI protocol: "google" (Google AI Studio, <see cref="GoogleApi"/>); null
    /// for any other server.</summary>
    string? Service = null,
    /// <summary>Chat models asked in turn when the one before them fails or rests (each has a circuit breaker of its own).</summary>
    IReadOnlyList<string>? ChatFallbacks = null);

public sealed record ProviderInput(
    string Name,
    string? BaseUrl,
    string? ApiKey,
    ProviderModels? Models,
    bool Enabled = true,
    int Priority = 10,
    int MaxConcurrency = 4,
    ProviderOptions? Options = null,
    /// <summary>The administrator confirmed that an address which looks public is inside the bank's network.</summary>
    bool ConfirmInternal = false);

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
        if (input.Options is { Service: not (null or GoogleApi.Service) }) errors["options.service"] = ["سرویس ناشناخته است."];
        if (input.Options?.ChatFallbacks is { } chain && (chain.Count >= GoogleApi.MaxModels || chain.Any(x => x is { Length: > 200 })))
            errors["options.chatFallbacks"] = [$"حداکثر {GoogleApi.MaxModels} مدل گفتگو می‌توان گذاشت."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }

    /// <summary>Names that never resolve on the internet (single-label names count too); ".bank" is a public TLD.</summary>
    private static readonly string[] IntranetSuffixes = [".local", ".lan", ".internal", ".intranet", ".corp", ".home.arpa", ".localhost"];

    /// <summary>A host outside private, loopback, link-local and single-label/intranet names counts as external (IPv4
    /// and IPv6 literals by their address range). Mirrored in web/src/modules/ai/admin/network.ts.</summary>
    public static bool LooksExternal(string? baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var u)) return false;
        if (u.IsLoopback) return false;
        if (u.HostNameType is UriHostNameType.IPv4 or UriHostNameType.IPv6 && IPAddress.TryParse(u.DnsSafeHost, out var ip))
            return !IsPrivate(ip);
        var host = u.IdnHost.TrimEnd('.');
        if (!host.Contains('.')) return false;
        return !IntranetSuffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254)
                || (b[0] == 100 && b[1] is >= 64 and <= 127); // shared address space (RFC 6598), never routed on the internet
        }
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
    }

    /// <summary>
    /// The options a provider is stored with. Without options the address decides; an address that looks public is
    /// stored as internal only when the administrator confirmed it — "internal" turns off the masking of personal
    /// identifiers and the switch that keeps external providers unused.
    /// </summary>
    private static ProviderOptions OptionsFor(ProviderInput input)
    {
        var options = input.Options ?? new ProviderOptions(External: LooksExternal(input.BaseUrl));
        // Google's own address is Google whichever form it was typed into, and never inside the bank's network
        if (GoogleApi.IsHost(input.BaseUrl)) options = options with { Service = GoogleApi.Service, External = true };
        var first = Model(input.Models?.Chat, options);
        var chain = (options.ChatFallbacks ?? []).Select(m => Model(m, options)).OfType<string>().Where(m => m != first).Distinct(StringComparer.Ordinal).ToList();
        options = options with { ChatFallbacks = chain.Count > 0 && first is not null ? chain : null };
        if (!options.External && !input.ConfirmInternal && LooksExternal(input.BaseUrl))
        {
            var host = Uri.TryCreate(input.BaseUrl?.Trim(), UriKind.Absolute, out var u) ? u.Host : input.BaseUrl;
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["options.external"] = [$"نشانی «{host}» بیرون از شبکهٔ بانک به نظر می‌رسد. اگر سرویس بیرونی است «بیرون از شبکهٔ بانک» را روشن کنید؛ اگر درون شبکهٔ بانک است، درون‌سازمانی بودن آن را تأیید کنید."],
            });
        }
        return options;
    }

    /// <summary>
    /// The API key an input means for a connection test: a masked or empty key stands for the stored one — but only
    /// for the stored provider's own server (scheme, host and port). The stored key is never sent to an address the
    /// administrator just typed (the browser never sees the key, and must not be able to have it sent elsewhere).
    /// </summary>
    public static string? KeyFor(ProviderInput input, ProviderConfig? stored)
    {
        if (input.ApiKey is not (null or "" or SettingsService.Mask)) return input.ApiKey == "-" ? null : input.ApiKey;
        if (stored?.ApiKey is not { Length: > 0 } key) return null;
        return SameServer(stored.BaseUrl, input.BaseUrl) ? key : throw KeyNeeded();
    }

    private static bool SameServer(string? a, string? b) =>
        Uri.TryCreate(a?.Trim(), UriKind.Absolute, out var x) && Uri.TryCreate(b?.Trim(), UriKind.Absolute, out var y)
        && Uri.Compare(x, y, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static ApiException KeyNeeded() => ApiException.Validation(new Dictionary<string, string[]>
    {
        ["apiKey"] = ["نشانی سرویس عوض شده است؛ کلید API را دوباره وارد کنید (کلید ذخیره‌شده فقط به سرور خودش فرستاده می‌شود). برای سرویس بدون کلید «-» بنویسید."],
    });

    private string? Protect(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var p = Protector ?? throw ApiException.BadRequest("کلید اصلی رمزنگاری (security.masterKey) پیکربندی نشده است؛ کلید API ذخیره نمی‌شود.");
        return p.Protect(key.Trim());
    }

    public async Task<Guid> Create(ProviderInput input, Guid? by, CancellationToken ct = default)
    {
        Validate(input, null);
        var id = Uuid7.New();
        var options = OptionsFor(input);
        await db.Exec("""
            insert into ai.providers (id, name, kind, base_url, api_key, models, enabled, priority, max_concurrency, settings, created_by, updated_by)
            values (@id, @name, @kind, @url, @key, @models, @enabled, @priority, @max, @settings, @by, @by)
            """, new
        {
            id, name = input.Name.Trim(), kind = OpenAi, url = input.BaseUrl!.Trim(), key = Protect(input.ApiKey),
            models = Jsonb.From(Clean(input.Models, options)), enabled = input.Enabled, priority = input.Priority, max = input.MaxConcurrency,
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
        // a form that does not show the chain of models keeps it
        if (input.Options is { ChatFallbacks: null } && current.Options.ChatFallbacks is { } chain) input = input with { Options = input.Options with { ChatFallbacks = chain } };
        var options = OptionsFor(input);
        // the key: masked value or empty keeps the stored key (for the same server only); "-" clears it
        if (input.ApiKey is null or "" or SettingsService.Mask && !string.IsNullOrEmpty(current.ApiKey) && !SameServer(current.BaseUrl, input.BaseUrl))
            throw KeyNeeded();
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
            id, name = input.Name.Trim(), url = input.BaseUrl!.Trim(), key, models = Jsonb.From(Clean(input.Models, options)), enabled = input.Enabled,
            priority = input.Priority, max = input.MaxConcurrency, settings = Jsonb.From(options), by,
        }, ct);
    }

    public async Task Delete(Guid id, CancellationToken ct = default)
    {
        if (id == ManagedId) throw ApiException.BadRequest("موتور محلی حذف نمی‌شود؛ می‌توانید آن را غیرفعال کنید.");
        var n = await db.Exec("delete from ai.providers where id = @id", new { id }, ct);
        if (n == 0) throw ApiException.NotFound("سرویس مدل پیدا نشد.");
    }

    private static ProviderModels Clean(ProviderModels? m, ProviderOptions options) =>
        new(Model(m?.Chat, options), Model(m?.ChatLarge, options), Model(m?.Embed, options), Model(m?.Rerank, options));

    /// <summary>A model's name as it is stored (null: none): Google's list of models writes «models/» before each.</summary>
    private static string? Model(string? name, ProviderOptions options)
    {
        var s = name?.Trim();
        if (s is { Length: > 0 } && options.Service == GoogleApi.Service) s = GoogleApi.Name(s);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    /// <summary>Provider as the admin page sees it (key masked).</summary>
    public static object ForClient(ProviderConfig p) => new
    {
        p.Id, p.Name, p.Kind, p.BaseUrl, apiKey = string.IsNullOrEmpty(p.ApiKey) ? null : SettingsService.Mask, p.Models, p.Enabled,
        p.Priority, p.MaxConcurrency, options = p.Options, p.CreatedAt, p.UpdatedAt, managed = p.IsManaged,
    };
}
