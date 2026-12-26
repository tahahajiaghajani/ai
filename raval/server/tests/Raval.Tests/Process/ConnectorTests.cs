using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Raval.App;
using Raval.Core.Settings;
using Raval.Modules.Bpm;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>Service-task connectors stay inside the hosts the administrator allowed, redirects included.</summary>
public class ConnectorTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    [Fact]
    public void TheConnectorClientDoesNotFollowRedirectsByItself()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new ProcessModule().ConfigureServices(services, new RavalOptions());
        using var sp = services.BuildServiceProvider();
        var handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(ExternalConnectors.HttpClientName);
        while (handler is DelegatingHandler d) handler = d.InnerHandler!;
        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect); // every hop is checked by the connector
    }

    [DbFact]
    public async Task RedirectsAreFollowedOnlyToAllowedHostsAndCredentialsStayWithTheirHost()
    {
        var u = await app.CreateUser("redir_" + Guid.NewGuid().ToString("N")[..6]);
        var settings = app.Services.GetRequiredService<SettingsService>();
        var s = await settings.Get<ProcessSettings>();
        s.ConnectorAllowedHosts = ["*.partner.ir"];
        await settings.Set(s, null);
        static HttpResponseMessage Redirect(HttpStatusCode code, string location) => new(code) { Headers = { Location = new Uri(location, UriKind.RelativeOrAbsolute) } };
        app.Http.Responder = (req, _) => req.RequestUri!.ToString() switch
        {
            "https://api.partner.ir/old" => Redirect(HttpStatusCode.MovedPermanently, "/new"),
            "https://api.partner.ir/new" => FakeHttp.Json(200, """{"name":"same host"}"""),
            "https://api.partner.ir/moved" => Redirect(HttpStatusCode.Found, "https://files.partner.ir/data"),
            "https://files.partner.ir/data" => FakeHttp.Json(200, """{"name":"other host"}"""),
            "https://api.partner.ir/export" => Redirect(HttpStatusCode.Found, "http://10.0.0.5/admin/export"),
            _ => FakeHttp.Json(200, """{"name":"internal data"}"""),
        };
        try
        {
            // the key lives in a connection (never in the model) and is sent only to the connection's host
            var connection = "partner-" + Guid.NewGuid().ToString("N")[..6];
            await app.CreateConnection(new ConnectionInput(connection, "شریک", null, "https://api.partner.ir", "none", null, null, null,
                [new SecretPair("X-Api-Key", "k-123")], null, null, null));
            var p = await app.Deploy(B.Doc($$"""
                {{B.Start()}}
                {{B.Service("call", new { connector = new { type = "http", connection, url = "https://api.partner.ir/{{path}}", retries = 1,
                    mappings = new[] { new { target = "name", expression = "response.body.name" } } } })}}
                {{B.User("next", B.UserTask(u))}}{{B.End()}}{{B.Flows("start", "call", "next", "end")}}
                """));
            async Task<Guid> Run(string path)
            {
                var r = await app.Start(p, u, new { path });
                await app.RunJobs();
                return r.InstanceId;
            }
            List<(string Method, string Url, string? Body, Dictionary<string, string> Headers)> Sent(string url)
            {
                lock (app.Http.Requests) return app.Http.Requests.Where(x => x.Url == url).ToList();
            }

            var same = await Run("old");
            Assert.Equal("same host", (await app.Instance(same)).Variables["name"]!.GetValue<string>());
            Assert.Equal("k-123", Assert.Single(Sent("https://api.partner.ir/new")).Headers["X-Api-Key"]);

            var other = await Run("moved");
            Assert.Equal("other host", (await app.Instance(other)).Variables["name"]!.GetValue<string>());
            Assert.False(Assert.Single(Sent("https://files.partner.ir/data")).Headers.ContainsKey("X-Api-Key")); // the key is not sent to another host

            var blocked = await Run("export");
            Assert.Empty(Sent("http://10.0.0.5/admin/export"));
            var incident = Assert.Single(await app.Incidents(blocked));
            Assert.Contains("10.0.0.5", incident.Error);
            Assert.False((await app.Instance(blocked)).Variables.ContainsKey("name"));
        }
        finally
        {
            s.ConnectorAllowedHosts = [];
            await settings.Set(s, null);
            app.Http.Responder = (_, _) => FakeHttp.Json(200, "{}");
        }
    }
}
