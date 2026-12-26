using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Dapper;
using Npgsql;
using Raval.Core.Http;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Identity.Directory;
using Raval.Modules.Notifications;

namespace Raval.Modules.Admin;

/// <summary>
/// The hosts the settings and rows of the database name for the server to call — the SMTP server (email on), the SMS
/// gateway (SMS on), the domain controllers (directory on) and the AI servers (enabled OpenAI-compatible providers) —
/// as <see cref="OutboundGuard"/> finds them: those it refuses as an address of this server or a link-local one, with the
/// outbound.allowLocal entries of raval.json that would let the server reach them. <c>raval setup</c> warns of them (an
/// upgrade from a version before the guard: a relay or a model server on this machine stops being reached), and the
/// notifications' health check and alert name the entry the failing channel's host needs (<see cref="DeliveryHealth"/>).
/// </summary>
public static class OutboundHosts
{
    /// <summary>A host a setting or a row names: what it is for (English, for the setup's log), its host and port;
    /// <paramref name="Every"/>: refused when any of its addresses is (the directory's library resolves the name itself).</summary>
    public sealed record Saved(string What, string Host, int Port, bool Every = false)
    {
        /// <summary>The host and port as written ("smtp.bank.local:25", "[::1]:11434").</summary>
        public string Address => Host.Contains(':') && !Host.StartsWith('[') ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    }

    /// <summary>A saved host the guard refuses: why (the guard's Persian reason), and the outbound.allowLocal entries that
    /// would let the server reach it (none for the database server's port).</summary>
    public sealed record Refused(Saved Host, string Reason, IReadOnlyList<string> Entries);

    /// <summary>The SMTP server (email on) and the SMS gateway (SMS on) of the notification settings.</summary>
    public static IEnumerable<Saved> OfNotifications(NotificationSettings ns) => new[] { Smtp(ns), SmsGateway(ns) }.OfType<Saved>();

    /// <summary>The SMTP server, when email is on.</summary>
    public static Saved? Smtp(NotificationSettings ns) =>
        ns.EmailEnabled && !string.IsNullOrWhiteSpace(ns.SmtpHost) ? new("email (SMTP)", ns.SmtpHost.Trim(), ns.SmtpPort) : null;

    /// <summary>The SMS gateway's host and port, read from its address template, when SMS is on (null too when the template
    /// is not an http(s) address).</summary>
    public static Saved? SmsGateway(NotificationSettings ns)
    {
        if (!ns.SmsEnabled || string.IsNullOrWhiteSpace(ns.SmsUrlTemplate)) return null;
        var url = HttpSmsSender.Fill(ns.SmsUrlTemplate.Trim(), "09120000000", "test", "key", Uri.EscapeDataString);
        return Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? new("SMS gateway", u.IdnHost, u.Port) : null;
    }

    /// <summary>Every host the settings and rows of the database name, as they are now.</summary>
    public static async Task<List<Saved>> Read(NpgsqlConnection c, CancellationToken ct)
    {
        async Task<T?> Section<T>(string key) where T : class =>
            await c.ExecuteScalarAsync<string?>(new CommandDefinition("select value::text from core.settings where key = @key", new { key }, cancellationToken: ct)) is { } json
                ? JsonSerializer.Deserialize<T>(json, Json.Options) : null;
        var list = new List<Saved>();
        if (await Section<NotificationSettings>("notifications") is { } ns) list.AddRange(OfNotifications(ns));
        if (await Section<DirectorySettings>("directory") is { Enabled: true } dir)
            list.AddRange(dir.Servers().Select(s => new Saved("directory (LDAP)", s.Host, s.Port, Every: true)));
        var providers = await c.QueryAsync<(string Name, string? Url)>(new CommandDefinition(
            "select name, base_url from ai.providers where kind = 'openai' and enabled order by priority, name", cancellationToken: ct));
        foreach (var (name, url) in providers)
            if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
                list.Add(new($"AI server \"{name}\"", u.IdnHost, u.Port));
        return list;
    }

    /// <summary>The hosts the guard refuses (a name that does not resolve is left to the call, which says so itself).</summary>
    public static async Task<List<Refused>> Check(OutboundGuard guard, IEnumerable<Saved> hosts, CancellationToken ct)
    {
        var refused = new List<Refused>();
        foreach (var h in hosts)
        {
            var name = h.Host.Trim().TrimStart('[').TrimEnd(']');
            IPAddress[] addresses;
            try { addresses = IPAddress.TryParse(name, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(name, ct); }
            catch (Exception e) when (e is SocketException or ArgumentException) { continue; }
            var no = addresses.Where(a => guard.Refusal(a, h.Port) is not null).ToList();
            if (no.Count == 0 || !h.Every && no.Count < addresses.Length) continue;
            refused.Add(new(h, guard.Refusal(no[0], h.Port)!, [.. no.Select(a => guard.EntryFor(a, h.Port)).OfType<string>().Distinct()]));
        }
        return refused;
    }
}
