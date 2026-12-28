using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Raval.Tests.Infrastructure;

/// <summary>
/// A folder the test process may not list, as one the service meets that is locked to others (a folder `raval backup`
/// locks to administrators, a volume's System Volume Information, a share's snapshots): on Windows an explicit deny of
/// listing it for everyone, elsewhere mode 000. Root keeps listing a folder of mode 000 (CAP_DAC_OVERRIDE): there
/// <see cref="Listable"/> still says true, and a test asserts the rest of what it can. <see cref="Unlock"/> before the
/// folder is deleted.
/// </summary>
public static class Unlistable
{
    [SupportedOSPlatform("windows")]
    private static FileSystemAccessRule DenyList() =>
        new(new SecurityIdentifier(WellKnownSidType.WorldSid, null), FileSystemRights.ListDirectory, AccessControlType.Deny);

    public static void Lock(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(folder);
            var security = info.GetAccessControl();
            security.AddAccessRule(DenyList());
            info.SetAccessControl(security);
        }
        else File.SetUnixFileMode(folder, UnixFileMode.None);
    }

    public static void Unlock(string folder)
    {
        if (!Directory.Exists(folder)) return;
        if (OperatingSystem.IsWindows())
        {
            var info = new DirectoryInfo(folder);
            var security = info.GetAccessControl();
            security.RemoveAccessRule(DenyList());
            info.SetAccessControl(security);
        }
        else File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>Whether this process can list the folder after all (root can, whatever its mode).</summary>
    public static bool Listable(string folder)
    {
        try
        {
            _ = Directory.EnumerateFileSystemEntries(folder).Any();
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
    }
}
