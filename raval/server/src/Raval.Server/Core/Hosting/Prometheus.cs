using System.Globalization;
using System.Text;

namespace Raval.Core.Hosting;

/// <summary>
/// The Prometheus text exposition format (version 0.0.4), which Prometheus, Zabbix (HTTP agent + Prometheus
/// preprocessing), PRTG and Grafana Agent read: one "# HELP" and "# TYPE" line per metric family, then one line per
/// sample, <c>name{label="value"} 1.5</c>. Label values are escaped (backslash, quote, line feed); numbers use the
/// invariant culture (NaN, +Inf, -Inf as the format names them).
/// </summary>
public sealed class PrometheusWriter
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    private readonly StringBuilder _text = new();
    private readonly HashSet<string> _families = new(StringComparer.Ordinal);

    /// <summary>A value that goes up and down (a level, a size, a time stamp).</summary>
    public PrometheusWriter Gauge(string name, string help, double value, params (string Name, string Value)[] labels) =>
        Sample(name, "gauge", help, value, labels);

    /// <summary>A value that only grows while the process runs (it starts again from zero after a restart).</summary>
    public PrometheusWriter Counter(string name, string help, double value, params (string Name, string Value)[] labels) =>
        Sample(name, "counter", help, value, labels);

    private PrometheusWriter Sample(string name, string type, string help, double value, (string Name, string Value)[] labels)
    {
        if (!ValidName(name)) throw new ArgumentException($"not a metric name: {name}", nameof(name));
        if (_families.Add(name))
        {
            _text.Append("# HELP ").Append(name).Append(' ').Append(EscapeHelp(help)).Append('\n');
            _text.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
        }
        _text.Append(name);
        if (labels.Length > 0)
        {
            _text.Append('{');
            for (var i = 0; i < labels.Length; i++)
            {
                if (!ValidName(labels[i].Name)) throw new ArgumentException($"not a label name: {labels[i].Name}", nameof(labels));
                if (i > 0) _text.Append(',');
                _text.Append(labels[i].Name).Append("=\"").Append(EscapeLabel(labels[i].Value)).Append('"');
            }
            _text.Append('}');
        }
        _text.Append(' ').Append(Number(value)).Append('\n');
        return this;
    }

    public override string ToString() => _text.ToString();

    public static string Number(double v) =>
        double.IsNaN(v) ? "NaN" : double.IsPositiveInfinity(v) ? "+Inf" : double.IsNegativeInfinity(v) ? "-Inf" : v.ToString("R", CultureInfo.InvariantCulture);

    public static string EscapeLabel(string? v) => (v ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    private static string EscapeHelp(string v) => v.Replace("\\", "\\\\").Replace("\n", "\\n");

    /// <summary>[a-zA-Z_:][a-zA-Z0-9_:]* (label names the same, without the colon).</summary>
    private static bool ValidName(string name) =>
        name.Length > 0 && (char.IsAsciiLetter(name[0]) || name[0] is '_' or ':') && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or ':');
}
