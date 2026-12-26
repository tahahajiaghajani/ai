using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Http;
using Raval.Core.Persian;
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

    /// <summary>The free and total bytes of the disk a folder is on, as the command line's room rules read it
    /// (<see cref="Volumes.Measure"/>: the volume the folder is on), or null when they cannot be read; a test puts a disk of
    /// its own in its place.</summary>
    internal static Func<string, (long Free, long Total)?> VolumeOf { get; set; } = Volume;

    private static (long Free, long Total)? Volume(string folder)
    {
        try { return Volumes.Measure(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>pg_dump -Fc of the application database into <paramref name="file"/>; killed when <paramref name="ct"/> is
    /// cancelled (a watch of the disk that ran out of room, <see cref="RoomWatch"/>).</summary>
    public static void Dump(RavalOptions o, string? pgBin, string file, InstallLog log, CancellationToken ct = default)
    {
        var (user, password, _) = Credentials(o);
        log.Secret(password);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        Proc.Run(Tool(o, pgBin, "pg_dump"),
            ["-h", o.Db.Host, "-p", o.Db.Port.ToString(CultureInfo.InvariantCulture), "-U", user, "-d", o.Db.Database, "-Fc", "-Z", "6", "--no-password", "-f", file],
            log, new ProcOptions { Env = PgEnv(password), Timeout = TimeSpan.FromHours(12), Cancel = ct });
        log.Info($"database dump: {file} ({ModelFiles.FormatSize(new FileInfo(file).Length)})");
    }

    /// <summary>The watch of the room a command leaves on the disk of <paramref name="folder"/> while it writes there
    /// (<see cref="RoomWatch"/>, read as <see cref="VolumeOf"/> reads it), whatever --force says: --force passes over the
    /// estimate before a run, never over the disk itself.</summary>
    public static RoomWatch Watch(string folder, string what, string advice = "Give --out on a disk with room, or free some room.") => new(folder, VolumeOf,
        $"the free room on the disk of {folder} fell under {BackupService.MinFreeLeft >> 30} GB while {what} was written, or would have with the next " +
        $"file: it was stopped and what it wrote removed. {advice}", CancellationToken.None);

    /// <summary>The file a run keeps in the folder it writes (<see cref="Claim"/>) until the folder is whole
    /// (<see cref="Finished"/>): a folder that still holds it is not a whole backup — its run was stopped or killed.</summary>
    public const string UnfinishedFile = "unfinished.txt";

    /// <summary>
    /// Makes <paramref name="folder"/> this run's before it writes there: the folder is created, <see cref="UnfinishedFile"/>
    /// made in it as a new file — one step that of two runs only one takes, on every file system — and the folder holds
    /// nothing else. False when it is another run's — one of the same second (scheduled tasks of the same minute, the same
    /// --out and label) writes it or wrote it —, whose backup this one then neither writes into nor takes away
    /// (<see cref="Discard"/> takes only a folder its run claimed).
    /// </summary>
    public static bool Claim(string folder, string by)
    {
        Directory.CreateDirectory(folder);
        var unfinished = Path.Combine(folder, UnfinishedFile);
        FileStream marker;
        try { marker = new FileStream(unfinished, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        // another run's file, or its folder taken away meanwhile (a run of the same second that failed)
        catch (IOException) when (File.Exists(unfinished) || !Directory.Exists(folder)) { return false; }
        var mine = false;
        try
        {
            using (marker)
            {
                // a backup another run finished there
                if (Directory.EnumerateFileSystemEntries(folder).Any(e => !Path.GetFileName(e).Equals(UnfinishedFile, StringComparison.OrdinalIgnoreCase)))
                    return false;
                marker.Write(Encoding.UTF8.GetBytes($"{by} (process {Environment.ProcessId}) writes this folder since {TehranClock.Format(DateTime.UtcNow)}; " +
                                                    "it is not a whole backup while this file is here.\r\n"));
            }
            mine = true;
            return true;
        }
        finally
        {
            // not this run's after all (or its file could not be written): the file it made goes, and the folder if that
            // leaves it empty
            if (!mine)
                try
                {
                    File.Delete(unfinished);
                    if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>The folder a run claimed (<see cref="Claim"/>) is whole: its <see cref="UnfinishedFile"/> is taken away.</summary>
    public static void Finished(string folder) => File.Delete(Path.Combine(folder, UnfinishedFile));

    /// <summary>Removes a folder a failed run created (the folder alone: never one that was there before it).</summary>
    public static void Discard(string folder, InstallLog log)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Warn($"{folder} was not removed: {e.Message}"); }
    }

    /// <summary>The data of the database's tables now (<see cref="BackupService.Tables"/>), or null when the database cannot be
    /// asked: what the dump about to be written is recorded against (<see cref="Measured"/>).</summary>
    public static async Task<long?> Tables(RavalOptions o, InstallLog log)
    {
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password ?? ""));
            await c.OpenAsync();
            return (await BackupService.Tables(c, CancellationToken.None)).Total;
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            log.Warn($"the size of the database's tables was not read: {e.Message}");
            return null;
        }
    }

    /// <summary>Records a dump written (<see cref="BackupService.MeasuredSql"/>), so that the next backup or export — the
    /// nightly one and the Operations page's too — counts its room from it: one run of `raval backup --force --no-blobs`
    /// corrects an estimate that refused it. Nothing when the tables were not read; a failure only warns (the dump is
    /// written).</summary>
    public static async Task Measured(RavalOptions o, string source, long dump, long? tables, InstallLog log)
    {
        if (tables is not { } t) return;
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password ?? ""));
            await c.OpenAsync();
            await c.ExecuteAsync(BackupService.MeasuredSql, new { measure = Uuid7.New(), source, dump, tables = t });
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            log.Warn($"the size of the dump was not recorded: {e.Message}");
        }
    }

    /// <summary>Copies a folder tree; with <paramref name="onlyMissing"/> files already present (same name and size) are
    /// skipped. With a <paramref name="watch"/> of the disk each file is asked of it before it is copied
    /// (<see cref="RoomWatch.Reserve"/>): a copy runs faster than the watch's rounds.</summary>
    public static (int Files, long Bytes) CopyTree(string from, string to, bool onlyMissing, RoomWatch? watch = null)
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
            watch?.Reserve(info.Length);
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
        raval backup [--out DIR] [--no-blobs] [--label NAME] [--force] [--data-dir DIR] [--pg-bin DIR]
          Writes <out>\raval-backup-<label>-<time>\ (default <data>\backups): raval.dump (pg_dump -Fc), blobs\, raval.json
          without its secrets, keys\ and manifest.json. The folder holds all the data: keep it as safe as the server. It
          holds no master key: to restore on other hardware keep the key's escrow (raval key export) apart from it. It
          writes nothing when the estimate says it would leave under 2 GB free on the disk of <out> (the dump and the
          attachment files it copies), unless --force; either way it watches the disk while it writes and stops, removing
          its folder, before less than 2 GB is left. The size of its dump is recorded for the next backup's or export's
          estimate (the nightly one's too): when an estimate refused the nightly backup, `raval backup --force --no-blobs`
          (the dump alone) records the size; delete the folder it prints if it is not kept as a backup. A run of the same
          second with the same --out and label leaves the other's folder as it is and writes nothing (exit code 2); a
          folder that still holds unfinished.txt is not a whole backup (its run was stopped).
        """;

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return 1; }
        using var log = Backups.OpenLog(dataDir, "backup", $"raval backup {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
        // the folder once this run claimed it: a run that fails takes it away, a backup it is not
        string? made = null;
        RoomWatch? watch = null;
        try
        {
            var label = Cli.Option(args, "--label") is { Length: > 0 } l ? "-" + string.Concat(l.Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) : "";
            var outDir = Cli.Option(args, "--out") is { Length: > 0 } od ? InstallPaths.Normalize(od) : o.BackupsDir;
            if (!Cli.Flag(args, "--force") && await Room(o, outDir, !Cli.Flag(args, "--no-blobs"), log) is { } refused)
            {
                log.Error(refused);
                return 2;
            }
            // named as it begins to write (the estimate walks the attachment store, minutes at a bank), and claimed: a run of
            // the same second with the same --out and label has its own backup there, which this one leaves as it is
            var folder = Path.Combine(outDir, $"raval-backup{label}-{Backups.Stamp()}");
            if (!Backups.Claim(folder, "raval backup"))
            {
                log.Error($"{folder} exists: another backup of the same second writes it or wrote it, and it is left as it is; run this one again");
                return 2;
            }
            made = folder;
            if (OperatingSystem.IsWindows() && !folder.StartsWith(dataDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                // outside the data folder: the dump holds all the data, for administrators only
                try { WinAcl.LockFolder(folder, log); } catch (SetupException e) { log.Warn($"permissions of {folder} not restricted: {e.Message}"); }
            }
            log.Step($"backup into {folder}");
            // the room left is watched while the backup is written, --force or not (the estimate before it is what --force
            // passes over): pg_dump is killed, a copy is not begun, once it would leave under 2 GB
            watch = Backups.Watch(folder, "the backup");
            var dump = Path.Combine(folder, Backups.DumpFile);
            var tables = await Backups.Tables(o, log);
            Backups.Dump(o, Cli.Option(args, "--pg-bin"), dump, log, watch.Token);
            watch.Check();
            await Backups.Measured(o, "raval backup", new FileInfo(dump).Length, tables, log);
            (int Files, long Bytes) blobs = (0, 0);
            if (!Cli.Flag(args, "--no-blobs"))
            {
                log.Step("attachment store (blobs)");
                blobs = Backups.CopyTree(o.BlobsDir, Path.Combine(folder, "blobs"), onlyMissing: false, watch);
                log.Info($"{blobs.Files} files, {ModelFiles.FormatSize(blobs.Bytes)}");
            }
            Backups.CopyConfigWithoutSecrets(o.ConfigFile, Path.Combine(folder, names.ConfigFile));
            Backups.CopyTree(Path.Combine(dataDir, "keys"), Path.Combine(folder, "keys"), onlyMissing: false, watch);
            var manifest = Backups.Manifest(o, names, "manual", dump);
            manifest["blobs"] = new JsonObject { ["files"] = blobs.Files, ["bytes"] = blobs.Bytes, ["included"] = !Cli.Flag(args, "--no-blobs") };
            Backups.WriteManifest(folder, manifest);
            watch.Check();
            watch.Dispose();
            Backups.Finished(folder);
            log.Step($"backup written: {folder} ({ModelFiles.FormatSize(Backups.Size(folder))})");
            if (MasterKeyEscrow.KeyIdOf(o.Security.MasterKey) is { } keyId)
                log.Info($"the backup holds no master key: on other hardware `raval restore` needs the escrow of master key {keyId} (raval key export)");
            Console.WriteLine(folder);
            return 0;
        }
        catch (Exception e)
        {
            log.Error("BACKUP FAILED: " + (watch?.RanOut == true ? watch.Message : e is SetupException ? e.Message : e.ToString()));
            if (made is not null) Backups.Discard(made, log);
            return 1;
        }
        finally
        {
            watch?.Dispose();
        }
    }

    /// <summary>Why the backup would not fit on the disk of <paramref name="outDir"/> (<see cref="BackupService.RoomRefusal"/>):
    /// the dump (<see cref="BackupService.DumpEstimate"/>) and, with <paramref name="blobs"/>, every attachment file it copies;
    /// a database that cannot be asked is not checked (pg_dump then says why it cannot reach it).</summary>
    private static async Task<string?> Room(RavalOptions o, string outDir, bool blobs, InstallLog log)
    {
        long dump;
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password ?? ""));
            await c.OpenAsync();
            dump = await BackupService.DumpEstimate(c, CancellationToken.None);
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            log.Warn($"the room the backup needs was not checked: {e.Message}");
            return null;
        }
        var needed = dump + (blobs ? Backups.Size(o.BlobsDir) : 0);
        return BackupService.RoomRefusal(outDir, Backups.VolumeOf, needed, blobs ? "the backup (the database and every attachment file)" : "the backup of the database");
    }
}

/// <summary>`raval restore`: a backup or a package restored as the server restores a package uploaded on the Operations
/// page (<see cref="StagedRestore"/>), with the application service stopped: into &lt;db&gt;__restore as the application's
/// account, checked, brought to this version and swapped with the database in use (kept beside it), the attachment store
/// completed, and the service started again. The superuser of raval.json only creates the database and its extensions.</summary>
internal static class RestoreCommand
{
    public const string Usage = """
        raval restore <backup-folder | file.dump | file.ravbak> [--yes] [--key-file FILE [--passphrase-file FILE]] [--keep-key]
                      [--no-blobs] [--data-dir DIR] [--pg-bin DIR]
          Replaces the database with the backup (everything written since is lost), copies the backup's missing
          attachment files and applies this version's migrations. The file's accounts and passwords replace this server's
          (whoever made the file signs in with them, as an administrator): restore only a file from a trusted source. A backup (the folder of `raval backup` or of setup's
          safety backup, or a nightly .dump with its .json) and a package (.ravbak, written by `raval export`, `raval
          demo-package` or the «خروجی کامل» of the Operations page) are restored as the server restores a package uploaded
          on that page: into <db>__restore as the application's account (refused when that account is a superuser or
          reaches the server's programs or files: give raval.json an account without those and db.adminUsername, which
          creates the database and its extensions), keeping only the kinds of objects Raval makes, without the jobs and
          sessions it was written with, then swapped with the database in use, which is kept as <db>__before_restore_<time>;
          a refused restore changes nothing (<data>\restore\last.json, <data>\logs\restore.log; --no-blobs leaves a backup's
          attachment files out). The secrets stored in the database open only with the master key the backup was written
          with (its manifest names it): a backup of this server's key keeps it; on other hardware give that key's escrow
          with --key-file (written by `raval key export`; the passphrase is asked, or the first line of --passphrase-file)
          and it is adopted. Without it the restore is refused before anything is replaced, unless --keep-key (the stored
          secrets must then be entered again).
        """;

    /// <summary>A refusal before anything is done: its message and the exit code.</summary>
    private sealed class Refused(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    /// <summary>What `raval restore` was given, read before anything is replaced: <paramref name="Source"/> (<c>package</c>
    /// or <c>backup</c>), the file restored (a backup's dump), its name for people, the key its manifest names, the key of
    /// an earlier version's copy of raval.json beside a backup, its version, and a backup's attachment files.</summary>
    private sealed record Given(string Source, string File, string Name, string? KeyId, string? LegacyKey, string? Version, string? Blobs, string? PgVersion = null);

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var source = args.FirstOrDefault(a => !a.StartsWith('-') && !IsOptionValue(args, a));
        if (source is null) { Console.Error.WriteLine(Usage); return 2; }
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return 1; }
        if (Cli.Option(args, "--pg-bin") is { Length: > 0 } bin) o.Db.PgBinDir = InstallPaths.Normalize(bin);
        try
        {
            var given = source.EndsWith(BackupPackage.Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(source)
                ? Package(Path.GetFullPath(source))
                : Backup(args, Path.GetFullPath(source), o, names);
            return await Restore(args, names, dataDir, o, given);
        }
        catch (Refused e)
        {
            Console.Error.WriteLine(e.Message);
            return e.Code;
        }
    }

    private static Given Package(string file)
    {
        PackageManifest manifest;
        try { manifest = BackupPackage.Inspect(file); }
        catch (ApiException e) { throw new Refused(2, $"error: {file}: {e.Message}"); }
        catch (IOException e) { throw new Refused(1, $"error: {file}: {e.Message}"); }
        return new Given("package", file, Path.GetFileName(file), manifest.KeyId, null, manifest.Version, null, manifest.PgVersion);
    }

    /// <summary>A backup folder (its raval.dump) or a dump; its manifest when it has one (<see cref="RestoreSourceInfo.OfBackup"/>).</summary>
    private static Given Backup(string[] args, string source, RavalOptions o, InstallNames names)
    {
        var isFolder = Directory.Exists(source);
        var folder = isFolder ? source : Path.GetDirectoryName(source)!;
        var dump = isFolder ? Path.Combine(source, Backups.DumpFile) : source;
        if (!File.Exists(dump)) throw new Refused(1, $"error: no database dump at {dump}");
        var info = RestoreSourceInfo.OfBackup(dump);
        // backups of earlier versions held a copy of raval.json with the key (never the data folder's own raval.json)
        string? legacyKey = null;
        var backupConfig = Path.Combine(folder, names.ConfigFile);
        if (File.Exists(backupConfig) && !Path.GetFullPath(backupConfig).Equals(Path.GetFullPath(o.ConfigFile),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            try { legacyKey = ConfigMerge.ReadExisting(backupConfig).Options?.Security.MasterKey; }
            catch (SetupException e) { Console.Error.WriteLine($"warning: {e.Message}"); }
        }
        var blobs = Path.Combine(folder, "blobs");
        return new Given("backup", dump, Path.GetFileName(isFolder ? Path.TrimEndingDirectorySeparator(source) : dump), info?.KeyId, legacyKey, info?.Version,
            !Cli.Flag(args, "--no-blobs") && Directory.Exists(blobs) ? blobs : null);
    }

    /// <summary>
    /// The restore the server's start applies (<see cref="StagedRestore"/>), asked and applied here with the service
    /// stopped: a package is put among the uploads, a backup is read where it lies. The master key is decided before
    /// anything is replaced (<see cref="RestoreKeys"/>); a refused restore changes nothing, and the service is started again
    /// as it was.
    /// </summary>
    private static async Task<int> Restore(string[] args, InstallNames names, string dataDir, RavalOptions o, Given given)
    {
        var package = given.Source == "package";
        if (given.Version is { } version && StagedRestore.Newer(version))
            throw new Refused(2, $"error: the {given.Source} comes from version {version}, newer than this one ({AppInfo.Version}): install that version first. Nothing was changed.");
        if (StagedRestore.HasPending(o))
            throw new Refused(2, $"error: a restore waits for the server's next start ({StagedRestore.Folder(o)}): start Raval to apply it first. Nothing was changed.");
        // a package of a newer PostgreSQL than this server's or its pg_restore's (PgVersions), refused before the service stops
        if (PgVersions.Major(given.PgVersion) is { } need)
        {
            if (await PgVersions.Server(o, CancellationToken.None) is { } server && server < need)
                throw new Refused(2, $"error: the package was written by PostgreSQL {need} and this server's database is PostgreSQL {server}: install PostgreSQL {need} or newer first. Nothing was changed.");
            if (await PgVersions.Restore(o, CancellationToken.None) is { } tools && tools < need)
                throw new Refused(2, $"error: the package was written by PostgreSQL {need} and this server's pg_restore is PostgreSQL {tools}: install the tools of PostgreSQL {need} or newer and name their folder in db.pgBinDir of raval.json (or give --pg-bin). Nothing was changed.");
        }

        // the master key, decided before anything is replaced
        var escrow = ReadEscrow(args, out var escrowError);
        if (escrowError is not null) throw new Refused(2, escrowError);
        var decided = RestoreKeys.Decide(o.Security.MasterKey, given.KeyId, escrow?.MasterKey, given.LegacyKey, Cli.Flag(args, "--keep-key"));
        if (decided.Refusal is not null) throw new Refused(2, $"error: {decided.Refusal}. Nothing was changed.");
        if (!Confirmed(args, package
                ? $"This replaces the database '{o.Db.Database}' with the package {given.File}. Everything written since it was made is lost."
                : $"This replaces the database '{o.Db.Database}' with {given.File}. Everything written since that backup is lost.")) return 2;

        using var log = Backups.OpenLog(dataDir, "restore", $"raval restore {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
        var service = new AppServiceHold(names, log);
        string? staged = null;
        var id = Uuid7.New();
        try
        {
            if (OperatingSystem.IsWindows() && !WinMachine.IsElevated()) throw new SetupException("run `raval restore` from an elevated prompt");
            // a server without a master key takes the source's (the request keeps an adopted key encrypted with the server's)
            if (decided.Adopt is { } first && string.IsNullOrWhiteSpace(o.Security.MasterKey)) o = Backups.AdoptKey(o, first, log);
            var current = MasterKeyEscrow.KeyIdOf(o.Security.MasterKey);
            // the key the source was written with: its manifest's; a backup of an earlier version's is the escrow's given
            // for it, else the key of its copy of raval.json
            var sourceKeyId = package ? given.KeyId : given.KeyId ?? escrow?.KeyId ?? MasterKeyEscrow.KeyIdOf(given.LegacyKey);
            string plan;
            string? adopt = null;
            if (sourceKeyId is not null && sourceKeyId == current) plan = "same";
            else if (decided.Adopt is { } key)
            {
                plan = "adopt";
                adopt = new SecretProtector(o).Protect(key);
            }
            else plan = "foreign";

            var file = given.File;
            if (package)
            {
                // among the uploads, as the page puts it there
                var incoming = StagedRestore.IncomingFolder(o);
                Directory.CreateDirectory(incoming);
                var size = new FileInfo(file).Length;
                if (Volumes.Measure(incoming).Free < size + (256L << 20))
                    throw new SetupException($"not enough free space in {incoming} for a copy of the package ({ModelFiles.FormatSize(size)})");
                staged = Path.Combine(incoming, $"{id:N}{BackupPackage.Extension}");
                log.Step($"copying the package into {incoming}");
                File.Copy(file, staged);
                file = staged;
            }
            var sha = await BackupPackage.Sha256(file, CancellationToken.None);
            // the request for it once the service is stopped, applied here
            service.Stop();
            StagedRestore.Request(o, new RestoreRequest(id, file, given.Name, sha, DateTime.UtcNow, RestorePerson.CommandLine, plan, current,
                sourceKeyId, decided.Reason, decided.Warning, adopt,
                escrow is null ? null : new RestoreEscrow(escrow.Id, escrow.KeyId, escrow.Source, escrow.CreatedUtc, escrow.Machine, escrow.Note),
                Source: given.Source, Blobs: given.Blobs));

            var outcome = await StagedRestore.ApplyPendingInto(o, log);
            if (outcome?["ok"]?.GetValue<bool>() != true)
                throw new SetupException($"the {given.Source} was not restored: " + (outcome?["error"]?.GetValue<string>() ?? "no outcome") +
                                         $" ({StagedRestore.LastFile(o)}, {outcome?["log"]?.GetValue<string>() ?? "no log"})");
            service.Start();
            log.Step("restore finished");
            return 0;
        }
        catch (Exception e)
        {
            log.Error("RESTORE FAILED: " + (e is SetupException ? e.Message : e.ToString()));
            // never left for the service's next start to apply
            if (StagedRestore.Pending(o)?.Id == id) BackupPackage.TryDelete(StagedRestore.PendingFile(o));
            service.Restore();
            return 1;
        }
        finally
        {
            // the user's file is the package: the copy goes, wherever the restore left it — unless a restore PostgreSQL
            // could not finish waits for the next start
            if (staged is not null && !StagedRestore.HasPending(o))
            {
                BackupPackage.TryDelete(staged);
                BackupPackage.TryDelete(Path.Combine(StagedRestore.DoneFolder(o), Path.GetFileName(staged)));
            }
        }
    }

    private static OpenedEscrow? ReadEscrow(string[] args, out string? error)
    {
        error = null;
        if (Cli.Option(args, "--key-file") is not { Length: > 0 } keyFile) return null;
        try
        {
            var passphrase = KeyCommand.ReadPassphrase(args, confirm: false);
            if (passphrase is null) { error = "error: give the key file's passphrase with --passphrase-file FILE (input is redirected)"; return null; }
            return MasterKeyEscrow.Open(File.ReadAllText(Path.GetFullPath(keyFile)), passphrase);
        }
        catch (Exception e) when (e is KeyEscrowException or IOException or UnauthorizedAccessException)
        {
            error = $"error: {keyFile}: {e.Message}";
            return null;
        }
    }

    /// <summary>--yes, else YES typed at the prompt.</summary>
    /// <summary>What a restore hands over, said before it is confirmed (the page «بازگردانی از فایل» says the same: web
    /// PackageRestore.tsx): the file's accounts and passwords, to whoever made it — so only a file from a trusted source.</summary>
    public const string Trust =
        "حساب‌ها و گذرواژه‌های این فایل جای حساب‌ها و گذرواژه‌های این سرور را می‌گیرد: هر کس این فایل را ساخته، با آن‌ها وارد این سرور می‌شود و مدیر آن است. فقط فایلی را بازگردانید که از منبعی مطمئن رسیده است.";

    /// <summary><see cref="Trust"/> for a console that shows no Persian.</summary>
    public const string TrustEnglish =
        "The file's accounts and passwords replace this server's: whoever made the file signs in with them, as an administrator. Restore only a file from a trusted source.";

    private static bool Confirmed(string[] args, string what)
    {
        try { Console.OutputEncoding = Encoding.UTF8; }
        catch (Exception e) when (e is IOException or PlatformNotSupportedException) { }
        return Confirmed(args, what, Console.In, Console.Out, Console.Error, Console.IsInputRedirected);
    }

    /// <summary>The restore said and confirmed: <see cref="Trust"/> always (also with --yes, before the work starts), then
    /// YES typed at the prompt unless --yes; input that is not a console confirms nothing.</summary>
    internal static bool Confirmed(string[] args, string what, TextReader input, TextWriter output, TextWriter error, bool inputRedirected)
    {
        output.WriteLine(Trust);
        output.WriteLine(TrustEnglish);
        if (Cli.Flag(args, "--yes")) return true;
        if (inputRedirected) { error.WriteLine("error: restore replaces the whole database: add --yes to confirm"); return false; }
        output.Write($"{what} Type YES to continue: ");
        if (input.ReadLine()?.Trim() == "YES") return true;
        output.WriteLine("cancelled");
        return false;
    }

    /// <summary>
    /// The application's Windows service while a restore replaces the database: stopped and held (a restart Windows'
    /// recovery has queued, Raval having crashed, would start it against a half-restored database), the database service
    /// running; released and started after, or as it was after a failure. Nothing without the service (a development
    /// machine, Linux).
    /// </summary>
    private sealed class AppServiceHold(InstallNames names, InstallLog log)
    {
        private readonly bool _serviceMode = OperatingSystem.IsWindows() && WinServices.Exists(names.AppService);
        private bool _wasRunning;
        private bool _held;

        public void Stop()
        {
            if (!_serviceMode || !OperatingSystem.IsWindows()) return;
            _wasRunning = WinServices.Status(names.AppService) == System.ServiceProcess.ServiceControllerStatus.Running;
            _held = WinServices.Hold(names.AppService, log);
            WinServices.Stop(names.AppService, log, TimeSpan.FromMinutes(2));
            if (WinServices.Exists(names.DbService))
            {
                // the database must run, also after `raval service stop` held it
                WinServices.Release(names.DbService, ServiceStartPlan.SetupMode(delayed: false), log, enable: true);
                WinServices.Start(names.DbService, log, DbServicePlan.StartWait);
            }
        }

        /// <summary>After the restore: released and started.</summary>
        public void Start()
        {
            if (!_serviceMode || !OperatingSystem.IsWindows()) return;
            WinServices.Release(names.AppService, ServiceStartPlan.SetupMode(delayed: true), log, enable: true);
            _held = false;
            WinServices.Start(names.AppService, log, TimeSpan.FromMinutes(3));
            _wasRunning = false;
        }

        /// <summary>After a failure: released as it was, and started again when it ran.</summary>
        public void Restore()
        {
            if (!OperatingSystem.IsWindows()) return;
            if (_held)
            {
                try { WinServices.Release(names.AppService, ServiceStartPlan.SetupMode(delayed: true), log, enable: false); }
                catch (Exception s) { log.Warn($"{names.AppService} is still held: {s.Message}"); }
            }
            if (_wasRunning)
            {
                try { WinServices.Start(names.AppService, log, TimeSpan.FromMinutes(3)); } catch (Exception s) { log.Warn($"{names.AppService} not started again: {s.Message}"); }
            }
        }
    }

    private static bool IsOptionValue(string[] args, string value)
    {
        var i = Array.IndexOf(args, value);
        return i > 0 && args[i - 1] is "--data-dir" or "--pg-bin" or "--key-file" or "--passphrase-file";
    }
}
