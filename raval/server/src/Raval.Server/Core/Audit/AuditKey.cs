using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Raval.App;
using Raval.Core.Persian;

namespace Raval.Core.Audit;

/// <summary>
/// The key of the audit chain: hash version 3 is an HMAC-SHA256 under it, and it signs retention checkpoints, the point
/// where the chain switched to it and the chain heads people keep. It is derived (HKDF-SHA256) from the server's master
/// key in raval.json (<c>security.masterKey</c>, which also protects the secrets stored in the database), so it is never
/// in the database: whoever can write to the database (the application's own account, a DBA, a restored copy) cannot
/// recompute the chain after changing an event.
/// </summary>
public sealed class AuditKey
{
    private readonly byte[] _key;

    public AuditKey(byte[] masterKey)
    {
        _key = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, info: "raval/audit-chain/v3"u8.ToArray());
        Id = Convert.ToHexStringLower(HMACSHA256.HashData(_key, "raval/audit-key-id"u8))[..16];
    }

    /// <summary>The key of this server's master key, or null when raval.json has none (the chain then stays unkeyed).</summary>
    public static AuditKey? From(RavalOptions? options)
    {
        if (options?.Security.MasterKey is not { Length: > 0 } master) return null;
        try { return new AuditKey(Convert.FromBase64String(master)); }
        catch (FormatException) { throw new InvalidOperationException("security.masterKey in raval.json is not base64."); }
    }

    /// <summary>Names the key without revealing it; stored with every signature, so another master key shows as such.</summary>
    public string Id { get; }

    public byte[] Mac(string text) => HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(text));

    public bool Verify(string text, byte[]? mac) => mac is { Length: 32 } && CryptographicOperations.FixedTimeEquals(Mac(text), mac);
}

/// <summary>The texts the audit key signs, in one place for the sealer, retention, chain heads and every verifier.</summary>
public static class AuditSigned
{
    public static string Hex(byte[]? b) => b is null ? "-" : Convert.ToHexString(b);

    /// <summary>Now, to the microsecond PostgreSQL keeps: a signed time reads the same after a round trip.</summary>
    public static DateTime Now()
    {
        var t = DateTime.UtcNow;
        return new DateTime(t.Ticks - t.Ticks % 10, DateTimeKind.Utc);
    }

    public static string Time(DateTime t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Where the chain switched to the key: the last event sealed before it (its seq and hash) and the retention
    /// checkpoint the chain started from then.</summary>
    public static string Switch(long seq, byte[]? hash, long? checkpointSeq, byte[]? checkpointHash, DateTime at, string keyId) =>
        string.Create(CultureInfo.InvariantCulture, $"raval-audit-switch/1|{seq}|{Hex(hash)}|{(checkpointSeq is { } s ? s.ToString(CultureInfo.InvariantCulture) : "-")}|{Hex(checkpointHash)}|{Time(at)}|{keyId}");

    public static string Checkpoint(long seq, byte[] hash, long rowsRemoved, DateTime at, string keyId) =>
        string.Create(CultureInfo.InvariantCulture, $"raval-audit-checkpoint/1|{seq}|{Hex(hash)}|{rowsRemoved}|{Time(at)}|{keyId}");

    public static string Head(long seq, byte[]? hash, long switchSeq, DateTime at, string keyId) =>
        string.Create(CultureInfo.InvariantCulture, $"raval-audit-head/1|{seq}|{Hex(hash)}|{switchSeq}|{Time(at)}|{keyId}");
}

/// <summary>
/// A signed chain head: the place and hash of the last sealed event at a moment, kept outside the database (a file in
/// &lt;data&gt;\audit\heads, a download an auditor keeps, a printout). The database can later be checked against it:
/// an event changed, removed or replaced up to that place no longer matches.
/// </summary>
public sealed record ChainHead(long Seq, byte[]? Hash, long SwitchSeq, DateTime At, string KeyId, byte[] Signature)
{
    public const string Format = "raval-audit-head/1";

    public string SignedText => AuditSigned.Head(Seq, Hash, SwitchSeq, At, KeyId);

    public static ChainHead Sign(AuditKey key, long seq, byte[]? hash, long switchSeq, DateTime at) =>
        new(seq, hash, switchSeq, at, key.Id, key.Mac(AuditSigned.Head(seq, hash, switchSeq, at, key.Id)));

    public JsonObject ToJson(string? organization) => new()
    {
        ["format"] = Format,
        ["organization"] = organization,
        ["seq"] = Seq,
        ["hash"] = Hash is null ? null : Convert.ToHexStringLower(Hash),
        ["switchSeq"] = SwitchSeq,
        ["at"] = AuditSigned.Time(At),
        ["atJalali"] = Jalali.Format(At, true),
        ["keyId"] = KeyId,
        ["signature"] = Convert.ToHexStringLower(Signature),
    };

    /// <summary>Reads a head file; null with the reason (Persian) when it is not one.</summary>
    public static ChainHead? Parse(JsonNode? json, out string? error)
    {
        error = "قالب فایل شناخته نیست.";
        if (json is not JsonObject o || Text(o, "format") != Format) return null;
        error = "بخشی از فایل خوانده نشد.";
        if (o["seq"] is not JsonValue seqValue || !seqValue.TryGetValue<long>(out var seq)
            || o["switchSeq"] is not JsonValue switchValue || !switchValue.TryGetValue<long>(out var switchSeq)
            || Text(o, "keyId") is not { Length: > 0 } keyId
            || !DateTime.TryParse(Text(o, "at"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            || !TryHex(Text(o, "signature"), out var signature))
            return null;
        byte[]? hash = null;
        if (o["hash"] is not null && !TryHex(Text(o, "hash"), out hash)) return null;
        error = null;
        return new ChainHead(seq, hash, switchSeq, DateTime.SpecifyKind(at, DateTimeKind.Utc), keyId, signature);
    }

    private static string? Text(JsonObject o, string name) => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool TryHex(string? s, out byte[] bytes)
    {
        bytes = [];
        if (s is null || s.Length % 2 != 0) return false;
        try { bytes = Convert.FromHexString(s); return true; }
        catch (FormatException) { return false; }
    }
}
