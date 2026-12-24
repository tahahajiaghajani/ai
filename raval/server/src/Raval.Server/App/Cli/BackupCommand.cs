using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Seed;
using Raval.Core.Security;
using Raval.Modules.Admin;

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

    /// <summary>The secrets of raval.json a backup's copy leaves out: the master key (its escrow is kept apart, `raval key
    /// export`) and the passwords. The copy keeps the rest (host name, ports, paths, profile) to rebuild a server from.</summary>
    private static readonly (string Section, string Key)[] ConfigSecrets =
        [("security", "masterKey"), ("security", "setupToken"), ("db", "password"), ("db", "adminPassword"), ("server", "certificatePassword")];

    /// <summary>raval.json without <see cref="ConfigSecrets"/> (names compared ignoring case, as a hand-edited file may write them).</summary>
    public static void CopyConfigWithoutSecrets(string from, string to)
    {
        var raw = JsonNode.Parse(File.ReadAllText(from), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
            as JsonObject ?? throw new SetupException($"{from} is not a JSON object");
        static JsonObject? Section(JsonObject o, string name) =>
            o.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value as JsonObject;
        foreach (var (section, key) in ConfigSecrets)
            if (Section(raw, section) is { } s)
                foreach (var name in s.Select(p => p.Key).Where(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)).ToList())
                    s.Remove(name);
        File.WriteAllText(to, raw.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }),
            new UTF8Encoding(false));
    }

    /// <summary>What every backup folder says of itself (manifest.json): product, version, time, machine, database, the dump
    /// and the master key its stored secrets need (<see cref="MasterKeyEscrow.KeyIdOf"/>, never the key).</summary>
    public static JsonObject Manifest(RavalOptions o, InstallNames names, string kind, string dump) => new()
    {
        ["product"] = names.Product,
        ["kind"] = kind,
        ["version"] = AppInfo.Version,
        ["createdUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        ["machine"] = Environment.MachineName,
        ["database"] = o.Db.Database,
        ["keyId"] = MasterKeyEscrow.KeyIdOf(o.Security.MasterKey),
        ["dump"] = new JsonObject { ["file"] = Path.GetFileName(dump), ["bytes"] = new FileInfo(dump).Length, ["sha256"] = ModelFiles.Sha256Of(dump) },
        ["config"] = names.ConfigFile,
    };

    public static void WriteManifest(string folder, JsonObject manifest) =>
        File.WriteAllText(Path.Combine(folder, ManifestFile), manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));

    /// <summary>The manifest of the backup a restore reads: manifest.json of a `raval backup` folder, else the .json the
    /// nightly backup writes beside its dump (it names the dump's file); null for a dump without one.</summary>
    public static JsonNode? ReadManifest(string folder, string dump)
    {
        static JsonNode? Read(string file)
        {
            try { return File.Exists(file) ? JsonNode.Parse(File.ReadAllText(file)) : null; }
            catch (JsonException) { return null; }
        }
        if (Read(Path.Combine(folder, ManifestFile)) is { } manifest) return manifest;
        var beside = Read(Path.ChangeExtension(dump, ".json"));
        return beside?["file"] is JsonValue f && f.TryGetValue<string>(out var name) && name.Equals(Path.GetFileName(dump), StringComparison.OrdinalIgnoreCase)
            ? beside : null;
    }

    /// <summary>The key the backup's stored secrets were encrypted with (<see cref="RestoreKeys"/>) replaces raval.json's;
    /// the certificate and superuser passwords of raval.json are re-encrypted with it (`raval restore` and the restore of a
    /// package the server applies at its start, <see cref="StagedRestore"/>).</summary>
    public static RavalOptions AdoptKey(RavalOptions current, string key, InstallLog log)
    {
        var (file, raw) = ConfigMerge.ReadExisting(current.ConfigFile);
        if (file is null || key == file.Security.MasterKey) return current;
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
        log.Info($"master key {MasterKeyEscrow.KeyIdOf(key)} adopted (the secrets stored in the database stay readable); the previous raval.json was kept as " +
                 "raval.json.before-restore");
        return RavalConfig.Load(current.DataDir);
    }

    /// <summary>
    /// Up to five secrets stored in a restored database (settings, two-step sign-in, AI providers) and how many of them
    /// open with <paramref name="masterKey"/>: a restore says whether the key now in raval.json reads what the backup
    /// holds. Null when the database cannot be asked (a backup of a version without those tables).
    /// </summary>
    public static async Task<(int Samples, int Opened)?> ProbeSecrets(NpgsqlConnection c, string? masterKey)
    {
        List<string> samples;
        try
        {
            samples = (await c.QueryAsync<string>("""
                select v from (
                  (select s #>> '{}' as v from core.settings, jsonb_path_query(value, 'strict $.** ? (@.type() == "string" && @ starts with "v1:")') s limit 5)
                  union all (select mfa_secret from iam.users where mfa_secret like 'v1:%' limit 5)
                  union all (select api_key from ai.providers where api_key like 'v1:%' limit 5)
                ) x limit 5
                """)).ToList();
        }
        catch (PostgresException) { return null; }
        if (samples.Count == 0 || MasterKeyEscrow.KeyIdOf(masterKey) is null) return (samples.Count, 0);
        var protector = new SecretProtector(Convert.FromBase64String(masterKey!.Trim()));
        var opened = samples.Count(s =>
        {
            try { protector.Unprotect(s); return true; }
            catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException or ArgumentException) { return false; }
        });
        return (samples.Count, opened);
    }
}

/// <summary>The master key a restore leaves in raval.json, decided before anything is replaced: <see cref="Adopt"/> (null =
/// keep the server's), or <see cref="Refusal"/> (nothing is done); <see cref="Reason"/> and <see cref="Warning"/> for the log.</summary>
internal sealed record RestoreKeyPlan(string? Adopt, string? Refusal, string? Warning, string Reason);

internal static class RestoreKeys
{
    /// <summary>
    /// The key the restored database needs. <paramref name="backupKeyId"/> is the key its manifest names (null for a
    /// backup of an earlier version or a dump without its manifest), <paramref name="escrowKey"/> the key of --key-file,
    /// <paramref name="legacyKey"/> the key of the backup's copy of raval.json (backups of earlier versions held it).
    /// The escrow wins when it is the backup's key; a backup of the server's own key keeps it; a legacy backup's key is
    /// adopted; otherwise the restore is refused unless --keep-key accepts that the stored secrets stay unreadable.
    /// </summary>
    public static RestoreKeyPlan Decide(string? currentKey, string? backupKeyId, string? escrowKey, string? legacyKey, bool keepKey)
    {
        var currentId = MasterKeyEscrow.KeyIdOf(currentKey);
        var legacyId = MasterKeyEscrow.KeyIdOf(legacyKey);
        const string Secrets = "the secrets stored in it (two-step sign-in, directory, mail, SMS, AI and webhook passwords)";
        if (escrowKey is not null)
        {
            var escrowId = MasterKeyEscrow.KeyIdOf(escrowKey);
            if (keepKey) return new(null, "--key-file and --keep-key exclude each other", null, "");
            if (escrowId is null) return new(null, "the key file does not hold a 32-byte master key", null, "");
            if (backupKeyId is not null && backupKeyId != escrowId)
                return new(null, $"the key file holds master key {escrowId}, but the backup was written with master key {backupKeyId}: give the escrow of {backupKeyId}", null, "");
            return escrowId == currentId
                ? new(null, null, null, $"the key file holds this server's master key {escrowId}")
                : new(escrowKey, null, null, $"the master key of the key file ({escrowId}) is adopted");
        }
        var backupId = backupKeyId ?? legacyId;
        if (keepKey)
            return backupId is not null && backupId == currentId
                ? new(null, null, null, $"the backup was written with this server's master key {currentId}")
                : new(null, null,
                    $"--keep-key: {Secrets} were encrypted with {(backupId is null ? "the master key of the server it comes from" : $"master key {backupId}")} " +
                    $"and do not open with this server's ({currentId ?? "none"}); they must be entered again (people sign in with two-step codes again after a reset of theirs)",
                    $"this server's master key {currentId ?? "(none)"} is kept (--keep-key)");
        if (backupId is not null && backupId == currentId) return new(null, null, null, $"the backup was written with this server's master key {currentId}");
        if (legacyId is not null && (backupKeyId is null || backupKeyId == legacyId))
            return new(legacyKey, null, null, $"the master key of the backup's raval.json ({legacyId}) is adopted (a backup of an earlier version)");
        const string Escrow = "give the escrow of that key with --key-file FILE (written by `raval key export` or the «کلید اصلی» tab of the Operations page on the " +
                              "server the backup comes from)";
        return backupId is not null
            ? new(null, $"the backup was written with master key {backupId} and this server's is {currentId ?? "(none)"}: {Secrets} open only with that key. " +
                        $"{char.ToUpperInvariant(Escrow[0])}{Escrow[1..]}, or add --keep-key to restore anyway (those secrets must then be entered again)", null, "")
            : new(null, "the backup does not name the master key it was written with (a backup of an earlier version, or a dump without its .json): " +
                        $"{Escrow}, or add --keep-key when it was written on this server with its current master key", null, "");
    }
}

/// <summary>`raval backup`: pg_dump -Fc of the database, a copy of the attachment store (blobs), raval.json without its
/// secrets and the data-protection keys, with a manifest that names the master key the stored secrets need. The key
/// itself never goes into a backup: its escrow (`raval key export`) is kept apart.</summary>
internal static class BackupCommand
{
    public const string Usage = """
        raval backup [--out DIR] [--no-blobs] [--label NAME] [--data-dir DIR] [--pg-bin DIR]
          Writes <out>\raval-backup-<label>-<time>\ (default <data>\backups): raval.dump (pg_dump -Fc), blobs\, raval.json
          without its secrets, keys\ and manifest.json. The folder holds all the data: keep it as safe as the server. It
          holds no master key: to restore on other hardware keep the key's escrow (raval key export) apart from it.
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
                // outside the data folder: the dump holds all the data, for administrators only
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
            Backups.CopyConfigWithoutSecrets(o.ConfigFile, Path.Combine(folder, names.ConfigFile));
            Backups.CopyTree(Path.Combine(dataDir, "keys"), Path.Combine(folder, "keys"), onlyMissing: false);
            var manifest = Backups.Manifest(o, names, "manual", dump);
            manifest["blobs"] = new JsonObject { ["files"] = blobs.Files, ["bytes"] = blobs.Bytes, ["included"] = !Cli.Flag(args, "--no-blobs") };
            Backups.WriteManifest(folder, manifest);
            log.Step($"backup written: {folder} ({ModelFiles.FormatSize(Backups.Size(folder))})");
            if (MasterKeyEscrow.KeyIdOf(o.Security.MasterKey) is { } keyId)
                log.Info($"the backup holds no master key: on other hardware `raval restore` needs the escrow of master key {keyId} (raval key export)");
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
        raval restore <backup-folder | file.dump | file.ravbak> [--yes] [--key-file FILE [--passphrase-file FILE]] [--keep-key]
                      [--no-blobs] [--data-dir DIR] [--pg-bin DIR]
          Replaces the database with the backup (everything written since is lost), copies the backup's missing
          attachment files and applies this version's migrations. A package (.ravbak, written by `raval export` or the
          «خروجی کامل» of the Operations page) is checked and unpacked into <data>\tmp first, then restored the same way. The secrets stored in the database open only with the
          master key the backup was written with (its manifest names it): a backup of this server's key keeps it; on other
          hardware give that key's escrow with --key-file (written by `raval key export`; the passphrase is asked, or the
          first line of --passphrase-file) and it is adopted. Without it the restore is refused before anything is
          replaced, unless --keep-key (the stored secrets must then be entered again).
        """;

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var source = args.FirstOrDefault(a => !a.StartsWith('-') && !IsOptionValue(args, a));
        if (source is null) { Console.Error.WriteLine(Usage); return 2; }
        if (!source.EndsWith(BackupPackage.Extension, StringComparison.OrdinalIgnoreCase) || !File.Exists(source)) return await Restore(args, source);

        // a package: unpacked (its names, sizes and digests checked) into a folder of its own, then restored as a backup folder
        var o = RavalConfig.Load(InstallPaths.ResolveDataDir(args, InstallNames.Current));
        var folder = Path.Combine(o.TempDir, $"restore-{Backups.Stamp()}-{Guid.NewGuid():N}");
        try
        {
            PackageManifest manifest;
            try { manifest = await BackupPackage.Extract(Path.GetFullPath(source), folder, CancellationToken.None); }
            catch (ApiException e) { Console.Error.WriteLine($"error: {source}: {e.Message}"); return 2; }
            catch (IOException e) { Console.Error.WriteLine($"error: {source} could not be unpacked into {folder}: {e.Message}"); return 1; }
            if (StagedRestore.Newer(manifest.Version))
            {
                Console.Error.WriteLine($"error: the package comes from version {manifest.Version}, newer than this one ({AppInfo.Version}): install that version first. Nothing was changed.");
                return 2;
            }
            File.Move(Path.Combine(folder, BackupPackage.DumpEntry), Path.Combine(folder, Backups.DumpFile));
            // its manifest names the master key and the version as a backup folder's does
            Backups.WriteManifest(folder, JsonSerializer.SerializeToNode(manifest, Json.Options)!.AsObject());
            return await Restore(args, folder);
        }
        finally
        {
            try { if (Directory.Exists(folder)) Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<int> Restore(string[] args, string source)
    {
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return 1; }
        source = Path.GetFullPath(source);
        var folder = Directory.Exists(source) ? source : Path.GetDirectoryName(source)!;
        var dump = Directory.Exists(source) ? Path.Combine(source, Backups.DumpFile) : source;
        if (!File.Exists(dump)) { Console.Error.WriteLine($"error: no database dump at {dump}"); return 1; }

        // the master key, decided before anything is replaced
        var manifest = Backups.ReadManifest(folder, dump);
        var backupKeyId = manifest?["keyId"] is JsonValue k && k.TryGetValue<string>(out var id) ? id : null;
        OpenedEscrow? escrow = null;
        if (Cli.Option(args, "--key-file") is { Length: > 0 } keyFile)
        {
            try
            {
                var passphrase = KeyCommand.ReadPassphrase(args, confirm: false);
                if (passphrase is null) { Console.Error.WriteLine("error: give the key file's passphrase with --passphrase-file FILE (input is redirected)"); return 2; }
                escrow = MasterKeyEscrow.Open(File.ReadAllText(Path.GetFullPath(keyFile)), passphrase);
            }
            catch (Exception e) when (e is KeyEscrowException or IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"error: {keyFile}: {e.Message}");
                return 2;
            }
        }
        // backups of earlier versions held a copy of raval.json with the key (never the data folder's own raval.json)
        string? legacyKey = null;
        var backupConfig = Path.Combine(folder, names.ConfigFile);
        if (File.Exists(backupConfig) && !Path.GetFullPath(backupConfig).Equals(Path.GetFullPath(o.ConfigFile),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            try { legacyKey = ConfigMerge.ReadExisting(backupConfig).Options?.Security.MasterKey; }
            catch (SetupException e) { Console.Error.WriteLine($"warning: {e.Message}"); }
        }
        var plan = RestoreKeys.Decide(o.Security.MasterKey, backupKeyId, escrow?.MasterKey, legacyKey, Cli.Flag(args, "--keep-key"));
        if (plan.Refusal is not null) { Console.Error.WriteLine($"error: {plan.Refusal}. Nothing was changed."); return 2; }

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
            if (manifest is not null)
            {
                var v = manifest["version"] is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;
                log.Info($"backup of {manifest["createdUtc"] ?? manifest["createdAt"]} (version {v}, machine {manifest["machine"]})");
                if (v is not null && Version.TryParse(v, out var bv) && Version.TryParse(AppInfo.Version, out var cv) && bv > cv)
                    log.Warn($"the backup comes from a newer version ({v}) than this one ({AppInfo.Version}): install that version first");
            }
            log.Info("master key: " + plan.Reason);
            if (plan.Warning is not null) log.Warn(plan.Warning);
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

            var options = plan.Adopt is { } adopt ? Backups.AdoptKey(o, adopt, log) : o;
            await using (var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, user, password)))
            {
                await c.OpenAsync();
                var keyId = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey) ?? "(none)";
                var probe = await Backups.ProbeSecrets(c, options.Security.MasterKey);
                if (probe is not { } p) log.Info("the stored secrets were not checked (the backup's version keeps them elsewhere)");
                else if (p.Samples == 0) log.Info("the backup holds no stored secrets to check");
                else if (p.Opened == p.Samples) log.Info($"the stored secrets open with the master key {keyId} ({p.Samples} checked)");
                else
                    log.Warn($"{p.Samples - p.Opened} of {p.Samples} stored secrets do not open with the master key {keyId} now in raval.json: two-step " +
                             "sign-in, directory, mail, SMS, AI and webhook passwords stored before the backup must be entered again, or restore again with " +
                             "--key-file and the escrow of the key the backup was written with");
            }
            NpgsqlConnection.ClearAllPools();

            log.Step("migrations of this version");
            var profile = HardwareProfile.From(HardwareInfo.Detect(dataDir), options);
            await using (var db = new Db(options, profile))
            {
                var applied = await Migrator.MigrateAsync(db.Source, m => log.Info(m));
                await Seeder.Run(db, new InstallLogger(log));
                log.Info($"{applied.Count} migration(s) applied");
                if (await Raval.Core.Audit.AuditService.SetHeadsAside(db, options.DataDir, dump) is { } aside)
                    log.Info($"audit chain heads kept before this restore moved to {aside}");
                // the escrow this restore opened is known to work: recorded as tested (the restored database may predate it)
                if (escrow is not null && escrow.KeyId == MasterKeyEscrow.KeyIdOf(options.Security.MasterKey))
                {
                    await using var c = await db.OpenAsync();
                    await KeyCommand.RecordTested(c, escrow, "raval restore --key-file");
                }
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
        return i > 0 && args[i - 1] is "--data-dir" or "--pg-bin" or "--key-file" or "--passphrase-file";
    }
}
