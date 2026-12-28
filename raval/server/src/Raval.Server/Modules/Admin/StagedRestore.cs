using System.Globalization;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.App.Install;
using Raval.Core.Audit;
using Raval.Core.Data;
using Raval.Core.Hosting;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Seed;
using Raval.Core.Security;
using Raval.Core.Storage;

namespace Raval.Modules.Admin;

/// <summary>Who asked for a restore (kept in the request: the database it names is replaced).</summary>
public sealed record RestorePerson(Guid Id, string Username, string Name)
{
    /// <summary><c>raval restore FILE.ravbak</c> on the server's machine: no person of the database.</summary>
    public static RestorePerson CommandLine { get; } = new(Guid.Empty, "raval restore", "raval restore");

    /// <summary>The actor of the audit rows: none for <see cref="CommandLine"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? ActorId => Id == Guid.Empty ? null : Id;
}

/// <summary>The escrow a restore opened, recorded as tested in the restored database once its key was adopted.</summary>
public sealed record RestoreEscrow(Guid Id, string KeyId, string Source, DateTime? CreatedUtc, string? Machine, string? Note);

/// <summary>
/// <c>&lt;data&gt;/restore/pending.json</c>: a restore the server applies at its next start (<see cref="StagedRestore"/>).
/// <paramref name="Source"/> is what <paramref name="File"/> is: <c>package</c> (a <c>.ravbak</c> among the uploads,
/// <c>&lt;data&gt;/restore/incoming</c>) or <c>backup</c> (the dump of a backup — <c>raval backup</c>, setup's safety backup
/// or the nightly one —, read where it lies: only <c>raval restore</c> asks for one), whose missing attachment files are
/// copied from <paramref name="Blobs"/> (none when null). <paramref name="PackageKeyId"/> is the key the source was
/// written with, as the request decided it (a backup's manifest names it, or the key of an earlier version's copy of raval.json).
/// <paramref name="Plan"/> is how the master key goes: <c>same</c> (the package's is the server's), <c>adopt</c> (an escrow
/// of the package's key was given: <paramref name="AdoptKey"/>, encrypted with the server's key of the time) or
/// <c>foreign</c> (another key and no escrow: the stored secrets stay unreadable and the audit rows are set aside).
/// <paramref name="Phase"/> is how far a run got (<c>applying.json</c>): <c>prepare</c>, <c>swapping</c> (written with
/// <paramref name="Before"/>, the name the live database is renamed to, before the renames) and <c>swapped</c>.
/// </summary>
public sealed record RestoreRequest(
    Guid Id,
    string File,
    string FileName,
    string Sha256,
    DateTime RequestedAt,
    RestorePerson RequestedBy,
    string Plan,
    string? CurrentKeyId,
    string? PackageKeyId,
    string Reason,
    string? Warning = null,
    string? AdoptKey = null,
    RestoreEscrow? Escrow = null,
    string Phase = "pending",
    string? Stamp = null,
    JsonObject? Result = null,
    string? Before = null,
    string Source = "package",
    string? Blobs = null);

/// <summary>What the file a restore reads says of itself, whichever its source: a package's manifest, or a backup's
/// (<see cref="Backups.ReadManifest"/>: manifest.json of <c>raval backup</c> and of setup's safety backup, the .json the
/// nightly backup writes beside its dump). Null where it says nothing.</summary>
internal sealed record RestoreSourceInfo(
    string Kind, string? Version, DateTime? CreatedAt, string? Database, string? KeyId, string? Machine = null, string? Organization = null,
    PackageCounts? Counts = null, string? DumpSha256 = null, string? Created = null)
{
    public static RestoreSourceInfo Of(PackageManifest m) => new(m.Kind, m.Version, m.CreatedAt, m.Database, m.KeyId, Organization: m.Organization, Counts: m.Counts);

    /// <summary>The manifest of the backup whose dump is <paramref name="dump"/>; null without one (a backup of an earlier
    /// version, or a dump without its .json). Its digest of the dump only when it names that file.</summary>
    public static RestoreSourceInfo? OfBackup(string dump)
    {
        if (Backups.ReadManifest(Path.GetDirectoryName(Path.GetFullPath(dump))!, dump) is not JsonObject m) return null;
        static string? S(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var created = S(m["createdUtc"]) ?? S(m["createdAt"]);
        DateTime? at = DateTime.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
            ? t : null;
        var entry = m["dump"] as JsonObject;
        var sha = entry is not null && string.Equals(S(entry["file"]), Path.GetFileName(dump), StringComparison.OrdinalIgnoreCase) ? S(entry["sha256"]) : null;
        return new(S(m["kind"]) ?? "backup", S(m["version"]), at, S(m["database"]), S(m["keyId"]), S(m["machine"]), DumpSha256: sha, Created: created);
    }
}

/// <summary>
/// The restore of a package (<see cref="BackupPackage"/>) the Operations page asked for, applied when the server starts and
/// before anything uses the database (<see cref="ServerHost.Build"/> calls <see cref="ApplyPending"/> first — as a Windows
/// service <c>raval serve</c> does, <see cref="RunAsWindowsService"/> — and tests call it directly). The package is restored into a database of its own (<c>&lt;db&gt;__restore</c>): the superuser of raval.json
/// only creates it and its extensions, pg_restore runs as the application's account with a list of the dump's entries
/// that keeps only the kinds of objects Raval has in its own schemas — an event trigger, a foreign server or wrapper, a
/// publication, a language or a function in a language other than SQL and PL/pgSQL refuses the whole package before
/// anything is created — and the restored catalog is checked again. Migrations, the seed, the audit plan and the
/// sessions are applied there; only then is the live database renamed aside (<c>&lt;db&gt;__before_restore_&lt;time&gt;</c>,
/// the one before it dropped) and the restored one renamed into its place, in one transaction. Whatever fails before
/// that leaves the live database as it was; the outcome is kept in <c>&lt;data&gt;/restore/last.json</c> (the database it
/// would go into is the one replaced) and its steps in <c>&lt;data&gt;/logs/restore-&lt;time&gt;.log</c>. <c>raval restore</c>
/// takes the same path for a package and for a backup folder or dump (<see cref="RestoreRequest.Source"/>), with the
/// service stopped, logging into the command's own log.
/// </summary>
public static partial class StagedRestore
{
    public const string ConfirmWord = "بازگردانی";

    /// <summary>The refusal when the application's account has <see cref="RestoreToc.PowersSql"/>: a package's code runs
    /// as that account while it is restored.</summary>
    public static string AccountRefusal(string user) =>
        $"حساب پایگاه دادهٔ برنامه ({user}) مدیر کل PostgreSQL است یا به برنامه‌ها و فایل‌های سرور دسترسی دارد؛ بستهٔ پشتیبان با چنین حسابی بازگردانده نمی‌شود، " +
        "چون کد درون بسته با همین اختیارها اجرا می‌شود. در raval.json حسابی بدون این اختیارها (db.username) و حساب مدیر PostgreSQL (db.adminUsername) را بدهید؛ چیزی جایگزین نشد.";

    /// <summary>Why a restore would be refused for the application's account (<see cref="AccountRefusal"/>), asked as the
    /// account itself before a request is written, so the server is not stopped for nothing; null when it may run.</summary>
    public static async Task<string?> AccountProblem(RavalOptions o, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password ?? "", 15));
        await c.OpenAsync(ct);
        return (await RestoreToc.Powers(c, o.Db.Username, ct)).Count > 0 ? AccountRefusal(o.Db.Username) : null;
    }

    public static string Folder(RavalOptions o) => Path.Combine(o.DataDir, "restore");
    public static string IncomingFolder(RavalOptions o) => Path.Combine(Folder(o), "incoming");
    public static string DoneFolder(RavalOptions o) => Path.Combine(Folder(o), "done");
    public static string PendingFile(RavalOptions o) => Path.Combine(Folder(o), "pending.json");
    public static string LastFile(RavalOptions o) => Path.Combine(Folder(o), "last.json");
    internal static string ApplyingFile(RavalOptions o) => Path.Combine(Folder(o), "applying.json");
    private static string WorkFolder(RavalOptions o, Guid id) => Path.Combine(Folder(o), "work", id.ToString("N"));

    internal static readonly JsonSerializerOptions FileJson = new(Json.Options) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>A restore waits for the next start (or one was cut off and is finished at it).</summary>
    public static bool HasPending(RavalOptions o) => File.Exists(PendingFile(o)) || File.Exists(ApplyingFile(o));

    /// <summary>Records a restore for the next start (written whole: a temporary name, then a rename).</summary>
    public static void Request(RavalOptions o, RestoreRequest request)
    {
        Directory.CreateDirectory(Folder(o));
        WriteJson(PendingFile(o), request);
    }

    /// <summary>The request waiting for the next start, if any.</summary>
    public static RestoreRequest? Pending(RavalOptions o) => ReadJson<RestoreRequest>(PendingFile(o));

    /// <summary>The outcome of the last restore applied (or refused) at a start, if any.</summary>
    public static JsonObject? Last(RavalOptions o) => ReadJson<JsonObject>(LastFile(o));

    /// <summary>
    /// Applies the restore <see cref="Request"/> recorded, if there is one, and returns its outcome (also kept as
    /// <c>last.json</c>); null when none waits. Never throws for a refused or failed restore: the server starts either way,
    /// on the database that is live afterwards. <paramref name="options"/> takes the master key a restore adopted.
    /// </summary>
    public static Task<JsonObject?> ApplyPending(RavalOptions options, ILogger? log = null, CancellationToken ct = default) => Apply(options, log, null, ct);

    /// <summary><see cref="ApplyPending(RavalOptions, ILogger?, CancellationToken)"/> for <c>raval restore</c>: the run's lines go
    /// into the command's log (<paramref name="into"/>: its console and <c>&lt;data&gt;/logs/restore.log</c>), which the outcome names.</summary>
    internal static Task<JsonObject?> ApplyPendingInto(RavalOptions options, InstallLog into, CancellationToken ct = default) => Apply(options, null, into, ct);

    private static async Task<JsonObject?> Apply(RavalOptions options, ILogger? log, InstallLog? into, CancellationToken ct)
    {
        var pending = PendingFile(options);
        var applying = ApplyingFile(options);
        RestoreRequest? request;
        // applying.json is removed whenever a run ends (kept only when PostgreSQL did not say whether the databases were
        // renamed): found here, the server stopped while a restore was applied
        var resumed = File.Exists(applying);
        if (resumed)
        {
            request = ReadJson<RestoreRequest>(applying);
            if (request is null)
            {
                BackupPackage.TryDelete(applying);
                return WriteLast(options, Failure(null, "درخواست بازگردانی نیمه‌کاره خوانده نشد؛ پایگاه دادهٔ پیشین سر جای خود است.", null));
            }
        }
        else if (File.Exists(pending))
        {
            request = ReadJson<RestoreRequest>(pending);
            if (request is null)
            {
                BackupPackage.TryDelete(pending);
                return WriteLast(options, Failure(null, "درخواست بازگردانی خوانده نشد؛ چیزی تغییر نکرد.", null));
            }
            // a backup is read where it lies, so only `raval restore` asks for one, and applies it at once: a request for one
            // found at a start (the command cut off before it began, or written by anything else) is given up
            if (request.Source == "backup" && into is null)
            {
                BackupPackage.TryDelete(pending);
                return WriteLast(options, Failure(request, "بازگردانی پشتیبان فقط با فرمان raval restore انجام می‌شود؛ چیزی تغییر نکرد.", null));
            }
            // claimed before anything is done: a run that dies is never started again blindly
            request = request with { Phase = "prepare", Stamp = TehranClock.Format(DateTime.UtcNow, "yyyyMMdd-HHmmss") };
            WriteJson(applying, request);
            BackupPackage.TryDelete(pending);
        }
        else return null;

        var stamp = request.Stamp ?? TehranClock.Format(DateTime.UtcNow, "yyyyMMdd-HHmmss");
        using var rlog = into is null ? new RestoreLog(options, stamp, log) : new RestoreLog(options, stamp, into);
        var run = new Run(options, request, rlog, stamp);
        JsonObject last;
        var keep = false;
        try
        {
            if (request.Phase != "swapped")
            {
                Exception? failed = null;
                try
                {
                    // a run cut off before the swap is given up: the live database is still the one from before
                    if (resumed && request.Phase != "swapping")
                        throw new RestoreRefusedException("سرور در میانهٔ آماده‌سازی بازگردانی بسته شد؛ پایگاه دادهٔ پیشین سر جای خود است. دوباره درخواست کنید.");
                    if (!resumed)
                    {
                        await run.Prepare(ct);
                        await run.Swap(ct);
                    }
                }
                catch (Exception e) { failed = e; }
                // the renames may have run (a server stopped while they committed, or a call that failed): they commit
                // together, so whether the database before is there under its new name says whether the restored one is live
                if (run.Request.Phase == "swapping" && (resumed || failed is not null))
                {
                    switch (await run.Renamed())
                    {
                        case true:
                            rlog.Warn(failed is null ? "the server stopped after the databases were renamed: the restore is finished now"
                                                     : $"the databases were renamed though the call failed ({failed.Message}): the restore is finished");
                            failed = null;
                            break;
                        case false:
                            failed ??= new RestoreRefusedException("سرور پیش از جابه‌جایی پایگاه‌های داده بسته شد؛ پایگاه دادهٔ پیشین سر جای خود است. دوباره درخواست کنید.");
                            break;
                        default:
                            // not known now (PostgreSQL does not answer): kept for the next start, which decides
                            keep = true;
                            rlog.Error("PostgreSQL did not say whether the databases were renamed: the next start finishes or gives up the restore");
                            return WriteLast(options, Failure(request, "PostgreSQL پاسخ نداد و معلوم نیست پایگاه داده جابه‌جا شده است یا نه؛ راه‌اندازی بعدی سرور بازگردانی را تمام یا رها می‌کند.", rlog.FilePath));
                    }
                }
                if (failed is not null)
                {
                    var message = failed switch
                    {
                        RestoreRefusedException r => r.Message,
                        ApiException a => a.Message,
                        KeyEscrowException k => k.Persian,
                        OperationCanceledException => "بازگردانی لغو شد.",
                        _ => "بازگردانی انجام نشد: " + failed.Message,
                    };
                    rlog.Error("RESTORE REFUSED: " + message + (failed is RestoreRefusedException or ApiException ? "" : Environment.NewLine + failed));
                    await run.DropRestoreDatabase();
                    if (resumed) await run.ResetAccount();
                    await run.GiveBack();
                    await run.AuditFailure(message);
                    rlog.Info("the database in use was kept");
                    return WriteLast(options, Failure(request, message, rlog.FilePath));
                }
                request = run.Request with { Phase = "swapped" };
                WriteJson(applying, request);
                run.Request = request;
            }
            // the restored database is live: what follows only warns, and runs to its end (it is short)
            last = await run.Finish(CancellationToken.None);
            // `raval restore` says so itself once the service runs again
            if (into is null) rlog.Info("restore finished");
        }
        finally
        {
            if (!keep) BackupPackage.TryDelete(applying);
            run.RemoveWork();
        }
        return WriteLast(options, last);
    }

    private static JsonObject Failure(RestoreRequest? r, string error, string? logFile) => new()
    {
        ["ok"] = false,
        ["at"] = DateTime.UtcNow,
        ["id"] = r?.Id,
        ["fileName"] = r?.FileName,
        ["sha256"] = r?.Sha256,
        ["requestedBy"] = r is null ? null : JsonSerializer.SerializeToNode(r.RequestedBy, Json.Options),
        ["requestedAt"] = r?.RequestedAt,
        ["error"] = error,
        ["log"] = logFile,
    };

    private static JsonObject WriteLast(RavalOptions o, JsonObject last)
    {
        try
        {
            Directory.CreateDirectory(Folder(o));
            WriteJson(LastFile(o), last);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the log has it */ }
        return last;
    }

    /// <summary>
    /// The attachment files the store lacks, copied in from <paramref name="from"/> (a package's extracted folder, whose names
    /// and digests <see cref="BackupPackage"/> already checked, or a backup's own <c>blobs</c> folder, read where it lies):
    /// only a file at a store path (<see cref="BackupPackage.IsBlobPath"/>: <c>ab/cd/</c> and 64 lower-case hex digits) whose
    /// content is that digest (SHA-256, checked as it is copied), and never a symbolic link or a junction — a file or folder
    /// that is one is left out before it is opened, so the folder never has the server read a file elsewhere (or reach a
    /// share with its Windows credentials) and put it among the attachments, where a row of the restored database would
    /// serve it; a folder of attachments that is itself a link is not read at all. Other reparse points (a deduplicated
    /// volume's files) are read as files. Returns the files copied, their bytes and the files (or linked folders) left out.
    /// </summary>
    internal static (int Files, long Bytes, int Refused) CopyBlobs(string from, string to, CancellationToken ct)
    {
        var root = new DirectoryInfo(from);
        if (root.LinkTarget is not null) return (0, 0, 1);
        if (!root.Exists) return (0, 0, 0);
        int files = 0, refused = 0;
        long bytes = 0;
        var buffer = new byte[1 << 20];
        foreach (var d1 in root.EnumerateDirectories())
        {
            if (d1.LinkTarget is not null) { refused++; continue; }
            foreach (var d2 in d1.EnumerateDirectories())
            {
                if (d2.LinkTarget is not null) { refused++; continue; }
                foreach (var f in d2.EnumerateFiles())
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = $"{d1.Name}/{d2.Name}/{f.Name}";
                    if (!BackupPackage.IsBlobPath(rel) || f.LinkTarget is not null) { refused++; continue; }
                    var dest = Path.Combine(to, d1.Name, d2.Name, f.Name);
                    if (File.Exists(dest) && new FileInfo(dest).Length == f.Length) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                    var partial = dest + ".partial";
                    using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                    long length = 0;
                    using (var source = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
                    using (var target = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 1))
                    {
                        int n;
                        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            sha.AppendData(buffer, 0, n);
                            target.Write(buffer, 0, n);
                            length += n;
                        }
                    }
                    if (!string.Equals(Convert.ToHexStringLower(sha.GetHashAndReset()), f.Name, StringComparison.Ordinal))
                    {
                        File.Delete(partial);
                        refused++;
                        continue;
                    }
                    File.Move(partial, dest, overwrite: true);
                    files++;
                    bytes += length;
                }
            }
        }
        return (files, bytes, refused);
    }

    internal static void WriteJson<T>(string file, T value)
    {
        var tmp = file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, FileJson), new UTF8Encoding(false));
        File.Move(tmp, file, overwrite: true);
    }

    internal static T? ReadJson<T>(string file) where T : class
    {
        try { return File.Exists(file) ? JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json.Options) : null; }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    /// <summary>The schemas Raval's migrations create: the only ones a package may bring objects into.</summary>
    internal static IReadOnlySet<string> RavalSchemas()
    {
        var set = new HashSet<string>(StringComparer.Ordinal) { "core" };
        foreach (var m in Migrator.Embedded())
            foreach (Match x in SchemaPattern().Matches(m.Sql))
                set.Add(x.Groups[1].Value.ToLowerInvariant());
        return set;
    }

    [GeneratedRegex(@"(?i)create\s+schema\s+(?:if\s+not\s+exists\s+)?""?([a-z_][a-z0-9_]*)""?")]
    private static partial Regex SchemaPattern();

    private static string Ident(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

    /// <summary>One application of a request.</summary>
    private sealed class Run(RavalOptions options, RestoreRequest request, RestoreLog log, string stamp)
    {
        public RestoreRequest Request { get; set; } = request;
        private readonly string _live = options.Db.Database;
        private string RestoreDb => _live + "__restore";
        private string BeforePrefix => _live + "__before_restore_";
        private string? _before = request.Before;
        private bool _created;
        private RestoreSourceInfo? _info;
        private string? _adoptKey;
        /// <summary>The key Prepare said the stored secrets do not open with (Finish says it again for another key, or for
        /// a run resumed after the swap, which prepared nothing).</summary>
        private string? _toldUnreadable;
        private long _foreignRows;
        private (int Files, long Bytes) _blobs;
        private readonly List<string> _warnings = [];
        private bool _adminIsSuper;
        private string[] _extensions = [];

        private (string User, string Password) Admin()
        {
            var (user, password, _) = Backups.Credentials(options);
            log.Secret(password);
            return (user, password);
        }

        /// <summary>The superuser of raval.json (else the application's account), searching pg_catalog alone: its sessions open
        /// the live database, whose public the application's account may have held before, and the restored one.</summary>
        private string AdminCs(string database) { var (u, p) = Admin(); return PgServer.AdminConnectionString(options.Db.Host, options.Db.Port, database, u, p, 15); }
        private string AppCs(string database) => PgServer.ConnectionString(options.Db.Host, options.Db.Port, database, options.Db.Username, options.Db.Password ?? "", 15);

        /// <summary>
        /// The restored catalog checked (<see cref="RestoreToc.CatalogProblems"/>) as the application's account — the
        /// package's code runs as it anyway — on a connection that searches pg_catalog alone from its start: no session of
        /// the superuser ever opens a database after the package's code has run in it, whatever that code put where a
        /// session looks for an operator or a function.
        /// </summary>
        private async Task CheckCatalog(IReadOnlySet<string> schemas, CancellationToken ct)
        {
            await using var c = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(AppCs(RestoreDb)) { SearchPath = "pg_catalog" }.ConnectionString);
            await c.OpenAsync(ct);
            var found = await RestoreToc.CatalogProblems(c, schemas, _extensions, ct);
            if (found.Count > 0)
            {
                foreach (var f in found.Take(50)) log.Warn("refused in the catalog: " + f);
                throw new RestoreRefusedException($"{Fa} چیزهایی دارد که روال نمی‌سازد: " + string.Join("، ", found.Take(5)) + ". چیزی جایگزین نشد.");
            }
        }

        // ------------------------------------------------------------------ before the swap

        private bool IsBackup => Request.Source == "backup";
        /// <summary>What the source is called in the log.</summary>
        private string Noun => IsBackup ? "backup" : "package";
        /// <summary>What the source is called in the messages people read (and with its ezafe).</summary>
        private string Fa => IsBackup ? "پشتیبان" : "بسته";
        private string FaThe => IsBackup ? "پشتیبان" : "بستهٔ";

        /// <summary>A package: among the uploads, as uploaded (its digest), its manifest read; a newer version's is refused.</summary>
        private async Task<PackageManifest> DescribePackage(CancellationToken ct)
        {
            var r = Request;
            var incoming = Path.GetFullPath(IncomingFolder(options)) + Path.DirectorySeparatorChar;
            var file = Path.GetFullPath(r.File);
            if (!file.StartsWith(incoming, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !file.EndsWith(BackupPackage.Extension, StringComparison.OrdinalIgnoreCase))
                throw new RestoreRefusedException("فایل درخواست بازگردانی در پوشهٔ بسته‌های بارگذاری‌شده نیست.");
            if (!File.Exists(file)) throw new RestoreRefusedException("فایل بسته دیگر در سرور نیست؛ دوباره بارگذاری کنید.");
            if (await BackupPackage.Sha256(file, ct) != r.Sha256) throw new RestoreRefusedException("فایل بسته پس از بارگذاری تغییر کرده است؛ دوباره بارگذاری کنید.");
            var manifest = BackupPackage.Inspect(file);
            log.Info($"package: {manifest.Kind}, version {manifest.Version}, written {manifest.CreatedAt:O} on database {manifest.Database}, " +
                     $"key {manifest.KeyId ?? "(none)"}, {manifest.Blobs.Count} attachment files");
            if (Newer(manifest.Version)) throw new RestoreRefusedException($"این بسته از نسخهٔ {manifest.Version} روال است؛ ابتدا نسخهٔ {manifest.Version} را نصب کنید.");
            if (PgVersions.Refusal(manifest.PgVersion, await PgVersions.Server(options, ct), await PgVersions.Restore(options, ct)) is { } newerPostgres)
                throw new RestoreRefusedException(newerPostgres);
            return manifest;
        }

        /// <summary>A backup: its dump where it lies, as it was when the restore was asked (its digest, and its manifest's
        /// when that names it), and what its manifest says; a newer version's is refused.</summary>
        private async Task<RestoreSourceInfo> DescribeBackup(CancellationToken ct)
        {
            var r = Request;
            var file = Path.GetFullPath(r.File);
            if (!File.Exists(file)) throw new RestoreRefusedException($"فایل پشتیبان ({r.FileName}) دیگر سر جای خود نیست؛ چیزی جایگزین نشد.");
            log.Info($"database dump: {file} ({ModelFiles.FormatSize(new FileInfo(file).Length)})");
            if (await BackupPackage.Sha256(file, ct) != r.Sha256) throw new RestoreRefusedException("فایل پشتیبان پس از درخواست تغییر کرده است؛ دوباره درخواست کنید.");
            if (RestoreSourceInfo.OfBackup(file) is not { } info)
            {
                log.Info("the backup has no manifest (a backup of an earlier version, or a dump without its .json)");
                return new RestoreSourceInfo("backup", null, null, null, null);
            }
            log.Info($"backup of {info.Created} (version {info.Version}, machine {info.Machine})");
            if (info.DumpSha256 is { } want && !want.Equals(r.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new RestoreRefusedException("فایل پایگاه دادهٔ پشتیبان با manifest.json آن نمی‌خواند (آسیب دیده یا عوض شده است)؛ چیزی جایگزین نشد.");
            if (info.Version is { } v && Newer(v)) throw new RestoreRefusedException($"این پشتیبان از نسخهٔ {v} روال است؛ ابتدا نسخهٔ {v} را نصب کنید.");
            return info;
        }

        public async Task Prepare(CancellationToken ct)
        {
            var r = Request;
            log.Step($"restore of {r.FileName} asked by {r.RequestedBy.Username} at {TehranClock.Format(r.RequestedAt)}");
            log.Secret(options.Db.Password);
            var manifest = IsBackup ? null : await DescribePackage(ct);
            var info = manifest is null ? await DescribeBackup(ct) : RestoreSourceInfo.Of(manifest);
            _info = info;

            // the master key: as asked, and only while raval.json still has the key it was asked under. The key the source
            // was written with is the request's: a package's manifest names it, and a backup's when it has one (else the key
            // of an earlier version's copy of raval.json, or none known)
            var current = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey);
            if (current != r.CurrentKeyId) throw new RestoreRefusedException("کلید اصلی raval.json پس از درخواست تغییر کرده است؛ دوباره درخواست کنید.");
            if (IsBackup ? info.KeyId is not null && info.KeyId != r.PackageKeyId : info.KeyId != r.PackageKeyId)
                throw new RestoreRefusedException(IsBackup ? "کلید پشتیبان با درخواست نمی‌خواند." : "کلید بسته با درخواست نمی‌خواند.");
            switch (r.Plan)
            {
                case "same" when r.PackageKeyId is not null && r.PackageKeyId == current:
                    break;
                case "adopt":
                    if (r.AdoptKey is null || string.IsNullOrWhiteSpace(options.Security.MasterKey)) throw new RestoreRefusedException("کلید امانی درخواست خوانده نشد.");
                    try { _adoptKey = new SecretProtector(options).Unprotect(r.AdoptKey); }
                    catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException)
                    {
                        throw new RestoreRefusedException("کلید امانی درخواست با کلید اصلی سرور باز نشد.");
                    }
                    // a backup that names no key takes the escrow given for it
                    if (MasterKeyEscrow.KeyIdOf(_adoptKey) != r.PackageKeyId && !(IsBackup && r.PackageKeyId is null))
                        throw new RestoreRefusedException(IsBackup ? "کلید امانی با کلید پشتیبان نمی‌خواند." : "کلید امانی با کلید بسته نمی‌خواند.");
                    log.Secret(_adoptKey);
                    break;
                case "foreign":
                    break;
                default:
                    throw new RestoreRefusedException("برنامهٔ کلید درخواست بازگردانی شناخته نیست.");
            }
            log.Info("master key: " + r.Reason);
            if (r.Warning is not null) log.Warn(r.Warning);

            foreach (var name in new[] { RestoreDb, BeforePrefix + "yyyyMMdd-HHmmss" })
                if (Encoding.UTF8.GetByteCount(name) > 63)
                    throw new RestoreRefusedException($"نام پایگاه داده ({_live}) برای بازگردانی از فایل بلند است.");

            // the account that creates databases: the superuser of raval.json, else the application's own
            await using (var c = new NpgsqlConnection(AdminCs("postgres")))
            {
                await c.OpenAsync(ct);
                var (super, createdb) = await c.QuerySingleAsync<(bool, bool)>("select rolsuper, rolcreatedb from pg_catalog.pg_roles where rolname = current_user");
                _adminIsSuper = super;
                if (!super && !createdb)
                    throw new RestoreRefusedException("حساب پایگاه دادهٔ raval.json اجازهٔ ساختن پایگاه داده ندارد؛ حساب مدیر PostgreSQL (db.adminUsername) را در raval.json بدهید.");
                if (!await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_catalog.pg_database where datname = @d)", new { d = _live }))
                    throw new RestoreRefusedException($"پایگاه دادهٔ {_live} پیدا نشد.");
                // the package's code runs as the application's account: never one that reaches past its own database
                if (await RestoreToc.Powers(c, options.Db.Username, ct) is { Count: > 0 } powers)
                {
                    log.Error($"the application's account {options.Db.Username} has {string.Join(", ", powers)}");
                    throw new RestoreRefusedException(AccountRefusal(options.Db.Username));
                }
            }

            // a package unpacked and checked (the dump and every attachment against their digests); a backup's dump and
            // attachment files are read where they lie
            var work = WorkFolder(options, r.Id);
            if (Directory.Exists(work)) Directory.Delete(work, true);
            string dump;
            string? blobs;
            if (manifest is null)
            {
                Directory.CreateDirectory(work);
                dump = Path.GetFullPath(r.File);
                blobs = r.Blobs;
            }
            else
            {
                var need = manifest.Dump.Bytes + manifest.Blobs.Bytes;
                try
                {
                    Directory.CreateDirectory(work);
                    var free = Volumes.Measure(work).Free;
                    if (free < need + (256L << 20))
                        throw new RestoreRefusedException($"فضای خالی دیسک پوشهٔ داده برای باز کردن بسته کافی نیست (دست‌کم {Math.Ceiling((need + (256L << 20)) / 1073741824.0).ToString(CultureInfo.InvariantCulture)} گیگابایت).");
                }
                catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException) { /* the extraction says what is wrong */ }
                log.Step("unpacking the package");
                await BackupPackage.Extract(Path.GetFullPath(r.File), work, ct);
                dump = Path.Combine(work, BackupPackage.DumpEntry);
                blobs = Path.Combine(work, "blobs");
            }

            log.Step("checking the dump's entries");
            var schemas = RavalSchemas();
            var list = Path.Combine(work, "restore.list");
            var kept = await RestoreToc.Plan(options, dump, list, schemas, log, ct, Fa);
            log.Info($"{kept} entries kept for pg_restore");

            log.Step($"creating {RestoreDb}");
            await DropRestoreDatabase();
            string[] extensions;
            await using (var c = new NpgsqlConnection(AdminCs(_live)))
            {
                await c.OpenAsync(ct);
                extensions = (await c.QueryAsync<string>("select extname::text from pg_catalog.pg_extension where extname::text <> 'plpgsql' order by 1")).ToArray();
            }
            _extensions = extensions;
            await using (var c = new NpgsqlConnection(AdminCs("postgres")))
            {
                await c.OpenAsync(ct);
                await c.ExecuteAsync($"create database {Ident(RestoreDb)} owner {Ident(options.Db.Username)} encoding 'UTF8' template template0");
                _created = true;
            }
            await using (var c = new NpgsqlConnection(AdminCs(RestoreDb)))
            {
                await c.OpenAsync(ct);
                foreach (var ext in extensions)
                {
                    try { await c.ExecuteAsync($"create extension if not exists {Ident(ext)} schema public"); }
                    catch (PostgresException e)
                    {
                        throw new RestoreRefusedException($"افزونهٔ {ext} در پایگاه دادهٔ تازه ساخته نشد ({e.MessageText}); حساب مدیر PostgreSQL (db.adminUsername) را در raval.json بدهید.");
                    }
                }
                // public, where the extensions are, is searched by every session that keeps the default search_path — the
                // superuser's too — and by default it is the database owner's: the application's account, as which the
                // package's code runs. It becomes the superuser's and nobody else creates in it, before the package's code
                // runs and for good (Raval keeps nothing of its own there), as setup leaves it
                if (_adminIsSuper && !string.Equals(Admin().User, options.Db.Username, StringComparison.Ordinal))
                {
                    try { await PgServer.LockPublic(c, options.Db.Username, ct); }
                    catch (SetupException)
                    {
                        throw new RestoreRefusedException($"حساب برنامه ({options.Db.Username}) هنوز می‌تواند در شِمای public پایگاه دادهٔ تازه چیز بسازد؛ چیزی جایگزین نشد.");
                    }
                    log.Info("schema public is the superuser's; the application's account creates nothing in it");
                }
                else log.Warn("schema public stays the database owner's (raval.json names no other superuser)");
            }

            log.Step("pg_restore as the application's account");
            // the application's account owns the live database: an entry of the package could drop or change it while it
            // runs as that account, so the database is lent to the superuser meanwhile; and the account may change its
            // own password and settings, which are compared afterwards (and put back)
            RestoreToc.RoleState role;
            string? liveBefore;
            await using (var c = new NpgsqlConnection(AdminCs("postgres")))
            {
                await c.OpenAsync(ct);
                role = await RestoreToc.Role(c, options.Db.Username, _adminIsSuper, ct);
                liveBefore = await RestoreToc.DatabaseState(c, _live, ct);
                if (_adminIsSuper && !string.Equals(Admin().User, options.Db.Username, StringComparison.Ordinal))
                {
                    await c.ExecuteAsync($"alter database {Ident(_live)} owner to current_user");
                    log.Info($"{_live} is owned by the superuser while pg_restore runs");
                }
                else log.Warn($"{_live} stays owned by the account pg_restore runs as (raval.json names no other superuser)");
            }
            var jobs = Math.Clamp(Environment.ProcessorCount / 2, 1, 4).ToString(CultureInfo.InvariantCulture);
            Exception? failed = null;
            try
            {
                await PgTools.Run(PgTools.Path(options, "pg_restore"),
                    ["--host", options.Db.Host, "--port", options.Db.Port.ToString(CultureInfo.InvariantCulture), "--username", options.Db.Username,
                     "--dbname", RestoreDb, "--no-password", "--no-owner", "--no-acl", "--role=" + options.Db.Username, "--exit-on-error",
                     "--jobs", jobs, "--use-list", list, dump],
                    options.Db.Password, "raval-restore", ct);
            }
            catch (Exception e) { failed = e; }
            finally
            {
                await GiveBack();
            }

            // whether pg_restore ended or failed (a password changed under it fails its next connection): the account and
            // the live database as they were, before anything else
            log.Step("checking the application's account and the restored catalog");
            await using (var c = new NpgsqlConnection(AdminCs("postgres")))
            {
                await c.OpenAsync(CancellationToken.None);
                var found = await RestoreToc.RoleChanges(c, role, CancellationToken.None);
                if (found.Count > 0) log.Error($"the {Noun} changed the application's account (put back): " + string.Join(", ", found));
                if (await RestoreToc.DatabaseState(c, _live, CancellationToken.None) != liveBefore) found.Add($"database {_live} changed");
                if (failed is null) found.AddRange(await RestoreToc.DatabaseProblems(c, RestoreDb, options.Db.Username, ct));
                if (found.Count > 0) throw new RestoreRefusedException($"{Fa} پایگاه داده یا حساب برنامه را تغییر داد و پذیرفته نشد: " + string.Join("، ", found.Take(5)) + ". چیزی جایگزین نشد.");
            }
            if (failed is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failed);
            await CheckCatalog(schemas, ct);

            long lastAudit;
            await using (var c = new NpgsqlConnection(AppCs(RestoreDb)))
            {
                await c.OpenAsync(ct);
                lastAudit = await c.ExecuteScalarAsync<long>("select coalesce(max(id), 0) from core.audit_log");
            }

            log.Step("migrations of this version");
            var copy = ConfigMerge.Clone(options);
            copy.Db.Database = RestoreDb;
            var profile = HardwareProfile.From(HardwareInfo.Detect(options.DataDir), copy);
            await using (var db = new Db(copy, profile))
            {
                var applied = await Migrator.MigrateAsync(db.Source, m => log.Info(m), ct);
                await Seeder.Run(db, new InstallLogger(log.Install), ct);
                log.Info($"{applied.Count} migration(s) applied");
            }

            await using (var c = new NpgsqlConnection(AppCs(RestoreDb)))
            {
                await c.OpenAsync(ct);
                if (r.Plan == "foreign")
                {
                    var demo = manifest?.Kind == "demo";
                    log.Step(demo ? "the package's audit rows are dropped (a demo)" : $"the {Noun}'s audit rows are set aside (another master key)");
                    _foreignRows = await SetAuditAside(c, lastAudit, !demo, r.PackageKeyId, ct);
                    log.Info($"{_foreignRows} audit rows {(demo ? "dropped" : "moved to core.audit_log_foreign")}; a new keyed chain starts");
                }
                var sessions = await c.ExecuteAsync("delete from iam.sessions");
                log.Info($"{sessions} sessions of the {Noun} removed");
                // the package was written while its own export ran (and perhaps a backup), a backup perhaps while one ran:
                // those rows and jobs would run again here, perhaps on another server, and their files are not here
                var stopped = await c.ExecuteAsync("""
                    update core.jobs set status = 'cancelled', finished_at = now(), locked_by = null, locked_until = null,
                           last_error = @error
                    where (kind = 'admin.export' and status in ('queued', 'running')) or (kind = 'admin.backup' and status = 'running')
                    """, new { error = $"در {FaThe} بازگردانده‌شده در جریان بود؛ دوباره اجرا نمی‌شود." });
                await c.ExecuteAsync("""
                    update core.backups set status = 'failed', finished_at = now(), error = @error
                    where status = 'running'
                    """, new { error = $"در {FaThe} بازگردانده‌شده در جریان بود." });
                if (stopped > 0) log.Info($"{stopped} export or backup job(s) the {Noun} was written during were cancelled");
                await CheckBlobRows(c, ct);
                // the stored secrets, with the key the restored server will use (the outcome's unreadableSecrets is asked of
                // the live database once the key is settled, Finish)
                var keyInUse = r.Plan == "adopt" ? _adoptKey : options.Security.MasterKey;
                var keyId = MasterKeyEscrow.KeyIdOf(keyInUse) ?? "(none)";
                var probe = await Backups.ProbeSecrets(c, keyInUse);
                if (probe is not { } p) log.Info($"the stored secrets were not checked (the {Noun}'s version keeps them elsewhere)");
                else if (p.Samples == 0) log.Info($"the {Noun} holds no stored secrets to check");
                else if (p.Opened == p.Samples) log.Info($"the stored secrets open with the master key {keyId} ({p.Samples} checked)");
                else
                {
                    log.Warn(SecretsUnreadable(p, keyId));
                    _toldUnreadable = keyId;
                }
                // the escrow given is known to open the key the restored server uses: recorded as tested
                if (r.Escrow is { } e && keyInUse is not null && MasterKeyEscrow.KeyIdOf(keyInUse) == e.KeyId)
                    await KeyCommand.RecordTested(c, new OpenedEscrow(keyInUse, e.KeyId, e.Id, e.Source, e.CreatedUtc, e.Machine, e.Note),
                        IsBackup ? "raval restore --key-file" : $"بازگردانی از فایل ({r.RequestedBy.Username})");
            }
            // the migrations and the clean-up wrote the package's tables, whose triggers are the package's code: once more
            log.Step("checking the catalog after the migrations");
            await CheckCatalog(schemas, ct);

            if (blobs is null) return;
            log.Step("attachment store (missing files only)");
            var copied = CopyBlobs(blobs, options.BlobsDir, ct);
            _blobs = (copied.Files, copied.Bytes);
            log.Info($"{_blobs.Files} missing files copied ({ModelFiles.FormatSize(_blobs.Bytes)})");
            if (copied.Refused > 0)
                log.Warn($"{copied.Refused} file(s) of the {Noun}'s attachment folder left out: not named by their content, or a link");
        }

        /// <summary>
        /// The attachment rows name their content in the store (<c>ab/cd/&lt;sha256&gt;</c>, <see cref="BlobStore.StorePath"/>),
        /// never a path of their own: a row of the package or backup that names another — a rooted path, one that climbs out
        /// of the store — is pointed back at its content, and one written "after" now stops giving its uploader the day of access
        /// to an unattached upload (<see cref="UploaderBlobAccess"/>) from now on. The store never serves, reads or
        /// collects a file such a row names anyway (<see cref="BlobStore.PathOf"/>); the person who restored is told.
        /// </summary>
        private async Task CheckBlobRows(NpgsqlConnection c, CancellationToken ct)
        {
            const string Canonical = "substr(sha256, 1, 2) || '/' || substr(sha256, 3, 2) || '/' || sha256";
            var named = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                $"select count(*) from core.blobs where sha256 !~ '^[0-9a-f]{{64}}$' or replace(storage_path, '\\', '/') <> {Canonical}", cancellationToken: ct));
            if (named > 0)
            {
                await c.ExecuteAsync(new CommandDefinition($$"""
                    update core.blobs set storage_path = {{Canonical}}
                    where sha256 ~ '^[0-9a-f]{64}$' and replace(storage_path, '\', '/') <> {{Canonical}}
                    """, cancellationToken: ct));
                Warn($"{named} attachment row(s) of the {Noun} named a path outside the attachment store: pointed back at their content, never served",
                    $"{PersianText.ToPersianDigits(named.ToString(CultureInfo.InvariantCulture))} ردیف فایل در {FaThe} بازگردانده‌شده مسیری بیرون از مخزن پیوست‌ها داشت؛ " +
                    "هیچ فایلی از بیرون مخزن به جای آن داده نمی‌شود.");
            }
            var later = await c.ExecuteAsync(new CommandDefinition(
                "update core.blobs set created_at = now() - interval '1 day' where created_at > now() + interval '5 minutes'", cancellationToken: ct));
            if (later > 0)
                Warn($"{later} attachment row(s) of the {Noun} were written after now: their time is put back",
                    $"{PersianText.ToPersianDigits(later.ToString(CultureInfo.InvariantCulture))} ردیف فایل در {FaThe} بازگردانده‌شده زمانی پس از اکنون داشت؛ زمانش به گذشته برگردانده شد.");
        }

        /// <summary>The warning of stored secrets that do not open with the key in use (<see cref="Backups.ProbeSecrets"/>):
        /// they must be entered again — or, from the command line, the escrow of the key the source was written with given.</summary>
        private string SecretsUnreadable((int Samples, int Opened) p, string keyId) =>
            $"{p.Samples - p.Opened} of {p.Samples} stored secrets do not open with the master key {keyId}: two-step sign-in, directory, mail, SMS, " +
            $"AI and webhook passwords stored before the {Noun} was written must be entered again" +
            (Request.RequestedBy.Id == Guid.Empty && Request.Plan != "adopt" ? $", or restore again with --key-file and the escrow of the key the {Noun} was written with" : "");

        /// <summary>
        /// The package's chain cannot be checked with this server's key: its events, checkpoints, anchors and checks go to
        /// <c>core.audit_log_foreign</c> (dropped for a demo) and the tables are emptied, so the sealer starts a new keyed
        /// chain. Rows written since the restore (migrations, the seed) stay for the new chain.
        /// </summary>
        private static async Task<long> SetAuditAside(NpgsqlConnection c, long lastAudit, bool keep, string? sourceKeyId, CancellationToken ct)
        {
            await using var tx = await c.BeginTransactionAsync(ct);
            await c.ExecuteAsync(tx.Cmd("select pg_advisory_xact_lock(@k)", new { k = AuditSealer.LockKey }, ct));
            await c.ExecuteAsync(tx.Cmd("""
                alter table core.audit_log disable trigger audit_log_guard;
                alter table core.audit_anchors disable trigger audit_anchors_append_only;
                alter table core.audit_checkpoints disable trigger audit_checkpoints_append_only;
                """, null, ct));
            long moved = 0;
            if (keep)
            {
                moved += await c.ExecuteAsync(tx.Cmd("""
                    insert into core.audit_log_foreign (kind, source_key_id, row)
                    select 'event', @sourceKeyId, to_jsonb(a) from core.audit_log a where a.id <= @lastAudit order by a.id
                    """, new { sourceKeyId, lastAudit }, ct));
                moved += await c.ExecuteAsync(tx.Cmd("""
                    insert into core.audit_log_foreign (kind, source_key_id, row) select 'checkpoint', @sourceKeyId, to_jsonb(x) from core.audit_checkpoints x order by x.seq;
                    insert into core.audit_log_foreign (kind, source_key_id, row) select 'anchor', @sourceKeyId, to_jsonb(x) from core.audit_anchors x order by x.at, x.id;
                    insert into core.audit_log_foreign (kind, source_key_id, row) select 'verification', @sourceKeyId, to_jsonb(x) from core.audit_verifications x order by x.id;
                    """, new { sourceKeyId }, ct));
            }
            var removed = await c.ExecuteAsync(tx.Cmd("delete from core.audit_log where id <= @lastAudit", new { lastAudit }, ct));
            removed += await c.ExecuteAsync(tx.Cmd("delete from core.audit_checkpoints; delete from core.audit_anchors; delete from core.audit_verifications;", null, ct));
            await c.ExecuteAsync(tx.Cmd("""
                alter table core.audit_checkpoints enable trigger audit_checkpoints_append_only;
                alter table core.audit_anchors enable trigger audit_anchors_append_only;
                alter table core.audit_log enable trigger audit_log_guard;
                """, null, ct));
            await tx.CommitAsync(ct);
            return keep ? moved : removed;
        }

        // ------------------------------------------------------------------ the swap

        public async Task Swap(CancellationToken ct)
        {
            log.Step($"replacing {_live} with the restored database");
            _before = BeforePrefix + Stamp();
            await using var c = new NpgsqlConnection(AdminCs("postgres"));
            await c.OpenAsync(ct);
            // the copy kept by the restore before is dropped: one copy is kept
            foreach (var old in await c.QueryAsync<string>("select datname::text from pg_catalog.pg_database where pg_catalog.starts_with(datname::text, @p) order by 1",
                         new { p = BeforePrefix }))
            {
                await c.ExecuteAsync($"drop database if exists {Ident(old)} with (force)");
                log.Info($"database {old} (kept by an earlier restore) dropped");
            }
            // recorded before the renames: a server stopped while they commit is finished or given up at its next start by
            // whether the database before is there under this name (Renamed)
            Request = Request with { Phase = "swapping", Before = _before };
            WriteJson(ApplyingFile(options), Request);
            for (var attempt = 1; ; attempt++)
            {
                await c.ExecuteAsync("""
                    select pg_catalog.pg_terminate_backend(pid) from pg_catalog.pg_stat_activity
                    where datname::text = any(@d) and pid <> pg_catalog.pg_backend_pid()
                    """, new { d = new[] { _live, RestoreDb } });
                try
                {
                    await using var tx = await c.BeginTransactionAsync(ct);
                    await c.ExecuteAsync($"alter database {Ident(_live)} rename to {Ident(_before)}", transaction: tx);
                    await c.ExecuteAsync($"alter database {Ident(RestoreDb)} rename to {Ident(_live)}", transaction: tx);
                    await tx.CommitAsync(ct);
                    break;
                }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ObjectInUse && attempt < 10)
                {
                    await Task.Delay(500 * attempt, ct);
                }
            }
            _created = false;
            log.Info($"the database before the restore is kept as {_before}");
        }

        private string Stamp() => stamp.Replace("-", "", StringComparison.Ordinal);

        /// <summary>Whether the renames of <see cref="Swap"/> were committed — they commit together, so the database before
        /// is under its new name (<see cref="RestoreRequest.Before"/>) only then; null when PostgreSQL does not say.</summary>
        public async Task<bool?> Renamed()
        {
            if (_before is null) return false;
            try
            {
                await using var c = new NpgsqlConnection(AdminCs("postgres"));
                await c.OpenAsync();
                return await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_catalog.pg_database where datname = @d)", new { d = _before });
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or SetupException or System.TimeoutException)
            {
                log.Warn($"whether {_before} is there is not known: {e.Message}");
                return null;
            }
        }

        // ------------------------------------------------------------------ after the swap

        /// <summary>After the swap (the restored database is live): the key, the heads, the audit row and the package's
        /// place. Nothing here throws: what fails is a warning in the outcome and the log.</summary>
        public async Task<JsonObject> Finish(CancellationToken ct)
        {
            var r = Request;
            var info = _info ?? SafeInfo(r);
            if (r.Plan == "adopt")
            {
                try
                {
                    _adoptKey ??= OpenAdoptKey(r);
                    if (_adoptKey is null)
                    {
                        if (MasterKeyEscrow.KeyIdOf(options.Security.MasterKey) != r.PackageKeyId)
                            Warn("the escrowed master key could not be opened again", "کلید امانی دوباره باز نشد؛ رمزهای ذخیره‌شده تا بازگردانی دوباره با فایل امانی خوانده نمی‌شوند.");
                    }
                    else if (MasterKeyEscrow.KeyIdOf(options.Security.MasterKey) != MasterKeyEscrow.KeyIdOf(_adoptKey))
                    {
                        log.Step($"adopting the {Noun}'s master key");
                        var adopted = Backups.AdoptKey(options, _adoptKey, log.Install);
                        if (!ReferenceEquals(adopted, options))
                        {
                            options.Security.MasterKey = adopted.Security.MasterKey;
                            options.Db.AdminPassword = adopted.Db.AdminPassword;
                            options.Server.CertificatePassword = adopted.Server.CertificatePassword;
                        }
                        else
                        {
                            // raval.json was not written (none, or it has the key already): this run takes the key, and the
                            // secrets of its configuration are encrypted with it again
                            log.Warn("raval.json was not changed: the master key is adopted for this run");
                            if (!File.Exists(options.ConfigFile))
                                _warnings.Add($"raval.json پیدا نشد؛ کلید اصلی {Fa} فقط برای همین اجرای سرور به کار رفت. آن را در raval.json بنویسید.");
                            var admin = ConfigMerge.Reveal(options, options.Db.AdminPassword);
                            var cert = ConfigMerge.Reveal(options, options.Server.CertificatePassword);
                            var reseal = (options.Db.AdminPassword?.StartsWith("v1:", StringComparison.Ordinal) ?? false,
                                          options.Server.CertificatePassword?.StartsWith("v1:", StringComparison.Ordinal) ?? false);
                            options.Security.MasterKey = _adoptKey;
                            var protector = new SecretProtector(options);
                            if (reseal.Item1) options.Db.AdminPassword = protector.Protect(admin!);
                            if (reseal.Item2) options.Server.CertificatePassword = protector.Protect(cert!);
                        }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or SetupException or JsonException
                                              or System.Security.Cryptography.CryptographicException or FormatException)
                {
                    Warn($"the master key was not adopted: {e.Message}", $"کلید اصلی {Fa} در raval.json نوشته نشد؛ آن را با `raval key` یا بازگردانی دوباره با فایل امانی بدهید.");
                }
            }
            // the stored secrets with the key now in use: a run resumed after the swap prepared nothing, and an adoption that
            // failed left the server's own key, so the log says it here when Prepare did not say it of this key
            var probe = await ProbeLive();
            bool? unreadable = probe is { } p ? p.Opened < p.Samples : null;
            var keyNow = MasterKeyEscrow.KeyIdOf(options.Security.MasterKey) ?? "(none)";
            if (probe is { } q && q.Opened < q.Samples && _toldUnreadable != keyNow) log.Warn(SecretsUnreadable(q, keyNow));
            string? aside = null;
            try
            {
                var copy = ConfigMerge.Clone(options);
                var profile = HardwareProfile.From(HardwareInfo.Detect(options.DataDir), copy);
                await using var db = new Db(copy, profile);
                try { aside = await AuditService.SetHeadsAside(db, options.DataDir, IsBackup ? r.File : r.FileName, ct); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Warn($"the audit chain heads were not set aside: {e.Message}", "سرآیندهای زنجیرهٔ رویدادنگار کنار گذاشته نشدند؛ پوشهٔ audit\\heads را جای دیگری ببرید.");
                }
                if (aside is not null) log.Info($"audit chain heads kept before this restore moved to {aside}");
                var details = new JsonObject
                {
                    ["file"] = r.FileName,
                    ["source"] = r.Source,
                    ["sha256"] = r.Sha256,
                    ["kind"] = info?.Kind,
                    ["version"] = info?.Version,
                    ["createdAt"] = info?.CreatedAt,
                    ["organization"] = info?.Organization,
                    ["counts"] = info?.Counts is { } counts ? JsonSerializer.SerializeToNode(counts, Json.Options) : null,
                    ["keyPlan"] = r.Plan,
                    ["keyReason"] = r.Reason,
                    ["packageKeyId"] = r.PackageKeyId,
                    ["auditRowsSetAside"] = _foreignRows,
                    ["unreadableSecrets"] = unreadable,
                    ["blobsCopied"] = _blobs.Files,
                    ["before"] = _before,
                    ["headsSetAside"] = aside,
                    ["requestedAt"] = r.RequestedAt,
                    ["log"] = log.FilePath,
                };
                await db.Exec("""
                    insert into core.audit_log (actor_id, actor_name, action, object_type, object_id, details)
                    values (@actor, @name, 'system.restored', 'backup', @id, @details)
                    """, new { actor = r.RequestedBy.ActorId, name = r.RequestedBy.Name, id = r.Id.ToString(), details = new Jsonb(details) }, ct);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or IOException)
            {
                Warn($"the restore was not audited in the restored database: {e.Message}", "بازگردانی در رویدادنگار پایگاه دادهٔ تازه ثبت نشد.");
            }

            // the package is kept with the ones restored before (a backup stays where it is)
            if (!IsBackup)
                try
                {
                    Directory.CreateDirectory(DoneFolder(options));
                    if (File.Exists(r.File)) File.Move(r.File, Path.Combine(DoneFolder(options), Path.GetFileName(r.File)), overwrite: true);
                    var described = Path.ChangeExtension(r.File, ".json");
                    if (File.Exists(described)) File.Move(described, Path.Combine(DoneFolder(options), Path.GetFileName(described)), overwrite: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Warn($"the package was not moved to {DoneFolder(options)}: {e.Message}"); }

            return new JsonObject
            {
                ["ok"] = true,
                ["at"] = DateTime.UtcNow,
                ["id"] = r.Id,
                ["fileName"] = r.FileName,
                ["sha256"] = r.Sha256,
                ["requestedBy"] = JsonSerializer.SerializeToNode(r.RequestedBy, Json.Options),
                ["requestedAt"] = r.RequestedAt,
                ["source"] = r.Source,
                ["kind"] = info?.Kind,
                ["version"] = info?.Version,
                ["createdAt"] = info?.CreatedAt,
                ["keyPlan"] = r.Plan,
                ["auditRowsSetAside"] = _foreignRows,
                ["unreadableSecrets"] = unreadable,
                ["blobsCopied"] = _blobs.Files,
                ["before"] = _before,
                ["warnings"] = new JsonArray([.. _warnings.Select(w => (JsonNode?)w)]),
                ["log"] = log.FilePath,
            };
        }

        private void Warn(string english, string persian)
        {
            log.Warn(english);
            _warnings.Add(persian);
        }

        /// <summary>
        /// The stored secrets of the restored database, live now (<see cref="Backups.ProbeSecrets"/>), with the master key in
        /// use: how many were tried and opened; null when that cannot be asked. Asked again once the key is settled: Prepare
        /// asked with the key the restore meant to use, but an adoption that failed leaves the server's own, and a run
        /// resumed after the swap asked nothing. The outcome's <c>unreadableSecrets</c>: the Operations page asks for the
        /// secrets again only when some do not open (so not after a package that holds none, a demo).
        /// </summary>
        private async Task<(int Samples, int Opened)?> ProbeLive()
        {
            try
            {
                await using var c = new NpgsqlConnection(AppCs(_live));
                await c.OpenAsync();
                return await Backups.ProbeSecrets(c, options.Security.MasterKey);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
            {
                log.Warn($"whether the stored secrets open with the master key in use is not known: {e.Message}");
                return null;
            }
        }

        /// <summary>What the source says of itself for a run resumed after the swap (null when it cannot be read).</summary>
        private static RestoreSourceInfo? SafeInfo(RestoreRequest r)
        {
            try
            {
                if (!File.Exists(r.File)) return null;
                return r.Source == "backup" ? RestoreSourceInfo.OfBackup(r.File) : RestoreSourceInfo.Of(BackupPackage.Inspect(r.File));
            }
            catch (Exception e) when (e is ApiException or IOException or UnauthorizedAccessException) { return null; }
        }

        private string? OpenAdoptKey(RestoreRequest r)
        {
            if (r.AdoptKey is null) return null;
            // a run cut off after the swap: raval.json has the old key (the request's) or already the adopted one
            try { return string.IsNullOrWhiteSpace(options.Security.MasterKey) ? null : new SecretProtector(options).Unprotect(r.AdoptKey); }
            catch (Exception e) when (e is System.Security.Cryptography.CryptographicException or FormatException) { return null; }
        }

        // ------------------------------------------------------------------ failure

        /// <summary>After a run cut off while pg_restore ran as the application's account (the account as it was before is
        /// not known then): its password as raval.json has it, as every run of setup sets it.</summary>
        public async Task ResetAccount()
        {
            try
            {
                var (user, _) = Admin();
                if (string.Equals(user, options.Db.Username, StringComparison.Ordinal) || string.IsNullOrEmpty(options.Db.Password)) return;
                await using var c = new NpgsqlConnection(AdminCs("postgres"));
                await c.OpenAsync();
                if (!await c.ExecuteScalarAsync<bool>("select rolsuper from pg_catalog.pg_roles where rolname = current_user")) return;
                await c.ExecuteAsync($"alter role {Ident(options.Db.Username)} with login password {Literal(options.Db.Password)}");
                log.Info($"the password of {options.Db.Username} set from raval.json");
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or SetupException)
            {
                log.Warn($"the password of {options.Db.Username} was not set from raval.json: {e.Message} (raval setup sets it)");
            }
        }

        /// <summary>The live database back to the application's account (it was lent to the superuser while pg_restore ran;
        /// as setup leaves it, so also after a run cut off).</summary>
        public async Task GiveBack()
        {
            try
            {
                var (user, _) = Admin();
                if (string.Equals(user, options.Db.Username, StringComparison.Ordinal)) return;
                await using var c = new NpgsqlConnection(AdminCs("postgres"));
                await c.OpenAsync();
                if (!await c.ExecuteScalarAsync<bool>("select rolsuper from pg_catalog.pg_roles where rolname = current_user")) return;
                await c.ExecuteAsync($"""
                    do $$ begin
                      if exists (select 1 from pg_catalog.pg_database where datname::text = {Literal(_live)}
                                 and pg_catalog.pg_get_userbyid(datdba)::text <> {Literal(options.Db.Username)}) then
                        execute pg_catalog.format('alter database %I owner to %I', {Literal(_live)}, {Literal(options.Db.Username)});
                      end if;
                    end $$
                    """);
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or SetupException)
            {
                log.Warn($"{_live} was not given back to {options.Db.Username}: {e.Message} (alter database {_live} owner to {options.Db.Username})");
            }
        }

        private static string Literal(string s) => "'" + s.Replace("'", "''") + "'";

        public async Task DropRestoreDatabase()
        {
            try
            {
                await using var c = new NpgsqlConnection(AdminCs("postgres"));
                await c.OpenAsync();
                if (await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_catalog.pg_database where datname = @d)", new { d = RestoreDb }))
                {
                    await c.ExecuteAsync($"drop database if exists {Ident(RestoreDb)} with (force)");
                    log.Info($"{RestoreDb} dropped");
                }
                _created = false;
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException or SetupException)
            {
                if (_created) log.Warn($"{RestoreDb} was not dropped: {e.Message}");
            }
        }

        /// <summary>A refused restore is audited in the database that stays.</summary>
        public async Task AuditFailure(string error)
        {
            try
            {
                await using var c = new NpgsqlConnection(AppCs(_live));
                await c.OpenAsync();
                var r = Request;
                await c.ExecuteAsync("""
                    insert into core.audit_log (actor_id, actor_name, action, object_type, object_id, details)
                    values (@actor, @name, 'system.restore_failed', 'backup', @id, @details::jsonb)
                    """, new
                {
                    actor = r.RequestedBy.ActorId, name = r.RequestedBy.Name, id = r.Id.ToString(),
                    details = new JsonObject { ["file"] = r.FileName, ["sha256"] = r.Sha256, ["error"] = error, ["log"] = log.FilePath }.ToJsonString(Json.Options),
                });
            }
            catch (Exception e) when (e is NpgsqlException or InvalidOperationException) { log.Warn($"the refusal was not audited: {e.Message}"); }
        }

        public void RemoveWork()
        {
            try
            {
                var work = WorkFolder(options, Request.Id);
                if (Directory.Exists(work)) Directory.Delete(work, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log.Warn($"the work folder was not removed: {e.Message}"); }
        }
    }

    /// <summary>
    /// <c>raval serve</c> as a Windows service with a restore waiting: the service manager gives a service seconds to answer,
    /// and a restore takes minutes. The process answers it first (the service reads as running), applies the restore, then
    /// stops with <see cref="HardwareTierService.RestartExitCode"/> so that the service's recovery actions start the
    /// restored server (as the hardware tier's restart does). A stop asked meanwhile cancels what is not yet done (the
    /// database in use stays, unless the swap was made) and ends without a restart. Returns the exit code of the process.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static int RunAsWindowsService(RavalOptions options)
    {
        using var service = new RestoreService(options);
        ServiceBase.Run(service);
        return service.ExitCode;
    }

    [SupportedOSPlatform("windows")]
    private sealed class RestoreService : ServiceBase
    {
        private readonly RavalOptions _options;
        private readonly CancellationTokenSource _stop = new();
        private Task? _run;
        private volatile bool _done;

        public RestoreService(RavalOptions options)
        {
            _options = options;
            ServiceName = AppInfo.ServiceName;
            CanStop = true;
            CanShutdown = true;
        }

        protected override void OnStart(string[] args) => _run = Task.Run(async () =>
        {
            try { await ApplyPending(_options, null, _stop.Token); }
            catch (Exception e) { Console.Error.WriteLine($"restore: {e.Message}"); }
            finally
            {
                _done = true;
                if (!_stop.IsCancellationRequested)
                {
                    ExitCode = HardwareTierService.RestartExitCode;
                    Stop();
                }
            }
        });

        protected override void OnStop() => Halt();
        protected override void OnShutdown() => Halt();

        private void Halt()
        {
            if (_done || _run is null) return;
            _stop.Cancel();
            while (!_run.Wait(TimeSpan.FromSeconds(10))) RequestAdditionalTime(30_000);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) _stop.Dispose();
            base.Dispose(disposing);
        }
    }

    /// <summary>Whether <paramref name="version"/> is newer than this program's (a package of a newer version is refused).</summary>
    public static bool Newer(string version) => Newer(version, AppInfo.Version);

    internal static bool Newer(string version, string current) =>
        System.Version.TryParse(Core(version), out var v) && System.Version.TryParse(Core(current), out var c) && v > c;

    private static string Core(string v) => v.Split('+', '-')[0];
}

/// <summary>A restore refused with a reason for people (Persian).</summary>
public sealed class RestoreRefusedException(string message) : Exception(message);

/// <summary>A restore's log: <c>&lt;data&gt;/logs/restore-&lt;time&gt;.log</c> and the console, and the server's log when given.</summary>
internal sealed class RestoreLog : IDisposable
{
    private readonly ILogger? _logger;
    private readonly bool _owned;
    public InstallLog Install { get; }
    public string? FilePath => Install.FilePath;

    public RestoreLog(RavalOptions o, string stamp, ILogger? logger)
    {
        _logger = logger;
        _owned = true;
        Install = new InstallLog();
        Install.Open(Path.Combine(o.LogsDir, $"restore-{stamp}.log"), $"restore {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
    }

    /// <summary>Into the log of <c>raval restore</c>, which stays the command's (not closed here); opened on
    /// <c>restore-&lt;time&gt;.log</c> when it has no file (no logs folder in the data folder).</summary>
    public RestoreLog(RavalOptions o, string stamp, InstallLog into)
    {
        Install = into;
        if (into.FilePath is null) into.Open(Path.Combine(o.LogsDir, $"restore-{stamp}.log"), $"restore {AppInfo.Version} {TehranClock.Format(DateTime.UtcNow)}");
    }

    public void Secret(string? value) => Install.Secret(value);
    public void Info(string m) { Install.Info(m); _logger?.LogInformation("{Message}", Install.Mask(m)); }
    public void Step(string m) { Install.Step(m); _logger?.LogInformation("{Message}", Install.Mask("==> " + m)); }
    public void Warn(string m) { Install.Warn(m); _logger?.LogWarning("{Message}", Install.Mask(m)); }
    public void Error(string m) { Install.Error(m); _logger?.LogError("{Message}", Install.Mask(m)); }
    public void Dispose()
    {
        if (_owned) Install.Dispose();
    }
}
