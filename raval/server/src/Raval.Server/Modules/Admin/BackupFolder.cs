using Raval.App;
using Raval.Core.Data;
using Raval.Core.Hosting;

namespace Raval.Modules.Admin;

/// <summary>
/// The backups folder is raval.json's paths.backups (<see cref="BackupService.FolderOf"/>), shown on the Operations page
/// («پشتیبان‌گیری») and never changed there: a folder the database named would have the service write, list and delete
/// files wherever a restored package (or the application's own account) chose, and reach a network share with the
/// service's Windows credentials. An earlier version kept the folder in the backup settings («path»): <see cref="Earlier"/>
/// reads that value, no longer used, so that the page and the health check name it until it is written into raval.json
/// and the section is saved once (a save keeps only the section's own fields).
/// </summary>
public static class BackupFolderConfig
{
    /// <summary>The folder an earlier version stored in the backup settings (any spelling of the key), or null.</summary>
    public static Task<string?> Earlier(Db db, CancellationToken ct) =>
        db.Scalar<string?>("""
            select nullif(btrim(v.value #>> '{}'), '') from core.settings s cross join lateral jsonb_each(s.value) v
            where s.key = 'backup' and jsonb_typeof(s.value) = 'object' and lower(v.key) = 'path' and jsonb_typeof(v.value) = 'string'
            order by v.key limit 1
            """, ct: ct);

    /// <summary>The health check when there is something to say: an earlier folder that is no longer used.</summary>
    public static async Task<HealthCheck?> Check(Db db, RavalOptions options, CancellationToken ct)
    {
        if (await Earlier(db, ct) is not { } earlier) return null;
        var folder = BackupService.FolderOf(options);
        return new("backup_folder", "پوشهٔ پشتیبان", HealthRules.Warning,
            Same(earlier, folder)
                ? $"پشتیبان‌ها در پوشهٔ raval.json ({folder}) نوشته می‌شوند؛ نسخهٔ کهنهٔ آن در تنظیمات پایگاه داده مانده است. بخش «زمان‌بندی» پشتیبان‌گیری را یک بار ذخیره کنید تا پاک شود."
                : $"تنظیمات پایگاه داده پوشهٔ پشتیبان «{earlier}» را دارد که دیگر به کار نمی‌رود: پشتیبان‌ها و خروجی‌ها فقط در پوشهٔ paths.backups در raval.json هر سرور ({folder}) نوشته می‌شوند "
                  + "و پشتیبان‌هایی که پیش‌تر در آن پوشه نوشته شده‌اند از این سرور دیده یا حذف نمی‌شوند. اگر آن پوشه لازم است آن را در raval.json بنویسید و سرویس را دوباره راه‌اندازی کنید، "
                  + "سپس بخش «زمان‌بندی» پشتیبان‌گیری را یک بار ذخیره کنید.",
            new { earlier, folder });
    }

    /// <summary>Whether the earlier value names the folder in use (as a path, without touching it).</summary>
    internal static bool Same(string earlier, string folder)
    {
        try
        {
            return string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(earlier.Trim())), Path.TrimEndingDirectorySeparator(folder),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }
}
