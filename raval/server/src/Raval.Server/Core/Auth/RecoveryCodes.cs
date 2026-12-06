using System.Security.Cryptography;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Security;

namespace Raval.Core.Auth;

/// <summary>
/// One-time recovery codes for two-step sign-in («کدهای بازیابی»): for the day the authenticator app is lost, so the
/// person signs in, replaces the app and makes new codes without the help desk. Ten at a time, each 15 characters of
/// an alphabet without look-alikes (75 random bits, shown in three groups of five). They are shown once, when made
/// (enrolment makes the first ones), and kept only as SHA-256 hashes salted with the account's id
/// (iam.mfa_recovery_codes): nobody, the help desk included, can read them back. New codes void the old ones;
/// switching two-step sign-in off, by the person or a reset, deletes them (0523's trigger). A code is used up once,
/// atomically, whichever requests send it together.
/// </summary>
public static class RecoveryCodes
{
    public const int Count = 10;
    public const int Length = 15;
    /// <summary>What the person hears of their second factor: a recovery code used, a replaced app, new codes.</summary>
    public const string NoticeKind = "security.two_step";
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>A code as typed (Persian digits, spaces, dashes and lower case allowed) in its stored form, or null when
    /// it cannot be one — a six-digit code of the authenticator app is never one.</summary>
    public static string? Normalize(string? typed)
    {
        if (string.IsNullOrWhiteSpace(typed)) return null;
        var s = new string([.. PersianText.ToLatinDigits(typed).Where(c => !char.IsWhiteSpace(c) && c != '-').Select(char.ToUpperInvariant)]);
        return s.Length == Length && s.All(c => Alphabet.Contains(c)) ? s : null;
    }

    public static string Format(string code) => $"{code[..5]}-{code[5..10]}-{code[10..]}";

    private static string Hash(Guid userId, string code) => Tokens.Sha256($"{userId:N}:{code}");

    private static string NewCode() =>
        string.Create(Length, 0, static (span, _) => { for (var i = 0; i < span.Length; i++) span[i] = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]; });

    /// <summary>A new set in place of the person's old one, in the caller's transaction: the codes, formatted, to show
    /// once.</summary>
    public static async Task<string[]> Replace(NpgsqlConnection c, NpgsqlTransaction tx, Guid userId, CancellationToken ct)
    {
        var codes = new HashSet<string>();
        while (codes.Count < Count) codes.Add(NewCode());
        await c.ExecuteAsync(tx.Cmd("delete from iam.mfa_recovery_codes where user_id = @userId", new { userId }, ct));
        await c.ExecuteAsync(tx.Cmd("insert into iam.mfa_recovery_codes (user_id, code_hash) select @userId, unnest(@hashes)",
            new { userId, hashes = codes.Select(x => Hash(userId, x)).ToArray() }, ct));
        return [.. codes.Select(Format)];
    }

    /// <summary>Uses the code up if it is one of the person's unused codes: how many are left then, or null.</summary>
    public static async Task<int?> Use(Db db, Guid userId, string code, string? ip, CancellationToken ct) =>
        await db.Scalar<int?>("""
            with used as (
              update iam.mfa_recovery_codes set used_at = now(), used_ip = @ip
              where user_id = @userId and code_hash = @hash and used_at is null
              returning id)
            select (select count(*)::int from iam.mfa_recovery_codes where user_id = @userId and used_at is null) - 1
            where exists (select 1 from used)
            """, new { userId, hash = Hash(userId, code), ip }, ct);

    /// <summary>The person's set: how many codes are left, of how many, and when it was made (null: none made).</summary>
    public static async Task<(int Remaining, int Total, DateTime? CreatedAt)> Status(Db db, Guid userId, CancellationToken ct) =>
        await db.One<(int, int, DateTime?)>("""
            select count(*) filter (where used_at is null)::int, count(*)::int, max(created_at)
            from iam.mfa_recovery_codes where user_id = @userId
            """, new { userId }, ct);
}
