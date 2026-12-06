using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Access;
using Raval.Core.Data;
using Raval.Core.Resources;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>The hardware tier on the Operations page: shown to operators, changed by a system administrator in
/// raval.json — audited, only to a tier PostgreSQL was set up for — and in force from the next start.</summary>
public class HardwareTierTests(TestApp app) : IClassFixture<TestApp>
{
    private Db Db => app.Database.Db;

    private async Task<HttpClient> Auditor(string username)
    {
        var id = await app.CreateUser(username);
        await Db.Exec("insert into iam.role_assignments (id, securable_id, principal_type, principal_id, permission_level_id) values (gen_random_uuid(), @root, 'user', @id, @level)",
            new { root = WellKnown.SystemSecurable, id, level = BuiltinLevels.Auditor.Id });
        var access = app.Services.GetRequiredService<AccessService>();
        access.InvalidateAcl();
        access.InvalidateSecurables();
        access.InvalidatePrincipals();
        return await app.Login(username);
    }

    [DbFact]
    public async Task AnAdministratorSeesTheDecisionAndChangesTheTierInRavalJsonForTheNextStart()
    {
        await app.CreateUser("hw_admin", admin: true);
        var admin = await app.Login("hw_admin");
        var profile = app.Services.GetRequiredService<HardwareProfile>();
        var max = await Db.Scalar<int>("select current_setting('max_connections')::int");

        var status = await admin.GetJson("/api/admin/hardware");
        Assert.Equal(profile.Tier, status["tier"]!.GetValue<string>());
        Assert.Equal("auto", status["configured"]!.GetValue<string>());
        Assert.Equal(profile.SourcePersian, status["source"]!.GetValue<string>());
        Assert.Equal(HardwareProfile.Classify(profile.Hardware), status["auto"]!.GetValue<string>());
        Assert.Equal(HardwareProfile.Classify(profile.Hardware, server: true), status["server"]!.GetValue<string>());
        Assert.True(status["mayChange"]!.GetValue<bool>());
        Assert.False(status["canRestart"]!.GetValue<bool>()); // not a Windows service
        Assert.False(status["pending"]!.GetValue<bool>());
        Assert.Equal(max, status["maxConnections"]!.GetValue<int>());
        Assert.Equal(profile.Hardware.Kind.Persian, status["hardware"]!["kind"]!["persian"]!.GetValue<string>());
        Assert.Equal(profile.Hardware.Laptop, status["hardware"]!["kind"]!["laptop"]!.GetValue<bool>());
        var tiers = status["tiers"]!.AsArray().ToDictionary(t => t!["tier"]!.GetValue<string>());
        Assert.Equal(HardwareProfile.Tiers, tiers.Keys);
        Assert.Equal((1, 4096, "lite"), (tiers["laptop"]!["aiSlots"]!.GetValue<int>(), tiers["laptop"]!["aiContext"]!.GetValue<int>(), tiers["laptop"]!["modelTier"]!.GetValue<string>()));
        foreach (var (tier, t) in tiers)
            Assert.Equal(Math.Max(50, t!["dbPoolSize"]!.GetValue<int>() + 30) <= max, t["fits"]!.GetValue<bool>());

        // no raval.json beside the server: nothing to write into
        File.Delete(app.Options.ConfigFile);
        var missing = await admin.PutAsJsonAsync("/api/admin/hardware/profile", new { profile = "server" });
        Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
        Assert.Contains("no_config_file", await missing.Content.ReadAsStringAsync());

        // only resources.profile changes: every other value stays as written
        await File.WriteAllTextAsync(app.Options.ConfigFile, """
            {
              // written by raval setup
              "server": { "hostName": "raval.bank.local", "httpsPort": 443 },
              "resources": { "profile": "auto", "memoryHighPercent": 80 },
            }
            """);
        var wrong = await admin.PutAsJsonAsync("/api/admin/hardware/profile", new { profile = "huge" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        Assert.Contains("profile", await wrong.Content.ReadAsStringAsync());

        var changed = await (await admin.PutAsJsonAsync("/api/admin/hardware/profile", new { profile = "Server", restart = true })).Json();
        Assert.Equal("server", changed["profile"]!.GetValue<string>());
        Assert.Equal(HardwareProfile.Classify(profile.Hardware, server: true), changed["tier"]!.GetValue<string>());
        Assert.True(changed["pending"]!.GetValue<bool>());
        Assert.False(changed["restarting"]!.GetValue<bool>());
        var file = JsonNode.Parse(await File.ReadAllTextAsync(app.Options.ConfigFile))!;
        Assert.Equal("server", file["resources"]!["profile"]!.GetValue<string>());
        Assert.Equal(80, file["resources"]!["memoryHighPercent"]!.GetValue<int>());
        Assert.Equal("raval.bank.local", file["server"]!["hostName"]!.GetValue<string>());
        Assert.Equal(443, file["server"]!["httpsPort"]!.GetValue<int>());
        Assert.Null(file["db"]); // nothing of the running configuration is written into the file
        Assert.Equal("server", Raval.App.RavalConfig.Load(app.Options.DataDir).Resources.Profile);

        var audit = await Db.One<(string Action, string Details)>("select action, details::text from core.audit_log where action = 'system.hardware_profile_changed' order by at desc limit 1");
        var details = JsonNode.Parse(audit.Details)!;
        Assert.Equal(("auto", "server", false), (details["from"]!.GetValue<string>(), details["to"]!.GetValue<string>(), details["restart"]!.GetValue<bool>()));

        var after = await admin.GetJson("/api/admin/hardware");
        Assert.Equal(("server", true, profile.Tier), (after["saved"]!.GetValue<string>(), after["pending"]!.GetValue<bool>(), after["tier"]!.GetValue<string>()));

        // a tier PostgreSQL was not set up for is refused: setup sizes max_connections for the pool it chose
        if (tiers.Values.FirstOrDefault(t => !t!["fits"]!.GetValue<bool>()) is { } tooBig)
        {
            var refused = await admin.PutAsJsonAsync("/api/admin/hardware/profile", new { profile = tooBig["tier"]!.GetValue<string>() });
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var body = await refused.Content.ReadAsStringAsync();
            Assert.Contains("database_too_small", body);
            Assert.Contains("raval setup --profile", body);
            Assert.Equal("server", JsonNode.Parse(await File.ReadAllTextAsync(app.Options.ConfigFile))!["resources"]!["profile"]!.GetValue<string>());
        }

        // back to what the server runs with: nothing is pending any more
        var back = await (await admin.PutAsJsonAsync("/api/admin/hardware/profile", new { profile = "auto" })).Json();
        Assert.False(back["pending"]!.GetValue<bool>());
        Assert.False((await admin.GetJson("/api/admin/hardware"))["pending"]!.GetValue<bool>());
    }

    [DbFact]
    public async Task AnOperatorSeesTheTierButOnlyASystemAdministratorChangesIt()
    {
        var auditor = await Auditor("hw_auditor");
        var status = await auditor.GetJson("/api/admin/hardware");
        Assert.False(status["mayChange"]!.GetValue<bool>());
        var put = await auditor.PutAsJsonAsync("/api/admin/hardware/profile", new { profile = "laptop" });
        Assert.Equal(HttpStatusCode.Forbidden, put.StatusCode);

        await app.CreateUser("hw_plain");
        var plain = await app.Login("hw_plain");
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.GetAsync("/api/admin/hardware")).StatusCode);
        Assert.Equal(0, await Db.Scalar<int>("select count(*)::int from core.audit_log where action = 'system.hardware_profile_changed' and actor_name in ('hw_auditor', 'hw_plain')"));
    }
}
