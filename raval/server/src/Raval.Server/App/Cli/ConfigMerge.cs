using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Raval.Core.Security;

namespace Raval.App.Install;

/// <summary>What `raval setup` decided for this run (ports, host, paths); null means "keep what raval.json has".</summary>
internal sealed record ConfigInputs
{
    public required string DataDir { get; init; }
    public required string HostName { get; init; }
    public required int HttpsPort { get; init; }
    public required int HttpPort { get; init; }
    public required int PgPort { get; init; }
    public string? Profile { get; init; }
    public string? Ai { get; init; }
    public string? PgBinDir { get; init; }
    public string? PgDataDir { get; init; }
    public string? LlamaDir { get; init; }
    public string? DbHost { get; init; }
    public string? DbName { get; init; }
    public string? DbUser { get; init; }
    public string? DbPassword { get; init; }
    public string? AdminUser { get; init; }
    public string? AdminPassword { get; init; }
}

/// <summary>
/// raval.json on a first install and on upgrades: values of the existing file are kept (master key, passwords,
/// ports, host name, paths, profile) unless this run decides otherwise, missing secrets are generated, and keys this
/// version does not know are preserved when the file is written.
/// </summary>
internal static class ConfigMerge
{
    // nulls are written so that the merge removes cleared keys; computed properties (blobsDir, logsDir, …) are not settings
    private static readonly JsonSerializerOptions WithNulls = new(RavalConfig.FileJson) { DefaultIgnoreCondition = JsonIgnoreCondition.Never, IgnoreReadOnlyProperties = true };

    /// <summary>Keys of computed (get-only) properties an earlier writer may have put into raval.json.</summary>
    private static readonly string[] Computed = typeof(RavalOptions).GetProperties()
        .Where(p => p.CanRead && !p.CanWrite)
        .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))
        .ToArray();

    /// <summary>The existing raval.json exactly as written (no RAVAL_* environment overrides), or nulls.</summary>
    public static (RavalOptions? Options, JsonObject? Raw) ReadExisting(string configFile)
    {
        if (!File.Exists(configFile)) return (null, null);
        var text = File.ReadAllText(configFile);
        try
        {
            var raw = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                      ?? throw new JsonException("not a JSON object");
            var options = JsonSerializer.Deserialize<RavalOptions>(text, RavalConfig.FileJson) ?? throw new JsonException("empty");
            options.ConfigFile = configFile;
            return (options, raw);
        }
        catch (JsonException e)
        {
            throw new SetupException($"{configFile} is not valid JSON ({e.Message}). It holds the master key and passwords: repair it, or move it away to start a new installation.");
        }
    }

    /// <summary>The configuration of this run: <paramref name="existing"/> (null on a first install) with the decisions
    /// of <paramref name="input"/> applied and every missing secret generated.</summary>
    public static RavalOptions Apply(RavalOptions? existing, ConfigInputs input, InstallNames names, Func<string> newPassword, Func<string> newKey)
    {
        var o = existing is null ? new RavalOptions() : Clone(existing);
        var fresh = existing is null;
        o.DataDir = input.DataDir;
        o.ConfigFile = Path.Combine(input.DataDir, names.ConfigFile);
        o.Server.HostName = input.HostName;
        o.Server.HttpsPort = input.HttpsPort;
        o.Server.HttpPort = input.HttpPort;

        o.Db.Host = input.DbHost ?? (fresh || string.IsNullOrWhiteSpace(o.Db.Host) ? "127.0.0.1" : o.Db.Host);
        o.Db.Port = input.PgPort;
        o.Db.Database = input.DbName ?? (fresh || string.IsNullOrWhiteSpace(o.Db.Database) ? names.DbName : o.Db.Database);
        o.Db.Username = input.DbUser ?? (fresh || string.IsNullOrWhiteSpace(o.Db.Username) ? names.AppRole : o.Db.Username);
        if (input.DbPassword is not null) o.Db.Password = input.DbPassword;
        else if (string.IsNullOrEmpty(o.Db.Password)) o.Db.Password = newPassword();
        if (input.PgBinDir is not null) o.Db.PgBinDir = input.PgBinDir;
        if (input.PgDataDir is not null) o.Db.PgDataDir = input.PgDataDir;

        if (string.IsNullOrWhiteSpace(o.Security.MasterKey)) o.Security.MasterKey = newKey();
        var protector = new SecretProtector(o);
        if (input.AdminUser is not null) o.Db.AdminUsername = input.AdminUser;
        if (input.AdminPassword is not null) o.Db.AdminPassword = protector.Protect(input.AdminPassword);

        if (input.Profile is not null) o.Resources.Profile = input.Profile;
        if (input.Ai is not null) o.Ai.Runtime = input.Ai;
        if (input.LlamaDir is not null) o.Ai.LlamaDir = input.LlamaDir;
        return o;
    }

    /// <summary>
    /// The PostgreSQL cluster of this run (Windows): &lt;data&gt;\db on a first installation; on an upgrade the folder
    /// raval.json names (<paramref name="storedCluster"/>, an absolute path) - moved along when it lay inside the data
    /// folder raval.json was written for (<paramref name="storedDataDir"/>) and that folder is now elsewhere (copied,
    /// moved, or a volume mounted under another drive letter). A cluster placed outside the data folder stays.
    /// </summary>
    public static string ClusterDir(string? storedCluster, string? storedDataDir, string dataDir)
    {
        if (string.IsNullOrWhiteSpace(storedCluster)) return Path.Combine(dataDir, "db");
        if (string.IsNullOrWhiteSpace(storedDataDir) || !IsInside(storedCluster, storedDataDir)) return storedCluster;
        return Path.Combine(dataDir, Path.GetRelativePath(storedDataDir, storedCluster));
    }

    /// <summary>
    /// Why setup must stop instead of creating an empty cluster for an existing raval.json, or null: the cluster it
    /// names is missing although the data folder came from elsewhere (<paramref name="writtenFor"/>, raval.json's
    /// dataDir, differs) or the cluster lies outside the data folder. A missing &lt;data&gt;\db of the same folder is
    /// an earlier setup that stopped before initdb, which may go on.
    /// </summary>
    public static string? MissingClusterProblem(string? writtenFor, string dataDir, string cluster, bool clusterExists)
    {
        if (clusterExists) return null;
        var movedFrom = !string.IsNullOrWhiteSpace(writtenFor) && !InstallPaths.Normalize(writtenFor).Equals(InstallPaths.Normalize(dataDir),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? writtenFor : null;
        if (movedFrom is null && IsInside(cluster, dataDir)) return null;
        return $"{(movedFrom is null ? "" : $"was written for the data folder {movedFrom} and ")}names the database cluster {cluster}, which holds no " +
               "PostgreSQL cluster (PG_VERSION is missing): bring the cluster (or its volume) back there, or set db.pgDataDir in raval.json to the folder " +
               $"that holds it, and run setup again. To start over with an empty database, move raval.json (and its master key) out of {dataDir} first.";
    }

    /// <summary><paramref name="path"/> lies below <paramref name="folder"/> (not the folder itself; case-insensitive on Windows).</summary>
    public static bool IsInside(string path, string folder)
    {
        var relative = Path.GetRelativePath(folder, path);
        return relative != "." && !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !relative.StartsWith("../", StringComparison.Ordinal);
    }

    /// <summary>What the installer's wizard shows on the next upgrade or reinstallation (HKLM\SOFTWARE\Raval, written by
    /// every `raval setup`): host, ports and the hardware and AI profile as the wizard names it (auto, laptop, server,
    /// off). The installer passes a value back to setup only when it is changed there, so raval.json stays the truth.</summary>
    public static Dictionary<string, string> InstallerValues(RavalOptions o)
    {
        static string N(int v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var profile = o.Ai.Runtime == "off" ? "off" : o.Resources.Profile switch { "auto" => "auto", "laptop" => "laptop", _ => "server" };
        return new Dictionary<string, string>
        {
            ["Host"] = o.Server.HostName,
            ["HttpsPort"] = N(o.Server.HttpsPort),
            ["HttpPort"] = N(o.Server.HttpPort),
            ["PgPort"] = N(o.Db.Port),
            ["AiProfile"] = profile,
        };
    }

    /// <summary>The superuser of the bundled PostgreSQL: generated once (stored protected with the master key) and kept.</summary>
    public static void EnsureAdmin(RavalOptions o, InstallNames names, Func<string> newPassword)
    {
        if (string.IsNullOrWhiteSpace(o.Db.AdminUsername)) o.Db.AdminUsername = names.Superuser;
        if (string.IsNullOrEmpty(o.Db.AdminPassword)) o.Db.AdminPassword = new SecretProtector(o).Protect(newPassword());
    }

    /// <summary>A stored secret in clear: "v1:" values are decrypted with the master key, others are returned as they are.</summary>
    public static string? Reveal(RavalOptions o, string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return stored;
        if (!stored.StartsWith("v1:", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(o.Security.MasterKey)) return stored;
        try { return new SecretProtector(o).Unprotect(stored); }
        catch (Exception e) { throw new SetupException($"a secret in raval.json cannot be decrypted with its master key ({e.GetType().Name}): was security.masterKey changed?"); }
    }

    public static RavalOptions Clone(RavalOptions o)
    {
        var copy = JsonSerializer.Deserialize<RavalOptions>(JsonSerializer.Serialize(o, RavalConfig.FileJson), RavalConfig.FileJson)!;
        copy.ConfigFile = o.ConfigFile;
        copy.DataDir = o.DataDir;
        return copy;
    }

    /// <summary>The JSON to write: <paramref name="previous"/> (the file as it was, unknown keys included) updated with
    /// every value of <paramref name="o"/>; a null value removes its key.</summary>
    public static JsonObject ToJson(RavalOptions o, JsonObject? previous)
    {
        var current = (JsonObject)JsonSerializer.SerializeToNode(o, WithNulls)!;
        var result = previous is null ? new JsonObject() : (JsonObject)previous.DeepClone();
        Merge(result, current);
        foreach (var key in Computed) result.Remove(key);
        return result;
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var (key, value) in source.ToList())
        {
            if (value is null) { target.Remove(key); continue; }
            if (value is JsonObject so && target[key] is JsonObject to) { Merge(to, so); continue; }
            target[key] = value.DeepClone();
        }
    }

    /// <summary>Writes raval.json atomically (a temporary file renamed over the old one).</summary>
    public static void Write(RavalOptions o, JsonObject? previous)
    {
        var json = ToJson(o, previous).ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Directory.CreateDirectory(Path.GetDirectoryName(o.ConfigFile)!);
        var tmp = o.ConfigFile + ".tmp";
        File.WriteAllText(tmp, json + Environment.NewLine, new UTF8Encoding(false));
        File.Move(tmp, o.ConfigFile, overwrite: true);
    }
}
