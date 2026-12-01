using Raval.App.Install;

namespace Raval.App;

/// <summary>The installation verbs of raval.exe (implementations in App/Cli): setup, uninstall, status, backup, restore,
/// models, service and help.</summary>
public static partial class Cli
{
    static partial void RegisterInstallCommands()
    {
        Commands["setup"] = SetupCommand.Run;
        Commands["uninstall"] = UninstallCommand.Run;
        Commands["status"] = StatusCommand.Run;
        Commands["backup"] = BackupCommand.Run;
        Commands["restore"] = RestoreCommand.Run;
        Commands["models"] = ModelsCommand.Run;
        Commands["service"] = ServiceCommand.Run;
        Commands["help"] = HelpCommand.Run;
    }
}
