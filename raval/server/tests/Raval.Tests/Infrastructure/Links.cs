using System.Diagnostics;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// Links the tests plant where the server must not follow one: a symbolic link to a file, and a link to a folder — on
/// Windows a junction (what anyone who may write in a folder can make there, no privilege needed), elsewhere a symbolic
/// link. Each is removed as a link (<see cref="File.Delete"/>, <see cref="Directory.Delete(string)"/>), its target left.
/// </summary>
public static class Links
{
    public static void ToFile(string link, string target) => File.CreateSymbolicLink(link, target);

    public static void ToFolder(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }
        var psi = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var a in new[] { "/c", "mklink", "/J", link, target }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0 || new DirectoryInfo(link).LinkTarget is null)
            throw new InvalidOperationException($"mklink /J {link} {target} failed ({p.ExitCode}): {output}");
    }

    /// <summary>
    /// Deletes a folder a test made, with the links planted in it: each link is removed as a link first, never followed, then
    /// the rest. A recursive <see cref="Directory.Delete(string, bool)"/> alone does not do on Windows: it takes a junction
    /// inside the folder for a volume mount point and fails on it («The parameter is incorrect»).
    /// </summary>
    public static void DeleteTree(string root)
    {
        if (!Directory.Exists(root)) return;
        Unlink(new DirectoryInfo(root));
        Directory.Delete(root, true);
    }

    private static void Unlink(DirectoryInfo folder)
    {
        foreach (var entry in folder.EnumerateFileSystemInfos())
        {
            if (entry.LinkTarget is not null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                if (entry is DirectoryInfo) Directory.Delete(entry.FullName);
                else File.Delete(entry.FullName);
            }
            else if (entry is DirectoryInfo sub) Unlink(sub);
        }
    }
}
