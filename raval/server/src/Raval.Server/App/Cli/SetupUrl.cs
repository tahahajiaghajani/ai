using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Raval.App.Install;

/// <summary>The server's address (HTTPS when on, else HTTP; default ports left out) and the one-time first-run link
/// written to setup-url.txt: https://host:port/?token=…</summary>
internal static class SetupUrl
{
    public static string Base(string host, int httpsPort, int httpPort)
    {
        var h = host.Trim().ToLowerInvariant();
        if (IPAddress.TryParse(h, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6) h = "[" + ip + "]";
        if (httpsPort > 0) return httpsPort == 443 ? $"https://{h}/" : $"https://{h}:{httpsPort.ToString(CultureInfo.InvariantCulture)}/";
        if (httpPort > 0) return httpPort == 80 ? $"http://{h}/" : $"http://{h}:{httpPort.ToString(CultureInfo.InvariantCulture)}/";
        throw new SetupException("both HTTPS and HTTP are turned off: the server would not be reachable");
    }

    public static string FirstRun(string host, int httpsPort, int httpPort, string token) =>
        Base(host, httpsPort, httpPort) + "?token=" + Uri.EscapeDataString(token);

    /// <summary>A local address for health checks: HTTP on 127.0.0.1 when on (it is never redirected for /api/health), else HTTPS.</summary>
    public static string Local(int httpsPort, int httpPort) =>
        httpPort > 0 ? $"http://127.0.0.1:{httpPort.ToString(CultureInfo.InvariantCulture)}" : $"https://127.0.0.1:{httpsPort.ToString(CultureInfo.InvariantCulture)}";
}
