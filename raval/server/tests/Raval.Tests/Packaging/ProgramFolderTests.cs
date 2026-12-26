using Raval.App.Install;

namespace Raval.Tests.Packaging;

/// <summary>The program folder holds what the services run and goes on the machine PATH: setup locks it when anyone
/// but Administrators, SYSTEM and TrustedInstaller may change it (a folder under a drive root inherits the drive's
/// permissions).</summary>
public class ProgramFolderTests
{
    private const string Admins = "S-1-5-32-544", System = "S-1-5-18", Users = "S-1-5-32-545", AuthUsers = "S-1-5-11", Everyone = "S-1-1-0";
    private const string CreatorOwner = "S-1-3-0", AppPackages = "S-1-15-2-1";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    private const string SomeUser = "S-1-5-21-1004336348-1177238915-682003330-1001";
    private const string Installer = "S-1-5-21-1004336348-1177238915-682003330-500";
    private const int FullControl = 0x1F01FF, Modify = 0x1301BF, ReadExecute = 0x1200A9, GenericAll = 0x10000000;
    private const int CreateFiles = 0x2, CreateFolders = 0x4;

    private static List<string> Problems(string? owner, params (string Sid, int Mask, bool Allow)[] rules) =>
        FolderAccess.ProgramFolderProblems(rules, owner, Installer);

    [Fact]
    public void Under_program_files_nothing_is_changed()
    {
        Assert.Empty(Problems(TrustedInstaller,
            (TrustedInstaller, FullControl, true), (System, FullControl, true), (Admins, FullControl, true), (Users, ReadExecute, true),
            (CreatorOwner, GenericAll, true), (AppPackages, ReadExecute, true)));
        // as setup leaves a folder elsewhere
        Assert.Empty(Problems(Admins, (Admins, FullControl, true), (System, FullControl, true), (Users, ReadExecute, true)));
        // made by the administrator who installs (the "object creator" owner policy)
        Assert.Empty(Problems(Installer, (Admins, FullControl, true), (System, FullControl, true), (Users, ReadExecute, true)));
    }

    [Fact]
    public void A_folder_under_a_windows_server_drive_root_lets_users_add_files()
    {
        // D:\Raval inherits D:\ : Users may create folders (CI)(AD) and, below, files (CI)(IO)(WD)
        var p = Problems(Admins, (Admins, FullControl, true), (System, FullControl, true), (CreatorOwner, GenericAll, true),
            (Users, ReadExecute, true), (Users, CreateFolders, true), (Users, CreateFiles, true));
        Assert.Single(p);
        Assert.Contains("Users", p[0]);
    }

    [Fact]
    public void A_folder_on_a_windows_11_data_drive_lets_every_user_modify_it()
    {
        var p = Problems(Admins, (Admins, FullControl, true), (System, FullControl, true), (AuthUsers, Modify, true));
        Assert.Contains("Authenticated Users", Assert.Single(p));
        Assert.NotEmpty(Problems(Admins, (Admins, FullControl, true), (Everyone, FullControl, true)));
    }

    [Fact]
    public void An_owner_who_is_not_an_administrator_can_give_himself_access_again()
    {
        // a user who created D:\Raval before the installation keeps WRITE_DAC as its owner
        var p = Problems(SomeUser, (Admins, FullControl, true), (System, FullControl, true), (Users, ReadExecute, true));
        Assert.Contains(SomeUser, Assert.Single(p));
    }

    [Fact]
    public void Deny_entries_and_missing_permissions()
    {
        Assert.Empty(Problems(Admins, (Admins, FullControl, true), (System, FullControl, true), (Everyone, FullControl, false)));
        // no permission list at all (FAT, or a null DACL that lets everyone in) is never taken as safe
        Assert.NotEmpty(Problems(Admins));
    }
}
