using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Conditions;
using Raval.Core.Expressions;
using Raval.Core.Http;
using Raval.Core.Persian;

namespace Raval.Modules.Process.Dmn;

/// <summary>A DMN decision table (stored as JSON in bpm.decisions.definition).</summary>
public sealed class DecisionDefinition
{
    /// <summary>UNIQUE | FIRST | PRIORITY | ANY | COLLECT | RULE ORDER | OUTPUT ORDER (short forms U F P A C R O accepted).</summary>
    public string HitPolicy { get; set; } = "UNIQUE";
    /// <summary>COLLECT only: SUM | MIN | MAX | COUNT.</summary>
    public string? Aggregation { get; set; }
    public List<DecisionInput> Inputs { get; set; } = [];
    public List<DecisionOutput> Outputs { get; set; } = [];
    public List<DecisionRule> Rules { get; set; } = [];

    public static DecisionDefinition From(JsonNode? node) => node?.Deserialize<DecisionDefinition>(Model.ProcessModel.JsonOptions) ?? new DecisionDefinition();
    public JsonNode ToJson() => JsonSerializer.SerializeToNode(this, Model.ProcessModel.JsonOptions)!;
}

public sealed class DecisionInput
{
    public string Id { get; set; } = "";
    public string? Label { get; set; }
    /// <summary>A variable name, a dotted path (customer.grade) or a JavaScript expression.</summary>
    public string Expression { get; set; } = "";
    /// <summary>string | number | boolean | date (documentation for the editor; tests decide comparisons).</summary>
    public string? Type { get; set; }
}

public sealed class DecisionOutput
{
    public string Id { get; set; } = "";
    public string? Label { get; set; }
    public string Name { get; set; } = "";
    public string? Type { get; set; }
    /// <summary>Allowed values in priority order (PRIORITY and OUTPUT ORDER use it).</summary>
    public List<string>? Values { get; set; }
}

public sealed class DecisionRule
{
    public string? Id { get; set; }
    /// <summary>One unary test per input: -, &lt; 1000, [1..5], "a","b", not("x") …</summary>
    public List<string> Inputs { get; set; } = [];
    /// <summary>One entry per output: a literal ("text", 12, true) or an expression.</summary>
    public List<string> Outputs { get; set; } = [];
    public string? Annotation { get; set; }
}

public sealed record DecisionResult(JsonNode? Value, IReadOnlyList<int> MatchedRules, IReadOnlyList<JsonObject> Outputs, string HitPolicy);

public sealed class DecisionException(string message) : ApiException(422, "decision", message);

/// <summary>
/// FEEL-like unary tests of decision table cells, translated to the shared condition language (so text is
/// compared the Persian way — normalised letters and digits — exactly like list filters and gateway conditions).
/// <c>-</c> any · <c>&lt; 1000</c> · <c>&gt;= 5</c> · <c>!= "x"</c> · <c>[1..5]</c> <c>(1..5)</c> <c>]1..5]</c> ranges ·
/// <c>"a","b"</c> lists · <c>not("a","b")</c> · literals: "text", 12.5, 5_000_000, true, false, null, date("2026-03-21") ·
/// bare words are text.
/// </summary>
public static partial class UnaryTests
{
    public const string Field = "__input";

    /// <summary>The test as a condition over <see cref="Field"/>; null = matches anything.</summary>
    public static JsonNode? ToCondition(string? test)
    {
        var t = (test ?? "").Trim();
        if (t.Length == 0 || t == "-") return null;
        if (t.StartsWith("not(", StringComparison.OrdinalIgnoreCase) && t.EndsWith(')'))
        {
            var inner = ToCondition(t[4..^1]);
            return inner is null ? new JsonObject { ["not"] = new JsonObject { ["all"] = new JsonArray() } } : new JsonObject { ["not"] = inner };
        }
        var parts = SplitTopLevel(t);
        if (parts.Count > 1)
        {
            var conds = parts.Select(Single).ToList();
            // a plain list of literals → one "in" condition
            if (conds.All(c => c is JsonObject o && (string?)o["op"] == "eq"))
                return new JsonObject { ["field"] = Field, ["op"] = "in", ["value"] = new JsonArray(conds.Select(c => c!["value"]?.DeepClone()).ToArray()) };
            return new JsonObject { ["any"] = new JsonArray(conds.Select(c => c ?? new JsonObject { ["all"] = new JsonArray() }).ToArray<JsonNode?>()) };
        }
        return Single(parts[0]);
    }

    private static JsonNode? Single(string part)
    {
        var p = part.Trim();
        if (p.Length == 0 || p == "-") return null;
        var range = RangePattern().Match(p);
        if (range.Success)
        {
            var lo = Literal(range.Groups["lo"].Value);
            var hi = Literal(range.Groups["hi"].Value);
            var loIncl = range.Groups["l"].Value == "[";
            var hiIncl = range.Groups["r"].Value == "]";
            if (loIncl && hiIncl)
                return new JsonObject { ["field"] = Field, ["op"] = "between", ["value"] = new JsonArray(lo, hi) };
            return new JsonObject
            {
                ["all"] = new JsonArray(
                    new JsonObject { ["field"] = Field, ["op"] = loIncl ? "gte" : "gt", ["value"] = lo },
                    new JsonObject { ["field"] = Field, ["op"] = hiIncl ? "lte" : "lt", ["value"] = hi }),
            };
        }
        var cmp = ComparisonPattern().Match(p);
        if (cmp.Success)
        {
            var op = cmp.Groups["op"].Value switch { "<" => "lt", "<=" => "lte", ">" => "gt", ">=" => "gte", "!=" => "ne", _ => "eq" };
            return new JsonObject { ["field"] = Field, ["op"] = op, ["value"] = Literal(cmp.Groups["v"].Value) };
        }
        return new JsonObject { ["field"] = Field, ["op"] = "eq", ["value"] = Literal(p) };
    }

    public static bool Matches(string? test, JsonNode? input) =>
        ToCondition(test) is not { } c || ConditionEvaluator.Evaluate(c, f => f == Field ? input : null, Empty);

    private static readonly ConditionContext Empty = new();

    /// <summary>A literal of a cell: "text", numbers (Persian digits, 5_000_000), true/false/null, date("…"); bare words are text.</summary>
    public static JsonNode? Literal(string text)
    {
        var s = text.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return JsonValue.Create(s[1..^1].Replace("\\\"", "\""));
        if (s.Length >= 2 && s[0] == '«' && s[^1] == '»') return JsonValue.Create(s[1..^1]);
        if (s is "true" or "درست") return JsonValue.Create(true);
        if (s is "false" or "نادرست") return JsonValue.Create(false);
        if (s is "null" or "تهی") return null;
        var date = DatePattern().Match(s);
        if (date.Success) return JsonValue.Create(date.Groups["v"].Value);
        if (Number(s) is { } n) return n;
        return JsonValue.Create(s);
    }

    public static JsonNode? Number(string s)
    {
        var latin = PersianText.ToLatinDigits(s).Replace("_", "").Replace("٬", "").Replace("٫", ".");
        if (!NumberPattern().IsMatch(latin)) return null;
        if (long.TryParse(latin, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var l)) return JsonValue.Create(l);
        return decimal.TryParse(latin, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? JsonValue.Create(d) : null;
    }

    /// <summary>Splits on commas outside quotes, brackets and parentheses.</summary>
    public static List<string> SplitTopLevel(string s)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        var depth = 0;
        var quoted = false;
        foreach (var ch in s)
        {
            if (ch == '"') quoted = !quoted;
            else if (!quoted && ch is '(' or '[') depth++;
            else if (!quoted && ch is ')' or ']' && depth > 0) depth--;
            if ((ch == ',' || ch == '،') && !quoted && depth == 0)
            {
                parts.Add(sb.ToString());
                sb.Clear();
                continue;
            }
            sb.Append(ch);
        }
        parts.Add(sb.ToString());
        return parts.Select(p => p.Trim()).Where(p => p.Length > 0).DefaultIfEmpty("").ToList();
    }

    /// <summary>Syntax problems of a test (null = fine).</summary>
    public static string? Problem(string? test)
    {
        var t = (test ?? "").Trim();
        if (t.Count(c => c == '"') % 2 != 0) return $"گیومه‌های «{t}» بسته نشده است.";
        if (t.StartsWith("not(", StringComparison.OrdinalIgnoreCase) && t.EndsWith(')')) t = t[4..^1];
        foreach (var part in SplitTopLevel(t))
        {
            if (RangePattern().IsMatch(part)) continue;
            if (part.Contains("..")) return $"بازهٔ «{part}» درست نیست (نمونه: [1..5]).";
            if (part.Count(c => c is '(' or '[') != part.Count(c => c is ')' or ']')) return $"پرانتزهای «{part}» متوازن نیست.";
        }
        return null;
    }

    [GeneratedRegex(@"^(?<l>[\[\]\(])\s*(?<lo>.+?)\s*\.\.\s*(?<hi>.+?)\s*(?<r>[\]\[\)])$")]
    private static partial Regex RangePattern();

    [GeneratedRegex(@"^(?<op><=|>=|!=|<|>|=)\s*(?<v>.+)$")]
    private static partial Regex ComparisonPattern();

    [GeneratedRegex(@"^(?:date|date and time|تاریخ)\(\s*""(?<v>[^""]+)""\s*\)$")]
    private static partial Regex DatePattern();

    [GeneratedRegex(@"^[+-]?\d+(\.\d+)?$")]
    private static partial Regex NumberPattern();
}

public static class DecisionEngine
{
    public static readonly string[] HitPolicies = ["UNIQUE", "FIRST", "PRIORITY", "ANY", "COLLECT", "RULE ORDER", "OUTPUT ORDER"];
    public static readonly string[] Aggregations = ["SUM", "MIN", "MAX", "COUNT"];

    public static (string Policy, string? Aggregation) Normalize(string? hitPolicy, string? aggregation)
    {
        var h = (hitPolicy ?? "UNIQUE").Trim().ToUpperInvariant().Replace('_', ' ');
        string? agg = string.IsNullOrWhiteSpace(aggregation) ? null : aggregation.Trim().ToUpperInvariant();
        switch (h)
        {
            case "U": h = "UNIQUE"; break;
            case "F": h = "FIRST"; break;
            case "P": h = "PRIORITY"; break;
            case "A": h = "ANY"; break;
            case "R": h = "RULE ORDER"; break;
            case "O": h = "OUTPUT ORDER"; break;
            case "C": h = "COLLECT"; break;
            case "C+": h = "COLLECT"; agg = "SUM"; break;
            case "C<": h = "COLLECT"; agg = "MIN"; break;
            case "C>": h = "COLLECT"; agg = "MAX"; break;
            case "C#": h = "COLLECT"; agg = "COUNT"; break;
        }
        return (h, agg);
    }

    /// <summary>Problems that block saving (Persian messages).</summary>
    public static List<string> Validate(DecisionDefinition d, ExpressionEngine? expressions = null)
    {
        var errors = new List<string>();
        var (policy, agg) = Normalize(d.HitPolicy, d.Aggregation);
        if (!HitPolicies.Contains(policy)) errors.Add($"سیاست تطبیق «{d.HitPolicy}» شناخته نیست.");
        if (agg is not null && (policy != "COLLECT" || !Aggregations.Contains(agg))) errors.Add("تجمیع فقط برای سیاست COLLECT و یکی از SUM/MIN/MAX/COUNT است.");
        if (agg is "SUM" or "MIN" or "MAX" && d.Outputs.Count != 1) errors.Add("تجمیع فقط با یک ستون خروجی ممکن است.");
        if (d.Inputs.Count == 0) errors.Add("جدول دست‌کم یک ورودی لازم دارد.");
        if (d.Outputs.Count == 0) errors.Add("جدول دست‌کم یک خروجی لازم دارد.");
        foreach (var i in d.Inputs)
        {
            if (string.IsNullOrWhiteSpace(i.Expression)) errors.Add($"عبارت ورودی «{i.Label ?? i.Id}» خالی است.");
            else if (expressions is not null && !IsPath(i.Expression) && expressions.SyntaxError(i.Expression) is { } e) errors.Add($"عبارت ورودی «{i.Label ?? i.Id}»: {e}");
        }
        var names = new HashSet<string>();
        foreach (var o in d.Outputs)
        {
            if (!Raval.Core.Expressions.JsonVars.IsIdentifier(o.Name)) errors.Add($"نام خروجی «{o.Label ?? o.Name}» باید یک شناسهٔ لاتین باشد.");
            else if (!names.Add(o.Name)) errors.Add($"نام خروجی «{o.Name}» تکراری است.");
        }
        if (policy is "PRIORITY" or "OUTPUT ORDER" && !d.Outputs.Any(o => o.Values is { Count: > 0 }))
            errors.Add("برای سیاست اولویت، ترتیب مقدارهای خروجی را مشخص کنید.");
        for (var r = 0; r < d.Rules.Count; r++)
        {
            var rule = d.Rules[r];
            var n = PersianText.ToPersianDigits((r + 1).ToString());
            if (rule.Inputs.Count != d.Inputs.Count) errors.Add($"قاعدهٔ {n}: تعداد شرط‌ها با ورودی‌ها برابر نیست.");
            if (rule.Outputs.Count != d.Outputs.Count) errors.Add($"قاعدهٔ {n}: تعداد خروجی‌ها با ستون‌های خروجی برابر نیست.");
            foreach (var t in rule.Inputs) if (UnaryTests.Problem(t) is { } p) errors.Add($"قاعدهٔ {n}: {p}");
        }
        return errors;
    }

    private static bool IsPath(string s) => s.Split('.').All(Raval.Core.Expressions.JsonVars.IsIdentifier);

    /// <summary>Evaluates the table with the given variables.</summary>
    public static DecisionResult Evaluate(DecisionDefinition d, IReadOnlyDictionary<string, JsonNode?> vars, ExpressionEngine expressions)
    {
        var (policy, agg) = Normalize(d.HitPolicy, d.Aggregation);
        var inputs = d.Inputs.Select(i => InputValue(i.Expression, vars, expressions)).ToList();
        var matched = new List<int>();
        for (var r = 0; r < d.Rules.Count; r++)
        {
            var rule = d.Rules[r];
            var ok = true;
            for (var i = 0; i < d.Inputs.Count && ok; i++)
                ok = UnaryTests.Matches(i < rule.Inputs.Count ? rule.Inputs[i] : "-", inputs[i]);
            if (ok) matched.Add(r);
        }
        var outputs = matched.Select(r => OutputsOf(d, d.Rules[r], vars, expressions)).ToList();
        JsonNode? Shape(JsonObject o) => d.Outputs.Count == 1 ? o[d.Outputs[0].Name]?.DeepClone() : o.DeepClone();

        switch (policy)
        {
            case "UNIQUE":
                if (matched.Count > 1)
                    throw new DecisionException($"در سیاست «یکتا» بیش از یک قاعده برقرار شد (قاعده‌های {string.Join("، ", matched.Select(m => PersianText.ToPersianDigits((m + 1).ToString())))}).");
                return new(matched.Count == 0 ? null : Shape(outputs[0]), matched, outputs, policy);
            case "FIRST":
                return new(matched.Count == 0 ? null : Shape(outputs[0]), matched.Take(1).ToList(), outputs.Take(1).ToList(), policy);
            case "ANY":
                if (outputs.Select(o => o.ToJsonString()).Distinct().Count() > 1)
                    throw new DecisionException("در سیاست «هر کدام» قاعده‌های برقرار خروجی‌های متفاوت دارند.");
                return new(matched.Count == 0 ? null : Shape(outputs[0]), matched, outputs, policy);
            case "PRIORITY":
            {
                if (matched.Count == 0) return new(null, matched, outputs, policy);
                var best = Enumerable.Range(0, matched.Count).OrderBy(i => Priority(d, outputs[i]), PriorityComparer.Instance).ThenBy(i => matched[i]).First();
                return new(Shape(outputs[best]), [matched[best]], [outputs[best]], policy);
            }
            case "OUTPUT ORDER":
            {
                var order = Enumerable.Range(0, matched.Count).OrderBy(i => Priority(d, outputs[i]), PriorityComparer.Instance).ThenBy(i => matched[i]).ToList();
                return new(new JsonArray(order.Select(i => Shape(outputs[i])).ToArray()), order.Select(i => matched[i]).ToList(), order.Select(i => outputs[i]).ToList(), policy);
            }
            case "RULE ORDER":
                return new(new JsonArray(outputs.Select(Shape).ToArray()), matched, outputs, policy);
            case "COLLECT":
            {
                if (agg is null) return new(new JsonArray(outputs.Select(Shape).ToArray()), matched, outputs, policy);
                if (agg == "COUNT") return new(JsonValue.Create(outputs.Count), matched, outputs, policy);
                var name = d.Outputs[0].Name;
                var nums = outputs.Select(o => ConditionEvaluator.Num(o[name])).Where(x => x is not null).Select(x => x!.Value).ToList();
                if (nums.Count == 0) return new(null, matched, outputs, policy);
                var value = agg switch { "SUM" => nums.Sum(), "MIN" => nums.Min(), _ => nums.Max() };
                return new(NumberNode(value), matched, outputs, policy);
            }
            default:
                throw new DecisionException($"سیاست تطبیق «{d.HitPolicy}» شناخته نیست.");
        }
    }

    private static JsonNode NumberNode(decimal v) => v == Math.Floor(v) && Math.Abs(v) < 9e15m ? JsonValue.Create((long)v) : JsonValue.Create(v);

    private static int[] Priority(DecisionDefinition d, JsonObject o) =>
        d.Outputs.Where(x => x.Values is { Count: > 0 }).Select(x =>
        {
            var v = ConditionEvaluator.Str(o[x.Name]);
            var idx = x.Values!.FindIndex(a => string.Equals(PersianText.Normalize(Unquote(a)), PersianText.Normalize(v), StringComparison.Ordinal));
            return idx < 0 ? int.MaxValue : idx;
        }).ToArray();

    private static string Unquote(string s) => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;

    private sealed class PriorityComparer : IComparer<int[]>
    {
        public static readonly PriorityComparer Instance = new();
        public int Compare(int[]? a, int[]? b)
        {
            for (var i = 0; i < Math.Min(a!.Length, b!.Length); i++)
                if (a[i] != b[i]) return a[i].CompareTo(b[i]);
            return 0;
        }
    }

    private static JsonObject OutputsOf(DecisionDefinition d, DecisionRule rule, IReadOnlyDictionary<string, JsonNode?> vars, ExpressionEngine expressions)
    {
        var o = new JsonObject();
        for (var i = 0; i < d.Outputs.Count; i++)
            o[d.Outputs[i].Name] = OutputValue(i < rule.Outputs.Count ? rule.Outputs[i] : "", vars, expressions);
        return o;
    }

    /// <summary>Reads an input: a variable, a dotted path or a JavaScript expression.</summary>
    public static JsonNode? InputValue(string expression, IReadOnlyDictionary<string, JsonNode?> vars, ExpressionEngine expressions)
    {
        var e = expression.Trim();
        if (e.Length == 0) return null;
        if (IsPath(e))
        {
            var parts = e.Split('.');
            if (!vars.TryGetValue(parts[0], out var node)) return null;
            foreach (var p in parts.Skip(1)) node = node is JsonObject o ? o[p] : null;
            return node?.DeepClone();
        }
        try { return expressions.Evaluate(e, vars); }
        catch (ExpressionException ex) { throw new DecisionException($"ورودی «{expression}»: {ex.Message}"); }
    }

    /// <summary>An output cell: a literal, a variable name or an expression; plain words are text.</summary>
    public static JsonNode? OutputValue(string entry, IReadOnlyDictionary<string, JsonNode?> vars, ExpressionEngine expressions)
    {
        var e = entry.Trim();
        if (e.Length == 0 || e == "-") return null;
        if (e.Length >= 2 && (e[0] == '"' && e[^1] == '"' || e[0] == '«' && e[^1] == '»')) return JsonValue.Create(e[1..^1].Replace("\\\"", "\""));
        if (e is "true" or "false" or "null") return UnaryTests.Literal(e);
        if (UnaryTests.Number(e) is { } n) return n;
        if (IsPath(e) && vars.ContainsKey(e.Split('.')[0])) return InputValue(e, vars, expressions);
        if (!e.Any(ch => "+-*/()<>=!&|?:[]{}'\"%".Contains(ch))) return JsonValue.Create(e);
        try { return expressions.Evaluate(e, vars); }
        catch (ExpressionException ex) { throw new DecisionException($"خروجی «{entry}»: {ex.Message}"); }
    }
}
