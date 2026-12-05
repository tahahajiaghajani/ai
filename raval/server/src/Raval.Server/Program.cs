using System.Text.Json;
using Raval.App;
using Raval.Core.Data;
using Raval.Core.Resources;
using Raval.Core.Security;

namespace Raval;

/// <summary>
/// raval.exe — one executable for the server and its administration:
///   raval [serve]                 run the server (also as the Windows service "Raval")
///   raval migrate                 apply database migrations and exit
///   raval hw                      hardware report and the profile chosen from it
///   raval dev-init                write a development raval.json (Linux/macOS, local PostgreSQL)
///   raval reset-admin <username>  new random password for a local account (break-glass)
///   raval audit-head | audit-verify   sign the audit chain head into a file / check the database against it (Core/Audit)
///   raval version
///   raval db-service              internal: the Windows service RavalDB (PostgreSQL in a job object, App/Cli)
/// Installation commands (setup, uninstall, backup, restore, status, models) live in App/Cli.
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
                    var app = ServerHost.Build(rest, options);
                    await app.RunAsync();
                    return 0;
                }
                case "version":
                    Console.WriteLine($"{AppInfo.NameEn} {AppInfo.Version}");
                    return 0;
                case "hw":
                {
                    var options = RavalConfig.Load(Cli.Option(rest, "--data-dir"));
                    var hw = HardwareInfo.Detect(options.DataDir);
                    var profile = HardwareProfile.From(hw, options);
                    Console.WriteLine(JsonSerializer.Serialize(new { hardware = hw, profile = new { profile.Tier, profile.DbPoolSize, profile.LaneConcurrency, profile.AiSlots, profile.AiContext, profile.AiThreads, profile.ModelTier } },
                        new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
                    return 0;
                }
                case "migrate":
                {
                    var options = RavalConfig.Load(Cli.Option(rest, "--data-dir"));
                    var profile = HardwareProfile.From(HardwareInfo.Detect(options.DataDir), options);
                    await using var db = new Db(options, profile);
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
