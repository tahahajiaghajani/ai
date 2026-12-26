using Raval.Core.Persian;
using Raval.Modules.Reports;

namespace Raval.Modules.Analytics;

/// <summary>A fitted exponential-smoothing model (additive errors, error-correction form).</summary>
public sealed record EtsFit(string Model, int Season, double Alpha, double Beta, double Gamma, double Phi, double Sigma, double Aic, double Rmse, double? Mape,
    double Level, double Trend, double[] Seasonals, double[] Fitted);

public sealed record ForecastValue(int Step, double Mean, double Lower80, double Upper80, double Lower95, double Upper95);

/// <summary>
/// Exponential smoothing for count series: simple (A,N,N), damped/linear trend (A,Ad,N) and Holt-Winters additive
/// seasonal (A,Ad,A), each fitted by a grid search on one-step-ahead squared error and chosen by AIC. Prediction
/// intervals use the variance of linear ETS models, σ²·(1 + Σ c_j²) with c_j = α + β·(φ + … + φʲ) + γ·[j mod m = 0].
/// </summary>
public static class Ets
{
    private static readonly double[] Alphas = Enumerable.Range(1, 19).Select(i => i * 0.05).ToArray();
    private static readonly double[] BetaShares = [0, 0.05, 0.1, 0.2, 0.35];
    private static readonly double[] GammaShares = [0, 0.05, 0.1, 0.2, 0.35, 0.6];
    private static readonly double[] Phis = [1.0, 0.98, 0.9];

    private sealed record Run(double Sse, int N, double Level, double Trend, double[] Season, double[] Fitted, double AbsPctSum, int AbsPctN);

    private static Run Filter(double[] y, int m, double alpha, double beta, double gamma, double phi, bool trend, bool seasonal)
    {
        var n = y.Length;
        var fitted = new double[n];
        Array.Fill(fitted, double.NaN);
        double level, b = 0;
        var season = new double[Math.Max(1, m)];
        int start;
        if (seasonal)
        {
            var first = y.Take(m).Average();
            var second = y.Skip(m).Take(m).Average();
            b = trend ? (second - first) / m : 0;
            for (var i = 0; i < m; i++) season[i] = y[i] - (first + b * (i - (m - 1) / 2.0));
            var mean = season.Average();
            for (var i = 0; i < m; i++) season[i] -= mean;
            level = first + b * (m - 1) / 2.0;
            start = m;
        }
        else
        {
            level = y[0];
            b = trend && n > 1 ? y[1] - y[0] : 0;
            start = 1;
        }
        double sse = 0, ape = 0;
        var apeN = 0;
        for (var t = start; t < n; t++)
        {
            var s = seasonal ? season[t % m] : 0;
            var yhat = level + phi * b + s;
            fitted[t] = yhat;
            var e = y[t] - yhat;
            sse += e * e;
            if (Math.Abs(y[t]) > 1e-9) { ape += Math.Abs(e / y[t]); apeN++; }
            var newLevel = level + phi * b + alpha * e;
            b = trend ? phi * b + beta * e : 0;
            if (seasonal) season[t % m] = s + gamma * e;
            level = newLevel;
        }
        return new Run(sse, n - start, level, b, season, fitted, ape, apeN);
    }

    /// <summary>Fits the best model for <paramref name="y"/> with season length <paramref name="m"/> (1 = none).</summary>
    public static EtsFit Fit(IReadOnlyList<double> series, int m)
    {
        var y = series.ToArray();
        var n = y.Length;
        if (n == 0) return new EtsFit("none", 1, 0, 0, 0, 1, 0, 0, 0, null, 0, 0, [0], []);
        if (n < 3) return new EtsFit("naive", 1, 1, 0, 0, 1, 0, 0, 0, null, y[^1], 0, [0], y.Select(_ => double.NaN).ToArray());
        EtsFit? best = null;
        void Consider(string name, bool trend, bool seasonal, int season)
        {
            Run? bestRun = null;
            (double A, double B, double G, double P) bestParams = default;
            foreach (var a in Alphas)
                foreach (var bs in trend ? BetaShares : [0])
                    foreach (var gs in seasonal ? GammaShares : [0])
                        foreach (var phi in trend ? Phis : [1.0])
                        {
                            var b = bs * a;
                            var g = gs * (1 - a);
                            var r = Filter(y, season, a, b, g, phi, trend, seasonal);
                            if (r.N <= 0) continue;
                            if (bestRun is null || r.Sse < bestRun.Sse) { bestRun = r; bestParams = (a, b, g, phi); }
                        }
            if (bestRun is null) return;
            var k = 1 + (trend ? 2 : 0) + (seasonal ? season : 0) + (trend ? 1 : 0) + (seasonal ? 1 : 0);
            var effN = bestRun.N;
            var mse = Math.Max(bestRun.Sse / effN, 1e-12);
            var aic = effN * Math.Log(mse) + 2 * k + (effN - k - 1 > 0 ? 2.0 * k * (k + 1) / (effN - k - 1) : 1000);
            var fit = new EtsFit(name, seasonal ? season : 1, bestParams.A, bestParams.B, bestParams.G, bestParams.P, Math.Sqrt(mse), aic, Math.Sqrt(mse),
                bestRun.AbsPctN > 0 ? bestRun.AbsPctSum / bestRun.AbsPctN : null, bestRun.Level, bestRun.Trend, bestRun.Season, bestRun.Fitted);
            if (best is null || fit.Aic < best.Aic) best = fit;
        }
        Consider("ANN", false, false, 1);
        if (n >= 6) Consider("AAdN", true, false, 1);
        if (m > 1 && n >= 2 * m + 2) Consider("AAdA", true, true, m);
        if (m > 1 && n >= 2 * m + 2) Consider("ANA", false, true, m);
        return best!;
    }

    /// <summary>
    /// Point forecasts and 80%/95% intervals for <paramref name="h"/> steps after the last observation. For count series
    /// (<paramref name="counts"/>) the spread is never narrower than Poisson noise (variance ≥ mean), so a near-perfect
    /// in-sample fit, or too little history to estimate σ, does not claim certainty.
    /// </summary>
    public static List<ForecastValue> Forecast(EtsFit fit, int n, int h, bool nonNegative = true, bool counts = false)
    {
        var list = new List<ForecastValue>();
        var (trend, seasonal) = Shape(fit);
        double phiSum = 0, varSum = 0;
        for (var step = 1; step <= h; step++)
        {
            phiSum += Math.Pow(fit.Phi, step);
            var s = seasonal ? fit.Seasonals[(n - 1 + step) % fit.Season] : 0;
            var mean = fit.Level + (trend ? phiSum * fit.Trend : 0) + s;
            if (step > 1)
            {
                var c = C(fit, step - 1, trend, seasonal);
                varSum += c * c;
            }
            var sd = fit.Sigma * Math.Sqrt(1 + varSum);
            if (counts) sd = Math.Max(sd, Math.Sqrt(Math.Max(mean, 0)));
            double Clamp(double v) => nonNegative ? Math.Max(0, v) : v;
            list.Add(new ForecastValue(step, Clamp(mean), Clamp(mean - Z80 * sd), Clamp(mean + Z80 * sd), Clamp(mean - Z95 * sd), Clamp(mean + Z95 * sd)));
        }
        return list;
    }

    /// <summary>
    /// The total of the next <paramref name="h"/> steps with its intervals. Summing per-step bounds would overstate
    /// the spread; an error at step i also moves every later step through c_j, so Var = σ²·Σᵢ (1 + c₁ + … + c_{h−i})²,
    /// and for counts at least the Poisson variance (the total's mean).
    /// </summary>
    public static ForecastValue Total(EtsFit fit, int n, int h, bool counts = true)
    {
        var mean = Forecast(fit, n, h).Sum(v => v.Mean);
        var (trend, seasonal) = Shape(fit);
        var prefix = new double[Math.Max(h, 1)];
        for (var j = 1; j < h; j++) prefix[j] = prefix[j - 1] + C(fit, j, trend, seasonal);
        var variance = 0.0;
        for (var i = 1; i <= h; i++) variance += Math.Pow(1 + prefix[h - i], 2);
        var sd = fit.Sigma * Math.Sqrt(variance);
        if (counts) sd = Math.Max(sd, Math.Sqrt(Math.Max(mean, 0)));
        return new ForecastValue(h, mean, Math.Max(0, mean - Z80 * sd), mean + Z80 * sd, Math.Max(0, mean - Z95 * sd), mean + Z95 * sd);
    }

    private const double Z80 = 1.2816, Z95 = 1.96;

    private static (bool Trend, bool Seasonal) Shape(EtsFit fit) =>
        (fit.Model.StartsWith("AA", StringComparison.Ordinal), fit.Model.EndsWith('A') && fit.Season > 1);

    /// <summary>c_j = α + β·(φ + … + φʲ) + γ·[j mod m = 0]: how much an error moves the forecast j steps later.</summary>
    private static double C(EtsFit fit, int j, bool trend, bool seasonal)
    {
        var phij = 0.0;
        for (var k = 1; k <= j; k++) phij += Math.Pow(fit.Phi, k);
        return fit.Alpha + (trend ? fit.Beta * phij : 0) + (seasonal && j % fit.Season == 0 ? fit.Gamma : 0);
    }

    public static string ModelName(EtsFit f) => f.Model switch
    {
        "ANN" => "هموارسازی نمایی ساده",
        "AAdN" => f.Phi < 1 ? "هولت با روند میرا" : "هولت (روند خطی)",
        "AAdA" => "هولت-وینترز فصلی (جمعی)",
        "ANA" => "هموارسازی فصلی بدون روند",
        "naive" => "آخرین مقدار (دادهٔ کم)",
        _ => f.Model,
    };
}

public sealed record AnomalyPoint(string Metric, DateTime Day, double Value, double Baseline, double Z, string Direction, string Severity);

/// <summary>
/// Robust anomaly detection on daily counts (cases, tasks, records): each day against the same weekday of the previous
/// eight weeks (or the previous 28 days when there is too little history), robust z = 0.6745·(x − median)/MAD; |z| ≥ 3.5
/// is unusual, ≥ 6 critical. A count must also be improbable for a Poisson count at the baseline's rate (p &lt; 0.001,
/// critical p &lt; 10⁻⁶): on a quiet process a day with one to three cases is chance, whatever the robust z of a few zeros says.
/// <para>
/// By the business calendar (<see cref="BusinessCalendar"/>), an official holiday is neither an unusual day nor a day to
/// compare with: its weekday's work did not happen. Nor is the first working day after a holiday that fell on a working
/// weekday a day to compare with — it takes in the work the holiday held back, so only a drop is unusual there. With too
/// little history, a working day is compared with the working days before it and a day off with the days off.
/// </para>
/// </summary>
public static class AnomalyDetector
{
    public const double Threshold = 3.5;
    private const double Unusual = 1e-3, Rare = 1e-6;
    /// <summary>The least daily rate a baseline is read as (eight quiet weeks do not prove that a day never has a case).</summary>
    private const double MinRate = 0.5;

    /// <param name="series">daily counts, a point a day (its start: Tehran midnight), oldest first</param>
    /// <param name="lastDays">how many of the last days to check</param>
    /// <param name="calendar">the working weekdays and official holidays; without it every day is a working day</param>
    public static List<AnomalyPoint> Scan(string metric, IReadOnlyList<(DateTime Day, double Value)> series, int lastDays, BusinessCalendar? calendar = null)
    {
        var kinds = series.Select(p => calendar is null ? DayKind.Working : KindOf(calendar, Jalali.ToTehran(p.Day).Date)).ToList();
        bool Typical(int k) => kinds[k] is DayKind.Working or DayKind.Off;
        static bool Working(DayKind kind) => kind is DayKind.Working or DayKind.AfterHoliday;
        var result = new List<AnomalyPoint>();
        for (var i = Math.Max(0, series.Count - lastDays); i < series.Count; i++)
        {
            if (kinds[i] == DayKind.Holiday) continue;
            var (day, value) = series[i];
            var sameWeekday = new List<double>();
            for (var k = i - 7; k >= 0 && sameWeekday.Count < 8; k -= 7)
                if (Typical(k)) sameWeekday.Add(series[k].Value);
            var first = Math.Max(0, i - 28);
            var baseline = sameWeekday.Count >= 4 ? sameWeekday
                : Enumerable.Range(first, i - first).Where(k => Typical(k) && Working(kinds[k]) == Working(kinds[i])).Select(k => series[k].Value).ToList();
            if (baseline.Count < 7 && sameWeekday.Count < 4) continue;
            var z = Stats.RobustZ(value, baseline);
            if (Math.Abs(z) < Threshold) continue;
            // the first working day after a holiday takes in the work the holiday held back
            if (kinds[i] == DayKind.AfterHoliday && z > 0) continue;
            var rate = Math.Max(MinRate, Math.Max(baseline.Average(), Stats.Median(baseline)));
            var p = Stats.PoissonTail((int)Math.Round(value), rate, upper: z > 0);
            if (p >= Unusual) continue;
            result.Add(new AnomalyPoint(metric, day, value, Math.Round(Stats.Median(baseline), 2), Math.Round(Math.Clamp(z, -99, 99), 2),
                z > 0 ? "up" : "down", Math.Abs(z) >= 6 && p < Rare ? "critical" : "warning"));
        }
        return result;
    }

    private enum DayKind { Working, Off, Holiday, AfterHoliday }

    /// <summary>A Tehran date by the calendar: an official holiday, a day off (the weekend), the first working day after a
    /// holiday that fell on a working weekday, or another working day.</summary>
    private static DayKind KindOf(BusinessCalendar calendar, DateTime local)
    {
        if (calendar.IsHoliday(local)) return DayKind.Holiday;
        if (!calendar.IsWorkDay(local)) return DayKind.Off;
        for (var (d, guard) = (local.AddDays(-1), 0); !calendar.IsWorkDay(d) && guard < 60; d = d.AddDays(-1), guard++)
            if (calendar.IsHoliday(d) && calendar.IsWorkWeekday(d)) return DayKind.AfterHoliday;
        return DayKind.Working;
    }
}
