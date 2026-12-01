using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Raval.App.Install;

/// <summary>
/// Folder and file permissions with icacls, always by SID (account names are localised on some Windows editions).
/// The data folder belongs to Administrators and SYSTEM; the services' virtual accounts get only what they need.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WinAcl
{
    public const string Administrators = "S-1-5-32-544";
    public const string LocalSystem = "S-1-5-18";

    private static string Icacls => Path.Combine(Environment.SystemDirectory, "icacls.exe");

    /// <summary>Replaces the folder's permissions: nothing inherited from above, full control for Administrators and
    /// SYSTEM (inherited by everything inside), then <paramref name="grants"/> (SID, icacls rights such as "(OI)(CI)M").</summary>
    public static void LockFolder(string dir, InstallLog log, params (string Sid, string Rights)[] grants)
    {
        var args = new List<string> { dir, "/inheritance:r", "/grant:r", $"*{Administrators}:(OI)(CI)F", "/grant:r", $"*{LocalSystem}:(OI)(CI)F" };
        foreach (var (sid, rights) in grants) args.AddRange(["/grant:r", $"*{sid}:{rights}"]);
        args.Add("/Q");
        Proc.Run(Icacls, args, log, new ProcOptions { Quiet = true });
    }

    /// <summary>A file only Administrators and SYSTEM (and <paramref name="grants"/>) can open.</summary>
    public static void LockFile(string file, InstallLog log, params (string Sid, string Rights)[] grants)
    {
        var args = new List<string> { file, "/inheritance:r", "/grant:r", $"*{Administrators}:F", "/grant:r", $"*{LocalSystem}:F" };
        foreach (var (sid, rights) in grants) args.AddRange(["/grant:r", $"*{sid}:{rights}"]);
        args.Add("/Q");
        Proc.Run(Icacls, args, log, new ProcOptions { Quiet = true });
    }

    /// <summary>Adds grants (existing entries are kept).</summary>
    public static void Grant(string path, InstallLog log, params (string Sid, string Rights)[] grants)
    {
        var args = new List<string> { path };
        foreach (var (sid, rights) in grants) args.AddRange(["/grant", $"*{sid}:{rights}"]);
        args.Add("/Q");
        Proc.Run(Icacls, args, log, new ProcOptions { Quiet = true });
    }

    /// <summary>Removes every granted entry of the SID (and what was inherited from it below).</summary>
    public static void Revoke(string path, string sid, InstallLog log) =>
        Proc.Run(Icacls, [path, "/remove:g", $"*{sid}", "/Q"], log, new ProcOptions { Quiet = true });

    /// <summary>The folder no longer inherits permissions from its parent (LockFolder ran on it).</summary>
    public static bool IsProtected(string dir) => new DirectoryInfo(dir).GetAccessControl().AreAccessRulesProtected;

    /// <summary>The folder grants the SID at least <paramref name="rights"/> explicitly (for files and folders below too
    /// when <paramref name="inherited"/>). Changing an inheritable entry makes Windows rewrite the permissions of every
    /// file below - slow for a large attachment store - so upgrades only change what is missing.</summary>
    public static bool Has(string dir, string sid, FileSystemRights rights, bool inherited)
    {
        var rules = new DirectoryInfo(dir).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule r in rules)
        {
            if (r.AccessControlType != AccessControlType.Allow || r.IdentityReference.Value != sid || (r.FileSystemRights & rights) != rights) continue;
            if (!inherited || r.InheritanceFlags == (InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit)) return true;
        }
        return false;
    }
}

/// <summary>The inbound Windows Firewall rule of the web server (netsh: works without PowerShell modules).</summary>
[SupportedOSPlatform("windows")]
internal static class WinFirewall
{
    private static string Netsh => Path.Combine(Environment.SystemDirectory, "netsh.exe");

    public static void Allow(string rule, string program, IReadOnlyCollection<int> ports, InstallLog log)
    {
        Remove(rule, log);
        if (ports.Count == 0) return;
        Proc.Run(Netsh, ["advfirewall", "firewall", "add", "rule", $"name={rule}", "dir=in", "action=allow", "protocol=TCP",
            $"localport={string.Join(',', ports)}", $"program={program}", "profile=any", "enable=yes",
            "description=Raval web server: HTTPS and HTTP of raval.exe (written by raval setup)"], log);
    }

    public static void Remove(string rule, InstallLog log) =>
        Proc.Run(Netsh, ["advfirewall", "firewall", "delete", "rule", $"name={rule}"], log, new ProcOptions { Check = false, Quiet = true });

    public static bool Exists(string rule) =>
        Proc.Run(Netsh, ["advfirewall", "firewall", "show", "rule", $"name={rule}"], null, new ProcOptions { Check = false, Timeout = TimeSpan.FromSeconds(30) }).ExitCode == 0;
}
