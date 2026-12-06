using Raval.Core.Access;

namespace Raval.Core.Auth;

/// <summary>
/// Who counts as an administrator for the security policy (the «مدیران» network rule): a system administrator, or anyone
/// who can come to hold a global right that manages the system, its people or its security, or reads its audit log —
/// through a permission level given to them, their groups (dynamic ones too, at any moment), unit or business role,
/// conditional, future or disabled alike (<see cref="AccessService.PotentialGlobal(PrincipalSet, CancellationToken)"/>).
/// Browsing the directory, creating workspaces and watching the system's health make nobody one.
/// </summary>
public static class Administrators
{
    public static readonly Perm Rights = Perms.AllGlobal & ~(Perm.ViewDirectory | Perm.CreateWorkspaces | Perm.ViewSystemHealth);

    public static async Task<bool> Is(AccessService access, PrincipalSet p, CancellationToken ct = default) =>
        p.IsSystemAdmin || ((await access.PotentialGlobal(p, ct)) & Rights) != Perm.None;
}
