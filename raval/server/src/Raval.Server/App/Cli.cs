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
        Console.Error.WriteLine($"unknown command '{verb}'. Commands: serve, migrate, version, dev-init, reset-admin, {string.Join(", ", Commands.Keys)}");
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

    public const string ResetAdminUsage = """
        raval reset-admin <username> [--make-local] [--data-dir DIR]
          Gives a local account a temporary password (changed at its next sign-in), unlocks and enables it, turns its
          two-step sign-in off and ends its sessions, for administrators shut out of the server. A domain (Active
          Directory) account is refused: its password is the directory's. With --make-local it becomes a local account
          and no longer signs in with its domain password. Every use is in the audit log (auth.password_reset_cli) and
          is told to the security officers and auditors: at once when the server runs, else when it next starts.
        """;

    /// <summary>
    /// «raval reset-admin»: break-glass for a person shut out of the server. A domain account keeps its source unless
    /// --make-local says otherwise. The change, the audit row and the event the running server announces
    /// (iam.break_glass_events, <see cref="Core.Auth.BreakGlassAnnouncer"/>) are one transaction.
    /// </summary>
    public static async Task<int> ResetAdmin(string[] args)
    {
        if (Flag(args, "--help") || Flag(args, "-h")) { Console.WriteLine(ResetAdminUsage); return 0; }
        // the first word that is neither an option nor an option's value
        var username = args.Where((a, i) => !a.StartsWith('-') && (i == 0 || !args[i - 1].Equals("--data-dir", StringComparison.OrdinalIgnoreCase))).FirstOrDefault();
        if (username is null) { Console.Error.WriteLine(ResetAdminUsage); return 2; }
        var makeLocal = Flag(args, "--make-local");
        var options = RavalConfig.Load(Option(args, "--data-dir"));
        await using var db = new Db(options, HardwareProfile.From(HardwareInfo.Detect(options.DataDir), options));
        await using var c = await db.OpenAsync();
        await using var tx = await c.BeginTransactionAsync();
        var user = await c.QueryFirstOrDefaultAsync<(Guid Id, string Source)>(
            "select id, source from iam.users where username = @u::citext and deleted_at is null for update", new { u = username }, tx);
        if (user.Id == Guid.Empty) { Console.Error.WriteLine($"user '{username}' not found"); return 1; }
        var madeLocal = user.Source != "local";
        if (madeLocal && !makeLocal)
        {
            Console.Error.WriteLine($"'{username}' is a domain (Active Directory) account: its password is the directory's, so reset it there.");
            Console.Error.WriteLine("If the directory cannot be reached, run again with --make-local to turn it into a local account; it will no longer sign in with its domain password.");
            return 1;
        }
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var password = new string(Enumerable.Range(0, 16).Select(_ => alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)]).ToArray());
        await c.ExecuteAsync("""
            update iam.users set password_hash = @h, must_change_password = true, failed_logins = 0, locked_until = null,
                   status = 'active', mfa_enabled = false, mfa_secret = null, source = 'local', updated_at = now()
            where id = @Id
            """, new { user.Id, h = PasswordHasher.Hash(password) }, tx);
        await c.ExecuteAsync("update iam.sessions set revoked_at = now() where user_id = @Id and revoked_at is null", new { user.Id }, tx);
        var (machine, osUser) = (Environment.MachineName, Environment.UserName);
        var details = new JsonObject { ["username"] = username, ["sourceBefore"] = user.Source, ["madeLocal"] = madeLocal, ["machine"] = machine, ["osUser"] = osUser };
        await c.ExecuteAsync("""
            insert into core.audit_log (actor_name, action, object_type, object_id, details)
            values ('raval reset-admin', 'auth.password_reset_cli', 'user', @id, @details::jsonb)
            """, new { id = user.Id.ToString(), details = details.ToJsonString(Json.Options) }, tx);
        await BreakGlassEvent(c, tx, "reset_admin", user.Id, username, new JsonObject { ["madeLocal"] = madeLocal, ["sourceBefore"] = user.Source });
        await tx.CommitAsync();
        Console.WriteLine($"New temporary password for {username}: {password}");
        Console.WriteLine("It must be changed at the next sign-in. Multi-factor authentication was turned off for this account.");
        if (madeLocal) Console.WriteLine("The account was a domain account; it is now a local account and no longer signs in with its domain password.");
        Console.WriteLine("The security officers and auditors are told of this reset.");
        return 0;
    }

    /// <summary>What an emergency command did, for the running server to announce (now, or at its next start).</summary>
    private static async Task BreakGlassEvent(Npgsql.NpgsqlConnection c, Npgsql.NpgsqlTransaction tx, string kind, Guid? userId, string? username, JsonObject details)
    {
        await c.ExecuteAsync("""
            insert into iam.break_glass_events (kind, user_id, username, machine, os_user, details)
            values (@kind, @userId, @username, @machine, @osUser, @details::jsonb)
            """, new { kind, userId, username, machine = Environment.MachineName, osUser = Environment.UserName, details = details.ToJsonString(Json.Options) }, tx);
        await c.ExecuteAsync("select pg_notify(@channel, @payload)",
            new { channel = Core.Auth.SessionListener.Channel, payload = Core.Auth.BreakGlassAnnouncer.Payload }, tx);
    }

    public const string ResetSecurityUsage = """
        raval reset-security [--data-dir DIR]
          Puts the security policy (Settings > Security: passwords, lockout, sessions, two-step sign-in, the address
          allow list, local sign-in) back to its defaults, for administrators shut out by it. Run it on the server;
          a running server takes the defaults within seconds. The values it replaced are printed and kept in the
          audit log (settings.reset_cli), and the security officers and auditors are told of it: at once when the
          server runs, else when it next starts.
        """;

    /// <summary>
    /// «raval reset-security»: the security section back to its defaults (<see cref="SecuritySettings"/>'s initial
    /// values), written with a statement of its own like reset-admin's, audited with the values it replaced, and heard by
    /// a running server, which forgets the section it cached (migration 0030, <see cref="Core.Auth.SessionListener"/>) and
    /// tells the security officers and auditors (<see cref="Core.Auth.BreakGlassAnnouncer"/>).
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
            ["machine"] = Environment.MachineName,
            ["osUser"] = Environment.UserName,
        };
        await c.ExecuteAsync("""
            insert into core.audit_log (actor_name, action, object_type, object_id, details)
            values ('raval reset-security', 'settings.reset_cli', 'settings', @key, @details::jsonb)
            """, new { key, details = details.ToJsonString(Json.Options) }, tx);
        await BreakGlassEvent(c, tx, "reset_security", null, null,
            new JsonObject { ["changed"] = new JsonArray([.. changed.Select(k => (JsonNode?)JsonValue.Create(k))]) });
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
