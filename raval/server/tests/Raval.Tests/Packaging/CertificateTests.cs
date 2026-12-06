using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Raval.App.Install;

namespace Raval.Tests.Packaging;

public class CertificateTests
{
    private static X509Certificate2 Make(string host, DateTimeOffset now, params string[] more) =>
        TlsCertificates.CreateSelfSigned(host, ["raval-srv01", "localhost", .. more], [IPAddress.Loopback, IPAddress.Parse("10.20.30.40")], now);

    [Fact]
    public void Self_signed_certificate_for_the_host_and_machine_names()
    {
        var now = DateTimeOffset.UtcNow;
        using var cert = Make("Raval.Bank.Local", now);
        var info = TlsCertificates.Describe(cert);
        Assert.Contains("raval.bank.local", info.DnsNames);
        Assert.Contains("raval-srv01", info.DnsNames);
        Assert.Contains("localhost", info.DnsNames);
        Assert.Contains("127.0.0.1", info.IpAddresses);
        Assert.Contains("10.20.30.40", info.IpAddresses);
        Assert.True(info.ServerAuth);
        Assert.True(info.SelfSigned);
        Assert.True(info.Ours);
        Assert.True(info.HasPrivateKey);
        Assert.InRange((info.NotAfterUtc - now.UtcDateTime).TotalDays, 365 * 5 - 2, 365 * 5 + 2);
        Assert.Equal(3072, cert.GetRSAPublicKey()!.KeySize);
        Assert.Equal("sha256RSA", cert.SignatureAlgorithm.FriendlyName);
        Assert.Empty(TlsCertificates.Problems(info, "raval.bank.local", now.UtcDateTime));
        Assert.True(TlsCertificates.Covers(info, "10.20.30.40"));
        Assert.False(TlsCertificates.Covers(info, "intranet.bank.local"));
    }

    [Fact]
    public void Pfx_round_trip_with_its_password()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-tls-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var cert = Make("raval.bank.local", DateTimeOffset.UtcNow);
            var pfx = Path.Combine(dir, "raval.pfx");
            File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pkcs12, "pfx-password-123"));
            using var back = TlsCertificates.LoadForCheck(pfx, "pfx-password-123");
            Assert.Equal(cert.Thumbprint, back.Thumbprint);
            Assert.True(back.HasPrivateKey);
            // a key that is not stored loads too (ServerHost uses MachineKeySet: Schannel on Windows needs a stored key)
            using var served = X509CertificateLoader.LoadPkcs12FromFile(pfx, "pfx-password-123", X509KeyStorageFlags.EphemeralKeySet);
            Assert.True(served.HasPrivateKey);
            var e = Assert.Throws<SetupException>(() => TlsCertificates.LoadForCheck(pfx, "wrong"));
            Assert.Contains("wrong password", e.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Problems_name_expiry_and_host_mismatch()
    {
        var now = DateTimeOffset.UtcNow;
        using var old = Make("raval.bank.local", now.AddYears(-6));
        var info = TlsCertificates.Describe(old);
        var p = TlsCertificates.Problems(info, "raval.bank.local", now.UtcDateTime);
        Assert.Contains(p, x => x.Contains("expired"));
        using var soon = Make("raval.bank.local", now.AddYears(-5).AddDays(10));
        Assert.Contains(TlsCertificates.Problems(TlsCertificates.Describe(soon), "raval.bank.local", now.UtcDateTime), x => x.Contains("expires on"));
        using var other = Make("raval.bank.local", now);
        Assert.Contains(TlsCertificates.Problems(TlsCertificates.Describe(other), "portal.bank.local", now.UtcDateTime), x => x.Contains("does not name portal.bank.local"));
    }

    [Fact]
    public void Wildcards_match_one_label()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=*.bank.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("*.bank.local");
        req.CertificateExtensions.Add(san.Build());
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var info = TlsCertificates.Describe(cert);
        Assert.True(TlsCertificates.Covers(info, "raval.bank.local"));
        Assert.False(TlsCertificates.Covers(info, "a.raval.bank.local"));
        Assert.False(TlsCertificates.Covers(info, "bank.local"));
        Assert.False(info.Ours); // the bank's certificate is never replaced by setup
        Assert.True(info.ServerAuth); // no EKU extension: any usage
    }

    [Fact]
    public void Certificates_without_server_auth_are_reported()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest("CN=raval.bank.local", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.2")], false)); // client auth only
        using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        var info = TlsCertificates.Describe(cert);
        Assert.False(info.ServerAuth);
        Assert.True(TlsCertificates.Covers(info, "raval.bank.local")); // CN when there is no SAN
        Assert.Contains(TlsCertificates.Problems(info, "raval.bank.local", DateTime.UtcNow), x => x.Contains("server authentication"));
    }

    [Theory]
    [InlineData("raval.bank.local", true)]
    [InlineData("srv-01", true)]
    [InlineData("*.bank.local", true)]
    [InlineData("-bad.local", false)]
    [InlineData("under_score", false)]
    [InlineData("", false)]
    [InlineData("a..b", false)]
    public void Dns_names(string name, bool ok) => Assert.Equal(ok, TlsCertificates.IsDnsName(name));
}
