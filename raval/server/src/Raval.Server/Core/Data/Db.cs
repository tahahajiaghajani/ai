using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.App;
using Raval.Core.Resources;

namespace Raval.Core.Data;

/// <summary>
/// The database: one pooled NpgsqlDataSource for the process. Use <see cref="Tx{T}"/> for writes that must be
/// atomic and Dapper extension methods on the opened connection for queries (snake_case columns map to
/// PascalCase properties; jsonb maps to JsonNode, see DapperConfig).
/// </summary>
public sealed class Db : IAsyncDisposable
{
    public NpgsqlDataSource Source { get; }
    public string ConnectionString { get; }

    public Db(RavalOptions options, HardwareProfile profile)
    {
        DapperConfig.EnsureConfigured();
        ConnectionString = BuildConnectionString(options, profile.DbPoolSize);
        var b = new NpgsqlDataSourceBuilder(ConnectionString);
        b.EnableDynamicJson();
        Source = b.Build();
    }

    /// <summary>For tests and tools that have a connection string already.</summary>
    public Db(string connectionString)
    {
        DapperConfig.EnsureConfigured();
        ConnectionString = connectionString;
        var b = new NpgsqlDataSourceBuilder(connectionString);
        b.EnableDynamicJson();
        Source = b.Build();
    }

    public static string BuildConnectionString(RavalOptions o, int poolSize)
    {
        var cs = new NpgsqlConnectionStringBuilder
        {
            Host = o.Db.Host,
            Port = o.Db.Port,
            Database = o.Db.Database,
            Username = o.Db.Username,
            Password = o.Db.Password,
            MaxPoolSize = o.Db.MaxPoolSize > 0 ? o.Db.MaxPoolSize : Math.Max(poolSize, 10),
            MinPoolSize = 2,
            Timeout = 15,
            CommandTimeout = 60,
            ApplicationName = "raval",
            Multiplexing = false,
            KeepAlive = 30,
            ConnectionIdleLifetime = 120,
            NoResetOnClose = false,
        };
        return cs.ConnectionString;
    }

    public async Task<NpgsqlConnection> OpenAsync(CancellationToken ct = default) => await Source.OpenConnectionAsync(ct);

    /// <summary>Runs <paramref name="work"/> in a READ COMMITTED transaction and commits it.</summary>
    public async Task<T> Tx<T>(Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken ct = default,
        IsolationLevel isolation = IsolationLevel.ReadCommitted)
    {
        await using var c = await OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(isolation, ct);
        var result = await work(c, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    public Task Tx(Func<NpgsqlConnection, NpgsqlTransaction, Task> work, CancellationToken ct = default) =>
        Tx<bool>(async (c, t) => { await work(c, t); return true; }, ct);

    public async Task<IEnumerable<T>> Query<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await c.QueryAsync<T>(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    public async Task<T?> One<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await c.QueryFirstOrDefaultAsync<T>(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    public async Task<T?> Scalar<T>(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await c.ExecuteScalarAsync<T>(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    public async Task<int> Exec(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition(sql, args, cancellationToken: ct));
    }

    /// <summary>Rows as JSON objects with camelCase keys; jsonb columns are parsed (for API responses of ad-hoc queries).</summary>
    public async Task<List<JsonObject>> Rows(string sql, object? args = null, CancellationToken ct = default)
    {
        await using var c = await OpenAsync(ct);
        await using var r = (System.Data.Common.DbDataReader)await c.ExecuteReaderAsync(new CommandDefinition(sql, args, cancellationToken: ct));
        var list = new List<JsonObject>();
        var names = Enumerable.Range(0, r.FieldCount).Select(i => Http.SnakeToCamel.Instance.ConvertName(r.GetName(i))).ToArray();
        var types = Enumerable.Range(0, r.FieldCount).Select(i => r.GetDataTypeName(i)).ToArray();
        while (await r.ReadAsync(ct))
        {
            var o = new JsonObject();
            for (var i = 0; i < r.FieldCount; i++)
            {
                if (await r.IsDBNullAsync(i, ct)) { o[names[i]] = null; continue; }
                o[names[i]] = types[i] is "jsonb" or "json"
                    ? JsonNode.Parse(r.GetString(i))
                    : JsonSerializer.SerializeToNode(r.GetValue(i), Http.Json.Options);
            }
            list.Add(o);
        }
        return list;
    }

    public async Task<JsonObject?> Row(string sql, object? args = null, CancellationToken ct = default) =>
        (await Rows(sql, args, ct)).FirstOrDefault();

    public ValueTask DisposeAsync() => Source.DisposeAsync();
}

public static class DbExtensions
{
    /// <summary>Dapper CommandDefinition bound to a transaction.</summary>
    public static CommandDefinition Cmd(this NpgsqlTransaction tx, string sql, object? args = null, CancellationToken ct = default) =>
        new(sql, args, tx, cancellationToken: ct);
}
