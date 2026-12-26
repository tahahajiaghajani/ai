using System.Text.Json.Nodes;
using Raval.Core.Access;
using Raval.Core.Auth;
using Raval.Core.Conditions;
using Raval.Core.Data;
using Raval.Modules.Automation.Model;
using Raval.Modules.Forms.Model;

namespace Raval.Modules.Automation.Services;

/// <summary>
/// A rule's condition is the builder's condition JSON AND its RQL text (docs/spec/WORK.md §B and §C: "automation
/// conditions accept RQL"). The text is parsed when the rule is saved, as its author — a field hidden from them or,
/// without ViewSensitive, a sensitive one may not be named; errors are Persian, with their positions — and compiled
/// again at every run (and every schedule), so relative dates (-7d, today(), startOfMonth()) stay relative. At a run
/// any field may be named: fields the run's identity may not read count as false, as in the condition JSON.
/// </summary>
public sealed class RuleConditions(Db db, AccessService access)
{
    private static readonly IReadOnlySet<string> NoneHidden = new HashSet<string>();

    /// <summary>The text as its author writes it: the fields they may filter on, people and groups resolved by name.</summary>
    public Task<RqlResult> Parse(UserContext author, string text, ParsedSchema? schema, bool canSensitive, IReadOnlyDictionary<string, string> fieldAccess,
        CancellationToken ct)
    {
        var hidden = fieldAccess.Where(x => x.Value == "hidden").Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        return Rql.ParseResolved(db, access, author, text, FormsBridge.RqlFields(schema, canSensitive, hidden), DateTime.UtcNow, ct);
    }

    /// <summary>The condition a run applies now (null: none), or why the rule's text no longer compiles (Persian).</summary>
    public async Task<(JsonNode? Condition, string? Error)> Effective(RuleRow rule, UserContext who, ParsedSchema? current, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(rule.ConditionText)) return (rule.Condition, null);
        var r = await Rql.ParseResolved(db, access, who, rule.ConditionText, FormsBridge.RqlFields(current, canSensitive: true, NoneHidden), DateTime.UtcNow, ct);
        if (!r.Ok) return (null, $"متن شرط قاعده دیگر درست نیست ({r.Errors[0].Message})؛ قاعده کاری انجام نداد. شرط قاعده را اصلاح کنید.");
        return (And(rule.Condition, r.Condition), null);
    }

    public static JsonNode? And(JsonNode? a, JsonNode? b)
    {
        if (a is null || Condition.IsEmpty(a)) return b?.DeepClone();
        if (b is null || Condition.IsEmpty(b)) return a.DeepClone();
        return new JsonObject { ["all"] = new JsonArray(a.DeepClone(), b.DeepClone()) };
    }

    /// <summary>A problem of the rule itself, shown in the rules list until the rule is saved again (written once, not at every run).</summary>
    public Task Flag(Guid ruleId, string error, CancellationToken ct) =>
        db.Exec("update auto.rules set last_error = @error, last_error_at = now() where id = @ruleId and last_error is distinct from @error",
            new { ruleId, error }, ct);
}
