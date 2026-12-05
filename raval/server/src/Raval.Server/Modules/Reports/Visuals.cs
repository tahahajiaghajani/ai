using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Http;

namespace Raval.Modules.Reports;

/// <summary>
/// How a saved report is drawn (<c>rpt.reports.visual</c>): the chart type and its options, and per measure column (m0 …)
/// its goal — a target and the red line beyond it (green when the target is met, amber between, red beyond the red line;
/// higher or lower being better), the gauge's scale, and table cell rules (above or below a value → a status colour); and
/// per measure column of a bar, line or area chart its series (<c>series</c>: bars or a line, the right — main — or left
/// value axis, or hidden; the web keeps one unit per axis). Kept as written only where it is one of these; anything else is
/// dropped, and a goal that contradicts itself is refused.
/// </summary>
public static partial class Visuals
{
    [GeneratedRegex("^m[0-7]$")] private static partial Regex MeasureKey();

    private static readonly string[] Ops = ["gt", "gte", "lt", "lte"];
    private static readonly string[] Colors = ["good", "warning", "critical"];
    private static readonly string[] Marks = ["bar", "line"];
    private static readonly string[] Axes = ["right", "left"];
    public const int MaxRules = 10;

    public static JsonObject Clean(JsonNode? visual)
    {
        var v = visual as JsonObject ?? [];
        var o = new JsonObject();
        if (v.Str("type") is { } type && ChartAdvisor.Types.Contains(type)) o["type"] = type;
        if (Bool(v["stacked"]) is { } stacked) o["stacked"] = stacked;
        if (v.Str("measure") is { } measure && MeasureKey().IsMatch(measure)) o["measure"] = measure;
        if (Bool(v["showTable"]) is { } showTable) o["showTable"] = showTable;
        if (v["goals"] is JsonObject goals)
        {
            var errors = new Dictionary<string, string[]>();
            var clean = new JsonObject();
            foreach (var (key, node) in goals)
            {
                if (!MeasureKey().IsMatch(key) || node is not JsonObject g) continue;
                var (goal, error) = Goal(g);
                if (error is not null) errors[$"visual.goals.{key}"] = [error];
                else if (goal.Count > 0) clean[key] = goal;
            }
            if (errors.Count > 0) throw ApiException.Validation(errors, "هدف یا آستانه‌های گزارش درست نیست.");
            if (clean.Count > 0) o["goals"] = clean;
        }
        if (v["series"] is JsonObject series)
        {
            var clean = new JsonObject();
            foreach (var (key, node) in series)
            {
                if (!MeasureKey().IsMatch(key) || node is not JsonObject s) continue;
                var one = new JsonObject();
                if (s.Str("type") is { } mark && Marks.Contains(mark)) one["type"] = mark;
                if (s.Str("axis") is { } axis && Axes.Contains(axis)) one["axis"] = axis;
                if (Bool(s["hidden"]) == true) one["hidden"] = true;
                if (one.Count > 0) clean[key] = one;
            }
            if (clean.Count > 0) o["series"] = clean;
        }
        return o;
    }

    private static (JsonObject Goal, string? Error) Goal(JsonObject g)
    {
        var o = new JsonObject();
        var lower = g.Str("better") == "lower";
        if (lower) o["better"] = "lower";
        double? target = null, critical = null, min = null, max = null;
        foreach (var (name, set) in new (string, Action<double>)[] { ("target", x => target = x), ("critical", x => critical = x), ("min", x => min = x), ("max", x => max = x) })
        {
            var n = g[name];
            if (n is null) continue;
            if (Number(n) is not { } x) return (o, "هدف، مرز قرمز و دامنهٔ عقربه باید عدد باشند.");
            set(x);
            o[name] = x;
        }
        if (target is { } t && critical is { } c && (lower ? c <= t : c >= t))
            return (o, lower ? "وقتی کمتر بهتر است، مرز قرمز باید بالاتر از هدف باشد." : "مرز قرمز باید پایین‌تر از هدف باشد.");
        if (min is { } lo && max is { } hi && lo >= hi) return (o, "ابتدای دامنهٔ عقربه باید کمتر از انتهای آن باشد.");
        if (g["rules"] is JsonArray rules && rules.Count > 0)
        {
            if (rules.Count > MaxRules) return (o, $"حداکثر {Periods.Fa(MaxRules)} قاعدهٔ رنگ برای هر سنجه.");
            var list = new JsonArray();
            foreach (var r in rules)
            {
                if (r is not JsonObject rule || rule.Str("op") is not { } op || !Ops.Contains(op) || Number(rule["value"]) is not { } value
                    || rule.Str("color") is not { } color || !Colors.Contains(color))
                    return (o, "هر قاعدهٔ رنگ یک مقایسه (بیشتر یا کمتر از)، یک عدد و یک رنگ (سبز، زرد یا قرمز) دارد.");
                list.Add(new JsonObject { ["op"] = op, ["value"] = value, ["color"] = color });
            }
            o["rules"] = list;
        }
        return (o, null);
    }

    private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static double? Number(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;
}
