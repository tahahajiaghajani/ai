using System.Text.Json.Nodes;

namespace Raval.App.Install;

/// <summary>
/// The Windows-facing names of an installation (services, folders, firewall rule, database roles). The defaults
/// mirror packaging/edition.json (tests/Raval.Tests/Packaging/EditionTests.cs keeps them equal); the installer copies
/// edition.json next to raval.exe, and that copy wins when present.
/// </summary>
internal sealed class InstallNames
{
    public string Product { get; init; } = "Raval";
    public string ProductFa { get; init; } = "روال";
    public string AppService { get; init; } = AppInfo.ServiceName;
    public string AppServiceDisplayName { get; init; } = "Raval Application Server";
    public string AppServiceDescription { get; init; } = "Raval (process, form, document and AI platform): web server, API and background jobs. Depends on RavalDB.";
    public string DbService { get; init; } = AppInfo.DbServiceName;
    public string DbServiceDisplayName { get; init; } = "Raval Database (PostgreSQL 17)";
    public string DbServiceDescription { get; init; } = "PostgreSQL 17 + pgvector of Raval. Listens on 127.0.0.1 only.";
    public string InstallDir { get; init; } = @"C:\Program Files\Raval";
    public string DataDir { get; init; } = @"C:\ProgramData\Raval";
    public string ConfigFile { get; init; } = "raval.json";
    public string DataMarker { get; init; } = ".raval-data";
    public string RegistryKey { get; init; } = @"SOFTWARE\Raval";
    public string StartMenuShortcut { get; init; } = "Raval.url";
    public string FirewallRule { get; init; } = "Raval web server";
    public string DbName { get; init; } = "raval";
    public string AppRole { get; init; } = "raval_app";
    public string Superuser { get; init; } = "raval_admin";
    public int DbPort { get; init; } = 5432;
    public IReadOnlyList<string> Extensions { get; init; } = ["vector", "pg_trgm", "citext", "pgcrypto", "pg_stat_statements"];
    public string PgsqlFolder { get; init; } = "pgsql";
    public string LlamaFolder { get; init; } = "llama";
    public string WebFolder { get; init; } = "wwwroot";
    public string LicensesFolder { get; init; } = "licenses";
    public IReadOnlyList<string> DataFolders { get; init; } = ["db", "blobs", "backups", "logs", "tls", "models", "tmp", "keys"];

    private static readonly Lazy<InstallNames> Loaded = new(() =>
    {
        try
        {
            var file = Path.Combine(AppContext.BaseDirectory, "edition.json");
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject o) return FromJson(o);
        }
        catch { /* a damaged copy never blocks the tools: the built-in names are the same */ }
        return new InstallNames();
    });

    /// <summary>The names of this installation: edition.json next to raval.exe, else the built-in defaults.</summary>
    public static InstallNames Current => Loaded.Value;

    public static InstallNames FromJson(JsonObject e)
    {
        var d = new InstallNames();
        string S(JsonNode? n, string fallback) => n is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : fallback;
        int I(JsonNode? n, int fallback) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : fallback;
        IReadOnlyList<string> L(JsonNode? n, IReadOnlyList<string> fallback) =>
            n is JsonArray a && a.Count > 0 ? a.Select(x => x?.GetValue<string>() ?? "").Where(x => x.Length > 0).ToList() : fallback;
        var app = e["services"]?["app"];
        var db = e["services"]?["db"];
        var database = e["database"];
        var folders = e["folders"];
        return new InstallNames
        {
            Product = S(e["product"], d.Product),
            ProductFa = S(e["productFa"], d.ProductFa),
            AppService = S(app?["name"], d.AppService),
            AppServiceDisplayName = S(app?["displayName"], d.AppServiceDisplayName),
            AppServiceDescription = S(app?["description"], d.AppServiceDescription),
            DbService = S(db?["name"], d.DbService),
            DbServiceDisplayName = S(db?["displayName"], d.DbServiceDisplayName),
            DbServiceDescription = S(db?["description"], d.DbServiceDescription),
            InstallDir = S(e["installDir"], d.InstallDir),
            DataDir = S(e["dataDir"], d.DataDir),
            ConfigFile = S(e["configFile"], d.ConfigFile),
            DataMarker = S(e["dataMarker"], d.DataMarker),
            RegistryKey = S(e["registryKey"], d.RegistryKey),
            StartMenuShortcut = S(e["startMenuShortcut"], d.StartMenuShortcut),
            FirewallRule = S(e["firewallRule"], d.FirewallRule),
            DbName = S(database?["name"], d.DbName),
            AppRole = S(database?["appRole"], d.AppRole),
            Superuser = S(database?["superuser"], d.Superuser),
            DbPort = I(database?["port"], d.DbPort),
            Extensions = L(database?["extensions"], d.Extensions),
            PgsqlFolder = S(folders?["pgsql"], d.PgsqlFolder),
            LlamaFolder = S(folders?["llama"], d.LlamaFolder),
            WebFolder = S(folders?["web"], d.WebFolder),
            LicensesFolder = S(folders?["licenses"], d.LicensesFolder),
            DataFolders = L(e["dataFolders"], d.DataFolders),
        };
    }
}
