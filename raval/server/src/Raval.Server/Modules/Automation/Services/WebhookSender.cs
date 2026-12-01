using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Engine;

namespace Raval.Modules.Automation.Services;

/// <summary>
/// Webhooks of rules: POST JSON to a host of the connectors' allow-list (ProcessSettings.ConnectorAllowedHosts, read
/// only) — strictly: an empty list allows no host —, no redirects, a 10-second timeout, an optional HMAC signature
/// and header secrets stored encrypted like [Secret] settings.
/// </summary>
public sealed partial class WebhookSender(IHttpClientFactory http, SettingsService settings, IServiceProvider services, ILogger<WebhookSender> log)
{
    public const string Mask = SettingsService.Mask;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,59}$")]
    public static partial Regex HeaderName();

    public static readonly HashSet<string> ReservedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "content-type", "transfer-encoding", "connection", "x-raval-signature", "x-raval-delivery", "x-raval-event",
    };

    /// <summary>Why this URL may not be called (null: allowed). Same host matching as the connectors: exact or *.domain.</summary>
    public static string? CheckUrl(string? url, IReadOnlyList<string> allowedHosts)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            return $"نشانی «{url}» معتبر نیست؛ فقط نشانی‌های http و https پذیرفته است.";
        if (!string.IsNullOrEmpty(u.UserInfo)) return "نام کاربری و گذرواژه در نشانی پذیرفته نیست؛ از سرآیند محرمانه استفاده کنید.";
        if (allowedHosts.Count == 0)
            return "هیچ میزبانی برای فراخوانی بیرونی مجاز نشده است؛ مدیر یکپارچه‌سازی باید میزبان را در تنظیمات فرایندها به فهرست مجاز بیفزاید.";
        var host = u.IdnHost.ToLowerInvariant();
        foreach (var raw in allowedHosts)
        {
            var allowed = raw.Trim().ToLowerInvariant();
            if (allowed.Length == 0) continue;
            if (allowed.StartsWith("*.") && (host.EndsWith(allowed[1..], StringComparison.Ordinal) || host == allowed[2..])) return null;
            if (host == allowed) return null;
        }
        return $"میزبان «{host}» در فهرست میزبان‌های مجاز تنظیمات فرایندها نیست.";
    }

    public async Task<IReadOnlyList<string>> AllowedHosts(CancellationToken ct) => (await settings.Get<ProcessSettings>(ct)).ConnectorAllowedHosts;

    private SecretProtector? Protector => services.GetService<SecretProtector>();

    public bool CanEncrypt => Protector is not null;

    public string Encrypt(string plain) => Protector?.Protect(plain) ?? throw new InvalidOperationException("no master key");

    public string? Decrypt(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        if (!stored.StartsWith("v1:", StringComparison.Ordinal) || Protector is not { } p) return null;
        try { return p.Unprotect(stored); } catch (CryptographicException) { return null; }
    }

    public sealed record Delivery(bool Ok, int? Status, string Message);

    public async Task<Delivery> Send(string url, string body, IReadOnlyDictionary<string, string> headers, Guid runId, CancellationToken ct)
    {
        if (CheckUrl(url, await AllowedHosts(ct)) is { } bad) return new Delivery(false, null, bad);
        var s = await settings.Get<AutomationSettings>(ct);
        using var req = new HttpRequestMessage(HttpMethod.Post, url.Trim());
        req.Content = new StringContent(body, Encoding.UTF8);
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        foreach (var (k, v) in headers) req.Headers.TryAddWithoutValidation(k, v);
        req.Headers.TryAddWithoutValidation("X-Raval-Event", "automation");
        req.Headers.TryAddWithoutValidation("X-Raval-Delivery", runId.ToString());
        if (!string.IsNullOrEmpty(s.WebhookSigningSecret))
            req.Headers.TryAddWithoutValidation("X-Raval-Signature", "sha256=" + Signature(s.WebhookSigningSecret, body));
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(AutomationSettings.WebhookTimeoutSeconds));
        try
        {
            using var resp = await http.CreateClient(AutomationModule.HttpClientName).SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            var status = (int)resp.StatusCode;
            return status is >= 200 and < 300
                ? new Delivery(true, status, $"تحویل شد (پاسخ {Fa(status)}).")
                : new Delivery(false, status, $"سرویس مقصد پاسخ {Fa(status)} داد.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Delivery(false, null, $"مهلت {Fa(AutomationSettings.WebhookTimeoutSeconds)} ثانیه‌ای پاسخ سرویس مقصد به پایان رسید.");
        }
        catch (HttpRequestException e)
        {
            // the details (addresses, proxies, the platform's English text) go to the server log, not to people
            log.LogWarning(e, "automation webhook {Run} to {Host} failed ({Error})", runId, req.RequestUri?.Host, e.HttpRequestError);
            return new Delivery(false, null, TransportError(e.HttpRequestError));
        }
    }

    /// <summary>A transport failure as people read it: fixed Persian texts, nothing of the exception.</summary>
    public static string TransportError(HttpRequestError error) => error switch
    {
        HttpRequestError.NameResolutionError => "نام میزبان مقصد پیدا نشد.",
        HttpRequestError.SecureConnectionError => "ارتباط امن (TLS) با سرویس مقصد برقرار نشد؛ گواهی آن را بررسی کنید.",
        HttpRequestError.ProxyTunnelError => "ارتباط از راه پراکسی با سرویس مقصد برقرار نشد.",
        HttpRequestError.HttpProtocolError or HttpRequestError.InvalidResponse or HttpRequestError.ResponseEnded or HttpRequestError.VersionNegotiationError
            => "پاسخ سرویس مقصد خوانده نشد.",
        _ => "ارتباط با سرویس مقصد برقرار نشد.",
    };

    private static string Fa(int n) => PersianText.ToPersianDigits(n.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public static string Signature(string secret, string body) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
}
