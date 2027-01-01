// The setup guide of the web edition (docs/SETUP_WEB_FA.md) as the app reads it: every mark of it understood, the places the
// pages link to there, and every state the server can be in while it starts explained.
import { describe, expect, it } from "vitest";
import { parseDoc, plain, type DocBlock } from "@/lib/markdownDoc";
import type { MdInline } from "@/modules/forms/collab/markdownSyntax";
import guide from "../../../../docs/SETUP_WEB_FA.md?raw";
import start from "../../../../server/src/Raval.Server/App/Web/WebStart.cs?raw";
import edition from "../../../../server/src/Raval.Server/App/Web/WebEdition.cs?raw";

const blocks = parseDoc(guide);
const all = (list: DocBlock[]): DocBlock[] =>
  list.flatMap((b) => [b, ...(b.type === "quote" ? all(b.blocks) : b.type === "list" ? b.items.flatMap(all) : [])]);
const everything = all(blocks);
const lines = everything.flatMap((b): MdInline[][] =>
  b.type === "heading" || b.type === "paragraph" ? [b.text] : b.type === "table" ? [...b.head, ...b.rows.flat()] : []);
/** The words that are no code, where a mark that was not understood would be left standing. */
const words = (nodes: MdInline[]): string => nodes.map((n) => (n.type === "code" ? "" : "children" in n ? words(n.children) : n.text)).join("");
const links = (nodes: MdInline[]): string[] => nodes.flatMap((n) => (n.type === "link" ? [n.href] : "children" in n ? links(n.children) : []));

describe("the setup guide", () => {
  it("has its title, and the places the pages link to (guidePath)", () => {
    expect(blocks[0]).toMatchObject({ type: "heading", level: 1 });
    const places = everything.flatMap((b) => (b.type === "heading" && b.level === 2 ? [b.id] : []));
    for (const place of ["supabase", "vercel", "google", "timer", "backup", "domain"]) expect(places).toContain(place);
    expect(new Set(places).size).toBe(places.length);
  });

  it("leaves no mark of Markdown or HTML standing in its text", () => {
    const left = lines.map(words).filter((t) => /\*\*|`|\]\(|<[a-z/]|^\s*\|/i.test(t));
    expect(left).toEqual([]);
    expect(lines.flatMap(links).filter((href) => !href.startsWith("https://"))).toEqual([]);
  });

  it("has tables whose rows are as wide as their heads", () => {
    const uneven = everything.flatMap((b) => (b.type === "table" ? b.rows.filter((r) => r.length !== b.head.length).map((r) => r.map(plain).join(" | ")) : []));
    expect(uneven).toEqual([]);
  });

  it("explains every state the server tells while it starts, and every variable it needs", () => {
    const codes = [...start.matchAll(/new\("([a-z_]+)", "/g)].map((m) => m[1]);
    expect(codes).toContain("db_auth");
    // (start_failed says itself where its cause is; the others have a line of their own)
    for (const code of ["not_configured", ...codes.filter((c) => c !== "starting" && c !== "start_failed")]) expect(guide, code).toContain("`" + code + "`");
    const variables = [...edition.matchAll(/(?:const string|,)\s+\w+ = "([A-Z]+_[A-Z_]+)"/g)].map((m) => m[1]).filter((v) => v !== "RAVAL_WEB" && v !== "DATABASE_SESSION_URL");
    expect(variables).toEqual(["DATABASE_URL", "APP_SECRET", "CRON_SECRET", "SETUP_TOKEN"]);
    for (const v of variables) expect(guide).toContain(`| \`${v}\` |`);
  });
});
