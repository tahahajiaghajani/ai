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

    /// <summary>A 256-bit key of its own for one purpose (HKDF-SHA-256 of the master key, the purpose as its info): keyed
    /// hashes made with it cannot be recomputed without the master key, and say nothing of the other keys.</summary>
    public byte[] DeriveKey(string purpose) => HKDF.DeriveKey(HashAlgorithmName.SHA256, _key, 32, info: Encoding.UTF8.GetBytes(purpose));
}

/// <summary>
/// PBKDF2-HMAC-SHA512 (OWASP 2023+: 210 000 iterations). Format: pbkdf2$sha512$iter$salt$hash.
/// <para>
/// One hash costs about 130 ms of CPU, on purpose. Requests use <see cref="VerifyAsync"/> / <see cref="HashAsync"/>: the
/// work runs on a few dedicated threads (half the cores), never on the thread pool, so a sign-in storm at 8 o'clock
/// waits in its own queue instead of stalling every other request behind it (the pool starts with one thread per core
/// and grows slowly while the CPU is busy). A queue longer than about eight seconds of work refuses at once with
/// 503 + Retry-After instead of waiting longer.
/// </para>
/// </summary>
public static class PasswordHasher
{
    private const int Iterations = 210_000;
    private static readonly HashQueue Queue = new(Math.Max(1, Environment.ProcessorCount / 2));

    /// <summary>A hash no password has, for a sign-in with a name that has none to compare with: looking takes as long, so the
    /// time of the answer tells nobody which names exist.</summary>
    public static readonly string Nobody = $"pbkdf2$sha512${Iterations}${Convert.ToBase64String(new byte[16])}${Convert.ToBase64String(new byte[32])}";

    /// <summary>Most hashes that ran at the same time so far (tests).</summary>
    public static int MostAtOnce => Queue.MostAtOnce;

    public static Task<bool> VerifyAsync(string password, string? stored, CancellationToken ct = default) =>
        Queue.Run(() => Verify(password, stored), ct);

    public static Task<string> HashAsync(string password, CancellationToken ct = default) =>
        Queue.Run(() => Hash(password), ct);

    /// <summary>A bounded queue served by its own background threads.</summary>
    private sealed class HashQueue
    {
        private readonly System.Collections.Concurrent.BlockingCollection<Action> _work = new();
        private readonly int _workers;
        private int _waiting, _running, _most;

        public HashQueue(int workers)
        {
            _workers = workers;
            for (var i = 0; i < workers; i++)
                new Thread(Serve) { IsBackground = true, Name = "raval-password-" + i }.Start();
        }

        public int MostAtOnce => Volatile.Read(ref _most);

        private void Serve()
        {
            foreach (var work in _work.GetConsumingEnumerable()) work();
        }

        public Task<T> Run<T>(Func<T> hash, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (Interlocked.Increment(ref _waiting) > 64 * _workers)
            {
                Interlocked.Decrement(ref _waiting);
                throw new Raval.Core.Http.ApiException(503, "busy", "سامانه اکنون بسیار شلوغ است؛ چند ثانیهٔ دیگر دوباره وارد شوید.") { Extra = new { retryAfter = 5 } };
            }
            var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Add(() =>
            {
                Interlocked.Decrement(ref _waiting);
                // the person gave up while waiting (closed the page): no hash for nobody
                if (ct.IsCancellationRequested) { done.TrySetCanceled(ct); return; }
                var now = Interlocked.Increment(ref _running);
                for (var most = _most; now > most && Interlocked.CompareExchange(ref _most, now, most) != most; most = _most) { }
                try { done.TrySetResult(hash()); }
                catch (Exception e) { done.TrySetException(e); }
                finally { Interlocked.Decrement(ref _running); }
            });
            return done.Task;
        }
    }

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

    /// <summary>Whether <paramref name="given"/> is the secret, in a time that says nothing about how much of it is right, nor
    /// how long it is.</summary>
    public static bool Same(string secret, string? given) =>
        given is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(given)), SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
}
