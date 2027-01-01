// The small markdown subset of comments (docs/spec/WORK.md §D): **bold** and __bold__, *italics* and _italics_,
// `code`, fenced code blocks (```), lists («- » «* » «+ », «1. » or «۱. ») and links — [text](address) and bare
// addresses — to http and https only. The text becomes a tree that Markdown.tsx renders as React elements, never as
// HTML: anything else, an HTML tag or a javascript: address included, stays plain text. The server takes the same
// marks away for notifications (Modules/Forms/Services/Collaboration.cs Plain): a mark of bold or italics neither
// follows nor precedes a letter or digit, so «snake_case» and «۲*۳*۴» stay as written.

export type MdInline =
  | { type: "text"; text: string }
  | { type: "strong"; children: MdInline[] }
  | { type: "em"; children: MdInline[] }
  | { type: "code"; text: string }
  | { type: "link"; href: string; children: MdInline[] };

export type MdList = { type: "list"; ordered: boolean; start: number; items: MdInline[][] };

export type MdBlock =
  | { type: "paragraph"; lines: MdInline[][] }
  | MdList
  | { type: "code"; text: string };

const FENCE = /^[ \t]*```/;
const FENCE_END = /^[ \t]*```[ \t]*$/;
const BULLET = /^[ \t]*[-*+][ \t]+(.*)$/;
const NUMBERED = /^[ \t]*([0-9۰-۹]{1,9})[.)][ \t]+(.*)$/;

/** Characters a mark of bold or italics may not follow or precede. */
const WORDISH = /[\p{L}\p{N}*_]/u;
const isSpace = (c: string | undefined) => c === undefined || /\s/.test(c);

const digits = (s: string) => Number(s.replace(/[۰-۹]/g, (d) => String(d.charCodeAt(0) - 0x06f0)));

/** The address, when it is one a link may open: http or https, nothing else. */
export function safeHref(address: string): string | null {
  if (!/^https?:\/\//i.test(address)) return null;
  try {
    const url = new URL(address);
    return url.protocol === "http:" || url.protocol === "https:" ? address : null;
  } catch {
    return null;
  }
}

/** A comment's text as blocks: paragraphs (their lines kept), lists and code blocks. */
export function parseMarkdown(text: string): MdBlock[] {
  const lines = text.replace(/\r\n?/g, "\n").split("\n");
  const blocks: MdBlock[] = [];
  let paragraph: MdInline[][] | null = null;
  let list: MdList | null = null;
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i];
    if (FENCE.test(line)) {
      // to the closing fence, or the end of the text
      const body: string[] = [];
      for (i++; i < lines.length && !FENCE_END.test(lines[i]); i++) body.push(lines[i]);
      blocks.push({ type: "code", text: body.join("\n") });
      paragraph = null;
      list = null;
      continue;
    }
    if (line.trim() === "") {
      paragraph = null;
      list = null;
      continue;
    }
    const bullet = BULLET.exec(line);
    const numbered = bullet ? null : NUMBERED.exec(line);
    if (bullet || numbered) {
      const ordered = !!numbered;
      if (!list || list.ordered !== ordered) {
        list = { type: "list", ordered, start: numbered ? digits(numbered[1]) : 1, items: [] };
        blocks.push(list);
      }
      list.items.push(parseInline(bullet ? bullet[1] : numbered![2]));
      paragraph = null;
      continue;
    }
    list = null;
    if (!paragraph) {
      paragraph = [];
      blocks.push({ type: "paragraph", lines: paragraph });
    }
    paragraph.push(parseInline(line));
  }
  return blocks;
}

/** Bold or italics starting at `i` (a «*» or «_»), if the marks there open and close one. */
function emphasis(s: string, i: number, links: Links): { node: MdInline; end: number } | null {
  const mark = s[i];
  if (i > 0 && WORDISH.test(s[i - 1])) return null;
  if (s[i + 1] === mark) {
    // bold: the text starts and ends with a non-space; the first closing pair that fits ends it
    if (isSpace(s[i + 2])) return null;
    for (let j = i + 3; j + 1 < s.length; j++)
      if (s[j] === mark && s[j + 1] === mark && !isSpace(s[j - 1]) && !WORDISH.test(s[j + 2] ?? " "))
        return { node: { type: "strong", children: parseInline(s.slice(i + 2, j), links) }, end: j + 2 };
    return null;
  }
  // italics: no «*» or «_» inside
  if (isSpace(s[i + 1]) || s[i + 1] === "*" || s[i + 1] === "_") return null;
  let j = i + 1;
  while (j < s.length && s[j] !== "*" && s[j] !== "_") j++;
  if (s[j] !== mark || isSpace(s[j - 1]) || WORDISH.test(s[j + 1] ?? " ")) return null;
  return { node: { type: "em", children: [{ type: "text", text: s.slice(i + 1, j) }] }, end: j + 1 };
}

const LINK = /^\[([^\]\n]+)\]\(([^\s)]+)\)/;
const BARE = /^https?:\/\/[^\s<>"'()[\]]+/i;
/** Punctuation that ends a sentence after a bare address rather than belonging to it. */
const TRAILING = /[.,;:!?،؛»«]+$/;

/** Which links a text may have: those safeHref allows, none (inside a link's own text), or what a page of ours decides
 *  (the setup guide also has links to its own sections: lib/markdownDoc.ts). */
export type Links = boolean | ((address: string) => string | null);

/** One line's text, marks and links. */
export function parseInline(s: string, links: Links = true): MdInline[] {
  const allowed = typeof links === "function" ? links : safeHref;
  const out: MdInline[] = [];
  let buf = "";
  const flush = () => {
    if (buf) out.push({ type: "text", text: buf });
    buf = "";
  };
  for (let i = 0; i < s.length;) {
    const c = s[i];
    if (c === "`") {
      const end = s.indexOf("`", i + 1);
      if (end > i + 1) {
        flush();
        out.push({ type: "code", text: s.slice(i + 1, end) });
        i = end + 1;
        continue;
      }
    }
    if (links && c === "[") {
      const m = LINK.exec(s.slice(i));
      const href = m ? allowed(m[2]) : null;
      if (m && href) {
        flush();
        out.push({ type: "link", href, children: parseInline(m[1], false) });
        i += m[0].length;
        continue;
      }
    }
    if (links && (c === "h" || c === "H") && (i === 0 || !/[\p{L}\p{N}]/u.test(s[i - 1]))) {
      const m = BARE.exec(s.slice(i));
      const address = m ? m[0].replace(TRAILING, "") : "";
      const href = address ? safeHref(address) : null;
      if (href && /^https?:\/\/[^/]/i.test(href)) {
        flush();
        out.push({ type: "link", href, children: [{ type: "text", text: address }] });
        i += address.length;
        continue;
      }
    }
    if (c === "*" || c === "_") {
      const e = emphasis(s, i, links);
      if (e) {
        flush();
        out.push(e.node);
        i = e.end;
        continue;
      }
    }
    buf += c;
    i++;
  }
  flush();
  return out;
}
