// The initials of a person's avatar (components/PersonAvatar). Run: npx vitest run src/lib/initials.test.ts
import { describe, expect, it } from "vitest";
import { initials } from "./initials";

describe("a person's initials", () => {
  it("are the first letters of the first and the last word of the name", () => {
    expect(initials("کامران رستگار")).toBe("کر");
    expect(initials("مدیر سامانه")).toBe("مس");
    expect(initials("علی اکبر هاشمی")).toBe("عه");
    // words joined by a half-space are one word
    expect(initials("محمد‌رضا عبدالله‌زاده")).toBe("مع");
    expect(initials("  رضا   کریمی ")).toBe("رک");
  });

  it("leave out the titles and honorifics written before the name, however they are written", () => {
    expect(initials("دکتر کامران رستگار")).toBe("کر");
    expect(initials("مهندس سارا امینی")).toBe("سا");
    expect(initials("سید محمد حسینی")).toBe("مح");
    expect(initials("سیده زهرا موسوی")).toBe("زم");
    expect(initials("حاج احمد رضایی")).toBe("ار");
    expect(initials("حاجیه خانم فاطمه رحیمی")).toBe("فر");
    expect(initials("استاد علی نوری")).toBe("عن");
    expect(initials("آقای بهزاد کاظمی")).toBe("بک");
    expect(initials("اقای بهزاد کاظمی")).toBe("بک");
    expect(initials("خانم مریم احمدی")).toBe("ما");
    expect(initials("جناب آقای دکتر کیوان فتحی")).toBe("کف");
    // in Arabic letters
    expect(initials("سيد علي كريمي")).toBe("عك");
    // a name that is nothing but a title keeps it
    expect(initials("دکتر")).toBe("د");
  });

  it("write Latin letters as capitals and leave out Latin titles", () => {
    expect(initials("Sara Amini")).toBe("SA");
    expect(initials("dr. john smith")).toBe("JS");
    expect(initials("Mr Ali Karimi")).toBe("AK");
    expect(initials("Prof. Ada Lovelace")).toBe("AL");
  });

  it("are one letter for a name of one word, and nothing for a name without letters", () => {
    expect(initials("مدیر")).toBe("م");
    expect(initials("admin")).toBe("A");
    expect(initials("")).toBe("");
    expect(initials("   ")).toBe("");
    expect(initials(null)).toBe("");
    expect(initials(undefined)).toBe("");
    expect(initials("۱۲۳ ـ")).toBe("");
    // signs before a word are not its letters
    expect(initials("«رضا» کریمی")).toBe("رک");
  });
});
