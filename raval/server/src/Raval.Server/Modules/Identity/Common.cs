using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

/// <summary>
/// Calls into core services that never pass null jsonb parameters: core's AuditService.Write and Notifier.Add hand
/// Dapper a null Jsonb (an ICustomQueryParameter) when details/data are omitted, which Dapper refuses.
/// </summary>
public static class CoreCalls
{
    private static readonly object Empty = new { };

    /// <summary><see cref="Raval.Core.Audit.AuditService.Write"/> with empty details instead of null.</summary>
    public static Task Log(this Raval.Core.Audit.AuditService audit, UserContext who, string action, string? objectType = null, string? objectId = null,
        object? details = null, Guid? workspaceId = null, Npgsql.NpgsqlTransaction? tx = null, CancellationToken ct = default) =>
        audit.Write(who, action, objectType, objectId, details ?? Empty, workspaceId, tx, ct);
}

/// <summary>Notification inputs whose data is never null (see <see cref="CoreCalls"/>).</summary>
public static class Notice
{
    public static Raval.Core.Realtime.NotificationInput Of(Guid userId, string kind, string title, string? body = null, string? link = null, object? data = null) =>
        new(userId, kind, title, body, link, data ?? new { });
}

/// <summary>Permission helpers shared by the identity, administration and notification endpoints.</summary>
public static class AdminGuard
{
    /// <summary>The person needs at least one of <paramref name="perms"/> (global permissions on the system root).</summary>
    public static async Task<Perm> DemandAny(this AccessService access, UserContext who, CancellationToken ct, params Perm[] perms)
    {
        who.Require();
        var g = await access.Global(who, ct);
        if (!perms.Any(p => g.Has(p))) throw AccessService.Refusal(WellKnown.SystemSecurable);
        return g;
    }

    /// <summary>
    /// Privilege containment: nobody resets, disables, edits or acts as a person who holds global permissions they
    /// do not hold themselves (a help-desk operator cannot take over a security administrator's account). The
    /// target's rights are counted whatever the account's status and the grants' conditions or start dates
    /// (<see cref="AccessService.PotentialGlobal(Guid, CancellationToken)"/>): a disabled administrator is not fair game.
    /// </summary>
    public static async Task DemandContains(this AccessService access, UserContext who, Guid targetUserId, CancellationToken ct)
    {
        if (who.IsSystem) return;
        var me = who.Require();
        if (targetUserId == me.Id) return;
        var target = await access.Principals(targetUserId, ct);
        if (target.IsSystemAdmin && !me.IsSystemAdmin)
            throw ApiException.Forbidden("این کار روی حساب مدیر سامانه فقط از مدیر سامانه برمی‌آید.");
        var mine = await access.Global(who, ct);
        var theirs = await access.PotentialGlobal(target, ct);
        if ((theirs & ~mine) != Perm.None)
            throw ApiException.Forbidden("این کاربر دسترسی‌های سامانه‌ای بیشتری از شما دارد؛ این کار را مدیری با همان سطح انجام دهد.");
    }

    /// <summary>
    /// Memberships and profiles are grants too: like granting or revoking on the system root, only a system
    /// administrator brings anyone (themselves included) global rights through a group, business role, org unit,
    /// attribute or dynamic rule — or takes them away — when the administrator does not hold those rights.
    /// <paramref name="rights"/> comes from <see cref="AccessService.GlobalCarriedBy"/> and its siblings.
    /// </summary>
    public static async Task DemandGrantable(this AccessService access, UserContext who, Perm rights, CancellationToken ct)
    {
        if (rights == Perm.None || who.IsSystem || who.User?.IsSystemAdmin == true) return;
        var mine = await access.Global(who, ct);
        if ((rights & ~mine) != Perm.None)
            throw ApiException.Forbidden("این تغییر دسترسی‌هایی سامانه‌ای را می‌دهد یا می‌گیرد که خودتان ندارید؛ آن را مدیر سامانه انجام دهد.");
    }

    /// <summary>
    /// Joining or leaving this group, business role or org unit: for other people what it carries on the system root
    /// (see <see cref="DemandGrantable(AccessService, UserContext, Perm, CancellationToken)"/>); when the actor is among
    /// the people concerned (<paramref name="self"/>) also what it carries on every other securable
    /// (<see cref="DemandGrantable(AccessService, UserContext, IReadOnlyCollection{AccessService.Carried}, bool, CancellationToken)"/>).
    /// </summary>
    public static async Task DemandGrantable(this AccessService access, UserContext who, string principalType, Guid principalId, CancellationToken ct, bool self = false)
    {
        if (who.IsSystem || who.User?.IsSystemAdmin == true) return;
        await access.DemandGrantable(who, await access.CarriedBy(principalType, principalId, everywhere: self, ct), self, ct);
    }

    /// <summary>
    /// What a change carries (<see cref="AccessService.CarriedBy"/> and its siblings): its global part within the actor's
    /// own global rights, for everyone; and, when the actor is among the people it concerns (<paramref name="self"/>),
    /// everything it brings or takes on any securable within what the actor already holds there. An administrator who
    /// is not a system administrator manages other people's memberships, roles, units and profiles, but gives
    /// themselves no business rights (a security administrator's level holds none) and escapes no deny that names them.
    /// </summary>
    public static async Task DemandGrantable(this AccessService access, UserContext who, IReadOnlyCollection<AccessService.Carried> carried, bool self, CancellationToken ct)
    {
        if (who.IsSystem || who.User?.IsSystemAdmin == true) return;
        await access.DemandGrantable(who, AccessService.GlobalPart(carried), ct);
        if (!self) return;
        foreach (var c in carried)
        {
            var bits = c.SecurableId == WellKnown.SystemSecurable ? c.Bits : c.Bits & (Perm)Perms.ObjectMask;
            if (bits == Perm.None || (bits & ~await access.Effective(who, c.SecurableId, ct)) == Perm.None) continue;
            var title = (await access.Securable(c.SecurableId, ct))?.Title ?? "یک مورد";
            throw ApiException.Forbidden($"این تغییر به خودتان روی «{title}» دسترسی‌هایی می‌دهد یا از شما می‌گیرد که ندارید؛ آن را مدیر دیگری انجام دهد.");
        }
    }

    /// <summary>Whether the acting person is (today) in the group — directly, nested or by a dynamic rule, also one that
    /// takes them in at another moment (office hours, from a date) — or holds the business role.</summary>
    public static async Task<bool> ActorIn(this AccessService access, UserContext who, string principalType, Guid principalId, CancellationToken ct)
    {
        if (who.User is not { } me) return false;
        var p = await access.Principals(me.Id, ct);
        return principalType switch
        {
            "group" => p.Groups.Contains(principalId) || (await access.GroupsByRuleAtOtherMoments(p, ct)).Contains(principalId),
            "role" => p.Roles.Any(r => r.RoleId == principalId),
            "org_unit" => p.OrgUnitPath.Contains(principalId),
            _ => false,
        };
    }
}

/// <summary>Dates from the browser: a date without time ("2026-12-01") means that day in Tehran.</summary>
public static class Dates
{
    public static DateTime? Utc(DateTime? value, bool endOfDay = false)
    {
        if (value is not { } d) return null;
        switch (d.Kind)
        {
            case DateTimeKind.Utc: return d;
            case DateTimeKind.Local: return d.ToUniversalTime();
            default:
                var local = d.TimeOfDay == TimeSpan.Zero && endOfDay ? d.Date.AddDays(1).AddTicks(-1) : d;
                return Jalali.FromTehran(local);
        }
    }
}

/// <summary>Validation of people's identifiers (same rules as the web validators).</summary>
public static partial class IdentityText
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._@-]{1,63}$")] public static partial Regex UsernamePattern();
    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")] public static partial Regex EmailPattern();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,40}$")] public static partial Regex AttributeKeyPattern();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,40}$")] public static partial Regex CodePattern();

    public static string? Trim(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>09xxxxxxxxx from any common spelling (+98, 0098, 98, 9…), null when empty; invalid input is returned as is.</summary>
    public static string? NormalizeMobile(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var d = PersianText.ToLatinDigits(s).Replace(" ", "").Replace("-", "").Trim();
        if (d.StartsWith("+98", StringComparison.Ordinal)) d = "0" + d[3..];
        else if (d.StartsWith("0098", StringComparison.Ordinal)) d = "0" + d[4..];
        else if (d.StartsWith("98", StringComparison.Ordinal) && d.Length == 12) d = "0" + d[2..];
        else if (d.StartsWith('9') && d.Length == 10) d = "0" + d;
        return d;
    }

    /// <summary>Ten digits (leading zeros restored), null when empty.</summary>
    public static string? NormalizeNationalCode(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var d = PersianText.ToLatinDigits(s).Replace(" ", "").Replace("-", "").Trim();
        return d.All(char.IsAsciiDigit) && d.Length is >= 8 and <= 10 ? d.PadLeft(10, '0') : d;
    }

    public static string? NormalizeDigits(string? s) => string.IsNullOrWhiteSpace(s) ? null : PersianText.ToLatinDigits(s).Trim();

    /// <summary>A random password that satisfies the security policy (shown once to the administrator).</summary>
    public static string TemporaryPassword(SecuritySettings s, string? username)
    {
        const string lower = "abcdefghijkmnpqrstuvwxyz", upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", digits = "23456789", symbols = "!#$%*+-=?@";
        var length = Math.Max(12, s.PasswordMinLength);
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var chars = new List<char>
            {
                lower[RandomNumberGenerator.GetInt32(lower.Length)],
                upper[RandomNumberGenerator.GetInt32(upper.Length)],
                digits[RandomNumberGenerator.GetInt32(digits.Length)],
                symbols[RandomNumberGenerator.GetInt32(symbols.Length)],
            };
            var all = lower + upper + digits + symbols;
            while (chars.Count < length) chars.Add(all[RandomNumberGenerator.GetInt32(all.Length)]);
            // shuffle
            for (var i = chars.Count - 1; i > 0; i--)
            {
                var j = RandomNumberGenerator.GetInt32(i + 1);
                (chars[i], chars[j]) = (chars[j], chars[i]);
            }
            var pwd = new string([.. chars]);
            if (PasswordPolicy.Check(pwd, s, username).Count == 0) return pwd;
        }
        throw new InvalidOperationException("could not generate a password for the policy");
    }

    /// <summary>The ABAC attributes one person may have.</summary>
    public const int MaxAttributes = 100;

    /// <summary>
    /// ABAC attributes: keys like branch_code, values scalars or arrays of scalars. More than <see cref="MaxAttributes"/>
    /// is one message (the keys are not looked at one by one), and past five problems one more says how many more there are.
    /// </summary>
    public static List<string> ValidateAttributes(JsonObject? attrs)
    {
        var errors = new List<string>();
        if (attrs is null) return errors;
        if (attrs.Count > MaxAttributes) return [$"ویژگی‌ها بیش از {PersianText.FormatNumber(MaxAttributes)} مورد است."];
        var more = 0;
        void Add(string message) { if (errors.Count < 5) errors.Add(message); else more++; }
        foreach (var (k, v) in attrs)
        {
            var key = k.Length > 60 ? k[..60] + "…" : k;
            if (!AttributeKeyPattern().IsMatch(k)) Add($"نام ویژگی «{key}» باید با حرف لاتین شروع شود و فقط حرف، عدد و _ داشته باشد.");
            if (v is JsonObject) Add($"مقدار ویژگی «{key}» نمی‌تواند شیء باشد.");
            if (v is JsonArray a && a.Any(x => x is JsonObject or JsonArray)) Add($"فهرست ویژگی «{key}» فقط مقدار ساده می‌پذیرد.");
            if (v is JsonValue sv && sv.ToJsonString().Length > 1000) Add($"مقدار ویژگی «{key}» بیش از حد بلند است.");
        }
        if (more > 0) errors.Add($"و {PersianText.FormatNumber(more)} مورد دیگر در ویژگی‌ها.");
        return errors;
    }
}
