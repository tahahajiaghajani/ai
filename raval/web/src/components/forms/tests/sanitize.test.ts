// The static HTML a designer adds to a form («متن ثابت») is reduced to the allowlist before anyone sees it.
// The server applies the same allowlist when the schema is saved and published (tests/Raval.Tests/Forms/StaticHtmlTests.cs).
import { describe, expect, it } from "vitest";
import { sanitizeHtml } from "@/components/forms/FormRenderer";

const wrap = (inner: string, n: number, tag = "section") => `${`<${tag}>`.repeat(n)}${inner}${`</${tag}>`.repeat(n)}`;

describe("sanitizeHtml", () => {
  it("cleans content however deeply it is wrapped in tags that are not allowed", () => {
    for (const n of [1, 5, 6, 12, 40]) {
      const out = sanitizeHtml(wrap(`<img src=x onerror="alert(1)"><div style="position:fixed;inset:0">جعلی</div><b onclick="x()">پررنگ</b>`, n));
      expect(out).toBe("<div>جعلی</div><b>پررنگ</b>");
    }
    // mixed wrappers, some allowed (kept without attributes) and some not
    const mixed = sanitizeHtml(`<article class="x"><div id="a"><main><span style="color:red"><font color="red"><u title="t">زیر</u></font></span></main></div></article>`);
    expect(mixed).toBe("<div><span><u>زیر</u></span></div>");
  });

  it("drops scripts, styles and embedded objects with their content", () => {
    expect(sanitizeHtml(`<p>الف</p><script>alert(1)</script><style>body{display:none}</style><iframe src="/x"></iframe><svg><a href="/y"><text>ب</text></a></svg><math><mi>x</mi></math><template><b>t</b></template>ج`))
      .toBe("<p>الف</p>ج");
    expect(sanitizeHtml(wrap(`<script>alert(1)</script>متن`, 8))).toBe("متن");
  });

  it("keeps only safe links, opened in a new tab", () => {
    expect(sanitizeHtml(`<a href="https://bank.ir/x" onclick="y()" style="z">پیوند</a>`)).toBe(`<a href="https://bank.ir/x" target="_blank" rel="noopener noreferrer">پیوند</a>`);
    expect(sanitizeHtml(`<a href="/forms/x">داخلی</a><a href="mailto:a@b.ir">نامه</a>`))
      .toBe(`<a href="/forms/x" target="_blank" rel="noopener noreferrer">داخلی</a><a href="mailto:a@b.ir" target="_blank" rel="noopener noreferrer">نامه</a>`);
    for (const href of ["javascript:alert(1)", " JaVaScRiPt:alert(1)", "java\tscript:alert(1)", "&#106;avascript:alert(1)", "&#106avascript:alert(1)", "data:text/html,<b>x</b>", "vbscript:x"])
      expect(sanitizeHtml(`<a href="${href}">بد</a>`)).toBe(`<a target="_blank" rel="noopener noreferrer">بد</a>`);
  });

  it("keeps text, entities and comments safe", () => {
    expect(sanitizeHtml(`۱ &lt; ۲ &amp; <b>۳</b> > ۲<!-- <img src=x onerror=alert(1)> -->`)).toBe("۱ &lt; ۲ &amp; <b>۳</b> &gt; ۲");
    expect(sanitizeHtml(`<p>بند</div>ادامه</p>`)).toBe("<p>بندادامه</p>");
  });

  it("keeps working on content nested deeper than anyone writes by hand", () => {
    const out = sanitizeHtml(wrap("ته", 5000, "div"));
    expect(out.split("<div>").length - 1).toBeLessThanOrEqual(201);
    expect(sanitizeHtml(wrap("ته", 150, "div"))).toContain("ته");
  });
});
