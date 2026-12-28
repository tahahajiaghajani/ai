using Raval.App;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Http;
using Raval.Core.Modules;
using Raval.Modules.Identity;

namespace Raval.Modules.Admin;

/// <summary>
/// The antivirus command of this server, shown on the Operations page («بارگذاری فایل») and never changed there: it is
/// raval.json's storage.antivirusCommand (<see cref="StorageOptions.AntivirusCommand"/>), the program the service runs as its
/// own account on every upload, which only whoever configures the machine chooses — not a browser, and not the database,
/// which a restored package or the application's own account writes. An earlier version kept it in the storage settings:
/// <see cref="Earlier"/> reads that value, no longer run, so that the page and the health check can say so until it is
/// written into raval.json and the section is saved once (a save keeps only the section's own fields).
/// </summary>
public static class AntivirusConfig
{
    /// <summary>The command an earlier version stored in the storage settings (any spelling of the key), or null.</summary>
    public static Task<string?> Earlier(Db db, CancellationToken ct) =>
        db.Scalar<string?>("""
            select nullif(btrim(v.value #>> '{}'), '') from core.settings s cross join lateral jsonb_each(s.value) v
            where s.key = 'storage' and jsonb_typeof(s.value) = 'object' and lower(v.key) = 'antiviruscommand' and jsonb_typeof(v.value) = 'string'
            order by v.key limit 1
            """, ct: ct);

    /// <summary>The health check when there is something to say: an earlier command that is no longer run.</summary>
    public static async Task<HealthCheck?> Check(Db db, RavalOptions options, CancellationToken ct)
    {
        if (await Earlier(db, ct) is not { } earlier) return null;
        var same = string.Equals(earlier.Trim(), options.Storage.AntivirusCommand?.Trim(), StringComparison.Ordinal);
        return new("antivirus", "فرمان ضدویروس", HealthRules.Warning,
            same
                ? "فرمان ضدویروس از raval.json اجرا می‌شود؛ نسخهٔ کهنهٔ آن در تنظیمات پایگاه داده مانده است. بخش «بارگذاری فایل» را یک بار ذخیره کنید تا پاک شود."
                : "تنظیمات پایگاه داده فرمان ضدویروسی دارد که دیگر اجرا نمی‌شود: فرمان ضدویروس فقط از raval.json هر سرور (storage.antivirusCommand) خوانده می‌شود. "
                  + "اگر لازم است آن را در raval.json بنویسید و سرویس را دوباره راه‌اندازی کنید، سپس بخش «بارگذاری فایل» را یک بار ذخیره کنید.",
            new { configured = !string.IsNullOrWhiteSpace(options.Storage.AntivirusCommand) });
    }

    public static void Map(IEndpointRouteBuilder api)
    {
        api.Group("/admin/antivirus", "admin").MapGet("/", async (UserContext who, AccessService access, RavalOptions options, Db db, CancellationToken ct) =>
        {
            await access.DemandGlobal(who, Perm.ManageSystem, ct);
            return Results.Ok(new
            {
                command = string.IsNullOrWhiteSpace(options.Storage.AntivirusCommand) ? null : options.Storage.AntivirusCommand,
                machine = Environment.MachineName,
                earlier = await Earlier(db, ct),
            });
        });
    }
}
