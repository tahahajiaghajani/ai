using System.Text.Json;
using System.Text.Json.Serialization;

namespace Raval.App;

/// <summary>
/// Machine configuration: raval.json in the data directory (C:\ProgramData\Raval on Windows), written by
/// `raval setup`. Runtime-editable settings live in the database (core.settings) instead.
/// Every value can be overridden with an environment variable RAVAL_{SECTION}__{KEY} (e.g. RAVAL_DB__HOST).
/// </summary>
public sealed class RavalOptions
{
    public string DataDir { get; set; } = "";
    public ServerOptions Server { get; set; } = new();
    public DbOptions Db { get; set; } = new();
    public SecurityOptions Security { get; set; } = new();
    public AiRuntimeOptions Ai { get; set; } = new();
    public PathsOptions Paths { get; set; } = new();
    public ResourceOptions Resources { get; set; } = new();
    public StorageOptions Storage { get; set; } = new();
    public OutboundOptions Outbound { get; set; } = new();
    /// <summary>The web edition (a container on Vercel, the database at Supabase): from the environment only, never in
    /// raval.json (<see cref="Raval.App.Web.WebEdition"/>, docs/spec/WEB.md).</summary>
    [JsonIgnore] public WebOptions Web { get; set; } = new();

    [JsonIgnore] public string ConfigFile { get; set; } = "";

    [JsonIgnore] public string BlobsDir => Resolve(Paths.Blobs, "blobs");
    [JsonIgnore] public string BackupsDir => Resolve(Paths.Backups, "backups");
    [JsonIgnore] public string LogsDir => Resolve(Paths.Logs, "logs");
    [JsonIgnore] public string ModelsDir => Resolve(Paths.Models, "models");
    [JsonIgnore] public string TempDir => Resolve(Paths.Temp, "tmp");

    private string Resolve(string? configured, string fallback) =>
        string.IsNullOrWhiteSpace(configured) ? Path.Combine(DataDir, fallback) : configured!;
}

public sealed class ServerOptions
{
    public string HostName { get; set; } = "localhost";
    /// <summary>HTTPS port; 0 disables HTTPS (development only).</summary>
    public int HttpsPort { get; set; } = 0;
    /// <summary>HTTP port; with HTTPS on, it only redirects. 0 disables HTTP.</summary>
    public int HttpPort { get; set; } = 5080;
    public string? CertificatePath { get; set; }
    /// <summary>Encrypted with the machine key (SecretProtector) when written by setup.</summary>
    public string? CertificatePassword { get; set; }
    public bool ListenAnyIp { get; set; } = true;
    public long MaxUploadBytes { get; set; } = 200L * 1024 * 1024;
    /// <summary>Path of the web app (index.html + assets); default: wwwroot next to the executable.</summary>
    public string? WebRoot { get; set; }
    /// <summary>Reverse proxies or load balancers in front of Raval (IP addresses or CIDR ranges, e.g. "10.0.0.5",
    /// "10.20.0.0/16"): only a request from one of these has its X-Forwarded-For taken as the client's address (sign-in
    /// limits, IP allow list, sessions, audit). A chain (a load balancer in front of a reverse proxy) lists every hop: the
    /// header is read from the right and the client is the first address that is not listed. List the proxies only, never
    /// the ranges people's machines are in. Empty: the TCP peer is the client.</summary>
    public List<string> TrustedProxies { get; set; } = [];
    /// <summary>Sign-ins allowed per client address and minute (two-step codes have the same budget of their own); a
    /// branch behind one NAT address signs in through it at 8 o'clock. Accounts are protected by the lockout.</summary>
    public int LoginsPerAddressPerMinute { get; set; } = 60;
}

public sealed class DbOptions
{
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 5432;
    public string Database { get; set; } = "raval";
    public string Username { get; set; } = "raval_app";
    public string? Password { get; set; }
    /// <summary>0 = from the hardware profile.</summary>
    public int MaxPoolSize { get; set; } = 0;
    public string? PgBinDir { get; set; }
    public string? PgDataDir { get; set; }
    public string? AdminUsername { get; set; }
    /// <summary>PostgreSQL superuser password written by setup, encrypted with the master key ("v1:…").</summary>
    public string? AdminPassword { get; set; }

    /// <summary>TLS of the database's connections, as libpq names it (disable, prefer, require, verify-full); null: as Npgsql
    /// does by itself. The web edition's only (DATABASE_URL's sslmode, else require).</summary>
    [JsonIgnore] public string? SslMode { get; set; }
    /// <summary>The address is a transaction pooler's (Supabase's, port 6543): a connection there is a session for one
    /// transaction only, so nothing may be set on it for longer (<see cref="Raval.Core.Data.Db"/>).</summary>
    [JsonIgnore] public bool Pooled { get; set; }
    /// <summary>Beside a transaction pooler, the address that gives whole sessions (the pooler's session mode), for what
    /// needs one: migrations and index builds.</summary>
    [JsonIgnore] public string? SessionHost { get; set; }
    [JsonIgnore] public int SessionPort { get; set; }

    /// <summary>The address whose connections are sessions of the database's: for what sets something on its connection and
    /// counts on it, such as pg_dump (its empty search_path would stay with whoever gets a transaction pooler's session next).</summary>
    public (string Host, int Port) SessionAddress() => Pooled ? (SessionHost ?? Host, SessionPort > 0 ? SessionPort : Port) : (Host, Port);
}

/// <summary>What the web edition takes from the environment (<see cref="Raval.App.Web.WebEdition"/>).</summary>
public sealed class WebOptions
{
    /// <summary>The server runs as the web edition.</summary>
    public bool Enabled { get; set; }
    /// <summary>What the calls of the timer carry (Authorization: Bearer …; CRON_SECRET).</summary>
    public string? CronSecret { get; set; }
    /// <summary>What is missing or wrong in the environment: while there is anything here the server answers every request
    /// with this list, for whoever is setting it up (the names of the variables, never their values).</summary>
    public List<WebProblem> Problems { get; } = [];
}

/// <param name="Variable">the environment variable</param>
/// <param name="Message">what to do, in Persian</param>
public sealed record WebProblem(string Variable, string Message);

public sealed class SecurityOptions
{
    /// <summary>Base64 256-bit key protecting secrets stored in the database. Created by setup.</summary>
    public string? MasterKey { get; set; }
    /// <summary>One-time bootstrap token for the first-run page (deleted after the first admin is created).</summary>
    public string? SetupToken { get; set; }
    /// <summary>Kerberos/NTLM endpoint for Windows single sign-on (/api/auth/sso). Needs Kestrel (off in tests).</summary>
    public bool WindowsAuth { get; set; } = true;
}

public sealed class AiRuntimeOptions
{
    /// <summary>auto | off. With auto the bundled llama.cpp runtime is started for the configured local models.</summary>
    public string Runtime { get; set; } = "auto";
    /// <summary>Folder holding llama.cpp builds: {cpu,vulkan,cuda}/llama-server(.exe).</summary>
    public string? LlamaDir { get; set; }
    public int BasePort { get; set; } = 18080;
}

public sealed class PathsOptions
{
    public string? Blobs { get; set; }
    public string? Backups { get; set; }
    public string? Logs { get; set; }
    public string? Models { get; set; }
    public string? Temp { get; set; }
}

/// <summary>Where the calls to the hosts the database names may go besides other machines (<c>OutboundGuard</c>).</summary>
public sealed class OutboundOptions
{
    /// <summary>
    /// Addresses of this server or link-local ones (loopback, 169.254.x.x, fe80::…) that the hosts the settings and rows of
    /// the database name — process connections and connectors, webhooks, AI endpoints, the SMS gateway, SMTP, the
    /// directory — may still reach: each an address, or an address and port ("127.0.0.1:25", "[::1]:11434"). A relay or a
    /// model server on this machine is the operator's to open here, never a value of the database's, which a restored file
    /// or an administrator in the browser writes. Empty: none (the bundled AI runtime is the server's own and needs none).
    /// </summary>
    public List<string> AllowLocal { get; set; } = [];
}

/// <summary>The attachment store's machine configuration.</summary>
public sealed class StorageOptions
{
    /// <summary>
    /// The bank's antivirus command line, run on every upload as the service's account (<c>BlobStore</c>): {file} is replaced
    /// with the uploaded file, exit code 0 is clean; e.g. "C:\Program Files\Windows Defender\MpCmdRun.exe" -Scan -ScanType 3
    /// -File {file} -DisableRemediation. Machine configuration of each server, never a setting of the database: the program
    /// the service runs is chosen by whoever configures this machine — this file, or a system administrator on the
    /// Operations page, which writes it here (<c>AntivirusConfig</c>) — and never by what the database holds, which a
    /// restored package or the application's own account writes.
    /// </summary>
    public string? AntivirusCommand { get; set; }
}

public sealed class ResourceOptions
{
    /// <summary>auto (from the hardware; a laptop gets the laptop tier) | server (from memory and processors only) |
    /// laptop | small | medium | large | xlarge. Changed by `raval setup --profile` or on the Operations page.</summary>
    public string Profile { get; set; } = "auto";
    /// <summary>Memory load (percent of physical RAM in use) at which background work is throttled.</summary>
    public int MemoryHighPercent { get; set; } = 85;
    /// <summary>Memory load at which only interactive work is admitted.</summary>
    public int MemoryCriticalPercent { get; set; } = 93;
}

public static class RavalConfig
{
    public static readonly JsonSerializerOptions FileJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string DefaultDataDir()
    {
        var env = Environment.GetEnvironmentVariable("RAVAL_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return env;
        if (OperatingSystem.IsWindows())
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Raval");
        return Path.Combine(Directory.GetCurrentDirectory(), "data");
    }

    public static RavalOptions Load(string? dataDir = null)
    {
        dataDir ??= DefaultDataDir();
        var file = Path.Combine(dataDir, "raval.json");
        RavalOptions o = File.Exists(file)
            ? JsonSerializer.Deserialize<RavalOptions>(File.ReadAllText(file), FileJson) ?? new()
            : new();
        o.DataDir = string.IsNullOrWhiteSpace(o.DataDir) ? dataDir : o.DataDir;
        o.ConfigFile = file;
        ApplyEnvironment(o);
        Raval.App.Web.WebEdition.Apply(o, Environment.GetEnvironmentVariable);
        return o;
    }

    public static void Save(RavalOptions o)
    {
        // it comes from the environment, its secrets included, and the disk is a container's
        if (o.Web.Enabled) throw new InvalidOperationException("the web edition keeps no configuration file");
        Directory.CreateDirectory(o.DataDir);
        var tmp = o.ConfigFile + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(o, FileJson));
        File.Move(tmp, o.ConfigFile, overwrite: true);
    }

    /// <summary>RAVAL_DB__HOST=... style overrides (also used by tests and the Linux dev setup).</summary>
    private static void ApplyEnvironment(RavalOptions o)
    {
        string? E(string k) => Environment.GetEnvironmentVariable("RAVAL_" + k);
        if (E("DB__HOST") is { } h) o.Db.Host = h;
        if (int.TryParse(E("DB__PORT"), out var p)) o.Db.Port = p;
        if (E("DB__DATABASE") is { } d) o.Db.Database = d;
        if (E("DB__USERNAME") is { } u) o.Db.Username = u;
        if (E("DB__PASSWORD") is { } pw) o.Db.Password = pw;
        if (int.TryParse(E("SERVER__HTTPPORT"), out var hp)) o.Server.HttpPort = hp;
        if (int.TryParse(E("SERVER__HTTPSPORT"), out var sp)) o.Server.HttpsPort = sp;
        if (E("SERVER__WEBROOT") is { } wr) o.Server.WebRoot = wr;
        if (E("SECURITY__MASTERKEY") is { } mk) o.Security.MasterKey = mk;
        if (E("AI__RUNTIME") is { } ar) o.Ai.Runtime = ar;
        if (E("AI__LLAMADIR") is { } ld) o.Ai.LlamaDir = ld;
        if (E("PATHS__MODELS") is { } md) o.Paths.Models = md;
        if (E("RESOURCES__PROFILE") is { } rp) o.Resources.Profile = rp;
    }
}
