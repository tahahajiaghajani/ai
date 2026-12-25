using System.DirectoryServices.Protocols;
using System.Net;
using Raval.Core.Access;
using Raval.Core.Settings;

namespace Raval.Modules.Identity.Directory;

/// <summary>Active Directory / LDAP connection and mapping (Settings → «سرویس دایرکتوری»).</summary>
[SettingsSection("directory", Perm.ManageSecurity)]
public sealed class DirectorySettings : IValidatedSettings
{
    /// <summary>
    /// A connection security written in no known way would be used as no encryption at all, a directory switched on
    /// without a server stays off without a word (<see cref="DirectoryService.Enabled"/>), a server that is no host name
    /// or address (with an optional port) cannot be reached, and a port, timeout or sync interval outside what the page
    /// offers (web/src/modules/admin/pages/Security.tsx) cannot be used: all are refused. So is a connection that is not
    /// protected — plain LDAP, which sends every person's password across the network as it is typed, or TLS without
    /// checking the server's certificate, which anyone in the path can answer — unless it is acknowledged as the opt-out
    /// of a test lab (<see cref="AllowInsecureConnection"/>). The mappings' targets are <see cref="DirectorySettingsGuard"/>'s
    /// to check.
    /// </summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        SettingsRules.OneOf(errors, "security", Security, "امنیت اتصال", "ldaps", "starttls", "none");
        SettingsRules.Range(errors, "port", Port, 1, 65535, "درگاه");
        SettingsRules.Range(errors, "timeoutSeconds", TimeoutSeconds, 3, 120, "مهلت پاسخ", "ثانیه");
        SettingsRules.Range(errors, "syncIntervalMinutes", SyncIntervalMinutes, 15, 10080, "فاصلهٔ همگام‌سازی", "دقیقه");
        if (Enabled && string.IsNullOrWhiteSpace(Host)) SettingsRules.Add(errors, "host", "برای روشن کردن اتصال، نشانی سرور دامنه را بنویسید.");
        else if (!string.IsNullOrWhiteSpace(Host) && !LdapServer.TryParse(Host, Port, out _))
            SettingsRules.Add(errors, "host", $"«{Host.Trim()}» نام یا نشانی یک سرور نیست (مثل dc1.bank.local)؛ سرورهای دیگر را در «سرورهای جایگزین» بنویسید.");
        if (FallbackHosts.Count > MaxFallbackHosts) SettingsRules.Add(errors, "fallbackHosts", $"سرورهای جایگزین نباید بیش از {Raval.Core.Persian.PersianText.ToPersianDigits(MaxFallbackHosts.ToString(System.Globalization.CultureInfo.InvariantCulture))} باشد.");
        foreach (var h in FallbackHosts.Where(h => !LdapServer.TryParse(h, Port, out _)))
            SettingsRules.Add(errors, "fallbackHosts", $"«{h?.Trim()}» نام یا نشانی سرور (با درگاه دلخواه، مثل dc2.bank.local:636) نیست.");
        if (!AllowInsecureConnection)
        {
            if (Security == "none")
                SettingsRules.Add(errors, "security", "بدون رمزنگاری، گذرواژهٔ هر کاربر همان‌طور که نوشته شده از شبکه می‌گذرد؛ LDAPS یا StartTLS را برگزینید، " +
                                                      "یا برای محیط آزمایشی ناامن بودن اتصال را صریحاً بپذیرید.");
            if (!ValidateCertificate)
                SettingsRules.Add(errors, "validateCertificate", "بدون بررسی گواهی، هر کسی در مسیر شبکه می‌تواند خود را سرور دامنه جا بزند و گذرواژه‌ها را بگیرد؛ " +
                                                                 "بررسی را روشن کنید یا برای محیط آزمایشی ناامن بودن اتصال را صریحاً بپذیرید.");
        }
        if (string.IsNullOrWhiteSpace(Attributes.Username)) SettingsRules.Add(errors, "attributes", "ویژگی نام کاربری (مثل sAMAccountName) خالی است.");
        if (string.IsNullOrWhiteSpace(UserFilter)) SettingsRules.Add(errors, "userFilter", "فیلتر کاربران خالی است.");
        if (string.IsNullOrWhiteSpace(GroupFilter)) SettingsRules.Add(errors, "groupFilter", "فیلتر گروه‌ها خالی است.");
        return errors;
    }

    private const int MaxFallbackHosts = 10;

    public bool Enabled { get; set; }
    /// <summary>The domain controller asked first (a host name or address; see <see cref="Servers"/>).</summary>
    public string? Host { get; set; }
    /// <summary>The port of <see cref="Host"/>, and of each fallback host written without one.</summary>
    public int Port { get; set; } = 636;
    /// <summary>
    /// ldaps (TLS from the first byte, port 636) | starttls (TLS negotiated on the plain port, 389) | none (plain LDAP:
    /// passwords cross the network readable — only with <see cref="AllowInsecureConnection"/>).
    /// </summary>
    public string Security { get; set; } = "ldaps";
    /// <summary>Check the server certificate against the machine's trusted roots (off only with
    /// <see cref="AllowInsecureConnection"/>, for a test lab).</summary>
    public bool ValidateCertificate { get; set; } = true;
    /// <summary>The acknowledged opt-out of a test lab: plain LDAP, or TLS without checking the server's certificate, is
    /// accepted when saved. Without it such a connection is refused (a section stored before the rule existed keeps
    /// working, and the directory page says it is not protected).</summary>
    public bool AllowInsecureConnection { get; set; }
    /// <summary>Further domain controllers ("dc2.bank.local", "dc3.bank.local:636"), asked in order when the ones before
    /// cannot be reached (<see cref="LdapConnector"/>).</summary>
    public List<string> FallbackHosts { get; set => field = value ?? []; } = [];
    /// <summary>Service account that reads the directory (DN, UPN or DOMAIN\user); empty = the signing-in person searches.</summary>
    public string? BindDn { get; set; }
    [Secret] public string? BindPassword { get; set; }
    public string? BaseDn { get; set; }
    public string? UserBaseDn { get; set; }
    public string? GroupBaseDn { get; set; }
    public string UserFilter { get; set; } = "(&(objectCategory=person)(objectClass=user))";
    public string GroupFilter { get; set; } = "(objectClass=group)";
    public DirectoryAttributeMap Attributes { get; set => field = value ?? new(); } = new();
    /// <summary>NetBIOS domain accepted in "DOMAIN\user" names (login and Windows single sign-on).</summary>
    public string? Domain { get; set; }
    /// <summary>UPN suffix ("bank.local") used to bind as the person when there is no service account.</summary>
    public string? UpnSuffix { get; set; }
    /// <summary>Directory groups matching the group filter become read-only groups in Raval.</summary>
    public bool ImportGroups { get; set; }
    /// <summary>Members of a directory group also become members of a Raval group.</summary>
    public List<DirectoryGroupMapping> GroupMappings { get; set => field = value ?? []; } = [];
    /// <summary>The department attribute picks the person's org unit (explicit mapping, else a unit with that name or code).</summary>
    public bool MapDepartments { get; set; } = true;
    public List<DirectoryUnitMapping> UnitMappings { get; set => field = value ?? []; } = [];
    /// <summary>Unit of people whose department maps to nothing.</summary>
    public Guid? DefaultUnitId { get; set; }
    /// <summary>A person found in the directory gets an account at the first sign-in.</summary>
    public bool CreateUsersOnLogin { get; set; } = true;
    public bool SyncEnabled { get; set; }
    public int SyncIntervalMinutes { get; set; } = 360;
    /// <summary>Accounts that disappear from the directory (or are disabled there) are disabled in Raval.</summary>
    public bool DisableMissingUsers { get; set; } = true;
    /// <summary>Windows single sign-on (Kerberos/NTLM) through /api/auth/sso.</summary>
    public bool SsoEnabled { get; set; }
    public int TimeoutSeconds { get; set; } = 15;

    public string UserBase => string.IsNullOrWhiteSpace(UserBaseDn) ? BaseDn ?? "" : UserBaseDn!;
    public string GroupBase => string.IsNullOrWhiteSpace(GroupBaseDn) ? BaseDn ?? "" : GroupBaseDn!;

    /// <summary>
    /// The domain controllers in the order they are asked: <see cref="Host"/>, then <see cref="FallbackHosts"/>, each once.
    /// A host stored before fallbacks existed may list several, separated by white space or commas (as the Windows LDAP
    /// client read it): they are asked in that order.
    /// </summary>
    public IReadOnlyList<LdapServer> Servers()
    {
        var list = new List<LdapServer>();
        var first = (Host ?? "").Split([' ', '\t', '\r', '\n', ',', '،', ';'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var entry in first.Concat(FallbackHosts))
            if (LdapServer.TryParse(entry, Port, out var server) && !list.Contains(server)) list.Add(server);
        return list;
    }

    /// <summary>Plain LDAP, or TLS without checking the server's certificate.</summary>
    public bool IsInsecure() => Security == "none" || !ValidateCertificate;
}

/// <summary>A domain controller: a host name or address, and the port to connect to.</summary>
public readonly record struct LdapServer(string Host, int Port)
{
    /// <summary>
    /// "dc1.bank.local", "dc1.bank.local:3269", "10.0.0.5", "[2001:db8::5]:636" or "2001:db8::5" (no port: an IPv6 address
    /// alone); an entry without a port gets <paramref name="defaultPort"/>. Persian digits are digits; a scheme
    /// ("ldaps://"), a path, white space or several hosts in one entry are not a server.
    /// </summary>
    public static bool TryParse(string? entry, int defaultPort, out LdapServer server)
    {
        server = default;
        var s = Core.Persian.PersianText.ToLatinDigits(entry ?? "").Trim();
        if (s.Length == 0) return false;
        string host;
        string? port = null;
        if (s.StartsWith('['))
        {
            var close = s.IndexOf(']');
            if (close < 0) return false;
            host = s[1..close];
            var rest = s[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':') return false;
                port = rest[1..];
            }
            if (!host.Contains(':') || Core.Security.Networks.Address(host) is null) return false;
        }
        else if (s.Count(c => c == ':') > 1)
        {
            host = s;
            if (Core.Security.Networks.Address(host) is null) return false;
        }
        else
        {
            var colon = s.IndexOf(':');
            host = colon < 0 ? s : s[..colon];
            if (colon >= 0) port = s[(colon + 1)..];
            if (!IsHostName(host)) return false;
        }
        var p = defaultPort;
        if (port is not null)
        {
            if (port.Length is < 1 or > 5 || !port.All(char.IsAsciiDigit)) return false;
            p = int.Parse(port, System.Globalization.CultureInfo.InvariantCulture);
        }
        if (p is < 1 or > 65535) return false;
        server = new LdapServer(host.ToLowerInvariant(), p);
        return true;
    }

    /// <summary>A DNS name (labels of letters, digits, '-' and '_', not starting or ending with '-') or an IPv4 address.</summary>
    private static bool IsHostName(string host)
    {
        if (host.Length is 0 or > 253) return false;
        if (host.All(c => char.IsAsciiDigit(c) || c == '.')) return Core.Security.Networks.Address(host) is not null;
        return host.Split('.').All(l => l.Length is >= 1 and <= 63 && l[0] != '-' && l[^1] != '-'
                                        && l.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'));
    }

    /// <summary>The host as the LDAP client takes it (an IPv6 address in brackets).</summary>
    public string Address => Host.Contains(':') ? $"[{Host}]" : Host;

    public override string ToString() => $"{Address}:{Port}";
}

public sealed class DirectoryAttributeMap
{
    public string Username { get; set; } = "sAMAccountName";
    public string DisplayName { get; set; } = "displayName";
    public string Email { get; set; } = "mail";
    public string Mobile { get; set; } = "mobile";
    public string Title { get; set; } = "title";
    public string Department { get; set; } = "department";
    public string Manager { get; set; } = "manager";
    public string EmployeeId { get; set; } = "employeeID";
    public string? NationalCode { get; set; }
    public string UniqueId { get; set; } = "objectGUID";
    public string MemberOf { get; set; } = "memberOf";
    public string GroupName { get; set; } = "cn";
    public string GroupMember { get; set; } = "member";
}

public sealed class DirectoryGroupMapping
{
    /// <summary>Distinguished name or common name of the directory group.</summary>
    public string DirectoryGroup { get; set; } = "";
    public Guid GroupId { get; set; }
}

public sealed class DirectoryUnitMapping
{
    public string Department { get; set; } = "";
    public Guid OrgUnitId { get; set; }
}

/// <summary>A directory entry with its attribute values as strings (objectGUID as a GUID string).</summary>
public sealed record LdapEntry(string Dn, IReadOnlyDictionary<string, string[]> Attributes)
{
    public string? First(string? name) =>
        name is not null && Attributes.TryGetValue(name, out var v) && v.Length > 0 && !string.IsNullOrWhiteSpace(v[0]) ? v[0].Trim() : null;

    public string[] All(string? name) => name is not null && Attributes.TryGetValue(name, out var v) ? v : [];
}

/// <summary>A bound LDAP connection.</summary>
public interface ILdapSession : IDisposable
{
    /// <summary>Subtree search, paged; ranged multi-value attributes (large groups' "member") are read completely.</summary>
    IEnumerable<LdapEntry> Search(string baseDn, string filter, IReadOnlyCollection<string> attributes, int sizeLimit = 0);
}

/// <summary>The LDAP layer (System.DirectoryServices.Protocols in production, a fake in tests). Callers go through
/// <see cref="LdapConnector"/>, which picks the domain controller.</summary>
public interface ILdapGateway
{
    /// <summary>Simple bind to <paramref name="server"/> with <paramref name="user"/> (DN, UPN or DOMAIN\user), over the
    /// settings' transport (LDAPS, StartTLS or plain). Throws <see cref="LdapBindException"/> for refused credentials,
    /// <see cref="LdapUnavailableException"/> when the server cannot be used.</summary>
    ILdapSession Bind(DirectorySettings settings, LdapServer server, string user, string password);
}

/// <summary>
/// The domain controllers of the directory settings, asked in order (<see cref="DirectorySettings.Servers"/>): one that
/// cannot be used (down, a timeout, a TLS handshake or certificate that fails) hands over to the next, and then rests for
/// <see cref="Rest"/> — asked only after the others — so sign-ins do not each wait out a dead controller's timeout. A
/// refused password is the directory's answer, never a reason to ask another controller: that would count one guess
/// twice against the account's lockout in the domain.
/// </summary>
public sealed class LdapConnector(ILdapGateway gateway, ILogger<LdapConnector> log)
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<LdapServer, (DateTime At, string Reason)> _failed = new();

    /// <summary>How long a controller that could not be used is asked after the others.</summary>
    public TimeSpan Rest { get; set; } = TimeSpan.FromMinutes(1);

    public ILdapSession Bind(DirectorySettings s, string user, string password) => Bind(s, user, password, out _);

    /// <summary>A session with the first controller that can be used; <paramref name="answered"/> is the one that did.</summary>
    public ILdapSession Bind(DirectorySettings s, string user, string password, out LdapServer answered)
    {
        var servers = s.Servers();
        if (servers.Count == 0) throw new LdapUnavailableException("نشانی سرور دامنه تنظیم نشده است.");
        // the order is decided once, before any bind: a controller that fails during this call is not asked twice in it
        var now = DateTime.UtcNow;
        var resting = servers.Where(x => _failed.TryGetValue(x, out var f) && now - f.At < Rest).ToHashSet();
        var failures = new List<string>();
        LdapUnavailableException? last = null;
        foreach (var server in servers.Where(x => !resting.Contains(x)).Concat(servers.Where(resting.Contains)).ToList())
        {
            try
            {
                var session = gateway.Bind(s, server, user, password);
                if (_failed.TryRemove(server, out _)) log.LogInformation("Domain controller {Server} answers again", server);
                answered = server;
                return session;
            }
            catch (LdapUnavailableException e)
            {
                last = e;
                failures.Add($"{server}: {e.Message}");
                _failed[server] = (DateTime.UtcNow, e.Message);
                log.LogWarning("Domain controller {Server} cannot be used: {Reason}", server, e.Message);
            }
        }
        throw servers.Count == 1 ? last! : new LdapUnavailableException("هیچ‌یک از سرورهای دامنه در دسترس نیست — " + string.Join("؛ ", failures), last);
    }

    /// <summary>The controllers of <paramref name="s"/> that could not be used within the rest period: when, and why.</summary>
    public IReadOnlyList<(LdapServer Server, DateTime At, string Reason)> Failing(DirectorySettings s)
    {
        var now = DateTime.UtcNow;
        var failing = new List<(LdapServer, DateTime, string)>();
        foreach (var x in s.Servers())
            if (_failed.TryGetValue(x, out var f) && now - f.At < Rest) failing.Add((x, f.At, f.Reason));
        return failing;
    }
}

public sealed class LdapBindException(string message, string reason = "invalid_credentials") : Exception(message)
{
    public string Reason { get; } = reason;
}

public sealed class LdapUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public static class LdapText
{
    /// <summary>RFC 4515 escaping of a value inside a search filter.</summary>
    public static string Escape(string value)
    {
        var sb = new System.Text.StringBuilder(value.Length + 8);
        foreach (var ch in value)
            sb.Append(ch switch
            {
                '\\' => @"\5c",
                '*' => @"\2a",
                '(' => @"\28",
                ')' => @"\29",
                '\0' => @"\00",
                _ => ch.ToString(),
            });
        return sb.ToString();
    }

    /// <summary>"CN=Loan Officers,OU=Groups,DC=bank,DC=local" → "Loan Officers".</summary>
    public static string? CommonName(string? dn)
    {
        if (string.IsNullOrEmpty(dn)) return null;
        var first = dn.Split(',')[0];
        var eq = first.IndexOf('=');
        return eq > 0 ? first[(eq + 1)..].Replace("\\", "").Trim() : dn;
    }
}

/// <summary>System.DirectoryServices.Protocols implementation (wldap32 on Windows, OpenLDAP's libldap elsewhere).</summary>
public sealed class LdapGateway(ILogger<LdapGateway> log, Raval.Core.Security.OutboundGuard guard) : ILdapGateway
{
    public ILdapSession Bind(DirectorySettings s, LdapServer server, string user, string password)
    {
        // an empty password is an "unauthenticated bind" that Active Directory accepts: never let it through
        if (string.IsNullOrEmpty(password) && !string.IsNullOrEmpty(user)) throw new LdapBindException("گذرواژه خالی است.");
        // the controller is never this server's loopback or a link-local address unless raval.json allows it (OutboundGuard);
        // the library resolves the name again, so every address it has must pass
        try { guard.Check(server.Address, server.Port, CancellationToken.None).GetAwaiter().GetResult(); }
        catch (Raval.Core.Security.OutboundRefusedException e) { throw new LdapUnavailableException(e.Message, e); }
        catch (System.Net.Sockets.SocketException e) { throw new LdapUnavailableException($"نشانی سرور دامنه «{server.Address}» پیدا نشد.", e); }
        LdapConnection? conn = null;
        try
        {
            // one server per connection: failover between the configured controllers is LdapConnector's
            var id = new LdapDirectoryIdentifier(server.Address, server.Port);
            conn = string.IsNullOrEmpty(user)
                ? new LdapConnection(id, null, AuthType.Anonymous)
                : new LdapConnection(id, new NetworkCredential(user, password), AuthType.Basic);
            conn.Timeout = TimeSpan.FromSeconds(Math.Clamp(s.TimeoutSeconds, 3, 120));
            conn.AutoBind = false;
            conn.SessionOptions.ProtocolVersion = 3;
            conn.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            if (!s.ValidateCertificate)
                try { conn.SessionOptions.VerifyServerCertificate = (_, _) => true; }
                catch (PlatformNotSupportedException) { log.LogWarning("certificate validation cannot be turned off on this platform"); }
            if (s.Security == "ldaps") conn.SessionOptions.SecureSocketLayer = true;
            else if (s.Security == "starttls") conn.SessionOptions.StartTransportLayerSecurity(null);
            conn.Bind();
            var session = new Session(conn);
            conn = null;
            return session;
        }
        catch (LdapException e) when (e.ErrorCode == 49)
        {
            var detail = e.ServerErrorMessage ?? "";
            if (detail.Contains("data 775")) throw new LdapBindException("حساب در دامنه قفل شده است.", "locked");
            if (detail.Contains("data 533")) throw new LdapBindException("حساب در دامنه غیرفعال است.", "disabled");
            if (detail.Contains("data 532") || detail.Contains("data 773")) throw new LdapBindException("گذرواژهٔ دامنه منقضی شده است؛ آن را در ویندوز تغییر دهید.", "password_expired");
            if (detail.Contains("data 701")) throw new LdapBindException("اعتبار حساب در دامنه تمام شده است.", "expired");
            throw new LdapBindException("نام کاربری یا گذرواژه در دامنه درست نیست.");
        }
        catch (LdapException e) { throw new LdapUnavailableException($"ارتباط با سرور دامنه برقرار نشد ({e.ErrorCode}: {e.Message}).", e); }
        catch (DirectoryOperationException e) { throw new LdapUnavailableException($"سرور دامنه درخواست را نپذیرفت: {e.Message}", e); }
        catch (Exception e) when (e is DllNotFoundException or PlatformNotSupportedException or TypeInitializationException)
        {
            throw new LdapUnavailableException("کتابخانهٔ LDAP روی این سرور در دسترس نیست.", e);
        }
        finally { conn?.Dispose(); }
    }

    private sealed class Session(LdapConnection conn) : ILdapSession
    {
        public IEnumerable<LdapEntry> Search(string baseDn, string filter, IReadOnlyCollection<string> attributes, int sizeLimit = 0)
        {
            var request = new SearchRequest(baseDn, filter, SearchScope.Subtree, [.. attributes]);
            var page = new PageResultRequestControl(sizeLimit is > 0 and < 500 ? sizeLimit : 500) { IsCritical = false };
            request.Controls.Add(page);
            var n = 0;
            while (true)
            {
                SearchResponse response;
                try { response = (SearchResponse)conn.SendRequest(request); }
                catch (DirectoryOperationException e) when (e.Response?.ResultCode == ResultCode.NoSuchObject)
                {
                    throw new LdapUnavailableException($"مسیر «{baseDn}» در دامنه پیدا نشد.", e);
                }
                catch (LdapException e) { throw new LdapUnavailableException($"جستجو در دامنه ناموفق بود: {e.Message}", e); }
                foreach (SearchResultEntry e in response.Entries)
                {
                    yield return Convert(e);
                    if (sizeLimit > 0 && ++n >= sizeLimit) yield break;
                }
                var cookie = response.Controls.OfType<PageResultResponseControl>().FirstOrDefault()?.Cookie;
                if (cookie is null || cookie.Length == 0) yield break;
                page.Cookie = cookie;
            }
        }

        private LdapEntry Convert(SearchResultEntry e)
        {
            var dict = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            foreach (DirectoryAttribute a in e.Attributes.Values)
            {
                var name = a.Name;
                if (name.Equals("objectGUID", StringComparison.OrdinalIgnoreCase))
                {
                    if (a.GetValues(typeof(byte[])) is { Length: > 0 } raw && raw[0] is byte[] { Length: 16 } bytes) dict[name] = [new Guid(bytes).ToString()];
                    continue;
                }
                if (name.Equals("objectSid", StringComparison.OrdinalIgnoreCase) || name.Equals("thumbnailPhoto", StringComparison.OrdinalIgnoreCase)) continue;
                var values = a.GetValues(typeof(string)).Cast<string>().ToList();
                var range = name.IndexOf(";range=", StringComparison.OrdinalIgnoreCase);
                if (range > 0)
                {
                    var baseName = name[..range];
                    var upper = name[(range + 7)..].Split('-').ElementAtOrDefault(1);
                    if (upper != "*" && int.TryParse(upper, out var last)) values.AddRange(ReadRange(e.DistinguishedName, baseName, last + 1));
                    name = baseName;
                }
                dict[name] = [.. values];
            }
            return new LdapEntry(e.DistinguishedName, dict);
        }

        /// <summary>Active Directory returns at most 1500 values per attribute; the rest is read in ranges.</summary>
        private IEnumerable<string> ReadRange(string dn, string attribute, int start)
        {
            for (var guard = 0; guard < 1000; guard++)
            {
                var req = new SearchRequest(dn, "(objectClass=*)", SearchScope.Base, $"{attribute};range={start}-*");
                var resp = (SearchResponse)conn.SendRequest(req);
                if (resp.Entries.Count == 0) yield break;
                var attr = resp.Entries[0].Attributes.Values.Cast<DirectoryAttribute>().FirstOrDefault(x => x.Name.StartsWith(attribute + ";range=", StringComparison.OrdinalIgnoreCase));
                if (attr is null) yield break;
                foreach (var v in attr.GetValues(typeof(string)).Cast<string>()) yield return v;
                var upper = attr.Name[(attr.Name.IndexOf(";range=", StringComparison.OrdinalIgnoreCase) + 7)..].Split('-').ElementAtOrDefault(1);
                if (upper == "*" || !int.TryParse(upper, out var last)) yield break;
                start = last + 1;
            }
        }

        public void Dispose() => conn.Dispose();
    }
}
