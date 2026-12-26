using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Core.Persian;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

/// <summary>
/// The sharing policy (SharePoint «Share» under the organisation's rules): what a holder of «share» who does not manage
/// an item's permissions may open it to. Whoever manages the item's permissions grants as before.
/// </summary>
[SettingsSection("sharing", Perm.ManageSecurity)]
public sealed class SharingSettings : IValidatedSettings
{
    /// <summary>Holders of «share» may share items at all.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>Only members of this group may share (null: everyone holding «share»).</summary>
    public Guid? SharersGroupId { get; set; }
    /// <summary>A share may name «همه».</summary>
    public bool AllowEveryone { get; set; }
    /// <summary>The most people a group, unit or role named in a share may stand for (0: shares name people only).</summary>
    public int MaxGroupSize { get; set; } = 50;
    /// <summary>A share without an end ends this many days later (0: shares may be open-ended).</summary>
    public int DefaultDays { get; set; } = 90;
    /// <summary>A share ends at most this many days later (0: no limit).</summary>
    public int MaxDays { get; set; } = 365;
    /// <summary>Items of these classifications (their own or a container's) are not shared.</summary>
    public List<string> BlockedSensitivities { get; set; } = ["secret"];

    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (MaxGroupSize < 0) errors["maxGroupSize"] = ["عدد منفی معنا ندارد."];
        if (DefaultDays < 0) errors["defaultDays"] = ["عدد منفی معنا ندارد."];
        if (MaxDays < 0) errors["maxDays"] = ["عدد منفی معنا ندارد."];
        else if (MaxDays > 0 && DefaultDays > MaxDays)
            errors["defaultDays"] = ["مدت پیش‌فرض از بیشترین مدت بیشتر است."];
        if (BlockedSensitivities.FirstOrDefault(s => !Sensitivity.Levels.Contains(s)) is { } bad)
            errors["blockedSensitivities"] = [$"«{bad}» طبقه‌بندی شناخته‌شده‌ای نیست."];
        return errors;
    }
}

/// <summary>Enforces <see cref="SharingSettings"/> for <see cref="Securables.AddAssignment"/> (<see cref="ISharingPolicy"/>).</summary>
public sealed class SharingPolicy(SettingsService settings, AccessService access, PrincipalDirectory directory, Db db) : ISharingPolicy
{
    public async Task<string?> Refusal(UserContext who, SecurableRow item, CancellationToken ct)
    {
        var s = await settings.Get<SharingSettings>(ct);
        if (!s.Enabled) return "اشتراک‌گذاری موارد خاموش است؛ از مدیر دسترسی‌های این مورد بخواهید.";
        if (s.SharersGroupId is { } group && who.User is { } me && !(await access.Principals(me.Id, ct)).Groups.Contains(group))
        {
            var name = await db.Scalar<string?>("select name from iam.groups where id = @group", new { group }, ct) ?? "گروه تعیین‌شده";
            return $"فقط اعضای گروه «{name}» موارد را به اشتراک می‌گذارند.";
        }
        var level = await Sensitivity.Effective(db, item.Id, ct);
        if (s.BlockedSensitivities.Contains(level))
            return $"این مورد «{Sensitivity.Label(level)}» طبقه‌بندی شده است و به اشتراک گذاشته نمی‌شود.";
        return null;
    }

    public async Task<AssignmentInput> Check(UserContext who, SecurableRow item, AssignmentInput share, CancellationToken ct)
    {
        var s = await settings.Get<SharingSettings>(ct);
        switch (share.PrincipalType)
        {
            case "everyone" when !s.AllowEveryone:
                throw ApiException.Forbidden("اشتراک‌گذاری با «همه» مجاز نیست.");
            case "group" or "org_unit" or "role":
                if (s.MaxGroupSize == 0) throw ApiException.Forbidden("موارد فقط با افراد به اشتراک گذاشته می‌شوند.");
                var people = (await directory.UsersOf(share.PrincipalType, share.PrincipalId, share.ScopeUnitId, share.IncludeDescendants, ct)).Count;
                if (people > s.MaxGroupSize)
                    throw ApiException.Forbidden($"این گیرنده {PersianText.ToPersianDigits(people.ToString())} نفر را در بر می‌گیرد؛ " +
                                                 $"اشتراک‌گذاری با بیش از {PersianText.ToPersianDigits(s.MaxGroupSize.ToString())} نفر مجاز نیست.");
                break;
        }
        var today = Jalali.ToTehran(DateTime.UtcNow).Date;
        if (share.ValidTo is null && s.DefaultDays > 0)
            share = share with { ValidTo = Securables.NormalizeValidity(DateTime.SpecifyKind(today.AddDays(s.DefaultDays), DateTimeKind.Unspecified), endOfDay: true) };
        if (s.MaxDays > 0 && (share.ValidTo is null || share.ValidTo > Securables.NormalizeValidity(DateTime.SpecifyKind(today.AddDays(s.MaxDays), DateTimeKind.Unspecified), endOfDay: true)))
            throw ApiException.BadRequest($"اشتراک حداکثر {PersianText.ToPersianDigits(s.MaxDays.ToString())} روز اعتبار دارد.");
        return share;
    }

    public async Task<SharingRules> Rules(CancellationToken ct)
    {
        var s = await settings.Get<SharingSettings>(ct);
        return new SharingRules(s.AllowEveryone, s.MaxGroupSize, s.DefaultDays, s.MaxDays);
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        var g = api.Group("/sharing", "identity");
        // the shares the person made, to review and take back (DELETE /api/securables/{id}/permissions/{assignmentId})
        g.MapGet("/mine", async (UserContext who, Securables securables, CancellationToken ct) =>
        {
            who.Require();
            return Results.Ok(await securables.SharesBy(who, ct));
        });
    }
}
