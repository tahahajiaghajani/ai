using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Raval.Core.Access;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Notifications;

/// <summary>Delivery details that complement the core NotificationSettings (SMTP host, SMS URL template).</summary>
[SettingsSection("notify_delivery", Perm.ManageSystem)]
public sealed class NotificationDeliverySettings
{
    /// <summary>POST body for gateways that take one; {mobile}, {text} and {apikey} are replaced (empty = form fields mobile and text).</summary>
    public string? SmsBodyTemplate { get; set; }
    /// <summary>application/x-www-form-urlencoded | application/json</summary>
    public string SmsContentType { get; set; } = "application/x-www-form-urlencoded";
    /// <summary>Header that carries the SMS API key (e.g. X-API-Key); empty = only {apikey} in the URL/body.</summary>
    public string? SmsApiKeyHeader { get; set; }
    /// <summary>Text the gateway's answer must contain to count as sent (empty = any 2xx answer).</summary>
    public string? SmsSuccessText { get; set; }
    public int SmsMaxLength { get; set; } = 300;
    /// <summary>No SMS between these Tehran times (except mandatory kinds); empty = any time.</summary>
    public string? SmsQuietStart { get; set; } = "22:00";
    public string? SmsQuietEnd { get; set; } = "07:00";
    /// <summary>Line added under every email.</summary>
    public string? EmailFooter { get; set; }
    public int TimeoutSeconds { get; set; } = 20;
}

/// <summary>A delivery failure; <see cref="Permanent"/> ones (bad address, rejected by the gateway) are not retried.</summary>
public sealed class DeliveryException(string message, bool permanent, Exception? inner = null) : Exception(message, inner)
{
    public bool Permanent { get; } = permanent;
}

public sealed record EmailMessage(string To, string? ToName, string Subject, string Text, string Html);

public interface IEmailSender
{
    Task Send(NotificationSettings settings, NotificationDeliverySettings delivery, EmailMessage message, CancellationToken ct);
}

public interface ISmsSender
{
    Task Send(NotificationSettings settings, NotificationDeliverySettings delivery, string mobile, string text, CancellationToken ct);
}

/// <summary>SMTP through MailKit (the bank's Exchange or relay; SSL on 465, STARTTLS otherwise when "SSL" is on).</summary>
public sealed class MailKitEmailSender : IEmailSender
{
    public async Task Send(NotificationSettings s, NotificationDeliverySettings d, EmailMessage m, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.SmtpHost)) throw new DeliveryException("سرور ایمیل (SMTP) تنظیم نشده است.", true);
        if (string.IsNullOrWhiteSpace(s.FromAddress)) throw new DeliveryException("نشانی فرستندهٔ ایمیل تنظیم نشده است.", true);
        var msg = new MimeMessage();
        try
        {
            msg.From.Add(new MailboxAddress(s.FromName, s.FromAddress.Trim()));
            msg.To.Add(new MailboxAddress(m.ToName ?? "", m.To.Trim()));
        }
        catch (Exception e) when (e is ParseException or ArgumentException) { throw new DeliveryException("نشانی ایمیل درست نیست.", true, e); }
        msg.Subject = m.Subject;
        msg.Body = new BodyBuilder { TextBody = m.Text, HtmlBody = m.Html }.ToMessageBody();
        using var client = new SmtpClient { Timeout = Math.Clamp(d.TimeoutSeconds, 5, 120) * 1000 };
        var secure = s.SmtpSsl ? (s.SmtpPort == 465 ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTls) : SecureSocketOptions.None;
        try
        {
            await client.ConnectAsync(s.SmtpHost.Trim(), s.SmtpPort, secure, ct);
            if (!string.IsNullOrEmpty(s.SmtpUser)) await client.AuthenticateAsync(s.SmtpUser, s.SmtpPassword ?? "", ct);
            await client.SendAsync(msg, ct);
            await client.DisconnectAsync(true, ct);
        }
        catch (SmtpCommandException e) when ((int)e.StatusCode >= 500)
        {
            throw new DeliveryException($"سرور ایمیل نپذیرفت: {e.Message}", e.ErrorCode is SmtpErrorCode.RecipientNotAccepted or SmtpErrorCode.SenderNotAccepted, e);
        }
        catch (AuthenticationException e) { throw new DeliveryException("ورود به سرور ایمیل ناموفق بود؛ نام کاربری و گذرواژهٔ SMTP را بررسی کنید.", false, e); }
        catch (Exception e) when (e is SmtpCommandException or SmtpProtocolException or SocketException or IOException or SslHandshakeException or ServiceNotConnectedException or TimeoutException)
        {
            throw new DeliveryException($"ارسال ایمیل ناموفق بود: {e.Message}", false, e);
        }
    }
}

/// <summary>SMS through the bank's HTTP gateway (GET or POST template).</summary>
public sealed partial class HttpSmsSender(IHttpClientFactory http) : ISmsSender
{
    [GeneratedRegex(@"\{(mobile|text|apikey)\}")] private static partial Regex Placeholder();

    /// <summary>
    /// Fills {mobile}, {text} and {apikey} in one pass over the template: an inserted value is never scanned again,
    /// so a message that contains "{apikey}" (a title someone typed) does not receive the gateway's secret.
    /// </summary>
    public static string Fill(string template, string mobile, string text, string? apiKey, Func<string, string> escape) =>
        Placeholder().Replace(template, m => escape(m.Groups[1].Value switch { "mobile" => mobile, "text" => text, _ => apiKey ?? "" }));

    public async Task Send(NotificationSettings s, NotificationDeliverySettings d, string mobile, string text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(s.SmsUrlTemplate)) throw new DeliveryException("نشانی درگاه پیامک تنظیم نشده است.", true);
        var url = Fill(s.SmsUrlTemplate.Trim(), mobile, text, s.SmsApiKey, Uri.EscapeDataString);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new DeliveryException("نشانی درگاه پیامک درست نیست.", true);
        using var req = new HttpRequestMessage(s.SmsMethod.Equals("POST", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Post : HttpMethod.Get, uri);
        if (req.Method == HttpMethod.Post)
        {
            var json = d.SmsContentType.Contains("json", StringComparison.OrdinalIgnoreCase);
            string Esc(string v) => json ? JsonEncodedText.Encode(v, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString() : Uri.EscapeDataString(v);
            var body = string.IsNullOrWhiteSpace(d.SmsBodyTemplate)
                ? json ? $"{{\"mobile\":\"{Esc(mobile)}\",\"text\":\"{Esc(text)}\"}}" : $"mobile={Esc(mobile)}&text={Esc(text)}"
                : Fill(d.SmsBodyTemplate, mobile, text, s.SmsApiKey, Esc);
            req.Content = new StringContent(body, Encoding.UTF8, json ? "application/json" : "application/x-www-form-urlencoded");
        }
        if (!string.IsNullOrWhiteSpace(d.SmsApiKeyHeader) && !string.IsNullOrEmpty(s.SmsApiKey))
            req.Headers.TryAddWithoutValidation(d.SmsApiKeyHeader.Trim(), s.SmsApiKey);
        var client = http.CreateClient("raval-sms");
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(d.TimeoutSeconds, 5, 120));
        HttpResponseMessage resp;
        try { resp = await client.SendAsync(req, ct); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new DeliveryException($"درگاه پیامک در دسترس نیست: {e.Message}", false, e);
        }
        using (resp)
        {
            var answer = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new DeliveryException($"درگاه پیامک پاسخ {PersianText.ToPersianDigits(((int)resp.StatusCode).ToString(System.Globalization.CultureInfo.InvariantCulture))} داد.",
                    (int)resp.StatusCode is >= 400 and < 500 and not 408 and not 429);
            if (!string.IsNullOrWhiteSpace(d.SmsSuccessText) && !answer.Contains(d.SmsSuccessText.Trim(), StringComparison.OrdinalIgnoreCase))
                throw new DeliveryException($"درگاه پیامک ارسال را تأیید نکرد: {(answer.Length > 200 ? answer[..200] : answer)}", false);
        }
    }
}

/// <summary>"{{title}}" style placeholders; unknown names become empty.</summary>
public static class TemplateText
{
    public static string Render(string? template, IReadOnlyDictionary<string, string?> vars)
    {
        if (string.IsNullOrEmpty(template)) return "";
        var sb = new StringBuilder(template.Length + 64);
        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf("{{", i, StringComparison.Ordinal);
            if (open < 0) { sb.Append(template, i, template.Length - i); break; }
            var close = template.IndexOf("}}", open + 2, StringComparison.Ordinal);
            if (close < 0) { sb.Append(template, i, template.Length - i); break; }
            sb.Append(template, i, open - i);
            var name = template[(open + 2)..close].Trim();
            sb.Append(vars.TryGetValue(name, out var v) ? v : "");
            i = close + 2;
        }
        return sb.ToString();
    }

    public static Dictionary<string, string?> Variables(string? title, string? body, string? link, string? publicUrl, string? recipient, string? username,
        string? org, string? app, string kind, JsonNode? data)
    {
        var absolute = link is null ? null
            : link.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? link
            : string.IsNullOrWhiteSpace(publicUrl) ? null : publicUrl.TrimEnd('/') + (link.StartsWith('/') ? link : "/" + link);
        var vars = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["title"] = title, ["body"] = body, ["link"] = absolute, ["name"] = recipient, ["username"] = username, ["org"] = org, ["app"] = app,
            ["kind"] = kind, ["date"] = Jalali.Format(DateTime.UtcNow, true, true),
        };
        if (data is JsonObject o)
            foreach (var (k, v) in o)
                vars["data." + k] = v is JsonValue jv ? Core.Conditions.ConditionEvaluator.Str(jv) : v?.ToJsonString();
        return vars;
    }

    /// <summary>The email body as a right-to-left HTML page (the text is escaped; line breaks kept).</summary>
    public static string Html(string text, string? link, string? footer, string? org)
    {
        var enc = HtmlEncoder.Default;
        var body = string.Join("<br>", text.Replace("\r", "").Split('\n').Select(l => enc.Encode(l)));
        var button = link is null ? "" :
            $"<p style=\"margin:24px 0\"><a href=\"{enc.Encode(link)}\" style=\"background:#1f4e8c;color:#fff;padding:10px 18px;border-radius:6px;text-decoration:none\">مشاهده</a></p>";
        var foot = string.Join(" · ", new[] { org, footer }.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => enc.Encode(x!)));
        return $"""
            <!doctype html><html lang="fa" dir="rtl"><head><meta charset="utf-8"></head>
            <body style="direction:rtl;text-align:right;font-family:Vazirmatn,Tahoma,sans-serif;background:#f5f6f8;margin:0;padding:24px">
            <div style="max-width:620px;margin:auto;background:#fff;border-radius:8px;padding:24px;line-height:1.9;color:#1f2937">{body}{button}</div>
            <div style="max-width:620px;margin:12px auto;color:#6b7280;font-size:12px">{foot}</div></body></html>
            """;
    }

    /// <summary>Is the Tehran time inside the quiet window? Returns the UTC time the window ends.</summary>
    public static DateTime? QuietUntil(string? start, string? end, DateTime utc)
    {
        if (!TimeOnly.TryParse(start, out var s) || !TimeOnly.TryParse(end, out var e) || s == e) return null;
        var local = Jalali.ToTehran(utc);
        var t = TimeOnly.FromDateTime(local);
        var inside = s < e ? t >= s && t < e : t >= s || t < e;
        if (!inside) return null;
        var endDay = s < e || t < e ? local.Date : local.Date.AddDays(1);
        return Jalali.FromTehran(endDay + e.ToTimeSpan());
    }
}
