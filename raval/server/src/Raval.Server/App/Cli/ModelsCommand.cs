using System.Globalization;
using Raval.Core.Resources;

namespace Raval.App.Install;

/// <summary>`raval models list|import`: the local GGUF models of &lt;data&gt;\models and their manifest models.json.</summary>
internal static class ModelsCommand
{
    public const string Usage = """
        raval models list [--json] [--data-dir DIR]
        raval models import <file.gguf> [--role chat|chatLarge|embed|rerank] [--name NAME] [--license SPDX]
                            [--context N] [--sha256 HEX] [--activate] [--data-dir DIR]
          import copies the file into <data>\models (SHA-256 computed while copying; --sha256 must match when given),
          reads its GGUF header (architecture, context length, licence) and adds it to models.json. The first model
          of a role becomes active; --activate makes this one the active model of its role. The AI runtime picks the
          change up when it reloads its models (AI administration page) or when the service restarts.
        """;

    public static Task<int> Run(string[] args)
    {
        var action = args.FirstOrDefault(a => !a.StartsWith('-'))?.ToLowerInvariant();
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        using var log = new InstallLog();
        try
        {
            switch (action)
            {
                case "list":
                    return Task.FromResult(List(o, Cli.Flag(args, "--json")));
                case "import":
                {
                    var rest = args.SkipWhile(a => !a.Equals("import", StringComparison.OrdinalIgnoreCase)).Skip(1).ToArray();
                    var file = rest.FirstOrDefault(a => !a.StartsWith('-'));
                    if (file is null) { Console.Error.WriteLine(Usage); return Task.FromResult(2); }
                    Import(o, Path.GetFullPath(file), rest, log);
                    return Task.FromResult(0);
                }
                default:
                    Console.Error.WriteLine(Usage);
                    return Task.FromResult(2);
            }
        }
        catch (UsageException e)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return Task.FromResult(2);
        }
        catch (Exception e)
        {
            log.Error(e is SetupException or InvalidDataException ? e.Message : e.ToString());
            return Task.FromResult(1);
        }
    }

    private static int List(RavalOptions o, bool json)
    {
        var manifest = ModelsManifest.Load(o.ModelsDir);
        if (json)
        {
            Console.WriteLine(manifest.ToJson());
            return 0;
        }
        Console.WriteLine($"models folder {o.ModelsDir} (local AI: {o.Ai.Runtime})");
        if (manifest.Models.Count == 0) Console.WriteLine("  no models: raval models import <file.gguf>");
        foreach (var m in manifest.Models.OrderBy(m => Array.IndexOf(ModelsManifest.Roles, m.Role)).ThenBy(m => m.Name))
        {
            var present = File.Exists(Path.Combine(o.ModelsDir, m.File));
            Console.WriteLine($"  {(m.Active ? "*" : " ")} {m.Role,-9} {m.Name,-34} {ModelFiles.FormatSize(m.SizeBytes),9}  ctx {m.ContextLength?.ToString(CultureInfo.InvariantCulture) ?? "?",-7} {m.License ?? "?",-12} {m.File}{(present ? "" : "  (FILE MISSING)")}");
        }
        var known = manifest.Models.Select(m => m.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(o.ModelsDir))
            foreach (var f in Directory.EnumerateFiles(o.ModelsDir, "*.gguf").Select(Path.GetFileName).Where(f => !known.Contains(f!)))
                Console.WriteLine($"    not in models.json: {f} (raval models import \"{Path.Combine(o.ModelsDir, f!)}\")");
        Console.WriteLine("  * = active model of its role");
        return 0;
    }

    private static void Import(RavalOptions o, string file, string[] args, InstallLog log)
    {
        if (!File.Exists(file)) throw new SetupException($"file not found: {file}");
        if (!file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) throw new UsageException("the AI runtime loads GGUF files (*.gguf)");
        GgufInfo info;
        try { info = Gguf.ReadFile(file); }
        catch (Exception e) when (e is InvalidDataException or EndOfStreamException) { throw new SetupException($"{file} is not a usable GGUF model: {e.Message}"); }
        var role = Cli.Option(args, "--role") is { } r ? ModelsManifest.NormalizeRole(r) : ModelsManifest.InferRole(file, info);
        long? context = Cli.Option(args, "--context") is { } c
            ? long.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : throw new UsageException("--context must be a positive number")
            : info.ContextLength;
        var name = Path.GetFileName(file);
        var dest = Path.Combine(o.ModelsDir, name);
        log.Info($"importing {name}: {info.Architecture ?? "?"} \"{info.Name ?? "?"}\", role {role}, context {context?.ToString(CultureInfo.InvariantCulture) ?? "?"}");
        var sha = ModelFiles.CopyVerified(file, dest, Cli.Option(args, "--sha256"), log, trustExisting: false);
        var manifest = ModelsManifest.Load(o.ModelsDir);
        var entry = manifest.Upsert(new ModelEntry
        {
            Name = Cli.Option(args, "--name") ?? ModelsManifest.NameFromFile(name),
            File = name,
            Role = role,
            Sha256 = sha,
            SizeBytes = new FileInfo(dest).Length,
            ContextLength = context,
            License = Cli.Option(args, "--license") ?? info.License,
            Active = Cli.Flag(args, "--activate"),
        });
        var ram = HardwareInfo.Detect(o.DataDir).TotalRamMb;
        var tier = HardwareProfile.From(HardwareInfo.Detect(o.DataDir), o).ModelTier;
        manifest.EnsureActive(tier, ram, m => File.Exists(Path.Combine(o.ModelsDir, m.File)));
        manifest.Save(o.ModelsDir);
        log.Info($"{entry.Name} added to {Path.Combine(o.ModelsDir, ModelsManifest.FileName)} ({entry.Role}{(entry.Active ? ", active" : "")})");
        if (entry.License is null) log.Warn("the file names no licence: check that its licence allows your use (--license SPDX records it)");
    }
}

/// <summary>`raval help`: the commands of raval.exe.</summary>
internal static class HelpCommand
{
    public static Task<int> Run(string[] args)
    {
        var topic = args.FirstOrDefault()?.ToLowerInvariant();
        var text = topic switch
        {
            "setup" => SetupOptions.Usage,
            "backup" => BackupCommand.Usage,
            "restore" => RestoreCommand.Usage,
            "export" => ExportCommand.Usage,
            "demo-package" => DemoPackageCommand.Usage,
            "key" => KeyCommand.Usage,
            "hw" => HwCommand.Usage,
            "status" => StatusCommand.Usage,
            "uninstall" => UninstallCommand.Usage,
            "models" => ModelsCommand.Usage,
            "service" => ServiceCommand.Usage,
            "audit-head" or "audit-verify" => Raval.Core.Audit.AuditCommands.Usage,
            "reset-security" => Cli.ResetSecurityUsage,
            _ => $"""
                {AppInfo.NameEn} {AppInfo.Version} - raval.exe commands
                  raval [serve] [--data-dir DIR]   run the server (also as the Windows service {AppInfo.ServiceName})
                  raval setup                      install or upgrade on this machine (raval help setup)
                  raval status                     services, ports, database, health, certificate, disk
                  raval backup [--out DIR]         database dump + attachments + raval.json (without its secrets)
                  raval restore <backup>           replace the database from a backup or a package (--key-file on new hardware)
                  raval export [--out FILE]        the whole server in one package (.ravbak) to take elsewhere
                  raval demo-package [--out FILE]  the demo (sample bank, people, processes) in one package to restore
                  raval key status|export|verify   the master key's escrow, kept apart from the backups
                  raval models list|import         local AI models (GGUF)
                  raval hw [--json]                the hardware, laptop or not, and the tier and sizing it gets
                  raval service start|stop|restart the services in the right order
                  raval uninstall [--purge]        remove the services (data kept unless --purge)
                  raval audit-head [--out FILE]    sign the audit chain head into a file to keep elsewhere
                  raval audit-verify [--head FILE] check the audit log against its chain and kept heads
                  raval reset-security             the security policy back to its defaults (locked out by it)
                  raval migrate | version | reset-admin <user> | dev-init
                Details: raval help <command>. Guide: docs/INSTALL_FA.md
                """,
        };
        Console.WriteLine(text);
        return Task.FromResult(0);
    }
}
