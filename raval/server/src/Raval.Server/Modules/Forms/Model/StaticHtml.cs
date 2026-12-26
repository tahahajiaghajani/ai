using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Raval.Modules.Forms.Model;

/// <summary>
/// The static HTML of «متن ثابت» (html) components reduced to the allowlist of <c>sanitizeHtml</c> in
/// web/src/components/forms/FormRenderer.tsx: a few formatting tags without attributes and links with a safe href that open
/// in a new tab. Scripts, styles and embedded content are dropped with what is in them, any other tag is unwrapped (its
/// content stays, cleaned) and text is escaped. The result is written afresh from the tokens (allowed tag names and
/// escaped text only), so whatever the input holds the output carries nothing else. Schemas are cleaned when they are
/// saved, restored and published; the browser cleans the content again before it shows it.
/// </summary>
public static partial class StaticHtml
{
    private static readonly HashSet<string> Allowed = new(StringComparer.Ordinal)
    {
        "b", "strong", "i", "em", "u", "br", "p", "ul", "ol", "li", "h1", "h2", "h3", "h4", "span", "div", "a", "small", "blockquote", "hr",
        "table", "thead", "tbody", "tr", "td", "th",
    };

    private static readonly HashSet<string> Void = new(StringComparer.Ordinal) { "br", "hr" };

    /// <summary>Dropped with everything in them (the same list as the browser's).</summary>
    private static readonly HashSet<string> Dropped = new(StringComparer.Ordinal)
    {
        "script", "style", "iframe", "frame", "frameset", "object", "embed", "applet", "template", "svg", "math",
        "noscript", "noembed", "noframes", "textarea", "title", "xmp", "plaintext",
    };

    /// <summary>Elements whose content is text up to their end tag (no tags are read inside them).</summary>
    private static readonly HashSet<string> RawText = new(StringComparer.Ordinal)
    {
        "script", "style", "iframe", "noscript", "noembed", "noframes", "textarea", "title", "xmp",
    };

    /// <summary>Deeper nesting of allowed elements is unwrapped (keeps the browser's work bounded).</summary>
    private const int MaxDepth = 100;

    [GeneratedRegex("^(https?:|mailto:|/)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SafeHref();

    [GeneratedRegex(@"\G&(#[0-9]{1,7};|#[xX][0-9a-fA-F]{1,6};|[a-zA-Z][a-zA-Z0-9]{1,31};)")]
    private static partial Regex Entity();

    /// <summary>The content of every html component of a schema cleaned in place; true when any changed.</summary>
    public static bool CleanSchema(JsonNode? node)
    {
        var changed = false;
        switch (node)
        {
            case JsonObject o:
                if (J.Str(o, "type") == "html" && o["content"] is JsonValue v && J.Text(v) is { } content)
                {
                    var clean = Sanitize(content);
                    if (clean != content)
                    {
                        o["content"] = clean;
                        changed = true;
                    }
                }
                foreach (var (_, child) in o.ToList()) changed |= CleanSchema(child);
                break;
            case JsonArray a:
                foreach (var child in a.ToList()) changed |= CleanSchema(child);
                break;
        }
        return changed;
    }

    public static string Sanitize(string? html)
    {
        if (string.IsNullOrEmpty(html)) return "";
        var s = html;
        var n = s.Length;
        var sb = new StringBuilder(n);
        var open = new List<string>();
        string? dropping = null; // a dropped element whose content (tags included) is being skipped
        var dropDepth = 0;
        var i = 0;
        while (i < n)
        {
            var ch = s[i];
            if (ch != '<')
            {
                var next = s.IndexOf('<', i);
                if (next < 0) next = n;
                if (dropping is null) Text(sb, s, i, next);
                i = next;
                continue;
            }
            // markup declarations, comments and processing instructions: dropped
            if (i + 1 < n && s[i + 1] == '!')
            {
                if (string.CompareOrdinal(s, i, "<!--", 0, 4) == 0)
                {
                    var end = s.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                }
                else i = After(s, '>', i + 2);
                continue;
            }
            if (i + 1 < n && s[i + 1] == '?')
            {
                i = After(s, '>', i + 2);
                continue;
            }
            if (i + 1 < n && s[i + 1] == '/')
            {
                if (i + 2 < n && char.IsAsciiLetter(s[i + 2]))
                {
                    var (name, _, _, end) = Tag(s, i + 2);
                    i = end;
                    if (end > n) break; // the input ended inside the tag: dropped, as browsers do
                    if (dropping is not null)
                    {
                        if (name == dropping && --dropDepth == 0) dropping = null;
                        continue;
                    }
                    var at = open.LastIndexOf(name);
                    if (at < 0) continue; // nothing of that name is open (or it was unwrapped): dropped
                    for (var k = open.Count - 1; k >= at; k--) sb.Append("</").Append(open[k]).Append('>');
                    open.RemoveRange(at, open.Count - at);
                }
                else i = After(s, '>', i + 2); // </> and bogus end tags: dropped
                continue;
            }
            if (i + 1 < n && char.IsAsciiLetter(s[i + 1]))
            {
                var (name, href, selfClosing, end) = Tag(s, i + 1);
                if (end > n) break;
                i = end;
                if (name == "plaintext") break; // everything after it is its text: dropped with it
                if (RawText.Contains(name))
                {
                    // its text runs to its own end tag; nothing in it is markup
                    i = RawTextEnd(s, name, i);
                    continue;
                }
                // "/>" closes only void and foreign (svg, math) elements; on any other HTML element it is ignored, as in browsers
                var empty = name is "frame" or "embed" || (selfClosing && name is "svg" or "math");
                if (dropping is not null)
                {
                    if (name == dropping && !empty) dropDepth++;
                    continue;
                }
                if (Dropped.Contains(name))
                {
                    if (!empty)
                    {
                        dropping = name;
                        dropDepth = 1;
                    }
                    continue;
                }
                if (!Allowed.Contains(name)) continue; // unwrapped: the tag goes, its content stays
                if (Void.Contains(name))
                {
                    sb.Append('<').Append(name).Append('>');
                    continue;
                }
                if (open.Count >= MaxDepth) continue;
                sb.Append('<').Append(name);
                if (name == "a")
                {
                    var link = href is null ? null : System.Net.WebUtility.HtmlDecode(href).Trim();
                    if (!string.IsNullOrEmpty(link) && SafeHref().IsMatch(link)) sb.Append(" href=\"").Append(Attr(link)).Append('"');
                    sb.Append(" target=\"_blank\" rel=\"noopener noreferrer\"");
                }
                sb.Append('>');
                open.Add(name);
                continue;
            }
            // a '<' that starts no tag is text
            if (dropping is null) sb.Append("&lt;");
            i++;
        }
        for (var k = open.Count - 1; k >= 0; k--) sb.Append("</").Append(open[k]).Append('>');
        return sb.ToString();
    }

    /// <summary>Reads a tag from its name (at <paramref name="i"/>) to after its '&gt;': the lower-case name, the raw href
    /// attribute, whether it ends with "/&gt;" and where it ends (past the input when it never does).</summary>
    private static (string Name, string? Href, bool SelfClosing, int End) Tag(string s, int i)
    {
        var n = s.Length;
        var start = i;
        while (i < n && !IsSpace(s[i]) && s[i] != '/' && s[i] != '>') i++;
        var name = s[start..i].ToLowerInvariant();
        string? href = null;
        var selfClosing = false;
        while (i < n)
        {
            var c = s[i];
            if (IsSpace(c)) { i++; continue; }
            if (c == '>') return (name, href, selfClosing, i + 1);
            if (c == '/')
            {
                i++;
                selfClosing = i < n && s[i] == '>';
                continue;
            }
            selfClosing = false;
            // attribute name: up to a space, '/', '>' or '=' (a first '=' belongs to the name)
            var nameStart = i;
            i++;
            while (i < n && !IsSpace(s[i]) && s[i] != '/' && s[i] != '>' && s[i] != '=') i++;
            var attr = s[nameStart..i].ToLowerInvariant();
            while (i < n && IsSpace(s[i])) i++;
            if (i >= n || s[i] != '=') continue;
            i++;
            while (i < n && IsSpace(s[i])) i++;
            string value;
            if (i < n && s[i] is '"' or '\'')
            {
                var quote = s[i];
                var close = s.IndexOf(quote, i + 1);
                if (close < 0) return (name, href, false, n + 1);
                value = s[(i + 1)..close];
                i = close + 1;
            }
            else
            {
                var vStart = i;
                while (i < n && !IsSpace(s[i]) && s[i] != '>') i++;
                value = s[vStart..i];
            }
            if (attr == "href" && href is null) href = value; // the first of repeated attributes counts, as in browsers
        }
        return (name, href, false, n + 1);
    }

    /// <summary>After the end tag of a raw-text element that starts at <paramref name="i"/> (the end of the input when none).</summary>
    private static int RawTextEnd(string s, string name, int i)
    {
        var n = s.Length;
        while (true)
        {
            var at = s.IndexOf("</", i, StringComparison.Ordinal);
            if (at < 0) return n;
            var after = at + 2 + name.Length;
            if (after <= n && string.Compare(s, at + 2, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0
                && (after == n || IsSpace(s[after]) || s[after] is '/' or '>'))
            {
                var (_, _, _, end) = Tag(s, at + 2);
                return Math.Min(end, n);
            }
            i = at + 2;
        }
    }

    private static int After(string s, char c, int from)
    {
        var at = s.IndexOf(c, Math.Min(from, s.Length));
        return at < 0 ? s.Length : at + 1;
    }

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\n' or '\f' or '\r';

    /// <summary>Text as text: '&lt;' and '&gt;' escaped, character references kept and any other '&amp;' escaped.</summary>
    private static void Text(StringBuilder sb, string s, int from, int to)
    {
        for (var i = from; i < to; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '\0': break;
                case '&':
                    var m = Entity().Match(s, i);
                    if (m.Success && m.Index + m.Length <= to)
                    {
                        sb.Append(m.Value);
                        i += m.Length - 1;
                    }
                    else sb.Append("&amp;");
                    break;
                default: sb.Append(c); break;
            }
        }
    }

    private static string Attr(string value) =>
        value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
}
