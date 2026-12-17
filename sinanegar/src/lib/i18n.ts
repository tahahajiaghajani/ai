export type Lang = "fa" | "en";
export const LANGS: Lang[] = ["fa", "en"];

/** a text kept in both languages; English may be empty */
export type L = { fa: string; en: string };

/** Persian lives at the root, English under /en */
export function href(lang: Lang, path: string): string {
  if (lang === "fa") return path;
  return path === "/" ? "/en" : `/en${path}`;
}

/** the other language's address of the same page */
export function twin(lang: Lang, pathname: string): string {
  if (lang === "fa") return pathname === "/" ? "/en" : `/en${pathname}`;
  const p = pathname.replace(/^\/en(?=\/|$)/, "");
  return p || "/";
}

/** English when there is one, otherwise the Persian original */
export function tr(lang: Lang, l: L): string {
  return lang === "en" && l.en.trim() ? l.en : l.fa;
}

/** true when `tr` fell back to Persian on an English page (the element then needs lang/dir of its own) */
export function fellBack(lang: Lang, l: L): boolean {
  return lang === "en" && !l.en.trim() && !!l.fa.trim();
}

const FA = "۰۱۲۳۴۵۶۷۸۹";

export function faNum(v: string | number): string {
  return String(v).replace(/\d/g, (d) => FA[Number(d)]);
}

export function num(lang: Lang, v: string | number): string {
  return lang === "fa" ? faNum(v) : String(v);
}

/** Persian and Arabic digits → ASCII (form input) */
export function latinDigits(s: string): string {
  return s.replace(/[۰-۹]/g, (d) => String(d.charCodeAt(0) - 0x06f0)).replace(/[٠-٩]/g, (d) => String(d.charCodeAt(0) - 0x0660));
}

export function grouped(n: number, lang: Lang): string {
  const s = Math.round(n).toString().replace(/\B(?=(\d{3})+(?!\d))/g, lang === "fa" ? "٬" : ",");
  return lang === "fa" ? faNum(s) : s;
}

export function money(lang: Lang, toman: number): string {
  return lang === "fa" ? `${grouped(toman, lang)} تومان` : `${grouped(toman, lang)} Toman`;
}

const fmt: Record<string, Intl.DateTimeFormat> = {};
function formatter(lang: Lang, long: boolean) {
  const k = `${lang}${long}`;
  return (fmt[k] ??= new Intl.DateTimeFormat(lang === "fa" ? "fa-IR-u-ca-persian-nu-arabext" : "en-GB", {
    year: "numeric",
    month: long ? "long" : "2-digit",
    day: long ? "numeric" : "2-digit",
    timeZone: "Asia/Tehran",
  }));
}

/** «۱۸ آذر ۱۴۰۵» / “9 December 2026”; a bare `YYYY-MM-DD` is read as a calendar day */
export function date(lang: Lang, value: string, long = true): string {
  if (!value) return "";
  const d = new Date(/^\d{4}-\d{2}-\d{2}$/.test(value) ? `${value}T12:00:00+03:30` : value);
  if (Number.isNaN(d.getTime())) return "";
  return formatter(lang, long).format(d);
}

/**
 * Iranian numbers become `0…` (11 digits), anything else must be international (`+…`). Returns "" when the text
 * is not a phone number.
 */
export function phone(input: string): string {
  // direction marks come along with a number copied from a Persian text
  let s = latinDigits(input).replace(/[\s\-().\u200e\u200f\u202a-\u202e\u2066-\u2069]/g, "");
  if (s.startsWith("00")) s = `+${s.slice(2)}`;
  // «+98 0912…» and «+98 (0) 912…»: the country code written before the leading zero
  if (/^\+980\d{10}$/.test(s)) s = s.slice(3);
  if (/^\+98\d{10}$/.test(s)) s = `0${s.slice(3)}`;
  if (/^98\d{10}$/.test(s)) s = `0${s.slice(2)}`;
  if (/^9\d{9}$/.test(s)) s = `0${s}`;
  if (/^0\d{10}$/.test(s)) return s;
  if (/^\+\d{8,15}$/.test(s)) return s;
  return "";
}
