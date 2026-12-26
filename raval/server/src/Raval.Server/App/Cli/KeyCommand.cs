using System.Text;
using System.Text.Json;
using Dapper;
using Npgsql;
using Raval.Core.Persian;
using Raval.Modules.Admin;
using Raval.Core.Data;

namespace Raval.App.Install;

/// <summary>
/// `raval key`: the master key's escrow on the command line (the web's is Operations ← «کلید اصلی», for system
/// administrators): its status, a new escrow and the test of a file. raval.json, and so this command, is for the
/// machine's administrators only; what it does is recorded in the database and the audit log when the database answers.
/// </summary>
internal static class KeyCommand
{
    public const string Usage = """
        raval key [status] [--data-dir DIR]
          The id of raval.json's master key and the escrows taken of it (exit code 1 when it has none).
        raval key export [--out FILE] [--passphrase-file FILE] [--note TEXT] [--data-dir DIR]
          Writes an escrow of the master key (default .\raval-master-key-<id>.json, never over an existing file): the key
          encrypted with a passphrase of at least 12 characters, asked twice (or the first line of --passphrase-file).
          Keep the file and the passphrase apart from the backups (a safe, the bank's key vault): a backup restored on
          other hardware needs them (raval restore <backup> --key-file FILE). Backups never hold the key.
        raval key verify FILE [--passphrase-file FILE] [--data-dir DIR]
          Opens an escrow with its passphrase; exit code 0 when it holds this server's master key (recorded as tested).
        """;

    public static async Task<int> Run(string[] args)
    {
        if (Cli.Flag(args, "--help")) { Console.WriteLine(Usage); return 0; }
        var words = args.Where(a => !a.StartsWith('-') && !IsOptionValue(args, a)).ToList();
        var verb = words.FirstOrDefault()?.ToLowerInvariant() ?? "status";
        var names = InstallNames.Current;
        var dataDir = InstallPaths.ResolveDataDir(args, names);
        var o = RavalConfig.Load(dataDir);
        if (!File.Exists(o.ConfigFile)) { Console.Error.WriteLine($"error: {o.ConfigFile} not found (is Raval installed? give --data-dir)"); return 1; }
        if (MasterKeyEscrow.KeyIdOf(o.Security.MasterKey) is not { } keyId)
        {
            Console.Error.WriteLine($"error: {o.ConfigFile} has no master key (security.masterKey)");
            return 1;
        }
        return verb switch
        {
            "status" => await Status(o, keyId),
            "export" => await Export(args, o, keyId),
            "verify" when words.Count > 1 => await Verify(args, words[1], o, keyId),
            _ => Wrong(),
        };

        static int Wrong()
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }
    }

    private static bool IsOptionValue(string[] args, string value)
    {
        var i = Array.IndexOf(args, value);
        return i > 0 && args[i - 1] is "--out" or "--passphrase-file" or "--note" or "--data-dir";
    }

    private static async Task<int> Status(RavalOptions o, string keyId)
    {
        Console.WriteLine($"master key: {keyId}");
        var (rows, error) = await Database(o, async c => (await c.QueryAsync<(DateTime CreatedAt, string Source, string? By, string? Machine, string? Note, DateTime? VerifiedAt)>("""
            select created_at, source, created_by_name, machine, note, verified_at from core.key_escrows where key_id = @keyId order by created_at desc, id desc limit 10
            """, new { keyId })).ToList());
        if (rows is null)
        {
            Console.WriteLine($"escrows: unknown (the database did not answer: {error})");
            return 0;
        }
        if (rows.Count == 0)
        {
            Console.WriteLine("escrows: none - a backup restored on other hardware does not open its stored secrets without one: run `raval key export`");
            return 1;
        }
        foreach (var e in rows)
            Console.WriteLine($"escrow {TehranClock.Format(e.CreatedAt, "yyyy-MM-dd HH:mm")} ({e.Source}{(e.By is null ? "" : ", " + e.By)}{(e.Machine is null ? "" : ", " + e.Machine)})"
                              + (e.Note is null ? "" : $" \"{e.Note}\"")
                              + (e.VerifiedAt is { } v ? $", tested {TehranClock.Format(v, "yyyy-MM-dd HH:mm")}" : ", not tested"));
        return 0;
    }

    private static async Task<int> Export(string[] args, RavalOptions o, string keyId)
    {
        var output = Path.GetFullPath(Cli.Option(args, "--out") is { Length: > 0 } f ? f : $"raval-master-key-{keyId}.json");
        if (File.Exists(output)) { Console.Error.WriteLine($"error: {output} exists; an escrow is never written over a file"); return 1; }
        var note = Cli.Option(args, "--note")?.Trim() is { Length: > 0 } n ? n : null;
        if (note is { Length: > MasterKeyEscrow.MaxNote }) { Console.Error.WriteLine($"error: the note may have at most {MasterKeyEscrow.MaxNote} characters"); return 2; }
        string passphrase;
        try
        {
            if (ReadPassphrase(args, confirm: true) is not { } given)
            {
                Console.Error.WriteLine("error: give the passphrase with --passphrase-file FILE (input is redirected)");
                return 2;
            }
            if (MasterKeyEscrow.PassphraseProblem(given) is { } problem) throw problem;
            passphrase = given;
        }
        catch (Exception e) when (e is KeyEscrowException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("error: " + e.Message);
            return 2;
        }
        var id = Uuid7.New();
        var machine = Environment.MachineName;
        var escrow = MasterKeyEscrow.Create(o.Security.MasterKey!, passphrase, id, "cli", note, machine, DateTime.UtcNow);
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        await using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
        await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            await writer.WriteAsync(MasterKeyEscrow.ToText(escrow) + Environment.NewLine);

        var by = Account();
        var (_, error) = await Database(o, async c =>
        {
            await using var tx = await c.BeginTransactionAsync();
            await c.ExecuteAsync("""
                insert into core.key_escrows (id, key_id, source, created_by_name, machine, note) values (@id, @keyId, 'cli', @by, @machine, @note)
                """, new { id, keyId, by, machine, note }, tx);
            await c.ExecuteAsync("""
                insert into core.audit_log (actor_name, action, object_type, object_id, details)
                values (@actor, 'system.key_exported', 'master_key', @keyId, @details::jsonb)
                """, new { actor = $"raval key export ({by})", keyId, details = JsonSerializer.Serialize(new { escrowId = id, source = "cli", note, machine }) }, tx);
            await tx.CommitAsync();
            return true;
        });
        Console.WriteLine(output);
        Console.WriteLine($"escrow of master key {keyId} written: keep the file and its passphrase apart from the backups, and test it with `raval key verify`");
        if (error is not null)
            Console.WriteLine($"warning: not recorded in the database ({error}): the health page warns until the file is tested there (Operations, «کلید اصلی») or with `raval key verify`");
        return 0;
    }

    private static async Task<int> Verify(string[] args, string path, RavalOptions o, string keyId)
    {
        OpenedEscrow escrow;
        try
        {
            var text = File.ReadAllText(Path.GetFullPath(path));
            if (ReadPassphrase(args, confirm: false) is not { } passphrase)
            {
                Console.Error.WriteLine("error: give the passphrase with --passphrase-file FILE (input is redirected)");
                return 2;
            }
            escrow = MasterKeyEscrow.Open(text, passphrase);
        }
        catch (Exception e) when (e is KeyEscrowException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: {path}: {e.Message}");
            return 1;
        }
        if (escrow.KeyId != keyId)
        {
            Console.WriteLine($"the file opens and holds master key {escrow.KeyId}, not this server's ({keyId}): it restores the backups written with that key");
            return 1;
        }
        var (_, error) = await Database(o, async c =>
        {
            await RecordTested(c, escrow, $"raval key verify ({Account()})");
            return true;
        });
        Console.WriteLine($"the file opens and holds this server's master key {keyId}");
        if (error is not null) Console.WriteLine($"warning: not recorded in the database ({error})");
        return 0;
    }

    /// <summary>An escrow opened with its passphrase: its row is marked tested (and added when its export was not recorded,
    /// as when the database did not answer or the restored database predates it), and the test is audited.</summary>
    public static async Task RecordTested(NpgsqlConnection c, OpenedEscrow e, string by)
    {
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("""
            insert into core.key_escrows (id, key_id, source, created_at, machine, note, verified_at, verified_by_name)
            values (@Id, @KeyId, @Source, coalesce(@CreatedUtc::timestamptz, now()), @Machine, @Note, now(), @by)
            on conflict (id) do update set verified_at = now(), verified_by_name = excluded.verified_by_name
              where core.key_escrows.key_id = excluded.key_id
            """, new { e.Id, e.KeyId, e.Source, e.CreatedUtc, e.Machine, e.Note, by }, tx);
        await c.ExecuteAsync("""
            insert into core.audit_log (actor_name, action, object_type, object_id, details)
            values (@by, 'system.key_escrow_verified', 'master_key', @KeyId, @details::jsonb)
            """, new { by, e.KeyId, details = JsonSerializer.Serialize(new { escrowId = e.Id, current = true }) }, tx);
        await tx.CommitAsync();
    }

    /// <summary>The passphrase: the first line of --passphrase-file, else asked without echo (twice with
    /// <paramref name="confirm"/>); null when it cannot be asked (input redirected).</summary>
    public static string? ReadPassphrase(string[] args, bool confirm)
    {
        if (Cli.Option(args, "--passphrase-file") is { Length: > 0 } file)
            return File.ReadLines(Path.GetFullPath(file)).FirstOrDefault() ?? "";
        if (Console.IsInputRedirected) return null;
        var first = Ask("passphrase: ");
        if (!confirm) return first;
        if (Ask("the passphrase again: ") != first) throw new KeyEscrowException("mismatch", "دو گذرواژه یکی نیستند.", "the two passphrases differ");
        return first;
    }

    private static string Ask(string prompt)
    {
        Console.Write(prompt);
        var sb = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(key.KeyChar)) sb.Append(key.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }

    private static string Account() => $"{Environment.UserDomainName}\\{Environment.UserName}";

    /// <summary>Runs <paramref name="work"/> on the application's database; the error when it does not answer (not
    /// installed yet, stopped, or a version without the escrow table).</summary>
    private static async Task<(T? Value, string? Error)> Database<T>(RavalOptions o, Func<NpgsqlConnection, Task<T>> work)
    {
        try
        {
            await using var c = new NpgsqlConnection(PgServer.ConnectionString(o.Db.Host, o.Db.Port, o.Db.Database, o.Db.Username, o.Db.Password, timeoutSeconds: 5));
            await c.OpenAsync();
            return (await work(c), null);
        }
        catch (Exception e) when (e is NpgsqlException or TimeoutException or System.Net.Sockets.SocketException) { return (default, e.Message); }
    }
}
