using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Raval.App;

namespace Raval.Core.Security;

/// <summary>
/// Where the server's calls to the hosts a setting or a row of the database names never go — process connections and
/// connectors, webhooks, AI endpoints, the SMS gateway, SMTP and the directory alike: this machine (loopback, the
/// unspecified address), link-local addresses (the clouds' metadata service 169.254.169.254 among them), multicast and
/// broadcast, the metadata addresses of the clouds outside those ranges, and the database server's own port (raval.json
/// db.host and db.port) — unless raval.json's <see cref="OutboundOptions.AllowLocal"/> names the address (or the address and
/// port): a relay or a model server on this machine is the operator's to open, never a value of the database's, which a
/// restored file or an administrator in the browser writes. Checked on the address a connection is actually made to, so a
/// name that resolves to loopback, a DNS answer that changes between two looks and a redirect are refused alike:
/// <see cref="ConnectCallback"/> for HTTP (a proxy of the machine's own configuration is connected to as it is, and the
/// target checked by name), <see cref="Connect"/> for SMTP and <see cref="Check"/> before the directory's library resolves
/// a host itself. The bundled AI runtime, which the server starts on 127.0.0.1 itself, is called past it (AiHttp.Local).
/// </summary>
public sealed class OutboundGuard
{
    private readonly (IPAddress Address, int? Port)[] _allowed;
    private readonly string? _dbHost;
    private readonly int _dbPort;
    private readonly ConcurrentDictionary<string, (DateTime At, IPAddress[] Addresses)> _dbAddresses = new(StringComparer.OrdinalIgnoreCase);

    public OutboundGuard(RavalOptions options) : this(options.Outbound.AllowLocal, options.Db.Host, options.Db.Port) { }

    public OutboundGuard(IEnumerable<string?>? allowLocal, string? dbHost = null, int dbPort = 0)
    {
        _allowed = (allowLocal ?? []).Select(e => TryParseEntry(e, out var a, out var p) ? (a, p) : ((IPAddress, int?)?)null)
            .Where(e => e is not null).Select(e => e!.Value).ToArray();
        _dbHost = string.IsNullOrWhiteSpace(dbHost) ? null : dbHost.Trim();
        _dbPort = dbPort;
    }

    /// <summary>An entry of outbound.allowLocal: an address, or an address and port ("127.0.0.1", "127.0.0.1:25", "::1",
    /// "[::1]:11434").</summary>
    public static bool TryParseEntry(string? entry, out IPAddress address, out int? port)
    {
        address = IPAddress.None;
        port = null;
        var text = (entry ?? "").Trim();
        if (text.Length == 0) return false;
        if (IPAddress.TryParse(text, out var plain) && !text.StartsWith('['))
        {
            address = Plain(plain);
            return true;
        }
        if (!IPEndPoint.TryParse(text, out var ep) || ep.Port == 0) return false;
        address = Plain(ep.Address);
        port = ep.Port;
        return true;
    }

    /// <summary>An IPv4 address carried in an IPv6 one (mapped ::ffff:a.b.c.d, compatible ::a.b.c.d, NAT64 64:ff9b::a.b.c.d)
    /// as the IPv4 address it reaches; any other address as it is.</summary>
    public static IPAddress Plain(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) return ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return ip;
        var b = ip.GetAddressBytes();
        var nat64 = b[0] == 0x00 && b[1] == 0x64 && b[2] == 0xff && b[3] == 0x9b && b[4..12].All(x => x == 0);
        var compatible = b[..12].All(x => x == 0) && !(b[12] == 0 && b[13] == 0 && b[14] == 0 && b[15] <= 1);
        return nat64 || compatible ? new IPAddress(b[12..]) : ip;
    }

    /// <summary>This machine, link-local, multicast, broadcast or a cloud's metadata address (Alibaba's 100.100.100.200,
    /// Oracle's 192.0.0.192, Azure's platform address 168.63.129.16, AWS's fd00:ec2::254; the others' are link-local).</summary>
    public static bool IsLocal(IPAddress ip)
    {
        ip = Plain(ip);
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            return b[0] is 0 or 127 || b[0] == 169 && b[1] == 254 || b[0] >= 224
                   || b is [100, 100, 100, 200] || b is [192, 0, 0, 192] || b is [168, 63, 129, 16];
        }
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return true;
        return IPAddress.IPv6Loopback.Equals(ip) || IPAddress.IPv6None.Equals(ip) || ip.IsIPv6LinkLocal || ip.IsIPv6Multicast || ip.IsIPv6SiteLocal
               || ip.Equals(IPAddress.Parse("fd00:ec2::254"));
    }

    /// <summary>Why the server may not connect to <paramref name="ip"/> on <paramref name="port"/> (Persian), or null.</summary>
    public string? Refusal(IPAddress ip, int port)
    {
        ip = Plain(ip);
        if (_allowed.Any(a => a.Address.Equals(ip) && (a.Port is null || a.Port == port))) return null;
        if (IsLocal(ip))
            return $"نشانی {ip} از آنِ همین سرور یا شبکهٔ محلی پیوند (loopback، link-local یا سرویس متادیتا) است؛ روال به آن وصل نمی‌شود مگر raval.json آن را در outbound.allowLocal نام ببرد.";
        if (_dbHost is not null && port == _dbPort && DatabaseAddresses().Any(a => a.Equals(ip)))
            return $"نشانی {ip}:{port} درگاه سرور پایگاه دادهٔ روال است و فراخوانی بیرونی به آن نمی‌رسد.";
        return null;
    }

    private IPAddress[] DatabaseAddresses()
    {
        var now = DateTime.UtcNow;
        if (_dbAddresses.TryGetValue(_dbHost!, out var known) && now - known.At < TimeSpan.FromMinutes(5)) return known.Addresses;
        IPAddress[] addresses;
        try { addresses = IPAddress.TryParse(_dbHost, out var literal) ? [literal] : Dns.GetHostAddresses(_dbHost!); }
        catch (SocketException) { addresses = []; }
        addresses = addresses.Select(Plain).ToArray();
        _dbAddresses[_dbHost!] = (now, addresses);
        return addresses;
    }

    /// <summary>The addresses of <paramref name="host"/> the server may connect to on <paramref name="port"/>; refused
    /// (<see cref="OutboundRefusedException"/>) when none is. <paramref name="every"/>: refused when any is not (a host
    /// another program resolves again — a proxy, the directory's library — could be given the refused one).</summary>
    public async Task<IPAddress[]> Resolve(string host, int port, CancellationToken ct, bool every = false)
    {
        var name = host.Trim().TrimStart('[').TrimEnd(']');
        var addresses = IPAddress.TryParse(name, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(name, ct).ConfigureAwait(false);
        var refusals = addresses.Select(a => (Address: a, Why: Refusal(a, port))).ToList();
        var usable = refusals.Where(r => r.Why is null).Select(r => r.Address).ToArray();
        if (usable.Length == 0 || every && usable.Length < refusals.Count)
            throw new OutboundRefusedException(refusals.FirstOrDefault(r => r.Why is not null).Why ?? $"نشانی «{host}» پیدا نشد.");
        return usable;
    }

    /// <summary>The same check, for a host a library connects to by itself (the directory): refused when any of its
    /// addresses is refused.</summary>
    public Task Check(string host, int port, CancellationToken ct) => Resolve(host, port, ct, every: true);

    /// <summary>A socket connected to <paramref name="host"/> on <paramref name="port"/> at an address it may reach (for
    /// SMTP: MailKit is handed the connected socket and the name, for its certificate check).</summary>
    public async Task<Socket> Connect(string host, int port, CancellationToken ct)
    {
        var addresses = await Resolve(host, port, ct).ConfigureAwait(false);
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(addresses, port, ct).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <see cref="SocketsHttpHandler.ConnectCallback"/>: a connection to the request's host goes only to an address it may
    /// reach (every request a handler sends, redirects included, passes here). A connection to a proxy (another host than
    /// the request's: the machine's own proxy configuration) is made as it is, the request's host checked by name first.
    /// </summary>
    public async ValueTask<Stream> ConnectCallback(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var uri = context.InitialRequestMessage.RequestUri;
        Socket socket;
        if (uri is not null && !SameHost(uri.IdnHost, endpoint.Host))
        {
            // as this server's resolver reads the name: one only the proxy resolves is not this server's
            try { await Resolve(uri.IdnHost, uri.Port, ct, every: true).ConfigureAwait(false); }
            catch (SocketException) { }
            socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try { await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false); }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        else socket = await Connect(endpoint.Host, endpoint.Port, ct).ConfigureAwait(false);
        return new NetworkStream(socket, ownsSocket: true);
    }

    private static bool SameHost(string a, string b) =>
        string.Equals(a.Trim('[', ']'), b.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);

    /// <summary>A handler for calls to hosts a setting or a row names: guarded, no credentials of the service's account, the
    /// machine's proxy when <paramref name="useProxy"/>.</summary>
    public SocketsHttpHandler Handler(bool allowRedirects = false, bool useProxy = true) => new()
    {
        AllowAutoRedirect = allowRedirects,
        UseProxy = useProxy,
        UseCookies = false,
        Credentials = null,
        ConnectCallback = ConnectCallback,
    };

    /// <summary>The Persian reason a call failed because of this guard, found in <paramref name="e"/> or what it wraps.</summary>
    public static string? RefusalIn(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is OutboundRefusedException r) return r.Message;
        return null;
    }
}

/// <summary>A connection <see cref="OutboundGuard"/> refused; its message is Persian, for the people who set the host.</summary>
public sealed class OutboundRefusedException(string message) : IOException(message);
