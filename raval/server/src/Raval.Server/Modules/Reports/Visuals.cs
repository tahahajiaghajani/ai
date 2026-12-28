using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Http;

namespace Raval.Modules.Reports;

/// <summary>
/// How a saved report is drawn (<c>rpt.reports.visual</c>): the chart type and its options, and per measure column (m0 …)
/// its goal — a target and the red line beyond it (green when the target is met, amber between, red beyond the red line;
/// higher or lower being better), the gauge's scale, and table cell rules (above or below a value → a status colour); and
/// per measure column of a bar, line or area chart its series (<c>series</c>: bars or a line, the right — main — or left
/// value axis, or hidden; the web keeps one unit per axis); and the colours of what its chart draws (<see cref="ChartColors"/>):
/// per measure column its series' (<c>colors</c>), per value of a grouping its series', bar's, slice's or stage's
/// (<c>categoryColors</c>), each a token of <see cref="ChartPalette"/>. Kept as written only where it is one of these;
/// anything else is dropped, and a goal that contradicts itself or a colour that is no token is refused. A visual is of its
/// spec's measures: when they change, what it keeps per measure column follows its measure (<see cref="Realign"/>).
/// </summary>
public static partial class Visuals
{
    [GeneratedRegex("^m[0-7]$")] private static partial Regex MeasureKey();

    private static readonly string[] Ops = ["gt", "gte", "lt", "lte"];
    private static readonly string[] Colors = ["good", "warning", "critical"];
    private static readonly string[] Marks = ["bar", "line"];
    private static readonly string[] Axes = ["right", "left"];
    public const int MaxRules = 10;
    /// <summary>The most values a visual colours, and the longest value it names.</summary>
    public const int MaxValueColors = 100, MaxValueLength = 200;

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
        CleanColors(v, o);
        return o;
    }

    /// <summary>The visual's colours: per measure column (<c>colors</c>) and per value of a grouping (<c>categoryColors</c>),
    /// each a token of the chart palette (none, or null, is the default). A typed colour or another word is refused, as are
    /// more values or a longer one than a visual colours.</summary>
    private static void CleanColors(JsonObject v, JsonObject o)
    {
        var errors = new Dictionary<string, string[]>();
        string? Token(string at, JsonNode node)
        {
            if (node is JsonValue value && value.TryGetValue<string>(out var name))
            {
                if (ChartPalette.Known(name)) return name;
                errors[at] = [$"رنگ «{(name.Length > 40 ? name[..40] + "…" : name)}» از رنگ‌های نمودار نیست؛ یکی از رنگ‌های فهرست را برگزینید."];
            }
            else errors[at] = ["رنگ باید یکی از رنگ‌های نمودار باشد."];
            return null;
        }
        if (v["colors"] is JsonObject colors)
        {
            var clean = new JsonObject();
            foreach (var (key, node) in colors)
                if (MeasureKey().IsMatch(key) && node is not null && Token($"visual.colors.{key}", node) is { } token) clean[key] = token;
            if (clean.Count > 0) o["colors"] = clean;
        }
        if (v["categoryColors"] is JsonObject values)
        {
            var clean = new JsonObject();
            var named = values.Where(x => x.Value is not null).ToList();
            if (named.Count > MaxValueColors)
                errors["visual.categoryColors"] = [$"حداکثر {Periods.Fa(MaxValueColors)} مقدار رنگ جداگانه می‌گیرند."];
            else if (named.Any(x => x.Key.Length > MaxValueLength))
                errors["visual.categoryColors"] = [$"مقداری که رنگ می‌گیرد حداکثر {Periods.Fa(MaxValueLength)} نویسه است."];
            else
                foreach (var (key, node) in named)
                    if (Token($"visual.categoryColors.{key}", node!) is { } token) clean[key] = token;
            if (clean.Count > 0) o["categoryColors"] = clean;
        }
        if (errors.Count > 0) throw ApiException.Validation(errors, "رنگ سری‌های گزارش درست نیست.");
    }

    /// <summary>
    /// A saved visual as a viewer gets it with their result: <c>categoryColors</c> is keyed by raw grouping values — a masked
    /// field's, those of rows a filter keeps from this viewer, of a dataset they may not read at all —, so only the values the
    /// groupings of their own result show them keep theirs (<see cref="ChartColors.Key"/>; a masked value shows its mask, never
    /// the value): what their chart draws. The rest of the visual as saved.
    /// </summary>
    public static JsonObject? ForResult(JsonObject? visual, QueryResult result)
    {
        if (visual?["categoryColors"] is not JsonObject colors) return visual;
        var shown = new HashSet<string>(StringComparer.Ordinal);
        foreach (var column in result.Columns.Where(c => c.Role == "dimension"))
            foreach (var row in result.Rows)
                if (ChartColors.Key(row[column.Key]) is { } key) shown.Add(key);
        var kept = new JsonObject();
        foreach (var (key, token) in colors)
            if (token is not null && shown.Contains(key)) kept[key] = token.DeepClone();
        var copy = (JsonObject)visual.DeepClone();
        if (kept.Count > 0) copy["categoryColors"] = kept;
        else copy.Remove("categoryColors");
        return copy;
    }

    /// <summary>A saved visual read without a result (a report's or a dashboard's description): no values' colours, which
    /// only a run gives (<see cref="ForResult"/>).</summary>
    public static JsonObject? WithoutValueColors(JsonObject? visual)
    {
        if (visual?["categoryColors"] is null) return visual;
        var copy = (JsonObject)visual.DeepClone();
        copy.Remove("categoryColors");
        return copy;
    }

    /// <summary>
    /// The visual an editor saves over <paramref name="stored"/>: they were shown only the values' colours of their own result
    /// (<see cref="ForResult"/>), so a stored value's colour they did not send stays; one they sent replaces it, and one sent as
    /// null (taken back to its default) goes.
    /// </summary>
    public static JsonNode? KeepUnseenValueColors(JsonNode? sent, JsonObject? stored)
    {
        if (sent is not JsonObject incoming || stored?["categoryColors"] is not JsonObject before) return sent;
        var merged = (JsonObject)before.DeepClone();
        if (incoming["categoryColors"] is JsonObject now)
            foreach (var (key, token) in now)
                if (token is null) merged.Remove(key);
                else merged[key] = token.DeepClone();
        var copy = (JsonObject)incoming.DeepClone();
        if (merged.Count > 0) copy["categoryColors"] = merged;
        else copy.Remove("categoryColors");
        return copy;
    }

    /// <summary>The colours a visual the browser sends gives (to draw a file as the screen draws it): checked as a saved one's
    /// are, the rest of it left aside.</summary>
    public static ChartColors ColorsOf(JsonNode? visual) =>
        ChartColors.Of(Clean(new JsonObject
        {
            ["colors"] = visual?["colors"]?.DeepClone(),
            ["categoryColors"] = visual?["categoryColors"]?.DeepClone(),
        }));

    /// <summary>
    /// The visual of a report whose measures were <paramref name="from"/>'s, for <paramref name="to"/>'s: what it keeps per
    /// measure column — goals, series, colours and the measure chosen — moves with its measure to the column that measure has
    /// now, and goes with a measure removed; the rest (the values' colours too) stays. A measure is its aggregation of its
    /// field (its label aside), the n-th of equal ones the n-th; none is the same in another dataset.
    /// </summary>
    public static JsonObject Realign(JsonObject visual, QuerySpec from, QuerySpec to)
    {
        var moves = Moves(from, to);
        var o = new JsonObject();
        foreach (var (key, node) in visual)
        {
            if (key == "measure")
            {
                if (node is JsonValue v && v.TryGetValue<string>(out var m) && moves.TryGetValue(m, out var now)) o[key] = now;
            }
            else if (key is "goals" or "series" or "colors" && node is JsonObject per)
            {
                var kept = new JsonObject();
                foreach (var (k, n) in per)
                    if (moves.TryGetValue(k, out var now)) kept[now] = n?.DeepClone();
                if (kept.Count > 0) o[key] = kept;
            }
            else o[key] = node?.DeepClone();
        }
        return o;
    }

    /// <summary>Where each measure column of <paramref name="from"/> is in <paramref name="to"/> (m1 → m0 …); a measure removed is
    /// nowhere. A measure is its aggregation of its field, of the rows its condition keeps, shown as it is, as a share or a running
    /// total; a formula is its arithmetic over the measures it reads (wherever they are now), so a formula whose measure went is
    /// gone too. web/src/modules/reports/visual.ts (<c>measureMoves</c>) matches them alike.</summary>
    public static Dictionary<string, string> Moves(QuerySpec from, QuerySpec to)
    {
        var moves = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.Equals(from.Dataset, to.Dataset, StringComparison.Ordinal)) return moves;
        var taken = new bool[to.Measures.Count];
        var map = new Dictionary<int, int>();
        bool Match(int i, Func<MeasureSpec, bool> same)
        {
            for (var j = 0; j < to.Measures.Count; j++)
            {
                if (taken[j] || !same(to.Measures[j])) continue;
                taken[j] = true;
                map[i] = j;
                moves[$"m{i}"] = $"m{j}";
                return true;
            }
            return false;
        }
        for (var i = 0; i < from.Measures.Count; i++)
            if (!from.Measures[i].IsFormula && Identity(from.Measures[i]) is var key)
                Match(i, b => !b.IsFormula && Identity(b) == key);
        // formulas over the measures matched (a formula may read another: until no more match)
        for (var more = true; more;)
        {
            more = false;
            for (var i = 0; i < from.Measures.Count; i++)
            {
                if (!from.Measures[i].IsFormula || map.ContainsKey(i) || Parsed(from.Measures[i]) is not { } node) continue;
                if (Formula.Refs(node).Any(r => !map.ContainsKey(r))) continue;
                var text = Formula.Text(Formula.Renumber(node, r => map[r]));
                more |= Match(i, b => b.IsFormula && Parsed(b) is { } other && Formula.Text(other) == text);
            }
        }
        return moves;
    }

    /// <summary>What a measure of a field is (its label and format aside).</summary>
    private static string Identity(MeasureSpec m) =>
        string.Join("\u001f", m.Agg, m.Field ?? "", m.Window ?? "", Raval.Core.Conditions.Condition.IsEmpty(m.Filter) ? "" : m.Filter!.ToJsonString());

    private static FormulaNode? Parsed(MeasureSpec m)
    {
        try { return Formula.Parse(m.Formula); }
        catch (FormulaException) { return null; }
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
