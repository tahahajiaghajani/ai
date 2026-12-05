using System.Globalization;

namespace Raval.App;

/// <summary>
/// raval.exe formats and parses with the invariant culture, whatever regional format the account it runs as has. A
/// bank's server is often set to Persian, and .NET's fa-IR writes "yyyy-MM-dd" in the Persian calendar (1405-09-14),
/// decimals with «٫» and AM/PM in Persian: dates sent to PostgreSQL, to llama-server's command line, to expressions and
/// to exports would change with a server's settings. What people read is Persian through Jalali, faNum and the web app,
/// never through the process culture. Program.Main calls this first; the tests run with it as well
/// (tests/Raval.Tests/Infrastructure/TestCulture.cs), as on Linux, whose C locale .NET maps to the invariant culture.
/// </summary>
public static class ProcessCulture
{
    public static void UseInvariant()
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
    }
}
