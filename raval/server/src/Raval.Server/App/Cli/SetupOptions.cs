using System.Globalization;
using Raval.Core.Resources;

namespace Raval.App.Install;

/// <summary>The command line of `raval setup`.</summary>
internal sealed class SetupOptions
{
    public string? DataDir { get; private set; }
    public string? InstallDir { get; private set; }
    public string? Host { get; private set; }
    public PortRequest HttpsPort { get; private set; } = PortRequest.Auto;
    public PortRequest HttpPort { get; private set; } = PortRequest.Auto;
    public PortRequest PgPort { get; private set; } = PortRequest.Auto;
    public bool HttpsGiven { get; private set; }
    public string? Cert { get; private set; }
    public string? CertPassword { get; private set; }
    public string? Profile { get; private set; }
    public string? Ai { get; private set; }
    public string? ModelsFrom { get; private set; }
    public bool NoService { get; private set; }
    public bool Silent { get; private set; }
    public bool Dev { get; private set; }
    public bool NoBackup { get; private set; }
    public bool NoFirewall { get; private set; }
    public bool NoStart { get; private set; }
    public bool Help { get; private set; }
    public string? DbHost { get; private set; }
    public string? DbName { get; private set; }
    public string? DbUser { get; private set; }
    public string? DbPassword { get; private set; }
    public string? AdminUser { get; private set; }
    public string? AdminPassword { get; private set; }

    private static readonly string[] ValueOptions =
    [
        "--data-dir", "--install-dir", "--host", "--https-port", "--http-port", "--pg-port", "--db-port", "--cert", "--cert-password",
        "--profile", "--ai", "--models-from", "--db-host", "--db-name", "--db-user", "--db-password", "--admin-user", "--admin-password",
    ];

    private static readonly string[] Flags = ["--no-service", "--silent", "--dev", "--no-backup", "--no-firewall", "--no-start", "--help", "-h", "/?"];

    /// <summary>Environment variable the installer uses to hand over the certificate's password without a command line.</summary>
    public const string CertPasswordVariable = "RAVAL_SETUP_CERT_PASSWORD";

    public static SetupOptions Parse(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            var name = a.Contains('=') && a.StartsWith("--", StringComparison.Ordinal) ? a[..a.IndexOf('=')] : a;
            if (ValueOptions.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                if (!a.Contains('='))
                {
                    if (i + 1 >= args.Length) throw new UsageException($"{a} needs a value");
                    i++;
                }
                continue;
            }
            if (Flags.Contains(a, StringComparer.OrdinalIgnoreCase)) continue;
            throw new UsageException($"unknown option '{a}'");
        }
        string? V(string n) => Cli.Option(args, n) is { } v && v.Trim().Length > 0 ? v.Trim() : null;
        var o = new SetupOptions
        {
            DataDir = V("--data-dir"),
            InstallDir = V("--install-dir"),
            Host = V("--host")?.ToLowerInvariant(),
            HttpsPort = PortRequest.Parse(V("--https-port"), "--https-port", allowOff: true),
            HttpPort = PortRequest.Parse(V("--http-port"), "--http-port", allowOff: true),
            PgPort = PortRequest.Parse(V("--pg-port") ?? V("--db-port"), "--pg-port", allowOff: false),
            HttpsGiven = V("--https-port") is not null,
            Cert = V("--cert"),
            CertPassword = Cli.Option(args, "--cert-password") ?? Environment.GetEnvironmentVariable(CertPasswordVariable),
            Profile = V("--profile")?.ToLowerInvariant(),
            Ai = V("--ai")?.ToLowerInvariant(),
            ModelsFrom = V("--models-from"),
            NoService = Cli.Flag(args, "--no-service"),
            Silent = Cli.Flag(args, "--silent"),
            Dev = Cli.Flag(args, "--dev"),
            NoBackup = Cli.Flag(args, "--no-backup"),
            NoFirewall = Cli.Flag(args, "--no-firewall"),
            NoStart = Cli.Flag(args, "--no-start"),
            Help = Cli.Flag(args, "--help") || Cli.Flag(args, "-h") || Cli.Flag(args, "/?"),
            DbHost = V("--db-host"),
            DbName = V("--db-name"),
            DbUser = V("--db-user"),
            DbPassword = Cli.Option(args, "--db-password"),
            AdminUser = V("--admin-user"),
            AdminPassword = Cli.Option(args, "--admin-password"),
        };
        if (o.Profile is not null && !HardwareProfile.Choices.Contains(o.Profile))
            throw new UsageException($"--profile must be {string.Join(", ", HardwareProfile.Choices)}");
        if (o.Ai is not null && o.Ai is not ("auto" or "off"))
            throw new UsageException("--ai must be auto or off");
        if (o.Host is not null && !TlsCertificates.IsDnsName(o.Host) && !System.Net.IPAddress.TryParse(o.Host, out _))
            throw new UsageException($"--host '{o.Host}' is not a host name or an IP address");
        if (!o.Dev && (o.DbHost ?? o.DbName ?? o.DbUser ?? o.DbPassword ?? o.AdminUser ?? o.AdminPassword) is not null)
            throw new UsageException("--db-* and --admin-* options belong to --dev (the Windows setup manages its own PostgreSQL)");
        return o;
    }

    public const string Usage = """
        raval setup — install or upgrade Raval on this machine (idempotent: run it again at any time)

        Windows (an elevated prompt; the installer runs it for you):
          raval setup [--data-dir DIR] [--install-dir DIR] [--host NAME] [--https-port N|auto|0] [--http-port N|auto|0]
                      [--pg-port N|auto] [--cert FILE.pfx --cert-password PW] [--profile auto|server|laptop|small|medium|large|xlarge]
                      [--ai auto|off] [--models-from DIR] [--no-service] [--no-firewall] [--no-backup] [--no-start] [--silent]

          --data-dir      data folder (default C:\ProgramData\Raval; kept on upgrades)
          --install-dir   program folder holding raval.exe, pgsql\ and llama\ (default: the folder of this raval.exe)
          --host          the name people use to reach the server (default: this computer's DNS name)
          --https-port    default auto: the port of raval.json, else 443, 8443, 9443 … (0 turns HTTPS off)
          --http-port     default auto: the port of raval.json, else 80, 8080, 8081 … (0 turns HTTP off; with HTTPS it only redirects)
          --pg-port       PostgreSQL on 127.0.0.1 (default auto: 5432, 5433 …)
          --cert          the bank's certificate (PFX with its private key) instead of a generated self-signed one;
                          the password may also come from the RAVAL_SETUP_CERT_PASSWORD environment variable
          --profile       hardware profile: auto (default) from the hardware, a laptop getting the laptop tier;
                          server from memory and processors only; or a tier (`raval hw` shows the decision)
          --ai            auto: the local AI runtime starts with the configured models; off: no local AI
          --models-from   copy *.gguf (and models.json) from this folder into <data>\models
          --no-service    no Windows services: PostgreSQL is started with pg_ctl, run `raval serve` yourself
          --no-backup     no safety backup before migrations of an upgrade
          --no-start      register everything but do not start the application service

        Any operating system, development (an existing PostgreSQL, no services):
          raval setup --dev [--data-dir DIR] [--db-host H] [--db-port N] [--db-name DB] [--db-user U --db-password PW]
                            [--admin-user SU --admin-password PW] [--http-port N] [--https-port N] [--host NAME]
          With --admin-user the role, the database and the extensions are created as that superuser.
        """;

    public static string NotWindows => $"""
        `raval setup` installs Raval as Windows services (PostgreSQL 17 "RavalDB" and the application "Raval"), with
        folder permissions, a firewall rule and HTTPS. On {System.Runtime.InteropServices.RuntimeInformation.OSDescription} use the development mode:

          raval setup --dev --data-dir ./data --db-user raval --db-password raval --db-name raval_dev
          raval setup --dev --data-dir ./data --admin-user postgres --admin-password ...   (creates role, database, extensions)

        It writes raval.json, applies the migrations and the seed data and prints the first-run address; then run
        `raval serve --data-dir ./data`. `raval status`, `raval backup`, `raval restore` and `raval models` work here too.
        """;

    public override string ToString() => string.Join(' ', new[]
    {
        DataDir is null ? null : $"data-dir={DataDir}", InstallDir is null ? null : $"install-dir={InstallDir}", Host is null ? null : $"host={Host}",
        $"https={HttpsPort}", $"http={HttpPort}", $"pg={PgPort}", Cert is null ? null : $"cert={Cert}", Profile is null ? null : $"profile={Profile}",
        Ai is null ? null : $"ai={Ai}", ModelsFrom is null ? null : $"models-from={ModelsFrom}", NoService ? "no-service" : null, Dev ? "dev" : null,
        NoBackup ? "no-backup" : null, NoFirewall ? "no-firewall" : null, NoStart ? "no-start" : null, Silent ? "silent" : null,
    }.Where(x => x is not null)).Trim().ToString(CultureInfo.InvariantCulture);
}
