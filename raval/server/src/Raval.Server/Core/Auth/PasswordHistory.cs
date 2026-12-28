using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Security;

namespace Raval.Core.Auth;

/// <summary>
/// Earlier passwords of a local account (iam.password_history, kept by migration 0520's trigger whoever changes the
/// password): a new password may repeat neither the current one nor the policy's number of earlier ones
/// (<see cref="Settings.SecuritySettings.PasswordHistoryCount"/>). Each is a salted PBKDF2 hash, so each is checked like
/// a sign-in (on the hasher's queue).
/// </summary>
public static class PasswordHistory
{
    /// <summary>Whether <paramref name="password"/> is the account's current password or one of its
    /// <paramref name="count"/> newest earlier ones.</summary>
    public static async Task<bool> Reused(Db db, Guid userId, string password, int count, CancellationToken ct)
    {
        var hashes = await db.Query<string>("""
            (select password_hash from iam.users where id = @userId and password_hash is not null)
            union all
            (select password_hash from iam.password_history where user_id = @userId order by id desc limit @count)
            """, new { userId, count = Math.Max(0, count) }, ct);
        foreach (var hash in hashes)
            if (await PasswordHasher.VerifyAsync(password, hash, ct)) return true;
        return false;
    }

    /// <summary>The refusal, naming how many earlier passwords count.</summary>
    public static string Message(int count) => count > 0
        ? $"گذرواژهٔ جدید نباید گذرواژهٔ فعلی یا یکی از {PersianText.ToPersianDigits(count.ToString())} گذرواژهٔ پیشین شما باشد."
        : "گذرواژهٔ جدید باید با قبلی فرق داشته باشد.";
}
