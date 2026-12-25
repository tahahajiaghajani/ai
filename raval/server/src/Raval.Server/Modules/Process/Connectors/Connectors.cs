using System.Net.Http.Headers;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Raval.Core.Ai;
using Raval.Core.Expressions;
using Raval.Core.Persian;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Engine;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Connectors;

public enum TemplateMode { Text, Json, Url, Xml }

/// <summary>{{expression}} placeholders over process variables (sandboxed expressions; values escaped per mode).</summary>
public static partial class Templates
{
    [GeneratedRegex(@"\{\{\s*(.+?)\s*\}\}", RegexOptions.Singleline)]
    private static partial Regex Placeholder();

    /// <summary>The placeholders of a template as <see cref="Render"/> reads them (group 1: the expression).</summary>
    public static Regex Placeholders => Placeholder();

    /// <summary>Whether a placeholder's expression is a variable path (<c>a</c>, <c>a.b.c</c>): <see cref="Render"/> reads its
    /// value itself; anything else is a JavaScript expression it evaluates.</summary>
    public static bool IsPath(string expression) => expression.Trim().Split('.').All(JsonVars.IsIdentifier);

    public static string Render(string? template, IReadOnlyDictionary<string, JsonNode?> vars, ExpressionEngine e, TemplateMode mode = TemplateMode.Text)
    {
        if (string.IsNullOrEmpty(template)) return "";
        return Placeholder().Replace(template, m =>
        {
            var expr = m.Groups[1].Value.Trim();
            var v = IsPath(expr) ? JsonExt.Path(vars, expr) : e.Evaluate(expr, vars);
            return Format(v, mode);
        });
    }

    public static bool HasPlaceholders(string? s) => s is not null && Placeholder().IsMatch(s);

    private static string Format(JsonNode? v, TemplateMode mode) => mode switch
    {
        TemplateMode.Json => v?.ToJsonString() ?? "null",
        TemplateMode.Url => Uri.EscapeDataString(Text(v)),
        TemplateMode.Xml => SecurityElement.Escape(Text(v)) ?? "",
        _ => Text(v),
    };

    public static string Text(JsonNode? v) => v switch
    {
        null => "",
        JsonValue jv when jv.TryGetValue<string>(out var s) => s,
        _ => v.ToJsonString(),
    };
}

/// <summary>Result of a connector call: variables, a BPMN error (caught by error boundaries), a technical failure (retried,
/// then an incident), or "not now" (<see cref="Later"/>: the service is busy — the call is made again after the pause,
/// without using up an attempt).</summary>
public sealed record ConnectorOutcome(JsonObject? Variables, string? ErrorCode = null, string? ErrorMessage = null, bool Technical = false, TimeSpan? RetryAfter = null)
{
    /// <summary>Set by <see cref="Later"/>: run the call again after this pause; the case keeps waiting at the task.</summary>
    public TimeSpan? Defer { get; init; }

    public static ConnectorOutcome Ok(JsonObject vars) => new(vars);
    public static ConnectorOutcome Fail(string message, string? code = null, TimeSpan? retryAfter = null) => new(null, code, message, Technical: true, RetryAfter: retryAfter);
    public static ConnectorOutcome Error(string code, string? message) => new(null, code, message);
    public static ConnectorOutcome Later(TimeSpan pause, string message) => new(null, null, message, Technical: true, RetryAfter: pause) { Defer = pause };
    public bool Success => ErrorCode is null && !Technical;
}

/// <summary>Everything a connector needs to know about the call.</summary>
public sealed record ConnectorCall(JsonObject Config, IReadOnlyDictionary<string, JsonNode?> Vars, Guid InstanceId, string NodeId, string NodeName, Guid? InitiatorId, IReadOnlySet<string> Sensitive);

/// <summary>
/// Service-task connectors that leave the server (HTTP/REST, SOAP, email, AI). They run in the engine lane job,
/// outside any database transaction; the engine applies their result in a new transaction afterwards.
/// </summary>
public sealed class ExternalConnectors(ExpressionEngine expressions, SettingsService settings, IAiGateway ai, Raval.Core.Data.Db db,
    ConnectionResolver connections, ConnectionClients clients, ILogger<ExternalConnectors> log, Raval.Core.Security.OutboundGuard guard)
{
    public const string HttpClientName = "raval-connectors";
    public static readonly string[] Types = ["http", "soap", "email", "ai"];
    public static bool IsExternal(string? type) => type is not null && Types.Contains(type);

    public async Task<ConnectorOutcome> Execute(ConnectorCall call, CancellationToken ct)
    {
        var type = call.Config["type"].S();
        try
        {
            return type switch
            {
                "http" => await HttpCall(call, ct),
                "soap" => await SoapCall(call, ct),
                "email" => await Email(call, ct),
                "ai" => await AiTask(call, ct),
                _ => ConnectorOutcome.Fail($"نوع اتصال «{type}» شناخته نیست."),
            };
        }
        catch (ExpressionException e) { return ConnectorOutcome.Fail(e.Message); }
        catch (ConnectorRefused e) { return ConnectorOutcome.Fail(e.Message); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ConnectorOutcome.Fail("مهلت پاسخ سرویس به پایان رسید."); }
        catch (HttpRequestException e) { return ConnectorOutcome.Fail("ارتباط با سرویس برقرار نشد: " + (Raval.Core.Security.OutboundGuard.RefusalIn(e) ?? e.Message)); }
        catch (Raval.Core.Security.OutboundRefusedException e) { return ConnectorOutcome.Fail(e.Message); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // SMTP/socket errors, bad addresses, AI gateway failures …: a failed call the engine retries and then turns into
            // an incident (or an error boundary) — never an exception that kills the job and leaves the token waiting forever
            log.LogWarning(e, "connector {Type} of {Node} failed", type, call.NodeName);
            return ConnectorOutcome.Fail($"اتصال «{call.NodeName}» ناموفق بود: {e.Message}");
        }
    }

    // ------------------------------------------------------------------------------------------ HTTP / REST
    private async Task<ConnectorOutcome> HttpCall(ConnectorCall call, CancellationToken ct)
    {
        var c = call.Config;
        var s = await settings.Get<ProcessSettings>(ct);
        var target = await Target(call, s, ct);
        if (target.Refused is { } bad) return ConnectorOutcome.Fail(bad);
        var method = new HttpMethod((c["method"].S() ?? "GET").ToUpperInvariant());
        var bodyTemplate = c["body"] is JsonObject or JsonArray ? c["body"]!.ToJsonString() : c["body"].S();
        var body = !string.IsNullOrWhiteSpace(bodyTemplate) && method != HttpMethod.Get ? Templates.Render(bodyTemplate, target.Vars, expressions, TemplateMode.Json) : null;
        var request = new Outgoing(method, target.Url, Headers(c, target), body, c["contentType"].S() ?? "application/json");
        var (status, respHeaders, text, contentType) = await Send(request, c, s, target.Connection, ct);
        JsonNode? parsedBody = text;
        if (contentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true || text.TrimStart().StartsWith('{') || text.TrimStart().StartsWith('['))
            try { parsedBody = JsonNode.Parse(text); } catch (JsonException) { parsedBody = text; }
        var response = new JsonObject { ["status"] = status, ["headers"] = respHeaders, ["body"] = parsedBody };
        return Map(call, response, status is >= 200 and < 300, $"HTTP_{status}", $"سرویس پاسخ {Fa(status)} داد.");
    }

    private ConnectorOutcome Map(ConnectorCall call, JsonObject response, bool success, string failureCode, string failureMessage)
    {
        var c = call.Config;
        var vars = new Dictionary<string, JsonNode?>(call.Vars) { ["response"] = response };
        foreach (var m in c["errorMapping"] as JsonArray ?? [])
        {
            var when = m?["when"].S();
            var code = m?["errorCode"].S();
            if (when is null || code is null) continue;
            if (expressions.EvaluateBool(when, vars)) return ConnectorOutcome.Error(code, m?["message"].S() ?? failureMessage);
        }
        if (!success) return ConnectorOutcome.Fail(failureMessage, failureCode);
        var result = new JsonObject();
        if (c["resultVariable"].S() is { } rv && JsonVars.IsIdentifier(rv)) result[rv] = response.DeepClone();
        foreach (var m in c["mappings"] as JsonArray ?? [])
        {
            var target = m?["target"].S();
            var expr = m?["expression"].S();
            if (target is null || expr is null || !JsonVars.IsIdentifier(target)) continue;
            result[target] = expressions.Evaluate(expr, vars)?.DeepClone();
        }
        return ConnectorOutcome.Ok(result);
    }

    /// <summary>A request as configured. It is built again for every redirect hop (a sent request message cannot be sent twice).</summary>
    private sealed record Outgoing(HttpMethod Method, string Url, IReadOnlyList<(string Name, string Value)> Headers, string? Body, string MediaType,
        string? ContentType = null, string? SoapAction = null);

    private sealed class ConnectorRefused(string message) : Exception(message);

    private const int MaxRedirects = 5;

    /// <summary>
    /// Where a call goes and what its templates read: without a connection, the URL as rendered over the case variables;
    /// through one, under the connection's base URL (an absolute URL elsewhere is refused) with its secret values readable
    /// as <c>{{secret.name}}</c> in the request — the variables, mappings and texts people read never hold them (a refusal
    /// shows the URL with the secrets masked).
    /// </summary>
    private sealed record CallTarget(string Url, IReadOnlyDictionary<string, JsonNode?> Vars, ResolvedConnection? Connection, string? Refused);

    private async Task<CallTarget> Target(ConnectorCall call, ProcessSettings s, CancellationToken ct)
    {
        var c = call.Config;
        var template = c["url"].S();
        if (c["connection"].S() is not { Length: > 0 } name)
        {
            var plain = Templates.Render(template, call.Vars, expressions, TemplateMode.Url);
            return new CallTarget(plain, call.Vars, null, CheckUrl(plain, s));
        }
        var conn = await connections.Resolve(name, ct) ?? throw new ConnectorRefused($"اتصال «{name}» پیدا نشد؛ مدیر یکپارچه‌سازی باید آن را بسازد یا مدل را اصلاح کنید.");
        var vars = WithSecrets(call.Vars, conn.Values);
        var shown = Templates.Render(template, WithSecrets(call.Vars, conn.Values.ToDictionary(kv => kv.Key, _ => "••••")), expressions, TemplateMode.Url);
        if (ConnectionUrls.Within(conn.Base, Templates.Render(template, vars, expressions, TemplateMode.Url), out var encoded) is not { } url)
            return new CallTarget("", vars, conn, encoded
                // a case's value with a slash, rendered escaped into the path: some servers and gateways read it as a separator
                ? $"مسیر نشانی «{shown}» «/»، «\\»، «.» یا «%» کدشده دارد (مثلاً مقداری از پرونده با «/» در مسیر)؛ برخی سرورها آن را جداکننده می‌خوانند و اعتبارنامه‌های اتصال «{name}» به مسیر دیگری می‌رسند. چنین مقداری را در پرس‌وجوی نشانی (?نام=مقدار) بفرستید."
                : $"نشانی «{shown}» بیرون از نشانی پایهٔ اتصال «{name}» ({conn.Base}) است؛ اعتبارنامه‌های اتصال فقط به نشانی پایهٔ آن فرستاده می‌شوند.");
        // the allow-list's refusal names the URL with the secrets masked
        var refused = CheckUrl(url.AbsoluteUri, s) is null ? null : CheckUrl(ConnectionUrls.Within(conn.Base, shown)?.ToString() ?? shown, s) ?? CheckUrl(url.AbsoluteUri, s);
        return new CallTarget(url.AbsoluteUri, vars, conn, refused);
    }

    private static Dictionary<string, JsonNode?> WithSecrets(IReadOnlyDictionary<string, JsonNode?> vars, Dictionary<string, string> secrets) =>
        new(vars) { ["secret"] = new JsonObject(secrets.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))) };

    /// <summary>The task's headers (rendered; secret values readable) and then the connection's: its authentication and
    /// secret headers win over a task header of the same name.</summary>
    private List<(string Name, string Value)> Headers(JsonObject c, CallTarget target)
    {
        var list = new List<(string Name, string Value)>();
        if (c["headers"] is JsonObject headers)
            foreach (var (k, v) in headers) list.Add((k, Templates.Render(v.S(), target.Vars, expressions)));
        if (target.Connection is { } conn)
            foreach (var (k, v) in conn.Headers)
            {
                list.RemoveAll(h => string.Equals(h.Name, k, StringComparison.OrdinalIgnoreCase));
                list.Add((k, v));
            }
        return list;
    }

    private static HttpRequestMessage Build(Outgoing o, Uri url, HttpMethod method, bool configuredHeaders, bool body)
    {
        var req = new HttpRequestMessage(method, url);
        if (o.SoapAction is { } action) req.Headers.TryAddWithoutValidation("SOAPAction", action);
        if (configuredHeaders) foreach (var (k, v) in o.Headers) req.Headers.TryAddWithoutValidation(k, v);
        if (body && o.Body is not null)
        {
            req.Content = new StringContent(o.Body, Encoding.UTF8, o.MediaType);
            if (o.ContentType is { } full) req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(full);
        }
        return req;
    }

    /// <summary>
    /// Sends a request and follows redirects itself (the client never does): every hop must pass the allowed hosts
    /// (<see cref="CheckUrl"/>), https never drops to http, and the configured headers — where credentials live — are not
    /// sent on once the host changes. 301/302/303 continue as GET without a body, 307/308 keep both.
    /// </summary>
    private async Task<(int Status, JsonObject Headers, string Body, string? ContentType)> Send(Outgoing o, JsonObject c, ProcessSettings s, ResolvedConnection? connection, CancellationToken ct)
    {
        var client = clients.For(connection);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(c["timeoutSeconds"].I() ?? s.ConnectorTimeoutSeconds, 1, 600)));
        var url = new Uri(o.Url);
        var method = o.Method;
        var configuredHeaders = true;
        var body = true;
        for (var hop = 0; ; hop++)
        {
            using var req = Build(o, url, method, configuredHeaders, body);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if ((int)resp.StatusCode is 300 or 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } location)
            {
                if (hop >= MaxRedirects) throw new ConnectorRefused("سرویس بیش از پنج بار به نشانی دیگری ارجاع داد.");
                var next = location.IsAbsoluteUri ? location : new Uri(url, location);
                if (CheckUrl(next.ToString(), s) is { } bad) throw new ConnectorRefused("ارجاع سرویس به نشانی دیگر پذیرفته نشد: " + bad);
                if (url.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                    throw new ConnectorRefused($"سرویس از https به «{next}» ارجاع داد؛ ارجاع به http پذیرفته نمی‌شود.");
                if (!string.Equals(next.IdnHost, url.IdnHost, StringComparison.OrdinalIgnoreCase) || next.Port != url.Port) configuredHeaders = false;
                if ((int)resp.StatusCode is not (307 or 308) && method != HttpMethod.Head)
                {
                    method = HttpMethod.Get;
                    body = false;
                }
                url = next;
                continue;
            }
            return await Read(resp, s, cts.Token);
        }
    }

    private static async Task<(int Status, JsonObject Headers, string Body, string? ContentType)> Read(HttpResponseMessage resp, ProcessSettings s, CancellationToken ct)
    {
        var headers = new JsonObject();
        foreach (var h in resp.Headers.Concat(resp.Content.Headers)) headers[h.Key] = string.Join(", ", h.Value);
        var maxKb = Math.Max(16, s.ConnectorMaxResponseKb);
        var max = maxKb * 1024;
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + n > max) throw new HttpRequestException($"پاسخ سرویس بزرگ‌تر از {PersianText.FormatNumber(maxKb)} کیلوبایت است.");
            buffer.Write(chunk, 0, n);
        }
        var charset = resp.Content.Headers.ContentType?.CharSet;
        var enc = charset is not null ? TryEncoding(charset) : Encoding.UTF8;
        return ((int)resp.StatusCode, headers, enc.GetString(buffer.ToArray()), resp.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>A service's HTTP status inside a Persian text people read (an incident, an error boundary's message).</summary>
    private static string Fa(int status) => PersianText.ToPersianDigits(status.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static Encoding TryEncoding(string name)
    {
        try { return Encoding.GetEncoding(name.Trim('"')); } catch { return Encoding.UTF8; }
    }

    /// <summary>Only http(s), and only allowed hosts when an allow-list is configured.</summary>
    public static string? CheckUrl(string url, ProcessSettings s)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return $"نشانی «{url}» معتبر نیست (فقط http و https).";
        if (s.ConnectorAllowedHosts.Count == 0) return null;
        if (ProcessSettingsRules.Allows(s.ConnectorAllowedHosts, u)) return null;
        return $"فراخوانی «{ProcessSettingsRules.HostOf(u)}» در تنظیمات فرایندها مجاز نشده است.";
    }

    // ------------------------------------------------------------------------------------------ SOAP
    private async Task<ConnectorOutcome> SoapCall(ConnectorCall call, CancellationToken ct)
    {
        var c = call.Config;
        var s = await settings.Get<ProcessSettings>(ct);
        var dest = await Target(call, s, ct);
        if (dest.Refused is { } bad) return ConnectorOutcome.Fail(bad);
        var url = dest.Url;
        var envelope = Templates.Render(c["envelope"].S(), dest.Vars, expressions, TemplateMode.Xml);
        var v12 = c["soapVersion"].S() == "1.2";
        var action = c["soapAction"].S() ?? "";
        var request = v12
            ? new Outgoing(HttpMethod.Post, url, Headers(c, dest), envelope, "application/soap+xml", ContentType: $"application/soap+xml; charset=utf-8; action=\"{action}\"")
            : new Outgoing(HttpMethod.Post, url, Headers(c, dest), envelope, "text/xml", SoapAction: $"\"{action}\"");
        var (status, _, text, _) = await Send(request, c, s, dest.Connection, ct);
        XDocument doc;
        try { doc = BpmnParser.Load(text); }
        catch (XmlException) { return ConnectorOutcome.Fail($"پاسخ سرویس SOAP خوانا نیست (وضعیت {Fa(status)})."); }
        var fault = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Fault");
        if (fault is not null)
        {
            var reason = fault.Descendants().FirstOrDefault(e => e.Name.LocalName is "faultstring" or "Text")?.Value ?? "SOAP Fault";
            var code = fault.Descendants().FirstOrDefault(e => e.Name.LocalName is "faultcode" or "Value")?.Value;
            return ConnectorOutcome.Error("SOAP_FAULT", code is null ? reason : $"{code}: {reason}");
        }
        if (status is < 200 or >= 300) return ConnectorOutcome.Fail($"سرویس SOAP پاسخ {Fa(status)} داد.", $"HTTP_{status}");
        var ns = new XmlNamespaceManager(new NameTable());
        if (c["namespaces"] is JsonObject map) foreach (var (prefix, uri) in map) ns.AddNamespace(prefix, uri.S() ?? "");
        var result = new JsonObject();
        if (c["resultVariable"].S() is { } rv && JsonVars.IsIdentifier(rv)) result[rv] = doc.ToString(SaveOptions.DisableFormatting);
        foreach (var m in c["mappings"] as JsonArray ?? [])
        {
            var target = m?["target"].S();
            var xpath = m?["xpath"].S();
            if (target is null || xpath is null || !JsonVars.IsIdentifier(target)) continue;
            try { result[target] = XPathValue(doc.XPathEvaluate(xpath, ns)); }
            catch (XPathException e) { return ConnectorOutcome.Fail($"XPath «{xpath}» درست نیست: {e.Message}"); }
        }
        return ConnectorOutcome.Ok(result);
    }

    public static JsonNode? XPathValue(object value) => value switch
    {
        bool b => JsonValue.Create(b),
        double d => double.IsNaN(d) ? null : d == Math.Floor(d) && Math.Abs(d) < 9e15 ? JsonValue.Create((long)d) : JsonValue.Create(d),
        string s => JsonValue.Create(s),
        IEnumerable<object> items => NodesValue(items.Select(i => i switch { XElement e => e.Value, XAttribute a => a.Value, XText t => t.Value, _ => i.ToString() ?? "" }).ToList()),
        _ => null,
    };

    private static JsonNode? NodesValue(List<string> list) =>
        list.Count == 0 ? null : list.Count == 1 ? JsonValue.Create(list[0]) : new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());

    // ------------------------------------------------------------------------------------------ email
    private async Task<ConnectorOutcome> Email(ConnectorCall call, CancellationToken ct)
    {
        var c = call.Config;
        var n = await settings.Get<NotificationSettings>(ct);
        if (!n.EmailEnabled || string.IsNullOrWhiteSpace(n.SmtpHost) || string.IsNullOrWhiteSpace(n.FromAddress))
            return ConnectorOutcome.Fail("ارسال ایمیل در تنظیمات اعلان‌ها فعال یا کامل نیست.");
        var to = await Recipients(c["to"], call, ct);
        var cc = await Recipients(c["cc"], call, ct);
        if (to.Count == 0) return ConnectorOutcome.Fail("گیرندهٔ ایمیل مشخص نیست.");
        var msg = new MimeMessage();
        msg.From.Add(new MailboxAddress(n.FromName, n.FromAddress));
        foreach (var a in to) msg.To.Add(MailboxAddress.Parse(a));
        foreach (var a in cc) msg.Cc.Add(MailboxAddress.Parse(a));
        msg.Subject = Templates.Render(c["subject"].S(), call.Vars, expressions);
        var body = Templates.Render(c["body"].S(), call.Vars, expressions, c["html"].B() ? TemplateMode.Xml : TemplateMode.Text);
        msg.Body = new TextPart(c["html"].B() ? "html" : "plain") { Text = body };
        using var smtp = new SmtpClient { Timeout = 30_000 };
        // connected by OutboundGuard (never this server's loopback or a link-local address unless raval.json allows it)
        var socket = await guard.Connect(n.SmtpHost!.Trim(), n.SmtpPort, ct);
        try { await smtp.ConnectAsync(socket, n.SmtpHost.Trim(), n.SmtpPort, n.SmtpSsl ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable, ct); }
        catch
        {
            socket.Dispose();
            throw;
        }
        if (!string.IsNullOrWhiteSpace(n.SmtpUser)) await smtp.AuthenticateAsync(n.SmtpUser, n.SmtpPassword ?? "", ct);
        await smtp.SendAsync(new MailKit.SendRequest(msg), ct);
        await smtp.DisconnectAsync(true, ct);
        return ConnectorOutcome.Ok(c["resultVariable"].S() is { } rv && JsonVars.IsIdentifier(rv) ? new JsonObject { [rv] = true } : []);
    }

    /// <summary>Addresses from a template string ("a@b.ir; {{email}}") and/or principals (users' emails).</summary>
    private async Task<List<string>> Recipients(JsonNode? spec, ConnectorCall call, CancellationToken ct)
    {
        var list = new List<string>();
        if (spec is null) return list;
        if (spec is JsonArray principals)
        {
            var ids = principals.Select(p => p?["id"].G() ?? p.G()).Where(g => g is not null).Select(g => g!.Value).ToArray();
            var special = principals.Select(p => p.S()).Where(s => s == "initiator").ToList();
            if (special.Count > 0 && call.InitiatorId is { } init) ids = [.. ids, init];
            if (ids.Length > 0)
                list.AddRange(await db.Query<string>("select email::text from iam.users where id = any(@ids) and email is not null and status = 'active'", new { ids }, ct));
            return list;
        }
        foreach (var part in Templates.Render(spec.S(), call.Vars, expressions).Split([',', ';', '،'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (MailboxAddress.TryParse(part, out _)) list.Add(part);
        return list;
    }

    // ------------------------------------------------------------------------------------------ AI task
    private async Task<ConnectorOutcome> AiTask(ConnectorCall call, CancellationToken ct)
    {
        var c = call.Config;
        var s = await settings.Get<ProcessSettings>(ct);
        var rv = c["resultVariable"].S() ?? "aiResult";
        if (!s.AiTasks) return Unavailable(c, rv, "کارهای هوش مصنوعی در تنظیمات فرایندها خاموش است.");
        // background work is not admitted under memory pressure: the case waits without holding a worker meanwhile
        if (ai.Status().Pressure is "high" or "critical")
            return ConnectorOutcome.Later(TimeSpan.FromSeconds(60), "حافظهٔ سرور زیر فشار است؛ کار هوش مصنوعی پس از کاهش فشار انجام می‌شود.");
        // sensitive fields never reach a model
        var safe = call.Vars.Where(kv => !call.Sensitive.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value);
        foreach (var key in call.Sensitive) safe[key] = "[محرمانه]";
        var prompt = Templates.Render(c["prompt"].S(), safe, expressions);
        var system = c["system"].S() ?? "تو دستیار یک سامانهٔ گردش کار بانکی هستی. کوتاه، دقیق و به فارسی پاسخ بده. فقط بر پایهٔ داده‌های داده‌شده پاسخ بده.";
        var messages = new List<ChatMessage> { ChatMessage.System(system), ChatMessage.User(prompt) };
        var caller = new AiCaller(call.InitiatorId, "process.ai_task", AiPriority.Background);
        JsonNode? value;
        try
        {
            if (c["schema"] is JsonObject schema) value = await ai.ChatJson(messages, schema, caller, ct: ct);
            else value = (await ai.Chat(new ChatRequest { Messages = messages, MaxTokens = c["maxTokens"].I() ?? 1024 }, caller, ct)).Content.Trim();
        }
        catch (AiUnavailableException e) { return Unavailable(c, rv, e.Message); }
        // the model worked on it until the call's deadline: a failed attempt (retried, then an incident or the error
        // boundary), not "not now" — the same prompt would take the model's time again and again
        catch (AiBusyException e) when (e.ModelTimedOut) { return ConnectorOutcome.Fail(e.Message, retryAfter: TimeSpan.FromSeconds(Math.Max(30, e.RetryAfterSeconds))); }
        // busy (queue full, waited too long): not a failure of the task — it is asked again after Retry-After
        catch (AiBusyException e) { return ConnectorOutcome.Later(TimeSpan.FromSeconds(Math.Max(30, e.RetryAfterSeconds)), e.Message); }
        var result = new JsonObject { [rv] = value?.DeepClone(), [rv + "Status"] = "ok" };
        if (c["autonomy"].S() == "act")
        {
            var vars = new Dictionary<string, JsonNode?>(call.Vars) { ["result"] = value };
            foreach (var m in c["mappings"] as JsonArray ?? [])
            {
                var target = m?["target"].S();
                var expr = m?["expression"].S();
                if (target is null || expr is null || !JsonVars.IsIdentifier(target)) continue;
                result[target] = expressions.Evaluate(expr, vars)?.DeepClone();
            }
        }
        return ConnectorOutcome.Ok(result);
    }

    private ConnectorOutcome Unavailable(JsonObject c, string rv, string message)
    {
        if (c["onUnavailable"].S() == "wait") return ConnectorOutcome.Fail(message, retryAfter: TimeSpan.FromMinutes(5));
        log.LogInformation("AI task skipped: {Message}", message);
        return ConnectorOutcome.Ok(new JsonObject { [rv] = null, [rv + "Status"] = "unavailable" });
    }
}
