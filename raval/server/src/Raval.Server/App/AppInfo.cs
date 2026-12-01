using System.Reflection;

namespace Raval.App;

/// <summary>
/// The product's names in ONE place. Internal identifiers (schemas, settings keys, the RAVAL_* environment
/// variables, cookie names) never derive from the display name, so a rename touches only this file,
/// packaging/edition.json and the web app's constants.
/// </summary>
public static class AppInfo
{
    public const string Name = "روال";
    public const string NameEn = "Raval";
    public const string Tagline = "فرایندساز، فرم‌ساز و دستیار هوشمند سازمانی";
    public const string TaglineEn = "Intelligent process, form and document platform";
    public const string ServiceName = "Raval";
    public const string DbServiceName = "RavalDB";
    public const string SessionCookie = "raval_session";
    public const string CsrfHeader = "X-Raval-Request";

    public static string Version { get; } =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0]
        ?? typeof(AppInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
}
