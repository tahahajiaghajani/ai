using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Http;
using Raval.Core.Settings;
using Raval.Modules.Automation.Services;
using Raval.Modules.Bpm.Connectors;
using Raval.Modules.Bpm.Engine;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Bpm;

/// <summary>
/// The process settings (PUT /api/admin/settings/process, the «یکپارچه‌سازی» page) refuse what the page refuses: an
/// allow-list entry the connectors and webhooks could never match (web/src/modules/admin/hosts.ts) and a number the
/// engine cannot use. Before, the API stored «https://partner.ir/api» (no URL's host ever equals it) or a negative
/// live-push limit (every task offered to a group then failed on «LIMIT must not be negative»).
/// </summary>
public class ProcessSettingsTests(ProcessTestApp app) : IClassFixture<ProcessTestApp>
{
    private static string[] HostErrors(params string[] hosts) =>
        new ProcessSettings { ConnectorAllowedHosts = [.. hosts] }.Validate().GetValueOrDefault("connectorAllowedHosts") ?? [];

    [Fact]
    public void AllowListEntriesAreHostsAsTheWebHelperTellsThem()
    {
        // the cases of web/src/modules/admin/hosts.test.ts, plus what the matchers forgive (case, surrounding spaces)
        foreach (var ok in new[] { "esb.bank.local", "*.bank.local", "localhost", "10.1.2.3", "[fd00::1]", "بانک.ایران", "ESB.Bank.Local", " esb.bank.local " })
            Assert.Empty(HostErrors(ok));
        foreach (var bad in new[] { "*", "*.", "bank..local", ".bank.local", "a*b.local", "*bank.local", "esb bank.local", "[fd00::1", "", "   " })
            Assert.Single(HostErrors(bad));
        Assert.Empty(new ProcessSettings().Validate()); // the defaults can be saved as they are
    }

    [Fact]
    public void AnEntryWithASchemePortOrPathIsRefusedWithTheHostItStandsFor()
    {
        foreach (var (entry, host) in new[]
        {
            ("https://ESB.Bank.local/hooks/loans?x=1", "esb.bank.local"), ("esb.bank.local:8443", "esb.bank.local"),
            ("esb.bank.local/path", "esb.bank.local"), ("https://user:secret@esb.bank.local/", "esb.bank.local"),
            ("esb.bank.local.", "esb.bank.local"), ("http://[fd00::1]:8080/x", "[fd00::1]"), ("https://*.partner.ir", "*.partner.ir"),
        })
        {
            var message = Assert.Single(HostErrors(entry));
            Assert.Contains(entry.Trim(), message);
            Assert.Contains("نام میزبان نیست", message);
            Assert.Contains($"{host}⁩ بنویسید", message); // the host to write instead, isolated left to right
        }
        Assert.Contains("مانند esb.bank.local", Assert.Single(HostErrors("a*b.local")));
        Assert.Contains("خالی", Assert.Single(HostErrors("")));
        Assert.Contains("خالی", Assert.Single(HostErrors([null!]))); // a JSON null in the list: both matchers would fail on it (Trim)
        Assert.Equal(2, HostErrors("esb.bank.local", "https://partner.ir/api", "*.ok.ir", "a b").Length); // one message per unusable entry
    }

    [Fact]
    public void NumbersOutsideWhatThePageOffersAreRefused()
    {
        var errors = new ProcessSettings
        {
            ConnectorTimeoutSeconds = 0, ConnectorMaxResponseKb = 8, ConnectorRetries = 21, MaxStepsPerTransaction = 99, LivePushLimit = -1,
        }.Validate();
        Assert.Equal(["connectorMaxResponseKb", "connectorRetries", "connectorTimeoutSeconds", "livePushLimit", "maxStepsPerTransaction"], errors.Keys.Order());
        Assert.Equal("«مهلت پاسخ» باید از ۱ تا ۶۰۰ ثانیه باشد.", Assert.Single(errors["connectorTimeoutSeconds"]));
        Assert.Equal("«بیشترین گام در یک تراکنش» باید از ۱۰۰ تا ۱٬۰۰۰٬۰۰۰ باشد.", Assert.Single(errors["maxStepsPerTransaction"]));
        Assert.Empty(new ProcessSettings
        {
            ConnectorTimeoutSeconds = 600, ConnectorMaxResponseKb = 16, ConnectorRetries = 1, MaxStepsPerTransaction = 1_000_000, LivePushLimit = 0,
        }.Validate());
    }

    [DbFact]
    public async Task TheSettingsEndpointStoresOnlyUsableSettings()
    {
        var name = "psettings_" + Guid.NewGuid().ToString("N")[..6];
        await app.CreateUser(name, admin: true);
        var admin = await app.Login(name);
        var settings = app.Services.GetRequiredService<SettingsService>();
        var body = (await admin.GetJson("/api/admin/settings/process")).AsObject();

        body["connectorAllowedHosts"] = new JsonArray("esb.bank.local", "https://partner.ir/api", "a*b.local");
        body["livePushLimit"] = -1;
        var refused = await admin.PutAsJsonAsync("/api/admin/settings/process", body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var errors = JsonNode.Parse(await refused.Content.ReadAsStringAsync())!["errors"]!;
        var hosts = errors["connectorAllowedHosts"]!.AsArray().Select(m => m!.GetValue<string>()).ToList();
        Assert.Equal(2, hosts.Count);
        Assert.Contains("https://partner.ir/api", hosts[0]);
        Assert.Contains("a*b.local", hosts[1]);
        Assert.Single(errors["livePushLimit"]!.AsArray());
        settings.Invalidate();
        var stored = await settings.Get<ProcessSettings>();
        Assert.Empty(stored.ConnectorAllowedHosts); // nothing of the refused save was stored
        Assert.Equal(300, stored.LivePushLimit);

        body["connectorAllowedHosts"] = new JsonArray("esb.bank.local", "*.partner.ir");
        body["livePushLimit"] = 50;
        var saved = await admin.PutJson("/api/admin/settings/process", body);
        Assert.Equal(["esb.bank.local", "*.partner.ir"], saved["connectorAllowedHosts"]!.AsArray().Select(h => h!.GetValue<string>()));
        Assert.Equal(50, (await settings.Get<ProcessSettings>()).LivePushLimit);

        body["connectorAllowedHosts"] = new JsonArray();
        body["livePushLimit"] = 300;
        await admin.PutJson("/api/admin/settings/process", body);
    }

    [Fact]
    public void ANullAllowListIsAnEmptyOne()
    {
        // a JSON null (an API client, or a section stored before the API checked it) is the list left out: empty, not a
        // NullReferenceException in Validate (a 500), in the service tasks' check or in the webhooks'
        var s = JsonSerializer.Deserialize<ProcessSettings>("""{"connectorAllowedHosts":null,"livePushLimit":50}""", Json.Options)!;
        Assert.Empty(s.ConnectorAllowedHosts);
        Assert.Equal(50, s.LivePushLimit);
        Assert.Empty(s.Validate());
        Assert.Null(ExternalConnectors.CheckUrl("https://esb.bank.local/loans", s)); // empty: service tasks call any host
        Assert.NotNull(WebhookSender.CheckUrl("https://esb.bank.local/hooks", s.ConnectorAllowedHosts)); // webhooks none
        Assert.Empty(new ProcessSettings { ConnectorAllowedHosts = null! }.ConnectorAllowedHosts);
    }

    [DbFact]
    public async Task ANullAllowListIsSavedAsAnEmptyOne()
    {
        var name = "psnull_" + Guid.NewGuid().ToString("N")[..6];
        await app.CreateUser(name, admin: true);
        var admin = await app.Login(name);
        var settings = app.Services.GetRequiredService<SettingsService>();
        var body = (await admin.GetJson("/api/admin/settings/process")).AsObject();
        body["connectorAllowedHosts"] = null;
        body["livePushLimit"] = 40;
        var saved = await admin.PutAsJsonAsync("/api/admin/settings/process", body);
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode); // was 500 «خطای داخلی سرور»
        settings.Invalidate();
        var stored = await settings.Get<ProcessSettings>();
        Assert.Empty(stored.ConnectorAllowedHosts);
        Assert.Equal(40, stored.LivePushLimit);
        Assert.Empty((await admin.GetJson("/api/admin/settings/process"))["connectorAllowedHosts"]!.AsArray());

        body["connectorAllowedHosts"] = new JsonArray();
        body["livePushLimit"] = 300;
        await admin.PutJson("/api/admin/settings/process", body);
    }
}
