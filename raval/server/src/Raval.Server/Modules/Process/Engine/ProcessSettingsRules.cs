using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Bpm.Engine;

/// <summary>
/// What an administrator may save as the process settings (<see cref="ProcessSettings.Validate"/>): the rules of the
/// «یکپارچه‌سازی» page (web/src/modules/admin/hosts.ts and its number inputs), so the API refuses what the page refuses.
/// An allow-list entry the connectors and webhooks could never match (they compare a URL's host, trimmed and in lower
/// case, with each entry exactly or as «*.domain»: a scheme, a path, a port, a space or a misplaced wildcard never
/// matches) and a number the engine cannot use (a negative live-push limit fails the SQL of every task offered to a
/// group) are refused instead of stored.
/// </summary>
public static partial class ProcessSettingsRules
{
    /// <summary>Field (as the page names it) → Persian messages; empty when everything can be used.</summary>
    public static Dictionary<string, string[]> Errors(ProcessSettings s)
    {
        var errors = new Dictionary<string, string[]>();
        var hosts = s.ConnectorAllowedHosts.Select(HostError).OfType<string>().ToArray();
        if (hosts.Length > 0) errors["connectorAllowedHosts"] = hosts;
        Range(errors, "connectorTimeoutSeconds", s.ConnectorTimeoutSeconds, 1, 600, "مهلت پاسخ", "ثانیه");
        Range(errors, "connectorMaxResponseKb", s.ConnectorMaxResponseKb, 16, 102_400, "بیشترین اندازهٔ پاسخ", "کیلوبایت");
        Range(errors, "connectorRetries", s.ConnectorRetries, 1, 20, "دفعات تلاش پیش از ثبت خطا", null);
        Range(errors, "maxStepsPerTransaction", s.MaxStepsPerTransaction, 100, 1_000_000, "بیشترین گام در یک تراکنش", null);
        Range(errors, "livePushLimit", s.LivePushLimit, 0, 10_000, "بیشترین افراد برای خبر زندهٔ کار گروهی تازه", "نفر");
        return errors;
    }

    /// <summary>Why an allow-list entry can never match a host (null: it can), with the host to write instead when the
    /// entry is a URL or carries a port.</summary>
    public static string? HostError(string? entry)
    {
        var text = (entry ?? "").Trim();
        if (IsHostPattern(text.ToLowerInvariant())) return null;
        if (text.Length == 0) return "سطر خالی در فهرست میزبان‌های مجاز است؛ آن را بردارید.";
        var host = NormalizeHost(text);
        return IsHostPattern(host)
            ? $"«{ProcessText.Ltr(text)}» نام میزبان نیست؛ {ProcessText.Ltr(host)} بنویسید."
            : $"«{ProcessText.Ltr(text)}» نام میزبان نیست؛ مانند esb.bank.local یا {ProcessText.Ltr("*.bank.local")} بنویسید.";
    }

    /// <summary>An entry as the matchers see a host (web: normalizeHost): a pasted URL keeps only its host.</summary>
    public static string NormalizeHost(string raw)
    {
        var h = Scheme().Replace(raw.Trim().ToLowerInvariant(), "");
        var end = h.IndexOfAny(['/', '?', '#']);
        if (end >= 0) h = h[..end];                                 // path, query, fragment
        h = UserInfo().Replace(h, "");                              // user name and password
        if (h.StartsWith('[')) return h.Contains(']') ? h[..(h.IndexOf(']') + 1)] : h; // IPv6 literal (its port follows the bracket)
        return Port().Replace(h, "").TrimEnd('.');                  // port, trailing dot
    }

    /// <summary>Whether a normalised entry can match a host (web: isHostPattern): a name or an IPv4 address, «*.» and a
    /// domain, or an IPv6 literal.</summary>
    public static bool IsHostPattern(string h)
    {
        if (Ipv6().IsMatch(h)) return true;
        var name = h.StartsWith("*.", StringComparison.Ordinal) ? h[2..] : h;
        return name.Length > 0
            && !name.Any(c => char.IsWhiteSpace(c) || c is '﻿' or '*' or ':' or '/' or '?' or '#' or '@' or '[' or ']' or '\\')
            && name.Split('.').All(label => label.Length > 0);
    }

    private static void Range(Dictionary<string, string[]> errors, string key, int value, int min, int max, string label, string? unit)
    {
        if (value >= min && value <= max) return;
        var limits = $"از {PersianText.FormatNumber(min)} تا {PersianText.FormatNumber(max)}{(unit is null ? "" : " " + unit)}";
        errors[key] = [$"«{label}» باید {limits} باشد."];
    }

    [GeneratedRegex("^[a-z][a-z0-9+.-]*://")] private static partial Regex Scheme();
    [GeneratedRegex("^[^@]*@")] private static partial Regex UserInfo();
    [GeneratedRegex(":[0-9]*$")] private static partial Regex Port();
    [GeneratedRegex(@"^\[[0-9a-f:.]+\]$")] private static partial Regex Ipv6();
}
