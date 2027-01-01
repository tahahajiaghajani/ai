// The Markdown of a guide that ships with the app (docs/SETUP_WEB_FA.md, shown on «راهنمای راه‌اندازی»): headings with
// anchors, paragraphs, nested lists, tables, quotes, code blocks and rules, with the inline marks of comments
// (markdownSyntax.ts). The text is ours, and still becomes a tree that is rendered as React elements, never as HTML.
import { parseInline, safeHref, type MdInline } from "@/modules/forms/collab/markdownSyntax";

export type DocBlock =
  | { type: "heading"; level: number; id: string; text: MdInline[] }
  | { type: "paragraph"; text: MdInline[] }
  | { type: "code"; text: string }
  | { type: "quote"; blocks: DocBlock[] }
  | { type: "list"; ordered: boolean; start: number; items: DocBlock[][] }
  | { type: "table"; head: MdInline[][]; rows: MdInline[][][] }
  | { type: "rule" };

const FENCE = /^\s*```/;
const HEADING = /^(#{1,6})\s+(.+?)\s*$/;
/** An anchor of a name of its own, for the heading after it: GitHub shows it as nothing and links to it. */
const ANCHOR = /^<a id="([a-z0-9-]+)"><\/a>$/;
const ITEM = /^(\s*)([-*+]|[0-9۰-۹]{1,3}[.)])\s+(.*)$/;
const RULE = /^\s*(-{3,}|\*{3,})\s*$/;
const DIVIDER = /^\s*\|?\s*:?-+:?\s*(\|\s*:?-+:?\s*)+\|?\s*$/;

const inline = (s: string) => parseInline(s, (address) => (/^#[\w-]+$/.test(address) ? address : safeHref(address)));

/** The plain text of inline marks (a heading in the table of contents, an anchor). */
export const plain = (nodes: MdInline[]): string => nodes.map((n) => ("children" in n ? plain(n.children) : n.text)).join("");

const number = (s: string) => Number(s.replace(/[.)]$/, "").replace(/[۰-۹]/g, (d) => String(d.charCodeAt(0) - 0x06f0)));
const indentOf = (s: string) => s.length - s.trimStart().length;
/** A table row's cells; a «|» inside `code` or written «\|» is text. */
const cells = (row: string) =>
  (row.trim().replace(/^\|/, "").replace(/\|$/, "").match(/(?:`[^`]*`|\\\||[^|])+/g) ?? []).map((c) => inline(c.trim().replace(/\\\|/g, "|")));

export function parseDoc(text: string): DocBlock[] {
  return blocksOf(text.replace(/\r\n?/g, "\n").split("\n"));
}

function blocksOf(lines: string[]): DocBlock[] {
  const out: DocBlock[] = [];
  let anchor: string | null = null;
  for (let i = 0; i < lines.length;) {
    const line = lines[i];
    if (line.trim() === "") { i++; continue; }

    if (FENCE.test(line)) {
      const indent = indentOf(line);
      const body: string[] = [];
      for (i++; i < lines.length && !FENCE.test(lines[i]); i++) body.push(lines[i].slice(Math.min(indent, indentOf(lines[i]))));
      i++;
      out.push({ type: "code", text: body.join("\n") });
      continue;
    }

    const named = ANCHOR.exec(line.trim());
    if (named) { anchor = named[1]; i++; continue; }

    const heading = HEADING.exec(line);
    if (heading) {
      const content = inline(heading[2]);
      out.push({ type: "heading", level: heading[1].length, id: anchor ?? plain(content).trim().replace(/\s+/g, "-"), text: content });
      anchor = null;
      i++;
      continue;
    }

    if (RULE.test(line)) { out.push({ type: "rule" }); i++; continue; }

    if (/^\s*>/.test(line)) {
      const body: string[] = [];
      for (; i < lines.length && /^\s*>/.test(lines[i]); i++) body.push(lines[i].replace(/^\s*> ?/, ""));
      out.push({ type: "quote", blocks: blocksOf(body) });
      continue;
    }

    if (line.includes("|") && i + 1 < lines.length && DIVIDER.test(lines[i + 1])) {
      const head = cells(line);
      const rows: MdInline[][][] = [];
      for (i += 2; i < lines.length && lines[i].includes("|") && lines[i].trim() !== ""; i++) rows.push(cells(lines[i]));
      out.push({ type: "table", head, rows });
      continue;
    }

    const item = ITEM.exec(line);
    if (item) {
      const [list, next] = listFrom(lines, i, item);
      out.push(list);
      i = next;
      continue;
    }

    const words = [line.trim()];
    for (i++; i < lines.length && lines[i].trim() !== "" && !startsBlock(lines[i]); i++) words.push(lines[i].trim());
    out.push({ type: "paragraph", text: inline(words.join(" ")) });
  }
  return out;
}

const startsBlock = (line: string) => FENCE.test(line) || HEADING.test(line) || RULE.test(line) || ITEM.test(line) || /^\s*>/.test(line) || ANCHOR.test(line.trim());

/** A list: its items' own lines, and what is written under each further in than its mark. */
function listFrom(lines: string[], at: number, first: RegExpExecArray): [DocBlock, number] {
  const indent = first[1].length;
  const ordered = !/[-*+]/.test(first[2]);
  const items: DocBlock[][] = [];
  let i = at;
  while (i < lines.length) {
    const m = ITEM.exec(lines[i]);
    if (!m || m[1].length !== indent || !/[-*+]/.test(m[2]) !== ordered) break;
    const body = [m[3]];
    for (i++; i < lines.length; i++) {
      if (lines[i].trim() === "") {
        // a blank line ends the item unless what follows is further in
        const after = lines.slice(i).find((l) => l.trim() !== "");
        if (after === undefined || indentOf(after) <= indent) break;
        body.push("");
      } else if (indentOf(lines[i]) > indent) body.push(lines[i]);
      else break;
    }
    // what is under the item, brought to the margin
    const inner = body.slice(1).filter((l) => l.trim() !== "").map(indentOf);
    const cut = inner.length > 0 ? Math.min(...inner) : 0;
    items.push(blocksOf([body[0], ...body.slice(1).map((l) => l.slice(Math.min(cut, indentOf(l))))]));
    while (i < lines.length && lines[i].trim() === "" && nextIsItem(lines, i, indent, ordered)) i++;
  }
  return [{ type: "list", ordered, start: ordered ? number(first[2]) : 1, items }, i];
}

function nextIsItem(lines: string[], i: number, indent: number, ordered: boolean): boolean {
  const next = lines.slice(i).find((l) => l.trim() !== "");
  const m = next === undefined ? null : ITEM.exec(next);
  return !!m && m[1].length === indent && !/[-*+]/.test(m[2]) === ordered;
}
