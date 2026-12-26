using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32;

namespace Raval.App.Install;

/// <summary>Machine-wide Windows integration of an installation: elevation, the HKLM\SOFTWARE\Raval key (InstallDir,
/// DataDir, Version), the machine PATH and environment, and the Start menu.</summary>
[SupportedOSPlatform("windows")]
internal static class WinMachine
{
    private const string EnvironmentKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";

    public static bool IsElevated()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.IsSystem || new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static string CurrentUserSid()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.User?.Value ?? throw new SetupException("the SID of the current account cannot be read");
    }

    public static string CurrentUserName()
    {
        using var id = WindowsIdentity.GetCurrent();
        return id.Name;
    }

    public static string? RegistryValue(InstallNames names, string value)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(names.RegistryKey);
            return k?.GetValue(value) as string;
        }
        catch { return null; }
    }

    public static void WriteRegistry(InstallNames names, IReadOnlyDictionary<string, string> values)
    {
        using var k = Registry.LocalMachine.CreateSubKey(names.RegistryKey, writable: true);
        foreach (var (name, value) in values) k.SetValue(name, value, RegistryValueKind.String);
    }

    public static void DeleteRegistry(InstallNames names)
    {
        try { Registry.LocalMachine.DeleteSubKeyTree(names.RegistryKey, throwOnMissingSubKey: false); } catch { /* already gone */ }
    }

    /// <summary>Adds (or removes) a folder in the machine PATH, keeping the value's type (REG_EXPAND_SZ) and its
    /// unexpanded %variables%; true when the value changed.</summary>
    public static bool ChangeMachinePath(string dir, bool add)
    {
        using var k = Registry.LocalMachine.OpenSubKey(EnvironmentKey, writable: true);
        if (k is null) return false;
        var kind = k.GetValueNames().Contains("Path", StringComparer.OrdinalIgnoreCase) ? k.GetValueKind("Path") : RegistryValueKind.ExpandString;
        var current = k.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
        var parts = current.Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
        bool Same(string p) => string.Equals(p.Trim().TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
        var present = parts.Any(Same);
        if (add == present) return false;
        if (add) parts.Add(dir);
        else parts.RemoveAll(Same);
        k.SetValue("Path", string.Join(';', parts), kind is RegistryValueKind.String or RegistryValueKind.ExpandString ? kind : RegistryValueKind.ExpandString);
        BroadcastEnvironmentChange();
        return true;
    }

    public static string? MachineEnvironment(string name) => Environment.GetEnvironmentVariable(name, EnvironmentVariableTarget.Machine);

    public static void SetMachineEnvironment(string name, string? value) => Environment.SetEnvironmentVariable(name, value, EnvironmentVariableTarget.Machine);

    public static string StartMenuPrograms() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs");

    private static void BroadcastEnvironmentChange()
    {
        try { SendMessageTimeout(new IntPtr(0xffff), 0x001A, UIntPtr.Zero, "Environment", 0x0002, 3000, out _); }
        catch { /* new sessions read the registry anyway */ }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);
}
