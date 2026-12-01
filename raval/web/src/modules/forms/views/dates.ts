// Days of calendars and timelines: ISO days (yyyy-mm-dd, Gregorian) of Tehran time, Jalali months, Saturday-first weeks.
// Server twin: RecordQuery.DaySql (a date-only value is its own day, an instant falls on its Tehran day).
import { MONTHS, toGregorian, toJalaali } from "@/lib/jalali";
import { faDigits } from "@/lib/persian";

export const WEEKDAYS = ["شنبه", "یکشنبه", "دوشنبه", "سه‌شنبه", "چهارشنبه", "پنجشنبه", "جمعه"];
export const WEEKDAYS_SHORT = ["ش", "ی", "د", "س", "چ", "پ", "ج"];

/** Tehran's offset since 1401 (no daylight saving any more): only for an engine without time-zone data. */
const TEHRAN_MINUTES = 210;
const DAY_MS = 86_400_000;
const pad = (n: number) => String(n).padStart(2, "0");

/**
 * Tehran's wall clock as the server's Asia/Tehran (RecordQuery.DaySql) sees it: +03:30, and +04:30 in the summers of
 * daylight saving until 1401 — from the browser's own time-zone data (ICU, no network involved).
 */
const TEHRAN: Intl.DateTimeFormat | null = (() => {
  try {
    return new Intl.DateTimeFormat("en-US", {
      timeZone: "Asia/Tehran", hourCycle: "h23", year: "numeric", month: "2-digit", day: "2-digit", hour: "2-digit", minute: "2-digit", second: "2-digit",
    });
  } catch {
    return null;
  }
})();

interface Wall { y: number; m: number; d: number; h: number; min: number; s: number }

function tehranWall(t: number): Wall {
  if (!TEHRAN) {
    const l = new Date(t + TEHRAN_MINUTES * 60_000);
    return { y: l.getUTCFullYear(), m: l.getUTCMonth() + 1, d: l.getUTCDate(), h: l.getUTCHours(), min: l.getUTCMinutes(), s: l.getUTCSeconds() };
  }
  const p: Record<string, number> = {};
  for (const part of TEHRAN.formatToParts(t)) if (part.type !== "literal") p[part.type] = Number(part.value);
  return { y: p.year, m: p.month, d: p.day, h: p.hour % 24, min: p.minute, s: p.second };
}

/** How far Tehran's clock is ahead of UTC at an instant (ms). */
function tehranOffset(t: number): number {
  const w = tehranWall(t);
  return Date.UTC(w.y, w.m - 1, w.d, w.h, w.min, w.s) - Math.floor(t / 1000) * 1000;
}

/** The instant of a Tehran wall-clock time (given as if it were UTC). A time the clocks skipped (00:00–01:00 on ۲ فروردین
 * before 1401) reads with the offset before the change, as the server's Jalali.FromTehran. */
function fromTehranWall(wall: number): number {
  const guess = wall - tehranOffset(wall);
  return wall - tehranOffset(guess);
}

/** An ISO day as days since 1970-01-01 (calendar arithmetic only, no time zone involved). */
export function dayNumber(iso: string): number {
  const [y, m, d] = iso.slice(0, 10).split("-").map(Number);
  return Math.round(Date.UTC(y, m - 1, d) / DAY_MS);
}

export const fromDayNumber = (n: number): string => new Date(n * DAY_MS).toISOString().slice(0, 10);
export const addDays = (iso: string, n: number): string => fromDayNumber(dayNumber(iso) + n);
/** Days from a to b (b − a). */
export const diffDays = (a: string, b: string): number => dayNumber(b) - dayNumber(a);
export const isIsoDay = (s: unknown): s is string => typeof s === "string" && /^\d{4}-\d{2}-\d{2}$/.test(s) && !isNaN(Date.parse(s + "T00:00:00Z"));

/** The Tehran day of an instant. */
export function tehranDay(instant: Date | string): string {
  const t = typeof instant === "string" ? new Date(instant) : instant;
  const w = tehranWall(t.getTime());
  return `${String(w.y).padStart(4, "0")}-${pad(w.m)}-${pad(w.d)}`;
}

export const todayIso = (now: Date = new Date()): string => tehranDay(now);

/** Minutes since Tehran midnight of an instant. */
export function tehranMinutes(instant: Date | string): number {
  const t = typeof instant === "string" ? new Date(instant) : instant;
  const w = tehranWall(t.getTime());
  return w.h * 60 + w.min;
}

/** The instant (ISO) of a Tehran day at a time of day, e.g. noon: tehranInstant("2025-12-01", 720). */
export function tehranInstant(iso: string, minutes: number): string {
  return new Date(fromTehranWall(dayNumber(iso) * DAY_MS + minutes * 60_000)).toISOString();
}

/** 0 = Saturday … 6 = Friday (the Iranian week). */
export function weekdayIndex(iso: string): number {
  const sunday0 = new Date(dayNumber(iso) * DAY_MS).getUTCDay();
  return (sunday0 + 1) % 7;
}

export function jalaliOf(iso: string): { jy: number; jm: number; jd: number } {
  const [y, m, d] = iso.slice(0, 10).split("-").map(Number);
  return toJalaali(y, m, d);
}

export function isoOfJalali(jy: number, jm: number, jd: number): string {
  const g = toGregorian(jy, jm, jd);
  return `${g.gy}-${pad(g.gm)}-${pad(g.gd)}`;
}

/** jm may run past 12 or below 1 (the year follows). */
export function addMonths(jy: number, jm: number, n: number): { jy: number; jm: number } {
  const total = jy * 12 + (jm - 1) + n;
  return { jy: Math.floor(total / 12), jm: (((total % 12) + 12) % 12) + 1 };
}

/** Days of a Jalali month: 31 in the first six, 30 in the next five, 29 or 30 in Esfand (leap years). */
export function monthLength(jy: number, jm: number): number {
  const next = addMonths(jy, jm, 1);
  return diffDays(isoOfJalali(jy, jm, 1), isoOfJalali(next.jy, next.jm, 1));
}

export const monthStart = (iso: string): string => {
  const j = jalaliOf(iso);
  return isoOfJalali(j.jy, j.jm, 1);
};

export const monthTitle = (jy: number, jm: number): string => `${MONTHS[jm - 1]} ${faDigits(jy)}`;

/** «۱۲ آذر» */
export const dayTitle = (iso: string): string => {
  const j = jalaliOf(iso);
  return `${faDigits(j.jd)} ${MONTHS[j.jm - 1]}`;
};

export interface GridDay {
  iso: string;
  jy: number;
  jm: number;
  jd: number;
  /** 0 = Saturday … 6 = Friday */
  weekday: number;
  /** in the month the grid shows (month grids only) */
  inMonth: boolean;
  today: boolean;
}

function gridDay(iso: string, today: string, month?: { jy: number; jm: number }): GridDay {
  const j = jalaliOf(iso);
  return { iso, ...j, weekday: weekdayIndex(iso), inMonth: !month || (j.jy === month.jy && j.jm === month.jm), today: iso === today };
}

/** A Jalali month as whole weeks, Saturday first: the days before the 1st and after the last day belong to the neighbouring months. */
export function monthGrid(jy: number, jm: number, today: string = todayIso()): GridDay[][] {
  const first = isoOfJalali(jy, jm, 1);
  const last = addDays(first, monthLength(jy, jm) - 1);
  const start = addDays(first, -weekdayIndex(first));
  const end = addDays(last, 6 - weekdayIndex(last));
  const weeks: GridDay[][] = [];
  for (let w = start; dayNumber(w) <= dayNumber(end); w = addDays(w, 7))
    weeks.push(Array.from({ length: 7 }, (_, i) => gridDay(addDays(w, i), today, { jy, jm })));
  return weeks;
}

/** The week (Saturday to Friday) holding a day. */
export function weekGrid(iso: string, today: string = todayIso()): GridDay[] {
  const start = addDays(iso, -weekdayIndex(iso));
  return Array.from({ length: 7 }, (_, i) => gridDay(addDays(start, i), today));
}

/** «۸ تا ۱۴ آذر ۱۴۰۴», «۲۸ آبان تا ۴ آذر ۱۴۰۴» */
export function weekTitle(days: GridDay[]): string {
  const a = days[0];
  const b = days[days.length - 1];
  if (a.jm === b.jm) return `${faDigits(a.jd)} تا ${faDigits(b.jd)} ${MONTHS[b.jm - 1]} ${faDigits(b.jy)}`;
  return `${faDigits(a.jd)} ${MONTHS[a.jm - 1]}${a.jy !== b.jy ? " " + faDigits(a.jy) : ""} تا ${faDigits(b.jd)} ${MONTHS[b.jm - 1]} ${faDigits(b.jy)}`;
}

// ------------------------------------------------------------------------------------------ values of date fields

export type DateKind = "date" | "datetime";

/** Date fields of a form and the record's own dates ($createdAt, $updatedAt: instants the system sets). */
export const SYSTEM_DATES: Record<string, { label: string; prop: "createdAt" | "updatedAt" }> = {
  $createdAt: { label: "تاریخ ثبت", prop: "createdAt" },
  $updatedAt: { label: "آخرین تغییر", prop: "updatedAt" },
};

/** The Tehran day a stored value falls on: a date-only value is its own day; an instant, its day in Tehran. */
export function dayOf(kind: DateKind, value: unknown): string | null {
  if (typeof value !== "string" || !value) return null;
  if (kind === "date" || /^\d{4}-\d{2}-\d{2}$/.test(value)) return isIsoDay(value.slice(0, 10)) ? value.slice(0, 10) : null;
  const t = new Date(value);
  return isNaN(t.getTime()) ? null : tehranDay(t);
}

/** A value moved by whole days: a date stays a date; an instant moves by Tehran days and keeps its Tehran time of day, also
 * across a change of the clocks. */
export function shiftValue(kind: DateKind, value: string, days: number): string {
  if (kind === "date") return addDays(value.slice(0, 10), days);
  const t = new Date(value).getTime();
  const w = tehranWall(t);
  const ms = ((t % 1000) + 1000) % 1000;
  return new Date(fromTehranWall(Date.UTC(w.y, w.m - 1, w.d + days, w.h, w.min, w.s, ms))).toISOString();
}
