using System.Text.Json.Nodes;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Security;

namespace Raval.Tests.Packaging;

public class ConfigMergeTests
{
    private static readonly InstallNames Names = new();
    private int _counter;

    private string NewPassword() => $"generated-password-{++_counter:D2}-xxxxxxxxxxxx";

    private static ConfigInputs Inputs(string dataDir, int https = 443, int http = 80, int pg = 5432, string host = "raval.bank.local") => new()
    {
        DataDir = dataDir,
        HostName = host,
        HttpsPort = https,
        HttpPort = http,
        PgPort = pg,
        PgBinDir = Path.Combine("C:", "Program Files", "Raval", "pgsql", "bin"),
        PgDataDir = Path.Combine(dataDir, "db"),
        LlamaDir = Path.Combine("C:", "Program Files", "Raval", "llama"),
        DbHost = "127.0.0.1",
    };

    [Fact]
    public void First_install_generates_every_secret()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-cfg-" + Guid.NewGuid().ToString("N"));
        var o = ConfigMerge.Apply(null, Inputs(dir), Names, NewPassword, SecretProtector.NewKey);
        ConfigMerge.EnsureAdmin(o, Names, NewPassword);
        Assert.Equal(32, Convert.FromBase64String(o.Security.MasterKey!).Length);
        Assert.Equal("generated-password-01-xxxxxxxxxxxx", o.Db.Password);
        Assert.Equal("raval_app", o.Db.Username);
        Assert.Equal("raval", o.Db.Database);
        Assert.Equal("raval_admin", o.Db.AdminUsername);
        Assert.StartsWith("v1:", o.Db.AdminPassword);
        Assert.Equal("generated-password-02-xxxxxxxxxxxx", ConfigMerge.Reveal(o, o.Db.AdminPassword));
        Assert.Equal((443, 80, 5432), (o.Server.HttpsPort, o.Server.HttpPort, o.Db.Port));
        Assert.Equal("raval.bank.local", o.Server.HostName);
        Assert.Equal(Path.Combine(dir, "raval.json"), o.ConfigFile);
    }

    [Fact]
    public void Upgrade_keeps_secrets_and_settings()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-cfg-" + Guid.NewGuid().ToString("N"));
        var first = ConfigMerge.Apply(null, Inputs(dir), Names, NewPassword, SecretProtector.NewKey);
        ConfigMerge.EnsureAdmin(first, Names, NewPassword);
        first.Resources.Profile = "large";
        first.Ai.Runtime = "off";
        first.Security.WindowsAuth = false;
        var again = ConfigMerge.Apply(first, Inputs(dir, https: 8443, http: 0, pg: 5433) with { Profile = null, Ai = null }, Names, NewPassword, SecretProtector.NewKey);
        ConfigMerge.EnsureAdmin(again, Names, NewPassword);
        Assert.Equal(first.Security.MasterKey, again.Security.MasterKey);
        Assert.Equal(first.Db.Password, again.Db.Password);
        Assert.Equal(first.Db.AdminPassword, again.Db.AdminPassword);
        Assert.Equal("large", again.Resources.Profile);
        Assert.Equal("off", again.Ai.Runtime);
        Assert.False(again.Security.WindowsAuth);
        Assert.Equal((8443, 0, 5433), (again.Server.HttpsPort, again.Server.HttpPort, again.Db.Port));
        // the earlier object is untouched
        Assert.Equal(443, first.Server.HttpsPort);
        var changed = ConfigMerge.Apply(first, Inputs(dir) with { Profile = "laptop", Ai = "auto" }, Names, NewPassword, SecretProtector.NewKey);
        Assert.Equal(("laptop", "auto"), (changed.Resources.Profile, changed.Ai.Runtime));
    }

    [Fact]
    public void Unknown_keys_survive_and_cleared_keys_go()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-cfg-" + Guid.NewGuid().ToString("N"));
        var o = ConfigMerge.Apply(null, Inputs(dir), Names, NewPassword, SecretProtector.NewKey);
        o.Security.SetupToken = "token-for-the-first-run";
        var previous = ConfigMerge.ToJson(o, null);
        previous["futureSection"] = new JsonObject { ["enabled"] = true };
        ((JsonObject)previous["server"]!)["futureKey"] = "kept";
        previous["blobsDir"] = "/written/by/an/older/version";
        o.Security.SetupToken = null;
        var merged = ConfigMerge.ToJson(o, previous);
        Assert.True(merged["futureSection"]!["enabled"]!.GetValue<bool>());
        Assert.Equal("kept", merged["server"]!["futureKey"]!.GetValue<string>());
        Assert.False(((JsonObject)merged["security"]!).ContainsKey("setupToken"));
        Assert.False(merged.AsObject().ContainsKey("blobsDir"));
        Assert.False(merged.AsObject().ContainsKey("modelsDir"));
        Assert.Equal(443, merged["server"]!["httpsPort"]!.GetValue<int>());
    }

    [Fact]
    public void Written_file_reads_back_without_environment_overrides()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-cfg-" + Guid.NewGuid().ToString("N"));
        try
        {
            var o = ConfigMerge.Apply(null, Inputs(dir), Names, NewPassword, SecretProtector.NewKey);
            ConfigMerge.Write(o, null);
            var (back, raw) = ConfigMerge.ReadExisting(o.ConfigFile);
            Assert.NotNull(raw);
            Assert.Equal(o.Security.MasterKey, back!.Security.MasterKey);
            Assert.Equal(o.Db.PgDataDir, back.Db.PgDataDir);
            Assert.Equal(o.Ai.LlamaDir, back.Ai.LlamaDir);
            // the server reads the same file
            var loaded = RavalConfig.Load(dir);
            Assert.Equal(o.Db.Password, loaded.Db.Password);
            Assert.Equal(dir, loaded.DataDir);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void A_damaged_file_is_never_overwritten()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "raval.json");
            File.WriteAllText(file, "{ \"security\": { \"masterKey\": ");
            var e = Assert.Throws<SetupException>(() => ConfigMerge.ReadExisting(file));
            Assert.Contains("master key", e.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Reveal_reads_plain_and_protected_values()
    {
        var o = new RavalOptions { Security = { MasterKey = SecretProtector.NewKey() } };
        var p = new SecretProtector(o);
        Assert.Equal("plain", ConfigMerge.Reveal(o, "plain"));
        Assert.Equal("secret value", ConfigMerge.Reveal(o, p.Protect("secret value")));
        Assert.Null(ConfigMerge.Reveal(o, null));
        var other = new RavalOptions { Security = { MasterKey = SecretProtector.NewKey() } };
        Assert.Throws<SetupException>(() => ConfigMerge.Reveal(other, p.Protect("x")));
    }

    [Fact]
    public void The_database_cluster_moves_with_a_moved_data_folder()
    {
        var root = Path.GetTempPath();
        var oldData = Path.Combine(root, "D-RavalData");
        var newData = Path.Combine(root, "E-RavalData");
        // a first installation: <data>\db
        Assert.Equal(Path.Combine(newData, "db"), ConfigMerge.ClusterDir(null, null, newData));
        // an upgrade in place keeps it
        Assert.Equal(Path.Combine(oldData, "db"), ConfigMerge.ClusterDir(Path.Combine(oldData, "db"), oldData, oldData));
        // the same data folder at another path (moved, copied, a SAN volume under another drive letter): raval.json's
        // absolute cluster path follows it instead of pointing at the old place (where setup ran initdb for an empty
        // database, or kept serving the old copy)
        Assert.Equal(Path.Combine(newData, "db"), ConfigMerge.ClusterDir(Path.Combine(oldData, "db"), oldData, newData));
        Assert.Equal(Path.Combine(newData, "pg", "17"), ConfigMerge.ClusterDir(Path.Combine(oldData, "pg", "17"), oldData, newData));
        // a cluster raval.json places outside the data folder stays where it is
        var elsewhere = Path.Combine(root, "F-pgdata");
        Assert.Equal(elsewhere, ConfigMerge.ClusterDir(elsewhere, oldData, newData));
        Assert.Equal(elsewhere, ConfigMerge.ClusterDir(elsewhere, null, newData));
        Assert.Equal(Path.Combine(root, "D-RavalData-db"), ConfigMerge.ClusterDir(Path.Combine(root, "D-RavalData-db"), oldData, newData));

        Assert.True(ConfigMerge.IsInside(Path.Combine(newData, "db"), newData));
        Assert.False(ConfigMerge.IsInside(newData, newData));
        Assert.False(ConfigMerge.IsInside(elsewhere, newData));
        Assert.False(ConfigMerge.IsInside(newData + "-db", newData));
    }

    [Fact]
    public void An_existing_installations_missing_cluster_is_never_replaced_by_an_empty_one()
    {
        var root = Path.GetTempPath();
        var oldData = Path.Combine(root, "D-RavalData");
        var newData = Path.Combine(root, "E-RavalData");
        // there: nothing to say
        Assert.Null(ConfigMerge.MissingClusterProblem(oldData, newData, Path.Combine(newData, "db"), clusterExists: true));
        // the same folder, <data>\db missing: an earlier setup stopped before initdb - it may go on
        Assert.Null(ConfigMerge.MissingClusterProblem(newData, newData, Path.Combine(newData, "db"), clusterExists: false));
        // the data folder came from elsewhere without its cluster: stop (an empty database would replace the bank's)
        Assert.Contains($"was written for the data folder {oldData}", ConfigMerge.MissingClusterProblem(oldData, newData, Path.Combine(newData, "db"), clusterExists: false));
        // a cluster placed outside the data folder that is gone (a volume not mounted): stop
        Assert.Contains("PG_VERSION is missing", ConfigMerge.MissingClusterProblem(newData, newData, Path.Combine(root, "F-pgdata"), clusterExists: false));
    }

    [Fact]
    public void The_installer_is_told_the_installation_values()
    {
        // HKLM\SOFTWARE\Raval: the installer's wizard shows these on an upgrade (and passes only what is changed there)
        var dir = Path.Combine(Path.GetTempPath(), "raval-cfg-" + Guid.NewGuid().ToString("N"));
        var o = ConfigMerge.Apply(null, Inputs(dir, https: 8443, http: 0, pg: 5433), Names, NewPassword, SecretProtector.NewKey);
        var v = ConfigMerge.InstallerValues(o);
        Assert.Equal("raval.bank.local", v["Host"]);
        Assert.Equal(("8443", "0", "5433"), (v["HttpsPort"], v["HttpPort"], v["PgPort"]));
        Assert.Equal("auto", v["AiProfile"]);
        // the installer's four choices: auto, laptop, server (a sized tier) and off (whatever the tier)
        string Profile(string profile, string ai) => ConfigMerge.InstallerValues(ConfigMerge.Apply(o, Inputs(dir) with { Profile = profile, Ai = ai }, Names, NewPassword, SecretProtector.NewKey))["AiProfile"];
        Assert.Equal("laptop", Profile("laptop", "auto"));
        Assert.Equal("server", Profile("large", "auto"));
        Assert.Equal("server", Profile("server", "auto"));
        Assert.Equal("off", Profile("laptop", "off"));
        Assert.Equal("auto", Profile("auto", "auto"));
    }

    [Fact]
    public void Dev_values_win_and_existing_paths_are_kept()
    {
        var dir = Path.Combine(Path.GetTempPath(), "raval-cfg-" + Guid.NewGuid().ToString("N"));
        var existing = ConfigMerge.Apply(null, Inputs(dir), Names, NewPassword, SecretProtector.NewKey);
        existing.Db.PgDataDir = @"E:\pgdata";
        var dev = ConfigMerge.Apply(existing, Inputs(dir) with { PgDataDir = null, DbName = "raval_dev", DbUser = "raval", DbPassword = "raval", AdminUser = "postgres", AdminPassword = "su-password" },
            Names, NewPassword, SecretProtector.NewKey);
        Assert.Equal(@"E:\pgdata", dev.Db.PgDataDir);
        Assert.Equal(("raval_dev", "raval", "raval"), (dev.Db.Database, dev.Db.Username, dev.Db.Password));
        Assert.Equal("postgres", dev.Db.AdminUsername);
        Assert.Equal("su-password", ConfigMerge.Reveal(dev, dev.Db.AdminPassword));
    }
}
