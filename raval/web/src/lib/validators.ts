import { enDigits } from "./persian";

const digits = (s: unknown) => enDigits(String(s ?? "")).replace(/[\s-]/g, "");

export function validNationalCode(v: unknown): boolean {
  let s = digits(v);
  if (!/^\d{8,10}$/.test(s)) return false;
  s = s.padStart(10, "0");
  if (/^(\d)\1{9}$/.test(s)) return false;
  let sum = 0;
  for (let i = 0; i < 9; i++) sum += +s[i] * (10 - i);
  const r = sum % 11;
  const c = +s[9];
  return (r < 2 && c === r) || (r >= 2 && c === 11 - r);
}

export function validLegalId(v: unknown): boolean {
  const s = digits(v);
  if (!/^\d{11}$/.test(s)) return false;
  const coef = [29, 27, 23, 19, 17, 29, 27, 23, 19, 17];
  const d = +s[9] + 2;
  let sum = 0;
  for (let i = 0; i < 10; i++) sum += (+s[i] + d) * coef[i];
  let r = sum % 11;
  if (r === 10) r = 0;
  return r === +s[10];
}

export function validSheba(v: unknown): boolean {
  let s = digits(v).toUpperCase();
  if (!s.startsWith("IR")) s = "IR" + s;
  if (!/^IR\d{24}$/.test(s)) return false;
  const re = s.slice(4) + "1827" + s.slice(2, 4);
  let mod = 0;
  for (const ch of re) mod = (mod * 10 + +ch) % 97;
  return mod === 1;
}

export function validCard(v: unknown): boolean {
  const s = digits(v);
  if (!/^\d{16}$/.test(s)) return false;
  let sum = 0;
  for (let i = 0; i < 16; i++) {
    let n = +s[i];
    if (i % 2 === 0) {
      n *= 2;
      if (n > 9) n -= 9;
    }
    sum += n;
  }
  return sum % 10 === 0;
}

export function validMobile(v: unknown): boolean {
  let s = digits(v);
  if (s.startsWith("+98")) s = "0" + s.slice(3);
  else if (s.startsWith("0098")) s = "0" + s.slice(4);
  else if (s.startsWith("98") && s.length === 12) s = "0" + s.slice(2);
  else if (s.startsWith("9") && s.length === 10) s = "0" + s;
  return /^09\d{9}$/.test(s);
}

export function validPostalCode(v: unknown): boolean {
  return /^(?!(\d)\1{3})[13-9]{4}[1346-9][013-9]{5}$/.test(digits(v));
}

/** Bank name from the card BIN (first 6 digits) — common Iranian issuers. */
const BINS: Record<string, string> = {
  "603799": "ملی", "589210": "سپه", "627961": "صنعت و معدن", "603770": "کشاورزی", "628023": "مسکن", "627760": "پست بانک",
  "502908": "توسعه تعاون", "627412": "اقتصاد نوین", "622106": "پارسیان", "502229": "پاسارگاد", "627488": "کارآفرین",
  "621986": "سامان", "639346": "سینا", "639607": "سرمایه", "502806": "شهر", "502938": "دی", "603769": "صادرات",
  "610433": "ملت", "627353": "تجارت", "585983": "تجارت", "589463": "رفاه", "627381": "انصار", "505785": "ایران زمین",
  "636214": "آینده", "636949": "حکمت ایرانیان", "606373": "مهر ایران", "505416": "گردشگری", "504172": "رسالت", "507677": "نور",
};
export const cardBank = (v: unknown): string | undefined => BINS[digits(v).slice(0, 6)];
