using System.Text;
using System.Text.RegularExpressions;
using Raval.Modules.Documents.Extraction;

namespace Raval.Modules.Documents;

/// <summary>A piece of a document indexed for search and answers. <see cref="Heading"/> is the section path
/// («فصل دوم › ماده ۱۲ › تبصره ۱»); <see cref="Page"/>–<see cref="PageEnd"/> the pages it covers.</summary>
public sealed record Chunk(int Ord, string? Heading, int? Page, int? PageEnd, string Content, int Tokens, string Kind);

public sealed record ChunkOptions(int TargetTokens = 650, int MaxTokens = 800, int OverlapTokens = 80)
{
    public static ChunkOptions From(DocumentSettings s) =>
        new(Math.Clamp(s.ChunkTargetTokens, 100, 4000), Math.Clamp(Math.Max(s.ChunkMaxTokens, s.ChunkTargetTokens), 120, 6000), Math.Clamp(s.ChunkOverlapTokens, 0, 1000));
}

/// <summary>
/// Structure-aware chunking. Headings and the Persian legal structure («باب › فصل › بخش › ماده › تبصره › بند») form
/// a section path; a chunk never crosses a chapter/heading boundary, articles are merged while they fit the target
/// size (≈650 tokens), notes and clauses stay with their article when they fit the maximum (≈800), and a section
/// longer than the maximum is split at paragraphs, then sentences, with an overlap so no sentence loses its context.
/// Table rows (spreadsheets, CSV) are grouped without overlap.
/// </summary>
public static partial class Chunker
{
    /// <summary>A paragraph of a chunk: its section path (all levels), the section above articles, its article.</summary>
    private sealed record Unit(string Text, int? Page, int Tokens, string Path, string Section, string? Article, bool Table);

    [GeneratedRegex(@"(?<=[.!?؟؛])\s+|\n+")] private static partial Regex SentenceBreak();

    public static List<Chunk> Split(IReadOnlyList<TextBlock> blocks, ChunkOptions? options = null)
    {
        var o = options ?? new ChunkOptions();
        var chunks = new List<Chunk>();
        var path = new SortedDictionary<int, string>();   // level → label
        var current = new List<Unit>();
        var tokens = 0;
        string? carry = null;                             // overlap tail of the previous chunk of the same section
        int? carryPage = null;
        var continuation = false;                         // the current chunk continues a section split for size

        string PathText() => string.Join(" › ", path.Values.Where(v => v.Length > 0));
        string SectionText() => string.Join(" › ", path.Where(kv => kv.Key < 4).Select(kv => kv.Value).Where(v => v.Length > 0));
        string? Article() => path.TryGetValue(4, out var a) ? a : null;

        void Flush(bool overlap)
        {
            if (current.Count == 0) { carry = null; return; }
            var table = current.All(u => u.Table);
            var content = string.Join("\n", current.Select(u => u.Text)).Trim();
            if (content.Length > 0)
            {
                // the path of the first paragraph that has one (a preamble line before the first article has none); several
                // articles: the section above them and the range «ماده ۱ تا ماده ۳»
                var heading = (current.FirstOrDefault(u => u.Path.Length > 0) ?? current[0]).Path;
                var articles = current.Select(u => u.Article).Where(a => a is not null).Distinct().ToList();
                if (articles.Count > 1)
                {
                    var section = current.Select(u => u.Section).FirstOrDefault(x => x.Length > 0) ?? "";
                    heading = (section.Length > 0 ? section + " › " : "") + articles[0] + " تا " + articles[^1];
                }
                var pages = current.Where(u => u.Page is not null).Select(u => u.Page!.Value).ToList();
                chunks.Add(new Chunk(chunks.Count, heading.Length > 0 ? heading.Trim() : null, pages.Count > 0 ? pages.Min() : null,
                    pages.Count > 0 ? pages.Max() : null, content, DocText.EstimateTokens(content), table ? "table" : "text"));
            }
            if (overlap && !table && o.OverlapTokens > 0)
            {
                carry = Tail(content, o.OverlapTokens);
                carryPage = current[^1].Page;
            }
            else carry = null;
            current.Clear();
            tokens = 0;
            continuation = false;
        }

        void Add(string text, int? page, bool table)
        {
            var t = DocText.EstimateTokens(text);
            if (current.Count > 0 && tokens + t > o.MaxTokens) Flush(overlap: true);
            if (current.Count == 0 && carry is not null)
            {
                // continuation of the same section: start with the end of the previous chunk
                current.Add(new Unit(carry, carryPage, DocText.EstimateTokens(carry), PathText(), SectionText(), Article(), false));
                tokens += DocText.EstimateTokens(carry);
                carry = null;
                continuation = true;
            }
            if (t > o.MaxTokens)
            {
                // one paragraph longer than a chunk: sentences, then word windows
                foreach (var piece in Pieces(text, o.TargetTokens))
                {
                    var pt = DocText.EstimateTokens(piece);
                    if (current.Count > 0 && tokens + pt > o.MaxTokens) Flush(overlap: true);
                    if (current.Count == 0 && carry is not null)
                    {
                        current.Add(new Unit(carry, carryPage, DocText.EstimateTokens(carry), PathText(), SectionText(), Article(), false));
                        tokens += DocText.EstimateTokens(carry);
                        carry = null;
                        continuation = true;
                    }
                    current.Add(new Unit(piece, page, pt, PathText(), SectionText(), Article(), table));
                    tokens += pt;
                }
                return;
            }
            current.Add(new Unit(text, page, t, PathText(), SectionText(), Article(), table));
            tokens += t;
        }

        void SetPath(int level, string label)
        {
            foreach (var k in path.Keys.Where(k => k >= level).ToList()) path.Remove(k);
            path[level] = label;
        }

        foreach (var b in blocks)
        {
            var text = b.Text.Trim();
            if (text.Length == 0) continue;
            if (b.Kind == BlockKind.Heading)
            {
                // headings of the file (styles, larger PDF lines, markdown #) map to the top three levels
                Flush(overlap: false);
                var marker = LegalStructure.Detect(text);
                if (marker is { Level: >= 4 })
                {
                    SetPath(marker.Level, marker.Label);
                    if (text.Length > marker.Label.Length + 3) Add(text, b.Page, false);
                    continue;
                }
                SetPath(marker?.Level ?? Math.Clamp(b.Level, 1, 3), DocText.Truncate(text, 80));
                continue;
            }
            if (b.Kind == BlockKind.TableRow)
            {
                if (current.Count > 0 && !current[^1].Table) Flush(overlap: false);
                if (current.Count > 0 && tokens + DocText.EstimateTokens(text) > o.TargetTokens) Flush(overlap: false);
                Add(text, b.Page, true);
                continue;
            }
            if (current.Count > 0 && current[^1].Table) Flush(overlap: false);

            var m = LegalStructure.Detect(text);
            if (m is { Level: <= 3 })
            {
                // باب / فصل / بخش: a new chunk under the new heading; a long line keeps its text as content
                Flush(overlap: false);
                SetPath(m.Level, m.Label);
                if (text.Length > m.Label.Length + 3) Add(text, b.Page, false);
                continue;
            }
            if (m is { Level: 4 })
            {
                // a new article: merge with the previous ones only while the target size allows (never with the
                // last piece of an article that had to be split)
                var t = DocText.EstimateTokens(text);
                if (current.Count > 0 && (tokens + t > o.TargetTokens || continuation)) Flush(overlap: false);
                else carry = null;
                SetPath(4, m.Label);
                Add(text, b.Page, false);
                continue;
            }
            if (m is { Level: 5 or 6 } && m.Label.Length > 0)
            {
                SetPath(m.Level, m.Label);
                var t = DocText.EstimateTokens(text);
                if (current.Count > 0 && tokens + t > o.MaxTokens) Flush(overlap: true);
                // the path of this unit is the note/clause; its article keeps the chunk heading meaningful
                Add(text, b.Page, false);
                continue;
            }
            Add(text, b.Page, false);
        }
        Flush(overlap: false);
        return chunks;
    }

    /// <summary>The last sentences of a text, about <paramref name="tokens"/> long.</summary>
    private static string Tail(string text, int tokens)
    {
        var sentences = SentenceBreak().Split(text).Where(s => s.Trim().Length > 0).ToList();
        var sb = new List<string>();
        var n = 0;
        for (var i = sentences.Count - 1; i >= 0; i--)
        {
            var t = DocText.EstimateTokens(sentences[i]);
            if (n + t > tokens && sb.Count > 0) break;
            sb.Insert(0, sentences[i].Trim());
            n += t;
            if (n >= tokens) break;
        }
        var tail = string.Join(" ", sb);
        // one very long last sentence: its last words
        if (DocText.EstimateTokens(tail) > tokens * 2)
        {
            var words = tail.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var keep = new List<string>();
            var len = 0;
            for (var i = words.Length - 1; i >= 0 && DocText.EstimateTokens(string.Join(' ', keep)) < tokens; i--)
            {
                keep.Insert(0, words[i]);
                len += words[i].Length;
            }
            tail = "… " + string.Join(' ', keep);
        }
        return tail;
    }

    /// <summary>Splits a long paragraph into pieces of about <paramref name="target"/> tokens at sentence ends, or at
    /// word boundaries when a sentence alone is too long.</summary>
    private static IEnumerable<string> Pieces(string text, int target)
    {
        var sb = new StringBuilder();
        foreach (var sentence in SentenceBreak().Split(text).Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            if (DocText.EstimateTokens(sentence) > target)
            {
                if (sb.Length > 0) { yield return sb.ToString(); sb.Clear(); }
                var words = sentence.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var w = new StringBuilder();
                foreach (var word in words)
                {
                    if (w.Length > 0 && DocText.EstimateTokens(w.ToString()) + DocText.EstimateTokens(word) > target)
                    {
                        yield return w.ToString();
                        w.Clear();
                    }
                    if (w.Length > 0) w.Append(' ');
                    w.Append(word);
                }
                if (w.Length > 0) yield return w.ToString();
                continue;
            }
            if (sb.Length > 0 && DocText.EstimateTokens(sb.ToString()) + DocText.EstimateTokens(sentence) > target)
            {
                yield return sb.ToString();
                sb.Clear();
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(sentence);
        }
        if (sb.Length > 0) yield return sb.ToString();
    }

    /// <summary>The text sent to the embedding model: section path and content.</summary>
    public static string EmbeddingInput(string? heading, string content)
    {
        var s = string.IsNullOrEmpty(heading) ? content : heading + "\n" + content;
        return s.Length <= 3000 ? s : s[..3000];
    }
}
