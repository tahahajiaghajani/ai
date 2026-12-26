using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Settings;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// What a failed service task tells people (the incident on the process monitor, an error boundary's message) names the
/// service's HTTP status and the size limit with Persian digits, as the automation webhooks do: «سرویس پاسخ ۵۰۰ داد.»,
/// not «سرویس پاسخ 500 داد.». The machine codes the boundaries catch («HTTP_500») stay as they are.
/// </summary>
public class ConnectorFailureTextTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private const string Ok = """<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><Ok/></s:Body></s:Envelope>""";

    /// <summary>Runs a process whose one service task uses this connector; the incident it ends in.</summary>
    private async Task<string> IncidentOf(Guid user, object connector)
    {
        var p = await app.Deploy(B.Doc($$"""
            {{B.Start()}}{{B.Service("lookup", new { connector })}}{{B.User("review", B.UserTask(user))}}{{B.End()}}
            {{B.Flows("start", "lookup", "review", "end")}}
            """));
        var r = await app.Start(p, user);
        await app.RunJobs();
        return Assert.Single(await app.Incidents(r.InstanceId)).Error;
    }

    [DbFact]
    public async Task AFailedServiceTaskNamesStatusesAndSizesWithPersianDigits()
    {
        var u = await app.CreateUser("ctext_" + Guid.NewGuid().ToString("N")[..6]);
        var settings = app.Services.GetRequiredService<SettingsService>();
        var s = await settings.Get<ProcessSettings>();
        s.ConnectorMaxResponseKb = 16;
        await settings.Set(s, null);
        app.Http.Responder = (req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/customers/1" => FakeHttp.Json(500, "{}"),
            "/soap/down" => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html><body>Bad Gateway", Encoding.UTF8, "text/html") },
            "/soap/error" => FakeHttp.Xml(500, Ok),
            "/export" => FakeHttp.Json(200, "\"" + new string('x', 20 * 1024) + "\""),
            _ => FakeHttp.Json(200, "{}"),
        };
        try
        {
            var http = await IncidentOf(u, new { type = "http", method = "GET", url = "https://esb.bank/customers/1", retries = 1 });
            Assert.Equal("سرویس پاسخ ۵۰۰ داد.", http);
            var unreadable = await IncidentOf(u, new { type = "soap", url = "https://esb.bank/soap/down", soapAction = "Inquiry", envelope = "<Inquiry/>", retries = 1 });
            Assert.Equal("پاسخ سرویس SOAP خوانا نیست (وضعیت ۵۰۲).", unreadable);
            var soap = await IncidentOf(u, new { type = "soap", url = "https://esb.bank/soap/error", soapAction = "Inquiry", envelope = "<Inquiry/>", retries = 1 });
            Assert.Equal("سرویس SOAP پاسخ ۵۰۰ داد.", soap);
            var big = await IncidentOf(u, new { type = "http", method = "GET", url = "https://esb.bank/export", retries = 1 });
            Assert.EndsWith("پاسخ سرویس بزرگ‌تر از ۱۶ کیلوبایت است.", big);
            foreach (var text in new[] { http, unreadable, soap, big }) Assert.DoesNotMatch("[0-9]", text);
        }
        finally
        {
            s.ConnectorMaxResponseKb = 4096;
            await settings.Set(s, null);
            app.Http.Responder = (_, _) => FakeHttp.Json(200, "{}");
        }
    }
}
