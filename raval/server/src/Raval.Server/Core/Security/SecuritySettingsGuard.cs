using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Core.Security;

/// <summary>
/// The security section is refused when, saved, it would shut people out in a way only a database edit (or
/// «raval reset-security») undoes: an address allow list that does not let in the administrator who saves it (their own
/// sign-in, and their own session once the list is checked on each request), and local sign-in switched off while no
/// directory is connected (every account is then local: nobody but the system administrators could sign in). Its
/// errors come together with the section's own (<see cref="SecuritySettings.Validate"/>), so one save shows them all.
/// </summary>
public sealed class SecuritySettingsGuard(IServiceProvider services) : ISettingsSaveGuard
{
    public async Task Check(UserContext who, Type section, JsonNode body, CancellationToken ct)
    {
        if (section != typeof(SecuritySettings)) return;
        SecuritySettings incoming;
        try { incoming = body.Deserialize<SecuritySettings>(Json.Options) ?? throw ApiException.BadRequest("تنظیمات خالی است."); }
        catch (JsonException) { throw ApiException.BadRequest("تنظیمات امنیتی خوانده نشد."); }
        var errors = incoming.Validate();
        if (!errors.ContainsKey("ipAllowList") && !PasswordPolicy.IpAllowed(incoming, who.Ip))
            SettingsRules.Add(errors, "ipAllowList",
                $"نشانی شما ({who.Ip}) در این فهرست نیست و با ذخیرهٔ آن خودتان هم بیرون می‌مانید؛ نشانی یا شبکهٔ خود را هم به فهرست بیفزایید.");
        if (!incoming.AllowLocalLogin && !await DirectoryConnected(ct))
            SettingsRules.Add(errors, "allowLocalLogin",
                "تا اتصال به Active Directory روشن نیست همهٔ حساب‌ها محلی‌اند و با بستن ورود محلی کسی جز مدیران سامانه وارد نمی‌شود.");
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }

    private async Task<bool> DirectoryConnected(CancellationToken ct) =>
        services.GetService<IDirectoryAuthenticator>() is { } directory && await directory.Enabled(ct);
}
