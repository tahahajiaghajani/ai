using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.App.Install;

/// <summary>Raised for a clear, expected failure of an installation command (the message is shown as is).</summary>
internal sealed class SetupException(string message) : Exception(message);

/// <summary>Wrong command-line usage (exit code 2).</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>
/// The log of an installation command: timestamped lines on the console (the installer shows the "==>" step lines as
/// its progress) and in a log file such as &lt;data&gt;\logs\setup.log. Secrets registered with <see cref="Secret"/> and
/// any "token=..." value are masked before a line is written anywhere.
/// </summary>
internal sealed partial class InstallLog : IDisposable
{
    private readonly Lock _gate = new();
    private readonly List<string> _secrets = [];
    private readonly List<string> _early = [];
    private StreamWriter? _file;
    private readonly bool _annotations = Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    public string? FilePath { get; private set; }
    public int Warnings { get; private set; }

    [GeneratedRegex(@"(?i)(token=)[^&\s""']+")]
    private static partial Regex TokenPattern();

    /// <summary>A value that must never reach a log (passwords, keys, tokens). Values shorter than 8 characters (a
    /// developer's "raval") are not masked: they would blank out ordinary words; generated secrets are 32+ characters.</summary>
    public void Secret(string? value)
    {
        if (string.IsNullOrEmpty(value) || value.Length < 8) return;
        lock (_gate) if (!_secrets.Contains(value)) _secrets.Add(value);
    }

    public string Mask(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string[] secrets;
        lock (_gate) secrets = [.. _secrets.OrderByDescending(s => s.Length)];
        foreach (var s in secrets) text = text.Replace(s, "********", StringComparison.Ordinal);
        return TokenPattern().Replace(text, "$1********");
    }

    /// <summary>Opens (appends to) the log file; lines logged before are written into it first.</summary>
    public void Open(string path, string header)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var w = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false)) { AutoFlush = true };
            lock (_gate)
            {
                _file?.Dispose();
                _file = w;
                FilePath = path;
                w.WriteLine();
                w.WriteLine(Mask($"===== {header} ====="));
                foreach (var l in _early) w.WriteLine(l);
                _early.Clear();
            }
        }
        catch (Exception e)
        {
            Warn($"log file {path} could not be opened: {e.Message}");
        }
    }

    public void Info(string message) => Write("INFO", message);
    public void Step(string message) => Write("STEP", "==> " + message);
    /// <summary>Output of a program, indented under the line that started it.</summary>
    public void Detail(string message) => Write("INFO", "    " + message);

    public void Warn(string message)
    {
        Warnings++;
        Write("WARN", message);
        if (_annotations) Console.WriteLine("::warning::" + Mask(message));
    }

    public void Error(string message)
    {
        Write("ERROR", message);
        if (_annotations) Console.WriteLine("::error::" + Mask(message));
    }

    private void Write(string level, string message)
    {
        var line = $"{TehranClock.Format(DateTime.UtcNow)} [{level}] {Mask(message)}";
        lock (_gate)
        {
            if (level == "ERROR") Console.Error.WriteLine(line);
            else Console.WriteLine(line);
            if (_file is not null)
            {
                try { _file.WriteLine(line); } catch { /* disk full or the file was removed: the console still has it */ }
            }
            else if (_early.Count < 2000) _early.Add(line);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }
}
