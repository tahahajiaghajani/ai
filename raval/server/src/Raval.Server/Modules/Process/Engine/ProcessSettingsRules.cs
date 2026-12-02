using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Bpm.Engine;

/// <summary>
/// What an administrator may save as the process settings (<see cref="ProcessSettings.Validate"/>): the rules of the
/// «یکپارچه‌سازی» page (web/src/modules/admin/hosts.ts and its number inputs), so the API refuses what the page refuses.
/// An allow-list entry the connectors and webhooks could never match (both compare a URL's host with each entry exactly
/// or as «*.domain», <see cref="Allows"/>: a scheme, a path, a port, a space or a misplaced wildcard never matches) and a
/// number the engine cannot use (a negative live-push limit fails the SQL of every task offered to a group) are refused
/// instead of stored.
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
    /// entry is a URL or carries a port. An address range («10.0.0.0/8») is refused as one: the matchers take no ranges,
    /// and its network address alone would allow one unusable address.</summary>
    public static string? HostError(string? entry)
    {
        var text = (entry ?? "").Trim();
        if (IsHostPattern(text.ToLowerInvariant())) return null;
        if (text.Length == 0) return "سطر خالی در فهرست میزبان‌های مجاز است؛ آن را بردارید.";
        if (IsAddressRange(text)) return $"«{ProcessText.Ltr(text)}» بازهٔ نشانی است؛ این فهرست بازه نمی‌پذیرد، میزبان‌ها را یکی‌یکی بنویسید.";
        var host = NormalizeHost(text);
        return IsHostPattern(host)
            ? $"«{ProcessText.Ltr(text)}» نام میزبان نیست؛ {ProcessText.Ltr(host)} بنویسید."
            : $"«{ProcessText.Ltr(text)}» نام میزبان نیست؛ مانند esb.bank.local یا {ProcessText.Ltr("*.bank.local")} بنویسید.";
    }

    /// <summary>Whether an entry is an address range written as address/prefix (web: isAddressRange): an IPv4 address
    /// (or its first parts) or an IPv6 address, a slash and the prefix length.</summary>
    public static bool IsAddressRange(string entry) => AddressRange().IsMatch(entry.Trim().ToLowerInvariant());

    /// <summary>An entry as the matchers see a host (web: normalizeHost): a pasted URL keeps only its host; an address
    /// range stays whole (HostError refuses it as one).</summary>
    public static string NormalizeHost(string raw)
    {
        if (IsAddressRange(raw)) return raw.Trim().ToLowerInvariant();
        var h = Scheme().Replace(raw.Trim().ToLowerInvariant(), "");
        var end = h.IndexOfAny(['/', '?', '#']);
        if (end >= 0) h = h[..end];                                 // path, query, fragment
        h = UserInfo().Replace(h, "");                              // user name and password
        if (h.StartsWith('[')) return h.Contains(']') ? h[..(h.IndexOf(']') + 1)] : h; // IPv6 literal (its port follows the bracket)
        if (Ipv6Address(h) is not null) return $"[{h}]";            // an IPv6 address without brackets: no port to cut
        return Port().Replace(h, "").TrimEnd('.');                  // port, trailing dot
    }

    /// <summary>Whether a normalised entry can match a host (web: isHostPattern): a name or an IPv4 address, «*.» and a
    /// domain, or an IPv6 address (in brackets as in a URL, or without).</summary>
    public static bool IsHostPattern(string h)
    {
        if (h.StartsWith('[') || h.Count(c => c == ':') >= 2) return Ipv6Address(h) is not null;
        var name = h.StartsWith("*.", StringComparison.Ordinal) ? h[2..] : h;
        return name.Length > 0
            && !name.Any(c => char.IsWhiteSpace(c) || c is '﻿' or '*' or ':' or '/' or '?' or '#' or '@' or '[' or ']' or '\\')
            && name.Split('.').All(label => label.Length > 0);
    }

    /// <summary>
    /// Whether the allow-list lets a URL's host be called: an entry naming that host, or «*.domain» for the domain and
    /// every name under it. Case, surrounding spaces, a name's Persian or punycode form and an IPv6 address's brackets
    /// or spelling do not matter. The one matcher of the service tasks (ExternalConnectors.CheckUrl) and the automation
    /// webhooks (WebhookSender.CheckUrl), so an entry the API takes reaches the host for both.
    /// </summary>
    public static bool Allows(IEnumerable<string?> allowList, Uri url)
    {
        var host = Comparable(url.Host);
        foreach (var raw in allowList)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var entry = Comparable(raw);
            if (entry.StartsWith("*.", StringComparison.Ordinal)
                    ? host == entry[2..] || host.EndsWith(entry[1..], StringComparison.Ordinal)
                    : host == entry)
                return true;
        }
        return false;
    }

    /// <summary>A URL's host as the allow-list writes it (a refusal names it so): lower case, an IPv6 address in brackets.</summary>
    public static string HostOf(Uri url) => url.Host.ToLowerInvariant();

    /// <summary>A host or an entry in the one form <see cref="Allows"/> compares: lower case, an IPv6 address as
    /// IPAddress writes it in brackets, a name in ASCII (punycode).</summary>
    private static string Comparable(string host)
    {
        var h = host.Trim().ToLowerInvariant();
        if (Ipv6Address(h) is { } v6) return v6;
        var wildcard = h.StartsWith("*.", StringComparison.Ordinal);
        var name = wildcard ? h[2..] : h;
        if (name.Any(c => c > 0x7f))
            try { name = new IdnMapping().GetAscii(name); } catch (ArgumentException) { /* compared as written */ }
        return wildcard ? "*." + name : name;
    }

    /// <summary>An IPv6 address, in brackets or not, as IPAddress writes it, in brackets (no zone: a URL's host has
    /// none); null when the text is not one.</summary>
    private static string? Ipv6Address(string text)
    {
        var inner = text.Length > 2 && text[0] == '[' && text[^1] == ']' ? text[1..^1] : text;
        return inner.Contains(':') && !inner.Contains('%') && !inner.Contains('[') && !inner.Contains(']')
            && IPAddress.TryParse(inner, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{new IPAddress(ip.GetAddressBytes())}]"
            : null;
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
    [GeneratedRegex(@"^([0-9]{1,3}(\.[0-9]{1,3}){0,3}|\[?[0-9a-f.]*:[0-9a-f:.]*\]?)/[0-9]{1,3}$")] private static partial Regex AddressRange();
}
