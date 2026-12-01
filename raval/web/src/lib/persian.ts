const FA = "۰۱۲۳۴۵۶۷۸۹";
const AR = "٠١٢٣٤٥٦٧٨٩";

export const faDigits = (v: unknown): string => String(v ?? "").replace(/[0-9]/g, (d) => FA[+d]);

export const enDigits = (v: unknown): string =>
  String(v ?? "").replace(/[۰-۹]/g, (d) => String(FA.indexOf(d))).replace(/[٠-٩]/g, (d) => String(AR.indexOf(d)));

/** Same rules as the server (PersianText.Normalize / SQL core.fa_normalize). */
export function normalize(s: unknown): string {
  return enDigits(String(s ?? ""))
    .replace(/[يى]/g, "ی")
    .replace(/ك/g, "ک")
    .replace(/[ۀة]/g, "ه")
    .replace(/[أإآ]/g, "ا")
    .replace(/‌/g, " ")
    .replace(/[ً-ْٰـ]/g, "")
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
