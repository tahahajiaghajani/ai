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
    /// without a server stays off without a word (<see cref="DirectoryService.Enabled"/>), and a port, timeout or sync
    /// interval outside what the page offers (web/src/modules/admin/pages/Security.tsx) cannot be used: all are refused.
    /// The mappings' targets are <see cref="DirectorySettingsGuard"/>'s to check.
    /// </summary>
    public Dictionary<string, string[]> Validate()
    {
        var errors = new Dictionary<string, string[]>();
        SettingsRules.OneOf(errors, "security", Security, "امنیت اتصال", "ldaps", "starttls", "none");
        SettingsRules.Range(errors, "port", Port, 1, 65535, "درگاه");
        SettingsRules.Range(errors, "timeoutSeconds", TimeoutSeconds, 3, 120, "مهلت پاسخ", "ثانیه");
        SettingsRules.Range(errors, "syncIntervalMinutes", SyncIntervalMinutes, 15, 10080, "فاصلهٔ همگام‌سازی", "دقیقه");
        if (Enabled && string.IsNullOrWhiteSpace(Host)) SettingsRules.Add(errors, "host", "برای روشن کردن اتصال، نشانی سرور دامنه را بنویسید.");
        if (string.IsNullOrWhiteSpace(Attributes.Username)) SettingsRules.Add(errors, "attributes", "ویژگی نام کاربری (مثل sAMAccountName) خالی است.");
        if (string.IsNullOrWhiteSpace(UserFilter)) SettingsRules.Add(errors, "userFilter", "فیلتر کاربران خالی است.");
        if (string.IsNullOrWhiteSpace(GroupFilter)) SettingsRules.Add(errors, "groupFilter", "فیلتر گروه‌ها خالی است.");
        return errors;
    }

    public bool Enabled { get; set; }
    public string? Host { get; set; }
    public int Port { get; set; } = 389;
    /// <summary>none | ldaps | starttls</summary>
    public string Security { get; set; } = "none";
    /// <summary>Check the server certificate against the machine's trusted roots (turn off only for a test lab).</summary>
    public bool ValidateCertificate { get; set; } = true;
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

/// <summary>The LDAP layer (System.DirectoryServices.Protocols in production, a fake in tests).</summary>
public interface ILdapGateway
{
    /// <summary>Simple bind with <paramref name="user"/> (DN, UPN or DOMAIN\user).
    /// Throws <see cref="LdapBindException"/> for refused credentials, <see cref="LdapUnavailableException"/> when the server cannot be used.</summary>
    ILdapSession Bind(DirectorySettings settings, string user, string password);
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
public sealed class LdapGateway(ILogger<LdapGateway> log) : ILdapGateway
{
    public ILdapSession Bind(DirectorySettings s, string user, string password)
    {
        if (string.IsNullOrWhiteSpace(s.Host)) throw new LdapUnavailableException("نشانی سرور دامنه تنظیم نشده است.");
        // an empty password is an "unauthenticated bind" that Active Directory accepts: never let it through
        if (string.IsNullOrEmpty(password) && !string.IsNullOrEmpty(user)) throw new LdapBindException("گذرواژه خالی است.");
        LdapConnection? conn = null;
        try
        {
            var id = new LdapDirectoryIdentifier(s.Host.Trim(), s.Port <= 0 ? (s.Security == "ldaps" ? 636 : 389) : s.Port);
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
