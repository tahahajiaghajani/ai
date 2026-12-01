using System.Security.Cryptography;
using System.Text;
using Raval.App;

namespace Raval.Core.Security;

/// <summary>AES-256-GCM for secrets stored in the database (AI keys, LDAP bind password, MFA secrets).
/// Format: "v1:" + base64(nonce[12] | tag[16] | ciphertext).</summary>
public sealed class SecretProtector
{
    private readonly byte[] _key;

    public SecretProtector(RavalOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Security.MasterKey))
            throw new InvalidOperationException("security.masterKey is missing in raval.json (run `raval setup`).");
        _key = Convert.FromBase64String(options.Security.MasterKey);
        if (_key.Length != 32) throw new InvalidOperationException("security.masterKey must be 32 bytes (base64).");
    }

    public SecretProtector(byte[] key) => _key = key;

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public string Protect(string plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = Encoding.UTF8.GetBytes(plain);
        var cipher = new byte[data.Length];
        var tag = new byte[16];
        using var gcm = new AesGcm(_key, 16);
        gcm.Encrypt(nonce, data, cipher, tag);
        return "v1:" + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
    }

    public string Unprotect(string stored)
    {
        if (!stored.StartsWith("v1:", StringComparison.Ordinal)) throw new CryptographicException("unknown secret format");
        var all = Convert.FromBase64String(stored[3..]);
        var nonce = all.AsSpan(0, 12);
        var tag = all.AsSpan(12, 16);
        var cipher = all.AsSpan(28);
        var plain = new byte[cipher.Length];
        using var gcm = new AesGcm(_key, 16);
        gcm.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    public string? ProtectOrNull(string? plain) => string.IsNullOrEmpty(plain) ? null : Protect(plain);
    public string? UnprotectOrNull(string? stored) => string.IsNullOrEmpty(stored) ? null : Unprotect(stored);
}

/// <summary>PBKDF2-HMAC-SHA512 (OWASP 2023+: 210 000 iterations). Format: pbkdf2$sha512$iter$salt$hash.</summary>
public static class PasswordHasher
{
    private const int Iterations = 210_000;

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA512, 32);
        return $"pbkdf2$sha512${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string? password, string? stored)
    {
        if (password is null || string.IsNullOrEmpty(stored)) return false;
        var parts = stored.Split('$');
        if (parts.Length != 5 || parts[0] != "pbkdf2" || parts[1] != "sha512") return false;
        var iter = int.Parse(parts[2]);
        var salt = Convert.FromBase64String(parts[3]);
        var expected = Convert.FromBase64String(parts[4]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iter, HashAlgorithmName.SHA512, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}

/// <summary>RFC 6238 TOTP (SHA-1, 6 digits, 30 s) — works with every authenticator app, offline.</summary>
public static class Totp
{
    public static string NewSecret() => Base32Encode(RandomNumberGenerator.GetBytes(20));

    public static string Code(string base32Secret, DateTime utc)
    {
        var key = Base32Decode(base32Secret);
        var counter = (long)(utc - DateTime.UnixEpoch).TotalSeconds / 30;
        Span<byte> msg = stackalloc byte[8];
        for (var i = 7; i >= 0; i--) { msg[i] = (byte)(counter & 0xff); counter >>= 8; }
        var hash = HMACSHA1.HashData(key, msg);
        var offset = hash[^1] & 0x0f;
        var bin = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (bin % 1_000_000).ToString("D6");
    }

    /// <summary>Accepts the previous, current and next 30-second window.</summary>
    public static bool Verify(string base32Secret, string? code, DateTime utc) => MatchStep(base32Secret, code, utc) is not null;

    /// <summary>The time step (30-second counter) of the window — previous, current or next — whose code
    /// <paramref name="code"/> is, or null. Callers that sign people in accept each step once (RFC 6238 §5.2).</summary>
    public static long? MatchStep(string base32Secret, string? code, DateTime utc)
    {
        if (string.IsNullOrWhiteSpace(code)) return null;
        code = Persian.PersianText.ToLatinDigits(code.Trim());
        long? match = null;
        for (var w = -1; w <= 1; w++)
        {
            var at = utc.AddSeconds(30 * w);
            // every window is compared (constant time), the latest matching one wins
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(base32Secret, at)), Encoding.ASCII.GetBytes(code)))
                match = (long)(at - DateTime.UnixEpoch).TotalSeconds / 30;
        }
        return match;
    }

    public static string ProvisioningUri(string secret, string account, string issuer) =>
        $"otpauth://totp/{Uri.EscapeDataString(issuer)}:{Uri.EscapeDataString(account)}?secret={secret}&issuer={Uri.EscapeDataString(issuer)}&digits=6&period=30";

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Base32Encode(byte[] data)
    {
        var sb = new StringBuilder();
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b; bits += 8;
            while (bits >= 5) { sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]); bits -= 5; }
        }
        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static byte[] Base32Decode(string s)
    {
        s = s.TrimEnd('=').ToUpperInvariant().Replace(" ", "");
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var ch in s)
        {
            var v = Alphabet.IndexOf(ch);
            if (v < 0) throw new FormatException("invalid base32");
            buffer = (buffer << 5) | v; bits += 5;
            if (bits >= 8) { bytes.Add((byte)((buffer >> (bits - 8)) & 0xff)); bits -= 8; }
        }
        return [.. bytes];
    }
}

public static class Tokens
{
    /// <summary>URL-safe random token (256 bits).</summary>
    public static string New() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Sha256(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
