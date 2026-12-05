using Raval.Core.Access;
using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <summary>Whom the security policy demands two-step sign-in of (<see cref="SecuritySettings.MfaRequired"/>): sign-in
/// (password and Windows), the account page, switching it off and API tokens all ask here. «admins» is everyone
/// <see cref="Administrators.Is"/> counts — a system administrator, or anyone who holds or may come to hold a right that
/// manages the system, its people or its security, or reads its audit log, however they hold it (the same people as the
/// «مدیران» network rule).</summary>
public static class MfaPolicy
{
    public static async Task<bool> Demands(SecuritySettings s, AccessService access, Guid userId, CancellationToken ct = default) =>
        s.MfaRequired == "all" || s.MfaRequired == "admins" && await Administrators.Is(access, await access.Principals(userId, ct), ct);
}
