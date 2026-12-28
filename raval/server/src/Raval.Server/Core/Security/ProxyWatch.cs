using System.Net;
using Raval.App;
using Raval.Core.Auth;
using Raval.Core.Persian;

namespace Raval.Core.Security;

/// <summary>
/// A reverse proxy on this server, and the console that the network policy lets in (<see cref="ClientAddress.Console"/>).
/// A request over loopback without forwarding headers is the console's — unless server.trustedProxies names a proxy on
/// this server (<see cref="ProxyHere"/>: a loopback address, or a range holding one): then every loopback request is the
/// proxy's, one without X-Forwarded-For included, and the policy checks the loopback address, so a proxy that leaves the
/// header out shuts people out instead of letting everyone in. What cannot be told apart is said in the log (each at most
/// once an hour) and on the health page (<see cref="Problems"/>): a server that listens on loopback only and names no
/// proxy here (at start), a proxy here that is not named, the named one sending no X-Forwarded-For, and more people working
/// from the console in a day than sit at a server (<see cref="ConsolePeople"/>) — what a proxy here, unnamed and sending
/// no client address, looks like: its requests all count as the console's.
/// </summary>
public sealed class ProxyWatch(RavalOptions options, ILogger<ProxyWatch> log) : IHostedService
{
    /// <summary>People working from the console within a day from which it is more likely a proxy than people at the server.</summary>
    public const int ConsolePeople = 5;

    private static readonly TimeSpan Remembered = TimeSpan.FromDays(1);

    /// <summary>server.trustedProxies names a proxy on this server: loopback requests are the proxy's, never the console's.</summary>
    public bool ProxyHere { get; } = NamesThisServer(options.Server.TrustedProxies);

    private readonly Seen _unnamed = new(), _silent = new(), _crowded = new();
    private readonly object _gate = new();
    private readonly HashSet<Guid> _people = [];
    private DateTime _peopleSince = DateTime.MinValue;

    /// <summary>Whether <paramref name="proxies"/> (server.trustedProxies) holds a loopback address.</summary>
    public static bool NamesThisServer(IEnumerable<string> proxies) => proxies.Select(p => p.Trim()).Any(p =>
        p.Contains('/')
            ? IPNetwork.TryParse(p, out var n) && (n.Contains(IPAddress.Loopback) || n.Contains(IPAddress.IPv6Loopback) || n.Contains(IPAddress.Loopback.MapToIPv6()))
            : IPAddress.TryParse(p, out var a) && IPAddress.IsLoopback(a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a));

    public Task StartAsync(CancellationToken ct)
    {
        if (ProxyHere)
            log.LogInformation("server.trustedProxies names a reverse proxy on this server: requests over loopback are the proxy's, and the network allow list and rules check them (the server's console is not exempt)");
        else if (!options.Server.ListenAnyIp)
            log.LogWarning("Raval listens on this server's loopback only (server.listenAnyIp is false) and server.trustedProxies names no proxy on it: " +
                           "every request is the server's console to the network policy, which lets it in — through a reverse proxy here, everyone's. " +
                           "Add the proxy's address (127.0.0.1, ::1) to server.trustedProxies in raval.json and have it send X-Forwarded-For.");
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>A loopback request carrying forwarding headers that no named proxy applied: a proxy here, not named.</summary>
    internal void Unnamed(IPAddress ip)
    {
        if (_unnamed.Now())
            log.LogWarning("Requests arrive from {Address} through a reverse proxy on this server that server.trustedProxies does not name: " +
                           "the network allow list and rules see the proxy's address, not the client's. Add the proxy's address to server.trustedProxies " +
                           "in raval.json and have it send X-Forwarded-For.", ip);
    }

    /// <summary>A loopback request without forwarding headers while a proxy here is named: the proxy's, without the header.</summary>
    internal void Silent(IPAddress ip)
    {
        if (_silent.Now())
            log.LogWarning("A request reached Raval from {Address} without X-Forwarded-For while server.trustedProxies names a reverse proxy on this server: " +
                           "it is taken as the proxy's, and the network allow list and rules check {Address} (the console is not exempt while a proxy here is named). " +
                           "Have the proxy send X-Forwarded-For with the client's address.", ip, ip);
    }

    /// <summary>A session's request let in: counts the people working from the console (not the in-process host, nor a token).</summary>
    public void Worked(ClientAddress client, SessionUser user)
    {
        if (!client.Console || client.Address is null || user.IsApiToken) return;
        int people;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            if (now - _peopleSince > Remembered)
            {
                _people.Clear();
                _peopleSince = now;
            }
            if (_people.Count < ConsolePeople) _people.Add(user.Id);
            people = _people.Count;
        }
        if (people >= ConsolePeople && _crowded.Now())
            log.LogWarning("{People} people have worked from this server's console (loopback without forwarding headers) within a day: more likely a reverse " +
                           "proxy on this server that sends no client address. Its requests all count as the console, which the network allow list and rules let in. " +
                           "Add the proxy's address (127.0.0.1, ::1) to server.trustedProxies in raval.json and have it send X-Forwarded-For.", people);
    }

    /// <summary>What the health page says (Persian), the last day's and the configuration's.</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (!ProxyHere && !options.Server.ListenAnyIp)
            problems.Add("روال فقط روی نشانی loopback همین سرور گوش می‌دهد و server.trustedProxies پراکسی‌ای روی آن نام نمی‌برد: هر درخواستی کنسول سرور به شمار می‌آید و نشانی‌های مجاز و قاعده‌های شبکه راهش می‌دهند.");
        if (_unnamed.Recently)
            problems.Add("پراکسی‌ای روی همین سرور درخواست‌ها را می‌رساند که در server.trustedProxies نیامده: نشانی‌های مجاز و قاعده‌های شبکه نشانی پراکسی را می‌بینند، نه کاربر را.");
        if (_silent.Recently)
            problems.Add("درخواست‌هایی از خود سرور بی سرآیند X-Forwarded-For رسیده‌اند، با آن‌که server.trustedProxies پراکسی‌ای روی همین سرور نام می‌برد: از آنِ پراکسی به شمار می‌آیند و نشانی‌های مجاز و قاعده‌های شبکه نشانی loopback را می‌سنجند، نه نشانی کاربر را. پراکسی باید نشانی کاربر را در X-Forwarded-For بفرستد.");
        if (_crowded.Recently)
            problems.Add($"دست‌کم {PersianText.ToPersianDigits(ConsolePeople.ToString())} نفر در یک روز از کنسول همین سرور کار کرده‌اند: به احتمال زیاد پراکسی‌ای روی سرور که در server.trustedProxies نیامده و نشانی کاربر را نمی‌فرستد همه را کنسول نشان می‌دهد، و نشانی‌های مجاز و قاعده‌های شبکه کنسول را راه می‌دهند.");
        if (problems.Count > 0)
            problems.Add("نشانی پراکسی روی سرور (127.0.0.1 و ::1) را در server.trustedProxies فایل raval.json بیاورید و پراکسی را چنان تنظیم کنید که X-Forwarded-For بفرستد.");
        return problems;
    }

    /// <summary>When something was last seen and last logged.</summary>
    private sealed class Seen
    {
        private long _at = long.MinValue / 2, _logged = long.MinValue / 2;

        /// <summary>Seen now; true when it is due in the log (not logged within the hour).</summary>
        public bool Now()
        {
            var now = DateTime.UtcNow.Ticks;
            Volatile.Write(ref _at, now);
            var logged = Volatile.Read(ref _logged);
            return now - logged >= TimeSpan.TicksPerHour && Interlocked.CompareExchange(ref _logged, now, logged) == logged;
        }

        public bool Recently => DateTime.UtcNow.Ticks - Volatile.Read(ref _at) < Remembered.Ticks;
    }
}
