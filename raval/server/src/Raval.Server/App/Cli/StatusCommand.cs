using System.Globalization;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Hosting;

namespace Raval.App.Install;

/// <summary>`raval status`: services, ports, database, application health, certificate, models, disk use and backups.
/// Exit code 0 when the installation is healthy, 1 otherwise (scripts and monitoring can use it).</summary>
internal static class StatusCommand
{
    public const string Usage = """
        raval status [--data-dir DIR] [--json]
          Services, ports, database, application health, certificate, models, disk use and the newest backup.
          Exit code 0 when everything is healthy, 1 otherwise.
        """;

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        var problems = new List<string>();
        var report = new JsonObject
        {
            ["product"] = names.Product,
            ["version"] = AppInfo.Version,
            ["dataDir"] = dataDir,
            ["config"] = o.ConfigFile,
        };
        if (!File.Exists(o.ConfigFile))
        {
            problems.Add($"{o.ConfigFile} not found (is Raval installed here? give --data-dir)");
            return Print(report, problems, Cli.Flag(args, "--json"));
        }

        // services
        var services = new JsonArray();
        var serviceMode = false;
        if (OperatingSystem.IsWindows())
        {
            foreach (var name in new[] { names.DbService, names.AppService })
            {
                var look = WinServices.Look(name);
                var status = look.Status;
                serviceMode |= !look.Missing;
                // held by `raval service stop` (or a setup that did not finish): disabled until `raval service start`
                var held = look.Missing ? null : WinServices.HeldMode(name);
                var mode = look.Missing ? null : WinServices.StartMode(name);
                services.Add(new JsonObject
                {
                    ["name"] = name,
                    ["state"] = status?.ToString() ?? (look.Missing ? "not installed" : $"unknown ({look.Reason})"),
                    ["start"] = mode is not null && held is not null ? $"{mode}, held (was {held})" : mode,
                    ["account"] = look.Missing ? null : WinServices.Account(name),
                });
                if (status is not null && status != System.ServiceProcess.ServiceControllerStatus.Running)
                    problems.Add($"service {name} is {status}" + (held is null ? "" : " and held since `raval service stop` or an unfinished setup: `raval service start` starts it"));
                else if (status is null && !look.Missing) problems.Add($"service {name}: {look.Reason}");
            }
        }
        report["services"] = services;
        report["mode"] = serviceMode ? "windows services" : OperatingSystem.IsWindows() ? "no services" : "development";
        // an upgrade `raval setup` began and has not finished: the server does not start while it has migrations to apply
        if (Raval.Core.Data.SetupPending.Exists(dataDir))
            problems.Add($"`raval setup` has not finished on this installation ({Raval.Core.Data.SetupPending.PathIn(dataDir)}): run it again; until it has " +
                         "migrated the database, the server does not start while this version has migrations to apply");

        // address and ports
        var url = o.Server.HttpsPort > 0 || o.Server.HttpPort > 0 ? SetupUrl.Base(o.Server.HostName, o.Server.HttpsPort, o.Server.HttpPort) : null;
        report["url"] = url;
        report["ports"] = new JsonObject
        {
            ["https"] = Port(o.Server.HttpsPort),
            ["http"] = Port(o.Server.HttpPort),
            ["postgresql"] = Port(o.Db.Port),
        };

        // database
        var db = new JsonObject { ["host"] = o.Db.Host, ["port"] = o.Db.Port, ["database"] = o.Db.Database, ["user"] = o.Db.Username };
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password, timeoutSeconds: 5));
            await c.OpenAsync();
            db["server"] = await c.ExecuteScalarAsync<string>("select current_setting('server_version')");
            db["sizeBytes"] = await c.ExecuteScalarAsync<long>("select pg_database_size(current_database())");
            var hasMigrations = await c.ExecuteScalarAsync<bool>("select to_regclass('core.migrations') is not null");
            db["migrations"] = hasMigrations ? await c.ExecuteScalarAsync<long>("select count(*) from core.migrations") : 0;
            var hasUsers = await c.ExecuteScalarAsync<bool>("select to_regclass('iam.users') is not null");
            db["firstRunPending"] = !hasUsers || !await c.ExecuteScalarAsync<bool>("select exists(select 1 from iam.users where deleted_at is null)");
            db["reachable"] = true;
        }
        catch (Exception e)
        {
            db["reachable"] = false;
            db["error"] = e.Message;
            problems.Add($"database not reachable: {e.Message}");
        }
        report["database"] = db;

        // application
        var health = new JsonObject();
        if (o.Server.HttpsPort > 0 || o.Server.HttpPort > 0)
        {
            var probe = SetupUrl.Local(o.Server.HttpsPort, o.Server.HttpPort) + "/api/health";
            health["url"] = probe;
            try
            {
                using var handler = new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
                using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
                using var r = await http.GetAsync(probe);
                health["status"] = (int)r.StatusCode;
                if (r.IsSuccessStatusCode) health["version"] = JsonNode.Parse(await r.Content.ReadAsStringAsync())?["version"]?.GetValue<string>();
                else problems.Add($"{probe} answered {(int)r.StatusCode}");
            }
            catch (Exception e)
            {
                health["error"] = e.Message;
                problems.Add($"the application does not answer on {probe}: {e.Message}");
            }
        }
        report["health"] = health;

        // certificate
        if (o.Server.HttpsPort > 0)
        {
            var path = o.Server.CertificatePath ?? Path.Combine(dataDir, "tls", "raval.pfx");
            var tls = new JsonObject { ["file"] = path };
            try
            {
                using var cert = TlsCertificates.LoadForCheck(path, ConfigMerge.Reveal(o, o.Server.CertificatePassword));
                var info = TlsCertificates.Describe(cert);
                tls["subject"] = info.Subject;
                tls["issuer"] = info.Issuer;
                tls["selfSigned"] = info.SelfSigned;
                tls["notAfter"] = info.NotAfterUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                tls["daysLeft"] = int.Parse(TlsCertificates.DaysLeft(info, DateTime.UtcNow), CultureInfo.InvariantCulture);
                var p = TlsCertificates.Problems(info, o.Server.HostName, DateTime.UtcNow);
                tls["problems"] = new JsonArray([.. p.Select(x => JsonValue.Create(x))]);
                problems.AddRange(p.Select(x => "certificate: " + x));
            }
            catch (Exception e)
            {
                tls["error"] = e.Message;
                problems.Add($"certificate: {e.Message}");
            }
            report["certificate"] = tls;
        }

        // models
        try
        {
            var manifest = ModelsManifest.Load(o.ModelsDir);
            report["models"] = new JsonObject
            {
                ["runtime"] = o.Ai.Runtime,
                ["count"] = manifest.Models.Count,
                ["active"] = new JsonArray([.. manifest.Models.Where(m => m.Active).Select(m => JsonValue.Create($"{m.Role}: {m.Name}"))]),
                ["missingFiles"] = new JsonArray([.. manifest.Models.Where(m => !File.Exists(Path.Combine(o.ModelsDir, m.File))).Select(m => JsonValue.Create(m.File))]),
            };
        }
        catch (Exception e) { report["models"] = new JsonObject { ["error"] = e.Message }; }

        // disk
        var disk = new JsonObject
        {
            ["dataBytes"] = Backups.Size(dataDir),
            ["dbBytes"] = Backups.Size(o.Db.PgDataDir ?? Path.Combine(dataDir, "db")),
            ["blobsBytes"] = Backups.Size(o.BlobsDir),
            ["backupsBytes"] = Backups.Size(o.BackupsDir),
            ["modelsBytes"] = Backups.Size(o.ModelsDir),
            ["logsBytes"] = Backups.Size(o.LogsDir),
        };
        try
        {
            var free = Volumes.Measure(dataDir).Free;
            disk["freeBytes"] = free;
            if (free < 5L * 1024 * 1024 * 1024) problems.Add($"only {ModelFiles.FormatSize(free)} free on the data disk");
        }
        catch { /* not a local drive */ }
        report["disk"] = disk;

        // backups
        if (Directory.Exists(o.BackupsDir))
        {
            var newest = new DirectoryInfo(o.BackupsDir).GetDirectories().OrderByDescending(d => d.LastWriteTimeUtc).FirstOrDefault();
            if (newest is not null)
                report["newestBackup"] = new JsonObject { ["name"] = newest.Name, ["time"] = newest.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) };
        }
        report["setupUrlPending"] = File.Exists(Path.Combine(dataDir, "setup-url.txt"));
        return Print(report, problems, Cli.Flag(args, "--json"));
    }

    private static JsonObject Port(int port) => new() { ["port"] = port, ["listening"] = port > 0 && PortPicker.Listening(port) };

    private static int Print(JsonObject report, List<string> problems, bool json)
    {
        report["healthy"] = problems.Count == 0;
        report["problems"] = new JsonArray([.. problems.Select(p => JsonValue.Create(p))]);
        if (json)
        {
            Console.WriteLine(report.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            return problems.Count == 0 ? 0 : 1;
        }
        string S(JsonNode? n) => n?.ToString() ?? "-";
        string Size(JsonNode? n) => n is null ? "-" : ModelFiles.FormatSize(n.GetValue<long>());
        Console.WriteLine($"{S(report["product"])} {S(report["version"])} - {S(report["dataDir"])} ({S(report["mode"])})");
        if (report["services"] is JsonArray { Count: > 0 } services)
            Console.WriteLine("  services   " + string.Join(" | ", services.Select(s => $"{S(s?["name"])}: {S(s?["state"])}" + (s?["account"] is null ? "" : $" ({S(s["start"])}, {S(s["account"])})"))));
        if (report["url"] is not null)
        {
            var ports = report["ports"]!;
            string P(string k) => ports[k]?["port"]?.GetValue<int>() is int p && p > 0 ? $"{p}{(ports[k]?["listening"]?.GetValue<bool>() == true ? "" : " (not listening)")}" : "off";
            Console.WriteLine($"  address    {S(report["url"])}  HTTPS {P("https")}, HTTP {P("http")}, PostgreSQL {P("postgresql")}");
        }
        if (report["database"] is JsonObject db)
            Console.WriteLine(db["reachable"]?.GetValue<bool>() == true
                ? $"  database   PostgreSQL {S(db["server"])} {S(db["host"])}:{S(db["port"])}/{S(db["database"])} - {Size(db["sizeBytes"])}, {S(db["migrations"])} migrations{(db["firstRunPending"]?.GetValue<bool>() == true ? ", first run pending (setup-url.txt)" : "")}"
                : $"  database   not reachable: {S(db["error"])}");
        if (report["health"] is JsonObject h && h["url"] is not null)
            Console.WriteLine(h["version"] is not null ? $"  health     {S(h["url"])}: ok ({S(h["version"])})" : $"  health     {S(h["url"])}: {S(h["error"] ?? h["status"])}");
        if (report["certificate"] is JsonObject t)
            Console.WriteLine(t["error"] is not null ? $"  tls        {S(t["error"])}" :
                $"  tls        {S(t["subject"])}{(t["selfSigned"]?.GetValue<bool>() == true ? " (self-signed)" : $", issued by {S(t["issuer"])}")}, valid until {S(t["notAfter"])} ({S(t["daysLeft"])} days)");
        if (report["models"] is JsonObject m && m["error"] is null)
            Console.WriteLine($"  models     {S(m["count"])} (active: {(m["active"] is JsonArray a && a.Count > 0 ? string.Join(", ", a.Select(S)) : "none")}); local AI {S(m["runtime"])}");
        if (report["disk"] is JsonObject d)
            Console.WriteLine($"  disk       data {Size(d["dataBytes"])} (database {Size(d["dbBytes"])}, attachments {Size(d["blobsBytes"])}, backups {Size(d["backupsBytes"])}, models {Size(d["modelsBytes"])}, logs {Size(d["logsBytes"])}); free {Size(d["freeBytes"])}");
        if (report["newestBackup"] is JsonObject b) Console.WriteLine($"  backup     newest {S(b["name"])} ({S(b["time"])})");
        if (problems.Count == 0) Console.WriteLine("  healthy");
        else foreach (var p in problems) Console.WriteLine("  PROBLEM    " + p);
        return problems.Count == 0 ? 0 : 1;
    }
}
