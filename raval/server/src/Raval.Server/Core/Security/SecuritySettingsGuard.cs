using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Settings;

namespace Raval.Core.Security;

/// <summary>
/// The security section is refused when, saved, it would shut people out in a way only a database edit (or
/// «raval reset-security») undoes: an address allow list or a network rule that does not let in the administrator who
/// saves it from where they are (their own sign-in, and their own session, which is checked on every request:
/// <see cref="NetworkPolicy"/>), a rule naming a person, group, role or unit that does not exist, and local sign-in
/// switched off while no directory is connected (every account is then local: nobody but the system administrators
/// could sign in). An emergency account's session is not held to where it is (<see cref="EmergencyAccess.Exempt"/>), so a
/// policy that leaves its address out shuts it out of nothing: from wherever it is, it puts right the policy that shut
/// everyone else out, and is not made to add its own address for everyone. Its errors come together with the section's
/// own (<see cref="SecuritySettings.Validate"/>), so one save shows them all.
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
        if (!errors.ContainsKey("networkRules")) await RulesNameWhatExists(incoming, errors, ct);
        if (!errors.ContainsKey("ipAllowList") && !errors.ContainsKey("networkRules") && who.User is { } me && !EmergencyAccess.Exempt(me)
            && await services.GetRequiredService<NetworkPolicy>().Refusal(incoming, me.Id, who.Client, ct) is { } refused)
        {
            // the address seen is this server's own: a reverse proxy here that server.trustedProxies does not name, or the
            // named one sending no X-Forwarded-For (or someone at the server, who is not the console while one is named)
            var proxy = who.Client.Address is not { } seen || !IPAddress.IsLoopback(seen) ? ""
                : services.GetService<ProxyWatch>() is { ProxyHere: true }
                    ? " این نشانی خود سرور است: پراکسی روی همین سرور که در server.trustedProxies آمده نشانی کاربر را در X-Forwarded-For نمی‌فرستد (آن را در پراکسی روشن کنید)، یا از خود سرور کار می‌کنید که تا پراکسی‌ای روی آن نام برده شده کنسول به شمار نمی‌آید."
                    : " درخواست‌ها از راه پراکسی‌ای روی همین سرور می‌رسند که در server.trustedProxies فایل raval.json نیامده؛ نشانی آن را آنجا بیفزایید (پراکسی باید X-Forwarded-For بفرستد).";
            if (refused.Rule is null)
                SettingsRules.Add(errors, "ipAllowList",
                    $"نشانی شما ({who.Ip}) در این فهرست نیست و با ذخیرهٔ آن خودتان هم بیرون می‌مانید؛ نشانی یا شبکهٔ خود را هم به فهرست بیفزایید.{proxy}");
            else
                SettingsRules.Add(errors, "networkRules",
                    $"قاعدهٔ «{refused.Rule.Name}» شما را هم دربر می‌گیرد و نشانی شما ({who.Ip}) در شبکه‌های آن نیست؛ با ذخیرهٔ آن خودتان هم بیرون می‌مانید.{proxy}");
        }
        if (!incoming.AllowLocalLogin && !await DirectoryConnected(ct))
            SettingsRules.Add(errors, "allowLocalLogin",
                "تا اتصال به Active Directory روشن نیست همهٔ حساب‌ها محلی‌اند و با بستن ورود محلی کسی جز مدیران سامانه وارد نمی‌شود.");
        if (errors.Count > 0) throw ApiException.Validation(errors);
    }

    /// <summary>A rule names a person, group, business role or unit that exists (one deleted since names nobody).</summary>
    private async Task RulesNameWhatExists(SecuritySettings s, Dictionary<string, string[]> errors, CancellationToken ct)
    {
        var db = services.GetRequiredService<Db>();
        foreach (var r in s.NetworkRules)
        {
            if (r?.PrincipalId is not { } id) continue;
            var (sql, what) = r.PrincipalType switch
            {
                "user" => ("select exists(select 1 from iam.users where id = @id and deleted_at is null)", "کاربر"),
                "group" => ("select exists(select 1 from iam.groups where id = @id and deleted_at is null)", "گروه"),
                "role" => ("select exists(select 1 from iam.roles where id = @id)", "سمت"),
                "org_unit" => ("select exists(select 1 from iam.org_units where id = @id and deleted_at is null)", "واحد"),
                _ => (null, ""),
            };
            if (sql is not null && !await db.Scalar<bool>(sql, new { id }, ct))
                SettingsRules.Add(errors, "networkRules", $"«{r.Name?.Trim()}»: {what} این قاعده پیدا نشد.");
        }
    }

    private async Task<bool> DirectoryConnected(CancellationToken ct) =>
        services.GetService<IDirectoryAuthenticator>() is { } directory && await directory.Enabled(ct);
}
