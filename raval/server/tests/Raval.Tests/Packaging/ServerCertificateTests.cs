using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Security;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Packaging;

/// <summary>The HTTPS certificate setup installs (&lt;data&gt;\tls\raval.pfx) as the server uses it.</summary>
public class ServerCertificateTests
{
    [DbFact]
    public async Task The_https_certificate_is_disposed_when_the_server_stops()
    {
        // on Windows the server loads the PFX with MachineKeySet (Schannel needs a stored key): only disposing the
        // certificate deletes that copy of the private key, so without it every start of the service left one more in
        // the machine key store, beyond uninstall --purge
        var db = new TestDb();
        await db.InitializeAsync();
        var dataDir = Path.Combine(Path.GetTempPath(), "raval-tls-host-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dataDir, "tls"));
        WebApplication? app = null;
        try
        {
            using (var made = TlsCertificates.CreateSelfSigned("localhost", ["localhost"], [IPAddress.Loopback], DateTimeOffset.UtcNow))
                File.WriteAllBytes(Path.Combine(dataDir, "tls", "raval.pfx"), made.Export(X509ContentType.Pkcs12, "pfx-password-123"));
            var port = FreePort();
            var cs = new NpgsqlConnectionStringBuilder(db.ConnectionString);
            var options = new RavalOptions
            {
                DataDir = dataDir,
                ConfigFile = Path.Combine(dataDir, "raval.json"),
                Db = { Host = cs.Host!, Port = cs.Port, Database = cs.Database!, Username = cs.Username!, Password = cs.Password },
                Security = { MasterKey = SecretProtector.NewKey(), WindowsAuth = false },
                Server = { HttpPort = 0, HttpsPort = port, ListenAnyIp = false, CertificatePassword = "pfx-password-123" },
                Ai = { Runtime = "off" },
            };
            app = ServerHost.Build([], options);
            await app.StartPatiently();

            using (var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true })
            using (var http = new HttpClient(handler))
                Assert.True((await http.GetAsync($"https://localhost:{port}/api/health")).IsSuccessStatusCode);
            var cert = app.Services.GetRequiredKeyedService<X509Certificate2>(ServerHost.CertificateKey);
            Assert.True(cert.HasPrivateKey);
            Assert.NotEqual(IntPtr.Zero, cert.Handle);

            await app.StopAsync();
            await app.DisposeAsync();
            app = null;
            Assert.Equal(IntPtr.Zero, cert.Handle);
        }
        finally
        {
            if (app is not null) await app.DisposeAsync();
            await db.DisposeAsync();
            try { Directory.Delete(dataDir, true); } catch { }
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
