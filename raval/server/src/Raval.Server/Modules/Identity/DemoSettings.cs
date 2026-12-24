using Raval.Core.Access;
using Raval.Core.Settings;

namespace Raval.Modules.Identity;

/// <summary>
/// Demo mode (docs/spec/DEMO.md §3): while on, the demo accounts (<c>iam.users.demo</c>) are offered for a one-click
/// sign-in and the header switches between them; a banner says the installation is a demo and the health page warns.
/// A demo package turns it on; an operator turns it off before the installation is used for real.
/// </summary>
[SettingsSection("demo", Perm.ManageSecurity)]
public sealed class DemoSettings : IValidatedSettings
{
    /// <summary>The demo accounts may be signed into without their password and switched between.</summary>
    public bool Enabled { get; set; }
    /// <summary>The banner's line (null: «نسخهٔ نمایشی»).</summary>
    public string? Notice { get; set; }

    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        if (Notice is { Length: > 200 }) errors["notice"] = ["متن اعلان حداکثر ۲۰۰ نویسه است."];
        return errors;
    }
}
