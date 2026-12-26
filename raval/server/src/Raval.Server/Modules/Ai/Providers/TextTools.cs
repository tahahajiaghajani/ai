using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Ai;
using Raval.Core.Persian;

namespace Raval.Modules.Ai.Providers;

/// <summary>Token estimates without a tokenizer: about 4 characters per token for Latin text and 2.5 for Persian
/// (BPE vocabularies of current models). Used for fair-share costs, context fitting and as a fallback count.</summary>
internal static class TokenEstimator
{
    public static int Estimate(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;
        int latin = 0, other = 0;
        foreach (var ch in text)
            if (ch < 0x0590) latin++; else other++;
        return (int)Math.Ceiling(latin / 4.0 + other / 2.5);
    }

    public static int Estimate(IEnumerable<ChatMessage> messages) => messages.Sum(m => Estimate(m.Content) + 4) + 3;
}

/// <summary>
/// Hides reasoning blocks (&lt;think&gt;…&lt;/think&gt;) of "thinking" models from the visible answer, also when a tag
/// is split across streamed chunks, and drops the blank lines models put after such a block. A closing tag before any
/// visible text is dropped too: when the chat template opens (or, with thinking off, opens and closes) the block in
/// the prompt, the answer can start with a lone "&lt;/think&gt;" (seen with Qwen3 on llama.cpp).
/// </summary>
internal sealed class ThinkFilter
{
    private const string Open = "<think>";
    private const string Close = "</think>";
    private readonly StringBuilder _pending = new();
    private bool _inside;
    private bool _started;

    public string Push(string chunk)
    {
        _pending.Append(chunk);
        var s = _pending.ToString();
        _pending.Clear();
        var output = new StringBuilder();
        var i = 0;
        while (i < s.Length)
        {
            if (!_inside && !_started && string.IsNullOrWhiteSpace(output.ToString()))
            {
                // nothing visible yet: a closing tag here ends reasoning whose opening tag was in the prompt
                var j = i;
                while (j < s.Length && char.IsWhiteSpace(s[j])) j++;
                var n = Math.Min(Close.Length, s.Length - j);
                if (n > 0 && string.CompareOrdinal(s, j, Close, 0, n) == 0)
                {
                    if (n < Close.Length)
                    {
                        _pending.Append(s, i, s.Length - i); // maybe the start of "</think>": wait for the next chunk
                        break;
                    }
                    output.Clear();
                    i = j + Close.Length;
                    continue;
                }
            }
            if (!_inside)
            {
                var open = s.IndexOf(Open, i, StringComparison.Ordinal);
                if (open < 0)
                {
                    var keep = PartialSuffix(s, i, Open);
                    output.Append(s, i, s.Length - i - keep);
                    _pending.Append(s, s.Length - keep, keep);
                    break;
                }
                output.Append(s, i, open - i);
                i = open + Open.Length;
                _inside = true;
            }
            else
            {
                var close = s.IndexOf(Close, i, StringComparison.Ordinal);
                if (close < 0)
                {
                    var keep = PartialSuffix(s, i, Close);
                    _pending.Append(s, s.Length - keep, keep);
                    break;
                }
                i = close + Close.Length;
                _inside = false;
            }
        }
        return Visible(output.ToString());
    }

    public string Flush()
    {
        var rest = _inside ? "" : _pending.ToString();
        _pending.Clear();
        return Visible(rest);
    }

    private string Visible(string text)
    {
        if (_started) return text;
        var trimmed = text.TrimStart();
        if (trimmed.Length > 0) _started = true;
        return trimmed;
    }

    private static int PartialSuffix(string s, int from, string tag)
    {
        for (var k = Math.Min(tag.Length - 1, s.Length - from); k > 0; k--)
            if (string.CompareOrdinal(s, s.Length - k, tag, 0, k) == 0) return k;
        return 0;
    }

    /// <summary>Removes reasoning blocks from a complete text, including reasoning whose opening tag was in the prompt
    /// (text up to a "&lt;/think&gt;" that no "&lt;think&gt;" precedes).</summary>
    public static string Strip(string text)
    {
        var close = text.IndexOf(Close, StringComparison.Ordinal);
        var open = text.IndexOf(Open, StringComparison.Ordinal);
        if (close >= 0 && (open < 0 || close < open)) text = text[(close + Close.Length)..];
        var f = new ThinkFilter();
        return f.Push(text) + f.Flush();
    }
}

/// <summary>
/// Masks personal identifiers before text leaves for a provider outside the bank (settings "sensitiveData"):
/// national codes (also with their leading zeros lost), legal national ids, bank cards, Sheba numbers, mobile
/// numbers (checksums validated, so ordinary numbers stay) and e-mail addresses. Fields marked sensitive are never
/// sent at all — this is a second line.
/// <para>A run of digit groups separated by single spaces or hyphens ("6037-9912-3456-7893", but also a table row
/// "12 0012345679 09121234567 1500000") is searched for identifiers group by group: every span of consecutive groups
/// that validates is masked, longest first, so an identifier next to a row number, an amount or a date is still found.</para>
/// </summary>
internal static partial class Redactor
{
    public const string Mask = "[محرمانه]";

    /// <summary>The longest identifier without separators: "IR" + 24 digits (Sheba), "0098" + 10 digits (mobile).</summary>
    private const int MaxIdentifierChars = 26;

    [GeneratedRegex(@"(?<![0-9۰-۹٠-٩A-Za-z])(?:(?:IR|ir)\s?)?\+?[0-9۰-۹٠-٩]+(?:[ \-][0-9۰-۹٠-٩]+)*")]
    private static partial Regex NumberRun();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = Email().Replace(text, Mask);
        return NumberRun().Replace(s, m => MaskRun(m.Value));
    }

    /// <summary>Masks every identifier inside one run of digit groups (an "IR" prefix belongs to the first group).</summary>
    private static string MaskRun(string run)
    {
        var prefix = 0;
        if (run.Length > 2 && run[0] is 'I' or 'i' && run[1] is 'R' or 'r')
            prefix = char.IsWhiteSpace(run[2]) ? 3 : 2;
        var groups = new List<(int Start, int End)>();
        for (var i = prefix; i < run.Length;)
        {
            var start = i;
            while (i < run.Length && run[i] is not (' ' or '-')) i++;
            groups.Add((start, i));
            i++; // the separator
        }
        List<(int Start, int End)>? masks = null;
        for (var g = 0; g < groups.Count;)
        {
            // the longest span of groups starting here that is an identifier
            var last = g;
            for (var chars = 0; last < groups.Count; last++)
            {
                chars += groups[last].End - groups[last].Start;
                if (chars > MaxIdentifierChars) break;
            }
            var found = -1;
            var from = groups[g].Start;
            for (var j = last - 1; j >= g && found < 0; j--)
            {
                var digits = Joined(run, groups, g, j);
                if (g == 0 && prefix > 0 && IsIdentifier("IR" + digits, single: false))
                {
                    found = j;
                    from = 0;
                }
                else if (IsIdentifier(digits, single: g == j)) found = j;
            }
            if (found < 0)
            {
                g++;
                continue;
            }
            (masks ??= []).Add((from, groups[found].End));
            g = found + 1;
        }
        if (masks is null) return run;
        var sb = new StringBuilder(run.Length);
        var at = 0;
        foreach (var (start, end) in masks)
        {
            sb.Append(run, at, start - at).Append(Mask);
            at = end;
        }
        return sb.Append(run, at, run.Length - at).ToString();
    }

    private static string Joined(string run, List<(int Start, int End)> groups, int first, int last)
    {
        var sb = new StringBuilder();
        for (var k = first; k <= last; k++) sb.Append(run, groups[k].Start, groups[k].End - groups[k].Start);
        return sb.ToString();
    }

    /// <param name="single">One group without separators: only then can 8-9 digits be a national code whose leading
    /// zeros were lost (exported spreadsheets); a hyphenated date such as 1403-05-12 is not one.</param>
    private static bool IsIdentifier(string raw, bool single)
    {
        var v = PersianText.ToLatinDigits(raw);
        if (v.StartsWith("IR", StringComparison.OrdinalIgnoreCase)) return IranValidators.Sheba(v);
        var digits = v.TrimStart('+');
        if (digits.Length == 0 || !digits.All(char.IsAsciiDigit)) return false;
        return digits.Length switch
        {
            8 or 9 => single && IranValidators.NationalCode(digits),
            10 => IranValidators.NationalCode(digits),
            11 => IranValidators.Mobile(digits) || IranValidators.LegalNationalId(digits),
            12 or 13 or 14 => IranValidators.Mobile(v),
            16 => IranValidators.CardNumber(digits),
            24 => IranValidators.Sheba("IR" + digits),
            _ => false,
        };
    }

    public static List<ChatMessage> Redact(IEnumerable<ChatMessage> messages) =>
        messages.Select(m => m with { Content = Redact(m.Content) }).ToList();
}

/// <summary>Makes a conversation fit a context budget: keeps system messages and the latest message, drops the
/// oldest turns first, and finally shortens the longest message in its middle.</summary>
internal static class ContextFitter
{
    public const string Elision = "\n…\n";

    public static List<ChatMessage> Fit(IReadOnlyList<ChatMessage> messages, int maxTokens)
    {
        var list = messages.ToList();
        if (maxTokens <= 0 || TokenEstimator.Estimate(list) <= maxTokens) return list;
        // drop the oldest non-system messages except the last one
        while (TokenEstimator.Estimate(list) > maxTokens)
        {
            var idx = list.FindIndex(m => m.Role != "system");
            if (idx < 0 || idx == list.Count - 1) break;
            list.RemoveAt(idx);
        }
        // shorten the longest message until it fits
        for (var guard = 0; guard < 32 && TokenEstimator.Estimate(list) > maxTokens; guard++)
        {
            var longest = list.Select((m, i) => (m, i)).MaxBy(x => x.m.Content.Length);
            var over = TokenEstimator.Estimate(list) - maxTokens;
            var content = longest.m.Content;
            var perChar = Math.Max(0.25, TokenEstimator.Estimate(content) / (double)Math.Max(1, content.Length));
            var cut = (int)Math.Ceiling(over / perChar) + Elision.Length + 8;
            if (cut >= content.Length - 16)
            {
                list[longest.i] = longest.m with { Content = content[..Math.Min(content.Length, 64)] };
                continue;
            }
            var keep = content.Length - cut;
            var head = keep * 2 / 3;
            var tail = keep - head;
            list[longest.i] = longest.m with { Content = content[..head] + Elision + content[^tail..] };
        }
        return list;
    }
}
