import { describe, expect, it } from "vitest";
import { parseDoc, plain, type DocBlock } from "./markdownDoc";

/** A short form of the blocks, to compare by. */
function short(blocks: DocBlock[]): any[] {
  return blocks.map((b) => {
    switch (b.type) {
      case "heading": return [`h${b.level}`, b.id, plain(b.text)];
      case "paragraph": return plain(b.text);
      case "code": return ["code", b.text];
      case "quote": return ["quote", ...short(b.blocks)];
      case "list": return [b.ordered ? `ol${b.start}` : "ul", ...b.items.map(short)];
      case "table": return ["table", b.head.map(plain), ...b.rows.map((r) => r.map(plain))];
      case "rule": return "---";
    }
  });
}

describe("a guide's Markdown", () => {
  it("has headings with anchors of their own or of their text", () => {
    expect(short(parseDoc('# راهنما\n\n<a id="timer"></a>\n\n## ۵. زمان‌بند\n\n### گام `اول`\n'))).toEqual([
      ["h1", "راهنما", "راهنما"], ["h2", "timer", "۵. زمان‌بند"], ["h3", "گام-اول", "گام اول"],
    ]);
  });

  it("keeps what belongs to a step inside it: lines, code, quotes, tables and steps of its own", () => {
    const text = `۱. گام اول
   ادامهٔ همان گام.

   \`\`\`sql
   select 1;
     -- فرورفته
   \`\`\`

   > نکته
۲. گام دوم
   - الف
   - ب

     پاراگراف ب

پایان.`;
    expect(short(parseDoc(text))).toEqual([
      ["ol1",
        ["گام اول ادامهٔ همان گام.", ["code", "select 1;\n  -- فرورفته"], ["quote", "نکته"]],
        ["گام دوم", ["ul", ["الف"], ["ب", "پاراگراف ب"]]]],
      "پایان.",
    ]);
  });

  it("reads a list that goes on from a number", () => {
    expect(short(parseDoc("3. سه\n4. چهار"))).toEqual([["ol3", ["سه"], ["چهار"]]]);
  });

  it("reads tables, with a «|» inside code or escaped as text", () => {
    expect(short(parseDoc("| پیام | علت |\n|---|:---:|\n| `a|b` | یک \\| دو |\n| `c` | سه |\n\nبعد"))).toEqual([
      ["table", ["پیام", "علت"], ["a|b", "یک | دو"], ["c", "سه"]], "بعد",
    ]);
  });

  it("joins the lines of a paragraph, and ends it where something else begins", () => {
    expect(short(parseDoc("یک\nدو\n- سه\n\n---\n\n> چهار\n> پنج"))).toEqual(["یک دو", ["ul", ["سه"]], "---", ["quote", "چهار پنج"]]);
  });

  it("links only to addresses of the web and to anchors", () => {
    const links = (t: string) => JSON.stringify(parseDoc(t)).match(/"href":"[^"]*"/g) ?? [];
    expect(links("[الف](https://supabase.com/dashboard) [ب](#timer)")).toEqual(['"href":"https://supabase.com/dashboard"', '"href":"#timer"']);
    expect(links("[پ](javascript:alert(1)) [ت](/etc/passwd)")).toEqual([]);
  });
});
