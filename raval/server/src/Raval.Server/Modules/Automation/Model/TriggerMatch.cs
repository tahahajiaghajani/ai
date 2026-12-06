using System.Text.Json.Nodes;

namespace Raval.Modules.Automation.Model;

/// <summary>Whether a history row (forms.record_history: action + changes {field: {from, to}}) fires a trigger.</summary>
public static class TriggerMatch
{
    public static (string? From, string? To)? Change(JsonObject? changes, string key) =>
        changes?[key] is JsonObject ch ? (Js.Text(ch["from"]), Js.Text(ch["to"])) : null;

    /// <summary>A record is "created" when it is first submitted: created as submitted, or a draft submitted later
    /// (the draft's own "create" row does not count — <paramref name="wasDraft"/>).</summary>
    public static bool IsCreation(string action, bool wasDraft, string? recordStatus, JsonObject? changes) =>
        action == "create" ? !wasDraft && recordStatus != "draft" : Change(changes, "$status") is ("draft", var to) && to != "draft";

    public static bool Matches(TriggerDef t, string action, bool wasDraft, string? recordStatus, JsonObject? changes)
    {
        var creation = IsCreation(action, wasDraft, recordStatus, changes);
        switch (t.Type)
        {
            case TriggerTypes.Created:
                return creation;
            case TriggerTypes.Updated:
            {
                if (creation || action is not ("update" or "status")) return false;
                var keys = changes?.Select(x => x.Key).Where(k => k != "$status").ToList() ?? [];
                return keys.Count > 0 && (t.Fields.Count == 0 || keys.Any(t.Fields.Contains));
            }
            case TriggerTypes.Status:
            {
                if (creation || action is not ("update" or "status")) return false;
                if (Change(changes, t.StatusField) is not { } ch) return false;
                // a form workflow's transition from a stored value that is none of its statuses names the status it left
                // (the initial one: RecordStore writes it as fromStatus)
                var from = Js.Text(changes![t.StatusField]!["fromStatus"]) ?? ch.From;
                return (t.From.Count == 0 || t.From.Contains(from ?? "")) && (t.To.Count == 0 || t.To.Contains(ch.To ?? ""));
            }
            default:
                return false;
        }
    }
}
