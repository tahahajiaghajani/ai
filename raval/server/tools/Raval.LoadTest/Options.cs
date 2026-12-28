using System.Globalization;

namespace Raval.LoadTest;

/// <summary>Command line: the command, then --name value pairs and --flags.</summary>
public sealed class Options
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _flags = new(StringComparer.OrdinalIgnoreCase);
    public string Command { get; private set; } = "help";

    public static Options Parse(string[] args)
    {
        var o = new Options();
        var i = 0;
        if (args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal)) { o.Command = args[0].ToLowerInvariant(); i = 1; }
        for (; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith("--", StringComparison.Ordinal)) continue;
            var name = a[2..];
            var eq = name.IndexOf('=');
            if (eq > 0) { o._values[name[..eq]] = name[(eq + 1)..]; continue; }
            if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) o._values[name] = args[++i];
            else o._flags.Add(name);
        }
        return o;
    }

    public string Str(string name, string fallback) => _values.TryGetValue(name, out var v) ? v : fallback;
    public string? Str(string name) => _values.GetValueOrDefault(name);
    public int Int(string name, int fallback) => _values.TryGetValue(name, out var v) && int.TryParse(v, out var n) ? n : fallback;
    public double Double(string name, double fallback) =>
        _values.TryGetValue(name, out var v) && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : fallback;
    public bool Flag(string name) => _flags.Contains(name) || (_values.TryGetValue(name, out var v) && v is "1" or "true" or "yes");

    /// <summary>"1-3" → (1 s, 3 s).</summary>
    public (TimeSpan Min, TimeSpan Max) Range(string name, double min, double max)
    {
        if (_values.TryGetValue(name, out var v))
        {
            var parts = v.Split('-', 2);
            if (parts.Length == 2 && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var a)
                && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var b))
                return (TimeSpan.FromSeconds(a), TimeSpan.FromSeconds(b));
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var one)) return (TimeSpan.FromSeconds(one), TimeSpan.FromSeconds(one));
        }
        return (TimeSpan.FromSeconds(min), TimeSpan.FromSeconds(max));
    }

    // ---- common settings
    public Uri BaseUrl => new(Str("url", "http://127.0.0.1:5280"));
    public string AdminUser => Str("admin", "admin");
    public string AdminPassword => Str("admin-password", "Raval-Pass-2026");
    public string UserPassword => Str("user-password", "Load-Pass-2026x");
    public string UserPrefix => Str("user-prefix", "lt");
    public string DbConnection => Str("db", "Host=127.0.0.1;Port=5432;Username=raval;Password=raval;Database=raval_load2;Pooling=false;Timeout=10;Command Timeout=30");
    public string MockUrl => Str("mock-url", "http://127.0.0.1:18555");
    public string StateFile => Str("state", "loadtest-state.json");
    public string OutDir => Str("out", "loadtest-results");
    public int? ServerPid => int.TryParse(Str("server-pid"), out var p) ? p : null;
    public string? ServerLog => Str("server-log");
    public string? PgLog => Str("pg-log");
    public int Seed => Int("seed", 20261201);
}
