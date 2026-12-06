// The markdown subset of comments: what becomes a mark, a list, a code block or a link — and that nothing else does
// (an HTML tag, a javascript: address, a word with underscores). The server's Collaboration.Plain takes the same marks
// away for notifications (DiscussionTests). Run: npx vitest run src/modules/forms/collab
import { describe, expect, it } from "vitest";
import { parseInline, parseMarkdown, safeHref } from "./markdownSyntax";

const text = (t: string) => ({ type: "text", text: t });

describe("comment markdown", () => {
  it("reads bold, italics and code", () => {
    expect(parseInline("**مهم** و __فوری__ با `کد ۱۲`")).toEqual([
      { type: "strong", children: [text("مهم")] },
      text(" و "),
      { type: "strong", children: [text("فوری")] },
      text(" با "),
      { type: "code", text: "کد ۱۲" },
    ]);
    expect(parseInline("*کج* و _کج_")).toEqual([{ type: "em", children: [text("کج")] }, text(" و "), { type: "em", children: [text("کج")] }]);
    expect(parseInline("***هر دو***")).toEqual([{ type: "strong", children: [{ type: "em", children: [text("هر دو")] }] }]);
  });

  it("leaves marks inside words and unclosed ones as written", () => {
    for (const s of ["a*b*c و snake_case_name و ۲*۳*۴ و a**b**c و x__y__z", "** نه **", "*نیمه", "`", "**"])
      expect(parseInline(s)).toEqual([text(s)]);
  });

  it("links to http and https addresses only", () => {
    expect(parseInline("[سامانه](https://bank.ir/a?b=1) و http://x.ir/p.")).toEqual([
      { type: "link", href: "https://bank.ir/a?b=1", children: [text("سامانه")] },
      text(" و "),
      { type: "link", href: "http://x.ir/p", children: [text("http://x.ir/p")] },
      text("."),
    ]);
    for (const s of ["[پیوند](javascript:alert(1))", "[پیوند](data:text/html,x)", "javascript:alert(1)", "<img src=x onerror=alert(1)>"])
      expect(parseInline(s)).toEqual([text(s)]);
    // a tag stays text; an address inside it is a link like any other
    expect(parseInline("<a href=\"https://x.ir\">x</a>")).toEqual([
      text("<a href=\""), { type: "link", href: "https://x.ir", children: [text("https://x.ir")] }, text("\">x</a>"),
    ]);
    expect(safeHref("HTTPS://bank.ir")).toBe("HTTPS://bank.ir");
    expect(safeHref("ftp://bank.ir")).toBeNull();
    expect(safeHref("https://")).toBeNull();
  });

  it("reads lists, code blocks and paragraphs with their lines", () => {
    expect(parseMarkdown("بند اول\nادامه\n\n- یکم\n- **دوم**\n۳. سوم\n۴. چهارم\n```\n<b>کد</b>\n  *نه*\n```\nپایان")).toEqual([
      { type: "paragraph", lines: [[text("بند اول")], [text("ادامه")]] },
      { type: "list", ordered: false, start: 1, items: [[text("یکم")], [{ type: "strong", children: [text("دوم")] }]] },
      { type: "list", ordered: true, start: 3, items: [[text("سوم")], [text("چهارم")]] },
      { type: "code", text: "<b>کد</b>\n  *نه*" },
      { type: "paragraph", lines: [[text("پایان")]] },
    ]);
    // a fence that is never closed holds the rest of the text
    expect(parseMarkdown("```sql\nselect 1")).toEqual([{ type: "code", text: "select 1" }]);
    expect(parseMarkdown("")).toEqual([]);
  });
});
