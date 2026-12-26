using System.Text;
using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Documents.Extraction;

/// <summary>A structural marker at the start of a paragraph of Persian legal/regulatory text.</summary>
/// <param name="Level">1 باب · 2 فصل · 3 بخش/مبحث · 4 ماده · 5 تبصره · 6 بند (list item)</param>
public sealed record LegalMarker(int Level, string Label, bool IsListItem = false);

/// <summary>
/// Recognises the structure of Iranian laws, circulars and bank instructions: «باب»، «فصل»، «بخش/مبحث»، «ماده ۱۲ -»،
/// «ماده واحده»، «تبصره ۲:»، «بند الف -» and lettered/numbered items («الف)»، «۳-»). A reference inside a sentence
/// («طبق ماده ۱۲ …») is not a marker: only the start of a paragraph counts, and word-numbered articles need a separator.
/// </summary>
public static partial class LegalStructure
{
    private const string Sep = @"[\-–—ـ:.)]";

    [GeneratedRegex(@"^باب\s+(?<n>[^\s\-–—ـ:.]+(?:\s+[^\s\-–—ـ:.]+)?)")] private static partial Regex Book();
    [GeneratedRegex(@"^فصل\s+(?<n>[^\s\-–—ـ:.]+(?:\s+[^\s\-–—ـ:.]+)?)")] private static partial Regex Chapter();
    [GeneratedRegex(@"^(?<w>بخش|مبحث)\s+(?<n>[^\s\-–—ـ:.]+(?:\s+[^\s\-–—ـ:.]+)?)")] private static partial Regex Section();
    [GeneratedRegex(@"^ماده\s*(?<n>\d+|واحده)(?=\s|$|[\-–—ـ:.)])")] private static partial Regex ArticleNum();
    [GeneratedRegex(@"^ماده\s+(?<n>[^\d\s\-–—ـ:.]+(?:\s+و\s+[^\d\s\-–—ـ:.]+){0,3})\s*[\-–—ـ:]")] private static partial Regex ArticleWord();
    [GeneratedRegex(@"^تبصره(?:\s*(?<n>\d+)(?=\s|$|[\-–—ـ:.)])|\s+(?<n>[^\d\s\-–—ـ:.]+)\s*[\-–—ـ:]|\s*[\-–—ـ:]|\s*$)")] private static partial Regex Note();
    [GeneratedRegex(@"^بند\s+(?<n>[^\s\-–—ـ:.)]+)\s*[\-–—ـ:)]")] private static partial Regex Clause();
    [GeneratedRegex(@"^(?<n>الف|ب|پ|ت|ث|ج|چ|ح|خ|د|ذ|ر|ز|ژ|س|ش|ص|ض|ط|ظ|ع|غ|ف|ق|ک|گ|ل|م|ن|و|ه|ی)\s*[\-–—ـ)]\s*\S")] private static partial Regex LetterItem();
    [GeneratedRegex(@"^(?<n>\d{1,3})\s*[\-–—ـ)]\s*\S")] private static partial Regex NumberItem();
    [GeneratedRegex(@"^[•●▪◦■□➢►\-–*]\s+\S")] private static partial Regex Bullet();

    /// <summary>Light normalisation for matching only: Arabic yeh/kaf, tatweel and diacritics, digits to Latin.</summary>
    private static string Prep(string s)
    {
        var sb = new StringBuilder(Math.Min(s.Length, 160));
        foreach (var ch in s.AsSpan(0, Math.Min(s.Length, 160)))
        {
            switch (ch)
            {
                case 'ي' or 'ى': sb.Append('ی'); break;
                case 'ك': sb.Append('ک'); break;
                case 'ـ' when sb.Length > 0 && sb[^1] != ' ' && !char.IsDigit(sb[^1]): break; // tatweel inside a word; as a separator («۱۲ـ») it stays
                case >= 'ً' and <= 'ْ' or 'ٰ' or 'ٔ': break;
                default: sb.Append(ch); break;
            }
        }
        return PersianText.ToLatinDigits(sb.ToString()).TrimStart();
    }

    private static string Num(string n) => PersianText.ToPersianDigits(n.Trim());

    public static LegalMarker? Detect(string paragraph)
    {
        if (string.IsNullOrWhiteSpace(paragraph)) return null;
        var s = Prep(paragraph);
        var shortLine = paragraph.Trim().Length <= 100;
        Match m;
        if ((m = ArticleNum().Match(s)).Success || (m = ArticleWord().Match(s)).Success)
            return new LegalMarker(4, "ماده " + Num(m.Groups["n"].Value));
        if ((m = Note().Match(s)).Success)
            return new LegalMarker(5, m.Groups["n"].Success && m.Groups["n"].Value.Length > 0 ? "تبصره " + Num(m.Groups["n"].Value) : "تبصره");
        if (shortLine && (m = Book().Match(s)).Success) return new LegalMarker(1, Title(paragraph, "باب " + Num(m.Groups["n"].Value)));
        if (shortLine && (m = Chapter().Match(s)).Success) return new LegalMarker(2, Title(paragraph, "فصل " + Num(m.Groups["n"].Value)));
        if (shortLine && (m = Section().Match(s)).Success) return new LegalMarker(3, Title(paragraph, m.Groups["w"].Value + " " + Num(m.Groups["n"].Value)));
        if ((m = Clause().Match(s)).Success) return new LegalMarker(6, "بند " + Num(m.Groups["n"].Value), true);
        if ((m = LetterItem().Match(s)).Success) return new LegalMarker(6, "بند " + m.Groups["n"].Value, true);
        if ((m = NumberItem().Match(s)).Success) return new LegalMarker(6, "بند " + Num(m.Groups["n"].Value), true);
        if (Bullet().IsMatch(s)) return new LegalMarker(6, "", true);
        return null;
    }

    /// <summary>A short heading line is its own label («فصل دوم - تسهیلات قرض‌الحسنه»); a long one gets the short form.</summary>
    private static string Title(string paragraph, string shortForm)
    {
        var t = paragraph.Trim();
        return t.Length <= 60 ? t.TrimEnd(':', '-', '–', 'ـ', ' ') : shortForm;
    }
}
