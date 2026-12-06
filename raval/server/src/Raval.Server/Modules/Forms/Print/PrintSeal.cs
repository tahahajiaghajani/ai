using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.App;
using Raval.Core.Http;
using Raval.Modules.Forms.Services;

namespace Raval.Modules.Forms.Print;

/// <summary>
/// The hash a record's print carries in its verification QR: an HMAC-SHA256 of the record version — its form, id, version,
/// form version, number, status and data, written canonically (keys in ordinal order, strings escaped only where JSON must) —
/// under a key derived (HKDF-SHA256) from the server's master key (raval.json <c>security.masterKey</c>), so it reveals nothing
/// of the data (a guessed value cannot be checked against it) and only this server makes it. The token of a print is its id
/// and the hash's first 16 bytes, base64url: <c>/verify/{token}</c> finds the print and compares the hash in fixed time.
/// </summary>
public sealed class PrintSeal
{
    private const int TokenHashBytes = 16;
    private readonly byte[]? _key;

    public PrintSeal(RavalOptions options)
    {
        if (options.Security.MasterKey is not { Length: > 0 } master) return;
        byte[] masterKey;
        try { masterKey = Convert.FromBase64String(master); }
        catch (FormatException) { throw new InvalidOperationException("security.masterKey in raval.json is not base64."); }
        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, info: "raval/form-prints/v1"u8.ToArray());
        KeyId = Convert.ToHexStringLower(HMACSHA256.HashData(_key, "raval/form-prints-key-id"u8))[..16];
    }

    /// <summary>Names the key without revealing it (kept with every print: another master key reads as such); null without one.</summary>
    public string? KeyId { get; }

    /// <summary>The hash of the record as it is now.</summary>
    public byte[] Hash(RecordRow row)
    {
        if (_key is null)
            throw ApiException.Unavailable("چاپ با کد صحت‌سنجی به کلید اصلی سرور نیاز دارد (security.masterKey در raval.json)؛ با راهبر سامانه تماس بگیرید.", "no_master_key");
        return HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(Canonical(row)));
    }

    /// <summary>The record version as hashed: one line of fields, then the data.</summary>
    public static string Canonical(RecordRow row)
    {
        var sb = new StringBuilder("raval-record/1|");
        sb.Append(row.FormId.ToString("D")).Append('|').Append(row.Id.ToString("D")).Append('|')
          .Append(row.Version.ToString(CultureInfo.InvariantCulture)).Append('|').Append(row.FormVersion.ToString(CultureInfo.InvariantCulture)).Append('|');
        Json(sb, row.Number is null ? null : JsonValue.Create(row.Number));
        sb.Append('|');
        Json(sb, JsonValue.Create(row.Status));
        sb.Append('|');
        Json(sb, row.Data);
        return sb.ToString();
    }

    /// <summary>JSON written one way only: object keys in ordinal order, numbers as stored, strings escaped only where JSON must.</summary>
    private static void Json(StringBuilder sb, JsonNode? node)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject o:
                sb.Append('{');
                var first = true;
                foreach (var (k, v) in o.OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Quote(sb, k);
                    sb.Append(':');
                    Json(sb, v);
                }
                sb.Append('}');
                return;
            case JsonArray a:
                sb.Append('[');
                for (var i = 0; i < a.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    Json(sb, a[i]);
                }
                sb.Append(']');
                return;
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String: Quote(sb, v.GetValue<string>()); return;
                    case JsonValueKind.True: sb.Append("true"); return;
                    case JsonValueKind.False: sb.Append("false"); return;
                    case JsonValueKind.Null: sb.Append("null"); return;
                    default:
                        // a number as the database keeps it (jsonb's own text), not re-read into a double
                        sb.Append(v.TryGetValue<JsonElement>(out var e) ? e.GetRawText() : v.ToJsonString());
                        return;
                }
        }
    }

    private static void Quote(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var ch in s)
        {
            switch (ch)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case < ' ': sb.Append("\\u").Append(((int)ch).ToString("x4", CultureInfo.InvariantCulture)); break;
                default: sb.Append(ch); break;
            }
        }
        sb.Append('"');
    }

    // ------------------------------------------------------------------------------------------------ tokens

    /// <summary>The token of a print: its id (16 bytes) and the hash's first 16 bytes, base64url (43 characters).</summary>
    public static string Token(Guid printId, byte[] hash)
    {
        var bytes = new byte[16 + TokenHashBytes];
        printId.TryWriteBytes(bytes, bigEndian: true, out _);
        hash.AsSpan(0, TokenHashBytes).CopyTo(bytes.AsSpan(16));
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>The print id and hash part of a token; false for anything else (a typo, another site's link).</summary>
    public static bool TryRead(string? token, out Guid printId, out byte[] hashPart)
    {
        printId = Guid.Empty;
        hashPart = [];
        if (string.IsNullOrEmpty(token) || token.Length > 64) return false;
        byte[] bytes;
        try { bytes = Base64Url.DecodeFromChars(token); }
        catch (FormatException) { return false; }
        if (bytes.Length != 16 + TokenHashBytes) return false;
        printId = new Guid(bytes.AsSpan(0, 16), bigEndian: true);
        hashPart = bytes[16..];
        return true;
    }

    /// <summary>Whether a token's hash part is that of the stored hash (in fixed time).</summary>
    public static bool Matches(byte[] stored, byte[] hashPart) =>
        stored.Length >= TokenHashBytes && hashPart.Length == TokenHashBytes && CryptographicOperations.FixedTimeEquals(stored.AsSpan(0, TokenHashBytes), hashPart);
}
