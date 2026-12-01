namespace Raval.App.Install;

/// <summary>
/// Who may change a folder, decided from its permission entries (SID, access mask, allow) and its owner - pure, so the
/// rules are tested anywhere; <see cref="WinAcl.Describe"/> reads a real folder's entries.
/// </summary>
internal static class FolderAccess
{
    public const string Administrators = "S-1-5-32-544";
    public const string LocalSystem = "S-1-5-18";
    public const string Users = "S-1-5-32-545";
    public const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    /// <summary>Stands for whoever creates something inside: harmless while nobody else may create anything there.</summary>
    public const string CreatorOwner = "S-1-3-0";

    /// <summary>FILE_WRITE_DATA, FILE_APPEND_DATA, FILE_WRITE_EA, FILE_DELETE_CHILD, FILE_WRITE_ATTRIBUTES, DELETE,
    /// WRITE_DAC, WRITE_OWNER, and GENERIC_ALL / GENERIC_WRITE of inherit-only entries.</summary>
    public const int ChangeRights = 0x2 | 0x4 | 0x10 | 0x40 | 0x100 | 0x10000 | 0x40000 | 0x80000 | 0x10000000 | 0x40000000;

    private static readonly Dictionary<string, string> Names = new()
    {
        ["S-1-1-0"] = "Everyone",
        ["S-1-5-11"] = "Authenticated Users",
        [Users] = "Users",
        ["S-1-5-4"] = "INTERACTIVE",
        ["S-1-5-32-546"] = "Guests",
        ["S-1-5-32-547"] = "Power Users",
        ["S-1-5-6"] = "SERVICE",
        ["S-1-5-19"] = "LOCAL SERVICE",
        ["S-1-5-20"] = "NETWORK SERVICE",
    };

    public static string Name(string sid) => Names.TryGetValue(sid, out var n) ? $"{n} ({sid})" : sid;

    /// <summary>Groups every service's virtual account is in besides its own SID: Everyone, Authenticated Users, Users,
    /// SERVICE.</summary>
    public static readonly string[] ServiceGroups = ["S-1-1-0", "S-1-5-11", Users, "S-1-5-6"];

    /// <summary>Whether a service's account (<paramref name="serviceSid"/> or one of <see cref="ServiceGroups"/>) may read
    /// and run a file with these permission entries (explicit and inherited): read and execute allowed, and neither
    /// denied. Generic rights count as what they stand for.</summary>
    public static bool ServiceCanRun(IEnumerable<(string Sid, int Mask, bool Allow)> rules, string serviceSid)
    {
        const int read = 0x1, execute = 0x20, genericAll = 0x10000000, genericExecute = 0x20000000;
        const int genericRead = unchecked((int)0x80000000);
        var who = new HashSet<string>(ServiceGroups.Append(serviceSid), StringComparer.OrdinalIgnoreCase);
        int allowed = 0, denied = 0;
        foreach (var (sid, mask, allow) in rules)
        {
            if (!who.Contains(sid)) continue;
            var m = mask;
            if ((m & genericAll) != 0) m |= read | execute;
            if ((m & genericRead) != 0) m |= read;
            if ((m & genericExecute) != 0) m |= execute;
            if (allow) allowed |= m;
            else denied |= m;
        }
        return (allowed & (read | execute)) == (read | execute) && (denied & (read | execute)) == 0;
    }

    /// <summary>
    /// Why the program folder is not safe to run services from and to put on the machine PATH, or nothing: an allow
    /// entry that lets anyone but Administrators, SYSTEM and TrustedInstaller write, append, delete or change
    /// permissions (also for what is created inside), an owner who is none of them nor the installing administrator
    /// (an owner may always change the permissions again), or no permission entries at all (FAT, a null DACL).
    /// </summary>
    public static List<string> ProgramFolderProblems(IEnumerable<(string Sid, int Mask, bool Allow)> rules, string? owner, string installingUser)
    {
        var problems = new List<string>();
        var list = rules.ToList();
        if (list.Count == 0) problems.Add("it has no permission entries (not NTFS, or open to everyone)");
        var trusted = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Administrators, LocalSystem, TrustedInstaller, CreatorOwner };
        var writers = list.Where(r => r.Allow && (r.Mask & ChangeRights) != 0 && !trusted.Contains(r.Sid)).Select(r => r.Sid).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (writers.Count > 0) problems.Add($"{string.Join(", ", writers.Select(Name))} may add or change files in it");
        if (owner is not null && !trusted.Contains(owner) && !owner.Equals(installingUser, StringComparison.OrdinalIgnoreCase))
            problems.Add($"its owner {Name(owner)} may change its permissions");
        return problems;
    }
}
