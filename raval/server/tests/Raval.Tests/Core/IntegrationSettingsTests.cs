using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Settings;
using Raval.Modules.Automation;
using Raval.Modules.Automation.Services;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>The sections the «یکپارچه‌سازی» page edits (web/src/modules/admin/pages/Integrations.tsx) through the settings
/// endpoint: the names it reads and sends, the allow-list webhooks are then checked against, and the kept signing key.</summary>
public class IntegrationSettingsTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly string[] ProcessKeys =
    [
        "connectorAllowedHosts", "connectorTimeoutSeconds", "connectorMaxResponseKb", "connectorRetries", "aiCaseSummary", "aiProcessGeneration",
        "aiTasks", "maxStepsPerTransaction", "livePushLimit",
    ];

    private static readonly string[] AutomationKeys =
    [
        "enabled", "dispatchSeconds", "maxChainDepth", "defaultRateLimit", "maxRunsPerRulePerHour", "scheduleBatch", "maxRecipients", "keepRunsDays",
        "keepSkippedRunsDays", "webhookSigningSecret",
    ];

    [DbFact]
    public async Task ThePageEditsTheProcessAndAutomationSections()
    {
        await app.CreateUser("integ_admin", admin: true);
        await app.CreateUser("integ_user");
        var admin = await app.Login("integ_admin");
        var user = await app.Login("integ_user");

        // both sections are listed for the page's permission, and only with it
        var listed = (await admin.GetJson("/api/admin/settings")).AsArray().ToDictionary(s => s!["key"]!.GetValue<string>(), s => s!["permission"]!.GetValue<string>());
        Assert.Equal("integrations", listed["process"]);
        Assert.Equal("integrations", listed["automation"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/settings/process")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/settings/automation")).StatusCode);

        // the fields the page shows
        var process = (await admin.GetJson("/api/admin/settings/process")).AsObject();
        var automation = (await admin.GetJson("/api/admin/settings/automation")).AsObject();
        Assert.All(ProcessKeys, k => Assert.True(process.ContainsKey(k), $"process: {k}"));
        Assert.All(AutomationKeys, k => Assert.True(automation.ContainsKey(k), $"automation: {k}"));

        // with no allowed host no webhook leaves; the list saved by the page is the one webhooks are checked against
        var webhooks = app.Services.GetRequiredService<WebhookSender>();
        Assert.NotNull(WebhookSender.CheckUrl("https://esb.bank.local/hooks", await webhooks.AllowedHosts(default)));
        process["connectorAllowedHosts"] = new JsonArray("esb.bank.local", "*.cbi.ir");
        process["connectorTimeoutSeconds"] = 45;
        var saved = await admin.PutJson("/api/admin/settings/process", process);
        Assert.Equal(["esb.bank.local", "*.cbi.ir"], saved["connectorAllowedHosts"]!.AsArray().Select(h => h!.GetValue<string>()));
        Assert.Equal(45, saved["connectorTimeoutSeconds"]!.GetValue<int>());
        var hosts = await webhooks.AllowedHosts(default);
        Assert.Null(WebhookSender.CheckUrl("https://esb.bank.local/hooks", hosts));
        Assert.Null(WebhookSender.CheckUrl("https://api.cbi.ir/notify", hosts));
        Assert.NotNull(WebhookSender.CheckUrl("https://evil.example/hooks", hosts));

        // a signing key typed once comes back masked, and a save that sends the mask keeps it
        automation["webhookSigningSecret"] = "signing-key-1";
        Assert.Equal(SettingsService.Mask, (await admin.PutJson("/api/admin/settings/automation", automation))["webhookSigningSecret"]!.GetValue<string>());
        automation = (await admin.GetJson("/api/admin/settings/automation")).AsObject();
        automation["enabled"] = false;
        automation["maxRecipients"] = 50;
        await admin.PutJson("/api/admin/settings/automation", automation);
        var stored = await app.Services.GetRequiredService<SettingsService>().Get<AutomationSettings>();
        Assert.False(stored.Enabled);
        Assert.Equal(50, stored.MaxRecipients);
        Assert.Equal("signing-key-1", stored.WebhookSigningSecret);
    }
}
