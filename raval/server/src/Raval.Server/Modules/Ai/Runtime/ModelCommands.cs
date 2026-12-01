using System.Text.Json;
using Raval.App;
using Raval.Core.Http;

namespace Raval.Modules.Ai.Runtime;

/// <summary>
/// <c>raval models list|import|verify</c> for the installer and administrators (works without the server running).
/// The packaging module registers it: <c>Cli.Commands["models"] = ModelCommands.Run;</c>
/// <code>
/// raval models list [--data-dir DIR]
/// raval models import &lt;file.gguf&gt; [--role chat|chatLarge|embed|rerank] [--name id] [--title text] [--licence spdx]
///                     [--tier lite|standard|large] [--ctx N] [--activate|--no-activate] [--move] [--data-dir DIR]
/// raval models verify &lt;name&gt; [--data-dir DIR]
/// </code>
/// A running service notices models.json changes by itself (the runtime restarts a role whose active model changed).
/// </summary>
public static class ModelCommands
{
    public static async Task<int> Run(string[] args)
    {
        var verb = args.FirstOrDefault(a => !a.StartsWith('-'))?.ToLowerInvariant();
        var rest = args.SkipWhile(a => a.StartsWith('-')).Skip(1).ToArray();
        var options = RavalConfig.Load(Cli.Option(args, "--data-dir"));
        var registry = new ModelRegistry(options);
        try
        {
            switch (verb)
            {
                case "list":
                {
                    var list = await registry.List();
                    if (registry.ManifestError is { } unreadable)
                    {
                        Console.Error.WriteLine("error: " + unreadable);
                        return 1;
                    }
                    foreach (var m in list)
                        Console.WriteLine($"{(m.Active ? "*" : " ")} {m.Name,-40} {m.Role,-10} {m.SizeBytes / 1048576.0,10:0} MB  {m.Tier,-8} {m.Status,-10} {m.File}");
                    foreach (var f in registry.UnlistedFiles())
                        Console.WriteLine($"? {f.SuggestedName,-40} {f.SuggestedRole,-10} {f.Size / 1048576.0,10:0} MB  (not registered) {f.File}");
                    if (list.Count == 0) Console.WriteLine($"no models in {registry.Dir}");
                    return 0;
                }
                case "import":
                {
                    var file = rest.FirstOrDefault(a => !a.StartsWith('-'));
                    if (file is null)
                    {
                        Console.Error.WriteLine("usage: raval models import <file.gguf> [--role chat|chatLarge|embed|rerank] [--name id] [--activate] [--move]");
                        return 2;
                    }
                    bool? activate = Cli.Flag(args, "--activate") ? true : Cli.Flag(args, "--no-activate") ? false : null;
                    var import = new ModelImport(Cli.Option(args, "--name"), Cli.Option(args, "--title"), Cli.Option(args, "--role"),
                        Cli.Option(args, "--licence") ?? Cli.Option(args, "--license"), Cli.Option(args, "--tier"),
                        int.TryParse(Cli.Option(args, "--ctx"), out var ctx) ? ctx : null, null, activate);
                    var full = Path.GetFullPath(file);
                    var inside = full.StartsWith(Path.GetFullPath(registry.Dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
                    var entry = inside
                        ? await registry.RegisterExisting(Path.GetRelativePath(registry.Dir, full), import, "cli")
                        : await registry.ImportFile(full, import, Cli.Flag(args, "--move"));
                    if (inside) entry = await registry.Verify(entry.Name);
                    Console.WriteLine(JsonSerializer.Serialize(entry, new JsonSerializerOptions(Json.Options) { WriteIndented = true }));
                    return 0;
                }
                case "verify":
                {
                    var name = rest.FirstOrDefault(a => !a.StartsWith('-'));
                    if (name is null) { Console.Error.WriteLine("usage: raval models verify <name>"); return 2; }
                    var entry = await registry.Verify(name);
                    Console.WriteLine($"{entry.Name}: {entry.Status} {entry.Sha256}");
                    return entry.Status == "corrupt" ? 1 : 0;
                }
                default:
                    Console.Error.WriteLine("usage: raval models list|import|verify");
                    return 2;
            }
        }
        catch (ApiException e)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 1;
        }
    }
}
