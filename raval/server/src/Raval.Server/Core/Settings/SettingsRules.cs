using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Core.Settings;

/// <summary>
/// The checks <see cref="IValidatedSettings"/> sections share: a number within the range the server can use, a value
/// from a fixed list, a wall-clock time. A value outside them is refused with a Persian message under the field's name
/// as the page names it (camelCase) instead of being stored and then read as something else (a session that idles out at
/// once, a two-step requirement nobody is held to, a nightly backup that never runs).
/// </summary>
public static partial class SettingsRules
{
    /// <summary>«label» must be from <paramref name="min"/> to <paramref name="max"/> (unit).</summary>
    public static void Range(Dictionary<string, string[]> errors, string key, long value, long min, long max, string label, string? unit = null)
    {
        if (value >= min && value <= max) return;
        Add(errors, key, $"«{label}» باید از {PersianText.FormatNumber(min)} تا {PersianText.FormatNumber(max)}{(unit is null ? "" : " " + unit)} باشد.");
    }

    /// <summary>«label» must be one of <paramref name="allowed"/> (exactly as written: the code compares them so).</summary>
    public static void OneOf(Dictionary<string, string[]> errors, string key, string? value, string label, params string[] allowed)
    {
        if (value is not null && allowed.Contains(value, StringComparer.Ordinal)) return;
        Add(errors, key, $"«{label}» باید یکی از {string.Join("، ", allowed)} باشد.");
    }

    /// <summary>A Tehran wall-clock time written as HH:mm (00:00 … 23:59), as the pages write it (web: timeRule).</summary>
    public static bool IsClockTime(string? text) => text is not null && ClockTime().IsMatch(text);

    /// <summary>Appends a message to a field's messages.</summary>
    public static void Add(Dictionary<string, string[]> errors, string key, string message) =>
        errors[key] = errors.TryGetValue(key, out var before) ? [.. before, message] : [message];

    [GeneratedRegex("^([01][0-9]|2[0-3]):[0-5][0-9]$")] private static partial Regex ClockTime();
}
