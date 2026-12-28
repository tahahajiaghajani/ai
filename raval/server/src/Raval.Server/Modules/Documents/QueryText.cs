using System.Text.RegularExpressions;
using Raval.Core.Persian;

namespace Raval.Modules.Documents;

/// <summary>A significant word of a question: its normalised form and the prefix used for matching («تسهیلاتی» → «تسهیل»).</summary>
public sealed record QueryTerm(string Word, string Stem)
{
    public bool Prefix => Stem.Length >= 3;
}

/// <summary>Question → search terms (Persian stop words and question words removed, light suffix stripping),
/// tsquery text, lexical coverage of a passage, snippets around the matches and citation markers in answers.</summary>
public static partial class QueryText
{
    private static readonly HashSet<string> Stop =
    [
        "و", "در", "به", "از", "که", "این", "ان", "انها", "اینها", "را", "رو", "با", "است", "هست", "نیست", "هستند", "برای", "یک", "یه", "تا",
        "می", "نمی", "شود", "نشود", "شده", "شد", "میشود", "میشه", "کرد", "کند", "کنند", "کنیم", "کنید", "کرده", "ها", "های", "هایی", "ای", "اي",
        "چه", "چی", "چیست", "چیه", "ایا", "کدام", "کدوم", "چگونه", "چطور", "چطوری", "چرا", "چند", "چقدر", "کجا", "کی", "کسی", "چیزی",
        "باید", "هم", "نیز", "یا", "اگر", "اما", "ولی", "بر", "روی", "پس", "بود", "باشد", "باشند", "دارد", "دارند", "داشت", "داره",
        "خود", "ما", "من", "تو", "او", "شما", "ایشان", "همه", "هر", "دیگر", "بین", "درباره", "مورد", "طبق", "توسط", "وجود", "مربوط",
        "لطفا", "بفرمایید", "بگو", "بگویید", "توضیح", "بده", "بدهید", "دهید", "بیان", "شرح", "میخواهم", "بدانم", "بدونم",
        "the", "a", "an", "of", "in", "on", "and", "or", "to", "is", "are", "what", "how", "why", "which", "for", "with", "about", "does", "do",
    ];

    private static readonly string[] Suffixes = ["هایی", "های", "ها", "ترین", "تر", "ات", "ان", "ای", "یی", "ی"];

    [GeneratedRegex(@"[^\p{L}\p{N}]+")] private static partial Regex NonWord();

    /// <summary>Significant terms of a question, in order, without duplicates (at most 12).</summary>
    public static List<QueryTerm> Terms(string? query)
    {
        var result = new List<QueryTerm>();
        if (string.IsNullOrWhiteSpace(query)) return result;
        var seen = new HashSet<string>();
        foreach (var w in NonWord().Split(DocText.IndexNormalize(query)))
        {
            if (w.Length == 0 || Stop.Contains(w)) continue;
            var numeric = w.All(char.IsDigit);
            if (!numeric && w.Length < 2) continue;
            if (!seen.Add(w)) continue;
            result.Add(new QueryTerm(w, numeric ? w : Stem(w)));
            if (result.Count >= 12) break;
        }
        return result;
    }

    /// <summary>Strips one common Persian suffix when at least three letters remain.</summary>
    public static string Stem(string w)
    {
        if (w.Length < 5) return w;
        foreach (var s in Suffixes)
            if (w.EndsWith(s, StringComparison.Ordinal) && w.Length - s.Length >= 3) return w[..^s.Length];
        return w;
    }

    /// <summary>OR-query for to_tsquery('simple', …): prefix match on stems of three letters or more.</summary>
    public static string? TsQuery(IReadOnlyList<QueryTerm> terms)
    {
        if (terms.Count == 0) return null;
        return string.Join(" | ", terms.Select(t => "'" + t.Stem.Replace("'", "''").Replace("\\", "") + "'" + (t.Prefix && !t.Stem.All(char.IsDigit) ? ":*" : "")));
    }

    /// <summary>Share of the terms found in the (normalised) passage: a word starting with the stem, or the exact number.</summary>
    public static double Coverage(IReadOnlyList<QueryTerm> terms, string normalizedText)
    {
        if (terms.Count == 0) return 0;
        var words = NonWord().Split(normalizedText).Where(w => w.Length > 0).ToList();
        var found = 0;
        foreach (var t in terms)
        {
            var numeric = t.Stem.All(char.IsDigit);
            if (words.Any(w => numeric ? w == t.Stem : t.Prefix ? w.StartsWith(t.Stem, StringComparison.Ordinal) : w == t.Stem))
                found++;
        }
        return (double)found / terms.Count;
    }

    /// <summary>About <paramref name="length"/> characters of the original text around the first match.</summary>
    public static string Snippet(string content, IReadOnlyList<QueryTerm> terms, int length = 260)
    {
        var text = content.Replace('\n', ' ');
        if (text.Length <= length) return text.Trim();
        var (norm, map) = DocText.IndexNormalizeWithMap(text);
        var best = -1;
        foreach (var t in terms)
        {
            var i = 0;
            while ((i = norm.IndexOf(t.Stem, i, StringComparison.Ordinal)) >= 0)
            {
                // a match at the start of a word
                if (i == 0 || !char.IsLetterOrDigit(norm[i - 1])) { if (best < 0 || i < best) best = i; break; }
                i++;
            }
        }
        var center = best < 0 ? 0 : map[Math.Min(best, map.Length - 1)];
        var start = Math.Max(0, center - length / 3);
        if (start > 0)
        {
            var space = text.IndexOf(' ', start);
            if (space > 0 && space - start < 30) start = space + 1;
        }
        var end = Math.Min(text.Length, start + length);
        if (end < text.Length)
        {
            var space = text.LastIndexOf(' ', end);
            if (space > start + length / 2) end = space;
        }
        return (start > 0 ? "… " : "") + text[start..end].Trim() + (end < text.Length ? " …" : "");
    }

    [GeneratedRegex(@"\[\s*([0-9۰-۹٠-٩]{1,3}(?:\s*[,،]\s*[0-9۰-۹٠-٩]{1,3})*)\s*\]")] private static partial Regex Marker();

    /// <summary>Citation numbers used in an answer («[۱]», «[2]», «[1، 3]»), in order of first use.</summary>
    public static List<int> Citations(string answer)
    {
        var list = new List<int>();
        foreach (Match m in Marker().Matches(answer))
            foreach (var part in m.Groups[1].Value.Split([',', '،'], StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(PersianText.ToLatinDigits(part.Trim()), out var n) && !list.Contains(n)) list.Add(n);
        return list;
    }

    /// <summary>The answer with markers normalised to «[n]» and numbers outside 1..<paramref name="max"/> removed.</summary>
    public static string CleanCitations(string answer, int max) =>
        Marker().Replace(answer, m =>
        {
            var valid = m.Groups[1].Value.Split([',', '،'], StringSplitOptions.RemoveEmptyEntries)
                .Select(p => int.TryParse(PersianText.ToLatinDigits(p.Trim()), out var n) ? n : 0)
                .Where(n => n >= 1 && n <= max).Distinct().ToList();
            return valid.Count == 0 ? "" : string.Concat(valid.Select(n => $"[{n}]"));
        });

    [GeneratedRegex(@"[.!?؟؛;\n]+")] private static partial Regex SentenceEnd();

    /// <summary>
    /// Sources an answer rests on when the model wrote no citation markers (small local models often answer from the
    /// sources without them): for each sentence with at least three significant words, the passage that holds the most
    /// of them (stems, numbers exact), if it holds at least <paramref name="min"/> of them. 1-based source numbers in
    /// order of first match. Deterministic and local: only what the passages literally support is attributed.
    /// </summary>
    public static List<int> MatchSources(string answer, IReadOnlyList<string> passages, double min = 0.6)
    {
        var result = new List<int>();
        if (passages.Count == 0 || string.IsNullOrWhiteSpace(answer)) return result;
        var normalized = passages.Select(p => DocText.IndexNormalize(p)).ToList();
        foreach (var sentence in SentenceEnd().Split(answer))
        {
            var terms = Terms(sentence);
            if (terms.Count < 3) continue;
            var best = -1;
            var bestCoverage = 0.0;
            for (var i = 0; i < normalized.Count; i++)
            {
                var c = Coverage(terms, normalized[i]);
                if (c > bestCoverage) { bestCoverage = c; best = i; }
            }
            if (best >= 0 && bestCoverage >= min && !result.Contains(best + 1)) result.Add(best + 1);
        }
        return result;
    }

    public const string NotFound = "پاسخ در اسناد پیدا نشد";

    /// <summary>The model said the sources do not contain the answer.</summary>
    public static bool SaysNotFound(string answer)
    {
        var n = DocText.IndexNormalize(answer);
        return n.Contains(DocText.IndexNormalize(NotFound), StringComparison.Ordinal) || n.Contains("در اسناد یافت نشد", StringComparison.Ordinal) ||
               n.Contains("در منابع پیدا نشد", StringComparison.Ordinal) || n.Contains("در منابع یافت نشد", StringComparison.Ordinal);
    }

    /// <summary>Text safe to put between source delimiters in a prompt.</summary>
    public static string Neutralize(string s) => s.Replace("<<<", "‹‹‹").Replace(">>>", "›››");
}
