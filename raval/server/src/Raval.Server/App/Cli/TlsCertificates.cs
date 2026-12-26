using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Raval.Core.Persian;

namespace Raval.App.Install;

/// <summary>What a certificate is good for, as `raval setup` and `raval status` need it.</summary>
internal sealed record CertInfo(
    string Subject,
    string Issuer,
    DateTime NotBeforeUtc,
    DateTime NotAfterUtc,
    string Thumbprint,
    bool HasPrivateKey,
    bool ServerAuth,
    bool SelfSigned,
    bool Ours,
    IReadOnlyList<string> DnsNames,
    IReadOnlyList<string> IpAddresses);

/// <summary>
/// HTTPS certificates: the bank's PFX when given, else a self-signed certificate made here for the host name and the
/// machine's names and addresses (RSA 3072, SHA-256, serverAuth, 5 years). The PFX is written to
/// &lt;data&gt;\tls\raval.pfx with a random password stored (protected) in raval.json server.certificatePassword.
/// </summary>
internal static class TlsCertificates
{
    public const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string AnyUsageOid = "2.5.29.37.0";
    /// <summary>The organisation of the certificates made here; marks them as ours (replaced when the host name changes).</summary>
    public const string OurOrganization = "Raval self-signed";

    public static X509Certificate2 CreateSelfSigned(string hostName, IEnumerable<string> dnsNames, IEnumerable<IPAddress> addresses, DateTimeOffset now, int years = 5)
    {
        using var rsa = RSA.Create(3072);
        var dn = new X500DistinguishedNameBuilder();
        dn.AddOrganizationName(OurOrganization);
        dn.AddCommonName(hostName);
        var req = new CertificateRequest(dn.Build(), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        var seenDns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenIp = new HashSet<string>();
        foreach (var name in new[] { hostName }.Concat(dnsNames))
        {
            if (IPAddress.TryParse(name, out var asIp)) { if (seenIp.Add(asIp.ToString())) san.AddIpAddress(asIp); continue; }
            var n = name.Trim().TrimEnd('.').ToLowerInvariant();
            if (IsDnsName(n) && seenDns.Add(n)) san.AddDnsName(n);
        }
        foreach (var ip in addresses)
            if (seenIp.Add(ip.ToString())) san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ServerAuthOid)], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        return req.CreateSelfSigned(now.AddDays(-1), now.AddYears(years));
    }

    public static bool IsDnsName(string name) =>
        name.Length is > 0 and <= 253 && name.Split('.').All(label =>
            label.Length is > 0 and <= 63 && label[0] != '-' && label[^1] != '-' &&
            label.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '-' || (ch == '*' && label.Length == 1)));

    /// <summary>The names and addresses this machine answers to: the host name, the computer name, its DNS name,
    /// localhost, the loopback addresses and the IPv4 addresses of the network interfaces that are up.</summary>
    public static (List<string> DnsNames, List<IPAddress> Addresses) LocalNames(string hostName)
    {
        var dns = new List<string> { hostName, Environment.MachineName, "localhost" };
        try { dns.Add(Dns.GetHostEntry(string.Empty).HostName); } catch { /* no resolver: the names above */ }
        try
        {
            var domain = IPGlobalProperties.GetIPGlobalProperties().DomainName;
            if (!string.IsNullOrWhiteSpace(domain)) dns.Add($"{Environment.MachineName}.{domain}");
        }
        catch { /* not joined to a domain */ }
        var ips = new List<IPAddress> { IPAddress.Loopback, IPAddress.IPv6Loopback };
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                    if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address)) ips.Add(a.Address);
            }
        }
        catch { /* interfaces cannot be listed here */ }
        return (dns, ips);
    }

    public static CertInfo Describe(X509Certificate2 c)
    {
        var dns = new List<string>();
        var ips = new List<string>();
        var serverAuth = true;
        foreach (var ext in c.Extensions)
        {
            if (ext.Oid?.Value == "2.5.29.17")
            {
                var san = new X509SubjectAlternativeNameExtension(ext.RawData, ext.Critical);
                dns.AddRange(san.EnumerateDnsNames());
                ips.AddRange(san.EnumerateIPAddresses().Select(a => a.ToString()));
            }
            else if (ext.Oid?.Value == "2.5.29.37")
            {
                var eku = new X509EnhancedKeyUsageExtension(ext, ext.Critical);
                serverAuth = eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value is ServerAuthOid or AnyUsageOid);
            }
        }
        var selfSigned = c.SubjectName.RawData.AsSpan().SequenceEqual(c.IssuerName.RawData);
        var ours = selfSigned && c.Subject.Contains("O=" + OurOrganization, StringComparison.Ordinal);
        return new CertInfo(c.Subject, c.Issuer, c.NotBefore.ToUniversalTime(), c.NotAfter.ToUniversalTime(), c.Thumbprint, c.HasPrivateKey,
            serverAuth, selfSigned, ours, dns, ips);
    }

    /// <summary>Does the certificate name this host (SAN DNS names with one-label wildcards, SAN addresses; CN when there is no SAN)?</summary>
    public static bool Covers(CertInfo info, string host)
    {
        var h = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (IPAddress.TryParse(h, out var ip)) return info.IpAddresses.Contains(ip.ToString());
        if (info.DnsNames.Count == 0 && info.IpAddresses.Count == 0)
        {
            var cn = info.Subject.Split(',').Select(p => p.Trim()).FirstOrDefault(p => p.StartsWith("CN=", StringComparison.OrdinalIgnoreCase));
            return cn is not null && Matches(cn[3..].Trim().ToLowerInvariant(), h);
        }
        return info.DnsNames.Any(n => Matches(n.ToLowerInvariant(), h));
    }

    private static bool Matches(string pattern, string host)
    {
        if (pattern == host) return true;
        if (!pattern.StartsWith("*.", StringComparison.Ordinal)) return false;
        var dot = host.IndexOf('.');
        return dot > 0 && host[(dot + 1)..] == pattern[2..];
    }

    /// <summary>The day of an instant (a certificate's validity) as setup's messages show it: Tehran's day in Gregorian
    /// (2026-12-04), whatever the culture and the zone of the machine (<see cref="TehranClock.Format"/>).</summary>
    public static string Day(DateTime instant) => TehranClock.Format(instant, "yyyy-MM-dd");

    /// <summary>Reasons the certificate cannot (or soon will not) serve this host; empty when it is fine.</summary>
    public static List<string> Problems(CertInfo info, string host, DateTime nowUtc, int warnDays = 30)
    {
        var p = new List<string>();
        if (!info.HasPrivateKey) p.Add("it has no private key");
        if (info.NotAfterUtc <= nowUtc) p.Add($"it expired on {Day(info.NotAfterUtc)}");
        else if (info.NotAfterUtc <= nowUtc.AddDays(warnDays)) p.Add($"it expires on {Day(info.NotAfterUtc)} ({(int)(info.NotAfterUtc - nowUtc).TotalDays} days)");
        if (info.NotBeforeUtc > nowUtc.AddMinutes(5)) p.Add($"it is not valid before {Day(info.NotBeforeUtc)}");
        if (!info.ServerAuth) p.Add("it is not issued for server authentication (TLS Web Server Authentication)");
        if (!Covers(info, host)) p.Add($"it does not name {host} (names: {string.Join(", ", info.DnsNames.Concat(info.IpAddresses).DefaultIfEmpty(info.Subject))})");
        return p;
    }

    /// <summary>Loads a PFX for validation: without persisting its key where possible, else the way the server loads it
    /// (MachineKeySet: keys bound to a legacy CryptoAPI provider cannot be imported as ephemeral keys).</summary>
    public static X509Certificate2 LoadForCheck(string path, string? password)
    {
        var first = OperatingSystem.IsMacOS() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet;
        try { return X509CertificateLoader.LoadPkcs12FromFile(path, password, first); }
        catch (CryptographicException e)
        {
            if (OperatingSystem.IsWindows())
            {
                try { return X509CertificateLoader.LoadPkcs12FromFile(path, password, X509KeyStorageFlags.MachineKeySet); }
                catch (CryptographicException) { /* the first error explains it */ }
            }
            throw new SetupException($"the certificate {path} cannot be opened (wrong password, or not a PFX/PKCS#12 file with its private key): {e.Message}");
        }
    }

    public static string DaysLeft(CertInfo info, DateTime nowUtc) =>
        ((int)Math.Floor((info.NotAfterUtc - nowUtc).TotalDays)).ToString(CultureInfo.InvariantCulture);
}
