using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Raval.Core.Jobs;

/// <summary>
/// Hides the secrets in job data shown to operators (a job's payload, result and progress): the value of a property
/// whose name ends with a secret's word — <c>password</c>, <c>smtpPassword</c>, <c>client_secret</c>, <c>X-Api-Key</c>,
/// <c>accessToken</c>, <c>credentials</c>, <c>Authorization</c>, <c>pin</c>, <c>رمز_عبور</c> — but not <c>tokenId</c> or
/// <c>passwordPolicy</c>, which name something else; the value beside a <c>name</c> (or <c>key</c>, <c>header</c>) that
/// is such a word, as headers are often listed; and in any text, a connection string's password, the password of a URL,
/// a header line that carries a credential (<c>Authorization: …</c>), a bearer token, a JWT and a secret inside JSON
/// written as text. The data itself is not changed (a copy is).
/// </summary>
public static class SecretMask
{
    public const string Hidden = "••••••";

    /// <summary>Words (lower case, separators removed) that end the name of a secret.</summary>
    private static readonly HashSet<string> Secrets = new(StringComparer.Ordinal)
    {
        "password", "passwd", "pwd", "pass", "passphrase", "secret", "token", "apikey", "credential", "credentials",
        "authorization", "auth", "cookie", "otp", "pin", "cvv", "cvv2", "privatekey", "accesskey", "secretkey", "masterkey",
        "signingkey", "encryptionkey", "sessionkey", "connectionstring",
        "رمز", "رمزعبور", "گذرواژه", "کلمهعبور", "توکن",
    };

    private static readonly string[] NameKeys = ["name", "key", "header"];

    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase;
    private static readonly Regex ConnectionPassword = new(@"\b(password|pwd|passwd)(\s*=\s*)[^;]*", Options);
    private static readonly Regex UrlPassword = new(@"\b([a-z][a-z0-9+.\-]*://[^/\s:@]+:)[^/\s@]+@", Options);
    private static readonly Regex HeaderLine = new(@"\b(authorization|proxy-authorization|x-api-key|api-key|cookie|set-cookie)(\s*:\s*)[^\r\n]+", Options);
    private static readonly Regex BearerToken = new(@"\b(bearer\s+)[A-Za-z0-9\-._~+/]{16,}=*", Options);
    private static readonly Regex Jwt = new(@"\beyJ[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]{5,}\.[A-Za-z0-9_\-]*", RegexOptions.CultureInvariant);
    private static readonly Regex JsonSecret = new(
        @"(""(?:password|passwd|pwd|passphrase|secret|client_?secret|token|access_?token|refresh_?token|api_?key|authorization)""\s*:\s*"")(?:[^""\\]|\\.)*""", Options);

    /// <summary>A masked copy of <paramref name="node"/> (null stays null).</summary>
    public static JsonNode? Mask(JsonNode? node) => node switch
    {
        null => null,
        JsonObject o => MaskObject(o),
        JsonArray a => new JsonArray(a.Select(Mask).ToArray()),
        JsonValue v when v.TryGetValue<string>(out var s) => JsonValue.Create(MaskText(s)),
        _ => node.DeepClone(),
    };

    private static JsonObject MaskObject(JsonObject o)
    {
        // a header written as { name: "X-Api-Key", value: "…" }
        var named = NameKeys.Any(k => o[k] is JsonValue v && v.TryGetValue<string>(out var n) && IsSecretName(n));
        var copy = new JsonObject();
        foreach (var (key, value) in o)
            copy[key] = value is null ? null
                : IsSecretName(key) || (named && key.Equals("value", StringComparison.OrdinalIgnoreCase)) ? JsonValue.Create(Hidden)
                : Mask(value);
        return copy;
    }

    /// <summary>Whether a property's name names a secret: its last word, or its last two words together, is a secret's.</summary>
    public static bool IsSecretName(string name)
    {
        var words = Words(name);
        if (words.Count == 0) return false;
        return Secrets.Contains(words[^1]) || (words.Count > 1 && Secrets.Contains(words[^2] + words[^1]));
    }

    /// <summary>The words of a name: camelCase and PascalCase humps, and what separators (<c>_ - . space</c>, ZWNJ) part.</summary>
    internal static List<string> Words(string name)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        void Flush()
        {
            if (word.Length > 0) words.Add(word.ToString());
            word.Clear();
        }
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (!char.IsLetterOrDigit(ch)) { Flush(); continue; }
            // a capital starts a word after a small letter or a digit, and ends a run of capitals before a small letter (APIKey)
            if (char.IsUpper(ch) && word.Length > 0 && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])))) Flush();
            word.Append(char.ToLowerInvariant(ch));
        }
        Flush();
        return words;
    }

    /// <summary>Text with the secrets it carries hidden.</summary>
    public static string MaskText(string text)
    {
        if (text.Length < 8) return text;
        text = JsonSecret.Replace(text, m => m.Groups[1].Value + Hidden + "\"");
        text = HeaderLine.Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + Hidden);
        text = ConnectionPassword.Replace(text, m => m.Groups[1].Value + m.Groups[2].Value + Hidden);
        text = UrlPassword.Replace(text, m => m.Groups[1].Value + Hidden + "@");
        text = BearerToken.Replace(text, m => m.Groups[1].Value + Hidden);
        return Jwt.Replace(text, Hidden);
    }
}
