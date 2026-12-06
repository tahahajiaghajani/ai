using System.Text.Json;
using System.Text.Json.Nodes;
using Raval.Core.Conditions;

namespace Raval.Core.Access;

/// <summary>
/// A change of what a person is that rules read — groups or business roles joined or left, the unit they are placed in,
/// the units above theirs when a unit above it moves — measured on rules (a dynamic group's, an assignment's condition)
/// without knowing the person, the way <see cref="AccessService.CarriedBy"/> measures grants: a rule hands out or takes
/// away with the change what it answers differently with it than for someone who has nothing else the rule names (no
/// groups or roles, no unit or a unit it does not name; for a move, the same unit under other parents).
/// <see cref="MayFlip"/> looks at each comparison of the rule: one that reads only what the change touches is evaluated
/// on both sides of it; one that also reads something else of the person or the time (an attribute, the title,
/// env.now), compares the unit as a text (contains, ordering, dates) or uses an operator not known here counts as
/// answering differently. Like the rest of these measures, it errs on the large side.
/// <see cref="MayDiffer"/> compares two known people (a profile before and after a change, a rule before and after an
/// edit) at every moment the engine may evaluate the rule, not only at the moment of the change.
/// </summary>
public sealed class RuleChange
{
    /// <summary>One kind of change: the values it touches, values it leaves alone (the sides hold them fixed, whatever
    /// they are), a touched value that is a single text (a pattern may match a unit the rule does not name), and the
    /// sides to compare.</summary>
    private sealed record Part(string[] Touches, string[] Fixed, string? Single, (ConditionContext Without, ConditionContext With)[] Sides);

    // what comparisons read: the person's values (ConditionContext.Ref), and the org chart "inMyUnitTree" looks units up in
    private const string GroupsRef = "user.groups", RolesRef = "user.roles", UnitRef = "user.orgUnitId", PathRef = "user.orgUnitPath", TreeRef = "org.tree";

    /// <summary>Operators that answer from their operands alone (and the person's values they name), so that evaluating
    /// both sides tells. startsWith and endsWith read a list as its JSON text (its order decides); an operator added later
    /// is not known here.</summary>
    private static readonly HashSet<string> Measured =
    [
        "eq", "ne", "gt", "gte", "lt", "lte", "in", "nin", "contains", "ncontains", "empty", "notEmpty", "between",
        "isMe", "inMyGroups", "inMyUnit", "inMyUnitTree", "withinLastDays", "olderThanDays",
    ];

    /// <summary>Operators <see cref="MayDiffer"/> evaluates on both people as the engine would (it compares their own values,
    /// so the order of a list read as a text is theirs): of these only withinLastDays and olderThanDays read the time. An
    /// operator added later is not known here.</summary>
    private static readonly HashSet<string> Evaluated = [.. Measured, "startsWith", "endsWith"];

    /// <summary>Operators that take a single value for what it is (equal, present, the person's own unit) rather than as a
    /// text (contains, ordering, dates), which a value the rule does not name can match.</summary>
    private static readonly HashSet<string> ByIdentity = ["eq", "ne", "in", "nin", "empty", "notEmpty", "isMe", "inMyGroups", "inMyUnit", "inMyUnitTree"];

    private readonly Part[] _parts;

    private RuleChange(params Part[] parts) => _parts = parts;

    /// <summary>No change: no rule answers differently.</summary>
    public static RuleChange None { get; } = new();

    /// <summary>Groups joined or left (with the groups they are nested in: their members are members of those).</summary>
    public static RuleChange Groups(IEnumerable<Guid> groups)
    {
        Guid[] g = [.. groups.Distinct()];
        return g.Length == 0 ? None : new(new Part([GroupsRef], [], null, [(new ConditionContext(), new ConditionContext { Groups = g })]));
    }

    /// <summary>Business roles taken up or given up.</summary>
    public static RuleChange Roles(IEnumerable<Guid> roles)
    {
        Guid[] r = [.. roles.Distinct()];
        return r.Length == 0 ? None : new(new Part([RolesRef], [], null, [(new ConditionContext(), new ConditionContext { Roles = r })]));
    }

    /// <summary>Placed in <paramref name="unit"/> (<paramref name="path"/>: its ancestors from the root, the unit last)
    /// or taken out of it, against no unit and against a unit the rule does not name.</summary>
    public static RuleChange Placement(Guid unit, Guid[] path)
    {
        var other = Guid.NewGuid();
        var tree = new Dictionary<Guid, Guid[]> { [unit] = path, [other] = [other] };
        var placed = new ConditionContext { OrgUnitId = unit, OrgUnitPath = path, UnitPaths = tree };
        return new(new Part([UnitRef, PathRef, TreeRef], [], UnitRef,
        [
            (new ConditionContext { UnitPaths = tree }, placed),
            (new ConditionContext { OrgUnitId = other, OrgUnitPath = [other], UnitPaths = tree }, placed),
        ]));
    }

    /// <summary><paramref name="units"/> joined or left above the person's unit (a unit above it moves), which itself stays.</summary>
    public static RuleChange Ancestors(IEnumerable<Guid> units)
    {
        Guid[] a = [.. units.Distinct()];
        if (a.Length == 0) return None;
        var unit = Guid.NewGuid();
        Guid[] below = [unit], under = [.. a, unit];
        return new(new Part([PathRef, TreeRef], [UnitRef], null,
        [(
            new ConditionContext { OrgUnitId = unit, OrgUnitPath = below, UnitPaths = new Dictionary<Guid, Guid[]> { [unit] = below } },
            new ConditionContext { OrgUnitId = unit, OrgUnitPath = under, UnitPaths = new Dictionary<Guid, Guid[]> { [unit] = under } }
        )]));
    }

    /// <summary>How the access engine evaluates a rule: a dynamic group's each time it loads the person, with no network
    /// address (<see cref="PrincipalSet.RuleContext"/>); an assignment's condition on each request, with its address.</summary>
    public enum Use { DynamicGroup, Condition }

    /// <summary>A rule that holds for everyone (an assignment without a condition).</summary>
    public static JsonObject Always => new() { ["all"] = new JsonArray() };

    /// <summary>A rule that holds for no one (a dynamic group without a rule, an assignment that does not name the person).</summary>
    public static JsonObject Never => new() { ["not"] = Always };

    /// <summary>More comparisons of the time or the address than this in two rules count as answering differently.</summary>
    private const int MaxOpen = 10;

    /// <summary>Marks a comparison taken as a variable in a rule being measured (no rule can hold this name).</summary>
    private static readonly string OpenKey = "$open:" + Guid.NewGuid().ToString("N");

    /// <summary>
    /// Whether <paramref name="a"/> for the person of <paramref name="ca"/> and <paramref name="b"/> for the person of
    /// <paramref name="cb"/> may answer differently at one and the same moment, at any moment the engine evaluates them
    /// (<paramref name="use"/>), not only now: each comparison that reads the time (env.now, the date, the hour, the
    /// weekday, an age in days), for a condition also each one that reads the request's network address, and each one
    /// with an operator not known here may answer either way. Such a comparison answers alike on both sides when it is
    /// the same and reads nothing else that differs between the two people; two different ones are taken as independent
    /// (the measure errs on the large side). The rest is evaluated on each side, as the engine would.
    /// </summary>
    public static bool MayDiffer(JsonNode? a, ConditionContext ca, JsonNode? b, ConditionContext cb, Use use)
    {
        var open = new Opening(use);
        var ta = open.Template(a, ca, cb, "a", 0);
        var tb = open.Template(b, cb, ca, "b", 0);
        if (open.TooDeep || open.Keys.Count > MaxOpen) return true;
        for (var mask = 0; mask < 1 << open.Keys.Count; mask++)
            if (Evaluate(Fill(ta, mask), ca) != Evaluate(Fill(tb, mask), cb)) return true;
        return false;
    }

    /// <summary>Whether a dynamic group's <paramref name="rule"/> may take the person of <paramref name="c"/> (their
    /// <see cref="PrincipalSet.RuleContext"/>) in at some moment.</summary>
    public static bool MayHold(JsonNode? rule, ConditionContext c) => rule is not null && MayDiffer(rule, c, Never, c, Use.DynamicGroup);

    /// <summary>Whether a dynamic group's <paramref name="rule"/> takes the person of <paramref name="c"/> in at every
    /// moment (as <see cref="MayHold"/> measures, on the small side).</summary>
    public static bool MustHold(JsonNode? rule, ConditionContext c) => rule is not null && !MayDiffer(rule, c, Always, c, Use.DynamicGroup);

    /// <summary>The variables of the rules <see cref="MayDiffer"/> compares.</summary>
    private sealed class Opening(Use use)
    {
        public Dictionary<string, int> Keys { get; } = new(StringComparer.Ordinal);
        public bool TooDeep { get; private set; }

        /// <summary>The rule as <see cref="ConditionEvaluator.Evaluate"/> walks it, with each comparison that may answer
        /// either way at another moment in place of a variable (<see cref="OpenKey"/>, filled by <see cref="Fill"/>).</summary>
        public JsonNode? Template(JsonNode? c, ConditionContext self, ConditionContext other, string side, int depth)
        {
            if (c is not JsonObject o) return c?.DeepClone();
            if (depth > 64)
            {
                TooDeep = true;
                return null;
            }
            if (o["all"] is JsonArray all) return new JsonObject { ["all"] = new JsonArray([.. all.Select(x => Template(x, self, other, side, depth + 1))]) };
            if (o["any"] is JsonArray any) return new JsonObject { ["any"] = new JsonArray([.. any.Select(x => Template(x, self, other, side, depth + 1))]) };
            if (o.ContainsKey("not")) return new JsonObject { ["not"] = Template(o["not"], self, other, side, depth + 1) };
            var reads = Reads(o, out var op);
            var known = Evaluated.Contains(op);
            var time = !known || op is "withinLastDays" or "olderThanDays" || reads.Any(r => r.StartsWith("env.", StringComparison.Ordinal) && r != "env.ip");
            var network = use == Use.Condition && reads.Contains("env.ip");
            // one that answers the same whenever it is asked, or that cannot be evaluated at all (a broken rule: the
            // engine's evaluation fails when it reaches it, so it stays as it is)
            if (!(time || network) || Fails(o, self)) return o.DeepClone();
            var key = o.ToJsonString() + (Alike(reads, known, self, other) ? "" : "\u0001" + side);
            if (!Keys.TryGetValue(key, out var n)) Keys[key] = n = Keys.Count;
            return new JsonObject { [OpenKey] = n };
        }

        /// <summary>Whether the comparison reads the same of both people (the time and the address being the same).</summary>
        private static bool Alike(HashSet<string> reads, bool known, ConditionContext self, ConditionContext other)
        {
            if (ReferenceEquals(self, other)) return true;
            if (!known) return false; // it may read anything of the person
            foreach (var r in reads)
            {
                if (r.StartsWith("env.", StringComparison.Ordinal)) continue;
                if (r == TreeRef ? !ReferenceEquals(self.UnitPaths, other.UnitPaths) : !JsonNode.DeepEquals(self.Ref(r), other.Ref(r))) return false;
            }
            return true;
        }

        private static bool Fails(JsonObject comparison, ConditionContext c)
        {
            try
            {
                ConditionEvaluator.Evaluate(comparison, _ => null, c);
                return false;
            }
            catch { return true; }
        }
    }

    /// <summary>The template with its variables set by the bits of <paramref name="mask"/>.</summary>
    private static JsonNode? Fill(JsonNode? t, int mask) => t switch
    {
        JsonObject o when o.Count == 1 && o[OpenKey] is JsonValue v => ((mask >> v.GetValue<int>()) & 1) == 1 ? Always : Never,
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, Fill(p.Value, mask)))),
        JsonArray a => new JsonArray([.. a.Select(x => Fill(x, mask))]),
        _ => t?.DeepClone(),
    };

    /// <summary>This change and <paramref name="other"/> together.</summary>
    public RuleChange And(RuleChange other) =>
        other._parts.Length == 0 ? this : _parts.Length == 0 ? other : new([.. _parts, .. other._parts]);

    /// <summary>Whether <paramref name="rule"/> may answer differently for someone because of the change.</summary>
    public bool MayFlip(JsonNode? rule) => _parts.Length > 0 && Comparisons(rule, 0).Any(c => _parts.Any(p => MayFlip(p, c)));

    /// <summary>The comparisons of a rule as <see cref="ConditionEvaluator.Evaluate"/> walks it (null: one nested too
    /// deep to look into, which counts). Null and anything but an object answer the same whatever the person is.</summary>
    private static IEnumerable<JsonObject?> Comparisons(JsonNode? c, int depth)
    {
        if (c is not JsonObject o) yield break;
        if (depth > 64) { yield return null; yield break; }
        IEnumerable<JsonNode?>? inner = o["all"] is JsonArray all ? all : o["any"] is JsonArray any ? any : o.ContainsKey("not") ? [o["not"]] : null;
        if (inner is null) { yield return o; yield break; }
        foreach (var x in inner)
            foreach (var leaf in Comparisons(x, depth + 1)) yield return leaf;
    }

    private static bool MayFlip(Part part, JsonObject? comparison)
    {
        if (comparison is null) return true;
        var reads = Reads(comparison, out var op);
        if (!reads.Overlaps(part.Touches)) return false;
        if (!Measured.Contains(op) || reads.Any(r => !part.Touches.Contains(r) && !part.Fixed.Contains(r))) return true;
        if (part.Single is { } single && Text(comparison["field"]) == single && !ByIdentity.Contains(op)) return true;
        foreach (var (without, with) in part.Sides)
            if (Evaluate(comparison, without) != Evaluate(comparison, with)) return true;
        return false;
    }

    /// <summary>What a comparison reads of the person, the time and the org chart (a field that is not one of the
    /// person's or the environment's values is a row's, which rules on people do not have: null).</summary>
    private static HashSet<string> Reads(JsonObject comparison, out string op)
    {
        var reads = new HashSet<string>();
        op = Text(comparison["op"]) ?? "eq";
        if (Text(comparison["field"]) is { } field && Contextual(field)) reads.Add(field);
        if (Text(comparison["ref"]) is { } r && Contextual(r)) reads.Add(r);
        switch (op)
        {
            case "isMe": reads.Add("user.id"); break;
            case "inMyGroups": reads.Add(GroupsRef); break;
            case "inMyUnit": reads.Add(UnitRef); break;
            case "inMyUnitTree": reads.Add(UnitRef); reads.Add(TreeRef); break;
        }
        return reads;
    }

    private static bool Contextual(string name) => name.StartsWith("user.", StringComparison.Ordinal) || name.StartsWith("env.", StringComparison.Ordinal);

    private static string? Text(JsonNode? n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool Evaluate(JsonNode? rule, ConditionContext c)
    {
        try { return ConditionEvaluator.Evaluate(rule, _ => null, c); }
        catch { return false; } // a broken rule matches nobody (as the access engine reads it)
    }
}
