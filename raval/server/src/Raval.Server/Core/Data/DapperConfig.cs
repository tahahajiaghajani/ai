using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using NpgsqlTypes;

namespace Raval.Core.Data;

/// <summary>Dapper conventions: snake_case columns, jsonb ↔ JsonNode/JsonObject/JsonArray, UTC DateTime.</summary>
public static class DapperConfig
{
    private static int _done;

    public static void EnsureConfigured()
    {
        if (Interlocked.Exchange(ref _done, 1) == 1) return;
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        SqlMapper.AddTypeHandler(new JsonNodeHandler<JsonNode>());
        SqlMapper.AddTypeHandler(new JsonNodeHandler<JsonObject>());
        SqlMapper.AddTypeHandler(new JsonNodeHandler<JsonArray>());
        SqlMapper.AddTypeHandler(new JsonElementHandler());
    }

    private sealed class JsonNodeHandler<T> : SqlMapper.TypeHandler<T?> where T : JsonNode
    {
        public override void SetValue(IDbDataParameter parameter, T? value)
        {
            parameter.Value = value is null ? DBNull.Value : value.ToJsonString();
            if (parameter is NpgsqlParameter p) p.NpgsqlDbType = NpgsqlDbType.Jsonb;
        }

        public override T? Parse(object value) => value switch
        {
            string s => JsonNode.Parse(s) as T,
            JsonDocument d => JsonNode.Parse(d.RootElement.GetRawText()) as T,
            JsonElement e => JsonNode.Parse(e.GetRawText()) as T,
            _ => JsonNode.Parse(value.ToString() ?? "null") as T,
        };
    }

    private sealed class JsonElementHandler : SqlMapper.TypeHandler<JsonElement>
    {
        public override void SetValue(IDbDataParameter parameter, JsonElement value)
        {
            parameter.Value = value.GetRawText();
            if (parameter is NpgsqlParameter p) p.NpgsqlDbType = NpgsqlDbType.Jsonb;
        }

        public override JsonElement Parse(object value) => value switch
        {
            string s => JsonDocument.Parse(s).RootElement.Clone(),
            JsonElement e => e,
            _ => JsonDocument.Parse(value.ToString() ?? "null").RootElement.Clone(),
        };
    }
}

/// <summary>
/// Wraps a string so Dapper sends it as jsonb: <c>new { data = new Jsonb(json) }</c>. For SQL NULL pass
/// <c>new Jsonb(node)</c> with a null node, never a null <c>Jsonb</c> (<c>x is null ? null : new Jsonb(x)</c>):
/// Dapper throws on a null custom parameter ("Member … is an ICustomQueryParameter and cannot be null").
/// </summary>
public sealed class Jsonb : SqlMapper.ICustomQueryParameter
{
    private readonly string? _json;
    public Jsonb(string? json) => _json = json;
    public Jsonb(JsonNode? node) => _json = node?.ToJsonString();
    public static Jsonb From<T>(T value) => new(JsonSerializer.Serialize(value, Http.Json.Options));

    public void AddParameter(IDbCommand command, string name)
    {
        var p = new NpgsqlParameter(name, NpgsqlDbType.Jsonb) { Value = (object?)_json ?? DBNull.Value };
        command.Parameters.Add(p);
    }
}
