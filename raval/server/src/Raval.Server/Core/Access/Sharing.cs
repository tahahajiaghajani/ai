using Raval.Core.Auth;
using Raval.Core.Data;

namespace Raval.Core.Access;

/// <summary>
/// The organisation's sharing policy (SharePoint «Share»): what a holder of «share» who does not manage an item's
/// permissions may open the item to. Modules/Identity implements it (<c>SharingPolicy</c>, settings section «sharing»);
/// <see cref="Securables.AddAssignment"/> asks it for every share, never for the grants of whoever manages the ACL.
/// </summary>
public interface ISharingPolicy
{
    /// <summary>Why the person may not share this item at all (sharing off, not among the sharers, the item's
    /// classification), or null.</summary>
    Task<string?> Refusal(UserContext who, SecurableRow item, CancellationToken ct);

    /// <summary>The share as it is kept (a default expiry filled in), or an <c>ApiException</c> saying why the policy
    /// refuses it (everyone, a group larger than allowed, an expiry too far away).</summary>
    Task<AssignmentInput> Check(UserContext who, SecurableRow item, AssignmentInput share, CancellationToken ct);

    /// <summary>What the share form needs to offer only what the policy allows.</summary>
    Task<SharingRules> Rules(CancellationToken ct);
}

/// <param name="AllowEveryone">«همه» may be named.</param>
/// <param name="MaxGroupSize">The most people a group, unit or role named in a share may stand for (0: only people;
/// null: no limit).</param>
/// <param name="DefaultDays">A share without an end gets one this many days away (0: none).</param>
/// <param name="MaxDays">A share ends at most this many days away (0: no limit).</param>
public sealed record SharingRules(bool AllowEveryone, int? MaxGroupSize, int DefaultDays, int MaxDays)
{
    /// <summary>Without a policy (no module registered one): nothing beyond the person's own rights.</summary>
    public static readonly SharingRules Open = new(true, null, 0, 0);
}

/// <summary>
/// Classification of a securable (<c>iam.securables.sensitivity</c>): public, internal, confidential, secret. An item is
/// as sensitive as the most sensitive of itself and its containers (a document in a secret library is secret).
/// </summary>
public static class Sensitivity
{
    public static readonly string[] Levels = ["public", "internal", "confidential", "secret"];

    public static readonly IReadOnlyDictionary<string, string> Labels = new Dictionary<string, string>
    {
        ["public"] = "عمومی", ["internal"] = "داخلی", ["confidential"] = "محرمانه", ["secret"] = "سری",
    };

    public static string Label(string? level) => level is not null && Labels.TryGetValue(level, out var l) ? l : level ?? "";

    /// <summary>Order of the levels (an unknown value counts as internal).</summary>
    public static int Rank(string? level) => Array.IndexOf(Levels, level) is var i and >= 0 ? i : 1;

    /// <summary>The classification the item carries: the highest of its own and its containers', up to the root.</summary>
    public static async Task<string> Effective(Db db, Guid securableId, CancellationToken ct = default)
    {
        var chain = (await db.Query<string>("""
            with recursive up(id, parent_id, sensitivity, depth) as (
              select id, parent_id, sensitivity, 0 from iam.securables where id = @securableId
              union all
              select s.id, s.parent_id, s.sensitivity, up.depth + 1 from iam.securables s join up on s.id = up.parent_id where up.depth < 64)
            select sensitivity from up
            """, new { securableId }, ct)).ToList();
        return chain.Count == 0 ? "internal" : chain.MaxBy(Rank)!;
    }
}
