using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Raval.Core.Ai;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>One deterministic statement about a result, with the numbers it states, and what <see cref="FactCheck"/> needs
/// to see that a text keeps each of them with what it is of (none of it is sent to the browser).</summary>
public sealed record Fact(string Kind, string Text)
{
    /// <summary>The values the fact is about: a grouping's value, a time bucket, a period it compares with.</summary>
    [JsonIgnore] public IReadOnlyList<string> Labels { get; init; } = [];

    /// <summary>The measure it is about: its label and what it counts («تعداد درخواست», «درخواست»), «روند» for a trend.</summary>
    [JsonIgnore] public IReadOnlyList<string> Terms { get; init; } = [];

    /// <summary>Each number of the fact, as written in it, with the label it belongs to.</summary>
    [JsonIgnore] public IReadOnlyList<(string Label, string Value)> Pairs { get; init; } = [];

    /// <summary>Of a change: the labels it is measured from (the earlier month, the compared period); its other labels are where
    /// it got to. «X بیشتر از Y» compares X with Y: from Y to X the fact's change, the other way round its opposite.</summary>
    [JsonIgnore] public IReadOnlyList<string> Since { get; init; } = [];

    /// <summary>The scope every fact shares (the report's period): its words and numbers may be written; they belong to no value.</summary>
    [JsonIgnore] public IReadOnlyList<string> Context { get; init; } = [];

    /// <summary>Every value of the result's groupings (every branch, every month), the fact's or not: tied to a number, one that
    /// is not the fact's own label says the number is someone else's.</summary>
    [JsonIgnore] public IReadOnlyList<string> Values { get; init; } = [];

    /// <summary>The fact says the measure took no clear direction.</summary>
    [JsonIgnore] public bool Flat { get; init; }
}

public sealed record NarrativeResult(List<Fact> Facts, string Text, bool Polished, string? Note);

/// <summary>Small statistics used by narratives and analytics.</summary>
public static class Stats
{
    public static double Median(IReadOnlyList<double> xs)
    {
        if (xs.Count == 0) return double.NaN;
        var s = xs.OrderBy(x => x).ToArray();
        return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2;
    }

    public static double Quantile(IReadOnlyList<double> xs, double q)
    {
        if (xs.Count == 0) return double.NaN;
        var s = xs.OrderBy(x => x).ToArray();
        var pos = (s.Length - 1) * q;
        var lo = (int)Math.Floor(pos);
        var hi = (int)Math.Ceiling(pos);
        return s[lo] + (s[hi] - s[lo]) * (pos - lo);
    }

    /// <summary>Median absolute deviation.</summary>
    public static double Mad(IReadOnlyList<double> xs)
    {
        var m = Median(xs);
        return Median(xs.Select(x => Math.Abs(x - m)).ToList());
    }

    /// <summary>Robust z-score of <paramref name="x"/> against <paramref name="baseline"/> (0.6745·(x − median)/MAD). When the MAD is
    /// zero the baseline's spread says little (seven quiet days and one with a case), so x must also differ clearly — by at
    /// least 3 and half the median — and is then scaled by the mean absolute deviation, or ±99 when the baseline is constant.</summary>
    public static double RobustZ(double x, IReadOnlyList<double> baseline)
    {
        if (baseline.Count == 0) return 0;
        var med = Median(baseline);
        var mad = Mad(baseline);
        if (mad > 1e-12) return 0.6745 * (x - med) / mad;
        var diff = x - med;
        if (Math.Abs(diff) < Math.Max(3, 0.5 * Math.Abs(med))) return 0;
        var meanAbs = baseline.Average(v => Math.Abs(v - med));
        if (meanAbs > 1e-12) return diff / (1.2533 * meanAbs);
        return diff > 0 ? 99 : -99;
    }

    /// <summary>Tail probability of a Poisson count with mean <paramref name="lambda"/>: P(X ≥ k) when <paramref name="upper"/>,
    /// else P(X ≤ k).</summary>
    public static double PoissonTail(int k, double lambda, bool upper)
    {
        if (upper && k <= 0) return 1;
        if (!upper && k < 0) return 0;
        if (lambda <= 0) return upper ? 0 : 1;
        // P(X = k) in logs (large means and counts stay finite), then the terms on the tail's side until they no longer count
        var log = -lambda + k * Math.Log(lambda) - LogFactorial(k);
        if (log < -700) return upper == k > lambda ? 0 : 1; // k is so far out that the tail beyond it is nothing, or everything
        var term = Math.Exp(log);
        var sum = term;
        if (upper)
            for (var i = k + 1; i < k + 1_000_000; i++)
            {
                term *= lambda / i;
                sum += term;
                if (i > lambda && term <= sum * 1e-17) break;
            }
        else
            for (var i = k; i > 0; i--)
            {
                term *= i / lambda;
                sum += term;
                if (i < lambda && term <= sum * 1e-17) break;
            }
        return Math.Min(1, sum);
    }

    private static double LogFactorial(int n)
    {
        if (n < 2) return 0;
        if (n > 256) return n * Math.Log(n) - n + 0.5 * Math.Log(2 * Math.PI * n) + 1.0 / (12.0 * n) - 1.0 / (360.0 * n * n * n); // Stirling
        var s = 0.0;
        for (var i = 2; i <= n; i++) s += Math.Log(i);
        return s;
    }

    /// <summary>Least-squares line over x = 0..n-1: slope, intercept and R².</summary>
    public static (double Slope, double Intercept, double R2) Trend(IReadOnlyList<double> ys)
    {
        var n = ys.Count;
        if (n < 2) return (0, n == 1 ? ys[0] : 0, 0);
        double mx = (n - 1) / 2.0, my = ys.Average(), sxy = 0, sxx = 0, syy = 0;
        for (var i = 0; i < n; i++) { sxy += (i - mx) * (ys[i] - my); sxx += (i - mx) * (i - mx); syy += (ys[i] - my) * (ys[i] - my); }
        var slope = sxx == 0 ? 0 : sxy / sxx;
        var r2 = sxx == 0 || syy == 0 ? 0 : sxy * sxy / (sxx * syy);
        return (slope, my - slope * mx, r2);
    }
}

/// <summary>Persian number formatting by field format (the same rules as the web's formatters).</summary>
public static class Fmt
{
    public static string Number(double v, int decimals)
    {
        var rounded = Math.Round(v, decimals, MidpointRounding.AwayFromZero);
        var s = PersianText.FormatNumber((decimal)rounded, decimals);
        if (decimals > 0 && s.Contains('٫')) s = s.TrimEnd('۰').TrimEnd('٫');
        return s;
    }

    public static string Percent(double ratio) => Number(ratio * 100, Math.Abs(ratio) < 1 ? 1 : 0) + "٪";

    /// <summary>A measure value as people read it: «۱۲٫۵ میلیارد ریال», «۳٫۲ روز», «۸۵٪».</summary>
    public static string Value(double v, string? format, string? unit)
    {
        switch (format)
        {
            case "percent": return Percent(v);
            case "currency":
            {
                var a = Math.Abs(v);
                if (a >= 1e12) return Number(v / 1e12, 1) + " هزار میلیارد ریال";
                if (a >= 1e9) return Number(v / 1e9, 1) + " میلیارد ریال";
                if (a >= 1e6) return Number(v / 1e6, 1) + " میلیون ریال";
                return Number(v, 0) + " ریال";
            }
            case "hours": return Math.Abs(v) >= 48 ? Number(v / 24, 1) + " روز" : Number(v, 1) + " ساعت";
            case "days": return Number(v, 1) + " روز";
            case "seconds": return Number(v, 1) + " ثانیه";
            case "mb": return Number(v, 1) + " مگابایت";
            case "integer": return Number(v, 0) + (unit is null ? "" : " " + unit);
            default: return Number(v, Math.Abs(v) >= 100 ? 0 : 2) + (unit is null ? "" : " " + unit);
        }
    }

    public static string Change(double ratio) =>
        ratio >= 0 ? $"{Percent(ratio)} افزایش" : $"{Percent(-ratio)} کاهش";
}

/// <summary>
/// Deterministic narrative insights computed from the result (total, maximum/minimum with share, concentration,
/// trend, first-to-last change, peaks, unusual values, change against the previous period), optionally polished
/// by the model: the polished text is accepted only when it keeps to the facts (<see cref="FactCheck"/>).
/// </summary>
public static class Narrative
{
    private const int MaxFacts = 7;

    /// <summary>The most grouping values the facts carry for checking a text (<see cref="Fact.Values"/>).</summary>
    private const int MaxValues = 5000;

    private static double? D(JsonNode? n) => ReportEngine.Num(n) is decimal d ? (double)d : null;

    public static List<Fact> Facts(QueryResult r, QuerySpec spec)
    {
        var facts = new List<Fact>();
        string[] context = r.Period is null ? [] : [r.Period.Label];
        var measures = r.Measures.ToList();
        if (measures.Count == 0)
        {
            // a list: how many rows it has in all (of every page), the database's count
            var listed = r.Total ?? r.Rows.Count;
            var cut = r.Total is null && r.Truncated || r.Total is long all && r.Offset is null && all > r.Rows.Count;
            var count = Raval.Core.Persian.PersianText.ToPersianDigits(listed.ToString(System.Globalization.CultureInfo.InvariantCulture));
            facts.Add(new Fact("rows", $"{count} ردیف از «{r.DatasetLabel}» فهرست شد{(cut ? $" (در این خروجی {Periods.Fa(r.Rows.Count)} ردیف اول)" : "")}.")
            { Context = context });
            return facts;
        }
        var m = measures[0];
        string V(double v) => m.Format == "date" ? "" : Fmt.Value(v, m.Format, m.Unit);
        var dims = r.Dimensions.ToList();
        var rows = r.Rows.Where(x => x["isOther"] is null).ToList();
        var period = r.Period is null ? "" : $" در {r.Period.Label}";
        var compare = r.ComparePeriod?.Label;
        string[] everyValue = [.. rows.SelectMany(x => dims.Select(d => x[d.Key + "Label"]?.ToString() ?? "")).Where(x => x.Length > 0).Distinct().Take(MaxValues)];
        // a fact about the first measure: what it is of, and which label each of its numbers belongs to
        Fact Of(string kind, string text, string[]? labels = null, (string, string)[]? pairs = null, ResultColumn? measure = null, string? term = null, bool flat = false,
            string? since = null) =>
            new(kind, text)
            {
                Labels = labels ?? [], Pairs = pairs ?? [], Terms = term is null ? TermsOf(measure ?? m) : [.. TermsOf(measure ?? m), term],
                Context = context, Values = everyValue, Flat = flat, Since = since is null ? [] : [since],
            };

        if (dims.Count == 0)
        {
            foreach (var mm in measures)
            {
                if (mm.Format == "date") continue;
                var v = D(rows.FirstOrDefault()?[mm.Key]);
                if (v is null) { facts.Add(Of("empty", $"برای «{mm.Label}»{period} داده‌ای نیست.", measure: mm)); continue; }
                facts.Add(Of("value", $"{mm.Label}{period}: {Fmt.Value(v.Value, mm.Format, mm.Unit)}.", measure: mm));
                var prev = D(rows.FirstOrDefault()?[mm.Key + "Prev"]);
                if (prev is not null && compare is not null)
                {
                    if (prev.Value == 0) facts.Add(Of("compare", $"در {compare} مقدار آن صفر بود.", [compare], measure: mm));
                    else
                    {
                        var (was, change) = (Fmt.Value(prev.Value, mm.Format, mm.Unit), Fmt.Change((v.Value - prev.Value) / Math.Abs(prev.Value)));
                        facts.Add(Of("compare", $"نسبت به {compare} ({was})، {change} داشته است.", [compare], [(compare, was), (compare, change)], mm, since: compare));
                    }
                }
            }
            return facts.Take(MaxFacts).ToList();
        }

        var total = D(r.Totals?[m.Key]);
        var additive = Aggregations.Additive(m);
        var timeIdx = dims.FindIndex(c => Buckets.IsContinuous(c.Bucket));
        // a time dimension ranked by a measure («۵ روز با بیشترین …») is read as categories, not as a series
        if (timeIdx >= 0 && spec.Sort.Count > 0 && QueryCompiler.SortPosition(spec, spec.Sort[0].By) > spec.Dimensions.Count) timeIdx = -1;
        // a series states the measure's value per bucket: counts and sums add up over the other dimension, but an average,
        // median, extreme or distinct count of groups is not the bucket's value — such results are read cell by cell
        if (timeIdx >= 0 && dims.Count > 1 && !additive) timeIdx = -1;
        if (rows.Count == 0)
        {
            facts.Add(Of("empty", $"برای این گزارش{period} داده‌ای پیدا نشد."));
            return facts;
        }
        var what = Subject(m);
        // the whole's share of itself says nothing
        if (total is not null && m.Format != "date" && m.Window != "percent_of_total")
            facts.Add(Of("total", m.Agg switch
            {
                "count" when m.Window is null => $"تعداد کل {what}{period}: {V(total.Value)}.",
                "sum" when m.Window is null => $"جمع کل {what}{period}: {V(total.Value)}.",
                _ => $"{m.Label} در کل{period}: {V(total.Value)}.",
            }));

        if (timeIdx >= 0)
        {
            // one series over time (other dimension summed for additive measures); buckets cut by the period's start or by
            // today are incomplete and stay out of changes, trends and outliers; a bucket without a value (an average of
            // no rows) is left out, never read as zero
            var tk = dims[timeIdx].Key;
            var bucket = dims[timeIdx].Bucket!;
            var all = rows.GroupBy(x => x[tk] is JsonNode n ? Raval.Core.Conditions.ConditionEvaluator.Str(n) : "")
                .Select(g => (Key: g.Key, Label: g.First()[tk + "Label"]?.ToString() ?? "", Value: additive ? g.Sum(x => D(x[m.Key]) ?? 0) : D(g.First()[m.Key])))
                .Where(x => x.Value is not null)
                .Select(x => (x.Key, x.Label, Value: x.Value!.Value))
                .OrderBy(x => x.Key, StringComparer.Ordinal) // keys of continuous buckets sort in time order
                .ToList();
            var partialLast = all.Count > 0 && all[^1].Key == Buckets.KeyOf(bucket, r.AsOf);
            var partialFirst = all.Count > 1 && r.Period is not null && Buckets.StartOf(bucket, all[0].Key) is { } firstStart && firstStart < r.Period.From;
            var series = all.Skip(partialFirst ? 1 : 0).Take(Math.Max(0, all.Count - (partialFirst ? 1 : 0) - (partialLast ? 1 : 0))).ToList();
            if (partialLast)
            {
                var (label, value) = (all[^1].Label, V(all[^1].Value));
                facts.Add(Of("partial", $"{label} هنوز تمام نشده است ({value} تا امروز) و در روند حساب نشده است.", [label], [(label, value)]));
            }
            if (series.Count >= 2)
            {
                var first = series[0];
                var last = series[^1];
                if (first.Value != 0)
                {
                    var (from, to, change) = (V(first.Value), V(last.Value), Fmt.Change((last.Value - first.Value) / Math.Abs(first.Value)));
                    facts.Add(Of("change", $"از {from} در {first.Label} به {to} در {last.Label} رسیده است ({change}).", [first.Label, last.Label],
                        [(first.Label, from), (last.Label, to), (first.Label, change), (last.Label, change)], since: first.Label));
                }
                var (slope, _, r2) = Stats.Trend(series.Select(x => x.Value).ToList());
                var mean = series.Average(x => x.Value);
                if (series.Count >= 4 && mean != 0 && r2 >= 0.3 && Math.Abs(slope / mean) >= 0.02)
                    facts.Add(Of("trend", $"روند {(slope > 0 ? "افزایشی" : "کاهشی")} است: به‌طور میانگین در هر {Buckets.Name(dims[timeIdx].Bucket!)} حدود {Fmt.Percent(Math.Abs(slope / mean))} {(slope > 0 ? "افزایش" : "کاهش")}.", term: "روند"));
                else if (series.Count >= 4)
                    facts.Add(Of("trend", "روند مشخص افزایشی یا کاهشی دیده نمی‌شود.", term: "روند", flat: true));
                var peak = series.MaxBy(x => x.Value);
                facts.Add(Of("max", $"بیشترین مقدار در {peak.Label} ({V(peak.Value)}) بوده است.", [peak.Label], [(peak.Label, V(peak.Value))]));
                var prev = series[^2];
                if (prev.Value != 0)
                {
                    var change = Fmt.Change((last.Value - prev.Value) / Math.Abs(prev.Value));
                    facts.Add(Of("last", $"{last.Label} نسبت به {prev.Label} {change} داشته است.", [last.Label, prev.Label], [(last.Label, change), (prev.Label, change)], since: prev.Label));
                }
                if (series.Count >= 8)
                {
                    var values = series.Select(x => x.Value).ToList();
                    var odd = series.Select((x, i) => (x, z: Stats.RobustZ(x.Value, values.Where((_, j) => j != i).ToList())))
                        .Where(t => Math.Abs(t.z) >= 3.5).OrderByDescending(t => Math.Abs(t.z)).FirstOrDefault();
                    if (odd.x.Label is not null)
                        facts.Add(Of("anomaly", $"مقدار {odd.x.Label} ({V(odd.x.Value)}) به‌طور غیرعادی {(odd.z > 0 ? "بالا" : "پایین")} است.", [odd.x.Label], [(odd.x.Label, V(odd.x.Value))]));
                }
            }
            if (dims.Count == 2 && additive)
            {
                var ok = dims[1 - timeIdx].Key;
                var groups = rows.GroupBy(x => x[ok + "Label"]?.ToString() ?? "").Select(g => (Label: g.Key, Sum: g.Sum(x => D(x[m.Key]) ?? 0))).OrderByDescending(x => x.Sum).ToList();
                var sum = groups.Sum(x => x.Sum);
                if (groups.Count >= 2 && sum > 0)
                {
                    var pct = Fmt.Percent(groups[0].Sum / sum);
                    facts.Add(Of("share", $"«{groups[0].Label}» با {pct} بیشترین سهم را دارد.", [groups[0].Label], [(groups[0].Label, pct)]));
                }
            }
        }
        else
        {
            var items = rows.Select(x => (Label: Labels(x, dims), Parts: Parts(x, dims), Value: D(x[m.Key])))
                .Where(x => x.Value is not null).Select(x => (x.Label, x.Parts, Value: x.Value!.Value)).ToList();
            // a row is named by its labels together («فروردین ۱۴۰۵ / الف») or by each of them
            string[] Named(string label, string[] parts) => parts.Length > 1 ? [label, .. parts] : [label];
            (string, string)[] PairsOf(string[] named, params string[] values) => [.. named.SelectMany(l => values.Select(v => (l, v)))];
            if (items.Count > 0 && m.Format != "date")
            {
                // a measure shown as its share of the total is its share already
                var share = additive && m.Window is null && total is > 0 && items.Count > 1;
                var max = items.MaxBy(x => x.Value);
                var maxWhat = m.Agg is "count" or "sum" && m.Window is null ? what : m.Label;
                var (maxValue, maxShare) = (V(max.Value), share ? Fmt.Percent(max.Value / total!.Value) : null);
                var maxNamed = Named(max.Label, max.Parts);
                facts.Add(Of("max", $"بیشترین {maxWhat} مربوط به «{max.Label}» با {maxValue}{(maxShare is null ? "" : $" ({maxShare} از کل)")} است.", maxNamed,
                    maxShare is null ? PairsOf(maxNamed, maxValue) : PairsOf(maxNamed, maxValue, maxShare)));
                if (items.Count >= 3)
                {
                    var min = items.MinBy(x => x.Value);
                    var minNamed = Named(min.Label, min.Parts);
                    facts.Add(Of("min", $"کمترین مقدار مربوط به «{min.Label}» با {V(min.Value)} است.", minNamed, PairsOf(minNamed, V(min.Value))));
                }
                if (share && items.Count >= 5)
                {
                    var top3 = items.OrderByDescending(x => x.Value).Take(3).Sum(x => x.Value);
                    facts.Add(Of("concentration", $"سه مورد اول {Fmt.Percent(top3 / total!.Value)} از کل را تشکیل می‌دهند."));
                }
                if (items.Count >= 6)
                {
                    var values = items.Select(x => x.Value).ToList();
                    var odd = items.Select((x, i) => (x, z: Stats.RobustZ(x.Value, values.Where((_, j) => j != i).ToList())))
                        .Where(t => Math.Abs(t.z) >= 3.5).OrderByDescending(t => Math.Abs(t.z)).FirstOrDefault();
                    if (odd.x.Label is not null && odd.x.Label != max.Label)
                    {
                        var oddNamed = Named(odd.x.Label, odd.x.Parts);
                        facts.Add(Of("anomaly", $"«{odd.x.Label}» با {V(odd.x.Value)} به‌طور غیرعادی {(odd.z > 0 ? "بالاتر" : "پایین‌تر")} از بقیه است.", oddNamed, PairsOf(oddNamed, V(odd.x.Value))));
                    }
                }
                if (compare is not null)
                {
                    var changes = rows.Select(x => (Label: Labels(x, dims), Parts: Parts(x, dims), Change: D(x[m.Key + "Change"]))).Where(x => x.Change is not null).ToList();
                    if (changes.Count > 0)
                    {
                        var up = changes.MaxBy(x => x.Change!.Value);
                        var down = changes.MinBy(x => x.Change!.Value);
                        // the change is against the compared period: it belongs to the group and to that period
                        if (up.Change > 0)
                        {
                            var (named, change) = (Named(up.Label, up.Parts), Fmt.Change(up.Change!.Value));
                            facts.Add(Of("compare", $"بیشترین رشد نسبت به {compare}: «{up.Label}» ({change}).", [.. named, compare], PairsOf([.. named, compare], change), since: compare));
                        }
                        if (down.Change < 0 && down.Label != up.Label)
                        {
                            var (named, change) = (Named(down.Label, down.Parts), Fmt.Change(down.Change!.Value));
                            facts.Add(Of("compare", $"بیشترین افت: «{down.Label}» ({change}).", [.. named, compare], PairsOf([.. named, compare], change), since: compare));
                        }
                    }
                }
            }
            if (r.Truncated) facts.Add(Of("truncated", $"فقط {Periods.Fa(rows.Count)} مورد اول نمایش داده شده است.") with { Terms = [] });
        }
        if (compare is not null && D(r.Totals?[m.Key]) is { } t && D(r.Totals?[m.Key + "Prev"]) is { } p && p != 0)
        {
            var change = Fmt.Change((t - p) / Math.Abs(p));
            facts.Add(Of("compare", $"کل دوره نسبت به {compare} {change} داشته است.", [compare], [(compare, change)], since: compare));
        }
        return facts.Take(MaxFacts).ToList();
    }

    /// <summary>What a fact about a measure may name it by: its label and what it counts or sums.</summary>
    private static string[] TermsOf(ResultColumn m) => [.. new[] { m.Label, Subject(m) }.Where(x => x.Length > 0).Distinct()];

    private static string[] Parts(JsonObject row, List<ResultColumn> dims) => [.. dims.Select(d => row[d.Key + "Label"]?.ToString() ?? "")];

    /// <summary>What a count or a sum is of: «درخواست وام» for «تعداد درخواست وام», «مبلغ وام» for «مجموع مبلغ وام».</summary>
    private static string Subject(ResultColumn m)
    {
        if (m.Agg == "count" && m.Label.StartsWith("تعداد ", StringComparison.Ordinal)) return m.Label["تعداد ".Length..];
        if (m.Agg == "sum" && m.Label.StartsWith("مجموع ", StringComparison.Ordinal)) return m.Label["مجموع ".Length..];
        return m.Label;
    }

    private static string Labels(JsonObject row, List<ResultColumn> dims) =>
        string.Join(" / ", dims.Select(d => row[d.Key + "Label"]?.ToString() ?? ""));

    public static string Text(IEnumerable<Fact> facts) => string.Join(" ", facts.Select(f => f.Text));

    /// <summary>Whether two lists state the same facts — the same statements in the same order, which is all a model is given
    /// of them (a fact's own lists would compare by reference under the record's equality).</summary>
    public static bool Same(IReadOnlyList<Fact> a, IReadOnlyList<Fact> b) =>
        a.Select(f => (f.Kind, f.Text)).SequenceEqual(b.Select(f => (f.Kind, f.Text)));

    /// <summary>What the email of a scheduled delivery says of its sheets (<c>data.summary</c> of the notification, which
    /// <c>TemplateText.Summary</c> lays out): each sheet's title and period, the total of each measure with its change against
    /// the comparison period, and its deterministic narrative — all from the result as the recipient got it (their rows and
    /// masks), no number typed or written by a model. At most 10 sheets, 8 totals each and 1000 characters of narrative.</summary>
    public static JsonArray Summary(IEnumerable<ExportSheet> sheets)
    {
        var summary = new JsonArray();
        foreach (var sheet in sheets.Take(10))
        {
            var r = sheet.Result;
            var total = r.Totals ?? (r.Dimensions.Any() ? null : r.Rows.FirstOrDefault());
            var items = new JsonArray();
            foreach (var m in r.Measures.Where(m => !m.Masked && m.Format != "date" && m.Type != "date").Take(8))
            {
                if (D(total?[m.Key]) is not { } v) continue;
                var change = D(total![m.Key + "Change"]) is { } c ? $" ({Fmt.Change(c)})" : "";
                items.Add(new JsonObject { ["label"] = m.Label, ["value"] = Fmt.Value(v, m.Format, m.Unit) + change });
            }
            var period = r.Period?.Label is { } p ? p + (r.ComparePeriod?.Label is { } cp ? $" (در مقایسه با {cp})" : "") : null;
            var text = sheet.Narrative is { Length: > 1000 } n ? n[..1000] + "…" : sheet.Narrative;
            summary.Add(new JsonObject { ["title"] = sheet.Title, ["period"] = period, ["items"] = items, ["text"] = string.IsNullOrWhiteSpace(text) ? null : text });
        }
        return summary;
    }

    // ------------------------------------------------------------------------------------------ verified polishing
    /// <summary>True when <paramref name="text"/> keeps to the facts: their numbers only, each with the label, measure and
    /// direction it has there (<see cref="FactCheck"/>; <paramref name="advice"/> for recommendations).</summary>
    public static bool Verify(string text, IEnumerable<Fact> facts, bool advice = false) => FactCheck.Problem(text, [.. facts], advice) is null;

    /// <summary>Rewrites the facts as a short paragraph with the model; falls back to the deterministic text.</summary>
    public static async Task<NarrativeResult> Polish(IAiGateway ai, AiCaller caller, string title, List<Fact> facts, CancellationToken ct)
    {
        var plain = Text(facts);
        if (facts.Count == 0) return new NarrativeResult(facts, plain, false, null);
        var messages = new List<ChatMessage>
        {
            ChatMessage.System("""
                تو تحلیلگر داده‌های یک بانک هستی. از «واقعیت‌ها» یک خلاصهٔ روان و کوتاه (حداکثر چهار جمله) به فارسی بنویس.
                قواعد: هیچ عدد تازه‌ای نساز و محاسبه نکن؛ هر عدد را همان‌طور که در واقعیت‌ها آمده با رقم بنویس (نه با حروف، نه گردشده،
                نه با بزرگی یا واحد دیگر) و کنار همان شعبه، ماه، دوره یا سنجه‌ای بگذار که در واقعیت‌ها کنارش آمده؛ نسبت تازه مثل
                «دو برابر» یا «نیمی» نساز؛ افزایش و کاهش را همان‌طور که در واقعیت‌ها آمده بگو؛ چیزی حدس نزن؛ توصیهٔ بی‌پشتوانه نده؛
                فقط متن خلاصه را بنویس.
                """),
            ChatMessage.User($"عنوان گزارش: {title}\nواقعیت‌ها:\n" + string.Join("\n", facts.Select(f => "- " + f.Text))),
        };
        try
        {
            var r = await ai.Chat(new ChatRequest { Messages = messages, Temperature = 0.2, MaxTokens = 400 }, caller, ct);
            var text = r.Content.Trim();
            if (text.Length == 0 || text.Length > 1500) return new NarrativeResult(facts, plain, false, "پاسخ مدل قابل استفاده نبود.");
            if (!Verify(text, facts)) return new NarrativeResult(facts, plain, false, "متن مدل عدد، برچسب یا جهتی خارج از داده‌ها داشت و کنار گذاشته شد.");
            return new NarrativeResult(facts, text, true, null);
        }
        catch (AiUnavailableException) { return new NarrativeResult(facts, plain, false, "هوش مصنوعی در دسترس نیست."); }
        catch (AiBusyException) { return new NarrativeResult(facts, plain, false, "صف هوش مصنوعی پر است."); }
    }
}
