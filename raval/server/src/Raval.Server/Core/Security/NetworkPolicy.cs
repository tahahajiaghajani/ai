using System.Net;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Settings;

namespace Raval.Core.Security;

/// <summary>
/// Where a request comes from, as the network policy reads it: the client's address (a configured reverse proxy's
/// X-Forwarded-For already applied: server.trustedProxies), and whether it is the server's own console — the in-process
/// host (no address), or a loopback connection that no proxy forwarded — which the allow list and the network rules let in
/// so an administrator at the server cannot be shut out. A loopback request is a proxy's, checked at its loopback address,
/// when it carries forwarding headers (a proxy here that server.trustedProxies does not name, or one whose X-Forwarded-For
/// named this server) and, while server.trustedProxies names a proxy on this server, also without them: that proxy,
/// sending no client address, would otherwise let everyone in as the console. <see cref="ProxyWatch"/> says so in the log
/// and on the health page, as it does what cannot be told from the console.
/// </summary>
public readonly record struct ClientAddress(IPAddress? Address, bool Console)
{
    /// <inheritdoc cref="Of(HttpContext, ProxyWatch?)"/>
    public static ClientAddress Of(HttpContext http) => Of(http, http.RequestServices?.GetService<ProxyWatch>());

    /// <summary>The client of <paramref name="http"/>, as <paramref name="proxies"/> reads a loopback one (none: no proxy here
    /// is named, and nothing is said).</summary>
    public static ClientAddress Of(HttpContext http, ProxyWatch? proxies)
    {
        var ip = http.Connection.RemoteIpAddress;
        if (ip is null) return new(null, true);
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (!IPAddress.IsLoopback(ip)) return new(ip, false);
        var headers = http.Request.Headers;
        // X-Original-For: a named proxy's X-Forwarded-For was applied, and named this server (what is left, such as
        // X-Real-IP, is no sign of a proxy missing from the list); either way the request is not the console's
        if (headers.ContainsKey("X-Original-For")) return new(ip, false);
        if (headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("Forwarded") || headers.ContainsKey("X-Real-IP"))
        {
            proxies?.Unnamed(ip);
            return new(ip, false);
        }
        if (proxies is not { ProxyHere: true }) return new(ip, true);
        proxies.Silent(ip);
        return new(ip, false);
    }

    /// <summary>A connection made straight from <paramref name="ip"/> (no proxy): the console when it is a loopback address.</summary>
    public static ClientAddress Direct(IPAddress? ip)
    {
        if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
        return new(ip, ip is null || IPAddress.IsLoopback(ip));
    }

    public override string ToString() => Address?.ToString() ?? "";
}

/// <summary>
/// The security policy's networks, checked at sign-in (password and Windows) and on every request of a session or an API
/// token (<see cref="SessionAuthHandler"/>): the allow list (<see cref="SecuritySettings.IpAllowList"/>, empty: every
/// address) and every network rule that names the person (<see cref="SecuritySettings.NetworkRules"/>: a person, the
/// members of a group, the holders of a business role, the people of a unit and the units below it, or every
/// <see cref="Administrators">administrator</see>) — rules only narrow: someone two rules name works from where both
/// allow. The server's console (<see cref="ClientAddress.Console"/>) is let in. An API token's own networks come on top
/// (<see cref="TokenAllows"/>).
/// </summary>
public sealed class NetworkPolicy(SettingsService settings, AccessService access)
{
    /// <summary>The allow list's verdict (no person needed: sign-in asks it before looking anyone up).</summary>
    public static bool ListAllows(SecuritySettings s, ClientAddress client) =>
        client.Console || s.IpAllowList.Count == 0 || client.Address is { } ip && Networks.Contains(s.IpAllowList, ip);

    /// <summary>An API token's own networks: none listed allows every address; otherwise the address must be in one of
    /// them — the console is not let in and an unknown address is in none.</summary>
    public static bool TokenAllows(IReadOnlyCollection<string> networks, ClientAddress client) =>
        networks.Count == 0 || client.Address is { } ip && Networks.Contains(networks, ip);

    /// <inheritdoc cref="Refusal(SecuritySettings, Guid, ClientAddress, CancellationToken)"/>
    public async Task<NetworkRefusal?> Refusal(Guid userId, ClientAddress client, CancellationToken ct = default) =>
        await Refusal(await settings.Get<SecuritySettings>(ct), userId, client, ct);

    /// <summary>Null when the person may work from the client's address under <paramref name="s"/>; otherwise what refuses
    /// them: the allow list, or the first rule that names them without allowing the address.</summary>
    public async Task<NetworkRefusal?> Refusal(SecuritySettings s, Guid userId, ClientAddress client, CancellationToken ct = default)
    {
        if (client.Console) return null;
        if (!ListAllows(s, client)) return new NetworkRefusal(null);
        if (s.NetworkRules.Count == 0) return null;
        var p = await access.Principals(userId, ct);
        bool? admin = null;
        foreach (var rule in s.NetworkRules)
        {
            if (rule is null) continue;
            var names = rule.PrincipalType switch
            {
                "user" => rule.PrincipalId == userId,
                "group" => rule.PrincipalId is { } g && p.Groups.Contains(g),
                "role" => rule.PrincipalId is { } r && p.Roles.Any(h => h.RoleId == r),
                "org_unit" => rule.PrincipalId is { } u && p.OrgUnitPath.Contains(u),
                "admins" => admin ??= await Administrators.Is(access, p, ct),
                _ => false,
            };
            if (names && (client.Address is not { } ip || !Networks.Contains(rule.Networks, ip))) return new NetworkRefusal(rule);
        }
        return null;
    }
}

/// <summary>Why the network policy refuses someone: the allow list (no <see cref="Rule"/>), or a rule that names them.</summary>
public sealed record NetworkRefusal(NetworkRule? Rule)
{
    public override string ToString() => Rule is null ? "the allow list" : $"the network rule \"{Rule.Name}\"";
}
