import { readFileSync } from "node:fs";
import path from "node:path";
import { describe, expect, it } from "vitest";
import { cellCount, codeDigits, insertInto, keepsTyping, LONG, pastedCode, pasteInto, SHORT, sendable, submitsOnChange } from "@/components/pro/code-rules";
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

  it("the texts that ask for a waiting code name no length (a member may still hold an older 12-digit one)", async () => {
    const { accountCopy } = await import("@/content/copy/account");
    expect(accountCopy("fa").membership.issuedText).toBe("کدی را که در پیام‌ها یا پیامک دریافت کرده‌اید، این‌جا وارد کنید.");
    expect(accountCopy("en").membership.issuedText).toBe("Enter the code from your messages or text message here.");
    // the pro bar has no field of its own, only «ورود با کد»: no «here», and what the code is for
    expect(commonCopy("fa").proBar.issuedText).toBe("کدی را که در پیام‌ها یا پیامک دریافت کرده‌اید وارد کنید تا قیمت‌ها نمایش داده شود.");
    expect(commonCopy("en").proBar.issuedText).toBe("Enter the code from your messages or text message to see prices.");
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

  it("looks first for the code right after a colon — every text the site writes puts it there — so a date, a time or an address before it never wins", () => {
    // what a member gets when selecting a whole inbox card: «تازه:» for screen readers, the title, the date and time, the body
    const cardFa = (code: string) => `تازه:کد عضویت شما صادر شد\n۲۵ آذر ۱۴۰۵، ۸:۲۶\n${inboxFa(code)}`;
    const cardEn = (code: string) => `New: Your membership code has been issued\n15 Dec 2026, 08:26\n${inboxEn(code)}`;
    // Telegram puts the shared address before the text
    const telegram = (code: string) => `https://celin2024.ir:8443/pro\nسلین | کد اختصاصی شما: \u200e${code}`;
    for (const text of [cardFa("4827"), cardEn("4827"), telegram("4827"), `http://127.0.0.1:3130/pro\nYour code: 4827`, `کد شما:\u200f 4827`]) expect(pastedCode(text)).toBe("4827");
    for (const text of [cardFa("4827 1930 5561"), cardEn("4827 1930 5561"), telegram("4827 1930 5561")]) expect(pastedCode(text)).toBe("482719305561");
    // what the field took before: the year of the date line, the year in the address
    expect(pastedCode(cardFa("4827").replace(/: \u200e4827/, " 4827"))).toBe("1405");
    expect(pastedCode(telegram("4827").replace(/: \u200e4827/, " 4827"))).toBe("2024");
    // a port or a time right after a colon is no code (a space or a direction mark always comes before the site's code)
    expect(pastedCode("ورود: celin.ir:8443/pro و ۸:۲۶")).toBe("8443");
  });

  it("is the same as codeDigits for digits alone (what typing gives)", () => {
    for (const v of ["", "4", "482", "4827", "48271", "48271930", "48271930556", "482719305561", "4827193055619", "۴۸۲۷"]) expect(pastedCode(v)).toBe(codeDigits(v));
  });
});

describe("pasting the rest of an older code after «keep typing»", () => {
  it("adds what is pasted to the first group instead of replacing it, as long as it fits", () => {
    expect(pasteInto("6656", "6656", "1228 5418")).toBe("665612285418");
    expect(pasteInto("6656", "6656", "12285418")).toBe("665612285418");
    expect(pasteInto("6656", "6656", "۱۲۲۸ ۵۴")).toBe("6656122854");
    // four digits that finish the 12: the last group
    expect(pasteInto("66561228", "6656", "5418")).toBe("665612285418");
    // the code it sends at 12 digits, like typing does
    expect(submitsOnChange("6656", pasteInto("6656", "6656", "1228 5418")!)).toBe(true);
  });

  it("a whole 12-digit code still replaces, and so does anything that does not fit", () => {
    expect(pasteInto("6656", "6656", "6656 1228 5418")).toBe("665612285418");
    expect(pasteInto("6656", "6656", "9999 8888 7777")).toBe("999988887777");
    expect(pasteInto("66561228", "6656", "1111 2222")).toBe("1111");
  });

  // what the site sends with a 4-digit code: the SMS, the admin's «کپی پیام» and the Telegram share
  const texts = (code: string) => [
    `سلین | کد عضویت شما: \u200e${code}\nورود: celin.ir/pro`,
    `سلین | کد اختصاصی شما: \u200e${code}\nورود: https://celin2024.ir:8443/pro`,
    `https://celin2024.ir:8443/pro\nسلین | کد اختصاصی شما: \u200e${code}`,
  ];

  it("a whole message holding a code replaces the first group, though its digits would fit (the SMS, «کپی پیام», Telegram)", () => {
    for (const text of texts("2680")) {
      expect(pasteInto("3197", "3197", text)).toBe("2680");
      expect(pasteInto("3197", "3197", text, { start: 4, end: 4 })).toBe("2680");
    }
    // so does any text with a code after a colon or other words around the digits
    expect(pasteInto("3197", "3197", "code: 2680")).toBe("2680");
    expect(pasteInto("3197", "3197", "کد 2680")).toBe("2680");
  });

  it("four digits on their own replace the first group (the code copied from a message or «Copy code» after a typo), and are sent", () => {
    expect(pasteInto("3197", "3197", "2680", { start: 4, end: 4 })).toBe("2680");
    expect(pasteInto("3197", "3197", "2680")).toBe("2680");
    expect(pasteInto("3197", "3197", "۲۶۸۰", { start: 4, end: 4 })).toBe("2680");
    expect(pasteInto("3197", "3197", " 2680\n", { start: 4, end: 4 })).toBe("2680");
    expect(submitsOnChange("3197", pasteInto("3197", "3197", "2680", { start: 4, end: 4 })!)).toBe(true);
    // also after a fifth digit was typed
    expect(pasteInto("31971", "3197", "2680", { start: 5, end: 5 })).toBe("2680");
  });

  it("a paste over a selection replaces what is selected: select-all, then the code", () => {
    expect(pasteInto("3197", "3197", "2680", { start: 0, end: 4 })).toBe("2680");
    expect(pasteInto("31971930", "3197", "2680", { start: 0, end: 8 })).toBe("2680");
    for (const text of texts("2680")) expect(pasteInto("3197", "3197", text, { start: 0, end: 4 })).toBe("2680");
    // the rest of the code with the caret after the digits is still added
    expect(pasteInto("3197", "3197", "1930 5561", { start: 4, end: 4 })).toBe("319719305561");
  });

  it("without «keep typing», a paste gives the code in it (pastedCode); fewer than four digits are left to the browser", () => {
    expect(pasteInto("", null, "1228 5418")).toBe("1228");
    expect(pasteInto("6656", null, "1228 5418")).toBe("1228");
    // «keep typing» was for other digits
    expect(pasteInto("1111", "6656", "1228 5418")).toBe("1228");
    expect(pasteInto("", null, "12")).toBeNull();
    expect(pasteInto("6656", "6656", "abc")).toBeNull();
  });
});

describe("a keyboard that puts a whole code in at once (no paste event)", () => {
  /** what the field holds after one change of the input to `raw`, as code-input.tsx's input() does */
  const after = (value: string, moreFor: string | null, raw: string) => insertInto(value, moreFor, raw) ?? pastedCode(raw);

  it("a code of now that a keyboard suggestion, its clipboard chip or SMS autofill adds replaces the first group, and is sent", () => {
    for (const raw of ["64692560", "6469۲۵۶۰", "6469 2560", "6469\u200e2560"]) {
      expect(insertInto("6469", "6469", raw)).toBe("2560");
      expect(submitsOnChange("6469", after("6469", "6469", raw))).toBe(true);
    }
    // so does a whole message (its code after the colon), though its digits would fit
    expect(insertInto("6469", "6469", "6469سلین | کد عضویت شما: \u200e2560\nورود: celin.ir/pro")).toBe("2560");
  });

  it("the rest of an older code (eight more digits, or the last four of twelve) is added to it, as a paste of it is", () => {
    expect(insertInto("6469", "6469", "646919305561")).toBe("646919305561");
    expect(insertInto("6469", "6469", "64691930 5561")).toBe("646919305561");
    expect(insertInto("64691930", "6469", "646919305561")).toBe("646919305561");
    // the same as pasting that text at the caret
    for (const [value, text] of [["6469", "2560"], ["6469", "19305561"], ["64691930", "5561"]]) expect(insertInto(value, "6469", value + text)).toBe(pasteInto(value, "6469", text));
  });

  it("typing digit by digit and a value the input replaced itself go on as usual", () => {
    // one to three digits at once: typing
    expect(insertInto("6469", "6469", "64691")).toBeNull();
    expect(insertInto("6469", "6469", "6469193")).toBeNull();
    expect(insertInto("111", null, "1112")).toBeNull();
    expect(insertInto("", null, "1")).toBeNull();
    // the keyboard replaced the digits there (a suggestion over the whole field): the value is the new code itself
    expect(insertInto("6469", "6469", "2560")).toBeNull();
    expect(after("6469", "6469", "2560")).toBe("2560");
  });

  it("after a wrong code, or a few digits typed, the code a keyboard or SMS autofill puts in replaces them and is sent", () => {
    // the member typed a wrong code, saw the error, then took the code from the SMS (suggestion, clipboard chip, autofill)
    expect(insertInto("1112", null, "11127636")).toBe("7636");
    expect(submitsOnChange("1112", after("1112", null, "11127636"))).toBe(true);
    expect(insertInto("12", null, "127636")).toBe("7636");
    expect(insertInto("6469", null, "64692560")).toBe("2560");
    // the field no longer starts with the digits «keep typing» was for: no «keep typing» either
    expect(insertInto("4827", "6469", "48272560")).toBe("2560");
    // a whole message (its code after the colon), and a whole older code
    expect(insertInto("1112", null, "1112سلین | کد عضویت شما: \u200e7636\nورود: celin.ir/pro")).toBe("7636");
    expect(insertInto("1112", null, "1112482719305561")).toBe("482719305561");
    // the same as pasting that text
    for (const [value, text] of [["1112", "7636"], ["12", "7636"], ["6469", "2560"]]) expect(insertInto(value, null, value + text)).toBe(pasteInto(value, null, text));
  });

  it("digits that make up the twelve of an older code are added to the digits there, also before «keep typing» came back", () => {
    expect(insertInto("4827", null, "482719305561")).toBe("482719305561");
    expect(insertInto("48271", null, "48271 9305561")).toBe("482719305561");
    expect(insertInto("", null, "4827 1930 5561")).toBe("482719305561");
    expect(submitsOnChange("4827", after("4827", null, "482719305561"))).toBe(true);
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
    // with the field's selection: a paste over selected digits replaces them
    expect(src).toContain('const d = pasteInto(valueRef.current, moreFor, e.clipboardData.getData("text"), { start: el.selectionStart, end: el.selectionEnd });');
    // a change that puts four digits or more in at once is read like a paste of them (insertInto)
    expect(src).toContain("onChange={(e) => input(e.target.value)}");
    expect(src).toContain("change(insertInto(valueRef.current, moreFor, raw) ?? raw);");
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
