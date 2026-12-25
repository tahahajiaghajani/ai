using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Raval.Core.Hosting;

/// <summary>
/// The volume a folder is on — the folder's own, never its path's root: a folder may be a volume mounted in a folder, a
/// junction or a symbolic link to another disk (on Linux, a separate mount), or a network share. On Windows the folder
/// itself is measured (<c>GetDiskFreeSpaceExW</c>, which follows a mounted folder or a junction and reads a UNC share as
/// the share reports itself) and its volume is named by the serial number of the volume a handle to it is on; elsewhere
/// the file system of the folder is measured (statvfs) and named by the mount its real path, links followed, is under
/// (<see cref="MountNames"/>: as the system lists it, its escapes read back).
/// A folder that does not exist yet is on the volume of the nearest one above it that does.
/// </summary>
public static class Volumes
{
    /// <summary>The bytes free for this server and the size of the volume a folder is on; an <see cref="IOException"/>
    /// when the system cannot say.</summary>
    public static (long Free, long Total) Measure(string folder)
    {
        var path = Existing(folder);
        if (OperatingSystem.IsWindows())
        {
            // a share's path needs its trailing separator, and any folder takes one
            if (!GetDiskFreeSpaceExW(path.EndsWith('\\') ? path : path + "\\", out var free, out var total, out _))
                throw new IOException($"{path}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
            return ((long)free, (long)total);
        }
        var drive = new DriveInfo(path);
        return (drive.AvailableFreeSpace, drive.TotalSize);
    }

    /// <summary>Whether two folders are on one volume: false when either cannot be told (each is then told of on its
    /// own).</summary>
    public static bool Same(string a, string b) => Identity(a) is { } x && Identity(b) is { } y && x == y;

    /// <summary>What names the volume a folder is on, or null when it cannot be told.</summary>
    public static string? Identity(string folder)
    {
        try
        {
            var path = Existing(folder);
            if (OperatingSystem.IsWindows())
            {
                // no access asked, any sharing, a folder's handle: through a mounted folder, a junction or a link
                using var handle = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info)) return null;
                // the serial number, with the size against two volumes that share one (a cloned disk)
                return $"{info.VolumeSerialNumber:x8}:{Measure(path).Total}";
            }
            var real = RealPath(path);
            var mount = DriveInfo.GetDrives().SelectMany(d => MountNames(d.Name)).Where(m => Under(real, m)).MaxBy(m => m.Length);
            return mount is null ? null : $"{mount}:{Measure(path).Total}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException) { return null; }
    }

    /// <summary>The folder in full, or the nearest folder above it that exists.</summary>
    private static string Existing(string folder)
    {
        var path = Path.GetFullPath(folder);
        while (!Directory.Exists(path) && Path.GetDirectoryName(path) is { } parent) path = parent;
        return path;
    }

    /// <summary>
    /// A mount's folder as Linux lists it (/proc/self/mountinfo, which <see cref="DriveInfo.GetDrives"/> gives as it is):
    /// a space, a tab, a new line and a backslash in its name are written «\040», «\011», «\012» and «\134» — read back
    /// here (a backup disk mounted at «/mnt/backup disk»), and the name as given too, should the list come read back.
    /// </summary>
    internal static IEnumerable<string> MountNames(string listed)
    {
        yield return listed;
        if (Unescape(listed) is var read && read != listed) yield return read;
    }

    private static string Unescape(string listed)
    {
        if (!listed.Contains('\\')) return listed;
        var b = new System.Text.StringBuilder(listed.Length);
        for (var i = 0; i < listed.Length; i++)
        {
            char? c = listed[i] == '\\' && i + 3 < listed.Length ? listed.Substring(i + 1, 3) switch
            {
                "040" => ' ', "011" => '\t', "012" => '\n', "134" => '\\', _ => null,
            } : null;
            if (c is { } one) { b.Append(one); i += 3; }
            else b.Append(listed[i]);
        }
        return b.ToString();
    }

    private static bool Under(string path, string mount) =>
        path == mount || path.StartsWith(mount.EndsWith('/') ? mount : mount + "/", StringComparison.Ordinal);

    /// <summary>A full path with each symbolic link in it followed (forty at most).</summary>
    private static string RealPath(string path)
    {
        for (var links = 0; links < 40; links++)
        {
            var root = Path.GetPathRoot(path)!;
            var parts = path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            var current = root;
            string? followed = null;
            for (var i = 0; i < parts.Length && followed is null; i++)
            {
                current = Path.Combine(current, parts[i]);
                // a link: the rest of the path goes on from where it leads (a relative target from the link's folder)
                if (new FileInfo(current).LinkTarget is { } target)
                    followed = Path.GetFullPath(Path.Combine([Path.GetDirectoryName(current)!, target, .. parts[(i + 1)..]]));
            }
            if (followed is null) return current;
            path = followed;
        }
        return path;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out ulong freeToCaller, out ulong total, out ulong totalFree);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    /// <summary>BY_HANDLE_FILE_INFORMATION (its times as pairs of words, as Windows lays them out).</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
        public uint VolumeSerialNumber;
        public uint SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }
}
