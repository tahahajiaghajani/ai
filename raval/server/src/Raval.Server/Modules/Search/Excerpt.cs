using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Raval.Core.Persian;
using Raval.Modules.Documents;

namespace Raval.Modules.Search;

/// <summary>
/// A short piece of what the header search found a result by, with the words it found marked: <see cref="Text"/> and
/// <see cref="Marks"/>, each the start and the end (exclusive) of a marked word in UTF-16 code units of the text, as the
/// browser counts them. The server picks the piece from what the search reads for the person and marks it; the browser
/// only draws the marks.
/// </summary>
public sealed record Excerpt(string Text, IReadOnlyList<(int Start, int End)> Marks)
{
    public JsonObject ToJson() => new()
    {
        ["text"] = Text,
        ["marks"] = new JsonArray(Marks.Select(m => (JsonNode)new JsonArray(m.Start, m.End)).ToArray()),
    };
}

/// <summary>How a text is searched: as a record's words (<c>core.fa_tsv</c>: <see cref="PersianText.Normalize"/>) or as a
/// document's (<c>docs.index_text</c>: <see cref="DocText.IndexNormalize"/>, which also drops joiners and direction marks).</summary>
public enum SearchForm { Records, Documents }

/// <summary>A text a result may be shown by: what it is (a field's or column's label; none for a document's content), the
/// text, whether the search also reads its ZWNJ words joined (<c>docs.joined_words</c>: a document's content, name and
/// title), and whether its digits read in Persian (amounts and dates; the excerpt is cut and marked first, digits keep
/// their places).</summary>
public sealed record ExcerptSource(string? Label, string Text, bool Joined = false, bool PersianDigits = false);

/// <summary>
/// The words of a search as <c>core.fa_tsquery</c> reads them — the search form of the text, what is neither a letter nor
/// a digit a space, every word whole but the last, which is a prefix — and where they stand in a text read in the same
/// form: each word of the text that is one of them, mapped back to the text as written (a vowel mark, a hamza or a tatweel
/// at its end inside it).
/// </summary>
public sealed partial class SearchWords
{
    private readonly string[] _words;
    private SearchWords(string[] words) => _words = words;

    public int Count => _words.Length;

    /// <summary>The words of a search text; null when it has none.</summary>
    public static SearchWords? Of(string text, SearchForm form)
    {
        var normalized = PersianText.Normalize(form == SearchForm.Documents ? DocText.IndexNormalize(text) : text);
        var sb = new StringBuilder(normalized.Length);
        foreach (var c in normalized) sb.Append(char.IsLetterOrDigit(c) ? c : ' ');
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 0 ? null : new SearchWords(words);
    }

    /// <summary>A word of a text that is one or more words of the search (their indexes).</summary>
    public sealed record Hit(int Start, int End, int[] Words);

    /// <summary>The words of <paramref name="text"/> that are words of the search, in order (a document's ZWNJ words also
    /// joined, where the search reads them so: <paramref name="joined"/>).</summary>
    public List<Hit> Find(string text, SearchForm form, bool joined = false)
    {
        var hits = new List<Hit>();
        var (normalized, map) = Normalized(text, form);
        var kept = new bool[text.Length];
        foreach (var i in map) kept[i] = true;
        Scan(normalized, (start, end, words) => hits.Add(new Hit(map[start], Through(map[end - 1] + 1, kept), words)));
        if (joined && form == SearchForm.Documents)
            foreach (Match m in Spaceless().Matches(text))
            {
                if (!m.Value.Contains('\u200C')) continue;
                // the word without its ZWNJs, each of its characters mapped back to the text
                var at = new List<int>(m.Length);
                var sb = new StringBuilder(m.Length);
                for (var i = m.Index; i < m.Index + m.Length; i++)
                    if (text[i] != '\u200C') { sb.Append(text[i]); at.Add(i); }
                var (n, nmap) = Normalized(sb.ToString(), form);
                Scan(n, (start, end, words) => hits.Add(new Hit(at[nmap[start]], Through(at[nmap[end - 1]] + 1, kept), words)));
            }
        hits.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));
        return hits;
    }

    /// <summary>Calls <paramref name="found"/> for every word of a normalised text (a run of letters and digits) that is
    /// a word of the search.</summary>
    private void Scan(string normalized, Action<int, int, int[]> found)
    {
        var i = 0;
        while (i < normalized.Length)
        {
            if (!char.IsLetterOrDigit(normalized[i])) { i++; continue; }
            var start = i;
            while (i < normalized.Length && char.IsLetterOrDigit(normalized[i])) i++;
            var word = normalized.AsSpan(start, i - start);
            List<int>? which = null;
            for (var k = 0; k < _words.Length; k++)
                if (k < _words.Length - 1 ? word.SequenceEqual(_words[k]) : word.StartsWith(_words[k], StringComparison.Ordinal))
                    (which ??= []).Add(k);
            if (which is not null) found(start, i, [.. which]);
        }
    }

    /// <summary>The end of a word in the text as written: past the characters right after it that the search form drops
    /// (a vowel mark, «ء», a tatweel, an invisible mark), which are part of it.</summary>
    private static int Through(int end, bool[] kept)
    {
        while (end < kept.Length && !kept[end]) end++;
        return end;
    }

    private static (string Text, int[] Map) Normalized(string s, SearchForm form)
    {
        if (form == SearchForm.Documents) return DocText.IndexNormalizeWithMap(s);
        var sb = new StringBuilder(s.Length);
        var map = new List<int>(s.Length);
        for (var i = 0; i < s.Length; i++)
            if (PersianText.NormalizeAt(s, i) is { } c) { sb.Append(c); map.Add(i); }
        return (sb.ToString(), map.ToArray());
    }

    // a run of characters that are not spaces (docs.joined_words: [^[:space:]]*)
    [GeneratedRegex(@"\S+")]
    private static partial Regex Spaceless();
}

/// <summary>
/// The excerpt of a result of the header search (<see cref="Excerpt"/>): from its texts that the search reads for the
/// person — and nothing else — the one that holds the most words of the search the list does not show already, cut around
/// the first of them, its words marked.
/// </summary>
public static partial class Excerpts
{
    /// <summary>At most this many characters of a text (besides its label and the «…» of a cut), of them about
    /// <see cref="Before"/> before its first word.</summary>
    public const int Length = 120, Before = 30;

    /// <summary>
    /// The excerpt of a result: none when what the list shows of it (<paramref name="shown"/>: a record's title and number,
    /// a document's title or name) holds every word of the search, or when no text holds one it does not; otherwise the
    /// text holding the most such words (then the most words, then the first given). The texts are read as they are
    /// given, and no further once one holds every word of the search (none after it can come before it).
    /// </summary>
    public static Excerpt? Of(SearchWords words, SearchForm form, string? shown, IEnumerable<ExcerptSource> sources)
    {
        var seen = Seen(words, form, shown);
        if (Array.TrueForAll(seen, x => x)) return null;
        (ExcerptSource Source, string Text, List<SearchWords.Hit> Hits, int Fresh, int All)? best = null;
        foreach (var source in sources)
        {
            var text = Collapse(source.Text);
            if (text.Length == 0) continue;
            var hits = words.Find(text, form, source.Joined);
            var found = hits.SelectMany(h => h.Words).Distinct().ToList();
            var fresh = found.Count(k => !seen[k]);
            if (fresh == 0) continue;
            if (best is not { } b || fresh > b.Fresh || (fresh == b.Fresh && found.Count > b.All)) best = (source, text, hits, fresh, found.Count);
            if (found.Count == words.Count) break;
        }
        return best is { } x ? Cut(x.Source, x.Text, x.Hits, x.Hits.First(h => h.Words.Any(k => !seen[k]))) : null;
    }

    /// <summary>Whether what the list shows of a result holds every word of the search: it then has no excerpt
    /// (<see cref="Of"/>), and none of its texts need be read.</summary>
    public static bool Shows(SearchWords words, SearchForm form, string? shown) => Array.TrueForAll(Seen(words, form, shown), x => x);

    /// <summary>The words of the search that <paramref name="shown"/> holds.</summary>
    private static bool[] Seen(SearchWords words, SearchForm form, string? shown)
    {
        var seen = new bool[words.Count];
        if (!string.IsNullOrWhiteSpace(shown))
            foreach (var hit in words.Find(Collapse(shown), form, joined: form == SearchForm.Documents))
                foreach (var k in hit.Words) seen[k] = true;
        return seen;
    }

    /// <summary>The text on one line: every run of spaces and line breaks one space.</summary>
    private static string Collapse(string s) => Spaces().Replace(s, " ").Trim();

    private static Excerpt Cut(ExcerptSource source, string text, List<SearchWords.Hit> hits, SearchWords.Hit first)
    {
        int start = 0, end = text.Length;
        if (text.Length > Length)
        {
            // from a word start about Before characters before the first new word, as far as Length allows, to a word end
            start = WordStart(text, Math.Max(0, first.Start - Before), first.Start);
            end = Math.Min(text.Length, start + Length);
            // near the end of the text: the room left goes before the word
            if (end == text.Length) start = WordStart(text, Math.Min(start, text.Length - Length), first.Start);
            end = Math.Max(end, first.End);
            if (end < text.Length && text.LastIndexOf(' ', end - 1, end - first.End) is var space and >= 0) end = space;
        }
        // the words inside the piece; overlapping ones (a document's joined word and its parts) and the parts of one word
        // joined by ZWNJs are one mark
        var spans = new List<(int Start, int End)>();
        foreach (var h in hits)
        {
            var (s, e) = (Math.Max(h.Start, start), Math.Min(h.End, end));
            if (s >= e) continue;
            if (spans.Count > 0 && (s <= spans[^1].End || OnlyZwnj(text, spans[^1].End, s)))
                spans[^1] = (spans[^1].Start, Math.Max(spans[^1].End, e));
            else spans.Add((s, e));
        }
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(source.Label)) sb.Append(source.Label.Trim()).Append(": ");
        if (start > 0) sb.Append('…');
        var offset = sb.Length - start;
        var piece = text[start..end];
        // one Latin digit is one Persian digit: the marks keep their places
        sb.Append(source.PersianDigits ? PersianText.ToPersianDigits(piece) : piece);
        if (end < text.Length) sb.Append('…');
        return new Excerpt(sb.ToString(), spans.Select(m => (m.Start + offset, m.End + offset)).ToList());
    }

    /// <summary>The start of the word at or after <paramref name="from"/> (but not after <paramref name="limit"/>): a cut
    /// does not halve a word.</summary>
    private static int WordStart(string text, int from, int limit)
    {
        if (from == 0 || text[from - 1] == ' ') return from;
        var space = text.IndexOf(' ', from, limit - from);
        return space >= 0 ? space + 1 : from;
    }

    private static bool OnlyZwnj(string text, int from, int to)
    {
        for (var i = from; i < to; i++)
            if (text[i] != '\u200C') return false;
        return true;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}
