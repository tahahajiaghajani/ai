using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Seed;
using Raval.Core.Security;

namespace Raval.App.Install;

/// <summary>pg_dump / pg_restore of the application database and copies of the files around it.</summary>
internal static class Backups
{
    public const string DumpFile = "raval.dump";
    public const string ManifestFile = "manifest.json";

    /// <summary>The PostgreSQL programs: --pg-bin, else db.pgBinDir of raval.json, else the PATH.</summary>
    public static string Tool(RavalOptions o, string? pgBin, string name)
    {
        var bin = pgBin ?? o.Db.PgBinDir;
        return string.IsNullOrWhiteSpace(bin) ? name : PgServer.Exe(bin, name);
    }

    /// <summary>The superuser when raval.json has it (setup's own PostgreSQL), else the application's account.</summary>
    public static (string User, string Password, bool Superuser) Credentials(RavalOptions o)
    {
        var admin = ConfigMerge.Reveal(o, o.Db.AdminPassword);
        return !string.IsNullOrWhiteSpace(o.Db.AdminUsername) && !string.IsNullOrEmpty(admin)
            ? (o.Db.AdminUsername!, admin!, true)
            : (o.Db.Username, o.Db.Password ?? "", false);
    }

    public static Dictionary<string, string?> PgEnv(string password) => new() { ["PGPASSWORD"] = password, ["PGCONNECT_TIMEOUT"] = "15" };

    /// <summary>pg_dump -Fc of the application database into <paramref name="file"/>.</summary>
    public static void Dump(RavalOptions o, string? pgBin, string file, InstallLog log)
    {
        var (user, password, _) = Credentials(o);
        log.Secret(password);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Proc.Run(Tool(o, pgBin, "pg_dump"),
            ["-h", o.Db.Host, "-p", o.Db.Port.ToString(CultureInfo.InvariantCulture), "-U", user, "-d", o.Db.Database, "-Fc", "-Z", "6", "--no-password", "-f", file],
            log, new ProcOptions { Env = PgEnv(password), Timeout = TimeSpan.FromHours(12) });
        log.Info($"database dump: {file} ({ModelFiles.FormatSize(new FileInfo(file).Length)})");
    }

    /// <summary>Copies a folder tree; with <paramref name="onlyMissing"/> files already present (same name and size) are skipped.</summary>
    public static (int Files, long Bytes) CopyTree(string from, string to, bool onlyMissing)
    {
        if (!Directory.Exists(from)) return (0, 0);
        int files = 0;
        long bytes = 0;
        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(from, f);
            var dest = Path.Combine(to, rel);
            var info = new FileInfo(f);
            if (onlyMissing && File.Exists(dest) && new FileInfo(dest).Length == info.Length) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            File.Copy(f, dest, overwrite: true);
            files++;
            bytes += info.Length;
        }
        return (files, bytes);
    }

    public static long Size(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        long total = 0;
        try
        {
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
                total += f.Length;
        }
        catch { /* a folder this account cannot read */ }
        return total;
    }

    /// <summary>Keeps the newest <paramref name="keep"/> backup folders whose name starts with <paramref name="prefix"/>.</summary>
    public static void Prune(string dir, string prefix, int keep, InstallLog log)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var old in new DirectoryInfo(dir).GetDirectories(prefix + "*").OrderByDescending(d => d.Name, StringComparer.Ordinal).Skip(keep))
        {
            try { old.Delete(recursive: true); log.Info($"old backup removed: {old.Name}"); }
            catch (Exception e) { log.Warn($"old backup {old.Name} not removed: {e.Message}"); }
        }
    }

    public static string Stamp() => TehranClock.Format(DateTime.UtcNow, "yyyyMMdd-HHmmss");

    /// <summary>A log for a command: console, and &lt;data&gt;\logs\&lt;name&gt;.log when the folder is writable.</summary>
    public static InstallLog OpenLog(string dataDir, string name, string header)
    {
        var log = new InstallLog();
        var logs = Path.Combine(dataDir, "logs");
        if (Directory.Exists(logs)) log.Open(Path.Combine(logs, name + ".log"), header);
        return log;
    }
}

/// <summary>`raval backup`: pg_dump -Fc of the database, a copy of the attachment store (blobs), raval.json (it holds the
/// master key that decrypts the secrets stored in the database) and the data-protection keys, with a manifest.</summary>
internal static class BackupCommand
{
    public const string Usage = """
        raval backup [--out DIR] [--no-blobs] [--label NAME] [--data-dir DIR] [--pg-bin DIR]
          Writes <out>\raval-backup-<label>-<time>\ (default <data>\backups): raval.dump (pg_dump -Fc), blobs\, raval.json,
          keys\ and manifest.json. The folder holds the master key: keep it as safe as the server.
        """;

    public static Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return Task.FromResult(0); }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return Task.FromResult(1); }
        using var log = Backups.OpenLog(dataDir, "backup", $"raval backup {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
        try
        {
            var label = Cli.Option(args, "--label") is { Length: > 0 } l ? "-" + string.Concat(l.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) : "";
            var outDir = Cli.Option(args, "--out") is { Length: > 0 } od ? InstallPaths.Normalize(od) : o.BackupsDir;
            var folder = Path.Combine(outDir, $"raval-backup{label}-{Backups.Stamp()}");
            Directory.CreateDirectory(folder);
            if (OperatingSystem.IsWindows() && !folder.StartsWith(dataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                // outside the data folder: the copy of raval.json (master key) is for administrators only
                try { WinAcl.LockFolder(folder, log); } catch (SetupException e) { log.Warn($"permissions of {folder} not restricted: {e.Message}"); }
            }
            log.Step($"backup into {folder}");
            var dump = Path.Combine(folder, Backups.DumpFile);
            Backups.Dump(o, Cli.Option(args, "--pg-bin"), dump, log);
            (int Files, long Bytes) blobs = (0, 0);
            if (!Cli.Flag(args, "--no-blobs"))
            {
                log.Step("attachment store (blobs)");
                blobs = Backups.CopyTree(o.BlobsDir, Path.Combine(folder, "blobs"), onlyMissing: false);
                log.Info($"{blobs.Files} files, {ModelFiles.FormatSize(blobs.Bytes)}");
            }
            File.Copy(o.ConfigFile, Path.Combine(folder, names.ConfigFile), overwrite: true);
            Backups.CopyTree(Path.Combine(dataDir, "keys"), Path.Combine(folder, "keys"), onlyMissing: false);
            var manifest = new JsonObject
            {
                ["product"] = names.Product,
                ["version"] = AppInfo.Version,
                ["createdUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["machine"] = Environment.MachineName,
                ["database"] = o.Db.Database,
                ["dump"] = new JsonObject { ["file"] = Backups.DumpFile, ["bytes"] = new FileInfo(dump).Length, ["sha256"] = ModelFiles.Sha256Of(dump) },
                ["blobs"] = new JsonObject { ["files"] = blobs.Files, ["bytes"] = blobs.Bytes, ["included"] = !Cli.Flag(args, "--no-blobs") },
                ["config"] = names.ConfigFile,
            };
            File.WriteAllText(Path.Combine(folder, Backups.ManifestFile), manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            log.Step($"backup written: {folder} ({ModelFiles.FormatSize(Backups.Size(folder))})");
            Console.WriteLine(folder);
            return Task.FromResult(0);
        }
        catch (Exception e)
        {
            log.Error("BACKUP FAILED: " + (e is SetupException ? e.Message : e.ToString()));
            return Task.FromResult(1);
        }
    }
}

/// <summary>`raval restore`: the application service is stopped, the database replaced from a backup (as the
/// PostgreSQL superuser), brought to this version (migrations), the attachment store completed and the service started.</summary>
internal static class RestoreCommand
{
    public const string Usage = """
        raval restore <backup-folder | file.dump> [--yes] [--keep-key] [--no-blobs] [--data-dir DIR] [--pg-bin DIR]
          Replaces the database with the backup (everything written since is lost), copies the backup's missing
          attachment files and applies this version's migrations. The backup's master key is adopted unless --keep-key.
        """;

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var source = args.FirstOrDefault(a => !a.StartsWith('-') && !IsOptionValue(args, a));
        if (source is null) { Console.Error.WriteLine(Usage); return 2; }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return 1; }
        source = Path.GetFullPath(source);
        var folder = Directory.Exists(source) ? source : Path.GetDirectoryName(source)!;
        var dump = Directory.Exists(source) ? Path.Combine(source, Backups.DumpFile) : source;
        if (!File.Exists(dump)) { Console.Error.WriteLine($"error: no database dump at {dump}"); return 1; }
        if (!Cli.Flag(args, "--yes"))
        {
            if (Console.IsInputRedirected) { Console.Error.WriteLine("error: restore replaces the whole database: add --yes to confirm"); return 2; }
            Console.Write($"This replaces the database '{o.Db.Database}' with {dump}. Everything written since that backup is lost. Type YES to continue: ");
            if (Console.ReadLine()?.Trim() != "YES") { Console.WriteLine("cancelled"); return 2; }
        }
        using var log = Backups.OpenLog(dataDir, "restore", $"raval restore {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
        var serviceMode = OperatingSystem.IsWindows() && WinServices.Exists(names.AppService);
        var appWasRunning = false;
        var appHeld = false;
        try
        {
            if (OperatingSystem.IsWindows() && !WinMachine.IsElevated()) throw new SetupException("run `raval restore` from an elevated prompt");
            if (File.Exists(Path.Combine(folder, Backups.ManifestFile)))
            {
                var m = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, Backups.ManifestFile)));
                var v = m?["version"]?.GetValue<string>();
                log.Info($"backup of {m?["createdUtc"]} (version {v}, machine {m?["machine"]})");
                if (v is not null && Version.TryParse(v, out var bv) && Version.TryParse(AppInfo.Version, out var cv) && bv > cv)
                    log.Warn($"the backup comes from a newer version ({v}) than this one ({AppInfo.Version}): install that version first");
            }
            if (serviceMode && OperatingSystem.IsWindows())
            {
                appWasRunning = WinServices.Status(names.AppService) == System.ServiceProcess.ServiceControllerStatus.Running;
                // held while the database is replaced: a restart Windows' recovery has queued (Raval crashed) would start
                // it against a half-restored database
                appHeld = WinServices.Hold(names.AppService, log);
                WinServices.Stop(names.AppService, log, TimeSpan.FromMinutes(2));
                if (WinServices.Exists(names.DbService))
                {
                    // the database must run, also after `raval service stop` held it
                    WinServices.Release(names.DbService, ServiceStartPlan.SetupMode(delayed: false), log, enable: true);
                    WinServices.Start(names.DbService, log, DbServicePlan.StartWait);
                }
            }
            var (user, password, superuser) = Backups.Credentials(o);
            log.Secret(password);
            if (!superuser) log.Warn("raval.json has no PostgreSQL superuser: restoring as the application's account (it must be allowed to create databases)");
            log.Step($"replacing database {o.Db.Database}");
            await using (var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, "postgres", user, password)))
            {
                await c.OpenAsync();
                await c.ExecuteAsync("select pg_terminate_backend(pid) from pg_stat_activity where datname = @d and pid <> pg_backend_pid()", new { d = o.Db.Database });
                await c.ExecuteAsync($"drop database if exists \"{o.Db.Database.Replace("\"", "\"\"")}\" with (force)");
                await c.ExecuteAsync($"create database \"{o.Db.Database.Replace("\"", "\"\"")}\" owner \"{o.Db.Username.Replace("\"", "\"\"")}\" encoding 'UTF8' template template0");
            }
            NpgsqlConnection.ClearAllPools();
            if (superuser)
            {
                await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, user, password));
                await c.OpenAsync();
                foreach (var ext in names.Extensions)
                {
                    try { await c.ExecuteAsync($"create extension if not exists \"{ext}\""); }
                    catch (PostgresException e) { log.Warn($"extension {ext}: {e.MessageText}"); }
                }
            }
            log.Step("pg_restore");
            var jobs = Math.Clamp(Environment.ProcessorCount / 2, 1, 4).ToString(CultureInfo.InvariantCulture);
            var restoreArgs = new List<string> { "-h", o.Db.Host, "-p", o.Db.Port.ToString(CultureInfo.InvariantCulture), "-U", user, "-d", o.Db.Database, "--no-password", "-j", jobs };
            if (superuser) restoreArgs.Add("--exit-on-error");
            else restoreArgs.AddRange(["--no-owner", "--role=" + o.Db.Username]);
            restoreArgs.Add(dump);
            var r = Proc.Run(Backups.Tool(o, Cli.Option(args, "--pg-bin"), "pg_restore"), restoreArgs, log,
                new ProcOptions { Env = Backups.PgEnv(password), Timeout = TimeSpan.FromHours(12), Check = superuser, OkCodes = superuser ? [0] : [0, 1] });
            if (r.ExitCode != 0) log.Warn("pg_restore reported errors it ignored (see above); objects the application's account may not create are missing");
            if (superuser)
            {
                await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, user, password));
                await c.OpenAsync();
                foreach (var ext in names.Extensions)
                {
                    try { await c.ExecuteAsync($"alter extension \"{ext}\" update"); } catch (PostgresException) { /* not installed */ }
                }
            }

            var options = o;
            if (!Cli.Flag(args, "--keep-key")) options = AdoptKey(o, folder, names, log);

            log.Step("migrations of this version");
            var profile = HardwareProfile.From(HardwareInfo.Detect(dataDir), options);
            await using (var db = new Db(options, profile))
            {
                var applied = await Migrator.MigrateAsync(db.Source, m => log.Info(m));
                await Seeder.Run(db, new InstallLogger(log));
                log.Info($"{applied.Count} migration(s) applied");
                if (await Raval.Core.Audit.AuditService.SetHeadsAside(db, options.DataDir, dump) is { } aside)
                    log.Info($"audit chain heads kept before this restore moved to {aside}");
            }
            NpgsqlConnection.ClearAllPools();

            if (!Cli.Flag(args, "--no-blobs") && Directory.Exists(Path.Combine(folder, "blobs")))
            {
                log.Step("attachment store (blobs)");
                var (files, bytes) = Backups.CopyTree(Path.Combine(folder, "blobs"), options.BlobsDir, onlyMissing: true);
                log.Info($"{files} missing files copied ({ModelFiles.FormatSize(bytes)})");
            }
            if (serviceMode && OperatingSystem.IsWindows())
            {
                WinServices.Release(names.AppService, ServiceStartPlan.SetupMode(delayed: true), log, enable: true);
                appHeld = false;
                WinServices.Start(names.AppService, log, TimeSpan.FromMinutes(3));
                appWasRunning = false;
            }
            log.Step("restore finished");
            return 0;
        }
        catch (Exception e)
        {
            log.Error("RESTORE FAILED: " + (e is SetupException ? e.Message : e.ToString()));
            if (appHeld && OperatingSystem.IsWindows())
            {
                try { WinServices.Release(names.AppService, ServiceStartPlan.SetupMode(delayed: true), log, enable: false); }
                catch (Exception s) { log.Warn($"{names.AppService} is still held: {s.Message}"); }
            }
            if (appWasRunning && OperatingSystem.IsWindows())
            {
                try { WinServices.Start(names.AppService, log, TimeSpan.FromMinutes(3)); } catch (Exception s) { log.Warn($"{names.AppService} not started again: {s.Message}"); }
            }
            return 1;
        }
    }

    private static bool IsOptionValue(string[] args, string value)
    {
        var i = Array.IndexOf(args, value);
        return i > 0 && args[i - 1] is "--data-dir" or "--pg-bin";
    }

    /// <summary>The backup's master key, when it differs: secrets stored in the restored database were encrypted with
    /// it. The certificate and superuser passwords of raval.json are re-encrypted with it.</summary>
    private static RavalOptions AdoptKey(RavalOptions current, string backupFolder, InstallNames names, InstallLog log)
    {
        var backupConfig = Path.Combine(backupFolder, names.ConfigFile);
        if (!File.Exists(backupConfig)) return current;
        var (backup, _) = ConfigMerge.ReadExisting(backupConfig);
        var (file, raw) = ConfigMerge.ReadExisting(current.ConfigFile);
        if (backup?.Security.MasterKey is not { Length: > 0 } key || file is null || key == file.Security.MasterKey) return current;
        var certPassword = ConfigMerge.Reveal(file, file.Server.CertificatePassword);
        var adminPassword = ConfigMerge.Reveal(file, file.Db.AdminPassword);
        file.Security.MasterKey = key;
        var protector = new SecretProtector(file);
        file.Server.CertificatePassword = string.IsNullOrEmpty(certPassword) ? file.Server.CertificatePassword : protector.Protect(certPassword);
        file.Db.AdminPassword = string.IsNullOrEmpty(adminPassword) ? file.Db.AdminPassword : protector.Protect(adminPassword);
        file.DataDir = current.DataDir;
        file.ConfigFile = current.ConfigFile;
        File.Copy(current.ConfigFile, current.ConfigFile + ".before-restore", overwrite: true);
        ConfigMerge.Write(file, raw);
        log.Info("the backup's master key was adopted (secrets stored in the database stay readable); the previous raval.json was kept as raval.json.before-restore");
        return RavalConfig.Load(current.DataDir);
    }
}
