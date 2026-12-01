using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Raval.LoadTest;

/// <summary>
/// Log-bucketed histogram: buckets grow by 1 % from 0.01 (ms, or any unit) up to ~10^8, so percentiles are within
/// 1 % of the true value at any scale; count, sum, min and max are exact. Thread-safe.
/// </summary>
public sealed class Histogram
{
    private const double Base = 0.01;
    private static readonly double LogGrowth = Math.Log(1.01);
    private const int Buckets = 2600;
    private readonly long[] _counts = new long[Buckets];
    private long _n;
    private double _sum;
    private double _min = double.MaxValue;
    private double _max;

    private static int Index(double v)
    {
        if (v <= Base) return 0;
        var i = (int)Math.Ceiling(Math.Log(v / Base) / LogGrowth);
        return Math.Clamp(i, 0, Buckets - 1);
    }

    private static double Upper(int i) => Base * Math.Exp(i * LogGrowth);

    public void Add(double v)
    {
        if (double.IsNaN(v) || v < 0) v = 0;
        lock (_counts)
        {
            _counts[Index(v)]++;
            _n++;
            _sum += v;
            if (v < _min) _min = v;
            if (v > _max) _max = v;
        }
    }

    public void Merge(Histogram other)
    {
        lock (other._counts)
            lock (_counts)
            {
                for (var i = 0; i < Buckets; i++) _counts[i] += other._counts[i];
                _n += other._n;
                _sum += other._sum;
                if (other._n > 0)
                {
                    _min = Math.Min(_min, other._min);
                    _max = Math.Max(_max, other._max);
                }
            }
    }

    public long Count { get { lock (_counts) return _n; } }
    public double Mean { get { lock (_counts) return _n == 0 ? 0 : _sum / _n; } }
    public double Max { get { lock (_counts) return _n == 0 ? 0 : _max; } }
    public double Min { get { lock (_counts) return _n == 0 ? 0 : _min; } }
    public double Sum { get { lock (_counts) return _sum; } }

    /// <summary>Value at percentile <paramref name="p"/> (0–100): the bucket's upper bound, capped by the exact max.</summary>
    public double Pct(double p)
    {
        lock (_counts)
        {
            if (_n == 0) return 0;
            var rank = (long)Math.Ceiling(p / 100.0 * _n);
            if (rank < 1) rank = 1;
            long seen = 0;
            for (var i = 0; i < Buckets; i++)
            {
                seen += _counts[i];
                if (seen >= rank) return Math.Min(Upper(i), _max);
            }
            return _max;
        }
    }
}

/// <summary>Everything a run measures: request latency by endpoint group and status, latency per time window,
/// named counters and named value distributions.</summary>
public sealed class Metrics
{
    public DateTime Start { get; private set; } = DateTime.UtcNow;
    public int WindowSeconds { get; init; } = 15;
    private readonly ConcurrentDictionary<(string Group, string Status), Histogram> _requests = new();
    private readonly ConcurrentDictionary<(string Scope, int Window), Histogram> _windows = new();
    private readonly ConcurrentDictionary<(string Scope, int Window), long> _windowErrors = new();
    private readonly ConcurrentDictionary<string, long> _counters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Histogram> _values = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _notes = new();

    public void Restart() => Start = DateTime.UtcNow;

    public static bool IsOk(string status) => status.Length == 3 && status[0] == '2';

    /// <summary>Statuses that are the expected answer of a guarded endpoint (conflicts on a contested task, AI busy).</summary>
    public static bool IsExpected(string status) => status is "409" or "429" or "423";

    public void Request(string group, string status, double ms)
    {
        _requests.GetOrAdd((group, status), _ => new Histogram()).Add(ms);
        var w = (int)((DateTime.UtcNow - Start).TotalSeconds / WindowSeconds);
        var scope = group.StartsWith("ai.", StringComparison.Ordinal) ? "ai" : group.StartsWith("probe.", StringComparison.Ordinal) ? "probe" : "office";
        _windows.GetOrAdd((scope, w), _ => new Histogram()).Add(ms);
        if (!IsOk(status) && !IsExpected(status)) _windowErrors.AddOrUpdate((scope, w), 1, (_, v) => v + 1);
    }

    public void Count(string name, long n = 1) => _counters.AddOrUpdate(name, n, (_, v) => v + n);
    public long Counter(string name) => _counters.GetValueOrDefault(name);
    public void Value(string name, double v) => _values.GetOrAdd(name, _ => new Histogram()).Add(v);
    public Histogram? Values(string name) => _values.GetValueOrDefault(name);
    public void Note(string s) { if (_notes.Count < 200) _notes.Enqueue(s); }

    public IEnumerable<KeyValuePair<(string Group, string Status), Histogram>> Requests => _requests;

    // ------------------------------------------------------------------------------------------------ report

    private static string F(double v) => v >= 100 ? v.ToString("0", CultureInfo.InvariantCulture) : v.ToString("0.0", CultureInfo.InvariantCulture);

    public string Table(double seconds)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{"group",-24} {"n",7} {"rps",6} {"ok",7} {"errors by status",-30} {"p50",7} {"p95",7} {"p99",7} {"max",8}  (ms, 2xx only)");
        foreach (var g in _requests.Keys.Select(k => k.Group).Distinct().OrderBy(x => x, StringComparer.Ordinal))
        {
            var rows = _requests.Where(k => k.Key.Group == g).ToList();
            var all = rows.Sum(r => r.Value.Count);
            var ok = new Histogram();
            foreach (var r in rows.Where(r => IsOk(r.Key.Status))) ok.Merge(r.Value);
            var errs = string.Join(" ", rows.Where(r => !IsOk(r.Key.Status)).OrderBy(r => r.Key.Status).Select(r => $"{r.Key.Status}:{r.Value.Count}"));
            sb.AppendLine($"{g,-24} {all,7} {all / Math.Max(1, seconds),6:0.0} {ok.Count,7} {errs,-30} {F(ok.Pct(50)),7} {F(ok.Pct(95)),7} {F(ok.Pct(99)),7} {F(ok.Max),8}");
        }
        return sb.ToString();
    }

    public string Timeline()
    {
        var sb = new StringBuilder();
        foreach (var scope in _windows.Keys.Select(k => k.Scope).Distinct().OrderBy(x => x))
        {
            sb.AppendLine($"latency over time ({scope}, {WindowSeconds}s windows): window-start n p50 p95 p99 max errors");
            foreach (var (key, h) in _windows.Where(w => w.Key.Scope == scope).OrderBy(w => w.Key.Window))
                sb.AppendLine($"  t+{key.Window * WindowSeconds,4}s {h.Count,6} {F(h.Pct(50)),7} {F(h.Pct(95)),7} {F(h.Pct(99)),7} {F(h.Max),8} {_windowErrors.GetValueOrDefault(key),5}");
        }
        return sb.ToString();
    }

    public string CountersText()
    {
        var sb = new StringBuilder();
        foreach (var (k, v) in _counters.OrderBy(k => k.Key, StringComparer.Ordinal)) sb.AppendLine($"  {k,-48} {v}");
        foreach (var (k, h) in _values.OrderBy(k => k.Key, StringComparer.Ordinal))
            sb.AppendLine($"  {k,-48} n={h.Count} mean={F(h.Mean)} p50={F(h.Pct(50))} p95={F(h.Pct(95))} max={F(h.Max)}");
        if (!_notes.IsEmpty)
        {
            sb.AppendLine("  notes:");
            foreach (var n in _notes.Take(40)) sb.AppendLine("    " + n);
        }
        return sb.ToString();
    }

    public JsonObject ToJson(double seconds)
    {
        var groups = new JsonObject();
        foreach (var g in _requests.Keys.Select(k => k.Group).Distinct().OrderBy(x => x, StringComparer.Ordinal))
        {
            var rows = _requests.Where(k => k.Key.Group == g).ToList();
            var ok = new Histogram();
            foreach (var r in rows.Where(r => IsOk(r.Key.Status))) ok.Merge(r.Value);
            var statuses = new JsonObject();
            foreach (var r in rows.OrderBy(r => r.Key.Status)) statuses[r.Key.Status] = r.Value.Count;
            groups[g] = new JsonObject
            {
                ["n"] = rows.Sum(r => r.Value.Count),
                ["rps"] = Math.Round(rows.Sum(r => r.Value.Count) / Math.Max(1, seconds), 2),
                ["status"] = statuses,
                ["p50"] = Math.Round(ok.Pct(50), 1), ["p95"] = Math.Round(ok.Pct(95), 1), ["p99"] = Math.Round(ok.Pct(99), 1), ["max"] = Math.Round(ok.Max, 1),
            };
        }
        var counters = new JsonObject();
        foreach (var (k, v) in _counters.OrderBy(k => k.Key, StringComparer.Ordinal)) counters[k] = v;
        var values = new JsonObject();
        foreach (var (k, h) in _values.OrderBy(k => k.Key, StringComparer.Ordinal))
            values[k] = new JsonObject { ["n"] = h.Count, ["mean"] = Math.Round(h.Mean, 1), ["p50"] = Math.Round(h.Pct(50), 1), ["p95"] = Math.Round(h.Pct(95), 1), ["max"] = Math.Round(h.Max, 1) };
        var windows = new JsonArray();
        foreach (var (key, h) in _windows.OrderBy(w => w.Key.Scope).ThenBy(w => w.Key.Window))
            windows.Add(new JsonObject
            {
                ["scope"] = key.Scope, ["t"] = key.Window * WindowSeconds, ["n"] = h.Count, ["p50"] = Math.Round(h.Pct(50), 1),
                ["p95"] = Math.Round(h.Pct(95), 1), ["p99"] = Math.Round(h.Pct(99), 1), ["errors"] = _windowErrors.GetValueOrDefault(key),
            });
        return new JsonObject { ["groups"] = groups, ["counters"] = counters, ["values"] = values, ["windows"] = windows };
    }
}
