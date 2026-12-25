using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Raval.Core.Security;
using Raval.Core.Settings;
using Raval.Modules.Ai;
using Raval.Modules.Automation;
using Raval.Modules.Identity.Directory;
using Raval.Modules.Notifications;
using Raval.Modules.Bpm.Connectors;
using Raval.Tests.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>
/// The hosts the database names — a value a restored file or an administrator in the browser sets: process connections and
/// connectors, webhooks, AI endpoints, the SMS gateway, SMTP, the directory — never reach this machine (loopback), link-local
/// addresses (the clouds' metadata service), multicast or the database's own port, however the host is written (a literal in
/// any form, a name that resolves there, a redirect), unless raval.json's outbound.allowLocal names the address (and port).
/// </summary>
public class OutboundGuardTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public void Local_addresses_in_every_form_are_refused_unless_raval_json_names_them()
    {
        var none = new OutboundGuard([]);
        string[] local =
        [
            "127.0.0.1", "127.1.2.3", "0.0.0.0", "169.254.169.254", "169.254.170.2", "100.100.100.200", "192.0.0.192", "168.63.129.16", "224.0.0.1",
            "255.255.255.255", "::1", "::", "fe80::1", "ff02::1", "fd00:ec2::254", "::ffff:127.0.0.1", "::ffff:169.254.169.254",
            "64:ff9b::7f00:1", "::127.0.0.1",
        ];
        foreach (var a in local)
        {
            Assert.True(OutboundGuard.IsLocal(IPAddress.Parse(a)), a);
            Assert.NotNull(none.Refusal(IPAddress.Parse(a), 80));
        }
        foreach (var a in new[] { "10.1.2.3", "192.168.1.10", "172.16.0.5", "8.8.8.8", "2001:db8::1", "fd12::1" })
            Assert.Null(none.Refusal(IPAddress.Parse(a), 80));

        // an address, or an address and port; anything else names nothing
        var some = new OutboundGuard(["127.0.0.1:2525", "[::1]", "::1", "localhost", "", "127.0.0.2:0", "fe80::1%2:x", null]);
        Assert.Null(some.Refusal(IPAddress.Parse("127.0.0.1"), 2525));
        Assert.Null(some.Refusal(IPAddress.Parse("::ffff:127.0.0.1"), 2525));
        Assert.NotNull(some.Refusal(IPAddress.Parse("127.0.0.1"), 5432));
        Assert.Null(some.Refusal(IPAddress.Parse("::1"), 11434));
        Assert.NotNull(some.Refusal(IPAddress.Parse("127.0.0.2"), 80));
        Assert.NotNull(some.Refusal(IPAddress.Parse("169.254.169.254"), 80));

        // the database server's own port, wherever it is
        var db = new OutboundGuard([], "10.9.8.7", 5432);
        Assert.NotNull(db.Refusal(IPAddress.Parse("10.9.8.7"), 5432));
        Assert.Null(db.Refusal(IPAddress.Parse("10.9.8.7"), 443));
    }

    /// <summary>A tiny HTTP server on loopback: counts its connections, answers what <paramref name="answer"/> writes.</summary>
    private sealed class Listener : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly Func<string, string> _answer;
        public int Port { get; }
        public int Connections;
        public readonly List<string> Requests = [];

        private readonly bool _hangUp;

        /// <param name="hangUp">Close every connection at once (a stand-in for a server that speaks no HTTP: a client
        /// that got through fails at once instead of waiting for an answer).</param>
        public Listener(Func<string, string> answer, bool hangUp = false)
        {
            _answer = answer;
            _hangUp = hangUp;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Accept();
        }

        private async Task Accept()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient c;
                try { c = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch { return; }
                Interlocked.Increment(ref Connections);
                if (_hangUp)
                {
                    c.Dispose();
                    continue;
                }
                _ = Task.Run(async () =>
                {
                    using (c)
                    {
                        var s = c.GetStream();
                        var buffer = new byte[8192];
                        var head = new StringBuilder();
                        while (!head.ToString().Contains("\r\n\r\n"))
                        {
                            var n = await s.ReadAsync(buffer);
                            if (n == 0) return;
                            head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                        }
                        var line = head.ToString().Split("\r\n")[0];
                        lock (Requests) Requests.Add(line);
                        await s.WriteAsync(Encoding.ASCII.GetBytes(_answer(line)));
                    }
                });
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
        }
    }

    private static string Ok(string body) => $"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";

    private static async Task<string> Refused(HttpClient c, string url)
    {
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => c.GetStringAsync(url));
        return OutboundGuard.RefusalIn(e) ?? throw new Xunit.Sdk.XunitException($"{url}: not refused by the guard: {e}");
    }

    [Fact]
    public async Task An_http_call_reaches_no_local_address_by_literal_name_or_redirect()
    {
        await using var secret = new Listener(_ => Ok("SECRET"));
        await using var redirect = new Listener(_ => $"HTTP/1.1 302 Found\r\nLocation: http://127.0.0.1:{secret.Port}/secret\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");

        using (var none = new HttpClient(new OutboundGuard([]).Handler(allowRedirects: true, useProxy: false)))
        {
            foreach (var url in new[] { $"http://127.0.0.1:{secret.Port}/", $"http://localhost:{secret.Port}/", $"http://[::ffff:127.0.0.1]:{secret.Port}/", $"http://[::1]:{secret.Port}/" })
                Assert.Contains("outbound.allowLocal", await Refused(none, url));
            Assert.Contains("169.254.169.254", await Refused(none, "http://169.254.169.254/latest/meta-data/"));
        }
        Assert.Equal(0, secret.Connections);

        // the redirecting host is allowed, where it redirects is not: the redirect is never followed there
        using (var one = new HttpClient(new OutboundGuard([$"127.0.0.1:{redirect.Port}"]).Handler(allowRedirects: true, useProxy: false)))
            Assert.Contains("outbound.allowLocal", await Refused(one, $"http://127.0.0.1:{redirect.Port}/"));
        Assert.Equal(1, redirect.Connections);
        Assert.Equal(0, secret.Connections);

        // both named by raval.json: the same call goes through
        using (var both = new HttpClient(new OutboundGuard([$"127.0.0.1:{redirect.Port}", $"127.0.0.1:{secret.Port}"]).Handler(allowRedirects: true, useProxy: false)))
            Assert.Equal("SECRET", await both.GetStringAsync($"http://localhost:{redirect.Port}/"));
        Assert.Equal(1, secret.Connections);
    }

    [Fact]
    public async Task Through_a_proxy_the_target_is_checked_by_name_and_the_proxy_reached_as_configured()
    {
        await using var proxy = new Listener(_ => "HTTP/1.1 502 Bad Gateway\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        var handler = new OutboundGuard([]).Handler(useProxy: true);
        handler.Proxy = new WebProxy($"http://127.0.0.1:{proxy.Port}");
        using var c = new HttpClient(handler);
        Assert.Contains("outbound.allowLocal", await Refused(c, "http://127.0.0.1:5432/"));
        Assert.Contains("outbound.allowLocal", await Refused(c, "http://localhost/"));
        Assert.Equal(0, proxy.Connections);
        // a name only the proxy can resolve goes to it
        using var answer = await c.GetAsync("http://raval-outbound-test.invalid/v1/models");
        Assert.Equal(HttpStatusCode.BadGateway, answer.StatusCode);
        Assert.Contains("GET http://raval-outbound-test.invalid/v1/models HTTP/1.1", proxy.Requests);
    }

    [Fact]
    public async Task Smtp_and_the_directory_reach_no_local_address_unless_raval_json_names_it()
    {
        await using var smtp = new FakeSmtpServer();
        var settings = new Raval.Core.Settings.NotificationSettings { EmailEnabled = true, SmtpHost = "127.0.0.1", SmtpPort = smtp.Port, FromAddress = "raval@bank.local" };
        var mail = new EmailMessage("someone@bank.local", null, "آزمون", "متن", "<p>متن</p>");
        var refused = await Assert.ThrowsAsync<DeliveryException>(() =>
            new MailKitEmailSender(new OutboundGuard([])).Send(settings, new NotificationDeliverySettings(), mail, CancellationToken.None));
        Assert.Contains("outbound.allowLocal", refused.Message);
        Assert.True(refused.Permanent);
        Assert.Empty(smtp.Messages);
        await new MailKitEmailSender(new OutboundGuard([$"127.0.0.1:{smtp.Port}"])).Send(settings, new NotificationDeliverySettings(), mail, CancellationToken.None);
        Assert.Single(smtp.Messages);

        await using var directory = new Listener(_ => "", hangUp: true);
        var ldap = new LdapGateway(NullLogger<LdapGateway>.Instance, new OutboundGuard([]));
        var e = Assert.Throws<LdapUnavailableException>(() =>
            ldap.Bind(new DirectorySettings { Host = "localhost", Port = directory.Port, Security = "none" }, new LdapServer("localhost", directory.Port), "svc", "pw"));
        Assert.Contains("outbound.allowLocal", e.Message);
        Assert.Equal(0, directory.Connections);
    }

    /// <summary>A process's email step sends through the notification settings' SMTP server, connected by the guard too.</summary>
    [DbFact]
    public async Task The_email_step_of_a_process_reaches_no_local_address_unless_raval_json_names_it()
    {
        await using var smtp = new FakeSmtpServer();
        var settings = app.Services.GetRequiredService<SettingsService>();
        var before = await settings.Get<NotificationSettings>();
        await settings.Update<NotificationSettings>(s =>
        {
            s.EmailEnabled = true;
            s.SmtpHost = "127.0.0.1";
            s.SmtpPort = smtp.Port;
            s.SmtpSsl = false;
            s.FromAddress = "raval@bank.local";
        }, null);
        try
        {
            var call = new ConnectorCall(new JsonObject { ["type"] = "email", ["to"] = "someone@bank.local", ["subject"] = "آزمون", ["body"] = "متن" },
                new Dictionary<string, JsonNode?>(), Guid.NewGuid(), "mail", "ارسال ایمیل", null, new HashSet<string>());
            ExternalConnectors With(OutboundGuard guard) => ActivatorUtilities.CreateInstance<ExternalConnectors>(app.Services, guard);

            var refused = await With(new OutboundGuard([])).Execute(call, CancellationToken.None);
            Assert.False(refused.Success);
            Assert.Contains("outbound.allowLocal", refused.ErrorMessage);
            Assert.Empty(smtp.Messages);

            var sent = await With(new OutboundGuard([$"127.0.0.1:{smtp.Port}"])).Execute(call, CancellationToken.None);
            Assert.True(sent.Success, sent.ErrorMessage);
            Assert.Single(smtp.Messages);
        }
        finally
        {
            await settings.Set(before, null);
        }
    }

    /// <summary>Every client the server calls a host the database names with is guarded; only the bundled runtime's is not.</summary>
    [DbFact]
    public void Every_client_of_a_host_the_database_names_is_guarded()
    {
        var factory = app.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        SocketsHttpHandler Primary(string name)
        {
            HttpMessageHandler h = factory.CreateHandler(name);
            while (h is DelegatingHandler d) h = d.InnerHandler!;
            return Assert.IsType<SocketsHttpHandler>(h);
        }
        foreach (var name in new[] { ExternalConnectors.HttpClientName, AutomationModule.HttpClientName, HttpSmsSender.ClientName, AiHttp.Direct, AiHttp.Proxied })
            Assert.IsType<OutboundGuard>(Primary(name).ConnectCallback?.Target);
        Assert.Null(Primary(AiHttp.Local).ConnectCallback);
        Assert.False(Primary(ExternalConnectors.HttpClientName).AllowAutoRedirect);
        Assert.False(Primary(AutomationModule.HttpClientName).AllowAutoRedirect);
    }
}
