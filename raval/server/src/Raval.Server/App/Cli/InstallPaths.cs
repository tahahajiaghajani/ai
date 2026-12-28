using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Raval.App.Install;

/// <summary>Where an installation lives: the data folder of the commands (status, backup, …) and the rules a data
/// folder must follow (its ACL is replaced and `uninstall --purge` deletes it).</summary>
internal static class InstallPaths
{
    /// <summary>--data-dir, else RAVAL_DATA_DIR, else the folder `raval setup` recorded in the registry, else the default.</summary>
    public static string ResolveDataDir(string[] args, InstallNames names)
    {
        var given = Cli.Option(args, "--data-dir");
        if (!string.IsNullOrWhiteSpace(given)) return Normalize(given);
        var env = Environment.GetEnvironmentVariable("RAVAL_DATA_DIR");
        if (!string.IsNullOrWhiteSpace(env)) return Normalize(env);
        if (OperatingSystem.IsWindows() && WinMachine.RegistryValue(names, "DataDir") is { Length: > 0 } reg) return Normalize(reg);
        return Normalize(RavalConfig.DefaultDataDir());
    }

    /// <summary>A full path without trailing separators or dots and without quotes (a trailing backslash inside a
    /// quoted service command line would escape the closing quote).</summary>
    public static string Normalize(string path)
    {
        var p = path.Trim().Trim('"');
        if (p.Length == 0) throw new UsageException("an empty path was given");
        p = Path.GetFullPath(p);
        var root = Path.GetPathRoot(p) ?? "";
        while (p.Length > root.Length && (p.EndsWith(Path.DirectorySeparatorChar) || p.EndsWith(Path.AltDirectorySeparatorChar) || p.EndsWith('.')))
            p = p[..^1];
        return p;
    }

    public static bool IsOurs(string dir, InstallNames names) =>
        File.Exists(Path.Combine(dir, names.ConfigFile)) || File.Exists(Path.Combine(dir, names.DataMarker));

    public static bool IsEmptyDir(string dir) => !Directory.Exists(dir) || !Directory.EnumerateFileSystemEntries(dir).Any();

    /// <summary>Folders a data folder must neither be nor contain.</summary>
    public static List<string> SystemFolders()
    {
        var list = new List<string>();
        void Add(Environment.SpecialFolder f)
        {
            try { var p = Environment.GetFolderPath(f); if (!string.IsNullOrWhiteSpace(p)) list.Add(Path.GetFullPath(p)); } catch { /* not on this OS */ }
        }
        if (OperatingSystem.IsWindows())
        {
            Add(Environment.SpecialFolder.Windows);
            Add(Environment.SpecialFolder.CommonApplicationData);
            Add(Environment.SpecialFolder.ProgramFiles);
            Add(Environment.SpecialFolder.ProgramFilesX86);
            Add(Environment.SpecialFolder.UserProfile);
            var users = Environment.GetEnvironmentVariable("PUBLIC");
            if (!string.IsNullOrWhiteSpace(users) && Path.GetDirectoryName(users) is { } u) list.Add(u);
        }
        else
        {
            list.AddRange(["/bin", "/boot", "/dev", "/etc", "/lib", "/proc", "/sbin", "/sys", "/usr", "/var"]);
            Add(Environment.SpecialFolder.UserProfile);
        }
        return list;
    }

    /// <summary>Why <paramref name="fullPath"/> cannot be a data folder, or null when it can.</summary>
    public static string? DataDirProblem(string fullPath, IEnumerable<string> systemFolders, bool exists, bool empty, bool ours, bool ignoreCase = true)
    {
        if (PlaceProblem("data folder", fullPath, systemFolders, ignoreCase) is { } problem) return problem;
        if (exists && !empty && !ours)
            return $"the data folder {fullPath} already holds other files: choose a new or empty folder (or one Raval already uses)";
        return null;
    }

    /// <summary>Why <paramref name="fullPath"/> cannot be the program folder, or null: setup gives the program folder
    /// permissions of its own, which must never land on a drive root or on a folder Windows and other programs use.</summary>
    public static string? ProgramDirProblem(string fullPath, IEnumerable<string> systemFolders, bool ignoreCase = true) =>
        PlaceProblem("program folder", fullPath, systemFolders, ignoreCase);

    private static string? PlaceProblem(string what, string fullPath, IEnumerable<string> systemFolders, bool ignoreCase)
    {
        var cmp = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        static string Trim(string p) => p.TrimEnd('\\', '/');
        var full = Trim(fullPath);
        var root = Trim(Path.GetPathRoot(fullPath) ?? "");
        if (full.Length == 0 || full.Equals(root, cmp)) return $"the {what} must not be a drive root ({fullPath}): use a folder such as D:\\Raval{(what == "data folder" ? "Data" : "")}";
        foreach (var sys in systemFolders.Select(Trim).Where(s => s.Length > 0))
        {
            if (full.Equals(sys, cmp) || sys.StartsWith(full + Path.DirectorySeparatorChar, cmp) || sys.StartsWith(full + '/', cmp) || sys.StartsWith(full + '\\', cmp))
                return $"the {what} must not be a system folder or contain one ({fullPath})";
        }
        var windows = systemFolders.Select(Trim).FirstOrDefault(s => s.EndsWith("Windows", cmp));
        if (windows is not null && (full.StartsWith(windows + '\\', cmp) || full.StartsWith(windows + '/', cmp)))
            return $"the {what} must not be inside the Windows folder ({fullPath})";
        return null;
    }
}

/// <summary>The SID of a Windows service's virtual account "NT SERVICE\&lt;name&gt;": S-1-5-80- followed by the SHA-1 of
/// the upper-cased name (UTF-16LE) as five little-endian 32-bit numbers. Known before the service exists, so folder
/// permissions can be granted in any order.</summary>
internal static class ServiceSid
{
    public static string Of(string serviceName)
    {
        var hash = SHA1.HashData(Encoding.Unicode.GetBytes(serviceName.ToUpperInvariant()));
        var sb = new StringBuilder("S-1-5-80");
        for (var i = 0; i < 5; i++) sb.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(hash.AsSpan(i * 4)).ToString(CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}
