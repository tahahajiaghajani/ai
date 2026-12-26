using System.Text.Json.Nodes;
using Raval.App.Install;
using Raval.Core.Security;
using Raval.Modules.Admin;

namespace Raval.Tests.Packaging;

/// <summary>Which master key `raval restore` leaves in raval.json, decided before anything is replaced, and the
/// manifests it reads it from.</summary>
public class RestoreKeyTests
{
    private static readonly string Server = SecretProtector.NewKey(), Old = SecretProtector.NewKey();
    private static string Id(string key) => MasterKeyEscrow.KeyIdOf(key)!;

    [Fact]
    public void ABackupOfTheServersOwnKeyKeepsIt()
    {
        var plan = RestoreKeys.Decide(Server, Id(Server), escrowKey: null, legacyKey: null, keepKey: false);
        Assert.Null(plan.Refusal);
        Assert.Null(plan.Adopt);
        Assert.Null(plan.Warning);
        // an escrow of the same key changes nothing either
        Assert.Null(RestoreKeys.Decide(Server, Id(Server), Server, null, false).Adopt);
    }

    [Fact]
    public void OnNewHardwareTheEscrowOfTheBackupsKeyIsAdoptedAndAnyOtherKeyIsRefused()
    {
        var refused = RestoreKeys.Decide(Server, Id(Old), null, null, false);
        Assert.Null(refused.Adopt);
        Assert.Contains($"written with master key {Id(Old)}", refused.Refusal);
        Assert.Contains("--key-file", refused.Refusal);
        Assert.Contains("--keep-key", refused.Refusal);

        Assert.Equal(Old, RestoreKeys.Decide(Server, Id(Old), Old, null, false).Adopt);

        var wrongEscrow = RestoreKeys.Decide(Server, Id(Old), SecretProtector.NewKey(), null, false);
        Assert.Null(wrongEscrow.Adopt);
        Assert.Contains($"the backup was written with master key {Id(Old)}", wrongEscrow.Refusal);

        Assert.NotNull(RestoreKeys.Decide(Server, Id(Old), Old, null, keepKey: true).Refusal);
    }

    [Fact]
    public void KeepKeyRestoresAnywayAndSaysTheStoredSecretsStayUnreadable()
    {
        var plan = RestoreKeys.Decide(Server, Id(Old), null, null, keepKey: true);
        Assert.Null(plan.Refusal);
        Assert.Null(plan.Adopt);
        Assert.Contains($"master key {Id(Old)}", plan.Warning);
        Assert.Contains("entered again", plan.Warning);
        Assert.Null(RestoreKeys.Decide(Server, Id(Server), null, null, keepKey: true).Warning);
    }

    [Fact]
    public void ABackupThatNamesNoKeyNeedsTheEscrowOrKeepKey()
    {
        // a dump without its .json, or a nightly backup of an earlier version
        var refused = RestoreKeys.Decide(Server, null, null, null, false);
        Assert.Contains("does not name the master key", refused.Refusal);
        Assert.Equal(Old, RestoreKeys.Decide(Server, null, Old, null, false).Adopt);
        var kept = RestoreKeys.Decide(Server, null, null, null, keepKey: true);
        Assert.Null(kept.Refusal);
        Assert.NotNull(kept.Warning);
    }

    [Fact]
    public void ABackupOfAnEarlierVersionWithTheKeyInItsRaval_jsonStillAdoptsIt()
    {
        Assert.Equal(Old, RestoreKeys.Decide(Server, null, null, legacyKey: Old, false).Adopt);
        Assert.Null(RestoreKeys.Decide(Server, null, null, legacyKey: Server, false).Adopt);
        Assert.Null(RestoreKeys.Decide(Server, null, null, legacyKey: Server, false).Refusal);
        Assert.Null(RestoreKeys.Decide(Server, null, null, legacyKey: Old, keepKey: true).Adopt);
    }

    [Fact]
    public void TheManifestIsTheBackupFoldersOrTheOneBesideANightlyDump()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-manifest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var dump = Path.Combine(dir, "raval-14050910-020000.dump");
            File.WriteAllText(dump, "dump");
            Assert.Null(Backups.ReadManifest(dir, dump));
            // a .json beside the dump that is not its manifest (another dump's, or a raval.json) is not read
            File.WriteAllText(Path.ChangeExtension(dump, ".json"), new JsonObject { ["file"] = "other.dump", ["keyId"] = "x" }.ToJsonString());
            Assert.Null(Backups.ReadManifest(dir, dump));
            File.WriteAllText(Path.ChangeExtension(dump, ".json"), new JsonObject { ["file"] = Path.GetFileName(dump), ["keyId"] = Id(Old) }.ToJsonString());
            Assert.Equal(Id(Old), Backups.ReadManifest(dir, dump)!["keyId"]!.GetValue<string>());
            // a `raval backup` folder: its manifest.json
            File.WriteAllText(Path.Combine(dir, Backups.ManifestFile), new JsonObject { ["keyId"] = Id(Server) }.ToJsonString());
            Assert.Equal(Id(Server), Backups.ReadManifest(dir, dump)!["keyId"]!.GetValue<string>());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void ACopyOfRaval_jsonInABackupLeavesItsSecretsOut()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-config-copy-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var from = Path.Combine(dir, "raval.json");
            File.WriteAllText(from, """
                {
                  // a hand-edited file
                  "server": { "hostName": "raval.bank.local", "httpsPort": 443, "certificatePassword": "v1:cert" },
                  "db": { "database": "raval", "password": "app-pass", "AdminPassword": "v1:admin", "adminUsername": "postgres" },
                  "security": { "masterKey": "c2VjcmV0LWtleQ==", "SetupToken": "first-run", "windowsAuth": true },
                  "custom": { "kept": 1 },
                }
                """);
            var to = Path.Combine(dir, "copy.json");
            Backups.CopyConfigWithoutSecrets(from, to);
            var copy = File.ReadAllText(to);
            foreach (var secret in new[] { "v1:cert", "app-pass", "v1:admin", "c2VjcmV0LWtleQ==", "first-run" }) Assert.DoesNotContain(secret, copy);
            var json = JsonNode.Parse(copy)!;
            Assert.Equal("raval.bank.local", json["server"]!["hostName"]!.GetValue<string>());
            Assert.Equal("postgres", json["db"]!["adminUsername"]!.GetValue<string>());
            Assert.True(json["security"]!["windowsAuth"]!.GetValue<bool>());
            Assert.Equal(1, json["custom"]!["kept"]!.GetValue<int>());
        }
        finally { Directory.Delete(dir, true); }
    }
}
