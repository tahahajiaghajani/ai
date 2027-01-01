using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Npgsql;

namespace Raval.Core.Data;

/// <summary>
/// Applies the embedded Migrations/*.sql files in name order, each in its own transaction, under an advisory
/// lock (two processes never migrate at once). Applied files are recorded with their checksum; a shipped file
/// whose text changed is reported (never re-run): add a new file instead. The text is read with LF line endings,
/// whatever the checkout that built this program had, so a file is the same file on every platform.
/// </summary>
public static class Migrator
{
    private const long LockKey = 0x52_41_56_41_4C_01; // "RAVAL" + 1

    public sealed record Migration(string Name, string Sql, string Checksum)
    {
        /// <summary>The checksum of the same text with CRLF line endings: Windows builds made before raval/.gitattributes
        /// embedded the files as Git for Windows checked them out (core.autocrlf), and their installations recorded it.</summary>
        public string CrlfChecksum => Hash(Sql.Replace("\n", "\r\n"));

        /// <summary>Whether a recorded checksum is this text's (with either line ending).</summary>
        public bool Matches(string recorded) => recorded == Checksum || recorded == CrlfChecksum;
    }

    public static string Hash(string sql) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));

    public static IReadOnlyList<Migration> Embedded()
    {
        var asm = typeof(Migrator).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.") && n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .Select(n =>
            {
                using var s = asm.GetManifestResourceStream(n)!;
                using var r = new StreamReader(s, Encoding.UTF8);
                var sql = r.ReadToEnd().Replace("\r\n", "\n");
                var name = n[(n.IndexOf(".Migrations.", StringComparison.Ordinal) + ".Migrations.".Length)..];
                return new Migration(name, sql, Hash(sql));
            })
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The embedded migrations a database that has some applied has not had yet; null for a database with none
    /// applied (a new one).</summary>
    public static async Task<List<string>?> PendingAsync(NpgsqlDataSource ds, CancellationToken ct = default)
    {
        await using var c = await ds.OpenConnectionAsync(ct);
        if (!await c.ExecuteScalarAsync<bool>(new CommandDefinition("select to_regclass('core.migrations') is not null", cancellationToken: ct))) return null;
        var done = (await c.QueryAsync<string>(new CommandDefinition("select name from core.migrations", cancellationToken: ct))).ToHashSet();
        return done.Count == 0 ? null : [.. Embedded().Select(m => m.Name).Where(n => !done.Contains(n))];
    }

    /// <param name="wait">The longest wait for a lock (another process's migration, a table in use): past it the migration
    /// fails (55P03) and is tried again later. Null: as long as it takes. The web edition sets it: a process paused in the
    /// middle of a migration holds the lock until it runs again or its session is ended, which an open transaction left
    /// alone for a minute does.</param>
    public static async Task<List<string>> MigrateAsync(NpgsqlDataSource ds, Action<string>? log = null, CancellationToken ct = default, TimeSpan? wait = null)
    {
        var applied = new List<string>();
        await using var c = await ds.OpenConnectionAsync(ct);
        // a migration (an index on a large table) and the wait for another server's migration take as long as they take:
        // not the limits a server's connections start with (the session is reset when the connection returns to the pool)
        await c.ExecuteAsync(wait is { } w
            ? $"set statement_timeout = 0; set lock_timeout = {DbLimits.Milliseconds(w)}; set idle_in_transaction_session_timeout = 60000"
            : "set statement_timeout = 0; set lock_timeout = 0");
        await c.ExecuteAsync("select pg_advisory_lock(@k)", new { k = LockKey });
        try
        {
            await c.ExecuteAsync("""
                create schema if not exists core;
                create table if not exists core.migrations (
                  name text primary key, checksum text not null, applied_at timestamptz not null default now())
                """);
            var done = (await c.QueryAsync<(string Name, string Checksum)>("select name, checksum from core.migrations"))
                .ToDictionary(x => x.Name, x => x.Checksum);
            foreach (var m in Embedded())
            {
                if (done.TryGetValue(m.Name, out var sum))
                {
                    if (!m.Matches(sum)) log?.Invoke($"migration {m.Name} changed after it was applied (ignored; add a new file)");
                    continue;
                }
                await using var tx = await c.BeginTransactionAsync(ct);
                await c.ExecuteAsync(new CommandDefinition(m.Sql, transaction: tx, commandTimeout: 0, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition("insert into core.migrations(name, checksum) values (@n, @c)",
                    new { n = m.Name, c = m.Checksum }, tx, cancellationToken: ct));
                await tx.CommitAsync(ct);
                applied.Add(m.Name);
                log?.Invoke($"migration applied: {m.Name}");
            }
        }
        finally
        {
            await c.ExecuteAsync("select pg_advisory_unlock(@k)", new { k = LockKey });
            // behind a pooler the session outlives this connection: whoever gets it next must not find these settings
            if (wait is not null) await c.ExecuteAsync("reset statement_timeout; reset lock_timeout; reset idle_in_transaction_session_timeout");
        }
        // types created by migrations (vector, citext) must be known to pooled connections
        await c.ReloadTypesAsync(ct);
        return applied;
    }
}
