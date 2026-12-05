using Raval.Core.Settings;

namespace Raval.Core.Auth;

/// <summary>Whom the security policy demands two-step sign-in of (<see cref="SecuritySettings.MfaRequired"/>): sign-in
/// (password and Windows), the account page, switching it off and API tokens all ask here.</summary>
public static class MfaPolicy
{
    public static bool Demands(SecuritySettings s, bool privileged) => s.MfaRequired == "all" || (s.MfaRequired == "admins" && privileged);
}
