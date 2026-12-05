using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.App;
using Raval.Core.Access;
using Raval.Core.Audit;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Realtime;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>Why an escrow file or passphrase was refused: <see cref="Code"/>, a Persian message for the web and an
/// English one (the exception's message) for the command line.</summary>
public sealed class KeyEscrowException(string code, string persian, string english) : Exception(english)
{
    public string Code { get; } = code;
    public string Persian { get; } = persian;
}

/// <summary>An escrow opened with its passphrase.</summary>
public sealed record OpenedEscrow(string MasterKey, string KeyId, Guid Id, string Source, DateTime? CreatedUtc, string? Machine, string? Note);

/// <summary>
/// The master key's escrow file. raval.json's master key encrypts every secret stored in the database (two-step
/// sign-in secrets, directory, mail, SMS and AI passwords, webhook secrets) and backups never hold it, so a backup
/// restored on other hardware reads those secrets only with an escrow: the key encrypted with a passphrase the
/// operator chooses (PBKDF2-HMAC-SHA512, then AES-256-GCM), kept apart from the backups and given to
/// <c>raval restore --key-file</c>. JSON: format, version, id, keyId, source, createdUtc, machine, note,
/// kdf {algorithm, iterations, salt}, cipher {algorithm, nonce, tag, data}; the associated data binds format,
/// version, id and keyId. A key is named by its <see cref="KeyId"/>, never shown.
/// </summary>
public static class MasterKeyEscrow
{
    public const string Format = "raval-master-key-escrow";
    public const int Version = 1;
    public const string Kdf = "PBKDF2-HMAC-SHA512";
    public const string Cipher = "AES-256-GCM";
    /// <summary>Above OWASP's 210 000 for PBKDF2-HMAC-SHA512: an escrow is opened rarely, a guess must cost.</summary>
    public const int Iterations = 600_000;
    /// <summary>What a file may ask for: fewer is not a file this code wrote, more would let a file stall the server.</summary>
    public const int MinIterations = 100_000, MaxIterations = 10_000_000;
    public const int MinPassphrase = 12, MaxPassphrase = 1024, MaxNote = 200;
    public const int MaxFileBytes = 64 * 1024;

    /// <summary>The name of a key: 16 hex digits of SHA-256 over a fixed prefix and the key (it does not reveal the key).</summary>
    public static string KeyId(byte[] key) => Convert.ToHexStringLower(SHA256.HashData([.. "raval-master-key-id:v1:"u8, .. key]))[..16];

    /// <summary>The name of raval.json's key (base64), or null when there is none or it is not a 32-byte key.</summary>
    public static string? KeyIdOf(string? masterKey)
    {
        if (string.IsNullOrWhiteSpace(masterKey)) return null;
        try
        {
            var key = Convert.FromBase64String(masterKey.Trim());
            return key.Length == 32 ? KeyId(key) : null;
        }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// The passphrase as the key is derived from it, so that what was typed on one keyboard opens the file on another:
    /// Unicode NFKC, Arabic yeh and alef maksura as Persian yeh, Arabic kaf as keheh, Persian and Arabic-Indic digits as
    /// ASCII digits, without zero-width joiners and direction marks, trimmed. Fixed for version 1 of the file.
    /// </summary>
    public static string NormalizePassphrase(string passphrase)
    {
        var text = passphrase.Normalize(NormalizationForm.FormKC);
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '‌' or '‍' or '‎' or '‏' or '﻿': continue;
                case 'ي' or 'ى': sb.Append('ی'); continue;
                case 'ك': sb.Append('ک'); continue;
                case >= '۰' and <= '۹': sb.Append((char)('0' + (ch - '۰'))); continue;
                case >= '٠' and <= '٩': sb.Append((char)('0' + (ch - '٠'))); continue;
                default: sb.Append(ch); continue;
            }
        }
        return sb.ToString().Trim();
    }

    /// <summary>Why a passphrase cannot protect a new escrow, or null.</summary>
    public static KeyEscrowException? PassphraseProblem(string? passphrase)
    {
        var length = passphrase is null ? 0 : new StringInfo(NormalizePassphrase(passphrase)).LengthInTextElements;
        if (length < MinPassphrase)
            return new("weak_passphrase", $"گذرواژهٔ فایل کلید باید دست‌کم {PersianText.ToPersianDigits(MinPassphrase.ToString(CultureInfo.InvariantCulture))} نویسه باشد.",
                $"the passphrase must have at least {MinPassphrase} characters");
        if (length > MaxPassphrase)
            return new("long_passphrase", "گذرواژهٔ فایل کلید بیش از اندازه بلند است.", $"the passphrase may have at most {MaxPassphrase} characters");
        return null;
    }

    private static byte[] Derive(string passphrase, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(NormalizePassphrase(passphrase)), salt, iterations, HashAlgorithmName.SHA512, 32);

    private static byte[] Aad(Guid id, string keyId) =>
        Encoding.UTF8.GetBytes($"{Format}|{Version.ToString(CultureInfo.InvariantCulture)}|{id:D}|{keyId}");

    /// <summary>A new escrow of <paramref name="masterKey"/> (base64, 32 bytes) protected by <paramref name="passphrase"/>.</summary>
    public static JsonObject Create(string masterKey, string passphrase, Guid id, string source, string? note, string machine, DateTime createdUtc,
        int iterations = Iterations)
    {
        if (PassphraseProblem(passphrase) is { } problem) throw problem;
        if (iterations is < MinIterations or > MaxIterations) throw new ArgumentOutOfRangeException(nameof(iterations));
        var key = Convert.FromBase64String(masterKey.Trim());
        if (key.Length != 32) throw new KeyEscrowException("no_key", "کلید اصلی raval.json کلید ۳۲ بایتی نیست.", "security.masterKey of raval.json is not a 32-byte key");
        var keyId = KeyId(key);
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = new byte[key.Length];
        var tag = new byte[16];
        var kek = Derive(passphrase, salt, iterations);
        try
        {
            using var gcm = new AesGcm(kek, 16);
            gcm.Encrypt(nonce, key, data, tag, Aad(id, keyId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(key);
        }
        return new JsonObject
        {
            ["format"] = Format,
            ["version"] = Version,
            ["id"] = id.ToString("D"),
            ["keyId"] = keyId,
            ["source"] = source,
            ["createdUtc"] = createdUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["machine"] = machine,
            ["note"] = note,
            ["kdf"] = new JsonObject { ["algorithm"] = Kdf, ["iterations"] = iterations, ["salt"] = Convert.ToBase64String(salt) },
            ["cipher"] = new JsonObject
            {
                ["algorithm"] = Cipher, ["nonce"] = Convert.ToBase64String(nonce), ["tag"] = Convert.ToBase64String(tag), ["data"] = Convert.ToBase64String(data),
            },
        };
    }

    /// <summary>The escrow file as written to disk (indented UTF-8 JSON).</summary>
    public static string ToText(JsonObject escrow) =>
        escrow.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static KeyEscrowException NotEscrow() =>
        new("not_escrow", "این فایل نسخهٔ امانی کلید اصلی روال نیست.", "this is not an escrow file of Raval's master key");

    private static KeyEscrowException Damaged() =>
        new("damaged", "فایل نسخهٔ امانی آسیب دیده یا دست‌کاری شده است.", "the escrow file is damaged or was altered");

    /// <summary>The key in an escrow file, or a <see cref="KeyEscrowException"/>: not an escrow, a version this code
    /// does not know, damaged, or the passphrase is wrong.</summary>
    public static OpenedEscrow Open(string text, string passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase))
            throw new KeyEscrowException("passphrase_required", "گذرواژهٔ فایل را وارد کنید.", "the passphrase is empty");
        if (text.Length > MaxFileBytes) throw NotEscrow();
        JsonObject file;
        try { file = JsonNode.Parse(text) as JsonObject ?? throw NotEscrow(); }
        catch (JsonException) { throw NotEscrow(); }
        if (Text(file, "format") != Format) throw NotEscrow();
        if (Number(file, "version") is not Version)
            throw new KeyEscrowException("unsupported", "این نسخهٔ روال قالب این فایل نسخهٔ امانی را نمی‌شناسد.", "this version of Raval does not know the escrow file's format version");
        if (!Guid.TryParse(Text(file, "id"), out var id) || Text(file, "keyId") is not { Length: 16 } keyId) throw Damaged();
        if (file["kdf"] is not JsonObject kdf || file["cipher"] is not JsonObject cipher) throw Damaged();
        if (Text(kdf, "algorithm") != Kdf || Text(cipher, "algorithm") != Cipher) throw Damaged();
        if (Number(kdf, "iterations") is not { } iterations || iterations is < MinIterations or > MaxIterations) throw Damaged();
        var salt = Bytes(kdf, "salt");
        var nonce = Bytes(cipher, "nonce");
        var tag = Bytes(cipher, "tag");
        var data = Bytes(cipher, "data");
        if (salt is not { Length: 16 } || nonce is not { Length: 12 } || tag is not { Length: 16 } || data is not { Length: 32 }) throw Damaged();
        var key = new byte[data.Length];
        var kek = Derive(passphrase, salt, iterations);
        try
        {
            using var gcm = new AesGcm(kek, 16);
            gcm.Decrypt(nonce, data, tag, key, Aad(id, keyId));
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new KeyEscrowException("bad_passphrase", "گذرواژه درست نیست، یا فایل آسیب دیده است.", "the passphrase is wrong, or the file is damaged");
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
        if (KeyId(key) != keyId) throw Damaged();
        var created = DateTime.TryParse(Text(file, "createdUtc"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? at : (DateTime?)null;
        var source = Text(file, "source") is "web" or "cli" ? Text(file, "source")! : "cli";
        var masterKey = Convert.ToBase64String(key);
        CryptographicOperations.ZeroMemory(key);
        return new OpenedEscrow(masterKey, keyId, id, source, created, Text(file, "machine"), Text(file, "note"));
    }

    private static string? Text(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Number(JsonObject o, string name) =>
        o[name] is JsonValue v && v.TryGetValue<int>(out var n) ? n : null;

    private static byte[]? Bytes(JsonObject o, string name)
    {
        if (Text(o, name) is not { } s) return null;
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { return null; }
    }
}

public sealed record KeyEscrowExportInput(string? Passphrase, string? Note);
public sealed record KeyEscrowVerifyInput(string? File, string? Passphrase);

/// <summary>
/// Escrow of the master key for system administrators (Operations ← «کلید اصلی»; the command line's is
/// <c>raval key</c>): taking one (the file is handed to the browser, never stored; security officers are told),
/// testing a file with its passphrase, the list of escrows and the health check that warns until the key in use has
/// one. Taking and testing need a system administrator signed in through the browser — an API token, even a system
/// administrator's, may not carry the key away — and every escrow, test and refusal is audited.
/// </summary>
public sealed class KeyEscrowService(Db db, RavalOptions options, AuditService audit, PrincipalDirectory directory)
{
    public const string CheckName = "نسخهٔ امانی کلید اصلی";

    public string? CurrentKeyId => MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);

    /// <summary>Health: a warning until the master key in use has an escrow.</summary>
    public async Task<HealthCheck> Check(CancellationToken ct)
    {
        if (CurrentKeyId is not { } keyId)
            return new("key_escrow", CheckName, HealthRules.Warning, "کلید اصلی در raval.json نیست؛ رمزهای ذخیره‌شده نگهداری نمی‌شوند.");
        var last = await db.One<(DateTime? At, DateTime? VerifiedAt)>(
            "select max(created_at), max(verified_at) from core.key_escrows where key_id = @keyId", new { keyId }, ct);
        if (last.At is not { } at)
            return new("key_escrow", CheckName, HealthRules.Warning,
                "از کلید اصلی نسخهٔ امانی گرفته نشده است: پشتیبان‌ها روی سرور دیگری رمزهای ذخیره‌شده (ورود دومرحله‌ای، Active Directory، ایمیل، پیامک و "
                + "هوش مصنوعی) را بدون آن باز نمی‌کنند. در زبانهٔ «کلید اصلی» یا با raval key export بگیرید و جدا از پشتیبان‌ها نگه دارید.",
                new { keyId });
        return new("key_escrow", CheckName, HealthRules.Ok,
            $"نسخهٔ امانی کلید فعلی در {Jalali.Format(at, true, true)} گرفته شد"
            + (last.VerifiedAt is { } v ? $"؛ آزموده در {Jalali.Format(v, true, true)}." : "؛ هنوز آزموده نشده است."),
            new { keyId, escrowedAt = at, verifiedAt = last.VerifiedAt });
    }

    /// <summary>A system administrator in a browser session (not an API token).</summary>
    public static bool MayHold(UserContext who) => who.User is { IsSystemAdmin: true } u && !u.SessionId.StartsWith("api:", StringComparison.Ordinal);

    /// <summary>Taking or testing an escrow: «manage_system» and <see cref="MayHold"/>; a refusal is audited.</summary>
    private async Task DemandHolder(UserContext who, AccessService access, string action, CancellationToken ct)
    {
        try
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            if (!MayHold(who))
                throw ApiException.Forbidden("فقط مدیر سامانه، با ورود از مرورگر، می‌تواند از کلید اصلی نسخهٔ امانی بگیرد یا آن را بیازماید.");
        }
        catch (ApiException e) when (e.Status == 403)
        {
            await audit.Log(who, "system.key_escrow_refused", "master_key", CurrentKeyId, new { action }, ct: ct);
            throw;
        }
    }

    public async Task<object> Status(UserContext who, CancellationToken ct)
    {
        var keyId = CurrentKeyId;
        return new
        {
            keyId,
            machine = Environment.MachineName,
            mayHold = MayHold(who),
            minPassphrase = MasterKeyEscrow.MinPassphrase,
            items = await db.Rows("""
                select id, key_id, source, created_at, created_by_name, machine, note, verified_at, verified_by_name, coalesce(key_id = @keyId, false) as current
                from core.key_escrows order by created_at desc limit 50
                """, new { keyId }, ct),
        };
    }

    /// <summary>A new escrow of the key in use, recorded and audited; security officers are told.</summary>
    public async Task<(JsonObject File, string FileName)> Export(UserContext who, AccessService access, Notifier notifier, KeyEscrowExportInput input,
        CancellationToken ct)
    {
        await DemandHolder(who, access, "export", ct);
        var u = who.Require();
        if (options.Security.MasterKey is not { Length: > 0 } key || CurrentKeyId is not { } keyId)
            throw ApiException.Conflict("کلید اصلی در raval.json نیست.");
        if (MasterKeyEscrow.PassphraseProblem(input.Passphrase) is { } problem)
            throw ApiException.Validation(new Dictionary<string, string[]> { ["passphrase"] = [problem.Persian] });
        var note = string.IsNullOrWhiteSpace(input.Note) ? null : input.Note.Trim();
        if (note is { Length: > MasterKeyEscrow.MaxNote })
            throw ApiException.Validation(new Dictionary<string, string[]> { ["note"] = ["یادداشت بیش از ۲۰۰ نویسه است."] });
        var id = Guid.CreateVersion7();
        var machine = Environment.MachineName;
        var file = await Task.Run(() => MasterKeyEscrow.Create(key, input.Passphrase!, id, "web", note, machine, DateTime.UtcNow), ct);
        var officers = await directory.GlobalHolders(Perm.ManageSecurity, 20, ct);
        await db.Tx(async (c, tx) =>
        {
            await c.ExecuteAsync(tx.Cmd("""
                insert into core.key_escrows (id, key_id, source, created_by, created_by_name, machine, note)
                values (@id, @keyId, 'web', @by, @name, @machine, @note)
                """, new { id, keyId, by = u.Id, name = u.DisplayName, machine, note }, ct));
            await audit.Log(who, "system.key_exported", "master_key", keyId, new { escrowId = id, source = "web", note }, tx: tx, ct: ct);
            foreach (var officer in officers.Where(o => o != u.Id))
                await notifier.Add(tx, Notice.Of(officer, "system.key_exported", "از کلید اصلی نسخهٔ امانی گرفته شد",
                    $"{u.DisplayName} از کلید اصلی سامانه (شناسهٔ {keyId}) روی {machine} نسخهٔ امانی گرفت.", "/admin/ops?tab=key"), ct);
            return 0;
        }, ct);
        return (file, $"raval-master-key-{keyId}.json");
    }

    /// <summary>Opens a file with its passphrase: one of the key in use is recorded as tested (and recorded at all when it
    /// was taken while the database could not be reached); one of another key is only reported.</summary>
    public async Task<object> Verify(UserContext who, AccessService access, KeyEscrowVerifyInput input, CancellationToken ct)
    {
        await DemandHolder(who, access, "verify", ct);
        var u = who.Require();
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrWhiteSpace(input.File)) errors["file"] = ["فایل نسخهٔ امانی را انتخاب کنید."];
        if (string.IsNullOrEmpty(input.Passphrase)) errors["passphrase"] = ["گذرواژهٔ فایل را وارد کنید."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
        OpenedEscrow opened;
        try { opened = await Task.Run(() => MasterKeyEscrow.Open(input.File!, input.Passphrase!), ct); }
        catch (KeyEscrowException e)
        {
            throw ApiException.Validation(new Dictionary<string, string[]> { [e.Code == "bad_passphrase" ? "passphrase" : "file"] = [e.Persian] });
        }
        var current = opened.KeyId == CurrentKeyId;
        await db.Tx(async (c, tx) =>
        {
            if (current)
                await c.ExecuteAsync(tx.Cmd("""
                    insert into core.key_escrows (id, key_id, source, created_at, machine, note, verified_at, verified_by_name)
                    values (@Id, @KeyId, @Source, coalesce(@CreatedUtc::timestamptz, now()), @Machine, @Note, now(), @name)
                    on conflict (id) do update set verified_at = now(), verified_by_name = excluded.verified_by_name
                      where core.key_escrows.key_id = excluded.key_id
                    """, new { opened.Id, opened.KeyId, opened.Source, opened.CreatedUtc, opened.Machine, opened.Note, name = u.DisplayName }, ct));
            await audit.Log(who, "system.key_escrow_verified", "master_key", opened.KeyId, new { escrowId = opened.Id, current }, tx: tx, ct: ct);
            return 0;
        }, ct);
        return new { keyId = opened.KeyId, current, currentKeyId = CurrentKeyId, escrowId = opened.Id, createdAt = opened.CreatedUtc, opened.Machine, opened.Note };
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/admin/key-escrow", "admin");
        g.MapGet("/", async (UserContext who, AccessService access, KeyEscrowService escrows, CancellationToken ct) =>
        {
            await access.DemandAny(who, ct, Perm.ManageSystem, Perm.ViewSystemHealth);
            return Results.Ok(await escrows.Status(who, ct));
        });
        g.MapPost("/export", async (KeyEscrowExportInput input, HttpContext http, UserContext who, AccessService access, Notifier notifier,
            KeyEscrowService escrows, CancellationToken ct) =>
        {
            var (file, name) = await escrows.Export(who, access, notifier, input, ct);
            http.Response.Headers.CacheControl = "no-store";
            return Results.Ok(new { fileName = name, file });
        }).RequireRateLimiting("login");
        g.MapPost("/verify", async (KeyEscrowVerifyInput input, UserContext who, AccessService access, KeyEscrowService escrows, CancellationToken ct) =>
            Results.Ok(await escrows.Verify(who, access, input, ct))).RequireRateLimiting("login");
    }
}
