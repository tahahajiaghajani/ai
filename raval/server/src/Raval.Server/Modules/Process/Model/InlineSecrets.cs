using System.Globalization;
using System.Net;
using System.Security;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Expressions;
using Raval.Modules.Bpm.Connectors;

namespace Raval.Modules.Bpm.Model;

/// <summary>
/// Credentials typed into a model («inline»): a header that carries one (Authorization, X-Api-Key, Cookie, any «…-Key» of
/// a client …) with text written into its value, a user name and password in a URL, a query parameter, SOAP envelope
/// element or JSON body property named like a credential (password, token, secret, apiKey, pin …) with a value written into
/// the model. Models never keep them: credentials live in named connections (<c>connector.connection</c>), and a request
/// reaches them through the connection's own authentication and headers or a <c>{{secret.name}}</c> placeholder.
/// <para>
/// At such a place only a value that comes from the case or the connection at run time is fine: a placeholder that reads one
/// (<see cref="ReadsValue"/>: <c>Bearer {{loginToken}}</c>, <c>{{secret.apiKey}}</c>, <c>{{toNumber(secret.pin)}}</c>). Text
/// between placeholders is written into the model, and so is every other placeholder's expression — <c>{{'eyJ…'}}</c> sends
/// the literal (<see cref="Templates.Render"/> evaluates it), <c>{{'Bearer ' + coalesce(t, 'eyJ…')}}</c> holds one. The
/// request's structure (&amp;, =, @, &lt;, quotes) is read around placeholders, never inside one, and a name a placeholder
/// writes (<c>?{{'apikey'}}=…</c>) is read as a credential's name.
/// </para>
/// <see cref="Move"/> takes them out (the one-time move of stored models); <see cref="Find"/> reports them (lint).
/// </summary>
public static partial class InlineSecrets
{
    /// <summary>Header names that carry credentials (and those whose last word is «key», <see cref="IsCredentialHeader"/>).</summary>
    [GeneratedRegex(@"auth|token|secret|passw|pwd|api[-_]?key|access[-_]?key|private[-_]?key|credential|cookie|session|signature", RegexOptions.IgnoreCase)]
    public static partial Regex HeaderName();

    [GeneratedRegex(@"^toNumber\s*\(\s*(?<path>[^()]*?)\s*\)$")]
    private static partial Regex ToNumberOf();

    [GeneratedRegex(@"^(?:Basic|Bearer|Token|Digest|Negotiate|NTLM|ApiKey|Api-Key|SSWS|Key)(?=\s)", RegexOptions.IgnoreCase)]
    private static partial Regex AuthScheme();

    // on the masked URL: the user name and password before the host
    [GeneratedRegex(@"^(?<scheme>[A-Za-z][A-Za-z0-9+.-]*://)(?<info>[^/?#@]*)@")]
    private static partial Regex UserInfo();

    /// <summary>The «name=» a header's run ends with when a placeholder gives its value (<c>sid={{sid}}</c>): a name, not material.</summary>
    [GeneratedRegex(@"(?<![^\s;,])[A-Za-z][A-Za-z0-9_.-]*=$")]
    private static partial Regex NameBeforePlaceholder();

    // on the masked envelope: an element (its name possibly written by placeholders) and its text — characters, CDATA
    // sections, comments and processing instructions — up to its end tag
    [GeneratedRegex(@"<(?<tag>(?:[\w.\uE000-]+:)?(?<local>[\w.\uE000-]+))(?<attrs>\s[^<>]*)?>(?<text>(?:[^<]|<!\[CDATA\[.*?\]\]>|<!--.*?-->|<\?.*?\?>)*)</[^<>]*>", RegexOptions.Singleline)]
    private static partial Regex XmlElement();

    [GeneratedRegex(@"<!\[CDATA\[(?<cdata>.*?)\]\]>|<!--.*?-->|<\?.*?\?>", RegexOptions.Singleline)]
    private static partial Regex XmlMarkup();

    // on the masked body: a string that names nothing (skipped whole), or a property — its name quoted or written by a
    // placeholder, its value a string or bare (a number, true/false/null, placeholders)
    [GeneratedRegex(@"""(?:[^""\\]|\\.)*""(?!\s*:)|(?:""(?<name>[^""\\]{1,100})""|(?<name>\uE000+))\s*:\s*(?:""(?<value>(?:[^""\\]|\\.)*)""|(?<bare>[^\s,{}\[\]""]+))")]
    private static partial Regex JsonProperty();

    [GeneratedRegex(@"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$")]
    private static partial Regex JsonNumber();

    /// <summary>Connector types whose requests may carry credentials (and use connections).</summary>
    public static readonly string[] CallTypes = ["http", "soap"];

    /// <summary>Keys that name a request, a message or a record rather than a client: Idempotency-Key, X-Partition-Key, Sec-WebSocket-Key …</summary>
    private static readonly HashSet<string> NotClientKeys =
        ["idempotency", "idempotence", "partition", "routing", "cache", "dedup", "dedupe", "deduplication", "socket", "websocket", "public", "sort", "correlation", "request", "message", "trace", "tracking", "lock"];

    /// <summary>
    /// Whether a header carries a credential: its name says so (Authorization, X-Auth-Token, Cookie, X-Api-Key …) or its last
    /// word is «key» — a gateway's or a client's key (Ocp-Apim-Subscription-Key, x-functions-key, X-Client-Key) — unless that
    /// key names a request or a record (Idempotency-Key, X-Partition-Key).
    /// </summary>
    public static bool IsCredentialHeader(string name)
    {
        if (HeaderName().IsMatch(name)) return true;
        var words = Words(name);
        return words.Length > 0 && words[^1] == "key" && !(words.Length > 1 && NotClientKeys.Contains(words[^2]));
    }

    private static readonly HashSet<string> ValueWords =
    [
        "password", "passwd", "pwd", "pass", "passcode", "pin", "secret", "token", "apikey", "accesskey", "privatekey", "credential", "credentials", "signature",
        "subscriptionkey", "clientkey", "functionkey", "functionskey", "appkey", "authkey", "secretkey", "consumerkey", "masterkey", "signingkey",
    ];

    /// <summary>
    /// Whether a query parameter, envelope element or body property holds a credential: its last word (camelCase, -, _ and .
    /// separate words) or its last two words together are one of <see cref="ValueWords"/> — Password, user_pwd, access-token,
    /// apiKey, ClientSecret, cardPin, subscriptionKey; not «key», «bypass» or «spinner».
    /// </summary>
    public static bool IsCredentialValueName(string name)
    {
        var words = Words(name);
        if (words.Length == 0) return false;
        return ValueWords.Contains(words[^1]) || words.Length > 1 && ValueWords.Contains(words[^2] + words[^1]);
    }

    private static string[] Words(string name) =>
        Regex.Replace(name.Trim(), "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant().Split(['-', '_', '.', ' '], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Whether a placeholder's expression only reads a value the case or the connection holds at run time: a variable path
    /// (<c>loginToken</c>, <c>response.body.token</c>, <c>secret.apiKey</c> — <see cref="Templates.Render"/> reads it itself) or
    /// <c>toNumber(</c>one<c>)</c> (a secret sent as a JSON number). Any other expression is evaluated, and what it is written
    /// of — <c>'eyJ…'</c>, <c>'Bearer ' + t</c> — is written into the model.
    /// </summary>
    public static bool ReadsValue(string expression)
    {
        var e = expression.Trim();
        if (Templates.IsPath(e)) return true;
        var m = ToNumberOf().Match(e);
        return m.Success && m.Groups["path"].Length > 0 && Templates.IsPath(m.Groups["path"].Value);
    }

    /// <summary>
    /// A credential found in a connector: where (header | userinfo | query | envelope | body), its name, the credential
    /// itself — null when a placeholder computes it from the case's values (not known before the case runs: the move cannot
    /// take it out) — whether a placeholder's expression holds it, and whether it is a JSON number (a PIN written as 4321).
    /// </summary>
    public sealed record Finding(string Where, string Name, string? Literal, bool Expression = false, bool Number = false)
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

    /// <summary>
    /// The credentials typed into a connector's configuration (none for connectors that do not call out). With
    /// <paramref name="constants"/>, a placeholder written only of literals (<c>{{'eyJ…'}}</c>) gives its value as the
    /// finding's literal (the move needs it); without, its literal is null.
    /// </summary>
    public static List<Finding> Find(JsonObject? connector, ExpressionEngine? constants = null)
    {
        var found = new List<Finding>();
        if (connector is null || !CallTypes.Contains(Str(connector, "type"))) return found;
        Scan((JsonObject)connector.DeepClone(), f => { found.Add(f); return null; }, constants);
        return found;
    }

    /// <summary>
    /// Takes the credentials out of a connector's configuration (in place): each one is replaced with the placeholder
    /// <paramref name="place"/> returns for it (a placeholder written only of literals goes whole); a URL's user name and
    /// password (<paramref name="place"/> sees them too, as «user:password») are removed whatever it returns. A credential
    /// computed from the case's values (literal null) is left where it is. Returns what was found.
    /// </summary>
    public static List<Finding> Move(JsonObject connector, Func<Finding, string> place, ExpressionEngine? constants = null)
    {
        var moved = new List<Finding>();
        if (!CallTypes.Contains(Str(connector, "type"))) return moved;
        Scan(connector, f =>
        {
            moved.Add(f);
            if (f.Literal is null) return null;
            var placeholder = place(f);
            return f.Where == "userinfo" ? "" : placeholder;
        }, constants);
        return moved;
    }

    /// <summary>The names of the secret values (<c>{{secret.name}}</c>, <c>{{toNumber(secret.name)}}</c>) the request parts of a connector read.</summary>
    public static SortedSet<string> SecretNames(JsonObject? connector)
    {
        var names = new SortedSet<string>(StringComparer.Ordinal);
        if (connector is null) return names;
        foreach (var text in RequestTexts(connector))
            foreach (Match m in Templates.Placeholders.Matches(text))
                if (SecretRead(m.Groups[1].Value) is { } name) names.Add(name);
        return names;
    }

    private static string? SecretRead(string expression)
    {
        var e = expression.Trim();
        if (ToNumberOf().Match(e) is { Success: true } m) e = m.Groups["path"].Value;
        var parts = e.Split('.');
        return parts.Length == 2 && parts[0] == "secret" && JsonVars.IsIdentifier(parts[1]) ? parts[1] : null;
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

    /// <summary>A secret value's placeholder; a number's (a PIN the body sent as a JSON number) reads it as one.</summary>
    public static string Placeholder(string name, bool number = false) => number ? "{{toNumber(secret." + name + ")}}" : "{{secret." + name + "}}";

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

    /// <summary>A placeholder's characters in a masked text (<see cref="Masked"/>).</summary>
    private const char Mask = '\uE000';

    /// <summary>The text with each placeholder's characters replaced by <see cref="Mask"/> (the same length, so positions
    /// agree): the structure around placeholders is read on it, never a character inside an expression.</summary>
    private static string Masked(string text) => Templates.Placeholders.Replace(text, m => new string(Mask, m.Length));

    /// <summary>A hit: the plain credential (null when computed from the case), whether a placeholder holds it, whether it
    /// is a JSON number; answers what takes its place (null: nothing changes).</summary>
    private delegate string? Hit(string? literal, bool expression, bool number);

    /// <summary>Visits every credential; a non-null answer of <paramref name="replace"/> takes its place in the configuration.</summary>
    private static void Scan(JsonObject c, Func<Finding, string?> replace, ExpressionEngine? constants)
    {
        if (c["headers"] is JsonObject headers)
            foreach (var name in headers.Select(h => h.Key).ToList())
            {
                if (!IsCredentialHeader(name) || headers[name] is not JsonValue hv || !hv.TryGetValue<string>(out var value)) continue;
                var (text, changed) = Literals(value, s => s, header: true, json: false, constants,
                    (literal, expression, _) => replace(new Finding("header", name, literal, expression)));
                if (changed) headers[name] = text;
            }
        if (Str(c, "url") is { } url)
        {
            var newUrl = Query(UserInfoOf(url, replace, constants), replace, constants);
            if (newUrl != url) c["url"] = newUrl;
        }
        if (Str(c, "envelope") is { } envelope && Envelope(envelope, replace, constants) is { } newEnvelope) c["envelope"] = newEnvelope;
        var body = c["body"] is JsonObject or JsonArray ? c["body"]!.ToJsonString() : Str(c, "body");
        if (body is not null && Body(body, replace, constants) is { } newBody) c["body"] = newBody;
    }

    /// <summary>A URL's user name and password (anything but placeholders that read a value is a credential).</summary>
    private static string UserInfoOf(string url, Func<Finding, string?> replace, ExpressionEngine? constants)
    {
        var ui = UserInfo().Match(Masked(url));
        if (!ui.Success) return url;
        var g = ui.Groups["info"];
        var info = url.Substring(g.Index, g.Length);
        bool found = false, typed = false;
        Literals(info, Uri.UnescapeDataString, header: false, json: false, constants, (_, expression, _) =>
        {
            found = true;
            typed |= !expression;
            return null;
        });
        if (!found) return url;
        // the mover makes them the connection's basic authentication: known only when the placeholders are literals
        var plain = Resolve(info, constants, Uri.EscapeDataString) is { } resolved ? Uri.UnescapeDataString(resolved) : null;
        var r = replace(new Finding("userinfo", "userinfo", plain, Expression: !typed));
        return r is null ? url : ui.Groups["scheme"].Value + url[ui.Length..];
    }

    /// <summary>Credential query parameters of a URL template.</summary>
    private static string Query(string url, Func<Finding, string?> replace, ExpressionEngine? constants)
    {
        var masked = Masked(url);
        var q = masked.IndexOf('?');
        if (q < 0) return url;
        var hash = masked.IndexOf('#', q);
        var end = hash < 0 ? url.Length : hash;
        var sb = new StringBuilder(url[..(q + 1)]);
        var changed = false;
        for (var start = q + 1; ;)
        {
            var amp = masked.IndexOf('&', start, end - start);
            var stop = amp < 0 ? end : amp;
            var part = url[start..stop];
            var eq = masked.IndexOf('=', start, stop - start) - start;
            if (eq > 0)
            {
                var rawName = part[..eq];
                // a name a placeholder writes may be any name: its value must come from the case
                var written = masked.AsSpan(start, eq).Contains(Mask);
                var name = written ? rawName : Uri.UnescapeDataString(rawName);
                if (written || IsCredentialValueName(name))
                {
                    var (text, ch) = Literals(part[(eq + 1)..], Uri.UnescapeDataString, header: false, json: false, constants,
                        (literal, expression, _) => replace(new Finding("query", name, literal, expression)));
                    if (ch)
                    {
                        part = part[..(eq + 1)] + text;
                        changed = true;
                    }
                }
            }
            sb.Append(part);
            if (amp < 0) break;
            sb.Append('&');
            start = amp + 1;
        }
        if (!changed) return url;
        return sb.Append(url[end..]).ToString();
    }

    /// <summary>Credential elements of a SOAP envelope; null when nothing changed.</summary>
    private static string? Envelope(string envelope, Func<Finding, string?> replace, ExpressionEngine? constants)
    {
        var masked = Masked(envelope);
        var sb = new StringBuilder();
        var pos = 0;
        var changed = false;
        foreach (Match m in XmlElement().Matches(masked))
        {
            var lg = m.Groups["local"];
            var local = envelope.Substring(lg.Index, lg.Length);
            if (!lg.Value.Contains(Mask) && !IsCredentialValueName(local)) continue;
            var g = m.Groups["text"];
            var text = XmlText(envelope.Substring(g.Index, g.Length), masked.Substring(g.Index, g.Length));
            var (newText, ch) = Literals(text, WebUtility.HtmlDecode, header: false, json: false, constants,
                (literal, expression, _) => replace(new Finding("envelope", local, literal, expression)));
            if (!ch) continue;
            sb.Append(envelope, pos, g.Index - pos).Append(newText);
            pos = g.Index + g.Length;
            changed = true;
        }
        if (!changed) return null;
        return sb.Append(envelope, pos, envelope.Length - pos).ToString();
    }

    /// <summary>An element's text as plain XML text: comments and processing instructions dropped, CDATA sections written as
    /// escaped text (the placeholders in them as they are).</summary>
    private static string XmlText(string text, string masked)
    {
        if (!text.Contains('<')) return text;
        var sb = new StringBuilder();
        var pos = 0;
        foreach (Match m in XmlMarkup().Matches(masked))
        {
            sb.Append(text, pos, m.Index - pos);
            if (m.Groups["cdata"] is { Success: true } g)
                for (var i = g.Index; i < g.Index + g.Length; i++)
                    sb.Append(masked[i] == Mask ? text[i].ToString() : SecurityElement.Escape(text[i].ToString()));
            pos = m.Index + m.Length;
        }
        return sb.Append(text, pos, text.Length - pos).ToString();
    }

    /// <summary>Credential properties of a JSON body template; null when nothing changed.</summary>
    private static string? Body(string body, Func<Finding, string?> replace, ExpressionEngine? constants)
    {
        var masked = Masked(body);
        var sb = new StringBuilder();
        var pos = 0;
        var changed = false;
        foreach (Match m in JsonProperty().Matches(masked))
        {
            var ng = m.Groups["name"];
            if (!ng.Success) continue; // a string that names nothing
            var name = body.Substring(ng.Index, ng.Length);
            if (!ng.Value.Contains(Mask) && !IsCredentialValueName(name)) continue;
            Group g;
            string text;
            bool ch;
            if (m.Groups["value"] is { Success: true } vg && !vg.Value.Contains(Mask))
            {
                // a string written whole: the credential is the string, and its quotes go with it (a placeholder in a JSON
                // body is written without them: it is inserted as JSON)
                var raw = body.Substring(vg.Index, vg.Length);
                var plain = JsonUnescape(raw);
                if (!plain.Any(char.IsLetterOrDigit) || replace(new Finding("body", name, plain)) is not { } r) continue;
                sb.Append(body, pos, vg.Index - 1 - pos).Append(r);
                pos = vg.Index + vg.Length + 1;
                changed = true;
                continue;
            }
            if (m.Groups["value"].Success)
            {
                g = m.Groups["value"];
                (text, ch) = Literals(body.Substring(g.Index, g.Length), JsonUnescape, header: false, json: false, constants,
                    (literal, expression, _) => replace(new Finding("body", name, literal, expression)));
            }
            else
            {
                g = m.Groups["bare"];
                (text, ch) = Literals(body.Substring(g.Index, g.Length), s => s, header: false, json: true, constants,
                    (literal, expression, number) => replace(new Finding("body", name, literal, expression, number)));
            }
            if (!ch) continue;
            sb.Append(body, pos, g.Index - pos).Append(text);
            pos = g.Index + g.Length;
            changed = true;
        }
        if (!changed) return null;
        return sb.Append(body, pos, body.Length - pos).ToString();
    }

    private static string JsonUnescape(string raw)
    {
        try { return JsonSerializer.Deserialize<string>("\"" + raw + "\"") ?? ""; }
        catch (JsonException) { return raw; }
    }

    /// <summary>
    /// The credential material of a template at a place that holds a credential, each passed to <paramref name="hit"/>:
    /// the literal runs (the text between placeholders — an authentication scheme word at the start of a header and the
    /// white space around a run stay; what is left with a letter or a digit in it is the credential, not counting a header's
    /// «name=» whose value is a placeholder, as in <c>sid={{sid}}</c>; in a bare JSON value true, false and null are no
    /// credential, a number is) and every placeholder that does more than read a value (<see cref="ReadsValue"/>), whose
    /// expression is written into the model too. <paramref name="decode"/> turns a run into the plain value (URL, XML or
    /// JSON escaping).
    /// </summary>
    private static (string Text, bool Changed) Literals(string template, Func<string, string> decode, bool header, bool json, ExpressionEngine? constants, Hit hit)
    {
        var sb = new StringBuilder();
        var changed = false;
        var pos = 0;
        var first = true;
        foreach (Match? m in Templates.Placeholders.Matches(template).Cast<Match?>().Append(null))
        {
            var end = m?.Index ?? template.Length;
            var run = template[pos..end];
            var keepStart = 0;
            if (first && header && AuthScheme().Match(run) is { Success: true } scheme) keepStart = scheme.Length;
            var lead = keepStart;
            while (lead < run.Length && char.IsWhiteSpace(run[lead])) lead++;
            var trail = run.Length;
            while (trail > lead && char.IsWhiteSpace(run[trail - 1])) trail--;
            var core = run[lead..trail];
            var plain = decode(core);
            var material = header && m is not null ? NameBeforePlaceholder().Replace(core, "") : plain;
            var number = json && JsonNumber().IsMatch(core);
            if (json && core is "true" or "false" or "null") material = "";
            // a number the move keeps a number only when it is exactly one (a whole number of at most 15 digits)
            string? literal = number && !(core.TrimStart('-').Length <= 15 && long.TryParse(core, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) ? null : plain;
            if (material.Any(char.IsLetterOrDigit) && hit(literal, false, number) is { } r)
            {
                sb.Append(run[..lead]).Append(r).Append(run[trail..]);
                changed = true;
            }
            else sb.Append(run);
            if (m is not null)
            {
                var expression = m.Groups[1].Value;
                if (!ReadsValue(expression) && hit(ConstantText(expression, constants, out var constantNumber), true, json && constantNumber) is { } p)
                {
                    sb.Append(p);
                    changed = true;
                }
                else sb.Append(m.Value);
            }
            pos = m is null ? end : m.Index + m.Length;
            first = false;
        }
        return (sb.ToString(), changed);
    }

    /// <summary>A template with each placeholder written as the text it gives (escaped with <paramref name="escape"/>); null
    /// when one is not written only of literals (its value is not known before the case runs).</summary>
    private static string? Resolve(string template, ExpressionEngine? constants, Func<string, string> escape)
    {
        var known = true;
        var text = Templates.Placeholders.Replace(template, m =>
        {
            if (ConstantText(m.Groups[1].Value, constants, out _) is { } t) return escape(t);
            known = false;
            return m.Value;
        });
        return known ? text : null;
    }

    /// <summary>The text a placeholder written only of literals gives (<c>'eyJ…'</c>, <c>"k-" + "1"</c>, <c>4321</c>) and
    /// whether it is a number; null for any other expression (it names a variable, a helper or a keyword).</summary>
    private static string? ConstantText(string expression, ExpressionEngine? constants, out bool number)
    {
        number = false;
        if (constants is null || !OnlyLiterals(expression)) return null;
        JsonNode? v;
        try { v = constants.Evaluate(expression, new Dictionary<string, JsonNode?>()); }
        catch (ExpressionException) { return null; }
        number = v is JsonValue jv && jv.GetValueKind() == JsonValueKind.Number;
        return Templates.Text(v);
    }

    /// <summary>Whether an expression is written only of string and number literals and operators — nothing it names (a
    /// variable, a helper, a keyword) and no template literal with a substitution.</summary>
    private static bool OnlyLiterals(string e)
    {
        for (var i = 0; i < e.Length; i++)
        {
            var ch = e[i];
            if (ch is '\'' or '"' or '`')
            {
                var j = i + 1;
                for (; j < e.Length && e[j] != ch; j++)
                    if (e[j] == '\\') j++;
                    else if (ch == '`' && e[j] == '$' && j + 1 < e.Length && e[j + 1] == '{') return false;
                if (j >= e.Length) return false;
                i = j;
            }
            else if (char.IsAsciiDigit(ch) || ch == '.' && i + 1 < e.Length && char.IsAsciiDigit(e[i + 1]))
                while (i + 1 < e.Length && (char.IsAsciiHexDigit(e[i + 1]) || e[i + 1] is '.' or '_' or 'x' or 'X' or 'o' or 'O' or 'n')) i++;
            else if (char.IsLetter(ch) || ch is '_' or '$' or '\\' || char.IsLetterOrDigit(ch)) return false;
        }
        return true;
    }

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
    public static Uri? Within(Uri baseUri, string rendered) => Within(baseUri, rendered, out _);

    /// <summary>As <see cref="Within(Uri, string)"/>; <paramref name="encoded"/> tells a URL refused for what its path holds
    /// (an encoded slash, backslash, dot or percent sign, or a backslash: a case's value with a slash rendered into the
    /// path) from one that leaves the base.</summary>
    public static Uri? Within(Uri baseUri, string rendered, out bool encoded)
    {
        encoded = false;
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
        // an encoded slash, backslash or dot is a separator or a dot segment to some servers and gateways but not to the
        // check below, and an encoded percent sign is one to a server that decodes twice: such a path is refused
        encoded = path.Contains('\\') || Encoded.Any(e => path.Contains(e, StringComparison.OrdinalIgnoreCase));
        if (encoded) return null;
        return prefix.Length == 0 || path == prefix || path.StartsWith(prefix + "/", StringComparison.Ordinal) ? target : null;
    }

    private static readonly string[] Encoded = ["%2f", "%5c", "%2e", "%25"];
}
