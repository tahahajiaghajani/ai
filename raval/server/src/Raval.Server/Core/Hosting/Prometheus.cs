using System.Globalization;
using System.Text;

namespace Raval.Core.Hosting;

/// <summary>
/// The Prometheus text exposition format (version 0.0.4), which Prometheus, Zabbix (HTTP agent + Prometheus
/// preprocessing), PRTG and Grafana Agent read: one "# HELP" and "# TYPE" line per metric family, then one line per
/// sample, <c>name{label="value"} 1.5</c>. Label values are escaped (backslash, quote, line feed); numbers use the
/// invariant culture (NaN, +Inf, -Inf as the format names them). All lines of a family are written in one group, as
/// the format requires (and OpenMetrics readers enforce), whatever the order the samples are given in — a caller may
/// write each lane's metrics in turn — the families in the order of their first sample.
/// </summary>
public sealed class PrometheusWriter
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    private sealed record Family(string Type, StringBuilder Text);

    private readonly List<Family> _order = [];
    private readonly Dictionary<string, Family> _families = new(StringComparer.Ordinal);

    /// <summary>A value that goes up and down (a level, a size, a time stamp).</summary>
    public PrometheusWriter Gauge(string name, string help, double value, params (string Name, string Value)[] labels) =>
        Sample(name, "gauge", help, value, labels);

    /// <summary>A value that only grows while the process runs (it starts again from zero after a restart).</summary>
    public PrometheusWriter Counter(string name, string help, double value, params (string Name, string Value)[] labels) =>
        Sample(name, "counter", help, value, labels);

    private PrometheusWriter Sample(string name, string type, string help, double value, (string Name, string Value)[] labels)
    {
        if (!ValidName(name)) throw new ArgumentException($"not a metric name: {name}", nameof(name));
        if (!_families.TryGetValue(name, out var family))
        {
            var head = new StringBuilder();
            head.Append("# HELP ").Append(name).Append(' ').Append(EscapeHelp(help)).Append('\n');
            head.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
            _families[name] = family = new Family(type, head);
            _order.Add(family);
        }
        else if (family.Type != type) throw new ArgumentException($"{name} is a {family.Type}, not a {type}", nameof(name));
        var text = family.Text;
        text.Append(name);
        if (labels.Length > 0)
        {
            text.Append('{');
            for (var i = 0; i < labels.Length; i++)
            {
                if (!ValidName(labels[i].Name)) throw new ArgumentException($"not a label name: {labels[i].Name}", nameof(labels));
                if (i > 0) text.Append(',');
                text.Append(labels[i].Name).Append("=\"").Append(EscapeLabel(labels[i].Value)).Append('"');
            }
            text.Append('}');
        }
        text.Append(' ').Append(Number(value)).Append('\n');
        return this;
    }

    public override string ToString()
    {
        var all = new StringBuilder();
        foreach (var family in _order) all.Append(family.Text);
        return all.ToString();
    }

    public static string Number(double v) =>
        double.IsNaN(v) ? "NaN" : double.IsPositiveInfinity(v) ? "+Inf" : double.IsNegativeInfinity(v) ? "-Inf" : v.ToString("R", CultureInfo.InvariantCulture);

    public static string EscapeLabel(string? v) => (v ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    private static string EscapeHelp(string v) => v.Replace("\\", "\\\\").Replace("\n", "\\n");

    /// <summary>[a-zA-Z_:][a-zA-Z0-9_:]* (label names the same, without the colon).</summary>
    private static bool ValidName(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] is '_' or ':') && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or ':');
}
