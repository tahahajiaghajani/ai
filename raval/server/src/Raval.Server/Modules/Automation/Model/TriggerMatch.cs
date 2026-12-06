using System.Text.Json.Nodes;
using Raval.Modules.Forms.Services;
using Raval.Modules.Forms.Validation;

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

    /// <summary>A change of a record that exists: an edit, a change of its status, or a move to the current version of its
    /// form («upgrade», RecordStore.Upgrade — a move with an edit of the person's own is an «update»).</summary>
    public static bool IsChange(string action) => action is "update" or "status" or "upgrade";

    /// <summary>
    /// The fields a history row tells changed, as the triggers read it: not the status (<see cref="TriggerTypes.Status"/>
    /// watches it) nor the form version a record moved to (<see cref="RecordStore.VersionKey"/>: no value of the record);
    /// of a move with no edit of its own («upgrade»), only the fields it gave a value — a value it dropped belongs to no
    /// field of the current version (the record's history keeps it).
    /// </summary>
    public static List<string> ChangedFields(string action, JsonObject? changes) =>
        changes?.Where(x => x.Key is not ("$status" or RecordStore.VersionKey)
                            && (action != "upgrade" || !FormValidator.Empty((x.Value as JsonObject)?["to"])))
            .Select(x => x.Key).ToList() ?? [];

    public static bool Matches(TriggerDef t, string action, bool wasDraft, string? recordStatus, JsonObject? changes)
    {
        var creation = IsCreation(action, wasDraft, recordStatus, changes);
        switch (t.Type)
        {
            case TriggerTypes.Created:
                return creation;
            case TriggerTypes.Updated:
            {
                if (creation || !IsChange(action)) return false;
                var keys = ChangedFields(action, changes);
                return keys.Count > 0 && (t.Fields.Count == 0 || keys.Any(t.Fields.Contains));
            }
            case TriggerTypes.Status:
            {
                if (creation || !IsChange(action)) return false;
                if (Change(changes, t.StatusField) is not { } ch) return false;
                // a value a move dropped is no change of the field's status
                if (action == "upgrade" && !ChangedFields(action, changes).Contains(t.StatusField)) return false;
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
