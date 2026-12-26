using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Cryptography.X509Certificates;
using System.ServiceProcess;
using System.Text;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Persian;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Seed;
using Raval.Modules.Admin;

namespace Raval.App.Install;

/// <summary>`raval setup`: first installation and upgrades (idempotent). See <see cref="SetupOptions.Usage"/>.</summary>
internal static class SetupCommand
{
    public static async Task<int> Run(string[] args)
    {
        SetupOptions o;
        try { o = SetupOptions.Parse(args); }
        catch (UsageException e)
        {
            Console.Error.WriteLine("error: " + e.Message);
            Console.Error.WriteLine();
            Console.Error.WriteLine(SetupOptions.Usage);
            return 2;
        }
        if (o.Help) { Console.WriteLine(SetupOptions.Usage); return 0; }
        if (!o.Dev && !OperatingSystem.IsWindows()) { Console.WriteLine(SetupOptions.NotWindows); return 2; }
        using var log = new InstallLog();
        log.Secret(o.CertPassword);
        log.Secret(o.DbPassword);
        log.Secret(o.AdminPassword);
        var run = new SetupRun(o, log);
        try
        {
            await run.Execute();
            return 0;
        }
        catch (Exception e)
        {
            var reason = e is SetupException or UsageException ? e.Message : e.ToString();
            log.Error("SETUP FAILED: " + reason);
            run.OnFailure(reason);
            return 1;
        }
    }
}

/// <summary>One run of `raval setup`: every step is safe to repeat, so a failed run is fixed and run again.</summary>
internal sealed class SetupRun(SetupOptions o, InstallLog log)
{
    private const string PasswordAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";

    private readonly InstallNames _names = InstallNames.Current;
    private readonly List<string> _wasRunning = [];
    /// <summary>The services this run held (<see cref="WinServices.Hold"/>): configured again by it, or given their
    /// start types back when it fails.</summary>
    private readonly List<string> _held = [];
    private string _dataDir = "";
    private string _installDir = "";
    private RavalOptions? _existing;
    private JsonObject? _raw;
    private RavalOptions _cfg = null!;
    private HardwareInfo _hw = null!;
    private HardwareProfile _profile = null!;
    private string _host = "";
    private int _https, _http, _pg;
    private bool _usersExist;

    /// <summary>The Windows installation (with or without services); otherwise the development mode.</summary>
    private bool Windows => OperatingSystem.IsWindows() && !o.Dev;
    private bool Services => Windows && !o.NoService;
    private string ConfigFile => Path.Combine(_dataDir, _names.ConfigFile);
    private string DbDir => _cfg.Db.PgDataDir ?? Path.Combine(_dataDir, "db");
    private string PgBin => _cfg.Db.PgBinDir ?? Path.Combine(_installDir, _names.PgsqlFolder, "bin");
    private string ExePath => Path.Combine(_installDir, OperatingSystem.IsWindows() ? "raval.exe" : "raval");
    private string SetupUrlFile => Path.Combine(_dataDir, "setup-url.txt");

    private static string NewPassword() => RandomNumberGenerator.GetString(PasswordAlphabet, 32);
    private static string Off(int port) => port == 0 ? "off" : port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public async Task Execute()
    {
        log.Info($"raval setup {AppInfo.Version} ({(o.Dev ? "development" : o.NoService ? "Windows, no services" : "Windows services")}): {o}");
        ResolvePaths();
        PrepareDataDir();
        if (Windows) SecureProgramFolder();
        Load();
        // an installation set up again — the installer has replaced the program by now: until this run has migrated the
        // database, the server applies no migration of this version on its own (SetupPending), whatever step fails
        if (_existing is not null) MarkPending();
        if (Windows) StopRunning();
        ChooseNetwork();
        BuildConfig();
        Save();
        Certificate();
        Save();
        if (Windows) await WindowsDatabase();
        else await DevDatabase();
        await MigrateAndSeed();
        await CheckOutboundHosts();
        FirstRun();
        Models();
        if (Windows) { AppService(); Integrate(); }
        Save();
        if (Services && !o.NoStart) await StartApp();
        Summary();
    }

    // ----- paths and the data folder ---------------------------------------------------------------------------------

    private void ResolvePaths()
    {
        _installDir = InstallPaths.Normalize(o.InstallDir ?? AppContext.BaseDirectory);
        string? registered = null;
        if (Windows && OperatingSystem.IsWindows())
        {
            if (!WinMachine.IsElevated()) throw new SetupException("run `raval setup` from an elevated prompt (Run as administrator)");
            if (InstallPaths.ProgramDirProblem(_installDir, InstallPaths.SystemFolders()) is { } misplaced) throw new SetupException(misplaced);
            if (!File.Exists(ExePath)) throw new SetupException($"{ExePath} not found: --install-dir must be the program folder (raval.exe, pgsql\\, llama\\)");
            var bin = Path.Combine(_installDir, _names.PgsqlFolder, "bin");
            foreach (var exe in new[] { "postgres", "initdb", "pg_ctl", "pg_dump", "pg_restore" })
                if (!File.Exists(PgServer.Exe(bin, exe))) throw new SetupException($"PostgreSQL is incomplete: {PgServer.Exe(bin, exe)} is missing (repair the installation)");
            registered = WinMachine.RegistryValue(_names, "DataDir");
        }
        _dataDir = InstallPaths.Normalize(o.DataDir ?? registered ?? RavalConfig.DefaultDataDir());
        if (registered is not null && !InstallPaths.Normalize(registered).Equals(_dataDir, StringComparison.OrdinalIgnoreCase) && InstallPaths.IsOurs(registered, _names))
            log.Warn($"the earlier installation's data stays in {registered}; this installation uses {_dataDir} (nothing is moved: raval backup there, raval restore here)");
        var problem = InstallPaths.DataDirProblem(_dataDir, InstallPaths.SystemFolders(), Directory.Exists(_dataDir), InstallPaths.IsEmptyDir(_dataDir),
            InstallPaths.IsOurs(_dataDir, _names), ignoreCase: OperatingSystem.IsWindows());
        if (problem is not null) throw new SetupException(problem);
    }

    private void PrepareDataDir()
    {
        var created = !Directory.Exists(_dataDir);
        Directory.CreateDirectory(_dataDir);
        if (Windows && OperatingSystem.IsWindows())
        {
            // before any secret is written: Administrators and SYSTEM only (nothing inherited from C:\ProgramData or a
            // drive root); the services' own grants are added once they exist. An upgrade finds it locked already.
            if (!WinAcl.IsProtected(_dataDir) || !WinAcl.Has(_dataDir, WinAcl.Administrators, FileSystemRights.FullControl, inherited: true))
                WinAcl.LockFolder(_dataDir, log);
            if (o.NoService && !WinAcl.Has(_dataDir, WinMachine.CurrentUserSid(), FileSystemRights.FullControl, inherited: true))
                WinAcl.Grant(_dataDir, log, (WinMachine.CurrentUserSid(), "(OI)(CI)F"));
            // recorded at once, not only when setup succeeds: the uninstaller (and `uninstall --purge`) and the next
            // installer run find the folder this installation uses even after a setup that failed later on
            WinMachine.WriteRegistry(_names, new Dictionary<string, string> { ["InstallDir"] = _installDir, ["DataDir"] = _dataDir });
        }
        File.WriteAllText(Path.Combine(_dataDir, _names.DataMarker),
            "Raval data folder: database, attachments, backups, logs and keys. `raval uninstall --purge` deletes it.\r\n");
        foreach (var d in _names.DataFolders) Directory.CreateDirectory(Path.Combine(_dataDir, d));
        var errorFile = Path.Combine(_dataDir, "logs", "setup-error.txt");
        if (File.Exists(errorFile)) File.Delete(errorFile);
        log.Open(Path.Combine(_dataDir, "logs", "setup.log"), $"raval setup {AppInfo.Version} - {TehranClock.Format(DateTime.UtcNow)} - {Environment.UserName}@{Environment.MachineName}");
        log.Info($"data folder {_dataDir}{(created ? " (new)" : "")}; program folder {_installDir}");
    }

    /// <summary>The program folder holds what the services run (raval.exe, PostgreSQL, llama.cpp) and goes on the machine
    /// PATH, so only Administrators and SYSTEM may change it - before setup runs anything from it or registers it.
    /// Under C:\Program Files that is inherited; a folder elsewhere (/DIR=D:\Raval) inherits the drive's permissions,
    /// where every user may add files (a DLL there runs in the services, in this setup and, through PATH, in SYSTEM
    /// services that look for a missing DLL).</summary>
    private void SecureProgramFolder()
    {
        if (!OperatingSystem.IsWindows()) return;
        var (rules, owner) = WinAcl.Describe(_installDir);
        var problems = FolderAccess.ProgramFolderProblems(rules, owner, WinMachine.CurrentUserSid());
        if (problems.Count == 0) return;
        log.Info($"program folder {_installDir}: {string.Join("; ", problems)}; from now on only Administrators and SYSTEM may change it");
        try { WinAcl.LockProgramFolder(_installDir, log); }
        catch (SetupException e) { throw new SetupException($"the permissions of the program folder {_installDir} could not be set ({e.Message}): install into an NTFS folder, e.g. C:\\Program Files\\Raval"); }
        var (after, afterOwner) = WinAcl.Describe(_installDir);
        if (FolderAccess.ProgramFolderProblems(after, afterOwner, WinMachine.CurrentUserSid()) is { Count: > 0 } left)
            throw new SetupException($"the program folder {_installDir} is still open to changes: {string.Join("; ", left)}");
    }

    private void Load()
    {
        (_existing, _raw) = ConfigMerge.ReadExisting(ConfigFile);
        if (_existing is null)
        {
            log.Info("first installation in this data folder");
            return;
        }
        log.Info($"{ConfigFile} found: upgrade in place (master key, passwords, ports and settings are kept)");
        log.Secret(_existing.Security.MasterKey);
        log.Secret(_existing.Db.Password);
        log.Secret(_existing.Security.SetupToken);
        try
        {
            log.Secret(ConfigMerge.Reveal(_existing, _existing.Db.AdminPassword));
            log.Secret(ConfigMerge.Reveal(_existing, _existing.Server.CertificatePassword));
        }
        catch (SetupException e) { log.Warn(e.Message); }
    }

    private void StopRunning()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var s in new[] { _names.AppService, _names.DbService })
            if (WinServices.Status(s) is { } st && st != ServiceControllerStatus.Stopped) _wasRunning.Add(s);
        if (_wasRunning.Count > 0) log.Step("stopping " + string.Join(" and ", _wasRunning));
        // held until this run configures them again (or gives them back when it fails): a restart Windows' recovery
        // has already queued (RavalDB stops with an error after a crash or a failed start) would otherwise start them in
        // the middle of the setup, with the old configuration, or while processes of the installation are ended
        foreach (var s in new[] { _names.AppService, _names.DbService })
            if (WinServices.Hold(s, log)) _held.Add(s);
        WinServices.Stop(_names.AppService, log, TimeSpan.FromMinutes(2));
        WinServices.Stop(_names.DbService, log, DbServicePlan.StopWait);
        if (o.NoService && _existing?.Db.PgBinDir is { } bin && _existing.Db.PgDataDir is { } pgData && File.Exists(Path.Combine(pgData, "postmaster.pid")))
            Proc.Run(PgServer.Exe(bin, "pg_ctl"), ["stop", "-D", pgData, "-m", "fast", "-w", "-t", "120"], log, new ProcOptions { Check = false });
        // their child processes (postgres, llama-server) may outlive the services' stop by a moment, and a PostgreSQL
        // child left from a crash (even one that never ran) keeps the cluster's shared memory and port: found by the
        // path of its program and ended
        ProcessTools.WaitForInstallation(_installDir, _names, TimeSpan.FromSeconds(30), log, kill: true);
    }

    // ----- configuration ---------------------------------------------------------------------------------------------

    private void ChooseNetwork()
    {
        var taken = new HashSet<int>();
        int Note(PortChoice c)
        {
            if (c.Note is not null) log.Info(c.Note);
            return c.Port;
        }
        if (Windows) _pg = Note(PortPicker.Pick("PostgreSQL", o.PgPort, _existing?.Db.Port, PortPicker.Pg, p => PortPicker.IsFree(p, loopbackOnly: true), taken));
        else
        {
            // development: the PostgreSQL that already runs there
            _pg = o.PgPort.Mode == PortMode.Explicit ? o.PgPort.Port : _existing?.Db.Port ?? 5432;
            taken.Add(_pg);
        }
        var httpsRequest = o.HttpsPort;
        if (o.Dev && !o.HttpsGiven) httpsRequest = _existing is { Server.HttpsPort: > 0 } ? PortRequest.Auto : PortRequest.Off;
        _https = Note(PortPicker.Pick("HTTPS", httpsRequest, _existing?.Server.HttpsPort, o.Dev ? PortPicker.DevHttps : PortPicker.Https, p => PortPicker.IsFree(p), taken));
        _http = Note(PortPicker.Pick("HTTP", o.HttpPort, _existing?.Server.HttpPort, o.Dev ? PortPicker.DevHttp : PortPicker.Http, p => PortPicker.IsFree(p), taken));
        if (_https == 0 && _http == 0) throw new SetupException("HTTPS and HTTP cannot both be turned off");
        if (_https == 0 && !o.Dev) log.Warn("HTTPS is off: passwords and data cross the network unencrypted");
        _host = o.Host ?? (_existing is { Server.HostName: { Length: > 0 } h } ? h : o.Dev ? "localhost" : DetectHostName());
        log.Info($"host name {_host}; HTTPS {Off(_https)}, HTTP {Off(_http)}, PostgreSQL {_pg} (127.0.0.1)");
    }

    private static string DetectHostName()
    {
        try
        {
            var fqdn = Dns.GetHostEntry(string.Empty).HostName.Trim().TrimEnd('.').ToLowerInvariant();
            if (TlsCertificates.IsDnsName(fqdn)) return fqdn;
        }
        catch { /* no resolver: the computer name */ }
        return Environment.MachineName.ToLowerInvariant();
    }

    private void BuildConfig()
    {
        if (o.Dev && string.IsNullOrEmpty(_existing?.Db.Password) && o.DbPassword is null && o.AdminUser is null)
            throw new SetupException("--dev needs a database account: --db-user and --db-password, or --admin-user and --admin-password (a superuser that creates the role, the database and the extensions)");
        var input = new ConfigInputs
        {
            DataDir = _dataDir,
            HostName = _host,
            HttpsPort = _https,
            HttpPort = _http,
            PgPort = _pg,
            Profile = o.Profile,
            Ai = o.Ai,
            PgBinDir = Windows ? Path.Combine(_installDir, _names.PgsqlFolder, "bin") : null,
            // raval.json stores it as an absolute path: a data folder now elsewhere takes its cluster along
            PgDataDir = Windows ? ConfigMerge.ClusterDir(_existing?.Db.PgDataDir, _existing?.DataDir, _dataDir) : null,
            LlamaDir = Windows ? Path.Combine(_installDir, _names.LlamaFolder) : null,
            DbHost = Windows ? "127.0.0.1" : o.DbHost,
            DbName = o.Dev ? o.DbName : null,
            DbUser = o.Dev ? o.DbUser : null,
            DbPassword = o.Dev ? o.DbPassword : null,
            AdminUser = o.Dev ? o.AdminUser : null,
            AdminPassword = o.Dev ? o.AdminPassword : null,
        };
        _cfg = ConfigMerge.Apply(_existing, input, _names, NewPassword, SecretProtector.NewKey);
        if (Windows) ConfigMerge.EnsureAdmin(_cfg, _names, NewPassword);
        if (Windows && _existing is not null) CheckExistingCluster();
        log.Secret(_cfg.Security.MasterKey);
        log.Secret(_cfg.Db.Password);
        log.Secret(ConfigMerge.Reveal(_cfg, _cfg.Db.AdminPassword));
        _hw = HardwareInfo.Detect(_dataDir);
        _profile = HardwareProfile.From(_hw, _cfg);
        var gpus = _hw.Gpus.Count == 0 ? "no graphics adapter found" : string.Join(", ", _hw.Gpus.Select(g => $"{g.Name} ({g.Class}{(g.TotalMb > 0 ? $", {g.TotalMb} MB" : "")})"));
        log.Info($"hardware: {_hw.TotalRamMb} MB memory, {_hw.LogicalCores} logical / {_hw.PhysicalCores} physical cores, {gpus}; " +
                 $"laptop: {(_hw.Laptop ? "yes" : "no")} ({_hw.Kind.Reason}); " +
                 $"profile {_profile.Tier} ({_profile.Source}; database pool {_profile.DbPoolSize}, AI slots {_profile.AiSlots}, model tier {_profile.ModelTier}); local AI {_cfg.Ai.Runtime}");
    }

    /// <summary>An existing installation's database cluster (raval.json's db.pgDataDir) is never replaced by an empty
    /// new one: when it is missing from a data folder that came from elsewhere, or from a place outside the data
    /// folder, setup stops before raval.json is rewritten, so every run stops until the cluster is back.</summary>
    private void CheckExistingCluster()
    {
        var db = _cfg.Db.PgDataDir!;
        if (_existing!.Db.PgDataDir is { Length: > 0 } was && !was.Equals(db, StringComparison.OrdinalIgnoreCase))
            log.Info($"{ConfigFile} was written for the data folder {_existing.DataDir}: the database cluster is now {db} (was {was})");
        if (ConfigMerge.MissingClusterProblem(_existing.DataDir, _dataDir, db, PgServer.ClusterMajor(db) is not null) is { } problem)
            throw new SetupException($"{ConfigFile} {problem}");
    }

    private void Save()
    {
        ConfigMerge.Write(_cfg, _raw);
        _raw = ConfigMerge.ToJson(_cfg, _raw);
    }

    // ----- HTTPS certificate -----------------------------------------------------------------------------------------

    private void Certificate()
    {
        if (_cfg.Server.HttpsPort == 0) return;
        var tls = Path.Combine(_dataDir, "tls");
        Directory.CreateDirectory(tls);
        var pfx = Path.Combine(tls, "raval.pfx");
        var protector = new SecretProtector(_cfg);
        var now = DateTime.UtcNow;
        if (o.Cert is not null)
        {
            var source = Path.GetFullPath(o.Cert);
            if (!File.Exists(source)) throw new SetupException($"certificate file not found: {source}");
            using var given = TlsCertificates.LoadForCheck(source, o.CertPassword);
            var info = TlsCertificates.Describe(given);
            var problems = TlsCertificates.Problems(info, _cfg.Server.HostName, now);
            if (!info.HasPrivateKey || info.NotAfterUtc <= now)
                throw new SetupException($"the certificate {source} cannot be used: {string.Join("; ", problems)}");
            foreach (var p in problems) log.Warn($"certificate {info.Subject}: {p}");
            if (File.Exists(pfx)) File.Copy(pfx, Path.Combine(tls, $"raval-{Backups.Stamp()}.pfx.old"), overwrite: true);
            if (!Path.GetFullPath(source).Equals(Path.GetFullPath(pfx), StringComparison.OrdinalIgnoreCase)) File.Copy(source, pfx, overwrite: true);
            File.WriteAllBytes(Path.Combine(tls, "raval.cer"), given.Export(X509ContentType.Cert));
            _cfg.Server.CertificatePath = null;
            _cfg.Server.CertificatePassword = string.IsNullOrEmpty(o.CertPassword) ? null : protector.Protect(o.CertPassword);
            log.Info($"HTTPS certificate of the bank: {info.Subject}, issued by {info.Issuer}, valid until {TlsCertificates.Day(info.NotAfterUtc)} (copied to {pfx})");
            return;
        }
        var path = _cfg.Server.CertificatePath ?? pfx;
        if (File.Exists(path))
        {
            try
            {
                using var current = TlsCertificates.LoadForCheck(path, ConfigMerge.Reveal(_cfg, _cfg.Server.CertificatePassword));
                var info = TlsCertificates.Describe(current);
                var problems = TlsCertificates.Problems(info, _cfg.Server.HostName, now);
                if (!info.Ours || problems.Count == 0)
                {
                    foreach (var p in problems) log.Warn($"certificate {info.Subject}: {p}");
                    log.Info($"HTTPS certificate kept: {info.Subject}, valid until {TlsCertificates.Day(info.NotAfterUtc)}");
                    return;
                }
                log.Info($"the self-signed certificate is replaced: {string.Join("; ", problems)}");
            }
            catch (SetupException e) when (_cfg.Server.CertificatePath is null)
            {
                log.Warn($"{e.Message}: a new self-signed certificate is made");
            }
        }
        else if (_cfg.Server.CertificatePath is not null) throw new SetupException($"server.certificatePath {path} of raval.json does not exist");

        var (dns, ips) = TlsCertificates.LocalNames(_cfg.Server.HostName);
        using var cert = TlsCertificates.CreateSelfSigned(_cfg.Server.HostName, dns, ips, DateTimeOffset.UtcNow, years: 5);
        var password = Tokens.New();
        log.Secret(password);
        File.WriteAllBytes(pfx + ".tmp", cert.Export(X509ContentType.Pkcs12, password));
        File.Move(pfx + ".tmp", pfx, overwrite: true);
        File.WriteAllBytes(Path.Combine(tls, "raval.cer"), cert.Export(X509ContentType.Cert));
        _cfg.Server.CertificatePath = null;
        _cfg.Server.CertificatePassword = protector.Protect(password);
        var names = TlsCertificates.Describe(cert);
        log.Info($"self-signed HTTPS certificate for {string.Join(", ", names.DnsNames.Concat(names.IpAddresses))}, valid until {TlsCertificates.Day(cert.NotAfter)}; " +
                 $"browsers trust it once {Path.Combine(tls, "raval.cer")} is installed as a trusted root (group policy), or use --cert with the bank's certificate");
    }

    // ----- PostgreSQL ------------------------------------------------------------------------------------------------

    private string AdminPassword() => ConfigMerge.Reveal(_cfg, _cfg.Db.AdminPassword) ?? throw new SetupException("db.adminPassword is missing in raval.json");

    private PgTuneInput TuneInput() => new(_hw.TotalRamMb, _hw.LogicalCores, _profile.Tier,
        _cfg.Db.MaxPoolSize > 0 ? _cfg.Db.MaxPoolSize : Math.Max(_profile.DbPoolSize, 10), _cfg.Ai.Runtime != "off", OperatingSystem.IsWindows(), _cfg.Db.Port);

    private async Task WindowsDatabase()
    {
        if (!OperatingSystem.IsWindows()) return;
        var bin = PgBin;
        var db = DbDir;
        log.Step("PostgreSQL");
        var major = PgServer.BinariesMajor(bin, log);
        var cluster = PgServer.ClusterMajor(db);
        string? grantedUser = null;
        if (cluster is null)
        {
            if (!InstallPaths.IsEmptyDir(db))
                throw new SetupException($"{db} is not empty but holds no PostgreSQL cluster (PG_VERSION is missing): move its files away and run setup again");
            Directory.CreateDirectory(db);
            // initdb gives up its administrator rights (a restricted token): the installing account gets its own grant
            grantedUser = WinMachine.CurrentUserSid();
            WinAcl.LockFolder(db, log, (grantedUser, "(OI)(CI)F"));
            log.Step($"initdb: PostgreSQL {major} cluster in {db} (UTF8, ICU fa-IR collation, Unicode character classes, SCRAM, data checksums)");
            PgServer.InitCluster(bin, db, _cfg.Db.AdminUsername!, AdminPassword(), log);
        }
        else if (cluster != major)
        {
            throw new SetupException($"the cluster in {db} is PostgreSQL {cluster} but the installed binaries are PostgreSQL {major}: " +
                "a major version change needs pg_upgrade, or `raval backup` with the old version and `raval restore` into a new data folder");
        }
        else log.Info($"PostgreSQL {major} cluster found in {db}");

        PgServer.WriteConfig(db, TuneInput(), log);

        if (Services)
        {
            // the service first: its virtual account (and so its SID) exists before any permission names it
            RegisterDbService(db);
            var dbSid = ServiceSid.Of(_names.DbService);
            // the cluster: only the database service's account (and Administrators, SYSTEM) - not the application; the
            // service writes its own log there too (<cluster>\log\db-service.log)
            if (grantedUser is not null || !WinAcl.IsProtected(db) || !WinAcl.Has(db, dbSid, FileSystemRights.FullControl, inherited: true))
                WinAcl.LockFolder(db, log, (dbSid, "(OI)(CI)F"));
            if (grantedUser is not null && grantedUser != WinAcl.LocalSystem) WinAcl.Revoke(db, grantedUser, log);
            // the data folder itself only, to reach the cluster: raval.json and the other folders stay closed to it
            if (!WinAcl.Has(_dataDir, dbSid, FileSystemRights.ReadAndExecute, inherited: false))
                WinAcl.Grant(_dataDir, log, (dbSid, "(RX)"));
            EnsureServiceCanRun(dbSid, $@"NT SERVICE\{_names.DbService}");
            WinServices.Start(_names.DbService, log, DbServicePlan.StartWait,
                () => PgServer.TailLog(db) ?? $"PostgreSQL wrote no log: see the Application event log (source {_names.DbService})");
        }
        else
        {
            // no services: PostgreSQL runs as this account through pg_ctl, which also drops administrator rights
            WinAcl.Grant(db, log, (WinMachine.CurrentUserSid(), "(OI)(CI)F"));
            var pgCtl = PgServer.Exe(bin, "pg_ctl");
            if (Proc.Run(pgCtl, ["status", "-D", db], log, new ProcOptions { Check = false, Quiet = true }).ExitCode == 0)
                Proc.Run(pgCtl, ["stop", "-D", db, "-m", "fast", "-w", "-t", "120"], log);
            Proc.Run(pgCtl, ["start", "-D", db, "-l", Path.Combine(_dataDir, "logs", "postgresql.log"), "-w", "-t", "300"], log,
                new ProcOptions { DetachedChildren = true, Timeout = TimeSpan.FromMinutes(6) });
        }
        await PgServer.WaitReady(PgServer.AdminConnectionString(_cfg.Db.Host, _cfg.Db.Port, "postgres", _cfg.Db.AdminUsername!, AdminPassword()), TimeSpan.FromMinutes(3), log);
        log.Info($"PostgreSQL {major} accepts connections on 127.0.0.1:{_cfg.Db.Port}");
        await PgServer.Bootstrap(_cfg, _cfg.Db.AdminUsername!, AdminPassword(), _names.Extensions, log);
    }

    /// <summary>
    /// RavalDB runs `raval.exe db-service` (<see cref="DbServiceHost"/>) as NT SERVICE\RavalDB: PostgreSQL in a job
    /// object that ends all of it with the service, leftovers of this installation ended before each start, and an error
    /// exit code when PostgreSQL ends on its own, so that the recovery actions below restart it. A service pg_ctl
    /// register created (`pg_ctl runservice`, which reports a clean stop whenever PostgreSQL ends) is changed in place.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private void RegisterDbService(string db)
    {
        log.Step($"service {_names.DbService}");
        var account = $@"NT SERVICE\{_names.DbService}";
        var binPath = DbServicePlan.ServiceCommandLine(ExePath, _dataDir, db);
        if (WinServices.BinPath(_names.DbService) is { } was && DbServicePlan.IsPgCtlService(was))
            log.Info($"{_names.DbService} ran pg_ctl ({was}): from now on it runs raval.exe {DbServicePlan.Verb}, which keeps every PostgreSQL process in a job " +
                     "object and stops with an error when PostgreSQL ends, so that Windows' service recovery starts it again");
        WinServices.CreateOrUpdate(_names.DbService, binPath, account, delayedStart: false, dependsOn: null, _names.DbServiceDisplayName, _names.DbServiceDescription, log);
        WinEventLog.Register(_names.DbService, WinEventLog.MessageFile(
            Path.Combine(_installDir, _names.PgsqlFolder, "lib", "pgevent.dll"), Path.Combine(_installDir, _names.PgsqlFolder, "bin", "pgevent.dll")), log);
    }

    /// <summary>The database service runs raval.exe and PostgreSQL from the program folder: when neither its own SID nor a
    /// group every service is in may read and run them (an administrator narrowed the folder's permissions), it gets
    /// read and execute on the program folder.</summary>
    [SupportedOSPlatform("windows")]
    private void EnsureServiceCanRun(string sid, string account)
    {
        foreach (var file in new[] { ExePath, PgServer.Exe(PgBin, "postgres") })
        {
            List<(string Sid, int Mask, bool Allow)> rules;
            try { rules = WinAcl.DescribeFile(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                log.Warn($"the permissions of {file} could not be read ({e.Message}): {account} must be able to read and run it");
                return;
            }
            if (FolderAccess.ServiceCanRun(rules, sid)) continue;
            log.Info($"{account} may not read and run {file}: it gets read and execute on the program folder {_installDir}");
            WinAcl.Grant(_installDir, log, (sid, "(OI)(CI)RX"));
            return;
        }
    }

    private async Task DevDatabase()
    {
        log.Step($"PostgreSQL at {_cfg.Db.Host}:{_cfg.Db.Port}");
        if (!string.IsNullOrWhiteSpace(_cfg.Db.AdminUsername) && ConfigMerge.Reveal(_cfg, _cfg.Db.AdminPassword) is { Length: > 0 } adminPassword)
        {
            await PgServer.WaitReady(PgServer.AdminConnectionString(_cfg.Db.Host, _cfg.Db.Port, "postgres", _cfg.Db.AdminUsername, adminPassword), TimeSpan.FromSeconds(30), log);
            await PgServer.Bootstrap(_cfg, _cfg.Db.AdminUsername, adminPassword, _names.Extensions, log);
            return;
        }
        // no superuser: the account must exist; the database is created when the account may
        var server = PgServer.ConnectionString(_cfg.Db.Host, _cfg.Db.Port, "postgres", _cfg.Db.Username, _cfg.Db.Password);
        await PgServer.WaitReady(server, TimeSpan.FromSeconds(30), log);
        var dbName = _cfg.Db.Database.Replace("\"", "\"\"");
        await using (var c = new NpgsqlConnection(server))
        {
            await c.OpenAsync();
            if (!await c.ExecuteScalarAsync<bool>("select exists(select 1 from pg_database where datname = @d)", new { d = _cfg.Db.Database }))
            {
                try
                {
                    await c.ExecuteAsync($"create database \"{dbName}\" encoding 'UTF8' template template0");
                    log.Info($"database {_cfg.Db.Database} created");
                }
                catch (PostgresException e)
                {
                    throw new SetupException($"database {_cfg.Db.Database} does not exist and {_cfg.Db.Username} may not create it ({e.MessageText}): create it, or give --admin-user/--admin-password");
                }
            }
        }
        await using (var c = new NpgsqlConnection(PgServer.ConnectionString(_cfg.Db.Host, _cfg.Db.Port, _cfg.Db.Database, _cfg.Db.Username, _cfg.Db.Password)))
        {
            await c.OpenAsync();
            foreach (var ext in _names.Extensions)
            {
                try { await c.ExecuteAsync($"create extension if not exists \"{ext}\""); }
                catch (PostgresException e) when (ext == "pg_stat_statements") { log.Warn($"extension {ext}: {e.MessageText}"); }
                catch (PostgresException e)
                {
                    throw new SetupException($"extension {ext} is missing in {_cfg.Db.Database} and {_cfg.Db.Username} may not create it ({e.MessageText}): create it as a superuser, or give --admin-user/--admin-password");
                }
            }
        }
        NpgsqlConnection.ClearAllPools();
    }

    private async Task MigrateAndSeed()
    {
        await using var db = new Db(_cfg, _profile);
        bool hadSchema;
        List<string> pending;
        await using (var c = await db.OpenAsync())
        {
            var hasTable = await c.ExecuteScalarAsync<bool>("select to_regclass('core.migrations') is not null");
            var done = hasTable ? (await c.QueryAsync<string>("select name from core.migrations")).ToHashSet() : [];
            hadSchema = done.Count > 0;
            pending = [.. Migrator.Embedded().Select(m => m.Name).Where(n => !done.Contains(n))];
        }
        // an upgrade of a database (a data folder new to this run too): its migrations are this run's, after its safety backup
        if (pending.Count > 0 && hadSchema) MarkPending();
        var safety = pending.Count > 0 && hadSchema && !o.NoBackup ? await PreUpgradeBackup(pending.Count) : null;
        log.Step(pending.Count == 0 ? "database schema is up to date" : $"migrations: {pending.Count} to apply");
        await Migrator.MigrateAsync(db.Source, m => log.Info(m));
        if (SetupPending.Exists(_dataDir)) SetupPending.Clear(_dataDir);
        // the safety backup's dump, recorded once the migrations made its table (core.dump_sizes): the next backup's room is
        // counted from it, not from a part of the tables' data
        if (safety is { } written) await Backups.Measured(_cfg, "pre-upgrade", written.Dump, written.Tables, log);
        log.Step("seed data");
        await Seeder.Run(db, new InstallLogger(log));
        _usersExist = await db.Scalar<bool>("select exists(select 1 from iam.users where deleted_at is null)");
        NpgsqlConnection.ClearAllPools();
    }

    /// <summary>The data folder is marked until this run has migrated the database (<see cref="SetupPending"/>).</summary>
    private void MarkPending() => SetupPending.Mark(_dataDir, AppInfo.Version, TehranClock.Format(DateTime.UtcNow));

    /// <summary>
    /// The hosts the settings and rows of the database name (SMTP, the SMS gateway, the domain controllers, the AI servers)
    /// that the outbound guard refuses as addresses of this server or link-local ones (<see cref="OutboundHosts"/>): an
    /// upgrade from a version before the guard leaves a relay or a model server on this machine unreached without a word
    /// until a notification is missed. Each is told with the outbound.allowLocal entries that would let the server reach
    /// it; never written here: opening this machine's services is the operator's decision, not the database's.
    /// </summary>
    private async Task CheckOutboundHosts()
    {
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(_cfg.Db.Host, _cfg.Db.Port, _cfg.Db.Database, _cfg.Db.Username, _cfg.Db.Password, 15));
            await c.OpenAsync();
            using var soon = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (var r in await Modules.Admin.OutboundHosts.Check(new OutboundGuard(_cfg), await Modules.Admin.OutboundHosts.Read(c, soon.Token), soon.Token))
                log.Warn(r.Entries.Count > 0
                    ? $"{r.Host.What} at {r.Host.Address} is this server or a link-local address, which Raval does not call unless raval.json allows it: "
                      + $"if it is meant to be reached, add {string.Join(", ", r.Entries.Select(e => $"\"{e}\""))} to \"outbound\": {{ \"allowLocal\": [ ... ] }} in {ConfigFile} "
                      + $"and restart the {_names.AppService} service"
                    : $"{r.Host.What} at {r.Host.Address} is the database server's port, which Raval does not call: correct it in the settings");
        }
        catch (Exception e) when (e is NpgsqlException or OperationCanceledException or System.Text.Json.JsonException or InvalidOperationException or System.Net.Sockets.SocketException)
        {
            log.Warn($"the hosts the settings name were not checked against outbound.allowLocal ({e.Message})");
        }
    }

    /// <summary>
    /// The safety backup before migrations: pg_dump of the database into <c>pre-upgrade-&lt;time&gt;</c> of the backups
    /// folder (the newest three kept), with raval.json without its secrets and a manifest. Like every backup it leaves
    /// 2 GB free on its folder's disk: refused before it is written when a measured size says it would not
    /// (<see cref="SafetyRoom"/>), stopped — pg_dump killed — when the disk runs out while it is written
    /// (<see cref="RoomWatch"/>); a backup that fails takes its folder away. A development setup goes on without it; an
    /// installation's stops before migrating anything. Returns the dump's size and the tables' data as it began, which
    /// <see cref="MigrateAndSeed"/> records once migrated, or null when none was written.
    /// </summary>
    private async Task<(long Dump, long? Tables)?> PreUpgradeBackup(int pending)
    {
        const string Advice = "Free some room on that disk, give paths.backups in raval.json a disk with room, or run setup with --no-backup after a backup of your own.";
        var folder = Path.Combine(_cfg.BackupsDir, $"pre-upgrade-{Backups.Stamp()}");
        log.Step($"safety backup before {pending} migration(s): {folder}");
        // the folder once this run made it, the watch of its disk, and whether the room was what stopped it
        string? made = null;
        RoomWatch? watch = null;
        var room = false;
        try
        {
            if (await SafetyRoom(Advice) is { } refused)
            {
                room = true;
                throw new SetupException(refused);
            }
            if (Directory.Exists(folder)) throw new SetupException($"{folder} exists");
            Directory.CreateDirectory(folder);
            made = folder;
            watch = Backups.Watch(folder, "the safety backup", Advice);
            var tables = await Backups.Tables(_cfg, log);
            var dump = Path.Combine(folder, Backups.DumpFile);
            Backups.Dump(_cfg, null, dump, log, watch.Token);
            watch.Check();
            // like every backup: raval.json without its secrets, and a manifest naming the master key (`raval restore`
            // keeps the server's key for it without a key file)
            Backups.CopyConfigWithoutSecrets(ConfigFile, Path.Combine(folder, _names.ConfigFile));
            Backups.WriteManifest(folder, Backups.Manifest(_cfg, _names, "pre-upgrade", dump));
            watch.Check();
            watch.Dispose();
            Backups.Prune(_cfg.BackupsDir, "pre-upgrade-", 3, log);
            return (new FileInfo(dump).Length, tables);
        }
        catch (Exception e) when (e is SetupException or OperationCanceledException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            if (made is not null) Backups.Discard(made, log);
            room |= watch?.RanOut == true;
            var reason = watch?.RanOut == true ? watch.Message : e.Message;
            if (o.Dev)
            {
                log.Warn($"no safety backup ({reason})");
                return null;
            }
            throw new SetupException(room
                ? $"the safety backup before the upgrade was not written, nothing was migrated: {reason}"
                : $"the safety backup before the upgrade failed, nothing was migrated ({reason}); fix it, or run setup with --no-backup after a backup of your own");
        }
        finally
        {
            watch?.Dispose();
        }
    }

    /// <summary>
    /// Why the safety backup would not fit on the backups folder's disk (<see cref="BackupService.RoomRefusal"/>), or null.
    /// Only a measured size refuses it before it is written — a dump recorded, or a good backup of the last week
    /// (<see cref="BackupService.NextDump"/>): a database no dump was measured of (an upgrade from a version before the
    /// measures whose nightly backups are off) has only the guess from its tables' data, two or three times what pg_dump
    /// writes, which would hold the upgrade and its stopped services on a disk the dump fits. Such a dump is refused before
    /// it begins only when the disk is under 2 GB already; otherwise it is written while the watch stops it before less is
    /// left (<see cref="RoomWatch"/>). A database that cannot be asked is not checked (pg_dump then says why it cannot reach
    /// it).
    /// </summary>
    private async Task<string?> SafetyRoom(string advice)
    {
        BackupService.DumpSize dump;
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(_cfg.Db.Host, _cfg.Db.Port, _cfg.Db.Database, _cfg.Db.Username, _cfg.Db.Password ?? "", 15));
            await c.OpenAsync();
            dump = await BackupService.NextDump(c, CancellationToken.None);
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            log.Warn($"the room the safety backup needs was not checked: {e.Message}");
            return null;
        }
        if (dump.Measured) return BackupService.RoomRefusal(_cfg.BackupsDir, Backups.VolumeOf, dump.Bytes, "the safety backup of the database", advice);
        log.Info($"no dump of this database was measured yet (by its tables' data it might take up to {ModelFiles.FormatSize(dump.Bytes)}, usually a " +
                 $"half or a third of that): the safety backup is written while its disk is watched, and stopped before less than " +
                 $"{BackupService.MinFreeLeft >> 30} GB is left");
        return BackupService.RoomRefusal(_cfg.BackupsDir, Backups.VolumeOf, 0, "the safety backup of the database", advice);
    }

    // ----- first run, models -----------------------------------------------------------------------------------------

    private void FirstRun()
    {
        if (_usersExist)
        {
            if (_cfg.Security.SetupToken is not null) { _cfg.Security.SetupToken = null; Save(); }
            if (File.Exists(SetupUrlFile)) File.Delete(SetupUrlFile);
            log.Info("administrators exist: no first-run address");
            return;
        }
        // kept across runs until the first administrator exists (the installer may already have opened the address)
        _cfg.Security.SetupToken ??= Tokens.New();
        log.Secret(_cfg.Security.SetupToken);
        Save();
        var url = SetupUrl.FirstRun(_cfg.Server.HostName, _cfg.Server.HttpsPort, _cfg.Server.HttpPort, _cfg.Security.SetupToken);
        File.WriteAllText(SetupUrlFile, url + Environment.NewLine, new UTF8Encoding(false));
        if (Windows && OperatingSystem.IsWindows())
        {
            if (o.NoService) WinAcl.LockFile(SetupUrlFile, log, (WinMachine.CurrentUserSid(), "R"));
            else WinAcl.LockFile(SetupUrlFile, log);
        }
        log.Info($"first run: no administrator yet - the one-time address is in {SetupUrlFile}");
    }

    private void Models()
    {
        var modelsDir = _cfg.ModelsDir;
        Directory.CreateDirectory(modelsDir);
        var manifest = ModelsManifest.Load(modelsDir);
        var from = o.ModelsFrom is null ? null : Path.GetFullPath(o.ModelsFrom);
        if (from is not null && Directory.Exists(from) && Directory.EnumerateFiles(from, "*.gguf").Any())
        {
            log.Step($"models from {from}");
            var source = File.Exists(Path.Combine(from, ModelsManifest.FileName)) ? ModelsManifest.Load(from) : null;
            foreach (var file in Directory.EnumerateFiles(from, "*.gguf").Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(file);
                var given = source?.Find(name);
                var dest = Path.Combine(modelsDir, name);
                var sha = ModelFiles.CopyVerified(file, dest, given?.Sha256, log);
                GgufInfo? info = null;
                try { info = Gguf.ReadFile(dest); }
                catch (Exception e) { log.Warn($"{name}: the GGUF header cannot be read ({e.Message})"); }
                var entry = manifest.Upsert(new ModelEntry
                {
                    Name = given?.Name is { Length: > 0 } n ? n : ModelsManifest.NameFromFile(name),
                    File = name,
                    Role = given is not null ? ModelsManifest.NormalizeRole(given.Role, strict: false) : ModelsManifest.InferRole(name, info),
                    Sha256 = sha,
                    SizeBytes = new FileInfo(dest).Length,
                    ContextLength = given?.ContextLength ?? info?.ContextLength,
                    License = given?.License ?? info?.License,
                });
                log.Info($"model {entry.Name}: {entry.Role}, {ModelFiles.FormatSize(entry.SizeBytes)}, context {entry.ContextLength?.ToString() ?? "?"}, licence {entry.License ?? "?"}");
            }
        }
        else if (from is not null) log.Info($"no *.gguf files in {from}: no models copied");
        foreach (var m in manifest.EnsureActive(_profile.ModelTier, _hw.TotalRamMb, m => File.Exists(Path.Combine(modelsDir, m.File))))
            log.Info($"active {m.Role} model: {m.Name}");
        if (manifest.Models.Count > 0) manifest.Save(modelsDir);
        else if (_cfg.Ai.Runtime != "off")
            log.Info("no local models yet: AI features stay off until one is imported (raval models import <file.gguf>, or the AI administration page)");
    }

    // ----- the application service and the machine --------------------------------------------------------------------

    private void AppService()
    {
        if (!Services || !OperatingSystem.IsWindows()) return;
        log.Step($"service {_names.AppService}");
        var binPath = $"\"{ExePath}\" serve --data-dir \"{_dataDir}\"";
        WinServices.CreateOrUpdate(_names.AppService, binPath, $@"NT SERVICE\{_names.AppService}", delayedStart: true, dependsOn: _names.DbService,
            _names.AppServiceDisplayName, _names.AppServiceDescription, log);
        // the application reads and writes its data folder (attachments, logs, backups, models, keys, raval.json);
        // the database cluster (db) and setup-url.txt do not inherit this grant
        var appSid = ServiceSid.Of(_names.AppService);
        if (!WinAcl.Has(_dataDir, appSid, FileSystemRights.Modify, inherited: true))
            WinAcl.Grant(_dataDir, log, (appSid, "(OI)(CI)M"));
        // Windows' recovery starts RavalDB again when PostgreSQL ends (it then stops with an error); should it stay
        // stopped anyway, the application starts it itself: DatabaseServiceWatch
        WinServices.AllowStart(_names.DbService, appSid, log);
    }

    private void Integrate()
    {
        if (!OperatingSystem.IsWindows()) return;
        log.Step("firewall, registry, PATH, Start menu");
        var ports = new[] { _cfg.Server.HttpsPort, _cfg.Server.HttpPort }.Where(p => p > 0).ToList();
        if (!o.NoFirewall)
        {
            try
            {
                WinFirewall.Allow(_names.FirewallRule, ExePath, ports, log);
                log.Info($"Windows Firewall: inbound TCP {string.Join(", ", ports)} allowed for raval.exe (rule \"{_names.FirewallRule}\")");
            }
            catch (SetupException e) { log.Warn($"firewall rule not written ({e.Message}): allow inbound TCP {string.Join(", ", ports)} yourself"); }
        }
        // the installer's next run shows these values (host, ports, profile) and passes on only what is changed there
        var record = ConfigMerge.InstallerValues(_cfg);
        record["InstallDir"] = _installDir;
        record["DataDir"] = _dataDir;
        record["Version"] = AppInfo.Version;
        WinMachine.WriteRegistry(_names, record);
        try
        {
            if (WinMachine.ChangeMachinePath(_installDir, add: true)) log.Info($"{_installDir} added to the machine PATH (new prompts find `raval`)");
            var defaultData = InstallPaths.Normalize(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Raval"));
            if (!_dataDir.Equals(defaultData, StringComparison.OrdinalIgnoreCase)) WinMachine.SetMachineEnvironment("RAVAL_DATA_DIR", _dataDir);
            else if (WinMachine.MachineEnvironment("RAVAL_DATA_DIR") is not null) WinMachine.SetMachineEnvironment("RAVAL_DATA_DIR", null);
        }
        catch (Exception e) { log.Warn($"machine PATH / RAVAL_DATA_DIR not updated: {e.Message}"); }
        try
        {
            var url = SetupUrl.Base(_cfg.Server.HostName, _cfg.Server.HttpsPort, _cfg.Server.HttpPort);
            File.WriteAllText(Path.Combine(WinMachine.StartMenuPrograms(), _names.StartMenuShortcut), $"[InternetShortcut]\r\nURL={url}\r\n");
        }
        catch (Exception e) { log.Warn($"Start menu shortcut not written: {e.Message}"); }
    }

    private async Task StartApp()
    {
        if (!OperatingSystem.IsWindows()) return;
        log.Step($"starting {_names.AppService}");
        WinServices.Start(_names.AppService, log, TimeSpan.FromMinutes(3), AppLogTail);
        await WaitHealth(TimeSpan.FromMinutes(3), () => WinServices.Status(_names.AppService) is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending);
    }

    private async Task WaitHealth(TimeSpan timeout, Func<bool> alive)
    {
        var url = SetupUrl.Local(_cfg.Server.HttpsPort, _cfg.Server.HttpPort) + "/api/health";
        // our own server on 127.0.0.1, for this probe only (its certificate names the host, not 127.0.0.1)
        using var handler = new HttpClientHandler { UseProxy = false, ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var until = DateTime.UtcNow + timeout;
        var last = "";
        while (DateTime.UtcNow < until)
        {
            try
            {
                using var r = await http.GetAsync(url);
                if (r.IsSuccessStatusCode)
                {
                    log.Info($"{url}: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
                    return;
                }
                last = $"HTTP {(int)r.StatusCode}";
            }
            catch (Exception e) { last = e.Message; }
            if (!alive()) throw new SetupException($"{_names.AppService} stopped while starting" + Environment.NewLine + AppLogTail());
            await Task.Delay(2000);
        }
        throw new SetupException($"{url} did not answer within {timeout.TotalSeconds:0} s ({last})" + Environment.NewLine + AppLogTail());
    }

    private string AppLogTail()
    {
        try
        {
            var logs = new DirectoryInfo(_cfg.LogsDir);
            var newest = logs.Exists ? logs.GetFiles("raval-*.log").OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault() : null;
            if (newest is null) return "the server wrote no log: see the Application event log (source Raval)";
            using var s = new FileStream(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var r = new StreamReader(s);
            var lines = r.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).TakeLast(25);
            return $"{newest.FullName}:{Environment.NewLine}{string.Join(Environment.NewLine, lines)}";
        }
        catch (Exception e) { return $"log not readable: {e.Message}"; }
    }

    private void Summary()
    {
        var url = SetupUrl.Base(_cfg.Server.HostName, _cfg.Server.HttpsPort, _cfg.Server.HttpPort);
        File.WriteAllText(Path.Combine(_dataDir, "server-url.txt"), url + Environment.NewLine, new UTF8Encoding(false));
        if (o.Dev) log.Info($"start the server: raval serve --data-dir \"{_dataDir}\"   (from the sources: dotnet run --project src/Raval.Server -- serve --data-dir \"{_dataDir}\")");
        else if (o.NoService) log.Info($"PostgreSQL runs through pg_ctl as {Environment.UserName}; start the server with: raval serve --data-dir \"{_dataDir}\" (after a restart: raval service start)");
        else if (o.NoStart) log.Info("services registered but not started: raval service start");
        var state = Services && !o.NoStart ? "running" : "set up";
        var next = _usersExist ? "" : $" - finish the setup with the one-time address in {SetupUrlFile}";
        var warned = log.Warnings > 0 ? $" ({log.Warnings} warning(s) above)" : "";
        log.Step($"{_names.Product} {AppInfo.Version} is {state}: {url}{next}{warned}");
    }

    /// <summary>A failed run: the reason where people find it (logs\setup-error.txt), the services this run held given
    /// their start types back, and services that ran before started again.</summary>
    public void OnFailure(string reason)
    {
        var stillHeld = new List<string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var s in _held)
            {
                try { WinServices.Release(s, ServiceStartPlan.SetupMode(delayed: s == _names.AppService), log, enable: false); }
                catch (Exception e) { log.Warn($"{s} is still held: {e.Message}"); }
            }
            // held before this run (`raval service stop`, which the installer runs before it replaces the files)
            stillHeld.AddRange(new[] { _names.DbService, _names.AppService }.Where(s => WinServices.HeldMode(s) is not null));
        }
        try
        {
            if (_dataDir.Length > 0 && Directory.Exists(Path.Combine(_dataDir, "logs")))
            {
                // the database not migrated yet by this run (SetupPending): a server of this version started now would migrate it
                // without the safety backup, and so does not start while it has migrations to apply
                var unmigrated = SetupPending.Exists(_dataDir);
                var text = $"{_names.Product} setup failed ({TehranClock.Format(DateTime.UtcNow)}).\r\n\r\nReason: {log.Mask(reason)}\r\n\r\n" +
                           $"Log: {log.FilePath}\r\nFix the cause and run `raval setup` again (from an elevated prompt): it is safe to repeat.\r\n" +
                           (unmigrated
                               ? "The database was not migrated by this setup: until `raval setup` succeeds, the server of this version does not start while it has " +
                                 "migrations to apply (they are applied by `raval setup`, after its safety backup), and `raval migrate` refuses them " +
                                 $"({SetupPending.PathIn(_dataDir)}). Only after a backup of your own, `raval setup --no-backup` migrates without the safety backup.\r\n"
                               : "") +
                           (stillHeld.Count > 0
                               ? $"Until then {string.Join(" and ", stillHeld)} stay stopped (held)" +
                                 (unmigrated
                                     ? $"; `raval service start` starts them, but {_names.AppService} does not start while this version has migrations to apply.\r\n"
                                     : "; `raval service start` starts them as they are.\r\n")
                               : "");
                File.WriteAllText(Path.Combine(_dataDir, "logs", "setup-error.txt"), text, new UTF8Encoding(false));
            }
        }
        catch { /* the console has the reason */ }
        if (!OperatingSystem.IsWindows()) return;
        foreach (var s in Enumerable.Reverse(_wasRunning))
        {
            try
            {
                if (!WinServices.Exists(s)) continue;
                WinServices.Start(s, log, s == _names.DbService ? DbServicePlan.StartWait : TimeSpan.FromMinutes(3));
                log.Info($"{s} started again");
            }
            catch (Exception e) { log.Warn($"{s} not started again: {e.Message}"); }
        }
    }
}
