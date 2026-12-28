using System.Text.Json.Nodes;

namespace Raval.Modules.Reports;

/// <summary>The chart chosen for a result, why, and the other charts that fit it.</summary>
public sealed record ChartChoice(string Type, string Reason, string[] Alternatives, bool Stacked = false);

/// <summary>
/// Chart recommendation from the shape of the spec and its result: KPI/gauge for single values, line/area for time,
/// calendar heatmap for long daily series, donut for a few shares, bars for rankings, heatmaps and stacked bars for
/// two dimensions, radar for several measures, scatter for two measures and bubbles for three (the third as the bubble's
/// size), the map of Iran for a measure by provinces (<see cref="Provinces.Grouping"/>), tables when nothing else reads well.
/// </summary>
public static class ChartAdvisor
{
    public static readonly string[] Types =
        ["kpi", "gauge", "table", "pivot", "bar", "hbar", "stacked", "line", "area", "pie", "donut", "scatter", "bubble", "heatmap", "calendar", "funnel", "treemap", "sankey", "radar", "map"];

    public static string Name(string type) => type switch
    {
        "kpi" => "کارت عدد", "gauge" => "عقربه‌ای", "table" => "جدول", "pivot" => "جدول محوری", "bar" => "ستونی", "hbar" => "میله‌ای افقی",
        "stacked" => "ستونی انباشته", "line" => "خطی", "area" => "سطحی", "pie" => "دایره‌ای", "donut" => "حلقه‌ای", "scatter" => "پراکندگی", "bubble" => "حبابی",
        "heatmap" => "نقشهٔ حرارتی", "calendar" => "تقویم حرارتی", "funnel" => "قیفی", "treemap" => "درختی", "sankey" => "جریان (سنکی)",
        "radar" => "راداری", "map" => "نقشهٔ ایران", _ => type,
    };

    private static readonly string[] Cyclic = ["hour", "weekday", "month_of_year"];

    /// <summary>A funnel draws every stage, each in its own colour: no more than this many, and never the top groups of a cut list.</summary>
    public const int MaxFunnelStages = 10;

    /// <summary>Whether a chart type can show this result at all.</summary>
    public static bool Fits(string type, QuerySpec spec, QueryResult r)
    {
        var nd = r.Dimensions.Count();
        var nm = r.Measures.Count();
        // points take their place from numbers: a date measure (the latest date of a group) is no axis of them
        var numeric = r.Measures.Count(m => m.Type != "date");
        var first = r.Dimensions.FirstOrDefault();
        return type switch
        {
            "table" => true,
            "kpi" => nm > 0,
            "gauge" => nm > 0 && nd == 0,
            "pivot" => nd >= 1 && nm >= 1,
            "bar" or "hbar" or "line" or "area" => nd >= 1 && nm >= 1 && nd <= 2,
            "stacked" => nm >= 1 && (nd == 2 || (nd == 1 && nm >= 2)),
            "pie" or "donut" => nd == 1 && nm >= 1,
            "funnel" => nd == 1 && nm >= 1 && !r.Truncated && r.Rows.Count(x => x["isOther"] is null) is >= 2 and <= MaxFunnelStages,
            "treemap" => nd is 1 or 2 && nm >= 1,
            "scatter" => numeric >= 2 && nd <= 1,
            "bubble" => numeric >= 3 && nd <= 1,
            "heatmap" => nd == 2 && nm >= 1,
            "calendar" => nd == 1 && nm >= 1 && first?.Bucket == "day",
            "sankey" => nd == 2 && nm >= 1,
            "radar" => numeric >= 1 && ((nd == 1 && numeric >= 3) || nd == 2),
            // one grouping by provinces (by their names or codes, however written)
            "map" => nd == 1 && numeric >= 1 && Provinces.Grouping(r) is not null,
            _ => false,
        };
    }

    /// <summary>The chart a result is drawn as, as the web draws it: <paramref name="chart"/> — a saved report's, a dashboard
    /// widget's, the one on screen — if it fits the result, else the spec's if that fits, else the advisor's.</summary>
    public static string Drawn(string? chart, QuerySpec spec, QueryResult r) =>
        chart is not null && Types.Contains(chart) && Fits(chart, spec, r) ? chart : Recommend(spec, r).Type;

    public static ChartChoice Recommend(QuerySpec spec, QueryResult r)
    {
        var choice = Choose(spec, r);
        // a chart asked for that cannot draw this result: say so, with the reason for the one drawn instead
        if (spec.Chart is { } wanted && Types.Contains(wanted) && choice.Type != wanted)
            return choice with { Reason = $"نمودار {Name(wanted)} برای این نتیجه مناسب نیست{(wanted == "funnel" ? " (قیف همهٔ مراحل را می‌خواهد: دو تا ده مرحله)" : "")}؛ {choice.Reason}" };
        return choice;
    }

    private static ChartChoice Choose(QuerySpec spec, QueryResult r)
    {
        var all = Types.Where(t => Fits(t, spec, r)).ToArray();
        string[] Alt(string chosen) => all.Where(t => t != chosen).ToArray();
        if (spec.Chart is { } wanted && Types.Contains(wanted) && Fits(wanted, spec, r))
            return new ChartChoice(wanted, "نوع نمودار خواسته‌شده", Alt(wanted), wanted == "stacked");

        var dims = r.Dimensions.ToList();
        var measures = r.Measures.ToList();
        var rows = r.Rows.Where(x => x["isOther"] is null).ToList();
        var n = rows.Count;
        if (measures.Count == 0) return new ChartChoice("table", "فهرست رکوردها", Alt("table"));
        if (dims.Count == 0)
        {
            if (measures.Count == 1 && measures[0].Format == "percent") return new ChartChoice("gauge", "یک نسبت درصدی", Alt("gauge"));
            return new ChartChoice("kpi", "یک عدد خلاصه", Alt("kpi"));
        }
        var additive = measures.All(Aggregations.Additive);
        // a formula's values (a rate, a ratio) do not add up: none is stacked on another
        var formula = measures.Any(m => m.Agg == Aggregations.Formula);
        if (n <= 1) return new ChartChoice("kpi", "فقط یک گروه دارد", Alt("kpi"));
        if (dims.Count == 1)
        {
            var d = dims[0];
            if (Buckets.IsContinuous(d.Bucket))
            {
                if (d.Bucket == "day" && n > 62) return new ChartChoice("calendar", "سری روزانهٔ طولانی در تقویم جلالی", Alt("calendar"));
                if (d.Bucket is "day" or "week" || n > 24)
                    return new ChartChoice(measures.Count == 1 && additive && n > 30 ? "area" : "line", "روند در طول زمان", Alt("line"));
                return new ChartChoice("bar", "مقایسهٔ دوره‌ها", Alt("bar"));
            }
            if (Cyclic.Contains(d.Bucket)) return new ChartChoice("bar", "الگوی تکرارشونده در زمان", Alt("bar"));
            var numeric = measures.Count(m => m.Type != "date");
            // a measure by provinces: on the map, saying which groups named none
            if (measures.Count == 1 && numeric == 1 && Provinces.Grouping(r) is { } provinces)
                return new ChartChoice("map", "پراکندگی در استان‌ها" + (provinces.Unmatched.Count > 0 ? "؛ " + Provinces.NotMatched(provinces.Unmatched) : ""), Alt("map"));
            // measures of their own: a formula is worked out of the others and a share or a running total is its measure again, so
            // they are no axes of a radar or a scatter (a rate and its counts are bars)
            var apart = measures.All(m => m.Agg != Aggregations.Formula && m.Window is null);
            if (apart && numeric >= 3 && n is >= 3 and <= 12) return new ChartChoice("radar", "مقایسهٔ چند سنجه", Alt("radar"));
            if (apart && measures.Count == 2 && numeric == 2 && n >= 8) return new ChartChoice("scatter", "رابطهٔ دو سنجه", Alt("scatter"));
            if (apart && measures.Count == 3 && numeric == 3 && n > 12) return new ChartChoice("bubble", "رابطهٔ سه سنجه", Alt("bubble"));
            var negative = rows.Any(x => (ReportEngine.Num(x[measures[0].Key]) ?? 0) < 0);
            // shares need the whole: the top groups of a ranking without a «سایر» row are not it
            var whole = !r.Truncated || r.Rows.Count > rows.Count;
            if (additive && !negative && whole && n is >= 2 and <= 6 && measures.Count == 1) return new ChartChoice("donut", "سهم هر گروه از کل", Alt("donut"));
            var longLabels = rows.Count > 0 && rows.Average(x => (x[d.Key + "Label"]?.ToString() ?? "").Length) > 12;
            if (n <= 12) return longLabels ? new ChartChoice("hbar", "مقایسهٔ گروه‌ها (برچسب‌های بلند)", Alt("hbar")) : new ChartChoice("bar", "مقایسهٔ گروه‌ها", Alt("bar"));
            if (n <= 40) return new ChartChoice("hbar", "رتبه‌بندی گروه‌ها", Alt("hbar"));
            return new ChartChoice("table", "گروه‌های زیاد", Alt("table"));
        }
        if (dims.Count == 2)
        {
            var timeIdx = dims.FindIndex(c => Buckets.IsContinuous(c.Bucket));
            var distinct = new int[2];
            for (var i = 0; i < 2; i++) distinct[i] = rows.Select(x => x[dims[i].Key]?.ToJsonString() ?? "").Distinct().Count();
            if (dims.Any(c => c.Bucket == "weekday") && dims.Any(c => c.Bucket == "hour"))
                return new ChartChoice("heatmap", "الگوی روز هفته و ساعت", Alt("heatmap"));
            if (timeIdx >= 0)
            {
                var series = distinct[1 - timeIdx];
                if (series <= 8)
                    return dims[timeIdx].Bucket is "day" or "week" || formula
                        ? new ChartChoice("line", "روند هر گروه در زمان", Alt("line"))
                        : new ChartChoice("stacked", "سهم گروه‌ها در هر دوره", Alt("stacked"), true);
                return new ChartChoice("heatmap", "گروه‌های زیاد در طول زمان", Alt("heatmap"));
            }
            if (distinct[1] <= 6 && distinct[0] <= 15 && !formula) return new ChartChoice("stacked", "مقایسهٔ گروه‌ها با تفکیک دوم", Alt("stacked"), true);
            if (distinct[0] <= 30 && distinct[1] <= 30) return new ChartChoice("heatmap", "ترکیب دو بُعد", Alt("heatmap"));
            return new ChartChoice("pivot", "جدول دو بُعدی", Alt("pivot"));
        }
        return new ChartChoice("pivot", "چند بُعد", Alt("pivot"));
    }
}
