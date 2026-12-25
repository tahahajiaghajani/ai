using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Hosting;
using Raval.Core.Settings;
using Raval.Modules.Admin;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Admin;

/// <summary>
/// A folder's disk is the volume the folder is on, never its path's root: a backups folder (or the data folder) may be a
/// volume mounted in a folder, a junction or a link to another disk — on Linux a separate mount — or a network share. The
/// room a backup, an export, an upload or a restore checks, the health page's disks, the metrics and the alerts measure
/// that volume, and the alerts tell two disks apart by it.
/// </summary>
public class VolumeTests
{
    /// <summary>A folder of a volume other than the temporary folder's, of another size, and that volume's size: on Windows
    /// a folder this account may write in on another fixed disk (the runner's work disk, RUNNER_TEMP, beside the system disk
    /// the temporary folder is on; else another disk's root); /dev/shm on Linux where it is a mount of its own; null
    /// elsewhere or when there is none.</summary>
    internal static (string Folder, long Total)? OtherVolume()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var temp = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()))!;
                var tempTotal = new DriveInfo(temp).TotalSize;
                var candidates = new List<string>();
                if (Environment.GetEnvironmentVariable("RUNNER_TEMP") is { Length: > 0 } runner) candidates.Add(Path.GetFullPath(runner));
                candidates.AddRange(DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed && d.IsReady).Select(d => d.RootDirectory.FullName));
                foreach (var folder in candidates)
                {
                    var root = Path.GetPathRoot(folder)!;
                    if (string.Equals(root, temp, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(folder)) continue;
                    var total = new DriveInfo(root).TotalSize;
                    if (total <= 0 || total == tempTotal || !Writable(folder)) continue;
                    return (folder, total);
                }
                return null;
            }
            if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm")) return null;
            var shm = new DriveInfo("/dev/shm").TotalSize;
            var tmp = new DriveInfo(Path.GetPathRoot(Path.GetTempPath())!).TotalSize;
            return shm > 0 && shm != tmp ? ("/dev/shm", shm) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>Whether this account can make (and remove) a folder in <paramref name="folder"/>.</summary>
    private static bool Writable(string folder)
    {
        var probe = Path.Combine(folder, $"raval-volume-probe-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(probe);
            Directory.Delete(probe);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>On every platform (on Windows through the system's own calls): a folder is measured and named, one not yet
    /// made is on the volume of the folder above it, and two folders of one volume are one volume.</summary>
    [Fact]
    public void A_folders_volume_is_measured_and_named()
    {
        var root = Path.Combine(Path.GetTempPath(), $"raval-volume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var (free, total) = Volumes.Measure(root);
            Assert.True(total > 0 && free >= 0 && free <= total);
            var later = Path.Combine(root, "not", "yet");
            Assert.Equal(total, Volumes.Measure(later).Total);
            Assert.False(Directory.Exists(later));
            Assert.NotNull(Volumes.Identity(root));
            Assert.True(Volumes.Same(root, later));
            Assert.Equal(total, HealthRules.Volume(later)!.Value.Total);
            Assert.True(Directory.Exists(later));
        }
        finally { Directory.Delete(root, true); }
    }

    /// <summary>
    /// A folder reached through a link to another volume — a mount on Linux, as a junction or a volume mounted in a folder on
    /// Windows (here a junction to another fixed disk, through the system's own calls) — is measured on that volume, not on
    /// its path's root, and is not on the volume of the folder the link is in.
    /// </summary>
    [OtherVolumeFact]
    public void A_folder_linked_to_another_volume_is_measured_on_that_volume()
    {
        var (other, otherTotal) = OtherVolume()!.Value;
        var target = Path.Combine(other, $"raval-volume-{Guid.NewGuid():N}");
        var home = Path.Combine(Path.GetTempPath(), $"raval-volume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(target);
        Directory.CreateDirectory(home);
        try
        {
            var link = Path.Combine(home, "backups");
            Links.ToFolder(link, target);
            var inside = Path.Combine(link, "blobs");
            Assert.Equal(otherTotal, HealthRules.Volume(inside)!.Value.Total);
            Assert.Equal(otherTotal, Volumes.Measure(link).Total);
            Assert.NotEqual(Volumes.Measure(home).Total, Volumes.Measure(link).Total);
            Assert.True(Volumes.Same(inside, target));
            Assert.False(Volumes.Same(link, home));
        }
        finally
        {
            // the link goes as a link (a recursive delete takes a junction for a mounted volume on Windows)
            Links.DeleteTree(home);
            Directory.Delete(target, true);
        }
    }
}

/// <summary>A fact that needs a volume other than the temporary folder's (<see cref="VolumeTests.OtherVolume"/>).</summary>
public sealed class OtherVolumeFactAttribute : FactAttribute
{
    public OtherVolumeFactAttribute()
    {
        if (VolumeTests.OtherVolume() is null) Skip = "no volume other than the temporary folder's to link to (another fixed disk on Windows, /dev/shm on Linux)";
    }
}

/// <summary>The alerts tell the backups' disk apart from the data disk by the volume each folder is on.</summary>
public class VolumeAlertTests(TestApp app) : IClassFixture<TestApp>
{
    /// <summary>
    /// A backups folder linked, from inside the data folder, to another volume: the data disk's alert no longer speaks for it
    /// («پشتیبان‌ها روی دیسک داده‌ها هستند») — it has its own, measured on its own volume — while a backups folder that
    /// is a plain folder of the data folder's disk is told with that disk.
    /// </summary>
    [OtherVolumeFact]
    public async Task A_backups_folder_on_another_volume_under_the_data_folder_has_its_own_disk_alert()
    {
        if (TestDb.SkipReason is not null) return;
        await app.Services.GetRequiredService<SettingsService>().Set(new MonitoringSettings { AlertsEnabled = false }, null);
        var alerts = app.Services.GetRequiredService<HealthAlertService>();
        var (other, _) = VolumeTests.OtherVolume()!.Value;
        var target = Path.Combine(other, $"raval-volume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(target);
        var link = Path.Combine(app.Options.DataDir, $"linked-backups-{Guid.NewGuid():N}");
        Links.ToFolder(link, target);
        var before = app.Options.Paths.Backups;
        try
        {
            async Task<AlertSignal> Backup() =>
                (await alerts.Signals(new MonitoringSettings(), DateTime.UtcNow, default)).Single(x => x.Key.StartsWith("disk:backup@", StringComparison.Ordinal));

            app.Options.Paths.Backups = Path.Combine(app.Options.DataDir, "plain-backups");
            Assert.Contains("روی دیسک داده‌ها", (await Backup()).Message);

            app.Options.Paths.Backups = link;
            var own = await Backup();
            Assert.DoesNotContain("روی دیسک داده‌ها", own.Message);
            Assert.Contains(link, own.Message);
        }
        finally
        {
            app.Options.Paths.Backups = before;
            Directory.Delete(link);
            Directory.Delete(target, true);
        }
    }
}
