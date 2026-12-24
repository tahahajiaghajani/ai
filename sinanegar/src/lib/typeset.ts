import { latinDigits } from "@/lib/i18n";

/**
 * Keystrokes of the typewriter. Persian letters change shape with their neighbours, so a word cannot simply be
 * cut into letters: each unit carries explicit zero-width joiners, and then renders in its final joined form
 * even while its neighbours are still invisible. «لا» is one stroke (as on a real Persian machine); a zero-width
 * non-joiner and any vowel mark stay with the letter before them.
 */
const DUAL = new Set(Array.from("بپتثجچحخسشصضطظعغفقکگلمنهیئكي"));
const RIGHT = new Set(Array.from("اآأإدذرزژوؤة"));
const ZWJ = "‍";
const ZWNJ = "‌";
const MARK = /[ً-ْٰ]/;

export type Unit = {
  /** what to render (with joiners) */
  t: string;
  /** the plain character(s) */
  raw: string;
  space?: boolean;
};

const joins = (c: string) => DUAL.has(c) || RIGHT.has(c);

export function typeUnits(text: string): Unit[] {
  const chars = Array.from(text);
  const out: Unit[] = [];
  for (let i = 0; i < chars.length; i++) {
    const c = chars[i];
    if (c === ZWNJ || MARK.test(c)) {
      const last = out[out.length - 1];
      if (last) {
        last.raw += c;
        // a mark belongs before the unit's closing joiner
        last.t = last.t.endsWith(ZWJ) ? `${last.t.slice(0, -1)}${c}${ZWJ}` : last.t + c;
      }
      continue;
    }
    if (c === " ") {
      out.push({ t: " ", raw: " ", space: true });
      continue;
    }
    if (!joins(c)) {
      out.push({ t: c, raw: c });
      continue;
    }
    let p = i - 1;
    while (p >= 0 && MARK.test(chars[p])) p--;
    const before = p >= 0 && DUAL.has(chars[p]);
    let raw = c;
    let last = c;
    if (c === "ل" && i + 1 < chars.length && "اآأإ".includes(chars[i + 1])) {
      raw = c + chars[i + 1];
      last = chars[i + 1];
      i += 1;
    }
    let n = i + 1;
    while (n < chars.length && MARK.test(chars[n])) n++;
    const after = DUAL.has(last) && n < chars.length && joins(chars[n]);
    out.push({ t: (before ? ZWJ : "") + raw + (after ? ZWJ : ""), raw });
  }
  return out;
}

const TRANSLIT: Record<string, string> = {
  ا: "a", آ: "a", أ: "a", إ: "e", ب: "b", پ: "p", ت: "t", ث: "s", ج: "j", چ: "ch", ح: "h", خ: "kh", د: "d", ذ: "z",
  ر: "r", ز: "z", ژ: "zh", س: "s", ش: "sh", ص: "s", ض: "z", ط: "t", ظ: "z", ع: "a", غ: "gh", ف: "f", ق: "gh",
  ک: "k", ك: "k", گ: "g", ل: "l", م: "m", ن: "n", و: "v", ؤ: "o", ه: "h", ة: "h", ی: "i", ي: "i", ئ: "i", ء: "",
};

/** an ASCII address part from a Persian or English title */
export function slugify(s: string): string {
  let out = "";
  for (const ch of latinDigits(s).toLowerCase().replace(/[‌‍]/g, "-")) out += TRANSLIT[ch] ?? ch;
  return out
    .normalize("NFKD")
    .replace(/[^a-z0-9]+/g, "-")
    .replace(/^-+|-+$/g, "")
    .slice(0, 80)
    .replace(/-+$/, "");
}
