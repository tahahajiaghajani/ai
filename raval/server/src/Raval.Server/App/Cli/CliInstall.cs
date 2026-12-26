using Raval.App.Install;

namespace Raval.App;

/// <summary>The installation verbs of raval.exe (implementations in App/Cli): setup, uninstall, status, backup, restore,
/// export (the whole server in one package), demo-package (the demo in one package), key (the master key's escrow), hw (the hardware and the tier chosen from it), models, service and help.</summary>
public static partial class Cli
{
    static partial void RegisterInstallCommands()
    {
        Commands["setup"] = SetupCommand.Run;
        Commands["uninstall"] = UninstallCommand.Run;
        Commands["status"] = StatusCommand.Run;
        Commands["backup"] = BackupCommand.Run;
        Commands["restore"] = RestoreCommand.Run;
        Commands["export"] = ExportCommand.Run;
        Commands["demo-package"] = DemoPackageCommand.Run;
        Commands["key"] = KeyCommand.Run;
        Commands["hw"] = HwCommand.Run;
        // list/import (installer manifest helpers) here; verify (hash check against models.json) lives with the AI runtime
        Commands["models"] = args => args.FirstOrDefault(a => !a.StartsWith('-'))?.ToLowerInvariant() == "verify"
            ? Raval.Modules.Ai.Runtime.ModelCommands.Run(args)
            : ModelsCommand.Run(args);
        Commands["service"] = ServiceCommand.Run;
        Commands["help"] = HelpCommand.Run;
    }
}
