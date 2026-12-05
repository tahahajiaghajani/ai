using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Resources;
using Raval.Core.Security;
using Raval.Core.Settings;

namespace Raval.App;

/// <summary>Administrative commands. Installation verbs (setup, uninstall, backup, restore, status, models) are
/// registered by App/Cli/*.cs through <see cref="Commands"/>.</summary>
public static partial class Cli
{
    /// <summary>verb → handler(args). Installation commands add themselves here (static constructor of their class).</summary>
    public static readonly Dictionary<string, Func<string[], Task<int>>> Commands = new(StringComparer.OrdinalIgnoreCase);

    static Cli()
    {
        Commands["reset-security"] = ResetSecurity;
        RegisterInstallCommands();
    }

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

    public const string ResetSecurityUsage = """
        raval reset-security [--data-dir DIR]
          Puts the security policy (Settings > Security: passwords, lockout, sessions, two-step sign-in, the address
          allow list, local sign-in) back to its defaults, for administrators shut out by it. Run it on the server;
          a running server takes the defaults within seconds. The values it replaced are printed and kept in the
          audit log (settings.reset_cli).
        """;

    /// <summary>
    /// «raval reset-security»: the security section back to its defaults (<see cref="SecuritySettings"/>'s initial
    /// values), written with a statement of its own like reset-admin's, audited with the values it replaced, and heard by
    /// a running server, which forgets the section it cached (migration 0030, <see cref="Core.Auth.SessionListener"/>).
    /// </summary>
    public static async Task<int> ResetSecurity(string[] args)
    {
        if (Flag(args, "--help") || Flag(args, "-h")) { Console.WriteLine(ResetSecurityUsage); return 0; }
        var options = RavalConfig.Load(Option(args, "--data-dir"));
        await using var db = new Db(options, HardwareProfile.From(HardwareInfo.Detect(options.DataDir), options));
        var key = SettingsService.KeyOf(typeof(SecuritySettings));
        var defaults = JsonSerializer.SerializeToNode(new SecuritySettings(), Json.Options)!.AsObject();
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var stored = await c.ExecuteScalarAsync<string?>("select value::text from core.settings where key = @key for update", new { key }, tx);
        JsonObject? before = null;
        try
        {
            if (stored is not null)
                before = JsonSerializer.SerializeToNode(JsonSerializer.Deserialize<SecuritySettings>(stored, Json.Options) ?? new SecuritySettings(), Json.Options)!.AsObject();
        }
        catch (JsonException) { } // unreadable: replaced as a whole
        var changed = before is null
            ? (stored is null ? [] : defaults.Select(p => p.Key).ToList())
            : defaults.Where(p => !JsonNode.DeepEquals(before[p.Key], p.Value)).Select(p => p.Key).ToList();
        await c.ExecuteAsync("""
            insert into core.settings (key, value, updated_at, updated_by) values (@key, @value::jsonb, now(), null)
            on conflict (key) do update set value = excluded.value, updated_at = now(), updated_by = null
            """, new { key, value = defaults.ToJsonString(Json.Options) }, tx);
        var details = new JsonObject
        {
            ["changed"] = new JsonArray([.. changed.Select(k => (JsonNode?)JsonValue.Create(k))]),
            ["before"] = before?.DeepClone() ?? (stored is null ? null : JsonValue.Create(stored)),
        };
        await c.ExecuteAsync("""
            insert into core.audit_log (actor_name, action, object_type, object_id, details)
            values ('raval reset-security', 'settings.reset_cli', 'settings', @key, @details::jsonb)
            """, new { key, details = details.ToJsonString(Json.Options) }, tx);
        await tx.CommitAsync();
        if (changed.Count == 0) Console.WriteLine("The security policy already had its default values.");
        else
        {
            Console.WriteLine("The security policy is back to its defaults. Replaced values:");
            foreach (var k in changed)
                Console.WriteLine($"  {k}: {before?[k]?.ToJsonString(Json.Options) ?? "(unreadable)"} -> {defaults[k]?.ToJsonString(Json.Options)}");
        }
        Console.WriteLine("Review it in Settings > Security (two-step sign-in, the address allow list) once you can sign in.");
        return 0;
    }
}
