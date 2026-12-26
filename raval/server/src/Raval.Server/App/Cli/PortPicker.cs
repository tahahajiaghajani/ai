using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Raval.App.Install;

internal enum PortMode { Auto, Disabled, Explicit }

/// <summary>A port as given on the command line: "auto" (or nothing), 0/"off" (turned off) or a number.</summary>
internal readonly record struct PortRequest(PortMode Mode, int Port = 0)
{
    public static readonly PortRequest Auto = new(PortMode.Auto);
    public static readonly PortRequest Off = new(PortMode.Disabled);
    public static PortRequest Of(int port) => new(PortMode.Explicit, port);

    public static PortRequest Parse(string? text, string option, bool allowOff)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase)) return Auto;
        var t = text.Trim();
        if (t == "0" || t.Equals("off", StringComparison.OrdinalIgnoreCase))
            return allowOff ? Off : throw new UsageException($"{option} cannot be turned off");
        if (int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535) return Of(p);
        throw new UsageException($"{option}: '{text}' is not a port (1-65535), 'auto'{(allowOff ? " or 0 (off)" : "")}");
    }

    public override string ToString() => Mode switch { PortMode.Auto => "auto", PortMode.Disabled => "off", _ => Port.ToString(CultureInfo.InvariantCulture) };
}

internal sealed record PortChoice(int Port, string? Note);

/// <summary>
/// Port selection of `raval setup`: a given port is used as given and must be free; "auto" keeps the port of an
/// existing raval.json (upgrade) when it is still free, else takes the first free candidate (443 → 8443 → 9443 …,
/// 80 → 8080 → 8081 …, 5432 → 5433 …). Ports already chosen for another service are never reused.
/// </summary>
internal static class PortPicker
{
    public static readonly int[] Https = [443, 8443, 9443, 10443, 11443, 12443, 13443, 14443, 15443, 16443];
    // never 18080+: the AI runtime's llama-server processes listen there (ai.basePort)
    public static readonly int[] Http = [80, 8080, 8081, 8082, 8000, 8888, 9080, 10080, 11080, 12080];
    public static readonly int[] Pg = [.. Enumerable.Range(5432, 20)];
    public static readonly int[] DevHttp = [.. Enumerable.Range(5080, 20)];
    public static readonly int[] DevHttps = [.. Enumerable.Range(5443, 20)];

    /// <param name="what">a name for messages ("HTTPS")</param>
    /// <param name="request">what the command line asked for</param>
    /// <param name="current">the port of the existing raval.json (null on a first install; 0 = turned off)</param>
    /// <param name="candidates">the automatic choices, in order of preference</param>
    /// <param name="isFree">whether nothing listens on the port (and it can be bound)</param>
    /// <param name="taken">ports already chosen for the other services of this installation (the choice is added)</param>
    public static PortChoice Pick(string what, PortRequest request, int? current, IReadOnlyList<int> candidates, Func<int, bool> isFree, ICollection<int> taken)
    {
        if (request.Mode == PortMode.Disabled) return new(0, $"{what} is turned off");
        if (request.Mode == PortMode.Explicit)
        {
            var p = request.Port;
            if (taken.Contains(p)) throw new SetupException($"port {p} is given for {what} and for another service of this installation: choose different ports");
            if (!isFree(p)) throw new SetupException($"port {p} ({what}) is already in use by another program: free it, choose another port, or use 'auto'");
            taken.Add(p);
            return new(p, null);
        }
        if (current == 0) return new(0, $"{what} stays turned off (raval.json)");
        string? note = null;
        if (current is int c && c > 0)
        {
            if (!taken.Contains(c) && isFree(c))
            {
                taken.Add(c);
                return new(c, $"{what} keeps port {c} (raval.json)");
            }
            note = $"{what} port {c} of raval.json is now in use by another program";
        }
        foreach (var p in candidates)
        {
            if (taken.Contains(p) || !isFree(p)) continue;
            taken.Add(p);
            var moved = p == candidates[0] ? $"{what} uses port {p}" : $"{what} uses port {p} (port {candidates[0]} is in use)";
            return new(p, note is null ? moved : $"{note}: moved to {p}");
        }
        throw new SetupException($"no free port for {what} among {string.Join(", ", candidates)}: give one with the port option");
    }

    /// <summary>Nothing listens on the port and it can be bound (on all addresses, or on 127.0.0.1 only).</summary>
    public static bool IsFree(int port, bool loopbackOnly = false)
    {
        try
        {
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port)) return false;
        }
        catch { /* the table is not available here: the bind test decides */ }
        try
        {
            var listener = new TcpListener(loopbackOnly ? IPAddress.Loopback : IPAddress.Any, port);
            // without SO_EXCLUSIVEADDRUSE Windows lets a second socket bind a port a specific address already holds
            if (OperatingSystem.IsWindows()) listener.ExclusiveAddressUse = true;
            listener.Start();
            listener.Stop();
            return true;
        }
        catch (SocketException) { return false; }
    }

    public static bool Listening(int port)
    {
        try { return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port); }
        catch { return false; }
    }
}
