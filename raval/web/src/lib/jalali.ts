// Jalali calendar (jalaali-js algorithm) and formatting in Tehran time.
import { faDigits } from "./persian";

function div(a: number, b: number) {
  return ~~(a / b);
}

export function toJalaali(gy: number, gm: number, gd: number): { jy: number; jm: number; jd: number } {
  const g_d_m = [0, 31, 59, 90, 120, 151, 181, 212, 243, 273, 304, 334];
  const gy2 = gm > 2 ? gy + 1 : gy;
  let days = 355666 + 365 * gy + div(gy2 + 3, 4) - div(gy2 + 99, 100) + div(gy2 + 399, 400) + gd + g_d_m[gm - 1];
  let jy = -1595 + 33 * div(days, 12053);
  days %= 12053;
  jy += 4 * div(days, 1461);
  days %= 1461;
  if (days > 365) {
    jy += div(days - 1, 365);
    days = (days - 1) % 365;
  }
  const jm = days < 186 ? 1 + div(days, 31) : 7 + div(days - 186, 30);
  const jd = 1 + (days < 186 ? days % 31 : (days - 186) % 30);
  return { jy, jm, jd };
}

export function toGregorian(jy: number, jm: number, jd: number): { gy: number; gm: number; gd: number } {
  jy += 1595;
  let days = -355668 + 365 * jy + div(jy, 33) * 8 + div((jy % 33) + 3, 4) + jd + (jm < 7 ? (jm - 1) * 31 : (jm - 7) * 30 + 186);
  let gy = 400 * div(days, 146097);
  days %= 146097;
  if (days > 36524) {
    gy += 100 * div(--days, 36524);
    days %= 36524;
    if (days >= 365) days++;
  }
  gy += 4 * div(days, 1461);
  days %= 1461;
  if (days > 365) {
    gy += div(days - 1, 365);
    days = (days - 1) % 365;
  }
  let gd = days + 1;
  const sal_a = [0, 31, (gy % 4 === 0 && gy % 100 !== 0) || gy % 400 === 0 ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31];
  let gm = 0;
  for (gm = 0; gm < 13 && gd > sal_a[gm]; gm++) gd -= sal_a[gm];
  return { gy, gm, gd };
}

export const MONTHS = ["فروردین", "اردیبهشت", "خرداد", "تیر", "مرداد", "شهریور", "مهر", "آبان", "آذر", "دی", "بهمن", "اسفند"];

/** Tehran's clock from the browser's own time-zone data (ICU, no network): Asia/Tehran, as the server and PostgreSQL. */
const TEHRAN_CLOCK: Intl.DateTimeFormat | null = (() => {
  try {
    return new Intl.DateTimeFormat("en-US", {
      timeZone: "Asia/Tehran", hourCycle: "h23", year: "numeric", month: "numeric", day: "numeric", hour: "numeric", minute: "numeric", second: "numeric",
    });
  } catch {
    return null;
  }
})();

/**
 * Minutes Tehran's clock is ahead of UTC at an instant (ms): 210 (+03:30), and 270 in the summers of daylight saving before
 * 1401. Whole minutes, as the server's TimeZoneInfo rounds them (the local mean time before 1314 is +03:26). An engine
 * without time-zone data falls back to +03:30.
 */
export function tehranOffset(t: number): number {
  if (!TEHRAN_CLOCK) return 210;
  const p: Record<string, number> = {};
  for (const part of TEHRAN_CLOCK.formatToParts(t)) if (part.type !== "literal") p[part.type] = Number(part.value);
  const wall = Date.UTC(p.year, p.month - 1, p.day, p.hour % 24, p.minute, p.second);
  return Math.round((wall - Math.floor(t / 1000) * 1000) / 60_000);
}

/** The instant (ms) of a Tehran wall-clock time given as if it were UTC. A time the clocks skipped (00:00–01:00 on
 * ۲ فروردین before 1401) reads with the offset before the change, as the server's Jalali.FromTehran. */
export function fromTehran(wall: number): number {
  return wall - tehranOffset(wall - tehranOffset(wall) * 60_000) * 60_000;
}

/** Tehran wall-clock parts of an instant. */
function tehran(d: Date) {
  const t = new Date(d.getTime() + tehranOffset(d.getTime()) * 60_000);
  return { y: t.getUTCFullYear(), m: t.getUTCMonth() + 1, d: t.getUTCDate(), hh: t.getUTCHours(), mm: t.getUTCMinutes() };
}

/** ISO instant or yyyy-mm-dd → «۱۴۰۵/۰۹/۱۰» (with time: «۱۴۰۵/۰۹/۱۰ ۱۴:۳۰») */
export function formatJalali(value: string | Date | null | undefined, withTime = false): string {
  if (!value) return "";
  let p: { y: number; m: number; d: number; hh: number; mm: number };
  if (typeof value === "string" && /^\d{4}-\d{2}-\d{2}$/.test(value)) {
    const [y, m, d] = value.split("-").map(Number);
    p = { y, m, d, hh: 0, mm: 0 };
    withTime = false;
  } else {
    const date = typeof value === "string" ? new Date(value) : value;
    if (isNaN(date.getTime())) return String(value);
    p = tehran(date);
  }
  const j = toJalaali(p.y, p.m, p.d);
  const s = `${j.jy}/${String(j.jm).padStart(2, "0")}/${String(j.jd).padStart(2, "0")}` + (withTime ? ` ${String(p.hh).padStart(2, "0")}:${String(p.mm).padStart(2, "0")}` : "");
  return faDigits(s);
}

/** «۳ روز پیش» style relative time */
export function relativeTime(value: string | Date): string {
  const t = typeof value === "string" ? new Date(value) : value;
  const s = Math.round((Date.now() - t.getTime()) / 1000);
  const abs = Math.abs(s);
  const suffix = s >= 0 ? "پیش" : "دیگر";
  if (abs < 60) return "همین حالا";
  if (abs < 3600) return faDigits(`${Math.round(abs / 60)} دقیقه ${suffix}`);
  if (abs < 86400) return faDigits(`${Math.round(abs / 3600)} ساعت ${suffix}`);
  if (abs < 86400 * 30) return faDigits(`${Math.round(abs / 86400)} روز ${suffix}`);
  return formatJalali(t);
}

/** Jalali yyyy/mm/dd → ISO date (yyyy-mm-dd, Gregorian) */
export function jalaliToIsoDate(jy: number, jm: number, jd: number): string {
  const g = toGregorian(jy, jm, jd);
  return `${g.gy}-${String(g.gm).padStart(2, "0")}-${String(g.gd).padStart(2, "0")}`;
}

export function durationText(ms: number | null | undefined): string {
  if (ms === null || ms === undefined) return "";
  const m = Math.round(ms / 60000);
  if (m < 60) return faDigits(`${m} دقیقه`);
  const h = Math.round(m / 6) / 10;
  if (h < 24) return faDigits(`${h} ساعت`);
  return faDigits(`${Math.round(h / 2.4) / 10} روز`);
}
