using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Ai;
using Raval.Core.Persian;

namespace Raval.Modules.Reports;

/// <summary>One deterministic statement about a result, with the numbers it states.</summary>
public sealed record Fact(string Kind, string Text);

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
/// by the model: the polished text is accepted only when every number in it appears in the facts.
/// </summary>
public static partial class Narrative
{
    private const int MaxFacts = 7;

    private static double? D(JsonNode? n) => ReportEngine.Num(n) is decimal d ? (double)d : null;

    public static List<Fact> Facts(QueryResult r, QuerySpec spec)
    {
        var facts = new List<Fact>();
        var measures = r.Measures.ToList();
        if (measures.Count == 0)
        {
            facts.Add(new Fact("rows", $"{Periods.Fa(r.Rows.Count)} ردیف از «{r.DatasetLabel}» فهرست شد{(r.Truncated ? " (فقط بخشی از ردیف‌ها)" : "")}."));
            return facts;
        }
        var m = measures[0];
        string V(double v) => m.Format == "date" ? "" : Fmt.Value(v, m.Format, m.Unit);
        var dims = r.Dimensions.ToList();
        var rows = r.Rows.Where(x => x["isOther"] is null).ToList();
        var period = r.Period is null ? "" : $" در {r.Period.Label}";

        if (dims.Count == 0)
        {
            foreach (var mm in measures)
            {
                if (mm.Format == "date") continue;
                var v = D(rows.FirstOrDefault()?[mm.Key]);
                if (v is null) { facts.Add(new Fact("empty", $"برای «{mm.Label}»{period} داده‌ای نیست.")); continue; }
                facts.Add(new Fact("value", $"{mm.Label}{period}: {Fmt.Value(v.Value, mm.Format, mm.Unit)}."));
                var prev = D(rows.FirstOrDefault()?[mm.Key + "Prev"]);
                if (prev is not null && r.ComparePeriod is not null)
                    facts.Add(new Fact("compare", prev.Value == 0
                        ? $"در {r.ComparePeriod.Label} مقدار آن صفر بود."
                        : $"نسبت به {r.ComparePeriod.Label} ({Fmt.Value(prev.Value, mm.Format, mm.Unit)})، {Fmt.Change((v.Value - prev.Value) / Math.Abs(prev.Value))} داشته است."));
            }
            return facts.Take(MaxFacts).ToList();
        }

        var total = D(r.Totals?[m.Key]);
        var additive = Aggregations.Additive(m.Agg ?? "");
        var timeIdx = dims.FindIndex(c => Buckets.IsContinuous(c.Bucket));
        // a time dimension ranked by a measure («۵ روز با بیشترین …») is read as categories, not as a series
        if (timeIdx >= 0 && spec.Sort.Count > 0 && QueryCompiler.SortPosition(spec, spec.Sort[0].By) > spec.Dimensions.Count) timeIdx = -1;
        // a series states the measure's value per bucket: counts and sums add up over the other dimension, but an average,
        // median, extreme or distinct count of groups is not the bucket's value — such results are read cell by cell
        if (timeIdx >= 0 && dims.Count > 1 && !additive) timeIdx = -1;
        if (rows.Count == 0)
        {
            facts.Add(new Fact("empty", $"برای این گزارش{period} داده‌ای پیدا نشد."));
            return facts;
        }
        var what = Subject(m);
        if (total is not null && m.Format != "date")
            facts.Add(new Fact("total", m.Agg switch
            {
                "count" => $"تعداد کل {what}{period}: {V(total.Value)}.",
                "sum" => $"جمع کل {what}{period}: {V(total.Value)}.",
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
                facts.Add(new Fact("partial", $"{all[^1].Label} هنوز تمام نشده است ({V(all[^1].Value)} تا امروز) و در روند حساب نشده است."));
            if (series.Count >= 2)
            {
                var first = series[0];
                var last = series[^1];
                if (first.Value != 0)
                    facts.Add(new Fact("change", $"از {V(first.Value)} در {first.Label} به {V(last.Value)} در {last.Label} رسیده است ({Fmt.Change((last.Value - first.Value) / Math.Abs(first.Value))})."));
                var (slope, _, r2) = Stats.Trend(series.Select(x => x.Value).ToList());
                var mean = series.Average(x => x.Value);
                if (series.Count >= 4 && mean != 0 && r2 >= 0.3 && Math.Abs(slope / mean) >= 0.02)
                    facts.Add(new Fact("trend", $"روند {(slope > 0 ? "افزایشی" : "کاهشی")} است: به‌طور میانگین در هر {Buckets.Name(dims[timeIdx].Bucket!)} حدود {Fmt.Percent(Math.Abs(slope / mean))} {(slope > 0 ? "افزایش" : "کاهش")}."));
                else if (series.Count >= 4)
                    facts.Add(new Fact("trend", "روند مشخص افزایشی یا کاهشی دیده نمی‌شود."));
                var peak = series.MaxBy(x => x.Value);
                facts.Add(new Fact("max", $"بیشترین مقدار در {peak.Label} ({V(peak.Value)}) بوده است."));
                var prev = series[^2];
                if (prev.Value != 0)
                    facts.Add(new Fact("last", $"{last.Label} نسبت به {prev.Label} {Fmt.Change((last.Value - prev.Value) / Math.Abs(prev.Value))} داشته است."));
                if (series.Count >= 8)
                {
                    var values = series.Select(x => x.Value).ToList();
                    var odd = series.Select((x, i) => (x, z: Stats.RobustZ(x.Value, values.Where((_, j) => j != i).ToList())))
                        .Where(t => Math.Abs(t.z) >= 3.5).OrderByDescending(t => Math.Abs(t.z)).FirstOrDefault();
                    if (odd.x.Label is not null)
                        facts.Add(new Fact("anomaly", $"مقدار {odd.x.Label} ({V(odd.x.Value)}) به‌طور غیرعادی {(odd.z > 0 ? "بالا" : "پایین")} است."));
                }
            }
            if (dims.Count == 2 && additive)
            {
                var ok = dims[1 - timeIdx].Key;
                var groups = rows.GroupBy(x => x[ok + "Label"]?.ToString() ?? "").Select(g => (Label: g.Key, Sum: g.Sum(x => D(x[m.Key]) ?? 0))).OrderByDescending(x => x.Sum).ToList();
                var sum = groups.Sum(x => x.Sum);
                if (groups.Count >= 2 && sum > 0)
                    facts.Add(new Fact("share", $"«{groups[0].Label}» با {Fmt.Percent(groups[0].Sum / sum)} بیشترین سهم را دارد."));
            }
        }
        else
        {
            var dk = dims[0].Key;
            var items = rows.Select(x => (Label: Labels(x, dims), Value: D(x[m.Key]))).Where(x => x.Value is not null).Select(x => (x.Label, Value: x.Value!.Value)).ToList();
            if (items.Count > 0 && m.Format != "date")
            {
                var share = additive && total is > 0 && items.Count > 1;
                var max = items.MaxBy(x => x.Value);
                var maxWhat = m.Agg is "count" or "sum" ? what : m.Label;
                facts.Add(new Fact("max", $"بیشترین {maxWhat} مربوط به «{max.Label}» با {V(max.Value)}{(share ? $" ({Fmt.Percent(max.Value / total!.Value)} از کل)" : "")} است."));
                if (items.Count >= 3)
                {
                    var min = items.MinBy(x => x.Value);
                    facts.Add(new Fact("min", $"کمترین مقدار مربوط به «{min.Label}» با {V(min.Value)} است."));
                }
                if (share && items.Count >= 5)
                {
                    var top3 = items.OrderByDescending(x => x.Value).Take(3).Sum(x => x.Value);
                    facts.Add(new Fact("concentration", $"سه مورد اول {Fmt.Percent(top3 / total!.Value)} از کل را تشکیل می‌دهند."));
                }
                if (items.Count >= 6)
                {
                    var values = items.Select(x => x.Value).ToList();
                    var odd = items.Select((x, i) => (x, z: Stats.RobustZ(x.Value, values.Where((_, j) => j != i).ToList())))
                        .Where(t => Math.Abs(t.z) >= 3.5).OrderByDescending(t => Math.Abs(t.z)).FirstOrDefault();
                    if (odd.x.Label is not null && odd.x.Label != max.Label)
                        facts.Add(new Fact("anomaly", $"«{odd.x.Label}» با {V(odd.x.Value)} به‌طور غیرعادی {(odd.z > 0 ? "بالاتر" : "پایین‌تر")} از بقیه است."));
                }
                if (r.ComparePeriod is not null)
                {
                    var changes = rows.Select(x => (Label: Labels(x, dims), Change: D(x[m.Key + "Change"]))).Where(x => x.Change is not null).ToList();
                    if (changes.Count > 0)
                    {
                        var up = changes.MaxBy(x => x.Change!.Value);
                        var down = changes.MinBy(x => x.Change!.Value);
                        if (up.Change > 0) facts.Add(new Fact("compare", $"بیشترین رشد نسبت به {r.ComparePeriod.Label}: «{up.Label}» ({Fmt.Change(up.Change!.Value)})."));
                        if (down.Change < 0 && down.Label != up.Label) facts.Add(new Fact("compare", $"بیشترین افت: «{down.Label}» ({Fmt.Change(down.Change!.Value)})."));
                    }
                }
            }
            if (r.Truncated) facts.Add(new Fact("truncated", $"فقط {Periods.Fa(rows.Count)} مورد اول نمایش داده شده است."));
        }
        if (r.ComparePeriod is not null && D(r.Totals?[m.Key]) is { } t && D(r.Totals?[m.Key + "Prev"]) is { } p && p != 0)
            facts.Add(new Fact("compare", $"کل دوره نسبت به {r.ComparePeriod.Label} {Fmt.Change((t - p) / Math.Abs(p))} داشته است."));
        return facts.Take(MaxFacts).ToList();
    }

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

    // ------------------------------------------------------------------------------------------ verified polishing
    [GeneratedRegex(@"[0-9۰-۹٠-٩]+(?:[٬,][0-9۰-۹٠-٩]{3})*(?:[٫.][0-9۰-۹٠-٩]+)?")] private static partial Regex NumberRegex();

    /// <summary>Numbers written in a text, normalised ("۱٬۲۳۴٫۵" → "1234.5").</summary>
    public static HashSet<string> NumbersIn(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in NumberRegex().Matches(text))
        {
            var s = PersianText.ToLatinDigits(m.Value).Replace("٬", "").Replace(",", "").Replace('٫', '.');
            if (decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d)) set.Add(d.ToString(CultureInfo.InvariantCulture));
        }
        return set;
    }

    /// <summary>True when every number in <paramref name="text"/> also appears in the facts.</summary>
    public static bool Verify(string text, IEnumerable<Fact> facts)
    {
        var allowed = NumbersIn(Text(facts));
        return NumbersIn(text).All(allowed.Contains);
    }

    /// <summary>Rewrites the facts as a short paragraph with the model; falls back to the deterministic text.</summary>
    public static async Task<NarrativeResult> Polish(IAiGateway ai, AiCaller caller, string title, List<Fact> facts, CancellationToken ct)
    {
        var plain = Text(facts);
        if (facts.Count == 0) return new NarrativeResult(facts, plain, false, null);
        var messages = new List<ChatMessage>
        {
            ChatMessage.System("""
                تو تحلیلگر داده‌های یک بانک هستی. از «واقعیت‌ها» یک خلاصهٔ روان و کوتاه (حداکثر چهار جمله) به فارسی بنویس.
                قواعد: هیچ عدد تازه‌ای نساز و محاسبه نکن؛ هر عددی می‌نویسی باید دقیقاً همان عدد واقعیت‌ها باشد؛ چیزی حدس نزن؛
                توصیهٔ بی‌پشتوانه نده؛ فقط متن خلاصه را بنویس.
                """),
            ChatMessage.User($"عنوان گزارش: {title}\nواقعیت‌ها:\n" + string.Join("\n", facts.Select(f => "- " + f.Text))),
        };
        try
        {
            var r = await ai.Chat(new ChatRequest { Messages = messages, Temperature = 0.2, MaxTokens = 400 }, caller, ct);
            var text = r.Content.Trim();
            if (text.Length == 0 || text.Length > 1500) return new NarrativeResult(facts, plain, false, "پاسخ مدل قابل استفاده نبود.");
            if (!Verify(text, facts)) return new NarrativeResult(facts, plain, false, "متن مدل عددی خارج از داده‌ها داشت و کنار گذاشته شد.");
            return new NarrativeResult(facts, text, true, null);
        }
        catch (AiUnavailableException) { return new NarrativeResult(facts, plain, false, "هوش مصنوعی در دسترس نیست."); }
        catch (AiBusyException) { return new NarrativeResult(facts, plain, false, "صف هوش مصنوعی پر است."); }
    }
}
