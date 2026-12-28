using System.Text;
using Npgsql;

namespace Raval.Core.Data;

/// <summary>
/// An upgrade `raval setup` began and has not finished (<see cref="FileName"/> in the data folder): marked as setup starts
/// on a data folder that has a raval.json — the installer has replaced the program by then — and before an upgrade's
/// safety backup, and taken away once setup has migrated the database (after that backup, or with --no-backup). While it
/// is there, nothing but `raval setup` applies the migrations of a database that has some applied: the server's start
/// (<c>StartupTasks</c>) and `raval migrate` refuse (<see cref="Refusal"/>), since they would migrate it without the
/// safety backup. With nothing to apply they go on: a setup that failed on the version the database already has holds
/// nothing back.
/// </summary>
public static class SetupPending
{
    public const string FileName = "setup-pending.txt";

    public static string PathIn(string dataDir) => Path.Combine(dataDir, FileName);

    public static bool Exists(string dataDir) => File.Exists(PathIn(dataDir));

    /// <summary>Marks the data folder: setup of <paramref name="version"/> began at <paramref name="when"/> (idempotent).</summary>
    public static void Mark(string dataDir, string version, string when) => File.WriteAllText(PathIn(dataDir),
        $"`raval setup` of version {version} began on this installation at {when} and has not finished.\r\n" +
        "Until it does, the server does not start while this version has migrations to apply, and `raval migrate` refuses them:\r\n" +
        "`raval setup` applies them, after the safety backup it takes before them. Run `raval setup` again from an elevated\r\n" +
        "prompt (or `raval setup --no-backup` after a backup of your own); it takes this file away once the database is migrated.\r\n",
        new UTF8Encoding(false));

    /// <summary>Setup migrated the database: the mark goes.</summary>
    public static void Clear(string dataDir) => File.Delete(PathIn(dataDir));

    /// <summary>Why the migrations of this version may not be applied now, outside `raval setup`, or null: the data folder is
    /// not marked, the database has none applied (a new one: nothing to lose), or none is pending.</summary>
    public static async Task<string?> Refusal(string dataDir, NpgsqlDataSource ds, CancellationToken ct)
    {
        if (!Exists(dataDir)) return null;
        if (await Migrator.PendingAsync(ds, ct) is not { Count: > 0 } pending) return null;
        return $"`raval setup` has not finished the upgrade of this installation ({PathIn(dataDir)}): the {pending.Count} migration(s) this " +
               "version brings are applied by `raval setup`, after the safety backup it takes before them, never at a start or by `raval migrate`. " +
               "Run `raval setup` again from an elevated prompt (or `raval setup --no-backup` after a backup of your own). The database was not changed.";
    }
}
