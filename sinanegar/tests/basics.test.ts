import { describe, expect, it } from "vitest";
import { date, faNum, fellBack, grouped, href, latinDigits, money, phone, tr, twin } from "@/lib/i18n";
import { channels } from "@/lib/contact";
import { isoToJalali, jalaliToIso, toGregorian, toJalali } from "@/lib/jalali";
import { slugify, typeUnits } from "@/lib/typeset";
import type { Contact } from "@/lib/types";

describe("i18n", () => {
  it("keeps Persian at the root and English under /en", () => {
    expect(href("fa", "/")).toBe("/");
    expect(href("en", "/")).toBe("/en");
    expect(href("en", "/shop/x")).toBe("/en/shop/x");
    expect(twin("fa", "/about")).toBe("/en/about");
    expect(twin("en", "/en/about")).toBe("/about");
    expect(twin("en", "/en")).toBe("/");
  });

  it("falls back to Persian when there is no English", () => {
    expect(tr("en", { fa: "کتاب", en: "" })).toBe("کتاب");
    expect(tr("en", { fa: "کتاب", en: "Book" })).toBe("Book");
    expect(fellBack("en", { fa: "کتاب", en: " " })).toBe(true);
    expect(fellBack("fa", { fa: "کتاب", en: "" })).toBe(false);
  });

  it("writes numbers and money in each language", () => {
    expect(faNum(1405)).toBe("۱۴۰۵");
    expect(latinDigits("۰۹۱۲٣٤٥")).toBe("0912345");
    expect(grouped(1250000, "en")).toBe("1,250,000");
    expect(grouped(1250000, "fa")).toBe("۱٬۲۵۰٬۰۰۰");
    expect(money("fa", 98000)).toBe("۹۸٬۰۰۰ تومان");
  });

  it("normalises phone numbers and refuses what is not one", () => {
    expect(phone("۰۹۱۲ ۳۴۵ ۶۷۸۹")).toBe("09123456789");
    expect(phone("+98 912 345 6789")).toBe("09123456789");
    expect(phone("9123456789")).toBe("09123456789");
    expect(phone("0098 21 8800 0000")).toBe("02188000000");
    expect(phone("+49 30 123456")).toBe("+4930123456");
    expect(phone("12345")).toBe("");
    expect(phone("hello")).toBe("");
  });

  it("reads a bare day as a calendar day in Tehran", () => {
    expect(date("en", "2026-12-15")).toBe("15 December 2026");
    expect(date("fa", "2026-12-15")).toContain("۱۴۰۵");
    expect(date("fa", "")).toBe("");
    expect(date("en", "not a date")).toBe("");
  });
});

describe("jalali", () => {
  it("converts both ways", () => {
    expect(toJalali(2026, 12, 15)).toEqual([1405, 9, 24]);
    expect(toGregorian(1374, 3, 16)).toEqual([1995, 6, 6]);
    expect(isoToJalali("2026-03-21")).toEqual([1405, 1, 1]);
    expect(jalaliToIso(1405, 1, 1)).toBe("2026-03-21");
  });
});

describe("contact channels", () => {
  const empty: Contact = { address: { fa: "", en: "" }, landline: "", mobile: "", email: "", instagram: "", telegram: "", bale: "", whatsapp: "", hours: { fa: "", en: "" }, map: "" };

  it("shows nothing at all while nothing is filled in", () => {
    expect(channels(empty, "fa")).toEqual([]);
    expect(channels({ ...empty, map: "https://maps.example/x" }, "fa")).toEqual([]);
  });

  it("shows only the channels that were entered", () => {
    const list = channels({ ...empty, email: " info@example.org " }, "fa");
    expect(list.map((c) => c.key)).toEqual(["email"]);
    expect(list[0]).toMatchObject({ label: "ایمیل", text: "info@example.org", href: "mailto:info@example.org" });
  });

  it("accepts a user name with or without @ and a full address", () => {
    const list = channels({ ...empty, instagram: "@sinanegar", telegram: "https://t.me/sinanegar", bale: "sinanegar", whatsapp: "0912 345 6789", mobile: "09123456789" }, "en");
    const by = Object.fromEntries(list.map((c) => [c.key, c]));
    expect(by.instagram.href).toBe("https://instagram.com/sinanegar");
    expect(by.telegram).toMatchObject({ text: "@sinanegar", href: "https://t.me/sinanegar" });
    expect(by.bale.href).toBe("https://ble.ir/sinanegar");
    expect(by.whatsapp.href).toBe("https://wa.me/989123456789");
    expect(by.mobile.href).toBe("tel:+989123456789");
    expect(by.mobile.label).toBe("Mobile");
  });
});

describe("typeset", () => {
  it("makes a clean latin slug", () => {
    expect(slugify("  The Sinanegar Book: 2nd edition! ")).toBe("the-sinanegar-book-2nd-edition");
    expect(slugify("کتاب")).toBe("ktab");
  });

  it("types a text one unit at a time without losing a letter", () => {
    const text = "از اندیشه تا واژه";
    const units = typeUnits(text);
    expect(units.length).toBeGreaterThan(5);
    expect(units.map((u) => u.raw).join("")).toBe(text);
  });
});
