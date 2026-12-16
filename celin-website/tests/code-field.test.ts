import { readFileSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { cellCount, codeDigits, keepsTyping, LONG, pastedCode, SHORT, sendable, submitsOnChange } from "@/components/pro/code-rules";
import { commonCopy } from "@/content/copy/common";

/**
 * The code field (src/components/pro/code-input.tsx): one group of four cells; three groups of four once a fifth digit
 * comes (an older 12-digit code); it sends the code by itself at 4 and at 12 digits, never when digits are deleted
 * back to four.
 */

/** Typing digit by digit: the digits at which the field sent the code by itself. */
function typeIn(digits: string, start = ""): string[] {
  const sent: string[] = [];
  let v = start;
  for (const ch of digits) {
    const next = codeDigits(v + ch);
    if (submitsOnChange(v, next)) sent.push(next);
    v = next;
  }
  return sent;
}

describe("the code field's rules", () => {
  it("keeps digits only, Persian and Arabic ones as Latin, at most 12", () => {
    expect(SHORT).toBe(4);
    expect(LONG).toBe(12);
    expect(codeDigits("۴۸۲۷")).toBe("4827");
    expect(codeDigits("٤٨-٢٧")).toBe("4827");
    expect(codeDigits("سلین | کد عضویت شما: ‎4827\nورود: celin.ir/pro")).toBe("4827");
    expect(codeDigits("4827 1930 5561 99")).toBe("482719305561");
  });

  it("shows 4 cells up to 4 digits, 12 from the fifth", () => {
    for (const v of ["", "4", "48", "482", "4827"]) expect(cellCount(v)).toBe(4);
    for (const v of ["48271", "482719305561"]) expect(cellCount(v)).toBe(12);
  });

  it("sends 4 or 12 digits, nothing in between", () => {
    expect(["", "482", "4827", "48271", "48271930556", "482719305561"].map(sendable)).toEqual([false, false, true, false, false, true]);
  });

  it("sends a 4-digit code by itself when the fourth digit is typed", () => {
    expect(typeIn("4827")).toEqual(["4827"]);
  });

  it("an older code typed digit by digit: sent at 4 (refused), the member types on, sent again at 12", () => {
    expect(typeIn("482719305561")).toEqual(["4827", "482719305561"]);
    // after the failed try the four digits stay and the member keeps typing
    expect(typeIn("19305561", "4827")).toEqual(["482719305561"]);
  });

  it("a pasted code is sent at once: 4 digits, or 12 (also over digits already there)", () => {
    expect(submitsOnChange("", "4827")).toBe(true);
    expect(submitsOnChange("", "482719305561")).toBe(true);
    expect(submitsOnChange("4827", "482719305561")).toBe(true);
    expect(submitsOnChange("4827", "5930")).toBe(true);
    expect(submitsOnChange("48271", "4827")).toBe(false);
  });

  it("deleting back to 4 digits, or the same digits again, sends nothing", () => {
    expect(submitsOnChange("48271", "4827")).toBe(false);
    expect(submitsOnChange("482719305561", "48271930556")).toBe(false);
    expect(submitsOnChange("4827", "4827")).toBe(false);
    expect(submitsOnChange("482719305561", "482719305561")).toBe(false);
    // deleting one digit and typing it again is a new try
    expect(submitsOnChange("482", "4827")).toBe(true);
  });
});

describe("«keep typing» (the first four digits of an older 12-digit code)", () => {
  it("shows 12 cells while the field still starts with the four digits that got that answer", () => {
    expect(keepsTyping("4827", "4827")).toBe(true);
    expect(keepsTyping("4827", "48271930")).toBe(true);
    expect(keepsTyping("4827", "482")).toBe(false);
    expect(keepsTyping("4827", "5827")).toBe(false);
    expect(keepsTyping(null, "4827")).toBe(false);
    expect(cellCount("4827", true)).toBe(12);
    expect(cellCount("4827", false)).toBe(4);
    expect(cellCount("48271", false)).toBe(12);
  });

  it("then sends the code again at 12 digits, and not before", () => {
    expect(typeIn("19305561", "4827")).toEqual(["482719305561"]);
  });

  it("says so in one quiet line, in both languages", () => {
    expect(commonCopy("fa").proSheet.keepTyping).toBe("ادامه‌ی کد ۱۲ رقمی خود را وارد کنید.");
    expect(commonCopy("en").proSheet.keepTyping).toBe("Keep typing your 12-digit code.");
  });
});

describe("a pasted text", () => {
  // the texts the site writes (src/lib/members.ts deliverCode, messages.ts untilLine, admin/pro-code-dialog.tsx codeMessage);
  // tests/pro-code.test.ts pastes the ones the site really wrote for an issued code
  const inboxFa = (code: string) => `کد اختصاصی شما: \u200e${code}\nاین کد را در بخش «عضویت و Pro» یا هنگام ورود وارد کنید تا قیمت محصولات نمایش داده شود و بتوانید سفارش ثبت کنید.\nاعتبار تا ۲۴ آذر ۱۴۰۶`;
  const inboxEn = (code: string) => `Your personal code: ${code}\nEnter it under “Membership & Pro” or when signing in to see prices and to place orders.\nValid until 15 Dec 2027`;
  const sms = (code: string) => `سلین | کد عضویت شما: \u200e${code}\nورود: celin24.ir/pro`;
  const copy = (code: string) => `سلین | کد اختصاصی شما: \u200e${code}\nورود: https://celin2024.ir:8443/pro`;

  it("gives the 4-digit code in it, not the digits of a date or an address after it", () => {
    for (const text of [inboxFa("4827"), inboxEn("4827"), sms("4827"), copy("4827"), inboxFa("۴۸۲۷")]) expect(pastedCode(text)).toBe("4827");
  });

  it("gives an older 12-digit code in it, in groups of four with spaces or dashes, or none", () => {
    for (const code of ["4827 1930 5561", "4827-1930-5561", "482719305561", "۴۸۲۷ ۱۹۳۰ ۵۵۶۱"]) for (const text of [inboxFa(code), inboxEn(code), sms(code), copy(code)]) expect(pastedCode(text)).toBe("482719305561");
  });

  it("takes the first code-like run, and falls back to every digit when there is none", () => {
    expect(pastedCode("کد: 4827 و کد قبلی: 1111 2222 3333")).toBe("4827");
    expect(pastedCode("1111 2222 3333 then 4827")).toBe("111122223333");
    // no stand-alone run of exactly 4 or a 12-digit code: as before
    expect(pastedCode("48 27")).toBe("4827");
    expect(pastedCode("4827 1930 5561 99")).toBe("482719305561");
    expect(pastedCode("482719")).toBe("482719");
    expect(pastedCode("abc")).toBe("");
  });

  it("is the same as codeDigits for digits alone (what typing gives)", () => {
    for (const v of ["", "4", "482", "4827", "48271", "48271930", "48271930556", "482719305561", "4827193055619", "۴۸۲۷"]) expect(pastedCode(v)).toBe(codeDigits(v));
  });
});

describe("the code field uses those rules", () => {
  const src = readFileSync(path.resolve(__dirname, "../src/components/pro/code-input.tsx"), "utf8");
  const css = readFileSync(path.resolve(__dirname, "../src/app/pro.css"), "utf8");

  it("draws the cells from cellCount and sends through submitsOnChange", () => {
    expect(src).toContain("const cells = cellCount(value, more);");
    expect(src).toContain("data-cells={cells}");
    expect(src).toContain("if (submitsOnChange(prev, d)) void submit(d);");
    // a pasted text (also one a keyboard inserts as typing) gives the code in it
    expect(src).toContain("const d = pastedCode(raw);");
    expect(src).toContain('const d = pastedCode(e.clipboardData.getData("text"));');
  });

  it("answers «keep typing» with no error and no shake: the digits stay, 12 cells, one quiet line", () => {
    expect(src).toContain('} else if ("more" in r) {');
    expect(src).toContain("const more = keepsTyping(moreFor, value);");
    // that branch sets no error and no shake
    const branch = src.slice(src.indexOf('} else if ("more" in r) {'), src.indexOf("} else {", src.indexOf('} else if ("more" in r) {')));
    expect(branch).toContain("setMoreFor(code);");
    expect(branch).toContain('setStateRaw("idle");');
    expect(branch).not.toMatch(/setError|setShake|"error"/);
    expect(src).toContain('<p className="code-more">{c.keepTyping}</p>');
    expect(css).toContain(".code-more {");
    expect(src).not.toMatch(/\bLEN\b|slice\(0, 12\)/);
  });

  it("keeps one real input with one-time-code autofill and a numeric keyboard", () => {
    expect(src.match(/<input\b/g)).toHaveLength(1);
    expect(src).toContain('autoComplete="one-time-code"');
    expect(src).toContain('inputMode="numeric"');
  });

  it("centres the one group of four at the size of one group of an older code", () => {
    expect(css).toContain('.code-cells[data-cells="4"] {\n    justify-content: center;');
    expect(css).toContain("flex: 0 0 calc((100% - 4 * var(--code-gap) - 2px) / 3);");
  });
});
