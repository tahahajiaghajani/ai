using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Raval.Modules.Bpm.Model;

/// <summary>
/// Credentials typed into a model («inline»): a header that carries one (Authorization, X-Api-Key, Cookie …) with literal
/// text in its value, a user name and password in a URL, a query parameter, SOAP envelope element or JSON body property
/// named like a credential (password, token, secret, apiKey …) with a literal value. Models never keep them: credentials
/// live in named connections (<c>connector.connection</c>), and a request reaches them through the connection's own
/// authentication and headers or a <c>{{secret.name}}</c> placeholder. A value made only of placeholders
/// (<c>Bearer {{loginToken}}</c>) is not a credential typed into the model: it comes from the case at run time.
/// <see cref="Move"/> takes the literals out (the one-time move of stored models); <see cref="Find"/> reports them (lint).
/// </summary>
public static partial class InlineSecrets
{
    /// <summary>Header names that carry credentials.</summary>
    [GeneratedRegex(@"auth|token|secret|passw|pwd|api[-_]?key|access[-_]?key|private[-_]?key|credential|cookie|session|signature", RegexOptions.IgnoreCase)]
    public static partial Regex HeaderName();

    [GeneratedRegex(@"\{\{.*?\}\}", RegexOptions.Singleline)]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"\{\{\s*secret\.([A-Za-z_$][A-Za-z0-9_$]*)\s*\}\}")]
    private static partial Regex SecretPlaceholder();

    [GeneratedRegex(@"^(?:Basic|Bearer|Token|Digest|Negotiate|NTLM|ApiKey|Api-Key|SSWS|Key)(?=\s)", RegexOptions.IgnoreCase)]
    private static partial Regex AuthScheme();

    [GeneratedRegex(@"^(?<scheme>[A-Za-z][A-Za-z0-9+.-]*://)(?<info>[^/?#@]*)@")]
    private static partial Regex UserInfo();

    /// <summary>The «name=» a header's run ends with when a placeholder gives its value (<c>sid={{sid}}</c>): a name, not material.</summary>
    [GeneratedRegex(@"(?<![^\s;,])[A-Za-z][A-Za-z0-9_.-]*=$")]
    private static partial Regex NameBeforePlaceholder();

    [GeneratedRegex(@"<(?<tag>(?:[\w.-]+:)?(?<local>[\w.-]+))(?<attrs>\s[^<>]*)?>(?<text>[^<]*)</\k<tag>\s*>")]
    private static partial Regex XmlElement();

    [GeneratedRegex(@"""(?<name>[^""\\]{1,100})""\s*:\s*""(?<value>(?:[^""\\]|\\.)*)""")]
    private static partial Regex JsonStringProperty();

    /// <summary>Connector types whose requests may carry credentials (and use connections).</summary>
    public static readonly string[] CallTypes = ["http", "soap"];

    public static bool IsCredentialHeader(string name) => HeaderName().IsMatch(name);

    private static readonly HashSet<string> ValueWords =
        ["password", "passwd", "pwd", "pass", "passcode", "pin", "secret", "token", "apikey", "accesskey", "privatekey", "credential", "credentials", "signature"];

    /// <summary>
    /// Whether a query parameter, envelope element or body property holds a credential: its last word (camelCase, -, _ and .
    /// separate words) or its last two words together are one of <see cref="ValueWords"/> — Password, user_pwd, access-token,
    /// apiKey, ClientSecret, cardPin; not «key», «bypass» or «spinner».
    /// </summary>
    public static bool IsCredentialValueName(string name)
    {
        var words = Regex.Replace(name.Trim(), "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant()
            .Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        return ValueWords.Contains(words[^1]) || words.Length > 1 && ValueWords.Contains(words[^2] + words[^1]);
    }

    /// <summary>A credential found in a connector: where (header | userinfo | query | envelope | body), its name, the literal.</summary>
    public sealed record Finding(string Where, string Name, string Literal)
    {
        /// <summary>The place in Persian, for lint messages.</summary>
        public string Place => Where switch
        {
            "header" => $"سرآیند «{Name}»",
            "userinfo" => "نام کاربری و گذرواژهٔ درون نشانی",
            "query" => $"پارامتر «{Name}» نشانی",
            "envelope" => $"مقدار «{Name}» در پاکت SOAP",
            "body" => $"مقدار «{Name}» در بدنهٔ درخواست",
            _ => $"«{Name}»",
        };
    }

    /// <summary>The credentials typed into a connector's configuration (none for connectors that do not call out).</summary>
    public static List<Finding> Find(JsonObject? connector)
    {
        var found = new List<Finding>();
        if (connector is null || !CallTypes.Contains(Str(connector, "type"))) return found;
        Scan((JsonObject)connector.DeepClone(), f => { found.Add(f); return null; });
        return found;
    }

    /// <summary>
    /// Takes the credentials out of a connector's configuration (in place): each literal is replaced with the placeholder
    /// <paramref name="place"/> returns for it; a URL's user name and password (<paramref name="place"/> sees them too, as
    /// «user:password») are removed whatever it returns. Returns what was taken out.
    /// </summary>
    public static List<Finding> Move(JsonObject connector, Func<Finding, string> place)
    {
        var moved = new List<Finding>();
        if (!CallTypes.Contains(Str(connector, "type"))) return moved;
        Scan(connector, f =>
        {
            moved.Add(f);
            var placeholder = place(f);
            return f.Where == "userinfo" ? "" : placeholder;
        });
        return moved;
    }

    /// <summary>The names of <c>{{secret.name}}</c> placeholders in the request parts of a connector.</summary>
    public static SortedSet<string> SecretNames(JsonObject? connector)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (connector is null) return names;
        foreach (var text in RequestTexts(connector))
            foreach (Match m in SecretPlaceholder().Matches(text)) names.Add(m.Groups[1].Value);
        return names;
    }

    /// <summary>The texts of a connector that are sent: URL, header values, body and envelope.</summary>
    public static IEnumerable<string> RequestTexts(JsonObject c)
    {
        if (Str(c, "url") is { } url) yield return url;
        if (c["headers"] is JsonObject headers)
            foreach (var (_, v) in headers)
                if (v is JsonValue jv && jv.TryGetValue<string>(out var s)) yield return s;
        if (c["body"] is JsonObject or JsonArray) yield return c["body"]!.ToJsonString();
        else if (Str(c, "body") is { } body) yield return body;
        if (Str(c, "envelope") is { } env) yield return env;
    }

    /// <summary>A secret value's placeholder.</summary>
    public static string Placeholder(string name) => "{{secret." + name + "}}";

    /// <summary>An identifier for a secret value from the name of the header, parameter or element it came from.</summary>
    public static string SecretName(string from)
    {
        var sb = new StringBuilder();
        foreach (var ch in from.Trim())
            sb.Append(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' ? char.ToLowerInvariant(ch) : '_');
        var s = Regex.Replace(sb.ToString(), "_+", "_").Trim('_');
        if (s.Length == 0) s = "secret";
        if (char.IsDigit(s[0])) s = "s_" + s;
        return s.Length > 40 ? s[..40] : s;
    }

    // ------------------------------------------------------------------------------------------ scanning

    /// <summary>Visits every credential literal; a non-null answer of <paramref name="replace"/> takes its place in the configuration.</summary>
    private static void Scan(JsonObject c, Func<Finding, string?> replace)
    {
        if (c["headers"] is JsonObject headers)
            foreach (var name in headers.Select(h => h.Key).ToList())
            {
                if (!IsCredentialHeader(name) || headers[name] is not JsonValue hv || !hv.TryGetValue<string>(out var value)) continue;
                var (text, changed) = Literals(value, run => run, (core, raw) => replace(new Finding("header", name, core)), schemeFirst: true);
                if (changed) headers[name] = text;
            }
        if (Str(c, "url") is { } url)
        {
            var newUrl = url;
            var ui = UserInfo().Match(newUrl);
            if (ui.Success && HasLiteral(ui.Groups["info"].Value))
            {
                var info = ui.Groups["info"].Value;
                var r = replace(new Finding("userinfo", "userinfo", Uri.UnescapeDataString(info)));
                if (r is not null) newUrl = ui.Groups["scheme"].Value + newUrl[(ui.Length)..];
            }
            newUrl = Query(newUrl, replace);
            if (newUrl != url) c["url"] = newUrl;
        }
        if (Str(c, "envelope") is { } envelope)
        {
            var changed = false;
            var result = XmlElement().Replace(envelope, m =>
            {
                var local = m.Groups["local"].Value;
                if (!IsCredentialValueName(local)) return m.Value;
                var (text, ch) = Literals(m.Groups["text"].Value, WebUtility.HtmlDecode, (core, _) => replace(new Finding("envelope", local, core)), schemeFirst: false);
                if (!ch) return m.Value;
                changed = true;
                var g = m.Groups["text"];
                return m.Value[..(g.Index - m.Index)] + text + m.Value[(g.Index - m.Index + g.Length)..];
            });
            if (changed) c["envelope"] = result;
        }
        var body = c["body"] is JsonObject or JsonArray ? c["body"]!.ToJsonString() : Str(c, "body");
        if (body is not null)
        {
            var changed = false;
            var result = JsonStringProperty().Replace(body, m =>
            {
                var name = m.Groups["name"].Value;
                var raw = m.Groups["value"].Value;
                if (!IsCredentialValueName(name) || raw.Contains("{{") || !HasLiteral(raw)) return m.Value;
                string plain;
                try { plain = JsonSerializer.Deserialize<string>("\"" + raw + "\"") ?? ""; }
                catch (JsonException) { plain = raw; }
                var r = replace(new Finding("body", name, plain));
                if (r is null) return m.Value;
                changed = true;
                var g = m.Groups["value"];
                // the quotes go too: a placeholder in a JSON body is written without them (it is inserted as JSON)
                return m.Value[..(g.Index - 1 - m.Index)] + r + m.Value[(g.Index + g.Length + 1 - m.Index)..];
            });
            if (changed) c["body"] = result;
        }
    }

    /// <summary>Credential query parameters of a URL template.</summary>
    private static string Query(string url, Func<Finding, string?> replace)
    {
        var q = url.IndexOf('?');
        if (q < 0) return url;
        var hash = url.IndexOf('#', q);
        var query = hash < 0 ? url[(q + 1)..] : url[(q + 1)..hash];
        var parts = query.Split('&');
        var changed = false;
        for (var i = 0; i < parts.Length; i++)
        {
            var eq = parts[i].IndexOf('=');
            if (eq <= 0) continue;
            var name = Uri.UnescapeDataString(parts[i][..eq]);
            if (!IsCredentialValueName(name)) continue;
            var (text, ch) = Literals(parts[i][(eq + 1)..], Uri.UnescapeDataString, (core, _) => replace(new Finding("query", name, core)), schemeFirst: false);
            if (!ch) continue;
            parts[i] = parts[i][..(eq + 1)] + text;
            changed = true;
        }
        if (!changed) return url;
        return url[..(q + 1)] + string.Join('&', parts) + (hash < 0 ? "" : url[hash..]);
    }

    /// <summary>
    /// The literal runs of a template (the text between placeholders) that carry credential material: an authentication
    /// scheme word at the start and the white space around a run stay; what is left (with a letter or a digit in it, not
    /// counting a header's «name=» whose value is a placeholder, as in <c>sid={{sid}}</c>) is the credential.
    /// <paramref name="decode"/> turns a run into the plain value (URL or XML escaping).
    /// </summary>
    private static (string Text, bool Changed) Literals(string template, Func<string, string> decode, Func<string, string, string?> replace, bool schemeFirst)
    {
        var sb = new StringBuilder();
        var changed = false;
        var pos = 0;
        var first = true;
        foreach (Match? m in Placeholder().Matches(template).Cast<Match?>().Append(null))
        {
            var end = m?.Index ?? template.Length;
            var run = template[pos..end];
            var keepStart = 0;
            if (first && schemeFirst && AuthScheme().Match(run) is { Success: true } scheme) keepStart = scheme.Length;
            var lead = keepStart;
            while (lead < run.Length && char.IsWhiteSpace(run[lead])) lead++;
            var trail = run.Length;
            while (trail > lead && char.IsWhiteSpace(run[trail - 1])) trail--;
            var core = run[lead..trail];
            var material = schemeFirst && m is not null ? NameBeforePlaceholder().Replace(core, "") : core;
            if (material.Any(char.IsLetterOrDigit) && replace(decode(core), core) is { } r)
            {
                sb.Append(run[..lead]).Append(r).Append(run[trail..]);
                changed = true;
            }
            else sb.Append(run);
            if (m is not null) sb.Append(m.Value);
            pos = m is null ? end : m.Index + m.Length;
            first = false;
        }
        return (sb.ToString(), changed);
    }

    private static bool HasLiteral(string template) => Placeholder().Replace(template, "").Any(char.IsLetterOrDigit);

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>A template up to its first placeholder (what is known before the case's values come in).</summary>
    public static string StaticPrefix(string? template)
    {
        if (string.IsNullOrEmpty(template)) return "";
        var i = template.IndexOf("{{", StringComparison.Ordinal);
        return i < 0 ? template : template[..i];
    }
}

/// <summary>Where a call through a connection may go: the connection's credentials are sent only under its base URL.</summary>
public static class ConnectionUrls
{
    /// <summary>
    /// The URL a call through the connection goes to: a relative one under the base URL, an absolute one only when it stays
    /// at the base's scheme, host, port and path (dot segments resolved first). Null when it leaves them.
    /// </summary>
    public static Uri? Within(Uri baseUri, string rendered)
    {
        Uri? target;
        if (Uri.TryCreate(rendered, UriKind.Absolute, out var abs) && abs.Scheme is "http" or "https") target = abs;
        else if (rendered.Contains("://", StringComparison.Ordinal)) return null;
        else
        {
            var b = baseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
            var joined = rendered.StartsWith('?') ? b + rendered : rendered.Length == 0 ? b : b + "/" + rendered.TrimStart('/');
            if (!Uri.TryCreate(joined, UriKind.Absolute, out target)) return null;
        }
        if (!string.Equals(target.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(target.IdnHost, baseUri.IdnHost, StringComparison.OrdinalIgnoreCase) || target.Port != baseUri.Port || !string.IsNullOrEmpty(target.UserInfo))
            return null;
        var prefix = baseUri.AbsolutePath.TrimEnd('/');
        var path = target.AbsolutePath;
        return prefix.Length == 0 || path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal) ? target : null;
    }
}
