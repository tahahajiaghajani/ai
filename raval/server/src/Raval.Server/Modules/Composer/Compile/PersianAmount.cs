using System.Globalization;
using System.Text;
using Raval.Core.Persian;

namespace Raval.Modules.Composer.Compile;

/// <summary>
/// A number as people write it in a condition («بیش از ۵۰۰ میلیون ریال»): Persian, Arabic or Latin digits with thousands
/// separators and a decimal point («۱٬۵۰۰٬۰۰۰», «۱.۵», «۲/۵»), number words («پانصد», «یک و نیم»), scales
/// («هزار، میلیون، میلیارد») and both mixed («۱.۵ میلیارد», «۲ میلیارد و ۵۰۰ میلیون»), with a currency or a unit after it.
/// «تومان» is reported, not applied: only an amount field turns it into rials, and the caller says so in the preview.
/// Anything else in the text makes it no number — a guess at a threshold would move money through the wrong door.
/// </summary>
internal static class PersianAmount
{
    /// <param name="Value">The number as written (in tomans when <paramref name="Toman"/>).</param>
    /// <param name="Toman">The text named tomans («تومان», «تومن»).</param>
    public readonly record struct Result(decimal Value, bool Toman);

    private static readonly Dictionary<string, decimal> Units = Words(new()
    {
        ["صفر"] = 0, ["یک"] = 1, ["یه"] = 1, ["دو"] = 2, ["سه"] = 3, ["چهار"] = 4, ["پنج"] = 5, ["شش"] = 6, ["شیش"] = 6, ["هفت"] = 7,
        ["هشت"] = 8, ["نه"] = 9, ["ده"] = 10, ["یازده"] = 11, ["دوازده"] = 12, ["سیزده"] = 13, ["چهارده"] = 14, ["پانزده"] = 15,
        ["پونزده"] = 15, ["شانزده"] = 16, ["شونزده"] = 16, ["هفده"] = 17, ["هجده"] = 18, ["هیجده"] = 18, ["نوزده"] = 19, ["بیست"] = 20,
        ["سی"] = 30, ["چهل"] = 40, ["پنجاه"] = 50, ["شصت"] = 60, ["هفتاد"] = 70, ["هشتاد"] = 80, ["نود"] = 90, ["یکصد"] = 100,
        ["دویست"] = 200, ["سیصد"] = 300, ["چهارصد"] = 400, ["پانصد"] = 500, ["پونصد"] = 500, ["ششصد"] = 600, ["هفتصد"] = 700,
        ["هشتصد"] = 800, ["نهصد"] = 900,
    });

    private static readonly Dictionary<string, decimal> Scales = Words(new()
    {
        ["هزار"] = 1_000m, ["میلیون"] = 1_000_000m, ["ملیون"] = 1_000_000m, ["میلیارد"] = 1_000_000_000m, ["ملیارد"] = 1_000_000_000m,
        ["بیلیون"] = 1_000_000_000m, ["تریلیون"] = 1_000_000_000_000m,
    });

    /// <summary>Words that say nothing about the number: the currency in rials, units of plain numbers, and fillers an
    /// agent leaves in («مبلغ ۵۰۰ میلیون»). The comparison itself is the condition's operator, never a word here.</summary>
    private static readonly HashSet<string> Ignored =
    [
        .. new[] { "ریال", "مبلغ", "معادل", "عدد", "درصد", "روز", "ماه", "سال", "هفته", "ساعت", "دقیقه", "نفر", "بار", "مورد", "قسط", "%", "٪" }
            .Select(PersianText.Normalize),
    ];

    private static readonly HashSet<string> Toman = ["تومان", "تومن"];

    private static Dictionary<string, decimal> Words(Dictionary<string, decimal> words) =>
        words.ToDictionary(kv => PersianText.Normalize(kv.Key), kv => kv.Value, StringComparer.Ordinal);

    /// <summary>The largest number read: ten times it (tomans in rials) and its scales stay far within a decimal. Past it the text is no
    /// amount (an account's digits, a slip of the finger).</summary>
    private const decimal Most = 1_000_000_000_000_000_000_000m;

    public static bool TryParse(string? text, out Result result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        try { return Parse(text, out result) && Math.Abs(result.Value) <= Most; }
        catch (OverflowException) { result = default; return false; }
    }

    private static bool Parse(string text, out Result result)
    {
        result = default;
        var tokens = Tokens(PersianText.ToLatinDigits(text.Replace('\u200C', ' ')));
        if (tokens is null) return false;
        decimal total = 0, current = 0, lastScale = 0, justScale = 0;
        bool any = false, toman = false, negative = false, joined = false;
        // what may still be added before the next scale: less than a hundred after hundreds, less than ten after tens («پانصد و هفتصد» and
        // «۵۰۰ و ۷۰۰» are two numbers)
        var room = decimal.MaxValue;
        bool Add(decimal v)
        {
            if (Math.Abs(v) >= room) return false;
            current += v;
            room = Units.Values.Contains(v) || v == 100 ? v >= 100 ? 100 : v >= 20 ? 10 : 0 : 0;
            return true;
        }
        foreach (var (token, number) in tokens)
        {
            if (number is { } n) { if (current != 0 || !Add(n)) return false; room = 0; any = true; justScale = 0; continue; }
            var w = PersianText.Normalize(token);
            if (w == "و") { joined = true; continue; }
            if (Ignored.Contains(w)) continue;
            if (Toman.Contains(w)) { toman = true; continue; }
            if (w == "منفی" && !any) { negative = true; continue; }
            if (w == "نیم")
            {
                // «یک میلیون و نیم» is half of the scale just said; «یک و نیم» half of one
                if (current == 0 && justScale > 0) total += 0.5m * justScale;
                else current += 0.5m;
                any = true;
                justScale = 0;
                continue;
            }
            if (w == "صد")
            {
                // «سه صد» written apart is three hundred; «صد» alone a hundred
                if (current is > 0 and < 10) { current *= 100; room = 100; }
                else if (!Add(100)) return false;
                any = true;
                continue;
            }
            if (Units.TryGetValue(w, out var u)) { if (!Add(u)) return false; any = true; justScale = 0; continue; }
            if (Scales.TryGetValue(w, out var s))
            {
                // («یک میلیون و هزار», «هزار میلیارد»; «میلیارد میلیارد» is a slip, not a number)
                if (current == 0 && justScale >= s && !joined) return false;
                if (current == 0) current = 1;
                joined = false;
                // a larger scale after a smaller one multiplies what came before («هزار میلیارد»), a smaller one adds
                // («۲ میلیارد و ۵۰۰ میلیون»)
                if (total > 0 && s > lastScale) total = (total + current) * s;
                else total += current * s;
                lastScale = Math.Max(lastScale, s);
                justScale = s;
                current = 0;
                room = decimal.MaxValue;
                any = true;
                continue;
            }
            return false;
        }
        if (!any) return false;
        total += current;
        result = new Result(negative ? -total : total, toman);
        return true;
    }

    /// <summary>The words and numbers of the text in order (a number's text with its value), or null for a number written
    /// in a way that has two readings.</summary>
    private static List<(string Text, decimal? Number)>? Tokens(string s)
    {
        var list = new List<(string, decimal?)>();
        var i = 0;
        while (i < s.Length)
        {
            var ch = s[i];
            if (char.IsAsciiDigit(ch) || (ch == '-' && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1]) && list.Count == 0))
            {
                var start = i;
                if (ch == '-') i++;
                while (i < s.Length && (char.IsAsciiDigit(s[i]) || (IsSeparator(s[i]) && i + 1 < s.Length && char.IsAsciiDigit(s[i + 1])))) i++;
                var raw = s[start..i];
                var negative = raw.StartsWith('-');
                if (!TryNumber(negative ? raw[1..] : raw, out var n)) return null;
                list.Add((raw, negative ? -n : n));
                continue;
            }
            if (char.IsLetter(ch) || ch is '%' or '٪')
            {
                var start = i;
                if (ch is '%' or '٪') i++;
                else
                    while (i < s.Length && (char.IsLetter(s[i]) || char.GetUnicodeCategory(s[i]) is UnicodeCategory.NonSpacingMark or UnicodeCategory.Format)) i++;
                list.Add((s[start..i], null));
                continue;
            }
            i++;
        }
        return list;
    }

    private static bool IsSeparator(char c) => c is ',' or '٬' or '،' or '.' or '٫' or '/' or '\'';

    /// <summary>
    /// Digits with separators: «٬ , ، '» group thousands (every group after the first has three digits); one «. ٫ /» is the
    /// decimal point, except when every group after the first «.» has three digits and there are several («1.500.000»).
    /// A lone «.» before three digits («1.500») reads both ways — one and a half, fifteen hundred — and is no number.
    /// </summary>
    private static bool TryNumber(string raw, out decimal n)
    {
        n = 0;
        var groups = new List<string>();
        var seps = new List<char>();
        var sb = new StringBuilder();
        foreach (var c in raw)
        {
            if (char.IsAsciiDigit(c)) { sb.Append(c); continue; }
            groups.Add(sb.ToString());
            seps.Add(c);
            sb.Clear();
        }
        groups.Add(sb.ToString());
        if (groups.Any(g => g.Length == 0)) return false;
        if (seps.Count == 0) return decimal.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out n);
        static bool Thousands(char c) => c is ',' or '٬' or '،' or '\'';
        var decimals = seps.Count(c => !Thousands(c));
        string digits;
        if (decimals == 0)
        {
            if (groups.Skip(1).Any(g => g.Length != 3)) return false;
            digits = string.Concat(groups);
        }
        else if (decimals == 1 && !Thousands(seps[^1]))
        {
            if (groups.Skip(1).SkipLast(1).Any(g => g.Length != 3)) return false;
            if (seps is ['.'] && groups[1].Length == 3 && groups[0] != "0") return false;
            digits = string.Concat(groups.SkipLast(1)) + "." + groups[^1];
        }
        else if (seps.All(c => c == '.') && groups.Skip(1).All(g => g.Length == 3)) digits = string.Concat(groups);
        else return false;
        return decimal.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out n);
    }

    /// <summary>The number as a JavaScript literal: plain digits, a point, no exponent.</summary>
    public static string Literal(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);
}
