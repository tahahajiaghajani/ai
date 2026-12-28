const FA = "۰۱۲۳۴۵۶۷۸۹";
const AR = "٠١٢٣٤٥٦٧٨٩";

export const faDigits = (v: unknown): string => String(v ?? "").replace(/[0-9]/g, (d) => FA[+d]);

export const enDigits = (v: unknown): string =>
  String(v ?? "").replace(/[۰-۹]/g, (d) => String(FA.indexOf(d))).replace(/[٠-٩]/g, (d) => String(AR.indexOf(d)));

/** What the search form leaves out: «ء», tatweel and the Arabic combining marks (vowel marks, hamza above and below …). */
const DROPPED = /[\u0621\u0640\u064B-\u065F\u0670]/g;

/**
 * The search form of text, the same as the server's (PersianText.Normalize) and SQL's (core.fa_normalize), which
 * server/tests/Raval.Tests/Core/normalize-cases.json holds all three to: hamza carriers fold into their letters («ئ» before
 * «و» is «و», elsewhere «ی»; «ؤ» is «و»; «أ إ آ ٱ ٲ ٳ» are «ا»; «ء» is dropped), so «مسئول/مسؤول/مسوول» and «رئیس/رییس»
 * find each other; Arabic yeh and kaf are Persian ones, «ۀ ة ۂ» are «ه», digits Latin, a ZWNJ a space, letters lower case.
 */
export function normalize(s: unknown): string {
  return enDigits(String(s ?? ""))
    .replace(DROPPED, "")
    .replace(/\u0626\u0648/g, "\u0648\u0648")
    .replace(/[\u064A\u0649\u0626]/g, "\u06CC")
    .replace(/\u0643/g, "\u06A9")
    .replace(/[\u06C0\u0629\u06C2]/g, "\u0647")
    .replace(/[\u0623\u0625\u0622\u0671-\u0673]/g, "\u0627")
    .replace(/\u0624/g, "\u0648")
    .replace(/\u200C/g, " ")
    .toLowerCase();
}

/** 1234567.5 → «۱٬۲۳۴٬۵۶۷٫۵» */
export function faNum(n: number | string | null | undefined, decimals?: number): string {
  if (n === null || n === undefined || n === "") return "";
  const x = typeof n === "number" ? n : Number(enDigits(n).replace(/[,٬]/g, ""));
  if (!isFinite(x)) return String(n);
  const s = x.toLocaleString("en-US", { maximumFractionDigits: decimals ?? 2, minimumFractionDigits: decimals ?? 0 });
  return faDigits(s).replace(/,/g, "٬").replace(/\./g, "٫");
}

const ONES = ["", "یک", "دو", "سه", "چهار", "پنج", "شش", "هفت", "هشت", "نه"];
const TEENS = ["ده", "یازده", "دوازده", "سیزده", "چهارده", "پانزده", "شانزده", "هفده", "هجده", "نوزده"];
const TENS = ["", "", "بیست", "سی", "چهل", "پنجاه", "شصت", "هفتاد", "هشتاد", "نود"];
const HUNDREDS = ["", "یکصد", "دویست", "سیصد", "چهارصد", "پانصد", "ششصد", "هفتصد", "هشتصد", "نهصد"];
const SCALES = ["", "هزار", "میلیون", "میلیارد", "هزار میلیارد", "میلیون میلیارد"];

function under1000(n: number): string {
  const parts: string[] = [];
  const h = Math.floor(n / 100);
  const r = n % 100;
  if (h) parts.push(HUNDREDS[h]);
  if (r >= 10 && r < 20) parts.push(TEENS[r - 10]);
  else {
    const t = Math.floor(r / 10);
    const o = r % 10;
    if (t) parts.push(TENS[t]);
    if (o) parts.push(ONES[o]);
  }
  return parts.join(" و ");
}

/** Amount in Persian words (for currency fields): 1500000 → «یک میلیون و پانصد هزار» */
export function numberToWords(value: number | string): string {
  let n = Math.floor(Math.abs(Number(enDigits(String(value)).replace(/[,٬]/g, ""))));
  if (!isFinite(n)) return "";
  if (n === 0) return "صفر";
  const groups: string[] = [];
  let i = 0;
  while (n > 0 && i < SCALES.length) {
    const g = n % 1000;
    if (g) groups.unshift(under1000(g) + (SCALES[i] ? " " + SCALES[i] : ""));
    n = Math.floor(n / 1000);
    i++;
  }
  return groups.join(" و ");
}
