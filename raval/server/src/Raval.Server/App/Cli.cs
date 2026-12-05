using System.Security.Cryptography;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Resources;
using Raval.Core.Security;

namespace Raval.App;

/// <summary>Administrative commands. Installation verbs (setup, uninstall, backup, restore, status, models) are
/// registered by App/Cli/*.cs through <see cref="Commands"/>.</summary>
public static partial class Cli
{
    /// <summary>verb → handler(args). Installation commands add themselves here (static constructor of their class).</summary>
    public static readonly Dictionary<string, Func<string[], Task<int>>> Commands = new(StringComparer.OrdinalIgnoreCase);

    static Cli() => RegisterInstallCommands();

    /// <summary>Implemented in App/Cli/Install*.cs (partial); a no-op until those exist.</summary>
    static partial void RegisterInstallCommands();

    public static async Task<int> Run(string verb, string[] args)
    {
        if (Commands.TryGetValue(verb, out var handler)) return await handler(args);
        Console.Error.WriteLine($"unknown command '{verb}'. Commands: serve, migrate, hw, version, dev-init, reset-admin, {string.Join(", ", Commands.Keys)}");
        return 2;
    }

    public static string? Option(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (args[i].Equals(name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return args[i][(name.Length + 1)..];
        }
        return null;
    }

    public static bool Flag(string[] args, string name) => args.Any(a => a.Equals(name, StringComparison.OrdinalIgnoreCase));

    public static async Task<int> ResetAdmin(string[] args)
    {
        var username = args.FirstOrDefault(a => !a.StartsWith('-'));
        if (username is null) { Console.Error.WriteLine("usage: raval reset-admin <username> [--data-dir DIR]"); return 2; }
        var options = RavalConfig.Load(Option(args, "--data-dir"));
        await using var db = new Db(options, HardwareProfile.From(HardwareInfo.Detect(options.DataDir), options));
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var password = new string(Enumerable.Range(0, 16).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
        await using var c = await db.OpenAsync();
        var n = await c.ExecuteAsync("""
            update iam.users set password_hash = @h, must_change_password = true, failed_logins = 0, locked_until = null,
                   status = 'active', mfa_enabled = false, mfa_secret = null, source = 'local', updated_at = now()
            where username = @u and deleted_at is null
            """, new { u = username, h = PasswordHasher.Hash(password) });
        if (n == 0) { Console.Error.WriteLine($"user '{username}' not found"); return 1; }
        await c.ExecuteAsync("update iam.sessions set revoked_at = now() where user_id = (select id from iam.users where username = @u and deleted_at is null) and revoked_at is null", new { u = username });
        await c.ExecuteAsync("insert into core.audit_log (actor_name, action, object_type, object_id, details) values ('raval reset-admin', 'auth.password_reset_cli', 'user', @u, null)", new { u = username });
        Console.WriteLine($"New temporary password for {username}: {password}");
        Console.WriteLine("It must be changed at the next sign-in. Multi-factor authentication was turned off for this account.");
        return 0;
    }
}
