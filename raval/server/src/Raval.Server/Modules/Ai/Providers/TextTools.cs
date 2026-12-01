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
/// national codes, legal national ids, bank cards, Sheba numbers, mobile numbers (checksums validated, so ordinary
/// numbers stay) and e-mail addresses. Fields marked sensitive are never sent at all — this is a second line.
/// </summary>
internal static partial class Redactor
{
    public const string Mask = "[محرمانه]";

    [GeneratedRegex(@"(?<![0-9۰-۹٠-٩A-Za-z])(?:(?:IR|ir)\s?)?(?:\+98|0098)?[0-9۰-۹٠-٩](?:[0-9۰-۹٠-٩]|[ \-](?=[0-9۰-۹٠-٩])){7,31}(?![0-9۰-۹٠-٩])")]
    private static partial Regex NumberLike();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var s = Email().Replace(text, Mask);
        return NumberLike().Replace(s, m => IsIdentifier(m.Value) ? Mask : m.Value);
    }

    private static bool IsIdentifier(string raw)
    {
        var v = PersianText.ToLatinDigits(raw).Replace(" ", "").Replace("-", "");
        if (v.StartsWith("IR", StringComparison.OrdinalIgnoreCase)) return IranValidators.Sheba(v);
        var digits = v.TrimStart('+');
        return digits.Length switch
        {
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
