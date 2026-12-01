using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.Modules.Identity.Directory;

/// <summary>
/// The directory section hands out what memberships carry: a mapped directory group makes its members members of a
/// local group, a mapped department (or the default unit) puts people in an org unit, and the server that is asked
/// decides who signs in as which directory account, which imported groups they are in and what their profile says.
/// Like adding a member on the group page, an administrator who is not a system administrator may neither add nor
/// remove a mapping whose group or unit carries global rights they do not hold, nor change who the directory is
/// (server, account, search bases, filters, attribute names, domain) while it vouches for accounts, groups or units
/// with such rights. Mapping targets must exist (groups: local ones, as the sync requires).
/// </summary>
public sealed class DirectorySettingsGuard(SettingsService settings, AccessService access, PrincipalDirectory directory, Db db) : ISettingsSaveGuard
{
    public async Task Check(UserContext who, Type section, JsonNode body, CancellationToken ct)
    {
        if (section != typeof(DirectorySettings)) return;
        DirectorySettings incoming;
        try { incoming = body.Deserialize<DirectorySettings>(Json.Options) ?? throw ApiException.BadRequest("تنظیمات خالی است."); }
        catch (JsonException) { throw ApiException.BadRequest("تنظیمات دایرکتوری خوانده نشد."); }
        await ValidateTargets(incoming, ct);
        if (who.IsSystem || who.User?.IsSystemAdmin == true) return;
        var current = await settings.Get<DirectorySettings>(ct);

        var carried = Perm.None;
        foreach (var g in Changed(Groups(current), Groups(incoming))) carried |= await access.GlobalCarriedBy("group", g, ct);
        foreach (var u in Changed(Units(current), Units(incoming))) carried |= await access.GlobalCarriedBy("org_unit", u, ct);
        if (current.DefaultUnitId != incoming.DefaultUnitId)
            foreach (var u in new[] { current.DefaultUnitId, incoming.DefaultUnitId })
                if (u is { } unit) carried |= await access.GlobalCarriedBy("org_unit", unit, ct);
        await access.DemandGrantable(who, carried, ct);

        if (!IdentityChanged(current, incoming)) return;
        var mine = await access.Global(who, ct);
        if ((await Vouched(current, incoming, mine, ct) & ~mine) != Perm.None)
            throw ApiException.Forbidden("این دایرکتوری حساب‌ها، گروه‌ها یا واحدهایی با دسترسی‌های سامانه‌ای بیشتر از شما را پوشش می‌دهد؛ " +
                                         "تغییر سرور، حساب سرویس، مسیرها، فیلترها و نام ویژگی‌های آن با مدیر سامانه است.");
    }

    private static Dictionary<(string Key, Guid Target), Guid> Groups(DirectorySettings s) =>
        s.GroupMappings.Where(m => !string.IsNullOrWhiteSpace(m.DirectoryGroup))
            .Select(m => (Key: m.DirectoryGroup.Trim().ToLowerInvariant(), Target: m.GroupId)).Distinct().ToDictionary(x => x, x => x.Target);

    private static Dictionary<(string Key, Guid Target), Guid> Units(DirectorySettings s) =>
        s.UnitMappings.Where(m => !string.IsNullOrWhiteSpace(m.Department))
            .Select(m => (Key: PersianText.Normalize(m.Department), Target: m.OrgUnitId)).Distinct().ToDictionary(x => x, x => x.Target);

    /// <summary>Targets of the mappings that were added or removed (a changed target is both).</summary>
    private static HashSet<Guid> Changed(Dictionary<(string, Guid), Guid> before, Dictionary<(string, Guid), Guid> after) =>
        [.. before.Keys.Except(after.Keys).Concat(after.Keys.Except(before.Keys)).Select(k => k.Item2)];

    private async Task ValidateTargets(DirectorySettings s, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var groups = Groups(s).Values.Distinct().ToArray();
        var local = (await db.Query<Guid>("select id from iam.groups where id = any(@groups) and kind = 'local' and deleted_at is null", new { groups }, ct)).ToHashSet();
        var badGroups = s.GroupMappings.Where(m => !string.IsNullOrWhiteSpace(m.DirectoryGroup) && !local.Contains(m.GroupId))
            .Select(m => $"گروه مقصد نگاشت «{m.DirectoryGroup.Trim()}» پیدا نشد یا محلی نیست.").ToArray();
        if (badGroups.Length > 0) errors["groupMappings"] = badGroups;
        var units = Units(s).Values.Append(s.DefaultUnitId ?? Guid.Empty).Distinct().ToArray();
        var known = (await db.Query<Guid>("select id from iam.org_units where id = any(@units) and deleted_at is null", new { units }, ct)).ToHashSet();
        var badUnits = s.UnitMappings.Where(m => !string.IsNullOrWhiteSpace(m.Department) && !known.Contains(m.OrgUnitId))
            .Select(m => $"واحد مقصد ادارهٔ «{m.Department.Trim()}» پیدا نشد.").ToArray();
        if (badUnits.Length > 0) errors["unitMappings"] = badUnits;
        if (s.DefaultUnitId is { } d && !known.Contains(d)) errors["defaultUnitId"] = ["واحد پیش‌فرض پیدا نشد."];
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }

    /// <summary>Whether the save changes who the directory is or how its entries become accounts and memberships.</summary>
    private static bool IdentityChanged(DirectorySettings a, DirectorySettings b)
    {
        static string N(string? s) => s?.Trim() ?? "";
        static bool Same(string? x, string? y) => string.Equals(N(x), N(y), StringComparison.OrdinalIgnoreCase);
        return a.Enabled != b.Enabled || !Same(a.Host, b.Host) || a.Port != b.Port || !Same(a.Security, b.Security)
            || a.ValidateCertificate != b.ValidateCertificate || !Same(a.BindDn, b.BindDn)
            || (b.BindPassword != SettingsService.Mask && N(a.BindPassword) != N(b.BindPassword))
            || !Same(a.BaseDn, b.BaseDn) || !Same(a.UserBaseDn, b.UserBaseDn) || !Same(a.GroupBaseDn, b.GroupBaseDn)
            || N(a.UserFilter) != N(b.UserFilter) || N(a.GroupFilter) != N(b.GroupFilter)
            || JsonSerializer.Serialize(a.Attributes, Json.Options) != JsonSerializer.Serialize(b.Attributes, Json.Options)
            || !Same(a.Domain, b.Domain) || !Same(a.UpnSuffix, b.UpnSuffix) || a.ImportGroups != b.ImportGroups || a.MapDepartments != b.MapDepartments;
    }

    /// <summary>
    /// Global rights beyond <paramref name="mine"/> that the directory (as configured before or after the save) can put in
    /// someone's hands: grants on the system root to directory accounts, to groups the directory fills (imported groups,
    /// mapped groups and the groups above them, dynamic groups whose rules read profile values the directory supplies),
    /// to units it places people in (mapped and default units, any unit when departments are matched by name) and to
    /// business roles directory accounts hold. Only grants with rights beyond <paramref name="mine"/> are looked into.
    /// </summary>
    private async Task<Perm> Vouched(DirectorySettings before, DirectorySettings after, Perm mine, CancellationToken ct)
    {
        var root = await access.Securable(WellKnown.SystemSecurable, ct) ?? throw ApiException.NotFound();
        var now = DateTime.UtcNow;
        var grants = (await access.Acl(root.AclId, ct))
            .Where(a => a.Effect == "allow" && (a.ValidTo is not { } to || to > now) && ((Perm)a.Permissions & (Perm)Perms.GlobalMask & ~mine) != Perm.None)
            .ToList();
        var vouched = await db.Scalar<bool>("select exists(select 1 from iam.users where source = 'ldap' and is_system_admin and deleted_at is null)", ct: ct)
            ? Perms.AllGlobal : Perm.None;
        if (grants.Count == 0) return vouched;
        var ldapUsers = (await db.Query<Guid>("select id from iam.users where source = 'ldap' and deleted_at is null", ct: ct)).ToHashSet();
        var mappedGroups = Groups(before).Values.Concat(Groups(after).Values).ToArray();
        var mappedUnits = Units(before).Values.Concat(Units(after).Values)
            .Concat(new[] { before.DefaultUnitId, after.DefaultUnitId }.Where(u => u is not null).Select(u => u!.Value)).ToArray();
        var anyUnit = before.MapDepartments || after.MapDepartments;
        foreach (var a in grants)
        {
            var reached = a.PrincipalType switch
            {
                "everyone" => true,
                "user" => a.PrincipalId is { } u && ldapUsers.Contains(u),
                "group" => a.PrincipalId is { } g && await db.Scalar<bool>("""
                    with recursive down(id) as (
                      select @g::uuid
                      union
                      select gg.child_id from iam.group_groups gg join down on gg.parent_id = down.id)
                    select exists(select 1 from down join iam.groups x on x.id = down.id and x.deleted_at is null
                                  where x.kind in ('ldap', 'dynamic') or x.id = any(@mappedGroups))
                    """, new { g, mappedGroups }, ct),
                "org_unit" => anyUnit || (a.PrincipalId is { } unit && await db.Scalar<bool>("""
                    select exists(select 1 from iam.org_units o where o.id = any(@mappedUnits) and (o.id = @unit or (@desc and @unit = any(o.path))))
                    """, new { mappedUnits, unit, desc = a.IncludeDescendants }, ct)),
                _ => false,
            };
            // and the people behind it today: signing in as a directory account is a matter of the server asked
            if (!reached && a.PrincipalType is "group" or "org_unit" or "role")
                reached = (await directory.UsersOf(a.PrincipalType, a.PrincipalId, a.ScopeUnitId, a.IncludeDescendants, ct)).Overlaps(ldapUsers);
            if (reached) vouched |= (Perm)a.Permissions & (Perm)Perms.GlobalMask;
        }
        return vouched;
    }
}
