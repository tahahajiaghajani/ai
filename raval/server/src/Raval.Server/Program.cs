using System.Text.Json;
using Microsoft.Extensions.Hosting.WindowsServices;
using Raval.App;
using Raval.Core.Data;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Modules.Admin;

namespace Raval;

/// <summary>
/// raval.exe — one executable for the server and its administration:
///   raval [serve]                 run the server (also as the Windows service "Raval")
///   raval migrate                 apply database migrations and exit
///   raval hw [--json]             the hardware, laptop or not and why, and the tier and sizing chosen from it
///   raval dev-init                write a development raval.json (Linux/macOS, local PostgreSQL)
///   raval reset-admin <username>  temporary password for a local account (break-glass; --make-local for a domain one)
///   raval reset-security          the security policy back to its defaults (App/Cli.cs)
///   raval audit-head | audit-verify   sign the audit chain head into a file / check the database against it (Core/Audit)
///   raval version
///   raval db-service              internal: the Windows service RavalDB (PostgreSQL in a job object, App/Cli)
/// Installation commands (setup, uninstall, backup, restore, export, demo-package, key, status, models, hw) live in App/Cli.
/// </summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        ProcessCulture.UseInvariant();
        var verb = args.Length > 0 && !args[0].StartsWith('-') ? args[0].ToLowerInvariant()
            : args.Length > 0 && args[0] is "--help" or "-h" or "/?" ? "help" : "serve";
        var rest = args.Length > 0 && !args[0].StartsWith('-') ? args[1..] : args;
        try
        {
            switch (verb)
            {
                case "serve":
                {
                    var options = RavalConfig.Load(Cli.Option(rest, "--data-dir"));
                    // the web edition before its environment is complete: one page that says what is missing
                    if (options.Web is { Enabled: true, Problems.Count: > 0 })
                    {
                        await Raval.App.Web.WebHost.NotConfigured(options).RunAsync();
                        return 0;
                    }
                    // a restore waiting (Modules/Admin/StagedRestore.cs): a Windows service answers the service manager
                    // first, restores, and is started again by its recovery actions; elsewhere ServerHost.Build applies it
                    if (OperatingSystem.IsWindows() && WindowsServiceHelpers.IsWindowsService() && StagedRestore.HasPending(options))
                        return StagedRestore.RunAsWindowsService(options);
                    var app = ServerHost.Build(rest, options);
                    await app.RunAsync();
                    // a stop the server asked for itself (a restore from a file) ends with its code
                    return ServerRestart.RequestedExitCode ?? 0;
                }
                case "version":
                    Console.WriteLine($"{AppInfo.NameEn} {AppInfo.Version}");
                    return 0;
                case "migrate":
                {
                    var options = RavalConfig.Load(Cli.Option(rest, "--data-dir"));
                    var profile = HardwareProfile.From(HardwareInfo.Detect(options.DataDir), options);
                    await using var db = new Db(options, profile);
                    // an upgrade `raval setup` has not finished: its migrations are setup's, after its safety backup
                    if (await SetupPending.Refusal(options.DataDir, db.Source, CancellationToken.None) is { } refused)
                    {
                        Console.Error.WriteLine($"error: {refused}");
                        return 2;
                    }
                    var applied = await Migrator.MigrateAsync(db.Source, Console.WriteLine);
                    Console.WriteLine($"{applied.Count} migration(s) applied.");
                    return 0;
                }
                case "dev-init":
                {
                    var dataDir = Cli.Option(rest, "--data-dir") ?? RavalConfig.DefaultDataDir();
                    var o = RavalConfig.Load(dataDir);
                    o.Db.Host = Cli.Option(rest, "--db-host") ?? o.Db.Host;
                    o.Db.Port = int.TryParse(Cli.Option(rest, "--db-port"), out var p) ? p : o.Db.Port;
                    o.Db.Database = Cli.Option(rest, "--db-name") ?? o.Db.Database;
                    o.Db.Username = Cli.Option(rest, "--db-user") ?? o.Db.Username;
                    o.Db.Password = Cli.Option(rest, "--db-password") ?? o.Db.Password;
                    o.Server.HttpPort = int.TryParse(Cli.Option(rest, "--http-port"), out var hp) ? hp : o.Server.HttpPort;
                    o.Security.MasterKey ??= SecretProtector.NewKey();
                    RavalConfig.Save(o);
                    Console.WriteLine($"written {o.ConfigFile}");
                    return 0;
                }
                case "reset-admin":
                    return await Cli.ResetAdmin(rest);
                case "audit-head":
                    return await Raval.Core.Audit.AuditCommands.Head(rest);
                case "audit-verify":
                    return await Raval.Core.Audit.AuditCommands.Verify(rest);
                case Raval.App.Install.DbServicePlan.Verb:
                    // the Windows service RavalDB: nothing of the web server is built or loaded
                    return Raval.App.Install.DbServiceCommand.Run(rest);
                default:
                    return await Cli.Run(verb, rest);
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            return 1;
        }
    }
}
