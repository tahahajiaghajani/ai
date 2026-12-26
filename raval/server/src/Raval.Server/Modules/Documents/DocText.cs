using System.Globalization;
using System.Text;
using Raval.Core.Persian;

namespace Raval.Modules.Documents;

/// <summary>
/// Text helpers of the documents module. <see cref="IndexNormalize"/> is the search-only normalisation (mirrors SQL
/// docs.index_text): the core one (<see cref="PersianText.Normalize"/> = core.fa_normalize: hamza carriers, Arabic
/// letters, vowel marks, digits and half spaces folded) without zero-width joiners and direction marks, which extracted
/// text carries; stored and displayed text keeps its original letters.
/// </summary>
public static class DocText
{
    private const string FaDigits = "۰۱۲۳۴۵۶۷۸۹";
    private const string ArDigits = "٠١٢٣٤٥٦٧٨٩";

    /// <summary>The search form of the character at <paramref name="i"/> (null: dropped).</summary>
    private static char? IndexAt(string s, int i) =>
        PersianText.NormalizeAt(s, i) is { } c && !(c is '\u200D' or '\u200E' or '\u200F' or (>= '\u202A' and <= '\u202E')) ? c : null;

    public static string IndexNormalize(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
            if (IndexAt(s, i) is { } c) sb.Append(c);
        return sb.ToString();
    }

    /// <summary>Normalised text plus, for every normalised character, its index in the original (for snippets).</summary>
    public static (string Text, int[] Map) IndexNormalizeWithMap(string s)
    {
        var sb = new StringBuilder(s.Length);
        var map = new List<int>(s.Length);
        for (var i = 0; i < s.Length; i++)
            if (IndexAt(s, i) is { } c) { sb.Append(c); map.Add(i); }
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
