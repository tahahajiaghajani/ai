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

    /// <summary>Point forecasts and 80%/95% intervals for <paramref name="h"/> steps after the last observation.</summary>
    public static List<ForecastValue> Forecast(EtsFit fit, int n, int h, bool nonNegative = true)
    {
        var list = new List<ForecastValue>();
        var seasonal = fit.Model.EndsWith('A') && fit.Season > 1;
        var trend = fit.Model.StartsWith("AA", StringComparison.Ordinal);
        double phiSum = 0, varSum = 0;
        for (var step = 1; step <= h; step++)
        {
            phiSum += Math.Pow(fit.Phi, step);
            var s = seasonal ? fit.Seasonals[(n - 1 + step) % fit.Season] : 0;
            var mean = fit.Level + (trend ? phiSum * fit.Trend : 0) + s;
            if (step > 1)
            {
                var j = step - 1;
                var phij = 0.0;
                for (var k = 1; k <= j; k++) phij += Math.Pow(fit.Phi, k);
                var c = fit.Alpha + (trend ? fit.Beta * phij : 0) + (seasonal && j % fit.Season == 0 ? fit.Gamma : 0);
                varSum += c * c;
            }
            var sd = fit.Sigma * Math.Sqrt(1 + varSum);
            double Clamp(double v) => nonNegative ? Math.Max(0, v) : v;
            list.Add(new ForecastValue(step, Clamp(mean), Clamp(mean - 1.2816 * sd), Clamp(mean + 1.2816 * sd), Clamp(mean - 1.96 * sd), Clamp(mean + 1.96 * sd)));
        }
        return list;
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
/// Robust anomaly detection on daily metrics: each day against the same weekday of the previous eight weeks (or the
/// previous 28 days when there is too little history), robust z = 0.6745·(x − median)/MAD; |z| ≥ 3.5 is unusual,
/// ≥ 6 critical.
/// </summary>
public static class AnomalyDetector
{
    public const double Threshold = 3.5;

    public static List<AnomalyPoint> Scan(string metric, IReadOnlyList<(DateTime Day, double Value)> series, int lastDays)
    {
        var result = new List<AnomalyPoint>();
        for (var i = Math.Max(0, series.Count - lastDays); i < series.Count; i++)
        {
            var (day, value) = series[i];
            var sameWeekday = new List<double>();
            for (var k = i - 7; k >= 0 && sameWeekday.Count < 8; k -= 7) sameWeekday.Add(series[k].Value);
            var baseline = sameWeekday.Count >= 4 ? sameWeekday : series.Skip(Math.Max(0, i - 28)).Take(i - Math.Max(0, i - 28)).Select(x => x.Value).ToList();
            if (baseline.Count < 7 && sameWeekday.Count < 4) continue;
            var z = Stats.RobustZ(value, baseline);
            if (Math.Abs(z) < Threshold) continue;
            result.Add(new AnomalyPoint(metric, day, value, Math.Round(Stats.Median(baseline), 2), Math.Round(Math.Clamp(z, -99, 99), 2),
                z > 0 ? "up" : "down", Math.Abs(z) >= 6 ? "critical" : "warning"));
        }
        return result;
    }
}
