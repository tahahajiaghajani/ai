using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Raval.Core.Persian;

namespace Raval.Core.Security;

/// <summary>
/// IP addresses and networks, read by one grammar wherever Raval takes them — the allow list and the network rules of the
/// security policy, an API token's networks, and the condition language's «inCidr» (in memory here, in SQL
/// <c>core.cond_inet</c>, in the browser web/src/lib/conditions.ts <c>address</c>/<c>network</c>):
/// an IPv4 address is four decimal numbers of 0–255 joined by dots (10.1.2.3; 010.001.002.003 is the same address — never
/// octal, never "10.1" or hex as IPAddress.Parse reads them); an IPv6 address is eight groups of one to four hex digits,
/// "::" once for a run of zero groups, the last two optionally written as an IPv4 address, and no zone ("%eth0"). An
/// IPv4-mapped IPv6 address (::ffff:10.1.2.3) is that IPv4 address. Persian and Arabic digits are digits, and white space
/// around the text (.NET's, as the condition language's blank) is no part of it.
/// A network is an address with an optional "/prefix" of one to three digits (at most 32 for IPv4, 128 for IPv6); without
/// one, the address alone. Bits after the prefix are cleared ("192.168.10.1/24" is 192.168.10.0/24); an IPv4-mapped
/// network address is an IPv4 one, so its prefix is at most 32 too.
/// </summary>
public static class Networks
{
    /// <summary>The address the text names (IPv4-mapped ones as IPv4), or null when it names none.</summary>
    public static IPAddress? Address(string? text) =>
        text is null ? null : Exact(PersianText.ToLatinDigits(text).Trim());

    /// <summary>The network an entry names (bits after its prefix cleared), or false when it names none.</summary>
    public static bool TryParse(string? entry, out IPNetwork network)
    {
        network = default;
        if (entry is null) return false;
        var s = PersianText.ToLatinDigits(entry).Trim();
        var slash = s.IndexOf('/');
        if (Exact(slash < 0 ? s : s[..slash]) is not { } address) return false;
        var bits = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        var prefix = bits;
        if (slash >= 0)
        {
            var p = s[(slash + 1)..];
            if (p.Length is < 1 or > 3 || !p.All(char.IsAsciiDigit)) return false;
            prefix = int.Parse(p, CultureInfo.InvariantCulture);
            if (prefix > bits) return false;
        }
        var bytes = address.GetAddressBytes();
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(0xFF << (8 - Math.Clamp(prefix - i * 8, 0, 8)));
        network = new IPNetwork(new IPAddress(bytes), prefix);
        return true;
    }

    /// <summary>Whether the address is in one of the networks; an entry that names no network holds no address.</summary>
    public static bool Contains(IEnumerable<string> networks, IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        foreach (var entry in networks)
            if (TryParse(entry, out var net) && net.Contains(address)) return true;
        return false;
    }

    /// <summary>The address of exactly this text (no white space, Latin digits), IPv4-mapped ones as IPv4.</summary>
    private static IPAddress? Exact(string s)
    {
        var bytes = s.Contains(':') ? V6(s) : V4(s);
        if (bytes is null) return null;
        var address = new IPAddress(bytes);
        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private static byte[]? V4(string s)
    {
        var parts = s.Split('.');
        if (parts.Length != 4) return null;
        var bytes = new byte[4];
        for (var i = 0; i < 4; i++)
        {
            var p = parts[i];
            if (p.Length is < 1 or > 3 || !p.All(char.IsAsciiDigit)) return null;
            var n = int.Parse(p, CultureInfo.InvariantCulture);
            if (n > 255) return null;
            bytes[i] = (byte)n;
        }
        return bytes;
    }

    private static byte[]? V6(string s)
    {
        var halves = s.Split("::");
        if (halves.Length > 2) return null;
        // the groups of one side of "::" (or of the whole address); an IPv4 address only as the address's last part
        static List<int>? Groups(string part, bool endsTheAddress)
        {
            var groups = new List<int>();
            if (part.Length == 0) return groups;
            var items = part.Split(':');
            for (var i = 0; i < items.Length; i++)
            {
                var g = items[i];
                if (endsTheAddress && i == items.Length - 1 && g.Contains('.'))
                {
                    if (V4(g) is not { } v4) return null;
                    groups.Add(v4[0] << 8 | v4[1]);
                    groups.Add(v4[2] << 8 | v4[3]);
                }
                else if (g.Length is >= 1 and <= 4 && g.All(char.IsAsciiHexDigit)) groups.Add(int.Parse(g, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
                else return null;
            }
            return groups;
        }
        var head = Groups(halves[0], halves.Length == 1);
        var tail = halves.Length == 2 ? Groups(halves[1], true) : [];
        if (head is null || tail is null) return null;
        var count = head.Count + tail.Count;
        // without "::" all eight groups; with it at least one zero group is left out
        if (halves.Length == 1 ? count != 8 : count > 7) return null;
        var all = new int[8];
        for (var i = 0; i < head.Count; i++) all[i] = head[i];
        for (var i = 0; i < tail.Count; i++) all[8 - tail.Count + i] = tail[i];
        var bytes = new byte[16];
        for (var i = 0; i < 8; i++)
        {
            bytes[2 * i] = (byte)(all[i] >> 8);
            bytes[2 * i + 1] = (byte)all[i];
        }
        return bytes;
    }
}
