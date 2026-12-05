using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Dmn;

/// <summary>
/// The decision-table versions a process version decides with (bpm.process_decisions). Publishing a version pins, for
/// each table key its business rule tasks and DMN connectors name, the table of that key in the process's workspace at
/// its version then; the engine reads only the pinned version. Editing a table therefore reaches the versions published
/// after the edit, never a running case, and the pinned table versions cannot be removed.
/// </summary>
public static class DecisionPins
{
    public sealed record Pin(string Key, Guid DecisionId, string Name, int Version);

    /// <summary>The table a node decides with: a business rule task's decisionKey or a DMN connector's (null: none).</summary>
    public static string? KeyOf(FlowNode n)
    {
        var key = n.Type == NodeTypes.BusinessRuleTask ? n.Str("decisionKey")
            : n.Obj("connector") is { } c && c["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "dmn"
                && c["decisionKey"] is JsonValue k && k.TryGetValue<string>(out var s) ? s : null;
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }

    /// <summary>The table keys a model decides with, each once.</summary>
    public static List<string> Keys(ProcessModel model) =>
        model.Nodes.Values.Select(KeyOf).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>Pins the tables of a version being published (inside its transaction). Each table row is locked until the
    /// transaction ends: an edit or a delete running at the same time waits, then sees the pin.</summary>
    public static async Task<List<Pin>> Write(NpgsqlConnection c, NpgsqlTransaction tx, Guid versionId, Guid workspaceId, ProcessModel model, CancellationToken ct)
    {
        var pins = new List<Pin>();
        foreach (var key in Keys(model))
        {
            var d = await c.QueryFirstOrDefaultAsync<(Guid Id, string Name, int Version)>(tx.Cmd("""
                select id, name, version from bpm.decisions where workspace_id = @workspaceId and key = @key and deleted_at is null for share
                """, new { workspaceId, key }, ct));
            if (d.Id == Guid.Empty)
                throw new ApiException(422, "unknown_decision", $"جدول تصمیم «{key}» در فضای کاری این فرایند پیدا نشد.");
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.process_decisions (version_id, decision_key, decision_id, decision_version) values (@versionId, @key, @id, @version)
                """, new { versionId, key, id = d.Id, version = d.Version }, ct));
            pins.Add(new Pin(key, d.Id, d.Name, d.Version));
        }
        return pins;
    }
}
