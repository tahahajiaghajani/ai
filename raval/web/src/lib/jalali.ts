// The Jalali calendar (the 33-year arithmetic, as the server's Jalali and SQL's core.g2j/core.j2g) and Tehran's clock (an
// embedded table, as theirs: never the browser's zone data), and formatting in Tehran time.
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

/**
 * Tehran's clock, embedded: from each instant on, the minutes Tehran is ahead of UTC — the same table as the server's
 * TehranClock (Core/Persian/TehranClock.cs) and SQL's core.tehran_offset (Migrations/0008_tehran_clock_table.sql), IANA's
 * Asia/Tehran in whole minutes: the local mean time (+03:25:44) reads +03:26 until June 1935 (1314), daylight saving as Iran
 * kept it until it abolished it in 1401 (2022), +03:30 since. The browser's own zone data (Intl, the operating system's
 * Tehran) is never read: a browser on an unpatched Windows, or without zone data, shows the server's times.
 * server/tests/Raval.Tests/Core/tehran-cases.json holds the table for the tests of all three (jalali.test.ts here).
 */
export const TEHRAN_CLOCK: { readonly initialOffset: number; readonly transitions: readonly { readonly at: number; readonly offset: number }[] } = {
  initialOffset: 206,
  transitions: ([
    ["1935-06-12T20:34:16Z", 210], ["1977-03-21T19:30:00Z", 270], ["1977-10-20T19:30:00Z", 240],
    ["1978-03-24T20:00:00Z", 300], ["1978-08-04T20:00:00Z", 240], ["1978-11-10T20:00:00Z", 210],
    ["1979-05-25T20:30:00Z", 270], ["1979-09-18T19:30:00Z", 210], ["1980-03-20T20:30:00Z", 270],
    ["1980-09-22T19:30:00Z", 210], ["1991-05-02T20:30:00Z", 270], ["1991-09-21T19:30:00Z", 210],
    ["1992-03-21T20:30:00Z", 270], ["1992-09-21T19:30:00Z", 210], ["1993-03-21T20:30:00Z", 270],
    ["1993-09-21T19:30:00Z", 210], ["1994-03-21T20:30:00Z", 270], ["1994-09-21T19:30:00Z", 210],
    ["1995-03-21T20:30:00Z", 270], ["1995-09-21T19:30:00Z", 210], ["1996-03-20T20:30:00Z", 270],
    ["1996-09-20T19:30:00Z", 210], ["1997-03-21T20:30:00Z", 270], ["1997-09-21T19:30:00Z", 210],
    ["1998-03-21T20:30:00Z", 270], ["1998-09-21T19:30:00Z", 210], ["1999-03-21T20:30:00Z", 270],
    ["1999-09-21T19:30:00Z", 210], ["2000-03-20T20:30:00Z", 270], ["2000-09-20T19:30:00Z", 210],
    ["2001-03-21T20:30:00Z", 270], ["2001-09-21T19:30:00Z", 210], ["2002-03-21T20:30:00Z", 270],
    ["2002-09-21T19:30:00Z", 210], ["2003-03-21T20:30:00Z", 270], ["2003-09-21T19:30:00Z", 210],
    ["2004-03-20T20:30:00Z", 270], ["2004-09-20T19:30:00Z", 210], ["2005-03-21T20:30:00Z", 270],
    ["2005-09-21T19:30:00Z", 210], ["2008-03-20T20:30:00Z", 270], ["2008-09-20T19:30:00Z", 210],
    ["2009-03-21T20:30:00Z", 270], ["2009-09-21T19:30:00Z", 210], ["2010-03-21T20:30:00Z", 270],
    ["2010-09-21T19:30:00Z", 210], ["2011-03-21T20:30:00Z", 270], ["2011-09-21T19:30:00Z", 210],
    ["2012-03-20T20:30:00Z", 270], ["2012-09-20T19:30:00Z", 210], ["2013-03-21T20:30:00Z", 270],
    ["2013-09-21T19:30:00Z", 210], ["2014-03-21T20:30:00Z", 270], ["2014-09-21T19:30:00Z", 210],
    ["2015-03-21T20:30:00Z", 270], ["2015-09-21T19:30:00Z", 210], ["2016-03-20T20:30:00Z", 270],
    ["2016-09-20T19:30:00Z", 210], ["2017-03-21T20:30:00Z", 270], ["2017-09-21T19:30:00Z", 210],
    ["2018-03-21T20:30:00Z", 270], ["2018-09-21T19:30:00Z", 210], ["2019-03-21T20:30:00Z", 270],
    ["2019-09-21T19:30:00Z", 210], ["2020-03-20T20:30:00Z", 270], ["2020-09-20T19:30:00Z", 210],
    ["2021-03-21T20:30:00Z", 270], ["2021-09-21T19:30:00Z", 210], ["2022-03-21T20:30:00Z", 270],
    ["2022-09-21T19:30:00Z", 210],
  ] as [string, number][]).map(([at, offset]) => ({ at: Date.parse(at), offset })),
};

/** Minutes Tehran's clock is ahead of UTC at an instant (ms): 210 (+03:30), 270 in the summers of daylight saving before
 * 1401, 206 before 1314 (NaN for NaN). */
export function tehranOffset(t: number): number {
  if (Number.isNaN(t)) return NaN;
  const list = TEHRAN_CLOCK.transitions;
  let lo = 0;
  let hi = list.length;
  while (lo < hi) {
    const mid = (lo + hi) >> 1;
    if (list[mid].at <= t) lo = mid + 1;
    else hi = mid;
  }
  return lo === 0 ? TEHRAN_CLOCK.initialOffset : list[lo - 1].offset;
}

/** The instant (ms) of a Tehran wall-clock time given as if it were UTC. A time the clocks skipped (00:00–01:00 on the
 * first day of summer time before 1401) reads with the offset before the change, a repeated one with the offset after it
 * (the later instant), as the server's Jalali.FromTehran and SQL's core.tehran_instant. */
export function fromTehran(wall: number): number {
  return wall - tehranOffset(wall - tehranOffset(wall) * 60_000) * 60_000;
}

const ISO_TEXT = /^(\d{4})-(\d{2})-(\d{2})(?:[T ](\d{2}):(\d{2})(?::(\d{2})(?:\.(\d+))?)?(Z|[+-]\d{2}(?::?\d{2})?)?)?$/;

const leapYear = (y: number) => y % 4 === 0 && (y % 100 !== 0 || y % 400 === 0);

/** A wall-clock time of the Gregorian calendar read as UTC (ms; years before 100 too), NaN when it is no time. */
function wallMs(y: number, m: number, d: number, hh = 0, mi = 0, ss = 0, ms = 0): number {
  const days = [31, leapYear(y) ? 29 : 28, 31, 30, 31, 30, 31, 31, 30, 31, 30, 31][m - 1];
  if (y < 1 || m < 1 || m > 12 || d < 1 || d > days || hh > 23 || mi > 59 || ss > 59) return NaN;
  const t = new Date(0);
  t.setUTCFullYear(y, m - 1, d);
  t.setUTCHours(hh, mi, ss, ms);
  return t.getTime();
}

/**
 * The instant (ms) a date or time written as ISO text names, never through the browser's time zone: with "Z" or an offset
 * (+03:30, +0330, +03) the instant it names; without one Tehran's wall clock (fromTehran) — a date alone its Tehran
 * midnight, so "2026-03-21" and "2026-03-21T00:00" are one instant. A Date or a number (ms) is the instant it is. NaN for
 * anything else: a day its month lacks, 24:00, other spellings. The server's TehranClock.TryParseInstant and SQL's
 * core.try_timestamptz read ISO text the same way (server/tests/Raval.Tests/Core/date-text-cases.json); the browser's own
 * Date.parse would read a time without a zone in the browser's zone.
 */
export function parseInstant(value: string | number | Date | null | undefined): number {
  if (value instanceof Date) return value.getTime();
  if (typeof value === "number") return value;
  if (typeof value !== "string") return NaN;
  const m = ISO_TEXT.exec(value.trim());
  if (!m) return NaN;
  const n = (i: number) => (m[i] === undefined ? 0 : Number(m[i]));
  const wall = wallMs(n(1), n(2), n(3), n(4), n(5), n(6), Number((m[7] ?? "").padEnd(3, "0").slice(0, 3)));
  if (Number.isNaN(wall)) return NaN;
  if (m[8] === undefined) return fromTehran(wall);
  if (m[8] === "Z") return wall;
  const z = m[8].replace(":", "");
  const oh = Number(z.slice(1, 3)), om = z.length > 3 ? Number(z.slice(3)) : 0;
  if (om > 59 || oh * 60 + om > 14 * 60) return NaN;
  return wall - (z[0] === "-" ? -1 : 1) * (oh * 60 + om) * 60_000;
}

/** The Tehran day (yyyy-mm-dd, Gregorian) of an instant (ISO text as parseInstant reads it). */
export function tehranDay(instant: Date | string | number): string {
  const t = parseInstant(instant);
  return new Date(t + tehranOffset(t) * 60_000).toISOString().slice(0, 10);
}

/** The instant (ISO) of a Tehran day (yyyy-mm-dd) at a time of day in minutes (1440: the next day's start), e.g. noon:
 * tehranInstant("2025-12-01", 720). A day whose midnight the clocks skipped starts at the change (01:00). */
export function tehranInstant(day: string, minutes: number): string {
  return new Date(fromTehran(Date.parse(day.slice(0, 10) + "T00:00:00Z") + minutes * 60_000)).toISOString();
}

/** Tehran wall-clock parts of an instant (ms). */
function tehran(at: number) {
  const t = new Date(at + tehranOffset(at) * 60_000);
  return { y: t.getUTCFullYear(), m: t.getUTCMonth() + 1, d: t.getUTCDate(), hh: t.getUTCHours(), mm: t.getUTCMinutes() };
}

/** yyyy-mm-dd → its own day, an ISO instant (parseInstant: Tehran's wall clock when it names no zone) or a Date → its
 * Tehran day: «۱۴۰۵/۰۹/۱۰» (with time: «۱۴۰۵/۰۹/۱۰ ۱۴:۳۰»); other text as it is. */
export function formatJalali(value: string | Date | null | undefined, withTime = false): string {
  if (!value) return "";
  let p: { y: number; m: number; d: number; hh: number; mm: number };
  if (typeof value === "string" && /^\d{4}-\d{2}-\d{2}$/.test(value)) {
    const [y, m, d] = value.split("-").map(Number);
    p = { y, m, d, hh: 0, mm: 0 };
    withTime = false;
  } else {
    const at = parseInstant(value);
    if (Number.isNaN(at)) return String(value);
    p = tehran(at);
  }
  const j = toJalaali(p.y, p.m, p.d);
  const s = `${j.jy}/${String(j.jm).padStart(2, "0")}/${String(j.jd).padStart(2, "0")}` + (withTime ? ` ${String(p.hh).padStart(2, "0")}:${String(p.mm).padStart(2, "0")}` : "");
  return faDigits(s);
}

/** «۳ روز پیش» style relative time */
export function relativeTime(value: string | Date): string {
  const at = parseInstant(value);
  if (Number.isNaN(at)) return typeof value === "string" ? value : "";
  const t = new Date(at);
  const s = Math.round((Date.now() - at) / 1000);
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
