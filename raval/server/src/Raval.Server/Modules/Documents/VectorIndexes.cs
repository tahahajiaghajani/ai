using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using Raval.Core.Data;

namespace Raval.Modules.Documents;

/// <summary>
/// HNSW indexes of docs.chunks, one per embedding model, created when a model is first used:
/// <c>create index … using hnsw ((embedding::vector(N)) vector_cosine_ops) where embed_model = '…'</c>. Chunks keep
/// their model name, so a new model gets its own index while the old one is re-embedded (and dropped when empty).
/// Queries must use the same cast expression and model predicate to use the index.
/// </summary>
public sealed class VectorIndexes(Db db, ILogger<VectorIndexes> log)
{
    private readonly ConcurrentDictionary<string, bool> _ready = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool? _iterative;

    public static string Name(string model, int dims) =>
        "chunks_hnsw_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(model + ":" + dims)))[..16].ToLowerInvariant();

    /// <summary>The model name as an SQL literal (DDL and partial-index predicates cannot take parameters).</summary>
    public static string Literal(string model) => "'" + model.Replace("'", "''") + "'";

    /// <summary>The indexed expression for a dimension: <c>(c.embedding::vector(N))</c>.</summary>
    public static string Expr(string alias, int dims) => $"({alias}.embedding::vector({dims.ToString(CultureInfo.InvariantCulture)}))";

    /// <summary>Vector text for a cast (<c>'[0.1,0.2]'::vector</c>).</summary>
    public static string ToText(float[] v)
    {
        var sb = new StringBuilder(v.Length * 10).Append('[');
        for (var i = 0; i < v.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(float.IsFinite(v[i]) ? v[i].ToString("R", CultureInfo.InvariantCulture) : "0");
        }
        return sb.Append(']').ToString();
    }

    public async Task Ensure(string model, int dims, CancellationToken ct = default)
    {
        var name = Name(model, dims);
        if (_ready.ContainsKey(name)) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_ready.ContainsKey(name)) return;
            // building the index takes as long as the chunks need, and waits for the transactions open on them
            using var unlimited = DbLimits.For(DbPath.Maintenance);
            await using var c = await db.OpenAsync(ct);
            var valid = await c.ExecuteScalarAsync<bool?>(new CommandDefinition("""
                select i.indisvalid from pg_class x join pg_index i on i.indexrelid = x.oid join pg_namespace n on n.oid = x.relnamespace
                where n.nspname = 'docs' and x.relname = @name
                """, new { name }, cancellationToken: ct));
            if (valid == false)
            {
                // a concurrent build that was interrupted leaves an invalid index behind
                await c.ExecuteAsync(new CommandDefinition($"drop index concurrently if exists docs.{name}", commandTimeout: 0, cancellationToken: ct));
                valid = null;
            }
            if (valid is null)
            {
                log.LogInformation("creating vector index {Index} for embedding model {Model} ({Dims} dimensions)", name, model, dims);
                await c.ExecuteAsync(new CommandDefinition(
                    $"create index concurrently if not exists {name} on docs.chunks using hnsw ({Expr("chunks", dims).Replace("chunks.", "")} vector_cosine_ops) where embed_model = {Literal(model)}",
                    commandTimeout: 0, cancellationToken: ct));
            }
            await c.ExecuteAsync(new CommandDefinition(
                "insert into docs.vector_indexes (name, model, dims) values (@name, @model, @dims) on conflict (name) do nothing",
                new { name, model, dims }, cancellationToken: ct));
            _ready[name] = true;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Has the model been used for chunks (its index exists)? Searches skip the vector leg otherwise.</summary>
    public async Task<bool> Exists(string model, int dims, CancellationToken ct = default)
    {
        var name = Name(model, dims);
        if (_ready.ContainsKey(name)) return true;
        var ok = await db.Scalar<bool>("select exists(select 1 from docs.vector_indexes where name = @name)", new { name }, ct);
        if (ok) _ready[name] = true;
        return ok;
    }

    /// <summary>Drops indexes of models that no chunk uses any more (after a model change and re-embedding).</summary>
    public async Task DropUnused(string? activeModel, CancellationToken ct = default)
    {
        var rows = (await db.Query<(string Name, string Model)>("select name, model from docs.vector_indexes", ct: ct)).ToList();
        foreach (var (name, model) in rows)
        {
            if (model == activeModel) continue;
            if (await db.Scalar<bool>("select exists(select 1 from docs.chunks where embed_model = @model)", new { model }, ct)) continue;
            using var unlimited = DbLimits.For(DbPath.Maintenance);
            await using var c = await db.OpenAsync(ct);
            await c.ExecuteAsync(new CommandDefinition($"drop index concurrently if exists docs.{name}", commandTimeout: 0, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition("delete from docs.vector_indexes where name = @name", new { name }, cancellationToken: ct));
            _ready.TryRemove(name, out _);
            log.LogInformation("dropped vector index {Index} of the old embedding model {Model}", name, model);
        }
    }

    /// <summary>pgvector ≥ 0.8 has iterative index scans (filters keep their recall); older versions get a larger ef_search.</summary>
    public async Task<bool> IterativeScan(CancellationToken ct = default)
    {
        if (_iterative is { } known) return known;
        var v = await db.Scalar<string>("select extversion from pg_extension where extname = 'vector'", ct: ct);
        var ok = false;
        if (v is not null)
        {
            var parts = v.Split('.');
            ok = parts.Length >= 2 && int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor) && (major > 0 || minor >= 8);
        }
        _iterative = ok;
        return ok;
    }
}
