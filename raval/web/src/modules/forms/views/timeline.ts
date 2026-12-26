// The timeline's scale (pure): a Jalali week, month or quarter of Tehran days, its header rows, bars and the today line.
import { faDigits } from "@/lib/persian";
import { MONTHS } from "@/lib/jalali";
import { addDays, addMonths, diffDays, isoOfJalali, jalaliOf, monthLength, tehranDay, tehranMinutes, weekdayIndex, WEEKDAYS_SHORT } from "./dates";

export type Zoom = "week" | "month" | "quarter";

export const ZOOM_LABELS: Record<Zoom, string> = { week: "هفته", month: "ماه", quarter: "فصل" };

/** Pixels per day at each zoom. */
export const DAY_WIDTH: Record<Zoom, number> = { week: 110, month: 34, quarter: 12 };

export interface TimelineRange {
  /** first and last day (ISO, inclusive) */
  from: string;
  to: string;
  days: number;
}

const range = (from: string, to: string): TimelineRange => ({ from, to, days: diffDays(from, to) + 1 });

/** The Jalali week (Saturday to Friday), month or season (Farvardin–Khordad, Tir–Shahrivar, Mehr–Azar, Dey–Esfand) holding a day. */
export function timelineRange(zoom: Zoom, anchor: string): TimelineRange {
  if (zoom === "week") {
    const from = addDays(anchor, -weekdayIndex(anchor));
    return range(from, addDays(from, 6));
  }
  const j = jalaliOf(anchor);
  const firstMonth = zoom === "month" ? j.jm : Math.floor((j.jm - 1) / 3) * 3 + 1;
  const months = zoom === "month" ? 1 : 3;
  const from = isoOfJalali(j.jy, firstMonth, 1);
  const next = addMonths(j.jy, firstMonth, months);
  return range(from, addDays(isoOfJalali(next.jy, next.jm, 1), -1));
}

/** A day in the next (step 1) or previous (step −1) range. */
export function shiftAnchor(zoom: Zoom, anchor: string, step: 1 | -1): string {
  if (zoom === "week") return addDays(anchor, 7 * step);
  const j = jalaliOf(timelineRange(zoom, anchor).from);
  const m = addMonths(j.jy, j.jm, (zoom === "month" ? 1 : 3) * step);
  return isoOfJalali(m.jy, m.jm, 1);
}

export interface Segment {
  key: string;
  label: string;
  /** days from the range's first day */
  start: number;
  span: number;
}

/** The Jalali months over a range, clipped to it: «آذر ۱۴۰۴». */
export function monthSegments(r: TimelineRange): Segment[] {
  const out: Segment[] = [];
  let day = r.from;
  while (diffDays(day, r.to) >= 0) {
    const j = jalaliOf(day);
    const left = monthLength(j.jy, j.jm) - j.jd + 1;
    const span = Math.min(left, diffDays(day, r.to) + 1);
    out.push({ key: `${j.jy}-${j.jm}`, label: `${MONTHS[j.jm - 1]} ${faDigits(j.jy)}`, start: diffDays(r.from, day), span });
    day = addDays(day, span);
  }
  return out;
}

/** Saturday-first weeks over a range, clipped to it, each labelled by its first day: «۸ آذر». */
export function weekSegments(r: TimelineRange): Segment[] {
  const out: Segment[] = [];
  let day = r.from;
  while (diffDays(day, r.to) >= 0) {
    const span = Math.min(7 - weekdayIndex(day), diffDays(day, r.to) + 1);
    const j = jalaliOf(day);
    out.push({ key: day, label: `${faDigits(j.jd)} ${MONTHS[j.jm - 1]}`, start: diffDays(r.from, day), span });
    day = addDays(day, span);
  }
  return out;
}

/** One segment per day: its Jalali day of month (with the weekday's letter at the week zoom). */
export function daySegments(r: TimelineRange, withWeekday = false): Segment[] {
  return Array.from({ length: r.days }, (_, i) => {
    const day = addDays(r.from, i);
    const j = jalaliOf(day);
    return { key: day, label: withWeekday ? `${WEEKDAYS_SHORT[weekdayIndex(day)]} ${faDigits(j.jd)}` : faDigits(j.jd), start: i, span: 1 };
  });
}

/** The header rows of a zoom: months, then days (week, month) or weeks (quarter). */
export function headerRows(zoom: Zoom, r: TimelineRange): Segment[][] {
  return [monthSegments(r), zoom === "quarter" ? weekSegments(r) : daySegments(r, zoom === "week")];
}

export interface BarSpan {
  /** days from the range's first day */
  offset: number;
  length: number;
  /** the item starts before or ends after the range */
  clippedStart: boolean;
  clippedEnd: boolean;
}

/** Where an item's bar lies in the range (a missing end is a one-day item; an end before the start reads as the start),
 * or null when it lies outside. */
export function barSpan(start: string | null, end: string | null, r: TimelineRange): BarSpan | null {
  const s = start ?? end;
  let e = end ?? start;
  if (!s || !e) return null;
  if (diffDays(s, e) < 0) e = s;
  if (diffDays(r.from, e) < 0 || diffDays(s, r.to) < 0) return null;
  const first = Math.max(0, diffDays(r.from, s));
  const last = Math.min(r.days - 1, diffDays(r.from, e));
  return { offset: first, length: last - first + 1, clippedStart: diffDays(r.from, s) < 0, clippedEnd: diffDays(e, r.to) < 0 };
}

/** Today's line in days from the range's first day (Tehran time, fraction of the day included), or null outside it. */
export function todayOffset(r: TimelineRange, now: Date = new Date()): number | null {
  const d = diffDays(r.from, tehranDay(now));
  if (d < 0 || d >= r.days) return null;
  return d + tehranMinutes(now) / 1440;
}

/** Whole days a horizontal drag of dx pixels means. Time runs right to left in a right-to-left page: a drag to the left is later. */
export function dragDays(dx: number, dayWidth: number, rtl = true): number {
  const days = Math.round((rtl ? -dx : dx) / dayWidth);
  return days === 0 ? 0 : days;
}

/** A bar after a drag: moved whole, or one end resized (never shorter than its first day). */
export function dragResult(mode: "move" | "start" | "end", start: string, end: string, days: number): { start: string; end: string } {
  if (mode === "move") return { start: addDays(start, days), end: addDays(end, days) };
  if (mode === "start") {
    const s = addDays(start, days);
    return { start: diffDays(s, end) < 0 ? end : s, end };
  }
  const e = addDays(end, days);
  return { start, end: diffDays(start, e) < 0 ? start : e };
}
