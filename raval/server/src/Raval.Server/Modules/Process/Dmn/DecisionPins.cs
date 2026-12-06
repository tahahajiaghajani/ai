using System.Text.Json.Nodes;
using Dapper;
using Npgsql;
using Raval.Core.Data;
using Raval.Core.Http;
using Raval.Core.Persian;
using Raval.Modules.Bpm.Model;

namespace Raval.Modules.Bpm.Dmn;

/// <summary>
/// The decision-table versions a process version decides with (bpm.process_decisions). Publishing a version pins, for
/// each table key its business rule tasks and DMN connectors name and each table a due time comes from (a step's or the
/// case's, <see cref="Keys"/>), the table of that key in the process's workspace at
/// its published version then (an edit of a table is a draft until the table is published, 0252); the engine reads only
/// the pinned version. A table edit therefore reaches the process versions published after the table was, never a
/// running case, and the pinned table versions cannot be removed. What a publish changes is said, never silent
/// (<see cref="Notes"/>).
/// </summary>
public static class DecisionPins
{
    /// <summary>A table a version decides with: its key, the table, its name, its published version and whether it has a
    /// draft that version leaves out.</summary>
    public sealed record Pin(string Key, Guid DecisionId, string Name, int Version, bool Draft = false);

    /// <summary>The tables of a workspace's keys now (key, id, name, published version, has a draft): what a publish takes.</summary>
    public const string TablesSql = """
        select key, id, name, version, draft is not null from bpm.decisions where workspace_id = @workspaceId and key = any(@keys) and deleted_at is null
        """;

    /// <summary>The pins of a process version (key, table, table version).</summary>
    public const string PinsSql = """
        select pd.decision_key, pd.decision_id, pd.decision_version from bpm.process_decisions pd
        join bpm.process_versions v on v.id = pd.version_id where v.process_id = @processId and v.version = @version
        """;

    /// <summary>The table a node decides with: a business rule task's decisionKey or a DMN connector's (null: none).</summary>
    public static string? KeyOf(FlowNode n)
    {
        var key = n.Type == NodeTypes.BusinessRuleTask ? n.Str("decisionKey")
            : n.Obj("connector") is { } c && c["type"] is JsonValue t && t.TryGetValue<string>(out var type) && type == "dmn"
                && c["decisionKey"] is JsonValue k && k.TryGetValue<string>(out var s) ? s : null;
        return string.IsNullOrWhiteSpace(key) ? null : key;
    }

    /// <summary>The table a due definition {decisionKey, …} takes its deadline from (null: none).</summary>
    public static string? DueKeyOf(JsonObject? due) =>
        due?["decisionKey"] is JsonValue k && k.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    /// <summary>The tables a node names: the one it decides with and the one its due time comes from.</summary>
    public static IEnumerable<string> KeysOf(FlowNode n)
    {
        if (KeyOf(n) is { } key) yield return key;
        if (DueKeyOf(n.Obj("due")) is { } due) yield return due;
    }

    /// <summary>The table keys a model decides with, each once: its steps' tables and due tables and the case's due table.</summary>
    public static List<string> Keys(ProcessModel model) =>
        model.Nodes.Values.SelectMany(KeysOf).Append(DueKeyOf(model.Config["due"] as JsonObject)).OfType<string>()
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>Pins the tables of a version being published (inside its transaction). Each table row is locked until the
    /// transaction ends: an edit or a delete running at the same time waits, then sees the pin.</summary>
    public static async Task<List<Pin>> Write(NpgsqlConnection c, NpgsqlTransaction tx, Guid versionId, Guid workspaceId, ProcessModel model, CancellationToken ct)
    {
        var pins = new List<Pin>();
        foreach (var key in Keys(model))
        {
            var d = await c.QueryFirstOrDefaultAsync<(Guid Id, string Name, int Version, bool Draft)>(tx.Cmd("""
                select id, name, version, draft is not null from bpm.decisions where workspace_id = @workspaceId and key = @key and deleted_at is null for share
                """, new { workspaceId, key }, ct));
            if (d.Id == Guid.Empty)
                throw new ApiException(422, "unknown_decision", $"جدول تصمیم «{key}» در فضای کاری این فرایند پیدا نشد.");
            await c.ExecuteAsync(tx.Cmd("""
                insert into bpm.process_decisions (version_id, decision_key, decision_id, decision_version) values (@versionId, @key, @id, @version)
                """, new { versionId, key, id = d.Id, version = d.Version }, ct));
            pins.Add(new Pin(key, d.Id, d.Name, d.Version, d.Draft));
        }
        return pins;
    }

    /// <summary>The pins of a process's version as key → (table, table version); empty without a version.</summary>
    public static async Task<Dictionary<string, (Guid DecisionId, int Version)>> Of(NpgsqlConnection c, NpgsqlTransaction? tx, Guid processId, int? version,
        CancellationToken ct)
    {
        if (version is null) return [];
        var args = new { processId, version };
        var rows = tx is null ? await c.QueryAsync<(string Key, Guid DecisionId, int Version)>(new CommandDefinition(PinsSql, args, cancellationToken: ct))
            : await c.QueryAsync<(string Key, Guid DecisionId, int Version)>(tx.Cmd(PinsSql, args, ct));
        return rows.ToDictionary(r => r.Key, r => (r.DecisionId, r.Version));
    }

    /// <summary>The tables a publish of <paramref name="model"/> in the workspace would take now (a lint's view of <see cref="Write"/>).</summary>
    public static async Task<List<Pin>> Tables(NpgsqlConnection c, Guid workspaceId, ProcessModel model, CancellationToken ct)
    {
        var keys = Keys(model);
        if (keys.Count == 0) return [];
        var rows = await c.QueryAsync<(string Key, Guid Id, string Name, int Version, bool Draft)>(
            new CommandDefinition(TablesSql, new { workspaceId, keys = keys.ToArray() }, cancellationToken: ct));
        return rows.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new Pin(r.Key, r.Id, r.Name, r.Version, r.Draft)).ToList();
    }

    /// <summary>
    /// What publishing <paramref name="model"/> does to the tables its cases decide with, as warnings on the first node
    /// that names each: a table taken at another version than the process's current version decides with, or another
    /// table under the key (<c>decision_changed</c>), and a table whose unpublished draft is left out — a publish takes
    /// only a published table version (<c>decision_draft</c>). The designer's lint shows them before, the publish after.
    /// </summary>
    /// <param name="now">the tables the publish takes (<see cref="Write"/>; <see cref="Tables"/> for a lint)</param>
    /// <param name="before">the pins of the process's current version (<see cref="Of"/>)</param>
    public static List<LintIssue> Notes(ProcessModel model, IEnumerable<Pin> now, IReadOnlyDictionary<string, (Guid DecisionId, int Version)> before)
    {
        var issues = new List<LintIssue>();
        foreach (var t in now)
        {
            var element = model.Nodes.Values.FirstOrDefault(n => KeysOf(n).Contains(t.Key, StringComparer.Ordinal))?.Id;
            if (before.TryGetValue(t.Key, out var was) && (was.DecisionId != t.DecisionId || was.Version != t.Version))
                issues.Add(LintIssue.Warning("decision_changed", was.DecisionId == t.DecisionId
                    ? $"با این انتشار، جدول تصمیم «{t.Name}» از نسخهٔ {Fa(was.Version)} به نسخهٔ {Fa(t.Version)} می‌رود."
                    : $"با این انتشار، کلید «{t.Key}» به جدول تصمیم دیگری می‌رسد: «{t.Name}»، نسخهٔ {Fa(t.Version)}.", element));
            if (t.Draft)
                issues.Add(LintIssue.Warning("decision_draft",
                    $"جدول تصمیم «{t.Name}» پیش‌نویس منتشرنشده دارد؛ این نسخهٔ فرایند با نسخهٔ منتشرشدهٔ {Fa(t.Version)} آن تصمیم می‌گیرد.", element));
        }
        return issues;
    }

    private static string Fa(int n) => PersianText.FormatNumber(n);
}
