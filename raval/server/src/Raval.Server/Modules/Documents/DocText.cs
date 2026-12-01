using System.Globalization;
using System.Text;

namespace Raval.Modules.Documents;

/// <summary>
/// Text helpers of the documents module. <see cref="IndexNormalize"/> is the search-only normalisation (mirrors SQL
/// docs.index_text = core.fa_normalize + hamza marks and invisible direction/joiner characters removed); stored and
/// displayed text keeps its original letters.
/// </summary>
public static class DocText
{
    private const string FaDigits = "۰۱۲۳۴۵۶۷۸۹";
    private const string ArDigits = "٠١٢٣٤٥٦٧٨٩";

    /// <summary>Search normalisation of one character: null = dropped, otherwise the (lower-case) replacement.</summary>
    private static char? NormChar(char ch)
    {
        switch (ch)
        {
            case 'ي' or 'ى': return 'ی';
            case 'ك': return 'ک';
            case 'ۀ' or 'ة': return 'ه';
            case 'أ' or 'إ' or 'آ': return 'ا';
            case '‌': return ' ';
            case 'ـ': return null;
            case >= 'ً' and <= 'ْ': return null;
            case 'ٰ': return null;
            case 'ٔ' or 'ٕ': return null;
            case '‍' or '‎' or '‏': return null;
            case >= '‪' and <= '‮': return null;
        }
        var fi = FaDigits.IndexOf(ch);
        if (fi < 0) fi = ArDigits.IndexOf(ch);
        return fi >= 0 ? (char)('0' + fi) : char.ToLowerInvariant(ch);
    }

    public static string IndexNormalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            if (NormChar(ch) is { } c) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Normalised text plus, for every normalised character, its index in the original (for snippets).</summary>
    public static (string Text, int[] Map) IndexNormalizeWithMap(string s)
    {
        var sb = new StringBuilder(s.Length);
        var map = new List<int>(s.Length);
        for (var i = 0; i < s.Length; i++)
            if (NormChar(s[i]) is { } c) { sb.Append(c); map.Add(i); }
        return (sb.ToString(), map.ToArray());
    }

    public static bool IsDigit(char ch) => ch is >= '0' and <= '9' || FaDigits.Contains(ch) || ArDigits.Contains(ch);

    /// <summary>Strong right-to-left letters (Arabic script incl. presentation forms, Hebrew); digits are not.</summary>
    public static bool IsRtl(char ch) =>
        (ch >= '֐' && ch <= 'ࣿ' && !(ch >= '٠' && ch <= '٩') && !(ch >= '۰' && ch <= '۹'))
        || (ch >= 'יִ' && ch <= '﷿') || (ch >= 'ﹰ' && ch <= '﻿' && ch != '﻿');

    public static bool IsLtrLetter(char ch) => char.IsLetter(ch) && !IsRtl(ch);

    /// <summary>Characters mirrored when an RTL run is read back from visual order (brackets, guillemets).</summary>
    public static char Mirror(char ch) => ch switch
    {
        '(' => ')', ')' => '(', '[' => ']', ']' => '[', '{' => '}', '}' => '{', '<' => '>', '>' => '<', '«' => '»', '»' => '«',
        _ => ch,
    };

    /// <summary>
    /// Clean-up of extracted text for storage and display: Arabic presentation forms (what many PDFs carry) back to
    /// letters, invisible direction marks and BOMs removed, odd spaces to a space, line endings to \n. Arabic yeh/kaf
    /// and digits are kept as written.
    /// </summary>
    public static string CleanExtracted(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch is >= 'ﭐ' and <= '﷿' or >= 'ﹰ' and <= '﻾')
            {
                sb.Append(ch.ToString().Normalize(NormalizationForm.FormKC));
                continue;
            }
            switch (ch)
            {
                case '\r':
                    if (i + 1 < s.Length && s[i + 1] == '\n') continue;
                    sb.Append('\n');
                    continue;
                case '﻿' or '‎' or '‏' or '­':
                case >= '‪' and <= '‮':
                case >= '⁦' and <= '⁩':
                case '\0':
                    continue;
                case ' ' or ' ' or ' ' or ' ' or ' ' or ' ' or ' ':
                    sb.Append(' ');
                    continue;
                case '\t' or '\n':
                    sb.Append(ch);
                    continue;
            }
            if (char.IsControl(ch)) continue;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>Collapses runs of spaces/tabs inside a line and trims.</summary>
    public static string Squash(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (ch is ' ' or '\t')
            {
                if (!space && sb.Length > 0) sb.Append(' ');
                space = true;
                continue;
            }
            space = false;
            sb.Append(ch);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>Rough token count used for chunk sizes (multilingual tokenizers: about 3.2 characters per token for Persian).</summary>
    public static int EstimateTokens(string? s) => string.IsNullOrEmpty(s) ? 0 : Math.Max(1, (int)Math.Ceiling(s.Length / 3.2));

    /// <summary>Persian digits for labels («۱٫۰»).</summary>
    public static string Fa(string s) => Raval.Core.Persian.PersianText.ToPersianDigits(s).Replace('.', '٫');

    public static string Fa(int n) => Raval.Core.Persian.PersianText.ToPersianDigits(n.ToString(CultureInfo.InvariantCulture));

    public static string Truncate(string s, int max) => s.Length <= max ? s : s[..max].TrimEnd() + "…";
}
